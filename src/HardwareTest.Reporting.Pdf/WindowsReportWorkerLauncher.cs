using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace HardwareTest.Reporting.Pdf;

/// Creates the Windows worker suspended in a no-capability AppContainer, attaches job limits, then releases it.
[SupportedOSPlatform("windows")]
internal static class WindowsReportWorkerLauncher
{
    private const string ProfileName = "HardwareTest.ReportWorker";
    private const uint CreateSuspended = 0x00000004;
    private const uint CreateNoWindow = 0x08000000;
    private const uint ExtendedStartupInfoPresent = 0x00080000;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint HandleFlagInherit = 0x00000001;
    private const uint WaitObject0 = 0;
    private static readonly nuint SecurityCapabilitiesAttribute = 0x00020009;
    private static readonly nuint HandleListAttribute = 0x00020002;
    private const uint DaclSecurityInformation = 0x00000004;
    private const int FileObject = 1;
    private const uint GrantAccess = 1;
    private const uint SubContainersAndObjectsInherit = 0x3;
    private const uint TrusteeIsSid = 0;
    private const uint TrusteeIsUser = 1;
    private const uint FileGenericRead = 0x00120089;
    private const uint FileGenericExecute = 0x001200A0;
    private const uint FileAllAccess = 0x001F01FF;

    public static WindowsWorkerProcess Start(
        string executable,
        string stagingDirectory,
        IReadOnlyDictionary<string, string> environment,
        ReportWorkerProcessLimits limits)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("AppContainer launch is Windows-only.");

