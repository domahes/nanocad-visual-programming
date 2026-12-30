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

public sealed record BimAuditIssue(string ElementId, string Code, string Message);

public sealed record BimAuditReport(
    int TotalElements,
    int TaggedElements,
    int IssueCount,
    double TotalVolume,
    double TotalLength,
    IReadOnlyList<BimAuditIssue> Issues)
{
    public bool IsCompliant => IssueCount == 0;
}

/// <summary>Specialized 3D structural frame generator implementing IGraphModelAdapter.</summary>
public sealed class Structural3dAgent : IGraphModelAdapter
{
    public string Name => "structural-3d-agent-v1";

    public string GenerateGraphJson(string prompt, IReadOnlyList<NodeDescriptor> catalog, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string text = (prompt ?? "").ToLowerInvariant();
        if (!Regex.IsMatch(text, @"3d|этаж|колон|каркас|навес|рам|frame|box|плит"))
            throw new GraphException("Запрос не распознан как 3D-конструктивная задача.", "unsupported_prompt");

        double span = ExtractNumber(text, @"(?:прол[её]т|ширин\w*|span)\s*[=:]?\s*(\d+(?:[.,]\d+)?)", 12.0, "м");
        double depth = ExtractNumber(text, @"(?:глубин\w*|шаг\w*|depth)\s*[=:]?\s*(\d+(?:[.,]\d+)?)", 6.0, "м");
        double height = ExtractNumber(text, @"(?:высот\w*|height)\s*[=:]?\s*(\d+(?:[.,]\d+)?)", 3.6, "м");
        int bays = (int)Math.Clamp(ExtractNumber(text, @"(\d+)\s*(?:секц|прол[её]т|бай|шаг|bays?)", 2, ""), 1, 12);
        int floors = (int)Math.Clamp(ExtractNumber(text, @"(\d+)\s*(?:этаж|ярус|уров|floors?)", 2, ""), 1, 8);
        string material = text.Contains("сталь") || text.Contains("steel") ? "Steel S245" : "Concrete B25";

        double colSize = 0.4;
        double slabThickness = 0.25;
        double totalW = Math.Round(span, 3);
        double bayStep = Math.Round(totalW / bays, 4);
        double totalH = Math.Round(height * floors, 3);

        var nodes = new List<object>
        {
            new { id = "zero", type = "Number", value = 0.0 },
            new { id = "colW", type = "Number", value = colSize },
            new { id = "totalH", type = "Number", value = totalH },
            new { id = "spanX", type = "Number", value = totalW },
            new { id = "depthY", type = "Number", value = Math.Round(depth, 3) },
            new { id = "bayStep", type = "Number", value = bayStep },
            new { id = "bayCnt", type = "Number", value = (double)(bays + 1) },
            new { id = "floorH", type = "Number", value = Math.Round(height, 3) },
            new { id = "floorCnt", type = "Number", value = (double)floors },
            new { id = "slabT", type = "Number", value = slabThickness },
            new { id = "catCol", type = "String", value = "Column" },
            new { id = "markCol", type = "String", value = "K1" },
            new { id = "matCol", type = "String", value = material },
            new { id = "lvlAll", type = "String", value = "L1-LN" },
            new { id = "layCol", type = "String", value = "BIM_Columns" },
            new { id = "catSlab", type = "String", value = "Slab" },
            new { id = "markSlab", type = "String", value = "P1" },
            new { id = "laySlab", type = "String", value = "BIM_Slabs" },
            new { id = "catBrace", type = "String", value = "Brace" },
            new { id = "markBrace", type = "String", value = "SV1" },
            new { id = "layBrace", type = "String", value = "BIM_Braces" },

            new { id = "orig", type = "Point3D", inputs = new { x = "zero", y = "zero", z = "zero" } },
            new { id = "col0", type = "Box3D", inputs = new { origin = "orig", width = "colW", depth = "colW", height = "totalH" } },
            new { id = "colRow1", type = "ArrayLinear3D", inputs = new { geometry = "col0", dx = "bayStep", dy = "zero", dz = "zero", count = "bayCnt" } },
            new { id = "colRow2", type = "Move3D", inputs = new { geometry = "colRow1", dx = "zero", dy = "depthY", dz = "zero" } },
            new { id = "colsRaw", type = "ListJoin", inputs = new { a = "colRow1", b = "colRow2" } },
            new { id = "cols", type = "BimElement", inputs = new { geometry = "colsRaw", category = "catCol", mark = "markCol", material = "matCol", level = "lvlAll", layer = "layCol" } },

            new { id = "sp0", type = "Point", inputs = new { x = "zero", y = "zero" } },
            new { id = "sp1", type = "Point", inputs = new { x = "spanX", y = "zero" } },
            new { id = "sp2", type = "Point", inputs = new { x = "spanX", y = "depthY" } },
            new { id = "sp3", type = "Point", inputs = new { x = "zero", y = "depthY" } },
            new { id = "sxs", type = "Number", value = 0.0 },
            new { id = "slabPts1", type = "ListJoin", inputs = new { a = "cols", b = "cols" } }
        };

        // Replace dummy helper nodes with clean closed Box3D slabs arrayed vertically.
        nodes.RemoveAt(nodes.Count - 1);
        nodes.RemoveAt(nodes.Count - 1);
        nodes.RemoveRange(nodes.Count - 4, 4);

        nodes.Add(new { id = "slabOrig", type = "Point3D", inputs = new { x = "zero", y = "zero", z = "floorH" } });
        nodes.Add(new { id = "slabW", type = "Add", inputs = new { a = "spanX", b = "colW" } });
        nodes.Add(new { id = "slabD", type = "Add", inputs = new { a = "depthY", b = "colW" } });
        nodes.Add(new { id = "slab0", type = "Box3D", inputs = new { origin = "slabOrig", width = "slabW", depth = "slabD", height = "slabT" } });
        nodes.Add(new { id = "slabsArr", type = "ArrayLinear3D", inputs = new { geometry = "slab0", dx = "zero", dy = "zero", dz = "floorH", count = "floorCnt" } });
        nodes.Add(new { id = "slabs", type = "BimElement", inputs = new { geometry = "slabsArr", category = "catSlab", mark = "markSlab", material = "matCol", level = "lvlAll", layer = "laySlab" } });

        nodes.Add(new { id = "brP0", type = "Point3D", inputs = new { x = "zero", y = "zero", z = "zero" } });
        nodes.Add(new { id = "brP1", type = "Point3D", inputs = new { x = "bayStep", y = "zero", z = "floorH" } });
        nodes.Add(new { id = "br0", type = "Line3D", inputs = new { start = "brP0", end = "brP1" } });
        nodes.Add(new { id = "braces", type = "BimElement", inputs = new { geometry = "br0", category = "catBrace", mark = "markBrace", material = "matCol", level = "lvlAll", layer = "layBrace" } });

        nodes.Add(new { id = "all0", type = "ListJoin", inputs = new { a = "cols", b = "slabs" } });
        nodes.Add(new { id = "all", type = "ListJoin", inputs = new { a = "all0", b = "braces" } });
        nodes.Add(new { id = "vol", type = "TotalVolume", inputs = new { geometry = "all" } });
        nodes.Add(new { id = "takeoff", type = "BimTakeoff", inputs = new { geometry = "all" } });

        string json = JsonSerializer.Serialize(new
        {
            version = 1,
            nodes,
            outputs = new[] { "cols", "slabs", "braces" }
        }, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
        GraphEngine.Evaluate(json);
        return json;
    }

    private static double ExtractNumber(string text, string pattern, double fallback, string unitHint)
    {
        var m = Regex.Match(text, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!m.Success) return fallback;
        string raw = m.Groups[1].Value.Replace(',', '.');
        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && v > 0
            ? v
            : fallback;
    }
}

/// <summary>Specialized BIM completeness and quality auditor operating on evaluated GraphResult.</summary>
public static class BimAuditorAgent
{
    public static BimAuditReport Audit(GraphResult result)
    {
        result.RequireComplete("Аудит BIM");
        if (result.HasUnmaterializedGeometry) throw new GraphException("Требуется материализация точной геометрии; неполная BIM-таблица запрещена.","geometry_kernel_required");
        var all = new List<(string Id, double Length, double Volume, BimMetadata? Bim)>();
        foreach (var l in result.Lines) all.Add((l.Id, GeometryOps.Length(l), 0, l.Bim));
        foreach (var c in result.Circles) all.Add((c.Id, GeometryOps.Length(c), 0, c.Bim));
        foreach (var a in result.Arcs) all.Add((a.Id, GeometryOps.Length(a), 0, a.Bim));
        foreach (var p in result.Polylines) all.Add((p.Id, GeometryOps.Length(p), 0, p.Bim));
        foreach (var l3 in result.Lines3D) all.Add((l3.Id, GeometryOps.Length(l3), 0, l3.Bim));
        foreach (var p3 in result.Polylines3D) all.Add((p3.Id, GeometryOps.Length(p3), 0, p3.Bim));
        foreach (var b in result.Boxes3D) all.Add((b.Id, 0, b.Volume, b.Bim));
        foreach (var e in result.Extrusions3D) all.Add((e.Id, 0, e.Volume, e.Bim));

        var issues = new List<BimAuditIssue>();
        int tagged = 0;
        foreach (var item in all)
        {
            if (item.Bim == null)
            {
                issues.Add(new BimAuditIssue(item.Id, "missing_bim_tag", $"Элемент «{item.Id}» не имеет BIM-метаданных."));
                continue;
            }
            tagged++;
            if (string.IsNullOrWhiteSpace(item.Bim.Mark))
                issues.Add(new BimAuditIssue(item.Id, "missing_mark", $"Элемент «{item.Id}» не имеет марки (mark)."));
            if (string.IsNullOrWhiteSpace(item.Bim.Material))
                issues.Add(new BimAuditIssue(item.Id, "missing_material", $"Элемент «{item.Id}» не имеет материала."));
            if (string.IsNullOrWhiteSpace(item.Bim.Level))
                issues.Add(new BimAuditIssue(item.Id, "missing_level", $"Элемент «{item.Id}» не имеет уровня."));
            if (string.Equals(item.Bim.Layer, "0", StringComparison.Ordinal))
                issues.Add(new BimAuditIssue(item.Id, "default_layer", $"Элемент «{item.Id}» размещён на слое по умолчанию \"0\"."));
        }

        return new BimAuditReport(
            all.Count,
            tagged,
            issues.Count,
            all.Sum(x => x.Volume),
            all.Sum(x => x.Length),
            issues.AsReadOnly());
    }
}
