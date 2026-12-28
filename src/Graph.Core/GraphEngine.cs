using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace Graph.Core;

public readonly record struct Point2(double X, double Y)
{
    public override string ToString() => FormattableString.Invariant($"({X}, {Y})");
}

public sealed record Segment(string Id, Point2 Start, Point2 End)
{
    public override string ToString() => $"{Start} → {End}";
}

public sealed record EvaluatedNode(string Id, string Type, IReadOnlyDictionary<string, string> Inputs, string Label);
public sealed record GraphResult(IReadOnlyList<EvaluatedNode> Nodes, IReadOnlyList<Segment> Lines);

public static class GraphEngine
{
    public static GraphResult Load(string path)
    {
        using var file = File.OpenRead(path);
        if (file.Length > 256 * 1024)
            throw new GraphException("Файл графа больше 256 КиБ.");
        using var reader = new StreamReader(file, new UTF8Encoding(false, true));
        return Evaluate(reader.ReadToEnd());
    }

    public static GraphResult Evaluate(string json) => Evaluate(GraphDefinition.Parse(json));

    internal static GraphResult Evaluate(GraphDefinition graph)
    {
        var visiting = new HashSet<string>();
        var values = new Dictionary<string, object>();
        var order = new List<EvaluatedNode>();

        // Visit all components, including disconnected nodes. Depth is bounded by MaxNodes.
        foreach (var node in graph.Nodes.Values)
            Visit(node);
        return new GraphResult(order.AsReadOnly(), graph.Outputs.Select(id => (Segment)values[id]).ToList().AsReadOnly());

        void Visit(Node node)
        {
            if (values.ContainsKey(node.Id)) return;
            if (!visiting.Add(node.Id))
                throw new GraphException($"Цикл через узел «{node.Id}».", "cycle", node.Id);

            foreach (var (port, id) in node.Inputs)
            {
                if (!graph.Nodes.TryGetValue(id, out var source))
                    throw new GraphException($"Вход «{node.Id}.{port}» ссылается на отсутствующий узел «{id}».",
                        "missing_source", node.Id, port);
                Visit(source);
            }

            T Input<T>(string port)
            {
                string id = node.Inputs[port];
                if (values[id] is T value) return value;
                string expected = typeof(T) == typeof(double) ? "число" : "точку";
                throw new GraphException($"Вход «{node.Id}.{port}» ожидает {expected}. Проверьте узел «{id}».",
                    "type_mismatch", node.Id, port);
            }

            object result = node.Type switch
            {
                "Number" => node.Value,
                "Add" => Input<double>("a") + Input<double>("b"),
                "Point" => new Point2(Input<double>("x"), Input<double>("y")),
                "Line" => new Segment(node.Id, Input<Point2>("start"), Input<Point2>("end")),
                _ => throw new InvalidOperationException(node.Type)
            };
            if (result is double number && !double.IsFinite(number))
                throw new GraphException($"Переполнение в узле «{node.Id}».", "overflow", node.Id);
            if (result is Segment line && line.Start == line.End)
                throw new GraphException($"Отрезок «{node.Id}» имеет нулевую длину.", "zero_length", node.Id);

            visiting.Remove(node.Id);
            values.Add(node.Id, result);
            string label = Convert.ToString(result, CultureInfo.InvariantCulture)!;
            order.Add(new EvaluatedNode(node.Id, node.Type, node.Inputs, label));
        }
    }
}
