using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Serialization;
using HardwareTest.Core.Settings;
using HardwareTest.Tests.Fixtures;
using Xunit;

namespace HardwareTest.Tests.Serialization;

public sealed class SchemaVersioningTests
{
    private static string FixturePath(string name)
        => Path.Combine(AppContext.BaseDirectory, "fixtures", "schema", name);

    [Fact]
    public async Task Diagnostic_roots_round_trip_as_suite_evidence_and_require_matching_scope()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var suites = new FileSuiteRunStore(store, temp.RunsDirectory);
        var mask = new RunSelectionEvidence("", "", new string('a', 64), "", RunExecutionScopes.DiagnosticSelection,
            null, null, true)
        { Roots = new([new("id1", "Tests/A"), new("id2", "Tests/B")]) };
        var run = new TestRunRecord { RunId = "list", ExecutionScope = mask.ExecutionScope, Selection = mask };
        await suites.SaveAsync(new SuiteRunRecord { SuiteRunId = "diagnostic-suite", PlanRuns = [run] });
        var reopened = Assert.Single((await suites.LoadAsync("diagnostic-suite"))!.PlanRuns);
        Assert.Equal(mask, reopened.Selection);
        Assert.Equal(mask, (await store.LoadAsync(run.RunId))!.Selection);
        await store.SaveAsync(reopened);
        foreach (var invalid in new[]
        {
            mask with { IncludeCleanup = false }, mask with { StepPath = "Tests/A", StepId = "id1" },
            mask with { Roots = null }, mask with { ExecutionScope = RunExecutionScopes.FullSuite },
            mask with { ExecutionScope = RunExecutionScopes.ReferenceAcquisition }
        })
        {
            run.Selection = invalid;
            run.SelectedStepPath = invalid.StepPath;
            run.ExecutionScope = invalid.ExecutionScope;
            _ = Assert.Throws<InvalidDataException>(() => RunExecutionScopes.RequireConsistentEvidence(run));
        }
    }

    [Theory]
    [InlineData(RunExecutionScopes.FullSuite, "")]
    [InlineData(RunExecutionScopes.DiagnosticSelection, "-group")]
    [InlineData(RunExecutionScopes.ReferenceAcquisition, "")]
    public async Task Whole_program_evidence_requires_cleanup_before_the_first_save(string scope, string changes)
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var evidence = new RunSelectionEvidence("", "", new string('a', 64), changes, scope, null, null, false);
        var run = new TestRunRecord { RunId = "whole", ExecutionScope = scope, Selection = evidence };
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(run));
        Assert.Null(await store.LoadAsync(run.RunId));

        run.Selection = evidence with { IncludeCleanup = true };
        await store.SaveAsync(run);
        Assert.Equal(run.Selection, (await store.LoadAsync(run.RunId))!.Selection);
    }

    [Theory]
    [InlineData(RunExecutionScopes.SelectedStep, "")]
    [InlineData(RunExecutionScopes.DiagnosticSelection, "-group")]
    [InlineData(RunExecutionScopes.ReferenceAcquisition, "")]
    public async Task A_single_step_can_still_record_omitted_cleanup(string scope, string changes)
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var evidence = new RunSelectionEvidence("", "", new string('a', 64), changes, scope, "Tests/A", "step-a", false);
        var run = new TestRunRecord { RunId = "single", ExecutionScope = scope, SelectedStepPath = evidence.StepPath, Selection = evidence };
        await store.SaveAsync(run);
        Assert.Equal(evidence, (await store.LoadAsync(run.RunId))!.Selection);
    }

    [Fact]
    public async Task A_legacy_record_without_a_selection_can_still_be_saved_and_reopened()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = new TestRunRecord { SchemaVersion = 5, RunId = "legacy" };
        await store.SaveAsync(run);
        var reopened = Assert.IsType<TestRunRecord>(await store.LoadAsync(run.RunId));
        Assert.Equal(5, reopened.SchemaVersion);
        Assert.Null(reopened.Selection);
    }

    [Fact]
    public void Selection_metadata_must_describe_the_same_attempt_as_the_record()
    {
        var mask = new RunSelectionEvidence("", "", new string('a', 64), "-group", RunExecutionScopes.DiagnosticSelection,
            "Group/Step", "leaf", true);
        var run = new TestRunRecord { ExecutionScope = mask.ExecutionScope, Selection = mask, SelectedStepPath = mask.StepPath };
        RunExecutionScopes.RequireConsistentEvidence(run);
        foreach (var invalid in new[]
        {
            mask with { StepPath = null }, mask with { StepId = null }, mask with { StepPath = "Other" },
            mask with { EffectiveMaskSha256 = "invalid" }, mask with { SidecarSha256 = new string('b', 64) },
            mask with { PlanSha256 = new string('c', 64) },
            mask with { ChangedStepIds = "" }, mask with { ExecutionScope = RunExecutionScopes.FullSuite }
        })
        {
            run.Selection = invalid;
            _ = Assert.Throws<InvalidDataException>(() => RunExecutionScopes.RequireConsistentEvidence(run));
        }
        run.ExecutionScope = RunExecutionScopes.FullSuite;
        run.Selection = mask with { ExecutionScope = run.ExecutionScope, ChangedStepIds = "" };
        _ = Assert.Throws<InvalidDataException>(() => RunExecutionScopes.RequireConsistentEvidence(run));
        run.Selection = run.Selection with { StepPath = null, StepId = null };
        run.SelectedStepPath = null;
        RunExecutionScopes.RequireConsistentEvidence(run);
        run.SchemaVersion = 5;
        _ = Assert.Throws<InvalidDataException>(() => RunExecutionScopes.RequireConsistentEvidence(run));
    }

    [Theory]
    [InlineData("run-v0-legacy.json", "legacy-run-1")]
    [InlineData("run-v1.json", "current-run-1")]
    public async Task Unsupported_run_fixture_rejects_load_and_overwrite_preserving_bytes(string fixture, string runId)
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var dest = Path.Combine(store.GetRunDirectory(runId), "run.json");
        File.Copy(FixturePath(fixture), dest);
        var before = File.ReadAllBytes(dest);

        var error = await Assert.ThrowsAsync<UnsupportedDocumentSchemaException>(() => store.LoadAsync(runId));
        Assert.Contains($"requires schema {SchemaVersions.TestRunRecord}", error.Message);
        Assert.Contains(dest, error.Message);
        _ = await Assert.ThrowsAsync<UnsupportedDocumentSchemaException>(() => store.SaveAsync(new TestRunRecord { RunId = runId }));
        Assert.Equal(before, File.ReadAllBytes(dest));
        Assert.Empty(await store.ListAsync());
        Assert.False(File.Exists(dest + ".bak"));
    }

    [Theory]
    [InlineData("other", "other")]
    [InlineData("other", "OTHER")]
    [InlineData("other?", "other*")]
    [InlineData("other", "mixed")]
    [InlineData("other", "other.")]
    [InlineData("other", "other .")]
    [InlineData("other", "other. .")]
    [InlineData("other", "...")]
    public async Task Mixed_scopes_cannot_publish_the_same_run_twice(string ordinary, string diagnostic)
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var suites = new FileSuiteRunStore(store, temp.RunsDirectory);
        var member = new TestRunRecord { RunId = diagnostic, ExecutionScope = RunExecutionScopes.DiagnosticSelection };
        var suite = new SuiteRunRecord { SuiteRunId = "mixed", PlanRuns = [new() { RunId = "first" }, new() { RunId = ordinary }, member] };
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => suites.SaveAsync(suite));
        Assert.Null(await store.LoadAsync("first"));
        Assert.Null(await store.LoadAsync(ordinary));
        Assert.Null(await suites.LoadAsync(suite.SuiteRunId));
    }

    [Fact]
    public async Task Invalid_diagnostic_member_blocks_the_whole_batch_before_any_child_is_published()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var suites = new FileSuiteRunStore(store, temp.RunsDirectory);
        var child = new TestRunRecord { RunId = "diagnostic", ExecutionScope = RunExecutionScopes.DiagnosticSelection, SchemaVersion = 5 };
        var suite = new SuiteRunRecord { SuiteRunId = "mixed", PlanRuns = [new() { RunId = "first" }, child] };
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => suites.SaveAsync(suite));
        Assert.Null(await store.LoadAsync("first"));
        child.SchemaVersion = SchemaVersions.TestRunRecord;
        child.Reports.Add(new() { Kind = ReportKinds.Certification });
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => suites.SaveAsync(suite));
        Assert.Null(await store.LoadAsync("first"));
        child.Reports.Clear();
        child.Attestations.Add(new());
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => suites.SaveAsync(suite));
        Assert.Null(await store.LoadAsync("first"));
        child.Attestations.Clear();
        await suites.SaveAsync(suite);
        Assert.True((await suites.LoadAsync(suite.SuiteRunId))!.PlanRuns[1].IsDiagnosticSelection);
    }

    [Fact]
    public async Task Diagnostic_runs_are_read_only_to_v5_and_never_written_under_a_v5_header()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = new TestRunRecord { RunId = "debug", ExecutionScope = RunExecutionScopes.DiagnosticSelection };
        await store.SaveAsync(run);
        var path = Path.Combine(store.GetRunDirectory(run.RunId), "run.json");
        var data = await File.ReadAllBytesAsync(path);
        var oldReader = DocumentSchemaGate.ReadHeader(data, SchemaDocumentTypes.TestRunRecord, 5);
        Assert.Equal(DocumentSchemaKind.FutureReadOnly, oldReader.Kind);
        _ = Assert.Throws<SchemaReadOnlyException>(() => DocumentSchemaGate.RequireCurrentHeader(data, SchemaDocumentTypes.TestRunRecord, 5));
        run.SchemaVersion = 5;
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(run));
        Assert.Equal(data, await File.ReadAllBytesAsync(path));
    }

    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    public async Task Legacy_run_round_trip_keeps_its_schema_and_scope(int version)
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = new TestRunRecord { RunId = "legacy", ExecutionScope = RunExecutionScopes.SelectedStep, SchemaVersion = version };
        await store.SaveAsync(run);
        var loaded = (await store.LoadAsync(run.RunId))!;
        Assert.False(loaded.IsSchemaReadOnly);
        await store.SaveAsync(loaded);
        var saved = (await store.LoadAsync(run.RunId))!;
        Assert.Equal(version, saved.StoredSchemaVersion);
        Assert.Equal(RunExecutionScopes.SelectedStep, saved.ExecutionScope);
    }

    [Fact]
    public async Task Future_run_fixture_loads_read_only_and_loaded_or_fresh_save_is_rejected()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var dest = Path.Combine(store.GetRunDirectory("future-run-1"), "run.json");
        File.Copy(FixturePath("run-v999-future.json"), dest);
        var before = File.ReadAllBytes(dest);

        var run = await store.LoadAsync("future-run-1");
        Assert.NotNull(run);
        Assert.True(run.IsSchemaReadOnly);
        Assert.Equal(999, run.StoredSchemaVersion);
        Assert.Equal("9.9.9+ffff.20990101000000", run.AppVersion);
        _ = await Assert.ThrowsAsync<SchemaReadOnlyException>(() => store.SaveAsync(run));
        _ = await Assert.ThrowsAsync<SchemaReadOnlyException>(() => store.SaveAsync(new TestRunRecord { RunId = run.RunId }));
        Assert.Equal(before, File.ReadAllBytes(dest));
        Assert.True(Assert.Single(await store.ListAsync()).IsSchemaReadOnly);
    }

    [Fact]
    public async Task Current_run_round_trip_preserves_explicit_schema_and_current_data()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var current = JsonNode.Parse(File.ReadAllBytes(FixturePath("run-v1.json")))!;
        current["schemaVersion"] = SchemaVersions.TestRunRecord;
        var dest = Path.Combine(store.GetRunDirectory("current-run-1"), "run.json");
        File.WriteAllText(dest, current.ToJsonString());

        var loaded = await store.LoadAsync("current-run-1");
        Assert.NotNull(loaded);
        Assert.Equal(SchemaVersions.TestRunRecord, loaded.SchemaVersion);
        Assert.Equal(SchemaVersions.TestRunRecord, loaded.StoredSchemaVersion);
        Assert.False(loaded.IsSchemaReadOnly);
        Assert.True(loaded.Samples[0].HistoryEnabled);
        Assert.Empty(loaded.Events);
        Assert.All(loaded.Samples, s => Assert.Null(s.ElapsedMs));
        await store.SaveAsync(loaded);
        using var document = JsonDocument.Parse(File.ReadAllBytes(dest));
        Assert.Equal(SchemaVersions.TestRunRecord, document.RootElement.GetProperty("schemaVersion").GetInt32());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(-1)]
    public async Task Run_writer_rejects_old_objects_without_stamping_or_creating_a_document(int version)
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = new TestRunRecord { RunId = "unsupported", SchemaVersion = version };
        _ = await Assert.ThrowsAsync<UnsupportedDocumentSchemaException>(() => store.SaveAsync(run));
        Assert.Equal(version, run.SchemaVersion);
        Assert.False(File.Exists(Path.Combine(store.GetRunDirectory(run.RunId), "run.json")));
    }

    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(SchemaVersions.TestRunRecord)]
    public void Run_v4_remains_read_only_for_supported_readers(int current)
    {
        var previous = DocumentSchemaGate.ReadHeader("{\"schemaVersion\":4}"u8.ToArray(), SchemaDocumentTypes.TestRunRecord, current);
        Assert.Equal(DocumentSchemaKind.PreviousReadOnly, previous.Kind);
        Assert.True(previous.IsReadOnly);
        Assert.Contains("predates", previous.FormatOperatorWarning(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(SchemaDocumentTypes.AppSettings, SchemaVersions.AppSettings)]
    [InlineData(SchemaDocumentTypes.UiState, SchemaVersions.UiState)]
    [InlineData(SchemaDocumentTypes.TestRunRecord, SchemaVersions.TestRunRecord)]
    [InlineData(SchemaDocumentTypes.SuiteRunRecord, SchemaVersions.SuiteRunRecord)]
    [InlineData(SchemaDocumentTypes.CrashReport, SchemaVersions.CrashReport)]
    [InlineData(SchemaDocumentTypes.StationHealthRecord, SchemaVersions.StationHealthRecord)]
    public void Header_requires_explicit_current_version_for_each_document_family(string kind, int current)
    {
        var status = DocumentSchemaGate.ReadHeader(Encoding.UTF8.GetBytes($"{{\"schemaVersion\":{current}}}"), kind, current);
        Assert.Equal(DocumentSchemaKind.Current, status.Kind);
        foreach (var json in new[] { "{}", "{\"schemaVersion\":0}", "{\"schemaVersion\":-1}", $"{{\"schemaVersion\":{current - 1}}}", $"{{\"SchemaVersion\":{current}}}" })
        {
            if (kind == SchemaDocumentTypes.TestRunRecord && json == $"{{\"schemaVersion\":{current - 1}}}")
            {
                var existing = DocumentSchemaGate.ReadHeader(Encoding.UTF8.GetBytes(json), kind, current);
                Assert.Equal(DocumentSchemaKind.Current, existing.Kind);
                continue;
            }
            var error = Assert.Throws<UnsupportedDocumentSchemaException>(() => DocumentSchemaGate.ReadHeader(Encoding.UTF8.GetBytes(json), kind, current));
            Assert.Equal(current, error.Status.CurrentVersion);
            Assert.Equal(DocumentSchemaKind.Unsupported, error.Status.Kind);
        }
        var future = DocumentSchemaGate.ReadHeader(Encoding.UTF8.GetBytes("{\"schemaVersion\":999,\"appVersion\":\"newer-app\"}"), kind, current);
        Assert.Equal(DocumentSchemaKind.FutureReadOnly, future.Kind);
        Assert.Contains("newer-app", future.FormatOperatorWarning());
    }

    [Theory]
    [InlineData("{\"schemaVersion\":null}")]
    [InlineData("{\"schemaVersion\":\"4\"}")]
    [InlineData("{\"schemaVersion\":4.5}")]
    [InlineData("{\"schemaVersion\":2147483648}")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{invalid")]
    public void Malformed_headers_are_errors_before_deserialization(string json) => Assert.ThrowsAny<JsonException>(() => DocumentSchemaGate.ReadHeader(Encoding.UTF8.GetBytes(json), SchemaDocumentTypes.TestRunRecord, SchemaVersions.TestRunRecord));

    [Theory]
    [InlineData("settings-v0-legacy.json", false)]
    [InlineData("settings-v999-future.json", true)]
    public async Task Unsupported_and_future_settings_fixtures_preserve_bytes_and_refuse_save(string fixture, bool future)
    {
        using var temp = new TempDataDirectory();
        var path = Path.Combine(temp.Path, "settings.json");
        File.Copy(FixturePath(fixture), path);
        var before = File.ReadAllBytes(path);
        var warnings = new List<string>();
        var store = new SettingsStore(temp.Path);
        await store.LoadAsync(null, null, warnings.Add);
        Assert.False(store.IsSettingsWritable);
        Assert.False(string.IsNullOrWhiteSpace(store.SettingsSchemaWarning));
        Assert.Contains(warnings, w => w.Contains(future ? "Read-only" : "Unsupported", StringComparison.OrdinalIgnoreCase));
        store.AppSettings.ThemePreference = "Dark";
        await store.SaveAppSettingsAsync();
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void Report_roles_require_explicit_working_or_issued_values()
    {
        Assert.True(ReportArtifactRoles.IsWorking(ReportArtifactRoles.Working));
        Assert.True(ReportArtifactRoles.IsIssued(ReportArtifactRoles.Issued));
        Assert.False(ReportArtifactRoles.IsWorking(null));
        Assert.False(ReportArtifactRoles.IsWorking(""));
        Assert.False(ReportArtifactRoles.IsWorking("custom-role"));
        Assert.False(ReportArtifactRoles.IsIssued(null));
    }
}
