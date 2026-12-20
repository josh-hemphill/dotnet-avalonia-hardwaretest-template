using System.Text.Json;
using System.Text.Json.Nodes;
using HardwareTest.Core.Credentials;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Serialization;
using HardwareTest.Core.Settings;
using HardwareTest.Core.Storage;
using HardwareTest.Tests.Fixtures;
using Xunit;

namespace HardwareTest.Tests.Runs;

public sealed class RunListSummaryTests : IDisposable
{
    private readonly TempDataDirectory _temp = new();
    private readonly FileRunStore _store;
    private readonly TestRunRecord _run = new()
    {
        RunId = "unit",
        PlanName = "first",
        StartedAt = DateTimeOffset.UnixEpoch,
        Result = RunResult.Passed,
        Samples = [new() { MetricKey = "power", Value = 5 }],
    };

    public RunListSummaryTests() => _store = new FileRunStore(_temp.RunsDirectory, scriptedRuns: false);

    private string Document => Path.Combine(_store.GetRunDirectory(_run.RunId), "run.json");

    public void Dispose() => _temp.Dispose();

    private async Task<TestRunSummary> ListOneAsync() => Assert.Single(await _store.ListAsync());

    [Fact]
    public async Task Scripted_diagnostic_member_tracks_suite_saves_and_stays_out_of_production_history()
    {
        var scripted = new FileRunStore(_temp.RunsDirectory, scriptedRuns: true);
        var suites = new FileSuiteRunStore(scripted, _temp.RunsDirectory);
        _run.ExecutionScope = RunExecutionScopes.DiagnosticSelection;
        _run.Simulation = new("native-gpib", "digest", "training");
        var suite = new SuiteRunRecord { SuiteRunId = "batch", PlanRuns = [_run] };
        await suites.SaveAsync(suite);

        var first = Assert.Single(await scripted.ListAsync());
        Assert.Same(first, Assert.Single(await scripted.ListAsync()));
        Assert.Equal(_run.Simulation, first.Simulation);
        Assert.Equal(_run.ExecutionScopeText, first.ExecutionScopeText);
        Assert.Empty(await _store.ListAsync());

        _run.Result = RunResult.Failed;
        await suites.SaveAsync(suite);
        Assert.Equal(RunResult.Failed, Assert.Single(await scripted.ListAsync()).Result);
        var invalid = JsonNode.Parse(File.ReadAllBytes(Document))!;
        invalid["attestations"] = new JsonArray(new JsonObject());
        File.WriteAllText(Document, invalid.ToJsonString());
        Assert.Empty(await scripted.ListAsync());
    }

    [Fact]
    public async Task Update_regeneration_and_attestation_invalidate_only_committed_revisions()
    {
        await _store.SaveAsync(_run);
        var first = await ListOneAsync();
        _run.PlanName = "second";
        Assert.Same(first, await ListOneAsync());
        await _store.SaveAsync(_run);
        var second = await ListOneAsync();
        Assert.Equal("second", second.PlanName);
        Assert.Same(second, await ListOneAsync());

        var baseline = await _store.LoadEvidenceSnapshotAsync(_run.RunId);
        _run.Reports = [new() { Kind = ReportKinds.Status, PdfPath = "status.pdf" }];
        await _store.PublishReportEvidenceAsync(_run, baseline, [ReportKinds.Status]);
        var regenerated = await ListOneAsync();
        Assert.NotSame(second, regenerated);
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _store.PublishReportEvidenceAsync(_run, baseline, [ReportKinds.Status]));
        Assert.Same(regenerated, await ListOneAsync());

