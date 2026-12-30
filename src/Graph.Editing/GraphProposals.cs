using System;
using System.Collections.Generic;
using System.Linq;
using Graph.Core;

namespace Graph.Editing;

public sealed record GeometryCount(int Lines, int Circles, int Arcs, int Polylines, int Solids3D = 0, int Lines3D = 0,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] int Recipes = 0,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] int Meshes = 0,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] int OtherGeometry = 0)
{
    public int Total => Lines + Circles + Arcs + Polylines + Solids3D + Lines3D + Recipes + Meshes + OtherGeometry;
}

public sealed record GeometryDiff(
    GeometryCount Before,
    GeometryCount After,
    BoundsDto? BoundsBefore,
    BoundsDto? BoundsAfter,
    double? TotalLengthBefore,
    double? TotalLengthAfter);

public sealed record GraphComparison(GraphDiff Diff, GeometryDiff Geometry);

public sealed record PendingWorkspaceProposal(
    Guid ProposalId,
    long BaseRevision,
    string Description,
    GraphChangeSet ChangeSet,
    GraphPreview Preview,
    GraphDiff Diff,
    GeometryDiff Geometry);

public static class GraphDiffBuilder
{
    public static GraphComparison Compare(
        IReadOnlyList<EditorNode> beforeNodes,
        IReadOnlyList<string> beforeOutputs,
        GraphResult? beforeResult,
        IReadOnlyList<EditorNode> afterNodes,
        IReadOnlyList<string> afterOutputs,
        GraphResult? afterResult)
    {
        var diff = ComputeStructural(beforeNodes, beforeOutputs, afterNodes, afterOutputs);
        var geom = ComputeGeometry(beforeResult, afterResult);
        return new GraphComparison(diff, geom);
    }

    public static GraphDiff ComputeStructural(
        IReadOnlyList<EditorNode> beforeNodes,
        IReadOnlyList<string> beforeOutputs,
        IReadOnlyList<EditorNode> afterNodes,
        IReadOnlyList<string> afterOutputs)
    {
        var beforeMap = beforeNodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
        var afterMap = afterNodes.ToDictionary(n => n.Id, StringComparer.Ordinal);

        var addedNodes = afterMap.Keys.Where(id => !beforeMap.ContainsKey(id)).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        var removedNodes = beforeMap.Keys.Where(id => !afterMap.ContainsKey(id)).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        var modifiedNodes = afterMap.Keys.Where(id =>
            beforeMap.TryGetValue(id, out var b) &&
            (b.Type != afterMap[id].Type ||
             b.Value != afterMap[id].Value ||
             b.BoolValue != afterMap[id].BoolValue ||
             b.StringValue != afterMap[id].StringValue ||
             b.Manual != afterMap[id].Manual ||
             b.Lacing != afterMap[id].Lacing ||
             b.Frozen != afterMap[id].Frozen ||
             !LevelsEqual(b.InputLevels, afterMap[id].InputLevels)))
            .OrderBy(x => x, StringComparer.Ordinal).ToArray();

        static bool LevelsEqual(IReadOnlyDictionary<string, InputLevelSpec>? a, IReadOnlyDictionary<string, InputLevelSpec>? b)
        {
            if ((a?.Count ?? 0) != (b?.Count ?? 0)) return false;
            return a == null || a.All(kv => b != null && b.TryGetValue(kv.Key,out var other) && other == kv.Value);
        }

        static HashSet<string> LinksOf(IReadOnlyList<EditorNode> list) =>
            list.SelectMany(n => n.Inputs.Select(kv => $"{kv.Value}->{n.Id}.{kv.Key}"))
                .ToHashSet(StringComparer.Ordinal);

        var beforeLinks = LinksOf(beforeNodes);
        var afterLinks = LinksOf(afterNodes);
        var addedLinks = afterLinks.Except(beforeLinks).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        var removedLinks = beforeLinks.Except(afterLinks).OrderBy(x => x, StringComparer.Ordinal).ToArray();

        var beforeOut = beforeOutputs.ToHashSet(StringComparer.Ordinal);
        var afterOut = afterOutputs.ToHashSet(StringComparer.Ordinal);
        return new GraphDiff(
            addedNodes, removedNodes, modifiedNodes,
            addedLinks, removedLinks,
            afterOut.Except(beforeOut).OrderBy(x => x, StringComparer.Ordinal).ToArray(),
            beforeOut.Except(afterOut).OrderBy(x => x, StringComparer.Ordinal).ToArray());
    }

