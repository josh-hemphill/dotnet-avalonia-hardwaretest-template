using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.Core.Spectra;
using HardwareTest.OpenTap.Host;
using HardwareTest.Tests.Fixtures;
using MiPdf;
using MiPdf.Text;
using Xunit;

namespace HardwareTest.Tests.Reporting;

public sealed class ProgramPlotRenderingTests
{
    [Fact]
    public async Task One_station_renders_zero_eight_and_a_station_limit_then_reuses_history()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var settings = new AppSettings { DataDirectory = temp.Path };
        using var reports = new TypstReportService(store, settings);
        var health = Program("health", "stationHealth", 0);
        var acceptance = Program("acceptance", "dut", 8);
        settings.ReportTypedPlotCap = 2;
        var capped = Program("limited", "dut", 8);
        foreach (var (run, expected) in new[] { (health, 0), (acceptance, 8), (capped, 2) })
        {
            await store.SaveAsync(run);
            var artifact = Assert.Single(await reports.GenerateReportsAsync(run, [ReportKinds.Status]));
            Assert.Equal(expected, artifact.PlotPolicy!.TypedCap);
            var text = ReadText(File.ReadAllBytes(artifact.PdfPath));
            Assert.Contains($"Rendered {expected} of 8 eligible plots.", text);
            if (expected < 8)
            {
                Assert.Contains($"{8 - expected} omitted by the plot cap.", text);
                Assert.Contains("capture-7", text);
            }
            else
            {
                Assert.DoesNotContain("omitted by the plot cap.", text);
            }
        }

