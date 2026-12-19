using System.Text.Json;
using HardwareTest.Core.Credentials;
using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Serialization;
using HardwareTest.Core.Settings;
using HardwareTest.Core.StationHealth;
using HardwareTest.Tests.Fixtures;
using MiPdf;
using MiPdf.Text;
using Xunit;

namespace HardwareTest.Tests.Reporting;

public sealed class TypstReportServiceTests
{
    [Fact]
    public async Task Legacy_certification_condition_cannot_emit_an_unqualified_pass_after_override()
    {
        using var temp = new TempDataDirectory();
        await WriteCertificationTypstAsync(temp.Path, """
            #if sys.inputs.result == "Passed" and sys.inputs.executionScopeKind == "full-suite" [*CERTIFIED PASS*]
            #sys.inputs.measurementResult
            """);
        var run = CreateRun();
        run.ExecutionScope = RunExecutionScopes.FullSuite;
        run.StationHealth = new StationHealthUse("rack", "check", "prior", StationHealthSources.Recalled,
            run.StartedAt.AddDays(-2), run.StartedAt.AddDays(-1), false, "Tech", run.StartedAt, "QA");
        using var reports = new TypstReportService(new FileRunStore(temp.RunsDirectory), new AppSettings { DataDirectory = temp.Path });
        var bytes = await CompileOrSkipAsync(() => reports.CompileReportAsync(run, ReportKinds.Certification));
        using var pdf = PdfDocument.Open(bytes);
        var text = PdfTextExtractor.ExtractText(pdf);
        Assert.Contains("EXPIRED STATION HEALTH", text, StringComparison.Ordinal);
        Assert.Contains("Passed", text, StringComparison.Ordinal);
        Assert.DoesNotContain("CERTIFIED PASS", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ReportKinds.Status)]
    [InlineData(ReportKinds.Certification)]
    public async Task Regenerated_report_retains_one_run_expired_health_approval(string kind)
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = CreateRun();
        run.Result = RunResult.Passed;
        run.ExecutionScope = RunExecutionScopes.FullSuite;
        run.StationHealth = new StationHealthUse("rack", "check", "calibration-123", StationHealthSources.Recalled,
            run.StartedAt.AddHours(-2), run.StartedAt.AddHours(-1), false, "Operator-7", run.StartedAt, "Engineering ticket #123");
        await store.SaveAsync(run);
        using var reports = new TypstReportService(store, new AppSettings { EmbedPlotsInReport = false });
        foreach (var candidate in new[] { run, (await store.LoadAsync(run.RunId))! })
        {
            var bytes = await CompileOrSkipAsync(() => reports.CompileReportAsync(candidate, kind));
            using var pdf = PdfDocument.Open(bytes);
            var text = PdfTextExtractor.ExtractText(pdf);
            Assert.Contains("EXPIRED STATION HEALTH", text, StringComparison.Ordinal);
            Assert.Contains("variance review pending", text, StringComparison.Ordinal);
            Assert.Contains("Operator-7", text, StringComparison.Ordinal);
            Assert.Contains("calibration-123", text, StringComparison.Ordinal);
            Assert.Contains("Engineering ticket #123", text, StringComparison.Ordinal);
            Assert.DoesNotContain("CERTIFIED PASS", text, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(ReportKinds.Status, RunExecutionScopes.FullSuite, "Full suite")]
    [InlineData(ReportKinds.Status, RunExecutionScopes.SelectedStep, "Selected step only: Power/Acquire")]
    [InlineData(ReportKinds.Status, null, "Scope not recorded")]
    [InlineData(ReportKinds.Certification, RunExecutionScopes.FullSuite, "Full suite")]
    [InlineData(ReportKinds.Certification, RunExecutionScopes.SelectedStep, "Selected step only: Power/Acquire")]
    [InlineData(ReportKinds.Certification, null, "Scope not recorded")]
    public async Task Generated_report_preserves_execution_scope_in_actual_pdf(
        string kind, string? scope, string expected)
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = CreateRun();
        run.ExecutionScope = scope;
        run.SelectedStepPath = scope == RunExecutionScopes.SelectedStep ? "Power/Acquire" : null;
        using var reports = new TypstReportService(store, new AppSettings { EmbedPlotsInReport = false });

        var bytes = await CompileOrSkipAsync(() => reports.CompileReportAsync(run, kind));

        using var pdf = PdfDocument.Open(bytes);
        var text = PdfTextExtractor.ExtractText(pdf);
        Assert.Contains(expected, text, StringComparison.Ordinal);
        if (kind == ReportKinds.Certification && scope != RunExecutionScopes.FullSuite)
            Assert.DoesNotContain("CERTIFIED PASS", text, StringComparison.Ordinal);
        if (kind == ReportKinds.Certification && scope == RunExecutionScopes.SelectedStep)
            Assert.Contains("SELECTED SCOPE PASSED", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ReportKinds.Status)]
    [InlineData(ReportKinds.Certification)]
    public async Task Generated_report_exposes_exact_program_artifact_hashes(string kind)
    {
        using var temp = new TempDataDirectory();
        var run = CreateRun();
        run.PlanSha256 = new string('a', 64);
        run.ProgramSidecarSha256 = new string('b', 64);
        using var reports = new TypstReportService(
            new FileRunStore(temp.RunsDirectory),
            new AppSettings { EmbedPlotsInReport = false });

        var bytes = await CompileOrSkipAsync(() => reports.CompileReportAsync(run, kind));

        using var pdf = PdfDocument.Open(bytes);
        var text = PdfTextExtractor.ExtractText(pdf);
        Assert.Contains("Plan SHA-256:", text, StringComparison.Ordinal);
        Assert.Contains(run.PlanSha256!, text, StringComparison.Ordinal);
        Assert.Contains("Program metadata SHA-256:", text, StringComparison.Ordinal);
        Assert.Contains(run.ProgramSidecarSha256!, text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ReportKinds.Status)]
    [InlineData(ReportKinds.Certification)]
    public async Task Legacy_report_marks_absent_program_hashes_unknown(string kind)
    {
        using var temp = new TempDataDirectory();
        var run = CreateRun();
        using var reports = new TypstReportService(
            new FileRunStore(temp.RunsDirectory),
            new AppSettings { EmbedPlotsInReport = false });

        var bytes = await CompileOrSkipAsync(() => reports.CompileReportAsync(run, kind));

        using var pdf = PdfDocument.Open(bytes);
        var text = PdfTextExtractor.ExtractText(pdf);
        Assert.Contains("Plan SHA-256: Not recorded", text, StringComparison.Ordinal);
        Assert.Contains("Program metadata SHA-256: Not recorded", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ReportKinds.Status)]
    [InlineData(ReportKinds.Certification)]
    public async Task External_report_marks_missing_optional_sidecar_not_present(string kind)
    {
        using var temp = new TempDataDirectory();
        var run = CreateRun();
        run.PlanSha256 = new string('e', 64);
        using var reports = new TypstReportService(
            new FileRunStore(temp.RunsDirectory),
            new AppSettings { EmbedPlotsInReport = false });

        var bytes = await CompileOrSkipAsync(() => reports.CompileReportAsync(run, kind));

        using var pdf = PdfDocument.Open(bytes);
        var text = PdfTextExtractor.ExtractText(pdf);
        Assert.Contains(run.PlanSha256!, text, StringComparison.Ordinal);
        Assert.Contains("Program metadata SHA-256: Not present", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Signed_pdf_and_snapshot_bind_exact_program_artifact_hashes()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var settings = new AppSettings
        {
            DataDirectory = temp.Path,
            EmbedPlotsInReport = false,
            UseMockOperatorCredential = true,
        };
        var run = CreateRun();
        run.PlanSha256 = new string('c', 64);
        run.ProgramSidecarSha256 = new string('d', 64);
        await store.SaveAsync(run);
        using var reports = new TypstReportService(store, settings);
        _ = await CompileOrSkipAsync(() => reports.GenerateReportsAsync(run, [ReportKinds.Certification]));
        var attestations = new FixtureReportAttestationService(
            new MockOperatorCredentialBroker(canSign: true),
            store,
            settings,
            reports: new Lazy<IReportService>(() => reports));

        var result = await CompileOrSkipAsync(() => attestations.AttestAsync(run, ReportKinds.Certification));

        Assert.True(result.Succeeded, result.Message);
        var issued = ReportRevisions.Latest(run, ReportKinds.Certification)!;
        using var pdf = PdfDocument.Open(await File.ReadAllBytesAsync(issued.PdfPath));
        var text = PdfTextExtractor.ExtractText(pdf);
        Assert.Contains(run.PlanSha256!, text, StringComparison.Ordinal);
        Assert.Contains(run.ProgramSidecarSha256!, text, StringComparison.Ordinal);
        var snapshot = JsonSerializer.Deserialize(
            await File.ReadAllBytesAsync(issued.RunSnapshotPath!),
            AppJsonContext.Default.TestRunRecord)!;
        Assert.Equal(run.PlanSha256, snapshot.PlanSha256);
        Assert.Equal(run.ProgramSidecarSha256, snapshot.ProgramSidecarSha256);
    }

    [Fact]
    public async Task GeneratePdfAsync_writes_pdf_and_updates_run()
    {
        using var temp = new TempDataDirectory();
        var runStore = new FileRunStore(temp.RunsDirectory);
        var run = CreateRun();
        await runStore.SaveAsync(run);

        using var reports = new TypstReportService(runStore, new AppSettings { EmbedPlotsInReport = false });
        var path = await CompileOrSkipAsync(() => reports.GeneratePdfAsync(run));

        Assert.True(File.Exists(path));
        AssertPdfMagic(await File.ReadAllBytesAsync(path));

        var reloaded = await runStore.LoadAsync(run.RunId);
        Assert.Equal(path, ReportAttestationService.ResolveWorkingPdfPath(reloaded!, ReportKinds.Status));
    }

    [Fact]
    public async Task CompileTemplateAsync_charts_from_samples_without_png_paths()
    {
        using var temp = new TempDataDirectory();
        var runStore = new FileRunStore(temp.RunsDirectory);
        var run = CreateRun(sampleCount: 8);
        await runStore.SaveAsync(run);
        Assert.Empty(run.PlotImagePaths);

        using var reports = new TypstReportService(runStore, new AppSettings { EmbedPlotsInReport = true });
        var pdf = await CompileOrSkipAsync(() => reports.CompileTemplateAsync(run));
        AssertPdfMagic(pdf);

        using var document = PdfDocument.Open(pdf);
        var text = PdfTextExtractor.ExtractText(document);
        Assert.Contains("VDC", text, StringComparison.Ordinal);
        Assert.Contains("Sample order", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ReportKinds.Status)]
    [InlineData(ReportKinds.Certification)]
    public async Task Reports_plot_only_eligible_waveforms_and_identify_incomplete_series(string kind)
    {
        using var temp = new TempDataDirectory();
        var run = CreateRun();
        run.Samples =
        [
            new() { Channel = "RESISTANCE-SCALAR", DisplayRole = "passband", Value = 1 },
            new() { Channel = "RESISTANCE-SCALAR", DisplayRole = "passband", Value = 2 },
            new() { Channel = "ONE-POINT", DisplayRole = "timeseries", Value = 1 },
        ];
        using var reports = new TypstReportService(new FileRunStore(temp.RunsDirectory), new AppSettings { EmbedPlotsInReport = true });

        var incomplete = ReadText(await CompileOrSkipAsync(() => reports.CompileReportAsync(run, kind)));
        Assert.Contains("No eligible waveforms to plot.", incomplete, StringComparison.Ordinal);
        Assert.Contains("1 series unavailable", incomplete, StringComparison.Ordinal);
        Assert.Contains("ONE-POINT", incomplete, StringComparison.Ordinal);
        Assert.DoesNotContain("RESISTANCE-SCALAR", incomplete, StringComparison.Ordinal);

        run.Samples.AddRange(
        [
            new() { Channel = "Shared", MetricKey = "Measured voltage", StepPath = "Section/Voltage", Unit = "V", Value = 3 },
            new() { Channel = "Shared", MetricKey = "Measured voltage", StepPath = "Section/Voltage", Unit = "V", Value = 4 },
            new() { Channel = "Shared", MetricKey = "Measured current", StepPath = "Section/Current", Unit = "A", Value = 1 },
            new() { Channel = "Shared", MetricKey = "Measured current", StepPath = "Section/Current", Unit = "A", Value = 2 },
        ]);
        var plotted = ReadText(await CompileOrSkipAsync(() => reports.CompileReportAsync(run, kind)));
        Assert.Contains("Rendered 2 of 2 eligible plots.", plotted, StringComparison.Ordinal);
        Assert.Contains("1 series unavailable", plotted, StringComparison.Ordinal);
        Assert.Contains("Measured voltage (V)", plotted, StringComparison.Ordinal);
        Assert.Contains("Measured current (A)", plotted, StringComparison.Ordinal);
        Assert.DoesNotContain("RESISTANCE-SCALAR", plotted, StringComparison.Ordinal);
        Assert.Contains("ONE-POINT", plotted, StringComparison.Ordinal);

        static string ReadText(byte[] bytes)
        {
            using var pdf = PdfDocument.Open(bytes);
            return PdfTextExtractor.ExtractText(pdf);
        }
    }

    [Fact]
    public void SamplePlotExporter_still_writes_png_when_called_directly()
    {
        using var temp = new TempDataDirectory();
        var run = CreateRun(sampleCount: 4);
        var plotsDir = Path.Combine(temp.Path, "plots");
        var paths = SamplePlotExporter.ExportAllChannels(run, plotsDir);
        Assert.NotEmpty(paths);
        Assert.All(paths, p => Assert.True(File.Exists(p) && new FileInfo(p).Length > 0));
    }

    [Theory]
    [InlineData("test-report.typ")]
    [InlineData("custom-report.typ")]
    [InlineData("status-report.typ")]
    public async Task CompileTemplateAsync_uses_explicit_DataDirectory_template(string templateName)
    {
        using var temp = new TempDataDirectory();
        var reportsDir = Path.Combine(temp.Path, "reports");
        _ = Directory.CreateDirectory(reportsDir);
        File.WriteAllText(
            Path.Combine(reportsDir, templateName),
            """
            #set page(width: 100mm, height: 50mm)
            = Override template
            Run: #sys.inputs.runId
            """);

        var runStore = new FileRunStore(temp.RunsDirectory);
        var run = CreateRun();
        await runStore.SaveAsync(run);

        using var reports = new TypstReportService(
            runStore,
            new AppSettings
            {
                DataDirectory = temp.Path,
                EmbedPlotsInReport = false,
                ReportTemplateName = templateName,
            });
        var pdf = await CompileOrSkipAsync(() => reports.CompileTemplateAsync(run));
        AssertPdfMagic(pdf);

        using var document = PdfDocument.Open(pdf);
        Assert.Contains("Override template", PdfTextExtractor.ExtractText(document), StringComparison.Ordinal);
    }

    [Fact]
    public async Task GenerateReportsAsync_writes_status_and_certification_pdfs()
    {
        using var temp = new TempDataDirectory();
        var runStore = new FileRunStore(temp.RunsDirectory);
        var run = CreateRun();
        await runStore.SaveAsync(run);

        using var reports = new TypstReportService(runStore, new AppSettings { EmbedPlotsInReport = false });
        var artifacts = await CompileOrSkipAsync(() => reports.GenerateReportsAsync(
            run,
            [ReportKinds.Status, ReportKinds.Certification],
            new DutHistoryReport { OperatorSummary = "DUT history OK vs last 1 run(s).", OverallSeverity = DutHistorySeverity.Normal }));

        Assert.Equal(2, artifacts.Count);
        Assert.All(artifacts, a => Assert.True(File.Exists(a.PdfPath)));
        Assert.Contains(artifacts, a => a.Kind == ReportKinds.Status);
        Assert.Contains(artifacts, a => a.Kind == ReportKinds.Certification);
        Assert.Equal(artifacts.First(a => a.Kind == ReportKinds.Status).PdfPath, ReportAttestationService.ResolveWorkingPdfPath(run, ReportKinds.Status));
        Assert.All(artifacts, a => Assert.Equal(ReportArtifactRoles.Working, a.Role));

        var reloaded = await runStore.LoadAsync(run.RunId);
        Assert.Equal(2, reloaded!.Reports.Count);
        Assert.All(reloaded.Reports, a => Assert.True(ReportArtifactRoles.IsWorking(a.Role)));
    }

    [Fact]
    public async Task GenerateReportsAsync_preserves_prior_certification_attestation()
    {
        using var temp = new TempDataDirectory();
        await WriteCertificationTypstAsync(
            temp.Path,
            """
            #set page(width: 120mm, height: 60mm)
            #if sys.inputs.attestationDetail != "" [
              #panic("prior certifier reprinted")
            ]
            #assert(json("run.json").attestations.len() == 0)
            = Unstamped regenerate
            """);
        var runStore = new FileRunStore(temp.RunsDirectory);
        var run = CreateRun();
        await runStore.SaveAsync(run);
        var issued = Path.Combine(runStore.GetRunDirectory(run.RunId), ReportArtifactRoles.DirectoryName,
            "certification.pdf");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(issued)!);
        await File.WriteAllTextAsync(issued, "%PDF-legacy-issued");
        var sidecar = Path.ChangeExtension(issued, ".attestation.json");
        await File.WriteAllTextAsync(sidecar, "{}");
        run.Reports.Add(new RunReportArtifact
        {
            Kind = ReportKinds.Certification,
            Role = ReportArtifactRoles.Issued,
            PdfPath = issued,
        });
        run.Attestations.Add(new ReportAttestation
        {
            Kind = AttestationKind.Presence,
            ReportKind = ReportKinds.Certification,
            DisplayName = "Previous Certifier",
            Serial = "OLD-CARD",
            SidecarPath = sidecar,
        });
        await runStore.SaveAsync(run);

        using var reports = new TypstReportService(
            runStore,
            new AppSettings
            {
                DataDirectory = temp.Path,
                EmbedPlotsInReport = false,
            });
        var artifacts = await CompileOrSkipAsync(() => reports.GenerateReportsAsync(run, [ReportKinds.Certification]));

        _ = Assert.Single(run.Attestations);
        Assert.True(File.Exists(sidecar));
        AssertPdfMagic(await File.ReadAllBytesAsync(artifacts[0].PdfPath));
    }

