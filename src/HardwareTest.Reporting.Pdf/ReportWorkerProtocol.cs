using System.Text;
using System.Text.Json.Serialization;

namespace HardwareTest.Reporting.Pdf;

/// Resource limits shared by the report worker, its launcher, and static regression tests.
public static class ReportWorkerLimits
{
    public const int PreviewDpi = 144;
    public const int PrintDpi = 300;
    public const int MaxPreviewPages = 10;
    public const int MaxDocumentPages = 500;
    public const int MaxCompiledPages = 100;
    public const long MaxPagePixels = 16_000_000;
    public const long MaxPrintPixels = 64_000_000;
    public const long MaxPreviewPixels = 32_000_000;
    public const long MaxInputPdfBytes = 64L * 1024 * 1024;
    public const long MaxCompiledPdfBytes = 32L * 1024 * 1024;
    public const long MaxEncodedPreviewBytes = 64L * 1024 * 1024;
    public const long MaxEncodedPrintBytes = 256L * 1024 * 1024;
    public const long MaxLiveDecodedPixels = 64_000_000;
    public const long MaxLiveDecodedBytes = MaxLiveDecodedPixels * 4;
    public const long MaxCompileInputBytes = 64L * 1024 * 1024;
    public const long MaxRequestBytes = 96L * 1024 * 1024;
    public const long MaxWorkerMemoryBytes = 768L * 1024 * 1024;
    public const long MaxWorkerAddressSpaceBytes = 3L * 1024 * 1024 * 1024;
    public static TimeSpan MaxCpuTime { get; } = TimeSpan.FromSeconds(15);
    public static TimeSpan MaxWallTime { get; } = TimeSpan.FromSeconds(30);
    public const long WorkerGcHeapBytes = 256L * 1024 * 1024;
    public const long WorkerGcRegionRangeBytes = 512L * 1024 * 1024;
    public const int WorkerProcessorCount = 2;
    public const int WorkerMallocArenaCount = 2;

    internal const int MaxAssetFiles = 1024;
    internal const int MaxNamedInputs = 256;
    internal const int MaxTextFiles = 32;
    internal const int MaxResponseBytes = 64 * 1024;
    internal const int MaxDiagnosticCharacters = 4096;

    public static (int Width, int Height, long Pixels) ValidatePageGeometry(double widthPoints, double heightPoints)
    {
        var width = Math.Ceiling(widthPoints * PreviewDpi / 72d);
        var height = Math.Ceiling(heightPoints * PreviewDpi / 72d);
        if (!double.IsFinite(width) || !double.IsFinite(height) || width < 1 || height < 1
            || width > int.MaxValue || height > int.MaxValue || width * height > MaxPagePixels)
        {
            throw new InvalidDataException(
                $"PDF page exceeds the {MaxPagePixels:N0} pixel preview limit at {PreviewDpi} dpi.");
        }

        return ((int)width, (int)height, checked((long)width * (long)height));
    }

    public static (int Width, int Height, long Pixels) ValidatePrintGeometry(double widthPoints, double heightPoints)
    {
        var width = Math.Ceiling(widthPoints * PrintDpi / 72d);
        var height = Math.Ceiling(heightPoints * PrintDpi / 72d);
        if (!double.IsFinite(width) || !double.IsFinite(height) || width < 1 || height < 1
            || width > int.MaxValue || height > int.MaxValue || width * height > MaxPrintPixels)
        {
            throw new InvalidDataException(
                $"PDF page exceeds the {MaxPrintPixels:N0} pixel printing limit at {PrintDpi} dpi.");
        }
        return ((int)width, (int)height, checked((long)width * (long)height));
    }

    public static long ValidatePreviewGeometry(IEnumerable<(double WidthPoints, double HeightPoints)> pages)
    {
        long aggregate = 0;
        var count = 0;
        foreach (var (width, height) in pages)
        {
            if (++count > MaxPreviewPages)
                throw new InvalidDataException($"PDF preview is limited to {MaxPreviewPages} pages.");
            var geometry = ValidatePageGeometry(width, height);
            aggregate = checked(aggregate + geometry.Pixels);
            if (aggregate > MaxPreviewPixels)
                throw new InvalidDataException($"PDF preview exceeds the {MaxPreviewPixels:N0} aggregate pixel limit.");
        }

        if (count == 0) throw new InvalidDataException("The PDF has no previewable pages.");
        return aggregate;
    }

