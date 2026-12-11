using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using PrintSvc.Printer;
using PrintSvc.Publisher;
using PrintSvc.Settings;
using PrintSvc.Storage;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Stand.Contracts;

namespace PrintSvc;

public class Worker : BackgroundService
{
    private readonly BrokerSettings _broker;
    private readonly StorageSettings _storage;
    private readonly PrintingSettings _printing;
    private readonly ILogger<Worker> _logger;
    private readonly IPhotoDownloader _downloader;
    private readonly IResultPublisher _publisher;
    private readonly IPrintDispatcher _printDispatcher;
    private readonly IPrintQueueTracker _printQueueTracker;

    private readonly SemaphoreSlim _inFlightLock = new(1, 1);

    private IConnection? _connection;
    private IChannel? _consumeChannel;
    private IChannel? _publishChannel;
    private CancellationToken _stoppingToken;

    public Worker(
        IOptions<BrokerSettings> brokerOptions,
        IOptions<StorageSettings> storageOptions,
        IOptions<PrintingSettings> printingOptions,
        ILogger<Worker> logger,
        IPhotoDownloader downloader,
        IResultPublisher publisher,
        IPrintDispatcher printDispatcher,
        IPrintQueueTracker printQueueTracker)
    {
        _broker = brokerOptions.Value;
        _storage = storageOptions.Value;
        _printing = printingOptions.Value;
        _logger = logger;
        _downloader = downloader;
        _publisher = publisher;
        _printDispatcher = printDispatcher;
        _printQueueTracker = printQueueTracker;
    }

    internal static PrintJobMessage? DeserializeJob(string message, ILogger<Worker>? logger = null)
    {
        try
        {
            return JsonSerializer.Deserialize<PrintJobMessage>(message, ContractJsonOptions.Default);
        }
        catch (Exception ex)
        {
            string messagePreview = CreateMessagePreview(message);
            logger?.LogError(ex, "Error while deserializing broker message. Preview: {MessagePreview}", messagePreview);
            return null;
        }
    }

    private static string CreateMessagePreview(string message)
    {
        const int MaxPreviewLength = 256;
        string sanitized = message.Replace("\r", "").Replace("\n", "");

        if (sanitized.Length <= MaxPreviewLength)
            return sanitized;

        return sanitized[..MaxPreviewLength] + "...";
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stoppingToken = stoppingToken;

        _downloader.CleanupOrphanedTempFiles();

        var factory = new ConnectionFactory
        {
            HostName = _broker.Host,
            Port = _broker.Port,
            UserName = _broker.Username,
            Password = _broker.Password,
            AutomaticRecoveryEnabled = true,
            RequestedHeartbeat = TimeSpan.FromSeconds(30),
            NetworkRecoveryInterval = TimeSpan.FromSeconds(5)
        };

        Task<IConnection> brokerTask = ConnectToBrokerAsync(factory, stoppingToken);
        Task storageTask = WaitForStorageAsync(stoppingToken);

        try
        {
            await Task.WhenAll(brokerTask, storageTask);
            _connection = brokerTask.Result;
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            if (brokerTask.IsCompletedSuccessfully)
            {
                await brokerTask.Result.DisposeAsync();
            }
            return;
        }

        _connection.ConnectionShutdownAsync += OnConnectionShutdownAsync;
        _connection.RecoverySucceededAsync += OnRecoverySucceededAsync;
        _connection.ConnectionRecoveryErrorAsync += OnConnectionRecoveryErrorAsync;

        try
        {
            _consumeChannel = await _connection.CreateChannelAsync(cancellationToken: stoppingToken);
            _publishChannel = await _connection.CreateChannelAsync(cancellationToken: stoppingToken);

            await _consumeChannel.BasicQosAsync(
                prefetchSize: 0,
                prefetchCount: _broker.PrefetchCount,
                global: false,
                cancellationToken: stoppingToken);

            if (!string.IsNullOrWhiteSpace(_broker.Exchange))
            {
                await _consumeChannel.ExchangeDeclareAsync(
                    exchange: _broker.Exchange,
                    type: ExchangeType.Direct,
                    durable: true,
                    autoDelete: false,
                    arguments: null,
                    cancellationToken: stoppingToken);
            }

            await _consumeChannel.QueueDeclareAsync(
                queue: _broker.JobsQueue,
                durable: true,
                exclusive: false,
                autoDelete: false,
                arguments: null,
                cancellationToken: stoppingToken);

            if (!string.IsNullOrWhiteSpace(_broker.Exchange))
            {
                await _consumeChannel.QueueBindAsync(
                    queue: _broker.JobsQueue,
                    exchange: _broker.Exchange,
                    routingKey: _broker.JobsQueue,
                    arguments: null,
                    cancellationToken: stoppingToken);
            }

            var consumer = new AsyncEventingBasicConsumer(_consumeChannel);
            consumer.ReceivedAsync += Consumer_ReceivedAsync;

            await _consumeChannel.BasicConsumeAsync(
                queue: _broker.JobsQueue,
                autoAck: false,
                consumer: consumer,
                cancellationToken: stoppingToken);

            _logger.LogInformation(
                "PrintSvc ready. Waiting for messages on queue '{Queue}' (prefetch={Prefetch}).",
                _broker.JobsQueue,
                _broker.PrefetchCount);

            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            _logger.LogInformation("Shutdown requested. Draining active print job before closing broker connection.");
        }
        finally
        {
            // Wait for any in-flight delivery callback to finish ACK/NACK cleanly
            await _inFlightLock.WaitAsync(CancellationToken.None);
            _inFlightLock.Release();

            if (_connection != null)
            {
                _connection.ConnectionShutdownAsync -= OnConnectionShutdownAsync;
                _connection.RecoverySucceededAsync -= OnRecoverySucceededAsync;
                _connection.ConnectionRecoveryErrorAsync -= OnConnectionRecoveryErrorAsync;
            }

            if (_consumeChannel != null)
            {
                await _consumeChannel.CloseAsync(CancellationToken.None);
                await _consumeChannel.DisposeAsync();
            }

            if (_publishChannel != null)
            {
                await _publishChannel.CloseAsync(CancellationToken.None);
                await _publishChannel.DisposeAsync();
            }

            if (_connection != null)
            {
                await _connection.CloseAsync(CancellationToken.None);
                await _connection.DisposeAsync();
            }
        }
    }

