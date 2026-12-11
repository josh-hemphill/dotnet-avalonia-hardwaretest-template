using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Plugins.Basic;
using OpenTap;
#if EXTERNAL_PRODUCT
using HardwareTest.Deployment;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
#endif

namespace HardwareTest.Examples.AdvancedProcedure;

internal static class ProcedureWorkspace
{
    private const string JobOrderReport = "reports/job-order.typ";
    private const string LadderReport = "reports/ladder.typ";
    private const string LadderReportLibrary = "reports/lib/fixture/ladder.typ";
    private const string Sidecar = ProcedurePlan.PlanId + ".program.json";
    private const string TableDirectory = "tables/" + ProcedurePlan.PlanId;
    private static readonly string[] Tables = [TableDirectory + "/station.json", TableDirectory + "/tests.json"];
    private const string FixtureDiagram = "prompts/fixture-handoffs.png";

    internal static string Stage(string source, string app, string data)
    {
        var payload = CaptureWorkspacePlugin(source);
        var programFiles = new List<string> { ProcedurePlan.PlanName, Sidecar };
        programFiles.AddRange(Tables);
        if (File.Exists(Path.Combine(source, FixtureDiagram))) programFiles.Add(FixtureDiagram);
        var programPayload = CaptureFiles(source, programFiles);
        var reports = ReportFiles(programPayload.Single(file => file.Name == Sidecar).Bytes);
        programPayload = [.. programPayload, .. CaptureFiles(source, reports, programPayload.Sum(file => file.Bytes.LongLength))];
        var programs = Path.Combine(Path.GetFullPath(app), "Programs");
        var plugins = Path.Combine(Path.GetFullPath(data), "plugins", "AdvancedProcedure");
        using var publication = new StageLocks(Path.GetFullPath(app), Path.GetDirectoryName(plugins)!);
        // Refuse obvious destination conflicts before changing either tree.
        if (File.Exists(plugins) || programPayload.Any(file => Directory.Exists(Path.Combine(programs, file.Name))))
            throw new IOException("A stage destination has the wrong file type.");
        foreach (var file in programPayload)
        {
            var destination = Path.Combine(programs, file.Name);
            _ = Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.WriteAllBytes(destination, file.Bytes);
        }
        PublishPluginPayload(plugins, payload);
        Console.WriteLine($"Staged {Path.GetFullPath(programs)} and {Path.GetFullPath(plugins)}");
        return plugins;
    }

