using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Graph.CadBridge;
using Graph.Core;
using Graph.Editing;

namespace Graph.Mcp.Server;

internal static class Program
{
    private static int Main(string[] args)
    {
        var roots = new List<string>();
        var extFiles = new List<string>();
        var extDirs = new List<string>();
        var subgraphDirs = new List<string>();
        int testDelayMs = 0;
        string? sessionPipe = null;
        string? cadPipe = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--root" && i + 1 < args.Length)
            {
                roots.Add(args[++i]);
            }
            else if (args[i] == "--ext" && i + 1 < args.Length)
            {
                extFiles.Add(args[++i]);
            }
            else if (args[i] == "--ext-dir" && i + 1 < args.Length)
            {
                extDirs.Add(args[++i]);
            }
            else if (args[i] == "--subgraphs" && i + 1 < args.Length)
            {
                subgraphDirs.Add(args[++i]);
            }
            else if (args[i] == "--session-pipe" && i + 1 < args.Length)
            {
                sessionPipe = args[++i];
            }
            else if (args[i] == "--cad-pipe" && i + 1 < args.Length)
            {
                cadPipe = args[++i];
            }
            else if (args[i] == "--test-delay-ms" && i + 1 < args.Length &&
                     int.TryParse(args[++i], out int delay) && delay is >= 0 and <= 5000)
            {
                testDelayMs = delay;
            }
            else if (args[i] is "--root" or "--ext" or "--ext-dir" or "--subgraphs" or "--test-delay-ms" or "--session-pipe" or "--cad-pipe")
            {
                Console.Error.WriteLine($"Option {args[i]} requires a valid argument.");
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

        try
        {
            foreach (string dll in extFiles)
                NodeModuleLoader.LoadAssembly(dll);
            foreach (string dir in extDirs)
                NodeModuleLoader.LoadDirectory(dir);
            foreach (string path in subgraphDirs)
            {
                if (path.EndsWith(".nvpsub.json", StringComparison.OrdinalIgnoreCase))
                    Subgraphs.LoadFile(path);
                else
                    Subgraphs.LoadDirectory(path);
            }
        }
        catch (Exception ex) when (ex is GraphException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }

        var sessionClient = !string.IsNullOrWhiteSpace(sessionPipe)
            ? new GraphSessionClient(sessionPipe)
            : null;
        var cadClient = !string.IsNullOrWhiteSpace(cadPipe)
            ? new CadBridgeClient(cadPipe)
            : null;
        var server = new McpServer(new GraphApplication(roots), Console.In, Console.Out, testDelayMs, sessionClient, cadClient);
        server.Run();
        return 0;
    }
}
