using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using Graph.Core;
using Graph.Editing;

namespace Graph.Mcp.Server;

/// <summary>Bounded, portable wireframe raster preview. It is not the future B-Rep renderer.
/// Estimated solid operations are represented by orange bounds, curves by sampled polylines.
/// No WPF/System.Drawing/native libraries, file writes, or user-provided dimensions.</summary>
internal static class McpPngPreview
{
    private const int Size = 512;
    private const int MaxEdges = 100000;
    private readonly record struct P(double X, double Y);
    private readonly record struct Edge(P A, P B, bool Approximate);

    public static byte[] Render(EvaluationReport eval, CancellationToken ct)
    {
        var edges = new List<Edge>();
        bool use3d = eval.Lines3D.Count + eval.Polylines3D.Count + eval.Boxes3D.Count +
            eval.Extrusions3D.Count + eval.Arcs3D.Count + eval.Solids3D.Count > 0;
        P Project(double x, double y, double z = 0) => use3d
            ? new P((x - y) * .7071067811865476, (x + y) * .408248290463863 + z * .816496580927726)
            : new P(x, y);
        void Line(P a, P b, bool approximate = false)
        {
            if ((edges.Count & 255) == 0) ct.ThrowIfCancellationRequested();
            if (edges.Count >= MaxEdges) throw new GraphException("Превышен лимит каркасного предпросмотра.", "preview_limit");
            if (!double.IsFinite(a.X) || !double.IsFinite(a.Y) || !double.IsFinite(b.X) || !double.IsFinite(b.Y))
                throw new GraphException("Переполнение каркасной проекции.", "overflow");
            edges.Add(new Edge(a, b, approximate));
        }
        void Path(IReadOnlyList<P> points, bool closed = false, bool approx = false)
        {
            for (int i = 1; i < points.Count; ++i) Line(points[i - 1], points[i], approx);
            if (closed && points.Count > 1) Line(points[^1], points[0], approx);
        }
        void Extrude(IReadOnlyList<PointDto> pts, double z1, double z2, bool approx = false)
        {
            var lower = pts.Select(p => Project(p.X, p.Y, z1)).ToArray();
            var upper = pts.Select(p => Project(p.X, p.Y, z2)).ToArray();
            Path(lower, true, approx);
            Path(upper, true, approx);
            for (int i = 0; i < lower.Length; ++i) Line(lower[i], upper[i], approx);
        }
        void Box(double x, double y, double z, double w, double d, double h, bool approx = false)
        {
            Extrude(new[] { new PointDto(x, y), new PointDto(x+w, y), new PointDto(x+w, y+d), new PointDto(x, y+d) }, z, z+h, approx);
        }
        void Arc(double cx, double cy, double r, double start, double end)
        {
            double sweep = end - start;
            if (sweep < 0) sweep = (sweep % 360 + 360) % 360;
            if (sweep == 0) sweep = 360;
            sweep = Math.Min(360, sweep);
            Path(Enumerable.Range(0, 65).Select(i =>
            {
                double a = (start + sweep * i / 64) * Math.PI / 180;
                return Project(cx + r * Math.Cos(a), cy + r * Math.Sin(a));
            }).ToArray());
        }
        foreach (var l in eval.Lines) Line(Project(l.Start.X, l.Start.Y), Project(l.End.X, l.End.Y));
        foreach (var c in eval.Circles) Arc(c.Center.X, c.Center.Y, c.Radius, 0, 360);
        foreach (var a in eval.Arcs) Arc(a.Center.X, a.Center.Y, a.Radius, a.StartAngleDeg, a.EndAngleDeg);
        foreach (var p in eval.Polylines) Path(p.Points.Select(p => Project(p.X,p.Y)).ToArray(),p.Closed);
        foreach (var l in eval.Lines3D) Line(Project(l.Start.X,l.Start.Y,l.Start.Z),Project(l.End.X,l.End.Y,l.End.Z));
        foreach (var p in eval.Polylines3D) Path(p.Points.Select(p => Project(p.X,p.Y,p.Z)).ToArray(),p.Closed);
        foreach (var b in eval.Boxes3D) Box(b.Origin.X,b.Origin.Y,b.Origin.Z,b.Width,b.Depth,b.Height);
        foreach (var e in eval.Extrusions3D) Extrude(e.Profile,e.Elevation,e.Elevation+e.Height);
        foreach (var s in eval.Splines) Path(s.SamplePoints().Select(p=>Project(p.X,p.Y)).ToArray(),s.Closed,true);
        foreach (var a in eval.Arcs3D) Path(a.SamplePoints(48).Select(p=>Project(p.X,p.Y,p.Z)).ToArray(),false,true);
        foreach (var s in eval.Solids3D) Box(s.BoundsMin.X,s.BoundsMin.Y,s.BoundsMin.Z,
            s.BoundsMax.X-s.BoundsMin.X,s.BoundsMax.Y-s.BoundsMin.Y,s.BoundsMax.Z-s.BoundsMin.Z,true);
        foreach (var h in eval.Hatches) Path(h.Boundary.Select(p=>Project(p.X,p.Y)).ToArray(),true,true);
        foreach (var d in eval.Dimensions) Line(Project(d.Start.X,d.Start.Y),Project(d.End.X,d.End.Y),true);
        // Annotation anchors are markers rather than invented glyphs or rendered block contents.
        foreach (var t in eval.Texts) { var p=Project(t.Position.X,t.Position.Y); Line(p,p,true); }
        foreach (var b in eval.Blocks) { var p=Project(b.Position.X,b.Position.Y); Line(p,p,true); }

        byte[] raw = new byte[Size * (1 + Size * 3)];
        for (int y = 0; y < Size; y++)
            raw.AsSpan(y * (1 + Size * 3) + 1, Size*3).Fill(250);
        if (edges.Count > 0)
        {
            double minX=edges.Min(e=>Math.Min(e.A.X,e.B.X)),maxX=edges.Max(e=>Math.Max(e.A.X,e.B.X));
            double minY=edges.Min(e=>Math.Min(e.A.Y,e.B.Y)),maxY=edges.Max(e=>Math.Max(e.A.Y,e.B.Y));
            double extent=Math.Max(maxX-minX,maxY-minY);
            if (!double.IsFinite(extent)) throw new GraphException("Переполнение габаритов предпросмотра.", "overflow");
            double scale=(Size-32)/Math.Max(extent,1e-9);
            (int X,int Y) Pixel(P p) => ((int)Math.Round(16+(p.X-minX)*scale+(Size-32-(maxX-minX)*scale)/2),
                (int)Math.Round(Size-1-16-(p.Y-minY)*scale-(Size-32-(maxY-minY)*scale)/2));
            foreach (var e in edges)
            {
                ct.ThrowIfCancellationRequested();
                var a=Pixel(e.A); var b=Pixel(e.B);
                int dx=Math.Abs(b.X-a.X), sx=a.X<b.X?1:-1, dy=-Math.Abs(b.Y-a.Y), sy=a.Y<b.Y?1:-1, err=dx+dy;
                int x=a.X,y=a.Y;
                while (true)
                {
                    if ((uint)x<Size && (uint)y<Size)
                    {
                        int index=y*(1+Size*3)+1+x*3;
                        raw[index]=(byte)(e.Approximate?209:35);
                        raw[index+1]=(byte)(e.Approximate?105:76);
                        raw[index+2]=(byte)(e.Approximate?32:120);
                    }
                    if (x==b.X && y==b.Y) break;
                    int twice=2*err;
                    if (twice>=dy){err+=dy;x+=sx;}
                    if (twice<=dx){err+=dx;y+=sy;}
                }
            }
        }
        ct.ThrowIfCancellationRequested();
        return Encode(raw);
    }

