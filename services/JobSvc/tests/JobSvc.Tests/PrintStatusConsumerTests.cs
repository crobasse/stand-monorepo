using System.Text;
using JobSvc.Consumers;
using JobSvc.Data;
using JobSvc.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RabbitMQ.Client;
using Stand.Contracts;

namespace JobSvc.Tests;

public class PrintStatusConsumerTests
{
    private static (PrintStatusConsumer Consumer, IServiceProvider ServiceProvider) CreateConsumer()
    {
        var services = new ServiceCollection();
        var dbName = "PrintStatusConsumerDb_" + Guid.NewGuid();
        services.AddDbContext<JobDbContext>(opts => opts.UseInMemoryDatabase(dbName));

        var sp = services.BuildServiceProvider();

        var consumer = new PrintStatusConsumer(
            Mock.Of<IRabbitMqConnectionManager>(),
            sp.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<PrintStatusConsumer>.Instance);

        return (consumer, sp);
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
    public async Task HandleMessage_ValidMessage_UpdatesStatusAndPrinted()
    {
        var (consumer, sp) = CreateConsumer();
        var jobId = Guid.NewGuid();
        await SeedJobAsync(sp, new Job { Id = jobId, Status = JobStatus.Queued, Total = 3 });

        var message = new PrintStatusMessage(jobId, "printing", 1, 3, null);
        await consumer.HandleMessageAsync(message, CancellationToken.None);

        var job = await GetJobAsync(sp, jobId);
        Assert.NotNull(job);
        Assert.Equal(JobStatus.Printing, job.Status);
        Assert.Equal(1, job.Printed);
        Assert.Null(job.Error);
    }

    [Fact]
    public async Task HandleMessage_WithError_SetsErrorField()
    {
        var (consumer, sp) = CreateConsumer();
        var jobId = Guid.NewGuid();
        await SeedJobAsync(sp, new Job { Id = jobId, Status = JobStatus.Printing, Total = 3 });

        var message = new PrintStatusMessage(jobId, "error", 1, 3, "Printer jammed");
        await consumer.HandleMessageAsync(message, CancellationToken.None);

        var job = await GetJobAsync(sp, jobId);
        Assert.NotNull(job);
        Assert.Equal(JobStatus.Error, job.Status);
        Assert.Equal("Printer jammed", job.Error);
    }

    [Fact]
    public async Task HandleMessage_DoneStatus_SetsPrinted()
    {
        var (consumer, sp) = CreateConsumer();
        var jobId = Guid.NewGuid();
        await SeedJobAsync(sp, new Job { Id = jobId, Status = JobStatus.Printing, Total = 5 });

        var message = new PrintStatusMessage(jobId, "done", 5, 5, null);
        await consumer.HandleMessageAsync(message, CancellationToken.None);

        var job = await GetJobAsync(sp, jobId);
        Assert.NotNull(job);
        Assert.Equal(JobStatus.Done, job.Status);
        Assert.Equal(5, job.Printed);
    }

    [Theory]
    [InlineData(JobStatus.Done, "printing")]
    [InlineData(JobStatus.Done, "error")]
    [InlineData(JobStatus.Archived, "printing")]
    [InlineData(JobStatus.Archived, "done")]
    [InlineData(JobStatus.Error, "printing")]
    public async Task HandleMessage_DisallowedTransition_IsIgnored(JobStatus initialStatus, string incomingStatus)
    {
        var (consumer, sp) = CreateConsumer();
        var jobId = Guid.NewGuid();
        await SeedJobAsync(sp, new Job { Id = jobId, Status = initialStatus, Total = 3, Printed = 2, Error = "original" });

        await consumer.HandleMessageAsync(new PrintStatusMessage(jobId, incomingStatus, 1, 3, "stale"), CancellationToken.None);

        var job = await GetJobAsync(sp, jobId);
        Assert.Equal(initialStatus, job!.Status);
        Assert.Equal(2, job.Printed);
        Assert.Equal("original", job.Error);
    }

    [Fact]
    public async Task HandleMessage_PrintedCount_NeverRegresses()
    {
        var (consumer, sp) = CreateConsumer();
        var jobId = Guid.NewGuid();
        await SeedJobAsync(sp, new Job { Id = jobId, Status = JobStatus.Printing, Total = 5, Printed = 3 });

        await consumer.HandleMessageAsync(new PrintStatusMessage(jobId, "printing", 1, 5, null), CancellationToken.None);

        var job = await GetJobAsync(sp, jobId);
        Assert.Equal(3, job!.Printed);
    }

    [Fact]
    public async Task HandleMessage_StatusCaseInsensitive_Succeeds()
    {
        var (consumer, sp) = CreateConsumer();
        var jobId = Guid.NewGuid();
        await SeedJobAsync(sp, new Job { Id = jobId, Status = JobStatus.Queued, Total = 2 });

        var message = new PrintStatusMessage(jobId, "Printing", 1, 2, null);
        await consumer.HandleMessageAsync(message, CancellationToken.None);

        var job = await GetJobAsync(sp, jobId);
        Assert.Equal(JobStatus.Printing, job!.Status);
    }

    [Fact]
    public async Task HandleMessage_UnknownStatus_ThrowsArgumentException()
    {
        var (consumer, sp) = CreateConsumer();
        var jobId = Guid.NewGuid();
        await SeedJobAsync(sp, new Job { Id = jobId, Status = JobStatus.Queued, Total = 1 });

        var message = new PrintStatusMessage(jobId, "flying", 0, 1, null);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            consumer.HandleMessageAsync(message, CancellationToken.None));
    }

