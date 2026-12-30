using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Graph.Geometry.Occt;

/// <summary>Only this adapter knows the C ABI. The plugin is explicitly configured once per process.</summary>
internal static class NativeMethods
{
    internal const string Library = "nvp_occt_bridge";
    private static readonly object Gate = new();
    private static string? _path;
    private static bool _configured;
    internal static void Configure(string? path)
    {
        string? full = path is null ? null : Path.GetFullPath(path);
        lock (Gate)
        {
            if (_configured)
            {
                if (!string.Equals(full,_path,StringComparison.Ordinal))
                    throw new Graph.Core.GeometryKernelException("kernel_already_configured","OCCT is already configured with another native library.");
                return;
            }
            _path=full;
            if (full is not null)
                NativeLibrary.SetDllImportResolver(typeof(NativeMethods).Assembly, Resolve);
            _configured=true;
        }
    }
    private static IntPtr Resolve(string name, Assembly assembly, DllImportSearchPath? searchPath) =>
        name == Library ? NativeLibrary.Load(_path!) : IntPtr.Zero;

    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern uint nvp_abi_version();
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr nvp_occt_version();
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr nvp_last_error();
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern int nvp_make_box(double x,double y,double z,double w,double d,double h,out ulong shape);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern int nvp_make_cylinder(double x,double y,double z,double r,double h,out ulong shape);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern int nvp_make_sphere(double x,double y,double z,double r,out ulong shape);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern int nvp_make_cone(double x,double y,double z,double r1,double r2,double h,out ulong shape);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern int nvp_make_torus(double x,double y,double z,double major,double minor,out ulong shape);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern int nvp_make_polygon_prism([In] double[] xy,uint count,double z,double height,out ulong shape);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern int nvp_make_loft([In] double[] a,uint aCount,double za,[In] double[] b,uint bCount,double zb,out ulong shape);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern int nvp_make_sweep([In] double[] profile,uint profileCount,[In] double[] spine,uint spineCount,out ulong shape);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern int nvp_make_circle_loft(double xa,double ya,double za,double ra,double xb,double yb,double zb,double rb,out ulong shape);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern int nvp_make_circle_sweep(double x,double y,double r,[In] double[] path,uint count,out ulong shape);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern int nvp_fillet_all(ulong shape,double radius,out ulong result);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern int nvp_chamfer_all(ulong shape,double distance,out ulong result);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern int nvp_tight_bounds(ulong shape,out double minx,out double miny,out double minz,out double maxx,out double maxy,out double maxz);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern int nvp_check_validity(ulong shape,out int valid);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern int nvp_export_brep(ulong shape,[MarshalAs(UnmanagedType.LPUTF8Str)] string path);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern int nvp_import_brep([MarshalAs(UnmanagedType.LPUTF8Str)] string path,out ulong shape);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern int nvp_export_iges(ulong shape,[MarshalAs(UnmanagedType.LPUTF8Str)] string path);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern int nvp_import_iges([MarshalAs(UnmanagedType.LPUTF8Str)] string path,out ulong shape);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern int nvp_boolean_subtract(ulong a,ulong b,out ulong shape);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern int nvp_boolean_union(ulong a,ulong b,out ulong shape);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern int nvp_boolean_intersect(ulong a,ulong b,out ulong shape);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern int nvp_intersection_volume(ulong a,ulong b,out double volume);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern int nvp_solid_distance(ulong a,ulong b,out double distance);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern int nvp_solid_inertia(ulong shape,out double ixx,out double iyy,out double izz,out double ixy,out double ixz,out double iyz);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern int nvp_solid_properties(ulong shape,out double volume,out double area,out double cx,out double cy,out double cz);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern int nvp_export_step(ulong shape,[MarshalAs(UnmanagedType.LPUTF8Str)] string path);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern int nvp_import_step([MarshalAs(UnmanagedType.LPUTF8Str)] string path,out ulong shape);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern int nvp_tessellate(ulong shape,double linear,double angular,uint maxTriangles,out ulong mesh);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern int nvp_mesh_counts(ulong mesh,out uint vertices,out uint indices);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern int nvp_mesh_copy(ulong mesh,[Out] float[] positions,uint positionCapacity,[Out] float[] normals,uint normalCapacity,[Out] uint[] indices,uint indexCapacity);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern int nvp_release(ulong shape);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern int nvp_live_counts(out uint shapes,out uint meshes);
}
/// <summary>Process-local ownership; never crosses the worker wire protocol.</summary>
internal sealed class NativeHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    internal NativeHandle(ulong raw) : base(true)
    {
        if (raw == 0 || raw == ulong.MaxValue || IntPtr.Size != 8)
            throw new Graph.Core.GeometryKernelException("invalid_native_handle","Native bridge returned an invalid x64 handle.");
        SetHandle(new IntPtr(unchecked((long)raw)));
    }
    internal ulong Id => !IsClosed && !IsInvalid ? unchecked((ulong)handle.ToInt64()) :
        throw new ObjectDisposedException(nameof(NativeHandle));
    protected override bool ReleaseHandle() => NativeMethods.nvp_release(unchecked((ulong)handle.ToInt64())) == 0;
}
