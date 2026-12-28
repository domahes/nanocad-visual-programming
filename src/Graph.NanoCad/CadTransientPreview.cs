using System;
using System.Collections.Generic;
using System.Threading;
using System.Windows.Threading;
using Graph.CadBridge;
using Graph.Core;
using HostMgd.ApplicationServices;
using Teigha.DatabaseServices;
using Teigha.Geometry;
using Teigha.GraphicsInterface;

namespace Graph.NanoCad;

/// <summary>Non-DWG-resident transient overlay managed via TransientManager (never touches ModelSpace, Undo or DBMOD).</summary>
internal static class CadTransientPreview
{
    private const int SubDrawingMode = 128;
    private static readonly object Sync = new();
    private static readonly List<Entity> ActiveEntities = new();
    private static readonly IntegerCollection Viewports = new();
    private static string? ActiveDocId;
    private static int Generation;
    private static bool EventsHooked;
    private static Timer? LeaseTimer;
    private static Dispatcher? UiDispatcher;

    public static bool IsActive { get { lock (Sync) return ActiveEntities.Count > 0; } }

    public static int ReadDbMod()
    {
        try { return Convert.ToInt32(Application.GetSystemVariable("DBMOD")); }
        catch { return -1; }
    }

    public static CadPreviewStatus ShowFromPlan(Document doc, string docId, CadPlan plan, int colorIndex = 4)
    {
        var items = new List<CadPreviewEntity>(plan.Count);
        foreach (var l in plan.Lines)
            items.Add(new CadPreviewEntity("Line",
                Start: new CadPoint2(l.Start.X, l.Start.Y),
                End: new CadPoint2(l.End.X, l.End.Y)));
        foreach (var c in plan.Circles)
            items.Add(new CadPreviewEntity("Circle",
                Center: new CadPoint2(c.Center.X, c.Center.Y),
                Radius: c.Radius));
        foreach (var a in plan.Arcs)
            items.Add(new CadPreviewEntity("Arc",
                Center: new CadPoint2(a.Source.Center.X, a.Source.Center.Y),
                Radius: a.Source.Radius,
                StartAngleDeg: a.StartRadians * 180.0 / Math.PI,
                EndAngleDeg: a.EndRadians * 180.0 / Math.PI));
        foreach (var p in plan.Polylines)
        {
            var pts = new List<CadPoint2>(p.Points.Count);
            foreach (var pt in p.Points) pts.Add(new CadPoint2(pt.X, pt.Y));
            items.Add(new CadPreviewEntity("Polyline", Points: pts, Closed: p.Closed));
        }
        return Show(doc, docId, items, colorIndex, leaseMs: 0);
    }

    public static CadPreviewStatus Show(
        Document doc,
        string docId,
        IReadOnlyList<CadPreviewEntity> items,
        int colorIndex,
        int leaseMs = 0)
    {
        if (doc == null) throw new CadBridgeException(CadBridgeErrorCodes.NoDocument, "No active document.");
        EnsureEventsHooked();
        UiDispatcher ??= Dispatcher.CurrentDispatcher;

        ClearCore(doc);

        var tm = TransientManager.CurrentTransientManager;
        int aci = colorIndex is >= 1 and <= 255 ? colorIndex : 4;
        var created = new List<Entity>(items.Count);
        try
        {
            foreach (var item in items)
            {
                Entity? entity = CreateEntity(item, aci);
                if (entity == null) continue;
                tm.AddTransient(entity, TransientDrawingMode.Main, SubDrawingMode, Viewports);
                created.Add(entity);
            }
        }
        catch
        {
            foreach (var entity in created)
            {
                try { tm.EraseTransient(entity, Viewports); } catch { }
                try { entity.Dispose(); } catch { }
            }
            throw;
        }

        int gen;
        lock (Sync)
        {
            ActiveEntities.AddRange(created);
            ActiveDocId = docId;
            gen = ++Generation;
            if (leaseMs > 0)
            {
                LeaseTimer = new Timer(_ => ScheduleClear(), null, leaseMs, Timeout.Infinite);
            }
        }

        RefreshViewport(doc);
        return new CadPreviewStatus(docId, created.Count > 0, created.Count, gen, CountModelEntities(doc), ReadDbMod());
    }

