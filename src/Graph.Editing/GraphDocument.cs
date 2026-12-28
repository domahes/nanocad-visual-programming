using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Graph.Core;

namespace Graph.Editing;

/// <summary>One open document. The owner serializes edits on its application thread.</summary>
public sealed class GraphDocument
{
    public const int HistoryLimit = 100;
    private readonly List<GraphPreview> _undo = new();
    private readonly Stack<GraphPreview> _redo = new();
    private GraphPreview _current;

    private GraphDocument(GraphPreview initial) => _current = initial;

    public Guid Id { get; } = Guid.NewGuid();
    public long Revision { get; private set; }
    public IReadOnlyList<EditorNode> Nodes => _current.Nodes;
    public IReadOnlyList<string> Outputs => _current.Outputs;
    public GraphResult? Result => _current.Result;
    public IReadOnlyList<Diagnostic> Diagnostics => _current.Diagnostics;
    public Diagnostic? Error => _current.Error;
    public bool CanUndo => _undo.Count != 0;
    public bool CanRedo => _redo.Count != 0;

    public static GraphDocument Empty() => FromDraft(Array.Empty<GraphCommand>());

    public static GraphDocument FromDraft(IReadOnlyList<GraphCommand> commands) =>
        new(new Draft().Build(commands));

    public static GraphDocument Parse(string json)
    {
        var graph = GraphDefinition.Parse(json);
        // Create every node first, since a v1 file may reference later nodes.
        var commands = new List<GraphCommand>();
        foreach (var node in graph.Nodes.Values)
        {
            commands.Add(new AddNode(node.Id, node.Type, node.Value));
            if (node.Type == "Line") commands.Add(new SetOutput(node.Id, false));
        }
        foreach (var node in graph.Nodes.Values)
            foreach (var (port, source) in node.Inputs)
                commands.Add(new Connect(source, node.Id, port));
        foreach (string output in graph.Outputs)
            commands.Add(new SetOutput(output, true));
        return FromDraft(commands);
    }

    public string ToJson()
    {
        if (Error is { } e) throw new GraphException(e.Message, e.Code, e.NodeId, e.Port);
        var nodes = Nodes.Select(n => n.Type == "Number"
            ? (object)new { id = n.Id, type = n.Type, value = n.Value }
            : new { id = n.Id, type = n.Type, inputs = n.Inputs });
        return JsonSerializer.Serialize(new { version = 1, nodes, outputs = Outputs },
            new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>Validate and evaluate a proposal without changing history or document state.</summary>
    public GraphPreview Preview(GraphChangeSet changes)
    {
        if (changes == null)
            throw new GraphException("Пустой пакет изменений.", "empty_changes");
        if (changes.DocumentId != Id)
            throw new GraphException("Пакет изменений относится к другому документу.", "wrong_document");
        if (changes.BaseRevision != Revision)
            throw new GraphException("Граф уже изменён. Обновите предложение.", "stale_revision");
        if (changes.Commands is not { Count: > 0 })
            throw new GraphException("Пустой пакет изменений.", "empty_changes");
        return new Draft(_current).Build(changes.Commands);
    }

    public void Apply(GraphChangeSet changes)
    {
        var next = Preview(changes);
        if (_undo.Count == HistoryLimit) _undo.RemoveAt(0);
        _undo.Add(_current);
        _current = next;
        _redo.Clear();
        Revision++;
    }

    public void Undo()
    {
        if (!CanUndo) return;
        _redo.Push(_current);
        _current = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        Revision++;
    }

    public void Redo()
    {
        if (!CanRedo) return;
        _undo.Add(_current);
        _current = _redo.Pop();
        Revision++;
    }
}
