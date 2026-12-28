using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using Graph.Core;

namespace Graph.Editing;

public interface IGraphModelAdapter
{
    string Name { get; }
    string GenerateGraphJson(string description, IReadOnlyList<NodeDescriptor> catalog, CancellationToken ct = default);
}

public sealed class DelegateGraphModelAdapter : IGraphModelAdapter
{
    private readonly Func<string, IReadOnlyList<NodeDescriptor>, CancellationToken, string> _handler;
    public string Name { get; }

    public DelegateGraphModelAdapter(
        string name,
        Func<string, IReadOnlyList<NodeDescriptor>, CancellationToken, string> handler)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Adapter name is required.", nameof(name));
        Name = name;
        _handler = handler ?? throw new ArgumentNullException(nameof(handler));
    }

    public string GenerateGraphJson(string description, IReadOnlyList<NodeDescriptor> catalog, CancellationToken ct = default) =>
        _handler(description, catalog, ct);
}

public sealed record GeneratedGraphProposal(
    string Description,
    string TemplateUsed,
    string GraphJson,
    EvaluationReport Evaluation,
    BoundsDto? Bounds,
    string Summary);

/// <summary>Offline template generator with optional pluggable model adapter.</summary>
public static class GraphAssistant
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static GeneratedGraphProposal GenerateFromDescription(string description) =>
        GenerateFromDescription(description, null, CancellationToken.None);

    public static GeneratedGraphProposal GenerateFromDescription(
        string description,
        IGraphModelAdapter? modelAdapter,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(description))
            throw new GraphException("Укажите текстовое описание требуемой модели.", "invalid_arguments");

        if (modelAdapter != null)
        {
            ct.ThrowIfCancellationRequested();
            string modelJson = modelAdapter.GenerateGraphJson(description, NodeCatalog.All, ct);
            if (string.IsNullOrWhiteSpace(modelJson))
                throw new GraphException($"Адаптер «{modelAdapter.Name}» вернул пустой ответ.", "invalid_model_output");
            return BuildProposal(description, $"model:{modelAdapter.Name}", modelJson, $"{modelAdapter.Name}: {description.Trim()}");
        }

        string lower = description.ToLowerInvariant();
        double? trussSpan = ExtractDimension(lower,
            @"(?:прол[её]т\w*|span|длин\w*|ширин\w*)\s*[:=]?\s*(\d+(?:[.,]\d+)?)\s*(мм|mm|см|cm|м|m)?")
            ?? ExtractDimension(lower, @"(?:ферм\w*|truss)\s+(\d+(?:[.,]\d+)?)\s*(мм|mm|см|cm|м|m)");
        string template;
        string json;
        string summary;

        if (ContainsAny(lower, "сетк", "колонн", "grid", "column"))
        {
            double cols = Math.Clamp(Math.Round(ExtractInt(lower, @"(\d+)\s*[xх×]\s*(\d+)", 1)
                ?? ExtractAfter(lower, @"(?:колонн\w*|столб\w*|cols?|columns?)\s*[:=]?\s*(\d+)") ?? 4), 1, 50);
            double rows = Math.Clamp(Math.Round(ExtractInt(lower, @"(\d+)\s*[xх×]\s*(\d+)", 2)
                ?? ExtractAfter(lower, @"(?:ряд\w*|rows?)\s*[:=]?\s*(\d+)") ?? 3), 1, 50);
            double stepX = ExtractAfter(lower, @"(?:шаг\w*\s*(?:по\s*)?x|stepx|step)\s*[:=]?\s*(\d+(?:[.,]\d+)?)") ?? 6000;
            double stepY = ExtractAfter(lower, @"(?:шаг\w*\s*(?:по\s*)?y|stepy)\s*[:=]?\s*(\d+(?:[.,]\d+)?)") ?? stepX;
            double radius = ExtractAfter(lower, @"(?:радиус\w*|radius|r)\s*[:=]?\s*(\d+(?:[.,]\d+)?)") ?? 250;
            if (radius <= 0) radius = 250;

            template = "column_grid";
            json = BuildColumnGridJson(cols, rows, stepX, stepY, radius);
            summary = $"Сетка колонн {cols} × {rows} (шаг {stepX} × {stepY}, радиус {radius})";
        }
        else if (ContainsAny(lower, "радиал", "кругов", "radial", "polar"))
        {
            double count = Math.Clamp(Math.Round(
                ExtractAfter(lower, @"(?:кол\w*|шт\w*|count|элемент\w*|луч\w*)\s*[:=]?\s*(\d+)")
                ?? ExtractFirstNumber(lower) ?? 12), 2, 128);
            double r1 = ExtractAfter(lower, @"(?:r1|внутр\w*|inner)\s*[:=]?\s*(\d+(?:[.,]\d+)?)") ?? 20;
            double r2 = ExtractAfter(lower, @"(?:r2|внеш\w*|outer|радиус\w*|radius)\s*[:=]?\s*(\d+(?:[.,]\d+)?)") ?? 60;
            if (r2 <= r1) r2 = r1 + 40;
            double angle = ExtractAfter(lower, @"(?:угол\w*|angle)\s*[:=]?\s*(\d+(?:[.,]\d+)?)") ?? 360;

            template = "radial_array";
            json = BuildRadialArrayJson(count, r1, r2, angle);
            summary = $"Радиальный массив из {count} элементов (r1={r1}, r2={r2}, угол {angle}°)";
        }
        else if (ContainsAny(lower, "ферм", "truss") && ContainsAny(lower, "секц", "bay", "панел", "многопрол"))
        {
            double span = trussSpan ?? 12000;
            double height = ExtractDimension(lower, @"(?:высот\w*|height)\s*[:=]?\s*(\d+(?:[.,]\d+)?)\s*(мм|mm|см|cm|м|m)?") ?? 1500;
            double bays = Math.Clamp(Math.Round(
                ExtractAfter(lower, @"(\d+)\s*(?:секц|bay|панел)")
                ?? ExtractAfter(lower, @"(?:секц\w*|bays?)\s*[:=]?\s*(\d+)") ?? 4), 1, 64);

            template = "parametric_truss";
            json = BuildParametricTrussJson(span, height, bays);
            summary = $"Параметрическая ферма: пролёт {span}, высота {height}, секций {bays}";
        }
        else if (ContainsAny(lower, "ферм", "truss"))
        {
            double span = trussSpan ?? 120;
            double height = ExtractDimension(lower, @"(?:высот\w*|height)\s*[:=]?\s*(\d+(?:[.,]\d+)?)\s*(мм|mm|см|cm|м|m)?") ?? 35;

            template = "simple_truss";
            json = BuildSimpleTrussJson(span / 2.0, height);
            summary = $"Треугольная ферма: пролёт {span}, высота {height}";
        }
        else throw new GraphException(
            "Не найден шаблон. Укажите ферму, сетку колонн или радиальный массив либо предложите JSON.",
            "unsupported_template");

        return BuildProposal(description, template, json, summary);
    }

    private static GeneratedGraphProposal BuildProposal(string description, string template, string json, string summary)
    {
        var result = GraphEngine.Evaluate(json);
        var eval = new EvaluationReport(
            true,
            result.Nodes.Select(n => new NodeEvaluationDto(
                n.Id, n.Type, n.ValueType, n.Label, n.DurationMs, n.FromCache, n.Inputs)).ToArray(),
            result.Lines.Select(s => new SegmentDto(s.Id, new PointDto(s.Start.X, s.Start.Y), new PointDto(s.End.X, s.End.Y))).ToArray(),
            result.TotalDurationMs,
            Array.Empty<Diagnostic>(),
            result.Circles.Select(c => new CircleDto(c.Id, new PointDto(c.Center.X, c.Center.Y), c.Radius)).ToArray(),
            result.Arcs.Select(a => new ArcDto(a.Id, new PointDto(a.Center.X, a.Center.Y), a.Radius, a.StartAngleDeg, a.EndAngleDeg)).ToArray(),
            result.Polylines.Select(p => new PolylineDto(p.Id, p.Points.Select(pt => new PointDto(pt.X, pt.Y)).ToArray(), p.Closed)).ToArray());
        var bounds = GraphApplication.ComputeBounds(eval.Lines, eval.Circles, eval.Arcs, eval.Polylines);
        return new GeneratedGraphProposal(description, template, json, eval, bounds, summary);
    }

    public static string BuildSimpleTrussJson(double half, double rise) => Serialize(new
    {
        version = 1,
        nodes = new object[]
        {
            new { id = "zero", type = "Number", value = 0.0 },
            new { id = "half", type = "Number", value = half },
            new { id = "rise", type = "Number", value = rise },
            new { id = "span", type = "Add", inputs = new { a = "half", b = "half" } },
            new { id = "left", type = "Point", inputs = new { x = "zero", y = "zero" } },
            new { id = "top", type = "Point", inputs = new { x = "half", y = "rise" } },
            new { id = "right", type = "Point", inputs = new { x = "span", y = "zero" } },
            new { id = "leftSlope", type = "Line", inputs = new { start = "left", end = "top" } },
            new { id = "rightSlope", type = "Line", inputs = new { start = "top", end = "right" } },
            new { id = "base", type = "Line", inputs = new { start = "left", end = "right" } }
        },
        outputs = new[] { "leftSlope", "rightSlope", "base" }
    });

    public static string BuildParametricTrussJson(double span, double height, double bays) => Serialize(new
    {
        version = 1,
        nodes = new object[]
        {
            new { id = "zero", type = "Number", value = 0.0 },
            new { id = "one", type = "Number", value = 1.0 },
            new { id = "span", type = "Number", value = span },
            new { id = "height", type = "Number", value = height },
            new { id = "bays", type = "Number", value = bays },
            new { id = "nodeCount", type = "Add", inputs = new { a = "bays", b = "one" } },
            new { id = "xs", type = "LinSpace", inputs = new { start = "zero", end = "span", count = "nodeCount" } },
            new { id = "ysBot", type = "Range", inputs = new { start = "zero", step = "zero", count = "nodeCount" } },
            new { id = "ysTop", type = "Range", inputs = new { start = "height", step = "zero", count = "nodeCount" } },
            new { id = "botPts", type = "PointsZip", inputs = new { xs = "xs", ys = "ysBot" } },
            new { id = "topPts", type = "PointsZip", inputs = new { xs = "xs", ys = "ysTop" } },
            new { id = "bottomChord", type = "LineChain", inputs = new { points = "botPts" } },
            new { id = "topChord", type = "LineChain", inputs = new { points = "topPts" } },
            new { id = "verticals", type = "LineZip", inputs = new { starts = "botPts", ends = "topPts" } },
            new { id = "chords", type = "ListJoin", inputs = new { a = "bottomChord", b = "topChord" } },
            new { id = "truss", type = "ListJoin", inputs = new { a = "chords", b = "verticals" } }
        },
        outputs = new[] { "truss" }
    });

    public static string BuildColumnGridJson(double cols, double rows, double stepX, double stepY, double radius) => Serialize(new
    {
        version = 1,
        nodes = new object[]
        {
            new { id = "ox", type = "Number", value = 0.0 },
            new { id = "oy", type = "Number", value = 0.0 },
            new { id = "stepX", type = "Number", value = stepX },
            new { id = "stepY", type = "Number", value = stepY },
            new { id = "countX", type = "Number", value = cols },
            new { id = "countY", type = "Number", value = rows },
            new { id = "radius", type = "Number", value = radius },
            new { id = "grid", type = "GridPoints", inputs = new { originX = "ox", originY = "oy", stepX = "stepX", stepY = "stepY", countX = "countX", countY = "countY" } },
            new { id = "columns", type = "CircleAtPoints", inputs = new { centers = "grid", radius = "radius" } }
        },
        outputs = new[] { "columns" }
    });

    public static string BuildRadialArrayJson(double count, double r1, double r2, double totalAngle) => Serialize(new
    {
        version = 1,
        nodes = new object[]
        {
            new { id = "zero", type = "Number", value = 0.0 },
            new { id = "r1", type = "Number", value = r1 },
            new { id = "r2", type = "Number", value = r2 },
            new { id = "count", type = "Number", value = count },
            new { id = "angle", type = "Number", value = totalAngle },
            new { id = "p1", type = "Point", inputs = new { x = "r1", y = "zero" } },
            new { id = "p2", type = "Point", inputs = new { x = "r2", y = "zero" } },
            new { id = "spoke", type = "Line", inputs = new { start = "p1", end = "p2" } },
            new { id = "array", type = "ArrayRadial", inputs = new { geometry = "spoke", cx = "zero", cy = "zero", count = "count", totalAngleDeg = "angle" } }
        },
        outputs = new[] { "array" }
    });

    private static string Serialize(object model) => JsonSerializer.Serialize(model, JsonOptions);

    private static bool ContainsAny(string text, params string[] terms) =>
        terms.Any(t => text.Contains(t, StringComparison.Ordinal));

    private static double? ExtractAfter(string text, string pattern)
    {
        var m = Regex.Match(text, pattern, RegexOptions.IgnoreCase);
        return m.Success ? ParseDouble(m.Groups[1].Value) : null;
    }

    private static double? ExtractInt(string text, string pattern, int group)
    {
        var m = Regex.Match(text, pattern, RegexOptions.IgnoreCase);
        return m.Success ? ParseDouble(m.Groups[group].Value) : null;
    }

    private static double? ExtractDimension(string text, string pattern)
    {
        var m = Regex.Match(text, pattern, RegexOptions.IgnoreCase);
        if (!m.Success) return null;
        double? val = ParseDouble(m.Groups[1].Value);
        if (val == null) return null;
        string unit = m.Groups[2].Value.ToLowerInvariant();
        double scaled = unit switch
        {
            "м" or "m" => val.Value * 1000.0,
            "см" or "cm" => val.Value * 10.0,
            _ => val.Value
        };
        if (!double.IsFinite(scaled)) throw new GraphException("Слишком большой размер.", "overflow");
        return scaled;
    }

    private static double? ExtractFirstNumber(string text)
    {
        var m = Regex.Match(text, @"(\d+(?:[.,]\d+)?)");
        return m.Success ? ParseDouble(m.Groups[1].Value) : null;
    }

    private static double ParseDouble(string raw)
    {
        if (double.TryParse(raw.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double d)
            && double.IsFinite(d)) return d;
        throw new GraphException("Слишком большое число в описании.", "overflow");
    }
}
