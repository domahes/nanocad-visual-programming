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
    string StringValue = "");

internal sealed record GraphDefinition(Dictionary<string, Node> Nodes, List<string> Outputs)
{
    internal const int MaxNodes = 256;

    public static GraphDefinition Parse(string json)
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
            var node = ReadNode(item, nodes.Count);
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
            if (!nodes.TryGetValue(id, out var node) || !NodeCatalog.IsOutputType(node.Type))
                throw new GraphException($"Выход «{id}» должен ссылаться на геометрический узел (Line, Circle, Arc, Polyline или GeometryList).");
            if (outputs.Contains(id))
                throw new GraphException($"Повторный выход «{id}».");
            outputs.Add(id);
        }
        return new GraphDefinition(nodes, outputs);
    }

    private static Node ReadNode(JsonElement item, int index)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("id", out var key))
            throw new GraphException($"nodes[{index}] должен быть объектом с полем id.");
        string id = ReadId(key, $"nodes[{index}].id");
        if (!item.TryGetProperty("type", out var kind) || kind.ValueKind != JsonValueKind.String)
            throw new GraphException($"Узел «{id}» требует строковое поле type.");
        string type = kind.GetString()!;
        var inputs = new Dictionary<string, string>();
        if (type == "Number")
        {
            CheckFields(item, id, "id", "type", "value");
            var value = item.GetProperty("value");
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out double d) || !double.IsFinite(d))
                throw new GraphException($"Узел «{id}» требует конечное число в value.");
            return new Node(id, type, d, inputs);
        }
        if (type == "Boolean")
        {
            CheckFields(item, id, "id", "type", "value");
            var value = item.GetProperty("value");
            if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new GraphException($"Узел «{id}» требует логическое значение в value.");
            return new Node(id, type, 0, inputs, BoolValue: value.GetBoolean());
        }
        if (type == "String")
        {
            CheckFields(item, id, "id", "type", "value");
            var value = item.GetProperty("value");
            if (value.ValueKind != JsonValueKind.String)
                throw new GraphException($"Узел «{id}» требует строковое значение в value.");
            return new Node(id, type, 0, inputs, StringValue: value.GetString()!);
        }

        if (!NodeCatalog.Types.Contains(type))
            throw new GraphException($"Узел «{id}» имеет неизвестный тип «{type}».", "unknown_type", id);
        var ports = NodeCatalog.Ports(type);
        CheckFields(item, id, "id", "type", "inputs");
        var links = item.GetProperty("inputs");
        CheckFields(links, $"{id}.inputs", ports.ToArray());
        foreach (string port in ports)
            inputs.Add(port, ReadId(links.GetProperty(port), $"{id}.{port}"));
        return new Node(id, type, 0, inputs);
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
    private static void CheckFields(JsonElement element, string path, params string[] names)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw new GraphException($"Ожидался объект «{path}».");
        var missing = new HashSet<string>(names);
        foreach (var field in element.EnumerateObject())
            if (!missing.Remove(field.Name))
                throw new GraphException($"Лишнее или повторное поле «{path}.{field.Name}».");
        if (missing.Count > 0)
            throw new GraphException($"Отсутствует поле «{path}.{missing.First()}».");
    }
}
