using HardwareTest.Core.Credentials;
using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.Tests.Fixtures;
using Xunit;

namespace HardwareTest.Tests.Reporting;

public sealed class DiagnosticSuitePublicationTests
{
    private static TestRunRecord Diagnostic() => new()
    {
        RunId = "diagnostic",
        PlanName = "Diagnostic",
        Result = RunResult.Passed,
        ExecutionScope = RunExecutionScopes.DiagnosticSelection,
    };

    private static SuiteRunRecord Suite() => new()
    {
        SuiteRunId = "inspection",
        SuiteName = "Inspection",
        Result = RunResult.Passed,
        PlanRuns = [new TestRunRecord { RunId = "ordinary?", PlanName = "Ordinary", Result = RunResult.Passed }],
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Omitted_diagnostic_cannot_publish_an_ordinary_aggregate(bool suppliedStore)
    {
        using var temp = new TempDataDirectory();
        var runs = new FileRunStore(temp.RunsDirectory);
        var suites = new FileSuiteRunStore(runs, temp.RunsDirectory);
        var original = Suite();
        original.PlanRuns.Add(Diagnostic());
        await suites.SaveAsync(original);
        var settings = new AppSettings { DataDirectory = temp.Path, AllowPresenceInLieuOfSigning = true };
        using var reports = new TypstReportService(runs, settings, suppliedStore ? suites : null);
        var stale = Suite();
        var error = await Record.ExceptionAsync(() => reports.GenerateSuitePdfAsync(stale));
        var aggregate = await runs.LoadAsync(stale.SuiteRunId);
        if (aggregate is not null)
        {
            var issuer = new FixtureReportAttestationService(new MockOperatorCredentialBroker(), runs, settings, reports: new(() => reports));
            var outcome = await issuer.AttestAsync(aggregate, ReportKinds.Certification, skipSigning: true);
            Assert.Fail($"Unexpected aggregate published. Presence approved: {outcome.Succeeded}.");
        }
        _ = Assert.IsType<InvalidOperationException>(error);
        Assert.Null(stale.ReportPdfPath);
        Assert.Empty(Directory.GetFiles(runs.GetRunDirectory(stale.SuiteRunId), "*.pdf"));
        Assert.Null((await suites.LoadAsync(stale.SuiteRunId))!.ReportPdfPath);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_published_ordinary_suite_cannot_acquire_a_diagnostic_member(bool keepPath)
    {
        using var temp = new TempDataDirectory();
        var runs = new FileRunStore(temp.RunsDirectory);
        var suites = new FileSuiteRunStore(runs, temp.RunsDirectory);
        using var reports = new TypstReportService(runs, new AppSettings { DataDirectory = temp.Path }, suites);
        var suite = Suite();
        var path = await reports.GenerateSuitePdfAsync(suite);
        var saved = await runs.LoadEvidenceSnapshotAsync(suite.SuiteRunId);
        var pdf = await File.ReadAllBytesAsync(path);
        suite.PlanRuns.Add(Diagnostic());
        if (!keepPath) suite.ReportPdfPath = null;
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => suites.SaveAsync(suite));
        Assert.Equal(pdf, await File.ReadAllBytesAsync(path));
        Assert.Equal(saved!.Json, (await runs.LoadEvidenceSnapshotAsync(suite.SuiteRunId))!.Json);
        Assert.Null(await runs.LoadAsync("diagnostic"));
        var previous = (await suites.LoadAsync(suite.SuiteRunId))!;
        _ = Assert.Single(previous.PlanRuns);
        Assert.Equal(path, previous.ReportPdfPath);
    }

    [Theory]
    [InlineData("save")]
    [InlineData("compile")]
    [InlineData("generate")]
    [InlineData("attest")]
    [InlineData("revision")]
    public async Task First_aggregate_cannot_bypass_diagnostic_membership_through_single_run_APIs(string operation)
    {
        using var temp = new TempDataDirectory();
        var runs = new FileRunStore(temp.RunsDirectory);
        var suites = new FileSuiteRunStore(runs, temp.RunsDirectory);
        var suite = Suite();
        suite.PlanRuns.Add(Diagnostic());
        await suites.SaveAsync(suite);
        var settings = new AppSettings { DataDirectory = temp.Path, AllowPresenceInLieuOfSigning = true };
        using var reports = new TypstReportService(runs, settings);
        var issuer = new FixtureReportAttestationService(new MockOperatorCredentialBroker(), runs, settings, reports: new(() => reports));
        var ordinary = new TestRunRecord { RunId = suite.SuiteRunId, Result = RunResult.Passed };
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => operation switch
        {
            "save" => runs.SaveAsync(ordinary),
            "compile" => reports.CompileReportAsync(ordinary, ReportKinds.Certification),
            "generate" => reports.GeneratePdfAsync(ordinary),
            "attest" => issuer.AttestAsync(ordinary, ReportKinds.Certification, skipSigning: true),
            "revision" => new FileReportRevisionStore(runs).CommitAsync(ordinary, ReportKinds.Certification, [1], new()),
            _ => throw new ArgumentException(nameof(operation)),
        });
        Assert.Null(await runs.LoadAsync(suite.SuiteRunId));
        Assert.False(Directory.Exists(Path.Combine(runs.GetRunDirectory(suite.SuiteRunId), "issued")));
        Assert.Empty(Directory.GetFiles(runs.GetRunDirectory(suite.SuiteRunId), "*.pdf"));
        Assert.Null((await suites.LoadAsync(suite.SuiteRunId))!.ReportPdfPath);
    }

