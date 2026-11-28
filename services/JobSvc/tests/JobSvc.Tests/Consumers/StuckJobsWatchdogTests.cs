using System.Text.Json;
using JobSvc.Consumers;
using JobSvc.Data;
using JobSvc.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using RabbitMQ.Client;
using Stand.Contracts;

namespace JobSvc.Tests.Consumers;

public class StuckJobsWatchdogTests
{
    private static (StuckJobsWatchdog Watchdog, IServiceProvider ServiceProvider, Mock<IChannel> ChannelMock) Create(
        int maxRetries = 3,
        int staleThresholdMinutes = 5)
    {
        var services = new ServiceCollection();
        var dbName = "WatchdogDb_" + Guid.NewGuid();
        services.AddDbContext<JobDbContext>(opts => opts.UseInMemoryDatabase(dbName));

        var sp = services.BuildServiceProvider();

        var channelMock = new Mock<IChannel>();

        var connectionMock = new Mock<IConnection>();
        connectionMock
            .Setup(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(channelMock.Object);

        var rabbitManagerMock = new Mock<IRabbitMqConnectionManager>();
        rabbitManagerMock
            .Setup(m => m.GetConnectionAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(connectionMock.Object);

        var options = Options.Create(new WatchdogOptions
        {
            IntervalMinutes = 1,
            StaleThresholdMinutes = staleThresholdMinutes,
            MaxRetries = maxRetries
        });

        var watchdog = new StuckJobsWatchdog(
            rabbitManagerMock.Object,
            sp.GetRequiredService<IServiceScopeFactory>(),
            options,
            NullLogger<StuckJobsWatchdog>.Instance);

        return (watchdog, sp, channelMock);
    }

    private static async Task SeedJobAsync(IServiceProvider sp, Job job)
    {
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<JobDbContext>();
        db.Jobs.Add(job);
        await db.SaveChangesAsync();
    }

    private static async Task<Job?> GetJobAsync(IServiceProvider sp, Guid jobId)
    {
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<JobDbContext>();
        return await db.Jobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == jobId);
    }

    [Fact]
    public async Task RunAsync_FreshPrintingJob_NotTouched()
    {
        var (watchdog, sp, channelMock) = Create();
        var jobId = Guid.NewGuid();
        await SeedJobAsync(sp, new Job
        {
            Id = jobId,
            Status = JobStatus.Printing,
            Total = 3,
            UpdatedAt = DateTimeOffset.UtcNow
        });

        await watchdog.RunAsync(CancellationToken.None);

        var job = await GetJobAsync(sp, jobId);
        Assert.Equal(JobStatus.Printing, job!.Status);
        channelMock.Verify(c => c.BasicPublishAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
            It.IsAny<BasicProperties>(), It.IsAny<ReadOnlyMemory<byte>>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(JobStatus.Done)]
    [InlineData(JobStatus.Error)]
    [InlineData(JobStatus.Archived)]
    public async Task ProcessJobAsync_TerminalStatuses_NotTouched(JobStatus status)
    {
        var (watchdog, sp, channelMock) = Create();
        var jobId = Guid.NewGuid();
        await SeedJobAsync(sp, new Job
        {
            Id = jobId,
            Status = status,
            Total = 3,
            UpdatedAt = DateTimeOffset.UtcNow.AddHours(-1)
        });

        await watchdog.ProcessJobAsync(jobId, CancellationToken.None);

        var job = await GetJobAsync(sp, jobId);
        Assert.Equal(status, job!.Status);
        channelMock.Verify(c => c.BasicPublishAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
            It.IsAny<BasicProperties>(), It.IsAny<ReadOnlyMemory<byte>>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(JobStatus.Queued)]
    [InlineData(JobStatus.Requeued)]
    [InlineData(JobStatus.Printing)]
    public async Task RunAsync_StaleActiveJob_IsRescuedAndRequeued(JobStatus initialStatus)
    {
        var (watchdog, sp, channelMock) = Create(maxRetries: 3);
        var jobId = Guid.NewGuid();
        await SeedJobAsync(sp, new Job
        {
            Id = jobId,
            Status = initialStatus,
            Total = 2,
            Printed = 1,
            RetryCount = 0,
            UpdatedAt = DateTimeOffset.UtcNow.AddHours(-1),
            Photos =
            [
                new JobPhoto { PhotoStorageKey = "full/second.jpg", Copies = 1, Order = 1 },
                new JobPhoto { PhotoStorageKey = "full/first.jpg", Copies = 2, Order = 0 }
            ]
        });

        await watchdog.RunAsync(CancellationToken.None);

        var job = await GetJobAsync(sp, jobId);
        Assert.Equal(JobStatus.Requeued, job!.Status);
        Assert.Equal(1, job.RetryCount);

        var publishCall = channelMock.Invocations.SingleOrDefault(inv =>
            inv.Method.Name == nameof(IChannel.BasicPublishAsync));
        Assert.NotNull(publishCall);

        var body = (ReadOnlyMemory<byte>)publishCall.Arguments[4];
        using var doc = JsonDocument.Parse(body);
        var keys = doc.RootElement.GetProperty("photos")
            .EnumerateArray()
            .Select(e => e.GetProperty("photoStorageKey").GetString())
            .ToList();
        Assert.Equal(["full/first.jpg", "full/second.jpg"], keys);
        Assert.Equal(1, doc.RootElement.GetProperty("startFromIndex").GetInt32());
    }

    [Fact]
    public async Task RequeueJob_CommitsDbBeforePublishingToRabbitMq()
    {
        var services = new ServiceCollection();
        var dbName = "WatchdogOrderDb_" + Guid.NewGuid();
        services.AddDbContext<JobDbContext>(opts => opts.UseInMemoryDatabase(dbName));
        var sp = services.BuildServiceProvider();

        JobStatus? statusObservedDuringPublish = null;
        int? retryObservedDuringPublish = null;

        var publisherMock = new Mock<IPrintJobPublisher>();
        publisherMock
            .Setup(p => p.PublishAsync(It.IsAny<PrintJobMessage>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback<PrintJobMessage, string?, CancellationToken>((msg, _, _) =>
            {
                using var checkScope = sp.CreateScope();
                var db = checkScope.ServiceProvider.GetRequiredService<JobDbContext>();
                var current = db.Jobs.AsNoTracking().First(j => j.Id == msg.JobId);
                statusObservedDuringPublish = current.Status;
                retryObservedDuringPublish = current.RetryCount;
            })
            .Returns(Task.CompletedTask);

        var watchdog = new StuckJobsWatchdog(
            publisherMock.Object,
            sp.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new WatchdogOptions { IntervalMinutes = 1, StaleThresholdMinutes = 5, MaxRetries = 3 }),
            NullLogger<StuckJobsWatchdog>.Instance);

        var jobId = Guid.NewGuid();
        await SeedJobAsync(sp, new Job
        {
            Id = jobId,
            Status = JobStatus.Printing,
            Total = 2,
            Printed = 1,
            RetryCount = 0,
            UpdatedAt = DateTimeOffset.UtcNow.AddHours(-1),
            Photos = [new JobPhoto { PhotoStorageKey = "full/a.jpg", Copies = 1, Order = 0 }]
        });

        await watchdog.ProcessJobAsync(jobId, CancellationToken.None);

        Assert.Equal(JobStatus.Requeued, statusObservedDuringPublish);
        Assert.Equal(1, retryObservedDuringPublish);
    }

    [Fact]
    public async Task ProcessJob_StaleJobAtMaxRetries_MarkedAsErrorWithoutPublish()
    {
        var (watchdog, sp, channelMock) = Create(maxRetries: 3);
        var jobId = Guid.NewGuid();
        await SeedJobAsync(sp, new Job
        {
            Id = jobId,
            Status = JobStatus.Printing,
            Total = 3,
            RetryCount = 3,
            UpdatedAt = DateTimeOffset.UtcNow.AddHours(-1)
        });

        await watchdog.ProcessJobAsync(jobId, CancellationToken.None);

        var job = await GetJobAsync(sp, jobId);
        Assert.Equal(JobStatus.Error, job!.Status);
        Assert.Equal("max retries reached", job.Error);
        channelMock.Verify(c => c.BasicPublishAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
            It.IsAny<BasicProperties>(), It.IsAny<ReadOnlyMemory<byte>>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RunAsync_OneJobPublishFails_OtherJobStillPublished()
    {
        var services = new ServiceCollection();
        var dbName = "WatchdogDb_" + Guid.NewGuid();
        services.AddDbContext<JobDbContext>(opts => opts.UseInMemoryDatabase(dbName));
        var sp = services.BuildServiceProvider();

        int publishCalls = 0;
        var publisherMock = new Mock<IPrintJobPublisher>();
        publisherMock
            .Setup(p => p.PublishAsync(It.IsAny<PrintJobMessage>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                publishCalls++;
                if (publishCalls == 1)
                    throw new InvalidOperationException("RabbitMQ unavailable");
                return Task.CompletedTask;
            });

        var watchdog = new StuckJobsWatchdog(
            publisherMock.Object,
            sp.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new WatchdogOptions { IntervalMinutes = 1, StaleThresholdMinutes = 5, MaxRetries = 3 }),
            NullLogger<StuckJobsWatchdog>.Instance);

        var staleTime = DateTimeOffset.UtcNow.AddHours(-1);
        await SeedJobAsync(sp, new Job
        {
            Id = Guid.NewGuid(),
            Status = JobStatus.Printing,
            Total = 1,
            UpdatedAt = staleTime,
            Photos = [new JobPhoto { PhotoStorageKey = "full/a.jpg", Copies = 1, Order = 0 }]
        });
        await SeedJobAsync(sp, new Job
        {
            Id = Guid.NewGuid(),
            Status = JobStatus.Printing,
            Total = 1,
            UpdatedAt = staleTime,
            Photos = [new JobPhoto { PhotoStorageKey = "full/b.jpg", Copies = 1, Order = 0 }]
        });

        await watchdog.RunAsync(CancellationToken.None);

        Assert.Equal(2, publishCalls);
    }
}
