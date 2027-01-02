using System.Text.Json;
using System.Text.Json.Nodes;
using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Host.Worker;
using HardwareTest.OpenTap.Plugins.Basic;

internal static partial class ProcedureVerification
{
    // The Worker checks the program's required session fields in simulation too. Operator asks the technician for them.
    private static DutIdentity Dut { get; } = new("EXAMPLE-01", null, null, "demo")
    {
        SessionFields = new Dictionary<string, JsonElement> { ["jobOrderNumber"] = JsonElement.Parse("\"00042\"") },
    };

    public static async Task RunAsync(string appDirectory, string dataDirectory)
    {
        var programPath = Path.GetFullPath(Path.Combine(appDirectory, "Programs", ProcedurePlan.PlanName));
        var workerPath = Path.GetFullPath(Path.Combine(appDirectory, OperatingSystem.IsWindows()
            ? "HardwareTest.OpenTap.Worker.exe" : "HardwareTest.OpenTap.Worker"));
        dataDirectory = Path.GetFullPath(dataDirectory);
        var settings = new AppSettings
        {
            DataDirectory = dataDirectory,
            OpenTapPluginDirectories = [Path.Combine(dataDirectory, "plugins", "AdvancedProcedure")],
            ExportOpenTapResults = true,
            UseMockVisa = true,
            CrashEnabled = false,
            // The verifier exercises both the conventional captures and every typed representation.
            ReportTypedPlotCap = 16,
            PrioritizeAcceptanceReportPlots = true,
        };
        using var worker = new OpenTapWorkerClient(settings, executablePath: workerPath);
        // One deadline covers every mock scenario and all PDF compilations, including the final passing run.
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        await worker.LoadPlanAsync(programPath, timeout.Token);

        Check(worker.InstrumentSlots.Count == 2 && worker.InstrumentSlots.Count(slot => slot.ResourceName == "MOCK::SERIAL") == 1,
            "Expected a single serial resource and a single identity meter.");
        await worker.ApplyStationAndDutAsync(new StationProfile(new Dictionary<string, string>()),
            Dut, timeout.Token);

        var selector = worker.StepTree.SelectMany(Flatten).Single(step => step.Name == "Decode dual-generator digitizer capture");
        var rejected = await worker.RunSelectionAsync(selector.Path, cancellationToken: timeout.Token);
        Check(rejected.Result == RunResult.Error && rejected.Samples.Count == 0
            && rejected.ErrorMessage?.Contains("Run the full procedure", StringComparison.Ordinal) == true,
            $"A selected suite bypassed prerequisites or failed to explain how to run it. Result {rejected.Result}, samples {rejected.Samples.Count}, error {rejected.ErrorMessage}");

        var cancelled = await RespondAsync(worker, [], cancelAtConfiguration: true, timeout.Token);
        Check(cancelled.Result == RunResult.Cancelled, $"Unexpected cancel result {cancelled.Result}.");
        Check(HasFixtureReset(cancelled), "Cancellation omitted fixture reset evidence.");
        Check(!cancelled.Events.Any(mark => mark.Name.StartsWith("fixture.configuration", StringComparison.Ordinal)),
            "A cancelled prompt started a configuration.");

        var interrupted = await InterruptConfigurationAsync(worker, programPath, timeout.Token);
        Check(interrupted.Result == RunResult.Cancelled && HasFixtureReset(interrupted)
            && interrupted.Events.Any(mark => mark.Name == "fixture.configuration.started" && mark.Label == "Crossed")
            && !interrupted.Events.Any(mark => mark.Name == "fixture.configuration"),
            $"Aborting a started configuration did not reset the fixture or recorded a completion. {interrupted.Result}, {interrupted.ErrorMessage}, reset {HasFixtureReset(interrupted)}");
        Console.WriteLine("Cancelled at the prompt and during simulated settling. Both runs reset with no configuration completion.");

        await worker.LoadPlanAsync(programPath, timeout.Token);
        await worker.ApplyStationAndDutAsync(new StationProfile(new Dictionary<string, string>()),
            Dut, timeout.Token);
        var choices = new[] { "invalid", "Crossed", "Crossed", "Terminated", "Loopback" };
        var liveCapture = new List<MeasurementSampleEvent>();
        var full = await RespondAsync(worker, choices, cancelAtConfiguration: false, timeout.Token, liveCapture: liveCapture);
        Check(full.Result == RunResult.Passed, $"Full procedure returned {full.Result}. {full.ErrorMessage}\n"
            + string.Join("\n", full.Samples.Where(sample => sample.RowVerdict == "Fail").Select(sample => sample.ToDisplayLine())));
        var events = full.Events.Where(mark => mark.Name == "fixture.configuration").Select(mark => mark.Label).ToArray();
        Check(events.SequenceEqual(["Crossed", "Terminated", "Loopback"]), "Configuration order differs from the operator's choices.");
        Check(full.Events.Where(mark => mark.Name == "fixture.handoff").Select(mark => mark.Label).SequenceEqual(
            new[] { "Install self-test loopback / supplies off / 0 active routes", "Connect the DUT / supplies off / 0 active routes" }),
            "Fixture handoffs did not establish the expected supplies-off sequence.");
        Check(full.Events.Count(mark => mark.Name == "tables") == 1
              && full.Events.Count(mark => mark.Name == "case.route" && mark.Label?.StartsWith("rail-", StringComparison.Ordinal) == true) == 3,
            "Setup or station profile validation repeated within the run.");

        var rows = full.Samples.Where(sample => sample.RowVerdict is not null).ToArray();
        Check(rows.Length > 100 && rows.All(row => row.RowVerdict == "Pass" && row.Timestamp.Offset == TimeSpan.Zero
            && row.LimitLow != null && row.LimitHigh != null && row.StepRunId.HasValue), "Evaluated rows lost evidence.");
        Check(rows.Select(row => row.MetricKey).Distinct().Count() == rows.Length, "A result key collapsed multiple evaluated rows.");
        var score = rows.Single(row => row.MetricKey == "diff-response.curveScore");
        Check(score.LimitLow == 93 && score.LimitHigh == 99.9, "Score bounds were not preserved.");
        var captured = full.Samples.Where(sample => sample.StepRunId == score.StepRunId && sample.SampleIndex.HasValue).ToArray();
        var envelope = full.SpectrumEnvelopeResults.Single();
        bool IsScored(string? captureId, Guid? stepRunId)
        {
            return captureId == envelope.CaptureId && stepRunId == envelope.StepRunId;
        }

        var captures = full.Samples.Where(sample => sample.SampleIndex.HasValue).ToArray();
        var published = captures.Select(sample => (sample.StepRunId, sample.EffectiveMetricKey, sample.SampleIndex,
            sample.ElapsedMs, sample.Value, sample.CaptureCoordinateBasis));
        Check(liveCapture.Select(sample => (sample.StepRunId, sample.EffectiveMetricKey, sample.SampleIndex,
                sample.ElapsedMs, sample.Value, sample.CaptureCoordinateBasis))
            .SequenceEqual(published), "Live worker progress discarded or reordered capture points.");
        Check(liveCapture.Where(sample => !IsScored(sample.CaptureId, sample.StepRunId))
            .Select(sample => (sample.LimitLow, sample.LimitHigh)).SequenceEqual(captures
                .Where(sample => !IsScored(sample.CaptureId, sample.StepRunId)).Select(sample => (sample.LimitLow, sample.LimitHigh))),
            "Unscored capture limits changed between live progress and saved evidence.");
        Check(envelope.Verdict == "Pass" && envelope.Bands.Count == 3
            && captures.Count(sample => IsScored(sample.CaptureId, sample.StepRunId) && sample.LimitLow < sample.LimitHigh) == 1001,
            "The golden spectrum did not produce its band scores and overlay.");
        Check(full.Steps.Count(step => step.Passed
            && step.StepPath.Contains("/Waveform and curve results/", StringComparison.Ordinal)) == 2,
            "The nested result group did not produce both expected successful results.");
        Check(captured.Select(sample => sample.MetricKey).Distinct().Count() >= 20, "Shared execution lost capture dimensions.");
        Check(captured.GroupBy(sample => sample.MetricKey).All(trace =>
            trace.OrderBy(sample => sample.SampleIndex).First().Timestamp < trace.OrderBy(sample => sample.SampleIndex).Last().Timestamp),
            "Capture timestamps were collapsed at ingestion.");
        VerifyInstrumentResults(full, liveCapture);
        Check(VerifyLadder(full), "The baseline ladder should meet all per-point limits.");
        Check(captured.Single(sample => sample.MetricKey == "diff-response.capture.step-1.tracking" && sample.SampleIndex == 0)
            .CaptureCoordinateBasis == "Settling start"
            && captured.Single(sample => sample.MetricKey == "diff-response.capture.step-1.loaded" && sample.SampleIndex == 0)
                .CaptureCoordinateBasis == "Acquisition start", "Distinct capture origins were lost.");

        var reversed = await RespondAsync(worker, ["Loopback", "Terminated", "Crossed"], false, timeout.Token);
        Check(reversed.Result == RunResult.Passed && reversed.Events.Where(mark => mark.Name == "fixture.configuration")
            .Select(mark => mark.Label).SequenceEqual(new[] { "Loopback", "Terminated", "Crossed" }),
            "The next run did not reset configuration state.");
        await VerifyGatesAndBoundsAsync(worker, programPath, full, settings, timeout.Token);
        if (rows.Any(row => row.MetricKey == "pulse-decoder.decodedWord"))
            await VerifyMeasurementEvidenceAsync(worker, programPath, full, settings, timeout.Token);
        await SaveReportsAsync(full, settings, timeout.Token);
        Console.WriteLine($"Worker verified {full.Samples.Count} result rows, including {rows.Length} evaluated rows and {full.Samples.Count(sample => sample.IsCapture)} capture rows.");
    }

