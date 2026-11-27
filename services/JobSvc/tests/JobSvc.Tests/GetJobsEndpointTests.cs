using System.Net;
using System.Net.Http.Json;
using JobSvc.Data;
using JobSvc.Models;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Npgsql;
using RabbitMQ.Client;

namespace JobSvc.Tests;

public class GetJobsEndpointTests : IDisposable
{
    private readonly List<WebApplicationFactory<Program>> _factories = [];

    public void Dispose()
    {
        foreach (var factory in _factories)
            factory.Dispose();
    }

    private WebApplicationFactory<Program> CreateFactory()
    {
        var dbName = "TestDb_" + Guid.NewGuid();

        var channelMock = new Mock<IChannel>();
        channelMock
            .Setup(c => c.BasicConsumeAsync(
                It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>(),
                It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<IDictionary<string, object?>>(),
                It.IsAny<IAsyncBasicConsumer>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("consumerTag");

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
            });
        });

        _factories.Add(factory);
        return factory;
    }

    private static async Task SeedAsync(WebApplicationFactory<Program> factory, params Job[] jobs)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<JobDbContext>();
        db.Jobs.AddRange(jobs);
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task GetJobs_NoFilter_ReturnsAllNonArchivedJobs()
    {
        var factory = CreateFactory();
        await SeedAsync(factory,
            new Job { Total = 2, Status = JobStatus.Queued },
            new Job { Total = 1, Status = JobStatus.Printing },
            new Job { Total = 1, Status = JobStatus.Archived });

        var response = await factory.CreateClient().GetAsync("/jobs");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JobListResponse>();
        Assert.NotNull(body);
        Assert.Equal(2, body.Total);
        Assert.Equal(2, body.Jobs.Count);
    }

    [Fact]
    public async Task GetJobs_StatusFilter_ReturnsMatchingOnly()
    {
        var factory = CreateFactory();
        await SeedAsync(factory,
            new Job { Total = 1, Status = JobStatus.Queued },
            new Job { Total = 1, Status = JobStatus.Printing },
            new Job { Total = 1, Status = JobStatus.Done });

        var response = await factory.CreateClient().GetAsync("/jobs?status=queued,printing");

        var body = await response.Content.ReadFromJsonAsync<JobListResponse>();
        Assert.NotNull(body);
        Assert.Equal(2, body.Total);
        Assert.All(body.Jobs, j => Assert.Contains(j.Status, new[] { "queued", "printing" }));
    }

    [Fact]
    public async Task GetJobs_LimitOffset_PaginatesAndCapsMaxLimit()
    {
        var factory = CreateFactory();
        var jobs = Enumerable.Range(0, 120).Select(_ => new Job { Total = 1, Status = JobStatus.Queued }).ToArray();
        await SeedAsync(factory, jobs);

        var capped = await (await factory.CreateClient().GetAsync("/jobs?limit=500"))
            .Content.ReadFromJsonAsync<JobListResponse>();
        Assert.NotNull(capped);
        Assert.Equal(120, capped.Total);
        Assert.Equal(100, capped.Jobs.Count);

        var paged = await (await factory.CreateClient().GetAsync("/jobs?limit=2&offset=1"))
            .Content.ReadFromJsonAsync<JobListResponse>();
        Assert.NotNull(paged);
        Assert.Equal(120, paged.Total);
        Assert.Equal(2, paged.Jobs.Count);
    }

    [Fact]
    public async Task GetJobs_SortByStatus_ReturnsCorrectOrder()
    {
        var factory = CreateFactory();
        await SeedAsync(factory,
            new Job { Total = 1, Status = JobStatus.Done },
            new Job { Total = 1, Status = JobStatus.Queued },
            new Job { Total = 1, Status = JobStatus.Printing },
            new Job { Total = 1, Status = JobStatus.Error },
            new Job { Total = 1, Status = JobStatus.Requeued });

        var response = await factory.CreateClient().GetAsync("/jobs?sort=status");

        var body = await response.Content.ReadFromJsonAsync<JobListResponse>();
        Assert.NotNull(body);
        Assert.Equal(["printing", "requeued", "queued", "error", "done"],
            body.Jobs.Select(j => j.Status).ToList());
    }

    [Fact]
    public async Task GetJobs_ResponseShape_IncludesErrorField()
    {
        var factory = CreateFactory();
        await SeedAsync(factory, new Job { Total = 3, Printed = 1, RetryCount = 2, Status = JobStatus.Error, Error = "Out of paper" });

        var response = await factory.CreateClient().GetAsync("/jobs");

        var body = await response.Content.ReadFromJsonAsync<JobListResponse>();
        Assert.NotNull(body);
        var job = Assert.Single(body.Jobs);
        Assert.NotEqual(Guid.Empty, job.Id);
        Assert.Equal("error", job.Status);
        Assert.Equal("Out of paper", job.Error);
        Assert.Equal(3, job.Total);
        Assert.Equal(1, job.Printed);
        Assert.Equal(2, job.RetryCount);
    }

    [Fact]
    public async Task GetJobById_ReturnsOrderedPhotosWithThumbnailUrlAndError()
    {
        var factory = CreateFactory();
        var job = new Job
        {
            Total = 2,
            Status = JobStatus.Error,
            Error = "Paper jam",
            Photos =
            [
                new JobPhoto { PhotoStorageKey = "full/second.jpg", Copies = 1, Order = 1 },
                new JobPhoto { PhotoStorageKey = "full/first.jpg", Copies = 2, Order = 0 }
            ]
        };
        await SeedAsync(factory, job);

        var response = await factory.CreateClient().GetAsync($"/jobs/{job.Id}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JobDetailDto>();
        Assert.NotNull(body);
        Assert.Equal(job.Id, body.Id);
        Assert.Equal("error", body.Status);
        Assert.Equal("Paper jam", body.Error);
        Assert.Equal(["full/first.jpg", "full/second.jpg"], body.Photos.Select(p => p.PhotoStorageKey));
        Assert.All(body.Photos, p =>
        {
            Assert.NotEmpty(p.Url);
            Assert.NotNull(p.ThumbnailUrl);
            Assert.Contains("/low/", p.ThumbnailUrl);
        });
    }

    [Fact]
    public async Task GetJobById_UnknownId_Returns404()
    {
        var factory = CreateFactory();

        var response = await factory.CreateClient().GetAsync($"/jobs/{Guid.NewGuid()}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
