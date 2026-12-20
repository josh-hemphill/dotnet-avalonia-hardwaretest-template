using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.Tests.Fixtures;
using Xunit;

namespace HardwareTest.Tests.Reporting;

public sealed class RunPartitionContinuityTests
{
    private static TestRunRecord Member(string id, bool scripted) => new()
    {
        RunId = id,
        PlanName = id,
        Simulation = scripted ? new("native-gpib", "digest", "test scenario") : null,
        Result = RunResult.Passed,
    };

    private static SuiteRunRecord Batch(string id, params TestRunRecord[] children) => new()
    {
        SuiteRunId = id,
        SuiteName = id,
        PlanRuns = [.. children],
        Result = RunResult.Passed,
    };

    public static TheoryData<bool, string, string> Changes
    {
        get
        {
            var cases = new TheoryData<bool, string, string>();
            foreach (var scripted in new[] { false, true })
            {
                foreach (var source in new[] { "standalone", "retained", "backup" })
                {
                    foreach (var operation in new[] { "save", "preview", "report", "suite", "publish" })
                        cases.Add(scripted, source, operation);
                }
            }

            return cases;
        }
    }

    [Theory]
    [MemberData(nameof(Changes))]
    public async Task Existing_attempt_cannot_change_mode_through_another_store(bool scripted, string source, string operation)
    {
        using var temp = new TempDataDirectory();
        var root = temp.RunsDirectory;
        var files = new FileRunStore(root);
        var suites = new FileSuiteRunStore(files, root);
        var member = Member("attempt", scripted);
        if (source == "standalone")
        {
            await files.SaveAsync(member);
        }
        else
        {
            await suites.SaveAsync(Batch("original", member));
            Directory.Delete(files.GetRunDirectory(member.RunId), recursive: true);
            if (source == "backup")
            {
                var document = Path.Combine(suites.GetSuiteRunDirectory("original"), "suite-run.json");
                File.Move(document, document + ".bak");
            }
        }

        var original = Assert.Single(Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories));
        var bytes = await File.ReadAllBytesAsync(original);
        var destination = new FileRunStore(root, scriptedRuns: !scripted);
        using var reports = new TypstReportService(destination, new AppSettings { DataDirectory = temp.Path }, suites);
        var changed = Member("attempt", !scripted);
        var batch = Batch("different", Member("first", !scripted), changed);
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => operation switch
        {
            "save" => (source == "standalone" ? files : destination).SaveAsync(changed),
            "preview" => reports.CompileTemplateAsync(changed),
            "report" => reports.GeneratePdfAsync(changed),
            "suite" => suites.SaveAsync(batch),
            "publish" => reports.GenerateSuitePdfAsync(batch),
            _ => throw new ArgumentOutOfRangeException(nameof(operation)),
        });
        Assert.Equal(original, Assert.Single(Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(original));
        Assert.Null(batch.ReportPdfPath);
        Assert.Empty(changed.Reports);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Aggregate_conflict_is_rejected_before_the_first_member_write(bool scripted)
    {
        using var temp = new TempDataDirectory();
        var files = new FileRunStore(temp.RunsDirectory);
        var suites = new FileSuiteRunStore(files, temp.RunsDirectory);
        using var implicitReports = new TypstReportService(files, new AppSettings { DataDirectory = temp.Path });
        var pdf = await implicitReports.GenerateSuitePdfAsync(Batch("batch", Member("one", scripted)));
        var before = await File.ReadAllBytesAsync(pdf);
        var next = Batch("batch", Member("two", !scripted));
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => suites.SaveAsync(next));
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => implicitReports.GenerateSuitePdfAsync(next));
        Assert.Null(await files.LoadAsync("two"));
        Assert.Equal(before, await File.ReadAllBytesAsync(pdf));
        Assert.Null(await suites.LoadAsync("batch"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_matching_retained_member_can_be_published_in_another_suite(bool scripted)
    {
        using var temp = new TempDataDirectory();
        var files = new FileRunStore(temp.RunsDirectory, scriptedRuns: scripted);
        var suites = new FileSuiteRunStore(files, temp.RunsDirectory);
        await suites.SaveAsync(Batch("original", Member("attempt", scripted)));
        Directory.Delete(files.GetRunDirectory("attempt"), recursive: true);

        await suites.SaveAsync(Batch("different", Member("attempt", scripted)));
        Assert.Equal(scripted, Assert.IsType<TestRunRecord>(await files.LoadAsync("attempt")).Simulation is not null);
    }
}
