using System;
using System.Collections.Generic;
using System.Linq;

namespace Graph.Core;

public sealed record MeshTopology(int VertexCount,int TriangleCount,int BoundaryEdges,int NonManifoldEdges,
    int InconsistentEdges,int DegenerateFaces,int DuplicateFaces)
{
    public bool IsWatertight => TriangleCount>0&&BoundaryEdges==0&&NonManifoldEdges==0&&
        InconsistentEdges==0&&DegenerateFaces==0&&DuplicateFaces==0;
}

/// <summary>Managed polygon mesh operations. Results are tessellated, not exact B-Rep surfaces.</summary>
public static class MeshGeometryOps
{
    private const int MaxVertices=3000000,MaxTriangles=1000000;
    public static GeometryMesh FromVertices(IReadOnlyList<Point3> points,IReadOnlyList<uint> indices)
    {
        if(points.Count<3||points.Count>MaxVertices||indices.Count==0||indices.Count%3!=0||indices.Count/3>MaxTriangles||
            points.Any(p=>!Finite(p))||indices.Any(i=>i>=points.Count))
            throw Error("Invalid or over-budget mesh vertices/indices.");
        // Quantize positions first: ensure the actual rendered float mesh remains valid.
        var pos=points.Select(p=>new Point3(Float(p.X),Float(p.Y),Float(p.Z))).ToArray();
        var sum=new Point3[pos.Length];var fallback=new Point3[pos.Length];
        for(int i=0;i<indices.Count;i+=3)
        {
            int a=(int)indices[i],b=(int)indices[i+1],c=(int)indices[i+2];
            var cross=Cross(Sub(pos[b],pos[a]),Sub(pos[c],pos[a]));
            if(a==b||b==c||a==c||!Finite(cross)||Length(cross)==0)throw Error("Mesh has a zero-area triangle.");
            foreach(int v in new[]{a,b,c}){sum[v]=Add(sum[v],cross);fallback[v]=cross;}
        }
        var normals=new float[pos.Length*3];var positions=new float[pos.Length*3];
        for(int i=0;i<pos.Length;i++)
        {
            positions[3*i]=(float)pos[i].X;positions[3*i+1]=(float)pos[i].Y;positions[3*i+2]=(float)pos[i].Z;
            var n=sum[i];double len=Length(n);
            if(!Finite(n)||len==0){n=fallback[i];len=Length(n);}
            if(len>0&&double.IsFinite(len)){normals[3*i]=(float)(n.X/len);normals[3*i+1]=(float)(n.Y/len);normals[3*i+2]=(float)(n.Z/len);}
        }
        return new GeometryMesh(positions,normals,indices);
    }

    public static IReadOnlyList<Point3> Vertices(GeometryMesh mesh)
    {
        var p=new Point3[mesh.Positions.Count/3];
        for(int i=0;i<p.Length;i++)p[i]=new(mesh.Positions[i*3],mesh.Positions[i*3+1],mesh.Positions[i*3+2]);
        return Array.AsReadOnly(p);
    }

    public static MeshTopology CheckTopology(GeometryMesh mesh,double weldTolerance=0)
    {
        var (points,remap)=Weld(Vertices(mesh),weldTolerance);
        var edges=new Dictionary<(int,int),(int Count,int Direction)>();
        var faces=new HashSet<(int,int,int)>();
        int degenerate=0,duplicates=0;
        for(int i=0;i<mesh.Indices.Count;i+=3)
        {
            int a=remap[(int)mesh.Indices[i]],b=remap[(int)mesh.Indices[i+1]],c=remap[(int)mesh.Indices[i+2]];
            if(a==b||b==c||a==c||Length(Cross(Sub(points[b],points[a]),Sub(points[c],points[a])))==0){degenerate++;continue;}
            var sorted=new[]{a,b,c};Array.Sort(sorted);
            if(!faces.Add((sorted[0],sorted[1],sorted[2])))duplicates++;
            AddEdge(a,b);AddEdge(b,c);AddEdge(c,a);
        }
        return new MeshTopology(points.Count,mesh.TriangleCount,edges.Count(x=>x.Value.Count==1),
            edges.Count(x=>x.Value.Count>2),edges.Count(x=>x.Value.Count==2&&x.Value.Direction!=0),degenerate,duplicates);
        void AddEdge(int a,int b)
        {
            var key=(Math.Min(a,b),Math.Max(a,b));edges.TryGetValue(key,out var current);
            edges[key]=(current.Count+1,current.Direction+(a<b?1:-1));
        }
    }

