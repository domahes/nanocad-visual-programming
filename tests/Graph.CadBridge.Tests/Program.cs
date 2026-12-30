using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Graph.CadBridge;

namespace Graph.CadBridge.Tests;

internal static class Program
{
    private static int _passed;

    private static async Task<int> Main()
    {
        try
        {
            await Test("Handshake (cad/ping) и свойства документа (только чтение)", TestPingAndDocumentAsync);
            await Test("Чтение слоёв с флагами видимости/заморозки/блокировки", TestLayersAsync);
            await Test("Снимок выборки и точные суммы длин по слоям", TestSelectionAndLayerSumsAsync);
            await Test("Переключение между выборкой и полным пространством модели", TestModelFallbackAsync);
            await Test("Отказ при смене активного документа (document_mismatch)", TestDocumentSwitchRejectionAsync);
            await Test("Запрет методов записи, неизвестных команд и неверной версии протокола", TestSecurityAndProtocolErrorsAsync);
            await Test("Обработка тайм-аута и восстановление сервера после задержки", TestTimeoutAndRecoveryAsync);
            await Test("Чистый отказ при отсутствии/остановке канала (disconnected/timeout)", TestDisconnectHandlingAsync);
            await Test("Передача ошибки host_busy из диспетчера хоста", TestDispatcherHostBusyAsync);
            await Test("Временная геометрия: замена при пересчёте, очистка, смена документа и таймер аренды", TestTransientPreviewLifecycleAsync);
            await Test("Синхронизация v0.6: 10× без дубликатов, обновление тех же Handle, конфликт, идемпотентность, откат и чанки Xrecord", TestParametricSyncLifecycleAsync);
            await Test("События v1.2: кольцевой буфер, long-poll cad/events и типы событий DWG", TestEventsLifecycleAsync);
            await Test("Live Sync v1.3: ChangeOrigin, CMDACTIVE, SuppressSelfEvents, частичный конфликт и смена документа", TestLiveSyncPermissionsAndConflictsAsync);
            await Test("SolidOp3D DEF-004: LiveSnapshotHash исключает ложный конфликт при повторном Live Sync", TestSolidOp3DLiveSnapshotFingerprint);

            Console.WriteLine($"Пройдено {_passed} из {_passed}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"FAIL: {ex.Message}");
            return 1;
        }
    }

    private static async Task Test(string name, Func<Task> body)
    {
        await body();
        _passed++;
        Console.WriteLine("OK  " + name);
    }

    private static string UniquePipe() => $"nvp-cad-test-{Guid.NewGuid():N}";

    private static FakeCadReadAdapter BuildSampleAdapter()
    {
        var adapter = new FakeCadReadAdapter();
        adapter.AddDocument(
            documentId: "doc-1",
            name: "control-plan.dwg",
            layers: new[]
            {
                new CadLayerInfo("0", false, false, false, 7),
                new CadLayerInfo("Walls", false, false, true, 1),
                new CadLayerInfo("Columns", false, true, false, 3),
                new CadLayerInfo("Arcs", true, false, false, 5)
            },
            modelEntities: new[]
            {
                new CadEntitySnapshot("101", "Line", "Walls", 1, Length: 6000, Area: null, Closed: false,
                    Start: new CadPoint2(0, 0), End: new CadPoint2(6000, 0)),
                new CadEntitySnapshot("102", "Line", "Walls", 1, Length: 4000, Area: null, Closed: false,
                    Start: new CadPoint2(6000, 0), End: new CadPoint2(6000, 4000)),
                new CadEntitySnapshot("103", "Circle", "Columns", 3,
                    Length: 2 * Math.PI * 250, Area: Math.PI * 250 * 250, Closed: true,
                    Center: new CadPoint2(0, 0), Radius: 250),
                new CadEntitySnapshot("104", "Arc", "Arcs", 5,
                    Length: Math.PI * 5, Area: null, Closed: false,
                    Center: new CadPoint2(20, 20), Radius: 10, StartAngleDeg: 0, EndAngleDeg: 90)
            },
            selectionHandles: new[] { "101", "102", "103" },
            makeActive: true,
            bind: true);

        adapter.AddDocument(
            documentId: "doc-2",
            name: "other.dwg",
            layers: new[] { new CadLayerInfo("0", false, false, false, 7) },
            modelEntities: Array.Empty<CadEntitySnapshot>(),
            makeActive: false,
            bind: false);

        return adapter;
    }

    private static async Task TestPingAndDocumentAsync()
    {
        var adapter = BuildSampleAdapter();
        string pipe = UniquePipe();
        using var server = new CadBridgeServer(adapter, pipe);
        server.Start();

        var client = new CadBridgeClient(pipe);
        var ping = await client.PingAsync();
        Check(ping.ProtocolVersion == CadBridgeConstants.ProtocolVersion);
        Check(ping.ReadOnly);
        Check(ping.BoundDocumentId == "doc-1");
        Check(ping.ActiveDocument?.DocumentId == "doc-1");

        var doc = await client.GetDocumentAsync("doc-1");
        Check(doc.Name == "control-plan.dwg");
        Check(doc.ReadOnly);
        Check(doc.LayerCount == 4 && doc.ModelEntityCount == 4 && doc.SelectionCount == 3);
    }

    private static async Task TestLayersAsync()
    {
        var adapter = BuildSampleAdapter();
        string pipe = UniquePipe();
        using var server = new CadBridgeServer(adapter, pipe);
        server.Start();

        var layers = await new CadBridgeClient(pipe).GetLayersAsync("doc-1");
        Check(layers.Length == 4);
        var walls = layers.Single(l => l.Name == "Walls");
        var cols = layers.Single(l => l.Name == "Columns");
        var arcs = layers.Single(l => l.Name == "Arcs");
        Check(walls.IsLocked && !walls.IsOff && walls.ColorIndex == 1);
        Check(cols.IsFrozen && cols.ColorIndex == 3);
        Check(arcs.IsOff && arcs.ColorIndex == 5);
    }

    private static async Task TestSelectionAndLayerSumsAsync()
    {
        var adapter = BuildSampleAdapter();
        string pipe = UniquePipe();
        using var server = new CadBridgeServer(adapter, pipe);
        server.Start();

        var snap = await new CadBridgeClient(pipe).GetSelectionAsync("doc-1");
        Check(snap.DocumentId == "doc-1" && snap.Scope == "selection");
        Check(snap.Entities.Count == 3);
        Check(snap.LayerSummaries.Count == 2);

        var walls = snap.LayerSummaries.Single(s => s.Layer == "Walls");
        var cols = snap.LayerSummaries.Single(s => s.Layer == "Columns");
        Check(walls.EntityCount == 2 && Near(walls.TotalLength, 10000));
        Check(cols.EntityCount == 1 && Near(cols.TotalLength, 2 * Math.PI * 250));
        Check(Near(snap.TotalLength, 10000 + 2 * Math.PI * 250));
    }

    private static async Task TestModelFallbackAsync()
    {
        var adapter = BuildSampleAdapter();
        adapter.SetSelection("doc-1", Array.Empty<string>());
        string pipe = UniquePipe();
        using var server = new CadBridgeServer(adapter, pipe);
        server.Start();

        var client = new CadBridgeClient(pipe);
        var emptySel = await client.GetSelectionAsync("doc-1", includeModelWhenEmpty: false);
        Check(emptySel.Scope == "selection" && emptySel.Entities.Count == 0 && emptySel.TotalLength == 0);

        var modelSnap = await client.GetSelectionAsync("doc-1", includeModelWhenEmpty: true);
        Check(modelSnap.Scope == "model" && modelSnap.Entities.Count == 4);
        Check(Near(modelSnap.TotalLength, 10000 + 2 * Math.PI * 250 + Math.PI * 5));
    }

    private static async Task TestDocumentSwitchRejectionAsync()
    {
        var adapter = BuildSampleAdapter();
        string pipe = UniquePipe();
        using var server = new CadBridgeServer(adapter, pipe);
        server.Start();

        var client = new CadBridgeClient(pipe);
        adapter.SwitchDocument("doc-2");
        await ExpectError(() => client.GetSelectionAsync("doc-1"), CadBridgeErrorCodes.DocumentMismatch);
        await ExpectError(() => client.GetLayersAsync("doc-2"), CadBridgeErrorCodes.DocumentMismatch);

        adapter.BoundDocumentId = null;
        await ExpectError(() => client.GetDocumentAsync("doc-1"), CadBridgeErrorCodes.DocumentMismatch);
        var doc2 = await client.GetDocumentAsync("doc-2");
        Check(doc2.DocumentId == "doc-2");
    }

    private static async Task TestSecurityAndProtocolErrorsAsync()
    {
        var adapter = BuildSampleAdapter();
        string pipe = UniquePipe();
        using var server = new CadBridgeServer(adapter, pipe);
        server.Start();

        var client = new CadBridgeClient(pipe);
        foreach (var forbidden in new[] { "cad/draw", "cad/apply_plan", "cad/delete_entity", "cad/modify_layer" })
        {
            var resp = await client.SendRawAsync(new CadBridgeRequest(CadBridgeConstants.ProtocolVersion, "1", forbidden));
            Check(!resp.Ok && resp.Error?.Code == CadBridgeErrorCodes.ReadOnlyViolation);
        }

        var unknown = await client.SendRawAsync(new CadBridgeRequest(CadBridgeConstants.ProtocolVersion, "2", "cad/magic"));
        Check(!unknown.Ok && unknown.Error?.Code == CadBridgeErrorCodes.UnknownMethod);

        var badVer = await client.SendRawAsync(new CadBridgeRequest(99, "3", CadBridgeConstants.MethodPing));
        Check(!badVer.Ok && badVer.Error?.Code == CadBridgeErrorCodes.UnsupportedProtocol);
    }

    private static async Task TestTimeoutAndRecoveryAsync()
    {
        var adapter = BuildSampleAdapter();
        adapter.SimulatedDelayMs = 800;
        string pipe = UniquePipe();
        using var server = new CadBridgeServer(adapter, pipe);
        server.Start();

        var fastClient = new CadBridgeClient(pipe, connectTimeoutMs: 500, requestTimeoutMs: 180);
        await ExpectError(() => fastClient.GetDocumentAsync("doc-1"), CadBridgeErrorCodes.Timeout);

        adapter.SimulatedDelayMs = 0;
        await Task.Delay(900); // allow previous timed-out server thread to finish cleanly
        var doc = await new CadBridgeClient(pipe).GetDocumentAsync("doc-1");
        Check(doc.DocumentId == "doc-1");
    }

    private static async Task TestDisconnectHandlingAsync()
    {
        string pipe = UniquePipe();
        var client = new CadBridgeClient(pipe, connectTimeoutMs: 150, requestTimeoutMs: 200);
        await ExpectError(() => client.PingAsync(), CadBridgeErrorCodes.Timeout, CadBridgeErrorCodes.Disconnected);

        var adapter = BuildSampleAdapter();
        using (var server = new CadBridgeServer(adapter, pipe))
        {
            server.Start();
            var ping = await new CadBridgeClient(pipe).PingAsync();
            Check(ping.ProtocolVersion == 1);
        }
        await ExpectError(() => client.PingAsync(), CadBridgeErrorCodes.Timeout, CadBridgeErrorCodes.Disconnected);
    }

    private static async Task TestDispatcherHostBusyAsync()
    {
        var adapter = BuildSampleAdapter();
        string pipe = UniquePipe();
        using var server = new CadBridgeServer(
            adapter,
            pipe,
            dispatcher: (_, _) => Task.FromException<object?>(
                new CadBridgeException(CadBridgeErrorCodes.HostBusy, "nanoCAD is busy.")));
        server.Start();

        await ExpectError(() => new CadBridgeClient(pipe).GetDocumentAsync("doc-1"), CadBridgeErrorCodes.HostBusy);
    }

    private static async Task TestTransientPreviewLifecycleAsync()
    {
        var adapter = BuildSampleAdapter();
        string pipe = UniquePipe();
        using (var server = new CadBridgeServer(adapter, pipe))
        {
            server.Start();
            var client = new CadBridgeClient(pipe);

            // 1. Show 2 preview lines -> model count and DBMOD remain unchanged.
            var s1 = await client.ShowPreviewAsync(new[]
            {
                new CadPreviewEntity("Line", Start: new CadPoint2(0, 0), End: new CadPoint2(100, 0)),
                new CadPreviewEntity("Circle", Center: new CadPoint2(50, 50), Radius: 20)
            }, "doc-1");
            Check(s1.Active && s1.EntityCount == 2 && s1.Generation == 1 && s1.ModelEntityCount == 4 && s1.DbMod == 0);

            // 2. Replace with 1 line -> previous entities replaced, generation incremented.
            var s2 = await client.ShowPreviewAsync(new[]
            {
                new CadPreviewEntity("Line", Start: new CadPoint2(0, 0), End: new CadPoint2(120, 35))
            }, "doc-1");
            Check(s2.Active && s2.EntityCount == 1 && s2.Generation == 2 && s2.ModelEntityCount == 4 && s2.DbMod == 0);

            // 3. Explicit clear -> inactive, model unchanged.
            var cleared = await client.ClearPreviewAsync("doc-1");
            Check(!cleared.Active && cleared.EntityCount == 0 && cleared.ModelEntityCount == 4 && cleared.DbMod == 0);

            // 4. Auto-clear on lease expiration.
            var leased = await client.ShowPreviewAsync(new[]
            {
                new CadPreviewEntity("Line", Start: new CadPoint2(0, 0), End: new CadPoint2(10, 0))
            }, "doc-1", leaseMs: 120);
            Check(leased.Active && adapter.HasActivePreview);
            await Task.Delay(320);
            Check(!adapter.HasActivePreview);

            // 5. Auto-clear on document switch + document_mismatch rejection.
            await client.ShowPreviewAsync(new[]
            {
                new CadPreviewEntity("Line", Start: new CadPoint2(0, 0), End: new CadPoint2(10, 0))
            }, "doc-1");
            Check(adapter.HasActivePreview);
            adapter.SwitchDocument("doc-2");
            Check(!adapter.HasActivePreview);
            await ExpectError(() => client.ShowPreviewAsync(new[]
            {
                new CadPreviewEntity("Line", Start: new CadPoint2(0, 0), End: new CadPoint2(10, 0))
            }, "doc-1"), CadBridgeErrorCodes.DocumentMismatch);

            // 6. Auto-clear on server Stop/Dispose.
            adapter.SwitchDocument("doc-1");
            await client.ShowPreviewAsync(new[]
            {
                new CadPreviewEntity("Line", Start: new CadPoint2(0, 0), End: new CadPoint2(10, 0))
            }, "doc-1");
            Check(adapter.HasActivePreview);
        }
        Check(!adapter.HasActivePreview);
    }

    private static async Task TestParametricSyncLifecycleAsync()
    {
        var adapter = new FakeCadReadAdapter();
        adapter.AddDocument("sync-doc", "truss.dwg",
            new[] { new CadLayerInfo("0", false, false, false, 7) },
            Array.Empty<CadEntitySnapshot>(), makeActive: true, bind: true);
        string pipe = UniquePipe();
        using var server = new CadBridgeServer(adapter, pipe);
        server.Start();
        var client = new CadBridgeClient(pipe);

        CadSyncEntity[] Truss(double half, double rise) => new[]
        {
            new CadSyncEntity("leftSlope", "Line", "0", Start: new CadPoint2(0, 0), End: new CadPoint2(half, rise)),
            new CadSyncEntity("rightSlope", "Line", "0", Start: new CadPoint2(half, rise), End: new CadPoint2(half * 2, 0)),
            new CadSyncEntity("base", "Line", "0", Start: new CadPoint2(0, 0), End: new CadPoint2(half * 2, 0))
        };

        // 1. Apply 10x -> strictly 3 objects, identical handles, 0 duplicates.
        var initial = adapter.ApplySyncDirect("req-0", "truss", 0, Truss(60, 35));
        Check(initial.Created == 3 && initial.ModelEntityCount == 3);
        string[] handles = initial.Bindings.OrderBy(b => b.OutputId).Select(b => b.Handle).ToArray();
        for (int i = 1; i <= 9; i++)
        {
            var repeat = adapter.ApplySyncDirect($"req-{i}", "truss", 0, Truss(60, 35));
            Check(repeat.Created == 0 && repeat.Updated == 0 && repeat.Unchanged == 3 && repeat.ModelEntityCount == 3);
            Check(repeat.Bindings.OrderBy(b => b.OutputId).Select(b => b.Handle).SequenceEqual(handles));
        }

        // 2. Parametric resize -> updates SAME 3 handles in-place.
        var planResize = await client.PlanChangesAsync("truss", 1, Truss(80, 50), "sync-doc");
        Check(planResize.UpdateCount == 3 && planResize.CreateCount == 0 && planResize.DeleteCount == 0 && planResize.ConflictCount == 0);
        var reqStatus = await client.RequestApplyAsync("req-resize", "truss", 1, Truss(80, 50), "sync-doc");
        Check(reqStatus.Status == "pending_approval");
        var resized = adapter.ApprovePendingApply();
        Check(resized.Updated == 3 && resized.ModelEntityCount == 3);
        Check(resized.Bindings.OrderBy(b => b.OutputId).Select(b => b.Handle).SequenceEqual(handles));

        // 3. Idempotent requestId -> duplicate_ignored.
        var dup = await client.RequestApplyAsync("req-resize", "truss", 1, Truss(80, 50), "sync-doc");
        Check(dup.Status == "duplicate_ignored");

        // 4. Manual edit conflict detection blocks overwrite until explicitly forced.
        var baseBinding = resized.Bindings.Single(b => b.OutputId == "base");
        adapter.ReplaceEntity("sync-doc", new CadEntitySnapshot(baseBinding.Handle, "Line", "0", 256, 200, null, false,
            Start: new CadPoint2(0, 10), End: new CadPoint2(200, 10)));
        var conflictPlan = await client.PlanChangesAsync("truss", 2, Truss(60, 35), "sync-doc");
        Check(conflictPlan.ConflictCount >= 1);
        await ExpectError(() => Task.Run(() => adapter.ApplySyncDirect("req-conflict", "truss", 2, Truss(60, 35), overwriteConflicts: false)),
            CadBridgeErrorCodes.ManualEditConflict);
        var forced = adapter.ApplySyncDirect("req-force", "truss", 2, Truss(60, 35), overwriteConflicts: true);
        Check(forced.Updated == 3 && forced.ModelEntityCount == 3);

        // 5. Mid-transaction rollback leaves model & bindings intact.
        var beforeRollback = await client.GetBindingsAsync("sync-doc");
        await ExpectError(() => Task.Run(() => adapter.ApplySyncDirect("req-rb", "rollback", 0, Truss(10, 5), failAfterIndex: 1)),
            CadBridgeErrorCodes.TransactionFailed);
        var afterRollback = await client.GetBindingsAsync("sync-doc");
        Check(afterRollback.Bindings.Count == beforeRollback.Bindings.Count &&
              afterRollback.AppliedRequestIds.Count == beforeRollback.AppliedRequestIds.Count);

        // 6. Xrecord chunk serialization round-trip + remote cad/apply still forbidden.
        var chunks = afterRollback.ToChunks(64);
        Check(chunks.Count > 2);
        var restored = CadBindingStoreState.FromChunks(chunks);
        Check(restored.Bindings.Count == afterRollback.Bindings.Count &&
              restored.AppliedRequestIds.SequenceEqual(afterRollback.AppliedRequestIds));
        var forbidden = await client.SendRawAsync(new CadBridgeRequest(CadBridgeConstants.ProtocolVersion, "x", "cad/apply"));
        Check(!forbidden.Ok && forbidden.Error?.Code == CadBridgeErrorCodes.ReadOnlyViolation);
    }

    private static async Task TestEventsLifecycleAsync()
    {
        // 1. Ring buffer overflow and wakeup semantics.
        var buffer = new CadEventBuffer(capacity: 16);
        for (int i = 0; i < 20; i++)
            buffer.Publish(CadEventKinds.EntityModified, "doc-a", "A.dwg", new[] { i.ToString("x") });
        var overflowBatch = buffer.ReadSince(1, 32, "doc-a", "A.dwg");
        Check(overflowBatch.Overflowed && overflowBatch.Events.Count == 16 && overflowBatch.LatestSequence == 20);
        long latest = overflowBatch.LatestSequence;
        var waitTask = buffer.WaitForNewAsync(latest, 1500);
        buffer.Publish(CadEventKinds.CommandEnded, "doc-a", "A.dwg", commandName: "MOVE");
        await waitTask;
        var wokeBatch = buffer.ReadSince(latest, 10, "doc-a", "A.dwg");
        Check(!wokeBatch.Overflowed && wokeBatch.Events.Count == 1 && wokeBatch.Events[0].Kind == CadEventKinds.CommandEnded);

        // 2. Live cad/events RPC over Named Pipe with long-poll wakeup.
        string pipe = UniquePipe();
        var adapter = BuildSampleAdapter();
        adapter.AddDocument("ev-doc-2", "Second.dwg",
            new[] { new CadLayerInfo("0", false, false, false, 7) },
            Array.Empty<CadEntitySnapshot>(), makeActive: false, bind: false);
        using var server = new CadBridgeServer(adapter, pipe);
        server.Start();
        var client = new CadBridgeClient(pipe, 1000, 2000);

        var init = await client.PollEventsAsync(0, "doc-1", 64, 0);
        long seq = init.LatestSequence;
        var pollTask = client.PollEventsAsync(seq, "doc-1", 64, 1500);
        await Task.Delay(80);
        adapter.NotifyEntityModified("doc-1", new[] { "A1" });
        adapter.NotifyEntityErased("doc-1", new[] { "A2" });
        adapter.NotifySelectionChanged("doc-1", new[] { "A1" });
        adapter.NotifyCommandEnded("doc-1", "_MOVE");
        var received = await pollTask;
        Check(received.Events.Count >= 1 && received.Events.Any(e => e.Kind == CadEventKinds.EntityModified));
        seq = received.LatestSequence;
        var rest = await client.PollEventsAsync(seq, "doc-1", 64, 200);
        var allKinds = received.Events.Concat(rest.Events).Select(e => e.Kind).ToHashSet(StringComparer.Ordinal);
        Check(allKinds.Contains(CadEventKinds.EntityModified));
        Check(allKinds.Contains(CadEventKinds.EntityErased));
        Check(allKinds.Contains(CadEventKinds.SelectionChanged));
        Check(allKinds.Contains(CadEventKinds.CommandEnded));

        adapter.SwitchDocument("ev-doc-2");
        var switched = await client.PollEventsAsync(rest.LatestSequence, "doc-1", 64, 500);
        Check(switched.Events.Any(e => e.Kind == CadEventKinds.DocumentActivated && e.DocumentId == "ev-doc-2"));
    }

    private static async Task TestLiveSyncPermissionsAndConflictsAsync()
    {
        string pipe = UniquePipe();
        var adapter = new FakeCadReadAdapter();
        adapter.AddDocument("ls-doc", "LiveSync.dwg",
            new[] { new CadLayerInfo("0", false, false, false, 7) },
            Array.Empty<CadEntitySnapshot>(), makeActive: true, bind: false);
        adapter.AddDocument("ls-doc-2", "Other.dwg",
            new[] { new CadLayerInfo("0", false, false, false, 7) },
            Array.Empty<CadEntitySnapshot>(), makeActive: false, bind: false);
        using var server = new CadBridgeServer(adapter, pipe);
        server.Start();
        var client = new CadBridgeClient(pipe, 1000, 2000);

        CadSyncEntity[] Truss(double half, double rise) => new[]
        {
            new CadSyncEntity("leftSlope", "Line", "0", new CadPoint2(0, 0), new CadPoint2(half, rise)),
            new CadSyncEntity("rightSlope", "Line", "0", new CadPoint2(half, rise), new CadPoint2(half * 2, 0)),
            new CadSyncEntity("base", "Line", "0", new CadPoint2(0, 0), new CadPoint2(half * 2, 0))
        };

        // 1. HumanLocal before EnableLiveSync -> live_sync_disabled.
        var stOff = await client.GetLiveSyncStatusAsync("ls-doc");
        Check(!stOff.Enabled);
        await ExpectError(() => client.ApplyLiveSyncAsync("ls-1", "truss", 1, CadChangeOrigins.HumanLocal, Truss(60, 35), "ls-doc"),
            CadBridgeErrorCodes.LiveSyncDisabled);

        // 2. EnableLiveSync -> McpAgent and ExternalTool still forbidden.
        adapter.EnableLiveSync("ls-doc");
        var stOn = await client.GetLiveSyncStatusAsync("ls-doc");
        Check(stOn.Enabled && stOn.DocumentId == "ls-doc");
        await ExpectError(() => client.ApplyLiveSyncAsync("ls-mcp", "truss", 1, CadChangeOrigins.McpAgent, Truss(60, 35), "ls-doc"),
            CadBridgeErrorCodes.LiveSyncForbidden);
        await ExpectError(() => client.ApplyLiveSyncAsync("ls-ext", "truss", 1, CadChangeOrigins.ExternalTool, Truss(60, 35), "ls-doc"),
            CadBridgeErrorCodes.LiveSyncForbidden);

        // 3. CMDACTIVE != 0 -> host_busy.
        adapter.SimulatedBusy = true;
        await ExpectError(() => client.ApplyLiveSyncAsync("ls-busy", "truss", 1, CadChangeOrigins.HumanLocal, Truss(60, 35), "ls-doc"),
            CadBridgeErrorCodes.HostBusy);
        adapter.SimulatedBusy = false;

        // 4. Initial HumanLocal apply succeeds without emitting self entity_modified event.
        var evCursor = (await client.PollEventsAsync(0, "ls-doc", 64, 0)).LatestSequence;
        var applied = await client.ApplyLiveSyncAsync("ls-ok-1", "truss", 1, CadChangeOrigins.HumanLocal, Truss(60, 35), "ls-doc");
        Check(applied.Status == "applied" && applied.Created == 3 && applied.ModelEntityCount == 3);
        var selfEvents = await client.PollEventsAsync(evCursor, "ls-doc", 64, 80);
        Check(!selfEvents.Events.Any(e => e.Kind == CadEventKinds.EntityModified));

        // 5. Partial conflict: manually edit one handle, skipConflicts pauses only that handle and updates others.
        var baseBinding = applied.Bindings.Single(b => b.OutputId == "base");
        adapter.ReplaceEntity("ls-doc", new CadEntitySnapshot(baseBinding.Handle, "Line", "0", 256, 200, null, false,
            Start: new CadPoint2(0, 15), End: new CadPoint2(200, 15)));
        var partial = await client.ApplyLiveSyncAsync("ls-partial", "truss", 2, CadChangeOrigins.HumanLocal, Truss(80, 50), "ls-doc",
            overwriteConflicts: false, skipConflicts: true);
        Check(partial.Status == "partial_conflicts" && partial.Updated == 2 && partial.ConflictCount == 1 &&
              partial.PausedConflictHandles != null && partial.PausedConflictHandles.Contains(baseBinding.Handle));

        // 6. Explicit overwriteConflicts resolves the paused conflict.
        var forced = await client.ApplyLiveSyncAsync("ls-force", "truss", 2, CadChangeOrigins.HumanLocal, Truss(80, 50), "ls-doc",
            overwriteConflicts: true, skipConflicts: true);
        Check(forced.Status == "applied" && forced.Updated == 1 && forced.ConflictCount == 0);

        // 7. Switching active document disables LiveSync automatically.
        adapter.SwitchDocument("ls-doc-2");
        var stAfterSwitch = await client.GetLiveSyncStatusAsync("ls-doc-2");
        Check(!stAfterSwitch.Enabled);
    }

    private static Task TestSolidOp3DLiveSnapshotFingerprint()
    {
        var bim = new CadBimMetadata("Column", "K2", "Concrete", "L1");
        var outer = new CadSyncEntity("outer", "Box3D", "0", Origin3: new CadPoint3(30, 0, 0), Width: 12, Depth: 12, Height: 20);
        var inner = new CadSyncEntity("inner", "Box3D", "0", Origin3: new CadPoint3(33, 3, -1), Width: 6, Depth: 6, Height: 22);
        var solid = new CadSyncEntity("hollowCol", "SolidOp3D", "0",
            Bim: bim, SolidOp: "Subtract",
            BoundsMin3: new CadPoint3(30, 0, 0), BoundsMax3: new CadPoint3(42, 12, 20),
            Operands: new[] { outer, inner },
            GeometryQuality: "estimated_preview_only");
        var innerBigger = inner with { Width = 8, Depth = 8 };
        var solidChanged = solid with { Operands = new[] { outer, innerBigger } };

        var liveSnap = new CadEntitySnapshot("55B", "SolidOp3D", "0", 256, null, null, null,
            BoundsMin: new CadPoint3(30, 0, 0), BoundsMax: new CadPoint3(42, 12, 20), Bim: bim);
        var liveMoved = liveSnap with { BoundsMin = new CadPoint3(35, 0, 0), BoundsMax = new CadPoint3(47, 12, 20) };

        var targetHash = CadGeometryFingerprint.Compute(solid);
        var liveHash = CadGeometryFingerprint.Compute(liveSnap);
        Check(!string.Equals(targetHash, liveHash, StringComparison.OrdinalIgnoreCase));

        var binding = new CadObjectBinding("g1", "hollowCol", "55B", "SolidOp3D", targetHash, DateTimeOffset.UtcNow, liveHash);
        var liveMap = new System.Collections.Generic.Dictionary<string, CadEntitySnapshot>(StringComparer.OrdinalIgnoreCase) { ["55B"] = liveSnap };
        var movedMap = new System.Collections.Generic.Dictionary<string, CadEntitySnapshot>(StringComparer.OrdinalIgnoreCase) { ["55B"] = liveMoved };

        // 1. Unchanged target + unchanged live snapshot -> unchanged (0 conflicts).
        var p1 = CadPlanEngine.BuildPlan("doc", "g1", 2, new[] { solid }, new[] { binding }, liveMap);
        Check(p1.ConflictCount == 0 && p1.UnchangedCount == 1 && p1.Changes.Single().Action == "unchanged");

        // 2. Modified target operand + unchanged live snapshot -> update (0 conflicts).
        var p2 = CadPlanEngine.BuildPlan("doc", "g1", 3, new[] { solidChanged }, new[] { binding }, liveMap);
        Check(p2.ConflictCount == 0 && p2.UpdateCount == 1 && p2.Changes.Single().Action == "update");

        // 3. Unchanged target + manually moved live snapshot -> conflict (1 conflict).
        var p3 = CadPlanEngine.BuildPlan("doc", "g1", 4, new[] { solid }, new[] { binding }, movedMap);
        Check(p3.ConflictCount == 1 && p3.Changes.Single().Action == "conflict");

        return Task.CompletedTask;
    }

    private static async Task ExpectError(Func<Task> action, params string[] expectedCodes)
    {
        try
        {
            await action();
            throw new Exception($"Expected CadBridgeException ({string.Join("|", expectedCodes)}) but succeeded.");
        }
        catch (CadBridgeException ex) when (expectedCodes.Contains(ex.Code, StringComparer.Ordinal))
        {
            // Expected.
        }
    }

    private static bool Near(double actual, double expected) => Math.Abs(actual - expected) < 1e-6;

    private static void Check(bool ok, [CallerArgumentExpression("ok")] string? expr = null)
    {
        if (!ok) throw new Exception($"Assertion failed: {expr}");
    }
}