    internal static void Create(string sourceDirectory, string workspace)
    {
        if (Directory.Exists(workspace) && Directory.EnumerateFileSystemEntries(workspace).Any())
            throw new IOException("Choose an empty directory for the example Authoring workspace.");
        var pluginPayload = CaptureWorkspacePlugin(sourceDirectory);
        const string packName = "HardwareTest Advanced Fixture";
        var programPayload = CaptureFiles(sourceDirectory, [ProcedurePlan.PlanName, Sidecar, .. Tables, FixtureDiagram]);
        var reports = ReportFiles(programPayload.Single(file => file.Name == Sidecar).Bytes);
        string[] assets = [.. Tables, FixtureDiagram, .. reports];
        programPayload = [.. programPayload, .. CaptureFiles(sourceDirectory, reports, programPayload.Sum(file => file.Bytes.LongLength))];
        var plans = Path.Combine(workspace, "plans");
        foreach (var file in programPayload)
        {
            var destination = Path.Combine(plans, file.Name);
            _ = Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            using var output = new FileStream(destination, FileMode.CreateNew);
            output.Write(file.Bytes);
        }

        static string Version(Type type)
        {
            return type.Assembly.GetName().Version!.ToString(3);
        }

        var version = Version(typeof(FixtureProcedureStep));
        var dependencies = new[]
        {
            new { package = "OpenTAP", version = Version(typeof(TestPlan)) },
            new { package = "HardwareTest Basic", version = Version(typeof(MockDmmInstrument)) },
            new { package = "HardwareTest Mixins", version = Version(typeof(OpenTap.Plugins.Mixins.PresentationMixinBuilder)) },
            new { package = PublishedInstrumentComponents.PackageName, version = PublishedInstrumentComponents.BundledVersion },
            new { package = packName, version }
        };
        var fileName = $"{packName.Replace(' ', '.')}.{version}.TapPackage";
        var manifest = new
        {
            schemaVersion = 2,
            displayName = "Advanced Fixture Procedure",
            plansDirectory = "plans",
            package = new { name = "Advanced Fixture Programs", version, os = CurrentOperatingSystem() },
            dependencies,
            pluginProjects = new[] { fileName },
            catalogs = new
            {
                hardware = new[]
                {
                    SerialProfile("ac5ae705-5e41-454d-9002-a217260085ad", "Simulated DUT Serial", 115200, 1000),
                    SerialProfile("ac5ae705-5e41-454d-9002-a217260085ae", "Simulation spare serial", 57600, 1250)
                }
            },
            programAssets = new Dictionary<string, string[]> { [ProcedurePlan.PlanId] = assets }
        };
        File.WriteAllText(Path.Combine(workspace, "authoring.json"), JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true, TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver() }) + "\n");
        var payload = pluginPayload.Select(file => (file.Bytes, Entry: $"Packages/{packName}/{file.Name}")).ToArray();
        XNamespace xml = "http://opentap.io/schemas/package";
        var metadata = new XDocument(new XElement(xml + "Package", new XAttribute("Name", packName),
            new XAttribute("Version", version), new XAttribute("Architecture", System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()), new XAttribute("OS", CurrentOperatingSystem()),
            new XElement(xml + "Dependencies", dependencies.Take(dependencies.Length - 1).Select(dep => new XElement(xml + "PackageDependency",
                new XAttribute("Package", dep.package), new XAttribute("Version", dep.version)))),
            new XElement(xml + "Files", payload.Select(file => new XElement(xml + "File", new XAttribute("Path", file.Entry),
                new XElement(xml + "Hash", Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(file.Bytes))))))));
        using var archive = ZipFile.Open(Path.Combine(workspace, fileName), ZipArchiveMode.Create);
        foreach (var (Bytes, Entry) in payload)
        {
            using var output = archive.CreateEntry(Entry).Open(); output.Write(Bytes);
        }
        using var stream = archive.CreateEntry($"Packages/{packName}/package.xml").Open();
        metadata.Save(stream);
    }

    internal sealed record PluginPayload(string Name, byte[] Bytes);
    private sealed class StageLocks : IDisposable
    {
        private readonly FileStream?[] _locks;
        internal StageLocks(params string[] directories)
        {
            var paths = directories.Select(directory => Path.Combine(directory, ".AdvancedProcedure.stage.lock"))
                .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
                .Order(StringComparer.Ordinal).ToArray();
            _locks = new FileStream?[paths.Length];
            try
            {
                for (var index = 0; index < paths.Length; index++)
                {
                    _ = Directory.CreateDirectory(Path.GetDirectoryName(paths[index])!);
                    _locks[index] = new(paths[index], FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                }
            }
            catch { Dispose(); throw; }
        }
        public void Dispose() { foreach (var held in _locks) held?.Dispose(); }
    }

    // File operations are injected only for deterministic real-filesystem
    // commit/rollback failures in tests. The Runner always uses the default.
    internal interface IDirectoryOperations
    {
        void Move(string source, string destination);
        void Delete(string directory);
    }
    private sealed class DirectoryOperations : IDirectoryOperations
    {
        public void Move(string source, string destination) => Directory.Move(source, destination);
        public void Delete(string directory) => Directory.Delete(directory, recursive: true);
    }
    internal static void PublishPluginPayload(string destination, PluginPayload[] payload, IDirectoryOperations? operations = null)
    {
        var io = operations ?? new DirectoryOperations();
        var parent = Path.GetDirectoryName(destination)!;
        _ = Directory.CreateDirectory(parent);
        var temporary = Path.Combine(parent, ".AdvancedProcedure.stage-" + Guid.NewGuid().ToString("N"));
        var previous = Path.Combine(parent, ".AdvancedProcedure.previous-" + Guid.NewGuid().ToString("N"));
        var movedPrevious = false; var committed = false; Exception? failure = null;
        try
        {
            _ = Directory.CreateDirectory(temporary);
            foreach (var file in payload)
            {
                var path = Path.Combine(temporary, file.Name);
                _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllBytes(path, file.Bytes);
            }
            if (Directory.Exists(destination)) { io.Move(destination, previous); movedPrevious = true; }
            io.Move(temporary, destination); committed = true;
        }
        catch (Exception error)
        {
            failure = error;
            if (movedPrevious)
            {
                try { io.Move(previous, destination); }
                catch (Exception rollback)
                {
                    failure = new AggregateException("Plugin commit failed; restore also failed. Previous payload retained at " + previous, error, rollback);
                }
            }
        }
        // Preserve original and recovery failures if temporary cleanup fails.
        try { if (Directory.Exists(temporary)) io.Delete(temporary); }
        catch (Exception cleanup)
        {
            failure = failure is null ? cleanup : new AggregateException("Plugin publication and temporary cleanup failed at " + temporary + "; " + failure.Message, failure, cleanup);
        }
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        if (committed && movedPrevious)
        {
            try { io.Delete(previous); }
            catch (Exception cleanup)
            {
                throw new IOException("New plugin payload IS installed. Previous payload cleanup failed; backup retained at " + previous, cleanup);
            }
        }
    }

    private static PluginPayload[] CaptureWorkspacePlugin(string programDirectory)
    {
#if EXTERNAL_PRODUCT
        var root = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(programDirectory)))!;
        var recipePath = Path.Combine(root, "station-deployment.json");
        using var recipeStream = File.OpenRead(recipePath);
        var recipe = JsonSerializer.Deserialize(recipeStream, StationDeploymentJson.Default.StationRecipe)
            ?? throw new InvalidDataException("The product station recipe is empty.");
        if (recipe.ProgramId != ProcedurePlan.PlanId)
            throw new InvalidDataException("Use the station recipe that belongs to this product.");

        var rid = RuntimeInformation.RuntimeIdentifier;
        var destinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var identities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var plugin = typeof(FixtureProcedureStep).Assembly.GetName().Name;
        var payload = new List<PluginPayload>();
        long bytes = 0;
        foreach (var file in recipe.PluginFiles.Where(file => file.Rid is null || file.Rid == rid))
        {
            const string productPrefix = "AdvancedProcedure/";
            if (!file.Destination.StartsWith(productPrefix, StringComparison.Ordinal))
                throw new InvalidDataException("Product plugin destinations must be inside the product plugin directory.");
            var name = file.Destination[productPrefix.Length..];
            if (!destinations.Add(name) || name.Split('/').Any(segment =>
                    segment is "" or "." or ".." || segment != segment.Trim() || segment.EndsWith('.')
                    || segment.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('.' or '-' or '_' or ' '))))
            {
                throw new InvalidDataException("Product plugin destinations must be unique portable relative paths.");
            }
            var source = Path.GetFullPath(file.Source, root);
            var relative = Path.GetRelativePath(root, source);
            if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new InvalidDataException("Product plugin files must come from inside the product repository.");
            for (string? path = source; path is not null && path != root; path = Path.GetDirectoryName(path))
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Product plugin files cannot cross a symbolic link.");
            }
            using var input = File.OpenRead(source);
            if (input.Length > 16000000 || input.Length > 32000000 - bytes)
                throw new InvalidDataException("The product plugin payload exceeds the supported bound.");
            var content = new byte[checked((int)input.Length)];
            input.ReadExactly(content);
            if (input.ReadByte() != -1) throw new IOException("A product plugin file grew during capture.");
            if (name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                var basename = Path.GetFileNameWithoutExtension(name);
                using var pe = new PEReader(new MemoryStream(content, writable: false));
                var metadata = pe.HasMetadata ? pe.GetMetadataReader() : null;
                var identity = metadata is { IsAssembly: true } ? metadata.GetString(metadata.GetAssemblyDefinition().Name) : null;
                if (IsHostAssembly(basename) || (identity is not null && (IsHostAssembly(identity) || !identities.Add(identity))))
                    throw new InvalidDataException($"Product plugin file '{name}' conflicts with an application assembly.");
            }
            bytes += content.LongLength;
            payload.Add(new(name, content));
        }
        if (plugin is null || !identities.Contains(plugin))
            throw new InvalidDataException($"The station recipe does not include the product Plugin for {rid}.");
        return [.. payload];

        bool IsHostAssembly(string name)
        {
            if (name.Equals(plugin, StringComparison.OrdinalIgnoreCase)
                || name.Equals("InstrumentComponents.IO", StringComparison.OrdinalIgnoreCase)
                || name.Equals("InstrumentComponents.Analysis", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            return name.StartsWith("OpenTap", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("HardwareTest", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("InstrumentComponents", StringComparison.OrdinalIgnoreCase);
        }
#else
        _ = programDirectory;
        return CapturePluginPayload(AppContext.BaseDirectory);
#endif
    }

    internal static PluginPayload[] CapturePluginPayload(string directory)
    {
        // Both staging routes share the same optional-dependency closure and
        // notice. Capture once so package declarations describe the written bytes.
        string[] names = ["HardwareTest.Examples.AdvancedProcedure.dll", "InstrumentComponents.IO.dll",
            "InstrumentComponents.Analysis.dll", "System.IO.Ports.dll", "INSTRUMENT-COMPONENTS-NOTICE.txt"];
        if (OperatingSystem.IsLinux()) names = [.. names, "libSystem.IO.Ports.Native.so"];
        else if (OperatingSystem.IsMacOS()) names = [.. names, "libSystem.IO.Ports.Native.dylib"];
        else if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("No serial plugin payload is defined for this OS.");
        return CaptureFiles(directory, names);
    }

    private static string[] ReportFiles(byte[] sidecarBytes)
    {
        // Match catalog fallback semantics without reopening the mutable source
        // files. The captured sidecar is also the exact sidecar we publish.
        try
        {
            using var stream = new MemoryStream(sidecarBytes, writable: false);
            using var reader = new StreamReader(stream, new System.Text.UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true);
            var raw = reader.ReadToEnd();
            ProgramReferenceDeclarations.RequireSupportedJson(raw);
            var sidecar = JsonSerializer.Deserialize(raw, ProgramCatalogJsonContext.Default.ProgramSidecar);
            var paths = sidecar?.ReportTemplates?.Values.ToHashSet(StringComparer.Ordinal) ?? [];
            var files = new List<string>();
            if (paths.Contains(JobOrderReport)) files.Add(JobOrderReport);
            if (paths.Contains(LadderReport)) files.AddRange([LadderReport, LadderReportLibrary]);
            return [.. files];
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or ArgumentException)
        { return []; }
    }

    private static PluginPayload[] CaptureFiles(string directory, IEnumerable<string> names, long previousBytes = 0)
    {
        var payload = new List<PluginPayload>(); var bytes = previousBytes;
        foreach (var name in names)
        {
            var source = Path.Combine(directory, name);
            using var input = File.OpenRead(source);
            var length = input.Length;
            if (length > 16000000 || length > 32000000 - bytes)
                throw new InvalidDataException("The example plugin payload exceeds the supported bound.");
            var content = new byte[checked((int)length)]; input.ReadExactly(content);
            if (input.ReadByte() != -1) throw new IOException("An example dependency grew during capture.");
            bytes += content.LongLength;
            payload.Add(new(name, content));
        }
        return [.. payload];
    }

    private static object SerialProfile(string id, string name, int baudRate, int timeoutMs) => new
    {
        id,
        name,
        typeId = typeof(SerialDutPort).FullName,
        address = SerialDutPort.MockAddress,
        settings = new Dictionary<string, string>
        {
            ["BaudRate"] = baudRate.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["TimeoutMs"] = timeoutMs.ToString(System.Globalization.CultureInfo.InvariantCulture)
        }
    };

    private static string CurrentOperatingSystem() => OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "MacOS" : "Linux";
}
