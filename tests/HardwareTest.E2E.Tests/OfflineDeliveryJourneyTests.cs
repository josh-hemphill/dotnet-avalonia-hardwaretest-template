using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using HardwareTest.Authoring;
using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.OfflineDependencyFixture;
using HardwareTest.OfflinePluginFixture;
using HardwareTest.MachinePolicy;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Host.Worker;
using HardwareTest.OpenTap.Plugins.Basic;
using OpenTap;
using Xunit;

namespace HardwareTest.E2E.Tests;

/// Run with the standalone xUnit executable in the network-disabled sandbox.
/// Persistent artifacts let independent reviewers inspect the exact transferred program.
public sealed class OfflineDeliveryJourneyTests
{
    public static bool Enabled => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("HT_OFFLINE_BENCH_JOURNEY"));

    [Fact(SkipUnless = nameof(Enabled), Skip = "Set HT_OFFLINE_BENCH_JOURNEY to a fresh evidence directory; run without network access.")]
    public async Task Authored_program_and_transitive_plugin_transfer_install_execute_and_report_without_source_caches()
    {
        var root = Path.GetFullPath(Environment.GetEnvironmentVariable("HT_OFFLINE_BENCH_JOURNEY")!);
        Assert.False(Directory.Exists(root), "Use a fresh evidence directory so prior artifacts cannot satisfy this journey.");
        _ = Directory.CreateDirectory(root);
        var repository = Repository();
        var configuration = Path.GetRelativePath(Path.Combine(repository, "tests", "HardwareTest.E2E.Tests", "bin"), AppContext.BaseDirectory).Split(Path.DirectorySeparatorChar)[0];
        var rid = System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier;
        var releasedBaseline = Environment.GetEnvironmentVariable("HT_OFFLINE_OPERATOR_BASELINE")
            ?? Path.Combine(repository, "src", "HardwareTest", "bin", configuration, "net10.0", rid);
        var executableName = OperatingSystem.IsWindows() ? "HardwareTest.exe" : "HardwareTest";
        var originalRuntime = Snapshot(releasedBaseline);
        Assert.True(File.Exists(Path.Combine(releasedBaseline, executableName)));
        Assert.True(File.Exists(Path.Combine(releasedBaseline, "offline-bench-capability.json")));
        Assert.False(File.Exists(Path.Combine(releasedBaseline, "OfflineBench.DeliveryFixture.dll")));
        Assert.False(File.Exists(Path.Combine(releasedBaseline, "OfflineBench.ValueFixture.dll")));
        var baseline = Path.Combine(root, "provisioned-baseline");
        Copy(releasedBaseline, baseline);
        ProvisionFixture(AppContext.BaseDirectory, baseline);
        var baselineExe = Path.Combine(baseline, executableName);
        var fixtureAssembly = Path.Combine(baseline, "HardwareTest.OpenTap.WorkerFixture.dll");
        Assert.True(File.Exists(baselineExe));
        Assert.True(File.Exists(fixtureAssembly));
        Assert.True(File.Exists(Path.Combine(baseline, "offline-bench-capability.json")));
        Assert.False(File.Exists(Path.Combine(baseline, "OfflineBench.DeliveryFixture.dll")));
        Assert.False(File.Exists(Path.Combine(baseline, "OfflineBench.ValueFixture.dll")));
        var provisionedRuntime = Snapshot(baseline);
        var priorData = Path.Combine(root, "original-station-data"); _ = Directory.CreateDirectory(priorData);
        File.WriteAllText(Path.Combine(priorData, "credentials.json"), "Original station credential sentinel — must never be copied.");
        _ = Directory.CreateDirectory(Path.Combine(priorData, "bench-references"));
        File.WriteAllText(Path.Combine(priorData, "bench-references", "golden.json"), "Original qualification sentinel.");
        var originalData = Snapshot(priorData);

        var workspaceRoot = Path.Combine(root, "authoring"); _ = Directory.CreateDirectory(workspaceRoot);
        var manifest = JsonSerializer.Deserialize(File.ReadAllText(Path.Combine(repository, "plans", "opentap", "authoring.json")),
            AuthoringJsonContext.Default.AuthoringManifest)!;
        manifest.Dependencies.Add(new() { Package = "Offline Delivery Fixture", Version = "^1.0.0" });
        var bootstrapManifest = JsonSerializer.Deserialize(JsonSerializer.Serialize(manifest, AuthoringJsonContext.Default.AuthoringManifest),
            AuthoringJsonContext.Default.AuthoringManifest)!;
        _ = bootstrapManifest.Dependencies.RemoveAll(dependency => dependency.Package == "Offline Delivery Fixture");
        File.WriteAllText(Path.Combine(workspaceRoot, "authoring.json"), JsonSerializer.Serialize(bootstrapManifest, AuthoringJsonContext.Default.AuthoringManifest));
        var authoringExe = Path.Combine(repository, "src", "HardwareTest.Authoring", "bin", configuration, "net10.0", rid,
            OperatingSystem.IsWindows() ? "HardwareTest.Authoring.exe" : "HardwareTest.Authoring");
        var home = new OpenTapHome(Path.Combine(workspaceRoot, ".authoring", "opentap"));
        var (Exit, Output) = await Command(authoringExe, ["--bootstrap", workspaceRoot, "--offline", "--opentap-home", home.Root],
            Path.Combine(root, "authoring-workstation-config"));
        File.WriteAllText(Path.Combine(root, "authoring-preparation.log"), Output);
        Assert.True(Exit == 0, Output);
        File.WriteAllText(Path.Combine(workspaceRoot, "authoring.json"), JsonSerializer.Serialize(manifest, AuthoringJsonContext.Default.AuthoringManifest));
        var archiveFolder = Path.Combine(workspaceRoot, "manual-archives"); _ = Directory.CreateDirectory(archiveFolder);
        Archive(archiveFolder, "Offline Delivery Fixture", typeof(OfflineProofStep).Assembly.Location,
            [("Offline Delivery Dependency", "^1.0.0"), ("OpenTAP", "^9.32.2")]);
        Archive(archiveFolder, "Offline Delivery Dependency", typeof(OfflineValue).Assembly.Location, []);

        const string planId = "offline-delivery-voltage";
        var freshData = Path.Combine(root, "new-station-data");
        var proofFile = Path.Combine(freshData, "executed-payload.txt");
        var step = new OfflineProofStep { Name = "Acquire offline delivery voltage", ProofPath = proofFile };
        var seed = new TestPlan(); seed.ChildTestSteps.Add(step);
        var rawPath = Path.Combine(root, "raw-source.TapPlan"); seed.Save(rawPath);
        var raw = XDocument.Load(rawPath).Descendants().Single(element => element.Name.LocalName == "TestStep");
        var draft = new ProgramDraft(planId, new ProgramSidecar { DisplayName = "Offline delivery voltage", SelectionIncludesCleanup = false },
            [new InstrumentRef("Offline mock DMM", typeof(MockDmmInstrument).FullName!, "MOCK::OFFLINE-DELIVERY")], [],
            [new RawStepNode(typeof(OfflineProofStep).FullName!, raw.ToString(SaveOptions.DisableFormatting)) { NodeId = step.Id }],
            new CleanupPolicy(true, ["Offline mock DMM"]));
        var planPath = Path.Combine(workspaceRoot, planId + ".TapPlan");
        new PlanCompiler([Path.GetDirectoryName(typeof(OfflineProofStep).Assembly.Location)!]).Save(draft, planPath);
        new AuthoringDocumentStore(workspaceRoot).Save(AuthoringDocumentDto.FromDraft(draft, revision: 1,
            compiledPlanHash: AuthoringDocumentStore.ComputeHash(planPath), compiledSidecarHash: AuthoringDocumentStore.ComputeHash(Path.ChangeExtension(planPath, ".program.json"))));
        var workspace = AuthoringWorkspaceLoader.Load(workspaceRoot);
        var approval = HomePolicy(root, home.Root);
        var prepared = OfflineBenchBundleExporter.Export(workspace, planId, Path.Combine(root, "prepared"),
            new OfflineBenchExportOptions(OfflineBenchBundle.CurrentOS, OfflineBenchBundle.CurrentArchitecture,
                archiveFolder, home.Root, DownloadMissing: false) { ApprovalPolicy = approval });
        var transferred = Path.Combine(root, "transferred-bundle"); Copy(prepared.Directory, transferred);
        var transferBefore = Snapshot(transferred);
        var installation = Path.Combine(root, "new-operator");
        var benchPolicy = BenchPolicy(root, baseline, installation, transferred, approveBundle: true);
        var revokedPolicy = BenchPolicy(root, baseline, installation, transferred, approveBundle: false);
        var missingPolicy = Path.Combine(root, "missing-machine-policy.json");
        // The bench receives only the transferred bundle, not the authoring workspace/cache.
        Directory.Move(workspaceRoot, Path.Combine(root, "source-unavailable"));
        Assert.False(Directory.Exists(archiveFolder)); Assert.False(Directory.Exists(home.Root));

        var missing = await OperatorCommand(fixtureAssembly, missingPolicy, baseline,
            ["--check-offline-bundle", transferred], priorData);
        Assert.NotEqual(0, missing.Exit); Same(originalData, priorData);
        var missingApp = Path.Combine(root, "missing-policy-operator");
        var missingData = Path.Combine(root, "missing-policy-data");
        var missingInstall = await OperatorCommand(fixtureAssembly, missingPolicy, baseline,
            ["--install-offline-bundle", transferred, "--destination", missingApp, "--data-directory", missingData], priorData);
        Assert.NotEqual(0, missingInstall.Exit);
        Assert.False(Directory.Exists(missingApp)); Assert.False(Directory.Exists(missingData)); Same(originalData, priorData);
        var revoked = await OperatorCommand(fixtureAssembly, revokedPolicy, baseline,
            ["--check-offline-bundle", transferred], priorData);
        Assert.NotEqual(0, revoked.Exit); Same(originalData, priorData);
        var revokedApp = Path.Combine(root, "revoked-policy-operator");
        var revokedData = Path.Combine(root, "revoked-policy-data");
        var revokedInstall = await OperatorCommand(fixtureAssembly, revokedPolicy, baseline,
            ["--install-offline-bundle", transferred, "--destination", revokedApp, "--data-directory", revokedData], priorData);
        Assert.NotEqual(0, revokedInstall.Exit);
        Assert.False(Directory.Exists(revokedApp)); Assert.False(Directory.Exists(revokedData)); Same(originalData, priorData);

        var check = await OperatorCommand(fixtureAssembly, benchPolicy, baseline,
            ["--check-offline-bundle", transferred], priorData);
        File.WriteAllText(Path.Combine(root, "check.log"), check.Output);
        Assert.True(check.Exit == 0, check.Output); Same(originalData, priorData);
        Assert.Contains("Loaded execution engine: " + OpenTapBuildInfo.ExecutionEngineIdentity, check.Output, StringComparison.Ordinal);
        var install = await OperatorCommand(fixtureAssembly, benchPolicy, baseline,
            ["--install-offline-bundle", transferred, "--destination", installation, "--data-directory", freshData], priorData);
        File.WriteAllText(Path.Combine(root, "install.log"), install.Output);
        Assert.True(install.Exit == 0, install.Output);
        var newExe = Path.Combine(installation, executableName);
        var installedFixture = Path.Combine(installation, Path.GetFileName(fixtureAssembly));
        Assert.True(File.Exists(newExe));
        Assert.True(File.Exists(installedFixture));
        var config = await OperatorCommand(installedFixture, benchPolicy, installation, ["--print-config"], priorData);
        File.WriteAllText(Path.Combine(root, "bound-startup.log"), config.Output);
        Assert.True(config.Exit == 0, config.Output); Assert.Contains(freshData, config.Output, StringComparison.Ordinal);
        var refused = await OperatorCommand(installedFixture, benchPolicy, installation,
            ["--data-directory", priorData, "--print-config"], priorData);
        Assert.NotEqual(0, refused.Exit); Same(originalData, priorData);
        var missingLaunch = await OperatorCommand(installedFixture, missingPolicy, installation, ["--print-config"], priorData);
        Assert.NotEqual(0, missingLaunch.Exit); Same(originalData, priorData);
        var revokedLaunch = await OperatorCommand(installedFixture, revokedPolicy, installation, ["--print-config"], priorData);
        Assert.NotEqual(0, revokedLaunch.Exit); Same(originalData, priorData);
        var missingWorker = await Command(DotNetHost(),
            [installedFixture, "--offline-journey-worker", missingPolicy, installation], priorData);
        Assert.NotEqual(0, missingWorker.Exit); Same(originalData, priorData);
        var revokedWorker = await Command(DotNetHost(),
            [installedFixture, "--offline-journey-worker", revokedPolicy, installation], priorData);
        Assert.NotEqual(0, revokedWorker.Exit); Same(originalData, priorData);
        var installedPlan = Path.Combine(installation, "Programs", planId, planId + ".TapPlan");
        var catalog = Assert.Single(ProgramCatalog.Enumerate([Path.Combine(installation, "Programs")]), program => program.Id == planId);
        Assert.Equal(installedPlan, catalog.Path);
        Assert.Equal(prepared.Manifest.Files.Single(file => file.Path == $"Programs/{planId}/{planId}.TapPlan").Sha256,
            BenchProgramHandoff.Hash(File.ReadAllBytes(installedPlan)));
        var settings = new AppSettings { UseMockVisa = true, CrashEnabled = false, EmbedPlotsInReport = false, DataDirectory = freshData };
        using var worker = new OpenTapWorkerClient(settings, executablePath: DotNetHost());
        worker.SetExecutableArguments(installedFixture, "--offline-journey-worker", benchPolicy, installation);
        await worker.LoadPlanAsync(installedPlan);
        var outcome = await worker.RunAsync().WaitAsync(TimeSpan.FromSeconds(90));
        Assert.True(outcome.Result == RunResult.Passed, outcome.ErrorMessage);
        var proof = File.ReadAllLines(proofFile);
        Assert.Equal(Path.Combine(installation, "OfflineBench.DeliveryFixture.dll"), proof[0]);
        Assert.Equal(Path.Combine(installation, "OfflineBench.ValueFixture.dll"), proof[1]);
        Assert.Equal("1.25", proof[2]);
        Assert.Equal(Path.Combine(installation, "OpenTap.dll"), proof[3]);
        Assert.Equal(OpenTapBuildInfo.ExecutionEngineIdentity, proof[4]);
        var installedCheck = await OperatorCommand(installedFixture, benchPolicy, installation,
            ["--check-offline-bundle", transferred], priorData);
        File.WriteAllText(Path.Combine(root, "installed-check.log"), installedCheck.Output);
        Assert.True(installedCheck.Exit == 0, installedCheck.Output);
        Assert.Contains("Loaded execution engine: " + proof[4], installedCheck.Output, StringComparison.Ordinal);
        var record = new TestRunRecord
        {
            RunId = outcome.RunId,
            PlanId = planId,
            PlanName = outcome.PlanName,
            DutSerial = "OFFLINE-MOCK-UNIT",
            OperatorName = "Offline delivery reviewer",
            StartedAt = outcome.StartedAt,
            CompletedAt = outcome.CompletedAt,
            Result = outcome.Result,
            ExecutionScope = RunExecutionScopes.FullSuite,
            Samples = outcome.Samples,
            Events = outcome.Events,
            Steps = outcome.Steps,
        };
        var runs = new FileRunStore(Path.Combine(freshData, "runs")); await runs.SaveAsync(record);
        using var reports = new TypstReportService(runs, settings);
        var pdf = await reports.GeneratePdfAsync(record); Assert.True(new FileInfo(pdf).Length > 1000);
        Assert.Equal(RunResult.Passed, (await runs.LoadAsync(record.RunId))!.Result);
        Same(originalRuntime, releasedBaseline); Same(provisionedRuntime, baseline);
        Same(originalData, priorData); Same(transferBefore, transferred);
        File.WriteAllText(Path.Combine(root, "journey-passed.txt"), $"Plan {planId}\nRun {record.RunId}\nReport {pdf}\nPlugin {proof[0]}\nDependency {proof[1]}\nValue {proof[2]}\nEngine {proof[3]}\nIdentity {proof[4]}\n");
    }

    private static string Repository()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "dirs.proj"))) return directory.FullName;
        throw new InvalidOperationException("The joined proof requires the built repository workspace.");
    }

    private static MachinePolicySnapshot HomePolicy(string root, string home)
    {
        var installation = Path.Combine(root, "fixture-policy-installation");
        var policy = new MachinePolicyV1
        {
            SchemaVersion = 1,
            StationId = "offline-journey-fixture",
            StationMode = MachinePolicyStore.ProductionMode,
            InstallationDirectory = installation,
            Backend = "fixture",
            ModulePath = Path.Combine(installation, "module.dll"),
            ModuleSha256 = new string('1', 64),
            ApprovedSigners = ["fixture-release"],
            AuthoringPins =
            [
                new()
                {
                    ReleaseSha256 = new string('2', 64),
                    RuntimeIdentifier = "fixture-rid",
                    BuildHostSha256 = new string('3', 64),
                    ToolSha256 = new string('4', 64),
                    StageSha256 = new string('6', 64),
                    RuntimeSha256 = new string('5', 64),
                    HomeSha256 = MachinePolicyInventory.HashHome(home),
                    Signer = "fixture-release",
                },
            ],
        };
        return MachinePolicyStore.ParseForTests(
            JsonSerializer.SerializeToUtf8Bytes(policy, MachinePolicyJsonContext.Default.MachinePolicyV1));
    }

    private static string BenchPolicy(string root, string baseline, string installation, string bundle,
        bool approveBundle)
    {
        var manifestBytes = File.ReadAllBytes(Path.Combine(bundle, OfflineBenchBundle.ManifestFileName));
        var manifest = JsonSerializer.Deserialize(manifestBytes, OfflineBenchJsonContext.Default.OfflineBenchBundleManifest)!;
        const string moduleName = "HardwareTest.OpenTap.Host.dll";
        var policy = new MachinePolicyV1
        {
            SchemaVersion = 1,
            StationId = "offline-journey-fixture",
            StationMode = MachinePolicyStore.ProductionMode,
            InstallationDirectory = Path.GetFullPath(installation),
            Backend = "fixture",
            ModulePath = Path.Combine(Path.GetFullPath(installation), moduleName),
            ModuleSha256 = BenchProgramHandoff.Hash(File.ReadAllBytes(Path.Combine(baseline, moduleName))),
            ApprovedSigners = ["fixture-release"],
            OfflineBundlePins = approveBundle ?
            [
                new()
                {
                    ManifestSha256 = BenchProgramHandoff.Hash(manifestBytes),
                    Signer = "fixture-release",
                    TargetOS = manifest.TargetOS,
                    TargetArchitecture = manifest.TargetArchitecture,
                    RequiredOperatorBuild = manifest.RequiredOperatorBuild,
                },
            ] : [],
        };
        var path = Path.Combine(root, approveBundle ? "approved-machine-policy.json" : "revoked-machine-policy.json");
        File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(policy, MachinePolicyJsonContext.Default.MachinePolicyV1));
        return path;
    }

    private static void Archive(string folder, string package, string assembly, (string Name, string Range)[] dependencies)
    {
        using var archive = ZipFile.Open(Path.Combine(folder, package + ".TapPackage"), ZipArchiveMode.Create);
        var metadata = new XElement("Package", new XAttribute("Name", package), new XAttribute("Version", "1.0.0"),
            new XAttribute("OS", "Windows,Linux"), new XAttribute("Architecture", "AnyCPU"),
            new XElement("Dependencies", dependencies.Select(value => new XElement("PackageDependency", new XAttribute("Package", value.Name), new XAttribute("Version", value.Range)))),
            new XElement("Files", new XElement("File", new XAttribute("Path", Path.GetFileName(assembly)))));
        using (var writer = new StreamWriter(archive.CreateEntry($"Packages/{package}/package.xml").Open())) writer.Write(metadata);
        _ = archive.CreateEntryFromFile(assembly, Path.GetFileName(assembly));
    }

    private static Dictionary<string, string> Snapshot(string root) => Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
        .ToDictionary(path => Path.GetRelativePath(root, path), path => BenchProgramHandoff.Hash(File.ReadAllBytes(path)), StringComparer.Ordinal);
    private static void Same(Dictionary<string, string> expected, string root)
    {
        var actual = Snapshot(root); Assert.Equal(expected.Count, actual.Count);
        foreach (var item in expected) Assert.Equal(item.Value, actual[item.Key]);
    }
    private static void Copy(string source, string destination)
    {
        _ = Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(destination, Path.GetRelativePath(source, file)); _ = Directory.CreateDirectory(Path.GetDirectoryName(target)!); File.Copy(file, target);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(target, File.GetUnixFileMode(file));
        }
    }

    private static void ProvisionFixture(string buildOutput, string baseline)
    {
        const string name = "HardwareTest.OpenTap.WorkerFixture";
        var files = new[]
        {
            name + ".dll",
            name + ".deps.json",
            name + ".runtimeconfig.json",
        };
        foreach (var file in files)
        {
            var source = Path.Combine(buildOutput, file);
            Assert.True(File.Exists(source), "Missing offline journey process fixture: " + source);
            var destination = Path.Combine(baseline, file);
            File.Copy(source, destination);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(destination, File.GetUnixFileMode(source));
        }

        // The production installer copies only runtime assets declared by the released application.
        // Provision this managed fixture into the isolated clone's dependency inventory without
        // adding a product environment switch or changing the released baseline on the host.
        var depsPath = Path.Combine(baseline, "HardwareTest.deps.json");
        var deps = JsonNode.Parse(File.ReadAllBytes(depsPath))?.AsObject()
            ?? throw new InvalidDataException("The provisioned baseline dependency inventory is empty.");
        foreach (var target in deps["targets"]?.AsObject()
                     ?? throw new InvalidDataException("The provisioned baseline has no dependency targets."))
        {
            var runtime = new JsonObject();
            foreach (var file in files) runtime[file] = new JsonObject();
            target.Value!.AsObject()[name + "/fixture"] = new JsonObject { ["runtime"] = runtime };
        }
        File.WriteAllText(depsPath, deps.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }
    private static async Task<(int Exit, string Output)> Command(string executable, string[] arguments, string originalData)
    {
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = Path.GetDirectoryName(executable)! };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment["XDG_CONFIG_HOME"] = originalData;
        start.Environment["APPDATA"] = originalData;
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(); var errors = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(2));
        return (process.ExitCode, await output + await errors);
    }

    private static string DotNetHost()
    {
        var configured = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured)) return Path.GetFullPath(configured);
        var executable = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(directory, executable);
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
        }
        throw new FileNotFoundException("The offline journey fixture requires the existing .NET host.", executable);
    }

    private static Task<(int Exit, string Output)> OperatorCommand(string fixtureAssembly, string policy,
        string applicationDirectory, string[] arguments, string originalData)
        => Command(DotNetHost(), [fixtureAssembly, "--offline-journey-operator", policy, applicationDirectory, .. arguments], originalData);
}
