using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Minio;
using Minio.DataModel;
using Minio.DataModel.Args;
using Minio.Exceptions;
using Moq;
using PrintSvc.Settings;
using PrintSvc.Storage;
using Stand.Contracts;

namespace PrintSvc.tests.Storage;

public sealed class PhotoDownloaderTests : IDisposable
{
    private static readonly Guid TestJobId = new("12345678-1234-1234-1234-123456789abc");
    private static readonly byte[] ValidJpegBytes = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10];

    private readonly string _tempDir;

    public PhotoDownloaderTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"printsvc-dl-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, true);
    }

    private PhotoDownloader CreateDownloader(IMinioClient client, string bucket = "photostand", long maxBytes = 50L * 1024 * 1024) =>
        new(
            client,
            Options.Create(new StorageSettings { Bucket = bucket, TempDirectory = _tempDir, MaxFileSizeBytes = maxBytes }),
            NullLogger<PhotoDownloader>.Instance);

    private static T? CreateInstanceNonPublic<T>(params object[] args) =>
        (T?)Activator.CreateInstance(
            typeof(T),
            BindingFlags.Instance | BindingFlags.NonPublic,
            null,
            args,
            null);

    private static void SetupDownloadWritesBytes(Mock<IMinioClient> mock, string expectedFilePath, byte[] bytes)
    {
        mock.Setup(m => m.GetObjectAsync(It.IsAny<GetObjectArgs>(), It.IsAny<CancellationToken>()))
            .Callback<GetObjectArgs, CancellationToken>((_, _) => File.WriteAllBytes(expectedFilePath, bytes))
            .ReturnsAsync(CreateInstanceNonPublic<ObjectStat>()!);
    }

    [Fact]
    public async Task DownloadAsync_DownloadWorks_ReturnsFilePathAndLeavesFileForCaller()
    {
        var mock = new Mock<IMinioClient>();
        var settings = new StorageSettings { Bucket = "photostand", TempDirectory = _tempDir };
        string expectedPath = settings.ResolveSafeTempFilePath(TestJobId, "full/image.jpg");
        SetupDownloadWritesBytes(mock, expectedPath, ValidJpegBytes);

        var downloader = CreateDownloader(mock.Object);
        PrintJobMessage job = new() { JobId = TestJobId, Photos = [new PrintJobPhoto { PhotoStorageKey = "full/image.jpg", Copies = 1 }], StartFromIndex = 0 };

        DownloadResult res = await downloader.DownloadAsync(job, job.Photos[0]);

        Assert.True(res.Success);
        Assert.Equal(expectedPath, res.FilePath);
        Assert.True(File.Exists(expectedPath));
    }

    [Fact]
    public async Task DownloadAsync_RetriesOnTransientHttpError_AndSucceeds()
    {
        int callCount = 0;
        var settings = new StorageSettings { Bucket = "photostand", TempDirectory = _tempDir };
        string expectedPath = settings.ResolveSafeTempFilePath(TestJobId, "full/image.jpg");

        var mock = new Mock<IMinioClient>();
        mock.Setup(m => m.GetObjectAsync(It.IsAny<GetObjectArgs>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                callCount++;
                if (callCount == 1) throw new HttpRequestException("transient network glitch");
                File.WriteAllBytes(expectedPath, ValidJpegBytes);
                return CreateInstanceNonPublic<ObjectStat>()!;
            });

        var downloader = CreateDownloader(mock.Object);
        PrintJobMessage job = new() { JobId = TestJobId, Photos = [new PrintJobPhoto { PhotoStorageKey = "full/image.jpg", Copies = 1 }], StartFromIndex = 0 };

        DownloadResult res = await downloader.DownloadAsync(job, job.Photos[0], maxtries: 3, delay: 0);

        Assert.True(res.Success);
        Assert.Equal(2, callCount);
    }

    [Fact]
    public async Task DownloadAsync_FailsFastOnPermanentObjectNotFound_WithoutRetrying()
    {
        var mock = new Mock<IMinioClient>();
        mock.Setup(m => m.GetObjectAsync(It.IsAny<GetObjectArgs>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ObjectNotFoundException("full/missing.jpg", "not found"));

        var downloader = CreateDownloader(mock.Object);
        PrintJobMessage job = new() { JobId = TestJobId, Photos = [new PrintJobPhoto { PhotoStorageKey = "full/missing.jpg", Copies = 1 }], StartFromIndex = 0 };

        DownloadResult res = await downloader.DownloadAsync(job, job.Photos[0], maxtries: 3, delay: 0);

        Assert.False(res.Success);
        Assert.NotNull(res.Error);
        mock.Verify(m => m.GetObjectAsync(It.IsAny<GetObjectArgs>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task DownloadAsync_ReturnsFalseAndDeletesFile_AfterAllRetriesExhausted()
    {
        var mock = new Mock<IMinioClient>();
        mock.Setup(m => m.GetObjectAsync(It.IsAny<GetObjectArgs>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new MinioException("storage outage"));

        var downloader = CreateDownloader(mock.Object);
        PrintJobMessage job = new() { JobId = TestJobId, Photos = [new PrintJobPhoto { PhotoStorageKey = "full/image.jpg", Copies = 1 }], StartFromIndex = 0 };

        DownloadResult res = await downloader.DownloadAsync(job, job.Photos[0], maxtries: 3, delay: 0);

        Assert.False(res.Success);
        Assert.NotNull(res.Error);
        Assert.Empty(Directory.EnumerateFiles(_tempDir));
        mock.Verify(m => m.GetObjectAsync(It.IsAny<GetObjectArgs>(), It.IsAny<CancellationToken>()), Times.Exactly(3));
    }

    [Fact]
    public async Task DownloadAsync_RejectsInvalidJpegMagicBytes_AndDeletesFile()
    {
        var mock = new Mock<IMinioClient>();
        var settings = new StorageSettings { Bucket = "photostand", TempDirectory = _tempDir };
        string expectedPath = settings.ResolveSafeTempFilePath(TestJobId, "full/fake.jpg");
        SetupDownloadWritesBytes(mock, expectedPath, [0x89, 0x50, 0x4E, 0x47]); // PNG bytes disguised as .jpg

        var downloader = CreateDownloader(mock.Object);
        PrintJobMessage job = new() { JobId = TestJobId, Photos = [new PrintJobPhoto { PhotoStorageKey = "full/fake.jpg", Copies = 1 }], StartFromIndex = 0 };

        DownloadResult res = await downloader.DownloadAsync(job, job.Photos[0], maxtries: 3, delay: 0);

        Assert.False(res.Success);
        Assert.Contains("JPEG", res.Error);
        Assert.False(File.Exists(expectedPath));
        mock.Verify(m => m.GetObjectAsync(It.IsAny<GetObjectArgs>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task DownloadAsync_RejectsOversizedFile_AndDeletesFile()
    {
        var mock = new Mock<IMinioClient>();
        var settings = new StorageSettings { Bucket = "photostand", TempDirectory = _tempDir };
        string expectedPath = settings.ResolveSafeTempFilePath(TestJobId, "full/huge.jpg");
        byte[] oversized = new byte[2048];
        oversized[0] = 0xFF;
        oversized[1] = 0xD8;
        oversized[2] = 0xFF;
        SetupDownloadWritesBytes(mock, expectedPath, oversized);

        var downloader = CreateDownloader(mock.Object, maxBytes: 1024);
        PrintJobMessage job = new() { JobId = TestJobId, Photos = [new PrintJobPhoto { PhotoStorageKey = "full/huge.jpg", Copies = 1 }], StartFromIndex = 0 };

        DownloadResult res = await downloader.DownloadAsync(job, job.Photos[0]);

        Assert.False(res.Success);
        Assert.Contains("maximum allowed size", res.Error);
        Assert.False(File.Exists(expectedPath));
    }

    [Theory]
    [InlineData("photo.png")]
    [InlineData("photo.bmp")]
    [InlineData("photo.gif")]
    [InlineData("photo")]
    [InlineData("evil.exe:stream.jpg")]
    [InlineData("full/CON.jpg")]
    [InlineData("full/NUL.jpeg")]
    public async Task DownloadAsync_RejectsUnsupportedOrUnsafeKeys_WithoutDownloading(string storageKey)
    {
        var mock = new Mock<IMinioClient>();
        var downloader = CreateDownloader(mock.Object);
        PrintJobMessage job = new() { JobId = TestJobId, Photos = [new PrintJobPhoto { PhotoStorageKey = storageKey, Copies = 1 }], StartFromIndex = 0 };

        DownloadResult res = await downloader.DownloadAsync(job, job.Photos[0]);

        Assert.False(res.Success);
        Assert.NotNull(res.Error);
        mock.Verify(m => m.GetObjectAsync(It.IsAny<GetObjectArgs>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("photo.jpg")]
    [InlineData("photo.jpeg")]
    [InlineData("photo.JPG")]
    [InlineData("photo.JPEG")]
    public async Task DownloadAsync_AcceptsJpegExtensions(string storageKey)
    {
        var mock = new Mock<IMinioClient>();
        var settings = new StorageSettings { Bucket = "photostand", TempDirectory = _tempDir };
        string expectedPath = settings.ResolveSafeTempFilePath(TestJobId, storageKey);
        SetupDownloadWritesBytes(mock, expectedPath, ValidJpegBytes);

        var downloader = CreateDownloader(mock.Object);
        PrintJobMessage job = new() { JobId = TestJobId, Photos = [new PrintJobPhoto { PhotoStorageKey = storageKey, Copies = 1 }], StartFromIndex = 0 };

        DownloadResult res = await downloader.DownloadAsync(job, job.Photos[0]);

        Assert.True(res.Success);
    }

    [Fact]
    public void CleanupOrphanedTempFiles_RemovesLeftoverFiles()
    {
        File.WriteAllBytes(Path.Combine(_tempDir, "orphan1.jpg"), ValidJpegBytes);
        File.WriteAllBytes(Path.Combine(_tempDir, "orphan2.jpg"), ValidJpegBytes);

        var downloader = CreateDownloader(new Mock<IMinioClient>().Object);
        downloader.CleanupOrphanedTempFiles();

        Assert.Empty(Directory.EnumerateFiles(_tempDir));
    }

    [Fact]
    public async Task PingAsync_WhenBucketExists_DoesNotThrow()
    {
        var mock = new Mock<IMinioClient>();
        mock.Setup(m => m.BucketExistsAsync(It.IsAny<BucketExistsArgs>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var downloader = CreateDownloader(mock.Object);
        await downloader.PingAsync();
    }

    [Fact]
    public async Task PingAsync_WhenBucketDoesNotExist_Throws()
    {
        var mock = new Mock<IMinioClient>();
        mock.Setup(m => m.BucketExistsAsync(It.IsAny<BucketExistsArgs>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var downloader = CreateDownloader(mock.Object);
        await Assert.ThrowsAsync<InvalidOperationException>(() => downloader.PingAsync());
    }
}
