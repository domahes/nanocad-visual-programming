using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using Graph.Core;
using static Graph.Editor.Wpf.Ui;

namespace Graph.Editor.Wpf;

internal enum ProjectionMode { Auto, XY, XZ, Iso }

internal sealed class Projection : Surface
{
    private IReadOnlyList<Segment> segments = Array.Empty<Segment>();
    private IReadOnlyList<Circle2> circles = Array.Empty<Circle2>();
    private IReadOnlyList<Arc2> arcs = Array.Empty<Arc2>();
    private IReadOnlyList<Polyline2> polylines = Array.Empty<Polyline2>();
    private IReadOnlyList<Segment3> lines3 = Array.Empty<Segment3>();
    private IReadOnlyList<Polyline3> polylines3 = Array.Empty<Polyline3>();
    private IReadOnlyList<Box3> boxes3 = Array.Empty<Box3>();
    private IReadOnlyList<Extrusion3> extrusions3 = Array.Empty<Extrusion3>();
    private string? selection;
    private ProjectionMode mode = ProjectionMode.Auto;

    public Projection() { ClipToBounds = true; }

    public ProjectionMode Mode
    {
        get => mode;
        set { mode = value; InvalidateVisual(); }
    }

    public bool Has3D => lines3.Count > 0 || polylines3.Count > 0 || boxes3.Count > 0 || extrusions3.Count > 0;

    public void Show(GraphResult? result, string? selected)
    {
        segments = result?.Lines ?? Array.Empty<Segment>();
        circles = result?.Circles ?? Array.Empty<Circle2>();
        arcs = result?.Arcs ?? Array.Empty<Arc2>();
        polylines = result?.Polylines ?? Array.Empty<Polyline2>();
        lines3 = result?.Lines3D ?? Array.Empty<Segment3>();
        polylines3 = result?.Polylines3D ?? Array.Empty<Polyline3>();
        boxes3 = result?.Boxes3D ?? Array.Empty<Box3>();
        extrusions3 = result?.Extrusions3D ?? Array.Empty<Extrusion3>();
        selection = selected;
        InvalidateVisual();
    }

