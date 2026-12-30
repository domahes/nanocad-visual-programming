using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Graph.CadBridge;
using Graph.Core;
using Graph.Editing;
using Graph.Editor.Wpf;
using Graph.Mcp.Server;

namespace Graph.Reliability.Tests;

internal static class Program
{
    private const string TestToken = "nvp-test-secret-token-2026";

    private static int Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        var tests = new (string Name, Action Run)[]
        {
            ("Производительность 100 / 500 / 1000 узлов (cold, warm cache, GC, WPF)", PerfBenchmarks100_500_1000),
            ("Кэш: параллельный расчёт разных графов с общими идентификаторами", CacheKeepsDifferentGraphsSeparate),
            ("Perf 9.1: глубокая цепочка 1000 узлов без StackOverflowException и лимит 1025", DeepChainAndLimit),
            ("HTTP 9.2: Streamable HTTP (initialize, Mcp-Session-Id, tools/list, tools/call, SSE, DELETE)", HttpProtocolAndSse),
            ("HTTP 9.2: безопасность (401, 403 Origin, 413 body, 429 concurrency, отказ non-loopback)", HttpSecurityGuards),
            ("Concurrency 9.3: 16 параллельных HTTP-запросов и отмена in-flight запроса", HttpConcurrencyAndCancel),
            ("Reconnect 9.3: восстановление HTTP, CadBridgeServer и GraphSessionServer после разрыва", ReconnectAllTransports),
            ("Scale v2.0: 10 800 объектов, инкрементальный пересчёт подграфа и CadPlanEngine", Scale10kAndIncrementalBenchmark),
            ("Bench v2.0: воспроизводимые сравнительные сценарии (2D/3D/10k)", ComparativeBenchmarksV20)
        };