    [Fact]
    public async Task Suite_and_single_run_writes_use_the_identity_and_scope_that_entered_the_queue()
    {
        using var temp = new TempDataDirectory();
        var runs = new FileRunStore(temp.RunsDirectory);
        var suites = new FileSuiteRunStore(runs, temp.RunsDirectory);
        var suite = Suite();
        suite.PlanRuns.Add(Diagnostic());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task save;
        using (await ReportRevisions.LockWriteAsync(suites.GetSuiteRunDirectory("inspection"), timeout.Token))
        {
            save = suites.SaveAsync(suite, timeout.Token);
            Assert.False(save.IsCompleted);
            suite.SuiteRunId = "changed";
            suite.PlanRuns.RemoveAt(1);
        }
        await save;
        var persisted = (await suites.LoadAsync("inspection"))!;
        Assert.Equal("inspection", persisted.SuiteRunId);
        Assert.True(persisted.PlanRuns[1].IsDiagnosticSelection);
        Assert.Null(await suites.LoadAsync("changed"));

        var run = Diagnostic();
        run.RunId = "another";
        using (await ReportRevisions.LockWriteAsync(runs.GetRunDirectory("another"), timeout.Token))
        {
            save = runs.SaveAsync(run, timeout.Token);
            Assert.False(save.IsCompleted);
            run.RunId = "different";
            run.ExecutionScope = RunExecutionScopes.FullSuite;
        }
        await save;
        var saved = (await runs.LoadAsync("another"))!;
        Assert.Equal("another", saved.RunId);
        Assert.True(saved.IsDiagnosticSelection);
        Assert.Null(await runs.LoadAsync("different"));
    }

