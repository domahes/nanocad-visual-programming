using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Graph.Core;

namespace Graph.Geometry.Occt;

public static class MeshExchange
{
    public static GeometryArtifact Export(GeometryMesh mesh,GeometryExchangeFormat format,double millimetersPerUnit)
    {
        if(millimetersPerUnit is not (1 or 10 or 1000))throw new GeometryKernelException("invalid_geometry_settings","Invalid scene unit.");
        using var output=new MemoryStream();
        switch(format)
        {
            case GeometryExchangeFormat.Stl: Stl(output,mesh,millimetersPerUnit); break;
            case GeometryExchangeFormat.Obj: Obj(output,mesh,millimetersPerUnit); break;
            case GeometryExchangeFormat.Glb: Glb(output,mesh,millimetersPerUnit/1000); break;
            default:throw new GeometryKernelException("unsupported_format","Unknown mesh format.");
        }
        return new GeometryArtifact(format,GeometryFidelity.Approximate,output.ToArray());
    }
    private static void Stl(Stream output,GeometryMesh mesh,double scale)
    {
        if(84L+mesh.TriangleCount*50L>32*1024*1024)
            throw new GeometryKernelException("geometry_budget_exceeded","STL exceeds byte budget.");
        using var w=new BinaryWriter(output,Encoding.UTF8,true);
        var header=new byte[80]; Encoding.ASCII.GetBytes("NVP geometry; millimetres; tessellated").CopyTo(header,0);
        w.Write(header);w.Write((uint)mesh.TriangleCount);
        for(int i=0;i<mesh.Indices.Count;i+=3)
        {
            int a=checked((int)mesh.Indices[i]*3),b=checked((int)mesh.Indices[i+1]*3),c0=checked((int)mesh.Indices[i+2]*3);
            double ux=(double)mesh.Positions[b]-mesh.Positions[a],uy=(double)mesh.Positions[b+1]-mesh.Positions[a+1],uz=(double)mesh.Positions[b+2]-mesh.Positions[a+2];
            double vx=(double)mesh.Positions[c0]-mesh.Positions[a],vy=(double)mesh.Positions[c0+1]-mesh.Positions[a+1],vz=(double)mesh.Positions[c0+2]-mesh.Positions[a+2];
            double nx=uy*vz-uz*vy,ny=uz*vx-ux*vz,nz=ux*vy-uy*vx;
            double length=Math.Sqrt(nx*nx+ny*ny+nz*nz);
            if(!double.IsFinite(length)||length<=0)throw new GeometryKernelException("invalid_mesh","STL contains a degenerate triangle.");
            w.Write((float)(nx/length));w.Write((float)(ny/length));w.Write((float)(nz/length));
            for(int j=0;j<3;j++)
            {
                int v=checked((int)mesh.Indices[i+j]*3);
                for(int c=0;c<3;c++)w.Write(Finite(mesh.Positions[v+c]*scale));
            }
            w.Write((ushort)0);
        }
    }
    private static void Obj(Stream output,GeometryMesh mesh,double scale)
    {
        using var w=new StreamWriter(output,new UTF8Encoding(false),1024,true);
        w.WriteLine("# NVP geometry; millimetres; tessellated");
        for(int i=0;i<mesh.Positions.Count;i+=3)
        {
            w.WriteLine(FormattableString.Invariant($"v {Finite(mesh.Positions[i]*scale):R} {Finite(mesh.Positions[i+1]*scale):R} {Finite(mesh.Positions[i+2]*scale):R}"));
            if((i%3072)==0){w.Flush();CheckSize(output);}
        }
        for(int i=0;i<mesh.Normals.Count;i+=3)
        {
            w.WriteLine(FormattableString.Invariant($"vn {mesh.Normals[i]:R} {mesh.Normals[i+1]:R} {mesh.Normals[i+2]:R}"));
            if((i%3072)==0){w.Flush();CheckSize(output);}
        }
        for(int i=0;i<mesh.Indices.Count;i+=3)
        {
            uint a=mesh.Indices[i]+1,b=mesh.Indices[i+1]+1,c=mesh.Indices[i+2]+1;
            w.WriteLine(FormattableString.Invariant($"f {a}//{a} {b}//{b} {c}//{c}"));
            if((i%3072)==0){w.Flush();CheckSize(output);}
        }
        w.Flush();CheckSize(output);
    }

