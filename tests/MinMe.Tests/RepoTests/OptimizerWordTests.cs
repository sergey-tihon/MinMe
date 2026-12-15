using System.Drawing;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Vml;
using DocumentFormat.OpenXml.Wordprocessing;
using Microsoft.IO;
using MinMe.Optimizers;
using MinMe.Optimizers.ImageOptimizerRuntime.ImageStrategies;
using MinMe.Optimizers.ImageOptimizerRuntime.Model;
using TUnit.Assertions;
using TUnit.Core;

namespace MinMe.Tests.RepoTests;

public class OptimizerWordTests
{
    [Test]
    public async Task WordImageSizeUsesScreenToPageRatio()
    {
        using var source = CreateWordImageDocument(6000);
        var strategy = new CapturingImageStrategy();
        using var output = new ImageOptimizer().Transform(
            ".docx",
            source,
            out _,
            new ImageOptimizerOptions { ImageStrategy = strategy }
        );

        await Assert.That(strategy.Size).IsEqualTo(new Size(314, 157));
    }

    [Test]
    public async Task SmallImageStillReportsUnsupportedCrop()
    {
        using var source = CreateWordImageDocument(100, "-10%");
        using var output = new ImageOptimizer().Transform(".docx", source, out var diagnostic);

        await Assert.That(
            diagnostic.Errors.Any(error => error.Message.StartsWith("Unsupported image crop L/T/R/B=-10000/0/0/0"))
        ).IsTrue();
    }

    [Test]
    public async Task CanceledTransformReleasesPooledStreams()
    {
        using var source = CreateWordImageDocument(6000);
        var manager = new RecyclableMemoryStreamManager();
        var threw = false;
        try
        {
            using var output = new ImageOptimizer(manager).Transform(
                ".docx",
                source,
                out _,
                token: new CancellationToken(true)
            );
        }
        catch (OperationCanceledException)
        {
            threw = true;
        }

        await Assert.That(threw).IsTrue();
        await Assert.That(manager.SmallPoolInUseSize).IsEqualTo(0L);
        await Assert.That(manager.LargePoolInUseSize).IsEqualTo(0L);
    }

    private static MemoryStream CreateWordImageDocument(int imageSize, string? cropLeft = null)
    {
        var source = new MemoryStream();
        using (var document = WordprocessingDocument.Create(source, WordprocessingDocumentType.Document, true))
        {
            var mainPart = document.AddMainDocumentPart();
            var imagePart = mainPart.AddImagePart(ImagePartType.Png);
            using (var imageBytes = new MemoryStream(new byte[imageSize]))
                imagePart.FeedData(imageBytes);

            var imageData = new ImageData { RelationshipId = mainPart.GetIdOfPart(imagePart) };
            if (cropLeft is not null)
                imageData.CropLeft = cropLeft;
            var shape = new Shape { Style = "width:100pt;height:50pt" };
            shape.Append(imageData);
            mainPart.Document = new Document(
                new Body(
                    new Paragraph(new Run(new Picture(shape))),
                    new SectionProperties(new PageSize { Width = 12240U, Height = 15840U })
                )
            );
            mainPart.Document.Save();
        }

        source.Position = 0;
        return source;
    }

    private sealed class CapturingImageStrategy : IImageStrategy
    {
        public Size? Size { get; private set; }

        public Stream? Transform(Stream imageStream, ImageCrop? crop, Size? size)
        {
            Size = size;
            return null;
        }
    }
}
