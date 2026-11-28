using System.ComponentModel.DataAnnotations;

namespace IngestSvc.Resizing;

public sealed class ResizeOptions
{
    [Range(16, 10000)]
    public int MaxWidth { get; set; } = 800;

    [Range(16, 10000)]
    public int MaxHeight { get; set; } = 800;

    [Range(50, 100)]
    public int JpegQuality { get; set; } = 82;
}
