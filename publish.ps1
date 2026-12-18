# UiTreeMonitor standalone exe packaging script
# Outputs:
#   dist\publish\            raw publish directory
#   dist\UiTreeMonitor.exe   self-contained single-file (no .NET runtime needed on target)
#   dist\UiTreeMonitor_<runtime>_<timestamp>.zip  distribution archive
# Usage: powershell -ExecutionPolicy Bypass -File publish.ps1  (or double-click publish.cmd)
param(
    [string]$Runtime = 'win-x64'
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location $root

# ---- 1) Find dotnet with SDK (PATH may have only runtime) ----
$dotnet = $null
$candidates = @()
$cmd = Get-Command dotnet -ErrorAction SilentlyContinue
if ($cmd) { $candidates += $cmd.Source }
$candidates += 'D:\dotnet\dotnet.exe'
$candidates += "$env:ProgramFiles\dotnet\dotnet.exe"
foreach ($c in ($candidates | Where-Object { $_ -and (Test-Path $_) } | Select-Object -Unique)) {
    $sdks = & $c --list-sdks 2>$null
    if ($LASTEXITCODE -eq 0 -and $sdks) { $dotnet = $c; break }
}
if (-not $dotnet) {
    Write-Host 'ERROR: .NET SDK not found (dotnet --list-sdks empty). Install .NET 8 SDK.' -ForegroundColor Red
    exit 1
}
Write-Host "Using SDK: $dotnet"

# ---- 2) Stop running instances (prevent file lock) ----
Get-Process -Name 'UiTreeMonitor.App', 'UiTreeMonitor' -ErrorAction SilentlyContinue |
    Stop-Process -Force -ErrorAction SilentlyContinue

# ---- 3) Publish: Release + self-contained + single-file + compress + embed native libs ----
$pubDir = Join-Path $root 'dist\publish'
if (Test-Path $pubDir) { Remove-Item $pubDir -Recurse -Force }
Write-Host "Publishing ($Runtime, self-contained single-file)..."
& $dotnet publish (Join-Path $root 'src\UiTreeMonitor.App\UiTreeMonitor.App.csproj') `
    -c Release -r $Runtime --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=none `
    -o $pubDir
if ($LASTEXITCODE -ne 0) { Write-Host 'Publish failed.' -ForegroundColor Red; exit 1 }

# ---- 4) Organize artifacts: exe to dist root + zip ----
$srcExe = Join-Path $pubDir 'UiTreeMonitor.App.exe'
if (-not (Test-Path $srcExe)) { Write-Host "ERROR: not found $srcExe" -ForegroundColor Red; exit 1 }
$finalExe = Join-Path $root 'dist\UiTreeMonitor.exe'
Copy-Item $srcExe $finalExe -Force
$zip = Join-Path $root ('dist\UiTreeMonitor_{0}_{1:yyyyMMdd_HHmm}.zip' -f $Runtime, (Get-Date))
Compress-Archive -Path $finalExe -DestinationPath $zip -Force

Write-Host ''
Write-Host 'Package done:' -ForegroundColor Green
Write-Host ('  Single exe : {0} ({1} MB)' -f $finalExe, [math]::Round((Get-Item $finalExe).Length / 1MB, 1))
Write-Host ('  Dist zip   : {0}' -f $zip)
Write-Host 'Target machine needs no .NET runtime. Double-click exe to run.'
