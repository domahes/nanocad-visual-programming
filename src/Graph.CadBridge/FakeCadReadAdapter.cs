using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Graph.CadBridge;

/// <summary>Headless read-only CAD adapter for testing Named Pipes contracts without nanoCAD.</summary>
public sealed class FakeCadReadAdapter : ICadReadAdapter, ICadPreviewAdapter, ICadSyncAdapter, ICadEventAdapter, ICadLiveSyncAdapter
{
    private sealed class FakeDoc
    {
        public string Id { get; init; } = "";
        public string Name { get; init; } = "";
        public bool IsNamedDrawing { get; init; }
        public List<CadLayerInfo> Layers { get; init; } = new();
        public List<CadEntitySnapshot> ModelEntities { get; init; } = new();
        public HashSet<string> SelectionHandles { get; init; } = new(StringComparer.OrdinalIgnoreCase);
        public CadBindingStoreState Store { get; set; } = CadBindingStoreState.Empty();
        public int NextHandle { get; set; } = 1000;
    }

    private sealed record PendingApply(string DocumentId, string RequestId, string GraphKey, long GraphRevision, IReadOnlyList<CadSyncEntity> Entities, bool OverwriteConflicts, CadChangePlan Plan);

    private readonly object _sync = new();
    private readonly CadEventBuffer _events = new();
    private readonly Dictionary<string, FakeDoc> _docs = new(StringComparer.Ordinal);
    private string? _activeDocId;
    private string? _boundDocId;
    private int _delayMs;
    private string? _previewDocId;
    private List<CadPreviewEntity> _previewEntities = new();
    private int _previewGeneration;
    private Timer? _previewTimer;
    private PendingApply? _pendingApply;
    private bool _liveSyncEnabled;
    private string? _liveSyncDocId;
    private string? _liveSyncGraphKey;
    public bool SimulatedBusy { get; set; }
    public int DbMod { get; private set; }
    public bool HasActivePreview { get { lock (_sync) return _previewEntities.Count > 0; } }

    public string HostName { get; set; } = "FakeCadHost/0.5A";

    public int SimulatedDelayMs
    {
        get { lock (_sync) return _delayMs; }
        set { lock (_sync) _delayMs = value; }
    }

    public string? BoundDocumentId
    {
        get { lock (_sync) return _boundDocId; }
        set { lock (_sync) _boundDocId = value; }
    }

    public void AddDocument(
        string documentId,
        string name,
        IEnumerable<CadLayerInfo> layers,
        IEnumerable<CadEntitySnapshot> modelEntities,
        IEnumerable<string>? selectionHandles = null,
        bool isNamedDrawing = true,
        bool makeActive = false,
        bool bind = false)
    {
        lock (_sync)
        {
            var doc = new FakeDoc
            {
                Id = documentId,
                Name = name,
                IsNamedDrawing = isNamedDrawing,
                Layers = layers.ToList(),
                ModelEntities = modelEntities.ToList(),
                SelectionHandles = new HashSet<string>(selectionHandles ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase)
            };
            _docs[documentId] = doc;
            if (makeActive || _activeDocId == null) _activeDocId = documentId;
            if (bind) _boundDocId = documentId;
        }
    }

    public void SwitchDocument(string? nextDocumentId)
    {
        string? docName = null;
        bool changed;
        lock (_sync)
        {
            if (nextDocumentId != null && !_docs.ContainsKey(nextDocumentId))
                throw new ArgumentException($"Unknown fake document '{nextDocumentId}'.", nameof(nextDocumentId));
            changed = !string.Equals(_activeDocId, nextDocumentId, StringComparison.Ordinal);
            if (changed)
            {
                ClearPreviewInternal();
                _liveSyncEnabled = false;
                _liveSyncDocId = null;
                _liveSyncGraphKey = null;
            }
            _activeDocId = nextDocumentId;
            if (nextDocumentId != null) docName = _docs[nextDocumentId].Name;
        }
        if (changed)
            _events.Publish(CadEventKinds.DocumentActivated, nextDocumentId ?? "", docName ?? "");
    }

