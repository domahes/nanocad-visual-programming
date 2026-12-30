using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Graph.CadBridge;
using Graph.Core;
using Graph.Editing;

namespace Graph.Mcp.Server;

public sealed partial class McpServer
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
    private readonly GraphSessionClient? _sessionClient;
    private readonly CadBridgeClient? _cadClient;
    private readonly IGeometryKernel? _geometryKernel;
    private readonly TextReader _input;
    private readonly TextWriter _output;
    private readonly int _testDelayMs;
    private readonly object _writeLock = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _inFlight = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<int, Task> _activeTasks = new();
    private int _nextTaskId;
    private readonly McpConnectionContext _stdioContext;

    public McpServer(
        GraphApplication app,
        TextReader input,
        TextWriter output,
        int testDelayMs = 0,
        GraphSessionClient? sessionClient = null,
        CadBridgeClient? cadClient = null,
        IGeometryKernel? geometryKernel = null)
    {
        _app = app;
        _sessionClient = sessionClient;
        _cadClient = cadClient;
        _geometryKernel = geometryKernel;
        _input = input;
        _output = output;
        _testDelayMs = testDelayMs;
        _stdioContext = new McpConnectionContext(WriteLine);
    }

    public void Run()
    {
        string? line;
        while ((line = _input.ReadLine()) != null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            string? response = HandleMessage(line);
            if (response != null) WriteLine(response);
        }

        _stdioContext.Dispose();
        var remaining = _activeTasks.Values.ToArray();
        if (remaining.Length > 0)
        {
            try { Task.WaitAll(remaining); }
            catch { /* Individual task errors are already serialized to stdout. */ }
        }
    }

    private void WriteLine(string json)
    {
        lock (_writeLock)
        {
            _output.WriteLine(json);
            _output.Flush();
        }
    }

    /// <summary>Concurrency-safe entry point for Streamable HTTP requests and tests.</summary>
    public Task<string?> HandleRequestAsync(
        string json, Action<string>? onNotification = null, CancellationToken cancellationToken = default) =>
        HandleRequestAsync(json, onNotification, cancellationToken, context: null);

    internal async Task<string?> HandleRequestAsync(
        string json, Action<string>? onNotification, CancellationToken cancellationToken, McpConnectionContext? context)
    {
        JsonNode? node;
        try { node = JsonNode.Parse(json); }
        catch (JsonException ex) { return ErrorResponse(null, -32700, $"Parse error: {ex.Message}"); }

        if (node is not JsonObject obj)
            return ErrorResponse(null, -32600, "Invalid Request: expected JSON object.");

        bool hasId = obj.ContainsKey("id");
        JsonNode? id = CloneNode(obj["id"]);
        string? method = TryGetString(obj, "method");
        JsonObject? @params = obj["params"] as JsonObject;

        if (!hasId)
        {
            if (method == "notifications/cancelled")
                HandleCancel(@params, context);
            else if (method == "notifications/initialized") context?.Initialized();
            else if (method == "notifications/roots/list_changed") context?.RootsChanged();
            return null;
        }
        if (string.IsNullOrEmpty(method) && context?.HandleClientResponse(obj) == true) return null;
        if (string.IsNullOrEmpty(method))
            return ErrorResponse(id, -32600, "Invalid Request: missing method.");

        try
        {
            if (method == "tools/call")
            {
                string? name = TryGetString(@params, "name");
                if (string.IsNullOrEmpty(name))
                    return ErrorResponse(id, -32602, "Invalid params: missing tool name.");

                string idKey = RequestKey(id, context);
                var args = @params?["arguments"] as JsonObject;
                JsonNode? progressToken = (@params?["_meta"] as JsonObject)?["progressToken"] is JsonNode rawToken
                    ? CloneNode(rawToken)
                    : null;

                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                if (idKey.Length > 0 && !_inFlight.TryAdd(idKey, linkedCts))
                    return ErrorResponse(id, -32600, "Duplicate in-flight request ID.");
                try
                {
                    return await Task.Run(
                        () => ExecuteToolCall(id, name, args, progressToken, linkedCts.Token, onNotification),
                        linkedCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return ToolErrorResponse(id, "cancelled", "Операция отменена клиентом.", null, null);
                }
                finally
                {
                    if (idKey.Length > 0) _inFlight.TryRemove(idKey, out _);
                }
            }

            return method switch
            {
                "initialize" => ResultResponse(id, HandleInitialize(@params, context)),
                "ping" => ResultResponse(id, new JsonObject()),
                "tools/list" => ResultResponse(id, HandleToolsList()),
                "resources/list" => ResultResponse(id, new { resources = _app.ListResources() }),
                "resources/templates/list" => ResultResponse(id, new { resourceTemplates = ListTemplates() }),
                "resources/read" => HandleResourceRead(id, @params, cancellationToken),
                "resources/subscribe" => HandleSubscription(id, @params, context, true, cancellationToken),
                "resources/unsubscribe" => HandleSubscription(id, @params, context, false, cancellationToken),
                "prompts/list" => ResultResponse(id, new { prompts = _app.ListPrompts() }),
                "prompts/get" => HandlePromptGet(id, @params),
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

    private string? HandleMessage(string json)
    {
        var context = _stdioContext;
        var cancellationToken = CancellationToken.None;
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
        JsonNode? id = CloneNode(obj["id"]);
        string? method = TryGetString(obj, "method");
        JsonObject? @params = obj["params"] as JsonObject;

        // Notifications carry no id and must not receive a response.
        if (!hasId)
        {
            if (method == "notifications/cancelled")
                HandleCancel(@params, context);
            else if (method == "notifications/initialized") context?.Initialized();
            else if (method == "notifications/roots/list_changed") context?.RootsChanged();
            return null;
        }
        if (string.IsNullOrEmpty(method) && context?.HandleClientResponse(obj) == true) return null;
        if (string.IsNullOrEmpty(method))
            return ErrorResponse(id, -32600, "Invalid Request: missing method.");

        try
        {
            if (method == "tools/call")
            {
                DispatchToolCall(id, @params, _stdioContext);
                return null;
            }

            return method switch
            {
                "initialize" => ResultResponse(id, HandleInitialize(@params, context)),
                "ping" => ResultResponse(id, new JsonObject()),
                "tools/list" => ResultResponse(id, HandleToolsList()),
                "resources/list" => ResultResponse(id, new { resources = _app.ListResources() }),
                "resources/templates/list" => ResultResponse(id, new { resourceTemplates = ListTemplates() }),
                "resources/read" => HandleResourceRead(id, @params, cancellationToken),
                "resources/subscribe" => HandleSubscription(id, @params, context, true, cancellationToken),
                "resources/unsubscribe" => HandleSubscription(id, @params, context, false, cancellationToken),
                "prompts/list" => ResultResponse(id, new { prompts = _app.ListPrompts() }),
                "prompts/get" => HandlePromptGet(id, @params),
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

    private static string RequestKey(JsonNode? id, McpConnectionContext? context) =>
        id == null ? "" : (context?.Id ?? "direct") + ":" + id.ToJsonString();

    private void HandleCancel(JsonObject? @params, McpConnectionContext? context)
    {
        if (@params == null || !@params.TryGetPropertyValue("requestId", out var reqId) || reqId == null) return;
        string key = RequestKey(reqId, context);
        if (_inFlight.TryGetValue(key, out var cts))
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    private object HandleInitialize(JsonObject? @params, McpConnectionContext? context)
    {
        context?.Initialize(@params);
        string? requested = TryGetString(@params, "protocolVersion");
        string negotiated = requested != null && SupportedProtocols.Contains(requested, StringComparer.Ordinal)
            ? requested
            : SupportedProtocols[0];
        return new
        {
            protocolVersion = negotiated,
            capabilities = new
            {
                tools = new { },
                resources = new { subscribe = _cadClient != null && context != null, listChanged = false },
                prompts = new { listChanged = false }
            },
            serverInfo = new { name = "nanocad-graph-mcp", version = "2.0.0" }
        };
    }

    private string HandleResourceRead(JsonNode? id, JsonObject? @params, CancellationToken cancellationToken)
    {
        string? uri = TryGetString(@params, "uri");
        if (string.IsNullOrWhiteSpace(uri))
            return ErrorResponse(id, -32602, "Invalid params: missing uri.");
        try
        {
            var content = uri.StartsWith(EventPrefix, StringComparison.Ordinal)
                ? ReadCadEvents(uri, cancellationToken) : _app.ReadResource(uri);
            return ResultResponse(id, new { contents = new[] { content } });
        }
        catch (CadBridgeException ex)
        {
            return ErrorResponse(id, -32002, ex.Message, new { code = ex.Code, uri });
        }
        catch (GraphException ex) when (ex.Code is "resource_not_found" or "file_not_found")
        {
            return ErrorResponse(id, -32002, ex.Message, new { code = ex.Code, message = ex.Message, uri });
        }
        catch (GraphException ex) when (ex.Code == "access_denied")
        {
            return ErrorResponse(id, -32001, ex.Message, new { code = ex.Code, message = ex.Message, uri });
        }
        catch (GraphException ex)
        {
            return ErrorResponse(id, -32602, ex.Message, new { code = ex.Code, message = ex.Message, uri });
        }
    }

    private string HandlePromptGet(JsonNode? id, JsonObject? @params)
    {
        string? name = TryGetString(@params, "name");
        if (string.IsNullOrWhiteSpace(name))
            return ErrorResponse(id, -32602, "Invalid params: missing prompt name.");

        var args = new Dictionary<string, string>(StringComparer.Ordinal);
        if (@params?["arguments"] is JsonObject argObj)
        {
            foreach (var (key, val) in argObj)
            {
                if (val is JsonValue jv && jv.TryGetValue<string>(out var s))
                    args[key] = s;
            }
        }

        try
        {
            var result = _app.GetPrompt(name, args);
            return ResultResponse(id, new
            {
                description = result.Description,
                messages = result.Messages.Select(m => new
                {
                    role = m.Role,
                    content = new { type = "text", text = m.Text }
                }).ToArray()
            });
        }
        catch (GraphException ex) when (ex.Code is "unknown_prompt" or "invalid_arguments")
        {
            return ErrorResponse(id, -32602, ex.Message, new { code = ex.Code, message = ex.Message, name });
        }
        catch (GraphException ex) when (ex.Code is "access_denied" or "file_not_found")
        {
            return ErrorResponse(id, ex.Code == "access_denied" ? -32001 : -32002,
                ex.Message, new { code = ex.Code, message = ex.Message, name });
        }
    }

    private void DispatchToolCall(JsonNode? id, JsonObject? @params, McpConnectionContext context)
    {
        string? name = TryGetString(@params, "name");
        if (string.IsNullOrEmpty(name))
        {
            WriteLine(ErrorResponse(id, -32602, "Invalid params: missing tool name."));
            return;
        }

        string idKey = RequestKey(id, context);
        var args = @params?["arguments"] as JsonObject;
        JsonNode? progressToken = (@params?["_meta"] as JsonObject)?["progressToken"] is JsonNode rawToken
            ? CloneNode(rawToken)
            : null;

        var cts = new CancellationTokenSource();
        if (idKey.Length > 0 && !_inFlight.TryAdd(idKey, cts))
        {
            cts.Dispose();
            WriteLine(ErrorResponse(id, -32600, "Duplicate in-flight request ID."));
            return;
        }
        int taskId = Interlocked.Increment(ref _nextTaskId);

        var task = Task.Run(() =>
        {
            try
            {
                string response = ExecuteToolCall(id, name, args, progressToken, cts.Token);
                WriteLine(response);
            }
            catch (OperationCanceledException)
            {
                WriteLine(ToolErrorResponse(id, "cancelled", "Операция отменена клиентом.", null, null));
            }
            catch (ArgumentException ex)
            {
                WriteLine(ErrorResponse(id, -32602, ex.Message));
            }
            catch (Exception ex)
            {
                WriteLine(ErrorResponse(id, -32603, $"Internal error: {ex.Message}"));
            }
            finally
            {
                if (idKey.Length > 0) _inFlight.TryRemove(idKey, out _);
                cts.Dispose();
                _activeTasks.TryRemove(taskId, out _);
            }
        });

        _activeTasks[taskId] = task;
    }

    private string ExecuteToolCall(
        JsonNode? id,
        string name,
        JsonObject? args,
        JsonNode? progressToken,
        CancellationToken cancellationToken,
        Action<string>? notifySink = null)
    {
        Action<int, int, string>? onProgress = (progressToken != null || _testDelayMs > 0)
            ? (done, total, message) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (progressToken != null)
                {
                    string notif = JsonSerializer.Serialize(new
                    {
                        jsonrpc = "2.0",
                        method = "notifications/progress",
                        @params = new
                        {
                            progressToken = CloneNode(progressToken),
                            progress = done,
                            total,
                            message
                        }
                    }, JsonOptions);
                    if (notifySink != null) notifySink(notif);
                    else WriteLine(notif);
                }
                if (_testDelayMs > 0)
                {
                    if (cancellationToken.WaitHandle.WaitOne(_testDelayMs))
                        throw new OperationCanceledException(cancellationToken);
                }
            }
            : null;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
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
                "graph_get" => HandleGraphGet(args, cancellationToken),
                "graph_validate" => _app.ValidateGraph(TryGetString(args, "path"), TryGetString(args, "json")),
                "graph_evaluate" => _app.EvaluateGraph(
                    TryGetString(args, "path"),
                    TryGetString(args, "json"),
                    cancellationToken,
                    onProgress,
                    useCache: TryGetBool(args, "useCache")),
                "graph_preview" => _app.PreviewGraph(
                    TryGetString(args, "path"),
                    TryGetString(args, "json"),
                    TryGetBool(args, "includeSvg"),
                    cancellationToken,
                    onProgress),
                "graph_propose_changes" => HandleProposeChanges(args, cancellationToken),
                "graph_compare" => _app.CompareGraphs(
                    TryGetString(args, "beforePath"),
                    TryGetString(args, "beforeJson"),
                    TryGetString(args, "afterPath"),
                    TryGetString(args, "afterJson")),
                "graph_reject_proposal" => HandleRejectProposal(args, cancellationToken),
                "graph_generate_proposal" => _app.GenerateProposal(RequireString(args, "description")),
                "table_from_bim" => new { table = ReadBimTable(args, cancellationToken) },
                "table_export_proposal" => HandleTableExportProposal(args, cancellationToken),
                "packages_list" => HandlePackagesList(args),
                "packages_discover" => HandlePackagesDiscover(args, cancellationToken),
                "graph_sweep" => HandleSweep(args, cancellationToken),
                "graph_diagnose_fix" => HandleDiagnosis(args, cancellationToken),
                "geometry_export_proposal" => HandleGeometryExportProposal(args, cancellationToken),
                "geometry_clash" => HandleGeometryClash(args, cancellationToken),
                "cad_plan_changes" when _cadClient != null => HandleCadPlan(args, cancellationToken),
                "cad_request_apply" when _cadClient != null => HandleCadRequestApply(args, cancellationToken),
                _ => throw new ArgumentException($"Unknown tool: {name}")
            };

            byte[]? png = null;
            if (payload is EvaluationReport evaluation && evaluation.Valid)
                payload = MaterializeGeometry(evaluation, args, false, cancellationToken).Evaluation;
            if (payload is PreviewReport preview && preview.Evaluation is EvaluationReport geometry && geometry.Valid)
            {
                bool wantPng = TryGetBool(args, "includePng");
                var materialized = MaterializeGeometry(geometry, args, wantPng, cancellationToken);
                var native = materialized.Evaluation;
                preview = preview with { GeometryRecipes = native.GeometryRecipes, NativeGeometry = native.NativeGeometry,
                    NativeEvaluationStatus = native.NativeEvaluationStatus, NativeSceneVolume = native.NativeSceneVolume,
                    Summary = native.NativeGeometry.Count > 0 ? preview.Summary.Replace(" (ожидают нативную геометрию)", "", StringComparison.Ordinal)
                        + $"; нативно рассчитано {native.NativeGeometry.Count} тел; {native.NativeEvaluationStatus}" : preview.Summary };
                if (wantPng && materialized.Meshes.Count > 0)
                {
                    png = McpPngPreview.RenderMeshes(materialized.Meshes.Select(m => m.Mesh).ToArray(), cancellationToken);
                    preview = preview with { PngRenderMode = "native_tessellation_selected_outputs", NativePreviewIds = materialized.Meshes.Select(m => m.Id).ToArray() };
                }
                else if (wantPng && geometry.GeometryRecipes.Count == 0 && geometry.MeshOutputs.Count > 0)
                {
                    png = McpPngPreview.RenderMeshes(geometry.MeshOutputs.Select(m => m.Mesh).ToArray(), cancellationToken);
                    preview = preview with { PngRenderMode = "managed_mesh_tessellation_selected_outputs", ManagedMeshPreviewIds = geometry.MeshOutputs.Select(m=>m.Id).ToArray() };
                }
                else if (wantPng && geometry.GeometryRecipes.Count > 0)
                {
                    // Do not show a blank or partial image as though it represented pending native bodies.
                    preview = preview with { PngRenderMode = "not_rendered_native_required" };
                }
                else if (wantPng)
                {
                    png = McpPngPreview.Render(geometry, cancellationToken);
                    preview = preview with { PngRenderMode = "wireframe_approximation" };
                }
                payload = preview;
            }
            string text = JsonSerializer.Serialize(payload, JsonOptions);
            var content = new List<object> { new { type = "text", text } };
            if (png != null) content.Add(new { type = "image", data = Convert.ToBase64String(png), mimeType = "image/png" });
            return ResultResponse(id, new
            {
                content,
                structuredContent = payload,
                isError = false
            });
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ArgumentException)
        {
            throw;
        }
        catch (CadBridgeException ex)
        {
            return ToolErrorResponse(id, ex.Code, ex.Message, null, null);
        }
        catch (GraphSessionException ex)
        {
            return ToolErrorResponse(id, ex.Code, ex.Message, null, null);
        }
        catch (GeometryKernelException ex)
        {
            return ToolErrorResponse(id, ex.Code, ex.Message, null, null);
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

    private object HandleToolsList()
    {
        var list = new List<object>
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
                "Прочитать граф JSON v1 из разрешённого каталога или из открытой общей сессии WPF (path=\"session\" или без path при --session-pipe).",
                new
                {
                    type = "object",
                    properties = new
                    {
                        path = new { type = "string", description = "Путь к файлу .json внутри разрешённого каталога либо \"session\"" }
                    },
                    additionalProperties = false
                }),
            Tool("graph_validate",
                "Проверить корректность графа JSON v1 (передайте path или json).",
                GraphInputSchema(includeSvg: false)),
            Tool("graph_evaluate",
                "Вычислить граф JSON v1 и вернуть значения узлов, отрезки, окружности, дуги и полилинии (передайте path или json).",
                GraphInputSchema(includeSvg: false, includeCache: true)),
            Tool("graph_preview",
                "Получить сводку, габариты, всю выходную геометрию и по запросу SVG-схему (передайте path или json).",
                GraphInputSchema(includeSvg: true)),
            Tool("graph_propose_changes",
                "Проверить изменения без применения. Возвращает сравнение, диагностику и для корректного предложения полный граф graphJson для ручной проверки в редакторе.",
                new
                {
                    type = "object",
                    properties = new
                    {
                        documentId = new { type = "string", description = "GUID документа из graph_get" },
                        baseRevision = new { type = "integer", description = "Ожидаемая ревизия документа" },
                        description = new { type = "string", description = "Краткое описание предложения (опционально)" },
                        commands = new
                        {
                            type = "array",
                            minItems = 1,
                            description = "Передайте value для числовых, логических и строковых узлов (см. node_describe). Formula принимает expr, x, y через connect; внешние узлы только ручные.",
                            items = CommandSchema()
                        }
                    },
                    required = new[] { "documentId", "baseRevision", "commands" },
                    additionalProperties = false
                }),
            Tool("graph_compare",
                "Сравнить два графа JSON v1 (узлы, связи, выходы, состав геометрии, габариты и суммарную длину).",
                new
                {
                    type = "object",
                    properties = new
                    {
                        beforePath = new { type = "string", description = "Путь к исходному файлу .json" },
                        beforeJson = new { type = "string", description = "Исходный граф JSON v1" },
                        afterPath = new { type = "string", description = "Путь к новому файлу .json" },
                        afterJson = new { type = "string", description = "Новый граф JSON v1" }
                    },
                    additionalProperties = false
                }),
            Tool("graph_reject_proposal",
                "Отклонить ожидающее предложение без изменения документа.",
                new
                {
                    type = "object",
                    properties = new
                    {
                        proposalId = new { type = "string", description = "GUID предложения" }
                    },
                    required = new[] { "proposalId" },
                    additionalProperties = false
                }),
            Tool("graph_generate_proposal",
                "Сгенерировать граф JSON v1 по локальному шаблону (треугольная или секционная ферма, сетка колонн, радиальный массив).",
                new
                {
                    type = "object",
                    properties = new
                    {
                        description = new { type = "string", description = "Описание требуемой инженерной модели" }
                    },
                    required = new[] { "description" },
                    additionalProperties = false
                })
        };
        list.AddRange(ParityToolDefinitions());
        if (_cadClient != null)
        {
            list.Add(Tool("cad_plan_changes",
                "Построить diff-план параметрической синхронизации графа с привязанными объектами DWG без записи. Оценочные SolidOp3D и дискретизированные кривые доступны только в плане.",
                new
                {
                    type = "object",
                    properties = new
                    {
                        path = new { type = "string", description = "Путь к графу .json" },
                        json = new { type = "string", description = "Граф JSON v1" },
                        graphKey = new { type = "string", description = "Логическое имя графа" },
                        documentId = new { type = "string", description = "Ожидаемый ID документа nanoCAD" }
                    },
                    required = new[] { "graphKey" },
                    additionalProperties = false
                }));
            list.Add(Tool("cad_request_apply",
                "Запросить человеческое подтверждение (NVPAPPLY) для применения плана синхронизации к DWG с защитой от повторов по requestId.",
                new
                {
                    type = "object",
                    properties = new
                    {
                        requestId = new { type = "string", description = "Уникальный ID запроса для идемпотентности" },
                        path = new { type = "string", description = "Путь к графу .json" },
                        json = new { type = "string", description = "Граф JSON v1" },
                        graphKey = new { type = "string", description = "Логическое имя графа" },
                        documentId = new { type = "string", description = "Ожидаемый ID документа nanoCAD" },
                        overwriteConflicts = new { type = "boolean", description = "Запросить перезапись ручных правок" }
                    },
                    required = new[] { "requestId", "graphKey" },
                    additionalProperties = false
                }));
        }
        return new { tools = list };
    }

    private object HandleCadPlan(JsonObject? args, CancellationToken ct)
    {
        var eval = _app.EvaluateGraph(TryGetString(args, "path"), TryGetString(args, "json"), ct);
        if (!eval.Valid)
            throw new GraphException("Граф содержит ошибки и не может быть запланирован для DWG.", "invalid_graph");
        if (eval.IsPartial)
            throw new GraphException("Граф заморожен частично: неполный план или применение DWG запрещено.", "graph_partial");
        if (eval.HasUnmaterializedGeometry)
            throw new GraphException("Точные рецепты требуют отдельного подтверждённого транспорта B-Rep; неполный план DWG запрещён.", "geometry_kernel_required");
        var entities = ToSyncEntities(eval);
        var plan = _cadClient!.PlanChangesAsync(
            RequireString(args, "graphKey"), 0, entities, TryGetString(args, "documentId"), ct).GetAwaiter().GetResult();
        bool approximated = entities.Any(e => e.GeometryQuality != null);
        return plan with
        {
            McpApplyAllowed = !approximated,
            QualityNotice = approximated ? "План содержит оценочные тела или дискретизированные кривые. Не применяйте как точную B-Rep геометрию; MCP-запись запрещена до подтверждения точного хоста." : null
        };
    }

    private object HandleCadRequestApply(JsonObject? args, CancellationToken ct)
    {
        var eval = _app.EvaluateGraph(TryGetString(args, "path"), TryGetString(args, "json"), ct);
        if (!eval.Valid)
            throw new GraphException("Граф содержит ошибки и не может быть отправлен на применение в DWG.", "invalid_graph");
        if (eval.IsPartial)
            throw new GraphException("Граф заморожен частично: неполный план или применение DWG запрещено.", "graph_partial");
        if (eval.HasUnmaterializedGeometry)
            throw new GraphException("Точные рецепты требуют отдельного подтверждённого транспорта B-Rep; неполное применение DWG запрещено.", "geometry_kernel_required");
        // The nanoCAD 2.0 bridge silently substitutes an AABB for Loft/Sweep and failed booleans.
        // Keep these available for read-only planning, but do not request an unsafe write until v2.2.
        if (eval.Solids3D.Count != 0 || eval.Splines.Count != 0 || eval.Arcs3D.Count != 0)
            throw new GraphException("Оценочные SolidOp3D и кривые доступны для планирования. Запись ожидает проверенный точный CAD-бэкенд.", "exact_geometry_required");
        return _cadClient!.RequestApplyAsync(
            RequireString(args, "requestId"), RequireString(args, "graphKey"), 0, ToSyncEntities(eval),
            TryGetString(args, "documentId"), TryGetBool(args, "overwriteConflicts"), ct)
            .GetAwaiter().GetResult();
    }

    private static IReadOnlyList<CadSyncEntity> ToSyncEntities(EvaluationReport eval)
    {
        var list = new List<CadSyncEntity>();
        static string LayerOf(BimDto? b) => b != null && !string.IsNullOrWhiteSpace(b.Layer) ? b.Layer : "0";
        static CadBimMetadata? ToCadBim(BimDto? b) => b == null ? null : new CadBimMetadata(b.Category, b.Mark, b.Material, b.Level);
        foreach (var l in eval.Lines)
            list.Add(new CadSyncEntity(l.Id, "Line", LayerOf(l.Bim),
                Start: new CadPoint2(l.Start.X, l.Start.Y), End: new CadPoint2(l.End.X, l.End.Y), Bim: ToCadBim(l.Bim)));
        foreach (var c in eval.Circles)
            list.Add(new CadSyncEntity(c.Id, "Circle", LayerOf(c.Bim),
                Center: new CadPoint2(c.Center.X, c.Center.Y), Radius: c.Radius, Bim: ToCadBim(c.Bim)));
        foreach (var a in eval.Arcs)
            list.Add(new CadSyncEntity(a.Id, "Arc", LayerOf(a.Bim),
                Center: new CadPoint2(a.Center.X, a.Center.Y), Radius: a.Radius,
                StartAngleDeg: a.StartAngleDeg, EndAngleDeg: a.EndAngleDeg, Bim: ToCadBim(a.Bim)));
        foreach (var p in eval.Polylines)
            list.Add(new CadSyncEntity(p.Id, "Polyline", LayerOf(p.Bim),
                Points: p.Points.Select(pt => new CadPoint2(pt.X, pt.Y)).ToArray(), Closed: p.Closed, Bim: ToCadBim(p.Bim)));
        foreach (var l3 in eval.Lines3D)
            list.Add(new CadSyncEntity(l3.Id, "Line3D", LayerOf(l3.Bim),
                Start3: new CadPoint3(l3.Start.X, l3.Start.Y, l3.Start.Z),
                End3: new CadPoint3(l3.End.X, l3.End.Y, l3.End.Z),
                Bim: ToCadBim(l3.Bim)));
        foreach (var p3 in eval.Polylines3D)
            list.Add(new CadSyncEntity(p3.Id, "Polyline3D", LayerOf(p3.Bim),
                Points3: p3.Points.Select(pt => new CadPoint3(pt.X, pt.Y, pt.Z)).ToArray(),
                Closed: p3.Closed, Bim: ToCadBim(p3.Bim)));
        foreach (var b in eval.Boxes3D)
            list.Add(new CadSyncEntity(b.Id, "Box3D", LayerOf(b.Bim),
                Origin3: new CadPoint3(b.Origin.X, b.Origin.Y, b.Origin.Z),
                Width: b.Width, Depth: b.Depth, Height: b.Height, Bim: ToCadBim(b.Bim)));
        foreach (var e in eval.Extrusions3D)
            list.Add(new CadSyncEntity(e.Id, "Extrusion3D", LayerOf(e.Bim),
                Points: e.Profile.Select(pt => new CadPoint2(pt.X, pt.Y)).ToArray(),
                Closed: true, Elevation: e.Elevation, Height: e.Height, Bim: ToCadBim(e.Bim)));
        list.AddRange(ToEngineeringEntities(eval));
        return list;
    }

    private object HandleGraphGet(JsonObject? args, CancellationToken ct)
    {
        string? path = TryGetString(args, "path");
        if (_sessionClient != null && (string.IsNullOrWhiteSpace(path) || string.Equals(path, "session", StringComparison.OrdinalIgnoreCase)))
            return _sessionClient.GetGraphAsync(ct).GetAwaiter().GetResult();
        return _app.GetGraph(RequireString(args, "path"));
    }

    private object HandleProposeChanges(JsonObject? args, CancellationToken ct)
    {
        Guid docId = RequireGuid(args, "documentId");
        long baseRev = RequireLong(args, "baseRevision");
        var commands = ParseCommands(args);
        string? description = TryGetString(args, "description");
        if (_sessionClient != null)
        {
            var ping = _sessionClient.PingAsync(ct).GetAwaiter().GetResult();
            if (!ping.AccessGranted)
                throw new GraphSessionException(GraphSessionErrorCodes.AccessRevoked, "Доступ к общей сессии WPF закрыт пользователем.");
            if (ping.DocumentId == docId)
                return _sessionClient.ProposeChangesAsync(docId, baseRev, commands, description, ct).GetAwaiter().GetResult();
        }
        return _app.ProposeChanges(docId, baseRev, commands, ct, description);
    }

    private object HandleRejectProposal(JsonObject? args, CancellationToken ct)
    {
        Guid proposalId = RequireGuid(args, "proposalId");
        if (_sessionClient != null)
        {
            try { return _sessionClient.RejectProposalAsync(proposalId, ct).GetAwaiter().GetResult(); }
            catch (GraphSessionException ex) when (ex.Code == GraphSessionErrorCodes.MissingProposal)
            {
                // Fall back to local MCP proposals when id belongs to this process.
            }
        }
        return _app.RejectProposal(proposalId);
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

    private static object Tool(string name, string description, object inputSchema)
    {
        bool readOnly = name is not ("graph_propose_changes" or "graph_reject_proposal" or "cad_request_apply");
        bool idempotent = readOnly && name is not "graph_generate_proposal" and not "graph_get";
        return new { name, description, inputSchema, outputSchema = ToolOutputSchema(name),
            annotations = new { readOnlyHint = readOnly, destructiveHint = false, idempotentHint = idempotent,
                openWorldHint = name.StartsWith("cad_", StringComparison.Ordinal) } };
    }

    private static object CommandSchema()
    {
        var text = new { type = "string" };
        var flag = new { type = "boolean" };
        object Command(string op, params (string Name, object Schema)[] fields)
        {
            var properties = new Dictionary<string, object> { ["op"] = new { @const = op } };
            foreach (var field in fields) properties.Add(field.Name, field.Schema);
            var required = properties.Keys.ToArray();
            if (op == "addNode")
            {
                properties["value"] = new { type = new[] { "number", "boolean", "string" } };
                properties["boolValue"] = flag;
                properties["stringValue"] = text;
            }
            if (op == "setInputLevel") properties["keepListStructure"] = flag;
            return new { type = "object", properties, required, additionalProperties = false };
        }
        return new
        {
            oneOf = new[]
            {
                Command("addNode", ("id", text), ("type", new { type = "string", @enum = NodeCatalog.Types })),
                Command("removeNode", ("id", text)),
                Command("renameNode", ("id", text), ("newId", text)),
                Command("setNumber", ("id", text), ("value", new { type = "number" })),
                Command("setBoolean", ("id", text), ("value", flag)),
                Command("setString", ("id", text), ("value", text)),
                Command("setFrozen", ("id", text), ("value", flag)),
                Command("setLacing", ("id", text), ("lacing", new { type = "string", @enum = new[] { "auto", "shortest", "longest", "crossProduct" } })),
                Command("setInputLevel", ("id", text), ("port", text), ("level", new { type = new[] { "integer", "null" }, minimum = 1, maximum = 3 })),
                Command("connect", ("source", text), ("target", text), ("port", text)),
                Command("disconnect", ("target", text), ("port", text)),
                Command("setOutput", ("id", text), ("enabled", flag))
            }
        };
    }

    private static object GraphInputSchema(bool includeSvg, bool includeCache = false)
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
                    includeSvg = new { type = "boolean", description = "Включить компактную SVG-схему результата" },
                    includePng = new { type = "boolean", description = "PNG нативной тесселяции (если ядро настроено) либо явно приблизительного каркаса" },
                    includeNative = new { type = "boolean", description = "Рассчитать нативным ядром, заданным при запуске сервера" },
                    outputId = new { type = "string", description = "Один вывод тела для ограниченного нативного расчёта" }
                },
                additionalProperties = false
            };
        }
        var properties = new Dictionary<string, object>
        {
            ["path"] = new { type = "string", description = "Путь к файлу .json внутри разрешённого каталога" },
            ["json"] = new { type = "string", description = "Содержимое графа JSON v1" }
        };
        if (includeCache)
        {
            properties["useCache"] = new { type = "boolean", description = "Повторно использовать ограниченный кэш неизменных узлов" };
            properties["includeNative"] = new { type = "boolean", description = "Рассчитать нативным ядром, заданным при запуске" };
            properties["outputId"] = new { type = "string", description = "Один вывод тела для нативного расчёта" };
        }
        return new { type = "object", properties, additionalProperties = false };
    }

    private static JsonNode? CloneNode(JsonNode? node) =>
        node == null ? null : JsonNode.Parse(node.ToJsonString());

    private static Guid RequireGuid(JsonObject? obj, string key)
    {
        string raw = RequireString(obj, key);
        if (!Guid.TryParse(raw, out var id))
            throw new GraphException($"Аргумент «{key}» должен быть GUID.", "invalid_arguments");
        return id;
    }

    private static long RequireLong(JsonObject? obj, string key)
    {
        if (obj == null || !obj.TryGetPropertyValue(key, out var val) || val is not JsonValue jv || !jv.TryGetValue<long>(out var num))
            throw new GraphException($"Требуется целочисленный аргумент «{key}».", "invalid_arguments");
        return num;
    }

    private static T RequireValue<T>(JsonObject cmd, string key = "value")
    {
        if (cmd[key] is JsonValue field && field.TryGetValue<T>(out var value) && value != null &&
            (value is not double number || double.IsFinite(number)))
            return value;
        throw new GraphException($"Отсутствует поле «{key}» команды или неверен тип его значения.", "invalid_arguments");
    }

    private static AddNode ParseAddNode(JsonObject cmd)
    {
        string id = RequireString(cmd, "id");
        string type = RequireString(cmd, "type");
        // v0.4.1 clients may still send boolValue/stringValue instead of JSON v1's value.
        string? field = null;
        foreach (string key in new[] { "value", "boolValue", "stringValue" })
        {
            if (!cmd.ContainsKey(key)) continue;
            if (field != null || (key == "boolValue" && type != "Boolean") || (key == "stringValue" && type != "String"))
                throw new GraphException($"Недопустимое поле «{key}» для узла «{id}».", "invalid_arguments");
            field = key;
        }
        if (field == null) return new AddNode(id, type);
        var descriptor = NodeCatalog.Describe(type);
        if (descriptor.HasNumericValue) return new AddNode(id, type, RequireValue<double>(cmd, field));
        if (descriptor.HasBooleanValue) return new AddNode(id, type, BoolValue: RequireValue<bool>(cmd, field));
        if (descriptor.HasStringValue) return new AddNode(id, type, StringValue: RequireValue<string>(cmd, field));
        throw new GraphException($"Тип «{type}» не принимает значение.", "invalid_arguments");
    }

    private static IReadOnlyList<GraphCommand> ParseCommands(JsonObject? args)
    {
        if (args == null || !args.TryGetPropertyValue("commands", out var raw) || raw is not JsonArray arr || arr.Count == 0)
            throw new GraphException("Требуется непустой массив «commands».", "invalid_arguments");

        var list = new List<GraphCommand>(arr.Count);
        foreach (var item in arr)
        {
            if (item is not JsonObject cmd)
                throw new GraphException("Каждая команда должна быть JSON-объектом.", "invalid_arguments");
            string op = RequireString(cmd, "op");
            var fields = op switch
            {
                "addNode" => new[] { "id", "type", "value", "boolValue", "stringValue" },
                "removeNode" => new[] { "id" },
                "renameNode" => new[] { "id", "newId" },
                "setNumber" or "setBoolean" or "setString" or "setFrozen" => new[] { "id", "value" },
                "setLacing" => new[] { "id", "lacing" },
                "setInputLevel" => new[] { "id", "port", "level", "keepListStructure" },
                "connect" => new[] { "source", "target", "port" },
                "disconnect" => new[] { "target", "port" },
                "setOutput" => new[] { "id", "enabled" },
                _ => Array.Empty<string>()
            };
            if (cmd.Any(kv => kv.Key != "op" && !fields.Contains(kv.Key, StringComparer.Ordinal)))
                throw new GraphException("Команда содержит неизвестное поле.", "invalid_arguments");
            list.Add(op switch
            {
                "addNode" => ParseAddNode(cmd),
                "removeNode" => new RemoveNode(RequireString(cmd, "id")),
                "renameNode" => new RenameNode(RequireString(cmd, "id"), RequireString(cmd, "newId")),
                "setNumber" => new SetNumber(RequireString(cmd, "id"), RequireValue<double>(cmd)),
                "setBoolean" => new SetBoolean(RequireString(cmd, "id"), RequireValue<bool>(cmd)),
                "setString" => new SetString(RequireString(cmd, "id"), RequireValue<string>(cmd)),
                "setFrozen" => new SetFrozen(RequireString(cmd, "id"), RequireValue<bool>(cmd)),
                "setLacing" => new SetLacing(RequireString(cmd, "id"), ParseLacing(cmd)),
                "setInputLevel" => new SetInputLevel(RequireString(cmd, "id"), RequireString(cmd, "port"), ParseInputLevel(cmd)),
                "connect" => new Connect(RequireString(cmd, "source"), RequireString(cmd, "target"), RequireString(cmd, "port")),
                "disconnect" => new Disconnect(RequireString(cmd, "target"), RequireString(cmd, "port")),
                "setOutput" => new SetOutput(RequireString(cmd, "id"), RequireValue<bool>(cmd, "enabled")),
                _ => throw new GraphException($"Неизвестная команда «{op}».", "invalid_arguments")
            });
        }
        return list.AsReadOnly();
    }

    private static LacingMode ParseLacing(JsonObject cmd)
    {
        if (!LacingCodec.TryParse(RequireString(cmd, "lacing"), out var lacing))
            throw new GraphException("Недопустимый режим сопоставления.", "invalid_lacing");
        return lacing;
    }

    private static InputLevelSpec? ParseInputLevel(JsonObject cmd)
    {
        if (!cmd.ContainsKey("level"))
            throw new GraphException("Требуется level (1–3 или null для сброса).", "invalid_input_level");
        if (cmd["level"] == null)
        {
            if (cmd.ContainsKey("keepListStructure")) throw new GraphException("При сбросе level не задаётся keepListStructure.", "invalid_input_level");
            return null;
        }
        var level = RequireValue<int>(cmd, "level");
        if (level is < 1 or > 3) throw new GraphException("Уровень должен быть от 1 до 3.", "invalid_input_level");
        bool keep = cmd.ContainsKey("keepListStructure") && RequireValue<bool>(cmd, "keepListStructure");
        return new InputLevelSpec(level, keep);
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

    private static string ErrorResponse(JsonNode? id, int code, string message, object? data = null) =>
        data == null
            ? JsonSerializer.Serialize(new { jsonrpc = "2.0", id, error = new { code, message } }, JsonOptions)
            : JsonSerializer.Serialize(new { jsonrpc = "2.0", id, error = new { code, message, data } }, JsonOptions);
}
