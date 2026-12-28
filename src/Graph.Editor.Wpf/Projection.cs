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
    private string? selection;

    public Projection() { ClipToBounds = true; }

    public void Show(GraphResult? result, string? selected)
    {
        segments = result?.Lines ?? Array.Empty<Segment>();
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
        if (segments.Count == 0)
        {
            Caption(dc, "Нет геометрии", 0, h / 2, 13, Muted, w, align: TextAlignment.Center);
            return;
        }

        var pts = segments.SelectMany(s => new[] { s.Start, s.End }).Distinct().ToArray();
        double x1 = pts.Min(p => p.X), x2 = pts.Max(p => p.X);
        double y1 = pts.Min(p => p.Y), y2 = pts.Max(p => p.Y);
        double cx = x1 / 2 + x2 / 2, cy = y1 / 2 + y2 / 2;
        double dx = Math.Max(cx - x1, x2 - cx), dy = Math.Max(cy - y1, y2 - cy);
        double extent = Math.Max(dx, dy);
        double scale = Math.Min((w - 64) / 2 / (dx / extent), (h - 66) / 2 / (dy / extent));
        Point Map(Point2 p) => new(w / 2 - 8 + (p.X - cx) / extent * scale,
            h / 2 - 8 - (p.Y - cy) / extent * scale);
        foreach (var segment in segments)
        {
            var stroke = selection == segment.Id ? Gold : Green;
            dc.DrawLine(new Pen(stroke, 2.2), Map(segment.Start), Map(segment.End));
        }
        foreach (var p in pts) dc.DrawEllipse(Board, new Pen(Green, 1.7), Map(p), 3.7, 3.7);

        var dim = new Pen(Muted, .85);
        var a = Map(new Point2(x1, y1));
        var b = Map(new Point2(x2, y2));
        if (b.X - a.X > 4 && double.IsFinite(x2 - x1))
        {
            double y = a.Y + 16;
            dc.DrawLine(dim, new Point(a.X, y), new Point(b.X, y));
            foreach (double x in new[] { a.X, b.X })
                dc.DrawLine(dim, new Point(x, y + 4), new Point(x, y - 5));
            Caption(dc, Number(x2 - x1), (a.X + b.X) / 2 - 48, y + 13, 12, Muted, 96, mono: true, align: TextAlignment.Center);
        }
        if (a.Y - b.Y > 4 && double.IsFinite(y2 - y1))
        {
            double x = b.X + 15;
            dc.DrawLine(dim, new Point(x, a.Y), new Point(x, b.Y));
            foreach (double y in new[] { a.Y, b.Y })
                dc.DrawLine(dim, new Point(x + 4, y), new Point(x - 5, y));
            dc.PushTransform(new RotateTransform(-90, x + 13, (a.Y + b.Y) / 2));
            Caption(dc, Number(y2 - y1), x + 13 - 48, (a.Y + b.Y) / 2, 12, Muted, 96, mono: true, align: TextAlignment.Center);
            dc.Pop();
        }
    }
}
