using System.Text.Json.Serialization;

namespace Stand.Contracts;

/// <summary>
/// Status update event published by PrintSvc and consumed by JobSvc on the <c>print.status</c> queue.
/// </summary>
public sealed record PrintStatusMessage
{
    [JsonPropertyName("jobId")]
    public Guid JobId { get; init; }

    [JsonPropertyName("status")]
    public string Status { get; init; } = string.Empty;

    [JsonPropertyName("printed")]
    public int Printed { get; init; }

    [JsonPropertyName("total")]
    public int Total { get; init; }

    [JsonPropertyName("error")]
    public string? Error { get; init; }

    [JsonConstructor]
    public PrintStatusMessage()
    {
    }

    public PrintStatusMessage(Guid jobId, string status, int printed, int total, string? error = null)
    {
        JobId = jobId;
        Status = status;
        Printed = printed;
        Total = total;
        Error = error;
    }
}
