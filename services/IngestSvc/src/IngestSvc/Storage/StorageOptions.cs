using System.ComponentModel.DataAnnotations;
using Stand.Contracts;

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
    public string Bucket { get; set; } = StorageConstants.DefaultBucket;

    [Required]
    public string FullPrefix { get; set; } = StorageConstants.FullPrefix;

    [Required]
    public string LowPrefix { get; set; } = StorageConstants.LowPrefix;

    [Range(1, 60000)]
    public int RetryInitialDelayMs { get; set; } = 1000;

    [Range(1, 300000)]
    public int RetryMaxDelayMs { get; set; } = 60000;

    [Range(1, 20)]
    public int MaxUploadRetries { get; set; } = 5;

    [Range(5, 300)]
    public int RequestTimeoutSeconds { get; set; } = 30;
}
