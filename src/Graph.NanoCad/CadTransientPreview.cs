using System;
using System.Collections.Generic;
using System.Linq;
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
        foreach (var l3 in plan.Lines3D)
            items.Add(new CadPreviewEntity("Line3D",
                Start3: new CadPoint3(l3.Start.X, l3.Start.Y, l3.Start.Z),
                End3: new CadPoint3(l3.End.X, l3.End.Y, l3.End.Z)));
        foreach (var p3 in plan.Polylines3D)
        {
            var pts = new List<CadPoint3>(p3.Points.Count);
            foreach (var pt in p3.Points) pts.Add(new CadPoint3(pt.X, pt.Y, pt.Z));
            items.Add(new CadPreviewEntity("Polyline3D", Points3: pts, Closed: p3.Closed));
        }
        foreach (var b in plan.Boxes3D)
            items.Add(new CadPreviewEntity("Box3D",
                Origin3: new CadPoint3(b.Origin.X, b.Origin.Y, b.Origin.Z),
                Width: b.Width, Depth: b.Depth, Height: b.Height));
        foreach (var e in plan.Extrusions3D)
        {
            var pts = new List<CadPoint2>(e.Profile.Count);
            foreach (var pt in e.Profile) pts.Add(new CadPoint2(pt.X, pt.Y));
            items.Add(new CadPreviewEntity("Extrusion3D",
                Points: pts, Closed: true, Elevation: e.Elevation, Height: e.Height));
        }
        foreach (var sp in plan.Splines)
            items.Add(new CadPreviewEntity("Spline",
                Points: sp.ControlPoints.Select(pt => new CadPoint2(pt.X, pt.Y)).ToArray(), Closed: sp.Closed));
        foreach (var a3 in plan.Arcs3D)
            items.Add(new CadPreviewEntity("Arc3D",
                Points3: a3.SamplePoints(24).Select(pt => new CadPoint3(pt.X, pt.Y, pt.Z)).ToArray()));
        foreach (var so in plan.Solids3D)
            items.Add(new CadPreviewEntity("SolidOp3D",
                BoundsMin3: new CadPoint3(so.BoundsMin.X, so.BoundsMin.Y, so.BoundsMin.Z),
                BoundsMax3: new CadPoint3(so.BoundsMax.X, so.BoundsMax.Y, so.BoundsMax.Z)));
        foreach (var tn in plan.Texts)
            items.Add(new CadPreviewEntity("Text",
                Start: new CadPoint2(tn.Position.X, tn.Position.Y),
                Text: tn.Content, TextHeight: tn.Height, RotationDeg: tn.RotationDeg));
        foreach (var dm in plan.Dimensions)
            items.Add(new CadPreviewEntity("DimensionAligned",
                Start: new CadPoint2(dm.Start.X, dm.Start.Y),
                End: new CadPoint2(dm.End.X, dm.End.Y)));
        foreach (var h in plan.Hatches)
            items.Add(new CadPreviewEntity("Hatch",
                Points: h.Boundary.Select(pt => new CadPoint2(pt.X, pt.Y)).ToArray(), Closed: true));
        foreach (var bi in plan.Blocks)
            items.Add(new CadPreviewEntity("BlockInsert",
                Start: new CadPoint2(bi.Position.X, bi.Position.Y),
                BlockName: bi.BlockName));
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
            case "Line3D" when item.Start3 != null && item.End3 != null:
                entity = new Line(
                    new Point3d(item.Start3.X, item.Start3.Y, item.Start3.Z),
                    new Point3d(item.End3.X, item.End3.Y, item.End3.Z));
                break;
            case "Polyline3D" when item.Points3 is { Count: >= 2 }:
                var pts3 = new Point3dCollection();
                foreach (var p in item.Points3) pts3.Add(new Point3d(p.X, p.Y, p.Z));
                entity = new Polyline3d(Poly3dType.SimplePoly, pts3, item.Closed);
                break;
            case "Box3D" when item.Origin3 != null && item.Width is > 0 && item.Depth is > 0 && item.Height is > 0:
                entity = CadSyncEngine.CreateBoxSolid(null, new CadSyncEntity("", "Box3D", "0",
                    Origin3: item.Origin3, Width: item.Width, Depth: item.Depth, Height: item.Height));
                break;
            case "Extrusion3D" when item.Points is { Count: >= 3 } && item.Elevation.HasValue && item.Height is > 0:
                entity = CadSyncEngine.CreateExtrusionSolid(null, new CadSyncEntity("", "Extrusion3D", "0",
                    Points: item.Points, Closed: true, Elevation: item.Elevation, Height: item.Height));
                break;
            case "Spline" when item.Points is { Count: >= 2 }:
                var spts = new Point3dCollection();
                foreach (var p in item.Points) spts.Add(ToWorld(p));
                if (item.Closed && item.Points.Count >= 3) spts.Add(ToWorld(item.Points[0]));
                entity = new Spline(spts, Math.Min(3, spts.Count - 1), 0.0);
                break;
            case "Arc3D" when item.Points3 is { Count: >= 2 }:
                var a3pts = new Point3dCollection();
                foreach (var p in item.Points3) a3pts.Add(new Point3d(p.X, p.Y, p.Z));
                entity = new Polyline3d(Poly3dType.SimplePoly, a3pts, false);
                break;
            case "SolidOp3D" when item.BoundsMin3 != null && item.BoundsMax3 != null:
                var mn = item.BoundsMin3;
                var mx = item.BoundsMax3;
                entity = CadSyncEngine.CreateBoxSolid(null, new CadSyncEntity("", "Box3D", "0",
                    Origin3: mn,
                    Width: Math.Max(0.01, mx.X - mn.X),
                    Depth: Math.Max(0.01, mx.Y - mn.Y),
                    Height: Math.Max(0.01, mx.Z - mn.Z)));
                break;
            case "Text" when item.Start != null:
                entity = new DBText
                {
                    Position = ToWorld(item.Start),
                    TextString = item.Text ?? "",
                    Height = Math.Max(0.1, item.TextHeight ?? 2.5),
                    Rotation = (item.RotationDeg ?? 0) * Math.PI / 180.0
                };
                break;
            case "DimensionAligned" when item.Start != null && item.End != null:
                entity = new Line(ToWorld(item.Start), ToWorld(item.End));
                break;
            case "Hatch" when item.Points is { Count: >= 2 }:
                var hpl = new Teigha.DatabaseServices.Polyline(item.Points.Count) { Normal = Vector3d.ZAxis, Elevation = 0 };
                for (int i = 0; i < item.Points.Count; i++)
                    hpl.AddVertexAt(i, new Point2d(item.Points[i].X, item.Points[i].Y), 0, 0, 0);
                hpl.Closed = true;
                entity = hpl;
                break;
            case "BlockInsert" when item.Start != null:
                entity = new Circle(ToWorld(item.Start), Vector3d.ZAxis, 1.0);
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
