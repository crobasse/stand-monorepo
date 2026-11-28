using System.ComponentModel.DataAnnotations;

namespace IngestSvc.Watermarking;

public sealed class WatermarkOptions
{
    public string? BottomLeftPath { get; set; }
    public string? BottomRightPath { get; set; }

    [Range(0, 5000)]
    public int PaddingX { get; set; } = 20;

    [Range(0, 5000)]
    public int PaddingY { get; set; } = 20;

    /// <summary>Target height of the watermark in pixels. Width scales proportionally. 0 = no resize.</summary>
    [Range(0, 5000)]
    public int HeightPx { get; set; }

    /// <summary>JPEG quality for full-resolution print output (70..100).</summary>
    [Range(70, 100)]
    public int FullJpegQuality { get; set; } = 92;
}
