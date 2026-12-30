using System.CommandLine;
using System.Globalization;
using HardwareTest.Core.Settings;
using HardwareTest.Deployment;
using HardwareTest.MachinePolicy;
using HardwareTest.OpenTap.Host;

namespace HardwareTest.Authoring;

/// Headless bootstrap / validate / pack / compat flags. Does not start Avalonia.
public static class AuthoringCli
{
    public const int UsageExitCode = PlanContractCli.UsageExitCode;

    public static bool IsHeadless(IReadOnlyList<string> args)
        => args.Any(arg => arg.StartsWith('-'));

    public static int Run(IReadOnlyList<string> args, TextWriter output, TextWriter error)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);

        try
        {
            return RunCore(args, output, error, null);
        }
        catch (AuthoringWorkspaceException ex)
        {
            error.WriteLine(ex.Message);
            return 1;
        }
        catch (Exception ex)
        {
            error.WriteLine(ex.Message);
            return 1;
        }
    }

    internal static int Run(IReadOnlyList<string> args, TextWriter output, TextWriter error,
        MachinePolicySnapshot approvalPolicy)
    {
        try { return RunCore(args, output, error, approvalPolicy); }
        catch (Exception ex) { error.WriteLine(ex.Message); return 1; }
    }

    private static int RunCore(IReadOnlyList<string> args, TextWriter output, TextWriter error,
        MachinePolicySnapshot? approvalPolicy)
    {
        var root = new Command("HardwareTest.Authoring", "HardwareTest authoring commands");
        var bootstrapOption = new Option<bool>("--bootstrap");
        var validateOption = new Option<bool>("--validate");
        var packOption = new Option<bool>("--pack");
        var compatOption = new Option<bool>("--compat");
        var evalOption = new Option<bool>("--eval-formulas");
        var lockOption = new Option<bool>("--lock-packages");
        var offlineOption = new Option<bool>("--offline");
        var localPackagesOption = new Option<string[]>("--local-package") { Arity = ArgumentArity.OneOrMore, AllowMultipleArgumentsPerToken = false };
        var packageLockOption = new Option<string?>("--package-lock");
        var packageFolderOption = new Option<string?>("--package-folder");
        var packageRepositoryOption = new Option<string?>("--package-repository");
        var strictOption = new Option<bool>("--strict");
        var outputOption = new Option<string?>("--out");
        var openTapHomeOption = new Option<string?>("--opentap-home");
        var formatOption = new Option<string?>("--format");
        var deploymentReleaseOption = new Option<string?>("--deployment-release-sha256");
        var deploymentRidOption = new Option<string?>("--deployment-runtime-identifier");
        var deploymentBuildHostOption = new Option<string?>("--deployment-build-host");
        var deploymentRuntimeOption = new Option<string?>("--deployment-runtime");
        var helpOption = new Option<bool>("--help", "-h");
        var workspaceArgument = new Argument<string[]>("workspace") { Arity = ArgumentArity.ZeroOrMore };
        root.Add(bootstrapOption);
        root.Add(validateOption);
        root.Add(packOption);
        root.Add(compatOption);
        root.Add(evalOption);
        root.Add(lockOption);
        root.Add(offlineOption);
        root.Add(localPackagesOption);
        root.Add(packageLockOption);
        root.Add(packageFolderOption);
        root.Add(packageRepositoryOption);
        root.Add(strictOption);
        root.Add(outputOption);
        root.Add(openTapHomeOption);
        root.Add(formatOption);
        root.Add(deploymentReleaseOption);
        root.Add(deploymentRidOption);
        root.Add(deploymentBuildHostOption);
        root.Add(deploymentRuntimeOption);
        root.Add(helpOption);
        root.Add(workspaceArgument);

        var parsed = root.Parse(CliArgumentNormalizer.NormalizeOptionAliases(
            args,
            root.Options.SelectMany(option => option.Aliases.Prepend(option.Name))));
        if (parsed.Errors.Count > 0)
        {
            error.WriteLine(parsed.Errors[0].Message);
            WriteUsage(output);
            return UsageExitCode;
        }

        if (parsed.GetValue(helpOption))
        {
            WriteUsage(output);
            return UsageExitCode;
        }

        var commands = new[]
        {
            (Option: bootstrapOption, Command: AuthoringCliCommand.Bootstrap),
            (Option: validateOption, Command: AuthoringCliCommand.Validate),
            (Option: packOption, Command: AuthoringCliCommand.Pack),
            (Option: compatOption, Command: AuthoringCliCommand.Compat),
            (Option: evalOption, Command: AuthoringCliCommand.EvalFormulas),
            (Option: lockOption, Command: AuthoringCliCommand.LockPackages),
        };
        var selected = commands.Where(item => parsed.GetValue(item.Option)).ToArray();
        if (selected.Length != 1)
        {
            error.WriteLine(selected.Length == 0 ? "A command flag is required." : "Specify only one command flag.");
            WriteUsage(output);
            return UsageExitCode;
        }

        var workspace = parsed.GetValue(workspaceArgument)?.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(workspace))
        {
            WriteUsage(output);
            return UsageExitCode;
        }

        if (!TryParseFormat(parsed.GetValue(formatOption) ?? "text", out var format))
        {
            error.WriteLine("Unknown --format. Use text, json, or sarif.");
            return UsageExitCode;
        }

        var command = selected[0].Command;
        var offline = parsed.GetValue(offlineOption);
        var localPackages = parsed.GetValue(localPackagesOption) ?? [];
        var packageLock = parsed.GetValue(packageLockOption);
        var packageFolder = parsed.GetValue(packageFolderOption);
        var packageRepository = parsed.GetValue(packageRepositoryOption);
        var stageValues = new[] { parsed.GetValue(deploymentReleaseOption), parsed.GetValue(deploymentRidOption),
            parsed.GetValue(deploymentBuildHostOption), parsed.GetValue(deploymentRuntimeOption) };
        ProductionAuthoringStage? productionStage = null;
        if (stageValues.Any(value => value is not null))
        {
            if (stageValues.Any(string.IsNullOrWhiteSpace)
                || command is not (AuthoringCliCommand.Bootstrap or AuthoringCliCommand.Pack)
                || !Path.IsPathFullyQualified(stageValues[2]!)
                || !Path.IsPathFullyQualified(stageValues[3]!))
            {
                error.WriteLine("Deployment authoring requires release, runtime identifier, absolute build host and runtime inputs with --bootstrap or --pack.");
                return UsageExitCode;
            }
            productionStage = new(stageValues[0]!, stageValues[1]!, Path.GetFullPath(stageValues[2]!),
                Path.GetFullPath(stageValues[3]!), Environment.ProcessPath
                    ?? throw new InvalidDataException("The authoring tool executable path is unavailable."));
        }
        if (localPackages.Length != 0 && (command != AuthoringCliCommand.Bootstrap || !offline || packageLock is not null))
        {
            error.WriteLine("Use --local-package with --bootstrap --offline and omit --package-lock.");
            return UsageExitCode;
        }

        if (packageLock is not null && command != AuthoringCliCommand.Bootstrap)
        {
            error.WriteLine("Use --package-lock with --bootstrap.");
            return UsageExitCode;
        }

        if ((packageFolder is not null || packageRepository is not null) && command != AuthoringCliCommand.LockPackages)
        {
            error.WriteLine("Use --package-folder and --package-repository with --lock-packages.");
            return UsageExitCode;
        }

        if (command == AuthoringCliCommand.LockPackages && offline && packageRepository is not null)
        {
            error.WriteLine("Omit --package-repository for offline package preparation.");
            return UsageExitCode;
        }

        return command switch
        {
            AuthoringCliCommand.Bootstrap => RunBootstrap(workspace, ResolveOpenTapHome(parsed.GetValue(openTapHomeOption)), offline,
                localPackages, packageLock, output, productionStage, approvalPolicy),
            AuthoringCliCommand.Validate => RunValidate(workspace, parsed.GetValue(strictOption), format, ResolveOpenTapHome(parsed.GetValue(openTapHomeOption)), output),
            AuthoringCliCommand.Pack => RunPack(workspace, parsed.GetValue(outputOption), ResolveOpenTapHome(parsed.GetValue(openTapHomeOption)),
                parsed.GetValue(offlineOption), output, error, productionStage, approvalPolicy),
            AuthoringCliCommand.Compat => RunCompat(workspace, ResolveOpenTapHome(parsed.GetValue(openTapHomeOption)), parsed.GetValue(offlineOption), output, error),
            AuthoringCliCommand.EvalFormulas => RunEvalFormulas(workspace, output, error),
            AuthoringCliCommand.LockPackages => RunLockPackages(workspace, parsed.GetValue(outputOption), packageFolder,
                packageRepository, output, error, approvalPolicy),
            _ => UsageExitCode,
        };
    }

    private static int RunBootstrap(string workspaceRoot, string? homeDirectory, bool offline,
        IReadOnlyList<string> localPackages, string? packageLock, TextWriter output,
        ProductionAuthoringStage? productionStage, MachinePolicySnapshot? approvalPolicy)
    {
        var workspace = AuthoringWorkspaceLoader.Load(workspaceRoot);
        DirectoryInfo? scratch = null;
        try
        {
            if (packageLock is not null)
            {
                scratch = Directory.CreateTempSubdirectory("ht-package-lock-import-");
                localPackages = StationWorkspacePackages.StageLockedAsync(packageLock, scratch.FullName, StationDeployment.CurrentRid, default, approvalPolicy).GetAwaiter().GetResult();
            }

            var selectedHome = Path.GetFullPath(string.IsNullOrWhiteSpace(homeDirectory)
                ? Path.Combine(workspace.Root, OpenTapHomeBootstrapper.DefaultHomeRelativePath) : homeDirectory);
            var policy = productionStage?.Require(selectedHome, approvalPolicy);
            var bootstrapper = new OpenTapHomeBootstrapper
            {
                ApprovalPolicy = policy ?? approvalPolicy,
                ValidatePreparedHome = productionStage is null ? null
                    : (prepared, token) => _ = productionStage.Require(prepared, policy, token),
            };
            var home = bootstrapper.Bootstrap(workspace, new BootstrapOptions
            {
                HomeDirectory = homeDirectory,
                Offline = offline || packageLock is not null,
                LocalPackages = localPackages,
                RequireFreshHome = packageLock is not null,
            });
            output.WriteLine(home.Root);
            return 0;
        }
        finally { scratch?.Delete(recursive: true); }
    }

    private static int RunLockPackages(string workspaceRoot, string? outputDirectory, string? folder,
        string? repository, TextWriter output, TextWriter error, MachinePolicySnapshot? approvalPolicy)
    {
        if (string.IsNullOrWhiteSpace(outputDirectory))
        {
            error.WriteLine("--lock-packages requires --out <new-directory>.");
            return UsageExitCode;
        }
        output.WriteLine(AuthoringPackageLock.Create(workspaceRoot, outputDirectory, folder, repository,
            error.WriteLine, approvalPolicy));
        return 0;
    }

    private static int RunValidate(string workspaceRoot, bool strict, PlanContractFormat format, string? preferredHome, TextWriter output)
    {
        var workspace = AuthoringWorkspaceLoader.Load(workspaceRoot);
        AuthoringSourceExportGuard.EnsureCurrent(workspace);
        if (WorkspacePackPlan.TryResolveHomePath(workspace, preferredHome, out var home, out _)) AuthoringPluginSearch.Search([home!]);
        return PlanContractCli.Run(
            workspace.TapPlanPaths,
            output,
            new PlanContractOptions
            {
                Strict = strict,
                Format = format,
                EnablePhysicalExecution = false,
            });
    }

    private static int RunPack(
        string workspaceRoot,
        string? outputDirectory,
        string? homeDirectory,
        bool offline,
        TextWriter output,
        TextWriter error,
        ProductionAuthoringStage? productionStage,
        MachinePolicySnapshot? approvalPolicy)
    {
        if (string.IsNullOrWhiteSpace(outputDirectory))
        {
            error.WriteLine("--pack requires --out <directory>.");
            WriteUsage(output);
            return UsageExitCode;
        }
        if (productionStage is not null && string.IsNullOrWhiteSpace(homeDirectory))
        {
            error.WriteLine("Deployment packing requires an explicit --opentap-home.");
            return UsageExitCode;
        }

        var workspace = AuthoringWorkspaceLoader.Load(workspaceRoot);
        OpenTapHome? home = null;
        if (!string.IsNullOrWhiteSpace(homeDirectory))
        {
            home = new OpenTapHome(Path.GetFullPath(homeDirectory));
        }

        var stagePolicy = productionStage?.Require(home?.Root
            ?? Path.Combine(workspace.Root, OpenTapHomeBootstrapper.DefaultHomeRelativePath), approvalPolicy);
        var requestedOutput = Path.GetFullPath(outputDirectory);
        var stagedOutput = productionStage is null ? requestedOutput
            : Path.Combine(Path.GetDirectoryName(requestedOutput)!, ".deployment-pack-" + Guid.NewGuid().ToString("N"));
        try
        {
            var manifest = WorkspacePacker.Pack(
                workspace,
                stagedOutput,
                new PackOptions
                {
                    Home = home,
                    TuiHome = home,
                    Offline = offline,
                    DotNetExecutable = productionStage?.BuildHost,
                    PreflightCompleted = report =>
                    {
                        output.WriteLine($"Authoring home: {report.Home?.Root ?? "not prepared"}");
                        output.WriteLine($"Compatibility home: {report.TuiHome?.Root ?? "not prepared"}");
                        foreach (var finding in report.Findings.Where(f => !f.IsError)) output.WriteLine(finding.DisplayText);
                        foreach (var file in report.IncludedFiles) output.WriteLine($"include {file}");
                        foreach (var file in report.ExcludedPlans) output.WriteLine($"exclude {file}");
                    },
                });
            if (productionStage is not null)
            {
                _ = productionStage.Require(home!.Root, stagePolicy);
                if (Directory.Exists(requestedOutput) || File.Exists(requestedOutput))
                    throw new IOException($"Choose a new output directory: {requestedOutput}");
                Directory.Move(stagedOutput, requestedOutput);
            }
            output.WriteLine($"{manifest.PackageName} {manifest.Version}");
            foreach (var file in manifest.Files)
            {
                output.WriteLine(file);
            }

            return 0;
        }
        finally
        {
            if (productionStage is not null && Directory.Exists(stagedOutput)) Directory.Delete(stagedOutput, recursive: true);
        }
    }

    private static int RunCompat(
        string workspaceRoot,
        string? homeDirectory,
        bool offline,
        TextWriter output,
        TextWriter error)
    {
        var workspace = AuthoringWorkspaceLoader.Load(workspaceRoot);
        AuthoringSourceExportGuard.EnsureCurrent(workspace);
        var home = new OpenTapHomeBootstrapper().Bootstrap(
            workspace,
            new BootstrapOptions
            {
                HomeDirectory = homeDirectory,
                Offline = offline,
            });
        var report = new TuiCompatChecker().Compare(workspace, home, home);
        foreach (var delta in report.Catalog)
        {
            output.WriteLine($"catalog {delta.MissingOn} {delta.TypeName}");
        }

        foreach (var finding in report.RoundTrips)
        {
            output.WriteLine($"{finding.Code} {Path.GetFileName(finding.PlanPath)} {finding.Message}");
        }

        if (report.BlocksPack())
        {
            error.WriteLine("TUI compatibility report blocks pack.");
            return 1;
        }

        output.WriteLine("Plugin catalog and in-process load/save compatibility ok (no external TUI process).");
        return 0;
    }

    private static int RunEvalFormulas(string workspaceRoot, TextWriter output, TextWriter error)
    {
        var draft = AuthoringSourceWorkspaceLoader.Load(workspaceRoot);
        if (draft.Files.IsReadOnly) throw new AuthoringWorkspaceException("Formula evaluation requires supported authoring sources and manifest schemas; future source bytes are preserved.");
        var failed = false;
        var datasets = RunDatasetCatalog.List(draft.Files, problem =>
        {
            error.WriteLine(problem);
            failed = true;
        });
        foreach (var dataset in datasets)
        {
            var scope = dataset.Identity?.IsDiagnosticSelection == true ? " · Diagnostic selection · preview only" : string.Empty;
            var program = draft.Programs.FirstOrDefault(item =>
                string.Equals(item.PlanId, dataset.Run.PlanId, StringComparison.OrdinalIgnoreCase));
            if (program is null)
            {
                output.WriteLine($"skip {dataset.Run.PlanId} {dataset.Path} no matching program{scope}");
                continue;
            }

            try
            {
                var results = FormulaDatasetEval.EvaluateProgram(program, dataset.Run);
                foreach (var sample in results)
                {
                    var repeat = sample.IterationIndex is { } iteration ? $" (repeat {iteration})" : string.Empty;
                    var decision = sample.RowVerdict is null ? " · no verdict" : string.Empty;
                    output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                        $"ok {program.PlanId} {dataset.Path} {sample.EffectiveMetricKey}={sample.Value}{repeat}{scope}{decision}"));
                }
            }
            catch (AuthoringWorkspaceException ex)
            {
                error.WriteLine($"{dataset.Path}: {ex.Message}{scope}");
                failed = true;
            }
        }

        return failed ? 1 : 0;
    }

    private static void WriteUsage(TextWriter output)
    {
        output.WriteLine("HardwareTest.Authoring <workspace>");
        output.WriteLine("HardwareTest.Authoring --bootstrap <workspace> [--opentap-home DIR] [--offline] [--local-package FILE ...]");
        output.WriteLine("HardwareTest.Authoring --bootstrap <workspace> --package-lock FILE [--opentap-home DIR]");
        output.WriteLine("HardwareTest.Authoring --lock-packages <workspace> --out NEW_DIR [--package-folder DIR] [--package-repository HTTPS_URL]");
        output.WriteLine("HardwareTest.Authoring --validate <workspace> [--strict] [--format text|json|sarif]");
        output.WriteLine("HardwareTest.Authoring --compat <workspace>");
        output.WriteLine("HardwareTest.Authoring --pack <workspace> --out dist/");
        output.WriteLine("HardwareTest.Authoring --eval-formulas <workspace>");
        output.WriteLine("HardwareTest.Authoring --help");
    }

    private static bool TryParseFormat(string? value, out PlanContractFormat format)
    {
        format = PlanContractFormat.Text;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        if (string.Equals(value, "text", StringComparison.OrdinalIgnoreCase))
        {
            format = PlanContractFormat.Text;
            return true;
        }

        if (string.Equals(value, "json", StringComparison.OrdinalIgnoreCase))
        {
            format = PlanContractFormat.Json;
            return true;
        }

        if (string.Equals(value, "sarif", StringComparison.OrdinalIgnoreCase))
        {
            format = PlanContractFormat.Sarif;
            return true;
        }

        return false;
    }

    private sealed record ProductionAuthoringStage(string ReleaseSha256, string RuntimeIdentifier,
        string BuildHost, string Runtime, string Tool)
    {
        internal MachinePolicySnapshot Require(string home, MachinePolicySnapshot? policy,
            CancellationToken cancellationToken = default)
            => MachinePolicyAuthoring.Require(ReleaseSha256, RuntimeIdentifier, BuildHost, Tool, Runtime,
                home, cancellationToken, policy);
    }

    /// CLI --opentap-home wins; otherwise authoring-preferences.json OpenTapHomeOverride.
    internal static string? ResolveOpenTapHome(string? flag, IAuthoringPreferencesStore? store = null)
    {
        if (!string.IsNullOrWhiteSpace(flag))
        {
            return flag;
        }

        try
        {
            var prefs = store ?? new AuthoringPreferencesStore();
            if (store is null)
            {
                prefs.Load();
            }

            return string.IsNullOrWhiteSpace(prefs.Current.OpenTapHomeOverride)
                ? null
                : prefs.Current.OpenTapHomeOverride;
        }
        catch (AuthoringPreferencesException)
        {
            return null;
        }
    }

    private enum AuthoringCliCommand
    {
        Help,
        Bootstrap,
        Validate,
        Pack,
        Compat,
        EvalFormulas,
        LockPackages,
    }
}
