using System;
using System.Collections.Generic;
using Graph.Core;

namespace Graph.NanoCad;

/// <summary>One conversion for both commands, completed before opening a DWG transaction.</summary>
internal sealed class CadPlan
{
    public sealed record CadArc(Arc2 Source, double StartRadians, double EndRadians);

    public IReadOnlyList<Segment> Lines { get; }
    public IReadOnlyList<Circle2> Circles { get; }
    public IReadOnlyList<CadArc> Arcs { get; }
    public IReadOnlyList<Polyline2> Polylines { get; }
    public int Count => Lines.Count + Circles.Count + Arcs.Count + Polylines.Count;

    private readonly int nodeCount;

    public CadPlan(GraphResult graph)
    {
        nodeCount = graph.Nodes.Count;
        Lines = graph.Lines;
        Polylines = graph.Polylines;
        foreach (var line in Lines)
        {
            CheckPoint(line.Start, line.Id);
            CheckPoint(line.End, line.Id);
        }
        foreach (var path in Polylines)
            foreach (var point in path.Points) CheckPoint(point, path.Id);
        foreach (var circle in graph.Circles) CheckPoint(circle.Center, circle.Id);

        var circles = new List<Circle2>(graph.Circles);
        var arcs = new List<CadArc>(graph.Arcs.Count);
        foreach (var arc in graph.Arcs)
        {
            CheckPoint(arc.Center, arc.Id);
            double sweep = Math.Abs(arc.EndAngleDeg - arc.StartAngleDeg);
            if (!double.IsFinite(sweep) || sweep == 0 || sweep > 360)
                throw new GraphException(
                    $"Дуга «{arc.Id}» должна иметь размах больше 0° и не более 360° для записи в DWG.",
                    "invalid_angle", arc.Id);
            if (sweep == 360)
            {
                circles.Add(new Circle2(arc.Id, arc.Center, arc.Radius));
                continue;
            }

            // DWG arcs run counterclockwise around +Z. Reverse clockwise endpoints
            // to preserve the locus and length, including arcs crossing 0°.
            double start = Math.Min(arc.StartAngleDeg, arc.EndAngleDeg) % 360;
            if (start + sweep > 360) start -= 360;
            arcs.Add(new CadArc(arc, start * Math.PI / 180, (start + sweep) * Math.PI / 180));
        }
        Circles = circles.AsReadOnly();
        Arcs = arcs.AsReadOnly();
    }

    private static void CheckPoint(Point2 point, string id)
    {
        if (!double.IsFinite(point.X) || !double.IsFinite(point.Y))
            throw new GraphException($"Недопустимые координаты «{id}» для записи в DWG.", "overflow", id);
    }

    private string Counts => Count == Lines.Count
        ? $"отрезков {Lines.Count}"
        : $"отрезков {Lines.Count}, окружностей {Circles.Count}, дуг {Arcs.Count}, полилиний {Polylines.Count}";

    public string DrawSummary => Count == Lines.Count
        ? $"Добавлено отрезков в модель — {Count}."
        : $"Добавлено объектов в модель — {Count} ({Counts}).";

    public IEnumerable<string> Preview()
    {
        yield return $"Узлов {nodeCount}, {Counts}";
        foreach (var line in Lines) yield return $"{line.Id}  {line}";
        foreach (var circle in Circles) yield return $"{circle.Id}  {circle}";
        foreach (var arc in Arcs) yield return $"{arc.Source.Id}  {arc.Source}";
        foreach (var path in Polylines) yield return $"{path.Id}  {path}  {string.Join(" → ", path.Points)}";
    }
}
