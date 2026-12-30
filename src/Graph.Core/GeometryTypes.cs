using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Graph.Core;

public readonly record struct Point2(double X, double Y)
{
    public override string ToString() => FormattableString.Invariant($"({X}, {Y})");
}

public readonly record struct Point3(double X, double Y, double Z)
{
    public override string ToString() => FormattableString.Invariant($"({X}, {Y}, {Z})");
}

public sealed record BimMetadata(
    string Category,
    string Mark,
    string Material,
    string Level,
    string Layer = "0")
{
    public void Validate(string nodeId)
    {
        if (string.IsNullOrWhiteSpace(Category))
            throw new GraphException($"Поле category узла «{nodeId}» не должно быть пустым.", "invalid_bim", nodeId, "category");
        string[] fields = { Category, Mark ?? "", Material ?? "", Level ?? "", Layer ?? "0" };
        foreach (string f in fields)
        {
            if (f.Length > 128)
                throw new GraphException($"Поле BIM-метаданных узла «{nodeId}» превышает 128 символов.", "invalid_bim", nodeId);
        }
        // Reuse ManualNodeSettings secret detector by validating a prompt payload.
        string checkText = string.Join(" ", fields);
        new ManualNodeSettings(Prompt: checkText).Validate("AiPromptNode", nodeId);
    }

    public override string ToString() => $"{Category}:{Mark} ({Material}, {Level}, {Layer})";
}

public sealed record Segment(string Id, Point2 Start, Point2 End, BimMetadata? Bim = null)
{
    public override string ToString() => $"{Start} → {End}";
}

public sealed record Circle2(string Id, Point2 Center, double Radius, BimMetadata? Bim = null)
{
    public override string ToString() => FormattableString.Invariant($"Circle({Center}, r={Radius})");
}

public sealed record Arc2(string Id, Point2 Center, double Radius, double StartAngleDeg, double EndAngleDeg, BimMetadata? Bim = null)
{
    public override string ToString() =>
        FormattableString.Invariant($"Arc({Center}, r={Radius}, {StartAngleDeg}°→{EndAngleDeg}°)");
}

public sealed record Polyline2(string Id, IReadOnlyList<Point2> Points, bool Closed, BimMetadata? Bim = null)
{
    public override string ToString() =>
        FormattableString.Invariant($"Polyline({Points.Count} pts{(Closed ? ", closed" : "")})");
}

public sealed record Segment3(string Id, Point3 Start, Point3 End, BimMetadata? Bim = null)
{
    public override string ToString() => $"{Start} → {End}";
}

public sealed record Polyline3(string Id, IReadOnlyList<Point3> Points, bool Closed, BimMetadata? Bim = null)
{
    public override string ToString() =>
        FormattableString.Invariant($"Polyline3D({Points.Count} pts{(Closed ? ", closed" : "")})");
}

public sealed record Box3(string Id, Point3 Origin, double Width, double Depth, double Height, BimMetadata? Bim = null)
{
    public double Volume => Width * Depth * Height;
    public Point3 BoundsMin => Origin;
    public Point3 BoundsMax => new(Origin.X + Width, Origin.Y + Depth, Origin.Z + Height);
    public override string ToString() =>
        FormattableString.Invariant($"Box3D({Origin}, {Width}×{Depth}×{Height})");
}

public sealed record Extrusion3(string Id, IReadOnlyList<Point2> Profile, double Elevation, double Height, BimMetadata? Bim = null)
{
    public double ProfileArea => GeometryOps.PolygonArea(Profile);
    public double Volume => ProfileArea * Height;
    public Point3 BoundsMin => new(
        Profile.Min(p => p.X),
        Profile.Min(p => p.Y),
        Elevation);
    public Point3 BoundsMax => new(
        Profile.Max(p => p.X),
        Profile.Max(p => p.Y),
        Elevation + Height);
    public override string ToString() =>
        FormattableString.Invariant($"Extrusion3D({Profile.Count} pts, z={Elevation}, h={Height})");
}

public static class GeometryOps
{
    public static Point2 ArcPoint(Arc2 arc, double angleDeg)
    {
        // Exact quadrant points keep axis-aligned dimensions free of trig noise.
        double angle = angleDeg % 360;
        if (angle < 0) angle += 360;
        double r = arc.Radius;
        var c = arc.Center;
        return angle switch
        {
            0 => new(c.X + r, c.Y),
            90 => new(c.X, c.Y + r),
            180 => new(c.X - r, c.Y),
            270 => new(c.X, c.Y - r),
            _ => new(c.X + r * Math.Cos(angle * Math.PI / 180),
                     c.Y + r * Math.Sin(angle * Math.PI / 180))
        };
    }

