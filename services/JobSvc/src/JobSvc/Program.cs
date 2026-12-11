using System.IO.Compression;
using System.Text.Json;
using System.Threading.Channels;
using JobSvc.Consumers;
using JobSvc.Data;
using JobSvc.Listeners;
using JobSvc.Models;
using JobSvc.Validation;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.Options;
using Minio;
using Minio.ApiEndpoints;
using Minio.DataModel.Args;
using RabbitMQ.Client;
using Stand.Contracts;

var builder = WebApplication.CreateBuilder(args);

JobSvcConfiguration.InsertLocalJsonBeforeOverrides(builder.Configuration);

if (!builder.Environment.IsDevelopment())
{
    builder.Logging.ClearProviders();
    builder.Logging.AddJsonConsole(options =>
    {
        options.IncludeScopes = true;
        options.TimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffZ";
        options.UseUtcTimestamp = true;
    });
}

builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        var origins = builder.Configuration["Cors:AllowedOrigins"];
        if (string.IsNullOrWhiteSpace(origins) || origins.Trim() == "*")
        {
            policy.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader();
        }
        else
        {
            var parsed = origins.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            policy.WithOrigins(parsed).AllowAnyMethod().AllowAnyHeader();
        }
    });
});

// Database configuration
builder.Services.AddOptions<DatabaseOptions>()
    .Bind(builder.Configuration.GetSection(DatabaseOptions.SectionName))
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services.AddDbContext<JobDbContext>((sp, options) =>
{
    var dbOptions = sp.GetRequiredService<IOptions<DatabaseOptions>>().Value;
    options.UseNpgsql(dbOptions.Postgres, npgsql =>
    {
        npgsql.EnableRetryOnFailure(
            maxRetryCount: 3,
            maxRetryDelay: TimeSpan.FromSeconds(5),
            errorCodesToAdd: null);
        npgsql.CommandTimeout(30);
    });
});

// RabbitMQ options, connection manager & publisher
builder.Services.AddOptions<RabbitMqOptions>()
    .Bind(builder.Configuration.GetSection(RabbitMqOptions.SectionName))
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services.AddSingleton<IConnectionFactory>(sp =>
{
    var options = sp.GetRequiredService<IOptions<RabbitMqOptions>>().Value;
    return new ConnectionFactory
    {
        Uri = new Uri(options.Uri),
        AutomaticRecoveryEnabled = true,
        RequestedHeartbeat = TimeSpan.FromSeconds(30),
        NetworkRecoveryInterval = TimeSpan.FromSeconds(5)
    };
});
builder.Services.AddSingleton<IRabbitMqConnectionManager, RabbitMqConnectionManager>();
builder.Services.AddSingleton<IRabbitMqInitializer, RabbitMqInitializer>();
builder.Services.AddSingleton<IPrintJobPublisher, PrintJobPublisher>();
builder.Services.AddHostedService<PrintStatusConsumer>();

// Watchdog
builder.Services.AddOptions<WatchdogOptions>()
    .Bind(builder.Configuration.GetSection(WatchdogOptions.SectionName))
    .ValidateDataAnnotations()
    .ValidateOnStart();
builder.Services.AddHostedService<StuckJobsWatchdog>();

// PostgreSQL LISTEN/NOTIFY -> SSE broadcaster
builder.Services.AddSingleton<INpgsqlConnectionFactory, NpgsqlConnectionFactory>();
builder.Services.AddSingleton(_ => Channel.CreateUnbounded<StatusUpdate>());
builder.Services.AddSingleton(sp => sp.GetRequiredService<Channel<StatusUpdate>>().Writer);
builder.Services.AddSingleton(sp => sp.GetRequiredService<Channel<StatusUpdate>>().Reader);
builder.Services.AddSingleton<StatusUpdateBroadcaster>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<StatusUpdateBroadcaster>());
builder.Services.AddSingleton<JobStatusListener>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<JobStatusListener>());

