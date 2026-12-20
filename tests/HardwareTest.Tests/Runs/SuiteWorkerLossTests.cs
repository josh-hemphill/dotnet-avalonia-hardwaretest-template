using System.Text.Json;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Serialization;
using HardwareTest.Core.Settings;
using HardwareTest.Core.Storage;
using HardwareTest.Tests.Fixtures;
using Xunit;

namespace HardwareTest.Tests.Runs;

public sealed class SuiteWorkerLossTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Failed_delivery_rejects_even_empty_suite_evidence(bool healthVariances, bool reload)
    {
        using var temp = new TempDataDirectory();
        var runs = new FileRunStore(temp.RunsDirectory);
        var run = FailedDelivery();
        if (healthVariances) run.SuiteHealthVariances = [];
        else run.SuiteCommissioningScopes = [];
        var path = Path.Combine(runs.GetRunDirectory(run.RunId), "run.json");
        if (!reload)
        {
            _ = await Assert.ThrowsAsync<InvalidDataException>(() => runs.SaveAsync(run));
            Assert.False(File.Exists(path));
            return;
        }

        var bytes = JsonSerializer.SerializeToUtf8Bytes(run, AppJsonContext.Default.TestRunRecord);
        await File.WriteAllBytesAsync(path, bytes);
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => runs.LoadAsync(run.RunId));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_suite_cannot_reuse_a_failed_delivery_id(bool storedAsAggregate)
    {
        using var temp = new TempDataDirectory();
        var runs = new FileRunStore(temp.RunsDirectory);
        var suites = new FileSuiteRunStore(runs, temp.RunsDirectory);
        var run = FailedDelivery();
        await runs.SaveAsync(run);
        Assert.Equal(RunResult.Passed, (await runs.LoadAsync(run.RunId))!.WorkerDeliveryResult);
        var path = Path.Combine(runs.GetRunDirectory(run.RunId), "run.json");
        if (storedAsAggregate)
        {
            run.SuiteHealthVariances = [];
            await File.WriteAllBytesAsync(path, JsonSerializer.SerializeToUtf8Bytes(run, AppJsonContext.Default.TestRunRecord));
        }

        var before = await File.ReadAllBytesAsync(path);
        var suite = new SuiteRunRecord { SuiteRunId = run.RunId, PlanRuns = [Attempt("child")] };
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => suites.SaveAsync(suite));
        Assert.Null(await runs.LoadAsync("child"));
        Assert.Null(await suites.LoadAsync(run.RunId));
        Assert.Equal(before, await File.ReadAllBytesAsync(path));

        suite.SuiteRunId = "other";
        await suites.SaveAsync(suite);
        Assert.Equal("child", Assert.Single((await suites.LoadAsync("other"))!.PlanRuns).RunId);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Worker_loss_cannot_replace_a_retained_or_in_progress_member(bool inProgress, bool backupOnly)
    {
        using var temp = new TempDataDirectory();
        var runs = new FileRunStore(temp.RunsDirectory);
        var suites = new FileSuiteRunStore(runs, temp.RunsDirectory);
        var member = Attempt("member", inProgress);
        var suite = new SuiteRunRecord
        {
            SuiteRunId = "batch",
            PlanRuns = [member],
            StartedAt = DateTimeOffset.UtcNow,
            Result = member.Result,
        };
        await suites.SaveAsync(suite);
        var suitePath = Path.Combine(suites.GetSuiteRunDirectory("batch"), "suite-run.json");
        var suiteBytes = File.ReadAllBytes(suitePath);
        if (backupOnly) File.Move(suitePath, suitePath + ".bak");

        var directory = runs.GetRunDirectory(member.RunId);
        var runPath = Path.Combine(directory, "run.json");
        var runBytes = File.ReadAllBytes(runPath);
        var settings = new AppSettings { RunRetentionDays = 1, RunRetentionMaxRuns = 0 };
        var retention = new RunRetentionService(settings, temp.RunsDirectory).Prune();
        if (inProgress) Assert.Contains(directory, retention.SkippedInProgress);
        else Assert.Equal(directory, Assert.Single(retention.DeletedPaths));

        var reopened = new FileRunStore(temp.RunsDirectory);
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.SaveAsync(LostAttempt(member.RunId)));
        if (inProgress) Assert.Equal(runBytes, File.ReadAllBytes(runPath));
        else Assert.False(Directory.Exists(directory));
        Assert.False(File.Exists(runPath + ".bak"));
        Assert.Equal(backupOnly, File.Exists(suitePath + ".bak"));
        Assert.Equal(!backupOnly, File.Exists(suitePath));
        Assert.Equal(suiteBytes, File.ReadAllBytes(backupOnly ? suitePath + ".bak" : suitePath));

        var saved = await suites.LoadAsync("batch");
        Assert.NotNull(saved);
        Assert.False(Assert.Single(saved.PlanRuns).HasWorkerLoss);
        await suites.SaveAsync(saved);
        Assert.Equal(member.Result, (await reopened.LoadAsync(member.RunId))!.Result);
    }

    [Fact]
    public async Task Reload_rejects_partial_diagnostics_embedded_in_a_suite()
    {
        using var temp = new TempDataDirectory();
        var suites = new FileSuiteRunStore(new FileRunStore(temp.RunsDirectory), temp.RunsDirectory);
        var suite = new SuiteRunRecord { SuiteRunId = "batch", PlanRuns = [LostAttempt("member")] };
        var path = Path.Combine(suites.GetSuiteRunDirectory("batch"), "suite-run.json");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(suite, AppJsonContext.Default.SuiteRunRecord);
        File.WriteAllBytes(path, bytes);

        _ = await Assert.ThrowsAsync<InvalidDataException>(() => suites.LoadAsync("batch"));
        Assert.Equal(bytes, File.ReadAllBytes(path));
        Assert.False(Directory.Exists(Path.Combine(temp.RunsDirectory, "member")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Standalone_worker_loss_can_be_saved_once_even_with_an_unrelated_suite(bool provisional)
    {
        using var temp = new TempDataDirectory();
        var runs = new FileRunStore(temp.RunsDirectory);
        var suites = new FileSuiteRunStore(runs, temp.RunsDirectory);
        await suites.SaveAsync(new SuiteRunRecord { SuiteRunId = "batch", PlanRuns = [Attempt("other")] });
        if (provisional) await runs.SaveAsync(Attempt("solo", inProgress: true));

        var loss = LostAttempt("solo");
        await runs.SaveAsync(loss);
        Assert.True((await runs.LoadAsync("solo"))!.HasWorkerLoss);
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => runs.SaveAsync(loss));
    }

    [Fact]
    public async Task Ordinary_completion_of_an_existing_member_does_not_reread_suite_documents()
    {
        using var temp = new TempDataDirectory();
        var runs = new FileRunStore(temp.RunsDirectory);
        var suites = new FileSuiteRunStore(runs, temp.RunsDirectory);
        await suites.SaveAsync(new SuiteRunRecord { SuiteRunId = "batch", PlanRuns = [Attempt("member", inProgress: true)] });

        runs.Memberships.BeforeReadForTesting = path => Assert.Fail($"Unexpected membership read of {path}");
        await runs.SaveAsync(Attempt("member"));
        Assert.Equal(RunResult.Passed, (await runs.LoadAsync("member"))!.Result);
    }

    private static TestRunRecord Attempt(string id, bool inProgress = false) => new()
    {
        RunId = id,
        StartedAt = DateTimeOffset.UnixEpoch,
        CompletedAt = inProgress ? null : DateTimeOffset.UnixEpoch.AddSeconds(1),
        IsInProgress = inProgress,
        Result = inProgress ? RunResult.Unknown : RunResult.Passed,
        ExecutionScope = RunExecutionScopes.FullSuite,
        Selection = new("", "", new string('a', 64), "", RunExecutionScopes.FullSuite, null, null, true),
    };

    private static TestRunRecord FailedDelivery()
    {
        var run = Attempt("solo");
        run.WorkerDeliveryResult = run.Result;
        run.Result = RunResult.Error;
        run.ErrorMessage = "Worker delivery failed.";
        return run;
    }

    private static TestRunRecord LostAttempt(string id)
    {
        var run = Attempt(id);
        run.Result = RunResult.Cancelled;
        run.WorkerLoss = new WorkerLossDiagnostics
        {
            Version = WorkerLossDiagnostics.CurrentVersion,
            RunId = id,
            Generation = 1,
            Attempt = 1,
            MissingTerminalSummary = true,
            SawTerminalProgress = false,
            ReceivedFrames = 0,
            ReceivedSamples = 0,
            LimitReached = false,
            SpoolFailed = false,
            ProjectionFailed = false,
            Truncated = false,
            Frames = [],
        };
        return run;
    }
}