    internal static long ValidateRenderedPage(int width, int height, long aggregate)
    {
        if (width < 1 || height < 1 || (long)width * height > MaxPagePixels)
            throw new InvalidDataException("Rendered PDF page exceeds the preview pixel limit.");
        aggregate = checked(aggregate + (long)width * height);
        if (aggregate > MaxPreviewPixels)
            throw new InvalidDataException("Rendered PDF preview exceeds the aggregate pixel limit.");
        return aggregate;
    }

    internal static void ValidateRenderedPrintPage(int width, int height)
    {
        if (width < 1 || height < 1 || (long)width * height > MaxPrintPixels)
            throw new InvalidDataException("Rendered PDF page exceeds the printing pixel limit.");
    }

    public static long DecodedBytes(int width, int height, int bytesPerPixel = 4)
    {
        if (width < 1 || height < 1 || bytesPerPixel < 1)
            throw new InvalidDataException("Decoded image dimensions are invalid.");
        var stride = checked((long)width * bytesPerPixel);
        return checked(stride * height);
    }

    internal static void ValidateCompileRequest(ReportWorkerRequest request)
    {
        if (!string.Equals(request.Operation, ReportWorkerOperations.Compile, StringComparison.Ordinal))
            throw new InvalidDataException("Invalid report compilation request.");
        if (request.Template is null) throw new InvalidDataException("The report compilation request has no template.");
        if (request.Libraries.Count > MaxAssetFiles || request.Inputs.Count > MaxNamedInputs
            || request.TextFiles.Count > MaxTextFiles)
            throw new InvalidDataException("The report compilation request contains too many assets or inputs.");

        var size = AddSize(0, Encoding.UTF8.GetByteCount(request.Template));
        foreach (var (path, bytes) in request.Libraries)
        {
            if (!IsLibraryPath(path)) throw new InvalidDataException($"Invalid worker library path '{path}'.");
            size = AddSize(size, Encoding.UTF8.GetByteCount(path));
            size = AddSize(size, bytes.LongLength);
        }
        foreach (var (name, value) in request.Inputs)
        {
            size = AddSize(size, Encoding.UTF8.GetByteCount(name));
            size = AddSize(size, Encoding.UTF8.GetByteCount(value));
        }
        foreach (var (path, content) in request.TextFiles)
        {
            if (!IsVirtualFilePath(path)) throw new InvalidDataException($"Invalid worker virtual file path '{path}'.");
            size = AddSize(size, Encoding.UTF8.GetByteCount(path));
            size = AddSize(size, Encoding.UTF8.GetByteCount(content));
        }
    }

    internal static void ValidatePdfInspection(int pageCount, int inspectedCount, int maximum, string operation)
    {
        if (pageCount < 1) throw new InvalidDataException($"The {operation} PDF has no pages.");
        if (pageCount > maximum)
            throw new InvalidDataException($"The {operation} PDF exceeds the {maximum} page limit.");
        if (inspectedCount != pageCount)
            throw new InvalidDataException($"Could not inspect every {operation} PDF page.");
    }

    private static long AddSize(long current, long added)
    {
        var total = checked(current + added);
        if (total > MaxCompileInputBytes)
            throw new InvalidDataException("Typst compilation inputs exceed the 64 MiB worker limit.");
        return total;
    }

    private static bool IsLibraryPath(string path)
        => path.StartsWith("lib/", StringComparison.Ordinal) && IsVirtualFilePath(path);

    private static bool IsVirtualFilePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 240 || path[0] == '/' || path.Contains('\\')) return false;
        var segments = path.Split('/');
        return segments.All(segment => segment.Length > 0 && segment is not ("." or ".."));
    }
}

/// Reserves process-wide decoded image memory before a native or managed decoder is entered.
public static class ReportDecodedImageBudget
{
    private static readonly object Gate = new();
    private static long livePixels;
    private static long liveBytes;
    private static long previewPixels;

