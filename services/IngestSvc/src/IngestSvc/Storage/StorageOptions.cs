using System.ComponentModel.DataAnnotations;

namespace IngestSvc.Storage;

public sealed class StorageOptions
{
    [Required]
    public string Endpoint { get; set; } = string.Empty;

    [Required]
    public string AccessKey { get; set; } = string.Empty;

    [Required]
    public string SecretKey { get; set; } = string.Empty;

    public bool UseSSL { get; set; }

    [Required]
    public string Bucket { get; set; } = "photostand";

    [Required]
    public string FullPrefix { get; set; } = "full";

    [Required]
    public string LowPrefix { get; set; } = "low";

    [Range(1, 60000)]
    public int RetryInitialDelayMs { get; set; } = 1000;

    [Range(1, 300000)]
    public int RetryMaxDelayMs { get; set; } = 60000;

    [Range(1, 20)]
    public int MaxUploadRetries { get; set; } = 5;

    [Range(5, 300)]
    public int RequestTimeoutSeconds { get; set; } = 30;
}
