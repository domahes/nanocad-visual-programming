#requires -Version 7.3
param(
    [Parameter(Mandatory)] [string] $BridgeDll,
    [string[]] $DependencyDirs = @(),
    [string] $DllListFile,
    [string[]] $DllFiles = @(),
    [string] $OcctVersion = 'unknown',
    [string] $Toolchain = 'win-x64',
    [string[]] $LicenseFiles = @(),
    [string] $OutDir = 'artifacts/occt/nvp-geometry-occt-win-x64'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$out = [IO.Path]::GetFullPath($OutDir, $root)
if (Test-Path -LiteralPath $out) {
    Remove-Item -LiteralPath $out -Recurse -Force
}

$binDir = Join-Path $out 'bin\win-x64'
$incDir = Join-Path $out 'include'
$licDir = Join-Path $out 'licenses'
[void][IO.Directory]::CreateDirectory($binDir)
[void][IO.Directory]::CreateDirectory($incDir)
[void][IO.Directory]::CreateDirectory($licDir)

$bridgePath = (Get-Item -LiteralPath $BridgeDll).FullName
Copy-Item -LiteralPath $bridgePath -Destination (Join-Path $binDir 'nvp_occt_bridge.dll')

$copied = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
[void]$copied.Add('nvp_occt_bridge.dll')

function Copy-DepFile([string] $path) {
    if ([string]::IsNullOrWhiteSpace($path)) { return }
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
        throw "Dependency DLL not found: $path"
    }
    $name = [IO.Path]::GetFileName($path)
    if ($copied.Add($name)) {
        Copy-Item -LiteralPath $path -Destination (Join-Path $binDir $name)
    }
}

foreach ($f in $DllFiles) {
    Copy-DepFile $f
}

if ($DllListFile) {
    foreach ($line in Get-Content -LiteralPath $DllListFile) {
        $trimmed = $line.Trim()
        if ($trimmed.Length -gt 0 -and -not $trimmed.StartsWith('#')) {
            Copy-DepFile $trimmed
        }
    }
}

if ($DllFiles.Count -eq 0 -and -not $DllListFile -and $DependencyDirs.Count -gt 0) {
    foreach ($dir in $DependencyDirs) {
        if (-not (Test-Path -LiteralPath $dir -PathType Container)) { continue }
        foreach ($dll in Get-ChildItem -LiteralPath $dir -Filter '*.dll' -File) {
            Copy-DepFile $dll.FullName
        }
    }
}

$headerSrc = Join-Path $root 'native\nvp_occt_bridge\include\nvp_occt_bridge.h'
Copy-Item -LiteralPath $headerSrc -Destination (Join-Path $incDir 'nvp_occt_bridge.h')

$noticesSrc = Join-Path $root 'native\nvp_occt_bridge\THIRD_PARTY_NOTICES.md'
Copy-Item -LiteralPath $noticesSrc -Destination (Join-Path $out 'THIRD_PARTY_NOTICES.md')

foreach ($lic in $LicenseFiles) {
    if (Test-Path -LiteralPath $lic -PathType Leaf) {
        Copy-Item -LiteralPath $lic -Destination (Join-Path $licDir ([IO.Path]::GetFileName($lic)))
    } elseif (Test-Path -LiteralPath $lic -PathType Container) {
        foreach ($f in Get-ChildItem -LiteralPath $lic -File) {
            Copy-Item -LiteralPath $f.FullName -Destination (Join-Path $licDir $f.Name)
        }
    }
}

$allFiles = @(Get-ChildItem -LiteralPath $out -Recurse -File | Sort-Object { $_.FullName.Substring($out.Length + 1).Replace('\', '/') })
$entries = @(foreach ($f in $allFiles) {
    $rel = $f.FullName.Substring($out.Length + 1).Replace('\', '/')
    $hash = (Get-FileHash -LiteralPath $f.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    [ordered]@{ path = $rel; size = $f.Length; sha256 = $hash }
})

$manifest = [ordered]@{
    schemaVersion = 1
    kernelId = 'occt'
    kernelVersion = $OcctVersion
    abiVersion = 1
    architecture = 'win-x64'
    toolchain = $Toolchain
    dllCount = $copied.Count
    files = $entries
}
$manifestPath = Join-Path $out 'manifest.json'
$manifest | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $manifestPath -Encoding utf8

$totalBytes = ($allFiles | Measure-Object -Property Length -Sum).Sum
Write-Host ("Packaged OCCT bundle: {0} ({1} DLLs, {2} files, {3:N2} MiB)" -f $out, $copied.Count, $entries.Count, ($totalBytes / 1MB))
