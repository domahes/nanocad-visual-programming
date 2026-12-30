using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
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
    public IReadOnlyList<Segment3> Lines3D { get; init; } = Array.Empty<Segment3>();
    public IReadOnlyList<Polyline3> Polylines3D { get; init; } = Array.Empty<Polyline3>();
    public IReadOnlyList<Box3> Boxes3D { get; init; } = Array.Empty<Box3>();
    public IReadOnlyList<Extrusion3> Extrusions3D { get; init; } = Array.Empty<Extrusion3>();
    public IReadOnlyList<Spline2> Splines { get; init; } = Array.Empty<Spline2>();
    public IReadOnlyList<Arc3> Arcs3D { get; init; } = Array.Empty<Arc3>();
    public IReadOnlyList<SolidOp3> Solids3D { get; init; } = Array.Empty<SolidOp3>();
    public IReadOnlyList<TextNote2> Texts { get; init; } = Array.Empty<TextNote2>();
    public IReadOnlyList<Dimension2> Dimensions { get; init; } = Array.Empty<Dimension2>();
    public IReadOnlyList<Hatch2> Hatches { get; init; } = Array.Empty<Hatch2>();
    public IReadOnlyList<BlockInsert2> Blocks { get; init; } = Array.Empty<BlockInsert2>();
    public IReadOnlyList<string> Outputs { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> FrozenNodes { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> BlockedNodes { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> SuppressedOutputs { get; init; } = Array.Empty<string>();
    public bool IsPartial => FrozenNodes.Count > 0 || BlockedNodes.Count > 0 || SuppressedOutputs.Count > 0;
    public void RequireComplete(string action)
    {
        if (IsPartial) throw new GraphException($"Неполный граф (Freeze): {action} недоступно до разморозки узлов.", "graph_partial");
    }
    public IReadOnlyList<GeometryRecipeOutput> GeometryRecipes { get; init; } = Array.Empty<GeometryRecipeOutput>();
    public IReadOnlyList<GeometryMeshOutput> GeometryMeshes { get; init; } = Array.Empty<GeometryMeshOutput>();
    public bool HasUnmaterializedGeometry => GeometryRecipes.Count != 0 || GeometryMeshes.Count != 0;
    public bool Has3D => Lines3D.Count > 0 || Polylines3D.Count > 0 || Boxes3D.Count > 0 || Extrusions3D.Count > 0
        || Arcs3D.Count > 0 || Solids3D.Count > 0 || HasUnmaterializedGeometry;
    public double TotalVolume => Boxes3D.Sum(b => b.Volume) + Extrusions3D.Sum(e => e.Volume) + Solids3D.Sum(s => s.Volume);
    public int ComputedNodeCount => Nodes.Count(n => !n.FromCache);
    public int CachedNodeCount => Nodes.Count(n => n.FromCache);
}

/// <summary>Thread-safe content-addressed cache for unchanged graph subtrees across evaluations.</summary>
public sealed class GraphEvaluationCache
{
    private readonly ConcurrentDictionary<NodeCacheKey, Entry> _entries = new();

    public int Count => _entries.Count;
    public void Clear() => _entries.Clear();

    internal bool TryGet(NodeCacheKey key, out Entry entry) => _entries.TryGetValue(key, out entry!);
    internal Entry GetOrAdd(NodeCacheKey key, object value) => _entries.GetOrAdd(key, new Entry(value));

    // Canonical entry identity lets a child compare an entire upstream input without
    // repeating its key or relying on hash equality.
    internal sealed class Entry
    {
        public object Value { get; }
        public Entry(object value) => Value = value;
    }
}

internal readonly struct NodeCacheKey : IEquatable<NodeCacheKey>
{
    private readonly string _type;
    private readonly string? _id;
    private readonly long _numericBits;
    private readonly bool _booleanValue;
    private readonly string _stringValue;
    private readonly ManualNodeSettings? _manual;
    private readonly LacingMode _lacing;
    private readonly bool _frozen;
    private readonly (string Port, int Level, bool Keep)[] _inputLevels;
    private readonly string? _cadDocId;
    private readonly long _cadRevision;
    private readonly Input[] _inputs;
    private readonly int _hash;

    private readonly record struct Input(string Port, GraphEvaluationCache.Entry Entry);
    private static readonly IComparer<Input> PortOrder =
        Comparer<Input>.Create((left, right) => StringComparer.Ordinal.Compare(left.Port, right.Port));

    public NodeCacheKey(
        Node node,
        bool includeId,
        IReadOnlyDictionary<string, GraphEvaluationCache.Entry> parents,
        CadContextSnapshot? cadContext = null)
    {
        _type = node.Type;
        _id = includeId ? node.Id : null;
        _numericBits = BitConverter.DoubleToInt64Bits(node.Value);
        _booleanValue = node.BoolValue;
        _stringValue = node.StringValue;
        _manual = node.Manual;
        _lacing = node.Lacing;
        _frozen = node.Frozen;
        if (node.InputLevels is { Count: > 0 } lvls)
        {
            _inputLevels = lvls.OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => (kv.Key, kv.Value.Level, kv.Value.KeepListStructure))
                .ToArray();
        }
        else _inputLevels = Array.Empty<(string, int, bool)>();
        bool cadSource = CadNodeOps.IsSourceNode(_type);
        _cadDocId = cadSource ? (cadContext?.DocumentId ?? "") : null;
        _cadRevision = cadSource ? (cadContext?.Revision ?? 0) : 0;
        _inputs = node.Inputs.Count == 0 ? Array.Empty<Input>() : new Input[node.Inputs.Count];
        int index = 0;
        foreach (var (port, source) in node.Inputs)
            _inputs[index++] = new Input(port, parents[source]);
        if (_inputs.Length > 1)
            Array.Sort(_inputs, PortOrder);

        var hash = new HashCode();
        hash.Add(_type, StringComparer.Ordinal);
        hash.Add(_id, StringComparer.Ordinal);
        hash.Add(_numericBits);
        hash.Add(_booleanValue);
        hash.Add(_stringValue, StringComparer.Ordinal);
        hash.Add(_manual);
        hash.Add((int)_lacing);
        hash.Add(_frozen);
        foreach (var lv in _inputLevels)
        {
            hash.Add(lv.Port, StringComparer.Ordinal);
            hash.Add(lv.Level);
            hash.Add(lv.Keep);
        }
        hash.Add(_cadDocId, StringComparer.Ordinal);
        hash.Add(_cadRevision);
        foreach (var input in _inputs)
        {
            hash.Add(input.Port, StringComparer.Ordinal);
            hash.Add(input.Entry);
        }
        _hash = hash.ToHashCode();
    }

    public bool Equals(NodeCacheKey other) =>
        _hash == other._hash &&
        _type == other._type &&
        _id == other._id &&
        _numericBits == other._numericBits &&
        _booleanValue == other._booleanValue &&
        _stringValue == other._stringValue &&
        _manual == other._manual &&
        _lacing == other._lacing &&
        _frozen == other._frozen &&
        _inputLevels.AsSpan().SequenceEqual(other._inputLevels) &&
        _cadDocId == other._cadDocId &&
        _cadRevision == other._cadRevision &&
        _inputs.AsSpan().SequenceEqual(other._inputs);

    public override bool Equals(object? obj) => obj is NodeCacheKey other && Equals(other);
    public override int GetHashCode() => _hash;
}

public static class GraphEngine
{
    public const int MaxNodes = GraphDefinition.MaxNodes;
    public const int MaxFileBytes = GraphDefinition.MaxFileBytes;
    public const int MaxCollectionItems = 4096;

    public static GraphResult Load(string path)
    {
        using var file = File.OpenRead(path);
        if (file.Length > GraphDefinition.MaxFileBytes)
            throw new GraphException("Файл графа больше 1 МиБ.");
        using var reader = new StreamReader(file, new UTF8Encoding(false, true));
        return Evaluate(reader.ReadToEnd());
    }

    public static GraphResult Evaluate(string json) => Evaluate(GraphDefinition.Parse(json));

    public static GraphResult Evaluate(string json, GraphEvaluationCache? cache,
        CancellationToken cancellationToken = default) =>
        Evaluate(GraphDefinition.Parse(json), cache, cancellationToken);

    public static GraphResult Evaluate(string json, GraphEvaluationCache? cache,
        CadContextSnapshot? cadContext, CancellationToken cancellationToken = default) =>
        Evaluate(GraphDefinition.Parse(json), cache, cancellationToken, trace: null, onProgress: null, cadContext);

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
        Action<int, int, string>? onProgress = null,
        CadContextSnapshot? cadContext = null,
        IReadOnlyDictionary<string, EvaluatedNode>? previousTrace = null,
        IReadOnlySet<string>? dirtyNodes = null)
    {
        var totalSw = Stopwatch.StartNew();
        var visiting = new HashSet<string>();
        var values = new Dictionary<string, object>();
        var cacheEntries = cache == null ? null :
            new Dictionary<string, GraphEvaluationCache.Entry>(graph.Nodes.Count, StringComparer.Ordinal);
        var order = new List<EvaluatedNode>();

        // Freeze stops every transitive consumer; validate structural references even in the omitted cone.
        var frozen = graph.Nodes.Values.Where(n => n.Frozen).Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        var stopped = FrozenEvaluation.ComputeStopped(graph, frozen, cancellationToken);
        var activeOutputs = graph.Outputs.Where(id => !stopped.Contains(id)).ToArray();
        foreach (var node in graph.Nodes.Values)
            if (!stopped.Contains(node.Id)) Visit(node);

        var lines = new List<Segment>();
        var circles = new List<Circle2>();
        var arcs = new List<Arc2>();
        var polylines = new List<Polyline2>();
        var lines3 = new List<Segment3>();
        var polylines3 = new List<Polyline3>();
        var boxes3 = new List<Box3>();
        var extrusions3 = new List<Extrusion3>();
        var splines = new List<Spline2>();
        var arcs3 = new List<Arc3>();
        var solids3 = new List<SolidOp3>();
        var texts = new List<TextNote2>();
        var dimensions = new List<Dimension2>();
        var hatches = new List<Hatch2>();
        var blocks = new List<BlockInsert2>();
        var geometryRecipes = new List<GeometryRecipeOutput>();
        var geometryMeshes = new List<GeometryMeshOutput>();

        foreach (string outId in activeOutputs)
        {
            if (NodeCatalog.OutputType(graph.Nodes[outId].Type) == "GeometryMesh")
            {
                MeshNodes.CollectOutputs(outId, values[outId], geometryMeshes);
                continue;
            }
            if (NodeCatalog.OutputType(graph.Nodes[outId].Type) == "GeometryRecipe")
            {
                GeometryRecipeNodes.CollectOutputs(outId, values[outId], geometryRecipes);
                continue;
            }
            foreach (var item in GeometryOps.FlattenGeometry(values[outId], outId))
            {
                switch (item)
                {
                    case Segment s: lines.Add(s); break;
                    case Circle2 c: circles.Add(c); break;
                    case Arc2 a: arcs.Add(a); break;
                    case Polyline2 p: polylines.Add(p); break;
                    case Segment3 s3: lines3.Add(s3); break;
                    case Polyline3 p3: polylines3.Add(p3); break;
                    case Box3 b: boxes3.Add(b); break;
                    case Extrusion3 e: extrusions3.Add(e); break;
                    case Spline2 sp: splines.Add(sp); break;
                    case Arc3 a3: arcs3.Add(a3); break;
                    case SolidOp3 so: solids3.Add(so); break;
                    case TextNote2 tn: texts.Add(tn); break;
                    case Dimension2 dm: dimensions.Add(dm); break;
                    case Hatch2 h: hatches.Add(h); break;
                    case BlockInsert2 bi: blocks.Add(bi); break;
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
            polylines.AsReadOnly())
        {
            Lines3D = lines3.AsReadOnly(),
            Polylines3D = polylines3.AsReadOnly(),
            Boxes3D = boxes3.AsReadOnly(),
            Extrusions3D = extrusions3.AsReadOnly(),
            Splines = splines.AsReadOnly(),
            Arcs3D = arcs3.AsReadOnly(),
            Solids3D = solids3.AsReadOnly(),
            Texts = texts.AsReadOnly(),
            Dimensions = dimensions.AsReadOnly(),
            Hatches = hatches.AsReadOnly(),
            Blocks = blocks.AsReadOnly(),
            GeometryRecipes = geometryRecipes.AsReadOnly(),
            GeometryMeshes = geometryMeshes.AsReadOnly(),
            Outputs = Array.AsReadOnly(activeOutputs),
            FrozenNodes = Array.AsReadOnly(graph.Nodes.Keys.Where(frozen.Contains).ToArray()),
            BlockedNodes = Array.AsReadOnly(graph.Nodes.Keys.Where(id => stopped.Contains(id) && !frozen.Contains(id)).ToArray()),
            SuppressedOutputs = Array.AsReadOnly(graph.Outputs.Where(stopped.Contains).ToArray())
        };

        void Visit(Node root)
        {
            var stack = new Stack<(Node Node, bool Expanded)>();
            stack.Push((root, false));

            while (stack.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (node, expanded) = stack.Pop();

                if (!expanded)
                {
                    if (values.ContainsKey(node.Id)) continue;
                    if (!visiting.Add(node.Id))
                        throw new GraphException($"Цикл через узел «{node.Id}».", "cycle", node.Id);

                    stack.Push((node, true));
                    foreach (var (port, id) in node.Inputs)
                    {
                        if (!graph.Nodes.TryGetValue(id, out var source))
                            throw new GraphException($"Вход «{node.Id}.{port}» ссылается на отсутствующий узел «{id}».",
                                "missing_source", node.Id, port);
                        if (values.ContainsKey(id)) continue;
                        if (visiting.Contains(id))
                            throw new GraphException($"Цикл через узел «{id}».", "cycle", id);
                        stack.Push((source, false));
                    }
                    continue;
                }

                if (values.ContainsKey(node.Id))
                {
                    visiting.Remove(node.Id);
                    continue;
                }

                EvaluateOne(node);
            }
        }

        void EvaluateOne(Node node)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Geometry and extension values can carry the producing node's ID.
            var key = cacheEntries == null ? default : new NodeCacheKey(
                node, NodeCatalog.IsOutputType(node.Type) || !IsBuiltInType(node.Type), cacheEntries, cadContext);

            object result;
            GraphEvaluationCache.Entry? entry = null;
            bool fromCache = false;
            double durationMs = 0;

            if (previousTrace != null && dirtyNodes != null && !dirtyNodes.Contains(node.Id) &&
                previousTrace.TryGetValue(node.Id, out var prevEval) && prevEval.Value != null)
            {
                result = prevEval.Value;
                fromCache = true;
                if (cache != null)
                    entry = cache.GetOrAdd(key, result);
            }
            else if (cache != null && cache.TryGet(key, out entry))
            {
                result = entry!.Value;
                fromCache = true;
            }
            else
            {
                long start = Stopwatch.GetTimestamp();
                result = ComputeNode(node, values, cadContext, cancellationToken);
                durationMs = (Stopwatch.GetTimestamp() - start) * (1000.0 / Stopwatch.Frequency);

                if (result is double number && !double.IsFinite(number))
                    throw new GraphException($"Переполнение в узле «{node.Id}».", "overflow", node.Id);
                if (result is Segment line && line.Start == line.End)
                    throw new GraphException($"Отрезок «{node.Id}» имеет нулевую длину.", "zero_length", node.Id);
                if (result is Segment3 line3 && line3.Start == line3.End)
                    throw new GraphException($"3D-отрезок «{node.Id}» имеет нулевую длину.", "zero_length", node.Id);

                if (cache != null)
                {
                    entry = cache.GetOrAdd(key, result);
                    result = entry.Value;
                }
            }

            cacheEntries?.Add(node.Id, entry!);
            visiting.Remove(node.Id);
            values.Add(node.Id, result);

            string label = FormatValue(result);
            string valueType = InferRuntimeType(result, node.Type);
            var evaluated = new EvaluatedNode(node.Id, node.Type, node.Inputs, label, valueType, result, durationMs, fromCache);
            order.Add(evaluated);
            if (trace != null) trace[node.Id] = evaluated;
            onProgress?.Invoke(order.Count, graph.Nodes.Count - stopped.Count, $"Вычислен узел «{node.Id}»");
        }
    }

    internal static bool IsBuiltInType(string type) => type switch
    {
        "Number" or "Boolean" or "String" or "Relay" or
        "AiPromptNode" or "McpToolNode" or
        "Add" or "Subtract" or "Multiply" or "Divide" or "Power" or "Abs" or "Round" or "Min" or "Max" or "Sin" or "Cos" or
        "Equal" or "Less" or "Greater" or "And" or "Or" or "Not" or "If" or
        "Range" or "LinSpace" or "ListCount" or "ListGet" or "ListJoin" or "GridPoints" or "PointsZip" or
        "ListFlatten" or "ListTranspose" or "ListChop" or "ListGroupByKey" or "ListFilterByBoolMask" or "ListSortByKey" or "ListUniqueItems" or
        "Point" or "Line" or "Circle" or "Arc" or "Polyline" or "LineChain" or "LineZip" or "CircleAtPoints" or "TotalLength" or
        "Move" or "Rotate" or "Scale" or "Mirror" or "ArrayLinear" or "ArrayRadial" or
        "Point3D" or "Points3DZip" or "Line3D" or "Polyline3D" or "Box3D" or "Extrude" or "Move3D" or "ArrayLinear3D" or
        "Spline" or "Arc3D" or "Loft" or "Sweep" or "SolidUnion" or "SolidSubtract" or "SolidIntersect" or
        "Text" or "MText" or "DimensionAligned" or "Hatch" or "BlockInsert" or "BlockSetAttr" or "BlockGetAttr" or
        "TableFromBim" or "TableToCsv" or "TableFromCsv" or
        "BimElement" or "TotalVolume" or "BimTakeoff" or
        "SelectEntity" or "SelectEntitiesByLayer" or "GetEntityGeometry" or "GetEntityProps" or "GetBimProperty" or "FilterByLayer" or "FilterByBim" or
        "NumberSlider" or "IntegerSlider" or "Toggle" or "LayerPicker" or "Dropdown" or "CodeBlock" or "Formula" => true,
        _ => SpatialMathNodes.Contains(type) || GeometryRecipeNodes.Contains(type) || DataTreeNodes.Contains(type) || CurveNodes.Contains(type) || MeshNodes.Contains(type) || SurfaceNodes.Contains(type)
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
        CadContextSnapshot? cadContext,
        CancellationToken cancellationToken)
    {
        if (node.Inputs.Count == 0)
            return ComputeSingle(node.Id, node, new Dictionary<string, object>(0, StringComparer.Ordinal), cadContext, cancellationToken);

        var rawInputs = new Dictionary<string, object>(node.Inputs.Count, StringComparer.Ordinal);
        foreach (var (port, srcId) in node.Inputs)
            rawInputs[port] = values[srcId];

        if (DataTreeNodes.Contains(node.Type))
        {
            if (node.Lacing != LacingMode.Auto || node.InputLevels is { Count: > 0 })
                throw new GraphException("Tree/Script nodes preserve structure; automatic List@Level/lacing is not supported.", "tree_lacing_forbidden", node.Id);
            return DataTreeNodes.Calculate(node.Id, node.Type, rawInputs, cancellationToken);
        }
        return ListEngine.ExecuteWithLacing(node, rawInputs,
            (effectiveId, scopedInputs) => ComputeSingle(effectiveId, node, scopedInputs, cadContext, cancellationToken));
    }

    private static object ComputeSingle(
        string id,
        Node node,
        IReadOnlyDictionary<string, object> rawInputs,
        CadContextSnapshot? cadContext,
        CancellationToken cancellationToken)
    {
        T Input<T>(string port, string expectedRu)
        {
            if (rawInputs[port] is T value) return value;
            string srcId = node.Inputs[port];
            throw new GraphException($"Вход «{id}.{port}» ожидает {expectedRu}. Проверьте узел «{srcId}».",
                "type_mismatch", node.Id, port);
        }

        IReadOnlyList<T> InputList<T>(string port, string expectedRu)
        {
            if (ListEngine.TryAsTypedList<T>(rawInputs[port], out var typed)) return typed;
            string srcId = node.Inputs[port];
            throw new GraphException($"Вход «{id}.{port}» ожидает {expectedRu}. Проверьте узел «{srcId}».",
                "type_mismatch", node.Id, port);
        }

        double Num(string port) => Input<double>(port, "число");
        bool Bool(string port) => Input<bool>(port, "логическое значение");
        string Str(string port) => Input<string>(port, "строку");
        Point2 Pt(string port) => Input<Point2>(port, "точку");
        Point3 Pt3(string port) => Input<Point3>(port, "3D-точку");
        IReadOnlyList<double> NumList(string port) => InputList<double>(port, "список чисел");
        IReadOnlyList<Point2> PtList(string port) => InputList<Point2>(port, "список точек");
        IReadOnlyList<Point3> Pt3List(string port) => InputList<Point3>(port, "список 3D-точек");
        object Any(string port) => rawInputs[port];

        object output = node.Type switch
        {
            // Ввод
            "Number" or "NumberSlider" => node.Value,
            "IntegerSlider" => Math.Round(node.Value, MidpointRounding.AwayFromZero),
            "Boolean" or "Toggle" => node.BoolValue,
            "String" or "LayerPicker" or "Dropdown" => node.StringValue,
            "CodeBlock" => CodeBlockEngine.Evaluate(node.StringValue, id),
            "Formula" => CodeBlockEngine.Evaluate(Str("expr"), id, Num("x"), Num("y")),
            "AiPromptNode" or "McpToolNode" => (node.Manual ?? new ManualNodeSettings()).ReadPinned(node.Type, node.Id),

            // Математика
            "Add" => Num("a") + Num("b"),
            "Subtract" => Num("a") - Num("b"),
            "Multiply" => Num("a") * Num("b"),
            "Divide" => DivideChecked(id, Num("a"), Num("b")),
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
            "Relay" => Any("value"),

            // Списки
            "Range" => MakeRange(id, Num("start"), Num("step"), Num("count")),
            "LinSpace" => MakeLinSpace(id, Num("start"), Num("end"), Num("count")),
            "ListCount" => (double)GetListCount(id, Any("list")),
            "ListGet" => GetListItem(id, Any("list"), Num("index")),
            "ListJoin" => JoinGeometry(id, Any("a"), Any("b")),
            "GridPoints" => MakeGridPoints(id,
                Num("originX"), Num("originY"), Num("stepX"), Num("stepY"), Num("countX"), Num("countY")),
            "PointsZip" => ZipPoints(id, NumList("xs"), NumList("ys")),
            "ListFlatten" => ListEngine.Flatten(id, Any("list"), Num("depth")),
            "ListTranspose" => ListEngine.Transpose(id, Any("list")),
            "ListChop" => ListEngine.Chop(id, Any("list"), Num("length")),
            "ListGroupByKey" => ListEngine.GroupByKey(id, Any("list"), Any("keys")),
            "ListFilterByBoolMask" => ListEngine.FilterByBoolMask(id, Any("list"), Any("mask")),
            "ListSortByKey" => ListEngine.SortByKey(id, Any("list"), Any("keys")),
            "ListUniqueItems" => ListEngine.UniqueItems(id, Any("list")),

            // Геометрия
            "Point" => new Point2(Num("x"), Num("y")),
            "Line" => new Segment(id, Pt("start"), Pt("end")),
            "Circle" => MakeCircle(id, Pt("center"), Num("radius")),
            "Arc" => MakeArc(id, Pt("center"), Num("radius"), Num("startAngle"), Num("endAngle")),
            "Polyline" => MakePolyline(id, PtList("points")),
            "LineChain" => MakeLineChain(id, PtList("points")),
            "LineZip" => ZipLines(id, PtList("starts"), PtList("ends")),
            "CircleAtPoints" => MakeCirclesAtPoints(id, PtList("centers"), Num("radius")),
            "TotalLength" => GeometryOps.Length(Any("geometry")),

            // Преобразования
            "Move" => MakeMove(id, Any("geometry"), Num("dx"), Num("dy")),
            "Rotate" => MakeRotate(id, Any("geometry"), Num("cx"), Num("cy"), Num("angleDeg")),
            "Scale" => MakeScale(id, Any("geometry"), Num("cx"), Num("cy"), Num("factor")),
            "Mirror" => MakeMirror(id, Any("geometry"), Pt("p1"), Pt("p2")),
            "ArrayLinear" => MakeArrayLinear(id, Any("geometry"), Num("dx"), Num("dy"), Num("count")),
            "ArrayRadial" => MakeArrayRadial(id, Any("geometry"), Num("cx"), Num("cy"), Num("count"), Num("totalAngleDeg")),

            // 3D-геометрия
            "Point3D" => new Point3(Num("x"), Num("y"), Num("z")),
            "Points3DZip" => ZipPoints3D(id, NumList("xs"), NumList("ys"), NumList("zs")),
            "Line3D" => new Segment3(id, Pt3("start"), Pt3("end")),
            "Polyline3D" => MakePolyline3D(id, Pt3List("points")),
            "Box3D" => MakeBox3D(id, Pt3("origin"), Num("width"), Num("depth"), Num("height")),
            "Extrude" => MakeExtrude(id, Any("profile"), Num("height"), Num("elevation")),
            "Move3D" => GeometryOps.TransformGeometry3D(Any("geometry"), id, Num("dx"), Num("dy"), Num("dz")),
            "ArrayLinear3D" => MakeArrayLinear3D(id, Any("geometry"), Num("dx"), Num("dy"), Num("dz"), Num("count")),
            "Spline" => MakeSpline(id, PtList("points"), Bool("closed")),
            "Arc3D" => MakeArc3D(id, Pt3("start"), Pt3("mid"), Pt3("end")),
            "Loft" => SolidOps.MakeLoft(id, Any("profileA"), Any("profileB"), Num("elevationA"), Num("elevationB")),
            "Sweep" => SolidOps.MakeSweep(id, Any("profile"), Any("path")),
            "SolidUnion" => SolidOps.MakeBoolean(id, SolidOpKind.Union, Any("a"), Any("b")),
            "SolidSubtract" => SolidOps.MakeBoolean(id, SolidOpKind.Subtract, Any("a"), Any("b")),
            "SolidIntersect" => SolidOps.MakeBoolean(id, SolidOpKind.Intersect, Any("a"), Any("b")),

            // Оформление
            "Text" => MakeText(id, Pt("position"), Str("text"), Num("height"), Num("rotationDeg"), multiline: false, width: 0),
            "MText" => MakeText(id, Pt("position"), Str("text"), Num("height"), rotationDeg: 0, multiline: true, width: Num("width")),
            "DimensionAligned" => MakeDimension(id, Pt("start"), Pt("end"), Num("offset"), Str("textOverride")),
            "Hatch" => MakeHatch(id, Any("boundary"), Str("pattern"), Num("scale")),
            "BlockInsert" => MakeBlockInsert(id, Str("name"), Pt("position"), Num("scale"), Num("rotationDeg")),
            "BlockSetAttr" => SetBlockAttribute(id, Any("block"), Str("tag"), Str("value")),
            "BlockGetAttr" => GetBlockAttribute(id, Any("block"), Str("tag")),

            // Таблицы
            "TableFromBim" => CoreTableOps.TableFromBim(Any("geometry"), id),
            "TableToCsv" => CoreTableOps.TableToCsv(Str("tableJson"), id),
            "TableFromCsv" => CoreTableOps.TableFromCsv(Str("csv"), id),

            // BIM
            "BimElement" => MakeBimElement(id, Any("geometry"), Str("category"), Str("mark"), Str("material"), Str("level"), Str("layer")),
            "TotalVolume" => GeometryOps.Volume(Any("geometry")),
            "BimTakeoff" => GeometryOps.BuildBimTakeoffJson(Any("geometry"), id),

            // CAD
            "SelectEntity" => CadNodeOps.SelectEntity(id, Str("handle"), cadContext),
            "SelectEntitiesByLayer" => CadNodeOps.SelectEntitiesByLayer(Str("layer"), cadContext),
            "GetEntityGeometry" => CadNodeOps.GetEntityGeometry(id, Any("entity")),
            "GetEntityProps" => CadNodeOps.GetEntityProps(id, Any("entity"), Str("property")),
            "GetBimProperty" => CadNodeOps.GetBimProperty(id, Any("entity"), Str("field")),
            "FilterByLayer" => CadNodeOps.FilterByLayer(id, Any("entities"), Str("layer")),
            "FilterByBim" => CadNodeOps.FilterByBim(id, Any("entities"), Str("category"), Str("mark")),

            _ when MeshNodes.Contains(node.Type) => MeshNodes.Compute(id,node.Type,rawInputs),
            _ when GeometryRecipeNodes.Contains(node.Type) => GeometryRecipeNodes.Compute(id,node.Type,rawInputs),
            _ when SurfaceNodes.Contains(node.Type) => SurfaceNodes.Execute(new NodeExecutionContext(id, node.Type, rawInputs, cancellationToken)),
            _ when CurveNodes.Contains(node.Type) => CurveNodes.Execute(new NodeExecutionContext(id, node.Type, rawInputs, cancellationToken)),
            _ when SpatialMathNodes.Contains(node.Type) => SpatialMathNodes.Execute(new NodeExecutionContext(id, node.Type, rawInputs, cancellationToken)),
            _ => NodeCatalog.Execute(new NodeExecutionContext(id, node.Type, rawInputs, cancellationToken))
        };

        if (output is double number && !double.IsFinite(number))
            throw new GraphException($"Переполнение в узле «{node.Id}».", "overflow", node.Id);
        if (output is Segment line && line.Start == line.End)
            throw new GraphException($"Отрезок «{id}» имеет нулевую длину.", "zero_length", node.Id);
        if (output is Segment3 line3 && line3.Start == line3.End)
            throw new GraphException($"3D-отрезок «{id}» имеет нулевую длину.", "zero_length", node.Id);
        return output;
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

    private static int GetListCount(string id, object value) =>
        ListEngine.AsObjectList(value, id, "list").Count;

    private static object GetListItem(string id, object value, double rawIndex)
    {
        var list = ListEngine.AsObjectList(value, id, "list");
        int idx = ReadCount(id, rawIndex, "index", min: 0, max: Math.Max(0, list.Count - 1));
        if (list.Count == 0)
            throw new GraphException($"Индекс вне диапазона в узле «{id}».", "index_out_of_range", id, "index");
        return list[idx];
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

    private static IReadOnlyList<Point3> ZipPoints3D(string id, IReadOnlyList<double> xs, IReadOnlyList<double> ys, IReadOnlyList<double> zs)
    {
        if (xs.Count != ys.Count || xs.Count != zs.Count)
            throw new GraphException($"Списки xs ({xs.Count}), ys ({ys.Count}) и zs ({zs.Count}) в узле «{id}» имеют разную длину.",
                "length_mismatch", id);
        var pts = new Point3[xs.Count];
        for (int i = 0; i < xs.Count; i++)
            pts[i] = new Point3(xs[i], ys[i], zs[i]);
        return Array.AsReadOnly(pts);
    }

    private static Polyline3 MakePolyline3D(string id, IReadOnlyList<Point3> pts)
    {
        if (pts.Count < 2)
            throw new GraphException($"3D-полилиния «{id}» требует минимум 2 точки.", "invalid_geometry", id, "points");
        return new Polyline3(id, pts, Closed: false);
    }

    private static Box3 MakeBox3D(string id, Point3 origin, double w, double d, double h)
    {
        if (!double.IsFinite(w) || w <= 0)
            throw new GraphException($"Ширина параллелепипеда «{id}» должна быть больше 0.", "invalid_dimension", id, "width");
        if (!double.IsFinite(d) || d <= 0)
            throw new GraphException($"Глубина параллелепипеда «{id}» должна быть больше 0.", "invalid_dimension", id, "depth");
        if (!double.IsFinite(h) || h <= 0)
            throw new GraphException($"Высота параллелепипеда «{id}» должна быть больше 0.", "invalid_dimension", id, "height");
        if (!double.IsFinite(origin.X + w) || !double.IsFinite(origin.Y + d) || !double.IsFinite(origin.Z + h))
            throw new GraphException($"Переполнение габаритов параллелепипеда «{id}».", "overflow", id);
        return new Box3(id, origin, w, d, h);
    }

    private static Extrusion3 MakeExtrude(string id, object profile, double height, double elevation)
    {
        if (!double.IsFinite(height) || height <= 0)
            throw new GraphException($"Высота выдавливания «{id}» должна быть больше 0.", "invalid_dimension", id, "height");
        if (!double.IsFinite(elevation) || !double.IsFinite(elevation + height))
            throw new GraphException($"Недопустимая отметка выдавливания «{id}».", "overflow", id, "elevation");

        IReadOnlyList<Point2> pts;
        var flattened = GeometryOps.FlattenGeometry(profile, id);
        if (flattened.Count != 1)
            throw new GraphException($"Выдавливание «{id}» ожидает ровно один замкнутый контур (Polyline или Circle).",
                "invalid_geometry", id, "profile");
        BimMetadata? bim = GeometryOps.GetBim(flattened[0]);
        switch (flattened[0])
        {
            case Polyline2 pl when pl.Closed && pl.Points.Count >= 3:
                pts = pl.Points;
                break;
            case Circle2 c:
            {
                const int sides = 32;
                var ring = new Point2[sides];
                for (int i = 0; i < sides; i++)
                {
                    double ang = 2.0 * Math.PI * i / sides;
                    ring[i] = new Point2(c.Center.X + c.Radius * Math.Cos(ang), c.Center.Y + c.Radius * Math.Sin(ang));
                }
                pts = Array.AsReadOnly(ring);
                break;
            }
            default:
                throw new GraphException($"Выдавливание «{id}» ожидает замкнутую Polyline (минимум 3 точки) или Circle.",
                    "invalid_geometry", id, "profile");
        }
        double area = GeometryOps.PolygonArea(pts);
        if (!double.IsFinite(area) || area <= 1e-12)
            throw new GraphException($"Контур выдавливания «{id}» имеет нулевую площадь.", "invalid_geometry", id, "profile");
        return new Extrusion3(id, pts, elevation, height, bim);
    }

    private static IReadOnlyList<object> MakeArrayLinear3D(string id, object geom, double dx, double dy, double dz, double rawCount)
    {
        int count = ReadCount(id, rawCount);
        var items = GeometryOps.FlattenGeometry(geom, id);
        if ((long)items.Count * count > MaxCollectionItems)
            throw new GraphException($"Превышен предел в {MaxCollectionItems} объектов в узле «{id}».", "range_limit", id);
        var all = new List<object>(items.Count * count);
        for (int i = 0; i < count; i++)
            all.AddRange(GeometryOps.TransformGeometry3D(items, $"{id}_{i}", dx * i, dy * i, dz * i));
        return all.AsReadOnly();
    }

    private static Spline2 MakeSpline(string id, IReadOnlyList<Point2> pts, bool closed)
    {
        if (pts.Count < (closed ? 3 : 2))
            throw new GraphException($"Сплайн «{id}» требует минимум {(closed ? 3 : 2)} точки.", "invalid_geometry", id, "points");
        return new Spline2(id, pts, closed, Degree: 3);
    }

    private static Arc3 MakeArc3D(string id, Point3 start, Point3 mid, Point3 end)
    {
        var arc = new Arc3(id, start, mid, end);
        if (!arc.TryComputeCircle(out _, out _, out _, out _))
            throw new GraphException($"Точки 3D-дуги «{id}» коллинеарны или совпадают.", "invalid_geometry", id);
        return arc;
    }

    private static TextNote2 MakeText(string id, Point2 pos, string content, double height, double rotationDeg, bool multiline, double width)
    {
        if (!double.IsFinite(height) || height <= 0)
            throw new GraphException($"Высота текста «{id}» должна быть больше 0.", "invalid_dimension", id, "height");
        return new TextNote2(id, pos, content ?? "", height, rotationDeg, multiline, Math.Max(0, width));
    }

    private static Dimension2 MakeDimension(string id, Point2 start, Point2 end, double offset, string textOverride)
    {
        if (start == end)
            throw new GraphException($"Размер «{id}» требует две различные точки.", "zero_length", id);
        string? ov = string.IsNullOrEmpty(textOverride) ? null : textOverride;
        return new Dimension2(id, start, end, offset, ov);
    }

    private static Hatch2 MakeHatch(string id, object boundary, string pattern, double scale)
    {
        if (!double.IsFinite(scale) || scale <= 0)
            throw new GraphException($"Масштаб штриховки «{id}» должен быть больше 0.", "invalid_dimension", id, "scale");
        var (pts, _, bim) = SolidOps.ExtractClosedProfile(boundary, id, "boundary");
        string pat = string.IsNullOrWhiteSpace(pattern) ? "ANSI31" : pattern.Trim().ToUpperInvariant();
        return new Hatch2(id, pts, pat, scale, 0, bim);
    }

    private static BlockInsert2 MakeBlockInsert(string id, string name, Point2 pos, double scale, double rotationDeg)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new GraphException($"Имя блока «{id}» не должно быть пустым.", "invalid_geometry", id, "name");
        if (!double.IsFinite(scale) || scale <= 0)
            throw new GraphException($"Масштаб блока «{id}» должен быть больше 0.", "invalid_dimension", id, "scale");
        return new BlockInsert2(id, name.Trim(), pos, scale, rotationDeg);
    }

    private static BlockInsert2 SetBlockAttribute(string id, object blockObj, string tag, string value)
    {
        if (string.IsNullOrWhiteSpace(tag))
            throw new GraphException($"Тег атрибута в «{id}» не должен быть пустым.", "invalid_geometry", id, "tag");
        var items = GeometryOps.FlattenGeometry(blockObj, id);
        if (items.Count != 1 || items[0] is not BlockInsert2 blk)
            throw new GraphException($"Вход «{id}.block» ожидает вставку блока (BlockInsert).", "type_mismatch", id, "block");
        var attrs = new Dictionary<string, string>(blk.Attributes, StringComparer.OrdinalIgnoreCase)
        {
            [tag.Trim()] = value ?? ""
        };
        return blk with { Id = id, Attributes = new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(attrs) };
    }

    private static string GetBlockAttribute(string id, object blockObj, string tag)
    {
        var items = GeometryOps.FlattenGeometry(blockObj, id);
        if (items.Count != 1 || items[0] is not BlockInsert2 blk)
            throw new GraphException($"Вход «{id}.block» ожидает вставку блока (BlockInsert).", "type_mismatch", id, "block");
        return blk.Attributes.TryGetValue(tag?.Trim() ?? "", out string? val) ? val : "";
    }

    private static IReadOnlyList<object> MakeBimElement(
        string id, object geom, string category, string mark, string material, string level, string layer)
    {
        string normalizedLayer = string.IsNullOrWhiteSpace(layer) ? "0" : layer.Trim();
        var bim = new BimMetadata(category.Trim(), mark.Trim(), material.Trim(), level.Trim(), normalizedLayer);
        return GeometryOps.WithBim(geom, id, bim);
    }

    private static string InferRuntimeType(object result, string nodeType) => result switch
    {
        double => "Number",
        bool => "Boolean",
        string => "String",
        Point2 => "Point",
        Point3 => "Point3",
        Vector3 => "Vector3",
        Quaternion => "Quaternion",
        Matrix4x4 => "Matrix4x4",
        Plane => "Plane",
        CoordinateSystem => "CoordinateSystem",
        Curve3D => "Curve3D",
        NurbsSurface3D => "Surface3D",
        IReadOnlyList<Curve3D> => "CurveList",
        Segment => "Line",
        Circle2 => "Circle",
        Arc2 => "Arc",
        Polyline2 => "Polyline",
        Segment3 => "Line3D",
        Polyline3 => "Polyline3D",
        Box3 or Extrusion3 or SolidOp3 => "Solid3D",
        GeometryRecipe => "GeometryRecipe",
        GeometryMesh => "GeometryMesh",
        DataTree => "DataTree",
        Spline2 or TextNote2 or Dimension2 or Hatch2 or BlockInsert2 => "Geometry",
        Arc3 => "Line3D",
        CadEntityData => "CadEntity",
        IReadOnlyList<CadEntityData> => "CadEntityList",
        IReadOnlyList<double> => "NumberList",
        IReadOnlyList<Point2> => "PointList",
        IReadOnlyList<Point3> => "Point3List",
        IReadOnlyList<object> ol => ol.Any(ListEngine.IsList) ? "List" : (NodeCatalog.IsOutputType(nodeType) ? "GeometryList" : "List"),
        _ => NodeCatalog.OutputType(nodeType)
    };

    private static string FormatValue(object result) => ListEngine.FormatLabel(result);
}
