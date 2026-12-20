using System.IO.Pipelines;
using System.Security.Cryptography;
using System.Text;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;

namespace ParquetService.Tests;

public sealed class StorageTests
{
    private sealed class FakeS3(string? fail = null) : AmazonS3Client("unused", "unused", Amazon.RegionEndpoint.USEast1)
    {
        internal List<string> Parts { get; } = [];
        internal int Completed { get; private set; }
        internal int Aborted { get; private set; }
        internal readonly AmazonS3Exception Failure = new("original");
        private byte[]? buffer;

        public override Task<InitiateMultipartUploadResponse> InitiateMultipartUploadAsync(
            InitiateMultipartUploadRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new InitiateMultipartUploadResponse { UploadId = "test" });

        public override Task<UploadPartResponse> UploadPartAsync(UploadPartRequest request, CancellationToken cancellationToken = default)
        {
            var stream = Assert.IsType<MemoryStream>(request.InputStream);
            buffer ??= stream.GetBuffer();
            Assert.Same(buffer, stream.GetBuffer());
            Assert.Equal(Parts.Count + 1, request.PartNumber);
            Parts.Add(Encoding.ASCII.GetString(stream.ToArray()));
            if (fail == "part") throw Failure;
            return Task.FromResult(new UploadPartResponse { ETag = "etag" });
        }

        public override Task<CompleteMultipartUploadResponse> CompleteMultipartUploadAsync(
            CompleteMultipartUploadRequest request, CancellationToken cancellationToken = default)
        {
            Assert.Equal(Parts.Count, request.PartETags.Count);
            if (fail == "complete") throw Failure;
            Completed++;
            return Task.FromResult(new CompleteMultipartUploadResponse());
        }

        public override Task<AbortMultipartUploadResponse> AbortMultipartUploadAsync(string bucketName, string key,
            string uploadId, CancellationToken cancellationToken = default)
        {
            Assert.Equal(("bucket", "inputs/file", "test"), (bucketName, key, uploadId));
            Assert.False(cancellationToken.CanBeCanceled);
            Aborted++;
            if (fail == "abort") throw Failure;
            return Task.FromResult(new AbortMultipartUploadResponse());
        }
    }

    [Fact]
    public async Task NonAwsFailuresAreClassifiedAtTheCallSite()
    {
        var token = TestContext.Current.CancellationToken;
        foreach (var error in new Exception[] { new ArgumentNullException("key"), new TimeoutException() })
        {
            var sync = await Assert.ThrowsAsync<AmazonClientException>(() => Storage.CallAsync<int>(() => throw error, token));
            var asyncFailure = await Assert.ThrowsAsync<AmazonClientException>(() => Storage.CallAsync(() => Task.FromException<int>(error), token));
            Assert.Same(error, sync.InnerException);
            Assert.Same(error, asyncFailure.InnerException);
        }
        var cancelled = new CancellationToken(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Storage.CallAsync(() => Task.FromCanceled<int>(cancelled), cancelled));
    }

    [Theory]
    [InlineData("abcdefghi", "abcd|efgh|i")]
    [InlineData("abcdefgh", "abcd|efgh")]
    [InlineData("", "")]
    public async Task ReusesBuffer(string text, string parts)
    {
        using var s3 = new FakeS3();
        byte[] data = Encoding.ASCII.GetBytes(text);
        var pipe = new Pipe();
        var upload = Storage.UploadAsync(s3, "bucket", "inputs/file", pipe.Reader, 16, TestContext.Current.CancellationToken, 4);
        if (data.Length > 0)
        {
            await pipe.Writer.WriteAsync(data.AsMemory(0, 1), TestContext.Current.CancellationToken);
            await pipe.Writer.WriteAsync(data.AsMemory(1), TestContext.Current.CancellationToken);
        }
        await pipe.Writer.CompleteAsync();
        Assert.Equal(((long)data.Length, System.Convert.ToHexStringLower(SHA256.HashData(data))), await upload);
        Assert.Equal(parts.Split('|'), s3.Parts);
        Assert.Equal(1, s3.Completed);
        Assert.Equal(0, s3.Aborted);
    }

    [Theory]
    [InlineData("part")]
    [InlineData("complete")]
    [InlineData("abort")]
    public async Task AbortsAndPreservesOriginal(string failure)
    {
        using var s3 = new FakeS3(failure);
        var pipe = new Pipe();
        var original = new IOException();
        await pipe.Writer.WriteAsync("data"u8.ToArray(), TestContext.Current.CancellationToken);
        var upload = Storage.UploadAsync(s3, "bucket", "inputs/file", pipe.Reader, 16, TestContext.Current.CancellationToken, 4);
        await pipe.Writer.CompleteAsync(failure == "abort" ? original : null);
        var error = await Record.ExceptionAsync(() => upload);
        Assert.Same(failure == "abort" ? (Exception)original : s3.Failure, error);
        Assert.Equal("data", Assert.Single(s3.Parts));
        Assert.Equal(1, s3.Aborted);
        Assert.Equal(0, s3.Completed);
    }
}