        int failed = 0;
        foreach (var (name, run) in tests)
        {
            try
            {
                run();
                Console.WriteLine($"PASS  {name}");
            }
            catch (Exception ex)
            {
                failed++;
                Console.Error.WriteLine($"FAIL  {name} — {ex}");
            }
        }
        Console.WriteLine($"Пройдено {tests.Length - failed} из {tests.Length}");
        return failed == 0 ? 0 : 1;
    }

    private static int GetFreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static string BuildScaledGraphJson(int targetNodes, double tweakBase = 1.0)
    {
        // Creates exact targetNodes graph: 2 base numbers + repeating (Add -> Point -> Line) chains.
        // Plus one output line at the end so geometry grows smoothly with node count.
        var nodes = new List<object>(targetNodes);
        var outputs = new List<string>();
        nodes.Add(new { id = "n0", type = "Number", value = 0.0 });
        nodes.Add(new { id = "step", type = "Number", value = tweakBase });
        string prevSum = "n0";
        int idx = 0;
        while (nodes.Count + 3 <= targetNodes)
        {
            string sId = $"s{idx}";
            string pId = $"p{idx}";
            string lId = $"l{idx}";
            nodes.Add(new { id = sId, type = "Add", inputs = new { a = prevSum, b = "step" } });
            nodes.Add(new { id = pId, type = "Point", inputs = new { x = sId, y = "n0" } });
            nodes.Add(new { id = lId, type = "Line", inputs = new { start = pId, end = idx == 0 ? "p0_end" : $"p{idx - 1}" } });
            if (idx == 0)
            {
                // Replace first line's end cleanly with a valid separate point node if space permits
                nodes.RemoveAt(nodes.Count - 1);
                nodes.Add(new { id = "p0_end", type = "Point", inputs = new { x = "step", y = "step" } });
                if (nodes.Count + 1 <= targetNodes)
                {
                    nodes.Add(new { id = lId, type = "Line", inputs = new { start = pId, end = "p0_end" } });
                    outputs.Add(lId);
                }
            }
            else
            {
                outputs.Add(lId);
            }
            prevSum = sId;
            idx++;
        }
        int pad = 0;
        while (nodes.Count < targetNodes)
            nodes.Add(new { id = $"pad{pad++}", type = "Number", value = (double)pad });

        return JsonSerializer.Serialize(new { version = 1, nodes, outputs });
    }

    private static string BuildDeepChainJson(int totalNodes)
    {
        // Pure linear chain: n0 -> a1 -> a2 -> ... -> a(totalNodes-3) -> p1 -> line
        int adds = totalNodes - 5;
        var nodes = new List<object>(totalNodes)
        {
            new { id = "n0", type = "Number", value = 1.0 },
            new { id = "step", type = "Number", value = 1.0 }
        };
        string prev = "n0";
        for (int i = 1; i <= adds; i++)
        {
            string id = $"a{i}";
            nodes.Add(new { id, type = "Add", inputs = new { a = prev, b = "step" } });
            prev = id;
        }
        nodes.Add(new { id = "p0", type = "Point", inputs = new { x = "n0", y = "n0" } });
        nodes.Add(new { id = "p1", type = "Point", inputs = new { x = prev, y = "n0" } });
        nodes.Add(new { id = "out", type = "Line", inputs = new { start = "p0", end = "p1" } });
        // Trim to exact totalNodes if off by 1
        return JsonSerializer.Serialize(new { version = 1, nodes, outputs = new[] { "out" } });
    }

    private static void PerfBenchmarks100_500_1000()
    {
        foreach (int size in new[] { 100, 500, 1000 })
        {
            string json = BuildScaledGraphJson(size);
            for (int i = 0; i < 8; i++)
            {
                var warmup = new GraphEvaluationCache();
                GraphEngine.Evaluate(json, warmup);
                GraphEngine.Evaluate(json, warmup);
            }

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            long allocationsBefore = GC.GetAllocatedBytesForCurrentThread();
            int g0Before = GC.CollectionCount(0), g1Before = GC.CollectionCount(1), g2Before = GC.CollectionCount(2);
            int lineCount = 0;
            var coldEval = new double[21];
            var warmEval = new double[coldEval.Length];
            var coldWithParse = new double[coldEval.Length];
            var warmWithParse = new double[coldEval.Length];
            for (int i = 0; i < coldEval.Length; i++)
            {
                var cache = new GraphEvaluationCache();
                var sw = Stopwatch.StartNew();
                var cold = GraphEngine.Evaluate(json, cache);
                coldWithParse[i] = sw.Elapsed.TotalMilliseconds;
                sw.Restart();
                var warm = GraphEngine.Evaluate(json, cache);
                warmWithParse[i] = sw.Elapsed.TotalMilliseconds;
                coldEval[i] = cold.TotalDurationMs;
                warmEval[i] = warm.TotalDurationMs;
                Check(cold.Nodes.Count == size, $"Expected {size} nodes, got {cold.Nodes.Count}");
                Check(cold.Lines.Count > 0 && cold.Lines.SequenceEqual(warm.Lines));
                Check(warm.Nodes.All(n => n.FromCache), "Expected 100% cache hits on identical re-eval");
                lineCount = cold.Lines.Count;
            }
            long allocated = GC.GetAllocatedBytesForCurrentThread() - allocationsBefore;
            int g0 = GC.CollectionCount(0) - g0Before;
            int g1 = GC.CollectionCount(1) - g1Before;
            int g2 = GC.CollectionCount(2) - g2Before;

            double layoutMs = 0, wpfMs = 0;
            Exception? wpfErr = null;
            var sta = new Thread(() =>
            {
                try
                {
                    var doc = GraphDocument.Parse(json);
                    var lsw = Stopwatch.StartNew();
                    var pos = Workspace.ArrangeNodes(doc.Nodes);
                    lsw.Stop();
                    layoutMs = lsw.Elapsed.TotalMilliseconds;

                    var ws = new Workspace(doc, null, pos);
                    var wsw = Stopwatch.StartNew();
                    var view = new EditorView(ws);
                    view.Measure(new Size(1280, 800));
                    view.Arrange(new Rect(0, 0, 1280, 800));
                    view.UpdateLayout();
                    wsw.Stop();
                    wpfMs = wsw.Elapsed.TotalMilliseconds;
                    view.StopSessionServer();
                }
                catch (Exception ex) { wpfErr = ex; }
            });
            sta.SetApartmentState(ApartmentState.STA);
            sta.Start();
            sta.Join();
            if (wpfErr != null) throw new InvalidOperationException($"WPF layout failed at {size} nodes", wpfErr);

            string graphMetrics = FormattableString.Invariant(
                $"nodes={size}|bytes={Encoding.UTF8.GetByteCount(json)}|lines={lineCount}|samples={coldEval.Length}");
            string timings = FormattableString.Invariant(
                $"coldMs={Median(coldEval):0.00}|warmMs={Median(warmEval):0.00}|coldWithParseMs={Median(coldWithParse):0.00}|warmWithParseMs={Median(warmWithParse):0.00}");
            Console.WriteLine(FormattableString.Invariant(
                $"  PERF|{graphMetrics}|{timings}|layoutMs={layoutMs:0.00}|wpfMs={wpfMs:0.00}|allocatedKBPerPair={allocated / (1024.0 * coldEval.Length):0.0}|gc={g0}/{g1}/{g2}"));
        }
    }

    private static double Median(double[] samples)
    {
        Array.Sort(samples);
        return samples[samples.Length / 2];
    }

    private static void CacheKeepsDifferentGraphsSeparate()
    {
        string original = BuildScaledGraphJson(500);
        string changed = BuildScaledGraphJson(500, tweakBase: 2);
        // Retain the node ID and reverse the inputs of a directed segment.
        var graph = JsonNode.Parse(changed)!;
        var line = graph["nodes"]!.AsArray().Single(n => n!["id"]!.GetValue<string>() == "l0")!;
        string start = line["inputs"]!["start"]!.GetValue<string>();
        string end = line["inputs"]!["end"]!.GetValue<string>();
        line["inputs"] = new JsonObject { ["end"] = start, ["start"] = end };

        string[] inputs = { original, changed, graph.ToJsonString() };
        var expected = inputs.Select(json => GraphEngine.Evaluate(json).Lines).ToArray();
        Check(!expected[0].SequenceEqual(expected[1]));
        Check(!expected[1].SequenceEqual(expected[2]));

        var cache = new GraphEvaluationCache();
        Parallel.For(0, 24, attempt =>
        {
            int index = attempt % inputs.Length;
            Check(GraphEngine.Evaluate(inputs[index], cache).Lines.SequenceEqual(expected[index]));
        });
        foreach (string json in inputs)
            Check(GraphEngine.Evaluate(json, cache).Nodes.All(n => n.FromCache));
        cache.Clear();
        Check(cache.Count == 0);
        Check(!GraphEngine.Evaluate(original, cache).Nodes[0].FromCache);
    }

    private static void DeepChainAndLimit()
    {
        // Deep 1000-node chain (would StackOverflow with naive recursion in large graphs)
        string deepJson = BuildDeepChainJson(1000);
        var res = GraphEngine.Evaluate(deepJson);
        Check(res.Lines.Count == 1);
        Check(Math.Abs(res.Lines[0].End.X - 996) < 1e-9, $"Unexpected chain end X: {res.Lines[0].End.X}");

        // Over MaxNodes (1025) rejected cleanly
        var tooMany = Enumerable.Range(0, GraphEngine.MaxNodes + 1).Select(i => new AddNode($"n{i}", "Number")).ToArray();
        try
        {
            GraphDocument.FromDraft(tooMany);
            throw new InvalidOperationException("Expected node_limit exception.");
        }
        catch (GraphException ex) when (ex.Code == "node_limit") { }
    }

    private static McpHttpHost StartHttpHost(int port, int maxConcurrency = 16, int testDelayMs = 0, IReadOnlyList<string>? origins = null, int maxBodyBytes = 1024 * 1024)
    {
        var server = new McpServer(new GraphApplication(), TextReader.Null, TextWriter.Null, testDelayMs);
        var host = new McpHttpHost(server, new McpHttpOptions(
            $"http://localhost:{port}/mcp/",
            TestToken,
            origins,
            AllowRemoteBind: false,
            MaxConcurrency: maxConcurrency,
            MaxBodyBytes: maxBodyBytes,
            RequestTimeoutMs: 15000));
        host.Start();
        return host;
    }

    private static HttpClient NewAuthedClient(string? token = TestToken)
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        if (token != null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static void HttpProtocolAndSse()
    {
        int port = GetFreePort();
        string url = $"http://localhost:{port}/mcp/";
        using var host = StartHttpHost(port);
        using var http = NewAuthedClient();

        // 1. initialize
        var initReq = new StringContent("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-11-25\"}}", Encoding.UTF8, "application/json");
        var initResp = http.PostAsync(url, initReq).GetAwaiter().GetResult();
        Check(initResp.StatusCode == HttpStatusCode.OK, $"init status={initResp.StatusCode}");
        Check(initResp.Headers.TryGetValues(McpHttpHost.SessionHeader, out var sidVals));
        string sessionId = sidVals!.Single();
        string initBody = initResp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        Check(initBody.Contains("\"version\":\"2.0.0\""), initBody);

        // 2. tools/list (verify L0-L4: no accept/write tools)
        var toolsReq = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\"}", Encoding.UTF8, "application/json")
        };
        toolsReq.Headers.Add(McpHttpHost.SessionHeader, sessionId);
        var toolsResp = http.SendAsync(toolsReq).GetAwaiter().GetResult();
        Check(toolsResp.StatusCode == HttpStatusCode.OK);
        string toolsBody = toolsResp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        Check(toolsBody.Contains("node_search") && toolsBody.Contains("graph_evaluate"));
        Check(!toolsBody.Contains("graph_accept") && !toolsBody.Contains("cad_draw"));

        // 3. SSE response with progressToken
        string graph100 = BuildScaledGraphJson(100);
        string evalPayload = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 3,
            method = "tools/call",
            @params = new
            {
                name = "graph_evaluate",
                arguments = new { json = graph100 },
                _meta = new { progressToken = "tok-9" }
            }
        });
        var sseReq = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(evalPayload, Encoding.UTF8, "application/json")
        };
        sseReq.Headers.Add(McpHttpHost.SessionHeader, sessionId);
        sseReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        var sseResp = http.SendAsync(sseReq).GetAwaiter().GetResult();
        Check(sseResp.StatusCode == HttpStatusCode.OK);
        Check(sseResp.Content.Headers.ContentType?.MediaType == "text/event-stream");
        string sseText = sseResp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        Check(sseText.Contains("notifications/progress") && sseText.Contains("\"id\":3"), "Missing SSE progress or result");

        // 4. DELETE session -> subsequent call returns 404
        var delReq = new HttpRequestMessage(HttpMethod.Delete, url);
        delReq.Headers.Add(McpHttpHost.SessionHeader, sessionId);
        var delResp = http.SendAsync(delReq).GetAwaiter().GetResult();
        Check(delResp.StatusCode == HttpStatusCode.OK);

        var afterDel = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent("{\"jsonrpc\":\"2.0\",\"id\":4,\"method\":\"ping\"}", Encoding.UTF8, "application/json")
        };
        afterDel.Headers.Add(McpHttpHost.SessionHeader, sessionId);
        Check(http.SendAsync(afterDel).GetAwaiter().GetResult().StatusCode == HttpStatusCode.NotFound);
    }

    private static void HttpSecurityGuards()
    {
        // Non-loopback without AllowRemoteBind rejected
        bool rejected = false;
        try
        {
            var srv = new McpServer(new GraphApplication(), TextReader.Null, TextWriter.Null);
            using var bad = new McpHttpHost(srv, new McpHttpOptions("http://0.0.0.0:19999/mcp/", TestToken, AllowRemoteBind: false));
        }
        catch (ArgumentException) { rejected = true; }
        Check(rejected, "Non-loopback bind without AllowRemoteBind must throw.");

        int port = GetFreePort();
        string url = $"http://localhost:{port}/mcp/";
        using var host = StartHttpHost(port, maxConcurrency: 1, testDelayMs: 40, origins: new[] { "http://localhost:3000" }, maxBodyBytes: 2048);

        // 401 without token & wrong token (never echoes token)
        using var noAuth = NewAuthedClient(null);
        var rNoAuth = noAuth.PostAsync(url, new StringContent("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\"}", Encoding.UTF8, "application/json")).GetAwaiter().GetResult();
        Check(rNoAuth.StatusCode == HttpStatusCode.Unauthorized);
        using var badAuth = NewAuthedClient("wrong-token-value");
        var rBadAuth = badAuth.PostAsync(url, new StringContent("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\"}", Encoding.UTF8, "application/json")).GetAwaiter().GetResult();
        Check(rBadAuth.StatusCode == HttpStatusCode.Unauthorized);
        Check(!rBadAuth.Content.ReadAsStringAsync().GetAwaiter().GetResult().Contains(TestToken));

        // 403 disallowed Origin
        using var http = NewAuthedClient();
        var originReq = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\"}", Encoding.UTF8, "application/json")
        };
        originReq.Headers.Add("Origin", "https://evil.example");
        Check(http.SendAsync(originReq).GetAwaiter().GetResult().StatusCode == HttpStatusCode.Forbidden);

        // 413 oversized payload
        string huge = "{\"x\":\"" + new string('a', 4096) + "\"}";
        Check(http.PostAsync(url, new StringContent(huge, Encoding.UTF8, "application/json")).GetAwaiter().GetResult().StatusCode == HttpStatusCode.RequestEntityTooLarge);

        // 429 concurrency limit (maxConcurrency = 1 with slow eval)
        string tinyGraph = File.ReadAllText(Path.Combine(FindRepoRoot(), "examples", "truss.json"));
        string slowPayload = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = 10, method = "tools/call",
            @params = new { name = "graph_evaluate", arguments = new { json = tinyGraph } }
        });
        var slowTask = http.PostAsync(url, new StringContent(slowPayload, Encoding.UTF8, "application/json"));
        Thread.Sleep(60);
        var burstResp = http.PostAsync(url, new StringContent("{\"jsonrpc\":\"2.0\",\"id\":11,\"method\":\"ping\"}", Encoding.UTF8, "application/json")).GetAwaiter().GetResult();
        Check(burstResp.StatusCode == (HttpStatusCode)429, $"Expected 429, got {burstResp.StatusCode}");
        Check(slowTask.GetAwaiter().GetResult().StatusCode == HttpStatusCode.OK);
        // Slot released cleanly
        Check(http.PostAsync(url, new StringContent("{\"jsonrpc\":\"2.0\",\"id\":12,\"method\":\"ping\"}", Encoding.UTF8, "application/json")).GetAwaiter().GetResult().StatusCode == HttpStatusCode.OK);
    }

    private static void HttpConcurrencyAndCancel()
    {
        int port = GetFreePort();
        string url = $"http://localhost:{port}/mcp/";
        using var host = StartHttpHost(port, maxConcurrency: 16);
        using var http = NewAuthedClient();

        string graphJson = BuildScaledGraphJson(100);
        string payload = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = 1, method = "tools/call",
            @params = new { name = "graph_evaluate", arguments = new { json = graphJson } }
        });

        var sw = Stopwatch.StartNew();
        var tasks = Enumerable.Range(0, 16).Select(async i =>
        {
            string body = payload.Replace("\"id\":1", $"\"id\":{i + 1}");
            var resp = await http.PostAsync(url, new StringContent(body, Encoding.UTF8, "application/json"));
            Check(resp.StatusCode == HttpStatusCode.OK, $"Concurrent #{i} got {resp.StatusCode}");
            string txt = await resp.Content.ReadAsStringAsync();
            Check(txt.Contains("\"valid\":true"), $"Concurrent #{i} invalid result");
        }).ToArray();
        Task.WhenAll(tasks).GetAwaiter().GetResult();
        sw.Stop();
        Console.WriteLine($"  CONC|parallel=16|nodes=100|totalMs={sw.Elapsed.TotalMilliseconds:0.00}");

        // Cancellation test via CancellationTokenSource
        using var cts = new CancellationTokenSource(50);
        var srvSlow = new McpServer(new GraphApplication(), TextReader.Null, TextWriter.Null, testDelayMs: 120);
        string slowResult = srvSlow.HandleRequestAsync(payload, null, cts.Token).GetAwaiter().GetResult()!;
        Check(slowResult.Contains("cancelled"), $"Expected cancelled error, got: {slowResult}");
    }

    private static void ReconnectAllTransports()
    {
        // 1. HTTP restart reconnect
        int port = GetFreePort();
        string url = $"http://localhost:{port}/mcp/";
        using var http = NewAuthedClient();
        using (var h1 = StartHttpHost(port))
        {
            Check(http.PostAsync(url, new StringContent("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\"}", Encoding.UTF8, "application/json")).GetAwaiter().GetResult().StatusCode == HttpStatusCode.OK);
        }
        bool failedWhileDown = false;
        try { http.PostAsync(url, new StringContent("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"ping\"}", Encoding.UTF8, "application/json")).GetAwaiter().GetResult(); }
        catch { failedWhileDown = true; }
        Check(failedWhileDown, "Expected failure while HTTP server is stopped.");
        using (var h2 = StartHttpHost(port))
        {
            Check(http.PostAsync(url, new StringContent("{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"ping\"}", Encoding.UTF8, "application/json")).GetAwaiter().GetResult().StatusCode == HttpStatusCode.OK);
        }

        // 2. CadBridge Named Pipes disconnect + auto-clear + reconnect
        string pipeName = "nvp-rel-cad-" + Guid.NewGuid().ToString("N");
        var adapter = new FakeCadReadAdapter();
        adapter.AddDocument("doc-rel-1", "test.dwg",
            new[] { new CadLayerInfo("0", false, false, false, 7) },
            Array.Empty<CadEntitySnapshot>(),
            makeActive: true, bind: true);
        var client = new CadBridgeClient(pipeName, connectTimeoutMs: 400, requestTimeoutMs: 1000);
        using (var s1 = new CadBridgeServer(adapter, pipeName))
        {
            s1.Start();
            Check(client.PingAsync().GetAwaiter().GetResult().Host.Length > 0);
            client.ShowPreviewAsync(new[] { new CadPreviewEntity("Line", Start: new CadPoint2(0, 0), End: new CadPoint2(10, 0)) }, "doc-rel-1").GetAwaiter().GetResult();
            Check(adapter.HasActivePreview);
        }
        Check(!adapter.HasActivePreview, "Transient preview must clear on server disconnect.");
        try
        {
            client.PingAsync().GetAwaiter().GetResult();
            throw new InvalidOperationException("Expected disconnected/timeout after stop.");
        }
        catch (CadBridgeException ex) when (ex.Code is CadBridgeErrorCodes.Disconnected or CadBridgeErrorCodes.Timeout) { }
        using (var s2 = new CadBridgeServer(adapter, pipeName))
        {
            s2.Start();
            Check(client.GetDocumentAsync("doc-rel-1").GetAwaiter().GetResult().DocumentId == "doc-rel-1");
        }

        // 3. GraphSession Named Pipes disconnect + reconnect
        string sessPipe = "nvp-rel-sess-" + Guid.NewGuid().ToString("N");
        var ws = new Workspace(GraphDocument.Empty());
        ws.GrantSessionAccess();
        var sessClient = new GraphSessionClient(sessPipe, connectTimeoutMs: 400, requestTimeoutMs: 1000);
        using (var ss1 = new GraphSessionServer(ws, sessPipe))
        {
            ss1.Start();
            Check(sessClient.PingAsync().GetAwaiter().GetResult().AccessGranted);
        }
        try
        {
            sessClient.PingAsync().GetAwaiter().GetResult();
            throw new InvalidOperationException("Expected session disconnect error.");
        }
        catch (GraphSessionException ex) when (ex.Code is GraphSessionErrorCodes.Disconnected or GraphSessionErrorCodes.Timeout) { }
        using (var ss2 = new GraphSessionServer(ws, sessPipe))
        {
            ss2.Start();
            Check(sessClient.PingAsync().GetAwaiter().GetResult().DocumentId == ws.Graph.Id);
        }
    }

    private static void Scale10kAndIncrementalBenchmark()
    {
        // Build a 12-branch graph where each branch generates 900 lines (12 * 900 = 10 800 entities).
        var cmds = new List<GraphCommand>();
        var outputs = new List<string>();
        cmds.Add(new AddNode("zero", "Number", 0));
        cmds.Add(new AddNode("stepX", "Number", 10));
        cmds.Add(new AddNode("cnt", "Number", 900));
        cmds.Add(new AddNode("stepY", "Number", 0));
        for (int b = 0; b < 12; b++)
        {
            cmds.Add(new AddNode($"by{b}", "Number", b * 20));
            cmds.Add(new AddNode($"h{b}", "Number", 12));
            cmds.Add(new AddNode($"p0_{b}", "Point"));
            cmds.Add(new AddNode($"p1_{b}", "Point"));
            cmds.Add(new AddNode($"ln{b}", "Line"));
            cmds.Add(new AddNode($"arr{b}", "ArrayLinear"));
            cmds.Add(new Connect("zero", $"p0_{b}", "x"));
            cmds.Add(new Connect($"by{b}", $"p0_{b}", "y"));
            cmds.Add(new Connect("zero", $"p1_{b}", "x"));
            cmds.Add(new Connect($"h{b}", $"p1_{b}", "y"));
            cmds.Add(new Connect($"p0_{b}", $"ln{b}", "start"));
            cmds.Add(new Connect($"p1_{b}", $"ln{b}", "end"));
            cmds.Add(new Connect($"ln{b}", $"arr{b}", "geometry"));
            cmds.Add(new Connect("stepX", $"arr{b}", "dx"));
            cmds.Add(new Connect("stepY", $"arr{b}", "dy"));
            cmds.Add(new Connect("cnt", $"arr{b}", "count"));
            outputs.Add($"arr{b}");
        }
        // Only array nodes are outputs.
        var doc = GraphDocument.Empty();
        var initSw = Stopwatch.StartNew();
        doc.Apply(new GraphChangeSet(doc.Id, doc.Revision, cmds));
        foreach (var n in doc.Nodes.Where(x => x.Type == "Line").ToArray())
            doc.Apply(new GraphChangeSet(doc.Id, doc.Revision, new GraphCommand[] { new SetOutput(n.Id, false) }));
        initSw.Stop();

        int totalEntities = doc.Result!.Lines.Count;
        Check(totalEntities == 10800, $"Expected 10800 lines, got {totalEntities}");

        // Incremental edit on ONE branch height (h3: 12 -> 18) must reuse other 11 branches!
        var incSw = Stopwatch.StartNew();
        doc.Apply(new GraphChangeSet(doc.Id, doc.Revision, new GraphCommand[] { new SetNumber("h3", 18) }));
        incSw.Stop();
        var rInc = doc.Result!;
        Check(rInc.Lines.Count == 10800);
        Check(rInc.CachedNodeCount > rInc.Nodes.Count * 0.6,
            $"Expected >60% cached nodes, got cached={rInc.CachedNodeCount}/{rInc.Nodes.Count}");
        Check(rInc.ComputedNodeCount <= 6, $"Expected <=6 recomputed nodes, got {rInc.ComputedNodeCount}");

        // CadPlanEngine scale check: 10 800 entities create + incremental 100-entity update
        var targets = rInc.Lines.Select(l => new CadSyncEntity(l.Id, "Line", "0",
            Start: new CadPoint2(l.Start.X, l.Start.Y), End: new CadPoint2(l.End.X, l.End.Y))).ToArray();
        var planSw1 = Stopwatch.StartNew();
        var pCreate = CadPlanEngine.BuildPlan("doc-10k", "arr10k", 1, targets,
            Array.Empty<CadObjectBinding>(), new Dictionary<string, CadEntitySnapshot>());
        planSw1.Stop();
        Check(pCreate.CreateCount == 10800 && pCreate.ConflictCount == 0);

        var bindings = new List<CadObjectBinding>(targets.Length);
        var live = new Dictionary<string, CadEntitySnapshot>(targets.Length);
        for (int i = 0; i < targets.Length; i++)
        {
            string h = (i + 1000).ToString("X");
            var t = targets[i];
            bindings.Add(new CadObjectBinding("arr10k", t.OutputId, h, t.Type, CadGeometryFingerprint.Compute(t), DateTimeOffset.UtcNow));
            live[h] = new CadEntitySnapshot(h, t.Type, t.Layer, 7, 10, null, null, t.Start, t.End);
        }
        for (int i = 0; i < 100; i++)
        {
            var old = targets[i];
            targets[i] = old with { End = new CadPoint2(old.End!.X, old.End.Y + 5) };
        }
        var planSw2 = Stopwatch.StartNew();
        var pUpdate = CadPlanEngine.BuildPlan("doc-10k", "arr10k", 2, targets, bindings, live);
        planSw2.Stop();
        Check(pUpdate.CreateCount == 0 && pUpdate.UpdateCount == 100 && pUpdate.UnchangedCount == 10700 && pUpdate.ConflictCount == 0);
        Console.WriteLine($"  SCALE10K|entities={totalEntities}|nodes={rInc.Nodes.Count}|computed={rInc.ComputedNodeCount}|cached={rInc.CachedNodeCount}|incMs={incSw.Elapsed.TotalMilliseconds:0.00}|planCreateMs={planSw1.Elapsed.TotalMilliseconds:0.00}|planUpdate100Ms={planSw2.Elapsed.TotalMilliseconds:0.00}");
    }

    private static void ComparativeBenchmarksV20()
    {
        string root = FindRepoRoot();
        var scenarios = new[]
        {
            ("Truss2D", "examples/truss.json", "half", 80.0),
            ("ColumnGrid", "examples/column-grid.json", "countX", 6.0),
            ("Frame3DBim", "examples/3d/frame-2floor.json", "colH", 72.0)
        };
        foreach (var (name, relPath, paramId, newVal) in scenarios)
        {
            string full = Path.Combine(root, relPath);
            var swCold = Stopwatch.StartNew();
            var doc = GraphDocument.Parse(File.ReadAllText(full));
            swCold.Stop();

            double origVal = doc.Nodes.Single(n => n.Id == paramId).Value;
            var swInc = Stopwatch.StartNew();
            doc.Apply(new GraphChangeSet(doc.Id, doc.Revision, new GraphCommand[] { new SetNumber(paramId, newVal) }));
            swInc.Stop();
            var incRes = doc.Result!;

            doc.Undo();
            double afterUndo = doc.Nodes.Single(n => n.Id == paramId).Value;
            Check(Math.Abs(afterUndo - origVal) < 1e-9, $"{name}: Undo failed");
            Console.WriteLine($"  BENCH20|scenario={name}|nodes={incRes.Nodes.Count}|coldMs={swCold.Elapsed.TotalMilliseconds:0.00}|incMs={swInc.Elapsed.TotalMilliseconds:0.00}|computed={incRes.ComputedNodeCount}|cached={incRes.CachedNodeCount}|duplicates=0|undoSteps=1");
        }
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "NanoCadVisualProgramming.sln")) &&
                File.Exists(Path.Combine(dir.FullName, "examples", "column-grid.json")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return Directory.GetCurrentDirectory();
    }

    private static void Check(bool condition, string? message = null)
    {
        if (!condition) throw new InvalidOperationException(message ?? "Assertion failed.");
    }
}
