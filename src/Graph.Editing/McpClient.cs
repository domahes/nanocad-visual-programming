using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Graph.Core;

namespace Graph.Editing;

public sealed record McpServerAllowlistEntry(
    string Id,
    string Command,
    IReadOnlyList<string> Arguments,
    string? WorkingDirectory = null,
    int TimeoutMs = 3000);

public sealed record McpToolInfo(string Name, string Description);

public sealed record McpToolSchemaField(string Name, JsonValueKind ExpectedKind, bool Required = true);

public sealed record McpToolResponseSchema(IReadOnlyList<McpToolSchemaField> Fields)
{
    public void Validate(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            throw new GraphException("Ответ внешнего MCP-инструмента должен быть JSON-объектом.", "invalid_tool_response");

        foreach (var field in Fields)
        {
            if (!root.TryGetProperty(field.Name, out var prop))
            {
                if (field.Required)
                    throw new GraphException($"В ответе MCP-инструмента отсутствует обязательное поле «{field.Name}».", "invalid_tool_response");
                continue;
            }
            bool ok = field.ExpectedKind switch
            {
                JsonValueKind.True or JsonValueKind.False => prop.ValueKind is JsonValueKind.True or JsonValueKind.False,
                _ => prop.ValueKind == field.ExpectedKind
            };
            if (!ok)
                throw new GraphException(
                    $"Поле «{field.Name}» ответа MCP имеет тип {prop.ValueKind}, ожидался {field.ExpectedKind}.",
                    "invalid_tool_response");
        }
    }
}

/// <summary>Allowlisted stdio JSON-RPC 2.0 MCP client with timeouts and typed response validation.</summary>
public sealed class McpStdioClient : IDisposable
{
    private readonly McpServerAllowlistEntry _entry;
    private readonly Process _process;
    private readonly object _writeLock = new();
    private int _nextId;
    private bool _disposed;

    public string ServerId => _entry.Id;

    private McpStdioClient(McpServerAllowlistEntry entry, Process process)
    {
        _entry = entry;
        _process = process;
    }

    public static async Task<McpStdioClient> ConnectAsync(
        McpServerAllowlistEntry entry,
        IReadOnlyCollection<McpServerAllowlistEntry> allowlist,
        CancellationToken ct = default)
    {
        if (entry == null) throw new ArgumentNullException(nameof(entry));
        if (allowlist == null || !allowlist.Any(a =>
                string.Equals(a.Id, entry.Id, StringComparison.Ordinal) &&
                string.Equals(a.Command, entry.Command, StringComparison.OrdinalIgnoreCase) &&
                a.Arguments.SequenceEqual(entry.Arguments, StringComparer.Ordinal)))
        {
            throw new GraphException($"Внешний MCP-сервер «{entry.Id}» отсутствует в списке разрешённых.", "server_not_allowed");
        }

        var psi = new ProcessStartInfo
        {
            FileName = entry.Command,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false)
        };
        if (!string.IsNullOrWhiteSpace(entry.WorkingDirectory))
            psi.WorkingDirectory = entry.WorkingDirectory;
        foreach (string arg in entry.Arguments)
            psi.ArgumentList.Add(arg);

