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
