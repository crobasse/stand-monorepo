namespace JobSvc.Models;

public record ClearPhotosResponse(int DeletedObjects);

public record ClearPendingJobsResponse(int DeletedJobs, uint PurgedMessages);

public record ResetStandResponse(int DeletedObjects, int DeletedJobs, uint PurgedMessages);