    [Fact]
    public async Task A_different_suite_or_report_root_cannot_overwrite_a_saved_suite()
    {
        using var temp = new TempDataDirectory();
        var runs = new FileRunStore(temp.RunsDirectory);
        var suites = new FileSuiteRunStore(runs, temp.RunsDirectory);
        var original = Suite();
        original.SuiteRunId = "alias?";
        original.PlanRuns.Add(Diagnostic());
        await suites.SaveAsync(original);
        var alias = Suite();
        alias.SuiteRunId = "alias*";
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => suites.SaveAsync(alias));
        var other = new FileRunStore(Path.Combine(temp.Path, "second-root"));
        using var reports = new TypstReportService(other, new AppSettings { DataDirectory = temp.Path }, suites);
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => reports.GenerateSuitePdfAsync(original));
        Assert.Null(await other.LoadAsync(original.SuiteRunId));
        Assert.Null((await suites.LoadAsync(original.SuiteRunId))!.ReportPdfPath);
        Assert.Null(original.ReportPdfPath);
    }

    [Fact]
    public async Task An_implicit_store_cannot_change_saved_membership_to_publish_a_different_scope()
    {
        using var temp = new TempDataDirectory();
        var runs = new FileRunStore(temp.RunsDirectory);
        var suites = new FileSuiteRunStore(runs, temp.RunsDirectory);
        var suite = Suite();
        await suites.SaveAsync(suite);
        suite.PlanRuns.Add(Diagnostic());
        using var implicitStore = new TypstReportService(runs, new AppSettings { DataDirectory = temp.Path });
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => implicitStore.GenerateSuitePdfAsync(suite));
        Assert.Null(await runs.LoadAsync(suite.SuiteRunId));
        _ = Assert.Single((await suites.LoadAsync(suite.SuiteRunId))!.PlanRuns);
        using var explicitStore = new TypstReportService(runs, new AppSettings { DataDirectory = temp.Path }, suites);
        var path = await explicitStore.GenerateSuitePdfAsync(suite);
        var stored = (await suites.LoadAsync(suite.SuiteRunId))!;
        Assert.Equal(path, stored.ReportPdfPath);
        Assert.True(stored.PlanRuns[1].IsDiagnosticSelection);
        Assert.True((await runs.LoadAsync(suite.SuiteRunId))!.IsDiagnosticSelection);
    }

    [Fact]
    public async Task Validate_merged_destinations_before_publishing_or_mutating_the_caller()
    {
        using var temp = new TempDataDirectory();
        var runs = new FileRunStore(temp.RunsDirectory);
        var suites = new FileSuiteRunStore(runs, temp.RunsDirectory);
        using var reports = new TypstReportService(runs, new AppSettings { DataDirectory = temp.Path }, suites);
        var suite = Suite();
        suite.PlanRuns.Add(Diagnostic());
        var path = await reports.GenerateSuitePdfAsync(suite);
        var before = (await runs.LoadEvidenceSnapshotAsync(suite.SuiteRunId))!.Json;
        var original = await File.ReadAllBytesAsync(path);
        var child = (await runs.LoadEvidenceSnapshotAsync("ordinary?"))!.Json;
        suite.PlanRuns[0].RunId = "ordinary*";
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => reports.GenerateSuitePdfAsync(suite));
        Assert.Equal(path, suite.ReportPdfPath);
        Assert.Equal(before, (await runs.LoadEvidenceSnapshotAsync(suite.SuiteRunId))!.Json);
        Assert.Equal(child, (await runs.LoadEvidenceSnapshotAsync("ordinary?"))!.Json);
        Assert.Equal(original, await File.ReadAllBytesAsync(path));
        _ = Assert.Single(Directory.GetFiles(runs.GetRunDirectory(suite.SuiteRunId), "*.pdf"));
    }

    [Fact]
    public async Task Racing_suite_save_and_first_pdf_cannot_leave_a_mixed_suite_with_an_ordinary_report()
    {
        using var temp = new TempDataDirectory();
        var runs = new FileRunStore(temp.RunsDirectory);
        var suites = new FileSuiteRunStore(runs, temp.RunsDirectory);
        using var reports = new TypstReportService(runs, new AppSettings { DataDirectory = temp.Path }, suites);
        var original = Suite();
        var mixed = Suite();
        mixed.PlanRuns.Add(Diagnostic());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ValueTask<Exception?> render, save;
        using (await ReportRevisions.LockAsync(runs.GetRunDirectory(original.SuiteRunId), timeout.Token))
        {
            render = Record.ExceptionAsync(() => reports.GenerateSuitePdfAsync(original, timeout.Token));
            Assert.False(render.IsCompleted);
            save = Record.ExceptionAsync(() => suites.SaveAsync(mixed, timeout.Token));
        }
        var results = await Task.WhenAll(render.AsTask(), save.AsTask()).WaitAsync(timeout.Token);
        var persisted = (await suites.LoadAsync(original.SuiteRunId))!;
        var aggregate = await runs.LoadAsync(original.SuiteRunId);
        if (persisted.PlanRuns.Any(child => child.IsDiagnosticSelection))
        {
            Assert.Null(aggregate);
            Assert.Null(original.ReportPdfPath);
            Assert.Empty(Directory.GetFiles(runs.GetRunDirectory(original.SuiteRunId), "*.pdf"));
        }
        else
        {
            Assert.NotNull(aggregate);
            Assert.False(aggregate.IsDiagnosticSelection);
            Assert.True(File.Exists(persisted.ReportPdfPath));
        }
        _ = Assert.Single(results, error => error is null);
        _ = Assert.IsType<InvalidOperationException>(Assert.Single(results, error => error is not null));
    }
}
