using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Graph.CadBridge;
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

        using var proc = StartServer(serverDll, root);
        int passed = 0;

        void SendRaw(Process p, int id, string method, object? @params = null)
        {
            var req = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method };
            if (@params != null) req["params"] = JsonSerializer.SerializeToNode(@params);
            p.StandardInput.WriteLine(req.ToJsonString());
            p.StandardInput.Flush();
        }

        void Notify(Process p, string method, object? @params = null)
        {
            var note = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method };
            if (@params != null) note["params"] = JsonSerializer.SerializeToNode(@params);
            p.StandardInput.WriteLine(note.ToJsonString());
            p.StandardInput.Flush();
        }

        JsonObject ReadNext(Process p, string context)
        {
            string? line = p.StandardOutput.ReadLine();
            if (line == null) throw new Exception($"Server closed stdout unexpectedly on {context}.");
            return JsonNode.Parse(line)!.AsObject();
        }

        JsonObject Send(int id, string method, object? @params = null)
        {
            SendRaw(proc, id, method, @params);
            return ReadNext(proc, method);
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
            string loadedDocId = "";

            Test("Handshake initialize объявляет tools, resources и prompts", () =>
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
                Check((string?)res["serverInfo"]?["version"] == "1.0.0");
                var caps = res["capabilities"]!.AsObject();
                Check(caps["tools"] != null && caps["resources"] != null && caps["prompts"] != null);
                Notify(proc, "notifications/initialized");
                var ping = Send(nextId++, "ping");
                Check(ping["result"] != null && ping["error"] == null);
            });

            Test("tools/list возвращает 10 инструментов без автономного accept и схему команд", () =>
            {
                var list = Send(nextId++, "tools/list");
                var tools = list["result"]!["tools"]!.AsArray()
                    .Select(t => (string)t!["name"]!)
                    .ToHashSet(StringComparer.Ordinal);
                var expected = new[]
                {
                    "node_search", "node_describe", "graph_get", "graph_validate",
                    "graph_evaluate", "graph_preview", "graph_propose_changes",
                    "graph_compare", "graph_reject_proposal", "graph_generate_proposal"
                };
                Check(expected.All(tools.Contains) && tools.Count == 10);
                Check(!tools.Contains("graph_accept_proposal"));
                var proposal = list["result"]!["tools"]!.AsArray().Single(t => (string?)t!["name"] == "graph_propose_changes");
                var commands = proposal!["inputSchema"]!["properties"]!["commands"]!["items"]!["oneOf"]!.AsArray()
                    .ToDictionary(c => (string)c!["properties"]!["op"]!["const"]!);
                Check((string?)commands["setBoolean"]!["properties"]!["value"]!["type"] == "boolean");
                Check((string?)commands["setString"]!["properties"]!["value"]!["type"] == "string");
            });

            Test("node_search и node_describe", () =>
            {
                var search = Send(nextId++, "tools/call", new { name = "node_search", arguments = new { category = "Геометрия" } });
                var sc = search["result"]!["structuredContent"]!;
                Check(!(bool)search["result"]!["isError"]!);
                var found = sc["nodes"]!.AsArray().Select(n => (string)n!["type"]!).ToArray();
                Check(found.Contains("Point") && found.Contains("Line") && found.Contains("Circle") && found.Contains("Polyline"));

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
                loadedDocId = (string)sc["documentId"]!;
            });

            Test("resources/list, templates/list и resources/read (статические и динамические)", () =>
            {
                var list = Send(nextId++, "resources/list");
                var uris = list["result"]!["resources"]!.AsArray().Select(r => (string)r!["uri"]!).ToList();
                Check(uris.Contains("graph://catalog/nodes"));
                Check(uris.Contains("graph://schema/version/1"));
                Check(uris.Contains("graph://examples/truss"));
                Check(uris.Contains($"graph://documents/{loadedDocId}"));
                Check(uris.Contains($"graph://documents/{loadedDocId}/diagnostics"));

                var tpls = Send(nextId++, "resources/templates/list");
                Check(tpls["result"]!["resourceTemplates"]!.AsArray().Count == 2);

                var cat = Send(nextId++, "resources/read", new { uri = "graph://catalog/nodes" });
                Check(((string)cat["result"]!["contents"]![0]!["text"]!).Contains("\"Point\""));

                var schema = Send(nextId++, "resources/read", new { uri = "graph://schema/version/1" });
                Check(((string)schema["result"]!["contents"]![0]!["text"]!).Contains("draft/2020-12"));

                var diag = Send(nextId++, "resources/read", new { uri = $"graph://documents/{loadedDocId}/diagnostics" });
                Check(((string)diag["result"]!["contents"]![0]!["text"]!).Contains("\"valid\": true"));

                var missing = Send(nextId++, "resources/read", new { uri = "graph://unknown/x" });
                Check((int)missing["error"]!["code"]! == -32002);
            });

            Test("Схема JSON v1 описывает все типы и обязательные входы из каталога", () =>
            {
                var response = Send(nextId++, "resources/read", new { uri = "graph://schema/version/1" });
                var schema = JsonNode.Parse((string)response["result"]!["contents"]![0]!["text"]!)!;
                var variants = schema["properties"]!["nodes"]!["items"]!["oneOf"]!.AsArray()
                    .ToDictionary(v => (string)v!["properties"]!["type"]!["const"]!);
                Check(variants.Count == NodeCatalog.All.Count);
                foreach (var node in NodeCatalog.All)
                {
                    var variant = variants[node.Type]!;
                    Check(!(bool)variant["additionalProperties"]!);
                    var props = variant["properties"]!.AsObject();
                    var required = variant["required"]!.AsArray().Select(n => (string)n!).ToHashSet();
                    if (node.HasNumericValue || node.HasBooleanValue || node.HasStringValue)
                    {
                        Check(required.SetEquals(props.Select(p => p.Key)) && required.Contains("id") && required.Contains("type"));
                        string expectedType = node.HasNumericValue ? "number" : node.HasBooleanValue ? "boolean" : "string";
                        Check((string?)props["value"]!["type"] == expectedType && props["inputs"] == null);
                        continue;
                    }
                    if (ManualNodeSettings.IsManual(node.Type))
                    {
                        Check(required.SetEquals(props.Select(p => p.Key)) && required.Contains("id") && required.Contains("type"));
                        Check(props["manual"] != null && props["inputs"] == null && props["value"] == null);
                        continue;
                    }
                    Check(required.SetEquals(new[] { "id", "type", "inputs" }));
                    Check(props["lacing"] != null && props["inputLevels"] != null);
                    var inputs = props["inputs"]!;
                    Check(!(bool)inputs["additionalProperties"]! && props["value"] == null);
                    var ports = NodeCatalog.Ports(node.Type);
                    Check(inputs["required"]!.AsArray().Select(n => (string)n!).ToHashSet().SetEquals(ports));
                    Check(inputs["properties"]!.AsObject().Count == ports.Count);
                    Check(ports.All(port => (string?)inputs["properties"]![port]!["type"] == "string"));
                }
            });

            Test("prompts/list и prompts/get", () =>
            {
                var list = Send(nextId++, "prompts/list");
                var names = list["result"]!["prompts"]!.AsArray().Select(p => (string)p!["name"]!).ToArray();
                Check(names.SequenceEqual(new[] { "explain_graph", "debug_graph", "create_parametric_graph" }));

                var create = Send(nextId++, "prompts/get", new
                {
                    name = "create_parametric_graph",
                    arguments = new { goal = "ферма 12 м с 4 секциями" }
                });
                string text = (string)create["result"]!["messages"]![0]!["content"]!["text"]!;
                Check(text.Contains("ферма 12 м") && text.Contains("Line"));
                Check(text.Contains("value (boolean)") && text.Contains("value (string)"));
                Check(text.Contains("graph://schema/version/1") && !text.Contains("только Line"));
                Check(text.Contains(string.Join(", ", NodeCatalog.Types.Where(NodeCatalog.IsOutputType))));

                var explain = Send(nextId++, "prompts/get", new
                {
                    name = "explain_graph",
                    arguments = new { path = "examples/truss.json" }
                });
                Check(((string)explain["result"]!["messages"]![0]!["content"]!["text"]!).Contains("leftSlope"));

                var bad = Send(nextId++, "prompts/get", new { name = "create_parametric_graph" });
                Check((int)bad["error"]!["code"]! == -32602);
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

            Test("graph_evaluate с notifications/progress совпадает с Graph.Cli побитово", () =>
            {
                var expected = GraphEngine.Load(Path.Combine(root, "examples", "truss.json")).Lines;
                int reqId = nextId++;
                SendRaw(proc, reqId, "tools/call", new
                {
                    name = "graph_evaluate",
                    arguments = new { path = "examples/truss.json" },
                    _meta = new { progressToken = "eval-1" }
                });

                var progress = new List<JsonObject>();
                JsonObject? response = null;
                while (response == null)
                {
                    var msg = ReadNext(proc, "graph_evaluate+progress");
                    if ((string?)msg["method"] == "notifications/progress")
                        progress.Add(msg);
                    else if (msg["id"] != null && (int)msg["id"]! == reqId)
                        response = msg;
                }

                Check(progress.Count == 10);
                for (int i = 0; i < 10; i++)
                {
                    var pr = progress[i]["params"]!;
                    Check((string?)pr["progressToken"] == "eval-1");
                    Check((int)pr["progress"]! == i + 1 && (int)pr["total"]! == 10);
                }

                var r = response["result"]!;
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

            Test("graph_preview сохраняет все четыре типа геометрии и границы отдельной дуги", () =>
            {
                var graph = JsonNode.Parse(File.ReadAllText(Path.Combine(root, "examples", "mixed-geometry.json")))!;
                JsonNode Preview() => Send(nextId++, "tools/call", new
                {
                    name = "graph_preview",
                    arguments = new { json = graph.ToJsonString(), includeSvg = true }
                })["result"]!["structuredContent"]!;
                var mixed = Preview();
                Check((bool)mixed["valid"]!);
                foreach (var field in new[] { "lines", "circles", "arcs", "polylines" })
                    Check(mixed[field]!.AsArray().Count == 1);
                string svg = (string)mixed["svg"]!;
                foreach (var tag in new[] { "line", "circle", "path", "polyline" })
                    Check(svg.Contains("<" + tag + " "));

                graph["outputs"] = new JsonArray("quarter");
                var bounds = Preview()["bounds"]!;
                Check((double)bounds["minX"]! == 20 && (double)bounds["minY"]! == 20);
                Check((double)bounds["width"]! == 10 && (double)bounds["height"]! == 10);
            });

            Test("graph_propose_changes (diff + защита ревизии) и graph_generate_proposal", () =>
            {
                var prop = Send(nextId++, "tools/call", new
                {
                    name = "graph_propose_changes",
                    arguments = new
                    {
                        documentId = loadedDocId,
                        baseRevision = 0,
                        commands = new object[]
                        {
                            new { op = "setNumber", id = "half", value = 80 }
                        }
                    }
                });
                var psc = prop["result"]!["structuredContent"]!;
                Check(!(bool)prop["result"]!["isError"]! && (bool)psc["valid"]!);
                Check((string?)psc["status"] == "pending");
                Check(GraphEngine.Evaluate((string)psc["graphJson"]!).Lines.Last().End.X == 160);
                Check((double)psc["bounds"]!["width"]! == 160);
                Check((string?)psc["diff"]!["modifiedNodes"]![0]! == "half");
                Check((int)psc["geometry"]!["after"]!["lines"]! == 3);

                string propId = (string)psc["proposalId"]!;
                var rej = Send(nextId++, "tools/call", new
                {
                    name = "graph_reject_proposal",
                    arguments = new { proposalId = propId }
                });
                Check(!(bool)rej["result"]!["isError"]! && (string?)rej["result"]!["structuredContent"]!["status"] == "rejected");

                var cmp = Send(nextId++, "tools/call", new
                {
                    name = "graph_compare",
                    arguments = new { beforePath = "examples/truss.json", afterPath = "examples/parametric-truss.json" }
                });
                var csc = cmp["result"]!["structuredContent"]!;
                Check(!(bool)cmp["result"]!["isError"]!);
                Check((int)csc["geometry"]!["before"]!["lines"]! == 3 && (int)csc["geometry"]!["after"]!["lines"]! == 13);

                var stale = Send(nextId++, "tools/call", new
                {
                    name = "graph_propose_changes",
                    arguments = new
                    {
                        documentId = loadedDocId,
                        baseRevision = 99,
                        commands = new object[] { new { op = "setNumber", id = "half", value = 80 } }
                    }
                });
                Check((bool)stale["result"]!["isError"]! && (string?)stale["result"]!["structuredContent"]!["error"]!["code"] == "stale_revision");

                var gen = Send(nextId++, "tools/call", new
                {
                    name = "graph_generate_proposal",
                    arguments = new { description = "Создай ферму пролётом 12 м высотой 1.5 м с 8 секциями" }
                });
                var gsc = gen["result"]!["structuredContent"]!;
                Check(!(bool)gen["result"]!["isError"]! && (string?)gsc["templateUsed"] == "parametric_truss");
                Check((int)gsc["evaluation"]!["lines"]!.AsArray().Count == 25);
                Check((double)gsc["bounds"]!["width"]! == 12000);
            });

            Test("graph_propose_changes принимает типизированные value и отклоняет неверные значения", () =>
            {
                JsonNode Propose(params object[] commands) => Send(nextId++, "tools/call", new
                {
                    name = "graph_propose_changes",
                    arguments = new { documentId = loadedDocId, baseRevision = 0, commands }
                })["result"]!;

                var result = Propose(
                    new { op = "addNode", id = "flag", type = "Boolean", value = true },
                    new { op = "addNode", id = "label", type = "String", value = "Высота" },
                    new { op = "setString", id = "label", value = "" },
                    new { op = "addNode", id = "height", type = "If" },
                    new { op = "connect", source = "flag", target = "height", port = "cond" },
                    new { op = "connect", source = "half", target = "height", port = "then" },
                    new { op = "connect", source = "rise", target = "height", port = "else" },
                    new { op = "connect", source = "height", target = "top", port = "y" });
                Check((bool)result["structuredContent"]!["valid"]!);
                Check((double)result["structuredContent"]!["bounds"]!["height"]! == 60);

                var legacy = Propose(
                    new { op = "addNode", id = "flag", type = "Boolean", boolValue = true },
                    new { op = "addNode", id = "label", type = "String", stringValue = "Текст" },
                    new { op = "setBoolean", id = "flag", value = false });
                Check((bool)legacy["structuredContent"]!["valid"]!);

                foreach (var bad in new object[]
                {
                    new { op = "addNode", id = "x", type = "Boolean", value = "true" },
                    new { op = "addNode", id = "x", type = "String", value = false },
                    new { op = "addNode", id = "x", type = "Boolean", boolValue = true, value = false },
                    new { op = "setString", id = "x" },
                    new { op = "setBoolean", id = "x", value = 1 },
                    new { op = "setNumber", id = "half", value = "0" },
                    new { op = "setOutput", id = "base" }
                })
                {
                    var invalid = Propose(bad);
                    Check((bool)invalid["isError"]! && (string?)invalid["structuredContent"]!["error"]!["code"] == "invalid_arguments");
                }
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
                var parseErr = ReadNext(proc, "parse error");
                Check((int)parseErr["error"]!["code"]! == -32700);

                var methodErr = Send(nextId++, "unknown/method");
                Check((int)methodErr["error"]!["code"]! == -32601);

                var alive = Send(nextId++, "ping");
                Check(alive["result"] != null);
            });

            Test("notifications/cancelled отменяет долгий вызов со структурированной ошибкой", () =>
            {
                using var slow = StartServer(serverDll, root, "--test-delay-ms 40");
                try
                {
                    SendRaw(slow, 1, "initialize", new
                    {
                        protocolVersion = "2026-07-28",
                        capabilities = new { },
                        clientInfo = new { name = "cancel-client", version = "1.0" }
                    });
                    Check(ReadNext(slow, "slow init")["result"] != null);
                    Notify(slow, "notifications/initialized");

                    SendRaw(slow, 50, "tools/call", new
                    {
                        name = "graph_evaluate",
                        arguments = new { path = "examples/truss.json" },
                        _meta = new { progressToken = "cancel-1" }
                    });

                    bool cancelledSent = false;
                    JsonObject? cancelResp = null;
                    while (cancelResp == null)
                    {
                        var msg = ReadNext(slow, "slow eval");
                        if ((string?)msg["method"] == "notifications/progress" && !cancelledSent)
                        {
                            Notify(slow, "notifications/cancelled", new { requestId = 50, reason = "test cancel" });
                            cancelledSent = true;
                        }
                        else if (msg["id"] != null && (int)msg["id"]! == 50)
                        {
                            cancelResp = msg;
                        }
                    }

                    Check(cancelledSent);
                    Check((bool)cancelResp["result"]!["isError"]!);
                    Check((string?)cancelResp["result"]!["structuredContent"]!["error"]!["code"] == "cancelled");

                    SendRaw(slow, 51, "ping");
                    Check(ReadNext(slow, "slow ping")["result"] != null);

                    slow.StandardInput.Close();
                    Check(slow.WaitForExit(5000) && slow.ExitCode == 0);
                }
                finally
                {
                    if (!slow.HasExited) slow.Kill();
                }
            });

            Test("cad_plan_changes передаёт 3D/BIM-сущности из frame-2floor.json", () =>
            {
                string pipeName = "nvp-test-3d-" + Guid.NewGuid().ToString("N");
                var inner = new FakeCadReadAdapter();
                inner.AddDocument(
                    "doc-3d-test",
                    "Test3D.dwg",
                    new[] { new CadLayerInfo("0", false, false, false, 7) },
                    Array.Empty<CadEntitySnapshot>(),
                    makeActive: true,
                    bind: true);
                var adapter = new CapturingCadSyncAdapter(inner);
                using var cadServer = new CadBridgeServer(adapter, pipeName);
                cadServer.Start();

                using var cadMcp = StartServer(serverDll, root, $"--cad-pipe \"{pipeName}\"");
                try
                {
                    SendRaw(cadMcp, 1, "initialize", new
                    {
                        protocolVersion = "2025-11-25",
                        capabilities = new { },
                        clientInfo = new { name = "test-3d-client", version = "1.0" }
                    });
                    var initResp = ReadNext(cadMcp, "cad initialize");
                    Check(initResp["error"] == null);
                    Notify(cadMcp, "notifications/initialized");

                    SendRaw(cadMcp, 2, "tools/call", new
                    {
                        name = "cad_plan_changes",
                        arguments = new
                        {
                            path = "examples/3d/frame-2floor.json",
                            graphKey = "test-frame"
                        }
                    });
                    var planResp = ReadNext(cadMcp, "cad_plan_changes");
                    Check(planResp["error"] == null);
                    Check(!(bool)planResp["result"]!["isError"]!);
                    var sc = planResp["result"]!["structuredContent"]!;
                    Check((int)sc["createCount"]! == 4);
                    Check((int)sc["conflictCount"]! == 0);

                    var captured = adapter.LastPlannedEntities;
                    Check(captured.Count == 4);
                    Check(captured.Count(e => e.Type == "Box3D" && e.Layer == "BIM_Columns" && e.Bim?.Category == "Column") == 2);
                    Check(captured.Count(e => e.Type == "Extrusion3D" && e.Layer == "BIM_Slabs" && e.Bim?.Category == "Slab") == 1);
                    Check(captured.Count(e => e.Type == "Line3D" && e.Layer == "BIM_Braces" && e.Bim?.Category == "Brace") == 1);

                    cadMcp.StandardInput.Close();
                    Check(cadMcp.WaitForExit(5000) && cadMcp.ExitCode == 0);
                }
                finally
                {
                    if (!cadMcp.HasExited) cadMcp.Kill();
                }
            });

            proc.StandardInput.Close();
            if (!proc.WaitForExit(5000))
            {
                proc.Kill();
                throw new Exception("MCP server did not exit cleanly after closing stdin.");
            }
            Check(proc.ExitCode == 0);
            Console.WriteLine("OK  Чистое завершение процесса MCP Server (exit 0)");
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

    private static Process StartServer(string serverDll, string root, string extraArgs = "")
    {
        var args = string.IsNullOrEmpty(extraArgs)
            ? $"\"{serverDll}\" --root \"{root}\""
            : $"\"{serverDll}\" --root \"{root}\" {extraArgs}";
        var psi = new ProcessStartInfo("dotnet", args)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false)
        };
        return Process.Start(psi) ?? throw new InvalidOperationException("Failed to start MCP server.");
    }

    private static void Check(bool ok)
    {
        if (!ok) throw new Exception("Проверка MCP-сервера не совпала с ожидаемым.");
    }

    private sealed class CapturingCadSyncAdapter : ICadReadAdapter, ICadSyncAdapter
    {
        private readonly FakeCadReadAdapter _inner;
        public IReadOnlyList<CadSyncEntity> LastPlannedEntities { get; private set; } = Array.Empty<CadSyncEntity>();

        public CapturingCadSyncAdapter(FakeCadReadAdapter inner) => _inner = inner;

        public CadPingInfo Ping() => _inner.Ping();
        public CadDocumentInfo GetDocument(string? expectedDocumentId) => _inner.GetDocument(expectedDocumentId);
        public IReadOnlyList<CadLayerInfo> GetLayers(string? expectedDocumentId) => _inner.GetLayers(expectedDocumentId);
        public CadSelectionSnapshot GetSelection(string? expectedDocumentId, bool includeModelWhenEmpty) => _inner.GetSelection(expectedDocumentId, includeModelWhenEmpty);
        public CadBindingStoreState GetBindings(string? expectedDocumentId) => _inner.GetBindings(expectedDocumentId);

        public CadChangePlan PlanChanges(string? expectedDocumentId, string graphKey, long graphRevision, IReadOnlyList<CadSyncEntity> entities)
        {
            LastPlannedEntities = entities.ToArray();
            return _inner.PlanChanges(expectedDocumentId, graphKey, graphRevision, entities);
        }

        public CadApplyRequestStatus RequestApply(string? expectedDocumentId, string requestId, string graphKey, long graphRevision, IReadOnlyList<CadSyncEntity> entities, bool overwriteConflicts = false) =>
            _inner.RequestApply(expectedDocumentId, requestId, graphKey, graphRevision, entities, overwriteConflicts);
    }
}