    public void SetSelection(string documentId, IEnumerable<string> handles)
    {
        string docName;
        string[] list = handles.ToArray();
        lock (_sync)
        {
            if (!_docs.TryGetValue(documentId, out var doc))
                throw new ArgumentException($"Unknown fake document '{documentId}'.", nameof(documentId));
            doc.SelectionHandles.Clear();
            foreach (var h in list) doc.SelectionHandles.Add(h);
            docName = doc.Name;
        }
        _events.Publish(CadEventKinds.SelectionChanged, documentId, docName, list);
    }

    public void NotifyEntityModified(string documentId, IReadOnlyList<string> handles)
    {
        string docName;
        lock (_sync) docName = _docs.TryGetValue(documentId, out var d) ? d.Name : "";
        _events.Publish(CadEventKinds.EntityModified, documentId, docName, handles);
    }

    public void NotifyEntityErased(string documentId, IReadOnlyList<string> handles)
    {
        string docName;
        lock (_sync) docName = _docs.TryGetValue(documentId, out var d) ? d.Name : "";
        _events.Publish(CadEventKinds.EntityErased, documentId, docName, handles);
    }

    public void NotifySelectionChanged(string documentId, IReadOnlyList<string> handles)
    {
        string docName;
        lock (_sync) docName = _docs.TryGetValue(documentId, out var d) ? d.Name : "";
        _events.Publish(CadEventKinds.SelectionChanged, documentId, docName, handles);
    }

    public void NotifyCommandEnded(string documentId, string commandName)
    {
        string docName;
        lock (_sync) docName = _docs.TryGetValue(documentId, out var d) ? d.Name : "";
        _events.Publish(CadEventKinds.CommandEnded, documentId, docName, commandName: commandName);
    }

    public async Task<CadEventsBatch> PollEventsAsync(
        string? expectedDocumentId,
        long sinceSequence,
        int maxCount,
        int waitMs,
        CancellationToken ct = default)
    {
        await _events.WaitForNewAsync(sinceSequence, waitMs, ct).ConfigureAwait(false);
        string docId;
        string docName;
        lock (_sync)
        {
            if (_activeDocId != null && _docs.TryGetValue(_activeDocId, out var doc))
            {
                docId = doc.Id;
                docName = doc.Name;
            }
            else
            {
                docId = expectedDocumentId ?? "";
                docName = "";
            }
        }
        return _events.ReadSince(sinceSequence, maxCount, docId, docName);
    }

    public CadPingInfo Ping()
    {
        ApplyDelay();
        lock (_sync)
        {
            CadDocumentInfo? active = _activeDocId != null && _docs.TryGetValue(_activeDocId, out var doc)
                ? ToDocInfo(doc)
                : null;
            return new CadPingInfo(CadBridgeConstants.ProtocolVersion, true, HostName, _boundDocId, active);
        }
    }

    public CadDocumentInfo GetDocument(string? expectedDocumentId)
    {
        ApplyDelay();
        lock (_sync) return ToDocInfo(ResolveDocument(expectedDocumentId));
    }

    public IReadOnlyList<CadLayerInfo> GetLayers(string? expectedDocumentId)
    {
        ApplyDelay();
        lock (_sync) return ResolveDocument(expectedDocumentId).Layers.ToArray();
    }

    public CadSelectionSnapshot GetSelection(string? expectedDocumentId, bool includeModelWhenEmpty)
    {
        ApplyDelay();
        lock (_sync)
        {
            var doc = ResolveDocument(expectedDocumentId);
            IReadOnlyList<CadEntitySnapshot> entities;
            string scope;
            if (doc.SelectionHandles.Count > 0)
            {
                entities = doc.ModelEntities.Where(e => doc.SelectionHandles.Contains(e.Handle)).ToArray();
                scope = "selection";
            }
            else if (includeModelWhenEmpty)
            {
                entities = doc.ModelEntities.ToArray();
                scope = "model";
            }
            else
            {
                entities = Array.Empty<CadEntitySnapshot>();
                scope = "selection";
            }

            return new CadSelectionSnapshot(
                doc.Id,
                doc.Name,
                DateTimeOffset.UtcNow,
                scope,
                entities,
                CadBridgeMetrics.SummarizeByLayer(entities),
                CadBridgeMetrics.SumLength(entities));
        }
    }

