using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Graph.Core;
using Graph.NanoCad;
namespace Graph.Tests;

internal static class FreezeTests
{
    public static void OmittedBranches()
    {
        var json = JsonNode.Parse(File.ReadAllText("examples/truss.json"))!;
        var nodes = json["nodes"]!.AsArray();
        var output = nodes.Single(n => (string?)n!["id"] == "base")!;
        output["frozen"] = true;
        nodes.Add(JsonNode.Parse(@"{""id"":""bad"",""type"":""CodeBlock"",""value"":""1/0"",""frozen"":true}"));
        nodes.Add(JsonNode.Parse(@"{""id"":""consumer"",""type"":""Add"",""inputs"":{""a"":""bad"",""b"":""half""}}"));
        var cache = new GraphEvaluationCache();
        var result = GraphEngine.Evaluate(json.ToJsonString(), cache);
        Check(result.IsPartial && result.FrozenNodes.SequenceEqual(new[] { "base", "bad" }));
        Check(result.BlockedNodes.SequenceEqual(new[] { "consumer" }));
        Check(result.SuppressedOutputs.SequenceEqual(new[] { "base" }));
        Check(result.Lines.Count == 2 && result.Outputs.SequenceEqual(new[] { "leftSlope", "rightSlope" }));
        Check(result.Nodes.All(n => n.Id is not ("base" or "bad" or "consumer")));
        Check(GraphEngine.Evaluate(json.ToJsonString(), cache).Nodes.All(n => n.FromCache));
        Reject("graph_partial", () => new CadPlan(result));
        nodes.Single(n => (string?)n!["id"] == "bad")!["frozen"] = false;
        Reject("divide_by_zero", () => GraphEngine.Evaluate(json.ToJsonString(), cache));
        nodes.Single(n => (string?)n!["id"] == "bad")!["frozen"] = true;
        nodes.Single(n => (string?)n!["id"] == "consumer")!["inputs"]!["a"] = "consumer";
        Reject("cycle", () => GraphEngine.Evaluate(json.ToJsonString(), cache));
        nodes.Single(n => (string?)n!["id"] == "consumer")!["inputs"]!["a"] = "missing";
        Reject("missing_source", () => GraphEngine.Evaluate(json.ToJsonString(), cache));
        output["frozen"] = "yes";
        Reject("invalid_frozen", () => GraphEngine.Evaluate(json.ToJsonString(), cache));
    }

    private static void Check(bool ok) { if (!ok) throw new Exception("Freeze assertion failed."); }
    private static void Reject(string code, Action action)
    {
        try { action(); throw new Exception("Expected " + code); }
        catch (GraphException ex) when (ex.Code == code) { }
    }
}
