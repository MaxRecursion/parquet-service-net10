using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using Amazon.Runtime;
using Amazon.S3;
using Npgsql;
using ParquetService.Convert;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace ParquetService;

internal sealed class Worker(Db db, IAmazonS3 s3, string bucket) : BackgroundService
{
    private const string Scratch = "/scratch";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        foreach (var old in Directory.EnumerateDirectories(Scratch, "attempt-*")) Directory.Delete(old, true);
        using var busy = new SemaphoreSlim(1);
        await using var connection = await Messaging.ConnectAsync("worker", stoppingToken);
        bool started = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Messaging.WaitForRecoveryAsync(connection, stoppingToken);
                await using var channel = await Messaging.OpenAsync(connection, stoppingToken);
                var consumer = new AsyncEventingBasicConsumer(channel);
                var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                consumer.UnregisteredAsync += (_, _) =>
                {
                    // Connection shutdown also unregisters the consumer. Recovery registers it again.
                    if (connection.IsOpen) cancelled.TrySetResult();
                    return Task.CompletedTask;
                };
                consumer.ReceivedAsync += async (_, message) =>
                {
                    await busy.WaitAsync(CancellationToken.None);
                    try
                    {
                        // A delivery racing basic.cancel is returned by closing the connection.
                        if (!stoppingToken.IsCancellationRequested) await HandleAsync(channel, message);
                    }
                    catch (RabbitMQ.Client.Exceptions.AlreadyClosedException) when (!connection.IsOpen)
                    {
                        // An ack on the old channel cannot succeed. Redelivery sees the saved state.
                        Log.Write(logger: "RabbitMQ.Client");
                    }
                    catch (Exception error) { Messaging.Error(error); }
                    finally { busy.Release(); }
                };
                const string tag = "parquet-worker";
                await channel.BasicConsumeAsync("conversions", false, tag, false, false, null, consumer, stoppingToken);
                started = true;
                try
                {
                    while (!cancelled.Task.IsCompleted)
                    {
                        await Messaging.WaitForRecoveryAsync(connection, stoppingToken);
                        if (!channel.IsOpen) break;
                        await Task.Delay(1000, stoppingToken);
                    }
                }
                finally
                {
                    try
                    {
                        if (channel.IsOpen && !cancelled.Task.IsCompleted)
                            await channel.BasicCancelAsync(tag, cancellationToken: CancellationToken.None);
                    }
                    finally
                    {
                        await busy.WaitAsync(CancellationToken.None);
                        busy.Release();
                    }
                }
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested && (started || !connection.IsOpen))
            {
                Messaging.Error(error);
                await Task.Delay(1000, stoppingToken);
            }
        }
    }

    internal static Guid? JobId(ReadOnlyMemory<byte> body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Any(p => !p.NameEquals("job_id")) ||
                !root.TryGetProperty("job_id", out var value) || value.ValueKind != JsonValueKind.String) return null;
            // TryGetProperty returns the last duplicate, as json.loads does.
            return PyCompat.Uuid(value.GetString()!);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException) { return null; }
    }

    private async Task HandleAsync(IChannel channel, BasicDeliverEventArgs message)
    {
        if (JobId(message.Body) is not Guid id)
        {
            await channel.BasicRejectAsync(message.DeliveryTag, requeue: false);
            return;
        }
        string correlation = message.BasicProperties.Headers?.TryGetValue("x-correlation-id", out var header) == true
            && header is byte[] bytes ? Encoding.UTF8.GetString(bytes) : "";
        var log = new Log(correlation) { JobId = id.ToString() };
        try
        {
            if (await Jobs.ClaimAsync(db, id) is { } job)
            {
                log = new(job.CorrelationId) { JobId = id.ToString(), ClientId = job.ClientId };
                await ProcessAsync(job, log);
            }
        }
        catch (Exception error)
        {
            Log.Write(log, message: error.GetType().Name);
            await Task.Delay(1000);
        }
        // The database owns retries. Duplicate notifications and failed claims are acked too.
        await channel.BasicAckAsync(message.DeliveryTag, multiple: false);
    }

    private async Task<bool> SaveAsync(Job job, Outcome outcome, Log log, CancellationToken token)
    {
        await using var conn = await db.OpenConnectionAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        bool saved = await Jobs.FinishAsync(tx, job, outcome, log, token);
        await tx.CommitAsync(token);
        return saved;
    }

    private sealed class ChildTimeout : Exception;

    internal static Outcome? Failure(Exception error, bool expired) => error switch
    {
        ChildTimeout or OperationCanceledException when expired || error is ChildTimeout =>
            new(Error: new("conversion_timeout", "Conversion timed out.", "Submit a smaller file.")),
        NpgsqlException or AmazonServiceException or AmazonClientException or HttpRequestException or
        IOException or UnauthorizedAccessException or Win32Exception or OperationCanceledException or TimeoutException =>
            new(Error: new(error is NpgsqlException ? "database_unavailable" : "storage_unavailable",
                "The worker could not access storage.", "Check service health."), Retry: true),
        _ => null
    };

    private async Task ProcessAsync(Job job, Log log)
    {
        // This budget is independent of SIGTERM. Losing the lease cancels only the work.
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(1500));
        using var work = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
        string folder = Path.Join(Scratch, "attempt-" + Path.GetRandomFileName());
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var conversion = ConvertAsync(job, folder, work.Token);
        try
        {
            while (await Task.WhenAny(conversion, Task.Delay(30000, budget.Token)) != conversion)
            {
                budget.Token.ThrowIfCancellationRequested();
                if (!await Jobs.RenewAsync(db, job, budget.Token)) return;
            }
            var result = await conversion;
            if (!await SaveAsync(job, result, log, budget.Token) && result.Output != null)
                await s3.DeleteObjectAsync(bucket, result.Output.Key, budget.Token);
        }
        catch (Exception error) when (Failure(error, budget.IsCancellationRequested) is { } failure)
        {
            await SaveAsync(job, failure, log, CancellationToken.None);
        }
        finally
        {
            await work.CancelAsync();
            await ((Task)conversion).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            Directory.Delete(folder, true);
        }
    }

    private static async Task<int> RunChildAsync(string[] args, string folder, CancellationToken token)
    {
        var start = new ProcessStartInfo(args[0])
        {
            WorkingDirectory = folder,
            UseShellExecute = false,
            RedirectStandardError = true
        };
        foreach (string arg in args.Skip(1)) start.ArgumentList.Add(arg);
        token.ThrowIfCancellationRequested();
        using var child = Process.Start(start) ?? throw new Win32Exception();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(900));
        var discard = child.StandardError.BaseStream.CopyToAsync(Stream.Null, CancellationToken.None);
        try { await child.WaitForExitAsync(limit.Token); }
        catch (OperationCanceledException) when (limit.IsCancellationRequested) { throw new ChildTimeout(); }
        finally
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync(CancellationToken.None);
            await discard;
        }
        return child.ExitCode;
    }

    private async Task<Outcome> ConvertAsync(Job job, string folder, CancellationToken token)
    {
        using (var input = await s3.GetObjectAsync(bucket, job.InputKey, token))
        await using (var file = File.Create(Path.Join(folder, "input")))
            await input.ResponseStream.CopyToAsync(file, 1 << 20, token);
        int code = await RunChildAsync(job.CommandLine!, folder, token);
        string path = Path.Join(folder, "report.json");
        if (code is not (0 or 2) || !File.Exists(path))
            return new(Error: new("converter_crashed", $"Converter exited with code {code}.", "Replay the stored command."));
        await using var report = File.OpenRead(path);
        using var doc = await JsonDocument.ParseAsync(report, cancellationToken: token);
        var data = doc.RootElement;
        if (code == 2)
        {
            var error = data.GetProperty("error");
            return new(Error: new(error.GetProperty("code").GetString()!, error.GetProperty("message").GetString()!,
                error.GetProperty("hint").GetString()!, error.GetProperty("line").Deserialize<long?>(),
                error.GetProperty("column").GetString()));
        }
        string key = $"results/{job.Id}/attempt-{job.Attempt}.parquet";
        await using var output = File.OpenRead(Path.Join(folder, "output.parquet"));
        var reader = PipeReader.Create(output, new StreamPipeReaderOptions(bufferSize: 1 << 20));
        try
        {
            var (size, sha) = await Storage.UploadAsync(s3, bucket, key, reader, long.MaxValue, token);
            return new(new(key, size, sha, data.GetProperty("rows").GetInt64(), data.GetProperty("schema").GetRawText()));
        }
        finally { await reader.CompleteAsync(); }
    }
}
