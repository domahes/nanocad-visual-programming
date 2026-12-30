using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using Graph.CadBridge;
using Graph.Core;
using Graph.Editing;

namespace Graph.Mcp.Server;

public sealed partial class McpServer
{
    private static IEnumerable<object> ParityToolDefinitions()
    {
        yield return Tool("table_from_bim", "Сформировать спецификацию BIM из вычисленного графа без записи.",
            GraphInputSchema(false));
        yield return Tool("table_export_proposal",
            "Подготовить неизменяемый снимок таблицы и допустимый путь .csv/.json/.xlsx. Не пишет файлы. Экспорт выполняет человек с явным L2-подтверждением.",
            new
            {
                type = "object",
                properties = new
                {
                    path = new { type = "string", description = "Путь исходного графа" },
                    json = new { type = "string", description = "Исходный граф JSON v1" },
                    outputPath = new { type = "string", description = "Целевой файл внутри разрешённого каталога" }
                },
                required = new[] { "outputPath" },
                additionalProperties = false
            });
        yield return Tool("packages_list", "Прочитать установленный реестр пакетов из разрешённого каталога. Не загружает сборки.",
            new { type = "object", properties = new { path = new { type = "string" } }, required = new[] { "path" }, additionalProperties = false });
        yield return Tool("packages_discover", "Найти локальные манифесты пакетов, проверить метаданные и SHA-256 без установки или выполнения.",
            new { type = "object", properties = new { path = new { type = "string" } }, required = new[] { "path" }, additionalProperties = false });
        yield return Tool("geometry_export_proposal",
            "Проверить нативный артефакт конкретного outputId и формат целевого файла; L2 предложение без байтов и записи. Требуется настроенный сервером воркер.",
            new
            {
                type = "object",
                properties = new { path = new { type = "string" }, json = new { type = "string" },
                    outputId = new { type = "string" }, outputPath = new { type = "string" } },
                required = new[] { "outputId", "outputPath" },
                additionalProperties = false
            });
        yield return Tool("geometry_clash", "Проверить два указанных тела нативным ядром: объём пересечения, расстояние и точность источника; без записи.",
            new
            {
                type = "object",
                properties = new { path = new { type = "string" }, json = new { type = "string" },
                    outputIdA = new { type = "string" }, outputIdB = new { type = "string" } },
                required = new[] { "outputIdA", "outputIdB" }, additionalProperties = false
            });
        var text = new { type = "string" };
        var num = new { type = "number" };
        var parameter = new
        {
            type = "object",
            properties = new { nodeId = text, values = new { type = "array", items = num, minItems = 1, maxItems = 128 }, min = num, max = num },
            required = new[] { "nodeId" },
            additionalProperties = false
        };
        var objective = new
        {
            type = "object",
            properties = new { nodeId = text, maximize = new { type = "boolean" } },
            required = new[] { "nodeId" }, additionalProperties = false
        };
        yield return Tool("graph_sweep", "Выполнить до 128 ограниченных расчётов автономного графа с числовыми параметрами и целями, без записи и применения.",
            new
            {
                type = "object",
                properties = new
                {
                    path = text, json = text,
                    request = new
                    {
                        type = "object",
                        properties = new
                        {
                            parameters = new { type = "array", items = parameter, minItems = 1, maxItems = 8 },
                            objectives = new { type = "array", items = objective, minItems = 1, maxItems = 8 },
                            method = new { type = "string", @enum = new[] { "grid", "latinHypercube" } },
                            samples = new { type = "integer", minimum = 1, maximum = 128 },
                            seed = new { type = "integer" },
                            timeoutMs = new { type = "integer", minimum = 1, maximum = 30000 }
                        },
                        required = new[] { "parameters", "objectives" },
                        additionalProperties = false
                    }
                },
                required = new[] { "request" }, additionalProperties = false
            });
        yield return Tool("graph_diagnose_fix", "Диагностировать автономный граф; предложить только проверенное изменение указанного числового узла. Не применяет изменения.",
            new
            {
                type = "object",
                properties = new
                {
                    path = text, json = text,
                    repair = new
                    {
                        type = "object", properties = new { nodeId = text, value = num },
                        required = new[] { "nodeId", "value" }, additionalProperties = false
                    }
                },
                additionalProperties = false
            });
    }

