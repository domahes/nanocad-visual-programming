using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Graph.Core;

namespace Graph.Mcp.Server.Tests;

internal static class Program
{
    private static int Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        string root = Directory.GetCurrentDirectory();
        string serverDll = Path.Combine(AppContext.BaseDirectory, "Graph.Mcp.Server.dll");
        if (!File.Exists(serverDll))
            throw new FileNotFoundException("Graph.Mcp.Server.dll not found next to test binary.", serverDll);

        var psi = new ProcessStartInfo("dotnet", $"\"{serverDll}\" --root \"{root}\"")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false)
        };

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start MCP server.");
        int passed = 0;

        JsonObject Send(int id, string method, object? @params = null)
        {
            var req = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method };
            if (@params != null) req["params"] = JsonSerializer.SerializeToNode(@params);
            proc.StandardInput.WriteLine(req.ToJsonString());
            proc.StandardInput.Flush();
            string? line = proc.StandardOutput.ReadLine();
            if (line == null) throw new Exception($"Server closed stdout unexpectedly on {method}.");
            return JsonNode.Parse(line)!.AsObject();
        }

        void Notify(string method)
        {
            var note = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method };
            proc.StandardInput.WriteLine(note.ToJsonString());
            proc.StandardInput.Flush();
        }

        void Test(string name, Action run)
        {
            run();
            passed++;
            Console.WriteLine("OK  " + name);
        }

        try
        {
            int nextId = 1;

            Test("Handshake initialize + notifications/initialized + ping", () =>
            {
                var init = Send(nextId++, "initialize", new
                {
                    protocolVersion = "2026-07-28",
                    capabilities = new { },
                    clientInfo = new { name = "test-client", version = "1.0" }
                });
                var res = init["result"]!.AsObject();
                Check((string?)res["protocolVersion"] == "2026-07-28");
                Check((string?)res["serverInfo"]?["name"] == "nanocad-graph-mcp");
                Notify("notifications/initialized");
                var ping = Send(nextId++, "ping");
                Check(ping["result"] != null && ping["error"] == null);
            });

            Test("tools/list возвращает 6 стартовых инструментов", () =>
            {
                var list = Send(nextId++, "tools/list");
                var tools = list["result"]!["tools"]!.AsArray()
                    .Select(t => (string)t!["name"]!)
                    .ToHashSet(StringComparer.Ordinal);
                var expected = new[] { "node_search", "node_describe", "graph_get", "graph_validate", "graph_evaluate", "graph_preview" };
                Check(expected.All(tools.Contains) && tools.Count == 6);
            });

            Test("node_search и node_describe", () =>
            {
                var search = Send(nextId++, "tools/call", new { name = "node_search", arguments = new { category = "Геометрия" } });
                var sc = search["result"]!["structuredContent"]!;
                Check(!(bool)search["result"]!["isError"]!);
                var found = sc["nodes"]!.AsArray().Select(n => (string)n!["type"]!).ToArray();
                Check(found.SequenceEqual(new[] { "Point", "Line" }));

                var desc = Send(nextId++, "tools/call", new { name = "node_describe", arguments = new { type = "Point" } });
                var inputs = desc["result"]!["structuredContent"]!["node"]!["inputs"]!.AsArray();
                Check(inputs.Count == 2 && (string?)inputs[0]!["name"] == "x" && (string?)inputs[1]!["name"] == "y");
            });

            Test("graph_get читает examples/truss.json", () =>
            {
                var resp = Send(nextId++, "tools/call", new { name = "graph_get", arguments = new { path = "examples/truss.json" } });
                var r = resp["result"]!;
                Check(!(bool)r["isError"]!);
                var sc = r["structuredContent"]!;
                Check(sc["nodes"]!.AsArray().Count == 10 && sc["outputs"]!.AsArray().Count == 3);
            });

            Test("graph_validate: валидный файл и ошибка zero_length", () =>
            {
                var ok = Send(nextId++, "tools/call", new { name = "graph_validate", arguments = new { path = "examples/truss.json" } });
                Check((bool)ok["result"]!["structuredContent"]!["valid"]!);

                var badJson = File.ReadAllText(Path.Combine(root, "examples", "truss.json")).Replace("60", "0");
                var bad = Send(nextId++, "tools/call", new { name = "graph_validate", arguments = new { json = badJson } });
                var sc = bad["result"]!["structuredContent"]!;
                Check(!(bool)sc["valid"]!);
                Check((string?)sc["diagnostics"]![0]!["code"] == "zero_length");
                Check((string?)sc["diagnostics"]![0]!["nodeId"] == "base");
            });

            Test("graph_evaluate воспроизводит результат Graph.Cli побитово", () =>
            {
                var expected = GraphEngine.Load(Path.Combine(root, "examples", "truss.json")).Lines;
                var resp = Send(nextId++, "tools/call", new { name = "graph_evaluate", arguments = new { path = "examples/truss.json" } });
                var r = resp["result"]!;
                Check(!(bool)r["isError"]!);
                var lines = r["structuredContent"]!["lines"]!.AsArray();
                Check(lines.Count == expected.Count);
                for (int i = 0; i < expected.Count; i++)
                {
                    var actual = lines[i]!;
                    Check((string?)actual["id"] == expected[i].Id);
                    Check((double)actual["start"]!["x"]! == expected[i].Start.X);
                    Check((double)actual["start"]!["y"]! == expected[i].Start.Y);
                    Check((double)actual["end"]!["x"]! == expected[i].End.X);
                    Check((double)actual["end"]!["y"]! == expected[i].End.Y);
                }
            });

            Test("graph_preview возвращает габариты и SVG", () =>
            {
                var resp = Send(nextId++, "tools/call", new
                {
                    name = "graph_preview",
                    arguments = new { path = "examples/truss.json", includeSvg = true }
                });
                var sc = resp["result"]!["structuredContent"]!;
                Check((bool)sc["valid"]!);
                Check((double)sc["bounds"]!["width"]! == 120 && (double)sc["bounds"]!["height"]! == 35);
                Check(((string)sc["svg"]!).StartsWith("<svg", StringComparison.Ordinal));
            });

            Test("L0-L1 защита от path traversal", () =>
            {
                var resp = Send(nextId++, "tools/call", new { name = "graph_get", arguments = new { path = "../outside.json" } });
                var r = resp["result"]!;
                Check((bool)r["isError"]!);
                Check((string?)r["structuredContent"]!["error"]!["code"] == "access_denied");
            });

            Test("Неверный JSON (-32700) и неизвестный метод (-32601) не роняют сервер", () =>
            {
                proc.StandardInput.WriteLine("{broken-json");
                proc.StandardInput.Flush();
                var parseErr = JsonNode.Parse(proc.StandardOutput.ReadLine()!)!.AsObject();
                Check((int)parseErr["error"]!["code"]! == -32700);

                var methodErr = Send(nextId++, "unknown/method");
                Check((int)methodErr["error"]!["code"]! == -32601);

                var alive = Send(nextId++, "ping");
                Check(alive["result"] != null);
            });

            proc.StandardInput.Close();
            if (!proc.WaitForExit(5000))
            {
                proc.Kill();
                throw new Exception("MCP server did not exit cleanly after closing stdin.");
            }
            Check(proc.ExitCode == 0);
            Console.WriteLine($"OK  Чистое завершение процесса MCP Server (exit 0)");
            passed++;
            Console.WriteLine($"Пройдено {passed} из {passed}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("FAIL  " + ex);
            if (!proc.HasExited) proc.Kill();
            return 1;
        }
    }

    private static void Check(bool ok)
    {
        if (!ok) throw new Exception("Проверка MCP-сервера не совпала с ожидаемым.");
    }
}
