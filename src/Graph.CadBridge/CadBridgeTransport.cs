using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Graph.CadBridge;

public static class CadBridgeFraming
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static async Task WriteAsync<T>(Stream stream, T payload, CancellationToken ct)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        if (json.Length > CadBridgeConstants.MaxMessageBytes)
            throw new CadBridgeException(CadBridgeErrorCodes.InvalidRequest,
                $"Message size {json.Length} exceeds limit {CadBridgeConstants.MaxMessageBytes}.");
        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, json.Length);
        await stream.WriteAsync(header, 0, header.Length, ct).ConfigureAwait(false);
        await stream.WriteAsync(json, 0, json.Length, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public static async Task<T?> ReadAsync<T>(Stream stream, CancellationToken ct)
    {
        byte[] header = new byte[4];
        bool hasHeader = await ReadExactAsync(stream, header, 4, ct).ConfigureAwait(false);
        if (!hasHeader) return default;
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0 || length > CadBridgeConstants.MaxMessageBytes)
            throw new CadBridgeException(CadBridgeErrorCodes.InvalidRequest,
                $"Invalid frame length {length}.");
        byte[] body = new byte[length];
        bool hasBody = await ReadExactAsync(stream, body, length, ct).ConfigureAwait(false);
        if (!hasBody)
            throw new CadBridgeException(CadBridgeErrorCodes.Disconnected,
                "Connection closed before message body finished.");
        return JsonSerializer.Deserialize<T>(body, JsonOptions);
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, int count, CancellationToken ct)
    {
        int offset = 0;
        while (offset < count)
        {
            int read = await stream.ReadAsync(buffer, offset, count - offset, ct).ConfigureAwait(false);
            if (read == 0)
            {
                if (offset == 0) return false;
                throw new CadBridgeException(CadBridgeErrorCodes.Disconnected,
                    "Unexpected end of stream.");
            }
            offset += read;
        }
        return true;
    }
}

public sealed class CadBridgeServer : IDisposable
{
    private static readonly string[] WritePrefixes =
    {
        "cad/draw", "cad/write", "cad/apply", "cad/create",
        "cad/delete", "cad/modify", "cad/update", "cad/set"
    };

    private readonly ICadReadAdapter _adapter;
    private readonly string _pipeName;
    private readonly Func<Func<object?>, CancellationToken, Task<object?>>? _dispatcher;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loopTask;
    private int _started;
    private int _disposed;

    public string PipeName => _pipeName;
    public bool IsRunning => _loopTask != null && !_loopTask.IsCompleted && !_cts.IsCancellationRequested;

    public CadBridgeServer(
        ICadReadAdapter adapter,
        string pipeName = CadBridgeConstants.DefaultPipeName,
        Func<Func<object?>, CancellationToken, Task<object?>>? dispatcher = null)
    {
        _adapter = adapter ?? throw new ArgumentNullException(nameof(adapter));
        if (string.IsNullOrWhiteSpace(pipeName))
            throw new ArgumentException("Pipe name cannot be empty.", nameof(pipeName));
        _pipeName = pipeName;
        _dispatcher = dispatcher;
    }

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return;
        _loopTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    public void Stop()
    {
        if (_cts.IsCancellationRequested) return;
        _cts.Cancel();
        if (_adapter is ICadPreviewAdapter preview)
        {
            try
            {
                if (_dispatcher != null)
                    _ = _dispatcher(() => { preview.ClearAllOnDisconnect(); return null; }, CancellationToken.None).Wait(500);
                else
                    preview.ClearAllOnDisconnect();
            }
            catch { /* Best-effort transient cleanup during shutdown. */ }
        }
        try
        {
            // Unblock WaitForConnectionAsync if listening.
            using var wake = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            wake.Connect(50);
        }
        catch { /* Server may already be stopped or busy. */ }
        try { _loopTask?.Wait(1000); } catch { /* Ignore shutdown cancellation. */ }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Stop();
        _cts.Dispose();
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        const int maxInstances = 4;
        using var slots = new SemaphoreSlim(maxInstances, maxInstances);
        var active = new System.Collections.Generic.List<Task>();
        while (!ct.IsCancellationRequested)
        {
            bool acquired = false;
            NamedPipeServerStream? pipe = null;
            try
            {
                await slots.WaitAsync(ct).ConfigureAwait(false);
                acquired = true;
                pipe = new NamedPipeServerStream(
                    _pipeName,
                    PipeDirection.InOut,
                    maxInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested)
                {
                    pipe.Dispose();
                    slots.Release();
                    acquired = false;
                    break;
                }

                NamedPipeServerStream connected = pipe;
                pipe = null;
                acquired = false;
                var task = Task.Run(async () =>
                {
                    try { await HandleConnectionAsync(connected, ct).ConfigureAwait(false); }
                    finally
                    {
                        try { connected.Dispose(); } catch { }
                        slots.Release();
                    }
                }, CancellationToken.None);
                lock (active)
                {
                    active.RemoveAll(t => t.IsCompleted);
                    active.Add(task);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                if (pipe != null) { try { pipe.Dispose(); } catch { } }
                if (acquired) slots.Release();
                break;
            }
            catch (Exception)
            {
                if (pipe != null) { try { pipe.Dispose(); } catch { } }
                if (acquired) slots.Release();
                // Keep listening across transient client disconnects/errors.
                if (ct.IsCancellationRequested) break;
                try { await Task.Delay(50, ct).ConfigureAwait(false); } catch { break; }
            }
        }
        Task[] pending;
        lock (active) pending = active.ToArray();
        try { await Task.WhenAny(Task.WhenAll(pending), Task.Delay(500)).ConfigureAwait(false); } catch { }
    }

    private async Task HandleConnectionAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        CadBridgeRequest? request;
        try
        {
            request = await CadBridgeFraming.ReadAsync<CadBridgeRequest>(pipe, ct).ConfigureAwait(false);
        }
        catch (CadBridgeException ex)
        {
            await TryWriteAsync(pipe, Fail("", ex.Code, ex.Message), ct).ConfigureAwait(false);
            return;
        }
        catch (JsonException ex)
        {
            await TryWriteAsync(pipe, Fail("", CadBridgeErrorCodes.InvalidRequest, ex.Message), ct).ConfigureAwait(false);
            return;
        }

        if (request == null) return; // Wake-up ping on shutdown.
        CadBridgeResponse response = await ProcessAsync(request, ct).ConfigureAwait(false);
        await TryWriteAsync(pipe, response, ct).ConfigureAwait(false);
    }

