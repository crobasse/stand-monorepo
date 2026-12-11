using System.Net;
using System.Net.Http.Json;
using JobSvc.Data;
using JobSvc.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Minio.ApiEndpoints;
using Minio.DataModel;
using Minio.DataModel.Args;
using Moq;
using Npgsql;
using RabbitMQ.Client;

namespace JobSvc.Tests.Data;

public class PresignedUrlGeneratorTests : IDisposable
{
    private readonly List<IDisposable> _disposables = [];

    public void Dispose()
    {
        foreach (var d in _disposables)
            d.Dispose();
    }

    private MinioPresignedUrlGenerator CreateGenerator(
        bool useRequestHost = true,
        string endpoint = "minio:9000",
        string? publicEndpoint = "localhost",
        bool useSsl = false,
        bool? publicUseSsl = null,
        Mock<IObjectOperations>? defaultObjectsMock = null)
    {
        var mock = defaultObjectsMock ?? new Mock<IObjectOperations>();
        if (defaultObjectsMock is null)
        {
            mock.Setup(o => o.PresignedGetObjectAsync(It.IsAny<PresignedGetObjectArgs>()))
                .ReturnsAsync("http://default-signer/photostand/low/a.jpg");
        }

        var options = Options.Create(new MinioOptions
        {
            Endpoint = endpoint,
            PublicEndpoint = publicEndpoint,
            UseSSL = useSsl,
            PublicUseSSL = publicUseSsl,
            UseRequestHost = useRequestHost,
            AccessKey = "testkey",
            SecretKey = "testsecret",
            Bucket = "photostand",
            Region = "us-east-1",
            PresignedUrlExpirySeconds = 3600
        });

        var generator = new MinioPresignedUrlGenerator(mock.Object, options);
        _disposables.Add(generator);
        return generator;
    }

