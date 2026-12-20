using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;
using HardwareTest.Core.Engine;

namespace HardwareTest.MachinePolicy;

/// <summary>
/// Administrator-owned station policy. This document is deliberately outside AppSettings,
/// command-line overlays, kit contents, user data, and the worker initialization payload.
/// </summary>
public sealed record MachinePolicyDocument
{
    public int SchemaVersion { get; init; } = 1;
    public long Generation { get; init; }
    public bool Revoked { get; init; }
    public string StationId { get; init; } = string.Empty;
    public string StationMode { get; init; } = string.Empty;
    public string Backend { get; init; } = string.Empty;
    public string InstallationDirectory { get; init; } = string.Empty;
    public string ModulePath { get; init; } = string.Empty;
    public string ModuleSha256 { get; init; } = string.Empty;
    public string? StationReceiptSha256 { get; init; }
    public string? OfflineLockSha256 { get; init; }
    public List<MachinePolicySigner> Signers { get; init; } = [];
    public List<MachineProgramApproval> Programs { get; init; } = [];
}

public sealed record MachinePolicySigner
{
    public string Id { get; init; } = string.Empty;
    public string Algorithm { get; init; } = string.Empty;
    public string PublicKey { get; init; } = string.Empty;
    public bool Revoked { get; init; }
}

public sealed record MachineProgramApproval
{
    public string ProgramId { get; init; } = string.Empty;
    public string PlanPath { get; init; } = string.Empty;
    public string PlanSha256 { get; init; } = string.Empty;
    public string SidecarSha256 { get; init; } = string.Empty;
    public bool Revoked { get; init; }
}

public sealed class PhysicalPolicySnapshot
{
    private readonly bool _requirePrivilegedOwnership;
    private readonly string _applicationDirectory;

    internal PhysicalPolicySnapshot(string path, string digest, MachinePolicyDocument policy,
        string applicationDirectory, bool requirePrivilegedOwnership)
    {
        PolicyPath = path;
        Digest = digest;
        Policy = policy;
        _applicationDirectory = applicationDirectory;
        _requirePrivilegedOwnership = requirePrivilegedOwnership;
    }

    public string PolicyPath { get; }
    public string Digest { get; }
    public MachinePolicyDocument Policy { get; }

    public MachineProgramApproval RequireProgram(string programId, string planPath, string planSha256,
        string sidecarSha256)
    {
        var matches = Policy.Programs.Where(program => !program.Revoked
                && string.Equals(program.ProgramId, programId, StringComparison.OrdinalIgnoreCase)
                && FixedTimeEquals(program.PlanSha256, planSha256)
                && FixedTimeEquals(program.SidecarSha256, sidecarSha256))
            .Take(2).ToArray();
        if (matches.Length != 1)
            throw new InvalidDataException($"Machine policy does not contain one current approval for '{programId}' and the exact plan/sidecar bytes.");

        var approvedPath = ResolveInstallationRelative(matches[0].PlanPath);
        if (!SamePath(approvedPath, planPath))
            throw new InvalidDataException($"Machine policy approval for '{programId}' names a different installed plan path.");
        PhysicalAdmissionPolicy.RequireTrustedArtifact(approvedPath, planSha256, _requirePrivilegedOwnership);
        var sidecarPath = Path.ChangeExtension(approvedPath, ".program.json");
        PhysicalAdmissionPolicy.RequireTrustedArtifact(sidecarPath, sidecarSha256, _requirePrivilegedOwnership);
        return matches[0];
    }

