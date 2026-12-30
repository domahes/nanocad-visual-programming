using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Graph.CadBridge;
using Graph.Core;
using Graph.Editing;

namespace Graph.Cli;

internal static class Program
{
    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        var extFiles = new List<string>();
        var extDirs = new List<string>();
        var subgraphDirs = new List<string>();
        var remaining = new List<string>();

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--ext" when i + 1 < args.Length:
                    extFiles.Add(args[++i]);
                    break;
                case "--ext-dir" when i + 1 < args.Length:
                    extDirs.Add(args[++i]);
                    break;
                case "--subgraphs" when i + 1 < args.Length:
                    subgraphDirs.Add(args[++i]);
                    break;
                case "--ext" or "--ext-dir" or "--subgraphs":
                    Console.Error.WriteLine($"Опция {args[i]} требует путь.");
                    return 2;
                default:
                    remaining.Add(args[i]);
                    break;
            }
        }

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
        catch (Exception e) when (e is GraphException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            Console.Error.WriteLine(e.Message);
            return 1;
        }

        args = remaining.ToArray();
        if (args.Length > 0 && args[0] is "graph-sweep" or "graph-diagnose")
            return SweepCommand.Run(args);
        if (args.Length > 0 && args[0] == "geometry-compare") return GeometryCommand.Compare(args);
        if (args.Length > 0 && args[0] is "geometry-evaluate" or "geometry-export" or "geometry-import")
            return GeometryCommand.Run(args);
        if (args.Length > 0 && string.Equals(args[0], "migrate", StringComparison.OrdinalIgnoreCase))
            return MigrateCommand.Run(args);
        if (args.Length > 0 && string.Equals(args[0], "cad-inspect", StringComparison.OrdinalIgnoreCase))
            return RunCadInspect(args);
        if (args.Length > 0 && string.Equals(args[0], "cad-preview", StringComparison.OrdinalIgnoreCase))
            return RunCadPreview(args);
        if (args.Length > 0 && string.Equals(args[0], "cad-bindings", StringComparison.OrdinalIgnoreCase))
            return RunCadBindings(args);
        if (args.Length > 0 && string.Equals(args[0], "cad-plan", StringComparison.OrdinalIgnoreCase))
            return RunCadSyncCommand(args, requestApply: false);
        if (args.Length > 0 && string.Equals(args[0], "cad-request-apply", StringComparison.OrdinalIgnoreCase))
            return RunCadSyncCommand(args, requestApply: true);
        if (args.Length > 0 && string.Equals(args[0], "table-export", StringComparison.OrdinalIgnoreCase))
            return RunTableExport(args);
        if (args.Length > 0 && string.Equals(args[0], "table-import", StringComparison.OrdinalIgnoreCase))
            return RunTableImport(args);
        if (args.Length > 0 && string.Equals(args[0], "packages", StringComparison.OrdinalIgnoreCase))
            return RunPackagesCommand(args);

        if (args.Length != 1 && (args.Length != 3 || args[1] != "--svg"))
        {
            Console.Error.WriteLine("Graph.Cli <graph.json> [--svg <preview.svg>] [--ext <module.dll>] [--ext-dir <dir>] [--subgraphs <dir>]");
            Console.Error.WriteLine(MigrateCommand.Usage);
            Console.Error.WriteLine("Graph.Cli cad-inspect [--pipe <name>] [--doc <documentId>] [--model] [--json]");
            Console.Error.WriteLine("Graph.Cli cad-preview (<graph.json> | --clear) [--pipe <name>] [--doc <documentId>] [--color <aci>] [--lease-ms <ms>] [--json] [--ext <module.dll>] [--ext-dir <dir>] [--subgraphs <dir>]");
            Console.Error.WriteLine("Graph.Cli cad-bindings [--pipe <name>] [--doc <documentId>] [--json]");
            Console.Error.WriteLine("Graph.Cli cad-plan <graph.json> [--key <name>] [--pipe <name>] [--doc <documentId>] [--json] [--ext <module.dll>] [--ext-dir <dir>] [--subgraphs <dir>]");
            Console.Error.WriteLine("Graph.Cli cad-request-apply <graph.json> --request-id <id> [--key <name>] [--overwrite] [--pipe <name>] [--doc <documentId>] [--json] [--ext <module.dll>] [--ext-dir <dir>] [--subgraphs <dir>]");
            Console.Error.WriteLine("Graph.Cli table-export <graph.json> --out <path.csv|json|xlsx> [--root <dir>] [--approve]");
            Console.Error.WriteLine("Graph.Cli table-import <path.csv|json|xlsx> [--root <dir>]");
            Console.Error.WriteLine("Graph.Cli packages <list|discover|install|update|enable|disable|uninstall|verify> [args] [--store <dir>] [--trust]");
            return 2;
        }
        try
        {
            var graph = GraphEngine.Load(args[0]);
            if(graph.IsPartial)
            {
                Console.Error.WriteLine($"PARTIAL: Freeze={string.Join(",",graph.FrozenNodes)}; blocked={string.Join(",",graph.BlockedNodes)}; omitted outputs={string.Join(",",graph.SuppressedOutputs)}");
                if(args.Length==3)graph.RequireComplete("Экспорт SVG");
            }
            if (graph.HasUnmaterializedGeometry)
                throw new GraphException("Точный рецепт требует geometry-evaluate/geometry-export, наследуемый SVG не показывает его геометрию.", "geometry_kernel_required");
            Console.WriteLine($"Узлов {graph.Nodes.Count}, отрезков {graph.Lines.Count}");
            if (graph.Circles.Count > 0) Console.WriteLine($"Окружностей {graph.Circles.Count}");
            if (graph.Arcs.Count > 0) Console.WriteLine($"Дуг {graph.Arcs.Count}");
            if (graph.Polylines.Count > 0) Console.WriteLine($"Полилиний {graph.Polylines.Count}");
            if (graph.Lines3D.Count > 0) Console.WriteLine($"Отрезков 3D {graph.Lines3D.Count}");
            if (graph.Polylines3D.Count > 0) Console.WriteLine($"Полилиний 3D {graph.Polylines3D.Count}");
            if (graph.Boxes3D.Count > 0) Console.WriteLine($"Box3D {graph.Boxes3D.Count}");
            if (graph.Extrusions3D.Count > 0) Console.WriteLine($"Extrusion3D {graph.Extrusions3D.Count}");
            if (graph.Splines.Count > 0) Console.WriteLine($"Сплайнов {graph.Splines.Count}");
            if (graph.Arcs3D.Count > 0) Console.WriteLine($"Дуг 3D {graph.Arcs3D.Count}");
            if (graph.Solids3D.Count > 0) Console.WriteLine($"SolidOp3D {graph.Solids3D.Count}");
            if (graph.Texts.Count > 0) Console.WriteLine($"Текстов {graph.Texts.Count}");
            if (graph.Dimensions.Count > 0) Console.WriteLine($"Размеров {graph.Dimensions.Count}");
            if (graph.Hatches.Count > 0) Console.WriteLine($"Штриховок {graph.Hatches.Count}");
            if (graph.Blocks.Count > 0) Console.WriteLine($"Блоков {graph.Blocks.Count}");
            if (graph.TotalVolume > 0) Console.WriteLine($"Суммарный объём {graph.TotalVolume:0.####}");
            foreach (var line in graph.Lines)
                Console.WriteLine($"{line.Id}  {line}");
            foreach (var circle in graph.Circles)
                Console.WriteLine($"{circle.Id}  {circle}");
            foreach (var arc in graph.Arcs)
                Console.WriteLine($"{arc.Id}  {arc}");
            foreach (var polyline in graph.Polylines)
                Console.WriteLine($"{polyline.Id}  {polyline}  {string.Join(" → ", polyline.Points)}");
            foreach (var line3 in graph.Lines3D)
                Console.WriteLine($"{line3.Id}  {line3}{(line3.Bim != null ? "  [" + line3.Bim + "]" : "")}");
            foreach (var poly3 in graph.Polylines3D)
                Console.WriteLine($"{poly3.Id}  {poly3}{(poly3.Bim != null ? "  [" + poly3.Bim + "]" : "")}");
            foreach (var box in graph.Boxes3D)
                Console.WriteLine($"{box.Id}  {box}{(box.Bim != null ? "  [" + box.Bim + "]" : "")}");
            foreach (var ext in graph.Extrusions3D)
                Console.WriteLine($"{ext.Id}  {ext}{(ext.Bim != null ? "  [" + ext.Bim + "]" : "")}");

            if (args.Length == 3)
            {
                if (!args[2].EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Укажите путь с расширением .svg.");
                string svg = SvgPreview.Render(graph);
                using var file = new FileStream(args[2], FileMode.CreateNew);
                using var writer = new StreamWriter(file);
                writer.Write(svg);
            }
            return graph.IsPartial ? 3 : 0;
        }
        catch (Exception e) when (e is GraphException or JsonException or IOException
                                  or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Console.Error.WriteLine(e.Message);
            return 1;
        }
    }

    private static int RunCadInspect(string[] args)
    {
        string pipeName = CadBridgeConstants.DefaultPipeName;
        string? expectedDoc = null;
        bool includeModel = false;
        bool asJson = false;

        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--pipe" when i + 1 < args.Length:
                    pipeName = args[++i];
                    break;
                case "--doc" when i + 1 < args.Length:
                    expectedDoc = args[++i];
                    break;
                case "--model":
                    includeModel = true;
                    break;
                case "--json":
                    asJson = true;
                    break;
                default:
                    Console.Error.WriteLine($"Неизвестный аргумент: {args[i]}");
                    Console.Error.WriteLine("Graph.Cli cad-inspect [--pipe <name>] [--doc <documentId>] [--model] [--json]");
                    return 2;
            }
        }

        try
        {
            var client = new CadBridgeClient(pipeName);
            var ping = client.PingAsync().GetAwaiter().GetResult();
            var doc = client.GetDocumentAsync(expectedDoc).GetAwaiter().GetResult();
            var layers = client.GetLayersAsync(doc.DocumentId).GetAwaiter().GetResult();
            var selection = client.GetSelectionAsync(doc.DocumentId, includeModel).GetAwaiter().GetResult();

            if (asJson)
            {
                var payload = new { ping, document = doc, layers, selection };
                Console.WriteLine(JsonSerializer.Serialize(payload, new JsonSerializerOptions
                {
                    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                    WriteIndented = true,
                    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                }));
                return 0;
            }

            Console.WriteLine($"Мост: {ping.Host} (протокол v{ping.ProtocolVersion}, readOnly={ping.ReadOnly})");
            Console.WriteLine($"Документ: {doc.Name} (id={doc.DocumentId})");
            Console.WriteLine($"Слоёв: {layers.Length}, объектов в модели: {doc.ModelEntityCount}, область чтения: {selection.Scope}");
            foreach (var layer in layers)
                Console.WriteLine($"  слой «{layer.Name}» (color={layer.ColorIndex}, off={layer.IsOff}, frozen={layer.IsFrozen}, locked={layer.IsLocked})");
            Console.WriteLine($"Прочитано объектов: {selection.Entities.Count}, суммарная длина: {selection.TotalLength:0.####}");
            foreach (var summary in selection.LayerSummaries)
                Console.WriteLine($"  итог по слою «{summary.Layer}»: объектов {summary.EntityCount}, длина {summary.TotalLength:0.####}, площадь {summary.TotalArea:0.####}");
            return 0;
        }
        catch (CadBridgeException ex)
        {
            Console.Error.WriteLine($"[{ex.Code}] {ex.Message}");
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[internal_error] {ex.Message}");
            return 1;
        }
    }

    private static int RunCadPreview(string[] args)
    {
        string pipeName = CadBridgeConstants.DefaultPipeName;
        string? expectedDoc = null;
        string? graphPath = null;
        bool clear = false;
        int color = 4;
        int leaseMs = 0;
        bool asJson = false;

        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--pipe" when i + 1 < args.Length:
                    pipeName = args[++i];
                    break;
                case "--doc" when i + 1 < args.Length:
                    expectedDoc = args[++i];
                    break;
                case "--color" when i + 1 < args.Length && int.TryParse(args[++i], out int c):
                    color = c;
                    break;
                case "--lease-ms" when i + 1 < args.Length && int.TryParse(args[++i], out int ms) && ms >= 0:
                    leaseMs = ms;
                    break;
                case "--clear":
                    clear = true;
                    break;
                case "--json":
                    asJson = true;
                    break;
                default:
                    if (!args[i].StartsWith("--", StringComparison.Ordinal) && graphPath == null)
                        graphPath = args[i];
                    else
                    {
                        Console.Error.WriteLine($"Неизвестный аргумент: {args[i]}");
                        return 2;
                    }
                    break;
            }
        }

        if (!clear && string.IsNullOrWhiteSpace(graphPath))
        {
            Console.Error.WriteLine("Укажите путь к графу JSON или --clear.");
            return 2;
        }

        try
        {
            var client = new CadBridgeClient(pipeName);
            CadPreviewStatus status;
            if (clear)
            {
                status = client.ClearPreviewAsync(expectedDoc).GetAwaiter().GetResult();
            }
            else
            {
                var graph = GraphEngine.Load(graphPath!);
                graph.RequireComplete("CAD preview");
                EnsureLegacyCadSupported(graph);
                var entities = new System.Collections.Generic.List<CadPreviewEntity>();
                foreach (var l in graph.Lines)
                    entities.Add(new CadPreviewEntity("Line",
                        Start: new CadPoint2(l.Start.X, l.Start.Y),
                        End: new CadPoint2(l.End.X, l.End.Y)));
                foreach (var c in graph.Circles)
                    entities.Add(new CadPreviewEntity("Circle",
                        Center: new CadPoint2(c.Center.X, c.Center.Y),
                        Radius: c.Radius));
                foreach (var a in graph.Arcs)
                    entities.Add(new CadPreviewEntity("Arc",
                        Center: new CadPoint2(a.Center.X, a.Center.Y),
                        Radius: a.Radius,
                        StartAngleDeg: a.StartAngleDeg,
                        EndAngleDeg: a.EndAngleDeg));
                foreach (var p in graph.Polylines)
                {
                    var pts = new System.Collections.Generic.List<CadPoint2>(p.Points.Count);
                    foreach (var pt in p.Points) pts.Add(new CadPoint2(pt.X, pt.Y));
                    entities.Add(new CadPreviewEntity("Polyline", Points: pts, Closed: p.Closed));
                }
                foreach (var l3 in graph.Lines3D)
                    entities.Add(new CadPreviewEntity("Line3D",
                        Start3: new CadPoint3(l3.Start.X, l3.Start.Y, l3.Start.Z),
                        End3: new CadPoint3(l3.End.X, l3.End.Y, l3.End.Z)));
                foreach (var p3 in graph.Polylines3D)
                {
                    var pts = new System.Collections.Generic.List<CadPoint3>(p3.Points.Count);
                    foreach (var pt in p3.Points) pts.Add(new CadPoint3(pt.X, pt.Y, pt.Z));
                    entities.Add(new CadPreviewEntity("Polyline3D", Points3: pts, Closed: p3.Closed));
                }
                foreach (var b in graph.Boxes3D)
                    entities.Add(new CadPreviewEntity("Box3D",
                        Origin3: new CadPoint3(b.Origin.X, b.Origin.Y, b.Origin.Z),
                        Width: b.Width, Depth: b.Depth, Height: b.Height));
                foreach (var e in graph.Extrusions3D)
                {
                    var pts = new System.Collections.Generic.List<CadPoint2>(e.Profile.Count);
                    foreach (var pt in e.Profile) pts.Add(new CadPoint2(pt.X, pt.Y));
                    entities.Add(new CadPreviewEntity("Extrusion3D",
                        Points: pts, Closed: true, Elevation: e.Elevation, Height: e.Height));
                }
                status = client.ShowPreviewAsync(entities, expectedDoc, color, leaseMs).GetAwaiter().GetResult();
            }

            if (asJson)
            {
                Console.WriteLine(JsonSerializer.Serialize(status, new JsonSerializerOptions
                {
                    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                    WriteIndented = true,
                    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                }));
            }
            else
            {
                Console.WriteLine(
                    $"Временная геометрия: active={status.Active}, objects={status.EntityCount}, gen={status.Generation}, modelCount={status.ModelEntityCount}, dbMod={status.DbMod} (id={status.DocumentId})");
            }
            return 0;
        }
        catch (CadBridgeException ex)
        {
            Console.Error.WriteLine($"[{ex.Code}] {ex.Message}");
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[internal_error] {ex.Message}");
            return 1;
        }
    }

    private static int RunCadBindings(string[] args)
    {
        string pipeName = CadBridgeConstants.DefaultPipeName;
        string? expectedDoc = null;
        bool asJson = false;
        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--pipe" when i + 1 < args.Length: pipeName = args[++i]; break;
                case "--doc" when i + 1 < args.Length: expectedDoc = args[++i]; break;
                case "--json": asJson = true; break;
                default: Console.Error.WriteLine($"Неизвестный аргумент: {args[i]}"); return 2;
            }
        }
        try
        {
            var store = new CadBridgeClient(pipeName).GetBindingsAsync(expectedDoc).GetAwaiter().GetResult();
            if (asJson)
            {
                Console.WriteLine(JsonSerializer.Serialize(store, new JsonSerializerOptions
                {
                    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                    WriteIndented = true,
                    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                }));
            }
            else
            {
                Console.WriteLine($"Привязок: {store.Bindings.Count}, применено запросов: {store.AppliedRequestIds.Count}, записей аудита: {store.AuditLog.Count}");
                foreach (var b in store.Bindings)
                    Console.WriteLine($"  [{b.GraphKey}] {b.OutputId} -> Handle={b.Handle} ({b.EntityType}, hash={b.GeometryHash})");
            }
            return 0;
        }
        catch (CadBridgeException ex) { Console.Error.WriteLine($"[{ex.Code}] {ex.Message}"); return 1; }
    }

    private static int RunCadSyncCommand(string[] args, bool requestApply)
    {
        string pipeName = CadBridgeConstants.DefaultPipeName;
        string? expectedDoc = null;
        string? graphPath = null;
        string? graphKey = null;
        string? requestId = null;
        bool overwrite = false;
        bool asJson = false;

        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--pipe" when i + 1 < args.Length: pipeName = args[++i]; break;
                case "--doc" when i + 1 < args.Length: expectedDoc = args[++i]; break;
                case "--key" when i + 1 < args.Length: graphKey = args[++i]; break;
                case "--request-id" when i + 1 < args.Length: requestId = args[++i]; break;
                case "--overwrite": overwrite = true; break;
                case "--json": asJson = true; break;
                default:
                    if (!args[i].StartsWith("--", StringComparison.Ordinal) && graphPath == null)
                        graphPath = args[i];
                    else { Console.Error.WriteLine($"Неизвестный аргумент: {args[i]}"); return 2; }
                    break;
            }
        }
        if (string.IsNullOrWhiteSpace(graphPath)) { Console.Error.WriteLine("Укажите путь к графу JSON."); return 2; }
        if (requestApply && string.IsNullOrWhiteSpace(requestId)) { Console.Error.WriteLine("Укажите --request-id <id>."); return 2; }

        try
        {
            var graph = GraphEngine.Load(graphPath);
            graph.RequireComplete("CAD sync");
            EnsureLegacyCadSupported(graph);
            string key = string.IsNullOrWhiteSpace(graphKey) ? Path.GetFileNameWithoutExtension(graphPath) : graphKey;
            var entities = new System.Collections.Generic.List<CadSyncEntity>();
            static string LayerOf(BimMetadata? b) => b != null && !string.IsNullOrWhiteSpace(b.Layer) ? b.Layer : "0";
            static CadBimMetadata? ToCadBim(BimMetadata? b) => b == null ? null : new CadBimMetadata(b.Category, b.Mark, b.Material, b.Level);
            foreach (var l in graph.Lines)
                entities.Add(new CadSyncEntity(l.Id, "Line", LayerOf(l.Bim),
                    Start: new CadPoint2(l.Start.X, l.Start.Y), End: new CadPoint2(l.End.X, l.End.Y), Bim: ToCadBim(l.Bim)));
            foreach (var c in graph.Circles)
                entities.Add(new CadSyncEntity(c.Id, "Circle", LayerOf(c.Bim),
                    Center: new CadPoint2(c.Center.X, c.Center.Y), Radius: c.Radius, Bim: ToCadBim(c.Bim)));
            foreach (var a in graph.Arcs)
                entities.Add(new CadSyncEntity(a.Id, "Arc", LayerOf(a.Bim),
                    Center: new CadPoint2(a.Center.X, a.Center.Y), Radius: a.Radius,
                    StartAngleDeg: a.StartAngleDeg, EndAngleDeg: a.EndAngleDeg, Bim: ToCadBim(a.Bim)));
            foreach (var p in graph.Polylines)
            {
                var pts = new System.Collections.Generic.List<CadPoint2>(p.Points.Count);
                foreach (var pt in p.Points) pts.Add(new CadPoint2(pt.X, pt.Y));
                entities.Add(new CadSyncEntity(p.Id, "Polyline", LayerOf(p.Bim), Points: pts, Closed: p.Closed, Bim: ToCadBim(p.Bim)));
            }
            foreach (var l3 in graph.Lines3D)
                entities.Add(new CadSyncEntity(l3.Id, "Line3D", LayerOf(l3.Bim),
                    Start3: new CadPoint3(l3.Start.X, l3.Start.Y, l3.Start.Z),
                    End3: new CadPoint3(l3.End.X, l3.End.Y, l3.End.Z),
                    Bim: ToCadBim(l3.Bim)));
            foreach (var p3 in graph.Polylines3D)
            {
                var pts = new System.Collections.Generic.List<CadPoint3>(p3.Points.Count);
                foreach (var pt in p3.Points) pts.Add(new CadPoint3(pt.X, pt.Y, pt.Z));
                entities.Add(new CadSyncEntity(p3.Id, "Polyline3D", LayerOf(p3.Bim), Points3: pts, Closed: p3.Closed, Bim: ToCadBim(p3.Bim)));
            }
            foreach (var b in graph.Boxes3D)
                entities.Add(new CadSyncEntity(b.Id, "Box3D", LayerOf(b.Bim),
                    Origin3: new CadPoint3(b.Origin.X, b.Origin.Y, b.Origin.Z),
                    Width: b.Width, Depth: b.Depth, Height: b.Height, Bim: ToCadBim(b.Bim)));
            foreach (var e in graph.Extrusions3D)
            {
                var pts = new System.Collections.Generic.List<CadPoint2>(e.Profile.Count);
                foreach (var pt in e.Profile) pts.Add(new CadPoint2(pt.X, pt.Y));
                entities.Add(new CadSyncEntity(e.Id, "Extrusion3D", LayerOf(e.Bim),
                    Points: pts, Closed: true, Elevation: e.Elevation, Height: e.Height, Bim: ToCadBim(e.Bim)));
            }

            var client = new CadBridgeClient(pipeName);
            var jsonOpts = new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                WriteIndented = true,
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            };
            if (requestApply)
            {
                var status = client.RequestApplyAsync(requestId!, key, 0, entities, expectedDoc, overwrite).GetAwaiter().GetResult();
                if (asJson) Console.WriteLine(JsonSerializer.Serialize(status, jsonOpts));
                else Console.WriteLine($"Запрос {status.RequestId} ({status.GraphKey}): status={status.Status}, create={status.Plan?.CreateCount ?? 0}, update={status.Plan?.UpdateCount ?? 0}, delete={status.Plan?.DeleteCount ?? 0}, unchanged={status.Plan?.UnchangedCount ?? 0}, conflicts={status.Plan?.ConflictCount ?? 0}");
            }
            else
            {
                var plan = client.PlanChangesAsync(key, 0, entities, expectedDoc).GetAwaiter().GetResult();
                if (asJson) Console.WriteLine(JsonSerializer.Serialize(plan, jsonOpts));
                else Console.WriteLine($"План «{plan.GraphKey}»: создать {plan.CreateCount}, обновить {plan.UpdateCount}, удалить {plan.DeleteCount}, без изменений {plan.UnchangedCount}, конфликтов {plan.ConflictCount}");
            }
            return 0;
        }
        catch (CadBridgeException ex) { Console.Error.WriteLine($"[{ex.Code}] {ex.Message}"); return 1; }
        catch (GraphException ex) { Console.Error.WriteLine($"[{ex.Code}] {ex.Message}"); return 1; }
    }

    private static void EnsureLegacyCadSupported(GraphResult graph)
    {
        if (graph.HasUnmaterializedGeometry || graph.Solids3D.Count + graph.Splines.Count + graph.Arcs3D.Count + graph.Texts.Count + graph.Dimensions.Count + graph.Hatches.Count + graph.Blocks.Count != 0)
            throw new CadBridgeException(CadBridgeErrorCodes.CapabilityUnavailable, "Этот CLI-мост не поддерживает все выходы графа; частичная запись запрещена.");
    }

    private static int RunTableExport(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("Graph.Cli table-export <graph.json> --out <path.csv|json|xlsx> [--root <dir>] [--approve]");
            return 2;
        }
        string graphPath = args[1];
        string? outPath = null;
        string rootDir = Directory.GetCurrentDirectory();
        bool approve = false;
        for (int i = 2; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--out" when i + 1 < args.Length: outPath = args[++i]; break;
                case "--root" when i + 1 < args.Length: rootDir = args[++i]; break;
                case "--approve": approve = true; break;
                default:
                    Console.Error.WriteLine($"Неизвестный аргумент: {args[i]}");
                    return 2;
            }
        }
        if (string.IsNullOrWhiteSpace(outPath))
        {
            Console.Error.WriteLine("Укажите --out <path.csv|json|xlsx>.");
            return 2;
        }
        try
        {
            var result = GraphEngine.Load(graphPath);
            result.RequireComplete("табличный экспорт");
            if (result.HasUnmaterializedGeometry) throw new GraphException("Рецепт требует вычисления ядром до формирования спецификации.", "geometry_kernel_required");
            var table = TableExchange.FromGraphResult(result);
            TableExchange.Export(table, outPath, new[] { rootDir }, userApprovedPath: approve);
            Console.WriteLine($"Экспортировано строк: {table.Rows.Count} -> {outPath}");
            return 0;
        }
        catch (Exception ex) when (ex is GraphException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static int RunTableImport(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("Graph.Cli table-import <path.csv|json|xlsx> [--root <dir>]");
            Console.Error.WriteLine("Graph.Cli packages <list|discover|install|update|enable|disable|uninstall|verify> [args] [--store <dir>] [--trust]");
            return 2;
        }
        string path = args[1];
        string rootDir = Directory.GetCurrentDirectory();
        for (int i = 2; i < args.Length; i++)
        {
            if (args[i] == "--root" && i + 1 < args.Length) rootDir = args[++i];
            else { Console.Error.WriteLine($"Неизвестный аргумент: {args[i]}"); return 2; }
        }
        try
        {
            var table = TableExchange.Import(path, new[] { rootDir });
            Console.WriteLine(TableExchange.ToJson(table));
            return 0;
        }
        catch (Exception ex) when (ex is GraphException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static int RunPackagesCommand(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("Graph.Cli packages <list|discover|install|update|enable|disable|uninstall|verify> [arg] [--store <dir>] [--trust]");
            return 2;
        }
        string action = args[1].ToLowerInvariant();
        string storeDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NanoCadVisualProgramming", "packages");
        bool trust = false;
        var positional = new List<string>();
        for (int i = 2; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--store" when i + 1 < args.Length: storeDir = args[++i]; break;
                case "--trust": trust = true; break;
                default: positional.Add(args[i]); break;
            }
        }
        try
        {
            var repo = new PackageRepository(storeDir);
            switch (action)
            {
                case "list":
                    var all = repo.ListInstalled();
                    if (all.Count == 0) Console.WriteLine("Установленных пакетов нет.");
                    foreach (var p in all)
                        Console.WriteLine($"{p.Id} {p.Version} [{(p.Enabled ? "enabled" : "disabled")}] sha256={p.Sha256.Substring(0, 12)}...");
                    return 0;
                case "discover":
                    if (positional.Count < 1) { Console.Error.WriteLine("Укажите каталог репозитория."); return 2; }
                    foreach (var (dir, m) in repo.Discover(positional[0]))
                        Console.WriteLine($"{m.Id} {m.Version} ({m.Name}) -> {dir}");
                    return 0;
                case "install":
                    if (positional.Count < 1) { Console.Error.WriteLine("Укажите каталог пакета."); return 2; }
                    var inst = repo.Install(positional[0], trust);
                    Console.WriteLine($"Установлен пакет {inst.Id} {inst.Version} ({inst.InstalledDir})");
                    return 0;
                case "update":
                    if (positional.Count < 1) { Console.Error.WriteLine("Укажите каталог новой версии пакета."); return 2; }
                    var upd = repo.Update(positional[0], trust);
                    Console.WriteLine($"Обновлён пакет {upd.Id} {upd.Version}");
                    return 0;
                case "enable":
                    if (positional.Count < 1) { Console.Error.WriteLine("Укажите id пакета."); return 2; }
                    repo.SetEnabled(positional[0], true);
                    Console.WriteLine($"Пакет {positional[0]} включён.");
                    return 0;
                case "disable":
                    if (positional.Count < 1) { Console.Error.WriteLine("Укажите id пакета."); return 2; }
                    repo.SetEnabled(positional[0], false);
                    Console.WriteLine($"Пакет {positional[0]} отключён.");
                    return 0;
                case "uninstall":
                    if (positional.Count < 1) { Console.Error.WriteLine("Укажите id пакета."); return 2; }
                    repo.Uninstall(positional[0]);
                    Console.WriteLine($"Пакет {positional[0]} удалён.");
                    return 0;
                case "verify":
                    if (positional.Count < 1) { Console.Error.WriteLine("Укажите id пакета."); return 2; }
                    repo.VerifyIntegrity(positional[0]);
                    Console.WriteLine($"Целостность пакета {positional[0]} подтверждена (SHA-256 OK).");
                    return 0;
                default:
                    Console.Error.WriteLine($"Неизвестное действие packages: {action}");
                    return 2;
            }
        }
        catch (Exception ex) when (ex is GraphException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }
}
