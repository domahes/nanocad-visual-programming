using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Graph.Core;

namespace Graph.Editing;

public static class GraphSessionConstants
{
    public const int ProtocolVersion = 1;
    public const string DefaultPipeName = "nvp-editor-session-v1";
    public const int MaxMessageBytes = 1024 * 1024;
    public const int DefaultConnectTimeoutMs = 2000;
    public const int DefaultRequestTimeoutMs = 3000;

    public const string MethodPing = "session/ping";
    public const string MethodGetGraph = "session/get_graph";
    public const string MethodProposeChanges = "session/propose_changes";
    public const string MethodCompare = "session/compare";
    public const string MethodReject = "session/reject";
}

public static class GraphSessionErrorCodes
{
    public const string AccessRevoked = "access_revoked";
    public const string NoDocument = "no_document";
    public const string DocumentMismatch = "document_mismatch";
    public const string StaleRevision = "stale_revision";
    public const string CompetingProposal = "competing_proposal";
    public const string MissingProposal = "missing_proposal";
    public const string InvalidRequest = "invalid_request";
    public const string UnsupportedProtocol = "unsupported_protocol";
    public const string Timeout = "timeout";
    public const string Disconnected = "disconnected";
    public const string Forbidden = "forbidden";
    public const string InternalError = "internal_error";
}

public sealed class GraphSessionException : Exception
{
    public string Code { get; }

    public GraphSessionException(string code, string message, Exception? inner = null)
        : base(message, inner)
    {
        Code = code;
    }
}

public sealed record GraphSessionError(string Code, string Message);

public sealed record GraphSessionRequest(
    int ProtocolVersion,
    string Id,
    string Method,
    JsonElement? Params = null);

public sealed record GraphSessionResponse(
    int ProtocolVersion,
    string Id,
    bool Ok,
    JsonElement? Result = null,
    GraphSessionError? Error = null);

public sealed record GraphSessionPingInfo(
    int ProtocolVersion,
    bool AccessGranted,
    Guid? DocumentId,
    long? Revision,
    string? Title,
    bool HasPendingProposal);

