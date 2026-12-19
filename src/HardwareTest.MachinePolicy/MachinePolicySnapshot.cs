using System.Security.Cryptography;

namespace HardwareTest.MachinePolicy;

/// <summary>An owned, validated snapshot of the protected machine policy.</summary>
public sealed class MachinePolicySnapshot
{
    private readonly byte[] _bytes;
    private readonly MachinePolicyV1 _policy;

    internal MachinePolicySnapshot(string path, byte[] bytes, MachinePolicyV1 policy)
    {
        Path = path;
        _bytes = [.. bytes];
        _policy = Clone(policy);
        Sha256 = Convert.ToHexString(SHA256.HashData(_bytes));
    }

    public string Path { get; }
    public byte[] Bytes => [.. _bytes];
    public string Sha256 { get; }
    public MachinePolicyV1 Policy => Clone(_policy);

    public MachinePackagePin RequirePackage(string digest)
        => _policy.PackagePins.SingleOrDefault(pin => SameHash(pin.Sha256, digest))
           ?? throw new InvalidDataException($"OpenTAP package {digest} is not approved by the protected machine policy.");

    public MachineOfflineBundlePin RequireOfflineBundle(string digest)
        => _policy.OfflineBundlePins.SingleOrDefault(pin => SameHash(pin.ManifestSha256, digest))
           ?? throw new InvalidDataException($"Offline bundle manifest {digest} is not approved by the protected machine policy.");

    public MachineReleasePin RequireRelease(string receiptDigest, string releaseDigest, string runtimeIdentifier)
        => _policy.ReleasePins.SingleOrDefault(pin => SameHash(pin.ReceiptSha256, receiptDigest)
            && SameHash(pin.ReleaseSha256, releaseDigest) && pin.RuntimeIdentifier == runtimeIdentifier)
           ?? throw new InvalidDataException("The station receipt, release archive or runtime identifier is not approved by the protected machine policy.");

    public MachineReleasePin RequireReceipt(string receiptDigest)
        => _policy.ReleasePins.SingleOrDefault(pin => SameHash(pin.ReceiptSha256, receiptDigest))
           ?? throw new InvalidDataException("The station receipt is not approved by the protected machine policy.");

    public void RequireBuildStage(string releaseDigest, string directory, CancellationToken token = default)
    {
        var rid = System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier;
        var inventory = MachinePolicyInventory.HashStage(directory, token);
        if (_policy.StationMode != MachinePolicyStore.ProductionMode || !_policy.AuthoringPins.Any(pin =>
                SameHash(pin.ReleaseSha256, releaseDigest) && pin.RuntimeIdentifier == rid
                && SameHash(pin.StageSha256, inventory)))
            throw new InvalidDataException("The release and build-stage inventory lack protected approval.");
    }

    public MachineAuthoringPin RequireAuthoring(string releaseDigest, string runtimeIdentifier,
        string buildHostDigest, string toolDigest, string runtimeDigest, string stageDigest, string homeDigest)
    {
        if (_policy.StationMode != MachinePolicyStore.ProductionMode)
            throw new InvalidDataException("Production authoring requires protected production machine policy.");
        return _policy.AuthoringPins.SingleOrDefault(pin => SameHash(pin.ReleaseSha256, releaseDigest)
            && pin.RuntimeIdentifier == runtimeIdentifier
            && SameHash(pin.BuildHostSha256, buildHostDigest)
            && SameHash(pin.ToolSha256, toolDigest)
            && SameHash(pin.RuntimeSha256, runtimeDigest)
            && SameHash(pin.StageSha256, stageDigest)
            && SameHash(pin.HomeSha256, homeDigest))
            ?? throw new InvalidDataException("The release, build host, authoring tool/runtime or exact OpenTAP home inventory is not approved by protected machine policy.");
    }

    public MachineAuthoringPin RequireProductionHome(string homeDigest)
    {
        if (_policy.StationMode != MachinePolicyStore.ProductionMode)
            throw new InvalidDataException("Only production machine policy can authorize a production OpenTAP home.");
        return _policy.AuthoringPins.FirstOrDefault(pin => SameHash(pin.HomeSha256, homeDigest))
            ?? throw new InvalidDataException("The exact OpenTAP home inventory is not approved by protected machine policy.");
    }

    public string RequireUnsignedDevelopmentHome(string home, bool optedIn)
    {
        var development = _policy.AuthoringDevelopment;
        if (!optedIn || _policy.StationMode != MachinePolicyStore.AuthoringDevelopmentMode
            || development is not { AllowUnsignedPackages: true })
        {
            throw new InvalidDataException("Unsigned packages require both protected authoring-development policy and explicit per-operation opt-in.");
        }

        var root = Canonical(development.HomeRoot);
        home = Canonical(home);
        if (!IsUnder(root, home) || SamePath(root, home))
            throw new InvalidDataException("Unsigned package homes must be disposable children of the policy-owned authoring development root.");
        var installation = Canonical(_policy.InstallationDirectory);
        if (SamePath(installation, home) || IsUnder(installation, home) || IsUnder(home, installation))
            throw new InvalidDataException("Unsigned package homes must be isolated from the deployed installation.");
        return root;
    }

    public void RequireProductionInstallation(string installation, string receiptDigest, string releaseDigest, string runtimeIdentifier)
    {
        if (_policy.StationMode != MachinePolicyStore.ProductionMode)
            throw new InvalidDataException("Only production machine policy can authorize a deployed station installation.");
        if (!SamePath(Canonical(installation), Canonical(_policy.InstallationDirectory)))
            throw new InvalidDataException("The selected station installation differs from the protected machine policy.");
        _ = RequireRelease(receiptDigest, releaseDigest, runtimeIdentifier);
    }

    public static bool SameHash(string left, string right)
    {
        if (!MachinePolicyStore.IsSha256(left) || !MachinePolicyStore.IsSha256(right)) return false;
        return CryptographicOperations.FixedTimeEquals(Convert.FromHexString(left), Convert.FromHexString(right));
    }

    private static string Canonical(string path)
        => System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(path));

    private static bool SamePath(string left, string right)
        => string.Equals(left, right, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static bool IsUnder(string root, string path)
    {
        var relative = System.IO.Path.GetRelativePath(root, path);
        return relative != "." && !System.IO.Path.IsPathRooted(relative) && relative != ".."
            && !relative.StartsWith(".." + System.IO.Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static MachinePolicyV1 Clone(MachinePolicyV1 policy) => policy with
    {
        ApprovedSigners = [.. policy.ApprovedSigners],
        PackagePins = [.. policy.PackagePins.Select(pin => pin with { })],
        OfflineBundlePins = [.. policy.OfflineBundlePins.Select(pin => pin with { })],
        ReleasePins = [.. policy.ReleasePins.Select(pin => pin with { })],
        AuthoringPins = [.. policy.AuthoringPins.Select(pin => pin with { })],
        AuthoringDevelopment = policy.AuthoringDevelopment is null ? null : policy.AuthoringDevelopment with { },
    };
}