        var appContainerSid = GetOrCreateAppContainerSid();
        try
        {
            EnsureRuntimeAccess(Path.GetDirectoryName(Path.GetFullPath(executable))!, appContainerSid);
            GrantPath(stagingDirectory, appContainerSid, FileGenericRead | FileGenericExecute, inherit: false);
            GrantTree(Path.Combine(stagingDirectory, ReportWorkerClient.InputDirectoryName), appContainerSid,
                FileGenericRead | FileGenericExecute);
            GrantPath(Path.Combine(stagingDirectory, ReportWorkerClient.OutputDirectoryName), appContainerSid,
                FileAllAccess, inherit: true);
            return CreateSuspendedWorker(executable, stagingDirectory, environment, appContainerSid, limits);
        }
        finally
        {
            FreeSid(appContainerSid);
        }
    }

    private static WindowsWorkerProcess CreateSuspendedWorker(
        string executable,
        string workingDirectory,
        IReadOnlyDictionary<string, string> environment,
        nint appContainerSid,
        ReportWorkerProcessLimits limits)
    {
        CreateRedirectedPipe(out var childInput, out var parentInput, parentReads: false);
        CreateRedirectedPipe(out var childOutput, out var parentOutput, parentReads: true);
        CreateRedirectedPipe(out var childError, out var parentError, parentReads: true);
        nint attributes = 0;
        nint capabilitiesPointer = 0;
        nint handlesPointer = 0;
        nint environmentPointer = 0;
        var processInfo = default(ProcessInformation);
        Process? process = null;
        try
        {
            nuint attributeBytes = 0;
            _ = InitializeProcThreadAttributeList(0, 2, 0, ref attributeBytes);
            attributes = Marshal.AllocHGlobal(checked((int)attributeBytes));
            if (!InitializeProcThreadAttributeList(attributes, 2, 0, ref attributeBytes))
                ThrowLastError("Could not initialize report worker launch attributes.");

            var capabilities = new SecurityCapabilities { AppContainerSid = appContainerSid };
            capabilitiesPointer = Marshal.AllocHGlobal(Marshal.SizeOf<SecurityCapabilities>());
            Marshal.StructureToPtr(capabilities, capabilitiesPointer, false);
            if (!UpdateProcThreadAttribute(attributes, 0, SecurityCapabilitiesAttribute,
                    capabilitiesPointer, (nuint)Marshal.SizeOf<SecurityCapabilities>(), 0, 0))
                ThrowLastError("Could not apply the report worker AppContainer.");

            var childHandles = new[]
            {
                childInput.DangerousGetHandle(),
                childOutput.DangerousGetHandle(),
                childError.DangerousGetHandle(),
            };
            handlesPointer = Marshal.AllocHGlobal(IntPtr.Size * childHandles.Length);
            Marshal.Copy(childHandles, 0, handlesPointer, childHandles.Length);
            if (!UpdateProcThreadAttribute(attributes, 0, HandleListAttribute,
                    handlesPointer, (nuint)(IntPtr.Size * childHandles.Length), 0, 0))
                ThrowLastError("Could not restrict report worker inherited handles.");

            environmentPointer = BuildEnvironment(environment);
            var startup = new StartupInfoEx
            {
                StartupInfo = new StartupInfo
                {
                    Size = Marshal.SizeOf<StartupInfoEx>(),
                    Flags = 0x00000100,
                    StandardInput = childInput.DangerousGetHandle(),
                    StandardOutput = childOutput.DangerousGetHandle(),
                    StandardError = childError.DangerousGetHandle(),
                },
                AttributeList = attributes,
            };
            var commandLine = new StringBuilder($"\"{executable}\" {ReportWorkerClient.WorkerSwitch}");
            if (!CreateProcess(executable, commandLine, 0, 0, true,
                    CreateSuspended | CreateNoWindow | ExtendedStartupInfoPresent | CreateUnicodeEnvironment,
                    environmentPointer, workingDirectory, ref startup, out processInfo))
            {
                ThrowLastError("Could not start the report worker AppContainer.");
            }

            process = Process.GetProcessById(checked((int)processInfo.ProcessId));
            limits.Attach(process);
            if (ResumeThread(processInfo.Thread) == uint.MaxValue)
                ThrowLastError("Could not release the limited report worker.");

            childInput.Dispose();
            childOutput.Dispose();
            childError.Dispose();
            // CreatePipe produces synchronous handles. Keep the native process handle
            // until all parent streams are ready so a setup failure can still reap it.
            var input = new FileStream(parentInput, FileAccess.Write, 4096, isAsync: false);
            var output = new FileStream(parentOutput, FileAccess.Read, 4096, isAsync: false);
            var errorStream = new FileStream(parentError, FileAccess.Read, 4096, isAsync: false);
            var error = new StreamReader(errorStream, Encoding.UTF8, true, 1024, leaveOpen: false);
            CloseHandle(processInfo.Thread);
            CloseHandle(processInfo.Process);
            processInfo = default;

            return new WindowsWorkerProcess(process, input, output, error);
        }
        catch (Exception launchError)
        {
            Exception? cleanupError = null;
            if (processInfo.Process != 0)
            {
                _ = TerminateProcess(processInfo.Process, 70);
                var wait = WaitForSingleObject(processInfo.Process, 5000);
                if (wait != WaitObject0)
                    cleanupError = new InvalidOperationException(
                        $"The failed report worker launch was not reaped (wait result 0x{wait:X8}).");
            }
            process?.Dispose();
            childInput.Dispose();
            childOutput.Dispose();
            childError.Dispose();
            parentInput.Dispose();
            parentOutput.Dispose();
            parentError.Dispose();
            if (processInfo.Thread != 0) CloseHandle(processInfo.Thread);
            if (processInfo.Process != 0) CloseHandle(processInfo.Process);
            if (cleanupError is not null)
                throw new InvalidOperationException(
                    "Could not verify cleanup after the report worker launch failed.",
                    new AggregateException(launchError, cleanupError));
            throw;
        }
        finally
        {
            if (attributes != 0) DeleteProcThreadAttributeList(attributes);
            if (attributes != 0) Marshal.FreeHGlobal(attributes);
            if (capabilitiesPointer != 0) Marshal.FreeHGlobal(capabilitiesPointer);
            if (handlesPointer != 0) Marshal.FreeHGlobal(handlesPointer);
            if (environmentPointer != 0) Marshal.FreeHGlobal(environmentPointer);
        }
    }

    private static void CreateRedirectedPipe(
        out SafeFileHandle child, out SafeFileHandle parent, bool parentReads)
    {
        var security = new SecurityAttributes
        {
            Length = Marshal.SizeOf<SecurityAttributes>(),
            InheritHandle = true,
        };
        if (!CreatePipe(out var read, out var write, ref security, 0))
            ThrowLastError("Could not create a report worker pipe.");
        child = parentReads ? write : read;
        parent = parentReads ? read : write;
        if (!SetHandleInformation(parent, HandleFlagInherit, 0))
        {
            child.Dispose();
            parent.Dispose();
            ThrowLastError("Could not protect a report worker parent pipe.");
        }
    }

    private static nint BuildEnvironment(IReadOnlyDictionary<string, string> environment)
    {
        var block = string.Concat(environment.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(pair => pair.Key + "=" + pair.Value + '\0')) + '\0';
        return Marshal.StringToHGlobalUni(block);
    }

    private static nint GetOrCreateAppContainerSid()
    {
        // Deriving a SID alone does not provision the user's profile.
        const int alreadyExists = unchecked((int)0x800700B7);
        var result = CreateAppContainerProfile(ProfileName, "HardwareTest report worker",
            "No-capability native report processing", 0, 0, out var sid);
        if (result == alreadyExists)
            result = DeriveAppContainerSidFromAppContainerName(ProfileName, out sid);
        if (result < 0)
            throw new Win32Exception(result & 0xffff, "Could not create the report worker AppContainer profile.");
        return sid;
    }

    private static void EnsureRuntimeAccess(string root, nint sid)
    {
        var acl = new DirectoryInfo(root).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
        var worker = new SecurityIdentifier(sid);
        const FileSystemRights required = FileSystemRights.ReadAndExecute;
        foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.IdentityReference.Equals(worker) && rule.AccessControlType == AccessControlType.Allow
                && (rule.FileSystemRights & required) == required
                && (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0)
                return; // AppContainer launch and the readiness handshake still enforce access to every dependency.
        }

        // A Windows build token may assign its default owner (Administrators)
        // instead of its user SID. Limit first-use setup to the owning token.
        using var identity = WindowsIdentity.GetCurrent();
        var owner = acl.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        if (owner is null || (!Equals(owner, identity.User) && !Equals(owner, identity.Owner)))
            throw new UnauthorizedAccessException("Provision the installed report worker runtime for HardwareTest.ReportWorker.");
        GrantTree(root, sid, FileGenericRead | FileGenericExecute);
    }

    private static void GrantTree(string root, nint sid, uint access)
    {
        GrantPath(root, sid, access, inherit: true);
        foreach (var path in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories))
            GrantPath(path, sid, access, inherit: Directory.Exists(path));
    }

    private static void GrantPath(string path, nint sid, uint access, bool inherit)
    {
        var status = GetNamedSecurityInfo(path, FileObject, DaclSecurityInformation,
            out _, out _, out var oldAcl, out _, out var securityDescriptor);
        if (status != 0) throw new Win32Exception(checked((int)status), "Could not read report sandbox permissions.");
        nint newAcl = 0;
        try
        {
            var entry = new ExplicitAccess
            {
                AccessPermissions = access,
                AccessMode = GrantAccess,
                Inheritance = inherit ? SubContainersAndObjectsInherit : 0,
                Trustee = new Trustee
                {
                    TrusteeForm = TrusteeIsSid,
                    TrusteeType = TrusteeIsUser,
                    Name = sid,
                },
            };
            status = SetEntriesInAcl(1, ref entry, oldAcl, out newAcl);
            if (status != 0) throw new Win32Exception(checked((int)status), "Could not build report sandbox permissions.");
            status = SetNamedSecurityInfo(path, FileObject, DaclSecurityInformation, 0, 0, newAcl, 0);
            if (status != 0) throw new Win32Exception(checked((int)status), "Could not grant report sandbox access.");
        }
        finally
        {
            if (newAcl != 0) _ = LocalFree(newAcl);
            if (securityDescriptor != 0) _ = LocalFree(securityDescriptor);
        }
    }

    private static void ThrowLastError(string message)
    {
        int code = Marshal.GetLastPInvokeError();
        throw new Win32Exception(code, $"{message} (Win32 {code})");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public nint SecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)] public bool InheritHandle;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size;
        public nint Reserved;
        public nint Desktop;
        public nint Title;
        public int X;
        public int Y;
        public int XSize;
        public int YSize;
        public int XCountChars;
        public int YCountChars;
        public int FillAttribute;
        public int Flags;
        public short ShowWindow;
        public short Reserved2;
        public nint Reserved2Pointer;
        public nint StandardInput;
        public nint StandardOutput;
        public nint StandardError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public StartupInfo StartupInfo;
        public nint AttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public nint Process;
        public nint Thread;
        public uint ProcessId;
        public uint ThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityCapabilities
    {
        public nint AppContainerSid;
        public nint Capabilities;
        public int CapabilityCount;
        public int Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Trustee
    {
        public nint MultipleTrustee;
        public uint MultipleTrusteeOperation;
        public uint TrusteeForm;
        public uint TrusteeType;
        public nint Name;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExplicitAccess
    {
        public uint AccessPermissions;
        public uint AccessMode;
        public uint Inheritance;
        public Trustee Trustee;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreatePipe(
        out SafeFileHandle read, out SafeFileHandle write, ref SecurityAttributes attributes, uint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetHandleInformation(SafeFileHandle handle, uint mask, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InitializeProcThreadAttributeList(
        nint list, int count, uint flags, ref nuint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateProcThreadAttribute(
        nint list, uint flags, nuint attribute, nint value, nuint size, nint previous, nint returnSize);
    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(nint list);
    [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcess(
        string applicationName, StringBuilder commandLine, nint processAttributes, nint threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint creationFlags, nint environment,
        string currentDirectory, ref StartupInfoEx startupInfo, out ProcessInformation processInformation);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(nint thread);
    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(nint process, uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(nint handle, uint milliseconds);
    [DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint memory);
    [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
    private static extern int DeriveAppContainerSidFromAppContainerName(string name, out nint sid);
    [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
    private static extern int CreateAppContainerProfile(
        string name, string displayName, string description, nint capabilities, int capabilityCount, out nint sid);
    [DllImport("advapi32.dll")]
    private static extern nint FreeSid(nint sid);
    [DllImport("advapi32.dll", EntryPoint = "GetNamedSecurityInfoW", CharSet = CharSet.Unicode)]
    private static extern uint GetNamedSecurityInfo(
        string objectName, int objectType, uint securityInfo, out nint owner, out nint group,
        out nint dacl, out nint sacl, out nint securityDescriptor);
    [DllImport("advapi32.dll", EntryPoint = "SetEntriesInAclW", CharSet = CharSet.Unicode)]
    private static extern uint SetEntriesInAcl(
        int count, ref ExplicitAccess entries, nint oldAcl, out nint newAcl);
    [DllImport("advapi32.dll", EntryPoint = "SetNamedSecurityInfoW", CharSet = CharSet.Unicode)]
    private static extern uint SetNamedSecurityInfo(
        string objectName, int objectType, uint securityInfo, nint owner, nint group, nint dacl, nint sacl);
}

internal sealed class WindowsWorkerProcess(
    Process process, Stream standardInput, Stream standardOutput, StreamReader standardError) : IDisposable
{
    public Process Process { get; } = process;
    public Stream StandardInput { get; } = standardInput;
    public Stream StandardOutput { get; } = standardOutput;
    public StreamReader StandardError { get; } = standardError;

    public void Dispose()
    {
        StandardInput.Dispose();
        StandardOutput.Dispose();
        StandardError.Dispose();
        Process.Dispose();
    }
}