        await new FileReportRevisionStore(_store).CommitAsync(_run, ReportKinds.Status, "issued"u8.ToArray(),
            new ReportAttestationSidecar { Attestation = new() { ReportKind = ReportKinds.Status, DisplayName = "Signer" } });
        var issued = await ListOneAsync();
        Assert.Equal("Signer", issued.OperatorName);
        Assert.Same(issued, await ListOneAsync());
        var detail = Assert.IsType<TestRunRecord>(await _store.LoadAsync(_run.RunId));
        _ = Assert.Single(detail.Attestations);
        Assert.Equal(5, Assert.Single(detail.Samples).Value);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Same_length_and_timestamp_do_not_hide_a_replacement_or_in_place_change(bool replace)
    {
        await _store.SaveAsync(_run);
        Assert.Equal("first", (await ListOneAsync()).PlanName);
        var path = Document;
        var timestamp = File.GetLastWriteTimeUtc(path);
        var changed = File.ReadAllText(path).Replace("first", "other", StringComparison.Ordinal);
        File.WriteAllText(replace ? path + ".new" : path, changed);
        if (replace) File.Move(path + ".new", path, overwrite: true);
        File.SetLastWriteTimeUtc(path, timestamp);
        Assert.Equal("other", (await ListOneAsync()).PlanName);
        Assert.Equal("other", (await ListOneAsync()).PlanName);
    }

    [Fact]
    public async Task Replacement_while_hashing_restarts_from_the_new_document()
    {
        await _store.SaveAsync(_run);
        _ = await ListOneAsync();
        var path = Document;
        var previous = File.ReadAllBytes(path);
        _run.PlanName = "other";
        File.WriteAllBytes(path + ".next", JsonSerializer.SerializeToUtf8Bytes(_run, AppJsonContext.Default.TestRunRecord));
        var read = OnFirstOpen(() =>
        {
            File.Move(path, path + ".old");
            File.Move(path + ".next", path);
        });

        var replaced = Assert.Single(await read);
        Assert.Equal("other", replaced.PlanName);
        Assert.Same(replaced, await ListOneAsync());
        Assert.Null(await RunEvidenceFiles.TryHashRunDocumentAsync(Path.GetDirectoryName(path)!, path, previous, default));
        File.Move(path + ".old", path, overwrite: true);
        Assert.Equal("first", (await ListOneAsync()).PlanName);
    }

