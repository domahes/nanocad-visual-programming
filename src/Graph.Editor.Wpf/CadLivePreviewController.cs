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
    string? ErrorMessage)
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
    private readonly int _leaseMs;
    private readonly int _colorIndex;
    private readonly int _connectTimeoutMs;
    private readonly int _requestTimeoutMs;
    private readonly CadBridgeClient _client;
    private readonly object _sync = new();

    private CancellationTokenSource? _sessionCts;
    private Timer? _debounceTimer;
    private Timer? _leaseTimer;
    private IReadOnlyList<CadPreviewEntity>? _pendingEntities;
    private IReadOnlyList<CadPreviewEntity>? _lastSentEntities;
    private bool _hasPending;
    private bool _isFlushing;
    private bool _disposed;
    private string? _boundDocId;
    private string? _boundDocName;
    private long _contextRevision;
    private long _eventSequence;
    private CadLiveSnapshot _snapshot = CadLiveSnapshot.Off;
    private int _sentFrameCount;

    public event Action<CadLiveSnapshot>? StateChanged;
    public event Action<CadContextSnapshot>? ContextUpdated;
    public event Action<IReadOnlyList<CadBridgeEvent>>? CadEventsReceived;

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
        int requestTimeoutMs = 2500)
    {
        _pipeName = string.IsNullOrWhiteSpace(pipeName)
            ? (Environment.GetEnvironmentVariable("NVP_CAD_PIPE") ?? CadBridgeConstants.DefaultPipeName)
            : pipeName;
        _debounceMs = Math.Max(0, debounceMs);
        _leaseMs = Math.Max(0, leaseMs);
        _colorIndex = colorIndex is >= 1 and <= 255 ? colorIndex : 4;
        _connectTimeoutMs = Math.Max(100, connectTimeoutMs);
        _requestTimeoutMs = Math.Max(200, requestTimeoutMs);
        _client = new CadBridgeClient(_pipeName, _connectTimeoutMs, _requestTimeoutMs);
    }

    public static IReadOnlyList<CadPreviewEntity> ToPreviewEntities(GraphResult? result)
    {
        if (result == null) return Array.Empty<CadPreviewEntity>();
        int total = result.Lines.Count + result.Circles.Count + result.Arcs.Count + result.Polylines.Count +
                    result.Lines3D.Count + result.Polylines3D.Count + result.Boxes3D.Count + result.Extrusions3D.Count;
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

            // Prime event sequence and initial CAD context snapshot (best-effort for CAD nodes).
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

    public void Schedule(GraphResult? result)
    {
        IReadOnlyList<CadPreviewEntity> entities = ToPreviewEntities(result);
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

    private async Task RefreshContextAsync(string docId, CancellationToken ct)
    {
        try
        {
            var sel = await _client.GetSelectionAsync(docId, includeModelWhenEmpty: false, ct).ConfigureAwait(false);
            var model = await _client.GetSelectionAsync(docId, includeModelWhenEmpty: true, ct).ConfigureAwait(false);
            long rev = Interlocked.Increment(ref _contextRevision);
            var snap = CadContextMapper.FromSnapshots(sel, model, rev);
            ContextUpdated?.Invoke(snap);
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
