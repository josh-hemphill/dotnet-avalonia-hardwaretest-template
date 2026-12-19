# Run as the installer on the protected application directory after each installation or update.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$ApplicationDirectory)
$ErrorActionPreference = 'Stop'
$root = Join-Path $ApplicationDirectory 'report-worker/win-x64'
foreach ($part in @($ApplicationDirectory, (Join-Path $ApplicationDirectory 'report-worker'), $root)) {
    $item = Get-Item -LiteralPath $part -Force
    if (!$item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Expected a protected local runtime directory."
    }
}
if (!(Test-Path -LiteralPath (Join-Path $root 'HardwareTest.Report.Worker.exe') -PathType Leaf)) {
    throw 'Missing report worker executable.'
}
if (Get-ChildItem -LiteralPath $root -Force -Recurse -Attributes ReparsePoint) {
    throw 'Linked runtime entries are unsupported.'
}
if (-not ('ReportWorkerIdentity' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Security.Principal;
public static class ReportWorkerIdentity {
    [DllImport("userenv.dll", CharSet=CharSet.Unicode, ExactSpelling=true)]
    static extern int DeriveAppContainerSidFromAppContainerName(string name, out IntPtr sid);
    [DllImport("advapi32.dll")]
    static extern IntPtr FreeSid(IntPtr sid);
    public static string Get() {
        IntPtr sid;
        Marshal.ThrowExceptionForHR(DeriveAppContainerSidFromAppContainerName("HardwareTest.ReportWorker", out sid));
        try { return new SecurityIdentifier(sid).Value; }
        finally { FreeSid(sid); }
    }
}
'@
}
$sid = [ReportWorkerIdentity]::Get()
& "$env:SystemRoot\System32\icacls.exe" $root /grant:r "*${sid}:(OI)(CI)(RX)"
if ($LASTEXITCODE -ne 0) { throw 'Could not provision report worker read and execute permissions.' }
