using System;
using System.Linq;
using System.Runtime.CompilerServices;
using Graph.Core;
using Graph.NanoCad;

namespace Graph.Tests;

// These tests cover conversion and command output only. DWG transactions require a live host.
internal static class CadPlanTests
{
    public static void Examples()
    {
        var truss = new CadPlan(GraphEngine.Load("examples/truss.json"));
        Check(truss.Count == 3);
        Check(truss.Preview().First() == "Узлов 10, отрезков 3");
        Check(truss.DrawSummary == "Добавлено отрезков в модель — 3.");

        var grid = new CadPlan(GraphEngine.Load("examples/column-grid.json"));
        Check(grid.Count == 12 && grid.Circles.Count == 12);
        Check(grid.Circles[^1] == new Circle2("columns_11", new Point2(18000, 12000), 250));
        Check(grid.Preview().Count() == 13);
        Check(grid.DrawSummary.Contains("окружностей 12"));
    }

    public static void Mixed()
    {
        var result = GraphEngine.Load("examples/mixed-geometry.json");
        var plan = new CadPlan(result);
        Check(plan.Count == 4);
        Check(plan.Lines.Single() == new Segment("base", new Point2(0, 0), new Point2(20, 0)));
        Check(plan.Circles.Single() == new Circle2("ring", new Point2(0, 20), 10));
        var arc = plan.Arcs.Single();
        Check(arc.Source == new Arc2("quarter", new Point2(20, 20), 10, 0, 90));
        Check(arc.StartRadians == 0 && Math.Abs(arc.EndRadians - Math.PI / 2) < 1e-12);
        var path = plan.Polylines.Single();
        Check(!path.Closed && path.Points.SequenceEqual(new[] {
            new Point2(40, 0), new Point2(60, 0), new Point2(40, 20), new Point2(60, 20)
        }));
        Check(plan.Preview().Skip(1).Select(s => s.Split(' ')[0])
            .SequenceEqual(new[] { "base", "ring", "quarter", "zigzag" }));
        Check(plan.DrawSummary == "Добавлено объектов в модель — 4 (отрезков 1, окружностей 1, дуг 1, полилиний 1).");

        var invalid = path with { Points = new[] { new Point2(0, 0), new Point2(double.PositiveInfinity, 0) } };
        try { _ = new CadPlan(result with { Polylines = new[] { invalid } }); }
        catch (GraphException ex) when (ex.Code == "overflow" && ex.NodeId == path.Id) { return; }
        throw new Exception("Недопустимые координаты попали в план записи.");
    }

    public static void Arcs()
    {
        var truss = GraphEngine.Load("examples/truss.json");
        CadPlan WithArc(double start, double end) => new(truss with
        {
            Arcs = new[] { new Arc2("curve", new Point2(1, 2), 4, start, end) }
        });

        var clockwise = WithArc(90, 0).Arcs.Single();
        Check(clockwise.StartRadians == 0 && Math.Abs(clockwise.EndRadians - Math.PI / 2) < 1e-12);
        var crossing = WithArc(315, 405).Arcs.Single();
        Check(Math.Abs(crossing.StartRadians + Math.PI / 4) < 1e-12);
        Check(Math.Abs(crossing.EndRadians - Math.PI / 4) < 1e-12);

        var full = WithArc(45, -315);
        Check(full.Count == 4 && full.Arcs.Count == 0);
        Check(full.Circles.Single() == new Circle2("curve", new Point2(1, 2), 4));
        try { _ = WithArc(0, 450); }
        catch (GraphException ex) when (ex.Code == "invalid_angle" && ex.NodeId == "curve") { return; }
        throw new Exception("План записи с многовитковой дугой должен отклоняться целиком.");
    }

    private static void Check(bool ok, [CallerArgumentExpression("ok")] string? expression = null)
    {
        if (!ok) throw new Exception($"Неверный план записи DWG — {expression}");
    }
}
