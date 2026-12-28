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
        Check(NodeCatalog.All.Count == 4);
        var point = NodeCatalog.Describe("Point");
        Check(point.Category == "Геометрия" && point.DisplayName == "Точка");
        Check(NodeCatalog.InputType("Point", "x") == "Number");
        Check(NodeCatalog.Search("Геометрия").Select(d => d.Type).SequenceEqual(new[] { "Point", "Line" }));
        Check(NodeCatalog.Search("слож").Select(d => d.Type).SequenceEqual(new[] { "Add" }));
        Check(NodeCatalog.Search(category: "Ввод").Select(d => d.Type).SequenceEqual(new[] { "Number" }));

        using var doc = JsonDocument.Parse(NodeCatalog.ToJson());
        var root = doc.RootElement;
        Check(root.GetProperty("schemaVersion").GetInt32() == 1);
        var nodes = root.GetProperty("nodes");
        Check(nodes.GetArrayLength() == 4);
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
