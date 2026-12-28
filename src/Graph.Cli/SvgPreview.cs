using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security;
using System.Text;
using System.Xml;
using Graph.Core;

[assembly: InternalsVisibleTo("Graph.Cli.Tests")]

namespace Graph.Cli;

internal static class SvgPreview
{
    private const int CardWidth = 188, Column = 328;

    public static string Render(GraphResult result)
    {
        // Evaluation order is topological. A geometry node may feed more nodes.
        var ranks = new Dictionary<string, int>();
        foreach (var node in result.Nodes)
            ranks[node.Id] = node.Inputs.Values.Select(id => ranks[id] + 1).DefaultIfEmpty().Max();

        var columns = result.Nodes.GroupBy(n => ranks[n.Id]).OrderBy(g => g.Key).ToArray();
        int rows = columns.Select(g => g.Count()).DefaultIfEmpty().Max();
        int cardHeight = Math.Max(80, 16 + 24 * result.Nodes.Select(n => n.Inputs.Count).DefaultIfEmpty().Max());
        int rowHeight = cardHeight + 40;
        int PortY(int index, int count) => cardHeight * (index + 1) / (count + 1);
        var positions = new Dictionary<string, (int X, int Y)>();
        foreach (var group in columns)
        {
            int row = (rows - group.Count()) / 2;
            var ordered = group.Key > 0
                ? group.OrderBy(n => n.Inputs.Values.Average(id => positions[id].Y))
                : group.AsEnumerable();
            foreach (var node in ordered)
                positions[node.Id] = (28 + group.Key * Column, 76 + row++ * rowHeight);
        }

        int panel = Math.Max(1, columns.Length) * Column - 64;
        int width = panel + 348, height = Math.Max(320, 76 + rows * rowHeight);
        var svg = new StringBuilder();
        void Draw(FormattableString line) => svg.AppendLine(FormattableString.Invariant(line));
        Draw($"<svg xmlns='http://www.w3.org/2000/svg' width='{width}' height='{height}' viewBox='0 0 {width} {height}' font-family='Segoe UI, sans-serif' fill='#15324b'>");
        svg.AppendLine("<title>Граф и результат вычисления в плоскости XY</title>");
        svg.AppendLine("<defs><marker id='arrow' markerWidth='6' markerHeight='6' refX='6' refY='3' orient='auto'><path d='M0,0 L6,3 L0,6 Z' fill='#65849d'/></marker>");
        svg.AppendLine("<pattern id='grid' width='18' height='18' patternUnits='userSpaceOnUse'><path d='M0,18 V0 H18' stroke='#cee3df' fill='none'/></pattern></defs>");
        svg.AppendLine("<rect width='100%' height='100%' fill='#f3f7fb'/>");
        Draw($"<text x='28' y='42' font-size='22' font-weight='600'>Граф узлов</text>");
        Draw($"<text x='{panel}' y='42' font-size='22' font-weight='600'>{(result.Has3D ? "Изометрия 3D" : "Проекция XY")}</text>");

        foreach (var node in result.Nodes)
        {
            var (x, y) = positions[node.Id];
            int port = 0;
            foreach (string source in node.Inputs.Values)
            {
                var (sx, sy) = positions[source];
                int a = sx + CardWidth, b = sy + cardHeight / 2, target = y + PortY(port++, node.Inputs.Count);
                int lane = b;
                string bridge = "";
                if (positions.Values.Any(p => p.X > sx && p.X < x && p.Y == sy))
                {
                    // Give each source row its own horizontal channel.
                    lane = sy + rowHeight - 20;
                    bridge = $"C{a + 36},{b} {a + 12},{lane} {a + 48},{lane} H{x - 132}";
                }
                else if (x - sx > Column)
                    bridge = $"H{x - 132}";
                Draw($"<path d='M{a},{b} {bridge} C{x - 94},{lane} {x - 132},{target} {x - 98},{target} H{x - 3}' stroke='#65849d' stroke-width='1.6' fill='none' marker-end='url(#arrow)'/>");
            }
        }

        var outputs = result.Outputs.ToHashSet();
        var sources = result.Nodes.SelectMany(n => n.Inputs.Values).ToHashSet();
        foreach (var node in result.Nodes)
        {
            var (x, y) = positions[node.Id];
            string color = outputs.Contains(node.Id) ? "#007865" : "#3564ac";
            string id = SecurityElement.Escape(node.Id)!;
            string value = Escape(node.Label);
            Draw($"<g data-node='{id}' transform='translate({x} {y})'><title>{id} · {value}</title>");
            Draw($"<rect width='{CardWidth}' height='{cardHeight}' rx='9' fill='white' stroke='#c5d4df'/>");
            Draw($"<text x='14' y='19' font-size='12' font-weight='600' fill='{color}'>{node.Type}</text>");
            Draw($"<text x='14' y='43' font-size='17' font-weight='600'>{Escape(node.Id, 15)}</text>");
            Draw($"<text x='14' y='65' font-family='Consolas, monospace' font-size='13'>{Escape(node.Label, 20)}</text>");
            if (sources.Contains(node.Id))
                Draw($"<circle cx='{CardWidth}' cy='{cardHeight / 2}' r='4' fill='{color}'/>");
            int i = 0;
            foreach (string name in node.Inputs.Keys)
                Draw($"<text x='-12' y='{PortY(i++, node.Inputs.Count) - 5}' text-anchor='end' font-size='12' fill='#365774' stroke='#f3f7fb' stroke-width='3' paint-order='stroke'>{SecurityElement.Escape(name)}</text>");
            svg.AppendLine("</g>");
        }

        Draw($"<rect x='{panel}' y='76' width='320' height='{height - 116}' rx='9' fill='#ecf8f4'/>");
        Draw($"<rect x='{panel}' y='76' width='320' height='{height - 116}' rx='9' fill='url(#grid)' stroke='#acd4cb'/>");
        DrawGeometry(result, panel, height, Draw);
        return svg.AppendLine("</svg>").ToString();
    }

