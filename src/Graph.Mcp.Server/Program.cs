using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Graph.CadBridge;
using Graph.Core;
using Graph.Editing;
using Graph.Geometry.Worker;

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
        string? httpPrefix = null;
        string? geometryWorker = null;
        string? geometryNative = null;
        string authTokenEnv = "NVP_MCP_TOKEN";
        bool allowRemote = false;
        var allowedOrigins = new List<string>();
        int maxConcurrency = 16;
        int requestTimeoutMs = 30000;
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
            else if (args[i] == "--geometry-worker" && i + 1 < args.Length)
            {
                geometryWorker = args[++i];
            }
            else if (args[i] == "--geometry-native" && i + 1 < args.Length)
            {
                geometryNative = args[++i];
            }
            else if (args[i] == "--http" && i + 1 < args.Length)
            {
                httpPrefix = args[++i];
            }
            else if (args[i] == "--auth-token-env" && i + 1 < args.Length)
            {
                authTokenEnv = args[++i];
            }
            else if (args[i] == "--allow-remote")
            {
                allowRemote = true;
            }
            else if (args[i] == "--allowed-origin" && i + 1 < args.Length)
            {
                allowedOrigins.Add(args[++i]);
            }
            else if (args[i] == "--max-concurrency" && i + 1 < args.Length &&
                     int.TryParse(args[++i], out int mc) && mc is >= 1 and <= 256)
            {
                maxConcurrency = mc;
            }
            else if (args[i] == "--request-timeout-ms" && i + 1 < args.Length &&
                     int.TryParse(args[++i], out int rt) && rt is >= 100 and <= 120000)
            {
                requestTimeoutMs = rt;
            }
            else if (args[i] == "--test-delay-ms" && i + 1 < args.Length &&
                     int.TryParse(args[++i], out int delay) && delay is >= 0 and <= 5000)
            {
                testDelayMs = delay;
            }
            else if (args[i] is "--root" or "--ext" or "--ext-dir" or "--subgraphs" or "--test-delay-ms"
                     or "--session-pipe" or "--cad-pipe" or "--geometry-worker" or "--geometry-native" or "--http" or "--auth-token-env"
                     or "--allowed-origin" or "--max-concurrency" or "--request-timeout-ms")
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
        IGeometryKernel? configuredKernel = null;
        try
        {
            if (geometryNative != null && geometryWorker == null)
                throw new GeometryKernelException("invalid_worker_configuration", "--geometry-native requires --geometry-worker.");
            if (geometryWorker != null)
            {
                if (geometryNative != null && !File.Exists(Path.GetFullPath(geometryNative)))
                    throw new GeometryKernelException("kernel_unavailable", "Configured geometry native bridge is missing.");
                configuredKernel = new GeometryWorkerKernel(geometryWorker, geometryNative);
            }
        }
        catch (Exception ex) when (ex is GeometryKernelException or ArgumentException or IOException)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }
        using var geometryKernel = configuredKernel;
        var server = new McpServer(new GraphApplication(roots), Console.In, Console.Out, testDelayMs, sessionClient, cadClient, geometryKernel);
        if (!string.IsNullOrWhiteSpace(httpPrefix))
        {
            string? token = Environment.GetEnvironmentVariable(authTokenEnv);
            if (string.IsNullOrWhiteSpace(token) || token.Length < 8)
            {
                Console.Error.WriteLine($"HTTP mode requires a token (>= 8 chars) in environment variable '{authTokenEnv}'.");
                return 2;
            }
            try
            {
                using var httpHost = new McpHttpHost(server, new McpHttpOptions(
                    httpPrefix, token, allowedOrigins, allowRemote, maxConcurrency,
                    GraphEngine.MaxFileBytes, requestTimeoutMs));
                httpHost.Start();
                Console.Error.WriteLine($"MCP Streamable HTTP listening on {httpHost.ListenPrefix} (authEnv={authTokenEnv}, maxConcurrency={maxConcurrency})");
                var stopEvent = new System.Threading.ManualResetEventSlim(false);
                Console.CancelKeyPress += (_, e) => { e.Cancel = true; stopEvent.Set(); };
                AppDomain.CurrentDomain.ProcessExit += (_, _) => stopEvent.Set();
                stopEvent.Wait();
                return 0;
            }
            catch (Exception ex) when (ex is ArgumentException or System.Net.HttpListenerException)
            {
                Console.Error.WriteLine($"HTTP startup failed: {ex.Message}");
                return 2;
            }
        }
        server.Run();
        return 0;
    }
}