    public static (bool Cleared, int Generation, int ModelEntityCount, int DbMod) Clear(Document? doc = null)
    {
        bool had = ClearCore(doc ?? Application.DocumentManager.MdiActiveDocument);
        int gen;
        lock (Sync) gen = Generation;
        var active = doc ?? Application.DocumentManager.MdiActiveDocument;
        return (had, gen, active != null ? CountModelEntities(active) : 0, ReadDbMod());
    }

    private static bool ClearCore(Document? doc)
    {
        Entity[] toErase;
        lock (Sync)
        {
            LeaseTimer?.Dispose();
            LeaseTimer = null;
            if (ActiveEntities.Count == 0)
            {
                ActiveDocId = null;
                return false;
            }
            toErase = ActiveEntities.ToArray();
            ActiveEntities.Clear();
            ActiveDocId = null;
        }

        var tm = TransientManager.CurrentTransientManager;
        foreach (var entity in toErase)
        {
            try { tm.EraseTransient(entity, Viewports); } catch { }
            try { entity.Dispose(); } catch { }
        }
        if (doc != null) RefreshViewport(doc);
        return true;
    }

    private static void ScheduleClear()
    {
        var d = UiDispatcher;
        if (d != null && !d.HasShutdownStarted)
        {
            try { _ = d.BeginInvoke(new Action(() => ClearCore(Application.DocumentManager.MdiActiveDocument))); }
            catch { }
        }
    }

    private static void EnsureEventsHooked()
    {
        lock (Sync)
        {
            if (EventsHooked) return;
            var dm = Application.DocumentManager;
            dm.DocumentToBeDeactivated += OnDocumentChanging;
            dm.DocumentToBeDestroyed += OnDocumentChanging;
            EventsHooked = true;
        }
    }

    private static void OnDocumentChanging(object sender, DocumentCollectionEventArgs e)
    {
        try { ClearCore(e.Document); }
        catch { /* Best-effort cleanup during document switch/close. */ }
    }

    private static void RefreshViewport(Document doc)
    {
        try { doc.Editor.UpdateScreen(); } catch { }
        try { Application.UpdateScreen(); } catch { }
    }

    private static Entity? CreateEntity(CadPreviewEntity item, int aci)
    {
        Entity? entity = null;
        switch (item.Type)
        {
            case "Line" when item.Start != null && item.End != null:
                entity = new Line(ToWorld(item.Start), ToWorld(item.End));
                break;
            case "Circle" when item.Center != null && item.Radius is > 0:
                entity = new Circle(ToWorld(item.Center), Vector3d.ZAxis, item.Radius.Value);
                break;
            case "Arc" when item.Center != null && item.Radius is > 0 && item.StartAngleDeg != null && item.EndAngleDeg != null:
                double startDeg = item.StartAngleDeg.Value;
                double endDeg = item.EndAngleDeg.Value;
                double span = endDeg - startDeg;
                if (Math.Abs(span) >= 360.0 - 1e-9)
                    entity = new Circle(ToWorld(item.Center), Vector3d.ZAxis, item.Radius.Value);
                else
                {
                    if (span < 0) (startDeg, endDeg) = (endDeg, startDeg);
                    entity = new Arc(
                        ToWorld(item.Center), Vector3d.ZAxis, item.Radius.Value,
                        startDeg * Math.PI / 180.0, endDeg * Math.PI / 180.0);
                }
                break;
            case "Polyline" when item.Points is { Count: >= 2 }:
                var pl = new Teigha.DatabaseServices.Polyline(item.Points.Count)
                {
                    Normal = Vector3d.ZAxis,
                    Elevation = 0
                };
                for (int i = 0; i < item.Points.Count; i++)
                    pl.AddVertexAt(i, new Point2d(item.Points[i].X, item.Points[i].Y), 0, 0, 0);
                pl.Closed = item.Closed;
                entity = pl;
                break;
        }
        if (entity != null) entity.ColorIndex = aci;
        return entity;
    }

    private static int CountModelEntities(Document doc)
    {
        try
        {
            using var tr = doc.Database.TransactionManager.StartOpenCloseTransaction();
            var bt = (BlockTable)tr.GetObject(doc.Database.BlockTableId, OpenMode.ForRead);
            var model = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
            int count = 0;
            foreach (ObjectId oid in model) if (!oid.IsErased) count++;
            return count;
        }
        catch { return -1; }
    }

    private static Point3d ToWorld(CadPoint2 p) => new(p.X, p.Y, 0);
}
