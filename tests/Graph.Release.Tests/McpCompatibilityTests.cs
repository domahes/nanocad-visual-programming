using System;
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
using Graph.Core;
using Graph.Editing;

namespace Graph.Release.Tests;

internal static class McpCompatibilityTests
{
    private const string SessionHeader = "Mcp-Session-Id";
    private static readonly string[] Versions =
    {
        "2024-11-05", "2025-03-26", "2025-06-18", "2025-11-25", "2026-07-28"
    };

    public static void Run(string repoRoot, string buildDir) =>
        RunAsync(repoRoot, buildDir).GetAwaiter().GetResult();

    private static async Task RunAsync(string repoRoot, string buildDir)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        string dll = Path.GetFullPath(Path.Combine(buildDir, "Graph.Mcp.Server.dll"));
        string fixture = Path.GetFullPath(Path.Combine(repoRoot,
            "tests", "Graph.Release.Tests", "Fixtures", "mcp-stdio-server.ps1"));
        if (!File.Exists(dll)) throw new FileNotFoundException("MCP server assembly is missing.", dll);
        if (!File.Exists(fixture)) throw new FileNotFoundException("Independent MCP fixture is missing.", fixture);
        var ct = deadline.Token;
        await CheckIndependentStdio(dll, repoRoot, ct).ConfigureAwait(false);
        await CheckProductClient(dll, fixture, repoRoot, ct).ConfigureAwait(false);
        await CheckIndependentHttp(dll, repoRoot, ct).ConfigureAwait(false);
    }

    private static object Initialization(string version) => new
    {
        protocolVersion = version,
        capabilities = new { },
        clientInfo = new { name = "release-wire-client", version = "1.0" }
    };

    private static string Request(string method, object? args, int? id)
    {
        var request = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method };
        if (args != null) request["params"] = JsonSerializer.SerializeToNode(args);
        if (id != null) request["id"] = id.Value;
        return request.ToJsonString();
    }

    private static object EvaluateTruss(object? progress = null) => new
    {
        name = "graph_evaluate",
        arguments = new { path = "examples/truss.json" },
        _meta = progress
    };

    private static async Task CheckIndependentStdio(string dll, string root, CancellationToken ct)
    {
        foreach (string version in Versions)
        {
            using var host = StartHost("dotnet", Path.GetDirectoryName(dll)!, dll, "--root", root,
                "--test-delay-ms", version == Versions[^1] ? "150" : "0");
            var proc = host.Process;
            int nextId = 0;
            Task Send(string method, object? args = null, int? id = null) =>
                proc.StandardInput.WriteLineAsync(Request(method, args, id)).WaitAsync(ct);

            async Task<JsonNode> Call(string method, object? args = null)
            {
                int id = ++nextId;
                await Send(method, args, id).ConfigureAwait(false);
                var response = await Read(proc, ct).ConfigureAwait(false);
                Check((int?)response["id"] == id, $"stdio response id for {method}");
                return response;
            }

            var init = await Call("initialize", Initialization(version)).ConfigureAwait(false);
            CheckNegotiation(init, version, "stdio");
            await Send("notifications/initialized").ConfigureAwait(false);
            CheckToolList(await Call("tools/list").ConfigureAwait(false), "stdio");

            var catalog = await Call("resources/read", new { uri = "graph://schema/version/1" }).ConfigureAwait(false);
            var resource = catalog["result"]?["contents"]?[0];
            Check((string?)resource?["mimeType"] == "application/schema+json" &&
                (string?)JsonNode.Parse((string)resource!["text"]!)?["$id"] == "graph://schema/version/1",
                "stdio resources/read returns schema");
            var prompt = await Call("prompts/get", new { name = "explain_graph" }).ConfigureAwait(false);
            Check((string?)prompt["result"]?["messages"]?[0]?["content"]?["type"] == "text", "stdio prompts/get text");

            var truss = await Call("tools/call", EvaluateTruss()).ConfigureAwait(false);
            CheckTruss(truss, "stdio");
            var invalid = await Call("tools/call", new { arguments = new { } }).ConfigureAwait(false);
            Check((int?)invalid["error"]?["code"] == -32602, "missing tool name returns -32602");
            var escaped = await Call("prompts/get", new
            {
                name = "explain_graph",
                arguments = new { path = "../outside-release-test-root.json" }
            }).ConfigureAwait(false);
            Check((int?)escaped["error"]?["code"] == -32001, "prompt file outside graph root returns -32001");

            if (version == Versions[^1])
            {
                int evaluationId = ++nextId;
                await Send("tools/call", EvaluateTruss(new { progressToken = "release-evaluate" }), evaluationId)
                    .ConfigureAwait(false);
                var progress = await Read(proc, ct).ConfigureAwait(false);
                Check((string?)progress["method"] == "notifications/progress" &&
                    (string?)progress["params"]?["progressToken"] == "release-evaluate", "stdio progress");
                await Send("notifications/cancelled", new { requestId = evaluationId }).ConfigureAwait(false);
                JsonNode cancelled;
                do { cancelled = await Read(proc, ct).ConfigureAwait(false); }
                while (cancelled["id"] == null);
                Check((int?)cancelled["id"] == evaluationId &&
                    (string?)cancelled["result"]?["structuredContent"]?["error"]?["code"] == "cancelled", "stdio cancellation");
                var ping = await Call("ping").ConfigureAwait(false);
                Check(ping["result"] is JsonObject, "stdio remains available after cancellation");

                await proc.StandardInput.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"id\":51,\"method\":17}")
                    .WaitAsync(ct).ConfigureAwait(false);
                Check((int?)(await Read(proc, ct).ConfigureAwait(false))["error"]?["code"] == -32600,
                    "malformed method returns -32600");
            }
        }
        Console.WriteLine("  MCPCOMPAT|transport=stdio|client=independent JSON-RPC|versions=" + string.Join(",", Versions));
    }

    private static async Task CheckIndependentHttp(string dll, string root, CancellationToken ct)
    {
        int port;
        var reserve = new TcpListener(IPAddress.Loopback, 0);
        reserve.Start();
        try { port = ((IPEndPoint)reserve.LocalEndpoint).Port; }
        finally { reserve.Stop(); }
        var url = new Uri($"http://localhost:{port}/mcp/");
        const string tokenEnv = "NVP_RELEASE_TEST_TOKEN";
        string token = Guid.NewGuid().ToString("N");
        var start = StartInfo("dotnet", Path.GetDirectoryName(dll)!, dll, "--root", root,
            "--http", url.AbsoluteUri, "--auth-token-env", tokenEnv);
        start.Environment[tokenEnv] = token;
        using var server = new ChildProcess(start);
        var process = server.Process;
        string? startup = await process.StandardError.ReadLineAsync().WaitAsync(ct).ConfigureAwait(false);
        Check(startup?.StartsWith("MCP Streamable HTTP listening on ", StringComparison.Ordinal) == true,
            $"HTTP host startup ({startup ?? "no output"})");

        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        async Task<HttpResponseMessage> Send(string method, object? args = null, int? id = null,
            string? session = null, string? protocol = null, bool sse = false,
            bool auth = true, string? origin = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(Request(method, args, id), Encoding.UTF8, "application/json")
            };
            if (auth) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (origin != null) request.Headers.Add("Origin", origin);
            if (session != null) request.Headers.Add(SessionHeader, session);
            if (protocol != null) request.Headers.Add("MCP-Protocol-Version", protocol);
            if (sse)
            {
                request.Headers.Accept.ParseAdd("application/json");
                request.Headers.Accept.ParseAdd("text/event-stream");
            }
            return await http.SendAsync(request, ct).ConfigureAwait(false);
        }

        using (var unauthorized = await Send("ping", id: 1, auth: false).ConfigureAwait(false))
            Check(unauthorized.StatusCode == HttpStatusCode.Unauthorized, "HTTP requires Bearer");
        using (var forbiddenOrigin = await Send("ping", id: 1, origin: "https://external.invalid").ConfigureAwait(false))
            Check(forbiddenOrigin.StatusCode == HttpStatusCode.Forbidden, "HTTP rejects unapproved Origin");

        foreach (string version in Versions.Skip(1))
        {
            using var initialized = await Send("initialize", Initialization(version), 1).ConfigureAwait(false);
            initialized.EnsureSuccessStatusCode();
            string session = initialized.Headers.GetValues(SessionHeader).Single();
            Check(!string.IsNullOrEmpty(session), "HTTP session ID");
            CheckNegotiation(await ReadHttp(initialized, ct).ConfigureAwait(false), version, "HTTP");

            using var notification = await Send("notifications/initialized", session: session, protocol: version)
                .ConfigureAwait(false);
            Check(notification.StatusCode == HttpStatusCode.Accepted, "HTTP notification returns 202");

            using var listed = await Send("tools/list", id: 2, session: session, protocol: version).ConfigureAwait(false);
            CheckToolList(await ReadHttp(listed, ct).ConfigureAwait(false), "HTTP");

            using var accessDenied = await Send("prompts/get", new
            {
                name = "explain_graph",
                arguments = new { path = "../outside-release-test-root.json" }
            }, 5, session, version).ConfigureAwait(false);
            Check((int?)(await ReadHttp(accessDenied, ct).ConfigureAwait(false))["error"]?["code"] == -32001,
                "HTTP prompt file outside graph root returns -32001");

            using var evaluation = await Send("tools/call", EvaluateTruss(new { progressToken = 314 }), 3, session, version,
                sse: true).ConfigureAwait(false);
            evaluation.EnsureSuccessStatusCode();
            Check(evaluation.Content.Headers.ContentType?.MediaType == "text/event-stream", "HTTP SSE content type");
            string sse = await evaluation.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var messages = sse.Split('\n')
                .Where(line => line.StartsWith("data: ", StringComparison.Ordinal))
                .Select(line => JsonNode.Parse(line.Substring(6))!).ToArray();
            Check(messages.Any(m => (string?)m["method"] == "notifications/progress" &&
                (int?)m["params"]?["progressToken"] == 314), "HTTP SSE progress");
            CheckTruss(messages.Single(m => (int?)m["id"] == 3), "HTTP SSE");

            using var delete = new HttpRequestMessage(HttpMethod.Delete, url);
            delete.Headers.Add(SessionHeader, session);
            delete.Headers.Add("MCP-Protocol-Version", version);
            delete.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var deleted = await http.SendAsync(delete, ct).ConfigureAwait(false);
            Check(deleted.StatusCode == HttpStatusCode.OK, "HTTP DELETE session");
            using var afterDelete = await Send("ping", id: 4, session: session, protocol: version).ConfigureAwait(false);
            Check(afterDelete.StatusCode == HttpStatusCode.NotFound, "HTTP expired session returns 404");
        }
        Console.WriteLine("  MCPCOMPAT|transport=http|client=independent HttpClient|versions=" + string.Join(",", Versions.Skip(1)));
    }

    private static async Task CheckProductClient(string dll, string fixture, string root, CancellationToken ct)
    {
        var product = new McpServerAllowlistEntry("product", "dotnet", new[] { dll, "--root", root }, TimeoutMs: 8000);
        using (var client = await McpStdioClient.ConnectAsync(product, new[] { product }, ct).ConfigureAwait(false))
        {
            Check(client.ProtocolVersion == Versions[^1], "built-in client negotiates current version");
            var tools = await client.ListToolsAsync(ct).ConfigureAwait(false);
            Check(tools.Any(t => t.Name == "node_search"), "built-in client lists product tools");
            var search = await client.CallToolAsync("node_search", new { query = "Circle" }, ct: ct).ConfigureAwait(false);
            Check(search.GetProperty("nodes").EnumerateArray().Any(n => n.GetProperty("type").GetString() == "Circle"),
                "built-in client searches product catalog");
            var result = await client.CallToolAsync("graph_evaluate", new { path = "examples/truss.json" }, ct: ct)
                .ConfigureAwait(false);
            Check(result.GetProperty("lines").GetArrayLength() == 3, "built-in client evaluates product graph");
        }

        var peer = new McpServerAllowlistEntry("fixture", "pwsh",
            new[] { "-NoProfile", "-NonInteractive", "-File", fixture }, TimeoutMs: 8000);
        var schema = new McpToolResponseSchema(new[] { new McpToolSchemaField("span", JsonValueKind.Number) });
        using (var host = StartHost(peer.Command, root, peer.Arguments.ToArray()))
        {
            var proc = host.Process;
            await proc.StandardInput.WriteLineAsync(Request("initialize", Initialization(Versions[^1]), 1))
                .WaitAsync(ct).ConfigureAwait(false);
            var init = await Read(proc, ct).ConfigureAwait(false);
            Check((int?)init["id"] == 1 && (string?)init["result"]?["protocolVersion"] == "2024-11-05",
                "independent stdio client negotiates with fixture");
            await proc.StandardInput.WriteLineAsync(Request("notifications/initialized", null, null))
                .WaitAsync(ct).ConfigureAwait(false);
            await proc.StandardInput.WriteLineAsync(Request("tools/call", new { name = "measure", arguments = new { span = 80 } }, 2))
                .WaitAsync(ct).ConfigureAwait(false);
            var measured = await Read(proc, ct).ConfigureAwait(false);
            Check((int?)measured["id"] == 2 &&
                (int?)JsonNode.Parse((string)measured["result"]!["content"]![0]!["text"]!)?["span"] == 80,
                "independent stdio client reads fixture text content");
        }
        using (var client = await McpStdioClient.ConnectAsync(peer, new[] { peer }, ct).ConfigureAwait(false))
        {
            Check(client.ProtocolVersion == "2024-11-05", "built-in client accepts older negotiated version");
            Check((await client.ListToolsAsync(ct).ConfigureAwait(false)).Single().Name == "measure",
                "built-in client lists independent peer tools");

            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cancel.CancelAfter(100);
            try
            {
                await client.CallToolAsync("measure", new { mode = "delay", span = 99 }, schema, cancel.Token)
                    .ConfigureAwait(false);
                throw new InvalidOperationException("Expected MCP call cancellation.");
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested && !ct.IsCancellationRequested) { }

            var recovered = await client.CallToolAsync("measure", new { span = 120 }, schema, ct).ConfigureAwait(false);
            Check(recovered.GetProperty("span").GetInt32() == 120, "built-in client ignores late response to a cancelled call");
        }

        var allowed = new[] { new AllowedMcpTool(peer, "measure", schema) };
        var settings = new ManualNodeSettings(ServerId: "fixture", ToolName: "measure", ArgumentsJson: "{\"span\":120}",
            TimeoutMs: 8000);
        var pinned = await ManualNodeRunner.RunAsync("McpToolNode", "measure", settings, tools: allowed, ct: ct)
            .ConfigureAwait(false);
        Check(pinned.PinnedValue != null && pinned.PinnedAt != null && pinned.Source == "fixture/measure" &&
            JsonNode.Parse(pinned.PinnedValue)?["span"]?.GetValue<int>() == 120, "manual MCP node pins validated response");

        await ExpectGraphError(() => ManualNodeRunner.RunAsync("McpToolNode", "measure",
            pinned with { ArgumentsJson = "{\"mode\":\"wrong-type\"}" }, tools: allowed, ct: ct), "invalid_tool_response")
            .ConfigureAwait(false);
        await ExpectGraphError(() => ManualNodeRunner.RunAsync("McpToolNode", "measure", pinned with
        {
            ArgumentsJson = "{\"mode\":\"delay\",\"span\":99,\"delayMs\":4500}", TimeoutMs = 2500
        }, tools: allowed, ct: ct), "timeout").ConfigureAwait(false);
        Check(JsonNode.Parse(pinned.PinnedValue!)?["span"]?.GetValue<int>() == 120, "timeout and type error preserve original pin");

        var unsupported = peer with { Arguments = peer.Arguments.Append("-UnsupportedVersion").ToArray() };
        await ExpectGraphError(() => McpStdioClient.ConnectAsync(unsupported, new[] { unsupported }, ct),
            "unsupported_protocol").ConfigureAwait(false);
        Console.WriteLine("  MCPCOMPAT|client=McpStdioClient+ManualNodeRunner|servers=Graph.Mcp.Server,PowerShell fixture");
    }

    private static async Task ExpectGraphError(Func<Task> call, string expected)
    {
        try { await call().ConfigureAwait(false); }
        catch (GraphException ex) when (ex.Code == expected) { return; }
        throw new InvalidOperationException($"Expected MCP error {expected}.");
    }

    private static void CheckNegotiation(JsonNode init, string version, string transport)
    {
        var result = init["result"];
        Check((string?)result?["protocolVersion"] == version &&
            (string?)result?["serverInfo"]?["version"] == "1.0.0", $"{transport} handshake {version}");
    }

    private static void CheckToolList(JsonNode result, string transport)
    {
        var tools = result["result"]?["tools"]?.AsArray() ?? throw new InvalidOperationException($"{transport} tools/list");
        Check(tools.Any(x => (string?)x?["name"] == "graph_evaluate"), $"{transport} graph_evaluate advertised");
    }

    private static void CheckTruss(JsonNode response, string transport)
    {
        var graph = response["result"]?["structuredContent"];
        Check((bool?)graph?["valid"] == true && graph?["lines"]?.AsArray().Count == 3 &&
            (double?)graph["lines"]![2]!["end"]!["x"] == 120 &&
            (double?)graph["lines"]![2]!["end"]!["y"] == 0, $"{transport} truss geometry");
    }

    private static async Task<JsonNode> Read(Process server, CancellationToken ct)
    {
        string? line = await server.StandardOutput.ReadLineAsync().WaitAsync(ct).ConfigureAwait(false);
        return JsonNode.Parse(line ?? throw new InvalidOperationException("MCP server closed stdout."))!;
    }

    private static async Task<JsonNode> ReadHttp(HttpResponseMessage response, CancellationToken ct)
    {
        response.EnsureSuccessStatusCode();
        string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return JsonNode.Parse(body)!;
    }

    private static void Check(bool ok, string test)
    {
        if (!ok) throw new InvalidOperationException($"MCP compatibility: {test}.");
    }

    private static ChildProcess StartHost(string command, string directory, params string[] args) =>
        new(StartInfo(command, directory, args));

    private static ProcessStartInfo StartInfo(string command, string directory, params string[] args)
    {
        var start = new ProcessStartInfo(command)
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false)
        };
        foreach (string arg in args) start.ArgumentList.Add(arg);
        return start;
    }

    private sealed class ChildProcess : IDisposable
    {
        public Process Process { get; }

        public ChildProcess(ProcessStartInfo start) =>
            Process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start MCP child process.");

        public void Dispose()
        {
            try
            {
                Process.StandardInput.Close();
                if (!Process.WaitForExit(250))
                {
                    Process.Kill(entireProcessTree: true);
                    Process.WaitForExit(2000);
                }
            }
            finally { Process.Dispose(); }
        }
    }
}
