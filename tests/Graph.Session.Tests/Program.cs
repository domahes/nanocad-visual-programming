using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Graph.Core;
using Graph.Editing;
using Graph.Editor.Wpf;

namespace Graph.Session.Tests;

internal static class Program
{
    private static int _passed;

    [STAThread]
    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (args.Length > 0 && args[0] == "--mock-mcp-server")
            return RunMockMcpServer(args.Contains("--slow"));

        try
        {
            RunAsync().GetAwaiter().GetResult();
            Console.WriteLine($"Пройдено {_passed} из {_passed}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"FAIL: {ex}");
            return 1;
        }
    }

    private static async Task RunAsync()
    {
        await Test("Общая сессия: закрытый доступ, согласие, предложение MCP, конкурентное предложение, принятие и 1 Undo", TestSharedSessionLifecycleAsync);
        await Test("Общая сессия: запрет удалённого accept (human-only approval)", TestRemoteAcceptForbiddenAsync);
        await Test("MCP Client: allowlist, вызов реального Graph.Mcp.Server и валидация схемы ответа", TestMcpClientAllowlistAndSchemaAsync);
        await Test("MCP Client: тайм-аут медленного сервера и отклонение неверной схемы ответа", TestMcpClientTimeoutAndInvalidSchemaAsync);
        await Test("Сменный AI-адаптер: работа вне 4 шаблонов, валидация, 1 Undo и отказ при ошибке", TestPluggableModelAdapterAsync);
    }

    private static async Task Test(string name, Func<Task> body)
    {
        await body();
        _passed++;
        Console.WriteLine("OK  " + name);
    }

    private static async Task TestSharedSessionLifecycleAsync()
    {
        string pipe = $"nvp-session-test-{Guid.NewGuid():N}";
        var ws = Workspace.Open("examples/truss.json");
        string mcpDll = Path.Combine(AppContext.BaseDirectory, "Graph.Mcp.Server.dll");
        var entry = new McpServerAllowlistEntry(
            "graph-mcp-session",
            "dotnet",
            new[] { mcpDll, "--root", Directory.GetCurrentDirectory(), "--session-pipe", pipe },
            Directory.GetCurrentDirectory(),
            TimeoutMs: 4000);

        using var server = new GraphSessionServer(ws, pipe);
        server.Start();
        using var mcp = await McpStdioClient.ConnectAsync(entry, new[] { entry });

        // 1. Before user grants access -> access_revoked.
        await ExpectGraphError(() => mcp.CallToolAsync("graph_get", new { path = "session" }),
            GraphSessionErrorCodes.AccessRevoked);

        // 2. Grant access -> MCP reads live WPF document.
        ws.GrantSessionAccess();
        var docJson = await mcp.CallToolAsync("graph_get", new { path = "session" },
            new McpToolResponseSchema(new[]
            {
                new McpToolSchemaField("documentId", JsonValueKind.String),
                new McpToolSchemaField("revision", JsonValueKind.Number),
                new McpToolSchemaField("nodes", JsonValueKind.Array)
            }));
        string docId = docJson.GetProperty("documentId").GetString()!;
        long rev = docJson.GetProperty("revision").GetInt64();
        Check(docId == ws.Graph.Id.ToString() && rev == 0);

        // 3. First proposal arrives in WPF workspace without modifying revision.
        var p1 = await mcp.CallToolAsync("graph_propose_changes", new
        {
            documentId = docId,
            baseRevision = rev,
            description = "Расширить ферму до 160",
            commands = new object[] { new { op = "setNumber", id = "half", value = 80 } }
        }, new McpToolResponseSchema(new[]
        {
            new McpToolSchemaField("proposalId", JsonValueKind.String),
            new McpToolSchemaField("valid", JsonValueKind.True)
        }));
        Check(ws.PendingProposal != null && ws.Graph.Revision == 0 && ws.Graph.Result!.Lines[2].End.X == 120);

        // 4. Competing second proposal while first is pending -> rejected.
        await ExpectGraphError(() => mcp.CallToolAsync("graph_propose_changes", new
        {
            documentId = docId,
            baseRevision = rev,
            commands = new object[] { new { op = "setNumber", id = "half", value = 95 } }
        }), GraphSessionErrorCodes.CompetingProposal);

        // 5. Reject first proposal via MCP, verify workspace is clear, then submit new one.
        string p1Id = p1.GetProperty("proposalId").GetString()!;
        var rej = await mcp.CallToolAsync("graph_reject_proposal", new { proposalId = p1Id });
        Check(rej.GetProperty("status").GetString() == "rejected" && ws.PendingProposal == null);

        await mcp.CallToolAsync("graph_propose_changes", new
        {
            documentId = docId,
            baseRevision = rev,
            description = "Увеличить пролёт",
            commands = new object[] { new { op = "setNumber", id = "half", value = 80 } }
        });

        // 6. Human accepts in WPF -> revision 1, span 160.
        ws.AcceptProposal();
        Check(ws.Graph.Revision == 1 && ws.Graph.Result!.Lines[2].End.X == 160);

        // 7. Stale revision proposal rejected.
        await ExpectGraphError(() => mcp.CallToolAsync("graph_propose_changes", new
        {
            documentId = docId,
            baseRevision = 0,
            commands = new object[] { new { op = "setNumber", id = "half", value = 100 } }
        }), GraphSessionErrorCodes.StaleRevision);

        // 8. Single Undo restores original truss.
        ws.Undo();
        Check(ws.Graph.Result!.Lines[2].End.X == 120);

        // 9. Revoking access immediately blocks reads.
        ws.RevokeSessionAccess();
        await ExpectGraphError(() => mcp.CallToolAsync("graph_get", new { path = "session" }),
            GraphSessionErrorCodes.AccessRevoked);
    }

