using HardwareTest.Core.Credentials;
using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.Tests.Fixtures;
using Xunit;

namespace HardwareTest.Tests.Reporting;

public sealed class ReportPublicationContinuityTests
{
    private static TestRunRecord Attempt(string id, bool diagnostic = false) => new()
    {
        RunId = id,
        PlanName = "Alignment",
        Result = RunResult.Passed,
        ExecutionScope = diagnostic ? RunExecutionScopes.DiagnosticSelection : RunExecutionScopes.FullSuite,
    };

    private static SuiteRunRecord Batch(string id, params TestRunRecord[] children) => new()
    {
        SuiteRunId = id,
        SuiteName = "Inspection",
        Result = RunResult.Passed,
        PlanRuns = [.. children],
    };

    [Fact]
    public async Task A_failed_render_leaves_the_previous_verdict_intact_until_the_revision_is_retried()
    {
        using var temp = new TempDataDirectory();
        var runs = new FileRunStore(temp.RunsDirectory);
        var suites = new FileSuiteRunStore(runs, temp.RunsDirectory);
        var suite = Batch("batch", Attempt("member"));
        using var reports = new TypstReportService(runs, new AppSettings { DataDirectory = temp.Path }, suites);
        _ = await reports.GenerateSuitePdfAsync(suite);
        suite.Result = suite.PlanRuns[0].Result = RunResult.Failed;
        _ = await Assert.ThrowsAsync<IOException>(() => suites.PublishReportAsync(suite, runs,
            _ => throw new IOException("Renderer failed"), persistSuite: true, CancellationToken.None));

        Assert.Equal(RunResult.Passed, (await runs.LoadAsync("member"))!.Result);
        Assert.Equal(RunResult.Passed, (await runs.LoadAsync("batch"))!.Result);
        Assert.Equal(RunResult.Passed, Assert.Single((await suites.LoadAsync("batch"))!.PlanRuns).Result);
        _ = await reports.GenerateSuitePdfAsync(suite);
        var reopened = (await suites.LoadAsync("batch"))!;
        _ = await reports.GenerateSuitePdfAsync(reopened);
        Assert.Equal(RunResult.Failed, (await runs.LoadAsync("member"))!.Result);
        Assert.Equal(RunResult.Failed, (await runs.LoadAsync("batch"))!.Result);
        Assert.Equal(RunResult.Failed, Assert.Single((await suites.LoadAsync("batch"))!.PlanRuns).Result);
    }

    [Theory]
    [InlineData("BATCH", false)]
    [InlineData("BATCH", true)]
    [InlineData("batch.", false)]
    [InlineData("batch .", true)]
    public async Task Existing_suite_ids_reserve_portable_spellings_before_any_member_save(string alias, bool backup)
    {
        using var temp = new TempDataDirectory();
        var runs = new FileRunStore(temp.RunsDirectory);
        var suites = new FileSuiteRunStore(runs, temp.RunsDirectory);
        await suites.SaveAsync(Batch("batch", Attempt("original")));
        var path = Path.Combine(suites.GetSuiteRunDirectory("batch"), "suite-run.json");
        if (backup) File.Move(path, path + ".bak");
        _ = await Assert.ThrowsAsync<InvalidDataException>(() =>
            suites.SaveAsync(Batch("another", Attempt("first"), Attempt(alias, true))));
        Assert.Null(await runs.LoadAsync("first"));
        Assert.Null(await suites.LoadAsync("another"));
        Assert.Equal("original", Assert.Single((await suites.LoadAsync("batch"))!.PlanRuns).RunId);
    }

    [Theory]
    [InlineData("commit")]
    [InlineData("commit-from-evidence")]
    [InlineData("presence")]
    public async Task A_queued_diagnostic_request_cannot_change_scope_while_waiting_for_the_report_writer(string operation)
    {
        using var temp = new TempDataDirectory();
        var runs = new FileRunStore(temp.RunsDirectory);
        var run = Attempt("inspection", true);
        var revisions = new FileReportRevisionStore(runs);
        var settings = new AppSettings { DataDirectory = temp.Path, AllowPresenceInLieuOfSigning = true };
        using var reports = new TypstReportService(runs, settings);
        var issuer = new FixtureReportAttestationService(new MockOperatorCredentialBroker(), runs, settings, reports: new(() => reports));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var stamp = new ReportAttestationSidecar
        {
            Attestation = new ReportAttestation { ReportKind = ReportKinds.Certification, DisplayName = "Fixture" },
        };
        Task pending;
        using (await ReportRevisions.LockAsync(runs.GetRunDirectory("inspection"), timeout.Token))
        {
            pending = operation switch
            {
                "commit" => revisions.CommitAsync(run, ReportKinds.Certification, "%PDF-issued"u8.ToArray(), stamp, timeout.Token),
                "commit-from-evidence" => revisions.CommitFromEvidenceAsync(run, ReportKinds.Certification, "%PDF-issued"u8.ToArray(), stamp, null, timeout.Token),
                "presence" => issuer.AttestAsync(run, ReportKinds.Certification, skipSigning: true, cancellationToken: timeout.Token),
                _ => throw new ArgumentException(nameof(operation)),
            };
            run.ExecutionScope = RunExecutionScopes.FullSuite;
        }
        if (pending is Task<ReportAttestationResult> outcome)
        {
            var refusal = await outcome;
            Assert.False(refusal.Succeeded);
            Assert.Contains("diagnostic", refusal.Message, StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => pending);
            Assert.Contains("diagnostic", failure.Message, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Null(await runs.LoadAsync("inspection"));
        Assert.Empty(run.Attestations);
        Assert.Empty(run.Reports);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Queued_working_reports_use_the_requested_identity_without_updating_a_repurposed_record(bool newIdentity)
    {
        using var temp = new TempDataDirectory();
        var runs = new FileRunStore(temp.RunsDirectory);
        using var reports = new TypstReportService(runs, new AppSettings { DataDirectory = temp.Path });
        var run = Attempt("requested", true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task<string> pending;
        using (await ReportRevisions.LockAsync(runs.GetRunDirectory(run.RunId), timeout.Token))
        {
            pending = reports.GeneratePdfAsync(run, timeout.Token);
            Assert.False(pending.IsCompleted);
            if (newIdentity) run.RunId = "next";
            else run.ExecutionScope = RunExecutionScopes.FullSuite;
        }
        var path = await pending;
        var stored = (await runs.LoadAsync("requested"))!;
        Assert.NotNull(stored);
        Assert.True(stored.IsDiagnosticSelection);
        Assert.Equal(path, Assert.Single(stored.Reports).PdfPath);
        Assert.Empty(run.Reports);
        Assert.Null(await runs.LoadAsync("next"));
    }
}
