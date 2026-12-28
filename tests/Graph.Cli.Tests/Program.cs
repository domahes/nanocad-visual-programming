using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using Graph.Core;

namespace Graph.Cli.Tests;

internal static class Program
{
    private static readonly XNamespace Svg = "http://www.w3.org/2000/svg";

    private static int Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ru-RU");
        var tests = new (string Name, Action Run)[]
        {
            ("Сетка без отрезков, шесть портов и выход-список", ColumnGrid),
            ("Четыре типа геометрии и направление оси Y", MixedGeometry),
            ("Границы схемы и раскладка по зависимостям", GraphLayout),
            ("Дуги по часовой стрелке и на полный оборот", Arcs),
            ("Замкнутая полилиния и вырожденные границы", Polylines),
            ("Экранирование строковых значений в XML", Labels),
        };
        int failed = 0;
        foreach (var (name, run) in tests)
        {
            try { run(); Console.WriteLine($"OK  {name}"); }
            catch (Exception ex) { failed++; Console.Error.WriteLine($"FAIL  {name} — {ex}"); }
        }
        Console.WriteLine($"Пройдено {tests.Length - failed} из {tests.Length}");
        return failed == 0 ? 0 : 1;
    }

    private static XElement Render(GraphResult graph)
    {
        string text = SvgPreview.Render(graph);
        Check(!text.Contains("NaN") && !text.Contains("Infinity"), "Ожидались конечные координаты");
        var svg = XElement.Parse(text);
        Check(svg.Name == Svg + "svg", "Некорректное пространство имён SVG");
        return svg;
    }

    private static IEnumerable<XElement> Shapes(XElement svg) =>
        svg.Descendants().Where(x => x.Attribute("data-id") != null);

    private static void ColumnGrid()
    {
        var svg = Render(GraphEngine.Load("examples/column-grid.json"));
        var circles = Shapes(svg).ToArray();
        Check(circles.Length == 12 && circles.All(c => c.Name == Svg + "circle"), "Ожидалось 12 окружностей");
        Check(circles.Select(c => (double)c.Attribute("cx")!).Distinct().Count() == 4 &&
              circles.Select(c => (double)c.Attribute("cy")!).Distinct().Count() == 3, "Неверная сетка 4 × 3");
        var panel = svg.Elements(Svg + "rect").Last();
        foreach (var circle in circles)
        {
            double center = (double)circle.Attribute("cx")!, r = (double)circle.Attribute("r")!;
            double left = (double)panel.Attribute("x")!;
            Check(r > 0 && center - r > left && center + r < left + (double)panel.Attribute("width")!,
                "Окружность выходит за границы проекции");
        }
        var grid = svg.Elements(Svg + "g").Single(g => (string?)g.Attribute("data-node") == "grid");
        double height = (double)grid.Element(Svg + "rect")!.Attribute("height")!;
        var ports = grid.Elements(Svg + "text").Where(t => (string?)t.Attribute("text-anchor") == "end");
        Check(ports.Count() == 6 && ports.All(p => (double)p.Attribute("y")! < height), "Порты не помещаются в карточку");
        var output = svg.Elements(Svg + "g").Single(g => (string?)g.Attribute("data-node") == "columns");
        Check((string?)output.Element(Svg + "text")!.Attribute("fill") == "#007865", "Выход-список не отмечен");
    }

    private static void MixedGeometry()
    {
        var svg = Render(GraphEngine.Load("examples/mixed-geometry.json"));
        var shapes = Shapes(svg).ToDictionary(s => (string)s.Attribute("data-id")!);
        Check(shapes.Count == 4 && shapes["base"].Name == Svg + "line" &&
              shapes["ring"].Name == Svg + "circle" && shapes["quarter"].Name == Svg + "path" &&
              shapes["zigzag"].Name == Svg + "polyline", "Ожидалась смешанная геометрия");
        Check(((string)shapes["quarter"].Attribute("d")!).Contains(" 0 0 0 "), "Ожидалась малая положительная дуга");
        Check((double)shapes["ring"].Attribute("cy")! < (double)shapes["base"].Attribute("y1")!, "Ось Y направлена вниз");
        Check(((string)shapes["zigzag"].Attribute("points")!).Split(' ').Length == 4, "Потеряны вершины полилинии");
    }

    private static void GraphLayout()
    {
        foreach (var (file, count) in new[] { ("truss", 3), ("parametric-truss", 13), ("radial-array", 12) })
        {
            var graph = GraphEngine.Load($"examples/{file}.json");
            var svg = Render(graph);
            Check(Shapes(svg).Count(s => s.Name == Svg + "line") == count, file);
            var panel = svg.Elements(Svg + "rect").Last();
            var cards = svg.Elements(Svg + "g").Where(g => g.Attribute("data-node") != null)
                .ToDictionary(g => (string)g.Attribute("data-node")!);
            int X(string id) => int.Parse(((string)cards[id].Attribute("transform")!).Split(new[] { '(', ' ' })[1]);
            foreach (var node in graph.Nodes)
            {
                Check(node.Inputs.Values.All(input => X(input) < X(node.Id)), $"Нарушен порядок узла {node.Id}");
                double width = (double)cards[node.Id].Element(Svg + "rect")!.Attribute("width")!;
                Check(X(node.Id) + width < (double)panel.Attribute("x")!, $"Узел {node.Id} перекрыт проекцией");
            }
        }
    }

    private static void Arcs()
    {
        var graph = new GraphResult(Array.Empty<EvaluatedNode>(), Array.Empty<Segment>(), Arcs: new[]
        {
            new Arc2("clockwise", new Point2(5, 5), 10, 90, -180),
            new Arc2("full", new Point2(5, 5), 5, 0, 360)
        });
        var shapes = Shapes(Render(graph)).ToArray();
        Check(((string)shapes[0].Attribute("d")!).Contains(" 0 1 1 "), "Ожидалась большая отрицательная дуга");
        Check(shapes[1].Name == Svg + "circle", "Дуга на 360° исчезла");
    }

    private static void Polylines()
    {
        var pts = new[] { new Point2(0, 0), new Point2(0, 10), new Point2(10, 10) };
        var graph = new GraphResult(Array.Empty<EvaluatedNode>(), Array.Empty<Segment>(),
            Polylines: new[] { new Polyline2("closed", pts, true) });
        Check(Shapes(Render(graph)).Single().Name == Svg + "polygon", "Полилиния не замкнута");
        Render(graph with { Polylines = new[] { new Polyline2("flat", new[] { pts[0], pts[0] }, false) } });
    }

    private static void Labels()
    {
        var text = new EvaluatedNode("text", "String", new Dictionary<string, string>(), "< & \u0001 1234567890123🚀");
        var svg = Render(new GraphResult(new[] { text }, Array.Empty<Segment>()));
        Check(svg.Descendants(Svg + "title").Any(title => title.Value.Contains("< &") && title.Value.EndsWith("🚀")),
            "Неверно экранирована строка");
    }

    private static void Check(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException(reason);
    }
}
