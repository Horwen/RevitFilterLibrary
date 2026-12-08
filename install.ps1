$ErrorActionPreference = 'Stop'
$dll = Join-Path $PSScriptRoot 'RevitFilterLibrary.dll'
if (-not (Test-Path -LiteralPath $dll)) { $dll = Join-Path $PSScriptRoot 'dist\RevitFilterLibrary.dll' }
if (-not (Test-Path -LiteralPath $dll)) { throw 'Build the plugin first using build.ps1.' }
$install = Join-Path $env:APPDATA 'Autodesk\Revit\Addins\2024\RevitFilterLibrary'
New-Item -ItemType Directory -Force -Path $install | Out-Null
Copy-Item -LiteralPath $dll -Destination (Join-Path $install 'RevitFilterLibrary.dll') -Force
$assembly = [System.Security.SecurityElement]::Escape((Join-Path $install 'RevitFilterLibrary.dll'))
$manifest = @"
<?xml version="1.0" encoding="utf-8"?>
<RevitAddIns>
  <AddIn Type="Application">
    <Name>Revit Filter Library</Name>
    <Assembly>$assembly</Assembly>
    <AddInId>104DA7CF-5D66-4CB7-AEB7-51A2C585D439</AddInId>
    <FullClassName>RevitFilterLibrary.App</FullClassName>
    <VendorId>RFLB</VendorId>
    <VendorDescription>Local Revit filter library</VendorDescription>
  </AddIn>
</RevitAddIns>
"@
$manifestPath = Join-Path (Split-Path $install) 'RevitFilterLibrary.addin'
[System.IO.File]::WriteAllText($manifestPath, $manifest, (New-Object System.Text.UTF8Encoding($false)))
Write-Output "Installed. Restart Revit 2024. Manifest: $manifestPath"
