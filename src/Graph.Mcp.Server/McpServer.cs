using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Graph.Core;
using Graph.Editing;

namespace Graph.Mcp.Server;

public sealed class McpServer
{
    private static readonly string[] SupportedProtocols =
    {
        "2026-07-28", "2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05"
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly GraphApplication _app;
    private readonly TextReader _input;
    private readonly TextWriter _output;

    public McpServer(GraphApplication app, TextReader input, TextWriter output)
    {
        _app = app;
        _input = input;
        _output = output;
    }

    public void Run()
    {
        string? line;
        while ((line = _input.ReadLine()) != null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            string? response = HandleMessage(line);
            if (response != null)
            {
                _output.WriteLine(response);
                _output.Flush();
            }
        }
    }

    private string? HandleMessage(string json)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(json);
        }
        catch (JsonException ex)
        {
            return ErrorResponse(null, -32700, $"Parse error: {ex.Message}");
        }

        if (node is not JsonObject obj)
            return ErrorResponse(null, -32600, "Invalid Request: expected JSON object.");

        bool hasId = obj.ContainsKey("id");
        JsonNode? id = obj["id"] is JsonNode rawId ? JsonNode.Parse(rawId.ToJsonString()) : null;
        string? method = obj["method"]?.GetValue<string>();
        JsonObject? @params = obj["params"] as JsonObject;

        // Notifications carry no id and must not receive a response.
        if (!hasId) return null;
        if (string.IsNullOrEmpty(method))
            return ErrorResponse(id, -32600, "Invalid Request: missing method.");

