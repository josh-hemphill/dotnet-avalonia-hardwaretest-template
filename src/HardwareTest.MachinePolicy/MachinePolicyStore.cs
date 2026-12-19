using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;

namespace HardwareTest.MachinePolicy;

/// <summary>Resolves policy only from the operating system's fixed machine configuration location.</summary>
public static class MachinePolicyStore
{
    public const string ProductionMode = "production";
    public const string AuthoringDevelopmentMode = "authoring-development";
    public const int MaximumPolicyBytes = 4 * 1024 * 1024;

    public static MachinePolicySnapshot LoadRequired(CancellationToken cancellationToken = default)
        => LoadRequired(DefaultCandidates(), cancellationToken);

    public static bool IsProvisioned() => DefaultCandidates().Any(EntryExists);

    internal static MachinePolicySnapshot LoadRequired(IEnumerable<string> candidates, CancellationToken cancellationToken = default)
    {
        var present = candidates.Select(Path.GetFullPath).Where(EntryExists).Distinct(PathComparer).ToArray();
        if (present.Length == 0)
            throw new InvalidDataException($"Protected HardwareTest machine policy is missing. Provision policy.json at {string.Join(" or ", DefaultCandidates())}.");
        if (present.Length != 1)
            throw new InvalidDataException("HardwareTest machine policy is ambiguous; retain exactly one operating-system policy.json.");

        var bytes = SecurePolicyFile.Read(present[0], MaximumPolicyBytes, cancellationToken);
        RequireUniqueJson(bytes);
        var station = JsonSerializer.Deserialize(bytes, MachinePolicyJsonContext.Default.StationMachinePolicyV1)
            ?? throw new InvalidDataException("Station policy is missing.");
        var policy = station.Packages ?? throw new InvalidDataException("No protected package pins.");
        if (station.SchemaVersion != 1 || station.Generation < 1 || station.StationId != policy.StationId
            || !string.Equals(Path.GetFullPath(station.InstallationPath), Path.GetFullPath(policy.InstallationDirectory),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
            || !MatchesStationMode(station.Mode, policy.StationMode))
            throw new InvalidDataException("Inconsistent station and package policy.");
        Validate(policy);
        return new(present[0], bytes, policy);
    }

    // Isolated stations use the same approved release pins, never unsigned developer homes.
    internal static bool MatchesStationMode(string station, string packages)
        => station switch
        {
            "production" or "isolated-nonproduction" => packages == ProductionMode,
            "maintenance" => packages == AuthoringDevelopmentMode,
            _ => false,
        };

    internal static MachinePolicySnapshot ParseForTests(byte[] bytes, string path = "/protected-test-policy.json")
    {
        RequireUniqueJson(bytes);
        var policy = JsonSerializer.Deserialize(bytes, PackagePolicyJsonContext.Default.MachinePolicyV1)
            ?? throw new InvalidDataException("HardwareTest machine policy is empty.");
        Validate(policy);
        return new(path, bytes, policy);
    }

    public static string[] DefaultCandidates()
    {
        if (OperatingSystem.IsWindows())
        {
            var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData,
                Environment.SpecialFolderOption.DoNotVerify);
            if (string.IsNullOrWhiteSpace(programData)) programData = @"C:\ProgramData";
            return [Path.Combine(programData, "HardwareTest", "policy.json")];
        }
        if (OperatingSystem.IsMacOS()) return ["/Library/Application Support/HardwareTest/policy.json"];
        return ["/etc/hardwaretest/policy.json"];
    }

