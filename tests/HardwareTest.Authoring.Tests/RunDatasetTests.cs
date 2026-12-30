using System.Text.Json;
using System.Text.Json.Nodes;
using HardwareTest.Authoring;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Serialization;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Host.Worker;
using HardwareTest.OpenTap.Plugins.Basic;
using Xunit;

namespace HardwareTest.Authoring.Tests;

[Collection("AuthoringOpenTap")]
public sealed class RunDatasetTests
{
    [Fact]
    public void Recording_keeps_skips_but_never_binds_them_as_formula_inputs()
    {
        var producer = Guid.NewGuid();
        var run = new TestRunRecord
        {
            Samples =
            [
                new() { ProducerStepId = producer, MetricKey = "rail", RowVerdict = "Skipped", Value = 99, SkipReason = "Optional" },
                new() { ProducerStepId = producer, MetricKey = "rail", RowVerdict = "Pass", Value = 1 }
            ],
        };
        Assert.Equal(1, Assert.Single(RunDatasetBinder.SeriesByMetric(run)["rail"]).Value);
        Assert.Equal(1, Assert.Single(Assert.Single(RunDatasetBinder.SeriesForProducer(run, "rail", producer))).Value);
        Assert.Equal(2, run.Samples.Count);
    }

    /// The step that recorded the skip shows that the second repeat ran, but it is not another publisher of the channel.
    [Fact]
    public void A_skip_proves_its_repeat_but_is_no_result_of_the_channel()
    {
        var (step, loop) = (Guid.NewGuid(), Guid.NewGuid());
        StoredSample Row(Guid producer, int repeat, double value) => new() { ProducerStepId = producer, StepRunId = Guid.NewGuid(), LoopRunId = loop, LoopPath = "Repeat", IterationIndex = repeat, Channel = "VDC", Value = value };
        var skip = Row(Guid.NewGuid(), 2, double.NaN);
        (skip.IsScalar, skip.MetricKey, skip.RowVerdict, skip.SkipReason) = (true, "VDC", "N/A", "No fixture");
        var recording = new RecordingIndex(new TestRunRecord { Samples = [Row(step, 1, 4), skip] });
        Assert.Equal(4, Assert.Single(recording.Named("VDC")).Value);
        RunDatasetBinder.RequireOneProducer(recording, "VDC", _ => false, []);
        Assert.Equal([1, 2], recording.RepeatsOf([step], ["VDC"]).Select(repeat => repeat.Iteration));
    }

