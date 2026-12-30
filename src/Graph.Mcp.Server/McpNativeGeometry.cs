using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using Graph.Core;
using Graph.Editing;
using Graph.Geometry.Occt;

namespace Graph.Mcp.Server;

public sealed partial class McpServer
{
    private const int MaxNativeBodies = 16;
    private const int MaxSceneTriangles = 50000;
    private sealed record NativeMesh(string Id, GeometryMesh Mesh);
    private sealed record NativeMaterialization(EvaluationReport Evaluation, IReadOnlyList<NativeMesh> Meshes);

    private static GeometrySettings NativeSettings => new(MaxOperations: 1024, MaxTriangles: MaxSceneTriangles,
        TimeoutMilliseconds: 15000, MaxNativeMemoryMb: 512);

    private static IEnumerable<GeometryRecipeOutput> SolidRecipes(EvaluationReport report, string? selectedId = null)
    {
        bool Selected(string id) => selectedId == null || string.Equals(id, selectedId, StringComparison.Ordinal);
        foreach (var recipe in report.NativeRecipeOutputs.Where(r => Selected(r.Id))) yield return recipe;
        foreach (var box in report.Boxes3D.Where(r => Selected(r.Id)))
            yield return new GeometryRecipeOutput(box.Id, GeometryRecipe.Box(
                new Point3(box.Origin.X,box.Origin.Y,box.Origin.Z), box.Width,box.Depth,box.Height));
        foreach (var extrude in report.Extrusions3D.Where(r => Selected(r.Id)))
            yield return new GeometryRecipeOutput(extrude.Id, GeometryRecipe.PolygonPrism(
                extrude.Profile.Select(p => new Point2(p.X,p.Y)).ToArray(),extrude.Elevation,extrude.Height,GeometryFidelity.Approximate));
        foreach (var solid in report.SolidOperations.Where(r => Selected(r.Id)))
            yield return new GeometryRecipeOutput(solid.Id, GeometryRecipe.FromGeometry(solid));
    }

