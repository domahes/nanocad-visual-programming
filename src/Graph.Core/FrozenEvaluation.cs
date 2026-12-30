using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Graph.Core;

/// <summary>Pure structural cone computation. No node evaluator is called for this pass.
/// A freeze cannot hide a malformed reference or structural cycle.</summary>
internal static class FrozenEvaluation
{
    public static IReadOnlySet<string> ComputeStopped(GraphDefinition graph, HashSet<string> frozen, CancellationToken token)
    {
        if (frozen.Count == 0) return frozen;
        var reverse = graph.Nodes.Keys.ToDictionary(id => id, _ => new List<string>(), StringComparer.Ordinal);
        var indegree = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var node in graph.Nodes.Values)
        {
            token.ThrowIfCancellationRequested();
            indegree[node.Id] = node.Inputs.Count;
            foreach (var (port, source) in node.Inputs)
            {
                if (!reverse.TryGetValue(source, out var consumers))
                    throw new GraphException($"Вход «{node.Id}.{port}» ссылается на отсутствующий узел «{source}».",
                        "missing_source", node.Id, port);
                consumers.Add(node.Id);
            }
        }
        // Validate all graph components without evaluating them (including frozen branches).
        var ready = new Queue<string>(indegree.Where(pair => pair.Value == 0).Select(pair => pair.Key));
        int visited = 0;
        while (ready.Count != 0)
        {
            token.ThrowIfCancellationRequested();
            string id = ready.Dequeue();
            visited++;
            foreach (string consumer in reverse[id])
                if (--indegree[consumer] == 0) ready.Enqueue(consumer);
        }
        if (visited != graph.Nodes.Count)
        {
            string cycle = indegree.First(pair => pair.Value > 0).Key;
            throw new GraphException($"Цикл через узел «{cycle}».", "cycle", cycle);
        }

        var stopped = new HashSet<string>(frozen, StringComparer.Ordinal);
        var pending = new Queue<string>(frozen);
        while (pending.Count != 0)
        {
            token.ThrowIfCancellationRequested();
            foreach (var downstream in reverse[pending.Dequeue()])
                if (stopped.Add(downstream)) pending.Enqueue(downstream);
        }
        return stopped;
    }
}
