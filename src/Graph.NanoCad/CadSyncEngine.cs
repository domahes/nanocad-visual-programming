using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using Graph.CadBridge;
using Graph.Core;
using HostMgd.ApplicationServices;
using Teigha.DatabaseServices;
using Teigha.Geometry;

namespace Graph.NanoCad;

/// <summary>Entity-level BIM metadata + logical type stored in ExtensionDictionary/NVP_BIM_V1 Xrecord.</summary>
internal sealed record EntityBimRecord(string LogicalType, CadBimMetadata? Bim)
{
    public const string XrecordName = "NVP_BIM_V1";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static void WriteInTransaction(Entity entity, Transaction tr, EntityBimRecord record)
    {
        if (entity.ExtensionDictionary.IsNull)
            entity.CreateExtensionDictionary();
        var dict = (DBDictionary)tr.GetObject(entity.ExtensionDictionary, OpenMode.ForWrite);
        Xrecord xrec;
        if (dict.Contains(XrecordName))
        {
            xrec = (Xrecord)tr.GetObject(dict.GetAt(XrecordName), OpenMode.ForWrite);
        }
        else
        {
            xrec = new Xrecord();
            dict.SetAt(XrecordName, xrec);
            tr.AddNewlyCreatedDBObject(xrec, true);
        }
        string json = JsonSerializer.Serialize(record, JsonOptions);
        var buf = new ResultBuffer();
        for (int i = 0; i < json.Length; i += 200)
            buf.Add(new TypedValue((int)DxfCode.Text, json.Substring(i, Math.Min(200, json.Length - i))));
        xrec.Data = buf;
    }

    public static EntityBimRecord? ReadFromTransaction(Entity entity, Transaction tr)
    {
        if (entity.ExtensionDictionary.IsNull) return null;
        if (tr.GetObject(entity.ExtensionDictionary, OpenMode.ForRead, false) is not DBDictionary dict)
            return null;
        if (!dict.Contains(XrecordName)) return null;
        if (tr.GetObject(dict.GetAt(XrecordName), OpenMode.ForRead, false) is not Xrecord xrec)
            return null;
        var data = xrec.Data;
        if (data == null) return null;
        var parts = new List<string>();
        foreach (var tv in data.AsArray())
            if (tv.TypeCode == (int)DxfCode.Text && tv.Value is string s) parts.Add(s);
        if (parts.Count == 0) return null;
        try { return JsonSerializer.Deserialize<EntityBimRecord>(string.Concat(parts), JsonOptions); }
        catch { return null; }
    }
}

/// <summary>Transactional diff-based sync engine updating linked 2D/3D/BIM DWG entities in-place without duplicates.</summary>
internal static class CadSyncEngine
{
    private static string LayerOf(BimMetadata? bim, string fallback) =>
        bim != null && !string.IsNullOrWhiteSpace(bim.Layer) ? bim.Layer : fallback;

    private static CadBimMetadata? ToCadBim(BimMetadata? bim) =>
        bim == null ? null : new CadBimMetadata(bim.Category, bim.Mark, bim.Material, bim.Level);

