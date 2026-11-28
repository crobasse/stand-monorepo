using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace Stand.Contracts;

/// <summary>
/// Single photo entry inside a print job message published on the <c>print.jobs</c> queue.
/// </summary>
public sealed record PrintJobPhoto
{
    [JsonRequired]
    [JsonPropertyName("photoStorageKey")]
    public required string PhotoStorageKey { get; init; }

    [JsonPropertyName("copies")]
    public int Copies { get; init; }

    [JsonConstructor]
    public PrintJobPhoto()
    {
    }

    [SetsRequiredMembers]
    public PrintJobPhoto(string photoStorageKey, int copies)
    {
        PhotoStorageKey = photoStorageKey;
        Copies = copies;
    }
}

/// <summary>
/// Command message published by JobSvc and consumed by PrintSvc on the <c>print.jobs</c> queue.
/// </summary>
public sealed record PrintJobMessage
{
    [JsonRequired]
    [JsonPropertyName("jobId")]
    public required Guid JobId { get; init; }

    [JsonRequired]
    [JsonPropertyName("photos")]
    public required List<PrintJobPhoto> Photos { get; init; }

    [JsonPropertyName("startFromIndex")]
    public int StartFromIndex { get; init; }

    [JsonConstructor]
    public PrintJobMessage()
    {
    }

    [SetsRequiredMembers]
    public PrintJobMessage(Guid jobId, List<PrintJobPhoto> photos, int startFromIndex = 0)
    {
        JobId = jobId;
        Photos = photos;
        StartFromIndex = startFromIndex;
    }
}
