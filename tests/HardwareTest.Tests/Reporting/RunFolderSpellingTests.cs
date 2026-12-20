using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.Tests.Fixtures;
using Xunit;

namespace HardwareTest.Tests.Reporting;

public sealed class RunFolderSpellingTests
{
    private static TestRunRecord Attempt(string id) => new() { RunId = id, PlanName = "Alignment", Result = RunResult.Passed };

    private static SuiteRunRecord Batch() => new()
    {
        SuiteRunId = "batch",
        SuiteName = "Inspection",
        PlanRuns = [Attempt("member")],
        Result = RunResult.Passed,
    };

    [Theory]
    [InlineData("load")]
    [InlineData("snapshot")]
    [InlineData("suite")]
    public async Task A_miss_does_not_choose_the_spelling_for_a_later_run_or_suite(string lookup)
    {
        using var temp = new TempDataDirectory();
        var runs = new FileRunStore(temp.RunsDirectory);
        var suites = new FileSuiteRunStore(runs, temp.RunsDirectory);
        using var reports = new TypstReportService(runs, new AppSettings { DataDirectory = temp.Path }, suites);
        switch (lookup)
        {
            case "load": Assert.Null(await runs.LoadAsync("PROBE")); break;
            case "snapshot": Assert.Null(await runs.LoadEvidenceSnapshotAsync("PROBE")); break;
            case "suite": Assert.Null(await suites.LoadAsync("BATCH")); break;
            default: throw new ArgumentOutOfRangeException(nameof(lookup));
        }
        Assert.Empty(Directory.EnumerateDirectories(temp.RunsDirectory));

        if (lookup == "suite")
        {
            var batch = Batch();
            await suites.SaveAsync(batch);
            batch.Result = batch.PlanRuns[0].Result = RunResult.Failed;
            await suites.SaveAsync(batch);
            _ = await reports.GenerateSuitePdfAsync(batch);
            Assert.Equal(RunResult.Failed, (await suites.LoadAsync("batch"))!.Result);
            Assert.Contains(await runs.ListAsync(), r => r.RunId == "batch" && r.Result == RunResult.Failed);
        }
        else
        {
            var run = Attempt("probe");
            await runs.SaveAsync(run);
            run.Result = RunResult.Failed;
            await runs.SaveAsync(run);
            _ = await reports.GeneratePdfAsync(run);
            Assert.Equal(RunResult.Failed, (await runs.LoadAsync("probe"))!.Result);
            Assert.Equal("probe", Assert.Single(await runs.ListAsync()).RunId);
        }
    }

    [Theory]
    [InlineData("single")]
    [InlineData("suite")]
    [InlineData("member")]
    public async Task Preexisting_empty_folder_must_not_strand_a_new_attempt(string target)
    {
        using var temp = new TempDataDirectory();
        var runs = new FileRunStore(temp.RunsDirectory);
        var suites = new FileSuiteRunStore(runs, temp.RunsDirectory);
        var folder = target == "suite" ? suites.GetSuiteRunDirectory("BATCH") : runs.GetRunDirectory(target.ToUpperInvariant());
        var exact = Path.Combine(Path.GetDirectoryName(folder)!, target == "suite" ? "batch" : target);
        var run = Attempt(target);
        var batch = Batch();
        Task Save()
        {
            return target == "single" ? runs.SaveAsync(run) : suites.SaveAsync(batch);
        }

        if (Directory.Exists(exact))
        {
            var error = await Assert.ThrowsAsync<InvalidDataException>(Save);
            Assert.Contains("spelling", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(Directory.EnumerateFiles(temp.RunsDirectory, "*.json", SearchOption.AllDirectories));
            return;
        }
        await Save();
        await Save();
        Assert.True(Directory.Exists(exact));
        Assert.Empty(Directory.EnumerateFiles(folder));
        Assert.NotNull(await runs.LoadAsync(target == "single" ? target : "member"));
    }
}
