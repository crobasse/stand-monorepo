using System.Runtime.Versioning;

namespace PrintSvc.Printer;

public interface IPrintDispatcher
{
    string Print(
        FileInfo photoFile,
        string? printerName,
        int copies,
        float paperWidthInches,
        float paperHeightInches);
}

[SupportedOSPlatform("windows")]
public sealed class WindowsPrintDispatcher : IPrintDispatcher
{
    public string Print(
        FileInfo photoFile,
        string? printerName,
        int copies,
        float paperWidthInches,
        float paperHeightInches) =>
        photoFile.Print(printerName, copies, paperWidthInches, paperHeightInches);
}

public sealed class UnsupportedOsPrintDispatcher : IPrintDispatcher
{
    public string Print(
        FileInfo photoFile,
        string? printerName,
        int copies,
        float paperWidthInches,
        float paperHeightInches) =>
        throw new PlatformNotSupportedException("PrintSvc printing requires Windows (or the print-vm Docker profile on Linux).");
}

public sealed class UnsupportedOsPrintQueueTracker : IPrintQueueTracker
{
    public Task WaitForCompletionAsync(
        string documentName,
        int copies = 1,
        TimeSpan elapsedSinceDispatch = default,
        CancellationToken ct = default) =>
        throw new PlatformNotSupportedException("Windows print spooler tracking requires Windows (or the print-vm Docker profile on Linux).");
}
