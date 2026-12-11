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

public enum PrinterStateKind
{
    Idle,
    Busy,
    Faulted
}

public readonly record struct PrinterStateEvaluation(PrinterStateKind Kind, string? Reason = null);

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

    internal static PrinterStateEvaluation EvaluatePrinter(
        ushort printerStatus,
        ushort extendedPrinterStatus,
        ushort detectedErrorState,
        bool workOffline)
    {
        if (workOffline)
            return new(PrinterStateKind.Faulted, "Printer is offline.");

        switch (detectedErrorState)
        {
            case 4:
                return new(PrinterStateKind.Faulted, "Printer is out of paper.");
            case 6:
                return new(PrinterStateKind.Faulted, "Printer is out of ink/toner.");
            case 7:
                return new(PrinterStateKind.Faulted, "Printer cover or door is open.");
            case 8:
                return new(PrinterStateKind.Faulted, "Printer has a paper jam.");
            case 9:
                return new(PrinterStateKind.Faulted, "Printer is offline.");
            case 10:
                return new(PrinterStateKind.Faulted, "Printer requires service.");
            case 11:
                return new(PrinterStateKind.Faulted, "Printer output tray is full.");
        }

        if (printerStatus == 7 || extendedPrinterStatus == 7)
            return new(PrinterStateKind.Faulted, "Printer is offline.");

        if (extendedPrinterStatus == 9)
            return new(PrinterStateKind.Faulted, "Printer reported a hardware error.");

        // 4=Printing, 5=Warmup; Extended: 10=Busy, 13=Processing, 14=Initialization, 17=I/O Active
        if (printerStatus is 4 or 5
            || extendedPrinterStatus is 4 or 5 or 10 or 13 or 14 or 17)
        {
            return new(PrinterStateKind.Busy);
        }

        return new(PrinterStateKind.Idle);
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

    public async Task WaitForCompletionAsync(
        string documentName,
        int copies = 1,
        TimeSpan elapsedSinceDispatch = default,
        CancellationToken ct = default)
    {
        string escapedName = SpoolerStatusEvaluator.EscapeWqlString(documentName);
        int effectiveCopies = Math.Max(1, copies);
        TimeSpan minDuration = TimeSpan.FromSeconds(Math.Max(0, _printing.MinPrintSecondsPerCopy) * effectiveCopies);
        TimeSpan timeout = TimeSpan.FromSeconds(Math.Max(Math.Max(10, _printing.JobTimeoutSeconds), (int)minDuration.TotalSeconds + 60));
        int pollMs = Math.Clamp(_printing.SpoolerPollIntervalMs, 100, 10_000);
        string? targetPrinter = PrintTools.ResolveEffectivePrinterName(_printing.PrinterName);

        _logger.LogDebug(
            "Waiting for print job '{DocumentName}' on '{Printer}' (copies={Copies}, minDuration={MinDurationSeconds}s, timeout={TimeoutSeconds}s).",
            documentName,
            targetPrinter ?? "(default)",
            effectiveCopies,
            minDuration.TotalSeconds,
            timeout.TotalSeconds);

        var stopwatch = Stopwatch.StartNew();
        bool wasDeleting = false;
        bool spoolerDrained = false;

        while (!ct.IsCancellationRequested)
        {
            if (!spoolerDrained)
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

                    spoolerDrained = true;
                    _logger.LogDebug("Print job '{DocumentName}' left Windows spooler after {ElapsedMs}ms.",
                        documentName, (elapsedSinceDispatch + stopwatch.Elapsed).TotalMilliseconds);
                }
                else
                {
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
                }
            }

            if (spoolerDrained)
            {
                PrinterStateEvaluation printerState = QueryPrinterState(targetPrinter);
                if (printerState.Kind == PrinterStateKind.Faulted)
                {
                    throw new InvalidOperationException(printerState.Reason ?? "Printer reported an error.");
                }

                TimeSpan totalElapsed = elapsedSinceDispatch + stopwatch.Elapsed;
                if (printerState.Kind == PrinterStateKind.Idle && totalElapsed >= minDuration)
                {
                    _logger.LogDebug("Print job '{DocumentName}' completed after {ElapsedMs}ms.",
                        documentName, totalElapsed.TotalMilliseconds);
                    return;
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

    private PrinterStateEvaluation QueryPrinterState(string? targetPrinter)
    {
        try
        {
            string query = !string.IsNullOrWhiteSpace(targetPrinter)
                ? $"SELECT PrinterStatus, ExtendedPrinterStatus, DetectedErrorState, WorkOffline FROM Win32_Printer WHERE Name = '{SpoolerStatusEvaluator.EscapeWqlString(targetPrinter)}'"
                : "SELECT PrinterStatus, ExtendedPrinterStatus, DetectedErrorState, WorkOffline FROM Win32_Printer WHERE Default = TRUE";

            using var searcher = new ManagementObjectSearcher(query);
            using ManagementObjectCollection printers = searcher.Get();

            foreach (ManagementBaseObject printer in printers)
            {
                ushort printerStatus = printer["PrinterStatus"] is null ? (ushort)0 : Convert.ToUInt16(printer["PrinterStatus"]);
                ushort extendedStatus = printer["ExtendedPrinterStatus"] is null ? (ushort)0 : Convert.ToUInt16(printer["ExtendedPrinterStatus"]);
                ushort errorState = printer["DetectedErrorState"] is null ? (ushort)0 : Convert.ToUInt16(printer["DetectedErrorState"]);
                bool workOffline = printer["WorkOffline"] is bool b && b;

                return SpoolerStatusEvaluator.EvaluatePrinter(printerStatus, extendedStatus, errorState, workOffline);
            }
        }
        catch (ManagementException ex)
        {
            _logger.LogWarning(ex, "Unable to query Win32_Printer status for '{Printer}'; relying on spooler and min duration.",
                targetPrinter ?? "(default)");
        }

        return new(PrinterStateKind.Idle);
    }
}
