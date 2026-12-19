using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace HardwareTest.MachinePolicy;

public static class MachinePolicyLoader
{
    public const int SchemaVersion = 1;
    public const string PolicyFileName = "policy.json";
    private const int MaxPolicyBytes = 1024 * 1024;

    public static string DefaultPolicyPath()
    {
        if (OperatingSystem.IsLinux()) return "/etc/hardwaretest/policy.json";
        if (OperatingSystem.IsMacOS()) return "/Library/Application Support/HardwareTest/policy.json";
        if (OperatingSystem.IsWindows())
        {
            return Path.Combine(
                WindowsAuthority.CommonData(),
                "HardwareTest",
                PolicyFileName);
        }

        throw new PlatformNotSupportedException("HardwareTest machine policy supports Windows, Linux, and macOS only.");
    }

    public static EffectiveMachinePolicy LoadForExecutable(string executablePath)
        => LoadForExecutable(executablePath, PlatformMachineTrustProvider.Instance, DefaultPolicyPath(), DateTimeOffset.UtcNow);

    public static EffectiveMachinePolicy? TryLoadForExecutable(string executablePath)
        => TryLoadForExecutable(executablePath, PlatformMachineTrustProvider.Instance, DefaultPolicyPath(),
            DateTimeOffset.UtcNow, File.GetAttributes);

    internal static EffectiveMachinePolicy LoadForExecutable(
        string executablePath,
        IMachineTrustProvider trust,
        string policyPath,
        DateTimeOffset now)
        => LoadCore(executablePath, trust, policyPath, now);

    internal static EffectiveMachinePolicy? TryLoadForExecutable(
        string executablePath,
        IMachineTrustProvider trust,
        string policyPath,
        DateTimeOffset now,
        Func<string, FileAttributes> getAttributes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        ArgumentNullException.ThrowIfNull(trust);
        ArgumentException.ThrowIfNullOrWhiteSpace(policyPath);
        ArgumentNullException.ThrowIfNull(getAttributes);

        // This probe recognizes only an unprovisioned default location. It grants no
        // authority: every present policy still passes through the trusted open below.
        try
        {
            _ = getAttributes(policyPath);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }

        return LoadCore(executablePath, trust, policyPath, now);
    }

