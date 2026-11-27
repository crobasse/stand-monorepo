using JobSvc.Models;

namespace JobSvc.Validation;

public static class JobRequestValidator
{
    public const int MaxPhotosPerJob = 200;
    public const int MaxCopiesPerPhoto = 100;
    public const string RequiredPhotoPrefix = "full/";

    public static string? ValidateCreateJob(CreateJobRequest? request)
    {
        if (request is null)
            return "Request body is required.";

        if (request.Photos is null || request.Photos.Count == 0)
            return "At least one photo is required.";

        if (request.Photos.Count > MaxPhotosPerJob)
            return $"A job cannot exceed {MaxPhotosPerJob} photos.";

        if (request.TicketNumber < 1)
            return "TicketNumber must be greater than zero.";

        for (int i = 0; i < request.Photos.Count; i++)
        {
            var photo = request.Photos[i];
            if (photo is null)
                return $"Photo at index {i} is required.";

            string? keyError = ValidatePhotoKey(photo.PhotoStorageKey);
            if (keyError is not null)
                return $"Photo at index {i}: {keyError}";

            if (photo.Copies < 1 || photo.Copies > MaxCopiesPerPhoto)
                return $"Photo at index {i}: Copies must be between 1 and {MaxCopiesPerPhoto}.";
        }

        return null;
    }

    public static string? ValidatePhotoKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
            return "PhotoStorageKey is required.";

        if (!key.StartsWith(RequiredPhotoPrefix, StringComparison.Ordinal))
            return $"PhotoStorageKey must start with '{RequiredPhotoPrefix}'.";

        if (key.Contains("..", StringComparison.Ordinal)
            || key.Contains('\\')
            || key.Contains(':')
            || key.Any(char.IsControl))
        {
            return "PhotoStorageKey contains forbidden characters or path traversal.";
        }

        string ext = Path.GetExtension(key).ToLowerInvariant();
        if (ext is not (".jpg" or ".jpeg"))
            return "PhotoStorageKey must reference a .jpg or .jpeg file.";

        return null;
    }

    public static string? ToThumbnailKey(string fullPhotoKey)
    {
        if (fullPhotoKey.StartsWith(RequiredPhotoPrefix, StringComparison.Ordinal))
            return "low/" + fullPhotoKey[RequiredPhotoPrefix.Length..];

        return null;
    }
}