    [Fact]
    public async Task HandleMessage_JobNotFound_ThrowsInvalidOperationException()
    {
        var (consumer, sp) = CreateConsumer();

        var message = new PrintStatusMessage(Guid.NewGuid(), "printing", 1, 3, null);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            consumer.HandleMessageAsync(message, CancellationToken.None));
    }

    [Fact]
    public async Task HandleMessage_UpdatesUpdatedAt()
    {
        var (consumer, sp) = CreateConsumer();
        var jobId = Guid.NewGuid();
        var originalUpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-5);
        await SeedJobAsync(sp, new Job
        {
            Id = jobId,
            Status = JobStatus.Queued,
            Total = 2,
            UpdatedAt = originalUpdatedAt
        });

        var message = new PrintStatusMessage(jobId, "printing", 1, 2, null);
        await consumer.HandleMessageAsync(message, CancellationToken.None);

        var job = await GetJobAsync(sp, jobId);
        Assert.True(job!.UpdatedAt > originalUpdatedAt);
    }

    [Fact]
    public async Task ProcessDeliveryAsync_InvalidJson_ForwardsToDlqAndNacksWithoutRequeue()
    {
        var (consumer, _) = CreateConsumer();
        var channel = new Mock<IChannel>();
        byte[] badBody = Encoding.UTF8.GetBytes("{not-json");

        await consumer.ProcessDeliveryAsync(channel.Object, 11, badBody, "corr-bad", CancellationToken.None);

        channel.Verify(c => c.BasicPublishAsync(
            RabbitMqInitializer.DeadLetterExchangeName,
            RabbitMqInitializer.PrintStatusDlqQueue,
            false,
            It.Is<BasicProperties>(p => p.Persistent && p.CorrelationId == "corr-bad"),
            It.IsAny<ReadOnlyMemory<byte>>(),
            It.IsAny<CancellationToken>()), Times.Once);

        channel.Verify(c => c.BasicNackAsync(11, false, false, It.IsAny<CancellationToken>()), Times.Once);
        channel.Verify(c => c.BasicAckAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ProcessDeliveryAsync_TransientDbError_NacksWithRequeueAndDoesNotDiscard()
    {
        var scopeFactory = new Mock<IServiceScopeFactory>();
        scopeFactory.Setup(f => f.CreateScope()).Throws(new TimeoutException("Transient DB outage"));

        var consumer = new PrintStatusConsumer(
            Mock.Of<IRabbitMqConnectionManager>(),
            scopeFactory.Object,
            NullLogger<PrintStatusConsumer>.Instance);

        var channel = new Mock<IChannel>();
        byte[] validBody = Encoding.UTF8.GetBytes(
            $"{{\"jobId\":\"{Guid.NewGuid()}\",\"status\":\"printing\",\"printed\":1,\"total\":2,\"error\":null}}");

        await consumer.ProcessDeliveryAsync(channel.Object, 15, validBody, "corr-db", CancellationToken.None);

        channel.Verify(c => c.BasicNackAsync(15, false, true, It.IsAny<CancellationToken>()), Times.Once);
        channel.Verify(c => c.BasicPublishAsync(
            RabbitMqInitializer.DeadLetterExchangeName,
            It.IsAny<string>(),
            It.IsAny<bool>(),
            It.IsAny<BasicProperties>(),
            It.IsAny<ReadOnlyMemory<byte>>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }
}