    private static void Glb(Stream output,GeometryMesh mesh,double scale)
    {
        int posLen=checked(mesh.Positions.Count*4),normLen=checked(mesh.Normals.Count*4),idxLen=checked(mesh.Indices.Count*4);
        int binLen=checked(posLen+normLen+idxLen);
        if(binLen>31*1024*1024)throw new GeometryKernelException("geometry_budget_exceeded","GLB exceeds byte budget.");
        var min=new[]{float.PositiveInfinity,float.PositiveInfinity,float.PositiveInfinity};
        var max=new[]{float.NegativeInfinity,float.NegativeInfinity,float.NegativeInfinity};
        for(int i=0;i<mesh.Positions.Count;i+=3)
        {
            float x=Finite(mesh.Positions[i]*scale),y=Finite(mesh.Positions[i+2]*scale),z=Finite(-mesh.Positions[i+1]*scale);
            min[0]=Math.Min(min[0],x);min[1]=Math.Min(min[1],y);min[2]=Math.Min(min[2],z);
            max[0]=Math.Max(max[0],x);max[1]=Math.Max(max[1],y);max[2]=Math.Max(max[2],z);
        }
        var json=JsonSerializer.SerializeToUtf8Bytes(new {
            asset=new {version="2.0",generator="NVP OCCT tessellation"},scene=0,scenes=new[]{new{nodes=new[]{0}}},
            nodes=new[]{new{mesh=0}},meshes=new[]{new{primitives=new[]{new {attributes=new {POSITION=0,NORMAL=1},indices=2,mode=4}}}},
            buffers=new[]{new {byteLength=binLen}},
            bufferViews=new[]{new{buffer=0,byteOffset=0,byteLength=posLen,target=34962},
                new{buffer=0,byteOffset=posLen,byteLength=normLen,target=34962},new{buffer=0,byteOffset=posLen+normLen,byteLength=idxLen,target=34963}},
            accessors=new object[]{new{bufferView=0,componentType=5126,count=mesh.Positions.Count/3,type="VEC3",min,max},
                new{bufferView=1,componentType=5126,count=mesh.Normals.Count/3,type="VEC3"},
                new{bufferView=2,componentType=5125,count=mesh.Indices.Count,type="SCALAR"}}
        });
        int padding=(4-json.Length%4)%4;
        using var w=new BinaryWriter(output,Encoding.UTF8,true);
        w.Write(0x46546c67U);w.Write(2U);w.Write((uint)(12+8+json.Length+padding+8+binLen));
        w.Write((uint)(json.Length+padding));w.Write(0x4e4f534aU);w.Write(json);
        for(int i=0;i<padding;i++)w.Write((byte)0x20);
        w.Write((uint)binLen);w.Write(0x004e4942U);
        // Convert CAD right-handed Z-up to glTF right-handed Y-up (metres).
        for(int i=0;i<mesh.Positions.Count;i+=3)
        {w.Write(Finite(mesh.Positions[i]*scale));w.Write(Finite(mesh.Positions[i+2]*scale));w.Write(Finite(-mesh.Positions[i+1]*scale));}
        for(int i=0;i<mesh.Normals.Count;i+=3)
        {w.Write(mesh.Normals[i]);w.Write(mesh.Normals[i+2]);w.Write(-mesh.Normals[i+1]);}
        foreach(uint index in mesh.Indices)w.Write(index);
        CheckSize(output);
    }

    private static void CheckSize(Stream s)
    {if(s.Length>32*1024*1024)throw new GeometryKernelException("geometry_budget_exceeded","Mesh export exceeds byte budget.");}
    private static float Finite(double value)
    {float f=(float)value;if(!float.IsFinite(f))throw new GeometryKernelException("invalid_mesh","Mesh output exceeds float range.");return f;}
}
