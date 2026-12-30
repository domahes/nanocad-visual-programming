#requires -Version 7.3
using namespace Microsoft.CodeAnalysis
using namespace Microsoft.CodeAnalysis.CSharp

# Offline fallback only. Compile the current plain C# sources with PowerShell's
# Roslyn and the installed .NET 6 runtime assemblies. This does not read MSBuild.
param([string] $SdkZip, [switch] $Editor, [switch] $Mcp, [string] $OutDir = 'artifacts/local', [switch] $Release)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$output = if ([IO.Path]::IsPathRooted($OutDir)) { $OutDir } else { Join-Path $root $OutDir }
[void][IO.Directory]::CreateDirectory($output)
$parse = [CSharpParseOptions]::Default.WithLanguageVersion([LanguageVersion]::CSharp10)
$references = @{}
$properties = [xml][IO.File]::ReadAllText((Join-Path $root 'Directory.Build.props'))
$version = [string]$properties.Project.PropertyGroup.Version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Invalid Version in Directory.Build.props' }
$versionTree = [CSharpSyntaxTree]::ParseText(@"
[assembly: System.Reflection.AssemblyVersion("$version")]
[assembly: System.Reflection.AssemblyFileVersion("$version")]
[assembly: System.Reflection.AssemblyInformationalVersion("$version")]
"@, $parse, 'ReleaseVersion.g.cs')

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
    [string[]] $ProjectReferences = @(),
    [string] $Destination = $output
) {
    $name = Split-Path -Leaf $project
    $folders = @($project)
    if ($LinkCore) { $folders += 'src/Graph.Core' }
    if ($name -eq 'Graph.NanoCad') { $folders += 'src/Graph.CadBridge' }
    $trees = @(foreach ($folder in $folders) {
        foreach ($file in Get-ChildItem -LiteralPath (Join-Path $root $folder) -Filter '*.cs' -File | Sort-Object -Property Name) {
            [CSharpSyntaxTree]::ParseText([IO.File]::ReadAllText($file.FullName), $parse, $file.FullName)
        }
    })
    if ($name -eq 'Graph.Preview.Tests') {
        foreach ($file in 'PreviewGeometry.cs','KernelPreviewGeometry.cs') {
            $source = Join-Path $root "src/Graph.Editor.Wpf/$file"
            $trees += [CSharpSyntaxTree]::ParseText([IO.File]::ReadAllText($source), $parse, $source)
        }
    }
    if ($name -in 'Graph.Tests', 'Graph.Release.Tests') {
        $plan = Join-Path $root 'src/Graph.NanoCad/CadPlan.cs'
        $trees += [CSharpSyntaxTree]::ParseText([IO.File]::ReadAllText($plan), $parse, $plan)
    }
    $trees += $versionTree
    $options = [CSharpCompilationOptions]::new($kind).WithNullableContextOptions([NullableContextOptions]::Enable).WithDeterministic($true)
    if ($Release) {
        $options = $options.WithOptimizationLevel([OptimizationLevel]::Release).WithGeneralDiagnosticOption([ReportDiagnostic]::Error)
    }
    if ($name -in 'Graph.NanoCad', 'Graph.NanoCad.Bim') { $options = $options.WithPlatform([Platform]::X64) }
    $names = [string[]]$references.Keys
    [Array]::Sort($names, [StringComparer]::Ordinal)
    $refs = [MetadataReference[]]@($names | ForEach-Object { $references[$_] })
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
        [IO.File]::WriteAllBytes("$Destination/$name.dll", $buffer.ToArray())
    } finally { $buffer.Dispose() }
    if ($kind -ne 'DynamicallyLinkedLibrary') {
        $framework = if ($name -like 'Graph.Editor.Wpf*' -or $name -in 'Graph.Session.Tests', 'Graph.Extensions.Tests', 'Graph.3dBim.Tests', 'Graph.Reliability.Tests', 'Graph.Release.Tests') { 'Microsoft.WindowsDesktop.App' } else { 'Microsoft.NETCore.App' }
        [ordered]@{runtimeOptions = [ordered]@{tfm = 'net6.0'; framework = [ordered]@{name = $framework; version = '6.0.0'}}} |
            ConvertTo-Json -Depth 3 | Set-Content -LiteralPath "$Destination/$name.runtimeconfig.json" -Encoding utf8
    }
    Write-Host "Built $Destination/$name.dll"
}

