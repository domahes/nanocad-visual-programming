using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Windows;
using Graph.CadBridge;
using Graph.Core;
using Graph.Editing;
using Graph.Editor.Wpf;

namespace Graph.Tests3dBim;

internal static class Program
{
    private static int Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        var tests = new (string Name, Action Run)[]
        {
            ("Core 3D: frame-2floor.json (Box3D, Extrude, Line3D, ArrayLinear3D, BimElement, TotalVolume, BimTakeoff)", Frame2FloorCore),
            ("Core 3D: truss-3d.json (Point3D, Points3DZip, Polyline3D, Line3D, BimElement)", Truss3dCore),
            ("Core BIM: отказ при секрете в полях BimElement и пустой категории", BimValidationGuards),
            ("Core 3D: кэширование неизменённой ветки и валидация нулевой высоты", Core3dCacheAndErrors),
            ("CadBridge 3D/BIM: отпечаток одинаков для SyncEntity и EntitySnapshot, diff и конфликт", CadBridge3dFingerprintAndDiff),
            ("CLI: вывод 3D-геометрии, объёма и изометрического SVG", Cli3dAndSvg),
            ("MCP Server: 3D/BIM узлы в каталоге, схеме и graph_evaluate (объём совпадает с Core)", Mcp3dEvaluate),
            ("WPF: Projection XY / XZ / Iso и EditorView с 3D-графом", Wpf3dProjectionSmoke),
            ("Агенты (Пакет 8.4): сравнительный бенчмарк общего и специализированных 3D/BIM-агентов", SpecializedAgentsBenchmark)
        };

