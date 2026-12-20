using HardwareTest.Core.IO;
using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Serialization;
using HardwareTest.Core.Settings;
using HardwareTest.Tests.Fixtures;
using Xunit;

namespace HardwareTest.Tests.Reporting;

public sealed class LegacySuiteClaimTests
{
    private static TestRunRecord Run(string id) => new()
    {
        SchemaVersion = 5,
        RunId = id,
        PlanName = id,
        Result = RunResult.Passed,
    };

    private static SuiteRunRecord Batch(string id, TestRunRecord child) => new()
    {
        SuiteRunId = id,
        SuiteName = id,
        Result = RunResult.Passed,
        PlanRuns = [child],
    };

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, null)]
    [InlineData(true, true, null)]
    public async Task An_existing_suite_cannot_take_over_another_suites_v5_member(
        bool backupOnly, bool retainedOnly, bool? explicitLink)
    {
        using var temp = new TempDataDirectory();
        var runs = new FileRunStore(temp.RunsDirectory);
        var suites = new FileSuiteRunStore(runs, temp.RunsDirectory);
        // These two suites could be saved together before cross-suite ownership checks.
        // The first suite never published a PDF. Its ID still belongs to the second's child.
        var first = Batch("first", Run("child"));
        await suites.SaveAsync(Batch("second", Run("first")));
        await runs.SaveAsync(first.PlanRuns[0]);
        await AtomicFile.WriteJsonAsync(Path.Combine(suites.GetSuiteRunDirectory("first"), "suite-run.json"),
            first, AppJsonContext.Default.SuiteRunRecord);
        var secondPath = Path.Combine(suites.GetSuiteRunDirectory("second"), "suite-run.json");
        if (backupOnly) File.Move(secondPath, secondPath + ".bak");
        if (retainedOnly) File.Delete(Path.Combine(runs.GetRunDirectory("first"), "run.json"));

        var loaded = Assert.IsType<SuiteRunRecord>(await suites.LoadAsync("first"));
        using var reports = new TypstReportService(runs, new AppSettings { DataDirectory = temp.Path },
            explicitLink == true ? suites : null);
        Dictionary<string, byte[]> Files()
        {
            return Directory.EnumerateFiles(temp.RunsDirectory, "*", SearchOption.AllDirectories)
            .ToDictionary(path => path, File.ReadAllBytes);
        }

        var before = Files();
        _ = await Assert.ThrowsAsync<InvalidDataException>(() =>
            explicitLink is null ? suites.SaveAsync(loaded) : reports.GenerateSuitePdfAsync(loaded));
        Assert.Null(loaded.ReportPdfPath);
        var after = Files();
        Assert.Equal(before.Keys.Order(), after.Keys.Order());
        foreach (var (path, bytes) in before) Assert.Equal(bytes, after[path]);
    }
}
