using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using Graph.Core;
using static Graph.Editor.Wpf.Ui;

namespace Graph.Editor.Wpf;

internal sealed class Projection : Surface
{
    private IReadOnlyList<Segment> segments = Array.Empty<Segment>();
    private IReadOnlyList<Circle2> circles = Array.Empty<Circle2>();
    private IReadOnlyList<Arc2> arcs = Array.Empty<Arc2>();
    private IReadOnlyList<Polyline2> polylines = Array.Empty<Polyline2>();
    private string? selection;

    public Projection() { ClipToBounds = true; }

    public void Show(GraphResult? result, string? selected)
    {
        segments = result?.Lines ?? Array.Empty<Segment>();
        circles = result?.Circles ?? Array.Empty<Circle2>();
        arcs = result?.Arcs ?? Array.Empty<Arc2>();
        polylines = result?.Polylines ?? Array.Empty<Polyline2>();
        selection = selected;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 100 || h < 90) return;
        dc.DrawRectangle(Board, null, new Rect(RenderSize));
        var grid = new Pen(Panel, 1);
        for (double i = .5; i < w; i += 16) dc.DrawLine(grid, new Point(i, 0), new Point(i, h));
        for (double i = .5; i < h; i += 16) dc.DrawLine(grid, new Point(0, i), new Point(w, i));

        if (segments.Count == 0 && circles.Count == 0 && arcs.Count == 0 && polylines.Count == 0)
        {
            Caption(dc, "Нет геометрии", 0, h / 2, 13, Muted, w, align: TextAlignment.Center);
            return;
        }

        double x1 = double.PositiveInfinity, x2 = double.NegativeInfinity;
        double y1 = double.PositiveInfinity, y2 = double.NegativeInfinity;
        void Include(double x, double y)
        {
            if (x < x1) x1 = x;
            if (x > x2) x2 = x;
            if (y < y1) y1 = y;
            if (y > y2) y2 = y;
        }
        var dotPts = new List<Point2>();
        foreach (var s in segments) { Include(s.Start.X, s.Start.Y); Include(s.End.X, s.End.Y); dotPts.Add(s.Start); dotPts.Add(s.End); }
        foreach (var c in circles) { Include(c.Center.X - c.Radius, c.Center.Y - c.Radius); Include(c.Center.X + c.Radius, c.Center.Y + c.Radius); }
        foreach (var a in arcs) foreach (var pt in GeometryOps.ArcExtents(a)) Include(pt.X, pt.Y);
        foreach (var p in polylines) foreach (var pt in p.Points) { Include(pt.X, pt.Y); dotPts.Add(pt); }

        double cx = x1 / 2 + x2 / 2, cy = y1 / 2 + y2 / 2;
        double dx = Math.Max(cx - x1, x2 - cx), dy = Math.Max(cy - y1, y2 - cy);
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
            dc.DrawLine(new Pen(stroke, 2.2), Map(segment.Start), Map(segment.End));
        }
        foreach (var c in circles)
        {
            var stroke = selection == c.Id ? Gold : Blue;
            dc.DrawEllipse(null, new Pen(stroke, 1.9), Map(c.Center), c.Radius * pxScale, c.Radius * pxScale);
        }
        foreach (var pl in polylines)
        {
            var stroke = selection == pl.Id ? Gold : Green;
            var geom = new StreamGeometry();
            using (var g = geom.Open())
            {
                g.BeginFigure(Map(pl.Points[0]), false, pl.Closed);
                for (int i = 1; i < pl.Points.Count; i++)
                    g.LineTo(Map(pl.Points[i]), true, false);
            }
            dc.DrawGeometry(null, new Pen(stroke, 2.0), geom);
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
        if (dotPts.Count <= 40)
            foreach (var p in dotPts.Distinct()) dc.DrawEllipse(Board, new Pen(Green, 1.7), Map(p), 3.7, 3.7);

        var dim = new Pen(Muted, .85);
        var pa = Map(new Point2(x1, y1));
        var pb = Map(new Point2(x2, y2));
        if (pb.X - pa.X > 4 && double.IsFinite(x2 - x1))
        {
            double y = pa.Y + 16;
            dc.DrawLine(dim, new Point(pa.X, y), new Point(pb.X, y));
            foreach (double x in new[] { pa.X, pb.X })
                dc.DrawLine(dim, new Point(x, y + 4), new Point(x, y - 5));
            Caption(dc, Number(x2 - x1), (pa.X + pb.X) / 2 - 48, y + 13, 12, Muted, 96, mono: true, align: TextAlignment.Center);
        }
        if (pa.Y - pb.Y > 4 && double.IsFinite(y2 - y1))
        {
            double x = pb.X + 15;
            dc.DrawLine(dim, new Point(x, pa.Y), new Point(x, pb.Y));
            foreach (double y in new[] { pa.Y, pb.Y })
                dc.DrawLine(dim, new Point(x + 4, y), new Point(x - 5, y));
            dc.PushTransform(new RotateTransform(-90, x + 13, (pa.Y + pb.Y) / 2));
            Caption(dc, Number(y2 - y1), x + 13 - 48, (pa.Y + pb.Y) / 2, 12, Muted, 96, mono: true, align: TextAlignment.Center);
            dc.Pop();
        }
    }
}