Add-RuntimeReferences 'Microsoft.NETCore.App'
Build-GraphAssembly 'src/Graph.Core' 'DynamicallyLinkedLibrary'
Build-GraphAssembly 'src/Graph.Editing' 'DynamicallyLinkedLibrary' -ProjectReferences 'Graph.Core'
Build-GraphAssembly 'src/Graph.CadBridge' 'DynamicallyLinkedLibrary'
# Managed geometry modules are built offline; the OCCT native library is a separate optional package.
Build-GraphAssembly 'src/Graph.Geometry.Basic' 'DynamicallyLinkedLibrary' -ProjectReferences 'Graph.Core'
Build-GraphAssembly 'src/Graph.Geometry.Occt' 'DynamicallyLinkedLibrary' -ProjectReferences 'Graph.Core'
Build-GraphAssembly 'src/Graph.Geometry.Worker' 'ConsoleApplication' -ProjectReferences 'Graph.Core', 'Graph.Geometry.Occt'
Build-GraphAssembly 'tests/Graph.CadBridge.Tests' -ProjectReferences 'Graph.CadBridge'
Build-GraphAssembly 'tests/Graph.Geometry.Tests' -ProjectReferences 'Graph.Core', 'Graph.Geometry.Basic', 'Graph.Geometry.Occt', 'Graph.Geometry.Worker'
Build-GraphAssembly 'tests/Graph.Preview.Tests' -ProjectReferences 'Graph.Core', 'Graph.Editing'
Build-GraphAssembly 'tests/Graph.Tests' -LinkCore
Build-GraphAssembly 'src/Graph.Cli' -ProjectReferences 'Graph.Core', 'Graph.Editing', 'Graph.CadBridge', 'Graph.Geometry.Basic', 'Graph.Geometry.Occt', 'Graph.Geometry.Worker'
Build-GraphAssembly 'tests/Graph.Cli.Tests' -ProjectReferences 'Graph.Core', 'Graph.Editing', 'Graph.Cli', 'Graph.CadBridge', 'Graph.Geometry.Basic', 'Graph.Geometry.Worker'

# Build sample external C# node module into <OutDir>/extensions/SampleNodeLibrary.dll
$extOut = Join-Path $output 'extensions'
[void][IO.Directory]::CreateDirectory($extOut)
Build-GraphAssembly 'examples/extensions/SampleNodeLibrary' 'DynamicallyLinkedLibrary' -ProjectReferences 'Graph.Core' -Destination $extOut
$sampleDll = Join-Path $extOut 'SampleNodeLibrary.dll'
$sampleHash = (Get-FileHash -LiteralPath $sampleDll -Algorithm SHA256).Hash.ToLowerInvariant()
[ordered]@{
    schemaVersion = 1
    id = 'nvp.sample.library'
    name = 'Sample Node Library'
    version = '1.0.0'
    contractVersion = 1
    entryAssembly = 'SampleNodeLibrary.dll'
    sha256 = $sampleHash
    description = 'Пример доверенного внешнего пакета узлов NVP'
    author = 'NVP'
    dependencies = [ordered]@{ 'nvp.core' = '>=1.0.0' }
} | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $extOut 'nvp-package.json') -Encoding utf8

$sharedRefs = 'Graph.Core', 'Graph.Editing'
Build-GraphAssembly 'tests/Graph.Editing.Tests' -ProjectReferences $sharedRefs
if ($Mcp) {
    Build-GraphAssembly 'src/Graph.Mcp.Server' 'ConsoleApplication' -ProjectReferences ($sharedRefs + 'Graph.CadBridge' + 'Graph.Geometry.Worker' + 'Graph.Geometry.Occt')
    Build-GraphAssembly 'tests/Graph.Mcp.Server.Tests' 'ConsoleApplication' -ProjectReferences ($sharedRefs + 'Graph.CadBridge')
}

if ($Editor -or $SdkZip) {
    Add-RuntimeReferences 'Microsoft.WindowsDesktop.App'
}
if ($Editor) {
    Build-GraphAssembly 'src/Graph.Editor.Wpf' 'WindowsApplication' -ProjectReferences ($sharedRefs + 'Graph.CadBridge' + 'Graph.Geometry.Worker' + 'Graph.Geometry.Occt')
    Build-GraphAssembly 'tests/Graph.Editor.Wpf.Tests' -ProjectReferences ($sharedRefs + 'Graph.Editor.Wpf', 'Graph.CadBridge')
    if ($Mcp) {
        Build-GraphAssembly 'tests/Graph.Session.Tests' 'ConsoleApplication' -ProjectReferences ($sharedRefs + 'Graph.Editor.Wpf', 'Graph.CadBridge')
        Build-GraphAssembly 'tests/Graph.Extensions.Tests' 'ConsoleApplication' -ProjectReferences ($sharedRefs + 'Graph.Editor.Wpf', 'Graph.CadBridge')
        Build-GraphAssembly 'tests/Graph.3dBim.Tests' 'ConsoleApplication' -ProjectReferences ($sharedRefs + 'Graph.Editor.Wpf', 'Graph.CadBridge')
        Build-GraphAssembly 'tests/Graph.Reliability.Tests' 'ConsoleApplication' -ProjectReferences ($sharedRefs + 'Graph.Editor.Wpf', 'Graph.CadBridge', 'Graph.Mcp.Server')
        Build-GraphAssembly 'tests/Graph.Release.Tests' 'ConsoleApplication' -ProjectReferences ($sharedRefs + 'Graph.Editor.Wpf', 'Graph.CadBridge')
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
        Build-GraphAssembly 'src/Graph.NanoCad' 'DynamicallyLinkedLibrary' -LinkCore
        foreach ($dll in 'mapimgd.dll', 'mapibasetypes.dll', 'imapimgd.dll') {
            $entry = $archive.GetEntry("include-x64/$dll")
            if (!$entry) { continue }
            $buffer = [IO.MemoryStream]::new()
            $source = $entry.Open()
            try {
                $source.CopyTo($buffer)
                $buffer.Position = 0
                $references[$dll] = [MetadataReference]::CreateFromStream($buffer)
            } finally { $source.Dispose(); $buffer.Dispose() }
        }
        Build-GraphAssembly 'src/Graph.NanoCad.Bim' 'DynamicallyLinkedLibrary'
    } finally { $archive.Dispose() }
}