    [Fact]
    public async Task GenerateReportsAsync_keeps_status_when_restamping_certification()
    {
        using var temp = new TempDataDirectory();
        var runStore = new FileRunStore(temp.RunsDirectory);
        var run = CreateRun();
        await runStore.SaveAsync(run);

        using var reports = new TypstReportService(runStore, new AppSettings { EmbedPlotsInReport = false });
        _ = await CompileOrSkipAsync(() => reports.GenerateReportsAsync(
            run,
            [ReportKinds.Status, ReportKinds.Certification]));
        Assert.Equal(2, run.Reports.Count);
        var statusPath = run.Reports.Single(r => r.Kind == ReportKinds.Status).PdfPath;

        _ = await CompileOrSkipAsync(() => reports.GenerateReportsAsync(run, [ReportKinds.Certification]));

        Assert.Equal(2, run.Reports.Count);
        Assert.Contains(run.Reports, r => r.Kind == ReportKinds.Status && r.PdfPath == statusPath);
        Assert.Contains(run.Reports, r => r.Kind == ReportKinds.Certification);
        Assert.Equal(statusPath, ReportAttestationService.ResolveWorkingPdfPath(run, ReportKinds.Status));
    }

    [Fact]
    public async Task GenerateReportsAsync_keeps_issued_pdf_and_attestation()
    {
        using var temp = new TempDataDirectory();
        var runStore = new FileRunStore(temp.RunsDirectory);
        var run = CreateRun();
        await runStore.SaveAsync(run);

        using var reports = new TypstReportService(runStore, new AppSettings { EmbedPlotsInReport = false });
        _ = await CompileOrSkipAsync(() => reports.GenerateReportsAsync(run, [ReportKinds.Certification]));

        var dir = runStore.GetRunDirectory(run.RunId);
        var workingPath = ReportAttestationService.ResolveWorkingPdfPath(run, ReportKinds.Certification)!;
        var workingBytes = await File.ReadAllBytesAsync(workingPath);
        var issuedDir = Path.Combine(dir, ReportArtifactRoles.DirectoryName);
        _ = Directory.CreateDirectory(issuedDir);
        var issuedPath = Path.Combine(issuedDir, "certification.pdf");
        await File.WriteAllBytesAsync(issuedPath, workingBytes);
        run.Reports.Add(new RunReportArtifact
        {
            Kind = ReportKinds.Certification,
            Title = ReportKinds.Title(ReportKinds.Certification),
            PdfPath = issuedPath,
            GeneratedAt = DateTimeOffset.UtcNow,
            Role = ReportArtifactRoles.Issued,
        });
        var sidecar = Path.ChangeExtension(issuedPath, ".attestation.json");
        await File.WriteAllTextAsync(sidecar, "{}");
        run.Attestations.Add(new ReportAttestation
        {
            Kind = AttestationKind.Presence,
            ReportKind = ReportKinds.Certification,
            DisplayName = "Issued Certifier",
            Serial = "ISSUE-1",
            SidecarPath = sidecar,
        });
        await runStore.SaveAsync(run);

        _ = await CompileOrSkipAsync(() => reports.GenerateReportsAsync(run, [ReportKinds.Certification]));

        _ = Assert.Single(run.Attestations);
        Assert.Equal("Issued Certifier", run.Attestations[0].DisplayName);
        Assert.True(File.Exists(sidecar));
        Assert.True(File.Exists(issuedPath));
        Assert.Equal(workingBytes, await File.ReadAllBytesAsync(issuedPath));
        Assert.True(File.Exists(workingPath));
        Assert.Contains(
            run.Reports,
            r => r.Kind == ReportKinds.Certification && ReportArtifactRoles.IsIssued(r.Role) && r.PdfPath == issuedPath);
        Assert.Contains(
            run.Reports,
            r => r.Kind == ReportKinds.Certification && ReportArtifactRoles.IsWorking(r.Role));
        Assert.Equal(issuedPath, ReportAttestationService.ResolvePdfPath(run, ReportKinds.Certification));
        Assert.NotEqual(workingPath, ReportAttestationService.ResolveWorkingPdfPath(run, ReportKinds.Certification));
    }