// MinIO / RustFS S3 clients with explicit timeouts
builder.Services.AddOptions<MinioOptions>()
    .Bind(builder.Configuration.GetSection(MinioOptions.SectionName))
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services.AddSingleton<IMinioClient>(sp =>
{
    var opts = sp.GetRequiredService<IOptions<MinioOptions>>().Value;
    return new MinioClient()
        .WithEndpoint(opts.Endpoint)
        .WithCredentials(opts.AccessKey, opts.SecretKey)
        .WithRegion(opts.Region)
        .WithSSL(opts.UseSSL)
        .WithTimeout(opts.RequestTimeoutSeconds * 1000)
        .Build();
});
builder.Services.AddSingleton<IBucketOperations>(sp => (IBucketOperations)sp.GetRequiredService<IMinioClient>());
builder.Services.AddSingleton<IObjectOperations>(sp =>
{
    var opts = sp.GetRequiredService<IOptions<MinioOptions>>().Value;
    if (string.IsNullOrWhiteSpace(opts.PublicEndpoint) || opts.PublicEndpoint == opts.Endpoint)
        return (IObjectOperations)sp.GetRequiredService<IMinioClient>();

    return (IObjectOperations)new MinioClient()
        .WithEndpoint(opts.PublicEndpoint)
        .WithCredentials(opts.AccessKey, opts.SecretKey)
        .WithRegion(opts.Region)
        .WithSSL(opts.PublicUseSSL ?? opts.UseSSL)
        .WithTimeout(opts.RequestTimeoutSeconds * 1000)
        .Build();
});
builder.Services.AddSingleton<IPresignedUrlGenerator, MinioPresignedUrlGenerator>();

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

var app = builder.Build();

// Ensure database is migrated and RabbitMQ topology initialized on startup with capped backoff
using (var scope = app.Services.CreateScope())
{
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
    var db = scope.ServiceProvider.GetRequiredService<JobDbContext>();
    var rabbitInitializer = scope.ServiceProvider.GetRequiredService<IRabbitMqInitializer>();

    var retryCount = 0;
    const int maxRetries = 10;
    var delay = TimeSpan.FromSeconds(2);
    var maxDelay = TimeSpan.FromSeconds(30);

    while (true)
    {
        try
        {
            logger.LogInformation("Applying database migrations (attempt {Attempt}/{MaxRetries})...", retryCount + 1, maxRetries);
            if (db.Database.IsRelational())
                await db.Database.MigrateAsync();
            else
                await db.Database.EnsureCreatedAsync();
            logger.LogInformation("Database migrations applied successfully.");

            using var initCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await rabbitInitializer.InitializeAsync(initCts.Token);
            break;
        }
        catch (Exception ex) when (retryCount < maxRetries)
        {
            retryCount++;
            logger.LogWarning(ex, "Startup initialization attempt {Attempt} failed. Retrying in {Delay}...", retryCount, delay);
            await Task.Delay(delay);
            delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, maxDelay.TotalSeconds));
        }
    }
}

// Correlation ID & structured logging scope middleware
app.Use(async (context, next) =>
{
    const string headerName = "X-Request-ID";
    string correlationId = context.Request.Headers.TryGetValue(headerName, out var incoming)
        && !string.IsNullOrWhiteSpace(incoming)
            ? incoming.ToString()
            : Guid.NewGuid().ToString("N");

    context.TraceIdentifier = correlationId;
    context.Response.Headers[headerName] = correlationId;

    var logger = context.RequestServices.GetRequiredService<ILogger<Program>>();
    using (logger.BeginScope(new Dictionary<string, object?>
    {
        ["service_name"] = "job-svc",
        ["correlation_id"] = correlationId
    }))
    {
        await next();
    }
});

app.UseCors();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI(c => c.RoutePrefix = string.Empty);
}

// Liveness probe
app.MapGet("/health", () => Results.Ok(new { status = "healthy" }));

