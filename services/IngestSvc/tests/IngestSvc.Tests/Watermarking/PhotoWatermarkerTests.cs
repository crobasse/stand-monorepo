using IngestSvc.Watermarking;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Metadata.Profiles.Exif;
using SixLabors.ImageSharp.PixelFormats;

namespace IngestSvc.Tests.Watermarking;

public sealed class PhotoWatermarkerTests : IDisposable
{
    private readonly string _tempDir;

    public PhotoWatermarkerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ingest-wm-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, true);
    }

    private static MemoryStream CreateSolidJpeg(int width, int height, Rgb24 color, ushort? exifOrientation = null)
    {
        using var img = new Image<Rgb24>(width, height, color);
        if (exifOrientation.HasValue)
        {
            img.Metadata.ExifProfile ??= new ExifProfile();
            img.Metadata.ExifProfile.SetValue(ExifTag.Orientation, exifOrientation.Value);
        }

        var ms = new MemoryStream();
        img.SaveAsJpeg(ms);
        ms.Seek(0, SeekOrigin.Begin);
        return ms;
    }

    private string CreateWatermarkPng(string name, int width, int height, Rgba32 color)
    {
        string path = Path.Combine(_tempDir, name);
        using var wm = new Image<Rgba32>(width, height, color);
        wm.SaveAsPng(path);
        return path;
    }

    [Fact]
    public void Apply_WithoutWatermarks_AutoOrientsExifAndReturnsNewStream()
    {
        // 400x200 image tagged with EXIF Orientation 6 (90° CW) -> should become 200x400 portrait
        using var input = CreateSolidJpeg(400, 200, new Rgb24(20, 40, 80), exifOrientation: 6);
        using var watermarker = new PhotoWatermarker(
            Options.Create(new WatermarkOptions { FullJpegQuality = 95 }),
            NullLogger<PhotoWatermarker>.Instance);

        using Stream output = watermarker.Apply(input);

        Assert.NotSame(input, output);
        Assert.Equal(0, output.Position);
        using var result = Image.Load<Rgb24>(output);
        Assert.Equal(200, result.Width);
        Assert.Equal(400, result.Height);
    }

    [Fact]
    public void Apply_DrawsBottomLeftAndBottomRightWatermarksAfterAutoOrient()
    {
        string blPath = CreateWatermarkPng("bl.png", 40, 20, new Rgba32(255, 0, 0, 255));
        string brPath = CreateWatermarkPng("br.png", 40, 20, new Rgba32(0, 255, 0, 255));

        // 400x300 rotated 90° CW via EXIF -> oriented 300x400
        using var input = CreateSolidJpeg(400, 300, new Rgb24(0, 0, 0), exifOrientation: 6);
        using var watermarker = new PhotoWatermarker(
            Options.Create(new WatermarkOptions
            {
                BottomLeftPath = blPath,
                BottomRightPath = brPath,
                ScaleRatio = 0,
                PaddingX = 10,
                PaddingY = 10,
                HeightPx = 20,
                FullJpegQuality = 95
            }),
            NullLogger<PhotoWatermarker>.Instance);

        using Stream output = watermarker.Apply(input);
        using var result = Image.Load<Rgb24>(output);

        Assert.Equal(300, result.Width);
        Assert.Equal(400, result.Height);

        // Center of BL watermark: x in [10..50), y in [370..390) -> strongly red
        Rgb24 blPixel = result[30, 380];
        Assert.True(blPixel.R > 200 && blPixel.G < 50, $"Expected red BL watermark, got {blPixel}");

        // Center of BR watermark: x in [250..290), y in [370..390) -> strongly green
        Rgb24 brPixel = result[270, 380];
        Assert.True(brPixel.G > 200 && brPixel.R < 50, $"Expected green BR watermark, got {brPixel}");
    }

    [Fact]
    public void Apply_CachesWatermarksInMemoryAcrossCalls()
    {
        string blPath = CreateWatermarkPng("cached.png", 60, 30, new Rgba32(255, 255, 255, 255));

        using var watermarker = new PhotoWatermarker(
            Options.Create(new WatermarkOptions
            {
                BottomLeftPath = blPath,
                ScaleRatio = 0,
                PaddingX = 5,
                PaddingY = 5,
                HeightPx = 15,
                FullJpegQuality = 92
            }),
            NullLogger<PhotoWatermarker>.Instance);

        using (var firstInput = CreateSolidJpeg(200, 200, new Rgb24(0, 0, 0)))
        using (var firstOutput = watermarker.Apply(firstInput))
        {
            Assert.True(firstOutput.Length > 0);
        }

        // Delete PNG on disk — second call must succeed from in-memory cache without disk I/O
        File.Delete(blPath);

        using var secondInput = CreateSolidJpeg(200, 200, new Rgb24(0, 0, 0));
        using var secondOutput = watermarker.Apply(secondInput);
        using var result = Image.Load<Rgb24>(secondOutput);
        Assert.True(result[15, 188].R > 200);
    }

    [Fact]
    public void Apply_RelativeMode_ScalesLogoLikeWatermarkerSoftware()
    {
        // 100x100 logo, photo 1000x1000 : scale = (1000 * 0.09) / 100 -> logo ~90x90, marge = round(1000 * 0.02) = 20
        string brPath = CreateWatermarkPng("rel.png", 100, 100, new Rgba32(0, 255, 0, 255));
        using var input = CreateSolidJpeg(1000, 1000, new Rgb24(0, 0, 0));
        using var watermarker = new PhotoWatermarker(
            Options.Create(new WatermarkOptions { BottomRightPath = brPath, ScaleRatio = 0.09, MarginRatioX = 0.02, MarginRatioY = 0.02 }),
            NullLogger<PhotoWatermarker>.Instance);

        using Stream output = watermarker.Apply(input);
        using var result = Image.Load<Rgb24>(output);

        // Centre du logo : ~ (1000 - 20 - 45)
        Rgb24 inside = result[935, 935];
        Assert.True(inside.G > 200 && inside.R < 50, $"Logo attendu à (935,935), obtenu {inside}");
        // Dans la marge : pas de logo
        Rgb24 margin = result[990, 990];
        Assert.True(margin.G < 50, $"La marge doit rester vide, obtenu {margin}");
        // Hors du logo (trop à gauche de ~90 px + 20)
        Rgb24 outside = result[880, 935];
        Assert.True(outside.G < 50, $"Le logo ne doit pas dépasser ~90px, obtenu {outside}");
    }
}
