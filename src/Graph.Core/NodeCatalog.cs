using System;
using System.Collections.Generic;
using System.Linq;

namespace Graph.Core;

/// <summary>Port names and data types used by both the v1 parser and the editor.</summary>
public static class NodeCatalog
{
    private sealed record Descriptor(string Output, string Input, IReadOnlyList<string> Ports);

    private static readonly Dictionary<string, Descriptor> Entries = new(StringComparer.Ordinal)
    {
        ["Number"] = new("Number", "", Array.Empty<string>()),
        ["Add"] = new("Number", "Number", Array.AsReadOnly(new[] { "a", "b" })),
        ["Point"] = new("Point", "Number", Array.AsReadOnly(new[] { "x", "y" })),
        ["Line"] = new("Line", "Point", Array.AsReadOnly(new[] { "start", "end" }))
    };

    public static IReadOnlyList<string> Types { get; } = Array.AsReadOnly(Entries.Keys.ToArray());
    public static IReadOnlyList<string> Ports(string type) => Get(type).Ports;
    public static string OutputType(string type) => Get(type).Output;

    public static string InputType(string type, string port)
    {
        var entry = Get(type);
        if (!entry.Ports.Contains(port))
            throw new GraphException($"Нет входа «{type}.{port}».", "unknown_port", port: port);
        return entry.Input;
    }

    private static Descriptor Get(string type) =>
        type != null && Entries.TryGetValue(type, out var entry)
            ? entry : throw new GraphException($"Неизвестный тип узла «{type}».", "unknown_type");
}
