using HardwareTest.Core.Credentials;
using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.Core.Spectra;
using HardwareTest.Reporting.Pdf;
using HardwareTest.Tests.Fixtures;
using MiPdf;
using MiPdf.Text;
using Xunit;

namespace HardwareTest.Tests.Reporting;

public sealed class TypstReportLibraryTests
{
    [Theory]
    [InlineData("diagnostic-selection", false)]
    [InlineData("diagnostic-selection", true)]
    [InlineData("full-suite", false)]
    [InlineData("full-suite", true)]
    public async Task Diagnostic_scope_cannot_issue_after_reopening(string scope, bool presence)
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var settings = new AppSettings { DataDirectory = temp.Path, AllowPresenceInLieuOfSigning = true };
        var run = Run();
        run.ExecutionScope = scope;
        run.CompletedAt = DateTimeOffset.UtcNow;
        await store.SaveAsync(run);
        var reopened = (await store.LoadAsync(run.RunId))!;
        Assert.Equal(scope, reopened.ExecutionScope);
        using var reports = new TypstReportService(store, settings);
        var attestation = new FixtureReportAttestationService(new MockOperatorCredentialBroker(), store, settings, reports: new(() => reports));
        var outcome = await attestation.AttestAsync(reopened, ReportKinds.Certification, skipSigning: presence);
        var reloaded = (await store.LoadAsync(run.RunId))!;
        var issued = reloaded.Attestations.Count;
        var valid = attestation.HasValidAttestation(reloaded, ReportKinds.Certification);
        var eligible = scope == "full-suite";
        Assert.Equal(eligible, outcome.Succeeded);
        Assert.Equal(eligible ? 1 : 0, issued);
        if (eligible)
            Assert.Equal(presence ? AttestationKind.Presence : AttestationKind.Signed, reloaded.Attestations[0].Kind);
        // A presence receipt authorizes only its original action.
        Assert.Equal(eligible && !presence, valid);
    }

    [Fact]
    public async Task Queued_status_preview_uses_the_scope_at_request_time()
    {
        using var temp = new TempDataDirectory();
        using var reports = new TypstReportService(new FileRunStore(temp.RunsDirectory), new AppSettings { DataDirectory = temp.Path });
        var run = Run();
        run.ExecutionScope = RunExecutionScopes.DiagnosticSelection;
        var pending = reports.CompileTemplateAsync(run);
        run.ExecutionScope = RunExecutionScopes.FullSuite;
        Assert.Contains("DIAGNOSTIC SELECTION ONLY", ReadText(await pending), StringComparison.Ordinal);
        Assert.DoesNotContain("DIAGNOSTIC SELECTION ONLY", ReadText(await reports.CompileTemplateAsync(run)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Suite_report_rejects_a_diagnostic_member_that_would_overwrite_the_aggregate()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var diagnostic = Run();
        diagnostic.ExecutionScope = RunExecutionScopes.DiagnosticSelection;
        var suite = new SuiteRunRecord { SuiteRunId = diagnostic.RunId, PlanRuns = [Run(), diagnostic] };
        using var reports = new TypstReportService(store, new AppSettings { DataDirectory = temp.Path });
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => reports.GenerateSuitePdfAsync(suite));
        Assert.Null(await store.LoadAsync(suite.SuiteRunId));
        Assert.Null(suite.ReportPdfPath);
    }

    [Fact]
    public async Task A_report_request_cannot_drop_a_saved_diagnostic_member_of_a_suite()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var suites = new FileSuiteRunStore(store, temp.RunsDirectory);
        var diagnostic = Run();
        diagnostic.ExecutionScope = RunExecutionScopes.DiagnosticSelection;
        var suite = new SuiteRunRecord
        {
            SuiteRunId = "partial-suite",
            SuiteId = "example",
            SuiteName = "Example",
            Result = RunResult.Passed,
            PlanRuns = [Run(), diagnostic],
        };
        await suites.SaveAsync(suite);
        using var reports = new TypstReportService(store, new AppSettings { DataDirectory = temp.Path }, suites);
        suite.PlanRuns.RemoveAt(1);
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => reports.GenerateSuitePdfAsync(suite));
        Assert.Null(await store.LoadAsync(suite.SuiteRunId));
        Assert.Null((await suites.LoadAsync(suite.SuiteRunId))!.ReportPdfPath);
        suite.ReportPdfPath = "ordinary.pdf";
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => suites.SaveAsync(suite));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Stale_scope_cannot_replace_or_hide_the_diagnostic_warning(bool storedDiagnostic)
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = Run();
        run.ExecutionScope = storedDiagnostic ? RunExecutionScopes.DiagnosticSelection : RunExecutionScopes.FullSuite;
        await store.SaveAsync(run);
        using var reports = new TypstReportService(store, new AppSettings { DataDirectory = temp.Path });
        run.ExecutionScope = storedDiagnostic ? RunExecutionScopes.FullSuite : RunExecutionScopes.DiagnosticSelection;
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => reports.CompileTemplateAsync(run));
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => reports.GenerateReportsAsync(run, [ReportKinds.Status]));
        Assert.Empty((await store.LoadAsync(run.RunId))!.Reports);
    }

    [Fact]
    public async Task Mixed_suite_status_carries_the_diagnostic_warning_and_refuses_a_relabelled_member()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var suites = new FileSuiteRunStore(store, temp.RunsDirectory);
        var ordinary = Run();
        ordinary.ExecutionScope = RunExecutionScopes.FullSuite;
        var diagnostic = Run();
        diagnostic.ExecutionScope = RunExecutionScopes.DiagnosticSelection;
        var suite = new SuiteRunRecord
        {
            SuiteRunId = "diagnostic-suite",
            SuiteId = "example",
            SuiteName = "Example",
            Result = RunResult.Passed,
            PlanRuns = [ordinary, diagnostic],
        };
        await suites.SaveAsync(suite);
        using var reports = new TypstReportService(store, new AppSettings { DataDirectory = temp.Path }, suites);
        var path = await reports.GenerateSuitePdfAsync(suite);
        var bytes = await File.ReadAllBytesAsync(path);
        Assert.Contains("DIAGNOSTIC SELECTION ONLY", ReadText(bytes), StringComparison.Ordinal);
        diagnostic.ExecutionScope = RunExecutionScopes.FullSuite;
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => reports.GenerateSuitePdfAsync(suite));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        Assert.True((await suites.LoadAsync(suite.SuiteRunId))!.PlanRuns[1].IsDiagnosticSelection);
    }

    [Fact]
    public async Task Diagnostic_evidence_survives_history_and_only_renders_unsigned_status()
    {
        using var temp = new TempDataDirectory();
        var run = Run();
        run.ExecutionScope = RunExecutionScopes.DiagnosticSelection;
        run.IsInProgress = true;
        var store = new FileRunStore(temp.RunsDirectory);
        await store.SaveAsync(run);
        Assert.Contains("Diagnostic selection", Assert.Single(await store.ListAsync()).ExecutionScopeText);
        run.IsInProgress = false;
        run.CompletedAt = DateTimeOffset.UtcNow;
        await store.SaveAsync(run);
        var saved = (await store.LoadAsync(run.RunId))!;
        Assert.True(saved.IsDiagnosticSelection);
        var settings = new AppSettings { DataDirectory = temp.Path };
        _ = Write(temp, "test-report.typ", "Station template with no scope label");
        using var reports = new TypstReportService(store, settings);
        var status = ReadText(await reports.CompileTemplateAsync(saved));
        Assert.Contains("DIAGNOSTIC SELECTION ONLY", status, StringComparison.Ordinal);
        Assert.DoesNotContain("Station template", status, StringComparison.Ordinal);
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => reports.CompileReportAsync(saved, ReportKinds.Certification));
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => reports.CompileReportAsync(saved, "custom"));
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new FileReportRevisionStore(store).CommitAsync(saved, ReportKinds.Status, [1], new()));
        Assert.False(Directory.Exists(Path.Combine(store.GetRunDirectory(run.RunId), "issued")));
        saved.ExecutionScope = RunExecutionScopes.FullSuite;
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveAsync(saved));
        var service = new FixtureReportAttestationService(new MockOperatorCredentialBroker(), store, settings, reports: new(() => reports));
        var result = await service.AttestAsync(saved, ReportKinds.Status);
        Assert.False(result.Succeeded);
        var reopened = (await store.LoadAsync(run.RunId))!;
        Assert.Empty(reopened.Attestations);
        Assert.True(reopened.IsDiagnosticSelection);
    }

    [Fact]
    public async Task Capture_counts_stay_with_their_execution_including_zero_and_interleaved_rows()
    {
        using var temp = new TempDataDirectory();
        _ = Write(temp, "custom.typ", """
            #import "lib/sample-chart.typ": evaluated-results
            #let verdict(id) = (stepRunId: id, rowVerdict: "Passed", value: 1, metricKey: "rail")
            #let route(id) = (stepRunId: id, producerStepId: "shared", name: "case.route", stepPath: "Rail")
            #evaluated-results((
              samples: (verdict("a"), verdict("b"), verdict("c"), (stepRunId: "a", sampleIndex: 0),
                        (stepRunId: "b", sampleIndex: 0), (stepRunId: "a", sampleIndex: 1),
                        (stepRunId: "c", sampleIndex: none), (stepRunId: "other", sampleIndex: 3)),
              events: (route("a"), route("b"), route("c")),
            ))
            """);
        using var reports = Service(temp);
        var text = ReadText(await reports.CompileTemplateAsync(Run()));
        foreach (var expected in new[] { "Execution a · 2 capture points", "Execution b · 1 capture points", "Execution c · 0 capture points" })
            Assert.Contains(expected, text, StringComparison.Ordinal);
    }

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
    public async Task Major_tick_labels_distinguish_large_offsets_and_submillisecond_values()
    {
        using var temp = new TempDataDirectory();
        _ = Write(temp, "custom.typ", """
            #import "lib/plot/axes.typ": plot-axis, resolve-axis
            #let check(values, offset, labels) = {
              let axis = resolve-axis(plot-axis(label: "Time", unit: "s", prefix: none,
                domain: (values.first(), values.last()), major: values), (), 3)
              assert(axis.label == "Time (s) · offset " + offset)
              assert(axis.majors.map(tick => tick.last()) == labels)
            }
            #check((100000000000, 100000005000, 100000010000), "100000000000", ("0", "5000", "10000"))
            #check((1700000000.0001, 1700000000.0002, 1700000000.0003), "1700000000.0001", ("0", "0.0001", "0.0002"))
            Offset ticks verified
            """);
        using var reports = Service(temp);
        Assert.Contains("Offset ticks verified", ReadText(await reports.CompileTemplateAsync(Run())), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Scientific_plot_excludes_unplottable_pairs_and_keeps_multiline_callouts_inside(bool flip)
    {
        using var temp = new TempDataDirectory();
        _ = Write(temp, "custom.typ", $$"""
            #import "lib/scientific-plot.typ": scientific-plot, plot-axis, plot-trace, plot-callout
            #set page(width: 480pt, height: 210pt, margin: 30pt)
            #let log-y = {{(flip ? "true" : "false")}}
            #let log-axis = plot-axis(scale: "log", domain: (1, 10))
            #let points = ((1, 1), (0, 1e9), (10, 2)).map(((x, y)) => if log-y { (y, x) } else { (x, y) })
            #scientific-plot((plot-trace(points),), width: 390pt, height: 100pt,
              x: if log-y { plot-axis() } else { log-axis }, y: if log-y { log-axis } else { plot-axis() },
              callouts: (plot-callout(1, 1, [First #linebreak() Second #linebreak() Third #linebreak() Fourth], offset: (12pt, 50pt)),),
            )
            """);
        using var reports = Service(temp);
        using var pdf = PdfDocument.Open(await reports.CompileTemplateAsync(Run()));
        var words = PdfTextExtractor.ExtractWords(pdf.GetPage(1));
        Assert.Contains(words, word => word.Text == "2");
        Assert.DoesNotContain(words, word => word.Text is "1000000000" or "1e9");
        var lastLine = Assert.Single(words, word => word.Text == "Fourth");
        // PDF points measure upward from the page bottom. The plot starts below the 12.8 pt top inset.
        Assert.True(lastLine.Bounds.Bottom >= 210 - 30 - 12.8 - 100);
    }

    [Fact]
    public async Task Capture_projection_keeps_partial_timing_and_splits_both_legacy_resets()
    {
        using var temp = new TempDataDirectory();
        _ = Write(temp, "custom.typ", """
            #import "lib/sample-chart.typ": plotted-series
            #let project(indices, times, attempt: "") = {
              let samples = indices.zip(times).enumerate().map(((i, (index, time))) => (
                channel: "example", stepRunId: attempt, sampleIndex: index, elapsedMs: time, value: i, limitHigh: i + 3,
              ))
              plotted-series((samples: samples))
            }
            #let mixed = project((0, 3, 8), (0, none, 20), attempt: "A")
            #assert(mixed.len() == 1 and mixed.first().mode == "index")
            #assert(mixed.first().points == ((0, 0), (3, 1), (8, 2)))
            #assert(mixed.first().upper == ((0, 3), (3, 4), (8, 5)))
            #let unknown = project((0, none, 8), (0, none, 20), attempt: "B")
            #assert(unknown.len() == 1 and unknown.first().mode == "order")
            #assert(unknown.first().points == ((0, 0), (1, 1), (2, 2)))
            #let index-reset = project((0, 4, none, 0, 4), (0, 1, 2, 3, 4))
            #assert(index-reset.map(group => group.points) == (((0, 0), (0.001, 1), (0.002, 2)), ((0.003, 3), (0.004, 4))))
            #let time-reset = project((0, 1, 2, 3), (0, 1, 0, 1))
            #assert(time-reset.map(group => group.points) == (((0, 0), (0.001, 1)), ((0, 2), (0.001, 3))))
            #let sweep = (100, none, 10).enumerate().map(((i, x)) => (
              channel: "sweep", captureId: "A", captureCoordinate: x, captureCoordinateUnit: "Hz",
              value: (2, "NaN", 4).at(i), limitLow: 1,
            ))
            #let numeric = plotted-series((samples: sweep)).first()
            #assert(numeric.mode == "numeric" and numeric.capture-id == "A" and numeric.coordinate-unit == "Hz")
            #assert(numeric.points == ((100, 2), (none, none), (10, 4)))
            #assert(numeric.lower == ((100, 1), none, (10, 1)))
            #let peaks = (950, 1050).map(x => (
              channel: "peaks", captureId: "peaks", captureCoordinate: x, captureCoordinateUnit: "Hz",
              captureCoordinateBasis: "InstrumentComponents PeakBins", captureIntervalStart: x,
              captureCoordinateEnd: x + 100, value: -6,
            ))
            #let peak = plotted-series((samples: peaks)).first()
            #assert(peak.points == ((950, -6), none, (1050, -6), none))
            #let intervals = peaks.map(row => row + (captureCoordinateBasis: "PeakBins", captureIntervalStart: none))
            #assert(plotted-series((samples: intervals)).first().points ==
              ((950, -6), (1050, -6), none, (1050, -6), (1150, -6), none))
            #let samples = peaks.enumerate().map(((i, row)) => row + (stepRunId: "attempt", captureCoordinateBasis:
              ("PointSamples", "InstrumentComponents PointSamples").at(i)))
            #assert(plotted-series((samples: samples)).first().points == ((950, -6), (1050, -6)))
            #assert(plotted-series((samples: (samples.first(),))).first().points == ((950, -6),))
            #assert(plotted-series((samples: samples.map(row => row + (captureCoordinate: none,)))) == ())
            #assert(plotted-series((samples: samples.rev())) == ())
            #let wrong-domain = samples.map(row => row + (captureCoordinateBasis: "InstrumentComponents Samples"))
            #assert(plotted-series((samples: wrong-domain)) == ())
            #let conflicting = (samples.first(), samples.last() + (captureCoordinateBasis: "PeakBins"))
            #assert(plotted-series((samples: conflicting)) == ())
            #let wrong-publication = (samples.first() + (instrumentResult: (
              table: "InstrumentComponents.Spectrum.v2", publicationId: "peaks",
              parameters: (Representation: "PeakBins", AmplitudeUnit: "dBV", StartFrequencyHz: "950", StopFrequencyHz: "1050"),
            )), samples.last())
            #assert(plotted-series((samples: wrong-publication)) == ())
            #let interval = (channel: "range", isCapture: true, captureCoordinateUnit: "s",
              captureIntervalStart: 0.1, captureCoordinateEnd: 0.2, captureMaximum: 2, value: 1)
            #for basis in ("MinMaxEnvelope", "Legacy calibrated envelope") {
              let plot = plotted-series((samples: (interval + (captureCoordinateBasis: basis),))).first()
              assert(plot.mode == "numeric")
              assert(plot.points == ((0.1, 1), (0.2, 1), (0.2, 2), (0.1, 2), (0.1, 1), none))
            }
            #let time-peak = interval + (captureCoordinate: 0.1, captureIntervalStart: none,
              captureMaximum: none, captureCoordinateBasis: "InstrumentComponents NominalSweepPositions PeakBins")
            #assert(plotted-series((samples: (time-peak,))).first().points == ((0.1, 1), none))
            Capture continuity verified
            """);
        using var reports = Service(temp);
        Assert.Contains("Capture continuity verified", ReadText(await reports.CompileTemplateAsync(Run())), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Built_in_plot_policy_prioritizes_exact_acceptance_and_reports_omissions(bool proportional)
    {
        using var temp = new TempDataDirectory();
        var run = Run();
        var execution = Guid.NewGuid();
        var profile = new SpectrumEnvelope("profile", 1, "test-4", "dBV", "author",
            DateTimeOffset.UnixEpoch, "Initial", [new(10, -10, -11, -9), new(1000, -5, -6, -4)],
            [new("band", 10, 1000, 1, 1000)])
        {
            FrequencyBinding = new("carrier", "Hz", 1, 100, 10) { ReferenceMultiplier = 0.5 },
        };
        if (proportional)
        {
            profile = profile with
            {
                FrequencyBinding = new("carrier", "Hz", 1, 100, 10) { Mode = "proportional" },
                Knots = [new(5, -10, -11, -9), new(500, -5, -6, -4)],
                Bands = [new("band", 5, 500, 1, 500)],
            };
        }

        if (proportional) run.SessionFields["carrier"] = System.Text.Json.JsonSerializer.SerializeToElement(20);
        run.SpectrumEnvelopes = [new("plan", profile, "digest", DateTimeOffset.UnixEpoch)];
        run.SpectrumEnvelopeResults =
        [
            new(profile.Id, 1, profile.MetricKey, profile.Unit, "capture-4", execution, [], "Pass", "Qualified capture")
            {
                ResolvedFrequency = proportional ? SpectrumEnvelopeEvaluator.PreviewFrequency(profile, 20)
                    : new(20, 20, execution, Guid.NewGuid(), DateTimeOffset.UnixEpoch, profile.Knots, profile.Bands, 3),
            },
        ];
        var executions = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).Append(execution).ToArray();
        run.Samples = [.. Enumerable.Range(0, 5).SelectMany(index => new[]
        {
            Sample(index, index == 0 ? 0 : 10), Sample(index, 1000),
        })];
        var invalid = Guid.NewGuid();
        run.Samples.Add(new()
        {
            CaptureId = "incomplete",
            StepRunId = invalid,
            Channel = "gap",
            CaptureCoordinateUnit = "Hz",
            CaptureCoordinate = 10,
            Value = double.NaN
        });
        run.Samples.Add(new()
        {
            CaptureId = "incomplete",
            StepRunId = invalid,
            Channel = "gap",
            CaptureCoordinateUnit = "Hz",
            Value = 1
        });
        var settings = new AppSettings
        {
            EmbedPlotsInReport = true,
            ReportTypedPlotCap = 2,
            ReportLogFrequency = true,
            PrioritizeAcceptanceReportPlots = true
        };
        var store = new FileRunStore(temp.RunsDirectory);
        using var reports = new TypstReportService(store, settings);
        var artifacts = await reports.GenerateReportsAsync(run, [ReportKinds.Status, ReportKinds.Certification]);
        Assert.All(artifacts, artifact => Assert.Equal(new ReportPlotPolicy(true, 2, true, true), artifact.PlotPolicy));
        settings.ReportTypedPlotCap = 0;
        var reopened = (await store.LoadAsync(run.RunId))!;
        foreach (var kind in new[] { ReportKinds.Status, ReportKinds.Certification })
        {
            var text = ReadText(await reports.CompileReportAsync(reopened, kind));
            Assert.Contains("Rendered 2 of 5 eligible plots.", text, StringComparison.Ordinal);
            Assert.Contains("capture-3", text, StringComparison.Ordinal);
            Assert.Contains("Golden nominal", text, StringComparison.Ordinal);
            Assert.Contains("Frequency (Hz)", text, StringComparison.Ordinal);
            Assert.Contains("Linear Hz used", text, StringComparison.Ordinal);
            Assert.Contains("series unavailable", text, StringComparison.Ordinal);
            Assert.Contains("incomplete", text, StringComparison.Ordinal);
            Assert.Contains("Input carrier", text, StringComparison.Ordinal);
            if (proportional)
            {
                Assert.Contains("Proportional scaling", text, StringComparison.Ordinal);
                Assert.Matches(@"band\s*·\s*10–1000\s*Hz\s*·\s*maximum gap\s*1000\s*Hz", text);
            }
            else
            {
                Assert.Contains("Applied reference multiplier 0.5", text, StringComparison.Ordinal);
                Assert.Contains("iteration 3", text, StringComparison.Ordinal);
            }
        }

        StoredSample Sample(int index, double hz)
        {
            return new()
            {
                CaptureId = $"capture-{index}",
                StepRunId = executions[index],
                Channel = $"test-{index}",
                Unit = "dBV",
                CaptureCoordinateUnit = "Hz",
                IsCapture = true,
                CaptureCoordinate = hz,
                CaptureCoordinateBasis = index == 4 ? "PointSamples" : "InstrumentComponents PointSamples",
                Value = -7
            };
        }
    }

    [Fact]
    public async Task Built_in_reports_keep_native_marker_units_and_bounds_visible()
    {
        using var temp = new TempDataDirectory();
        var run = Run();
        run.Samples =
        [
            Marker("dBm", "Dbm", -31.5, null, "Fail"),
            Marker("dBV", "Dbv", -42.75, -50, "Pass")
        ];
        using var reports = new TypstReportService(new FileRunStore(temp.RunsDirectory), new AppSettings { DataDirectory = temp.Path });
        foreach (var kind in new[] { ReportKinds.Status, ReportKinds.Certification })
        {
            var text = ReadText(await reports.CompileReportAsync(run, kind)).Replace('−', '-');
            Assert.Contains("Marker amplitude", text, StringComparison.Ordinal);
            Assert.Matches(@"-31\.5\s*dBm", text);
            Assert.Matches(@"-42\.75\s*dBV", text);
            Assert.Contains("2026-12-10", text, StringComparison.Ordinal);
        }

        static StoredSample Marker(string symbol, string unit, double value, double? low, string verdict)
        {
            return new()
            {
                Channel = "Marker amplitude",
                Unit = symbol,
                InstrumentUnit = unit,
                Value = value,
                LimitLow = low,
                Timestamp = new DateTimeOffset(2026, 12, 10, 10, 20, 30, TimeSpan.Zero),
                InstrumentStatus = "Valid",
                RowVerdict = verdict,
                InstrumentResult = new("InstrumentComponents.Quantity.v1", Guid.NewGuid().ToString("D"),
                    new() { ["Operation"] = "SpectrumAnalyzerMarkerY" })
            };
        }
    }

    [Fact]
    public async Task Built_in_reports_list_the_planned_and_waited_time_of_every_wait()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        using var reports = new TypstReportService(store, new AppSettings { DataDirectory = temp.Path });
        var run = Run();
        foreach (var kind in new[] { ReportKinds.Status, ReportKinds.Certification })
            Assert.DoesNotContain("Timed waits", ReadText(await reports.CompileReportAsync(run, kind)), StringComparison.Ordinal);

        StepResultRecord[] soaks = [Wait("Soak", 1, 90, 90.04, TimedWaitResult.Completed), Wait("Soak", 2, 90, 12.5, TimedWaitResult.Skipped)];
        run.Steps = [Wait("Warm up", 1, 600, 0, TimedWaitResult.Skipped), soaks[1]];
        run.StepAttempts = [new() { StepName = "Soak", StepPath = "Soak", Attempts = [.. soaks] }];
        await store.SaveAsync(run);
        var reopened = Assert.IsType<TestRunRecord>(await store.LoadAsync(run.RunId));
        Assert.Equal(run.Steps.Select(step => step.TimedWait), reopened.Steps.Select(step => step.TimedWait));
        foreach (var kind in new[] { ReportKinds.Status, ReportKinds.Certification })
        {
            var text = ReadText(await reports.CompileReportAsync(reopened, kind)).ReplaceLineEndings(" ");
            Assert.Contains("Timed waits", text, StringComparison.Ordinal);
            Assert.Contains($"Warm up: {run.Steps[0].OutcomeDetail}", text, StringComparison.Ordinal);
            Assert.Contains($"Soak, attempt 1: {soaks[0].OutcomeDetail}", text, StringComparison.Ordinal);
            Assert.Contains($"Soak, attempt 2: {soaks[1].OutcomeDetail}", text, StringComparison.Ordinal);
            // A wait is not a measurement.
            Assert.DoesNotContain("Measurement validity", text, StringComparison.Ordinal);
        }

        // A loop puts every attempt in the run's own rows. Each attempt still appears once,
        // with the session's attempts (a selected run) and without them.
        run.Steps = [.. soaks];
        foreach (var session in new[] { true, false })
        {
            if (!session) run.StepAttempts = [];
            var text = ReadText(await reports.CompileReportAsync(run, ReportKinds.Status)).ReplaceLineEndings(" ");
            for (var index = 0; index < soaks.Length; index++)
                _ = Assert.Single(System.Text.RegularExpressions.Regex.Matches(text, $"Soak, attempt {index + 1}: {System.Text.RegularExpressions.Regex.Escape(soaks[index].OutcomeDetail!)}"));
        }

    }

    [Fact]
    public async Task Suite_report_lists_every_wait_attempt_under_its_own_program()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var suites = new FileSuiteRunStore(store, temp.RunsDirectory);
        StepResultRecord[] soaks =
        [
            Wait("Soak", 1, 90, 90.04, TimedWaitResult.Completed), Wait("Soak", 2, 90, 12.5, TimedWaitResult.Skipped),
            Wait("Soak", 3, 90, 33, TimedWaitResult.Skipped),
        ];
        // A run keeps only the last row of a loop. Its session keeps them all, also for a second run of the program.
        TestRunRecord[] runs = [Member("Thermal", 2), Member("Leak", 0), Member("Thermal", 3)];
        runs[1].Steps = [Wait("Soak", 1, 5, 5, TimedWaitResult.Completed)];
        var suite = new SuiteRunRecord { SuiteRunId = "waits", SuiteId = "waits", SuiteName = "Waits", Result = RunResult.Passed, PlanRuns = [.. runs] };
        await suites.SaveAsync(suite);
        using var reports = new TypstReportService(store, new AppSettings { DataDirectory = temp.Path }, suites);
        var fresh = await File.ReadAllBytesAsync(await reports.GenerateSuitePdfAsync(suite));
        // The aggregate that the station keeps still has them all.
        var stored = Assert.IsType<TestRunRecord>(await store.LoadAsync(suite.SuiteRunId));
        foreach (var bytes in new[] { fresh, await reports.CompileReportAsync(stored, ReportKinds.Status) })
        {
            var text = ReadText(bytes).ReplaceLineEndings(" ");
            string[] expected =
            [
                "Thermal (run 1): Soak, attempt 1: Waited 90 of 90 s", "Thermal (run 1): Soak, attempt 2: Skipped after 12.5 of 90 s",
                "Leak: Soak: Waited 5 of 5 s", "Thermal (run 2): Soak, attempt 3: Skipped after 33 of 90 s",
            ];
            Assert.All(expected, line => Assert.Contains(line, text, StringComparison.Ordinal));
            Assert.Equal(expected.Length, System.Text.RegularExpressions.Regex.Count(text, "Soak(, attempt [0-9])?: "));
        }

        // The list belongs to a suite only.
        runs[1].SuiteTimedWaits = stored.SuiteTimedWaits;
        _ = Assert.Throws<InvalidDataException>(() => RunExecutionScopes.RequireConsistentEvidence(runs[1]));

        TestRunRecord Member(string program, int attempts)
        {
            var run = Run();
            run.PlanId = run.PlanName = program;
            run.ExecutionScope = RunExecutionScopes.FullSuite;
            if (attempts == 0) return run;
            run.Steps = [soaks[attempts - 1]];
            run.StepAttempts = [new() { StepName = "Soak", StepPath = "Soak", AttemptCount = attempts, Attempts = [.. soaks.Take(attempts)] }];
            return run;
        }
    }

    private static StepResultRecord Wait(string name, int attempt, double planned, double waited, string outcome)
    {
        var wait = new TimedWaitResult(planned, waited, outcome);
        return new()
        {
            StepType = name,
            StepPath = name,
            AttemptNumber = attempt,
            TimedWait = wait,
            OutcomeDetail = wait.Describe(),
            StartedAt = DateTimeOffset.UnixEpoch.AddMinutes(attempt),
        };
    }

    [Fact]
    public async Task Built_in_reports_keep_legacy_station_stored_plot_overrides_callable()
    {
        using var temp = new TempDataDirectory();
        _ = Write(temp, "lib/plot/stored-capture.typ", "#let stored-plot(run, capture) = [Legacy station plot]");
        var settings = new AppSettings { DataDirectory = temp.Path, EmbedPlotsInReport = true };
        var run = Run();
        run.Samples =
        [
            new() { Channel = "trace", SampleIndex = 0, Value = 1 },
            new() { Channel = "trace", SampleIndex = 1, Value = 2 },
        ];
        using var reports = new TypstReportService(new FileRunStore(temp.RunsDirectory), settings);
        foreach (var kind in new[] { ReportKinds.Status, ReportKinds.Certification })
            Assert.Contains("Legacy station plot", ReadText(await reports.CompileReportAsync(run, kind)), StringComparison.Ordinal);

        var envelope = new SpectrumEnvelope("profile", 1, "trace", "dBV", "Author",
            DateTimeOffset.UnixEpoch, "Initial", [new(10, 0, -1, 1), new(100, 0, -1, 1)],
            [new("band", 10, 100, 2, 100)]);
        run.SpectrumEnvelopes = [new("plan", envelope, "digest", DateTimeOffset.UnixEpoch)];
        for (var index = 0; index < run.Samples.Count; index++)
        {
            run.Samples[index].Unit = "dBV";
            run.Samples[index].CaptureCoordinateUnit = "Hz";
            run.Samples[index].CaptureCoordinate = (index + 1) * 10;
        }
        var missing = ReadText(await reports.CompileTemplateAsync(run));
        Assert.Contains("Golden nominal unavailable for this capture", missing, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Simulated_evidence_renders_a_diagnostic_report_and_blocks_certification()
    {
        using var temp = new TempDataDirectory();
        var run = Run();
        run.Simulation = new("native-gpib", "digest", "test scenario");
        run.IsInProgress = true;
        var store = new FileRunStore(temp.RunsDirectory);
        await store.SaveAsync(run);
        var saved = (await store.LoadAsync(run.RunId))!;
        Assert.Equal(run.Simulation, saved.Simulation);
        saved.IsInProgress = false;
        saved.Result = RunResult.Cancelled;
        saved.CompletedAt = DateTimeOffset.UtcNow;
        await store.SaveAsync(saved);
        var reopened = (await store.LoadAsync(saved.RunId))!;
        _ = Write(temp, "test-report.typ", "Custom template with no simulation label.");
        var settings = new AppSettings { DataDirectory = temp.Path };
        using var reports = new TypstReportService(store, settings);
        var text = ReadText(await reports.CompileTemplateAsync(reopened));
        Assert.Contains("SIMULATION", text, StringComparison.Ordinal);
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => reports.CompileReportAsync(reopened, ReportKinds.Certification));
        var attestation = new FixtureReportAttestationService(new MockOperatorCredentialBroker(), store, settings);
        Assert.False((await attestation.AttestAsync(reopened, ReportKinds.Certification)).Succeeded);
        Assert.Empty((await store.LoadAsync(saved.RunId))!.Attestations);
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

    [Fact]
    public async Task Waveform_figure_renders_numeric_sweep_bounds_and_both_sources()
    {
        var figure = new WaveformFigure("Frequency sweep", "Frequency", "Hz", "V", "Fixture frequency", true, true,
        [
            new("Primary", "Run fixture-primary · Execution measured", [new(100, 2), new(0, 8), new(10, 3), new(1000, 5), new(100, 4)]),
            new("Overlay 1", "Run fixture-reference · Execution golden", [new(10, 3), new(100, 4), new(1000, 4.8)]),
        ], [new(100, 1), new(0, 1), new(10, 1), new(1000, 1), new(100, 1)],
            [new(100, 4), new(0, 4), new(10, 4), new(1000, 4), new(100, 4)]);
        var text = ReadText(await figure.CompilePdfAsync(null));
        foreach (var label in new[] { "Frequency", "Lower limit", "Upper limit", "Out of spec", "fixture-primary", "fixture-reference", "Fixture frequency" })
            Assert.Contains(label, text, StringComparison.Ordinal);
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
