using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Graph.CadBridge;
using Graph.Core;
using Graph.Editing;

namespace Graph.Mcp.Server;

/// <summary>Transport-owned state; subscriptions are never shared between HTTP sessions.</summary>
internal sealed class McpConnectionContext : IDisposable
{
    private readonly Action<string> _send;
    private readonly object _sync = new();
    private readonly Dictionary<string, CancellationTokenSource> _subscriptions = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _lifetime = new();
    private string? _rootsRequestId;
    private bool _supportsRoots;
    private bool _disposed;
    private string[] _clientRoots = Array.Empty<string>();
    public string Id { get; } = Guid.NewGuid().ToString("N");

    public McpConnectionContext(Action<string> send) => _send = send;

    public void Initialize(JsonObject? parameters)
    {
        lock (_sync)
            _supportsRoots = (parameters?["capabilities"] as JsonObject)?["roots"] is JsonObject;
    }

    public void Initialized()
    {
        lock (_sync) RequestRoots();
    }

    public void RootsChanged()
    {
        lock (_sync) RequestRoots();
    }

    private void RequestRoots()
    {
        if (!_supportsRoots || _disposed || _rootsRequestId != null) return;
        var id = "nvp-roots-" + Guid.NewGuid().ToString("N");
        _rootsRequestId = id;
        _send(JsonSerializer.Serialize(new { jsonrpc = "2.0", method = "roots/list", id }));
    }

    public bool HandleClientResponse(JsonObject message)
    {
        lock (_sync)
        {
            if (_rootsRequestId == null || message["id"] is not JsonValue id ||
                !id.TryGetValue<string>(out var value) || value != _rootsRequestId) return false;
            _rootsRequestId = null;
            // Client roots are advisory only. A client can never enlarge the server
            // launch-time --root policy by returning arbitrary filesystem locations.
            _clientRoots = Array.Empty<string>();
            if ((message["result"] as JsonObject)?["roots"] is JsonArray roots)
            {
                _clientRoots = roots.Take(64).OfType<JsonObject>()
                    .Select(r => r["uri"] is JsonValue v && v.TryGetValue<string>(out string? text) ? text : null)
                    .Where(u => u != null && u.Length <= 4096 && Uri.TryCreate(u, UriKind.Absolute, out var parsed) && parsed.IsFile)
                    .Select(u => u!).Distinct(StringComparer.Ordinal).ToArray();
            }
            return true;
        }
    }