public sealed record SessionCommandDto(
    string Op,
    string? Id = null,
    string? NewId = null,
    string? Type = null,
    JsonElement? Value = null,
    string? Source = null,
    string? Target = null,
    string? Port = null,
    bool? Enabled = null,
    string? Lacing = null,
    int? Level = null,
    bool? KeepListStructure = null)
{
    public static SessionCommandDto FromCommand(GraphCommand command) => command switch
    {
        AddNode a when NodeCatalog.TryDescribe(a.Type, out var d) && d!.HasBooleanValue => new("addNode", Id: a.Id, Type: a.Type, Value: JsonSerializer.SerializeToElement(a.BoolValue)),
        AddNode a when NodeCatalog.TryDescribe(a.Type, out var d) && d!.HasStringValue => new("addNode", Id: a.Id, Type: a.Type, Value: JsonSerializer.SerializeToElement(a.StringValue)),
        AddNode a => new("addNode", Id: a.Id, Type: a.Type, Value: JsonSerializer.SerializeToElement(a.Value)),
        RemoveNode r => new("removeNode", Id: r.Id),
        RenameNode rn => new("renameNode", Id: rn.Id, NewId: rn.NewId),
        SetNumber sn => new("setNumber", Id: sn.Id, Value: JsonSerializer.SerializeToElement(sn.Value)),
        SetBoolean sb => new("setBoolean", Id: sb.Id, Value: JsonSerializer.SerializeToElement(sb.Value)),
        SetString ss => new("setString", Id: ss.Id, Value: JsonSerializer.SerializeToElement(ss.Value)),
        SetFrozen sf => new("setFrozen", Id: sf.Id, Value: JsonSerializer.SerializeToElement(sf.Frozen)),
        SetLacing sl => new("setLacing", Id: sl.Id, Lacing: LacingCodec.Format(sl.Lacing)),
        SetInputLevel sil => new("setInputLevel", Id: sil.Id, Port: sil.Port, Level: sil.Level?.Level, KeepListStructure: sil.Level?.KeepListStructure),
        Connect c => new("connect", Source: c.Source, Target: c.Target, Port: c.Port),
        Disconnect d => new("disconnect", Target: d.Target, Port: d.Port),
        SetOutput so => new("setOutput", Id: so.Id, Enabled: so.Enabled),
        _ => throw new GraphSessionException(GraphSessionErrorCodes.InvalidRequest, $"Unsupported command type: {command.GetType().Name}")
    };

    public GraphCommand ToCommand()
    {
        return Op switch
        {
            "addNode" => BuildAddNode(),
            "removeNode" => new RemoveNode(Require(Id, "id")),
            "renameNode" => new RenameNode(Require(Id, "id"), Require(NewId, "newId")),
            "setNumber" => new SetNumber(Require(Id, "id"), ReadDouble(Value, "value")),
            "setBoolean" => new SetBoolean(Require(Id, "id"), ReadBool(Value, "value")),
            "setString" => new SetString(Require(Id, "id"), ReadString(Value, "value")),
            "setFrozen" => new SetFrozen(Require(Id, "id"), ReadBool(Value, "value")),
            "setLacing" => new SetLacing(Require(Id, "id"), ParseLacing(Lacing)),
            "setInputLevel" => new SetInputLevel(Require(Id, "id"), Require(Port, "port"),
                Level.HasValue ? new InputLevelSpec(Level.Value, KeepListStructure ?? false) : null),
            "connect" => new Connect(Require(Source, "source"), Require(Target, "target"), Require(Port, "port")),
            "disconnect" => new Disconnect(Require(Target, "target"), Require(Port, "port")),
            "setOutput" => new SetOutput(Require(Id, "id"), Enabled ?? throw new GraphSessionException(GraphSessionErrorCodes.InvalidRequest, "Missing enabled.")),
            _ => throw new GraphSessionException(GraphSessionErrorCodes.InvalidRequest, $"Unknown command op '{Op}'.")
        };
    }

    private AddNode BuildAddNode()
    {
        string id = Require(Id, "id");
        string type = Require(Type, "type");
        if (NodeCatalog.TryDescribe(type, out var desc) && desc!.HasBooleanValue)
            return new AddNode(id, type, BoolValue: Value is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } ? ReadBool(Value, "value") : false);
        if (NodeCatalog.TryDescribe(type, out var sDesc) && sDesc!.HasStringValue)
            return new AddNode(id, type, StringValue: Value is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } ? ReadString(Value, "value") : "");
        double num = Value is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } ? ReadDouble(Value, "value") : 0;
        return new AddNode(id, type, num);
    }

    private static string Require(string? value, string name) =>
        !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new GraphSessionException(GraphSessionErrorCodes.InvalidRequest, $"Missing '{name}'.");

    private static double ReadDouble(JsonElement? el, string name) =>
        el is { ValueKind: JsonValueKind.Number } e && e.TryGetDouble(out double d) && double.IsFinite(d)
            ? d
            : throw new GraphSessionException(GraphSessionErrorCodes.InvalidRequest, $"Expected finite number for '{name}'.");

    private static bool ReadBool(JsonElement? el, string name) =>
        el is { ValueKind: JsonValueKind.True } ? true
        : el is { ValueKind: JsonValueKind.False } ? false
        : throw new GraphSessionException(GraphSessionErrorCodes.InvalidRequest, $"Expected boolean for '{name}'.");

    private static string ReadString(JsonElement? el, string name) =>
        el is { ValueKind: JsonValueKind.String } e
            ? e.GetString() ?? ""
            : throw new GraphSessionException(GraphSessionErrorCodes.InvalidRequest, $"Expected string for '{name}'.");

    private static LacingMode ParseLacing(string? raw) =>
        LacingCodec.TryParse(raw, out var mode)
            ? mode
            : throw new GraphSessionException(GraphSessionErrorCodes.InvalidRequest, $"Invalid lacing mode '{raw}'.");
}

public sealed record SessionProposeParams(
    Guid DocumentId,
    long BaseRevision,
    IReadOnlyList<SessionCommandDto> Commands,
    string? Description = null);

public sealed record SessionProposalIdParams(Guid ProposalId);

