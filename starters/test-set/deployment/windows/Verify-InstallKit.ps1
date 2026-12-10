param([Parameter(Mandatory)][string]$Artifact, [string]$Evidence)
$ErrorActionPreference = 'Stop'
$work = Join-Path ([IO.Path]::GetTempPath()) ([Guid]::NewGuid().ToString('N'))
try {
    New-Item -Path $work -ItemType Directory | Out-Null
    $kit = Join-Path $work 'kit'
    Expand-Archive -LiteralPath $Artifact -DestinationPath $kit
    $station = Join-Path $work 'station'
    & (Join-Path $kit 'Install-Station.ps1') -Destination $station
    $deploy = Join-Path $station 'app/tooling/deploy/HardwareTest.Deploy.exe'
    if (!$Evidence) { $Evidence = Join-Path $work 'evidence' }
    & $deploy smoke $station $Evidence
    if ($LASTEXITCODE -ne 0) { throw "Installed station smoke test failed ($LASTEXITCODE)." }
} finally {
    if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force }
}