    private async Task<CadBridgeResponse> ProcessAsync(CadBridgeRequest request, CancellationToken ct)
    {
        string id = request.Id ?? "";
        if (request.ProtocolVersion != CadBridgeConstants.ProtocolVersion)
        {
            return Fail(id, CadBridgeErrorCodes.UnsupportedProtocol,
                $"Unsupported protocol version {request.ProtocolVersion}; expected {CadBridgeConstants.ProtocolVersion}.");
        }
        if (string.IsNullOrWhiteSpace(request.Method))
            return Fail(id, CadBridgeErrorCodes.InvalidRequest, "Missing method name.");

        foreach (string prefix in WritePrefixes)
        {
            if (request.Method.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return Fail(id, CadBridgeErrorCodes.ReadOnlyViolation,
                    $"Method '{request.Method}' is forbidden: v0.5A bridge is read-only.");
            }
        }

        Func<object?> action;
        try
        {
            action = request.Method switch
            {
                CadBridgeConstants.MethodPing => () => _adapter.Ping(),
                CadBridgeConstants.MethodGetDocument => () =>
                {
                    var p = DeserializeParams<CadDocumentRequestParams>(request.Params);
                    return _adapter.GetDocument(p?.ExpectedDocumentId);
                },
                CadBridgeConstants.MethodGetLayers => () =>
                {
                    var p = DeserializeParams<CadDocumentRequestParams>(request.Params);
                    return _adapter.GetLayers(p?.ExpectedDocumentId);
                },
                CadBridgeConstants.MethodGetSelection => () =>
                {
                    var p = DeserializeParams<CadSelectionRequestParams>(request.Params);
                    return _adapter.GetSelection(p?.ExpectedDocumentId, p?.IncludeModelWhenEmpty ?? false);
                },
                CadBridgeConstants.MethodPreviewShow when _adapter is ICadPreviewAdapter preview => () =>
                {
                    var p = DeserializeParams<CadPreviewShowParams>(request.Params)
                        ?? throw new CadBridgeException(CadBridgeErrorCodes.InvalidRequest, "Missing preview params.");
                    return preview.ShowPreview(p.ExpectedDocumentId, p.Entities ?? Array.Empty<CadPreviewEntity>(), p.ColorIndex, p.LeaseMs);
                },
                CadBridgeConstants.MethodPreviewClear when _adapter is ICadPreviewAdapter preview => () =>
                {
                    var p = DeserializeParams<CadDocumentRequestParams>(request.Params);
                    return preview.ClearPreview(p?.ExpectedDocumentId);
                },
                CadBridgeConstants.MethodGetBindings when _adapter is ICadSyncAdapter sync => () =>
                {
                    var p = DeserializeParams<CadDocumentRequestParams>(request.Params);
                    return sync.GetBindings(p?.ExpectedDocumentId);
                },
                CadBridgeConstants.MethodPlanChanges when _adapter is ICadSyncAdapter sync => () =>
                {
                    var p = DeserializeParams<CadPlanRequestParams>(request.Params)
                        ?? throw new CadBridgeException(CadBridgeErrorCodes.InvalidRequest, "Missing plan params.");
                    return sync.PlanChanges(p.ExpectedDocumentId, p.GraphKey, p.GraphRevision, p.Entities ?? Array.Empty<CadSyncEntity>());
                },
                CadBridgeConstants.MethodRequestApply when _adapter is ICadSyncAdapter sync => () =>
                {
                    var p = DeserializeParams<CadRequestApplyParams>(request.Params)
                        ?? throw new CadBridgeException(CadBridgeErrorCodes.InvalidRequest, "Missing request_apply params.");
                    return sync.RequestApply(p.ExpectedDocumentId, p.RequestId, p.GraphKey, p.GraphRevision,
                        p.Entities ?? Array.Empty<CadSyncEntity>(), p.OverwriteConflicts);
                },
                CadBridgeConstants.MethodLiveSyncStatus when _adapter is ICadLiveSyncAdapter liveSync => () =>
                {
                    var p = DeserializeParams<CadDocumentRequestParams>(request.Params);
                    return liveSync.GetLiveSyncStatus(p?.ExpectedDocumentId);
                },
                CadBridgeConstants.MethodLiveSync when _adapter is ICadLiveSyncAdapter liveSync => () =>
                {
                    var p = DeserializeParams<CadLiveSyncParams>(request.Params)
                        ?? throw new CadBridgeException(CadBridgeErrorCodes.InvalidRequest, "Missing live_sync params.");
                    return liveSync.ApplyLiveSync(p.ExpectedDocumentId, p.RequestId, p.GraphKey, p.GraphRevision,
                        p.ChangeOrigin ?? "", p.Entities ?? Array.Empty<CadSyncEntity>(), p.OverwriteConflicts, p.SkipConflicts);
                },
                CadBridgeConstants.MethodPollEvents when _adapter is ICadEventAdapter => null!,
                _ => throw new CadBridgeException(CadBridgeErrorCodes.UnknownMethod,
                    $"Unknown method '{request.Method}'.")
            };
        }
        catch (CadBridgeException ex)
        {
            return Fail(id, ex.Code, ex.Message);
        }
        catch (JsonException ex)
        {
            return Fail(id, CadBridgeErrorCodes.InvalidRequest, $"Invalid params: {ex.Message}");
        }

        // Long-poll event reads stay off the host UI dispatcher so they never stall nanoCAD.
        if (request.Method == CadBridgeConstants.MethodPollEvents && _adapter is ICadEventAdapter eventsAdapter)
        {
            try
            {
                var p = DeserializeParams<CadEventsRequestParams>(request.Params) ?? new CadEventsRequestParams();
                CadEventsBatch batch = await eventsAdapter.PollEventsAsync(
                    p.ExpectedDocumentId, p.SinceSequence, p.MaxCount, p.WaitMs, ct).ConfigureAwait(false);
                JsonElement payload = JsonSerializer.SerializeToElement(batch, CadBridgeFraming.JsonOptions);
                return new CadBridgeResponse(CadBridgeConstants.ProtocolVersion, id, true, payload, null);
            }
            catch (CadBridgeException ex)
            {
                return Fail(id, ex.Code, ex.Message);
            }
            catch (OperationCanceledException)
            {
                return Fail(id, CadBridgeErrorCodes.Timeout, "Request cancelled or timed out.");
            }
            catch (Exception ex)
            {
                return Fail(id, CadBridgeErrorCodes.InternalError, ex.Message);
            }
        }

        try
        {
            object? result = _dispatcher != null
                ? await _dispatcher(action, ct).ConfigureAwait(false)
                : await Task.Run(action, ct).ConfigureAwait(false);
            JsonElement payload = JsonSerializer.SerializeToElement(result, CadBridgeFraming.JsonOptions);
            return new CadBridgeResponse(CadBridgeConstants.ProtocolVersion, id, true, payload, null);
        }
        catch (CadBridgeException ex)
        {
            return Fail(id, ex.Code, ex.Message);
        }
        catch (OperationCanceledException)
        {
            return Fail(id, CadBridgeErrorCodes.Timeout, "Request cancelled or timed out.");
        }
        catch (Exception ex)
        {
            return Fail(id, CadBridgeErrorCodes.InternalError, ex.Message);
        }
    }

