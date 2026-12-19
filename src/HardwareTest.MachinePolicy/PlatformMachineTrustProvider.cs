using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace HardwareTest.MachinePolicy;

public sealed class PlatformMachineTrustProvider : IMachineTrustProvider
{
    public static PlatformMachineTrustProvider Instance { get; } = new();
    private PlatformMachineTrustProvider() { }

    public ITrustedFileLease OpenRead(string path)
    {
        if (OperatingSystem.IsLinux()) return LinuxTrust.OpenRead(path);
        if (OperatingSystem.IsWindows()) return WindowsTrust.OpenRead(path);
        if (OperatingSystem.IsMacOS()) return MacTrust.OpenRead(path);
        throw new PlatformNotSupportedException("Machine trust is available only on Windows, Linux, and macOS.");
    }

    public ITrustedNativeModuleLease OpenNativeModule(string root, string path, string expectedSha256)
    {
        if (OperatingSystem.IsLinux()) return LinuxTrust.OpenNativeModule(root, path, expectedSha256);
        if (OperatingSystem.IsWindows()) return WindowsTrust.OpenNativeModule(root, path, expectedSha256);
        if (OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException("PKCS#11 is disabled on macOS pending protected-chain and platform-signature validation.");
        throw new PlatformNotSupportedException("Native-module trust is available only on Windows and Linux.");
    }

    private static bool IsUnder(string root, string path)
    {
        var relative = Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(path));
        return relative != "." && !Path.IsPathRooted(relative)
               && relative != ".."
               && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
               && !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static byte[] ExpectedDigest(string value)
    {
        var digest = value.Trim();
        if (digest.Length != 64 || !digest.All(char.IsAsciiHexDigit))
            throw new MachinePolicyException("Approved native-module SHA-256 must contain exactly 64 hexadecimal characters.");
        return Convert.FromHexString(digest);
    }

    private static string Hash(Stream content)
    {
        content.Position = 0;
        var result = Convert.ToHexString(SHA256.HashData(content));
        content.Position = 0;
        return result;
    }

    internal static class LinuxTrust
    {
        private const int O_RDONLY = 0;
        private const int O_RDWR = 2;
        private const int O_DIRECTORY = 0x10000;
        private const int O_NOFOLLOW = 0x20000;
        private const int O_CLOEXEC = 0x80000;
        private const uint S_IFMT = 0xF000;
        private const uint S_IFDIR = 0x4000;
        private const uint S_IFREG = 0x8000;
        private const uint UnsafeWrite = 0x12;
        private const uint MFD_CLOEXEC = 0x0001;
        private const uint MFD_ALLOW_SEALING = 0x0002;
        private const int F_ADD_SEALS = 1033;
        private const int F_GET_SEALS = 1034;
        private const int RequiredSeals = 0x0001 | 0x0002 | 0x0004 | 0x0008;

        internal static ITrustedFileLease OpenRead(string path) => OpenPath(path);

        internal static ITrustedNativeModuleLease OpenNativeModule(string root, string path, string expectedSha256)
        {
            root = Path.GetFullPath(root);
            path = Path.GetFullPath(path);
            if (!IsUnder(root, path))
                throw new MachinePolicyException("Approved native module must remain below its protected root.");

            var source = OpenPath(path);
            try { RequireFixedBacking(source); }
            catch { source.Dispose(); throw; }
            return SealValidatedSource(source, expectedSha256);
        }

        // Takes ownership of the source, including when validation fails.
        internal static ITrustedNativeModuleLease SealValidatedSource(ITrustedFileLease source, string expectedSha256)
        {
            try
            {
                var memfd = memfd_create("hardwaretest-pkcs11", MFD_CLOEXEC | MFD_ALLOW_SEALING);
                if (memfd < 0) ThrowLastError("create a sealed native-module image");
                var handle = new SafeFileHandle((IntPtr)memfd, ownsHandle: true);
                try
                {
                    var image = new FileStream(handle, FileAccess.ReadWrite, bufferSize: 64 * 1024, isAsync: false);
                    try
                    {
                        source.Content.Position = 0;
                        source.Content.CopyTo(image);
                        image.Flush(flushToDisk: true);
                        var approved = ExpectedDigest(expectedSha256);
                        var sourceHash = Convert.FromHexString(Hash(source.Content));
                        if (!CryptographicOperations.FixedTimeEquals(sourceHash, approved))
                            throw new MachinePolicyException("Native-module bytes do not match machine policy.");
                        if (fcntl(memfd, F_ADD_SEALS, RequiredSeals) != 0
                            || (fcntl(memfd, F_GET_SEALS, 0) & RequiredSeals) != RequiredSeals)
                        {
                            throw new MachinePolicyException("Native-module snapshot could not be sealed against mutation.");
                        }
                        image.Position = 0;
                        var sealedHash = Convert.FromHexString(Hash(image));
                        if (!CryptographicOperations.FixedTimeEquals(sealedHash, approved))
                            throw new MachinePolicyException("Sealed native-module bytes differ from machine policy.");
                        return new LinuxNativeModuleLease(source, image, memfd, Convert.ToHexString(approved));
                    }
                    catch
                    {
                        image.Dispose();
                        throw;
                    }
                }
                catch
                {
                    handle.Dispose();
                    throw;
                }
            }
            catch
            {
                source.Dispose();
                throw;
            }
        }

        private static LinuxFileLease OpenPath(string path)
        {
            path = Path.GetFullPath(path);
            if (!Path.IsPathFullyQualified(path) || path.Contains('\0') || !path.StartsWith("/", StringComparison.Ordinal))
                throw new MachinePolicyException("Trusted Linux paths must be canonical absolute paths.");

            var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0) throw new MachinePolicyException("Trusted path must name a regular file.");
            var held = new List<SafeFileHandle>();
            SafeFileHandle? current = null;
            try
            {
                current = Open("/", O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC);
                Validate(current, expectDirectory: true, "/");
                held.Add(current);
                var canonical = string.Empty;
                for (var index = 0; index < segments.Length; index++)
                {
                    canonical += "/" + segments[index];
                    var last = index == segments.Length - 1;
                    var next = OpenAt(current, segments[index], O_RDONLY | O_NOFOLLOW | O_CLOEXEC | (last ? 0 : O_DIRECTORY));
                    current = next;
                    Validate(next, expectDirectory: !last, canonical);
                    if (!last)
                    {
                        held.Add(next);
                        continue;
                    }

                    var stream = new FileStream(next, FileAccess.Read, bufferSize: 64 * 1024, isAsync: false);
                    return new LinuxFileLease(path, stream, held);
                }

                throw new MachinePolicyException("Trusted path did not name a regular file.");
            }
            catch
            {
                if (current is not null && !held.Contains(current)) current.Dispose();
                foreach (var handle in held) handle.Dispose();
                throw;
            }
        }

        private static SafeFileHandle Open(string path, int flags)
        {
            var descriptor = open(path, flags);
            if (descriptor < 0)
            {
                var error = Marshal.GetLastPInvokeError();
                if (error == 2) throw new FileNotFoundException("Trusted machine file is absent.", path);
                throw new MachinePolicyException($"Trusted machine path '{path}' could not be opened without following links (errno {error}).");
            }
            return new SafeFileHandle((IntPtr)descriptor, ownsHandle: true);
        }

        private static SafeFileHandle OpenAt(SafeFileHandle directory, string name, int flags)
        {
            var descriptor = openat(directory.DangerousGetHandle().ToInt32(), name, flags);
            if (descriptor < 0)
            {
                var error = Marshal.GetLastPInvokeError();
                if (error == 2) throw new FileNotFoundException("Trusted machine file is absent.", name);
                throw new MachinePolicyException($"Trusted machine path component '{name}' could not be opened without following links (errno {error}).");
            }
            return new SafeFileHandle((IntPtr)descriptor, ownsHandle: true);
        }

        private static void Validate(SafeFileHandle handle, bool expectDirectory, string path)
        {
            if (fstat(handle.DangerousGetHandle().ToInt32(), out var status) != 0)
                ThrowLastError($"inspect trusted path '{path}'");
            var type = status.Mode & S_IFMT;
            if ((expectDirectory && type != S_IFDIR) || (!expectDirectory && type != S_IFREG))
                throw new MachinePolicyException($"Trusted path '{path}' has an unexpected file type.");
            if (status.UserId != 0 || (status.Mode & UnsafeWrite) != 0)
                throw new MachinePolicyException($"Trusted path '{path}' must be root-owned and not group/other writable.");
            if (!expectDirectory && status.LinkCount != 1)
                throw new MachinePolicyException($"Trusted file '{path}' must have one unambiguous directory entry.");
            if (fstatfs(handle.DangerousGetHandle().ToInt32(), out var fileSystem) != 0)
                ThrowLastError($"identify the filesystem for '{path}'");
            if (!IsLocalFileSystem(fileSystem.Type))
                throw new MachinePolicyException($"Trusted path '{path}' is not on an approved local filesystem.");
        }

        private static bool IsLocalFileSystem(long magic)
            => magic is 0xEF53 // ext2/3/4
                or 0x58465342 // XFS
                or 0x9123683E // Btrfs
                or 0x01021994 // tmpfs
                or 0x794C7630; // overlayfs (local container/image installations)

        private static void ThrowLastError(string operation)
            => throw new MachinePolicyException($"Could not {operation} (errno {Marshal.GetLastPInvokeError()}).");

        internal static void RequireFixedBacking(params ITrustedFileLease[] leases)
        {
            var checkedDevices = new HashSet<ulong>();
            foreach (var lease in leases)
            {
                if (lease is not LinuxFileLease local)
                    throw new MachinePolicyException("PKCS#11 requires a retained Linux file descriptor.");
                foreach (var handle in local.Handles)
                {
                    var device = DeviceNumber(handle);
                    if (!checkedDevices.Add(device)) continue;
                    if (fstatfs(handle.DangerousGetHandle().ToInt32(), out var fs) != 0)
                        ThrowLastError("identify the PKCS#11 backing filesystem");
                    LinuxBlockMedia.RequireFixed(device, fs.Type, "/sys");
                }
            }
        }

        internal static ulong DeviceNumber(SafeFileHandle handle)
        {
            if (fstat(handle.DangerousGetHandle().ToInt32(), out var status) != 0)
                ThrowLastError("identify the PKCS#11 backing device");
            return status.Device;
        }

        private sealed class LinuxFileLease(string path, FileStream content, List<SafeFileHandle> ancestors) : ITrustedFileLease
        {
            internal IEnumerable<SafeFileHandle> Handles => ancestors.Append(content.SafeFileHandle);
            public string CanonicalPath { get; } = path;
            public Stream Content => content;
            public void Dispose()
            {
                content.Dispose();
                foreach (var ancestor in ancestors) ancestor.Dispose();
            }
        }

        private sealed class LinuxNativeModuleLease(
            ITrustedFileLease source,
            FileStream image,
            int descriptor,
            string sha256) : ITrustedNativeModuleLease
        {
            public string CanonicalPath => source.CanonicalPath;
            public string LoadPath { get; } = $"/proc/self/fd/{descriptor}";
            public string Sha256 { get; } = sha256;
            public Stream Content => image;
            public void Revalidate()
            {
                if ((fcntl(descriptor, F_GET_SEALS, 0) & RequiredSeals) != RequiredSeals)
                    throw new MachinePolicyException("Native-module snapshot seals changed before loading.");
                var actual = Convert.FromHexString(Hash(image));
                var expected = Convert.FromHexString(Sha256);
                if (!CryptographicOperations.FixedTimeEquals(actual, expected))
                    throw new MachinePolicyException("Native-module snapshot changed before loading.");
            }
            public void Dispose()
            {
                image.Dispose();
                source.Dispose();
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct LinuxStat
        {
            internal ulong Device;
            internal ulong Inode;
            internal ulong LinkCount;
            internal uint Mode;
            internal uint UserId;
            internal uint GroupId;
            internal int Padding;
            internal ulong DeviceType;
            internal long Size;
            internal long BlockSize;
            internal long Blocks;
            internal long AccessSeconds;
            internal long AccessNanoseconds;
            internal long ModifySeconds;
            internal long ModifyNanoseconds;
            internal long ChangeSeconds;
            internal long ChangeNanoseconds;
            internal long Reserved0;
            internal long Reserved1;
            internal long Reserved2;
        }

        [StructLayout(LayoutKind.Sequential, Size = 256)]
        private struct LinuxStatFs
        {
            internal long Type;
            internal long BlockSize;
        }

        [DllImport("libc", SetLastError = true)]
        private static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
        [DllImport("libc", SetLastError = true)]
        private static extern int openat(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
        [DllImport("libc", SetLastError = true)]
        private static extern int fstat(int descriptor, out LinuxStat status);
        [DllImport("libc", SetLastError = true)]
        private static extern int fstatfs(int descriptor, out LinuxStatFs status);
        [DllImport("libc", SetLastError = true)]
        private static extern int memfd_create([MarshalAs(UnmanagedType.LPUTF8Str)] string name, uint flags);
        [DllImport("libc", SetLastError = true)]
        private static extern int fcntl(int descriptor, int operation, int argument);
    }

    private static class MacTrust
    {
        private const int O_RDONLY = 0;
        private const int O_DIRECTORY = 0x00100000;
        private const int O_NOFOLLOW = 0x00000100;
        private const int O_CLOEXEC = 0x01000000;
        private const ushort S_IFMT = 0xF000;
        private const ushort S_IFDIR = 0x4000;
        private const ushort S_IFREG = 0x8000;
        private const ushort UnsafeWrite = 0x12;
        private const uint MNT_LOCAL = 0x00001000;
        private const int ACL_TYPE_EXTENDED = 0x00000100;
        private const int ACL_FIRST_ENTRY = 0;

        internal static ITrustedFileLease OpenRead(string path)
        {
            path = Path.GetFullPath(path);
            if (!Path.IsPathFullyQualified(path) || path.Contains('\0') || !path.StartsWith("/", StringComparison.Ordinal))
                throw new MachinePolicyException("Trusted macOS paths must be canonical absolute paths.");

            var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0) throw new MachinePolicyException("Trusted path must name a regular file.");
            var held = new List<SafeFileHandle>();
            SafeFileHandle? current = null;
            try
            {
                current = Open("/", O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC);
                Validate(current, expectDirectory: true, "/");
                held.Add(current);
                var canonical = string.Empty;
                for (var index = 0; index < segments.Length; index++)
                {
                    canonical += "/" + segments[index];
                    var last = index == segments.Length - 1;
                    var next = OpenAt(current, segments[index], O_RDONLY | O_NOFOLLOW | O_CLOEXEC | (last ? 0 : O_DIRECTORY));
                    current = next;
                    Validate(next, expectDirectory: !last, canonical);
                    if (!last)
                    {
                        held.Add(next);
                        continue;
                    }

                    var stream = new FileStream(next, FileAccess.Read, bufferSize: 64 * 1024, isAsync: false);
                    return new MacFileLease(path, stream, held);
                }

                throw new MachinePolicyException("Trusted path did not name a regular file.");
            }
            catch
            {
                if (current is not null && !held.Contains(current)) current.Dispose();
                foreach (var handle in held) handle.Dispose();
                throw;
            }
        }

        private static SafeFileHandle Open(string path, int flags)
        {
            var descriptor = open(path, flags);
            if (descriptor < 0) return ThrowOpen(path);
            return new SafeFileHandle((IntPtr)descriptor, ownsHandle: true);
        }

        private static SafeFileHandle OpenAt(SafeFileHandle directory, string name, int flags)
        {
            var descriptor = openat(directory.DangerousGetHandle().ToInt32(), name, flags);
            if (descriptor < 0) return ThrowOpen(name);
            return new SafeFileHandle((IntPtr)descriptor, ownsHandle: true);
        }

        private static SafeFileHandle ThrowOpen(string path)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == 2) throw new FileNotFoundException("Trusted machine file is absent.", path);
            throw new MachinePolicyException($"Trusted macOS path '{path}' could not be opened without following links (errno {error}).");
        }

        private static void Validate(SafeFileHandle handle, bool expectDirectory, string path)
        {
            if (fstat(handle.DangerousGetHandle().ToInt32(), out var status) != 0)
                ThrowLastError($"inspect trusted path '{path}'");
            var type = status.Mode & S_IFMT;
            if ((expectDirectory && type != S_IFDIR) || (!expectDirectory && type != S_IFREG))
                throw new MachinePolicyException($"Trusted path '{path}' has an unexpected file type.");
            if (status.UserId != 0 || (status.Mode & UnsafeWrite) != 0)
                throw new MachinePolicyException($"Trusted path '{path}' must be root-owned and not group/other writable.");
            ValidateNoExtendedAcl(handle, path);
            if (!expectDirectory && status.LinkCount != 1)
                throw new MachinePolicyException($"Trusted file '{path}' must have one unambiguous directory entry.");
            if (fstatfs(handle.DangerousGetHandle().ToInt32(), out var fileSystem) != 0)
                ThrowLastError($"identify the filesystem for '{path}'");
            if ((fileSystem.Flags & MNT_LOCAL) == 0)
                throw new MachinePolicyException($"Trusted path '{path}' is not on a local macOS filesystem.");
        }

        private static void ValidateNoExtendedAcl(SafeFileHandle handle, string path)
        {
            var acl = acl_get_fd_np(handle.DangerousGetHandle().ToInt32(), ACL_TYPE_EXTENDED);
            if (acl == IntPtr.Zero)
                ThrowLastError($"inspect the extended ACL for '{path}'");
            try
            {
                var result = acl_get_entry(acl, ACL_FIRST_ENTRY, out _);
                if (result < 0) ThrowLastError($"inspect the extended ACL entries for '{path}'");
                if (result > 0)
                    throw new MachinePolicyException($"Trusted macOS path '{path}' must not carry an extended ACL.");
            }
            finally { _ = acl_free(acl); }
        }

        private static void ThrowLastError(string operation)
            => throw new MachinePolicyException($"Could not {operation} (errno {Marshal.GetLastPInvokeError()}).");

        private sealed class MacFileLease(string path, FileStream content, List<SafeFileHandle> ancestors) : ITrustedFileLease
        {
            public string CanonicalPath { get; } = path;
            public Stream Content => content;
            public void Dispose()
            {
                content.Dispose();
                foreach (var ancestor in ancestors) ancestor.Dispose();
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MacStat
        {
            internal int Device;
            internal ushort Mode;
            internal ushort LinkCount;
            internal ulong Inode;
            internal uint UserId;
            internal uint GroupId;
            internal int DeviceType;
            internal long AccessSeconds;
            internal long AccessNanoseconds;
            internal long ModifySeconds;
            internal long ModifyNanoseconds;
            internal long ChangeSeconds;
            internal long ChangeNanoseconds;
            internal long BirthSeconds;
            internal long BirthNanoseconds;
            internal long Size;
            internal long Blocks;
            internal int BlockSize;
            internal uint Flags;
            internal uint Generation;
            internal int Spare;
            internal long Reserved0;
            internal long Reserved1;
        }

        [StructLayout(LayoutKind.Sequential, Size = 2168)]
        private struct MacStatFs
        {
            internal uint BlockSize;
            internal int IoSize;
            internal ulong Blocks;
            internal ulong BlocksFree;
            internal ulong BlocksAvailable;
            internal ulong Files;
            internal ulong FilesFree;
            internal int FileSystemId0;
            internal int FileSystemId1;
            internal uint Owner;
            internal uint Type;
            internal uint Flags;
        }

        [DllImport("libc", SetLastError = true)]
        private static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
        [DllImport("libc", SetLastError = true)]
        private static extern int openat(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
        [DllImport("libc", SetLastError = true)]
        private static extern int fstat(int descriptor, out MacStat status);
        [DllImport("libc", SetLastError = true)]
        private static extern int fstatfs(int descriptor, out MacStatFs status);
        [DllImport("libc", SetLastError = true)]
        private static extern IntPtr acl_get_fd_np(int descriptor, int type);
        [DllImport("libc", SetLastError = true)]
        private static extern int acl_get_entry(IntPtr acl, int entryId, out IntPtr entry);
        [DllImport("libc")]
        private static extern int acl_free(IntPtr acl);
    }

    private static class WindowsTrust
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

        internal static ITrustedFileLease OpenRead(string path) => OpenPath(path);

        internal static ITrustedNativeModuleLease OpenNativeModule(string root, string path, string expectedSha256)
        {
            root = Path.GetFullPath(root);
            path = Path.GetFullPath(path);
            if (!IsUnder(root, path))
                throw new MachinePolicyException("Approved native module must remain below its protected root.");
            var drive = Path.GetPathRoot(path);
            if (string.IsNullOrWhiteSpace(drive) || new DriveInfo(drive).DriveType != DriveType.Fixed)
                throw new MachinePolicyException("Approved native module must be on a fixed local Windows volume.");

            var lease = OpenPath(path);
            try
            {
                var expected = ExpectedDigest(expectedSha256);
                var actual = Convert.FromHexString(Hash(lease.Content));
                if (!CryptographicOperations.FixedTimeEquals(actual, expected))
                    throw new MachinePolicyException("Native-module bytes do not match machine policy.");
                return new WindowsNativeModuleLease(lease, Convert.ToHexString(expected));
            }
            catch
            {
                lease.Dispose();
                throw;
            }
        }

        private static WindowsFileLease OpenPath(string path)
        {
            path = Path.GetFullPath(path);
            if (!Path.IsPathFullyQualified(path) || path.Contains('\0'))
                throw new MachinePolicyException("Trusted Windows paths must be canonical absolute paths.");
            var root = Path.GetPathRoot(path) ?? throw new MachinePolicyException("Trusted Windows path has no volume root.");
            if (new DriveInfo(root).DriveType != DriveType.Fixed)
                throw new MachinePolicyException("Trusted Windows paths must be on a fixed local volume.");

            var handles = new List<SafeFileHandle>();
            try
            {
                var relative = Path.GetRelativePath(root, path);
                var components = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
                var current = root;
                var rootHandle = OpenHandle(current, directory: true);
                handles.Add(rootHandle);
                ValidateHandle(rootHandle, current, directory: true);
                for (var index = 0; index < components.Length; index++)
                {
                    current = Path.Combine(current, components[index]);
                    var directory = index != components.Length - 1;
                    var handle = OpenHandle(current, directory);
                    handles.Add(handle);
                    ValidateHandle(handle, current, directory);
                }
                if (components.Length == 0) throw new MachinePolicyException("Trusted path must name a regular file.");

                var target = handles[^1];
                handles.RemoveAt(handles.Count - 1);
                var identity = Identity(target);
                var stream = new FileStream(target, FileAccess.Read, bufferSize: 64 * 1024, isAsync: false);
                return new WindowsFileLease(path, stream, handles, identity);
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
            throw new MachinePolicyException($"Trusted Windows path '{path}' could not be exclusively leased ({new Win32Exception(error).Message}).");
        }

        private static void ValidateHandle(SafeFileHandle handle, string path, bool directory)
        {
            if (!GetFileInformationByHandle(handle, out var information)) Throw(path, "inspect file identity");
            var isDirectory = (information.FileAttributes & FileAttributeDirectory) != 0;
            if ((information.FileAttributes & FileAttributeReparsePoint) != 0 || isDirectory != directory)
                throw new MachinePolicyException($"Trusted Windows path '{path}' contains a reparse point or unexpected file type.");
            if (!directory && information.NumberOfLinks != 1)
                throw new MachinePolicyException($"Trusted Windows file '{path}' must have one unambiguous directory entry.");
            var final = FinalPath(handle);
            if (!SameWindowsPath(path, final))
                throw new MachinePolicyException($"Trusted Windows path '{path}' resolves to another object.");
            ValidateSecurity(handle, path);
        }

        private static void ValidateSecurity(SafeFileHandle handle, string path)
        {
            var result = GetSecurityInfo(handle, 1, OwnerSecurityInformation | DaclSecurityInformation,
                out var owner, out _, out var dacl, out _, out var descriptor);
            if (result != 0) throw new MachinePolicyException($"Security descriptor for '{path}' could not be read (error {result}).");
            try
            {
                if (!TrustedOwners.Contains(SidString(owner), StringComparer.Ordinal))
                    throw new MachinePolicyException($"Trusted Windows path '{path}' is not owned by SYSTEM or Administrators.");
                if (dacl == IntPtr.Zero)
                    throw new MachinePolicyException($"Trusted Windows path '{path}' has an unrestricted DACL.");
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
                        throw new MachinePolicyException($"Trusted Windows path '{path}' has an unsupported writable access rule.");
                    var sidOffset = 8;
                    if (type == AccessAllowedObjectAceType)
                    {
                        var flags = unchecked((uint)Marshal.ReadInt32(ace, 8));
                        sidOffset = 12 + ((flags & AceObjectTypePresent) != 0 ? 16 : 0)
                                       + ((flags & AceInheritedObjectTypePresent) != 0 ? 16 : 0);
                    }
                    var sid = SidString(IntPtr.Add(ace, sidOffset));
                    if (!TrustedOwners.Contains(sid, StringComparer.Ordinal))
                        throw new MachinePolicyException($"Trusted Windows path '{path}' grants write, rename, or delete authority to '{sid}'.");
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
                throw new MachinePolicyException("Trusted Windows file identity could not be read.");
            return new(value.VolumeSerialNumber, value.FileIndexHigh, value.FileIndexLow, FinalPath(handle));
        }

        private static string FinalPath(SafeFileHandle handle)
        {
            var buffer = new char[32768];
            var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
            if (length == 0 || length >= buffer.Length)
                throw new MachinePolicyException("Trusted Windows final path could not be resolved.");
            var path = new string(buffer, 0, (int)length);
            return path.StartsWith("\\\\?\\UNC\\", StringComparison.OrdinalIgnoreCase)
                ? "\\\\" + path[8..]
                : path.StartsWith("\\\\?\\", StringComparison.Ordinal) ? path[4..] : path;
        }

        private static string SidString(IntPtr sid)
        {
            if (sid == IntPtr.Zero || !ConvertSidToStringSidW(sid, out var text))
                throw new MachinePolicyException("Windows security identifier could not be resolved.");
            try { return Marshal.PtrToStringUni(text) ?? string.Empty; }
            finally { _ = LocalFree(text); }
        }

        private static bool SameWindowsPath(string left, string right)
            => string.Equals(Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar),
                Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);

        private static void Throw(string path, string operation)
            => throw new MachinePolicyException($"Could not {operation} for '{path}' ({new Win32Exception(Marshal.GetLastPInvokeError()).Message}).");

        private sealed record FileIdentity(uint Volume, uint IndexHigh, uint IndexLow, string FinalPath);

        private sealed class WindowsFileLease(
            string path,
            FileStream content,
            List<SafeFileHandle> ancestors,
            FileIdentity identity) : ITrustedFileLease
        {
            public string CanonicalPath { get; } = path;
            public Stream Content => content;
            internal void Revalidate()
            {
                var current = Identity(content.SafeFileHandle);
                if (current != identity || !SameWindowsPath(CanonicalPath, current.FinalPath))
                    throw new MachinePolicyException("Trusted Windows file identity changed while leased.");
            }
            public void Dispose()
            {
                content.Dispose();
                foreach (var ancestor in ancestors) ancestor.Dispose();
            }
        }

        private sealed class WindowsNativeModuleLease(WindowsFileLease file, string sha256) : ITrustedNativeModuleLease
        {
            public string CanonicalPath => file.CanonicalPath;
            public string LoadPath => file.CanonicalPath;
            public string Sha256 { get; } = sha256;
            public Stream Content => file.Content;
            public void Revalidate()
            {
                file.Revalidate();
                var actual = Convert.FromHexString(Hash(file.Content));
                var expected = Convert.FromHexString(Sha256);
                if (!CryptographicOperations.FixedTimeEquals(actual, expected))
                    throw new MachinePolicyException("Native-module bytes changed before loading.");
            }
            public void Dispose() => file.Dispose();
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
}
