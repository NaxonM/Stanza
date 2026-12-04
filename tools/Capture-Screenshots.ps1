# language: PowerShell, file: tools/Capture-Screenshots.ps1, target: Windows 10/11 x64
# Builds and runs tools/ScreenshotHarness to regenerate UI screenshots in assets/screenshots/.
param(
    [string]$OutDir = ""
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$proj = Join-Path $root "tools\ScreenshotHarness\ScreenshotHarness.csproj"
if ([string]::IsNullOrWhiteSpace($OutDir)) {
    $OutDir = Join-Path $root "assets\screenshots"
}

dotnet run --project $proj -c Release -- $OutDir
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host ""
Write-Host "Generated screenshots in: $OutDir"
Get-ChildItem $OutDir -Filter "*.png" | Format-Table Name, Length -AutoSize
