using System.Drawing;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Microsoft.IO;
using MinMe.Optimizers;
using MinMe.Optimizers.ImageOptimizerRuntime.ImageStrategies;
using MinMe.Optimizers.ImageOptimizerRuntime.Model;
using SkiaSharp;
using TUnit.Assertions;
using TUnit.Core;
using Size = System.Drawing.Size;

namespace MinMe.Tests.RepoTests;

public class SkiaSharpStrategyTests
{
    [Test]
    public async Task OpaquePhotoEncodesAsJpegWhenSmaller()
    {
        using var bitmap = new SKBitmap(200, 200, SKColorType.Rgba8888, SKAlphaType.Opaque);
        var random = new Random(0);
        for (var y = 0; y < bitmap.Height; y++)
        for (var x = 0; x < bitmap.Width; x++)
        {
            var noise = random.Next(-24, 25);
            bitmap.SetPixel(
                x,
                y,
                new SKColor(
                    (byte)Math.Clamp(x * 255 / 199 + noise, 0, 255),
                    (byte)Math.Clamp(y * 255 / 199 + noise, 0, 255),
                    (byte)Math.Clamp((x + y) * 255 / 398 + noise, 0, 255)
                )
            );
        }

        var inputBytes = Encode(bitmap, SKEncodedImageFormat.Png, 100);
        using var input = new MemoryStream(inputBytes);
        using var output = CreateStrategy().Transform(input, null, null)
            ?? throw new InvalidOperationException("Image transform returned no output");

        await Assert.That(output.Length < inputBytes.Length).IsTrue();
        using var codec = CreateCodec(output);
        await Assert.That(codec.EncodedFormat).IsEqualTo(SKEncodedImageFormat.Jpeg);
    }

