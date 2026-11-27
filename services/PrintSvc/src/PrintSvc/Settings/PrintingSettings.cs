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
}
