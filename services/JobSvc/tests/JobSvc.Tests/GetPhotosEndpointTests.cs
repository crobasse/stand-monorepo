using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text;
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

namespace JobSvc.Tests;

public class GetPhotosEndpointTests : IDisposable
{
    private readonly List<WebApplicationFactory<Program>> _factories = [];

    public void Dispose()
    {
        foreach (var factory in _factories)
            factory.Dispose();
    }

    private WebApplicationFactory<Program> CreateFactory(
        IEnumerable<Item>? minioItems = null,
        string presignedUrlBase = "https://minio.example.com",
        bool failStorage = false,
        Dictionary<string, byte[]>? objectPayloads = null,
        Action<ListObjectsArgs>? onListObjects = null)
    {
        var items = (minioItems ?? []).ToList();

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
                .Returns((ListObjectsArgs args, CancellationToken _) =>
                {
                    onListObjects?.Invoke(args);
                    return AsyncEnumerable(items);
                });
        }

        var objectsMock = new Mock<IObjectOperations>();
        objectsMock
            .Setup(o => o.PresignedGetObjectAsync(It.IsAny<PresignedGetObjectArgs>()))
            .ReturnsAsync($"{presignedUrlBase}/photo.jpg");

        var minioMock = new Mock<IMinioClient>();
        if (objectPayloads is not null)
        {
            minioMock
                .Setup(m => m.GetObjectAsync(It.IsAny<GetObjectArgs>(), It.IsAny<CancellationToken>()))
                .Returns(async (GetObjectArgs args, CancellationToken ct) =>
                {
                    var key = (string?)typeof(GetObjectArgs)
                        .GetProperty("ObjectName", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                        ?.GetValue(args);
                    var cb = (Func<Stream, CancellationToken, Task>?)typeof(GetObjectArgs)
                        .GetProperty("CallBack", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                        ?.GetValue(args);
                    if (key is not null && cb is not null && objectPayloads.TryGetValue(key, out var bytes))
                    {
                        using var ms = new MemoryStream(bytes, writable: false);
                        await cb(ms, ct);
                    }
                    return default!;
                });
        }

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
                services.AddSingleton<IObjectOperations>(_ => objectsMock.Object);
                services.AddSingleton<IMinioClient>(_ => minioMock.Object);
            });
        });

        _factories.Add(factory);
        return factory;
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

    [Fact]
    public async Task GetPhotos_EmptyBucket_ReturnsEmptyList()
    {
        var factory = CreateFactory([]);
        var response = await factory.CreateClient().GetAsync("/photos");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<PhotoListResponse>();
        Assert.NotNull(body);
        Assert.Empty(body.Photos);
        Assert.Equal(0, body.Total);
    }

    [Fact]
    public async Task GetPhotos_WithObjects_ReturnsPhotoList()
    {
        var factory = CreateFactory([
            MakeItem("low/a.jpg"),
            MakeItem("low/b.jpg"),
        ]);

        var response = await factory.CreateClient().GetAsync("/photos");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<PhotoListResponse>();
        Assert.NotNull(body);
        Assert.Equal(2, body.Total);
        Assert.Equal(2, body.Photos.Count);
    }

    [Fact]
    public async Task GetPhotos_IncludesPresignedUrls()
    {
        var factory = CreateFactory(
            [MakeItem("low/a.jpg")],
            presignedUrlBase: "https://minio.example.com");

        var body = await (await factory.CreateClient().GetAsync("/photos"))
            .Content.ReadFromJsonAsync<PhotoListResponse>();

        Assert.NotNull(body);
        var photo = Assert.Single(body.Photos);
        Assert.Equal("low/a.jpg", photo.Key);
        Assert.NotEmpty(photo.Url);
    }

    [Fact]
    public async Task GetPhotos_FiltersDirectoryObjects()
    {
        var factory = CreateFactory([
            MakeItem("low/", isDir: true),
            MakeItem("low/a.jpg"),
        ]);

        var body = await (await factory.CreateClient().GetAsync("/photos"))
            .Content.ReadFromJsonAsync<PhotoListResponse>();

        Assert.NotNull(body);
        Assert.Equal(1, body.Total);
        Assert.DoesNotContain(body.Photos, p => p.Key.EndsWith('/'));
    }

    [Fact]
    public async Task GetPhotos_LimitAndOffset_ReturnCorrectSliceAndCapMaxLimit()
    {
        var items = Enumerable.Range(1, 120).Select(i => MakeItem($"low/{i:D3}.jpg")).ToList();
        var factory = CreateFactory(items);

        var capped = await (await factory.CreateClient().GetAsync("/photos?limit=500"))
            .Content.ReadFromJsonAsync<PhotoListResponse>();
        Assert.NotNull(capped);
        Assert.Equal(120, capped.Total);
        Assert.Equal(100, capped.Photos.Count);

        var sliced = await (await factory.CreateClient().GetAsync("/photos?limit=2&offset=1"))
            .Content.ReadFromJsonAsync<PhotoListResponse>();
        Assert.NotNull(sliced);
        Assert.Equal(120, sliced.Total);
        Assert.Equal(["low/002.jpg", "low/003.jpg"], sliced.Photos.Select(p => p.Key));
    }

    [Fact]
    public async Task GetPhotos_DefaultLimit50_WhenNotSpecified()
    {
        var items = Enumerable.Range(1, 60).Select(i => MakeItem($"low/{i:D3}.jpg"));
        var factory = CreateFactory(items);

        var body = await (await factory.CreateClient().GetAsync("/photos"))
            .Content.ReadFromJsonAsync<PhotoListResponse>();

        Assert.NotNull(body);
        Assert.Equal(60, body.Total);
        Assert.Equal(50, body.Photos.Count);
    }

    [Fact]
    public async Task GetPhotos_PhotosOrderedByKeyAlphabetically()
    {
        var factory = CreateFactory([
            MakeItem("low/c.jpg"),
            MakeItem("low/a.jpg"),
            MakeItem("low/b.jpg"),
        ]);

        var body = await (await factory.CreateClient().GetAsync("/photos"))
            .Content.ReadFromJsonAsync<PhotoListResponse>();

        Assert.NotNull(body);
        Assert.Equal(["low/a.jpg", "low/b.jpg", "low/c.jpg"],
            body.Photos.Select(p => p.Key).ToList());
    }

    [Fact]
    public async Task GetPhotos_WhenStorageUnavailable_Returns503()
    {
        var factory = CreateFactory(failStorage: true);

        var response = await factory.CreateClient().GetAsync("/photos");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task GetPhotos_QualityFull_ListsFullPrefix()
    {
        string? capturedPrefix = null;
        var factory = CreateFactory(
            [MakeItem("full/a.jpg")],
            onListObjects: args =>
            {
                capturedPrefix = (string?)typeof(ListObjectsArgs)
                    .GetProperty("Prefix", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                    ?.GetValue(args);
            });

        var response = await factory.CreateClient().GetAsync("/photos?limit=1&quality=full");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("full/", capturedPrefix);
        var body = await response.Content.ReadFromJsonAsync<PhotoListResponse>();
        Assert.NotNull(body);
        var photo = Assert.Single(body.Photos);
        Assert.Equal("full/a.jpg", photo.Key);
    }

    [Fact]
    public async Task GetPhotos_InvalidQuality_Returns400()
    {
        var factory = CreateFactory([]);

        var response = await factory.CreateClient().GetAsync("/photos?quality=ultra");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task ExportPhotos_StreamsValidZipOfFullObjects()
    {
        var payloadA = Encoding.UTF8.GetBytes("fake-jpeg-a");
        var payloadB = Encoding.UTF8.GetBytes("fake-jpeg-b-longer");
        string? capturedPrefix = null;

        var factory = CreateFactory(
            [
                MakeItem("full/", isDir: true),
                MakeItem("full/20261211_b.jpg"),
                MakeItem("full/20261211_a.jpg"),
            ],
            objectPayloads: new Dictionary<string, byte[]>
            {
                ["full/20261211_a.jpg"] = payloadA,
                ["full/20261211_b.jpg"] = payloadB,
            },
            onListObjects: args =>
            {
                capturedPrefix = (string?)typeof(ListObjectsArgs)
                    .GetProperty("Prefix", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                    ?.GetValue(args);
            });

        var response = await factory.CreateClient().GetAsync("/photos/export");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("full/", capturedPrefix);
        Assert.Equal("application/zip", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition?.DispositionType);
        Assert.EndsWith(".zip", response.Content.Headers.ContentDisposition?.FileName?.Trim('"'));

        var zipBytes = await response.Content.ReadAsByteArrayAsync();
        using var zipStream = new MemoryStream(zipBytes);
        using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read);

        Assert.Equal(["20261211_a.jpg", "20261211_b.jpg"], archive.Entries.Select(e => e.FullName).ToList());

        using var entryA = archive.GetEntry("20261211_a.jpg")!.Open();
        using var msA = new MemoryStream();
        await entryA.CopyToAsync(msA);
        Assert.Equal(payloadA, msA.ToArray());

        using var entryB = archive.GetEntry("20261211_b.jpg")!.Open();
        using var msB = new MemoryStream();
        await entryB.CopyToAsync(msB);
        Assert.Equal(payloadB, msB.ToArray());
    }

    [Fact]
    public async Task ExportPhotos_EmptyBucket_ReturnsValidEmptyZip()
    {
        var factory = CreateFactory([]);

        var response = await factory.CreateClient().GetAsync("/photos/export");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/zip", response.Content.Headers.ContentType?.MediaType);

        var zipBytes = await response.Content.ReadAsByteArrayAsync();
        using var zipStream = new MemoryStream(zipBytes);
        using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read);
        Assert.Empty(archive.Entries);
    }

    [Fact]
    public async Task ExportPhotos_WhenStorageUnavailable_Returns503()
    {
        var factory = CreateFactory(failStorage: true);

        var response = await factory.CreateClient().GetAsync("/photos/export");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }
}