    public static IReadOnlyList<CadSyncEntity> FromPlan(CadPlan plan, string layer = "0")
    {
        var list = new List<CadSyncEntity>(plan.Count);
        foreach (var l in plan.Lines)
            list.Add(new CadSyncEntity(l.Id, "Line", LayerOf(l.Bim, layer),
                Start: new CadPoint2(l.Start.X, l.Start.Y),
                End: new CadPoint2(l.End.X, l.End.Y),
                Bim: ToCadBim(l.Bim)));
        foreach (var c in plan.Circles)
            list.Add(new CadSyncEntity(c.Id, "Circle", LayerOf(c.Bim, layer),
                Center: new CadPoint2(c.Center.X, c.Center.Y),
                Radius: c.Radius,
                Bim: ToCadBim(c.Bim)));
        foreach (var a in plan.Arcs)
            list.Add(new CadSyncEntity(a.Source.Id, "Arc", LayerOf(a.Source.Bim, layer),
                Center: new CadPoint2(a.Source.Center.X, a.Source.Center.Y),
                Radius: a.Source.Radius,
                StartAngleDeg: a.StartRadians * 180.0 / Math.PI,
                EndAngleDeg: a.EndRadians * 180.0 / Math.PI,
                Bim: ToCadBim(a.Source.Bim)));
        foreach (var p in plan.Polylines)
            list.Add(new CadSyncEntity(p.Id, "Polyline", LayerOf(p.Bim, layer),
                Points: p.Points.Select(pt => new CadPoint2(pt.X, pt.Y)).ToArray(),
                Closed: p.Closed,
                Bim: ToCadBim(p.Bim)));
        foreach (var l3 in plan.Lines3D)
            list.Add(new CadSyncEntity(l3.Id, "Line3D", LayerOf(l3.Bim, layer),
                Start3: new CadPoint3(l3.Start.X, l3.Start.Y, l3.Start.Z),
                End3: new CadPoint3(l3.End.X, l3.End.Y, l3.End.Z),
                Bim: ToCadBim(l3.Bim)));
        foreach (var p3 in plan.Polylines3D)
            list.Add(new CadSyncEntity(p3.Id, "Polyline3D", LayerOf(p3.Bim, layer),
                Points3: p3.Points.Select(pt => new CadPoint3(pt.X, pt.Y, pt.Z)).ToArray(),
                Closed: p3.Closed,
                Bim: ToCadBim(p3.Bim)));
        foreach (var b in plan.Boxes3D)
            list.Add(new CadSyncEntity(b.Id, "Box3D", LayerOf(b.Bim, layer),
                Origin3: new CadPoint3(b.Origin.X, b.Origin.Y, b.Origin.Z),
                Width: b.Width, Depth: b.Depth, Height: b.Height,
                Bim: ToCadBim(b.Bim)));
        foreach (var e in plan.Extrusions3D)
            list.Add(new CadSyncEntity(e.Id, "Extrusion3D", LayerOf(e.Bim, layer),
                Points: e.Profile.Select(pt => new CadPoint2(pt.X, pt.Y)).ToArray(),
                Closed: true,
                Elevation: e.Elevation,
                Height: e.Height,
                Bim: ToCadBim(e.Bim)));
        foreach (var sp in plan.Splines)
            list.Add(new CadSyncEntity(sp.Id, "Spline", LayerOf(sp.Bim, layer),
                Points: sp.ControlPoints.Select(pt => new CadPoint2(pt.X, pt.Y)).ToArray(),
                Closed: sp.Closed,
                Bim: ToCadBim(sp.Bim)));
        foreach (var a3 in plan.Arcs3D)
            list.Add(new CadSyncEntity(a3.Id, "Arc3D", LayerOf(a3.Bim, layer),
                Points3: a3.SamplePoints(24).Select(pt => new CadPoint3(pt.X, pt.Y, pt.Z)).ToArray(),
                Closed: false,
                Bim: ToCadBim(a3.Bim)));
        foreach (var so in plan.Solids3D)
            list.Add(ToSyncSolid(so, LayerOf(so.Bim, layer)));
        foreach (var tn in plan.Texts)
            list.Add(new CadSyncEntity(tn.Id, tn.IsMultiline ? "MText" : "Text", LayerOf(tn.Bim, layer),
                Start: new CadPoint2(tn.Position.X, tn.Position.Y),
                Width: tn.Width,
                Bim: ToCadBim(tn.Bim),
                Text: tn.Content,
                TextHeight: tn.Height,
                RotationDeg: tn.RotationDeg));
        foreach (var dm in plan.Dimensions)
            list.Add(new CadSyncEntity(dm.Id, "DimensionAligned", LayerOf(dm.Bim, layer),
                Start: new CadPoint2(dm.Start.X, dm.Start.Y),
                End: new CadPoint2(dm.End.X, dm.End.Y),
                Bim: ToCadBim(dm.Bim),
                Text: dm.TextOverride,
                DimOffset: dm.Offset));
        foreach (var h in plan.Hatches)
            list.Add(new CadSyncEntity(h.Id, "Hatch", LayerOf(h.Bim, layer),
                Points: h.Boundary.Select(pt => new CadPoint2(pt.X, pt.Y)).ToArray(),
                Closed: true,
                Bim: ToCadBim(h.Bim),
                Pattern: h.Pattern,
                PatternScale: h.Scale));
        foreach (var bi in plan.Blocks)
            list.Add(new CadSyncEntity(bi.Id, "BlockInsert", LayerOf(bi.Bim, layer),
                Start: new CadPoint2(bi.Position.X, bi.Position.Y),
                Bim: ToCadBim(bi.Bim),
                RotationDeg: bi.RotationDeg,
                PatternScale: bi.Scale,
                BlockName: bi.BlockName,
                Attributes: bi.Attributes.Count > 0 ? new Dictionary<string, string>(bi.Attributes, StringComparer.OrdinalIgnoreCase) : null));
        return list;
    }

