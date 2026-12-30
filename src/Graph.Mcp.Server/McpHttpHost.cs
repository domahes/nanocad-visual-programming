using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Channels;

namespace Graph.Mcp.Server;

public sealed record McpHttpOptions(
    string ListenPrefix,
    string AuthToken,
    IReadOnlyList<string>? AllowedOrigins = null,
    bool AllowRemoteBind = false,
    int MaxConcurrency = 16,
    int MaxBodyBytes = 1024 * 1024,
    int RequestTimeoutMs = 30000);

/// <summary>Streamable HTTP transport (POST JSON-RPC / SSE, GET SSE, DELETE session) with Bearer auth and Origin guard.</summary>
public sealed class McpHttpHost : IDisposable
{
    public const string SessionHeader = "Mcp-Session-Id";

    private sealed class SessionState
    {
        public string Id { get; }
        public CancellationTokenSource Cts { get; } = new();
        public McpConnectionContext Context { get; }
        public Channel<string> Notifications { get; } = Channel.CreateBounded<string>(
            new BoundedChannelOptions(128) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
        private int _streamActive;
        private long _lastActivity = DateTime.UtcNow.Ticks;
        public void Touch() => Interlocked.Exchange(ref _lastActivity, DateTime.UtcNow.Ticks);
        public bool IsIdle => Volatile.Read(ref _streamActive)==0 &&
            DateTime.UtcNow.Ticks-Interlocked.Read(ref _lastActivity)>TimeSpan.FromMinutes(30).Ticks;
        public bool TryClaimStream() => Interlocked.CompareExchange(ref _streamActive, 1, 0) == 0;
        public void ReleaseStream() { Touch(); Interlocked.Exchange(ref _streamActive, 0); }
        public SessionState(string id)
        {
            Id = id;
            Context = new McpConnectionContext(json => Notifications.Writer.TryWrite(json));
        }
        public void Close()
        {
            Cts.Cancel();
            Context.Dispose();
            Notifications.Writer.TryComplete();
            // Requests may have just captured the token source. Keep it valid until
            // the state is released by those requests; no background timer is attached.
        }
    }

    private readonly McpServer _server;
    private readonly McpHttpOptions _options;
    private readonly byte[] _expectedTokenBytes;
    private readonly string[] _allowedOrigins;
    private readonly HttpListener _listener = new();
    private readonly ConcurrentDictionary<string, SessionState> _sessions = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _concurrency;
    private readonly object _sessionCreationLock = new();
    private const int MaxSessions = 32;
    private readonly CancellationTokenSource _shutdownCts = new();
    private Task? _acceptLoop;
    private int _started;
    private int _disposed;

    public string ListenPrefix => _options.ListenPrefix;
    public int ActiveSessions => _sessions.Count;
    public bool IsRunning => _listener.IsListening && !_shutdownCts.IsCancellationRequested;

    public McpHttpHost(McpServer server, McpHttpOptions options)
    {
        _server = server ?? throw new ArgumentNullException(nameof(server));
        _options = options ?? throw new ArgumentNullException(nameof(options));

        if (string.IsNullOrWhiteSpace(options.ListenPrefix) || !options.ListenPrefix.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("ListenPrefix must start with http://.", nameof(options));
        string prefix = options.ListenPrefix.EndsWith("/") ? options.ListenPrefix : options.ListenPrefix + "/";
        var uri = new Uri(prefix);
        bool isLoopback = uri.Host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
                          || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                          || uri.Host.Equals("::1", StringComparison.OrdinalIgnoreCase)
                          || uri.Host.Equals("[::1]", StringComparison.OrdinalIgnoreCase);
        if (!isLoopback && !options.AllowRemoteBind)
            throw new ArgumentException("Non-loopback HTTP bind requires explicit --allow-remote flag.", nameof(options));
        if (string.IsNullOrWhiteSpace(options.AuthToken) || options.AuthToken.Length < 8)
            throw new ArgumentException("HTTP auth token must be set and at least 8 characters long.", nameof(options));
        if (options.MaxConcurrency is < 1 or > 256)
            throw new ArgumentException("MaxConcurrency must be between 1 and 256.", nameof(options));
        if (options.MaxBodyBytes < 1024)
            throw new ArgumentException("MaxBodyBytes must be at least 1024 bytes.", nameof(options));
        if (options.RequestTimeoutMs is < 50 or > 120000)
            throw new ArgumentException("RequestTimeoutMs must be between 50 and 120000 ms.", nameof(options));

        _options = options with { ListenPrefix = prefix };
        _expectedTokenBytes = Encoding.UTF8.GetBytes(options.AuthToken);
        _allowedOrigins = (options.AllowedOrigins ?? Array.Empty<string>())
            .Where(o => !string.IsNullOrWhiteSpace(o))
            .Select(o => o.Trim().TrimEnd('/'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        _concurrency = new SemaphoreSlim(options.MaxConcurrency, options.MaxConcurrency);
        _listener.Prefixes.Add(prefix);
    }

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return;
        _listener.Start();
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_shutdownCts.Token));
    }

