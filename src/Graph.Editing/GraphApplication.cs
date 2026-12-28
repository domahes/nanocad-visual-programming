using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using Graph.Core;

namespace Graph.Editing;

public sealed record GraphSnapshot(
    Guid DocumentId,
    string? Path,
    long Revision,
    IReadOnlyList<EditorNode> Nodes,
    IReadOnlyList<string> Outputs,
    IReadOnlyList<Diagnostic> Diagnostics);

public sealed record ValidationReport(
    bool Valid,
    int NodeCount,
    int OutputCount,
    IReadOnlyList<Diagnostic> Diagnostics);

public sealed record PointDto(double X, double Y);
public sealed record SegmentDto(string Id, PointDto Start, PointDto End);
public sealed record NodeEvaluationDto(
    string Id,
    string Type,
    string ValueType,
    string Label,
    double DurationMs,
    bool FromCache,
    IReadOnlyDictionary<string, string> Inputs);

public sealed record EvaluationReport(
    bool Valid,
    IReadOnlyList<NodeEvaluationDto> Nodes,
    IReadOnlyList<SegmentDto> Lines,
    double TotalDurationMs,
    IReadOnlyList<Diagnostic> Diagnostics);

public sealed record BoundsDto(double MinX, double MinY, double MaxX, double MaxY, double Width, double Height);

public sealed record PreviewReport(
    bool Valid,
    int NodeCount,
    IReadOnlyList<SegmentDto> Lines,
    BoundsDto? Bounds,
    string Summary,
    string? Svg,
    IReadOnlyList<Diagnostic> Diagnostics);

public sealed record ResourceDescriptor(string Uri, string Name, string Description, string MimeType);
public sealed record ResourceTemplateDescriptor(string UriTemplate, string Name, string Description, string MimeType);
public sealed record ResourceContent(string Uri, string MimeType, string Text);

public sealed record PromptArgumentDescriptor(string Name, string Description, bool Required);
public sealed record PromptDescriptor(
    string Name,
    string Description,
    IReadOnlyList<PromptArgumentDescriptor> Arguments);
public sealed record PromptMessage(string Role, string Text);
public sealed record PromptResult(string Description, IReadOnlyList<PromptMessage> Messages);

