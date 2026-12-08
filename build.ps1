$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$revit = 'C:\Program Files\Autodesk\Revit 2024'
$compiler = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$output = Join-Path $root 'dist'
New-Item -ItemType Directory -Force -Path $output | Out-Null
$sources = @(Get-ChildItem -LiteralPath (Join-Path $root 'FilterLibrary') -Filter '*.cs' | ForEach-Object FullName)
$wpf = Join-Path (Split-Path -Parent $compiler) 'WPF'
$iconResources = @(
    "/resource:$root\FilterLibrary\Icons\Library.ico,RevitFilterLibrary.Icons.Library.ico"
    "/resource:$root\FilterLibrary\Icons\Generate.ico,RevitFilterLibrary.Icons.Generate.ico"
)
& $compiler /nologo /target:library /platform:x64 /optimize+ /codepage:65001 "/out:$output\RevitFilterLibrary.dll" "/reference:$revit\RevitAPI.dll" "/reference:$revit\RevitAPIUI.dll" "/reference:$wpf\PresentationCore.dll" "/reference:$wpf\WindowsBase.dll" /reference:System.Xaml.dll /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:System.Core.dll /reference:System.Xml.Linq.dll /reference:System.IO.Compression.dll @iconResources @sources
if ($LASTEXITCODE -ne 0) { throw 'Compilation failed.' }
Copy-Item -LiteralPath (Join-Path $root 'install.ps1') -Destination $output -Force
Copy-Item -LiteralPath (Join-Path $root 'install.cmd') -Destination $output -Force
Copy-Item -LiteralPath (Join-Path $root 'README.md') -Destination $output -Force
Copy-Item -LiteralPath (Join-Path $root 'LICENSE') -Destination $output -Force
Write-Output "Built: $output\RevitFilterLibrary.dll"
