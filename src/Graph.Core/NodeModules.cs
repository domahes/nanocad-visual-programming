using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Graph.Core;

/// <summary>A trusted, in-process node library. All handlers must be deterministic and side-effect free.</summary>
public interface IGraphNodeModule
{
    string ModuleId { get; }
    Version Version { get; }
    int ContractVersion { get; }
    void RegisterNodes(IGraphNodeRegistry registry);
}

public interface IGraphNodeRegistry
{
    void Register(NodeDescriptor descriptor, Func<NodeExecutionContext, object> execute);
}

public sealed record NodeExecutionContext(
    string Id,
    string Type,
    IReadOnlyDictionary<string, object> Inputs,
    CancellationToken CancellationToken);

internal static class NodeContract
{
    private static bool IsGeometry(string type) =>
        type is "Line" or "Circle" or "Arc" or "Polyline"
            or "Line3D" or "Polyline3D" or "Solid3D" or "BimElement"
            or "GeometryList" or "Geometry";

    private static bool Known(string type) => IsGeometry(type) ||
        type is "Number" or "Boolean" or "String" or "Point" or "Point3"
            or "NumberList" or "PointList" or "Point3List" or "Any" or "List"
            or "Vector3" or "Quaternion" or "Matrix4x4" or "Plane" or "CoordinateSystem" or "Curve3D" or "CurveList" or "Surface3D";

    private static bool Identifier(string? text) => !string.IsNullOrWhiteSpace(text) &&
        text.All(c => char.IsLetterOrDigit(c) || c is '_' or '-' or '.');

    // A module must not be able to change its ports after registration.
    internal static NodeDescriptor Freeze(NodeDescriptor d)
    {
        if (d == null || !Identifier(d.Type) || string.IsNullOrWhiteSpace(d.DisplayName) ||
            string.IsNullOrWhiteSpace(d.Category) || d.Description == null || d.Inputs == null ||
            !Known(d.OutputType) || (d.IsOutputCandidate && !IsGeometry(d.OutputType)) ||
            d.HasBooleanValue || d.HasNumericValue || d.HasStringValue)
            throw new GraphException("Недопустимое описание внешнего узла.", "invalid_node_descriptor");

        var ports = d.Inputs.ToArray();
        if (ports.Any(p => p == null || !GraphDefinition.IsValidId(p.Name) || !Known(p.Type) ||
            string.IsNullOrWhiteSpace(p.DisplayName) || p.Description == null) ||
            ports.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != ports.Length)
            throw new GraphException($"Проверьте входы узла «{d.Type}».", "invalid_node_descriptor");
        return d with
        {
            Inputs = Array.AsReadOnly(ports),
            Constraints = Array.AsReadOnly(d.Constraints.ToArray())
        };
    }

    internal static object Run(NodeDescriptor node, Func<NodeExecutionContext, object> execute, NodeExecutionContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        try
        {
            foreach (var port in node.Inputs)
            {
                if (!context.Inputs.TryGetValue(port.Name, out var value))
                    throw new GraphException($"Нет входа «{context.Id}.{port.Name}».", "missing_input", context.Id, port.Name);
                Check(value, port.Type, context.Id, port.Name);
            }
            if (context.Inputs.Count != node.Inputs.Count)
                throw new GraphException($"Лишний вход узла «{context.Id}».", "unknown_port", context.Id);

            var result = execute(context);
            context.CancellationToken.ThrowIfCancellationRequested();
            Check(result, node.OutputType, context.Id, null);
            return Snapshot(result);
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested) { throw; }
        catch (GraphException) { throw; }
        catch (Exception ex)
        {
            throw new GraphException($"Вычисление узла «{context.Id}» ({node.Type}) завершилось ошибкой {ex.GetType().Name}.",
                "node_execution_failed", context.Id);
        }
    }

    private static bool Finite(Point2 p) => double.IsFinite(p.X) && double.IsFinite(p.Y);
    private static bool Finite3(Point3 p) => double.IsFinite(p.X) && double.IsFinite(p.Y) && double.IsFinite(p.Z);
    private static bool ValidPoints(IReadOnlyList<Point2> points) =>
        points.Count <= GraphEngine.MaxCollectionItems && points.All(Finite);
    private static bool ValidPoints3(IReadOnlyList<Point3> points) =>
        points.Count <= GraphEngine.MaxCollectionItems && points.All(Finite3);

