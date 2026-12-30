using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Graph.Core;

namespace Graph.Editing;

/// <summary>Trusted host configuration. The graph can select a pair of names, never a command line or a schema.</summary>
public sealed record AllowedMcpTool(McpServerAllowlistEntry Server, string Name, McpToolResponseSchema Schema);

public static class ManualNodeRunner
{
    public static IReadOnlyList<AllowedMcpTool> LocalReadTools(string serverDll, string root)
    {
        var server = new McpServerAllowlistEntry("local-graph", "dotnet",
            new[] { Path.GetFullPath(serverDll), "--root", Path.GetFullPath(root) }, TimeoutMs: 120000);
        AllowedMcpTool Tool(string name, params McpToolSchemaField[] fields) =>
            new(server, name, new McpToolResponseSchema(fields));
        return new[]
        {
            Tool("node_search", new McpToolSchemaField("nodes", JsonValueKind.Array)),
            Tool("node_describe", new McpToolSchemaField("node", JsonValueKind.Object)),
            Tool("graph_validate", new McpToolSchemaField("valid", JsonValueKind.True),
                new McpToolSchemaField("diagnostics", JsonValueKind.Array)),
            Tool("graph_evaluate", new McpToolSchemaField("valid", JsonValueKind.True),
                new McpToolSchemaField("nodes", JsonValueKind.Array), new McpToolSchemaField("lines", JsonValueKind.Array))
        };
    }

    /// <summary>Only explicit user actions call this method. The caller commits the returned pin if the revision still matches.</summary>
    public static async Task<ManualNodeSettings> RunAsync(
        string type, string id, ManualNodeSettings settings,
        IGraphModelAdapter? model = null, IReadOnlyList<AllowedMcpTool>? tools = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        settings.Validate(type, id);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(settings.TimeoutMs);
        var token = deadline.Token;
        try
        {
            // The synchronous model adapter may ignore cancellation. Bound the caller's
            // wait as well. Late workers only have immutable inputs and cannot commit.
            var task = Task.Run(() => type == "AiPromptNode"
                ? Task.FromResult(RunModel(model, settings, id, token))
                : RunToolAsync(tools, settings, id, token), token);
            var result = await task.WaitAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw new GraphException($"Превышено время ожидания ответа ({settings.TimeoutMs} мс).", "timeout", id);
        }
        catch (GraphException) { throw; }
        catch (Exception)
        {
            // Do not surface arbitrary connection strings or adapter exception text.
            throw new GraphException("Не удалось выполнить внешний запрос. Проверьте настройки источника.",
                "external_request_failed", id);
        }
    }

    private static ManualNodeSettings RunModel(IGraphModelAdapter? model, ManualNodeSettings settings,
        string id, CancellationToken token)
    {
        if (model == null)
            throw new GraphException("Подключите AI-адаптер для обновления ответа.", "adapter_not_configured", id);
        if (string.IsNullOrWhiteSpace(settings.Prompt))
            throw new GraphException("Введите текст запроса AI.", "invalid_arguments", id);
        token.ThrowIfCancellationRequested();
        string json = model.GenerateGraphJson(settings.Prompt, NodeCatalog.All, token);
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(json))
            throw new GraphException("AI-адаптер вернул пустой ответ.", "invalid_model_output", id);
        var pin = settings.Pin("AiPromptNode", id, json, model.Name);
        try
        {
            // IGraphModelAdapter promises an executable graph, not arbitrary prose.
            GraphEngine.Evaluate(json, cache: null, cancellationToken: token).RequireComplete("Проверка AI-ответа");
        }
        catch (Exception ex) when (ex is JsonException or GraphException)
        {
            throw new GraphException("Ответ AI не является вычислимым графом JSON v1.", "invalid_model_output", id);
        }
        return pin;
    }

    private static async Task<ManualNodeSettings> RunToolAsync(IReadOnlyList<AllowedMcpTool>? tools,
        ManualNodeSettings settings, string id, CancellationToken token)
    {
        var matches = tools?.Where(t => t.Server.Id == settings.ServerId && t.Name == settings.ToolName).ToArray();
        if (matches is not { Length: 1 } || matches[0].Schema.Fields.Count == 0)
            throw new GraphException("Выберите единственный разрешённый инструмент и сервер MCP с заданной схемой ответа.",
                "tool_not_allowed", id);
        var tool = matches[0];
        using var arguments = JsonDocument.Parse(settings.ArgumentsJson);
        token.ThrowIfCancellationRequested();
        using var client = await McpStdioClient.ConnectAsync(tool.Server, new[] { tool.Server }, token).ConfigureAwait(false);
        var result = await client.CallToolAsync(tool.Name, arguments.RootElement, tool.Schema, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return settings.Pin("McpToolNode", id, result.GetRawText(), $"{client.ServerId}/{tool.Name}");
    }
}
