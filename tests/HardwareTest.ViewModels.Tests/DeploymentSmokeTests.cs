using System.Text.Json;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.Deployment;
using HardwareTest.Features.Results;
using HardwareTest.Features.RunTest;
using HardwareTest.OpenTap.Host;
using HardwareTest.ViewModels.Tests.Fakes;
using MiPdf;
using MiPdf.Text;
using Xunit;

namespace HardwareTest.ViewModels.Tests;

public sealed class DeploymentSmokeTests : IDisposable
{
    private const string Id = "smoke-fixture-06";
    private readonly DirectoryInfo _app = Directory.CreateTempSubdirectory("smoke-app-");
    private string Programs => Path.Combine(_app.FullName, "Programs");

    [Fact]
    public void Nested_health_resolves_by_id_and_accepts_no_serial()
    {
        var plan = WriteProgram("""{"programKind":"stationHealth","requireOperator":true}""");
        var program = DeploymentSmokeCommand.ResolveInstalledProgram(_app.FullName, plan);
        Assert.Equal(Id, program.Id);
        Assert.True(program.Requirements.RequireOperator);
        Assert.False(program.Requirements.RequireSerial);
        var identity = DeploymentSmokeCommand.ConfirmSmokeSession(program, new StationSmoke { DutSerial = "" });
        Assert.Empty(identity.Serial);
    }

    [Theory]
    [InlineData("""{"requirePartNumber":true,"requireRevision":true,"requireOperator":true}""")]
    [InlineData("""{"requiredFields":["serial","partNumber","revision","operator"]}""")]
    public void Smoke_uses_operator_confirmation_for_built_in_and_custom_requirements(string fields)
    {
        var plan = WriteProgram(fields[..^1] + """
            ,"dutFamily":"assembly","sessionFields":[{"id":"lot","label":"Lot","kind":"number","required":true}]}
            """);
        var program = DeploymentSmokeCommand.ResolveInstalledProgram(_app.FullName, plan);
        var smoke = JsonSerializer.Deserialize("""
            {"dutSerial":" S1 ","dutPartNumber":" P1 ","dutRevision":" B ","sessionFields":{"lot":"42"}}
            """, StationDeploymentJson.Default.StationSmoke)!;
        var identity = DeploymentSmokeCommand.ConfirmSmokeSession(program, smoke);
        Assert.Equal("S1", identity.Serial);
        Assert.Equal("P1", identity.PartNumber);
        Assert.Equal("B", identity.Revision);
        Assert.Equal("assembly", identity.Family);
        Assert.Equal(42, identity.SessionFields["lot"].GetDecimal());

        foreach (var invalid in new[]
        {
            smoke with { DutSerial = "" },
            smoke with { DutPartNumber = null },
            smoke with { DutRevision = " " },
            smoke with { SessionFields = [] },
            smoke with { SessionFields = new() { ["lot"] = "abc" } },
        })
        {
            var session = new OperatorSession();
            Assert.False(session.TryConfirm(program.Requirements, invalid.DutSerial, invalid.DutPartNumber,
                invalid.DutRevision, "Test", program.DutFamily, invalid.SessionFields, out var expected, out _));
            var error = Assert.Throws<InvalidDataException>(() => DeploymentSmokeCommand.ConfirmSmokeSession(program, invalid));
            Assert.Equal(expected, error.Message);
        }
    }

    [Fact]
    public void Required_scanner_values_use_the_same_suffix_handling_as_operator()
    {
        var plan = WriteProgram("""{"requiredFields":["serial","partNumber","revision"]}""");
        var program = DeploymentSmokeCommand.ResolveInstalledProgram(_app.FullName, plan);
        var smoke = JsonSerializer.Deserialize("""
            {"dutSerial":"S06\u0000\r\n","dutPartNumber":"P06\u0000","dutRevision":"B\u0000"}
            """, StationDeploymentJson.Default.StationSmoke)!;
        var dut = DeploymentSmokeCommand.ConfirmSmokeSession(program, smoke);
        Assert.Equal(OperatorSessionPanelViewModel.NormalizeScan(smoke.DutSerial), dut.Serial);
        Assert.Equal(OperatorSessionPanelViewModel.NormalizeScan(smoke.DutPartNumber!), dut.PartNumber);
        Assert.Equal(OperatorSessionPanelViewModel.NormalizeScan(smoke.DutRevision!), dut.Revision);
        Assert.Empty(OperatorSessionPanelViewModel.NormalizeScan("\0"));
        _ = Assert.Throws<InvalidDataException>(() => DeploymentSmokeCommand.ConfirmSmokeSession(program, smoke with { DutSerial = "\0" }));
        _ = Assert.Throws<InvalidDataException>(() => DeploymentSmokeCommand.ConfirmSmokeSession(program, smoke with { DutPartNumber = "\0" }));
        _ = Assert.Throws<InvalidDataException>(() => DeploymentSmokeCommand.ConfirmSmokeSession(program, smoke with { DutRevision = "\0" }));
    }

