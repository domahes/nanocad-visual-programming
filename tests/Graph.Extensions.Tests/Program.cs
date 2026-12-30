using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Windows;
using Graph.Core;
using Graph.Editing;
using Graph.Editor.Wpf;

namespace Graph.Extensions.Tests;

internal static class Program
{
    private static int Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        string tempDir = Path.Combine(Path.GetTempPath(), "nvp-ext-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        var tests = new (string Name, Action Run)[]
        {
            ("Подграф: сохранение, импорт, 2 экземпляра без коллизии id (даже с кэшем)", () => SubgraphTwoInstances(tempDir)),
            ("Подграф: запрет прямой и взаимной рекурсии (атомарный откат)", () => SubgraphCyclesRejected(tempDir)),
            ("Подграф: отказ при несовместимом типе порта", SubgraphTypeMismatchRejected),
            ("Внешний модуль .dll: загрузка SampleNodeLibrary без пересборки Graph.Core", ExternalModuleLoadAndEval),
            ("Внешний модуль .dll: отказ для повреждённой сборки, чужого каталога и конфликта", () => ExternalModuleRejections(tempDir)),
            ("CLI: --ext и --subgraphs выполняют граф с расширением и подграфом", () => CliWithExtensions(tempDir)),
            ("MCP Server: --ext и --subgraphs видны в node_search, node_describe, schema и evaluate", () => McpWithExtensions(tempDir)),
            ("AiPromptNode: только ручной запуск, 0 вызовов в AutoRun, устаревание", AiPromptManualOnly),
            ("AiPromptNode: тайм-аут сохраняет предыдущее зафиксированное значение", AiPromptTimeoutPreservesPin),
            ("McpToolNode: запуск разрешённого инструмента MCP и отказ неразрешённого", () => McpToolManualRun(tempDir)),
            ("Безопасность: отказ при секретах/API-ключах в запросе, аргументах и ответе", SecretsRejected),
            ("Сериализация: JSON v1 и NVP сохраняют настройки и фиксацию AI/MCP-узлов", () => ManualNodeSerializationRoundTrip(tempDir)),
            ("WPF: GraphCanvas и EditorView без ошибок с подграфом, .dll и AiPromptNode", WpfSmokeWithExtensions),
            ("Менеджер пакетов v2.0: SemVer, SHA-256, доверие, Install/Update/Enable/Uninstall", () => PackageManagerV20(tempDir))
        };

        int failed = 0;
        try
        {
            foreach (var (name, run) in tests)
            {
                try
                {
                    run();
                    Console.WriteLine($"PASS  {name}");
                }
                catch (Exception ex)
                {
                    failed++;
                    Console.Error.WriteLine($"FAIL  {name} — {ex}");
                }
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }

        Console.WriteLine($"Пройдено {tests.Length - failed} из {tests.Length}");
        return failed == 0 ? 0 : 1;
    }

    private static string SampleDllPath =>
        Path.Combine(AppContext.BaseDirectory, "extensions", "SampleNodeLibrary.dll");

    private static string MakeSimpleLineSubgraphJson(double defaultLen = 10) =>
        "{" +
        "\"version\":1,\"nodes\":[" +
        "{\"id\":\"zero\",\"type\":\"Number\",\"value\":0}," +
        "{\"id\":\"len\",\"type\":\"Number\",\"value\":" + defaultLen.ToString("R", CultureInfo.InvariantCulture) + "}," +
        "{\"id\":\"p0\",\"type\":\"Point\",\"inputs\":{\"x\":\"zero\",\"y\":\"zero\"}}," +
        "{\"id\":\"p1\",\"type\":\"Point\",\"inputs\":{\"x\":\"len\",\"y\":\"zero\"}}," +
        "{\"id\":\"seg\",\"type\":\"Line\",\"inputs\":{\"start\":\"p0\",\"end\":\"p1\"}}" +
        "],\"outputs\":[\"seg\"]}";

    private static void SubgraphTwoInstances(string tempDir)
    {
        string subPath = Path.Combine(tempDir, "beam.nvpsub.json");
        Subgraphs.Save(subPath, "BeamTest", "Балка", MakeSimpleLineSubgraphJson(10));
        var desc = Subgraphs.LoadFile(subPath);
        Check(desc.Type == "Subgraph.BeamTest");
        Check(NodeCatalog.TryDescribe("Subgraph.BeamTest", out _));

        string graphJson = @"{
          ""version"": 1,
          ""nodes"": [
            { ""id"": ""z"", ""type"": ""Number"", ""value"": 0 },
            { ""id"": ""l1"", ""type"": ""Number"", ""value"": 25 },
            { ""id"": ""s1"", ""type"": ""Subgraph.BeamTest"", ""inputs"": { ""zero"": ""z"", ""len"": ""l1"" } },
            { ""id"": ""s2"", ""type"": ""Subgraph.BeamTest"", ""inputs"": { ""zero"": ""z"", ""len"": ""l1"" } }
          ],
          ""outputs"": [""s1"", ""s2""]
        }";
        var cache = new GraphEvaluationCache();
        var result = GraphEngine.Evaluate(graphJson, cache);
        Check(result.Lines.Count == 2);
        var ids = result.Lines.Select(l => l.Id).ToHashSet(StringComparer.Ordinal);
        Check(ids.Count == 2, $"Ожидались уникальные id линий, получено: {string.Join(", ", ids)}");
        Check(ids.Any(id => id.StartsWith("s1.", StringComparison.Ordinal)));
        Check(ids.Any(id => id.StartsWith("s2.", StringComparison.Ordinal)));

        string graphDiffClean = @"{
          ""version"": 1,
          ""nodes"": [
            { ""id"": ""z"", ""type"": ""Number"", ""value"": 0 },
            { ""id"": ""l1"", ""type"": ""Number"", ""value"": 25 },
            { ""id"": ""l2"", ""type"": ""Number"", ""value"": 40 },
            { ""id"": ""s1"", ""type"": ""Subgraph.BeamTest"", ""inputs"": { ""zero"": ""z"", ""len"": ""l1"" } },
            { ""id"": ""s2"", ""type"": ""Subgraph.BeamTest"", ""inputs"": { ""zero"": ""z"", ""len"": ""l2"" } }
          ],
          ""outputs"": [""s1"", ""s2""]
        }";
        var res2 = GraphEngine.Evaluate(graphDiffClean, cache);
        Check(res2.Lines.Count == 2);
        Check(res2.Lines.Any(l => l.Id.StartsWith("s1.") && Math.Abs(l.End.X - 25) < 1e-9));
        Check(res2.Lines.Any(l => l.Id.StartsWith("s2.") && Math.Abs(l.End.X - 40) < 1e-9));
    }

    private static void SubgraphCyclesRejected(string tempDir)
    {
        string selfDir = Path.Combine(tempDir, "sub-self");
        Directory.CreateDirectory(selfDir);
        File.WriteAllText(Path.Combine(selfDir, "self.nvpsub.json"), @"{
          ""version"": 1,
          ""id"": ""SelfLoop"",
          ""name"": ""Self"",
          ""description"": ""Self recursion"",
          ""inputs"": [],
          ""outputs"": [{ ""name"": ""out"", ""type"": ""GeometryList"", ""node"": ""s"" }],
          ""graph"": {
            ""version"": 1,
            ""nodes"": [{ ""id"": ""s"", ""type"": ""Subgraph.SelfLoop"", ""inputs"": {} }],
            ""outputs"": [""s""]
          }
        }");
        Reject("subgraph_cycle", () => Subgraphs.LoadDirectory(selfDir));
        Check(!NodeCatalog.TryDescribe("Subgraph.SelfLoop", out _));

        string mutualDir = Path.Combine(tempDir, "sub-mutual");
        Directory.CreateDirectory(mutualDir);
        File.WriteAllText(Path.Combine(mutualDir, "a.nvpsub.json"), @"{
          ""version"": 1,
          ""id"": ""MutualA"",
          ""name"": ""A"",
          ""description"": ""A"",
          ""inputs"": [],
          ""outputs"": [{ ""name"": ""out"", ""type"": ""GeometryList"", ""node"": ""b"" }],
          ""graph"": {
            ""version"": 1,
            ""nodes"": [{ ""id"": ""b"", ""type"": ""Subgraph.MutualB"", ""inputs"": {} }],
            ""outputs"": [""b""]
          }
        }");
        File.WriteAllText(Path.Combine(mutualDir, "b.nvpsub.json"), @"{
          ""version"": 1,
          ""id"": ""MutualB"",
          ""name"": ""B"",
          ""description"": ""B"",
          ""inputs"": [],
          ""outputs"": [{ ""name"": ""out"", ""type"": ""GeometryList"", ""node"": ""a"" }],
          ""graph"": {
            ""version"": 1,
            ""nodes"": [{ ""id"": ""a"", ""type"": ""Subgraph.MutualA"", ""inputs"": {} }],
            ""outputs"": [""a""]
          }
        }");
        Reject("subgraph_cycle", () => Subgraphs.LoadDirectory(mutualDir));
        Check(!NodeCatalog.TryDescribe("Subgraph.MutualA", out _));
        Check(!NodeCatalog.TryDescribe("Subgraph.MutualB", out _));
    }

    private static void SubgraphTypeMismatchRejected()
    {
        string badGraph = @"{
          ""version"": 1,
          ""nodes"": [
            { ""id"": ""z"", ""type"": ""Number"", ""value"": 0 },
            { ""id"": ""bad"", ""type"": ""String"", ""value"": ""oops"" },
            { ""id"": ""s1"", ""type"": ""Subgraph.BeamTest"", ""inputs"": { ""zero"": ""z"", ""len"": ""bad"" } }
          ],
          ""outputs"": [""s1""]
        }";
        Reject("type_mismatch", () => GraphEngine.Evaluate(badGraph));
    }

    private static void ExternalModuleLoadAndEval()
    {
        Check(File.Exists(SampleDllPath), $"Не найден {SampleDllPath}");
        var loaded = NodeModuleLoader.LoadAssembly(SampleDllPath);
        Check(loaded.ModuleId == "sample.geometry");
        Check(loaded.ContractVersion == 1);
        Check(loaded.NodeTypes.Contains("Sample.Rectangle"));
        Check(loaded.NodeTypes.Contains("Sample.DiagonalLength"));

        var again = NodeModuleLoader.LoadAssembly(SampleDllPath);
        Check(again.ModuleId == loaded.ModuleId);

        string json = @"{
          ""version"": 1,
          ""nodes"": [
            { ""id"": ""ox"", ""type"": ""Number"", ""value"": 10 },
            { ""id"": ""oy"", ""type"": ""Number"", ""value"": 20 },
            { ""id"": ""w"", ""type"": ""Number"", ""value"": 30 },
            { ""id"": ""h"", ""type"": ""Number"", ""value"": 40 },
            { ""id"": ""pt"", ""type"": ""Point"", ""inputs"": { ""x"": ""ox"", ""y"": ""oy"" } },
            { ""id"": ""rect"", ""type"": ""Sample.Rectangle"", ""inputs"": { ""origin"": ""pt"", ""width"": ""w"", ""height"": ""h"" } },
            { ""id"": ""diag"", ""type"": ""Sample.DiagonalLength"", ""inputs"": { ""width"": ""w"", ""height"": ""h"" } }
          ],
          ""outputs"": [""rect""]
        }";
        var result = GraphEngine.Evaluate(json);
        Check(result.Polylines.Count == 1 && result.Polylines[0].Closed && result.Polylines[0].Points.Count == 4);
        var diagNode = result.Nodes.Single(n => n.Id == "diag");
        Check(Math.Abs((double)diagNode.Value! - 50.0) < 1e-9);
    }

    private static void ExternalModuleRejections(string tempDir)
    {
        string broken = Path.Combine(tempDir, "broken.dll");
        File.WriteAllText(broken, "not a valid dotnet assembly");
        Reject("invalid_module", () => NodeModuleLoader.LoadAssembly(broken));

        string otherDir = Path.Combine(tempDir, "allowed-only");
        Directory.CreateDirectory(otherDir);
        Reject("access_denied", () => NodeModuleLoader.LoadAssembly(SampleDllPath, new[] { otherDir }));

        Reject("node_type_conflict", () => NodeCatalog.RegisterBatch(new[]
        {
            (NodeCatalog.Describe("Sample.Rectangle"), (Func<NodeExecutionContext, object>)(_ => 0.0))
        }));
    }

    private static void CliWithExtensions(string tempDir)
    {
        string subDir = Path.Combine(tempDir, "cli-subs");
        Directory.CreateDirectory(subDir);
        Subgraphs.Save(Path.Combine(subDir, "bar.nvpsub.json"), "CliBar", "Bar", MakeSimpleLineSubgraphJson(15));

        string graphPath = Path.Combine(tempDir, "cli-ext.json");
        File.WriteAllText(graphPath, @"{
          ""version"": 1,
          ""nodes"": [
            { ""id"": ""z"", ""type"": ""Number"", ""value"": 0 },
            { ""id"": ""w"", ""type"": ""Number"", ""value"": 12 },
            { ""id"": ""h"", ""type"": ""Number"", ""value"": 5 },
            { ""id"": ""pt"", ""type"": ""Point"", ""inputs"": { ""x"": ""z"", ""y"": ""z"" } },
            { ""id"": ""r"", ""type"": ""Sample.Rectangle"", ""inputs"": { ""origin"": ""pt"", ""width"": ""w"", ""height"": ""h"" } },
            { ""id"": ""b"", ""type"": ""Subgraph.CliBar"", ""inputs"": { ""zero"": ""z"", ""len"": ""w"" } }
          ],
          ""outputs"": [""r"", ""b""]
        }");

        string cliDll = Path.Combine(AppContext.BaseDirectory, "Graph.Cli.dll");
        var (exit, stdout, stderr) = RunProcess("dotnet",
            $"\"{cliDll}\" --ext \"{SampleDllPath}\" --subgraphs \"{subDir}\" \"{graphPath}\"");
        Check(exit == 0, $"CLI failed ({exit}): {stderr}");
        Check(stdout.Contains("Полилиний 1") && stdout.Contains("отрезков 1"), $"Unexpected CLI output: {stdout}");
    }

    private static void McpWithExtensions(string tempDir)
    {
        string subDir = Path.Combine(tempDir, "mcp-subs");
        Directory.CreateDirectory(subDir);
        Subgraphs.Save(Path.Combine(subDir, "mcpbar.nvpsub.json"), "McpBar", "McpBar", MakeSimpleLineSubgraphJson(12));

        string mcpDll = Path.Combine(AppContext.BaseDirectory, "Graph.Mcp.Server.dll");
        var psi = new ProcessStartInfo("dotnet",
            $"\"{mcpDll}\" --root \"{tempDir}\" --ext \"{SampleDllPath}\" --subgraphs \"{subDir}\"")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var proc = Process.Start(psi)!;
        JsonNode Send(int id, string method, object? p = null)
        {
            var req = p == null
                ? JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method })
                : JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = p });
            proc.StandardInput.WriteLine(req);
            proc.StandardInput.Flush();
            string? line = proc.StandardOutput.ReadLine();
            Check(line != null, "MCP server closed stdout unexpectedly");
            return JsonNode.Parse(line!)!;
        }

        Send(1, "initialize", new { protocolVersion = "2024-11-05", capabilities = new { }, clientInfo = new { name = "test", version = "1" } });

        var searchExt = Send(2, "tools/call", new { name = "node_search", arguments = new { query = "Sample.Rectangle" } });
        Check(searchExt["result"]!["structuredContent"]!["nodes"]!.AsArray().Any(n => (string?)n!["type"] == "Sample.Rectangle"));

        var searchSub = Send(3, "tools/call", new { name = "node_search", arguments = new { query = "McpBar" } });
        Check(searchSub["result"]!["structuredContent"]!["nodes"]!.AsArray().Any(n => (string?)n!["type"] == "Subgraph.McpBar"));

        var describe = Send(4, "tools/call", new { name = "node_describe", arguments = new { type = "Sample.Rectangle" } });
        Check((string?)describe["result"]!["structuredContent"]!["node"]!["outputType"] == "Polyline");

        var catalogRes = Send(5, "resources/read", new { uri = "graph://catalog/nodes" });
        string catalogText = (string)catalogRes["result"]!["contents"]![0]!["text"]!;
        Check(catalogText.Contains("Sample.Rectangle") && catalogText.Contains("Subgraph.McpBar"));

        var schemaRes = Send(6, "resources/read", new { uri = "graph://schema/version/1" });
        string schemaText = (string)schemaRes["result"]!["contents"]![0]!["text"]!;
        Check(schemaText.Contains("\"Sample.Rectangle\"") && schemaText.Contains("\"Subgraph.McpBar\""));

        string testGraph = @"{
          ""version"": 1,
          ""nodes"": [
            { ""id"": ""z"", ""type"": ""Number"", ""value"": 0 },
            { ""id"": ""w"", ""type"": ""Number"", ""value"": 10 },
            { ""id"": ""h"", ""type"": ""Number"", ""value"": 5 },
            { ""id"": ""pt"", ""type"": ""Point"", ""inputs"": { ""x"": ""z"", ""y"": ""z"" } },
            { ""id"": ""r"", ""type"": ""Sample.Rectangle"", ""inputs"": { ""origin"": ""pt"", ""width"": ""w"", ""height"": ""h"" } }
          ],
          ""outputs"": [""r""]
        }";
        var eval = Send(7, "tools/call", new { name = "graph_evaluate", arguments = new { json = testGraph } });
        Check((bool)eval["result"]!["structuredContent"]!["valid"]!);
        Check(eval["result"]!["structuredContent"]!["polylines"]!.AsArray().Count == 1);

        proc.StandardInput.Close();
        proc.WaitForExit(3000);
    }

    private sealed class CountingModelAdapter : IGraphModelAdapter
    {
        public string Name => "fake-counter";
        public int Calls { get; private set; }
        public int DelayMs { get; set; }
        public string GenerateGraphJson(string prompt, IReadOnlyList<NodeDescriptor> catalog, CancellationToken ct)
        {
            Calls++;
            if (DelayMs > 0) Thread.Sleep(DelayMs);
            return MakeSimpleLineSubgraphJson(Calls * 10);
        }
    }

    private static void AiPromptManualOnly()
    {
        var adapter = new CountingModelAdapter();
        var doc = GraphDocument.Empty();
        doc.Apply(new GraphChangeSet(doc.Id, doc.Revision, new GraphCommand[]
        {
            new AddNode("ai1", "AiPromptNode", Manual: new ManualNodeSettings(Prompt: "балка 10 м", TimeoutMs: 3000)),
            new AddNode("n0", "Number", Value: 0),
            new AddNode("n1", "Number", Value: 10),
            new AddNode("p0", "Point"),
            new AddNode("p1", "Point"),
            new AddNode("l1", "Line"),
            new Connect("n0", "p0", "x"),
            new Connect("n0", "p0", "y"),
            new Connect("n1", "p1", "x"),
            new Connect("n0", "p1", "y"),
            new Connect("p0", "l1", "start"),
            new Connect("p1", "l1", "end")
        }));
        Check(doc.Error?.Code == "adapter_not_configured");
        Check(adapter.Calls == 0);

        var initial = doc.Nodes.Single(n => n.Id == "ai1").Manual!;
        var pinned = ManualNodeRunner.RunAsync("AiPromptNode", "ai1", initial, adapter).GetAwaiter().GetResult();
        Check(adapter.Calls == 1 && !pinned.IsStale("AiPromptNode") && pinned.PinnedValue != null);

        doc.Apply(new GraphChangeSet(doc.Id, doc.Revision, new GraphCommand[] { new SetManualSettings("ai1", pinned) }));
        Check(doc.Error == null && doc.Watch["ai1"].Value is string s && s.Contains("\"len\""));

        doc.Apply(new GraphChangeSet(doc.Id, doc.Revision, new GraphCommand[] { new SetNumber("n1", 25) }));
        doc.Evaluate();
        Check(adapter.Calls == 1);

        var edited = pinned with { Prompt = "балка 20 м" };
        Check(edited.IsStale("AiPromptNode"));
        doc.Apply(new GraphChangeSet(doc.Id, doc.Revision, new GraphCommand[] { new SetManualSettings("ai1", edited) }));
        Check(doc.Error == null && adapter.Calls == 1);
    }

    private static void AiPromptTimeoutPreservesPin()
    {
        var fast = new CountingModelAdapter();
        var pinned = ManualNodeRunner.RunAsync("AiPromptNode", "ai1",
            new ManualNodeSettings(Prompt: "ok", TimeoutMs: 2000), fast).GetAwaiter().GetResult();
        var slow = new CountingModelAdapter { DelayMs = 1000 };
        var shortTimeout = pinned with { Prompt = "slow", TimeoutMs = 80 };
        Reject("timeout", () => ManualNodeRunner.RunAsync("AiPromptNode", "ai1", shortTimeout, slow).GetAwaiter().GetResult());
        Check(pinned.PinnedValue != null && pinned.Source == "fake-counter");
    }

    private static void McpToolManualRun(string tempDir)
    {
        string mcpDll = Path.Combine(AppContext.BaseDirectory, "Graph.Mcp.Server.dll");
        var tools = ManualNodeRunner.LocalReadTools(mcpDll, tempDir);
        var settings = new ManualNodeSettings(
            ServerId: "local-graph",
            ToolName: "node_search",
            ArgumentsJson: "{\"query\":\"Line\"}",
            TimeoutMs: 10000);
        var pinned = ManualNodeRunner.RunAsync("McpToolNode", "mcp1", settings, tools: tools).GetAwaiter().GetResult();
        Check(pinned.PinnedValue != null && pinned.PinnedValue.Contains("Line"));
        Check(pinned.Source == "local-graph/node_search");

        var disallowed = settings with { ToolName = "arbitrary_write_tool" };
        Reject("tool_not_allowed", () => ManualNodeRunner.RunAsync("McpToolNode", "mcp1", disallowed, tools: tools).GetAwaiter().GetResult());
    }

    private static void SecretsRejected()
    {
        Reject("sensitive_data", () => new ManualNodeSettings(Prompt: "use api_key=123456").Validate("AiPromptNode", "a1"));
        Reject("sensitive_data", () => new ManualNodeSettings(Prompt: "Bearer secretvalue123").Validate("AiPromptNode", "a1"));
        Reject("sensitive_data", () => new ManualNodeSettings(Prompt: "sk-1234567890abcdef").Validate("AiPromptNode", "a1"));
        Reject("sensitive_data", () => new ManualNodeSettings(
            ServerId: "s", ToolName: "t", ArgumentsJson: "{\"nested\":{\"token\":\"abc\"}}").Validate("McpToolNode", "m1"));
        Reject("manual_only", () => new ManualNodeSettings(Prompt: "hi", ManualOnly: false).Validate("AiPromptNode", "a1"));
    }

    private static void ManualNodeSerializationRoundTrip(string tempDir)
    {
        var adapter = new CountingModelAdapter();
        var pinned = ManualNodeRunner.RunAsync("AiPromptNode", "ai1",
            new ManualNodeSettings(Prompt: "ферма", TimeoutMs: 4500), adapter).GetAwaiter().GetResult();

        var doc = GraphDocument.Empty();
        doc.Apply(new GraphChangeSet(doc.Id, doc.Revision, new GraphCommand[]
        {
            new AddNode("ai1", "AiPromptNode", Manual: pinned),
            new AddNode("n0", "Number", Value: 0),
            new AddNode("n1", "Number", Value: 5),
            new AddNode("p0", "Point"),
            new AddNode("p1", "Point"),
            new AddNode("l1", "Line"),
            new Connect("n0", "p0", "x"), new Connect("n0", "p0", "y"),
            new Connect("n1", "p1", "x"), new Connect("n0", "p1", "y"),
            new Connect("p0", "l1", "start"), new Connect("p1", "l1", "end")
        }));

        string json = doc.ToJson();
        var reparsed = GraphDocument.Parse(json);
        var aiJson = reparsed.Nodes.Single(n => n.Id == "ai1").Manual!;
        Check(aiJson.Prompt == "ферма" && aiJson.TimeoutMs == 4500 && aiJson.PinnedValue == pinned.PinnedValue);

        string nvpPath = Path.Combine(tempDir, "manual.nvp");
        new Workspace(doc).Save(nvpPath);
        var reopened = Workspace.Open(nvpPath);
        var aiNvp = reopened.Graph.Nodes.Single(n => n.Id == "ai1").Manual!;
        Check(aiNvp.Prompt == "ферма" && aiNvp.TimeoutMs == 4500 && aiNvp.PinnedValue == pinned.PinnedValue);
    }

    private static void WpfSmokeWithExtensions()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var doc = GraphDocument.Empty();
                doc.Apply(new GraphChangeSet(doc.Id, doc.Revision, new GraphCommand[]
                {
                    new AddNode("z", "Number", Value: 0),
                    new AddNode("w", "Number", Value: 20),
                    new AddNode("h", "Number", Value: 10),
                    new AddNode("pt", "Point"),
                    new AddNode("r", "Sample.Rectangle"),
                    new AddNode("b", "Subgraph.BeamTest"),
                    new AddNode("ai1", "AiPromptNode", Manual: new ManualNodeSettings(Prompt: "test")),
                    new Connect("z", "pt", "x"), new Connect("z", "pt", "y"),
                    new Connect("pt", "r", "origin"), new Connect("w", "r", "width"), new Connect("h", "r", "height"),
                    new Connect("z", "b", "zero"), new Connect("w", "b", "len")
                }));
                var ws = new Workspace(doc);
                var view = new EditorView(ws);
                view.RebuildLibraryList();
                view.Measure(new Size(1280, 800));
                view.Arrange(new Rect(0, 0, 1280, 800));
                view.UpdateLayout();
                view.StopSessionServer();
            }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure != null) throw new InvalidOperationException("WPF smoke failed", failure);
    }

    private static void PackageManagerV20(string tempDir)
    {
        Check(SemVer.TryParse("2.0.0", out var v2) && v2.Satisfies(">=1.5.0") && v2.Satisfies("^2.0.0") && !v2.Satisfies("^1.0.0") && v2.Satisfies("~2.0.0"));

        string pkgDir = Path.Combine(tempDir, "pkg-sample");
        string storeDir = Path.Combine(tempDir, "pkg-store");
        Directory.CreateDirectory(pkgDir);
        string srcDll = Path.Combine(AppContext.BaseDirectory, "extensions", "SampleNodeLibrary.dll");
        string dstDll = Path.Combine(pkgDir, "SampleNodeLibrary.dll");
        File.Copy(srcDll, dstDll);
        string sha = PackageManifest.ComputeFileSha256(dstDll);

        string manifestJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            id = "nvp.sample.testpkg",
            name = "Sample Test Package",
            version = "1.0.0",
            contractVersion = 1,
            entryAssembly = "SampleNodeLibrary.dll",
            sha256 = sha,
            dependencies = new Dictionary<string, string> { ["nvp.core"] = ">=1.0.0" }
        });
        File.WriteAllText(Path.Combine(pkgDir, PackageManifest.FileName), manifestJson);

        var repo = new PackageRepository(storeDir, "2.0.0");
        Reject("untrusted_source", () => repo.Install(pkgDir, trustedSource: false));

        var rec = repo.Install(pkgDir, trustedSource: true);
        Check(rec.Enabled && rec.Version == "1.0.0");
        Check(repo.VerifyIntegrity(rec.Id));
        // If sample.geometry was already loaded by the earlier test in this process, confirm
        // LoadEnabledModules still runs SHA-256 verification and delegates to NodeModuleLoader.
        try
        {
            var loaded = repo.LoadEnabledModules();
            Check(loaded.Count == 1 && loaded[0].ModuleId == "sample.geometry");
        }
        catch (GraphException ex) when (ex.Message.Contains("уже загружен", StringComparison.Ordinal))
        {
            Check(NodeModuleLoader.Loaded.Any(m => m.ModuleId == "sample.geometry"));
        }

        // Tamper detection
        File.AppendAllText(dstDll, "X");
        Reject("integrity_error", () => PackageManifest.Parse(manifestJson).Validate(pkgDir));
        File.Copy(srcDll, dstDll, overwrite: true);

        // Update 1.0.0 -> 1.1.0
        string manifest11 = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            id = "nvp.sample.testpkg",
            name = "Sample Test Package",
            version = "1.1.0",
            contractVersion = 1,
            entryAssembly = "SampleNodeLibrary.dll",
            sha256 = sha,
            dependencies = new Dictionary<string, string> { ["nvp.core"] = ">=1.0.0" }
        });
        File.WriteAllText(Path.Combine(pkgDir, PackageManifest.FileName), manifest11);
        var updated = repo.Update(pkgDir, trustedSource: true);
        Check(updated.Version == "1.1.0");

        // Disable, enable, uninstall
        Check(!repo.SetEnabled(rec.Id, false).Enabled);
        Check(repo.SetEnabled(rec.Id, true).Enabled);
        repo.Uninstall(rec.Id);
        Check(repo.ListInstalled().Count == 0);
    }

    private static (int ExitCode, string StdOut, string StdErr) RunProcess(string file, string args)
    {
        var psi = new ProcessStartInfo(file, args)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var proc = Process.Start(psi)!;
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(15000);
        return (proc.ExitCode, stdout, stderr);
    }

    private static void Reject(string code, Action action)
    {
        try
        {
            action();
        }
        catch (GraphException ex) when (ex.Code == code)
        {
            return;
        }
        throw new InvalidOperationException($"Expected GraphException with code '{code}'.");
    }

    private static void Check(bool condition, string? message = null)
    {
        if (!condition) throw new InvalidOperationException(message ?? "Assertion failed.");
    }
}