    private static HttpRequest MakeRequest(string? host, string scheme = "http", string? forwardedProto = null)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Scheme = scheme;
        if (host is not null)
            ctx.Request.Host = new HostString(host);
        if (forwardedProto is not null)
            ctx.Request.Headers["X-Forwarded-Proto"] = forwardedProto;
        return ctx.Request;
    }

    [Fact]
    public async Task WhenUseRequestHostDisabled_AlwaysUsesDefaultSigner()
    {
        var defaultMock = new Mock<IObjectOperations>();
        defaultMock
            .Setup(o => o.PresignedGetObjectAsync(It.IsAny<PresignedGetObjectArgs>()))
            .ReturnsAsync("http://localhost:9000/photostand/low/a.jpg");

        var generator = CreateGenerator(useRequestHost: false, defaultObjectsMock: defaultMock);
        var url = await generator.GetPresignedUrlAsync("low/a.jpg", MakeRequest("192.168.10.42"));

        Assert.Equal("http://localhost:9000/photostand/low/a.jpg", url);
        Assert.Equal(0, generator.CachedSignerCount);
    }

    [Theory]
    [InlineData("192.168.10.42", null, "http", "192.168.10.42", 80)]
    [InlineData("192.168.10.42:80", null, "http", "192.168.10.42", 80)]
    [InlineData("photostand.local", null, "http", "photostand.local", 80)]
    [InlineData("192.168.10.42:8088", null, "http", "192.168.10.42", 8088)]
    [InlineData("stand.ephemere.fr", "https", "https", "stand.ephemere.fr", 443)]
    [InlineData("stand.ephemere.fr:443", "https", "https", "stand.ephemere.fr", 443)]
    [InlineData("stand.ephemere.fr:8443", "https, http", "https", "stand.ephemere.fr", 8443)]
    [InlineData("[::1]:8088", null, "http", "[::1]", 8088)]
    public async Task WhenUseRequestHostEnabled_SignsUrlWithRequestHostAndScheme(
        string requestHost,
        string? forwardedProto,
        string expectedScheme,
        string expectedHost,
        int expectedPort)
    {
        var generator = CreateGenerator(useRequestHost: true, publicEndpoint: "localhost");
        var url = await generator.GetPresignedUrlAsync("low/stand-a/img1.jpg", MakeRequest(requestHost, forwardedProto: forwardedProto));

        var uri = new Uri(url);
        Assert.Equal(expectedScheme, uri.Scheme);
        Assert.Equal(expectedHost, uri.Host);
        Assert.Equal(expectedPort, uri.Port);
        Assert.Equal("/photostand/low/stand-a/img1.jpg", uri.AbsolutePath);
        Assert.Contains("X-Amz-Signature=", uri.Query);
        Assert.Contains("X-Amz-SignedHeaders=host", uri.Query);

        // Standard ports must NOT be explicitly printed in the authority so SigV4 matches browser Host header
        if ((expectedScheme == "http" && expectedPort == 80) || (expectedScheme == "https" && expectedPort == 443))
            Assert.StartsWith($"{expectedScheme}://{expectedHost}/", url);
        else
            Assert.StartsWith($"{expectedScheme}://{expectedHost}:{expectedPort}/", url);
    }

    [Fact]
    public async Task WhenRequestMatchesDefaultEndpoint_ReusesDefaultSignerWithoutCachingExtra()
    {
        var defaultMock = new Mock<IObjectOperations>();
        defaultMock
            .Setup(o => o.PresignedGetObjectAsync(It.IsAny<PresignedGetObjectArgs>()))
            .ReturnsAsync("http://localhost/photostand/low/a.jpg?sig=default");

        var generator = CreateGenerator(useRequestHost: true, publicEndpoint: "localhost", defaultObjectsMock: defaultMock);

        var url = await generator.GetPresignedUrlAsync("low/a.jpg", MakeRequest("localhost"));

        Assert.Equal("http://localhost/photostand/low/a.jpg?sig=default", url);
        Assert.Equal(0, generator.CachedSignerCount);
    }

    [Fact]
    public async Task WhenRequestHostIsMissingOrInvalid_FallsBackToDefaultSigner()
    {
        var defaultMock = new Mock<IObjectOperations>();
        defaultMock
            .Setup(o => o.PresignedGetObjectAsync(It.IsAny<PresignedGetObjectArgs>()))
            .ReturnsAsync("http://localhost/photostand/low/a.jpg?sig=fallback");

        var generator = CreateGenerator(useRequestHost: true, publicEndpoint: "localhost", defaultObjectsMock: defaultMock);

        Assert.Equal("http://localhost/photostand/low/a.jpg?sig=fallback",
            await generator.GetPresignedUrlAsync("low/a.jpg", MakeRequest(null)));
        Assert.Equal("http://localhost/photostand/low/a.jpg?sig=fallback",
            await generator.GetPresignedUrlAsync("low/a.jpg", MakeRequest("evil.com/path")));
        Assert.Equal("http://localhost/photostand/low/a.jpg?sig=fallback",
            await generator.GetPresignedUrlAsync("low/a.jpg", MakeRequest("user@192.168.1.1")));
        Assert.Equal(0, generator.CachedSignerCount);
    }

    [Fact]
    public async Task CacheIsBounded_AndStillSignsBeyondCap()
    {
        var generator = CreateGenerator(useRequestHost: true, publicEndpoint: "localhost");

        for (int i = 1; i <= MinioPresignedUrlGenerator.MaxCachedSigners + 5; i++)
        {
            var host = $"192.168.10.{i}";
            var url = await generator.GetPresignedUrlAsync("low/a.jpg", MakeRequest(host));
            Assert.StartsWith($"http://{host}/photostand/low/a.jpg?", url);
        }

        Assert.Equal(MinioPresignedUrlGenerator.MaxCachedSigners, generator.CachedSignerCount);
    }

    [Fact]
    public async Task Endpoints_WithUseRequestHostEnabled_SignPhotosAndJobDetailsForRemoteTabletHost()
    {
        var bucketMock = new Mock<IBucketOperations>();
        bucketMock
            .Setup(b => b.ListObjectsEnumAsync(It.IsAny<ListObjectsArgs>(), It.IsAny<CancellationToken>()))
            .Returns(AsyncEnumerable([new Item { Key = "low/stand-a/pic1.jpg", IsDir = false }]));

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

        var dbName = "TestDb_" + Guid.NewGuid();
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:Postgres", "Host=localhost");
            builder.UseSetting("RabbitMq:Uri", "amqp://test:test@localhost/");
            builder.UseSetting("MinIO:Endpoint", "minio:9000");
            builder.UseSetting("MinIO:PublicEndpoint", "localhost");
            builder.UseSetting("MinIO:UseRequestHost", "true");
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
        _disposables.Add(factory);

        // Seed a print job to test GET /jobs/{id} as well
        var job = new Job
        {
            Total = 1,
            Status = JobStatus.Queued,
            Photos = [new JobPhoto { PhotoStorageKey = "full/stand-a/pic1.jpg", Copies = 1, Order = 0 }]
        };
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<JobDbContext>();
            db.Jobs.Add(job);
            await db.SaveChangesAsync();
        }

        var client = factory.CreateClient();

        // 1. Remote tablet via LAN IP
        using var tabletPhotosReq = new HttpRequestMessage(HttpMethod.Get, "/photos");
        tabletPhotosReq.Headers.Host = "192.168.10.42";
        var tabletPhotosRes = await client.SendAsync(tabletPhotosReq);
        Assert.Equal(HttpStatusCode.OK, tabletPhotosRes.StatusCode);
        var tabletPhotos = await tabletPhotosRes.Content.ReadFromJsonAsync<PhotoListResponse>();
        Assert.NotNull(tabletPhotos);
        Assert.StartsWith("http://192.168.10.42/photostand/low/stand-a/pic1.jpg?", Assert.Single(tabletPhotos.Photos).Url);

        // 2. Remote tablet inspecting a print job
        using var tabletJobReq = new HttpRequestMessage(HttpMethod.Get, $"/jobs/{job.Id}");
        tabletJobReq.Headers.Host = "192.168.10.42";
        var tabletJobRes = await client.SendAsync(tabletJobReq);
        Assert.Equal(HttpStatusCode.OK, tabletJobRes.StatusCode);
        var tabletJob = await tabletJobRes.Content.ReadFromJsonAsync<JobDetailDto>();
        Assert.NotNull(tabletJob);
        var jobPhoto = Assert.Single(tabletJob.Photos);
        Assert.StartsWith("http://192.168.10.42/photostand/full/stand-a/pic1.jpg?", jobPhoto.Url);
        Assert.StartsWith("http://192.168.10.42/photostand/low/stand-a/pic1.jpg?", jobPhoto.ThumbnailUrl);

        // 3. Local kiosk PC still gets localhost URLs on the very same server instance
        using var localPhotosReq = new HttpRequestMessage(HttpMethod.Get, "/photos");
        localPhotosReq.Headers.Host = "localhost";
        var localPhotosRes = await client.SendAsync(localPhotosReq);
        Assert.Equal(HttpStatusCode.OK, localPhotosRes.StatusCode);
        var localPhotos = await localPhotosRes.Content.ReadFromJsonAsync<PhotoListResponse>();
        Assert.NotNull(localPhotos);
        Assert.StartsWith("http://localhost/photostand/low/stand-a/pic1.jpg?", Assert.Single(localPhotos.Photos).Url);
    }

#pragma warning disable CS1998
    private static async IAsyncEnumerable<T> AsyncEnumerable<T>(IEnumerable<T> items)
    {
        foreach (var item in items)
            yield return item;
    }
#pragma warning restore CS1998
}
