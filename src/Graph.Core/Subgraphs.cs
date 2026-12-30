using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Graph.Core;

/// <summary>Explicitly imported, immutable, process-local definitions of reusable JSON v1 graphs.</summary>
public static class Subgraphs
{
    public const int MaxDepth = 8;
    public const int MaxExpandedNodes = 4096;
    private const int MaxBytes = 256 * 1024;
    private const string Extension = ".nvpsub.json";
    private sealed record Port(string Name, string Type, string Node);
    private sealed record Definition(NodeDescriptor Descriptor, Port[] Inputs, Port[] Outputs, string Body, string Source);
    private sealed record Plan(Definition Definition, GraphDefinition Graph, int Depth, int Cost,
        IReadOnlyDictionary<string, object> Defaults);

    private static readonly Dictionary<string, Plan> Loaded = new(StringComparer.Ordinal);
    private static readonly IReadOnlyDictionary<string, object> NoDefaults =
        new ReadOnlyDictionary<string, object>(new Dictionary<string, object>());

    public static IReadOnlyDictionary<string, object> Defaults(string type)
    {
        lock (Loaded) return Loaded.TryGetValue(type, out var plan) ? plan.Defaults : NoDefaults;
    }

    /// <summary>Return an immutable source snapshot for editing a new version.
    /// The loaded definition itself remains unchanged and process-local.</summary>
    public static bool TryGetBodyJson(string type, out string? json)
    {
        lock (Loaded)
        {
            if (Loaded.TryGetValue(type, out var plan)) { json = plan.Definition.Body; return true; }
            json = null; return false;
        }
    }

    /// <summary>Expose literal nodes as parameters. The host decides when to import the saved file.</summary>
    public static void Save(string path, string id, string name, string graphJson)
    {
        CheckPath(path);
        var graph = GraphDefinition.Parse(graphJson);
        using var body = JsonDocument.Parse(graphJson);
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
        string json = JsonSerializer.Serialize(new
        {
            version = 1, id, name, description = $"Подграф «{name}»",
            inputs = graph.Nodes.Values.Where(n => n.Type is "Number" or "Boolean" or "String")
                .Select(n => new Port(n.Id, n.Type, n.Id)),
            outputs = graph.Outputs.Select(output => new Port(output,
                NodeCatalog.OutputType(graph.Nodes[output].Type), output)),
            graph = body.RootElement
        }, options);
        if (Encoding.UTF8.GetByteCount(json) > MaxBytes)
            throw new GraphException("Определение подграфа больше 256 КиБ.", "file_too_large");

        Prepare(new[] { Parse(json) }, register: false);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, json);
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public static NodeDescriptor LoadFile(string path) => Prepare(new[] { Read(path) }, register: true)[0];

    public static IReadOnlyList<NodeDescriptor> LoadDirectory(string directory)
    {
        var paths = Directory.EnumerateFiles(directory, "*" + Extension).Take(GraphDefinition.MaxNodes + 1).ToArray();
        if (paths.Length > GraphDefinition.MaxNodes)
            throw new GraphException("Слишком много подграфов в одном каталоге.", "subgraph_limit");
        return Prepare(paths.OrderBy(p => p, StringComparer.Ordinal).Select(Read).ToArray(), register: true);
    }

    private static void CheckPath(string path)
    {
        if (!path.EndsWith(Extension, StringComparison.OrdinalIgnoreCase))
            throw new GraphException("Ожидался файл *.nvpsub.json.", "invalid_subgraph");
    }

    private static Definition Read(string path)
    {
        CheckPath(path);
        using var file = File.OpenRead(path);
        if (file.Length > MaxBytes)
            throw new GraphException("Определение подграфа больше 256 КиБ.", "file_too_large");
        using var reader = new StreamReader(file, new UTF8Encoding(false, true));
        try { return Parse(reader.ReadToEnd()); }
        catch (Exception e) when (e is JsonException or DecoderFallbackException)
        {
            throw new GraphException($"Некорректный JSON подграфа «{Path.GetFileName(path)}».", "invalid_subgraph");
        }
    }

