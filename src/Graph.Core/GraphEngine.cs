using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace Graph.Core;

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
    double TotalDurationMs = 0,
    IReadOnlyList<Circle2>? Circles = null,
    IReadOnlyList<Arc2>? Arcs = null,
    IReadOnlyList<Polyline2>? Polylines = null)
{
    public IReadOnlyList<Circle2> Circles { get; init; } = Circles ?? Array.Empty<Circle2>();
    public IReadOnlyList<Arc2> Arcs { get; init; } = Arcs ?? Array.Empty<Arc2>();
    public IReadOnlyList<Polyline2> Polylines { get; init; } = Polylines ?? Array.Empty<Polyline2>();
    public IReadOnlyList<string> Outputs { get; init; } = Array.Empty<string>();
}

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
    public const int MaxCollectionItems = 4096;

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

        var lines = new List<Segment>();
        var circles = new List<Circle2>();
        var arcs = new List<Arc2>();
        var polylines = new List<Polyline2>();

        foreach (string outId in graph.Outputs)
        {
            foreach (var item in GeometryOps.FlattenGeometry(values[outId], outId))
            {
                switch (item)
                {
                    case Segment s: lines.Add(s); break;
                    case Circle2 c: circles.Add(c); break;
                    case Arc2 a: arcs.Add(a); break;
                    case Polyline2 p: polylines.Add(p); break;
                }
            }
        }

        totalSw.Stop();
        return new GraphResult(
            order.AsReadOnly(),
            lines.AsReadOnly(),
            totalSw.Elapsed.TotalMilliseconds,
            circles.AsReadOnly(),
            arcs.AsReadOnly(),
            polylines.AsReadOnly()) { Outputs = graph.Outputs.AsReadOnly() };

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

            T Input<T>(string port, string expectedRu)
            {
                string id = node.Inputs[port];
                if (values[id] is T value) return value;
                throw new GraphException($"Вход «{node.Id}.{port}» ожидает {expectedRu}. Проверьте узел «{id}».",
                    "type_mismatch", node.Id, port);
            }

            double Num(string port) => Input<double>(port, "число");
            bool Bool(string port) => Input<bool>(port, "логическое значение");
            Point2 Pt(string port) => Input<Point2>(port, "точку");
            IReadOnlyList<double> NumList(string port) => Input<IReadOnlyList<double>>(port, "список чисел");
            IReadOnlyList<Point2> PtList(string port) => Input<IReadOnlyList<Point2>>(port, "список точек");
            object Any(string port) => values[node.Inputs[port]];

            // Fixed-size parent keys prevent exponential growth on shared subgraphs.
            string fingerprint = "";
            if (cache != null)
            {
                var key = new StringBuilder().Append(node.Type).Append('|');
                if (NodeCatalog.IsOutputType(node.Type) || !IsBuiltInType(node.Type))
                    key.Append(node.Id).Append('|');
                key.Append(BitConverter.DoubleToInt64Bits(node.Value)).Append('|');
                key.Append(node.BoolValue ? '1' : '0').Append('|');
                key.Append(node.StringValue.Length).Append(':').Append(node.StringValue).Append('|');
                if (ManualNodeSettings.IsManual(node.Type))
                {
                    string manualJson = JsonSerializer.Serialize(node.Manual ?? new ManualNodeSettings());
                    key.Append(manualJson.Length).Append(':').Append(manualJson).Append('|');
                }
                foreach (var (port, sourceId) in node.Inputs.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                    key.Append(port).Append('=').Append(fingerprints[sourceId]).Append(';');
                fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key.ToString())));
                fingerprints.Add(node.Id, fingerprint);
            }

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
                result = ComputeNode(node, values, cancellationToken, Num, Bool, Pt, NumList, PtList, Any);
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

            string label = FormatValue(result);
            string valueType = InferRuntimeType(result, node.Type);
            var evaluated = new EvaluatedNode(node.Id, node.Type, node.Inputs, label, valueType, result, durationMs, fromCache);
            order.Add(evaluated);
            if (trace != null) trace[node.Id] = evaluated;
            onProgress?.Invoke(order.Count, graph.Nodes.Count, $"Вычислен узел «{node.Id}»");
        }
    }

    private static bool IsBuiltInType(string type) => type switch
    {
        "Number" or "Boolean" or "String" or
        "AiPromptNode" or "McpToolNode" or
        "Add" or "Subtract" or "Multiply" or "Divide" or "Power" or "Abs" or "Round" or "Min" or "Max" or "Sin" or "Cos" or
        "Equal" or "Less" or "Greater" or "And" or "Or" or "Not" or "If" or
        "Range" or "LinSpace" or "ListCount" or "ListGet" or "ListJoin" or "GridPoints" or "PointsZip" or
        "Point" or "Line" or "Circle" or "Arc" or "Polyline" or "LineChain" or "LineZip" or "CircleAtPoints" or "TotalLength" or
        "Move" or "Rotate" or "Scale" or "Mirror" or "ArrayLinear" or "ArrayRadial" => true,
        _ => false
    };

    private static object ExecuteDynamicNode(Node node, IReadOnlyDictionary<string, object> values, CancellationToken cancellationToken)
    {
        var inputMap = new Dictionary<string, object>(node.Inputs.Count, StringComparer.Ordinal);
        foreach (var (port, sourceId) in node.Inputs)
            inputMap[port] = values[sourceId];
        return NodeCatalog.Execute(new NodeExecutionContext(node.Id, node.Type, inputMap, cancellationToken));
    }

    private static object ComputeNode(
        Node node,
        IReadOnlyDictionary<string, object> values,
        CancellationToken cancellationToken,
        Func<string, double> Num,
        Func<string, bool> Bool,
        Func<string, Point2> Pt,
        Func<string, IReadOnlyList<double>> NumList,
        Func<string, IReadOnlyList<Point2>> PtList,
        Func<string, object> Any)
    {
        return node.Type switch
        {
            // Ввод
            "Number" => node.Value,
            "Boolean" => node.BoolValue,
            "String" => node.StringValue,
            "AiPromptNode" or "McpToolNode" => (node.Manual ?? new ManualNodeSettings()).ReadPinned(node.Type, node.Id),

            // Математика
            "Add" => Num("a") + Num("b"),
            "Subtract" => Num("a") - Num("b"),
            "Multiply" => Num("a") * Num("b"),
            "Divide" => DivideChecked(node.Id, Num("a"), Num("b")),
            "Power" => Math.Pow(Num("base"), Num("exp")),
            "Abs" => Math.Abs(Num("x")),
            "Round" => Math.Round(Num("x"), MidpointRounding.AwayFromZero),
            "Min" => Math.Min(Num("a"), Num("b")),
            "Max" => Math.Max(Num("a"), Num("b")),
            "Sin" => Math.Sin(Num("deg") * Math.PI / 180.0),
            "Cos" => Math.Cos(Num("deg") * Math.PI / 180.0),

            // Логика
            "Equal" => Num("a") == Num("b"),
            "Less" => Num("a") < Num("b"),
            "Greater" => Num("a") > Num("b"),
            "And" => Bool("a") && Bool("b"),
            "Or" => Bool("a") || Bool("b"),
            "Not" => !Bool("a"),
            "If" => Bool("cond") ? Any("then") : Any("else"),

            // Списки
            "Range" => MakeRange(node.Id, Num("start"), Num("step"), Num("count")),
            "LinSpace" => MakeLinSpace(node.Id, Num("start"), Num("end"), Num("count")),
            "ListCount" => (double)GetListCount(node.Id, Any("list")),
            "ListGet" => GetListItem(node.Id, Any("list"), Num("index")),
            "ListJoin" => JoinGeometry(node.Id, Any("a"), Any("b")),
            "GridPoints" => MakeGridPoints(node.Id,
                Num("originX"), Num("originY"), Num("stepX"), Num("stepY"), Num("countX"), Num("countY")),
            "PointsZip" => ZipPoints(node.Id, NumList("xs"), NumList("ys")),

            // Геометрия
            "Point" => new Point2(Num("x"), Num("y")),
            "Line" => new Segment(node.Id, Pt("start"), Pt("end")),
            "Circle" => MakeCircle(node.Id, Pt("center"), Num("radius")),
            "Arc" => MakeArc(node.Id, Pt("center"), Num("radius"), Num("startAngle"), Num("endAngle")),
            "Polyline" => MakePolyline(node.Id, PtList("points")),
            "LineChain" => MakeLineChain(node.Id, PtList("points")),
            "LineZip" => ZipLines(node.Id, PtList("starts"), PtList("ends")),
            "CircleAtPoints" => MakeCirclesAtPoints(node.Id, PtList("centers"), Num("radius")),
            "TotalLength" => GeometryOps.Length(Any("geometry")),

            // Преобразования
            "Move" => MakeMove(node.Id, Any("geometry"), Num("dx"), Num("dy")),
            "Rotate" => MakeRotate(node.Id, Any("geometry"), Num("cx"), Num("cy"), Num("angleDeg")),
            "Scale" => MakeScale(node.Id, Any("geometry"), Num("cx"), Num("cy"), Num("factor")),
            "Mirror" => MakeMirror(node.Id, Any("geometry"), Pt("p1"), Pt("p2")),
            "ArrayLinear" => MakeArrayLinear(node.Id, Any("geometry"), Num("dx"), Num("dy"), Num("count")),
            "ArrayRadial" => MakeArrayRadial(node.Id, Any("geometry"), Num("cx"), Num("cy"), Num("count"), Num("totalAngleDeg")),

            _ => ExecuteDynamicNode(node, values, cancellationToken)
        };
    }

    private static double DivideChecked(string id, double a, double b)
    {
        if (b == 0)
            throw new GraphException($"Деление на ноль в узле «{id}».", "divide_by_zero", id, "b");
        return a / b;
    }

    private static int ReadCount(string id, double raw, string port = "count", int min = 1, int max = MaxCollectionItems)
    {
        if (!double.IsFinite(raw) || raw != Math.Truncate(raw) || raw < min || raw > max)
            throw new GraphException(
                $"Вход «{id}.{port}» ожидает целое число от {min} до {max}.",
                raw > max ? "range_limit" : "invalid_count", id, port);
        return (int)raw;
    }

    private static IReadOnlyList<double> MakeRange(string id, double start, double step, double rawCount)
    {
        int count = ReadCount(id, rawCount);
        var list = new double[count];
        for (int i = 0; i < count; i++)
        {
            double val = start + step * i;
            if (!double.IsFinite(val))
                throw new GraphException($"Переполнение в узле «{id}».", "overflow", id);
            list[i] = val;
        }
        return Array.AsReadOnly(list);
    }

    private static IReadOnlyList<double> MakeLinSpace(string id, double start, double end, double rawCount)
    {
        int count = ReadCount(id, rawCount);
        var list = new double[count];
        if (count == 1)
        {
            list[0] = start;
            return Array.AsReadOnly(list);
        }
        double step = (end - start) / (count - 1);
        for (int i = 0; i < count; i++)
        {
            double val = i == count - 1 ? end : start + step * i;
            if (!double.IsFinite(val))
                throw new GraphException($"Переполнение в узле «{id}».", "overflow", id);
            list[i] = val;
        }
        return Array.AsReadOnly(list);
    }

    private static int GetListCount(string id, object value) => value switch
    {
        IReadOnlyCollection<double> dl => dl.Count,
        IReadOnlyCollection<Point2> pl => pl.Count,
        IReadOnlyCollection<object> ol => ol.Count,
        ICollection c => c.Count,
        _ => throw new GraphException($"Вход «{id}.list» ожидает список.", "type_mismatch", id, "list")
    };

    private static object GetListItem(string id, object value, double rawIndex)
    {
        int count = GetListCount(id, value);
        int idx = ReadCount(id, rawIndex, "index", min: 0, max: Math.Max(0, count - 1));
        return value switch
        {
            IReadOnlyList<double> dl => dl[idx],
            IReadOnlyList<Point2> pl => pl[idx],
            IReadOnlyList<object> ol => ol[idx],
            _ => throw new GraphException($"Индекс вне диапазона в узле «{id}».", "index_out_of_range", id, "index")
        };
    }

    private static IReadOnlyList<object> JoinGeometry(string id, object a, object b)
    {
        var list = new List<object>();
        list.AddRange(GeometryOps.FlattenGeometry(a, id));
        list.AddRange(GeometryOps.FlattenGeometry(b, id));
        if (list.Count > MaxCollectionItems)
            throw new GraphException($"Превышен предел в {MaxCollectionItems} объектов в узле «{id}».", "range_limit", id);
        return list.AsReadOnly();
    }

    private static IReadOnlyList<Point2> MakeGridPoints(
        string id, double ox, double oy, double sx, double sy, double rawCx, double rawCy)
    {
        int cx = ReadCount(id, rawCx, "countX");
        int cy = ReadCount(id, rawCy, "countY");
        if ((long)cx * cy > MaxCollectionItems)
            throw new GraphException($"Превышен предел в {MaxCollectionItems} точек в узле «{id}».", "range_limit", id);
        var pts = new Point2[cx * cy];
        int k = 0;
        for (int j = 0; j < cy; j++)
            for (int i = 0; i < cx; i++)
            {
                var p = new Point2(ox + sx * i, oy + sy * j);
                if (!double.IsFinite(p.X) || !double.IsFinite(p.Y))
                    throw new GraphException($"Переполнение координат в узле «{id}».", "overflow", id);
                pts[k++] = p;
            }
        return Array.AsReadOnly(pts);
    }

    private static IReadOnlyList<Point2> ZipPoints(string id, IReadOnlyList<double> xs, IReadOnlyList<double> ys)
    {
        if (xs.Count != ys.Count)
            throw new GraphException($"Списки xs ({xs.Count}) и ys ({ys.Count}) в узле «{id}» имеют разную длину.",
                "length_mismatch", id);
        var pts = new Point2[xs.Count];
        for (int i = 0; i < xs.Count; i++)
            pts[i] = new Point2(xs[i], ys[i]);
        return Array.AsReadOnly(pts);
    }

    private static Circle2 MakeCircle(string id, Point2 center, double radius)
    {
        if (!double.IsFinite(radius) || radius <= 0)
            throw new GraphException($"Радиус окружности «{id}» должен быть больше 0.", "invalid_radius", id, "radius");
        return new Circle2(id, center, radius);
    }

    private static Arc2 MakeArc(string id, Point2 center, double radius, double startDeg, double endDeg)
    {
        if (!double.IsFinite(radius) || radius <= 0)
            throw new GraphException($"Радиус дуги «{id}» должен быть больше 0.", "invalid_radius", id, "radius");
        if (!double.IsFinite(endDeg - startDeg) || startDeg == endDeg)
            throw new GraphException($"Углы дуги «{id}» должны быть конечными и различными.", "invalid_angle", id);
        return new Arc2(id, center, radius, startDeg, endDeg);
    }

    private static Polyline2 MakePolyline(string id, IReadOnlyList<Point2> pts)
    {
        if (pts.Count < 2)
            throw new GraphException($"Полилиния «{id}» требует минимум 2 точки.", "invalid_geometry", id, "points");
        return new Polyline2(id, pts, Closed: false);
    }

    private static IReadOnlyList<object> MakeLineChain(string id, IReadOnlyList<Point2> pts)
    {
        if (pts.Count < 2)
            throw new GraphException($"Цепочка «{id}» требует минимум 2 точки.", "invalid_geometry", id, "points");
        var segs = new List<object>(pts.Count - 1);
        for (int i = 1; i < pts.Count; i++)
        {
            if (pts[i - 1] == pts[i])
                throw new GraphException($"Отрезок «{id}_{i - 1}» имеет нулевую длину.", "zero_length", id);
            segs.Add(new Segment($"{id}_{i - 1}", pts[i - 1], pts[i]));
        }
        return segs.AsReadOnly();
    }

    private static IReadOnlyList<object> ZipLines(string id, IReadOnlyList<Point2> starts, IReadOnlyList<Point2> ends)
    {
        if (starts.Count != ends.Count)
            throw new GraphException($"Списки starts ({starts.Count}) и ends ({ends.Count}) в узле «{id}» имеют разную длину.",
                "length_mismatch", id);
        var segs = new List<object>(starts.Count);
        for (int i = 0; i < starts.Count; i++)
        {
            if (starts[i] == ends[i])
                throw new GraphException($"Отрезок «{id}_{i}» имеет нулевую длину.", "zero_length", id);
            segs.Add(new Segment($"{id}_{i}", starts[i], ends[i]));
        }
        return segs.AsReadOnly();
    }

    private static IReadOnlyList<object> MakeCirclesAtPoints(string id, IReadOnlyList<Point2> centers, double radius)
    {
        if (!double.IsFinite(radius) || radius <= 0)
            throw new GraphException($"Радиус окружностей «{id}» должен быть больше 0.", "invalid_radius", id, "radius");
        var list = new List<object>(centers.Count);
        for (int i = 0; i < centers.Count; i++)
            list.Add(new Circle2($"{id}_{i}", centers[i], radius));
        return list.AsReadOnly();
    }

    private static IReadOnlyList<object> MakeMove(string id, object geom, double dx, double dy) =>
        GeometryOps.TransformGeometry(geom, id, p => GeometryOps.Translate(p, dx, dy));

    private static IReadOnlyList<object> MakeRotate(string id, object geom, double cx, double cy, double angleDeg)
    {
        var center = new Point2(cx, cy);
        return GeometryOps.TransformGeometry(geom, id, p => GeometryOps.Rotate(p, center, angleDeg), angleDeltaDeg: angleDeg);
    }

    private static IReadOnlyList<object> MakeScale(string id, object geom, double cx, double cy, double factor)
    {
        if (!double.IsFinite(factor) || factor == 0)
            throw new GraphException($"Коэффициент масштаба узла «{id}» не должен быть 0.", "invalid_scale", id, "factor");
        var center = new Point2(cx, cy);
        return GeometryOps.TransformGeometry(geom, id, p => GeometryOps.Scale(p, center, factor),
            uniformScale: factor, angleDeltaDeg: factor < 0 ? 180 : 0);
    }

    private static IReadOnlyList<object> MakeMirror(string id, object geom, Point2 p1, Point2 p2) =>
        GeometryOps.TransformGeometry(geom, id, p => GeometryOps.Mirror(p, p1, p2, id),
            angleDeltaDeg: 2 * Math.Atan2(p2.Y - p1.Y, p2.X - p1.X) * 180 / Math.PI, mirrored: true);

    private static IReadOnlyList<object> MakeArrayLinear(string id, object geom, double dx, double dy, double rawCount)
    {
        int count = ReadCount(id, rawCount);
        var items = GeometryOps.FlattenGeometry(geom, id);
        if ((long)items.Count * count > MaxCollectionItems)
            throw new GraphException($"Превышен предел в {MaxCollectionItems} объектов в узле «{id}».", "range_limit", id);
        var all = new List<object>(items.Count * count);
        for (int i = 0; i < count; i++)
            all.AddRange(GeometryOps.TransformGeometry(items, $"{id}_{i}", p => GeometryOps.Translate(p, dx * i, dy * i)));
        return all.AsReadOnly();
    }

    private static IReadOnlyList<object> MakeArrayRadial(
        string id, object geom, double cx, double cy, double rawCount, double totalAngleDeg)
    {
        int count = ReadCount(id, rawCount);
        var items = GeometryOps.FlattenGeometry(geom, id);
        if ((long)items.Count * count > MaxCollectionItems)
            throw new GraphException($"Превышен предел в {MaxCollectionItems} объектов в узле «{id}».", "range_limit", id);
        var center = new Point2(cx, cy);
        double step = totalAngleDeg / count;
        var all = new List<object>(items.Count * count);
        for (int i = 0; i < count; i++)
        {
            double angle = step * i;
            all.AddRange(GeometryOps.TransformGeometry(items, $"{id}_{i}",
                p => GeometryOps.Rotate(p, center, angle), angleDeltaDeg: angle));
        }
        return all.AsReadOnly();
    }

    private static string InferRuntimeType(object result, string nodeType) => result switch
    {
        double => "Number",
        bool => "Boolean",
        string => "String",
        Point2 => "Point",
        Segment => "Line",
        Circle2 => "Circle",
        Arc2 => "Arc",
        Polyline2 => "Polyline",
        IReadOnlyList<double> => "NumberList",
        IReadOnlyList<Point2> => "PointList",
        IReadOnlyList<object> => "GeometryList",
        _ => NodeCatalog.OutputType(nodeType)
    };

    private static string FormatValue(object result) => result switch
    {
        double d => d.ToString("G7", CultureInfo.InvariantCulture),
        bool b => b ? "true" : "false",
        string s => s,
        IReadOnlyList<double> dl => $"[{dl.Count} чисел]",
        IReadOnlyList<Point2> pl => $"[{pl.Count} точек]",
        IReadOnlyList<object> ol => $"[{ol.Count} объектов]",
        _ => Convert.ToString(result, CultureInfo.InvariantCulture) ?? ""
    };
}
