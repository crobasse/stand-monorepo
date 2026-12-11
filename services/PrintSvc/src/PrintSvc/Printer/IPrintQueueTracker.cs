namespace PrintSvc.Printer;

public interface IPrintQueueTracker
{
    Task WaitForCompletionAsync(
        string documentName,
        int copies = 1,
        TimeSpan elapsedSinceDispatch = default,
        CancellationToken ct = default);
}