        try
        {
            return method switch
            {
                "initialize" => ResultResponse(id, HandleInitialize(@params)),
                "ping" => ResultResponse(id, new JsonObject()),
                "tools/list" => ResultResponse(id, HandleToolsList()),
                "tools/call" => HandleToolsCall(id, @params),
                _ => ErrorResponse(id, -32601, $"Method not found: {method}")
            };
        }
        catch (ArgumentException ex)
        {
            return ErrorResponse(id, -32602, ex.Message);
        }
        catch (Exception ex)
        {
            return ErrorResponse(id, -32603, $"Internal error: {ex.Message}");
        }
    }

    private static object HandleInitialize(JsonObject? @params)
    {
        string? requested = TryGetString(@params, "protocolVersion");
        string negotiated = requested != null && SupportedProtocols.Contains(requested, StringComparer.Ordinal)
            ? requested
            : SupportedProtocols[0];
        return new
        {
            protocolVersion = negotiated,
            capabilities = new { tools = new { } },
            serverInfo = new { name = "nanocad-graph-mcp", version = "0.3.0" }
        };
    }

    private static object HandleToolsList() => new
    {
        tools = new object[]
        {
            Tool("node_search",
                "Поиск доступных типов узлов по названию, категории или описанию.",
                new
                {
                    type = "object",
                    properties = new
                    {
                        query = new { type = "string", description = "Поисковая подстрока (опционально)" },
                        category = new { type = "string", description = "Фильтр по категории (опционально)" }
                    },
                    additionalProperties = false
                }),
            Tool("node_describe",
                "Получить полное описание типа узла, портов и ограничений.",
                new
                {
                    type = "object",
                    properties = new
                    {
                        type = new { type = "string", description = "Идентификатор типа узла (например, Point)" }
                    },
                    required = new[] { "type" },
                    additionalProperties = false
                }),
            Tool("graph_get",
                "Прочитать граф JSON v1 из разрешённого каталога и получить его структуру и диагностики.",
                new
                {
                    type = "object",
                    properties = new
                    {
                        path = new { type = "string", description = "Путь к файлу .json внутри разрешённого каталога" }
                    },
                    required = new[] { "path" },
                    additionalProperties = false
                }),
            Tool("graph_validate",
                "Проверить корректность графа JSON v1 (передайте path или json).",
                GraphInputSchema(includeSvg: false)),
            Tool("graph_evaluate",
                "Вычислить граф JSON v1 и вернуть значения узлов и координаты отрезков (передайте path или json).",
                GraphInputSchema(includeSvg: false)),
            Tool("graph_preview",
                "Получить сводку, габариты, отрезки и опциональную SVG-схему графа (передайте path или json).",
                GraphInputSchema(includeSvg: true))
        }
    };

    private string HandleToolsCall(JsonNode? id, JsonObject? @params)
    {
        string? name = TryGetString(@params, "name");
        if (string.IsNullOrEmpty(name))
            return ErrorResponse(id, -32602, "Invalid params: missing tool name.");

        var args = @params?["arguments"] as JsonObject;
        try
        {
            object payload = name switch
            {
                "node_search" => new
                {
                    nodes = _app.SearchNodes(TryGetString(args, "query"), TryGetString(args, "category"))
                },
                "node_describe" => new
                {
                    node = _app.DescribeNode(RequireString(args, "type"))
                },
                "graph_get" => _app.GetGraph(RequireString(args, "path")),
                "graph_validate" => _app.ValidateGraph(TryGetString(args, "path"), TryGetString(args, "json")),
                "graph_evaluate" => _app.EvaluateGraph(TryGetString(args, "path"), TryGetString(args, "json")),
                "graph_preview" => _app.PreviewGraph(
                    TryGetString(args, "path"),
                    TryGetString(args, "json"),
                    TryGetBool(args, "includeSvg")),
                _ => throw new ArgumentException($"Unknown tool: {name}")
            };

            string text = JsonSerializer.Serialize(payload, JsonOptions);
            return ResultResponse(id, new
            {
                content = new[] { new { type = "text", text } },
                structuredContent = payload,
                isError = false
            });
        }
        catch (ArgumentException)
        {
            throw;
        }
        catch (GraphException ex)
        {
            return ToolErrorResponse(id, ex.Code, ex.Message, ex.NodeId, ex.Port);
        }
        catch (JsonException ex)
        {
            return ToolErrorResponse(id, "invalid_json", ex.Message, null, null);
        }
        catch (IOException ex)
        {
            return ToolErrorResponse(id, "io_error", ex.Message, null, null);
        }
        catch (UnauthorizedAccessException ex)
        {
            return ToolErrorResponse(id, "access_denied", ex.Message, null, null);
        }
    }

    private static string ToolErrorResponse(JsonNode? id, string code, string message, string? nodeId, string? port)
    {
        var payload = new { error = new { code, message, nodeId, port } };
        string text = JsonSerializer.Serialize(payload, JsonOptions);
        return ResultResponse(id, new
        {
            content = new[] { new { type = "text", text } },
            structuredContent = payload,
            isError = true
        });
    }

    private static object Tool(string name, string description, object inputSchema) =>
        new { name, description, inputSchema };

    private static object GraphInputSchema(bool includeSvg)
    {
        if (includeSvg)
        {
            return new
            {
                type = "object",
                properties = new
                {
                    path = new { type = "string", description = "Путь к файлу .json внутри разрешённого каталога" },
                    json = new { type = "string", description = "Содержимое графа JSON v1" },
                    includeSvg = new { type = "boolean", description = "Включить компактную SVG-схему результата" }
                },
                additionalProperties = false
            };
        }
        return new
        {
            type = "object",
            properties = new
            {
                path = new { type = "string", description = "Путь к файлу .json внутри разрешённого каталога" },
                json = new { type = "string", description = "Содержимое графа JSON v1" }
            },
            additionalProperties = false
        };
    }

    private static string RequireString(JsonObject? obj, string key)
    {
        string? value = TryGetString(obj, key);
        if (string.IsNullOrWhiteSpace(value))
            throw new GraphException($"Требуется непустой строковый аргумент «{key}».", "invalid_arguments");
        return value;
    }

    private static string? TryGetString(JsonObject? obj, string key)
    {
        if (obj == null || !obj.TryGetPropertyValue(key, out var val) || val == null) return null;
        return val is JsonValue jv && jv.TryGetValue<string>(out var s) ? s : null;
    }

    private static bool TryGetBool(JsonObject? obj, string key)
    {
        if (obj == null || !obj.TryGetPropertyValue(key, out var val) || val == null) return false;
        return val is JsonValue jv && jv.TryGetValue<bool>(out var b) && b;
    }

    private static string ResultResponse(JsonNode? id, object result) =>
        JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result }, JsonOptions);

    private static string ErrorResponse(JsonNode? id, int code, string message) =>
        JsonSerializer.Serialize(new { jsonrpc = "2.0", id, error = new { code, message } }, JsonOptions);
}
