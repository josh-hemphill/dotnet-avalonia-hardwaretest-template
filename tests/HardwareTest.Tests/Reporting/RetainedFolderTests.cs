using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.Tests.Fixtures;
using Xunit;

namespace HardwareTest.Tests.Reporting;

public sealed class RetainedFolderTests
{
    private static TestRunRecord Run(string id, bool diagnostic = false) => new()
    {
        RunId = id,
        PlanName = "Alignment",
        Result = RunResult.Passed,
        ExecutionScope = diagnostic ? RunExecutionScopes.DiagnosticSelection : null,
    };

    private static SuiteRunRecord Suite(string id, TestRunRecord member) => new()
    {
        SuiteRunId = id,
        SuiteName = "Inspection",
        PlanRuns = [member],
        Result = RunResult.Passed,
    };

    [Theory]
    [InlineData("save", false, false)]
    [InlineData("save", false, true)]
    [InlineData("save", true, false)]
    [InlineData("save", true, true)]
    [InlineData("report", false, false)]
    [InlineData("report", false, true)]
    [InlineData("report", true, false)]
    [InlineData("report", true, true)]
    [InlineData("preview", false, true)]
    [InlineData("suite", true, false)]
    [InlineData("member", false, true)]
    [InlineData("aggregate", true, true)]
    [InlineData("implicit", false, false)]
    public async Task Rejected_alias_leaves_original_member_available_for_regeneration(string route, bool diagnostic, bool backup)
    {
        using var temp = new TempDataDirectory();
        var runs = new FileRunStore(temp.RunsDirectory);
        var suites = new FileSuiteRunStore(runs, temp.RunsDirectory);
        using var reports = new TypstReportService(runs, new AppSettings { DataDirectory = temp.Path }, route == "implicit" ? null : suites);
        await suites.SaveAsync(Suite("batch", Run("probe", diagnostic)));
        var path = Path.Combine(suites.GetSuiteRunDirectory("batch"), "suite-run.json");
        if (backup) File.Move(path, path + ".bak");
        Directory.Delete(runs.GetRunDirectory("probe"), true);

        var alias = Run("PROBE", diagnostic);
        var other = Suite("PROBE", Run("unrelated"));
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => route switch
        {
            "save" => runs.SaveAsync(alias),
            "report" => reports.GeneratePdfAsync(alias),
            "preview" => reports.CompileTemplateAsync(alias),
            "suite" => suites.SaveAsync(other),
            "member" => suites.SaveAsync(Suite("another", alias)),
            "aggregate" or "implicit" => reports.GenerateSuitePdfAsync(other),
            _ => throw new ArgumentOutOfRangeException(nameof(route)),
        });
        Assert.False(Directory.Exists(Path.Combine(temp.RunsDirectory, "PROBE")));
        Assert.False(Directory.Exists(Path.Combine(temp.RunsDirectory, "suites", "PROBE")));
        Assert.Equal(backup, File.Exists(path + ".bak"));
        Assert.Equal(!backup, File.Exists(path));

        var original = (await suites.LoadAsync("batch"))!;
        await suites.SaveAsync(original);
        Assert.True(File.Exists(await reports.GenerateSuitePdfAsync(original)));
        Assert.Equal(diagnostic, (await runs.LoadAsync("probe"))!.IsDiagnosticSelection);
        Assert.Contains(await runs.ListAsync(), run => run.RunId == "probe");
        Assert.Contains(await runs.ListAsync(), run => run.RunId == "batch");
    }

    [Fact]
    public async Task Preview_of_unsaved_run_leaves_later_folder_spelling_open()
    {
        using var temp = new TempDataDirectory();
        var runs = new FileRunStore(temp.RunsDirectory);
        using var reports = new TypstReportService(runs, new AppSettings { DataDirectory = temp.Path });
        Assert.NotEmpty(await reports.CompileTemplateAsync(Run("PROBE")));
        Assert.Empty(Directory.EnumerateDirectories(temp.RunsDirectory));
        await runs.SaveAsync(Run("probe"));
        Assert.Equal("probe", Assert.Single(await runs.ListAsync()).RunId);
    }
}
