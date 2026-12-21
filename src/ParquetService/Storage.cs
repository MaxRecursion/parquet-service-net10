using System.Buffers;
using System.IO.Pipelines;
using System.Security.Cryptography;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using ParquetService.Convert;

namespace ParquetService;

internal static class Storage
{
    private sealed class ClientFactory : Amazon.Runtime.HttpClientFactory
    {
        public override HttpClient CreateHttpClient(IClientConfig clientConfig) =>
            new(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(5), AllowAutoRedirect = false })
            { Timeout = TimeSpan.FromSeconds(30) };
    }

    internal static AmazonS3Client Open(string endpoint) =>
        new(Db.Required("AWS_ACCESS_KEY_ID"), Db.Required("AWS_SECRET_ACCESS_KEY"), new AmazonS3Config
        {
            ServiceURL = endpoint,
            AuthenticationRegion = "us-east-1",
            ForcePathStyle = true,
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
            HttpClientFactory = new ClientFactory(),
            Timeout = TimeSpan.FromSeconds(30),
            MaxErrorRetry = 4
        });

    internal static async Task DownloadAsync(IAmazonS3 s3, string bucket, string key, string folder, CancellationToken token)
    {
        using var input = await s3.GetObjectAsync(bucket, key, token);
        await using var file = new FileStream(Path.Join(folder, "input"), FileMode.CreateNew, FileAccess.Write);
        await input.ResponseStream.CopyToAsync(file, 1 << 20, token);
    }

    // Include synchronous SDK argument validation, but preserve client disconnects.
    internal static async Task<T> CallAsync<T>(Func<Task<T>> call, CancellationToken token)
    {
        try { return await call(); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is not (AmazonServiceException or AmazonClientException))
        {
            throw new AmazonClientException("Storage call failed", error);
        }
    }

    internal static async Task<(long Size, string Sha256)> UploadAsync(IAmazonS3 s3, string bucket, string key,
        PipeReader source, long maxBytes, CancellationToken token, int partSize = 16 << 20)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = [];
        int filled = 0;
        long size = 0;
        List<PartETag> parts = [];
        // Obtain the upload id even if the client disconnects, so we can abort below.
        var upload = await CallAsync(() => s3.InitiateMultipartUploadAsync(new InitiateMultipartUploadRequest
        {
            BucketName = bucket,
            Key = key
        }, CancellationToken.None), CancellationToken.None);

        async Task FlushAsync()
        {
            int number = parts.Count + 1;
            using var stream = new MemoryStream(buffer, 0, filled, writable: false, publiclyVisible: true);
            var part = await CallAsync(() => s3.UploadPartAsync(new UploadPartRequest
            {
                BucketName = bucket,
                Key = key,
                UploadId = upload.UploadId,
                PartNumber = number,
                InputStream = stream,
                PartSize = filled,
                UseChunkEncoding = false
            }, token), token);
            parts.Add(new PartETag(number, part.ETag));
            filled = 0;
        }

        try
        {
            token.ThrowIfCancellationRequested();
            while (true)
            {
                var read = await source.ReadAsync(token);
                var chunk = read.Buffer;
                try
                {
                    if (read.IsCanceled) throw new OperationCanceledException(token);
                    size += chunk.Length;
                    if (size > maxBytes && key.StartsWith("inputs/", StringComparison.Ordinal))
                        throw new ConversionError("body_too_large");
                    while (!chunk.IsEmpty)
                    {
                        int n = (int)Math.Min(partSize - filled, chunk.Length);
                        if (filled + n > buffer.Length)
                            Array.Resize(ref buffer, Math.Min(partSize, Math.Max(filled + n, buffer.Length * 2)));
                        chunk.Slice(0, n).CopyTo(buffer.AsSpan(filled));
                        hash.AppendData(buffer, filled, n);
                        filled += n;
                        chunk = chunk.Slice(n);
                        if (filled == partSize) await FlushAsync();
                    }
                }
                finally { source.AdvanceTo(read.Buffer.End); }
                if (read.IsCompleted) break;
            }
            if (filled > 0 || parts.Count == 0) await FlushAsync();
            await CallAsync(() => s3.CompleteMultipartUploadAsync(new CompleteMultipartUploadRequest
            {
                BucketName = bucket,
                Key = key,
                UploadId = upload.UploadId,
                PartETags = parts
            }, token), token);
            return (size, System.Convert.ToHexStringLower(hash.GetHashAndReset()));
        }
        catch
        {
            try
            {
                await s3.AbortMultipartUploadAsync(bucket, key, upload.UploadId, CancellationToken.None);
            }
            catch (Exception) { /* Cleanup must never replace the original failure. */ }
            throw;
        }
    }
}
