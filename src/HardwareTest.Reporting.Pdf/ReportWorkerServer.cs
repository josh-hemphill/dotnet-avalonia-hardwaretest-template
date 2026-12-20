using System.Runtime.Versioning;
using System.Text.Json;
using PDFtoImage;
using SkiaSharp;

namespace HardwareTest.Reporting.Pdf;

internal static class ReportWorkerServer
{
    [SupportedOSPlatformGuard("windows")]
    [SupportedOSPlatformGuard("linux")]
    [SupportedOSPlatformGuard("macos")]
    private static bool CanRender => OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS();
    public static void Run(string directory)
    {
        var inputDirectory = Path.Combine(directory, ReportWorkerClient.InputDirectoryName);
        var outputDirectory = Path.Combine(directory, ReportWorkerClient.OutputDirectoryName);
        var requestPath = Path.Combine(inputDirectory, ReportWorkerClient.RequestFileName);
        var request = ReadRequest(requestPath);

        var response = request.Operation switch
        {
            ReportWorkerOperations.Compile => Compile(inputDirectory, outputDirectory, request),
            ReportWorkerOperations.Preview => RenderPreview(inputDirectory, outputDirectory, request.PageIndex),
            ReportWorkerOperations.InspectPdf => InspectPdf(inputDirectory),
            ReportWorkerOperations.PrintPage => RenderPrintPage(inputDirectory, outputDirectory, request.PageIndex),
            _ => throw new InvalidDataException("Unknown report worker operation."),
        };
        WriteResponse(outputDirectory, response);
    }

    private static ReportWorkerRequest ReadRequest(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var length = file.Length;
        if (length is < 1 or > ReportWorkerLimits.MaxRequestBytes)
            throw new InvalidDataException("Report worker request exceeds the serialized input limit.");

        // An escaped run.json can be almost the entire request. The streaming
        // reader grows a pooled buffer to fit that token while also decoding it.
        // Keep this buffer local so native compilation need not retain it.
        var bytes = GC.AllocateUninitializedArray<byte>((int)length);
        file.ReadExactly(bytes);
        if (file.ReadByte() != -1) throw new InvalidDataException("Report worker request changed while being read.");
        return ReportRequestJson.Read(bytes);
    }

    public static void WriteFailure(string directory, Exception error)
    {
        var message = error.Message;
        if (message.Length > 2000) message = message[..2000];
        try
        {
            WriteResponse(Path.Combine(directory, ReportWorkerClient.OutputDirectoryName), new ReportWorkerResponse
            {
                Success = false,
                ErrorKind = error is InvalidDataException ? "invalidData" : "failure",
                Error = message,
            });
        }
        catch
        {
            // Parent-side budgets and the process exit still fail the operation safely.
        }
    }

    private static ReportWorkerResponse Compile(
        string inputDirectory, string outputDirectory, ReportWorkerRequest request)
    {
        _ = inputDirectory;
        var pdf = TypstWorkerCompiler.Compile(request);
        if (pdf.LongLength is < 1 or > ReportWorkerLimits.MaxCompiledPdfBytes)
            throw new InvalidDataException("Compiled PDF exceeds the 32 MiB output limit.");
        ValidateCompiledPdf(pdf);
        File.WriteAllBytes(Path.Combine(outputDirectory, ReportWorkerClient.OutputPdfFileName), pdf);
        return new ReportWorkerResponse { Success = true };
    }

    private static void ValidateCompiledPdf(byte[] pdf)
    {
        using var input = new MemoryStream(pdf, writable: false);
        var (_, sizes) = InspectPdf(input, ReportWorkerLimits.MaxCompiledPages, "compiled");
        foreach (var (width, height) in sizes)
            _ = ReportWorkerLimits.ValidatePageGeometry(width, height);
    }

    private static ReportWorkerResponse RenderPreview(string inputDirectory, string outputDirectory, int pageIndex)
    {
        if (!CanRender) throw new PlatformNotSupportedException();
        var path = Path.Combine(inputDirectory, ReportWorkerClient.InputPdfFileName);
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length is < 1 or > ReportWorkerLimits.MaxInputPdfBytes)
            throw new InvalidDataException("PDF exceeds the 64 MiB preview input limit.");
        var (count, sizes) = InspectPdf(input, ReportWorkerLimits.MaxDocumentPages, "preview");
        if (pageIndex < -1 || pageIndex >= count)
            throw new InvalidDataException("Requested preview page is outside the PDF.");
        // -1 preserves the public batch preview API. The operator requests one page at a time.
        var first = Math.Max(0, pageIndex);
        var shown = pageIndex < 0 ? Math.Min(count, ReportWorkerLimits.MaxPreviewPages) : 1;
        _ = ReportWorkerLimits.ValidatePreviewGeometry(sizes.Skip(first).Take(shown));