    private async Task<IConnection> ConnectToBrokerAsync(ConnectionFactory factory, CancellationToken ct)
    {
        int attempt = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                IConnection connection = await factory.CreateConnectionAsync(ct);
                _logger.LogInformation("Connected to RabbitMQ broker at {Host}:{Port}.", _broker.Host, _broker.Port);
                return connection;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                attempt++;
                int delay = ExponentialDelayWithJitterMs(attempt);
                _logger.LogError(ex, "Failed to connect to broker (attempt {Attempt}). Retrying in {Delay}ms.", attempt, delay);
                await Task.Delay(delay, ct);
            }
        }
    }

    private async Task WaitForStorageAsync(CancellationToken ct)
    {
        int attempt = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await _downloader.PingAsync(ct);
                _logger.LogInformation("S3 storage bucket '{Bucket}' is available at {Endpoint}.",
                    _storage.Bucket, _storage.Endpoint);
                return;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                attempt++;
                int delay = ExponentialDelayWithJitterMs(attempt);
                _logger.LogError(ex, "Failed to reach storage (attempt {Attempt}). Retrying in {Delay}ms.", attempt, delay);
                await Task.Delay(delay, ct);
            }
        }
    }

    private static int ExponentialDelayWithJitterMs(int attempt)
    {
        int baseMs = (int)Math.Min(1000 * Math.Pow(2, attempt - 1), 30_000);
        int jitter = Random.Shared.Next(0, 500);
        return baseMs + jitter;
    }

    private Task OnConnectionShutdownAsync(object sender, ShutdownEventArgs args)
    {
        if (args.Initiator != ShutdownInitiator.Application)
        {
            _logger.LogWarning("Broker connection lost ({ReplyCode} {ReplyText}). Automatic recovery in progress.",
                args.ReplyCode, args.ReplyText);
        }
        return Task.CompletedTask;
    }

    private Task OnRecoverySucceededAsync(object sender, AsyncEventArgs args)
    {
        _logger.LogInformation("Broker connection recovered successfully.");
        return Task.CompletedTask;
    }

    private Task OnConnectionRecoveryErrorAsync(object sender, ConnectionRecoveryErrorEventArgs args)
    {
        _logger.LogError(args.Exception, "Broker connection recovery attempt failed.");
        return Task.CompletedTask;
    }

    private async Task Consumer_ReceivedAsync(object sender, BasicDeliverEventArgs @event)
    {
        var consumeChannel = _consumeChannel;
        var publishChannel = _publishChannel ?? consumeChannel;

        if (consumeChannel == null || publishChannel == null)
        {
            _logger.LogError("Dropping message {DeliveryTag}: channels unavailable during shutdown.", @event.DeliveryTag);
            return;
        }

        string? correlationId = @event.BasicProperties?.CorrelationId;
        await HandleDeliveryAsync(consumeChannel, publishChannel, @event.DeliveryTag, @event.Body, correlationId, _stoppingToken);
    }

    internal async Task HandleDeliveryAsync(
        IChannel consumeChannel,
        IChannel publishChannel,
        ulong deliveryTag,
        ReadOnlyMemory<byte> body,
        string? correlationId,
        CancellationToken ct)
    {
        string effectiveCorrelationId = string.IsNullOrWhiteSpace(correlationId)
            ? Guid.NewGuid().ToString("N")
            : correlationId;

        using IDisposable? scope = _logger.BeginScope(new Dictionary<string, object?>
        {
            ["service_name"] = "print-svc",
            ["correlation_id"] = effectiveCorrelationId,
            ["delivery_tag"] = deliveryTag
        });

        await _inFlightLock.WaitAsync(CancellationToken.None);
        try
        {
            string message = Encoding.UTF8.GetString(body.Span);
            _logger.LogDebug("Received broker message ({Bytes} bytes).", body.Length);

            PrintJobMessage? job = DeserializeJob(message, _logger);
            if (job == null)
            {
                _logger.LogError("Rejecting message {DeliveryTag}: failed to deserialize job.", deliveryTag);
                await consumeChannel.BasicRejectAsync(deliveryTag: deliveryTag, requeue: false, cancellationToken: CancellationToken.None);
                return;
            }

            string? validationError = ValidateJob(job);
            if (validationError != null)
            {
                _logger.LogError("Rejecting message {DeliveryTag} for job {JobId}: {Reason}",
                    deliveryTag, job.JobId, validationError);

                if (job.JobId != Guid.Empty)
                {
                    try
                    {
                        await _publisher.PublishAsync(
                            publishChannel,
                            CreateErrorResult(job.JobId, 0, job.Photos?.Count ?? 0, validationError),
                            CancellationToken.None,
                            effectiveCorrelationId);
                    }
                    catch (Exception pubEx)
                    {
                        _logger.LogError(pubEx, "Failed to publish validation error for job {JobId}.", job.JobId);
                    }
                }

                await consumeChannel.BasicRejectAsync(deliveryTag: deliveryTag, requeue: false, cancellationToken: CancellationToken.None);
                return;
            }

            try
            {
                await ProcessPhotosAsync(job, publishChannel, ct, effectiveCorrelationId);
                await consumeChannel.BasicAckAsync(deliveryTag: deliveryTag, multiple: false, cancellationToken: CancellationToken.None);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                _logger.LogWarning("Job {JobId} interrupted by shutdown; requeuing message {DeliveryTag}.",
                    job.JobId, deliveryTag);
                await consumeChannel.BasicNackAsync(
                    deliveryTag: deliveryTag,
                    multiple: false,
                    requeue: true,
                    cancellationToken: CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unhandled error processing job {JobId}; requeuing message {DeliveryTag}.",
                    job.JobId, deliveryTag);
                await consumeChannel.BasicNackAsync(
                    deliveryTag: deliveryTag,
                    multiple: false,
                    requeue: true,
                    cancellationToken: CancellationToken.None);
            }
        }
        finally
        {
            _inFlightLock.Release();
        }
    }

    internal static string? ValidateJob(PrintJobMessage job)
    {
        if (job.Photos is null || job.Photos.Count == 0)
        {
            return "Job contains no photos.";
        }

        if (job.StartFromIndex < 0 || job.StartFromIndex > job.Photos.Count)
        {
            return $"StartFromIndex {job.StartFromIndex} is out of bounds for Photos count {job.Photos.Count}.";
        }

        for (int i = 0; i < job.Photos.Count; i++)
        {
            PrintJobPhoto photo = job.Photos[i];
            if (photo is null || string.IsNullOrWhiteSpace(photo.PhotoStorageKey))
            {
                return $"Photo at index {i} has an empty PhotoStorageKey.";
            }

            if (photo.Copies < 1 || photo.Copies > short.MaxValue)
            {
                return $"Photo '{photo.PhotoStorageKey}' has invalid copy count {photo.Copies} (allowed: 1..{short.MaxValue}).";
            }
        }

        return null;
    }

    internal async Task ProcessPhotosAsync(
        PrintJobMessage job,
        IChannel publishChannel,
        CancellationToken ct = default,
        string? correlationId = null)
    {
        using IDisposable? jobScope = _logger.BeginScope(new Dictionary<string, object?>
        {
            ["job_id"] = job.JobId
        });

        int printed = job.StartFromIndex;
        int total = job.Photos.Count;

        // Immediately transition job to "printing" so StuckJobsWatchdog monitors even the first photo
        if (job.StartFromIndex < total)
        {
            await _publisher.PublishAsync(
                publishChannel,
                new PrintStatusMessage
                {
                    JobId = job.JobId,
                    Status = PrintStatusValues.Printing,
                    Printed = printed,
                    Total = total
                },
                ct,
                correlationId);
        }

        foreach (PrintJobPhoto photo in job.Photos.Skip(job.StartFromIndex))
        {
            ct.ThrowIfCancellationRequested();

            string? tempPath = null;
            try
            {
                DownloadResult downloadResult = await _downloader.DownloadAsync(job, photo, ct: ct);
                if (!downloadResult.Success)
                {
                    _logger.LogError("Stopping job {JobId}: download failed for {Key}: {Error}",
                        job.JobId, photo.PhotoStorageKey, downloadResult.Error);

                    await _publisher.PublishAsync(
                        publishChannel,
                        CreateErrorResult(job.JobId, printed, total, downloadResult.Error ?? "Download failed."),
                        CancellationToken.None,
                        correlationId);
                    return;
                }

                tempPath = downloadResult.FilePath ?? _storage.ResolveSafeTempFilePath(job.JobId, photo.PhotoStorageKey);

                await SendDownloadedPhotoToPrinterAsync(job.JobId, photo, tempPath, ct);
                printed++;

                await _publisher.PublishAsync(
                    publishChannel,
                    new PrintStatusMessage
                    {
                        JobId = job.JobId,
                        Status = PrintStatusValues.Printing,
                        Printed = printed,
                        Total = total
                    },
                    CancellationToken.None,
                    correlationId);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Stopping job {JobId}: failed to print photo {Key}.",
                    job.JobId, photo.PhotoStorageKey);

                await _publisher.PublishAsync(
                    publishChannel,
                    CreateErrorResult(job.JobId, printed, total, ex.Message),
                    CancellationToken.None,
                    correlationId);
                return;
            }
            finally
            {
                if (!string.IsNullOrEmpty(tempPath) && File.Exists(tempPath))
                {
                    try
                    {
                        File.Delete(tempPath);
                        _logger.LogDebug("Deleted temp photo {Path} for job {JobId}.", tempPath, job.JobId);
                    }
                    catch (Exception delEx)
                    {
                        _logger.LogWarning(delEx, "Failed to delete temp photo {Path} for job {JobId}.", tempPath, job.JobId);
                    }
                }
            }
        }

        await _publisher.PublishAsync(
            publishChannel,
            new PrintStatusMessage
            {
                JobId = job.JobId,
                Status = PrintStatusValues.Done,
                Printed = printed,
                Total = total
            },
            CancellationToken.None,
            correlationId);

        _logger.LogInformation("Job {JobId} completed ({Printed}/{Total} photos printed).", job.JobId, printed, total);
    }

    internal static PrintStatusMessage CreateErrorResult(Guid jobId, int printed, int total, string error) =>
        new()
        {
            JobId = jobId,
            Status = PrintStatusValues.Error,
            Printed = printed,
            Total = total,
            Error = error
        };

    private async Task SendDownloadedPhotoToPrinterAsync(Guid jobId, PrintJobPhoto photo, string downloadedPhotoPath, CancellationToken ct)
    {
        _logger.LogInformation(
            "Sending photo {Key} (copies={Copies}) for job {JobId} to printer '{Printer}'.",
            photo.PhotoStorageKey,
            photo.Copies,
            jobId,
            string.IsNullOrWhiteSpace(_printing.PrinterName) ? "(default)" : _printing.PrinterName);

        var dispatchWatch = Stopwatch.StartNew();
        string documentName = _printDispatcher.Print(
            new FileInfo(downloadedPhotoPath),
            _printing.PrinterName,
            photo.Copies,
            _printing.PaperWidthInches,
            _printing.PaperHeightInches);

        await _printQueueTracker.WaitForCompletionAsync(documentName, photo.Copies, dispatchWatch.Elapsed, ct);
    }
}