    [Fact]
    public async Task Cancellation_during_warm_hash_does_not_publish_a_partial_scan()
    {
        await _store.SaveAsync(_run);
        var first = await ListOneAsync();
        using var source = new CancellationTokenSource();
        var read = OnFirstOpen(source.Cancel, source.Token);
        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        Assert.True(source.IsCancellationRequested);
        Assert.Same(first, await ListOneAsync());
        Directory.Delete(_temp.RunsDirectory, recursive: true);
        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _store.ListAsync(source.Token));
    }

    // The checked open on the first warm hit runs synchronously, before the first stream read.
    private Task<IReadOnlyList<TestRunSummary>> OnFirstOpen(Action action, CancellationToken token = default)
    {
        RunEvidenceFiles.AfterOpenForTesting = _ =>
        {
            RunEvidenceFiles.AfterOpenForTesting = null;
            action();
        };
        try { return _store.ListAsync(token); }
        finally { RunEvidenceFiles.AfterOpenForTesting = null; }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sole_or_recovered_backup_goes_through_the_full_reader(bool missing)
    {
        await _store.SaveAsync(_run);
        var backup = File.ReadAllBytes(Document);
        _run.PlanName = "new";
        await _store.SaveAsync(_run);
        Assert.Equal("new", (await ListOneAsync()).PlanName);
        if (missing) File.Delete(Document);
        else File.WriteAllText(Document, "[");
        var restored = await ListOneAsync();
        Assert.Equal("first", restored.PlanName);
        Assert.Equal(backup, File.ReadAllBytes(Document));
        Assert.Same(restored, await ListOneAsync());
    }

    [Theory]
    [InlineData("referenceRules", "[null]")]
    [InlineData("stationHealthSha256", "\"stale\"")]
    [InlineData("commissioningUses", "[null]")]
    [InlineData("simulation", "{\"mode\":\"scripted\",\"digest\":\"other\"}")]
    [InlineData("runId", "\"other\"")]
    [InlineData("schemaVersion", "3")]
    public async Task Changed_unreadable_evidence_never_uses_a_warm_entry_or_an_unsigned_projection(string property, string value)
    {
        await _store.SaveAsync(_run);
        var original = File.ReadAllBytes(Document);
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(Document)!, "summary.json"), "{\"planName\":\"bad\"}");
        var first = await ListOneAsync();
        Assert.Equal("first", first.PlanName);
        File.Copy(Document, Document + ".bak");
        var node = JsonNode.Parse(original)!;
        node[property] = JsonNode.Parse(value);
        var invalid = node.ToJsonString();
        File.WriteAllText(Document, invalid);
        Assert.Empty(await _store.ListAsync());
        Assert.Equal(invalid, File.ReadAllText(Document));
        File.WriteAllBytes(Document, original);
        Assert.NotSame(first, await ListOneAsync());
    }

    [Fact]
    public async Task Damaged_digest_is_a_miss_and_future_primary_remains_read_only()
    {
        await _store.SaveAsync(_run);
        var (_, damaged) = RunListEntry.Project(_run, "corrupt");
        Assert.NotNull(damaged);
        Assert.False(await damaged.MatchesAsync(_store.GetRunDirectory(_run.RunId), Document, default));
        _ = await ListOneAsync();
        File.Copy(Document, Document + ".bak");
        _run.SchemaVersion = 999;
        var data = JsonSerializer.SerializeToUtf8Bytes(_run, AppJsonContext.Default.TestRunRecord);
        File.WriteAllBytes(Document, data);
        var future = await ListOneAsync();
        Assert.True(future.IsSchemaReadOnly);
        Assert.Equal(999, future.SchemaVersion);
        Assert.Same(future, await ListOneAsync());
        Assert.Equal(data, File.ReadAllBytes(Document));
    }

    [Fact]
    public async Task Warm_hit_still_checks_the_files_referenced_by_unchanged_report_metadata()
    {
        if (OperatingSystem.IsWindows()) return;
        _run.Reports = [new() { PdfPath = "status.pdf" }];
        await _store.SaveAsync(_run);
        var first = await ListOneAsync();
        Assert.Same(first, await ListOneAsync());
        var outside = Path.Combine(_temp.Path, "outside.pdf");
        File.WriteAllText(outside, "other");
        _ = File.CreateSymbolicLink(Path.Combine(_store.GetRunDirectory(_run.RunId), "status.pdf"), outside);
        Assert.Empty(await _store.ListAsync());
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => _store.LoadEvidenceSnapshotAsync(_run.RunId));
    }

    [Fact]
    public async Task Retention_rereads_progress_and_the_next_scan_forgets_removed_records()
    {
        await _store.SaveAsync(_run);
        var first = await ListOneAsync();
        var original = File.ReadAllBytes(Document);
        var settings = new AppSettings { RunRetentionDays = 1, RunRetentionMaxRuns = 0 };
        var retention = new RunRetentionService(settings, _temp.RunsDirectory);
        _run.Result = RunResult.Unknown;
        await _store.SaveAsync(_run);
        _ = Assert.Single(retention.Prune().SkippedInProgress);
        File.WriteAllBytes(Document, original);
        Assert.Equal(1, retention.Prune().DeletedCount);
        Assert.Empty(await _store.ListAsync());
        File.WriteAllBytes(Document, original);
        Assert.NotSame(first, await ListOneAsync());
    }

    [Fact]
    public async Task Capacity_and_large_headers_limit_reuse_without_truncating_history()
    {
        for (var i = 0; i < 514; i++)
        {
            _run.RunId = $"run-{i}";
            _run.StartedAt = DateTimeOffset.UnixEpoch.AddMinutes(i);
            if (i == 513) _run.PlanName = new string('x', 20_000);
            File.WriteAllBytes(Document, JsonSerializer.SerializeToUtf8Bytes(_run, AppJsonContext.Default.TestRunRecord));
        }

        var first = await _store.ListAsync();
        var second = await _store.ListAsync();
        Assert.Equal(514, second.Count);
        Assert.Equal(first.Select(s => s.RunId), second.Select(s => s.RunId));
        Assert.Equal(512, first.Intersect(second, ReferenceEqualityComparer.Instance).Count());
        Assert.Equal(_run.PlanName, second[0].PlanName);
        Assert.NotSame(first[0], second[0]);
    }
}
