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

    [Fact]
    public async Task A_skipped_placeholder_is_printed_but_never_consumes_the_stored_plot_limit()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var skipped = Sample(0, 50, 7654321);
        skipped.RowVerdict = "Skipped";
        skipped.SkipReason = "Missing adapter";
        skipped.MetricKey = "12.4";
        var run = new TestRunRecord
        {
            RunId = "mixed",
            Result = RunResult.Passed,
            ExecutionScope = RunExecutionScopes.FullSuite,
            InitialPlotPolicy = new(true, 1, true, false),
            Samples = [skipped, Sample(1, 20, -10), Sample(1, 80, -12),
                new() { MetricKey = "12.5", RowVerdict = "Pass", Value = 2 }],
        };
        await store.SaveAsync(run);
        using var service = new TypstReportService(store, new AppSettings { ReportTypedPlotCap = 0 });
        var saved = Assert.IsType<TestRunRecord>(await store.LoadAsync(run.RunId));
        Assert.Null(SamplePlotExporter.ExportChannelPng(saved, "12.4", temp.Path));
        var text = ReadText(await service.CompileReportAsync(saved, ReportKinds.Certification));
        Assert.Contains("Rendered 1 of 1 eligible plots.", text);
        Assert.Contains("Missing adapter", text);
        Assert.DoesNotContain("7654321", text);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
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
    public async Task Regeneration_uses_revision_order_and_ignores_missing_or_unrelated_history()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var settings = new AppSettings { ReportTypedPlotCap = 1 };
        using var reports = new TypstReportService(store, settings);
        var eight = new ReportPlotPolicy(true, 8, true, false);
        var disabled = new ReportPlotPolicy(false, 0, false, false);
        var run = HistoricalRun(7,
            HistoricalReport(2, eight),
            HistoricalReport(1, disabled),
            HistoricalReport(3, null),
            HistoricalReport(4, disabled, ReportKinds.Certification));
        await store.SaveAsync(run);
        var loaded = (await store.LoadAsync(run.RunId))!;
        Assert.Contains("Rendered 8 of 8 eligible plots.", ReadText(await reports.CompileTemplateAsync(loaded)));
        var artifacts = await reports.GenerateReportsAsync(loaded, [ReportKinds.Status, ReportKinds.Certification]);
        Assert.Equal(eight, artifacts[0].PlotPolicy);
        Assert.Equal(disabled, artifacts[1].PlotPolicy);
        Assert.Contains("Rendered 8 of 8 eligible plots.", ReadText(File.ReadAllBytes(artifacts[0].PdfPath)));
        Assert.Equal(4, loaded.Reports.Count(report => ReportArtifactRoles.IsIssued(report.Role)));
    }

    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    public async Task Missing_history_never_reenables_plots_at_a_disabled_station(int version)
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var settings = new AppSettings { EmbedPlotsInReport = false, ReportTypedPlotCap = 8 };
        using var reports = new TypstReportService(store, settings);
        var run = HistoricalRun(version, HistoricalReport(1, null));
        await store.SaveAsync(run);
        var loaded = (await store.LoadAsync(run.RunId))!;
        var artifact = Assert.Single(await reports.GenerateReportsAsync(loaded, [ReportKinds.Status]));
        Assert.Equal(ReportPlotPolicy.FromSettings(settings), artifact.PlotPolicy);
        settings.EmbedPlotsInReport = true;
        settings.ReportTypedPlotCap = 1;
        var reopened = (await store.LoadAsync(run.RunId))!;
        var regenerated = Assert.Single(await reports.GenerateReportsAsync(reopened, [ReportKinds.Status]));
        Assert.Equal(artifact.PlotPolicy, regenerated.PlotPolicy);
        Assert.Equal(version, reopened.SchemaVersion);
    }

    [Fact]
    public async Task Newer_disabled_policy_wins_even_when_an_older_revision_is_listed_last()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        using var reports = new TypstReportService(store, new AppSettings());
        var disabled = new ReportPlotPolicy(false, 0, false, false);
        var run = HistoricalRun(6, HistoricalReport(2, disabled), HistoricalReport(1, ReportPlotPolicy.Default));
        await store.SaveAsync(run);
        var artifact = Assert.Single(await reports.GenerateReportsAsync(run, [ReportKinds.Status]));
        Assert.Equal(disabled, artifact.PlotPolicy);
    }

    private static TestRunRecord HistoricalRun(int version, params RunReportArtifact[] reports) => new()
    {
        RunId = "historical",
        SchemaVersion = version,
        Reports = [.. reports],
        Samples = [.. Enumerable.Range(0, 8).SelectMany(i => Enumerable.Range(0, 12)
            .Select(j => Sample(i, 10 + (j * 90), -28 + (2 * Math.Sin(i + (j * 0.35))))))],
    };

    private static RunReportArtifact HistoricalReport(int revision, ReportPlotPolicy? policy, string kind = ReportKinds.Status) => new()
    {
        Kind = kind,
        Role = ReportArtifactRoles.Issued,
        RevisionId = $"r{revision}",
        RevisionNumber = revision,
        PdfPath = $"issued/{kind}/r{revision}/{kind}-r{revision}.pdf",
        PlotPolicy = policy,
    };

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

    [Theory]
    [InlineData("revision")]
    [InlineData("Error")]
    [InlineData("absent")]
    public async Task Log_plot_without_a_matching_envelope_marks_only_the_recorded_row_limits(string scenario)
    {
        using var temp = new TempDataDirectory();
        var run = Sweep(false, 201);
        var result = Assert.Single(run.SpectrumEnvelopeResults);
        if (scenario == "absent") run.SpectrumEnvelopes = [];
        run.SpectrumEnvelopeResults = scenario switch
        {
            "revision" => [result with { Revision = 3 }],
            "Error" => [result with { Verdict = "Error" }],
            _ => [],
        };
        foreach (var sample in run.Samples) sample.LimitLow = sample.LimitHigh = null;
        // Changing limits at 10 and 60 Hz, a gap at 110 Hz, then one-sided limits.
        (run.Samples[0].LimitLow, run.Samples[0].LimitHigh) = (-36, -24);
        (run.Samples[1].LimitLow, run.Samples[1].LimitHigh) = (-34, -22);
        run.Samples[3].LimitLow = -35;
        run.Samples[4].LimitHigh = -20;

        var directory = Directory.CreateDirectory(Path.Combine(temp.Path, "reports"));
        File.WriteAllText(Path.Combine(directory.FullName, "custom.typ"), """
            #import "lib/sample-chart.typ": plotted-series
            #import "lib/plot/stored-capture.typ": stored-plot
            #let run = json("run.json")
            #let limits = counter("limits")
            #let sites = counter("sites")
            #show polygon: marker => { limits.step(); marker }
            #show circle: marker => { sites.step(); marker }
            #let paths = counter("paths")
            #show curve: path => { paths.step(); path }
            #stored-plot(run, plotted-series(run).first(), log-frequency: true, show-verdict: true)
            #context [#limits.display() triangles, #sites.display() circles, #paths.display() curves]
            """);
        using var reports = new TypstReportService(new FileRunStore(temp.RunsDirectory),
            new AppSettings { DataDirectory = temp.Path, ReportTemplateName = "custom.typ" });
        var text = ReadText(await reports.CompileTemplateAsync(run));
        Assert.Contains("Lower limit", text);
        Assert.Contains("Upper limit", text);
        Assert.DoesNotContain("Out of spec", text);
        // Each of the three legend keys adds three symbols.
        Assert.Contains("12 triangles, 204 circles, 0 curves", text);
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
