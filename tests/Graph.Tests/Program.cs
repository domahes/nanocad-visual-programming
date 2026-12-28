using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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
