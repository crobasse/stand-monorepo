using System.Text;
using System.Text.Json;

namespace JobSvc.Models;

public static class JobStatusTransitions
{
    private const int MaxPgNotifyErrorBytes = 4096;

    private static readonly JsonSerializerOptions NotifyJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    /// <summary>
    /// Returns true if an incoming print.status update is allowed to transition from <paramref name="current"/>
    /// to <paramref name="next"/>. Prevents out-of-order messages from regressing terminal states.
    /// </summary>
    public static bool CanApplyPrintStatus(JobStatus current, JobStatus next) => current switch
    {
        JobStatus.Done => false,
        JobStatus.Archived => false,
        JobStatus.Error => next == JobStatus.Error,
        JobStatus.Queued or JobStatus.Requeued => next is JobStatus.Printing or JobStatus.Done or JobStatus.Error,
        JobStatus.Printing => next is JobStatus.Printing or JobStatus.Done or JobStatus.Error,
        _ => false
    };

    /// <summary>
    /// Returns true if the job is in a non-terminal active state that can become stale and should be monitored by the watchdog.
    /// </summary>
    public static bool IsWatchdogMonitored(JobStatus status) =>
        status is JobStatus.Queued or JobStatus.Printing or JobStatus.Requeued;

    /// <summary>
    /// Returns true if the status string represents a terminal SSE state.
    /// </summary>
    public static bool IsTerminalSseStatus(string? status) =>
        string.Equals(status, "done", StringComparison.OrdinalIgnoreCase)
        || string.Equals(status, "error", StringComparison.OrdinalIgnoreCase)
        || string.Equals(status, "archived", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Builds a normalized, size-bounded JSON payload safe for PostgreSQL pg_notify (8000-byte limit).
    /// </summary>
    public static string BuildNotifyPayload(Job job)
    {
        string? safeError = TruncateUtf8(job.Error, MaxPgNotifyErrorBytes);
        var update = new StatusUpdate(
            job.Id.ToString(),
            job.Status.ToString().ToLowerInvariant(),
            job.Printed,
            job.Total,
            safeError);

        return JsonSerializer.Serialize(update, NotifyJsonOptions);
    }

    private static string? TruncateUtf8(string? value, int maxBytes)
    {
        if (string.IsNullOrEmpty(value))
            return value;

        if (Encoding.UTF8.GetByteCount(value) <= maxBytes)
            return value;

        int end = value.Length;
        while (end > 0 && Encoding.UTF8.GetByteCount(value.AsSpan(0, end)) > maxBytes - 3)
        {
            end = Math.Max(0, end - 32);
        }

        return string.Concat(value.AsSpan(0, end), "...");
    }
}
