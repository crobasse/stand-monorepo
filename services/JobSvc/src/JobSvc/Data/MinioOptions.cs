using System.ComponentModel.DataAnnotations;
using Stand.Contracts;

namespace JobSvc.Data;

public class MinioOptions
{
    public const string SectionName = "MinIO";

    [Required]
    public string Endpoint { get; set; } = string.Empty;

    public string? PublicEndpoint { get; set; }

    public bool? PublicUseSSL { get; set; }

    /// <summary>
    /// When true (e.g. behind Caddy reverse-proxy), presigned URLs are signed against the
    /// incoming HTTP request Host (and X-Forwarded-Proto) so both local kiosk clients
    /// (localhost) and remote LAN tablets (LAN IP / mDNS hostname) can load photos seamlessly.
    /// </summary>
    public bool UseRequestHost { get; set; }

    public string Region { get; set; } = "us-east-1";

    [Required]
    public string AccessKey { get; set; } = string.Empty;

    [Required]
    public string SecretKey { get; set; } = string.Empty;

    public bool UseSSL { get; set; }

    [Required]
    public string Bucket { get; set; } = StorageConstants.DefaultBucket;

    [Range(5, 300)]
    public int RequestTimeoutSeconds { get; set; } = 15;

    [Range(60, 86400)]
    public int PresignedUrlExpirySeconds { get; set; } = 3600;
}