public interface IGraphSessionHost
{
    bool AccessGranted { get; }
    GraphSessionPingInfo Ping();
    GraphSnapshot GetSharedGraph();
    ProposalReport SubmitProposal(Guid documentId, long baseRevision, IReadOnlyList<GraphCommand> commands, string? description);
    ProposalReport CompareProposal(Guid proposalId);
    ProposalReport RejectProposal(Guid proposalId);
}

internal static class GraphSessionFraming
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static async Task WriteAsync<T>(Stream stream, T payload, CancellationToken ct)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        if (json.Length > GraphSessionConstants.MaxMessageBytes)
            throw new GraphSessionException(GraphSessionErrorCodes.InvalidRequest, "Session message exceeds size limit.");
        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, json.Length);
        await stream.WriteAsync(header, 0, 4, ct).ConfigureAwait(false);
        await stream.WriteAsync(json, 0, json.Length, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public static async Task<T?> ReadAsync<T>(Stream stream, CancellationToken ct)
    {
        byte[] header = new byte[4];
        if (!await ReadExactAsync(stream, header, 4, ct).ConfigureAwait(false)) return default;
        int len = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (len <= 0 || len > GraphSessionConstants.MaxMessageBytes)
            throw new GraphSessionException(GraphSessionErrorCodes.InvalidRequest, $"Invalid frame length {len}.");
        byte[] body = new byte[len];
        if (!await ReadExactAsync(stream, body, len, ct).ConfigureAwait(false))
            throw new GraphSessionException(GraphSessionErrorCodes.Disconnected, "Connection closed prematurely.");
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
                throw new GraphSessionException(GraphSessionErrorCodes.Disconnected, "Unexpected EOF.");
            }
            offset += read;
        }
        return true;
    }
}

public sealed class GraphSessionServer : IDisposable
{
    private readonly IGraphSessionHost _host;
    private readonly string _pipeName;
    private readonly Func<Func<object?>, CancellationToken, Task<object?>>? _dispatcher;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loopTask;
    private int _started;
    private int _disposed;

    public string PipeName => _pipeName;
    public bool IsRunning => _loopTask != null && !_loopTask.IsCompleted && !_cts.IsCancellationRequested;

    public GraphSessionServer(
        IGraphSessionHost host,
        string pipeName = GraphSessionConstants.DefaultPipeName,
        Func<Func<object?>, CancellationToken, Task<object?>>? dispatcher = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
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
        try
        {
            using var wake = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            wake.Connect(50);
        }
        catch { }
        try { _loopTask?.Wait(1000); } catch { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Stop();
        _cts.Dispose();
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = new NamedPipeServerStream(
                    _pipeName, PipeDirection.InOut, 4, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested) break;
                await HandleConnectionAsync(pipe, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                if (ct.IsCancellationRequested) break;
                await Task.Delay(50, ct).ConfigureAwait(false);
            }
            finally
            {
                try { pipe?.Dispose(); } catch { }
            }
        }
    }