    [Fact]
    public async Task GenerateReportsAsync_compileIdentity_does_not_persist_attestation()
    {
        using var temp = new TempDataDirectory();
        await WriteCertificationTypstAsync(
            temp.Path,
            """
            #set page(width: 120mm, height: 60mm)
            #if not sys.inputs.attestationDetail.contains("Jane Certifier") [
              #panic("missing party")
            ]
            #if not sys.inputs.attestationDetail.contains("CARD-1") [
              #panic("missing serial")
            ]
            #if sys.inputs.attestationKind != "contact" [
              #panic("missing transport")
            ]
            = Certified by
            #sys.inputs.attestationDetail
            #sys.inputs.attestationKind
            """);

        var runStore = new FileRunStore(temp.RunsDirectory);
        var run = CreateRun();
        await runStore.SaveAsync(run);
        var overlay = new ReportAttestation
        {
            Kind = string.Empty,
            ReportKind = ReportKinds.Certification,
            DisplayName = "Jane Certifier",
            Serial = "CARD-1",
            Transport = CredentialTransport.Contact,
            CapturedAt = new DateTimeOffset(2026, 9, 18, 12, 0, 0, TimeSpan.Zero),
        };

        using var reports = new TypstReportService(
            runStore,
            new AppSettings
            {
                DataDirectory = temp.Path,
                EmbedPlotsInReport = false,
            });
        var artifacts = await CompileOrSkipAsync(() => reports.GenerateReportsAsync(
            run,
            [ReportKinds.Certification],
            compileIdentity: overlay));

        _ = Assert.Single(artifacts);
        Assert.Empty(run.Attestations);
        Assert.False(File.Exists(Path.Combine(runStore.GetRunDirectory(run.RunId), "certification.attestation.json")));
        AssertPdfMagic(await File.ReadAllBytesAsync(artifacts[0].PdfPath));
    }

