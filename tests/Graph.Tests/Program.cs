using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using Graph.Core;

namespace Graph.Tests;

internal static class Program
{
    private const string Example = "examples/truss.json";

    private static int Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        var tests = new (string Name, Action Run)[]
        {
            ("Координаты и порядок выходов", ExampleGeometry),
            ("Обратный порядок узлов и общий вход", ReverseOrder),
            ("Пересчёт и выбор одного выхода", Recalculate),
            ("Неизвестная версия", () => Reject(g => g["version"] = 2, "version")),
            ("Повтор id", () => Reject(g => Node(g, "rise")["id"] = "zero", "Повторный id")),
            ("Лишний порт", () => Reject(g => Inputs(g, "top")["z"] = "zero", "top.inputs.z")),
            ("Пропущенный порт", () => Reject(g => Inputs(g, "left").Remove("x"), "left.inputs.x")),
            ("Нет источника", () => Reject(g => Inputs(g, "span")["a"] = "absent", "absent")),
            ("Тип входа", () => Reject(g => Inputs(g, "base")["end"] = "rise", "base.end")),
            ("Неизвестный тип", () => Reject(g => Node(g, "span")["type"] = "Run", "неизвестный")),
            ("Цикл", () => Reject(g => Inputs(g, "span")["a"] = "right", "Цикл")),
            ("Цикл вне выходов", () => Reject(g => {
                g["outputs"] = new JsonArray("leftSlope");
                Inputs(g, "span")["a"] = "span";
            }, "Цикл")),
            ("Повтор выхода", () => Reject(g => g["outputs"]!.AsArray().Add("base"), "Повторный выход")),
            ("Неверный выход", () => Reject(g => g["outputs"] = new JsonArray("top"), "Line")),
            ("Нет выходов", () => Reject(g => g["outputs"] = new JsonArray(), "outputs")),
            ("Нулевая длина", () => Reject(g => Node(g, "half")["value"] = 0, "нулевую")),
            ("Переполнение", () => Reject(g => Node(g, "half")["value"] = double.MaxValue, "Переполнение")),
            ("Повтор ключа JSON", () => Expect<GraphException>(
                () => GraphEngine.Evaluate("{\"version\":1,\"version\":1}"), "повторное")),
            ("Синтаксис JSON", () => Expect<JsonException>(() => GraphEngine.Evaluate("{"), "")),
            ("Каталог узлов и сериализация JSON", CatalogMetadata),
            ("Отмена вычисления (CancellationToken)", CancellationWorks),
            ("Кэширование неизменённых узлов и замер времени", CacheAndTiming),
            ("Прогресс вычисления по узлам", ProgressReports),
            ("Инженерные узлы: математика, логика, списки, геометрия, преобразования", ExtendedNodes),
            ("Эталонные примеры v0.4 (ферма N секций, сетка колонн, радиальный массив)", BenchmarkExamples),
            ("CAD — ферма и сетка колонн", CadPlanTests.Examples),
            ("CAD — смешанная геометрия", CadPlanTests.Mixed),
            ("CAD — углы дуги", CadPlanTests.Arcs),
            ("Границы и преобразования направленных дуг", ArcGeometry),
            ("Переполнение координат сетки", GridOverflow),
            ("Повторное использование общих ветвей с кэшем и без", SharedInputs),
            ("CAD-узлы v1.2 и выборочная инвалидация кэша при смене ревизии снимка", CadNodesAndCache),
            ("CodeBlock, Formula и узлы-контролы v1.4", CodeBlockAndControls),
        };

