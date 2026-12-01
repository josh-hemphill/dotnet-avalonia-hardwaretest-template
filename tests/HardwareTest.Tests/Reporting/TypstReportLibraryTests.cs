using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.Tests.Fixtures;
using MiPdf;
using MiPdf.Text;
using Xunit;

namespace HardwareTest.Tests.Reporting;

public sealed class TypstReportLibraryTests
{
    [Fact]
    public async Task Station_libraries_keep_relative_imports_and_are_reloaded_between_compiles()
    {
        using var temp = new TempDataDirectory();
        _ = Write(temp, "custom.typ", """
            #import "lib/station/entry.typ": source
            #let run = json("run.json")
            #assert(run.at("runId") == sys.inputs.runId)
            #assert(run.at("samples").first().value == 1.25)
            #source
            #image("lib/calibration/scale.svg", width: 20pt)
            """);
        _ = Write(temp, "lib/station/entry.typ", """
            #import "../calibration/value.typ" as calibration
            #import "run/value.typ" as analysis
            #let source = [#calibration.source / #analysis.source / #json("../calibration/station.json").revision]
            """);
        var calibration = Write(temp, "lib/calibration/value.typ", "#let source = [Calibration module]");
        _ = Write(temp, "lib/station/run/value.typ", "#let source = [Analysis module]");
        _ = Write(temp, "lib/calibration/station.json", """{"revision":"Station revision 7"}""");
        _ = Write(temp, "lib/calibration/scale.svg", """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 4 4"><path d="M0 4L4 0" stroke="black"/></svg>""");
        using var reports = Service(temp);
        var run = Run();

        var text = ReadText(await reports.CompileTemplateAsync(run));
        Assert.Contains("Calibration module / Analysis module / Station revision 7", text, StringComparison.Ordinal);

        File.Delete(calibration);
        var missing = await Assert.ThrowsAsync<InvalidOperationException>(() => reports.CompileTemplateAsync(run));
        Assert.Contains("calibration/value.typ", missing.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Station_override_uses_the_exact_bundle_path_and_preserves_legacy_flat_helper()
    {
        using var temp = new TempDataDirectory();
        _ = Write(temp, "custom.typ", """
            #import "lib/plot/axes.typ": station-name
            #import "lib/sample-chart.typ": legacy-name
            #assert(read("lib/scientific-plot.typ").contains("scientific-plot"))
            #station-name / #legacy-name
            """);
        _ = Write(temp, "sample-chart.typ", "#let legacy-name = [Flat helper]");
        _ = Write(temp, "lib/plot/axes.typ", "#let station-name = [Nested override]");
        _ = Write(temp, "lib/station/axes.typ", "#let station-name = [Wrong path]");
        using var reports = Service(temp);
        var run = Run();
        var text = ReadText(await reports.CompileTemplateAsync(run));
        Assert.Contains("Nested override / Flat helper", text, StringComparison.Ordinal);

        _ = Write(temp, "lib/sample-chart.typ", "#let legacy-name = [Folder helper]");
        text = ReadText(await reports.CompileTemplateAsync(run));
        Assert.Contains("Nested override / Folder helper", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Scientific_plot_scales_numeric_coordinates_and_renders_both_print_palettes()
    {
        using var temp = new TempDataDirectory();
        _ = Write(temp, "custom.typ", """
            #import "lib/scientific-plot.typ": scientific-plot, plot-axis, plot-trace, plot-callout, plot-mask
            #import "lib/plot/axes.typ": resolve-axis
            #set page(width: 480pt, height: 630pt, margin: 30pt)
            #let model = resolve-axis(plot-axis(label: "Time", unit: "s", domain: (0, 0.01), major: (0, 0.002, 0.01), minor: 1), (), 4)
            #assert(calc.abs((model.position)(0.002) - 0.2) < 1e-12 and model.label == "Time (ms)")
            #assert(model.majors.map(tick => tick.last()) == ("0", "2", "10"))
            #assert(model.minors.len() == 2)
            #let model = resolve-axis(plot-axis(scale: "log", unit: "Hz", domain: (100, 100000)), (), 7)
            #assert(calc.abs((model.position)(1000) - 1/3) < 1e-12 and not (model.valid)(0))
            #assert(model.majors.map(tick => tick.last()) == ("100", "1k", "10k", "100k"))
            #assert(model.minors.len() == 24)
            #scientific-plot((
              plot-trace(((-0.001, 0.002), (0.002, 0.001), none, (0.006, 0.004), (0.012, 0.003)), name: "Measured", marker: "diamond"),
              plot-trace(((0, 0.002), (0.01, 0.003)), name: "Golden", pattern: "dash"),
            ), x: plot-axis(label: "Time", unit: "s", domain: (0, 0.01)), y: plot-axis(label: "Voltage", unit: "V"),
              lower: 0.001, upper: ((0, 0.002), none, (0.005, 0.0034), (0.01, 0.0032)),
              masks: (plot-mask((0.004, 0.007), (0.0012, 0.0018)),),
              callouts: (plot-callout(0.006, 0.004, [Pulse peak]),), width: 390pt, height: 120pt,
              caption: [Measured response], traceability: [Run 72 · capture 19],
            )
            #scientific-plot((plot-trace(((100, 0.001), (1000, 0), (10000, 0.01), (100000, 0.1)), name: "Sweep"),),
              x: plot-axis(label: "Frequency", unit: "Hz", scale: "log", domain: (100, 100000)),
              y: plot-axis(label: "Current", unit: "A", scale: "log", domain: (0.001, 0.1)),
              width: 350pt, height: 100pt, palette: "limited",
            )
            """);
        using var reports = Service(temp);
        var text = ReadText(await reports.CompileTemplateAsync(Run()));
        foreach (var label in new[] { "Time (ms)", "Voltage (mV)", "Frequency (Hz)", "Current (A)", "1k", "100k",
            "Measured", "Golden", "Lower limit", "Upper limit", "Out of spec", "Pulse peak", "Measured response", "Run 72" })
        {
            Assert.Contains(label, text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Built_in_report_preserves_capture_attempts_and_original_axes()
    {
        using var temp = new TempDataDirectory();
        var run = Run();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        run.Samples =
        [
            Capture(first, 0, 0), Capture(first, 4, 2), Capture(first, 8, 18),
            Capture(second, 0, null), Capture(second, 9, null),
        ];
        // Assert the source projection as well as the rendered report text.
        _ = Write(temp, "custom.typ", """
            #import "lib/sample-chart.typ": plotted-series
            #let traces = plotted-series(json("run.json"))
            #assert(traces.len() == 2)
            #assert(traces.first().points.map(point => point.first()) == (0, 0.002, 0.018))
            #assert(traces.first().upper == ((0, 1.5), (0.002, 1.5), (0.018, 1.5)))
            #assert(traces.last().points.map(point => point.first()) == (0, 9))
            Projection verified
            """);
        using var custom = Service(temp);
        Assert.Contains("Projection verified", ReadText(await custom.CompileTemplateAsync(run)), StringComparison.Ordinal);
        using var reports = new TypstReportService(new FileRunStore(temp.RunsDirectory), new AppSettings { EmbedPlotsInReport = true });
        var text = ReadText(await reports.CompileTemplateAsync(run));
        foreach (var label in new[] { "Elapsed time (ms)", "Sample index", "Upper limit", "Acquisition start", first.ToString(), second.ToString() })
        {
            Assert.Contains(label, text, StringComparison.Ordinal);
        }

        static StoredSample Capture(Guid execution, int index, double? elapsed)
        {
            return new()
            {
                Channel = "Response",
                StepPath = "Test/Differential",
                DisplayRole = "timeseries",
                Unit = "V",
                StepRunId = execution,
                SampleIndex = index,
                ElapsedMs = elapsed,
                CaptureCoordinateBasis = "Acquisition start",
                Value = 1.25,
                LimitHigh = 1.5,
                Timestamp = DateTimeOffset.UnixEpoch.AddSeconds(index),
            };
        }
    }

    private static TypstReportService Service(TempDataDirectory temp)
        => new(new FileRunStore(temp.RunsDirectory), new AppSettings { DataDirectory = temp.Path, ReportTemplateName = "custom.typ" });

    private static TestRunRecord Run() => new()
    {
        RunId = Guid.NewGuid().ToString("N"),
        PlanId = "fixture",
        PlanName = "Fixture",
        Result = RunResult.Passed,
        Samples = [new StoredSample { Channel = "Response", Value = 1.25 }],
    };

    private static string Write(TempDataDirectory temp, string relativePath, string content)
    {
        var path = Path.Combine(temp.Path, "reports", relativePath);
        _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private static string ReadText(byte[] bytes)
    {
        using var pdf = PdfDocument.Open(bytes);
        return PdfTextExtractor.ExtractText(pdf);
    }
}