    // Only the signed sweep is drawn. A clockwise arc can cross zero.
    public static IEnumerable<Point2> ArcExtents(Arc2 arc)
    {
        yield return ArcPoint(arc, arc.StartAngleDeg);
        yield return ArcPoint(arc, arc.EndAngleDeg);
        double start = Math.Min(arc.StartAngleDeg, arc.EndAngleDeg) % 360;
        double sweep = Math.Abs(arc.EndAngleDeg - arc.StartAngleDeg);
        for (int angle = 0; angle < 360; angle += 90)
            if ((angle - start + 360) % 360 <= sweep)
                yield return ArcPoint(arc, angle);
    }

    public static double Distance(Point2 a, Point2 b)
    {
        double dx = b.X - a.X;
        double dy = b.Y - a.Y;
        double largest = Math.Max(Math.Abs(dx), Math.Abs(dy));
        if (largest == 0 || !double.IsFinite(largest)) return largest;
        double ratio = Math.Min(Math.Abs(dx), Math.Abs(dy)) / largest;
        return largest * Math.Sqrt(1 + ratio * ratio);
    }

    public static double Distance3(Point3 a, Point3 b)
    {
        double dx = b.X - a.X;
        double dy = b.Y - a.Y;
        double dz = b.Z - a.Z;
        double largest = Math.Max(Math.Abs(dx), Math.Max(Math.Abs(dy), Math.Abs(dz)));
        if (largest == 0 || !double.IsFinite(largest)) return largest;
        double rx = dx / largest, ry = dy / largest, rz = dz / largest;
        return largest * Math.Sqrt(rx * rx + ry * ry + rz * rz);
    }

    public static double PolygonArea(IReadOnlyList<Point2> pts)
    {
        if (pts.Count < 3) return 0;
        double sum = 0;
        for (int i = 0; i < pts.Count; i++)
        {
            var a = pts[i];
            var b = pts[(i + 1) % pts.Count];
            sum += a.X * b.Y - b.X * a.Y;
        }
        return Math.Abs(sum) * 0.5;
    }

    public static double Length(object geom) => geom switch
    {
        Segment s => Distance(s.Start, s.End),
        Circle2 c => 2.0 * Math.PI * c.Radius,
        Arc2 a => a.Radius * Math.Abs(a.EndAngleDeg - a.StartAngleDeg) * Math.PI / 180.0,
        Polyline2 p => PolylineLength(p),
        Segment3 s3 => Distance3(s3.Start, s3.End),
        Polyline3 p3 => Polyline3Length(p3),
        Spline2 sp => sp.ApproximateLength(),
        Arc3 a3 => a3.Length(),
        Dimension2 dm => dm.MeasuredLength,
        Box3 or Extrusion3 or SolidOp3 or TextNote2 or Hatch2 or BlockInsert2 => 0.0,
        IReadOnlyList<object> list => list.Sum(Length),
        _ => throw new GraphException("Ожидался геометрический объект.", "type_mismatch")
    };

    public static double Volume(object geom) => geom switch
    {
        Box3 b => b.Volume,
        Extrusion3 e => e.Volume,
        SolidOp3 so => so.Volume,
        Segment or Circle2 or Arc2 or Polyline2 or Segment3 or Polyline3
            or Spline2 or Arc3 or TextNote2 or Dimension2 or Hatch2 or BlockInsert2 => 0.0,
        IReadOnlyList<object> list => list.Sum(Volume),
        _ => throw new GraphException("Ожидался геометрический объект.", "type_mismatch")
    };

    public static BimMetadata? GetBim(object geom) => geom switch
    {
        Segment s => s.Bim,
        Circle2 c => c.Bim,
        Arc2 a => a.Bim,
        Polyline2 p => p.Bim,
        Segment3 s3 => s3.Bim,
        Polyline3 p3 => p3.Bim,
        Box3 b => b.Bim,
        Extrusion3 e => e.Bim,
        Spline2 sp => sp.Bim,
        Arc3 a3 => a3.Bim,
        SolidOp3 so => so.Bim,
        TextNote2 tn => tn.Bim,
        Dimension2 dm => dm.Bim,
        Hatch2 h => h.Bim,
        BlockInsert2 bi => bi.Bim,
        _ => null
    };

