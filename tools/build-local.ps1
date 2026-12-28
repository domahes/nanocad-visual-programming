#requires -Version 7.3
using namespace Microsoft.CodeAnalysis
using namespace Microsoft.CodeAnalysis.CSharp

# Offline fallback only. Compile the current plain C# sources with PowerShell's
# Roslyn and the installed .NET 6 runtime assemblies. This does not read MSBuild.
param([string] $SdkZip, [switch] $Editor, [switch] $Mcp, [string] $OutDir = 'artifacts/local')

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$output = if ([IO.Path]::IsPathRooted($OutDir)) { $OutDir } else { Join-Path $root $OutDir }
[void][IO.Directory]::CreateDirectory($output)
$parse = [CSharpParseOptions]::Default.WithLanguageVersion([LanguageVersion]::CSharp10)
$references = @{}

function Add-RuntimeReferences([string] $framework) {
    $path = dotnet --list-runtimes | ForEach-Object {
        if ($_ -match "^$([regex]::Escape($framework)) (6\.0\.\d+) \[(.+)\]$") {
            Join-Path $Matches[2] $Matches[1]
        }
    } | Select-Object -Last 1
    if (!$path) { throw "Missing runtime: $framework 6.0.x" }

    foreach ($file in Get-ChildItem -LiteralPath $path -Filter '*.dll' -File) {
        try { [void][Reflection.AssemblyName]::GetAssemblyName($file.FullName) }
        catch [BadImageFormatException] { continue } # Native library
        # Desktop implementation DLLs replace a few Core facade assemblies.
        $references[$file.Name] = [MetadataReference]::CreateFromFile($file.FullName)
    }
}

function Build-GraphAssembly(
    [string] $project,
    [OutputKind] $kind = 'ConsoleApplication',
    [switch] $LinkCore,
    [string[]] $ProjectReferences = @()
) {
    $name = Split-Path -Leaf $project
    $folders = @($project)
    if ($LinkCore) { $folders += 'src/Graph.Core' }
    if ($name -eq 'Graph.NanoCad') { $folders += 'src/Graph.CadBridge' }
    $trees = foreach ($folder in $folders) {
        foreach ($file in Get-ChildItem -LiteralPath (Join-Path $root $folder) -Filter '*.cs' -File) {
            [CSharpSyntaxTree]::ParseText([IO.File]::ReadAllText($file.FullName), $parse, $file.FullName)
        }
    }
    if ($name -eq 'Graph.Tests') {
        $plan = Join-Path $root 'src/Graph.NanoCad/CadPlan.cs'
        $trees += [CSharpSyntaxTree]::ParseText([IO.File]::ReadAllText($plan), $parse, $plan)
    }
    $options = [CSharpCompilationOptions]::new($kind).WithNullableContextOptions([NullableContextOptions]::Enable)
    if ($name -eq 'Graph.NanoCad') { $options = $options.WithPlatform([Platform]::X64) }
    $refs = [MetadataReference[]]$references.Values
    foreach ($reference in $ProjectReferences) {
        $refs += [MetadataReference]::CreateFromFile("$output/$reference.dll")
    }
    $compilation = [CSharpCompilation]::Create($name, [SyntaxTree[]]$trees, [MetadataReference[]]$refs, $options)
    $buffer = [IO.MemoryStream]::new()
    try {
        $result = $compilation.Emit($buffer)
        foreach ($diag in $result.Diagnostics) {
            if ($diag.Severity -in 'Warning', 'Error') { Write-Host $diag.ToString() }
        }
        if (!$result.Success) { throw "Compilation failed: $name" }
        [IO.File]::WriteAllBytes("$output/$name.dll", $buffer.ToArray())
    } finally { $buffer.Dispose() }
    if ($kind -ne 'DynamicallyLinkedLibrary') {
        $framework = if ($name -like 'Graph.Editor.Wpf*' -or $name -in 'Graph.Session.Tests', 'Graph.Extensions.Tests', 'Graph.3dBim.Tests', 'Graph.Reliability.Tests') { 'Microsoft.WindowsDesktop.App' } else { 'Microsoft.NETCore.App' }
        @{runtimeOptions = @{tfm = 'net6.0'; framework = @{name = $framework; version = '6.0.0'}}} |
            ConvertTo-Json -Depth 3 | Set-Content -LiteralPath "$output/$name.runtimeconfig.json" -Encoding utf8
    }
    Write-Host "Built $output/$name.dll"
}

Add-RuntimeReferences 'Microsoft.NETCore.App'
Build-GraphAssembly 'src/Graph.Core' 'DynamicallyLinkedLibrary'
Build-GraphAssembly 'src/Graph.CadBridge' 'DynamicallyLinkedLibrary'
Build-GraphAssembly 'tests/Graph.CadBridge.Tests' -ProjectReferences 'Graph.CadBridge'
Build-GraphAssembly 'tests/Graph.Tests' -LinkCore
Build-GraphAssembly 'src/Graph.Cli' -ProjectReferences 'Graph.Core', 'Graph.CadBridge'
Build-GraphAssembly 'tests/Graph.Cli.Tests' -ProjectReferences 'Graph.Core', 'Graph.Cli', 'Graph.CadBridge'