    private readonly record struct P3(double X, double Y, double Depth);
    private static P3 ProjectMeshVertex(GeometryMesh mesh, uint index)
    {
        int i = checked((int)index * 3);
        double x=mesh.Positions[i], y=mesh.Positions[i+1], z=mesh.Positions[i+2];
        return new P3((x-y)*.7071067811865476, (x+y)*.408248290463863+z*.816496580927726,
            (-x-y+z)*.577350269189626);
    }

    /// <summary>Real shaded raster from triangle tessellation, with an orthographic
    /// isometric camera, z-buffer, two-sided Lambert lighting and fixed resource caps.</summary>
    public static byte[] RenderMeshes(IReadOnlyList<GeometryMesh> meshes, CancellationToken ct)
    {
        if (meshes.Count == 0 || meshes.Count > 16 || meshes.Sum(m => (long)m.TriangleCount) > 50000)
            throw new GraphException("Нативный предпросмотр превышает лимит сеток.", "preview_limit");
        double minX=double.PositiveInfinity,minY=double.PositiveInfinity,maxX=double.NegativeInfinity,maxY=double.NegativeInfinity;
        foreach (var mesh in meshes)
            foreach (uint index in mesh.Indices)
            {
                var p=ProjectMeshVertex(mesh,index);
                minX=Math.Min(minX,p.X);minY=Math.Min(minY,p.Y);
                maxX=Math.Max(maxX,p.X);maxY=Math.Max(maxY,p.Y);
            }
        ct.ThrowIfCancellationRequested();
        double extent=Math.Max(maxX-minX,maxY-minY);
        if (!double.IsFinite(extent) || extent < 1e-15)
            throw new GraphException("Нативная проекция вырождена.", "preview_limit");
        double scale=(Size-32)/extent;
        P3 Pixel(P3 p) => new(16+(p.X-minX)*scale+(Size-32-(maxX-minX)*scale)/2,
            Size-1-16-(p.Y-minY)*scale-(Size-32-(maxY-minY)*scale)/2,p.Depth);
        static double Cross(P3 a,P3 b,double x,double y)=>(b.X-a.X)*(y-a.Y)-(b.Y-a.Y)*(x-a.X);

        byte[] raw=new byte[Size*(1+Size*3)];
        for(int y=0;y<Size;y++)raw.AsSpan(y*(1+Size*3)+1,Size*3).Fill(246);
        double[] depth=new double[Size*Size];
        Array.Fill(depth,double.NegativeInfinity);
        long pixelBudget=50000000;
        foreach(var mesh in meshes)
        {
            for(int i=0;i<mesh.Indices.Count;i+=3)
            {
                if ((i&255)==0)ct.ThrowIfCancellationRequested();
                uint ia=mesh.Indices[i],ib=mesh.Indices[i+1],ic=mesh.Indices[i+2];
                var a=Pixel(ProjectMeshVertex(mesh,ia));var b=Pixel(ProjectMeshVertex(mesh,ib));var c=Pixel(ProjectMeshVertex(mesh,ic));
                double area=Cross(a,b,c.X,c.Y);
                if (Math.Abs(area)<1e-8) continue;
                int x0=Math.Clamp((int)Math.Floor(Math.Min(a.X,Math.Min(b.X,c.X))),0,Size-1);
                int x1=Math.Clamp((int)Math.Ceiling(Math.Max(a.X,Math.Max(b.X,c.X))),0,Size-1);
                int y0=Math.Clamp((int)Math.Floor(Math.Min(a.Y,Math.Min(b.Y,c.Y))),0,Size-1);
                int y1=Math.Clamp((int)Math.Ceiling(Math.Max(a.Y,Math.Max(b.Y,c.Y))),0,Size-1);
                pixelBudget -= (long)(x1-x0+1)*(y1-y0+1);
                if(pixelBudget<0) throw new GraphException("Нативный растровый предпросмотр превышает вычислительный лимит.", "preview_limit");
                int p=checked((int)ia*3),q=checked((int)ib*3),r=checked((int)ic*3);
                double ux=(double)mesh.Positions[q]-mesh.Positions[p],uy=(double)mesh.Positions[q+1]-mesh.Positions[p+1],uz=(double)mesh.Positions[q+2]-mesh.Positions[p+2];
                double vx=(double)mesh.Positions[r]-mesh.Positions[p],vy=(double)mesh.Positions[r+1]-mesh.Positions[p+1],vz=(double)mesh.Positions[r+2]-mesh.Positions[p+2];
                double nx=uy*vz-uz*vy,ny=uz*vx-ux*vz,nz=ux*vy-uy*vx;
                double len=Math.Sqrt(nx*nx+ny*ny+nz*nz);
                double lighting=len>0&&double.IsFinite(len)?Math.Min(1,Math.Abs((nx*.30-ny*.50+nz*.812403840463596)/len)):.0;
                byte red=(byte)(50+116*lighting), green=(byte)(78+130*lighting), blue=(byte)(115+121*lighting);
                for(int y=y0;y<=y1;y++)
                {
                    for(int x=x0;x<=x1;x++)
                    {
                        double u=Cross(b,c,x+.5,y+.5)/area,v=Cross(c,a,x+.5,y+.5)/area,w=1-u-v;
                        if(u<-.000001||v<-.000001||w<-.000001) continue;
                        double z=u*a.Depth+v*b.Depth+w*c.Depth;
                        int zi=y*Size+x;
                        if(z<=depth[zi]) continue;
                        depth[zi]=z;
                        int index=y*(1+Size*3)+1+x*3;
                        raw[index]=red; raw[index+1]=green; raw[index+2]=blue;
                    }
                }
            }
        }
        ct.ThrowIfCancellationRequested();
        return Encode(raw);
    }

