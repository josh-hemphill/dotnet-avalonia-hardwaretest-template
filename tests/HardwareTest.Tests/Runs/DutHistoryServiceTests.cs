using HardwareTest.Core.Runs;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Host.Worker;
using HardwareTest.Tests.Fixtures;
using Xunit;

namespace HardwareTest.Tests.Runs;

public sealed class DutHistoryServiceTests
{
    [Fact]
    public async Task Optional_station_fixture_and_lot_fields_neither_join_different_duts_nor_split_one_dut()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var requirements = ProgramRequirements.FromSidecar(new ProgramSidecar
        {
            SessionFields =
            [
                new("stationId", "Station", "string"),
                new("fixtureId", "Fixture", "string") { Pattern = "FX-[0-9]+" },
                new("dutLot", "DUT lot", "string"),
            ],
        }, "board");
        var start = DateTimeOffset.UtcNow.AddMinutes(-10);
        async Task<TestRunRecord> Save(int index, string serial, string station, string fixture, string lot, double reading)
        {
            var session = new OperatorSession();
            var input = new Dictionary<string, string> { ["stationId"] = station, ["fixtureId"] = fixture, ["dutLot"] = lot };
            Assert.True(session.TryConfirm(requirements, serial, null, null, "Kim", "board", input, out var error, out _), error);
            var dut = session.ToDutIdentity();
            var run = new TestRunRecord
            {
                RunId = $"history-{index}",
                PlanId = "board",
                PlanName = "Board test",
                DutSerial = dut.Serial,
                SessionFields = new(dut.SessionFields),
                StartedAt = start.AddMinutes(index),
                CompletedAt = start.AddMinutes(index + 1),
                Result = RunResult.Passed,
                Samples = [new StoredSample { Channel = "VDC", MetricKey = "VDC", HistoryEnabled = true, Value = reading, Timestamp = start.AddMinutes(index) }],
            };
            await store.SaveAsync(run);
            return Assert.IsType<TestRunRecord>(await store.LoadAsync(run.RunId));
        }