        settings.EmbedPlotsInReport = false;
        settings.ReportLogFrequency = false;
        var reopened = (await store.LoadAsync(acceptance.RunId))!;
        var regenerated = await reports.GenerateReportsAsync(reopened, [ReportKinds.Status, ReportKinds.Certification]);
        foreach (var report in regenerated)
        {
            Assert.Equal(new ReportPlotPolicy(true, 8, true, true), report.PlotPolicy);
            Assert.Contains("Rendered 8 of 8 eligible plots.", ReadText(File.ReadAllBytes(report.PdfPath)));
        }
        Assert.Contains("Rendered 8 of 8 eligible plots.", ReadText(await reports.CompileTemplateAsync(reopened)));
        reopened.Reports.Clear();
        reopened.InitialPlotPolicy = null;
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => reports.CompileTemplateAsync(reopened));

        TestRunRecord Program(string id, string kind, int cap)
        {
            var path = Path.Combine(temp.Path, id + ".TapPlan");
            File.WriteAllText(path, "<TestPlan/>");
            File.WriteAllText(Path.ChangeExtension(path, ".program.json"), $$"""
                {
                  "programKind":"{{kind}}",
                  "reportPlotPolicy":{"typedCap":{{cap}},"logFrequency":true,"prioritizeAcceptance":true}
                }
                """);
            var entry = ProgramCatalog.FromFile(path);
            return new TestRunRecord
            {
                PlanId = entry.Id,
                PlanName = "Synthetic " + entry.DisplayName,
                RunId = id,
                StartedAt = DateTimeOffset.UnixEpoch,
                CompletedAt = DateTimeOffset.UnixEpoch.AddSeconds(1),
                Result = RunResult.Passed,
                ExecutionScope = RunExecutionScopes.FullSuite,
                InitialPlotPolicy = ReportPlotPolicy.FromSettings(settings, entry.ReportPlotPolicy),
                Samples = [.. Enumerable.Range(0, 8).SelectMany(i => Enumerable.Range(0, 12)
                    .Select(j => Sample(i, 10 + (j * 90), -28 + (2 * Math.Sin(i + (j * 0.35))))))],
            };
        }
    }

    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    public async Task Older_working_revisions_retain_distinct_policies_by_kind(int version)
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = new TestRunRecord
        {
            RunId = "previous",
            SchemaVersion = version,
            Reports =
            [
                new() { Kind = "STATUS", PdfPath = "previous.pdf", PlotPolicy = new(false, 0, false, false) },
                new() { Kind = "certification", PdfPath = "other.pdf", PlotPolicy = new(true, 8, true, true) },
            ],
        };
        await store.SaveAsync(run);
        using var service = new TypstReportService(store, new AppSettings { ReportTypedPlotCap = 2 });
        var generated = await service.GenerateReportsAsync(run, ["status", "certification"]);
        Assert.Equal(new ReportPlotPolicy(false, 0, false, false), generated[0].PlotPolicy);
        Assert.Equal(new ReportPlotPolicy(true, 8, true, true), generated[1].PlotPolicy);
        Assert.Equal(version, (await store.LoadAsync(run.RunId))!.SchemaVersion);
    }

    [Fact]
    public async Task Suite_aggregate_keeps_its_own_cap_and_retained_members_keep_their_policies()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var suites = new FileSuiteRunStore(store, temp.RunsDirectory);
        var settings = new AppSettings { ReportTypedPlotCap = 3 };
        using var service = new TypstReportService(store, settings, suites);
        var child = new TestRunRecord { RunId = "child", InitialPlotPolicy = new(true, 8, true, false) };
        var suite = new SuiteRunRecord { SuiteRunId = "aggregate", PlanRuns = [child] };
        _ = await service.GenerateSuitePdfAsync(suite);
        settings.ReportTypedPlotCap = 0;
        _ = await service.GenerateSuitePdfAsync(suite);
        Assert.Equal(3, Assert.Single((await store.LoadAsync("aggregate"))!.Reports).PlotPolicy?.TypedCap);
        Directory.Delete(store.GetRunDirectory(child.RunId), true);
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveAsync(new() { RunId = "child" }));
        await store.SaveAsync(child);
        Assert.Equal(8, (await store.LoadAsync("child"))!.InitialPlotPolicy?.TypedCap);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Retained_diagnostic_preview_preserves_plot_settings_selection_and_execution_mode(bool scripted)
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory, scriptedRuns: scripted);
        var suites = new FileSuiteRunStore(store, temp.RunsDirectory);
        var policy = new ReportPlotPolicy(true, 8, true, false);
        var selection = new RunSelectionEvidence("", "", new string('a', 64), "-meter",
            RunExecutionScopes.DiagnosticSelection, null, null, true);
        var simulation = new RunSimulationEvidence("native-gpib", "digest", "training");
        var child = new TestRunRecord
        {
            RunId = "child",
            Result = RunResult.Passed,
            InitialPlotPolicy = policy,
            ExecutionScope = selection.ExecutionScope,
            Selection = selection,
            Simulation = scripted ? simulation : null,
        };
        await suites.SaveAsync(new SuiteRunRecord { SuiteRunId = "batch", PlanRuns = [child] });
        Directory.Delete(store.GetRunDirectory(child.RunId), recursive: true);

        using var service = new TypstReportService(store, new AppSettings { ReportTypedPlotCap = 0 }, suites);
        Assert.NotEmpty(await service.CompileTemplateAsync(child));
        child.InitialPlotPolicy = ReportPlotPolicy.Default;
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => service.CompileTemplateAsync(child));
        child.InitialPlotPolicy = policy;
        child.Simulation = scripted ? null : simulation;
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => service.CompileTemplateAsync(child));
        child.Simulation = scripted ? simulation : null;
        await store.SaveAsync(child);

        var artifact = Assert.Single(await service.GenerateReportsAsync(child, [ReportKinds.Status]));
        Assert.Equal(policy, artifact.PlotPolicy);
        var saved = Assert.IsType<TestRunRecord>(await store.LoadAsync(child.RunId));
        Assert.Equal(selection, saved.Selection);
        Assert.Equal(child.Simulation, saved.Simulation);
        Assert.Equal(policy, saved.InitialPlotPolicy);
        Assert.NotEmpty(await service.CompileTemplateAsync(saved));
        saved.InitialPlotPolicy = null;
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => service.CompileTemplateAsync(saved));
        saved.InitialPlotPolicy = policy;
        saved.Simulation = scripted ? null : simulation;
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => service.CompileTemplateAsync(saved));
        var first = Assert.Single(await store.ListAsync());
        Assert.Same(first, Assert.Single(await store.ListAsync()));
        Assert.Equal(child.ExecutionScopeText, first.ExecutionScopeText);
        Assert.Empty(await new FileRunStore(temp.RunsDirectory, scriptedRuns: !scripted).ListAsync());
    }

    [Fact]
    public async Task Diagnostic_batch_rejects_a_late_disallowed_kind_before_creating_the_directory()
    {
        using var temp = new TempDataDirectory();
        var run = new TestRunRecord { RunId = "diagnostic", ExecutionScope = RunExecutionScopes.DiagnosticSelection };
        using var service = new TypstReportService(new FileRunStore(temp.RunsDirectory), new AppSettings());
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => service.GenerateReportsAsync(run, ["status", "certification"]));
        Assert.False(Directory.Exists(Path.Combine(temp.RunsDirectory, run.RunId)));
    }

    [Theory]
    [InlineData("Pass", "PASS")]
    [InlineData("Fail", "FAIL")]
    [InlineData("Error", null)]
    [InlineData("missing", null)]
    [InlineData("unknown", null)]
    [InlineData("duplicate", null)]
    [InlineData("revision", null)]
    [InlineData("ambiguous", null)]
    [InlineData("default", null)]
    public async Task Stored_plot_badges_describe_only_the_exact_evaluation(string scenario, string? expected)
    {
        using var temp = new TempDataDirectory();
        var run = Sweep(scenario == "Fail", scenario is "Pass" or "Fail" ? 1001 : 11);
        var evaluation = Assert.Single(run.SpectrumEnvelopeResults);
        Assert.Equal(scenario == "Fail" ? "Fail" : "Pass", evaluation.Verdict);
        run.SpectrumEnvelopeResults = scenario switch
        {
            "missing" => [evaluation with { CaptureId = "other" }],
            "duplicate" => [evaluation, evaluation],
            "revision" => [evaluation with { Revision = 3 }],
            "Error" or "unknown" => [evaluation with { Verdict = scenario }],
            _ => [evaluation],
        };
        if (scenario == "ambiguous") run.SpectrumEnvelopes = [run.SpectrumEnvelopes[0], run.SpectrumEnvelopes[0]];
        var directory = Directory.CreateDirectory(Path.Combine(temp.Path, "reports"));
        var call = scenario == "default" ? "#stored-plot(run, capture)"
            : """#stored-plot(run, capture, log-frequency: true, y-label: "Amplitude", show-verdict: true)""";
        File.WriteAllText(Path.Combine(directory.FullName, "custom.typ"), """
            #import "lib/plot/capture-projection.typ": capture-groups, project-plot
            #import "lib/plot/stored-capture.typ": stored-plot
            #let run = json("run.json")
            #let capture = project-plot(capture-groups(run).first())
            """ + "\n" + call);
        using var reports = new TypstReportService(new FileRunStore(temp.RunsDirectory),
            new AppSettings { DataDirectory = temp.Path, ReportTemplateName = "custom.typ" });
        var text = ReadText(await reports.CompileTemplateAsync(run));
        Assert.Contains(scenario == "default" ? "Value (dBm)" : "Amplitude (dBm)", text);
        Assert.Equal(expected == "PASS", text.Contains("PASS", StringComparison.Ordinal));
        Assert.Equal(expected == "FAIL", text.Contains("FAIL", StringComparison.Ordinal));
        var matched = expected is not null || scenario == "default";
        Assert.Equal(matched, text.Contains("Envelope sweep revision 2", StringComparison.Ordinal));
        Assert.Equal(!matched, text.Contains("Golden nominal unavailable", StringComparison.Ordinal));
    }

    private static TestRunRecord Sweep(bool fail, int count)
    {
        var profile = new SpectrumEnvelope("sweep", 2, "response-0", "dBm", "fixture", DateTimeOffset.UnixEpoch,
            "Synthetic response", [new(10, -30, -33, -27), new(10010, -26, -29, -23)],
            [new("span", 10, 10010, 3, 1001)]);
        var samples = Enumerable.Range(0, count).Select(i =>
        {
            var fraction = (double)i / (count - 1);
            var ripple = (1.4 * Math.Sin(22 * fraction)) + (0.45 * Math.Cos(67 * fraction));
            var excursion = fail ? 6 * Math.Exp(-Math.Pow((fraction - 0.35) * 44, 2)) : 0;
            return Sample(0, 10 + (10000 * fraction), -30 + (4 * fraction) + ripple + excursion);
        }).ToList();
        return new TestRunRecord
        {
            RunId = "sample-sweep",
            PlanId = "fixture",
            Samples = samples,
            SpectrumEnvelopes = [new("fixture", profile, "synthetic", DateTimeOffset.UnixEpoch)],
            SpectrumEnvelopeResults = [SpectrumEnvelopeEvaluator.Evaluate(profile, samples)],
        };
    }

    private static StoredSample Sample(int index, double hz, double value) => new()
    {
        StepRunId = Guid.Parse("00000000-0000-0000-0000-000000000001"),
        CaptureId = $"capture-{index}",
        Channel = $"response-{index}",
        IsCapture = true,
        Unit = "dBm",
        CaptureCoordinate = hz,
        CaptureCoordinateBasis = "PointSamples",
        CaptureCoordinateUnit = "Hz",
        Value = value,
        Timestamp = DateTimeOffset.UnixEpoch,
    };

    private static string ReadText(byte[] bytes)
    {
        using var pdf = PdfDocument.Open(bytes);
        return PdfTextExtractor.ExtractText(pdf);
    }
}
