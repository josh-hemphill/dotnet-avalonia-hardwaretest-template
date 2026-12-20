using HardwareTest.Core.IO;
using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Serialization;
using HardwareTest.Core.Settings;
using HardwareTest.Tests.Fixtures;
using Xunit;

namespace HardwareTest.Tests.Reporting;

public sealed class SuiteStoreCompatibilityTests
{
    private static TestRunRecord Member(string id = "child") => new()
    {
        RunId = id,
        PlanName = "Channel test",
        Result = RunResult.Passed,
    };

    private static SuiteRunRecord Suite() => new()
    {
        SuiteRunId = "batch",
        SuiteName = "Batch",
        Result = RunResult.Passed,
        PlanRuns = [Member()],
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_sole_suite_backup_recovers_membership_before_the_first_aggregate(bool report)
    {
        using var temp = new TempDataDirectory();
        var runs = new FileRunStore(temp.RunsDirectory);
        var suites = new FileSuiteRunStore(runs, temp.RunsDirectory);
        var suite = Suite();
        suite.PlanRuns[0].ExecutionScope = RunExecutionScopes.DiagnosticSelection;
        await suites.SaveAsync(suite);
        var path = Path.Combine(suites.GetSuiteRunDirectory(suite.SuiteRunId), "suite-run.json");
        File.Move(path, path + ".bak");
        var aggregate = Member(suite.SuiteRunId);
        using var reports = new TypstReportService(runs, new AppSettings { DataDirectory = temp.Path });
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            report ? reports.GeneratePdfAsync(aggregate) : runs.SaveAsync(aggregate));
        Assert.Null(await runs.LoadAsync(suite.SuiteRunId));
        Assert.Empty(Directory.GetFiles(runs.GetRunDirectory(suite.SuiteRunId), "*.pdf"));
        Assert.True(Assert.Single((await suites.LoadAsync(suite.SuiteRunId))!.PlanRuns).IsDiagnosticSelection);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Regenerating_a_legacy_suite_preserves_the_stored_schema_and_uses_the_new_verdict(bool suppliedStore)
    {
        using var temp = new TempDataDirectory();
        var runs = new FileRunStore(temp.RunsDirectory);
        var suites = new FileSuiteRunStore(runs, temp.RunsDirectory);
        var old = Suite();
        var aggregate = Member(old.SuiteRunId);
        old.PlanRuns[0].SchemaVersion = aggregate.SchemaVersion = 5;
        await suites.SaveAsync(old);
        // Seed the pre-existing v5 aggregate without claiming a pending suite through a direct save.
        var directory = runs.GetRunDirectory(old.SuiteRunId);
        await AtomicFile.WriteJsonAsync(Path.Combine(directory, "run.json"), aggregate, AppJsonContext.Default.TestRunRecord);
        using var reports = new TypstReportService(runs, new AppSettings { DataDirectory = temp.Path }, suppliedStore ? suites : null);
        var first = await reports.GeneratePdfAsync(aggregate);
        var refreshed = Suite();
        refreshed.Result = refreshed.PlanRuns[0].Result = RunResult.Failed;
        var updated = await reports.GenerateSuitePdfAsync(refreshed);
        Assert.NotEqual(first, updated);
        Assert.True(File.Exists(updated));
        var saved = (await runs.LoadAsync(old.SuiteRunId))!;
        Assert.Equal(5, saved.SchemaVersion);
        Assert.Equal(RunResult.Failed, saved.Result);
        Assert.Equal(updated, Assert.Single(saved.Reports).PdfPath);
        Assert.Equal(5, (await runs.LoadAsync(old.PlanRuns[0].RunId))!.SchemaVersion);
        var embedded = Assert.Single((await suites.LoadAsync(old.SuiteRunId))!.PlanRuns);
        Assert.Equal(5, embedded.SchemaVersion);
        Assert.Equal(suppliedStore ? RunResult.Failed : RunResult.Passed, embedded.Result);
    }

    [Fact]
    public async Task An_existing_member_directory_conflict_is_reported_before_the_first_write()
    {
        using var temp = new TempDataDirectory();
        var runs = new FileRunStore(temp.RunsDirectory);
        var suites = new FileSuiteRunStore(runs, temp.RunsDirectory);
        await runs.SaveAsync(Member("existing?"));
        var suite = Suite();
        suite.PlanRuns.Add(Member("existing*"));
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => suites.SaveAsync(suite));
        Assert.Null(await runs.LoadAsync("child"));
        Assert.Equal("existing?", (await runs.LoadAsync("existing?"))!.RunId);
        Assert.Null(await suites.LoadAsync(suite.SuiteRunId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Direct_member_saves_wait_for_the_first_suite_publication(bool persistSuite)
    {
        using var temp = new TempDataDirectory();
        var runs = new FileRunStore(temp.RunsDirectory);
        var suites = new FileSuiteRunStore(runs, temp.RunsDirectory);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var suite = Suite();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publication = suites.PublishReportAsync(suite, runs, async candidate =>
        {
            entered.SetResult();
            await resume.Task.WaitAsync(timeout.Token);
            return candidate.SuiteRunId + ".pdf";
        }, persistSuite, timeout.Token);
        await entered.Task.WaitAsync(timeout.Token);
        var conflicting = Member();
        conflicting.ExecutionScope = RunExecutionScopes.DiagnosticSelection;
        var competingSave = runs.SaveAsync(conflicting, timeout.Token);
        var waiting = !competingSave.IsCompleted;
        resume.SetResult();
        Assert.Equal("batch.pdf", await publication.WaitAsync(timeout.Token));
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => competingSave);
        Assert.True(waiting);
        Assert.False((await runs.LoadAsync("child"))!.IsDiagnosticSelection);
        Assert.Equal(persistSuite, await suites.LoadAsync("batch") is not null);
    }
}