    private static async Task TestRemoteAcceptForbiddenAsync()
    {
        string pipe = $"nvp-session-forbid-{Guid.NewGuid():N}";
        var ws = Workspace.Open("examples/truss.json");
        ws.GrantSessionAccess();
        using var server = new GraphSessionServer(ws, pipe);
        server.Start();
        var client = new GraphSessionClient(pipe);

        foreach (var forbidden in new[] { "session/accept", "session/apply" })
        {
            var resp = await client.SendRawAsync(new GraphSessionRequest(
                GraphSessionConstants.ProtocolVersion, "f1", forbidden));
            Check(!resp.Ok && resp.Error?.Code == GraphSessionErrorCodes.Forbidden);
        }
    }

    private static async Task TestMcpClientAllowlistAndSchemaAsync()
    {
        string mcpDll = Path.Combine(AppContext.BaseDirectory, "Graph.Mcp.Server.dll");
        var allowed = new McpServerAllowlistEntry(
            "local-graph-mcp", "dotnet", new[] { mcpDll, "--root", Directory.GetCurrentDirectory() },
            Directory.GetCurrentDirectory(), 3000);
        var unlisted = allowed with { Id = "untrusted-mcp" };

        await ExpectGraphError(() => McpStdioClient.ConnectAsync(unlisted, new[] { allowed }), "server_not_allowed");

        using var client = await McpStdioClient.ConnectAsync(allowed, new[] { allowed });
        var tools = await client.ListToolsAsync();
        var expected = new[] { "node_search", "node_describe", "graph_get", "graph_validate", "graph_evaluate", "graph_preview", "graph_propose_changes", "graph_compare", "graph_reject_proposal", "graph_generate_proposal", "table_from_bim", "table_export_proposal", "packages_list", "packages_discover", "graph_sweep", "graph_diagnose_fix", "geometry_export_proposal", "geometry_clash" };
        Check(tools.Count == expected.Length && expected.All(name => tools.Any(t => t.Name == name)));

        var eval = await client.CallToolAsync("graph_evaluate", new { path = "examples/truss.json" },
            new McpToolResponseSchema(new[]
            {
                new McpToolSchemaField("valid", JsonValueKind.True),
                new McpToolSchemaField("lines", JsonValueKind.Array),
                new McpToolSchemaField("nodes", JsonValueKind.Array)
            }));
        Check(eval.GetProperty("lines").GetArrayLength() == 3);
    }

    private static async Task TestMcpClientTimeoutAndInvalidSchemaAsync()
    {
        string selfDll = Path.Combine(AppContext.BaseDirectory, "Graph.Session.Tests.dll");
        var badSchemaEntry = new McpServerAllowlistEntry(
            "mock-bad-schema", "dotnet", new[] { selfDll, "--mock-mcp-server" },
            Directory.GetCurrentDirectory(), 1500);
        using (var client = await McpStdioClient.ConnectAsync(badSchemaEntry, new[] { badSchemaEntry }))
        {
            await ExpectGraphError(() => client.CallToolAsync("calc", new { },
                new McpToolResponseSchema(new[]
                {
                    new McpToolSchemaField("span", JsonValueKind.Number),
                    new McpToolSchemaField("valid", JsonValueKind.True)
                })), "invalid_tool_response");
        }

        var slowEntry = new McpServerAllowlistEntry(
            "mock-slow", "dotnet", new[] { selfDll, "--mock-mcp-server", "--slow" },
            Directory.GetCurrentDirectory(), 200);
        using (var slowClient = await McpStdioClient.ConnectAsync(slowEntry, new[] { slowEntry }))
        {
            await ExpectGraphError(() => slowClient.CallToolAsync("calc", new { }), "timeout");
        }
    }

