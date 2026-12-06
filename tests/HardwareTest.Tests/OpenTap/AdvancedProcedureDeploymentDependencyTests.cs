using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;
using HardwareTest.Core.IO;
using HardwareTest.Core.Settings;
using HardwareTest.Examples.AdvancedProcedure;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Host.Worker;
using HardwareTest.Tests.Fixtures;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

[Collection("OpenTapSerial")]
public sealed class AdvancedProcedureDeploymentDependencyTests
{
    [Theory]
    [InlineData("advanced-procedure.TapPlan")]
    [InlineData("advanced-procedure.program.json")]
    public void Oversize_program_inputs_are_refused_before_any_destination_mutation(string oversized)
    {
        using var source = new TempDataDirectory(); using var app = new TempDataDirectory(); using var data = new TempDataDirectory();
        _ = Directory.CreateDirectory(Path.Combine(source.Path, "tables", "advanced-procedure"));
        foreach (var file in new[] { "advanced-procedure.TapPlan", "advanced-procedure.program.json", "tables/advanced-procedure/station.json", "tables/advanced-procedure/tests.json" })
            File.WriteAllText(Path.Combine(source.Path, file), "{}");
        using (var input = File.OpenWrite(Path.Combine(source.Path, oversized))) input.SetLength(16000001);
        _ = Assert.Throws<InvalidDataException>(() => ProcedureWorkspace.Stage(source.Path, app.Path, data.Path));
        Assert.Empty(Directory.EnumerateFileSystemEntries(app.Path)); Assert.Empty(Directory.EnumerateFileSystemEntries(data.Path));
    }

    [Fact]
    public void Payload_capture_rejects_oversize_files_before_reading_and_requires_the_native_serial_shim()
    {
        using var input = new TempDataDirectory();
        foreach (var file in new[] { "HardwareTest.Examples.AdvancedProcedure.dll", "InstrumentComponents.IO.dll",
            "InstrumentComponents.Analysis.dll", "System.IO.Ports.dll", "INSTRUMENT-COMPONENTS-NOTICE.txt" })
        {
            File.WriteAllText(Path.Combine(input.Path, file), "fixture");
        }

        using (var oversized = File.OpenWrite(Path.Combine(input.Path, "HardwareTest.Examples.AdvancedProcedure.dll")))
            oversized.SetLength(16000001);
        _ = Assert.Throws<InvalidDataException>(() => ProcedureWorkspace.CapturePluginPayload(input.Path));
        File.WriteAllText(Path.Combine(input.Path, "HardwareTest.Examples.AdvancedProcedure.dll"), "fixture");
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            _ = Assert.Throws<FileNotFoundException>(() => ProcedureWorkspace.CapturePluginPayload(input.Path));
    }

    [Fact]
    public void Failed_plugin_directory_commit_preserves_the_existing_destination()
    {
        using var app = new TempDataDirectory();
        using var data = new TempDataDirectory();
        var parent = PluginDirectoryTrust.TrustedRoot(data.Path);
        _ = Directory.CreateDirectory(parent);
        var destination = Path.Combine(parent, "AdvancedProcedure");
        File.WriteAllText(destination, "existing destination");
        var source = Path.Combine(RepositoryRoot(), "examples", "AdvancedProcedure", "Program");
        _ = Assert.Throws<IOException>(() => ProcedureWorkspace.Stage(source, app.Path, data.Path));
        Assert.Equal("existing destination", File.ReadAllText(destination));
        Assert.Empty(Directory.GetDirectories(parent));
    }

