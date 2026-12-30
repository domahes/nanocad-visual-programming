using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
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
            ("IFC4/IFC4.3 tessellated import and IDS checks", IfcImportTests.Run),
            ("Freeze CLI: partial preview, no SVG/table/CAD sync", FreezeCliTests.PartialNoExportOrCadSync),
            ("Сетка без отрезков, шесть портов и выход-список", ColumnGrid),
            ("Четыре типа геометрии и направление оси Y", MixedGeometry),
            ("Границы схемы и раскладка по зависимостям", GraphLayout),
            ("Дуги по часовой стрелке и на полный оборот", Arcs),
            ("Замкнутая полилиния и вырожденные границы", Polylines),
            ("Экранирование строковых значений в XML", Labels),
            ("CLI table-export/table-import (CSV, JSON, XLSX) и блокировка L2", TableCliRoundTrip),
            ("Standalone geometry recipe: analytic mass, exact mode отказ, L2 и выход за root", GeometryCliPolicy),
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

    private static void TableCliRoundTrip()
    {
        string cliDll = Path.Combine(AppContext.BaseDirectory, "Graph.Cli.dll");
        string dir = Path.Combine(Path.GetTempPath(), $"nvp_cli_tbl_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            string csv = Path.Combine(dir, "spec.csv");
            string json = Path.Combine(dir, "spec.json");
            string xlsx = Path.Combine(dir, "spec.xlsx");

            // Without --approve must fail (L2).
            var denied = RunCli(cliDll, "table-export", "examples/3d/frame-2floor.json", "--out", csv, "--root", dir);
            Check(denied.ExitCode == 1, $"Expected L2 denial exit=1, got {denied.ExitCode}: {denied.Stderr}");
            Check(!File.Exists(csv), "File should not be written without --approve");

            foreach (string outPath in new[] { csv, json, xlsx })
            {
                var exp = RunCli(cliDll, "table-export", "examples/3d/frame-2floor.json", "--out", outPath, "--root", dir, "--approve");
                Check(exp.ExitCode == 0, $"Export failed for {outPath}: {exp.Stderr}");
                var imp = RunCli(cliDll, "table-import", outPath, "--root", dir);
                Check(imp.ExitCode == 0 && imp.Stdout.Contains("\"Category\"") && imp.Stdout.Contains("\"Volume\""),
                    $"Import failed for {outPath}: {imp.Stderr} {imp.Stdout}");
            }
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    private static void GeometryCliPolicy()
    {
        string cli = Path.Combine(AppContext.BaseDirectory, "Graph.Cli.dll");
        string dir = Path.Combine(Path.GetTempPath(), "nvp_geometry_cli_" + Guid.NewGuid().ToString("N"));
        string root = Path.Combine(dir, "root"), outside = Path.Combine(dir, "outside");
        Directory.CreateDirectory(root); Directory.CreateDirectory(outside);
        try
        {
            string recipe = Path.Combine(root, "box.json");
            File.WriteAllText(recipe, "{\"operation\":\"Box\",\"parameters\":[0,0,0,2,3,4],\"operands\":[]}");
            var ok = RunCli(cli, "geometry-evaluate", recipe, "--recipe", "--kernel", "basic");
            Check(ok.ExitCode == 0, "Basic geometry CLI failed: " + ok.Stderr);
            using (var json = System.Text.Json.JsonDocument.Parse(ok.Stdout))
            {
                var result = json.RootElement;
                Check(result.GetProperty("mass").GetProperty("volume").GetDouble() == 24, "Wrong volume");
                Check(result.GetProperty("fidelity").GetString() == "Analytic", "Basic cannot claim B-Rep");
            }
            string output = Path.Combine(root, "box.step");
            var denied = RunCli(cli, "geometry-export", recipe, "--recipe", "--out", output, "--root", root);
            Check(denied.ExitCode == 1 && denied.Stderr.Contains("approval_required") && !File.Exists(output), "L2 bypass");
            var wrongRoot = RunCli(cli, "geometry-export", recipe, "--recipe", "--out", Path.Combine(outside,"box.step"), "--root", root, "--approve");
            Check(wrongRoot.ExitCode == 1 && wrongRoot.Stderr.Contains("access_denied") && !File.Exists(Path.Combine(outside,"box.step")), "Scope bypass");
            File.WriteAllText(output,"sentinel");
            var overwrite = RunCli(cli, "geometry-export", recipe, "--recipe", "--out", output, "--root", root, "--approve");
            Check(overwrite.ExitCode == 1 && overwrite.Stderr.Contains("file_exists") && File.ReadAllText(output) == "sentinel", "Overwrite bypass");
            var nativeMissing = RunCli(cli, "geometry-evaluate", recipe, "--recipe", "--worker", Path.Combine(root,"absent.dll"));
            Check(nativeMissing.ExitCode == 1 && !nativeMissing.Stdout.Contains("Analytic"), "Missing exact kernel silently fell back");
            if (!OperatingSystem.IsWindows())
            {
                string link = Path.Combine(root,"escape"); Directory.CreateSymbolicLink(link,outside);
                var symlink = RunCli(cli, "geometry-export", recipe, "--recipe", "--out", Path.Combine(link,"box.step"), "--root", root, "--approve");
                Check(symlink.ExitCode == 1 && symlink.Stderr.Contains("access_denied") && !File.Exists(Path.Combine(outside,"box.step")), "Symlink escape");
            }
        }
        finally { Directory.Delete(dir,true); }
    }

    private static (int ExitCode, string Stdout, string Stderr) RunCli(string dll, params string[] args)
    {
        var psi = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        psi.ArgumentList.Add(dll);
        foreach (string a in args) psi.ArgumentList.Add(a);
        using var proc = Process.Start(psi)!;
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(15000);
        return (proc.ExitCode, stdout, stderr);
    }
}
