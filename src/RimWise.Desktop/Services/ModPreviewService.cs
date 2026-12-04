using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using RimWise.Core;
using RimWise.Integration.Scanning;

namespace RimWise.Desktop.Services;

public sealed record ModPreview(BitmapSource FirstFrame, IReadOnlyList<BitmapSource> Frames, IReadOnlyList<TimeSpan> Delays)
{
    internal static ModPreview Still(BitmapSource image) => new(image, [], []);
}

internal sealed class ModPreviewService
{
    private const int MaximumDimension = 8192;
    private const long MaximumPixels = 16_000_000;
    private const int MaximumAnimatedFrames = 240;
    private const long MaximumAnimationWorkPixels = 80_000_000;
    private const long MaximumAnimationOutputPixels = 8_000_000;

    public Task<ModPreview?> LoadAsync(ModInstallation mod, CancellationToken cancellation, int maximumWidth = 720,
        int maximumHeight = 400, bool animate = true) => Task.Run(() =>
    {
        var bytes = ModPresentationFiles.ReadPreview(mod, cancellation);
        if (bytes is null) return null;
        using var input = new MemoryStream(bytes, writable: false);
        var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.DelayCreation, BitmapCacheOption.OnDemand);
        if (decoder.Frames.Count == 0) throw new InvalidDataException("预览图没有有效图像帧。");
        if (decoder is GifBitmapDecoder gif)
            return DecodeGif(gif, maximumWidth, maximumHeight, animate, cancellation);

        var frame = decoder.Frames[0];
        CheckSize(frame.PixelWidth, frame.PixelHeight);
        cancellation.ThrowIfCancellationRequested();
        var fit = Fit(frame.PixelWidth, frame.PixelHeight, maximumWidth, maximumHeight);
        input.Position = 0;
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.DecodePixelWidth = fit.Width;
        image.DecodePixelHeight = fit.Height;
        image.StreamSource = input;
        image.EndInit();
        image.Freeze();
        cancellation.ThrowIfCancellationRequested();
        return ModPreview.Still(image);
    }, cancellation);

    private static ModPreview DecodeGif(GifBitmapDecoder gif, int maximumWidth, int maximumHeight, bool animate,
        CancellationToken cancellation)
    {
        var first = gif.Frames[0];
        var screen = gif.Metadata as BitmapMetadata;
        var width = ReadNumber(screen, "/logscrdesc/Width", first.PixelWidth);
        var height = ReadNumber(screen, "/logscrdesc/Height", first.PixelHeight);
        CheckSize(width, height);
        var fit = Fit(width, height, maximumWidth, maximumHeight);
        var count = gif.Frames.Count;
        animate &= count is > 1 and <= MaximumAnimatedFrames
            && (long)width * height * count <= MaximumAnimationWorkPixels
            && (long)fit.Width * fit.Height * count <= MaximumAnimationOutputPixels;
        var canvas = new int[width * height];
        var background = ReadBackground(gif, screen);
        if (background != 0 && !HasTransparency(first.Metadata as BitmapMetadata)) Array.Fill(canvas, background);
        var frames = new List<BitmapSource>(animate ? count : 1);
        var delays = new List<TimeSpan>(animate ? count : 0);
        for (var index = 0; index < (animate ? count : 1); index++)
        {
            cancellation.ThrowIfCancellationRequested();
            var frame = gif.Frames[index];
            var metadata = frame.Metadata as BitmapMetadata;
            var left = ReadNumber(metadata, "/imgdesc/Left", 0);
            var top = ReadNumber(metadata, "/imgdesc/Top", 0);
            var frameWidth = frame.PixelWidth;
            var frameHeight = frame.PixelHeight;
            if (left < 0 || top < 0 || frameWidth <= 0 || frameHeight <= 0 || frameWidth > width - left || frameHeight > height - top)
                throw new InvalidDataException("GIF 图像帧超出了画布。");

            var disposal = animate ? ReadNumber(metadata, "/grctlext/Disposal", 0) : 0;
            var pixels = new int[frameWidth * frameHeight];
            var converted = new FormatConvertedBitmap(frame, PixelFormats.Pbgra32, null, 0);
            converted.CopyPixels(pixels, frameWidth * 4, 0);
            // WIC returns each GIF patch independently. Preserve the previous canvas for transparent
            // pixels; for restore-previous frames keep only the rectangle that will change.
            var previous = disposal == 3 && index + 1 < count ? new int[pixels.Length] : null;
            for (var y = 0; y < frameHeight; y++)
            {
                var target = (top + y) * width + left;
                var source = y * frameWidth;
                if (previous is not null) Array.Copy(canvas, target, previous, source, frameWidth);
                for (var x = 0; x < frameWidth; x++)
                {
                    var pixel = pixels[source + x];
                    if ((uint)pixel >> 24 != 0) canvas[target + x] = pixel;
                }
            }
            frames.Add(Snapshot(canvas, width, height, fit.Width, fit.Height));
            if (!animate) break;
            var delay = ReadNumber(metadata, "/grctlext/Delay", 0);
            delays.Add(TimeSpan.FromMilliseconds(delay <= 0 ? 100 : Math.Max(delay * 10, 20)));
            if (index + 1 == count) break;
            if (disposal is 2 or 3)
            {
                var clearColor = HasTransparency(metadata) ? 0 : background;
                for (var y = 0; y < frameHeight; y++)
                {
                    var target = (top + y) * width + left;
                    if (previous is not null) Array.Copy(previous, y * frameWidth, canvas, target, frameWidth);
                    else Array.Fill(canvas, clearColor, target, frameWidth);
                }
            }
        }
        cancellation.ThrowIfCancellationRequested();
        return animate ? new ModPreview(frames[0], frames, delays) : ModPreview.Still(frames[0]);
    }

    private static BitmapSource Snapshot(int[] canvas, int width, int height, int targetWidth, int targetHeight)
    {
        BitmapSource bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Pbgra32, null, canvas, width * 4);
        if (targetWidth != width || targetHeight != height)
        {
            var scaled = new TransformedBitmap(bitmap, new ScaleTransform((double)targetWidth / width, (double)targetHeight / height));
            var pixels = new int[scaled.PixelWidth * scaled.PixelHeight];
            scaled.CopyPixels(pixels, scaled.PixelWidth * 4, 0);
            bitmap = BitmapSource.Create(scaled.PixelWidth, scaled.PixelHeight, 96, 96, PixelFormats.Pbgra32, null, pixels, scaled.PixelWidth * 4);
        }
        bitmap.Freeze();
        return bitmap;
    }

    private static bool HasTransparency(BitmapMetadata? metadata) => GetMetadata(metadata, "/grctlext/TransparencyFlag") is true;

    private static int ReadBackground(GifBitmapDecoder gif, BitmapMetadata? screen)
    {
        if (GetMetadata(screen, "/logscrdesc/GlobalColorTableFlag") is not true || gif.Palette is not { } palette) return 0;
        var index = ReadNumber(screen, "/logscrdesc/BackgroundColorIndex", -1);
        if (index < 0 || index >= palette.Colors.Count) return 0;
        var color = palette.Colors[index];
        return unchecked((int)0xff000000) | (color.R << 16) | (color.G << 8) | color.B;
    }

    private static object? GetMetadata(BitmapMetadata? metadata, string query)
    {
        try { return metadata?.GetQuery(query); }
        catch (NotSupportedException) { return null; }
    }

    private static int ReadNumber(BitmapMetadata? metadata, string query, int fallback) => GetMetadata(metadata, query) switch
    {
        byte number => number,
        ushort number => number,
        uint number when number <= int.MaxValue => (int)number,
        int number => number,
        _ => fallback
    };

    private static void CheckSize(int width, int height)
    {
        if (width <= 0 || height <= 0 || width > MaximumDimension || height > MaximumDimension || (long)width * height > MaximumPixels)
            throw new InvalidDataException("预览图尺寸过大。");
    }

    private static (int Width, int Height) Fit(int width, int height, int maximumWidth, int maximumHeight)
    {
        var scale = Math.Min(1, Math.Min((double)maximumWidth / width, (double)maximumHeight / height));
        return (Math.Max(1, (int)(width * scale)), Math.Max(1, (int)(height * scale)));
    }
}