    private async Task HandleConnectionAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        GraphSessionRequest? req;
        try { req = await GraphSessionFraming.ReadAsync<GraphSessionRequest>(pipe, ct).ConfigureAwait(false); }
        catch (GraphSessionException ex) { await TryWriteAsync(pipe, Fail("", ex.Code, ex.Message), ct).ConfigureAwait(false); return; }
        catch (JsonException ex) { await TryWriteAsync(pipe, Fail("", GraphSessionErrorCodes.InvalidRequest, ex.Message), ct).ConfigureAwait(false); return; }
        if (req == null) return;
        var resp = await ProcessAsync(req, ct).ConfigureAwait(false);
        await TryWriteAsync(pipe, resp, ct).ConfigureAwait(false);
    }

    private async Task<GraphSessionResponse> ProcessAsync(GraphSessionRequest req, CancellationToken ct)
    {
        string id = req.Id ?? "";
        if (req.ProtocolVersion != GraphSessionConstants.ProtocolVersion)
            return Fail(id, GraphSessionErrorCodes.UnsupportedProtocol,
                $"Unsupported protocol version {req.ProtocolVersion}; expected {GraphSessionConstants.ProtocolVersion}.");

        if (string.Equals(req.Method, "session/accept", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(req.Method, "session/apply", StringComparison.OrdinalIgnoreCase))
        {
            return Fail(id, GraphSessionErrorCodes.Forbidden,
                "Proposals can only be accepted by a human in the WPF editor.");
        }

        Func<object?> action;
        try
        {
            action = req.Method switch
            {
                GraphSessionConstants.MethodPing => () => _host.Ping(),
                GraphSessionConstants.MethodGetGraph => () => _host.GetSharedGraph(),
                GraphSessionConstants.MethodProposeChanges => () =>
                {
                    var p = req.Params?.Deserialize<SessionProposeParams>(GraphSessionFraming.JsonOptions)
                        ?? throw new GraphSessionException(GraphSessionErrorCodes.InvalidRequest, "Missing proposal params.");
                    var commands = (p.Commands ?? Array.Empty<SessionCommandDto>()).Select(c => c.ToCommand()).ToArray();
                    if (commands.Length == 0)
                        throw new GraphSessionException(GraphSessionErrorCodes.InvalidRequest, "Proposal requires at least one command.");
                    return _host.SubmitProposal(p.DocumentId, p.BaseRevision, commands, p.Description);
                },
                GraphSessionConstants.MethodCompare => () =>
                {
                    var p = req.Params?.Deserialize<SessionProposalIdParams>(GraphSessionFraming.JsonOptions)
                        ?? throw new GraphSessionException(GraphSessionErrorCodes.InvalidRequest, "Missing proposalId.");
                    return _host.CompareProposal(p.ProposalId);
                },
                GraphSessionConstants.MethodReject => () =>
                {
                    var p = req.Params?.Deserialize<SessionProposalIdParams>(GraphSessionFraming.JsonOptions)
                        ?? throw new GraphSessionException(GraphSessionErrorCodes.InvalidRequest, "Missing proposalId.");
                    return _host.RejectProposal(p.ProposalId);
                },
                _ => throw new GraphSessionException(GraphSessionErrorCodes.InvalidRequest, $"Unknown session method '{req.Method}'.")
            };
        }
        catch (GraphSessionException ex) { return Fail(id, ex.Code, ex.Message); }
        catch (JsonException ex) { return Fail(id, GraphSessionErrorCodes.InvalidRequest, ex.Message); }

        try
        {
            object? result = _dispatcher != null
                ? await _dispatcher(action, ct).ConfigureAwait(false)
                : await Task.Run(action, ct).ConfigureAwait(false);
            var payload = JsonSerializer.SerializeToElement(result, GraphSessionFraming.JsonOptions);
            return new GraphSessionResponse(GraphSessionConstants.ProtocolVersion, id, true, payload, null);
        }
        catch (GraphSessionException ex) { return Fail(id, ex.Code, ex.Message); }
        catch (GraphException ex) { return Fail(id, ex.Code, ex.Message); }
        catch (OperationCanceledException) { return Fail(id, GraphSessionErrorCodes.Timeout, "Session request cancelled."); }
        catch (Exception ex) { return Fail(id, GraphSessionErrorCodes.InternalError, ex.Message); }
    }

    private static GraphSessionResponse Fail(string id, string code, string message) =>
        new(GraphSessionConstants.ProtocolVersion, id, false, null, new GraphSessionError(code, message));

    private static async Task TryWriteAsync(Stream stream, GraphSessionResponse resp, CancellationToken ct)
    {
        try { await GraphSessionFraming.WriteAsync(stream, resp, ct).ConfigureAwait(false); }
        catch { }
    }
}

public sealed class GraphSessionClient
{
    private readonly string _pipeName;
    private readonly int _connectTimeoutMs;
    private readonly int _requestTimeoutMs;

    public string PipeName => _pipeName;

    public GraphSessionClient(
        string pipeName = GraphSessionConstants.DefaultPipeName,
        int connectTimeoutMs = GraphSessionConstants.DefaultConnectTimeoutMs,
        int requestTimeoutMs = GraphSessionConstants.DefaultRequestTimeoutMs)
    {
        if (string.IsNullOrWhiteSpace(pipeName))
            throw new ArgumentException("Pipe name cannot be empty.", nameof(pipeName));
        _pipeName = pipeName;
        _connectTimeoutMs = connectTimeoutMs;
        _requestTimeoutMs = requestTimeoutMs;
    }