// Readiness probe verifying PostgreSQL, RabbitMQ, S3 and LISTEN connection
app.MapGet("/ready", async (
    JobDbContext db,
    IRabbitMqConnectionManager rabbitManager,
    IBucketOperations bucket,
    IOptions<MinioOptions> minioOptions,
    JobStatusListener listener,
    CancellationToken ct) =>
{
    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
    timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));
    var checkCt = timeoutCts.Token;

    bool dbHealthy;
    try
    {
        dbHealthy = await db.Database.CanConnectAsync(checkCt);
    }
    catch
    {
        dbHealthy = false;
    }

    bool rabbitHealthy = rabbitManager.IsConnected;

    bool storageHealthy;
    try
    {
        storageHealthy = await bucket.BucketExistsAsync(
            new BucketExistsArgs().WithBucket(minioOptions.Value.Bucket),
            checkCt);
    }
    catch
    {
        storageHealthy = false;
    }

    bool listenerHealthy = listener.IsListening;
    bool allCoreHealthy = dbHealthy && rabbitHealthy && storageHealthy;

    var body = new
    {
        status = allCoreHealthy ? (listenerHealthy ? "ready" : "degraded") : "unhealthy",
        checks = new
        {
            postgres = dbHealthy ? "healthy" : "unhealthy",
            rabbitmq = rabbitHealthy ? "healthy" : "unhealthy",
            storage = storageHealthy ? "healthy" : "unhealthy",
            listener = listenerHealthy ? "healthy" : "degraded"
        }
    };

    return allCoreHealthy
        ? Results.Ok(body)
        : Results.Json(body, statusCode: StatusCodes.Status503ServiceUnavailable);
});

const int MaxPageLimit = 100;

app.MapPost("/jobs", async (
    [FromBody] CreateJobRequest? request,
    HttpContext httpContext,
    JobDbContext db,
    IPrintJobPublisher publisher,
    ILogger<Program> logger,
    CancellationToken ct) =>
{
    string? validationError = JobRequestValidator.ValidateCreateJob(request);
    if (validationError is not null)
    {
        return Results.BadRequest(validationError);
    }

    var validRequest = request!;
    var job = new Job
    {
        Total = validRequest.Photos.Count,
        Status = JobStatus.Queued,
        TicketNumber = validRequest.TicketNumber,
        Photos = validRequest.Photos.Select((p, index) => new JobPhoto
        {
            PhotoStorageKey = p.PhotoStorageKey,
            Copies = p.Copies,
            Order = index
        }).ToList()
    };

    db.Jobs.Add(job);
    await db.SaveChangesAsync(ct);

    try
    {
        var message = new PrintJobMessage(
            job.Id,
            validRequest.Photos.Select(p => new PrintJobPhoto(p.PhotoStorageKey, p.Copies)).ToList(),
            startFromIndex: 0);

        await publisher.PublishAsync(message, httpContext.TraceIdentifier, ct);
        logger.LogInformation("Job {JobId} created and published to RabbitMQ.", job.Id);
    }
    catch (Exception ex)
    {
        // Job is persisted as 'queued'; StuckJobsWatchdog will automatically rescue and republish it.
        logger.LogError(ex, "Failed to publish job {JobId} to RabbitMQ; watchdog will retry.", job.Id);
    }

    return Results.Created($"/jobs/{job.Id}", new JobResponse(job.Id, job.Status.ToString().ToLowerInvariant(), job.CreatedAt));
});

