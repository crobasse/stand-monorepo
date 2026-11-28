using System.Text.Json;

namespace Stand.Contracts.Tests;

public class ContractSerializationTests
{
    private static readonly Guid SampleJobId = new("12345678-1234-1234-1234-123456789abc");

    [Fact]
    public void PrintJobMessage_RoundTrips_WithExpectedCamelCaseSchema()
    {
        var message = new PrintJobMessage(
            SampleJobId,
            [new PrintJobPhoto("full/stand-a/photo1.jpg", 2)],
            startFromIndex: 1);

        string json = JsonSerializer.Serialize(message, ContractJsonOptions.Default);

        Assert.Contains("\"jobId\":\"12345678-1234-1234-1234-123456789abc\"", json);
        Assert.Contains("\"photoStorageKey\":\"full/stand-a/photo1.jpg\"", json);
        Assert.Contains("\"copies\":2", json);
        Assert.Contains("\"startFromIndex\":1", json);

        var deserialized = JsonSerializer.Deserialize<PrintJobMessage>(json, ContractJsonOptions.Default);
        Assert.NotNull(deserialized);
        Assert.Equal(SampleJobId, deserialized.JobId);
        Assert.Equal(1, deserialized.StartFromIndex);
        Assert.Single(deserialized.Photos);
        Assert.Equal("full/stand-a/photo1.jpg", deserialized.Photos[0].PhotoStorageKey);
        Assert.Equal(2, deserialized.Photos[0].Copies);
    }

    [Fact]
    public void PrintJobMessage_Deserializes_CaseInsensitively()
    {
        string pascalJson = $$"""
            {
              "JobId": "{{SampleJobId}}",
              "Photos": [{ "PhotoStorageKey": "full/a.jpg", "Copies": 3 }],
              "StartFromIndex": 0
            }
            """;

        var deserialized = JsonSerializer.Deserialize<PrintJobMessage>(pascalJson, ContractJsonOptions.Default);

        Assert.NotNull(deserialized);
        Assert.Equal(SampleJobId, deserialized.JobId);
        Assert.Single(deserialized.Photos);
        Assert.Equal(3, deserialized.Photos[0].Copies);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"jobId":"12345678-1234-1234-1234-123456789abc"}""")]
    [InlineData("""{"photos":[{"photoStorageKey":"full/a.jpg","copies":1}]}""")]
    [InlineData("""{"jobId":"12345678-1234-1234-1234-123456789abc","photos":[{"copies":1}]}""")]
    public void PrintJobMessage_RejectsMissingRequiredFields(string json)
    {
        Assert.Throws<JsonException>(() =>
            JsonSerializer.Deserialize<PrintJobMessage>(json, ContractJsonOptions.Default));
    }

    [Fact]
    public void PrintStatusMessage_RoundTrips_WithExpectedCamelCaseSchema()
    {
        var status = new PrintStatusMessage(
            SampleJobId,
            PrintStatusValues.Error,
            printed: 1,
            total: 3,
            error: "Paper jam");

        string json = JsonSerializer.Serialize(status, ContractJsonOptions.Default);

        Assert.Contains("\"jobId\":\"12345678-1234-1234-1234-123456789abc\"", json);
        Assert.Contains("\"status\":\"error\"", json);
        Assert.Contains("\"printed\":1", json);
        Assert.Contains("\"total\":3", json);
        Assert.Contains("\"error\":\"Paper jam\"", json);

        var deserialized = JsonSerializer.Deserialize<PrintStatusMessage>(json, ContractJsonOptions.Default);
        Assert.Equal(status, deserialized);
    }

    [Theory]
    [InlineData("full/stand-a/2026_01.jpg", "low/stand-a/2026_01.jpg")]
    [InlineData("low/stand-a/2026_01.jpg", null)]
    [InlineData("other/photo.jpg", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void StorageConstants_ToThumbnailKey_MapsOnlyFullPrefix(string? input, string? expected)
    {
        Assert.Equal(expected, StorageConstants.ToThumbnailKey(input));
    }

    [Theory]
    [InlineData("low/stand-a/2026_01.jpg", "full/stand-a/2026_01.jpg")]
    [InlineData("full/stand-a/2026_01.jpg", null)]
    [InlineData(null, null)]
    public void StorageConstants_ToFullKey_MapsOnlyLowPrefix(string? input, string? expected)
    {
        Assert.Equal(expected, StorageConstants.ToFullKey(input));
    }

    [Fact]
    public void MessagingConstants_AreNonEmptyAndConsistent()
    {
        Assert.Equal("photostand", MessagingConstants.ExchangeName);
        Assert.Equal("photostand.dlx", MessagingConstants.DeadLetterExchangeName);
        Assert.Equal("print.jobs", MessagingConstants.PrintJobsQueue);
        Assert.Equal("print.status", MessagingConstants.PrintStatusQueue);
        Assert.Equal("print.status.dlq", MessagingConstants.PrintStatusDeadLetterQueue);
    }
}
