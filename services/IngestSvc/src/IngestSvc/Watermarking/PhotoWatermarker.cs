using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace IngestSvc.Watermarking;

public sealed partial class PhotoWatermarker : IPhotoWatermarker, IDisposable
{
    private readonly WatermarkOptions _options;
    private readonly ILogger<PhotoWatermarker> _logger;
    private readonly object _cacheLock = new();
    private Image<Rgba32>? _cachedLeft;
    private Image<Rgba32>? _cachedRight;
    private bool _cacheInitialized;
    private bool _disposed;

    public PhotoWatermarker(IOptions<WatermarkOptions> options, ILogger<PhotoWatermarker> logger)
    {
        _options = options.Value;
        _logger = logger;
    }

    public Stream Apply(Stream input)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        EnsureCacheLoaded();

        using var image = Image.Load(input);

        image.Mutate(ctx =>
        {
            ctx.AutoOrient();
            var oriented = ctx.GetCurrentSize();

            double imgRef = Math.Sqrt((double)oriented.Width * oriented.Height);
            bool relative = _options.ScaleRatio > 0;
            int padX = relative ? (int)Math.Round(imgRef * _options.MarginRatioX) : _options.PaddingX;
            int padY = relative ? (int)Math.Round(imgRef * _options.MarginRatioY) : _options.PaddingY;

            LogImageProcessing(_logger, oriented.Width, oriented.Height, padX, padY, _options.HeightPx);

            using var left = PrepareLogo(_cachedLeft, imgRef);
            using var right = PrepareLogo(_cachedRight, imgRef);

            if (left is not null)
            {
                var point = new Point(padX, Math.Max(0, oriented.Height - left.Height - padY));
                LogWatermarkPlaced(_logger, "BL", left.Width, left.Height, point.X, point.Y);
                ctx.DrawImage(left, point, 1f);
            }

            if (right is not null)
            {
                var point = new Point(
                    Math.Max(0, oriented.Width - right.Width - padX),
                    Math.Max(0, oriented.Height - right.Height - padY));
                LogWatermarkPlaced(_logger, "BR", right.Width, right.Height, point.X, point.Y);
                ctx.DrawImage(right, point, 1f);
            }
        });

        var output = new MemoryStream();
        int quality = Math.Clamp(_options.FullJpegQuality, 70, 100);
        image.SaveAsJpeg(output, new JpegEncoder { Quality = quality });
        output.Seek(0, SeekOrigin.Begin);
        return output;
    }

    private void EnsureCacheLoaded()
    {
        if (_cacheInitialized)
            return;

        lock (_cacheLock)
        {
            if (_cacheInitialized)
                return;

            if (!string.IsNullOrWhiteSpace(_options.BottomLeftPath))
            {
                _cachedLeft = LoadAndResize(_options.BottomLeftPath);
            }

            if (!string.IsNullOrWhiteSpace(_options.BottomRightPath))
            {
                _cachedRight = LoadAndResize(_options.BottomRightPath);
            }

            _cacheInitialized = true;
        }
    }

    /// <summary>
    /// Mode relatif (par défaut) : même formule que Association-Ephemere/watermarker
    /// (scale = sqrt(L*H photo) * ScaleRatio / sqrt(L*H logo), ceil, BICUBIC).
    /// Mode hérité (ScaleRatio = 0) : logo déjà redimensionné à HeightPx au chargement.
    /// </summary>
    private Image<Rgba32>? PrepareLogo(Image<Rgba32>? source, double imgRef)
    {
        if (source is null)
            return null;

        var clone = source.Clone();
        if (_options.ScaleRatio <= 0)
            return clone;

        double wmRef = Math.Sqrt((double)source.Width * source.Height);
        double scale = imgRef * _options.ScaleRatio / wmRef;
        int w = Math.Max(1, (int)Math.Ceiling(source.Width * scale));
        int h = Math.Max(1, (int)Math.Ceiling(source.Height * scale));
        clone.Mutate(c => c.Resize(w, h, KnownResamplers.Bicubic));
        return clone;
    }

    private Image<Rgba32> LoadAndResize(string path)
    {
        var wm = Image.Load<Rgba32>(path);

        if (_options.ScaleRatio > 0 || _options.HeightPx <= 0 || wm.Height == _options.HeightPx)
            return wm;

        double ratio = (double)_options.HeightPx / wm.Height;
        int newWidth = Math.Max(1, (int)Math.Round(wm.Width * ratio));
        wm.Mutate(ctx => ctx.Resize(newWidth, _options.HeightPx));
        return wm;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        lock (_cacheLock)
        {
            _cachedLeft?.Dispose();
            _cachedRight?.Dispose();
            _cachedLeft = null;
            _cachedRight = null;
            _disposed = true;
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Watermark processing oriented image {Width}x{Height}, padX={PadX}, padY={PadY}, heightPx={HeightPx}")]
    private static partial void LogImageProcessing(ILogger logger, int width, int height, int padX, int padY, int heightPx);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Watermark {Corner}: {WmWidth}x{WmHeight} at ({X},{Y})")]
    private static partial void LogWatermarkPlaced(ILogger logger, string corner, int wmWidth, int wmHeight, int x, int y);
}