app.MapGet("/jobs", async (
    [FromQuery] string? status,
    [FromQuery] int? limit,
    [FromQuery] int? offset,
    [FromQuery] string? sort,
    JobDbContext db,
    CancellationToken ct) =>
{
    var effectiveLimit = Math.Clamp(limit is null or <= 0 ? 50 : limit.Value, 1, MaxPageLimit);
    var effectiveOffset = offset is null or < 0 ? 0 : offset.Value;

    var query = db.Jobs.AsNoTracking().Where(j => j.Status != JobStatus.Archived);

    if (!string.IsNullOrEmpty(status))
    {
        var statuses = status.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => Enum.TryParse<JobStatus>(s, true, out var js) ? js : (JobStatus?)null)
            .Where(s => s.HasValue)
            .Select(s => s!.Value)
            .ToList();

        if (statuses.Count > 0)
            query = query.Where(j => statuses.Contains(j.Status));
    }

    var total = await query.CountAsync(ct);

    query = sort == "status"
        ? query
            .OrderBy(j =>
                j.Status == JobStatus.Printing ? 0 :
                j.Status == JobStatus.Requeued ? 1 :
                j.Status == JobStatus.Queued ? 2 :
                j.Status == JobStatus.Error ? 3 : 4)
            .ThenByDescending(j => j.CreatedAt)
        : query.OrderByDescending(j => j.CreatedAt);

    var jobs = await query
        .Skip(effectiveOffset)
        .Take(effectiveLimit)
        .Select(j => new JobListItemDto(
            j.Id,
            j.Status.ToString().ToLower(),
            j.Total,
            j.Printed,
            j.RetryCount,
            j.TicketNumber,
            j.CreatedAt,
            j.UpdatedAt,
            j.Error))
        .ToListAsync(ct);

    return Results.Ok(new JobListResponse(jobs, total));
});