        var response = new ReportWorkerResponse { Success = true, PageCount = count };
        long aggregatePixels = 0;
        long aggregateBytes = 0;
        for (var index = first; index < first + shown; index++)
        {
            input.Position = 0;
            using var bitmap = Conversion.ToImage(input, new Index(index), leaveOpen: true,
                options: new RenderOptions(
                    Dpi: ReportWorkerLimits.PreviewDpi,
                    WithAspectRatio: true,
                    BackgroundColor: SKColors.White));
            aggregatePixels = ReportWorkerLimits.ValidateRenderedPage(bitmap.Width, bitmap.Height, aggregatePixels);
            using var image = SKImage.FromBitmap(bitmap);
            using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
            aggregateBytes = checked(aggregateBytes + encoded.Size);
            if (aggregateBytes > ReportWorkerLimits.MaxEncodedPreviewBytes)
                throw new InvalidDataException("PDF preview exceeds the encoded output limit.");
            var fileName = $"page-{index:D2}.png";
            using (var output = new FileStream(Path.Combine(outputDirectory, fileName),
                       FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using var encodedStream = encoded.AsStream();
                encodedStream.CopyTo(output);
                if (output.Length != encoded.Size)
                    throw new InvalidDataException("Could not write a complete PDF preview page.");
            }
            response.Pages.Add(new ReportWorkerPageResult
            {
                FileName = fileName,
                Width = bitmap.Width,
                Height = bitmap.Height,
                EncodedBytes = encoded.Size,
            });
        }
        return response;
    }

    private static ReportWorkerResponse InspectPdf(string inputDirectory)
    {
        var path = Path.Combine(inputDirectory, ReportWorkerClient.InputPdfFileName);
        using var input = OpenInputPdf(path);
        var (count, sizes) = InspectPdf(input, ReportWorkerLimits.MaxDocumentPages, "print");
        var response = new ReportWorkerResponse { Success = true, PageCount = count };
        foreach (var (width, height) in sizes)
        {
            if (!double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height <= 0)
                throw new InvalidDataException("The print PDF contains invalid page geometry.");
            response.PageSizes.Add(new ReportWorkerPageSize
            {
                WidthPoints = width,
                HeightPoints = height,
            });
        }
        return response;
    }

    private static ReportWorkerResponse RenderPrintPage(
        string inputDirectory, string outputDirectory, int pageIndex)
    {
        if (!CanRender) throw new PlatformNotSupportedException();
        var path = Path.Combine(inputDirectory, ReportWorkerClient.InputPdfFileName);
        using var input = OpenInputPdf(path);
        var (count, sizes) = InspectPdf(input, ReportWorkerLimits.MaxDocumentPages, "print");
        if (pageIndex < 0 || pageIndex >= count)
            throw new InvalidDataException("Requested print page is outside the PDF.");
        var (expectedWidth, expectedHeight, _) = ReportWorkerLimits.ValidatePrintGeometry(
            sizes[pageIndex].WidthPoints, sizes[pageIndex].HeightPoints);

        input.Position = 0;
        using var bitmap = Conversion.ToImage(input, new Index(pageIndex), leaveOpen: true,
            options: new RenderOptions(
                Dpi: ReportWorkerLimits.PrintDpi,
                Width: expectedWidth, Height: expectedHeight,
                WithAspectRatio: false,
                BackgroundColor: SKColors.White));
        ReportWorkerLimits.ValidateRenderedPrintPage(bitmap.Width, bitmap.Height);
        if (bitmap.Width != expectedWidth || bitmap.Height != expectedHeight)
            throw new InvalidDataException("The print renderer returned unexpected page dimensions.");
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        if (encoded.Size is < 1 or > ReportWorkerLimits.MaxEncodedPrintBytes)
            throw new InvalidDataException("Rendered print page exceeds the encoded output limit.");
        var fileName = ReportWorkerClient.PrintPageFileName;
        WriteEncodedPage(Path.Combine(outputDirectory, fileName), encoded, "print page");
        return new ReportWorkerResponse
        {
            Success = true,
            PageCount = count,
            Pages =
            [
                new ReportWorkerPageResult
                {
                    FileName = fileName,
                    Width = bitmap.Width,
                    Height = bitmap.Height,
                    EncodedBytes = encoded.Size,
                },
            ],
        };
    }

    private static FileStream OpenInputPdf(string path)
    {
        var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length is >= 1 and <= ReportWorkerLimits.MaxInputPdfBytes) return input;
        input.Dispose();
        throw new InvalidDataException("PDF exceeds the 64 MiB worker input limit.");
    }

    private static (int PageCount, (double WidthPoints, double HeightPoints)[] Sizes) InspectPdf(
        Stream input, int maximumPages, string operation)
    {
        if (!CanRender) throw new PlatformNotSupportedException();
        var count = Conversion.GetPageCount(input, leaveOpen: true);
        ReportWorkerLimits.ValidatePdfInspection(count, count, maximumPages, operation);
        input.Position = 0;
        var sizes = Conversion.GetPageSizes(input, leaveOpen: true)
            .Select(size => ((double)size.Width, (double)size.Height))
            .ToArray();
        ReportWorkerLimits.ValidatePdfInspection(count, sizes.Length, maximumPages, operation);
        return (count, sizes);
    }

    private static void WriteEncodedPage(string path, SKData encoded, string label)
    {
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var encodedStream = encoded.AsStream();
        encodedStream.CopyTo(output);
        if (output.Length != encoded.Size)
            throw new InvalidDataException($"Could not write a complete PDF {label}.");
    }

    private static void WriteResponse(string directory, ReportWorkerResponse response)
    {
        var path = Path.Combine(directory, ReportWorkerClient.ResponseFileName);
        using var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        JsonSerializer.Serialize(output, response, ReportWorkerJsonContext.Default.ReportWorkerResponse);
        if (output.Length > ReportWorkerLimits.MaxResponseBytes)
            throw new InvalidDataException("Report worker response exceeds its output limit.");
    }
}