    [Fact]
    public void A_competing_stage_refuses_before_mutating_program_files()
    {
        using var app = new TempDataDirectory(); using var data = new TempDataDirectory();
        var programs = Path.Combine(app.Path, "Programs"); _ = Directory.CreateDirectory(programs);
        var plan = Path.Combine(programs, "advanced-procedure.TapPlan"); File.WriteAllText(plan, "prior program");
        using var held = new FileStream(Path.Combine(app.Path, ".AdvancedProcedure.stage.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var source = Path.Combine(RepositoryRoot(), "examples", "AdvancedProcedure", "Program");
        _ = Assert.Throws<IOException>(() => ProcedureWorkspace.Stage(source, app.Path, data.Path));
        Assert.Equal("prior program", File.ReadAllText(plan));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Plugin_commit_failure_restores_the_old_directory_or_retains_its_backup_and_all_errors(bool rollbackFails, bool cleanupFails)
    {
        using var data = new TempDataDirectory();
        var destination = Path.Combine(data.Path, "plugin"); _ = Directory.CreateDirectory(destination);
        File.WriteAllText(Path.Combine(destination, "old.dll"), "prior payload");
        var io = new FailingDirectoryOperations(rollbackFails, cleanupFails);
        var failure = Assert.ThrowsAny<Exception>(() => ProcedureWorkspace.PublishPluginPayload(destination, [new("new.dll", [1, 2])], io));
        var faults = failure is AggregateException aggregate ? aggregate.Flatten().InnerExceptions.ToArray() : [failure];
        Assert.Contains(io.CommitFailure, faults);
        Assert.Equal(rollbackFails, faults.Contains(io.RollbackFailure));
        Assert.Equal(cleanupFails, faults.Contains(io.CleanupFailure));
        Assert.Equal(rollbackFails, !Directory.Exists(destination));
        var oldDirectory = rollbackFails ? Assert.Single(Directory.GetDirectories(data.Path, ".AdvancedProcedure.previous-*")) : destination;
        Assert.Equal("prior payload", File.ReadAllText(Path.Combine(oldDirectory, "old.dll")));
        if (rollbackFails) Assert.Contains(oldDirectory, failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Backup_cleanup_failure_reports_that_the_new_payload_was_committed()
    {
        using var data = new TempDataDirectory();
        var destination = Path.Combine(data.Path, "plugin"); _ = Directory.CreateDirectory(destination);
        File.WriteAllText(Path.Combine(destination, "old.dll"), "prior payload");
        var io = new FailingDirectoryOperations(false, true, commitFails: false);
        var failure = Assert.Throws<IOException>(() => ProcedureWorkspace.PublishPluginPayload(destination, [new("new.dll", [1, 2])], io));
        Assert.Contains("IS installed", failure.Message, StringComparison.Ordinal);
        Assert.Same(io.CleanupFailure, failure.InnerException);
        Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(Path.Combine(destination, "new.dll")));
        _ = Assert.Single(Directory.GetDirectories(data.Path, ".AdvancedProcedure.previous-*"));
    }

    private sealed class FailingDirectoryOperations(bool rollbackFails, bool cleanupFails, bool commitFails = true) : ProcedureWorkspace.IDirectoryOperations
    {
        internal readonly IOException CommitFailure = new("commit failure");
        internal readonly IOException RollbackFailure = new("rollback failure");
        internal readonly IOException CleanupFailure = new("cleanup failure");
        private int _moves;
        public void Move(string source, string destination)
        {
            _moves++;
            if (_moves == 2 && commitFails) throw CommitFailure;
            if (_moves == 3 && rollbackFails) throw RollbackFailure;
            Directory.Move(source, destination);
        }
        public void Delete(string directory)
        {
            if (cleanupFails) throw CleanupFailure;
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Runner_delivery_routes_include_helpers_notice_and_load_in_a_cold_worker(bool package)
    {
        using var app = new TempDataDirectory();
        using var data = new TempDataDirectory();
        var source = Path.Combine(RepositoryRoot(), "examples", "AdvancedProcedure", "Program");
        string plugin, plan;
        if (package)
        {
            using var workspace = new TempDataDirectory();
            ProcedureWorkspace.Create(source, workspace.Path);
            using var archive = ZipFile.OpenRead(Assert.Single(Directory.GetFiles(workspace.Path, "*.TapPackage")));
            var metadata = archive.Entries.Single(entry => entry.Name == "package.xml");
            using var xml = metadata.Open();
            var document = XDocument.Load(xml);
            XNamespace ns = "http://opentap.io/schemas/package";
            Assert.Equal(RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(), document.Root!.Attribute("Architecture")!.Value);
            using var bundled = new ZipArchive(PublishedInstrumentComponents.OpenArchive(), ZipArchiveMode.Read);
            using var bundledMetadata = bundled.Entries.Single(entry => entry.Name == "package.xml").Open();
            var selectedVersion = XDocument.Load(bundledMetadata).Root!.Attribute("Version")!.Value;
            Assert.Equal(selectedVersion, document.Root.Element(ns + "Dependencies")!.Elements(ns + "PackageDependency")
                .Single(dependency => dependency.Attribute("Package")!.Value == PublishedInstrumentComponents.PackageName).Attribute("Version")!.Value);
            using var manifest = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(workspace.Path, "authoring.json")));
            Assert.Equal(selectedVersion, manifest.RootElement.GetProperty("dependencies").EnumerateArray()
                .Single(dependency => dependency.GetProperty("package").GetString() == PublishedInstrumentComponents.PackageName).GetProperty("version").GetString());
            plugin = Path.Combine(PluginDirectoryTrust.TrustedRoot(data.Path), "AdvancedProcedure");
            _ = Directory.CreateDirectory(plugin);
            foreach (var file in document.Root!.Element(ns + "Files")!.Elements(ns + "File"))
            {
                var entry = archive.GetEntry(file.Attribute("Path")!.Value)!;
                using var input = entry.Open();
                using var bytes = new MemoryStream(); input.CopyTo(bytes);
                var content = bytes.ToArray();
                Assert.Equal(Convert.ToHexString(SHA1.HashData(content)), file.Element(ns + "Hash")!.Value);
                File.WriteAllBytes(Path.Combine(plugin, entry.Name), content);
            }
            Assert.Equal(archive.Entries.Count - 1, Directory.GetFiles(plugin).Length);
            // Load before disposing the real generated workspace.
            plan = Path.Combine(workspace.Path, "plans", "advanced-procedure.TapPlan");
            AssertPayload(plugin);
            await LoadInColdWorker(data.Path, plugin, plan);
        }
        else
        {
            plugin = ProcedureWorkspace.Stage(source, app.Path, data.Path);
            File.WriteAllText(Path.Combine(plugin, "obsolete.dll"), "previous payload");
            Assert.Equal(plugin, ProcedureWorkspace.Stage(source, app.Path, data.Path));
            Assert.False(File.Exists(Path.Combine(plugin, "obsolete.dll")));
            plan = Path.Combine(app.Path, "Programs", "advanced-procedure.TapPlan");
            AssertPayload(plugin);
            await LoadInColdWorker(data.Path, plugin, plan);
        }
    }

    private static void AssertPayload(string plugin)
    {
        foreach (var file in new[] { "HardwareTest.Examples.AdvancedProcedure.dll", "InstrumentComponents.IO.dll",
            "InstrumentComponents.Analysis.dll", "System.IO.Ports.dll", "INSTRUMENT-COMPONENTS-NOTICE.txt" })
        {
            Assert.Equal(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, file)), File.ReadAllBytes(Path.Combine(plugin, file)));
        }

        var native = OperatingSystem.IsLinux() ? "libSystem.IO.Ports.Native.so" : OperatingSystem.IsMacOS() ? "libSystem.IO.Ports.Native.dylib" : null;
        if (native is not null)
            Assert.Equal(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, native)), File.ReadAllBytes(Path.Combine(plugin, native)));
    }

