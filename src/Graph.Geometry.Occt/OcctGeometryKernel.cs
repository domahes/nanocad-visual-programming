using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Graph.Core;

namespace Graph.Geometry.Occt;

/// <summary>Exact OCCT adapter. In-process operations cannot be force-aborted; use GeometryWorkerKernel for untrusted/long requests.</summary>
public sealed class OcctGeometryKernel : IGeometryKernel
{
    private static readonly object NativeGate = new();
    private bool _disposed;
    public string KernelId => "occt";
    public string KernelVersion { get; }
    public OcctGeometryKernel(string? nativeLibraryPath=null)
    {
        if (IntPtr.Size != 8) throw new GeometryKernelException("kernel_unavailable","OCCT bridge requires x64.");
        try
        {
            NativeMethods.Configure(nativeLibraryPath);
            if (NativeMethods.nvp_abi_version()!=1)
                throw new GeometryKernelException("kernel_abi_mismatch","Unsupported OCCT bridge ABI.");
            KernelVersion = Marshal.PtrToStringUTF8(NativeMethods.nvp_occt_version()) ??
                throw new GeometryKernelException("kernel_abi_mismatch","OCCT bridge returned no version.");
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        { throw new GeometryKernelException("kernel_unavailable","OCCT native bridge or dependency is unavailable."); }
    }

    public Task<GeometryResult> EvaluateAsync(GeometryRecipe recipe, GeometryQuery query, GeometrySettings settings,
        CancellationToken cancellationToken=default)
    {
        EnsureOpen(); Validate(settings,query); recipe.CheckBudget(settings.MaxOperations);
        cancellationToken.ThrowIfCancellationRequested();
        lock(NativeGate)
        {
            try
            {
                using var shape=Build(recipe,settings,cancellationToken);
                return Task.FromResult(Describe(shape,recipe.SourceFidelity,query,settings,cancellationToken));
            }
            catch (EntryPointNotFoundException)
            { throw new GeometryKernelException("kernel_capability_unavailable","The installed bridge lacks this geometry operation."); }
        }
    }

    public Task<GeometryResult> ImportAsync(GeometryArtifact artifact,GeometryQuery query,GeometrySettings settings,
        CancellationToken cancellationToken=default)
    {
        EnsureOpen(); Validate(settings,query); cancellationToken.ThrowIfCancellationRequested();
        if (artifact.Format is not (GeometryExchangeFormat.Step or GeometryExchangeFormat.Brep or GeometryExchangeFormat.Iges))
            throw new GeometryKernelException("unsupported_format","OCCT import accepts STEP, BREP or IGES solid artifacts.");
        lock(NativeGate)
        {
            string directory=CreatePrivateTemp();
            try
            {
                string path=Path.Combine(directory,"input."+Extension(artifact.Format));
                File.WriteAllBytes(path,artifact.Bytes.ToArray());
                ulong id;
                Check(artifact.Format switch { GeometryExchangeFormat.Step=>NativeMethods.nvp_import_step(path,out id),
                    GeometryExchangeFormat.Brep=>NativeMethods.nvp_import_brep(path,out id),
                    _=>NativeMethods.nvp_import_iges(path,out id) });
                using var shape=new NativeHandle(id);
                return Task.FromResult(Describe(shape,artifact.Fidelity,query,settings,cancellationToken));
            }
            catch(EntryPointNotFoundException)
            {throw new GeometryKernelException("kernel_capability_unavailable","The installed bridge lacks this exchange format.");}
            finally { Cleanup(directory); }
        }
    }

    public Task<GeometryComparisonResult> CompareAsync(GeometryRecipe left,GeometryRecipe right,GeometrySettings settings,
        CancellationToken cancellationToken=default)
    {
        EnsureOpen();Validate(settings,new GeometryQuery());
        // Share the aggregate request budget (do not grant the whole budget to each operand).
        GeometryRecipe.Boolean(GeometryOperation.Intersect,left,right).CheckBudget(settings.MaxOperations);
        cancellationToken.ThrowIfCancellationRequested();
        lock(NativeGate)
        {
            try
            {
                using var a=Build(left,settings,cancellationToken);
                using var b=Build(right,settings,cancellationToken);
                Check(NativeMethods.nvp_intersection_volume(a.Id,b.Id,out double v));
                cancellationToken.ThrowIfCancellationRequested();
                Check(NativeMethods.nvp_solid_distance(a.Id,b.Id,out double d));
                cancellationToken.ThrowIfCancellationRequested();
                double u=settings.MillimetersPerUnit;v/=u*u*u;d/=u;
                if(!double.IsFinite(v)||v<0||!double.IsFinite(d)||d<0)
                    throw new GeometryKernelException("invalid_native_result","Invalid exact intersection/distance.");
                var fidelity=left.SourceFidelity==GeometryFidelity.Approximate||right.SourceFidelity==GeometryFidelity.Approximate
                    ?GeometryFidelity.Approximate:GeometryFidelity.ExactBRep;
                return Task.FromResult(new GeometryComparisonResult(new(KernelId,KernelVersion,u,settings.LinearTolerance,settings.AngularTolerance),fidelity,v,d));
            }
            catch(EntryPointNotFoundException)
            {throw new GeometryKernelException("kernel_capability_unavailable","Installed OCCT bridge lacks solid comparison.");}
        }
    }

    private static void Validate(GeometrySettings settings,GeometryQuery query)
    {
        settings.Validate();
        // ABI v1 validates geometry using OCCT's own modelling tolerances, not caller overrides.
        if (settings.LinearTolerance!=1e-6 || settings.AngularTolerance!=1e-9)
            throw new GeometryKernelException("unsupported_tolerance","OCCT ABI v1 does not expose modelling tolerance overrides.");
        if (query.ExportFormat is { } format && format is not (GeometryExchangeFormat.Step or
            GeometryExchangeFormat.Stl or GeometryExchangeFormat.Obj or GeometryExchangeFormat.Glb or GeometryExchangeFormat.Brep or GeometryExchangeFormat.Iges))
            throw new GeometryKernelException("unsupported_format","This bridge does not implement the requested export format.");
    }

    private static NativeHandle Build(GeometryRecipe recipe,GeometrySettings settings,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var p=recipe.Parameters; double scale=settings.MillimetersPerUnit;
        double S(int i) => Scale(p[i],scale);
        double[] Range(int offset,int length) => p.Skip(offset).Take(length).Select(x=>Scale(x,scale)).ToArray();
        ulong handle=0;
        int status;
        // Child operations are owned in this scope; a failed boolean releases both.
        switch (recipe.Operation)
        {
            case GeometryOperation.Box: status=NativeMethods.nvp_make_box(S(0),S(1),S(2),S(3),S(4),S(5),out handle); break;
            case GeometryOperation.Cylinder: status=NativeMethods.nvp_make_cylinder(S(0),S(1),S(2),S(3),S(4),out handle); break;
            case GeometryOperation.Sphere: status=NativeMethods.nvp_make_sphere(S(0),S(1),S(2),S(3),out handle); break;
            case GeometryOperation.Cone: status=NativeMethods.nvp_make_cone(S(0),S(1),S(2),S(3),S(4),S(5),out handle); break;
            case GeometryOperation.Torus: status=NativeMethods.nvp_make_torus(S(0),S(1),S(2),S(3),S(4),out handle); break;
            case GeometryOperation.PolygonPrism: status=NativeMethods.nvp_make_polygon_prism(Range(3,2*(int)p[0]),(uint)p[0],S(1),S(2),out handle); break;
            case GeometryOperation.PolygonLoft: status=NativeMethods.nvp_make_loft(Range(4,2*(int)p[0]),(uint)p[0],S(2),
                Range(4+2*(int)p[0],2*(int)p[1]),(uint)p[1],S(3),out handle); break;
            case GeometryOperation.PolygonSweep: status=NativeMethods.nvp_make_sweep(Range(2,2*(int)p[0]),(uint)p[0],
                Range(2+2*(int)p[0],3*(int)p[1]),(uint)p[1],out handle); break;
            case GeometryOperation.CircleLoft: status=NativeMethods.nvp_make_circle_loft(S(0),S(1),S(2),S(3),S(4),S(5),S(6),S(7),out handle); break;
            case GeometryOperation.CircleSweep: status=NativeMethods.nvp_make_circle_sweep(S(0),S(1),S(2),
                Range(4,3*(int)p[3]),(uint)p[3],out handle); break;
            case GeometryOperation.FilletAll:
            case GeometryOperation.ChamferAll:
                using(var a=Build(recipe.Operands[0],settings,ct))
                {
                    status=recipe.Operation==GeometryOperation.FilletAll?NativeMethods.nvp_fillet_all(a.Id,S(0),out handle):
                        NativeMethods.nvp_chamfer_all(a.Id,S(0),out handle);
                    Check(status);
                }
                break;
            case GeometryOperation.Union:
            case GeometryOperation.Subtract:
            case GeometryOperation.Intersect:
                using(var a=Build(recipe.Operands[0],settings,ct))
                using(var b=Build(recipe.Operands[1],settings,ct))
                {
                    ct.ThrowIfCancellationRequested();
                    status=recipe.Operation switch {
                        GeometryOperation.Union=>NativeMethods.nvp_boolean_union(a.Id,b.Id,out handle),
                        GeometryOperation.Subtract=>NativeMethods.nvp_boolean_subtract(a.Id,b.Id,out handle),
                        _=>NativeMethods.nvp_boolean_intersect(a.Id,b.Id,out handle) };
                    // Preserve the thread-local ABI diagnostic before child release calls.
                    Check(status);
                }
                break;
            default: throw new GeometryKernelException("unsupported_geometry","Unsupported exact geometry operation.");
        }
        Check(status);
        return new NativeHandle(handle);
    }

    private GeometryResult Describe(NativeHandle shape,GeometryFidelity source,GeometryQuery query,GeometrySettings settings,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var u=settings.MillimetersPerUnit;
        Check(NativeMethods.nvp_solid_properties(shape.Id,out double v,out double a,out double x,out double y,out double z));
        var mass=new GeometryMass(v/(u*u*u),a/(u*u),new Point3(x/u,y/u,z/u));
        if (!double.IsFinite(mass.Volume) || mass.Volume <= 0 || !double.IsFinite(mass.SurfaceArea) || mass.SurfaceArea <=0 ||
            !double.IsFinite(mass.Centroid.X) || !double.IsFinite(mass.Centroid.Y) || !double.IsFinite(mass.Centroid.Z))
            throw new GeometryKernelException("invalid_native_result","Native mass properties are invalid.");
        Check(NativeMethods.nvp_check_validity(shape.Id,out int valid));
        if(valid!=1)throw new GeometryKernelException("invalid_native_geometry","Native shape failed validation.");
        Check(NativeMethods.nvp_tight_bounds(shape.Id,out double minx,out double miny,out double minz,out double maxx,out double maxy,out double maxz));
        var bounds=new GeometryBounds(new Point3(minx/u,miny/u,minz/u),new Point3(maxx/u,maxy/u,maxz/u));
        Check(NativeMethods.nvp_solid_inertia(shape.Id,out double ixx,out double iyy,out double izz,out double ixy,out double ixz,out double iyz));
        double u5=Math.Pow(u,5);
        var inertia=new GeometryInertia(ixx/u5,iyy/u5,izz/u5,ixy/u5,ixz/u5,iyz/u5);
        if(new[]{inertia.Ixx,inertia.Iyy,inertia.Izz,inertia.Ixy,inertia.Ixz,inertia.Iyz}.Any(x=>!double.IsFinite(x)))
            throw new GeometryKernelException("invalid_native_result","Invalid exact inertia tensor.");
        GeometryFidelity fidelity=source==GeometryFidelity.Approximate?GeometryFidelity.Approximate:GeometryFidelity.ExactBRep;
        GeometryMesh? mesh=null;
        if (query.IncludeMesh || query.ExportFormat is GeometryExchangeFormat.Stl or GeometryExchangeFormat.Obj or GeometryExchangeFormat.Glb)
            mesh=Mesh(shape,settings);
        ct.ThrowIfCancellationRequested();
        GeometryArtifact? artifact=query.ExportFormat switch {
            GeometryExchangeFormat.Step or GeometryExchangeFormat.Brep or GeometryExchangeFormat.Iges => ExportNative(shape,query.ExportFormat.Value,fidelity),
            GeometryExchangeFormat.Stl or GeometryExchangeFormat.Obj or GeometryExchangeFormat.Glb =>
                MeshExchange.Export(mesh!,query.ExportFormat.Value,settings.MillimetersPerUnit),
            _=>null };
        ct.ThrowIfCancellationRequested();
        return new GeometryResult(new GeometryKernelFingerprint(KernelId,KernelVersion,u,settings.LinearTolerance,settings.AngularTolerance),
            fidelity,mass,query.IncludeMesh?mesh:null,artifact,bounds,true,inertia);
    }

    private static GeometryMesh Mesh(NativeHandle shape,GeometrySettings settings)
    {
        Check(NativeMethods.nvp_tessellate(shape.Id,Scale(settings.LinearDeflection,settings.MillimetersPerUnit),
            settings.AngularDeflection,(uint)settings.MaxTriangles,out ulong meshId));
        using var mesh=new NativeHandle(meshId);
        Check(NativeMethods.nvp_mesh_counts(mesh.Id,out uint vc,out uint ic));
        if (vc==0 || ic==0 || ic%3!=0 || ic/3>settings.MaxTriangles || vc>3U*settings.MaxTriangles)
            throw new GeometryKernelException("geometry_budget_exceeded","Native tessellation exceeds the configured triangle budget.");
        var positions=new float[checked((int)vc*3)];var normals=new float[positions.Length];var indices=new uint[checked((int)ic)];
        Check(NativeMethods.nvp_mesh_copy(mesh.Id,positions,(uint)positions.Length,normals,(uint)normals.Length,indices,ic));
        for(int i=0;i<positions.Length;i++) positions[i]=(float)(positions[i]/settings.MillimetersPerUnit);
        return new GeometryMesh(positions,normals,indices);
    }

    private static string Extension(GeometryExchangeFormat format)=>format switch {GeometryExchangeFormat.Step=>"step",GeometryExchangeFormat.Brep=>"brep",_=>"iges"};

    private static GeometryArtifact ExportNative(NativeHandle shape,GeometryExchangeFormat format,GeometryFidelity fidelity)
    {
        string directory=CreatePrivateTemp();
        try
        {
            string path=Path.Combine(directory,"result."+Extension(format));
            Check(format switch {GeometryExchangeFormat.Step=>NativeMethods.nvp_export_step(shape.Id,path),
                GeometryExchangeFormat.Brep=>NativeMethods.nvp_export_brep(shape.Id,path),
                _=>NativeMethods.nvp_export_iges(shape.Id,path)});
            var info=new FileInfo(path);
            if (info.Length <= 0 || info.Length > 32*1024*1024)
                throw new GeometryKernelException("geometry_budget_exceeded","Native artifact exceeds the allowed byte budget.");
            return new GeometryArtifact(format,fidelity,File.ReadAllBytes(path));
        }
        finally { Cleanup(directory); }
    }

    [DllImport("libc",SetLastError=true)] private static extern int mkdir([MarshalAs(UnmanagedType.LPUTF8Str)] string path,uint mode);
    private static string CreatePrivateTemp()
    {
        // Random directory under the OS temp root; never accept client-supplied paths.
        string path=Path.Combine(Path.GetTempPath(),"nvp-occt-"+Guid.NewGuid().ToString("N"));
        if(OperatingSystem.IsWindows())Directory.CreateDirectory(path);
        else if(mkdir(path,0x1c0)!=0)throw new GeometryKernelException("geometry_io_error","Could not create private geometry directory."); // 0700
        return path;
    }

    private static void Cleanup(string directory)
    {try{Directory.Delete(directory,true);}catch(IOException){}catch(UnauthorizedAccessException){}}

    private static double Scale(double value,double unit)
    {
        double scaled=value*unit;
        if(!double.IsFinite(scaled)) throw new GeometryKernelException("invalid_recipe","Unit conversion overflows.");
        return scaled;
    }

    private static void Check(int status)
    {
        if(status==0)return;
        string msg=Marshal.PtrToStringUTF8(NativeMethods.nvp_last_error()) ?? "OCCT operation failed.";
        if(msg.Length>1024) msg=msg.Substring(0,1024);
        throw new GeometryKernelException(status==5?"geometry_budget_exceeded":"native_geometry_error",msg);
    }
    private void EnsureOpen() { if(_disposed)throw new ObjectDisposedException(nameof(OcctGeometryKernel)); }
    public (uint Shapes,uint Meshes) LiveCounts()
    {
        EnsureOpen();lock(NativeGate){Check(NativeMethods.nvp_live_counts(out uint shapes,out uint meshes));return(shapes,meshes);}
    }
    public void Dispose() => _disposed=true;
}