    public static async Task<int> SimulateAsync(string appDirectory, string dataDirectory, string[] responses)
    {
        var programPath = Path.GetFullPath(Path.Combine(appDirectory, "Programs", ProcedurePlan.PlanName));
        var workerPath = Path.GetFullPath(Path.Combine(appDirectory, OperatingSystem.IsWindows()
            ? "HardwareTest.OpenTap.Worker.exe" : "HardwareTest.OpenTap.Worker"));
        var settings = new AppSettings
        {
            DataDirectory = Path.GetFullPath(dataDirectory),
            OpenTapPluginDirectories = [Path.GetFullPath(Path.Combine(dataDirectory, "plugins", "AdvancedProcedure"))],
            UseMockVisa = true,
            ExportOpenTapResults = true,
            CrashEnabled = false,
        };
        using var worker = new OpenTapWorkerClient(settings, executablePath: workerPath);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await worker.LoadPlanAsync(programPath, timeout.Token);
        await worker.ApplyStationAndDutAsync(new StationProfile(new Dictionary<string, string>()),
            Dut, timeout.Token);
        var run = await RespondAsync(worker, responses, cancelAtConfiguration: false, timeout.Token);
        Console.WriteLine($"{run.Result} · {run.ErrorMessage}");
        foreach (var row in run.Samples.Where(row => row.RowVerdict == "Fail"))
            Console.WriteLine(row.ToDisplayLine());
        if (run.Samples.Any(row => row.RowVerdict is not null)) await SaveReportsAsync(run, settings, timeout.Token);
        return run.Result == RunResult.Passed ? 0 : 1;
    }

