using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Input;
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
    private IReadOnlyList<Spline2> splines = Array.Empty<Spline2>();
    private IReadOnlyList<Arc3> arcs3 = Array.Empty<Arc3>();
    private IReadOnlyList<SolidOp3> solids3 = Array.Empty<SolidOp3>();
    private IReadOnlyList<TextNote2> texts = Array.Empty<TextNote2>();
    private IReadOnlyList<Dimension2> dimensions = Array.Empty<Dimension2>();
    private IReadOnlyList<Hatch2> hatches = Array.Empty<Hatch2>();
    private IReadOnlyList<BlockInsert2> blocks = Array.Empty<BlockInsert2>();
    private string? selection;
    private int unmaterializedRecipes;
    private IReadOnlySet<string> nodeIds = new HashSet<string>(StringComparer.Ordinal);
    private ProjectionMode mode = ProjectionMode.Auto;
    private double yawDeg = 45.0;
    private double pitchDeg = 35.264;
    private double zoomFactor = 1.0;
    private Vector panOffset;
    private bool isPerspective;
    private bool isolateSelected;
    private Point dragStart;
    private double dragStartYaw, dragStartPitch;
    private Vector dragStartPan;
    private bool orbiting, panning;

    public Projection()
    {
        ClipToBounds = true;
        Cursor = Cursors.Hand;
    }

    public ProjectionMode Mode
    {
        get => mode;
        set { mode = value; InvalidateVisual(); }
    }

    public double YawDeg
    {
        get => yawDeg;
        set { yawDeg = value; InvalidateVisual(); }
    }

    public double PitchDeg
    {
        get => pitchDeg;
        set { pitchDeg = Math.Clamp(value, -85.0, 85.0); InvalidateVisual(); }
    }

    public double ZoomFactor
    {
        get => zoomFactor;
        set { zoomFactor = Math.Clamp(value, 0.2, 8.0); InvalidateVisual(); }
    }

    public bool IsPerspective
    {
        get => isPerspective;
        set { isPerspective = value; InvalidateVisual(); }
    }

    public bool IsolateSelected
    {
        get => isolateSelected;
        set { isolateSelected = value; InvalidateVisual(); }
    }

    public void Orbit(double deltaYawDeg, double deltaPitchDeg)
    {
        mode = ProjectionMode.Iso;
        yawDeg += deltaYawDeg;
        pitchDeg = Math.Clamp(pitchDeg + deltaPitchDeg, -85.0, 85.0);
        InvalidateVisual();
    }

    public void ResetCamera()
    {
        yawDeg = 45.0;
        pitchDeg = 35.264;
        zoomFactor = 1.0;
        panOffset = new Vector();
        InvalidateVisual();
    }

    public bool Has3D => lines3.Count > 0 || polylines3.Count > 0 || boxes3.Count > 0 || extrusions3.Count > 0
        || arcs3.Count > 0 || solids3.Count > 0;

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
        splines = result?.Splines ?? Array.Empty<Spline2>();
        arcs3 = result?.Arcs3D ?? Array.Empty<Arc3>();
        solids3 = result?.Solids3D ?? Array.Empty<SolidOp3>();
        texts = result?.Texts ?? Array.Empty<TextNote2>();
        dimensions = result?.Dimensions ?? Array.Empty<Dimension2>();
        hatches = result?.Hatches ?? Array.Empty<Hatch2>();
        blocks = result?.Blocks ?? Array.Empty<BlockInsert2>();
        selection = selected;
        unmaterializedRecipes = (result?.GeometryRecipes.Count ?? 0) + (result?.GeometryMeshes.Count ?? 0);
        nodeIds = new HashSet<string>(result?.Nodes.Select(n => n.Id) ?? Array.Empty<string>(), StringComparer.Ordinal);
        InvalidateVisual();
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && e.ClickCount == 2)
        {
            ResetCamera();
            e.Handled = true;
            return;
        }
        dragStart = e.GetPosition(this);
        if (e.ChangedButton == MouseButton.Left)
        {
            orbiting = true;
            dragStartYaw = yawDeg;
            dragStartPitch = pitchDeg;
            mode = ProjectionMode.Iso;
            CaptureMouse();
            e.Handled = true;
        }
        else if (e.ChangedButton is MouseButton.Right or MouseButton.Middle)
        {
            panning = true;
            dragStartPan = panOffset;
            CaptureMouse();
            e.Handled = true;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (!IsMouseCaptured) return;
        Vector delta = e.GetPosition(this) - dragStart;
        if (orbiting)
        {
            yawDeg = dragStartYaw + delta.X * 0.6;
            pitchDeg = Math.Clamp(dragStartPitch + delta.Y * 0.5, -85.0, 85.0);
            InvalidateVisual();
        }
        else if (panning)
        {
            panOffset = dragStartPan + delta;
            InvalidateVisual();
        }
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        if (!IsMouseCaptured) return;
        orbiting = panning = false;
        ReleaseMouseCapture();
        e.Handled = true;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        ZoomFactor = zoomFactor * Math.Pow(1.15, e.Delta / 120.0);
        e.Handled = true;
    }

    private bool MatchesSelection(string id, string? sel) =>
        sel != null && (id == sel || PreviewVisibility.Owner(id, nodeIds) == sel);

    private (double X, double Y, double Z) Rotate3(Point3 p, ProjectionMode active)
    {
        if (active == ProjectionMode.XZ) return (p.X, p.Z, p.Y);
        if (active == ProjectionMode.XY) return (p.X, p.Y, p.Z);
        double yr = yawDeg * Math.PI / 180.0;
        double pr = pitchDeg * Math.PI / 180.0;
        double cy = Math.Cos(yr), sy = Math.Sin(yr);
        double cp = Math.Cos(pr), sp = Math.Sin(pr);
        double rx = p.X * cy - p.Y * sy;
        double ry = p.X * sy + p.Y * cy;
        double yCam = ry * sp + p.Z * cp;
        double zCam = ry * cp - p.Z * sp;
        return (rx, yCam, zCam);
    }

    private Point2 Project3(Point3 p, ProjectionMode active, Point3 center, double perspDist)
    {
        var rel = new Point3(p.X - center.X, p.Y - center.Y, p.Z - center.Z);
        var (rx, ry, rz) = Rotate3(rel, active);
        if (isPerspective && active == ProjectionMode.Iso && perspDist > 1e-6)
        {
            double denom = Math.Max(perspDist * 0.2, perspDist - rz);
            double factor = perspDist / denom;
            return new Point2(rx * factor, ry * factor);
        }
        return new Point2(rx, ry);
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 100 || h < 90) return;
        dc.DrawRectangle(Board, null, new Rect(RenderSize));
        var grid = new Pen(Panel, 1);
        for (double i = .5; i < w; i += 16) dc.DrawLine(grid, new Point(i, 0), new Point(i, h));
        for (double i = .5; i < h; i += 16) dc.DrawLine(grid, new Point(0, i), new Point(w, i));

        bool filter = isolateSelected && selection != null;
        var visSegs = filter ? segments.Where(s => MatchesSelection(s.Id, selection)).ToArray() : segments;
        var visCircles = filter ? circles.Where(c => MatchesSelection(c.Id, selection)).ToArray() : circles;
        var visArcs = filter ? arcs.Where(a => MatchesSelection(a.Id, selection)).ToArray() : arcs;
        var visPolys = filter ? polylines.Where(p => MatchesSelection(p.Id, selection)).ToArray() : polylines;
        var visLines3 = filter ? lines3.Where(l => MatchesSelection(l.Id, selection)).ToArray() : lines3;
        var visPolys3 = filter ? polylines3.Where(p => MatchesSelection(p.Id, selection)).ToArray() : polylines3;
        var visBoxes3 = filter ? boxes3.Where(b => MatchesSelection(b.Id, selection)).ToArray() : boxes3;
        var visExts3 = filter ? extrusions3.Where(e => MatchesSelection(e.Id, selection)).ToArray() : extrusions3;

        var visSplines = filter ? splines.Where(x => MatchesSelection(x.Id, selection)).ToArray() : splines;
        var visArcs3 = filter ? arcs3.Where(x => MatchesSelection(x.Id, selection)).ToArray() : arcs3;
        var visSolids3 = filter ? solids3.Where(x => MatchesSelection(x.Id, selection)).ToArray() : solids3;
        var visTexts = filter ? texts.Where(x => MatchesSelection(x.Id, selection)).ToArray() : texts;
        var visDimensions = filter ? dimensions.Where(x => MatchesSelection(x.Id, selection)).ToArray() : dimensions;
        var visHatches = filter ? hatches.Where(x => MatchesSelection(x.Id, selection)).ToArray() : hatches;
        var visBlocks = filter ? blocks.Where(x => MatchesSelection(x.Id, selection)).ToArray() : blocks;
        bool has2d = visSegs.Count > 0 || visCircles.Count > 0 || visArcs.Count > 0 || visPolys.Count > 0
            || visSplines.Count > 0 || visTexts.Count > 0 || visDimensions.Count > 0 || visHatches.Count > 0 || visBlocks.Count > 0;
        bool has3d = visLines3.Count > 0 || visPolys3.Count > 0 || visBoxes3.Count > 0 || visExts3.Count > 0
            || visArcs3.Count > 0 || visSolids3.Count > 0;
        if (!has2d && !has3d)
        {
            Caption(dc, unmaterializedRecipes > 0 ? "B-Rep / Mesh: переключите на «Тени»" : filter ? "У выбранного узла нет геометрии" : "Нет геометрии", 0, h / 2, 13, Muted, w, align: TextAlignment.Center);
            return;
        }

        var active = mode == ProjectionMode.Auto ? (has3d ? ProjectionMode.Iso : ProjectionMode.XY) : mode;
        var edges3 = new List<(string Id, Point3 A, Point3 B, Brush Stroke)>();
        var boundsIds = new HashSet<string>(visSolids3.Select(s => s.Id), StringComparer.Ordinal);
        foreach (var l3 in visLines3)
            edges3.Add((l3.Id, l3.Start, l3.End, MatchesSelection(l3.Id, selection) ? Gold : Green));
        foreach (var p3 in visPolys3)
        {
            var st = MatchesSelection(p3.Id, selection) ? Gold : Green;
            for (int i = 1; i < p3.Points.Count; i++) edges3.Add((p3.Id, p3.Points[i - 1], p3.Points[i], st));
            if (p3.Closed && p3.Points.Count > 2) edges3.Add((p3.Id, p3.Points[^1], p3.Points[0], st));
        }
        foreach (var b in visBoxes3)
        {
            var st = MatchesSelection(b.Id, selection) ? Gold : Blue;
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
        foreach (var e in visExts3)
        {
            var st = MatchesSelection(e.Id, selection) ? Gold : Purple;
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
        foreach (var a3 in visArcs3)
        {
            var st = MatchesSelection(a3.Id, selection) ? Gold : Purple;
            var pts = a3.SamplePoints(20);
            for (int i = 1; i < pts.Count; i++) edges3.Add((a3.Id, pts[i - 1], pts[i], st));
        }
        foreach (var so in visSolids3)
        {
            var st = MatchesSelection(so.Id, selection) ? Gold : Muted;
            double x0 = so.BoundsMin.X, y0 = so.BoundsMin.Y, z0 = so.BoundsMin.Z;
            double x1 = so.BoundsMax.X, y1 = so.BoundsMax.Y, z1 = so.BoundsMax.Z;
            var c = new[]
            {
                new Point3(x0, y0, z0), new Point3(x1, y0, z0), new Point3(x1, y1, z0), new Point3(x0, y1, z0),
                new Point3(x0, y0, z1), new Point3(x1, y0, z1), new Point3(x1, y1, z1), new Point3(x0, y1, z1)
            };
            foreach (var (u, v) in new[] { (0,1),(1,2),(2,3),(3,0),(4,5),(5,6),(6,7),(7,4),(0,4),(1,5),(2,6),(3,7) })
                edges3.Add((so.Id, c[u], c[v], st));
        }

        // Compute 3D centroid for clean orbiting and perspective distance.
        double mnx = double.PositiveInfinity, mxx = double.NegativeInfinity;
        double mny = double.PositiveInfinity, mxy = double.NegativeInfinity;
        double mnz = double.PositiveInfinity, mxz = double.NegativeInfinity;
        void Inc3(double x, double y, double z)
        {
            if (x < mnx) mnx = x;
            if (x > mxx) mxx = x;
            if (y < mny) mny = y;
            if (y > mxy) mxy = y;
            if (z < mnz) mnz = z;
            if (z > mxz) mxz = z;
        }
        foreach (var s in visSegs) { Inc3(s.Start.X, s.Start.Y, 0); Inc3(s.End.X, s.End.Y, 0); }
        foreach (var c in visCircles) { Inc3(c.Center.X - c.Radius, c.Center.Y - c.Radius, 0); Inc3(c.Center.X + c.Radius, c.Center.Y + c.Radius, 0); }
        foreach (var a in visArcs) foreach (var pt in GeometryOps.ArcExtents(a)) Inc3(pt.X, pt.Y, 0);
        foreach (var p in visPolys) foreach (var pt in p.Points) Inc3(pt.X, pt.Y, 0);
        foreach (var sp in visSplines) foreach (var pt in sp.ControlPoints) Inc3(pt.X, pt.Y, 0);
        foreach (var tn in visTexts) Inc3(tn.Position.X, tn.Position.Y, 0);
        foreach (var dm in visDimensions) { Inc3(dm.Start.X, dm.Start.Y, 0); Inc3(dm.End.X, dm.End.Y, 0); }
        foreach (var ha in visHatches) foreach (var pt in ha.Boundary) Inc3(pt.X, pt.Y, 0);
        foreach (var bi in visBlocks) Inc3(bi.Position.X, bi.Position.Y, 0);
        foreach (var (_, a, b, _) in edges3) { Inc3(a.X, a.Y, a.Z); Inc3(b.X, b.Y, b.Z); }
        var center3 = new Point3((mnx + mxx) / 2, (mny + mxy) / 2, (mnz + mxz) / 2);
        double diag = Math.Sqrt(Math.Pow(mxx - mnx, 2) + Math.Pow(mxy - mny, 2) + Math.Pow(mxz - mnz, 2));
        double perspDist = Math.Max(1.0, diag * 2.2);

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
        foreach (var s in visSegs)
        {
            var a = Project3(new Point3(s.Start.X, s.Start.Y, 0), active, center3, perspDist);
            var b = Project3(new Point3(s.End.X, s.End.Y, 0), active, center3, perspDist);
            Include(a.X, a.Y); Include(b.X, b.Y);
            if (!has3d) { dotPts.Add(a); dotPts.Add(b); }
        }
        foreach (var c in visCircles)
        {
            var cMin = Project3(new Point3(c.Center.X - c.Radius, c.Center.Y - c.Radius, 0), active, center3, perspDist);
            var cMax = Project3(new Point3(c.Center.X + c.Radius, c.Center.Y + c.Radius, 0), active, center3, perspDist);
            Include(cMin.X, cMin.Y); Include(cMax.X, cMax.Y);
        }
        foreach (var a in visArcs)
        {
            foreach (var pt in GeometryOps.ArcExtents(a))
            {
                var pr = Project3(new Point3(pt.X, pt.Y, 0), active, center3, perspDist);
                Include(pr.X, pr.Y);
            }
        }
        foreach (var p in visPolys)
        {
            foreach (var pt in p.Points)
            {
                var pr = Project3(new Point3(pt.X, pt.Y, 0), active, center3, perspDist);
                Include(pr.X, pr.Y);
                if (!has3d) dotPts.Add(pr);
            }
        }
        foreach (var (_, a, b, _) in edges3)
        {
            var pa = Project3(a, active, center3, perspDist);
            var pb = Project3(b, active, center3, perspDist);
            Include(pa.X, pa.Y); Include(pb.X, pb.Y);
        }

        void IncludePoint2(Point2 point)
        {
            var pp = Project3(new Point3(point.X,point.Y,0),active,center3,perspDist);
            Include(pp.X,pp.Y);
        }
        foreach (var sp in visSplines) foreach (var pt in sp.SamplePoints(6)) IncludePoint2(pt);
        foreach (var tn in visTexts) IncludePoint2(tn.Position);
        foreach (var dm in visDimensions) { IncludePoint2(dm.Start); IncludePoint2(dm.End); }
        foreach (var ha in visHatches) foreach (var pt in ha.Boundary) IncludePoint2(pt);
        foreach (var bi in visBlocks) IncludePoint2(bi.Position);
        if (!double.IsFinite(x1b) || !double.IsFinite(x2b) || !double.IsFinite(y1b) || !double.IsFinite(y2b))
        {
            Caption(dc, "Предпросмотр вне числового диапазона", 0, h / 2, 12, Muted, w, align: TextAlignment.Center);
            return;
        }
        double cx = x1b / 2 + x2b / 2, cy = y1b / 2 + y2b / 2;
        double dx = Math.Max(cx - x1b, x2b - cx), dy = Math.Max(cy - y1b, y2b - cy);
        double extent = Math.Max(1e-9, Math.Max(dx, dy));
        double scale = Math.Min(
            dx > 1e-9 ? (w - 64) / 2 / (dx / extent) : (w - 64) / 2,
            dy > 1e-9 ? (h - 66) / 2 / (dy / extent) : (h - 66) / 2) * zoomFactor;
        double pxScale = scale / extent;
        Point Map(Point2 p) => new(w / 2 - 8 + panOffset.X + (p.X - cx) / extent * scale,
            h / 2 - 8 + panOffset.Y - (p.Y - cy) / extent * scale);

        foreach (var segment in visSegs)
        {
            var stroke = MatchesSelection(segment.Id, selection) ? Gold : Green;
            var a = Project3(new Point3(segment.Start.X, segment.Start.Y, 0), active, center3, perspDist);
            var b = Project3(new Point3(segment.End.X, segment.End.Y, 0), active, center3, perspDist);
            dc.DrawLine(new Pen(stroke, 2.2), Map(a), Map(b));
        }
        if (active == ProjectionMode.XY)
        {
            foreach (var c in visCircles)
            {
                var stroke = MatchesSelection(c.Id, selection) ? Gold : Blue;
                var cc = Project3(new Point3(c.Center.X, c.Center.Y, 0), active, center3, perspDist);
                dc.DrawEllipse(null, new Pen(stroke, 1.9), Map(cc), c.Radius * pxScale, c.Radius * pxScale);
            }
            foreach (var a in visArcs)
            {
                var pen = new Pen(MatchesSelection(a.Id, selection) ? Gold : Purple, 2.0);
                double sweep = a.EndAngleDeg - a.StartAngleDeg;
                double r = a.Radius * pxScale;
                if (Math.Abs(sweep) >= 360)
                {
                    var cc = Project3(new Point3(a.Center.X, a.Center.Y, 0), active, center3, perspDist);
                    dc.DrawEllipse(null, pen, Map(cc), r, r);
                    continue;
                }
                var geom = new StreamGeometry();
                using (var g = geom.Open())
                {
                    var pStart = Project3(new Point3(GeometryOps.ArcPoint(a, a.StartAngleDeg).X, GeometryOps.ArcPoint(a, a.StartAngleDeg).Y, 0), active, center3, perspDist);
                    var pEnd = Project3(new Point3(GeometryOps.ArcPoint(a, a.EndAngleDeg).X, GeometryOps.ArcPoint(a, a.EndAngleDeg).Y, 0), active, center3, perspDist);
                    g.BeginFigure(Map(pStart), false, false);
                    g.ArcTo(Map(pEnd), new Size(r, r), 0,
                        Math.Abs(sweep) > 180, sweep > 0 ? SweepDirection.Counterclockwise : SweepDirection.Clockwise,
                        true, false);
                }
                dc.DrawGeometry(null, pen, geom);
            }
        }
        foreach (var pl in visPolys)
        {
            var stroke = MatchesSelection(pl.Id, selection) ? Gold : Green;
            var geom = new StreamGeometry();
            using (var g = geom.Open())
            {
                g.BeginFigure(Map(Project3(new Point3(pl.Points[0].X, pl.Points[0].Y, 0), active, center3, perspDist)), false, pl.Closed);
                for (int i = 1; i < pl.Points.Count; i++)
                    g.LineTo(Map(Project3(new Point3(pl.Points[i].X, pl.Points[i].Y, 0), active, center3, perspDist)), true, false);
            }
            dc.DrawGeometry(null, new Pen(stroke, 2.0), geom);
        }
        foreach (var (id, a, b, stroke) in edges3)
        {
            var pen = new Pen(stroke, 1.4);
            if (boundsIds.Contains(id)) pen.DashStyle = DashStyles.Dash;
            dc.DrawLine(pen, Map(Project3(a, active, center3, perspDist)), Map(Project3(b, active, center3, perspDist)));
        }

        foreach (var sp in visSplines)
        {
            var pts = sp.SamplePoints(6);
            if (pts.Count < 2) continue;
            var geom = new StreamGeometry();
            using (var g = geom.Open())
            {
                g.BeginFigure(Map(Project3(new Point3(pts[0].X, pts[0].Y, 0), active, center3, perspDist)), false, false);
                for (int i = 1; i < pts.Count; i++)
                    g.LineTo(Map(Project3(new Point3(pts[i].X, pts[i].Y, 0), active, center3, perspDist)), true, false);
            }
            dc.DrawGeometry(null, new Pen(MatchesSelection(sp.Id, selection) ? Gold : Blue, 1.8), geom);
        }
        foreach (var ha in visHatches)
        {
            if (ha.Boundary.Count < 3) continue;
            var geom = new StreamGeometry();
            using (var g = geom.Open())
            {
                g.BeginFigure(Map(Project3(new Point3(ha.Boundary[0].X, ha.Boundary[0].Y, 0), active, center3, perspDist)), true, true);
                for (int i = 1; i < ha.Boundary.Count; i++)
                    g.LineTo(Map(Project3(new Point3(ha.Boundary[i].X, ha.Boundary[i].Y, 0), active, center3, perspDist)), true, false);
            }
            dc.DrawGeometry(new SolidColorBrush(Color.FromArgb(40, 193, 157, 255)),
                new Pen(MatchesSelection(ha.Id, selection) ? Gold : Purple, 1.2), geom);
        }
        foreach (var dm in visDimensions)
        {
            var pa = Map(Project3(new Point3(dm.Start.X, dm.Start.Y, 0), active, center3, perspDist));
            var pb = Map(Project3(new Point3(dm.End.X, dm.End.Y, 0), active, center3, perspDist));
            dc.DrawLine(new Pen(Muted, 1.0), pa, pb);
            Caption(dc, dm.TextOverride ?? Number(dm.MeasuredLength), (pa.X + pb.X) / 2 - 36, (pa.Y + pb.Y) / 2 - 10, 9.5, Muted, 72, mono: true, align: TextAlignment.Center);
        }
        foreach (var tn in visTexts)
        {
            var pt = Map(Project3(new Point3(tn.Position.X, tn.Position.Y, 0), active, center3, perspDist));
            Caption(dc, tn.Content, pt.X, pt.Y, 10.5, Text, 120, mono: false);
        }
        foreach (var bi in visBlocks)
        {
            var pt = Map(Project3(new Point3(bi.Position.X, bi.Position.Y, 0), active, center3, perspDist));
            dc.DrawEllipse(null, new Pen(Gold, 1.5), pt, 5, 5);
            Caption(dc, bi.BlockName, pt.X + 7, pt.Y, 9.5, Gold, 80, mono: true);
        }

        if (!has3d && dotPts.Count <= 40)
            foreach (var p in dotPts.Distinct()) dc.DrawEllipse(Board, new Pen(Green, 1.7), Map(p), 3.7, 3.7);

        if (has3d || active == ProjectionMode.Iso)
        {
            string modeLabel = active switch
            {
                ProjectionMode.XZ => "XZ",
                ProjectionMode.Iso => isPerspective ? "3D PERSP" : "3D ORTHO",
                _ => "XY"
            };
            if (filter) modeLabel += " · ИЗОЛ";
            if (visSolids3.Count > 0) modeLabel += " · AABB (границы)";
            if (unmaterializedRecipes > 0) modeLabel += " · B-Rep/Mesh: " + unmaterializedRecipes;
            Caption(dc, modeLabel, 8, 13, 10, Muted, Math.Max(40, w - 16), bold: true, mono: true);

            // Compact XYZ axis gizmo in bottom-right corner.
            var origin = new Point(w - 28, h - 26);
            void DrawAxis(Point3 dir, Brush brush, string name)
            {
                var r = Rotate3(dir, active);
                var tip = new Point(origin.X + r.X * 16, origin.Y - r.Y * 16);
                dc.DrawLine(new Pen(brush, 1.5), origin, tip);
                Caption(dc, name, tip.X - 4, tip.Y - 6, 8.5, brush, 14, bold: true, mono: true);
            }
            DrawAxis(new Point3(1, 0, 0), Red, "X");
            DrawAxis(new Point3(0, 1, 0), Green, "Y");
            DrawAxis(new Point3(0, 0, 1), Blue, "Z");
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
