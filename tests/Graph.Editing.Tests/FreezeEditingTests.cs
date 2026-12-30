using System;
using System.IO;
using System.Linq;
using Graph.Core;

namespace Graph.Editing.Tests;

internal static class FreezeEditingTests
{
    public static void PersistenceAndUndo()
    {
        var doc = GraphDocument.Parse(File.ReadAllText("examples/truss.json"));
        void Apply(params GraphCommand[] commands) => doc.Apply(new GraphChangeSet(doc.Id, doc.Revision, commands));
        Apply(new SetFrozen("base", true));
        Check(doc.Error == null && doc.Result!.IsPartial && doc.Result.Lines.Count == 2);
        Check(doc.Nodes.Single(n => n.Id == "base").Frozen && doc.Outputs.Count == 3);
        Check(doc.Result!.Nodes.All(n => n.FromCache) && !doc.Watch.ContainsKey("base"));
        Reject("graph_partial", () => TableExchange.FromGraphResult(doc.Result!));
        string graphJson = doc.ToJson();
        Check(GraphDocument.Parse(graphJson).Result!.IsPartial);
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, graphJson);
            var migrated = GraphMigrator.Read(path);
            Check(GraphDocument.Parse(migrated.Json).Nodes.Single(n => n.Id == "base").Frozen);
        }
        finally { File.Delete(path); }
        string project = NvpProject.Serialize(doc, _ => (1d, 2d));
        var opened = NvpProject.Parse(project);
        Check(opened.Graph.Result!.IsPartial && opened.Graph.Nodes.Single(n => n.Id == "base").Frozen);
        Check(opened.Graph.Outputs.Count == 3);
        string projectPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".nvp");
        try
        {
            File.WriteAllText(projectPath, project);
            var migrated = GraphMigrator.Read(projectPath);
            Check(NvpProject.Parse(migrated.Json).Graph.Nodes.Single(n => n.Id == "base").Frozen);
        }
        finally { File.Delete(projectPath); }
        Apply(new SetFrozen("half", true), new SetNumber("half", 42));
        Check(doc.Result!.SuppressedOutputs.Count == 3 && doc.Result.Lines.Count == 0);
        Apply(new SetFrozen("half", false), new SetFrozen("base", false));
        Check(!doc.Result!.IsPartial && doc.Result.Lines[2].End == new Point2(84, 0));
        doc.Undo();
        Check(doc.Result!.IsPartial && doc.Result.Lines.Count == 0);
        doc.Redo();
        Check(!doc.Result!.IsPartial && doc.Result.Lines[2].End == new Point2(84, 0));
        Check(!doc.ToJson().Contains("\"frozen\""));
        Check(SessionCommandDto.FromCommand(new SetFrozen("base", true)).ToCommand() == new SetFrozen("base", true));
        Check(SessionCommandDto.FromCommand(new SetFrozen("base", false)).ToCommand() == new SetFrozen("base", false));
        doc.SetExecutionMode(ExecutionMode.Manual);
        Apply(new SetFrozen("base", true));
        Check(doc.IsEvaluationStale && doc.Result == null);
        doc.Evaluate();
        Check(doc.Result!.IsPartial);
    }

    private static void Check(bool ok) { if (!ok) throw new Exception("Freeze editing assertion failed."); }
    private static void Reject(string code, Action action)
    {
        try { action(); throw new Exception("Expected " + code); }
        catch (GraphException ex) when (ex.Code == code) { }
    }
}
