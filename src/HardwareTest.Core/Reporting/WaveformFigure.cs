using System.Text;
using System.Text.Json;
using HardwareTest.Core.Serialization;
using TypstInterop;

namespace HardwareTest.Core.Reporting;

public sealed record WaveformFigurePoint(double? X, double? Y);

public sealed record WaveformFigureTrace(string Label, string Source, WaveformFigurePoint[] Points);

/// A snapshot of an operator's saved waveform comparison for an inspection PDF.
public sealed record WaveformFigure(string Title, string XLabel, string? XUnit, string? YUnit, string? Basis,
    bool LogX, bool ShadeLimits, WaveformFigureTrace[] Traces, WaveformFigurePoint[]? Lower, WaveformFigurePoint[]? Upper)
{
    public Task<byte[]> CompilePdfAsync(string? dataDirectory, CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        var assets = TypstReportAssets.Load("waveform-figure.typ", dataDirectory, cancellationToken);
        var source = JsonSerializer.Serialize(this, AppJsonContext.Default.WaveformFigure);
        using var compiler = new TypstCompiler();
        var result = compiler.Compile(config => assets.RegisterLibraries(config.WithSource(assets.Template)
            .WithFile("waveform.json", source, Encoding.UTF8), cancellationToken));
        cancellationToken.ThrowIfCancellationRequested();
        if (!result.IsSuccess) throw new InvalidOperationException($"Waveform PDF compilation failed: {result.ErrorMessage}");
        return result.Output.ToArray();
    }, cancellationToken);
}
