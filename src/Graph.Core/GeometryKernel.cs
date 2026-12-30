using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Graph.Core;

/// <summary>Stable recipe values: no native handles, filesystem paths, or runtime sessions in a graph/cache.</summary>
public enum GeometryOperation
{
    Box, Cylinder, Sphere, Union, Subtract, Intersect, PolygonPrism, PolygonLoft, PolygonSweep,
    Cone, Torus, CircleLoft, CircleSweep, FilletAll, ChamferAll
}

public enum GeometryFidelity { ExactBRep, Analytic, Approximate }
public enum GeometryExchangeFormat { Step, Stl, Obj, Glb, Brep, Iges }

public sealed class GeometryKernelException : Exception
{
    public string Code { get; }
    public GeometryKernelException(string code, string message) : base(message) => Code = code;
}

public sealed class GeometryRecipe
{
    public GeometryOperation Operation { get; }
    public IReadOnlyList<double> Parameters { get; }
    public IReadOnlyList<GeometryRecipe> Operands { get; }
    public GeometryFidelity SourceFidelity { get; }

    public GeometryRecipe(GeometryOperation operation, IReadOnlyList<double>? parameters = null,
        IReadOnlyList<GeometryRecipe>? operands = null, GeometryFidelity sourceFidelity = GeometryFidelity.Analytic)
    {
        if (!Enum.IsDefined(typeof(GeometryOperation), operation) || !Enum.IsDefined(typeof(GeometryFidelity), sourceFidelity))
            throw new GeometryKernelException("invalid_recipe", "Unknown geometry operation or fidelity.");
        if (parameters is { Count: > 32768 } || operands is { Count: > 2 })
            throw new GeometryKernelException("geometry_budget_exceeded", "Recipe exceeds the argument budget.");
        Operation = operation;
        Parameters = Array.AsReadOnly((parameters ?? Array.Empty<double>()).ToArray());
        Operands = Array.AsReadOnly((operands ?? Array.Empty<GeometryRecipe>()).ToArray());
        if (Parameters.Any(p => !double.IsFinite(p)) || Operands.Any(o => o is null))
            throw new GeometryKernelException("invalid_recipe", "Recipe coordinates must be finite and operands non-null.");
        SourceFidelity = sourceFidelity == GeometryFidelity.Approximate ||
            Operands.Any(o => o.SourceFidelity == GeometryFidelity.Approximate)
            ? GeometryFidelity.Approximate : sourceFidelity;
        ValidateShape();
    }

    private void ValidateShape()
    {
        bool binary = Operation is GeometryOperation.Union or GeometryOperation.Subtract or GeometryOperation.Intersect;
        bool unary = Operation is GeometryOperation.FilletAll or GeometryOperation.ChamferAll;
        if (Operands.Count != (binary ? 2 : unary ? 1 : 0))
            throw new GeometryKernelException("invalid_recipe", "Wrong geometry operand count.");
        bool ok = Operation switch
        {
            GeometryOperation.Box => Parameters.Count == 6 && Positive(3, 4, 5),
            GeometryOperation.Cylinder or GeometryOperation.Torus => Parameters.Count == 5 && Positive(3, 4),
            GeometryOperation.Cone => Parameters.Count == 6 && Parameters[3] >= 0 && Parameters[4] >= 0 &&
                (Parameters[3] > 0 || Parameters[4] > 0) && Positive(5),
            GeometryOperation.Sphere => Parameters.Count == 4 && Positive(3),
            GeometryOperation.Union or GeometryOperation.Subtract or GeometryOperation.Intersect => Parameters.Count == 0,
            GeometryOperation.PolygonPrism => Parameters.Count >= 9 && CountAt(0, 3, out int n) && Parameters.Count == 3+2*n && Positive(2),
            GeometryOperation.PolygonLoft => Parameters.Count >= 16 && CountAt(0, 3, out int a) &&
                CountAt(1, 3, out int b) && Parameters.Count == 4+2*a+2*b && Parameters[2] != Parameters[3],
            GeometryOperation.CircleLoft => Parameters.Count == 8 && Positive(3,7) && Parameters[2] != Parameters[6],
            GeometryOperation.CircleSweep => Parameters.Count >= 10 && Positive(2) && CountAt(3,2,out int cp) && Parameters.Count == 4+3*cp,
            GeometryOperation.FilletAll or GeometryOperation.ChamferAll => Parameters.Count == 1 && Positive(0),
            GeometryOperation.PolygonSweep => Parameters.Count >= 14 && CountAt(0, 3, out int p) &&
                CountAt(1, 2, out int s) && Parameters.Count == 2+2*p+3*s,
            _ => false
        };
        if (!ok) throw new GeometryKernelException("invalid_recipe", "Wrong recipe dimensions, coordinates or argument count.");
    }