    [Fact]
    public async Task CompileReportAsync_does_not_invalidate_or_write()
    {
        using var temp = new TempDataDirectory();
        await WriteCertificationTypstAsync(
            temp.Path,
            """
            #set page(width: 120mm, height: 60mm)
            #if not sys.inputs.attestationDetail.contains("Jane Certifier") [
              #panic("missing overlay party")
            ]
            #if sys.inputs.attestationDetail.contains("Prior") [
              #panic("prior certifier reprinted")
            ]
            #assert(json("run.json").attestations.len() == 0)
            = Overlay only
            """);
        var runStore = new FileRunStore(temp.RunsDirectory);
        var run = CreateRun();
        var dir = runStore.GetRunDirectory(run.RunId);
        _ = Directory.CreateDirectory(dir);
        var pdfPath = Path.Combine(dir, ReportArtifactRoles.DirectoryName, "certification.pdf");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(pdfPath)!);
        var prior = "%PDF-1.4 prior"u8.ToArray();
        await File.WriteAllBytesAsync(pdfPath, prior);
        var sidecar = Path.ChangeExtension(pdfPath, ".attestation.json");
        await File.WriteAllTextAsync(sidecar, "{}");
        run.Reports.Add(new RunReportArtifact
        {
            Kind = ReportKinds.Certification,
            Role = ReportArtifactRoles.Issued,
            PdfPath = pdfPath,
        });
        run.Attestations.Add(new ReportAttestation
        {
            Kind = AttestationKind.Signed,
            ReportKind = ReportKinds.Certification,
            DisplayName = "Prior",
            SidecarPath = sidecar,
        });
        await runStore.SaveAsync(run);

