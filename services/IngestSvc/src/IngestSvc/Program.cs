using IngestSvc;
using IngestSvc.Naming;
using IngestSvc.Resizing;
using IngestSvc.Storage;
using IngestSvc.Watching;
using IngestSvc.Watermarking;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.Options;
using Minio;

var builder = WebApplication.CreateBuilder(args);

IngestSvcConfiguration.InsertLocalJsonBeforeOverrides(builder.Configuration);

if (!builder.Environment.IsDevelopment())
{
    builder.Logging.ClearProviders();
    builder.Logging.AddJsonConsole(options =>
    {
        options.IncludeScopes = true;
        options.TimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffZ";
        options.UseUtcTimestamp = true;
    });
}

builder.Services.AddOptions<WatcherOptions>()
    .Bind(builder.Configuration.GetSection("Watcher"))
    .ValidateDataAnnotations()
    .Validate(o =>
    {
        string watch = Path.GetFullPath(o.Path);
        string processed = Path.GetFullPath(o.ProcessedPath);
        string failed = Path.GetFullPath(o.FailedPath);
        return !string.Equals(watch, processed, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(watch, failed, StringComparison.OrdinalIgnoreCase);
    }, "Watcher ProcessedPath and FailedPath must be distinct from Watcher Path.")
    .ValidateOnStart();

builder.Services.AddOptions<ResizeOptions>()
    .Bind(builder.Configuration.GetSection("Resize"))
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services.AddOptions<StorageOptions>()
    .Bind(builder.Configuration.GetSection("Storage"))
    .ValidateDataAnnotations()
    .Validate(o => o.RetryMaxDelayMs >= o.RetryInitialDelayMs,
        "Storage RetryMaxDelayMs must be greater than or equal to RetryInitialDelayMs.")
    .ValidateOnStart();

builder.Services.AddOptions<WatermarkOptions>()
    .Bind(builder.Configuration.GetSection("Watermark"))
    .ValidateDataAnnotations()
    .Validate(o => string.IsNullOrWhiteSpace(o.BottomLeftPath) || File.Exists(o.BottomLeftPath),
        "Watermark BottomLeftPath does not exist.")
    .Validate(o => string.IsNullOrWhiteSpace(o.BottomRightPath) || File.Exists(o.BottomRightPath),
        "Watermark BottomRightPath does not exist.")
    .ValidateOnStart();

builder.Services.AddSingleton<IFileSystemWatcherFactory, FileSystemWatcherFactory>();
builder.Services.AddSingleton<IPhotoNamer, PhotoNamer>();
builder.Services.AddSingleton<IPhotoResizer, PhotoResizer>();
builder.Services.AddSingleton<IPhotoUploader, PhotoUploader>();
builder.Services.AddSingleton<IPhotoWatermarker, PhotoWatermarker>();

builder.Services.AddSingleton<Worker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Worker>());

builder.Services.Configure<HostOptions>(options =>
{
    options.ShutdownTimeout = TimeSpan.FromSeconds(30);
    options.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.StopHost;
});

builder.Services.AddSingleton<IMinioClient>(sp =>
{
    var storageConfig = sp.GetRequiredService<IOptions<StorageOptions>>().Value;
    return new MinioClient()
        .WithEndpoint(storageConfig.Endpoint)
        .WithCredentials(storageConfig.AccessKey, storageConfig.SecretKey)
        .WithSSL(storageConfig.UseSSL)
        .WithTimeout(storageConfig.RequestTimeoutSeconds * 1000)
        .Build();
});

var app = builder.Build();

// Liveness probe
app.MapGet("/health", (Worker worker) => Results.Ok(new
{
    status = "healthy",
    watching = worker.IsWatching
}));

// Readiness probe verifying watcher status, watch directory and S3 bucket reachability
app.MapGet("/ready", async (
    Worker worker,
    IPhotoUploader uploader,
    IOptions<WatcherOptions> watcherOptions,
    CancellationToken ct) =>
{
    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
    timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));

    bool dirReady = Directory.Exists(watcherOptions.Value.Path);
    bool storageReady = await uploader.IsReadyAsync(timeoutCts.Token);
    bool watching = worker.IsWatching;

    bool isReady = dirReady && storageReady && watching;
    var body = new
    {
        status = isReady ? "ready" : "unhealthy",
        checks = new
        {
            watcher = watching ? "healthy" : "starting",
            directory = dirReady ? "healthy" : "unhealthy",
            storage = storageReady ? "healthy" : "unhealthy"
        }
    };

    return isReady
        ? Results.Ok(body)
        : Results.Json(body, statusCode: StatusCodes.Status503ServiceUnavailable);
});

app.Run();

public partial class Program { }

internal static class IngestSvcConfiguration
{
    internal static void InsertLocalJsonBeforeOverrides(IConfigurationBuilder configuration, string fileName = "appsettings.local.json")
    {
        var localSource = new JsonConfigurationSource
        {
            Path = fileName,
            Optional = true,
            ReloadOnChange = false
        };
        localSource.ResolveFileProvider();

        // Place right after the last JsonConfigurationSource (appsettings*.json) so
        // appsettings.local.json overrides appsettings.json even when Host.CreateApplicationBuilder
        // registers a prefixed DOTNET_ EnvironmentVariablesConfigurationSource earlier in Sources.
        int lastJsonIndex = -1;
        for (int i = 0; i < configuration.Sources.Count; i++)
        {
            if (configuration.Sources[i] is JsonConfigurationSource)
            {
                lastJsonIndex = i;
            }
        }

        int insertIndex;
        if (lastJsonIndex >= 0)
        {
            insertIndex = lastJsonIndex + 1;
        }
        else
        {
            insertIndex = configuration.Sources.Count;
            for (int i = 0; i < configuration.Sources.Count; i++)
            {
                if (configuration.Sources[i] is EnvironmentVariablesConfigurationSource env
                    && string.IsNullOrEmpty(env.Prefix))
                {
                    insertIndex = i;
                    break;
                }
            }
        }

        configuration.Sources.Insert(insertIndex, localSource);
    }
}
