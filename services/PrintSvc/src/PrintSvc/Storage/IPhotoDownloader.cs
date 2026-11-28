using Stand.Contracts;

namespace PrintSvc.Storage;

public record DownloadResult(bool Success, string? Error = null, string? FilePath = null);

public interface IPhotoDownloader
{
    Task<DownloadResult> DownloadAsync(PrintJobMessage job, PrintJobPhoto photo, int maxtries = 3, int delay = 1000, CancellationToken ct = default);
    Task PingAsync(CancellationToken ct = default);
    void CleanupOrphanedTempFiles();
}