        var previous = await Save(1, "DUT-1", "", "", "", 10);
        Assert.Empty(previous.SessionFields);
        _ = await Save(2, "DUT-2", "A", "FX-7", "001", 99);
        var current = await Save(3, "DUT-1", "A", "FX-7", "001", 10);
        var history = await new DutHistoryService(store).AnalyzeAsync(current);
        Assert.Equal(1, history.PriorRunCount);
        Assert.Equal(10, Assert.Single(history.Metrics).PriorMean);
        Assert.Equal(previous.RunId, (await new RunComparisonService(store).CompareToPreviousAsync(current)).PreviousRunId);
    }

    [Theory]
    [InlineData(RunExecutionScopes.FullSuite, RunExecutionScopes.DiagnosticSelection)]
    [InlineData(RunExecutionScopes.DiagnosticSelection, RunExecutionScopes.FullSuite)]
    public async Task Previous_and_trend_baselines_keep_diagnostics_separate(string scope, string otherScope)
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var start = DateTimeOffset.UtcNow.AddHours(-1);
        TestRunRecord Record(string id, int index, string executionScope, double value)
        {
            return new()
            {
                RunId = id,
                PlanId = "sample",
                PlanName = "Sample Hardware Suite",
                DutSerial = "SN-HIST",
                ExecutionScope = executionScope,
                StartedAt = start.AddMinutes(index),
                CompletedAt = start.AddMinutes(index + 1),
                Result = RunResult.Passed,
                Samples = [new StoredSample { Channel = "VDC", MetricKey = "VDC", HistoryEnabled = true, Value = value, Timestamp = start.AddMinutes(index) }],
            };
        }

        await store.SaveAsync(Record("eligible", 1, scope, 10));
        await store.SaveAsync(Record("different", 2, otherScope, 100));
        var current = Record("current", 3, scope, 10);
        await store.SaveAsync(current);
        var trend = await new DutHistoryService(store, priorLimit: 1).AnalyzeAsync(current);
        Assert.Equal(1, trend.PriorRunCount);
        Assert.Equal(10d, Assert.Single(trend.Metrics).PriorMean);
        var comparisons = new RunComparisonService(store);
        Assert.Equal("eligible", (await comparisons.CompareToPreviousAsync(current)).PreviousRunId);
        Assert.Empty((await comparisons.CompareAsync(current.RunId, "different")).Metrics);
    }

    private static TestRunRecord HistoryRun(string id, int minute)
    {
        var start = DateTimeOffset.UnixEpoch;
        var selection = OpenTapRunAdmission.Capture(Guid.NewGuid(), null, [], false, null, true).Evidence;
        return new()
        {
            RunId = id,
            PlanId = "sample",
            PlanName = "Sample",
            DutSerial = "SN-HIST",
            ExecutionScope = selection.ExecutionScope,
            Selection = selection,
            StartedAt = start.AddMinutes(minute),
            CompletedAt = start.AddMinutes(minute + 1),
            Result = RunResult.Passed,
            Samples = [new StoredSample { Channel = "VDC", Value = 10, HistoryEnabled = true, Timestamp = start.AddMinutes(minute) }],
        };
    }

    [Fact]
    public async Task Analyze_reports_worker_loss_as_unavailable_and_excludes_it_from_later_history()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var service = new DutHistoryService(store, priorLimit: 1);

        await store.SaveAsync(HistoryRun("prior", 0));
        var current = HistoryRun("interrupted", 1);
        using var recovery = new WorkerProgressRecovery(current.RunId, 1, 1, () => new MemoryStream());
        recovery.Receive(new() { Message = "Reading", Sample = new("VDC", 0, 100, current.StartedAt) });
        current.Result = RunResult.Error;
        current.Samples.Clear();
        current.WorkerLoss = recovery.Recover();
        await store.SaveAsync(current);

        var report = await service.AnalyzeAsync(current);
        Assert.Contains("unavailable", report.OperatorSummary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("worker failure", report.OperatorSummary, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, report.PriorRunCount);
        Assert.Empty(report.Metrics);

        var later = await service.AnalyzeAsync(HistoryRun("later", 2));
        Assert.Equal(1, later.PriorRunCount);
        Assert.Equal(10d, Assert.Single(later.Metrics).PriorMean);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Analyze_rechecks_worker_failure_after_listing_and_keeps_the_last_compatible_prior(bool deliveryFailed)
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        await store.SaveAsync(HistoryRun("prior", 0));
        var attempt = HistoryRun("attempt", 1);
        var completion = attempt.CompletedAt;
        attempt.CompletedAt = null;
        attempt.IsInProgress = true;
        attempt.Result = RunResult.Unknown;
        attempt.Samples.Clear();
        await store.SaveAsync(attempt);
        var summaries = await store.ListAsync();
        Assert.False(Assert.Single(summaries, s => s.RunId == attempt.RunId).HasWorkerLoss);

        attempt.IsInProgress = false;
        attempt.CompletedAt = completion;
        attempt.Result = RunResult.Error;
        if (deliveryFailed)
        {
            attempt.WorkerDeliveryResult = RunResult.Passed;
            attempt.ErrorMessage = "Worker delivery failed.";
            attempt.Samples = [new StoredSample { Channel = "VDC", Value = 100, Timestamp = attempt.StartedAt }];
        }
        else
        {
            using var recovery = new WorkerProgressRecovery(attempt.RunId, 1, 1, () => new MemoryStream());
            recovery.Receive(new() { Message = "Reading", Sample = new("VDC", 0, 100, attempt.StartedAt) });
            attempt.WorkerLoss = recovery.Recover();
        }
        await store.SaveAsync(attempt);
        var service = new DutHistoryService(new StaleRunList(store, summaries), priorLimit: 1);
        var report = await service.AnalyzeAsync(HistoryRun("current", 2));
        Assert.Equal(1, report.PriorRunCount);
        Assert.Equal(10, Assert.Single(report.Metrics).PriorMean);
        Assert.Equal(DutHistorySeverity.Normal, report.OverallSeverity);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Previous_and_trend_baselines_ignore_an_attempt_that_finishes_skipped(bool listedBeforeCompletion)
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        await store.SaveAsync(HistoryRun("prior", 0));
        var attempt = HistoryRun("attempt", 1);
        attempt.Result = RunResult.Unknown;
        attempt.IsInProgress = true;
        attempt.CompletedAt = null;
        attempt.Samples.Clear();
        await store.SaveAsync(attempt);
        var current = HistoryRun("current", 2);
        await store.SaveAsync(current);
        var listed = await store.ListAsync();
        Assert.Equal(RunResult.Unknown, Assert.Single(listed, row => row.RunId == attempt.RunId).Result);

        attempt.Result = RunResult.Skipped;
        attempt.IsInProgress = false;
        attempt.CompletedAt = attempt.StartedAt.AddSeconds(30);
        attempt.Samples.Add(new() { Channel = "VDC", Value = double.NaN, RowVerdict = "Skipped", SkipReason = "No adapter" });
        await store.SaveAsync(attempt);
        var reader = new StaleRunList(store, listedBeforeCompletion ? listed : await store.ListAsync());
        var trend = await new DutHistoryService(reader, priorLimit: 1).AnalyzeAsync(current);
        Assert.Equal(10, Assert.Single(trend.Metrics).PriorMean);
        var comparison = await new RunComparisonService(reader).CompareToPreviousAsync(current);
        Assert.Equal("prior", comparison.PreviousRunId);
        Assert.Equal(10, Assert.Single(comparison.Metrics).PreviousMean);
    }

    private sealed class StaleRunList(IRunStore store, IReadOnlyList<TestRunSummary> summaries) : IRunStore
    {
        public Task<IReadOnlyList<TestRunSummary>> ListAsync(CancellationToken cancellationToken) => Task.FromResult(summaries);
        public Task<TestRunRecord?> LoadAsync(string runId, CancellationToken cancellationToken) => store.LoadAsync(runId, cancellationToken);
        public Task SaveAsync(TestRunRecord run, CancellationToken cancellationToken) => throw new NotSupportedException();
        public string GetRunDirectory(string runId) => store.GetRunDirectory(runId);
    }

    [Fact]
    public async Task Analyze_flags_watch_when_channel_mean_shifts_over_5_percent()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ht-dut-hist-" + Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(dir);
        try
        {
            var store = new FileRunStore(dir);
            var prior = new TestRunRecord
            {
                RunId = "prior-1",
                PlanId = "sample",
                PlanName = "Sample Hardware Suite",
                DutSerial = "SN-HIST",
                StartedAt = DateTimeOffset.UtcNow.AddHours(-1),
                CompletedAt = DateTimeOffset.UtcNow.AddHours(-1).AddMinutes(5),
                Result = RunResult.Passed,
                Samples =
                [
                    new StoredSample { Channel = "VDC", Value = 10.0, Timestamp = DateTimeOffset.UtcNow.AddHours(-1) },
                    new StoredSample { Channel = "VDC", Value = 10.0, Timestamp = DateTimeOffset.UtcNow.AddHours(-1).AddSeconds(1) },
                ],
            };
            await store.SaveAsync(prior);

            var current = new TestRunRecord
            {
                RunId = "current-1",
                PlanId = "sample",
                PlanName = "Sample Hardware Suite",
                DutSerial = "SN-HIST",
                StartedAt = DateTimeOffset.UtcNow,
                CompletedAt = DateTimeOffset.UtcNow,
                Result = RunResult.Passed,
                Samples =
                [
                    new StoredSample
                    {
                        Channel = "VDC",
                        MetricKey = "VDC",
                        Value = 9.2,
                        Timestamp = DateTimeOffset.UtcNow,
                        HistoryEnabled = true,
                    },
                ],
            };

            var service = new DutHistoryService(store);
            var report = await service.AnalyzeAsync(current);
            Assert.Equal(1, report.PriorRunCount);
            Assert.Equal(DutHistorySeverity.Watch, report.OverallSeverity);
            Assert.Contains("Watch", report.OperatorSummary, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("VDC", report.OperatorSummary, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Analyze_returns_ok_when_within_threshold()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ht-dut-hist-ok-" + Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(dir);
        try
        {
            var store = new FileRunStore(dir);
            await store.SaveAsync(new TestRunRecord
            {
                RunId = "p1",
                PlanId = "sample",
                PlanName = "Sample",
                DutSerial = "SN-OK",
                StartedAt = DateTimeOffset.UtcNow.AddDays(-1),
                Result = RunResult.Passed,
                Samples =
                [
                    new StoredSample
                    {
                        Channel = "raw",
                        MetricKey = "rail.3v3",
                        Value = 1.0,
                        Timestamp = DateTimeOffset.UtcNow,
                    },
                ],
            });

            var report = await new DutHistoryService(store).AnalyzeAsync(new TestRunRecord
            {
                RunId = "c1",
                PlanId = "sample",
                PlanName = "Sample",
                DutSerial = "SN-OK",
                StartedAt = DateTimeOffset.UtcNow,
                Result = RunResult.Passed,
                Samples =
                [
                    new StoredSample
                    {
                        Channel = "other",
                        MetricKey = "rail.3v3",
                        Value = 1.02,
                        Timestamp = DateTimeOffset.UtcNow,
                        HistoryEnabled = true,
                    },
                ],
            });

            Assert.Equal(DutHistorySeverity.Normal, report.OverallSeverity);
            Assert.Contains(report.Metrics, m => m.Channel == "rail.3v3");
            Assert.Contains("OK", report.OperatorSummary, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Analyze_uses_per_metric_alert_threshold_from_sample()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ht-dut-hist-thr-" + Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(dir);
        try
        {
            var store = new FileRunStore(dir);
            await store.SaveAsync(new TestRunRecord
            {
                RunId = "prior",
                PlanId = "sample",
                PlanName = "Sample",
                DutSerial = "SN-THR",
                StartedAt = DateTimeOffset.UtcNow.AddHours(-1),
                Result = RunResult.Passed,
                Samples = [new StoredSample { Channel = "VDC", MetricKey = "VDC", Value = 10, Timestamp = DateTimeOffset.UtcNow }],
            });

            var current = new TestRunRecord
            {
                RunId = "cur",
                PlanId = "sample",
                PlanName = "Sample",
                DutSerial = "SN-THR",
                StartedAt = DateTimeOffset.UtcNow,
                Result = RunResult.Passed,
                Samples =
                [
                    new StoredSample
                    {
                        Channel = "VDC",
                        MetricKey = "VDC",
                        Value = 9.2, // 8% — default watch, but watch raised to 20 so Normal
                        HistoryEnabled = true,
                        HistoryWatchPercent = 20,
                        HistoryAlertPercent = 30,
                        Timestamp = DateTimeOffset.UtcNow,
                    },
                ],
            };

            var report = await new DutHistoryService(store).AnalyzeAsync(current);
            Assert.Equal(DutHistorySeverity.Normal, report.OverallSeverity);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(null)]
    public async Task Analyze_skips_metric_when_history_disabled_or_unknown(bool? enabled)
    {
        var dir = Path.Combine(Path.GetTempPath(), "ht-dut-hist-off-" + Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(dir);
        try
        {
            var store = new FileRunStore(dir);
            await store.SaveAsync(new TestRunRecord
            {
                RunId = "prior",
                PlanId = "sample",
                PlanName = "Sample",
                DutSerial = "SN-OFF",
                StartedAt = DateTimeOffset.UtcNow.AddHours(-1),
                Result = RunResult.Passed,
                Samples = [new StoredSample { Channel = "VDC", MetricKey = "VDC", Value = 10, Timestamp = DateTimeOffset.UtcNow }],
            });

            var current = new TestRunRecord
            {
                RunId = "cur",
                PlanId = "sample",
                PlanName = "Sample",
                DutSerial = "SN-OFF",
                StartedAt = DateTimeOffset.UtcNow,
                Result = RunResult.Passed,
                Samples =
                [
                    new StoredSample
                    {
                        Channel = "VDC",
                        MetricKey = "VDC",
                        Value = 1,
                        HistoryEnabled = enabled,
                        Timestamp = DateTimeOffset.UtcNow,
                    },
                ],
            };

            var report = await new DutHistoryService(store).AnalyzeAsync(current);
            Assert.Equal(1, report.PriorRunCount);
            Assert.DoesNotContain(report.Metrics, m => m.Channel == "VDC");
            if (enabled is null)
            {
                Assert.Contains("history policy unknown", report.OperatorSummary, StringComparison.OrdinalIgnoreCase);
            }
            else
            {
                Assert.Contains("OK", report.OperatorSummary, StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