    public static bool CanReservePreview(long pixels, long bytes)
    {
        lock (Gate)
            return pixels <= ReportWorkerLimits.MaxPreviewPixels - previewPixels && CanReserve(pixels, bytes);
    }

    public static IDisposable ReservePreview(long pixels, long bytes)
    {
        lock (Gate)
        {
            if (!CanReservePreview(pixels, bytes))
                throw new InvalidDataException("Decoded previews exceed the live preview limit.");
            var reservation = Reserve(pixels, bytes);
            previewPixels += pixels;
            return new PreviewReservation(reservation, pixels);
        }
    }

    private sealed class PreviewReservation(IDisposable underlying, long pixels) : IDisposable
    {
        private bool disposed;
        public void Dispose()
        {
            lock (Gate)
            {
                if (disposed) return;
                disposed = true;
                underlying.Dispose();
                previewPixels -= pixels;
            }
        }
    }

    public static IDisposable Reserve(long pixels, long bytes)
    {
        if (pixels < 1 || bytes < 1)
            throw new InvalidDataException("Decoded image reservation is invalid.");
        lock (Gate)
        {
            var nextPixels = checked(livePixels + pixels);
            var nextBytes = checked(liveBytes + bytes);
            if (nextPixels > ReportWorkerLimits.MaxLiveDecodedPixels
                || nextBytes > ReportWorkerLimits.MaxLiveDecodedBytes)
            {
                throw new InvalidDataException("Decoded report images exceed the live memory limit.");
            }
            livePixels = nextPixels;
            liveBytes = nextBytes;
        }
        return new Reservation(pixels, bytes);
    }

    public static bool CanReserve(long pixels, long bytes)
    {
        if (pixels < 1 || bytes < 1) return false;
        lock (Gate)
        {
            try
            {
                return checked(livePixels + pixels) <= ReportWorkerLimits.MaxLiveDecodedPixels
                    && checked(liveBytes + bytes) <= ReportWorkerLimits.MaxLiveDecodedBytes;
            }
            catch (OverflowException)
            {
                return false;
            }
        }
    }

    internal static (long Pixels, long Bytes) Current
    {
        get { lock (Gate) return (livePixels, liveBytes); }
    }

    private sealed class Reservation(long pixels, long bytes) : IDisposable
    {
        private int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            lock (Gate)
            {
                livePixels -= pixels;
                liveBytes -= bytes;
                if (livePixels < 0 || liveBytes < 0)
                    throw new InvalidOperationException("Decoded image reservations became unbalanced.");
            }
        }
    }
}

public sealed record ReportPreviewPage(byte[] PngBytes, int Width, int Height);

internal static class ReportWorkerOperations
{
    public const string Compile = "compile";
    public const string Preview = "preview";
    public const string InspectPdf = "inspectPdf";
    public const string PrintPage = "printPage";
}

internal sealed class ReportWorkerRequest
{
    public string Operation { get; set; } = string.Empty;
    public string? Template { get; set; }
    public Dictionary<string, byte[]> Libraries { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> Inputs { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> TextFiles { get; set; } = new(StringComparer.Ordinal);
    public int PageIndex { get; set; } = -1;
}

internal sealed class ReportWorkerResponse
{
    public bool Success { get; set; }
    public string? ErrorKind { get; set; }
    public string? Error { get; set; }
    public int PageCount { get; set; }
    public List<ReportWorkerPageResult> Pages { get; set; } = [];
    public List<ReportWorkerPageSize> PageSizes { get; set; } = [];
}

internal sealed class ReportWorkerPageSize
{
    public double WidthPoints { get; set; }
    public double HeightPoints { get; set; }
}

internal sealed class ReportWorkerPageResult
{
    public string FileName { get; set; } = string.Empty;
    public int Width { get; set; }
    public int Height { get; set; }
    public long EncodedBytes { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ReportWorkerRequest))]
[JsonSerializable(typeof(ReportWorkerResponse))]
internal sealed partial class ReportWorkerJsonContext : JsonSerializerContext;