    private static double PolylineLength(Polyline2 p)
    {
        double sum = 0;
        for (int i = 1; i < p.Points.Count; i++)
            sum += Distance(p.Points[i - 1], p.Points[i]);
        if (p.Closed && p.Points.Count > 2)
            sum += Distance(p.Points[^1], p.Points[0]);
        return sum;
    }

    private static double Polyline3Length(Polyline3 p)
    {
        double sum = 0;
        for (int i = 1; i < p.Points.Count; i++)
            sum += Distance3(p.Points[i - 1], p.Points[i]);
        if (p.Closed && p.Points.Count > 2)
            sum += Distance3(p.Points[^1], p.Points[0]);
        return sum;
    }

    public static Point2 Translate(Point2 p, double dx, double dy) => new(p.X + dx, p.Y + dy);
    public static Point3 Translate3(Point3 p, double dx, double dy, double dz) => new(p.X + dx, p.Y + dy, p.Z + dz);

    public static Point2 Rotate(Point2 p, Point2 center, double angleDeg)
    {
        double rad = angleDeg % 360 * Math.PI / 180.0;
        double cos = Math.Cos(rad);
        double sin = Math.Sin(rad);
        double dx = p.X - center.X;
        double dy = p.Y - center.Y;
        return new Point2(center.X + dx * cos - dy * sin, center.Y + dx * sin + dy * cos);
    }

    public static Point2 Scale(Point2 p, Point2 center, double factor) =>
        new(center.X + (p.X - center.X) * factor, center.Y + (p.Y - center.Y) * factor);

    public static Point2 Mirror(Point2 p, Point2 p1, Point2 p2, string nodeId)
    {
        double dx = p2.X - p1.X;
        double dy = p2.Y - p1.Y;
        double lenSq = dx * dx + dy * dy;
        if (!double.IsFinite(lenSq) || lenSq == 0)
            throw new GraphException($"Ось отражения узла «{nodeId}» вырождена.", "invalid_axis", nodeId);
        double t = ((p.X - p1.X) * dx + (p.Y - p1.Y) * dy) / lenSq;
        double projX = p1.X + t * dx;
        double projY = p1.Y + t * dy;
        return new Point2(2 * projX - p.X, 2 * projY - p.Y);
    }

    public static IReadOnlyList<object> FlattenGeometry(object geom, string nodeId)
    {
        var output = new List<object>();
        Collect(geom);
        return output.AsReadOnly();

        void Collect(object item)
        {
            switch (item)
            {
                case Segment or Circle2 or Arc2 or Polyline2 or Segment3 or Polyline3 or Box3 or Extrusion3
                    or Spline2 or Arc3 or SolidOp3 or TextNote2 or Dimension2 or Hatch2 or BlockInsert2:
                    output.Add(item);
                    break;
                case IReadOnlyList<object> list:
                    foreach (var child in list) Collect(child);
                    break;
                default:
                    throw new GraphException($"Узел «{nodeId}» ожидает геометрический объект.", "type_mismatch", nodeId);
            }
        }
    }

