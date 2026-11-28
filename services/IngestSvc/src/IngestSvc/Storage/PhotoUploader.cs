using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Minio;
using Minio.DataModel.Args;
using Minio.Exceptions;

namespace IngestSvc.Storage;

public sealed partial class PhotoUploader : IPhotoUploader
{
    private readonly IMinioClient _client;
    private readonly StorageOptions _options;
    private readonly ILogger<PhotoUploader> _logger;

    private sealed class BucketNotReadyException(string message) : Exception(message);

    public PhotoUploader(
        IMinioClient client,
        IOptions<StorageOptions> options,
        ILogger<PhotoUploader> logger)
    {
        _client = client;
        _options = options.Value;
        _logger = logger;
    }

    public async Task EnsureReadyAsync(CancellationToken ct = default)
    {
        await ExecuteWithRetryAsync(async () =>
        {
            var args = new BucketExistsArgs().WithBucket(_options.Bucket);
            bool exists = await _client.BucketExistsAsync(args, ct);
            if (!exists)
            {
                LogBucketMissing(_logger, _options.Bucket);
                throw new BucketNotReadyException($"Bucket '{_options.Bucket}' does not exist yet.");
            }
        }, maxAttempts: null, retryBucketMissing: true, ct);

        LogBucketReady(_logger, _options.Bucket);
    }

    public async Task<bool> IsReadyAsync(CancellationToken ct = default)
    {
        try
        {
            var args = new BucketExistsArgs().WithBucket(_options.Bucket);
            return await _client.BucketExistsAsync(args, ct);
        }
        catch (Exception)
        {
            return false;
        }
    }

    public async Task UploadAsync(string key, Stream fullRes, Stream lowRes, CancellationToken ct = default)
    {
        // Invariant: upload full/ BEFORE low/ so GET /photos never exposes a photo whose full/ file is missing.
        string fullObjectName = CombinePrefix(_options.FullPrefix, key);
        string lowObjectName = CombinePrefix(_options.LowPrefix, key);

        await UploadOneAsync(fullObjectName, fullRes, ct);
        try
        {
            await UploadOneAsync(lowObjectName, lowRes, ct);
        }
        catch
        {
            await TryRemoveObjectAsync(fullObjectName);
            throw;
        }
    }

    private async Task UploadOneAsync(string objectName, Stream stream, CancellationToken ct)
    {
        LogUploadStarted(_logger, objectName, _options.Bucket);
        int maxAttempts = Math.Max(1, _options.MaxUploadRetries);

        await ExecuteWithRetryAsync(async () =>
        {
            if (stream.CanSeek)
            {
                stream.Seek(0, SeekOrigin.Begin);
            }

            var args = new PutObjectArgs()
                .WithBucket(_options.Bucket)
                .WithObject(objectName)
                .WithStreamData(stream)
                .WithObjectSize(stream.Length)
                .WithContentType("image/jpeg");

            await _client.PutObjectAsync(args, ct);
        }, maxAttempts: maxAttempts, retryBucketMissing: false, ct);

        LogUploadCompleted(_logger, objectName, _options.Bucket);
    }

    private async Task TryRemoveObjectAsync(string objectName)
    {
        try
        {
            var args = new RemoveObjectArgs()
                .WithBucket(_options.Bucket)
                .WithObject(objectName);
            await _client.RemoveObjectAsync(args, CancellationToken.None);
            LogRollbackRemoved(_logger, objectName, _options.Bucket);
        }
        catch (Exception ex)
        {
            LogRollbackFailed(_logger, ex, objectName, _options.Bucket);
        }
    }

    private async Task ExecuteWithRetryAsync(Func<Task> action, int? maxAttempts, bool retryBucketMissing, CancellationToken ct)
    {
        int initialDelayMs = Math.Max(1, _options.RetryInitialDelayMs);
        int maxDelayMs = Math.Max(initialDelayMs, _options.RetryMaxDelayMs);
        int delayMs = initialDelayMs;
        int attempt = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await action();
                if (attempt > 0)
                    LogConnectionRestored(_logger, attempt);
                return;
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                ct.ThrowIfCancellationRequested();
            }
            catch (Exception ex) when (
                !ct.IsCancellationRequested
                && IsRetriable(ex, retryBucketMissing, ct)
                && (maxAttempts is null || attempt + 1 < maxAttempts.Value))
            {
                attempt++;
                if (attempt == 1)
                    LogConnectionLost(_logger);

                int jitter = delayMs > 1 ? Random.Shared.Next(0, Math.Min(250, delayMs / 2 + 1)) : 0;
                int waitMs = delayMs + jitter;

                LogOperationRetry(_logger, ex, attempt, waitMs);
                await Task.Delay(waitMs, ct);

                delayMs = Math.Min(delayMs * 2, maxDelayMs);
            }
        }
    }

    internal static string CombinePrefix(string prefix, string key)
    {
        string cleanPrefix = (prefix ?? string.Empty).Trim('/');
        string cleanKey = key.TrimStart('/');
        return string.IsNullOrEmpty(cleanPrefix) ? cleanKey : $"{cleanPrefix}/{cleanKey}";
    }

    private static bool IsRetriable(Exception ex, bool retryBucketMissing, CancellationToken ct)
    {
        if (retryBucketMissing && ex is BucketNotReadyException)
            return true;

        if (ex is HttpRequestException or TimeoutException or IOException)
            return true;

        // HttpClient raises TaskCanceledException on HTTP timeouts (not caller cancellation)
        if (ex is TaskCanceledException && !ct.IsCancellationRequested)
            return true;

        if (ex is MinioException)
        {
            string name = ex.GetType().Name;
            if (name is "AuthorizationException"
                or "InvalidBucketNameException"
                or "InvalidObjectNameException"
                or "AccessDeniedException")
            {
                return false;
            }

            if (name == "BucketNotFoundException")
            {
                return retryBucketMissing;
            }

            return true;
        }

        return false;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Bucket {Bucket} does not exist yet. Waiting...")]
    private static partial void LogBucketMissing(ILogger logger, string bucket);

    [LoggerMessage(Level = LogLevel.Information, Message = "S3 bucket {Bucket} is ready.")]
    private static partial void LogBucketReady(ILogger logger, string bucket);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Upload started: {ObjectName} -> bucket {Bucket}")]
    private static partial void LogUploadStarted(ILogger logger, string objectName, string bucket);

    [LoggerMessage(Level = LogLevel.Information, Message = "Upload completed: {ObjectName} -> bucket {Bucket}")]
    private static partial void LogUploadCompleted(ILogger logger, string objectName, string bucket);

    [LoggerMessage(Level = LogLevel.Warning, Message = "S3 connection lost.")]
    private static partial void LogConnectionLost(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "S3 operation failed (attempt {Attempt}). Retrying in {DelayMs} ms...")]
    private static partial void LogOperationRetry(ILogger logger, Exception ex, int attempt, int delayMs);

    [LoggerMessage(Level = LogLevel.Information, Message = "S3 connection restored after {Attempt} attempt(s).")]
    private static partial void LogConnectionRestored(ILogger logger, int attempt);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Rolled back orphaned object {ObjectName} from bucket {Bucket}.")]
    private static partial void LogRollbackRemoved(ILogger logger, string objectName, string bucket);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to roll back orphaned object {ObjectName} from bucket {Bucket}.")]
    private static partial void LogRollbackFailed(ILogger logger, Exception ex, string objectName, string bucket);
}
