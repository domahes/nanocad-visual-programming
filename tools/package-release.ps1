#requires -Version 7.3
param(
    [Parameter(Mandatory)] [string] $SdkZip,
    [string] $ReleaseRoot = 'artifacts/release',
    [switch] $Zip,
    [DateTimeOffset] $BuildDateUtc = [DateTimeOffset]::UtcNow
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$repo = Split-Path -Parent $PSScriptRoot
$sdk = (Resolve-Path -LiteralPath $SdkZip).Path
$releaseDir = [IO.Path]::GetFullPath($ReleaseRoot, $repo)
$props = [xml][IO.File]::ReadAllText((Join-Path $repo 'Directory.Build.props'))
$version = [string]$props.Project.PropertyGroup.Version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Invalid Version in Directory.Build.props' }
$name = "nvp-$version-win-x64"
$destination = Join-Path $releaseDir $name
$zipDestination = "$destination.zip"
if ((Test-Path -LiteralPath $destination) -or ($Zip -and (Test-Path -LiteralPath $zipDestination))) {
    throw "Release already exists at $destination. Choose another -ReleaseRoot."
}

$run = Join-Path (Join-Path $repo 'artifacts/release-work') ([Guid]::NewGuid().ToString('N'))
$build = Join-Path $run 'build'
$logs = Join-Path $run 'logs'
$stage = Join-Path $releaseDir ".$name-$([Guid]::NewGuid().ToString('N')).staging"
[void][IO.Directory]::CreateDirectory($run)
Write-Host "Release build and test logs: $run"
& (Join-Path $PSScriptRoot 'build-local.ps1') -SdkZip $sdk -Editor -Mcp -OutDir $build -Release
& (Join-Path $PSScriptRoot 'run-all-tests.ps1') -BuildDir $build -LogDir $logs

$files = @(
    'Graph.Core.dll', 'Graph.Editing.dll', 'Graph.CadBridge.dll', 'Graph.Cli.dll',
    'Graph.Geometry.Basic.dll', 'Graph.Geometry.Occt.dll', 'Graph.Geometry.Worker.dll', 'Graph.Geometry.Worker.runtimeconfig.json',
    'Graph.Cli.runtimeconfig.json', 'Graph.Mcp.Server.dll', 'Graph.Mcp.Server.runtimeconfig.json',
    'Graph.Editor.Wpf.dll', 'Graph.Editor.Wpf.runtimeconfig.json', 'Graph.NanoCad.dll',
    'Graph.NanoCad.Bim.dll', 'Start-Editor.cmd', 'extensions/SampleNodeLibrary.dll', 'extensions/nvp-package.json'
)
foreach ($file in $files) {
    $target = Join-Path $stage $file
    [void][IO.Directory]::CreateDirectory((Split-Path -Parent $target))
    Copy-Item -LiteralPath (Join-Path $build $file) -Destination $target
}

$docs = @('README.md', 'ROADMAP.md', 'docs/architecture.md', 'docs/compatibility-matrix.md',
    'docs/roadmap-v3.0.md', 'docs/roadmap-v3.0-acceptance-2026-12-30.md', 'docs/geometry-kernel.md', 'docs/ifc-tessellated-import.md', 'docs/data-tree-sweep-trust.md', 'docs/freeze-semantics.md', 'docs/roadmap-v2.0.md', 'docs/v2.0-benchmarks.md',
    'docs/release-v1.0.md', 'docs/skydive-v1.0.md', 'docs/editor.png', 'docs/truss.svg',
    'docs/task-v1.0.md', 'docs/v0.9-perf-report.md', 'docs/v0.8-agents-report.md',
    'docs/skydive-v0.2.1.md', 'docs/skydive-v0.4.2.md',
    'bundle/NanoCadVisualProgramming.bundle/PackageContents.xml')
$examples = Get-ChildItem -LiteralPath (Join-Path $repo 'examples') -Recurse -File | ForEach-Object {
    $relative = [IO.Path]::GetRelativePath($repo, $_.FullName).Replace('\', '/')
    if ($relative -notmatch '/(?:bin|obj)/' -and $_.Extension -in '.json', '.md') { $relative }
}
foreach ($file in ($docs + $examples)) {
    $target = Join-Path $stage $file
    [void][IO.Directory]::CreateDirectory((Split-Path -Parent $target))
    Copy-Item -LiteralPath (Join-Path $repo $file) -Destination $target
}

function Get-ReleaseFiles {
    $paths = [string[]]@(Get-ChildItem -LiteralPath $stage -Recurse -File | ForEach-Object {
        [IO.Path]::GetRelativePath($stage, $_.FullName).Replace('\', '/')
    })
    [Array]::Sort($paths, [StringComparer]::Ordinal)
    $paths
}

$commit = git -C $repo rev-parse HEAD
if ($LASTEXITCODE -ne 0) { throw 'Cannot resolve base commit.' }
$changes = @(git --no-optional-locks -C $repo status --porcelain)
if ($LASTEXITCODE -ne 0) { throw 'Cannot inspect source tree.' }
$runtimes = @(dotnet --list-runtimes | ForEach-Object {
    if ($_ -match '^(Microsoft\.NETCore\.App|Microsoft\.WindowsDesktop\.App) (6\.0\.\d+)\s') { "$($Matches[1]) $($Matches[2])" }
})
$sdkName = Split-Path -Leaf $sdk
$sdkVersion = if ($sdkName -match '(\d+\.\d+\.\d+\.\d+(?:\.\d+)?)') { $Matches[1] } else { $null }
$manifest = [ordered]@{
    version = $version
    platform = 'win-x64'
    baseCommit = "$commit"
    sourceTreeModified = $changes.Count -ne 0
    buildDateUtc = $BuildDateUtc.UtcDateTime.ToString('O')
    runtimes = $runtimes
    powershell = $PSVersionTable.PSVersion.ToString()
    roslyn = [Microsoft.CodeAnalysis.CSharp.CSharpCompilation].Assembly.GetName().Version.ToString()
    nanoCadSdk = [ordered]@{ archive = $sdkName; version = $sdkVersion; sha256 = (Get-FileHash -LiteralPath $sdk).Hash.ToLowerInvariant() }
    files = @(Get-ReleaseFiles)
}
[IO.File]::WriteAllText((Join-Path $stage 'release-manifest.json'), ($manifest | ConvertTo-Json -Depth 6) + [char]10)
$sums = @(foreach ($file in Get-ReleaseFiles) {
    "$((Get-FileHash -LiteralPath (Join-Path $stage $file)).Hash.ToLowerInvariant())  $file"
})
[IO.File]::WriteAllText((Join-Path $stage 'SHA256SUMS.txt'), ($sums -join [char]10) + [char]10)

dotnet (Join-Path $build 'Graph.Release.Tests.dll') --package $stage
if ($LASTEXITCODE -ne 0) { throw 'Release directory verification failed.' }

if ($Zip) {
    $zipPath = "$stage.zip"
    $zipTime = $BuildDateUtc.ToUniversalTime()
    if ($zipTime.Year -lt 1980 -or $zipTime.Year -gt 2107) { throw 'ZIP timestamp must be in 1980–2107.' }
    $archive = [IO.Compression.ZipFile]::Open($zipPath, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($file in Get-ReleaseFiles) {
            $entry = $archive.CreateEntry("$name/$file", [IO.Compression.CompressionLevel]::Optimal)
            $entry.LastWriteTime = $zipTime
            $source = [IO.File]::OpenRead((Join-Path $stage $file))
            try {
                $target = $entry.Open()
                try { $source.CopyTo($target) } finally { $target.Dispose() }
            } finally { $source.Dispose() }
        }
    } finally {
        $archive.Dispose()
    }
    $archive = [IO.Compression.ZipFile]::OpenRead($zipPath)
    try {
        $listed = @(Get-ReleaseFiles)
        if ($archive.Entries.Count -ne $listed.Count) { throw 'ZIP entry count differs from release directory.' }
        foreach ($file in $listed) {
            $entry = $archive.GetEntry("$name/$file")
            if ($null -eq $entry) { throw "ZIP entry missing: $file" }
            $stream = $entry.Open()
            try { $hash = (Get-FileHash -InputStream $stream).Hash } finally { $stream.Dispose() }
            if ($hash -ne (Get-FileHash -LiteralPath (Join-Path $stage $file)).Hash) {
                throw "ZIP entry checksum mismatch: $file"
            }
        }
    } finally {
        $archive.Dispose()
    }
}

[IO.Directory]::Move($stage, $destination)
if ($Zip) { [IO.File]::Move($zipPath, $zipDestination) }
Write-Host "Verified release: $destination"
if ($Zip) { Write-Host "Verified ZIP: $zipDestination" }
