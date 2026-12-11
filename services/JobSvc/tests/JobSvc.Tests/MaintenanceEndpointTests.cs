using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using JobSvc.Data;
using JobSvc.Models;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Minio;
using Minio.ApiEndpoints;
using Minio.DataModel;
using Minio.DataModel.Args;
using Moq;
using Npgsql;
using RabbitMQ.Client;
using Stand.Contracts;

namespace JobSvc.Tests;

public class MaintenanceEndpointTests : IDisposable
{
    private readonly List<WebApplicationFactory<Program>> _factories = [];

    public void Dispose()
    {
        foreach (var factory in _factories)
            factory.Dispose();
    }

    private (
        WebApplicationFactory<Program> Factory,
        ConcurrentBag<string> RemovedKeys,
        ConcurrentBag<string> PurgedQueues) CreateFactory(
        IEnumerable<Item>? minioItems = null,
        bool failStorage = false,
        bool failRabbitMq = false,
        uint purgedPerQueue = 2)
    {
        var items = (minioItems ?? []).ToList();
        var removedKeys = new ConcurrentBag<string>();
        var purgedQueues = new ConcurrentBag<string>();

        var bucketMock = new Mock<IBucketOperations>();
        if (failStorage)
        {
            bucketMock
                .Setup(b => b.ListObjectsEnumAsync(It.IsAny<ListObjectsArgs>(), It.IsAny<CancellationToken>()))
                .Throws(new HttpRequestException("Storage unreachable"));
        }
        else
        {
            bucketMock
                .Setup(b => b.ListObjectsEnumAsync(It.IsAny<ListObjectsArgs>(), It.IsAny<CancellationToken>()))
                .Returns(AsyncEnumerable(items));
        }

        var minioMock = new Mock<IMinioClient>();
        minioMock
            .Setup(m => m.RemoveObjectAsync(It.IsAny<RemoveObjectArgs>(), It.IsAny<CancellationToken>()))
            .Callback((RemoveObjectArgs args, CancellationToken _) =>
            {
                var key = (string?)typeof(RemoveObjectArgs)
                    .GetProperty("ObjectName", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                    ?.GetValue(args);
                if (key is not null)
                    removedKeys.Add(key);
            })
            .Returns(Task.CompletedTask);

        var channelMock = new Mock<IChannel>();
        channelMock
            .Setup(c => c.BasicConsumeAsync(
                It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>(),
                It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<IDictionary<string, object?>>(),
                It.IsAny<IAsyncBasicConsumer>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("consumerTag");

        if (failRabbitMq)
        {
            channelMock
                .Setup(c => c.QueuePurgeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("RabbitMQ down"));
        }
        else
        {
            channelMock
                .Setup(c => c.QueuePurgeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Callback((string queue, CancellationToken _) => purgedQueues.Add(queue))
                .ReturnsAsync(purgedPerQueue);
        }

        var connectionMock = new Mock<IConnection>();
        connectionMock
            .Setup(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(channelMock.Object);

        var rabbitManagerMock = new Mock<IRabbitMqConnectionManager>();
        rabbitManagerMock
            .Setup(m => m.GetConnectionAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(connectionMock.Object);

        var rabbitInitializerMock = new Mock<IRabbitMqInitializer>();
        rabbitInitializerMock
            .Setup(i => i.InitializeAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var dbName = "MaintenanceTestDb_" + Guid.NewGuid();

        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:Postgres", "Host=localhost");
            builder.UseSetting("RabbitMq:Uri", "amqp://test:test@localhost/");
            builder.UseSetting("MinIO:Endpoint", "localhost:9000");
            builder.UseSetting("MinIO:AccessKey", "testkey");
            builder.UseSetting("MinIO:SecretKey", "testsecret");
            builder.UseSetting("MinIO:Bucket", "photostand");

            builder.ConfigureServices(services =>
            {
                services.Remove(services.Single(d => d.ServiceType == typeof(DbContextOptions<JobDbContext>)));
                services.AddDbContext<JobDbContext>(options => options.UseInMemoryDatabase(dbName));

                services.Remove(services.Single(d => d.ServiceType == typeof(IRabbitMqConnectionManager)));
                services.AddSingleton<IRabbitMqConnectionManager>(_ => rabbitManagerMock.Object);

                services.Remove(services.Single(d => d.ServiceType == typeof(IRabbitMqInitializer)));
                services.AddSingleton<IRabbitMqInitializer>(_ => rabbitInitializerMock.Object);

                services.Remove(services.Single(d => d.ServiceType == typeof(INpgsqlConnectionFactory)));
                var npgsqlFactoryMock = new Mock<INpgsqlConnectionFactory>();
                npgsqlFactoryMock.Setup(f => f.Create()).Throws(new NpgsqlException("Test: DB not available"));
                services.AddSingleton<INpgsqlConnectionFactory>(_ => npgsqlFactoryMock.Object);

                services.Remove(services.Single(d => d.ServiceType == typeof(IMinioClient)));
                services.Remove(services.Single(d => d.ServiceType == typeof(IBucketOperations)));
                services.Remove(services.Single(d => d.ServiceType == typeof(IObjectOperations)));
                services.AddSingleton<IBucketOperations>(_ => bucketMock.Object);
                services.AddSingleton<IObjectOperations>(_ => Mock.Of<IObjectOperations>());
                services.AddSingleton<IMinioClient>(_ => minioMock.Object);
            });
        });

        _factories.Add(factory);
        return (factory, removedKeys, purgedQueues);
    }

    private static Item MakeItem(string key, bool isDir = false) =>
        new() { Key = key, IsDir = isDir };

#pragma warning disable CS1998
    private static async IAsyncEnumerable<T> AsyncEnumerable<T>(IEnumerable<T> items)
    {
        foreach (var item in items)
            yield return item;
    }
#pragma warning restore CS1998

    private static async Task SeedJobsAsync(WebApplicationFactory<Program> factory, params JobStatus[] statuses)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<JobDbContext>();
        int ticket = 1;
        foreach (var status in statuses)
        {
            db.Jobs.Add(new Job
            {
                Status = status,
                Total = 1,
                TicketNumber = ticket++,
                Photos = [new JobPhoto { PhotoStorageKey = $"full/photo_{ticket}.jpg", Copies = 1, Order = 0 }]
            });
        }
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task DeletePhotos_RemovesAllNonDirectoryObjectsInBucket()
    {
        var (factory, removedKeys, _) = CreateFactory([
            MakeItem("full/", isDir: true),
            MakeItem("full/a.jpg"),
            MakeItem("low/a.jpg"),
            MakeItem("full/b.jpg"),
        ]);

        var response = await factory.CreateClient().DeleteAsync("/photos");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<ClearPhotosResponse>();
        Assert.NotNull(body);
        Assert.Equal(3, body.DeletedObjects);
        Assert.Equal(
            ["full/a.jpg", "full/b.jpg", "low/a.jpg"],
            removedKeys.OrderBy(k => k, StringComparer.Ordinal).ToList());
    }

    [Fact]
    public async Task DeletePhotos_WhenStorageUnavailable_Returns503()
    {
        var (factory, _, _) = CreateFactory(failStorage: true);

        var response = await factory.CreateClient().DeleteAsync("/photos");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task DeletePendingJobs_RemovesOnlyPendingJobsAndPurgesPrintJobsQueue()
    {
        var (factory, _, purgedQueues) = CreateFactory(purgedPerQueue: 4);
        await SeedJobsAsync(
            factory,
            JobStatus.Queued,
            JobStatus.Requeued,
            JobStatus.Printing,
            JobStatus.Done,
            JobStatus.Error,
            JobStatus.Archived);

        var response = await factory.CreateClient().DeleteAsync("/jobs/pending");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<ClearPendingJobsResponse>();
        Assert.NotNull(body);
        Assert.Equal(3, body.DeletedJobs);
        Assert.Equal(4u, body.PurgedMessages);
        Assert.Equal([MessagingConstants.PrintJobsQueue], purgedQueues.ToList());

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<JobDbContext>();
        var remainingStatuses = await db.Jobs.Select(j => j.Status).ToListAsync();
        Assert.Equal(3, remainingStatuses.Count);
        Assert.Contains(JobStatus.Done, remainingStatuses);
        Assert.Contains(JobStatus.Error, remainingStatuses);
        Assert.Contains(JobStatus.Archived, remainingStatuses);
    }

    [Fact]
    public async Task DeletePendingJobs_WhenRabbitMqUnavailable_Returns503AndPreservesDb()
    {
        var (factory, _, _) = CreateFactory(failRabbitMq: true);
        await SeedJobsAsync(factory, JobStatus.Queued);

        var response = await factory.CreateClient().DeleteAsync("/jobs/pending");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<JobDbContext>();
        Assert.Equal(1, await db.Jobs.CountAsync());
    }

    [Fact]
    public async Task ResetStand_ClearsBucketAllJobsAndAllQueues()
    {
        var (factory, removedKeys, purgedQueues) = CreateFactory(
            [MakeItem("full/a.jpg"), MakeItem("low/a.jpg")],
            purgedPerQueue: 3);
        await SeedJobsAsync(
            factory,
            JobStatus.Queued,
            JobStatus.Done,
            JobStatus.Error,
            JobStatus.Archived);

        var response = await factory.CreateClient().PostAsync("/admin/reset", content: null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<ResetStandResponse>();
        Assert.NotNull(body);
        Assert.Equal(2, body.DeletedObjects);
        Assert.Equal(4, body.DeletedJobs);
        Assert.Equal(9u, body.PurgedMessages);
        Assert.Equal(["full/a.jpg", "low/a.jpg"], removedKeys.OrderBy(k => k, StringComparer.Ordinal).ToList());
        Assert.Contains(MessagingConstants.PrintJobsQueue, purgedQueues);
        Assert.Contains(MessagingConstants.PrintStatusQueue, purgedQueues);
        Assert.Contains(MessagingConstants.PrintStatusDeadLetterQueue, purgedQueues);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<JobDbContext>();
        Assert.Equal(0, await db.Jobs.CountAsync());
        Assert.Equal(0, await db.JobPhotos.CountAsync());
    }

    [Fact]
    public async Task ResetStand_WhenStorageUnavailable_Returns503AndPreservesDb()
    {
        var (factory, _, _) = CreateFactory(failStorage: true);
        await SeedJobsAsync(factory, JobStatus.Done);

        var response = await factory.CreateClient().PostAsync("/admin/reset", content: null);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<JobDbContext>();
        Assert.Equal(1, await db.Jobs.CountAsync());
    }
}
