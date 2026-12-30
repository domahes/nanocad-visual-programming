#requires -Version 7.3
# SDK build for standalone managed projects. Graph.NanoCad and Graph.NanoCad.Bim are intentionally
# excluded from the solution Build.0 list: build the host projects explicitly with proprietary SDK.
param([string] $OutDir = 'artifacts/sdk', [switch] $DebugBuild)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$output = [IO.Path]::GetFullPath($OutDir, $root)
[void][IO.Directory]::CreateDirectory($output)
$configuration = if ($DebugBuild) { 'Debug' } else { 'Release' }
& dotnet build (Join-Path $root 'NanoCadVisualProgramming.sln') -c $configuration --nologo -m:1 -nr:false '-p:UseSharedCompilation=false' "-p:OutDir=$output$([IO.Path]::DirectorySeparatorChar)"
if ($LASTEXITCODE -ne 0) { throw 'Managed SDK build failed.' }
$required = 'Graph.Core.dll', 'Graph.Editing.dll', 'Graph.CadBridge.dll', 'Graph.Cli.dll', 'Graph.Mcp.Server.dll', 'Graph.Editor.Wpf.dll', 'Graph.Geometry.Basic.dll', 'Graph.Geometry.Occt.dll', 'Graph.Geometry.Worker.dll', 'Graph.Geometry.Worker.runtimeconfig.json', 'Graph.Tests.dll', 'Graph.CadBridge.Tests.dll', 'Graph.Cli.Tests.dll', 'Graph.Editing.Tests.dll', 'Graph.Editor.Wpf.Tests.dll', 'Graph.Mcp.Server.Tests.dll', 'Graph.Session.Tests.dll', 'Graph.Extensions.Tests.dll', 'Graph.3dBim.Tests.dll', 'Graph.Reliability.Tests.dll', 'Graph.Release.Tests.dll', 'Graph.Geometry.Tests.dll', 'Graph.Preview.Tests.dll', 'SampleNodeLibrary.dll'
foreach ($file in $required) {
    if (!(Test-Path -LiteralPath (Join-Path $output $file) -PathType Leaf)) { throw "SDK build omitted required output: $file" }
}
$ext = Join-Path $output 'extensions'
[void][IO.Directory]::CreateDirectory($ext)
Copy-Item -LiteralPath (Join-Path $output 'SampleNodeLibrary.dll') -Destination (Join-Path $ext 'SampleNodeLibrary.dll')
$hash = (Get-FileHash -LiteralPath (Join-Path $ext 'SampleNodeLibrary.dll') -Algorithm SHA256).Hash.ToLowerInvariant()
[ordered]@{
    schemaVersion = 1; id = 'nvp.sample.library'; name = 'Sample Node Library'; version = '1.0.0'; contractVersion = 1;
    entryAssembly = 'SampleNodeLibrary.dll'; sha256 = $hash; description = 'Пример доверенного внешнего пакета узлов NVP';
    author = 'NVP'; dependencies = [ordered]@{ 'nvp.core' = '>=1.0.0' }
} | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $ext 'nvp-package.json') -Encoding utf8
Write-Host "Verified managed SDK build outputs: $output"
