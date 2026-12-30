using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Graph.Core;

public sealed record Spline2(
    string Id,
    IReadOnlyList<Point2> ControlPoints,
    bool Closed = false,
    int Degree = 3,
    BimMetadata? Bim = null)
{
    public IReadOnlyList<Point2> SamplePoints(int stepsPerSpan = 8)
    {
        int n = ControlPoints.Count;
        if (n < 2) return ControlPoints;
        if (n == 2 && !Closed) return ControlPoints;
        int steps = Math.Max(2, stepsPerSpan);
        var pts = new List<Point2>((Closed ? n : n - 1) * steps + 1);
        int spans = Closed ? n : n - 1;
        for (int i = 0; i < spans; i++)
        {
            Point2 Get(int idx) => Closed
                ? ControlPoints[((idx % n) + n) % n]
                : ControlPoints[Math.Clamp(idx, 0, n - 1)];
            Point2 p0 = Get(i - 1);
            Point2 p1 = Get(i);
            Point2 p2 = Get(i + 1);
            Point2 p3 = Get(i + 2);
            for (int s = 0; s < steps; s++)
            {
                double t = (double)s / steps;
                double t2 = t * t;
                double t3 = t2 * t;
                double x = 0.5 * ((2 * p1.X) + (-p0.X + p2.X) * t
                    + (2 * p0.X - 5 * p1.X + 4 * p2.X - p3.X) * t2
                    + (-p0.X + 3 * p1.X - 3 * p2.X + p3.X) * t3);
                double y = 0.5 * ((2 * p1.Y) + (-p0.Y + p2.Y) * t
                    + (2 * p0.Y - 5 * p1.Y + 4 * p2.Y - p3.Y) * t2
                    + (-p0.Y + 3 * p1.Y - 3 * p2.Y + p3.Y) * t3);
                pts.Add(new Point2(x, y));
            }
        }
        pts.Add(Closed ? ControlPoints[0] : ControlPoints[^1]);
        return pts.AsReadOnly();
    }

    public double ApproximateLength()
    {
        var pts = SamplePoints(8);
        double sum = 0;
        for (int i = 1; i < pts.Count; i++)
            sum += GeometryOps.Distance(pts[i - 1], pts[i]);
        return sum;
    }

    public override string ToString() =>
        FormattableString.Invariant($"Spline({ControlPoints.Count} ctrl{(Closed ? ", closed" : "")})");
}