# Build sample external C# node module into <OutDir>/extensions/SampleNodeLibrary.dll
$extOut = Join-Path $output 'extensions'
[void][IO.Directory]::CreateDirectory($extOut)
$sampleProj = Join-Path $root 'examples/extensions/SampleNodeLibrary'
$sampleTrees = foreach ($file in Get-ChildItem -LiteralPath $sampleProj -Filter '*.cs' -File) {
    [CSharpSyntaxTree]::ParseText([IO.File]::ReadAllText($file.FullName), $parse, $file.FullName)
}
$sampleRefs = [MetadataReference[]]$references.Values + [MetadataReference]::CreateFromFile("$output/Graph.Core.dll")
$sampleComp = [CSharpCompilation]::Create('SampleNodeLibrary', [SyntaxTree[]]$sampleTrees, [MetadataReference[]]$sampleRefs,
    [CSharpCompilationOptions]::new([OutputKind]::DynamicallyLinkedLibrary).WithNullableContextOptions([NullableContextOptions]::Enable))
$sampleBuf = [IO.MemoryStream]::new()
try {
    $sampleRes = $sampleComp.Emit($sampleBuf)
    foreach ($diag in $sampleRes.Diagnostics) {
        if ($diag.Severity -in 'Warning', 'Error') { Write-Host $diag.ToString() }
    }
    if (!$sampleRes.Success) { throw "Compilation failed: SampleNodeLibrary" }
    [IO.File]::WriteAllBytes("$extOut/SampleNodeLibrary.dll", $sampleBuf.ToArray())
} finally { $sampleBuf.Dispose() }
Write-Host "Built $extOut/SampleNodeLibrary.dll"

if ($Editor -or $Mcp) {
    Build-GraphAssembly 'src/Graph.Editing' 'DynamicallyLinkedLibrary' -ProjectReferences 'Graph.Core'
    $sharedRefs = 'Graph.Core', 'Graph.Editing'
}
if ($Editor) {
    Build-GraphAssembly 'tests/Graph.Editing.Tests' -ProjectReferences $sharedRefs
}
if ($Mcp) {
    Build-GraphAssembly 'src/Graph.Mcp.Server' 'ConsoleApplication' -ProjectReferences ($sharedRefs + 'Graph.CadBridge')
    Build-GraphAssembly 'tests/Graph.Mcp.Server.Tests' 'ConsoleApplication' -ProjectReferences ($sharedRefs + 'Graph.CadBridge')
}

if ($Editor -or $SdkZip) {
    Add-RuntimeReferences 'Microsoft.WindowsDesktop.App'
}
if ($Editor) {
    Build-GraphAssembly 'src/Graph.Editor.Wpf' 'WindowsApplication' -ProjectReferences $sharedRefs
    Build-GraphAssembly 'tests/Graph.Editor.Wpf.Tests' -ProjectReferences ($sharedRefs + 'Graph.Editor.Wpf')
    if ($Mcp) {
        Build-GraphAssembly 'tests/Graph.Session.Tests' 'ConsoleApplication' -ProjectReferences ($sharedRefs + 'Graph.Editor.Wpf')
        Build-GraphAssembly 'tests/Graph.Extensions.Tests' 'ConsoleApplication' -ProjectReferences ($sharedRefs + 'Graph.Editor.Wpf', 'Graph.CadBridge')
        Build-GraphAssembly 'tests/Graph.3dBim.Tests' 'ConsoleApplication' -ProjectReferences ($sharedRefs + 'Graph.Editor.Wpf', 'Graph.CadBridge')
        Build-GraphAssembly 'tests/Graph.Reliability.Tests' 'ConsoleApplication' -ProjectReferences ($sharedRefs + 'Graph.Editor.Wpf', 'Graph.CadBridge', 'Graph.Mcp.Server')
    }
    $launcher = Join-Path $PSScriptRoot 'Start-Editor.cmd'
    $destination = Join-Path $output 'Start-Editor.cmd'
    if ([IO.Path]::GetFullPath($destination) -ne [IO.Path]::GetFullPath($launcher)) {
        Copy-Item -LiteralPath $launcher -Destination $destination
    }
}
if ($SdkZip) {
    $archive = [IO.Compression.ZipFile]::OpenRead((Get-Item -LiteralPath $SdkZip).FullName)
    try {
        foreach ($dll in 'hostmgd.dll', 'hostdbmgd.dll') {
            $entry = $archive.GetEntry("include-x64/$dll")
            if (!$entry) { throw "Missing SDK reference: include-x64/$dll" }
            $buffer = [IO.MemoryStream]::new()
            $source = $entry.Open()
            try {
                $source.CopyTo($buffer)
                $buffer.Position = 0
                $references[$dll] = [MetadataReference]::CreateFromStream($buffer)
            } finally { $source.Dispose(); $buffer.Dispose() }
        }
    } finally { $archive.Dispose() }
    Build-GraphAssembly 'src/Graph.NanoCad' 'DynamicallyLinkedLibrary' -LinkCore
}
