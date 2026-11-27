using System.Text.Json;
using JobSvc.Data;
using JobSvc.Models;
using Microsoft.EntityFrameworkCore;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace JobSvc.Consumers;

public sealed partial class PrintStatusConsumer : BackgroundService
{
    private readonly IRabbitMqConnectionManager _connectionManager;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<PrintStatusConsumer> _logger;

    private static readonly JsonSerializerOptions DeserializeOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public PrintStatusConsumer(
        IRabbitMqConnectionManager connectionManager,
        IServiceScopeFactory scopeFactory,
        ILogger<PrintStatusConsumer> logger)
    {
        _connectionManager = connectionManager;
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var delay = TimeSpan.FromSeconds(1);
        const int maxDelaySeconds = 30;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var connection = await _connectionManager.GetConnectionAsync(stoppingToken);
                using var channel = await connection.CreateChannelAsync(cancellationToken: stoppingToken);

                await channel.BasicQosAsync(prefetchSize: 0, prefetchCount: 1, global: false, cancellationToken: stoppingToken);

                var consumer = new AsyncEventingBasicConsumer(channel);
                consumer.ReceivedAsync += async (_, ea) =>
                {
                    await ProcessDeliveryAsync(
                        channel,
                        ea.DeliveryTag,
                        ea.Body,
                        ea.BasicProperties?.CorrelationId,
                        stoppingToken);
                };

                await channel.BasicConsumeAsync(
                    queue: RabbitMqInitializer.PrintStatusQueue,
                    autoAck: false,
                    consumerTag: "",
                    noLocal: false,
                    exclusive: false,
                    arguments: null,
                    consumer: consumer,
                    cancellationToken: stoppingToken);

                delay = TimeSpan.FromSeconds(1);
                LogConsumerStarted(_logger);

                await Task.Delay(Timeout.Infinite, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                TimeSpan wait = delay + TimeSpan.FromMilliseconds(Random.Shared.Next(0, 500));
                LogConsumerLoopError(_logger, ex, wait.TotalSeconds);
                try
                {
                    await Task.Delay(wait, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, maxDelaySeconds));
            }
        }
    }

    internal async Task ProcessDeliveryAsync(
        IChannel channel,
        ulong deliveryTag,
        ReadOnlyMemory<byte> body,
        string? correlationId,
        CancellationToken stoppingToken)
    {
        string effectiveCorrelationId = string.IsNullOrWhiteSpace(correlationId)
            ? Guid.NewGuid().ToString("N")
            : correlationId;

        using IDisposable? scope = _logger.BeginScope(new Dictionary<string, object?>
        {
            ["service_name"] = "job-svc",
            ["correlation_id"] = effectiveCorrelationId,
            ["delivery_tag"] = deliveryTag
        });

        try
        {
            PrintStatusMessage? message;
            try
            {
                message = JsonSerializer.Deserialize<PrintStatusMessage>(body.Span, DeserializeOptions);
            }
            catch (JsonException jsonEx)
            {
                LogInvalidMessage(_logger, deliveryTag);
                await ForwardToDlqAndRejectAsync(channel, deliveryTag, body, effectiveCorrelationId, $"Invalid JSON: {jsonEx.Message}");
                return;
            }

            if (message is null || message.JobId == Guid.Empty)
            {
                LogInvalidMessage(_logger, deliveryTag);
                await ForwardToDlqAndRejectAsync(channel, deliveryTag, body, effectiveCorrelationId, "Null payload or empty JobId.");
                return;
            }

            await HandleMessageAsync(message, stoppingToken);
            await channel.BasicAckAsync(deliveryTag, multiple: false, cancellationToken: CancellationToken.None);
            LogMessageProcessed(_logger, message.JobId);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            await TryNackAsync(channel, deliveryTag, requeue: true);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            // Permanent payload / missing-entity errors go to DLQ instead of looping forever
            LogPermanentFailure(_logger, ex);
            await ForwardToDlqAndRejectAsync(channel, deliveryTag, body, effectiveCorrelationId, ex.Message);
        }
        catch (Exception ex)
        {
            // Transient DB / network errors are requeued after a short pause instead of discarded
            LogTransientFailure(_logger, ex);
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
            }
            catch (OperationCanceledException)
            {
            }
            await TryNackAsync(channel, deliveryTag, requeue: true);
        }
    }

    public async Task HandleMessageAsync(PrintStatusMessage message, CancellationToken ct)
    {
        if (!Enum.TryParse<JobStatus>(message.Status, ignoreCase: true, out var status))
            throw new ArgumentException($"Unknown job status: '{message.Status}'.", nameof(message));

        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<JobDbContext>();

        if (db.Database.IsRelational())
        {
            var strategy = db.Database.CreateExecutionStrategy();
            await strategy.ExecuteAsync(async () =>
            {
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                var updatedJob = await UpdateJobAsync(db, message, status, ct);
                if (updatedJob is not null)
                {
                    var payload = JobStatusTransitions.BuildNotifyPayload(updatedJob);
                    await db.Database.ExecuteSqlAsync($"SELECT pg_notify('job_status', {payload})", ct);
                }
                await tx.CommitAsync(ct);
            });
        }
        else
        {
            await UpdateJobAsync(db, message, status, ct);
        }
    }

    private async Task<Job?> UpdateJobAsync(JobDbContext db, PrintStatusMessage message, JobStatus status, CancellationToken ct)
    {
        var job = await db.Jobs.FindAsync([message.JobId], ct)
            ?? throw new InvalidOperationException($"Job {message.JobId} not found.");

        if (!JobStatusTransitions.CanApplyPrintStatus(job.Status, status))
        {
            LogIgnoredTransition(_logger, job.Id, job.Status, status);
            return null;
        }

        int safePrinted = Math.Clamp(Math.Max(job.Printed, message.Printed), 0, Math.Max(job.Total, 0));

        job.Status = status;
        job.Printed = safePrinted;
        job.Error = status == JobStatus.Error ? message.Error : null;
        job.UpdatedAt = DateTimeOffset.UtcNow;

        await db.SaveChangesAsync(ct);
        return job;
    }

    private async Task ForwardToDlqAndRejectAsync(
        IChannel channel,
        ulong deliveryTag,
        ReadOnlyMemory<byte> body,
        string correlationId,
        string reason)
    {
        try
        {
            var props = new BasicProperties
            {
                Persistent = true,
                ContentType = "application/json",
                CorrelationId = correlationId,
                Headers = new Dictionary<string, object?>
                {
                    ["x-dlq-reason"] = reason,
                    ["x-dlq-source-queue"] = RabbitMqInitializer.PrintStatusQueue,
                    ["x-dlq-timestamp"] = DateTimeOffset.UtcNow.ToString("O")
                }
            };

            await channel.BasicPublishAsync(
                exchange: RabbitMqInitializer.DeadLetterExchangeName,
                routingKey: RabbitMqInitializer.PrintStatusDlqQueue,
                mandatory: false,
                basicProperties: props,
                body: body,
                cancellationToken: CancellationToken.None);
        }
        catch (Exception dlqEx)
        {
            LogDlqForwardFailed(_logger, dlqEx, deliveryTag);
        }

        await TryNackAsync(channel, deliveryTag, requeue: false);
    }

    private async Task TryNackAsync(IChannel channel, ulong deliveryTag, bool requeue)
    {
        try
        {
            await channel.BasicNackAsync(deliveryTag, multiple: false, requeue: requeue, cancellationToken: CancellationToken.None);
        }
        catch (Exception nackEx)
        {
            LogNackFailed(_logger, nackEx);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "PrintStatusConsumer started, listening to 'print.status'.")]
    private static partial void LogConsumerStarted(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "PrintStatusConsumer loop error. Restarting in {Delay:0.##}s...")]
    private static partial void LogConsumerLoopError(ILogger logger, Exception ex, double delay);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Received null or invalid print.status message at delivery tag {DeliveryTag}. Forwarding to DLQ.")]
    private static partial void LogInvalidMessage(ILogger logger, ulong deliveryTag);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {JobId} status updated successfully from print.status.")]
    private static partial void LogMessageProcessed(ILogger logger, Guid jobId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Ignoring out-of-order transition for job {JobId}: {CurrentStatus} -> {IncomingStatus}.")]
    private static partial void LogIgnoredTransition(ILogger logger, Guid jobId, JobStatus currentStatus, JobStatus incomingStatus);

    [LoggerMessage(Level = LogLevel.Error, Message = "Permanent error processing print.status message. Forwarding to DLQ.")]
    private static partial void LogPermanentFailure(ILogger logger, Exception ex);

    [LoggerMessage(Level = LogLevel.Error, Message = "Transient error processing print.status message. Requeuing.")]
    private static partial void LogTransientFailure(ILogger logger, Exception ex);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to forward rejected message {DeliveryTag} to DLQ.")]
    private static partial void LogDlqForwardFailed(ILogger logger, Exception ex, ulong deliveryTag);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to send NACK after processing error.")]
    private static partial void LogNackFailed(ILogger logger, Exception ex);
}
