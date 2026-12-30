using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Graph.Core;

namespace Graph.Editor.Wpf;

// A view-only snapshot. Never use preview mesh volume, clipped faces, or a
// tessellation as an authoritative CAD body. The graph result remains unchanged.
internal sealed record PreviewTriangle(Point3 A, Point3 B, Point3 C, int FaceIndex);
internal sealed record PreviewBody(string Id, string? NodeId, string Fidelity, IReadOnlyList<PreviewTriangle> Triangles);
internal sealed record PreviewScene(IReadOnlyList<PreviewBody> Bodies, int Unsupported, int LimitSkipped)
{
    public int TriangleCount => Bodies.Sum(b => b.Triangles.Count);
}
internal readonly record struct PreviewClip(Point3 Normal, double Offset)
{
    public double SignedDistance(Point3 p) =>
        Normal.X * p.X + Normal.Y * p.Y + Normal.Z * p.Z - Offset;
}

internal static class PreviewVisibility
{
    // Node ids may contain underscores. Exact matches win over prefixes.
    public static string? Owner(string geometryId, IReadOnlySet<string> nodeIds)
    {
        if (nodeIds.Contains(geometryId)) return geometryId;
        if (geometryId.Length == 0) return null;
        int end = geometryId.Length;
        while ((end = geometryId.LastIndexOf('_', end - 1)) > 0)
        {
            string prefix = geometryId[..end];
            if (nodeIds.Contains(prefix)) return prefix;
        }
        return null;
    }

    public static GraphResult? Visible(GraphResult? result, IReadOnlySet<string>? hidden)
    {
        if (result == null || hidden == null || hidden.Count == 0) return result;
        var ids = new HashSet<string>(result.Nodes.Select(n=>n.Id), StringComparer.Ordinal);
        var outputIds = new HashSet<string>(result.Outputs,StringComparer.Ordinal);
        // Graph outputs are flattened in order. A GeometryList can contribute
        // existing objects with ids owned by other nodes. Suppress only this
        // output's multiplicity, not a separate visible output of the same value.
        var omitted = new Dictionary<object,int>(ReferenceEqualityComparer.Instance);
        if (outputIds.Count > 0)
        {
            foreach (var node in result.Nodes.Where(n=>outputIds.Contains(n.Id)&&hidden.Contains(n.Id)))
            {
                if (node.Value == null) continue;
                try
                {
                    foreach (var item in GeometryOps.FlattenGeometry(node.Value,node.Id))
                        omitted[item]=omitted.GetValueOrDefault(item)+1;
                }
                catch (GraphException) { /* Native recipe/mesh outputs use their explicit output id below. */ }
            }
        }
        bool KeepLegacy(object value,string geometryId)
        {
            if(outputIds.Count==0) return Owner(geometryId,ids) is not string owner || !hidden.Contains(owner);
            if(!omitted.TryGetValue(value,out int count)||count==0)return true;
            if(count==1)omitted.Remove(value);else omitted[value]=count-1;
            return false;
        }
        bool KeepRecipe(string geometryId) =>
            Owner(geometryId,outputIds.Count>0?outputIds:ids) is not string owner || !hidden.Contains(owner);
        return result with
        {
            Lines = result.Lines.Where(x => KeepLegacy(x,x.Id)).ToArray(),
            Circles = result.Circles.Where(x => KeepLegacy(x,x.Id)).ToArray(),
            Arcs = result.Arcs.Where(x => KeepLegacy(x,x.Id)).ToArray(),
            Polylines = result.Polylines.Where(x => KeepLegacy(x,x.Id)).ToArray(),
            Lines3D = result.Lines3D.Where(x => KeepLegacy(x,x.Id)).ToArray(),
            Polylines3D = result.Polylines3D.Where(x => KeepLegacy(x,x.Id)).ToArray(),
            Boxes3D = result.Boxes3D.Where(x => KeepLegacy(x,x.Id)).ToArray(),
            Extrusions3D = result.Extrusions3D.Where(x => KeepLegacy(x,x.Id)).ToArray(),
            Splines = result.Splines.Where(x => KeepLegacy(x,x.Id)).ToArray(),
            Arcs3D = result.Arcs3D.Where(x => KeepLegacy(x,x.Id)).ToArray(),
            Solids3D = result.Solids3D.Where(x => KeepLegacy(x,x.Id)).ToArray(),
            Texts = result.Texts.Where(x => KeepLegacy(x,x.Id)).ToArray(),
            Dimensions = result.Dimensions.Where(x => KeepLegacy(x,x.Id)).ToArray(),
            Hatches = result.Hatches.Where(x => KeepLegacy(x,x.Id)).ToArray(),
            Blocks = result.Blocks.Where(x => KeepLegacy(x,x.Id)).ToArray(),
            GeometryRecipes = result.GeometryRecipes.Where(x => KeepRecipe(x.Id)).ToArray(),
            GeometryMeshes = result.GeometryMeshes.Where(x => KeepRecipe(x.Id)).ToArray()
        };
    }
}

