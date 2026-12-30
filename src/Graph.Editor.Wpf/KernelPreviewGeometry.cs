using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Graph.Core;

namespace Graph.Editor.Wpf;

// Native computation is opt-in. The editor never replaces a failed native
// operation with a Basic mesh or an AABB. The caller may explicitly select Basic.
internal static class KernelPreviewGeometry
{
    public static async Task<(PreviewScene Scene, IReadOnlyList<string> Diagnostics)> BuildAsync(
        GraphResult? result, IGeometryKernel kernel, CancellationToken ct)
    {
        var diagnostics = new List<string>();
        var bodies = new List<PreviewBody>();
        if (result == null) return (new PreviewScene(bodies, 0, 0), diagnostics);
        var nodeIds = new HashSet<string>(result.Nodes.Select(n => n.Id), StringComparer.Ordinal);
        int triangles = 0, skipped = 0;
        int unsupported = result.Lines.Count + result.Circles.Count + result.Arcs.Count + result.Polylines.Count +
            result.Lines3D.Count + result.Polylines3D.Count + result.Arcs3D.Count + result.Splines.Count +
            result.Texts.Count + result.Dimensions.Count + result.Hatches.Count + result.Blocks.Count;
        foreach (var (id, geometry) in Solids(result))
        {
            ct.ThrowIfCancellationRequested();
            if (triangles >= PreviewMeshBuilder.MaxTriangles) { skipped++; continue; }
            try
            {
                var settings = new GeometrySettings(MaxTriangles: Math.Min(100_000, PreviewMeshBuilder.MaxTriangles - triangles));
                var value = await kernel.EvaluateAsync(GeometryRecipe.FromGeometry(geometry), new GeometryQuery(IncludeMesh: true),
                    settings, ct).ConfigureAwait(false);
                if (value.Mesh is not { } mesh)
                {
                    diagnostics.Add(id + ": ядро не вернуло сетку");
                    unsupported++;
                    continue;
                }
                if (mesh.TriangleCount > settings.MaxTriangles)
                { skipped++; continue; }
                var converted = PreviewMeshBuilder.FromMesh(mesh,ct);
                string fidelity = value.Fidelity switch
                {
                    GeometryFidelity.ExactBRep => value.Kernel.KernelId + " / B-Rep",
                    GeometryFidelity.Analytic => value.Kernel.KernelId + " / аналитический",
                    _ => value.Kernel.KernelId + " / приближённый профиль"
                };
                bodies.Add(new(id, PreviewVisibility.Owner(id, nodeIds), fidelity, converted));
                triangles += converted.Count;
            }
            catch (GeometryKernelException ex)
            { diagnostics.Add(id + ": " + ex.Code + " — " + ex.Message); unsupported++; }
        }
        foreach (var item in result.GeometryMeshes)
        {
            ct.ThrowIfCancellationRequested();
            if (item.Mesh.TriangleCount > PreviewMeshBuilder.MaxTriangles-triangles) { skipped++; continue; }
            var converted=PreviewMeshBuilder.FromMesh(item.Mesh,ct);
            bodies.Add(new PreviewBody(item.Id,PreviewVisibility.Owner(item.Id,nodeIds),"Mesh / дискретная сетка",converted));
            triangles+=converted.Count;
        }
        return (new PreviewScene(bodies.AsReadOnly(), unsupported, skipped), diagnostics.AsReadOnly());
    }

    internal static IEnumerable<(string Id, object Geometry)> Solids(GraphResult result)
    {
        foreach (var box in result.Boxes3D) yield return (box.Id, box);
        foreach (var extrusion in result.Extrusions3D) yield return (extrusion.Id, extrusion);
        foreach (var solid in result.Solids3D) yield return (solid.Id, solid);
        foreach (var recipe in result.GeometryRecipes) yield return (recipe.Id, recipe.Recipe);
    }
}
