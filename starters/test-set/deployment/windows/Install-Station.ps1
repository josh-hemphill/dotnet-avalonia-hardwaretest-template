param([Parameter(Mandatory)][string]$Destination)
$ErrorActionPreference = 'Stop'
$payload = Join-Path $PSScriptRoot 'payload'
$deploy = Join-Path $payload 'app/tooling/deploy/HardwareTest.Deploy.exe'
& $deploy install $payload $Destination
if ($LASTEXITCODE -ne 0) { throw "Station installation failed ($LASTEXITCODE)." }