    public CadPreviewStatus ShowPreview(string? expectedDocumentId, IReadOnlyList<CadPreviewEntity> entities, int colorIndex, int leaseMs = 0)
    {
        ApplyDelay();
        lock (_sync)
        {
            var doc = ResolveDocument(expectedDocumentId);
            ClearPreviewInternal();
            _previewDocId = doc.Id;
            _previewEntities = entities.ToList();
            _previewGeneration++;
            if (leaseMs > 0)
            {
                _previewTimer = new Timer(_ =>
                {
                    lock (_sync) ClearPreviewInternal();
                }, null, leaseMs, Timeout.Infinite);
            }
            return new CadPreviewStatus(doc.Id, _previewEntities.Count > 0, _previewEntities.Count, _previewGeneration, doc.ModelEntities.Count, DbMod);
        }
    }

    public CadPreviewStatus ClearPreview(string? expectedDocumentId)
    {
        ApplyDelay();
        lock (_sync)
        {
            var doc = ResolveDocument(expectedDocumentId);
            ClearPreviewInternal();
            return new CadPreviewStatus(doc.Id, false, 0, _previewGeneration, doc.ModelEntities.Count, DbMod);
        }
    }

    public void ClearAllOnDisconnect()
    {
        lock (_sync) ClearPreviewInternal();
    }

    private void ClearPreviewInternal()
    {
        _previewTimer?.Dispose();
        _previewTimer = null;
        _previewDocId = null;
        _previewEntities.Clear();
    }

