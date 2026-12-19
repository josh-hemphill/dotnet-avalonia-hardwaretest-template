using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace HardwareTest.MachinePolicy;

/// <summary>Verify and hold the complete Windows path before any trust consumer reads the file.</summary>
internal static class WindowsAuthority
{
    private const uint GenericRead = 0x80000000;
    private const uint ReadControl = 0x00020000;
    private const uint FileReadAttributes = 0x00000080;
    private const uint FileShareRead = 0x00000001;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint FileAttributeDirectory = 0x10;
    private const uint FileAttributeReparsePoint = 0x400;
    private const uint OwnerSecurityInformation = 0x00000001;
    private const uint DaclSecurityInformation = 0x00000004;
    private const int AclSizeInformationClass = 2;
    private const int AccessAllowedAceType = 0;
    private const int AccessAllowedCompoundAceType = 4;
    private const int AccessAllowedObjectAceType = 5;
    private const int AccessAllowedCallbackAceType = 9;
    private const int AccessAllowedCallbackObjectAceType = 11;
    private const uint AceObjectTypePresent = 0x1;
    private const uint AceInheritedObjectTypePresent = 0x2;
    private const uint UnsafeAccess = 0x40000000 | 0x10000000 | 0x00000002 | 0x00000004
                                             | 0x00000010 | 0x00000100 | 0x00010000 | 0x00040000
                                             | 0x00080000 | 0x00000040;
    private static readonly string[] TrustedOwners = ["S-1-5-18", "S-1-5-32-544"];

    internal enum Container { Strict, SystemRoot, CommonData }
    internal enum Reader { PackagePolicy, SigningPolicy, Binary }
    internal const string Installer = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";