    private static T? DeserializeParams<T>(JsonElement? element)
    {
        if (element == null || element.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return default;
        return element.Value.Deserialize<T>(CadBridgeFraming.JsonOptions);
    }

    private static CadBridgeResponse Fail(string id, string code, string message) =>
        new(CadBridgeConstants.ProtocolVersion, id, false, null, new CadBridgeError(code, message));

    private static async Task TryWriteAsync(Stream stream, CadBridgeResponse response, CancellationToken ct)
    {
        try { await CadBridgeFraming.WriteAsync(stream, response, ct).ConfigureAwait(false); }
        catch { /* Client may already have disconnected after timeout. */ }
    }
}

public sealed class CadBridgeClient
{
    private readonly string _pipeName;
    private readonly int _connectTimeoutMs;
    private readonly int _requestTimeoutMs;

    public string PipeName => _pipeName;

    public CadBridgeClient(
        string pipeName = CadBridgeConstants.DefaultPipeName,
        int connectTimeoutMs = CadBridgeConstants.DefaultConnectTimeoutMs,
        int requestTimeoutMs = CadBridgeConstants.DefaultRequestTimeoutMs)
    {
        if (string.IsNullOrWhiteSpace(pipeName))
            throw new ArgumentException("Pipe name cannot be empty.", nameof(pipeName));
        _pipeName = pipeName;
        _connectTimeoutMs = connectTimeoutMs;
        _requestTimeoutMs = requestTimeoutMs;
    }