    public Task<GraphSessionPingInfo> PingAsync(CancellationToken ct = default) =>
        InvokeAsync<GraphSessionPingInfo>(GraphSessionConstants.MethodPing, null, ct);

    public Task<GraphSnapshot> GetGraphAsync(CancellationToken ct = default) =>
        InvokeAsync<GraphSnapshot>(GraphSessionConstants.MethodGetGraph, null, ct);

    public Task<ProposalReport> ProposeChangesAsync(
        Guid documentId,
        long baseRevision,
        IReadOnlyList<GraphCommand> commands,
        string? description = null,
        CancellationToken ct = default) =>
        InvokeAsync<ProposalReport>(
            GraphSessionConstants.MethodProposeChanges,
            new SessionProposeParams(documentId, baseRevision, commands.Select(SessionCommandDto.FromCommand).ToArray(), description),
            ct);

    public Task<ProposalReport> CompareProposalAsync(Guid proposalId, CancellationToken ct = default) =>
        InvokeAsync<ProposalReport>(GraphSessionConstants.MethodCompare, new SessionProposalIdParams(proposalId), ct);

    public Task<ProposalReport> RejectProposalAsync(Guid proposalId, CancellationToken ct = default) =>
        InvokeAsync<ProposalReport>(GraphSessionConstants.MethodReject, new SessionProposalIdParams(proposalId), ct);

    public async Task<GraphSessionResponse> SendRawAsync(GraphSessionRequest request, CancellationToken ct = default)
    {
        using var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync(_connectTimeoutMs, ct).ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            throw new GraphSessionException(GraphSessionErrorCodes.Timeout,
                $"Timed out connecting to editor session pipe '{_pipeName}'.", ex);
        }
        catch (IOException ex)
        {
            throw new GraphSessionException(GraphSessionErrorCodes.Disconnected,
                $"Unable to connect to editor session pipe '{_pipeName}': {ex.Message}", ex);
        }

        using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        reqCts.CancelAfter(_requestTimeoutMs);
        try
        {
            await GraphSessionFraming.WriteAsync(pipe, request, reqCts.Token).ConfigureAwait(false);
            var resp = await GraphSessionFraming.ReadAsync<GraphSessionResponse>(pipe, reqCts.Token).ConfigureAwait(false);
            return resp ?? throw new GraphSessionException(GraphSessionErrorCodes.Disconnected,
                "Editor session closed without response.");
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new GraphSessionException(GraphSessionErrorCodes.Timeout,
                $"Session request '{request.Method}' timed out after {_requestTimeoutMs} ms.", ex);
        }
        catch (IOException ex)
        {
            throw new GraphSessionException(GraphSessionErrorCodes.Disconnected,
                $"Editor session connection lost: {ex.Message}", ex);
        }
    }

    private async Task<T> InvokeAsync<T>(string method, object? parameters, CancellationToken ct)
    {
        JsonElement? paramEl = parameters != null
            ? JsonSerializer.SerializeToElement(parameters, GraphSessionFraming.JsonOptions)
            : null;
        var req = new GraphSessionRequest(
            GraphSessionConstants.ProtocolVersion, Guid.NewGuid().ToString("N"), method, paramEl);
        var resp = await SendRawAsync(req, ct).ConfigureAwait(false);
        if (!resp.Ok)
        {
            var err = resp.Error ?? new GraphSessionError(GraphSessionErrorCodes.InternalError, "Unknown session error.");
            throw new GraphSessionException(err.Code, err.Message);
        }
        if (resp.Result == null)
            throw new GraphSessionException(GraphSessionErrorCodes.InternalError, "Empty session response payload.");
        return resp.Result.Value.Deserialize<T>(GraphSessionFraming.JsonOptions)
            ?? throw new GraphSessionException(GraphSessionErrorCodes.InternalError, "Failed to deserialize session response.");
    }
}
