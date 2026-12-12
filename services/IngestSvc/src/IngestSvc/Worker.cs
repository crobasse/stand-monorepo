using System.Collections.Concurrent;
using IngestSvc.Naming;
using IngestSvc.Resizing;
using IngestSvc.Storage;
using IngestSvc.Watching;
using IngestSvc.Watermarking;
using Microsoft.Extensions.Options;

namespace IngestSvc;

public partial class Worker : BackgroundService
{
    private const int MaxUploadedFingerprintCache = 2048;

    private readonly ConcurrentDictionary<string, byte> _processingFiles = new();
    private readonly ConcurrentDictionary<string, string> _uploadedPendingMove = new();
    private readonly ILogger<Worker> _logger;
    private readonly IOptions<WatcherOptions> _options;
    private readonly IFileSystemWatcherFactory _factory;
    private readonly IPhotoNamer _namer;
    private readonly IPhotoResizer _resizer;
    private readonly IPhotoUploader _uploader;
    private readonly IPhotoWatermarker _watermarker;
    private readonly SemaphoreSlim _semaphore;
    private readonly ConcurrentDictionary<Task, byte> _activeTasks = new();
    private readonly object _lock = new();
    private bool _isShuttingDown;
    private volatile bool _isWatching;
    private CancellationToken _stoppingToken;

    public Worker(
        ILogger<Worker> logger,
        IOptions<WatcherOptions> options,
        IFileSystemWatcherFactory factory,
        IPhotoNamer namer,
        IPhotoResizer resizer,
        IPhotoUploader uploader,
        IPhotoWatermarker watermarker)
    {
        _logger = logger;
        _options = options;
        _factory = factory;
        _namer = namer;
        _resizer = resizer;
        _uploader = uploader;
        _watermarker = watermarker;
        _semaphore = new SemaphoreSlim(Math.Clamp(options.Value.MaxConcurrency, 1, 16));
    }

    public bool IsWatching => _isWatching;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stoppingToken = stoppingToken;

        if (!string.IsNullOrWhiteSpace(_options.Value.Path))
            Directory.CreateDirectory(_options.Value.Path);

        if (!string.IsNullOrWhiteSpace(_options.Value.ProcessedPath))
            Directory.CreateDirectory(_options.Value.ProcessedPath);

        if (!string.IsNullOrWhiteSpace(_options.Value.FailedPath))
            Directory.CreateDirectory(_options.Value.FailedPath);

        LogWaitingForMinio(_logger);
        try
        {
            await _uploader.EnsureReadyAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            LogMinioReadinessFailure(_logger, ex);
            throw;
        }

        using var watcher = _factory.Create(_options.Value.Path);
        watcher.Filter = "*";
        watcher.NotifyFilter = NotifyFilters.FileName;
        watcher.InternalBufferSize = 65536;
        watcher.Created += OnFileCreated;
        watcher.Renamed += OnFileRenamed;
        watcher.Error += OnWatcherError;
        watcher.EnableRaisingEvents = true;
        _isWatching = true;

        LogWatching(_logger, _options.Value.Path);

        var sweepInterval = TimeSpan.FromMilliseconds(Math.Clamp(_options.Value.SweepIntervalMs, 250, 300_000));
        var sweepTask = Task.Run(async () =>
        {
            try
            {
                using var timer = new PeriodicTimer(sweepInterval);
                SweepDirectory();

                while (await timer.WaitForNextTickAsync(stoppingToken))
                {
                    SweepDirectory();
                }
            }
            catch (OperationCanceledException)
            {
            }
        });

        try
        {
            var completedTask = await Task.WhenAny(sweepTask, Task.Delay(Timeout.Infinite, stoppingToken));
            await completedTask;
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _isWatching = false;
        }

