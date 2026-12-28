using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Graph.Editing;

namespace Graph.Mcp.Server;

internal static class Program
{
    private static int Main(string[] args)
    {
        var roots = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--root" && i + 1 < args.Length)
            {
                roots.Add(args[++i]);
            }
            else if (args[i] == "--root")
            {
                Console.Error.WriteLine("Option --root requires a directory path.");
                return 2;
            }
            else
            {
                Console.Error.WriteLine($"Unknown option: {args[i]}");
                return 2;
            }
        }

        if (roots.Count == 0) roots.Add(Directory.GetCurrentDirectory());

        var utf8NoBom = new UTF8Encoding(false);
        Console.InputEncoding = utf8NoBom;
        Console.OutputEncoding = utf8NoBom;

        var server = new McpServer(new GraphApplication(roots), Console.In, Console.Out);
        server.Run();
        return 0;
    }
}
