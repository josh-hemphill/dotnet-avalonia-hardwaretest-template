using System.Runtime.Versioning;
using HardwareTest.Reporting.Pdf;
using SkiaSharp;

namespace HardwareTest.Reporting.NativePrinting;

[SupportedOSPlatform("windows")]
public sealed class PdfPrintRenderer : IPdfPrintRenderer
{
    public IPdfPrintDocument Open(string pdfPath, CancellationToken cancellationToken = default)
        => new Document(pdfPath, cancellationToken);

    private sealed class Document : IPdfPrintDocument
    {
        private readonly string _path;
        public IReadOnlyList<PdfPageSize> PageSizes { get; }
        public Document(string path, CancellationToken cancellationToken)
        {
            _path = path;
            PageSizes = ReportWorkerClient.InspectPdf(path, cancellationToken)
                .Select(size => new PdfPageSize(size.WidthPoints, size.HeightPoints))
                .ToArray();
        }
        public IPrintPage RenderPage(int zeroBasedPage, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var expected = PrintGeometry.ValidateRasterSize(PageSizes[zeroBasedPage]);
            var rendered = ReportWorkerClient.RenderPrintPage(_path, zeroBasedPage, cancellationToken);
            var validated = ReportPngValidator.Validate(
                rendered.PngBytes, rendered.Width, rendered.Height, ReportWorkerLimits.MaxEncodedPrintBytes);
            if (validated.Pixels != checked((long)expected.Width * expected.Height))
                throw new InvalidDataException("The report worker PNG does not match the validated print geometry.");
            var reservation = ReportDecodedImageBudget.Reserve(validated.Pixels, validated.DecodedBytes);
            SKBitmap? bitmap = null;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                bitmap = SKBitmap.Decode(rendered.PngBytes)
                    ?? throw new InvalidDataException("Could not decode the bounded print page.");
                if (bitmap.Width != expected.Width || bitmap.Height != expected.Height
                    || bitmap.Width != rendered.Width || bitmap.Height != rendered.Height
                    || (long)bitmap.Width * bitmap.Height > PrintGeometry.MaxPixels)
                    throw new InvalidDataException("The report worker returned invalid print page dimensions.");
                if (bitmap.ColorType != SKColorType.Bgra8888 || bitmap.GetPixels() == 0
                    || (long)bitmap.RowBytes != checked((long)bitmap.Width * 4))
                    throw new InvalidDataException("The report worker did not return a tightly packed BGRA print bitmap.");
                cancellationToken.ThrowIfCancellationRequested();
                return new Page(bitmap, reservation);
            }
            catch
            {
                bitmap?.Dispose();
                reservation.Dispose();
                throw;
            }
        }
        public void Dispose() { }
    }
    private sealed class Page(SKBitmap bitmap, IDisposable reservation) : IPrintPage
    {
        public int Width => bitmap.Width;
        public int Height => bitmap.Height;
        public int Stride => bitmap.RowBytes;
        public nint Pixels => bitmap.GetPixels();
        public void Dispose()
        {
            bitmap.Dispose();
            reservation.Dispose();
        }
    }
}
