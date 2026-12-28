using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Graph.CadBridge;
using Graph.Core;
using HostMgd.ApplicationServices;
using Teigha.DatabaseServices;
using Teigha.Geometry;

namespace Graph.NanoCad;

/// <summary>Transactional diff-based sync engine updating linked DWG entities in-place without duplicates.</summary>
internal static class CadSyncEngine
{
    public static IReadOnlyList<CadSyncEntity> FromPlan(CadPlan plan, string layer = "0")
    {
        var list = new List<CadSyncEntity>(plan.Count);
        foreach (var l in plan.Lines)
            list.Add(new CadSyncEntity(l.Id, "Line", layer,
                Start: new CadPoint2(l.Start.X, l.Start.Y),
                End: new CadPoint2(l.End.X, l.End.Y)));
        foreach (var c in plan.Circles)
            list.Add(new CadSyncEntity(c.Id, "Circle", layer,
                Center: new CadPoint2(c.Center.X, c.Center.Y),
                Radius: c.Radius));
        foreach (var a in plan.Arcs)
            list.Add(new CadSyncEntity(a.Source.Id, "Arc", layer,
                Center: new CadPoint2(a.Source.Center.X, a.Source.Center.Y),
                Radius: a.Source.Radius,
                StartAngleDeg: a.StartRadians * 180.0 / Math.PI,
                EndAngleDeg: a.EndRadians * 180.0 / Math.PI));
        foreach (var p in plan.Polylines)
            list.Add(new CadSyncEntity(p.Id, "Polyline", layer,
                Points: p.Points.Select(pt => new CadPoint2(pt.X, pt.Y)).ToArray(),
                Closed: p.Closed));
        return list;
    }

    public static CadChangePlan Plan(
        Document doc,
        string docId,
        string graphKey,
        long graphRevision,
        IReadOnlyList<CadSyncEntity> targets)
    {
        using var tr = doc.Database.TransactionManager.StartOpenCloseTransaction();
        var state = CadBindingStore.ReadFromTransaction(doc.Database, tr);
        var live = LoadLiveEntities(doc.Database, tr, state.Bindings, graphKey);
        return CadPlanEngine.BuildPlan(docId, graphKey, graphRevision, targets, state.Bindings, live);
    }

    public static CadApplyResult Apply(
        Document doc,
        string docId,
        string requestId,
        string graphKey,
        long graphRevision,
        IReadOnlyList<CadSyncEntity> targets,
        bool overwriteConflicts = false,
        int failAfterIndex = -1)
    {
        Database db = doc.Database;
        using var tr = db.TransactionManager.StartTransaction();
        var state = CadBindingStore.ReadFromTransaction(db, tr);

        if (state.AppliedRequestIds.Contains(requestId, StringComparer.Ordinal))
        {
            tr.Abort();
            return new CadApplyResult(
                requestId, docId, graphKey, "duplicate_ignored",
                0, 0, 0, 0, 0, CountModelEntities(db),
                state.Bindings.ToArray(),
                $"Запрос '{requestId}' уже был применён ранее (игнорировано).");
        }

        var live = LoadLiveEntities(db, tr, state.Bindings, graphKey);
        var plan = CadPlanEngine.BuildPlan(docId, graphKey, graphRevision, targets, state.Bindings, live);
        if (plan.ConflictCount > 0 && !overwriteConflicts)
        {
            tr.Abort();
            throw new CadBridgeException(CadBridgeErrorCodes.ManualEditConflict,
                $"Обнаружено конфликтов ручной правки: {plan.ConflictCount}. Используйте NVPSYNCFORCE для явной перезаписи.");
        }

        var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
        var model = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);
        var nextBindings = state.Bindings
            .Where(b => !string.Equals(b.GraphKey, graphKey, StringComparison.Ordinal))
            .ToList();

        int created = 0, updated = 0, deleted = 0, unchanged = 0, opIndex = 0;
        var now = DateTimeOffset.UtcNow;

