<#
.SYNOPSIS
  Builds the MidiControl installer: artifacts\MidiControl-<version>-x64.msi
.DESCRIPTION
  Publishes the app self-contained for win-x64 (the .NET runtime is included, so the target PC needs nothing
  else), then packs it into a per-user MSI with WiX (restored from NuGet as WixToolset.Sdk; nothing to install).
  The version comes from <Version> in src\MidiControl.App\MidiControl.App.csproj.
#>
param(
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$app = Join-Path $root 'src\MidiControl.App\MidiControl.App.csproj'
$artifacts = Join-Path $root 'artifacts'
$publish = Join-Path $artifacts 'publish'

$version = (dotnet msbuild $app -getProperty:Version).Trim()
if ($LASTEXITCODE -ne 0 -or -not $version) { throw 'Could not read the app version' }
Write-Host "MidiControl $version" -ForegroundColor Cyan

if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }
dotnet publish $app -c $Configuration -r win-x64 --self-contained `
    -p:SatelliteResourceLanguages=en -p:DebugType=none -o $publish
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed' }

dotnet build (Join-Path $PSScriptRoot 'MidiControl.Installer.wixproj') -c $Configuration `
    -p:ProductVersion=$version -p:AppPublishDir=$publish -o $artifacts
if ($LASTEXITCODE -ne 0) { throw 'Building the MSI failed' }

$msi = Join-Path $artifacts "MidiControl-$version-x64.msi"
Write-Host "Built $msi ($([math]::Round((Get-Item $msi).Length / 1MB, 1)) MB)" -ForegroundColor Green
