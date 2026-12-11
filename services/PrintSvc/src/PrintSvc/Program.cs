using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.Options;
using Minio;
using PrintSvc;
using PrintSvc.Printer;
using PrintSvc.Publisher;
using PrintSvc.Settings;
using PrintSvc.Storage;

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory
});

// Insert appsettings.local.json BEFORE environment variables & CLI args so env overrides always win
PrintSvcConfiguration.InsertLocalJsonBeforeOverrides(builder.Configuration);

builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole(options =>
{
    options.IncludeScopes = true;
    options.TimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffZ";
    options.UseUtcTimestamp = true;
});

builder.Services.AddWindowsService(options =>
{
    options.ServiceName = "PrintSvc";
});

builder.Services.AddOptions<BrokerSettings>()
    .Bind(builder.Configuration.GetSection("Broker"))
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services.AddOptions<StorageSettings>()
    .Bind(builder.Configuration.GetSection("Storage"))
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services.AddOptions<PrintingSettings>()
    .Bind(builder.Configuration.GetSection("Printing"))
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services.AddHostedService<Worker>();
builder.Services.AddSingleton<IResultPublisher, ResultPublisher>();
builder.Services.AddSingleton<IPhotoDownloader, PhotoDownloader>();

if (OperatingSystem.IsWindows())
{
    builder.Services.AddSingleton<IPrintDispatcher, WindowsPrintDispatcher>();
    builder.Services.AddSingleton<IPrintQueueTracker, PrintQueueTracker>();
}
else
{
    builder.Services.AddSingleton<IPrintDispatcher, UnsupportedOsPrintDispatcher>();
    builder.Services.AddSingleton<IPrintQueueTracker, UnsupportedOsPrintQueueTracker>();
}

builder.Services.AddSingleton<IMinioClient>(sp =>
{
    StorageSettings storageConfig = sp.GetRequiredService<IOptions<StorageSettings>>().Value;
    return new MinioClient()
        .WithEndpoint(storageConfig.Endpoint)
        .WithCredentials(storageConfig.AccessKey, storageConfig.SecretKey)
        .WithSSL(storageConfig.UseSSL)
        .WithTimeout(storageConfig.RequestTimeoutSeconds * 1000)
        .Build();
});

IHost host = builder.Build();
await host.RunAsync();

internal static class PrintSvcConfiguration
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