        foreach (var change in plan.Changes)
        {
            if (failAfterIndex >= 0 && opIndex == failAfterIndex)
                throw new InvalidOperationException("Simulated mid-transaction failure.");

            if (change.Action == "unchanged" && change.Target != null && change.Handle != null)
            {
                nextBindings.Add(new CadObjectBinding(graphKey, change.OutputId, change.Handle, change.EntityType,
                    CadGeometryFingerprint.Compute(change.Target), now));
                unchanged++;
            }
            else if (change.Action == "create" && change.Target != null)
            {
                var createdEntity = CreateEntity(db, change.Target);
                model.AppendEntity(createdEntity);
                tr.AddNewlyCreatedDBObject(createdEntity, true);
                string handle = createdEntity.Handle.ToString();
                nextBindings.Add(new CadObjectBinding(graphKey, change.OutputId, handle, change.EntityType,
                    CadGeometryFingerprint.Compute(change.Target), now));
                created++;
                opIndex++;
            }
            else if ((change.Action == "update" || (change.Action == "conflict" && change.Target != null)) && change.Target != null && change.Handle != null)
            {
                string finalHandle = UpdateOrReplace(db, tr, model, change.Handle, change.Target);
                nextBindings.Add(new CadObjectBinding(graphKey, change.OutputId, finalHandle, change.EntityType,
                    CadGeometryFingerprint.Compute(change.Target), now));
                updated++;
                opIndex++;
            }
            else if ((change.Action == "delete" || (change.Action == "conflict" && change.Target == null)) && change.Handle != null)
            {
                if (TryGetObjectId(db, change.Handle, out ObjectId oid) && !oid.IsErased)
                {
                    var entity = tr.GetObject(oid, OpenMode.ForWrite, false) as Entity;
                    entity?.Erase(true);
                }
                deleted++;
                opIndex++;
            }
        }

        state.Bindings.Clear();
        state.Bindings.AddRange(nextBindings);
        state.AppliedRequestIds.Add(requestId);
        state.AuditLog.Add(new CadApplyLogEntry(requestId, graphKey, now, created, updated, deleted, unchanged));
        while (state.AuditLog.Count > CadBindingStoreState.MaxAuditEntries)
            state.AuditLog.RemoveAt(0);
        CadBindingStore.WriteInTransaction(db, tr, state);
        tr.Commit();

