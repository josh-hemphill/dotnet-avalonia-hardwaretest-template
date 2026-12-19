using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace HardwareTest.Reporting.Pdf;

/// Establishes the worker's irreversible OS sandbox before the parent releases native work.
internal static class ReportWorkerSandbox
{
    public static void Prepare(string stagingDirectory)
    {
        EnsureSupportedPlatform();
        Prepare(stagingDirectory, ApplySelfResourceLimits, RestrictCurrentProcess);
    }

    internal static void Prepare(
        string stagingDirectory,
        Action applyResourceLimits,
        Action<string, string> restrictCurrentProcess)
    {
        ArgumentNullException.ThrowIfNull(applyResourceLimits);
        ArgumentNullException.ThrowIfNull(restrictCurrentProcess);
        var root = Path.GetFullPath(stagingDirectory);
        var input = Path.Combine(root, ReportWorkerClient.InputDirectoryName);
        var output = Path.Combine(root, ReportWorkerClient.OutputDirectoryName);
        if (!Directory.Exists(input) || !Directory.Exists(output))
            throw new InvalidDataException("Report worker staging directories are missing.");

        applyResourceLimits();
        restrictCurrentProcess(input, output);
    }

    private static void RestrictCurrentProcess(string input, string output)
    {
        if (OperatingSystem.IsLinux()) LinuxLandlock.Restrict(input, output);
        else if (OperatingSystem.IsWindows()) WindowsAppContainer.RequireCurrentProcess();
        else if (OperatingSystem.IsMacOS()) MacSandbox.Restrict(input, output);
        else throw new PlatformNotSupportedException("No report worker sandbox exists for this operating system.");
    }

    private static void EnsureSupportedPlatform()
    {
        var architecture = RuntimeInformation.ProcessArchitecture;
        if (OperatingSystem.IsLinux() && architecture == Architecture.X64) return;
        if (OperatingSystem.IsWindows() && architecture == Architecture.X64) return;
        if (OperatingSystem.IsMacOS() && architecture == Architecture.Arm64) return;
        throw new PlatformNotSupportedException(
            $"No report worker sandbox exists for {RuntimeInformation.RuntimeIdentifier}.");
    }

    private static void ApplySelfResourceLimits()
    {
        if (OperatingSystem.IsWindows()) return;
        SetAndVerifyLimit(0, (ulong)Math.Ceiling(ReportWorkerLimits.MaxCpuTime.TotalSeconds));
        SetAndVerifyLimit(1, (ulong)ReportWorkerLimits.MaxEncodedPrintBytes);
        SetAndVerifyLimit(4, 0);
        if (OperatingSystem.IsMacOS())
        {
            // Darwin includes the already reserved system shared region in the task map.
            // Measure before accepting data. Refuse unknown sizes or an excessive working set.
            using var task = System.Diagnostics.Process.GetCurrentProcess();
            SetAndVerifyLimit(5, DarwinAddressLimit(task.VirtualMemorySize64, task.WorkingSet64));
        }
        else SetAndVerifyLimit(9, (ulong)ReportWorkerLimits.MaxWorkerAddressSpaceBytes);
    }

    internal static ulong DarwinAddressLimit(long reserved, long resident)
    {
        if (reserved <= 0 || resident <= 0 || resident > reserved || resident > ReportWorkerLimits.MaxWorkerMemoryBytes)
            throw new InvalidOperationException("Cannot establish the initial report worker memory budget.");
        // Keep the 3 GiB total for small maps. For large runtime reservations, count the
        // full resident allowance against the budget even before it has been consumed.
        long growth = ReportWorkerLimits.MaxWorkerAddressSpaceBytes - ReportWorkerLimits.MaxWorkerMemoryBytes;
        return checked((ulong)Math.Max(ReportWorkerLimits.MaxWorkerAddressSpaceBytes, reserved + growth));
    }