    private static object ToolOutputSchema(string name)
    {
        var properties = new Dictionary<string, object>(StringComparer.Ordinal);
        void Add(string key, string type) => properties.Add(key, new { type });
        switch (name)
        {
            case "node_search": Add("nodes", "array"); break;
            case "node_describe": Add("node", "object"); break;
            case "graph_get": Add("documentId", "string"); Add("revision", "integer"); Add("nodes", "array"); Add("outputs", "array"); break;
            case "graph_validate": Add("valid", "boolean"); Add("isPartial", "boolean"); Add("nodeCount", "integer"); Add("outputCount", "integer"); Add("diagnostics", "array"); break;
            case "graph_evaluate":
                Add("valid", "boolean"); Add("isPartial", "boolean"); Add("nodes", "array"); Add("computedNodeCount", "integer"); Add("cachedNodeCount", "integer");
                foreach (var key in new[] { "lines", "circles", "arcs", "polylines", "lines3D", "polylines3D", "boxes3D", "extrusions3D",
                    "splines", "arcs3D", "solids3D", "texts", "dimensions", "hatches", "blocks", "diagnostics" }) Add(key, "array");
                Add("totalVolume", "number"); Add("hasEstimatedVolumes", "boolean"); Add("geometryRecipes", "array");
                Add("nativeGeometry", "array"); Add("geometryMeshes", "array"); Add("nativeEvaluationStatus", "string"); Add("volumeComplete", "boolean"); break;
            case "graph_preview": Add("valid", "boolean"); Add("isPartial", "boolean"); Add("nodeCount", "integer"); Add("summary", "string"); Add("diagnostics", "array"); break;
            case "graph_compare": Add("diff", "object"); Add("geometry", "object"); break;
            case "graph_generate_proposal": Add("templateUsed", "string"); Add("evaluation", "object"); Add("graphJson", "string"); break;
            case "graph_propose_changes": case "graph_reject_proposal": Add("proposalId", "string"); Add("status", "string"); break;
            case "table_from_bim": Add("table", "object"); break;
            case "table_export_proposal": Add("table", "object"); Add("outputPath", "string"); Add("approvalRequired", "boolean"); Add("written", "boolean"); Add("tableSha256", "string"); break;
            case "packages_list": case "packages_discover": Add("packages", "array"); break;
            case "graph_sweep": Add("method", "string"); Add("seed", "integer"); Add("sourceSha256", "string");
                Add("cases", "array"); Add("paretoIndices", "array"); Add("table", "object"); break;
            case "geometry_clash": Add("outputIdA", "string"); Add("outputIdB", "string"); Add("fidelity", "string");
                Add("intersectionVolume", "number"); Add("distance", "number"); Add("isClash", "boolean"); break;
            case "geometry_export_proposal": Add("outputId", "string"); Add("outputPath", "string"); Add("format", "string");
                Add("artifactSha256", "string"); Add("approvalRequired", "boolean"); Add("written", "boolean"); break;
            case "graph_diagnose_fix": Add("valid", "boolean"); Add("diagnostics", "array"); Add("sourceSha256", "string"); break;
            case "cad_plan_changes": Add("planId", "string"); Add("graphKey", "string"); Add("changes", "array"); break;
            case "cad_request_apply": Add("requestId", "string"); Add("status", "string"); break;
        }
        // Successful structured results conform to the contract. Tool errors carry separate
        // structured error details and are intentionally allowed for compatibility.
        return new
        {
            type = "object",
            properties,
            anyOf = new[] { new { required = properties.Keys.ToArray() }, new { required = new[] { "error" } } },
            additionalProperties = true
        };
    }

    private string ReadDetachedGraph(JsonObject? args, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string? path = TryGetString(args, "path"), json = TryGetString(args, "json");
        if (string.IsNullOrWhiteSpace(path) == string.IsNullOrWhiteSpace(json))
            throw new GraphException("Укажите ровно один параметр: path или json.", "invalid_arguments");
        if (path != null && !string.IsNullOrWhiteSpace(path))
        {
            string full = ResolveAllowedMcpPath(path, mustExist: true);
            using var file = File.OpenRead(full);
            if (file.Length > GraphEngine.MaxFileBytes) throw new GraphException("Граф больше 1 МиБ.", "file_too_large");
            using var reader = new StreamReader(file, new UTF8Encoding(false, true));
            json = reader.ReadToEnd();
        }
        if (Encoding.UTF8.GetByteCount(json!) > GraphEngine.MaxFileBytes)
            throw new GraphException("Граф больше 1 МиБ.", "file_too_large");
        return json!;
    }

