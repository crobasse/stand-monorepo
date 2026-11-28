using JobSvc.Data;
using JobSvc.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Stand.Contracts;

namespace JobSvc.Consumers;

public sealed partial class StuckJobsWatchdog : BackgroundService
{
    private readonly IPrintJobPublisher _publisher;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly WatchdogOptions _options;
    private readonly ILogger<StuckJobsWatchdog> _logger;

    internal StuckJobsWatchdog(
        IRabbitMqConnectionManager connectionManager,
        IServiceScopeFactory scopeFactory,
        IOptions<WatchdogOptions> options,
        ILogger<StuckJobsWatchdog> logger)
        : this(new PrintJobPublisher(connectionManager), scopeFactory, options, logger)
    {
    }

    public StuckJobsWatchdog(
        IPrintJobPublisher publisher,
        IServiceScopeFactory scopeFactory,
        IOptions<WatchdogOptions> options,
        ILogger<StuckJobsWatchdog> logger)
    {
        _publisher = publisher;
        _scopeFactory = scopeFactory;
        _options = options.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(_options.IntervalMinutes));

        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await RunAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    LogRunFailed(_logger, ex);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    public async Task RunAsync(CancellationToken ct)
    {
        var threshold = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(_options.StaleThresholdMinutes);

        IReadOnlyList<Guid> staleJobIds;

        await using (var scope = _scopeFactory.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<JobDbContext>();
            staleJobIds = await db.Jobs
                .Where(j =>
                    (j.Status == JobStatus.Printing || j.Status == JobStatus.Queued || j.Status == JobStatus.Requeued)
                    && j.UpdatedAt < threshold)
                .Select(j => j.Id)
                .ToListAsync(ct);
        }

        if (staleJobIds.Count == 0)
        {
            LogNoStaleJobs(_logger);
            return;
        }

        LogStaleJobsFound(_logger, staleJobIds.Count);

        foreach (var jobId in staleJobIds)
        {
            try
            {
                await ProcessJobAsync(jobId, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                LogJobProcessingFailed(_logger, ex, jobId);
            }
        }
    }

    public async Task ProcessJobAsync(Guid jobId, CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<JobDbContext>();

        var job = await db.Jobs
            .Include(j => j.Photos.OrderBy(p => p.Order))
            .FirstOrDefaultAsync(j => j.Id == jobId, ct);

        if (job is null)
        {
            LogJobNotFound(_logger, jobId);
            return;
        }

        // Re-check status inside the new scope — another process may have completed or archived it
        if (!JobStatusTransitions.IsWatchdogMonitored(job.Status))
            return;

        if (job.RetryCount >= _options.MaxRetries)
            await MarkAsErrorAsync(db, job, ct);
        else
            await RequeueJobAsync(db, job, ct);
    }

    private async Task MarkAsErrorAsync(JobDbContext db, Job job, CancellationToken ct)
    {
        job.Status = JobStatus.Error;
        job.Error = "max retries reached";
        job.UpdatedAt = DateTimeOffset.UtcNow;

        var payload = JobStatusTransitions.BuildNotifyPayload(job);

        if (db.Database.IsRelational())
        {
            var strategy = db.Database.CreateExecutionStrategy();
            await strategy.ExecuteAsync(async () =>
            {
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                await db.SaveChangesAsync(ct);
                await db.Database.ExecuteSqlAsync($"SELECT pg_notify('job_status', {payload})", ct);
                await tx.CommitAsync(ct);
            });
        }
        else
        {
            await db.SaveChangesAsync(ct);
        }

        LogJobMarkedAsError(_logger, job.Id);
    }

    private async Task RequeueJobAsync(JobDbContext db, Job job, CancellationToken ct)
    {
        var orderedPhotos = job.Photos
            .OrderBy(p => p.Order)
            .Select(p => new PrintJobPhoto(p.PhotoStorageKey, p.Copies))
            .ToList();

        int startFromIndex = Math.Clamp(job.Printed, 0, orderedPhotos.Count);
        var message = new PrintJobMessage(job.Id, orderedPhotos, startFromIndex);

        // Commit state transition BEFORE publishing to RabbitMQ to prevent race conditions
        // where a fast print-svc response gets overwritten by 'requeued'.
        job.Status = JobStatus.Requeued;
        job.RetryCount++;
        job.UpdatedAt = DateTimeOffset.UtcNow;

        var payload = JobStatusTransitions.BuildNotifyPayload(job);

        if (db.Database.IsRelational())
        {
            var strategy = db.Database.CreateExecutionStrategy();
            await strategy.ExecuteAsync(async () =>
            {
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                await db.SaveChangesAsync(ct);
                await db.Database.ExecuteSqlAsync($"SELECT pg_notify('job_status', {payload})", ct);
                await tx.CommitAsync(ct);
            });
        }
        else
        {
            await db.SaveChangesAsync(ct);
        }

        await _publisher.PublishAsync(message, correlationId: $"watchdog-{job.Id:N}-{job.RetryCount}", ct: ct);

        LogJobRequeued(_logger, job.Id, job.RetryCount);
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Watchdog found no stale jobs.")]
    private static partial void LogNoStaleJobs(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Watchdog found {Count} stale job(s). Processing...")]
    private static partial void LogStaleJobsFound(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {JobId} reached max retries. Marking as error.")]
    private static partial void LogJobMarkedAsError(ILogger logger, Guid jobId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {JobId} requeued (retry {RetryCount}).")]
    private static partial void LogJobRequeued(ILogger logger, Guid jobId, int retryCount);

    [LoggerMessage(Level = LogLevel.Error, Message = "Watchdog run failed.")]
    private static partial void LogRunFailed(ILogger logger, Exception ex);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to process stale job {JobId}. Skipping.")]
    private static partial void LogJobProcessingFailed(ILogger logger, Exception ex, Guid jobId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Stale job {JobId} not found — may have been deleted. Skipping.")]
    private static partial void LogJobNotFound(ILogger logger, Guid jobId);
}
