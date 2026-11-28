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
        int padX = _options.PaddingX;
        int padY = _options.PaddingY;

        using var leftClone = _cachedLeft?.Clone();
        using var rightClone = _cachedRight?.Clone();

        image.Mutate(ctx =>
        {
            ctx.AutoOrient();
            var oriented = ctx.GetCurrentSize();

            LogImageProcessing(_logger, oriented.Width, oriented.Height, padX, padY, _options.HeightPx);

            if (leftClone is not null)
            {
                var point = new Point(padX, Math.Max(0, oriented.Height - leftClone.Height - padY));
                LogWatermarkPlaced(_logger, "BL", leftClone.Width, leftClone.Height, point.X, point.Y);
                ctx.DrawImage(leftClone, point, 1f);
            }

            if (rightClone is not null)
            {
                var point = new Point(
                    Math.Max(0, oriented.Width - rightClone.Width - padX),
                    Math.Max(0, oriented.Height - rightClone.Height - padY));
                LogWatermarkPlaced(_logger, "BR", rightClone.Width, rightClone.Height, point.X, point.Y);
                ctx.DrawImage(rightClone, point, 1f);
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

    private Image<Rgba32> LoadAndResize(string path)
    {
        var wm = Image.Load<Rgba32>(path);

        if (_options.HeightPx <= 0 || wm.Height == _options.HeightPx)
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
