using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Windows;
using Graph.Core;
using Graph.Editing;

namespace Graph.Editor.Wpf;

// View positions belong to the editor. Moving a node never invalidates a graph revision.
internal sealed class Workspace
{
    public const double Width = 166, Height = 122, Column = 246, Row = 184;
    private sealed record Frame(Dictionary<string, Point> Positions, int Serial);
    private sealed record Step(Frame Before, Frame After, bool EditsGraph);

    private readonly List<Step> past = new();
    private readonly Stack<Step> future = new();
    private Frame frame;
    private int serial, saved;
    public GraphDocument Graph { get; }
    public IReadOnlyDictionary<string, Point> Positions => frame.Positions;
    public bool CanUndo => past.Count != 0;
    public bool CanRedo => future.Count != 0;
    public bool Dirty => frame.Serial != saved;
    public string? Source { get; private set; }
    public string? Project => Source != null && IsProject(Source) ? Source : null;
    public string Title => (Source == null ? "Новый граф" : Path.GetFileName(Source)) + (Dirty ? " *" : "");

    public Workspace(GraphDocument graph, string? source = null, Dictionary<string, Point>? positions = null)
    {
        Graph = graph;
        Source = source;
        frame = new Frame(positions ?? Arrange(graph), 0);
    }

    public GraphChangeSet Changes(params GraphCommand[] commands) => new(Graph.Id, Graph.Revision, commands);

    public void Apply(GraphChangeSet changes, Point? newPosition = null)
    {
        Graph.Apply(changes);
        var mapped = new Dictionary<string, Point>(frame.Positions);
        foreach (var command in changes.Commands)
        {
            if (command is RenameNode rename && rename.Id != rename.NewId && mapped.Remove(rename.Id, out var pos))
                mapped[rename.NewId] = pos;
        }
        var next = Graph.Nodes.ToDictionary(n => n.Id,
            n => mapped.TryGetValue(n.Id, out var p) ? p : newPosition ?? new Point());
        Record(next, true);
    }

    public void Move(string id, Point to)
    {
        if (Positions[id] == to) return;
        Record(new Dictionary<string, Point>(frame.Positions) { [id] = to }, false);
    }

    public void Rearrange()
    {
        var next = Arrange(Graph);
        if (next.Any(kv => kv.Value != Positions[kv.Key])) Record(next, false);
    }

    private void Record(Dictionary<string, Point> positions, bool editsGraph)
    {
        var next = new Frame(positions, ++serial);
        past.Add(new Step(frame, next, editsGraph));
        if (past.Count > GraphDocument.HistoryLimit) past.RemoveAt(0);
        future.Clear();
        frame = next;
    }

    public void Undo()
    {
        if (!CanUndo) return;
        var step = past[^1];
        if (step.EditsGraph) Graph.Undo();
        frame = step.Before;
        past.RemoveAt(past.Count - 1);
        future.Push(step);
    }

    public void Redo()
    {
        if (!CanRedo) return;
        var step = future.Pop();
        if (step.EditsGraph) Graph.Redo();
        frame = step.After;
        past.Add(step);
    }

    // Keep input values, arithmetic, points and segments in consecutive columns.
    private static Dictionary<string, Point> Arrange(GraphDocument graph)
    {
        var nodes = graph.Nodes.ToDictionary(n => n.Id);
        var ranks = new Dictionary<string, int>();
        int Rank(EditorNode n)
        {
            if (ranks.TryGetValue(n.Id, out int rank)) return rank;
            ranks[n.Id] = 0;
            return ranks[n.Id] = n.Inputs.Values.Select(id => Rank(nodes[id]) + 1).DefaultIfEmpty().Max();
        }
        int numeric = graph.Nodes.Where(n => n.Type is "Number" or "Add").Select(Rank).DefaultIfEmpty(-1).Max();
        int points = numeric + 1;
        foreach (var n in graph.Nodes)
            ranks[n.Id] = n.Type switch { "Point" => points, "Line" => points + 1, _ => Rank(n) };

        var result = new Dictionary<string, Point>();
        foreach (var col in graph.Nodes.GroupBy(n => ranks[n.Id]).OrderBy(g => g.Key))
        {
            double y = -(col.Count() - 1) * Row / 2;
            foreach (var n in col.OrderBy(n => n.Type == "Line"
                ? n.Inputs.Values.Select(id => result[id].Y).DefaultIfEmpty().Average() : 0))
            {
                result[n.Id] = new Point(col.Key * Column, y);
                y += Row;
            }
        }
        return result;
    }

    private sealed record PlacedNode(string Id, string Type, double Value,
        IReadOnlyDictionary<string, string> Inputs, double X, double Y,
        bool BoolValue = false, string StringValue = "");
    private sealed record ProjectData(int Version, PlacedNode[] Nodes, string[] Outputs);

    private static bool IsProject(string path) =>
        string.Equals(Path.GetExtension(path), ".nvp", StringComparison.OrdinalIgnoreCase);

    public static Workspace Open(string path)
    {
        path = Path.GetFullPath(path);
        using var stream = File.OpenRead(path);
        if (stream.Length > (IsProject(path) ? 1024 : 256) * 1024)
            throw new InvalidDataException("Слишком большой файл графа.");
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true));
        string json = reader.ReadToEnd();
        if (!IsProject(path)) return new Workspace(GraphDocument.Parse(json), path);

        var data = JsonSerializer.Deserialize<ProjectData>(json);
        if (data is not { Version: 1, Nodes.Length: <= 256, Outputs.Length: <= 256 })
            throw new InvalidDataException("Ожидался проект NVP версии 1.");
        var commands = new List<GraphCommand>();
        var positions = new Dictionary<string, Point>();
        foreach (var n in data.Nodes)
        {
            if (n?.Id == null || n.Type == null || n.Inputs == null ||
                !double.IsFinite(n.X) || !double.IsFinite(n.Y) || Math.Max(Math.Abs(n.X), Math.Abs(n.Y)) > 1e7 ||
                !positions.TryAdd(n.Id, new Point(n.X, n.Y)))
                throw new InvalidDataException("Проверьте узлы и координаты проекта.");
            commands.Add(new AddNode(n.Id, n.Type, n.Value, n.BoolValue, n.StringValue ?? ""));
            if (NodeCatalog.IsOutputType(n.Type)) commands.Add(new SetOutput(n.Id, false));
        }
        foreach (var n in data.Nodes)
            foreach (var (port, source) in n.Inputs)
                commands.Add(new Connect(source, n.Id, port));

        if (data.Outputs.Distinct().Count() != data.Outputs.Length)
            throw new InvalidDataException("В проекте повторяются выходы.");
        foreach (string id in data.Outputs) commands.Add(new SetOutput(id, true));
        return new Workspace(GraphDocument.FromDraft(commands), path, positions);
    }

    public void Save(string path)
    {
        if (!IsProject(path)) throw new InvalidDataException("Используйте расширение .nvp.");
        var data = new ProjectData(1, Graph.Nodes.Select(n => new PlacedNode(n.Id, n.Type, n.Value,
            n.Inputs, Positions[n.Id].X, Positions[n.Id].Y, n.BoolValue, n.StringValue)).ToArray(), Graph.Outputs.ToArray());
        Write(path, JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }));
        Source = Path.GetFullPath(path);
        saved = frame.Serial;
    }

    public void Export(string path)
    {
        if (!path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Используйте расширение .json.");
        Write(path, Graph.ToJson());
    }

    private static void Write(string path, string text)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, text);
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