    private bool Positive(params int[] indices) => indices.All(i => Parameters[i] > 0);
    private bool CountAt(int index, int minimum, out int count)
    {
        double x = Parameters[index];
        count = x >= minimum && x <= 4096 && x == Math.Truncate(x) ? (int)x : 0;
        return count != 0;
    }

    public void CheckBudget(int maxOperations)
    {
        int operations = 0;
        var agenda = new Stack<(GeometryRecipe Recipe, int Depth)>();
        agenda.Push((this, 0));
        while (agenda.Count != 0)
        {
            var (recipe, depth) = agenda.Pop();
            if (++operations > maxOperations || depth > 48)
                throw new GeometryKernelException("geometry_budget_exceeded", "Recipe exceeds the operation/depth budget.");
            foreach (var child in recipe.Operands) agenda.Push((child, depth+1));
        }
    }

    public override string ToString()=> $"Recipe({Operation}; {SourceFidelity}; pending kernel)";

    public static GeometryRecipe Box(Point3 origin, double width, double depth, double height) =>
        new(GeometryOperation.Box, new[] { origin.X, origin.Y, origin.Z, width, depth, height });
    public static GeometryRecipe Cylinder(Point3 origin, double radius, double height) =>
        new(GeometryOperation.Cylinder, new[] { origin.X, origin.Y, origin.Z, radius, height });
    public static GeometryRecipe Sphere(Point3 center, double radius) =>
        new(GeometryOperation.Sphere, new[] { center.X, center.Y, center.Z, radius });
    public static GeometryRecipe Boolean(GeometryOperation operation, GeometryRecipe left, GeometryRecipe right) =>
        new(operation, operands: new[] { left, right });
    public static GeometryRecipe Cone(Point3 origin, double radius1, double radius2, double height) =>
        new(GeometryOperation.Cone, new[] { origin.X, origin.Y, origin.Z, radius1, radius2, height });
    public static GeometryRecipe Torus(Point3 center, double majorRadius, double minorRadius) =>
        new(GeometryOperation.Torus, new[] { center.X, center.Y, center.Z, majorRadius, minorRadius });
    public static GeometryRecipe CircleLoft(Point3 a,double radiusA,Point3 b,double radiusB) =>
        new(GeometryOperation.CircleLoft,new[]{a.X,a.Y,a.Z,radiusA,b.X,b.Y,b.Z,radiusB});
    public static GeometryRecipe CircleSweep(Point2 localCenter,double radius,IReadOnlyList<Point3> spine) =>
        new(GeometryOperation.CircleSweep,new[]{localCenter.X,localCenter.Y,radius,(double)spine.Count}
            .Concat(spine.SelectMany(p=>new[]{p.X,p.Y,p.Z})).ToArray());
    public static GeometryRecipe Fillet(GeometryRecipe source,double radius) =>
        new(GeometryOperation.FilletAll,new[]{radius},new[]{source});
    public static GeometryRecipe Chamfer(GeometryRecipe source,double distance) =>
        new(GeometryOperation.ChamferAll,new[]{distance},new[]{source});
    public static GeometryRecipe PolygonPrism(IReadOnlyList<Point2> polygon, double z, double height,
        GeometryFidelity sourceFidelity = GeometryFidelity.Analytic) =>
        new(GeometryOperation.PolygonPrism, new[] { (double)polygon.Count, z, height }
            .Concat(polygon.SelectMany(p => new[] { p.X, p.Y })).ToArray(), sourceFidelity: sourceFidelity);
    public static GeometryRecipe PolygonLoft(IReadOnlyList<Point2> a, double za, IReadOnlyList<Point2> b, double zb,
        GeometryFidelity sourceFidelity = GeometryFidelity.Analytic) =>
        new(GeometryOperation.PolygonLoft, new[] { (double)a.Count, b.Count, za, zb }
            .Concat(a.SelectMany(p => new[] { p.X,p.Y })).Concat(b.SelectMany(p => new[] { p.X,p.Y })).ToArray(),
            sourceFidelity: sourceFidelity);
    public static GeometryRecipe PolygonSweep(IReadOnlyList<Point2> profile, IReadOnlyList<Point3> spine,
        GeometryFidelity sourceFidelity = GeometryFidelity.Analytic) =>
        new(GeometryOperation.PolygonSweep, new[] { (double)profile.Count, spine.Count }
            .Concat(profile.SelectMany(p => new[] { p.X,p.Y })).Concat(spine.SelectMany(p => new[] { p.X,p.Y,p.Z })).ToArray(),
            sourceFidelity: sourceFidelity);

