using System.Text.Json;
using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Serialization;
using HardwareTest.Core.Settings;
using HardwareTest.Tests.Fixtures;
using Xunit;

namespace HardwareTest.Tests.Reporting;

public sealed class SuiteDestinationTests
{
    private static TestRunRecord Run(string id, bool diagnostic = false) => new()
    {
        RunId = id,
        PlanName = id,
        Result = RunResult.Passed,
        ExecutionScope = diagnostic ? RunExecutionScopes.DiagnosticSelection : null,
    };

    private static SuiteRunRecord Batch(string id, TestRunRecord child) => new()
    {
        SuiteRunId = id,
        SuiteName = id,
        Result = RunResult.Passed,
        PlanRuns = [child],
    };

    [Theory]
    [InlineData(4, false)]
    [InlineData(4, true)]
    [InlineData(SchemaVersions.TestRunRecord + 1, false)]
    [InlineData(SchemaVersions.TestRunRecord + 1, true)]
    [InlineData(5, false)]
    [InlineData(5, true)]
    public async Task An_aggregate_must_be_writable_before_a_report_registers_children(int version, bool linked)
    {
        using var temp = new TempDataDirectory();
        var runs = new FileRunStore(temp.RunsDirectory);
        var suites = new FileSuiteRunStore(runs, temp.RunsDirectory);
        using var reports = new TypstReportService(runs, new AppSettings { DataDirectory = temp.Path }, linked ? suites : null);
        var aggregate = Run("batch");
        aggregate.SchemaVersion = version;
        aggregate.SuiteHealthVariances = [];
        var path = Path.Combine(runs.GetRunDirectory("batch"), "run.json");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(aggregate, AppJsonContext.Default.TestRunRecord);
        await File.WriteAllBytesAsync(path, bytes);
        var candidate = Batch("batch", Run("new"));
        if (version == 5)
        {
            Assert.True(File.Exists(await reports.GenerateSuitePdfAsync(candidate)));
            Assert.Equal(5, (await runs.LoadAsync("batch"))!.SchemaVersion);
            Assert.NotNull(await runs.LoadAsync("new"));
            Assert.Equal(linked, await suites.LoadAsync("batch") is not null);
            return;
        }
        _ = await Assert.ThrowsAsync<SchemaReadOnlyException>(() => reports.GenerateSuitePdfAsync(candidate));
        Assert.Null(await runs.LoadAsync("new"));
        Assert.Null(candidate.ReportPdfPath);
        Assert.Equal(path, Assert.Single(Directory.EnumerateFiles(temp.RunsDirectory, "*", SearchOption.AllDirectories)));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
    }

    [Theory]
    [InlineData(false, "read")]
    [InlineData(true, "read")]
    [InlineData(false, "open")]
    [InlineData(true, "open")]
    [InlineData(false, "changed")]
    [InlineData(true, "changed")]
    public async Task Unavailable_membership_stops_registration_until_the_original_scope_can_be_checked(bool soleBackup, string fault)
    {
        using var temp = new TempDataDirectory();
        var runs = new FileRunStore(temp.RunsDirectory);
        var suites = new FileSuiteRunStore(runs, temp.RunsDirectory);
        await suites.SaveAsync(Batch("batch", Run("probe", diagnostic: true)));
        var document = Path.Combine(suites.GetSuiteRunDirectory("batch"), "suite-run.json");
        if (soleBackup)
        {
            File.Move(document, document + ".bak");
            document += ".bak";
        }
        Directory.Delete(runs.GetRunDirectory("probe"), recursive: true);
        var before = await File.ReadAllBytesAsync(document);
        using var reports = new TypstReportService(runs, new AppSettings { DataDirectory = temp.Path }, suites);
        runs.Memberships.BeforeReadForTesting = path =>
        {
            Assert.Equal(document, path);
            throw fault switch
            {
                "open" => new UnauthorizedAccessException(),
                "changed" => new InvalidDataException(),
                _ => new IOException(),
            };
        };
        var error = await Assert.ThrowsAsync<IOException>(() => runs.SaveAsync(Run("probe")));
        Assert.Contains("retry", error.Message, StringComparison.OrdinalIgnoreCase);
        _ = await Assert.ThrowsAsync<IOException>(() => reports.GeneratePdfAsync(Run("probe")));
        _ = await Assert.ThrowsAsync<IOException>(() => suites.SaveAsync(Batch("new", Run("probe"))));
        Assert.Null(await runs.LoadAsync("probe"));
        Assert.Equal(document, Assert.Single(Directory.EnumerateFiles(temp.RunsDirectory, "*", SearchOption.AllDirectories)));
        Assert.Equal(before, await File.ReadAllBytesAsync(document));

        runs.Memberships.BeforeReadForTesting = null;
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => runs.SaveAsync(Run("probe")));
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => reports.GeneratePdfAsync(Run("probe")));
        await runs.SaveAsync(Run("probe", diagnostic: true));
        Assert.True((await runs.LoadAsync("probe"))!.IsDiagnosticSelection);
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => runs.SaveAsync(Run("probe")));
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => reports.GeneratePdfAsync(Run("probe")));
        Assert.Equal(before, await File.ReadAllBytesAsync(document));
    }
}