    /// <summary>Algebraic volume of a closed consistently oriented mesh; not proof of a simple/non-self-intersecting solid.
    /// Cavity shells must be oriented inward. Units are scene length cubed.</summary>
    public static double SignedVolume(GeometryMesh mesh,double weldTolerance=0)
    {
        if(!CheckTopology(mesh,weldTolerance).IsWatertight)
            throw new GeometryKernelException("mesh_not_watertight","Volume requires a closed consistently oriented mesh.");
        var (points,remap)=Weld(Vertices(mesh),weldTolerance);
        var origin=points[0];double sum=0,compensation=0;
        for(int i=0;i<mesh.Indices.Count;i+=3)
        {
            var a=Sub(points[remap[(int)mesh.Indices[i]]],origin);
            var b=Sub(points[remap[(int)mesh.Indices[i+1]]],origin);
            var c=Sub(points[remap[(int)mesh.Indices[i+2]]],origin);
            double value=Dot(a,Cross(b,c))/6;
            double corrected=value-compensation,next=sum+corrected;compensation=(next-sum)-corrected;sum=next;
        }
        if(!double.IsFinite(sum))throw Error("Mesh volume overflow.");return sum;
    }

    public static GeometryMesh Smooth(GeometryMesh mesh,int iterations,double factor)
    {
        if(iterations<1||iterations>50||!double.IsFinite(factor)||factor<=0||factor>1||
            (long)iterations*mesh.Positions.Count/3>5000000)
            throw new GeometryKernelException("geometry_budget_exceeded","Smoothing budget or factor is invalid.");
        var points=Vertices(mesh).ToArray();
        var neighbors=new HashSet<int>[points.Length];for(int i=0;i<neighbors.Length;i++)neighbors[i]=new();
        var edges=new Dictionary<(int,int),int>();
        for(int i=0;i<mesh.Indices.Count;i+=3)
        {
            int a=(int)mesh.Indices[i],b=(int)mesh.Indices[i+1],c=(int)mesh.Indices[i+2];
            AddEdge(a,b);AddEdge(b,c);AddEdge(c,a);
        }
        var fixedVertices=new bool[points.Length];
        foreach(var e in edges)if(e.Value!=2){fixedVertices[e.Key.Item1]=true;fixedVertices[e.Key.Item2]=true;}
        for(int it=0;it<iterations;it++)
        {
            var next=new Point3[points.Length];
            for(int v=0;v<points.Length;v++)
            {
                if(fixedVertices[v]||neighbors[v].Count==0){next[v]=points[v];continue;}
                var mean=new Point3();
                // Deterministic neighbor order is essential in graph recomputation.
                foreach(int n in neighbors[v].OrderBy(x=>x))mean=Add(mean,Scale(points[n],1.0/neighbors[v].Count));
                next[v]=Add(Scale(points[v],1-factor),Scale(mean,factor));
            }
            points=next;
        }
        return FromVertices(points,mesh.Indices);
        void AddEdge(int a,int b)
        {
            neighbors[a].Add(b);neighbors[b].Add(a);var key=(Math.Min(a,b),Math.Max(a,b));edges.TryGetValue(key,out int n);edges[key]=n+1;
        }
    }

