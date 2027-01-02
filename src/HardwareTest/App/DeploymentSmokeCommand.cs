using System.Text.Json;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Logging;
using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Serialization;
using HardwareTest.Core.Settings;
using HardwareTest.Deployment;
using HardwareTest.MachinePolicy;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Host.Worker;
using HardwareTest.OpenTap.Plugins.Basic;

namespace HardwareTest;

internal static class DeploymentSmokeCommand
{
    public static bool TryRun(string[] args, string app, out int exitCode)
        => TryRun(args, app, out exitCode, Console.Out, VisaPreflightCommand.RunIsolated);

    internal static bool TryRun(string[] args, string app, out int exitCode, TextWriter output,
        Func<string[], VisaRuntimeResult> preflight)
    {
        exitCode = 0;
        if (args.Length == 0 || args[0] is not ("--deployment-smoke" or "--deployment-validate" or "--deployment-validate-native")) return false;
        try
        {
            if (File.Exists(Path.Combine(app, OfflineBenchStartup.InstallationFileName)))
                throw new InvalidDataException("Use the offline bench check command for an offline-qualified installation.");
            app = Path.TrimEndingDirectorySeparator(app);
            if (args is [var mode, var plan, .. var plugins] && mode is "--deployment-validate" or "--deployment-validate-native")
            {
                var seed = Path.Combine(Path.GetDirectoryName(app)!, "seed");
                var staged = ReadSettings(Path.Combine(seed, "settings.json"));
                var native = mode == "--deployment-validate-native";
                var verify = native && plugins is [.., VisaPreflightCommand.Option];
                if (verify) plugins = plugins[..^1];
                var settings = new AppSettings
                {
                    DataDirectory = seed,
                    UseMockVisa = true,
                    OpenTapPluginDirectories = [.. plugins.Select(path => RequireInside(Path.Combine(seed, "plugins"), path))],
                    SerialEndpoints = staged.SerialEndpoints,
                    NativeGpibEndpoints = native ? staged.NativeGpibEndpoints : [],
                    PlanSlotOverrides = native ? staged.PlanSlotOverrides : [],
                    NativeGpibSimulation = staged.UseMockVisa ? staged.NativeGpibSimulation : null,
                };
                var program = ResolveInstalledProgram(app, plan);
                exitCode = PlanContractCli.Run([program.Path], output,
                    new PlanContractOptions
                    {
                        Settings = settings,
                        Strict = true,
                        TrustConfiguredPluginDirectories = true,
                        EnablePhysicalExecution = false,
                        LoadInstrumentLibrary = native,
                        ValidateNativeInventory = native,
                        ValidateStationSerialBindings = true,
                    });
                if (verify && exitCode == 0)
                {
                    // Inspection above always runs with mock factories. Check only installed station settings.
                    var result = VisaRuntimeInventory.CheckMode(staged, staged.UseMockVisa)
                        ?? VisaPreflightCommand.FromInstalledSettings(app, preflight);
                    output.WriteLine($"VISA preflight [{result.Status}] {result.Message}");
                    exitCode = VisaPreflightCommand.ExitCode(result);
                }
                if (exitCode == 0 && native && settings.NativeGpibSimulation is { IsMapped: true } profile)
                {
                    var selection = profile.Select(program.Id);
                    output.WriteLine($"native-gpib-v2 {selection.ProgramId} {selection.Sha256}");
                }
                return true;
            }
            if (args is not [_, var requestPath]) throw new ArgumentException("Expected a deployment smoke request path.");
            using var source = File.OpenRead(requestPath);
            var request = JsonSerializer.Deserialize(source, StationDeploymentJson.Default.StationSmokeRequest)
                ?? throw new InvalidDataException("Missing smoke request.");
            exitCode = RunAsync(app, request).GetAwaiter().GetResult();
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Station smoke test failed. {error.Message}");
            exitCode = 1;
        }
        return true;
    }

