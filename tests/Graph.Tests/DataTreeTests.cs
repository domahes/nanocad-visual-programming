using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using Graph.Core;

namespace Graph.Tests;

internal static class DataTreeTests
{
    public static void PathsAndSnapshots()
    {
        int[] sourcePath = { 0, 10 };
        object[] sourceItems = { 1d };
        var path = new TreePath(sourcePath);
        var tree = new DataTree(new[]
        {
            new TreeBranch(path, sourceItems),
            new TreeBranch(TreePath.Parse("{0;2}"), new object[] { 2d }),
            new TreeBranch(TreePath.Parse("{0;10}"), new object[] { 3d })
        });
        sourcePath[1] = 100;
        sourceItems[0] = 999d;
        Check(tree.Branches.Select(b => b.Path.ToString()).SequenceEqual(new[] { "{0;2}", "{0;10}" }));
        Check(tree.Branch(TreePath.Parse("{0;10}")).SequenceEqual(new object[] { 1d, 3d }));
        Check(tree.ItemCount == 3 && tree.Simplify().Branches[0].Path.ToString() == "{2}");
        var points = new[] { new Point2(1, 2), new Point2(3, 4) };
        var geometry = new Polyline2("P", points, false);
        var shapes = new DataTree(new[] { new TreeBranch(TreePath.Parse("{0}"), new object[] { geometry }) });
        points[0] = new Point2(0, 0);
        Check(((Polyline2)shapes.Branches[0].Items[0]).Points[0] == new Point2(1, 2));
        Reject("invalid_tree_path", () => TreePath.Parse("{-1}"));
        Reject("invalid_tree_path", () => TreePath.Parse("{0;I}"));
        Reject("invalid_tree_path", () => new TreePath(Enumerable.Repeat(0, 17)));
        Reject("tree_limit", () => new DataTree(new[] { new TreeBranch(path, Enumerable.Repeat<object>(0d, 4097).ToArray()) }));
        Reject("tree_limit", () => new DataTree(new[] { new TreeBranch(path, new object[] { new string('a', 65536) }) }));
        Reject("invalid_tree_item", () => new DataTree(new[] { new TreeBranch(path, new object[] { new object() }) }));
    }

    public static void Transforms()
    {
        var tree = DataTree.FromList(new object[] { new double[] { 1, 2 }, new double[] { 3, 4 } });
        Check(tree.Branches.Select(b => b.Path.ToString()).SequenceEqual(new[] { "{0;0}", "{0;1}" }));
        Check(tree.Graft().Branches.Select(b => b.Path.ToString()).SequenceEqual(new[] { "{0;0;0}", "{0;0;1}", "{0;1;0}", "{0;1;1}" }));
        Check(tree.Flatten().Branch(TreePath.Parse("{0}")).SequenceEqual(new object[] { 1d, 2d, 3d, 4d }));
        Check(tree.ShiftPaths(1).Branches.Select(b => b.Path.ToString()).SequenceEqual(new[] { "{0}", "{1}" }));
        Check(tree.ShiftPaths(-1).Branch(TreePath.Parse("{0}")).SequenceEqual(new object[] { 1d, 2d, 3d, 4d }));
        Check(tree.FlipMatrix().Branch(TreePath.Parse("{0;1}")).SequenceEqual(new object[] { 2d, 4d }));
        Check(tree.MapPaths("{$1;7;$0}").Branch(TreePath.Parse("{1;7;0}")).SequenceEqual(new object[] { 3d, 4d }));
        Check(tree.MapPaths("{4}").Branch(TreePath.Parse("{4}")).SequenceEqual(new object[] { 1d, 2d, 3d, 4d }));
        Check(tree.Split(TreePath.Parse("{0;0}"), true).ItemCount == 2);
        Check(tree.Split(TreePath.Parse("{0;0}"), false).Branch(TreePath.Parse("{0;1}")).SequenceEqual(new object[] { 3d, 4d }));
        Check(DataTree.FromList(new object[] { Array.Empty<double>() }).Branches.Single().Items.Count == 0);
        Reject("tree_ragged_matrix", () => DataTree.FromList(new object[] { new double[] { 1 }, new double[] { 2, 3 } }).FlipMatrix());
        Reject("invalid_tree_path", () => tree.MapPaths("{$9}"));
        Reject("invalid_tree_path", () => tree.MapPaths("{Math.Abs($0)}"));
    }