    public void Subscribe(string uri, Func<CancellationToken, Task> worker)
    {
        lock (_sync)
        {
            if (_disposed) throw new GraphException("Сессия MCP закрыта.", "invalid_session");
            if (_subscriptions.ContainsKey(uri)) return;
            if (_subscriptions.Count >= 8)
                throw new GraphException("Превышен лимит подписок MCP.", "subscription_limit");
            var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            _subscriptions.Add(uri, cts);
            _ = Task.Run(async () =>
            {
                try { await worker(cts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                catch (CadBridgeException) { /* Host closed/rebound; subscribe again after reconnect. */ }
                catch (Exception ex) when (ex is System.IO.IOException or ObjectDisposedException) { /* Transport ended. */ }
                finally
                {
                    lock (_sync)
                    {
                        if (_subscriptions.TryGetValue(uri, out var current) && ReferenceEquals(current, cts))
                            _subscriptions.Remove(uri);
                        cts.Dispose();
                    }
                }
            });
        }
    }

    public void ResourceUpdated(string uri, CancellationToken token)
    {
        lock (_sync)
        {
            if (_disposed || token.IsCancellationRequested || !_subscriptions.TryGetValue(uri, out var active) || active.Token != token) return;
            _send(JsonSerializer.Serialize(new { jsonrpc = "2.0", method = "notifications/resources/updated", @params = new { uri } }));
        }
    }

    public void Unsubscribe(string uri)
    {
        lock (_sync)
        {
            if (_subscriptions.Remove(uri, out var cts)) cts.Cancel();
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _lifetime.Cancel();
            _subscriptions.Clear();
            _lifetime.Dispose();
        }
    }
}

public sealed partial class McpServer
{
    private sealed record CadEventUri(string Uri, string DocumentId, string? Kind);
    private const string EventPrefix = "cad://events/";
    private static readonly string[] EventKinds =
    {
        CadEventKinds.DocumentActivated, CadEventKinds.DocumentClosing,
        CadEventKinds.SelectionChanged, CadEventKinds.EntityModified,
        CadEventKinds.EntityErased, CadEventKinds.CommandEnded
    };

    private IReadOnlyList<ResourceTemplateDescriptor> ListTemplates() =>
        _cadClient == null ? _app.ListResourceTemplates() :
        _app.ListResourceTemplates().Concat(new[]
        {
            new ResourceTemplateDescriptor("cad://events/{documentId}{?kind}", "События nanoCAD",
                "События только указанного активного привязанного документа. Допустим необязательный kind.", "application/json")
        }).ToArray();

    private CadEventUri ParseEventUri(string uri)
    {
        if (_cadClient == null || !uri.StartsWith(EventPrefix, StringComparison.Ordinal) || uri.Length > 1024)
            throw new GraphException("Ресурс событий недоступен.", "resource_not_found");
        string rest = uri.Substring(EventPrefix.Length);
        int query = rest.IndexOf('?');
        string id = Uri.UnescapeDataString(query == -1 ? rest : rest.Substring(0, query));
        string? kind = null;
        if (query != -1)
        {
            var suffix = rest.Substring(query + 1);
            if (!suffix.StartsWith("kind=", StringComparison.Ordinal))
                throw new GraphException("Недопустимый фильтр события.", "invalid_arguments");
            kind = Uri.UnescapeDataString(suffix.Substring(5));
            if (!EventKinds.Contains(kind, StringComparer.Ordinal))
                throw new GraphException("Недопустимый kind события.", "invalid_arguments");
        }
        if (string.IsNullOrWhiteSpace(id) || id.Length > 256 || id.Contains('/') || id.Contains('\\') || id.Contains('#') || id.Any(char.IsControl))
            throw new GraphException("Недопустимый ID документа.", "invalid_arguments");
        return new CadEventUri(uri, id, kind);
    }

    private async Task CheckBoundDocument(CadEventUri target, CancellationToken ct)
    {
        // PollEvents can return ring entries for other documents; it is not an authorization check.
        var doc = await _cadClient!.GetDocumentAsync(target.DocumentId, ct).ConfigureAwait(false);
        if (!string.Equals(doc.DocumentId, target.DocumentId, StringComparison.Ordinal))
            throw new CadBridgeException(CadBridgeErrorCodes.DocumentMismatch, "CAD document changed.");
    }

    private bool EventMatches(CadEventUri target, CadBridgeEvent e) =>
        string.Equals(target.DocumentId, e.DocumentId, StringComparison.Ordinal) &&
        (target.Kind == null || string.Equals(target.Kind, e.Kind, StringComparison.Ordinal));

    private ResourceContent ReadCadEvents(string uri, CancellationToken ct)
    {
        var target = ParseEventUri(uri);
        CheckBoundDocument(target, ct).GetAwaiter().GetResult();
        var batch = _cadClient!.PollEventsAsync(0, target.DocumentId, 256, 0, ct).GetAwaiter().GetResult();
        CheckBoundDocument(target, ct).GetAwaiter().GetResult();
        if (!string.Equals(batch.DocumentId, target.DocumentId, StringComparison.Ordinal))
            throw new CadBridgeException(CadBridgeErrorCodes.DocumentMismatch, "CAD document changed.");
        return new ResourceContent(uri, "application/json", JsonSerializer.Serialize(new
        {
            documentId = target.DocumentId,
            latestSequence = batch.LatestSequence,
            overflowed = batch.Overflowed,
            events = batch.Events.Where(e => EventMatches(target, e)).ToArray()
        }, JsonOptions));
    }

    private string HandleSubscription(JsonNode? id, JsonObject? args, McpConnectionContext? context, bool subscribe, CancellationToken ct)
    {
        if (context == null) return ErrorResponse(id, -32602, "A transport session is required.");
        string? uri = TryGetString(args, "uri");
        if (string.IsNullOrWhiteSpace(uri)) return ErrorResponse(id, -32602, "Missing uri.");
        try
        {
            var target = ParseEventUri(uri);
            if (subscribe)
            {
                CheckBoundDocument(target, ct).GetAwaiter().GetResult();
                var baseline = _cadClient!.PollEventsAsync(0, target.DocumentId, 1, 0, ct).GetAwaiter().GetResult();
                if (baseline.DocumentId != target.DocumentId)
                    throw new CadBridgeException(CadBridgeErrorCodes.DocumentMismatch, "CAD document changed.");
                context.Subscribe(uri, async token =>
                {
                    long since = baseline.LatestSequence;
                    while (!token.IsCancellationRequested)
                    {
                        var batch = await _cadClient.PollEventsAsync(since, target.DocumentId, 64, 800, token).ConfigureAwait(false);
                        await CheckBoundDocument(target, token).ConfigureAwait(false);
                        if (batch.DocumentId != target.DocumentId) return;
                        if (batch.Events.Any(e => EventMatches(target, e))) context.ResourceUpdated(uri, token);
                        since = batch.Events.Count > 0 ? batch.Events[^1].Sequence : batch.LatestSequence;
                    }
                });
            }
            else context.Unsubscribe(uri);
            return ResultResponse(id, new JsonObject());
        }
        catch (GraphException ex)
        {
            return ErrorResponse(id, ex.Code == "resource_not_found" ? -32002 : -32602, ex.Message, new { code = ex.Code });
        }
        catch (CadBridgeException ex)
        {
            return ErrorResponse(id, -32002, ex.Message, new { code = ex.Code });
        }
    }
}
