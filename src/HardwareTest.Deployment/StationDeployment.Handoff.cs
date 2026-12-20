using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace HardwareTest.Deployment;

// The deployment library reads the v1 bench contract without loading OpenTAP or any station plugins.
internal sealed record ProgramHandoff(int SchemaVersion, string PlanId, string ExportId, DateTimeOffset ExportedAt,
    string PlanSha256, string SidecarSha256, string RequiredOperatorCapability);

public sealed partial class StationDeployment
{
    private const string HandoffName = "bench-program.json";

    internal static async Task StagePackedProgramAsync(string app, string programId, (string Name, string Version) expected,
        IReadOnlyList<string> packages, CancellationToken token, bool singlePair = false)
    {
        var payloads = packages.Select(path => (Path: path, Identity: StationWorkspacePackages.ReadIdentity(path),
            Files: ApprovedRootPayload(path))).ToArray();
        var candidates = payloads.Where(package => package.Identity.Name.Equals(expected.Name, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (candidates.Length != 1 || candidates[0].Identity != expected)
            throw new InvalidDataException($"Expected a single authored package '{expected.Name}' {expected.Version} from the ship manifest.");
        var plans = payloads.SelectMany(package => package.Files
            .Where(file => Path.GetFileName(file).Equals(programId + ".TapPlan", StringComparison.OrdinalIgnoreCase))
            .Select(file => (Package: package, Plan: file))).ToArray();
        if (plans.Length != 1 || plans[0].Package.Identity != expected || Path.GetFileName(plans[0].Plan) != programId + ".TapPlan")
            throw new InvalidDataException($"Expected one packed plan for '{programId}' in the authored package.");
        var (selected, plan) = plans[0];
        var sidecar = Path.ChangeExtension(plan, ".program.json");
        if (!selected.Files.Contains(sidecar, StringComparer.Ordinal))
            throw new InvalidDataException($"The package containing '{plan}' must include '{sidecar}'.");

        // OpenTAP unpacks to a shared root. Verify the installed bytes against the selected archive
        // before publishing the same relative layout in the Operator catalog.
        var destination = Path.Combine(app, "Programs", programId);
        using var archive = ZipFile.OpenRead(selected.Path);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in selected.Files)
        {
            token.ThrowIfCancellationRequested();
            if (!names.Add(name)) throw new InvalidDataException($"Duplicate packed path '{name}'.");
            if (name != plan && name.EndsWith(".TapPlan", StringComparison.OrdinalIgnoreCase)) continue;
            if (singlePair && name != sidecar && name.EndsWith(".program.json", StringComparison.OrdinalIgnoreCase))
                continue;
            var source = DeploymentFiles.Under(app, name);
            var target = DeploymentFiles.Under(destination, name);
            DeploymentFiles.Copy(source, target);
            using var entry = archive.GetEntry(name)!.Open();
            var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(entry, token).ConfigureAwait(false));
            if (hash != await DeploymentFiles.HashAsync(target, token).ConfigureAwait(false))
                throw new InvalidDataException($"Installed file differs from the selected package: {name}");
        }
    }

    internal static async Task<string> PrepareProgramAsync(string app, string programId, CancellationToken token)
    {
        var plan = FindProgram(app, programId);
        var receipt = Path.Combine(Path.GetDirectoryName(plan)!, HandoffName);
        await CheckHandoffAsync(plan, receipt, create: true, token).ConfigureAwait(false);
        return plan;
    }

    private static string FindProgram(string app, string programId)
    {
        var root = Path.Combine(app, "Programs");
        var matches = DeploymentFiles.Tree(root)
            .Where(file => file.EndsWith(".TapPlan", StringComparison.OrdinalIgnoreCase)
                && (Path.GetFileNameWithoutExtension(file).Equals(programId, StringComparison.OrdinalIgnoreCase)
                    || DeploymentFiles.Relative(root, file).StartsWith(programId + "/", StringComparison.OrdinalIgnoreCase))).ToArray();
        if (matches.Length != 1 || Path.GetFileName(matches[0]) != programId + ".TapPlan"
            || !DeploymentFiles.Relative(root, matches[0]).StartsWith(programId + "/", StringComparison.Ordinal))
        {
            throw new InvalidDataException($"Expected one staged program under Programs/{programId}.");
        }

        return matches[0];
    }

    private static async Task CheckHandoffAsync(string plan, string receipt, bool create, CancellationToken token)
    {
        var id = Path.GetFileNameWithoutExtension(plan);
        var sidecar = Path.ChangeExtension(plan, ".program.json");
        if (!File.Exists(sidecar)) throw new InvalidDataException("The program is missing its settings sidecar.");
        var planHash = await DeploymentFiles.HashAsync(plan, token).ConfigureAwait(false);
        var settingsHash = await DeploymentFiles.HashAsync(sidecar, token).ConfigureAwait(false);
        using var settings = JsonDocument.Parse(await File.ReadAllTextAsync(sidecar, token).ConfigureAwait(false));
        var capability = settings.RootElement.EnumerateObject().Any(property =>
            property.Name.Equals("referenceRules", StringComparison.OrdinalIgnoreCase)
            && property.Value.ValueKind == JsonValueKind.Array && property.Value.GetArrayLength() > 0)
            ? "bench-references-v1" : string.Empty;
        if (create && !File.Exists(receipt))
        {
            var handoff = new ProgramHandoff(1, id, Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow,
                planHash, settingsHash, capability);
            DeploymentFiles.Write(receipt, handoff, DeploymentInputJson.Default.ProgramHandoff);
            return;
        }

        var existing = DeploymentFiles.Read(receipt, DeploymentInputJson.Default.ProgramHandoff);
        if (existing.SchemaVersion != 1 || existing.PlanId != id || string.IsNullOrWhiteSpace(existing.ExportId)
            || existing.ExportedAt == default || existing.PlanSha256 != planHash || existing.SidecarSha256 != settingsHash
            || existing.RequiredOperatorCapability != capability)
        {
            throw new InvalidDataException($"The bench receipt does not match '{id}', its settings or its required Operator features.");
        }
    }
}