    public static void GraphAndScript()
    {
        var json = JsonNode.Parse(System.IO.File.ReadAllText("examples/truss.json"))!;
        var nodes = json["nodes"]!.AsArray();
        void Append(string source) => nodes.Add(JsonNode.Parse(source));
        Append(@"{""id"":""treeInput"",""type"":""CodeBlock"",""value"":""[[1,2],[3,4]]""}");
        Append(@"{""id"":""tree"",""type"":""TreeFromList"",""inputs"":{""items"":""treeInput""}}");
        Append(@"{""id"":""flip"",""type"":""TreeFlipMatrix"",""inputs"":{""tree"":""tree""}}");
        Append(@"{""id"":""path"",""type"":""String"",""value"":""{0;1}""}");
        Append(@"{""id"":""branch"",""type"":""TreeBranch"",""inputs"":{""tree"":""flip"",""path"":""path""}}");
        Append(@"{""id"":""expr"",""type"":""String"",""value"":""x*x+y""}");
        Append(@"{""id"":""script"",""type"":""SafeScriptMap"",""inputs"":{""values"":""branch"",""expression"":""expr""}}");
        var cache = new GraphEvaluationCache();
        var result = GraphEngine.Evaluate(json.ToJsonString(), cache);
        var tree = result.Nodes.Single(n => n.Id == "tree");
        Check(tree.ValueType == "DataTree" && tree.Label.Contains("{0;1}"));
        Check(((IReadOnlyList<double>)result.Nodes.Single(n => n.Id == "script").Value!).SequenceEqual(new[] { 4d, 17d }));
        Check(GraphEngine.Evaluate(json.ToJsonString(), cache).Nodes.All(n => n.FromCache));
        var treeNode = nodes.Select(n => n!).Single(n => (string?)n["id"] == "tree");
        treeNode["lacing"] = "crossProduct";
        Reject("tree_lacing_forbidden", () => GraphEngine.Evaluate(json.ToJsonString()));
        treeNode.AsObject().Remove("lacing");
        var expr = nodes.Select(n => n!).Single(n => (string?)n["id"] == "expr");
        expr["value"] = "System.IO.File.ReadAllText('anything')";
        Reject("code_block_syntax", () => GraphEngine.Evaluate(json.ToJsonString()));
        Reject("code_block_limit", () => CodeBlockEngine.Evaluate(new string('-', 128) + "1"));
        Reject("code_block_limit", () => CodeBlockEngine.Evaluate(string.Join("^", Enumerable.Repeat("1", 128))));
        expr["value"] = "x";
        nodes.Select(n => n!).Single(n => (string?)n["id"] == "treeInput")["value"] = "[1..129]";
        // Existing graph shape remains valid, then directly exercise ScriptMap budget on its numeric port.
        nodes.Select(n => n!).Single(n => (string?)n["id"] == "script")["inputs"]!["values"] = "treeInput";
        // A range at top-level is guaranteed to be a flat numeric list.
        nodes.Select(n => n!).Single(n => (string?)n["id"] == "treeInput")["value"] = "1..129";
        // Remove tree-specific nodes so no unrelated missing branch error masks the script limit.
        foreach (string id in new[] { "tree", "flip", "branch" })
        {
            var node = nodes.Select(n => n!).Single(n => (string?)n["id"] == id);
            nodes.Remove(node);
        }
        Reject("script_limit", () => GraphEngine.Evaluate(json.ToJsonString()));
    }

    private static void Check(bool ok) { if (!ok) throw new Exception("Data Tree assertion failed."); }
    private static void Reject(string code, Action action)
    {
        try { action(); throw new Exception("Expected " + code); }
        catch (GraphException ex) when (ex.Code == code) { }
    }
}
