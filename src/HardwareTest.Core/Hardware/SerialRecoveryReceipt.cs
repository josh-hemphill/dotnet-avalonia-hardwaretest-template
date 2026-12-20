using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace HardwareTest.Core.Hardware;

internal static partial class SerialRecoveryReceipt
{
    internal static void Publish(string station, Guid id, byte[] content)
        => PublishNew(station, "serial-recovery-audit", id.ToString("N") + ".receipt", content);

    internal static void PublishNew(string station, string directory, string name, byte[] content)
    {
        var audit = Directory.CreateDirectory(Path.Combine(station, directory)).FullName;
        if ((File.GetAttributes(audit) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Station evidence requires an ordinary directory.");

        var destination = Path.Combine(audit, name);
        var pending = destination + ".pending-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = File.Open(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }

            MoveNew(pending, destination);
            if (OperatingSystem.IsLinux()) FlushLinuxDirectory(station);
        }
        finally
        {
            try { File.Delete(pending); }
            catch (IOException) { /* The pending file is never a clearance authorization. */ }
            catch (UnauthorizedAccessException) { }
        }
    }

    internal static void MoveNew(string source, string destination)
    {
        if (OperatingSystem.IsWindows())
        {
            // Publish a new name without replacing any earlier authorization.
            const uint writeThrough = 8;
            var from = WindowsMovePath(Path.GetFullPath(source));
            var to = WindowsMovePath(Path.GetFullPath(destination));
            if (!MoveFileEx(from, to, writeThrough)) throw IoFailure("publish");
        }
        else if (OperatingSystem.IsLinux())
        {
            File.Move(source, destination);
            FlushLinuxDirectory(Path.GetDirectoryName(destination)!);
        }
        else
        {
            throw new PlatformNotSupportedException("Durable station records support Windows and Linux.");
        }
    }

    // File.Open handles long Windows paths, but our direct MoveFileExW call
    // needs the extended form. The pending suffix alone can cross MAX_PATH.
    internal static string WindowsMovePath(string fullPath)
    {
        if (fullPath.Length < 260 || fullPath.StartsWith(@"\\?\", StringComparison.Ordinal)
            || fullPath.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            return fullPath;
        }

        return fullPath.StartsWith(@"\\", StringComparison.Ordinal)
            ? @"\\?\UNC\" + fullPath[2..]
            : @"\\?\" + fullPath;
    }

    internal static void FlushLinuxDirectory(string path)
    {
        const int directory = 0x10000;
        const int closeOnExec = 0x80000;
        var descriptor = OpenDirectory(path, directory | closeOnExec);
        if (descriptor < 0) throw IoFailure("open the directory for");
        using var handle = new SafeFileHandle(descriptor, ownsHandle: true);
        if (Fsync(handle) != 0) throw IoFailure("flush the directory for");
    }

    private static IOException IoFailure(string operation)
        => new($"Could not {operation} a durable station record.", new Win32Exception(Marshal.GetLastPInvokeError()));

    [LibraryImport("libc", EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int OpenDirectory(string path, int flags);

    [LibraryImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static partial int Fsync(SafeFileHandle directory);

    [LibraryImport("kernel32.dll", EntryPoint = "MoveFileExW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool MoveFileEx(string source, string destination, uint flags);
}