    public static GeometryDiff ComputeGeometry(GraphResult? before, GraphResult? after)
    {
        static GeometryCount CountOf(GraphResult? r) => r == null
            ? new GeometryCount(0, 0, 0, 0)
            : new GeometryCount(
                r.Lines.Count, r.Circles.Count, r.Arcs.Count, r.Polylines.Count,
                r.Boxes3D.Count + r.Extrusions3D.Count + r.Solids3D.Count,
                r.Lines3D.Count + r.Polylines3D.Count + r.Arcs3D.Count, r.GeometryRecipes.Count,r.GeometryMeshes.Count,
                r.Splines.Count+r.Texts.Count+r.Dimensions.Count+r.Hatches.Count+r.Blocks.Count);

        static BoundsDto? BoundsOf(GraphResult? r) => r == null
            ? null
            : GraphApplication.ComputeBounds(
                r.Lines.Select(GraphApplication.ToDto).ToArray(),
                r.Circles.Select(c => new CircleDto(c.Id, new PointDto(c.Center.X, c.Center.Y), c.Radius)).ToArray(),
                r.Arcs.Select(a => new ArcDto(a.Id, new PointDto(a.Center.X, a.Center.Y), a.Radius, a.StartAngleDeg, a.EndAngleDeg)).ToArray(),
                r.Polylines.Select(p => new PolylineDto(p.Id, p.Points.Select(pt => new PointDto(pt.X, pt.Y)).ToArray(), p.Closed)).ToArray());

        static double? LengthOf(GraphResult? r)
        {
            if (r == null) return null;
            double sum = 0;
            foreach (var s in r.Lines) sum += GeometryOps.Length(s);
            foreach (var c in r.Circles) sum += GeometryOps.Length(c);
            foreach (var a in r.Arcs) sum += GeometryOps.Length(a);
            foreach (var p in r.Polylines) sum += GeometryOps.Length(p);
            return double.IsFinite(sum) ? sum : null;
        }

        return new GeometryDiff(
            CountOf(before),
            CountOf(after),
            BoundsOf(before),
            BoundsOf(after),
            LengthOf(before),
            LengthOf(after));
    }

    /// <summary>Builds a single atomic command list replacing current graph content with a valid JSON v1 graph.</summary>
    public static IReadOnlyList<GraphCommand> BuildReplaceGraphCommands(GraphDocument current, string targetJson)
    {
        var target = GraphDefinition.Parse(targetJson);
        var commands = new List<GraphCommand>();
        foreach (var existing in current.Nodes)
            commands.Add(new RemoveNode(existing.Id));
        foreach (var node in target.Nodes.Values)
        {
            commands.Add(new AddNode(node.Id, node.Type, node.Value, node.BoolValue, node.StringValue, node.Manual));
            if (node.Lacing != LacingMode.Auto) commands.Add(new SetLacing(node.Id, node.Lacing));
            if (node.InputLevels != null)
                foreach (var (port,spec) in node.InputLevels) commands.Add(new SetInputLevel(node.Id,port,spec));
            if (node.Frozen) commands.Add(new SetFrozen(node.Id,true));
            if (NodeCatalog.IsOutputType(node.Type))
                commands.Add(new SetOutput(node.Id, false));
        }
        foreach (var node in target.Nodes.Values)
            foreach (var (port, source) in node.Inputs)
                commands.Add(new Connect(source, node.Id, port));
        foreach (string output in target.Outputs)
            commands.Add(new SetOutput(output, true));
        return commands.AsReadOnly();
    }
}
