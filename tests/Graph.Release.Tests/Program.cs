using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Graph.Core;
using Graph.Editing;
using Graph.Editor.Wpf;
using Graph.NanoCad;

namespace Graph.Release.Tests;

internal static class Program
{
    private static readonly JsonSerializerOptions CamelCase = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private const string ReleaseVersion = "2.0.0";

    [STAThread]
    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        try
        {
            if (args.Length == 2 && args[0] == "--package")
            {
                VerifyPackage(Path.GetFullPath(args[1]));
                return 0;
            }
            if (args.Length != 0) throw new ArgumentException("Usage: Graph.Release.Tests [--package <directory>]");

            string repo = Directory.GetCurrentDirectory();
            string build = AppContext.BaseDirectory;
            MigrationTests.Run(repo, build);
            Console.WriteLine("OK  Миграция JSON и NVP, CLI и идемпотентность");
            McpCompatibilityTests.Run(repo, build);
            Console.WriteLine("OK  Совместимость MCP с независимыми клиентами и сервером");
            RegressExamples(repo, build);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    private static void RegressExamples(string repo, string build)
    {
        var expected = new (string Name, int Count)[]
        {
            ("truss.json", 3), ("parametric-truss.json", 13), ("column-grid.json", 12),
            ("radial-array.json", 12), ("mixed-geometry.json", 4),
            ("3d/frame-2floor.json", 4), ("3d/truss-3d.json", 4)
        };
        string examples = Path.Combine(repo, "examples");
        string work = Path.Combine(repo, "artifacts", "release-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);

        using var server = new StdioHost(build, examples);
        var referenceApplication = new GraphApplication(new[] { examples });
        foreach (var (name, count) in expected)
        {
            string path = Path.Combine(examples, name);
            var core = GraphEngine.Load(path);
            var editor = Workspace.Open(path).Graph;
            Check(editor.Result != null && editor.Diagnostics.Count == 0, $"WPF rejected {name}");
            Check(Geometry(core) == Geometry(editor.Result!), $"WPF geometry mismatch for {name}");
            var cad = new CadPlan(core);
            Check(cad.Count == count && cad.Preview().Skip(1).Count() == count, $"CAD plan mismatch for {name}");

            string svg = Path.Combine(work, Path.GetFileNameWithoutExtension(name) + ".svg");
            string cliOutput = RunCli(build, "examples/" + name, "--svg", svg, cwd: repo);
            foreach (string line in cad.Preview().Skip(1))
            {
                var id = line.Split("  ", 2)[0];
                Check(cliOutput.Split('\n').Any(entry => entry.StartsWith(id + "  ", StringComparison.Ordinal)),
                    $"CLI did not emit {id} for {name}");
            }
            var xml = XDocument.Load(svg);
            Check(xml.Descendants().Any(element => element.Attribute("data-id") != null), $"SVG has no geometry for {name}");

            var actual = server.Call("tools/call", new { name = "graph_evaluate", arguments = new { path = name } });
            Check(!actual.GetProperty("isError").GetBoolean(), actual.ToString());
            var structured = actual.GetProperty("structuredContent");
            var reference = referenceApplication.EvaluateGraph(path: name);
            Check(structured.GetProperty("valid").GetBoolean(), $"MCP rejected {name}");
            var expectedGeometry = JsonSerializer.SerializeToElement(reference, CamelCase);
            foreach (string key in new[] { "lines", "circles", "arcs", "polylines", "lines3D",
                         "polylines3D", "boxes3D", "extrusions3D", "totalVolume" })
                Check(structured.GetProperty(key).GetRawText() == expectedGeometry.GetProperty(key).GetRawText(),
                    $"MCP {key} mismatch for {name}");
            Console.WriteLine($"OK  {name} · CLI, WPF, MCP и план CAD");
        }
    }

    private static string Geometry(GraphResult g) => JsonSerializer.Serialize(new
    {
        g.Outputs, g.Lines, g.Circles, g.Arcs, g.Polylines,
        g.Lines3D, g.Polylines3D, g.Boxes3D, g.Extrusions3D
    });

    private static void VerifyPackage(string package)
    {
        string[] assemblies = { "Graph.Core.dll", "Graph.Editing.dll", "Graph.CadBridge.dll", "Graph.Cli.dll",
            "Graph.Editor.Wpf.dll", "Graph.Mcp.Server.dll", "Graph.NanoCad.dll", "extensions/SampleNodeLibrary.dll" };
        var required = assemblies.Concat(new[]
        {
            "Graph.Cli.runtimeconfig.json", "Graph.Editor.Wpf.runtimeconfig.json", "Graph.Mcp.Server.runtimeconfig.json",
            "Start-Editor.cmd", "README.md", "docs/compatibility-matrix.md", "docs/skydive-v1.0.md",
            "examples/truss.json", "examples/3d/frame-2floor.json", "release-manifest.json", "SHA256SUMS.txt"
        });
        foreach (string file in required)
            Check(File.Exists(Path.Combine(package, file)), $"Missing package file {file}");
        foreach (string file in assemblies)
            Check(AssemblyName.GetAssemblyName(Path.Combine(package, file)).Version == new Version(2, 0, 0, 0),
                $"Wrong assembly version in {file}");

        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(package, "release-manifest.json")));
        Check(manifest.RootElement.GetProperty("version").GetString() == ReleaseVersion, "Wrong manifest version");
        var manifestFiles = manifest.RootElement.GetProperty("files").EnumerateArray().Select(item => item.GetString()!).ToArray();
        var files = Directory.EnumerateFiles(package, "*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(package, file).Replace('\\', '/')).ToHashSet(StringComparer.Ordinal);
        files.Remove("SHA256SUMS.txt");
        var payload = new HashSet<string>(files, StringComparer.Ordinal);
        payload.Remove("release-manifest.json");
        Check(payload.Count == manifestFiles.Length && payload.SetEquals(manifestFiles), "Manifest does not match package files");
        Check(payload.All(path => !Path.GetFileName(path).EndsWith(".Tests.dll", StringComparison.OrdinalIgnoreCase) &&
            !Path.GetFileName(path).StartsWith("host", StringComparison.OrdinalIgnoreCase)), "Tests or SDK DLLs leaked into package");
        foreach (string entry in File.ReadLines(Path.Combine(package, "SHA256SUMS.txt")))
        {
            var parts = entry.Split("  ", 2);
            Check(parts.Length == 2 && files.Remove(parts[1]), $"Invalid or duplicate checksum entry: {entry}");
            string hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(package, parts[1]))));
            Check(string.Equals(hash, parts[0], StringComparison.OrdinalIgnoreCase), $"Checksum mismatch: {parts[1]}");
        }
        Check(files.Count == 0, "Incomplete checksum list");
        Console.WriteLine("OK  Содержимое комплекта, версии DLL, манифест и SHA-256");

        var output = RunCli(package, "examples/truss.json");
        Check(output.Contains("base  (0, 0) → (120, 0)", StringComparison.Ordinal), "Unexpected packaged CLI output");
        using var mcp = new StdioHost(package, Path.Combine(package, "examples"));
        var result = mcp.Call("tools/call", new { name = "graph_evaluate", arguments = new { path = "truss.json" } });
        Check(result.GetProperty("structuredContent").GetProperty("lines").GetArrayLength() == 3, "Packaged MCP calculation failed");
        Console.WriteLine("OK  Запуск CLI и MCP непосредственно из релизной папки");
    }

    private static string RunCli(string root, string input, string? option = null, string? optionValue = null, string? cwd = null)
    {
        var args = new List<string> { input };
        if (option != null) { args.Add(option); args.Add(optionValue!); }
        using var process = Start(root, "Graph.Cli.dll", args, cwd);
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(15_000))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"CLI timed out for {input}");
        }
        Check(process.ExitCode == 0, errors.GetAwaiter().GetResult());
        return output.GetAwaiter().GetResult();
    }

    private static Process Start(string root, string library, IEnumerable<string> args, string? cwd)
    {
        var info = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = cwd ?? root, UseShellExecute = false,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8
        };
        info.ArgumentList.Add(Path.Combine(root, library));
        foreach (string argument in args) info.ArgumentList.Add(argument);
        return Process.Start(info) ?? throw new InvalidOperationException($"Could not start {library}");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class StdioHost : IDisposable
    {
        private readonly Process process;
        private int nextId;

        internal StdioHost(string build, string examples)
        {
            process = Start(build, "Graph.Mcp.Server.dll", new[] { "--root", examples }, null);
            try
            {
                var hello = Call("initialize", new { protocolVersion = "2025-11-25", capabilities = new { },
                    clientInfo = new { name = "graph-release-smoke", version = "1.0.0" } });
                Check(hello.GetProperty("serverInfo").GetProperty("version").GetString() == ReleaseVersion, "Wrong MCP version");
                Send(new { jsonrpc = "2.0", method = "notifications/initialized" });
            }
            catch { Dispose(); throw; }
        }

        private void Send(object message)
        {
            process.StandardInput.WriteLine(JsonSerializer.Serialize(message));
            process.StandardInput.Flush();
        }

        internal JsonElement Call(string method, object arguments)
        {
            int id = ++nextId;
            Send(new { jsonrpc = "2.0", id, method, @params = arguments });
            string? line = process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            Check(line != null, "MCP server stopped before replying");
            using var reply = JsonDocument.Parse(line!);
            Check(reply.RootElement.GetProperty("id").GetInt32() == id, "MCP reply ID mismatch");
            Check(reply.RootElement.TryGetProperty("result", out var result), line!);
            return result.Clone();
        }

        public void Dispose()
        {
            process.StandardInput.Close();
            if (!process.WaitForExit(3000)) process.Kill(entireProcessTree: true);
            process.Dispose();
        }
    }
}
