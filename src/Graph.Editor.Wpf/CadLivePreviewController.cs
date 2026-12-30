using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Graph.CadBridge;
using Graph.Core;

namespace Graph.Editor.Wpf;

internal enum CadLiveState
{
    Off,
    Connecting,
    Connected,
    PausedDocumentChanged,
    Disconnected
}

internal sealed record CadLiveSnapshot(
    CadLiveState State,
    string? DocumentId,
    string? DocumentName,
    int EntityCount,
    int Generation,
    double LastLatencyMs,
    int ModelEntityCount,
    int DbMod,
    string? ErrorMessage,
    bool AutoSyncEnabled = false,
    IReadOnlyList<string>? PausedConflictHandles = null,
    int LastSyncCreated = 0,
    int LastSyncUpdated = 0)
{
    public static readonly CadLiveSnapshot Off = new(
        CadLiveState.Off, null, null, 0, 0, 0, 0, 0, null);
}

internal static class CadContextMapper
{
    public static CadContextSnapshot FromSnapshots(
        CadSelectionSnapshot? selection,
        CadSelectionSnapshot? model,
        long revision)
    {
        string docId = model?.DocumentId ?? selection?.DocumentId ?? "";
        string docName = model?.DocumentName ?? selection?.DocumentName ?? "";
        var selItems = selection?.Entities.Select(ToEntityData).ToArray() ?? Array.Empty<CadEntityData>();
        var modelItems = model?.Entities.Select(ToEntityData).ToArray() ?? Array.Empty<CadEntityData>();
        return new CadContextSnapshot(docId, docName, revision, selItems, modelItems);
    }

    public static CadEntityData ToEntityData(CadEntitySnapshot s)
    {
        BimMetadata? bim = s.Bim == null
            ? null
            : new BimMetadata(s.Bim.Category, s.Bim.Mark, s.Bim.Material, s.Bim.Level,
                string.IsNullOrWhiteSpace(s.Layer) ? "0" : s.Layer);

        object? geom = s.Type switch
        {
            "Line" when s.Start != null && s.End != null =>
                new Segment(s.Handle, new Point2(s.Start.X, s.Start.Y), new Point2(s.End.X, s.End.Y), bim),
            "Circle" when s.Center != null && s.Radius is > 0 =>
                new Circle2(s.Handle, new Point2(s.Center.X, s.Center.Y), s.Radius.Value, bim),
            "Arc" when s.Center != null && s.Radius is > 0 && s.StartAngleDeg != null && s.EndAngleDeg != null =>
                new Arc2(s.Handle, new Point2(s.Center.X, s.Center.Y), s.Radius.Value,
                    s.StartAngleDeg.Value, s.EndAngleDeg.Value, bim),
            "Polyline" when s.Points is { Count: >= 2 } =>
                new Polyline2(s.Handle, s.Points.Select(p => new Point2(p.X, p.Y)).ToArray(), s.Closed ?? false, bim),
            "Line3D" when s.Start3 != null && s.End3 != null =>
                new Segment3(s.Handle,
                    new Point3(s.Start3.X, s.Start3.Y, s.Start3.Z),
                    new Point3(s.End3.X, s.End3.Y, s.End3.Z), bim),
            "Polyline3D" when s.Points3 is { Count: >= 2 } =>
                new Polyline3(s.Handle, s.Points3.Select(p => new Point3(p.X, p.Y, p.Z)).ToArray(), s.Closed ?? false, bim),
            "Box3D" when s.BoundsMin != null && s.BoundsMax != null =>
                new Box3(s.Handle,
                    new Point3(s.BoundsMin.X, s.BoundsMin.Y, s.BoundsMin.Z),
                    s.BoundsMax.X - s.BoundsMin.X,
                    s.BoundsMax.Y - s.BoundsMin.Y,
                    s.BoundsMax.Z - s.BoundsMin.Z, bim),
            _ => null
        };

        return new CadEntityData(
            s.Handle,
            s.Type,
            s.Layer,
            s.Length ?? 0,
            s.Area ?? 0,
            s.Volume ?? 0,
            geom,
            bim,
            s.ColorIndex);
    }
}

/// <summary>
/// Manages debounced, coalesced live TransientManager preview frames sent directly
/// from Graph.Editor.Wpf to nanoCAD over the Named Pipe bridge (read/preview only).
/// </summary>
internal sealed class CadLivePreviewController : IDisposable
{
    private readonly string _pipeName;
    private readonly int _debounceMs;
    private readonly int _syncDebounceMs;
    private readonly int _leaseMs;
    private readonly int _colorIndex;
    private readonly int _connectTimeoutMs;
    private readonly int _requestTimeoutMs;
    private readonly CadBridgeClient _client;
    private readonly object _sync = new();

    private CancellationTokenSource? _sessionCts;
    private Timer? _debounceTimer;
    private Timer? _syncDebounceTimer;
    private Timer? _leaseTimer;
    private IReadOnlyList<CadPreviewEntity>? _pendingEntities;
    private IReadOnlyList<CadPreviewEntity>? _lastSentEntities;
    private bool _hasPending;
    private bool _isFlushing;
    private bool _autoSyncEnabled;
    private bool _hasPendingSync;
    private bool _isSyncFlushing;
    private string? _pendingSyncGraphKey;
    private long _pendingSyncRevision;
    private bool _pendingSyncOverwrite;
    private IReadOnlyList<CadSyncEntity>? _pendingSyncEntities;
    private long _lastSyncedRevision = -1;
    private string? _lastSyncedGraphKey;
    private IReadOnlyList<string>? _pausedConflictHandles;
    private int _lastSyncCreated;
    private int _lastSyncUpdated;
    private bool _disposed;
    private string? _boundDocId;
    private string? _boundDocName;
    private long _contextRevision;
    private long _eventSequence;
    private IReadOnlyList<string> _cachedLayers = Array.Empty<string>();
    private CadLiveSnapshot _snapshot = CadLiveSnapshot.Off;
    private int _sentFrameCount;