    internal static ProgramCatalogEntry ResolveInstalledProgram(string app, string path)
    {
        var root = Path.Combine(app, "Programs");
        var plan = RequireInside(root, path);
        var id = Path.GetFileNameWithoutExtension(plan);
        BenchProgramHandoff.RequireCustomPlanId(id);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var receiptPath = Path.Combine(Path.GetDirectoryName(plan)!, BenchProgramHandoff.ReceiptFileName);
        if (File.Exists(receiptPath)) _ = RequireInside(root, receiptPath);
        _ = RequireInside(root, Path.ChangeExtension(plan, ".program.json"));
        var matches = BenchProgramHandoff.EnumeratePlanFiles(root)
            .Count(file => Path.GetFileNameWithoutExtension(file).Equals(id, StringComparison.OrdinalIgnoreCase));
        var entry = ProgramCatalog.EnumerateMockSmoke([root]).SingleOrDefault(item => item.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (matches != 1 || entry is null || entry.IsBuiltIn || !Path.GetFullPath(entry.Path).Equals(plan, comparison))
            throw new InvalidDataException($"Operator cannot uniquely select '{id}' at the installed path.");
        if ((entry.ReferenceDeclarationError ?? entry.SessionFieldDeclarationError ?? entry.ReportDeclarationError) is { } error)
            throw new InvalidDataException(error);
        var receipt = BenchProgramHandoff.ValidateProgram(plan);
        if (receipt is null && !Path.GetDirectoryName(plan)!.Equals(root, comparison))
            throw new InvalidDataException($"Installed program '{id}' has no bench receipt.");
        if (receipt is not null && (receipt.SidecarSha256 != entry.SidecarSha256 || receipt.PlanSha256 != entry.PlanSha256))
            throw new InvalidDataException($"The installed program '{id}' changed during discovery.");
        return entry;
    }

    internal static DutIdentity ConfirmSmokeSession(ProgramCatalogEntry program, StationSmoke smoke)
    {
        var session = new OperatorSession();
        if (!session.TryConfirm(program.Requirements, OperatorSession.NormalizeScan(smoke.DutSerial),
                OperatorSession.NormalizeScan(smoke.DutPartNumber), OperatorSession.NormalizeScan(smoke.DutRevision),
                "Deployment smoke test", program.DutFamily, smoke.SessionFields, out var fieldError, out _))
        {
            throw new InvalidDataException(fieldError);
        }

        return session.ToDutIdentity();
    }

    private static async Task<int> RunAsync(string app, StationSmokeRequest request)
    {
        var program = ResolveInstalledProgram(app, request.Plan);
        var dut = ConfirmSmokeSession(program, request.Smoke);
        var installedPlugins = Path.Combine(Path.GetDirectoryName(app)!, "data", "plugins");
        var evidence = Path.GetFullPath(request.EvidenceDirectory);
        var relative = Path.GetRelativePath(app, evidence);
        if (!Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidDataException("Use a fresh evidence folder outside the application.");
        if (Directory.Exists(evidence) || File.Exists(evidence)) throw new IOException("Choose a new smoke evidence directory.");
        if (request.Smoke.TimeoutSeconds is < 1 or > 1800) throw new InvalidDataException("Invalid smoke timeout.");
        _ = Directory.CreateDirectory(evidence);
        using var owner = File.Open(Path.Combine(evidence, ".smoke"), FileMode.CreateNew, FileAccess.Write);
        var plugins = CopySmokePlugins(request.PluginDirectories, installedPlugins, evidence);
        var settings = new AppSettings
        {
            DataDirectory = evidence,
            UseMockVisa = true,
            UseMockOperatorCredential = true,
            OpenTapPluginDirectories = plugins,
            ExportOpenTapResults = true,
            CrashEnabled = false
        };
        var installedData = Path.GetDirectoryName(installedPlugins)!;
        var reportSettings = ReadSettings(Path.Combine(installedData, "settings.json"));
        reportSettings.DataDirectory = installedData;
        // Validate the same installed mapping contract as Worker startup before executing a mock-only smoke run.
        var serial = StationSerialEndpoint.Canonicalize(reportSettings.SerialEndpoints,
            allowMock: reportSettings.UseMockVisa && reportSettings.NativeGpibSimulation is not null);
        if (reportSettings.NativeGpibSimulation is { IsMapped: true } map)
        {
            var selected = map.Select(program.Id);
            if (!request.Smoke.UseApprovedNativeGpibSimulation || !reportSettings.UseMockVisa
                || serial.Any(item => !StationSerialEndpoint.IsMockAddress(item.Address))
                || program.NativeGpibSimulationScenario != selected.Scenario
                || request.Simulation != new StationScenario(program.Id, selected.Scenario, selected.Sha256))
            {
                throw new InvalidDataException("The installed native GPIB scenario differs from the approved smoke request.");
            }
            // The smoke Worker owns only the isolated evidence root and its selected script.
            var source = selected.TranscriptPath(installedData);
            File.Copy(source, Path.Combine(evidence, Path.GetFileName(source)));
            settings.NativeGpibSimulation = map with { Scenarios = [selected] };
        }
        else if (request.Simulation is not null)
        {
            throw new InvalidDataException("The station has no approved native GPIB scenario map.");
        }
        if (request.Smoke.UseApprovedNativeGpibSimulation)
        {
            settings.NativeGpibSimulation ??= reportSettings.NativeGpibSimulation?.Resolve(installedData)
                ?? throw new InvalidDataException("The station has no approved native GPIB simulation profile.");
            settings.NativeGpibEndpoints = [.. reportSettings.NativeGpibEndpoints];
            settings.SerialEndpoints = [.. serial.Where(endpoint => StationSerialEndpoint.IsMockAddress(endpoint.Address))];
        }
        using var logging = LoggingBootstrap.Initialize(settings, Path.Combine(evidence, "logs"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(request.Smoke.TimeoutSeconds));
        var operatorPath = Path.Combine(app, OperatingSystem.IsWindows() ? "HardwareTest.exe" : "HardwareTest");
        var machinePolicy = MachinePolicyLoader.TryLoadForExecutable(operatorPath);
        MachineSigningPolicyProjection.Apply(settings, machinePolicy);
        var workerPath = Path.Combine(app, OperatingSystem.IsWindows() ? "HardwareTest.OpenTap.Worker.exe" : "HardwareTest.OpenTap.Worker");
        using var worker = new OpenTapWorkerClient(settings, executablePath: workerPath);
        var token = timeout.Token;
        await worker.LoadPlanAsync(program.Path, token).ConfigureAwait(false);
        var admittedArtifacts = worker.LoadedProgramArtifactIdentity;
        if (admittedArtifacts is null
            || !string.Equals(admittedArtifacts.PlanSha256, program.PlanSha256, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(admittedArtifacts.ProgramSidecarSha256, program.SidecarSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("The Worker loaded different plan or sidecar bytes than the installed program catalog.");
        }

        await worker.ApplyStationAndDutAsync(new StationProfile(request.Smoke.Slots), dut, token).ConfigureAwait(false);
        var run = await RespondAsync(worker, request.Smoke, token).ConfigureAwait(false);
        var receipt = await SaveAsync(program, admittedArtifacts, dut, run, settings, reportSettings, request.Smoke, token).ConfigureAwait(false);
        Console.WriteLine($"Smoke run {receipt.RunId}: {receipt.Result}. {run.ErrorMessage}");
        return run.Result == RunResult.Passed ? 0 : 1;
    }

    private static AppSettings ReadSettings(string path)
    {
        if (!File.Exists(path)) return new AppSettings();
        var bytes = File.ReadAllBytes(path);
        var settings = JsonSerializer.Deserialize(bytes, AppJsonContext.Default.AppSettings)
            ?? throw new InvalidDataException("The station settings document is empty.");
        NativeGpibSimulationProfile.RequireScript(bytes, settings);
        return settings;
    }

    private static List<string> CopySmokePlugins(string[] directories, string installed, string evidence)
    {
        var roots = new List<string>();
        var copied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in directories)
        {
            var directory = RequireInside(installed, candidate);
            var root = Path.Combine(evidence, "plugins");
            roots.Add(Path.Combine(root, Path.GetRelativePath(installed, directory)));
            foreach (var source in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                var file = RequireInside(installed, source);
                if (!copied.Add(file)) continue;
                var destination = Path.Combine(root, Path.GetRelativePath(installed, file));
                _ = Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination);
            }
        }
        return roots;
    }

    private static string RequireInside(string root, string path)
    {
        var full = Path.GetFullPath(path);
        var relative = Path.GetRelativePath(root, full);
        if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidDataException($"Smoke inputs must be part of the staged application: {path}");
        var parent = Path.GetDirectoryName(root);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        for (var check = full; check is not null && !check.Equals(parent, comparison); check = Path.GetDirectoryName(check))
        {
            if (File.GetAttributes(check).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException($"Smoke inputs cannot be links: {path}");
        }
        return full;
    }

    internal static async Task<OpenTapRunSummary> RespondAsync(IOpenTapRunSession worker, StationSmoke smoke, CancellationToken token)
    {
        var run = worker.RunAsync(cancellationToken: token);
        var answered = new HashSet<string>(StringComparer.Ordinal);
        var next = 0;
        while (!run.IsCompleted)
        {
            // A running wait ends on the host clock and needs no scripted response.
            if (worker.PendingInteraction is { Wait: not { Running: true } } request && !answered.Contains(request.Id))
            {
                var auto = CanAutoConfirm(request, smoke);
                if (!auto && (next >= smoke.Responses.Length || !Matches(request, smoke.Responses[next])))
                    await RejectAsync($"Unexpected operator prompt from {request.ProducerStepName}: {request.Message}").ConfigureAwait(false);
                if (request.CanContinueWithReadout())
                {
                    var response = OperatorInteractionResponse.Continue(request.Id, auto ? null : smoke.Responses[next].Values,
                        request.Readout is { RequireInRange: true } ? request.ReadoutSequence : null);
                    if (!await worker.SubmitOperatorResponseAsync(response).ConfigureAwait(false))
                        await RejectAsync($"Worker rejected the operator response for {request.ProducerStepName}.").ConfigureAwait(false);
                    _ = answered.Add(request.Id);
                    if (!auto) next++;
                }
            }
            _ = await Task.WhenAny(run, Task.Delay(15, token)).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
        }
        var result = await run.ConfigureAwait(false);
        if (result.Result == RunResult.Passed && next != smoke.Responses.Length)
            throw new InvalidDataException("The run passed before all configured prompt responses were used.");
        return result;

        async Task RejectAsync(string message)
        {
            // Continue-only prompts ignore Cancel. Never retry an acknowledgement on a newer reading.
            worker.Abort();
            try { _ = await run.ConfigureAwait(false); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            throw new InvalidDataException(message);
        }
    }

    internal static bool CanAutoConfirm(OperatorInteractionRequest request, StationSmoke smoke)
        => smoke.ConfirmPrompts && request.Fields.Count == 0
            && (!request.RequiresDeliberateConfirmation || request.Wait is { Running: false })
            && request.Readout is not { RequireInRange: true };

    internal static bool Matches(OperatorInteractionRequest request, StationPromptResponse response)
        => request.Restoration is null && (request.RequiresDeliberateConfirmation && request.Wait is null
                ? request.Severity == OperatorPromptSeverity.Safety
                    && response.StepId is { } id && id != Guid.Empty && id == request.ProducerStepId
                    && response.AcknowledgeSeverity == request.Severity.ToString()
                : response.AcknowledgeSeverity is null && (response.StepId is null || response.StepId == request.ProducerStepId))
            && (request.Readout is not { RequireInRange: true } || (response.StepId is { } producer && producer != Guid.Empty && producer == request.ProducerStepId))
            && response.Values is not null
            && response.Values.Keys.All(key => request.Fields.Any(field => field.Id == key))
            && request.Fields.All(field => !field.Required || response.Values.ContainsKey(field.Id) || field.DefaultValue is not null);

    internal static async Task<StationSmokeReceipt> SaveAsync(ProgramCatalogEntry program, OpenTapProgramArtifactIdentity admittedArtifacts,
        DutIdentity dut, OpenTapRunSummary run,
        AppSettings settings, AppSettings reportSettings, StationSmoke smoke, CancellationToken token)
    {
        var store = new FileRunStore(RunSimulationEvidence.RunsDirectory(settings.DataDirectory, smoke.UseApprovedNativeGpibSimulation),
            smoke.UseApprovedNativeGpibSimulation);
        var statusOnly = run.Simulation is not null || run.ExecutionScope == RunExecutionScopes.DiagnosticSelection
            || run.Result == RunResult.Skipped;
        var kinds = statusOnly && smoke.Reports.Length > 0 ? [ReportKinds.Status] : smoke.Reports;
        StationScenario? mappedEvidence = null;
        if (settings.NativeGpibSimulation is { IsMapped: true } map)
        {
            var selected = map.Select(program.Id);
            if (run.Selection is not { ExecutionScope: RunExecutionScopes.FullSuite })
                throw new InvalidDataException("Mapped station smoke requires the complete authored plan.");
            if (!smoke.UseApprovedNativeGpibSimulation || run.Simulation is not { Mode: "native-gpib" } simulation
                || simulation.Scenario != selected.Scenario
                || !string.Equals(simulation.Digest, selected.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Mapped station smoke requires the selected native GPIB scenario and digest.");
            }

            mappedEvidence = new StationScenario(program.Id, selected.Scenario, selected.Sha256);
        }
        var buildInfo = smoke.UseApprovedNativeGpibSimulation
            ? Core.Diagnostics.BuildInfo.FromAssembly(typeof(DeploymentSmokeCommand).Assembly)
            : null;
        var record = new TestRunRecord
        {
            RunId = run.RunId,
            PlanId = program.Id,
            PlanName = run.PlanName,
            PlanSha256 = admittedArtifacts.PlanSha256,
            ProgramSidecarSha256 = admittedArtifacts.ProgramSidecarSha256,
            ExecutionScope = run.ExecutionScope,
            Selection = run.Selection,
            SelectedStepPath = run.Selection?.StepPath,
            WorkerLoss = run.WorkerLoss,
            DutSerial = run.DutSerial,
            DutPartNumber = dut.PartNumber,
            DutRevision = dut.Revision,
            SessionFields = new(dut.SessionFields, StringComparer.OrdinalIgnoreCase),
            RequestedReportKinds = [.. kinds],
            InitialPlotPolicy = ReportPlotPolicy.FromSettings(reportSettings, program.ReportPlotPolicy),
            DefaultReportKind = statusOnly ? ReportKinds.Status : program.DefaultReportKind,
            Simulation = run.Simulation,
            ReportTemplates = run.WorkerLoss is not null ? [] : ReportTemplateSnapshot.Capture(store.GetRunDirectory(run.RunId), kinds,
                program.ReportTemplates, program.Path, reportSettings, token),
            OperatorName = "Deployment smoke test",
            AppVersion = buildInfo?.InformationalVersion,
            AppCommitSha = buildInfo?.CommitSha,
            StartedAt = run.StartedAt,
            CompletedAt = run.CompletedAt,
            Result = run.Result,
            ErrorMessage = run.ErrorMessage,
            Commissioning = run.Commissioning,
            CommissioningUses = run.CommissioningUses,
            Steps = run.Steps,
            Events = run.Events,
            Samples = run.Samples,
            SpectrumEnvelopes = run.SpectrumEnvelopes,
            SpectrumEnvelopeResults = run.SpectrumEnvelopeResults
        };
        await store.SaveAsync(record, token).ConfigureAwait(false);
        if (record.Result == RunResult.Passed)
        {
            foreach (var table in smoke.RequireTables)
            {
                if (table != Path.GetFileName(table) || !Directory.EnumerateFiles(store.GetRunDirectory(run.RunId), "*.csv", SearchOption.AllDirectories)
                    .Any(file => Path.GetFileName(file) == table))
                {
                    throw new InvalidDataException($"Missing smoke evidence table: {table}");
                }
            }
        }
        using var reports = new TypstReportService(store, reportSettings);
        var artifacts = record.HasWorkerLoss || kinds.Length == 0
            ? [] : await reports.GenerateReportsAsync(record, kinds, cancellationToken: token).ConfigureAwait(false);
        var receipt = new StationSmokeReceipt(record.RunId, record.Result.ToString(), record.Samples.Count,
            record.Samples.Count(sample => !string.IsNullOrWhiteSpace(sample.RowVerdict) && !sample.IsSkipped),
            [.. artifacts.Select(artifact => Path.GetRelativePath(settings.DataDirectory, artifact.PdfPath))])
        {
            Simulation = mappedEvidence,
        };
        using var output = File.Open(Path.Combine(settings.DataDirectory, "smoke-receipt.json"), FileMode.CreateNew, FileAccess.Write);
        await JsonSerializer.SerializeAsync(output, receipt, StationDeploymentJson.Default.StationSmokeReceipt, token).ConfigureAwait(false);
        return receipt;
    }
}
