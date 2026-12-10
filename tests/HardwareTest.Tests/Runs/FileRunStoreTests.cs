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
