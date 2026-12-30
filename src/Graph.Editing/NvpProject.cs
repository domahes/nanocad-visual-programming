using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Graph.Core;

namespace Graph.Editing;

public sealed record CanvasGroup(string Id, string Title, string ColorHex, IReadOnlyList<string> NodeIds);
public sealed record CanvasNote(string Id, string Text, double X, double Y, double Width = 220);

/// <summary>Version 1 editor project, including incomplete graphs and canvas coordinates.</summary>
public sealed class NvpProject
{
    public const int MaxFileBytes = 4 * 1024 * 1024;

    private sealed record PlacedNode(string Id, string Type, double Value,
        IReadOnlyDictionary<string, string> Inputs, double X, double Y,
        bool BoolValue = false, string StringValue = "", ManualNodeSettings? Manual = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Lacing = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, InputLevelSpec>? InputLevels = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Frozen = false);

    private sealed record ProjectData(int Version, PlacedNode[] Nodes, string[] Outputs,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CanvasGroup[]? Groups = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CanvasNote[]? Notes = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? HiddenPreviewNodes = null);

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    private NvpProject(GraphDocument graph, Dictionary<string, (double X, double Y)> positions,
        IReadOnlyList<CanvasGroup>? groups = null, IReadOnlyList<CanvasNote>? notes = null,
        IReadOnlyList<string>? hiddenPreviewNodes = null)
    {
        Graph = graph;
        Positions = new ReadOnlyDictionary<string, (double X, double Y)>(positions);
        Groups = groups ?? Array.Empty<CanvasGroup>();
        Notes = notes ?? Array.Empty<CanvasNote>();
        HiddenPreviewNodes = hiddenPreviewNodes ?? Array.Empty<string>();
    }

    public GraphDocument Graph { get; }
    public IReadOnlyDictionary<string, (double X, double Y)> Positions { get; }
    public IReadOnlyList<CanvasGroup> Groups { get; }
    public IReadOnlyList<CanvasNote> Notes { get; }
    public IReadOnlyList<string> HiddenPreviewNodes { get; }

    public static NvpProject Parse(string json) => Parse(json, strict: false);

    internal static NvpProject Parse(string json, bool strict)
    {
        if (strict)
        {
            using var parsed = JsonDocument.Parse(json);
            ValidateFields(parsed.RootElement, "NVP", new[] { "Version", "Nodes", "Outputs" }, "Groups", "Notes", "HiddenPreviewNodes");
            if (parsed.RootElement.GetProperty("Nodes").ValueKind == JsonValueKind.Array)
            {
                int index = 0;
                foreach (var node in parsed.RootElement.GetProperty("Nodes").EnumerateArray())
                {
                    string path = $"Nodes[{index++}]";
                    ValidateFields(node, path, new[] { "Id", "Type", "Value", "Inputs", "X", "Y" },
                        "BoolValue", "StringValue", "Manual", "Lacing", "InputLevels", "Frozen");
                    ValidateFields(node.GetProperty("Inputs"), path + ".Inputs", Array.Empty<string>(),
                        extrasPermitted: true);
                }
            }
        }

        var data = JsonSerializer.Deserialize<ProjectData>(json, Options);
        if (data is not { Version: 1, Nodes: not null, Outputs: not null })
            throw new GraphException("Ожидался проект NVP версии 1.", "invalid_project");
        if (data.Nodes.Length > GraphEngine.MaxNodes || data.Outputs.Length > GraphEngine.MaxNodes)
            throw new GraphException($"Проект NVP допускает до {GraphEngine.MaxNodes} узлов и выходов.", "node_limit");

        var commands = new List<GraphCommand>();
        var positions = new Dictionary<string, (double X, double Y)>(StringComparer.Ordinal);
        foreach (var n in data.Nodes)
        {
            if (n?.Id == null || n.Type == null || n.Inputs == null ||
                !double.IsFinite(n.X) || !double.IsFinite(n.Y) || Math.Max(Math.Abs(n.X), Math.Abs(n.Y)) > 1e7 ||
                !positions.TryAdd(n.Id, (n.X, n.Y)))
                throw new GraphException("Проверьте идентификаторы узлов и координаты проекта.", "invalid_project", n?.Id);
            commands.Add(new AddNode(n.Id, n.Type, n.Value, n.BoolValue, n.StringValue ?? "", n.Manual));
            if (n.Frozen) commands.Add(new SetFrozen(n.Id,true));
            if (n.Lacing != null)
            {
                if (!LacingCodec.TryParse(n.Lacing, out var lacing))
                    throw new GraphException($"Недопустимый режим Lacing в узле «{n.Id}».", "invalid_lacing", n.Id);
                if (lacing != LacingMode.Auto) commands.Add(new SetLacing(n.Id, lacing));
            }
            if (n.InputLevels != null)
                foreach (var (port, spec) in n.InputLevels)
                    commands.Add(new SetInputLevel(n.Id, port, spec));
            if (NodeCatalog.IsOutputType(n.Type)) commands.Add(new SetOutput(n.Id, false));
        }
        foreach (var n in data.Nodes)
            foreach (var (port, source) in n.Inputs)
                commands.Add(new Connect(source, n.Id, port));

        if (data.Outputs.Distinct(StringComparer.Ordinal).Count() != data.Outputs.Length)
            throw new GraphException("В проекте повторяются выходы.", "invalid_project");
        foreach (string id in data.Outputs) commands.Add(new SetOutput(id, true));
        var groups = data.Groups?.Where(g => g != null && !string.IsNullOrWhiteSpace(g.Id) && g.NodeIds != null).ToArray()
            ?? Array.Empty<CanvasGroup>();
        var notes = data.Notes?.Where(n => n != null && !string.IsNullOrWhiteSpace(n.Id) && double.IsFinite(n.X) && double.IsFinite(n.Y)).ToArray()
            ?? Array.Empty<CanvasNote>();
        var hidden = data.HiddenPreviewNodes ?? Array.Empty<string>();
        if (hidden.Length > GraphEngine.MaxNodes || hidden.Any(id => id == null || !positions.ContainsKey(id)) ||
            hidden.Distinct(StringComparer.Ordinal).Count() != hidden.Length)
            throw new GraphException("Недопустимый список скрытых узлов предпросмотра.", "invalid_preview_nodes");
        return new NvpProject(GraphDocument.FromDraft(commands), positions, groups, notes, Array.AsReadOnly(hidden));
    }

