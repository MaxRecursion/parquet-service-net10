using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Amazon.S3;
using RabbitMQ.Client;

namespace ParquetService;

internal sealed record Delivery(long Id, string Exchange, string Route, string Payload, string Headers, Guid JobId, string ClientId);

internal static class Messaging
{
    internal static async Task<int> RunAsync(string role)
    {
        await using var db = Db.Open();
        await db.CheckSchemaAsync();
        using var s3 = Storage.Open(Db.Required("S3_ENDPOINT"));
        string bucket = Environment.GetEnvironmentVariable("S3_BUCKET") ?? "conversions";
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders().AddProvider(new Log.Diagnostics());
        BackgroundService service = role == "worker" ? new Worker(db, s3, bucket) : new Housekeeper(db, s3, bucket);
        if (role == "worker")
            builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(1190));
        builder.Services.AddHostedService(_ => service);
        await builder.Build().RunAsync();
        // StopHost logs a background fault but RunAsync itself completes normally.
        return service.ExecuteTask?.IsFaulted == true ? 1 : 0;
    }

    internal static void Error(Exception error) => Log.Write(logger: "parquet_service", message: error.GetType().Name);

    internal static async Task<IConnection> ConnectAsync(string role, CancellationToken stop)
    {
        var factory = new ConnectionFactory
        {
            Uri = new Uri(Db.Required("AMQP_URL")),
            ClientProvidedName = $"parquet-service {role}",
            AutomaticRecoveryEnabled = true,
            TopologyRecoveryEnabled = true,
            NetworkRecoveryInterval = TimeSpan.FromSeconds(5)
        };
        // Automatic recovery starts only after the first successful connection.
        while (true)
        {
            try
            {
                var connection = await factory.CreateConnectionAsync(stop);
                connection.ConnectionRecoveryErrorAsync += (_, _) =>
                {
                    ConnectionFailure();
                    return Task.CompletedTask;
                };
                return connection;
            }
            catch (RabbitMQ.Client.Exceptions.BrokerUnreachableException) when (!stop.IsCancellationRequested)
            {
                ConnectionFailure();
                await Task.Delay(5000, stop);
            }
        }
    }

    private static void ConnectionFailure()
    {
        Log.Write(logger: "RabbitMQ.Client");
        Log.Write(logger: "RabbitMQ.Client", level: "WARNING");
    }

    internal static async Task WaitForRecoveryAsync(IConnection connection, CancellationToken stop)
    {
        if (connection.IsOpen) return;
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task ReadyAsync(object sender, RabbitMQ.Client.Events.AsyncEventArgs args)
        {
            recovered.TrySetResult();
            return Task.CompletedTask;
        }
        connection.RecoverySucceededAsync += ReadyAsync;
        try
        {
            if (!connection.IsOpen) await recovered.Task.WaitAsync(stop);
        }
        finally { connection.RecoverySucceededAsync -= ReadyAsync; }
    }

    internal static async Task<IChannel> OpenAsync(IConnection connection, CancellationToken stop)
    {
        var channel = await connection.CreateChannelAsync(new CreateChannelOptions(
            publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true), stop);
        try
        {
            await channel.BasicQosAsync(0, 1, false, stop);
            await channel.QueueDeclareAsync("conversions.dead", true, false, false,
                new Dictionary<string, object?> { ["x-queue-type"] = "quorum" }, cancellationToken: stop);
            await channel.QueueDeclareAsync("conversions", true, false, false, new Dictionary<string, object?>
            {
                ["x-queue-type"] = "quorum",
                ["x-delivery-limit"] = 5,
                ["x-dead-letter-exchange"] = "",
                ["x-dead-letter-routing-key"] = "conversions.dead"
            }, cancellationToken: stop);
            await channel.ExchangeDeclareAsync("parquet.events", ExchangeType.Topic, durable: true, cancellationToken: stop);
            await channel.QueueDeclareAsync("conversions.events", true, false, false, new Dictionary<string, object?>
            {
                ["x-queue-type"] = "quorum",
                ["x-message-ttl"] = 604800000
            }, cancellationToken: stop);
            await channel.QueueBindAsync("conversions.events", "parquet.events", "conversion.*", cancellationToken: stop);
            return channel;
        }
        catch
        {
            await channel.DisposeAsync();
            throw;
        }
    }

    internal static async Task PublishAsync(IChannel channel, Delivery row, CancellationToken stop)
    {
        var headers = JsonSerializer.Deserialize<Dictionary<string, string>>(row.Headers)!;
        var ids = new Log(headers["x-correlation-id"]) { JobId = row.JobId.ToString(), ClientId = row.ClientId };
        await Telemetry.SpanAsync("publish", ActivityKind.Producer, Telemetry.Extract(headers), ids, async () =>
        {
            foreach (var (name, value) in Telemetry.Headers()) headers[name] = value;
            var properties = new BasicProperties
            {
                MessageId = Guid.NewGuid().ToString("N"),
                DeliveryMode = DeliveryModes.Persistent,
                ContentType = "application/json",
                Headers = headers.ToDictionary(p => p.Key, p => (object?)p.Value)
            };
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            // With tracking enabled, returns and negative confirms both throw.
            await channel.BasicPublishAsync(row.Exchange, row.Route, mandatory: true, properties,
                Body(row.Payload), timeout.Token);
        });
    }

    // jsonb supplies json.dumps separators and key order. Escape each UTF-16
    // code unit (including both halves of a surrogate pair) as ensure_ascii does.
    private static byte[] Body(string jsonb)
    {
        var body = new StringBuilder(jsonb.Length);
        foreach (char c in jsonb)
            if (c <= '~') body.Append(c);
            else body.Append(@"\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
        return Encoding.ASCII.GetBytes(body.ToString());
    }
}