/// <summary>Application facade for CLI, tests, and MCP Server (L0-L1 read, context, and evaluate).</summary>
public sealed class GraphApplication
{
    public const int MaxFileBytes = 256 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private const string SchemaV1Json = @"{
  ""$schema"": ""https://json-schema.org/draft/2020-12/schema"",
  ""$id"": ""graph://schema/version/1"",
  ""title"": ""NanoCAD Visual Programming Graph v1"",
  ""type"": ""object"",
  ""additionalProperties"": false,
  ""required"": [""version"", ""nodes"", ""outputs""],
  ""properties"": {
    ""version"": { ""const"": 1 },
    ""nodes"": {
      ""type"": ""array"",
      ""minItems"": 1,
      ""maxItems"": 256,
      ""items"": {
        ""oneOf"": [
          {
            ""type"": ""object"",
            ""additionalProperties"": false,
            ""required"": [""id"", ""type"", ""value""],
            ""properties"": {
              ""id"": { ""type"": ""string"", ""minLength"": 1, ""maxLength"": 32 },
              ""type"": { ""const"": ""Number"" },
              ""value"": { ""type"": ""number"" }
            }
          },
          {
            ""type"": ""object"",
            ""additionalProperties"": false,
            ""required"": [""id"", ""type"", ""inputs""],
            ""properties"": {
              ""id"": { ""type"": ""string"", ""minLength"": 1, ""maxLength"": 32 },
              ""type"": { ""const"": ""Add"" },
              ""inputs"": {
                ""type"": ""object"",
                ""additionalProperties"": false,
                ""required"": [""a"", ""b""],
                ""properties"": {
                  ""a"": { ""type"": ""string"" },
                  ""b"": { ""type"": ""string"" }
                }
              }
            }
          },
          {
            ""type"": ""object"",
            ""additionalProperties"": false,
            ""required"": [""id"", ""type"", ""inputs""],
            ""properties"": {
              ""id"": { ""type"": ""string"", ""minLength"": 1, ""maxLength"": 32 },
              ""type"": { ""const"": ""Point"" },
              ""inputs"": {
                ""type"": ""object"",
                ""additionalProperties"": false,
                ""required"": [""x"", ""y""],
                ""properties"": {
                  ""x"": { ""type"": ""string"" },
                  ""y"": { ""type"": ""string"" }
                }
              }
            }
          },
          {
            ""type"": ""object"",
            ""additionalProperties"": false,
            ""required"": [""id"", ""type"", ""inputs""],
            ""properties"": {
              ""id"": { ""type"": ""string"", ""minLength"": 1, ""maxLength"": 32 },
              ""type"": { ""const"": ""Line"" },
              ""inputs"": {
                ""type"": ""object"",
                ""additionalProperties"": false,
                ""required"": [""start"", ""end""],
                ""properties"": {
                  ""start"": { ""type"": ""string"" },
                  ""end"": { ""type"": ""string"" }
                }
              }
            }
          }
        ]
      }
    },
    ""outputs"": {
      ""type"": ""array"",
      ""minItems"": 1,
      ""maxItems"": 256,
      ""uniqueItems"": true,
      ""items"": { ""type"": ""string"" }
    }
  }
}";

    private readonly string[] _allowedRoots;
    private readonly ConcurrentDictionary<Guid, (string? Path, GraphDocument Doc)> _documents = new();

    public GraphApplication(IEnumerable<string>? allowedRoots = null)
    {
        var roots = (allowedRoots ?? Array.Empty<string>())
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(NormalizeDirectory)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        _allowedRoots = roots.Length > 0 ? roots : new[] { NormalizeDirectory(Directory.GetCurrentDirectory()) };
    }

    public IReadOnlyList<string> AllowedRoots => Array.AsReadOnly(_allowedRoots);

    public IReadOnlyList<NodeDescriptor> SearchNodes(string? query = null, string? category = null) =>
        NodeCatalog.Search(query, category);

    public NodeDescriptor DescribeNode(string type) => NodeCatalog.Describe(type);

    public string ResolveAllowedPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new GraphException("Укажите путь к файлу графа.", "invalid_arguments");

        string candidate;
        try
        {
            candidate = Path.IsPathRooted(path)
                ? Path.GetFullPath(path)
                : Path.GetFullPath(Path.Combine(_allowedRoots[0], path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new GraphException($"Недопустимый путь «{path}».", "invalid_arguments");
        }

        bool allowed = _allowedRoots.Any(root =>
            candidate.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(candidate, root, StringComparison.OrdinalIgnoreCase));
        if (!allowed)
            throw new GraphException("Доступ к пути запрещён политикой безопасности.", "access_denied");

        if (!File.Exists(candidate))
            throw new GraphException($"Файл не найден: «{path}».", "file_not_found");

        var info = new FileInfo(candidate);
        if (info.Length > MaxFileBytes)
            throw new GraphException("Файл графа больше 256 КиБ.", "file_too_large");

        return candidate;
    }

    public GraphSnapshot GetGraph(string path)
    {
        string full = ResolveAllowedPath(path);
        string json = ReadUtf8(full);
        var doc = GraphDocument.Parse(json);
        _documents[doc.Id] = (full, doc);
        return new GraphSnapshot(doc.Id, full, doc.Revision, doc.Nodes, doc.Outputs, doc.Diagnostics);
    }

    public ValidationReport ValidateGraph(string? path = null, string? json = null)
    {
        try
        {
            string source = LoadJsonInput(path, json);
            var doc = GraphDocument.Parse(source);
            return new ValidationReport(doc.Diagnostics.Count == 0, doc.Nodes.Count, doc.Outputs.Count, doc.Diagnostics);
        }
        catch (GraphException ex) when (ex.Code is "access_denied" or "file_not_found" or "file_too_large" or "invalid_arguments")
        {
            throw;
        }
        catch (GraphException ex)
        {
            return new ValidationReport(false, 0, 0, new[] { new Diagnostic(ex.Code, ex.Message, ex.NodeId, ex.Port) });
        }
        catch (JsonException ex)
        {
            return new ValidationReport(false, 0, 0, new[] { new Diagnostic("invalid_json", ex.Message) });
        }
    }

    public EvaluationReport EvaluateGraph(
        string? path = null,
        string? json = null,
        CancellationToken cancellationToken = default,
        Action<int, int, string>? onProgress = null)
    {
        try
        {
            string source = LoadJsonInput(path, json);
            var result = GraphEngine.Evaluate(source, cache: null, cancellationToken, onProgress);
            var nodes = result.Nodes.Select(n => new NodeEvaluationDto(
                n.Id, n.Type, n.ValueType, n.Label, n.DurationMs, n.FromCache, n.Inputs)).ToArray();
            var lines = result.Lines.Select(ToDto).ToArray();
            return new EvaluationReport(true, nodes, lines, result.TotalDurationMs, Array.Empty<Diagnostic>());
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (GraphException ex) when (ex.Code is "access_denied" or "file_not_found" or "file_too_large" or "invalid_arguments")
        {
            throw;
        }
        catch (GraphException ex)
        {
            return new EvaluationReport(false, Array.Empty<NodeEvaluationDto>(), Array.Empty<SegmentDto>(), 0,
                new[] { new Diagnostic(ex.Code, ex.Message, ex.NodeId, ex.Port) });
        }
        catch (JsonException ex)
        {
            return new EvaluationReport(false, Array.Empty<NodeEvaluationDto>(), Array.Empty<SegmentDto>(), 0,
                new[] { new Diagnostic("invalid_json", ex.Message) });
        }
    }

    public PreviewReport PreviewGraph(
        string? path = null,
        string? json = null,
        bool includeSvg = false,
        CancellationToken cancellationToken = default,
        Action<int, int, string>? onProgress = null)
    {
        var eval = EvaluateGraph(path, json, cancellationToken, onProgress);
        if (!eval.Valid)
            return new PreviewReport(false, 0, Array.Empty<SegmentDto>(), null,
                eval.Diagnostics.FirstOrDefault()?.Message ?? "Ошибка графа.", null, eval.Diagnostics);

        if (eval.Lines.Count == 0)
            return new PreviewReport(true, eval.Nodes.Count, eval.Lines, null,
                $"Узлов {eval.Nodes.Count}, отрезков 0", null, Array.Empty<Diagnostic>());

        double minX = eval.Lines.Min(l => Math.Min(l.Start.X, l.End.X));
        double maxX = eval.Lines.Max(l => Math.Max(l.Start.X, l.End.X));
        double minY = eval.Lines.Min(l => Math.Min(l.Start.Y, l.End.Y));
        double maxY = eval.Lines.Max(l => Math.Max(l.Start.Y, l.End.Y));
        var bounds = new BoundsDto(minX, minY, maxX, maxY, maxX - minX, maxY - minY);
        var summary = $"Узлов {eval.Nodes.Count}, отрезков {eval.Lines.Count} ({Fmt(bounds.Width)} × {Fmt(bounds.Height)})";
        string? svg = includeSvg ? RenderSvg(eval.Lines, bounds) : null;
        return new PreviewReport(true, eval.Nodes.Count, eval.Lines, bounds, summary, svg, Array.Empty<Diagnostic>());
    }

    public IReadOnlyList<ResourceDescriptor> ListResources()
    {
        var list = new List<ResourceDescriptor>
        {
            new("graph://catalog/nodes", "Каталог узлов",
                "Машиночитаемый каталог доступных типов узлов, портов и ограничений.", "application/json"),
            new("graph://schema/version/1", "Схема графа JSON v1",
                "JSON Schema (Draft 2020-12) для строгого формата графа версии 1.", "application/schema+json")
        };

        if (TryFindTrussExample(out _))
        {
            list.Add(new("graph://examples/truss", "Пример фермы (truss.json)",
                "Демонстрационный параметрический граф треугольной фермы из 10 узлов.", "application/json"));
        }

        foreach (var entry in _documents.OrderBy(kv => kv.Key))
        {
            string id = entry.Key.ToString("D");
            string name = entry.Value.Path != null ? Path.GetFileName(entry.Value.Path) : id;
            list.Add(new($"graph://documents/{id}", $"Документ {name}",
                $"Снимок загруженного графа ({entry.Value.Doc.Nodes.Count} узлов, ревизия {entry.Value.Doc.Revision}).",
                "application/json"));
            list.Add(new($"graph://documents/{id}/diagnostics", $"Диагностика {name}",
                $"Диагностические сообщения для документа {name}.", "application/json"));
        }
        return list.AsReadOnly();
    }

    public IReadOnlyList<ResourceTemplateDescriptor> ListResourceTemplates() =>
        Array.AsReadOnly(new[]
        {
            new ResourceTemplateDescriptor("graph://documents/{id}", "Документ графа",
                "Структура загруженного графа по его GUID.", "application/json"),
            new ResourceTemplateDescriptor("graph://documents/{id}/diagnostics", "Диагностика графа",
                "Список диагностик загруженного графа по его GUID.", "application/json")
        });

    public ResourceContent ReadResource(string uri)
    {
        if (string.IsNullOrWhiteSpace(uri))
            throw new GraphException("Укажите URI ресурса.", "invalid_arguments");

        if (string.Equals(uri, "graph://catalog/nodes", StringComparison.Ordinal))
            return new ResourceContent(uri, "application/json", NodeCatalog.ToJson());

        if (string.Equals(uri, "graph://schema/version/1", StringComparison.Ordinal))
            return new ResourceContent(uri, "application/schema+json", SchemaV1Json);

        if (string.Equals(uri, "graph://examples/truss", StringComparison.Ordinal))
        {
            if (!TryFindTrussExample(out string? trussPath))
                throw new GraphException("Ресурс не найден: «graph://examples/truss».", "resource_not_found");
            return new ResourceContent(uri, "application/json", ReadUtf8(trussPath!));
        }

        const string docPrefix = "graph://documents/";
        if (uri.StartsWith(docPrefix, StringComparison.Ordinal))
        {
            string rest = uri.Substring(docPrefix.Length);
            bool diagnostics = rest.EndsWith("/diagnostics", StringComparison.Ordinal);
            string idText = diagnostics ? rest.Substring(0, rest.Length - "/diagnostics".Length) : rest;
            if (!Guid.TryParse(idText, out Guid docId) || !_documents.TryGetValue(docId, out var entry))
                throw new GraphException($"Ресурс не найден: «{uri}».", "resource_not_found");

            if (diagnostics)
            {
                string payload = JsonSerializer.Serialize(new
                {
                    documentId = docId,
                    valid = entry.Doc.Diagnostics.Count == 0,
                    diagnostics = entry.Doc.Diagnostics
                }, JsonOptions);
                return new ResourceContent(uri, "application/json", payload);
            }

            var snapshot = new GraphSnapshot(docId, entry.Path, entry.Doc.Revision,
                entry.Doc.Nodes, entry.Doc.Outputs, entry.Doc.Diagnostics);
            return new ResourceContent(uri, "application/json", JsonSerializer.Serialize(snapshot, JsonOptions));
        }

        throw new GraphException($"Ресурс не найден: «{uri}».", "resource_not_found");
    }

    public IReadOnlyList<PromptDescriptor> ListPrompts() =>
        Array.AsReadOnly(new[]
        {
            new PromptDescriptor("explain_graph",
                "Объяснить структуру, зависимости и результирующую геометрию графа.",
                Array.AsReadOnly(new[]
                {
                    new PromptArgumentDescriptor("path", "Путь к файлу .json внутри разрешённого каталога", Required: false)
                })),
            new PromptDescriptor("debug_graph",
                "Найти причину ошибки в графе и предложить конкретное исправление.",
                Array.AsReadOnly(new[]
                {
                    new PromptArgumentDescriptor("path", "Путь к файлу .json внутри разрешённого каталога", Required: false),
                    new PromptArgumentDescriptor("symptom", "Описание наблюдаемой проблемы", Required: false)
                })),
            new PromptDescriptor("create_parametric_graph",
                "Спроектировать параметрический граф JSON v1 по текстовому описанию из доступных узлов.",
                Array.AsReadOnly(new[]
                {
                    new PromptArgumentDescriptor("goal", "Инженерное описание требуемой модели", Required: true)
                }))
        });

    public PromptResult GetPrompt(string name, IReadOnlyDictionary<string, string>? arguments = null)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new GraphException("Укажите имя шаблона запроса.", "invalid_arguments");

        string? Arg(string key) =>
            arguments != null && arguments.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val) ? val : null;

        switch (name)
        {
            case "explain_graph":
            {
                string? path = Arg("path");
                var sb = new StringBuilder();
                sb.AppendLine("Объясни этот параметрический граф nanoCAD: перечисли входные параметры, цепочку зависимостей и итоговые отрезки.");
                if (path != null)
                {
                    string full = ResolveAllowedPath(path);
                    sb.AppendLine().AppendLine($"Файл: {path}").AppendLine("```json").AppendLine(ReadUtf8(full)).AppendLine("```");
                }
                else
                {
                    sb.AppendLine("Используй инструмент graph_get или ресурс graph://examples/truss, чтобы загрузить граф.");
                }
                return new PromptResult("Объяснение параметрического графа",
                    Array.AsReadOnly(new[] { new PromptMessage("user", sb.ToString().TrimEnd()) }));
            }

            case "debug_graph":
            {
                string? path = Arg("path");
                string? symptom = Arg("symptom");
                var sb = new StringBuilder();
                sb.AppendLine("Проанализируй граф nanoCAD, найди корневую причину ошибки (узел, порт, код диагностики) и предложи минимальное исправление.");
                if (symptom != null) sb.AppendLine().AppendLine($"Симптом: {symptom}");
                if (path != null)
                {
                    string full = ResolveAllowedPath(path);
                    string json = ReadUtf8(full);
                    var validation = ValidateGraph(json: json);
                    sb.AppendLine().AppendLine($"Файл: {path}");
                    sb.AppendLine($"Диагностика: {JsonSerializer.Serialize(validation, JsonOptions)}");
                    sb.AppendLine("```json").AppendLine(json).AppendLine("```");
                }
                else
                {
                    sb.AppendLine("Сначала проверь граф инструментом graph_validate.");
                }
                return new PromptResult("Диагностика и исправление графа",
                    Array.AsReadOnly(new[] { new PromptMessage("user", sb.ToString().TrimEnd()) }));
            }

            case "create_parametric_graph":
            {
                string? goal = Arg("goal");
                if (goal == null)
                    throw new GraphException("Требуется непустой аргумент «goal».", "invalid_arguments");
                var sb = new StringBuilder();
                sb.AppendLine($"Спроектируй параметрический граф JSON v1 для задачи: {goal}");
                sb.AppendLine().AppendLine("Используй только доступные типы узлов из каталога:");
                foreach (var node in NodeCatalog.All)
                {
                    string ports = node.Inputs.Count == 0
                        ? "value: finite double"
                        : string.Join(", ", node.Inputs.Select(p => $"{p.Name}: {p.Type}"));
                    sb.AppendLine($"- {node.Type} ({node.DisplayName}) → {node.OutputType} | входы: {ports}");
                }
                sb.AppendLine().AppendLine("Формат JSON v1: version = 1, 1..256 узлов, уникальный непустой массив outputs (только Line). Проверь результат через graph_validate и graph_evaluate.");
                return new PromptResult("Создание параметрического графа по описанию",
                    Array.AsReadOnly(new[] { new PromptMessage("user", sb.ToString().TrimEnd()) }));
            }

            default:
                throw new GraphException($"Неизвестный шаблон запроса «{name}».", "unknown_prompt");
        }
    }

    private bool TryFindTrussExample(out string? fullPath)
    {
        foreach (string root in _allowedRoots)
        {
            string candidate = Path.Combine(root, "examples", "truss.json");
            if (File.Exists(candidate))
            {
                fullPath = candidate;
                return true;
            }
        }
        fullPath = null;
        return false;
    }

    private string LoadJsonInput(string? path, string? json)
    {
        bool hasPath = !string.IsNullOrWhiteSpace(path);
        bool hasJson = !string.IsNullOrWhiteSpace(json);
        if (hasPath == hasJson)
            throw new GraphException("Укажите ровно один параметр: path или json.", "invalid_arguments");
        if (hasPath)
            return ReadUtf8(ResolveAllowedPath(path!));
        if (Encoding.UTF8.GetByteCount(json!) > MaxFileBytes)
            throw new GraphException("Содержимое графа больше 256 КиБ.", "file_too_large");
        return json!;
    }

    private static string ReadUtf8(string fullPath)
    {
        using var file = File.OpenRead(fullPath);
        if (file.Length > MaxFileBytes)
            throw new GraphException("Файл графа больше 256 КиБ.", "file_too_large");
        using var reader = new StreamReader(file, new UTF8Encoding(false, true));
        return reader.ReadToEnd();
    }

    private static string NormalizeDirectory(string dir)
    {
        string full = Path.GetFullPath(dir);
        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static SegmentDto ToDto(Segment s) =>
        new(s.Id, new PointDto(s.Start.X, s.Start.Y), new PointDto(s.End.X, s.End.Y));

    private static string Fmt(double value) => value.ToString("G7", CultureInfo.InvariantCulture);

    private static string RenderSvg(IReadOnlyList<SegmentDto> lines, BoundsDto bounds)
    {
        double pad = Math.Max(1, Math.Max(bounds.Width, bounds.Height) * 0.1);
        double vx = bounds.MinX - pad;
        double vy = -(bounds.MaxY + pad);
        double vw = Math.Max(1, bounds.Width + pad * 2);
        double vh = Math.Max(1, bounds.Height + pad * 2);
        double stroke = Math.Max(vw, vh) * 0.012;

        var sb = new StringBuilder();
        sb.Append(FormattableString.Invariant(
            $"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"{vx:G6} {vy:G6} {vw:G6} {vh:G6}\">"));
        foreach (var line in lines)
        {
            sb.Append(FormattableString.Invariant(
                $"<line data-id=\"{line.Id}\" x1=\"{line.Start.X:G7}\" y1=\"{-line.Start.Y:G7}\" x2=\"{line.End.X:G7}\" y2=\"{-line.End.Y:G7}\" stroke=\"#59D5AC\" stroke-width=\"{stroke:G5}\" stroke-linecap=\"round\"/>"));
        }
        sb.Append("</svg>");
        return sb.ToString();
    }
}