    private static string? Shape(object item) => item switch
    {
        Segment s when Identifier(s.Id) && Finite(s.Start) && Finite(s.End) && s.Start != s.End => "Line",
        Circle2 c when Identifier(c.Id) && Finite(c.Center) && double.IsFinite(c.Radius) && c.Radius > 0 => "Circle",
        Arc2 a when Identifier(a.Id) && Finite(a.Center) && double.IsFinite(a.Radius) && a.Radius > 0 &&
            double.IsFinite(a.EndAngleDeg - a.StartAngleDeg) && a.StartAngleDeg != a.EndAngleDeg => "Arc",
        Polyline2 p when Identifier(p.Id) && p.Points is { Count: >= 2 } && ValidPoints(p.Points) => "Polyline",
        Segment3 s3 when Identifier(s3.Id) && Finite3(s3.Start) && Finite3(s3.End) && s3.Start != s3.End => "Line3D",
        Polyline3 p3 when Identifier(p3.Id) && p3.Points is { Count: >= 2 } && ValidPoints3(p3.Points) => "Polyline3D",
        Box3 b when Identifier(b.Id) && Finite3(b.Origin) && double.IsFinite(b.Width) && b.Width > 0 &&
            double.IsFinite(b.Depth) && b.Depth > 0 && double.IsFinite(b.Height) && b.Height > 0 => "Solid3D",
        Extrusion3 e when Identifier(e.Id) && e.Profile is { Count: >= 3 } && ValidPoints(e.Profile) &&
            double.IsFinite(e.Elevation) && double.IsFinite(e.Height) && e.Height > 0 => "Solid3D",
        _ => null
    };

    private static void Check(object value, string expected, string nodeId, string? port)
    {
        var actual = value switch
        {
            double d when double.IsFinite(d) => "Number",
            bool => "Boolean",
            string => "String",
            Point2 p when Finite(p) => "Point",
            Point3 p3 when Finite3(p3) => "Point3",
            Vector3 v when double.IsFinite(v.X) && double.IsFinite(v.Y) && double.IsFinite(v.Z) => "Vector3",
            Quaternion q when double.IsFinite(q.X) && double.IsFinite(q.Y) && double.IsFinite(q.Z) && double.IsFinite(q.W)
                && (q.X != 0 || q.Y != 0 || q.Z != 0 || q.W != 0) => "Quaternion",
            Matrix4x4 => "Matrix4x4",
            Plane plane when plane.Normal.Length > 0 => "Plane",
            CoordinateSystem cs when cs.XAxis.Length > 0 && cs.YAxis.Length > 0 && cs.ZAxis.Length > 0 => "CoordinateSystem",
            Curve3D => "Curve3D",
            NurbsSurface3D => "Surface3D",
            IReadOnlyList<Curve3D> curves when curves.Count<=GraphEngine.MaxCollectionItems && curves.All(c=>c!=null) => "CurveList",
            IReadOnlyList<double> n when n.Count <= GraphEngine.MaxCollectionItems && n.All(double.IsFinite) => "NumberList",
            IReadOnlyList<Point2> p when ValidPoints(p) => "PointList",
            IReadOnlyList<Point3> p3 when ValidPoints3(p3) => "Point3List",
            IReadOnlyList<object> g when g.Count <= GraphEngine.MaxCollectionItems && g.All(x => Shape(x) != null) => "GeometryList",
            _ => Shape(value)
        };
        if (actual != null && (actual == expected || expected == "Any" ||
            (expected == "Geometry" && IsGeometry(actual)) ||
            (expected == "List" && actual is "NumberList" or "PointList" or "Point3List" or "GeometryList" or "CurveList"))) return;
        string label = port == null ? $"Результат узла «{nodeId}»" : $"Вход «{nodeId}.{port}»";
        throw new GraphException($"{label} должен иметь тип {expected} и допустимые значения.", "type_mismatch", nodeId, port);
    }

    // Never cache user-owned mutable arrays or retain user-defined list implementations.
    private static object Snapshot(object value) => value switch
    {
        Polyline2 p => p with { Points = Array.AsReadOnly(p.Points.ToArray()) },
        Polyline3 p3 => p3 with { Points = Array.AsReadOnly(p3.Points.ToArray()) },
        Extrusion3 e => e with { Profile = Array.AsReadOnly(e.Profile.ToArray()) },
        IReadOnlyList<double> n => Array.AsReadOnly(n.ToArray()),
        IReadOnlyList<Curve3D> curves => Array.AsReadOnly(curves.ToArray()),
        IReadOnlyList<Point2> p => Array.AsReadOnly(p.ToArray()),
        IReadOnlyList<Point3> p3 => Array.AsReadOnly(p3.ToArray()),
        IReadOnlyList<object> g => Array.AsReadOnly(g.Select(Snapshot).ToArray()),
        _ => value
    };
}
