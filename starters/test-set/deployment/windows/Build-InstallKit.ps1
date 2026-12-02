param([Parameter(Mandatory)][string]$Payload, [Parameter(Mandatory)][string]$Artifact)
$ErrorActionPreference = 'Stop'
$work = Join-Path ([IO.Path]::GetTempPath()) ([Guid]::NewGuid().ToString('N'))
try {
    New-Item -Path $work -ItemType Directory | Out-Null
    Copy-Item -LiteralPath $Payload -Destination (Join-Path $work 'payload') -Recurse
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Install-Station.ps1') -Destination $work
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::CreateFromDirectory($work, $Artifact)
} finally {
    if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force }
}
