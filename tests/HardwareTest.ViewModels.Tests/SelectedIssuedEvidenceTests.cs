using System.Text.Json;
using HardwareTest.Core.Credentials;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Serialization;
using HardwareTest.Core.Settings;
using HardwareTest.Core.Storage;
using HardwareTest.Features.ReportPreview;
using HardwareTest.Features.Results;
using HardwareTest.Reporting;
using HardwareTest.ViewModels.Tests.Fakes;
using Xunit;

namespace HardwareTest.ViewModels.Tests;

public sealed class SelectedIssuedEvidenceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "selected-issued-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Results_print_validates_the_selected_issue_independently_of_latest(bool unrevisioned, bool tamperOld)
    {
        var (store, run, service, old, latest) = await CreateIssuesAsync(unrevisioned);
        await File.AppendAllTextAsync(tamperOld ? old.PdfPath : latest.PdfPath, "tampered");
        Assert.Equal(tamperOld, service.HasValidAttestation(run, ReportKinds.Certification));
        Assert.Equal(!tamperOld, service.HasValidAttestationForPdf(run, ReportKinds.Certification, old.PdfPath));
        var vm = new ResultsViewModel(store, new FakeReportService(), attestation: service);
        string? printed = null;
        vm.CertifiedPrintReady += (_, authorization) =>
        {
            printed = authorization.PdfPath;
            authorization.Dispose();
        };

        await vm.RequestCertifiedPrintAsync(old.PdfPath);
        await vm.WaitForReportVerificationAsync();

        Assert.Equal(tamperOld || unrevisioned ? null : old.PdfPath, printed);
        Assert.False(vm.ShowAttestationPrompt);
        if (tamperOld || unrevisioned)
        {
            Assert.Contains("Verification failed", vm.Status, StringComparison.Ordinal);
        }
        else
        {
            // Historical print authorization does not authorize packaging the invalid latest issue.
            await vm.ExportPackageCommand.ExecuteAsync();
            Assert.False(vm.ShowAttestationPrompt);
            Assert.Contains("failed verification", vm.Status, StringComparison.Ordinal);
        }
        Assert.Equal(2, (await store.LoadAsync(run.RunId))!.Reports.Count(r => ReportArtifactRoles.IsIssued(r.Role)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Package_rejects_altered_legacy_historical_evidence(bool alterSidecar)
    {
        var (store, run, service, older, latest) = await CreateIssuesAsync(unrevisioned: true);
        Assert.True(ReportAttestationService.HasIntactIssuedFiles(run, older));
        var path = alterSidecar ? Path.ChangeExtension(older.PdfPath, ".attestation.json") : older.PdfPath;
        await File.AppendAllTextAsync(path, "altered");
        Assert.True(service.HasValidAttestationForPdf(run, ReportKinds.Certification, latest.PdfPath));
        var vm = new ResultsViewModel(store, new FakeReportService(), attestation: service);
        await vm.OpenRunByIdAsync(run.RunId);
        await vm.WaitForReportVerificationAsync();

        await vm.ExportPackageCommand.ExecuteAsync();

        Assert.False(vm.ShowAttestationPrompt);
        Assert.Contains("failed verification", vm.Status, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Package_preserves_legacy_presence_sidecars_without_a_pdf_digest()
    {
        var (store, run, _, older, latest) = await CreateIssuesAsync(unrevisioned: true);
        foreach (var stamp in run.Attestations)
        {
            stamp.Kind = AttestationKind.Presence;
            stamp.PdfSha256 = string.Empty;
            await File.WriteAllTextAsync(stamp.SidecarPath!, JsonSerializer.Serialize(
                new ReportAttestationSidecar { Attestation = stamp }, AppJsonContext.Default.ReportAttestationSidecar));
        }
        await File.WriteAllTextAsync(Path.Combine(store.GetRunDirectory(run.RunId), "run.json"),
            JsonSerializer.Serialize(run, AppJsonContext.Default.TestRunRecord));

        var output = Path.Combine(_root, "export");
        var targets = new ExportTargetService(new AppSettings { ExportDirectory = output }, _root, removableRoots: () => []);
        var vm = new ResultsViewModel(store, new FakeReportService(), exportTargets: targets);
        await vm.OpenRunByIdAsync(run.RunId);
        await vm.WaitForReportVerificationAsync();
        await vm.ExportPackageCommand.ExecuteAsync();

        var name = "certification.attestation.json";
        var package = Path.Combine(output, "run-" + run.RunId);
        Assert.Contains("Exported package", vm.Status, StringComparison.Ordinal);
        Assert.Equal(await File.ReadAllBytesAsync(Path.ChangeExtension(latest.PdfPath, ".attestation.json")),
            await File.ReadAllBytesAsync(Path.Combine(package, name)));
        Assert.Equal(await File.ReadAllBytesAsync(Path.ChangeExtension(older.PdfPath, ".attestation.json")),
            await File.ReadAllBytesAsync(Path.Combine(package, "history", ReportKinds.Certification, Path.GetFileNameWithoutExtension(older.PdfPath), name)));
    }

    [Fact]
    public async Task Package_keeps_distinct_legacy_issues_that_share_a_pdf_filename()
    {
        var store = new FileRunStore(_root);
        var run = new TestRunRecord { RunId = "legacy-filename-collision" };
        foreach (var issue in new[] { 1, 2, 3 })
        {
            var directory = Path.Combine(store.GetRunDirectory(run.RunId), $"issue-{issue}");
            _ = Directory.CreateDirectory(directory);
            var pdf = Path.Combine(directory, "status.pdf");
            var sidecar = Path.ChangeExtension(pdf, ".attestation.json");
            await File.WriteAllTextAsync(pdf, $"%PDF-issue-{issue}");
            var stamp = new ReportAttestation
            {
                ReportKind = ReportKinds.Status,
                SidecarPath = sidecar,
                DisplayName = $"Operator {issue}",
            };
            await File.WriteAllTextAsync(sidecar, JsonSerializer.Serialize(
                new ReportAttestationSidecar { Attestation = stamp }, AppJsonContext.Default.ReportAttestationSidecar));
            run.Attestations.Add(stamp);
            run.Reports.Add(new RunReportArtifact
            {
                PdfPath = pdf,
                Kind = ReportKinds.Status,
                Role = ReportArtifactRoles.Issued,
                GeneratedAt = DateTimeOffset.UnixEpoch.AddSeconds(issue),
            });
        }
        await store.SaveAsync(run);
        var output = Path.Combine(_root, "export");
        var targets = new ExportTargetService(new AppSettings { ExportDirectory = output }, _root, removableRoots: () => []);
        var vm = new ResultsViewModel(store, new FakeReportService(), exportTargets: targets);
        await vm.OpenRunByIdAsync(run.RunId);
        await vm.WaitForReportVerificationAsync();
        await vm.ExportPackageCommand.ExecuteAsync();

        Assert.Contains("Exported package", vm.Status, StringComparison.Ordinal);
        var package = Path.Combine(output, "run-" + run.RunId);
        Assert.Equal("%PDF-issue-3", await File.ReadAllTextAsync(Path.Combine(package, "status.pdf")));
        var issued = Directory.GetFiles(Path.Combine(package, "history"), "status.pdf", SearchOption.AllDirectories);
        Assert.Equal(3, issued.Length);
        foreach (var artifact in run.Reports)
        {
            var pdfBytes = await File.ReadAllTextAsync(artifact.PdfPath);
            var exported = Assert.Single(issued, path => File.ReadAllText(path) == pdfBytes);
            Assert.Equal(await File.ReadAllTextAsync(Path.ChangeExtension(artifact.PdfPath, ".attestation.json")),
                await File.ReadAllTextAsync(Path.ChangeExtension(exported, ".attestation.json")));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Package_does_not_publish_history_changed_during_destination_refresh(bool removeSnapshot)
    {
        var (store, run, service, older, _) = await CreateIssuesAsync(unrevisioned: false);
        var output = Path.Combine(_root, "export");
        var interleave = false;
        var refreshed = false;
        var targets = new ExportTargetService(new AppSettings { ExportDirectory = output }, _root, removableRoots: () =>
        {
            if (interleave && !refreshed)
            {
                refreshed = true;
                if (removeSnapshot) File.Delete(older.RunSnapshotPath!);
                else File.AppendAllText(older.RunSnapshotPath!, "replaced");
            }
            return [];
        });
        var vm = new ResultsViewModel(store, new FakeReportService(), exportTargets: targets, attestation: service);
        await vm.OpenRunByIdAsync(run.RunId);
        await vm.WaitForReportVerificationAsync();
        Assert.True(ReportAttestationService.HasIntactIssuedFiles(run, older));

        interleave = true;
        await vm.ExportPackageCommand.ExecuteAsync();

        Assert.True(refreshed);
        Assert.False(Directory.Exists(Path.Combine(output, "run-" + run.RunId)));
        Assert.StartsWith(removeSnapshot ? "Export failed" : "Export blocked", vm.Status, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_stamp_on_a_legacy_report_does_not_apply_to_other_reports_of_that_kind()
    {
        var (_, run, _, older, latest) = await CreateIssuesAsync(unrevisioned: true);
        var olderStamp = ReportAttestationService.FindRecordedAttestation(run, older)!;
        Assert.True(run.Attestations.Remove(olderStamp));

        Assert.True(ReportAttestationService.HasIntactIssuedFiles(run, older));
        Assert.True(ReportAttestationService.HasIntactIssuedFiles(run, latest));

        await File.AppendAllTextAsync(latest.PdfPath, "altered");
        Assert.True(ReportAttestationService.HasIntactIssuedFiles(run, older));
        Assert.False(ReportAttestationService.HasIntactIssuedFiles(run, latest));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Preview_print_validates_exact_selected_issue_without_signing_or_redirecting(bool unrevisioned, bool tamperOld)
    {
        var (store, run, service, old, latest) = await CreateIssuesAsync(unrevisioned);
        await File.AppendAllTextAsync(tamperOld ? old.PdfPath : latest.PdfPath, "tampered");
        Assert.Equal(tamperOld, service.HasValidAttestation(run, ReportKinds.Certification));
        var printer = new CapturingPrinter();
        var vm = new ReportPreviewViewModel(store, new FakeReportService(), attestation: service, printer: printer)
        { UiScheduler = action => action(), PreviewRenderer = _ => [] };
        await vm.LoadFromPathAsync(old.PdfPath);

        await vm.PrintCommand.ExecuteAsync();

        Assert.Equal(tamperOld || unrevisioned ? null : old.PdfPath, printer.PrintedPath);
        Assert.False(vm.ShowSigningPrompt);
        Assert.Equal(old.PdfPath, vm.PdfPath);
        if (tamperOld || unrevisioned) Assert.Contains("issued revision remains unchanged", vm.Status, StringComparison.Ordinal);
        else Assert.Contains("Submitted", vm.Status, StringComparison.Ordinal);
    }

    private sealed class CapturingPrinter : IReportPrintService
    {
        public string? PrintedPath { get; private set; }
        public Task<string> PrintAsync(string pdfPath, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            PrintedPath = pdfPath;
            return Task.FromResult("Submitted to printer.");
        }
        public Task<string> PrintAsync(
            string pdfPath,
            ReportActionAuthorization? authorization,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            authorization?.Consume(new ReportActionSubmission(pdfPath));
            PrintedPath = pdfPath;
            return Task.FromResult("Submitted to printer.");
        }
    }

    [Fact]
    public async Task Case_distinct_unix_issue_does_not_borrow_valid_counterpart_evidence()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.True(ReportAttestationService.PathEquals("issued/report.pdf", "ISSUED/REPORT.PDF"));
            return;
        }
        if (!OperatingSystem.IsLinux()) return;
        var (store, run, service, old, _) = await CreateIssuesAsync(unrevisioned: true);
        var upper = Path.Combine(Path.GetDirectoryName(old.PdfPath)!, Path.GetFileNameWithoutExtension(old.PdfPath).ToUpperInvariant() + ".pdf");
        var upperSidecar = Path.ChangeExtension(upper, ".attestation.json");
        Assert.False(ReportAttestationService.PathEquals(old.PdfPath, upper));
        File.Copy(old.PdfPath, upper);
        var original = ReportAttestationService.FindForArtifact(run, old)!;
        var sidecar = JsonSerializer.Deserialize(await File.ReadAllBytesAsync(original.SidecarPath!), AppJsonContext.Default.ReportAttestationSidecar)!;
        sidecar.Attestation.SidecarPath = upperSidecar;
        await File.WriteAllTextAsync(upperSidecar, JsonSerializer.Serialize(sidecar, AppJsonContext.Default.ReportAttestationSidecar));
        run.Reports.Add(new() { Kind = old.Kind, Role = ReportArtifactRoles.Issued, PdfPath = upper, GeneratedAt = old.GeneratedAt });
        run.Attestations.Add(sidecar.Attestation);
        await File.WriteAllTextAsync(Path.Combine(store.GetRunDirectory(run.RunId), "run.json"), JsonSerializer.Serialize(run, AppJsonContext.Default.TestRunRecord));
        Assert.True(service.HasValidAttestationForPdf(run, ReportKinds.Certification, upper));
        await File.AppendAllTextAsync(upper, "tampered distinct file");
        Assert.True(service.HasValidAttestationForPdf(run, ReportKinds.Certification, old.PdfPath));
        Assert.False(service.HasValidAttestationForPdf(run, ReportKinds.Certification, upper));
        var exports = ResultsViewModel.CollectExportReportFiles(run).ToArray();
        Assert.Contains(exports, entry => entry.SourcePath == old.PdfPath && entry.RelativeName.StartsWith("history", StringComparison.Ordinal));
        Assert.Contains(exports, entry => entry.SourcePath == upper && entry.RelativeName.StartsWith("history", StringComparison.Ordinal));
        Assert.Equal(exports.Length, exports.Select(entry => entry.RelativeName).Distinct(StringComparer.Ordinal).Count());
        var results = new ResultsViewModel(store, new FakeReportService(), attestation: service);
        string? printed = null;
        results.CertifiedPrintReady += (_, authorization) =>
        {
            printed = authorization.PdfPath;
            authorization.Dispose();
        };
        await results.RequestCertifiedPrintAsync(upper);
        await results.WaitForReportVerificationAsync();
        Assert.Null(printed);
        Assert.Contains("Verification failed", results.Status, StringComparison.Ordinal);
        await results.RequestCertifiedPrintAsync(old.PdfPath);
        await results.WaitForReportVerificationAsync();
        // An unrevisioned legacy record is readable, but lacks a bound issuance snapshot.
        Assert.True(service.HasValidAttestationForPdf(run, ReportKinds.Certification, old.PdfPath));
        Assert.Null(printed);
        Assert.Contains("Verification failed", results.Status, StringComparison.Ordinal);
        Assert.False(results.ShowAttestationPrompt);
        var printer = new CapturingPrinter();
        var preview = new ReportPreviewViewModel(store, new FakeReportService(), attestation: service, printer: printer)
        { UiScheduler = action => action(), PreviewRenderer = _ => [] };
        await preview.LoadFromPathAsync(upper);
        await preview.PrintCommand.ExecuteAsync();
        Assert.Null(printer.PrintedPath);
        Assert.False(preview.ShowSigningPrompt);
        Assert.Equal(upper, preview.PdfPath);
        Assert.Contains("issued revision remains unchanged", preview.Status, StringComparison.Ordinal);
        await preview.LoadFromPathAsync(old.PdfPath);
        await preview.PrintCommand.ExecuteAsync();
        Assert.Null(printer.PrintedPath);
        Assert.Contains("issued revision remains unchanged", preview.Status, StringComparison.Ordinal);
        Assert.False(preview.ShowSigningPrompt);
    }

    [Theory]
    [InlineData("Open", false)]
    [InlineData("Save", false)]
    [InlineData("Print", false)]
    [InlineData("Open", true)]
    [InlineData("Save", true)]
    [InlineData("Print", true)]
    public async Task Malformed_current_sidecar_blocks_only_actions_requiring_authorization(string action, bool required)
    {
        var (store, run, _, selected, _) = await CreateIssuesAsync(unrevisioned: true);
        var sidecarPath = ReportAttestationService.FindForArtifact(run, selected)!.SidecarPath!;
        await File.WriteAllTextAsync(sidecarPath, "{ malformed evidence");
        var settings = new AppSettings { RequireAttestationBeforeExport = required };
        var service = new FixtureReportAttestationService(new MockOperatorCredentialBroker(canSign: true), store, settings);
        _ = Assert.Throws<JsonException>(() => service.HasValidAttestationForPdf(run, ReportKinds.Certification, selected.PdfPath));
        var actions = new CapturingActions();
        var preview = new ReportPreviewViewModel(store, new FakeReportService(), attestation: service,
            desktop: actions, printer: actions, settings: settings)
        { UiScheduler = callback => callback(), PreviewRenderer = _ => [] };
        await preview.LoadFromPathAsync(selected.PdfPath);
        switch (action)
        {
            case "Open": await preview.OpenInViewerCommand.ExecuteAsync(); break;
            case "Save": await preview.SaveCopyCommand.ExecuteAsync(); break;
            case "Print": await preview.PrintCommand.ExecuteAsync(); break;
        }
        var blocked = required && action != "Open";
        Assert.Equal(blocked ? null : selected.PdfPath, actions.Path);
        Assert.False(preview.ShowSigningPrompt);
        Assert.Equal(selected.PdfPath, preview.PdfPath);
        Assert.False(preview.IsBusy);
        if (blocked) Assert.Contains("Select a working copy", preview.Status, StringComparison.Ordinal);
    }

    private sealed class CapturingActions : IReportDesktopActions, IReportPrintService
    {
        public string? Path { get; private set; }
        public Task<string?> SaveCopyAsync(string path, CancellationToken cancellationToken = default)
        { cancellationToken.ThrowIfCancellationRequested(); Path = path; return Task.FromResult<string?>("saved.pdf"); }
        public Task<string> PrintAsync(string path, CancellationToken cancellationToken = default)
        { cancellationToken.ThrowIfCancellationRequested(); Path = path; return Task.FromResult("Printed."); }
        public Task<string?> SaveCopyAsync(
            string path, ReportActionAuthorization? authorization, CancellationToken cancellationToken = default)
        { cancellationToken.ThrowIfCancellationRequested(); authorization?.Consume(new ReportActionSubmission(path)); Path = path; return Task.FromResult<string?>("saved.pdf"); }
        public Task<string> PrintAsync(
            string path, ReportActionAuthorization? authorization, CancellationToken cancellationToken = default)
        { cancellationToken.ThrowIfCancellationRequested(); authorization?.Consume(new ReportActionSubmission(path)); Path = path; return Task.FromResult("Printed."); }
        public Task OpenInViewerAsync(string path, CancellationToken cancellationToken = default)
        { cancellationToken.ThrowIfCancellationRequested(); Path = path; return Task.CompletedTask; }
    }

    private async Task<(FileRunStore, TestRunRecord, ReportAttestationService, RunReportArtifact, RunReportArtifact)> CreateIssuesAsync(bool unrevisioned)
    {
        var store = new FileRunStore(_root);
        var run = new TestRunRecord { RunId = "selected-evidence" };
        var working = Path.Combine(store.GetRunDirectory(run.RunId), "certification.pdf");
        await File.WriteAllTextAsync(working, "%PDF-mock-evidence");
        run.Reports = [new() { Kind = ReportKinds.Certification, PdfPath = working }];
        await store.SaveAsync(run);
        var settings = new AppSettings { RequireAttestationBeforeExport = true };
        var service = new FixtureReportAttestationService(new MockOperatorCredentialBroker(canSign: true), store, settings);
        Assert.True((await service.AttestAsync(run, ReportKinds.Certification)).Succeeded);
        var oldRevisionId = ReportRevisions.Latest(run, ReportKinds.Certification)!.RevisionId;
        Assert.True((await service.AttestAsync(run, ReportKinds.Certification)).Succeeded);
        var old = run.Reports.Single(r => r.RevisionId == oldRevisionId);
        var latest = ReportRevisions.Latest(run, ReportKinds.Certification)!;
        if (unrevisioned)
        {
            // Current schema4 also permits artifacts predating the optional revision metadata.
            foreach (var artifact in run.Reports.Where(r => ReportArtifactRoles.IsIssued(r.Role)))
            {
                var stamp = run.Attestations.Single(a => a.RevisionId == artifact.RevisionId);
                var sidecar = JsonSerializer.Deserialize(await File.ReadAllBytesAsync(stamp.SidecarPath!),
                    AppJsonContext.Default.ReportAttestationSidecar)!;
                artifact.RevisionId = stamp.RevisionId = sidecar.Attestation.RevisionId = null;
                artifact.RevisionNumber = 0;
                artifact.RunSnapshotPath = artifact.SidecarSha256 = null;
                await File.WriteAllTextAsync(stamp.SidecarPath!, JsonSerializer.Serialize(sidecar, AppJsonContext.Default.ReportAttestationSidecar));
            }
            old.GeneratedAt = DateTimeOffset.UnixEpoch;
            latest.GeneratedAt = DateTimeOffset.UnixEpoch.AddSeconds(1);
            await File.WriteAllTextAsync(Path.Combine(store.GetRunDirectory(run.RunId), "run.json"),
                JsonSerializer.Serialize(run, AppJsonContext.Default.TestRunRecord));
        }
        Assert.True(service.HasValidAttestationForPdf(run, ReportKinds.Certification, old.PdfPath));
        Assert.True(service.HasValidAttestationForPdf(run, ReportKinds.Certification, latest.PdfPath));
        Assert.False(service.HasValidAttestationForPdf(run, ReportKinds.Status, old.PdfPath));
        Assert.False(service.HasValidAttestationForPdf(run, ReportKinds.Certification, working));
        return (store, run, service, old, latest);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