    private static void SetAndVerifyLimit(int resource, ulong value)
    {
        var requested = new UnixLimit { Current = value, Maximum = value };
        if (setrlimit(resource, ref requested) != 0)
        {
            int code = Marshal.GetLastPInvokeError();
            throw new Win32Exception(code, $"Could not install report worker limit {resource} at {value} (errno {code}).");
        }
        if (getrlimit(resource, out var actual) != 0 || actual.Current != value || actual.Maximum != value)
            throw new InvalidOperationException("The operating system did not retain a report worker resource limit.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UnixLimit { public ulong Current; public ulong Maximum; }

    [DllImport("libc", SetLastError = true)]
    private static extern int setrlimit(int resource, ref UnixLimit limit);
    [DllImport("libc", SetLastError = true)]
    private static extern int getrlimit(int resource, out UnixLimit limit);

    private static class LinuxLandlock
    {
        private const long CreateRulesetSyscall = 444;
        private const long AddRuleSyscall = 445;
        private const long RestrictSelfSyscall = 446;
        private const uint CreateRulesetVersion = 1;
        private const int RulePathBeneath = 1;
        private const int PrSetDumpable = 4;
        private const int PrSetNoNewPrivileges = 38;
        private const int OpenPath = 0x200000;
        private const int OpenCloseOnExec = 0x80000;
        private const ulong Execute = 1UL << 0;
        private const ulong WriteFile = 1UL << 1;
        private const ulong ReadFile = 1UL << 2;
        private const ulong ReadDirectory = 1UL << 3;
        private const ulong RemoveDirectory = 1UL << 4;
        private const ulong RemoveFile = 1UL << 5;
        private const ulong MakeCharacter = 1UL << 6;
        private const ulong MakeDirectory = 1UL << 7;
        private const ulong MakeRegular = 1UL << 8;
        private const ulong MakeSocket = 1UL << 9;
        private const ulong MakeFifo = 1UL << 10;
        private const ulong MakeBlock = 1UL << 11;
        private const ulong MakeSymlink = 1UL << 12;
        private const ulong Refer = 1UL << 13;
        private const ulong Truncate = 1UL << 14;
        private const ulong IoctlDevice = 1UL << 15;
        private const ulong TcpBind = 1UL << 0;
        private const ulong TcpConnect = 1UL << 1;

        private const ulong ReadAccess = Execute | ReadFile | ReadDirectory;
        private const ulong HandledWriteAccess = WriteFile | RemoveDirectory | RemoveFile | MakeCharacter
            | MakeDirectory | MakeRegular | MakeSocket | MakeFifo | MakeBlock | MakeSymlink | Refer | Truncate;
        private const ulong OutputWriteAccess = WriteFile | RemoveDirectory | RemoveFile
            | MakeDirectory | MakeRegular | Truncate;

        public static void Restrict(string input, string output)
        {
            if (!OperatingSystem.IsLinux())
                throw new PlatformNotSupportedException("Landlock report isolation is Linux-only.");
            if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
                throw new PlatformNotSupportedException("Landlock report isolation requires Linux x64.");
            var abi = checked((int)create_ruleset(IntPtr.Zero, UIntPtr.Zero, CreateRulesetVersion));
            if (abi < 4)
                throw new PlatformNotSupportedException("Report isolation requires Linux Landlock ABI 4 or newer.");

            var handledFile = ReadAccess | HandledWriteAccess | (abi >= 5 ? IoctlDevice : 0);
            var attributes = new RulesetAttributes
            {
                HandledFileAccess = handledFile,
                HandledNetworkAccess = TcpBind | TcpConnect,
            };
            var ruleset = checked((int)create_ruleset(
                ref attributes, (UIntPtr)Marshal.SizeOf<RulesetAttributes>(), 0));
            if (ruleset < 0) ThrowLastError("Could not create the report worker Landlock ruleset.");
            using var rulesetHandle = new SafeFileHandle((nint)ruleset, ownsHandle: true);

            AddPath(ruleset, AppContext.BaseDirectory, ReadAccess);
            AddPath(ruleset, input, ReadFile | ReadDirectory);
            AddPath(ruleset, output, ReadFile | ReadDirectory | OutputWriteAccess);
            if (prctl(PrSetDumpable, 0, 0, 0, 0) != 0)
                ThrowLastError("Could not disable report worker process dumps.");
            if (prctl(PrSetNoNewPrivileges, 1, 0, 0, 0) != 0)
                ThrowLastError("Could not prevent report worker privilege changes.");
            if (restrict_self(ruleset, 0) != 0)
                ThrowLastError("Could not enforce the report worker Landlock ruleset.");
        }

        private static void AddPath(int ruleset, string path, ulong access)
        {
            var pathFd = open(Path.GetFullPath(path), OpenPath | OpenCloseOnExec);
            if (pathFd < 0) ThrowLastError($"Could not open the report sandbox path '{path}'.");
            using var pathHandle = new SafeFileHandle((nint)pathFd, ownsHandle: true);
            var rule = new PathBeneathAttributes { AllowedAccess = access, ParentFd = pathFd };
            if (add_rule(ruleset, RulePathBeneath, ref rule, 0) != 0)
                ThrowLastError($"Could not allow the report sandbox path '{path}'.");
        }

        private static void ThrowLastError(string message)
            => throw new Win32Exception(Marshal.GetLastPInvokeError(), message);

        [StructLayout(LayoutKind.Sequential)]
        private struct RulesetAttributes
        {
            public ulong HandledFileAccess;
            public ulong HandledNetworkAccess;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PathBeneathAttributes
        {
            public ulong AllowedAccess;
            public int ParentFd;
            public int Reserved;
        }

        [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
        private static extern long syscall_create_ruleset(
            long number, IntPtr attributes, UIntPtr size, uint flags);
        [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
        private static extern long syscall_create_ruleset(
            long number, ref RulesetAttributes attributes, UIntPtr size, uint flags);
        [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
        private static extern long syscall_add_rule(long number, int ruleset, int ruleType,
            ref PathBeneathAttributes attributes, uint flags);
        [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
        private static extern long syscall_restrict_self(long number, int ruleset, uint flags);
        [DllImport("libc", SetLastError = true)]
        private static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
        [DllImport("libc", SetLastError = true)]
        private static extern int prctl(int option, ulong argument2, ulong argument3, ulong argument4, ulong argument5);

        private static long create_ruleset(ref RulesetAttributes attributes, UIntPtr size, uint flags)
            => syscall_create_ruleset(CreateRulesetSyscall, ref attributes, size, flags);
        private static long create_ruleset(IntPtr attributes, UIntPtr size, uint flags)
            => syscall_create_ruleset(CreateRulesetSyscall, attributes, size, flags);
        private static long add_rule(int ruleset, int ruleType, ref PathBeneathAttributes attributes, uint flags)
            => syscall_add_rule(AddRuleSyscall, ruleset, ruleType, ref attributes, flags);
        private static long restrict_self(int ruleset, uint flags)
            => syscall_restrict_self(RestrictSelfSyscall, ruleset, flags);
    }

    private static class WindowsAppContainer
    {
        private const int TokenQuery = 0x0008;
        private const int TokenIsAppContainer = 29;

        public static void RequireCurrentProcess()
        {
            if (!OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException("AppContainer report isolation is Windows-only.");
            if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out var token))
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not inspect the report worker token.");
            using (token)
            {
                var value = 0;
                if (!GetTokenInformation(token, TokenIsAppContainer, ref value, sizeof(int), out var returned)
                    || returned != sizeof(int) || value != 1)
                {
                    throw new InvalidOperationException("The report worker was not launched in its AppContainer.");
                }
            }
        }

        [DllImport("kernel32.dll")]
        private static extern nint GetCurrentProcess();
        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool OpenProcessToken(nint process, int access, out SafeFileHandle token);
        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetTokenInformation(
            SafeFileHandle token, int informationClass, ref int information, int length, out int returnedLength);
    }

    private static class MacSandbox
    {
        public static void Restrict(string input, string output)
        {
            if (!OperatingSystem.IsMacOS() || RuntimeInformation.ProcessArchitecture != Architecture.Arm64)
                throw new PlatformNotSupportedException("The macOS report sandbox requires arm64.");
            input = CanonicalDirectory(input);
            output = CanonicalDirectory(output);
            var runtime = CanonicalDirectory(AppContext.BaseDirectory);
            // The managed loader resolves each path component before opening an assembly.
            // Permit metadata only for the finite ancestor list, never directory enumeration.
            var ancestors = new HashSet<string>(StringComparer.Ordinal);
            foreach (var root in new[] { input, output, runtime })
                for (var parent = Directory.GetParent(root); parent is not null; parent = parent.Parent)
                    ancestors.Add(parent.FullName);
            var profile = new StringBuilder("(version 1)\n(deny default)\n")
                .AppendLine(string.Join("\n", ancestors.Select(path => $"(allow file-read-metadata (literal \"{Escape(path)}\"))")))
                .AppendLine("(allow file-read* (literal \"/dev/urandom\") (literal \"/dev/random\") (literal \"/dev/null\"))")
                .AppendLine("(allow process-info*)")
                .AppendLine("(allow signal (target self))")
                .AppendLine("(allow sysctl-read)")
                .AppendLine("(allow mach-lookup (global-name \"com.apple.FontObjectsServer\"))")
                .AppendLine("(allow mach-lookup (global-name \"com.apple.fonts\"))")
                .AppendLine($"(allow file-read* file-map-executable (subpath \"{Escape(runtime)}\"))")
                .AppendLine($"(allow file-read* (subpath \"{Escape(input)}\"))")
                .AppendLine($"(allow file-read* file-map-executable (subpath \"{Escape("/System/Library")}\"))")
                .AppendLine($"(allow file-read* file-map-executable (subpath \"{Escape("/usr/lib")}\"))")
                .AppendLine($"(allow file-read* (subpath \"{Escape("/System/Library/Fonts")}\"))")
                .AppendLine($"(allow file-read* (subpath \"{Escape("/Library/Fonts")}\"))")
                .AppendLine($"(allow file-read* file-write* (subpath \"{Escape(output)}\"))")
                .ToString();
            var status = sandbox_init(profile, 0, out var error);
            if (status == 0) return;
            var detail = error == 0 ? "unknown sandbox error" : Marshal.PtrToStringUTF8(error);
            if (error != 0) sandbox_free_error(error);
            throw new InvalidOperationException("Could not install the report worker macOS sandbox: " + detail);
        }

        // macOS matches kernel paths (for example /private/var, not the /var alias).
        private static string CanonicalDirectory(string path)
        {
            var pointer = realpath(path, 0);
            if (pointer == 0) throw new IOException("Report sandbox directory could not be resolved.");
            try { return Marshal.PtrToStringUTF8(pointer) ?? throw new IOException("Invalid sandbox directory."); }
            finally { free(pointer); }
        }

        [DllImport("libc", SetLastError = true)]
        private static extern nint realpath([MarshalAs(UnmanagedType.LPUTF8Str)] string path, nint buffer);
        [DllImport("libc")]
        private static extern void free(nint value);

        private static string Escape(string path)
            => Path.GetFullPath(path).Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("\"", "\\\"", StringComparison.Ordinal);

        [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "sandbox_init")]
        private static extern int sandbox_init(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string profile, ulong flags, out nint errorBuffer);
        [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "sandbox_free_error")]
        private static extern void sandbox_free_error(nint errorBuffer);
    }
}