    public event Action<CadLiveSnapshot>? StateChanged;
    public event Action<CadContextSnapshot>? ContextUpdated;
    public event Action<IReadOnlyList<CadBridgeEvent>>? CadEventsReceived;
    public event Action<string>? DwgNodeSelected;

    public IReadOnlyList<string> CachedLayers
    {
        get { lock (_sync) return _cachedLayers; }
    }

    public CadLiveSnapshot Snapshot
    {
        get { lock (_sync) return _snapshot; }
    }

    public int SentFrameCount => Volatile.Read(ref _sentFrameCount);
    public string PipeName => _pipeName;

    public CadLivePreviewController(
        string? pipeName = null,
        int debounceMs = 60,
        int leaseMs = 15000,
        int colorIndex = 4,
        int connectTimeoutMs = 1200,
        int requestTimeoutMs = 2500,
        int syncDebounceMs = 300)
    {
        _pipeName = string.IsNullOrWhiteSpace(pipeName)
            ? (Environment.GetEnvironmentVariable("NVP_CAD_PIPE") ?? CadBridgeConstants.DefaultPipeName)
            : pipeName;
        _debounceMs = Math.Max(0, debounceMs);
        _syncDebounceMs = Math.Max(0, syncDebounceMs);
        _leaseMs = Math.Max(0, leaseMs);
        _colorIndex = colorIndex is >= 1 and <= 255 ? colorIndex : 4;
        _connectTimeoutMs = Math.Max(100, connectTimeoutMs);
        _requestTimeoutMs = Math.Max(200, requestTimeoutMs);
        _client = new CadBridgeClient(_pipeName, _connectTimeoutMs, _requestTimeoutMs);
    }

    public static IReadOnlyList<CadSyncEntity> ToSyncEntities(GraphResult? result)
    {
        if (result == null) return Array.Empty<CadSyncEntity>();
        EnsureNoNewRecipes(result);
        static string LayerOf(BimMetadata? b) => b != null && !string.IsNullOrWhiteSpace(b.Layer) ? b.Layer : "0";
        static CadBimMetadata? ToCadBim(BimMetadata? b) => b == null ? null : new CadBimMetadata(b.Category, b.Mark, b.Material, b.Level);

        var list = new List<CadSyncEntity>();
        foreach (var l in result.Lines)
            list.Add(new CadSyncEntity(l.Id, "Line", LayerOf(l.Bim),
                Start: new CadPoint2(l.Start.X, l.Start.Y), End: new CadPoint2(l.End.X, l.End.Y), Bim: ToCadBim(l.Bim)));
        foreach (var c in result.Circles)
            list.Add(new CadSyncEntity(c.Id, "Circle", LayerOf(c.Bim),
                Center: new CadPoint2(c.Center.X, c.Center.Y), Radius: c.Radius, Bim: ToCadBim(c.Bim)));
        foreach (var a in result.Arcs)
            list.Add(new CadSyncEntity(a.Id, "Arc", LayerOf(a.Bim),
                Center: new CadPoint2(a.Center.X, a.Center.Y), Radius: a.Radius,
                StartAngleDeg: a.StartAngleDeg, EndAngleDeg: a.EndAngleDeg, Bim: ToCadBim(a.Bim)));
        foreach (var p in result.Polylines)
            list.Add(new CadSyncEntity(p.Id, "Polyline", LayerOf(p.Bim),
                Points: p.Points.Select(pt => new CadPoint2(pt.X, pt.Y)).ToArray(), Closed: p.Closed, Bim: ToCadBim(p.Bim)));
        foreach (var l3 in result.Lines3D)
            list.Add(new CadSyncEntity(l3.Id, "Line3D", LayerOf(l3.Bim),
                Start3: new CadPoint3(l3.Start.X, l3.Start.Y, l3.Start.Z),
                End3: new CadPoint3(l3.End.X, l3.End.Y, l3.End.Z), Bim: ToCadBim(l3.Bim)));
        foreach (var p3 in result.Polylines3D)
            list.Add(new CadSyncEntity(p3.Id, "Polyline3D", LayerOf(p3.Bim),
                Points3: p3.Points.Select(pt => new CadPoint3(pt.X, pt.Y, pt.Z)).ToArray(), Closed: p3.Closed, Bim: ToCadBim(p3.Bim)));
        foreach (var b in result.Boxes3D)
            list.Add(new CadSyncEntity(b.Id, "Box3D", LayerOf(b.Bim),
                Origin3: new CadPoint3(b.Origin.X, b.Origin.Y, b.Origin.Z),
                Width: b.Width, Depth: b.Depth, Height: b.Height, Bim: ToCadBim(b.Bim)));
        foreach (var e in result.Extrusions3D)
            list.Add(new CadSyncEntity(e.Id, "Extrusion3D", LayerOf(e.Bim),
                Points: e.Profile.Select(pt => new CadPoint2(pt.X, pt.Y)).ToArray(),
                Closed: true, Elevation: e.Elevation, Height: e.Height, Bim: ToCadBim(e.Bim)));
        foreach (var sp in result.Splines)
            list.Add(new CadSyncEntity(sp.Id, "Spline", LayerOf(sp.Bim),
                Points: sp.ControlPoints.Select(pt => new CadPoint2(pt.X, pt.Y)).ToArray(),
                Closed: sp.Closed, Bim: ToCadBim(sp.Bim), SplineDegree: sp.Degree, GeometryQuality: "interpolated_curve"));
        foreach (var a3 in result.Arcs3D)
            list.Add(new CadSyncEntity(a3.Id, "Arc3D", LayerOf(a3.Bim),
                Points3: a3.SamplePoints(24).Select(pt => new CadPoint3(pt.X, pt.Y, pt.Z)).ToArray(),
                Closed: false, Bim: ToCadBim(a3.Bim),
                Start3: new CadPoint3(a3.Start.X,a3.Start.Y,a3.Start.Z),
                End3: new CadPoint3(a3.End.X,a3.End.Y,a3.End.Z),
                Mid3: new CadPoint3(a3.Mid.X,a3.Mid.Y,a3.Mid.Z), GeometryQuality: "sampled_curve"));
        foreach (var so in result.Solids3D)
            list.Add(ToSyncSolid(so, LayerOf(so.Bim)));
        foreach (var tn in result.Texts)
            list.Add(new CadSyncEntity(tn.Id, tn.IsMultiline ? "MText" : "Text", LayerOf(tn.Bim),
                Start: new CadPoint2(tn.Position.X, tn.Position.Y),
                Width: tn.Width, Bim: ToCadBim(tn.Bim),
                Text: tn.Content, TextHeight: tn.Height, RotationDeg: tn.RotationDeg));
        foreach (var dm in result.Dimensions)
            list.Add(new CadSyncEntity(dm.Id, "DimensionAligned", LayerOf(dm.Bim),
                Start: new CadPoint2(dm.Start.X, dm.Start.Y),
                End: new CadPoint2(dm.End.X, dm.End.Y),
                Bim: ToCadBim(dm.Bim), Text: dm.TextOverride, DimOffset: dm.Offset));
        foreach (var h in result.Hatches)
            list.Add(new CadSyncEntity(h.Id, "Hatch", LayerOf(h.Bim),
                Points: h.Boundary.Select(pt => new CadPoint2(pt.X, pt.Y)).ToArray(),
                Closed: true, Bim: ToCadBim(h.Bim), Pattern: h.Pattern, PatternScale: h.Scale));
        foreach (var bi in result.Blocks)
            list.Add(new CadSyncEntity(bi.Id, "BlockInsert", LayerOf(bi.Bim),
                Start: new CadPoint2(bi.Position.X, bi.Position.Y),
                Bim: ToCadBim(bi.Bim), RotationDeg: bi.RotationDeg, PatternScale: bi.Scale,
                BlockName: bi.BlockName,
                Attributes: bi.Attributes.Count > 0 ? new Dictionary<string, string>(bi.Attributes, StringComparer.OrdinalIgnoreCase) : null));
        return list;
    }

