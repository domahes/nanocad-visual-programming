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

    [CommandMethod("NVPSYNC")]
    public void Sync() => RunSync(overwriteConflicts: false);

    [CommandMethod("NVPSYNCFORCE")]
    public void SyncForce() => RunSync(overwriteConflicts: true);

    [CommandMethod("NVPAPPLY")]
    public void ApplyPending()
    {
        Document? doc = Application.DocumentManager.MdiActiveDocument;
        if (doc == null) return;
        try
        {
            var result = CadReadBridge.ApprovePendingApply(doc);
            PrintApplyResult(doc.Editor, result);
        }
        catch (System.Exception e)
        {
            doc.Editor.WriteMessage($"\nОшибка NVPAPPLY — {e.Message}");
        }
    }

    [CommandMethod("NVPDIAG3D")]
    public void Diag3d()
    {
        Document? doc = Application.DocumentManager.MdiActiveDocument;
        if (doc == null) return;
        foreach (string line in Cad3dProbe.Run(doc))
            doc.Editor.WriteMessage("\n" + line);
    }

    [CommandMethod("NVPTESTROLLBACK")]
    public void TestRollback()
    {
        Document? doc = Application.DocumentManager.MdiActiveDocument;
        if (doc == null) return;
        int before = CadSyncEngine.CountModelEntities(doc.Database);
        string docId = CadReadBridge.GetStableDocumentId(doc);
        var testTargets = new[]
        {
            new Graph.CadBridge.CadSyncEntity("rb1", "Line", "0",
                Start: new Graph.CadBridge.CadPoint2(0, -100), End: new Graph.CadBridge.CadPoint2(100, -100)),
            new Graph.CadBridge.CadSyncEntity("rb2", "Line", "0",
                Start: new Graph.CadBridge.CadPoint2(0, -200), End: new Graph.CadBridge.CadPoint2(100, -200))
        };
        try
        {
            CadSyncEngine.Apply(doc, docId, $"rollback-test-{System.Guid.NewGuid():N}",
                "__rollback_test__", 0, testTargets, overwriteConflicts: true, failAfterIndex: 1);
            doc.Editor.WriteMessage("\nОШИБКА: ожидалось исключение внутри транзакции.");
        }
        catch (System.Exception ex)
        {
            int after = CadSyncEngine.CountModelEntities(doc.Database);
            doc.Editor.WriteMessage(
                $"\nОткат транзакции подтверждён: объектов до = {before}, после = {after} (причина: {ex.Message}).");
        }
    }

    private static void RunSync(bool overwriteConflicts)
    {
        Document? doc = Application.DocumentManager.MdiActiveDocument;
        if (doc == null) return;
        Editor editor = doc.Editor;
        try
        {
            var options = new PromptOpenFileOptions(overwriteConflicts
                ? "\nВыберите граф для принудительной синхронизации (перезапись конфликтов)"
                : "\nВыберите граф для параметрической синхронизации (без дублирования)")
            {
                Filter = "Граф JSON (*.json)|*.json",
                AllowUrls = false
            };
            var choice = editor.GetFileNameForOpen(options);
            if (choice.Status != PromptStatus.OK) return;

            var plan = new CadPlan(GraphEngine.Load(choice.StringResult));
            string graphKey = System.IO.Path.GetFileNameWithoutExtension(choice.StringResult);
            string docId = CadReadBridge.GetStableDocumentId(doc);
            var targets = CadSyncEngine.FromPlan(plan);
            string requestId = $"sync-{System.Guid.NewGuid():N}";
            var result = CadSyncEngine.Apply(doc, docId, requestId, graphKey, 0, targets, overwriteConflicts);
            PrintApplyResult(editor, result);
        }
        catch (System.Exception e)
        {
            editor.WriteMessage($"\nОшибка синхронизации — {e.Message}");
        }
    }

    private static void PrintApplyResult(Editor editor, Graph.CadBridge.CadApplyResult result)
    {
        editor.WriteMessage(
            $"\nСинхронизация «{result.GraphKey}» ({result.Status}): " +
            $"создано {result.Created}, обновлено {result.Updated}, удалено {result.Deleted}, " +
            $"без изменений {result.Unchanged}, объектов в модели {result.ModelEntityCount}.");
        foreach (var b in result.Bindings)
            editor.WriteMessage($"\n  привязка {b.OutputId} -> Handle={b.Handle} ({b.EntityType})");
    }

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

    [CommandMethod("NVPLIVESYNC", CommandFlags.Session | CommandFlags.NoUndoMarker | CommandFlags.NoHistory)]
    public void EnableLiveSync()
    {
        Document? doc = Application.DocumentManager.MdiActiveDocument;
        if (doc == null) return;
        try
        {
            var (docId, name, pipe) = CadReadBridge.EnableLiveSync(doc);
            doc.Editor.WriteMessage(
                $"\nNVP Live Sync включён для человека (HumanLocal): канал={pipe}, документ={name}, id={docId}. " +
                "Агенты MCP по-прежнему требуют NVPAPPLY.");
        }
        catch (System.Exception e)
        {
            doc.Editor.WriteMessage($"\nОшибка включения NVPLIVESYNC — {e.Message}");
        }
    }

    [CommandMethod("NVPLIVESYNCSTOP", CommandFlags.Session | CommandFlags.NoUndoMarker | CommandFlags.NoHistory)]
    public void DisableLiveSync()
    {
        Document? doc = Application.DocumentManager.MdiActiveDocument;
        bool disabled = CadReadBridge.DisableLiveSync();
        doc?.Editor.WriteMessage(disabled
            ? "\nNVP Live Sync отключён (мост чтения активен)."
            : "\nNVP Live Sync не был включён.");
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
        foreach (var l3 in plan.Lines3D)
        {
            using var line = new Line(new Point3d(l3.Start.X, l3.Start.Y, l3.Start.Z), new Point3d(l3.End.X, l3.End.Y, l3.End.Z));
            Append(line);
        }
        foreach (var p3 in plan.Polylines3D)
        {
            var pts = new Point3dCollection();
            foreach (var p in p3.Points) pts.Add(new Point3d(p.X, p.Y, p.Z));
            using var entity = new Polyline3d(Poly3dType.SimplePoly, pts, p3.Closed);
            Append(entity);
        }
        foreach (var b in plan.Boxes3D)
        {
            var entity = CadSyncEngine.CreateBoxSolid(db, new Graph.CadBridge.CadSyncEntity(b.Id, "Box3D", "0",
                Origin3: new Graph.CadBridge.CadPoint3(b.Origin.X, b.Origin.Y, b.Origin.Z),
                Width: b.Width, Depth: b.Depth, Height: b.Height));
            model.AppendEntity(entity);
            transaction.AddNewlyCreatedDBObject(entity, true);
            entity.Dispose();
        }
        foreach (var e in plan.Extrusions3D)
        {
            var pts = new System.Collections.Generic.List<Graph.CadBridge.CadPoint2>(e.Profile.Count);
            foreach (var p in e.Profile) pts.Add(new Graph.CadBridge.CadPoint2(p.X, p.Y));
            var entity = CadSyncEngine.CreateExtrusionSolid(db, new Graph.CadBridge.CadSyncEntity(e.Id, "Extrusion3D", "0",
                Points: pts, Closed: true, Elevation: e.Elevation, Height: e.Height));
            model.AppendEntity(entity);
            transaction.AddNewlyCreatedDBObject(entity, true);
            entity.Dispose();
        }
        transaction.Commit();
    }

    private static Point3d ToWorld(Point2 point) => new(point.X, point.Y, 0);
}