    private static EffectiveMachinePolicy LoadCore(
        string executablePath,
        IMachineTrustProvider trust,
        string policyPath,
        DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        ArgumentNullException.ThrowIfNull(trust);
        ArgumentException.ThrowIfNullOrWhiteSpace(policyPath);

        using (var policyLease = trust.OpenRead(policyPath))
        {
            var policyBytes = ReadBounded(policyLease.Content, "machine policy");
            var policy = ReadJson(policyBytes, MachinePolicyJsonContext.Default.StationMachinePolicyV1, "machine policy");
            ValidatePolicyShape(policy);

            var policyDirectory = Path.GetDirectoryName(Path.GetFullPath(policyLease.CanonicalPath))
                ?? throw new MachinePolicyException("Machine policy has no canonical parent directory.");
            var evidencePath = CanonicalAbsolute(policy.ReleaseEvidencePath, "release evidence");
            if (!IsUnder(policyDirectory, evidencePath) || SamePath(policyLease.CanonicalPath, evidencePath))
            {
                throw new MachinePolicyException("Release evidence must be a separate file inside the protected machine-policy directory.");
            }

            using var evidenceLease = trust.OpenRead(evidencePath);
            var evidenceBytes = ReadBounded(evidenceLease.Content, "release evidence");
            RequireDigest(evidenceBytes, policy.ReleaseEvidenceSha256, "release evidence");
            var evidence = ReadJson(evidenceBytes, MachinePolicyJsonContext.Default.MachineReleaseEvidenceV1, "release evidence");
            ValidateEvidence(policy, evidence, now);

            var installation = CanonicalAbsolute(policy.InstallationPath, "installation");
            if (OperatingSystem.IsWindows()) WindowsAuthority.RequireDeploymentDirectory(installation);
            if (!SamePath(installation, CanonicalAbsolute(evidence.InstallationPath, "release installation")))
            {
                throw new MachinePolicyException("Machine policy and release evidence name different installations.");
            }
            if (IsUnder(installation, policyLease.CanonicalPath) || IsUnder(installation, evidenceLease.CanonicalPath))
            {
                throw new MachinePolicyException("Machine authority files must remain outside the installed release.");
            }

            var binaryDirectory = policy.Packages?.OfflineBundlePins is { Length: > 0 }
                && File.Exists(Path.Combine(installation, "offline-bench-installation.json"))
                ? installation : Path.Combine(installation, "app");
            var operatorPath = Path.Combine(binaryDirectory, OperatingSystem.IsWindows() ? "HardwareTest.exe" : "HardwareTest");
            var workerPath = Path.Combine(binaryDirectory, OperatingSystem.IsWindows() ? "HardwareTest.OpenTap.Worker.exe" : "HardwareTest.OpenTap.Worker");
            using var operatorLease = trust.OpenRead(operatorPath);
            using var workerLease = trust.OpenRead(workerPath);
            RequireStreamDigest(operatorLease.Content, evidence.OperatorSha256, "Operator executable");
            RequireStreamDigest(workerLease.Content, evidence.WorkerSha256, "Worker executable");

            var requested = CanonicalAbsolute(executablePath, "executable");
            if (!SamePath(requested, operatorLease.CanonicalPath) && !SamePath(requested, workerLease.CanonicalPath))
            {
                throw new MachinePolicyException("The executable is outside the release selected by machine policy.");
            }

            var backend = ParseBackend(policy.Mode, policy.Signing);
            var moduleRoot = string.Empty;
            var modulePath = string.Empty;
            var moduleSha256 = string.Empty;
            if (backend == MachineSigningBackend.Pkcs11)
            {
                if (OperatingSystem.IsMacOS())
                {
                    throw new MachinePolicyException("PKCS#11 is disabled on macOS until sealed loading and platform signature validation are supported.");
                }

                if (OperatingSystem.IsLinux() && trust is PlatformMachineTrustProvider)
                    PlatformMachineTrustProvider.LinuxTrust.RequireFixedBacking(
                        policyLease, evidenceLease, operatorLease, workerLease);
                moduleRoot = CanonicalAbsolute(policy.Signing.ModuleRoot, "PKCS#11 module root");
                if (OperatingSystem.IsWindows()) WindowsAuthority.RequireDeploymentDirectory(moduleRoot);
                modulePath = CanonicalAbsolute(policy.Signing.ModulePath, "PKCS#11 module path");
                if (!IsUnder(moduleRoot, modulePath) || SamePath(moduleRoot, modulePath))
                {
                    throw new MachinePolicyException("PKCS#11 module path must name a file below its protected module root.");
                }
                if (IsUnder(installation, moduleRoot) || IsUnder(installation, modulePath))
                {
                    throw new MachinePolicyException("PKCS#11 policy and module authority must remain outside the installed release.");
                }
                moduleSha256 = NormalizeDigest(policy.Signing.ModuleSha256, "PKCS#11 module");
            }

            var signers = NormalizeSigners(policy.Signing.ApprovedSignerThumbprints);
            using var identity = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            identity.AppendData(policyBytes);
            identity.AppendData(evidenceBytes);
            return new EffectiveMachinePolicy(
                policyLease.CanonicalPath,
                Convert.ToHexString(identity.GetHashAndReset()),
                policy.Generation,
                policy.StationId,
                policy.Mode,
                installation,
                evidence.ReleaseId,
                backend,
                moduleRoot,
                modulePath,
                moduleSha256,
                signers,
                policy.AllowPresenceWhenSigningUnavailable)
            {
                OperatorPath = operatorLease.CanonicalPath,
                WorkerPath = workerLease.CanonicalPath,
                PolicySha256 = Convert.ToHexString(SHA256.HashData(policyBytes)),
            };
        }
    }

    private static void ValidatePolicyShape(StationMachinePolicyV1 policy)
    {
        if (policy.SchemaVersion != SchemaVersion || policy.Generation < 1)
            throw new MachinePolicyException("Machine policy schema and generation must both be version 1 or newer.");
        if (!PortableIdentifier(policy.StationId))
            throw new MachinePolicyException("Machine policy stationId must be a portable nonempty identifier.");
        if (policy.Mode is not ("production" or "maintenance" or "isolated-nonproduction"))
            throw new MachinePolicyException("Machine policy mode must be production, isolated-nonproduction or maintenance.");
        if (policy.Signing is null)
            throw new MachinePolicyException("Machine policy signing section is required.");
        _ = NormalizeDigest(policy.ReleaseEvidenceSha256, "release evidence");
    }

    private static void ValidateEvidence(StationMachinePolicyV1 policy, MachineReleaseEvidenceV1 evidence, DateTimeOffset now)
    {
        if (evidence.SchemaVersion != SchemaVersion || evidence.Generation != policy.Generation)
            throw new MachinePolicyException("Release evidence is stale or belongs to another policy generation.");
        if (!string.Equals(evidence.StationId, policy.StationId, StringComparison.Ordinal) || !PortableIdentifier(evidence.ReleaseId))
            throw new MachinePolicyException("Release evidence station or release identity does not match machine policy.");
        if (evidence.Revoked)
            throw new MachinePolicyException("The machine release evidence is revoked.");
        if (!DateTimeOffset.TryParse(evidence.ValidAfterUtc, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var after)
            || !DateTimeOffset.TryParse(evidence.ValidUntilUtc, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var until)
            || after > now || until <= now || until <= after)
        {
            throw new MachinePolicyException("Release evidence validity interval is malformed, stale, or not yet active.");
        }
        _ = NormalizeDigest(evidence.OperatorSha256, "Operator executable");
        _ = NormalizeDigest(evidence.WorkerSha256, "Worker executable");
    }

