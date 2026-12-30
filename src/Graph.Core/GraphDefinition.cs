using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;

// The editor works with the parsed model. Keep unchecked drafts out of the public execution API.
[assembly: InternalsVisibleTo("Graph.Editing")]

namespace Graph.Core;

public sealed class GraphException : Exception
{
    public string Code { get; }
    public string? NodeId { get; }
    public string? Port { get; }

    public GraphException(string message, string code = "invalid_graph", string? nodeId = null,
        string? port = null) : base(message) => (Code, NodeId, Port) = (code, nodeId, port);
}

internal sealed record Node(
    string Id,
    string Type,
    double Value,
    IReadOnlyDictionary<string, string> Inputs,
    bool BoolValue = false,
    string StringValue = "",
    ManualNodeSettings? Manual = null,
    LacingMode Lacing = LacingMode.Auto,
    IReadOnlyDictionary<string, InputLevelSpec>? InputLevels = null,
    bool Frozen = false);

internal sealed record GraphDefinition(Dictionary<string, Node> Nodes, List<string> Outputs)
{
    public const int MaxNodes = 1024;
    public const int MaxFileBytes = 1024 * 1024;

    // Directory imports can refer to other definitions in the same batch.
    // Validate their ports before any new type becomes globally visible.
    public static GraphDefinition Parse(string json, IReadOnlyDictionary<string, NodeDescriptor>? additional = null)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        CheckFields(root, "Граф", "version", "nodes", "outputs");
        var version = root.GetProperty("version");
        if (version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var v) || v != 1)
            throw new GraphException("Поддерживается только version = 1.");

        var source = root.GetProperty("nodes");
        if (source.ValueKind != JsonValueKind.Array || source.GetArrayLength() is < 1 or > MaxNodes)
            throw new GraphException($"Массив nodes должен содержать от 1 до {MaxNodes} узлов.");

        var nodes = new Dictionary<string, Node>(StringComparer.Ordinal);
        foreach (var item in source.EnumerateArray())
        {
            var node = ReadNode(item, nodes.Count, additional);
            if (!nodes.TryAdd(node.Id, node))
                throw new GraphException($"Повторный id узла «{node.Id}».");
        }

        var outputs = new List<string>();
        var targets = root.GetProperty("outputs");
        if (targets.ValueKind != JsonValueKind.Array || targets.GetArrayLength() == 0)
            throw new GraphException("Нужен непустой массив outputs.");
        foreach (var target in targets.EnumerateArray())
        {
            string id = ReadId(target, "outputs");
            if (!nodes.TryGetValue(id, out var node) || Describe(node.Type, additional)?.IsOutputCandidate != true)
                throw new GraphException($"Выход «{id}» должен ссылаться на геометрический узел (Line, Circle, Arc, Polyline или GeometryList).");
            if (outputs.Contains(id))
                throw new GraphException($"Повторный выход «{id}».");
            outputs.Add(id);
        }
        return new GraphDefinition(nodes, outputs);
    }

    private static NodeDescriptor? Describe(string type, IReadOnlyDictionary<string, NodeDescriptor>? additional) =>
        additional?.GetValueOrDefault(type) ?? (NodeCatalog.TryDescribe(type, out var known) ? known : null);

    private static Node ReadNode(JsonElement item, int index, IReadOnlyDictionary<string, NodeDescriptor>? additional)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("id", out var key))
            throw new GraphException($"nodes[{index}] должен быть объектом с полем id.");
        string id = ReadId(key, $"nodes[{index}].id");
        if (!item.TryGetProperty("type", out var kind) || kind.ValueKind != JsonValueKind.String)
            throw new GraphException($"Узел «{id}» требует строковое поле type.");
        string type = kind.GetString()!;
        var inputs = new Dictionary<string, string>();
        var knownDesc = Describe(type, additional);
        bool frozen = false;
        if (item.TryGetProperty("frozen", out var frozenEl))
        {
            if (frozenEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new GraphException($"Флаг «{id}.frozen» должен быть логическим.", "invalid_frozen", id);
            frozen = frozenEl.GetBoolean();
        }
        if (knownDesc is { HasNumericValue: true })
        {
            CheckFieldsWithOptional(item, id, new[] { "id", "type", "value" }, "frozen");
            var value = item.GetProperty("value");
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out double d) || !double.IsFinite(d))
                throw new GraphException($"Узел «{id}» требует конечное число в value.");
            return new Node(id, type, d, inputs, Frozen: frozen);
        }
        if (knownDesc is { HasBooleanValue: true })
        {
            CheckFieldsWithOptional(item, id, new[] { "id", "type", "value" }, "frozen");
            var value = item.GetProperty("value");
            if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new GraphException($"Узел «{id}» требует логическое значение в value.");
            return new Node(id, type, 0, inputs, BoolValue: value.GetBoolean(), Frozen: frozen);
        }
        if (knownDesc is { HasStringValue: true })
        {
            CheckFieldsWithOptional(item, id, new[] { "id", "type", "value" }, "frozen");
            var value = item.GetProperty("value");
            if (value.ValueKind != JsonValueKind.String)
                throw new GraphException($"Узел «{id}» требует строковое значение в value.");
            return new Node(id, type, 0, inputs, StringValue: value.GetString()!, Frozen: frozen);
        }
        if (ManualNodeSettings.IsManual(type))
        {
            CheckFieldsWithOptional(item, id, new[] { "id", "type", "manual" }, "frozen");
            var manual = ManualNodeSettings.Parse(item.GetProperty("manual"), type, id);
            return new Node(id, type, 0, inputs, Manual: manual, Frozen: frozen);
        }

        var descriptor = knownDesc;
        if (descriptor == null)
            throw new GraphException($"Узел «{id}» имеет неизвестный тип «{type}».", "unknown_type", id);
        var ports = descriptor.Inputs.Select(p => p.Name).ToArray();
        CheckFieldsWithOptional(item, id, new[] { "id", "type", "inputs" }, "lacing", "inputLevels", "frozen");
        var links = item.GetProperty("inputs");
        CheckFields(links, $"{id}.inputs", ports);
        foreach (string port in ports)
            inputs.Add(port, ReadId(links.GetProperty(port), $"{id}.{port}"));

        LacingMode lacing = LacingMode.Auto;
        if (item.TryGetProperty("lacing", out var lacingEl))
        {
            if (lacingEl.ValueKind != JsonValueKind.String || !LacingCodec.TryParse(lacingEl.GetString(), out lacing))
                throw new GraphException($"Недопустимый режим сопоставления в узле «{id}.lacing».", "invalid_lacing", id);
        }

        IReadOnlyDictionary<string, InputLevelSpec>? inputLevels = null;
        if (item.TryGetProperty("inputLevels", out var levelsEl))
        {
            if (levelsEl.ValueKind != JsonValueKind.Object)
                throw new GraphException($"Поле «{id}.inputLevels» должно быть объектом.", "invalid_input_level", id);
            var map = new Dictionary<string, InputLevelSpec>(StringComparer.Ordinal);
            var portSet = new HashSet<string>(ports, StringComparer.Ordinal);
            foreach (var prop in levelsEl.EnumerateObject())
            {
                if (!portSet.Contains(prop.Name) || map.ContainsKey(prop.Name))
                    throw new GraphException($"Недопустимый или повторный порт «{id}.inputLevels.{prop.Name}».",
                        "invalid_input_level", id, prop.Name);
                var specEl = prop.Value;
                CheckFieldsWithOptional(specEl, $"{id}.inputLevels.{prop.Name}", new[] { "level" }, "keepListStructure");
                var lvlEl = specEl.GetProperty("level");
                if (lvlEl.ValueKind != JsonValueKind.Number || !lvlEl.TryGetInt32(out int lvl) || lvl is < 1 or > 3)
                    throw new GraphException($"Уровень «{id}.inputLevels.{prop.Name}.level» должен быть 1, 2 или 3.",
                        "invalid_input_level", id, prop.Name);
                bool keep = false;
                if (specEl.TryGetProperty("keepListStructure", out var keepEl))
                {
                    if (keepEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        throw new GraphException($"Флаг keepListStructure в «{id}.inputLevels.{prop.Name}» должен быть bool.",
                            "invalid_input_level", id, prop.Name);
                    keep = keepEl.GetBoolean();
                }
                map[prop.Name] = new InputLevelSpec(lvl, keep);
            }
            if (map.Count > 0) inputLevels = map;
        }
        return new Node(id, type, 0, inputs, Lacing: lacing, InputLevels: inputLevels, Frozen: frozen);
    }

    private static string ReadId(JsonElement element, string path)
    {
        if (element.ValueKind == JsonValueKind.String && element.GetString() is string s && IsValidId(s))
            return s;
        throw new GraphException($"Недопустимый идентификатор в «{path}».");
    }

    internal static bool IsValidId(string? s) => s is { Length: >= 1 and <= 32 }
        && s.All(c => char.IsLetterOrDigit(c) || c is '_' or '-');

    // JsonDocument accepts duplicate keys. Reject them before any value is used for drawing.
    internal static void CheckFields(JsonElement element, string path, params string[] names) =>
        CheckFieldsWithOptional(element, path, names);

    internal static void CheckFieldsWithOptional(JsonElement element, string path, string[] required, params string[] optional)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw new GraphException($"Ожидался объект «{path}».");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var reqSet = new HashSet<string>(required, StringComparer.Ordinal);
        var optSet = new HashSet<string>(optional, StringComparer.Ordinal);
        foreach (var field in element.EnumerateObject())
        {
            if (!seen.Add(field.Name) || (!reqSet.Contains(field.Name) && !optSet.Contains(field.Name)))
                throw new GraphException($"Лишнее или повторное поле «{path}.{field.Name}».");
        }
        foreach (string name in required)
            if (!seen.Contains(name))
                throw new GraphException($"Отсутствует поле «{path}.{name}».");
    }
}
