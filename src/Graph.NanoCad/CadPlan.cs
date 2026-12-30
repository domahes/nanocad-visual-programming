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
    public IReadOnlyList<Segment3> Lines3D { get; }
    public IReadOnlyList<Polyline3> Polylines3D { get; }
    public IReadOnlyList<Box3> Boxes3D { get; }
    public IReadOnlyList<Extrusion3> Extrusions3D { get; }
    public IReadOnlyList<Spline2> Splines { get; }
    public IReadOnlyList<Arc3> Arcs3D { get; }
    public IReadOnlyList<SolidOp3> Solids3D { get; }
    public IReadOnlyList<TextNote2> Texts { get; }
    public IReadOnlyList<Dimension2> Dimensions { get; }
    public IReadOnlyList<Hatch2> Hatches { get; }
    public IReadOnlyList<BlockInsert2> Blocks { get; }
    public int Count => Lines.Count + Circles.Count + Arcs.Count + Polylines.Count
        + Lines3D.Count + Polylines3D.Count + Boxes3D.Count + Extrusions3D.Count
        + Splines.Count + Arcs3D.Count + Solids3D.Count + Texts.Count
        + Dimensions.Count + Hatches.Count + Blocks.Count;

    private readonly int nodeCount;

    public CadPlan(GraphResult graph)
    {
        graph.RequireComplete("план DWG");
        if (graph.HasUnmaterializedGeometry)
            throw new GraphException("Точный рецепт OCCT пока нельзя передать в DWG без подтверждённого обмена B-Rep.", "geometry_exchange_required");
        nodeCount = graph.Nodes.Count;
        Lines = graph.Lines;
        Polylines = graph.Polylines;
        Lines3D = graph.Lines3D;
        Polylines3D = graph.Polylines3D;
        Boxes3D = graph.Boxes3D;
        Extrusions3D = graph.Extrusions3D;
        Splines = graph.Splines;
        Arcs3D = graph.Arcs3D;
        Solids3D = graph.Solids3D;
        Texts = graph.Texts;
        Dimensions = graph.Dimensions;
        Hatches = graph.Hatches;
        Blocks = graph.Blocks;

        foreach (var line in Lines)
        {
            CheckPoint(line.Start, line.Id);
            CheckPoint(line.End, line.Id);
        }
        foreach (var path in Polylines)
            foreach (var point in path.Points) CheckPoint(point, path.Id);
        foreach (var circle in graph.Circles) CheckPoint(circle.Center, circle.Id);
        foreach (var line3 in Lines3D)
        {
            CheckPoint3(line3.Start, line3.Id);
            CheckPoint3(line3.End, line3.Id);
        }
        foreach (var pl3 in Polylines3D)
            foreach (var pt in pl3.Points) CheckPoint3(pt, pl3.Id);
        foreach (var box in Boxes3D)
        {
            CheckPoint3(box.Origin, box.Id);
            if (!double.IsFinite(box.Width) || box.Width <= 0 ||
                !double.IsFinite(box.Depth) || box.Depth <= 0 ||
                !double.IsFinite(box.Height) || box.Height <= 0)
                throw new GraphException($"Недопустимые размеры Box3D «{box.Id}».", "invalid_dimension", box.Id);
        }
        foreach (var ext in Extrusions3D)
        {
            foreach (var pt in ext.Profile) CheckPoint(pt, ext.Id);
            if (!double.IsFinite(ext.Elevation) || !double.IsFinite(ext.Height) || ext.Height <= 0)
                throw new GraphException($"Недопустимые параметры Extrusion3D «{ext.Id}».", "invalid_dimension", ext.Id);
        }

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
                circles.Add(new Circle2(arc.Id, arc.Center, arc.Radius, arc.Bim));
                continue;
            }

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

    private static void CheckPoint3(Point3 point, string id)
    {
        if (!double.IsFinite(point.X) || !double.IsFinite(point.Y) || !double.IsFinite(point.Z))
            throw new GraphException($"Недопустимые 3D-координаты «{id}» для записи в DWG.", "overflow", id);
    }

    private string Counts
    {
        get
        {
            var parts = new List<string>();
            if (Lines.Count > 0 || parts.Count == 0 && Count == 0) parts.Add($"отрезков {Lines.Count}");
            if (Circles.Count > 0) parts.Add($"окружностей {Circles.Count}");
            if (Arcs.Count > 0) parts.Add($"дуг {Arcs.Count}");
            if (Polylines.Count > 0) parts.Add($"полилиний {Polylines.Count}");
            if (Lines3D.Count > 0) parts.Add($"отрезков 3D {Lines3D.Count}");
            if (Polylines3D.Count > 0) parts.Add($"полилиний 3D {Polylines3D.Count}");
            if (Boxes3D.Count > 0) parts.Add($"параллелепипедов 3D {Boxes3D.Count}");
            if (Extrusions3D.Count > 0) parts.Add($"выдавливаний 3D {Extrusions3D.Count}");
            if (Splines.Count > 0) parts.Add($"сплайнов {Splines.Count}");
            if (Arcs3D.Count > 0) parts.Add($"дуг 3D {Arcs3D.Count}");
            if (Solids3D.Count > 0) parts.Add($"тел SolidOp {Solids3D.Count}");
            if (Texts.Count > 0) parts.Add($"текстов {Texts.Count}");
            if (Dimensions.Count > 0) parts.Add($"размеров {Dimensions.Count}");
            if (Hatches.Count > 0) parts.Add($"штриховок {Hatches.Count}");
            if (Blocks.Count > 0) parts.Add($"блоков {Blocks.Count}");
            return parts.Count > 0 ? string.Join(", ", parts) : "объектов 0";
        }
    }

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
        foreach (var line3 in Lines3D) yield return $"{line3.Id}  {line3}";
        foreach (var path3 in Polylines3D) yield return $"{path3.Id}  {path3}";
        foreach (var box in Boxes3D) yield return $"{box.Id}  {box}";
        foreach (var ext in Extrusions3D) yield return $"{ext.Id}  {ext}";
    }
}
