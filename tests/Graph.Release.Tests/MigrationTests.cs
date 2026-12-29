using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using Graph.Core;
using Graph.Editing;
using Graph.Editor.Wpf;

namespace Graph.Release.Tests;

internal static class MigrationTests
{
    public static void Run(string repoRoot, string buildDir)
    {
        string directory = Path.Combine(buildDir, "migration-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var truss = Path.Combine(repoRoot, "examples", "truss.json");
            JsonV1(truss, directory);
            LegacyProjects(truss, directory);
            BimProject(Path.Combine(repoRoot, "examples", "3d", "frame-2floor.json"), directory);
            RejectInvalidFiles(truss, directory);
            CliMigration(buildDir, directory);
        }
        finally
        {
            foreach (string path in Directory.EnumerateFiles(directory)) File.Delete(path);
            Directory.Delete(directory);
        }
    }

    private static void JsonV1(string truss, string directory)
    {
        var result = GraphMigrator.Read(truss);
        var original = GraphEngine.Load(truss);
        var normalized = GraphEngine.Evaluate(result.Json);
        Check(original.Lines.SequenceEqual(normalized.Lines) &&
              original.Outputs.SequenceEqual(normalized.Outputs), "Migration changed JSON geometry or output order.");

        string path = Path.Combine(directory, "current.json");
        File.WriteAllText(path, result.Json);
        Check(!GraphMigrator.Read(path).Changed, "Canonical JSON did not pass its second check.");

        File.WriteAllText(path, result.Json, new UTF8Encoding(true));
        Check(GraphMigrator.Read(path) is { Changed: true } bom && bom.Json == result.Json,
            "UTF-8 BOM was not recognized as a normalization change.");

        var draft = JsonNode.Parse(result.Json)!.AsObject();
        draft["nodes"]!.AsArray().Single(n => (string?)n!["id"] == "half")!["value"] = 0;
        File.WriteAllText(path, draft.ToJsonString());
        var normalizedDraft = GraphMigrator.Read(path);
        Check(normalizedDraft.Diagnostics.Any(d => d.Code == "zero_length") &&
              GraphDocument.Parse(normalizedDraft.Json).Nodes.Single(n => n.Id == "half").Value == 0,
            "An editable JSON graph with an evaluation error was not preserved.");
    }

    private static void LegacyProjects(string truss, string directory)
    {
        string oldPath = Path.Combine(directory, "v0.2.nvp");
        string oldText = LegacyNvp(truss).ToJsonString();
        File.WriteAllText(oldPath, oldText);
        var migrated = GraphMigrator.Read(oldPath);
        Check(migrated.Changed && migrated.Diagnostics.Count == 0, "Failed to migrate a v0.2 project.");

        string currentPath = Path.Combine(directory, "current.nvp");
        File.WriteAllText(currentPath, migrated.Json);
        Check(!GraphMigrator.Read(currentPath).Changed, "NVP migration wasn't idempotent.");
        Check(File.ReadAllText(oldPath) == oldText, "Read-only API changed the input file.");
        using (var document = JsonDocument.Parse(migrated.Json))
        {
            var node = document.RootElement.GetProperty("Nodes")[0];
            Check(!node.GetProperty("BoolValue").GetBoolean() && node.GetProperty("StringValue").GetString() == "" &&
                  node.GetProperty("Manual").ValueKind == JsonValueKind.Null, "Missing legacy fields were not filled.");
        }
        var oldWorkspace = Workspace.Open(oldPath);
        var currentWorkspace = Workspace.Open(currentPath);
        Check(oldWorkspace.Graph.Result!.Lines.SequenceEqual(currentWorkspace.Graph.Result!.Lines) &&
              oldWorkspace.Positions.All(kv => currentWorkspace.Positions[kv.Key] == kv.Value) &&
              currentWorkspace.Positions["zero"] == new Point(0.125, -0.25),
              "Opening migrated NVP in WPF changed geometry or canvas coordinates.");
        currentWorkspace.Save(currentPath);
        Check(!GraphMigrator.Read(currentPath).Changed, "Editor save and migration use different NVP formats.");

        // v0.4 saved BoolValue and StringValue, then v0.7 added Manual.
        var project = LegacyNvp(truss);
        var nodes = project["Nodes"]!.AsArray();
        nodes.Add(Placed("gate", "Boolean", true, ""));
        nodes.Add(Placed("caption", "String", false, "Рама №2"));
        string typedPath = Path.Combine(directory, "v0.4.nvp");
        File.WriteAllText(typedPath, project.ToJsonString());
        var typed = NvpProject.Parse(GraphMigrator.Read(typedPath).Json);
        Check(typed.Graph.Nodes.Single(n => n.Id == "gate").BoolValue &&
              typed.Graph.Nodes.Single(n => n.Id == "caption").StringValue == "Рама №2",
              "Typed literals were lost during migration.");

        var manual = new ManualNodeSettings(Prompt: "Ферма", PinnedValue: "{}",
            PinnedAt: new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero), Source: "fixture");
        var manualNode = Placed("prompt", "AiPromptNode", false, "");
        manualNode["Manual"] = JsonSerializer.SerializeToNode(manual);
        nodes.Add(manualNode);
        string pinPath = Path.Combine(directory, "v0.7.nvp");
        File.WriteAllText(pinPath, project.ToJsonString());
        var withPin = NvpProject.Parse(GraphMigrator.Read(pinPath).Json);
        Check(withPin.Graph.Nodes.Single(n => n.Id == "prompt").Manual == manual, "Pinned response changed.");