public sealed record Arc3(
    string Id,
    Point3 Start,
    Point3 Mid,
    Point3 End,
    BimMetadata? Bim = null)
{
    public bool TryComputeCircle(out Point3 center, out Point3 normal, out double radius, out double sweepRad)
    {
        center = default;
        normal = new Point3(0, 0, 1);
        radius = 0;
        sweepRad = 0;

        var a = Sub(Mid, Start);
        var b = Sub(End, Start);
        var n = Cross(a, b);
        double nLenSq = Dot(n, n);
        if (!double.IsFinite(nLenSq) || nLenSq < 1e-18) return false;

        double aLenSq = Dot(a, a);
        double bLenSq = Dot(b, b);
        var cVec = Scale(Add(Scale(Cross(n, a), bLenSq), Scale(Cross(b, n), aLenSq)), 0.5 / nLenSq);
        center = Add(Start, cVec);
        radius = Math.Sqrt(Dot(cVec, cVec));
        if (!double.IsFinite(radius) || radius <= 1e-12) return false;

        normal = Scale(n, 1.0 / Math.Sqrt(nLenSq));
        var u = Scale(Sub(Start, center), 1.0 / radius);
        var v = Cross(normal, u);
        double aMid = Math.Atan2(Dot(Sub(Mid, center), v), Dot(Sub(Mid, center), u));
        double aEnd = Math.Atan2(Dot(Sub(End, center), v), Dot(Sub(End, center), u));
        if (aMid < 0) aMid += 2 * Math.PI;
        if (aEnd < 0) aEnd += 2 * Math.PI;
        sweepRad = aMid <= aEnd ? aEnd : aEnd - 2 * Math.PI;
        return double.IsFinite(sweepRad);
    }

    public IReadOnlyList<Point3> SamplePoints(int segments = 24)
    {
        int count = Math.Max(4, segments);
        if (!TryComputeCircle(out var center, out var normal, out double radius, out double sweep))
            return Array.AsReadOnly(new[] { Start, Mid, End });

        var u = Scale(Sub(Start, center), 1.0 / radius);
        var v = Cross(normal, u);
        var pts = new Point3[count + 1];
        for (int i = 0; i <= count; i++)
        {
            double ang = sweep * i / count;
            pts[i] = Add(center, Add(Scale(u, radius * Math.Cos(ang)), Scale(v, radius * Math.Sin(ang))));
        }
        return Array.AsReadOnly(pts);
    }

    public double Length()
    {
        if (TryComputeCircle(out _, out _, out double r, out double sweep))
            return r * Math.Abs(sweep);
        return GeometryOps.Distance3(Start, Mid) + GeometryOps.Distance3(Mid, End);
    }

    public override string ToString() => FormattableString.Invariant($"Arc3D({Start}→{Mid}→{End})");

    private static Point3 Add(Point3 a, Point3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    private static Point3 Sub(Point3 a, Point3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    private static Point3 Scale(Point3 a, double s) => new(a.X * s, a.Y * s, a.Z * s);
    private static double Dot(Point3 a, Point3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
    private static Point3 Cross(Point3 a, Point3 b) => new(
        a.Y * b.Z - a.Z * b.Y,
        a.Z * b.X - a.X * b.Z,
        a.X * b.Y - a.Y * b.X);
}

public enum SolidOpKind
{
    Union,
    Subtract,
    Intersect,
    Loft,
    Sweep
}

public sealed record SolidOp3(
    string Id,
    SolidOpKind Operation,
    IReadOnlyList<object> Operands,
    double EstimatedVolume,
    Point3 BoundsMin,
    Point3 BoundsMax,
    IReadOnlyList<Point2>? ProfileA = null,
    IReadOnlyList<Point2>? ProfileB = null,
    double ElevationA = 0,
    double ElevationB = 0,
    IReadOnlyList<Point3>? Spine = null,
    BimMetadata? Bim = null)
{
    public double Volume => EstimatedVolume;
    public override string ToString() =>
        FormattableString.Invariant($"Solid{Operation}(vol={EstimatedVolume:0.##})");
}

public sealed record TextNote2(
    string Id,
    Point2 Position,
    string Content,
    double Height,
    double RotationDeg = 0,
    bool IsMultiline = false,
    double Width = 0,
    BimMetadata? Bim = null)
{
    public override string ToString() =>
        $"{(IsMultiline ? "MText" : "Text")}(\"{Content}\", h={Height})";
}

public sealed record Dimension2(
    string Id,
    Point2 Start,
    Point2 End,
    double Offset,
    string? TextOverride = null,
    BimMetadata? Bim = null)
{
    public double MeasuredLength => GeometryOps.Distance(Start, End);
    public override string ToString() =>
        FormattableString.Invariant($"Dim({MeasuredLength:0.##})");
}

public sealed record Hatch2(
    string Id,
    IReadOnlyList<Point2> Boundary,
    string Pattern = "ANSI31",
    double Scale = 1.0,
    double AngleDeg = 0,
    BimMetadata? Bim = null)
{
    public double Area => GeometryOps.PolygonArea(Boundary);
    public override string ToString() =>
        FormattableString.Invariant($"Hatch({Pattern}, area={Area:0.##})");
}

public sealed record BlockInsert2(
    string Id,
    string BlockName,
    Point2 Position,
    double Scale = 1.0,
    double RotationDeg = 0,
    IReadOnlyDictionary<string, string>? Attributes = null,
    BimMetadata? Bim = null)
{
    public IReadOnlyDictionary<string, string> Attributes { get; init; } =
        Attributes ?? new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));

    public override string ToString() =>
        $"Block({BlockName} @ {Position}, attrs={Attributes.Count})";
}

/// <summary>Pure deterministic constructors for Loft, Sweep, and Solid3d boolean operations.</summary>
public static class SolidOps
{
    public static (IReadOnlyList<Point2> Points, double Area, BimMetadata? Bim) ExtractClosedProfile(object profile, string nodeId, string port)
    {
        var items = GeometryOps.FlattenGeometry(profile, nodeId);
        if (items.Count != 1)
            throw new GraphException($"Вход «{nodeId}.{port}» ожидает один замкнутый контур (Polyline или Circle).",
                "invalid_geometry", nodeId, port);
        BimMetadata? bim = GeometryOps.GetBim(items[0]);
        IReadOnlyList<Point2> pts = items[0] switch
        {
            Polyline2 pl when pl.Closed && pl.Points.Count >= 3 => pl.Points,
            Polyline2 pl when pl.Points.Count >= 3 => pl.Points,
            Circle2 c => SampleCircle(c, 32),
            _ => throw new GraphException($"Вход «{nodeId}.{port}» ожидает замкнутую Polyline (3+ точки) или Circle.",
                "invalid_geometry", nodeId, port)
        };
        double area = GeometryOps.PolygonArea(pts);
        if (!double.IsFinite(area) || area <= 1e-12)
            throw new GraphException($"Контур «{nodeId}.{port}» имеет нулевую площадь.", "invalid_geometry", nodeId, port);
        return (pts, area, bim);
    }

    public static SolidOp3 MakeLoft(string id, object profileA, object profileB, double elevA, double elevB)
    {
        if (!double.IsFinite(elevA) || !double.IsFinite(elevB) || Math.Abs(elevB - elevA) <= 1e-9)
            throw new GraphException($"Узел Loft «{id}» требует различные отметки elevationA и elevationB.",
                "invalid_dimension", id);
        var (pA, aA, bimA) = ExtractClosedProfile(profileA, id, "profileA");
        var (pB, aB, _) = ExtractClosedProfile(profileB, id, "profileB");
        double h = Math.Abs(elevB - elevA);
        double volume = h / 3.0 * (aA + aB + Math.Sqrt(aA * aB));
        var all = pA.Concat(pB).ToArray();
        var min = new Point3(all.Min(p => p.X), all.Min(p => p.Y), Math.Min(elevA, elevB));
        var max = new Point3(all.Max(p => p.X), all.Max(p => p.Y), Math.Max(elevA, elevB));
        return new SolidOp3(id, SolidOpKind.Loft, Array.Empty<object>(), volume, min, max, pA, pB, elevA, elevB, null, bimA);
    }

    public static SolidOp3 MakeSweep(string id, object profile, object path)
    {
        var (pts, area, bim) = ExtractClosedProfile(profile, id, "profile");
        var pathItems = GeometryOps.FlattenGeometry(path, id);
        if (pathItems.Count != 1)
            throw new GraphException($"Вход «{id}.path» ожидает одну направляющую кривую (Line3D, Polyline3D, Arc3D или Line).",
                "invalid_geometry", id, "path");
        IReadOnlyList<Point3> spine;
        double spineLen;
        switch (pathItems[0])
        {
            case Segment3 s3:
                spine = Array.AsReadOnly(new[] { s3.Start, s3.End });
                spineLen = GeometryOps.Distance3(s3.Start, s3.End);
                break;
            case Polyline3 p3 when p3.Points.Count >= 2:
                spine = p3.Points;
                spineLen = GeometryOps.Length(p3);
                break;
            case Arc3 a3:
                spine = a3.SamplePoints(24);
                spineLen = a3.Length();
                break;
            case Segment s2:
                spine = Array.AsReadOnly(new[] { new Point3(s2.Start.X, s2.Start.Y, 0), new Point3(s2.End.X, s2.End.Y, 0) });
                spineLen = GeometryOps.Distance(s2.Start, s2.End);
                break;
            default:
                throw new GraphException($"Вход «{id}.path» ожидает Line3D, Polyline3D, Arc3D или Line.",
                    "invalid_geometry", id, "path");
        }
        if (!double.IsFinite(spineLen) || spineLen <= 1e-9)
            throw new GraphException($"Путь вытягивания «{id}» имеет нулевую длину.", "invalid_geometry", id, "path");
        double volume = area * spineLen;
        double rx = (pts.Max(p => p.X) - pts.Min(p => p.X)) * 0.5;
        double ry = (pts.Max(p => p.Y) - pts.Min(p => p.Y)) * 0.5;
        var min = new Point3(spine.Min(p => p.X) - rx, spine.Min(p => p.Y) - ry, spine.Min(p => p.Z) - Math.Max(rx, ry));
        var max = new Point3(spine.Max(p => p.X) + rx, spine.Max(p => p.Y) + ry, spine.Max(p => p.Z) + Math.Max(rx, ry));
        return new SolidOp3(id, SolidOpKind.Sweep, Array.Empty<object>(), volume, min, max, pts, null, 0, 0, spine, bim);
    }

    public static SolidOp3 MakeBoolean(string id, SolidOpKind op, object solidA, object solidB)
    {
        var (aObj, aVol, aMin, aMax, aBim) = ExtractSolid(solidA, id, "a");
        var (bObj, bVol, bMin, bMax, _) = ExtractSolid(solidB, id, "b");
        double ox = Math.Max(0, Math.Min(aMax.X, bMax.X) - Math.Max(aMin.X, bMin.X));
        double oy = Math.Max(0, Math.Min(aMax.Y, bMax.Y) - Math.Max(aMin.Y, bMin.Y));
        double oz = Math.Max(0, Math.Min(aMax.Z, bMax.Z) - Math.Max(aMin.Z, bMin.Z));
        double vOverlap = ox * oy * oz;

        double vol;
        Point3 rMin, rMax;
        switch (op)
        {
            case SolidOpKind.Union:
                vol = aVol + bVol - vOverlap;
                rMin = new Point3(Math.Min(aMin.X, bMin.X), Math.Min(aMin.Y, bMin.Y), Math.Min(aMin.Z, bMin.Z));
                rMax = new Point3(Math.Max(aMax.X, bMax.X), Math.Max(aMax.Y, bMax.Y), Math.Max(aMax.Z, bMax.Z));
                break;
            case SolidOpKind.Subtract:
                vol = Math.Max(0, aVol - vOverlap);
                rMin = aMin;
                rMax = aMax;
                break;
            case SolidOpKind.Intersect:
                if (vOverlap <= 1e-12)
                    throw new GraphException($"Тела в узле SolidIntersect «{id}» не пересекаются.", "invalid_geometry", id);
                vol = vOverlap;
                rMin = new Point3(Math.Max(aMin.X, bMin.X), Math.Max(aMin.Y, bMin.Y), Math.Max(aMin.Z, bMin.Z));
                rMax = new Point3(Math.Min(aMax.X, bMax.X), Math.Min(aMax.Y, bMax.Y), Math.Min(aMax.Z, bMax.Z));
                break;
            default:
                throw new GraphException($"Неизвестная булева операция «{op}».", "invalid_geometry", id);
        }
        return new SolidOp3(id, op, Array.AsReadOnly(new[] { aObj, bObj }), vol, rMin, rMax, Bim: aBim);
    }

    public static (object Solid, double Volume, Point3 Min, Point3 Max, BimMetadata? Bim) ExtractSolid(object raw, string nodeId, string port)
    {
        var items = GeometryOps.FlattenGeometry(raw, nodeId);
        if (items.Count != 1)
            throw new GraphException($"Вход «{nodeId}.{port}» ожидает одно 3D-тело (Box3D, Extrude или SolidOp3).",
                "invalid_geometry", nodeId, port);
        return items[0] switch
        {
            Box3 b => (b, b.Volume, b.BoundsMin, b.BoundsMax, b.Bim),
            Extrusion3 e => (e, e.Volume, e.BoundsMin, e.BoundsMax, e.Bim),
            SolidOp3 s => (s, s.Volume, s.BoundsMin, s.BoundsMax, s.Bim),
            _ => throw new GraphException($"Вход «{nodeId}.{port}» ожидает 3D-тело (Box3D, Extrude или SolidOp3).",
                "type_mismatch", nodeId, port)
        };
    }

    private static IReadOnlyList<Point2> SampleCircle(Circle2 c, int sides)
    {
        var ring = new Point2[sides];
        for (int i = 0; i < sides; i++)
        {
            double ang = 2.0 * Math.PI * i / sides;
            ring[i] = new Point2(c.Center.X + c.Radius * Math.Cos(ang), c.Center.Y + c.Radius * Math.Sin(ang));
        }
        return Array.AsReadOnly(ring);
    }
}

/// <summary>Pure in-memory JSON/CSV table operations (no file I/O) for Graph.Core nodes.</summary>
public static class CoreTableOps
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static string TableFromBim(object geom, string nodeId)
    {
        var items = GeometryOps.FlattenGeometry(geom, nodeId);
        var columns = new[] { "Category", "Mark", "Material", "Level", "Layer", "Count", "Length", "Volume" };
        var rows = items
            .GroupBy(item =>
            {
                var bim = GeometryOps.GetBim(item);
                return (
                    Category: bim?.Category ?? "Untagged",
                    Mark: bim?.Mark ?? "",
                    Material: bim?.Material ?? "",
                    Level: bim?.Level ?? "",
                    Layer: bim?.Layer ?? "0");
            })
            .OrderBy(g => g.Key.Category, StringComparer.Ordinal)
            .ThenBy(g => g.Key.Mark, StringComparer.Ordinal)
            .ThenBy(g => g.Key.Level, StringComparer.Ordinal)
            .Select(g => new[]
            {
                g.Key.Category,
                g.Key.Mark,
                g.Key.Material,
                g.Key.Level,
                g.Key.Layer,
                g.Count().ToString(CultureInfo.InvariantCulture),
                Math.Round(g.Sum(GeometryOps.Length), 4).ToString(CultureInfo.InvariantCulture),
                Math.Round(g.Sum(GeometryOps.Volume), 4).ToString(CultureInfo.InvariantCulture)
            })
            .ToArray();
        return JsonSerializer.Serialize(new { columns, rows }, JsonOptions);
    }

    public static string TableToCsv(string tableJson, string nodeId)
    {
        using var doc = JsonDocument.Parse(tableJson);
        var root = doc.RootElement;
        if (!root.TryGetProperty("columns", out var colsEl) || colsEl.ValueKind != JsonValueKind.Array)
            throw new GraphException($"Таблица JSON в узле «{nodeId}» должна содержать массив columns.", "invalid_table", nodeId);
        if (!root.TryGetProperty("rows", out var rowsEl) || rowsEl.ValueKind != JsonValueKind.Array)
            throw new GraphException($"Таблица JSON в узле «{nodeId}» должна содержать массив rows.", "invalid_table", nodeId);

        var sb = new StringBuilder();
        sb.AppendLine(string.Join(",", colsEl.EnumerateArray().Select(c => EscapeCsv(c.ToString()))));
        foreach (var row in rowsEl.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Array)
                throw new GraphException($"Строка таблицы в узле «{nodeId}» должна быть массивом.", "invalid_table", nodeId);
            sb.AppendLine(string.Join(",", row.EnumerateArray().Select(c => EscapeCsv(c.ToString()))));
        }
        return sb.ToString().TrimEnd('\r', '\n');
    }

    public static string TableFromCsv(string csv, string nodeId)
    {
        if (csv == null) throw new GraphException($"Пустой CSV в узле «{nodeId}».", "invalid_table", nodeId);
        var rows = ParseCsvRows(csv);
        if (rows.Count == 0)
            return JsonSerializer.Serialize(new { columns = Array.Empty<string>(), rows = Array.Empty<string[]>() }, JsonOptions);
        var columns = rows[0].ToArray();
        var dataRows = rows.Skip(1).Select(r => r.ToArray()).ToArray();
        return JsonSerializer.Serialize(new { columns, rows = dataRows }, JsonOptions);
    }

    public static string EscapeCsv(string field)
    {
        if (field.IndexOfAny(new[] { ',', '"', '\r', '\n' }) < 0) return field;
        return "\"" + field.Replace("\"", "\"\"") + "\"";
    }

    public static List<List<string>> ParseCsvRows(string csv)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var cell = new StringBuilder();
        bool inQuotes = false;
        for (int i = 0; i < csv.Length; i++)
        {
            char c = csv[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < csv.Length && csv[i + 1] == '"') { cell.Append('"'); i++; }
                    else inQuotes = false;
                }
                else cell.Append(c);
            }
            else if (c == '"')
            {
                inQuotes = true;
            }
            else if (c == ',')
            {
                row.Add(cell.ToString());
                cell.Clear();
            }
            else if (c == '\r' || c == '\n')
            {
                if (c == '\r' && i + 1 < csv.Length && csv[i + 1] == '\n') i++;
                row.Add(cell.ToString());
                cell.Clear();
                if (row.Count > 1 || row[0].Length > 0) rows.Add(row);
                row = new List<string>();
            }
            else
            {
                cell.Append(c);
            }
        }
        if (cell.Length > 0 || row.Count > 0)
        {
            row.Add(cell.ToString());
            if (row.Count > 1 || row[0].Length > 0) rows.Add(row);
        }
        return rows;
    }
}
