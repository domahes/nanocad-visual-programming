using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Graph.Core;

namespace Graph.Editing;

/// <summary>One open document. The owner serializes edits on its application thread.</summary>
public sealed class GraphDocument
{
    public const int HistoryLimit = 100;
    private static readonly IReadOnlyDictionary<string, EvaluatedNode> EmptyWatch =
        new ReadOnlyDictionary<string, EvaluatedNode>(new Dictionary<string, EvaluatedNode>());
    private readonly GraphEvaluationCache _cache = new();
    private readonly List<GraphPreview> _undo = new();
    private readonly Stack<GraphPreview> _redo = new();
    private GraphPreview _current;
    private CadContextSnapshot? _cadContext;

    private GraphDocument(GraphPreview initial) => _current = initial;

    public Guid Id { get; } = Guid.NewGuid();
    public long Revision { get; private set; }
    public ExecutionMode Mode { get; private set; } = ExecutionMode.Auto;
    public CadContextSnapshot? CadContext => _cadContext;
    public bool IsEvaluationStale => _current.IsStale;
    public IReadOnlyDictionary<string, EvaluatedNode> Watch => _current.Watch ?? EmptyWatch;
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
            commands.Add(new AddNode(node.Id, node.Type, node.Value, node.BoolValue, node.StringValue, node.Manual));
            if (node.Frozen) commands.Add(new SetFrozen(node.Id, true));
            if (node.Lacing != LacingMode.Auto) commands.Add(new SetLacing(node.Id, node.Lacing));
            if (node.InputLevels != null)
                foreach (var (port, spec) in node.InputLevels)
                    commands.Add(new SetInputLevel(node.Id, port, spec));
            if (NodeCatalog.IsOutputType(node.Type)) commands.Add(new SetOutput(node.Id, false));
        }
        foreach (var node in graph.Nodes.Values)
            foreach (var (port, source) in node.Inputs)
                commands.Add(new Connect(source, node.Id, port));
        foreach (string output in graph.Outputs)
            commands.Add(new SetOutput(output, true));
        return FromDraft(commands);
    }

    public void SetExecutionMode(ExecutionMode mode, CancellationToken cancellationToken = default)
    {
        Mode = mode;
        if (mode == ExecutionMode.Auto && IsEvaluationStale)
            Evaluate(cancellationToken);
    }

    public void SetCadContext(CadContextSnapshot? context, bool reevaluate = true, CancellationToken cancellationToken = default)
    {
        _cadContext = context;
        if (reevaluate && Mode == ExecutionMode.Auto)
            Evaluate(cancellationToken);
    }

    public void Evaluate(CancellationToken cancellationToken = default)
    {
        _current = Draft.EvaluateNodes(_current.Nodes, _current.Outputs, _cache, cancellationToken, _cadContext);
    }

    public string ToJson()
    {
        var check = IsEvaluationStale
            ? Draft.EvaluateNodes(_current.Nodes, _current.Outputs, _cache, CancellationToken.None, _cadContext)
            : _current;
        if (check.Error is { } e) throw new GraphException(e.Message, e.Code, e.NodeId, e.Port);
        return Serialize(check);
    }

    // The migrator has already checked the v1 structure. Keep editable values even
    // when a runtime error (e.g. an unfixed zero length) prevents normal export.
    internal string NormalizeJson() => Serialize(_current);

    internal static string Serialize(GraphPreview preview)
    {
        var nodes = preview.Nodes.Select(n =>
        {
            var desc = NodeCatalog.Describe(n.Type);
            if (desc.HasNumericValue) return n.Frozen ? (object)new { id = n.Id, type = n.Type, value = n.Value, frozen = true } : new { id = n.Id, type = n.Type, value = n.Value };
            if (desc.HasBooleanValue) return n.Frozen ? (object)new { id = n.Id, type = n.Type, value = n.BoolValue, frozen = true } : new { id = n.Id, type = n.Type, value = n.BoolValue };
            if (desc.HasStringValue) return n.Frozen ? (object)new { id = n.Id, type = n.Type, value = n.StringValue, frozen = true } : new { id = n.Id, type = n.Type, value = n.StringValue };
            if (ManualNodeSettings.IsManual(n.Type)) return n.Frozen ? (object)new { id = n.Id, type = n.Type, manual = n.Manual ?? new ManualNodeSettings(), frozen = true } : new { id = n.Id, type = n.Type, manual = n.Manual ?? new ManualNodeSettings() };
            if (!n.Frozen && n.Lacing == LacingMode.Auto && (n.InputLevels == null || n.InputLevels.Count == 0))
                return new { id = n.Id, type = n.Type, inputs = n.Inputs };
            var obj = new Dictionary<string, object>
            {
                ["id"] = n.Id,
                ["type"] = n.Type,
                ["inputs"] = n.Inputs
            };
            if (n.Frozen) obj["frozen"] = true;
            if (n.Lacing != LacingMode.Auto)
                obj["lacing"] = LacingCodec.Format(n.Lacing);
            if (n.InputLevels is { Count: > 0 } lvls)
            {
                var serializedLevels = new Dictionary<string, object>(StringComparer.Ordinal);
                foreach (var (port, spec) in lvls.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                {
                    if (spec.KeepListStructure)
                        serializedLevels[port] = new { level = spec.Level, keepListStructure = true };
                    else
                        serializedLevels[port] = new { level = spec.Level };
                }
                obj["inputLevels"] = serializedLevels;
            }
            return obj;
        });
        var json = JsonSerializer.Serialize(new { version = 1, nodes, outputs = preview.Outputs },
            new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        if (System.Text.Encoding.UTF8.GetByteCount(json) > GraphApplication.MaxFileBytes)
            throw new GraphException($"Экспортируемый граф больше {GraphApplication.MaxFileBytes / (1024 * 1024)} МиБ.", "file_too_large");
        return json;
    }

    /// <summary>Validate and evaluate a proposal without changing history or document state.</summary>
    public GraphPreview Preview(GraphChangeSet changes, CancellationToken cancellationToken = default)
    {
        ValidateChangeSet(changes);
        return new Draft(_current).Build(changes.Commands, evaluate: true, cache: null, cancellationToken, _cadContext);
    }

    public void Apply(GraphChangeSet changes)
    {
        ValidateChangeSet(changes);
        var next = Mode == ExecutionMode.Auto
            ? new Draft(_current).Build(changes.Commands, evaluate: true, cache: _cache, CancellationToken.None, _cadContext,
                previousTrace: _current.Watch, useIncrementalDirtyCone: true)
            : new Draft(_current).Build(changes.Commands, evaluate: false);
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
        if (Mode == ExecutionMode.Auto && _current.IsStale) Evaluate();
    }

    public void Redo()
    {
        if (!CanRedo) return;
        _undo.Add(_current);
        _current = _redo.Pop();
        Revision++;
        if (Mode == ExecutionMode.Auto && _current.IsStale) Evaluate();
    }

    private void ValidateChangeSet(GraphChangeSet changes)
    {
        if (changes == null)
            throw new GraphException("Пустой пакет изменений.", "empty_changes");
        if (changes.DocumentId != Id)
            throw new GraphException("Пакет изменений относится к другому документу.", "wrong_document");
        if (changes.BaseRevision != Revision)
            throw new GraphException("Граф уже изменён. Обновите предложение.", "stale_revision");
        if (changes.Commands is not { Count: > 0 })
            throw new GraphException("Пустой пакет изменений.", "empty_changes");
    }
}