    public string ResolveInstallationRelative(string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative))
            throw new InvalidDataException("Machine policy artifact paths must be installation-relative.");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Policy.InstallationDirectory));
        var path = Path.GetFullPath(relative, root);
        var under = Path.GetRelativePath(root, path);
        if (Path.IsPathRooted(under) || under == ".." || under.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidDataException("Machine policy artifact path leaves the canonical installation.");
        return path;
    }

    public PhysicalPolicySnapshot Revalidate()
    {
        var current = PhysicalAdmissionPolicy.LoadAt(PolicyPath, _applicationDirectory, _requirePrivilegedOwnership);
        if (!FixedTimeEquals(current.Digest, Digest)
            || current.Policy.Generation != Policy.Generation
            || !string.Equals(current.Policy.StationId, Policy.StationId, StringComparison.Ordinal))
        {
            throw new InvalidDataException("Machine policy was replaced, revoked, or changed after admission; reload the Worker and plan.");
        }
        return current;
    }

    public IPhysicalRunInterlock CreateInterlock()
    {
        var current = Revalidate();
        var modulePath = current.ResolveInstallationRelative(current.Policy.ModulePath);
        PhysicalAdmissionPolicy.RequireTrustedArtifact(modulePath, current.Policy.ModuleSha256, _requirePrivilegedOwnership);
        var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(modulePath);
        if (string.IsNullOrWhiteSpace(assembly.Location) || !SamePath(assembly.Location, modulePath))
            throw new InvalidDataException("The station interlock module did not load from its policy-pinned canonical path.");
        Type[] types;
        try { types = assembly.GetTypes(); }
        catch (ReflectionTypeLoadException error)
        {
            throw new InvalidDataException("The station interlock module has unresolved dependencies.", error);
        }
        var factories = types.Where(type => type is { IsAbstract: false, IsInterface: false }
                && type.IsPublic && typeof(IPhysicalRunInterlockFactory).IsAssignableFrom(type))
            .Take(2).ToArray();
        if (factories.Length != 1 || factories[0].GetConstructor(Type.EmptyTypes) is null)
            throw new InvalidDataException("The station interlock module must expose one public parameterless physical-interlock factory.");
        IPhysicalRunInterlockFactory factory;
        try
        {
            factory = (IPhysicalRunInterlockFactory)(Activator.CreateInstance(factories[0])
                ?? throw new InvalidDataException("The station interlock factory could not be created."));
        }
        catch (Exception error) when (error is not InvalidDataException)
        {
            throw new InvalidDataException("The station interlock factory could not be created.", error);
        }
        if (!string.Equals(factory.Backend, current.Policy.Backend, StringComparison.Ordinal))
            throw new InvalidDataException("The station interlock factory backend does not match machine policy.");
        var interlock = factory.Create(new(current.Policy.StationId, current.Policy.Generation,
            current.Digest, modulePath));
        return interlock ?? throw new InvalidDataException("The station interlock factory returned no adapter.");
    }

    private static bool FixedTimeEquals(string left, string right)
    {
        if (left.Length != right.Length) return false;
        return CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.ASCII.GetBytes(left.ToUpperInvariant()),
            System.Text.Encoding.ASCII.GetBytes(right.ToUpperInvariant()));
    }

    private static bool SamePath(string left, string right)
        => string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}

/// <summary>Resolves policy only from the platform's administrator-owned machine location.</summary>
public static class PhysicalAdmissionPolicy
{
    public const string FileName = "policy.json";
    public const int MaximumBytes = 1024 * 1024;

