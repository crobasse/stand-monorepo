using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using PrintSvc.Printer;
using PrintSvc.Publisher;
using PrintSvc.Settings;
using PrintSvc.Storage;
using RabbitMQ.Client;
using Stand.Contracts;

namespace PrintSvc.tests;

public class WorkerTests
{
    private static readonly Guid TestJobId = new("12345678-1234-1234-1234-123456789abc");

    [Fact]
    public void DeserializeJob_ReturnsJob_CaseInsensitive()
    {
        string message = $"{{\"JobId\":\"{TestJobId}\",\"Photos\":[{{\"PhotoStorageKey\":\"full/photo.jpg\",\"Copies\":2}}],\"StartFromIndex\":0}}";

        PrintJobMessage? job = Worker.DeserializeJob(message);

        Assert.NotNull(job);
        Assert.Equal(TestJobId, job.JobId);
        Assert.Single(job.Photos);
        Assert.Equal("full/photo.jpg", job.Photos[0].PhotoStorageKey);
        Assert.Equal(2, job.Photos[0].Copies);
    }

    [Theory]
    [InlineData("{\"jobId\": \"not-a-guid\",\"photos\":[{\"photoStorageKey\":\"events/xxx/photo.jpg\",\"copies\":2}],\"startFromIndex\":0")]
    [InlineData("{\"jobId\": \"not-a-guid\"}")]
    [InlineData("{}")]
    public void DeserializeJob_ReturnsNull_OnInvalidJson(string value)
    {
        PrintJobMessage? job = Worker.DeserializeJob(value);

        Assert.Null(job);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(2)]
    public void ValidateJob_RejectsOutOfBoundsStartFromIndex(int startFromIndex)
    {
        var job = new PrintJobMessage
        {
            JobId = TestJobId,
            Photos = [new PrintJobPhoto { PhotoStorageKey = "full/a.jpg", Copies = 1 }],
            StartFromIndex = startFromIndex
        };

        Assert.NotNull(Worker.ValidateJob(job));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(40000)]
    public void ValidateJob_RejectsInvalidCopies(int copies)
    {
        var job = new PrintJobMessage
        {
            JobId = TestJobId,
            Photos = [new PrintJobPhoto { PhotoStorageKey = "full/a.jpg", Copies = copies }],
            StartFromIndex = 0
        };

        Assert.NotNull(Worker.ValidateJob(job));
    }

    [Fact]
    public void ValidateJob_RejectsEmptyPhotos()
    {
        var job = new PrintJobMessage { JobId = TestJobId, Photos = [], StartFromIndex = 0 };

        Assert.NotNull(Worker.ValidateJob(job));
    }

    [Fact]
    public void CreateErrorResult_HasErrorStatus()
    {
        PrintStatusMessage result = Worker.CreateErrorResult(TestJobId, 2, 5, "print failed");

        Assert.Equal(PrintStatusValues.Error, result.Status);
        Assert.Equal(TestJobId, result.JobId);
        Assert.Equal(2, result.Printed);
        Assert.Equal(5, result.Total);
        Assert.Equal("print failed", result.Error);
    }