        var proc = Process.Start(psi)
            ?? throw new GraphException($"Не удалось запустить MCP-сервер «{entry.Id}».", "connection_failed");
        var client = new McpStdioClient(entry, proc);
        try
        {
            await client.SendRequestAsync("initialize", new
            {
                protocolVersion = "2026-07-28",
                capabilities = new { },
                clientInfo = new { name = "nanocad-graph-client", version = "0.5.0" }
            }, ct).ConfigureAwait(false);
            client.SendNotification("notifications/initialized");
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    public async Task<IReadOnlyList<McpToolInfo>> ListToolsAsync(CancellationToken ct = default)
    {
        var resp = await SendRequestAsync("tools/list", null, ct).ConfigureAwait(false);
        var tools = new List<McpToolInfo>();
        if (resp["tools"] is JsonArray arr)
        {
            foreach (var item in arr)
            {
                string? name = item?["name"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(name)) continue;
                tools.Add(new McpToolInfo(name, item?["description"]?.GetValue<string>() ?? ""));
            }
        }
        return tools;
    }

    public async Task<JsonElement> CallToolAsync(
        string toolName,
        object? arguments = null,
        McpToolResponseSchema? expectedSchema = null,
        CancellationToken ct = default)
    {
        var resp = await SendRequestAsync("tools/call", new
        {
            name = toolName,
            arguments = arguments ?? new { }
        }, ct).ConfigureAwait(false);

        bool isError = resp["isError"]?.GetValue<bool>() ?? false;
        JsonElement payload;
        if (resp["structuredContent"] is JsonNode structured)
        {
            payload = JsonSerializer.Deserialize<JsonElement>(structured.ToJsonString());
        }
        else if (resp["content"] is JsonArray content &&
                 content.Count > 0 &&
                 content[0]?["text"]?.GetValue<string>() is string text)
        {
            try
            {
                payload = JsonSerializer.Deserialize<JsonElement>(text);
            }
            catch (JsonException ex)
            {
                throw new GraphException($"Ответ MCP-инструмента «{toolName}» не является валидным JSON: {ex.Message}", "invalid_tool_response");
            }
        }
        else
        {
            throw new GraphException($"Ответ MCP-инструмента «{toolName}» не содержит данных.", "invalid_tool_response");
        }

        if (isError)
        {
            string code = "tool_error";
            string msg = $"MCP-инструмент «{toolName}» вернул ошибку.";
            if (payload.ValueKind == JsonValueKind.Object &&
                payload.TryGetProperty("error", out var errObj) &&
                errObj.ValueKind == JsonValueKind.Object)
            {
                if (errObj.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String) code = c.GetString() ?? code;
                if (errObj.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String) msg = m.GetString() ?? msg;
            }
            throw new GraphException(msg, code);
        }

        expectedSchema?.Validate(payload);
        return payload;
    }

    private void SendNotification(string method, object? parameters = null)
    {
        var obj = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method };
        if (parameters != null) obj["params"] = JsonSerializer.SerializeToNode(parameters);
        lock (_writeLock)
        {
            _process.StandardInput.WriteLine(obj.ToJsonString());
            _process.StandardInput.Flush();
        }
    }

    private async Task<JsonObject> SendRequestAsync(string method, object? parameters, CancellationToken ct)
    {
        int id = Interlocked.Increment(ref _nextId);
        var req = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method };
        if (parameters != null) req["params"] = JsonSerializer.SerializeToNode(parameters);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(_entry.TimeoutMs);
        try
        {
            lock (_writeLock)
            {
                _process.StandardInput.WriteLine(req.ToJsonString());
                _process.StandardInput.Flush();
            }

            while (true)
            {
                string? line = await _process.StandardOutput.ReadLineAsync()
                    .WaitAsync(timeoutCts.Token).ConfigureAwait(false);
                if (line == null)
                    throw new GraphException($"MCP-сервер «{_entry.Id}» закрыл поток вывода.", "disconnected");
                if (string.IsNullOrWhiteSpace(line)) continue;

                JsonNode? node;
                try { node = JsonNode.Parse(line); }
                catch (JsonException ex)
                {
                    throw new GraphException($"Неверный JSON-RPC ответ от «{_entry.Id}»: {ex.Message}", "invalid_tool_response");
                }
                if (node is not JsonObject obj) continue;
                if (!obj.ContainsKey("id")) continue; // Skip progress/log notifications.
                if (obj["error"] is JsonObject rpcErr)
                {
                    string msg = rpcErr["message"]?.GetValue<string>() ?? "JSON-RPC error.";
                    throw new GraphException(msg, "rpc_error");
                }
                if (obj["result"] is JsonObject result) return result;
                throw new GraphException($"Ответ MCP-сервера «{_entry.Id}» не содержит поля result.", "invalid_tool_response");
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new GraphException($"Тайм-аут вызова MCP «{method}» ({_entry.TimeoutMs} мс).", "timeout");
        }
        catch (IOException ex)
        {
            throw new GraphException($"Ошибка связи с MCP-сервером «{_entry.Id}»: {ex.Message}", "disconnected");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _process.StandardInput.Close(); } catch { }
        try
        {
            if (!_process.HasExited && !_process.WaitForExit(400))
                _process.Kill(entireProcessTree: true);
        }
        catch { }
        try { _process.Dispose(); } catch { }
    }
}
