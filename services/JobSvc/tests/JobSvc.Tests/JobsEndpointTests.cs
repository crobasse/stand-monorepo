using System.Net;
using System.Net.Http.Json;
using JobSvc.Data;
using JobSvc.Models;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Minio;
using Minio.ApiEndpoints;
using Minio.DataModel.Args;
using Moq;
using Npgsql;
using RabbitMQ.Client;

namespace JobSvc.Tests;

public class JobsEndpointTests : IDisposable
{
    private readonly List<WebApplicationFactory<Program>> _factories = [];

    public void Dispose()
    {
        foreach (var factory in _factories)
            factory.Dispose();
    }

    private WebApplicationFactory<Program> CreateFactory(
        out Mock<IChannel> channelMock,
        bool rabbitConnected = true,
        bool bucketExists = true,
        string environment = "Production")
    {
        var localChannelMock = new Mock<IChannel>();
        channelMock = localChannelMock;

        var connectionMock = new Mock<IConnection>();
        connectionMock
            .Setup(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(localChannelMock.Object);

        var rabbitManagerMock = new Mock<IRabbitMqConnectionManager>();
        rabbitManagerMock.Setup(m => m.IsConnected).Returns(rabbitConnected);
        rabbitManagerMock
            .Setup(m => m.GetConnectionAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(connectionMock.Object);

        var rabbitInitializerMock = new Mock<IRabbitMqInitializer>();
        rabbitInitializerMock
            .Setup(i => i.InitializeAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var bucketMock = new Mock<IBucketOperations>();
        bucketMock
            .Setup(b => b.BucketExistsAsync(It.IsAny<BucketExistsArgs>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(bucketExists);

        var dbName = "TestDb_" + Guid.NewGuid();

        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(environment);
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

                services.Remove(services.Single(d => d.ServiceType == typeof(IBucketOperations)));
                services.AddSingleton<IBucketOperations>(_ => bucketMock.Object);
            });
        });
        _factories.Add(factory);
        return factory;
    }

    [Fact]
    public async Task CreateJob_WithValidRequest_Returns201WithJobResponseAndEchoesRequestId()
    {
        var factory = CreateFactory(out _);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Request-ID", "req-corr-99");

        var request = new CreateJobRequest(
        [
            new PhotoRequest("full/abc.jpg", 2),
            new PhotoRequest("full/def.jpg", 1)
        ], TicketNumber: 42);

        var response = await client.PostAsJsonAsync("/jobs", request);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal("req-corr-99", response.Headers.GetValues("X-Request-ID").Single());
        var body = await response.Content.ReadFromJsonAsync<JobResponse>();
        Assert.NotNull(body);
        Assert.NotEqual(Guid.Empty, body.JobId);
        Assert.Equal("queued", body.Status);
        Assert.True(body.CreatedAt > DateTimeOffset.MinValue);
    }

    [Fact]
    public async Task CreateJob_WithEmptyPhotos_Returns400()
    {
        var factory = CreateFactory(out _);
        var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/jobs", new CreateJobRequest([], TicketNumber: 1));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("low/abc.jpg", 1, 1)]
    [InlineData("secrets/env.txt", 1, 1)]
    [InlineData("full/../etc/passwd.jpg", 1, 1)]
    [InlineData("full/photo.png", 1, 1)]
    [InlineData("full/abc.jpg", 0, 1)]
    [InlineData("full/abc.jpg", 101, 1)]
    [InlineData("full/abc.jpg", 1, 0)]
    public async Task CreateJob_WithInvalidInput_Returns400(string key, int copies, int ticketNumber)
    {
        var factory = CreateFactory(out _);
        var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/jobs",
            new CreateJobRequest([new PhotoRequest(key, copies)], ticketNumber));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task CreateJob_InsertsJobAndOrderedPhotosInDb()
    {
        var factory = CreateFactory(out _);
        var client = factory.CreateClient();

        var request = new CreateJobRequest(
        [
            new PhotoRequest("full/first.jpg", 2),
            new PhotoRequest("full/second.jpg", 1),
            new PhotoRequest("full/third.jpeg", 3)
        ], TicketNumber: 7);

        var response = await client.PostAsJsonAsync("/jobs", request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<JobDbContext>();
        var jobs = await db.Jobs.Include(j => j.Photos).ToListAsync();

        Assert.Single(jobs);
        Assert.Equal(3, jobs[0].Total);
        var ordered = jobs[0].Photos.OrderBy(p => p.Order).ToList();
        Assert.Equal(["full/first.jpg", "full/second.jpg", "full/third.jpeg"], ordered.Select(p => p.PhotoStorageKey));
        Assert.Equal([0, 1, 2], ordered.Select(p => p.Order));
    }

    [Fact]
    public async Task CreateJob_PublishesPersistentMessageWithCorrelationIdToRabbitMq()
    {
        var factory = CreateFactory(out var channelMock);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Request-ID", "trace-xyz-1");

        var request = new CreateJobRequest([new PhotoRequest("full/abc.jpg", 2)], TicketNumber: 1);

        await client.PostAsJsonAsync("/jobs", request);

        var publishInvocation = channelMock.Invocations.SingleOrDefault(inv =>
            inv.Method.Name == nameof(IChannel.BasicPublishAsync) &&
            inv.Arguments[0] is string exchange && exchange == RabbitMqInitializer.ExchangeName &&
            inv.Arguments[1] is string routingKey && routingKey == RabbitMqInitializer.PrintJobsQueue);

        Assert.NotNull(publishInvocation);
        var props = Assert.IsType<BasicProperties>(publishInvocation.Arguments[3]);
        Assert.True(props.Persistent);
        Assert.Equal("trace-xyz-1", props.CorrelationId);
    }

    [Fact]
    public async Task ArchiveJob_ExistingJob_Returns204AndMarksArchived()
    {
        var factory = CreateFactory(out _);
        var client = factory.CreateClient();

        var createResp = await client.PostAsJsonAsync("/jobs",
            new CreateJobRequest([new PhotoRequest("full/abc.jpg", 1)], TicketNumber: 5));
        var created = await createResp.Content.ReadFromJsonAsync<JobResponse>();

        var archiveResp = await client.PatchAsync($"/jobs/{created!.JobId}/archive", null);
        Assert.Equal(HttpStatusCode.NoContent, archiveResp.StatusCode);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<JobDbContext>();
        var job = await db.Jobs.FindAsync(created.JobId);
        Assert.Equal(JobStatus.Archived, job!.Status);
    }

    [Fact]
    public async Task ArchiveJob_UnknownId_Returns404()
    {
        var factory = CreateFactory(out _);

        var response = await factory.CreateClient().PatchAsync($"/jobs/{Guid.NewGuid()}/archive", null);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task HealthAndReadyEndpoints_ReportDependencyHealth()
    {
        var healthyFactory = CreateFactory(out _, rabbitConnected: true, bucketExists: true);
        var healthyClient = healthyFactory.CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await healthyClient.GetAsync("/health")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await healthyClient.GetAsync("/ready")).StatusCode);

        var degradedFactory = CreateFactory(out _, rabbitConnected: false, bucketExists: true);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await degradedFactory.CreateClient().GetAsync("/ready")).StatusCode);
    }

    [Fact]
    public async Task Swagger_IsDisabledInProduction()
    {
        var prodFactory = CreateFactory(out _, environment: "Production");
        var response = await prodFactory.CreateClient().GetAsync("/swagger/v1/swagger.json");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
