# Builds a self-contained Keywright.exe (no .NET install needed) and zips it into windows\dist.
param([string]$Configuration = "Release")
$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot
dotnet test tests\Keywright.Core.Tests -c $Configuration
if ($LASTEXITCODE) { exit $LASTEXITCODE }
$out = "dist\Keywright"
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
dotnet publish src\Keywright -c $Configuration -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -o $out
if ($LASTEXITCODE) { exit $LASTEXITCODE }
Copy-Item README.md, ..\LICENSE $out
$version = (Get-Item "$out\Keywright.exe").VersionInfo.ProductVersion -replace '\+.*', ''
$zip = "dist\Keywright-$version-windows-x64.zip"
if (Test-Path $zip) { Remove-Item $zip }
Compress-Archive -Path "$out\*" -DestinationPath $zip
Write-Host "Built $zip"
