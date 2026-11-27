using System.Text;
using System.Text.Json;
using JobSvc.Models;
using JobSvc.Validation;

namespace JobSvc.Tests.Models;

public class JobStatusTransitionsTests
{
    [Fact]
    public void BuildNotifyPayload_NormalizesStatusLowercaseAndTruncatesHugeError()
    {
        var hugeError = new string('X', 20_000);
        var job = new Job
        {
            Id = Guid.NewGuid(),
            Status = JobStatus.Error,
            Printed = 1,
            Total = 3,
            Error = hugeError
        };

        string payload = JobStatusTransitions.BuildNotifyPayload(job);

        Assert.True(Encoding.UTF8.GetByteCount(payload) < 8000);
        using var doc = JsonDocument.Parse(payload);
        Assert.Equal("error", doc.RootElement.GetProperty("status").GetString());
        Assert.EndsWith("...", doc.RootElement.GetProperty("error").GetString());
    }

    [Theory]
    [InlineData("done", true)]
    [InlineData("DONE", true)]
    [InlineData("error", true)]
    [InlineData("archived", true)]
    [InlineData("printing", false)]
    [InlineData("queued", false)]
    public void IsTerminalSseStatus_IsCaseInsensitive(string status, bool expected)
    {
        Assert.Equal(expected, JobStatusTransitions.IsTerminalSseStatus(status));
    }

    [Theory]
    [InlineData("full/stand-a-123.jpg", "low/stand-a-123.jpg")]
    [InlineData("low/stand-a-123.jpg", null)]
    public void ToThumbnailKey_MapsFullPrefixToLow(string input, string? expected)
    {
        Assert.Equal(expected, JobRequestValidator.ToThumbnailKey(input));
    }
}
