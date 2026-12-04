# language: PowerShell, file: publish.ps1, target: Windows 10/11 x64
# Publish Stanza as a framework-dependent single exe (requires .NET 9 or .NET 10 Desktop Runtime)
# or self-contained (no runtime needed) with -SelfContained.
param(
    [switch]$SelfContained,
    [switch]$Run,
    [switch]$Zip
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$proj = Join-Path $root "Stanza\Stanza.csproj"
$out = Join-Path $root "publish"

if (Test-Path $out) {
    Get-ChildItem -Path $out -Force | ForEach-Object {
        try {
            Remove-Item $_.FullName -Recurse -Force -ErrorAction Stop
        }
        catch {
            Write-Warning "Could not remove stale publish item $($_.FullName): $_"
        }
    }
}

dotnet publish $proj -c Release -r win-x64 `
    --self-contained:$SelfContained `
    -p:PublishSingleFile=true `
    -p:EnableCompressionInSingleFile=$($SelfContained.IsPresent.ToString().ToLowerInvariant()) `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:DebugType=none `
    -p:DebugSymbols=false `
    -p:SatelliteResourceLanguages=en `
    -o $out

if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Write-Host ""
Write-Host "Published to: $out"
Get-ChildItem $out | Format-Table Name, Length -AutoSize

if ($Zip) {
    # Package only the single-file Stanza.exe (never stale DLLs, .pdb)
    $zipPath = Join-Path $root "publish\Stanza.zip"
    if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
    $exePath = Join-Path $out "Stanza.exe"
    if (-not (Test-Path $exePath)) {
        throw "Expected single-file executable not found: $exePath"
    }
    Compress-Archive -Path $exePath -DestinationPath $zipPath -Force
    Write-Host "Packaged to: $zipPath (single-file Stanza.exe only)"
}

if ($Run) {
    Start-Process (Join-Path $out "Stanza.exe")
}
