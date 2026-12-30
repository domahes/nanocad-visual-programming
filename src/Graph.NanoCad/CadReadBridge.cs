using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Graph.CadBridge;
using HostMgd.ApplicationServices;
using HostMgd.EditorInput;
using Teigha.DatabaseServices;

namespace Graph.NanoCad;

/// <summary>Singleton read-only Named Pipes bridge hosted inside nanoCAD 26.</summary>
internal sealed class CadReadBridge : ICadReadAdapter, ICadPreviewAdapter, ICadSyncAdapter, ICadEventAdapter, ICadLiveSyncAdapter
{
    private const int MaxPendingHandles = 512;

    private static readonly HashSet<string> IgnoredCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "NVPBRIDGE", "NVPBRIDGESTOP", "NVPPREVIEW", "NVPCLEAR", "DBMOD"
    };
    private sealed record PendingApply(
        string DocumentId,
        string RequestId,
        string GraphKey,
        long GraphRevision,
        IReadOnlyList<CadSyncEntity> Entities,
        bool OverwriteConflicts,
        CadChangePlan Plan);

    private sealed class WorkItem
    {
        public Func<object?> Action { get; init; } = null!;
        public TaskCompletionSource<object?> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken Token { get; init; }
    }

    private static readonly object Sync = new();
    // doc.Database returns a fresh managed wrapper on each access, so key by native pointer.
    private static readonly ConcurrentDictionary<IntPtr, string> DocumentIds = new();
    private static readonly ConcurrentQueue<WorkItem> Queue = new();
    private static readonly Dictionary<string, string[]> AuthorizedHandles = new(StringComparer.Ordinal);
    private static readonly CadEventBuffer EventBuffer = new(256);
    private static readonly HashSet<string> PendingModified = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> PendingErased = new(StringComparer.OrdinalIgnoreCase);
    private static CadReadBridge? Instance;
    private static CadBridgeServer? Server;
    private static Dispatcher? UiDispatcher;
    private static string? BoundDocId;
    private static string BoundDocName = "";
    private static bool IdleHooked;
    private static bool DocManagerHooked;
    private static Document? HookedDocument;
    private static Database? HookedDatabase;
    private static PendingApply? PendingApplyRequest;
    private static bool LiveSyncEnabled;
    private static string? LiveSyncDocId;
    private static string? LiveSyncGraphKey;
    private static int SuppressSelfEventDepth;

    private CadReadBridge() { }

    public static bool IsRunning => Server?.IsRunning == true;
    public static string? BoundDocumentId => BoundDocId;
    public static string PipeName => Server?.PipeName ?? CadBridgeConstants.DefaultPipeName;

    public static (string DocumentId, string DocumentName, string PipeName) StartOrRebind(
        Document activeDoc,
        string pipeName = CadBridgeConstants.DefaultPipeName)
    {
        if (activeDoc == null)
            throw new CadBridgeException(CadBridgeErrorCodes.NoDocument, "Нет активного документа.");

        lock (Sync)
        {
            UiDispatcher ??= Dispatcher.CurrentDispatcher;
            if (!IdleHooked)
            {
                Application.Idle += OnApplicationIdle;
                IdleHooked = true;
            }
            Instance ??= new CadReadBridge();
            BoundDocId = GetDocumentId(activeDoc.Database);
            BoundDocName = SafeDocName(activeDoc);
            EventBuffer.Clear();
            lock (PendingModified) PendingModified.Clear();
            lock (PendingErased) PendingErased.Clear();
            HookDocumentEventsLocked(activeDoc);

            if (Server == null || !string.Equals(Server.PipeName, pipeName, StringComparison.Ordinal))
            {
                Server?.Dispose();
                Server = new CadBridgeServer(Instance, pipeName, DispatchAsync);
                Server.Start();
            }

            return (BoundDocId, BoundDocName, Server.PipeName);
        }
    }

    public static bool Stop()
    {
        lock (Sync)
        {
            UnhookAllEventsLocked();
            if (IdleHooked)
            {
                Application.Idle -= OnApplicationIdle;
                IdleHooked = false;
            }
            bool hadServer = Server != null;
            Server?.Dispose();
            Server = null;
            BoundDocId = null;
            BoundDocName = "";
            LiveSyncEnabled = false;
            LiveSyncDocId = null;
            LiveSyncGraphKey = null;
            EventBuffer.Clear();
            lock (PendingModified) PendingModified.Clear();
            lock (PendingErased) PendingErased.Clear();
            while (Queue.TryDequeue(out var pending))
                pending.Completion.TrySetCanceled();
            return hadServer;
        }
    }

    private static void HookDocumentEventsLocked(Document doc)
    {
        if (!DocManagerHooked)
        {
            var dm = Application.DocumentManager;
            dm.DocumentActivated += OnDocumentActivated;
            dm.DocumentToBeDestroyed += OnDocumentToBeDestroyed;
            DocManagerHooked = true;
        }
        UnhookDocumentOnlyLocked();
        HookedDocument = doc;
        HookedDatabase = doc.Database;
        doc.CommandEnded += OnCommandEnded;
        doc.Database.ObjectModified += OnObjectModified;
        doc.Database.ObjectErased += OnObjectErased;
    }

    private static void UnhookDocumentOnlyLocked()
    {
        if (HookedDocument != null)
        {
            try { HookedDocument.CommandEnded -= OnCommandEnded; } catch { }
            HookedDocument = null;
        }
        if (HookedDatabase != null)
        {
            try { HookedDatabase.ObjectModified -= OnObjectModified; } catch { }
            try { HookedDatabase.ObjectErased -= OnObjectErased; } catch { }
            HookedDatabase = null;
        }
    }

    private static void UnhookAllEventsLocked()
    {
        UnhookDocumentOnlyLocked();
        if (DocManagerHooked)
        {
            var dm = Application.DocumentManager;
            try { dm.DocumentActivated -= OnDocumentActivated; } catch { }
            try { dm.DocumentToBeDestroyed -= OnDocumentToBeDestroyed; } catch { }
            DocManagerHooked = false;
        }
    }

    public static (string DocumentId, string DocumentName, string PipeName) EnableLiveSync(Document activeDoc, string? graphKey = null)
    {
        var started = StartOrRebind(activeDoc);
        lock (Sync)
        {
            LiveSyncEnabled = true;
            LiveSyncDocId = started.DocumentId;
            LiveSyncGraphKey = string.IsNullOrWhiteSpace(graphKey) ? null : graphKey;
        }
        return started;
    }

    public static bool DisableLiveSync()
    {
        lock (Sync)
        {
            bool was = LiveSyncEnabled;
            LiveSyncEnabled = false;
            LiveSyncDocId = null;
            LiveSyncGraphKey = null;
            return was;
        }
    }

    private static void OnDocumentActivated(object? sender, DocumentCollectionEventArgs e)
    {
        try
        {
            string docId = e.Document != null ? GetDocumentId(e.Document.Database) : "";
            string docName = e.Document != null ? SafeDocName(e.Document) : "";
            if (!string.IsNullOrEmpty(LiveSyncDocId) && !string.Equals(docId, LiveSyncDocId, StringComparison.Ordinal))
                DisableLiveSync();
            EventBuffer.Publish(CadEventKinds.DocumentActivated, docId, docName);
        }
        catch { /* Best-effort notification. */ }
    }

    private static void OnDocumentToBeDestroyed(object? sender, DocumentCollectionEventArgs e)
    {
        try
        {
            string docId = e.Document != null ? GetDocumentId(e.Document.Database) : "";
            string docName = e.Document != null ? SafeDocName(e.Document) : "";
            if (e.Document == HookedDocument)
            {
                lock (Sync) UnhookDocumentOnlyLocked();
            }
            if (string.Equals(docId, LiveSyncDocId, StringComparison.Ordinal))
                DisableLiveSync();
            EventBuffer.Publish(CadEventKinds.DocumentClosing, docId, docName);
        }
        catch { /* Best-effort notification. */ }
    }

    private static void OnCommandEnded(object? sender, CommandEventArgs e)
    {
        try
        {
            string cmd = e.GlobalCommandName ?? "";
            if (cmd.Length == 0 || IgnoredCommands.Contains(cmd)) return;
            FlushPendingEvents();
            string docId = BoundDocId ?? "";
            string docName = BoundDocName;
            if (sender is Document d)
            {
                docId = GetDocumentId(d.Database);
                docName = SafeDocName(d);
            }
            EventBuffer.Publish(CadEventKinds.CommandEnded, docId, docName, commandName: cmd);
        }
        catch { /* Never throw across host event boundary. */ }
    }

    private static void OnObjectModified(object? sender, ObjectEventArgs e)
    {
        try
        {
            if (Volatile.Read(ref SuppressSelfEventDepth) > 0) return;
            // Never open transactions inside Database events — only capture Handle strings.
            if (e.DBObject is not Entity entity) return;
            string handle = entity.Handle.ToString();
            if (handle.Length == 0) return;
            lock (PendingModified)
            {
                if (PendingModified.Count < MaxPendingHandles)
                    PendingModified.Add(handle);
            }
        }
        catch { /* Never throw across host event boundary. */ }
    }

    private static void OnObjectErased(object? sender, ObjectErasedEventArgs e)
    {
        try
        {
            if (Volatile.Read(ref SuppressSelfEventDepth) > 0) return;
            if (e.DBObject is not Entity entity) return;
            string handle = entity.Handle.ToString();
            if (handle.Length == 0) return;
            if (e.Erased)
            {
                lock (PendingErased)
                {
                    if (PendingErased.Count < MaxPendingHandles)
                        PendingErased.Add(handle);
                }
            }
            else
            {
                lock (PendingModified)
                {
                    if (PendingModified.Count < MaxPendingHandles)
                        PendingModified.Add(handle);
                }
            }
        }
        catch { /* Never throw across host event boundary. */ }
    }

    private static void FlushPendingEvents()
    {
        string[]? modified = null;
        string[]? erased = null;
        lock (PendingModified)
        {
            if (PendingModified.Count > 0)
            {
                modified = PendingModified.ToArray();
                PendingModified.Clear();
            }
        }
        lock (PendingErased)
        {
            if (PendingErased.Count > 0)
            {
                erased = PendingErased.ToArray();
                PendingErased.Clear();
            }
        }
        string docId = BoundDocId ?? "";
        string docName = BoundDocName;
        if (modified is { Length: > 0 })
            EventBuffer.Publish(CadEventKinds.EntityModified, docId, docName, modified);
        if (erased is { Length: > 0 })
            EventBuffer.Publish(CadEventKinds.EntityErased, docId, docName, erased);
    }

    public static CadSelectionSnapshot CaptureInteractiveSelection(Document doc, ObjectId[] objectIds)
    {
        string docId = GetDocumentId(doc.Database);
        using var tr = doc.Database.TransactionManager.StartOpenCloseTransaction();
        var entities = ReadEntities(tr, objectIds);
        var handles = entities.Select(e => e.Handle).ToArray();
        lock (Sync)
        {
            AuthorizedHandles[docId] = handles;
        }
        string docName = SafeDocName(doc);
        EventBuffer.Publish(CadEventKinds.SelectionChanged, docId, docName, handles);

        return new CadSelectionSnapshot(
            docId,
            docName,
            DateTimeOffset.UtcNow,
            "selection",
            entities,
            CadBridgeMetrics.SummarizeByLayer(entities),
            CadBridgeMetrics.SumLength(entities));
    }

    private static Task<object?> DispatchAsync(Func<object?> action, CancellationToken ct)
    {
        var item = new WorkItem { Action = action, Token = ct };
        Queue.Enqueue(item);
        // Trigger UI pump via WPF Dispatcher; Application.Idle acts as backup.
        var dispatcher = UiDispatcher;
        if (dispatcher != null && !dispatcher.HasShutdownStarted)
        {
            try { _ = dispatcher.BeginInvoke(new Action(DrainQueue), DispatcherPriority.Normal); }
            catch { /* Idle hook will still drain the queue. */ }
        }
        return item.Completion.Task;
    }

    private static void OnApplicationIdle(object? sender, EventArgs e)
    {
        DrainQueue();
        FlushPendingEvents();
    }

    private static void DrainQueue()
    {
        while (Queue.TryDequeue(out var item))
        {
            if (item.Token.IsCancellationRequested)
            {
                item.Completion.TrySetCanceled(item.Token);
                continue;
            }
            try
            {
                object? result = item.Action();
                item.Completion.TrySetResult(result);
            }
            catch (Exception ex)
            {
                item.Completion.TrySetException(ex);
            }
        }
    }

    public CadPingInfo Ping()
    {
        Document? doc = Application.DocumentManager.MdiActiveDocument;
        CadDocumentInfo? info = null;
        if (doc != null && string.IsNullOrEmpty(doc.CommandInProgress))
        {
            try { info = BuildDocumentInfo(doc); }
            catch { info = null; }
        }
        return new CadPingInfo(
            CadBridgeConstants.ProtocolVersion,
            true,
            $"nanoCAD/{Application.Version}",
            BoundDocId,
            info);
    }

    public CadDocumentInfo GetDocument(string? expectedDocumentId)
    {
        Document doc = ResolveActiveDocument(expectedDocumentId);
        return BuildDocumentInfo(doc);
    }

    public async Task<CadEventsBatch> PollEventsAsync(
        string? expectedDocumentId,
        long sinceSequence,
        int maxCount,
        int waitMs,
        CancellationToken ct = default)
    {
        await EventBuffer.WaitForNewAsync(sinceSequence, waitMs, ct).ConfigureAwait(false);
        string docId = BoundDocId ?? expectedDocumentId ?? "";
        string docName = BoundDocName;
        return EventBuffer.ReadSince(sinceSequence, maxCount, docId, docName);
    }

    public IReadOnlyList<CadLayerInfo> GetLayers(string? expectedDocumentId)
    {
        Document doc = ResolveActiveDocument(expectedDocumentId);
        using var tr = doc.Database.TransactionManager.StartOpenCloseTransaction();
        var layerTable = (LayerTable)tr.GetObject(doc.Database.LayerTableId, OpenMode.ForRead);
        var layers = new List<CadLayerInfo>();
        foreach (ObjectId id in layerTable)
        {
            if (tr.GetObject(id, OpenMode.ForRead) is not LayerTableRecord layer) continue;
            layers.Add(new CadLayerInfo(
                layer.Name,
                layer.IsOff,
                layer.IsFrozen,
                layer.IsLocked,
                layer.Color.ColorIndex));
        }
        return layers.OrderBy(l => l.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public CadSelectionSnapshot GetSelection(string? expectedDocumentId, bool includeModelWhenEmpty)
    {
        Document doc = ResolveActiveDocument(expectedDocumentId);
        string docId = GetDocumentId(doc.Database);
        using var tr = doc.Database.TransactionManager.StartOpenCloseTransaction();

        string scope = "selection";
        var ids = new List<ObjectId>();

        // 1. Prefer live pick-first selection if present.
        var implied = doc.Editor.SelectImplied();
        if (implied.Status == PromptStatus.OK && implied.Value != null && implied.Value.Count > 0)
        {
            ids.AddRange(implied.Value.GetObjectIds());
        }
        else
        {
            // 2. Otherwise use handles explicitly authorized via NVPSELECT.
            string[]? authorized;
            lock (Sync) AuthorizedHandles.TryGetValue(docId, out authorized);
            if (authorized is { Length: > 0 })
            {
                foreach (string raw in authorized)
                {
                    if (!long.TryParse(raw, System.Globalization.NumberStyles.HexNumber, null, out long hv))
                        continue;
                    if (doc.Database.TryGetObjectId(new Handle(hv), out ObjectId oid) && !oid.IsErased)
                        ids.Add(oid);
                }
            }
            // 3. Optional read-only ModelSpace snapshot fallback.
            if (ids.Count == 0 && includeModelWhenEmpty)
            {
                scope = "model";
                var bt = (BlockTable)tr.GetObject(doc.Database.BlockTableId, OpenMode.ForRead);
                var model = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
                foreach (ObjectId oid in model)
                {
                    if (!oid.IsErased) ids.Add(oid);
                }
            }
        }

        var entities = ReadEntities(tr, ids);
        return new CadSelectionSnapshot(
            docId,
            SafeDocName(doc),
            DateTimeOffset.UtcNow,
            scope,
            entities,
            CadBridgeMetrics.SummarizeByLayer(entities),
            CadBridgeMetrics.SumLength(entities));
    }

    public CadPreviewStatus ShowPreview(
        string? expectedDocumentId,
        IReadOnlyList<CadPreviewEntity> entities,
        int colorIndex,
        int leaseMs = 0)
    {
        Document doc = ResolveActiveDocument(expectedDocumentId);
        return CadTransientPreview.Show(doc, GetDocumentId(doc.Database), entities, colorIndex, leaseMs);
    }

    public CadPreviewStatus ClearPreview(string? expectedDocumentId)
    {
        Document doc = ResolveActiveDocument(expectedDocumentId);
        var (_, gen, modelCount, dbMod) = CadTransientPreview.Clear(doc);
        return new CadPreviewStatus(GetDocumentId(doc.Database), false, 0, gen, modelCount, dbMod);
    }

    public void ClearAllOnDisconnect() => CadTransientPreview.Clear();

    public CadBindingStoreState GetBindings(string? expectedDocumentId)
    {
        Document doc = ResolveActiveDocument(expectedDocumentId);
        return CadBindingStore.ReadReadOnly(doc.Database);
    }

    public CadChangePlan PlanChanges(
        string? expectedDocumentId,
        string graphKey,
        long graphRevision,
        IReadOnlyList<CadSyncEntity> entities)
    {
        Document doc = ResolveActiveDocument(expectedDocumentId);
        return CadSyncEngine.Plan(doc, GetDocumentId(doc.Database), graphKey, graphRevision, entities);
    }

    public CadApplyRequestStatus RequestApply(
        string? expectedDocumentId,
        string requestId,
        string graphKey,
        long graphRevision,
        IReadOnlyList<CadSyncEntity> entities,
        bool overwriteConflicts = false)
    {
        Document doc = ResolveActiveDocument(expectedDocumentId);
        string docId = GetDocumentId(doc.Database);
        var state = CadBindingStore.ReadReadOnly(doc.Database);
        if (state.AppliedRequestIds.Contains(requestId, StringComparer.Ordinal))
        {
            return new CadApplyRequestStatus(requestId, Guid.Empty, docId, graphKey, graphRevision,
                "duplicate_ignored", null, DateTimeOffset.UtcNow, "Запрос уже был применён ранее.");
        }
        lock (Sync)
        {
            if (PendingApplyRequest != null &&
                string.Equals(PendingApplyRequest.DocumentId, docId, StringComparison.Ordinal) &&
                !string.Equals(PendingApplyRequest.RequestId, requestId, StringComparison.Ordinal))
            {
                throw new CadBridgeException(CadBridgeErrorCodes.PendingRequestExists,
                    "В документе уже ожидает подтверждения другой запрос (NVPAPPLY).");
            }
        }
        var plan = CadSyncEngine.Plan(doc, docId, graphKey, graphRevision, entities);
        lock (Sync)
        {
            PendingApplyRequest = new PendingApply(docId, requestId, graphKey, graphRevision, entities.ToArray(), overwriteConflicts, plan);
        }
        try
        {
            doc.Editor.WriteMessage(
                $"\nПолучен запрос NVPAPPLY ({requestId}, граф «{graphKey}»): " +
                $"создать {plan.CreateCount}, обновить {plan.UpdateCount}, удалить {plan.DeleteCount}, " +
                $"без изменений {plan.UnchangedCount}, конфликтов {plan.ConflictCount}. Выполните NVPAPPLY для подтверждения.");
        }
        catch { }
        return new CadApplyRequestStatus(requestId, plan.PlanId, docId, graphKey, graphRevision,
            "pending_approval", plan, DateTimeOffset.UtcNow, "Ожидает подтверждения человеком (NVPAPPLY).");
    }

    public CadLiveSyncStatus GetLiveSyncStatus(string? expectedDocumentId)
    {
        Document doc = ResolveActiveDocument(expectedDocumentId);
        string docId = GetDocumentId(doc.Database);
        lock (Sync)
        {
            bool active = LiveSyncEnabled && string.Equals(LiveSyncDocId, docId, StringComparison.Ordinal);
            return new CadLiveSyncStatus(active, active ? LiveSyncDocId : null, active ? SafeDocName(doc) : null, active ? LiveSyncGraphKey : null);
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
        if (!string.Equals(changeOrigin, CadChangeOrigins.HumanLocal, StringComparison.Ordinal))
            throw new CadBridgeException(CadBridgeErrorCodes.LiveSyncForbidden,
                $"Auto Live Sync разрешён только для '{CadChangeOrigins.HumanLocal}'; получено '{changeOrigin}'.");

        Document doc = ResolveActiveDocument(expectedDocumentId);
        string docId = GetDocumentId(doc.Database);
        lock (Sync)
        {
            if (!LiveSyncEnabled || !string.Equals(LiveSyncDocId, docId, StringComparison.Ordinal) ||
                (LiveSyncGraphKey != null && !string.Equals(LiveSyncGraphKey, graphKey, StringComparison.Ordinal)))
                throw new CadBridgeException(CadBridgeErrorCodes.LiveSyncDisabled,
                    "Live Sync не включён для активного документа. Выполните команду NVPLIVESYNC в nanoCAD.");
        }

        try
        {
            if (Convert.ToInt32(Application.GetSystemVariable("CMDACTIVE")) != 0)
                throw new CadBridgeException(CadBridgeErrorCodes.HostBusy, "nanoCAD выполняет активную команду (CMDACTIVE != 0).");
        }
        catch (CadBridgeException) { throw; }
        catch { /* Proceed if CMDACTIVE variable cannot be queried. */ }

        Interlocked.Increment(ref SuppressSelfEventDepth);
        try
        {
            using var docLock = doc.LockDocument();
            var result = CadSyncEngine.Apply(
                doc, docId, requestId, graphKey, graphRevision,
                entities, overwriteConflicts, failAfterIndex: -1, skipConflicts: skipConflicts);
            try { doc.Editor.UpdateScreen(); } catch { }
            // Drain any self-events that slipped through before releasing suppression.
            lock (PendingModified) PendingModified.Clear();
            lock (PendingErased) PendingErased.Clear();
            return result;
        }
        finally
        {
            Interlocked.Decrement(ref SuppressSelfEventDepth);
        }
    }

    public static CadApplyResult ApprovePendingApply(Document doc, bool? overwriteOverride = null)
    {
        PendingApply pending;
        string docId = GetDocumentId(doc.Database);
        lock (Sync)
        {
            if (PendingApplyRequest is not { } req || !string.Equals(req.DocumentId, docId, StringComparison.Ordinal))
                throw new CadBridgeException(CadBridgeErrorCodes.NoPendingRequest,
                    "Нет ожидающего запроса NVPAPPLY для активного документа.");
            pending = req;
        }
        var result = CadSyncEngine.Apply(
            doc, docId, pending.RequestId, pending.GraphKey, pending.GraphRevision,
            pending.Entities, overwriteOverride ?? pending.OverwriteConflicts);
        lock (Sync) { PendingApplyRequest = null; }
        return result;
    }

    public static string GetStableDocumentId(Document doc) => GetDocumentId(doc.Database);

    private static Document ResolveActiveDocument(string? expectedDocumentId)
    {
        Document? doc = Application.DocumentManager.MdiActiveDocument;
        if (doc == null)
            throw new CadBridgeException(CadBridgeErrorCodes.NoDocument, "No active document in nanoCAD.");
        if (!string.IsNullOrEmpty(doc.CommandInProgress))
            throw new CadBridgeException(CadBridgeErrorCodes.HostBusy,
                $"nanoCAD is busy executing command '{doc.CommandInProgress}'.");
        string activeId = GetDocumentId(doc.Database);
        string activeName = SafeDocName(doc);
        if (!string.IsNullOrWhiteSpace(BoundDocId) &&
            !string.Equals(activeId, BoundDocId, StringComparison.Ordinal))
        {
            throw new CadBridgeException(CadBridgeErrorCodes.DocumentMismatch,
                $"Active document '{activeId}' ({activeName}) does not match bound document '{BoundDocId}'.");
        }
        if (!string.IsNullOrWhiteSpace(expectedDocumentId) &&
            !string.Equals(activeId, expectedDocumentId, StringComparison.Ordinal))
        {
            throw new CadBridgeException(CadBridgeErrorCodes.DocumentMismatch,
                $"Active document '{activeId}' ({activeName}) does not match expected document '{expectedDocumentId}'.");
        }
        return doc;
    }

    private static CadDocumentInfo BuildDocumentInfo(Document doc)
    {
        string docId = GetDocumentId(doc.Database);
        using var tr = doc.Database.TransactionManager.StartOpenCloseTransaction();
        var lt = (LayerTable)tr.GetObject(doc.Database.LayerTableId, OpenMode.ForRead);
        int layerCount = 0;
        foreach (ObjectId _ in lt) layerCount++;
        var bt = (BlockTable)tr.GetObject(doc.Database.BlockTableId, OpenMode.ForRead);
        var model = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
        int modelCount = 0;
        foreach (ObjectId oid in model) if (!oid.IsErased) modelCount++;

        var implied = doc.Editor.SelectImplied();
        int selCount = implied.Status == PromptStatus.OK && implied.Value != null
            ? implied.Value.Count
            : 0;
        if (selCount == 0)
        {
            lock (Sync)
            {
                if (AuthorizedHandles.TryGetValue(docId, out var saved))
                    selCount = saved.Length;
            }
        }

        return new CadDocumentInfo(
            docId,
            SafeDocName(doc),
            doc.IsNamedDrawing,
            true,
            layerCount,
            modelCount,
            selCount,
            Application.Version.ToString());
    }

    private static List<CadEntitySnapshot> ReadEntities(Transaction tr, IEnumerable<ObjectId> ids)
    {
        var list = new List<CadEntitySnapshot>();
        foreach (ObjectId id in ids)
        {
            if (id.IsNull || id.IsErased) continue;
            if (tr.GetObject(id, OpenMode.ForRead, false) is not Entity entity) continue;
            list.Add(SnapshotEntity(entity, tr));
        }
        return list;
    }

    internal static CadEntitySnapshot SnapshotEntity(Entity entity, Transaction? tr = null)
    {
        string handle = entity.Handle.ToString();
        string layer = entity.Layer ?? "0";
        int color = entity.ColorIndex;
        EntityBimRecord? bimRec = tr != null ? EntityBimRecord.ReadFromTransaction(entity, tr) : null;
        string? logicalType = bimRec?.LogicalType;
        CadBimMetadata? bim = bimRec?.Bim;

        switch (entity)
        {
            case Line line:
                bool is3d = logicalType == "Line3D"
                    || Math.Abs(line.StartPoint.Z) > 1e-9
                    || Math.Abs(line.EndPoint.Z) > 1e-9;
                if (is3d)
                {
                    var s3 = new CadPoint3(line.StartPoint.X, line.StartPoint.Y, line.StartPoint.Z);
                    var e3 = new CadPoint3(line.EndPoint.X, line.EndPoint.Y, line.EndPoint.Z);
                    return new CadEntitySnapshot(
                        handle, "Line3D", layer, color,
                        Length: line.Length, Area: null, Closed: false,
                        Start3: s3, End3: e3,
                        BoundsMin: new CadPoint3(Math.Min(s3.X, e3.X), Math.Min(s3.Y, e3.Y), Math.Min(s3.Z, e3.Z)),
                        BoundsMax: new CadPoint3(Math.Max(s3.X, e3.X), Math.Max(s3.Y, e3.Y), Math.Max(s3.Z, e3.Z)),
                        Bim: bim);
                }
                return new CadEntitySnapshot(
                    handle, "Line", layer, color,
                    Length: line.Length, Area: null, Closed: false,
                    Start: new CadPoint2(line.StartPoint.X, line.StartPoint.Y),
                    End: new CadPoint2(line.EndPoint.X, line.EndPoint.Y),
                    Bim: bim);
            case Circle circle:
                return new CadEntitySnapshot(
                    handle, "Circle", layer, color,
                    Length: 2.0 * Math.PI * circle.Radius,
                    Area: Math.PI * circle.Radius * circle.Radius,
                    Closed: true,
                    Center: new CadPoint2(circle.Center.X, circle.Center.Y),
                    Radius: circle.Radius,
                    Bim: bim);
            case Arc arc:
                return new CadEntitySnapshot(
                    handle, "Arc", layer, color,
                    Length: arc.Length, Area: null, Closed: false,
                    Center: new CadPoint2(arc.Center.X, arc.Center.Y),
                    Radius: arc.Radius,
                    StartAngleDeg: arc.StartAngle * 180.0 / Math.PI,
                    EndAngleDeg: arc.EndAngle * 180.0 / Math.PI,
                    Bim: bim);
            case Teigha.DatabaseServices.Polyline pl:
                var pts = new List<CadPoint2>(pl.NumberOfVertices);
                for (int i = 0; i < pl.NumberOfVertices; i++)
                {
                    var p = pl.GetPoint2dAt(i);
                    pts.Add(new CadPoint2(p.X, p.Y));
                }
                return new CadEntitySnapshot(
                    handle, "Polyline", layer, color,
                    Length: pl.Length,
                    Area: TryReadArea(pl),
                    Closed: pl.Closed,
                    Points: pts,
                    Bim: bim);
            case Polyline3d pl3:
                var pts3 = new List<CadPoint3>();
                if (tr != null)
                {
                    foreach (ObjectId vId in pl3)
                    {
                        if (tr.GetObject(vId, OpenMode.ForRead, false) is PolylineVertex3d v)
                            pts3.Add(new CadPoint3(v.Position.X, v.Position.Y, v.Position.Z));
                    }
                }
                CadPoint3? pmin = null, pmax = null;
                if (pts3.Count > 0)
                {
                    pmin = new CadPoint3(pts3.Min(p => p.X), pts3.Min(p => p.Y), pts3.Min(p => p.Z));
                    pmax = new CadPoint3(pts3.Max(p => p.X), pts3.Max(p => p.Y), pts3.Max(p => p.Z));
                }
                double? len3 = null;
                try { len3 = pl3.Length; } catch { }
                return new CadEntitySnapshot(
                    handle, "Polyline3D", layer, color,
                    Length: len3, Area: null, Closed: pl3.Closed,
                    Points3: pts3, BoundsMin: pmin, BoundsMax: pmax, Bim: bim);
            case Solid3d solid:
                CadPoint3? bmin = null, bmax = null;
                double? vol = null;
                try
                {
                    var ext = solid.GeometricExtents;
                    bmin = new CadPoint3(ext.MinPoint.X, ext.MinPoint.Y, ext.MinPoint.Z);
                    bmax = new CadPoint3(ext.MaxPoint.X, ext.MaxPoint.Y, ext.MaxPoint.Z);
                }
                catch { }
                try { vol = solid.MassProperties.Volume; } catch { }
                return new CadEntitySnapshot(
                    handle, logicalType ?? "Solid3d", layer, color,
                    Length: null, Area: null, Closed: true,
                    BoundsMin: bmin, BoundsMax: bmax, Volume: vol, Bim: bim);
            case Curve curve:
                double? len = null;
                try { len = curve.GetDistanceAtParameter(curve.EndParam); } catch { }
                return new CadEntitySnapshot(
                    handle, curve.GetType().Name, layer, color,
                    Length: len, Area: TryReadArea(curve), Closed: curve.Closed, Bim: bim);
            default:
                return new CadEntitySnapshot(
                    handle, logicalType ?? entity.GetType().Name, layer, color,
                    Length: null, Area: null, Closed: null, Bim: bim);
        }
    }

    private static double? TryReadArea(Curve curve)
    {
        try { return curve.Closed ? curve.Area : null; }
        catch { return null; }
    }

    private static string GetDocumentId(Database db) =>
        DocumentIds.GetOrAdd(db.UnmanagedObject, _ => Guid.NewGuid().ToString("N"));

    private static string SafeDocName(Document doc)
    {
        string raw = doc.Name ?? "Untitled";
        try { return Path.GetFileName(raw); }
        catch { return raw; }
    }
}