    private static Definition Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        GraphDefinition.CheckFields(root, "Подграф", "version", "id", "name", "description", "inputs", "outputs", "graph");
        var version = root.GetProperty("version");
        if (version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out int v) || v != 1)
            throw new GraphException("Поддерживается только версия 1 определения подграфа.", "invalid_subgraph");

        static string Field(JsonElement item, string key, bool identifier = false)
        {
            var value = item.GetProperty(key);
            if (value.ValueKind == JsonValueKind.String && value.GetString() is string s &&
                (identifier ? GraphDefinition.IsValidId(s) : key == "description" || !string.IsNullOrWhiteSpace(s)))
                return s;
            throw new GraphException($"Недопустимое поле «{key}» в определении подграфа.", "invalid_subgraph");
        }

        Port[] Ports(string key)
        {
            var list = root.GetProperty(key);
            if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > GraphDefinition.MaxNodes)
                throw new GraphException($"Ожидался массив портов «{key}».", "invalid_subgraph");
            var names = new HashSet<string>(StringComparer.Ordinal);
            var nodes = new HashSet<string>(StringComparer.Ordinal);
            var ports = new List<Port>();
            foreach (var item in list.EnumerateArray())
            {
                GraphDefinition.CheckFields(item, key, "name", "type", "node");
                var port = new Port(Field(item, "name", true), Field(item, "type"), Field(item, "node", true));
                if (!names.Add(port.Name) || !nodes.Add(port.Node))
                    throw new GraphException($"Повтор имени или узла порта «{port.Name}».", "invalid_subgraph");
                ports.Add(port);
            }
            return ports.ToArray();
        }

        var inputs = Ports("inputs");
        var outputs = Ports("outputs");
        var descriptor = new NodeDescriptor("Subgraph." + Field(root, "id", true), Field(root, "name"),
            "Подграфы", Field(root, "description"), "GeometryList",
            Array.AsReadOnly(inputs.Select(p => new PortDescriptor(p.Name, p.Type, p.Name, p.Node)).ToArray()),
            IsOutputCandidate: true,
            Constraints: Array.AsReadOnly(outputs.Select(p => $"Выход {p.Name} ({p.Type})").ToArray()));
        return new Definition(descriptor, inputs, outputs, root.GetProperty("graph").GetRawText(),
            JsonSerializer.Serialize(root));
    }

    // Import all or none. Resolve names in memory, never follow file paths in a graph.
    private static IReadOnlyList<NodeDescriptor> Prepare(Definition[] source, bool register)
    {
        lock (Loaded)
        {
            var definitions = new Dictionary<string, Definition>(StringComparer.Ordinal);
            foreach (var item in source)
            {
                string type = item.Descriptor.Type;
                if (!definitions.TryAdd(type, item) ||
                    (Loaded.TryGetValue(type, out var previous)
                        ? previous.Definition.Source != item.Source
                        : NodeCatalog.TryDescribe(type, out _)))
                    throw new GraphException($"Тип «{type}» уже определён. Используйте другой id.", "node_type_conflict");
            }
            var descriptors = definitions.ToDictionary(p => p.Key, p => p.Value.Descriptor);
            var compiled = new Dictionary<string, Plan>(StringComparer.Ordinal);
            var stack = new HashSet<string>(StringComparer.Ordinal);

            Plan Compile(string type)
            {
                if (Loaded.TryGetValue(type, out var cached) || compiled.TryGetValue(type, out cached)) return cached;
                if (!stack.Add(type))
                    throw new GraphException($"Циклическая ссылка на «{type}».", "subgraph_cycle");
                if (stack.Count > MaxDepth) throw DepthError(type);

                var definition = definitions[type];
                var graph = GraphDefinition.Parse(definition.Body, descriptors);
                int depth = 1, cost = graph.Nodes.Count;
                foreach (var n in graph.Nodes.Values)
                {
                    if (!definitions.ContainsKey(n.Type) && !Loaded.ContainsKey(n.Type)) continue;
                    var nested = Compile(n.Type);
                    depth = Math.Max(depth, 1 + nested.Depth);
                    if (depth > MaxDepth) throw DepthError(type);
                    // Count every occurrence, including duplicate references to the same definition.
                    cost += nested.Cost;
                    if (cost > MaxExpandedNodes)
                        throw new GraphException($"Подграф «{type}» превышает лимит развёртки {MaxExpandedNodes}.",
                            "subgraph_limit");
                }
                var defaults = Validate(definition, graph, descriptors);
                stack.Remove(type);
                return compiled[type] = new Plan(definition, graph, depth, cost, defaults);
            }

            foreach (var type in definitions.Keys) Compile(type);
            if (register && compiled.Count != 0)
            {
                NodeCatalog.RegisterBatch(compiled.Values.Select(p =>
                    (p.Definition.Descriptor, (Func<NodeExecutionContext, object>)(ctx => Execute(p, ctx)))));
                foreach (var pair in compiled) Loaded.Add(pair.Key, pair.Value);
            }
            return source.Select(d => d.Descriptor).ToArray();
        }
    }

    private static GraphException DepthError(string type) =>
        new($"Глубина вложенности «{type}» больше {MaxDepth}.", "subgraph_depth");

    private static IReadOnlyDictionary<string, object> Validate(Definition definition, GraphDefinition graph,
        Dictionary<string, NodeDescriptor> descriptors)
    {
        NodeDescriptor Describe(Node n) => descriptors.GetValueOrDefault(n.Type) ?? NodeCatalog.Describe(n.Type);
        var visiting = new HashSet<string>();
        var done = new HashSet<string>();
        void Visit(Node n)
        {
            if (done.Contains(n.Id)) return;
            if (!visiting.Add(n.Id))
                throw new GraphException($"Цикл узлов внутри «{definition.Descriptor.Type}».", "subgraph_cycle", n.Id);
            foreach (var port in Describe(n).Inputs)
            {
                string sourceId = n.Inputs[port.Name];
                if (!graph.Nodes.TryGetValue(sourceId, out var source))
                    throw new GraphException($"Узел «{sourceId}» не найден.", "missing_source", n.Id, port.Name);
                if (!NodeCatalog.IsCompatible(Describe(source).OutputType, port.Type))
                    throw new GraphException($"Несовместимый тип «{n.Id}.{port.Name}».", "type_mismatch", n.Id, port.Name);
                Visit(source);
            }
            visiting.Remove(n.Id);
            done.Add(n.Id);
        }
        foreach (var n in graph.Nodes.Values) Visit(n);

        var defaults = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var port in definition.Inputs)
        {
            if (!graph.Nodes.TryGetValue(port.Node, out var node) || node.Type != port.Type ||
                node.Type is not ("Number" or "Boolean" or "String"))
                throw new GraphException($"Вход «{port.Name}» должен ссылаться на литерал того же типа.",
                    "type_mismatch", port.Node, port.Name);
            defaults.Add(port.Name, node.Type switch
            {
                "Number" => node.Value, "Boolean" => node.BoolValue, _ => node.StringValue
            });
        }
        if (!graph.Outputs.ToHashSet().SetEquals(definition.Outputs.Select(p => p.Node)))
            throw new GraphException("Выходы подграфа должны соответствовать graph.outputs.", "invalid_output");
        foreach (var port in definition.Outputs)
            if (Describe(graph.Nodes[port.Node]).OutputType != port.Type)
                throw new GraphException($"Несовместимый тип выхода «{port.Name}».", "type_mismatch", port.Node, port.Name);
        return new ReadOnlyDictionary<string, object>(defaults);
    }

    private static object Execute(Plan plan, NodeExecutionContext ctx)
    {
        var nodes = new Dictionary<string, Node>(plan.Graph.Nodes);
        foreach (var port in plan.Definition.Inputs)
        {
            var n = nodes[port.Node];
            if (!ctx.Inputs.TryGetValue(port.Name, out var value))
                throw new GraphException($"Подключите вход «{ctx.Id}.{port.Name}».", "missing_input", ctx.Id, port.Name);
            nodes[n.Id] = (n.Type, value) switch
            {
                ("Number", double d) when double.IsFinite(d) => n with { Value = d },
                ("Boolean", bool b) => n with { BoolValue = b },
                ("String", string s) => n with { StringValue = s },
                _ => throw new GraphException($"Неверный тип «{ctx.Id}.{port.Name}».", "type_mismatch", ctx.Id, port.Name)
            };
        }

        GraphResult result;
        try
        {
            result = GraphEngine.Evaluate(plan.Graph with { Nodes = nodes }, cache: null,
                cancellationToken: ctx.CancellationToken);
        }
        catch (GraphException e)
        {
            throw new GraphException($"Подграф «{ctx.Id}» — {e.Message}", e.Code, ctx.Id);
        }
        if (result.IsPartial) throw new GraphException($"Подграф «{ctx.Id}» содержит Freeze; его выход неполон.", "graph_partial", ctx.Id);
        var values = result.Nodes.ToDictionary(n => n.Id, n => n.Value!);
        var geometry = new List<object>();
        foreach (var port in plan.Definition.Outputs)
        {
            int index = 0;
            foreach (var item in GeometryOps.FlattenGeometry(values[port.Node], ctx.Id))
            {
                if (geometry.Count >= GraphEngine.MaxCollectionItems)
                    throw new GraphException($"Слишком много объектов в подграфе «{ctx.Id}».", "range_limit", ctx.Id);
                // A dot cannot occur in a user node ID. The port and its local ordinal
                // keep IDs unambiguous even for repeated or nested geometry lists.
                string id = $"{ctx.Id}.{port.Name}.{index++}";
                geometry.Add(item switch
                {
                    Segment s => s with { Id = id },
                    Circle2 c => c with { Id = id },
                    Arc2 a => a with { Id = id },
                    Polyline2 p => p with { Id = id },
                    Segment3 s3 => s3 with { Id = id },
                    Polyline3 p3 => p3 with { Id = id },
                    Box3 b => b with { Id = id },
                    Extrusion3 e => e with { Id = id },
                    _ => throw new GraphException($"Неверная геометрия подграфа «{ctx.Id}».", "type_mismatch", ctx.Id)
                });
            }
        }
        return geometry.AsReadOnly();
    }
}
