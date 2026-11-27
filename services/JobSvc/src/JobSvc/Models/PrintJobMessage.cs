namespace JobSvc.Models;

public record PrintJobPhoto(string PhotoStorageKey, int Copies);

public record PrintJobMessage(Guid JobId, List<PrintJobPhoto> Photos, int StartFromIndex);