        project["Outputs"] = new JsonArray();
        nodes.Add(Placed("draft", "Point", false, ""));
        string draftPath = Path.Combine(directory, "draft.nvp");
        File.WriteAllText(draftPath, project.ToJsonString());
        var draft = GraphMigrator.Read(draftPath);
        Check(draft.Diagnostics.Any(diagnostic => diagnostic is { Code: "missing_input", NodeId: "draft" }) &&
              draft.Diagnostics.Any(diagnostic => diagnostic.Code == "no_output") &&
              NvpProject.Parse(draft.Json).Graph.Outputs.Count == 0, "Incomplete project was lost.");
    }

    private static void RejectInvalidFiles(string truss, string directory)
    {
        string path = Path.Combine(directory, "invalid.nvp");
        var project = LegacyNvp(truss);
        project["Unknown"] = 1;
        File.WriteAllText(path, project.ToJsonString());
        Reject(path, "unknown_field");
        project.Remove("Unknown");
        project["Version"] = 2;
        File.WriteAllText(path, project.ToJsonString());
        Reject(path, "invalid_project");

        project["Version"] = 1;
        File.WriteAllText(path, project.ToJsonString().Replace("\"Version\":1", "\"Version\":1,\"Version\":1",
            StringComparison.Ordinal));
        Reject(path, "duplicate_field");

        string jsonPath = Path.Combine(directory, "invalid.json");
        var graph = JsonNode.Parse(File.ReadAllText(truss))!.AsObject();
        graph["version"] = 2;
        File.WriteAllText(jsonPath, graph.ToJsonString());
        Reject(jsonPath, messageFragment: "version");
        graph["version"] = 1;
        graph["nodes"]!.AsArray().Single(n => (string?)n!["id"] == "base")!["inputs"]!["legacy"] = "left";
        File.WriteAllText(jsonPath, graph.ToJsonString());
        Reject(jsonPath, messageFragment: "base.inputs.legacy");

        using (var file = File.Open(jsonPath, FileMode.Create)) file.SetLength(GraphEngine.MaxFileBytes + 1);
        Reject(jsonPath, "file_too_large");
    }

    private static void BimProject(string graph, string directory)
    {
        string path = Path.Combine(directory, "v0.8.nvp");
        var data = LegacyNvp(graph);
        foreach (var node in data["Nodes"]!.AsArray())
        {
            node!["BoolValue"] ??= false;
            node["StringValue"] ??= "";
            node["Manual"] = null;
        }
        File.WriteAllText(path, data.ToJsonString());
        var migrated = GraphMigrator.Read(path);
        var actual = NvpProject.Parse(migrated.Json).Graph.Result!;
        var expected = GraphEngine.Load(graph);
        Check(actual.TotalVolume == expected.TotalVolume &&
              actual.Boxes3D.Select(n => n.Bim).SequenceEqual(expected.Boxes3D.Select(n => n.Bim)) &&
              actual.Extrusions3D.Select(n => n.Bim).SequenceEqual(expected.Extrusions3D.Select(n => n.Bim)) &&
              actual.Lines3D.SequenceEqual(expected.Lines3D), "A v0.8 project lost BIM data or 3D geometry.");
    }

    private static void CliMigration(string buildDir, string directory)
    {
        string input = Path.Combine(directory, "v0.2.nvp");
        string output = Path.Combine(directory, "cli-migrated.nvp");
        string original = File.ReadAllText(input);
        RunCli(buildDir, expected: 0, input);
        RunCli(buildDir, expected: 3, input, "--check");
        RunCli(buildDir, expected: 0, input, "--out", output);
        RunCli(buildDir, expected: 0, output, "--check");
        Check(File.ReadAllText(output) == GraphMigrator.Read(input).Json, "CLI wrote a different format than GraphMigrator.");
        RunCli(buildDir, expected: 1, input, "--out", output);
        RunCli(buildDir, expected: 1, input, "--out", input);
        RunCli(buildDir, expected: 2, input, "--check", "--out", output);
        RunCli(buildDir, expected: 1, Path.Combine(directory, "invalid.nvp"), "--out", Path.Combine(directory, "rejected.nvp"));
        Check(File.ReadAllText(input) == original && !File.Exists(Path.Combine(directory, "rejected.nvp")),
            "CLI wrote to the input or created output for invalid data.");
    }

    private static JsonObject LegacyNvp(string truss)
    {
        var graph = JsonNode.Parse(File.ReadAllText(truss))!.AsObject();
        var nodes = new JsonArray();
        int index = 0;
        foreach (var item in graph["nodes"]!.AsArray())
        {
            var node = item!.AsObject();
            string type = (string)node["type"]!;
            var placed = new JsonObject
            {
                ["Id"] = (string?)node["id"],
                ["Type"] = type,
                ["Value"] = type == "Number" ? (double)node["value"]! : 0,
                ["Inputs"] = JsonNode.Parse(node["inputs"]?.ToJsonString() ?? "{}"),
                ["X"] = index * 100 + 0.125,
                ["Y"] = index * -25 - 0.25
            };
            if (type == "Boolean") placed["BoolValue"] = (bool)node["value"]!;
            if (type == "String") placed["StringValue"] = (string)node["value"]!;
            nodes.Add(placed);
            index++;
        }
        return new JsonObject { ["Version"] = 1, ["Nodes"] = nodes,
            ["Outputs"] = JsonNode.Parse(graph["outputs"]!.ToJsonString()) };
    }

    private static JsonObject Placed(string id, string type, bool flag, string text) => new()
    {
        ["Id"] = id, ["Type"] = type, ["Value"] = 0, ["Inputs"] = new JsonObject(),
        ["X"] = 20.5, ["Y"] = -30.5, ["BoolValue"] = flag, ["StringValue"] = text
    };

    private static void Reject(string path, string? code = null, string? messageFragment = null)
    {
        try { GraphMigrator.Read(path); }
        catch (GraphException e)
        {
            Check((code == null || e.Code == code) &&
                  (messageFragment == null || e.Message.Contains(messageFragment, StringComparison.Ordinal)),
                $"Unexpected migration error {e.Code}: {e.Message}");
            return;
        }
        throw new InvalidOperationException("Invalid input was accepted.");
    }

    private static void RunCli(string buildDir, int expected, params string[] args)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true
        };
        start.ArgumentList.Add(Path.Combine(buildDir, "Graph.Cli.dll"));
        start.ArgumentList.Add("migrate");
        foreach (string arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start CLI.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(20_000))
        {
            process.Kill();
            throw new TimeoutException("Migration CLI did not exit.");
        }
        Check(process.ExitCode == expected,
            $"Migration CLI exited {process.ExitCode}; expected {expected}. {stdout.GetAwaiter().GetResult()} {stderr.GetAwaiter().GetResult()}");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