    [Fact]
    public async Task ProcessPhotosAsync_HappyPath_EmitsInitialPrintingProgressAndDone()
    {
        string tempDir = CreateTempDir();
        try
        {
            var mockDownloader = CreateSuccessfulDownloader(tempDir);
            var published = new List<PrintStatusMessage>();
            var mockPublisher = CreateCapturingPublisher(published);
            var mockDispatcher = new Mock<IPrintDispatcher>();
            mockDispatcher
                .Setup(d => d.Print(It.IsAny<FileInfo>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<float>(), It.IsAny<float>()))
                .Returns("doc-1");

            var worker = CreateWorker(mockDownloader.Object, mockPublisher.Object, mockDispatcher.Object, tempDir);
            var job = new PrintJobMessage
            {
                JobId = TestJobId,
                Photos =
                [
                    new PrintJobPhoto { PhotoStorageKey = "full/p1.jpg", Copies = 1 },
                    new PrintJobPhoto { PhotoStorageKey = "full/p2.jpg", Copies = 2 },
                    new PrintJobPhoto { PhotoStorageKey = "full/p3.jpg", Copies = 1 }
                ],
                StartFromIndex = 0
            };

            await worker.ProcessPhotosAsync(job, new Mock<IChannel>().Object);

            Assert.Equal(5, published.Count);
            Assert.Equal((PrintStatusValues.Printing, 0, 3), (published[0].Status, published[0].Printed, published[0].Total));
            Assert.Equal((PrintStatusValues.Printing, 1, 3), (published[1].Status, published[1].Printed, published[1].Total));
            Assert.Equal((PrintStatusValues.Printing, 2, 3), (published[2].Status, published[2].Printed, published[2].Total));
            Assert.Equal((PrintStatusValues.Printing, 3, 3), (published[3].Status, published[3].Printed, published[3].Total));
            Assert.Equal((PrintStatusValues.Done, 3, 3), (published[4].Status, published[4].Printed, published[4].Total));
            Assert.Empty(Directory.EnumerateFiles(tempDir));
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    [Fact]
    public async Task ProcessPhotosAsync_WhenDownloadFailsOnSecondPhoto_StopsImmediatelyWithoutOverwritingError()
    {
        string tempDir = CreateTempDir();
        try
        {
            int downloadCalls = 0;
            var mockDownloader = new Mock<IPhotoDownloader>();
            mockDownloader
                .Setup(d => d.DownloadAsync(It.IsAny<PrintJobMessage>(), It.IsAny<PrintJobPhoto>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((PrintJobMessage j, PrintJobPhoto p, int _, int _, CancellationToken _) =>
                {
                    downloadCalls++;
                    if (downloadCalls == 2)
                        return new DownloadResult(false, "download failed");

                    string path = Path.Combine(tempDir, $"{j.JobId:N}_{Path.GetFileName(p.PhotoStorageKey)}");
                    File.WriteAllBytes(path, [0xFF, 0xD8, 0xFF, 0xE0]);
                    return new DownloadResult(true, FilePath: path);
                });

            var published = new List<PrintStatusMessage>();
            var mockPublisher = CreateCapturingPublisher(published);
            var mockDispatcher = new Mock<IPrintDispatcher>();
            mockDispatcher
                .Setup(d => d.Print(It.IsAny<FileInfo>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<float>(), It.IsAny<float>()))
                .Returns("doc-1");

            var worker = CreateWorker(mockDownloader.Object, mockPublisher.Object, mockDispatcher.Object, tempDir);
            var job = new PrintJobMessage
            {
                JobId = TestJobId,
                Photos =
                [
                    new PrintJobPhoto { PhotoStorageKey = "full/p1.jpg", Copies = 1 },
                    new PrintJobPhoto { PhotoStorageKey = "full/p2.jpg", Copies = 1 },
                    new PrintJobPhoto { PhotoStorageKey = "full/p3.jpg", Copies = 1 }
                ],
                StartFromIndex = 0
            };

            await worker.ProcessPhotosAsync(job, new Mock<IChannel>().Object);

            // Photo 3 must NEVER be downloaded or printed after Photo 2 fails
            Assert.Equal(2, downloadCalls);
            Assert.Equal(3, published.Count);
            Assert.Equal((PrintStatusValues.Printing, 0), (published[0].Status, published[0].Printed));
            Assert.Equal((PrintStatusValues.Printing, 1), (published[1].Status, published[1].Printed));
            Assert.Equal((PrintStatusValues.Error, 1), (published[2].Status, published[2].Printed));
            Assert.Equal("download failed", published[2].Error);
            Assert.DoesNotContain(published, r => r.Status == PrintStatusValues.Done);
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    [Fact]
    public async Task ProcessPhotosAsync_WhenPrintFailsOnSecondPhoto_StopsDeletesTempFileAndSuppressesDone()
    {
        string tempDir = CreateTempDir();
        try
        {
            var mockDownloader = CreateSuccessfulDownloader(tempDir);
            var published = new List<PrintStatusMessage>();
            var mockPublisher = CreateCapturingPublisher(published);

            int printCalls = 0;
            var mockDispatcher = new Mock<IPrintDispatcher>();
            mockDispatcher
                .Setup(d => d.Print(It.IsAny<FileInfo>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<float>(), It.IsAny<float>()))
                .Returns(() =>
                {
                    printCalls++;
                    if (printCalls == 2)
                        throw new InvalidOperationException("Printer paper jam");
                    return $"doc-{printCalls}";
                });

            var worker = CreateWorker(mockDownloader.Object, mockPublisher.Object, mockDispatcher.Object, tempDir);
            var job = new PrintJobMessage
            {
                JobId = TestJobId,
                Photos =
                [
                    new PrintJobPhoto { PhotoStorageKey = "full/p1.jpg", Copies = 1 },
                    new PrintJobPhoto { PhotoStorageKey = "full/p2.jpg", Copies = 1 },
                    new PrintJobPhoto { PhotoStorageKey = "full/p3.jpg", Copies = 1 }
                ],
                StartFromIndex = 0
            };

            await worker.ProcessPhotosAsync(job, new Mock<IChannel>().Object);

            Assert.Equal(2, printCalls);
            Assert.Equal(PrintStatusValues.Error, published[^1].Status);
            Assert.Equal(1, published[^1].Printed);
            Assert.Equal("Printer paper jam", published[^1].Error);
            Assert.DoesNotContain(published, r => r.Status == PrintStatusValues.Done);
            Assert.Empty(Directory.EnumerateFiles(tempDir));
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    [Fact]
    public async Task ProcessPhotosAsync_WhenStartFromIndexEqualsCount_PublishesDoneOnly()
    {
        var mockDownloader = new Mock<IPhotoDownloader>();
        var published = new List<PrintStatusMessage>();
        var mockPublisher = CreateCapturingPublisher(published);

        var worker = CreateWorker(mockDownloader.Object, mockPublisher.Object, new Mock<IPrintDispatcher>().Object);
        var job = new PrintJobMessage { JobId = TestJobId, Photos = [new PrintJobPhoto { PhotoStorageKey = "full/photo.jpg", Copies = 1 }], StartFromIndex = 1 };

        await worker.ProcessPhotosAsync(job, new Mock<IChannel>().Object);

        Assert.Single(published);
        Assert.Equal(PrintStatusValues.Done, published[0].Status);
        Assert.Equal(1, published[0].Printed);
        Assert.Equal(1, published[0].Total);
    }

    [Fact]
    public async Task HandleDeliveryAsync_AcksStrictlyAfterProcessingCompletes_AndPropagatesCorrelationId()
    {
        string tempDir = CreateTempDir();
        try
        {
            var events = new List<string>();
            string? observedCorrelationId = null;

            var mockDownloader = CreateSuccessfulDownloader(tempDir);
            var mockPublisher = new Mock<IResultPublisher>();
            mockPublisher
                .Setup(p => p.PublishAsync(It.IsAny<IChannel>(), It.IsAny<PrintStatusMessage>(), It.IsAny<CancellationToken>(), It.IsAny<string?>()))
                .Callback<IChannel, PrintStatusMessage, CancellationToken, string?>((_, r, _, corr) =>
                {
                    events.Add($"publish:{r.Status}");
                    observedCorrelationId = corr;
                })
                .Returns(Task.CompletedTask);

            var mockDispatcher = new Mock<IPrintDispatcher>();
            mockDispatcher
                .Setup(d => d.Print(It.IsAny<FileInfo>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<float>(), It.IsAny<float>()))
                .Callback(() => events.Add("print"))
                .Returns("doc-1");

            var consumeChannel = new Mock<IChannel>();
            consumeChannel
                .Setup(c => c.BasicAckAsync(42, false, It.IsAny<CancellationToken>()))
                .Callback(() => events.Add("ack"))
                .Returns(ValueTask.CompletedTask);

            var worker = CreateWorker(mockDownloader.Object, mockPublisher.Object, mockDispatcher.Object, tempDir);
            byte[] payload = Encoding.UTF8.GetBytes(
                $"{{\"jobId\":\"{TestJobId}\",\"photos\":[{{\"photoStorageKey\":\"full/p1.jpg\",\"copies\":1}}],\"startFromIndex\":0}}");

            await worker.HandleDeliveryAsync(consumeChannel.Object, new Mock<IChannel>().Object, 42, payload, "corr-abc-123", CancellationToken.None);

            Assert.Equal(["publish:printing", "print", "publish:printing", "publish:done", "ack"], events);
            Assert.Equal("corr-abc-123", observedCorrelationId);
            consumeChannel.Verify(c => c.BasicAckAsync(42, false, It.IsAny<CancellationToken>()), Times.Once);
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    [Fact]
    public async Task HandleDeliveryAsync_WhenShutdownCancelsMidJob_NacksWithRequeueAndNeverAcks()
    {
        using var cts = new CancellationTokenSource();
        var mockDownloader = new Mock<IPhotoDownloader>();
        mockDownloader
            .Setup(d => d.DownloadAsync(It.IsAny<PrintJobMessage>(), It.IsAny<PrintJobPhoto>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns<PrintJobMessage, PrintJobPhoto, int, int, CancellationToken>((_, _, _, _, token) =>
            {
                cts.Cancel();
                token.ThrowIfCancellationRequested();
                return Task.FromResult(new DownloadResult(true));
            });

        var mockPublisher = new Mock<IResultPublisher>();
        mockPublisher
            .Setup(p => p.PublishAsync(It.IsAny<IChannel>(), It.IsAny<PrintStatusMessage>(), It.IsAny<CancellationToken>(), It.IsAny<string?>()))
            .Returns(Task.CompletedTask);

        var consumeChannel = new Mock<IChannel>();
        consumeChannel
            .Setup(c => c.BasicNackAsync(7, false, true, It.IsAny<CancellationToken>()))
            .Returns(ValueTask.CompletedTask);

        var worker = CreateWorker(mockDownloader.Object, mockPublisher.Object, new Mock<IPrintDispatcher>().Object);
        byte[] payload = Encoding.UTF8.GetBytes(
            $"{{\"jobId\":\"{TestJobId}\",\"photos\":[{{\"photoStorageKey\":\"full/p1.jpg\",\"copies\":1}}],\"startFromIndex\":0}}");

        await worker.HandleDeliveryAsync(consumeChannel.Object, new Mock<IChannel>().Object, 7, payload, null, cts.Token);

        consumeChannel.Verify(c => c.BasicNackAsync(7, false, true, It.IsAny<CancellationToken>()), Times.Once);
        consumeChannel.Verify(c => c.BasicAckAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task HandleDeliveryAsync_WhenJobInvalid_PublishesErrorAndRejectsWithoutRequeue()
    {
        var published = new List<PrintStatusMessage>();
        var mockPublisher = CreateCapturingPublisher(published);
        var consumeChannel = new Mock<IChannel>();
        consumeChannel
            .Setup(c => c.BasicRejectAsync(9, false, It.IsAny<CancellationToken>()))
            .Returns(ValueTask.CompletedTask);

        var worker = CreateWorker(new Mock<IPhotoDownloader>().Object, mockPublisher.Object, new Mock<IPrintDispatcher>().Object);
        byte[] payload = Encoding.UTF8.GetBytes(
            $"{{\"jobId\":\"{TestJobId}\",\"photos\":[{{\"photoStorageKey\":\"full/p1.jpg\",\"copies\":1}}],\"startFromIndex\":99}}");

        await worker.HandleDeliveryAsync(consumeChannel.Object, new Mock<IChannel>().Object, 9, payload, "corr-err", CancellationToken.None);

        Assert.Single(published);
        Assert.Equal(PrintStatusValues.Error, published[0].Status);
        consumeChannel.Verify(c => c.BasicRejectAsync(9, false, It.IsAny<CancellationToken>()), Times.Once);
        consumeChannel.Verify(c => c.BasicAckAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static Mock<IPhotoDownloader> CreateSuccessfulDownloader(string tempDir)
    {
        var mock = new Mock<IPhotoDownloader>();
        mock.Setup(d => d.DownloadAsync(It.IsAny<PrintJobMessage>(), It.IsAny<PrintJobPhoto>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PrintJobMessage j, PrintJobPhoto p, int _, int _, CancellationToken _) =>
            {
                string path = Path.Combine(tempDir, $"{j.JobId:N}_{Path.GetFileName(p.PhotoStorageKey)}");
                File.WriteAllBytes(path, [0xFF, 0xD8, 0xFF, 0xE0]);
                return new DownloadResult(true, FilePath: path);
            });
        return mock;
    }

    private static Mock<IResultPublisher> CreateCapturingPublisher(List<PrintStatusMessage> published)
    {
        var mock = new Mock<IResultPublisher>();
        mock.Setup(p => p.PublishAsync(It.IsAny<IChannel>(), It.IsAny<PrintStatusMessage>(), It.IsAny<CancellationToken>(), It.IsAny<string?>()))
            .Callback<IChannel, PrintStatusMessage, CancellationToken, string?>((_, r, _, _) => published.Add(r))
            .Returns(Task.CompletedTask);
        return mock;
    }

    private static Worker CreateWorker(
        IPhotoDownloader downloader,
        IResultPublisher publisher,
        IPrintDispatcher dispatcher,
        string tempDir = "tmp")
    {
        var mockTracker = new Mock<IPrintQueueTracker>();
        mockTracker
            .Setup(t => t.WaitForCompletionAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        return new Worker(
            Options.Create(new BrokerSettings { Exchange = "photostand", JobsQueue = "print.jobs", ResultsQueue = "print.status", PrefetchCount = 1 }),
            Options.Create(new StorageSettings { TempDirectory = tempDir }),
            Options.Create(new PrintingSettings { PrinterName = "", PaperWidthInches = 6f, PaperHeightInches = 4f }),
            NullLogger<Worker>.Instance,
            downloader,
            publisher,
            dispatcher,
            mockTracker.Object);
    }

    private static string CreateTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"printsvc-worker-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void CleanupTempDir(string dir)
    {
        if (Directory.Exists(dir))
            Directory.Delete(dir, true);
    }
}
