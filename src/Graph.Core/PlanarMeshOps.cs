using System;
using System.Collections.Generic;
using System.Linq;

namespace Graph.Core;

/// <summary>Bounded deterministic 2D computational geometry. Double precision predicates
/// reject degenerate input rather than claiming exact symbolic topology.</summary>
public static class PlanarMeshOps
{
    private readonly record struct Triangle(int A,int B,int C);
    public static GeometryMesh Delaunay(IReadOnlyList<Point2> input)
    {
        var original=Prepare(input,1024);
        var (center,span)=Frame(original);
        var points=original.Select(p=>Normalize(p,center,span)).ToList();
        int n=points.Count;
        points.Add(new Point2(-16,-8));points.Add(new Point2(16,-8));points.Add(new Point2(0,16));
        var triangles=new List<Triangle>{new(n,n+1,n+2)};
        for(int i=0;i<n;i++)
        {
            var bad=triangles.Where(t=>InCircle(points[t.A],points[t.B],points[t.C],points[i])>=-1e-14).ToArray();
            if(bad.Length==0)throw Error("Delaunay numerical degeneracy.");
            var boundary=new Dictionary<(int,int),int>();
            foreach(var t in bad){Add(t.A,t.B);Add(t.B,t.C);Add(t.C,t.A);}
            var remove=bad.ToHashSet();triangles.RemoveAll(remove.Contains);
            foreach(var edge in boundary.Where(x=>x.Value==1).Select(x=>x.Key).OrderBy(e=>e.Item1).ThenBy(e=>e.Item2))
            {
                double orientation=Orient(points[edge.Item1],points[edge.Item2],points[i]);
                if(Math.Abs(orientation)<=1e-14)continue;
                triangles.Add(orientation>0?new Triangle(edge.Item1,edge.Item2,i):new Triangle(edge.Item2,edge.Item1,i));
            }
            void Add(int a,int b){var key=(Math.Min(a,b),Math.Max(a,b));boundary.TryGetValue(key,out int count);boundary[key]=count+1;}
        }
        var indices=triangles.Where(t=>t.A<n&&t.B<n&&t.C<n).OrderBy(t=>t.A).ThenBy(t=>t.B).ThenBy(t=>t.C)
            .SelectMany(t=>new[]{(uint)t.A,(uint)t.B,(uint)t.C}).ToArray();
        if(indices.Length==0)throw Error("Delaunay requires non-collinear sites.");
        if(indices.Distinct().Count()!=n)throw Error("Delaunay lost a site due to numerical degeneracy.");
        return MeshGeometryOps.FromVertices(original.Select(p=>new Point3(p.X,p.Y,0)).ToArray(),indices);
    }

    /// <summary>Voronoi cells clipped to an explicit rectangle. Cells are returned sorted by site coordinates;
    /// sites with no cell inside the clip rectangle are omitted.</summary>
    public static IReadOnlyList<Polyline2> Voronoi(IReadOnlyList<Point2> input,Point2 minimum,Point2 maximum,string id="voronoi")
    {
        var original=Prepare(input,256,minCount:1);
        if(!Finite(minimum)||!Finite(maximum)||minimum.X>=maximum.X||minimum.Y>=maximum.Y)
            throw Error("Voronoi clipping rectangle is invalid.");
        var (center,span)=Frame(original.Concat(new[]{minimum,maximum}).ToArray());
        var sites=original.Select(p=>Normalize(p,center,span)).ToArray();
        var min=Normalize(minimum,center,span);var max=Normalize(maximum,center,span);
        var result=new List<Polyline2>();
        for(int i=0;i<sites.Length;i++)
        {
            var polygon=new List<Point2>{min,new(max.X,min.Y),max,new(min.X,max.Y)};
            for(int j=0;j<sites.Length&&polygon.Count>=3;j++)
            {
                if(i==j)continue;
                var a=sites[i];var b=sites[j];double nx=b.X-a.X,ny=b.Y-a.Y;
                double offset=(b.X*b.X+b.Y*b.Y-a.X*a.X-a.Y*a.Y)/2;
                polygon=Clip(polygon,nx,ny,offset);
            }
            if(polygon.Count>=3&&GeometryOps.PolygonArea(polygon)>1e-14)
                result.Add(new Polyline2($"{id}_{i}",Array.AsReadOnly(polygon.Select(p=>new Point2(p.X*span+center.X,p.Y*span+center.Y)).ToArray()),true));
        }
        return result.AsReadOnly();
    }
    private static List<Point2> Clip(List<Point2> polygon,double nx,double ny,double offset)
    {
        var result=new List<Point2>();if(polygon.Count==0)return result;
        Point2 prev=polygon[^1];double dp=D(prev);
        foreach(var next in polygon)
        {
            double dn=D(next);bool a=dp<=0,b=dn<=0;
            if(a!=b)
            {
                double t=dp/(dp-dn);t=Math.Max(0,Math.Min(1,t));
                Add(new Point2(prev.X+(next.X-prev.X)*t,prev.Y+(next.Y-prev.Y)*t));
            }
            if(b)Add(next);
            prev=next;dp=dn;
        }
        if(result.Count>1&&GeometryOps.Distance(result[0],result[^1])<1e-14)result.RemoveAt(result.Count-1);
        return result;
        double D(Point2 p)=>p.X*nx+p.Y*ny-offset;
        void Add(Point2 p){if(result.Count==0||GeometryOps.Distance(result[^1],p)>=1e-14)result.Add(p);}
    }
    private static Point2[] Prepare(IReadOnlyList<Point2> input,int max,int minCount=3)
    {
        if(input.Count<minCount||input.Count>max||input.Any(p=>!Finite(p)))throw Error("Planar site count or coordinates are invalid.");
        var points=input.Distinct().OrderBy(p=>p.X).ThenBy(p=>p.Y).ToArray();
        if(points.Length<minCount)throw Error("Not enough distinct planar sites.");
        return points;
    }
    private static (Point2,double) Frame(IReadOnlyList<Point2> points)
    {
        double xmin=points.Min(p=>p.X),xmax=points.Max(p=>p.X),ymin=points.Min(p=>p.Y),ymax=points.Max(p=>p.Y);
        double span=Math.Max(xmax-xmin,ymax-ymin);
        if(!double.IsFinite(span)||span<=0)throw Error("Planar coordinates are degenerate or exceed range.");
        return(new Point2(xmin+(xmax-xmin)/2,ymin+(ymax-ymin)/2),span);
    }
    private static Point2 Normalize(Point2 p,Point2 center,double span)=>new((p.X-center.X)/span,(p.Y-center.Y)/span);
    private static double Orient(Point2 a,Point2 b,Point2 c)=>(b.X-a.X)*(c.Y-a.Y)-(b.Y-a.Y)*(c.X-a.X);
    private static double InCircle(Point2 a,Point2 b,Point2 c,Point2 p)
    {
        double ax=a.X-p.X,ay=a.Y-p.Y,bx=b.X-p.X,by=b.Y-p.Y,cx=c.X-p.X,cy=c.Y-p.Y;
        return (ax*ax+ay*ay)*(bx*cy-by*cx)-(bx*bx+by*by)*(ax*cy-ay*cx)+(cx*cx+cy*cy)*(ax*by-ay*bx);
    }
    private static bool Finite(Point2 p)=>double.IsFinite(p.X)&&double.IsFinite(p.Y);
    private static GeometryKernelException Error(string msg)=>new("invalid_planar_geometry",msg);
}
