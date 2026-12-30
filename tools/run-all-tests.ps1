#requires -Version 7.3
param([string] $BuildDir = 'artifacts/local', [string] $LogDir)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$repo = Split-Path -Parent $PSScriptRoot
$build = (Resolve-Path -LiteralPath ([IO.Path]::GetFullPath($BuildDir, $repo))).Path
if ($LogDir) {
    $LogDir = [IO.Path]::GetFullPath($LogDir, $repo)
    [void][IO.Directory]::CreateDirectory($LogDir)
}

$suites = @(
    'Graph.Tests', 'Graph.CadBridge.Tests', 'Graph.Cli.Tests',
    'Graph.Editing.Tests', 'Graph.Editor.Wpf.Tests', 'Graph.Mcp.Server.Tests',
    'Graph.Session.Tests', 'Graph.Extensions.Tests', 'Graph.3dBim.Tests',
    'Graph.Reliability.Tests', 'Graph.Release.Tests', 'Graph.Geometry.Tests', 'Graph.Preview.Tests'
)
$results = @(Push-Location -LiteralPath $repo
    try {
        foreach ($suite in $suites) {
            $dll = Join-Path $build "$suite.dll"
            Write-Host "Running $suite"
            if (-not (Test-Path -LiteralPath $dll -PathType Leaf)) {
                Write-Host "Missing test assembly: $dll"
                [pscustomobject]@{ Suite = $suite; Passed = $false; Checks = 0 }
                continue
            }
            $log = @(dotnet $dll 2>&1 | ForEach-Object { "$_" })
            $passed = $LASTEXITCODE -eq 0
            $checks = @($log | Where-Object { $_ -match '^(OK|PASS)\s' }).Count
            if ($LogDir) { [IO.File]::WriteAllLines((Join-Path $LogDir "$suite.log"), [string[]]$log) }
            $log | ForEach-Object { Write-Host $_ }
            [pscustomobject]@{ Suite = $suite; Passed = $passed; Checks = $checks }
        }
    } finally {
        Pop-Location
    }
)
$results | Format-Table -AutoSize | Out-Host
if ($LogDir) { $results | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $LogDir 'summary.json') -Encoding utf8 }
$failed = @($results | Where-Object { -not $_.Passed }).Count
$total = ($results | Measure-Object -Property Checks -Sum).Sum
Write-Host "$($suites.Count - $failed)/$($suites.Count) suites passed. $total successful checks reported."
if ($failed) { throw "$failed test suite(s) failed or were missing." }
