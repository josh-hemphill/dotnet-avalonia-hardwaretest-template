using System.Security.Cryptography;
using System.Text.Json.Nodes;
using HardwareTest.Authoring;
using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Host.Worker;

internal static partial class ProcedureVerification
{
    private const string MeasuredLadder = "diff-response.capture.ladder.measured";
    private const string CurveScore = "diff-response.curveScore";
    private const string ReportKind = "ladder";
    private const string ReportEntry = "reports/ladder.typ";
    private const string ReportLibrary = "lib/fixture/ladder.typ";

    public static async Task VerifyProductAsync(string installedStation, string smokeRun, bool edited)
    {
        var app = Path.GetFullPath(Path.Combine(installedStation, "app"));
        var source = Path.Combine(app, "Programs", ProcedurePlan.PlanId);
        var workerPath = Path.Combine(app, OperatingSystem.IsWindows() ? "HardwareTest.OpenTap.Worker.exe" : "HardwareTest.OpenTap.Worker");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        var scratch = Directory.CreateTempSubdirectory("hardwaretest-product-");
        try
        {
            var plugin = Path.Combine("plugins", "AdvancedProcedure");
            var localizedPlugin = Path.Combine(scratch.FullName, plugin);
            CopyTree(Path.Combine(installedStation, "data", plugin), localizedPlugin);
            var settings = new AppSettings
            {
                DataDirectory = scratch.FullName,
                UseMockVisa = true,
                CrashEnabled = false,
                OpenTapPluginDirectories = [localizedPlugin]
            };
            // Match the deployed smoke client. The worker independently reloads the
            // protected policy and rejects a missing or stale station identity.
            var installedOperator = MachineSigningPolicyProjection.OperatorExecutablePath(app);
            MachineSigningPolicyProjection.Apply(settings,
                HardwareTest.MachinePolicy.MachinePolicyLoader.TryLoadForExecutable(installedOperator));
            await VerifyProductReportAsync(source, smokeRun, settings, edited, token);
            if (edited) return;

            var working = scratch.CreateSubdirectory("program").FullName;
            var tables = Path.Combine("tables", ProcedurePlan.PlanId);
            _ = Directory.CreateDirectory(Path.Combine(working, tables));
            var plan = Path.Combine(working, ProcedurePlan.PlanName);
            File.Copy(Path.Combine(source, ProcedurePlan.PlanName), plan);
            File.Copy(Path.Combine(source, "advanced-procedure.program.json"), Path.Combine(working, "advanced-procedure.program.json"));
            // Fixture prompts use the same image and relative path as the installed plan.
            _ = Directory.CreateDirectory(Path.Combine(working, "prompts"));
            File.Copy(Path.Combine(source, "prompts", "fixture-handoffs.png"), Path.Combine(working, "prompts", "fixture-handoffs.png"));
            var stationPath = Path.Combine(working, tables, "station.json");
            var testsPath = Path.Combine(working, tables, "tests.json");
            var station = JsonNode.Parse(File.ReadAllText(Path.Combine(source, tables, "station.json")))!;
            var tests = JsonNode.Parse(File.ReadAllText(Path.Combine(source, tables, "tests.json")))!;
            var leak = Row(station, "routes", "rail-logic-leak");
            var clock = Row(station, "routes", "dut-clock-lo");
            var leakNominal = leak["nominal"]!.GetValue<double>();
            var clockNominal = clock["nominal"]!.GetValue<double>();
            File.WriteAllText(stationPath, station.ToJsonString());
            File.WriteAllText(testsPath, tests.ToJsonString());

            using var worker = new OpenTapWorkerClient(settings, executablePath: workerPath);
            await worker.LoadPlanAsync(plan, token);
            await worker.ApplyStationAndDutAsync(new StationProfile(new Dictionary<string, string>()),
                new DutIdentity("EXAMPLE-01", null, null, "demo"), token);

            leak["nominal"] = 0.5;
            File.WriteAllText(stationPath, station.ToJsonString());
            await CheckGateAsync("rail-logic.groundLeak", 0);
            leak["nominal"] = leakNominal;
            clock["nominal"] = 0.6;
            File.WriteAllText(stationPath, station.ToJsonString());
            await CheckGateAsync("dut-clock.low", 2);
            clock["nominal"] = clockNominal;
            File.WriteAllText(stationPath, station.ToJsonString());

            var recovered = await RespondAsync(worker, [], false, token);
            Check(recovered.Result == RunResult.Passed && VerifyLadder(recovered) && HasFixtureReset(recovered),
                "The product did not pass with valid ladder evidence after restoring the station table.");

            var test = Row(tests, "cases", "diff-response");
            var score = Row(test, "criteria", "curveScore");
            score["low"] = recovered.Samples.Single(sample => sample.MetricKey == CurveScore).Value + 0.001;
            File.WriteAllText(testsPath, tests.ToJsonString());
            var aggregate = await RespondAsync(worker, [], false, token);
            Check(aggregate.Result == RunResult.Failed && VerifyLadder(aggregate)
                && aggregate.Samples.Single(sample => sample.MetricKey == CurveScore).RowVerdict == "Fail",
                "An aggregate-only failure changed the product's point verdicts.");

            Console.WriteLine("Product station gate, DUT gate, recovery and aggregate-only failure verified.");

            async Task CheckGateAsync(string metric, int handoffs)
            {
                var failed = await RespondAsync(worker, [], false, token);
                Check(failed.Result == RunResult.Failed
                    && failed.Samples.Any(row => row.MetricKey == metric && row.RowVerdict == "Fail")
                    && failed.Samples.All(row => row.MetricKey != MeasuredLadder)
                    && failed.Steps.All(step => !step.StepPath.EndsWith("/Measure settled unloaded and loaded ladder", StringComparison.Ordinal))
                    && !failed.Events.Any(mark => mark.Name == "case.route" && mark.Label?.StartsWith("diff-response", StringComparison.Ordinal) == true)
                    && failed.Events.Count(mark => mark.Name == "fixture.handoff") == handoffs
                    && HasFixtureReset(failed), $"The product prerequisite {metric} did not gate and reset.");
            }
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
    }

    public static void VerifyAuthoringEdit(string workspace, string home)
    {
        var preferences = new AuthoringPreferencesStore(Path.Combine(workspace, ".authoring", "validation-preferences.json"));
        preferences.Current.OpenTapHomeOverride = Path.GetFullPath(home);
        var model = new AuthoringWorkspaceViewModel(preferences: preferences);
        model.Open(workspace);
        var original = model.SelectedProgram ?? throw new InvalidDataException("The product workspace has no selectable plan.");
        var editor = model.OpenProcedureEditor();
        Check(editor.CanEdit, $"The product procedure profile is unavailable: {editor.InspectionReason}");
        var steps = editor.Steps().Select(step => step.Id).ToArray();
        var file = editor.Items(true, "").Single(item => item.Id == $"file/tables/{ProcedurePlan.PlanId}/tests.json");
        var criterion = editor.Items(true, "referenceDelta")
            .Single(item => item.Id.EndsWith("/cases/diff-response/criteria/referenceDelta", StringComparison.Ordinal));
        var dataPath = Path.Combine(workspace, "plans", "tables", ProcedurePlan.PlanId, "tests.json");
        var priorHash = SHA256.HashData(File.ReadAllBytes(dataPath));
        editor.SetFields(file, new Dictionary<string, string> { ["revision"] = "tests-product-point-failure" });
        editor.SetFields(criterion, new Dictionary<string, string> { ["low"] = "0", ["high"] = "0.003" });
        model.ApplyProcedureEdit(original, editor.Complete());
        var save = model.SaveAll();
        Check(save.Succeeded && save.SavedProgramIds.Contains(ProcedurePlan.PlanId),
            "The edited product workspace was not saved: " + string.Join(", ", save.Failures.Select(failure => failure.Message)));
        model.Open(workspace);
        var reopened = model.OpenProcedureEditor();
        var persisted = reopened.Items(true, "referenceDelta").Single(item => item.Id == criterion.Id);
        var fields = reopened.Fields(persisted).ToDictionary(field => field.Definition.Key, field => field.Value);
        var currentHash = SHA256.HashData(File.ReadAllBytes(dataPath));
        Check(steps.SequenceEqual(reopened.Steps().Select(step => step.Id))
            && fields["low"] == "0" && fields["high"] == "0.003" && !priorHash.SequenceEqual(currentHash),
            "Reopening the edited workspace changed its identities or lost the signed limits.");
        Console.WriteLine($"Saved Authoring criterion {criterion.Id}, stable steps, tests SHA-256 {Convert.ToHexStringLower(currentHash)}.");
    }

    private static async Task VerifyProductReportAsync(string installedProgram, string smokeRun, AppSettings settings, bool edited, CancellationToken token)
    {
        var runDirectory = Path.GetFullPath(smokeRun);
        var store = new FileRunStore(Path.GetDirectoryName(runDirectory)!);
        var run = await store.LoadAsync(Path.GetFileName(runDirectory), token)
            ?? throw new InvalidDataException("The installed smoke run has no saved results.");
        Check(run.Result == (edited ? RunResult.Failed : RunResult.Passed) && run.PlanId == ProcedurePlan.PlanId
            && run.ReportTemplates.ContainsKey(ReportKind), "The installed product did not save the expected result and ladder report identity.");
        var artifact = run.Reports.Single(report => report.Kind == ReportKind);
        using var original = MiPdf.PdfDocument.Open(artifact.PdfPath);
        var expected = MiPdf.Text.PdfTextExtractor.ExtractText(original);
        var measured = run.Samples.Where(sample => sample.MetricKey == MeasuredLadder).ToArray();
        var limits = edited ? "1.0482506 to 1.0512506" : "0.9312506 to 1.1712506";
        var pointFailures = run.Samples.Count(sample => sample.MetricKey?.StartsWith("diff-response.step-", StringComparison.Ordinal) == true
            && sample.MetricKey.EndsWith(".referenceDelta", StringComparison.Ordinal) && sample.RowVerdict == "Fail");
        Check(measured.Length == 5 && measured.All(sample => sample.IsCapture && sample.Unit == "V")
            && pointFailures == (edited ? 3 : 0)
            && run.Samples.Single(sample => sample.MetricKey == CurveScore).RowVerdict == "Pass"
            && expected.Contains(measured[0].StepRunId.ToString()!, StringComparison.Ordinal)
            && expected.Contains("Measured and golden differential ladder", StringComparison.Ordinal)
            && expected.Contains(limits, StringComparison.Ordinal)
            && expected.Contains("99.480433 pts (Pass)", StringComparison.Ordinal),
            "The installed report did not print the selected capture, point bounds and separate score.");
        var template = run.ReportTemplates[ReportKind];
        Console.WriteLine($"Ladder run {run.RunId}, attempt {measured[0].StepRunId}, {pointFailures} point failures, aggregate Pass, template SHA-256 {template.Sha256}.");
        if (edited)
        {
            Check(expected.Contains("tests-product-point-failure", StringComparison.Ordinal),
                "The edited report omitted the Authoring test revision.");
            return;
        }

        // Exercise the live variant and frozen evidence in a disposable copy.
        var live = Path.Combine(settings.DataDirectory, "live");
        _ = Directory.CreateDirectory(Path.Combine(live, "reports", "lib", "fixture"));
        File.Copy(Path.Combine(installedProgram, ReportEntry), Path.Combine(live, ReportEntry));
        var helper = Path.Combine(live, "reports", ReportLibrary);
        File.WriteAllText(helper, "#let ladder-figure(run) = [Changed live helper]");
        var storeCopy = new FileRunStore(Path.Combine(settings.DataDirectory, "runs"));
        var copied = storeCopy.GetRunDirectory(run.RunId);
        var frozen = Path.Combine(copied, ReportTemplateSnapshot.DirectoryName, ReportKind);
        CopyTree(Path.Combine(runDirectory, ReportTemplateSnapshot.DirectoryName, ReportKind), frozen);
        var liveIdentity = ReportTemplateSnapshot.Capture(Path.Combine(settings.DataDirectory, "new-template"),
            [ReportKind], new Dictionary<string, string> { [ReportKind] = ReportEntry },
            Path.Combine(live, ProcedurePlan.PlanName), settings, token);
        Check(liveIdentity[ReportKind].Sha256 != run.ReportTemplates[ReportKind].Sha256,
            "The changed live helper did not change the report template identity.");

        using var reports = new TypstReportService(storeCopy, settings);
        using var replay = MiPdf.PdfDocument.Open(await reports.CompileReportAsync(run, ReportKind, token));
        Check(MiPdf.Text.PdfTextExtractor.ExtractText(replay) == expected, "The frozen ladder report changed during replay.");

        var originalCount = run.Samples.Count;
        var secondAttempt = Guid.NewGuid();
        run.Samples.AddRange(measured.Select(sample => new StoredSample
        {
            MetricKey = sample.MetricKey,
            StepPath = sample.StepPath,
            StepRunId = secondAttempt,
            DisplayRole = sample.DisplayRole,
            IsCapture = true,
            Unit = sample.Unit,
            Value = sample.Value,
            SampleIndex = sample.SampleIndex,
            CaptureCoordinateBasis = sample.CaptureCoordinateBasis
        }));
        await RequireReportFailureAsync("Expected one measured differential ladder, found 2");
        run.Samples.RemoveRange(originalCount, run.Samples.Count - originalCount);
        var copiedHelper = Path.Combine(frozen, ReportLibrary);
        File.Delete(copiedHelper);
        await RequireReportFailureAsync("differ from the original run");
        File.WriteAllText(copiedHelper, "#let ladder-figure(run) = [Tampered snapshot]");
        await RequireReportFailureAsync("differ from the original run");
        Console.WriteLine("Installed vector ladder, frozen replay, ambiguous selection, and missing and tampered assets verified.");

        async Task RequireReportFailureAsync(string diagnostic)
        {
            try
            {
                _ = await reports.CompileReportAsync(run, ReportKind, token);
            }
            catch (Exception error) when (error.Message.Contains(diagnostic, StringComparison.Ordinal))
            {
                return;
            }
            throw new InvalidOperationException($"Expected report diagnostic: {diagnostic}");
        }
    }

    private static void CopyTree(string source, string destination)
    {
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(destination, Path.GetRelativePath(source, file));
            _ = Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }
}
