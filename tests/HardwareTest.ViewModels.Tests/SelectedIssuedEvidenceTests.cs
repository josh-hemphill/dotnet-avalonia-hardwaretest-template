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
        var legacyStamp = run.Attestations.Single(stamp => stamp.RevisionId is null);
        legacyStamp.Kind = AttestationKind.Presence;
        legacyStamp.PdfSha256 = string.Empty;
        await File.WriteAllTextAsync(legacyStamp.SidecarPath!, JsonSerializer.Serialize(
            new ReportAttestationSidecar { Attestation = legacyStamp }, AppJsonContext.Default.ReportAttestationSidecar));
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
    public async Task Store_rejects_ambiguous_legacy_issues_before_writing_a_record()
    {
        var store = new FileRunStore(_root);
        var run = new TestRunRecord { RunId = "legacy-filename-collision" };
        var directory = Path.Combine(store.GetRunDirectory(run.RunId), ReportArtifactRoles.DirectoryName);
        _ = Directory.CreateDirectory(directory);
        var pdf = Path.Combine(directory, "status.pdf");
        var sidecar = Path.ChangeExtension(pdf, ".attestation.json");
        await File.WriteAllTextAsync(pdf, "%PDF-legacy");
        for (var issue = 1; issue <= 2; issue++)
        {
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

        await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(run));
        Assert.False(File.Exists(Path.Combine(store.GetRunDirectory(run.RunId), "run.json")));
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

        if (tamperOld || unrevisioned)
        {
            Assert.Null(printer.PrintedPath);
            Assert.Null(printer.PrintedBytes);
        }
        else
        {
            Assert.NotNull(printer.PrintedPath);
            Assert.False(ReportAttestationService.PathEquals(old.PdfPath, printer.PrintedPath));
            Assert.Equal(await File.ReadAllBytesAsync(old.PdfPath), printer.PrintedBytes);
        }
        Assert.False(vm.ShowSigningPrompt);
        Assert.Equal(old.PdfPath, vm.PdfPath);
        if (tamperOld || unrevisioned) Assert.Contains("issued revision remains unchanged", vm.Status, StringComparison.Ordinal);
        else Assert.Contains("Submitted", vm.Status, StringComparison.Ordinal);
    }

    private sealed class CapturingPrinter : IReportPrintService
    {
        public string? PrintedPath { get; private set; }
        public byte[]? PrintedBytes { get; private set; }
        public Task<string> PrintAsync(string pdfPath, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            PrintedPath = pdfPath;
            PrintedBytes = File.ReadAllBytes(pdfPath);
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
            PrintedBytes = File.ReadAllBytes(pdfPath);
            return Task.FromResult("Submitted to printer.");
        }
    }

    [Fact]
    public async Task Store_rejects_case_distinct_wrong_role_legacy_issue()
    {
        if (!OperatingSystem.IsLinux()) return;
        var (store, run, _, old, _) = await CreateIssuesAsync(unrevisioned: true);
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

        await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(run));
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
        Assert.False(service.HasValidAttestationForPdf(run, ReportKinds.Certification, selected.PdfPath));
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
        if (blocked)
        {
            Assert.Null(actions.Path);
            Assert.Null(actions.Bytes);
        }
        else
        {
            Assert.NotNull(actions.Path);
            Assert.False(ReportAttestationService.PathEquals(selected.PdfPath, actions.Path));
            Assert.Equal(await File.ReadAllBytesAsync(selected.PdfPath), actions.Bytes);
        }
        Assert.False(preview.ShowSigningPrompt);
        Assert.Equal(selected.PdfPath, preview.PdfPath);
        Assert.False(preview.IsBusy);
        if (blocked) Assert.Contains("Select a working copy", preview.Status, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Moved_legacy_and_revisioned_issues_preview_and_directory_export_exact_captured_bytes()
    {
        var originalRoot = Path.Combine(_root, "original-runs");
        var (originalStore, originalRun, _, legacy, revisioned) =
            await CreateIssuesAsync(unrevisioned: true, originalRoot);
        var legacyPdf = await File.ReadAllBytesAsync(legacy.PdfPath);
        var revisionedPdf = await File.ReadAllBytesAsync(revisioned.PdfPath);
        var legacySidecar = await File.ReadAllBytesAsync(
            ReportAttestationService.FindRecordedAttestation(originalRun, legacy)!.SidecarPath!);
        var revisionedSidecar = await File.ReadAllBytesAsync(
            ReportAttestationService.FindRecordedAttestation(originalRun, revisioned)!.SidecarPath!);
        var revisionedId = revisioned.RevisionId!;

        var migrated = Assert.IsType<TestRunRecord>(await originalStore.LoadAsync(originalRun.RunId));
        await originalStore.SaveAsync(migrated);
        var movedRoot = Path.Combine(_root, "moved-runs");
        Directory.Move(originalRoot, movedRoot);

        var movedStore = new FileRunStore(movedRoot);
        var movedRun = Assert.IsType<TestRunRecord>(await movedStore.LoadAsync(originalRun.RunId));
        var movedLegacy = movedRun.Reports.Single(report => ReportArtifactRoles.IsIssued(report.Role)
            && report.RevisionId is null);
        var movedRevisioned = movedRun.Reports.Single(report => report.RevisionId == revisionedId);
        var settings = new AppSettings { RequireAttestationBeforeExport = true };
        var attestation = new FixtureReportAttestationService(new MockOperatorCredentialBroker(canSign: true), movedStore, settings);
        Assert.True(attestation.HasValidAttestationForPdf(movedRun, ReportKinds.Certification, movedLegacy.PdfPath));
        Assert.True(attestation.HasValidAttestationForPdf(movedRun, ReportKinds.Certification, movedRevisioned.PdfPath));

        foreach (var (artifact, expected) in new[]
                 {
                     (movedLegacy, legacyPdf),
                     (movedRevisioned, revisionedPdf),
                 })
        {
            string? renderedPath = null;
            byte[]? renderedBytes = null;
            var preview = new ReportPreviewViewModel(movedStore, new FakeReportService(), attestation: attestation)
            {
                UiScheduler = callback => callback(),
                PreviewRenderer = capturedPath =>
                {
                    renderedPath = capturedPath;
                    renderedBytes = File.ReadAllBytes(capturedPath);
                    return [];
                },
            };

            await preview.LoadFromPathAsync(artifact.PdfPath);

            Assert.NotNull(renderedPath);
            Assert.False(ReportAttestationService.PathEquals(artifact.PdfPath, renderedPath));
            Assert.Equal(expected, renderedBytes);
            Assert.DoesNotContain("Verification failed", preview.Status, StringComparison.Ordinal);
        }

        var output = Path.Combine(_root, "moved-export");
        var targets = new ExportTargetService(new AppSettings { ExportDirectory = output }, _root,
            removableRoots: () => []);
        var results = new ResultsViewModel(movedStore, new FakeReportService(), exportTargets: targets,
            attestation: attestation);
        await results.OpenRunByIdAsync(movedRun.RunId);
        await results.WaitForReportVerificationAsync();
        await results.ExportPackageCommand.ExecuteAsync();

        var package = Path.Combine(output, "run-" + movedRun.RunId);
        Assert.Contains("Exported package", results.Status, StringComparison.Ordinal);
        Assert.Equal(revisionedPdf, await File.ReadAllBytesAsync(Path.Combine(package, "certification.pdf")));
        Assert.Equal(legacyPdf, await File.ReadAllBytesAsync(Path.Combine(package, "history", "certification",
            "certification", "certification.pdf")));
        Assert.Equal(revisionedPdf, await File.ReadAllBytesAsync(Path.Combine(package, "history", "certification",
            revisionedId, "certification.pdf")));
        Assert.Equal(legacySidecar, await File.ReadAllBytesAsync(Path.Combine(package, "history", "certification",
            "certification", "certification.attestation.json")));
        Assert.Equal(revisionedSidecar, await File.ReadAllBytesAsync(Path.Combine(package, "history", "certification",
            revisionedId, "certification.attestation.json")));
    }

    [Fact]
    public async Task Existing_unowned_pdf_is_refused_before_preview_decoding()
    {
        var store = new FileRunStore(Path.Combine(_root, "unowned-runs"));
        var outside = Path.Combine(_root, "unowned.pdf");
        await File.WriteAllTextAsync(outside, "%PDF-unowned");
        var decoded = false;
        var preview = new ReportPreviewViewModel(store, new FakeReportService())
        {
            UiScheduler = callback => callback(),
            PreviewRenderer = _ => { decoded = true; return []; },
        };

        await preview.LoadFromPathAsync(outside);

        Assert.False(decoded);
        Assert.Contains("Verification failed", preview.Status, StringComparison.Ordinal);
        Assert.Empty(preview.Pages);
    }

    private sealed class CapturingActions : IReportDesktopActions, IReportPrintService
    {
        public string? Path { get; private set; }
        public byte[]? Bytes { get; private set; }
        public Task<string?> SaveCopyAsync(string path, CancellationToken cancellationToken = default)
        { Capture(path, cancellationToken); return Task.FromResult<string?>("saved.pdf"); }
        public Task<string> PrintAsync(string path, CancellationToken cancellationToken = default)
        { Capture(path, cancellationToken); return Task.FromResult("Printed."); }
        public Task<string?> SaveCopyAsync(
            string path, ReportActionAuthorization? authorization, CancellationToken cancellationToken = default)
        { cancellationToken.ThrowIfCancellationRequested(); authorization?.Consume(new ReportActionSubmission(path)); Capture(path, cancellationToken); return Task.FromResult<string?>("saved.pdf"); }
        public Task<string> PrintAsync(
            string path, ReportActionAuthorization? authorization, CancellationToken cancellationToken = default)
        { cancellationToken.ThrowIfCancellationRequested(); authorization?.Consume(new ReportActionSubmission(path)); Capture(path, cancellationToken); return Task.FromResult("Printed."); }
        public Task OpenInViewerAsync(string path, CancellationToken cancellationToken = default)
        { Capture(path, cancellationToken); return Task.CompletedTask; }

        private void Capture(string path, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Path = path;
            Bytes = File.ReadAllBytes(path);
        }
    }

    private async Task<(FileRunStore, TestRunRecord, ReportAttestationService, RunReportArtifact, RunReportArtifact)> CreateIssuesAsync(
        bool unrevisioned, string? runsRoot = null)
    {
        var store = new FileRunStore(runsRoot ?? _root);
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
            // One legacy issue can be identified by its exact role suffix. Multiple null revisions are ambiguous.
            var stamp = run.Attestations.Single(a => a.RevisionId == old.RevisionId);
            var sidecar = JsonSerializer.Deserialize(await File.ReadAllBytesAsync(stamp.SidecarPath!),
                AppJsonContext.Default.ReportAttestationSidecar)!;
            var legacyPdf = Path.Combine(store.GetRunDirectory(run.RunId), ReportArtifactRoles.DirectoryName,
                ReportKinds.Certification + ".pdf");
            var legacySidecar = Path.ChangeExtension(legacyPdf, ".attestation.json");
            File.Move(old.PdfPath, legacyPdf);
            File.Move(stamp.SidecarPath!, legacySidecar);
            old.PdfPath = legacyPdf;
            stamp.SidecarPath = legacySidecar;
            sidecar.Attestation.SidecarPath = Path.GetRelativePath(store.GetRunDirectory(run.RunId), legacySidecar)
                .Replace('\\', '/');
            old.RevisionId = stamp.RevisionId = sidecar.Attestation.RevisionId = null;
            old.RevisionNumber = 0;
            old.RunSnapshotPath = old.SidecarSha256 = null;
            await File.WriteAllTextAsync(legacySidecar,
                JsonSerializer.Serialize(sidecar, AppJsonContext.Default.ReportAttestationSidecar));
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
