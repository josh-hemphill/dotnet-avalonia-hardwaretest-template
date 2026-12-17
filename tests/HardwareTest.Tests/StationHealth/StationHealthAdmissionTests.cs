using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.Core.StationHealth;
using HardwareTest.Tests.Fixtures;
using HardwareTest.Tests.Time;
using Xunit;

namespace HardwareTest.Tests.StationHealth;

public sealed class StationHealthAdmissionTests
{
    private readonly FakeClock _clock = new(new DateTimeOffset(2026, 9, 10, 12, 0, 0, TimeSpan.Zero));
    private static readonly StationHealthGateRequest Block = new() { RequireStationHealth = true, Gate = "block", ProfileId = "rack" };

    private static StoredSample Metric(string verdict = "Pass") => new() { MetricKey = "supply.rail", Value = 3.3, RowVerdict = verdict };

    private Task Write(IStationHealthStore store, string runId, RunResult result, params StoredSample[] samples)
        => StationHealthRecorder.TryWriteAsync(store, _clock, ProgramKinds.StationHealth, "rack", "supply", runId, result, samples);

    [Fact]
    public async Task Cached_pass_cannot_replace_a_later_failure_after_restart()
    {
        using var temp = new TempDataDirectory();
        var store = new FileStationHealthStore(temp.Path);
        var cached = Metric();
        cached.ResultSource = "cached";
        cached.CachedMeasuredAt = _clock.UtcNow.AddHours(-1);
        cached.CachedExpiresAt = _clock.UtcNow.AddHours(2);
        await Write(store, "cached", RunResult.Passed, cached);
        await Write(store, "failed", RunResult.Failed, Metric("Fail"));
        store = new FileStationHealthStore(temp.Path);
        await Write(store, "replay", RunResult.Passed, cached);
        Assert.Equal("failed", store.ReadForAdmission("rack")!.RunId);
        _clock.Advance(TimeSpan.FromMinutes(1));
        cached.CachedMeasuredAt = _clock.UtcNow;
        await Write(store, "new", RunResult.Passed, cached);
        Assert.Equal("new", store.ReadForAdmission("rack")!.RunId);
    }

    [Theory]
    [InlineData("block", "Block")]
    [InlineData("warn", "Warn")]
    public async Task Custom_checks_replace_legacy_and_prevent_backup_resurrection(string mode, string expected)
    {
        using var temp = new TempDataDirectory();
        var store = new FileStationHealthStore(temp.Path);
        var request = Block with { Gate = mode };
        StationHealthGateResult Read()
        {
            return new StationHealthGate(new FileStationHealthStore(temp.Path), new AppSettings()).Evaluate(request, _clock);
        }

        await Write(store, "legacy", RunResult.Passed, new StoredSample { CalibrationScalar = StationHealthRecorder.OffsetMetric });
        Assert.Equal("Ok", Read().Level);
        await Write(store, "failure", RunResult.Failed, Metric("Fail"));
        Assert.Equal(expected, Read().Level);
        Assert.False(Read().CanRequestVariance);
        File.WriteAllText(store.PathFor("rack"), "{broken");
        Assert.Equal(expected, Read().Level);
        Assert.Null(Read().Evidence);
        await Write(store, "second", RunResult.Passed, Metric());
        Assert.Equal("second", Read().Evidence!.RunId);
        await Write(store, "contradiction", RunResult.Passed, Metric("Fail"));
        Assert.Equal(expected, Read().Level);
        await Write(store, "pass", RunResult.Passed, Metric());
        Assert.Equal("Ok", Read().Level);
        Assert.Null(store.ReadForAdmission("rack")!.MaxAgeHours);
        Assert.Null(store.Training.ReadForAdmission("rack"));
        await Write(store.Training, "training", RunResult.Failed, Metric("Fail"));
        Assert.Equal("pass", Read().Evidence!.RunId);
        Assert.Equal("Fail", store.Training.ReadForAdmission("rack")!.Verdict);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task First_check_reserves_empty_profile_and_blocks_older_replay(bool interrupted)
    {
        using var temp = new TempDataDirectory();
        var store = new FileStationHealthStore(temp.Path);
        var other = new FileStationHealthStore(temp.Path);
        var cached = Metric();
        cached.ResultSource = "cached";
        cached.CachedMeasuredAt = _clock.UtcNow.AddHours(-1);
        cached.CachedExpiresAt = _clock.UtcNow.AddHours(1);
        using (var first = StationHealthRecorder.Begin(store, "rack"))
        {
            _ = Assert.Throws<IOException>(() => StationHealthRecorder.Begin(other, "rack"));
            if (!interrupted) await first.CompleteAsync(_clock, "check", "first", RunResult.Failed, [Metric("Fail")]);
        }
        if (interrupted)
        {
            _ = await Assert.ThrowsAsync<InvalidDataException>(() => Write(other, "late", RunResult.Passed, cached));
            Assert.Null(other.ReadForAdmission("rack"));
        }
        else
        {
            await Write(other, "late", RunResult.Passed, cached);
            Assert.Equal("Fail", other.ReadForAdmission("rack")!.Verdict);
        }
    }

    [Fact]
    public async Task Competing_and_interrupted_checks_fail_closed_even_after_restart()
    {
        using var temp = new TempDataDirectory();
        var store = new FileStationHealthStore(temp.Path);
        await Write(store, "prior", RunResult.Passed, Metric());
        using (var reservation = StationHealthRecorder.Begin(store, "rack"))
        {
            Assert.Null(store.ReadForAdmission("rack"));
            _ = Assert.Throws<IOException>(() => StationHealthRecorder.Begin(new FileStationHealthStore(temp.Path), "rack"));
        }
        Assert.Null(new FileStationHealthStore(temp.Path).ReadForAdmission("rack"));
        await Write(store, "next", RunResult.Passed, Metric());
        using var stopped = new CancellationTokenSource();
        stopped.Cancel();
        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => StationHealthRecorder.TryWriteAsync(
            store, _clock, ProgramKinds.StationHealth, "rack", "supply", "failure", RunResult.Failed, [Metric("Fail")], stopped.Token));
        Assert.Null(new FileStationHealthStore(temp.Path).ReadForAdmission("rack"));
    }

