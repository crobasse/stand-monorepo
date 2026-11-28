using System.ComponentModel.DataAnnotations;

namespace IngestSvc.Watching;

public sealed class WatcherOptions
{
    [Required]
    public string Path { get; set; } = string.Empty;

    [Required]
    public string StandId { get; set; } = string.Empty;

    [Required]
    public string ProcessedPath { get; set; } = string.Empty;

    [Required]
    public string FailedPath { get; set; } = string.Empty;

    [Range(1, 16)]
    public int MaxConcurrency { get; set; } = 4;

    [Range(1024, 500_000_000)]
    public long MaxFileSizeBytes { get; set; } = 50L * 1024 * 1024;
}