        CadTransientPreview.Clear(doc);
        return new CadApplyResult(
            requestId, docId, graphKey, "applied",
            created, updated, deleted, unchanged, 0,
            CountModelEntities(db),
            state.Bindings.Where(b => string.Equals(b.GraphKey, graphKey, StringComparison.Ordinal)).ToArray());
    }

    public static int CountModelEntities(Database db)
    {
        using var tr = db.TransactionManager.StartOpenCloseTransaction();
        var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
        var model = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
        int count = 0;
        foreach (ObjectId oid in model) if (!oid.IsErased) count++;
        return count;
    }

    private static Dictionary<string, CadEntitySnapshot> LoadLiveEntities(
        Database db, Transaction tr, IReadOnlyList<CadObjectBinding> bindings, string graphKey)
    {
        var map = new Dictionary<string, CadEntitySnapshot>(StringComparer.OrdinalIgnoreCase);
        foreach (var b in bindings)
        {
            if (!string.Equals(b.GraphKey, graphKey, StringComparison.Ordinal)) continue;
            if (!TryGetObjectId(db, b.Handle, out ObjectId oid) || oid.IsErased) continue;
            if (tr.GetObject(oid, OpenMode.ForRead, false) is not Entity entity) continue;
            map[b.Handle] = CadReadBridge.SnapshotEntity(entity);
        }
        return map;
    }

    private static string UpdateOrReplace(Database db, Transaction tr, BlockTableRecord model, string handle, CadSyncEntity target)
    {
        if (TryGetObjectId(db, handle, out ObjectId oid) && !oid.IsErased &&
            tr.GetObject(oid, OpenMode.ForWrite, false) is Entity existing)
        {
            if (TryUpdateInPlace(existing, target))
            {
                existing.Layer = target.Layer ?? "0";
                return existing.Handle.ToString();
            }
            existing.Erase(true);
        }

        var replacement = CreateEntity(db, target);
        model.AppendEntity(replacement);
        tr.AddNewlyCreatedDBObject(replacement, true);
        return replacement.Handle.ToString();
    }

    private static bool TryUpdateInPlace(Entity existing, CadSyncEntity target)
    {
        switch (existing)
        {
            case Line line when target.Type == "Line" && target.Start != null && target.End != null:
                line.StartPoint = ToWorld(target.Start);
                line.EndPoint = ToWorld(target.End);
                return true;
            case Circle circle when target.Type == "Circle" && target.Center != null && target.Radius is > 0:
                circle.Center = ToWorld(target.Center);
                circle.Radius = target.Radius.Value;
                return true;
            case Arc arc when target.Type == "Arc" && target.Center != null && target.Radius is > 0
                              && target.StartAngleDeg != null && target.EndAngleDeg != null:
                var (sr, er) = NormalizeArcRadians(target.StartAngleDeg.Value, target.EndAngleDeg.Value);
                arc.Center = ToWorld(target.Center);
                arc.Radius = target.Radius.Value;
                arc.StartAngle = sr;
                arc.EndAngle = er;
                return true;
            case Polyline pl when target.Type == "Polyline" && target.Points is { Count: >= 2 }:
                while (pl.NumberOfVertices > 0) pl.RemoveVertexAt(pl.NumberOfVertices - 1);
                pl.Normal = Vector3d.ZAxis;
                pl.Elevation = 0;
                for (int i = 0; i < target.Points.Count; i++)
                    pl.AddVertexAt(i, new Point2d(target.Points[i].X, target.Points[i].Y), 0, 0, 0);
                pl.Closed = target.Closed;
                return true;
            default:
                return false;
        }
    }

    private static Entity CreateEntity(Database db, CadSyncEntity target)
    {
        Entity entity = target.Type switch
        {
            "Line" when target.Start != null && target.End != null =>
                new Line(ToWorld(target.Start), ToWorld(target.End)),
            "Circle" when target.Center != null && target.Radius is > 0 =>
                new Circle(ToWorld(target.Center), Vector3d.ZAxis, target.Radius.Value),
            "Arc" when target.Center != null && target.Radius is > 0
                       && target.StartAngleDeg != null && target.EndAngleDeg != null =>
                BuildArc(target),
            "Polyline" when target.Points is { Count: >= 2 } =>
                BuildPolyline(target),
            _ => throw new CadBridgeException(CadBridgeErrorCodes.InvalidRequest,
                $"Unsupported or invalid sync entity '{target.OutputId}' ({target.Type}).")
        };
        entity.SetDatabaseDefaults(db);
        if (!string.IsNullOrWhiteSpace(target.Layer)) entity.Layer = target.Layer;
        return entity;
    }

    private static Arc BuildArc(CadSyncEntity target)
    {
        var (sr, er) = NormalizeArcRadians(target.StartAngleDeg!.Value, target.EndAngleDeg!.Value);
        return new Arc(ToWorld(target.Center!), Vector3d.ZAxis, target.Radius!.Value, sr, er);
    }

    private static Polyline BuildPolyline(CadSyncEntity target)
    {
        var pl = new Polyline(target.Points!.Count) { Normal = Vector3d.ZAxis, Elevation = 0 };
        for (int i = 0; i < target.Points.Count; i++)
            pl.AddVertexAt(i, new Point2d(target.Points[i].X, target.Points[i].Y), 0, 0, 0);
        pl.Closed = target.Closed;
        return pl;
    }

    private static (double StartRad, double EndRad) NormalizeArcRadians(double startDeg, double endDeg)
    {
        double span = endDeg - startDeg;
        if (Math.Abs(span) >= 360.0)
            throw new CadBridgeException(CadBridgeErrorCodes.InvalidRequest, "Arc span must be < 360°.");
        if (span < 0) (startDeg, endDeg) = (endDeg, startDeg);
        return (startDeg * Math.PI / 180.0, endDeg * Math.PI / 180.0);
    }

    private static bool TryGetObjectId(Database db, string handleHex, out ObjectId oid)
    {
        oid = ObjectId.Null;
        return long.TryParse(handleHex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long hv)
               && db.TryGetObjectId(new Handle(hv), out oid);
    }

    private static Point3d ToWorld(CadPoint2 p) => new(p.X, p.Y, 0);
}