        int failed = 0;
        foreach (var (name, run) in tests)
        {
            try { run(); Console.WriteLine($"OK  {name}"); }
            catch (Exception ex) { failed++; Console.Error.WriteLine($"FAIL  {name} — {ex.Message}"); }
        }
        Console.WriteLine($"Пройдено {tests.Length - failed} из {tests.Length}");
        return failed == 0 ? 0 : 1;
    }

    private static void ExampleGeometry()
    {
        var actual = GraphEngine.Load(Example);
        var left = new Point2(0, 0);
        var top = new Point2(60, 35);
        var right = new Point2(120, 0);
        var expected = new[] {
            new Segment("leftSlope", left, top), new Segment("rightSlope", top, right),
            new Segment("base", left, right)
        };
        Check(actual.Lines.SequenceEqual(expected));
    }

    private static void ReverseOrder()
    {
        var g = Sample();
        var nodes = g["nodes"]!.AsArray();
        var reverse = nodes.Reverse().ToArray();
        nodes.Clear();
        foreach (var node in reverse) nodes.Add(node);
        var result = GraphEngine.Evaluate(g.ToJsonString());
        Check(result.Lines.SequenceEqual(GraphEngine.Load(Example).Lines));
        var order = result.Nodes.Select(n => n.Id).ToList();
        Check(order.Count == 10 && order.Distinct().Count() == 10);
        Check(result.Nodes.All(n => n.Inputs.Values.All(id => order.IndexOf(id) < order.IndexOf(n.Id))));
    }

    private static void Recalculate()
    {
        var g = Sample();
        Node(g, "half")["value"] = 12.25;
        g["outputs"] = new JsonArray("base");
        var line = GraphEngine.Evaluate(g.ToJsonString()).Lines.Single();
        Check(line == new Segment("base", new Point2(0, 0), new Point2(24.5, 0)));
    }

    private static void CatalogMetadata()
    {
        Check(NodeCatalog.All.Count == 70);
        var point = NodeCatalog.Describe("Point");
        Check(point.Category == "Геометрия" && point.DisplayName == "Точка");
        Check(NodeCatalog.InputType("Point", "x") == "Number");
        Check(NodeCatalog.Search("Геометрия").Select(d => d.Type).Contains("Point"));
        Check(NodeCatalog.Search("Геометрия").Select(d => d.Type).Contains("Line"));
        Check(NodeCatalog.Search("Геометрия").Select(d => d.Type).Contains("Circle"));
        Check(NodeCatalog.Search("Сложение").Select(d => d.Type).SequenceEqual(new[] { "Add" }));
        Check(NodeCatalog.Search(category: "Ввод").Select(d => d.Type).SequenceEqual(new[] { "Number", "Boolean", "String" }));

        using var doc = JsonDocument.Parse(NodeCatalog.ToJson());
        var root = doc.RootElement;
        Check(root.GetProperty("schemaVersion").GetInt32() == 1);
        var nodes = root.GetProperty("nodes");
        Check(nodes.GetArrayLength() == 70);
        var line = nodes.EnumerateArray().Single(n => n.GetProperty("type").GetString() == "Line");
        var inputs = line.GetProperty("inputs").EnumerateArray().ToList();
        Check(inputs.Count == 2 &&
            inputs[0].GetProperty("name").GetString() == "start" &&
            inputs[0].GetProperty("type").GetString() == "Point" &&
            !string.IsNullOrWhiteSpace(inputs[0].GetProperty("description").GetString()));
    }

    private static void CancellationWorks()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        bool cancelled = false;
        try { GraphEngine.Evaluate(File.ReadAllText(Example), cache: null, cts.Token); }
        catch (OperationCanceledException) { cancelled = true; }
        Check(cancelled);
    }

    private static void CacheAndTiming()
    {
        var cache = new GraphEvaluationCache();
        var g = Sample();
        var first = GraphEngine.Evaluate(g.ToJsonString(), cache);
        Check(first.TotalDurationMs >= 0 && first.Nodes.All(n => !n.FromCache && n.Value != null && n.ValueType.Length > 0));
        Check(cache.Count == 10);

        Node(g, "rise")["value"] = 50;
        var second = GraphEngine.Evaluate(g.ToJsonString(), cache);
        var byId = second.Nodes.ToDictionary(n => n.Id);
        foreach (string unchanged in new[] { "zero", "half", "span", "left", "right", "base" })
            Check(byId[unchanged].FromCache);
        foreach (string changed in new[] { "rise", "top", "leftSlope", "rightSlope" })
            Check(!byId[changed].FromCache);
        Check(second.Lines[0].End == new Point2(60, 50));
    }

    private static void ProgressReports()
    {
        var steps = new List<(int Done, int Total, string Message)>();
        var res = GraphEngine.Evaluate(File.ReadAllText(Example), cache: null, CancellationToken.None,
            (done, total, msg) => steps.Add((done, total, msg)));
        Check(res.Nodes.Count == 10 && steps.Count == 10);
        for (int i = 0; i < 10; i++)
            Check(steps[i].Done == i + 1 && steps[i].Total == 10 && steps[i].Message.Length > 0);
    }

    private static void ExtendedNodes()
    {
        const string json = @"{
  ""version"": 1,
  ""nodes"": [
    { ""id"": ""a"", ""type"": ""Number"", ""value"": 10 },
    { ""id"": ""b"", ""type"": ""Number"", ""value"": 2 },
    { ""id"": ""zero"", ""type"": ""Number"", ""value"": 0 },
    { ""id"": ""ang"", ""type"": ""Number"", ""value"": 90 },
    { ""id"": ""sub"", ""type"": ""Subtract"", ""inputs"": { ""a"": ""a"", ""b"": ""b"" } },
    { ""id"": ""mul"", ""type"": ""Multiply"", ""inputs"": { ""a"": ""a"", ""b"": ""b"" } },
    { ""id"": ""div"", ""type"": ""Divide"", ""inputs"": { ""a"": ""a"", ""b"": ""b"" } },
    { ""id"": ""sin"", ""type"": ""Sin"", ""inputs"": { ""deg"": ""ang"" } },
    { ""id"": ""cond"", ""type"": ""Greater"", ""inputs"": { ""a"": ""a"", ""b"": ""b"" } },
    { ""id"": ""pick"", ""type"": ""If"", ""inputs"": { ""cond"": ""cond"", ""then"": ""mul"", ""else"": ""sub"" } },
    { ""id"": ""c"", ""type"": ""Point"", ""inputs"": { ""x"": ""zero"", ""y"": ""zero"" } },
    { ""id"": ""circ"", ""type"": ""Circle"", ""inputs"": { ""center"": ""c"", ""radius"": ""pick"" } },
    { ""id"": ""arc"", ""type"": ""Arc"", ""inputs"": { ""center"": ""c"", ""radius"": ""div"", ""startAngle"": ""zero"", ""endAngle"": ""ang"" } },
    { ""id"": ""moved"", ""type"": ""Move"", ""inputs"": { ""geometry"": ""circ"", ""dx"": ""a"", ""dy"": ""b"" } },
    { ""id"": ""len"", ""type"": ""TotalLength"", ""inputs"": { ""geometry"": ""moved"" } }
  ],
  ""outputs"": [""moved"", ""arc""]
}";
        var res = GraphEngine.Evaluate(json);
        Check(res.Circles.Count == 1 && res.Circles[0].Radius == 20 && res.Circles[0].Center == new Point2(10, 2));
        Check(res.Arcs.Count == 1 && res.Arcs[0].Radius == 5);
        var byId = res.Nodes.ToDictionary(n => n.Id);
        Check(Math.Abs((double)byId["sin"].Value! - 1.0) < 1e-9);
        Check(Math.Abs((double)byId["len"].Value! - 2.0 * Math.PI * 20.0) < 1e-6);
    }

    private static void BenchmarkExamples()
    {
        var truss4 = GraphEngine.Load("examples/parametric-truss.json");
        Check(truss4.Lines.Count == 13);

        var trussObj = JsonNode.Parse(File.ReadAllText("examples/parametric-truss.json"))!.AsObject();
        Node(trussObj, "bays")["value"] = 8;
        var truss8 = GraphEngine.Evaluate(trussObj.ToJsonString());
        Check(truss8.Lines.Count == 25);

        var grid = GraphEngine.Load("examples/column-grid.json");
        Check(grid.Circles.Count == 12);

        var radial = GraphEngine.Load("examples/radial-array.json");
        Check(radial.Lines.Count == 12);
    }

    private static void ArcGeometry()
    {
        var g = JsonNode.Parse(File.ReadAllText("examples/mixed-geometry.json"))!.AsObject();
        var nodes = g["nodes"]!.AsArray();
        nodes.Add(new JsonObject { ["id"] = "minus", ["type"] = "Number", ["value"] = -1 });
        nodes.Add(new JsonObject { ["id"] = "reflect", ["type"] = "Mirror",
            ["inputs"] = new JsonObject { ["geometry"] = "quarter", ["p1"] = "origin", ["p2"] = "center" } });
        nodes.Add(new JsonObject { ["id"] = "scale", ["type"] = "Scale",
            ["inputs"] = new JsonObject { ["geometry"] = "quarter", ["cx"] = "zero", ["cy"] = "zero", ["factor"] = "minus" } });
        g["outputs"] = new JsonArray("reflect", "scale");
        var result = GraphEngine.Evaluate(g.ToJsonString());
        Check(result.Outputs.SequenceEqual(new[] { "reflect", "scale" }));
        Check(result.Arcs[0] == new Arc2("reflect", new Point2(-20, 20), 10, 180, 90));
        Check(result.Arcs[1] == new Arc2("scale", new Point2(-20, -20), 10, 180, 270));
        var clockwise = new Arc2("cw", new Point2(0, 0), 10, 45, -45);
        var points = GeometryOps.ArcExtents(clockwise).ToArray();
        Check(points.Max(p => p.X) == 10 && points.Min(p => p.X) > 7);
        Check(GeometryOps.ArcExtents(clockwise with { EndAngleDeg = 405 }).Min(p => p.X) == -10);
    }

    private static void GridOverflow()
    {
        var g = JsonNode.Parse(File.ReadAllText("examples/column-grid.json"))!.AsObject();
        Node(g, "ox")["value"] = 1e308;
        Node(g, "stepX")["value"] = 1e308;
        Expect<GraphException>(() => GraphEngine.Evaluate(g.ToJsonString()), "Переполнение координат");
    }

    private static void SharedInputs()
    {
        var g = Sample();
        string previous = "half";
        for (int i = 0; i < 60; i++)
        {
            string id = "shared" + i;
            g["nodes"]!.AsArray().Add(new JsonObject { ["id"] = id, ["type"] = "Add",
                ["inputs"] = new JsonObject { ["a"] = previous, ["b"] = previous } });
            previous = id;
        }
        string json = g.ToJsonString();
        var cache = new GraphEvaluationCache();
        var first = GraphEngine.Evaluate(json);
        var second = GraphEngine.Evaluate(json, cache);
        Check((double)first.Nodes.Last().Value! == 60 * Math.Pow(2, 60));
        Check(first.Lines.SequenceEqual(second.Lines));
        Check(GraphEngine.Evaluate(json, cache).Nodes.All(n => n.FromCache));
    }

    private static void CadNodesAndCache()
    {
        var wallLine = new CadEntityData("H1", "Line", "Wall", 100, 0, 0,
            new Segment("H1", new Point2(0, 0), new Point2(100, 0)),
            new BimMetadata("Wall", "ST1", "Brick", "L1", "Wall"));
        var colBox = new CadEntityData("H2", "Box3D", "BIM_Columns", 0, 0, 960,
            new Box3("H2", new Point3(0, 0, 0), 4, 4, 60),
            new BimMetadata("Column", "K1", "Concrete B25", "L1-L2", "BIM_Columns"));
        var ctx1 = new CadContextSnapshot("doc-x", "X.dwg", 1, new[] { wallLine }, new[] { wallLine, colBox });

        string json = @"{
          ""version"": 1,
          ""nodes"": [
            { ""id"": ""empty"", ""type"": ""String"", ""value"": """" },
            { ""id"": ""wallLayer"", ""type"": ""String"", ""value"": ""Wall"" },
            { ""id"": ""colCat"", ""type"": ""String"", ""value"": ""Column"" },
            { ""id"": ""markField"", ""type"": ""String"", ""value"": ""mark"" },
            { ""id"": ""lenProp"", ""type"": ""String"", ""value"": ""length"" },
            { ""id"": ""dx"", ""type"": ""Number"", ""value"": 0 },
            { ""id"": ""dy"", ""type"": ""Number"", ""value"": 40 },
            { ""id"": ""selOne"", ""type"": ""SelectEntity"", ""inputs"": { ""handle"": ""empty"" } },
            { ""id"": ""allEnts"", ""type"": ""SelectEntitiesByLayer"", ""inputs"": { ""layer"": ""empty"" } },
            { ""id"": ""walls"", ""type"": ""FilterByLayer"", ""inputs"": { ""entities"": ""allEnts"", ""layer"": ""wallLayer"" } },
            { ""id"": ""cols"", ""type"": ""FilterByBim"", ""inputs"": { ""entities"": ""allEnts"", ""category"": ""colCat"", ""mark"": ""empty"" } },
            { ""id"": ""propLen"", ""type"": ""GetEntityProps"", ""inputs"": { ""entity"": ""selOne"", ""property"": ""lenProp"" } },
            { ""id"": ""colMark"", ""type"": ""GetBimProperty"", ""inputs"": { ""entity"": ""cols"", ""field"": ""markField"" } },
            { ""id"": ""wallGeom"", ""type"": ""GetEntityGeometry"", ""inputs"": { ""entity"": ""walls"" } },
            { ""id"": ""moved"", ""type"": ""Move"", ""inputs"": { ""geometry"": ""wallGeom"", ""dx"": ""dx"", ""dy"": ""dy"" } }
          ],
          ""outputs"": [""moved""]
        }";

        var cache = new GraphEvaluationCache();
        var r1 = GraphEngine.Evaluate(json, cache, ctx1);
        Check(r1.Lines.Count == 1 && r1.Lines[0].Start.Y == 40 && r1.Lines[0].End.Y == 40);
        Check((string)r1.Nodes.Single(n => n.Id == "propLen").Value! == "100");
        Check((string)r1.Nodes.Single(n => n.Id == "colMark").Value! == "K1");

        // Second evaluation with updated CAD context (rev 2): moved wall by +20 along Y.
        var wallLineMoved = wallLine with { Geometry = new Segment("H1", new Point2(0, 20), new Point2(100, 20)) };
        var ctx2 = new CadContextSnapshot("doc-x", "X.dwg", 2, new[] { wallLineMoved }, new[] { wallLineMoved, colBox });
        var r2 = GraphEngine.Evaluate(json, cache, ctx2);
        Check(r2.Lines.Count == 1 && r2.Lines[0].Start.Y == 60 && r2.Lines[0].End.Y == 60);
        Check(r2.Nodes.Single(n => n.Id == "dy").FromCache);
        Check(!r2.Nodes.Single(n => n.Id == "allEnts").FromCache);
        Check(!r2.Nodes.Single(n => n.Id == "moved").FromCache);
    }

    private static void CodeBlockAndControls()
    {
        var range = (IReadOnlyList<double>)CodeBlockEngine.Evaluate("0..100..25", "cb1");
        Check(range.SequenceEqual(new double[] { 0, 25, 50, 75, 100 }));
        Check(Math.Abs((double)CodeBlockEngine.Evaluate("sqrt(3^2 + 4^2)", "cb2") - 5.0) < 1e-9);
        Check(Math.Abs((double)CodeBlockEngine.Evaluate("pi * 2", "cb3") - Math.PI * 2) < 1e-9);
        Check((string)CodeBlockEngine.Evaluate("\"K\" + 1", "cb4") == "K1");
        Check((double)CodeBlockEngine.Evaluate("x > 5 ? x * 2 : y", "cb5", x: 10, y: 1) == 20);
        Check((double)CodeBlockEngine.Evaluate("len([1, 2, 3, 4])", "cb6") == 4);
        Expect<GraphException>(() => CodeBlockEngine.Evaluate("1 / 0", "cbDiv"), "Деление на ноль");
        Expect<GraphException>(() => CodeBlockEngine.Evaluate("0..10000..1", "cbLim"), "предел");
        Expect<GraphException>(() => CodeBlockEngine.Evaluate("unknownVar + 1", "cbUnk"), "идентификатор");

        string json = @"{
          ""version"": 1,
          ""nodes"": [
            { ""id"": ""s1"", ""type"": ""NumberSlider"", ""value"": 12.5 },
            { ""id"": ""s2"", ""type"": ""IntegerSlider"", ""value"": 3.6 },
            { ""id"": ""tg"", ""type"": ""Toggle"", ""value"": true },
            { ""id"": ""lp"", ""type"": ""LayerPicker"", ""value"": ""BIM_Columns"" },
            { ""id"": ""dd"", ""type"": ""Dropdown"", ""value"": ""Concrete B25"" },
            { ""id"": ""cb"", ""type"": ""CodeBlock"", ""value"": ""sqrt(3^2 + 4^2)"" },
            { ""id"": ""fx"", ""type"": ""String"", ""value"": ""x * 2 + y"" },
            { ""id"": ""fm"", ""type"": ""Formula"", ""inputs"": { ""expr"": ""fx"", ""x"": ""s2"", ""y"": ""cb"" } },
            { ""id"": ""p0"", ""type"": ""Point"", ""inputs"": { ""x"": ""s1"", ""y"": ""fm"" } },
            { ""id"": ""p1"", ""type"": ""Point"", ""inputs"": { ""x"": ""fm"", ""y"": ""s1"" } },
            { ""id"": ""ln"", ""type"": ""Line"", ""inputs"": { ""start"": ""p0"", ""end"": ""p1"" } }
          ],
          ""outputs"": [""ln""]
        }";
        var res = GraphEngine.Evaluate(json);
        Check((double)res.Nodes.Single(n => n.Id == "s2").Value! == 4.0);
        Check((bool)res.Nodes.Single(n => n.Id == "tg").Value!);
        Check((string)res.Nodes.Single(n => n.Id == "lp").Value! == "BIM_Columns");
        Check((string)res.Nodes.Single(n => n.Id == "dd").Value! == "Concrete B25");
        Check(Math.Abs((double)res.Nodes.Single(n => n.Id == "fm").Value! - 13.0) < 1e-9);
    }

    private static JsonObject Sample() => JsonNode.Parse(File.ReadAllText(Example))!.AsObject();
    private static JsonObject Node(JsonObject g, string id) =>
        g["nodes"]!.AsArray().Single(n => (string?)n!["id"] == id)!.AsObject();
    private static JsonObject Inputs(JsonObject g, string id) => Node(g, id)["inputs"]!.AsObject();

    private static void Reject(Action<JsonObject> mutate, string reason)
    {
        var g = Sample();
        mutate(g);
        Expect<GraphException>(() => GraphEngine.Evaluate(g.ToJsonString()), reason);
    }

    private static void Expect<T>(Action run, string reason) where T : Exception
    {
        try { run(); }
        catch (T error) when (error.Message.Contains(reason)) { return; }
        throw new Exception($"Ожидалась ошибка {typeof(T).Name} «{reason}».");
    }

    private static void Check(bool ok)
    {
        if (!ok) throw new Exception("Результат не совпал с ожидаемым.");
    }
}