    private NativeMaterialization MaterializeGeometry(EvaluationReport report, JsonObject? args, bool wantMesh, CancellationToken ct)
    {
        bool explicitRequest = args?.ContainsKey("includeNative") == true;
        bool requested = explicitRequest ? RequireValue<bool>(args!, "includeNative") :
            _geometryKernel != null && report.NativeRecipeOutputs.Count > 0;
        string? outputId = TryGetString(args, "outputId");
        if (outputId != null && string.IsNullOrWhiteSpace(outputId)) throw new GraphException("outputId должен быть непустым.", "invalid_arguments");
        if (outputId != null)
        {
            if (explicitRequest && !requested) throw new GraphException("outputId требует includeNative.", "invalid_arguments");
            requested = true;
        }
        if (!requested) return new NativeMaterialization(report, Array.Empty<NativeMesh>());
        if (_geometryKernel == null) throw new GeometryKernelException("kernel_unavailable", "Сервер запущен без явно настроенного нативного воркера.");
        int count = report.NativeRecipeOutputs.Count + report.Boxes3D.Count + report.Extrusions3D.Count + report.Solids3D.Count;
        if (outputId == null && count > MaxNativeBodies)
            throw new GeometryKernelException("geometry_budget_exceeded", "Нативный MCP расчёт ограничен 16 телами. Укажите outputId.");
        // Select before translating legacy bodies where possible. A single ID must identify exactly one output.
        var choices = SolidRecipes(report,outputId).Take(MaxNativeBodies + 1).ToArray();
        if (choices.Length == 0 || (outputId != null && choices.Length != 1))
            throw new GraphException("Нативный outputId отсутствует или неоднозначен.", "invalid_geometry");
        if (choices.Length > MaxNativeBodies) throw new GeometryKernelException("geometry_budget_exceeded", "Слишком много тел.");
        var results = new List<NativeGeometryMetrics>(choices.Length);
        var meshes = new List<NativeMesh>(choices.Length);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        int triangles = 0;
        try
        {
            foreach (var choice in choices)
            {
                timeout.Token.ThrowIfCancellationRequested();
                var settings = NativeSettings with { MaxTriangles = Math.Max(1, MaxSceneTriangles - triangles) };
                var result = _geometryKernel.EvaluateAsync(choice.Recipe, new GeometryQuery(IncludeMesh: wantMesh), settings,
                    timeout.Token).GetAwaiter().GetResult();
                if (result.IsValid != true)
                    throw new GeometryKernelException("invalid_geometry", $"Нативное тело «{choice.Id}» не прошло проверку.");
                results.Add(new NativeGeometryMetrics(choice.Id,result.Kernel,result.Fidelity.ToString(),
                    result.Mass,result.Bounds,result.IsValid,result.Inertia,result.Mesh?.TriangleCount));
                if (wantMesh)
                {
                    if (result.Mesh == null) throw new GeometryKernelException("kernel_capability_unavailable", "Ядро не вернуло тесселяцию.");
                    triangles += result.Mesh.TriangleCount;
                    if (triangles > MaxSceneTriangles) throw new GeometryKernelException("geometry_budget_exceeded", "Тесселяция превышает лимит MCP.");
                    meshes.Add(new NativeMesh(choice.Id,result.Mesh));
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            throw new GeometryKernelException("geometry_timeout", "Превышен общий лимит нативного MCP расчёта.");
        }
        bool all = results.Count == count;
        double? exactVolume = all && !report.IsPartial && report.GeometryMeshes.Count == 0 && results.All(r => r.Fidelity == GeometryFidelity.ExactBRep.ToString())
            ? results.Sum(r => r.Mass.Volume) : null;
        if (exactVolume.HasValue && !double.IsFinite(exactVolume.Value))
            throw new GeometryKernelException("overflow", "Переполнение суммарного объёма.");
        var resultIds = results.Select(r=>r.Id).ToHashSet(StringComparer.Ordinal);
        return new NativeMaterialization(report with
        {
            NativeGeometry = results.AsReadOnly(),
            NativeEvaluationStatus = report.IsPartial ? "materialized_partial" : all ? "materialized_all" : "materialized_selection",
            NativeSceneVolume = exactVolume,
            GeometryRecipes = report.GeometryRecipes.Select(r => r with { RequiresNativeEvaluation = !resultIds.Contains(r.Id) }).ToArray()
        }, meshes.AsReadOnly());
    }

    private object HandleGeometryClash(JsonObject? args, CancellationToken ct)
    {
        CheckFields(args, "path", "json", "outputIdA", "outputIdB");
        string a = RequireString(args, "outputIdA"), b = RequireString(args, "outputIdB");
        if (a == b) throw new GraphException("Укажите два разных ID тел.", "invalid_arguments");
        if (_geometryKernel == null) throw new GeometryKernelException("kernel_unavailable", "Сервер запущен без нативного воркера.");
        string source = ReadDetachedGraph(args,ct);
        var eval = _app.EvaluateGraph(json: source, cancellationToken: ct);
        if (!eval.Valid) throw new GraphException("Граф не прошёл проверку.", "invalid_graph");
        if (eval.IsPartial) throw new GraphException("Проверка коллизий частичного графа запрещена.", "graph_partial");
        GeometryRecipe Select(string id)
        {
            var matches=SolidRecipes(eval,id).Take(2).ToArray();
            if(matches.Length!=1) throw new GraphException("outputId отсутствует или неоднозначен.", "invalid_geometry");
            return matches[0].Recipe;
        }
        var comparison = _geometryKernel.CompareAsync(Select(a),Select(b),NativeSettings,ct).GetAwaiter().GetResult();
        return new
        {
            outputIdA=a, outputIdB=b, comparison.Kernel,
            fidelity=comparison.Fidelity.ToString(), comparison.IntersectionVolume, comparison.Distance,
            isClash=comparison.IntersectionVolume>0,
            sourceSha256=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source))).ToLowerInvariant()
        };
    }

    private object HandleGeometryExportProposal(JsonObject? args, CancellationToken ct)
    {
        CheckFields(args, "path", "json", "outputId", "outputPath");
        string id = RequireString(args, "outputId");
        string path = ResolveAllowedMcpPath(RequireString(args, "outputPath"), mustExist: false);
        if (Directory.Exists(path)) throw new GraphException("Целевой путь является каталогом.", "invalid_arguments");
        GeometryExchangeFormat format = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".step" or ".stp" => GeometryExchangeFormat.Step,
            ".iges" or ".igs" => GeometryExchangeFormat.Iges,
            ".brep" => GeometryExchangeFormat.Brep,
            ".stl" => GeometryExchangeFormat.Stl,
            ".obj" => GeometryExchangeFormat.Obj,
            ".glb" => GeometryExchangeFormat.Glb,
            _ => throw new GraphException("Поддерживаются STEP, IGES, BREP, STL, OBJ, GLB.", "unsupported_format")
        };
        var source = ReadDetachedGraph(args,ct);
        var evaluation = _app.EvaluateGraph(json: source, cancellationToken: ct);
        if (!evaluation.Valid) throw new GraphException("Граф не прошёл проверку.", "invalid_graph");
        if (evaluation.IsPartial) throw new GraphException("Экспорт частичного графа запрещён.", "graph_partial");
        var meshMatches = evaluation.MeshOutputs.Where(m => m.Id == id).Take(2).ToArray();
        var matches = SolidRecipes(evaluation,id).Take(2).ToArray();
        if (matches.Length + meshMatches.Length != 1)
            throw new GraphException("Геометрический outputId отсутствует или неоднозначен.", "invalid_geometry");
        GeometryArtifact artifact;
        GeometryResult? native = null;
        if (meshMatches.Length == 1)
        {
            if (format is not (GeometryExchangeFormat.Stl or GeometryExchangeFormat.Obj or GeometryExchangeFormat.Glb))
                throw new GeometryKernelException("unsupported_format", "Тесселированная сетка не является точной B-Rep. Доступны STL/OBJ/GLB.");
            ct.ThrowIfCancellationRequested();
            artifact = MeshExchange.Export(meshMatches[0].Mesh,format,1);
            ct.ThrowIfCancellationRequested();
        }
        else
        {
            if (_geometryKernel == null) throw new GeometryKernelException("kernel_unavailable", "Сервер запущен без нативного воркера.");
            // Worker receives recipe and format only, never the requested filesystem path.
            native = _geometryKernel.EvaluateAsync(matches[0].Recipe, new GeometryQuery(ExportFormat: format),NativeSettings,ct).GetAwaiter().GetResult();
            if (native.IsValid != true || native.Artifact == null || native.Artifact.Format != format)
                throw new GeometryKernelException("invalid_geometry", "Ядро не вернуло проверенный артефакт нужного формата.");
            artifact = native.Artifact;
        }
        return new
        {
            outputId = id,
            outputPath = path,
            format = format.ToString(),
            sourceSha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source))).ToLowerInvariant(),
            artifactSha256 = Convert.ToHexString(SHA256.HashData(artifact.Bytes.ToArray())).ToLowerInvariant(),
            artifactByteCount = artifact.Bytes.Count,
            fidelity = artifact.Fidelity.ToString(),
            nativeFidelity = native?.Fidelity.ToString(),
            kernel = native?.Kernel,
            mass = native?.Mass,
            meshTriangleCount = meshMatches.Length == 1 ? (int?)meshMatches[0].Mesh.TriangleCount : null,
            approvalRequired = true,
            written = false,
            wouldOverwrite = File.Exists(path),
            instruction = "Проверьте выбранный ID, формат, точность и путь. Запись выполняет человек через Graph.Cli geometry-export с L2 --approve; MCP не сохраняет файл."
        };
    }
}