    internal static CadSyncEntity ToSyncSolid(SolidOp3 so, string layer)
    {
        var ops = new List<CadSyncEntity>();
        foreach (var op in so.Operands)
        {
            if (op is Box3 b)
                ops.Add(new CadSyncEntity(b.Id, "Box3D", layer,
                    Origin3: new CadPoint3(b.Origin.X, b.Origin.Y, b.Origin.Z),
                    Width: b.Width, Depth: b.Depth, Height: b.Height));
            else if (op is Extrusion3 e)
                ops.Add(new CadSyncEntity(e.Id, "Extrusion3D", layer,
                    Points: e.Profile.Select(pt => new CadPoint2(pt.X, pt.Y)).ToArray(),
                    Closed: true, Elevation: e.Elevation, Height: e.Height));
            else if (op is SolidOp3 sub)
                ops.Add(ToSyncSolid(sub, layer));
        }
        return new CadSyncEntity(so.Id, "SolidOp3D", layer,
            Points: so.ProfileA?.Select(pt => new CadPoint2(pt.X, pt.Y)).ToArray(),
            Closed: true,
            Elevation: so.ElevationA,
            Height: Math.Abs(so.ElevationB - so.ElevationA),
            Bim: so.Bim == null ? null : new CadBimMetadata(so.Bim.Category, so.Bim.Mark, so.Bim.Material, so.Bim.Level),
            SolidOp: so.Operation.ToString(),
            BoundsMin3: new CadPoint3(so.BoundsMin.X, so.BoundsMin.Y, so.BoundsMin.Z),
            BoundsMax3: new CadPoint3(so.BoundsMax.X, so.BoundsMax.Y, so.BoundsMax.Z),
            Operands: ops.Count > 0 ? ops : null);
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
        int failAfterIndex = -1,
        bool skipConflicts = false)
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
        if (plan.ConflictCount > 0 && !overwriteConflicts && !skipConflicts)
        {
            tr.Abort();
            throw new CadBridgeException(CadBridgeErrorCodes.ManualEditConflict,
                $"Обнаружено конфликтов ручной правки: {plan.ConflictCount}. Используйте NVPSYNCFORCE для явной перезаписи.");
        }

