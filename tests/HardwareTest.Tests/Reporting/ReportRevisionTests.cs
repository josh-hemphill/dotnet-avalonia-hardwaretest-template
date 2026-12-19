using HardwareTest.Tests.Fixtures;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HardwareTest.Core.Credentials;
using HardwareTest.Core.IO;
using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Serialization;
using HardwareTest.Core.Settings;
using HardwareTest.Tests.Credentials;
using Xunit;

namespace HardwareTest.Tests.Reporting;

public sealed class ReportRevisionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "report-revisions-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public async Task Unsupported_run_schema_is_rejected_without_changing_evidence(int schema)
    {
        var store = new FileRunStore(_root);
        var run = new TestRunRecord { RunId = "unsupported", SchemaVersion = schema };
        var dir = store.GetRunDirectory(run.RunId);
        var pdf = Path.Combine(dir, "certification.pdf");
        await File.WriteAllTextAsync(pdf, "unchanged pdf");
        var original = JsonSerializer.Serialize(run, AppJsonContext.Default.TestRunRecord);
        await File.WriteAllTextAsync(Path.Combine(dir, "run.json"), original);
        _ = await Assert.ThrowsAsync<UnsupportedDocumentSchemaException>(() => store.LoadAsync(run.RunId));
        _ = await Assert.ThrowsAsync<UnsupportedDocumentSchemaException>(() => store.SaveAsync(run));
        Assert.Equal(original, await File.ReadAllTextAsync(Path.Combine(dir, "run.json")));
        Assert.Equal("unchanged pdf", await File.ReadAllTextAsync(pdf));
    }

    [Fact]
    public async Task Working_report_batch_stays_unchanged_if_the_metadata_commit_fails()
    {
        var store = new FileRunStore(_root);
        var run = new TestRunRecord { RunId = "working-revision", PlanName = "Original plan" };
        await store.SaveAsync(run);
        var settings = new AppSettings { EmbedPlotsInReport = false };
        using var reports = new TypstReportService(store, settings);
        var original = await reports.GenerateReportsAsync(run, [ReportKinds.Status, ReportKinds.Certification]);
        var originalBytes = original.Select(artifact => File.ReadAllBytes(artifact.PdfPath)).ToArray();

        run.PlanName = "Updated plan";
        await store.SaveAsync(run);
        using var failingReports = new TypstReportService(new FailingStore(store, cancel: false), settings);
        _ = await Assert.ThrowsAsync<IOException>(() =>
            failingReports.GenerateReportsAsync(run, [ReportKinds.Status, ReportKinds.Certification]));

        var persisted = Assert.IsType<TestRunRecord>(await store.LoadAsync(run.RunId));
        Assert.Equal(original.Select(artifact => artifact.PdfPath), persisted.Reports.Select(artifact => artifact.PdfPath));
        Assert.Equal(original.Select(artifact => artifact.PdfPath), run.Reports.Select(artifact => artifact.PdfPath));
        Assert.Equal(original.Count, Directory.GetFiles(store.GetRunDirectory(run.RunId), "*.pdf").Length);
        for (var index = 0; index < original.Count; index++)
            Assert.Equal(originalBytes[index], File.ReadAllBytes(original[index].PdfPath));

        var replacement = await reports.GenerateReportsAsync(run, [ReportKinds.Status, ReportKinds.Certification]);
        Assert.Equal(replacement.Select(artifact => artifact.PdfPath), run.Reports.Select(artifact => artifact.PdfPath));
        for (var index = 0; index < replacement.Count; index++)
        {
            Assert.NotEqual(original[index].PdfPath, replacement[index].PdfPath);
            Assert.NotEqual(originalBytes[index], File.ReadAllBytes(replacement[index].PdfPath));
        }
    }

    [Fact]
    public async Task Stale_saves_and_other_report_kinds_keep_current_working_paths()
    {
        var store = new FileRunStore(_root);
        var run = new TestRunRecord { RunId = "working-stale", PlanName = "Working report fixtures" };
        await store.SaveAsync(run);
        using var service = new TypstReportService(store, new AppSettings { EmbedPlotsInReport = false });
        _ = await service.GenerateReportsAsync(run, [ReportKinds.Status, ReportKinds.Certification]);
        var stale = Assert.IsType<TestRunRecord>(await store.LoadAsync(run.RunId));
        var status = Assert.Single(await service.GenerateReportsAsync(run, [ReportKinds.Status]));
        var cert = Assert.Single(await service.GenerateReportsAsync(stale, [ReportKinds.Certification]));

        await store.SaveAsync(run);
        var issued = new FileReportRevisionStore(store);
        await issued.CommitAsync(run, ReportKinds.Certification, "%PDF-issued"u8.ToArray(), new ReportAttestationSidecar
        {
            Attestation = new ReportAttestation { ReportKind = ReportKinds.Certification, DisplayName = "Fixture" },
        });

        var committed = Assert.IsType<TestRunRecord>(await store.LoadAsync(run.RunId));
        Assert.Equal(status.PdfPath, ReportAttestationService.ResolveWorkingPdfPath(committed, ReportKinds.Status));
        Assert.Equal(cert.PdfPath, ReportAttestationService.ResolveWorkingPdfPath(committed, ReportKinds.Certification));
        Assert.NotNull(ReportAttestationService.ResolveIssuedPdfPath(committed, ReportKinds.Certification));
    }

    [Fact]
    public async Task Regenerating_through_a_provisional_record_compiles_from_the_completed_run()
    {
        var store = new FileRunStore(_root);
        var provisional = new TestRunRecord { RunId = "report-terminal", PlanName = "Pending plan", Result = RunResult.Unknown };
        await store.SaveAsync(provisional);
        var completed = new TestRunRecord
        {
            RunId = provisional.RunId,
            PlanName = "Published terminal plan",
            Result = RunResult.Passed,
            CompletedAt = DateTimeOffset.UtcNow,
            Steps = [new() { StepId = "verified", Passed = true }],
        };
        await store.SaveAsync(completed);
        using var service = new TypstReportService(store, new AppSettings { EmbedPlotsInReport = false });
        var pdf = await service.GeneratePdfAsync(provisional);

        var persisted = Assert.IsType<TestRunRecord>(await store.LoadAsync(provisional.RunId));
        Assert.Equal(RunResult.Passed, persisted.Result);
        Assert.Equal("verified", Assert.Single(persisted.Steps).StepId);
        Assert.Equal(pdf, ReportAttestationService.ResolveWorkingPdfPath(persisted, ReportKinds.Status));
        using var pdfDocument = MiPdf.PdfDocument.Open(await File.ReadAllBytesAsync(pdf));
        Assert.Contains("Published terminal plan", MiPdf.Text.PdfTextExtractor.ExtractText(pdfDocument), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_run_change_between_report_render_and_commit_keeps_terminal_evidence()
    {
        var store = new FileRunStore(_root);
        var provisional = new TestRunRecord { RunId = "report-commit-race", PlanName = "Pending plan", Result = RunResult.Unknown };
        await store.SaveAsync(provisional);
        var intercepted = new InterceptReportPublication(store, () => store.SaveAsync(new TestRunRecord
        {
            RunId = provisional.RunId,
            PlanName = "Terminal plan",
            Result = RunResult.Passed,
            CompletedAt = DateTimeOffset.UtcNow,
        }));
        using var service = new TypstReportService(intercepted, new AppSettings { EmbedPlotsInReport = false });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.GeneratePdfAsync(provisional));
        Assert.Contains("saved run changed", error.Message, StringComparison.OrdinalIgnoreCase);
        var persisted = Assert.IsType<TestRunRecord>(await store.LoadAsync(provisional.RunId));
        Assert.Equal(RunResult.Passed, persisted.Result);
        Assert.Empty(persisted.Reports);
        Assert.Empty(Directory.EnumerateFiles(store.GetRunDirectory(provisional.RunId), "*.pdf"));
    }

    private sealed class InterceptReportPublication(FileRunStore store, Func<Task> beforePublication) : IRunStore
    {
        public Task SaveAsync(TestRunRecord run, CancellationToken cancellationToken = default) => store.SaveAsync(run, cancellationToken);
        public Task<TestRunRecord?> LoadAsync(string runId, CancellationToken cancellationToken = default) => store.LoadAsync(runId, cancellationToken);
        public Task<RunEvidenceSnapshot?> LoadEvidenceSnapshotAsync(string runId, CancellationToken cancellationToken = default)
            => store.LoadEvidenceSnapshotAsync(runId, cancellationToken);
        public Task<IReadOnlyList<TestRunSummary>> ListAsync(CancellationToken cancellationToken = default) => store.ListAsync(cancellationToken);
        public string GetRunDirectory(string runId) => store.GetRunDirectory(runId);
        public async Task PublishReportEvidenceAsync(TestRunRecord run, RunEvidenceSnapshot? baseline, IReadOnlyList<string> kinds,
            CancellationToken cancellationToken = default)
        {
            await beforePublication();
            await store.PublishReportEvidenceAsync(run, baseline, kinds, cancellationToken);
        }
    }

    [Fact]
    public async Task Live_attempt_cannot_publish_or_certify_a_working_report_until_terminal_save()
    {
        var store = new FileRunStore(_root);
        var run = new TestRunRecord { RunId = "active-record", Result = RunResult.Unknown, IsInProgress = true };
        await store.SaveAsync(run);
        var settings = new AppSettings { EmbedPlotsInReport = false, RequireAttestationBeforeExport = true };
        using var reports = new TypstReportService(store, settings);
        var certification = new FixtureReportAttestationService(new MockOperatorCredentialBroker(), store, settings);
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => reports.GeneratePdfAsync(run));
        Assert.False((await certification.AttestAsync(run, ReportKinds.Certification)).Succeeded);
        Assert.Empty((await store.LoadAsync(run.RunId))!.Reports);

        run.IsInProgress = false;
        run.Result = RunResult.Passed;
        run.CompletedAt = DateTimeOffset.UtcNow;
        await store.SaveAsync(run);
        _ = await reports.GenerateReportsAsync(run, [ReportKinds.Certification]);
        Assert.True((await certification.AttestAsync(run, ReportKinds.Certification)).Succeeded);
        Assert.True(certification.HasValidAttestation((await store.LoadAsync(run.RunId))!, ReportAttestationService.PackageKind));
    }

    [Fact]
    public async Task Suite_regeneration_uses_the_revised_aggregate_verdict()
    {
        var runStore = new FileRunStore(_root);
        var suiteStore = new FileSuiteRunStore(runStore, _root);
        var suite = new SuiteRunRecord
        {
            SuiteRunId = "regenerated-suite",
            SuiteName = "Original suite",
            Result = RunResult.Passed,
            PlanRuns = [new TestRunRecord { RunId = "suite-child", Result = RunResult.Passed }],
        };
        using var reports = new TypstReportService(runStore, new AppSettings { EmbedPlotsInReport = false }, suiteStore);
        _ = await reports.GenerateSuitePdfAsync(suite);

        suite.SuiteName = "Revised suite after child failure";
        suite.Result = RunResult.Failed;
        suite.PlanRuns[0].Result = RunResult.Failed;
        var replacement = await reports.GenerateSuitePdfAsync(suite);

        Assert.Equal(RunResult.Failed, (await suiteStore.LoadAsync(suite.SuiteRunId))!.Result);
        Assert.Equal(RunResult.Failed, (await runStore.LoadAsync(suite.SuiteRunId))!.Result);
        using var document = MiPdf.PdfDocument.Open(await File.ReadAllBytesAsync(replacement));
        Assert.Contains(suite.SuiteName, MiPdf.Text.PdfTextExtractor.ExtractText(document), StringComparison.Ordinal);
    }

    [Fact]
    public void Latest_uses_creation_number_then_timestamp_for_unrevisioned_artifacts()
    {
        var run = new TestRunRecord();
        var first = new RunReportArtifact { Role = ReportArtifactRoles.Issued, RevisionId = "first", RevisionNumber = 1, GeneratedAt = DateTimeOffset.UnixEpoch.AddDays(1) };
        var second = new RunReportArtifact { Role = ReportArtifactRoles.Issued, RevisionId = "second", RevisionNumber = 2, GeneratedAt = DateTimeOffset.UnixEpoch };
        run.Reports = [second, first];
        Assert.Same(second, ReportRevisions.Latest(run, ReportKinds.Status));
        first.RevisionNumber = second.RevisionNumber = 0;
        Assert.Same(first, ReportRevisions.Latest(run, ReportKinds.Status));
        second.GeneratedAt = first.GeneratedAt;
        Assert.Same(first, ReportRevisions.Latest(run, ReportKinds.Status));
    }

    [Fact]
    public async Task Two_signed_issuances_preserve_history_and_exact_snapshots()
    {
        var store = new FileRunStore(_root);
        var run = await SeedAsync(store);
        var service = new FixtureReportAttestationService(new MockOperatorCredentialBroker(canSign: true), store,
            new AppSettings { AllowPresenceInLieuOfSigning = true });
        var snapshot = Encoding.UTF8.GetString(RunEvidenceFiles.SerializeForPersistence(run,
            store.GetRunDirectory(run.RunId)));
        Assert.True((await service.AttestAsync(run, ReportKinds.Certification)).Succeeded);
        var first = ReportRevisions.Latest(run, ReportKinds.Certification)!;
        var firstPdf = await File.ReadAllBytesAsync(first.PdfPath);
        Assert.Equal(snapshot, await File.ReadAllTextAsync(first.RunSnapshotPath!));
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(snapshot))), run.Attestations[0].RunJsonSha256);
        await File.WriteAllTextAsync(ReportAttestationService.ResolveWorkingPdfPath(run, ReportKinds.Certification)!, "%PDF-second");
        Assert.True((await service.AttestAsync(run, ReportKinds.Certification)).Succeeded);
        var second = ReportRevisions.Latest(run, ReportKinds.Certification)!;
        Assert.Equal(2, second.RevisionNumber);
        Assert.NotEqual(first.RevisionId, second.RevisionId);
        Assert.Equal(2, run.Attestations.Count);
        Assert.Equal(firstPdf, await File.ReadAllBytesAsync(first.PdfPath));
        Assert.True(service.HasValidAttestation(run, ReportKinds.Certification, first.RevisionId));
        Assert.True(service.HasValidAttestation(run, ReportKinds.Certification));
        Assert.Equal(run.RunId, ReportAttestationService.GuessRunIdFromPdfPath(second.PdfPath));
        Assert.Equal(first.PdfPath, ReportAttestationService.ResolvePrintOrExportPdfPath(run, first.PdfPath));
        File.Delete(second.PdfPath);
        Assert.False(service.HasValidAttestation(run, ReportKinds.Certification));
        Assert.Equal(second.PdfPath, ReportAttestationService.ResolveIssuedPdfPath(run, ReportKinds.Certification));
        Assert.True(service.HasValidAttestation(run, ReportKinds.Certification, first.RevisionId));
    }

    [Fact]
    public async Task New_relative_issuance_remains_valid_after_the_run_store_moves()
    {
        var originalRoot = Path.Combine(_root, "original-store");
        var store = new FileRunStore(originalRoot);
        var run = await SeedAsync(store);
        var service = new FixtureReportAttestationService(new MockOperatorCredentialBroker(canSign: true), store,
            new AppSettings());
        Assert.True((await service.AttestAsync(run, ReportKinds.Certification)).Succeeded);
        var issued = ReportRevisions.Latest(run, ReportKinds.Certification)!;
        var originalPdf = await File.ReadAllBytesAsync(issued.PdfPath);
        var originalSnapshot = await File.ReadAllBytesAsync(issued.RunSnapshotPath!);
        var originalSidecar = await File.ReadAllBytesAsync(run.Attestations[0].SidecarPath!);

        using (var record = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(
                   store.GetRunDirectory(run.RunId), "run.json"))))
        {
            Assert.False(Path.IsPathRooted(record.RootElement.GetProperty("reports")[1].GetProperty("pdfPath").GetString()!));
            Assert.False(Path.IsPathRooted(record.RootElement.GetProperty("attestations")[0].GetProperty("sidecarPath").GetString()!));
        }
        using (var sidecar = JsonDocument.Parse(originalSidecar))
            Assert.False(Path.IsPathRooted(sidecar.RootElement.GetProperty("attestation").GetProperty("sidecarPath").GetString()!));

        var movedRoot = Path.Combine(_root, "moved-store");
        Directory.Move(originalRoot, movedRoot);
        var movedStore = new FileRunStore(movedRoot);
        var movedRun = Assert.IsType<TestRunRecord>(await movedStore.LoadAsync(run.RunId));
        var movedService = new FixtureReportAttestationService(new MockOperatorCredentialBroker(canSign: true), movedStore,
            new AppSettings());
        var movedIssued = ReportRevisions.Latest(movedRun, ReportKinds.Certification)!;

        Assert.True(movedService.HasValidAttestation(movedRun, ReportKinds.Certification));
        Assert.Equal(originalPdf, await File.ReadAllBytesAsync(movedIssued.PdfPath));
        Assert.Equal(originalSnapshot, await File.ReadAllBytesAsync(movedIssued.RunSnapshotPath!));
        Assert.Equal(originalSidecar, await File.ReadAllBytesAsync(movedRun.Attestations[0].SidecarPath!));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Save_failure_or_cancellation_preserves_previous_record_and_signature(bool cancel)
    {
        var store = new FileRunStore(_root);
        var run = await SeedAsync(store);
        var service = new FixtureReportAttestationService(new MockOperatorCredentialBroker(canSign: true), store, new AppSettings());
        Assert.True((await service.AttestAsync(run, ReportKinds.Certification)).Succeeded);
        var original = JsonSerializer.Serialize(run, AppJsonContext.Default.TestRunRecord);
        var disk = await File.ReadAllTextAsync(Path.Combine(store.GetRunDirectory(run.RunId), "run.json"));
        var priorSidecar = await File.ReadAllBytesAsync(run.Attestations[0].SidecarPath!);
        var failing = new FailingStore(store, cancel);
        var failingService = new FixtureReportAttestationService(new MockOperatorCredentialBroker(canSign: true), failing, new AppSettings());
        if (cancel) _ = await Assert.ThrowsAsync<OperationCanceledException>(() => failingService.AttestAsync(run, ReportKinds.Certification));
        else Assert.False((await failingService.AttestAsync(run, ReportKinds.Certification)).Succeeded);
        Assert.Equal(original, JsonSerializer.Serialize(run, AppJsonContext.Default.TestRunRecord));
        Assert.Equal(disk, await File.ReadAllTextAsync(Path.Combine(store.GetRunDirectory(run.RunId), "run.json")));
        Assert.Equal(priorSidecar, await File.ReadAllBytesAsync(run.Attestations[0].SidecarPath!));
        _ = Assert.Single((await store.LoadAsync(run.RunId))!.Attestations);
        Assert.True(service.HasValidAttestation(run, ReportKinds.Certification));
    }

    [Fact]
    public async Task Cancelled_before_staging_does_not_publish_revision()
    {
        var store = new FileRunStore(_root);
        var run = await SeedAsync(store);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var service = new FixtureReportAttestationService(new MockOperatorCredentialBroker(canSign: true), store, new AppSettings());
        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.AttestAsync(run, ReportKinds.Certification,
            cancellationToken: cancellation.Token));
        Assert.Empty(run.Attestations);
        Assert.DoesNotContain(run.Reports, r => ReportArtifactRoles.IsIssued(r.Role));
    }

    [Fact]
    public async Task Concurrent_issuance_from_stale_records_keeps_both_revisions()
    {
        var store = new FileRunStore(_root);
        var first = await SeedAsync(store);
        var stale = (await store.LoadAsync(first.RunId))!;
        var service = new FixtureReportAttestationService(new MockOperatorCredentialBroker(canSign: true), store, new AppSettings());
        var results = await Task.WhenAll(service.AttestAsync(first, ReportKinds.Certification),
            service.AttestAsync(stale, ReportKinds.Certification));
        Assert.All(results, r => Assert.True(r.Succeeded));
        var loaded = (await store.LoadAsync(first.RunId))!;
        Assert.Equal(new[] { 1, 2 }, loaded.Reports.Where(r => ReportArtifactRoles.IsIssued(r.Role))
            .Select(r => r.RevisionNumber).Order().ToArray());
        Assert.Equal(2, loaded.Attestations.Count);
        Assert.All(loaded.Attestations, a => Assert.True(service.HasValidAttestation(loaded, ReportKinds.Certification, a.RevisionId)));
    }

    [Fact]
    public async Task Snapshot_tampering_invalidates_only_that_revision()
    {
        var store = new FileRunStore(_root);
        var run = await SeedAsync(store);
        var service = new FixtureReportAttestationService(new MockOperatorCredentialBroker(canSign: true), store, new AppSettings());
        Assert.True((await service.AttestAsync(run, ReportKinds.Certification)).Succeeded);
        var first = ReportRevisions.Latest(run, ReportKinds.Certification)!;
        Assert.True((await service.AttestAsync(run, ReportKinds.Certification)).Succeeded);
        await File.WriteAllTextAsync(first.RunSnapshotPath!, "tampered");
        Assert.False(service.HasValidAttestation(run, ReportKinds.Certification, first.RevisionId));
        Assert.True(service.HasValidAttestation(run, ReportKinds.Certification));
    }

    [Fact]
    public async Task Stage_failure_preserves_record()
    {
        var store = new FileRunStore(_root);
        var run = await SeedAsync(store);
        await File.WriteAllTextAsync(Path.Combine(store.GetRunDirectory(run.RunId), "issued"), "blocks directory");
        var before = JsonSerializer.Serialize(run, AppJsonContext.Default.TestRunRecord);
        var service = new FixtureReportAttestationService(new MockOperatorCredentialBroker(canSign: true), store, new AppSettings());
        var failure = await service.AttestAsync(run, ReportKinds.Certification);
        Assert.False(failure.Succeeded);
        Assert.False(string.IsNullOrWhiteSpace(failure.Message));
        Assert.Equal(before, JsonSerializer.Serialize(run, AppJsonContext.Default.TestRunRecord));
        Assert.Empty((await store.LoadAsync(run.RunId))!.Attestations);
    }

    [Fact]
    public async Task Stale_ordinary_and_suite_saves_preserve_issued_history()
    {
        var store = new FileRunStore(_root);
        var run = await SeedAsync(store);
        var stale = (await store.LoadAsync(run.RunId))!;
        var held = (await store.LoadAsync(run.RunId))!;
        var service = new FixtureReportAttestationService(new MockOperatorCredentialBroker(canSign: true), store, new AppSettings());
        Assert.True((await service.AttestAsync(run, ReportKinds.Certification)).Succeeded);
        stale.ErrorMessage = "ordinary update";
        await store.SaveAsync(stale);
        _ = Assert.Single(stale.Attestations);
        Assert.Equal("ordinary update", (await store.LoadAsync(run.RunId))!.ErrorMessage);
        var suites = new FileSuiteRunStore(store, _root);
        var suite = new SuiteRunRecord { SuiteRunId = "suite", PlanRuns = [held] };
        await suites.SaveAsync(suite);
        _ = Assert.Single(held.Attestations);
        _ = Assert.Single((await store.LoadAsync(run.RunId))!.Attestations);
        _ = Assert.Single((await suites.LoadAsync(suite.SuiteRunId))!.PlanRuns[0].Attestations);
    }

    [Fact]
    public async Task Concurrent_ordinary_writes_and_issuance_preserve_committed_history()
    {
        var store = new FileRunStore(_root);
        var run = await SeedAsync(store);
        var stale = (await store.LoadAsync(run.RunId))!;
        var service = new FixtureReportAttestationService(new MockOperatorCredentialBroker(canSign: true), store, new AppSettings());
        await Task.WhenAll(service.AttestAsync(run, ReportKinds.Certification), store.SaveAsync(stale));
        var loaded = (await store.LoadAsync(run.RunId))!;
        _ = Assert.Single(loaded.Attestations);
        Assert.True(service.HasValidAttestation(loaded, ReportKinds.Certification));
    }

    [Fact]
    public async Task Revision_without_snapshot_is_invalid_regardless_of_revision_name()
    {
        var store = new FileRunStore(_root);
        var run = await SeedAsync(store);
        var service = new FixtureReportAttestationService(new MockOperatorCredentialBroker(canSign: true), store, new AppSettings());
        Assert.True((await service.AttestAsync(run, ReportKinds.Certification)).Succeeded);
        var artifact = ReportRevisions.Latest(run, ReportKinds.Certification)!;
        artifact.RunSnapshotPath = null;
        Assert.False(service.HasValidAttestation(run, ReportKinds.Certification));
        artifact.RevisionId = "legacy-example";
        run.Attestations[0].RevisionId = artifact.RevisionId;
        Assert.False(service.HasValidAttestation(run, ReportKinds.Certification));
    }

    [Fact]
    public async Task Direct_failed_commit_does_not_mutate_caller_owned_shared_stamp()
    {
        var store = new FileRunStore(_root);
        var run = await SeedAsync(store);
        var stamp = new ReportAttestation { ReportKind = ReportKinds.Certification };
        run.Attestations.Add(stamp);
        var sidecar = new ReportAttestationSidecar { Attestation = stamp };
        var revisions = new FileReportRevisionStore(new FailingStore(store, false));
        _ = await Assert.ThrowsAsync<IOException>(() => revisions.CommitAsync(run, ReportKinds.Certification, [1, 2], sidecar));
        Assert.Same(stamp, sidecar.Attestation);
        Assert.Same(stamp, run.Attestations[0]);
        Assert.Null(stamp.RevisionId);
        Assert.Null(stamp.SidecarPath);
    }

    [Fact]
    public async Task Ordinary_save_failure_and_future_disk_schema_do_not_mutate_caller()
    {
        var store = new FileRunStore(_root);
        var run = await SeedAsync(store);
        var path = Path.Combine(store.GetRunDirectory(run.RunId), "run.json");
        File.SetAttributes(path, FileAttributes.ReadOnly);
        try
        {
            _ = await Assert.ThrowsAsync<UnauthorizedAccessException>(() => store.SaveAsync(run));
            Assert.Equal(SchemaVersions.TestRunRecord, run.SchemaVersion);
        }
        finally { File.SetAttributes(path, FileAttributes.Normal); }
        var future = ReportRevisions.Clone(run);
        future.SchemaVersion = SchemaVersions.TestRunRecord + 1;
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(future, AppJsonContext.Default.TestRunRecord));
        _ = await Assert.ThrowsAsync<SchemaReadOnlyException>(() => store.SaveAsync(run));
        Assert.Equal(SchemaVersions.TestRunRecord, run.SchemaVersion);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public async Task Suite_unsupported_member_schema_is_rejected_without_changing_metadata(int schema)
    {
        var runs = new FileRunStore(_root);
        var suites = new FileSuiteRunStore(runs, _root);
        var suite = new SuiteRunRecord { SuiteRunId = "unsupported-suite", PlanRuns = [new() { RunId = "member", SchemaVersion = schema }] };
        var path = Path.Combine(suites.GetSuiteRunDirectory(suite.SuiteRunId), "suite-run.json");
        var original = JsonSerializer.Serialize(suite, AppJsonContext.Default.SuiteRunRecord);
        await File.WriteAllTextAsync(path, original);
        _ = await Assert.ThrowsAsync<UnsupportedDocumentSchemaException>(() => suites.LoadAsync(suite.SuiteRunId));
        _ = await Assert.ThrowsAsync<UnsupportedDocumentSchemaException>(() => suites.SaveAsync(suite));
        Assert.Equal(original, await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task Suite_future_member_is_readonly_and_refuses_save_without_downgrading()
    {
        var runs = new FileRunStore(_root);
        var suites = new FileSuiteRunStore(runs, _root);
        var future = new TestRunRecord
        {
            RunId = "future-member",
            SchemaVersion = SchemaVersions.TestRunRecord + 1,
            Reports = [new() { Kind = ReportKinds.Certification, Role = ReportArtifactRoles.Issued, PdfPath = "unchanged.pdf" }],
        };
        var suite = new SuiteRunRecord { SuiteRunId = "future-suite", PlanRuns = [future] };
        var path = Path.Combine(suites.GetSuiteRunDirectory(suite.SuiteRunId), "suite-run.json");
        var original = JsonSerializer.Serialize(suite, AppJsonContext.Default.SuiteRunRecord);
        await File.WriteAllTextAsync(path, original);
        var loaded = (await suites.LoadAsync(suite.SuiteRunId))!;
        var member = Assert.Single(loaded.PlanRuns);
        Assert.True(member.IsSchemaReadOnly);
        Assert.Equal(future.SchemaVersion, member.SchemaVersion);
        Assert.Equal(future.SchemaVersion, member.StoredSchemaVersion);
        Assert.Null(member.Reports[0].RevisionId);
        _ = await Assert.ThrowsAsync<SchemaReadOnlyException>(() => suites.SaveAsync(loaded));
        Assert.Equal(future.SchemaVersion, member.SchemaVersion);
        Assert.Null(member.Reports[0].RevisionId);
        Assert.Equal(original, await File.ReadAllTextAsync(path));
        Assert.False(File.Exists(Path.Combine(runs.GetRunDirectory(member.RunId), "run.json")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stale_suite_save_rejects_future_embedded_member_before_any_write(bool standaloneExists)
    {
        var runs = new FileRunStore(_root);
        var suites = new FileSuiteRunStore(runs, _root);
        var stale = new TestRunRecord { RunId = "embedded-future" };
        if (standaloneExists) await runs.SaveAsync(stale);
        var future = ReportRevisions.Clone(stale);
        future.SchemaVersion = SchemaVersions.TestRunRecord + 1;
        var persisted = new SuiteRunRecord { SuiteRunId = "stale-future-suite", PlanRuns = [future] };
        var path = Path.Combine(suites.GetSuiteRunDirectory(persisted.SuiteRunId), "suite-run.json");
        var original = JsonSerializer.Serialize(persisted, AppJsonContext.Default.SuiteRunRecord);
        await File.WriteAllTextAsync(path, original);
        var standalonePath = Path.Combine(runs.GetRunDirectory(stale.RunId), "run.json");
        var before = standaloneExists ? await File.ReadAllTextAsync(standalonePath) : null;
        var incoming = new SuiteRunRecord { SuiteRunId = persisted.SuiteRunId, PlanRuns = [stale] };
        _ = await Assert.ThrowsAsync<SchemaReadOnlyException>(() => suites.SaveAsync(incoming));
        Assert.Equal(original, await File.ReadAllTextAsync(path));
        Assert.Equal(before, File.Exists(standalonePath) ? await File.ReadAllTextAsync(standalonePath) : null);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stale_suite_save_preserves_embedded_only_issued_history(bool standaloneExists)
    {
        var runs = new FileRunStore(_root);
        var suites = new FileSuiteRunStore(runs, _root);
        var run = await SeedAsync(runs);
        var stale = ReportRevisions.Clone(run);
        var service = new FixtureReportAttestationService(new MockOperatorCredentialBroker(canSign: true), runs, new AppSettings());
        Assert.True((await service.AttestAsync(run, ReportKinds.Certification)).Succeeded);
        var persisted = new SuiteRunRecord { SuiteRunId = "embedded-history", PlanRuns = [run] };
        await File.WriteAllTextAsync(Path.Combine(suites.GetSuiteRunDirectory(persisted.SuiteRunId), "suite-run.json"),
            JsonSerializer.Serialize(persisted, AppJsonContext.Default.SuiteRunRecord));
        var standalonePath = Path.Combine(runs.GetRunDirectory(run.RunId), "run.json");
        if (standaloneExists)
        {
            await File.WriteAllTextAsync(standalonePath,
            JsonSerializer.Serialize(stale, AppJsonContext.Default.TestRunRecord));
        }
        else
        {
            File.Delete(standalonePath);
        }

        var incoming = new SuiteRunRecord { SuiteRunId = persisted.SuiteRunId, PlanRuns = [stale] };
        await suites.SaveAsync(incoming);
        _ = Assert.Single(stale.Attestations);
        Assert.True(service.HasValidAttestation((await runs.LoadAsync(run.RunId))!, ReportKinds.Certification));
        Assert.True(service.HasValidAttestation((await suites.LoadAsync(persisted.SuiteRunId))!.PlanRuns[0], ReportKinds.Certification));
    }

    [Fact]
    public async Task Saved_suite_and_embedded_evidence_survive_store_relocation()
    {
        var originalRoot = Path.Combine(_root, "suite-original");
        var runs = new FileRunStore(originalRoot);
        var suites = new FileSuiteRunStore(runs, originalRoot);
        var run = await SeedAsync(runs);
        var service = new FixtureReportAttestationService(new MockOperatorCredentialBroker(canSign: true), runs,
            new AppSettings());
        Assert.True((await service.AttestAsync(run, ReportKinds.Certification)).Succeeded);
        var sidecarBytes = await File.ReadAllBytesAsync(run.Attestations[0].SidecarPath!);
        var suite = new SuiteRunRecord { SuiteRunId = "relocatable-suite", PlanRuns = [run] };
        await suites.SaveAsync(suite);
        using (var document = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(
                   suites.GetSuiteRunDirectory(suite.SuiteRunId), "suite-run.json"))))
        {
            var embedded = document.RootElement.GetProperty("planRuns")[0];
            Assert.False(Path.IsPathRooted(embedded.GetProperty("reports")[1].GetProperty("pdfPath").GetString()!));
            Assert.False(Path.IsPathRooted(embedded.GetProperty("attestations")[0].GetProperty("sidecarPath").GetString()!));
        }

        var movedRoot = Path.Combine(_root, "suite-moved");
        Directory.Move(originalRoot, movedRoot);
        var movedRuns = new FileRunStore(movedRoot);
        var movedSuites = new FileSuiteRunStore(movedRuns, movedRoot);
        var loadedSuite = Assert.IsType<SuiteRunRecord>(await movedSuites.LoadAsync(suite.SuiteRunId));
        var loadedRun = Assert.Single(loadedSuite.PlanRuns);
        var movedService = new FixtureReportAttestationService(new MockOperatorCredentialBroker(canSign: true), movedRuns,
            new AppSettings());

        Assert.True(movedService.HasValidAttestation(loadedRun, ReportKinds.Certification));
        Assert.Equal(sidecarBytes, await File.ReadAllBytesAsync(loadedRun.Attestations[0].SidecarPath!));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Suite_preflight_rejects_later_future_member_without_writing_earlier_member(bool futureOnDisk)
    {
        var runs = new FileRunStore(_root);
        var suites = new FileSuiteRunStore(runs, _root);
        var first = new TestRunRecord { RunId = "first" };
        await runs.SaveAsync(first);
        var path = Path.Combine(runs.GetRunDirectory(first.RunId), "run.json");
        var before = await File.ReadAllTextAsync(path);
        first.ErrorMessage = "must not be persisted";
        var later = new TestRunRecord { RunId = "later" };
        var future = ReportRevisions.Clone(later);
        future.SchemaVersion = SchemaVersions.TestRunRecord + 1;
        if (futureOnDisk)
        {
            await File.WriteAllTextAsync(Path.Combine(runs.GetRunDirectory(later.RunId), "run.json"),
                JsonSerializer.Serialize(future, AppJsonContext.Default.TestRunRecord));
        }
        else
        {
            later = future;
        }

        _ = await Assert.ThrowsAsync<SchemaReadOnlyException>(() => suites.SaveAsync(new SuiteRunRecord
        {
            SuiteRunId = "preflight",
            PlanRuns = [first, later],
        }));
        Assert.Equal(before, await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task Suite_preflight_rejects_later_wrong_role_without_writing_any_record()
    {
        var runs = new FileRunStore(_root);
        var suites = new FileSuiteRunStore(runs, _root);
        var first = new TestRunRecord { RunId = "role-first", PlanName = "unchanged" };
        await runs.SaveAsync(first);
        var initial = new SuiteRunRecord { SuiteRunId = "role-suite", PlanRuns = [first] };
        await suites.SaveAsync(initial);
        var firstPath = Path.Combine(runs.GetRunDirectory(first.RunId), "run.json");
        var suitePath = Path.Combine(suites.GetSuiteRunDirectory(initial.SuiteRunId), "suite-run.json");
        var firstBytes = await File.ReadAllBytesAsync(firstPath);
        var suiteBytes = await File.ReadAllBytesAsync(suitePath);
        first.PlanName = "must not persist";

        var later = new TestRunRecord { RunId = "role-later" };
        var wrongPath = Path.Combine(runs.GetRunDirectory(later.RunId), "issued", "status.pdf");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(wrongPath)!);
        await File.WriteAllTextAsync(wrongPath, "wrong role");
        later.Reports = [new() { Kind = ReportKinds.Status, Role = ReportArtifactRoles.Working, PdfPath = wrongPath }];

        _ = await Assert.ThrowsAsync<InvalidDataException>(() => suites.SaveAsync(new SuiteRunRecord
        {
            SuiteRunId = initial.SuiteRunId,
            PlanRuns = [first, later],
        }));

        Assert.Equal(firstBytes, await File.ReadAllBytesAsync(firstPath));
        Assert.Equal(suiteBytes, await File.ReadAllBytesAsync(suitePath));
        Assert.False(File.Exists(Path.Combine(runs.GetRunDirectory(later.RunId), "run.json")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task New_presence_and_pades_revisions_require_matching_sidecar(bool pades)
    {
        var runs = new FileRunStore(_root);
        var run = await SeedAsync(runs);
        using var physical = new RevisionPdfBroker();
        IOperatorCredentialBroker broker = pades ? physical : new MockOperatorCredentialBroker(canSign: false);
        var reports = new RecordingReportService();
        var service = new FixtureReportAttestationService(broker, runs,
            new AppSettings
            {
                AllowPresenceInLieuOfSigning = true,
                ReadSigningPolicy = MachinePolicyFixture.Signers(pades ? [physical.Thumbprint] : []),
            }, reports: new Lazy<IReportService>(() => reports));
        Assert.True((await service.AttestAsync(run, ReportKinds.Certification, pin: pades ? "123456" : null)).Succeeded);
        var issued = ReportRevisions.Latest(run, ReportKinds.Certification)!;
        Assert.Equal(pades, run.Attestations[0].EmbeddedInPdf);
        Assert.True(ReportAttestationService.HasIntactIssuedFiles(run, issued));
        Assert.Equal(pades, service.HasValidAttestation(run, ReportKinds.Certification, issued.RevisionId));
        if (!pades) Assert.Null(service.AuthorizeAction(run, ReportKinds.Certification, issued.PdfPath, ReportActionKind.Print));
        var sidecar = run.Attestations[0].SidecarPath!;
        var bytes = await File.ReadAllBytesAsync(sidecar);
        File.Delete(sidecar);
        Assert.False(ReportAttestationService.HasIntactIssuedFiles(run, issued));
        Assert.False(service.HasValidAttestation(run, ReportKinds.Certification));
        Assert.False(service.HasValidAttestation(run, ReportKinds.Certification, issued.RevisionId));
        await File.WriteAllTextAsync(sidecar, "{}");
        Assert.False(ReportAttestationService.HasIntactIssuedFiles(run, issued));
        Assert.False(service.HasValidAttestation(run, ReportKinds.Certification));
        Assert.False(service.HasValidAttestation(run, ReportKinds.Certification, issued.RevisionId));
        await File.WriteAllBytesAsync(sidecar, bytes);
        Assert.True(ReportAttestationService.HasIntactIssuedFiles(run, issued));
        Assert.Equal(pades, service.HasValidAttestation(run, ReportKinds.Certification));
    }

    [Fact]
    public async Task Latest_issued_null_path_never_falls_back_to_identical_working_pdf()
    {
        var store = new FileRunStore(_root);
        var run = await SeedAsync(store);
        var service = new FixtureReportAttestationService(new MockOperatorCredentialBroker(canSign: true), store, new AppSettings());
        Assert.True((await service.AttestAsync(run, ReportKinds.Certification)).Succeeded);
        var older = ReportRevisions.Latest(run, ReportKinds.Certification)!;
        Assert.True((await service.AttestAsync(run, ReportKinds.Certification)).Succeeded);
        var latest = ReportRevisions.Latest(run, ReportKinds.Certification)!;
        latest.PdfPath = null!;
        Assert.False(service.HasValidAttestation(run, ReportKinds.Certification));
        Assert.True(service.HasValidAttestation(run, ReportKinds.Certification, older.RevisionId));
        Assert.Null(ReportAttestationService.ResolvePdfPath(run, ReportKinds.Certification));
        _ = Assert.Throws<IOException>(() => ReportAttestationService.ResolvePrintOrExportPdfPath(run,
            ReportAttestationService.ResolveWorkingPdfPath(run, ReportKinds.Certification)!));
    }

    [Fact]
    public async Task Suite_publication_holds_member_issuance_gate_after_standalone_save()
    {
        var store = new FileRunStore(_root);
        var run = await SeedAsync(store);
        Task<IDisposable>? competingIssuance = null;
        var hooked = new HookedStore(store, async () =>
        {
            competingIssuance = ReportRevisions.LockAsync(store.GetRunDirectory(run.RunId), CancellationToken.None);
            _ = await Task.WhenAny(competingIssuance, Task.Delay(100));
            Assert.False(competingIssuance.IsCompleted);
        });
        var suites = new FileSuiteRunStore(hooked, _root);
        await suites.SaveAsync(new SuiteRunRecord { SuiteRunId = "locked-suite", PlanRuns = [run] });
        using var acquired = await competingIssuance!;
        Assert.NotNull(await suites.LoadAsync("locked-suite"));
    }

    private sealed class HookedStore(IRunStore inner, Func<Task> afterSave) : IRunStore
    {
        public async Task SaveAsync(TestRunRecord run, CancellationToken cancellationToken = default)
        {
            await inner.SaveAsync(run, cancellationToken);
            await afterSave();
        }
        public Task<TestRunRecord?> LoadAsync(string runId, CancellationToken cancellationToken = default) => inner.LoadAsync(runId, cancellationToken);
        public Task<IReadOnlyList<TestRunSummary>> ListAsync(CancellationToken cancellationToken = default) => inner.ListAsync(cancellationToken);
        public string GetRunDirectory(string runId) => inner.GetRunDirectory(runId);
    }

    [Fact]
    public async Task Metadata_reader_retains_old_snapshot_during_atomic_save()
    {
        var store = new FileRunStore(_root);
        var run = await SeedAsync(store);
        var path = Path.Combine(store.GetRunDirectory(run.RunId), "run.json");
        var before = await File.ReadAllTextAsync(path);
        await using var snapshot = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.Read | FileShare.Delete, 4096, FileOptions.Asynchronous);
        run.ErrorMessage = "new metadata";
        await store.SaveAsync(run);
        using var reader = new StreamReader(snapshot);
        Assert.Equal(before, await reader.ReadToEndAsync());
        Assert.Equal("new metadata", (await store.LoadAsync(run.RunId))!.ErrorMessage);
    }

    [Fact]
    public async Task Run_and_suite_readers_never_lose_metadata_during_replacement()
    {
        var store = new FileRunStore(_root);
        var run = await SeedAsync(store);
        var suites = new FileSuiteRunStore(store, _root);
        var suite = new SuiteRunRecord { SuiteRunId = "snapshot-suite", PlanRuns = [run] };
        await suites.SaveAsync(suite);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = Task.Run(async () =>
        {
            await start.Task;
            for (var index = 0; index < 50; index++) await suites.SaveAsync(suite);
        });
        var readers = Enumerable.Range(0, 3).Select(_ => Task.Run(async () =>
        {
            await start.Task;
            for (var index = 0; index < 200; index++)
            {
                Assert.NotNull(await store.LoadAsync(run.RunId));
                Assert.Contains(await store.ListAsync(), item => item.RunId == run.RunId);
                Assert.NotNull(await suites.LoadAsync(suite.SuiteRunId));
            }
        })).ToArray();
        _ = start.TrySetResult();
        await Task.WhenAll(readers.Append(writer));
    }

    private static async Task<TestRunRecord> SeedAsync(FileRunStore store)
    {
        var run = new TestRunRecord { RunId = "run-revisions" };
        var path = Path.Combine(store.GetRunDirectory(run.RunId), "certification.pdf");
        await File.WriteAllTextAsync(path, "%PDF-first");
        run.Reports.Add(new RunReportArtifact { Kind = ReportKinds.Certification, PdfPath = path });
        await store.SaveAsync(run);
        return run;
    }

    private sealed class FailingStore(IRunStore inner, bool cancel) : IRunStore
    {
        public Task SaveAsync(TestRunRecord run, CancellationToken cancellationToken = default)
            => cancel ? Task.FromException(new OperationCanceledException()) : Task.FromException(new IOException("Injected save failure"));
        public Task<TestRunRecord?> LoadAsync(string runId, CancellationToken cancellationToken = default) => inner.LoadAsync(runId, cancellationToken);
        public Task<IReadOnlyList<TestRunSummary>> ListAsync(CancellationToken cancellationToken = default) => inner.ListAsync(cancellationToken);
        public string GetRunDirectory(string runId) => inner.GetRunDirectory(runId);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}

file sealed class RevisionPdfBroker : IOperatorCredentialBroker, IEmbeddedPdfSigningBroker, IDisposable
{
    private readonly SoftwareSigningCertificate _signer = SoftwareSigningCertificate.CreateRsa();
    public string Thumbprint => _signer.Certificate.Thumbprint;
    private OperatorCredential Credential => new()
    {
        DisplayName = "Revision Signer",
        Serial = "revision-fixture",
        Thumbprint = _signer.Certificate.Thumbprint,
        Transport = CredentialTransport.Contact,
    };
    public Task<CredentialPreparationResult> PrepareSigningAsync(OperatorCredential credential, string? pin = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(string.IsNullOrEmpty(pin)
            ? CredentialPreparationResult.Failed(CredentialSignResult.NeedPin("Enter PIN."))
            : CredentialPreparationResult.Ready(new PreparedRevisionSession(this)));
    }
    private sealed class PreparedRevisionSession(RevisionPdfBroker broker) : IPreparedCredentialSession, IEmbeddedPdfSigningBroker
    {
        public bool IsMock => false;
        public bool CanSign => true;
        public bool CanSignPdf => true;
        public string? SigningAlgorithm => broker.SigningAlgorithm;
        public string StatusText => broker.StatusText;
        public Task<CredentialCaptureResult> WaitForPresenceAsync(TimeSpan timeout, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<CredentialSignResult> TrySignPayloadAsync(byte[] payload, OperatorCredential credential, string? pin = null, CancellationToken cancellationToken = default)
            => broker.TrySignPayloadAsync(payload, credential, pin, cancellationToken);
        public Task<CredentialSignResult> TrySignPdfAsync(byte[] pdf, OperatorCredential credential, string? pin = null, DateTimeOffset? signingTime = null, CancellationToken cancellationToken = default)
            => broker.TrySignPdfAsync(pdf, credential, pin, signingTime, cancellationToken);
        public void Dispose() { }
    }
    public bool IsMock => false;
    public bool CanSign => true;
    public bool CanSignPdf => true;
    public string? SigningAlgorithm => AttestationAlgorithm.PivRsaPkcs1Sha256;
    public string StatusText => "Software embedded signing fixture";
    public Task<CredentialCaptureResult> WaitForPresenceAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        => Task.FromResult(new CredentialCaptureResult { Credential = Credential });
    public Task<CredentialSignResult> TrySignPayloadAsync(byte[] payload, OperatorCredential credential,
        string? pin = null, CancellationToken cancellationToken = default)
        => Task.FromResult(CredentialSignResult.NeedPin("Enter PIN."));
    public Task<CredentialSignResult> TrySignPdfAsync(byte[] pdf, OperatorCredential credential,
        string? pin = null, DateTimeOffset? signingTime = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Assert.True(SoftwareSigningCertificate.TrySign(pdf, _signer.Certificate, _signer.PrivateKey,
            credential.DisplayName, signingTime ?? DateTimeOffset.UtcNow,
            out var signed, out var cms, out var error), error);
        return Task.FromResult(CredentialSignResult.SignedPdfDocument(signed, cms, SigningAlgorithm!,
            _signer.Certificate.RawData, _signer.Certificate.Thumbprint, credential));
    }
    public void Dispose() => _signer.Dispose();
}
