using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace HardwareTest.Deployment;

public sealed partial class StationDeployment
{
    // Match the installed runtime's receipt budget and the program inventory limit.
    internal const int MaximumDocumentBytes = 4 * 1024 * 1024;
    internal const int MaximumPrograms = 4096;

    private static MemoryStream ReadStationDocument(string path)
    {
        DeploymentFiles.RequireRegular(path);
        using var input = File.OpenRead(path);
        var length = input.Length;
        if (length > MaximumDocumentBytes)
            throw new InvalidDataException($"Station document exceeds 4 MiB: {path}");
        var bytes = new byte[(int)length];
        input.ReadExactly(bytes);
        if (input.ReadByte() != -1)
            throw new InvalidDataException($"Station document changed while reading: {path}");
        return new MemoryStream(bytes, writable: false);
    }

    internal static void CheckProgramCount(JsonElement root)
    {
        if (!root.TryGetProperty("programs", out var entries) || entries.ValueKind != JsonValueKind.Array
            || entries.GetArrayLength() is < 1 or > MaximumPrograms)
        {
            throw new InvalidDataException($"A version 2 station needs 1 to {MaximumPrograms} programs.");
        }
    }

    /// <summary>Read a v1 or v2 station recipe as ordered, single-program inputs with shared station settings.</summary>
    // The two input contracts are intentionally disjoint. In particular, an
    // explicit null on a legacy field must not turn a mixed recipe into v2.
    public static (int Version, StationRecipe[] Programs) ReadPrograms(string path)
    {
        using var input = ReadStationDocument(path);
        using var document = JsonDocument.Parse(input, new JsonDocumentOptions { AllowDuplicateProperties = false });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("schemaVersion", out var value)
            || value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var version) || version is not (1 or 2))
        {
            throw new InvalidDataException("Use station recipe schema 1 or 2.");
        }

        if (version == 1)
        {
            var single = root.Deserialize(StationDeploymentJson.Default.StationRecipe)!;
            ValidateRecipe(single);
            return (1, [single]);
        }

        CheckProgramCount(root);
        var shared = root.Deserialize(StationDeploymentJson.Default.StationRecipeV2)!;
        if (shared.Programs is not { Length: > 0 } || shared.PluginFiles is null
            || shared.PluginFiles.Any(file => file is null) || shared.ReportAssets is null || shared.Artifacts is null)
        {
            throw new InvalidDataException("A version 2 station needs a nonempty programs array and valid shared inputs.");
        }

        if (root.TryGetProperty("nativeGpibSimulations", out _))
        {
            if (root.TryGetProperty("nativeGpibSimulation", out _) || shared.NativeGpibSimulations is not { Length: > 0 } mappings
                || mappings.Any(item => item is null) || mappings.Length != shared.Programs.Length)
            {
                throw new InvalidDataException("Supply one native GPIB scenario per program, without a single profile.");
            }
            Core.Settings.NativeGpibSimulationContract.ValidateMappings(mappings.Select(item => (item.ProgramId, item.Scenario, item.Sha256)));
            foreach (var item in mappings) _ = DeploymentFiles.Under(".", item.Source);
        }

        var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var plugin in shared.PluginFiles.Where(file => file.Rid is null || file.Rid == CurrentRid))
            ReservePath(paths, "seed/plugins/" + plugin.Destination);
        foreach (var asset in shared.ReportAssets)
            ReservePath(paths, "seed/reports/" + asset);
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var programs = new List<StationRecipe>();
        foreach (var entry in shared.Programs)
        {
            if (entry is null || !ValidProgramId(entry.Id) || !ids.Add(entry.Id))
                throw new InvalidDataException("Each station program needs a unique portable ID.");
            if (!ValidSmoke(entry.Smoke) || entry.ProgramAssets is null || entry.WorkspacePackages is null
                || entry.WorkspacePackageLocks is null || (entry.ProgramDirectory is null) == (entry.Workspace is null))
            {
                throw new InvalidDataException($"Program '{entry.Id}' needs exactly one source, valid assets and a smoke test.");
            }

            if (entry.ProgramDirectory is not null)
            {
                foreach (var file in new[] { entry.Id + ".TapPlan", entry.Id + ".program.json" }.Concat(entry.ProgramAssets))
                    ReservePath(paths, $"app/Programs/{entry.Id}/{file}");
            }

            var program = new StationRecipe
            {
                SchemaVersion = 1,
                ReleaseLock = shared.ReleaseLock,
                ArchiveDirectory = shared.ArchiveDirectory,
                PluginFiles = shared.PluginFiles,
                ProductPlugin = shared.ProductPlugin,
                NativeGpibEndpoints = shared.NativeGpibEndpoints,
                NativeGpibSimulation = shared.NativeGpibSimulation,
                ScenarioSources = shared.NativeGpibSimulations,
                SerialEndpoints = shared.SerialEndpoints,
                StationSettings = shared.StationSettings,
                ReportPlotPolicy = shared.ReportPlotPolicy,
                ReportAssets = shared.ReportAssets,
                Artifacts = shared.Artifacts,
                ProgramId = entry.Id,
                Workspace = entry.Workspace,
                AuthoringHome = entry.AuthoringHome,
                WorkspacePackages = entry.WorkspacePackages,
                WorkspacePackageLocks = entry.WorkspacePackageLocks,
                ProgramDirectory = entry.ProgramDirectory,
                ProgramAssets = entry.ProgramAssets,
                Smoke = entry.Smoke,
            };
            ValidateRecipe(program);
            programs.Add(program);
        }
        return (2, programs.ToArray());
    }

    internal static bool ValidSmoke(StationSmoke? smoke)
        => smoke is
        {
            TimeoutSeconds: >= 1 and <= 1800, SessionFields: not null, Slots: not null,
            Responses: not null, RequireTables: not null, Reports: not null
        }
            && smoke.Responses.All(response => response?.Values is not null)
            && !smoke.Reports.Any(string.IsNullOrWhiteSpace) && !smoke.RequireTables.Any(string.IsNullOrWhiteSpace);

    internal static bool ValidProgramId(string? id)
        => !string.IsNullOrEmpty(id) && id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_')
            && StationProductPluginFiles.PortableSegment(id);

    private static void ReservePath(Dictionary<string, string> paths, string file)
    {
        _ = DeploymentFiles.Under(".", file);
        for (var index = file.IndexOf('/'); index >= 0; index = file.IndexOf('/', index + 1))
        {
            var parent = file[..index];
            if (!paths.TryAdd(parent, file[..(index + 1)]) && paths[parent] != file[..(index + 1)])
                throw new InvalidDataException($"Inconsistent station directory names: {file}");
        }
        if (!paths.TryAdd(file, file)) throw new InvalidDataException($"Conflicting station paths: {file}");
    }

    // Compare ship-manifest package files with the shared target before
    // unpacking them into scratch. Identical dependencies may occur in several workspaces.
    internal static async Task<Dictionary<string, string>> CheckPackedFilesAsync(string app, string[] packages, CancellationToken token)
    {
        var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var digests = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in DeploymentFiles.Tree(app))
            ReservePath(paths, DeploymentFiles.Relative(app, file));
        foreach (var path in packages)
        {
            var (name, _) = StationWorkspacePackages.ReadIdentity(path);
            using var archive = ZipFile.OpenRead(path);
            foreach (var entry in archive.Entries.Where(item => item.Name.Length != 0))
            {
                token.ThrowIfCancellationRequested();
                var file = entry.FullName == "package.xml" ? $"Packages/{name}/package.xml" : entry.FullName;
                if (file.StartsWith("Programs/", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Workspace package writes directly into the Operator catalog: {file}");
                var target = DeploymentFiles.Under(app, file);
                if (!digests.ContainsKey(file) && File.Exists(target))
                {
                    if (!paths.TryGetValue(file, out var original) || original != file)
                        throw new InvalidDataException($"Conflicting workspace package path: {file}");
                    digests.Add(file, await DeploymentFiles.HashAsync(target, token).ConfigureAwait(false));
                }
                using var stream = entry.Open();
                var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false));
                if (digests.TryAdd(file, hash)) ReservePath(paths, file);
                else if (digests[file] != hash)
                    throw new InvalidDataException($"Conflicting workspace package content: {file}");
            }
        }

        return digests;
    }

    // tap also writes its own per-install metadata, including Packages/.changeId.
    // Only declared package files belong in the shared installation.
    internal static async Task PublishPackedFilesAsync(string installed, string app, Dictionary<string, string> files, CancellationToken token)
    {
        foreach (var (relative, hash) in files)
        {
            token.ThrowIfCancellationRequested();
            var source = DeploymentFiles.Under(installed, relative);
            var destination = DeploymentFiles.Under(app, relative);
            if (await DeploymentFiles.HashAsync(source, token).ConfigureAwait(false) != hash)
                throw new InvalidDataException($"Installed file differs from the selected package: {relative}");
            if (!File.Exists(destination)) DeploymentFiles.Copy(source, destination);
            if (await DeploymentFiles.HashAsync(destination, token).ConfigureAwait(false) != hash)
                throw new InvalidDataException($"Station file differs from the selected package: {relative}");
        }
    }

    internal static async Task CheckSharedFilesAsync(string stage, StationFile[] prior, CancellationToken token)
    {
        var current = (await InventoryAsync(stage, token).ConfigureAwait(false)).ToHashSet();
        foreach (var file in prior)
        {
            if (!current.Contains(file))
                throw new InvalidDataException($"A workspace changed an earlier station file: {file.Path}");
        }
    }

    // Authoring packages can place plans below their program directory.
    // Reserve every path component on case-insensitive filesystems, including
    // the directories between the program root and the plan.
    internal static void CheckProgramInventory(IEnumerable<StationProgramReceipt> programs, IEnumerable<string> files)
    {
        const string root = "app/Programs/";
        var managed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sidecars = new HashSet<string>(StringComparer.Ordinal);
        var handoffs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in programs)
        {
            _ = managed.Add(item.Id);
            _ = sidecars.Add(Path.ChangeExtension(item.Plan, ".program.json"));
            _ = handoffs.Add(item.Plan[..(item.Plan.LastIndexOf('/') + 1)] + HandoffName);
        }

        var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            ReservePath(paths, file);
            if (!file.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;

            // The pinned release also ships unmanaged samples and fixtures.
            // A deployment handoff, however, must always have a receipt entry.
            if (Path.GetFileName(file).Equals(HandoffName, StringComparison.OrdinalIgnoreCase) && !handoffs.Remove(file))
                throw new InvalidDataException($"Undeclared or duplicate program handoff: {file}");
            var end = file.IndexOf('/', root.Length);
            if (end <= root.Length) continue;
            var folder = file[root.Length..end];
            if (managed.Contains(folder))
            {
                if (file.EndsWith(".program.json", StringComparison.OrdinalIgnoreCase) && !sidecars.Remove(file))
                    throw new InvalidDataException($"Unexpected program sidecar: {file}");
            }
            else if (Path.GetFileName(file).Equals(folder + ".TapPlan", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Missing receipt for deployed program: {file}");
            }
        }
        if (sidecars.Count > 0 || handoffs.Count > 0)
            throw new InvalidDataException("Each program requires exactly one settings sidecar and matching handoff.");
    }

    internal static StationProgramReceipt PinProgram(string id, StationSmoke? smoke, string plan, StationFile[] files)
    {
        var sidecar = Path.ChangeExtension(plan, ".program.json").Replace('\\', '/');
        var handoff = plan[..(plan.LastIndexOf('/') + 1)] + HandoffName;
        string Hash(string path)
        {
            return files.Single(file => file.Path == path).Sha256;
        }

        return new(id, plan, smoke, new StationProgramApproval(id, plan, Hash(plan),
            sidecar, Hash(sidecar), handoff, Hash(handoff)));
    }

    private static async Task VerifyProgramsAsync(string payload, StationReceipt receipt, CancellationToken token)
    {
        if (receipt.SchemaVersion == 2)
            CheckProgramInventory(receipt.Programs, receipt.Files.Select(file => file.Path));
        foreach (var item in receipt.Programs)
        {
            token.ThrowIfCancellationRequested();
            if (receipt.SchemaVersion == 2
                && DeploymentFiles.Relative(payload, FindProgram(Path.Combine(payload, "app"), item.Id)) != item.Plan)
            {
                throw new InvalidDataException($"The station receipt does not match the installed plan for '{item.Id}'.");
            }

            if (!item.Plan.StartsWith("app/Programs/", StringComparison.Ordinal) || !File.Exists(DeploymentFiles.Under(payload, item.Plan)))
                throw new InvalidDataException("Station receipt does not name a deployed program.");
            var program = item.Program ?? throw new InvalidDataException("Station receipt has no independently pinned program approval.");
            if (program.ProgramId != Path.GetFileNameWithoutExtension(item.Plan)
                || program.PlanPath != item.Plan
                || program.SidecarPath != Path.ChangeExtension(item.Plan, ".program.json").Replace('\\', '/')
                || program.HandoffPath != Path.Combine(Path.GetDirectoryName(item.Plan)!, HandoffName).Replace('\\', '/'))
            {
                throw new InvalidDataException("Station receipt program ID and installation-relative artifact paths disagree.");
            }
            foreach (var pin in new[]
                     {
                         (program.PlanPath, program.PlanSha256),
                         (program.SidecarPath, program.SidecarSha256),
                         (program.HandoffPath, program.HandoffSha256),
                     })
            {
                var entry = receipt.Files.SingleOrDefault(file => file.Path == pin.Item1)
                    ?? throw new InvalidDataException($"Station receipt inventory is missing approved program artifact '{pin.Item1}'.");
                if (!string.Equals(entry.Sha256, pin.Item2, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Station receipt approval and inventory disagree for '{pin.Item1}'.");
            }
            var plan = DeploymentFiles.Under(payload, item.Plan);
            var handoff = Path.Combine(Path.GetDirectoryName(plan)!, HandoffName);
            await CheckHandoffAsync(plan, handoff, create: false, token).ConfigureAwait(false);
        }
    }
}
