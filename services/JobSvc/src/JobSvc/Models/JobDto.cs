using System.ComponentModel.DataAnnotations;

namespace JobSvc.Models;

public record PhotoRequest(
    [Required] string PhotoStorageKey,
    [Required, Range(1, 100)] int Copies
);

public record CreateJobRequest(
    [Required] List<PhotoRequest> Photos,
    [Required, Range(1, int.MaxValue)] int TicketNumber
);

public record JobResponse(
    Guid JobId,
    string Status,
    DateTimeOffset CreatedAt
);

public record JobListItemDto(
    Guid Id,
    string Status,
    int Total,
    int Printed,
    int RetryCount,
    int TicketNumber,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? Error = null
);

public record JobListResponse(
    List<JobListItemDto> Jobs,
    int Total
);

public record JobPhotoDto(
    string PhotoStorageKey,
    int Copies,
    string Url,
    string? ThumbnailUrl = null
);

public record JobDetailDto(
    Guid Id,
    string Status,
    int Total,
    int Printed,
    int RetryCount,
    int TicketNumber,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    List<JobPhotoDto> Photos,
    string? Error = null
);