    public static string PlatformPolicyPath()
    {
        if (OperatingSystem.IsLinux()) return "/etc/hardwaretest/policy.json";
        if (OperatingSystem.IsMacOS()) return "/Library/Application Support/HardwareTest/policy.json";
        if (OperatingSystem.IsWindows())
        {
            var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData,
                Environment.SpecialFolderOption.DoNotVerify);
            if (string.IsNullOrWhiteSpace(programData) || !Path.IsPathFullyQualified(programData))
                throw new InvalidDataException("Windows did not provide its machine ProgramData location.");
            return Path.Combine(programData, "HardwareTest", FileName);
        }
        throw new PlatformNotSupportedException("Machine policy supports Windows, Linux, and macOS stations.");
    }

    public static PhysicalPolicySnapshot LoadInstalled(string applicationDirectory)
        => LoadAt(PlatformPolicyPath(), applicationDirectory, requirePrivilegedOwnership: true);

    public static IPhysicalRunInterlock LoadInstalledInterlock(string applicationDirectory)
        => LoadInstalled(applicationDirectory).CreateInterlock();

    internal static PhysicalPolicySnapshot LoadForTests(string policyPath, string applicationDirectory,
        bool requirePrivilegedOwnership = false)
        => LoadAt(policyPath, applicationDirectory, requirePrivilegedOwnership);

    internal static PhysicalPolicySnapshot LoadForTests(string policyPath)
    {
        var document = JsonSerializer.Deserialize(File.ReadAllBytes(policyPath), PhysicalPolicyJsonContext.Default.MachinePolicyDocument)
            ?? throw new InvalidDataException("Test machine policy is empty.");
        return LoadAt(policyPath, document.InstallationDirectory, requirePrivilegedOwnership: false);
    }

    internal static PhysicalPolicySnapshot LoadAt(string policyPath, string applicationDirectory,
        bool requirePrivilegedOwnership)
    {
        applicationDirectory = CanonicalAbsolute(applicationDirectory, "application directory");
        policyPath = CanonicalAbsolute(policyPath, "machine policy path");
        if (requirePrivilegedOwnership)
        {
            if (!SamePath(policyPath, MachinePolicyLoader.DefaultPolicyPath()))
                throw new InvalidDataException("Installation requires the protected station policy.");
            var effective = MachinePolicyLoader.LoadForExecutable(Environment.ProcessPath
                ?? throw new InvalidDataException("The deployed process has no canonical executable path."));
            var packages = MachinePolicyRuntime.RequireInstalledApplication(applicationDirectory)
                ?? throw new InvalidDataException("Physical operation requires protected package and installation approval.");
            return LoadPhysicalSection(effective, packages, applicationDirectory);
        }
        var (bytes, _) = ReadStable(policyPath, requirePrivilegedOwnership, MaximumBytes);
        MachinePolicyDocument policy;
        try
        {
            using (var json = JsonDocument.Parse(bytes)) RejectAmbiguousJson(json.RootElement);
            policy = JsonSerializer.Deserialize(bytes, PhysicalPolicyJsonContext.Default.MachinePolicyDocument)
                ?? throw new InvalidDataException("Machine policy is empty.");
        }
        catch (JsonException error) { throw new InvalidDataException("Machine policy is invalid JSON.", error); }
        Validate(policy, applicationDirectory, requirePrivilegedOwnership);
        return new(policyPath, Convert.ToHexString(SHA256.HashData(bytes)), policy, applicationDirectory,
            requirePrivilegedOwnership);
    }

    internal static PhysicalPolicySnapshot LoadPhysicalSection(EffectiveMachinePolicy effective,
        MachinePolicySnapshot packages, string applicationDirectory)
    {
        var physical = ReadPhysicalSection(effective, packages, applicationDirectory);
        Validate(physical, applicationDirectory, requirePrivilegedOwnership: true);
        return new(effective.PolicyPath, effective.Identity, physical, applicationDirectory, true);
    }

    internal static MachinePolicyDocument ReadPhysicalSection(EffectiveMachinePolicy effective,
        MachinePolicySnapshot packages, string applicationDirectory)
    {
        if (!SamePath(effective.PolicyPath, packages.Path) || effective.PolicySha256 != packages.Sha256
            || effective.Mode != "production")
        {
            throw new InvalidDataException("Station policy changed, is unavailable, or is not approved for production.");
        }

        var envelope = JsonSerializer.Deserialize(packages.Bytes, MachinePolicyJsonContext.Default.StationMachinePolicyV1);
        var physical = envelope?.PhysicalAdmission?.Deserialize(PhysicalPolicyJsonContext.Default.MachinePolicyDocument)
            ?? throw new InvalidDataException("Station policy has no physical admission section.");
        if (physical.Generation != effective.Generation || physical.StationId != effective.StationId
            || physical.StationMode != effective.Mode || !SamePath(physical.InstallationDirectory, applicationDirectory))
        {
            throw new InvalidDataException("Physical approval and station policy must agree on generation, mode, station and installation.");
        }

        if (physical.StationReceiptSha256 is { } receipt)
            _ = packages.RequireReceipt(receipt);
        else if (physical.OfflineLockSha256 is { } bundle)
            _ = packages.RequireOfflineBundle(bundle);
        else
            throw new InvalidDataException("Physical operation requires an independent deployment pin.");
        return physical;
    }

    private static void RejectAmbiguousJson(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray()) RejectAmbiguousJson(item);
            return;
        }
        if (element.ValueKind != JsonValueKind.Object) return;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in element.EnumerateObject())
        {
            if (!names.Add(property.Name))
                throw new InvalidDataException($"Machine policy contains duplicate or case-colliding '{property.Name}' properties.");
            RejectAmbiguousJson(property.Value);
        }
    }

    private static void Validate(MachinePolicyDocument policy, string applicationDirectory,
        bool requirePrivilegedOwnership)
    {
        if (policy.SchemaVersion != 1 || policy.Generation <= 0 || policy.Revoked)
            throw new InvalidDataException("Machine policy v1 is missing, stale, or revoked.");
        if (string.IsNullOrWhiteSpace(policy.StationId) || policy.StationId.Length > 128
            || policy.StationId.Any(char.IsControl)
            || policy.StationMode is not ("production" or "commissioning" or "mock-qualified")
            || string.IsNullOrWhiteSpace(policy.Backend))
        {
            throw new InvalidDataException("Machine policy station identity, mode, or backend is invalid.");
        }

        var installation = CanonicalAbsolute(policy.InstallationDirectory, "policy installation");
        if (!SamePath(installation, applicationDirectory))
            throw new InvalidDataException("Machine policy names a different canonical Operator installation.");
        RequireSecurePath(installation, directory: true, requirePrivilegedOwnership);

        if (string.IsNullOrWhiteSpace(policy.ModulePath) || !IsHash(policy.ModuleSha256))
            throw new InvalidDataException("Machine policy must pin the station interlock module path and SHA-256 digest.");
        var module = ResolveUnder(installation, policy.ModulePath);
        RequireTrustedArtifact(module, policy.ModuleSha256, requirePrivilegedOwnership);

        var releasePins = (IsHash(policy.StationReceiptSha256) ? 1 : 0) + (IsHash(policy.OfflineLockSha256) ? 1 : 0);
        if (releasePins != 1)
            throw new InvalidDataException("Machine policy must pin exactly one station receipt or offline installation lock.");
        byte[] independentApproval;
        var receiptHash = policy.StationReceiptSha256;
        var stationReceipt = receiptHash is not null && IsHash(receiptHash);
        if (stationReceipt)
        {
            independentApproval = ReadTrustedArtifact(Path.Combine(Path.GetDirectoryName(installation)!, "station-receipt.json"),
                receiptHash!, requirePrivilegedOwnership);
        }
        else
        {
            independentApproval = ReadTrustedArtifact(Path.Combine(installation, "offline-bench-lock.json"),
                policy.OfflineLockSha256!, requirePrivilegedOwnership);
        }

        if (policy.Signers is not { Count: > 0 and <= 32 }
            || policy.Signers.Any(signer => signer.Revoked || string.IsNullOrWhiteSpace(signer.Id)
                || signer.Algorithm != "ECDSA-P256-SHA256" || string.IsNullOrWhiteSpace(signer.PublicKey))
            || policy.Signers.Select(signer => signer.Id).Distinct(StringComparer.Ordinal).Count() != policy.Signers.Count)
        {
            throw new InvalidDataException("Machine policy needs unique, current ECDSA station feedback signers.");
        }
        foreach (var signer in policy.Signers)
        {
            try
            {
                using var key = ECDsa.Create();
                key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(signer.PublicKey), out var used);
                if (used == 0) throw new CryptographicException();
            }
            catch (Exception error) when (error is FormatException or CryptographicException)
            { throw new InvalidDataException($"Machine policy signer '{signer.Id}' has an invalid public key.", error); }
        }

        if (policy.Programs is not { Count: > 0 and <= 4096 })
            throw new InvalidDataException("Machine policy contains no approved program inventory.");
        foreach (var program in policy.Programs)
        {
            if (program.Revoked || string.IsNullOrWhiteSpace(program.ProgramId)
                || !IsHash(program.PlanSha256) || !IsHash(program.SidecarSha256))
            {
                throw new InvalidDataException("Machine policy contains an incomplete or revoked program approval.");
            }

            var plan = ResolveUnder(installation, program.PlanPath);
            if (!string.Equals(Path.GetFileName(plan), program.ProgramId + ".TapPlan", StringComparison.Ordinal))
                throw new InvalidDataException("Machine policy program ID and installation-relative plan path disagree.");
        }
        var duplicate = policy.Programs.GroupBy(program => program.ProgramId, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(group => group.Count() != 1);
        if (duplicate is not null)
            throw new InvalidDataException($"Machine policy program '{duplicate.Key}' is ambiguous.");
        ValidateIndependentProgramApproval(policy, independentApproval, stationReceipt);
    }

    internal static void RequireTrustedArtifact(string path, string sha256, bool requirePrivilegedOwnership)
        => _ = ReadTrustedArtifact(path, sha256, requirePrivilegedOwnership);

    private static byte[] ReadTrustedArtifact(string path, string sha256, bool requirePrivilegedOwnership)
    {
        if (!IsHash(sha256)) throw new InvalidDataException("Machine policy artifact digest is invalid.");
        var (bytes, _) = ReadStable(path, requirePrivilegedOwnership, 64 * 1024 * 1024);
        var actual = Convert.ToHexString(SHA256.HashData(bytes));
        if (!CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(actual),
                System.Text.Encoding.ASCII.GetBytes(sha256.ToUpperInvariant())))
        {
            throw new InvalidDataException($"Machine-policy artifact changed: {Path.GetFileName(path)}.");
        }

        return bytes;
    }

    private static void ValidateIndependentProgramApproval(MachinePolicyDocument policy, byte[] bytes,
        bool stationReceipt)
    {
        using var document = JsonDocument.Parse(bytes);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("The independently pinned release approval must be a JSON object.");
        var files = UniqueProperty(root, "files");
        if (files.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("The independently pinned approval has no file inventory.");
        if (stationReceipt)
        {
            bool Has(string name)
            {
                return root.EnumerateObject().Any(field =>
                    field.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            }

            if (Has("programs"))
            {
                var version = UniqueProperty(root, "schemaVersion");
                var entries = UniqueProperty(root, "programs");
                if (version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number) || number != 2
                    || Has("program") || Has("plan") || Has("smoke") || entries.ValueKind != JsonValueKind.Array
                    || entries.GetArrayLength() != policy.Programs.Count)
                {
                    throw new InvalidDataException("A v2 station policy must approve the complete deployed program inventory.");
                }

                var remaining = new Dictionary<string, MachineProgramApproval>(StringComparer.Ordinal);
                foreach (var approval in policy.Programs)
                {
                    if (!remaining.TryAdd(approval.ProgramId, approval))
                        throw new InvalidDataException("Each program in the station policy must have a unique program ID.");
                }
                foreach (var entry in entries.EnumerateArray())
                {
                    if (!remaining.Remove(UniqueString(entry, "id"), out var program))
                        throw new InvalidDataException("The station receipt names a duplicate or unapproved program.");
                    RequireStationProgram(entry, program);
                }
                return;
            }

            if (policy.Programs.Count != 1 || (Has("schemaVersion") && UniqueProperty(root, "schemaVersion").GetRawText() != "1"))
                throw new InvalidDataException("A v1 station policy must approve its one uniquely inventoried deployed program.");
            RequireStationProgram(root, policy.Programs[0]);
            return;
        }

        void RequireStationProgram(JsonElement entry, MachineProgramApproval program)
        {
            var approval = UniqueProperty(entry, "program");
            var plan = "app/" + NormalizeRelative(program.PlanPath);
            var sidecar = NormalizeRelative(Path.ChangeExtension(plan, ".program.json"));
            var handoff = plan[..(plan.LastIndexOf('/') + 1)] + "bench-program.json";
            if (!plan.StartsWith("app/Programs/", StringComparison.Ordinal)
                || UniqueString(entry, "plan") != plan || UniqueString(approval, "programId") != program.ProgramId
                || UniqueString(approval, "planPath") != plan || UniqueString(approval, "sidecarPath") != sidecar
                || UniqueString(approval, "handoffPath") != handoff
                || !FixedHash(program.PlanSha256, UniqueString(approval, "planSha256"))
                || !FixedHash(program.SidecarSha256, UniqueString(approval, "sidecarSha256")))
            {
                throw new InvalidDataException("Machine policy program approval disagrees with the independently pinned station receipt.");
            }

            RequirePin(plan, program.PlanSha256);
            RequirePin(sidecar, program.SidecarSha256);
            RequirePin(handoff, UniqueString(approval, "handoffSha256"));
        }

        foreach (var program in policy.Programs)
        {
            RequirePin(program.PlanPath, program.PlanSha256);
            RequirePin(Path.ChangeExtension(program.PlanPath, ".program.json"), program.SidecarSha256);
        }
        void RequirePin(string path, string hash)
        {
            var normalized = NormalizeRelative(path);
            var matches = files.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object
                    && NormalizeRelative(UniqueString(item, "path")) == normalized)
                .Take(2).ToArray();
            if (matches.Length != 1 || (stationReceipt && UniqueString(matches[0], "path") != normalized)
                || !FixedHash(hash, UniqueString(matches[0], "sha256")))
            {
                throw new InvalidDataException($"Machine policy artifact '{normalized}' is not uniquely pinned by the independent inventory.");
            }
        }
    }

    private static JsonElement UniqueProperty(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("The independently pinned approval has an invalid object shape.");
        var matches = element.EnumerateObject()
            .Where(property => property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches.Length != 1 || matches[0].Name != name)
            throw new InvalidDataException($"The independently pinned approval needs one canonical '{name}' property.");
        return matches[0].Value;
    }

    private static string UniqueString(JsonElement element, string name)
    {
        var value = UniqueProperty(element, name);
        return value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()!
            : throw new InvalidDataException($"The independently pinned approval has an invalid '{name}'.");
    }

    private static string NormalizeRelative(string value) => value.Replace('\\', '/');

    private static bool FixedHash(string left, string right)
        => IsHash(left) && IsHash(right) && CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.ASCII.GetBytes(left.ToUpperInvariant()),
            System.Text.Encoding.ASCII.GetBytes(right.ToUpperInvariant()));

    private static (byte[] Bytes, FileIdentity Identity) ReadStable(string path, bool requirePrivilegedOwnership,
        int maximumBytes)
    {
        RequireSecurePath(path, directory: false, requirePrivilegedOwnership);
        var before = CaptureIdentity(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 16 * 1024, FileOptions.SequentialScan);
        if (stream.Length < 1 || stream.Length > maximumBytes)
            throw new InvalidDataException($"Trusted file has an unsupported size: {Path.GetFileName(path)}.");
        var bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new InvalidDataException("Trusted file grew while it was being read.");
        var after = CaptureIdentity(path);
        if (before != after || after.Length != bytes.LongLength)
            throw new InvalidDataException("Trusted file identity changed while it was being read.");
        RequireSecurePath(path, directory: false, requirePrivilegedOwnership);
        return (bytes, after);
    }

    private static void RequireSecurePath(string path, bool directory, bool requirePrivilegedOwnership)
    {
        path = Path.GetFullPath(path);
        if (directory ? !Directory.Exists(path) : !File.Exists(path))
            throw new InvalidDataException($"Required machine-policy {(directory ? "directory" : "file")} is missing: {path}");
        var stop = Path.GetPathRoot(path)!;
        for (var current = path; !SamePath(current, stop); current = Path.GetDirectoryName(current)!)
        {
            var attributes = File.GetAttributes(current);
            var info = Directory.Exists(current) ? (FileSystemInfo)new DirectoryInfo(current) : new FileInfo(current);
            if ((attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget is not null)
                throw new InvalidDataException($"Machine-policy paths cannot contain links: {current}");
            if (requirePrivilegedOwnership) RequirePrivilegedOwnerAndAcl(current, Directory.Exists(current));
        }
    }

    private static void RequirePrivilegedOwnerAndAcl(string path, bool directory)
    {
        if (OperatingSystem.IsWindows())
        {
            FileSystemSecurity security = directory
                ? FileSystemAclExtensions.GetAccessControl(new DirectoryInfo(path), AccessControlSections.Owner | AccessControlSections.Access)
                : FileSystemAclExtensions.GetAccessControl(new FileInfo(path), AccessControlSections.Owner | AccessControlSections.Access);
            var owner = security.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            if ((owner != system && owner != administrators) || !security.AreAccessRulesProtected)
                throw new InvalidDataException($"Machine-policy path is not Administrator/SYSTEM-owned with a protected ACL: {path}");
            var dangerous = FileSystemRights.Write | FileSystemRights.Modify | FileSystemRights.Delete
                | FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
            foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                var sid = (SecurityIdentifier)rule.IdentityReference;
                if (rule.AccessControlType == AccessControlType.Allow && (rule.FileSystemRights & dangerous) != 0
                    && sid != system && sid != administrators)
                {
                    throw new InvalidDataException($"Machine-policy path grants write, rename, or delete access outside Administrators/SYSTEM: {path}");
                }
            }
            return;
        }

        var status = UnixStatus.Read(path);
        if (status.Owner != 0 || (status.Mode & 0x12) != 0)
            throw new InvalidDataException($"Machine-policy path must be root-owned and not group/other writable: {path}");
        if (!directory && status.Links != 1)
            throw new InvalidDataException($"Machine-policy files cannot have alternate hard-link names: {path}");
    }

    private static FileIdentity CaptureIdentity(string path)
    {
        var info = new FileInfo(path);
        var status = OperatingSystem.IsWindows() ? default : UnixStatus.Read(path);
        return new(info.Length, info.LastWriteTimeUtc.Ticks, status.Device, status.Node);
    }

    private static string ResolveUnder(string root, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative))
            throw new InvalidDataException("Machine policy paths must be installation-relative.");
        var full = Path.GetFullPath(relative, root);
        var relation = Path.GetRelativePath(root, full);
        if (Path.IsPathRooted(relation) || relation == ".." || relation.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidDataException("Machine policy path leaves its canonical installation.");
        return full;
    }

    private static string CanonicalAbsolute(string path, string label)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.IndexOfAny(['\r', '\n']) >= 0)
            throw new InvalidDataException($"Machine {label} must be an absolute single-line path.");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    private static bool IsHash(string? value)
        => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static bool SamePath(string left, string right)
        => string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private readonly record struct FileIdentity(long Length, long Modified, ulong Device, ulong Node);

    private readonly record struct UnixStatus(ulong Device, ulong Node, uint Mode, uint Owner, ulong Links)
    {
        internal static UnixStatus Read(string path)
        {
            NativeStat value = default;
            if (LStat(path, ref value) != 0) throw new IOException($"Cannot inspect trusted path '{path}'.", new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()));
            return OperatingSystem.IsMacOS()
                ? new(value.MacDevice, value.MacNode, value.MacMode, value.MacOwner, value.MacLinks)
                : new(value.LinuxDevice, value.LinuxNode, value.LinuxMode, value.LinuxOwner, value.LinuxLinks);
        }

        [DllImport("libc", EntryPoint = "lstat", SetLastError = true)]
        private static extern int LStat([MarshalAs(UnmanagedType.LPUTF8Str)] string path, ref NativeStat value);

        [StructLayout(LayoutKind.Explicit, Size = 256)]
        private struct NativeStat
        {
            [FieldOffset(0)] internal ulong LinuxDevice;
            [FieldOffset(8)] internal ulong LinuxNode;
            [FieldOffset(16)] internal ulong LinuxLinks;
            [FieldOffset(24)] internal uint LinuxMode;
            [FieldOffset(28)] internal uint LinuxOwner;
            [FieldOffset(0)] internal uint MacDevice;
            [FieldOffset(4)] internal ushort MacMode;
            [FieldOffset(6)] internal ushort MacLinks;
            [FieldOffset(8)] internal ulong MacNode;
            [FieldOffset(16)] internal uint MacOwner;
        }
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(MachinePolicyDocument))]
internal partial class PhysicalPolicyJsonContext : JsonSerializerContext;