        int failed = 0;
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
        Console.WriteLine($"Пройдено {tests.Length - failed} из {tests.Length}");
        return failed == 0 ? 0 : 1;
    }

    private static string RepoRoot => FindRepoRoot();

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "examples", "3d", "frame-2floor.json")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return Directory.GetCurrentDirectory();
    }

    private static void Frame2FloorCore()
    {
        string path = Path.Combine(RepoRoot, "examples", "3d", "frame-2floor.json");
        var res = GraphEngine.Load(path);
        Check(res.Has3D);
        Check(res.Boxes3D.Count == 2, $"Expected 2 Box3D columns, got {res.Boxes3D.Count}");
        Check(res.Extrusions3D.Count == 1, $"Expected 1 Extrusion3D slab, got {res.Extrusions3D.Count}");
        Check(res.Lines3D.Count == 1, $"Expected 1 Line3D brace, got {res.Lines3D.Count}");
        Check(res.Boxes3D.All(b => b.Bim is { Category: "Column", Mark: "K1", Layer: "BIM_Columns" }));
        Check(res.Extrusions3D[0].Bim is { Category: "Slab", Mark: "P1", Layer: "BIM_Slabs" });
        Check(res.Lines3D[0].Bim is { Category: "Brace", Mark: "SV1", Layer: "BIM_Braces" });

        double expectedColsVol = 2 * (4 * 4 * 60);
        double expectedSlabVol = res.Extrusions3D[0].Volume;
        Check(expectedSlabVol > 1300 && expectedSlabVol < 1400, $"Unexpected circular slab volume: {expectedSlabVol}");
        Check(Math.Abs(res.TotalVolume - (expectedColsVol + expectedSlabVol)) < 1e-6);

        string takeoffJson = (string)res.Nodes.Single(n => n.Id == "takeoff").Value!;
        using var doc = JsonDocument.Parse(takeoffJson);
        Check(doc.RootElement.GetProperty("totalCount").GetInt32() == 4);
        Check(doc.RootElement.GetProperty("groups").GetArrayLength() == 3);
    }

    private static void Truss3dCore()
    {
        string path = Path.Combine(RepoRoot, "examples", "3d", "truss-3d.json");
        var res = GraphEngine.Load(path);
        Check(res.Has3D);
        Check(res.Lines3D.Count == 3);
        Check(res.Polylines3D.Count == 1 && res.Polylines3D[0].Points.Count == 3);
        Check(res.Polylines3D[0].Points[2].Z == 25);
        Check(res.Lines3D.All(l => l.Bim is { Category: "Truss", Mark: "F1", Layer: "BIM_Truss" }));
    }

    private static void BimValidationGuards()
    {
        string emptyCat = @"{
          ""version"": 1,
          ""nodes"": [
            { ""id"": ""z"", ""type"": ""Number"", ""value"": 0 },
            { ""id"": ""w"", ""type"": ""Number"", ""value"": 5 },
            { ""id"": ""o"", ""type"": ""Point3D"", ""inputs"": { ""x"": ""z"", ""y"": ""z"", ""z"": ""z"" } },
            { ""id"": ""b"", ""type"": ""Box3D"", ""inputs"": { ""origin"": ""o"", ""width"": ""w"", ""depth"": ""w"", ""height"": ""w"" } },
            { ""id"": ""e"", ""type"": ""String"", ""value"": """" },
            { ""id"": ""m"", ""type"": ""String"", ""value"": ""K1"" },
            { ""id"": ""bim"", ""type"": ""BimElement"", ""inputs"": { ""geometry"": ""b"", ""category"": ""e"", ""mark"": ""m"", ""material"": ""m"", ""level"": ""m"", ""layer"": ""m"" } }
          ],
          ""outputs"": [""bim""]
        }";
        Reject("invalid_bim", () => GraphEngine.Evaluate(emptyCat));

        string secretCat = emptyCat.Replace("\"value\": \"\"", "\"value\": \"api_key=abcdef123456\"");
        Reject("sensitive_data", () => GraphEngine.Evaluate(secretCat));
    }

    private static void Core3dCacheAndErrors()
    {
        string json = @"{
          ""version"": 1,
          ""nodes"": [
            { ""id"": ""z"", ""type"": ""Number"", ""value"": 0 },
            { ""id"": ""w"", ""type"": ""Number"", ""value"": 4 },
            { ""id"": ""h"", ""type"": ""Number"", ""value"": 0 },
            { ""id"": ""o"", ""type"": ""Point3D"", ""inputs"": { ""x"": ""z"", ""y"": ""z"", ""z"": ""z"" } },
            { ""id"": ""b"", ""type"": ""Box3D"", ""inputs"": { ""origin"": ""o"", ""width"": ""w"", ""depth"": ""w"", ""height"": ""h"" } }
          ],
          ""outputs"": [""b""]
        }";
        Reject("invalid_dimension", () => GraphEngine.Evaluate(json));

        string valid = json.Replace("\"value\": 0 },\n            { \"id\": \"o\"", "\"value\": 10 },\n            { \"id\": \"o\"");
        if (!valid.Contains("\"value\": 10")) valid = json.Replace("\"id\": \"h\", \"type\": \"Number\", \"value\": 0", "\"id\": \"h\", \"type\": \"Number\", \"value\": 10");
        var cache = new GraphEvaluationCache();
        var r1 = GraphEngine.Evaluate(valid, cache);
        var r2 = GraphEngine.Evaluate(valid, cache);
        Check(r1.TotalVolume == 160 && r2.TotalVolume == 160);
        Check(r2.Nodes.Single(n => n.Id == "b").FromCache);
    }

    private static void CadBridge3dFingerprintAndDiff()
    {
        var bim = new CadBimMetadata("Column", "K1", "Concrete B25", "L1");
        var syncBox = new CadSyncEntity("col1", "Box3D", "BIM_Columns",
            Origin3: new CadPoint3(0, 0, 0), Width: 4, Depth: 4, Height: 60, Bim: bim);
        var snapSame = new CadEntitySnapshot("53C", "Box3D", "BIM_Columns", 7, null, null, true,
            BoundsMin: new CadPoint3(0, 0, 0), BoundsMax: new CadPoint3(4, 4, 60), Volume: 960, Bim: bim);
        var snapMoved = snapSame with { BoundsMin = new CadPoint3(5, 0, 0), BoundsMax = new CadPoint3(9, 4, 60) };

        string hSync = CadGeometryFingerprint.Compute(syncBox);
        string hLive = CadGeometryFingerprint.Compute(snapSame);
        Check(hSync == hLive, $"Hash mismatch: sync={hSync} live={hLive}");

        var binding = new CadObjectBinding("frame", "col1", "53C", "Box3D", hSync, DateTimeOffset.UtcNow);
        var planSame = CadPlanEngine.BuildPlan("d1", "frame", 1, new[] { syncBox }, new[] { binding },
            new Dictionary<string, CadEntitySnapshot> { ["53C"] = snapSame });
        Check(planSame.UnchangedCount == 1 && planSame.ConflictCount == 0);

        var resized = syncBox with { Height = 80 };
        var planUpdate = CadPlanEngine.BuildPlan("d1", "frame", 2, new[] { resized }, new[] { binding },
            new Dictionary<string, CadEntitySnapshot> { ["53C"] = snapSame });
        Check(planUpdate.UpdateCount == 1 && planUpdate.ConflictCount == 0);

        var planConflict = CadPlanEngine.BuildPlan("d1", "frame", 3, new[] { resized }, new[] { binding },
            new Dictionary<string, CadEntitySnapshot> { ["53C"] = snapMoved });
        Check(planConflict.ConflictCount == 1);

        var syncLine3 = new CadSyncEntity("b1", "Line3D", "BIM_Braces",
            Start3: new CadPoint3(0, 0, 0), End3: new CadPoint3(60, 0, 60), Bim: bim);
        var snapLine3 = new CadEntitySnapshot("536", "Line3D", "BIM_Braces", 7, 84.85, null, false,
            Start3: new CadPoint3(0, 0, 0), End3: new CadPoint3(60, 0, 60), Bim: bim);
        Check(CadGeometryFingerprint.Compute(syncLine3) == CadGeometryFingerprint.Compute(snapLine3));
    }

    private static void Cli3dAndSvg()
    {
        string cliDll = Path.Combine(AppContext.BaseDirectory, "Graph.Cli.dll");
        string graphPath = Path.Combine(RepoRoot, "examples", "3d", "frame-2floor.json");
        string svgPath = Path.Combine(Path.GetTempPath(), "nvp-3d-" + Guid.NewGuid().ToString("N") + ".svg");
        try
        {
            var psi = new ProcessStartInfo("dotnet", $"\"{cliDll}\" \"{graphPath}\" --svg \"{svgPath}\"")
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
            Check(proc.ExitCode == 0, $"CLI failed: {stderr}");
            Check(stdout.Contains("Box3D 2") && stdout.Contains("Extrusion3D 1") && stdout.Contains("Суммарный объём"), stdout);
            string svg = File.ReadAllText(svgPath);
            Check(svg.Contains("Изометрия 3D") && svg.Contains("data-id='cols_0'") && svg.Contains("data-id='slab'"));
        }
        finally
        {
            if (File.Exists(svgPath)) File.Delete(svgPath);
        }
    }

    private static void Mcp3dEvaluate()
    {
        string mcpDll = Path.Combine(AppContext.BaseDirectory, "Graph.Mcp.Server.dll");
        string graphJson = File.ReadAllText(Path.Combine(RepoRoot, "examples", "3d", "frame-2floor.json"));
        double coreVol = GraphEngine.Evaluate(graphJson).TotalVolume;

        var psi = new ProcessStartInfo("dotnet", $"\"{mcpDll}\" --root \"{RepoRoot}\"")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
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
            return JsonNode.Parse(proc.StandardOutput.ReadLine()!)!;
        }

        Send(1, "initialize", new { protocolVersion = "2024-11-05", capabilities = new { }, clientInfo = new { name = "test", version = "1" } });
        var search = Send(2, "tools/call", new { name = "node_search", arguments = new { query = "Box3D" } });
        Check(search["result"]!["structuredContent"]!["nodes"]!.AsArray().Any(n => (string?)n!["type"] == "Box3D"));

        var eval = Send(3, "tools/call", new { name = "graph_evaluate", arguments = new { json = graphJson } });
        var sc = eval["result"]!["structuredContent"]!;
        Check((bool)sc["valid"]!);
        Check(sc["boxes3D"]!.AsArray().Count == 2);
        Check(sc["extrusions3D"]!.AsArray().Count == 1);
        Check(Math.Abs((double)sc["totalVolume"]! - coreVol) < 1e-6);

        proc.StandardInput.Close();
        proc.WaitForExit(3000);
    }

    private static void Wpf3dProjectionSmoke()
    {
        Exception? failure = null;
        string path = Path.Combine(RepoRoot, "examples", "3d", "frame-2floor.json");
        var thread = new Thread(() =>
        {
            try
            {
                var ws = Workspace.Open(path);
                var view = new EditorView(ws);
                view.Measure(new Size(1280, 800));
                view.Arrange(new Rect(0, 0, 1280, 800));
                view.UpdateLayout();

                var proj = new Projection { Width = 240, Height = 180 };
                proj.Show(ws.Graph.Result, null);
                Check(proj.Has3D);
                foreach (var mode in new[] { ProjectionMode.XY, ProjectionMode.XZ, ProjectionMode.Iso })
                {
                    proj.Mode = mode;
                    proj.Measure(new Size(240, 180));
                    proj.Arrange(new Rect(0, 0, 240, 180));
                    proj.UpdateLayout();
                }
                view.StopSessionServer();
            }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure != null) throw new InvalidOperationException("WPF 3D projection smoke failed", failure);
    }

    private static void SpecializedAgentsBenchmark()
    {
        string[] prompts =
        {
            "3D каркас 12 м, глубина 6 м, 2 этажа, 3 секции, высота 3.6 м, сталь",
            "3D каркас 18 м, глубина 8 м, 3 этажа, 4 секции, высота 3.2 м, бетон",
            "3D навес 9 м, глубина 5 м, 1 этаж, 2 секции, высота 4.0 м"
        };

        int generalValid3d = 0, specValid3d = 0, specBimCompliant = 0;
        var generalSw = Stopwatch.StartNew();
        foreach (string p in prompts)
        {
            try
            {
                var gen = GraphAssistant.GenerateFromDescription(p, modelAdapter: null);
                var r = GraphEngine.Evaluate(gen.GraphJson);
                if (r.Has3D && BimAuditorAgent.Audit(r).IsCompliant) generalValid3d++;
            }
            catch { }
        }
        generalSw.Stop();

        var specAgent = new Structural3dAgent();
        var specSw = Stopwatch.StartNew();
        foreach (string p in prompts)
        {
            string json = specAgent.GenerateGraphJson(p, NodeCatalog.All, CancellationToken.None);
            var r = GraphEngine.Evaluate(json);
            var audit = BimAuditorAgent.Audit(r);
            Console.WriteLine($"  BENCH [{p}] -> 3D={r.Has3D}, boxes={r.Boxes3D.Count}, lines3D={r.Lines3D.Count}, vol={r.TotalVolume:0.##}, bimTagged={audit.TaggedElements}/{audit.TotalElements}, issues={audit.IssueCount}");
            if (r.Has3D) specValid3d++;
            if (audit.IsCompliant) specBimCompliant++;
        }
        specSw.Stop();

        // Also verify BimAuditorAgent flags untagged 2D truss correctly
        var untaggedAudit = BimAuditorAgent.Audit(GraphEngine.Load(Path.Combine(RepoRoot, "examples", "truss.json")));
        Check(!untaggedAudit.IsCompliant && untaggedAudit.IssueCount == 3);

        Console.WriteLine($"  BENCH SUMMARY: General(3D+BIM)={generalValid3d}/{prompts.Length} ({generalSw.Elapsed.TotalMilliseconds:0.##} ms) | Specialized(3D)={specValid3d}/{prompts.Length}, BIM-compliant={specBimCompliant}/{prompts.Length} ({specSw.Elapsed.TotalMilliseconds:0.##} ms)");
        Check(specValid3d == prompts.Length && specBimCompliant == prompts.Length && specValid3d > generalValid3d);
    }

    private static void Reject(string code, Action action)
    {
        try { action(); }
        catch (GraphException ex) when (ex.Code == code) { return; }
        throw new InvalidOperationException($"Expected GraphException with code '{code}'.");
    }

    private static void Check(bool condition, string? message = null)
    {
        if (!condition) throw new InvalidOperationException(message ?? "Assertion failed.");
    }
}
