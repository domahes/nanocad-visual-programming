using System;
using System.Collections.Generic;
using System.Linq;

namespace Graph.Core;

public readonly record struct Point2(double X, double Y)
{
    public override string ToString() => FormattableString.Invariant($"({X}, {Y})");
}

public sealed record Segment(string Id, Point2 Start, Point2 End)
{
    public override string ToString() => $"{Start} → {End}";
}

public sealed record Circle2(string Id, Point2 Center, double Radius)
{
    public override string ToString() => FormattableString.Invariant($"Circle({Center}, r={Radius})");
}

public sealed record Arc2(string Id, Point2 Center, double Radius, double StartAngleDeg, double EndAngleDeg)
{
    public override string ToString() =>
        FormattableString.Invariant($"Arc({Center}, r={Radius}, {StartAngleDeg}°→{EndAngleDeg}°)");
}

public sealed record Polyline2(string Id, IReadOnlyList<Point2> Points, bool Closed)
{
    public override string ToString() =>
        FormattableString.Invariant($"Polyline({Points.Count} pts{(Closed ? ", closed" : "")})");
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

    public static double Length(object geom) => geom switch
    {
        Segment s => Distance(s.Start, s.End),
        Circle2 c => 2.0 * Math.PI * c.Radius,
        Arc2 a => a.Radius * Math.Abs(a.EndAngleDeg - a.StartAngleDeg) * Math.PI / 180.0,
        Polyline2 p => PolylineLength(p),
        IReadOnlyList<object> list => list.Sum(Length),
        _ => throw new GraphException("Ожидался геометрический объект.", "type_mismatch")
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

    public static Point2 Translate(Point2 p, double dx, double dy) => new(p.X + dx, p.Y + dy);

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
                case Segment or Circle2 or Arc2 or Polyline2:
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
}
