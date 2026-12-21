<#
.SYNOPSIS
Runs HardwareTest Windows CI suites inside the dedicated dockur/windows container VM.
#>
param(
    [Parameter(Mandatory = $true)]
    [ValidateSet(
        'windows',
        'windows-e2e',
        'windows-ui',
        'windows-authoring',
        'publish',
        'report-worker',
        'release',
        'native-windows',
        'all'
    )]
    [string]$Suite,

    [ValidateSet('all', 'build', 'library', 'workflows', 'other')]
    [string]$AuthoringGroup = 'all',

    [ValidateSet('full', 'fast')]
    [string]$Profile = 'full',

    [string]$SharePath = '\\host.lan\Data',

    [string]$WorkRoot = 'C:\hardwaretest-ci-work'
)

$ErrorActionPreference = 'Stop'

function Invoke-Checked([string]$Label, [scriptblock]$Block) {
    Write-Host "==> $Label"
    & $Block
    if ($LASTEXITCODE -ne 0) {
        throw "Step failed ($LASTEXITCODE): $Label"
    }
}

function Initialize-MsvcEnvironment {
    $vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
    if (-not (Test-Path $vswhere)) {
        throw "vswhere.exe not found; install Visual Studio Build Tools with VCTools workload."
    }
    $vsPath = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
    if (-not $vsPath) {
        throw "MSVC C++ Build Tools installation not found."
    }
    $vcvars = Join-Path $vsPath 'VC\Auxiliary\Build\vcvars64.bat'
    $envLines = cmd /c "`"$vcvars`" >nul && set"
    foreach ($line in $envLines) {
        if ($line -match '^([^=]+)=(.*)$') {
            [System.Environment]::SetEnvironmentVariable($matches[1], $matches[2], 'Process')
        }
    }
    if (-not (Get-Command cl.exe -ErrorAction SilentlyContinue)) {
        throw "MSVC cl.exe was not initialized."
    }
}

# Refresh PATH and isolate HardwareTest caches inside $WorkRoot
$env:Path = [System.Environment]::GetEnvironmentVariable('Path', 'Machine') + ';' +
            [System.Environment]::GetEnvironmentVariable('Path', 'User')
if (Test-Path 'C:\hardwaretest-dotnet\dotnet.exe') {
    $env:DOTNET_ROOT = 'C:\hardwaretest-dotnet'
    $env:DOTNET_ROOT_X64 = 'C:\hardwaretest-dotnet'
    if ($env:Path -notlike 'C:\hardwaretest-dotnet*') {
        $env:Path = "C:\hardwaretest-dotnet;$env:Path"
    }
}

$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$env:CI_RID = 'win-x64'
$env:CI = 'true'
$env:NUGET_PACKAGES = Join-Path $WorkRoot 'nuget'
$pnpmStore = Join-Path $WorkRoot 'pnpm-store'
New-Item -ItemType Directory -Force -Path $env:NUGET_PACKAGES, $pnpmStore | Out-Null

$runnerTemp = Join-Path $WorkRoot "temp-$Suite"
if (Test-Path $runnerTemp) { Remove-Item -Recurse -Force $runnerTemp }
New-Item -ItemType Directory -Force -Path $runnerTemp | Out-Null
$env:RUNNER_TEMP = $runnerTemp

$repo = Join-Path $WorkRoot 'repo'
New-Item -ItemType Directory -Force -Path $repo | Out-Null

Write-Host "==> Mirroring $SharePath -> $repo"
robocopy $SharePath $repo /MIR /NFL /NDL /NJH /NJS /NC /NS /XD bin obj artifacts .git .vs node_modules __pycache__ | Out-Null
if ($LASTEXITCODE -ge 8) {
    throw "robocopy failed with exit code $LASTEXITCODE"
}
$global:LASTEXITCODE = 0

Set-Location $repo

Invoke-Checked 'Install pinned pnpm workspace' {
    pnpm install --frozen-lockfile --store-dir $pnpmStore
}

function Invoke-NativeWindowsCheck {
    Initialize-MsvcEnvironment
    Invoke-Checked 'native/worker-supervisor Windows check' {
        python native/worker-supervisor/check_windows.py --output (Join-Path $runnerTemp 'native-windows-tests')
    }
}

function Invoke-WindowsCore {
    Invoke-Checked 'Build win-x64 with package provisioning check' {
        pnpm exec node tools/ci/main.ts build --rid win-x64
    }
    Invoke-Checked 'Windows ViewModel suite' {
        pnpm exec node tools/ci/main.ts test:vm --rid win-x64
    }
    Invoke-Checked 'Windows core host suite' {
        pnpm exec node tools/ci/main.ts test:host --rid win-x64 --host-part core
    }
    Invoke-Checked 'Windows architecture suite' {
        pnpm exec node tools/ci/main.ts test:arch --rid win-x64
    }
    Invoke-NativeWindowsCheck
}

function Invoke-WindowsE2e {
    Invoke-Checked 'Build HardwareTest.E2E.Tests (win-x64)' {
        dotnet build tests/HardwareTest.E2E.Tests/HardwareTest.E2E.Tests.csproj -c Release -r win-x64
    }
    Invoke-Checked 'Run HardwareTest.E2E.Tests (win-x64)' {
        pnpm exec node tools/ci/main.ts test:e2e --rid win-x64
    }
}

function Invoke-WindowsUi {
    Invoke-Checked 'Build HardwareTest.Authoring.UI.Tests (win-x64)' {
        dotnet build tests/HardwareTest.Authoring.UI.Tests/HardwareTest.Authoring.UI.Tests.csproj -c Release -r win-x64
    }
    Invoke-Checked 'Run HardwareTest.Authoring.UI.Tests (win-x64)' {
        pnpm exec node tools/ci/main.ts test:authoring-ui --rid win-x64
    }
}

function Invoke-WindowsAuthoring {
    $groups = if ($AuthoringGroup -eq 'all') { @('build', 'library', 'workflows', 'other') } else { @($AuthoringGroup) }
    foreach ($group in $groups) {
        Invoke-Checked "Build Authoring host part: $group" {
            pnpm exec node tools/ci/main.ts build --rid win-x64 --skip-provisioning-check --host-part $group
        }
        Invoke-Checked "Test Authoring host part: $group" {
            pnpm exec node tools/ci/main.ts test:host --rid win-x64 --host-part $group
        }
    }
}

function Invoke-Publish {
    Invoke-Checked 'Publish win-x64' {
        pnpm exec node tools/ci/main.ts publish --rid win-x64
    }
    Invoke-Checked 'Verify published win-x64' {
        pnpm exec node tools/ci/main.ts verify --rid win-x64
    }
}

function Invoke-ReportWorker {
    Invoke-Checked 'Build report-worker test assemblies (win-x64)' {
        dotnet build tests/HardwareTest.Tests/HardwareTest.Tests.csproj -c Release -r win-x64
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
        dotnet build tests/HardwareTest.ViewModels.Tests/HardwareTest.ViewModels.Tests.csproj -c Release -r win-x64
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
        dotnet build tests/HardwareTest.Architecture.Tests/HardwareTest.Architecture.Tests.csproj -c Release -r win-x64
    }
    Invoke-Checked 'Verify PDF report worker (win-x64)' {
        pnpm exec node tools/ci/release.ts verify-pdf-worker win-x64
    }
    $results = Join-Path $runnerTemp 'report-worker-results'
    New-Item -ItemType Directory -Force -Path $results | Out-Null
    Invoke-Checked 'Report worker Tests (win-x64)' {
        dotnet test tests/HardwareTest.Tests/HardwareTest.Tests.csproj -c Release -r win-x64 --no-build --no-restore `
            --filter 'FullyQualifiedName~ReportWorker|FullyQualifiedName~AdvancedProcedure' `
            --logger 'trx;LogFileName=HardwareTest.Tests.trx' --results-directory $results
    }
    Invoke-Checked 'Report worker ViewModels.Tests (win-x64)' {
        dotnet test tests/HardwareTest.ViewModels.Tests/HardwareTest.ViewModels.Tests.csproj -c Release -r win-x64 --no-build --no-restore `
            --filter 'FullyQualifiedName~ReportActionTests|FullyQualifiedName~ReportPrintCancellationTests|FullyQualifiedName~PdfPrintRendererTests|FullyQualifiedName~WindowsReportPrintingTests|FullyQualifiedName~PdfViewerLauncherTests|FullyQualifiedName~LpReportPrintServiceTests' `
            --logger 'trx;LogFileName=HardwareTest.ViewModels.Tests.trx' --results-directory $results
    }
    Invoke-Checked 'Report worker Architecture.Tests (win-x64)' {
        dotnet test tests/HardwareTest.Architecture.Tests/HardwareTest.Architecture.Tests.csproj -c Release -r win-x64 --no-build --no-restore `
            --logger 'trx;LogFileName=HardwareTest.Architecture.Tests.trx' --results-directory $results
    }
}

function Invoke-Release {
    Invoke-Checked 'Publish win-x64' {
        pnpm exec node tools/ci/main.ts publish --rid win-x64
    }
    Invoke-Checked 'Bundle and verify win-x64 release archive' {
        pnpm exec node tools/ci/release.ts bundle win-x64 (Join-Path $runnerTemp 'release-native') ''
    }
}

switch ($Suite) {
    'windows' { Invoke-WindowsCore }
    'windows-e2e' { Invoke-WindowsE2e }
    'windows-ui' { Invoke-WindowsUi }
    'windows-authoring' { Invoke-WindowsAuthoring }
    'publish' { Invoke-Publish }
    'report-worker' { Invoke-ReportWorker }
    'release' { Invoke-Release }
    'native-windows' { Invoke-NativeWindowsCheck }
    'all' {
        Invoke-WindowsCore
        Invoke-WindowsE2e
        Invoke-WindowsUi
        Invoke-WindowsAuthoring
        Invoke-Publish
        Invoke-ReportWorker
    }
}

Write-Host "PASS HardwareTest Windows local CI suite: $Suite"