    internal static string CommonData()
        => RequireKnownPath(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData,
            Environment.SpecialFolderOption.DoNotVerify));

    private static string SystemRoot()
        => Path.GetPathRoot(RequireKnownPath(Environment.SystemDirectory))
            ?? throw new InvalidDataException("Windows system volume is unavailable.");

    internal static string RequireKnownPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)
            || !string.Equals(Path.GetFullPath(path), path, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Canonical Windows machine directories are unavailable.");
        return Path.TrimEndingDirectorySeparator(path);
    }

    internal static void RequireDeploymentDirectory(string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (SameWindowsPath(full, CommonData()) || SameWindowsPath(full, SystemRoot()))
            throw new InvalidDataException("Use a dedicated protected installation or module directory.");
    }

    internal readonly record struct Step(string Path, bool Directory, Container Kind, bool Protected)
    {
        internal void RequireOwner(string sid, bool protectedAcl)
        {
            if (!TrustedOwners.Contains(sid, StringComparer.Ordinal) && !(Kind == Container.SystemRoot && sid == Installer))
                throw new InvalidDataException($"Trusted Windows path '{Path}' has an untrusted owner.");
            if (Protected && !protectedAcl)
                throw new InvalidDataException($"Windows policy path '{Path}' must have a protected DACL.");
        }

        internal void CheckGrant(string sid, uint access, byte flags)
        {
            if (TrustedOwners.Contains(sid, StringComparer.Ordinal)) return;
            // Inherit-only entries do not apply here. Every existing descendant is
            // checked on its own handle, including all effective inherited grants.
            if (Kind != Container.Strict && (flags & 0x08) != 0) return;
            uint permitted = Kind switch
            {
                Container.SystemRoot => 0x4,      // FILE_ADD_SUBDIRECTORY
                Container.CommonData => 0x116,   // standard directory Write
                _ => 0,
            };
            if ((access & UnsafeAccess & ~permitted) != 0)
                throw new InvalidDataException($"Trusted Windows path '{Path}' grants untrusted write, rename or delete access.");
        }
    }

    internal static T Inspect<T>(string path, Reader reader, string systemRoot, string common,
        Action<Step> inspect, Func<T> consume)
    {
        var root = Path.GetPathRoot(path) ?? throw new InvalidDataException("Trusted Windows path has no volume root.");
        var parts = path[root.Length..].Split(Path.DirectorySeparatorChar);
        if (parts.Length < 2 || parts.Any(p => p is "" or "." or ".." || p.Contains(':')))
            throw new InvalidDataException("A dedicated protected parent and regular file are required.");
        var current = root;
        for (var index = 0; index <= parts.Length; index++)
        {
            var ancestor = index < parts.Length - 1;
            var kind = Container.Strict;
            if (ancestor && string.Equals(current, systemRoot, StringComparison.OrdinalIgnoreCase))
                kind = Container.SystemRoot;
            else if (ancestor && string.Equals(current, common, StringComparison.OrdinalIgnoreCase)
                && string.Equals(common, Path.Combine(systemRoot, "ProgramData"), StringComparison.OrdinalIgnoreCase))
                kind = Container.CommonData;
            inspect(new(current, index < parts.Length, kind, !ancestor && reader != Reader.Binary));
            if (index < parts.Length) current = Path.Combine(current, parts[index]);
        }
        return consume();
    }

    internal static WindowsFileLease OpenPath(string path, Reader reader)
    {
        path = RequireKnownPath(path);
        var root = Path.GetPathRoot(path);
        if (root is not { Length: 3 } || root[1] != ':' || new DriveInfo(root).DriveType != DriveType.Fixed)
            throw new InvalidDataException("Trusted Windows paths must be on a fixed local volume.");
        var handles = new List<SafeFileHandle>();
        try
        {
            return Inspect(path, reader, SystemRoot(), CommonData(), step =>
            {
                var handle = OpenHandle(step.Path, step.Directory);
                handles.Add(handle);
                ValidateHandle(handle, step);
            }, () =>
            {
                var target = handles[^1];
                var identity = Identity(target);
                var stream = new FileStream(target, FileAccess.Read, bufferSize: 64 * 1024, isAsync: false);
                handles.RemoveAt(handles.Count - 1);
                return new WindowsFileLease(path, stream, handles, identity);
            });
        }
        catch
        {
            foreach (var handle in handles) handle.Dispose();
            throw;
        }
    }

    private static SafeFileHandle OpenHandle(string path, bool directory)
    {
        var handle = CreateFileW(path,
            (directory ? FileReadAttributes : GenericRead) | ReadControl,
            FileShareRead,
            IntPtr.Zero,
            OpenExisting,
            FileFlagOpenReparsePoint | (directory ? FileFlagBackupSemantics : 0),
            IntPtr.Zero);
        if (!handle.IsInvalid) return handle;
        var error = Marshal.GetLastPInvokeError();
        handle.Dispose();
        if (error is 2 or 3) throw new FileNotFoundException("Trusted machine file is absent.", path);
        throw new InvalidDataException($"Trusted Windows path '{path}' could not be exclusively leased ({new Win32Exception(error).Message}).");
    }

    private static void ValidateHandle(SafeFileHandle handle, Step step)
    {
        var path = step.Path;
        var directory = step.Directory;
        if (!GetFileInformationByHandle(handle, out var information)) Throw(path, "inspect file identity");
        var isDirectory = (information.FileAttributes & FileAttributeDirectory) != 0;
        if ((information.FileAttributes & FileAttributeReparsePoint) != 0 || isDirectory != directory)
            throw new InvalidDataException($"Trusted Windows path '{path}' contains a reparse point or unexpected file type.");
        if (!directory && information.NumberOfLinks != 1)
            throw new InvalidDataException($"Trusted Windows file '{path}' must have one unambiguous directory entry.");
        var final = FinalPath(handle);
        if (!SameWindowsPath(path, final))
            throw new InvalidDataException($"Trusted Windows path '{path}' resolves to another object.");
        ValidateSecurity(handle, step);
    }

    private static void ValidateSecurity(SafeFileHandle handle, Step step)
    {
        var path = step.Path;
        var result = GetSecurityInfo(handle, 1, OwnerSecurityInformation | DaclSecurityInformation,
            out var owner, out _, out var dacl, out _, out var descriptor);
        if (result != 0) throw new InvalidDataException($"Security descriptor for '{path}' could not be read (error {result}).");
        try
        {
            if (!GetSecurityDescriptorControl(descriptor, out var control, out _))
                Throw(path, "read DACL protection");
            step.RequireOwner(SidString(owner), (control & 0x1000) != 0);
            if (dacl == IntPtr.Zero)
                throw new InvalidDataException($"Trusted Windows path '{path}' has an unrestricted DACL.");
            if (!GetAclInformation(dacl, out var information, (uint)Marshal.SizeOf<AclSizeInformation>(), AclSizeInformationClass))
                Throw(path, "inspect DACL");
            for (var index = 0; index < information.AceCount; index++)
            {
                if (!GetAce(dacl, (uint)index, out var ace)) Throw(path, "inspect DACL entry");
                var type = Marshal.ReadByte(ace);
                if (type is not (AccessAllowedAceType or AccessAllowedObjectAceType
                    or AccessAllowedCompoundAceType or AccessAllowedCallbackAceType
                    or AccessAllowedCallbackObjectAceType)) continue;
                var mask = unchecked((uint)Marshal.ReadInt32(ace, 4));
                if ((mask & UnsafeAccess) == 0) continue;
                if (type != AccessAllowedAceType && type != AccessAllowedObjectAceType)
                    throw new InvalidDataException($"Trusted Windows path '{path}' has an unsupported writable access rule.");
                var sidOffset = 8;
                if (type == AccessAllowedObjectAceType)
                {
                    var flags = unchecked((uint)Marshal.ReadInt32(ace, 8));
                    sidOffset = 12 + ((flags & AceObjectTypePresent) != 0 ? 16 : 0)
                                   + ((flags & AceInheritedObjectTypePresent) != 0 ? 16 : 0);
                }
                var sid = SidString(IntPtr.Add(ace, sidOffset));
                step.CheckGrant(sid, mask, Marshal.ReadByte(ace, 1));
            }
        }
        finally
        {
            if (descriptor != IntPtr.Zero) _ = LocalFree(descriptor);
        }
    }

    private static FileIdentity Identity(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var value))
            throw new InvalidDataException("Trusted Windows file identity could not be read.");
        return new(value.VolumeSerialNumber, value.FileIndexHigh, value.FileIndexLow, FinalPath(handle));
    }

    private static string FinalPath(SafeFileHandle handle)
    {
        var buffer = new char[32768];
        var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
        if (length == 0 || length >= buffer.Length)
            throw new InvalidDataException("Trusted Windows final path could not be resolved.");
        var path = new string(buffer, 0, (int)length);
        return path.StartsWith("\\\\?\\UNC\\", StringComparison.OrdinalIgnoreCase)
            ? "\\\\" + path[8..]
            : path.StartsWith("\\\\?\\", StringComparison.Ordinal) ? path[4..] : path;
    }

    private static string SidString(IntPtr sid)
    {
        if (sid == IntPtr.Zero || !ConvertSidToStringSidW(sid, out var text))
            throw new InvalidDataException("Windows security identifier could not be resolved.");
        try { return Marshal.PtrToStringUni(text) ?? string.Empty; }
        finally { _ = LocalFree(text); }
    }

    private static bool SameWindowsPath(string left, string right)
        => string.Equals(Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar),
            Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);

    private static void Throw(string path, string operation)
        => throw new InvalidDataException($"Could not {operation} for '{path}' ({new Win32Exception(Marshal.GetLastPInvokeError()).Message}).");

    internal sealed record FileIdentity(uint Volume, uint IndexHigh, uint IndexLow, string FinalPath);

    internal sealed class WindowsFileLease(
        string path,
        FileStream content,
        List<SafeFileHandle> ancestors,
        FileIdentity identity) : IDisposable
    {
        public string CanonicalPath { get; } = path;
        public Stream Content => content;
        internal void Revalidate()
        {
            var current = Identity(content.SafeFileHandle);
            if (current != identity || !SameWindowsPath(CanonicalPath, current.FinalPath))
                throw new InvalidDataException("Trusted Windows file identity changed while leased.");
        }
        public void Dispose()
        {
            content.Dispose();
            foreach (var ancestor in ancestors) ancestor.Dispose();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        internal uint FileAttributes;
        internal System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        internal System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        internal System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        internal uint VolumeSerialNumber;
        internal uint FileSizeHigh;
        internal uint FileSizeLow;
        internal uint NumberOfLinks;
        internal uint FileIndexHigh;
        internal uint FileIndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AclSizeInformation
    {
        internal uint AceCount;
        internal uint AclBytesInUse;
        internal uint AclBytesFree;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security,
        uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation information);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, [Out] char[] path, uint length, uint flags);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern uint GetSecurityInfo(SafeFileHandle handle, int objectType, uint securityInformation,
        out IntPtr owner, out IntPtr group, out IntPtr dacl, out IntPtr sacl, out IntPtr securityDescriptor);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSecurityDescriptorControl(IntPtr descriptor, out ushort control, out uint revision);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetAclInformation(IntPtr acl, out AclSizeInformation information, uint length, int informationClass);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetAce(IntPtr acl, uint index, out IntPtr ace);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertSidToStringSidW(IntPtr sid, out IntPtr text);
    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr value);
}