    [Test]
    public async Task TransparentImageStaysPng()
    {
        using var bitmap = new SKBitmap(100, 100, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        for (var y = 0; y < bitmap.Height; y++)
        for (var x = 0; x < bitmap.Width; x++)
            bitmap.SetPixel(x, y, new SKColor(220, 40, 80, 128));

        using var input = new MemoryStream(Encode(bitmap, SKEncodedImageFormat.Png, 100));
        using var output = CreateStrategy().Transform(input, null, null)
            ?? throw new InvalidOperationException("Image transform returned no output");
        using var codec = CreateCodec(output);

        await Assert.That(codec.EncodedFormat).IsEqualTo(SKEncodedImageFormat.Png);
    }

    [Test]
    public async Task CroppedImageIsNotUpscaled()
    {
        using var bitmap = new SKBitmap(1000, 1000, SKColorType.Rgba8888, SKAlphaType.Opaque);
        bitmap.Erase(SKColors.CornflowerBlue);
        using var input = new MemoryStream(Encode(bitmap, SKEncodedImageFormat.Png, 100));
        var crop = new ImageCrop(null, null, 25_000, 25_000, 25_000, 25_000);
        using var output = CreateStrategy().Transform(input, crop, new Size(600, 600))
            ?? throw new InvalidOperationException("Image transform returned no output");
        using var codec = CreateCodec(output);

        await Assert.That(codec.Info.Width).IsEqualTo(500);
        await Assert.That(codec.Info.Height).IsEqualTo(500);
    }

    [Test]
    public async Task ExifOrientationIsAppliedToPixels()
    {
        using var bitmap = new SKBitmap(80, 40, SKColorType.Rgba8888, SKAlphaType.Opaque);
        for (var y = 0; y < bitmap.Height; y++)
        for (var x = 0; x < bitmap.Width; x++)
            bitmap.SetPixel(x, y, x < 40 ? SKColors.Red : SKColors.Blue);

        using var input = new MemoryStream(AddRightTopExif(Encode(bitmap, SKEncodedImageFormat.Jpeg, 100)));
        using var output = CreateStrategy().Transform(input, null, null)
            ?? throw new InvalidOperationException("Image transform returned no output");
        using var codec = CreateCodec(output);
        await Assert.That(codec.Info.Width).IsEqualTo(40);
        await Assert.That(codec.Info.Height).IsEqualTo(80);
        await Assert.That(codec.EncodedOrigin).IsEqualTo(SKEncodedOrigin.TopLeft);

        var decodeInfo = codec.Info.WithColorType(SKColorType.Rgba8888).WithAlphaType(SKAlphaType.Unpremul);
        using var decoded = SKBitmap.Decode(codec, decodeInfo)
            ?? throw new InvalidOperationException("Unable to decode transformed image");
        var topPixel = decoded.GetPixel(decoded.Width / 2, decoded.Height / 8);
        var bottomPixel = decoded.GetPixel(decoded.Width / 2, decoded.Height * 7 / 8);
        await Assert.That(topPixel.Red > topPixel.Blue).IsTrue();
        await Assert.That(bottomPixel.Blue > bottomPixel.Red).IsTrue();
    }

    [Test]
    public async Task UnsupportedBytesThrowAndKeepInputStreamOpen()
    {
        using var input = new MemoryStream([1, 2, 3, 4]);
        var threw = false;
        try
        {
            using var output = CreateStrategy().Transform(input, null, null);
        }
        catch (NotSupportedException)
        {
            threw = true;
        }

        await Assert.That(threw).IsTrue();
        await Assert.That(input.CanRead).IsTrue();
    }

    [Test]
    public async Task AnimatedGifIsRejected()
    {
        byte[] gifBytes =
        [
            0x47, 0x49, 0x46, 0x38, 0x39, 0x61, 0x01, 0x00, 0x01, 0x00, 0x80, 0x00, 0x00, 0x00, 0x00, 0x00,
            0xff, 0xff, 0xff, 0x21, 0xff, 0x0b, 0x4e, 0x45, 0x54, 0x53, 0x43, 0x41, 0x50, 0x45, 0x32, 0x2e,
            0x30, 0x03, 0x01, 0x00, 0x00, 0x00, 0x21, 0xf9, 0x04, 0x00, 0x0a, 0x00, 0x00, 0x00, 0x2c, 0x00,
            0x00, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0x02, 0x02, 0x44, 0x01, 0x00, 0x21, 0xf9, 0x04,
            0x00, 0x0a, 0x00, 0x00, 0x00, 0x2c, 0x00, 0x00, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0x02,
            0x02, 0x4c, 0x01, 0x00, 0x3b,
        ];
        using var input = new MemoryStream(gifBytes);
        var message = "";
        try
        {
            using var output = CreateStrategy().Transform(input, null, null);
        }
        catch (NotSupportedException e)
        {
            message = e.Message;
        }

        await Assert.That(message).Contains("Animated");
        await Assert.That(input.CanRead).IsTrue();
    }

    [Test]
    public async Task LargeReductionDoesNotAlias()
    {
        using var bitmap = new SKBitmap(400, 400, SKColorType.Rgba8888, SKAlphaType.Opaque);
        bitmap.Erase(SKColors.Black);
        for (var x = 0; x < bitmap.Width; x += 10)
        for (var y = 0; y < bitmap.Height; y++)
            bitmap.SetPixel(x, y, SKColors.White);

        using var input = new MemoryStream(Encode(bitmap, SKEncodedImageFormat.Png, 100));
        using var output = CreateStrategy().Transform(input, null, new Size(40, 40))
            ?? throw new InvalidOperationException("Image transform returned no output");
        using var codec = CreateCodec(output);
        var decodeInfo = codec.Info.WithColorType(SKColorType.Rgba8888).WithAlphaType(SKAlphaType.Unpremul);
        using var decoded = SKBitmap.Decode(codec, decodeInfo)
            ?? throw new InvalidOperationException("Unable to decode transformed image");

        double meanRed = 0;
        for (var y = 0; y < decoded.Height; y++)
        for (var x = 0; x < decoded.Width; x++)
            meanRed += decoded.GetPixel(x, y).Red;
        meanRed /= decoded.Width * decoded.Height;

        await Assert.That(decoded.Width).IsEqualTo(40);
        await Assert.That(decoded.Height).IsEqualTo(40);
        await Assert.That(meanRed is > 10 and < 60).IsTrue();
    }

    [Test]
    public async Task ApplyOriginKeepsTransparencyAndColorSpace()
    {
        using var colorSpace = SKColorSpace.CreateSrgbLinear();
        using var bitmap = new SKBitmap(
            new SKImageInfo(2, 1, SKColorType.Rgba8888, SKAlphaType.Unpremul, colorSpace)
        );
        bitmap.SetPixel(0, 0, new SKColor(255, 0, 0, 128));
        bitmap.SetPixel(1, 0, new SKColor(0, 0, 255, 128));

        using var result = SkiaSharpStrategy.ApplyOrigin(bitmap, SKEncodedOrigin.RightTop)
            ?? throw new InvalidOperationException("Image origin was not applied");
        var pixel = result.GetPixel(0, 0);

        await Assert.That(result.Width).IsEqualTo(1);
        await Assert.That(result.Height).IsEqualTo(2);
        await Assert.That(result.AlphaType).IsEqualTo(SKAlphaType.Premul);
        await Assert.That(SKColorSpace.Equal(result.ColorSpace, bitmap.ColorSpace)).IsTrue();
        await Assert.That(pixel.Alpha > 0).IsTrue();
        await Assert.That(pixel.Red > pixel.Blue).IsTrue();
    }

    [Test]
    public async Task NonPositiveDegreeOfParallelismUsesDefault()
    {
        using var bitmap = new SKBitmap(200, 200, SKColorType.Rgba8888, SKAlphaType.Opaque);
        for (var y = 0; y < bitmap.Height; y++)
        for (var x = 0; x < bitmap.Width; x++)
            bitmap.SetPixel(x, y, new SKColor((byte)(x * 255 / 199), (byte)(y * 255 / 199), 50));
        var pngBytes = Encode(bitmap, SKEncodedImageFormat.Png, 100);

        using var source = new MemoryStream();
        using (var document = WordprocessingDocument.Create(source, WordprocessingDocumentType.Document, true))
        {
            var mainPart = document.AddMainDocumentPart();
            var imagePart = mainPart.AddImagePart(ImagePartType.Png);
            using (var imageStream = new MemoryStream(pngBytes))
                imagePart.FeedData(imageStream);
            mainPart.Document = new Document(
                new Body(new SectionProperties(new PageSize { Width = 12_240U, Height = 15_840U }))
            );
            mainPart.Document.Save();
        }

        var optimizer = new ImageOptimizer();
        foreach (var degreeOfParallelism in new[] { 0, -2 })
        {
            source.Position = 0;
            using var output = optimizer.Transform(
                ".docx",
                source,
                out var diagnostic,
                new ImageOptimizerOptions
                {
                    DegreeOfParallelism = degreeOfParallelism,
                    MinImageSizeForTransformation = 0,
                }
            );
            await Assert.That(diagnostic.Errors.Count).IsEqualTo(0);
        }
    }

    private static SkiaSharpStrategy CreateStrategy() => new(new RecyclableMemoryStreamManager());

    private static byte[] Encode(SKBitmap bitmap, SKEncodedImageFormat format, int quality)
    {
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(format, quality);
        return data.ToArray();
    }

    private static SKCodec CreateCodec(Stream stream)
    {
        stream.Position = 0;
        return SKCodec.Create(new SKManagedStream(stream, disposeManagedStream: false), out _)
            ?? throw new InvalidOperationException("Unable to decode output image");
    }

    private static byte[] AddRightTopExif(byte[] jpeg)
    {
        byte[] segment =
        [
            0xff,
            0xe1,
            0x00,
            0x22,
            0x45,
            0x78,
            0x69,
            0x66,
            0x00,
            0x00,
            0x49,
            0x49,
            0x2a,
            0x00,
            0x08,
            0x00,
            0x00,
            0x00,
            0x01,
            0x00,
            0x12,
            0x01,
            0x03,
            0x00,
            0x01,
            0x00,
            0x00,
            0x00,
            0x06,
            0x00,
            0x00,
            0x00,
            0x00,
            0x00,
            0x00,
            0x00,
        ];
        using var output = new MemoryStream();
        output.Write(jpeg.AsSpan(0, 2));
        output.Write(segment);
        output.Write(jpeg.AsSpan(2));
        return output.ToArray();
    }
}