        if (stoppingToken.IsCancellationRequested)
        {
            LogShutdownInitiated(_logger);

            lock (_lock)
            {
                _isShuttingDown = true;
            }

            watcher.EnableRaisingEvents = false;
            watcher.Created -= OnFileCreated;
            watcher.Renamed -= OnFileRenamed;
            watcher.Error -= OnWatcherError;

            await sweepTask;

            var pendingTasks = _activeTasks.Keys.ToList();
            if (pendingTasks.Count > 0)
            {
                LogWaitingForPending(_logger, pendingTasks.Count);
                await Task.WhenAll(pendingTasks);
            }

            LogShutdownComplete(_logger);
        }
    }

    private void SweepDirectory()
    {
        try
        {
            foreach (var existingFile in Directory.GetFiles(_options.Value.Path)
                     .Where(f => SupportedExtensions.Contains(Path.GetExtension(f))))
            {
                EnqueueFile(existingFile);
            }
        }
        catch (Exception ex)
        {
            LogSweepFailed(_logger, ex);
        }
    }

    private static readonly HashSet<string> SupportedExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".jpg", ".jpeg" };

    private void OnFileCreated(object sender, FileSystemEventArgs e)
    {
        if (!SupportedExtensions.Contains(Path.GetExtension(e.FullPath)))
            return;

        EnqueueFile(e.FullPath);
    }

    private void OnFileRenamed(object sender, RenamedEventArgs e)
    {
        if (!SupportedExtensions.Contains(Path.GetExtension(e.FullPath)))
            return;

        EnqueueFile(e.FullPath);
    }

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        LogWatcherBufferError(_logger, e.GetException());
        SweepDirectory();
    }

    private void EnqueueFile(string fullPath)
    {
        if (_processingFiles.ContainsKey(fullPath))
            return;

        lock (_lock)
        {
            if (_isShuttingDown) return;
            if (!_processingFiles.TryAdd(fullPath, 0))
                return;

            var task = Task.Run(() => ProcessSafeAsync(fullPath, _stoppingToken));
            _activeTasks.TryAdd(task, 0);
            _ = task.ContinueWith(t => _activeTasks.TryRemove(t, out _));
        }
    }

    private async Task ProcessSafeAsync(string fullPath, CancellationToken token)
    {
        try
        {
            await ProcessFileAsync(fullPath, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            LogProcessingCancelled(_logger, fullPath);
        }
        catch (Exception ex)
        {
            LogProcessingError(_logger, ex, fullPath);
        }
        finally
        {
            _processingFiles.TryRemove(fullPath, out _);
        }
    }

    internal async Task ProcessFileAsync(
        string fullPath,
        CancellationToken token = default,
        int readinessMaxAttempts = 240,
        int readinessDelayMs = 500)
    {
        string correlationId = Guid.NewGuid().ToString("N");
        string key = _namer.Generate();

        using IDisposable? scope = _logger.BeginScope(new Dictionary<string, object?>
        {
            ["service_name"] = "ingest-svc",
            ["correlation_id"] = correlationId,
            ["photo_key"] = key
        });

        // If a previous run already uploaded this exact file but failed to move it, only retry the move.
        string? fingerprint = TryComputeFileFingerprint(fullPath);
        if (fingerprint is not null
            && _uploadedPendingMove.TryGetValue(fullPath, out var uploadedFp)
            && uploadedFp == fingerprint)
        {
            if (TryMoveFileSafely(fullPath, _options.Value.ProcessedPath, key, uploadSuccess: true))
            {
                _uploadedPendingMove.TryRemove(fullPath, out _);
            }
            return;
        }

        bool uploadSuccess = false;

        try
        {
            await WaitForFileReadyAsync(fullPath, token, readinessMaxAttempts, readinessDelayMs);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (TimeoutException ex)
        {
            LogFileReadinessTimeout(_logger, ex, fullPath);
            TryMoveFileSafely(fullPath, _options.Value.FailedPath, key, uploadSuccess: false);
            return;
        }

        LogFileDetected(_logger, fullPath, key);

        await _semaphore.WaitAsync(token);
        try
        {
            var fileInfo = new FileInfo(fullPath);
            long maxFileSize = _options.Value.MaxFileSizeBytes > 0 ? _options.Value.MaxFileSizeBytes : 50L * 1024 * 1024;
            if (fileInfo.Length <= 0 || fileInfo.Length > maxFileSize)
            {
                throw new InvalidDataException($"File size {fileInfo.Length} bytes is out of allowed range (1..{maxFileSize}).");
            }

            using (var file = File.OpenRead(fullPath))
            {
                using var raw = new MemoryStream((int)Math.Min(fileInfo.Length, int.MaxValue));
                await file.CopyToAsync(raw, token);

                if (!HasValidJpegHeader(raw))
                {
                    throw new InvalidDataException($"File '{Path.GetFileName(fullPath)}' does not have a valid JPEG header.");
                }

                raw.Seek(0, SeekOrigin.Begin);
                Stream fullRes = _watermarker.Apply(raw);
                try
                {
                    var fullResBytes = fullRes is MemoryStream ms ? ms.ToArray() : ReadAllBytes(fullRes);
                    using var forResize = new MemoryStream(fullResBytes, writable: false);
                    using var lowRes = _resizer.Resize(forResize);

                    using var fullResUpload = new MemoryStream(fullResBytes, writable: false);
                    await _uploader.UploadAsync(key, fullResUpload, lowRes, token);
                    uploadSuccess = true;
                }
                finally
                {
                    if (!ReferenceEquals(fullRes, raw))
                    {
                        fullRes.Dispose();
                    }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Leave file in watch/ so next boot ingests it instead of moving it to failed/
            throw;
        }
        catch (Exception ex)
        {
            LogProcessingFailed(_logger, ex, fullPath);
        }
        finally
        {
            _semaphore.Release();
        }

        var destFolder = uploadSuccess ? _options.Value.ProcessedPath : _options.Value.FailedPath;
        if (string.IsNullOrWhiteSpace(destFolder))
            return;

        bool moved = TryMoveFileSafely(fullPath, destFolder, key, uploadSuccess);
        if (uploadSuccess && !moved)
        {
            string? fp = TryComputeFileFingerprint(fullPath);
            if (fp is not null && _uploadedPendingMove.Count < MaxUploadedFingerprintCache)
            {
                _uploadedPendingMove[fullPath] = fp;
            }
        }
    }

    internal static bool HasValidJpegHeader(MemoryStream stream)
    {
        if (stream.Length < 3)
            return false;

        stream.Seek(0, SeekOrigin.Begin);
        Span<byte> header = stackalloc byte[3];
        int read = stream.Read(header);
        return read == 3 && header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF;
    }

    private bool TryMoveFileSafely(string fullPath, string destFolder, string key, bool uploadSuccess)
    {
        if (string.IsNullOrWhiteSpace(destFolder))
            return false;

        try
        {
            string fileName = Path.GetFileName(fullPath);
            string destPath = Path.Combine(destFolder, fileName);

            // Avoid silently overwriting an existing archived photo from another SD card
            if (File.Exists(destPath))
            {
                string stem = Path.GetFileNameWithoutExtension(fileName);
                string ext = Path.GetExtension(fileName);
                string suffix = Path.GetFileNameWithoutExtension(key);
                destPath = Path.Combine(destFolder, $"{stem}_{suffix}{ext}");
            }

            File.Move(fullPath, destPath, overwrite: false);

            if (uploadSuccess)
                LogFileMovedToProcessed(_logger, fullPath);
            else
                LogFileMovedToFailed(_logger, fullPath);

            return true;
        }
        catch (Exception ex)
        {
            LogFileMoveError(_logger, ex, fullPath, destFolder);
            return false;
        }
    }

    private static string? TryComputeFileFingerprint(string fullPath)
    {
        try
        {
            var info = new FileInfo(fullPath);
            if (!info.Exists)
                return null;
            return $"{info.Length}:{info.LastWriteTimeUtc.Ticks}";
        }
        catch
        {
            return null;
        }
    }

    private static byte[] ReadAllBytes(Stream stream)
    {
        using var buf = new MemoryStream();
        stream.CopyTo(buf);
        return buf.ToArray();
    }

    internal static async Task WaitForFileReadyAsync(
        string path,
        CancellationToken cancellationToken = default,
        int maxAttempts = 240,
        int delayMs = 500)
    {
        long previousSize = -1;

        for (int i = 0; i < maxAttempts; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                long currentSize = new FileInfo(path).Length;

                if (currentSize > 0 && currentSize == previousSize)
                {
                    using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
                    return;
                }

                previousSize = currentSize;
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }

            await Task.Delay(delayMs, cancellationToken);
        }

        throw new TimeoutException(
            $"File not ready after {maxAttempts * delayMs / 1000}s: {path}");
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Waiting for S3 storage to become ready...")]
    private static partial void LogWaitingForMinio(ILogger logger);

    [LoggerMessage(Level = LogLevel.Critical, Message = "Failed to ensure S3 readiness. Shutting down worker.")]
    private static partial void LogMinioReadinessFailure(ILogger logger, Exception ex);

    [LoggerMessage(Level = LogLevel.Information, Message = "Watching {Path}")]
    private static partial void LogWatching(ILogger logger, string path);

    [LoggerMessage(Level = LogLevel.Warning, Message = "FileSystemWatcher error detected; triggering fallback directory sweep.")]
    private static partial void LogWatcherBufferError(ILogger logger, Exception ex);

    [LoggerMessage(Level = LogLevel.Information, Message = "Shutdown initiated (SIGTERM received).")]
    private static partial void LogShutdownInitiated(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Waiting for {Count} pending file(s) to complete...")]
    private static partial void LogWaitingForPending(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "Shutdown complete.")]
    private static partial void LogShutdownComplete(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Directory sweep failed.")]
    private static partial void LogSweepFailed(ILogger logger, Exception ex);

    [LoggerMessage(Level = LogLevel.Information, Message = "Processing cancelled for {Path} due to shutdown.")]
    private static partial void LogProcessingCancelled(ILogger logger, string path);

    [LoggerMessage(Level = LogLevel.Error, Message = "Unhandled error processing {Path}.")]
    private static partial void LogProcessingError(ILogger logger, Exception ex, string path);

    [LoggerMessage(Level = LogLevel.Warning, Message = "File readiness timed out for {Path}; moving to failed.")]
    private static partial void LogFileReadinessTimeout(ILogger logger, Exception ex, string path);

    [LoggerMessage(Level = LogLevel.Information, Message = "File detected: {Path} -> key {Key}")]
    private static partial void LogFileDetected(ILogger logger, string path, string key);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to process {Path}.")]
    private static partial void LogProcessingFailed(ILogger logger, Exception ex, string path);

    [LoggerMessage(Level = LogLevel.Information, Message = "File moved to processed: {Path}")]
    private static partial void LogFileMovedToProcessed(ILogger logger, string path);

    [LoggerMessage(Level = LogLevel.Warning, Message = "File moved to failed: {Path}")]
    private static partial void LogFileMovedToFailed(ILogger logger, string path);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to move {Path} to {Destination}.")]
    private static partial void LogFileMoveError(ILogger logger, Exception ex, string path, string destination);
}
