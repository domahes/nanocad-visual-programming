using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Graph.Core;

namespace Graph.Editing.Tests;

internal static class Program
{
    private static GraphDocument Truss() => GraphDocument.Parse(File.ReadAllText("examples/truss.json"));
    private static GraphChangeSet Change(GraphDocument doc, params GraphCommand[] commands) =>
        new(doc.Id, doc.Revision, commands);

    private static int Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        var tests = new (string Name, Action Run)[]
        {
            ("Freeze: JSON / NVP / migrate / cache / Undo / L2 guard", FreezeEditingTests.PersistenceAndUndo),
            ("Parameter Sweep: grid, Pareto, diagnostics, L2 table payload", SweepTrustTests.GridParetoAndDiagnostic),
            ("Parameter Sweep: reproducible Latin Hypercube and safety", SweepTrustTests.SeededLatinHypercube),
            ("Signed package: trust keys, exact payload and installation", SweepTrustTests.SignedPackageLifecycle),
            ("Порты и типы данных", Catalog),
            ("Предпросмотр без изменений и отмена пакета", TrussPreview),
            ("Черновик и сборка с нуля", BuildGraph),
            ("Проверка и переподключение входов", Reconnect),
            ("Отказ при цикле даже без выходов", Cycle),
            ("Удаление общих входов и выходов", Remove),
            ("Ограничение области и ревизии предложения", Revision),
            ("Атомарный отказ и сохранение повтора", RejectedBatch),
            ("Порядок выходов и совместимость с JSON v1", RoundTrip),
            ("Численные ошибки блокируют экспорт", NumericErrors),
            ("Ограничения узлов и команд", Limits),
            ("История ограничена и ветвится", UndoLimit),
            ("Множественные диагностики черновика", MultipleDiagnostics),
            ("Переименование узлов и обновление связей", RenameNodes),
            ("Сборка фермы с нуля и быстрое переподключение", AssembleAndReconnect),
            ("Ручной и автоматический режимы выполнения", ManualAndAutoModes),
            ("Промежуточные значения Watch при ошибке и кэш документа", WatchAndCache),
            ("GraphApplication и ограничения доступа L0-L1", ApplicationSecurity),
            ("GraphApplication: ресурсы и шаблоны запросов", ApplicationContext),
            ("Boolean/String узлы, ProposeChanges и GraphAssistant", AssistantAndProposals),
            ("Сравнение габаритов дуги и SVG полного оборота", ArcPreview),
            ("Неподдерживаемый запрос и ошибочная замена графа", InvalidProposal),
            ("Предложения: diff геометрии, отклонение, принятие (1 Undo) и устаревшая ревизия", ProposalLifecycle),
            ("Проект NVP: группы и заметки (round-trip и совместимость)", ProjectGroupsAndNotes),
            ("Lacing и List@Level: команды, Undo, кэш, JSON/NVP/миграция и отказ", LacingAndLevels),
            ("Таблицы CSV/JSON/XLSX и политика L2 (TableExchange)", TableExchangeAndSecurity)
        };
        int failed = 0;
        foreach (var (name, run) in tests)
        {
            try { run(); Console.WriteLine($"OK  {name}"); }
            catch (Exception ex) { failed++; Console.Error.WriteLine($"FAIL  {name} — {ex}"); }
        }
        Console.WriteLine($"Пройдено {tests.Length - failed} из {tests.Length}");
        return failed == 0 ? 0 : 1;
    }

    private static void Catalog()
    {
        Check(NodeCatalog.Types.Count == 200 && NodeCatalog.Ports("Number").Count == 0);
        Check(NodeCatalog.Ports("Point").SequenceEqual(new[] { "x", "y" }));
        Check(NodeCatalog.OutputType("Add") == NodeCatalog.InputType("Point", "x"));
        Check(NodeCatalog.OutputType("Point") == NodeCatalog.InputType("Line", "end"));
        Check(NodeCatalog.IsCompatible("Line", "Geometry"));
        Check(NodeCatalog.IsCompatible("Circle", "GeometryList"));
        Check(!NodeCatalog.IsCompatible("Point", "Number"));
        Reject("unknown_port", () => NodeCatalog.InputType("Line", "x"));
    }

    private static void TrussPreview()
    {
        var doc = Truss();
        var before = doc.Nodes;
        GraphCommand[] commands = { new SetNumber("half", 80), new SetNumber("rise", 50) };
        var batch = Change(doc, commands);
        var preview = doc.Preview(batch);
        commands[1] = new SetNumber("rise", 99);
        Check(preview.Error == null && preview.Result!.Lines[0].End == new Point2(80, 50));
        Check(doc.Result!.Lines[2].End == new Point2(120, 0) && !doc.CanUndo && doc.Revision == 0);
        doc.Apply(batch);
        Check(doc.Result!.Lines[2].End == new Point2(160, 0) && doc.Revision == 1);
        Check(before.Single(n => n.Id == "half").Value == 60);
        Check(doc.Result.Lines.SequenceEqual(preview.Result!.Lines));
        doc.Undo();
        Check(!doc.CanUndo && doc.CanRedo && doc.Result!.Lines[0].End == new Point2(60, 35));
        doc.Redo();
        Check(doc.Revision == 3 && doc.Result!.Lines[0].End == new Point2(80, 50));
    }

    private static void BuildGraph()
    {
        var doc = GraphDocument.Empty();
        Check(doc.Error?.Code == "no_output");
        doc.Apply(Change(doc, new AddNode("L", "Line")));
        Check(doc.Error is { Code: "missing_input", NodeId: "L", Port: "start" });
        Reject("missing_input", () => doc.ToJson());
        doc.Apply(Change(doc, new AddNode("x", "Number", 4), new AddNode("ноль", "Number"),
            new AddNode("a", "Point"), new AddNode("b", "Point"),
            new Connect("ноль", "a", "x"), new Connect("ноль", "a", "y"),
            new Connect("x", "b", "x"), new Connect("ноль", "b", "y"),
            new Connect("a", "L", "start"), new Connect("b", "L", "end")));
        Check(GraphEngine.Evaluate(doc.ToJson()).Lines.Single() == new Segment("L", new(0, 0), new(4, 0)));
        doc.Apply(Change(doc, new SetOutput("L", false)));
        Check(doc.Result == null && doc.Error?.Code == "no_output");
        Reject("no_output", () => doc.ToJson());
    }

    private static void Reconnect()
    {
        var doc = Truss();
        Reject("type_mismatch", () => doc.Apply(Change(doc, new Connect("left", "span", "a"))));
        Reject("unknown_port", () => doc.Apply(Change(doc, new Connect("half", "top", "z"))));
        doc.Apply(Change(doc, new Connect("rise", "top", "x")));
        Check(doc.Result!.Lines[0].End == new Point2(35, 35));
        doc.Apply(Change(doc, new Disconnect("top", "x")));
        Check(doc.Error is { NodeId: "top", Port: "x" });
        doc.Undo();
        Check(doc.Result!.Lines[0].End == new Point2(35, 35));
        doc.Undo();
        Check(doc.Result!.Lines[0].End == new Point2(60, 35));
    }

    private static void Cycle()
    {
        var doc = GraphDocument.FromDraft(new GraphCommand[]
        {
            new AddNode("a", "Add"), new AddNode("b", "Add"), new Connect("a", "b", "a")
        });
        Check(!doc.CanUndo && doc.Revision == 0);
        Reject("cycle", () => doc.Apply(Change(doc, new Connect("b", "a", "b"))));
        Reject("cycle", () => doc.Apply(Change(doc, new Connect("a", "a", "b"))));
        Check(!doc.CanUndo && doc.Revision == 0);
    }

    private static void Remove()
    {
        var doc = Truss();
        doc.Apply(Change(doc, new RemoveNode("half"), new RemoveNode("base")));
        Check(doc.Nodes.Single(n => n.Id == "span").Inputs.Count == 0);
        Check(doc.Nodes.All(n => !n.Inputs.Values.Contains("half")) && !doc.Outputs.Contains("base"));
        doc.Undo();
        Check(doc.Nodes.Single(n => n.Id == "span").Inputs.Count == 2 && doc.Result!.Lines.Count == 3);
    }

    private static void Revision()
    {
        var doc = Truss();
        var batch = Change(doc, new SetNumber("rise", 50));
        Reject("wrong_document", () => Truss().Preview(batch));
        doc.Apply(batch);
        Reject("stale_revision", () => doc.Apply(batch));
        doc.Undo();
        Reject("stale_revision", () => doc.Apply(batch));
        Check(doc.CanRedo && doc.Revision == 2);
    }

    private static void RejectedBatch()
    {
        var doc = Truss();
        var start = doc.ToJson();
        doc.Apply(Change(doc, new SetNumber("rise", 99)));
        doc.Undo();
        var batch = Change(doc, new RemoveNode("top"), new Connect("top", "base", "start"));
        Reject("missing_node", () => doc.Apply(batch));
        Check(doc.CanRedo && !doc.CanUndo && doc.ToJson() == start && doc.Revision == 2);
    }

    private static void RoundTrip()
    {
        var doc = Truss();
        doc.Apply(Change(doc, new SetOutput("leftSlope", false), new SetOutput("rightSlope", false),
            new SetOutput("leftSlope", true)));
        var json = doc.ToJson();
        Check(GraphEngine.Evaluate(json).Lines.Select(l => l.Id).SequenceEqual(new[] { "base", "leftSlope" }));
        var reloaded = GraphDocument.Parse(json);
        Check(reloaded.ToJson() == json && reloaded.Revision == 0 && !reloaded.CanUndo);
    }

    private static void NumericErrors()
    {
        var doc = Truss();
        doc.Apply(Change(doc, new SetNumber("half", 0)));
        Check(doc.Error is { Code: "zero_length", NodeId: "base" } && doc.Result == null);
        Reject("zero_length", () => doc.ToJson());
        doc.Apply(Change(doc, new SetNumber("half", double.MaxValue)));
        Check(doc.Error is { Code: "overflow", NodeId: "span" });
        doc.Apply(Change(doc, new SetNumber("half", 11.25)));
        Check(doc.Error == null && GraphEngine.Evaluate(doc.ToJson()).Lines[2].End.X == 22.5);
    }

    private static void Limits()
    {
        var doc = Truss();
        Reject("invalid_id", () => doc.Apply(Change(doc, new AddNode(" ", "Point"))));
        Reject("duplicate_id", () => doc.Apply(Change(doc, new AddNode("top", "Point"))));
        Reject("invalid_value", () => doc.Apply(Change(doc, new SetNumber("rise", double.NaN))));
        Reject("invalid_output", () => doc.Apply(Change(doc, new SetOutput("rise", true))));
        Reject("unknown_type", () => doc.Apply(Change(doc, new AddNode("n", "Unsupported"))));
        Reject("empty_changes", () => doc.Apply(Change(doc)));
        Reject("missing_node", () => doc.Apply(Change(doc, new Connect(null!, "base", "start"))));
        var commands = Enumerable.Range(0, GraphEngine.MaxNodes + 1).Select(i => new AddNode($"n{i}", "Number")).ToArray();
        Reject("node_limit", () => GraphDocument.FromDraft(commands));

        // Longest supported chain. All node references point to a later array position.
        var chain = new List<GraphCommand> {
            new AddNode("L", "Line"), new AddNode("a", "Point"), new AddNode("b", "Point")
        };
        for (int i = 252; i > 0; i--) chain.Add(new AddNode($"n{i}", "Add"));
        chain.Add(new AddNode("n0", "Number", 1));
        for (int i = 252; i > 0; i--)
        {
            chain.Add(new Connect($"n{i - 1}", $"n{i}", "a"));
            chain.Add(new Connect("n0", $"n{i}", "b"));
        }
        chain.AddRange(new GraphCommand[] {
            new Connect("n0", "a", "x"), new Connect("n0", "a", "y"),
            new Connect("n252", "b", "x"), new Connect("n0", "b", "y"),
            new Connect("a", "L", "start"), new Connect("b", "L", "end")
        });
        var longest = GraphDocument.FromDraft(chain);
        Check(GraphDocument.Parse(longest.ToJson()).Result!.Lines.Single().End.X == 253);
        Reject("cycle", () => longest.Apply(Change(longest, new Connect("n252", "n1", "a"))));
    }

    private static void UndoLimit()
    {
        var doc = Truss();
        for (int i = 1; i <= GraphDocument.HistoryLimit + 1; i++)
            doc.Apply(Change(doc, new SetNumber("rise", i)));
        while (doc.CanUndo) doc.Undo();
        Check(doc.Result!.Lines[0].End.Y == 1);
        doc.Apply(Change(doc, new SetNumber("rise", 50)));
        Check(!doc.CanRedo);
    }

    private static void MultipleDiagnostics()
    {
        var doc = GraphDocument.FromDraft(new GraphCommand[]
        {
            new AddNode("sum", "Add"),
            new AddNode("pt", "Point")
        });
        Check(doc.Diagnostics.Count == 5);
        Check(doc.Diagnostics.Count(d => d.Code == "missing_input") == 4);
        Check(doc.Diagnostics.Any(d => d.Code == "no_output"));
        Check(doc.Error == doc.Diagnostics[0]);
        Reject("missing_input", () => doc.ToJson());
    }

    private static void RenameNodes()
    {
        var doc = Truss();
        var originalLines = doc.Result!.Lines;
        var originalOrder = doc.Outputs.ToArray();
        doc.Apply(Change(doc, new RenameNode("half", "halfSpan"), new RenameNode("base", "bottomChord")));
        Check(doc.Nodes.Any(n => n.Id == "halfSpan") && doc.Nodes.All(n => n.Id != "half"));
        Check(doc.Nodes.Single(n => n.Id == "span").Inputs["a"] == "halfSpan");
        Check(doc.Nodes.Single(n => n.Id == "top").Inputs["x"] == "halfSpan");
        Check(doc.Outputs.SequenceEqual(originalOrder.Select(id => id == "base" ? "bottomChord" : id)));
        Check(doc.Result!.Lines.Count == originalLines.Count &&
            doc.Result.Lines[0].End == originalLines[0].End &&
            doc.Result.Lines[2].End == originalLines[2].End &&
            doc.Result.Lines[2].Id == "bottomChord");
        Reject("duplicate_id", () => doc.Apply(Change(doc, new RenameNode("halfSpan", "top"))));
        Reject("invalid_id", () => doc.Apply(Change(doc, new RenameNode("halfSpan", " "))));
        doc.Undo();
        Check(doc.Nodes.Any(n => n.Id == "half") && doc.Outputs.SequenceEqual(originalOrder));
        doc.Redo();
        Check(doc.Nodes.Any(n => n.Id == "halfSpan") && doc.Outputs.Contains("bottomChord"));
    }

    private static void AssembleAndReconnect()
    {
        var expected = Truss().Result!.Lines;
        var doc = GraphDocument.Empty();
        doc.Apply(Change(doc,
            new AddNode("zero", "Number", 0),
            new AddNode("half", "Number", 60),
            new AddNode("rise", "Number", 35),
            new AddNode("span", "Add"),
            new AddNode("left", "Point"),
            new AddNode("top", "Point"),
            new AddNode("right", "Point"),
            new AddNode("leftSlope", "Line"),
            new AddNode("rightSlope", "Line"),
            new AddNode("base", "Line"),
            new Connect("half", "span", "a"),
            new Connect("half", "span", "b"),
            new Connect("zero", "left", "x"),
            new Connect("zero", "left", "y"),
            new Connect("half", "top", "x"),
            new Connect("rise", "top", "y"),
            new Connect("span", "right", "x"),
            new Connect("zero", "right", "y"),
            new Connect("left", "leftSlope", "start"),
            new Connect("top", "leftSlope", "end"),
            new Connect("top", "rightSlope", "start"),
            new Connect("right", "rightSlope", "end"),
            new Connect("left", "base", "start"),
            new Connect("right", "base", "end")));
        Check(doc.Error == null && doc.Result!.Lines.SequenceEqual(expected));

        // Direct reconnection without Disconnect first
        doc.Apply(Change(doc, new AddNode("rise2", "Number", 55), new Connect("rise2", "top", "y")));
        Check(doc.Result!.Lines[0].End == new Point2(60, 55));
        doc.Undo();
        Check(doc.Result!.Lines[0].End == new Point2(60, 35));
    }

    private static void ManualAndAutoModes()
    {
        var doc = Truss();
        doc.SetExecutionMode(ExecutionMode.Manual);
        Check(doc.Mode == ExecutionMode.Manual && !doc.IsEvaluationStale);
        doc.Apply(Change(doc, new SetNumber("half", 80)));
        Check(doc.IsEvaluationStale && doc.Result == null && doc.Revision == 1);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        bool cancelled = false;
        try { doc.Evaluate(cts.Token); }
        catch (OperationCanceledException) { cancelled = true; }
        Check(cancelled && doc.IsEvaluationStale && doc.Revision == 1);

        doc.Evaluate();
        Check(!doc.IsEvaluationStale && doc.Result!.Lines[2].End.X == 160 && doc.Revision == 1);

        doc.Apply(Change(doc, new SetNumber("rise", 50)));
        Check(doc.IsEvaluationStale);
        doc.SetExecutionMode(ExecutionMode.Auto);
        Check(!doc.IsEvaluationStale && doc.Result!.Lines[0].End == new Point2(80, 50));
    }

    private static void WatchAndCache()
    {
        var doc = Truss();
        doc.Apply(Change(doc, new SetNumber("half", 0)));
        Check(doc.Result == null && doc.Error?.Code == "zero_length");
        Check(doc.Watch.TryGetValue("span", out var spanErr) && spanErr.Label == "0");

        doc.Apply(Change(doc, new SetNumber("half", 60)));
        Check(doc.Error == null && doc.Result!.Lines.Count == 3);
        doc.Apply(Change(doc, new SetNumber("rise", 50)));
        Check(doc.Watch["span"].FromCache && !doc.Watch["rise"].FromCache);
    }

    private static void ApplicationSecurity()
    {
        string root = Directory.GetCurrentDirectory();
        var app = new GraphApplication(new[] { root });
        var eval = app.EvaluateGraph(path: "examples/truss.json");
        Check(eval.Valid && eval.Lines.Count == 3 && eval.Lines[0].End.X == 60);
        Reject("access_denied", () => app.EvaluateGraph(path: "../outside.json"));
        Reject("access_denied", () => app.GetGraph(Path.GetFullPath(Path.Combine(root, "..", "secret.json"))));
        Reject("invalid_arguments", () => app.ValidateGraph());
    }

    private static void ApplicationContext()
    {
        string root = Directory.GetCurrentDirectory();
        var app = new GraphApplication(new[] { root });
        var initialResources = app.ListResources();
        Check(initialResources.Any(r => r.Uri == "graph://catalog/nodes"));
        Check(initialResources.Any(r => r.Uri == "graph://schema/version/1"));
        Check(initialResources.Any(r => r.Uri == "graph://examples/truss"));
        Check(app.ListResourceTemplates().Count == 2);

        var catalog = app.ReadResource("graph://catalog/nodes");
        Check(catalog.MimeType == "application/json" && catalog.Text.Contains("\"Line\""));
        var schema = app.ReadResource("graph://schema/version/1");
        Check(schema.Text.Contains("draft/2020-12"));
        var truss = app.ReadResource("graph://examples/truss");
        Check(truss.Text.Contains("leftSlope"));

        var snap = app.GetGraph("examples/truss.json");
        var docRes = app.ReadResource($"graph://documents/{snap.DocumentId:D}");
        Check(docRes.Text.Contains("leftSlope"));
        var diagRes = app.ReadResource($"graph://documents/{snap.DocumentId:D}/diagnostics");
        Check(diagRes.Text.Contains("\"valid\": true"));
        Reject("resource_not_found", () => app.ReadResource("graph://unknown/item"));

        var prompts = app.ListPrompts();
        Check(prompts.Select(p => p.Name).SequenceEqual(new[] { "explain_graph", "debug_graph", "create_parametric_graph" }));
        Check(app.GetPrompt("explain_graph", new Dictionary<string, string> { ["path"] = "examples/truss.json" }).Messages[0].Text.Contains("leftSlope"));
        Check(app.GetPrompt("debug_graph", new Dictionary<string, string> { ["path"] = "examples/truss.json", ["symptom"] = "тест" }).Messages[0].Text.Contains("тест"));
        Check(app.GetPrompt("create_parametric_graph", new Dictionary<string, string> { ["goal"] = "ферма 12м" }).Messages[0].Text.Contains("Number"));
        Reject("invalid_arguments", () => app.GetPrompt("create_parametric_graph"));
        Reject("unknown_prompt", () => app.GetPrompt("no_such_prompt"));
    }

    private static void AssistantAndProposals()
    {
        var doc = GraphDocument.Empty();
        doc.Apply(Change(doc,
            new AddNode("flag", "Boolean", BoolValue: true),
            new AddNode("label", "String", StringValue: "Ферма"),
            new AddNode("a", "Number", 1),
            new AddNode("b", "Number", 2),
            new AddNode("pick", "If"),
            new Connect("flag", "pick", "cond"),
            new Connect("a", "pick", "then"),
            new Connect("b", "pick", "else"),
            new AddNode("p1", "Point"),
            new Connect("pick", "p1", "x"),
            new Connect("a", "p1", "y"),
            new AddNode("c", "Circle"),
            new Connect("p1", "c", "center"),
            new Connect("b", "c", "radius")));
        Check(doc.Error == null && doc.Result!.Circles.Count == 1);
        doc.Apply(Change(doc, new SetBoolean("flag", false), new SetString("label", "Сетка")));
        Check(doc.Result!.Circles[0].Center.X == 2);
        Check(GraphDocument.Parse(doc.ToJson()).Nodes.Single(n => n.Id == "label").StringValue == "Сетка");

        // Dry-run proposal and stale revision check
        string root = Directory.GetCurrentDirectory();
        var app = new GraphApplication(new[] { root });
        var snap = app.GetGraph("examples/truss.json");
        var prop = app.ProposeChanges(snap.DocumentId, snap.Revision, new GraphCommand[] { new SetNumber("half", 80) });
        Check(prop.Valid && prop.Diff.ModifiedNodes.SequenceEqual(new[] { "half" }) && prop.Bounds!.Width == 160);
        // Live document must remain unchanged after dry-run proposal
        Check(app.ReadResource($"graph://documents/{snap.DocumentId:D}").Text.Contains("60"));
        Reject("stale_revision", () => app.ProposeChanges(snap.DocumentId, snap.Revision + 5, new GraphCommand[] { new SetNumber("half", 90) }));

        // AI Assistant v1 deterministic generation
        var pTruss = app.GenerateProposal("Создай параметрическую ферму пролётом 12 метров, высотой 1.5 метра, с 8 секциями");
        Check(pTruss.TemplateUsed == "parametric_truss" && pTruss.Evaluation.Valid && pTruss.Evaluation.Lines.Count == 25);
        Check(pTruss.Bounds!.Width == 12000 && pTruss.Bounds.Height == 1500);

        var pGrid = app.GenerateProposal("Сетка колонн 4x3 шаг x 6000 шаг y 5000 радиус 300");
        Check(pGrid.TemplateUsed == "column_grid" && pGrid.Evaluation.Valid && pGrid.Evaluation.Circles.Count == 12);

        var pRadial = app.GenerateProposal("Радиальный массив 10 элементов r1 15 r2 45");
        Check(pRadial.TemplateUsed == "radial_array" && pRadial.Evaluation.Valid && pRadial.Evaluation.Lines.Count == 10);
    }

    private static void ArcPreview()
    {
        var app = new GraphApplication(new[] { Directory.GetCurrentDirectory() });
        var doc = GraphDocument.Parse(File.ReadAllText("examples/mixed-geometry.json"));
        doc.Apply(Change(doc, new SetOutput("base", false), new SetOutput("ring", false), new SetOutput("zigzag", false)));
        string quarter = doc.ToJson();
        doc.Apply(Change(doc, new SetNumber("angle", -360)));
        var full = app.PreviewGraph(json: doc.ToJson(), includeSvg: true);
        Check(full.Svg!.Contains("<circle ") && !full.Svg.Contains("<path "));
        var diff = app.CompareGraphs(beforeJson: quarter, afterJson: doc.ToJson()).Geometry;
        Check(diff.BoundsBefore == new BoundsDto(20, 20, 30, 30, 10, 10));
        Check(diff.BoundsAfter == new BoundsDto(10, 10, 30, 30, 20, 20));
    }

    private static void InvalidProposal()
    {
        var app = new GraphApplication(new[] { Directory.GetCurrentDirectory() });
        Reject("unsupported_template", () => app.GenerateProposal("построй лестницу"));
        Check(app.GenerateProposal("ферма 8 м с 6 секциями").Bounds!.Width == 8000);
        Check(app.GenerateProposal("ферма 8 секций").Bounds!.Width == 12000);
        Reject("overflow", () => app.GenerateProposal("ферма пролёт " + new string('9', 400)));
        var snap = app.GetGraph("examples/truss.json");
        var invalid = app.ProposeChanges(snap.DocumentId, 0, new GraphCommand[] { new SetNumber("half", 0) });
        Check(!invalid.Valid && invalid.GraphJson == null);
        Reject("invalid_proposal", () => app.AcceptProposal(invalid.ProposalId));
        var valid = app.ProposeChanges(snap.DocumentId, 0, new GraphCommand[] { new SetNumber("half", 80) });
        Check(GraphEngine.Evaluate(valid.GraphJson!).Lines.Last().End.X == 160);
    }

    private static void ProposalLifecycle()
    {
        string root = Directory.GetCurrentDirectory();
        var app = new GraphApplication(new[] { root });
        var snap = app.GetGraph("examples/truss.json");

        // Reject leaves document completely unchanged
        var p1 = app.ProposeChanges(snap.DocumentId, snap.Revision,
            new GraphCommand[] { new SetNumber("half", 80) }, description: "Увеличить пролёт");
        Check(p1.Status == "pending" && p1.Geometry != null);
        Check(p1.Geometry!.Before.Lines == 3 && p1.Geometry.After.Lines == 3);
        Check(p1.Geometry.BoundsAfter!.Width == 160 && p1.Geometry.TotalLengthAfter > p1.Geometry.TotalLengthBefore);
        var rej = app.RejectProposal(p1.ProposalId);
        Check(rej.Status == "rejected");
        Check(app.ReadResource($"graph://documents/{snap.DocumentId:D}").Text.Contains("60"));

        // Accept applies atomically as one step
        var p2 = app.ProposeChanges(snap.DocumentId, snap.Revision,
            new GraphCommand[] { new SetNumber("half", 80), new SetNumber("rise", 50) });
        var accepted = app.AcceptProposal(p2.ProposalId);
        Check(accepted.Revision == 1 && app.GetProposal(p2.ProposalId).Status == "accepted");
        Reject("invalid_proposal_state", () => app.AcceptProposal(p2.ProposalId));

        // Stale proposal rejected after revision moved
        var pOld = app.ProposeChanges(snap.DocumentId, 1, new GraphCommand[] { new SetNumber("rise", 70) });
        var pNew = app.ProposeChanges(snap.DocumentId, 1, new GraphCommand[] { new SetNumber("rise", 60) });
        app.AcceptProposal(pNew.ProposalId);
        Reject("stale_revision", () => app.AcceptProposal(pOld.ProposalId));
        Check(app.GetProposal(pOld.ProposalId).Status == "stale");

        // Graph comparison
        var cmp = app.CompareGraphs(beforePath: "examples/truss.json", afterPath: "examples/parametric-truss.json");
        Check(cmp.Geometry.Before.Lines == 3 && cmp.Geometry.After.Lines == 13);
        Check(cmp.Diff.AddedNodes.Count > 0);
    }

    private static void ProjectGroupsAndNotes()
    {
        var doc = Truss();
        string plain = NvpProject.Serialize(doc, _ => (10, 20));
        Check(!plain.Contains("\"Groups\"") && !plain.Contains("\"Notes\""));
        var plainParsed = NvpProject.Parse(plain);
        Check(plainParsed.Groups.Count == 0 && plainParsed.Notes.Count == 0);

        var groups = new[] { new CanvasGroup("g1", "Пояс", "#FF3B82F6", new[] { "half", "rise" }) };
        var notes = new[] { new CanvasNote("n1", "Пролёт задаётся параметром half", 120, 80, 240) };
        string json = NvpProject.Serialize(doc, id => (id.Length * 10, 20), groups, notes);
        var parsed = NvpProject.Parse(json);
        Check(parsed.Groups.Count == 1 && parsed.Groups[0].Title == "Пояс" && parsed.Groups[0].NodeIds.SequenceEqual(new[] { "half", "rise" }));
        Check(parsed.Notes.Count == 1 && parsed.Notes[0].Text == "Пролёт задаётся параметром half" && parsed.Notes[0].X == 120 && parsed.Notes[0].Width == 240);
    }

    private static void LacingAndLevels()
    {
        var doc = GraphDocument.Empty();
        doc.Apply(Change(doc,
            new AddNode("xs", "CodeBlock", StringValue: "[0, 10, 20]"),
            new AddNode("ys", "CodeBlock", StringValue: "[0, 5]"),
            new AddNode("pts", "Point"),
            new Connect("xs", "pts", "x"),
            new Connect("ys", "pts", "y"),
            new AddNode("rad", "Number", 2),
            new AddNode("c", "Circle"),
            new Connect("pts", "c", "center"),
            new Connect("rad", "c", "radius")));
        Check(doc.Result!.Circles.Count == 2); // Auto = Shortest

        doc.Apply(Change(doc, new SetLacing("pts", LacingMode.CrossProduct)));
        Check(doc.Result!.Circles.Count == 6); // Cache invalidated & 3x2 grid

        doc.Undo();
        Check(doc.Result!.Circles.Count == 2);
        doc.Redo();
        Check(doc.Result!.Circles.Count == 6);

        // Input level set + JSON v1 round-trip
        doc.Apply(Change(doc, new SetInputLevel("c", "center", new InputLevelSpec(1, KeepListStructure: true))));
        string json = doc.ToJson();
        Check(json.Contains("\"crossProduct\"") && json.Contains("\"inputLevels\"") && json.Contains("\"keepListStructure\": true"));
        var reparsed = GraphDocument.Parse(json);
        Check(reparsed.Nodes.Single(n => n.Id == "pts").Lacing == LacingMode.CrossProduct);
        Check(reparsed.Nodes.Single(n => n.Id == "c").InputLevels!["center"] == new InputLevelSpec(1, true));

        // NVP round-trip + GraphMigrator strict validation
        string nvp = NvpProject.Serialize(doc, _ => (0, 0));
        string tmp = Path.Combine(Path.GetTempPath(), $"nvp_v15_{Guid.NewGuid():N}.nvp");
        try
        {
            File.WriteAllText(tmp, nvp);
            var migrated = GraphMigrator.Read(tmp);
            Check(!migrated.Changed);
            var loaded = NvpProject.Parse(migrated.Json);
            Check(loaded.Graph.Nodes.Single(n => n.Id == "pts").Lacing == LacingMode.CrossProduct);
            Check(loaded.Graph.Nodes.Single(n => n.Id == "c").InputLevels!["center"] == new InputLevelSpec(1, true));
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }

        // Reject invalid lacing/level
        Reject("invalid_lacing", () => doc.Apply(Change(doc, new SetLacing("rad", LacingMode.Longest))));
        Reject("invalid_input_level", () => doc.Apply(Change(doc, new SetInputLevel("pts", "x", new InputLevelSpec(4)))));
        Reject("invalid_lacing", () => GraphDocument.Parse(json.Replace("crossProduct", "bogus")));
        Reject("invalid_input_level", () => GraphDocument.Parse(json.Replace("\"level\": 1", "\"level\": 9")));
    }

    private static void TableExchangeAndSecurity()
    {
        var table = new TabularData(
            new[] { "Category", "Mark", "Volume" },
            new IReadOnlyList<string>[] { new[] { "Column", "К1, угл.", "12.5" }, new[] { "Slab", "П1", "48.25" } },
            "BIM");

        string dir = Path.Combine(Path.GetTempPath(), $"nvp_tbl_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            string csvPath = Path.Combine(dir, "spec.csv");
            string jsonPath = Path.Combine(dir, "spec.json");
            string xlsxPath = Path.Combine(dir, "spec.xlsx");
            var roots = new[] { dir };

            // L2: must reject without userApprovedPath and outside allowedRoots.
            Reject("approval_required", () => TableExchange.Export(table, csvPath, roots, userApprovedPath: false));
            Reject("access_denied", () => TableExchange.Export(table, Path.Combine(Path.GetTempPath(), "outside.csv"), roots, userApprovedPath: true));

            foreach (string path in new[] { csvPath, jsonPath, xlsxPath })
            {
                TableExchange.Export(table, path, roots, userApprovedPath: true);
                var back = TableExchange.Import(path, roots);
                Check(back.Columns.SequenceEqual(table.Columns));
                Check(back.Rows.Count == 2 && back.Rows[0][1] == "К1, угл." && back.Rows[1][2] == "48.25");
            }
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    private static void Reject(string code, Action action)
    {
        try { action(); }
        catch (GraphException ex) when (ex.Code == code) { return; }
        throw new Exception($"Ожидалась ошибка {code}");
    }

    private static void Check(bool ok)
    {
        if (!ok) throw new Exception("Результат не совпал с ожидаемым.");
    }
}