        var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
        var model = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);
        var previousBindingsByKey = state.Bindings
            .Where(b => string.Equals(b.GraphKey, graphKey, StringComparison.Ordinal))
            .ToDictionary(b => b.OutputId, StringComparer.Ordinal);
        var nextBindings = state.Bindings
            .Where(b => !string.Equals(b.GraphKey, graphKey, StringComparison.Ordinal))
            .ToList();
        var pausedHandles = new List<string>();

        int created = 0, updated = 0, deleted = 0, unchanged = 0, opIndex = 0;
        var now = DateTimeOffset.UtcNow;

        foreach (var change in plan.Changes)
        {
            if (failAfterIndex >= 0 && opIndex == failAfterIndex)
                throw new InvalidOperationException("Simulated mid-transaction failure.");

            if (change.Action == "conflict" && !overwriteConflicts && skipConflicts)
            {
                if (previousBindingsByKey.TryGetValue(change.OutputId, out var prev))
                    nextBindings.Add(prev);
                if (change.Handle != null) pausedHandles.Add(change.Handle);
                continue;
            }

            if (change.Action == "unchanged" && change.Target != null && change.Handle != null)
            {
                nextBindings.Add(new CadObjectBinding(graphKey, change.OutputId, change.Handle, change.EntityType,
                    CadGeometryFingerprint.Compute(change.Target), now));
                unchanged++;
            }
            else if (change.Action == "create" && change.Target != null)
            {
                string layerName = string.IsNullOrWhiteSpace(change.Target.Layer) ? "0" : change.Target.Layer;
                EnsureLayerExists(db, tr, layerName);
                var createdEntity = CreateEntity(db, tr, model, change.Target, layerName);
                if (createdEntity.Database == null || createdEntity.ObjectId.IsNull)
                {
                    model.AppendEntity(createdEntity);
                    tr.AddNewlyCreatedDBObject(createdEntity, true);
                }
                AttachBlockAttributes(createdEntity, tr, change.Target);
                if (NeedsBimRecord(change.Target))
                    EntityBimRecord.WriteInTransaction(createdEntity, tr, new EntityBimRecord(change.Target.Type, change.Target.Bim));
                string handle = createdEntity.Handle.ToString();
                nextBindings.Add(new CadObjectBinding(graphKey, change.OutputId, handle, change.EntityType,
                    CadGeometryFingerprint.Compute(change.Target), now));
                created++;
                opIndex++;
            }
            else if ((change.Action == "update" || (change.Action == "conflict" && change.Target != null)) && change.Target != null && change.Handle != null)
            {
                string layerName = string.IsNullOrWhiteSpace(change.Target.Layer) ? "0" : change.Target.Layer;
                EnsureLayerExists(db, tr, layerName);
                string finalHandle = UpdateOrReplace(db, tr, model, change.Handle, change.Target, layerName);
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
        string status = pausedHandles.Count > 0 ? "partial_conflicts" : "applied";
        return new CadApplyResult(
            requestId, docId, graphKey, status,
            created, updated, deleted, unchanged, pausedHandles.Count,
            CountModelEntities(db),
            state.Bindings.Where(b => string.Equals(b.GraphKey, graphKey, StringComparison.Ordinal)).ToArray(),
            pausedHandles.Count > 0 ? $"Пауза на конфликтных Handle: {string.Join(", ", pausedHandles)}." : null,
            pausedHandles.Count > 0 ? pausedHandles.ToArray() : null);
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

    private static bool NeedsBimRecord(CadSyncEntity e) =>
        e.Bim != null || e.Type is "Line3D" or "Polyline3D" or "Box3D" or "Extrusion3D" or "Arc3D" or "SolidOp3D" or "BlockInsert";

    private static void EnsureLayerExists(Database db, Transaction tr, string layerName)
    {
        if (string.IsNullOrWhiteSpace(layerName) || string.Equals(layerName, "0", StringComparison.OrdinalIgnoreCase))
            return;
        var lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
        if (lt.Has(layerName)) return;
        lt.UpgradeOpen();
        var rec = new LayerTableRecord { Name = layerName };
        lt.Add(rec);
        tr.AddNewlyCreatedDBObject(rec, true);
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
            map[b.Handle] = CadReadBridge.SnapshotEntity(entity, tr);
        }
        return map;
    }

    private static string UpdateOrReplace(Database db, Transaction tr, BlockTableRecord model, string handle, CadSyncEntity target, string layerName)
    {
        if (TryGetObjectId(db, handle, out ObjectId oid) && !oid.IsErased &&
            tr.GetObject(oid, OpenMode.ForWrite, false) is Entity existing)
        {
            if (TryUpdateInPlace(existing, tr, target))
            {
                existing.Layer = layerName;
                if (NeedsBimRecord(target))
                    EntityBimRecord.WriteInTransaction(existing, tr, new EntityBimRecord(target.Type, target.Bim));
                return existing.Handle.ToString();
            }
            existing.Erase(true);
        }

        var replacement = CreateEntity(db, tr, model, target, layerName);
        if (replacement.Database == null || replacement.ObjectId.IsNull)
        {
            model.AppendEntity(replacement);
            tr.AddNewlyCreatedDBObject(replacement, true);
        }
        AttachBlockAttributes(replacement, tr, target);
        if (NeedsBimRecord(target))
            EntityBimRecord.WriteInTransaction(replacement, tr, new EntityBimRecord(target.Type, target.Bim));
        return replacement.Handle.ToString();
    }

    private static bool TryUpdateInPlace(Entity existing, Transaction tr, CadSyncEntity target)
    {
        switch (existing)
        {
            case Line line when target.Type == "Line" && target.Start != null && target.End != null:
                line.StartPoint = ToWorld(target.Start);
                line.EndPoint = ToWorld(target.End);
                return true;
            case Line line3 when target.Type == "Line3D" && target.Start3 != null && target.End3 != null:
                line3.StartPoint = ToWorld3(target.Start3);
                line3.EndPoint = ToWorld3(target.End3);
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
            case Teigha.DatabaseServices.Polyline pl when target.Type == "Polyline" && target.Points is { Count: >= 2 }:
                while (pl.NumberOfVertices > 0) pl.RemoveVertexAt(pl.NumberOfVertices - 1);
                pl.Normal = Vector3d.ZAxis;
                pl.Elevation = 0;
                for (int i = 0; i < target.Points.Count; i++)
                    pl.AddVertexAt(i, new Point2d(target.Points[i].X, target.Points[i].Y), 0, 0, 0);
                pl.Closed = target.Closed;
                return true;
            case Polyline3d pl3 when target.Type == "Polyline3D" && target.Points3 is { Count: >= 2 }:
                var vertIds = new List<ObjectId>();
                foreach (ObjectId vId in pl3) vertIds.Add(vId);
                if (vertIds.Count != target.Points3.Count) return false;
                for (int i = 0; i < vertIds.Count; i++)
                {
                    var v = (PolylineVertex3d)tr.GetObject(vertIds[i], OpenMode.ForWrite);
                    v.Position = ToWorld3(target.Points3[i]);
                }
                pl3.Closed = target.Closed;
                return true;
            case Solid3d box when target.Type == "Box3D" && target.Origin3 != null &&
                                  target.Width is > 0 && target.Depth is > 0 && target.Height is > 0:
                BuildBoxIntoSolid(box, target);
                return true;
            case Solid3d ext when target.Type == "Extrusion3D" && target.Points is { Count: >= 3 } &&
                                  target.Elevation.HasValue && target.Height is > 0:
                BuildExtrusionIntoSolid(ext, target);
                return true;
            default:
                return false;
        }
    }

    private static Entity CreateEntity(Database db, Transaction tr, BlockTableRecord model, CadSyncEntity target, string layerName)
    {
        Entity entity = target.Type switch
        {
            "Line" when target.Start != null && target.End != null =>
                new Line(ToWorld(target.Start), ToWorld(target.End)),
            "Line3D" when target.Start3 != null && target.End3 != null =>
                new Line(ToWorld3(target.Start3), ToWorld3(target.End3)),
            "Circle" when target.Center != null && target.Radius is > 0 =>
                new Circle(ToWorld(target.Center), Vector3d.ZAxis, target.Radius.Value),
            "Arc" when target.Center != null && target.Radius is > 0
                       && target.StartAngleDeg != null && target.EndAngleDeg != null =>
                BuildArc(target),
            "Polyline" when target.Points is { Count: >= 2 } =>
                BuildPolyline(target),
            "Polyline3D" when target.Points3 is { Count: >= 2 } =>
                BuildPolyline3d(target),
            "Arc3D" when target.Points3 is { Count: >= 2 } =>
                BuildPolyline3d(target),
            "Spline" when target.Points is { Count: >= 2 } =>
                BuildSpline(target),
            "Box3D" when target.Origin3 != null && target.Width is > 0 && target.Depth is > 0 && target.Height is > 0 =>
                CreateBoxSolid(db, target),
            "Extrusion3D" when target.Points is { Count: >= 3 } && target.Elevation.HasValue && target.Height is > 0 =>
                CreateExtrusionSolid(db, target),
            "SolidOp3D" =>
                CreateSolidOp(db, target),
            "Text" when target.Start != null =>
                BuildDbText(target),
            "MText" when target.Start != null =>
                BuildMText(target),
            "DimensionAligned" when target.Start != null && target.End != null =>
                BuildAlignedDim(db, target),
            "Hatch" when target.Points is { Count: >= 3 } =>
                BuildHatch(db, target),
            "BlockInsert" when target.Start != null && !string.IsNullOrWhiteSpace(target.BlockName) =>
                BuildBlockReference(db, tr, target),
            _ => throw new CadBridgeException(CadBridgeErrorCodes.InvalidRequest,
                $"Unsupported or invalid sync entity '{target.OutputId}' ({target.Type}).")
        };
        if (entity is not Solid3d && entity is not BlockReference && entity is not Teigha.DatabaseServices.Hatch)
            entity.SetDatabaseDefaults(db);
        entity.Layer = layerName;
        return entity;
    }

    private static Entity BuildSpline(CadSyncEntity target)
    {
        var pts = new Point3dCollection();
        foreach (var p in target.Points!) pts.Add(ToWorld(p));
        if (target.Closed && target.Points.Count >= 3)
            pts.Add(ToWorld(target.Points[0]));
        return new Spline(pts, Math.Min(3, pts.Count - 1), 0.0);
    }

    private static Entity BuildDbText(CadSyncEntity target)
    {
        var txt = new DBText
        {
            Position = ToWorld(target.Start!),
            TextString = target.Text ?? "",
            Height = Math.Max(0.1, target.TextHeight ?? 2.5),
            Rotation = (target.RotationDeg ?? 0) * Math.PI / 180.0
        };
        return txt;
    }

    private static Entity BuildMText(CadSyncEntity target)
    {
        var mtxt = new MText
        {
            Location = ToWorld(target.Start!),
            Contents = target.Text ?? "",
            TextHeight = Math.Max(0.1, target.TextHeight ?? 2.5),
            Width = Math.Max(0, target.Width ?? 0)
        };
        return mtxt;
    }

    private static Entity BuildAlignedDim(Database db, CadSyncEntity target)
    {
        var a = ToWorld(target.Start!);
        var b = ToWorld(target.End!);
        var dir = b - a;
        var perp = dir.Length > 1e-9 ? new Vector3d(-dir.Y, dir.X, 0).GetNormal() : Vector3d.YAxis;
        var dimPt = a + dir * 0.5 + perp * (target.DimOffset ?? 10.0);
        return new AlignedDimension(a, b, dimPt, target.Text ?? "", db.Dimstyle);
    }

    private static Entity BuildHatch(Database db, CadSyncEntity target)
    {
        var hatch = new Teigha.DatabaseServices.Hatch();
        hatch.SetDatabaseDefaults(db);
        string pat = string.IsNullOrWhiteSpace(target.Pattern) ? "ANSI31" : target.Pattern!;
        hatch.SetHatchPattern(HatchPatternType.PreDefined, pat);
        if (!string.Equals(pat, "SOLID", StringComparison.OrdinalIgnoreCase))
            hatch.PatternScale = Math.Max(0.01, target.PatternScale ?? 1.0);
        var pts = new Point2dCollection();
        var bulges = new DoubleCollection();
        foreach (var p in target.Points!)
        {
            pts.Add(new Point2d(p.X, p.Y));
            bulges.Add(0.0);
        }
        pts.Add(new Point2d(target.Points[0].X, target.Points[0].Y));
        bulges.Add(0.0);
        hatch.AppendLoop(HatchLoopTypes.External, pts, bulges);
        hatch.EvaluateHatch(true);
        return hatch;
    }

    private static Entity BuildBlockReference(Database db, Transaction tr, CadSyncEntity target)
    {
        var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
        string name = target.BlockName!.Trim();
        ObjectId btrId;
        if (bt.Has(name))
        {
            btrId = bt[name];
        }
        else
        {
            bt.UpgradeOpen();
            var btr = new BlockTableRecord { Name = name, Origin = Point3d.Origin };
            btrId = bt.Add(btr);
            tr.AddNewlyCreatedDBObject(btr, true);
            var marker = new Circle(Point3d.Origin, Vector3d.ZAxis, 1.0);
            marker.SetDatabaseDefaults(db);
            btr.AppendEntity(marker);
            tr.AddNewlyCreatedDBObject(marker, true);
            if (target.Attributes != null)
            {
                double yOff = 1.5;
                foreach (var kv in target.Attributes)
                {
                    var attDef = new AttributeDefinition(new Point3d(1.5, yOff, 0), kv.Value ?? "", kv.Key, kv.Key, db.Textstyle)
                    {
                        Height = 1.5
                    };
                    btr.AppendEntity(attDef);
                    tr.AddNewlyCreatedDBObject(attDef, true);
                    yOff += 2.0;
                }
            }
        }
        var br = new BlockReference(ToWorld(target.Start!), btrId)
        {
            Rotation = (target.RotationDeg ?? 0) * Math.PI / 180.0
        };
        double sc = Math.Max(0.001, target.PatternScale ?? 1.0);
        br.ScaleFactors = new Scale3d(sc, sc, sc);
        br.SetDatabaseDefaults(db);
        return br;
    }

    private static void AttachBlockAttributes(Entity created, Transaction tr, CadSyncEntity target)
    {
        if (created is not BlockReference br || target.Attributes == null || target.Attributes.Count == 0) return;
        if (tr.GetObject(br.BlockTableRecord, OpenMode.ForRead) is not BlockTableRecord btr) return;
        foreach (ObjectId id in btr)
        {
            if (tr.GetObject(id, OpenMode.ForRead) is AttributeDefinition ad && !ad.Constant)
            {
                using var ar = new AttributeReference();
                ar.SetAttributeFromBlock(ad, br.BlockTransform);
                if (target.Attributes.TryGetValue(ad.Tag, out string? val))
                    ar.TextString = val ?? "";
                br.AttributeCollection.AppendAttribute(ar);
                tr.AddNewlyCreatedDBObject(ar, true);
            }
        }
    }

    internal static Solid3d CreateSolidOp(Database? db, CadSyncEntity target)
    {
        if (target.Operands is { Count: 2 } ops &&
            target.SolidOp is "Union" or "Subtract" or "Intersect")
        {
            try
            {
                var sa = BuildOperandSolid(db, ops[0]);
                using var sb = BuildOperandSolid(db, ops[1]);
                var opType = target.SolidOp switch
                {
                    "Union" => BooleanOperationType.BoolUnite,
                    "Subtract" => BooleanOperationType.BoolSubtract,
                    _ => BooleanOperationType.BoolIntersect
                };
                sa.BooleanOperation(opType, sb);
                return sa;
            }
            catch
            {
                // Fallback to exact AABB solid if host solid kernel rejects degenerate operand.
            }
        }
        var min = target.BoundsMin3 ?? new CadPoint3(0, 0, 0);
        var max = target.BoundsMax3 ?? new CadPoint3(min.X + 1, min.Y + 1, min.Z + 1);
        return CreateBoxSolid(db, new CadSyncEntity(target.OutputId, "Box3D", target.Layer,
            Origin3: min,
            Width: Math.Max(0.01, max.X - min.X),
            Depth: Math.Max(0.01, max.Y - min.Y),
            Height: Math.Max(0.01, max.Z - min.Z)));
    }

    private static Solid3d BuildOperandSolid(Database? db, CadSyncEntity op) => op.Type switch
    {
        "Box3D" => CreateBoxSolid(db, op),
        "Extrusion3D" => CreateExtrusionSolid(db, op),
        "SolidOp3D" => CreateSolidOp(db, op),
        _ => throw new CadBridgeException(CadBridgeErrorCodes.InvalidRequest, $"Unsupported solid operand '{op.Type}'.")
    };

    internal static Solid3d CreateBoxSolid(Database? db, CadSyncEntity target)
    {
        var solid = new Solid3d();
        if (db != null) solid.SetDatabaseDefaults(db);
        BuildBoxIntoSolid(solid, target);
        return solid;
    }

    private static void BuildBoxIntoSolid(Solid3d solid, CadSyncEntity target)
    {
        double w = target.Width!.Value, d = target.Depth!.Value, h = target.Height!.Value;
        var o = target.Origin3!;
        // nanoCAD's Solid3d.CreateBox preserves prior TransformBy offsets on in-place updates;
        // extruding an explicit world-elevation rectangle keeps bounds exact across updates.
        using var profile = new Teigha.DatabaseServices.Polyline(4)
        {
            Normal = Vector3d.ZAxis,
            Elevation = o.Z
        };
        profile.AddVertexAt(0, new Point2d(o.X, o.Y), 0, 0, 0);
        profile.AddVertexAt(1, new Point2d(o.X + w, o.Y), 0, 0, 0);
        profile.AddVertexAt(2, new Point2d(o.X + w, o.Y + d), 0, 0, 0);
        profile.AddVertexAt(3, new Point2d(o.X, o.Y + d), 0, 0, 0);
        profile.Closed = true;
        var curves = new DBObjectCollection { profile };
        using var regions = Region.CreateFromCurves(curves);
        if (regions.Count == 0)
            throw new CadBridgeException(CadBridgeErrorCodes.InvalidRequest,
                $"Не удалось построить контур Box3D '{target.OutputId}'.");
        using var region = (Region)regions[0];
        solid.Extrude(region, h, 0);
    }

    internal static Solid3d CreateExtrusionSolid(Database? db, CadSyncEntity target)
    {
        var solid = new Solid3d();
        if (db != null) solid.SetDatabaseDefaults(db);
        BuildExtrusionIntoSolid(solid, target);
        return solid;
    }

    private static void BuildExtrusionIntoSolid(Solid3d solid, CadSyncEntity target)
    {
        using var profile = new Teigha.DatabaseServices.Polyline(target.Points!.Count)
        {
            Normal = Vector3d.ZAxis,
            Elevation = target.Elevation!.Value
        };
        for (int i = 0; i < target.Points.Count; i++)
            profile.AddVertexAt(i, new Point2d(target.Points[i].X, target.Points[i].Y), 0, 0, 0);
        profile.Closed = true;
        var curves = new DBObjectCollection { profile };
        using var regions = Region.CreateFromCurves(curves);
        if (regions.Count == 0)
            throw new CadBridgeException(CadBridgeErrorCodes.InvalidRequest,
                $"Не удалось построить область для выдавливания '{target.OutputId}'.");
        using var region = (Region)regions[0];
        solid.Extrude(region, target.Height!.Value, 0);
    }

    private static Arc BuildArc(CadSyncEntity target)
    {
        var (sr, er) = NormalizeArcRadians(target.StartAngleDeg!.Value, target.EndAngleDeg!.Value);
        return new Arc(ToWorld(target.Center!), Vector3d.ZAxis, target.Radius!.Value, sr, er);
    }

    private static Teigha.DatabaseServices.Polyline BuildPolyline(CadSyncEntity target)
    {
        var pl = new Teigha.DatabaseServices.Polyline(target.Points!.Count) { Normal = Vector3d.ZAxis, Elevation = 0 };
        for (int i = 0; i < target.Points.Count; i++)
            pl.AddVertexAt(i, new Point2d(target.Points[i].X, target.Points[i].Y), 0, 0, 0);
        pl.Closed = target.Closed;
        return pl;
    }

    private static Polyline3d BuildPolyline3d(CadSyncEntity target)
    {
        var pts = new Point3dCollection();
        foreach (var p in target.Points3!) pts.Add(ToWorld3(p));
        return new Polyline3d(Poly3dType.SimplePoly, pts, target.Closed);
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
    private static Point3d ToWorld3(CadPoint3 p) => new(p.X, p.Y, p.Z);
}