    private static void DrawGeometry(GraphResult result, int panel, int height, Action<FormattableString> draw)
    {
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        void Include(Point2 p)
        {
            if (!double.IsFinite(p.X) || !double.IsFinite(p.Y))
                throw new GraphException("Координаты проекции SVG выходят за допустимый диапазон.", "overflow");
            minX = Math.Min(minX, p.X);
            maxX = Math.Max(maxX, p.X);
            minY = Math.Min(minY, p.Y);
            maxY = Math.Max(maxY, p.Y);
        }

        var edges3 = new List<(string Id, Point3 A, Point3 B, string Color)>();
        foreach (var l3 in result.Lines3D)
            edges3.Add((l3.Id, l3.Start, l3.End, "#007865"));
        foreach (var p3 in result.Polylines3D)
        {
            for (int i = 1; i < p3.Points.Count; i++)
                edges3.Add((p3.Id, p3.Points[i - 1], p3.Points[i], "#b77211"));
            if (p3.Closed && p3.Points.Count > 2)
                edges3.Add((p3.Id, p3.Points[^1], p3.Points[0], "#b77211"));
        }
        foreach (var b in result.Boxes3D)
        {
            double x0 = b.Origin.X, y0 = b.Origin.Y, z0 = b.Origin.Z;
            double x1 = x0 + b.Width, y1 = y0 + b.Depth, z1 = z0 + b.Height;
            var c = new[]
            {
                new Point3(x0, y0, z0), new Point3(x1, y0, z0), new Point3(x1, y1, z0), new Point3(x0, y1, z0),
                new Point3(x0, y0, z1), new Point3(x1, y0, z1), new Point3(x1, y1, z1), new Point3(x0, y1, z1)
            };
            foreach (var (u, v) in new[] { (0,1),(1,2),(2,3),(3,0),(4,5),(5,6),(6,7),(7,4),(0,4),(1,5),(2,6),(3,7) })
                edges3.Add((b.Id, c[u], c[v], "#3564ac"));
        }
        foreach (var e in result.Extrusions3D)
        {
            int n = e.Profile.Count;
            for (int i = 0; i < n; i++)
            {
                var p0 = e.Profile[i];
                var p1 = e.Profile[(i + 1) % n];
                edges3.Add((e.Id, new Point3(p0.X, p0.Y, e.Elevation), new Point3(p1.X, p1.Y, e.Elevation), "#794fae"));
                edges3.Add((e.Id, new Point3(p0.X, p0.Y, e.Elevation + e.Height), new Point3(p1.X, p1.Y, e.Elevation + e.Height), "#794fae"));
                edges3.Add((e.Id, new Point3(p0.X, p0.Y, e.Elevation), new Point3(p0.X, p0.Y, e.Elevation + e.Height), "#794fae"));
            }
        }
        static Point2 IsoProject(Point3 p) => new((p.X - p.Y) * 0.8660254, (p.X + p.Y) * 0.5 + p.Z);

        var vertices = result.Lines.SelectMany(line => new[] { line.Start, line.End })
            .Concat(result.Polylines.SelectMany(p => p.Points));
        foreach (var p in vertices) Include(p);
        foreach (var (_, a, b, _) in edges3) { Include(IsoProject(a)); Include(IsoProject(b)); }
        foreach (var c in result.Circles)
        {
            Include(new Point2(c.Center.X - c.Radius, c.Center.Y - c.Radius));
            Include(new Point2(c.Center.X + c.Radius, c.Center.Y + c.Radius));
        }
        foreach (var arc in result.Arcs)
            foreach (var point in GeometryOps.ArcExtents(arc)) Include(point);
        if (double.IsPositiveInfinity(minX))
        {
            draw($"<text x='{panel + 160}' y='{height / 2 + 18}' text-anchor='middle'>Нет геометрии</text>");
            return;
        }

        // Halve first to keep the midpoint finite even near double.MaxValue.
        double cx = minX / 2 + maxX / 2, cy = minY / 2 + maxY / 2;
        double dx = Math.Max(cx - minX, maxX - cx), dy = Math.Max(cy - minY, maxY - cy);
        double extent = Math.Max(dx, dy);
        if (extent == 0) extent = dx = dy = 1;
        double zoom = Math.Min(132 / (dx / extent), (height - 172) / 2.0 / (dy / extent));
        double X(Point2 p) => panel + 160 + (p.X - cx) / extent * zoom;
        double Y(Point2 p) => height / 2.0 + 18 - (p.Y - cy) / extent * zoom;
        double Radius(double radius)
        {
            double pixels = radius / extent * zoom;
            if (!double.IsFinite(pixels))
                throw new GraphException("Радиус проекции SVG выходит за допустимый диапазон.", "overflow");
            return pixels;
        }

        draw($"<g id='geometry' fill='none' stroke-width='2'>");
        foreach (var line in result.Lines)
        {
            string id = Escape(line.Id);
            draw($"<line data-id='{id}' x1='{X(line.Start):F2}' y1='{Y(line.Start):F2}' x2='{X(line.End):F2}' y2='{Y(line.End):F2}' stroke='#007865' stroke-width='3'><title>{id}</title></line>");
        }
        foreach (var circle in result.Circles)
        {
            string id = Escape(circle.Id);
            draw($"<circle data-id='{id}' cx='{X(circle.Center):F2}' cy='{Y(circle.Center):F2}' r='{Radius(circle.Radius):G10}' stroke='#3564ac'><title>{id}</title></circle>");
        }
        foreach (var arc in result.Arcs)
        {
            string id = Escape(arc.Id);
            double radius = Radius(arc.Radius);
            double delta = arc.EndAngleDeg - arc.StartAngleDeg;
            // SVG omits an arc whose endpoints coincide.
            if (Math.Abs(delta) >= 360)
            {
                draw($"<circle data-id='{id}' cx='{X(arc.Center):F2}' cy='{Y(arc.Center):F2}' r='{radius:G10}' stroke='#794fae'><title>{id}</title></circle>");
                continue;
            }
            var start = GeometryOps.ArcPoint(arc, arc.StartAngleDeg);
            var end = GeometryOps.ArcPoint(arc, arc.EndAngleDeg);
            int large = Math.Abs(delta) > 180 ? 1 : 0;
            int sweep = delta > 0 ? 0 : 1; // SVG's positive Y axis points down.
            draw($"<path data-id='{id}' d='M{X(start):G12},{Y(start):G12} A{radius:G12},{radius:G12} 0 {large} {sweep} {X(end):G12},{Y(end):G12}' stroke='#794fae'><title>{id}</title></path>");
        }
        foreach (var polyline in result.Polylines)
        {
            string id = Escape(polyline.Id);
            string tag = polyline.Closed ? "polygon" : "polyline";
            string points = string.Join(" ", polyline.Points.Select(p => FormattableString.Invariant($"{X(p):F2},{Y(p):F2}")));
            draw($"<{tag} data-id='{id}' points='{points}' stroke='#b77211'><title>{id}</title></{tag}>");
        }
        foreach (var (edgeId, a, b, color) in edges3)
        {
            var pa = IsoProject(a);
            var pb = IsoProject(b);
            string id = Escape(edgeId);
            draw($"<line data-id='{id}' x1='{X(pa):F2}' y1='{Y(pa):F2}' x2='{X(pb):F2}' y2='{Y(pb):F2}' stroke='{color}' stroke-width='1.8'><title>{id}</title></line>");
        }
        var markers = vertices.Distinct().Take(41).ToArray();
        if (markers.Length <= 40)
            foreach (var p in markers)
                draw($"<circle cx='{X(p):F2}' cy='{Y(p):F2}' r='4' fill='white' stroke='#007865'><title>({p.X}, {p.Y})</title></circle>");
        draw($"</g>");
    }

    // String nodes can contain JSON control characters that XML 1.0 disallows.
    private static string Escape(string text, int limit = int.MaxValue)
    {
        var value = new StringBuilder();
        foreach (var rune in text.EnumerateRunes())
        {
            if (value.Length + rune.Utf16SequenceLength > limit)
            {
                value.Append('…');
                break;
            }
            if (rune.IsBmp && !XmlConvert.IsXmlChar((char)rune.Value)) value.Append('�');
            else value.Append(rune.ToString());
        }
        return SecurityElement.Escape(value.ToString())!;
    }
}