    /// <summary>Translate legacy graph outputs. v1-v2 sampled profiles lack original curve identity.
    /// Those recipes are explicitly approximate even when represented by a valid native B-Rep.</summary>
    public static GeometryRecipe FromGeometry(object geometry)
    {
        int count=0;
        return Convert(geometry, 0);
        GeometryRecipe Convert(object value, int depth)
        {
            if (++count > 4096 || depth > 48)
                throw new GeometryKernelException("geometry_budget_exceeded", "Legacy recipe is too large.");
            return value switch
            {
                GeometryRecipe recipe => recipe,
                Box3 b => Box(b.Origin,b.Width,b.Depth,b.Height),
                Extrusion3 e => PolygonPrism(e.Profile,e.Elevation,e.Height,GeometryFidelity.Approximate),
                SolidOp3 s when s.Operation is SolidOpKind.Union or SolidOpKind.Subtract or SolidOpKind.Intersect
                    && s.Operands.Count == 2 => Boolean(s.Operation switch {
                        SolidOpKind.Union => GeometryOperation.Union,
                        SolidOpKind.Subtract => GeometryOperation.Subtract,
                        _ => GeometryOperation.Intersect }, Convert(s.Operands[0],depth+1),Convert(s.Operands[1],depth+1)),
                SolidOp3 s when s.Operation == SolidOpKind.Loft && s.ProfileA is not null && s.ProfileB is not null =>
                    PolygonLoft(s.ProfileA,s.ElevationA,s.ProfileB,s.ElevationB,GeometryFidelity.Approximate),
                SolidOp3 s when s.Operation == SolidOpKind.Sweep && s.ProfileA is not null && s.Spine is not null =>
                    PolygonSweep(CenterProfile(s.ProfileA),s.Spine,GeometryFidelity.Approximate),
                _ => throw new GeometryKernelException("unsupported_geometry", "No lossless geometry recipe for this value.")
            };
        }
    }

    private static IReadOnlyList<Point2> CenterProfile(IReadOnlyList<Point2> points)
    {
        double x=(points.Min(p=>p.X)+points.Max(p=>p.X))/2, y=(points.Min(p=>p.Y)+points.Max(p=>p.Y))/2;
        return points.Select(p=>new Point2(p.X-x,p.Y-y)).ToArray();
    }
}

public sealed record GeometrySettings(double MillimetersPerUnit = 1, double LinearTolerance = 1e-6,
    double AngularTolerance = 1e-9, double LinearDeflection = 0.1, double AngularDeflection = 0.2,
    int MaxOperations = 1024, int MaxTriangles = 100000, int TimeoutMilliseconds = 30000,
    int MaxNativeMemoryMb = 512)
{
    public void Validate()
    {
        if (MillimetersPerUnit is not (1 or 10 or 1000) ||
            !double.IsFinite(LinearTolerance) || LinearTolerance <= 0 || LinearTolerance > 1 ||
            !double.IsFinite(AngularTolerance) || AngularTolerance <= 0 || AngularTolerance >= Math.PI ||
            !double.IsFinite(LinearDeflection) || LinearDeflection <= 0 ||
            !double.IsFinite(AngularDeflection) || AngularDeflection <= 0 || AngularDeflection >= Math.PI ||
            MaxOperations is < 1 or > 4096 || MaxTriangles is < 1 or > 1000000 ||
            TimeoutMilliseconds is < 100 or > 300000 || MaxNativeMemoryMb is < 32 or > 4096)
            throw new GeometryKernelException("invalid_geometry_settings", "Geometry unit, tolerance or resource budget is invalid.");
    }
}

public sealed record GeometryQuery(bool IncludeMesh = false, GeometryExchangeFormat? ExportFormat = null);
public sealed record GeometryKernelFingerprint(string KernelId, string KernelVersion,
    double MillimetersPerUnit, double LinearTolerance, double AngularTolerance);
