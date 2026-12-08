using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace HardwareTest.Core.Hardware.Safety;

internal enum BenchKernelProcessState { Pending, Exited, Unknown }
internal readonly record struct BenchKernelProcessSample(BenchKernelProcessState State, int? NativeError = null, Exception? Failure = null);

// Called only with a lease on the exact successful launch handle. This does not
// use Process.HasExited, invoke managed Exited handlers, reopen a PID or drain
// stdout/stderr. The caller retains the process and lease through observation.
internal static partial class BenchKernelProcessProbe
{
    internal static BenchKernelProcessSample Windows(SafeProcessHandle process)
    {
        if (!OperatingSystem.IsWindows() || process.IsInvalid || process.IsClosed)
            return new(BenchKernelProcessState.Unknown);
        try
        {
            var status = Native.WaitForSingleObject(process, 0);
            return status switch
            {
                0 => new(BenchKernelProcessState.Exited),
                258 => new(BenchKernelProcessState.Pending),
                _ => new(BenchKernelProcessState.Unknown, status == uint.MaxValue ? Marshal.GetLastPInvokeError() : null)
            };
        }
        catch (Exception error) { return new(BenchKernelProcessState.Unknown, Failure: error); }
    }
    private static partial class Native
    {
        [LibraryImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static partial uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);
    }
}
