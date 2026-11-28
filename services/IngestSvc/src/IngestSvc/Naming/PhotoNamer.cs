using System.Text.RegularExpressions;
using IngestSvc.Watching;
using Microsoft.Extensions.Options;

namespace IngestSvc.Naming;

public sealed partial class PhotoNamer : IPhotoNamer
{
    private readonly string _standId;

    public PhotoNamer(IOptions<WatcherOptions> options)
    {
        _standId = SanitizeStandId(options.Value.StandId);
    }

    public string Generate() => $"{_standId}-{Guid.NewGuid()}.jpg";

    internal static string SanitizeStandId(string? rawStandId)
    {
        if (string.IsNullOrWhiteSpace(rawStandId))
            return "stand";

        string cleaned = DisallowedStandIdChars().Replace(rawStandId.Trim(), "-").Trim('-');
        return string.IsNullOrEmpty(cleaned) ? "stand" : cleaned;
    }

    [GeneratedRegex("[^a-zA-Z0-9_-]+")]
    private static partial Regex DisallowedStandIdChars();
}