public sealed record GeometryMass(double Volume, double SurfaceArea, Point3 Centroid);
public sealed record GeometryBounds(Point3 Minimum,Point3 Maximum);
/// <summary>Centroidal inertia tensor assuming unit density, scene length^5.</summary>
public sealed record GeometryInertia(double Ixx,double Iyy,double Izz,double Ixy,double Ixz,double Iyz);
public sealed record GeometryComparisonResult(GeometryKernelFingerprint Kernel,GeometryFidelity Fidelity,
    double IntersectionVolume,double Distance);

/// <summary>Snapshot of immutable tessellation. Positions/normals use xyz triplets.</summary>
public sealed class GeometryMesh
{
    public IReadOnlyList<float> Positions { get; }
    public IReadOnlyList<float> Normals { get; }
    public IReadOnlyList<uint> Indices { get; }
    public int TriangleCount => Indices.Count / 3;
    public override string ToString()=> $"Mesh({TriangleCount} triangles; tessellated)";
    public GeometryMesh(IReadOnlyList<float> positions, IReadOnlyList<float> normals, IReadOnlyList<uint> indices)
    {
        if (positions is null || normals is null || indices is null || positions.Count != normals.Count ||
            positions.Count == 0 || positions.Count % 3 != 0 ||
            indices.Count == 0 || indices.Count % 3 != 0 || indices.Count > 3000000 ||
            positions.Count > 9000000 || positions.Any(v => !float.IsFinite(v)) ||
            normals.Any(v => !float.IsFinite(v)) || indices.Any(v => v >= positions.Count/3))
            throw new GeometryKernelException("invalid_mesh", "Invalid or over-budget mesh buffers.");
        Positions = Array.AsReadOnly(positions.ToArray());
        Normals = Array.AsReadOnly(normals.ToArray());
        Indices = Array.AsReadOnly(indices.ToArray());
    }
}

public sealed class GeometryArtifact
{
    public GeometryExchangeFormat Format { get; }
    public GeometryFidelity Fidelity { get; }
    public IReadOnlyList<byte> Bytes { get; }
    public GeometryArtifact(GeometryExchangeFormat format, GeometryFidelity fidelity, IReadOnlyList<byte> bytes)
    {
        if (!Enum.IsDefined(typeof(GeometryExchangeFormat),format) || !Enum.IsDefined(typeof(GeometryFidelity),fidelity)
            || bytes is null || bytes.Count == 0 || bytes.Count > 32*1024*1024)
            throw new GeometryKernelException("invalid_artifact", "Invalid or over-budget geometry artifact.");
        Format=format; Fidelity=fidelity; Bytes=Array.AsReadOnly(bytes.ToArray());
    }
}

public sealed record GeometryResult(GeometryKernelFingerprint Kernel, GeometryFidelity Fidelity,
    GeometryMass Mass, GeometryMesh? Mesh = null, GeometryArtifact? Artifact = null,
    GeometryBounds? Bounds = null, bool? IsValid = null, GeometryInertia? Inertia = null);

/// <summary>Geometry computation contract. No caller-controlled file paths cross this API.
/// An exported artifact is bytes; authorization and durable writes belong to the application.</summary>
public interface IGeometryKernel : IDisposable
{
    string KernelId { get; }
    string KernelVersion { get; }
    Task<GeometryResult> EvaluateAsync(GeometryRecipe recipe, GeometryQuery query, GeometrySettings settings,
        CancellationToken cancellationToken = default);
    Task<GeometryResult> ImportAsync(GeometryArtifact artifact, GeometryQuery query, GeometrySettings settings,
        CancellationToken cancellationToken = default) =>
        throw new GeometryKernelException("unsupported_format", "This kernel does not support importing geometry.");
    Task<GeometryComparisonResult> CompareAsync(GeometryRecipe left,GeometryRecipe right,GeometrySettings settings,
        CancellationToken cancellationToken=default) =>
        throw new GeometryKernelException("kernel_capability_unavailable","This kernel does not implement exact solid comparisons.");
}

public sealed class GeometryKernelRegistry
{
    private readonly Dictionary<string,Func<IGeometryKernel>> _factories = new(StringComparer.Ordinal);
    public void Register(string id, Func<IGeometryKernel> factory)
    {
        if (string.IsNullOrWhiteSpace(id) || factory is null || !_factories.TryAdd(id,factory))
            throw new GeometryKernelException("invalid_kernel_registration","Invalid or duplicate geometry kernel.");
    }
    public IGeometryKernel Create(string id) => _factories.TryGetValue(id, out var factory)
        ? factory() : throw new GeometryKernelException("kernel_unavailable","Requested geometry kernel is not installed.");
}
