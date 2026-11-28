using System.ComponentModel.DataAnnotations;

namespace IngestSvc.Watermarking;

public sealed class WatermarkOptions
{
    public string? BottomLeftPath { get; set; }
    public string? BottomRightPath { get; set; }

    /// <summary>
    /// Taille relative du logo (identique au logiciel Association-Ephemere/watermarker) :
    /// sqrt(L_logo * H_logo) = sqrt(L_photo * H_photo) * ScaleRatio. 0 = mode pixels hérité (HeightPx/PaddingX/PaddingY).
    /// </summary>
    [Range(0.0, 1.0)]
    public double ScaleRatio { get; set; } = 0.09;

    /// <summary>Marge horizontale relative : round(sqrt(L_photo * H_photo) * MarginRatioX).</summary>
    [Range(0.0, 0.5)]
    public double MarginRatioX { get; set; } = 0.02;

    /// <summary>Marge verticale relative : round(sqrt(L_photo * H_photo) * MarginRatioY).</summary>
    [Range(0.0, 0.5)]
    public double MarginRatioY { get; set; } = 0.02;

    /// <summary>Marge horizontale en pixels (mode hérité, ScaleRatio = 0).</summary>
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
