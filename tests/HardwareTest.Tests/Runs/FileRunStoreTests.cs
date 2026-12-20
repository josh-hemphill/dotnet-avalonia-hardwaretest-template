using System.Text.Json;
using System.Text.Json.Nodes;
using HardwareTest.Core.BenchReferences;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Serialization;
using HardwareTest.Tests.Fixtures;
using Xunit;

namespace HardwareTest.Tests.Runs;

public sealed class FileRunStoreTests
{
    [Fact]
    public async Task Scripted_evidence_has_a_separate_namespace_and_cannot_enter_the_production_store()
    {
        using var temp = new TempDataDirectory();
        var training = new FileRunStore(RunSimulationEvidence.RunsDirectory(temp.Path, scripted: true), scriptedRuns: true);
        var legacy = new FileRunStore(temp.RunsDirectory);
        var production = new FileRunStore(temp.RunsDirectory, scriptedRuns: false);
        var run = new TestRunRecord { RunId = "scripted", Simulation = new("native-gpib", "digest", "fixture") };

        await training.SaveAsync(run);
        Assert.Empty(await legacy.ListAsync());
        Assert.Equal(run.Simulation, Assert.Single(await training.ListAsync()).Simulation);
        Assert.Equal(run.Simulation, (await training.LoadAsync(run.RunId))?.Simulation);
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => production.SaveAsync(run));
        var physical = new TestRunRecord { RunId = "physical" };
        await production.SaveAsync(physical);
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => training.SaveAsync(physical));
        Assert.Equal(physical.RunId, Assert.Single(await legacy.ListAsync()).RunId);
    }

    [Fact]
    public async Task Save_load_list_round_trip_orders_by_started_desc()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);

        var older = new TestRunRecord
        {
            RunId = "run-old",
            PlanName = "A",
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
            Result = RunResult.Passed,
        };
        var newer = new TestRunRecord
        {
            RunId = "run-new",
            PlanName = "B",
            StartedAt = DateTimeOffset.UtcNow,
            Result = RunResult.Failed,
        };

        await store.SaveAsync(older);
        await store.SaveAsync(newer);

        var loaded = await store.LoadAsync("run-new");
        Assert.NotNull(loaded);
        Assert.Equal("B", loaded.PlanName);

        var list = await store.ListAsync();
        Assert.Equal(2, list.Count);
        Assert.Equal("run-new", list[0].RunId);
        Assert.Equal("run-old", list[1].RunId);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[null]")]
    public async Task Incomplete_delivery_comparisons_do_not_hide_other_runs(string invalid)
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        await store.SaveAsync(new TestRunRecord { RunId = "healthy", Result = RunResult.Passed });
        var failed = new TestRunRecord
        {
            RunId = "delivery",
            CompletedAt = DateTimeOffset.UtcNow,
            ExecutionScope = RunExecutionScopes.FullSuite,
            Selection = new("", "", new string('a', 64), "", RunExecutionScopes.FullSuite, null, null, true),
            Result = RunResult.Error,
            WorkerDeliveryResult = RunResult.Passed,
            ErrorMessage = "Worker delivery failed.",
        };
        await store.SaveAsync(failed);
        Assert.Equal(2, (await store.ListAsync()).Count);
        var path = Path.Combine(store.GetRunDirectory(failed.RunId), "run.json");
        var document = JsonNode.Parse(await File.ReadAllBytesAsync(path))!.AsObject();
        Assert.True(document.ContainsKey("referenceEvaluations"));
        document["referenceEvaluations"] = JsonNode.Parse(invalid);
        await File.WriteAllTextAsync(path, document.ToJsonString());

        var reopened = new FileRunStore(temp.RunsDirectory);
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => reopened.LoadAsync(failed.RunId));
        Assert.Equal("healthy", Assert.Single(await reopened.ListAsync()).RunId);
    }

    [Theory]
    [InlineData("omitted")]
    [InlineData("empty")]
    [InlineData("verdict-only")]
    [InlineData("rule")]
    [InlineData("reference")]
    [InlineData("measurement")]
    [InlineData("wrong-metric")]
    [InlineData("no-observation")]
    [InlineData("duplicate")]
    public async Task Delivered_comparisons_require_the_matching_observation_and_frozen_reference(string change)
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        await store.SaveAsync(new TestRunRecord { RunId = "healthy", Result = RunResult.Passed });
        var failed = ReferenceDelivery(RunResult.Passed);
        await store.SaveAsync(failed);
        var original = Assert.IsType<TestRunRecord>(await store.LoadAsync(failed.RunId));
        Assert.True(Assert.Single(original.ReferenceEvaluations).Passed);
        Assert.Equal(2, (await store.ListAsync()).Count);

        var path = Path.Combine(store.GetRunDirectory(failed.RunId), "run.json");
        var document = JsonNode.Parse(await File.ReadAllBytesAsync(path))!.AsObject();
        var comparisons = document["referenceEvaluations"]!.AsArray();
        var row = comparisons[0]!.AsObject();
        switch (change)
        {
            case "omitted": Assert.True(document.Remove("referenceEvaluations")); break;
            case "empty": comparisons.Clear(); break;
            case "verdict-only": comparisons[0] = new JsonObject { ["passed"] = true }; break;
            case "rule": row["ruleId"] = "other"; break;
            case "reference": row["referenceId"] = "unrelated"; break;
            case "measurement": Assert.True(row.Remove("measuredValue")); break;
            case "wrong-metric": row["metricKey"] = "VAC"; break;
            case "no-observation": document["samples"]!.AsArray().Clear(); break;
            case "duplicate": comparisons.Add(row.DeepClone()); break;
            default: throw new ArgumentOutOfRangeException(nameof(change));
        }
        await File.WriteAllTextAsync(path, document.ToJsonString());
        var reopened = new FileRunStore(temp.RunsDirectory);
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => reopened.LoadAsync(failed.RunId));
        Assert.Equal("healthy", Assert.Single(await reopened.ListAsync()).RunId);
    }

    [Theory]
    [InlineData(RunResult.Unknown, false)]
    [InlineData(RunResult.Passed, true)]
    [InlineData(RunResult.Failed, false)]
    public async Task Failed_delivery_preserves_the_applicable_reference_evidence(RunResult original, bool acquisition)
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = ReferenceDelivery(original, acquisition);
        await store.SaveAsync(run);
        var restored = Assert.IsType<TestRunRecord>(await store.LoadAsync(run.RunId));
        Assert.Equal(original, restored.WorkerDeliveryResult);
        Assert.Equal(run.ReferenceEvaluations, restored.ReferenceEvaluations);
        if (acquisition || original == RunResult.Unknown) Assert.Empty(restored.ReferenceEvaluations);
        else Assert.False(Assert.Single(restored.ReferenceEvaluations).Passed);
    }

    [Theory]
    [InlineData(RunResult.Unknown, "referenceUses", "value")]
    [InlineData(RunResult.Failed, "referenceEvaluations", "referenceValue")]
    [InlineData(RunResult.Failed, "referenceEvaluations", "passed")]
    [InlineData(RunResult.Passed, "samples", "value")]
    public async Task Failed_delivery_requires_explicit_reference_inputs(RunResult original, string collection, string field)
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        await store.SaveAsync(new TestRunRecord { RunId = "healthy", Result = RunResult.Passed });
        var run = ReferenceDelivery(original, referenceValue: 0);
        await store.SaveAsync(run);
        var restored = Assert.IsType<TestRunRecord>(await store.LoadAsync(run.RunId));
        Assert.Equal(0, Assert.Single(restored.ReferenceUses).ReferenceValue.Value);
        Assert.Equal(run.ReferenceEvaluations, restored.ReferenceEvaluations);
        Assert.Equal(2, (await store.ListAsync()).Count);

        var path = Path.Combine(store.GetRunDirectory(run.RunId), "run.json");
        File.Copy(path, path + ".bak");
        var document = JsonNode.Parse(await File.ReadAllBytesAsync(path))!;
        var row = document[collection]![0]!;
        if (collection == "referenceUses") row = row["referenceValue"]!;
        Assert.True(row.AsObject().Remove(field));
        var damaged = document.ToJsonString();
        await File.WriteAllTextAsync(path, damaged);

        _ = await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadAsync(run.RunId));
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadEvidenceSnapshotAsync(run.RunId));
        Assert.Equal("healthy", Assert.Single(await store.ListAsync()).RunId);
        Assert.Equal(damaged, await File.ReadAllTextAsync(path));
    }

    [Theory]
    [InlineData(RunResult.Unknown, false, true, 5)]
    [InlineData(RunResult.Error, false, true, 5)]
    [InlineData(RunResult.Cancelled, false, true, 5)]
    [InlineData(RunResult.Passed, true, true, 5)]
    [InlineData(RunResult.Passed, false, false, 0)]
    public async Task Failed_delivery_without_a_comparison_requires_explicit_sample_values(
        RunResult original, bool acquisition, bool hasRules, double value)
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        await store.SaveAsync(new TestRunRecord { RunId = "healthy", Result = RunResult.Passed });
        var run = ReferenceDelivery(original, acquisition, value);
        if (!hasRules)
        {
            run.ReferenceRules = [];
            run.ReferenceUses = [];
            run.ReferenceEvaluations = [];
            run.ReferenceBackendResult = null;
        }
        Assert.Empty(run.ReferenceEvaluations);
        await store.SaveAsync(run);
        var restored = Assert.IsType<TestRunRecord>(await store.LoadAsync(run.RunId));
        Assert.Equal(value, Assert.Single(restored.Samples).Value);

        var path = Path.Combine(store.GetRunDirectory(run.RunId), "run.json");
        var intact = await File.ReadAllTextAsync(path);
        await File.WriteAllTextAsync(path + ".bak", intact);
        var document = JsonNode.Parse(intact)!;
        Assert.True(document["samples"]![0]!.AsObject().Remove("value"));
        var damaged = document.ToJsonString();
        await File.WriteAllTextAsync(path, damaged);

        _ = await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadAsync(run.RunId));
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadEvidenceSnapshotAsync(run.RunId));
        Assert.Equal("healthy", Assert.Single(await store.ListAsync()).RunId);
        Assert.Equal(damaged, await File.ReadAllTextAsync(path));
        Assert.Equal(intact, await File.ReadAllTextAsync(path + ".bak"));
    }

    [Fact]
    public async Task Failed_delivery_allows_an_unavailable_measurement()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = ReferenceDelivery(RunResult.Failed, referenceValue: 0);
        run.Samples.Clear();
        run.ReferenceEvaluations = [.. BenchReferenceEvaluator.Evaluate(run, run.ReferenceUses)];
        await store.SaveAsync(run);

        var restored = Assert.IsType<TestRunRecord>(await store.LoadAsync(run.RunId));
        var comparison = Assert.Single(restored.ReferenceEvaluations);
        Assert.False(comparison.Passed);
        Assert.Null(comparison.MeasuredValue);
        Assert.Null(comparison.Deviation);
    }

    [Fact]
    public async Task Missing_sample_without_a_comparison_prevents_restoring_a_suite_backup()
    {
        using var temp = new TempDataDirectory();
        var suites = new FileSuiteRunStore(new FileRunStore(temp.RunsDirectory), temp.RunsDirectory);
        var suite = new SuiteRunRecord
        {
            SuiteRunId = "batch",
            PlanRuns = [new() { RunId = "healthy" }, ReferenceDelivery(RunResult.Unknown)],
        };
        var path = Path.Combine(suites.GetSuiteRunDirectory(suite.SuiteRunId), "suite-run.json");
        var document = JsonSerializer.SerializeToNode(suite, AppJsonContext.Default.SuiteRunRecord)!;
        Assert.True(document["planRuns"]![1]!["samples"]![0]!.AsObject().Remove("value"));
        var damaged = document.ToJsonString();
        await File.WriteAllTextAsync(path + ".bak", damaged);

        _ = await Assert.ThrowsAsync<InvalidDataException>(() => suites.LoadAsync(suite.SuiteRunId));
        Assert.False(File.Exists(path));
        Assert.Equal(damaged, await File.ReadAllTextAsync(path + ".bak"));
    }

    [Fact]
    public async Task Incomplete_delivery_comparison_prevents_restoring_a_suite_backup()
    {
        using var temp = new TempDataDirectory();
        var suites = new FileSuiteRunStore(new FileRunStore(temp.RunsDirectory), temp.RunsDirectory);
        var suite = new SuiteRunRecord
        {
            SuiteRunId = "batch",
            PlanRuns = [new() { RunId = "healthy" }, ReferenceDelivery(RunResult.Failed)],
        };
        var path = Path.Combine(suites.GetSuiteRunDirectory(suite.SuiteRunId), "suite-run.json");
        var document = JsonSerializer.SerializeToNode(suite, AppJsonContext.Default.SuiteRunRecord)!;
        Assert.True(document["planRuns"]![1]!["referenceEvaluations"]![0]!.AsObject().Remove("passed"));
        await File.WriteAllTextAsync(path + ".bak", document.ToJsonString());

        _ = await Assert.ThrowsAsync<InvalidDataException>(() => suites.LoadAsync(suite.SuiteRunId));
        Assert.False(File.Exists(path));
    }

    private static TestRunRecord ReferenceDelivery(RunResult original, bool acquisition = false, double referenceValue = 5)
    {
        var at = DateTimeOffset.UtcNow;
        var rule = new BenchReferenceRule
        {
            RuleId = "supply",
            MetricKey = "VDC",
            ProducerStepId = Guid.NewGuid(),
            Unit = "V",
            ReferenceKey = "golden",
            Tolerance = 0.25,
        };
        var use = new BenchReferenceUse
        {
            Rule = rule,
            ReferenceId = "bench-1",
            ReferenceValue = new()
            {
                ReferenceKey = rule.ReferenceKey,
                ProducerStepId = rule.ProducerStepId,
                MetricKey = rule.MetricKey,
                Unit = rule.Unit,
                SampleCount = 1,
                Value = referenceValue,
            },
        };
        var scope = acquisition ? RunExecutionScopes.ReferenceAcquisition : RunExecutionScopes.FullSuite;
        var run = new TestRunRecord
        {
            RunId = "delivery",
            StartedAt = at,
            CompletedAt = at.AddSeconds(1),
            ExecutionScope = scope,
            Selection = new("", "", new string('a', 64), "", scope, null, null, true),
            ReferenceRules = [rule],
            ReferenceUses = acquisition ? [] : [use],
            ReferenceBackendResult = original,
            WorkerDeliveryResult = original,
            Result = original == RunResult.Passed ? RunResult.Error : original,
            ErrorMessage = "Worker delivery failed.",
            Samples = [new() { ProducerStepId = rule.ProducerStepId, MetricKey = rule.MetricKey, Unit = rule.Unit,
                Timestamp = at, Value = original == RunResult.Failed ? 8 : referenceValue }],
        };
        if (!acquisition && original is RunResult.Passed or RunResult.Failed)
            run.ReferenceEvaluations = [.. BenchReferenceEvaluator.Evaluate(run, run.ReferenceUses)];
        return run;
    }

    [Fact]
    public async Task Missing_run_returns_null()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        Assert.Null(await store.LoadAsync("does-not-exist"));
    }

    [Fact]
    public async Task Capture_metadata_and_missing_value_round_trip_through_run_json()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = new TestRunRecord
        {
            RunId = "capture-gap",
            Samples =
            [
                new()
                {
                    IsCapture = true, CaptureId = "sweep-1", CaptureCoordinate = 100, CaptureCoordinateUnit = "Hz",
                    CaptureCoordinateBasis = "Stimulus frequency", Value = double.NaN, Timestamp = DateTimeOffset.UnixEpoch,
                },
            ],
        };
        await store.SaveAsync(run);
        var loaded = Assert.IsType<TestRunRecord>(await store.LoadAsync(run.RunId));
        var row = Assert.Single(loaded.Samples);
        Assert.True(row.IsCapture);
        Assert.Equal("sweep-1", row.CaptureId);
        Assert.Equal(100, row.CaptureCoordinate);
        Assert.Equal("Hz", row.CaptureCoordinateUnit);
        Assert.Equal("Stimulus frequency", row.CaptureCoordinateBasis);
        Assert.Null(row.SampleIndex);
        Assert.True(double.IsNaN(row.Value));
        Assert.Equal(DateTimeOffset.UnixEpoch, row.Timestamp);
    }

    [Fact]
    public async Task Invalid_filename_chars_are_sanitized()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = new TestRunRecord
        {
            RunId = "bad:id/name",
            PlanName = "X",
            StartedAt = DateTimeOffset.UtcNow,
            Result = RunResult.Passed,
        };
        await store.SaveAsync(run);
        var dir = store.GetRunDirectory(run.RunId);
        Assert.True(Directory.Exists(dir));
        Assert.True(File.Exists(Path.Combine(dir, "run.json")));
        Assert.DoesNotContain(':', Path.GetFileName(dir));
    }

    [Fact]
    public async Task AppVersion_round_trips_through_file_store()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = new TestRunRecord
        {
            RunId = "run-versioned",
            PlanName = "Plan",
            StartedAt = DateTimeOffset.UtcNow,
            Result = RunResult.Passed,
            AppVersion = "0.1.0+abc1234.20260728220000",
            AppCommitSha = "abc1234",
        };

        await store.SaveAsync(run);
        var loaded = await store.LoadAsync(run.RunId);

        Assert.NotNull(loaded);
        Assert.Equal(run.AppVersion, loaded.AppVersion);
        Assert.Equal(run.AppCommitSha, loaded.AppCommitSha);
    }

    [Fact]
    public async Task Report_evidence_persists_as_run_relative_paths_and_loads_as_owned_files()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = new TestRunRecord { RunId = "owned-evidence" };
        var directory = store.GetRunDirectory(run.RunId);
        var working = Path.Combine(directory, "status.pdf");
        var revision = Path.Combine(directory, "issued", "status", "rev1");
        var issued = Path.Combine(revision, "status-rev1.pdf");
        var snapshot = Path.Combine(revision, "run.snapshot.json");
        var sidecar = Path.Combine(revision, "status-rev1.attestation.json");
        _ = Directory.CreateDirectory(revision);
        await File.WriteAllTextAsync(working, "working");
        await File.WriteAllTextAsync(issued, "issued");
        await File.WriteAllTextAsync(snapshot, "snapshot");
        await File.WriteAllTextAsync(sidecar, "sidecar");
        run.Reports =
        [
            new() { Kind = ReportKinds.Status, Role = ReportArtifactRoles.Working, PdfPath = working },
            new() { Kind = ReportKinds.Status, Role = ReportArtifactRoles.Issued, RevisionId = "rev1", PdfPath = issued, RunSnapshotPath = snapshot },
        ];
        run.Attestations = [new() { ReportKind = ReportKinds.Status, RevisionId = "rev1", SidecarPath = sidecar }];

        await store.SaveAsync(run);

        using var json = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(directory, "run.json")));
        Assert.Equal("status.pdf", json.RootElement.GetProperty("reports")[0].GetProperty("pdfPath").GetString());
        Assert.False(Path.IsPathRooted(json.RootElement.GetProperty("reports")[1].GetProperty("pdfPath").GetString()!));
        Assert.False(Path.IsPathRooted(json.RootElement.GetProperty("attestations")[0].GetProperty("sidecarPath").GetString()!));
        var loaded = Assert.IsType<TestRunRecord>(await store.LoadAsync(run.RunId));
        Assert.Equal(working, loaded.Reports[0].PdfPath);
        Assert.Equal(issued, loaded.Reports[1].PdfPath);
        Assert.Equal(snapshot, loaded.Reports[1].RunSnapshotPath);
        Assert.Equal(sidecar, loaded.Attestations[0].SidecarPath);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Tampered_report_path_outside_owning_run_is_rejected(bool absolute)
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = new TestRunRecord { RunId = absolute ? "absolute-path" : "relative-path" };
        var directory = store.GetRunDirectory(run.RunId);
        var outside = Path.Combine(temp.RunsDirectory, "outside.pdf");
        await File.WriteAllTextAsync(outside, "not run evidence");
        run.Reports = [new() { Kind = ReportKinds.Status, PdfPath = absolute ? outside : Path.Combine("..", "outside.pdf") }];
        await File.WriteAllTextAsync(Path.Combine(directory, "run.json"), JsonSerializer.Serialize(run, AppJsonContext.Default.TestRunRecord));

        _ = await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadAsync(run.RunId));
    }

    [Fact]
    public async Task Issued_report_path_through_directory_link_is_rejected()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = new TestRunRecord { RunId = "linked-evidence" };
        var directory = store.GetRunDirectory(run.RunId);
        var outside = Path.Combine(temp.Path, "outside-issued");
        var issued = Path.Combine(directory, "issued");
        var alias = Path.Combine(issued, "status");
        _ = Directory.CreateDirectory(outside);
        _ = Directory.CreateDirectory(issued);
        await File.WriteAllTextAsync(Path.Combine(outside, "secret.pdf"), "not run evidence");
        if (OperatingSystem.IsWindows())
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{alias}\" \"{outside}\"")
            { UseShellExecute = false, CreateNoWindow = true });
            Assert.NotNull(process);
            await process.WaitForExitAsync();
            Assert.Equal(0, process.ExitCode);
        }
        else
        {
            _ = Directory.CreateSymbolicLink(alias, outside);
        }

        try
        {
            run.Reports = [new() { Kind = ReportKinds.Status, Role = ReportArtifactRoles.Issued, PdfPath = Path.Combine(alias, "secret.pdf") }];
            await File.WriteAllTextAsync(Path.Combine(directory, "run.json"), JsonSerializer.Serialize(run, AppJsonContext.Default.TestRunRecord));
            _ = await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadAsync(run.RunId));
        }
        finally { Directory.Delete(alias); }
    }

    [Fact]
    public async Task Working_report_cannot_claim_an_issued_role_directory()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var directory = store.GetRunDirectory("wrong-role");
        var issued = Path.Combine(directory, "issued", "status.pdf");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(issued)!);
        await File.WriteAllTextAsync(issued, "not working evidence");
        var run = new TestRunRecord
        {
            RunId = "wrong-role",
            Reports = [new() { Kind = ReportKinds.Status, Role = ReportArtifactRoles.Working, PdfPath = issued }],
        };
        await File.WriteAllTextAsync(Path.Combine(directory, "run.json"),
            JsonSerializer.Serialize(run, AppJsonContext.Default.TestRunRecord));

        _ = await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadAsync(run.RunId));
    }

    [Fact]
    public async Task Legacy_issued_report_cannot_attach_a_revision_snapshot()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var directory = store.GetRunDirectory("legacy-snapshot");
        var issuedDirectory = Path.Combine(directory, ReportArtifactRoles.DirectoryName);
        _ = Directory.CreateDirectory(issuedDirectory);
        await File.WriteAllTextAsync(Path.Combine(issuedDirectory, "status.pdf"), "legacy issue");
        await File.WriteAllTextAsync(Path.Combine(issuedDirectory, "run.snapshot.json"), "unowned snapshot");
        var run = new TestRunRecord
        {
            RunId = "legacy-snapshot",
            Reports =
            [
                new()
                {
                    Kind = ReportKinds.Status,
                    Role = ReportArtifactRoles.Issued,
                    PdfPath = "issued/status.pdf",
                    RunSnapshotPath = "issued/run.snapshot.json",
                },
            ],
        };
        await File.WriteAllTextAsync(Path.Combine(directory, "run.json"),
            JsonSerializer.Serialize(run, AppJsonContext.Default.TestRunRecord));

        _ = await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadAsync(run.RunId));
    }

    [Fact]
    public async Task Relative_evidence_survives_moving_the_complete_run_store()
    {
        using var temp = new TempDataDirectory();
        var firstRoot = Path.Combine(temp.Path, "first-runs");
        var first = new FileRunStore(firstRoot);
        var run = new TestRunRecord { RunId = "movable" };
        var pdf = Path.Combine(first.GetRunDirectory(run.RunId), "status.pdf");
        await File.WriteAllTextAsync(pdf, "owned report");
        run.Reports = [new() { Kind = ReportKinds.Status, Role = ReportArtifactRoles.Working, PdfPath = pdf }];
        await first.SaveAsync(run);

        var movedRoot = Path.Combine(temp.Path, "moved-runs");
        Directory.Move(firstRoot, movedRoot);
        var moved = new FileRunStore(movedRoot);
        var loaded = Assert.IsType<TestRunRecord>(await moved.LoadAsync(run.RunId));
        var captured = Path.Combine(temp.Path, "captured.pdf");
        RunEvidenceFiles.CopyTo(moved.GetRunDirectory(run.RunId), loaded.Reports[0].PdfPath,
            RunEvidenceLocation.RunRoot, captured);

        Assert.Equal("owned report", await File.ReadAllTextAsync(captured));
        Assert.StartsWith(movedRoot, loaded.Reports[0].PdfPath, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Contained_legacy_absolute_path_migrates_before_store_relocation()
    {
        using var temp = new TempDataDirectory();
        var firstRoot = Path.Combine(temp.Path, "legacy-runs");
        var first = new FileRunStore(firstRoot);
        var run = new TestRunRecord { RunId = "legacy-migration" };
        var directory = first.GetRunDirectory(run.RunId);
        var pdf = Path.Combine(directory, "status.pdf");
        await File.WriteAllTextAsync(pdf, "legacy bytes");
        run.Reports = [new() { Kind = ReportKinds.Status, Role = ReportArtifactRoles.Working, PdfPath = pdf }];
        await File.WriteAllTextAsync(Path.Combine(directory, "run.json"),
            JsonSerializer.Serialize(run, AppJsonContext.Default.TestRunRecord));

        var loaded = Assert.IsType<TestRunRecord>(await first.LoadAsync(run.RunId));
        await first.SaveAsync(loaded);
        using (var document = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(directory, "run.json"))))
            Assert.Equal("status.pdf", document.RootElement.GetProperty("reports")[0].GetProperty("pdfPath").GetString());

        var movedRoot = Path.Combine(temp.Path, "legacy-moved");
        Directory.Move(firstRoot, movedRoot);
        var moved = new FileRunStore(movedRoot);
        var migrated = Assert.IsType<TestRunRecord>(await moved.LoadAsync(run.RunId));

        Assert.Equal("legacy bytes", await File.ReadAllTextAsync(migrated.Reports[0].PdfPath));
    }

    [Fact]
    public async Task Working_report_file_link_is_rejected_on_load()
    {
        if (OperatingSystem.IsWindows()) return;
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = new TestRunRecord { RunId = "linked-working" };
        var directory = store.GetRunDirectory(run.RunId);
        var outside = Path.Combine(temp.Path, "outside.pdf");
        var linked = Path.Combine(directory, "status.pdf");
        await File.WriteAllTextAsync(outside, "outside bytes");
        _ = File.CreateSymbolicLink(linked, outside);
        run.Reports = [new() { Kind = ReportKinds.Status, Role = ReportArtifactRoles.Working, PdfPath = "status.pdf" }];
        await File.WriteAllTextAsync(Path.Combine(directory, "run.json"),
            JsonSerializer.Serialize(run, AppJsonContext.Default.TestRunRecord));

        _ = await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadAsync(run.RunId));
    }

    [Fact]
    public async Task Copy_uses_opened_identity_when_source_name_is_replaced()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var directory = store.GetRunDirectory("replacement");
        var source = Path.Combine(directory, "status.pdf");
        var original = source + ".original";
        var captured = Path.Combine(temp.Path, "captured.pdf");
        await File.WriteAllTextAsync(source, "original bytes");
        Exception? replacementFailure = null;
        RunEvidenceFiles.AfterOpenForTesting = _ =>
        {
            try
            {
                File.Move(source, original);
                File.WriteAllText(source, "replacement bytes");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                replacementFailure = error;
            }
        };
        try
        {
            RunEvidenceFiles.CopyTo(directory, source, RunEvidenceLocation.RunRoot, captured);
        }
        finally { RunEvidenceFiles.AfterOpenForTesting = null; }

        Assert.Equal("original bytes", await File.ReadAllTextAsync(captured));
        Assert.True(replacementFailure is not null || await File.ReadAllTextAsync(source) == "replacement bytes");
    }

    [Fact]
    public void Copy_failure_does_not_delete_a_destination_owned_by_another_attempt()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var directory = store.GetRunDirectory("existing-destination");
        var source = Path.Combine(directory, "status.pdf");
        var destination = Path.Combine(temp.Path, "captured.pdf");
        File.WriteAllText(source, "owned source");
        File.WriteAllText(destination, "other attempt");

        _ = Assert.Throws<IOException>(() =>
            RunEvidenceFiles.CopyTo(directory, source, RunEvidenceLocation.RunRoot, destination));

        Assert.Equal("other attempt", File.ReadAllText(destination));
    }

    [Fact]
    public void Opened_parent_handle_never_follows_a_replacement_link()
    {
        if (OperatingSystem.IsWindows()) return;
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var directory = store.GetRunDirectory("parent-replacement");
        var issued = Path.Combine(directory, "issued");
        var originalIssued = Path.Combine(directory, "issued-original");
        var revision = Path.Combine(issued, "status", "rev1");
        var source = Path.Combine(revision, "status-rev1.pdf");
        var outside = Path.Combine(temp.Path, "outside");
        var redirected = Path.Combine(outside, "status", "rev1", "status-rev1.pdf");
        var captured = Path.Combine(temp.Path, "captured-parent.pdf");
        _ = Directory.CreateDirectory(revision);
        _ = Directory.CreateDirectory(Path.GetDirectoryName(redirected)!);
        File.WriteAllText(source, "original owned bytes");
        File.WriteAllText(redirected, "redirected bytes");
        var replaced = false;
        RunEvidenceFiles.AfterDirectoryOpenForTesting = opened =>
        {
            if (replaced || !string.Equals(opened, issued, StringComparison.Ordinal)) return;
            replaced = true;
            Directory.Move(issued, originalIssued);
            _ = Directory.CreateSymbolicLink(issued, outside);
        };
        try
        {
            RunEvidenceFiles.CopyTo(directory, source, RunEvidenceLocation.Issued, captured);
        }
        finally
        {
            RunEvidenceFiles.AfterDirectoryOpenForTesting = null;
            if (new DirectoryInfo(issued).LinkTarget is not null) Directory.Delete(issued);
            if (Directory.Exists(originalIssued)) Directory.Move(originalIssued, issued);
        }

        Assert.True(replaced);
        Assert.Equal("original owned bytes", File.ReadAllText(captured));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(999)]
    public async Task Fresh_current_run_cannot_create_primary_over_a_sole_noncurrent_backup(int version)
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var path = Path.Combine(store.GetRunDirectory("protected"), "run.json");
        File.WriteAllText(path + ".bak", $"{{\"schemaVersion\":{version},\"runId\":\"protected\"}}");
        var backup = File.ReadAllBytes(path + ".bak");
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var candidate = new TestRunRecord { RunId = "protected", PlanName = "new" };
            if (version > SchemaVersions.TestRunRecord)
                _ = await Assert.ThrowsAsync<SchemaReadOnlyException>(() => store.SaveAsync(candidate));
            else
                _ = await Assert.ThrowsAsync<UnsupportedDocumentSchemaException>(() => store.SaveAsync(candidate));
            Assert.False(File.Exists(path));
            Assert.Equal(backup, File.ReadAllBytes(path + ".bak"));
        }
    }

}