    public void ReplaceEntity(string documentId, CadEntitySnapshot updated)
    {
        string docName;
        lock (_sync)
        {
            var doc = _docs[documentId];
            int idx = doc.ModelEntities.FindIndex(e => string.Equals(e.Handle, updated.Handle, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) throw new InvalidOperationException($"Handle '{updated.Handle}' not found.");
            doc.ModelEntities[idx] = updated;
            docName = doc.Name;
        }
        _events.Publish(CadEventKinds.EntityModified, documentId, docName, new[] { updated.Handle });
    }

    public CadBindingStoreState GetBindings(string? expectedDocumentId)
    {
        ApplyDelay();
        lock (_sync)
        {
            var doc = ResolveDocument(expectedDocumentId);
            return CadBindingStoreState.FromChunks(doc.Store.ToChunks());
        }
    }

    public CadChangePlan PlanChanges(string? expectedDocumentId, string graphKey, long graphRevision, IReadOnlyList<CadSyncEntity> entities)
    {
        ApplyDelay();
        lock (_sync)
        {
            var doc = ResolveDocument(expectedDocumentId);
            var live = doc.ModelEntities.ToDictionary(e => e.Handle, StringComparer.OrdinalIgnoreCase);
            return CadPlanEngine.BuildPlan(doc.Id, graphKey, graphRevision, entities, doc.Store.Bindings, live);
        }
    }

    public CadApplyRequestStatus RequestApply(
        string? expectedDocumentId,
        string requestId,
        string graphKey,
        long graphRevision,
        IReadOnlyList<CadSyncEntity> entities,
        bool overwriteConflicts = false)
    {
        ApplyDelay();
        lock (_sync)
        {
            var doc = ResolveDocument(expectedDocumentId);
            if (doc.Store.AppliedRequestIds.Contains(requestId, StringComparer.Ordinal))
                return new CadApplyRequestStatus(requestId, Guid.Empty, doc.Id, graphKey, graphRevision, "duplicate_ignored", null, DateTimeOffset.UtcNow, "Запрос уже был применён ранее.");
            if (_pendingApply != null && _pendingApply.DocumentId == doc.Id && _pendingApply.RequestId != requestId)
                throw new CadBridgeException(CadBridgeErrorCodes.PendingRequestExists, "В документе уже ожидает подтверждения другой запрос.");
            var live = doc.ModelEntities.ToDictionary(e => e.Handle, StringComparer.OrdinalIgnoreCase);
            var plan = CadPlanEngine.BuildPlan(doc.Id, graphKey, graphRevision, entities, doc.Store.Bindings, live);
            _pendingApply = new PendingApply(doc.Id, requestId, graphKey, graphRevision, entities.ToArray(), overwriteConflicts, plan);
            return new CadApplyRequestStatus(requestId, plan.PlanId, doc.Id, graphKey, graphRevision, "pending_approval", plan, DateTimeOffset.UtcNow, "Ожидает подтверждения человеком (NVPAPPLY).");
        }
    }

    /// <summary>Human-side approval (equivalent to NVPAPPLY/NVPSYNC inside nanoCAD).</summary>
    public CadApplyResult ApprovePendingApply(bool? overwriteOverride = null, int failAfterIndex = -1)
    {
        lock (_sync)
        {
            if (_pendingApply is not { } req)
                throw new CadBridgeException(CadBridgeErrorCodes.NoPendingRequest, "Нет ожидающего запроса.");
            var doc = ResolveDocument(req.DocumentId);
            bool overwrite = overwriteOverride ?? req.OverwriteConflicts;
            var res = ApplyInternal(doc, req.RequestId, req.GraphKey, req.GraphRevision, req.Entities, overwrite, failAfterIndex);
            _pendingApply = null;
            return res;
        }
    }

    public void EnableLiveSync(string documentId, string? graphKey = null)
    {
        lock (_sync)
        {
            if (!_docs.ContainsKey(documentId))
                throw new ArgumentException($"Unknown fake document '{documentId}'.", nameof(documentId));
            _liveSyncEnabled = true;
            _liveSyncDocId = documentId;
            _liveSyncGraphKey = string.IsNullOrWhiteSpace(graphKey) ? null : graphKey;
        }
    }

    public void DisableLiveSync()
    {
        lock (_sync)
        {
            _liveSyncEnabled = false;
            _liveSyncDocId = null;
            _liveSyncGraphKey = null;
        }
    }

    public CadLiveSyncStatus GetLiveSyncStatus(string? expectedDocumentId)
    {
        ApplyDelay();
        lock (_sync)
        {
            var doc = ResolveDocument(expectedDocumentId);
            bool active = _liveSyncEnabled && string.Equals(_liveSyncDocId, doc.Id, StringComparison.Ordinal);
            return new CadLiveSyncStatus(active, active ? _liveSyncDocId : null, active ? doc.Name : null, active ? _liveSyncGraphKey : null);
        }
    }

    public CadApplyResult ApplyLiveSync(
        string? expectedDocumentId,
        string requestId,
        string graphKey,
        long graphRevision,
        string changeOrigin,
        IReadOnlyList<CadSyncEntity> entities,
        bool overwriteConflicts = false,
        bool skipConflicts = true)
    {
        ApplyDelay();
        if (!string.Equals(changeOrigin, CadChangeOrigins.HumanLocal, StringComparison.Ordinal))
            throw new CadBridgeException(CadBridgeErrorCodes.LiveSyncForbidden,
                $"Auto live sync is restricted to '{CadChangeOrigins.HumanLocal}'; got '{changeOrigin}'.");
        lock (_sync)
        {
            if (SimulatedBusy)
                throw new CadBridgeException(CadBridgeErrorCodes.HostBusy, "Simulated active command (CMDACTIVE != 0).");
            var doc = ResolveDocument(expectedDocumentId);
            if (!_liveSyncEnabled || !string.Equals(_liveSyncDocId, doc.Id, StringComparison.Ordinal) ||
                (_liveSyncGraphKey != null && !string.Equals(_liveSyncGraphKey, graphKey, StringComparison.Ordinal)))
                throw new CadBridgeException(CadBridgeErrorCodes.LiveSyncDisabled,
                    "Live sync is not enabled for this document. Run NVPLIVESYNC in nanoCAD.");
            return ApplyInternal(doc, requestId, graphKey, graphRevision, entities, overwriteConflicts, failAfterIndex: -1, skipConflicts: skipConflicts);
        }
    }

    public CadApplyResult ApplySyncDirect(string requestId, string graphKey, long graphRevision, IReadOnlyList<CadSyncEntity> entities, bool overwriteConflicts = false, int failAfterIndex = -1)
    {
        lock (_sync)
        {
            var doc = ResolveDocument(null);
            return ApplyInternal(doc, requestId, graphKey, graphRevision, entities, overwriteConflicts, failAfterIndex);
        }
    }

    private CadApplyResult ApplyInternal(FakeDoc doc, string requestId, string graphKey, long graphRevision, IReadOnlyList<CadSyncEntity> entities, bool overwriteConflicts, int failAfterIndex, bool skipConflicts = false)
    {
        if (doc.Store.AppliedRequestIds.Contains(requestId, StringComparer.Ordinal))
            return new CadApplyResult(requestId, doc.Id, graphKey, "duplicate_ignored", 0, 0, 0, 0, 0, doc.ModelEntities.Count, doc.Store.Bindings.ToArray(), "Повторный requestId проигнорирован.");

        var live = doc.ModelEntities.ToDictionary(e => e.Handle, StringComparer.OrdinalIgnoreCase);
        var plan = CadPlanEngine.BuildPlan(doc.Id, graphKey, graphRevision, entities, doc.Store.Bindings, live);
        if (plan.ConflictCount > 0 && !overwriteConflicts && !skipConflicts)
            throw new CadBridgeException(CadBridgeErrorCodes.ManualEditConflict, $"Обнаружено конфликтов ручной правки: {plan.ConflictCount}.");

        // Snapshot for atomic rollback.
        var backupEntities = doc.ModelEntities.ToList();
        var backupStore = CadBindingStoreState.FromChunks(doc.Store.ToChunks());
        int backupHandle = doc.NextHandle;

        try
        {
            var previousBindingsByKey = doc.Store.Bindings
                .Where(b => string.Equals(b.GraphKey, graphKey, StringComparison.Ordinal))
                .ToDictionary(b => b.OutputId, StringComparer.Ordinal);
            var nextBindings = doc.Store.Bindings.Where(b => !string.Equals(b.GraphKey, graphKey, StringComparison.Ordinal)).ToList();
            var pausedHandles = new List<string>();
            int created = 0, updated = 0, deleted = 0, unchanged = 0, opIndex = 0;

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
                        CadGeometryFingerprint.Compute(change.Target), DateTimeOffset.UtcNow));
                    unchanged++;
                }
                else if (change.Action == "create" && change.Target != null)
                {
                    string h = (doc.NextHandle++).ToString("x");
                    doc.ModelEntities.Add(ToSnapshot(h, change.Target));
                    nextBindings.Add(new CadObjectBinding(graphKey, change.OutputId, h, change.EntityType,
                        CadGeometryFingerprint.Compute(change.Target), DateTimeOffset.UtcNow));
                    created++;
                    opIndex++;
                }
                else if ((change.Action == "update" || (change.Action == "conflict" && change.Target != null)) && change.Target != null && change.Handle != null)
                {
                    int idx = doc.ModelEntities.FindIndex(e => string.Equals(e.Handle, change.Handle, StringComparison.OrdinalIgnoreCase));
                    if (idx >= 0) doc.ModelEntities[idx] = ToSnapshot(change.Handle, change.Target);
                    else doc.ModelEntities.Add(ToSnapshot(change.Handle, change.Target));
                    nextBindings.Add(new CadObjectBinding(graphKey, change.OutputId, change.Handle, change.EntityType,
                        CadGeometryFingerprint.Compute(change.Target), DateTimeOffset.UtcNow));
                    updated++;
                    opIndex++;
                }
                else if ((change.Action == "delete" || (change.Action == "conflict" && change.Target == null)) && change.Handle != null)
                {
                    doc.ModelEntities.RemoveAll(e => string.Equals(e.Handle, change.Handle, StringComparison.OrdinalIgnoreCase));
                    deleted++;
                    opIndex++;
                }
            }

            doc.Store.Bindings.Clear();
            doc.Store.Bindings.AddRange(nextBindings);
            doc.Store.AppliedRequestIds.Add(requestId);
            doc.Store.AuditLog.Add(new CadApplyLogEntry(requestId, graphKey, DateTimeOffset.UtcNow, created, updated, deleted, unchanged));
            ClearPreviewInternal();
            string applyStatus = pausedHandles.Count > 0 ? "partial_conflicts" : "applied";
            return new CadApplyResult(requestId, doc.Id, graphKey, applyStatus, created, updated, deleted, unchanged, pausedHandles.Count, doc.ModelEntities.Count, doc.Store.Bindings.ToArray(),
                pausedHandles.Count > 0 ? $"Пауза на конфликтных Handle: {string.Join(", ", pausedHandles)}." : null,
                pausedHandles.Count > 0 ? pausedHandles.ToArray() : null);
        }
        catch (Exception ex)
        {
            doc.ModelEntities.Clear();
            doc.ModelEntities.AddRange(backupEntities);
            doc.Store = backupStore;
            doc.NextHandle = backupHandle;
            throw new CadBridgeException(CadBridgeErrorCodes.TransactionFailed, $"Откат транзакции: {ex.Message}", ex);
        }
    }

    private static CadEntitySnapshot ToSnapshot(string handle, CadSyncEntity e)
    {
        double? len = e.Type switch
        {
            "Line" when e.Start != null && e.End != null => Math.Sqrt(Math.Pow(e.End.X - e.Start.X, 2) + Math.Pow(e.End.Y - e.Start.Y, 2)),
            "Circle" when e.Radius.HasValue => 2 * Math.PI * e.Radius.Value,
            _ => null
        };
        return new CadEntitySnapshot(handle, e.Type, e.Layer, 256, len, null, e.Closed,
            e.Start, e.End, e.Center, e.Radius, e.StartAngleDeg, e.EndAngleDeg, e.Points);
    }

    private FakeDoc ResolveDocument(string? expectedDocumentId)
    {
        if (_activeDocId == null || !_docs.TryGetValue(_activeDocId, out var doc))
            throw new CadBridgeException(CadBridgeErrorCodes.NoDocument, "No active document.");
        if (_boundDocId != null && !string.Equals(doc.Id, _boundDocId, StringComparison.Ordinal))
            throw new CadBridgeException(CadBridgeErrorCodes.DocumentMismatch,
                $"Active document '{doc.Id}' ({doc.Name}) does not match bound document '{_boundDocId}'.");
        if (!string.IsNullOrWhiteSpace(expectedDocumentId) &&
            !string.Equals(doc.Id, expectedDocumentId, StringComparison.Ordinal))
            throw new CadBridgeException(CadBridgeErrorCodes.DocumentMismatch,
                $"Active document '{doc.Id}' ({doc.Name}) does not match expected document '{expectedDocumentId}'.");
        return doc;
    }

    private CadDocumentInfo ToDocInfo(FakeDoc doc) => new(
        doc.Id,
        doc.Name,
        doc.IsNamedDrawing,
        true,
        doc.Layers.Count,
        doc.ModelEntities.Count,
        doc.SelectionHandles.Count,
        HostName);

    private void ApplyDelay()
    {
        int delay;
        lock (_sync) delay = _delayMs;
        if (delay > 0) Thread.Sleep(delay);
    }
}