    private static byte[] Encode(byte[] raw)
    {
        using var result=new MemoryStream();
        result.Write(new byte[] {137,80,78,71,13,10,26,10});
        byte[] ihdr=new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0,4),Size);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4,4),Size);
        ihdr[8]=8; ihdr[9]=2;
        WriteChunk(result,"IHDR",ihdr);
        using var compressed=new MemoryStream();
        using(var z=new ZLibStream(compressed, CompressionLevel.Fastest,true)) z.Write(raw);
        WriteChunk(result,"IDAT",compressed.ToArray());
        WriteChunk(result,"IEND",Array.Empty<byte>());
        return result.ToArray();
    }

    private static void WriteChunk(Stream stream, string type, byte[] data)
    {
        Span<byte> number=stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(number,data.Length);
        stream.Write(number);
        byte[] typeBytes=Encoding.ASCII.GetBytes(type);
        stream.Write(typeBytes); stream.Write(data);
        uint crc=0xffffffff;
        void Update(byte b)
        {
            crc ^= b;
            for(int i=0;i<8;i++) crc=(crc&1)!=0 ? (crc>>1)^0xedb88320 : crc>>1;
        }
        foreach(byte b in typeBytes) Update(b);
        foreach(byte b in data) Update(b);
        BinaryPrimitives.WriteUInt32BigEndian(number,crc^0xffffffff);
        stream.Write(number);
    }
}
