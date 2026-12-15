#Requires -Version 5.1
#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Scenario,
    [Parameter(Mandatory)][string]$BuildCommit,
    [string]$Configuration = '',
    [string]$OutputRoot = (Join-Path $env:TEMP 'NetBannerNG-Rendering')
)

$ErrorActionPreference = 'Stop'
$session = 'NetBannerNGRendering-' + [guid]::NewGuid().ToString('N')
$directory = Join-Path $OutputRoot $session
New-Item -ItemType Directory -Path $directory -Force | Out-Null
$etl = Join-Path $directory 'rendering.etl'
$metadata = [ordered]@{
    Scenario = $Scenario
    BuildCommit = $BuildCommit
    Configuration = $Configuration
    WindowsVersion = [Environment]::OSVersion.Version.ToString()
    StartUtc = [DateTime]::UtcNow.ToString('o')
    EndUtc = $null
    CaptureCompleted = $false
}
$metadata | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $directory 'metadata.json') -Encoding UTF8

& logman.exe start $session -p '{BDBD6677-5E50-4E32-9B40-953AA4F4F27B}' 0xFFFFFFFFFFFFFFFF 0x5 -o $etl -ets
if ($LASTEXITCODE -ne 0) { throw "ETW start failed: $LASTEXITCODE" }
try {
    Write-Host "Trace active. Perform the selected scenario. For startup, restart the service separately."
    Read-Host 'Press Enter after completing the scenario' | Out-Null
} finally {
    & logman.exe stop $session -ets
    $stopCode = $LASTEXITCODE
    $metadata.EndUtc = [DateTime]::UtcNow.ToString('o')
    $metadata.CaptureCompleted = ($stopCode -eq 0 -and (Test-Path -LiteralPath $etl -PathType Leaf))
    $metadata | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $directory 'metadata.json') -Encoding UTF8
    if (-not $metadata.CaptureCompleted) { throw "ETW stop failed or ETL missing; exit code $stopCode; session $session" }
}
Write-Host "Capture: $directory"
