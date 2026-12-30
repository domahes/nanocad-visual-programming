using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Graph.Core;

namespace Graph.Geometry.Worker;

internal sealed record Request(long Id,GeometryRecipe? Recipe,GeometryQuery Query,GeometrySettings Settings,
    GeometryExchangeFormat? ImportFormat=null,GeometryFidelity? ImportFidelity=null,int ImportBytes=0,GeometryRecipe? CompareRecipe=null);
internal sealed record Response(long Id,string? ErrorCode=null,string? ErrorMessage=null,
    GeometryKernelFingerprint? Kernel=null,GeometryFidelity Fidelity=GeometryFidelity.Approximate,GeometryMass? Mass=null,
    int Positions=0,int Normals=0,int Indices=0, GeometryExchangeFormat? ArtifactFormat=null,
    GeometryFidelity? ArtifactFidelity=null,int ArtifactBytes=0,GeometryBounds? Bounds=null,bool? IsValid=null,GeometryInertia? Inertia=null,GeometryComparisonResult? Comparison=null);
internal sealed record Hello(int Protocol,string? KernelVersion=null,string? ErrorCode=null,string? ErrorMessage=null);

/// <summary>Length-bounded UTF-8 control frames and fixed-size little-endian binary tessellation/exports.</summary>
internal static class Wire
{
    private const int MaxControlBytes=4*1024*1024;
    internal const int MaxArtifactBytes=32*1024*1024;
    private static readonly JsonSerializerOptions Json=new(){MaxDepth=128};
    internal static async Task WriteControl<T>(Stream stream,T value,CancellationToken ct)
    {
        byte[] content=JsonSerializer.SerializeToUtf8Bytes(value,Json);
        if(content.Length==0||content.Length>MaxControlBytes) throw new GeometryKernelException("geometry_budget_exceeded","Worker control frame is too large.");
        byte[] size=new byte[4];BinaryPrimitives.WriteInt32LittleEndian(size,content.Length);
        await stream.WriteAsync(size,ct);await stream.WriteAsync(content,ct);await stream.FlushAsync(ct);
    }
    internal static async Task<T> ReadControl<T>(Stream stream,CancellationToken ct)
    {
        byte[] size=await ReadBytes(stream,4,4,ct);
        int length=BinaryPrimitives.ReadInt32LittleEndian(size);
        if(length<=0||length>MaxControlBytes)throw new GeometryKernelException("invalid_worker_frame","Worker control frame length is invalid.");
        var bytes=await ReadBytes(stream,length,MaxControlBytes,ct);
        return JsonSerializer.Deserialize<T>(bytes,Json) ??
            throw new GeometryKernelException("invalid_worker_frame","Worker control frame is empty.");
    }
    internal static async Task<byte[]> ReadBytes(Stream s,int count,int max,CancellationToken ct)
    {
        if(count<0||count>max)throw new GeometryKernelException("invalid_worker_frame","Worker binary payload length is invalid.");
        byte[] arr=new byte[count];
        int offset=0;
        while(offset<arr.Length)
        {
            int n=await s.ReadAsync(arr.AsMemory(offset),ct);
            if(n==0)throw new EndOfStreamException();
            offset+=n;
        }
        return arr;
    }
    internal static async Task WriteResult(Stream stream,long id,GeometryResult result,CancellationToken ct)
    {
        var m=result.Mesh;var a=result.Artifact;
        var header=new Response(id,Kernel:result.Kernel,Fidelity:result.Fidelity,Mass:result.Mass,
            Positions:m?.Positions.Count??0,Normals:m?.Normals.Count??0,Indices:m?.Indices.Count??0,
            ArtifactFormat:a?.Format,ArtifactFidelity:a?.Fidelity,ArtifactBytes:a?.Bytes.Count??0,Bounds:result.Bounds,IsValid:result.IsValid,Inertia:result.Inertia);
        await WriteControl(stream,header,ct);
        if(m is not null)
        {
            await WriteArray(stream,m.Positions.ToArray(),ct);
            await WriteArray(stream,m.Normals.ToArray(),ct);
            await WriteArray(stream,m.Indices.ToArray(),ct);
        }
        if(a is not null)await stream.WriteAsync(a.Bytes.ToArray(),ct);
        await stream.FlushAsync(ct);
    }
    internal static async Task<GeometryResult> ReadResult(Stream stream,long id,GeometrySettings settings,GeometryQuery query,CancellationToken ct)
    {
        var h=await ReadControl<Response>(stream,ct);
        if(h.Id!=id)throw new GeometryKernelException("invalid_worker_frame","Worker returned an unexpected request ID.");
        if(h.ErrorCode is not null)throw new GeometryKernelException(h.ErrorCode,h.ErrorMessage??"Worker geometry operation failed.");
        if(h.Kernel is null||h.Mass is null||h.Kernel.KernelId!="occt"||string.IsNullOrWhiteSpace(h.Kernel.KernelVersion)||
            h.Kernel.MillimetersPerUnit!=settings.MillimetersPerUnit||h.Kernel.LinearTolerance!=settings.LinearTolerance||
            h.Kernel.AngularTolerance!=settings.AngularTolerance||!Enum.IsDefined(typeof(GeometryFidelity),h.Fidelity)||
            !double.IsFinite(h.Mass.Volume)||h.Mass.Volume<=0||!double.IsFinite(h.Mass.SurfaceArea)||h.Mass.SurfaceArea<=0||
            !double.IsFinite(h.Mass.Centroid.X)||!double.IsFinite(h.Mass.Centroid.Y)||!double.IsFinite(h.Mass.Centroid.Z))
            throw new GeometryKernelException("invalid_worker_frame","Worker geometry result is invalid.");
        GeometryMesh? mesh=null;GeometryArtifact? artifact=null;
        if(query.IncludeMesh)
        {
            if(h.Positions<=0||h.Positions%3!=0||h.Positions!=h.Normals||h.Positions>settings.MaxTriangles*9||
                h.Indices<=0||h.Indices%3!=0||h.Indices>settings.MaxTriangles*3)
                throw new GeometryKernelException("invalid_worker_frame","Worker mesh exceeds configured budget.");
            mesh=new GeometryMesh(await ReadArray<float>(stream,h.Positions,settings.MaxTriangles*9,ct),
                await ReadArray<float>(stream,h.Normals,settings.MaxTriangles*9,ct),
                await ReadArray<uint>(stream,h.Indices,settings.MaxTriangles*3,ct));
        }
        else if(h.Positions!=0||h.Normals!=0||h.Indices!=0)
            throw new GeometryKernelException("invalid_worker_frame","Unexpected worker mesh.");
        if(query.ExportFormat is not null)
        {
            if(h.ArtifactFormat!=query.ExportFormat||!h.ArtifactFidelity.HasValue||h.ArtifactBytes<=0)
                throw new GeometryKernelException("invalid_worker_frame","Worker artifact metadata is invalid.");
            artifact=new GeometryArtifact(h.ArtifactFormat.Value,h.ArtifactFidelity.Value,
                await ReadBytes(stream,h.ArtifactBytes,MaxArtifactBytes,ct));
        }
        else if(h.ArtifactBytes!=0||h.ArtifactFormat is not null||h.ArtifactFidelity is not null)
            throw new GeometryKernelException("invalid_worker_frame","Unexpected worker artifact.");
        if(h.IsValid!=true||h.Bounds is null||!Finite(h.Bounds.Minimum)||!Finite(h.Bounds.Maximum)||
            h.Bounds.Minimum.X>h.Bounds.Maximum.X||h.Bounds.Minimum.Y>h.Bounds.Maximum.Y||h.Bounds.Minimum.Z>h.Bounds.Maximum.Z)
            throw new GeometryKernelException("invalid_worker_frame","Worker bounds/validity are invalid.");
        if(h.Inertia is null||new[]{h.Inertia.Ixx,h.Inertia.Iyy,h.Inertia.Izz,h.Inertia.Ixy,h.Inertia.Ixz,h.Inertia.Iyz}.Any(x=>!double.IsFinite(x))||h.Comparison is not null)
            throw new GeometryKernelException("invalid_worker_frame","Worker inertia is invalid.");
        return new GeometryResult(h.Kernel,h.Fidelity,h.Mass,mesh,artifact,h.Bounds,h.IsValid,h.Inertia);
    }
    internal static async Task<GeometryComparisonResult> ReadComparison(Stream stream,long id,GeometrySettings settings,CancellationToken ct)
    {
        var h=await ReadControl<Response>(stream,ct);
        if(h.Id!=id)throw new GeometryKernelException("invalid_worker_frame","Wrong comparison response ID.");
        if(h.ErrorCode is not null)throw new GeometryKernelException(h.ErrorCode,h.ErrorMessage??"Exact comparison failed.");
        var r=h.Comparison;
        if(r is null||r.Kernel is null||r.Kernel.KernelId!="occt"||r.Kernel.MillimetersPerUnit!=settings.MillimetersPerUnit||
            r.Kernel.LinearTolerance!=settings.LinearTolerance||r.Kernel.AngularTolerance!=settings.AngularTolerance||
            !double.IsFinite(r.IntersectionVolume)||r.IntersectionVolume<0||!double.IsFinite(r.Distance)||r.Distance<0||
            !Enum.IsDefined(typeof(GeometryFidelity),r.Fidelity)||h.Positions!=0||h.Indices!=0||h.Normals!=0||h.ArtifactBytes!=0)
            throw new GeometryKernelException("invalid_worker_frame","Invalid comparison result.");
        return r;
    }
    private static bool Finite(Point3 p)=>double.IsFinite(p.X)&&double.IsFinite(p.Y)&&double.IsFinite(p.Z);
    private static async Task WriteArray<T>(Stream stream,T[] array,CancellationToken ct)
    {
        byte[] bytes=new byte[checked(array.Length*4)];
        Buffer.BlockCopy(array,0,bytes,0,bytes.Length);
        await stream.WriteAsync(bytes,ct);
    }
    private static async Task<T[]> ReadArray<T>(Stream stream,int count,int max,CancellationToken ct)
    {
        if(count<0||count>max)throw new GeometryKernelException("invalid_worker_frame","Invalid worker array count.");
        byte[] bytes=await ReadBytes(stream,checked(count*4),checked(max*4),ct);
        var values=new T[count];Buffer.BlockCopy(bytes,0,values,0,bytes.Length);return values;
    }
}
