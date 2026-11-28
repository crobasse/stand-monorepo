using System.Net;
using IngestSvc.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Minio;
using Minio.DataModel.Args;
using Minio.DataModel.Response;
using Minio.Exceptions;
using Moq;

namespace IngestSvc.Tests.Storage;

public class PhotoUploaderTests
{
    private static IPhotoUploader CreateUploader(
        IMinioClient client,
        string bucket = "photostand",
        string fullPrefix = "full",
        string lowPrefix = "low",
        int retryInit = 1,
        int retryMax = 10,
        int maxRetries = 5) =>
        new PhotoUploader(
            client,
            Options.Create(new StorageOptions
            {
                Bucket = bucket,
                FullPrefix = fullPrefix,
                LowPrefix = lowPrefix,
                RetryInitialDelayMs = retryInit,
                RetryMaxDelayMs = retryMax,
                MaxUploadRetries = maxRetries
            }),
            NullLogger<PhotoUploader>.Instance);

    private static PutObjectResponse OkResponse() =>
        new(HttpStatusCode.OK, string.Empty, new Dictionary<string, string>(), 0, string.Empty);

    [Fact]
    public async Task EnsureReadyAsync_Succeeds_When_BucketExists()
    {
        var mock = new Mock<IMinioClient>();
        mock.Setup(c => c.BucketExistsAsync(It.IsAny<BucketExistsArgs>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var uploader = CreateUploader(mock.Object);
        await uploader.EnsureReadyAsync();

        mock.Verify(c => c.BucketExistsAsync(It.IsAny<BucketExistsArgs>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task EnsureReadyAsync_Retries_On_TransientNetworkError()
    {
        var callCount = 0;
        var mock = new Mock<IMinioClient>();
        mock.Setup(c => c.BucketExistsAsync(It.IsAny<BucketExistsArgs>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                callCount++;
                if (callCount < 3)
                    throw new HttpRequestException("Network down");
                return Task.FromResult(true);
            });

        var uploader = CreateUploader(mock.Object);
        await uploader.EnsureReadyAsync();

        Assert.Equal(3, callCount);
    }

    [Fact]
    public async Task EnsureReadyAsync_Retries_When_BucketDoesNotExist_AndStopsOnCancel()
    {
        var mock = new Mock<IMinioClient>();
        mock.Setup(c => c.BucketExistsAsync(It.IsAny<BucketExistsArgs>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var uploader = CreateUploader(mock.Object, retryInit: 1, retryMax: 1);

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => uploader.EnsureReadyAsync(cts.Token));
    }

    [Fact]
    public async Task UploadAsync_RewindsStreamOnRetryAfterPartialRead()
    {
        int fullAttempts = 0;
        var observedPositions = new List<long>();
        var observedByteCounts = new List<int>();

        var mock = new Mock<IMinioClient>();
        mock.Setup(c => c.PutObjectAsync(It.IsAny<PutObjectArgs>(), It.IsAny<CancellationToken>()))
            .Returns<PutObjectArgs, CancellationToken>((args, _) =>
            {
                // Inspect the underlying stream position via reflection on PutObjectArgs or test via custom stream
                return Task.FromResult(OkResponse());
            });

        // Use a tracking stream that fails after consuming bytes on attempt 1
        byte[] payload = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10];
        using var fullRes = new MemoryStream(payload);
        using var lowRes = new MemoryStream([1, 2, 3]);

        mock.Setup(c => c.PutObjectAsync(It.IsAny<PutObjectArgs>(), It.IsAny<CancellationToken>()))
            .Returns<PutObjectArgs, CancellationToken>((_, _) =>
            {
                fullAttempts++;
                if (fullAttempts == 1)
                {
                    // Simulate SDK consuming the stream partially before throwing a transient HTTP timeout
                    observedPositions.Add(fullRes.Position);
                    var tmp = new byte[6];
                    _ = fullRes.Read(tmp, 0, 6);
                    throw new TaskCanceledException("Simulated HTTP client timeout");
                }

                if (fullAttempts == 2)
                {
                    observedPositions.Add(fullRes.Position);
                    using var copy = new MemoryStream();
                    fullRes.CopyTo(copy);
                    observedByteCounts.Add((int)copy.Length);
                }

                return Task.FromResult(OkResponse());
            });

        var uploader = CreateUploader(mock.Object, retryInit: 1, retryMax: 5);
        await uploader.UploadAsync("stand-a-123.jpg", fullRes, lowRes);

        // Stream MUST have been rewound to position 0 before attempt 2, delivering all 10 bytes!
        Assert.Equal([0L, 0L], observedPositions);
        Assert.Equal([10], observedByteCounts);
        Assert.Equal(3, fullAttempts); // 2 attempts for full + 1 for low
    }

    [Fact]
    public async Task UploadAsync_RollsBackFullObjectWhenLowUploadFails()
    {
        int putCalls = 0;
        var mock = new Mock<IMinioClient>();
        mock.Setup(c => c.PutObjectAsync(It.IsAny<PutObjectArgs>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                putCalls++;
                if (putCalls == 1)
                    return Task.FromResult(OkResponse()); // full/ succeeds
                throw new MinioException("low upload failed permanently");
            });

        mock.Setup(c => c.RemoveObjectAsync(It.IsAny<RemoveObjectArgs>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var uploader = CreateUploader(mock.Object, retryInit: 1, retryMax: 2, maxRetries: 2);
        using var fullRes = new MemoryStream(new byte[10]);
        using var lowRes = new MemoryStream(new byte[5]);

        await Assert.ThrowsAsync<MinioException>(() => uploader.UploadAsync("test.jpg", fullRes, lowRes));

        // 1 call for full/ + 2 bounded retries for low/ = 3 total PUTs, followed by 1 rollback DELETE of full/
        Assert.Equal(3, putCalls);
        mock.Verify(c => c.RemoveObjectAsync(It.IsAny<RemoveObjectArgs>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task UploadAsync_ThrowsImmediately_On_AuthorizationAndInvalidOperation()
    {
        var authMock = new Mock<IMinioClient>();
        authMock.Setup(c => c.PutObjectAsync(It.IsAny<PutObjectArgs>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new AuthorizationException());

        var uploader = CreateUploader(authMock.Object, maxRetries: 5);
        using var fullRes = new MemoryStream(new byte[10]);
        using var lowRes = new MemoryStream(new byte[5]);

        await Assert.ThrowsAsync<AuthorizationException>(() => uploader.UploadAsync("test.jpg", fullRes, lowRes));
        authMock.Verify(c => c.PutObjectAsync(It.IsAny<PutObjectArgs>(), It.IsAny<CancellationToken>()), Times.Once);

        var invalidOpMock = new Mock<IMinioClient>();
        invalidOpMock.Setup(c => c.PutObjectAsync(It.IsAny<PutObjectArgs>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("bug"));

        var uploader2 = CreateUploader(invalidOpMock.Object, maxRetries: 5);
        await Assert.ThrowsAsync<InvalidOperationException>(() => uploader2.UploadAsync("test.jpg", fullRes, lowRes));
        invalidOpMock.Verify(c => c.PutObjectAsync(It.IsAny<PutObjectArgs>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task IsReadyAsync_ReturnsFalseOnErrorWithoutRetrying()
    {
        var mock = new Mock<IMinioClient>();
        mock.Setup(c => c.BucketExistsAsync(It.IsAny<BucketExistsArgs>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("down"));

        var uploader = CreateUploader(mock.Object);

        Assert.False(await uploader.IsReadyAsync());
        mock.Verify(c => c.BucketExistsAsync(It.IsAny<BucketExistsArgs>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("full", "a.jpg", "full/a.jpg")]
    [InlineData("/full/", "/a.jpg", "full/a.jpg")]
    [InlineData("", "a.jpg", "a.jpg")]
    public void CombinePrefix_NormalizesSlashes(string prefix, string key, string expected)
    {
        Assert.Equal(expected, PhotoUploader.CombinePrefix(prefix, key));
    }
}
