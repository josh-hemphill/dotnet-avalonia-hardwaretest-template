using System.Text.Json;
using System.Text.Json.Serialization;

namespace HardwareTest.Reporting.Pdf;

public sealed record WaveformFigurePoint(double? X, double? Y);

public sealed record WaveformFigureTrace(string Label, string Source, WaveformFigurePoint[] Points);

/// A snapshot of an operator's saved waveform comparison for an inspection PDF.
public sealed record WaveformFigure(string Title, string XLabel, string? XUnit, string? YUnit, string? Basis,
    bool LogX, bool ShadeLimits, WaveformFigureTrace[] Traces, WaveformFigurePoint[]? Lower, WaveformFigurePoint[]? Upper)
{
    public Task<byte[]> CompilePdfAsync(string? dataDirectory, CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        var assets = TypstReportAssets.Load("waveform-figure.typ", dataDirectory, cancellationToken);
        var source = JsonSerializer.Serialize(this, PdfJsonContext.Default.WaveformFigure);
        using var renderer = new TypstPdfRenderer();
        return renderer.Compile(assets, textFiles: new Dictionary<string, string>
        {
            ["waveform.json"] = source,
        }, cancellationToken: cancellationToken);
    }, cancellationToken);
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(WaveformFigure))]
internal sealed partial class PdfJsonContext : JsonSerializerContext;
