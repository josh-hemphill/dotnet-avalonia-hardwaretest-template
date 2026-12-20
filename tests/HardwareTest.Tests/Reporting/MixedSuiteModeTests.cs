using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.Tests.Fixtures;
using Xunit;

namespace HardwareTest.Tests.Reporting;

public sealed class MixedSuiteModeTests
{
    [Theory]
    [InlineData("save", false)]
    [InlineData("report", false)]
    [InlineData("implicit", false)]
    [InlineData("save", true)]
    [InlineData("report", true)]
    [InlineData("implicit", true)]
    public async Task An_unrestricted_store_does_not_publish_a_mixed_batch(string operation, bool retained)
    {
        using var temp = new TempDataDirectory();
        var runs = new FileRunStore(temp.RunsDirectory);
        var suites = new FileSuiteRunStore(runs, temp.RunsDirectory);
        using var reports = new TypstReportService(runs, new AppSettings { DataDirectory = temp.Path },
            operation == "implicit" ? null : suites);
        var physical = new TestRunRecord { RunId = "one", PlanName = "One", Result = RunResult.Passed };
        var scripted = new TestRunRecord
        {
            RunId = "two",
            PlanName = "Two",
            Result = RunResult.Passed,
            Simulation = new("native-gpib", "digest", "fixture"),
        };
        var request = new SuiteRunRecord
        {
            SuiteRunId = "batch",
            SuiteName = "Alignment",
            Result = RunResult.Passed,
            PlanRuns = [physical],
        };
        if (retained)
        {
            await suites.SaveAsync(request);
            request.PlanRuns.Clear();
        }
        request.PlanRuns.Add(scripted);
        var before = Directory.EnumerateFiles(temp.RunsDirectory, "*", SearchOption.AllDirectories)
            .ToDictionary(path => path, File.ReadAllBytes);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            operation == "save" ? suites.SaveAsync(request) : reports.GenerateSuitePdfAsync(request));
        Assert.Contains("separate suites", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(before.Count, Directory.EnumerateFiles(temp.RunsDirectory, "*", SearchOption.AllDirectories).Count());
        foreach (var pair in before) Assert.Equal(pair.Value, await File.ReadAllBytesAsync(pair.Key));
        Assert.Null(request.ReportPdfPath);
    }
}
