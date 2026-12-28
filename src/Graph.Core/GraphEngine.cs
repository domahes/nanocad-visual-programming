using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace Graph.Core;

public readonly record struct Point2(double X, double Y)
{
    public override string ToString() => FormattableString.Invariant($"({X}, {Y})");
}

public sealed record Segment(string Id, Point2 Start, Point2 End)
{
    public override string ToString() => $"{Start} → {End}";
}

public sealed record EvaluatedNode(
    string Id,
    string Type,
    IReadOnlyDictionary<string, string> Inputs,
    string Label,
    string ValueType = "",
    object? Value = null,
    double DurationMs = 0,
    bool FromCache = false);

public sealed record GraphResult(
    IReadOnlyList<EvaluatedNode> Nodes,
    IReadOnlyList<Segment> Lines,
    double TotalDurationMs = 0);

/// <summary>Content-addressed cache for unchanged graph subtrees across evaluations.</summary>
public sealed class GraphEvaluationCache
{
    private readonly Dictionary<string, object> _entries = new(StringComparer.Ordinal);

    public int Count => _entries.Count;
    public void Clear() => _entries.Clear();

    internal bool TryGet(string fingerprint, out object value) => _entries.TryGetValue(fingerprint, out value!);
    internal void Set(string fingerprint, object value) => _entries[fingerprint] = value;
}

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

    public static GraphResult Evaluate(string json, GraphEvaluationCache? cache,
        CancellationToken cancellationToken = default) =>
        Evaluate(GraphDefinition.Parse(json), cache, cancellationToken);

    public static GraphResult Evaluate(
        string json,
        GraphEvaluationCache? cache,
        CancellationToken cancellationToken,
        Action<int, int, string>? onProgress) =>
        Evaluate(GraphDefinition.Parse(json), cache, cancellationToken, trace: null, onProgress);

    internal static GraphResult Evaluate(
        GraphDefinition graph,
        GraphEvaluationCache? cache = null,
        CancellationToken cancellationToken = default,
        IDictionary<string, EvaluatedNode>? trace = null,
        Action<int, int, string>? onProgress = null)
    {
        var totalSw = Stopwatch.StartNew();
        var visiting = new HashSet<string>();
        var values = new Dictionary<string, object>();
        var fingerprints = new Dictionary<string, string>(StringComparer.Ordinal);
        var order = new List<EvaluatedNode>();

        // Visit all components, including disconnected nodes. Depth is bounded by MaxNodes.
        foreach (var node in graph.Nodes.Values)
            Visit(node);

        totalSw.Stop();
        var lines = graph.Outputs.Select(id => (Segment)values[id]).ToList().AsReadOnly();
        return new GraphResult(order.AsReadOnly(), lines, totalSw.Elapsed.TotalMilliseconds);

        void Visit(Node node)
        {
            cancellationToken.ThrowIfCancellationRequested();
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

            cancellationToken.ThrowIfCancellationRequested();

            T Input<T>(string port)
            {
                string id = node.Inputs[port];
                if (values[id] is T value) return value;
                string expected = typeof(T) == typeof(double) ? "число" : "точку";
                throw new GraphException($"Вход «{node.Id}.{port}» ожидает {expected}. Проверьте узел «{id}».",
                    "type_mismatch", node.Id, port);
            }

            var fpBuilder = new StringBuilder();
            fpBuilder.Append(node.Type).Append('|');
            if (node.Type == "Line") fpBuilder.Append(node.Id).Append('|');
            fpBuilder.Append(BitConverter.DoubleToInt64Bits(node.Value)).Append('|');
            foreach (var (port, sourceId) in node.Inputs.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                fpBuilder.Append(port).Append('=').Append(fingerprints[sourceId]).Append(';');
            string fingerprint = fpBuilder.ToString();

            object result;
            bool fromCache = false;
            double durationMs = 0;

            if (cache != null && cache.TryGet(fingerprint, out var cached))
            {
                result = cached;
                fromCache = true;
            }
            else
            {
                var sw = Stopwatch.StartNew();
                result = node.Type switch
                {
                    "Number" => node.Value,
                    "Add" => Input<double>("a") + Input<double>("b"),
                    "Point" => new Point2(Input<double>("x"), Input<double>("y")),
                    "Line" => new Segment(node.Id, Input<Point2>("start"), Input<Point2>("end")),
                    _ => throw new InvalidOperationException(node.Type)
                };
                sw.Stop();
                durationMs = sw.Elapsed.TotalMilliseconds;

                if (result is double number && !double.IsFinite(number))
                    throw new GraphException($"Переполнение в узле «{node.Id}».", "overflow", node.Id);
                if (result is Segment line && line.Start == line.End)
                    throw new GraphException($"Отрезок «{node.Id}» имеет нулевую длину.", "zero_length", node.Id);

                cache?.Set(fingerprint, result);
            }

            visiting.Remove(node.Id);
            values.Add(node.Id, result);
            fingerprints.Add(node.Id, fingerprint);

            string label = Convert.ToString(result, CultureInfo.InvariantCulture)!;
            string valueType = NodeCatalog.OutputType(node.Type);
            var evaluated = new EvaluatedNode(node.Id, node.Type, node.Inputs, label, valueType, result, durationMs, fromCache);
            order.Add(evaluated);
            if (trace != null) trace[node.Id] = evaluated;
            onProgress?.Invoke(order.Count, graph.Nodes.Count, $"Вычислен узел «{node.Id}»");
        }
    }
}