    public static bool IsSha256(string? value)
        => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static void Validate(MachinePolicyV1 policy)
    {
        if (policy.SchemaVersion != 1 || policy.StationMode is not (ProductionMode or AuthoringDevelopmentMode)
            || string.IsNullOrWhiteSpace(policy.StationId) || policy.StationId.Length > 128
            || policy.StationId.Any(character => !(char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.'))
            || string.IsNullOrWhiteSpace(policy.Backend) || !Path.IsPathFullyQualified(policy.InstallationDirectory)
            || !Path.IsPathFullyQualified(policy.ModulePath) || !IsSha256(policy.ModuleSha256)
            || policy.ApprovedSigners is null || policy.PackagePins is null || policy.OfflineBundlePins is null
            || policy.ReleasePins is null || policy.AuthoringPins is null || policy.ApprovedSigners.Length == 0
            || policy.ApprovedSigners.Any(string.IsNullOrWhiteSpace)
            || policy.PackagePins.Any(pin => pin is null) || policy.OfflineBundlePins.Any(pin => pin is null)
            || policy.ReleasePins.Any(pin => pin is null) || policy.AuthoringPins.Any(pin => pin is null))
        {
            throw new InvalidDataException("HardwareTest machine policy identity, mode, installation, backend, module digest and signers must be complete.");
        }

        var signers = policy.ApprovedSigners.ToHashSet(StringComparer.Ordinal);
        if (signers.Count != policy.ApprovedSigners.Length
            || !IsUnder(policy.InstallationDirectory, policy.ModulePath)
            || !Unique(policy.PackagePins.Select(pin => pin.Sha256))
            || !Unique(policy.OfflineBundlePins.Select(pin => pin.ManifestSha256))
            || !Unique(policy.ReleasePins.Select(pin => pin.ReceiptSha256 + "\0" + pin.ReleaseSha256 + "\0" + pin.RuntimeIdentifier))
            || !Unique(policy.AuthoringPins.Select(pin => string.Join("\0", pin.ReleaseSha256, pin.RuntimeIdentifier,
                pin.BuildHostSha256, pin.ToolSha256, pin.RuntimeSha256, pin.StageSha256, pin.HomeSha256)))
            || policy.PackagePins.Any(pin => pin is null || !IsSha256(pin.Sha256) || !signers.Contains(pin.Signer)
                || string.IsNullOrWhiteSpace(pin.Name) || string.IsNullOrWhiteSpace(pin.Version))
            || policy.OfflineBundlePins.Any(pin => pin is null || !IsSha256(pin.ManifestSha256) || !signers.Contains(pin.Signer)
                || string.IsNullOrWhiteSpace(pin.TargetOS) || string.IsNullOrWhiteSpace(pin.TargetArchitecture)
                || string.IsNullOrWhiteSpace(pin.RequiredOperatorBuild))
            || policy.ReleasePins.Any(pin => pin is null || !IsSha256(pin.ReceiptSha256) || !IsSha256(pin.ReleaseSha256)
                || string.IsNullOrWhiteSpace(pin.RuntimeIdentifier) || !signers.Contains(pin.Signer))
            || policy.AuthoringPins.Any(pin => pin is null || !IsSha256(pin.ReleaseSha256)
                || !IsSha256(pin.BuildHostSha256) || !IsSha256(pin.ToolSha256)
                || !IsSha256(pin.RuntimeSha256) || !IsSha256(pin.StageSha256) || !IsSha256(pin.HomeSha256)
                || string.IsNullOrWhiteSpace(pin.RuntimeIdentifier) || !signers.Contains(pin.Signer)))
        {
            throw new InvalidDataException("HardwareTest machine policy pins must be unique complete SHA-256 approvals from declared signers.");
        }

        if (policy.StationMode == ProductionMode && policy.AuthoringDevelopment is not null)
            throw new InvalidDataException("Production machine policy cannot enable unsigned authoring development.");
        if (policy.StationMode == AuthoringDevelopmentMode && policy.AuthoringPins.Length != 0)
            throw new InvalidDataException("Authoring-development machine policy cannot authorize production homes or staged releases.");
        if (policy.AuthoringDevelopment is { } development
            && (!development.AllowUnsignedPackages || !Path.IsPathFullyQualified(development.HomeRoot)
                || SamePath(policy.InstallationDirectory, development.HomeRoot)
                || IsUnder(policy.InstallationDirectory, development.HomeRoot) || IsUnder(development.HomeRoot, policy.InstallationDirectory)))
        {
            throw new InvalidDataException("Authoring development policy must use a separate absolute disposable-home root.");
        }
    }

    private static bool Unique(IEnumerable<string> values)
    {
        var array = values.ToArray();
        return array.Length == array.Distinct(StringComparer.OrdinalIgnoreCase).Count();
    }

    private static void RequireUniqueJson(byte[] bytes)
    {
        using var document = JsonDocument.Parse(bytes);
        Inspect(document.RootElement);
        static void Inspect(JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.Object)
            {
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var property in element.EnumerateObject())
                {
                    if (!names.Add(property.Name))
                        throw new InvalidDataException("HardwareTest machine policy contains duplicate or case-colliding properties.");
                    Inspect(property.Value);
                }
            }
            else if (element.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in element.EnumerateArray()) Inspect(item);
            }
        }
    }

    private static bool IsUnder(string root, string path)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var relative = Path.GetRelativePath(root, path);
        return relative != "." && !Path.IsPathRooted(relative) && relative != ".."
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static bool SamePath(string left, string right)
        => string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static bool EntryExists(string path)
    {
        try { return File.Exists(path) || Directory.Exists(path) || new FileInfo(path).LinkTarget is not null; }
        catch (IOException) { return true; }
        catch (UnauthorizedAccessException) { return true; }
    }

    private static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static class SecurePolicyFile
    {
        internal static byte[] Read(string path, int maximum, CancellationToken token)
        {
            if (OperatingSystem.IsWindows()) return ReadWindows(path, maximum, token);
            return ReadUnix(path, maximum, token);
        }

        private static byte[] ReadUnix(string path, int maximum, CancellationToken token)
        {
            RequireUnixAncestors(path);
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 64 * 1024, FileOptions.SequentialScan);
            var opened = UnixIdentity.FromHandle(input.SafeFileHandle.DangerousGetHandle());
            var named = UnixIdentity.FromPath(path);
            RequireUnixPolicyEntry(named, directory: false, path);
            if (!opened.SameFile(named)) throw new InvalidDataException("Machine policy path changed while its protected handle was opened.");
            var bytes = ReadBounded(input, maximum, token);
            var after = UnixIdentity.FromPath(path);
            RequireUnixPolicyEntry(after, directory: false, path);
            if (!opened.SameFile(after)) throw new InvalidDataException("Machine policy path changed while its protected snapshot was read.");
            return bytes;
        }

        private static void RequireUnixAncestors(string path)
        {
            var full = Path.GetFullPath(path);
            var directory = Path.GetDirectoryName(full) ?? throw new InvalidDataException("Machine policy path has no parent.");
            var ancestors = new Stack<string>();
            for (var current = directory; current is not null; current = Path.GetDirectoryName(current))
            {
                ancestors.Push(current);
                if (Path.GetPathRoot(current) == current) break;
            }
            foreach (var ancestor in ancestors) RequireUnixPolicyEntry(UnixIdentity.FromPath(ancestor), directory: true, ancestor);
        }

        private static void RequireUnixPolicyEntry(UnixIdentity identity, bool directory, string path)
        {
            if (identity.UserId != 0 || (directory ? !identity.IsDirectory : !identity.IsRegular)
                || identity.IsSymbolicLink
                || (identity.Mode & 0x12) != 0)
            {
                throw new InvalidDataException($"Machine policy path must be root-owned, local, link-free and not group/other writable: {path}");
            }
        }

        [SupportedOSPlatform("windows")]
        private static byte[] ReadWindows(string path, int maximum, CancellationToken token)
        {
            var full = Path.GetFullPath(path);
            var directory = Path.GetDirectoryName(full) ?? throw new InvalidDataException("Machine policy path has no parent.");
            for (var current = directory; current is not null; current = Path.GetDirectoryName(current))
            {
                RequireWindowsEntry(current, directory: true, requireProtectedAcl: SameWindowsPath(current, directory));
                if (Path.GetPathRoot(current) == current) break;
            }
            RequireWindowsEntry(full, directory: false, requireProtectedAcl: true);
            using var input = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 64 * 1024, FileOptions.SequentialScan);
            var bytes = ReadBounded(input, maximum, token);
            RequireWindowsEntry(full, directory: false, requireProtectedAcl: true);
            return bytes;
        }

        [SupportedOSPlatform("windows")]
        private static void RequireWindowsEntry(string path, bool directory, bool requireProtectedAcl)
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0 || ((attributes & FileAttributes.Directory) != 0) != directory)
                throw new InvalidDataException($"Machine policy path must be local and link-free: {path}");
            FileSystemSecurity security = directory
                ? new DirectoryInfo(path).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access)
                : new FileInfo(path).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
            var owner = (SecurityIdentifier?)security.GetOwner(typeof(SecurityIdentifier));
            if (!IsPrivileged(owner) || (requireProtectedAcl && !security.AreAccessRulesProtected))
                throw new InvalidDataException($"Machine policy path must be owned by SYSTEM or Administrators with protected ACLs: {path}");
            const FileSystemRights mutation = FileSystemRights.WriteData | FileSystemRights.AppendData
                | FileSystemRights.CreateDirectories | FileSystemRights.CreateFiles | FileSystemRights.WriteExtendedAttributes
                | FileSystemRights.WriteAttributes | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles
                | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
            foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                if (rule.AccessControlType == AccessControlType.Allow && (rule.FileSystemRights & mutation) != 0
                    && !IsPrivileged((SecurityIdentifier)rule.IdentityReference))
                {
                    throw new InvalidDataException($"Machine policy path grants write, rename or delete authority outside SYSTEM and Administrators: {path}");
                }
            }
        }

        [SupportedOSPlatform("windows")]
        private static bool IsPrivileged(SecurityIdentifier? identity)
            => identity is not null && (identity.IsWellKnown(WellKnownSidType.LocalSystemSid)
                || identity.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid));

        private static bool SameWindowsPath(string left, string right)
            => string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)), StringComparison.OrdinalIgnoreCase);

        private static byte[] ReadBounded(Stream input, int maximum, CancellationToken token)
        {
            if (input.CanSeek && input.Length > maximum) throw new InvalidDataException("Machine policy exceeds the supported size.");
            using var output = new MemoryStream();
            var buffer = new byte[64 * 1024];
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var read = input.Read(buffer, 0, Math.Min(buffer.Length, maximum + 1 - checked((int)output.Length)));
                if (read == 0) break;
                output.Write(buffer, 0, read);
                if (output.Length > maximum) throw new InvalidDataException("Machine policy exceeds the supported size.");
            }
            return output.ToArray();
        }

        private readonly record struct UnixIdentity(ulong Device, ulong Inode, uint Mode, uint UserId)
        {
            internal bool IsDirectory => (Mode & 0xF000) == 0x4000;
            internal bool IsRegular => (Mode & 0xF000) == 0x8000;
            internal bool IsSymbolicLink => (Mode & 0xF000) == 0xA000;
            internal bool SameFile(UnixIdentity other) => Device == other.Device && Inode == other.Inode;

            internal static UnixIdentity FromPath(string path)
            {
                var data = new byte[256];
                if (lstat(path, data) != 0) throw new IOException($"Cannot inspect protected machine policy path '{path}'.", new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()));
                return Parse(data);
            }

            internal static UnixIdentity FromHandle(IntPtr handle)
            {
                var data = new byte[256];
                if (fstat(handle.ToInt32(), data) != 0) throw new IOException("Cannot inspect protected machine policy handle.", new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()));
                return Parse(data);
            }

            private static UnixIdentity Parse(byte[] data)
            {
                if (!BitConverter.IsLittleEndian) throw new PlatformNotSupportedException("Machine policy requires a little-endian supported platform.");
                if (OperatingSystem.IsMacOS())
                    return new(BinaryPrimitives.ReadUInt32LittleEndian(data), BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(8)),
                        BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(4)), BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(16)));
                if (RuntimeInformation.ProcessArchitecture == Architecture.X64)
                    return new(BinaryPrimitives.ReadUInt64LittleEndian(data), BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(8)),
                        BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(24)), BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(28)));
                if (RuntimeInformation.ProcessArchitecture == Architecture.Arm64)
                    return new(BinaryPrimitives.ReadUInt64LittleEndian(data), BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(8)),
                        BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(16)), BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(24)));
                throw new PlatformNotSupportedException("Machine policy supports Windows, macOS, Linux x64 and Linux arm64.");
            }
        }

        [DllImport("libc", SetLastError = true)]
        private static extern int lstat([MarshalAs(UnmanagedType.LPUTF8Str)] string path, [Out] byte[] stat);
        [DllImport("libc", SetLastError = true)]
        private static extern int fstat(int fileDescriptor, [Out] byte[] stat);
    }
}
