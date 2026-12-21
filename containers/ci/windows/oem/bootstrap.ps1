# First-boot provisioning script for the dedicated HardwareTest ghcr.io/dockur/windows local CI VM.
# Executed automatically by install.bat (mounted at /oem -> C:\OEM).
$ErrorActionPreference = 'Stop'

function Write-Step([string]$Message) {
    Write-Host "==> $Message"
}

Write-Step "Enabling OpenSSH Server"
Add-WindowsCapability -Online -Name OpenSSH.Server~~~~0.0.1.0 | Out-Null
Start-Service sshd
Set-Service -Name sshd -StartupType Automatic
if (-not (Get-NetFirewallRule -Name 'OpenSSH-Server-In-TCP' -ErrorAction SilentlyContinue)) {
    New-NetFirewallRule -Name 'OpenSSH-Server-In-TCP' -DisplayName 'OpenSSH Server (sshd)' `
        -Enabled True -Direction Inbound -Protocol TCP -Action Allow -LocalPort 22 | Out-Null
}

$authorizedKeys = Join-Path $PSScriptRoot 'authorized_keys'
if (Test-Path $authorizedKeys) {
    Write-Step "Installing SSH authorized_keys for Administrators"
    $sshDir = 'C:\ProgramData\ssh'
    New-Item -ItemType Directory -Force -Path $sshDir | Out-Null
    $target = Join-Path $sshDir 'administrators_authorized_keys'
    Copy-Item -Force $authorizedKeys $target
    icacls $target /inheritance:r /grant "Administrators:F" /grant "SYSTEM:F" | Out-Null
}

Write-Step "Installing CI toolchains via winget"
$packages = @(
    'Git.Git',
    'Microsoft.PowerShell',
    'Python.Python.3.12',
    'OpenJS.NodeJS',
    'Microsoft.VisualStudio.2022.BuildTools'
)
foreach ($id in $packages) {
    Write-Host "Installing $id..."
    if ($id -eq 'Microsoft.VisualStudio.2022.BuildTools') {
        winget install --id $id --exact --silent --accept-package-agreements --accept-source-agreements `
            --override "--quiet --wait --norestart --add Microsoft.VisualStudio.Workload.VCTools --includeRecommended"
    } else {
        winget install --id $id --exact --silent --accept-package-agreements --accept-source-agreements
    }
}

# Refresh PATH for newly installed tools
$env:Path = [System.Environment]::GetEnvironmentVariable('Path', 'Machine') + ';' +
            [System.Environment]::GetEnvironmentVariable('Path', 'User')

# Install the exact .NET SDK version pinned in global.json (default 10.0.302)
$dotnetVersion = '10.0.302'
$globalJson = '\\host.lan\Data\global.json'
if (Test-Path $globalJson) {
    try {
        $parsed = Get-Content -LiteralPath $globalJson -Raw | ConvertFrom-Json
        if ($parsed.sdk.version) { $dotnetVersion = [string]$parsed.sdk.version }
    } catch {
        Write-Warning "Could not read $globalJson; falling back to .NET SDK $dotnetVersion"
    }
}

Write-Step "Installing pinned .NET SDK $dotnetVersion"
$dotnetDir = 'C:\hardwaretest-dotnet'
$installer = Join-Path $env:TEMP 'dotnet-install.ps1'
Invoke-WebRequest -UseBasicParsing -Uri 'https://dot.net/v1/dotnet-install.ps1' -OutFile $installer
& $installer -Version $dotnetVersion -InstallDir $dotnetDir -Architecture x64 -NoPath
$machinePath = [System.Environment]::GetEnvironmentVariable('Path', 'Machine')
if ($machinePath -notlike "*$dotnetDir*") {
    [System.Environment]::SetEnvironmentVariable('Path', "$dotnetDir;$machinePath", 'Machine')
}
[System.Environment]::SetEnvironmentVariable('DOTNET_ROOT', $dotnetDir, 'Machine')
[System.Environment]::SetEnvironmentVariable('DOTNET_ROOT_X64', $dotnetDir, 'Machine')

# Install pnpm matching package.json (fallback to latest 10.x)
$pnpmSpec = 'pnpm'
$packageJson = '\\host.lan\Data\package.json'
if (Test-Path $packageJson) {
    try {
        $pkg = Get-Content -LiteralPath $packageJson -Raw | ConvertFrom-Json
        if ($pkg.packageManager) { $pnpmSpec = [string]$pkg.packageManager }
    } catch {
        Write-Warning "Could not read $packageJson; installing default pnpm"
    }
}

Write-Step "Installing $pnpmSpec"
$env:Path = [System.Environment]::GetEnvironmentVariable('Path', 'Machine') + ';' +
            [System.Environment]::GetEnvironmentVariable('Path', 'User')
npm install --global $pnpmSpec

Write-Step "Configuring Git safe.directory"
git config --system safe.directory '*'

Write-Step "Setting PowerShell as default OpenSSH shell"
$pwshCmd = Get-Command pwsh.exe -ErrorAction SilentlyContinue
$pwsh = if ($pwshCmd) { $pwshCmd.Source } else { 'C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe' }
New-ItemProperty -Path 'HKLM:\SOFTWARE\OpenSSH' -Name DefaultShell -Value $pwsh -PropertyType String -Force | Out-Null
Restart-Service sshd

Set-Content -Path 'C:\hardwaretest-ci-bootstrap-complete.txt' -Value (Get-Date -Format 'o')
Write-Step "HardwareTest Windows local CI bootstrap complete"
