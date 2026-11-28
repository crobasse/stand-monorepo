using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Minio;
using Minio.DataModel.Args;
using Minio.Exceptions;
using PrintSvc.Settings;
using Stand.Contracts;

namespace PrintSvc.Storage;

public sealed class PhotoDownloader(
    IMinioClient client,
    IOptions<StorageSettings> storageOptions,
    ILogger<PhotoDownloader> logger) : IPhotoDownloader
{
    private readonly IMinioClient _client = client;
    private readonly StorageSettings _storage = storageOptions.Value;
    private readonly ILogger<PhotoDownloader> _logger = logger;

    public async Task<DownloadResult> DownloadAsync(
        PrintJobMessage job,
        PrintJobPhoto photo,
        int maxtries = 3,
        int delay = 1000,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(photo.PhotoStorageKey))
        {
            _logger.LogError("Rejecting photo for job {JobId}: empty storage key.", job.JobId);
            return new DownloadResult(false, "Photo storage key cannot be empty.");
        }

        string extension = Path.GetExtension(photo.PhotoStorageKey).ToLowerInvariant();
        if (extension != ".jpg" && extension != ".jpeg")
        {
            _logger.LogError("Rejecting photo {Key} for job {JobId}: unsupported format '{Extension}'.",
                photo.PhotoStorageKey, job.JobId, extension);
            return new DownloadResult(false, $"Unsupported file format: {extension}");
        }

        string destinationPath;
        try
        {
            destinationPath = _storage.ResolveSafeTempFilePath(job.JobId, photo.PhotoStorageKey);
        }
        catch (ArgumentException ex)
        {
            _logger.LogError(ex, "Rejecting unsafe photo key {Key} for job {JobId}.", photo.PhotoStorageKey, job.JobId);
            return new DownloadResult(false, ex.Message);
        }

        string tempDirectory = _storage.GetResolvedTempDirectory();
        Directory.CreateDirectory(tempDirectory);

        int attempts = Math.Max(1, maxtries);
        var args = new GetObjectArgs()
            .WithBucket(_storage.Bucket)
            .WithObject(photo.PhotoStorageKey)
            .WithFile(destinationPath);

        for (int attempt = 1; attempt <= attempts; attempt++)
        {
            try
            {
                await _client.GetObjectAsync(args, ct);

                string? validationError = ValidateDownloadedJpeg(destinationPath, _storage.MaxFileSizeBytes);
                if (validationError != null)
                {
                    DeleteFileQuietly(destinationPath);
                    _logger.LogError("Downloaded photo {Key} for job {JobId} failed validation: {Reason}",
                        photo.PhotoStorageKey, job.JobId, validationError);
                    return new DownloadResult(false, validationError);
                }

                _logger.LogDebug("Downloaded photo {Key} for job {JobId} to {DestinationPath}.",
                    photo.PhotoStorageKey, job.JobId, destinationPath);
                return new DownloadResult(true, FilePath: destinationPath);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                DeleteFileQuietly(destinationPath);
                throw;
            }
            catch (Exception ex) when (IsPermanentError(ex))
            {
                DeleteFileQuietly(destinationPath);
                _logger.LogError(ex, "Permanent storage error downloading {Key} for job {JobId}.",
                    photo.PhotoStorageKey, job.JobId);
                return new DownloadResult(false, $"Photo unavailable in storage: {Path.GetFileName(photo.PhotoStorageKey)}");
            }
            catch (Exception ex) when (IsRetriableError(ex, ct) && attempt < attempts)
            {
                DeleteFileQuietly(destinationPath);
                int waitMs = ComputeBackoffMs(delay, attempt);
                _logger.LogWarning(ex,
                    "Download attempt {Attempt}/{MaxTries} failed for {Key} (job {JobId}). Retrying in {Delay}ms.",
                    attempt, attempts, photo.PhotoStorageKey, job.JobId, waitMs);
                if (waitMs > 0)
                {
                    await Task.Delay(waitMs, ct);
                }
            }
            catch (Exception ex)
            {
                DeleteFileQuietly(destinationPath);
                _logger.LogError(ex,
                    "Download failed for {Key} (job {JobId}) after {Attempt}/{MaxTries} attempt(s).",
                    photo.PhotoStorageKey, job.JobId, attempt, attempts);
                return new DownloadResult(false, $"Error while downloading the photo: {Path.GetFileName(photo.PhotoStorageKey)}");
            }
        }

        return new DownloadResult(false, "Download failed.");
    }

    public async Task PingAsync(CancellationToken ct = default)
    {
        var args = new BucketExistsArgs().WithBucket(_storage.Bucket);
        bool exists = await _client.BucketExistsAsync(args, ct);
        if (!exists)
        {
            throw new InvalidOperationException($"Bucket '{_storage.Bucket}' does not exist or is not accessible.");
        }
    }

    public void CleanupOrphanedTempFiles()
    {
        string tempDir = _storage.GetResolvedTempDirectory();
        if (!Directory.Exists(tempDir))
        {
            return;
        }

        int removed = 0;
        foreach (string file in Directory.EnumerateFiles(tempDir))
        {
            try
            {
                File.Delete(file);
                removed++;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to delete orphaned temp file {Path}.", file);
            }
        }

        if (removed > 0)
        {
            _logger.LogInformation("Cleaned up {Count} orphaned temp file(s) from {TempDir}.", removed, tempDir);
        }
    }

    internal static string? ValidateDownloadedJpeg(string path, long maxFileSizeBytes)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
        {
            return "Downloaded photo file does not exist on disk.";
        }

        if (info.Length == 0)
        {
            return "Downloaded photo file is empty.";
        }

        if (info.Length > maxFileSizeBytes)
        {
            return $"Downloaded photo exceeds maximum allowed size ({info.Length} > {maxFileSizeBytes} bytes).";
        }

        Span<byte> header = stackalloc byte[3];
        using FileStream stream = info.OpenRead();
        int read = stream.Read(header);
        if (read < 3 || header[0] != 0xFF || header[1] != 0xD8 || header[2] != 0xFF)
        {
            return "Downloaded file does not have a valid JPEG header.";
        }

        return null;
    }

    private static bool IsPermanentError(Exception ex)
    {
        if (ex is MinioException)
        {
            string typeName = ex.GetType().Name;
            return typeName is "ObjectNotFoundException"
                or "BucketNotFoundException"
                or "AuthorizationException"
                or "AccessDeniedException"
                or "InvalidObjectNameException"
                or "InvalidBucketNameException";
        }

        return false;
    }

    private static bool IsRetriableError(Exception ex, CancellationToken ct) =>
        ex is MinioException
            or HttpRequestException
            or IOException
            or TimeoutException
        || (ex is TaskCanceledException && !ct.IsCancellationRequested);

    private static int ComputeBackoffMs(int baseDelayMs, int attempt)
    {
        if (baseDelayMs <= 0)
        {
            return 0;
        }

        double scaled = baseDelayMs * Math.Pow(2, attempt - 1);
        int capped = (int)Math.Min(scaled, 30_000);
        int jitter = Random.Shared.Next(0, Math.Min(250, Math.Max(1, baseDelayMs / 2)));
        return capped + jitter;
    }

    private void DeleteFileQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
                _logger.LogDebug("Deleted partial/invalid temp file {Path}.", path);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to delete temp file {Path}.", path);
        }
    }
}
