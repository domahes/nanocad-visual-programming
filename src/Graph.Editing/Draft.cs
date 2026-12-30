using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using Graph.Core;

namespace Graph.Editing;

// One private working copy per command batch. Only touched nodes get new input maps.
internal sealed class Draft
{
    private static readonly IReadOnlyDictionary<string, string> NoInputs =
        new ReadOnlyDictionary<string, string>(new Dictionary<string, string>());
    private Dictionary<string, EditorNode> _nodes;
    private readonly List<string> _outputs;

    public Draft(GraphPreview? start = null)
    {
        _nodes = start?.Nodes.ToDictionary(n => n.Id) ?? new();
        _outputs = start?.Outputs.ToList() ?? new();
    }

    public GraphPreview Build(
        IReadOnlyList<GraphCommand> commands,
        bool evaluate = true,
        GraphEvaluationCache? cache = null,
        CancellationToken cancellationToken = default,
        CadContextSnapshot? cadContext = null,
        IReadOnlyDictionary<string, EvaluatedNode>? previousTrace = null,
        bool useIncrementalDirtyCone = false)
    {
        var touched = new HashSet<string>(StringComparer.Ordinal);
        bool disableIncremental = false;
        foreach (var command in commands)
        {
            switch (command)
            {
                case AddNode a: touched.Add(a.Id); break;
                case SetNumber sn: touched.Add(sn.Id); break;
                case SetBoolean sb: touched.Add(sb.Id); break;
                case SetString ss: touched.Add(ss.Id); break;
                case SetManualSettings sm: touched.Add(sm.Id); break;
                case SetFrozen sf: touched.Add(sf.Id); break;
                case SetLacing sl: touched.Add(sl.Id); break;
                case SetInputLevel sil: touched.Add(sil.Id); break;
                case Connect c: touched.Add(c.Target); break;
                case Disconnect d: touched.Add(d.Target); break;
                case RenameNode or RemoveNode or SetOutput:
                    disableIncremental = true;
                    break;
            }
            Execute(command);
        }

        var nodes = _nodes.Values.ToList().AsReadOnly();
        var outputs = _outputs.AsReadOnly();
        var diagnostics = CollectStructuralDiagnostics(nodes, outputs);
        if (diagnostics.Count > 0)
            return new(nodes, outputs, null, diagnostics.AsReadOnly(), IsStale: false, Watch: null);
        if (!evaluate)
            return new(nodes, outputs, null, Array.Empty<Diagnostic>(), IsStale: true, Watch: null);

        IReadOnlySet<string>? dirtyCone = null;
        if (useIncrementalDirtyCone && !disableIncremental && previousTrace != null && previousTrace.Count > 0 && touched.Count > 0)
            dirtyCone = ComputeDirtyCone(nodes, touched);

        return EvaluateNodes(nodes, outputs, cache, cancellationToken, cadContext,
            dirtyCone != null ? previousTrace : null, dirtyCone);
    }