    [Fact]
    public async Task Incidental_or_skipped_rows_and_colliding_profiles_cannot_qualify()
    {
        using var temp = new TempDataDirectory();
        var store = new FileStationHealthStore(temp.Path);
        await Write(store, "empty", RunResult.Passed, Metric("Skipped"), new StoredSample { Channel = "VDC", RowVerdict = "Pass" },
            new StoredSample { MetricKey = "name" }, new StoredSample { IsCapture = true, MetricKey = "raw", RowVerdict = "Pass" });
        Assert.Null(store.TryRead("rack"));
        await store.WriteAsync(new StationHealthRecord { ProfileId = "x/y" });
        Assert.Null(store.ReadForAdmission("x_y"));
        Assert.NotNull(store.ReadForAdmission("x/y"));
    }

    [Fact]
    public async Task Cached_pass_keeps_original_deadline_and_cannot_slide_on_replay()
    {
        using var temp = new TempDataDirectory();
        var store = new FileStationHealthStore(temp.Path);
        var gate = new StationHealthGate(store, new AppSettings());
        var cached = Metric();
        cached.ResultSource = SampleResultSources.Cached;
        cached.CachedMeasuredAt = _clock.UtcNow.AddHours(-1);
        cached.CachedExpiresAt = _clock.UtcNow.AddHours(1);
        await Write(store, "first", RunResult.Passed, cached, Metric());
        var first = gate.Evaluate(Block, _clock);
        Assert.Equal("Ok", first.Level);
        Assert.Equal(cached.CachedMeasuredAt, first.Evidence!.MeasuredAt);
        Assert.Equal(cached.CachedExpiresAt, first.Evidence.ExpiresAt);
        Assert.True(gate.Evaluate(Block with { MaxAgeHours = 0.5 }, _clock).CanRequestVariance);
        _clock.Advance(TimeSpan.FromHours(1));
        await Write(store, "second", RunResult.Passed, cached);
        var expired = gate.Evaluate(Block, _clock);
        Assert.Equal("Block", expired.Level);
        Assert.True(expired.CanRequestVariance);
        Assert.Equal(first.Evidence.ExpiresAt, expired.Evidence!.ExpiresAt);
        foreach (var at in new DateTimeOffset?[] { null, _clock.UtcNow.AddHours(2), cached.CachedExpiresAt })
        {
            cached.CachedMeasuredAt = at;
            await Write(store, "bad", RunResult.Passed, cached);
            Assert.False(gate.Evaluate(Block, _clock).CanRequestVariance);
            Assert.Equal("Block", gate.Evaluate(Block, _clock).Level);
        }
    }
}
