using Graph.Core;
using HostMgd.ApplicationServices;
using HostMgd.EditorInput;
using Teigha.DatabaseServices;
using Teigha.Geometry;
using Teigha.Runtime;

namespace Graph.NanoCad;

public sealed class Commands
{
    [CommandMethod("NVPPREVIEW", CommandFlags.Session | CommandFlags.NoUndoMarker | CommandFlags.NoHistory)]
    public void Preview() => Run(draw: false);

    [CommandMethod("NVPDRAW")]
    public void Draw() => Run(draw: true);

    [CommandMethod("NVPCLEAR", CommandFlags.Session | CommandFlags.NoUndoMarker | CommandFlags.NoHistory)]
    public void ClearPreview()
    {
        Document? doc = Application.DocumentManager.MdiActiveDocument;
        if (doc == null) return;
        var (cleared, _, _, _) = CadTransientPreview.Clear(doc);
        doc.Editor.WriteMessage(cleared
            ? "\nВременная геометрия очищена."
            : "\nАктивной временной геометрии нет.");
    }

    [CommandMethod("NVPBRIDGE", CommandFlags.Session | CommandFlags.NoUndoMarker | CommandFlags.NoHistory)]
    public void StartBridge()
    {
        Document? doc = Application.DocumentManager.MdiActiveDocument;
        if (doc == null) return;
        try
        {
            var (docId, name, pipe) = CadReadBridge.StartOrRebind(doc);
            doc.Editor.WriteMessage(
                $"\nNVP мост (только чтение) запущен: канал={pipe}, документ={name}, id={docId}");
        }
        catch (System.Exception e)
        {
            doc.Editor.WriteMessage($"\nОшибка запуска NVP моста — {e.Message}");
        }
    }

    [CommandMethod("NVPBRIDGESTOP", CommandFlags.Session | CommandFlags.NoUndoMarker | CommandFlags.NoHistory)]
    public void StopBridge()
    {
        Document? doc = Application.DocumentManager.MdiActiveDocument;
        bool stopped = CadReadBridge.Stop();
        doc?.Editor.WriteMessage(stopped
            ? "\nNVP мост остановлен."
            : "\nNVP мост не был запущен.");
    }

    [CommandMethod("NVPSELECT", CommandFlags.UsePickSet | CommandFlags.NoUndoMarker | CommandFlags.NoHistory)]
    public void CaptureSelection()
    {
        Document? doc = Application.DocumentManager.MdiActiveDocument;
        if (doc == null) return;
        try
        {
            var res = doc.Editor.GetSelection(new PromptSelectionOptions
            {
                MessageForAdding = "\nВыберите объекты для чтения через NVP мост: "
            });
            if (res.Status != PromptStatus.OK || res.Value == null)
            {
                doc.Editor.WriteMessage("\nВыборка не изменена.");
                return;
            }
            var snapshot = CadReadBridge.CaptureInteractiveSelection(doc, res.Value.GetObjectIds());
            doc.Editor.WriteMessage(
                $"\nЗафиксирована выборка: {snapshot.Entities.Count} объектов, суммарная длина {snapshot.TotalLength:0.####} (id={snapshot.DocumentId})");
            foreach (var layer in snapshot.LayerSummaries)
                doc.Editor.WriteMessage(
                    $"\n  слой «{layer.Layer}»: объектов {layer.EntityCount}, длина {layer.TotalLength:0.####}");
        }
        catch (System.Exception e)
        {
            doc.Editor.WriteMessage($"\nОшибка выборки NVP — {e.Message}");
        }
    }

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

            var plan = new CadPlan(GraphEngine.Load(choice.StringResult));
            if (!draw)
            {
                foreach (var message in plan.Preview())
                    editor.WriteMessage("\n" + message);
                CadTransientPreview.ShowFromPlan(doc, CadReadBridge.GetStableDocumentId(doc), plan);
                return;
            }

            if (plan.Count > 0) AppendToModel(doc.Database, plan);
            editor.WriteMessage("\n" + plan.DrawSummary);
        }
        catch (System.Exception e)
        {
            // No exceptions should escape the host's command boundary.
            editor.WriteMessage($"\nОшибка графа — {e.Message}");
        }
    }

    private static void AppendToModel(Database db, CadPlan plan)
    {
        using var transaction = db.TransactionManager.StartTransaction();
        var blocks = (BlockTable)transaction.GetObject(db.BlockTableId, OpenMode.ForRead);
        var model = (BlockTableRecord)transaction.GetObject(blocks[BlockTableRecord.ModelSpace], OpenMode.ForWrite);

        void Append(Entity entity)
        {
            entity.SetDatabaseDefaults(db);
            model.AppendEntity(entity);
            transaction.AddNewlyCreatedDBObject(entity, true);
        }

        foreach (var segment in plan.Lines)
        {
            using var line = new Line(ToWorld(segment.Start), ToWorld(segment.End));
            Append(line);
        }
        foreach (var circle in plan.Circles)
        {
            using var entity = new Circle(ToWorld(circle.Center), Vector3d.ZAxis, circle.Radius);
            Append(entity);
        }
        foreach (var arc in plan.Arcs)
        {
            using var entity = new Arc(ToWorld(arc.Source.Center), Vector3d.ZAxis, arc.Source.Radius,
                arc.StartRadians, arc.EndRadians);
            Append(entity);
        }
        foreach (var path in plan.Polylines)
        {
            using var entity = new Polyline(path.Points.Count);
            // AddVertexAt takes OCS coordinates. With +Z normal and zero
            // elevation the polyline's axes coincide with the world XY plane.
            entity.Normal = Vector3d.ZAxis;
            entity.Elevation = 0;
            for (int i = 0; i < path.Points.Count; i++)
            {
                var p = path.Points[i];
                entity.AddVertexAt(i, new Point2d(p.X, p.Y), 0, 0, 0);
            }
            entity.Closed = path.Closed;
            Append(entity);
        }
        transaction.Commit();
    }

    private static Point3d ToWorld(Point2 point) => new(point.X, point.Y, 0);
}
