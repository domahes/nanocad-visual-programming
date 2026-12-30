using System;
using System.Collections.Generic;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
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
                Check((string?)res["serverInfo"]?["version"] == "2.0.0");
                var caps = res["capabilities"]!.AsObject();
                Check(caps["tools"] != null && caps["resources"] != null && caps["prompts"] != null);
                Notify(proc, "notifications/initialized");
                var ping = Send(nextId++, "ping");
                Check(ping["result"] != null && ping["error"] == null);
            });

            Test("tools/list возвращает 18 инструментов без автономного accept и схему команд", () =>
            {
                var list = Send(nextId++, "tools/list");
                var tools = list["result"]!["tools"]!.AsArray()
                    .Select(t => (string)t!["name"]!)
                    .ToHashSet(StringComparer.Ordinal);
                var expected = new[]
                {
                    "node_search", "node_describe", "graph_get", "graph_validate",
                    "graph_evaluate", "graph_preview", "graph_propose_changes",
                    "graph_compare", "graph_reject_proposal", "graph_generate_proposal",
                    "table_from_bim", "table_export_proposal", "packages_list", "packages_discover", "graph_sweep", "graph_diagnose_fix", "geometry_export_proposal", "geometry_clash"
                };
                Check(expected.All(tools.Contains) && tools.Count == expected.Length);
                Check(!tools.Contains("cad_live_sync") && !tools.Contains("table_export") && !tools.Contains("packages_install"));
                foreach (var tool in list["result"]!["tools"]!.AsArray())
                {
                    Check((string?)tool!["outputSchema"]!["type"] == "object");
                    Check(tool["annotations"]?["readOnlyHint"] != null);
                }
                Check(!tools.Contains("graph_accept_proposal"));
                var proposal = list["result"]!["tools"]!.AsArray().Single(t => (string?)t!["name"] == "graph_propose_changes");
                var commands = proposal!["inputSchema"]!["properties"]!["commands"]!["items"]!["oneOf"]!.AsArray()
                    .ToDictionary(c => (string)c!["properties"]!["op"]!["const"]!);
                Check((string?)commands["setBoolean"]!["properties"]!["value"]!["type"] == "boolean");
                Check((string?)commands["setString"]!["properties"]!["value"]!["type"] == "string");
                Check(commands["setLacing"]!["properties"]!["lacing"]!["enum"]!.AsArray().Count == 4);
                Check(commands["setInputLevel"]!["properties"]!["level"]!["type"]!.AsArray().Any(x => (string?)x == "null"));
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
                        Check(required.SetEquals(props.Select(p => p.Key).Where(k => k != "frozen")) && props["frozen"] != null && required.Contains("id") && required.Contains("type"));
                        string expectedType = node.HasNumericValue ? "number" : node.HasBooleanValue ? "boolean" : "string";
                        Check((string?)props["value"]!["type"] == expectedType && props["inputs"] == null);
                        continue;
                    }
                    if (ManualNodeSettings.IsManual(node.Type))
                    {
                        Check(required.SetEquals(props.Select(p => p.Key).Where(k => k != "frozen")) && props["frozen"] != null && required.Contains("id") && required.Contains("type"));
                        Check(props["manual"] != null && props["inputs"] == null && props["value"] == null);
                        continue;
                    }
                    Check(required.SetEquals(new[] { "id", "type", "inputs" }));
                    Check(props["lacing"] != null && props["inputLevels"] != null && props["frozen"] != null);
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

            Test("MCP v2.1: контролы, Formula, Lacing и List@Level", () =>
            {
                JsonNode Propose(params object[] commands) => Send(nextId++, "tools/call", new
                {
                    name = "graph_propose_changes",
                    arguments = new { documentId = loadedDocId, baseRevision = 0, commands }
                })["result"]!;
                var result = Propose(
                    new { op = "addNode", id = "slider", type = "NumberSlider", value = 12.5 },
                    new { op = "addNode", id = "integer", type = "IntegerSlider", value = 3 },
                    new { op = "addNode", id = "toggle", type = "Toggle", value = true },
                    new { op = "addNode", id = "layer", type = "LayerPicker", value = "BIM" },
                    new { op = "addNode", id = "drop", type = "Dropdown", value = "Steel" },
                    new { op = "addNode", id = "code", type = "CodeBlock", value = "2+3" },
                    new { op = "addNode", id = "expr", type = "String", value = "x+y" },
                    new { op = "addNode", id = "formula", type = "Formula" },
                    new { op = "connect", source = "expr", target = "formula", port = "expr" },
                    new { op = "connect", source = "slider", target = "formula", port = "x" },
                    new { op = "connect", source = "integer", target = "formula", port = "y" },
                    new { op = "connect", source = "formula", target = "top", port = "y" },
                    new { op = "setLacing", id = "top", lacing = "shortest" },
                    new { op = "setInputLevel", id = "top", port = "y", level = 1, keepListStructure = false });
                Check(!(bool)result["isError"]! && (bool)result["structuredContent"]!["valid"]!);
                var graph = JsonNode.Parse((string)result["structuredContent"]!["graphJson"]!)!;
                var top = graph["nodes"]!.AsArray().Single(n => (string?)n!["id"] == "top")!;
                Check((string?)top["lacing"] == "shortest" && (int?)top["inputLevels"]!["y"]!["level"] == 1);
                Check(Math.Abs(GraphEngine.Evaluate(graph.ToJsonString()).Lines.Max(l => Math.Max(l.Start.Y,l.End.Y))-15.5)<1e-8);
                var clear = Propose(new { op = "setInputLevel", id = "top", port = "y", level = 1 },
                    new { op = "setInputLevel", id = "top", port = "y", level = (int?)null });
                Check((bool)clear["structuredContent"]!["valid"]!);
                var clean = JsonNode.Parse((string)clear["structuredContent"]!["graphJson"]!)!;
                Check(clean["nodes"]!.AsArray().Single(n => (string?)n!["id"] == "top")!["inputLevels"] == null);
                foreach (var bad in new object[]
                {
                    new { op = "addNode", id = "bad", type = "Toggle", value = "true" },
                    new { op = "addNode", id = "bad", type = "CodeBlock", value = 42 },
                    new { op = "addNode", id = "bad", type = "Formula", value = "x+y" },
                    new { op = "setLacing", id = "top", lacing = "unknown" },
                    new { op = "setInputLevel", id = "top", port = "y", level = 4 },
                    new { op = "setInputLevel", id = "top", port = "y" },
                    new { op = "setInputLevel", id = "top", port = "y", level = 1, keepListStructure = 42 }
                }) Check((bool)Propose(bad)["isError"]!);
            });

            Test("MCP v2.1: инкрементальный кэш, повтор и изменение конуса", () =>
            {
                JsonNode Eval(object arguments) => Send(nextId++, "tools/call", new { name = "graph_evaluate", arguments })["result"]!["structuredContent"]!;
                var first = Eval(new { path = "examples/truss.json", useCache = true });
                var second = Eval(new { path = "examples/truss.json", useCache = true });
                Check((int)first["computedNodeCount"]! == 10 && (int)second["cachedNodeCount"]! == 10);
                var source = JsonNode.Parse(File.ReadAllText(Path.Combine(root,"examples","truss.json")))!;
                source["nodes"]!.AsArray().Single(n => (string?)n!["id"] == "half")!["value"] = 80;
                var third = Eval(new { json = source.ToJsonString(), useCache = true });
                Check((int)third["cachedNodeCount"]! > 0 && (int)third["computedNodeCount"]! > 0);
                Check((double)third["lines"]![2]!["end"]!["x"]! == 160);
            });

            Test("MCP v2.1: v1.6 сущности, честная оценка тел и растровый PNG", () =>
            {
                string json = EngineeringGraph();
                var response = Send(nextId++, "tools/call", new { name = "graph_evaluate", arguments = new { json } });
                var sc = response["result"]!["structuredContent"]!;
                Check((bool)sc["valid"]! && (bool)sc["hasEstimatedVolumes"]!);
                Check(sc["splines"]!.AsArray().Count == 1 && sc["arcs3D"]!.AsArray().Count == 1);
                Check(sc["solids3D"]!.AsArray().Count == 5 && sc["texts"]!.AsArray().Count == 2);
                Check(sc["dimensions"]!.AsArray().Count == 1 && sc["hatches"]!.AsArray().Count == 1 && sc["blocks"]!.AsArray().Count == 1);
                var loft = sc["solids3D"]!.AsArray().Single(n => (string?)n!["operation"] == "Loft")!;
                Check(loft["profileB"]!.AsArray().Count == 32 && (double)loft["elevationB"]! == 10);
                var sweep = sc["solids3D"]!.AsArray().Single(n => (string?)n!["operation"] == "Sweep")!;
                Check(sweep["spine"]!.AsArray().Count == 2);
                var preview = Send(nextId++, "tools/call", new { name = "graph_preview", arguments = new { json, includePng = true } })["result"]!;
                Check((string?)preview["structuredContent"]!["pngRenderMode"] == "wireframe_approximation");
                var png = preview["content"]!.AsArray().Single(x => (string?)x!["type"] == "image")!;
                Check((string?)png["mimeType"] == "image/png");
                CheckRaster(Convert.FromBase64String((string)png["data"]!), expectedRed: 209);
                var trussPng = Send(nextId++, "tools/call", new { name = "graph_preview", arguments = new { path = "examples/truss.json", includePng = true } })["result"]!["content"]!.AsArray().Single(x => (string?)x!["type"] == "image")!;
                CheckRaster(Convert.FromBase64String((string)trussPng["data"]!), expectedRed: 35);
            });

            Test("MCP v2.1: спецификация и L2 предложение без записи", () =>
            {
                string json = EngineeringGraph();
                var spec = Send(nextId++, "tools/call", new { name = "table_from_bim", arguments = new { json } })["result"]!;
                Check(!(bool)spec["isError"]! && spec["structuredContent"]!["table"]!["rows"]!.AsArray().Count > 0);
                string outputPath = Path.Combine(root, ".mcp-proposal-"+Guid.NewGuid().ToString("N"), "spec.xlsx");
                var proposal = Send(nextId++, "tools/call", new { name = "table_export_proposal", arguments = new { json, outputPath } })["result"]!;
                var sc = proposal["structuredContent"]!;
                Check(!(bool)proposal["isError"]! && (bool)sc["approvalRequired"]! && !(bool)sc["written"]!);
                Check(((string)sc["tableSha256"]!).Length == 64 && !Directory.Exists(Path.GetDirectoryName(outputPath)));
                var attempt = Send(nextId++, "tools/call", new { name = "table_export_proposal", arguments = new { json, outputPath, approve = true } })["result"]!;
                Check((bool)attempt["isError"]! && !File.Exists(outputPath));
                var outside = Send(nextId++, "tools/call", new { name = "table_export_proposal", arguments = new { json, outputPath = "../outside.xlsx" } })["result"]!;
                Check((bool)outside["isError"]! && (string?)outside["structuredContent"]!["error"]!["code"] == "access_denied");
            });

            Test("MCP v2.1: пакеты читаются без загрузки, проверяются SHA-256 и границы каталога", () =>
            {
                string path = Path.Combine(root, ".mcp-pkg-"+Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(path);
                try
                {
                    string dll = Path.Combine(path,"module.dll");
                    File.WriteAllBytes(dll,new byte[]{1,2,3,4});
                    var manifest = new PackageManifest(1,"test.fixture","Fixture","1.0.0",NodeModuleLoader.SupportedContractVersion,
                        "module.dll",PackageManifest.ComputeFileSha256(dll));
                    File.WriteAllText(Path.Combine(path, PackageManifest.FileName),JsonSerializer.Serialize(manifest));
                    File.WriteAllText(Path.Combine(path,"installed-packages.json"),"[]");
                    var list = Send(nextId++, "tools/call", new { name = "packages_list", arguments = new { path } })["result"]!;
                    Check(!(bool)list["isError"]! && list["structuredContent"]!["packages"]!.AsArray().Count == 0);
                    var found = Send(nextId++, "tools/call", new { name = "packages_discover", arguments = new { path } })["result"]!;
                    Check(!(bool)found["isError"]! && (bool)found["structuredContent"]!["packages"]![0]!["integrityVerified"]!);
                    Check((string?)found["structuredContent"]!["packages"]![0]!["manifest"]!["id"] == "test.fixture");
                    File.WriteAllBytes(dll,new byte[]{7,8});
                    var altered = Send(nextId++, "tools/call", new { name = "packages_discover", arguments = new { path } })["result"]!;
                    Check((bool)altered["isError"]! && (string?)altered["structuredContent"]!["error"]!["code"] == "integrity_error");
                    var outside = Send(nextId++, "tools/call", new { name = "packages_discover", arguments = new { path = ".." } })["result"]!;
                    Check((bool)outside["isError"]! && (string?)outside["structuredContent"]!["error"]!["code"] == "access_denied");
                    if (!OperatingSystem.IsWindows())
                    {
                        string symlink = Path.Combine(path, "escape");
                        Directory.CreateSymbolicLink(symlink, Path.GetDirectoryName(root)!);
                        var linked = Send(nextId++, "tools/call", new { name = "packages_list", arguments = new { path = symlink } })["result"]!;
                        Check((bool)linked["isError"]! && (string?)linked["structuredContent"]!["error"]!["code"] == "access_denied");
                    }
                }
                finally { Directory.Delete(path, true); }
            });

            Test("MCP v2.1: roots/list является запросом сервера, не расширяет разрешённые корни", () =>
            {
                using var rooted = StartServer(serverDll,root);
                try
                {
                    SendRaw(rooted,1,"initialize",new { protocolVersion="2025-11-25",capabilities=new { roots=new { listChanged=true } } });
                    Check(ReadNext(rooted,"roots initialize")["result"] != null);
                    Notify(rooted,"notifications/initialized");
                    var request = ReadNext(rooted,"roots/list request");
                    Check((string?)request["method"] == "roots/list" && request["id"] != null);
                    rooted.StandardInput.WriteLine(new JsonObject
                    {
                        ["jsonrpc"]="2.0",["id"]=JsonNode.Parse(request["id"]!.ToJsonString()),
                        ["result"]=JsonSerializer.SerializeToNode(new { roots = new[] { new { uri = new Uri(Path.GetDirectoryName(root)! + Path.DirectorySeparatorChar).AbsoluteUri, name = "Outside" } } })
                    }.ToJsonString());
                    rooted.StandardInput.Flush();
                    SendRaw(rooted,2,"tools/call",new { name="graph_get",arguments=new { path="../outside.json" } });
                    var denied = ReadNext(rooted,"roots scope");
                    Check((bool)denied["result"]!["isError"]! && (string?)denied["result"]!["structuredContent"]!["error"]!["code"]=="access_denied");
                    Notify(rooted,"notifications/roots/list_changed");
                    Check((string?)ReadNext(rooted,"roots changed")["method"]=="roots/list");
                    rooted.StandardInput.Close();
                    Check(rooted.WaitForExit(5000) && rooted.ExitCode==0);
                }
                finally { if (!rooted.HasExited) rooted.Kill(); }
            });

            Test("MCP v2.8: bounded sweep и проверенное предложение исправления", () =>
            {
                var sweep = Send(nextId++, "tools/call", new { name = "graph_sweep", arguments = new
                {
                    path = "examples/truss.json",
                    request = new { parameters = new[] { new { nodeId = "half", values = new[] { 30,60,90 } } },
                        objectives = new[] { new { nodeId = "half", maximize = false } }, method = "grid" }
                } })["result"]!;
                Check(!(bool)sweep["isError"]! && sweep["structuredContent"]!["cases"]!.AsArray().Count == 3);
                Check((int)sweep["structuredContent"]!["paretoIndices"]![0]! == 0);
                var source = JsonNode.Parse(File.ReadAllText(Path.Combine(root,"examples","truss.json")))!;
                source["nodes"]!.AsArray().Single(n => (string?)n!["id"] == "half")!["value"] = 0;
                var diagnosis = Send(nextId++, "tools/call", new { name = "graph_diagnose_fix", arguments = new
                {
                    json = source.ToJsonString(), repair = new { nodeId = "half", value = 60 }
                } })["result"]!;
                Check(!(bool)diagnosis["isError"]! && !(bool)diagnosis["structuredContent"]!["valid"]!);
                Check((bool)diagnosis["structuredContent"]!["repairValidated"]! && diagnosis["structuredContent"]!["proposedRepair"] != null);
            });

            Test("MCP: нативные рецепты без воркера не выдаются за готовую геометрию", () =>
            {
                string json = NativeRecipeGraph();
                var eval = Send(nextId++, "tools/call", new { name = "graph_evaluate", arguments = new { json } })["result"]!["structuredContent"]!;
                Check((bool)eval["valid"]! && (string?)eval["nativeEvaluationStatus"] == "native_required");
                Check(!(bool)eval["volumeComplete"]! && eval["geometryRecipes"]!.AsArray().Count == 1);
                Check((string?)eval["geometryRecipes"]![0]!["operation"] == "Subtract" && (bool)eval["geometryRecipes"]![0]!["requiresNativeEvaluation"]!);
                var preview = Send(nextId++, "tools/call", new { name = "graph_preview", arguments = new { json, includePng = true } })["result"]!;
                Check((string?)preview["structuredContent"]!["pngRenderMode"] == "not_rendered_native_required");
                Check(!preview["content"]!.AsArray().Any(c => (string?)c!["type"] == "image"));
                var forced = Send(nextId++, "tools/call", new { name = "graph_evaluate", arguments = new { json, includeNative = true } })["result"]!;
                Check((bool)forced["isError"]! && (string?)forced["structuredContent"]!["error"]!["code"] == "kernel_unavailable");
                var export = Send(nextId++, "tools/call", new { name = "geometry_export_proposal", arguments = new
                {
                    json, outputId = "cut", outputPath = "never-written.step"
                } })["result"]!;
                Check((bool)export["isError"]! && (string?)export["structuredContent"]!["error"]!["code"] == "kernel_unavailable");
            });

            Test("MCP: управляемая сетка, shaded PNG и GLB предложение без нативной DLL", () =>
            {
                string json = @"{""version"":1,""nodes"":[
                    {""id"":""xs"",""type"":""CodeBlock"",""value"":""[0,1,1,0]""},
                    {""id"":""ys"",""type"":""CodeBlock"",""value"":""[0,0,1,1]""},
                    {""id"":""pts"",""type"":""PointsZip"",""inputs"":{""xs"":""xs"",""ys"":""ys""}},
                    {""id"":""mesh"",""type"":""Mesh.Delaunay"",""inputs"":{""sites"":""pts""}}],""outputs"":[""mesh""]}";
                var eval=Send(nextId++,"tools/call",new {name="graph_evaluate",arguments=new {json}})["result"]!["structuredContent"]!;
                Check((bool)eval["valid"]! && (int)eval["geometryMeshes"]![0]!["triangleCount"]! == 2);
                Check((string?)eval["geometryMeshes"]![0]!["fidelity"]=="Approximate" && !(bool)eval["volumeComplete"]!);
                var preview=Send(nextId++,"tools/call",new {name="graph_preview",arguments=new {json,includePng=true}})["result"]!;
                Check((string?)preview["structuredContent"]!["pngRenderMode"]=="managed_mesh_tessellation_selected_outputs");
                CheckRaster(Convert.FromBase64String((string)preview["content"]!.AsArray().Single(x=>(string?)x!["type"]=="image")!["data"]!),expectedRed:null);
                string output=Path.Combine(root,".mcp-mesh-"+Guid.NewGuid().ToString("N"),"mesh.glb");
                var proposed=Send(nextId++,"tools/call",new {name="geometry_export_proposal",arguments=new {json,outputId="mesh",outputPath=output}})["result"]!;
                if((bool?)proposed["isError"]==true)throw new Exception(proposed.ToJsonString());
                Check((bool)proposed["structuredContent"]!["approvalRequired"]! &&
                    (string?)proposed["structuredContent"]!["fidelity"]=="Approximate" &&
                    !Directory.Exists(Path.GetDirectoryName(output)));
                var rejected=Send(nextId++,"tools/call",new {name="geometry_export_proposal",arguments=new {json,outputId="mesh",outputPath=Path.ChangeExtension(output,"step")}})["result"]!;
                Check((bool)rejected["isError"]! && (string?)rejected["structuredContent"]!["error"]!["code"]=="unsupported_format");
            });

            Test("MCP: Freeze частичный граф, setFrozen и запрет неполного L2 экспорта", () =>
            {
                var prop=Send(nextId++,"tools/call",new { name="graph_propose_changes",arguments=new
                {
                    documentId=loadedDocId,baseRevision=0,commands=new[]{new {op="setFrozen",id="half",value=true}}
                } })["result"]!;
                Check(!(bool)prop["isError"]! && (bool)prop["structuredContent"]!["valid"]!);
                string json=(string)prop["structuredContent"]!["graphJson"]!;
                Check((bool)JsonNode.Parse(json)!["nodes"]!.AsArray().Single(n=>(string?)n!["id"]=="half")!["frozen"]!);
                foreach(string tool in new[]{"graph_validate","graph_evaluate","graph_preview"})
                {
                    var r=Send(nextId++,"tools/call",new { name=tool,arguments=new {json}})["result"]!["structuredContent"]!;
                    Check((bool)r["valid"]! && (bool)r["isPartial"]! && r["suppressedOutputs"]!.AsArray().Count>0);
                }
                var table=Send(nextId++,"tools/call",new { name="table_export_proposal",arguments=new {json,outputPath="frozen-no-write.xlsx"}})["result"]!;
                Check((bool)table["isError"]! && (string?)table["structuredContent"]!["error"]!["code"]=="graph_partial");
                var recipe=JsonNode.Parse(NativeRecipeGraph())!;
                recipe["nodes"]!.AsArray().Single(n=>(string?)n!["id"]=="cut")!["frozen"]=true;
                var geometry=Send(nextId++,"tools/call",new { name="geometry_export_proposal",arguments=new {json=recipe.ToJsonString(),outputId="cut",outputPath="frozen-no-write.step"}})["result"]!;
                Check((bool)geometry["isError"]! && (string?)geometry["structuredContent"]!["error"]!["code"]=="graph_partial");
            });

            Test("MCP HTTP: roots/list и ответ принадлежат отдельной сессии", () => HttpRoots(serverDll,root).GetAwaiter().GetResult());

            string? testWorker = Environment.GetEnvironmentVariable("NVP_TEST_GEOMETRY_WORKER");
            string? testNative = Environment.GetEnvironmentVariable("NVP_TEST_GEOMETRY_NATIVE");
            if (!string.IsNullOrWhiteSpace(testWorker) && !string.IsNullOrWhiteSpace(testNative))
                Test("MCP: настоящий OCCT worker, точная метрика, shaded PNG и проверенный STEP без записи", () =>
                {
                    using var native = StartServer(serverDll,root,$"--geometry-worker \"{testWorker}\" --geometry-native \"{testNative}\"");
                    string output = Path.Combine(root,".mcp-geometry-"+Guid.NewGuid().ToString("N"),"cut.step");
                    try
                    {
                        string json = NativeRecipeGraph();
                        SendRaw(native,1,"tools/call",new { name="graph_evaluate",arguments=new { json } });
                        var result=ReadNext(native,"real native evaluate")["result"]!;
                        if ((bool?)result["isError"]==true) throw new Exception(result.ToJsonString());
                        var metrics=result["structuredContent"]!["nativeGeometry"]![0]!;
                        Check((string?)metrics["fidelity"]=="ExactBRep" && (bool)metrics["isValid"]!);
                        Check(Math.Abs((double)metrics["mass"]!["volume"]!-(1000-40*Math.PI))<1e-6);
                        Check((double?)result["structuredContent"]!["nativeSceneVolume"]!=null);
                        SendRaw(native,2,"tools/call",new { name="graph_preview",arguments=new { json, includePng=true } });
                        var preview=ReadNext(native,"real native shaded")["result"]!;
                        if ((bool?)preview["isError"]==true) throw new Exception(preview.ToJsonString());
                        Check((string?)preview["structuredContent"]!["pngRenderMode"]=="native_tessellation_selected_outputs");
                        Check((int)preview["structuredContent"]!["nativeGeometry"]![0]!["triangleCount"]!>0);
                        var image=preview["content"]!.AsArray().Single(x=>(string?)x!["type"]=="image")!;
                        CheckRaster(Convert.FromBase64String((string)image["data"]!), expectedRed: null);
                        SendRaw(native,3,"tools/call",new { name="geometry_export_proposal",arguments=new { json, outputId="cut",outputPath=output } });
                        var export=ReadNext(native,"real STEP proposal")["result"]!;
                        if ((bool?)export["isError"]==true) throw new Exception(export.ToJsonString());
                        var proposed=export["structuredContent"]!;
                        Check((bool)proposed["approvalRequired"]! && !(bool)proposed["written"]!);
                        Check((string?)proposed["format"]=="Step" && (string?)proposed["outputId"]=="cut");
                        Check((int)proposed["artifactByteCount"]!>100 && ((string)proposed["artifactSha256"]!).Length==64);
                        Check(!Directory.Exists(Path.GetDirectoryName(output)));
                        var clashGraph=JsonNode.Parse(json)!;
                        clashGraph["outputs"]=new JsonArray("box","cylinder");
                        SendRaw(native,4,"tools/call",new { name="geometry_clash",arguments=new { json=clashGraph.ToJsonString(),outputIdA="box",outputIdB="cylinder" } });
                        var clash=ReadNext(native,"exact clash")["result"]!;
                        if ((bool?)clash["isError"]==true) throw new Exception(clash.ToJsonString());
                        Check((string?)clash["structuredContent"]!["fidelity"]=="ExactBRep" && (bool)clash["structuredContent"]!["isClash"]!);
                        Check(Math.Abs((double)clash["structuredContent"]!["intersectionVolume"]!-40*Math.PI)<1e-6);
                        native.StandardInput.Close();
                        Check(native.WaitForExit(5000)&&native.ExitCode==0);
                    }
                    finally { if(!native.HasExited) native.Kill(); }
                });
            else Console.WriteLine("SKIP native MCP integration: set NVP_TEST_GEOMETRY_WORKER and NVP_TEST_GEOMETRY_NATIVE");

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
                    if ((bool?)planResp["result"]?["isError"] == true) throw new Exception(planResp.ToJsonString());
                    var sc = planResp["result"]!["structuredContent"]!;
                    Check((int)sc["createCount"]! == 4);
                    Check((int)sc["conflictCount"]! == 0);

                    var captured = adapter.LastPlannedEntities;
                    Check(captured.Count == 4);
                    Check(captured.Count(e => e.Type == "Box3D" && e.Layer == "BIM_Columns" && e.Bim?.Category == "Column") == 2);
                    Check(captured.Count(e => e.Type == "Extrusion3D" && e.Layer == "BIM_Slabs" && e.Bim?.Category == "Slab") == 1);
                    Check(captured.Count(e => e.Type == "Line3D" && e.Layer == "BIM_Braces" && e.Bim?.Category == "Brace") == 1);

                    SendRaw(cadMcp, 3, "tools/call", new { name = "cad_plan_changes", arguments = new
                    {
                        json = EngineeringGraph(), graphKey = "engineering", documentId = "doc-3d-test"
                    } });
                    var engineering = ReadNext(cadMcp, "all v1.6 plan");
                    Check(!(bool)engineering["result"]!["isError"]!);
                    Check(!(bool)engineering["result"]!["structuredContent"]!["mcpApplyAllowed"]!);
                    var all = adapter.LastPlannedEntities;
                    Check(all.Count == 12 && all.Count(e => e.Type == "SolidOp3D") == 5);
                    Check(all.Single(e => e.SolidOp == "Loft").ProfileB!.Count == 32);
                    Check(all.Single(e => e.SolidOp == "Sweep").Spine!.Count == 2);
                    Check(all.Single(e => e.Type == "Arc3D").Mid3 != null);
                    Check(all.Single(e => e.Type == "BlockInsert").Attributes!["MARK"] == "K1");
                    Check(all.Single(e => e.Type == "Text").Text == "Колонна К1");
                    SendRaw(cadMcp, 4, "tools/call", new { name = "cad_request_apply", arguments = new
                    {
                        requestId = "unsafe-solid", json = EngineeringGraph(), graphKey = "engineering", documentId = "doc-3d-test"
                    } });
                    var refused = ReadNext(cadMcp, "exact-geometry guard");
                    Check((bool)refused["result"]!["isError"]! && (string?)refused["result"]!["structuredContent"]!["error"]!["code"] == "exact_geometry_required");

                    const string eventUri = "cad://events/doc-3d-test?kind=entity_modified";
                    Check((bool)initResp["result"]!["capabilities"]!["resources"]!["subscribe"]!);
                    SendRaw(cadMcp, 5, "resources/subscribe", new { uri = eventUri });
                    Check(ReadNext(cadMcp, "subscribe")["result"] != null);
                    inner.NotifyEntityModified("different-doc", new[] { "LEAK" });
                    inner.NotifySelectionChanged("doc-3d-test", new[] { "WRONGKIND" });
                    inner.NotifyEntityModified("doc-3d-test", new[] { "A1" });
                    var updated = JsonNode.Parse(cadMcp.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult()!)!;
                    Check((string?)updated["method"] == "notifications/resources/updated" && (string?)updated["params"]!["uri"] == eventUri);
                    SendRaw(cadMcp, 6, "resources/read", new { uri = eventUri });
                    var events = ReadNext(cadMcp, "cad event read");
                    var evtData = JsonNode.Parse((string)events["result"]!["contents"]![0]!["text"]!)!;
                    var eventList = evtData["events"]!.AsArray();
                    Check(eventList.Count == 1 && (string?)eventList[0]!["handles"]![0] == "A1");
                    SendRaw(cadMcp, 7, "resources/unsubscribe", new { uri = eventUri });
                    Check(ReadNext(cadMcp, "unsubscribe")["result"] != null);
                    inner.NotifyEntityModified("doc-3d-test",new[]{"AFTER"});
                    Thread.Sleep(1000);
                    SendRaw(cadMcp, 8, "ping");
                    Check((int?)ReadNext(cadMcp, "no post-unsubscribe events")["id"] == 8);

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

    private static string NativeRecipeGraph() => @"{
        ""version"":1,""nodes"":[
        {""id"":""zero"",""type"":""Number"",""value"":0},
        {""id"":""two"",""type"":""Number"",""value"":2},
        {""id"":""five"",""type"":""Number"",""value"":5},
        {""id"":""ten"",""type"":""Number"",""value"":10},
        {""id"":""origin"",""type"":""Point3D"",""inputs"":{""x"":""zero"",""y"":""zero"",""z"":""zero""}},
        {""id"":""center"",""type"":""Point3D"",""inputs"":{""x"":""five"",""y"":""five"",""z"":""zero""}},
        {""id"":""box"",""type"":""Solid.Box"",""inputs"":{""origin"":""origin"",""width"":""ten"",""depth"":""ten"",""height"":""ten""}},
        {""id"":""cylinder"",""type"":""Solid.Cylinder"",""inputs"":{""origin"":""center"",""radius"":""two"",""height"":""ten""}},
        {""id"":""cut"",""type"":""Solid.Subtract"",""inputs"":{""a"":""box"",""b"":""cylinder""}}
        ],""outputs"":[""cut""]}";

    private static string EngineeringGraph()
    {
        return @"{
          ""version"": 1,
          ""nodes"": [
            { ""id"": ""n0"", ""type"": ""Number"", ""value"": 0 },
            { ""id"": ""n2"", ""type"": ""Number"", ""value"": 2 },
            { ""id"": ""n4"", ""type"": ""Number"", ""value"": 4 },
            { ""id"": ""n5"", ""type"": ""Number"", ""value"": 5 },
            { ""id"": ""n10"", ""type"": ""Number"", ""value"": 10 },
            { ""id"": ""n20"", ""type"": ""Number"", ""value"": 20 },
            { ""id"": ""fFalse"", ""type"": ""Boolean"", ""value"": false },
            { ""id"": ""sTxt"", ""type"": ""String"", ""value"": ""Колонна К1"" },
            { ""id"": ""sPat"", ""type"": ""String"", ""value"": ""ANSI31"" },
            { ""id"": ""sBlk"", ""type"": ""String"", ""value"": ""COL_MARK"" },
            { ""id"": ""sTag"", ""type"": ""String"", ""value"": ""MARK"" },
            { ""id"": ""sVal"", ""type"": ""String"", ""value"": ""K1"" },
            { ""id"": ""sEmpty"", ""type"": ""String"", ""value"": """" },
            { ""id"": ""sCat"", ""type"": ""String"", ""value"": ""Column"" },
            { ""id"": ""sMat"", ""type"": ""String"", ""value"": ""Concrete B25"" },
            { ""id"": ""sLvl"", ""type"": ""String"", ""value"": ""L1"" },
            { ""id"": ""sLyr"", ""type"": ""String"", ""value"": ""BIM_Columns"" },
            { ""id"": ""p0"", ""type"": ""Point"", ""inputs"": { ""x"": ""n0"", ""y"": ""n0"" } },
            { ""id"": ""p1"", ""type"": ""Point"", ""inputs"": { ""x"": ""n10"", ""y"": ""n5"" } },
            { ""id"": ""p2"", ""type"": ""Point"", ""inputs"": { ""x"": ""n20"", ""y"": ""n0"" } },
            { ""id"": ""xs"", ""type"": ""CodeBlock"", ""value"": ""[0, 10, 20]"" },
            { ""id"": ""ys"", ""type"": ""CodeBlock"", ""value"": ""[0, 5, 0]"" },
            { ""id"": ""spts"", ""type"": ""PointsZip"", ""inputs"": { ""xs"": ""xs"", ""ys"": ""ys"" } },
            { ""id"": ""sp"", ""type"": ""Spline"", ""inputs"": { ""points"": ""spts"", ""closed"": ""fFalse"" } },
            { ""id"": ""q0"", ""type"": ""Point3D"", ""inputs"": { ""x"": ""n0"", ""y"": ""n0"", ""z"": ""n0"" } },
            { ""id"": ""q1"", ""type"": ""Point3D"", ""inputs"": { ""x"": ""n5"", ""y"": ""n0"", ""z"": ""n5"" } },
            { ""id"": ""q2"", ""type"": ""Point3D"", ""inputs"": { ""x"": ""n10"", ""y"": ""n0"", ""z"": ""n0"" } },
            { ""id"": ""a3"", ""type"": ""Arc3D"", ""inputs"": { ""start"": ""q0"", ""mid"": ""q1"", ""end"": ""q2"" } },
            { ""id"": ""cA"", ""type"": ""Circle"", ""inputs"": { ""center"": ""p0"", ""radius"": ""n4"" } },
            { ""id"": ""cB"", ""type"": ""Circle"", ""inputs"": { ""center"": ""p0"", ""radius"": ""n2"" } },
            { ""id"": ""lft"", ""type"": ""Loft"", ""inputs"": { ""profileA"": ""cA"", ""profileB"": ""cB"", ""elevationA"": ""n0"", ""elevationB"": ""n10"" } },
            { ""id"": ""l3"", ""type"": ""Line3D"", ""inputs"": { ""start"": ""q0"", ""end"": ""q2"" } },
            { ""id"": ""swp"", ""type"": ""Sweep"", ""inputs"": { ""profile"": ""cB"", ""path"": ""l3"" } },
            { ""id"": ""bA"", ""type"": ""Box3D"", ""inputs"": { ""origin"": ""q0"", ""width"": ""n10"", ""depth"": ""n10"", ""height"": ""n10"" } },
            { ""id"": ""qOff"", ""type"": ""Point3D"", ""inputs"": { ""x"": ""n5"", ""y"": ""n0"", ""z"": ""n0"" } },
            { ""id"": ""bB"", ""type"": ""Box3D"", ""inputs"": { ""origin"": ""qOff"", ""width"": ""n10"", ""depth"": ""n10"", ""height"": ""n10"" } },
            { ""id"": ""sUn"", ""type"": ""SolidUnion"", ""inputs"": { ""a"": ""bA"", ""b"": ""bB"" } },
            { ""id"": ""sSb"", ""type"": ""SolidSubtract"", ""inputs"": { ""a"": ""bA"", ""b"": ""bB"" } },
            { ""id"": ""sIn"", ""type"": ""SolidIntersect"", ""inputs"": { ""a"": ""bA"", ""b"": ""bB"" } },
            { ""id"": ""bimSub"", ""type"": ""BimElement"", ""inputs"": { ""geometry"": ""sSb"", ""category"": ""sCat"", ""mark"": ""sVal"", ""material"": ""sMat"", ""level"": ""sLvl"", ""layer"": ""sLyr"" } },
            { ""id"": ""tx"", ""type"": ""Text"", ""inputs"": { ""position"": ""p0"", ""text"": ""sTxt"", ""height"": ""n2"", ""rotationDeg"": ""n0"" } },
            { ""id"": ""mtx"", ""type"": ""MText"", ""inputs"": { ""position"": ""p2"", ""text"": ""sTxt"", ""height"": ""n2"", ""width"": ""n20"" } },
            { ""id"": ""dm"", ""type"": ""DimensionAligned"", ""inputs"": { ""start"": ""p0"", ""end"": ""p2"", ""offset"": ""n5"", ""textOverride"": ""sEmpty"" } },
            { ""id"": ""ht"", ""type"": ""Hatch"", ""inputs"": { ""boundary"": ""cA"", ""pattern"": ""sPat"", ""scale"": ""n2"" } },
            { ""id"": ""bi"", ""type"": ""BlockInsert"", ""inputs"": { ""name"": ""sBlk"", ""position"": ""p1"", ""scale"": ""n2"", ""rotationDeg"": ""n0"" } },
            { ""id"": ""bs"", ""type"": ""BlockSetAttr"", ""inputs"": { ""block"": ""bi"", ""tag"": ""sTag"", ""value"": ""sVal"" } },
            { ""id"": ""bg"", ""type"": ""BlockGetAttr"", ""inputs"": { ""block"": ""bs"", ""tag"": ""sTag"" } },
            { ""id"": ""tb"", ""type"": ""TableFromBim"", ""inputs"": { ""geometry"": ""bimSub"" } },
            { ""id"": ""csv"", ""type"": ""TableToCsv"", ""inputs"": { ""tableJson"": ""tb"" } },
            { ""id"": ""tb2"", ""type"": ""TableFromCsv"", ""inputs"": { ""csv"": ""csv"" } }
          ],
          ""outputs"": [""sp"", ""a3"", ""lft"", ""swp"", ""sUn"", ""bimSub"", ""sIn"", ""tx"", ""mtx"", ""dm"", ""ht"", ""bs""]
        }";
    }

    private static void CheckRaster(byte[] png, byte? expectedRed)
    {
        Check(png.Take(8).SequenceEqual(new byte[] {137,80,78,71,13,10,26,10}));
        Check(BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16,4)) == 512);
        Check(BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20,4)) == 512);
        using var idat = new MemoryStream();
        for (int pos=8; pos+12<=png.Length;)
        {
            int size=BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(pos,4));
            Check(size>=0 && pos+12+size<=png.Length);
            if (Encoding.ASCII.GetString(png,pos+4,4)=="IDAT") idat.Write(png,pos+8,size);
            pos+=12+size;
        }
        idat.Position=0;
        using var z=new ZLibStream(idat,CompressionMode.Decompress);
        using var pixels=new MemoryStream();
        z.CopyTo(pixels);
        var raw=pixels.ToArray();
        Check(raw.Length == 512*(1+512*3));
        Check(expectedRed.HasValue ? raw.Any(b=>b==expectedRed.Value) : raw.Any(b=>b!=0&&b!=246)); // actual rendered pixels
    }

    private static async Task HttpRoots(string serverDll,string root)
    {
        int port;
        var listener=new TcpListener(IPAddress.Loopback,0);
        try { listener.Start(); port=((IPEndPoint)listener.LocalEndpoint).Port; }
        finally { listener.Stop(); }
        string url=$"http://127.0.0.1:{port}/mcp/";
        string token="fixture-"+Guid.NewGuid().ToString("N");
        using var server=StartServer(serverDll,root,$"--http \"{url}\"",token);
        using var client=new HttpClient { Timeout=TimeSpan.FromSeconds(6) };
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(20));
        async Task<HttpResponseMessage> Post(JsonObject body,string? session=null)
        {
            using var req=new HttpRequestMessage(HttpMethod.Post,url);
            req.Headers.Authorization=new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer",token);
            if(session!=null) req.Headers.Add("Mcp-Session-Id",session);
            req.Content=new StringContent(body.ToJsonString(),Encoding.UTF8,"application/json");
            return await client.SendAsync(req,deadline.Token);
        }
        JsonObject Message(string method,int? id=null,object? args=null)
        {
            var message=new JsonObject {["jsonrpc"]="2.0",["method"]=method};
            if(id.HasValue)message["id"]=id.Value;
            if(args!=null)message["params"]=JsonSerializer.SerializeToNode(args);
            return message;
        }
        async Task<string> Init(bool roots)
        {
            using var response=await Post(Message("initialize",1,new { protocolVersion="2025-11-25",capabilities=roots ? (object)new {roots=new {listChanged=true}} : new {} }));
            response.EnsureSuccessStatusCode();
            return response.Headers.GetValues("Mcp-Session-Id").Single();
        }
        try
        {
            string? first=null;
            for(int attempts=0; attempts<30 && first==null;attempts++)
            {
                try {first=await Init(true);}
                catch(HttpRequestException) when(!server.HasExited){await Task.Delay(100,deadline.Token);}
            }
            Check(first!=null);
            string second=await Init(false);
            Check(first!=second);
            using(var initA=await Post(Message("notifications/initialized"),first))Check(initA.StatusCode==HttpStatusCode.Accepted);
            using(var initB=await Post(Message("notifications/initialized"),second))Check(initB.StatusCode==HttpStatusCode.Accepted);
            async Task<HttpResponseMessage> OpenGet(string session)
            {
                using var req=new HttpRequestMessage(HttpMethod.Get,url);
                req.Headers.Authorization=new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer",token);
                req.Headers.Add("Mcp-Session-Id",session);
                req.Headers.Accept.ParseAdd("text/event-stream");
                return await client.SendAsync(req,HttpCompletionOption.ResponseHeadersRead,deadline.Token);
            }
            using var getB=await OpenGet(second);
            using var readerB=new StreamReader(await getB.Content.ReadAsStreamAsync(deadline.Token));
            Check((await readerB.ReadLineAsync().WaitAsync(deadline.Token))==": connected");
            Check((await readerB.ReadLineAsync().WaitAsync(deadline.Token))=="");
            using var getA=await OpenGet(first!);
            using var readerA=new StreamReader(await getA.Content.ReadAsStreamAsync(deadline.Token));
            Check((await readerA.ReadLineAsync().WaitAsync(deadline.Token))==": connected");
            Check((await readerA.ReadLineAsync().WaitAsync(deadline.Token))=="");
            Check((await readerA.ReadLineAsync().WaitAsync(deadline.Token))=="event: message");
            string eventLine=(await readerA.ReadLineAsync().WaitAsync(deadline.Token))!;
            var rootsRequest=JsonNode.Parse(eventLine.Substring("data: ".Length))!;
            Check((string?)rootsRequest["method"]=="roots/list");
            using(var reply=await Post(new JsonObject {["jsonrpc"]="2.0",["id"]=JsonNode.Parse(rootsRequest["id"]!.ToJsonString()),
                ["result"]=new JsonObject {["roots"]=new JsonArray()}},first))
                Check(reply.StatusCode==HttpStatusCode.Accepted);
            using(var ping=await Post(Message("ping",2),first))Check(ping.IsSuccessStatusCode);
            // A roots request must not have leaked into B's stream.
            var readB=readerB.ReadLineAsync();
            Check(await Task.WhenAny(readB,Task.Delay(250,deadline.Token))!=readB);
            foreach(string session in new[]{first!,second})
            {
                using var req=new HttpRequestMessage(HttpMethod.Delete,url);
                req.Headers.Authorization=new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer",token);
                req.Headers.Add("Mcp-Session-Id",session);
                using var closed=await client.SendAsync(req,deadline.Token);
                Check(closed.IsSuccessStatusCode);
            }
        }
        finally
        {
            if(!server.HasExited) {server.Kill();server.WaitForExit(5000);}
        }
    }

    private static Process StartServer(string serverDll, string root, string extraArgs = "", string? httpToken=null)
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
        if(httpToken!=null)psi.Environment["NVP_MCP_TOKEN"]=httpToken;
        return Process.Start(psi) ?? throw new InvalidOperationException("Failed to start MCP server.");
    }

    private static void Check(bool ok)
    {
        if (!ok) throw new Exception("Проверка MCP-сервера не совпала с ожидаемым.");
    }

    private sealed class CapturingCadSyncAdapter : ICadReadAdapter, ICadSyncAdapter, ICadEventAdapter
    {
        private readonly FakeCadReadAdapter _inner;
        public IReadOnlyList<CadSyncEntity> LastPlannedEntities { get; private set; } = Array.Empty<CadSyncEntity>();

        public CapturingCadSyncAdapter(FakeCadReadAdapter inner) => _inner = inner;

        public CadPingInfo Ping() => _inner.Ping();
        public CadDocumentInfo GetDocument(string? expectedDocumentId) => _inner.GetDocument(expectedDocumentId);
        public IReadOnlyList<CadLayerInfo> GetLayers(string? expectedDocumentId) => _inner.GetLayers(expectedDocumentId);
        public CadSelectionSnapshot GetSelection(string? expectedDocumentId, bool includeModelWhenEmpty) => _inner.GetSelection(expectedDocumentId, includeModelWhenEmpty);
        public CadBindingStoreState GetBindings(string? expectedDocumentId) => _inner.GetBindings(expectedDocumentId);
        public Task<CadEventsBatch> PollEventsAsync(string? expectedDocumentId,long sinceSequence,int maxCount,int waitMs,CancellationToken ct=default) =>
            _inner.PollEventsAsync(expectedDocumentId,sinceSequence,maxCount,waitMs,ct);

        public CadChangePlan PlanChanges(string? expectedDocumentId, string graphKey, long graphRevision, IReadOnlyList<CadSyncEntity> entities)
        {
            LastPlannedEntities = entities.ToArray();
            return _inner.PlanChanges(expectedDocumentId, graphKey, graphRevision, entities);
        }

        public CadApplyRequestStatus RequestApply(string? expectedDocumentId, string requestId, string graphKey, long graphRevision, IReadOnlyList<CadSyncEntity> entities, bool overwriteConflicts = false) =>
            _inner.RequestApply(expectedDocumentId, requestId, graphKey, graphRevision, entities, overwriteConflicts);
    }
}
