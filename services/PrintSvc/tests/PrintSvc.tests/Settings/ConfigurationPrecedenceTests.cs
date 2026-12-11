using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using PrintSvc.Settings;

namespace PrintSvc.tests.Settings;

public class ConfigurationPrecedenceTests
{
    [Fact]
    public void EnvironmentVariablesOverrideAppSettingsLocalJson()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"printsvc-cfg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        const string envKey = "Broker__Password";
        string? previousEnv = Environment.GetEnvironmentVariable(envKey);

        try
        {
            File.WriteAllText(Path.Combine(tempDir, "appsettings.json"), """
                { "Broker": { "Host": "base-host", "Password": "base-password" } }
                """);
            File.WriteAllText(Path.Combine(tempDir, "appsettings.local.json"), """
                { "Broker": { "Host": "local-host", "Password": "local-password" } }
                """);

            Environment.SetEnvironmentVariable(envKey, "env-secret-password");

            var builder = new ConfigurationBuilder()
                .SetBasePath(tempDir)
                .AddJsonFile("appsettings.json", optional: false)
                .AddEnvironmentVariables();

            PrintSvcConfiguration.InsertLocalJsonBeforeOverrides(builder, "appsettings.local.json");
            IConfigurationRoot config = builder.Build();

            // appsettings.local.json overrides appsettings.json
            Assert.Equal("local-host", config["Broker:Host"]);
            // Environment variable overrides appsettings.local.json
            Assert.Equal("env-secret-password", config["Broker:Password"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable(envKey, previousEnv);
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void HostCreateApplicationBuilder_AppSettingsLocalOverridesBaseJsonAndRespectsEnv()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"printsvc-hostcfg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        const string envKey = "Broker__Password";
        string? previousEnv = Environment.GetEnvironmentVariable(envKey);

        try
        {
            File.WriteAllText(Path.Combine(tempDir, "appsettings.json"), """
                {
                  "Broker": { "Host": "localhost", "Username": "", "Password": "" },
                  "Storage": { "Endpoint": "localhost:9000", "AccessKey": "", "SecretKey": "" }
                }
                """);
            File.WriteAllText(Path.Combine(tempDir, "appsettings.local.json"), """
                {
                  "Broker": { "Host": "rabbitmq.stand.local", "Username": "photostand", "Password": "local-password" },
                  "Storage": { "Endpoint": "minio.stand.local:9000", "AccessKey": "photostand", "SecretKey": "local-secret" }
                }
                """);

            Environment.SetEnvironmentVariable(envKey, "env-secret-password");

            var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
            {
                ContentRootPath = tempDir
            });

            PrintSvcConfiguration.InsertLocalJsonBeforeOverrides(builder.Configuration);

            // appsettings.local.json must override empty defaults in appsettings.json
            Assert.Equal("rabbitmq.stand.local", builder.Configuration["Broker:Host"]);
            Assert.Equal("photostand", builder.Configuration["Storage:AccessKey"]);
            Assert.Equal("local-secret", builder.Configuration["Storage:SecretKey"]);
            // Unprefixed environment variable still overrides appsettings.local.json
            Assert.Equal("env-secret-password", builder.Configuration["Broker:Password"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable(envKey, previousEnv);
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void ResolveSafeTempFilePath_IsolatesByJobId()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"printsvc-path-{Guid.NewGuid():N}");
        var settings = new StorageSettings { TempDirectory = tempDir };
        var job1 = Guid.NewGuid();
        var job2 = Guid.NewGuid();

        string p1 = settings.ResolveSafeTempFilePath(job1, "full/photo.jpg");
        string p2 = settings.ResolveSafeTempFilePath(job2, "full/photo.jpg");

        Assert.NotEqual(p1, p2);
        Assert.StartsWith(Path.GetFullPath(tempDir), p1);
        Assert.EndsWith("photo.jpg", p1);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("evil.exe:stream.jpg")]
    [InlineData("full/CON.jpg")]
    [InlineData("full/LPT1.jpeg")]
    public void ResolveSafeTempFilePath_RejectsUnsafeKeys(string key)
    {
        var settings = new StorageSettings { TempDirectory = Path.GetTempPath() };

        Assert.Throws<ArgumentException>(() => settings.ResolveSafeTempFilePath(Guid.NewGuid(), key));
    }
}
