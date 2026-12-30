using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using Graph.Core;

namespace Graph.Editing;

public sealed record GraphSnapshot(
    Guid DocumentId,
    string? Path,
    long Revision,
    IReadOnlyList<EditorNode> Nodes,
    IReadOnlyList<string> Outputs,
    IReadOnlyList<Diagnostic> Diagnostics);

public sealed record ValidationReport(
    bool Valid,
    int NodeCount,
    int OutputCount,
    IReadOnlyList<Diagnostic> Diagnostics)
{
    public bool IsPartial { get; init; }
    public IReadOnlyList<string> FrozenNodes { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> BlockedNodes { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> SuppressedOutputs { get; init; } = Array.Empty<string>();
}

public sealed record PointDto(double X, double Y);
public sealed record Point3Dto(double X, double Y, double Z);
public sealed record BimDto(string Category, string Mark, string Material, string Level, string Layer);
public sealed record SegmentDto(string Id, PointDto Start, PointDto End, BimDto? Bim = null);
public sealed record CircleDto(string Id, PointDto Center, double Radius, BimDto? Bim = null);
public sealed record ArcDto(string Id, PointDto Center, double Radius, double StartAngleDeg, double EndAngleDeg, BimDto? Bim = null);
public sealed record PolylineDto(string Id, IReadOnlyList<PointDto> Points, bool Closed, BimDto? Bim = null);
public sealed record Segment3Dto(string Id, Point3Dto Start, Point3Dto End, BimDto? Bim = null);
public sealed record Polyline3Dto(string Id, IReadOnlyList<Point3Dto> Points, bool Closed, BimDto? Bim = null);
public sealed record Box3Dto(string Id, Point3Dto Origin, double Width, double Depth, double Height, double Volume, BimDto? Bim = null);
public sealed record Extrusion3Dto(string Id, IReadOnlyList<PointDto> Profile, double Elevation, double Height, double Volume, BimDto? Bim = null);
// Keep wire-level solid results bounded: a shared operand DAG must not expand into
// an exponential JSON tree. The CAD planning path retains the in-memory recipe and
// checks explicit expansion budgets when creating the bridge message.
public sealed record GeometryRecipeDescriptor(string Id, string Operation, string SourceFidelity,
    int ParameterCount, IReadOnlyList<double> ParameterPreview, IReadOnlyList<string> OperandOperations,
    bool RequiresNativeEvaluation = true);
public sealed record GeometryMeshDescriptor(string Id, int VertexCount, int TriangleCount, string Fidelity = "Approximate");
public sealed record NativeGeometryMetrics(string Id, GeometryKernelFingerprint Kernel, string Fidelity,
    GeometryMass Mass, GeometryBounds? Bounds, bool? IsValid, GeometryInertia? Inertia, int? TriangleCount);
public sealed record SolidOperandRef(string Id, string Type);
public sealed record SolidEvaluationDto(string Id, string Operation, double EstimatedVolume,
    Point3 BoundsMin, Point3 BoundsMax, IReadOnlyList<SolidOperandRef> Operands,
    IReadOnlyList<Point2>? ProfileA, IReadOnlyList<Point2>? ProfileB, double ElevationA,
    double ElevationB, IReadOnlyList<Point3>? Spine, BimMetadata? Bim);
public sealed record NodeEvaluationDto(
    string Id,
    string Type,
    string ValueType,
    string Label,
    double DurationMs,
    bool FromCache,
    IReadOnlyDictionary<string, string> Inputs);

public sealed record EvaluationReport(
    bool Valid,
    IReadOnlyList<NodeEvaluationDto> Nodes,
    IReadOnlyList<SegmentDto> Lines,
    double TotalDurationMs,
    IReadOnlyList<Diagnostic> Diagnostics,
    IReadOnlyList<CircleDto>? Circles = null,
    IReadOnlyList<ArcDto>? Arcs = null,
    IReadOnlyList<PolylineDto>? Polylines = null)
{
    public IReadOnlyList<CircleDto> Circles { get; init; } = Circles ?? Array.Empty<CircleDto>();
    public IReadOnlyList<ArcDto> Arcs { get; init; } = Arcs ?? Array.Empty<ArcDto>();
    public IReadOnlyList<PolylineDto> Polylines { get; init; } = Polylines ?? Array.Empty<PolylineDto>();
    public IReadOnlyList<Segment3Dto> Lines3D { get; init; } = Array.Empty<Segment3Dto>();
    public IReadOnlyList<Polyline3Dto> Polylines3D { get; init; } = Array.Empty<Polyline3Dto>();
    public IReadOnlyList<Box3Dto> Boxes3D { get; init; } = Array.Empty<Box3Dto>();
    public IReadOnlyList<Extrusion3Dto> Extrusions3D { get; init; } = Array.Empty<Extrusion3Dto>();
    public IReadOnlyList<Spline2> Splines { get; init; } = Array.Empty<Spline2>();
    public IReadOnlyList<Arc3> Arcs3D { get; init; } = Array.Empty<Arc3>();
    public IReadOnlyList<SolidEvaluationDto> Solids3D { get; init; } = Array.Empty<SolidEvaluationDto>();
    [JsonIgnore]
    public IReadOnlyList<SolidOp3> SolidOperations { get; init; } = Array.Empty<SolidOp3>();
    public IReadOnlyList<TextNote2> Texts { get; init; } = Array.Empty<TextNote2>();
    public IReadOnlyList<Dimension2> Dimensions { get; init; } = Array.Empty<Dimension2>();
    public IReadOnlyList<Hatch2> Hatches { get; init; } = Array.Empty<Hatch2>();
    public IReadOnlyList<BlockInsert2> Blocks { get; init; } = Array.Empty<BlockInsert2>();
    public bool IsPartial { get; init; }
    public IReadOnlyList<string> FrozenNodes { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> BlockedNodes { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> SuppressedOutputs { get; init; } = Array.Empty<string>();
    public double TotalVolume { get; init; }
    // TotalVolume is the legacy/basic subtotal. Native recipe volumes are separate until evaluated.
    public IReadOnlyList<GeometryRecipeDescriptor> GeometryRecipes { get; init; } = Array.Empty<GeometryRecipeDescriptor>();
    [JsonIgnore]
    public IReadOnlyList<GeometryRecipeOutput> NativeRecipeOutputs { get; init; } = Array.Empty<GeometryRecipeOutput>();
    public IReadOnlyList<GeometryMeshDescriptor> GeometryMeshes { get; init; } = Array.Empty<GeometryMeshDescriptor>();
    [JsonIgnore] public IReadOnlyList<GeometryMeshOutput> MeshOutputs { get; init; } = Array.Empty<GeometryMeshOutput>();
    public bool HasUnmaterializedGeometry => NativeRecipeOutputs.Count != 0 || MeshOutputs.Count != 0;
    public IReadOnlyList<NativeGeometryMetrics> NativeGeometry { get; init; } = Array.Empty<NativeGeometryMetrics>();
    public string NativeEvaluationStatus { get; init; } = "not_requested";
    public double? NativeSceneVolume { get; init; }
    public bool VolumeComplete => !IsPartial && GeometryRecipes.Count == 0 && GeometryMeshes.Count == 0 && !HasEstimatedVolumes;
    // SolidOp3 estimates are deliberately distinguished from exact B-Rep mass properties.
    public bool HasEstimatedVolumes => Solids3D.Count != 0;
    public int ComputedNodeCount => Nodes.Count(n => !n.FromCache);
    public int CachedNodeCount => Nodes.Count(n => n.FromCache);
}

public sealed record BoundsDto(double MinX, double MinY, double MaxX, double MaxY, double Width, double Height);

public sealed record PreviewReport(
    bool Valid,
    int NodeCount,
    IReadOnlyList<SegmentDto> Lines,
    BoundsDto? Bounds,
    string Summary,
    string? Svg,
    IReadOnlyList<Diagnostic> Diagnostics,
    IReadOnlyList<CircleDto>? Circles = null,
    IReadOnlyList<ArcDto>? Arcs = null,
    IReadOnlyList<PolylineDto>? Polylines = null)
{
    public IReadOnlyList<CircleDto> Circles { get; init; } = Circles ?? Array.Empty<CircleDto>();
    public IReadOnlyList<ArcDto> Arcs { get; init; } = Arcs ?? Array.Empty<ArcDto>();
    public IReadOnlyList<PolylineDto> Polylines { get; init; } = Polylines ?? Array.Empty<PolylineDto>();
    public bool IsPartial { get; init; }
    public IReadOnlyList<string> FrozenNodes { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> BlockedNodes { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> SuppressedOutputs { get; init; } = Array.Empty<string>();
    public string? PngRenderMode { get; init; }
    public IReadOnlyList<string> NativePreviewIds { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> ManagedMeshPreviewIds { get; init; } = Array.Empty<string>();
    public IReadOnlyList<GeometryMeshDescriptor> GeometryMeshes { get; init; } = Array.Empty<GeometryMeshDescriptor>();
    public IReadOnlyList<GeometryRecipeDescriptor> GeometryRecipes { get; init; } = Array.Empty<GeometryRecipeDescriptor>();
    public IReadOnlyList<NativeGeometryMetrics> NativeGeometry { get; init; } = Array.Empty<NativeGeometryMetrics>();
    public string NativeEvaluationStatus { get; init; } = "not_requested";
    public double? NativeSceneVolume { get; init; }
    [JsonIgnore]
    public EvaluationReport? Evaluation { get; init; }
}

public sealed record GraphDiff(
    IReadOnlyList<string> AddedNodes,
    IReadOnlyList<string> RemovedNodes,
    IReadOnlyList<string> ModifiedNodes,
    IReadOnlyList<string> AddedLinks,
    IReadOnlyList<string> RemovedLinks,
    IReadOnlyList<string> AddedOutputs,
    IReadOnlyList<string> RemovedOutputs);

public sealed record ProposalReport(
    Guid ProposalId,
    Guid DocumentId,
    long BaseRevision,
    bool Valid,
    GraphDiff Diff,
    BoundsDto? Bounds,
    IReadOnlyList<Diagnostic> Diagnostics,
    GeometryDiff? Geometry = null,
    string Status = "pending",
    string? Description = null,
    string? GraphJson = null);

public sealed record ResourceDescriptor(string Uri, string Name, string Description, string MimeType);
public sealed record ResourceTemplateDescriptor(string UriTemplate, string Name, string Description, string MimeType);
public sealed record ResourceContent(string Uri, string MimeType, string Text);

public sealed record PromptArgumentDescriptor(string Name, string Description, bool Required);
public sealed record PromptDescriptor(
    string Name,
    string Description,
    IReadOnlyList<PromptArgumentDescriptor> Arguments);
public sealed record PromptMessage(string Role, string Text);
public sealed record PromptResult(string Description, IReadOnlyList<PromptMessage> Messages);

/// <summary>Application facade for CLI, tests, and MCP Server (L0-L1 read, context, and evaluate).</summary>
public sealed class GraphApplication
{
    public const int MaxFileBytes = GraphDefinition.MaxFileBytes;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static string? LiteralType(NodeDescriptor node) =>
        node.HasNumericValue ? "number" :
        node.HasBooleanValue ? "boolean" :
        node.HasStringValue ? "string" : null;

    // JSON Schema describes the syntax. graph_validate checks references, types and geometry.
    private static string BuildSchemaV1()
    {
        var id = new { type = "string", minLength = 1, maxLength = 32, pattern = @"^[\p{L}\p{Nd}_-]+$" };
        object NodeSchema(NodeDescriptor node)
        {
            var properties = new Dictionary<string, object>
            {
                ["id"] = id,
                ["type"] = new { @const = node.Type }
            };
            if (LiteralType(node) is string literal)
                properties["value"] = new { type = literal };
            else if (ManualNodeSettings.IsManual(node.Type))
            {
                properties["manual"] = new
                {
                    type = "object",
                    required = new[] { "manualOnly", "timeoutMs" },
                    properties = new Dictionary<string, object>
                    {
                        ["manualOnly"] = new { @const = true },
                        ["timeoutMs"] = new { type = "integer", minimum = 1, maximum = 120000 },
                        ["prompt"] = new { type = "string" },
                        ["serverId"] = new { type = "string" },
                        ["toolName"] = new { type = "string" },
                        ["argumentsJson"] = new { type = "string" },
                        ["pinnedValue"] = new { type = "string" },
                        ["pinnedAt"] = new { type = "string" },
                        ["source"] = new { type = "string" },
                        ["pinnedRequest"] = new { type = "string" }
                    },
                    additionalProperties = false
                };
            }
            else
            {
                var ports = NodeCatalog.Ports(node.Type);
                properties["inputs"] = new
                {
                    type = "object",
                    required = ports,
                    properties = ports.ToDictionary(name => name, _ => id),
                    additionalProperties = false
                };
                var requiredKeys = properties.Keys.ToArray();
                properties["frozen"] = new { type = "boolean" };
                properties["lacing"] = new
                {
                    type = "string",
                    @enum = new[] { "auto", "shortest", "longest", "crossProduct" }
                };
                properties["inputLevels"] = new
                {
                    type = "object",
                    properties = ports.ToDictionary(name => name, _ => (object)new
                    {
                        type = "object",
                        required = new[] { "level" },
                        properties = new Dictionary<string, object>
                        {
                            ["level"] = new { type = "integer", minimum = 1, maximum = 3 },
                            ["keepListStructure"] = new { type = "boolean" }
                        },
                        additionalProperties = false
                    }),
                    additionalProperties = false
                };
                return new { type = "object", required = requiredKeys, properties, additionalProperties = false };
            }
            var literalRequired = properties.Keys.ToArray();
            properties["frozen"] = new { type = "boolean" };
            return new { type = "object", required = literalRequired, properties, additionalProperties = false };
        }

        return JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["$schema"] = "https://json-schema.org/draft/2020-12/schema",
            ["$id"] = "graph://schema/version/1",
            ["title"] = "NanoCAD Visual Programming Graph v1",
            ["type"] = "object",
            ["required"] = new[] { "version", "nodes", "outputs" },
            ["additionalProperties"] = false,
            ["properties"] = new
            {
                version = new { @const = 1 },
                nodes = new
                {
                    type = "array", minItems = 1, maxItems = GraphDefinition.MaxNodes,
                    items = new { oneOf = NodeCatalog.All.Select(NodeSchema).ToArray() }
                },
                outputs = new
                {
                    type = "array", minItems = 1, maxItems = GraphDefinition.MaxNodes,
                    uniqueItems = true, items = id,
                    description = "Укажите идентификаторы геометрических узлов с isOutputCandidate = true."
                }
            }
        }, JsonOptions);
    }

    private sealed class StoredProposal
    {
        public StoredProposal(GraphChangeSet changeSet, ProposalReport report)
        {
            ChangeSet = changeSet;
            Report = report;
        }
        public GraphChangeSet ChangeSet { get; }
        public ProposalReport Report { get; set; }
    }

    private readonly string[] _allowedRoots;
    private GraphEvaluationCache _evaluationCache = new();
    private const int MaxCachedNodeEntries = 1024;
    private readonly ConcurrentDictionary<Guid, (string? Path, GraphDocument Doc)> _documents = new();
    private readonly ConcurrentDictionary<Guid, StoredProposal> _proposals = new();

    public GraphApplication(IEnumerable<string>? allowedRoots = null)
    {
        var roots = (allowedRoots ?? Array.Empty<string>())
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(NormalizeDirectory)
            .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            .ToArray();
        _allowedRoots = roots.Length > 0 ? roots : new[] { NormalizeDirectory(Directory.GetCurrentDirectory()) };
    }

    public IReadOnlyList<string> AllowedRoots => Array.AsReadOnly(_allowedRoots);

    public IReadOnlyList<NodeDescriptor> SearchNodes(string? query = null, string? category = null) =>
        NodeCatalog.Search(query, category);

    public NodeDescriptor DescribeNode(string type) => NodeCatalog.Describe(type);

    public string ResolveAllowedPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new GraphException("Укажите путь к файлу графа.", "invalid_arguments");

        string candidate;
        try
        {
            candidate = Path.IsPathRooted(path)
                ? Path.GetFullPath(path)
                : Path.GetFullPath(Path.Combine(_allowedRoots[0], path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new GraphException($"Недопустимый путь «{path}».", "invalid_arguments");
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        bool allowed = _allowedRoots.Any(root =>
            candidate.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar, comparison) ||
            string.Equals(candidate, root, comparison));
        if (!allowed)
            throw new GraphException("Доступ к пути запрещён политикой безопасности.", "access_denied");

        if (!File.Exists(candidate))
            throw new GraphException($"Файл не найден: «{path}».", "file_not_found");

        var info = new FileInfo(candidate);
        if (info.Length > MaxFileBytes)
            throw new GraphException("Файл графа больше 1 МиБ.", "file_too_large");

        return candidate;
    }

    public GraphSnapshot GetGraph(string path)
    {
        string full = ResolveAllowedPath(path);
        string json = ReadUtf8(full);
        var doc = GraphDocument.Parse(json);
        _documents[doc.Id] = (full, doc);
        return new GraphSnapshot(doc.Id, full, doc.Revision, doc.Nodes, doc.Outputs, doc.Diagnostics);
    }

    public ValidationReport ValidateGraph(string? path = null, string? json = null)
    {
        try
        {
            string source = LoadJsonInput(path, json);
            var doc = GraphDocument.Parse(source);
            return new ValidationReport(doc.Diagnostics.Count == 0, doc.Nodes.Count, doc.Outputs.Count, doc.Diagnostics)
            {
                IsPartial = doc.Result?.IsPartial == true,
                FrozenNodes = doc.Result?.FrozenNodes ?? Array.Empty<string>(),
                BlockedNodes = doc.Result?.BlockedNodes ?? Array.Empty<string>(),
                SuppressedOutputs = doc.Result?.SuppressedOutputs ?? Array.Empty<string>()
            };
        }
        catch (GraphException ex) when (ex.Code is "access_denied" or "file_not_found" or "file_too_large" or "invalid_arguments")
        {
            throw;
        }
        catch (GraphException ex)
        {
            return new ValidationReport(false, 0, 0, new[] { new Diagnostic(ex.Code, ex.Message, ex.NodeId, ex.Port) });
        }
        catch (JsonException ex)
        {
            return new ValidationReport(false, 0, 0, new[] { new Diagnostic("invalid_json", ex.Message) });
        }
    }

    public EvaluationReport EvaluateGraph(
        string? path = null,
        string? json = null,
        CancellationToken cancellationToken = default,
        Action<int, int, string>? onProgress = null,
        bool useCache = false)
    {
        try
        {
            var result = EvaluateResult(path, json, cancellationToken, onProgress, useCache);
            var nodes = result.Nodes.Select(n => new NodeEvaluationDto(
                n.Id, n.Type, n.ValueType, n.Label, n.DurationMs, n.FromCache, n.Inputs)).ToArray();
            var lines = result.Lines.Select(ToDto).ToArray();
            var circles = result.Circles.Select(c => new CircleDto(c.Id, new PointDto(c.Center.X, c.Center.Y), c.Radius, ToBim(c.Bim))).ToArray();
            var arcs = result.Arcs.Select(a => new ArcDto(a.Id, new PointDto(a.Center.X, a.Center.Y), a.Radius, a.StartAngleDeg, a.EndAngleDeg, ToBim(a.Bim))).ToArray();
            var polylines = result.Polylines.Select(p => new PolylineDto(p.Id, p.Points.Select(pt => new PointDto(pt.X, pt.Y)).ToArray(), p.Closed, ToBim(p.Bim))).ToArray();
            var lines3 = result.Lines3D.Select(l => new Segment3Dto(l.Id,
                new Point3Dto(l.Start.X, l.Start.Y, l.Start.Z),
                new Point3Dto(l.End.X, l.End.Y, l.End.Z),
                ToBim(l.Bim))).ToArray();
            var polylines3 = result.Polylines3D.Select(p => new Polyline3Dto(p.Id,
                p.Points.Select(pt => new Point3Dto(pt.X, pt.Y, pt.Z)).ToArray(),
                p.Closed, ToBim(p.Bim))).ToArray();
            var boxes3 = result.Boxes3D.Select(b => new Box3Dto(b.Id,
                new Point3Dto(b.Origin.X, b.Origin.Y, b.Origin.Z),
                b.Width, b.Depth, b.Height, b.Volume, ToBim(b.Bim))).ToArray();
            var extrusions3 = result.Extrusions3D.Select(e => new Extrusion3Dto(e.Id,
                e.Profile.Select(pt => new PointDto(pt.X, pt.Y)).ToArray(),
                e.Elevation, e.Height, e.Volume, ToBim(e.Bim))).ToArray();
            return new EvaluationReport(true, nodes, lines, result.TotalDurationMs, Array.Empty<Diagnostic>(), circles, arcs, polylines)
            {
                Lines3D = lines3,
                Polylines3D = polylines3,
                Boxes3D = boxes3,
                Extrusions3D = extrusions3,
                Splines = result.Splines,
                Arcs3D = result.Arcs3D,
                SolidOperations = result.Solids3D,
                Solids3D = result.Solids3D.Select(SolidToDto).ToArray(),
                Texts = result.Texts,
                Dimensions = result.Dimensions,
                Hatches = result.Hatches,
                Blocks = result.Blocks,
                GeometryRecipes = result.GeometryRecipes.Select(r => new GeometryRecipeDescriptor(r.Id,
                    r.Recipe.Operation.ToString(), r.Recipe.SourceFidelity.ToString(), r.Recipe.Parameters.Count,
                    r.Recipe.Parameters.Take(64).ToArray(), r.Recipe.Operands.Select(o => o.Operation.ToString()).ToArray())).ToArray(),
                NativeRecipeOutputs = result.GeometryRecipes,
                GeometryMeshes = result.GeometryMeshes.Select(m=>new GeometryMeshDescriptor(m.Id,m.Mesh.Positions.Count/3,m.Mesh.TriangleCount)).ToArray(),
                MeshOutputs = result.GeometryMeshes,
                NativeEvaluationStatus = result.GeometryRecipes.Count > 0 ? "native_required" : "not_requested",
                IsPartial = result.IsPartial,
                FrozenNodes = result.FrozenNodes,
                BlockedNodes = result.BlockedNodes,
                SuppressedOutputs = result.SuppressedOutputs,
                TotalVolume = result.TotalVolume
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (GraphException ex) when (ex.Code is "access_denied" or "file_not_found" or "file_too_large" or "invalid_arguments")
        {
            throw;
        }
        catch (GraphException ex)
        {
            return new EvaluationReport(false, Array.Empty<NodeEvaluationDto>(), Array.Empty<SegmentDto>(), 0,
                new[] { new Diagnostic(ex.Code, ex.Message, ex.NodeId, ex.Port) });
        }
        catch (JsonException ex)
        {
            return new EvaluationReport(false, Array.Empty<NodeEvaluationDto>(), Array.Empty<SegmentDto>(), 0,
                new[] { new Diagnostic("invalid_json", ex.Message) });
        }
    }

    private static SolidEvaluationDto SolidToDto(SolidOp3 solid) =>
        new(solid.Id, solid.Operation.ToString(), solid.EstimatedVolume, solid.BoundsMin, solid.BoundsMax,
            solid.Operands.Select(o => o switch
            {
                Box3 b => new SolidOperandRef(b.Id, "Box3D"),
                Extrusion3 e => new SolidOperandRef(e.Id, "Extrusion3D"),
                SolidOp3 so => new SolidOperandRef(so.Id, "SolidOp3D"),
                _ => new SolidOperandRef("", "unsupported")
            }).ToArray(), solid.ProfileA, solid.ProfileB, solid.ElevationA, solid.ElevationB, solid.Spine, solid.Bim);

    private GraphResult EvaluateResult(string? path, string? json, CancellationToken cancellationToken,
        Action<int, int, string>? onProgress = null, bool useCache = false)
    {
        string source = LoadJsonInput(path, json);
        // Opt-in cache for repeat/incremental MCP evaluation; keep only a bounded generation.
        // An in-flight call retains its own cache object if another call retires the generation.
        var cache = useCache ? Volatile.Read(ref _evaluationCache) : null;
        try { return GraphEngine.Evaluate(source, cache, cancellationToken, onProgress); }
        finally
        {
            if (cache != null && cache.Count >= MaxCachedNodeEntries)
                Interlocked.CompareExchange(ref _evaluationCache, new GraphEvaluationCache(), cache);
        }
    }

    public TabularData TableFromBim(string? path = null, string? json = null,
        CancellationToken cancellationToken = default)
    {
        var result = EvaluateResult(path, json, cancellationToken);
        result.RequireComplete("BIM table");
        if (result.HasUnmaterializedGeometry)
            throw new GraphException("Спецификация содержит нативные рецепты или сетки без рассчитанных BIM-метаданных; неполная таблица запрещена.", "geometry_kernel_required");
        return TableExchange.FromGraphResult(result);
    }

    public PreviewReport PreviewGraph(
        string? path = null,
        string? json = null,
        bool includeSvg = false,
        CancellationToken cancellationToken = default,
        Action<int, int, string>? onProgress = null)
    {
        var eval = EvaluateGraph(path, json, cancellationToken, onProgress);
        if (!eval.Valid)
            return new PreviewReport(false, 0, Array.Empty<SegmentDto>(), null,
                eval.Diagnostics.FirstOrDefault()?.Message ?? "Ошибка графа.", null, eval.Diagnostics);

        var bounds = ComputeBounds(eval.Lines, eval.Circles, eval.Arcs, eval.Polylines);
        int count3d = eval.Lines3D.Count + eval.Polylines3D.Count + eval.Boxes3D.Count + eval.Extrusions3D.Count
            + eval.Arcs3D.Count + eval.Solids3D.Count;
        int totalObjects = eval.Lines.Count + eval.Circles.Count + eval.Arcs.Count + eval.Polylines.Count + count3d
            + eval.Splines.Count + eval.Texts.Count + eval.Dimensions.Count + eval.Hatches.Count + eval.Blocks.Count + eval.GeometryRecipes.Count + eval.GeometryMeshes.Count;
        if (totalObjects == 0)
            return new PreviewReport(true, eval.Nodes.Count, eval.Lines, null,
                $"Узлов {eval.Nodes.Count}, объектов 0{(eval.IsPartial ? " (частичный результат Freeze)" : "")}", null, Array.Empty<Diagnostic>(),
                eval.Circles, eval.Arcs, eval.Polylines) { Evaluation = eval, GeometryRecipes = eval.GeometryRecipes, GeometryMeshes = eval.GeometryMeshes, NativeEvaluationStatus = eval.NativeEvaluationStatus,
                IsPartial = eval.IsPartial, FrozenNodes = eval.FrozenNodes, BlockedNodes = eval.BlockedNodes, SuppressedOutputs = eval.SuppressedOutputs };

        var parts = new List<string>();
        if (eval.Lines.Count > 0) parts.Add($"отрезков {eval.Lines.Count}");
        if (eval.Circles.Count > 0) parts.Add($"окружностей {eval.Circles.Count}");
        if (eval.Arcs.Count > 0) parts.Add($"дуг {eval.Arcs.Count}");
        if (eval.Polylines.Count > 0) parts.Add($"полилиний {eval.Polylines.Count}");
        if (eval.Lines3D.Count > 0) parts.Add($"отрезков 3D {eval.Lines3D.Count}");
        if (eval.Polylines3D.Count > 0) parts.Add($"полилиний 3D {eval.Polylines3D.Count}");
        if (eval.Boxes3D.Count > 0) parts.Add($"Box3D {eval.Boxes3D.Count}");
        if (eval.Extrusions3D.Count > 0) parts.Add($"Extrude3D {eval.Extrusions3D.Count}");
        if (eval.Splines.Count > 0) parts.Add($"сплайнов {eval.Splines.Count}");
        if (eval.Arcs3D.Count > 0) parts.Add($"дуг 3D {eval.Arcs3D.Count}");
        if (eval.Solids3D.Count > 0) parts.Add($"операций над телами {eval.Solids3D.Count} (приблизительно)");
        if (eval.Texts.Count > 0) parts.Add($"текстов {eval.Texts.Count}");
        if (eval.Dimensions.Count > 0) parts.Add($"размеров {eval.Dimensions.Count}");
        if (eval.Hatches.Count > 0) parts.Add($"штриховок {eval.Hatches.Count}");
        if (eval.Blocks.Count > 0) parts.Add($"блоков {eval.Blocks.Count}");
        if (eval.GeometryRecipes.Count > 0) parts.Add($"рецептов B-Rep {eval.GeometryRecipes.Count} (ожидают нативную геометрию)");
        if (eval.GeometryMeshes.Count > 0) parts.Add($"сеток {eval.GeometryMeshes.Count} (тесселированная геометрия)");
        string dims = bounds != null ? $" ({Fmt(bounds.Width)} × {Fmt(bounds.Height)})" : "";
        string vol = eval.TotalVolume > 0 ? $", {(eval.HasEstimatedVolumes ? "оценка объёма" : "объём")} {Fmt(eval.TotalVolume)}" : "";
        var summary = $"Узлов {eval.Nodes.Count}, {(parts.Count > 0 ? string.Join(", ", parts) : $"объектов {totalObjects}")}{dims}{vol}{(eval.IsPartial ? " (частичный результат Freeze)" : "")}";
        string? svg = includeSvg && bounds != null ? RenderSvg(eval.Lines, eval.Circles, eval.Arcs, eval.Polylines, bounds) : null;
        return new PreviewReport(true, eval.Nodes.Count, eval.Lines, bounds, summary, svg, Array.Empty<Diagnostic>(),
            eval.Circles, eval.Arcs, eval.Polylines) { Evaluation = eval, GeometryRecipes = eval.GeometryRecipes, GeometryMeshes = eval.GeometryMeshes, NativeEvaluationStatus = eval.NativeEvaluationStatus,
                IsPartial = eval.IsPartial, FrozenNodes = eval.FrozenNodes, BlockedNodes = eval.BlockedNodes, SuppressedOutputs = eval.SuppressedOutputs };
    }

    public ProposalReport ProposeChanges(
        Guid documentId,
        long baseRevision,
        IReadOnlyList<GraphCommand> commands,
        CancellationToken cancellationToken = default,
        string? description = null)
    {
        if (!_documents.TryGetValue(documentId, out var entry))
            throw new GraphException($"Документ «{documentId}» не найден.", "missing_document");
        var doc = entry.Doc;
        var changeSet = new GraphChangeSet(documentId, baseRevision, commands);
        var preview = doc.Preview(changeSet, cancellationToken);
        var comparison = GraphDiffBuilder.Compare(
            doc.Nodes, doc.Outputs, doc.Result,
            preview.Nodes, preview.Outputs, preview.Result);
        Guid proposalId = Guid.NewGuid();
        var report = new ProposalReport(
            proposalId, documentId, baseRevision,
            preview.Diagnostics.Count == 0,
            comparison.Diff,
            comparison.Geometry.BoundsAfter,
            preview.Diagnostics,
            comparison.Geometry,
            "pending",
            description,
            preview.Error == null ? GraphDocument.Serialize(preview) : null);
        _proposals[proposalId] = new StoredProposal(changeSet, report);
        return report;
    }

    public ProposalReport GetProposal(Guid proposalId)
    {
        var stored = GetStoredProposal(proposalId);
        if (stored.Report.Status == "pending" &&
            _documents.TryGetValue(stored.Report.DocumentId, out var entry) &&
            entry.Doc.Revision != stored.Report.BaseRevision)
        {
            stored.Report = stored.Report with { Status = "stale" };
        }
        return stored.Report;
    }

    /// <summary>Human-approval entry point (not exposed as an autonomous MCP tool).</summary>
    public GraphSnapshot AcceptProposal(Guid proposalId)
    {
        var stored = GetStoredProposal(proposalId);
        if (stored.Report.Status != "pending")
            throw new GraphException($"Предложение уже имеет статус «{stored.Report.Status}».", "invalid_proposal_state");
        if (!_documents.TryGetValue(stored.Report.DocumentId, out var entry))
            throw new GraphException($"Документ «{stored.Report.DocumentId}» не найден.", "missing_document");

        var doc = entry.Doc;
        if (doc.Revision != stored.Report.BaseRevision)
        {
            stored.Report = stored.Report with { Status = "stale" };
            throw new GraphException("Граф уже изменён. Обновите предложение.", "stale_revision");
        }

        if (!stored.Report.Valid)
            throw new GraphException("Сначала исправьте ошибки в предложении.", "invalid_proposal");
        doc.Apply(stored.ChangeSet);
        stored.Report = stored.Report with { Status = "accepted" };
        return new GraphSnapshot(doc.Id, entry.Path, doc.Revision, doc.Nodes, doc.Outputs, doc.Diagnostics);
    }

    public ProposalReport RejectProposal(Guid proposalId)
    {
        var stored = GetStoredProposal(proposalId);
        if (stored.Report.Status != "pending")
            throw new GraphException($"Предложение уже имеет статус «{stored.Report.Status}».", "invalid_proposal_state");
        stored.Report = stored.Report with { Status = "rejected" };
        return stored.Report;
    }

    public GraphComparison CompareGraphs(
        string? beforePath = null,
        string? beforeJson = null,
        string? afterPath = null,
        string? afterJson = null)
    {
        string beforeSource = LoadJsonInput(beforePath, beforeJson);
        string afterSource = LoadJsonInput(afterPath, afterJson);
        var beforeDoc = GraphDocument.Parse(beforeSource);
        var afterDoc = GraphDocument.Parse(afterSource);
        return GraphDiffBuilder.Compare(
            beforeDoc.Nodes, beforeDoc.Outputs, beforeDoc.Result,
            afterDoc.Nodes, afterDoc.Outputs, afterDoc.Result);
    }

    public GeneratedGraphProposal GenerateProposal(string description) =>
        GraphAssistant.GenerateFromDescription(description);

    private StoredProposal GetStoredProposal(Guid proposalId) =>
        _proposals.TryGetValue(proposalId, out var stored)
            ? stored
            : throw new GraphException($"Предложение «{proposalId}» не найдено.", "missing_proposal");

    internal static BoundsDto? ComputeBounds(
        IReadOnlyList<SegmentDto> lines,
        IReadOnlyList<CircleDto> circles,
        IReadOnlyList<ArcDto> arcs,
        IReadOnlyList<PolylineDto> polylines)
    {
        double minX = double.PositiveInfinity, maxX = double.NegativeInfinity;
        double minY = double.PositiveInfinity, maxY = double.NegativeInfinity;
        void Include(double x, double y)
        {
            if (x < minX) minX = x;
            if (x > maxX) maxX = x;
            if (y < minY) minY = y;
            if (y > maxY) maxY = y;
        }
        foreach (var l in lines) { Include(l.Start.X, l.Start.Y); Include(l.End.X, l.End.Y); }
        foreach (var c in circles) { Include(c.Center.X - c.Radius, c.Center.Y - c.Radius); Include(c.Center.X + c.Radius, c.Center.Y + c.Radius); }
        foreach (var a in arcs)
            foreach (var p in GeometryOps.ArcExtents(ToArc(a))) Include(p.X, p.Y);
        foreach (var p in polylines) foreach (var pt in p.Points) Include(pt.X, pt.Y);
        if (double.IsPositiveInfinity(minX)) return null;
        if (!double.IsFinite(maxX - minX) || !double.IsFinite(maxY - minY))
            throw new GraphException("Переполнение при вычислении габаритов.", "overflow");
        return new BoundsDto(minX, minY, maxX, maxY, maxX - minX, maxY - minY);
    }

    public IReadOnlyList<ResourceDescriptor> ListResources()
    {
        var list = new List<ResourceDescriptor>
        {
            new("graph://catalog/nodes", "Каталог узлов",
                "Машиночитаемый каталог доступных типов узлов, портов и ограничений.", "application/json"),
            new("graph://schema/version/1", "Схема графа JSON v1",
                "JSON Schema (Draft 2020-12) для строгого формата графа версии 1.", "application/schema+json")
        };

        if (TryFindTrussExample(out _))
        {
            list.Add(new("graph://examples/truss", "Пример фермы (truss.json)",
                "Демонстрационный параметрический граф треугольной фермы из 10 узлов.", "application/json"));
        }

        foreach (var entry in _documents.OrderBy(kv => kv.Key))
        {
            string id = entry.Key.ToString("D");
            string name = entry.Value.Path != null ? Path.GetFileName(entry.Value.Path) : id;
            list.Add(new($"graph://documents/{id}", $"Документ {name}",
                $"Снимок загруженного графа ({entry.Value.Doc.Nodes.Count} узлов, ревизия {entry.Value.Doc.Revision}).",
                "application/json"));
            list.Add(new($"graph://documents/{id}/diagnostics", $"Диагностика {name}",
                $"Диагностические сообщения для документа {name}.", "application/json"));
        }
        return list.AsReadOnly();
    }

    public IReadOnlyList<ResourceTemplateDescriptor> ListResourceTemplates() =>
        Array.AsReadOnly(new[]
        {
            new ResourceTemplateDescriptor("graph://documents/{id}", "Документ графа",
                "Структура загруженного графа по его GUID.", "application/json"),
            new ResourceTemplateDescriptor("graph://documents/{id}/diagnostics", "Диагностика графа",
                "Список диагностик загруженного графа по его GUID.", "application/json")
        });

    public ResourceContent ReadResource(string uri)
    {
        if (string.IsNullOrWhiteSpace(uri))
            throw new GraphException("Укажите URI ресурса.", "invalid_arguments");

        if (string.Equals(uri, "graph://catalog/nodes", StringComparison.Ordinal))
            return new ResourceContent(uri, "application/json", NodeCatalog.ToJson());

        if (string.Equals(uri, "graph://schema/version/1", StringComparison.Ordinal))
            return new ResourceContent(uri, "application/schema+json", BuildSchemaV1());

        if (string.Equals(uri, "graph://examples/truss", StringComparison.Ordinal))
        {
            if (!TryFindTrussExample(out string? trussPath))
                throw new GraphException("Ресурс не найден: «graph://examples/truss».", "resource_not_found");
            return new ResourceContent(uri, "application/json", ReadUtf8(trussPath!));
        }

        const string docPrefix = "graph://documents/";
        if (uri.StartsWith(docPrefix, StringComparison.Ordinal))
        {
            string rest = uri.Substring(docPrefix.Length);
            bool diagnostics = rest.EndsWith("/diagnostics", StringComparison.Ordinal);
            string idText = diagnostics ? rest.Substring(0, rest.Length - "/diagnostics".Length) : rest;
            if (!Guid.TryParse(idText, out Guid docId) || !_documents.TryGetValue(docId, out var entry))
                throw new GraphException($"Ресурс не найден: «{uri}».", "resource_not_found");

            if (diagnostics)
            {
                string payload = JsonSerializer.Serialize(new
                {
                    documentId = docId,
                    valid = entry.Doc.Diagnostics.Count == 0,
                    diagnostics = entry.Doc.Diagnostics
                }, JsonOptions);
                return new ResourceContent(uri, "application/json", payload);
            }

            var snapshot = new GraphSnapshot(docId, entry.Path, entry.Doc.Revision,
                entry.Doc.Nodes, entry.Doc.Outputs, entry.Doc.Diagnostics);
            return new ResourceContent(uri, "application/json", JsonSerializer.Serialize(snapshot, JsonOptions));
        }

        throw new GraphException($"Ресурс не найден: «{uri}».", "resource_not_found");
    }

    public IReadOnlyList<PromptDescriptor> ListPrompts() =>
        Array.AsReadOnly(new[]
        {
            new PromptDescriptor("explain_graph",
                "Объяснить структуру, зависимости и результирующую геометрию графа.",
                Array.AsReadOnly(new[]
                {
                    new PromptArgumentDescriptor("path", "Путь к файлу .json внутри разрешённого каталога", Required: false)
                })),
            new PromptDescriptor("debug_graph",
                "Найти причину ошибки в графе и предложить конкретное исправление.",
                Array.AsReadOnly(new[]
                {
                    new PromptArgumentDescriptor("path", "Путь к файлу .json внутри разрешённого каталога", Required: false),
                    new PromptArgumentDescriptor("symptom", "Описание наблюдаемой проблемы", Required: false)
                })),
            new PromptDescriptor("create_parametric_graph",
                "Спроектировать параметрический граф JSON v1 по текстовому описанию из доступных узлов.",
                Array.AsReadOnly(new[]
                {
                    new PromptArgumentDescriptor("goal", "Инженерное описание требуемой модели", Required: true)
                }))
        });

    public PromptResult GetPrompt(string name, IReadOnlyDictionary<string, string>? arguments = null)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new GraphException("Укажите имя шаблона запроса.", "invalid_arguments");

        string? Arg(string key) =>
            arguments != null && arguments.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val) ? val : null;

        switch (name)
        {
            case "explain_graph":
            {
                string? path = Arg("path");
                var sb = new StringBuilder();
                sb.AppendLine("Объясни параметрический граф nanoCAD. Перечисли входные параметры, цепочку зависимостей и всю выходную геометрию.");
                if (path != null)
                {
                    string full = ResolveAllowedPath(path);
                    sb.AppendLine().AppendLine($"Файл: {path}").AppendLine("```json").AppendLine(ReadUtf8(full)).AppendLine("```");
                }
                else
                {
                    sb.AppendLine("Используй инструмент graph_get или ресурс graph://examples/truss, чтобы загрузить граф.");
                }
                return new PromptResult("Объяснение параметрического графа",
                    Array.AsReadOnly(new[] { new PromptMessage("user", sb.ToString().TrimEnd()) }));
            }

            case "debug_graph":
            {
                string? path = Arg("path");
                string? symptom = Arg("symptom");
                var sb = new StringBuilder();
                sb.AppendLine("Проанализируй граф nanoCAD, найди корневую причину ошибки (узел, порт, код диагностики) и предложи минимальное исправление.");
                if (symptom != null) sb.AppendLine().AppendLine($"Симптом: {symptom}");
                if (path != null)
                {
                    string full = ResolveAllowedPath(path);
                    string json = ReadUtf8(full);
                    var validation = ValidateGraph(json: json);
                    sb.AppendLine().AppendLine($"Файл: {path}");
                    sb.AppendLine($"Диагностика: {JsonSerializer.Serialize(validation, JsonOptions)}");
                    sb.AppendLine("```json").AppendLine(json).AppendLine("```");
                }
                else
                {
                    sb.AppendLine("Сначала проверь граф инструментом graph_validate.");
                }
                return new PromptResult("Диагностика и исправление графа",
                    Array.AsReadOnly(new[] { new PromptMessage("user", sb.ToString().TrimEnd()) }));
            }

            case "create_parametric_graph":
            {
                string? goal = Arg("goal");
                if (goal == null)
                    throw new GraphException("Требуется непустой аргумент «goal».", "invalid_arguments");
                var sb = new StringBuilder();
                sb.AppendLine($"Спроектируй параметрический граф JSON v1 по запросу «{goal}».");
                sb.AppendLine().AppendLine("Используй типы узлов из каталога. Для каждого узла задай id и type, затем значение value или ссылки inputs по именам портов.");
                foreach (var node in NodeCatalog.All)
                {
                    string fields = LiteralType(node) is string literal
                        ? $"value ({literal})"
                        : ManualNodeSettings.IsManual(node.Type)
                            ? "manual (manualOnly, timeoutMs, ...)"
                            : "inputs (" + string.Join(", ", node.Inputs.Select(p => $"{p.Name} → {p.Type}")) + ")";
                    sb.AppendLine($"- {node.Type} ({node.DisplayName}) → {node.OutputType} | {fields}");
                }
                string outputTypes = string.Join(", ", NodeCatalog.All.Where(n => n.IsOutputCandidate).Select(n => n.Type));
                sb.AppendLine().AppendLine($"Укажи version = 1 и от 1 до {GraphDefinition.MaxNodes} узлов в nodes. В outputs перечисли без повторов id одного или нескольких узлов следующих типов — {outputTypes}.");
                sb.AppendLine("Сверь формат с graph://schema/version/1. Проверь результат через graph_validate и graph_evaluate.");
                return new PromptResult("Создание параметрического графа по описанию",
                    Array.AsReadOnly(new[] { new PromptMessage("user", sb.ToString().TrimEnd()) }));
            }

            default:
                throw new GraphException($"Неизвестный шаблон запроса «{name}».", "unknown_prompt");
        }
    }

    private bool TryFindTrussExample(out string? fullPath)
    {
        foreach (string root in _allowedRoots)
        {
            string candidate = Path.Combine(root, "examples", "truss.json");
            if (File.Exists(candidate))
            {
                fullPath = candidate;
                return true;
            }
        }
        fullPath = null;
        return false;
    }

    private string LoadJsonInput(string? path, string? json)
    {
        bool hasPath = !string.IsNullOrWhiteSpace(path);
        bool hasJson = !string.IsNullOrWhiteSpace(json);
        if (hasPath == hasJson)
            throw new GraphException("Укажите ровно один параметр: path или json.", "invalid_arguments");
        if (hasPath)
            return ReadUtf8(ResolveAllowedPath(path!));
        if (Encoding.UTF8.GetByteCount(json!) > MaxFileBytes)
            throw new GraphException("Содержимое графа больше 1 МиБ.", "file_too_large");
        return json!;
    }

    private static string ReadUtf8(string fullPath)
    {
        using var file = File.OpenRead(fullPath);
        if (file.Length > MaxFileBytes)
            throw new GraphException("Файл графа больше 1 МиБ.", "file_too_large");
        using var reader = new StreamReader(file, new UTF8Encoding(false, true));
        return reader.ReadToEnd();
    }

    private static string NormalizeDirectory(string dir)
    {
        string full = Path.GetFullPath(dir);
        return Path.TrimEndingDirectorySeparator(full);
    }

    private static BimDto? ToBim(BimMetadata? b) =>
        b == null ? null : new BimDto(b.Category, b.Mark, b.Material, b.Level, b.Layer);

    internal static SegmentDto ToDto(Segment s) =>
        new(s.Id, new PointDto(s.Start.X, s.Start.Y), new PointDto(s.End.X, s.End.Y), ToBim(s.Bim));

    private static string Fmt(double value) => value.ToString("G7", CultureInfo.InvariantCulture);

    private static Arc2 ToArc(ArcDto a) =>
        new(a.Id, new Point2(a.Center.X, a.Center.Y), a.Radius, a.StartAngleDeg, a.EndAngleDeg);

    private static string RenderSvg(
        IReadOnlyList<SegmentDto> lines,
        IReadOnlyList<CircleDto> circles,
        IReadOnlyList<ArcDto> arcs,
        IReadOnlyList<PolylineDto> polylines,
        BoundsDto bounds)
    {
        double pad = Math.Max(1, Math.Max(bounds.Width, bounds.Height) * 0.1);
        double vx = bounds.MinX - pad;
        double vy = -(bounds.MaxY + pad);
        double vw = Math.Max(1, bounds.Width + pad * 2);
        double vh = Math.Max(1, bounds.Height + pad * 2);
        if (!double.IsFinite(vx) || !double.IsFinite(vy) || !double.IsFinite(vw) || !double.IsFinite(vh))
            throw new GraphException("Габариты SVG выходят за допустимый диапазон.", "overflow");
        double stroke = Math.Max(vw, vh) * 0.012;

        var sb = new StringBuilder();
        sb.Append(FormattableString.Invariant(
            $"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"{vx:R} {vy:R} {vw:R} {vh:R}\">"));
        foreach (var line in lines)
        {
            sb.Append(FormattableString.Invariant(
                $"<line data-id=\"{line.Id}\" x1=\"{line.Start.X:R}\" y1=\"{-line.Start.Y:R}\" x2=\"{line.End.X:R}\" y2=\"{-line.End.Y:R}\" stroke=\"#59D5AC\" stroke-width=\"{stroke:G5}\" stroke-linecap=\"round\"/>"));
        }
        foreach (var c in circles)
        {
            sb.Append(FormattableString.Invariant(
                $"<circle data-id=\"{c.Id}\" cx=\"{c.Center.X:R}\" cy=\"{-c.Center.Y:R}\" r=\"{c.Radius:R}\" fill=\"none\" stroke=\"#65B8FF\" stroke-width=\"{stroke:G5}\"/>"));
        }
        foreach (var pl in polylines)
        {
            string pts = string.Join(" ", pl.Points.Select(p => FormattableString.Invariant($"{p.X:R},{-p.Y:R}")));
            sb.Append(FormattableString.Invariant(
                $"<{(pl.Closed ? "polygon" : "polyline")} data-id=\"{pl.Id}\" points=\"{pts}\" fill=\"none\" stroke=\"#FFC369\" stroke-width=\"{stroke:G5}\"/>"));
        }
        foreach (var a in arcs)
        {
            if (Math.Abs(a.EndAngleDeg - a.StartAngleDeg) >= 360)
            {
                sb.Append(FormattableString.Invariant(
                    $"<circle data-id=\"{a.Id}\" cx=\"{a.Center.X:R}\" cy=\"{-a.Center.Y:R}\" r=\"{a.Radius:R}\" fill=\"none\" stroke=\"#C19DFF\" stroke-width=\"{stroke:G5}\"/>"));
                continue;
            }
            var arc = ToArc(a);
            var start = GeometryOps.ArcPoint(arc, a.StartAngleDeg);
            var end = GeometryOps.ArcPoint(arc, a.EndAngleDeg);
            int large = Math.Abs(a.EndAngleDeg - a.StartAngleDeg) > 180.0 ? 1 : 0;
            int sweep = a.EndAngleDeg > a.StartAngleDeg ? 0 : 1;
            sb.Append(FormattableString.Invariant(
                $"<path data-id=\"{a.Id}\" d=\"M{start.X:R},{-start.Y:R} A{a.Radius:R},{a.Radius:R} 0 {large} {sweep} {end.X:R},{-end.Y:R}\" fill=\"none\" stroke=\"#C19DFF\" stroke-width=\"{stroke:G5}\"/>"));
        }
        sb.Append("</svg>");
        return sb.ToString();
    }
}