    private static void CheckFields(JsonObject? obj, params string[] keys)
    {
        if (obj == null || obj.Any(kv => !keys.Contains(kv.Key, StringComparer.Ordinal)))
            throw new GraphException("Объект содержит неизвестные поля или отсутствует.", "invalid_arguments");
    }

    private object HandleSweep(JsonObject? args, CancellationToken ct)
    {
        CheckFields(args, "path", "json", "request");
        var request = args!["request"] as JsonObject;
        CheckFields(request, "parameters", "objectives", "method", "samples", "seed", "timeoutMs");
        if (request!["parameters"] is not JsonArray parameters || request["objectives"] is not JsonArray objectives)
            throw new GraphException("Требуются parameters и objectives.", "invalid_sweep");
        foreach (var parameter in parameters) CheckFields(parameter as JsonObject, "nodeId", "values", "min", "max");
        foreach (var objective in objectives) CheckFields(objective as JsonObject, "nodeId", "maximize");
        var parsed = request.Deserialize<SweepRequest>(JsonOptions)
            ?? throw new GraphException("Некорректный запрос исследования.", "invalid_sweep");
        return ParameterSweepService.Run(ReadDetachedGraph(args, ct), parsed, ct);
    }

    private object HandleDiagnosis(JsonObject? args, CancellationToken ct)
    {
        CheckFields(args, "path", "json", "repair");
        SweepRepair? repair = null;
        if (args!["repair"] != null)
        {
            var repairObject = args["repair"] as JsonObject;
            CheckFields(repairObject, "nodeId", "value");
            repair = new SweepRepair(RequireString(repairObject, "nodeId"), RequireValue<double>(repairObject!));
        }
        return GraphDiagnosticService.Diagnose(ReadDetachedGraph(args, ct), repair, ct);
    }

    private TabularData ReadBimTable(JsonObject? args, CancellationToken ct)
    {
        string? path = TryGetString(args, "path");
        if (!string.IsNullOrWhiteSpace(path)) path = ResolveAllowedMcpPath(path, mustExist: true);
        return _app.TableFromBim(path, TryGetString(args, "json"), ct);
    }