    internal static IReadOnlySet<string> ComputeDirtyCone(IReadOnlyList<EditorNode> nodes, IReadOnlySet<string> seeds)
    {
        var reverse = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var n in nodes)
        {
            foreach (string src in n.Inputs.Values)
            {
                if (!reverse.TryGetValue(src, out var list))
                {
                    list = new List<string>();
                    reverse[src] = list;
                }
                list.Add(n.Id);
            }
        }
        var dirty = new HashSet<string>(seeds, StringComparer.Ordinal);
        var queue = new Queue<string>(seeds);
        while (queue.Count > 0)
        {
            string cur = queue.Dequeue();
            if (!reverse.TryGetValue(cur, out var deps)) continue;
            foreach (string dep in deps)
                if (dirty.Add(dep)) queue.Enqueue(dep);
        }
        return dirty;
    }

    internal static GraphPreview EvaluateNodes(
        IReadOnlyList<EditorNode> nodes,
        IReadOnlyList<string> outputs,
        GraphEvaluationCache? cache = null,
        CancellationToken cancellationToken = default,
        CadContextSnapshot? cadContext = null,
        IReadOnlyDictionary<string, EvaluatedNode>? previousTrace = null,
        IReadOnlySet<string>? dirtyNodes = null)
    {
        var diagnostics = CollectStructuralDiagnostics(nodes, outputs);
        if (diagnostics.Count > 0)
            return new(nodes, outputs, null, diagnostics.AsReadOnly(), IsStale: false, Watch: null);

        var model = nodes.ToDictionary(n => n.Id, n => new Node(n.Id, n.Type, n.Value, n.Inputs, n.BoolValue, n.StringValue, n.Manual, n.Lacing, n.InputLevels, n.Frozen));
        var trace = new Dictionary<string, EvaluatedNode>(StringComparer.Ordinal);
        try
        {
            var result = GraphEngine.Evaluate(new GraphDefinition(model, outputs.ToList()), cache, cancellationToken, trace, onProgress: null, cadContext, previousTrace, dirtyNodes);
            return new(nodes, outputs, result, Array.Empty<Diagnostic>(), IsStale: false,
                Watch: new ReadOnlyDictionary<string, EvaluatedNode>(trace));
        }
        catch (GraphException e)
        {
            // Numerical errors are editable. No geometry escapes from a failed evaluation,
            // while already-evaluated upstream nodes remain inspectable in Watch.
            return new(nodes, outputs, null,
                Array.AsReadOnly(new[] { new Diagnostic(e.Code, e.Message, e.NodeId, e.Port) }),
                IsStale: false,
                Watch: new ReadOnlyDictionary<string, EvaluatedNode>(trace));
        }
    }

    private static List<Diagnostic> CollectStructuralDiagnostics(
        IReadOnlyList<EditorNode> nodes,
        IReadOnlyList<string> outputs)
    {
        var diagnostics = new List<Diagnostic>();
        foreach (var node in nodes)
        {
            foreach (string port in NodeCatalog.Ports(node.Type))
                if (!node.Inputs.ContainsKey(port))
                    diagnostics.Add(new Diagnostic("missing_input",
                        $"Подключите вход «{node.Id}.{port}».", node.Id, port));
        }
        if (outputs.Count == 0)
            diagnostics.Add(new Diagnostic("no_output", "Включите в результат хотя бы один геометрический узел."));
        return diagnostics;
    }

    private void Execute(GraphCommand command)
    {
        switch (command)
        {
            case AddNode add:
                if (!GraphDefinition.IsValidId(add.Id))
                    throw new GraphException("Недопустимый идентификатор узла.", "invalid_id", add.Id);
                if (_nodes.Count == GraphDefinition.MaxNodes)
                    throw new GraphException($"Достигнут предел в {GraphDefinition.MaxNodes} узлов.", "node_limit");
                if (!NodeCatalog.Types.Contains(add.Type))
                    throw new GraphException($"Неизвестный тип «{add.Type}».", "unknown_type", add.Id);
                var desc = NodeCatalog.Describe(add.Type);
                if (!double.IsFinite(add.Value) || (!desc.HasNumericValue && add.Value != 0))
                    throw new GraphException($"Недопустимое значение узла «{add.Id}».", "invalid_value", add.Id);
                ManualNodeSettings? manual = null;
                if (ManualNodeSettings.IsManual(add.Type))
                {
                    manual = add.Manual ?? new ManualNodeSettings();
                    manual.Validate(add.Type, add.Id);
                }
                else if (add.Manual != null)
                {
                    throw new GraphException("Параметры ручного запуска недоступны этому узлу.", "invalid_manual_node", add.Id);
                }
                if (!_nodes.TryAdd(add.Id, new EditorNode(add.Id, add.Type, add.Value, NoInputs, add.BoolValue, add.StringValue ?? "", manual)))
                    throw new GraphException($"Повторный id узла «{add.Id}».", "duplicate_id", add.Id);
                if (NodeCatalog.IsOutputType(add.Type)) _outputs.Add(add.Id);
                break;

            case SetNumber set:
                var number = Get(set.Id);
                if (!NodeCatalog.Describe(number.Type).HasNumericValue || !double.IsFinite(set.Value))
                    throw new GraphException("Требуется числовой узел и конечное число.", "invalid_value", set.Id);
                _nodes[set.Id] = number with { Value = set.Value };
                break;

            case SetBoolean setBool:
                var boolNode = Get(setBool.Id);
                if (!NodeCatalog.Describe(boolNode.Type).HasBooleanValue)
                    throw new GraphException("Требуется логический узел.", "invalid_value", setBool.Id);
                _nodes[setBool.Id] = boolNode with { BoolValue = setBool.Value };
                break;

            case SetString setStr:
                var strNode = Get(setStr.Id);
                if (!NodeCatalog.Describe(strNode.Type).HasStringValue || setStr.Value == null)
                    throw new GraphException("Требуется строковый узел и строка.", "invalid_value", setStr.Id);
                _nodes[setStr.Id] = strNode with { StringValue = setStr.Value };
                break;

            case SetManualSettings setManual:
                var manualNode = Get(setManual.Id);
                if (setManual.Settings == null)
                    throw new GraphException("Требуются параметры ручного запуска.", "invalid_manual_node", setManual.Id);
                setManual.Settings.Validate(manualNode.Type, manualNode.Id);
                _nodes[setManual.Id] = manualNode with { Manual = setManual.Settings };
                break;

            case SetFrozen setFrozen:
                _nodes[setFrozen.Id] = Get(setFrozen.Id) with { Frozen = setFrozen.Frozen };
                break;

            case SetLacing setLacing:
                var lacedNode = Get(setLacing.Id);
                var lacedDesc = NodeCatalog.Describe(lacedNode.Type);
                if (lacedDesc.Inputs.Count == 0 || !Enum.IsDefined(typeof(LacingMode), setLacing.Lacing))
                    throw new GraphException($"Режим сопоставления недоступен для узла «{setLacing.Id}».", "invalid_lacing", setLacing.Id);
                _nodes[setLacing.Id] = lacedNode with { Lacing = setLacing.Lacing };
                break;

            case SetInputLevel setLevel:
                var lvlNode = Get(setLevel.Id);
                if (string.IsNullOrWhiteSpace(setLevel.Port) || !NodeCatalog.Ports(lvlNode.Type).Contains(setLevel.Port, StringComparer.Ordinal))
                    throw new GraphException($"Порт «{setLevel.Id}.{setLevel.Port}» не найден.", "invalid_input_level", setLevel.Id, setLevel.Port);
                if (setLevel.Level != null && setLevel.Level.Level is < 1 or > 3)
                    throw new GraphException($"Уровень @L{setLevel.Level.Level} должен быть от 1 до 3.", "invalid_input_level", setLevel.Id, setLevel.Port);
                var levels = lvlNode.InputLevels != null
                    ? new Dictionary<string, InputLevelSpec>(lvlNode.InputLevels, StringComparer.Ordinal)
                    : new Dictionary<string, InputLevelSpec>(StringComparer.Ordinal);
                if (setLevel.Level == null) levels.Remove(setLevel.Port);
                else levels[setLevel.Port] = setLevel.Level;
                _nodes[setLevel.Id] = lvlNode with
                {
                    InputLevels = levels.Count == 0 ? null : new ReadOnlyDictionary<string, InputLevelSpec>(levels)
                };
                break;

            case RenameNode rename:
                var existing = Get(rename.Id);
                if (!GraphDefinition.IsValidId(rename.NewId))
                    throw new GraphException("Недопустимый идентификатор узла.", "invalid_id", rename.NewId);
                if (rename.NewId == rename.Id) break;
                if (_nodes.ContainsKey(rename.NewId))
                    throw new GraphException($"Повторный id узла «{rename.NewId}».", "duplicate_id", rename.NewId);
                var rebuilt = new Dictionary<string, EditorNode>(_nodes.Count);
                foreach (var (key, value) in _nodes)
                {
                    if (key == rename.Id)
                    {
                        rebuilt.Add(rename.NewId, existing with { Id = rename.NewId });
                    }
                    else if (value.Inputs.Values.Contains(rename.Id))
                    {
                        var updatedInputs = value.Inputs.ToDictionary(
                            kv => kv.Key, kv => kv.Value == rename.Id ? rename.NewId : kv.Value);
                        rebuilt.Add(key, value with { Inputs = new ReadOnlyDictionary<string, string>(updatedInputs) });
                    }
                    else rebuilt.Add(key, value);
                }
                _nodes = rebuilt;
                for (int i = 0; i < _outputs.Count; i++)
                    if (_outputs[i] == rename.Id) _outputs[i] = rename.NewId;
                break;

            case RemoveNode remove:
                Get(remove.Id);
                _nodes.Remove(remove.Id);
                _outputs.Remove(remove.Id);
                foreach (var node in _nodes.Values.Where(n => n.Inputs.Values.Contains(remove.Id)).ToArray())
                    foreach (var (port, id) in node.Inputs)
                        if (id == remove.Id) ChangeInput(node.Id, port, null);
                break;

            case Connect link:
                var source = Get(link.Source);
                var target = Get(link.Target);
                if (!NodeCatalog.IsCompatible(NodeCatalog.OutputType(source.Type), NodeCatalog.InputType(target.Type, link.Port)))
                    throw new GraphException($"Несовместимый тип входа «{target.Id}.{link.Port}».",
                        "type_mismatch", target.Id, link.Port);
                if (DependsOn(source.Id, target.Id, new HashSet<string>()))
                    throw new GraphException($"Связь создаёт цикл через узел «{target.Id}».",
                        "cycle", target.Id, link.Port);
                ChangeInput(target.Id, link.Port, source.Id);
                break;

            case Disconnect unlink:
                if (unlink.Port == null || !Get(unlink.Target).Inputs.ContainsKey(unlink.Port))
                    throw new GraphException($"Вход «{unlink.Target}.{unlink.Port}» не подключён.",
                        "not_connected", unlink.Target, unlink.Port);
                ChangeInput(unlink.Target, unlink.Port, null);
                break;

            case SetOutput output:
                if (!NodeCatalog.IsOutputType(Get(output.Id).Type))
                    throw new GraphException("Выходом может быть только геометрический узел.", "invalid_output", output.Id);
                if (!output.Enabled) _outputs.Remove(output.Id);
                else if (!_outputs.Contains(output.Id)) _outputs.Add(output.Id);
                break;

            default:
                throw new GraphException("Неизвестная команда.", "unknown_command");
        }
    }

    private EditorNode Get(string id) => id != null && _nodes.TryGetValue(id, out var n)
        ? n : throw new GraphException($"Узел «{id}» не найден.", "missing_node", id);

    private bool DependsOn(string id, string required, HashSet<string> visited)
    {
        var stack = new Stack<string>();
        stack.Push(id);
        while (stack.Count > 0)
        {
            string current = stack.Pop();
            if (current == required) return true;
            if (!visited.Add(current)) continue;
            foreach (string source in _nodes[current].Inputs.Values)
                stack.Push(source);
        }
        return false;
    }

    private void ChangeInput(string id, string port, string? source)
    {
        var node = _nodes[id];
        var inputs = new Dictionary<string, string>(node.Inputs);
        if (source == null) inputs.Remove(port);
        else inputs[port] = source;
        _nodes[id] = node with { Inputs = new ReadOnlyDictionary<string, string>(inputs) };
    }
}
