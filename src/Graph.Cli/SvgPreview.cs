using System;
using System.Collections.Generic;
using System.Linq;
using System.Security;
using System.Text;
using Graph.Core;

namespace Graph.Cli;

internal static class SvgPreview
{
    private const int CardWidth = 188, CardHeight = 80, Column = 276, Row = 120;

    public static string Render(GraphResult result)
    {
        // Reserve the last two columns for points and lines. Numbers can feed
        // either arithmetic or geometry, so some edges skip entire columns.
        var ranks = new Dictionary<string, int>();
        foreach (var node in result.Nodes)
            ranks[node.Id] = node.Inputs.Values.Select(id => ranks[id] + 1).DefaultIfEmpty().Max();
        int points = result.Nodes.Where(n => n.Type is "Number" or "Add").Max(n => ranks[n.Id]) + 1;
        foreach (var node in result.Nodes)
        {
            if (node.Type == "Point") ranks[node.Id] = points;
            if (node.Type == "Line") ranks[node.Id] = points + 1;
        }

        var columns = result.Nodes.GroupBy(n => ranks[n.Id]).OrderBy(g => g.Key).ToArray();
        int rows = columns.Max(g => g.Count());
        var positions = new Dictionary<string, (int X, int Y)>();
        foreach (var group in columns)
        {
            int row = (rows - group.Count()) / 2;
            var ordered = group.Key == points + 1
                ? group.OrderBy(n => n.Inputs.Values.Average(id => positions[id].Y))
                : group.AsEnumerable();
            foreach (var node in ordered)
                positions[node.Id] = (28 + group.Key * Column, 76 + row++ * Row);
        }

        int panel = (points + 2) * Column - 28;
        int width = panel + 348, height = Math.Max(320, 76 + rows * Row);
        var svg = new StringBuilder();
        void Draw(FormattableString line) => svg.AppendLine(FormattableString.Invariant(line));
        Draw($"<svg xmlns='http://www.w3.org/2000/svg' width='{width}' height='{height}' viewBox='0 0 {width} {height}' font-family='Segoe UI, sans-serif' fill='#15324b'>");
        svg.AppendLine("<title>Граф и результат вычисления в плоскости XY</title>");
        svg.AppendLine("<defs><marker id='arrow' markerWidth='6' markerHeight='6' refX='6' refY='3' orient='auto'><path d='M0,0 L6,3 L0,6 Z' fill='#65849d'/></marker>");
        svg.AppendLine("<pattern id='grid' width='18' height='18' patternUnits='userSpaceOnUse'><path d='M0,18 V0 H18' stroke='#cee3df' fill='none'/></pattern></defs>");
        svg.AppendLine("<rect width='100%' height='100%' fill='#f3f7fb'/>");
        Draw($"<text x='28' y='42' font-size='22' font-weight='600'>Граф узлов</text>");
        Draw($"<text x='{panel}' y='42' font-size='22' font-weight='600'>Проекция XY</text>");

        foreach (var node in result.Nodes)
        {
            var (x, y) = positions[node.Id];
            int port = 0;
            foreach (string source in node.Inputs.Values)
            {
                var (sx, sy) = positions[source];
                int a = sx + CardWidth, b = sy + CardHeight / 2, target = y + 21 + port++ * 38;
                int lane = b;
                string bridge = "";
                if (positions.Values.Any(p => p.X > sx && p.X < x && p.Y == sy))
                {
                    // Give each source row its own horizontal channel.
                    lane = sy + Row - 20;
                    bridge = $"C{a + 36},{b} {a + 12},{lane} {a + 48},{lane} H{x - 82}";
                }
                else if (x - sx > Column)
                    bridge = $"H{x - 82}";
                Draw($"<path d='M{a},{b} {bridge} C{x - 54},{lane} {x - 72},{target} {x - 42},{target} H{x - 3}' stroke='#65849d' stroke-width='1.6' fill='none' marker-end='url(#arrow)'/>");
            }
        }

        var outputs = result.Lines.Select(line => line.Id).ToHashSet();
        foreach (var node in result.Nodes)
        {
            var (x, y) = positions[node.Id];
            string color = outputs.Contains(node.Id) ? "#007865" : "#3564ac";
            string id = SecurityElement.Escape(node.Id)!;
            string value = SecurityElement.Escape(node.Label)!;
            Draw($"<g transform='translate({x} {y})'><title>{id} · {value}</title>");
            Draw($"<rect width='{CardWidth}' height='{CardHeight}' rx='9' fill='white' stroke='#c5d4df'/>");
            Draw($"<text x='14' y='19' font-size='12' font-weight='600' fill='{color}'>{node.Type}</text>");
            Draw($"<text x='14' y='43' font-size='17' font-weight='600'>{Short(node.Id, 15)}</text>");
            Draw($"<text x='14' y='65' font-family='Consolas, monospace' font-size='13'>{Short(node.Label, 20)}</text>");
            if (node.Type != "Line")
                Draw($"<circle cx='{CardWidth}' cy='40' r='4' fill='{color}'/>");
            int i = 0;
            foreach (string name in node.Inputs.Keys)
                Draw($"<text x='-12' y='{14 + i++ * 38}' text-anchor='end' font-size='12' fill='#365774' stroke='#f3f7fb' stroke-width='3' paint-order='stroke'>{SecurityElement.Escape(name)}</text>");
            svg.AppendLine("</g>");
        }

        Draw($"<rect x='{panel}' y='76' width='320' height='{height - 116}' rx='9' fill='#ecf8f4'/>");
        Draw($"<rect x='{panel}' y='76' width='320' height='{height - 116}' rx='9' fill='url(#grid)' stroke='#acd4cb'/>");
        var vertices = result.Lines.SelectMany(line => new[] { line.Start, line.End }).Distinct().ToArray();
        // Halve first to keep the midpoint finite even near double.MaxValue.
        double cx = vertices.Min(p => p.X) / 2 + vertices.Max(p => p.X) / 2;
        double cy = vertices.Min(p => p.Y) / 2 + vertices.Max(p => p.Y) / 2;
        double dx = vertices.Max(p => Math.Abs(p.X - cx)), dy = vertices.Max(p => Math.Abs(p.Y - cy));
        double extent = Math.Max(dx, dy);
        double zoom = Math.Min(132 / (dx / extent), (height - 172) / 2.0 / (dy / extent));
        double X(Point2 p) => panel + 160 + (p.X - cx) / extent * zoom;
        double Y(Point2 p) => height / 2.0 + 18 - (p.Y - cy) / extent * zoom;
        foreach (var line in result.Lines)
            Draw($"<line x1='{X(line.Start):F2}' y1='{Y(line.Start):F2}' x2='{X(line.End):F2}' y2='{Y(line.End):F2}' stroke='#007865' stroke-width='3'><title>{SecurityElement.Escape(line.Id)}</title></line>");
        foreach (var p in vertices)
            Draw($"<circle cx='{X(p):F2}' cy='{Y(p):F2}' r='4' fill='white' stroke='#007865' stroke-width='2'><title>({p.X}, {p.Y})</title></circle>");
        return svg.AppendLine("</svg>").ToString();
    }

    private static string? Short(string text, int limit) =>
        SecurityElement.Escape(text.Length > limit ? text[..(limit - 1)] + "…" : text);
}
