using System.IO.Compression;
using DocumentFormat.OpenXml.Packaging;
using Microsoft.IO;
using MinMe.Optimizers.ImageOptimizerRuntime;

namespace MinMe.Optimizers;

/// <summary>Transforms Office documents to reduce embedded image and package size.</summary>
public class ImageOptimizer(RecyclableMemoryStreamManager? memoryStreamManager = null)
{
    private readonly RecyclableMemoryStreamManager _memoryStreamManager =
        memoryStreamManager ?? new RecyclableMemoryStreamManager();

    public Stream Transform(
        string fileType,
        Stream stream,
        out OptimizeDiagnostic diagnostic,
        ImageOptimizerOptions? options = null,
        CancellationToken? token = null
    )
    {
        var cancellationToken = token ?? CancellationToken.None;
        options ??= new ImageOptimizerOptions();
        diagnostic = new OptimizeDiagnostic();

        // Copy of the original stream that will be modified in-place
        var memoryStream = _memoryStreamManager.GetStream();
        try
        {
            stream.CopyTo(memoryStream);
            switch (fileType.ToLowerInvariant())
            {
                case ".pptx":
                    memoryStream.Position = 0;
                    TransformPptxStream(memoryStream, diagnostic, options, cancellationToken);
                    break;
                case ".docx":
                    memoryStream.Position = 0;
                    TransformDocxStream(memoryStream, diagnostic, options, cancellationToken);
                    break;
                default:
                    var message = $"ImageOptimizer cannot process {fileType}.";
                    diagnostic.Errors.Add(new OptimizeError("/", message));
                    break;
            }

            memoryStream.Position = 0;
            if (!options.ReZipAfterOptimization)
                return memoryStream;

            Stream packedStream;
            try
            {
                packedStream = ReZip(memoryStream, cancellationToken);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                memoryStream.Position = 0;
                return memoryStream; // not Zip archive?
            }
            memoryStream.Dispose();
            return packedStream;
        }
        catch
        {
            memoryStream.Dispose();
            throw;
        }
    }

    private void TransformDocxStream(
        Stream stream,
        OptimizeDiagnostic diagnostic,
        ImageOptimizerOptions options,
        CancellationToken token
    )
    {
        using var document = OpenXmlFactory.OpenWord(stream, true, options.OpenXmlUriAutoRecovery);
        if (document.MainDocumentPart is not { } mainDocumentPart)
        {
            diagnostic.Errors.Add(new OptimizeError("/", "MainDocumentPart is missing."));
            return;
        }

        var transformation = new OptimizerWord(_memoryStreamManager, options);
        transformation.Transform(mainDocumentPart, diagnostic, token);

        foreach (var part in mainDocumentPart.EmbeddedPackageParts)
        {
            token.ThrowIfCancellationRequested();
            TransformEmbeddedPart(part, diagnostic, options, token);
        }
    }

    private void TransformPptxStream(
        Stream stream,
        OptimizeDiagnostic diagnostic,
        ImageOptimizerOptions options,
        CancellationToken token
    )
    {
        using var document = OpenXmlFactory.OpenPowerPoint(
            stream,
            true,
            options.OpenXmlUriAutoRecovery
        );
        if (document.PresentationPart is not { } presentationPart)
        {
            diagnostic.Errors.Add(new OptimizeError("/", "PresentationPart is missing."));
            return;
        }

        var transformation = new OptimizerPowerPoint(_memoryStreamManager, options);
        transformation.Transform(presentationPart, diagnostic, token);

        foreach (var slide in presentationPart.SlideParts)
        {
            foreach (var part in slide.EmbeddedPackageParts)
            {
                token.ThrowIfCancellationRequested();
                TransformEmbeddedPart(part, diagnostic, options, token);
            }
        }
    }

    private void TransformEmbeddedPart(
        EmbeddedPackagePart part,
        OptimizeDiagnostic diagnostic,
        ImageOptimizerOptions options,
        CancellationToken token
    )
    {
        // Read mode about office mime types: http://filext.com/faq/office_mime_types.php
        var fileType = part.ContentType switch
        {
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document" => ".docx",
            "application/vnd.openxmlformats-officedocument.presentationml.presentation" => ".pptx",
            _ => null,
        };

        if (fileType is null)
        {
            var message = $"Unsupported embedding type {part.ContentType}";
            diagnostic.Errors.Add(new OptimizeError(part.Uri.OriginalString, message));
            return;
        }

        using var docStream = part.GetStream(FileMode.Open, FileAccess.ReadWrite);
        using var newDocStream = Transform(
            fileType,
            docStream,
            out var partDiagnostic,
            options,
            token
        );
        newDocStream.Position = 0;
        docStream.SetLength(0);
        newDocStream.CopyTo(docStream);

        foreach (var error in partDiagnostic.Errors)
        {
            var pointer = part.Uri.OriginalString + '|' + error.Pointer;
            diagnostic.Errors.Add(new OptimizeError(pointer, error.Message));
        }
    }

    private Stream ReZip(Stream stream, CancellationToken token)
    {
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        var packedStream = _memoryStreamManager.GetStream();
        try
        {
            using (var newZip = new ZipArchive(packedStream, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var entry in zip.Entries)
                {
                    token.ThrowIfCancellationRequested();

                    var newEntry = newZip.CreateEntry(entry.FullName, CompressionLevel.Optimal);

                    using var srcStream = entry.Open();
                    using var dstStream = newEntry.Open();
                    srcStream.CopyTo(dstStream);
                }
            }

            packedStream.Position = 0;
            return packedStream;
        }
        catch
        {
            packedStream.Dispose();
            throw;
        }
    }
}
