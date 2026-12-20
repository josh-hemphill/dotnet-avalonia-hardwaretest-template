using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.Core.Storage;
using HardwareTest.Tests.Fixtures;
using Xunit;

namespace HardwareTest.Tests.Reporting;

public sealed class SuiteReservationTests
{
    private static TestRunRecord Member(string id, bool diagnostic) => new()
    {
        RunId = id,
        PlanName = "Channel test",
        StartedAt = DateTimeOffset.UtcNow.AddHours(-1),
        Result = RunResult.Passed,
        ExecutionScope = diagnostic ? RunExecutionScopes.DiagnosticSelection : null,
    };

    private static SuiteRunRecord Suite(string id, params TestRunRecord[] members) => new()
    {
        SuiteRunId = id,
        SuiteName = "Batch",
        StartedAt = DateTimeOffset.UtcNow.AddHours(-2),
        Result = RunResult.Passed,
        PlanRuns = [.. members],
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_pending_aggregate_does_not_displace_saved_records_during_count_retention(bool attemptOrdinarySave)
    {
        using var temp = new TempDataDirectory();
        var runs = new FileRunStore(temp.RunsDirectory);
        var suites = new FileSuiteRunStore(runs, temp.RunsDirectory);
        var suite = Suite("batch", Member("child", true));
        await suites.SaveAsync(suite);
        if (attemptOrdinarySave)
            _ = await Assert.ThrowsAsync<InvalidOperationException>(() => runs.SaveAsync(Member("batch", false)));

        var retention = new RunRetentionService(new AppSettings { RunRetentionDays = 0, RunRetentionMaxRuns = 2 }, temp.RunsDirectory);
        Assert.Empty(retention.Prune().DeletedPaths);
        Assert.True(Assert.Single((await suites.LoadAsync("batch"))!.PlanRuns).IsDiagnosticSelection);
        Assert.True((await runs.LoadAsync("child"))!.IsDiagnosticSelection);
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => runs.SaveAsync(Member("batch", false)));
    }

    [Theory]
    [InlineData("batch?", false)]
    [InlineData("batch?", true)]
    [InlineData("batch*", false)]
    [InlineData("batch*", true)]
    public async Task A_diagnostic_member_cannot_claim_another_suites_aggregate_directory(string memberId, bool backupOnly)
    {
        using var temp = new TempDataDirectory();
        var runs = new FileRunStore(temp.RunsDirectory);
        var suites = new FileSuiteRunStore(runs, temp.RunsDirectory);
        var original = Suite("batch?", Member("original", false));
        await suites.SaveAsync(original);
        var path = Path.Combine(suites.GetSuiteRunDirectory(original.SuiteRunId), "suite-run.json");
        if (backupOnly) File.Move(path, path + ".bak");

        var second = Suite("second", Member("first", false), Member(memberId, true));
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => suites.SaveAsync(second));
        Assert.Null(await runs.LoadAsync("first"));
        Assert.Null(await runs.LoadAsync(memberId));
        Assert.Null(await suites.LoadAsync("second"));
        using var reports = new TypstReportService(runs, new AppSettings { DataDirectory = temp.Path }, suites);
        Assert.True(File.Exists(await reports.GenerateSuitePdfAsync(original)));
        Assert.False((await runs.LoadAsync("batch?"))!.IsDiagnosticSelection);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_independent_diagnostic_run_cannot_reclassify_an_unreported_suite(bool report)
    {
        using var temp = new TempDataDirectory();
        var runs = new FileRunStore(temp.RunsDirectory);
        var suites = new FileSuiteRunStore(runs, temp.RunsDirectory);
        var suite = Suite("batch", Member("original", false));
        await suites.SaveAsync(suite);
        using var reports = new TypstReportService(runs, new AppSettings { DataDirectory = temp.Path }, suites);
        var diagnostic = Member("batch", true);
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            report ? reports.GeneratePdfAsync(diagnostic) : runs.SaveAsync(diagnostic));
        Assert.Null(await runs.LoadAsync("batch"));
        Assert.Empty(Directory.GetFiles(runs.GetRunDirectory("batch"), "*.pdf"));

        suite.PlanRuns.Add(Member("later", true));
        Assert.True(File.Exists(await reports.GenerateSuitePdfAsync(suite)));
        Assert.True((await runs.LoadAsync("batch"))!.IsDiagnosticSelection);
    }
}