    private static async Task LoadInColdWorker(string data, string plugin, string plan)
    {
        using var client = NewColdWorker(data, plugin);
        await client.LoadPlanAsync(plan).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(plan, client.LoadedPlanPath); Assert.NotEmpty(client.StepTree);
    }

    private static string RepositoryRoot()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Directory.Build.props"))) root = root.Parent;
        Assert.NotNull(root);
        return root.FullName;
    }

    private static OpenTapWorkerClient NewColdWorker(string data, string plugin)
    {
        var configuration = typeof(AdvancedProcedureDeploymentDependencyTests).Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration;
        var workerDirectory = Path.Combine(RepositoryRoot(), "src", "HardwareTest.OpenTap.Worker", "bin", configuration, "net10.0", RuntimeInformation.RuntimeIdentifier);
        var worker = Path.Combine(workerDirectory, OperatingSystem.IsWindows() ? "HardwareTest.OpenTap.Worker.exe" : "HardwareTest.OpenTap.Worker");
        Assert.True(File.Exists(worker), "Build the production Worker before running this cold-process regression.");
        Assert.False(File.Exists(Path.Combine(workerDirectory, "InstrumentComponents.IO.dll")), "The production Worker must keep this optional dependency outside its own payload.");
        Assert.False(File.Exists(Path.Combine(workerDirectory, "InstrumentComponents.Analysis.dll")));
        return new OpenTapWorkerClient(new AppSettings
        {
            UseMockVisa = true,
            CrashEnabled = false,
            DataDirectory = data,
            OpenTapPluginDirectories = [plugin]
        }, executablePath: worker);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cold_worker_requires_the_examples_optional_helpers_beside_its_plugin(bool includeHelpers)
    {
        using var data = new TempDataDirectory();
        var plugin = Path.Combine(PluginDirectoryTrust.TrustedRoot(data.Path), "AdvancedProcedure"); _ = Directory.CreateDirectory(plugin);
        var files = new List<string> { "HardwareTest.Examples.AdvancedProcedure.dll", "System.IO.Ports.dll" };
        if (includeHelpers) files.AddRange(["InstrumentComponents.IO.dll", "InstrumentComponents.Analysis.dll"]);
        foreach (var file in files) File.Copy(Path.Combine(AppContext.BaseDirectory, file), Path.Combine(plugin, file));
        using var client = NewColdWorker(data.Path, plugin);
        var plan = Path.Combine(RepositoryRoot(), "examples", "AdvancedProcedure", "Program", "advanced-procedure.TapPlan");
        if (includeHelpers)
        {
            await client.LoadPlanAsync(plan).WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(plan, client.LoadedPlanPath); Assert.NotEmpty(client.StepTree);
        }
        else
        {
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => client.LoadPlanAsync(plan).WaitAsync(TimeSpan.FromSeconds(30)));
            Assert.Contains("InstrumentComponents.IO", failure.Message, StringComparison.Ordinal);
        }
    }
}