    public static IReadOnlyList<object> WithBim(object geom, string idPrefix, BimMetadata bim)
    {
        bim.Validate(idPrefix);
        var items = FlattenGeometry(geom, idPrefix);
        var result = new List<object>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            string id = items.Count == 1 ? idPrefix : $"{idPrefix}_{i}";
            result.Add(items[i] switch
            {
                Segment s => s with { Id = id, Bim = bim },
                Circle2 c => c with { Id = id, Bim = bim },
                Arc2 a => a with { Id = id, Bim = bim },
                Polyline2 p => p with { Id = id, Bim = bim },
                Segment3 s3 => s3 with { Id = id, Bim = bim },
                Polyline3 p3 => p3 with { Id = id, Bim = bim },
                Box3 b => b with { Id = id, Bim = bim },
                Extrusion3 e => e with { Id = id, Bim = bim },
                Spline2 sp => sp with { Id = id, Bim = bim },
                Arc3 a3 => a3 with { Id = id, Bim = bim },
                SolidOp3 so => so with { Id = id, Bim = bim },
                TextNote2 tn => tn with { Id = id, Bim = bim },
                Dimension2 dm => dm with { Id = id, Bim = bim },
                Hatch2 h => h with { Id = id, Bim = bim },
                BlockInsert2 bi => bi with { Id = id, Bim = bim },
                _ => throw new GraphException($"Узел «{idPrefix}» ожидает геометрический объект.", "type_mismatch", idPrefix)
            });
        }
        return result.AsReadOnly();
    }

    public static IReadOnlyList<object> TransformGeometry3D(
        object geom,
        string idPrefix,
        double dx,
        double dy,
        double dz)
    {
        var items = FlattenGeometry(geom, idPrefix);
        var result = new List<object>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            string id = items.Count == 1 ? idPrefix : $"{idPrefix}_{i}";
            switch (items[i])
            {
                case Segment s:
                    if (dz == 0)
                    {
                        var a = Translate(s.Start, dx, dy);
                        var b = Translate(s.End, dx, dy);
                        EnsureFinite(a, idPrefix); EnsureFinite(b, idPrefix);
                        result.Add(new Segment(id, a, b, s.Bim));
                    }
                    else
                    {
                        var a3 = new Point3(s.Start.X + dx, s.Start.Y + dy, dz);
                        var b3 = new Point3(s.End.X + dx, s.End.Y + dy, dz);
                        EnsureFinite3(a3, idPrefix); EnsureFinite3(b3, idPrefix);
                        result.Add(new Segment3(id, a3, b3, s.Bim));
                    }
                    break;
                case Polyline2 pl:
                    if (dz == 0)
                    {
                        var pts = pl.Points.Select(p => Translate(p, dx, dy)).ToArray();
                        foreach (var pt in pts) EnsureFinite(pt, idPrefix);
                        result.Add(new Polyline2(id, Array.AsReadOnly(pts), pl.Closed, pl.Bim));
                    }
                    else
                    {
                        var pts3 = pl.Points.Select(p => new Point3(p.X + dx, p.Y + dy, dz)).ToArray();
                        foreach (var pt in pts3) EnsureFinite3(pt, idPrefix);
                        result.Add(new Polyline3(id, Array.AsReadOnly(pts3), pl.Closed, pl.Bim));
                    }
                    break;
                case Circle2 c:
                    var cc = Translate(c.Center, dx, dy);
                    EnsureFinite(cc, idPrefix);
                    result.Add(new Circle2(id, cc, c.Radius, c.Bim));
                    break;
                case Arc2 a:
                    var ac = Translate(a.Center, dx, dy);
                    EnsureFinite(ac, idPrefix);
                    result.Add(new Arc2(id, ac, a.Radius, a.StartAngleDeg, a.EndAngleDeg, a.Bim));
                    break;
                case Segment3 s3:
                    var s3a = Translate3(s3.Start, dx, dy, dz);
                    var s3b = Translate3(s3.End, dx, dy, dz);
                    EnsureFinite3(s3a, idPrefix); EnsureFinite3(s3b, idPrefix);
                    result.Add(new Segment3(id, s3a, s3b, s3.Bim));
                    break;
                case Polyline3 pl3:
                    var pl3Pts = pl3.Points.Select(p => Translate3(p, dx, dy, dz)).ToArray();
                    foreach (var pt in pl3Pts) EnsureFinite3(pt, idPrefix);
                    result.Add(new Polyline3(id, Array.AsReadOnly(pl3Pts), pl3.Closed, pl3.Bim));
                    break;
                case Box3 b:
                    var o = Translate3(b.Origin, dx, dy, dz);
                    EnsureFinite3(o, idPrefix);
                    result.Add(b with { Id = id, Origin = o });
                    break;
                case Extrusion3 e:
                    var ep = e.Profile.Select(p => Translate(p, dx, dy)).ToArray();
                    foreach (var pt in ep) EnsureFinite(pt, idPrefix);
                    double elev = e.Elevation + dz;
                    if (!double.IsFinite(elev))
                        throw new GraphException($"Переполнение координаты Z в узле «{idPrefix}».", "overflow", idPrefix);
                    result.Add(e with { Id = id, Profile = Array.AsReadOnly(ep), Elevation = elev });
                    break;
            }
        }
        return result.AsReadOnly();
    }

    public static string BuildBimTakeoffJson(object geom, string nodeId)
    {
        var items = FlattenGeometry(geom, nodeId);
        var groups = items
            .GroupBy(item =>
            {
                var bim = GetBim(item);
                return (
                    Category: bim?.Category ?? "Untagged",
                    Level: bim?.Level ?? "",
                    Material: bim?.Material ?? "",
                    Layer: bim?.Layer ?? "0");
            })
            .OrderBy(g => g.Key.Category, StringComparer.Ordinal)
            .ThenBy(g => g.Key.Level, StringComparer.Ordinal)
            .ThenBy(g => g.Key.Material, StringComparer.Ordinal)
            .Select(g => new
            {
                category = g.Key.Category,
                level = g.Key.Level,
                material = g.Key.Material,
                layer = g.Key.Layer,
                count = g.Count(),
                totalLength = Math.Round(g.Sum(Length), 4),
                totalVolume = Math.Round(g.Sum(Volume), 4),
                marks = g.Select(x => GetBim(x)?.Mark ?? "")
                    .Where(m => m.Length > 0)
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(m => m, StringComparer.Ordinal)
                    .ToArray()
            })
            .ToArray();
        var payload = new
        {
            totalCount = items.Count,
            totalLength = Math.Round(items.Sum(Length), 4),
            totalVolume = Math.Round(items.Sum(Volume), 4),
            groups
        };
        return JsonSerializer.Serialize(payload, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
    }

    public static IReadOnlyList<object> TransformGeometry(
        object geom,
        string idPrefix,
        Func<Point2, Point2> mapPoint,
        double uniformScale = 1.0,
        double angleDeltaDeg = 0.0,
        bool mirrored = false)
    {
        var items = FlattenGeometry(geom, idPrefix);
        var result = new List<object>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            string id = items.Count == 1 ? idPrefix : $"{idPrefix}_{i}";
            switch (items[i])
            {
                case Segment s:
                    var a = mapPoint(s.Start);
                    var b = mapPoint(s.End);
                    EnsureFinite(a, idPrefix);
                    EnsureFinite(b, idPrefix);
                    if (a == b) throw new GraphException($"Отрезок «{id}» имеет нулевую длину.", "zero_length", idPrefix);
                    result.Add(new Segment(id, a, b));
                    break;
                case Circle2 c:
                    var cc = mapPoint(c.Center);
                    double r = Math.Abs(c.Radius * uniformScale);
                    EnsureFinite(cc, idPrefix);
                    if (!double.IsFinite(r) || r <= 0)
                        throw new GraphException($"Недопустимый радиус окружности «{id}».", "invalid_radius", idPrefix);
                    result.Add(new Circle2(id, cc, r));
                    break;
                case Arc2 arc:
                    var ac = mapPoint(arc.Center);
                    double ar = Math.Abs(arc.Radius * uniformScale);
                    EnsureFinite(ac, idPrefix);
                    if (!double.IsFinite(ar) || ar <= 0)
                        throw new GraphException($"Недопустимый радиус дуги «{id}».", "invalid_radius", idPrefix);
                    double sa = mirrored ? -arc.StartAngleDeg + angleDeltaDeg : arc.StartAngleDeg + angleDeltaDeg;
                    double ea = mirrored ? -arc.EndAngleDeg + angleDeltaDeg : arc.EndAngleDeg + angleDeltaDeg;
                    if (!double.IsFinite(ea - sa) || sa == ea)
                        throw new GraphException($"Потеря точности углов дуги «{id}».", "invalid_angle", idPrefix);
                    result.Add(new Arc2(id, ac, ar, sa, ea));
                    break;
                case Polyline2 pl:
                    var pts = pl.Points.Select(mapPoint).ToArray();
                    foreach (var pt in pts) EnsureFinite(pt, idPrefix);
                    result.Add(new Polyline2(id, pts, pl.Closed));
                    break;
            }
        }
        return result.AsReadOnly();
    }

    private static void EnsureFinite(Point2 p, string nodeId)
    {
        if (!double.IsFinite(p.X) || !double.IsFinite(p.Y))
            throw new GraphException($"Переполнение координат в узле «{nodeId}».", "overflow", nodeId);
    }

    private static void EnsureFinite3(Point3 p, string nodeId)
    {
        if (!double.IsFinite(p.X) || !double.IsFinite(p.Y) || !double.IsFinite(p.Z))
            throw new GraphException($"Переполнение координат 3D в узле «{nodeId}».", "overflow", nodeId);
    }
}