internal static class PreviewMeshBuilder
{
    public const int MaxTriangles = 250_000;
    private const int MaxProfilePoints = 1024;
    private const double Epsilon = 1e-12;

    public static PreviewScene Build(GraphResult? result, CancellationToken cancellationToken = default)
    {
        var bodies = new List<PreviewBody>();
        if (result == null) return new(bodies, 0, 0);
        var nodeIds = new HashSet<string>(result.Nodes.Select(n => n.Id), StringComparer.Ordinal);
        int skipped = 0, count = 0;
        int unsupported = result.GeometryRecipes.Count + result.Solids3D.Count + result.Lines3D.Count + result.Polylines3D.Count + result.Arcs3D.Count +
            result.Lines.Count + result.Circles.Count + result.Arcs.Count + result.Polylines.Count + result.Splines.Count +
            result.Texts.Count + result.Dimensions.Count + result.Hatches.Count + result.Blocks.Count;
        foreach (var box in result.Boxes3D)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (count + 12 > MaxTriangles) { skipped++; continue; }
            var mesh = Box(box);
            if (mesh.Count == 0) { unsupported++; continue; }
            Add(box.Id, "Basic / аналитический Box", mesh);
        }
        foreach (var e in result.Extrusions3D)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (e.Profile.Count > MaxProfilePoints || count + (long)e.Profile.Count * 4 > MaxTriangles)
            { skipped++; continue; }
            var mesh = Extrude(e, cancellationToken);
            if (mesh.Count == 0) { unsupported++; continue; }
            Add(e.Id, "Basic / дискретный контур", mesh);
        }
        foreach (var item in result.GeometryMeshes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (item.Mesh.TriangleCount > MaxTriangles-count) { skipped++; continue; }
            Add(item.Id,"Mesh / дискретная сетка",FromMesh(item.Mesh,cancellationToken));
        }
        return new(bodies.AsReadOnly(), unsupported, skipped);

        void Add(string id, string fidelity, IReadOnlyList<PreviewTriangle> triangles)
        {
            bodies.Add(new(id, PreviewVisibility.Owner(id, nodeIds), fidelity, triangles));
            count += triangles.Count;
        }
    }

    internal static IReadOnlyList<PreviewTriangle> FromMesh(GeometryMesh mesh, CancellationToken ct)
    {
        if (mesh.TriangleCount > MaxTriangles) throw new GeometryKernelException("geometry_budget_exceeded", "Сетка превышает лимит предпросмотра.");
        var triangles = new List<PreviewTriangle>(mesh.TriangleCount);
        Point3 P(uint i)
        {
            int offset = checked((int)i * 3);
            return new(mesh.Positions[offset],mesh.Positions[offset+1],mesh.Positions[offset+2]);
        }
        for (int i=0;i<mesh.Indices.Count;i+=3)
        {
            ct.ThrowIfCancellationRequested();
            triangles.Add(new(P(mesh.Indices[i]),P(mesh.Indices[i+1]),P(mesh.Indices[i+2]),i/3));
        }
        return triangles.AsReadOnly();
    }

    private static bool Finite(Point3 p) => double.IsFinite(p.X) && double.IsFinite(p.Y) && double.IsFinite(p.Z);
    private static IReadOnlyList<PreviewTriangle> Box(Box3 box)
    {
        double x = box.Origin.X, y = box.Origin.Y, z = box.Origin.Z;
        double a = x + box.Width, b = y + box.Depth, c = z + box.Height;
        if (!(a > x && b > y && c > z) || !Finite(box.Origin) || !Finite(new(a,b,c)))
            return Array.Empty<PreviewTriangle>();
        Point3[] p = { new(x,y,z), new(a,y,z), new(a,b,z), new(x,b,z),
                       new(x,y,c), new(a,y,c), new(a,b,c), new(x,b,c) };
        // Outward winding: bottom, top, -Y, +X, +Y, -X.
        int[][] quads = { new[]{0,3,2,1},new[]{4,5,6,7},new[]{0,1,5,4},
                          new[]{1,2,6,5},new[]{2,3,7,6},new[]{3,0,4,7} };
        var triangles = new List<PreviewTriangle>(12);
        for (int face = 0; face < quads.Length; face++)
        {
            int[] q = quads[face];
            triangles.Add(new(p[q[0]], p[q[1]], p[q[2]], face));
            triangles.Add(new(p[q[0]], p[q[2]], p[q[3]], face));
        }
        return triangles.AsReadOnly();
    }

    private static IReadOnlyList<PreviewTriangle> Extrude(Extrusion3 extrusion, CancellationToken ct)
    {
        if (!(extrusion.Height > 0) || !double.IsFinite(extrusion.Elevation + extrusion.Height))
            return Array.Empty<PreviewTriangle>();
        if (extrusion.Profile.Count < 3) return Array.Empty<PreviewTriangle>();
        var polygon = extrusion.Profile.ToList();
        if (polygon[0] == polygon[^1]) polygon.RemoveAt(polygon.Count - 1);
        if (polygon.Count < 3 || polygon.Any(p => !double.IsFinite(p.X) || !double.IsFinite(p.Y)))
            return Array.Empty<PreviewTriangle>();
        // Normalize predicate coordinates to a unit-sized local frame. This avoids
        // fixed-unit tolerances and catastrophic cancellation at large offsets.
        double minX = polygon.Min(p => p.X), maxX = polygon.Max(p => p.X);
        double minY = polygon.Min(p => p.Y), maxY = polygon.Max(p => p.Y);
        double scale = Math.Max(maxX - minX, maxY - minY);
        if (!(scale > 0) || !double.IsFinite(scale)) return Array.Empty<PreviewTriangle>();
        var unit = polygon.Select(p => new Point2((p.X-minX)/scale,(p.Y-minY)/scale)).ToList();
        // Drop duplicate consecutive vertices and collinear intermediate vertices.
        for (int i = unit.Count - 1; i >= 0 && unit.Count >= 3; i--)
        {
            int next = (i + 1) % unit.Count;
            if (Math.Abs(unit[i].X-unit[next].X) <= Epsilon && Math.Abs(unit[i].Y-unit[next].Y) <= Epsilon)
            { unit.RemoveAt(i); polygon.RemoveAt(i); }
        }
        bool changed = true;
        while (changed && unit.Count > 3)
        {
            changed = false;
            for (int i = 0; i < unit.Count; i++)
            {
                int prev = (i + unit.Count - 1) % unit.Count, next = (i + 1) % unit.Count;
                if (Math.Abs(Cross(unit[prev], unit[i], unit[next])) <= Epsilon &&
                    Within(unit[i], unit[prev], unit[next]))
                { unit.RemoveAt(i); polygon.RemoveAt(i); changed = true; break; }
            }
        }
        int n = unit.Count;
        if (n < 3) return Array.Empty<PreviewTriangle>();
        // A self-intersecting profile is not a valid polygon. Reject instead of
        // silently filling the convex hull or an AABB.
        for (int i=0;i<n;i++)
        {
            ct.ThrowIfCancellationRequested();
            for (int j=i+1;j<n;j++)
            {
                int inext=(i+1)%n,jnext=(j+1)%n;
                if (inext==j || jnext==i) continue;
                if (Intersect(unit[i],unit[inext],unit[j],unit[jnext])) return Array.Empty<PreviewTriangle>();
            }
        }
        double area=0;
        for(int i=0;i<n;i++) area+=unit[i].X*unit[(i+1)%n].Y-unit[i].Y*unit[(i+1)%n].X;
        if (Math.Abs(area)<=Epsilon) return Array.Empty<PreviewTriangle>();
        if(area<0) { unit.Reverse(); polygon.Reverse(); }
        var remaining = Enumerable.Range(0,n).ToList();
        var cap = new List<(int,int,int)>(n-2);
        while(remaining.Count>3)
        {
            ct.ThrowIfCancellationRequested();
            bool found=false;
            for(int i=0;i<remaining.Count;i++)
            {
                int a=remaining[(i+remaining.Count-1)%remaining.Count],b=remaining[i],c=remaining[(i+1)%remaining.Count];
                if(Cross(unit[a],unit[b],unit[c])<=Epsilon) continue;
                if(remaining.Any(p=>p!=a && p!=b && p!=c && Inside(unit[p],unit[a],unit[b],unit[c]))) continue;
                cap.Add((a,b,c));remaining.RemoveAt(i);found=true;break;
            }
            if(!found) return Array.Empty<PreviewTriangle>();
        }
        cap.Add((remaining[0],remaining[1],remaining[2]));
        Point3 P(int i,bool top)=>new(polygon[i].X,polygon[i].Y,extrusion.Elevation+(top?extrusion.Height:0));
        var triangles=new List<PreviewTriangle>(4*n-4);
        foreach(var (a,b,c) in cap)
        {
            triangles.Add(new(P(c,false),P(b,false),P(a,false),0));
            triangles.Add(new(P(a,true),P(b,true),P(c,true),1));
        }
        for(int i=0;i<n;i++)
        {
            int j=(i+1)%n;
            triangles.Add(new(P(i,false),P(j,false),P(j,true),i+2));
            triangles.Add(new(P(i,false),P(j,true),P(i,true),i+2));
        }
        return triangles.AsReadOnly();
    }

    private static double Cross(Point2 a,Point2 b,Point2 c)=>(b.X-a.X)*(c.Y-a.Y)-(b.Y-a.Y)*(c.X-a.X);
    private static bool Within(Point2 p,Point2 a,Point2 b)=>p.X>=Math.Min(a.X,b.X)-Epsilon && p.X<=Math.Max(a.X,b.X)+Epsilon &&
        p.Y>=Math.Min(a.Y,b.Y)-Epsilon && p.Y<=Math.Max(a.Y,b.Y)+Epsilon;
    private static bool Inside(Point2 p,Point2 a,Point2 b,Point2 c)=>
        Cross(a,b,p)>=-Epsilon && Cross(b,c,p)>=-Epsilon && Cross(c,a,p)>=-Epsilon;
    private static bool Intersect(Point2 a,Point2 b,Point2 c,Point2 d)
    {
        double u=Cross(a,b,c),v=Cross(a,b,d),w=Cross(c,d,a),t=Cross(c,d,b);
        if ((u>Epsilon && v< -Epsilon || u< -Epsilon && v>Epsilon) &&
            (w>Epsilon && t< -Epsilon || w< -Epsilon && t>Epsilon))return true;
        return Math.Abs(u)<=Epsilon && Within(c,a,b)||Math.Abs(v)<=Epsilon && Within(d,a,b)||
               Math.Abs(w)<=Epsilon && Within(a,c,d)||Math.Abs(t)<=Epsilon && Within(b,c,d);
    }

    // Preview section only: cut triangles along a plane, do not fabricate a cap
    // or return a modified CAD solid. Preserve the source face id for picking.
    public static PreviewScene Section(PreviewScene scene, PreviewClip? section, CancellationToken ct=default)
    {
        if(section is not { } plane) return scene;
        var result=new List<PreviewBody>();
        int count=0, skipped=scene.LimitSkipped;
        foreach(var body in scene.Bodies)
        {
            ct.ThrowIfCancellationRequested();
            var tris=new List<PreviewTriangle>();
            bool limit=false;
            foreach(var tri in body.Triangles)
            {
                ct.ThrowIfCancellationRequested();
                var input=new[]{tri.A,tri.B,tri.C};
                var poly=new List<Point3>(4);
                for(int i=0;i<3;i++)
                {
                    var a=input[i];var b=input[(i+1)%3];
                    double da=plane.SignedDistance(a),db=plane.SignedDistance(b);
                    if(da<=0) poly.Add(a);
                    if(da<0 && db>0 || da>0 && db<0)
                    {
                        double k=da/(da-db);
                        poly.Add(new(a.X+(b.X-a.X)*k,a.Y+(b.Y-a.Y)*k,a.Z+(b.Z-a.Z)*k));
                    }
                }
                for(int j=1;j+1<poly.Count;j++)
                {
                    if(count+tris.Count>=MaxTriangles){limit=true;break;}
                    tris.Add(new(poly[0],poly[j],poly[j+1],tri.FaceIndex));
                }
                if(limit) break;
            }
            if(limit){skipped++;continue;}
            if(tris.Count>0){result.Add(body with {Triangles=tris.AsReadOnly()});count+=tris.Count;}
        }
        return new(result.AsReadOnly(), scene.Unsupported, skipped);
    }
}
