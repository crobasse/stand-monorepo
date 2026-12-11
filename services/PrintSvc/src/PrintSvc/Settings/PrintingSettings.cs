using System.ComponentModel.DataAnnotations;

namespace PrintSvc.Settings;

public class PrintingSettings
{
    public string PrinterName { get; set; } = string.Empty;

    [Range(1.0, 48.0)]
    public float PaperWidthInches { get; set; } = 6f;

    [Range(1.0, 48.0)]
    public float PaperHeightInches { get; set; } = 4f;

    [Range(10, 1800)]
    public int JobTimeoutSeconds { get; set; } = 180;

    [Range(100, 10000)]
    public int SpoolerPollIntervalMs { get; set; } = 500;

    /// <summary>
    /// Minimum physical print time per copy (seconds) waited before reporting a photo as done.
    /// Useful for USB photo printers (e.g. Fujifilm DX100) that buffer the full raster in RAM
    /// and leave the Windows print spooler ~10-15s before the paper actually exits the printer.
    /// Set to 0 to rely solely on Windows spooler / Win32_Printer status.
    /// </summary>
    [Range(0, 600)]
    public int MinPrintSecondsPerCopy { get; set; } = 0;
}