    public async Task<CadPingInfo> PingAsync(CancellationToken ct = default) =>
        await InvokeAsync<CadPingInfo>(CadBridgeConstants.MethodPing, null, ct).ConfigureAwait(false);

    public async Task<CadDocumentInfo> GetDocumentAsync(string? expectedDocumentId = null, CancellationToken ct = default) =>
        await InvokeAsync<CadDocumentInfo>(
            CadBridgeConstants.MethodGetDocument,
            new CadDocumentRequestParams(expectedDocumentId),
            ct).ConfigureAwait(false);

    public async Task<CadLayerInfo[]> GetLayersAsync(string? expectedDocumentId = null, CancellationToken ct = default) =>
        await InvokeAsync<CadLayerInfo[]>(
            CadBridgeConstants.MethodGetLayers,
            new CadDocumentRequestParams(expectedDocumentId),
            ct).ConfigureAwait(false);

    public async Task<CadSelectionSnapshot> GetSelectionAsync(
        string? expectedDocumentId = null,
        bool includeModelWhenEmpty = false,
        CancellationToken ct = default) =>
        await InvokeAsync<CadSelectionSnapshot>(
            CadBridgeConstants.MethodGetSelection,
            new CadSelectionRequestParams(expectedDocumentId, includeModelWhenEmpty),
            ct).ConfigureAwait(false);

    public async Task<CadPreviewStatus> ShowPreviewAsync(
        IReadOnlyList<CadPreviewEntity> entities,
        string? expectedDocumentId = null,
        int colorIndex = 4,
        int leaseMs = 0,
        CancellationToken ct = default) =>
        await InvokeAsync<CadPreviewStatus>(
            CadBridgeConstants.MethodPreviewShow,
            new CadPreviewShowParams(expectedDocumentId, entities, colorIndex, leaseMs),
            ct).ConfigureAwait(false);

    public async Task<CadPreviewStatus> ClearPreviewAsync(
        string? expectedDocumentId = null,
        CancellationToken ct = default) =>
        await InvokeAsync<CadPreviewStatus>(
            CadBridgeConstants.MethodPreviewClear,
            new CadDocumentRequestParams(expectedDocumentId),
            ct).ConfigureAwait(false);

    public async Task<CadBindingStoreState> GetBindingsAsync(
        string? expectedDocumentId = null,
        CancellationToken ct = default) =>
        await InvokeAsync<CadBindingStoreState>(
            CadBridgeConstants.MethodGetBindings,
            new CadDocumentRequestParams(expectedDocumentId),
            ct).ConfigureAwait(false);

    public async Task<CadChangePlan> PlanChangesAsync(
        string graphKey,
        long graphRevision,
        IReadOnlyList<CadSyncEntity> entities,
        string? expectedDocumentId = null,
        CancellationToken ct = default) =>
        await InvokeAsync<CadChangePlan>(
            CadBridgeConstants.MethodPlanChanges,
            new CadPlanRequestParams(expectedDocumentId, graphKey, graphRevision, entities),
            ct).ConfigureAwait(false);

