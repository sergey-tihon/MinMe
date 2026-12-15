using Microsoft.IO;
using MinMe.Optimizers.ImageOptimizerRuntime.Model;
using SkiaSharp;
using Size = System.Drawing.Size;

namespace MinMe.Optimizers.ImageOptimizerRuntime.ImageStrategies;

/// <summary>
/// Image strategy backed by SkiaSharp: crops, downsizes and re-encodes images as PNG or JPEG (whichever is smaller).
/// </summary>
/// <remarks>
/// Unsupported formats throw <see cref="NotSupportedException"/>; <see cref="ImageOptimizer"/> records the error and leaves that image unchanged.
/// </remarks>
public class SkiaSharpStrategy(
    RecyclableMemoryStreamManager streamManager,
    SKPngEncoderOptions? pngOptions = null,
    SKJpegEncoderOptions? jpegOptions = null
) : ImageBaseStrategy(streamManager)
{
    private static readonly SKSamplingOptions CubicSampling = new(SKCubicResampler.Mitchell);
    // Trilinear mipmaps prefilter large reductions that a fixed-support cubic would alias.
    private static readonly SKSamplingOptions MipmapSampling = new(SKFilterMode.Linear, SKMipmapMode.Linear);

    private readonly SKPngEncoderOptions _pngOptions = pngOptions ?? SKPngEncoderOptions.Default;
    private readonly SKJpegEncoderOptions _jpegOptions =
        jpegOptions
        ?? new SKJpegEncoderOptions(75, SKJpegEncoderDownsample.Downsample420, SKJpegEncoderAlphaOption.Ignore);

    public override Stream? Transform(Stream imageStream, ImageCrop? crop, Size? size)
    {
        // SKManagedStream with disposeManagedStream: false — the caller owns imageStream.
        using var codec =
            SKCodec.Create(new SKManagedStream(imageStream, disposeManagedStream: false), out var result)
            ?? throw new NotSupportedException($"Unsupported image format ({result})");

        if (codec.FrameCount > 1)
            throw new NotSupportedException($"Animated {codec.EncodedFormat} images are not supported");

        var alphaType = codec.Info.AlphaType == SKAlphaType.Opaque ? SKAlphaType.Opaque : SKAlphaType.Unpremul;
        var decodeInfo = codec.Info.WithColorType(SKColorType.Rgba8888).WithAlphaType(alphaType);
        using var source =
            SKBitmap.Decode(codec, decodeInfo)
            ?? throw new InvalidDataException($"Unable to decode {codec.EncodedFormat} image");

        using var oriented = ApplyOrigin(source, codec.EncodedOrigin);
        var orientedImage = oriented ?? source;
        var orientedSize = new Size(orientedImage.Width, orientedImage.Height);

        using var cropped = Crop(orientedImage, crop, orientedSize);
        var image = cropped ?? orientedImage;
        var currentSize = new Size(image.Width, image.Height);
        var newSize = GetFinalSize(currentSize, size);
        var sampling =
            newSize.Width * 2 < currentSize.Width || newSize.Height * 2 < currentSize.Height
                ? MipmapSampling
                : CubicSampling;

        using var resized =
            newSize != currentSize
                ? image.Resize(image.Info.WithSize(newSize.Width, newSize.Height), sampling)
                    ?? throw new InvalidOperationException("Unable to resize image")
                : null;
        image = resized ?? image;

        using var pixmap = image.PeekPixels();

        Stream? pngImageStream = null;
        Stream? jpegImageStream = null;
        try
        {
            pngImageStream = StreamManager.GetStream();
            Encode(pngImageStream, w => pixmap.Encode(w, _pngOptions));

            if (HasTransparentPixels(image))
            {
                var transparentPng = pngImageStream;
                pngImageStream = null;
                return transparentPng;
            }

            jpegImageStream = StreamManager.GetStream();
            Encode(jpegImageStream, w => pixmap.Encode(w, _jpegOptions));
            if (jpegImageStream.Length < pngImageStream.Length)
            {
                var smallerJpeg = jpegImageStream;
                jpegImageStream = null;
                return smallerJpeg;
            }

            var pngResult = pngImageStream;
            pngImageStream = null;
            return pngResult;
        }
        finally
        {
            pngImageStream?.Dispose();
            jpegImageStream?.Dispose();
        }
    }

    internal static SKBitmap? ApplyOrigin(SKBitmap source, SKEncodedOrigin origin)
    {
        if (origin is SKEncodedOrigin.TopLeft or SKEncodedOrigin.Default)
            return null;
        if (origin is not (
            SKEncodedOrigin.TopRight
                or SKEncodedOrigin.BottomRight
                or SKEncodedOrigin.BottomLeft
                or SKEncodedOrigin.LeftTop
                or SKEncodedOrigin.RightTop
                or SKEncodedOrigin.RightBottom
                or SKEncodedOrigin.LeftBottom
        ))
            return null;

        var swapsDimensions = origin is
            SKEncodedOrigin.LeftTop
                or SKEncodedOrigin.RightTop
                or SKEncodedOrigin.RightBottom
                or SKEncodedOrigin.LeftBottom;
        var info = source.Info.WithSize(
            swapsDimensions ? source.Height : source.Width,
            swapsDimensions ? source.Width : source.Height
        );
        if (info.AlphaType == SKAlphaType.Unpremul)
            info = info.WithAlphaType(SKAlphaType.Premul);
        var oriented = new SKBitmap(info);
        try
        {
            using var canvas = new SKCanvas(oriented);
            var w = source.Width;
            var h = source.Height;
            switch (origin)
            {
                case SKEncodedOrigin.TopRight:
                    canvas.Translate(w, 0);
                    canvas.Scale(-1, 1);
                    break;
                case SKEncodedOrigin.BottomRight:
                    canvas.Translate(w, h);
                    canvas.RotateDegrees(180);
                    break;
                case SKEncodedOrigin.BottomLeft:
                    canvas.Translate(0, h);
                    canvas.Scale(1, -1);
                    break;
                case SKEncodedOrigin.LeftTop:
                    canvas.RotateDegrees(90);
                    canvas.Scale(1, -1);
                    break;
                case SKEncodedOrigin.RightTop:
                    canvas.Translate(h, 0);
                    canvas.RotateDegrees(90);
                    break;
                case SKEncodedOrigin.RightBottom:
                    canvas.Translate(h, w);
                    canvas.RotateDegrees(90);
                    canvas.Scale(-1, 1);
                    break;
                case SKEncodedOrigin.LeftBottom:
                    canvas.Translate(0, w);
                    canvas.RotateDegrees(270);
                    break;
            }
            canvas.DrawBitmap(source, 0, 0, SKSamplingOptions.Default);
            return oriented;
        }
        catch
        {
            oriented.Dispose();
            throw;
        }
    }

    private static SKBitmap? Crop(SKBitmap source, ImageCrop? crop, Size srcImageSize)
    {
        if (crop is null)
            return null;
        var rect = crop.GetRectangle(srcImageSize);
        var subset = new SKBitmap();
        if (!source.ExtractSubset(subset, SKRectI.Create(rect.X, rect.Y, rect.Width, rect.Height)))
        {
            subset.Dispose();
            throw new InvalidOperationException($"Unable to crop image to {rect}");
        }
        return subset;
    }

    private static void Encode(Stream target, Func<SKWStream, bool> encode)
    {
        using var wstream = new SKManagedWStream(target);
        if (!encode(wstream))
            throw new InvalidOperationException("Unable to encode image");
    }

    private static bool HasTransparentPixels(SKBitmap image)
    {
        if (image.AlphaType == SKAlphaType.Opaque)
            return false;

        // We do not check transparency on borders for large images
        var minX = image.Width > 2000 ? 3 : 0;
        var minY = image.Height > 1000 ? 3 : 0;
        var maxX = image.Width - minX;
        var maxY = image.Height - minY;

        var pixels = image.GetPixelSpan();
        for (var y = minY; y < maxY; y++)
        {
            var row = pixels.Slice(y * image.RowBytes, image.Width * image.BytesPerPixel);
            for (var x = minX; x < maxX; x++)
                if (row[x * 4 + 3] != 255)
                    return true;
        }
        return false;
    }
}
