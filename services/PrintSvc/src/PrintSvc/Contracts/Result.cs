using System.Text.Json.Serialization;

namespace PrintSvc.Contracts;

public static class PrintStatus
{
    public const string Printing = "printing";
    public const string Done = "done";
    public const string Error = "error";
}

public class Result
{
    [JsonPropertyName("jobId")]
    public Guid JobId { get; set; }

    [JsonPropertyName("status")]
    public string Status { get; set; } = string.Empty;

    [JsonPropertyName("printed")]
    public int Printed { get; set; }

    [JsonPropertyName("total")]
    public int Total { get; set; }

    [JsonPropertyName("error")]
    public string? Error { get; set; }
}