    public async Task<CadApplyRequestStatus> RequestApplyAsync(
        string requestId,
        string graphKey,
        long graphRevision,
        IReadOnlyList<CadSyncEntity> entities,
        string? expectedDocumentId = null,
        bool overwriteConflicts = false,
        CancellationToken ct = default) =>
        await InvokeAsync<CadApplyRequestStatus>(
            CadBridgeConstants.MethodRequestApply,
            new CadRequestApplyParams(expectedDocumentId, requestId, graphKey, graphRevision, entities, overwriteConflicts),
            ct).ConfigureAwait(false);

    public async Task<CadEventsBatch> PollEventsAsync(
        long sinceSequence,
        string? expectedDocumentId = null,
        int maxCount = 64,
        int waitMs = 350,
        CancellationToken ct = default) =>
        await InvokeAsync<CadEventsBatch>(
            CadBridgeConstants.MethodPollEvents,
            new CadEventsRequestParams(expectedDocumentId, sinceSequence, maxCount, waitMs),
            ct).ConfigureAwait(false);

    public async Task<CadLiveSyncStatus> GetLiveSyncStatusAsync(
        string? expectedDocumentId = null,
        CancellationToken ct = default) =>
        await InvokeAsync<CadLiveSyncStatus>(
            CadBridgeConstants.MethodLiveSyncStatus,
            new CadDocumentRequestParams(expectedDocumentId),
            ct).ConfigureAwait(false);

    public async Task<CadApplyResult> ApplyLiveSyncAsync(
        string requestId,
        string graphKey,
        long graphRevision,
        string changeOrigin,
        IReadOnlyList<CadSyncEntity> entities,
        string? expectedDocumentId = null,
        bool overwriteConflicts = false,
        bool skipConflicts = true,
        CancellationToken ct = default) =>
        await InvokeAsync<CadApplyResult>(
            CadBridgeConstants.MethodLiveSync,
            new CadLiveSyncParams(expectedDocumentId, requestId, graphKey, graphRevision, changeOrigin, entities, overwriteConflicts, skipConflicts),
            ct).ConfigureAwait(false);

    public async Task<CadBridgeResponse> SendRawAsync(CadBridgeRequest request, CancellationToken ct = default)
    {
        using var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync(_connectTimeoutMs, ct).ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            throw new CadBridgeException(CadBridgeErrorCodes.Timeout,
                $"Timed out connecting to pipe '{_pipeName}'.", ex);
        }
        catch (IOException ex)
        {
            throw new CadBridgeException(CadBridgeErrorCodes.Disconnected,
                $"Unable to connect to pipe '{_pipeName}': {ex.Message}", ex);
        }

        using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        reqCts.CancelAfter(_requestTimeoutMs);
        try
        {
            await CadBridgeFraming.WriteAsync(pipe, request, reqCts.Token).ConfigureAwait(false);
            var response = await CadBridgeFraming.ReadAsync<CadBridgeResponse>(pipe, reqCts.Token).ConfigureAwait(false);
            if (response == null)
                throw new CadBridgeException(CadBridgeErrorCodes.Disconnected,
                    "Bridge closed connection without sending a response.");
            return response;
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new CadBridgeException(CadBridgeErrorCodes.Timeout,
                $"Request '{request.Method}' timed out after {_requestTimeoutMs} ms.", ex);
        }
        catch (IOException ex)
        {
            throw new CadBridgeException(CadBridgeErrorCodes.Disconnected,
                $"Bridge connection lost: {ex.Message}", ex);
        }
    }

    private async Task<T> InvokeAsync<T>(string method, object? parameters, CancellationToken ct)
    {
        JsonElement? paramElement = parameters != null
            ? JsonSerializer.SerializeToElement(parameters, CadBridgeFraming.JsonOptions)
            : null;
        var req = new CadBridgeRequest(
            CadBridgeConstants.ProtocolVersion,
            Guid.NewGuid().ToString("N"),
            method,
            paramElement);
        var resp = await SendRawAsync(req, ct).ConfigureAwait(false);
        if (!resp.Ok)
        {
            var err = resp.Error ?? new CadBridgeError(CadBridgeErrorCodes.InternalError, "Unknown bridge error.");
            throw new CadBridgeException(err.Code, err.Message);
        }
        if (resp.Result == null)
            throw new CadBridgeException(CadBridgeErrorCodes.InternalError, "Empty result payload.");
        return resp.Result.Value.Deserialize<T>(CadBridgeFraming.JsonOptions)
            ?? throw new CadBridgeException(CadBridgeErrorCodes.InternalError, "Failed to deserialize result.");
    }
}