    /// <summary>Deterministic grid-cluster simplification. May alter topology; callers recheck topology.</summary>
    public static GeometryMesh Decimate(GeometryMesh mesh,double cellSize)
    {
        if(!double.IsFinite(cellSize)||cellSize<=0)throw Error("Decimation cell size must be positive.");
        var points=Vertices(mesh);
        var clusters=new Dictionary<(long,long,long),int>();var means=new List<Point3>();var counts=new List<int>();
        var remap=new int[points.Count];
        for(int i=0;i<points.Count;i++)
        {
            var key=Cell(points[i],cellSize);
            if(!clusters.TryGetValue(key,out int id))
            {id=means.Count;clusters.Add(key,id);means.Add(points[i]);counts.Add(1);}
            else
            {
                int n=++counts[id];means[id]=Add(Scale(means[id],(n-1.0)/n),Scale(points[i],1.0/n));
            }
            remap[i]=id;
        }
        var faces=new HashSet<(int,int,int)>();var indices=new List<uint>();
        for(int i=0;i<mesh.Indices.Count;i+=3)
        {
            int a=remap[(int)mesh.Indices[i]],b=remap[(int)mesh.Indices[i+1]],c=remap[(int)mesh.Indices[i+2]];
            if(a==b||b==c||a==c||Length(Cross(Sub(means[b],means[a]),Sub(means[c],means[a])))==0)continue;
            var sorted=new[]{a,b,c};Array.Sort(sorted);
            if(faces.Add((sorted[0],sorted[1],sorted[2])))indices.AddRange(new[]{(uint)a,(uint)b,(uint)c});
        }
        if(indices.Count==0)throw Error("Decimation removed every triangle.");
        return FromVertices(means,indices);
    }

    private static (IReadOnlyList<Point3>,int[]) Weld(IReadOnlyList<Point3> vertices,double tolerance)
    {
        if(!double.IsFinite(tolerance)||tolerance<0)throw Error("Invalid weld tolerance.");
        var unique=new List<Point3>();var remap=new int[vertices.Count];
        if(tolerance==0)
        {
            var map=new Dictionary<Point3,int>();
            for(int i=0;i<vertices.Count;i++)
            {
                if(!map.TryGetValue(vertices[i],out int id)){id=unique.Count;unique.Add(vertices[i]);map.Add(vertices[i],id);}
                remap[i]=id;
            }
            return(unique,remap);
        }
        var buckets=new Dictionary<(long,long,long),List<int>>();
        for(int i=0;i<vertices.Count;i++)
        {
            var p=vertices[i];var key=Cell(p,tolerance);int found=-1;
            for(int dx=-1;dx<=1;dx++)for(int dy=-1;dy<=1;dy++)for(int dz=-1;dz<=1;dz++)
            {
                if(!buckets.TryGetValue((key.Item1+dx,key.Item2+dy,key.Item3+dz),out var candidates))continue;
                foreach(var id in candidates)
                    if((found<0||id<found)&&Length(Sub(unique[id],p))<=tolerance)found=id;
            }
            if(found<0)
            {
                found=unique.Count;unique.Add(p);
                if(!buckets.TryGetValue(key,out var bucket)){bucket=new();buckets.Add(key,bucket);}
                bucket.Add(found);
            }
            remap[i]=found;
        }
        return(unique,remap);
    }

    private static (long,long,long) Cell(Point3 p,double size)=>(Quantize(p.X,size),Quantize(p.Y,size),Quantize(p.Z,size));
    // Local helper uses explicit size to avoid integer overflow in neighbor scans.
    private static long Quantize(double value,double size)
    {
        double q=Math.Floor(value/size);
        if(!double.IsFinite(q)||q<=long.MinValue+4096.0||q>=long.MaxValue-4096.0)
            throw Error("Mesh grid coordinates exceed supported range.");
        return (long)q;
    }
    private static Point3 Add(Point3 a,Point3 b)=>new(a.X+b.X,a.Y+b.Y,a.Z+b.Z);
    private static Point3 Sub(Point3 a,Point3 b)=>new(a.X-b.X,a.Y-b.Y,a.Z-b.Z);
    private static Point3 Scale(Point3 a,double s)=>new(a.X*s,a.Y*s,a.Z*s);
    private static Point3 Cross(Point3 a,Point3 b)=>new(a.Y*b.Z-a.Z*b.Y,a.Z*b.X-a.X*b.Z,a.X*b.Y-a.Y*b.X);
    private static double Dot(Point3 a,Point3 b)=>a.X*b.X+a.Y*b.Y+a.Z*b.Z;
    private static double Length(Point3 p)=>GeometryOps.Distance3(default,p);
    private static bool Finite(Point3 p)=>double.IsFinite(p.X)&&double.IsFinite(p.Y)&&double.IsFinite(p.Z);
    private static float Float(double value){float f=(float)value;if(!float.IsFinite(f))throw Error("Mesh vertex exceeds float range.");return f;}
    private static GeometryKernelException Error(string msg)=>new("invalid_mesh",msg);
}
