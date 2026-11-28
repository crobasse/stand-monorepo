using System.ComponentModel.DataAnnotations;
using Stand.Contracts;

namespace PrintSvc.Settings;

public sealed class StorageSettings
{
    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    [Required]
    public string Endpoint { get; set; } = string.Empty;

    [Required]
    public string AccessKey { get; set; } = string.Empty;

    [Required]
    public string SecretKey { get; set; } = string.Empty;

    [Required]
    public string Bucket { get; set; } = StorageConstants.DefaultBucket;

    public string TempDirectory { get; set; } = "./tmp/";

    public bool UseSSL { get; set; }

    [Range(5, 300)]
    public int RequestTimeoutSeconds { get; set; } = 30;

    [Range(1024, 500_000_000)]
    public long MaxFileSizeBytes { get; set; } = 50L * 1024 * 1024;

    public string GetResolvedTempDirectory()
    {
        string dir = string.IsNullOrWhiteSpace(TempDirectory) ? "./tmp/" : TempDirectory;
        return Path.IsPathRooted(dir)
            ? Path.GetFullPath(dir)
            : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, dir));
    }

    public string ResolveSafeTempFilePath(Guid jobId, string photoStorageKey)
    {
        if (string.IsNullOrWhiteSpace(photoStorageKey))
        {
            throw new ArgumentException("Photo storage key cannot be empty.", nameof(photoStorageKey));
        }

        // Reject NTFS Alternate Data Streams and control characters before extracting basename
        if (photoStorageKey.Contains(':') || photoStorageKey.Any(char.IsControl))
        {
            throw new ArgumentException($"Invalid characters in photo storage key '{photoStorageKey}'.", nameof(photoStorageKey));
        }

        string normalizedKey = photoStorageKey.Replace('\\', '/');
        string fileName = Path.GetFileName(normalizedKey);

        if (string.IsNullOrWhiteSpace(fileName)
            || fileName is "." or ".."
            || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new ArgumentException($"Invalid file name derived from key '{photoStorageKey}'.", nameof(photoStorageKey));
        }

        string baseName = Path.GetFileNameWithoutExtension(fileName);
        if (WindowsReservedNames.Contains(baseName))
        {
            throw new ArgumentException($"Reserved Windows device name in key '{photoStorageKey}'.", nameof(photoStorageKey));
        }

        string tempDir = GetResolvedTempDirectory();
        string uniqueFileName = $"{jobId:N}_{fileName}";
        string candidate = Path.GetFullPath(Path.Combine(tempDir, uniqueFileName));

        string expectedPrefix = tempDir.EndsWith(Path.DirectorySeparatorChar)
            ? tempDir
            : tempDir + Path.DirectorySeparatorChar;

        if (!candidate.StartsWith(expectedPrefix, StringComparison.Ordinal))
        {
            throw new ArgumentException($"Resolved path escapes temp directory for key '{photoStorageKey}'.", nameof(photoStorageKey));
        }

        return candidate;
    }
}