    [Fact]
    public void A_path_is_insufficient_when_the_catalog_entry_is_missing_shadowed_or_stale()
    {
        var plan = WriteProgram("{}");
        var loose = Path.Combine(Programs, Id + ".TapPlan");
        File.Copy(plan, loose);
        _ = Assert.Throws<InvalidDataException>(() => DeploymentSmokeCommand.ResolveInstalledProgram(_app.FullName, plan));
        File.Delete(loose);
        File.AppendAllText(plan, " ");
        _ = Assert.Throws<InvalidOperationException>(() => DeploymentSmokeCommand.ResolveInstalledProgram(_app.FullName, plan));
        File.Delete(Path.Combine(Path.GetDirectoryName(plan)!, BenchProgramHandoff.ReceiptFileName));
        _ = Assert.Throws<InvalidDataException>(() => DeploymentSmokeCommand.ResolveInstalledProgram(_app.FullName, plan));
        File.Copy(plan, loose);
        _ = Assert.Throws<InvalidDataException>(() => DeploymentSmokeCommand.ResolveInstalledProgram(_app.FullName, plan));
        File.WriteAllText(Path.ChangeExtension(loose, ".program.json"), "{}");
        Assert.Equal(loose, DeploymentSmokeCommand.ResolveInstalledProgram(_app.FullName, loose).Path);
    }

    [Fact]
    public void Factory_ids_and_unreadable_sidecars_cannot_fall_back_to_defaults()
    {
        var plan = WriteProgram("invalid");
        _ = Assert.Throws<InvalidDataException>(() => DeploymentSmokeCommand.ResolveInstalledProgram(_app.FullName, plan));
        var builtIn = Path.Combine(Programs, "sample.TapPlan");
        File.Copy(plan, builtIn);
        _ = Assert.Throws<InvalidOperationException>(() => DeploymentSmokeCommand.ResolveInstalledProgram(_app.FullName, builtIn));
    }

