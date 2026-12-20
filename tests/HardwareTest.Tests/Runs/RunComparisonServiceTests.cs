using HardwareTest.Core.Runs;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Host.Worker;
using Xunit;

namespace HardwareTest.Tests.Runs;

public sealed class RunComparisonServiceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Compare_marks_marker_units_unavailable_when_they_differ(bool mixedCurrent)
    {
        using var directory = new Fixtures.TempDataDirectory();
        var store = new FileRunStore(directory.Path);
        var previous = SampleRun("previous", DateTimeOffset.UnixEpoch, "SN-1", "sample", ("marker", -30));
        previous.Samples[0].Unit = "dBm";
        var current = SampleRun("current", DateTimeOffset.UnixEpoch.AddHours(1), "SN-1", "sample", ("marker", -49));
        current.Samples[0].Unit = "dBV";
        if (mixedCurrent) current.Samples.Add(new StoredSample { Channel = "marker", Value = -31, Unit = "dBm" });
        await store.SaveAsync(previous);
        await store.SaveAsync(current);

        var report = await new RunComparisonService(store).CompareAsync("current", "previous");
        var row = Assert.Single(report.Metrics);
        Assert.True(row.Unavailable);
        Assert.Equal("Measurement units differ", row.UnavailableReason);
        Assert.Null(row.PercentDelta);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompareToPrevious_rejects_current_worker_failure_without_listing_runs(bool deliveryFailed)
    {
        using var directory = new Fixtures.TempDataDirectory();
        var store = new StaleRunList(new FileRunStore(directory.Path), []);
        var current = WorkerAttempt("current", DateTimeOffset.UnixEpoch);
        FailWorker(current, deliveryFailed);

        var report = await new RunComparisonService(store).CompareToPreviousAsync(current);

        Assert.Equal(0, store.ListCount);
        Assert.Empty(store.LoadedIds);
        Assert.Equal(current.RunId, report.CurrentRunId);
        Assert.Null(report.PreviousRunId);
        Assert.Empty(report.Metrics);
        Assert.Equal("Partial worker diagnostics are unavailable for measurement comparison.", report.OperatorSummary);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompareToPrevious_skips_prior_that_failed_after_listing(bool deliveryFailed)
    {
        using var directory = new Fixtures.TempDataDirectory();
        var files = new FileRunStore(directory.Path);
        var start = DateTimeOffset.UnixEpoch;
        await files.SaveAsync(SampleRun("oldest", start, "SN-1", "sample", ("VDC", 1)));
        await files.SaveAsync(SampleRun("previous", start.AddMinutes(1), "SN-1", "sample", ("VDC", 8)));
        await files.SaveAsync(SampleRun("other-dut", start.AddMinutes(2), "SN-2", "sample", ("VDC", 2)));
        var attempt = WorkerAttempt("attempt", start.AddMinutes(3));
        await files.SaveAsync(attempt);
        var current = SampleRun("current", start.AddMinutes(4), "SN-1", "sample", ("VDC", 9));
        await files.SaveAsync(current);
        var store = new StaleRunList(files, await files.ListAsync());
        FailWorker(attempt, deliveryFailed);
        await files.SaveAsync(attempt);

        var report = await new RunComparisonService(store).CompareToPreviousAsync(current);

        Assert.Equal("previous", report.PreviousRunId);
        Assert.Equal(8, Assert.Single(report.Metrics).PreviousMean);
        Assert.Equal(1, store.ListCount);
        Assert.Equal(["attempt", "previous"], store.LoadedIds.Where(id => id != current.RunId));

        var direct = await new RunComparisonService(files).CompareAsync(current.RunId, attempt.RunId);
        Assert.Empty(direct.Metrics);
        Assert.Equal("Partial worker diagnostics are unavailable for measurement comparison.", direct.OperatorSummary);
    }

    private static TestRunRecord WorkerAttempt(string id, DateTimeOffset started)
    {
        var run = SampleRun(id, started, "SN-1", "sample");
        run.Selection = OpenTapRunAdmission.Capture(Guid.NewGuid(), null, [], false, null, true).Evidence;
        run.ExecutionScope = run.Selection.ExecutionScope;
        run.IsInProgress = true;
        run.Result = RunResult.Unknown;
        return run;
    }

    private static void FailWorker(TestRunRecord run, bool deliveryFailed)
    {
        run.IsInProgress = false;
        run.CompletedAt = run.StartedAt.AddSeconds(30);
        run.Result = RunResult.Error;
        if (deliveryFailed)
        {
            run.WorkerDeliveryResult = RunResult.Passed;
            run.ErrorMessage = "Worker delivery failed.";
            run.Samples.Add(new StoredSample { Channel = "VDC", Value = 100, Timestamp = run.StartedAt });
        }
        else
        {
            using var recovery = new WorkerProgressRecovery(run.RunId, 1, 1, () => new MemoryStream());
            recovery.Receive(new() { Message = "Reading", Sample = new("VDC", 0, 100, run.StartedAt) });
            run.WorkerLoss = recovery.Recover();
        }
    }

    private sealed class StaleRunList(IRunStore store, IReadOnlyList<TestRunSummary> summaries) : IRunStore
    {
        public int ListCount { get; private set; }
        public List<string> LoadedIds { get; } = [];

        public Task<IReadOnlyList<TestRunSummary>> ListAsync(CancellationToken cancellationToken)
        {
            ListCount++;
            return Task.FromResult(summaries);
        }

        public Task<TestRunRecord?> LoadAsync(string runId, CancellationToken cancellationToken)
        {
            LoadedIds.Add(runId);
            return store.LoadAsync(runId, cancellationToken);
        }

        public Task SaveAsync(TestRunRecord run, CancellationToken cancellationToken) => throw new NotSupportedException();
        public string GetRunDirectory(string runId) => store.GetRunDirectory(runId);
    }

    [Fact]
    public async Task CompareToPrevious_uses_latest_earlier_same_dut_and_plan()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ht-cmp-" + Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(dir);
        try
        {
            var store = new FileRunStore(dir);
            var t0 = new DateTimeOffset(2026, 8, 20, 10, 0, 0, TimeSpan.Zero);
            var t1 = t0.AddHours(1);
            var t2 = t0.AddHours(2);
            await store.SaveAsync(SampleRun("older", t0, "SN-1", "sample", ("VDC", 10.0)));
            await store.SaveAsync(SampleRun("previous", t1, "SN-1", "sample", ("VDC", 8.0)));
            await store.SaveAsync(SampleRun("other-dut", t1, "SN-2", "sample", ("VDC", 1.0)));
            var current = SampleRun("current", t2, "SN-1", "sample", ("VDC", 9.0), ("VDC", double.NaN));
            await store.SaveAsync(current);

            var report = await new RunComparisonService(store).CompareToPreviousAsync(current);

            Assert.Equal("current", report.CurrentRunId);
            Assert.Equal("previous", report.PreviousRunId);
            Assert.Contains("previous", report.OperatorSummary, StringComparison.Ordinal);
            var vdc = Assert.Single(report.Metrics);
            Assert.Equal("VDC", vdc.MetricKey);
            Assert.Equal(9.0, vdc.CurrentMean);
            Assert.Equal(8.0, vdc.PreviousMean);
            Assert.False(vdc.Unavailable);
            _ = Assert.NotNull(vdc.PercentDelta);
            Assert.Equal(12.5, vdc.PercentDelta.Value);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task CompareToPrevious_lists_missing_metrics_as_unavailable()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ht-cmp-miss-" + Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(dir);
        try
        {
            var store = new FileRunStore(dir);
            var t0 = new DateTimeOffset(2026, 8, 21, 8, 0, 0, TimeSpan.Zero);
            await store.SaveAsync(SampleRun("prev", t0, "SN-M", "sample", ("VDC", 5.0)));
            var current = SampleRun("cur", t0.AddMinutes(10), "SN-M", "sample", ("VDC", 5.0), ("IDC", 0.2));
            await store.SaveAsync(current);

            var report = await new RunComparisonService(store).CompareToPreviousAsync(current);

            Assert.Equal(2, report.Metrics.Count);
            var idc = Assert.Single(report.Metrics, m => m.MetricKey == "IDC");
            Assert.True(idc.Unavailable);
            Assert.Equal("Not in previous run", idc.UnavailableReason);
            Assert.Equal(0.2, idc.CurrentMean);
            Assert.Null(idc.PreviousMean);

            var vdc = Assert.Single(report.Metrics, m => m.MetricKey == "VDC");
            Assert.False(vdc.Unavailable);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task CompareToPrevious_groups_by_effective_metric_key()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ht-cmp-key-" + Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(dir);
        try
        {
            var store = new FileRunStore(dir);
            var t0 = new DateTimeOffset(2026, 8, 22, 9, 0, 0, TimeSpan.Zero);
            await store.SaveAsync(new TestRunRecord
            {
                RunId = "prev",
                PlanId = "sample",
                PlanName = "Sample",
                DutSerial = "SN-K",
                StartedAt = t0,
                Result = RunResult.Passed,
                Samples =
                [
                    new StoredSample
                    {
                        Channel = "ch-a",
                        MetricKey = "rail.vdc",
                        Value = 12.0,
                        Unit = "V",
                        Timestamp = t0,
                    },
                ],
            });
            var current = new TestRunRecord
            {
                RunId = "cur",
                PlanId = "sample",
                PlanName = "Sample",
                DutSerial = "SN-K",
                StartedAt = t0.AddHours(1),
                Result = RunResult.Passed,
                Samples =
                [
                    new StoredSample
                    {
                        Channel = "ch-b",
                        MetricKey = "rail.vdc",
                        Value = 11.0,
                        Unit = "V",
                        Timestamp = t0.AddHours(1),
                    },
                ],
            };
            await store.SaveAsync(current);

            var report = await new RunComparisonService(store).CompareToPreviousAsync(current);
            var row = Assert.Single(report.Metrics);
            Assert.Equal("rail.vdc", row.MetricKey);
            Assert.Equal(11.0, row.CurrentMean);
            Assert.Equal(12.0, row.PreviousMean);
            Assert.Equal("V", row.Unit);
            Assert.False(row.Unavailable);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task CompareToPrevious_returns_empty_when_no_prior_run()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ht-cmp-none-" + Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(dir);
        try
        {
            var store = new FileRunStore(dir);
            var current = SampleRun(
                "only",
                new DateTimeOffset(2026, 8, 23, 12, 0, 0, TimeSpan.Zero),
                "SN-X",
                "sample",
                ("VDC", 1.0));
            await store.SaveAsync(current);

            var report = await new RunComparisonService(store).CompareToPreviousAsync(current);

            Assert.Null(report.PreviousRunId);
            Assert.Empty(report.Metrics);
            Assert.Contains("No previous run", report.OperatorSummary, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task CompareToPrevious_ignores_different_plan()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ht-cmp-plan-" + Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(dir);
        try
        {
            var store = new FileRunStore(dir);
            var t0 = new DateTimeOffset(2026, 8, 23, 14, 0, 0, TimeSpan.Zero);
            await store.SaveAsync(SampleRun("other-plan", t0, "SN-P", "board-demo", ("VDC", 3.0)));
            var current = SampleRun("cur", t0.AddHours(1), "SN-P", "sample", ("VDC", 3.0));
            await store.SaveAsync(current);

            var report = await new RunComparisonService(store).CompareToPreviousAsync(current);

            Assert.Null(report.PreviousRunId);
            Assert.Contains("No previous run", report.OperatorSummary, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static TestRunRecord SampleRun(
        string id,
        DateTimeOffset started,
        string dut,
        string plan,
        params (string Channel, double Value)[] samples)
        => new()
        {
            RunId = id,
            PlanId = plan,
            PlanName = plan,
            DutSerial = dut,
            StartedAt = started,
            Result = RunResult.Passed,
            Samples = [.. samples
                .Select(s => new StoredSample
                {
                    Channel = s.Channel,
                    Value = s.Value,
                    Timestamp = started,
                })],
        };
}
