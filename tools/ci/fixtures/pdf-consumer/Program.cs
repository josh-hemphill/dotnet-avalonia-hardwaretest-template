using HardwareTest.Reporting.Pdf;

var figure = new WaveformFigure("Voltage sweep", "Frequency", "Hz", "V", "Fixture", false, true,
    [new WaveformFigureTrace("Measured", "Fixture A", [new(1, 2), new(2, 3)])],
    Lower: [new(1, 1), new(2, 1)], Upper: [new(1, 4), new(2, 4)]);
byte[] pdf;
try
{
    pdf = await figure.CompilePdfAsync(dataDirectory: null);
}
catch (FileNotFoundException error) when (error.Message.Contains("dedicated report worker", StringComparison.Ordinal))
{
    // Report the expected missing-worker failure as a process exit, including on Unix.
    Console.Error.WriteLine(error.Message);
    Environment.ExitCode = 1;
    return;
}
if (!pdf.AsSpan().StartsWith("%PDF-"u8))
    throw new InvalidDataException("The NuGet package did not render a waveform PDF.");

Console.WriteLine($"Waveform PDF rendered from the installed NuGet package ({pdf.Length} bytes).");

var document = Path.GetTempFileName();
try
{
    File.WriteAllBytes(document, pdf);
    var geometry = ReportWorkerClient.InspectPdf(document);
    var preview = ReportWorkerClient.RenderPreview(document);
    var print = ReportWorkerClient.RenderPrintPage(document, 0);
    if (geometry.Count != 1 || preview.Count != 1 || preview[0].PngBytes.Length == 0 || print.PngBytes.Length == 0)
        throw new InvalidDataException("Expected one preview and one printable page.");
    Console.WriteLine($"Installed worker rendered preview and print ({preview[0].PngBytes.Length}, {print.PngBytes.Length} bytes).");
}
finally { File.Delete(document); }

var workerName = OperatingSystem.IsWindows()
    ? ReportWorkerClient.ExecutableName + ".exe"
    : ReportWorkerClient.ExecutableName;
var worker = Path.Combine(
    AppContext.BaseDirectory, "report-worker", System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier, workerName);
if (!File.Exists(worker))
    throw new FileNotFoundException("The NuGet package did not publish its dedicated report worker.", worker);
var openTapIgnore = Path.Combine(Path.GetDirectoryName(worker)!, ".OpenTapIgnore");
if (!File.Exists(openTapIgnore))
    throw new FileNotFoundException("The dedicated report worker runtime is not excluded from OpenTAP discovery.", openTapIgnore);

var sentinel = Environment.GetEnvironmentVariable("HARDWARETEST_REPORT_SENTINEL");
if (!string.IsNullOrWhiteSpace(sentinel))
{
    if (!Path.IsPathFullyQualified(sentinel) || !File.Exists(sentinel) || new FileInfo(sentinel).Length == 0)
        throw new InvalidDataException("Expected a non-empty fixture file outside the worker staging directory.");

    using var renderer = new TypstPdfRenderer();
    var files = new Dictionary<string, byte[]>();
    var control = renderer.Compile(new TypstReportAssets("#assert(read(\"control.txt\") == \"available\")\nOK", files),
        textFiles: new Dictionary<string, string> { ["control.txt"] = "available" });
    if (!control.AsSpan().StartsWith("%PDF-"u8))
        throw new InvalidDataException("A staged virtual file could not be read.");
    Console.WriteLine("The packaged worker read the staged control file.");

    var path = sentinel.Replace('\\', '/').Replace("\"", "\\\"", StringComparison.Ordinal);
    try
    {
        _ = renderer.Compile(new TypstReportAssets($"#read(\"{path}\")", files));
    }
    catch (InvalidOperationException error) when (
        error.Message.StartsWith("Typst compilation failed: main.typ:1:7: error: file not found (searched at ", StringComparison.Ordinal)
        && error.Message.TrimEnd().Replace('\\', '/').EndsWith("/" + Path.GetFileName(sentinel) + ")", StringComparison.Ordinal))
    {
        Console.WriteLine($"The packaged worker denied the out-of-stage sentinel. Typst file not found for {Path.GetFileName(sentinel)}.");
        return;
    }
    throw new InvalidOperationException("The sandboxed report worker read an out-of-stage sentinel.");
}