app.MapGet("/jobs/{jobId:guid}", async (
    Guid jobId,
    HttpContext httpContext,
    JobDbContext db,
    IPresignedUrlGenerator presignedUrls,
    ILogger<Program> logger,
    CancellationToken ct) =>
{
    var job = await db.Jobs
        .AsNoTracking()
        .Include(j => j.Photos.OrderBy(p => p.Order))
        .FirstOrDefaultAsync(j => j.Id == jobId, ct);

    if (job is null)
        return Results.NotFound();

    var orderedPhotos = job.Photos.OrderBy(p => p.Order).ToList();

    try
    {
        var photos = await Task.WhenAll(orderedPhotos.Select(async p =>
        {
            var url = await presignedUrls.GetPresignedUrlAsync(p.PhotoStorageKey, httpContext.Request);

            string? thumbnailUrl = null;
            string? thumbKey = JobRequestValidator.ToThumbnailKey(p.PhotoStorageKey);
            if (thumbKey is not null)
            {
                thumbnailUrl = await presignedUrls.GetPresignedUrlAsync(thumbKey, httpContext.Request);
            }

            return new JobPhotoDto(p.PhotoStorageKey, p.Copies, url, thumbnailUrl);
        }));

        return Results.Ok(new JobDetailDto(
            job.Id,
            job.Status.ToString().ToLowerInvariant(),
            job.Total,
            job.Printed,
            job.RetryCount,
            job.TicketNumber,
            job.CreatedAt,
            job.UpdatedAt,
            [.. photos],
            job.Error));
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        logger.LogError(ex, "Failed to generate presigned URLs for job {JobId}.", jobId);
        return Results.Problem(
            title: "Storage unavailable",
            detail: "Unable to sign photo URLs from object storage.",
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }
});

app.MapPatch("/jobs/{jobId:guid}/archive", async (Guid jobId, JobDbContext db, CancellationToken ct) =>
{
    var job = await db.Jobs.FirstOrDefaultAsync(j => j.Id == jobId, ct);

    if (job is null)
        return Results.NotFound();

    job.Status = JobStatus.Archived;
    job.UpdatedAt = DateTimeOffset.UtcNow;

    if (db.Database.IsRelational())
    {
        var payload = JobStatusTransitions.BuildNotifyPayload(job);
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

    return Results.NoContent();
});

app.MapGet("/photos", async (
    [FromQuery] int? limit,
    [FromQuery] int? offset,
    [FromQuery] string? quality,
    HttpContext httpContext,
    IBucketOperations bucket,
    IPresignedUrlGenerator presignedUrls,
    IOptions<MinioOptions> minioOptions,
    ILogger<Program> logger,
    CancellationToken ct) =>
{
    var opts = minioOptions.Value;
    var effectiveLimit = Math.Clamp(limit is null or <= 0 ? 50 : limit.Value, 1, MaxPageLimit);
    var effectiveOffset = offset is null or < 0 ? 0 : offset.Value;

    string prefix;
    if (string.IsNullOrWhiteSpace(quality) || string.Equals(quality, StorageConstants.LowPrefix, StringComparison.OrdinalIgnoreCase))
    {
        prefix = StorageConstants.LowPrefixWithSlash;
    }
    else if (string.Equals(quality, StorageConstants.FullPrefix, StringComparison.OrdinalIgnoreCase))
    {
        prefix = StorageConstants.FullPrefixWithSlash;
    }
    else
    {
        return Results.BadRequest("Invalid quality parameter. Allowed values are 'low' and 'full'.");
    }

    try
    {
        var listArgs = new ListObjectsArgs()
            .WithBucket(opts.Bucket)
            .WithPrefix(prefix)
            .WithRecursive(true);

        var allItems = new List<(string Key, DateTime? LastModified)>();
        await foreach (var item in bucket.ListObjectsEnumAsync(listArgs, ct))
        {
            if (!item.IsDir)
                allItems.Add((item.Key, item.LastModifiedDateTime));
        }

        allItems.Sort((a, b) =>
        {
            var cmp = (b.LastModified ?? DateTime.MinValue).CompareTo(a.LastModified ?? DateTime.MinValue);
            return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.Key, b.Key);
        });

        var total = allItems.Count;
        var page = allItems.Skip(effectiveOffset).Take(effectiveLimit).Select(i => i.Key).ToList();

        var photos = await Task.WhenAll(page.Select(async key =>
        {
            var url = await presignedUrls.GetPresignedUrlAsync(key, httpContext.Request);
            return new PhotoEntry(key, url);
        }));

        return Results.Ok(new PhotoListResponse([.. photos], total));
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        logger.LogError(ex, "Failed to list or sign photos from object storage.");
        return Results.Problem(
            title: "Storage unavailable",
            detail: "Unable to list photos from object storage.",
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }
});

// Streams all full-resolution photos from S3/RustFS (full/) directly into a ZIP archive
// without buffering the full archive in memory or on disk.
app.MapGet("/photos/export", async (
    HttpContext httpContext,
    IBucketOperations bucket,
    IMinioClient minio,
    IOptions<MinioOptions> minioOptions,
    ILogger<Program> logger,
    CancellationToken ct) =>
{
    var opts = minioOptions.Value;

    List<string> keys;
    try
    {
        var listArgs = new ListObjectsArgs()
            .WithBucket(opts.Bucket)
            .WithPrefix(StorageConstants.FullPrefixWithSlash)
            .WithRecursive(true);

        keys = [];
        await foreach (var item in bucket.ListObjectsEnumAsync(listArgs, ct))
        {
            if (!item.IsDir && !string.IsNullOrWhiteSpace(item.Key))
                keys.Add(item.Key);
        }
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        logger.LogError(ex, "Failed to list full-resolution photos for ZIP export.");
        return Results.Problem(
            title: "Storage unavailable",
            detail: "Unable to list full-resolution photos from object storage.",
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    keys.Sort(StringComparer.Ordinal);

    // ZipArchive in .NET 8 performs synchronous writes for ZIP headers/descriptors.
    var syncIoFeature = httpContext.Features.Get<IHttpBodyControlFeature>();
    if (syncIoFeature is not null)
        syncIoFeature.AllowSynchronousIO = true;

    var fileName = $"photostand-full-{DateTimeOffset.Now:yyyyMMdd-HHmmss}.zip";
    var response = httpContext.Response;
    response.StatusCode = StatusCodes.Status200OK;
    response.ContentType = "application/zip";
    response.Headers.ContentDisposition = $"attachment; filename=\"{fileName}\"";
    response.Headers.CacheControl = "no-store";
    response.Headers["X-Accel-Buffering"] = "no";

    try
    {
        using (var archive = new ZipArchive(response.Body, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var key in keys)
            {
                ct.ThrowIfCancellationRequested();

                var entryName = key.StartsWith(StorageConstants.FullPrefixWithSlash, StringComparison.Ordinal)
                    ? key[StorageConstants.FullPrefixWithSlash.Length..]
                    : key;
                entryName = entryName.TrimStart('/');
                if (string.IsNullOrWhiteSpace(entryName) || entryName.Contains("..", StringComparison.Ordinal))
                    continue;

                // JPEGs are already compressed; NoCompression streams at wire speed with minimal CPU/RAM.
                var entry = archive.CreateEntry(entryName, CompressionLevel.NoCompression);
                await using var entryStream = entry.Open();

                var getArgs = new GetObjectArgs()
                    .WithBucket(opts.Bucket)
                    .WithObject(key)
                    .WithCallbackStream(async (sourceStream, token) =>
                    {
                        await sourceStream.CopyToAsync(entryStream, token);
                    });

                await minio.GetObjectAsync(getArgs, ct);
                await entryStream.FlushAsync(ct);
            }
        }

        await response.Body.FlushAsync(ct);
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
        logger.LogInformation("Full photos ZIP export cancelled by client.");
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Error while streaming full photos ZIP export; aborting response.");
        httpContext.Abort();
    }

    return Results.Empty;
});

// Clear all objects from the S3 / RustFS bucket (full/, low/, etc.)
app.MapDelete("/photos", async (
    IBucketOperations bucket,
    IMinioClient minio,
    IOptions<MinioOptions> minioOptions,
    ILogger<Program> logger,
    CancellationToken ct) =>
{
    var opts = minioOptions.Value;
    try
    {
        var deleted = await ClearBucketObjectsAsync(bucket, minio, opts.Bucket, ct);
        logger.LogInformation("Cleared S3 bucket '{Bucket}': {DeletedObjects} object(s) removed.", opts.Bucket, deleted);
        return Results.Ok(new ClearPhotosResponse(deleted));
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        logger.LogError(ex, "Failed to clear S3 bucket '{Bucket}'.", opts.Bucket);
        return Results.Problem(
            title: "Storage unavailable",
            detail: "Unable to clear objects from object storage.",
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }
});

// Clear pending/active print jobs in PostgreSQL and purge the print.jobs RabbitMQ queue.
app.MapDelete("/jobs/pending", async (
    JobDbContext db,
    IRabbitMqConnectionManager rabbitManager,
    ILogger<Program> logger,
    CancellationToken ct) =>
{
    uint purged;
    try
    {
        purged = await PurgeRabbitMqQueuesAsync(rabbitManager, [MessagingConstants.PrintJobsQueue], ct);
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        logger.LogError(ex, "Failed to purge pending RabbitMQ print.jobs queue.");
        return Results.Problem(
            title: "Message broker unavailable",
            detail: "Unable to purge pending print queue in RabbitMQ.",
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    var pendingJobs = await db.Jobs
        .Include(j => j.Photos)
        .Where(j => j.Status == JobStatus.Queued || j.Status == JobStatus.Requeued || j.Status == JobStatus.Printing)
        .ToListAsync(ct);

    var deletedJobs = await RemoveJobsWithNotifyAsync(db, pendingJobs, ct);
    logger.LogInformation("Cleared pending jobs: {DeletedJobs} DB job(s) removed, {PurgedMessages} RabbitMQ message(s) purged.", deletedJobs, purged);

    return Results.Ok(new ClearPendingJobsResponse(deletedJobs, purged));
});

// Full stand reset: purge RabbitMQ queues, delete all jobs in PostgreSQL, and empty the S3 bucket.
app.MapPost("/admin/reset", async (
    JobDbContext db,
    IRabbitMqConnectionManager rabbitManager,
    IBucketOperations bucket,
    IMinioClient minio,
    IOptions<MinioOptions> minioOptions,
    ILogger<Program> logger,
    CancellationToken ct) =>
{
    uint purged;
    try
    {
        purged = await PurgeRabbitMqQueuesAsync(
            rabbitManager,
            [
                MessagingConstants.PrintJobsQueue,
                MessagingConstants.PrintStatusQueue,
                MessagingConstants.PrintStatusDeadLetterQueue,
            ],
            ct);
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        logger.LogError(ex, "Stand reset failed while purging RabbitMQ queues.");
        return Results.Problem(
            title: "Message broker unavailable",
            detail: "Unable to purge RabbitMQ queues during stand reset.",
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    int deletedObjects;
    var opts = minioOptions.Value;
    try
    {
        deletedObjects = await ClearBucketObjectsAsync(bucket, minio, opts.Bucket, ct);
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        logger.LogError(ex, "Stand reset failed while clearing S3 bucket '{Bucket}'.", opts.Bucket);
        return Results.Problem(
            title: "Storage unavailable",
            detail: "Unable to clear objects from object storage during stand reset.",
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    var allJobs = await db.Jobs.Include(j => j.Photos).ToListAsync(ct);
    var deletedJobs = await RemoveJobsWithNotifyAsync(db, allJobs, ct);

    logger.LogInformation(
        "Stand reset completed: {DeletedObjects} S3 object(s), {DeletedJobs} DB job(s), {PurgedMessages} RabbitMQ message(s) removed.",
        deletedObjects,
        deletedJobs,
        purged);

    return Results.Ok(new ResetStandResponse(deletedObjects, deletedJobs, purged));
});

var sseOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
var sseHeartbeatInterval = TimeSpan.FromSeconds(15);

app.MapGet("/jobs/{jobId:guid}/stream", async (
    Guid jobId,
    JobDbContext db,
    StatusUpdateBroadcaster broadcaster,
    HttpResponse response,
    CancellationToken ct) =>
{
    var jobIdStr = jobId.ToString();
    var (subscriptionId, reader) = broadcaster.Subscribe(jobIdStr);
    try
    {
        var job = await db.Jobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == jobId, ct);
        if (job is null)
            return Results.NotFound();

        response.ContentType = "text/event-stream";
        response.Headers["Cache-Control"] = "no-cache";
        response.Headers["X-Accel-Buffering"] = "no";

        var initial = new StatusUpdate(
            jobIdStr,
            job.Status.ToString().ToLowerInvariant(),
            job.Printed,
            job.Total,
            job.Error);

        await WriteSseEventAsync(response, initial, ct);

        if (JobStatusTransitions.IsTerminalSseStatus(initial.Status))
            return Results.Empty;

        while (!ct.IsCancellationRequested)
        {
            using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            heartbeatCts.CancelAfter(sseHeartbeatInterval);

            bool hasData;
            try
            {
                hasData = await reader.WaitToReadAsync(heartbeatCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                await response.WriteAsync(": keepalive\n\n", ct);
                await response.Body.FlushAsync(ct);
                continue;
            }

            if (!hasData)
                break;

            while (reader.TryRead(out var update))
            {
                await WriteSseEventAsync(response, update, ct);

                if (JobStatusTransitions.IsTerminalSseStatus(update.Status))
                    return Results.Empty;
            }
        }

        return Results.Empty;
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
        return Results.Empty;
    }
    finally
    {
        broadcaster.Unsubscribe(subscriptionId);
    }
});

app.Run();

async Task WriteSseEventAsync(HttpResponse response, StatusUpdate update, CancellationToken ct)
{
    await response.WriteAsync($"data: {JsonSerializer.Serialize(update, sseOptions)}\n\n", ct);
    await response.Body.FlushAsync(ct);
}

async Task<int> ClearBucketObjectsAsync(
    IBucketOperations bucket,
    IMinioClient minio,
    string bucketName,
    CancellationToken ct)
{
    var listArgs = new ListObjectsArgs()
        .WithBucket(bucketName)
        .WithRecursive(true);

    var keys = new List<string>();
    await foreach (var item in bucket.ListObjectsEnumAsync(listArgs, ct))
    {
        if (!item.IsDir && !string.IsNullOrWhiteSpace(item.Key))
            keys.Add(item.Key);
    }

    if (keys.Count == 0)
        return 0;

    using var gate = new SemaphoreSlim(16);
    var tasks = keys.Select(async key =>
    {
        await gate.WaitAsync(ct);
        try
        {
            var removeArgs = new RemoveObjectArgs()
                .WithBucket(bucketName)
                .WithObject(key);
            await minio.RemoveObjectAsync(removeArgs, ct);
        }
        finally
        {
            gate.Release();
        }
    });

    await Task.WhenAll(tasks);
    return keys.Count;
}

async Task<uint> PurgeRabbitMqQueuesAsync(
    IRabbitMqConnectionManager rabbitManager,
    IReadOnlyList<string> queueNames,
    CancellationToken ct)
{
    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
    timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
    var opCt = timeoutCts.Token;

    var connection = await rabbitManager.GetConnectionAsync(opCt);
    await using var channel = await connection.CreateChannelAsync(cancellationToken: opCt);

    uint totalPurged = 0;
    foreach (var queue in queueNames)
    {
        totalPurged += await channel.QueuePurgeAsync(queue, opCt);
    }

    return totalPurged;
}

async Task<int> RemoveJobsWithNotifyAsync(JobDbContext db, List<Job> jobs, CancellationToken ct)
{
    if (jobs.Count == 0)
        return 0;

    var activePayloads = jobs
        .Where(j => JobStatusTransitions.IsWatchdogMonitored(j.Status))
        .Select(j =>
        {
            j.Status = JobStatus.Archived;
            return JobStatusTransitions.BuildNotifyPayload(j);
        })
        .ToList();

    db.Jobs.RemoveRange(jobs);

    if (db.Database.IsRelational())
    {
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await db.SaveChangesAsync(ct);
            foreach (var payload in activePayloads)
            {
                await db.Database.ExecuteSqlAsync($"SELECT pg_notify('job_status', {payload})", ct);
            }
            await tx.CommitAsync(ct);
        });
    }
    else
    {
        await db.SaveChangesAsync(ct);
    }

    return jobs.Count;
}

public partial class Program { }

internal static class JobSvcConfiguration
{
    internal static void InsertLocalJsonBeforeOverrides(IConfigurationBuilder configuration, string fileName = "appsettings.local.json")
    {
        var localSource = new JsonConfigurationSource
        {
            Path = fileName,
            Optional = true,
            ReloadOnChange = false
        };
        localSource.ResolveFileProvider();

        // Place right after the last JsonConfigurationSource (appsettings*.json) so
        // appsettings.local.json overrides appsettings.json even when WebApplicationBuilder
        // registers prefixed DOTNET_/ASPNETCORE_ EnvironmentVariablesConfigurationSources earlier.
        int lastJsonIndex = -1;
        for (int i = 0; i < configuration.Sources.Count; i++)
        {
            if (configuration.Sources[i] is JsonConfigurationSource)
            {
                lastJsonIndex = i;
            }
        }

        int insertIndex;
        if (lastJsonIndex >= 0)
        {
            insertIndex = lastJsonIndex + 1;
        }
        else
        {
            insertIndex = configuration.Sources.Count;
            for (int i = 0; i < configuration.Sources.Count; i++)
            {
                if (configuration.Sources[i] is EnvironmentVariablesConfigurationSource env
                    && string.IsNullOrEmpty(env.Prefix))
                {
                    insertIndex = i;
                    break;
                }
            }
        }

        configuration.Sources.Insert(insertIndex, localSource);
    }
}