    public void Stop()
    {
        if (_shutdownCts.IsCancellationRequested) return;
        _shutdownCts.Cancel();
        foreach (var kv in _sessions)
        {
            if (_sessions.TryRemove(kv.Key, out var state))
            {
                try { state.Close(); } catch { }
            }
        }
        try { if (_listener.IsListening) _listener.Stop(); } catch { }
        try { _acceptLoop?.Wait(1500); } catch { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Stop();
        try { _listener.Close(); } catch { }
        _concurrency.Dispose();
        _shutdownCts.Dispose();
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener.IsListening)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await _listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (HttpListenerException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception)
            {
                if (ct.IsCancellationRequested) break;
                await Task.Delay(25, ct).ConfigureAwait(false);
                continue;
            }

            _ = Task.Run(() => HandleContextAsync(ctx, ct), ct);
        }
    }

    private async Task HandleContextAsync(HttpListenerContext ctx, CancellationToken shutdownCt)
    {
        var req = ctx.Request;
        var resp = ctx.Response;
        try
        {
            // 1. Origin allowlist (DNS rebinding guard)
            string? origin = req.Headers["Origin"];
            if (!string.IsNullOrWhiteSpace(origin) && !IsOriginAllowed(origin))
            {
                await WriteErrorAsync(resp, 403, "Forbidden: origin is not allowed.").ConfigureAwait(false);
                return;
            }

            // 2. Bearer token auth (constant-time compare, never echoes token)
            if (!IsAuthorized(req.Headers["Authorization"]))
            {
                resp.Headers["WWW-Authenticate"] = "Bearer realm=\"nanocad-graph-mcp\"";
                await WriteErrorAsync(resp, 401, "Unauthorized: valid Bearer token required.").ConfigureAwait(false);
                return;
            }

            switch (req.HttpMethod?.ToUpperInvariant())
            {
                case "DELETE":
                    await HandleDeleteAsync(req, resp).ConfigureAwait(false);
                    break;
                case "GET":
                    await HandleGetSseAsync(req, resp, shutdownCt).ConfigureAwait(false);
                    break;
                case "POST":
                    await HandlePostAsync(req, resp, shutdownCt).ConfigureAwait(false);
                    break;
                default:
                    resp.Headers["Allow"] = "GET, POST, DELETE";
                    await WriteErrorAsync(resp, 405, "Method Not Allowed.").ConfigureAwait(false);
                    break;
            }
        }
        catch (HttpListenerException) { /* Client disconnected mid-response. */ }
        catch (IOException) { /* Client disconnected mid-response. */ }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            try { await WriteErrorAsync(resp, 500, "Internal server error.").ConfigureAwait(false); } catch { }
        }
        finally
        {
            try { resp.Close(); } catch { }
        }
    }

    private async Task HandleDeleteAsync(HttpListenerRequest req, HttpListenerResponse resp)
    {
        string? sessionId = req.Headers[SessionHeader];
        if (string.IsNullOrWhiteSpace(sessionId) || !_sessions.TryRemove(sessionId, out var state))
        {
            await WriteErrorAsync(resp, 404, "Session not found.").ConfigureAwait(false);
            return;
        }
        try { state.Close(); } catch { }
        resp.StatusCode = 200;
        await WriteJsonAsync(resp, "{\"closed\":true}").ConfigureAwait(false);
    }

    private async Task HandleGetSseAsync(HttpListenerRequest req, HttpListenerResponse resp, CancellationToken shutdownCt)
    {
        string? sessionId = req.Headers[SessionHeader];
        if (string.IsNullOrWhiteSpace(sessionId) || !_sessions.TryGetValue(sessionId, out var state))
        {
            await WriteErrorAsync(resp, 404, "Session not found.").ConfigureAwait(false);
            return;
        }
        if (!state.TryClaimStream())
        {
            await WriteErrorAsync(resp, 409, "Session already has an active GET event stream.").ConfigureAwait(false);
            return;
        }
        try
        {
            resp.StatusCode = 200;
            resp.ContentType = "text/event-stream; charset=utf-8";
            resp.Headers["Cache-Control"] = "no-cache";
            resp.SendChunked = true;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(shutdownCt, state.Cts.Token);
            async Task Send(string frame)
            {
                var bytes = Encoding.UTF8.GetBytes(frame);
                await resp.OutputStream.WriteAsync(bytes, 0, bytes.Length, linked.Token).ConfigureAwait(false);
                await resp.OutputStream.FlushAsync(linked.Token).ConfigureAwait(false);
            }
            await Send(": connected\n\n").ConfigureAwait(false);
            while (!linked.IsCancellationRequested)
            {
                using var heartbeat = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
                heartbeat.CancelAfter(TimeSpan.FromSeconds(5));
                try
                {
                    string payload = await state.Notifications.Reader.ReadAsync(heartbeat.Token).ConfigureAwait(false);
                    await Send($"event: message\ndata: {payload}\n\n").ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!linked.IsCancellationRequested)
                {
                    // Detect a dropped HTTP connection even while the CAD document is idle.
                    await Send(": keepalive\n\n").ConfigureAwait(false);
                }
                catch (ChannelClosedException) { return; }
            }
        }
        catch (OperationCanceledException) { }
        finally { state.ReleaseStream(); }
    }

    private async Task HandlePostAsync(HttpListenerRequest req, HttpListenerResponse resp, CancellationToken shutdownCt)
    {
        if (req.ContentLength64 > _options.MaxBodyBytes)
        {
            await WriteErrorAsync(resp, 413, $"Payload exceeds limit of {_options.MaxBodyBytes} bytes.").ConfigureAwait(false);
            return;
        }

        string? body = await ReadBodyBoundedAsync(req.InputStream, _options.MaxBodyBytes, shutdownCt).ConfigureAwait(false);
        if (body == null)
        {
            await WriteErrorAsync(resp, 413, $"Payload exceeds limit of {_options.MaxBodyBytes} bytes.").ConfigureAwait(false);
            return;
        }

        bool isInitialize = false;
        try
        {
            if (JsonNode.Parse(body) is JsonObject obj &&
                string.Equals(obj["method"]?.GetValue<string>(), "initialize", StringComparison.Ordinal))
                isInitialize = true;
        }
        catch { /* Let McpServer return structured -32700 parse error. */ }

        string? sessionId = req.Headers[SessionHeader];
        SessionState? session = null;
        if (isInitialize)
        {
            lock (_sessionCreationLock)
            {
                foreach (var kv in _sessions)
                    if (kv.Value.IsIdle && _sessions.TryRemove(kv.Key,out var idle))idle.Close();
                if (_sessions.Count < MaxSessions)
                {
                    sessionId = Guid.NewGuid().ToString("N");
                    session = new SessionState(sessionId);
                    _sessions[sessionId] = session;
                    resp.Headers[SessionHeader] = sessionId;
                }
            }
            if (session == null)
            {
                await WriteErrorAsync(resp, 429, "Too many active MCP sessions.").ConfigureAwait(false);
                return;
            }
        }
        else if (!string.IsNullOrWhiteSpace(sessionId))
        {
            if (!_sessions.TryGetValue(sessionId, out session))
            {
                await WriteErrorAsync(resp, 404, "Session not found or expired.").ConfigureAwait(false);
                return;
            }
        }

        if (!_concurrency.Wait(0))
        {
            if (isInitialize && sessionId != null && _sessions.TryRemove(sessionId, out var rejected))
                rejected.Close();
            await WriteErrorAsync(resp, 429, "Too many concurrent requests.").ConfigureAwait(false);
            return;
        }

        session?.Touch();
        bool wantsSse = (req.Headers["Accept"] ?? "").Contains("text/event-stream", StringComparison.OrdinalIgnoreCase);
        using var timeoutCts = new CancellationTokenSource(_options.RequestTimeoutMs);
        using var linkedCts = session != null
            ? CancellationTokenSource.CreateLinkedTokenSource(shutdownCt, timeoutCts.Token, session.Cts.Token)
            : CancellationTokenSource.CreateLinkedTokenSource(shutdownCt, timeoutCts.Token);

        try
        {
            if (wantsSse)
            {
                resp.StatusCode = 200;
                resp.ContentType = "text/event-stream; charset=utf-8";
                resp.Headers["Cache-Control"] = "no-cache";
                var writeLock = new object();
                void SendSseEvent(string payload)
                {
                    byte[] frame = Encoding.UTF8.GetBytes($"event: message\ndata: {payload}\n\n");
                    lock (writeLock)
                    {
                        resp.OutputStream.Write(frame, 0, frame.Length);
                        resp.OutputStream.Flush();
                    }
                }

                string? result = await _server.HandleRequestAsync(body, SendSseEvent, linkedCts.Token, session?.Context).ConfigureAwait(false);
                if (result != null) SendSseEvent(result);
            }
            else
            {
                string? result = await _server.HandleRequestAsync(body, onNotification: null, linkedCts.Token, session?.Context).ConfigureAwait(false);
                if (result == null)
                {
                    resp.StatusCode = 202;
                }
                else
                {
                    resp.StatusCode = 200;
                    await WriteJsonAsync(resp, result).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !shutdownCt.IsCancellationRequested)
        {
            await WriteErrorAsync(resp, 504, "Request timed out.").ConfigureAwait(false);
        }
        finally
        {
            _concurrency.Release();
        }
    }

    private bool IsAuthorized(string? header)
    {
        if (string.IsNullOrEmpty(header) || !header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return false;
        byte[] supplied = Encoding.UTF8.GetBytes(header.Substring(7).Trim());
        if (supplied.Length != _expectedTokenBytes.Length) return false;
        return CryptographicOperations.FixedTimeEquals(supplied, _expectedTokenBytes);
    }

    private bool IsOriginAllowed(string origin)
    {
        string normalized = origin.Trim().TrimEnd('/');
        if (_allowedOrigins.Length > 0)
            return _allowedOrigins.Any(o => string.Equals(o, normalized, StringComparison.OrdinalIgnoreCase));

        if (!Uri.TryCreate(normalized, UriKind.Absolute, out var uri)) return false;
        return uri.Host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
               || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
               || uri.Host.Equals("::1", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<string?> ReadBodyBoundedAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        byte[] buffer = new byte[8192];
        int total = 0;
        while (true)
        {
            int read = await stream.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
            if (total > maxBytes) return null;
            ms.Write(buffer, 0, read);
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static async Task WriteJsonAsync(HttpListenerResponse resp, string json)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        resp.ContentType = "application/json; charset=utf-8";
        resp.ContentLength64 = bytes.Length;
        await resp.OutputStream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
        await resp.OutputStream.FlushAsync().ConfigureAwait(false);
    }

    private static async Task WriteErrorAsync(HttpListenerResponse resp, int statusCode, string message)
    {
        resp.StatusCode = statusCode;
        string escaped = message.Replace("\\", "\\\\").Replace("\"", "\\\"");
        await WriteJsonAsync(resp, $"{{\"error\":\"{escaped}\"}}").ConfigureAwait(false);
    }
}
