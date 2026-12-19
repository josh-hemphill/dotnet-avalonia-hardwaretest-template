using System.Security.Cryptography;
using System.Text.Json;

namespace HardwareTest.MachinePolicy;

/// <summary>Independent Operator/Worker agreement with the protected installed-station policy.</summary>
public static class MachinePolicyRuntime
{
    public static MachinePolicySnapshot? RequireInstalledApplication(string applicationDirectory,
        CancellationToken cancellationToken = default)
        => RequireInstalledApplicationCore(applicationDirectory, approvalPolicy: null, cancellationToken);

    internal static MachinePolicySnapshot RequireInstalledApplication(string applicationDirectory,
        MachinePolicySnapshot approvalPolicy, CancellationToken cancellationToken = default)
        => RequireInstalledApplicationCore(applicationDirectory, approvalPolicy, cancellationToken)
           ?? throw new InvalidDataException("The supplied protected machine policy was not applied.");

    private static MachinePolicySnapshot? RequireInstalledApplicationCore(string applicationDirectory,
        MachinePolicySnapshot? approvalPolicy, CancellationToken cancellationToken)
    {
        applicationDirectory = Canonical(applicationDirectory);
        if (approvalPolicy is null && !MachinePolicyStore.IsProvisioned())
        {
            var parent = Path.GetDirectoryName(applicationDirectory);
            if (File.Exists(Path.Combine(applicationDirectory, "offline-bench-installation.json"))
                || (parent is not null && File.Exists(Path.Combine(parent, "station-receipt.json"))))
            {
                throw new InvalidDataException("A deployed Operator or Worker cannot run without protected machine policy.");
            }
            return null;
        }
        var policy = approvalPolicy ?? MachinePolicyStore.LoadRequired(cancellationToken);
        var installation = Canonical(policy.Policy.InstallationDirectory);
        if (!SamePath(applicationDirectory, installation) && !IsUnder(installation, applicationDirectory))
            throw new InvalidDataException("A policy-protected Operator or Worker must run from the canonical deployed installation.");
        if (policy.Policy.StationMode != MachinePolicyStore.ProductionMode)
            throw new InvalidDataException("A deployed Operator or Worker cannot run under authoring-development machine policy.");

        RequireDigest(policy.Policy.ModulePath, policy.Policy.ModuleSha256, cancellationToken,
            "The configured hardware backend module differs from protected machine policy.");
        var receiptPath = Path.Combine(installation, "station-receipt.json");
        var offlineMarker = Path.Combine(applicationDirectory, "offline-bench-installation.json");
        if (!File.Exists(receiptPath))
        {
            if (File.Exists(offlineMarker)) return policy;
            throw new InvalidDataException("The canonical deployed installation has no station receipt approved by machine policy.");
        }

        var receiptBytes = ReadRegular(receiptPath, 4 * 1024 * 1024, cancellationToken);
        var receiptDigest = Convert.ToHexString(SHA256.HashData(receiptBytes));
        var approval = policy.RequireReceipt(receiptDigest);
        using var receipt = JsonDocument.Parse(receiptBytes);
        if (receipt.RootElement.ValueKind != JsonValueKind.Object
            || !receipt.RootElement.TryGetProperty("rid", out var ridElement)
            || !receipt.RootElement.TryGetProperty("releaseSha256", out var releaseElement)
            || ridElement.GetString() is not { } rid || releaseElement.GetString() is not { } releaseDigest)
        {
            throw new InvalidDataException("The approved station receipt is missing its release identity.");
        }
        policy.RequireProductionInstallation(installation, receiptDigest, releaseDigest, rid);
        if (approval.RuntimeIdentifier != rid || !MachinePolicySnapshot.SameHash(approval.ReleaseSha256, releaseDigest))
            throw new InvalidDataException("The approved station receipt disagrees with protected machine policy.");
        return policy;
    }

    private static void RequireDigest(string path, string expected, CancellationToken token, string error)
    {
        var bytes = ReadRegular(path, 512L * 1024 * 1024, token);
        if (!MachinePolicySnapshot.SameHash(Convert.ToHexString(SHA256.HashData(bytes)), expected))
            throw new InvalidDataException(error);
    }

    private static byte[] ReadRegular(string path, long maximum, CancellationToken token)
    {
        path = Path.GetFullPath(path);
        RejectLinks(path);
        var before = new FileInfo(path);
        if (!before.Exists || before.Length < 0 || before.Length > maximum)
            throw new InvalidDataException($"Protected installed input is missing or exceeds its size limit: {path}");
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 64 * 1024, FileOptions.SequentialScan);
        using var output = new MemoryStream();
        var buffer = new byte[64 * 1024];
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var remaining = maximum + 1 - output.Length;
            var read = input.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
            if (read == 0) break;
            output.Write(buffer, 0, read);
            if (output.Length > maximum) throw new InvalidDataException("Protected installed input exceeds its size limit.");
        }
        RejectLinks(path);
        var after = new FileInfo(path);
        if (!after.Exists || after.Length != output.Length)
            throw new InvalidDataException("Protected installed input changed while its owned snapshot was read.");
        return output.ToArray();
    }

    private static void RejectLinks(string path)
    {
        for (var current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
        {
            var info = new FileInfo(current);
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0 || info.LinkTarget is not null)
                throw new InvalidDataException($"Protected installed path cannot contain links: {path}");
            if (Path.GetPathRoot(current) == current) break;
        }
    }

    private static string Canonical(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    private static bool SamePath(string left, string right)
        => string.Equals(left, right, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    private static bool IsUnder(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return relative != "." && !Path.IsPathRooted(relative) && relative != ".."
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }
}
