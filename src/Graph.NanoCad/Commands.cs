using Graph.Core;
using HostMgd.ApplicationServices;
using HostMgd.EditorInput;
using Teigha.DatabaseServices;
using Teigha.Geometry;
using Teigha.Runtime;

namespace Graph.NanoCad;

public sealed class Commands
{
    [CommandMethod("NVPPREVIEW")]
    public void Preview() => Run(draw: false);

    [CommandMethod("NVPDRAW")]
    public void Draw() => Run(draw: true);

    private static void Run(bool draw)
    {
        Document doc = Application.DocumentManager.MdiActiveDocument;
        if (doc == null) return;
        Editor editor = doc.Editor;
        try
        {
            var options = new PromptOpenFileOptions(draw
                ? "\nВыберите граф для записи в модель"
                : "\nВыберите граф для просмотра")
            {
                Filter = "Граф JSON (*.json)|*.json",
                AllowUrls = false
            };
            var choice = editor.GetFileNameForOpen(options);
            if (choice.Status != PromptStatus.OK) return;

            var graph = GraphEngine.Load(choice.StringResult);
            if (!draw)
            {
                editor.WriteMessage($"\nУзлов {graph.Nodes.Count}, отрезков {graph.Lines.Count}");
                foreach (var line in graph.Lines)
                    editor.WriteMessage($"\n{line.Id}  {line}");
                return;
            }

            AppendToModel(doc.Database, graph);
            editor.WriteMessage($"\nДобавлено отрезков в модель — {graph.Lines.Count}.");
        }
        catch (System.Exception e)
        {
            // No exceptions should escape the host's command boundary.
            editor.WriteMessage($"\nОшибка графа — {e.Message}");
        }
    }

    private static void AppendToModel(Database db, GraphResult graph)
    {
        using var transaction = db.TransactionManager.StartTransaction();
        var blocks = (BlockTable)transaction.GetObject(db.BlockTableId, OpenMode.ForRead);
        var model = (BlockTableRecord)transaction.GetObject(blocks[BlockTableRecord.ModelSpace], OpenMode.ForWrite);
        foreach (var segment in graph.Lines)
        {
            using var line = new Line(ToWorld(segment.Start), ToWorld(segment.End));
            line.SetDatabaseDefaults(db);
            model.AppendEntity(line);
            transaction.AddNewlyCreatedDBObject(line, true);
        }
        transaction.Commit();
    }

    private static Point3d ToWorld(Point2 point) => new(point.X, point.Y, 0);
}
