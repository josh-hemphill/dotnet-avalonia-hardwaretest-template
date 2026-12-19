using System.Text.Json.Nodes;
using HardwareTest.Core.BenchReferences;
using HardwareTest.Core.Credentials;
using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.Core.StationHealth;
using HardwareTest.Tests.Fixtures;
using Xunit;

namespace HardwareTest.Tests.StationHealth;

public sealed class HealthEvidenceIntegrityTests
{
    private static readonly DateTimeOffset Start = new(2026, 7, 4, 12, 30, 0, TimeSpan.Zero);

    private static TestRunRecord Approved() => new()
    {
        RunId = "fixture",
        PlanName = "Sample",
        Result = RunResult.Passed,
        ExecutionScope = RunExecutionScopes.FullSuite,
        StartedAt = Start,
        CompletedAt = Start.AddHours(1),
        StationHealth = new("rack", "check", "source", StationHealthSources.Recalled, Start.AddDays(-1),
            Start.AddMinutes(-10), false, "Technician", Start.AddSeconds(-5), "QA 123"),
    };

    [Theory]
    [InlineData("approvedAt")]
    [InlineData("approvedBy")]
    [InlineData("reason")]
    [InlineData("runId")]
    [InlineData("expiresAt")]
    [InlineData("allApproval")]
    [InlineData("stationHealth")]
    public async Task Missing_approval_cannot_become_a_certified_pass(string field)
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = Approved();
        await store.SaveAsync(run);
        var path = Path.Combine(store.GetRunDirectory(run.RunId), "run.json");
        var json = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        var health = json["stationHealth"]!.AsObject();
        if (field == "stationHealth")
        {
            Assert.True(json.Remove(field));
        }
        else if (field == "allApproval")
        {
            foreach (var key in new[] { "approvedBy", "approvedAt", "reason" }) Assert.True(health.Remove(key));
        }
        else
        {
            Assert.True(health.Remove(field));
        }

        await File.WriteAllTextAsync(path, json.ToJsonString());
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadAsync(run.RunId));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Package_matches_before_and_after_reload(bool saved, bool variance)
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = Approved();
        if (!variance)
        {
            run.StationHealth = run.StationHealth! with
            {
                ExpiresAt = Start.AddMinutes(5),
                ApprovedAt = null,
                ApprovedBy = null,
                Reason = null,
            };
        }
        if (saved) await store.SaveAsync(run);
        var settings = new AppSettings();
        using var reports = new TypstReportService(store, settings);
        var service = new FixtureReportAttestationService(new MockOperatorCredentialBroker(), store, settings,
            reports: new Lazy<IReportService>(() => reports));
        var issued = await service.AttestAsync(run, ReportKinds.Certification);
        Assert.True(issued.Succeeded, issued.Message);
        Assert.True(service.HasValidAttestation(run, ReportAttestationService.PackageKind));
        var reloaded = (await store.LoadAsync(run.RunId))!;
        Assert.True(service.HasValidAttestation(reloaded, ReportAttestationService.PackageKind));
        Assert.NotNull(run.StationHealthSha256);
        Assert.Equal(run.StationHealthSha256, reloaded.StationHealthSha256);
        run.StationHealth = null;
        Assert.False(service.HasValidAttestation(run, ReportAttestationService.PackageKind));
    }

    [Fact]
    public async Task Invalid_approvals_are_rejected_before_direct_or_suite_render_signing_and_promotion()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        using var reports = new TypstReportService(store, new AppSettings());
        var run = Approved();
        var good = run.StationHealth!;
        var suite = new SuiteRunRecord { SuiteRunId = "suite", StartedAt = Start, PlanRuns = [run] };
        foreach (var invalid in new[] { good with { ApprovedAt = null }, good with { ApprovedBy = " " },
            good with { Reason = null }, good with { ApprovedAt = Start.AddMinutes(1) },
            good with { ApprovedAt = good.ExpiresAt.AddTicks(-1) }, good with { ApprovedAt = null, ApprovedBy = null, Reason = null } })
        {
            run.StationHealth = invalid;
            _ = await Assert.ThrowsAsync<InvalidDataException>(() => reports.CompileReportAsync(run, ReportKinds.Certification));
            _ = await Assert.ThrowsAsync<InvalidDataException>(() => reports.GenerateSuitePdfAsync(suite));
            _ = await Assert.ThrowsAsync<InvalidDataException>(() => new FixtureReportAttestationService(
                new MockOperatorCredentialBroker(), store, new AppSettings()).AttestAsync(run, ReportKinds.Certification));
            _ = Assert.Throws<InvalidDataException>(() => BenchReferenceEvaluator.Capture("gold", run, [], Start));
        }
    }

    [Fact]
    public async Task Saved_suite_and_its_flattened_report_reject_lost_variance_evidence()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var suites = new FileSuiteRunStore(store, Path.Combine(temp.Path, "suites"));
        using var reports = new TypstReportService(store, new AppSettings(), suites);
        var suite = new SuiteRunRecord { SuiteRunId = "suite", StartedAt = Start, PlanRuns = [Approved()] };
        _ = await reports.GenerateSuitePdfAsync(suite);
        var flat = (await store.LoadAsync(suite.SuiteRunId))!;
        _ = Assert.Single(flat.SuiteHealthVariances!);
        flat.SuiteHealthVariances!.Clear();
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => reports.CompileReportAsync(flat, ReportKinds.Certification));
        var path = Path.Combine(suites.GetSuiteRunDirectory(suite.SuiteRunId), "suite-run.json");
        var saved = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        Assert.True(saved["planRuns"]![0]!["stationHealth"]!.AsObject().Remove("approvedAt"));
        await File.WriteAllTextAsync(path, saved.ToJsonString());
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => suites.LoadAsync(suite.SuiteRunId));
    }

    [Fact]
    public async Task Historical_report_checks_the_original_admission_even_after_expiry()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        using var reports = new TypstReportService(store, new AppSettings());
        var run = Approved();
        run.StationHealth = run.StationHealth! with { ExpiresAt = Start.AddMinutes(1), ApprovedAt = null, ApprovedBy = null, Reason = null };
        await store.SaveAsync(run);
        Assert.NotEmpty(await reports.CompileReportAsync((await store.LoadAsync(run.RunId))!, ReportKinds.Certification));
    }
}
