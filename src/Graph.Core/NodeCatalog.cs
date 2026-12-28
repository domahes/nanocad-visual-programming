using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Graph.Core;

public sealed record PortDescriptor(string Name, string Type, string DisplayName, string Description);

public sealed record NodeDescriptor(
    string Type,
    string DisplayName,
    string Category,
    string Description,
    string OutputType,
    IReadOnlyList<PortDescriptor> Inputs,
    bool HasNumericValue = false,
    bool IsOutputCandidate = false,
    IReadOnlyList<string>? Constraints = null)
{
    public IReadOnlyList<string> Constraints { get; init; } = Constraints ?? Array.Empty<string>();
}

/// <summary>Machine-readable catalog of node types, per-port data types, and metadata used by the parser, editor, and MCP.</summary>
public static class NodeCatalog
{
    private static readonly NodeDescriptor[] Descriptors =
    {
        new(
            Type: "Number",
            DisplayName: "Число",
            Category: "Ввод",
            Description: "Конечное вещественное число.",
            OutputType: "Number",
            Inputs: Array.Empty<PortDescriptor>(),
            HasNumericValue: true,
            Constraints: Array.AsReadOnly(new[] { "Конечное число (не NaN и не Infinity)" })),
        new(
            Type: "Add",
            DisplayName: "Сложение",
            Category: "Математика",
            Description: "Сумма двух чисел.",
            OutputType: "Number",
            Inputs: Array.AsReadOnly(new[]
            {
                new PortDescriptor("a", "Number", "a", "Первое слагаемое"),
                new PortDescriptor("b", "Number", "b", "Второе слагаемое")
            }),
            Constraints: Array.AsReadOnly(new[] { "Результат должен быть конечным числом" })),
        new(
            Type: "Point",
            DisplayName: "Точка",
            Category: "Геометрия",
            Description: "Точка на плоскости XY.",
            OutputType: "Point",
            Inputs: Array.AsReadOnly(new[]
            {
                new PortDescriptor("x", "Number", "x", "Координата X"),
                new PortDescriptor("y", "Number", "y", "Координата Y")
            })),
        new(
            Type: "Line",
            DisplayName: "Отрезок",
            Category: "Геометрия",
            Description: "Отрезок между двумя различными точками.",
            OutputType: "Line",
            Inputs: Array.AsReadOnly(new[]
            {
                new PortDescriptor("start", "Point", "start", "Начальная точка"),
                new PortDescriptor("end", "Point", "end", "Конечная точка")
            }),
            IsOutputCandidate: true,
            Constraints: Array.AsReadOnly(new[] { "Точки start и end не должны совпадать" }))
    };

    private static readonly Dictionary<string, NodeDescriptor> Entries =
        Descriptors.ToDictionary(d => d.Type, StringComparer.Ordinal);

    private static readonly Dictionary<string, IReadOnlyList<string>> PortNames =
        Descriptors.ToDictionary(d => d.Type, d => (IReadOnlyList<string>)Array.AsReadOnly(d.Inputs.Select(p => p.Name).ToArray()), StringComparer.Ordinal);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static IReadOnlyList<NodeDescriptor> All { get; } = Array.AsReadOnly(Descriptors);
    public static IReadOnlyList<string> Types { get; } = Array.AsReadOnly(Descriptors.Select(d => d.Type).ToArray());

    public static NodeDescriptor Describe(string type) =>
        TryDescribe(type, out var entry)
            ? entry! : throw new GraphException($"Неизвестный тип узла «{type}».", "unknown_type");

    public static bool TryDescribe(string? type, out NodeDescriptor? descriptor)
    {
        if (type != null && Entries.TryGetValue(type, out var entry))
        {
            descriptor = entry;
            return true;
        }
        descriptor = null;
        return false;
    }

    public static IReadOnlyList<NodeDescriptor> Search(string? query = null, string? category = null)
    {
        string term = query?.Trim() ?? "";
        string cat = category?.Trim() ?? "";
        return Descriptors.Where(d =>
            (cat.Length == 0 || string.Equals(d.Category, cat, StringComparison.OrdinalIgnoreCase)) &&
            (term.Length == 0 ||
                d.Type.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                d.DisplayName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                d.Category.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                d.Description.Contains(term, StringComparison.OrdinalIgnoreCase)))
            .ToList()
            .AsReadOnly();
    }

    public static string ToJson() =>
        JsonSerializer.Serialize(new { schemaVersion = 1, nodes = All }, JsonOptions);

    public static IReadOnlyList<string> Ports(string type) => PortNames[Describe(type).Type];
    public static string OutputType(string type) => Describe(type).OutputType;

    public static string InputType(string type, string port)
    {
        var entry = Describe(type);
        var match = entry.Inputs.FirstOrDefault(p => p.Name == port);
        if (match == null)
            throw new GraphException($"Нет входа «{type}.{port}».", "unknown_port", port: port);
        return match.Type;
    }
}
