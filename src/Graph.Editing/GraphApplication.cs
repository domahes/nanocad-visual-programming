using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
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

/// <summary>Application facade for CLI, tests, and MCP Server v1 (L0-L1 read and evaluate only).</summary>
public sealed class GraphApplication
{
    public const int MaxFileBytes = 256 * 1024;
    private readonly string[] _allowedRoots;
    private readonly Dictionary<Guid, GraphDocument> _documents = new();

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
        _documents[doc.Id] = doc;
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

    public EvaluationReport EvaluateGraph(string? path = null, string? json = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            string source = LoadJsonInput(path, json);
            var result = GraphEngine.Evaluate(source, cache: null, cancellationToken);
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

    public PreviewReport PreviewGraph(string? path = null, string? json = null, bool includeSvg = false,
        CancellationToken cancellationToken = default)
    {
        var eval = EvaluateGraph(path, json, cancellationToken);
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