    private static MachineSigningBackend ParseBackend(string mode, MachineSigningPolicyV1 signing)
    {
        if (!Enum.TryParse<MachineSigningBackend>(signing.Backend, true, out var backend)
            || !Enum.IsDefined(backend))
        {
            throw new MachinePolicyException("Machine policy signing backend must be Disabled, Pkcs11, or Windows.");
        }
        if (mode != "production" && backend != MachineSigningBackend.Disabled)
            throw new MachinePolicyException("Nonproduction and maintenance modes must disable physical signing.");
        if (backend == MachineSigningBackend.Windows && !OperatingSystem.IsWindows())
            throw new MachinePolicyException("Windows certificate-store signing is approved only on Windows.");
        return backend;
    }

    public static string? NormalizeCertificateThumbprint(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        Span<char> hex = stackalloc char[40];
        var count = 0;
        foreach (var character in value)
        {
            if (char.IsWhiteSpace(character) || character is ':' or '-') continue;
            if (!char.IsAsciiHexDigit(character) || count == hex.Length) return null;
            hex[count++] = char.ToUpperInvariant(character);
        }
        return count == hex.Length ? new string(hex) : null;
    }

    private static IReadOnlyList<string> NormalizeSigners(IEnumerable<string>? source)
    {
        var result = new List<string>();
        foreach (var raw in source ?? [])
        {
            var value = NormalizeCertificateThumbprint(raw)
                ?? throw new MachinePolicyException("Approved certificate thumbprints must contain exactly 40 hexadecimal characters.");
            if (!result.Contains(value, StringComparer.Ordinal)) result.Add(value);
        }
        return result.AsReadOnly();
    }

    private static T ReadJson<T>(byte[] bytes, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type, string label)
        where T : class
    {
        try
        {
            using var document = JsonDocument.Parse(bytes);
            RequireUnambiguous(document.RootElement);
            return JsonSerializer.Deserialize(bytes, type)
                   ?? throw new MachinePolicyException($"The {label} document is null.");
        }
        catch (MachinePolicyException) { throw; }
        catch (JsonException error)
        {
            throw new MachinePolicyException($"The {label} document is malformed: {error.Message}");
        }
    }

    private static void RequireUnambiguous(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name))
                    throw new MachinePolicyException($"Machine authority document contains duplicate property '{property.Name}'.");
                RequireUnambiguous(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray()) RequireUnambiguous(item);
        }
    }

    private static byte[] ReadBounded(Stream input, string label)
    {
        if (input.CanSeek) input.Position = 0;
        using var output = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var count = input.Read(buffer, 0, buffer.Length);
            if (count == 0) break;
            if (output.Length + count > MaxPolicyBytes)
                throw new MachinePolicyException($"The {label} document exceeds {MaxPolicyBytes} bytes.");
            output.Write(buffer, 0, count);
        }
        return output.ToArray();
    }

    private static void RequireDigest(byte[] bytes, string configured, string label)
    {
        var expected = Convert.FromHexString(NormalizeDigest(configured, label));
        var actual = SHA256.HashData(bytes);
        if (!CryptographicOperations.FixedTimeEquals(actual, expected))
            throw new MachinePolicyException($"The {label} digest does not match machine policy.");
    }

    private static void RequireStreamDigest(Stream input, string configured, string label)
    {
        if (input.CanSeek) input.Position = 0;
        var actual = SHA256.HashData(input);
        if (input.CanSeek) input.Position = 0;
        var expected = Convert.FromHexString(NormalizeDigest(configured, label));
        if (!CryptographicOperations.FixedTimeEquals(actual, expected))
            throw new MachinePolicyException($"The {label} digest does not match release evidence.");
    }

    private static string NormalizeDigest(string value, string label)
    {
        var digest = value.Trim();
        if (digest.Length != 64 || !digest.All(char.IsAsciiHexDigit))
            throw new MachinePolicyException($"The {label} SHA-256 must contain exactly 64 hexadecimal characters.");
        return digest.ToUpperInvariant();
    }

    private static string CanonicalAbsolute(string path, string label)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0') || !Path.IsPathFullyQualified(path))
            throw new MachinePolicyException($"Machine policy {label} path must be an absolute local path.");
        try { return Path.GetFullPath(path); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        { throw new MachinePolicyException($"Machine policy {label} path is invalid."); }
    }

    private static bool PortableIdentifier(string value)
        => !string.IsNullOrWhiteSpace(value) && value.Length <= 128
           && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.');

    private static bool IsUnder(string root, string path)
    {
        var relative = Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(path));
        return relative != "." && !Path.IsPathRooted(relative)
               && relative != ".."
               && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
               && !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static bool SamePath(string left, string right)
        => string.Equals(Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar),
            Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
