#requires -Version 7.3
param(
    [string] $SourceDir = 'artifacts/v2.0',
    [string] $TargetDir = (Join-Path $env:ProgramData 'Nanosoft\nanoCAD x64 26.0\ApplicationPlugins'),
    [switch] $Uninstall
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$bundleName = 'NanoCadVisualProgramming.bundle'
$bundleDst = Join-Path $TargetDir $bundleName

if ($Uninstall) {
    if (Test-Path -LiteralPath $bundleDst) {
        Remove-Item -LiteralPath $bundleDst -Recurse -Force
        Write-Host "Removed bundle: $bundleDst"
    } else {
        Write-Host "Bundle not installed at: $bundleDst"
    }
    return
}

$src = if ([IO.Path]::IsPathRooted($SourceDir)) { $SourceDir } else { Join-Path $repo $SourceDir }
$templateXml = Join-Path $repo "bundle\$bundleName\PackageContents.xml"
if (-not (Test-Path -LiteralPath $templateXml)) { throw "Missing template: $templateXml" }
if (-not (Test-Path -LiteralPath (Join-Path $src 'Graph.NanoCad.dll'))) { throw "Missing Graph.NanoCad.dll in $src" }

$contents = Join-Path $bundleDst 'Contents'
if (Test-Path -LiteralPath $bundleDst) { Remove-Item -LiteralPath $bundleDst -Recurse -Force }
[void][IO.Directory]::CreateDirectory($contents)
Copy-Item -LiteralPath $templateXml -Destination (Join-Path $bundleDst 'PackageContents.xml') -Force

$files = @(
    'Graph.NanoCad.dll', 'Graph.NanoCad.Bim.dll',
    'Graph.Core.dll', 'Graph.Editing.dll', 'Graph.CadBridge.dll',
    'Graph.Editor.Wpf.dll', 'Graph.Editor.Wpf.runtimeconfig.json',
    'Graph.Cli.dll', 'Graph.Cli.runtimeconfig.json'
)
foreach ($f in $files) {
    $fp = Join-Path $src $f
    if (Test-Path -LiteralPath $fp) {
        Copy-Item -LiteralPath $fp -Destination (Join-Path $contents $f) -Force
    }
}
$extSrc = Join-Path $src 'extensions'
if (Test-Path -LiteralPath $extSrc) {
    Copy-Item -LiteralPath $extSrc -Destination (Join-Path $contents 'extensions') -Recurse -Force
}

Write-Host "Installed NVP bundle: $bundleDst"
