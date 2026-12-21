using System.IO.Pipelines;
using System.Security.Cryptography;
using System.Text;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;

namespace ParquetService.Tests;

public sealed class StorageTests
{
    private sealed class FakeS3(string? fail = null, Action? onInitiate = null) : AmazonS3Client("unused", "unused", Amazon.RegionEndpoint.USEast1)
    {
        internal List<string> Parts { get; } = [];
        internal int Completed { get; private set; }
        internal int Aborted { get; private set; }
        internal readonly AmazonS3Exception Failure = new("original");
        internal byte[]? Buffer { get; private set; }
        internal List<long> Sizes { get; } = [];

        public override Task<InitiateMultipartUploadResponse> InitiateMultipartUploadAsync(
            InitiateMultipartUploadRequest request, CancellationToken cancellationToken = default)
        {
            onInitiate?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new InitiateMultipartUploadResponse { UploadId = "test" });
        }

        public override Task<UploadPartResponse> UploadPartAsync(UploadPartRequest request, CancellationToken cancellationToken = default)
        {
            var stream = Assert.IsType<MemoryStream>(request.InputStream);
            Buffer ??= stream.GetBuffer();
            Assert.Same(Buffer, stream.GetBuffer());
            Assert.Equal(Sizes.Count + 1, request.PartNumber);
            Sizes.Add(stream.Length);
            if (stream.Length <= 16) Parts.Add(Encoding.ASCII.GetString(stream.ToArray()));
            if (fail == "part") throw Failure;
            return Task.FromResult(new UploadPartResponse { ETag = "etag" });
        }

        public override Task<CompleteMultipartUploadResponse> CompleteMultipartUploadAsync(
            CompleteMultipartUploadRequest request, CancellationToken cancellationToken = default)
        {
            Assert.Equal(Sizes.Count, request.PartETags.Count);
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

    [Fact]
    public async Task DisconnectDuringInitiationAbortsTheReturnedUpload()
    {
        using var disconnect = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var s3 = new FakeS3(onInitiate: disconnect.Cancel);
        var pipe = new Pipe();
        await pipe.Writer.CompleteAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Storage.UploadAsync(s3, "bucket", "inputs/file", pipe.Reader, 16, disconnect.Token));
        Assert.Empty(s3.Parts);
        Assert.Equal(0, s3.Completed);
        Assert.Equal(1, s3.Aborted);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(16385)]
    [InlineData((16 << 20) + 1)]
    public async Task BufferGrowsWithInputAndStopsAtOnePart(int bytes)
    {
        using var s3 = new FakeS3();
        var token = TestContext.Current.CancellationToken;
        var pipe = new Pipe();
        var upload = Storage.UploadAsync(s3, "bucket", "inputs/file", pipe.Reader, bytes, token);
        byte[] block = new byte[16384];
        for (int left = bytes; left > 0; left -= block.Length)
            await pipe.Writer.WriteAsync(block.AsMemory(0, Math.Min(block.Length, left)), token);
        await pipe.Writer.CompleteAsync();
        await upload;
        const int part = 16 << 20;
        Assert.InRange(s3.Buffer!.Length, Math.Min(bytes, part), Math.Min(bytes * 2, part));
        Assert.Equal(bytes > part ? [part, 1L] : new long[] { bytes }, s3.Sizes);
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
