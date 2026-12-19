namespace HardwareTest.Reporting.Pdf;

/// Renders a Typst template in the bounded, killable report worker.
public sealed class TypstPdfRenderer : IDisposable
{
    public byte[] Compile(
        TypstReportAssets assets,
        IReadOnlyDictionary<string, string>? inputs = null,
        IReadOnlyDictionary<string, string>? textFiles = null,
        CancellationToken cancellationToken = default)
        => ReportWorkerClient.Compile(assets, inputs, textFiles, cancellationToken);

    public void Dispose() { }
}