    private static Task TestPluggableModelAdapterAsync()
    {
        var ws = Workspace.Open("examples/truss.json");
        // Offline template mode still works and still rejects unknown template.
        var trussProp = GraphAssistant.GenerateFromDescription("ферма 8 м с 6 секциями");
        Check(trussProp.TemplateUsed == "parametric_truss" && trussProp.Evaluation.Lines.Count == 19);
        bool unsupported = false;
        try { _ = GraphAssistant.GenerateFromDescription("построй лестницу"); }
        catch (GraphException ex) when (ex.Code == "unsupported_template") { unsupported = true; }
        Check(unsupported);

        // Plugged model adapter generates a custom staircase polyline outside the 4 templates.
        var stairAdapter = new DelegateGraphModelAdapter("MockLLM", (prompt, catalog, _) =>
        {
            Check(catalog.Count >= 40 && prompt.Contains("лестницу"));
            return JsonSerializer.Serialize(new
            {
                version = 1,
                nodes = new object[]
                {
                    new { id = "x0", type = "Number", value = 0 },
                    new { id = "x1", type = "Number", value = 300 },
                    new { id = "x2", type = "Number", value = 600 },
                    new { id = "y0", type = "Number", value = 0 },
                    new { id = "y1", type = "Number", value = 150 },
                    new { id = "y2", type = "Number", value = 300 },
                    new { id = "p0", type = "Point", inputs = new { x = "x0", y = "y0" } },
                    new { id = "p1", type = "Point", inputs = new { x = "x1", y = "y0" } },
                    new { id = "p2", type = "Point", inputs = new { x = "x1", y = "y1" } },
                    new { id = "p3", type = "Point", inputs = new { x = "x2", y = "y1" } },
                    new { id = "p4", type = "Point", inputs = new { x = "x2", y = "y2" } },
                    new { id = "s1", type = "Line", inputs = new { start = "p0", end = "p1" } },
                    new { id = "s2", type = "Line", inputs = new { start = "p1", end = "p2" } },
                    new { id = "s3", type = "Line", inputs = new { start = "p2", end = "p3" } },
                    new { id = "s4", type = "Line", inputs = new { start = "p3", end = "p4" } }
                },
                outputs = new[] { "s1", "s2", "s3", "s4" }
            });
        });

        ws.ModelAdapter = stairAdapter;
        var proposal = ws.ProposeFromDescription("построй лестницу из 2 ступеней");
        Check(proposal.Preview.Error == null && proposal.Preview.Result!.Lines.Count == 4);
        ws.AcceptProposal();
        Check(ws.Graph.Result!.Lines.Count == 4);
        ws.Undo();
        Check(ws.Graph.Result!.Lines.Count == 3);

        // Faulty model adapter output is rejected safely without altering workspace.
        var badAdapter = new DelegateGraphModelAdapter("BrokenLLM", (_, _, _) => "{\"version\":1,\"nodes\":[],\"outputs\":[]}");
        bool rejected = false;
        try { ws.ProposeFromDescription("сломанная модель", badAdapter); }
        catch (GraphException) { rejected = true; }
        Check(rejected && ws.Graph.Result!.Lines.Count == 3);
        return Task.CompletedTask;
    }

    private static int RunMockMcpServer(bool slow)
    {
        string? line;
        while ((line = Console.In.ReadLine()) != null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var obj = JsonNode.Parse(line)!.AsObject();
            if (!obj.ContainsKey("id")) continue;
            var id = JsonNode.Parse(obj["id"]!.ToJsonString());
            string method = obj["method"]!.GetValue<string>();
            if (method == "initialize")
            {
                WriteJson(new { jsonrpc = "2.0", id, result = new { protocolVersion = "2026-07-28", capabilities = new { tools = new { } } } });
            }
            else if (method == "tools/call")
            {
                if (slow) Thread.Sleep(1200);
                // Intentionally return wrong type for "span" (string instead of number) to test schema guard.
                WriteJson(new
                {
                    jsonrpc = "2.0",
                    id,
                    result = new
                    {
                        isError = false,
                        structuredContent = new { span = "NOT_A_NUMBER", valid = true }
                    }
                });
            }
        }
        return 0;
    }

    private static void WriteJson(object payload)
    {
        Console.Out.WriteLine(JsonSerializer.Serialize(payload));
        Console.Out.Flush();
    }

    private static async Task ExpectGraphError(Func<Task> action, string expectedCode)
    {
        try
        {
            await action();
            throw new Exception($"Expected GraphException/GraphSessionException '{expectedCode}' but succeeded.");
        }
        catch (GraphException ex) when (ex.Code == expectedCode) { }
        catch (GraphSessionException ex) when (ex.Code == expectedCode) { }
    }

    private static void Check(bool ok, [CallerArgumentExpression("ok")] string? expr = null)
    {
        if (!ok) throw new Exception($"Assertion failed: {expr}");
    }
}
