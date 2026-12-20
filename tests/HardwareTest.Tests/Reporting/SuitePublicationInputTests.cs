using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.Tests.Fixtures;
using Xunit;

namespace HardwareTest.Tests.Reporting;

public sealed class SuitePublicationInputTests
{
    private static TestRunRecord Member(string id, bool scripted = false) => new()
    {
        RunId = id,
        PlanName = "Probe " + id,
        Simulation = scripted ? new("native-gpib", "digest", "test scenario") : null,
        Result = RunResult.Passed,
    };

    private static SuiteRunRecord Batch(params TestRunRecord[] children) => new()
    {
        SuiteRunId = "batch",
        SuiteName = "Batch",
        PlanRuns = [.. children],
        Result = RunResult.Passed,
    };

    [Theory]
    [InlineData("batch")]
    [InlineData("BATCH.")]
    [InlineData("batch .")]
    public async Task Cancelled_waiter_does_not_touch_a_reserved_directory(string id)
    {
        using var temp = new TempDataDirectory();
        var runs = new FileRunStore(temp.RunsDirectory);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var reservation = await ReportRevisions.LockWriteAsync(Path.Combine(temp.RunsDirectory, "batch"), timeout.Token);
        var waiting = runs.SaveAsync(Member(id), timeout.Token);
        Assert.False(waiting.IsCompleted);
        await timeout.CancelAsync();
        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Empty(Directory.EnumerateFileSystemEntries(temp.RunsDirectory));
    }

    [Theory]
    [InlineData(false, "save")]
    [InlineData(true, "save")]
    [InlineData(false, "render")]
    [InlineData(true, "render")]
    [InlineData(false, "implicit")]
    [InlineData(true, "implicit")]
    [InlineData(false, "destination")]
    [InlineData(true, "destination")]
    public async Task Store_partition_is_checked_for_every_member_before_saving_any(bool scripted, string operation)
    {
        using var temp = new TempDataDirectory();
        var runs = new FileRunStore(temp.RunsDirectory, scriptedRuns: scripted);
        var suites = new FileSuiteRunStore(operation == "destination" ? new FileRunStore(temp.RunsDirectory) : runs, temp.RunsDirectory);
        using var reports = new TypstReportService(runs, new AppSettings { DataDirectory = temp.Path }, operation == "implicit" ? null : suites);
        var request = Batch(Member("first", scripted), Member("second", !scripted));

        var prior = Member("prior", scripted);
        await runs.SaveAsync(prior);
        var original = Path.Combine(runs.GetRunDirectory(prior.RunId), "run.json");
        var bytes = await File.ReadAllBytesAsync(original);
        _ = await Assert.ThrowsAsync<InvalidDataException>(() =>
            operation == "save" ? suites.SaveAsync(request) : reports.GenerateSuitePdfAsync(request));
        Assert.Equal(original, Assert.Single(Directory.EnumerateFiles(temp.RunsDirectory, "*", SearchOption.AllDirectories)));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(original));
        Assert.Null(request.ReportPdfPath);
        Assert.All(request.PlanRuns, child => Assert.Null(child.EvidenceDirectory));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Matched_partition_can_publish_a_suite_and_its_members(bool scripted)
    {
        using var temp = new TempDataDirectory();
        var runs = new FileRunStore(temp.RunsDirectory, scriptedRuns: scripted);
        var suites = new FileSuiteRunStore(runs, temp.RunsDirectory);
        using var reports = new TypstReportService(runs, new AppSettings { DataDirectory = temp.Path }, suites);
        var request = Batch(Member("first", scripted), Member("second", scripted));

        Assert.True(File.Exists(await reports.GenerateSuitePdfAsync(request)));
        Assert.NotNull(await suites.LoadAsync("batch"));
        foreach (var id in new[] { "first", "second", "batch" })
            Assert.Equal(scripted, Assert.IsType<TestRunRecord>(await runs.LoadAsync(id)).Simulation is not null);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Retained_member_keeps_its_partition_after_the_run_file_is_removed(bool scripted)
    {
        using var temp = new TempDataDirectory();
        var source = new FileRunStore(temp.RunsDirectory, scriptedRuns: scripted);
        var suites = new FileSuiteRunStore(source, temp.RunsDirectory);
        await suites.SaveAsync(Batch(Member("member", scripted)));
        Directory.Delete(source.GetRunDirectory("member"), recursive: true);
        var path = Path.Combine(suites.GetSuiteRunDirectory("batch"), "suite-run.json");
        var before = await File.ReadAllBytesAsync(path);

        var other = new FileRunStore(temp.RunsDirectory, scriptedRuns: !scripted);
        var mismatched = new FileSuiteRunStore(other, temp.RunsDirectory);
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => mismatched.LoadAsync("batch"));
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => mismatched.SaveAsync(Batch(Member("next", !scripted))));
        Assert.Equal(path, Assert.Single(Directory.EnumerateFiles(temp.RunsDirectory, "*", SearchOption.AllDirectories)));
        Assert.Equal(before, await File.ReadAllBytesAsync(path));
        Assert.NotNull(await suites.LoadAsync("batch"));
    }

    public static TheoryData<string, bool, bool> InvalidArtifacts
    {
        get
        {
            var data = new TheoryData<string, bool, bool>();
            foreach (var operation in new[] { "save", "generate", "preview", "suite", "suite-report" })
            {
                data.Add(operation, false, false);
                data.Add(operation, true, false);
                data.Add(operation, true, true);
            }
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(InvalidArtifacts))]
    public async Task Missing_artifact_identity_cannot_be_completed_by_serialization(string operation, bool diagnostic, bool missingRole)
    {
        using var temp = new TempDataDirectory();
        var runs = new FileRunStore(temp.RunsDirectory);
        var suites = new FileSuiteRunStore(runs, temp.RunsDirectory);
        using var reports = new TypstReportService(runs, new AppSettings { DataDirectory = temp.Path }, suites);
        var invalid = Member("second");
        if (diagnostic) invalid.ExecutionScope = RunExecutionScopes.DiagnosticSelection;
        var artifact = new RunReportArtifact { PdfPath = "status.pdf" };
        if (missingRole) artifact.Role = null!;
        else artifact.Kind = null!;
        invalid.Reports.Add(artifact);
        var request = Batch(Member("first"), invalid);

        _ = await Assert.ThrowsAsync<InvalidDataException>(() => operation switch
        {
            "save" => runs.SaveAsync(invalid),
            "generate" => reports.GeneratePdfAsync(invalid),
            "preview" => reports.CompileReportAsync(invalid, ReportKinds.Status),
            "suite" => suites.SaveAsync(request),
            "suite-report" => reports.GenerateSuitePdfAsync(request),
            _ => throw new ArgumentOutOfRangeException(nameof(operation)),
        });
        Assert.Empty(Directory.EnumerateFiles(temp.RunsDirectory, "*", SearchOption.AllDirectories));
        Assert.Null(invalid.EvidenceDirectory);
        Assert.Same(artifact, Assert.Single(invalid.Reports));
        Assert.Null(missingRole ? artifact.Role : artifact.Kind);
    }
}