    [Fact]
    public void Smoke_matches_the_plot_capability_to_the_program()
    {
        const string sidecar = """{"reportPlotPolicy":{"typedCap":8}}""";
        var plan = WriteProgram(sidecar);
        _ = Assert.Throws<InvalidDataException>(() => DeploymentSmokeCommand.ResolveInstalledProgram(_app.FullName, plan));
        plan = WriteProgram(sidecar, "report-plots-v1");
        Assert.Equal(8, DeploymentSmokeCommand.ResolveInstalledProgram(_app.FullName, plan).ReportPlotPolicy?.TypedCap);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Smoke_record_keeps_the_admission_and_plot_policy_on_worker_loss(bool scripted, bool mapped)
    {
        var path = WriteProgram("""{"reportPlotPolicy":{"typedCap":8,"logFrequency":true}}""", "report-plots-v1");
        var program = DeploymentSmokeCommand.ResolveInstalledProgram(_app.FullName, path);
        var identity = new OpenTapProgramArtifactIdentity(program.PlanSha256!, program.SidecarSha256);
        var selection = new RunSelectionEvidence(identity.PlanSha256, identity.ProgramSidecarSha256!,
            new string('a', 64), "", RunExecutionScopes.FullSuite, null, null, true);
        var loss = new WorkerLossDiagnostics
        {
            RunId = "interrupted",
            Generation = 1,
            Attempt = 1,
            Version = WorkerLossDiagnostics.CurrentVersion,
            MissingTerminalSummary = true,
            SawTerminalProgress = false,
            ReceivedFrames = 0,
            ReceivedSamples = 0,
            LimitReached = false,
            SpoolFailed = false,
            ProjectionFailed = false,
            Truncated = false,
            Frames = [],
        };
        var summary = new OpenTapRunSummary
        {
            RunId = loss.RunId,
            PlanName = "Smoke",
            Result = RunResult.Cancelled,
            WorkerLoss = loss,
            StartedAt = DateTimeOffset.UnixEpoch,
            CompletedAt = DateTimeOffset.UnixEpoch.AddSeconds(1),
            Selection = selection,
            Simulation = scripted ? new("native-gpib", new string('b', 64), "training") : null,
        };
        var settings = new AppSettings { DataDirectory = _app.FullName, ReportTypedPlotCap = 2 };
        var smoke = new StationSmoke { UseApprovedNativeGpibSimulation = scripted };
        if (mapped)
            settings.NativeGpibSimulation = new() { Version = 2, Scenarios = [new(program.Id, "training", summary.Simulation!.Digest)] };
        var receipt = await DeploymentSmokeCommand.SaveAsync(program, identity, new DutIdentity("fixture"),
            summary, settings, settings, smoke, default);
        Assert.Equal(mapped ? new StationScenario(program.Id, "training", summary.Simulation!.Digest) : null, receipt.Simulation);
        Assert.Empty(receipt.Reports);
        var store = new FileRunStore(RunSimulationEvidence.RunsDirectory(_app.FullName, scripted), scripted);
        var saved = Assert.IsType<TestRunRecord>(await store.LoadAsync(loss.RunId));
        Assert.True(saved.HasWorkerLoss);
        Assert.Empty(saved.Reports);
        Assert.Equal(selection, saved.Selection);
        Assert.Equal(summary.Simulation, saved.Simulation);
        Assert.Equal(new ReportPlotPolicy(true, 2, true, false), saved.InitialPlotPolicy);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Smoke_keeps_a_skipped_result_out_of_certification_and_evaluated_counts(bool scripted, bool mapped)
    {
        var path = WriteProgram("{}");
        var program = DeploymentSmokeCommand.ResolveInstalledProgram(_app.FullName, path);
        var identity = new OpenTapProgramArtifactIdentity(program.PlanSha256!, program.SidecarSha256);
        var summary = new OpenTapRunSummary
        {
            RunId = "skipped",
            PlanName = "Smoke",
            Result = RunResult.Skipped,
            StartedAt = DateTimeOffset.UnixEpoch,
            CompletedAt = DateTimeOffset.UnixEpoch.AddSeconds(1),
            Selection = new(identity.PlanSha256, identity.ProgramSidecarSha256!, new string('a', 64), "",
                RunExecutionScopes.FullSuite, null, null, true),
            Simulation = scripted ? new("native-gpib", new string('b', 64), "training") : null,
            Samples = [new() { MetricKey = "12.4", RowVerdict = "Skipped", SkipReason = "No fixture", Value = double.NaN }],
        };
        var settings = new AppSettings { DataDirectory = _app.FullName };
        var smoke = new StationSmoke { UseApprovedNativeGpibSimulation = scripted, Reports = [ReportKinds.Certification] };
        if (mapped)
            settings.NativeGpibSimulation = new() { Version = 2, Scenarios = [new(program.Id, "training", summary.Simulation!.Digest)] };
        var receipt = await DeploymentSmokeCommand.SaveAsync(program, identity, new DutIdentity("fixture"),
            summary, settings, settings, smoke, default);
        Assert.Equal(mapped ? new StationScenario(program.Id, "training", summary.Simulation!.Digest) : null, receipt.Simulation);
        Assert.Equal("Skipped", receipt.Result);
        Assert.Equal(1, receipt.Samples);
        Assert.Equal(0, receipt.EvaluatedRows);
        var store = new FileRunStore(RunSimulationEvidence.RunsDirectory(_app.FullName, scripted), scripted);
        var saved = Assert.IsType<TestRunRecord>(await store.LoadAsync(summary.RunId));
        Assert.Equal(ReportKinds.Status, Assert.Single(saved.Reports).Kind);
        Assert.Equal(summary.Selection, saved.Selection);
        Assert.Equal(summary.Simulation, saved.Simulation);
        Assert.Equal("No fixture", Assert.Single(saved.Samples).SkipReason);
        if (scripted)
        {
            var build = Core.Diagnostics.BuildInfo.FromAssembly(typeof(RunTestViewModel).Assembly);
            Assert.Equal(build.InformationalVersion, saved.AppVersion);
            Assert.Equal(build.CommitSha, saved.AppCommitSha);
        }
    }

    [Theory]
    [InlineData(RunResult.Error)]
    [InlineData(RunResult.Cancelled)]
    public async Task Smoke_keeps_a_skipped_row_separate_from_evaluated_and_blank_verdicts(RunResult result)
    {
        var program = DeploymentSmokeCommand.ResolveInstalledProgram(_app.FullName, WriteProgram("{}"));
        var identity = new OpenTapProgramArtifactIdentity(program.PlanSha256!, program.SidecarSha256);
        var summary = new OpenTapRunSummary
        {
            RunId = "mixed",
            PlanName = "Smoke",
            Result = result,
            StartedAt = DateTimeOffset.UnixEpoch,
            CompletedAt = DateTimeOffset.UnixEpoch.AddSeconds(1),
            Samples =
            [
                new() { MetricKey = "12.4", RowVerdict = " N/A ", SkipReason = "No fixture", Value = double.NaN },
                new() { MetricKey = "12.5", RowVerdict = result.ToString(), Value = 1 },
                new() { MetricKey = "blank-row", RowVerdict = "  " },
                new() { MetricKey = "empty-row", RowVerdict = "" },
                new() { MetricKey = "raw-row" },
            ],
        };
        // Raw readings may still appear in plot captions. Check only the observation table.
        var settings = new AppSettings { DataDirectory = _app.FullName, EmbedPlotsInReport = false };
        var smoke = new StationSmoke { Reports = [ReportKinds.Status] };
        var receipt = await DeploymentSmokeCommand.SaveAsync(program, identity, new DutIdentity("fixture"),
            summary, settings, settings, smoke, default);
        Assert.Equal(result.ToString(), receipt.Result);
        Assert.Equal(5, receipt.Samples);
        Assert.Equal(1, receipt.EvaluatedRows);

        var store = new FileRunStore(RunSimulationEvidence.RunsDirectory(_app.FullName, false), scriptedRuns: false);
        var vm = new ResultsViewModel(store, new FakeReportService());
        await vm.OpenRunByIdAsync(summary.RunId);
        Assert.Equal(result, vm.OpenedRun?.Result);
        Assert.Contains("1 evaluated. 1 skipped.", vm.EvaluatedSummary);
        Assert.Equal(2, vm.EvaluatedRows.Count);
        Assert.Equal("No fixture", Assert.Single(vm.EvaluatedRows, row => row.IsSkipped).Reason);
        Assert.Equal(result.ToString(), Assert.Single(vm.EvaluatedRows, row => !row.IsSkipped).Verdict);

        using var pdf = PdfDocument.Open(File.ReadAllBytes(Path.Combine(_app.FullName, Assert.Single(receipt.Reports))));
        var text = PdfTextExtractor.ExtractText(pdf).Replace("\u200b", "").Replace("\u00ad", "");
        Assert.Contains("1 evaluated rows / 1 steps marked N/A (Skipped)", text);
        Assert.Contains("N/A (Skipped) · No fixture", text);
        Assert.Contains("12.5", text);
        Assert.DoesNotContain("blank-row", text);
        Assert.DoesNotContain("empty-row", text);
    }

    private string WriteProgram(string sidecar, string capability = "")
    {
        var folder = Directory.CreateDirectory(Path.Combine(Programs, Id, "nested")).FullName;
        var plan = Path.Combine(folder, Id + ".TapPlan");
        var settings = Path.ChangeExtension(plan, ".program.json");
        File.WriteAllText(plan, "<TestPlan/>");
        File.WriteAllText(settings, sidecar);
        var receipt = new BenchProgramReceipt
        {
            PlanId = Id,
            ExportId = "smoke-test",
            RequiredOperatorCapability = capability,
            ExportedAt = DateTimeOffset.UtcNow,
            PlanSha256 = BenchProgramHandoff.Hash(File.ReadAllBytes(plan)),
            SidecarSha256 = BenchProgramHandoff.Hash(File.ReadAllBytes(settings)),
        };
        File.WriteAllText(Path.Combine(folder, BenchProgramHandoff.ReceiptFileName),
            JsonSerializer.Serialize(receipt, BenchHandoffJsonContext.Default.BenchProgramReceipt));
        return plan;
    }

    public void Dispose() => _app.Delete(recursive: true);
}