    public static string Serialize(GraphDocument graph, Func<string, (double X, double Y)> position,
        IReadOnlyList<CanvasGroup>? groups = null, IReadOnlyList<CanvasNote>? notes = null,
        IEnumerable<string>? hiddenPreviewNodes = null)
    {
        var nodes = graph.Nodes.Select(n =>
        {
            var (x, y) = position(n.Id);
            return new PlacedNode(n.Id, n.Type, n.Value, n.Inputs, x, y, n.BoolValue, n.StringValue, n.Manual,
                n.Lacing == LacingMode.Auto ? null : LacingCodec.Format(n.Lacing),
                n.InputLevels is { Count: > 0 } lvls ? new Dictionary<string, InputLevelSpec>(lvls, StringComparer.Ordinal) : null, n.Frozen);
        }).ToArray();
        var groupArr = groups is { Count: > 0 } ? groups.ToArray() : null;
        var noteArr = notes is { Count: > 0 } ? notes.ToArray() : null;
        var hidden = hiddenPreviewNodes?.Where(id => graph.Nodes.Any(n => n.Id == id)).Distinct(StringComparer.Ordinal)
            .OrderBy(id => id, StringComparer.Ordinal).ToArray();
        string json = JsonSerializer.Serialize(new ProjectData(1, nodes, graph.Outputs.ToArray(), groupArr, noteArr,
            hidden is { Length: > 0 } ? hidden : null), Options);
        if (Encoding.UTF8.GetByteCount(json) > MaxFileBytes)
            throw new GraphException("Проект NVP больше 4 МиБ.", "file_too_large");
        return json;
    }

    private static void ValidateFields(JsonElement element, string path, string[] required,
        params string[] optional) => ValidateFields(element, path, required, false, optional);

    private static void ValidateFields(JsonElement element, string path, string[] required,
        bool extrasPermitted, params string[] optional)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw new GraphException($"Ожидался объект «{path}».", "invalid_project");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in element.EnumerateObject())
        {
            if (!seen.Add(field.Name))
                throw new GraphException($"Повторное поле «{path}.{field.Name}».", "duplicate_field");
            if (!extrasPermitted && !required.Contains(field.Name) && !optional.Contains(field.Name))
                throw new GraphException($"Неизвестное поле «{path}.{field.Name}».", "unknown_field");
        }
        foreach (string field in required)
            if (!seen.Contains(field))
                throw new GraphException($"Отсутствует поле «{path}.{field}».", "missing_field");
    }
}
