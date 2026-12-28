using System;
using System.IO;
using System.Text;
using System.Text.Json;
using Graph.Core;

namespace Graph.Cli;

internal static class Program
{
    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (args.Length != 1 && (args.Length != 3 || args[1] != "--svg"))
        {
            Console.Error.WriteLine("Graph.Cli <graph.json> [--svg <preview.svg>]");
            return 2;
        }
        try
        {
            var graph = GraphEngine.Load(args[0]);
            Console.WriteLine($"Узлов {graph.Nodes.Count}, отрезков {graph.Lines.Count}");
            if (graph.Circles.Count > 0) Console.WriteLine($"Окружностей {graph.Circles.Count}");
            if (graph.Arcs.Count > 0) Console.WriteLine($"Дуг {graph.Arcs.Count}");
            if (graph.Polylines.Count > 0) Console.WriteLine($"Полилиний {graph.Polylines.Count}");
            foreach (var line in graph.Lines)
                Console.WriteLine($"{line.Id}  {line}");
            foreach (var circle in graph.Circles)
                Console.WriteLine($"{circle.Id}  {circle}");
            foreach (var arc in graph.Arcs)
                Console.WriteLine($"{arc.Id}  {arc}");
            foreach (var polyline in graph.Polylines)
                Console.WriteLine($"{polyline.Id}  {polyline}  {string.Join(" → ", polyline.Points)}");

            if (args.Length == 3)
            {
                if (!args[2].EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Укажите путь с расширением .svg.");
                string svg = SvgPreview.Render(graph);
                using var file = new FileStream(args[2], FileMode.CreateNew);
                using var writer = new StreamWriter(file);
                writer.Write(svg);
            }
            return 0;
        }
        catch (Exception e) when (e is GraphException or JsonException or IOException
                                  or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Console.Error.WriteLine(e.Message);
            return 1;
        }
    }
}