    [Fact]
    public void Diagnostic_sample_preview_retains_its_original_scope_and_refuses_inconsistent_evidence()
    {
        var directory = NewTempDir();
        try
        {
            var path = Path.Combine(directory, "run.json");
            var source = JsonNode.Parse(File.ReadAllBytes(Path.Combine(FindRepoRoot(), "tests", "fixtures", "schema", "run-v5.json")))!;
            source["executionScope"] = RunExecutionScopes.DiagnosticSelection;
            File.WriteAllText(path, source.ToJsonString());
            _ = Assert.Throws<AuthoringWorkspaceException>(() => RunDatasetCatalog.Load(path));
            source["schemaVersion"] = 6;
            File.WriteAllText(path, source.ToJsonString());
            var recording = RunDatasetCatalog.Load(path);
            Assert.True(recording.Run.IsDiagnosticSelection);
            Assert.NotEmpty(RunDatasetBinder.SeriesByMetric(recording.Run));
            recording.Run.ExecutionScope = RunExecutionScopes.FullSuite;
            Assert.Contains("Diagnostic selection", recording.Identity!.DisplayDetails, StringComparison.Ordinal);
            source["attestations"] = new JsonArray(new JsonObject());
            File.WriteAllText(path, source.ToJsonString());
            _ = Assert.Throws<AuthoringWorkspaceException>(() => RunDatasetCatalog.Load(path));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void Loaded_recording_identity_stays_with_the_ingested_snapshot_when_compatibility_model_changes()
    {
        var dataset = RunDatasetCatalog.Load(Path.Combine(FindRepoRoot(), "tests", "fixtures", "schema", "run-v4.json"));
        var identity = Assert.IsType<RecordingIdentity>(dataset.Identity);
        Assert.Equal(dataset.Run.RunId, identity.RunId);
        Assert.Equal(dataset.Run.DutSerial, identity.DutSerial);
        Assert.Equal(dataset.Run.StartedAt, identity.StartedAt);
        Assert.Equal(dataset.Run.Samples.Count, identity.SampleCount);
        var originalDetails = identity.DisplayDetails;
        dataset.Run.RunId = "mutated compatibility run";
        dataset.Run.DutSerial = "mutated device";
        dataset.Run.StartedAt = DateTimeOffset.UtcNow;
        dataset.Run.Samples.Clear();
        Assert.Equal(originalDetails, dataset.Identity.DisplayDetails);
        Assert.DoesNotContain("mutated", dataset.Identity.DisplayDetails);
    }

    [Theory]
    [InlineData("run-v4.json", 4, true)]
    [InlineData("run-v5.json", 5, false)]
    public void Load_supported_fixture_exposes_vdc_series_and_preserves_schema_read_only_status(string fixture, int version, bool readOnly)
    {
        var dataset = RunDatasetCatalog.Load(Path.Combine(FindRepoRoot(), "tests", "fixtures", "schema", fixture));
        var series = RunDatasetBinder.SeriesByMetric(dataset.Run);
        Assert.True(series.ContainsKey("VDC"));
        Assert.Equal(10, Assert.Single(series["VDC"]).Value);
        Assert.Equal(readOnly, dataset.Run.IsSchemaReadOnly);
        Assert.Equal(version, dataset.Run.StoredSchemaVersion);
    }

    [Fact]
    public void Historical_read_only_recording_previews_samples_and_formula_while_future_schema_stays_blocked()
    {
        var source = Path.Combine(FindRepoRoot(), "tests", "fixtures", "authoring", "recordings", "sample", "mean-vdc", "run.json");
        var bytes = File.ReadAllBytes(source);
        var recording = RunDatasetCatalog.Load(source).Run;
        Assert.True(recording.IsSchemaReadOnly);
        Assert.Equal(4, recording.StoredSchemaVersion);
        var draft = AuthoringRecipeCatalog.Apply(MockDmmDraftFixture.Create("sample"), AuthoringRecipeIds.Acquire);
        draft = AuthoringRecipeCatalog.Apply(draft, AuthoringRecipeIds.Formula);
        var tiles = BoardPreviewBuilder.Build(draft, recording);
        Assert.Equal(2, tiles.Count);
        Assert.All(tiles, tile => Assert.NotEmpty(tile.Preview.CannedSamples));
        Assert.Equal(new[] { 1d, 3d }, tiles[0].Preview.CannedSamples);
        Assert.Equal(2, tiles[1].Preview.CannedValue);
        Assert.True(recording.IsSchemaReadOnly);
        Assert.Equal(bytes, File.ReadAllBytes(source));

        var temporary = NewTempDir();
        try
        {
            var future = JsonNode.Parse(bytes)!;
            future["schemaVersion"] = 999;
            var path = Path.Combine(temporary, "run.json");
            File.WriteAllText(path, future.ToJsonString());
            var futureBytes = File.ReadAllBytes(path);
            var unsupported = RunDatasetCatalog.Load(path).Run;
            Assert.All(BoardPreviewBuilder.Build(draft, unsupported), tile =>
            {
                Assert.Empty(tile.Preview.CannedSamples);
                Assert.Contains("Unsupported recording schema 999", tile.Preview.Note);
            });
            Assert.Equal(futureBytes, File.ReadAllBytes(path));
        }
        finally { Directory.Delete(temporary, recursive: true); }
    }

    [Fact]
    public void Mean_vdc_golden_evals_to_two()
    {
        var dataset = RunDatasetCatalog.Load(
            Path.Combine(FindRepoRoot(), "tests", "fixtures", "authoring", "recordings", "sample", "mean-vdc", "run.json"));
        Assert.True(string.IsNullOrWhiteSpace(dataset.Run.DutSerial));
        var draft = FormulaDraft("sample");
        var result = Assert.Single(FormulaDatasetEval.EvaluateProgram(draft, dataset.Run));
        Assert.Equal(2, result.Value);
        Assert.Equal("VDC.mean", result.EffectiveMetricKey);
    }

    [Fact]
    public void Missing_channel_fails_eval()
    {
        var run = new TestRunRecord
        {
            PlanId = "sample",
            Samples =
            [
                new StoredSample { Channel = "other", MetricKey = "other", Value = 1 },
            ],
        };
        var ex = Assert.Throws<AuthoringWorkspaceException>(
            () => FormulaDatasetEval.EvaluateProgram(FormulaDraft("sample"), run));
        Assert.Contains(AuthoringCompileCodes.FormulaEval, ex.Message, StringComparison.Ordinal);
        Assert.Contains("VDC", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Mean_without_threshold_fails_missing_limits()
    {
        var run = new TestRunRecord
        {
            PlanId = "sample",
            Samples =
            [
                new StoredSample { Channel = "VDC", MetricKey = "VDC", Value = 1 },
                new StoredSample { Channel = "VDC", MetricKey = "VDC", Value = 3 },
            ],
        };
        var draft = FormulaDraft("sample") with
        {
            Measure =
            [
                Acquire(),
                new MetricNode(new MetricDraft(
                    "Formula",
                    "VDC.mean",
                    PresentationRoles.Scalar,
                    "V",
                    null,
                    null,
                    new ExpressionAlgorithm(["VDC"], "mean(VDC)"))),
            ],
        };
        var ex = Assert.Throws<AuthoringWorkspaceException>(() => FormulaDatasetEval.EvaluateProgram(draft, run));
        Assert.Contains(AuthoringCompileCodes.MissingLimits, ex.Message, StringComparison.Ordinal);
    }

    /// The Operator always writes these names. Another tool may leave them empty with null.
    [Fact]
    public void Names_that_a_recording_leaves_empty_with_null_can_be_read()
    {
        var root = AuthoringBuildSnapshotTests.Temp();
        try
        {
            var path = Path.Combine(root, "run.json");
            var written = new TestRunRecord { PlanId = "sample", Samples = [new StoredSample { Channel = "name", StepPath = "name", MetricKey = "VDC", Value = 3 }] };
            File.WriteAllText(path, JsonSerializer.Serialize(written, AppJsonContext.Default.TestRunRecord).Replace("\"name\"", "null", StringComparison.Ordinal));
            var dataset = RunDatasetCatalog.Load(path);
            var draft = FormulaDraft("sample") with
            {
                Measure = [Acquire(), new MetricNode(new MetricDraft("Peak", "peak", PresentationRoles.Scalar, "V", new LimitSpec(null, 5, null), null, new ExpressionAlgorithm(["VDC"], "max(VDC)")))],
            };
            // The editor reads a copy that it makes from the text of the file.
            foreach (var run in new[] { dataset.Run, dataset.RecordingSnapshot!.Restore() })
                Assert.Equal(3, Assert.Single(FormulaDatasetEval.EvaluateProgram(draft, run)).Value);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Transfer_function_evals_on_elapsed_recording()
    {
        var dataset = RunDatasetCatalog.Load(
            Path.Combine(FindRepoRoot(), "tests", "fixtures", "authoring", "tf", "vdc-elapsed", "run.json"));
        var draft = new ProgramDraft(
            "tf",
            new ProgramSidecar { DisplayName = "tf" },
            [],
            [],
            [
                Acquire(),
                new MetricNode(new MetricDraft(
                    "Filter",
                    "VDC.filt",
                    PresentationRoles.Timeseries,
                    "V",
                    null,
                    null,
                    new TransferFunctionAlgorithm("VDC", [0.5, 0.5], [1], 0.005, "filter"))),
            ],
            new CleanupPolicy(false, "DMM"));
        var results = FormulaDatasetEval.EvaluateProgram(draft, dataset.Run);
        Assert.Equal(8, results.Count);
        Assert.Equal(0.5, results[0].Value);
        Assert.Equal(0.5, results[1].Value);
        var preview = MetricPreviewBuilder.From(
            ((MetricNode)draft.Measure[1]).Metric,
            null,
            RunDatasetBinder.SeriesByMetric(dataset.Run));
        Assert.Equal(0.5, preview.CannedSamples[0]);
        Assert.DoesNotContain("needs Area", preview.Note ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public void Future_schema_loads_read_only_without_overwrite()
    {
        var src = Path.Combine(FindRepoRoot(), "tests", "fixtures", "schema", "run-v999-future.json");
        var dest = Path.Combine(NewTempDir(), "run.json");
        File.Copy(src, dest);
        var before = File.ReadAllText(dest);
        var dataset = RunDatasetCatalog.Load(dest);
        Assert.True(dataset.Run.IsSchemaReadOnly);
        Assert.Equal(999, dataset.Run.StoredSchemaVersion);
        Assert.Equal(before, File.ReadAllText(dest));
    }

    [Theory]
    [InlineData("run-v0-legacy.json")]
    [InlineData("run-v1.json")]
    public void Unsupported_recording_is_rejected_without_changing_bytes(string fixture)
    {
        var path = Path.Combine(NewTempDir(), "run.json");
        File.Copy(Path.Combine(FindRepoRoot(), "tests", "fixtures", "schema", fixture), path);
        var before = File.ReadAllBytes(path);
        var error = Assert.Throws<AuthoringWorkspaceException>(() => RunDatasetCatalog.Load(path));
        Assert.Contains("Unsupported", error.Message, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    internal static TestRunRecord WorkerFailure(bool deliveryFailed, bool skipped = false)
    {
        var selection = OpenTapRunAdmission.Capture(Guid.NewGuid(), null, [], false, null, true).Evidence;
        var run = new TestRunRecord
        {
            RunId = "attempt",
            PlanId = "sample",
            ExecutionScope = selection.ExecutionScope,
            Selection = selection,
            StartedAt = DateTimeOffset.UnixEpoch,
            CompletedAt = DateTimeOffset.UnixEpoch.AddSeconds(1),
            Result = deliveryFailed && skipped ? RunResult.Skipped : RunResult.Error,
        };
        var sample = skipped
            ? new StoredSample { Channel = "VDC", RowVerdict = "Skipped", Value = double.NaN, SkipReason = "No adapter" }
            : new StoredSample { Channel = "VDC", Value = 10 };
        sample.Timestamp = run.StartedAt;
        if (deliveryFailed)
        {
            run.WorkerDeliveryResult = skipped ? RunResult.Skipped : RunResult.Passed;
            run.ErrorMessage = "Worker delivery failed.";
            run.Samples = [sample];
        }
        else
        {
            using var recovery = new WorkerProgressRecovery(run.RunId, 1, 1, () => new MemoryStream());
            recovery.Receive(new() { Message = "Reading", Sample = MeasurementSampleEvent.FromStored(sample) });
            run.WorkerLoss = recovery.Recover();
        }
        return run;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Skipped_simulation_evidence_survives_worker_failure_without_becoming_a_recording(bool deliveryFailed)
    {
        var root = CopyTemplateWorkspace();
        try
        {
            var workspace = AuthoringWorkspaceLoader.Load(root);
            var directory = Directory.CreateDirectory(Path.Combine(RunDatasetCatalog.ResolveRecordingsRoot(workspace), "attempt"));
            var path = Path.Combine(directory.FullName, "run.json");
            var run = WorkerFailure(deliveryFailed, skipped: true);
            run.SchemaVersion = SchemaVersions.SkippedObservations;
            run.Simulation = new("native-gpib", new string('a', 64), "meter-id");
            var bytes = JsonSerializer.SerializeToUtf8Bytes(run, AppJsonContext.Default.TestRunRecord);
            File.WriteAllBytes(path, bytes);
            var loaded = RunDatasetCatalog.Load(path).Run;
            Assert.Equal(run.Simulation, loaded.Simulation);
            if (deliveryFailed)
            {
                Assert.Equal(RunResult.Skipped, loaded.WorkerDeliveryResult);
                var line = Assert.Single(loaded.Samples).ToDisplayLine();
                Assert.Contains("VDC — Skipped (No adapter)", line);
                Assert.DoesNotContain("NaN", line);
            }
            else
            {
                Assert.Empty(loaded.Samples);
                var recovered = Assert.Single(loaded.WorkerLoss!.Frames).Sample!;
                Assert.True(recovered.Skipped);
                Assert.Equal("No adapter", recovered.SkipReason);
            }

            Assert.Empty(RunDatasetCatalog.List(workspace));
            var error = Assert.Throws<AuthoringWorkspaceException>(() => RunDatasetCatalog.Import(workspace, path, "captured", "sample"));
            Assert.Contains("worker failure", error.Message, StringComparison.OrdinalIgnoreCase);
            _ = Assert.Throws<AuthoringWorkspaceException>(() => RunDatasetBinder.SeriesByMetric(loaded));
            _ = Assert.Throws<AuthoringWorkspaceException>(() => RunDatasetBinder.SeriesForProducer(loaded, "VDC", Guid.NewGuid()));
            Assert.Equal(bytes, File.ReadAllBytes(path));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Import_rejects_worker_loss_before_copying_a_recording(bool deliveryFailed)
    {
        var root = CopyTemplateWorkspace();
        try
        {
            var workspace = AuthoringWorkspaceLoader.Load(root);
            var path = Path.Combine(root, "run.json");
            var run = WorkerFailure(deliveryFailed);
            File.WriteAllText(path, JsonSerializer.Serialize(run, AppJsonContext.Default.TestRunRecord));
            Assert.True(RunDatasetCatalog.Load(path).Run.HasWorkerLoss);

            var error = Assert.Throws<AuthoringWorkspaceException>(() => RunDatasetCatalog.Import(workspace, path, "captured", "sample"));
            Assert.Contains("worker failure", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.False(Directory.Exists(RunDatasetCatalog.ResolveRecordingsRoot(workspace)));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Loaded_worker_failure_preserves_diagnostics_but_cannot_supply_preview_samples(bool deliveryFailed)
    {
        var root = NewTempDir();
        try
        {
            var path = Path.Combine(root, "run.json");
            File.WriteAllText(path, JsonSerializer.Serialize(WorkerFailure(deliveryFailed), AppJsonContext.Default.TestRunRecord));
            var run = RunDatasetCatalog.Load(path).Run;
            Assert.True(run.HasWorkerLoss);
            if (deliveryFailed) Assert.Equal(10, Assert.Single(run.Samples).Value);
            else Assert.Equal(1, run.WorkerLoss!.RetainedSamples);

            var draft = AuthoringRecipeCatalog.Apply(MockDmmDraftFixture.Create("sample"), AuthoringRecipeIds.Acquire);
            var tile = Assert.Single(BoardPreviewBuilder.Build(draft, run));
            Assert.Empty(tile.Preview.CannedSamples);
            Assert.Contains("worker failure", tile.Preview.Note, StringComparison.OrdinalIgnoreCase);
            Assert.False(RunDatasetCatalog.CanPreviewSamples(run));
            var error = Assert.Throws<AuthoringWorkspaceException>(() => FormulaDatasetEval.EvaluateProgram(FormulaDraft("sample"), run));
            Assert.Contains("worker failure", error.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Loaded_worker_failure_cannot_supply_procedure_row_results(bool deliveryFailed)
    {
        var root = NewTempDir();
        try
        {
            var planPath = Path.Combine(root, "sample.TapPlan");
            var plan = new global::OpenTap.TestPlan();
            var procedure = new RecordedRowProcedure();
            procedure.ChildTestSteps.Add(new RecordedRowProcedure());
            plan.ChildTestSteps.Add(procedure);
            plan.Save(planPath);
            _ = Directory.CreateDirectory(Path.Combine(root, "tables"));
            File.WriteAllText(Path.Combine(root, "tables", "cases.json"), """
                {"cases":[{"id":"rail","criteria":[{"id":"voltage","unit":"V","low":1,"high":3}]}]}
                """);
            var manifest = new AuthoringManifest { ProgramAssets = { ["sample"] = ["tables/cases.json"] } };
            var editor = new ProcedureEditorSession(new PlanCompiler().Load(planPath), planPath, manifest);
            Assert.True(editor.CanEdit, editor.InspectionReason);
            var row = Assert.Single(editor.Items(true, "voltage"));
            var path = Path.Combine(root, "run.json");
            var ordinary = new TestRunRecord
            {
                RunId = "complete",
                PlanId = "sample",
                Result = RunResult.Passed,
                StartedAt = DateTimeOffset.UnixEpoch,
                CompletedAt = DateTimeOffset.UnixEpoch.AddSeconds(1),
                Samples =
                [
                    new() { MetricKey = "rail.voltage", Unit = "V", Value = 4, RowVerdict = "Pass" },
                    new() { MetricKey = "rail.capture.raw", SampleIndex = 0, IsCapture = true },
                    new() { MetricKey = "rail.capture.raw", SampleIndex = 1, IsCapture = true }
                ]
            };
            File.WriteAllText(path, JsonSerializer.Serialize(ordinary, AppJsonContext.Default.TestRunRecord));
            Assert.Contains("Recorded Pass · draft band [1, 3] Fail · 2 capture points", editor.RecordedResults(row, RunDatasetCatalog.Load(path)));

            var failure = WorkerFailure(deliveryFailed);
            if (deliveryFailed) failure.Samples = ordinary.Samples;
            File.WriteAllText(path, JsonSerializer.Serialize(failure, AppJsonContext.Default.TestRunRecord));
            var loaded = RunDatasetCatalog.Load(path);
            Assert.Null(editor.RecordedResults(row, loaded));
            // A missing summary has no scored rows. Even a stale selection must short-circuit before step lookup.
            var removedStep = editor.Steps()[0] with { Id = Guid.NewGuid().ToString() };
            Assert.Null(editor.RecordedResults(removedStep, loaded));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Workspace_refresh_drops_worker_failure_at_selected_path_and_keeps_other_recordings(bool deliveryFailed)
    {
        var root = CopyTemplateWorkspace();
        var vm = new AuthoringWorkspaceViewModel();
        try
        {
            var draft = AuthoringRecipeCatalog.Apply(MockDmmDraftFixture.Create("sample"), AuthoringRecipeIds.Acquire);
            new PlanCompiler().Save(draft, Path.Combine(root, "sample.TapPlan"));
            var workspace = AuthoringWorkspaceLoader.Load(root);
            var source = Path.Combine(root, "run.json");
            var valid = new TestRunRecord { RunId = "attempt", PlanId = "sample", Samples = [new StoredSample { Channel = "VDC", Value = 2 }] };
            File.WriteAllText(source, JsonSerializer.Serialize(valid, AppJsonContext.Default.TestRunRecord));
            var selected = RunDatasetCatalog.Import(workspace, source, "attempt", "sample");
            vm.Open(root);
            vm.StopRecovery();
            vm.SelectDataset(0);
            Assert.Equal(selected.Path, vm.SelectedDataset!.Path);

            var failure = JsonSerializer.SerializeToUtf8Bytes(WorkerFailure(deliveryFailed), AppJsonContext.Default.TestRunRecord);
            File.WriteAllBytes(selected.Path, failure);
            var other = RunDatasetCatalog.Import(workspace, Path.Combine(FindRepoRoot(), "tests", "fixtures", "authoring", "recordings", "sample", "mean-vdc", "run.json"), "other", "sample");
            Assert.True(await vm.RefreshRecordingsAsync());
            Assert.Null(vm.SelectedDataset);
            Assert.Equal(other.Path, Assert.Single(vm.Datasets).Path);
            Assert.Equal(other.Path, Assert.Single(RunDatasetCatalog.List(workspace)).Path);
            vm.SelectDataset(0);
            Assert.Equal(new[] { 1d, 3d }, Assert.Single(vm.BoardTiles).Preview.CannedSamples);
            Assert.Equal(failure, File.ReadAllBytes(selected.Path));
        }
        finally
        {
            vm.StopRecovery();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Template_workspace_lists_no_recordings()
    {
        var workspace = AuthoringWorkspaceLoader.Load(Path.Combine(FindRepoRoot(), "plans", "opentap"));
        Assert.Empty(RunDatasetCatalog.List(workspace));
    }

    [Fact]
    public void List_includes_run_without_dut_serial()
    {
        var root = CopyTemplateWorkspace();
        var dest = Path.Combine(root, "recordings", "sample", "mean-vdc");
        _ = Directory.CreateDirectory(dest);
        File.Copy(
            Path.Combine(FindRepoRoot(), "tests", "fixtures", "authoring", "recordings", "sample", "mean-vdc", "run.json"),
            Path.Combine(dest, "run.json"));
        var workspace = AuthoringWorkspaceLoader.Load(root);
        var dataset = Assert.Single(RunDatasetCatalog.List(workspace));
        Assert.True(string.IsNullOrWhiteSpace(dataset.Run.DutSerial));
        Assert.Equal("sample", dataset.Run.PlanId);
    }

    [Fact]
    public void Extra_metric_keys_are_kept()
    {
        var run = new TestRunRecord
        {
            Samples =
            [
                new StoredSample { Channel = "VDC", MetricKey = "VDC", Value = 1 },
                new StoredSample { Channel = "extra", MetricKey = "extra", Value = 9 },
            ],
        };
        var series = RunDatasetBinder.SeriesByMetric(run);
        Assert.Contains("VDC", series.Keys);
        Assert.Contains("extra", series.Keys);
    }

    /// Every sample has another display name. Each name finds all samples of the channel, and they share one list, so the cost does not grow with names times samples.
    [Fact]
    public void Many_display_names_of_one_channel_share_its_samples()
    {
        var step = Guid.NewGuid();
        var samples = Enumerable.Range(0, 5000).Select(index => new StoredSample { Channel = "V", MetricKey = $"V{index}", Value = index, ElapsedMs = index * 5, ProducerStepId = step, StepRunId = step }).ToList();
        var series = RunDatasetBinder.SeriesByMetric(new TestRunRecord { Samples = samples });
        Assert.Equal(5001, series.Count);
        Assert.Equal(samples, series["V"]);
        Assert.All(series.Values, named => Assert.Same(series["V"], named));
    }

    /// Two channels with the same thousands of display names. Such a name does not say which channel is meant, so it finds nothing to read.
    [Fact]
    public void Names_that_belong_to_the_same_two_channels_share_their_samples()
    {
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
        var samples = Enumerable.Range(0, 4000).Select(index => new StoredSample
        {
            Channel = index % 2 == 0 ? "V" : "I", MetricKey = $"M{index / 2}", Value = index, ProducerStepId = index % 2 == 0 ? first : second, StepRunId = index % 2 == 0 ? first : second
        }).ToList();
        var run = new TestRunRecord { Samples = samples };
        var recording = new RecordingIndex(run);
        Assert.Equal(samples, recording.Named("M0"));
        Assert.Same(recording.Named("M0"), recording.Named("m1999"));
        var series = RunDatasetBinder.SeriesByMetric(run);
        Assert.Equal(samples.Where(sample => sample.Channel == "V"), series["V"]);
        Assert.Equal(samples.Where(sample => sample.Channel == "I"), series["I"]);
        Assert.Empty(series["M0"]);
    }

    private static MetricNode Acquire() => new(new MetricDraft("Acquire", "VDC", PresentationRoles.Timeseries, "V", null, null,
        new MeasureSource("DMM", AuthoringFunctionIds.BasicAcquireVoltage, new Dictionary<string, string> { ["SampleCount"] = "8", ["IntervalMs"] = "5" })));

    private static ProgramDraft FormulaDraft(string planId)
        => new(
            planId,
            new ProgramSidecar { DisplayName = planId },
            [],
            [],
            [
                Acquire(),
                new MetricNode(new MetricDraft(
                    "Formula",
                    "VDC.mean",
                    PresentationRoles.Scalar,
                    "V",
                    new LimitSpec(null, null, 1.2),
                    null,
                    new ExpressionAlgorithm(["VDC"], "mean(VDC)"))),
            ],
            new CleanupPolicy(false, "DMM"));

    private static string CopyTemplateWorkspace()
    {
        var src = Path.Combine(FindRepoRoot(), "plans", "opentap");
        var dest = NewTempDir();
        File.Copy(Path.Combine(src, "authoring.json"), Path.Combine(dest, "authoring.json"));
        var schema = Path.Combine(src, "authoring.schema.json");
        if (File.Exists(schema))
        {
            File.Copy(schema, Path.Combine(dest, "authoring.schema.json"));
        }

        return dest;
    }

    private static string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ht-recordings-" + Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(dir);
        return dir;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (dir.EnumerateFiles("dirs.proj").Any())
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException(
            $"Could not locate dirs.proj above '{AppContext.BaseDirectory}'.");
    }
}

[global::OpenTap.AllowAnyChild]
public sealed class RecordedRowProcedure : global::OpenTap.TestStep, IProcedureAuthoring
{
    ProcedureEditorProfile IProcedureAuthoring.EditorProfile => new(1, [],
        [new("tables/cases.json", "Cases", [new("cases", "Case", ["id"], [],
            [new("criteria", "Criterion", ["id"], [])])], [])]);

    public void ValidateAuthoring() { }
    public override void Run() { }
}
