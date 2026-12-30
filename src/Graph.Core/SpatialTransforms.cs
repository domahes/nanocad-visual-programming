using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Graph.Core;

/// <summary>
/// Exact transformations of representations available in the Basic kernel. Unsupported
/// oriented solids/ellipses/etc. fail closed; no substituted bounding box or polyline.
/// </summary>
public static class SpatialTransforms
{
    public static IReadOnlyList<object> Apply(object geometry, Matrix4x4 matrix, string nodeId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Validate even if there is no geometry; singular transforms are not accepted.
        _ = matrix.Inverse();
        var items = GeometryOps.FlattenGeometry(geometry, nodeId);
        if (items.Count > GraphEngine.MaxCollectionItems)
            throw new GraphException("Слишком много объектов для преобразования.", "range_limit", nodeId);
        var output = new List<object>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string id = items.Count == 1 ? nodeId : $"{nodeId}_{i}";
            output.Add(ApplyOne(items[i], matrix, id, nodeId));
        }
        return output.AsReadOnly();
    }

    private static object ApplyOne(object item, Matrix4x4 m, string id, string nodeId)
    {
        // An XY plane is represented without elevation in the legacy 2D types.
        bool xy = m.M31 == 0 && m.M32 == 0 && m.M34 == 0;
        Point3 P(Point2 p, double z = 0) => m.Transform(new Point3(p.X,p.Y,z));
        static Point2 XY(Point3 p) => new(p.X,p.Y);
        GraphException Unsupported() => new($"Преобразование {item.GetType().Name} нельзя точно представить в Basic; требуется подходящее геометрическое ядро.",
            "unsupported_transform", nodeId, "geometry");
        GraphException Degenerate() => new("Преобразование создаёт вырожденную геометрию.", "degenerate_geometry", nodeId, "geometry");

        // Test similarity in the source curve's plane, not merely the world's axes.
        double Similarity(Vector3 u, Vector3 v)
        {
            Vector3 a = m.Transform(u), b = m.Transform(v);
            double la = a.Length, lb = b.Length;
            if (!double.IsFinite(la) || !double.IsFinite(lb) || la <= 0 || lb <= 0 ||
                Math.Abs(la/lb - 1) > 1e-12 || Math.Abs(a.Normalized().Dot(b.Normalized())) > 1e-12)
                throw Unsupported();
            return la;
        }

        (double Scale, double Angle, double Sign) PlanarSimilarity()
        {
            if (!xy) throw Unsupported();
            double scale = Similarity(Vector3.UnitX, Vector3.UnitY);
            Vector3 a = m.XAxis.Normalized(), b = m.YAxis.Normalized();
            double sign = a.Cross(b).Z < 0 ? -1 : 1;
            return (scale, Math.Atan2(a.Y,a.X) * 180 / Math.PI, sign);
        }

        double Positive(double x) => double.IsFinite(x) && x > 0 ? x : throw Degenerate();

        switch (item)
        {
            case Segment s:
            {
                var a = P(s.Start); var b = P(s.End);
                if (a == b) throw Degenerate();
                return xy ? new Segment(id,XY(a),XY(b),s.Bim) : new Segment3(id,a,b,s.Bim);
            }
            case Segment3 s:
            {
                var a = m.Transform(s.Start); var b = m.Transform(s.End);
                if (a == b) throw Degenerate();
                return s with { Id = id, Start = a, End = b };
            }
            case Polyline2 p:
            {
                var points = p.Points.Select(v => P(v)).ToArray();
                return xy ? new Polyline2(id,Array.AsReadOnly(points.Select(XY).ToArray()),p.Closed,p.Bim)
                          : new Polyline3(id,Array.AsReadOnly(points),p.Closed,p.Bim);
            }
            case Polyline3 p:
                return p with { Id = id, Points = Array.AsReadOnly(p.Points.Select(m.Transform).ToArray()) };
            case Circle2 c:
            {
                var (scale, _, _) = PlanarSimilarity();
                return c with { Id = id, Center = XY(P(c.Center)), Radius = Positive(c.Radius*scale) };
            }
            case Arc2 a when xy:
            {
                var (scale, angle, sign) = PlanarSimilarity();
                double start = GeometryTolerance.Finite(angle + sign*(a.StartAngleDeg % 360));
                double sweep = GeometryTolerance.Finite(sign*(a.EndAngleDeg-a.StartAngleDeg));
                double end = GeometryTolerance.Finite(start+sweep);
                if (start == end) throw Degenerate();
                return a with { Id = id, Center = XY(P(a.Center)), Radius = Positive(a.Radius*scale),
                    StartAngleDeg = start, EndAngleDeg = end };
            }
            case Arc2 a:
            {
                _ = Similarity(Vector3.UnitX, Vector3.UnitY);
                double sweep = a.EndAngleDeg-a.StartAngleDeg;
                if (Math.Abs(sweep) >= 360) throw Unsupported();
                var result = new Arc3(id, P(GeometryOps.ArcPoint(a,a.StartAngleDeg)),
                    P(GeometryOps.ArcPoint(a,a.StartAngleDeg+sweep/2)),
                    P(GeometryOps.ArcPoint(a,a.EndAngleDeg)), a.Bim);
                if (!result.TryComputeCircle(out _,out _,out _,out _)) throw Degenerate();
                return result;
            }
            case Arc3 a:
            {
                if (!a.TryComputeCircle(out var center, out var normal, out _, out _)) throw Degenerate();
                var u = Vector3.Between(center,a.Start).Normalized();
                var v = new Vector3(normal.X,normal.Y,normal.Z).Cross(u).Normalized();
                _ = Similarity(u,v);
                var result = a with { Id = id, Start = m.Transform(a.Start), Mid = m.Transform(a.Mid), End = m.Transform(a.End) };
                if (!result.TryComputeCircle(out _,out _,out _,out _)) throw Degenerate();
                return result;
            }
            case Spline2 s when xy:
                return s with { Id = id, ControlPoints = Array.AsReadOnly(s.ControlPoints.Select(p => XY(P(p))).ToArray()) };
            case Box3 b:
            {
                // Axis-aligned/permuted boxes remain boxes. Otherwise a vertical prism retains
                // its exact rectangular profile as Extrusion3; tilted solids require B-Rep.
                var x = m.XAxis; var y = m.YAxis; var z = m.ZAxis;
                static int Axis(Vector3 v) => v.X != 0 && v.Y == 0 && v.Z == 0 ? 0 :
                    v.Y != 0 && v.X == 0 && v.Z == 0 ? 1 : v.Z != 0 && v.X == 0 && v.Y == 0 ? 2 : -1;
                var axes = new[]{Axis(x),Axis(y),Axis(z)};
                if (axes.All(a => a >= 0) && axes.Distinct().Count() == 3)
                {
                    var pts = new BoundingBox3(b.BoundsMin,b.BoundsMax).Corners().Select(m.Transform).ToArray();
                    var min = new Point3(pts.Min(p=>p.X),pts.Min(p=>p.Y),pts.Min(p=>p.Z));
                    var max = new Point3(pts.Max(p=>p.X),pts.Max(p=>p.Y),pts.Max(p=>p.Z));
                    return new Box3(id,min,Positive(max.X-min.X),Positive(max.Y-min.Y),Positive(max.Z-min.Z),b.Bim);
                }
                if (x.Z != 0 || y.Z != 0 || z.X != 0 || z.Y != 0) throw Unsupported();
                var o = b.Origin; var e = b.BoundsMax;
                var profile = Array.AsReadOnly(new[]{new Point2(o.X,o.Y),new Point2(e.X,o.Y),new Point2(e.X,e.Y),new Point2(o.X,e.Y)});
                return Prism(profile,o.Z,b.Height,b.Bim);
            }
            case Extrusion3 e:
                if (m.M31 != 0 || m.M32 != 0 || m.M13 != 0 || m.M23 != 0) throw Unsupported();
                return Prism(e.Profile,e.Elevation,e.Height,e.Bim);
            case TextNote2 t:
            {
                var (scale, angle, sign) = PlanarSimilarity();
                if (sign < 0) throw Unsupported(); // Mirrored glyphs are not represented by TextNote2.
                return t with { Id = id, Position = XY(P(t.Position)), Height = Positive(t.Height*scale),
                    Width = GeometryTolerance.Finite(t.Width*scale), RotationDeg = GeometryTolerance.Finite(t.RotationDeg+angle) };
            }
            case Dimension2 d:
            {
                var (scale, _, sign) = PlanarSimilarity();
                return d with { Id = id, Start = XY(P(d.Start)), End = XY(P(d.End)), Offset = GeometryTolerance.Finite(d.Offset*scale*sign) };
            }
            case Hatch2 h:
            {
                var (scale, angle, sign) = PlanarSimilarity();
                if (sign < 0) throw Unsupported(); // Mirrored asymmetric hatch patterns cannot be assumed equivalent.
                return h with { Id = id, Boundary = Array.AsReadOnly(h.Boundary.Select(p=>XY(P(p))).ToArray()),
                    Scale = Positive(h.Scale*scale), AngleDeg = GeometryTolerance.Finite(h.AngleDeg+angle) };
            }
            case BlockInsert2 b:
            {
                var (scale, angle, sign) = PlanarSimilarity();
                if (sign < 0) throw Unsupported();
                return b with { Id = id, Position = XY(P(b.Position)), Scale = Positive(b.Scale*scale),
                    RotationDeg = GeometryTolerance.Finite(b.RotationDeg+angle) };
            }
            default: throw Unsupported();
        }

        Extrusion3 Prism(IReadOnlyList<Point2> profile, double elevation, double height, BimMetadata? bim)
        {
            var mapped = profile.Select(p=>P(p,elevation)).ToArray();
            double lo = m.Transform(new Point3(0,0,elevation)).Z;
            double hi = m.Transform(new Point3(0,0,elevation+height)).Z;
            var polygon = Array.AsReadOnly(mapped.Select(XY).ToArray());
            Positive(GeometryOps.PolygonArea(polygon));
            return new Extrusion3(id,polygon,Math.Min(lo,hi),Positive(Math.Abs(hi-lo)),bim);
        }
    }
}
