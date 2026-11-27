using System.Diagnostics;
using System.Management;
using System.Runtime.Versioning;
using Microsoft.Extensions.Options;
using PrintSvc.Settings;

namespace PrintSvc.Printer;

public enum SpoolerJobKind
{
    Running,
    Deleting,
    Faulted
}

public readonly record struct SpoolerJobEvaluation(SpoolerJobKind Kind, string? Reason = null);

public static class SpoolerStatusEvaluator
{
    // Win32 Win32_PrintJob StatusMask bit flags
    internal const uint StatusError = 0x00000002;
    internal const uint StatusDeleting = 0x00000004;
    internal const uint StatusOffline = 0x00000020;
    internal const uint StatusPaperOut = 0x00000040;
    internal const uint StatusDeleted = 0x00000100;
    internal const uint StatusBlocked = 0x00000200;
    internal const uint StatusUserIntervention = 0x00000400;

    internal static string EscapeWqlString(string value) =>
        value.Replace("\\", "\\\\").Replace("'", "\\'");

    internal static SpoolerJobEvaluation Evaluate(string? jobStatus, uint statusMask)
    {
        if ((statusMask & StatusPaperOut) != 0)
            return new(SpoolerJobKind.Faulted, "Printer is out of paper.");

        if ((statusMask & StatusOffline) != 0)
            return new(SpoolerJobKind.Faulted, "Printer is offline.");

        if ((statusMask & StatusUserIntervention) != 0)
            return new(SpoolerJobKind.Faulted, "Printer requires user intervention (paper jam, media, or cover open).");

        if ((statusMask & StatusBlocked) != 0)
            return new(SpoolerJobKind.Faulted, "Printer driver blocked the print job.");

        if ((statusMask & StatusError) != 0)
            return new(SpoolerJobKind.Faulted, $"Printer reported an error ({jobStatus ?? "Error"}).");

        if ((statusMask & StatusDeleted) != 0)
            return new(SpoolerJobKind.Faulted, "Print job was deleted in the Windows spooler.");

        if ((statusMask & StatusDeleting) != 0)
            return new(SpoolerJobKind.Deleting);

        if (!string.IsNullOrWhiteSpace(jobStatus))
        {
            if (jobStatus.Contains("Paper Out", StringComparison.OrdinalIgnoreCase))
                return new(SpoolerJobKind.Faulted, "Printer is out of paper.");

            if (jobStatus.Contains("Offline", StringComparison.OrdinalIgnoreCase))
                return new(SpoolerJobKind.Faulted, "Printer is offline.");

            if (jobStatus.Contains("User Intervention", StringComparison.OrdinalIgnoreCase))
                return new(SpoolerJobKind.Faulted, "Printer requires user intervention.");

            if (jobStatus.Contains("Blocked", StringComparison.OrdinalIgnoreCase))
                return new(SpoolerJobKind.Faulted, "Printer driver blocked the print job.");

            if (jobStatus.Contains("Error", StringComparison.OrdinalIgnoreCase))
                return new(SpoolerJobKind.Faulted, $"Printer reported an error ({jobStatus}).");

            if (jobStatus.Contains("Deleted", StringComparison.OrdinalIgnoreCase))
                return new(SpoolerJobKind.Faulted, "Print job was deleted in the Windows spooler.");

            if (jobStatus.Contains("Deleting", StringComparison.OrdinalIgnoreCase))
                return new(SpoolerJobKind.Deleting);
        }

        return new(SpoolerJobKind.Running);
    }
}

[SupportedOSPlatform("windows")]
public class PrintQueueTracker : IPrintQueueTracker
{
    private readonly PrintingSettings _printing;
    private readonly ILogger<PrintQueueTracker> _logger;

    public PrintQueueTracker(IOptions<PrintingSettings> printingOptions, ILogger<PrintQueueTracker> logger)
    {
        _printing = printingOptions.Value;
        _logger = logger;
    }

    public async Task WaitForCompletionAsync(string documentName, CancellationToken ct = default)
    {
        string escapedName = SpoolerStatusEvaluator.EscapeWqlString(documentName);
        TimeSpan timeout = TimeSpan.FromSeconds(Math.Max(10, _printing.JobTimeoutSeconds));
        int pollMs = Math.Clamp(_printing.SpoolerPollIntervalMs, 100, 10_000);

        _logger.LogDebug(
            "Waiting for print job '{DocumentName}' to complete (timeout={TimeoutSeconds}s).",
            documentName,
            timeout.TotalSeconds);

        var stopwatch = Stopwatch.StartNew();
        bool wasDeleting = false;

        while (!ct.IsCancellationRequested)
        {
            using var searcher = new ManagementObjectSearcher(
                $"SELECT JobStatus, StatusMask FROM Win32_PrintJob WHERE Document = '{escapedName}'");
            using ManagementObjectCollection jobs = searcher.Get();

            if (jobs.Count == 0)
            {
                if (wasDeleting)
                {
                    throw new InvalidOperationException(
                        $"Print job '{documentName}' was cancelled in the Windows spooler.");
                }

                _logger.LogDebug("Print job '{DocumentName}' left the queue after {ElapsedMs}ms.",
                    documentName, stopwatch.ElapsedMilliseconds);
                return;
            }

            foreach (ManagementBaseObject jobObj in jobs)
            {
                string? jobStatus = jobObj["JobStatus"] as string;
                uint statusMask = jobObj["StatusMask"] is null ? 0u : Convert.ToUInt32(jobObj["StatusMask"]);

                SpoolerJobEvaluation eval = SpoolerStatusEvaluator.Evaluate(jobStatus, statusMask);
                if (eval.Kind == SpoolerJobKind.Faulted)
                {
                    throw new InvalidOperationException(eval.Reason ?? "Print job failed in Windows spooler.");
                }

                if (eval.Kind == SpoolerJobKind.Deleting)
                {
                    wasDeleting = true;
                }
            }

            if (stopwatch.Elapsed >= timeout)
            {
                throw new TimeoutException(
                    $"Print job '{documentName}' timed out in Windows spooler after {timeout.TotalSeconds:0}s.");
            }

            await Task.Delay(pollMs, ct);
        }

        ct.ThrowIfCancellationRequested();
    }
}
