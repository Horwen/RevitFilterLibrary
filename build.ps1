param(
    [ValidatePattern('^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$')]
    [string]$Version = '1.0.0'
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$revit = 'C:\Program Files\Autodesk\Revit 2024'
$compiler = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$output = Join-Path $root 'dist'
New-Item -ItemType Directory -Force -Path $output | Out-Null
$sources = @(Get-ChildItem -LiteralPath (Join-Path $root 'FilterLibrary') -Filter '*.cs' | ForEach-Object FullName)
$wpf = Join-Path (Split-Path -Parent $compiler) 'WPF'
$updater = Join-Path $output 'RevitFilterLibrary.Updater.exe'
$updaterSource = Join-Path $root 'Updater\Program.cs'
& $compiler /nologo /target:winexe /platform:x64 /optimize+ /codepage:65001 "/out:$updater" /reference:System.Core.dll /reference:System.Net.Http.dll /reference:System.Web.Extensions.dll /reference:System.IO.Compression.dll $updaterSource
if ($LASTEXITCODE -ne 0) { throw 'Updater compilation failed.' }

$iconResources = @(
    "/resource:$root\FilterLibrary\Icons\Library.ico,RevitFilterLibrary.Icons.Library.ico"
    "/resource:$root\FilterLibrary\Icons\Generate.ico,RevitFilterLibrary.Icons.Generate.ico"
)
$versionSource = Join-Path $output 'PluginVersion.cs'
try {
    [IO.File]::WriteAllText($versionSource, "[assembly: System.Reflection.AssemblyVersion(`"$Version.0`")]" + [Environment]::NewLine +
        "[assembly: System.Reflection.AssemblyFileVersion(`"$Version.0`")]")
    & $compiler /nologo /target:library /platform:x64 /optimize+ /codepage:65001 "/out:$output\RevitFilterLibrary.dll" "/reference:$revit\RevitAPI.dll" "/reference:$revit\RevitAPIUI.dll" "/reference:$wpf\PresentationCore.dll" "/reference:$wpf\WindowsBase.dll" /reference:System.Xaml.dll /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:System.Core.dll /reference:System.Xml.Linq.dll /reference:System.IO.Compression.dll "/resource:$updater,RevitFilterLibrary.Updater.exe" @iconResources @sources $versionSource
    if ($LASTEXITCODE -ne 0) { throw 'Compilation failed.' }
} finally {
    Remove-Item -LiteralPath $versionSource, $updater -ErrorAction SilentlyContinue
}
Copy-Item -LiteralPath (Join-Path $root 'install.ps1') -Destination $output -Force
Copy-Item -LiteralPath (Join-Path $root 'install.cmd') -Destination $output -Force
Copy-Item -LiteralPath (Join-Path $root 'README.md') -Destination $output -Force
Copy-Item -LiteralPath (Join-Path $root 'LICENSE') -Destination $output -Force
$files = @('install.cmd', 'install.ps1', 'README.md', 'LICENSE', 'RevitFilterLibrary.dll')
Compress-Archive -LiteralPath ($files | ForEach-Object { Join-Path $output $_ }) -DestinationPath (Join-Path $output 'RevitFilterLibrary-2024.zip') -Force
Write-Output "Built: $output\RevitFilterLibrary.dll"
