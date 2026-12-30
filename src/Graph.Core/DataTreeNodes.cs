using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Graph.Core;

internal static class DataTreeNodes
{
    private static PortDescriptor P(string name, string type) => new(name, type, name, name);
    private static NodeDescriptor Tree(string type, string description, string output, params PortDescriptor[] ports) =>
        new(type, type, "Data Trees", description, output, Array.AsReadOnly(ports));

    internal static readonly NodeDescriptor[] Descriptors =
    {
        Tree("TreeFromList", "Дерево из списка; вложенные списки образуют дочерние пути.", "DataTree", P("items", "Any")),
        Tree("TreeGraft", "Каждое значение становится дочерней ветвью.", "DataTree", P("tree", "DataTree")),
        Tree("TreeFlatten", "Все значения в ветвь {0} в порядке путей.", "DataTree", P("tree", "DataTree")),
        Tree("TreeSimplify", "Удалить общий префикс путей, оставив хотя бы один индекс.", "DataTree", P("tree", "DataTree")),
        Tree("TreeShiftPaths", "Положительный сдвиг убирает первые индексы, отрицательный — последние.", "DataTree", P("tree", "DataTree"), P("offset", "Number")),
        Tree("TreeFlipMatrix", "Транспонировать прямоугольные одноуровневые ветви под общим родителем.", "DataTree", P("tree", "DataTree")),
        Tree("TreeSplit", "Выделить совпадающие с префиксом ветви (matching=true), или остальные.", "DataTree", P("tree", "DataTree"), P("prefix", "String"), P("matching", "Boolean")),
        Tree("PathMapper", "Шаблон {$1;$0;7}: $n — компонент исходного пути, целое — литерал.", "DataTree", P("tree", "DataTree"), P("template", "String")),
        Tree("TreeBranch", "Значения точной ветви {0;1} в виде списка.", "List", P("tree", "DataTree"), P("path", "String")),
        Tree("TreePaths", "Канонические пути дерева как строки.", "List", P("tree", "DataTree")),
        new("SafeScriptMap", "Безопасный скрипт Map", "Скрипты",
            "Вычислить разрешённое выражение CodeBlock для каждого числа: x — значение, y — индекс; не C#/Python.", "NumberList",
            Array.AsReadOnly(new[] { P("values", "NumberList"), P("expression", "String") }))
    };

    internal static bool Contains(string type) => Descriptors.Any(d => d.Type == type);

    internal static object Calculate(string id, string type, IReadOnlyDictionary<string, object> values, CancellationToken token)
    {
        T Input<T>(string port)
        {
            if (values.TryGetValue(port, out var value) && value is T typed) return typed;
            throw new GraphException($"Вход {id}.{port} имеет неверный тип.", "type_mismatch", id, port);
        }
        DataTree TreeValue() => Input<DataTree>("tree");
        token.ThrowIfCancellationRequested();
        try
        {
            return type switch
            {
                "TreeFromList" => DataTree.FromList(values["items"]),
                "TreeGraft" => TreeValue().Graft(),
                "TreeFlatten" => TreeValue().Flatten(),
                "TreeSimplify" => TreeValue().Simplify(),
                "TreeShiftPaths" => TreeValue().ShiftPaths(IntegerOffset(Input<double>("offset"))),
                "TreeFlipMatrix" => TreeValue().FlipMatrix(),
                "TreeSplit" => TreeValue().Split(TreePath.Parse(Input<string>("prefix")), Input<bool>("matching")),
                "PathMapper" => TreeValue().MapPaths(Input<string>("template")),
                "TreeBranch" => ListEngine.NormalizeList(TreeValue().Branch(TreePath.Parse(Input<string>("path"))).ToList()),
                "TreePaths" => Array.AsReadOnly(TreeValue().Branches.Select(b => (object)b.Path.ToString()).ToArray()),
                "SafeScriptMap" => SafeScriptMap(values["values"], Input<string>("expression"), id, token),
                _ => throw new GraphException($"Неизвестный узел {type}.", "unknown_type", id)
            };
        }
        catch (GraphException ex) when (ex.NodeId == null) { throw new GraphException(ex.Message, ex.Code, id, ex.Port); }
    }

    private static int IntegerOffset(double value) =>
        double.IsFinite(value) && value == Math.Truncate(value) && Math.Abs(value) <= TreePath.MaxDepth
            ? (int)value : throw new GraphException("Сдвиг пути — целое число от -16 до 16.", "invalid_tree_path");

    internal const int MaxScriptItems = 128;
    private static IReadOnlyList<double> SafeScriptMap(object values, string expression, string nodeId, CancellationToken token)
    {
        if (!ListEngine.TryAsTypedList<double>(values, out var numbers))
            throw new GraphException("Скрипт ожидает список чисел.", "type_mismatch", nodeId, "values");
        if (numbers.Count > MaxScriptItems)
            throw new GraphException($"Скрипт ограничен {MaxScriptItems} вычислениями.", "script_limit", nodeId);
        // An empty input performs no evaluation. Every actual element is checked by the bounded DSL.
        if (expression.Length == 0 || expression.Length > CodeBlockEngine.MaxExpressionLength)
            throw new GraphException("Недопустимая длина выражения.", "code_block_limit", nodeId, "expression");
        var result = new double[numbers.Count];
        for (int i = 0; i < result.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            if (!double.IsFinite(numbers[i]) || CodeBlockEngine.Evaluate(expression, nodeId, numbers[i], i) is not double finite
                || !double.IsFinite(finite))
                throw new GraphException("Скрипт должен вернуть конечное число для каждого элемента.", "script_result_type", nodeId);
            result[i] = finite;
        }
        return Array.AsReadOnly(result);
    }
}