    private object HandleTableExportProposal(JsonObject? args, CancellationToken ct)
    {
        if (args == null || args.Any(kv => kv.Key is not ("path" or "json" or "outputPath")))
            throw new GraphException("Экспорт MCP допускает только предложение, без флага approve.", "invalid_arguments");
        string outputPath = ResolveAllowedMcpPath(RequireString(args, "outputPath"), mustExist: false);
        string extension = Path.GetExtension(outputPath).ToLowerInvariant();
        if (extension is not (".csv" or ".json" or ".xlsx"))
            throw new GraphException("Формат таблицы должен быть .csv, .json или .xlsx.", "unsupported_format");
        if (Directory.Exists(outputPath))
            throw new GraphException("Целевой путь является каталогом.", "invalid_arguments");
        var table = ReadBimTable(args, ct);
        var snapshot = TableExchange.ToJson(table);
        return new
        {
            outputPath,
            format = extension.Substring(1),
            table,
            tableSha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(snapshot))).ToLowerInvariant(),
            rowCount = table.Rows.Count,
            approvalRequired = true,
            written = false,
            wouldOverwrite = File.Exists(outputPath),
            instruction = "Проверьте снимок и путь; экспортируйте локально через Graph.Cli table-export с явным --approve. MCP не выполняет запись."
        };
    }

    // New directory/planning tools must not widen the configured allowed roots. Reject
    // links/junctions and case mismatches on case-sensitive hosts, including existing
    // ancestors of a not-yet-existing target file. Never follow a client-supplied link.
    private string ResolveAllowedMcpPath(string path, bool mustExist, bool directory = false)
    {
        StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        string[] roots = _app.AllowedRoots.ToArray();
        string full;
        try
        {
            full = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(roots[0], path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new GraphException("Недопустимый путь.", "invalid_arguments");
        }
        if (!roots.Any(r => full.Equals(r, comparison) ||
                full.StartsWith(Path.EndsInDirectorySeparator(r) ? r : r + Path.DirectorySeparatorChar, comparison)))
            throw new GraphException("Доступ к пути запрещён политикой безопасности.", "access_denied");

        string? root = Path.GetPathRoot(full);
        if (root == null) throw new GraphException("Недопустимый путь.", "invalid_arguments");
        var components = full.Substring(root.Length).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string current = root;
        foreach (string component in components.Where(s => s.Length != 0))
        {
            if (OperatingSystem.IsWindows() && component.Contains(':'))
                throw new GraphException("Альтернативные потоки данных запрещены.", "access_denied");
            current = Path.Combine(current, component);
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new GraphException("Ссылки и точки повторной обработки запрещены.", "access_denied");
            }
            catch (FileNotFoundException) when (!mustExist) { }
            catch (DirectoryNotFoundException) when (!mustExist) { }
        }
        if (mustExist && !(directory ? Directory.Exists(full) : File.Exists(full)))
            throw new GraphException("Указанный путь не найден.", "file_not_found");
        return full;
    }

    private object HandlePackagesList(JsonObject? args)
    {
        string path = ResolveAllowedMcpPath(RequireString(args, "path"), mustExist: true, directory: true);
        string registry = ResolveAllowedMcpPath(Path.Combine(path, "installed-packages.json"), mustExist: false);
        if (File.Exists(registry) && new FileInfo(registry).Length > GraphEngine.MaxFileBytes)
            throw new GraphException("Реестр пакетов слишком велик.", "file_too_large");
        return new { packages = new PackageRepository(path).ListInstalled() };
    }

    private object HandlePackagesDiscover(JsonObject? args, CancellationToken ct)
    {
        string path = ResolveAllowedMcpPath(RequireString(args, "path"), mustExist: true, directory: true);
        var pending = new Queue<string>();
        var packages = new List<object>();
        pending.Enqueue(path);
        int seen = 0;
        // Limit scan and integrity-check costs; no recursive search follows symbolic links.
        long remainingAssemblyBytes = 128L * 1024 * 1024;
        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            if (++seen > 512 || packages.Count >= 100)
                throw new GraphException("Превышен лимит поиска пакетов. Укажите более узкий каталог.", "package_scan_limit");
            string dir = pending.Dequeue();
            string manifestPath = ResolveAllowedMcpPath(Path.Combine(dir, PackageManifest.FileName), mustExist: false);
            if (File.Exists(manifestPath))
            {
                if (new FileInfo(manifestPath).Length > 64 * 1024)
                    throw new GraphException("Манифест пакета превышает 64 КиБ.", "file_too_large");
                var manifest = PackageManifest.Parse(File.ReadAllText(manifestPath, Encoding.UTF8));
                string assembly = ResolveAllowedMcpPath(Path.Combine(dir, manifest.EntryAssembly), mustExist: true);
                remainingAssemblyBytes -= new FileInfo(assembly).Length;
                if (remainingAssemblyBytes < 0) throw new GraphException("Превышен лимит проверки сборок.", "package_scan_limit");
                _ = manifest.Validate(dir);
                packages.Add(new { directory = dir, manifest, integrityVerified = true });
            }
            foreach (string child in Directory.EnumerateDirectories(dir))
            {
                ct.ThrowIfCancellationRequested();
                if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) continue;
                if (seen + pending.Count >= 512) throw new GraphException("Превышен лимит поиска пакетов.", "package_scan_limit");
                pending.Enqueue(ResolveAllowedMcpPath(child, mustExist: true, directory: true));
            }
        }
        return new { packages };
    }

    private static IEnumerable<CadSyncEntity> ToEngineeringEntities(EvaluationReport eval)
    {
        static string Layer(BimMetadata? b) => !string.IsNullOrWhiteSpace(b?.Layer) ? b!.Layer : "0";
        static CadBimMetadata? Bim(BimMetadata? b) => b == null ? null : new(b.Category, b.Mark, b.Material, b.Level);
        static CadPoint2 P(Point2 p) => new(p.X, p.Y);
        static CadPoint3 P3(Point3 p) => new(p.X, p.Y, p.Z);
        int remaining = 4096;
        CadSyncEntity Solid(SolidOp3 s, int depth)
        {
            if (depth > 12 || --remaining < 0 || s.Operands.Count > remaining)
                throw new GraphException("Слишком сложный рецепт SolidOp3D для плана CAD.", "geometry_complexity_limit", s.Id);
            remaining -= s.Operands.Count;
            var operands = s.Operands.Select(o => o switch
            {
                Box3 b => new CadSyncEntity(b.Id, "Box3D", Layer(b.Bim), Origin3: P3(b.Origin),
                    Width: b.Width, Depth: b.Depth, Height: b.Height, Bim: Bim(b.Bim)),
                Extrusion3 e => new CadSyncEntity(e.Id, "Extrusion3D", Layer(e.Bim),
                    Points: e.Profile.Select(P).ToArray(), Closed: true, Elevation: e.Elevation, Height: e.Height, Bim: Bim(e.Bim)),
                SolidOp3 nested => Solid(nested, depth + 1),
                _ => throw new GraphException("Неподдерживаемый операнд 3D-тела.", "invalid_geometry", s.Id)
            }).ToArray();
            return new CadSyncEntity(s.Id, "SolidOp3D", Layer(s.Bim), Points: s.ProfileA?.Select(P).ToArray(),
                Closed: true, Elevation: s.ElevationA, Height: Math.Abs(s.ElevationB - s.ElevationA),
                Bim: Bim(s.Bim), SolidOp: s.Operation.ToString(), BoundsMin3: P3(s.BoundsMin), BoundsMax3: P3(s.BoundsMax),
                Operands: operands, ProfileB: s.ProfileB?.Select(P).ToArray(), ElevationB: s.ElevationB,
                Spine: s.Spine?.Select(P3).ToArray(), GeometryQuality: "estimated_preview_only");
        }

        foreach (var s in eval.Splines)
            yield return new CadSyncEntity(s.Id, "Spline", Layer(s.Bim), Points: s.ControlPoints.Select(P).ToArray(),
                Closed: s.Closed, Bim: Bim(s.Bim), SplineDegree: s.Degree, GeometryQuality: "interpolated_curve");
        foreach (var a in eval.Arcs3D)
            yield return new CadSyncEntity(a.Id, "Arc3D", Layer(a.Bim), Points3: a.SamplePoints(24).Select(P3).ToArray(),
                Start3: P3(a.Start), End3: P3(a.End), Bim: Bim(a.Bim), Mid3: P3(a.Mid), GeometryQuality: "sampled_curve");
        foreach (var s in eval.SolidOperations)
            yield return Solid(s, 0);
        foreach (var t in eval.Texts)
            yield return new CadSyncEntity(t.Id, t.IsMultiline ? "MText" : "Text", Layer(t.Bim), Start: P(t.Position),
                Text: t.Content, TextHeight: t.Height, RotationDeg: t.RotationDeg, Width: t.Width, Bim: Bim(t.Bim));
        foreach (var d in eval.Dimensions)
            yield return new CadSyncEntity(d.Id, "DimensionAligned", Layer(d.Bim), Start: P(d.Start), End: P(d.End),
                Text: d.TextOverride, DimOffset: d.Offset, Bim: Bim(d.Bim));
        foreach (var h in eval.Hatches)
            yield return new CadSyncEntity(h.Id, "Hatch", Layer(h.Bim), Points: h.Boundary.Select(P).ToArray(), Closed: true,
                Pattern: h.Pattern, PatternScale: h.Scale, RotationDeg: h.AngleDeg, Bim: Bim(h.Bim));
        foreach (var b in eval.Blocks)
            yield return new CadSyncEntity(b.Id, "BlockInsert", Layer(b.Bim), Start: P(b.Position), BlockName: b.BlockName,
                PatternScale: b.Scale, RotationDeg: b.RotationDeg, Attributes: b.Attributes, Bim: Bim(b.Bim));
    }
}
