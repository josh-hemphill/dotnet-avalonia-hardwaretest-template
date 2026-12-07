using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace HardwareTest.Core.Hardware.Safety;

// Open the exact kernel object before the private fresh-challenge handshake.
// A PID is used once to acquire it, never as a later liveness/reopen fallback.
internal sealed partial class ParentLifetimeWitness : IDisposable
{
    private readonly SafeWaitHandle? _windows;
    private readonly SafePidFd? _linux;
    private readonly byte[] _challenge;
    private int _confirmed;
    private int _disposed;
    internal int ParentProcessId { get; }
    internal string Challenge => Convert.ToHexString(_challenge);

    private ParentLifetimeWitness(int processId, SafeWaitHandle? windows, SafePidFd? linux, byte[] challenge)
    { ParentProcessId = processId; _windows = windows; _linux = linux; _challenge = challenge; }

    internal static ParentLifetimeWitness Open(int processId)
    {
        if (processId <= 0 || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("Exact parent lifetime requires a supported x64 process.");
        var challenge = RandomNumberGenerator.GetBytes(32);
        if (OperatingSystem.IsWindows())
        {
            var handle = Native.OpenProcess(0x00100000 /* SYNCHRONIZE */, false, processId);
            if (handle.IsInvalid) { var error = Marshal.GetLastPInvokeError(); handle.Dispose(); throw new Win32Exception(error, "Cannot bind the parent lifetime."); }
            try { return new(processId, handle, null, challenge); }
            catch { handle.Dispose(); throw; }
        }
        if (OperatingSystem.IsLinux())
        {
            var handle = new SafePidFd();
            try
            {
                var descriptor = Native.PidfdOpen(434 /* Linux x64 SYS_pidfd_open */, processId, 0);
                if (descriptor < 0)
                {
                    var error = Marshal.GetLastPInvokeError();
                    if (error == 38 /* ENOSYS */) throw new PlatformNotSupportedException("Bench admission requires Linux pidfd support (kernel 5.3 or newer).", new Win32Exception(error));
                    throw new Win32Exception(error, "Cannot bind the exact parent lifetime.");
                }
                handle.Initialize(checked((int)descriptor));
                return new(processId, null, handle, challenge);
            }
            catch { handle.Dispose(); throw; }
        }
        throw new PlatformNotSupportedException("Bench admission supports Windows x64 and Linux x64.");
    }

    // Only the actual private parent peer may provide this fresh reply. The
    // protocol also validates its own PID and map/child-generation binding.
    internal void Confirm(int parentProcessId, string reply)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (parentProcessId != ParentProcessId || reply is null || reply.Length != 64)
            throw new InvalidDataException("Parent lifetime handshake differs.");
        byte[] decoded;
        try { decoded = Convert.FromHexString(reply); }
        catch (FormatException error) { throw new InvalidDataException("Parent lifetime reply is invalid.", error); }
        if (!CryptographicOperations.FixedTimeEquals(decoded, _challenge) || !KernelAlive())
            throw new InvalidDataException("Parent lifetime handshake is no longer live.");
        if (Interlocked.CompareExchange(ref _confirmed, 1, 0) != 0)
            throw new InvalidOperationException("Parent lifetime confirmation is one-shot.");
    }

    internal bool IsAlive
        => Volatile.Read(ref _disposed) == 0 && Volatile.Read(ref _confirmed) == 1 && KernelAlive() && Volatile.Read(ref _disposed) == 0;

    private bool KernelAlive()
    {
        if (Volatile.Read(ref _disposed) != 0) return false;
        try
        {
            if (_windows is not null) return Native.WaitForSingleObject(_windows, 0) == 258 /* WAIT_TIMEOUT */;
            if (_linux is null) return false;
            var retained = false;
            try
            {
                _linux.DangerousAddRef(ref retained);
                var descriptor = new PollDescriptor { Descriptor = checked((int)_linux.DangerousGetHandle()), Events = 1 /* POLLIN */ };
                return Native.Poll(ref descriptor, 1, 0) == 0 && descriptor.ReturnedEvents == 0;
            }
            finally { if (retained) _linux.DangerousRelease(); }
        }
        catch (ObjectDisposedException) { return false; }
    }
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _windows?.Dispose(); _linux?.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollDescriptor
    {
        internal int Descriptor;
        internal short Events;
        internal short ReturnedEvents;
    }
    private sealed class SafePidFd : SafeHandleMinusOneIsInvalid
    {
        internal SafePidFd() : base(ownsHandle: true) { }
        internal void Initialize(int descriptor) => SetHandle(descriptor);
        protected override bool ReleaseHandle() => Native.Close(checked((int)handle)) == 0;
    }
    private static partial class Native
    {
        [LibraryImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static partial SafeWaitHandle OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int processId);
        [LibraryImport("kernel32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static partial uint WaitForSingleObject(SafeWaitHandle handle, uint milliseconds);
        [LibraryImport("libc", EntryPoint = "syscall", SetLastError = true)]
        internal static partial long PidfdOpen(long number, long processId, long flags);
        [LibraryImport("libc", EntryPoint = "poll", SetLastError = true)]
        internal static partial int Poll(ref PollDescriptor descriptor, nuint count, int timeoutMilliseconds);
        [LibraryImport("libc", EntryPoint = "close")]
        internal static partial int Close(int descriptor);
    }
}
