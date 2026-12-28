using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Graph.Core;

namespace Graph.Editing;

// One private working copy per command batch. Only touched nodes get new input maps.
internal sealed class Draft
{
    private static readonly IReadOnlyDictionary<string, string> NoInputs =
        new ReadOnlyDictionary<string, string>(new Dictionary<string, string>());
    private readonly Dictionary<string, EditorNode> _nodes;
    private readonly List<string> _outputs;

    public Draft(GraphPreview? start = null)
    {
        _nodes = start?.Nodes.ToDictionary(n => n.Id) ?? new();
        _outputs = start?.Outputs.ToList() ?? new();
    }

    public GraphPreview Build(IReadOnlyList<GraphCommand> commands)
    {
        foreach (var command in commands) Execute(command);

        var nodes = _nodes.Values.ToList().AsReadOnly();
        var outputs = _outputs.AsReadOnly();
        foreach (var node in nodes)
        {
            foreach (string port in NodeCatalog.Ports(node.Type))
                if (!node.Inputs.ContainsKey(port))
                    return new(nodes, outputs, null, new Diagnostic("missing_input",
                        $"Подключите вход «{node.Id}.{port}».", node.Id, port));
        }
        if (outputs.Count == 0)
            return new(nodes, outputs, null, new Diagnostic("no_output", "Выберите хотя бы один выход Line."));

        var model = nodes.ToDictionary(n => n.Id, n => new Node(n.Id, n.Type, n.Value, n.Inputs));
        try
        {
            var result = GraphEngine.Evaluate(new GraphDefinition(model, _outputs));
            return new(nodes, outputs, result, null);
        }
        catch (GraphException e)
        {
            // Numerical errors are editable. No geometry escapes from a failed evaluation.
            return new(nodes, outputs, null, new Diagnostic(e.Code, e.Message, e.NodeId, e.Port));
        }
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
                if (!double.IsFinite(add.Value) || (add.Type != "Number" && add.Value != 0))
                    throw new GraphException($"Недопустимое значение узла «{add.Id}».", "invalid_value", add.Id);
                if (!_nodes.TryAdd(add.Id, new EditorNode(add.Id, add.Type, add.Value, NoInputs)))
                    throw new GraphException($"Повторный id узла «{add.Id}».", "duplicate_id", add.Id);
                if (add.Type == "Line") _outputs.Add(add.Id);
                break;

            case SetNumber set:
                var number = Get(set.Id);
                if (number.Type != "Number" || !double.IsFinite(set.Value))
                    throw new GraphException("Требуется узел Number и конечное число.", "invalid_value", set.Id);
                _nodes[set.Id] = number with { Value = set.Value };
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
                if (NodeCatalog.InputType(target.Type, link.Port) != NodeCatalog.OutputType(source.Type))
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
                if (Get(output.Id).Type != "Line")
                    throw new GraphException("Выходом может быть только Line.", "invalid_output", output.Id);
                if (!output.Enabled) _outputs.Remove(output.Id);
                else if (!_outputs.Contains(output.Id)) _outputs.Add(output.Id);
                break;

            default:
                throw new GraphException("Неизвестная команда.", "unknown_command");
        }
    }

    private EditorNode Get(string id) => id != null && _nodes.TryGetValue(id, out var n)
        ? n : throw new GraphException($"Узел «{id}» не найден.", "missing_node", id);

    private bool DependsOn(string id, string required, HashSet<string> visited) =>
        id == required || (visited.Add(id) && _nodes[id].Inputs.Values.Any(x => DependsOn(x, required, visited)));

    private void ChangeInput(string id, string port, string? source)
    {
        var node = _nodes[id];
        var inputs = new Dictionary<string, string>(node.Inputs);
        if (source == null) inputs.Remove(port);
        else inputs[port] = source;
        _nodes[id] = node with { Inputs = new ReadOnlyDictionary<string, string>(inputs) };
    }
}
