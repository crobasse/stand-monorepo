namespace Stand.Contracts;

/// <summary>
/// Shared S3 / MinIO bucket and object key prefix conventions used by IngestSvc, JobSvc, and PrintSvc.
/// </summary>
public static class StorageConstants
{
    public const string DefaultBucket = "photostand";
    public const string FullPrefix = "full";
    public const string LowPrefix = "low";
    public const string FullPrefixWithSlash = "full/";
    public const string LowPrefixWithSlash = "low/";

    public static string? ToThumbnailKey(string? fullPhotoKey)
    {
        if (string.IsNullOrEmpty(fullPhotoKey))
            return null;

        return fullPhotoKey.StartsWith(FullPrefixWithSlash, StringComparison.Ordinal)
            ? LowPrefixWithSlash + fullPhotoKey[FullPrefixWithSlash.Length..]
            : null;
    }

    public static string? ToFullKey(string? lowPhotoKey)
    {
        if (string.IsNullOrEmpty(lowPhotoKey))
            return null;

        return lowPhotoKey.StartsWith(LowPrefixWithSlash, StringComparison.Ordinal)
            ? FullPrefixWithSlash + lowPhotoKey[LowPrefixWithSlash.Length..]
            : null;
    }
}