    private Point2 Project3(Point3 p, ProjectionMode active) => active switch
    {
        ProjectionMode.XZ => new Point2(p.X, p.Z),
        ProjectionMode.Iso => new Point2((p.X - p.Y) * 0.8660254, (p.X + p.Y) * 0.5 + p.Z),
        _ => new Point2(p.X, p.Y)
    };

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 100 || h < 90) return;
        dc.DrawRectangle(Board, null, new Rect(RenderSize));
        var grid = new Pen(Panel, 1);
        for (double i = .5; i < w; i += 16) dc.DrawLine(grid, new Point(i, 0), new Point(i, h));
        for (double i = .5; i < h; i += 16) dc.DrawLine(grid, new Point(0, i), new Point(w, i));

        bool has2d = segments.Count > 0 || circles.Count > 0 || arcs.Count > 0 || polylines.Count > 0;
        if (!has2d && !Has3D)
        {
            Caption(dc, "Нет геометрии", 0, h / 2, 13, Muted, w, align: TextAlignment.Center);
            return;
        }

        var active = mode == ProjectionMode.Auto ? (Has3D ? ProjectionMode.Iso : ProjectionMode.XY) : mode;
        var edges3 = new List<(string Id, Point3 A, Point3 B, Brush Stroke)>();
        foreach (var l3 in lines3)
            edges3.Add((l3.Id, l3.Start, l3.End, selection == l3.Id ? Gold : Green));
        foreach (var p3 in polylines3)
        {
            var st = selection == p3.Id ? Gold : Green;
            for (int i = 1; i < p3.Points.Count; i++) edges3.Add((p3.Id, p3.Points[i - 1], p3.Points[i], st));
            if (p3.Closed && p3.Points.Count > 2) edges3.Add((p3.Id, p3.Points[^1], p3.Points[0], st));
        }
        foreach (var b in boxes3)
        {
            var st = selection == b.Id ? Gold : Blue;
            double x0 = b.Origin.X, y0 = b.Origin.Y, z0 = b.Origin.Z;
            double x1 = x0 + b.Width, y1 = y0 + b.Depth, z1 = z0 + b.Height;
            var c = new[]
            {
                new Point3(x0, y0, z0), new Point3(x1, y0, z0), new Point3(x1, y1, z0), new Point3(x0, y1, z0),
                new Point3(x0, y0, z1), new Point3(x1, y0, z1), new Point3(x1, y1, z1), new Point3(x0, y1, z1)
            };
            foreach (var (u, v) in new[] { (0,1),(1,2),(2,3),(3,0),(4,5),(5,6),(6,7),(7,4),(0,4),(1,5),(2,6),(3,7) })
                edges3.Add((b.Id, c[u], c[v], st));
        }
        foreach (var e in extrusions3)
        {
            var st = selection == e.Id ? Gold : Purple;
            int n = e.Profile.Count;
            for (int i = 0; i < n; i++)
            {
                var p0 = e.Profile[i];
                var p1 = e.Profile[(i + 1) % n];
                edges3.Add((e.Id, new Point3(p0.X, p0.Y, e.Elevation), new Point3(p1.X, p1.Y, e.Elevation), st));
                edges3.Add((e.Id, new Point3(p0.X, p0.Y, e.Elevation + e.Height), new Point3(p1.X, p1.Y, e.Elevation + e.Height), st));
                edges3.Add((e.Id, new Point3(p0.X, p0.Y, e.Elevation), new Point3(p0.X, p0.Y, e.Elevation + e.Height), st));
            }
        }

        double x1b = double.PositiveInfinity, x2b = double.NegativeInfinity;
        double y1b = double.PositiveInfinity, y2b = double.NegativeInfinity;
        void Include(double x, double y)
        {
            if (x < x1b) x1b = x;
            if (x > x2b) x2b = x;
            if (y < y1b) y1b = y;
            if (y > y2b) y2b = y;
        }
        var dotPts = new List<Point2>();
        foreach (var s in segments)
        {
            var a = Project3(new Point3(s.Start.X, s.Start.Y, 0), active);
            var b = Project3(new Point3(s.End.X, s.End.Y, 0), active);
            Include(a.X, a.Y); Include(b.X, b.Y);
            if (!Has3D) { dotPts.Add(s.Start); dotPts.Add(s.End); }
        }
        foreach (var c in circles)
        {
            Include(c.Center.X - c.Radius, c.Center.Y - c.Radius);
            Include(c.Center.X + c.Radius, c.Center.Y + c.Radius);
        }
        foreach (var a in arcs) foreach (var pt in GeometryOps.ArcExtents(a)) Include(pt.X, pt.Y);
        foreach (var p in polylines)
        {
            foreach (var pt in p.Points)
            {
                var pr = Project3(new Point3(pt.X, pt.Y, 0), active);
                Include(pr.X, pr.Y);
                if (!Has3D) dotPts.Add(pt);
            }
        }
        foreach (var (_, a, b, _) in edges3)
        {
            var pa = Project3(a, active);
            var pb = Project3(b, active);
            Include(pa.X, pa.Y); Include(pb.X, pb.Y);
        }

        double cx = x1b / 2 + x2b / 2, cy = y1b / 2 + y2b / 2;
        double dx = Math.Max(cx - x1b, x2b - cx), dy = Math.Max(cy - y1b, y2b - cy);
        double extent = Math.Max(1e-9, Math.Max(dx, dy));
        double scale = Math.Min(
            dx > 1e-9 ? (w - 64) / 2 / (dx / extent) : (w - 64) / 2,
            dy > 1e-9 ? (h - 66) / 2 / (dy / extent) : (h - 66) / 2);
        double pxScale = scale / extent;
        Point Map(Point2 p) => new(w / 2 - 8 + (p.X - cx) / extent * scale,
            h / 2 - 8 - (p.Y - cy) / extent * scale);

        foreach (var segment in segments)
        {
            var stroke = selection == segment.Id ? Gold : Green;
            var a = Project3(new Point3(segment.Start.X, segment.Start.Y, 0), active);
            var b = Project3(new Point3(segment.End.X, segment.End.Y, 0), active);
            dc.DrawLine(new Pen(stroke, 2.2), Map(a), Map(b));
        }
        if (active == ProjectionMode.XY)
        {
            foreach (var c in circles)
            {
                var stroke = selection == c.Id ? Gold : Blue;
                dc.DrawEllipse(null, new Pen(stroke, 1.9), Map(c.Center), c.Radius * pxScale, c.Radius * pxScale);
            }
            foreach (var a in arcs)
            {
                var pen = new Pen(selection == a.Id ? Gold : Purple, 2.0);
                double sweep = a.EndAngleDeg - a.StartAngleDeg;
                double r = a.Radius * pxScale;
                if (Math.Abs(sweep) >= 360)
                {
                    dc.DrawEllipse(null, pen, Map(a.Center), r, r);
                    continue;
                }
                var geom = new StreamGeometry();
                using (var g = geom.Open())
                {
                    g.BeginFigure(Map(GeometryOps.ArcPoint(a, a.StartAngleDeg)), false, false);
                    g.ArcTo(Map(GeometryOps.ArcPoint(a, a.EndAngleDeg)), new Size(r, r), 0,
                        Math.Abs(sweep) > 180, sweep > 0 ? SweepDirection.Counterclockwise : SweepDirection.Clockwise,
                        true, false);
                }
                dc.DrawGeometry(null, pen, geom);
            }
        }
        foreach (var pl in polylines)
        {
            var stroke = selection == pl.Id ? Gold : Green;
            var geom = new StreamGeometry();
            using (var g = geom.Open())
            {
                g.BeginFigure(Map(Project3(new Point3(pl.Points[0].X, pl.Points[0].Y, 0), active)), false, pl.Closed);
                for (int i = 1; i < pl.Points.Count; i++)
                    g.LineTo(Map(Project3(new Point3(pl.Points[i].X, pl.Points[i].Y, 0), active)), true, false);
            }
            dc.DrawGeometry(null, new Pen(stroke, 2.0), geom);
        }
        foreach (var (_, a, b, stroke) in edges3)
            dc.DrawLine(new Pen(stroke, 1.4), Map(Project3(a, active)), Map(Project3(b, active)));

        if (!Has3D && dotPts.Count <= 40)
            foreach (var p in dotPts.Distinct()) dc.DrawEllipse(Board, new Pen(Green, 1.7), Map(p), 3.7, 3.7);

        if (Has3D)
        {
            string modeLabel = active switch
            {
                ProjectionMode.XZ => "XZ",
                ProjectionMode.Iso => "ISO",
                _ => "XY"
            };
            Caption(dc, modeLabel, 8, 13, 10.5, Muted, 40, bold: true, mono: true);
        }
        else
        {
            var dim = new Pen(Muted, .85);
            var pa = Map(new Point2(x1b, y1b));
            var pb = Map(new Point2(x2b, y2b));
            if (pb.X - pa.X > 4 && double.IsFinite(x2b - x1b))
            {
                double y = pa.Y + 16;
                dc.DrawLine(dim, new Point(pa.X, y), new Point(pb.X, y));
                foreach (double x in new[] { pa.X, pb.X })
                    dc.DrawLine(dim, new Point(x, y + 4), new Point(x, y - 5));
                Caption(dc, Number(x2b - x1b), (pa.X + pb.X) / 2 - 48, y + 13, 12, Muted, 96, mono: true, align: TextAlignment.Center);
            }
            if (pa.Y - pb.Y > 4 && double.IsFinite(y2b - y1b))
            {
                double x = pb.X + 15;
                dc.DrawLine(dim, new Point(x, pa.Y), new Point(x, pb.Y));
                foreach (double y in new[] { pa.Y, pb.Y })
                    dc.DrawLine(dim, new Point(x + 4, y), new Point(x - 5, y));
                dc.PushTransform(new RotateTransform(-90, x + 13, (pa.Y + pb.Y) / 2));
                Caption(dc, Number(y2b - y1b), x + 13 - 48, (pa.Y + pb.Y) / 2, 12, Muted, 96, mono: true, align: TextAlignment.Center);
                dc.Pop();
            }
        }
    }
}