        using var reports = new TypstReportService(
            runStore,
            new AppSettings
            {
                DataDirectory = temp.Path,
                EmbedPlotsInReport = false,
            });
        var overlay = new ReportAttestation
        {
            Kind = AttestationKind.Signed,
            ReportKind = ReportKinds.Certification,
            DisplayName = "Jane Certifier",
            Serial = "CARD-1",
            Transport = CredentialTransport.Contact,
        };
        var bytes = await CompileOrSkipAsync(() => reports.CompileReportAsync(run, ReportKinds.Certification, compileIdentity: overlay));

        AssertPdfMagic(bytes);
        Assert.Equal(prior, await File.ReadAllBytesAsync(pdfPath));
        Assert.True(File.Exists(sidecar));
        _ = Assert.Single(run.Attestations);
        Assert.Equal("Prior", run.Attestations[0].DisplayName);
    }

    [Fact]
    public async Task CompileReportAsync_without_overlay_omits_prior_attestation()
    {
        using var temp = new TempDataDirectory();
        await WriteCertificationTypstAsync(
            temp.Path,
            """
            #set page(width: 120mm, height: 60mm)
            #if sys.inputs.attestationDetail != "" [
              #panic("prior certifier reprinted")
            ]
            #assert(json("run.json").attestations.len() == 0)
            = No overlay
            """);
        var runStore = new FileRunStore(temp.RunsDirectory);
        var run = CreateRun();
        await runStore.SaveAsync(run);
        run.Attestations.Add(new ReportAttestation
        {
            Kind = AttestationKind.Presence,
            ReportKind = ReportKinds.Certification,
            DisplayName = "Previous Certifier",
            Serial = "OLD-CARD",
        });

        using var reports = new TypstReportService(
            runStore,
            new AppSettings
            {
                DataDirectory = temp.Path,
                EmbedPlotsInReport = false,
            });
        var bytes = await CompileOrSkipAsync(() => reports.CompileReportAsync(run, ReportKinds.Certification));

        AssertPdfMagic(bytes);
        _ = Assert.Single(run.Attestations);
    }

    [Theory]
    [InlineData("missing-report.typ")]
    [InlineData("status-report.typ")]
    [InlineData("../test-report.typ")]
    public async Task CompileTemplateAsync_missing_requested_template_fails_without_alias(string templateName)
    {
        using var temp = new TempDataDirectory();
        using var reports = new TypstReportService(new FileRunStore(temp.RunsDirectory),
            new AppSettings { ReportTemplateName = templateName });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => reports.CompileTemplateAsync(CreateRun()));

        Assert.Contains(templateName, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(3, false)]
    [InlineData(SchemaVersions.TestRunRecord + 1, false)]
    [InlineData(4, true)]
    public async Task GenerateReportsAsync_rejected_run_preserves_pdf_and_attestation(int version, bool readOnly)
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = CreateRun();
        await store.SaveAsync(run);
        var dir = store.GetRunDirectory(run.RunId);
        var pdfPath = Path.Combine(dir, "status.pdf");
        var sidecarPath = Path.Combine(dir, "status.attestation.json");
        var priorPdf = "%PDF-1.4 frozen"u8.ToArray();
        await File.WriteAllBytesAsync(pdfPath, priorPdf);
        await File.WriteAllTextAsync(sidecarPath, "frozen attestation");
        run.Attestations.Add(new ReportAttestation { ReportKind = ReportKinds.Status, SidecarPath = sidecarPath });
        var priorJson = await File.ReadAllBytesAsync(Path.Combine(dir, "run.json"));
        run.SchemaVersion = version;
        run.IsSchemaReadOnly = readOnly;
        using var reports = new TypstReportService(store, new AppSettings());

        _ = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => reports.GenerateReportsAsync(run, [ReportKinds.Status]));

        Assert.Equal(priorPdf, await File.ReadAllBytesAsync(pdfPath));
        Assert.Equal("frozen attestation", await File.ReadAllTextAsync(sidecarPath));
        Assert.Equal(priorJson, await File.ReadAllBytesAsync(Path.Combine(dir, "run.json")));
        _ = Assert.Single(run.Attestations);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(SchemaVersions.TestRunRecord + 1)]
    public async Task GenerateReportsAsync_current_candidate_cannot_mutate_blocked_destination(int storedVersion)
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = CreateRun();
        var dir = store.GetRunDirectory(run.RunId);
        _ = Directory.CreateDirectory(dir);
        var json = "{\"schemaVersion\":" + storedVersion + "}";
        await File.WriteAllTextAsync(Path.Combine(dir, "run.json"), json);
        var pdfPath = Path.Combine(dir, "status.pdf");
        await File.WriteAllTextAsync(pdfPath, "frozen PDF");
        using var reports = new TypstReportService(store, new AppSettings());

        _ = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => reports.GeneratePdfAsync(run));

        Assert.Equal(json, await File.ReadAllTextAsync(Path.Combine(dir, "run.json")));
        Assert.Equal("frozen PDF", await File.ReadAllTextAsync(pdfPath));
        Assert.Empty(run.Reports);
    }


    [Theory]
    [InlineData("{\"schemaVersion\":3}", "unsupported")]
    [InlineData("{\"schemaVersion\":999}", "future")]
    [InlineData("{invalid", "corrupt")]
    [InlineData("{\"schemaVersion\":5,\"samples\":{}}", "corrupt")]
    public async Task Sole_blocked_backup_prevents_report_and_attestation_mutation(string backup, string failure)
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = CreateRun();
        var dir = store.GetRunDirectory(run.RunId);
        var path = Path.Combine(dir, "run.json");
        await File.WriteAllTextAsync(path + ".bak", backup);
        var before = await File.ReadAllBytesAsync(path + ".bak");
        var pdf = Path.Combine(dir, "status.pdf");
        var sidecar = Path.Combine(dir, "status.attestation.json");
        await File.WriteAllTextAsync(pdf, "frozen PDF");
        await File.WriteAllTextAsync(sidecar, "frozen stamp");
        run.Attestations.Add(new ReportAttestation { ReportKind = ReportKinds.Status, SidecarPath = sidecar });
        using var reports = new TypstReportService(store, new AppSettings());
        if (failure == "future")
            _ = await Assert.ThrowsAsync<SchemaReadOnlyException>(() => reports.GeneratePdfAsync(run));
        else if (failure == "unsupported")
            _ = await Assert.ThrowsAsync<UnsupportedDocumentSchemaException>(() => reports.GeneratePdfAsync(run));
        else
            _ = await Assert.ThrowsAnyAsync<JsonException>(() => reports.GeneratePdfAsync(run));
        Assert.False(File.Exists(path));
        Assert.Equal(before, await File.ReadAllBytesAsync(path + ".bak"));
        Assert.Equal("frozen PDF", await File.ReadAllTextAsync(pdf));
        Assert.Equal("frozen stamp", await File.ReadAllTextAsync(sidecar));
        _ = Assert.Single(run.Attestations);
        Assert.Empty(run.Reports);
        if (failure == "future")
            _ = Assert.Throws<SchemaReadOnlyException>(() => ReportEvidenceWriteGuard.RequireReportWritable(run, dir));
        else if (failure == "unsupported")
            _ = Assert.Throws<UnsupportedDocumentSchemaException>(() => ReportEvidenceWriteGuard.RequireReportWritable(run, dir));
        else
            _ = Assert.ThrowsAny<JsonException>(() => ReportEvidenceWriteGuard.RequireReportWritable(run, dir));
        _ = Assert.Single(run.Attestations);
        Assert.Equal("frozen stamp", await File.ReadAllTextAsync(sidecar));
    }

    [Fact]
    public async Task GenerateReportsAsync_preserves_nonworking_roles_for_generated_kind()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = CreateRun();
        var review = new RunReportArtifact
        {
            Kind = ReportKinds.Status,
            Role = "review",
            PdfPath = Path.Combine(store.GetRunDirectory(run.RunId), "review.pdf"),
        };
        await File.WriteAllTextAsync(review.PdfPath, "review artifact");
        run.Reports.Add(review);
        await store.SaveAsync(run);
        using var reports = new TypstReportService(store, new AppSettings { EmbedPlotsInReport = false });

        _ = await CompileOrSkipAsync(() => reports.GeneratePdfAsync(run));

        var preserved = Assert.Single(run.Reports, r => r.PdfPath == review.PdfPath && r.Role == review.Role);
        Assert.Equal(JsonSerializer.Serialize(review), JsonSerializer.Serialize(preserved));
        _ = Assert.Single(run.Reports, r => ReportArtifactRoles.IsWorking(r.Role));
        Assert.Equal("review artifact", await File.ReadAllTextAsync(review.PdfPath));
    }

    [Fact]
    public async Task Suite_report_lists_every_child_variance()
    {
        using var temp = new TempDataDirectory();
        var first = CreateRun();
        var second = CreateRun();
        first.RunId = "first";
        second.RunId = "second";
        first.StationHealth = new StationHealthUse("rack", "check", "prior", StationHealthSources.Recalled,
            first.StartedAt.AddDays(-2), first.StartedAt.AddDays(-1), false, "Tech", first.StartedAt, "QA-123");
        second.StationHealth = first.StationHealth with { Reason = "QA-456" };
        var suite = new SuiteRunRecord
        {
            SuiteRunId = "suite",
            PlanRuns = [first, second],
            Result = RunResult.Passed,
        };
        using var reports = new TypstReportService(new FileRunStore(temp.RunsDirectory), new AppSettings { EmbedPlotsInReport = false });
        var bytes = await CompileOrSkipAsync(async () => await File.ReadAllBytesAsync(await reports.GenerateSuitePdfAsync(suite)));
        using var pdf = PdfDocument.Open(bytes);
        var text = PdfTextExtractor.ExtractText(pdf);
        Assert.Contains("QA-123", text, StringComparison.Ordinal);
        Assert.Contains("QA-456", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GenerateSuitePdfAsync_readonly_future_child_reports_child_schema_and_preserves_pdf()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var suite = new SuiteRunRecord
        {
            SchemaVersion = SchemaVersions.SuiteRunRecord,
            SuiteRunId = "blocked-suite",
            IsSchemaReadOnly = true,
            PlanRuns =
            [
                new TestRunRecord
                {
                    SchemaVersion = SchemaVersions.TestRunRecord + 1,
                    StoredSchemaVersion = SchemaVersions.TestRunRecord + 1,
                    RunId = "future-child",
                    IsSchemaReadOnly = true,
                    AppVersion = "future-writer",
                },
            ],
        };
        var dir = store.GetRunDirectory(suite.SuiteRunId);
        _ = Directory.CreateDirectory(dir);
        var pdf = Path.Combine(dir, "status.pdf");
        await File.WriteAllTextAsync(pdf, "frozen suite PDF");
        using var reports = new TypstReportService(store, new AppSettings());

        var error = await Assert.ThrowsAsync<SchemaReadOnlyException>(() => reports.GenerateSuitePdfAsync(suite));

        Assert.Equal(SchemaDocumentTypes.TestRunRecord, error.Status.DocumentType);
        Assert.Equal(SchemaVersions.TestRunRecord + 1, error.Status.StoredVersion);
        Assert.Contains("future-writer", error.Message, StringComparison.Ordinal);
        Assert.Equal("frozen suite PDF", await File.ReadAllTextAsync(pdf));
        Assert.Null(suite.ReportPdfPath);
        Assert.False(File.Exists(Path.Combine(dir, "run.json")));
    }

    [Fact]
    public void Artifact_paths_require_matching_kind_and_role_and_ownership()
    {
        var run = CreateRun();
        run.Reports =
        [
            new RunReportArtifact { Kind = ReportKinds.Status, Role = ReportArtifactRoles.Working, PdfPath = "status.pdf" },
            new RunReportArtifact { Kind = ReportKinds.Status, Role = ReportArtifactRoles.Issued, PdfPath = "issued/status.pdf" },
        ];

        Assert.Null(ReportAttestationService.ResolveWorkingPdfPath(run, ReportKinds.Certification));
        Assert.Null(ReportAttestationService.ResolveWorkingPdfPath(run, "custom"));
        Assert.True(ReportAttestationService.RunOwnsPdf(run, "status.pdf"));
        Assert.True(ReportAttestationService.RunOwnsPdf(run, "issued/status.pdf"));
        Assert.False(ReportAttestationService.RunOwnsPdf(run, "unlisted.pdf"));
        _ = Assert.Throws<InvalidOperationException>(() => ReportAttestationService.KindForPdf(run, "unlisted.pdf"));
        Assert.Equal("issued/status.pdf", ReportAttestationService.ResolvePrintOrExportPdfPath(run, "status.pdf"));
    }

    private static Task WriteCertificationTypstAsync(string dataDirectory, string body)
    {
        var reportsDir = Path.Combine(dataDirectory, "reports");
        _ = Directory.CreateDirectory(reportsDir);
        return File.WriteAllTextAsync(Path.Combine(reportsDir, "certification-report.typ"), body);
    }

    private static TestRunRecord CreateRun(int sampleCount = 1)
    {
        var samples = Enumerable.Range(0, sampleCount)
            .Select(i => new StoredSample
            {
                Channel = "VDC",
                StepPath = "Sample Hardware Suite/Voltage Sweep/Acquire VDC",
                Timestamp = DateTimeOffset.UtcNow.AddMilliseconds(i),
                Value = 1.0 + (i * 0.1),
            })
            .ToList();

        return new TestRunRecord
        {
            SchemaVersion = SchemaVersions.TestRunRecord,
            RunId = Guid.NewGuid().ToString("N"),
            PlanId = "sample",
            PlanName = "Sample",
            DutSerial = "DUT-1",
            StartedAt = DateTimeOffset.UtcNow,
            CompletedAt = DateTimeOffset.UtcNow,
            Result = RunResult.Passed,
            Samples = samples,
        };
    }

    private static async Task<T> CompileOrSkipAsync<T>(Func<Task<T>> action)
    {
        try
        {
            return await action();
        }
        catch (DllNotFoundException ex)
        {
            throw new InvalidOperationException(
                "Typst native library was not restored for the selected runtime identifier.",
                ex);
        }
    }

    private static void AssertPdfMagic(byte[] bytes)
    {
        Assert.True(bytes.Length > 100);
        Assert.Equal((byte)'%', bytes[0]);
        Assert.Equal((byte)'P', bytes[1]);
        Assert.Equal((byte)'D', bytes[2]);
        Assert.Equal((byte)'F', bytes[3]);
    }
}
