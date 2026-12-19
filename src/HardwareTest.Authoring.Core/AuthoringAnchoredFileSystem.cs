using System.Buffers;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace HardwareTest.Authoring;

/// Opens workspace inputs relative to a pinned directory handle. Pathnames are used only
/// to enumerate candidate names; validation, metadata, hashing and materialization all use
/// the opened handle, so replacing a name cannot redirect a read after it was approved.
internal sealed class AuthoringAnchoredDirectory : IDisposable
{
    private readonly SafeFileHandle _handle;
    private readonly string _authorizedRoot;

    private AuthoringAnchoredDirectory(SafeFileHandle handle, string displayPath, string authorizedRoot)
    {
        _handle = handle;
        DisplayPath = Path.GetFullPath(displayPath);
        CanonicalPath = AuthoringAnchoredNative.FinalPath(handle);
        Identity = AuthoringAnchoredNative.Metadata(handle).Identity;
        _authorizedRoot = authorizedRoot;
    }

    internal string DisplayPath { get; }
    internal string CanonicalPath { get; }
    internal string Identity { get; }

    internal static AuthoringAnchoredDirectory Open(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var handle = AuthoringAnchoredNative.OpenRoot(fullPath);
        try
        {
            var canonical = AuthoringAnchoredNative.FinalPath(handle);
            return new AuthoringAnchoredDirectory(handle, fullPath, canonical);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    internal AuthoringAnchoredDirectory OpenDirectory(string relativePath, bool followFinalLink)
    {
        ValidateRelative(relativePath, allowCurrentDirectory: true);
        var handle = relativePath.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries).All(component => component == ".")
            ? AuthoringAnchoredNative.Duplicate(_handle)
            : AuthoringAnchoredNative.OpenRelative(_handle, relativePath, directory: true, followFinalLink);
        try
        {
            var metadata = AuthoringAnchoredNative.Metadata(handle);
            if (!metadata.IsDirectory || (!followFinalLink && metadata.IsLink))
                throw new AuthoringWorkspaceException($"BUILD_LINK: Directory links are unsupported in captured trees: '{Path.Combine(DisplayPath, relativePath)}'.");
            var child = new AuthoringAnchoredDirectory(handle, Path.Combine(DisplayPath, relativePath), _authorizedRoot);
            EnsureAuthorized(child.CanonicalPath);
            return child;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    internal AnchoredFileCapture CaptureFile(string relativePath, bool materialize, Action? opened = null)
    {
        ValidateRelative(relativePath, allowCurrentDirectory: false);
        SafeFileHandle handle;
        try
        {
            handle = AuthoringAnchoredNative.OpenRelative(_handle, relativePath, directory: false, followFinalLink: true);
        }
        catch (IOException error)
        {
            throw Changed(relativePath, error);
        }
        using (handle)
        {
            var before = Metadata(handle, relativePath);
            if (!before.IsRegularFile)
                throw new AuthoringWorkspaceException($"BUILD_INPUT_TYPE: '{Path.Combine(DisplayPath, relativePath)}' is not a regular file.");
            string target;
            try
            {
                AuthoringAnchoredNative.RequireSharedRead(handle);
                target = AuthoringAnchoredNative.FinalPath(handle);
            }
            catch (IOException error)
            {
                throw Changed(relativePath, error);
            }
            EnsureAuthorized(target);
            opened?.Invoke();

            byte[] bytes;
            string hash;
            if (materialize)
            {
                if (before.Length > int.MaxValue)
                    throw new AuthoringWorkspaceException($"BUILD_INPUT_SIZE: '{Path.Combine(DisplayPath, relativePath)}' is too large to capture.");
                bytes = new byte[(int)before.Length];
                try
                {
                    ReadExactly(handle, bytes);
                }
                catch (IOException error)
                {
                    throw Changed(relativePath, error);
                }
                hash = AuthoringBuildService.Hash(bytes);
            }
            else
            {
                bytes = [];
                using var incremental = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
                try
                {
                    long offset = 0;
                    while (offset < before.Length)
                    {
                        var requested = (int)Math.Min(buffer.Length, before.Length - offset);
                        var count = RandomAccess.Read(handle, buffer.AsSpan(0, requested), offset);
                        if (count == 0) throw Changed(relativePath);
                        incremental.AppendData(buffer, 0, count);
                        offset += count;
                    }
                    if (RandomAccess.Read(handle, buffer.AsSpan(0, 1), before.Length) != 0) throw Changed(relativePath);
                    hash = Convert.ToHexString(incremental.GetHashAndReset());
                }
                catch (IOException error)
                {
                    throw Changed(relativePath, error);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }

            var after = Metadata(handle, relativePath);
            if (before.SnapshotToken != after.SnapshotToken) throw Changed(relativePath);
            return new(target, before.Identity, hash, bytes, before.UnixMode);
        }
    }

    internal void ValidateFile(string relativePath)
        => _ = CaptureFile(relativePath, materialize: false);

    internal void RevalidatePath()
    {
        try
        {
            using var current = AuthoringAnchoredNative.OpenRoot(DisplayPath);
            var currentIdentity = AuthoringAnchoredNative.Metadata(current).Identity;
            if (string.Equals(Identity, currentIdentity, StringComparison.Ordinal)) return;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new AuthoringWorkspaceException(
                $"BUILD_INPUT_CHANGED: Authorized directory identity changed: '{DisplayPath}'. Capture a new build.", error);
        }
        throw new AuthoringWorkspaceException(
            $"BUILD_INPUT_CHANGED: Authorized directory identity changed: '{DisplayPath}'. Capture a new build.");
    }

    public void Dispose() => _handle.Dispose();

    private void EnsureAuthorized(string path)
    {
        var relative = Path.GetRelativePath(_authorizedRoot, path);
        if (Path.IsPathRooted(relative) || relative == ".."
            || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new AuthoringWorkspaceException($"BUILD_CONTAINMENT: '{path}' escapes '{_authorizedRoot}'.");
        }
    }

    private static void ValidateRelative(string path, bool allowCurrentDirectory)
    {
        if (string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path))
            throw new AuthoringWorkspaceException($"BUILD_CONTAINMENT: '{path}' is not a relative input path.");
        var components = path.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        if (components.Any(component => component == "..")
            || (!allowCurrentDirectory && components.Length == 0))
        {
            throw new AuthoringWorkspaceException($"BUILD_CONTAINMENT: '{path}' contains parent traversal.");
        }
    }

    private static void ReadExactly(SafeFileHandle handle, byte[] bytes)
    {
        var offset = 0;
        while (offset < bytes.Length)
        {
            var count = RandomAccess.Read(handle, bytes.AsSpan(offset), offset);
            if (count == 0) throw new EndOfStreamException("Captured file changed while it was read.");
            offset += count;
        }
        Span<byte> extra = stackalloc byte[1];
        if (RandomAccess.Read(handle, extra, bytes.Length) != 0)
            throw new EndOfStreamException("Captured file changed while it was read.");
    }

    private AuthoringWorkspaceException Changed(string relativePath)
        => new($"BUILD_INPUT_CHANGED: Saved input changed while it was captured: '{Path.Combine(DisplayPath, relativePath)}'. Capture a new build.");

    private AuthoringWorkspaceException Changed(string relativePath, Exception inner)
        => new($"BUILD_INPUT_CHANGED: Saved input changed while it was captured: '{Path.Combine(DisplayPath, relativePath)}'. Capture a new build.", inner);

    private AuthoringAnchoredMetadata Metadata(SafeFileHandle handle, string relativePath)
    {
        try
        {
            return AuthoringAnchoredNative.Metadata(handle);
        }
        catch (IOException error)
        {
            throw Changed(relativePath, error);
        }
    }
}

/// Keeps the exact workspace and plans directory handles that authenticated an operation.
/// Retained views share those handles; no pathname reopen can silently replace the authority.
internal sealed class AuthoringWorkspaceLease : IDisposable
{
    private sealed class LeaseState(AuthoringAnchoredDirectory root)
    {
        internal readonly object Gate = new();
        internal readonly AuthoringAnchoredDirectory Root = root;
        internal AuthoringAnchoredDirectory? Plans;
        internal int References = 1;
        internal bool Disposed;
    }

    private LeaseState? _state;

    private AuthoringWorkspaceLease(LeaseState state) => _state = state;

    internal string RootPath => State.Root.DisplayPath;
    internal string RootIdentity => State.Root.Identity;
    internal AuthoringAnchoredDirectory Root => State.Root;
    internal AuthoringAnchoredDirectory Plans => State.Plans
        ?? throw new InvalidOperationException("The plans directory has not been authenticated.");

    internal static AuthoringWorkspaceLease Open(string root, string expectedIdentity = "")
    {
        var anchored = AuthoringAnchoredDirectory.Open(root);
        try
        {
            if (expectedIdentity.Length != 0
                && !string.Equals(expectedIdentity, anchored.Identity, StringComparison.Ordinal))
            {
                throw new AuthoringWorkspaceException(
                    $"BUILD_INPUT_CHANGED: Workspace root identity changed: '{anchored.DisplayPath}'. Capture a new build.");
            }
            return new(new LeaseState(anchored));
        }
        catch
        {
            anchored.Dispose();
            throw;
        }
    }

    internal AuthoringWorkspaceLease Retain()
    {
        var state = State;
        lock (state.Gate)
        {
            ObjectDisposedException.ThrowIf(state.Disposed, this);
            state.References++;
        }
        return new(state);
    }

    internal AuthoringAnchoredDirectory BindPlans(string relativePath)
    {
        var state = State;
        lock (state.Gate)
        {
            ObjectDisposedException.ThrowIf(state.Disposed, this);
            var expectedPath = Path.GetFullPath(Path.Combine(state.Root.DisplayPath, relativePath));
            if (state.Plans is { } retained)
            {
                if (!SamePath(expectedPath, retained.DisplayPath))
                {
                    throw new AuthoringWorkspaceException(
                        "BUILD_INPUT_CHANGED: plansDirectory changed after workspace validation. Reload the workspace before packing.");
                }
                retained.RevalidatePath();
                return retained;
            }

            state.Plans = state.Root.OpenDirectory(relativePath, followFinalLink: true);
            return state.Plans;
        }
    }

    internal void Authenticate(string root, string expectedIdentity)
    {
        var state = State;
        if (!SamePath(root, state.Root.DisplayPath)
            || expectedIdentity.Length == 0
            || !string.Equals(expectedIdentity, state.Root.Identity, StringComparison.Ordinal))
        {
            throw new AuthoringWorkspaceException(
                $"BUILD_INPUT_CHANGED: Workspace root identity changed: '{Path.GetFullPath(root)}'. Capture a new build.");
        }
    }

    internal void Revalidate()
    {
        var state = State;
        state.Root.RevalidatePath();
        state.Plans?.RevalidatePath();
    }

    public void Dispose()
    {
        Release();
        GC.SuppressFinalize(this);
    }

    ~AuthoringWorkspaceLease() => Release();

    private LeaseState State => _state ?? throw new ObjectDisposedException(nameof(AuthoringWorkspaceLease));

    private void Release()
    {
        var state = Interlocked.Exchange(ref _state, null);
        if (state is null) return;
        AuthoringAnchoredDirectory? plans = null;
        AuthoringAnchoredDirectory? root = null;
        lock (state.Gate)
        {
            if (--state.References != 0) return;
            state.Disposed = true;
            plans = state.Plans;
            root = state.Root;
        }
        plans?.Dispose();
        root!.Dispose();
    }

    private static bool SamePath(string first, string second)
        => string.Equals(Path.GetFullPath(first), Path.GetFullPath(second),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}

internal sealed record AnchoredFileCapture(string Target, string Identity, string Hash, byte[] Bytes, int? UnixMode);

internal readonly record struct AuthoringAnchoredMetadata(
    string Identity,
    bool IsDirectory,
    bool IsRegularFile,
    bool IsLink,
    long Length,
    long LastWrite,
    long ChangeTime,
    int? UnixMode)
{
    internal string SnapshotToken => $"{Identity}:{Length}:{LastWrite}:{ChangeTime}:{UnixMode}";
}

internal static class AuthoringAnchoredNative
{
    private const uint GenericRead = 0x80000000;
    private const uint FileListDirectory = 0x00000001;
    private const uint FileReadAttributes = 0x00000080;
    private const uint Synchronize = 0x00100000;
    private const uint ShareRead = 0x00000001;
    private const uint ShareWrite = 0x00000002;
    private const uint ShareDelete = 0x00000004;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileAttributeDirectory = 0x00000010;
    private const uint FileAttributeReparsePoint = 0x00000400;
    private const uint FileOpen = 1;
    private const uint FileDirectoryFile = 0x00000001;
    private const uint FileSynchronousIoNonAlert = 0x00000020;
    private const uint FileNonDirectoryFile = 0x00000040;
    private const uint FileOpenReparsePoint = 0x00200000;
    private const uint ObjectCaseInsensitive = 0x00000040;
    private const uint DuplicateSameAccess = 0x00000002;

    internal static SafeFileHandle OpenRoot(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var handle = CreateFile(path, FileListDirectory | FileReadAttributes | Synchronize,
                ShareRead | ShareWrite | ShareDelete, IntPtr.Zero, OpenExisting, FileFlagBackupSemantics, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                var error = new Win32Exception(Marshal.GetLastWin32Error());
                handle.Dispose();
                throw new IOException($"Unable to open authorized directory '{path}'.", error);
            }
            return handle;
        }

        var descriptor = Open(path, DirectoryFlags(followLink: true));
        if (descriptor < 0) throw UnixError($"Unable to open authorized directory '{path}'.");
        return new SafeFileHandle((IntPtr)descriptor, ownsHandle: true);
    }

    internal static SafeFileHandle OpenRelative(SafeFileHandle root, string relativePath, bool directory, bool followFinalLink)
    {
        if (OperatingSystem.IsWindows()) return NtOpenRelative(root, relativePath, directory, followFinalLink);
        var flags = directory ? DirectoryFlags(followFinalLink) : FileFlags();
        var descriptor = OpenAt(root.DangerousGetHandle().ToInt32(), relativePath, flags);
        if (descriptor < 0) throw UnixError($"Unable to open captured input '{relativePath}'.");
        return new SafeFileHandle((IntPtr)descriptor, ownsHandle: true);
    }

    // Native openat bypasses the advisory lock used by FileStream on Unix.
    // Take a nonblocking shared lock on the exact descriptor until it closes.
    internal static void RequireSharedRead(SafeFileHandle handle)
    {
        const int shared = 1;
        const int nonBlocking = 4;
        if (!OperatingSystem.IsWindows() && Flock(handle, shared | nonBlocking) != 0)
            throw UnixError("The captured input is locked or cannot be shared for reading.");
    }

    internal static SafeFileHandle Duplicate(SafeFileHandle handle)
    {
        if (OperatingSystem.IsWindows())
        {
            var process = GetCurrentProcess();
            if (!DuplicateHandle(process, handle, process, out var duplicate, 0, false, DuplicateSameAccess))
                throw new IOException("Unable to duplicate an authorized directory handle.",
                    new Win32Exception(Marshal.GetLastWin32Error()));
            return duplicate;
        }

        var descriptor = Dup(handle.DangerousGetHandle().ToInt32());
        if (descriptor < 0) throw UnixError("Unable to duplicate an authorized directory handle.");
        return new SafeFileHandle((IntPtr)descriptor, ownsHandle: true);
    }

    internal static AuthoringAnchoredMetadata Metadata(SafeFileHandle handle)
    {
        if (OperatingSystem.IsWindows())
        {
            if (!GetFileInformationByHandle(handle, out var info))
                throw new IOException("Unable to inspect an opened build input.", new Win32Exception(Marshal.GetLastWin32Error()));
            var attributes = info.FileAttributes;
            var directory = (attributes & FileAttributeDirectory) != 0;
            var length = checked((long)(((ulong)info.FileSizeHigh << 32) | info.FileSizeLow));
            var lastWrite = checked((long)(((ulong)info.LastWriteTimeHigh << 32) | info.LastWriteTimeLow));
            var identity = $"{info.VolumeSerialNumber:X8}:{info.FileIndexHigh:X8}{info.FileIndexLow:X8}";
            return new(identity, directory, !directory, (attributes & FileAttributeReparsePoint) != 0,
                length, lastWrite, lastWrite, null);
        }

        if (OperatingSystem.IsLinux())
        {
            if (LinuxFStat(handle.DangerousGetHandle().ToInt32(), out var info) != 0) throw UnixError("Unable to inspect an opened build input.");
            var kind = info.Mode & 0xF000;
            return new($"{info.Device:X}:{info.Inode:X}", kind == 0x4000, kind == 0x8000, kind == 0xA000,
                info.Size, CombineTime(info.ModificationSeconds, info.ModificationNanoseconds),
                CombineTime(info.ChangeSeconds, info.ChangeNanoseconds), unchecked((int)(info.Mode & 0xFFF)));
        }

        if (OperatingSystem.IsMacOS())
        {
            if (MacFStat(handle.DangerousGetHandle().ToInt32(), out var info) != 0) throw UnixError("Unable to inspect an opened build input.");
            var kind = info.Mode & 0xF000;
            return new($"{info.Device:X}:{info.Inode:X}", kind == 0x4000, kind == 0x8000, kind == 0xA000,
                info.Size, CombineTime(info.ModificationSeconds, info.ModificationNanoseconds),
                CombineTime(info.ChangeSeconds, info.ChangeNanoseconds), info.Mode & 0xFFF);
        }

        throw new PlatformNotSupportedException("Anchored authoring capture supports Windows, Linux and macOS.");
    }

    internal static string FinalPath(SafeFileHandle handle)
    {
        if (OperatingSystem.IsWindows())
        {
            var capacity = 512;
            while (capacity <= 32768)
            {
                var value = new StringBuilder(capacity);
                var count = GetFinalPathNameByHandle(handle, value, (uint)value.Capacity, 0);
                if (count == 0) throw new IOException("Unable to resolve an opened build input.", new Win32Exception(Marshal.GetLastWin32Error()));
                if (count < value.Capacity) return NormalizeWindowsPath(value.ToString());
                capacity = checked((int)count + 1);
            }
            throw new IOException("Resolved build input path is too long.");
        }

        if (OperatingSystem.IsLinux())
        {
            var buffer = new byte[4096];
            var count = ReadLink($"/proc/self/fd/{handle.DangerousGetHandle().ToInt32()}", buffer, (nuint)buffer.Length);
            if (count < 0) throw UnixError("Unable to resolve an opened build input.");
            if (count == buffer.Length) throw new IOException("Resolved build input path is too long.");
            return Path.GetFullPath(Encoding.UTF8.GetString(buffer, 0, checked((int)count)));
        }

        if (OperatingSystem.IsMacOS())
        {
            var buffer = new byte[1024];
            if (FcntlPath(handle.DangerousGetHandle().ToInt32(), 50, buffer) != 0)
                throw UnixError("Unable to resolve an opened build input.");
            var count = Array.IndexOf(buffer, (byte)0);
            if (count < 0) count = buffer.Length;
            return Path.GetFullPath(Encoding.UTF8.GetString(buffer, 0, count));
        }

        throw new PlatformNotSupportedException("Anchored authoring capture supports Windows, Linux and macOS.");
    }

    private static SafeFileHandle NtOpenRelative(SafeFileHandle root, string relativePath, bool directory, bool followFinalLink)
    {
        var text = relativePath.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        var textPointer = Marshal.StringToHGlobalUni(text);
        var namePointer = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
        var addedRef = false;
        try
        {
            var name = new UnicodeString
            {
                Length = checked((ushort)(text.Length * sizeof(char))),
                MaximumLength = checked((ushort)((text.Length + 1) * sizeof(char))),
                Buffer = textPointer,
            };
            Marshal.StructureToPtr(name, namePointer, fDeleteOld: false);
            root.DangerousAddRef(ref addedRef);
            var attributes = new ObjectAttributes
            {
                Length = Marshal.SizeOf<ObjectAttributes>(),
                RootDirectory = root.DangerousGetHandle(),
                ObjectName = namePointer,
                Attributes = ObjectCaseInsensitive,
            };
            var access = directory ? FileListDirectory | FileReadAttributes | Synchronize : GenericRead | FileReadAttributes | Synchronize;
            var options = (directory ? FileDirectoryFile : FileNonDirectoryFile) | FileSynchronousIoNonAlert;
            if (directory && !followFinalLink) options |= FileOpenReparsePoint;
            var status = NtCreateFile(out var handle, access, ref attributes, out _, IntPtr.Zero, 0,
                ShareRead | ShareWrite | ShareDelete, FileOpen, options, IntPtr.Zero, 0);
            if (status < 0)
            {
                handle?.Dispose();
                throw new IOException($"Unable to open captured input '{relativePath}' (NTSTATUS 0x{status:X8}).");
            }
            return handle;
        }
        finally
        {
            if (addedRef) root.DangerousRelease();
            Marshal.FreeHGlobal(namePointer);
            Marshal.FreeHGlobal(textPointer);
        }
    }

    private static int DirectoryFlags(bool followLink)
    {
        const int readOnly = 0;
        var directory = OperatingSystem.IsMacOS() ? 0x100000 : 0x10000;
        var closeOnExec = OperatingSystem.IsMacOS() ? 0x1000000 : 0x80000;
        var noFollow = OperatingSystem.IsMacOS() ? 0x100 : 0x20000;
        return readOnly | directory | closeOnExec | (followLink ? 0 : noFollow);
    }

    private static int FileFlags()
    {
        const int readOnly = 0;
        var closeOnExec = OperatingSystem.IsMacOS() ? 0x1000000 : 0x80000;
        return readOnly | closeOnExec;
    }

    private static IOException UnixError(string message)
        => new(message, new Win32Exception(Marshal.GetLastWin32Error()));

    private static long CombineTime(long seconds, long nanoseconds)
        => unchecked(seconds * 1_000_000_000L + nanoseconds);

    private static string NormalizeWindowsPath(string path)
    {
        const string unc = @"\\?\UNC\";
        const string extended = @"\\?\";
        if (path.StartsWith(unc, StringComparison.OrdinalIgnoreCase)) return @"\\" + path[unc.Length..];
        return path.StartsWith(extended, StringComparison.OrdinalIgnoreCase) ? path[extended.Length..] : path;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        internal ushort Length;
        internal ushort MaximumLength;
        internal IntPtr Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        internal int Length;
        internal IntPtr RootDirectory;
        internal IntPtr ObjectName;
        internal uint Attributes;
        internal IntPtr SecurityDescriptor;
        internal IntPtr SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock
    {
        internal IntPtr Status;
        internal UIntPtr Information;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        internal uint FileAttributes;
        internal uint CreationTimeLow;
        internal uint CreationTimeHigh;
        internal uint LastAccessTimeLow;
        internal uint LastAccessTimeHigh;
        internal uint LastWriteTimeLow;
        internal uint LastWriteTimeHigh;
        internal uint VolumeSerialNumber;
        internal uint FileSizeHigh;
        internal uint FileSizeLow;
        internal uint NumberOfLinks;
        internal uint FileIndexHigh;
        internal uint FileIndexLow;
    }

    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct LinuxStat
    {
        [FieldOffset(0)] internal ulong Device;
        [FieldOffset(8)] internal ulong Inode;
        [FieldOffset(24)] internal uint Mode;
        [FieldOffset(48)] internal long Size;
        [FieldOffset(88)] internal long ModificationSeconds;
        [FieldOffset(96)] internal long ModificationNanoseconds;
        [FieldOffset(104)] internal long ChangeSeconds;
        [FieldOffset(112)] internal long ChangeNanoseconds;
    }

    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct MacStat
    {
        [FieldOffset(0)] internal int Device;
        [FieldOffset(4)] internal ushort Mode;
        [FieldOffset(8)] internal ulong Inode;
        [FieldOffset(48)] internal long ModificationSeconds;
        [FieldOffset(56)] internal long ModificationNanoseconds;
        [FieldOffset(64)] internal long ChangeSeconds;
        [FieldOffset(72)] internal long ChangeNanoseconds;
        [FieldOffset(96)] internal long Size;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security,
        uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out ByHandleFileInformation information);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint length, uint flags);

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateHandle(IntPtr sourceProcess, SafeFileHandle source, IntPtr targetProcess,
        out SafeFileHandle target, uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint options);

    [DllImport("ntdll.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int NtCreateFile(out SafeFileHandle handle, uint access, ref ObjectAttributes attributes,
        out IoStatusBlock status, IntPtr allocationSize, uint fileAttributes, uint shareAccess,
        uint createDisposition, uint createOptions, IntPtr extendedAttributes, uint extendedAttributesLength);

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
    private static extern int OpenAt(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static extern int Flock(SafeFileHandle file, int operation);

    [DllImport("libc", EntryPoint = "dup", SetLastError = true)]
    private static extern int Dup(int descriptor);

    [DllImport("libc", EntryPoint = "readlink", SetLastError = true)]
    private static extern nint ReadLink([MarshalAs(UnmanagedType.LPUTF8Str)] string path, byte[] buffer, nuint length);

    [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static extern int FcntlPathX64(int descriptor, int command, [Out] byte[] path);

    // Darwin arm64 places the variadic F_GETPATH result pointer on the stack.
    // Reserve the remaining argument registers x2 through x7 before the pointer.
    [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static extern int FcntlPathArm64(int descriptor, int command,
        nint x2, nint x3, nint x4, nint x5, nint x6, nint x7, [Out] byte[] path);

    private static int FcntlPath(int descriptor, int command, byte[] buffer)
        => RuntimeInformation.ProcessArchitecture == Architecture.Arm64
            ? FcntlPathArm64(descriptor, command, 0, 0, 0, 0, 0, 0, buffer)
            : FcntlPathX64(descriptor, command, buffer);

    [DllImport("libc", EntryPoint = "fstat", SetLastError = true)]
    private static extern int LinuxFStat(int descriptor, out LinuxStat information);

    [DllImport("libc", EntryPoint = "fstat", SetLastError = true)]
    private static extern int MacFStat(int descriptor, out MacStat information);
}