    private static async Task VerifyGatesAndBoundsAsync(
        OpenTapWorkerClient worker, string sourcePlan, OpenTapRunSummary baseline, AppSettings settings,
        CancellationToken cancellationToken)
    {
        var temp = Directory.CreateTempSubdirectory("hardwaretest-edited-tables-");
        try
        {
            var sourceTables = Path.Combine(Path.GetDirectoryName(sourcePlan)!, "tables", "advanced-procedure");
            var targetTables = temp.CreateSubdirectory(Path.Combine("tables", "advanced-procedure")).FullName;
            var stationPath = Path.Combine(targetTables, "station.json");
            var testPath = Path.Combine(targetTables, "tests.json");
            File.Copy(Path.Combine(sourceTables, "tests.json"), testPath);
            var station = ReadTable("station.json");
            var plan = Path.Combine(temp.FullName, ProcedurePlan.PlanName);
            File.Copy(sourcePlan, plan);
            await worker.LoadPlanAsync(plan, cancellationToken);
            var leak = Row(station, "routes", "rail-logic-leak");
            var normalLeak = leak["nominal"]!.GetValue<double>();
            leak["nominal"] = 0.5;
            File.WriteAllText(stationPath, station.ToJsonString());

            var failure = await worker.RunAsync(cancellationToken: cancellationToken);
            var failedRow = failure.Samples.Single(row => row.MetricKey == "rail-logic.groundLeak");
            Check(failure.Result == RunResult.Failed && failedRow.RowVerdict == "Fail" && failedRow.Value == 0.5
                && failedRow.LimitHigh == 0.08, "The failed rail limit was not preserved.");
            Check(HasFixtureReset(failure)
                && failure.Events.Count(mark => mark.Name == "case.route") == 1
                && !failure.Events.Any(mark => mark.Name == "fixture.confirmed"),
                "A failed station prerequisite did not gate dependent suites or reset the fixture.");
            Console.WriteLine("Station gate blocked downstream cases and recorded reset.");

            leak["nominal"] = normalLeak;
            var clock = Row(station, "routes", "dut-clock-lo");
            var normalClock = clock["nominal"]!.GetValue<double>();
            clock["nominal"] = 0.6;
            File.WriteAllText(stationPath, station.ToJsonString());
            var dutFailure = await RespondAsync(worker, [], false, cancellationToken);
            Check(dutFailure.Result == RunResult.Failed &&
                dutFailure.Samples.Any(row => row.MetricKey == "dut-clock.low" && row.RowVerdict == "Fail") &&
                dutFailure.Samples.Any(row => row.MetricKey == "dut-clock.high" && row.RowVerdict == "Pass") &&
                !dutFailure.Samples.Any(row => row.MetricKey.StartsWith("diff-", StringComparison.Ordinal)) &&
                HasFixtureReset(dutFailure), "A failed DUT prerequisite did not gate or reset.");
            Console.WriteLine("DUT gate blocked analog suites after both fixture handoffs.");

            clock["nominal"] = normalClock;
            File.WriteAllText(stationPath, station.ToJsonString());
            var tests = ReadTable("tests.json");
            var lower = Row(Row(tests, "cases", "diff-response"), "criteria", "curveScore");
            var upper = Row(Row(tests, "cases", "diff-margin"), "criteria", "curveScore");
            var lowerLimits = baseline.Samples.Single(row => row.MetricKey == "diff-response.curveScore");
            var upperLimits = baseline.Samples.Single(row => row.MetricKey == "diff-margin.curveScore");
            lower["low"] = lowerLimits.Value;
            upper["low"] = 90;
            upper["high"] = upperLimits.Value;
            File.WriteAllText(testPath, tests.ToJsonString());
            var choices = new[] { "Terminated", "Loopback", "Crossed" };
            var equality = await RespondAsync(worker, choices, false, cancellationToken);
            Check(equality.Result == RunResult.Passed && equality.Samples.Any(row => row.MetricKey == lowerLimits.MetricKey
                && row.RowVerdict == "Pass" && row.Value == row.LimitLow) && equality.Samples.Any(row =>
                    row.MetricKey == upperLimits.MetricKey && row.RowVerdict == "Pass" && row.Value == row.LimitHigh),
                "Inclusive bounds or rerun after prerequisite failure failed.");

            lower["low"] = lowerLimits.Value + 0.001;
            upper["high"] = upperLimits.Value - 0.001;
            File.WriteAllText(testPath, tests.ToJsonString());
            var outside = await RespondAsync(worker, choices, false, cancellationToken);
            Check(outside.Result == RunResult.Failed && outside.Samples.Any(row => row.MetricKey == lowerLimits.MetricKey
                && row.RowVerdict == "Fail" && row.Value < row.LimitLow) && outside.Samples.Any(row =>
                    row.MetricKey == upperLimits.MetricKey && row.RowVerdict == "Fail" && row.Value > row.LimitHigh)
                && outside.Events.Count(mark => mark.Name == "fixture.configuration") == 3,
                "Edited bounds did not produce mixed results while preserving independent fixture coverage.");
            await SaveReportsAsync(outside, settings, cancellationToken);
            Check(VerifyLadder(outside), "Aggregate-only failure changed the per-point ladder verdicts.");
            Console.WriteLine("Edited bounds passed at both endpoints and failed just outside each endpoint.");

            lower["low"] = lowerLimits.LimitLow!.Value;
            upper["low"] = upperLimits.LimitLow!.Value;
            upper["high"] = upperLimits.LimitHigh!.Value;
            var delta = Row(Row(tests, "cases", "diff-response"), "criteria", "referenceDelta");
            delta["low"] = 0.0;
            delta["high"] = 0.003;
            File.WriteAllText(testPath, tests.ToJsonString());
            var pointFailure = await RespondAsync(worker, choices, false, cancellationToken);
            Check(pointFailure.Result == RunResult.Failed && !VerifyLadder(pointFailure),
                "An asymmetric delta limit did not produce a plotted out-of-band point.");
            await SaveReportsAsync(pointFailure, settings, cancellationToken);
            Console.WriteLine("Asymmetric reference limits match the saved in-band and out-of-band ladder points.");

            Row(tests, "cases", "rail-logic")["routes"]![0] = "missing-matrix-route";
            File.WriteAllText(testPath, tests.ToJsonString());
            try
            {
                _ = HardwareTest.Examples.AdvancedProcedure.ProcedureTables.Load(targetTables);
                throw new InvalidOperationException("Malformed route unexpectedly passed inspection.");
            }
            catch (InvalidDataException error)
            {
                Check(error.Message.Contains("rail-logic", StringComparison.Ordinal), "Invalid route diagnosis omitted the case ID.");
                Console.WriteLine($"Malformed route rejected during inspection. {error.Message}");
            }
            var invalid = await worker.RunAsync(cancellationToken: cancellationToken);
            Check(invalid.Result == RunResult.Error && invalid.Samples.Count == 0, "Malformed route reached measurement.");

            JsonNode ReadTable(string name)
            {
                return JsonNode.Parse(File.ReadAllText(Path.Combine(sourceTables, name)))!;
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static JsonNode Row(JsonNode parent, string array, string id)
        => parent[array]!.AsArray().Single(item => item!["id"]!.GetValue<string>() == id)!;

    private static async Task SaveReportsAsync(OpenTapRunSummary summary, AppSettings settings, CancellationToken cancellationToken)
    {
        var store = new FileRunStore(Path.Combine(settings.DataDirectory, "runs"));
        var record = new TestRunRecord
        {
            RunId = summary.RunId,
            PlanId = "advanced-procedure",
            PlanName = summary.PlanName,
            DutSerial = summary.DutSerial,
            OperatorName = "Example verifier",
            StartedAt = summary.StartedAt,
            CompletedAt = summary.CompletedAt,
            Result = summary.Result,
            Commissioning = summary.Commissioning,
            CommissioningUses = summary.CommissioningUses,
            Steps = summary.Steps,
            Events = summary.Events,
            Samples = summary.Samples,
            SpectrumEnvelopes = summary.SpectrumEnvelopes,
            SpectrumEnvelopeResults = summary.SpectrumEnvelopeResults,
        };
        await store.SaveAsync(record, cancellationToken);
        var saved = await store.LoadAsync(record.RunId, cancellationToken);
        Check(saved?.Samples.Count == record.Samples.Count
              && saved.Samples.Zip(record.Samples).All(pair => pair.First.Timestamp == pair.Second.Timestamp
                  && pair.First.RowVerdict == pair.Second.RowVerdict && pair.First.Unit == pair.Second.Unit), "run.json changed row timestamps, verdicts or units.");
        var runDirectory = store.GetRunDirectory(record.RunId);
        var instrumentTables = record.Samples.Select(sample => sample.InstrumentResult?.Table).OfType<string>().Distinct()
            .Select(table => table + ".csv").ToList();
        if (instrumentTables.Count > 0) instrumentTables.Add("InstrumentComponents.Publications.csv");
        foreach (var table in new[] { "Capture.csv", "Evaluated.csv" }.Concat(instrumentTables))
            Check(Directory.EnumerateFiles(runDirectory, table, SearchOption.AllDirectories).Any(), $"Missing {table}.");

        using var reports = new TypstReportService(store, settings);
        var artifacts = await reports.GenerateReportsAsync(record, [ReportKinds.Status, ReportKinds.Certification],
            history: null, cancellationToken);
        Check(artifacts.Count == 2 && artifacts.All(report => new FileInfo(report.PdfPath).Length > 0), "Report generation failed.");
        if (instrumentTables.Count > 0)
        {
            var samples = record.Samples;
            var plotPolicy = ReportPlotPolicy.FromSettings(settings);
            try
            {
                // Exercise every typed representation in a focused preview while the saved reports keep the full run and its shared cap.
                record.Samples = [.. samples.Where(sample => !sample.IsCapture || sample.CaptureCoordinateBasis?.StartsWith("InstrumentComponents ", StringComparison.Ordinal) == true)];
                foreach (var artifact in artifacts)
                {
                    Check(artifact.PlotPolicy == plotPolicy, $"The {artifact.Kind} PDF lost the configured plot policy.");
                    using var fullPdf = MiPdf.PdfDocument.Open(artifact.PdfPath);
                    var fullText = MiPdf.Text.PdfTextExtractor.ExtractText(fullPdf);
                    Check(fullText.Contains($"Rendered {plotPolicy.TypedCap} of", StringComparison.Ordinal)
                        && fullText.Contains("omitted by the plot cap", StringComparison.Ordinal), $"The {artifact.Kind} PDF lost shared plot-limit evidence.");
                    using var typedPdf = MiPdf.PdfDocument.Open(await reports.CompileReportAsync(record, artifact.Kind, cancellationToken));
                    var typedText = MiPdf.Text.PdfTextExtractor.ExtractText(typedPdf);
                    var missing = new[] { "Simulation evidence", "2500 samples", "1250 intervals", "1001 nominal peaks", "Acquisition time (µs)", "Frequency (kHz)",
                        "SpectrumAnalyzerFetchTrace (dBm)", "SpectrumAnalyzerFetchSpectrum (dBV)", "Received" }
                        .Where(label => !typedText.Contains(label, StringComparison.Ordinal)).ToArray();
                    Check(missing.Length == 0, $"The {artifact.Kind} typed plot preview omitted {string.Join(", ", missing)}.");
                }
            }
            finally { record.Samples = samples; }
        }
        Console.WriteLine($"Run evidence and PDFs in {runDirectory}");
    }

    private static async Task<OpenTapRunSummary> InterruptConfigurationAsync(
        OpenTapWorkerClient worker, string sourcePlan, CancellationToken cancellationToken)
    {
        var temporary = Directory.CreateTempSubdirectory("hardwaretest-interrupted-configuration-");
        try
        {
            var sourceTables = Path.Combine(Path.GetDirectoryName(sourcePlan)!, "tables", "advanced-procedure");
            var targetTables = temporary.CreateSubdirectory(Path.Combine("tables", "advanced-procedure")).FullName;
            foreach (var file in new[] { "station.json", "tests.json" })
                File.Copy(Path.Combine(sourceTables, file), Path.Combine(targetTables, file));
            var plan = Path.Combine(temporary.FullName, ProcedurePlan.PlanName);
            File.Copy(sourcePlan, plan);
            // Allow the test to observe asynchronous progress and issue a real Worker abort during settling.
            SetMeasurementSetting(plan, "config-crossed", nameof(HardwareTest.Examples.AdvancedProcedure.ConfigurationMeasurementStep.SimulatedSettleMilliseconds), 10000);
            await worker.LoadPlanAsync(plan, cancellationToken);
            await worker.ApplyStationAndDutAsync(new StationProfile(new Dictionary<string, string>()),
                Dut, cancellationToken);
            return await RespondAsync(worker, ["Crossed"], cancelAtConfiguration: false, cancellationToken, abortAfterConfigurationStarts: true);
        }
        finally
        {
            temporary.Delete(recursive: true);
        }
    }

    private static async Task<OpenTapRunSummary> RespondAsync(
        OpenTapWorkerClient worker, IEnumerable<string> choices, bool cancelAtConfiguration, CancellationToken cancellationToken,
        bool abortAfterConfigurationStarts = false, List<MeasurementSampleEvent>? liveCapture = null)
    {
        // Only the two scripted fixture handoffs are permitted in this isolated mock exercise.
        var handoffs = new Queue<Guid>();
#if ADVANCED_FIXTURE
        handoffs.Enqueue(new Guid("d2a08242-6731-14bf-17eb-ba873abad0fb"));
        handoffs.Enqueue(new Guid("535b38f5-d008-40d8-d4d6-f06e41c91016"));
#else
        handoffs.Enqueue(ProcedurePlan.ProductStepId("loopback-prompt"));
        handoffs.Enqueue(ProcedurePlan.ProductStepId("dut-prompt"));
#endif
        using var inputs = choices.GetEnumerator();
        var requests = new HashSet<string>(StringComparer.Ordinal);
        var abortRequested = 0;
        var run = worker.RunAsync(new CallbackProgress(progress =>
        {
            if (abortAfterConfigurationStarts && progress.Event?.Name == "fixture.configuration.started"
                && Interlocked.Exchange(ref abortRequested, 1) == 0)
            {
                worker.Abort();
            }
            if (progress.CaptureSamples is { } captured)
                liveCapture?.AddRange(captured);
        }), cancellationToken);
        while (!run.IsCompleted)
        {
            if (Volatile.Read(ref abortRequested) != 0)
                return await run;

            if (worker.PendingInteraction is { } request && requests.Add(request.Id))
            {
                if (request.RequiresDeliberateConfirmation && (request.Restoration is not null || request.Severity != OperatorPromptSeverity.Safety
                    || request.Fields.Count != 0 || !handoffs.TryDequeue(out var step) || step != request.ProducerStepId))
                {
                    worker.Abort();
                    throw new InvalidDataException($"Unscripted fixture acknowledgement at {request.ProducerStepId}.");
                }
                if (request.Fields.Count == 0)
                {
                    worker.Resume(OperatorInteractionResponse.Continue(request.Id));
                }
                else if (cancelAtConfiguration)
                {
                    worker.Resume(OperatorInteractionResponse.Cancel(request.Id));
                }
                else
                {
                    Check(inputs.MoveNext(), $"Unexpected operator request: {request.Message}");
                    worker.Resume(OperatorInteractionResponse.Continue(request.Id, new() { [request.Fields.Single().Id] = inputs.Current }));
                }
            }

            _ = await Task.WhenAny(run, Task.Delay(15, cancellationToken));
            cancellationToken.ThrowIfCancellationRequested();
        }

        return await run;
    }

    private sealed class CallbackProgress(Action<OpenTapProgress> receive) : IProgress<OpenTapProgress>
    {
        public void Report(OpenTapProgress value) => receive(value);
    }

    private static bool HasFixtureReset(OpenTapRunSummary summary)
        => summary.Events.Any(mark => mark.Name == "fixture.reset" && mark.Label == "supplies off / 0 active routes");

    private static bool VerifyLadder(OpenTapRunSummary run)
    {
        var golden = run.Samples.Where(sample => sample.MetricKey == "diff-response.capture.ladder.golden").ToArray();
        var measured = run.Samples.Where(sample => sample.MetricKey == "diff-response.capture.ladder.measured").ToArray();
        Check(golden.Length == measured.Length && measured.Length > 1, "The two ladder traces are incomplete.");
        var allWithin = true;
        foreach (var (reference, observed) in golden.Zip(measured))
        {
            var delta = run.Samples.Single(sample => sample.MetricKey == $"diff-response.step-{observed.SampleIndex + 1}.referenceDelta");
            var within = observed.Value >= observed.LimitLow && observed.Value <= observed.LimitHigh;
            Check(reference.SampleIndex == observed.SampleIndex && observed.ElapsedMs is null
                && observed.CaptureCoordinateBasis == reference.CaptureCoordinateBasis
                && observed.CaptureCoordinateBasis == "diff-response stimulus ladder [0.2, 0.45, 0.8, 1.2, 1.6]"
                && observed.LimitLow == reference.Value - delta.LimitHigh
                && observed.LimitHigh == reference.Value - delta.LimitLow
                && delta.Value == reference.Value - observed.Value
                && within == (delta.RowVerdict == "Pass"), "A plotted ladder point differs from the scorer's limits or verdict.");
            allWithin &= within;
        }

        return allWithin;
    }

    private static IEnumerable<OpenTapStepNode> Flatten(OpenTapStepNode node)
        => node.Children.SelectMany(Flatten).Prepend(node);

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
