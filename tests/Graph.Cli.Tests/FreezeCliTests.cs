using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace Graph.Cli.Tests;

internal static class FreezeCliTests
{
    public static void PartialNoExportOrCadSync()
    {
        string directory = Path.Combine(Path.GetTempPath(), "nvp-freeze-cli-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var json = JsonNode.Parse(File.ReadAllText("examples/truss.json"))!;
            json["nodes"]!.AsArray().Single(n => (string?)n!["id"] == "base")!["frozen"] = true;
            string graph = Path.Combine(directory, "frozen.json");
            string svg = Path.Combine(directory, "preview.svg");
            string csv = Path.Combine(directory, "table.csv");
            File.WriteAllText(graph, json.ToJsonString());
            var (code, output) = Run(graph);
            Check(code == 3 && output.Contains("PARTIAL", StringComparison.Ordinal) && output.Contains("omitted outputs=base", StringComparison.Ordinal));
            Check(Run(graph, "--svg", svg).Code == 1 && !File.Exists(svg));
            Check(Run("table-export", graph, "--out", csv, "--root", directory, "--approve").Code == 1 && !File.Exists(csv));
            // Reject before any attempt to contact CAD: no live host or DWG is needed to prove the guard.
            Check(Run("cad-plan", graph, "--pipe", "nvp-nonexistent-" + Guid.NewGuid().ToString("N")).Output.Contains("Freeze", StringComparison.Ordinal));
            Check(Run("cad-request-apply", graph, "--request-id", "fixture", "--pipe", "nvp-nonexistent").Output.Contains("Freeze", StringComparison.Ordinal));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static (int Code, string Output) Run(params string[] args)
    {
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Graph.Cli.dll"));
        foreach (string arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new Exception("Cannot start CLI.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(10000))
        {
            process.Kill(entireProcessTree: true);
            throw new Exception("CLI did not finish.");
        }
        return (process.ExitCode, stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult());
    }
    private static void Check(bool ok) { if (!ok) throw new Exception("Freeze CLI assertion failed."); }
}