    private static CadSyncEntity ToSyncSolid(SolidOp3 so, string layer)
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
            else if (so.Operation is SolidOpKind.Union or SolidOpKind.Subtract or SolidOpKind.Intersect)
                throw new GraphException("Неподдерживаемый операнд булевой операции.", "unsupported_cad_geometry", so.Id);
        }
        return new CadSyncEntity(so.Id, "SolidOp3D", layer,
            Points: so.ProfileA?.Select(pt => new CadPoint2(pt.X, pt.Y)).ToArray(),
            Closed: true, Elevation: so.ElevationA, Height: Math.Abs(so.ElevationB - so.ElevationA),
            Bim: so.Bim == null ? null : new CadBimMetadata(so.Bim.Category, so.Bim.Mark, so.Bim.Material, so.Bim.Level),
            SolidOp: so.Operation.ToString(),
            BoundsMin3: new CadPoint3(so.BoundsMin.X, so.BoundsMin.Y, so.BoundsMin.Z),
            BoundsMax3: new CadPoint3(so.BoundsMax.X, so.BoundsMax.Y, so.BoundsMax.Z),
            Operands: ops.Count > 0 ? ops : null,
            ProfileB: so.ProfileB?.Select(pt => new CadPoint2(pt.X, pt.Y)).ToArray(),
            ElevationB: so.ElevationB,
            Spine: so.Spine?.Select(pt => new CadPoint3(pt.X, pt.Y, pt.Z)).ToArray(),
            GeometryQuality: "estimated_preview_only");
    }

    public static IReadOnlyList<CadPreviewEntity> ToPreviewEntities(GraphResult? result)
    {
        if (result == null) return Array.Empty<CadPreviewEntity>();
        EnsureNoNewRecipes(result);
        int total = result.Lines.Count + result.Circles.Count + result.Arcs.Count + result.Polylines.Count +
                    result.Lines3D.Count + result.Polylines3D.Count + result.Boxes3D.Count + result.Extrusions3D.Count +
                    result.Splines.Count + result.Arcs3D.Count + result.Solids3D.Count +
                    result.Texts.Count + result.Dimensions.Count + result.Hatches.Count + result.Blocks.Count;
        if (total == 0) return Array.Empty<CadPreviewEntity>();

        var list = new List<CadPreviewEntity>(total);
        foreach (var l in result.Lines)
            list.Add(new CadPreviewEntity("Line",
                Start: new CadPoint2(l.Start.X, l.Start.Y),
                End: new CadPoint2(l.End.X, l.End.Y)));
        foreach (var c in result.Circles)
            list.Add(new CadPreviewEntity("Circle",
                Center: new CadPoint2(c.Center.X, c.Center.Y),
                Radius: c.Radius));
        foreach (var a in result.Arcs)
            list.Add(new CadPreviewEntity("Arc",
                Center: new CadPoint2(a.Center.X, a.Center.Y),
                Radius: a.Radius,
                StartAngleDeg: a.StartAngleDeg,
                EndAngleDeg: a.EndAngleDeg));
        foreach (var p in result.Polylines)
            list.Add(new CadPreviewEntity("Polyline",
                Points: p.Points.Select(pt => new CadPoint2(pt.X, pt.Y)).ToArray(),
                Closed: p.Closed));
        foreach (var l3 in result.Lines3D)
            list.Add(new CadPreviewEntity("Line3D",
                Start3: new CadPoint3(l3.Start.X, l3.Start.Y, l3.Start.Z),
                End3: new CadPoint3(l3.End.X, l3.End.Y, l3.End.Z)));
        foreach (var p3 in result.Polylines3D)
            list.Add(new CadPreviewEntity("Polyline3D",
                Points3: p3.Points.Select(pt => new CadPoint3(pt.X, pt.Y, pt.Z)).ToArray(),
                Closed: p3.Closed));
        foreach (var b in result.Boxes3D)
            list.Add(new CadPreviewEntity("Box3D",
                Origin3: new CadPoint3(b.Origin.X, b.Origin.Y, b.Origin.Z),
                Width: b.Width, Depth: b.Depth, Height: b.Height));
        foreach (var e in result.Extrusions3D)
            list.Add(new CadPreviewEntity("Extrusion3D",
                Points: e.Profile.Select(pt => new CadPoint2(pt.X, pt.Y)).ToArray(),
                Closed: true, Elevation: e.Elevation, Height: e.Height));
        foreach (var sp in result.Splines)
            list.Add(new CadPreviewEntity("Spline",
                Points: sp.ControlPoints.Select(pt => new CadPoint2(pt.X, pt.Y)).ToArray(), Closed: sp.Closed));
        foreach (var a3 in result.Arcs3D)
            list.Add(new CadPreviewEntity("Arc3D",
                Points3: a3.SamplePoints(24).Select(pt => new CadPoint3(pt.X, pt.Y, pt.Z)).ToArray()));
        foreach (var so in result.Solids3D)
            list.Add(new CadPreviewEntity("SolidOp3D",
                // Do not send AABB extents: a legacy bridge would otherwise
                // draw a misleading substitute. Updated hosts use SolidRecipe.
                SolidRecipe: ToSyncSolid(so, "0")));
        foreach (var tn in result.Texts)
            list.Add(new CadPreviewEntity("Text",
                Start: new CadPoint2(tn.Position.X, tn.Position.Y),
                Text: tn.Content, TextHeight: tn.Height, RotationDeg: tn.RotationDeg));
        foreach (var dm in result.Dimensions)
            list.Add(new CadPreviewEntity("DimensionAligned",
                Start: new CadPoint2(dm.Start.X, dm.Start.Y),
                End: new CadPoint2(dm.End.X, dm.End.Y)));
        foreach (var h in result.Hatches)
            list.Add(new CadPreviewEntity("Hatch",
                Points: h.Boundary.Select(pt => new CadPoint2(pt.X, pt.Y)).ToArray(), Closed: true));
        foreach (var bi in result.Blocks)
            list.Add(new CadPreviewEntity("BlockInsert",
                Start: new CadPoint2(bi.Position.X, bi.Position.Y), BlockName: bi.BlockName));
        return list;
    }

    public async Task<CadLiveSnapshot> EnableAsync(GraphResult? initialResult, CancellationToken ct = default)
    {
        CancellationTokenSource sessionCts;
        lock (_sync)
        {
            if (_disposed) return _snapshot;
            StopTimersLocked();
            _sessionCts?.Cancel();
            _sessionCts?.Dispose();
            sessionCts = new CancellationTokenSource();
            _sessionCts = sessionCts;
            _pendingEntities = null;
            _hasPending = false;
            _isFlushing = false;
            _boundDocId = null;
            _boundDocName = null;
        }
        Publish(new CadLiveSnapshot(CadLiveState.Connecting, null, null, 0, 0, 0, 0, 0, null));

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, sessionCts.Token);
        try
        {
            _ = await _client.PingAsync(linked.Token).ConfigureAwait(false);
            var doc = await _client.GetDocumentAsync(null, linked.Token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(doc.DocumentId))
            {
                return Publish(new CadLiveSnapshot(
                    CadLiveState.Disconnected, null, null, 0, 0, 0, 0, 0,
                    "Нет активного чертежа в nanoCAD"));
            }

            var entities = ToPreviewEntities(initialResult);
            var sw = Stopwatch.StartNew();
            var status = await _client.ShowPreviewAsync(entities, doc.DocumentId, _colorIndex, _leaseMs, linked.Token).ConfigureAwait(false);
            sw.Stop();
            Interlocked.Increment(ref _sentFrameCount);

            lock (_sync)
            {
                if (_disposed || _sessionCts != sessionCts || sessionCts.IsCancellationRequested)
                    return _snapshot;
                _boundDocId = doc.DocumentId;
                _boundDocName = doc.Name;
                _lastSentEntities = entities;
                _eventSequence = 0;
                if (_leaseMs > 0)
                {
                    int renewMs = Math.Max(500, _leaseMs / 2);
                    _leaseTimer = new Timer(_ => RenewLease(), null, renewMs, renewMs);
                }
            }

            var liveSnap = Publish(new CadLiveSnapshot(
                CadLiveState.Connected,
                doc.DocumentId,
                doc.Name,
                status.EntityCount,
                status.Generation,
                sw.Elapsed.TotalMilliseconds,
                status.ModelEntityCount,
                status.DbMod,
                null));

            // Prime event sequence, layer list, and initial CAD context snapshot (best-effort).
            await RefreshLayersAsync(doc.DocumentId, linked.Token).ConfigureAwait(false);
            await RefreshContextAsync(doc.DocumentId, linked.Token).ConfigureAwait(false);
            try
            {
                var initBatch = await _client.PollEventsAsync(0, doc.DocumentId, 64, 0, linked.Token).ConfigureAwait(false);
                lock (_sync) _eventSequence = initBatch.LatestSequence;
            }
            catch (CadBridgeException ex) when (ex.Code == CadBridgeErrorCodes.UnknownMethod)
            {
                // Older bridge without cad/events still supports Live Preview.
                return liveSnap;
            }
            catch { /* Ignore transient prime errors. */ }

            _ = Task.Run(() => EventLoopAsync(doc.DocumentId, sessionCts.Token));
            return liveSnap;
        }
        catch (OperationCanceledException)
        {
            return Snapshot;
        }
        catch (CadBridgeException ex) when (ex.Code == CadBridgeErrorCodes.NoDocument)
        {
            return StopWithState(CadLiveState.Disconnected, "Нет активного чертежа в nanoCAD");
        }
        catch (CadBridgeException ex) when (ex.Code == CadBridgeErrorCodes.DocumentMismatch)
        {
            return StopWithState(CadLiveState.PausedDocumentChanged, "Документ в nanoCAD сменился — нажмите «Live CAD» для переподключения");
        }
        catch (CadBridgeException ex) when (ex.Code is CadBridgeErrorCodes.Disconnected or CadBridgeErrorCodes.Timeout)
        {
            return StopWithState(CadLiveState.Disconnected, "Мост nanoCAD не найден — выполните NVPBRIDGE");
        }
        catch (Exception ex)
        {
            return StopWithState(CadLiveState.Disconnected, $"Ошибка моста nanoCAD: {ex.Message}");
        }
    }

    private static void EnsureNoNewRecipes(GraphResult result)
    {
        if (result.IsPartial)
            throw new GraphException("Частичный результат (Freeze): передача в DWG запрещена.", "partial_graph_cad_forbidden");
        if (result.HasUnmaterializedGeometry)
            throw new GraphException("Передача B-Rep/mesh в nanoCAD ещё не подтверждена. Используйте автономный 3D-вьюпорт.",
                "unsupported_cad_recipe_exchange");
    }

    private static void EnsureLiveSyncSupported(GraphResult result)
    {
        EnsureNoNewRecipes(result);
        // Until the installed host capability has been negotiated and validated,
        // a previous plugin could silently replace SolidOp3D by an AABB.
        if (result.Solids3D.Count > 0)
            throw new GraphException("Автозапись SolidOp отключена до подтверждения точного обмена с установленным nanoCAD.",
                "unsupported_cad_solid_exchange");
    }

    public void Schedule(GraphResult? result)
    {
        lock (_sync)
            if (_disposed || _snapshot.State != CadLiveState.Connected || _boundDocId == null) return;
        IReadOnlyList<CadPreviewEntity> entities;
        try { entities = ToPreviewEntities(result); }
        catch (GraphException ex)
        {
            StopWithState(CadLiveState.Disconnected, ex.Message);
            return;
        }
        lock (_sync)
        {
            if (_disposed || _snapshot.State != CadLiveState.Connected || _boundDocId == null)
                return;
            _pendingEntities = entities;
            _hasPending = true;
            if (_debounceMs == 0)
            {
                if (!_isFlushing)
                {
                    _isFlushing = true;
                    _ = Task.Run(() => FlushLoopAsync(_sessionCts?.Token ?? CancellationToken.None));
                }
                return;
            }
            if (_debounceTimer == null)
                _debounceTimer = new Timer(_ => OnDebounceElapsed(), null, _debounceMs, Timeout.Infinite);
            else
                _debounceTimer.Change(_debounceMs, Timeout.Infinite);
        }
    }

    public async Task DisableAsync(bool clearRemote = true)
    {
        string? docId;
        CancellationTokenSource? cts;
        lock (_sync)
        {
            StopTimersLocked();
            docId = _boundDocId;
            _boundDocId = null;
            _boundDocName = null;
            _pendingEntities = null;
            _hasPending = false;
            cts = _sessionCts;
            _sessionCts = null;
        }
        try { cts?.Cancel(); } catch { }
        try { cts?.Dispose(); } catch { }

        if (clearRemote && docId != null)
        {
            using var clearCts = new CancellationTokenSource(1000);
            try { _ = await _client.ClearPreviewAsync(docId, clearCts.Token).ConfigureAwait(false); }
            catch { /* Best-effort clear when disconnecting. */ }
        }

        Publish(CadLiveSnapshot.Off);
    }

    public void DisableAndClearSync()
    {
        string? docId;
        CancellationTokenSource? cts;
        bool needClear;
        lock (_sync)
        {
            StopTimersLocked();
            docId = _boundDocId;
            needClear = _snapshot.State != CadLiveState.Off && docId != null;
            _boundDocId = null;
            _boundDocName = null;
            _pendingEntities = null;
            _hasPending = false;
            cts = _sessionCts;
            _sessionCts = null;
        }
        try { cts?.Cancel(); } catch { }
        try { cts?.Dispose(); } catch { }

        if (needClear && docId != null)
        {
            try
            {
                using var clearCts = new CancellationTokenSource(800);
                var quick = new CadBridgeClient(_pipeName, 300, 800);
                _ = Task.Run(() => quick.ClearPreviewAsync(docId, clearCts.Token)).Wait(900);
            }
            catch { /* Never block window close if nanoCAD is gone. */ }
        }

        Publish(CadLiveSnapshot.Off);
    }

    private void OnDebounceElapsed()
    {
        CancellationToken ct;
        lock (_sync)
        {
            if (_disposed || _snapshot.State != CadLiveState.Connected || !_hasPending || _isFlushing)
                return;
            _isFlushing = true;
            ct = _sessionCts?.Token ?? CancellationToken.None;
        }
        _ = Task.Run(() => FlushLoopAsync(ct));
    }

    private void RenewLease()
    {
        IReadOnlyList<CadPreviewEntity>? frame;
        CancellationToken ct;
        lock (_sync)
        {
            if (_disposed || _snapshot.State != CadLiveState.Connected || _boundDocId == null || _hasPending || _isFlushing)
                return;
            frame = _lastSentEntities;
            ct = _sessionCts?.Token ?? CancellationToken.None;
            if (frame == null) return;
            _isFlushing = true;
            _pendingEntities = frame;
            _hasPending = true;
        }
        _ = Task.Run(() => FlushLoopAsync(ct));
    }

    private async Task RefreshLayersAsync(string docId, CancellationToken ct)
    {
        try
        {
            var layers = await _client.GetLayersAsync(docId, ct).ConfigureAwait(false);
            var names = layers.Select(l => l.Name).ToArray();
            lock (_sync) _cachedLayers = names;
        }
        catch { /* Best-effort layer cache refresh. */ }
    }

    public static string BaseNodeIdFromOutputId(string outputId)
    {
        int idx = outputId.IndexOf('_');
        return idx > 0 ? outputId.Substring(0, idx) : outputId;
    }

    public void HighlightNodeInCad(GraphResult? result, string? nodeId)
    {
        if (result == null || string.IsNullOrEmpty(nodeId)) return;
        if (Snapshot.State != CadLiveState.Connected) return;
        IReadOnlyList<CadPreviewEntity> matching;
        try
        {
            EnsureNoNewRecipes(result);
            var ids = new HashSet<string>(result.Nodes.Select(n => n.Id),StringComparer.Ordinal);
            bool Match(string id) => PreviewVisibility.Owner(id,ids)==nodeId || id==nodeId;
            matching = ToPreviewEntities(result with
            {
                Lines=result.Lines.Where(x=>Match(x.Id)).ToArray(),
                Circles=result.Circles.Where(x=>Match(x.Id)).ToArray(),
                Arcs=result.Arcs.Where(x=>Match(x.Id)).ToArray(),
                Polylines=result.Polylines.Where(x=>Match(x.Id)).ToArray(),
                Lines3D=result.Lines3D.Where(x=>Match(x.Id)).ToArray(),
                Polylines3D=result.Polylines3D.Where(x=>Match(x.Id)).ToArray(),
                Boxes3D=result.Boxes3D.Where(x=>Match(x.Id)).ToArray(),
                Extrusions3D=result.Extrusions3D.Where(x=>Match(x.Id)).ToArray(),
                Splines=result.Splines.Where(x=>Match(x.Id)).ToArray(),
                Arcs3D=result.Arcs3D.Where(x=>Match(x.Id)).ToArray(),
                Solids3D=result.Solids3D.Where(x=>Match(x.Id)).ToArray(),
                Texts=result.Texts.Where(x=>Match(x.Id)).ToArray(),
                Dimensions=result.Dimensions.Where(x=>Match(x.Id)).ToArray(),
                Hatches=result.Hatches.Where(x=>Match(x.Id)).ToArray(),
                Blocks=result.Blocks.Where(x=>Match(x.Id)).ToArray(),
            });
        }
        catch (GraphException) { return; }
        if (matching.Count == 0) return;
        string? docId;
        lock (_sync) docId = _boundDocId;
        if (docId == null) return;
        _ = Task.Run(async () =>
        {
            try { _ = await _client.ShowPreviewAsync(matching, docId, 2, _leaseMs).ConfigureAwait(false); }
            catch { }
        });
    }

    private async Task RefreshContextAsync(string docId, CancellationToken ct)
    {
        try
        {
            var sel = await _client.GetSelectionAsync(docId, includeModelWhenEmpty: false, ct).ConfigureAwait(false);
            var model = await _client.GetSelectionAsync(docId, includeModelWhenEmpty: true, ct).ConfigureAwait(false);
            long rev = Interlocked.Increment(ref _contextRevision);
            var snap = CadContextMapper.FromSnapshots(sel, model, rev);
            ContextUpdated?.Invoke(snap);

            // Reverse highlight: DWG selection Handle -> WPF node ID via bindings.
            if (sel.Entities.Count > 0)
            {
                try
                {
                    var store = await _client.GetBindingsAsync(docId, ct).ConfigureAwait(false);
                    string selectedHandle = sel.Entities[0].Handle;
                    var binding = store.Bindings.FirstOrDefault(b =>
                        string.Equals(b.Handle, selectedHandle, StringComparison.OrdinalIgnoreCase));
                    if (binding != null)
                        // The editor maps the full output id against actual node names.
                        // Trimming at the first underscore corrupts legitimate ids.
                        DwgNodeSelected?.Invoke(binding.OutputId);
                }
                catch { /* Best-effort reverse lookup. */ }
            }
        }
        catch (CadBridgeException ex) when (ex.Code is CadBridgeErrorCodes.DocumentMismatch or CadBridgeErrorCodes.NoDocument)
        {
            StopWithState(CadLiveState.PausedDocumentChanged,
                "Документ в nanoCAD сменился — нажмите «Live CAD» для переподключения");
        }
        catch { /* Best-effort context refresh. */ }
    }

    private async Task EventLoopAsync(string docId, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && Snapshot.State == CadLiveState.Connected)
            {
                long since;
                lock (_sync) since = _eventSequence;

                CadEventsBatch batch;
                try
                {
                    batch = await _client.PollEventsAsync(since, docId, 64, 350, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (CadBridgeException ex) when (ex.Code == CadBridgeErrorCodes.UnknownMethod)
                {
                    return;
                }
                catch (CadBridgeException ex) when (ex.Code is CadBridgeErrorCodes.DocumentMismatch or CadBridgeErrorCodes.NoDocument)
                {
                    StopWithState(CadLiveState.PausedDocumentChanged,
                        "Документ в nanoCAD сменился — нажмите «Live CAD» для переподключения");
                    return;
                }
                catch (CadBridgeException ex) when (ex.Code is CadBridgeErrorCodes.Disconnected or CadBridgeErrorCodes.Timeout)
                {
                    StopWithState(CadLiveState.Disconnected, "Связь с мостом nanoCAD потеряна");
                    return;
                }
                catch
                {
                    return;
                }

                if (ct.IsCancellationRequested || Snapshot.State != CadLiveState.Connected) return;

                lock (_sync) _eventSequence = Math.Max(_eventSequence, batch.LatestSequence);

                if (batch.Events.Count == 0 && !batch.Overflowed) continue;

                if (batch.Events.Count > 0)
                    CadEventsReceived?.Invoke(batch.Events);

                bool docChanged = batch.Events.Any(e =>
                    e.Kind == CadEventKinds.DocumentClosing && string.Equals(e.DocumentId, docId, StringComparison.Ordinal) ||
                    e.Kind == CadEventKinds.DocumentActivated && !string.Equals(e.DocumentId, docId, StringComparison.Ordinal));
                if (docChanged)
                {
                    StopWithState(CadLiveState.PausedDocumentChanged,
                        "Документ в nanoCAD сменился — нажмите «Live CAD» для переподключения");
                    return;
                }

                bool needContextRefresh = batch.Overflowed || batch.Events.Any(e =>
                    e.Kind is CadEventKinds.EntityModified or CadEventKinds.EntityErased
                        or CadEventKinds.SelectionChanged or CadEventKinds.CommandEnded);
                if (needContextRefresh)
                {
                    await RefreshContextAsync(docId, ct).ConfigureAwait(false);
                }

                if (batch.Events.Any(e => e.Kind == CadEventKinds.CommandEnded))
                {
                    TriggerPendingLiveSyncIfIdle();
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task FlushLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                IReadOnlyList<CadPreviewEntity> entities;
                string? docId;
                string? docName;
                lock (_sync)
                {
                    if (_disposed || !_hasPending || _snapshot.State != CadLiveState.Connected || _boundDocId == null)
                    {
                        _isFlushing = false;
                        return;
                    }
                    entities = _pendingEntities ?? Array.Empty<CadPreviewEntity>();
                    _pendingEntities = null;
                    _hasPending = false;
                    docId = _boundDocId;
                    docName = _boundDocName;
                }

                try
                {
                    var sw = Stopwatch.StartNew();
                    var status = await _client.ShowPreviewAsync(entities, docId, _colorIndex, _leaseMs, ct).ConfigureAwait(false);
                    sw.Stop();
                    Interlocked.Increment(ref _sentFrameCount);
                    lock (_sync) _lastSentEntities = entities;

                    if (!ct.IsCancellationRequested && Snapshot.State == CadLiveState.Connected)
                    {
                        Publish(new CadLiveSnapshot(
                            CadLiveState.Connected,
                            docId,
                            docName,
                            status.EntityCount,
                            status.Generation,
                            sw.Elapsed.TotalMilliseconds,
                            status.ModelEntityCount,
                            status.DbMod,
                            null));
                    }
                }
                catch (OperationCanceledException)
                {
                    lock (_sync) _isFlushing = false;
                    return;
                }
                catch (CadBridgeException ex) when (ex.Code is CadBridgeErrorCodes.DocumentMismatch or CadBridgeErrorCodes.NoDocument)
                {
                    StopWithState(CadLiveState.PausedDocumentChanged,
                        "Документ в nanoCAD сменился — нажмите «Live CAD» для переподключения");
                    return;
                }
                catch (CadBridgeException ex) when (ex.Code is CadBridgeErrorCodes.Disconnected or CadBridgeErrorCodes.Timeout)
                {
                    StopWithState(CadLiveState.Disconnected, "Связь с мостом nanoCAD потеряна");
                    return;
                }
                catch (Exception ex)
                {
                    StopWithState(CadLiveState.Disconnected, $"Ошибка Live CAD: {ex.Message}");
                    return;
                }
            }
        }
        finally
        {
            lock (_sync) _isFlushing = false;
        }
    }

    public async Task<(bool Enabled, string? Message)> EnableAutoSyncAsync(
        string graphKey,
        long graphRevision,
        GraphResult? currentResult,
        CancellationToken ct = default)
    {
        string? docId;
        lock (_sync)
        {
            if (_disposed || _snapshot.State != CadLiveState.Connected || _boundDocId == null)
                return (false, "Сначала включите «Live CAD»");
            docId = _boundDocId;
        }
        try
        {
            if (currentResult != null) EnsureLiveSyncSupported(currentResult);
            var st = await _client.GetLiveSyncStatusAsync(docId, ct).ConfigureAwait(false);
            if (!st.Enabled)
                return (false, "Выполните NVPLIVESYNC в nanoCAD для разрешения автозаписи");

            lock (_sync)
            {
                if (_disposed || _snapshot.State != CadLiveState.Connected || _boundDocId != docId)
                    return (false, "Состояние моста изменилось");
                _autoSyncEnabled = true;
                _lastSyncedRevision = -1;
                _lastSyncedGraphKey = null;
                _pausedConflictHandles = null;
            }
            PublishWithSync(_snapshot.ErrorMessage);
            if (currentResult != null)
            {
                await ExecuteLiveSyncAsync(docId, graphKey, graphRevision, ToSyncEntities(currentResult),
                    overwriteConflicts: false, ct).ConfigureAwait(false);
            }
            return (true, null);
        }
        catch (GraphException ex)
        {
            return (false, ex.Message);
        }
        catch (CadBridgeException ex) when (ex.Code == CadBridgeErrorCodes.UnknownMethod)
        {
            return (false, "Плагин nanoCAD не поддерживает NVPLIVESYNC (обновите DLL)");
        }
        catch (CadBridgeException ex)
        {
            return (false, ex.Message);
        }
    }

    public void DisableAutoSync()
    {
        lock (_sync)
        {
            _autoSyncEnabled = false;
            _hasPendingSync = false;
            _pendingSyncEntities = null;
            _pausedConflictHandles = null;
            _syncDebounceTimer?.Dispose();
            _syncDebounceTimer = null;
        }
        PublishWithSync(_snapshot.ErrorMessage);
    }

    public void ScheduleLiveSync(string graphKey, long graphRevision, GraphResult? result, bool overwriteConflicts = false)
    {
        if (result == null) return;
        lock (_sync)
            if (_disposed || _snapshot.State != CadLiveState.Connected || !_autoSyncEnabled || _boundDocId == null) return;
        IReadOnlyList<CadSyncEntity> entities;
        try { EnsureLiveSyncSupported(result); entities = ToSyncEntities(result); }
        catch (GraphException ex)
        {
            DisableAutoSync();
            PublishWithSync(ex.Message);
            return;
        }
        lock (_sync)
        {
            if (_disposed || _snapshot.State != CadLiveState.Connected || !_autoSyncEnabled || _boundDocId == null)
                return;
            if (!overwriteConflicts && graphRevision == _lastSyncedRevision &&
                string.Equals(graphKey, _lastSyncedGraphKey, StringComparison.Ordinal))
                return;
            _pendingSyncGraphKey = graphKey;
            _pendingSyncRevision = graphRevision;
            _pendingSyncEntities = entities;
            _pendingSyncOverwrite = overwriteConflicts;
            _hasPendingSync = true;
            if (_syncDebounceMs == 0)
            {
                TriggerPendingLiveSyncIfIdleLocked();
                return;
            }
            if (_syncDebounceTimer == null)
                _syncDebounceTimer = new Timer(_ => TriggerPendingLiveSyncIfIdle(), null, _syncDebounceMs, Timeout.Infinite);
            else
                _syncDebounceTimer.Change(_syncDebounceMs, Timeout.Infinite);
        }
    }

    public void ResolveKeepDwgEdits()
    {
        lock (_sync)
        {
            _pausedConflictHandles = null;
        }
        PublishWithSync(null);
    }

    public async Task ResolveOverwriteFromGraphAsync(string graphKey, long graphRevision, GraphResult? result, CancellationToken ct = default)
    {
        string? docId;
        lock (_sync)
        {
            if (_disposed || _snapshot.State != CadLiveState.Connected || _boundDocId == null) return;
            docId = _boundDocId;
        }
        if (result == null) return;
        try { EnsureLiveSyncSupported(result); }
        catch (GraphException ex) { DisableAutoSync(); PublishWithSync(ex.Message); return; }
        await ExecuteLiveSyncAsync(docId, graphKey, graphRevision, ToSyncEntities(result), overwriteConflicts: true, ct).ConfigureAwait(false);
    }

    private void TriggerPendingLiveSyncIfIdle()
    {
        lock (_sync) TriggerPendingLiveSyncIfIdleLocked();
    }

    private void TriggerPendingLiveSyncIfIdleLocked()
    {
        if (_disposed || !_autoSyncEnabled || !_hasPendingSync || _isSyncFlushing || _boundDocId == null || _snapshot.State != CadLiveState.Connected)
            return;
        string docId = _boundDocId;
        string graphKey = _pendingSyncGraphKey ?? "graph";
        long rev = _pendingSyncRevision;
        bool overwrite = _pendingSyncOverwrite;
        var entities = _pendingSyncEntities ?? Array.Empty<CadSyncEntity>();
        _hasPendingSync = false;
        _isSyncFlushing = true;
        CancellationToken ct = _sessionCts?.Token ?? CancellationToken.None;
        _ = Task.Run(async () =>
        {
            try
            {
                await ExecuteLiveSyncAsync(docId, graphKey, rev, entities, overwrite, ct).ConfigureAwait(false);
            }
            finally
            {
                lock (_sync) _isSyncFlushing = false;
            }
        });
    }

    private async Task ExecuteLiveSyncAsync(
        string docId,
        string graphKey,
        long graphRevision,
        IReadOnlyList<CadSyncEntity> entities,
        bool overwriteConflicts,
        CancellationToken ct)
    {
        try
        {
            string reqId = $"live-{Guid.NewGuid():N}";
            var res = await _client.ApplyLiveSyncAsync(
                reqId, graphKey, graphRevision, CadChangeOrigins.HumanLocal,
                entities, docId, overwriteConflicts: overwriteConflicts, skipConflicts: true, ct).ConfigureAwait(false);
            lock (_sync)
            {
                _lastSyncedRevision = graphRevision;
                _lastSyncedGraphKey = graphKey;
                _lastSyncCreated = res.Created;
                _lastSyncUpdated = res.Updated;
                _pausedConflictHandles = res.PausedConflictHandles;
            }
            PublishWithSync(res.ConflictCount > 0 ? res.Message : null);
        }
        catch (CadBridgeException ex) when (ex.Code == CadBridgeErrorCodes.HostBusy)
        {
            // Retry cleanly once CommandEnded fires.
            lock (_sync)
            {
                _pendingSyncGraphKey = graphKey;
                _pendingSyncRevision = graphRevision;
                _pendingSyncEntities = entities;
                _pendingSyncOverwrite = overwriteConflicts;
                _hasPendingSync = true;
            }
        }
        catch (CadBridgeException ex) when (ex.Code is CadBridgeErrorCodes.LiveSyncDisabled or CadBridgeErrorCodes.LiveSyncForbidden)
        {
            lock (_sync) _autoSyncEnabled = false;
            PublishWithSync(ex.Message);
        }
        catch (CadBridgeException ex) when (ex.Code is CadBridgeErrorCodes.DocumentMismatch or CadBridgeErrorCodes.NoDocument)
        {
            StopWithState(CadLiveState.PausedDocumentChanged,
                "Документ в nanoCAD сменился — нажмите «Live CAD» для переподключения");
        }
        catch (CadBridgeException ex) when (ex.Code is CadBridgeErrorCodes.Disconnected or CadBridgeErrorCodes.Timeout)
        {
            StopWithState(CadLiveState.Disconnected, "Связь с мостом nanoCAD потеряна");
        }
        catch (Exception ex)
        {
            PublishWithSync($"Ошибка Auto Sync: {ex.Message}");
        }
    }

    private void PublishWithSync(string? message)
    {
        CadLiveSnapshot next;
        lock (_sync)
        {
            next = _snapshot with
            {
                ErrorMessage = message,
                AutoSyncEnabled = _autoSyncEnabled,
                PausedConflictHandles = _pausedConflictHandles,
                LastSyncCreated = _lastSyncCreated,
                LastSyncUpdated = _lastSyncUpdated
            };
        }
        Publish(next);
    }

    private CadLiveSnapshot StopWithState(CadLiveState state, string message)
    {
        string? docId;
        string? docName;
        CancellationTokenSource? cts;
        lock (_sync)
        {
            StopTimersLocked();
            docId = _boundDocId;
            docName = _boundDocName;
            _boundDocId = null;
            _boundDocName = null;
            _pendingEntities = null;
            _hasPending = false;
            _isFlushing = false;
            _autoSyncEnabled = false;
            _hasPendingSync = false;
            _isSyncFlushing = false;
            _pausedConflictHandles = null;
            cts = _sessionCts;
            _sessionCts = null;
        }
        try { cts?.Cancel(); } catch { }
        try { cts?.Dispose(); } catch { }
        return Publish(new CadLiveSnapshot(state, docId, docName, 0, 0, 0, 0, 0, message));
    }

    private void StopTimersLocked()
    {
        _debounceTimer?.Dispose();
        _debounceTimer = null;
        _syncDebounceTimer?.Dispose();
        _syncDebounceTimer = null;
        _leaseTimer?.Dispose();
        _leaseTimer = null;
    }

    private CadLiveSnapshot Publish(CadLiveSnapshot next)
    {
        Action<CadLiveSnapshot>? handler;
        lock (_sync)
        {
            _snapshot = next;
            handler = StateChanged;
        }
        handler?.Invoke(next);
        return next;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
        }
        DisableAndClearSync();
    }
}
