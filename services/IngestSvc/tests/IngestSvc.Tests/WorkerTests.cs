using IngestSvc.Naming;
using IngestSvc.Resizing;
using IngestSvc.Storage;
using IngestSvc.Watching;
using IngestSvc.Watermarking;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;

namespace IngestSvc.Tests;

public class WorkerTests
{
    private static readonly byte[] ValidJpegStub = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46];

    private static IPhotoWatermarker PassthroughWatermarker()
    {
        var mock = new Mock<IPhotoWatermarker>();
        mock.Setup(w => w.Apply(It.IsAny<Stream>())).Returns<Stream>(s => s);
        return mock.Object;
    }

    private static byte[] MakeValidJpegBytes(int totalLength = 1024)
    {
        var buf = new byte[Math.Max(totalLength, ValidJpegStub.Length)];
        Array.Copy(ValidJpegStub, buf, ValidJpegStub.Length);
        return buf;
    }

    [Fact]
    public async Task WaitForFileReady_Returns_When_File_Size_Is_Stable()
    {
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(path, MakeValidJpegBytes());
            await Worker.WaitForFileReadyAsync(path, maxAttempts: 3, delayMs: 50);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public async Task WaitForFileReady_Throws_When_File_Is_Empty()
    {
        var path = Path.GetTempFileName();
        try
        {
            await Assert.ThrowsAsync<TimeoutException>(
                () => Worker.WaitForFileReadyAsync(path, maxAttempts: 3, delayMs: 50));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public async Task ProcessFileAsync_OnSuccess_MovesToProcessedAndForwardsCancellationToken()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var srcPath = Path.Combine(tempDir, "test.jpg");
            await File.WriteAllBytesAsync(srcPath, MakeValidJpegBytes());

            var processedDir = Path.Combine(tempDir, "processed");
            var failedDir = Path.Combine(tempDir, "failed");
            Directory.CreateDirectory(processedDir);
            Directory.CreateDirectory(failedDir);

            using var cts = new CancellationTokenSource();
            CancellationToken observedToken = default;

            var uploaderMock = new Mock<IPhotoUploader>();
            uploaderMock.Setup(u => u.UploadAsync(It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<Stream>(), It.IsAny<CancellationToken>()))
                .Callback<string, Stream, Stream, CancellationToken>((_, _, _, ct) => observedToken = ct)
                .Returns(Task.CompletedTask);

            var worker = CreateWorker(tempDir, processedDir, failedDir, uploaderMock.Object);
            await worker.ProcessFileAsync(srcPath, cts.Token, readinessMaxAttempts: 5, readinessDelayMs: 20);

            Assert.Equal(cts.Token, observedToken);
            Assert.False(File.Exists(srcPath));
            Assert.True(File.Exists(Path.Combine(processedDir, "test.jpg")));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task ProcessFileAsync_DoesNotOverwriteExistingProcessedFile()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var processedDir = Path.Combine(tempDir, "processed");
            var failedDir = Path.Combine(tempDir, "failed");
            Directory.CreateDirectory(processedDir);
            Directory.CreateDirectory(failedDir);

            var existingArchive = Path.Combine(processedDir, "IMG_0001.jpg");
            await File.WriteAllBytesAsync(existingArchive, [1, 2, 3]);

            var srcPath = Path.Combine(tempDir, "IMG_0001.jpg");
            await File.WriteAllBytesAsync(srcPath, MakeValidJpegBytes());

            var uploaderMock = new Mock<IPhotoUploader>();
            uploaderMock.Setup(u => u.UploadAsync(It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<Stream>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);

            var worker = CreateWorker(tempDir, processedDir, failedDir, uploaderMock.Object);
            await worker.ProcessFileAsync(srcPath, readinessMaxAttempts: 5, readinessDelayMs: 20);

            Assert.Equal([1, 2, 3], await File.ReadAllBytesAsync(existingArchive));
            Assert.Equal(2, Directory.GetFiles(processedDir).Length);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task ProcessFileAsync_WhenInvalidJpegHeaderOrOversized_MovesToFailedWithoutUploading()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var processedDir = Path.Combine(tempDir, "processed");
            var failedDir = Path.Combine(tempDir, "failed");
            Directory.CreateDirectory(processedDir);
            Directory.CreateDirectory(failedDir);

            var corruptPath = Path.Combine(tempDir, "corrupt.jpg");
            await File.WriteAllBytesAsync(corruptPath, new byte[512]); // zeros, not JPEG

            var oversizedPath = Path.Combine(tempDir, "huge.jpg");
            await File.WriteAllBytesAsync(oversizedPath, MakeValidJpegBytes(4096));

            var uploaderMock = new Mock<IPhotoUploader>();
            var worker = CreateWorker(tempDir, processedDir, failedDir, uploaderMock.Object, maxFileSizeBytes: 2048);

            await worker.ProcessFileAsync(corruptPath, readinessMaxAttempts: 5, readinessDelayMs: 20);
            await worker.ProcessFileAsync(oversizedPath, readinessMaxAttempts: 5, readinessDelayMs: 20);

            Assert.True(File.Exists(Path.Combine(failedDir, "corrupt.jpg")));
            Assert.True(File.Exists(Path.Combine(failedDir, "huge.jpg")));
            uploaderMock.Verify(u => u.UploadAsync(It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<Stream>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task ProcessFileAsync_WhenEmptyFileTimesOut_MovesToFailedInsteadOfLoopingForever()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var processedDir = Path.Combine(tempDir, "processed");
            var failedDir = Path.Combine(tempDir, "failed");
            Directory.CreateDirectory(processedDir);
            Directory.CreateDirectory(failedDir);

            var emptyPath = Path.Combine(tempDir, "empty.jpg");
            await File.WriteAllBytesAsync(emptyPath, []);

            var uploaderMock = new Mock<IPhotoUploader>();
            var worker = CreateWorker(tempDir, processedDir, failedDir, uploaderMock.Object);

            await worker.ProcessFileAsync(emptyPath, readinessMaxAttempts: 2, readinessDelayMs: 20);

            Assert.False(File.Exists(emptyPath));
            Assert.True(File.Exists(Path.Combine(failedDir, "empty.jpg")));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task ProcessFileAsync_OnUploadFailure_MovesToFailedPath()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var srcPath = Path.Combine(tempDir, "fail.jpg");
            await File.WriteAllBytesAsync(srcPath, MakeValidJpegBytes());

            var processedDir = Path.Combine(tempDir, "processed");
            var failedDir = Path.Combine(tempDir, "failed");
            Directory.CreateDirectory(processedDir);
            Directory.CreateDirectory(failedDir);

            var uploaderMock = new Mock<IPhotoUploader>();
            uploaderMock.Setup(u => u.UploadAsync(It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<Stream>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new Exception("Upload exploded"));

            var worker = CreateWorker(tempDir, processedDir, failedDir, uploaderMock.Object);
            await worker.ProcessFileAsync(srcPath, readinessMaxAttempts: 5, readinessDelayMs: 20);

            Assert.False(File.Exists(srcPath));
            Assert.True(File.Exists(Path.Combine(failedDir, "fail.jpg")));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task ProcessFileAsync_WhenCancelledDuringUpload_LeavesFileInWatchDirectory()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var srcPath = Path.Combine(tempDir, "shutdown.jpg");
            await File.WriteAllBytesAsync(srcPath, MakeValidJpegBytes());

            var processedDir = Path.Combine(tempDir, "processed");
            var failedDir = Path.Combine(tempDir, "failed");
            Directory.CreateDirectory(processedDir);
            Directory.CreateDirectory(failedDir);

            using var cts = new CancellationTokenSource();
            var uploaderMock = new Mock<IPhotoUploader>();
            uploaderMock.Setup(u => u.UploadAsync(It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<Stream>(), It.IsAny<CancellationToken>()))
                .Returns<string, Stream, Stream, CancellationToken>((_, _, _, ct) =>
                {
                    cts.Cancel();
                    ct.ThrowIfCancellationRequested();
                    return Task.CompletedTask;
                });

            var worker = CreateWorker(tempDir, processedDir, failedDir, uploaderMock.Object);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => worker.ProcessFileAsync(srcPath, cts.Token, readinessMaxAttempts: 5, readinessDelayMs: 20));

            Assert.True(File.Exists(srcPath));
            Assert.Empty(Directory.GetFiles(failedDir));
            Assert.Empty(Directory.GetFiles(processedDir));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task ProcessFileAsync_WhenMoveFails_SecondSweepRetriesMoveWithoutDuplicateUpload()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var srcPath = Path.Combine(tempDir, "movefail.jpg");
            await File.WriteAllBytesAsync(srcPath, MakeValidJpegBytes());

            var missingProcessed = Path.Combine(tempDir, "processed-later");
            var failedDir = Path.Combine(tempDir, "failed");
            Directory.CreateDirectory(failedDir);

            var uploaderMock = new Mock<IPhotoUploader>();
            uploaderMock.Setup(u => u.UploadAsync(It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<Stream>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);

            var worker = CreateWorker(tempDir, missingProcessed, failedDir, uploaderMock.Object);

            // Attempt 1: upload succeeds, move fails because directory does not exist yet
            await worker.ProcessFileAsync(srcPath, readinessMaxAttempts: 5, readinessDelayMs: 20);
            Assert.True(File.Exists(srcPath));

            // Attempt 2: directory now exists -> moves file WITHOUT re-uploading duplicate to S3
            Directory.CreateDirectory(missingProcessed);
            await worker.ProcessFileAsync(srcPath, readinessMaxAttempts: 5, readinessDelayMs: 20);

            Assert.False(File.Exists(srcPath));
            Assert.True(File.Exists(Path.Combine(missingProcessed, "movefail.jpg")));
            uploaderMock.Verify(u => u.UploadAsync(It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<Stream>(), It.IsAny<CancellationToken>()), Times.Once);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task Worker_GracefulShutdown_WaitsForOngoingProcessing()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var processedDir = Path.Combine(tempDir, "processed");
        var failedDir = Path.Combine(tempDir, "failed");
        Directory.CreateDirectory(processedDir);
        Directory.CreateDirectory(failedDir);

        var srcPath = Path.Combine(tempDir, "ongoing.jpg");
        await File.WriteAllBytesAsync(srcPath, MakeValidJpegBytes());

        var uploaderMock = new Mock<IPhotoUploader>();
        var tcs = new TaskCompletionSource();
        bool uploadStarted = false;

        uploaderMock.Setup(u => u.UploadAsync(It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<Stream>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                uploadStarted = true;
                await tcs.Task;
            });

        var worker = CreateWorker(tempDir, processedDir, failedDir, uploaderMock.Object);
        await worker.StartAsync(CancellationToken.None);

        try
        {
            var timeout = DateTime.UtcNow.AddSeconds(5);
            while (!uploadStarted && DateTime.UtcNow < timeout)
                await Task.Delay(50);

            Assert.True(uploadStarted, "Upload never started.");

            var stopTask = worker.StopAsync(CancellationToken.None);
            var delayWait = await Task.WhenAny(stopTask, Task.Delay(300));
            Assert.NotEqual(stopTask, delayWait);

            tcs.SetResult();
            await stopTask;

            Assert.True(File.Exists(Path.Combine(processedDir, "ongoing.jpg")));
        }
        finally
        {
            tcs.TrySetResult();
            await worker.StopAsync(CancellationToken.None);
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task Worker_GracefulShutdown_CancelsPendingInQueue()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var processedDir = Path.Combine(tempDir, "processed");
        var failedDir = Path.Combine(tempDir, "failed");
        Directory.CreateDirectory(processedDir);
        Directory.CreateDirectory(failedDir);

        var uploaderMock = new Mock<IPhotoUploader>();
        var tcs = new TaskCompletionSource();
        int activeUploads = 0;

        uploaderMock.Setup(u => u.UploadAsync(It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<Stream>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                Interlocked.Increment(ref activeUploads);
                await tcs.Task;
            });

        var worker = CreateWorker(tempDir, processedDir, failedDir, uploaderMock.Object);

        for (int i = 0; i < 5; i++)
        {
            await File.WriteAllBytesAsync(Path.Combine(tempDir, $"file_{i}.jpg"), MakeValidJpegBytes(128));
        }

        await worker.StartAsync(CancellationToken.None);

        try
        {
            var timeout = DateTime.UtcNow.AddSeconds(5);
            while (activeUploads < 4 && DateTime.UtcNow < timeout)
                await Task.Delay(50);

            Assert.Equal(4, activeUploads);

            var stopTask = worker.StopAsync(CancellationToken.None);
            tcs.SetResult();
            await stopTask;

            Assert.Equal(4, activeUploads);
        }
        finally
        {
            tcs.TrySetResult();
            await worker.StopAsync(CancellationToken.None);
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task Worker_PeriodicSweep_DetectsNewFileWithoutFileSystemWatcherEvents()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var watchDir = Path.Combine(tempDir, "watch");
        var decoyDir = Path.Combine(tempDir, "decoy");
        var processedDir = Path.Combine(tempDir, "processed");
        var failedDir = Path.Combine(tempDir, "failed");
        Directory.CreateDirectory(watchDir);
        Directory.CreateDirectory(decoyDir);
        Directory.CreateDirectory(processedDir);
        Directory.CreateDirectory(failedDir);

        var uploaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var uploaderMock = new Mock<IPhotoUploader>();
        uploaderMock.Setup(u => u.UploadAsync(It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<Stream>(), It.IsAny<CancellationToken>()))
            .Callback(() => uploaded.TrySetResult())
            .Returns(Task.CompletedTask);

        // Point FileSystemWatcher at an isolated empty folder to simulate Docker Desktop (Windows/macOS)
        // bind mounts where Linux inotify never emits events for host-created files.
        var worker = CreateWorker(
            watchDir,
            processedDir,
            failedDir,
            uploaderMock.Object,
            sweepIntervalMs: 250,
            watcherPathOverride: decoyDir);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            var lateFile = Path.Combine(watchDir, "windows-host-drop.jpg");
            await File.WriteAllBytesAsync(lateFile, MakeValidJpegBytes());

            var completed = await Task.WhenAny(uploaded.Task, Task.Delay(TimeSpan.FromSeconds(5)));
            Assert.Same(uploaded.Task, completed);

            var moveDeadline = DateTime.UtcNow.AddSeconds(2);
            while (!File.Exists(Path.Combine(processedDir, "windows-host-drop.jpg")) && DateTime.UtcNow < moveDeadline)
                await Task.Delay(50);

            Assert.True(File.Exists(Path.Combine(processedDir, "windows-host-drop.jpg")));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    private static Worker CreateWorker(
        string watchDir,
        string processedDir,
        string failedDir,
        IPhotoUploader uploader,
        long maxFileSizeBytes = 50L * 1024 * 1024,
        int sweepIntervalMs = 1500,
        string? watcherPathOverride = null)
    {
        var factoryMock = new Mock<IFileSystemWatcherFactory>();
        factoryMock.Setup(f => f.Create(It.IsAny<string>()))
            .Returns(() => new FileSystemWatcher(watcherPathOverride ?? watchDir));

        var namerMock = new Mock<IPhotoNamer>();
        namerMock.Setup(n => n.Generate()).Returns(() => $"stand-a-{Guid.NewGuid()}.jpg");

        var resizerMock = new Mock<IPhotoResizer>();
        resizerMock.Setup(r => r.Resize(It.IsAny<Stream>())).Returns(() => new MemoryStream(ValidJpegStub));

        return new Worker(
            Mock.Of<ILogger<Worker>>(),
            Options.Create(new WatcherOptions
            {
                Path = watchDir,
                StandId = "stand-a",
                ProcessedPath = processedDir,
                FailedPath = failedDir,
                MaxConcurrency = 4,
                MaxFileSizeBytes = maxFileSizeBytes,
                SweepIntervalMs = sweepIntervalMs
            }),
            factoryMock.Object,
            namerMock.Object,
            resizerMock.Object,
            uploader,
            PassthroughWatermarker());
    }
}
