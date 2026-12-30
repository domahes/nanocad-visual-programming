using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Graph.Core;

namespace Graph.Geometry.Basic;

/// <summary>Independent managed analytic primitive mode. It never claims a B-Rep or a boolean result.</summary>
public sealed class BasicGeometryKernel : IGeometryKernel
{
    private bool _disposed;
    public string KernelId => "basic";
    public string KernelVersion => "1";
    public Task<GeometryResult> EvaluateAsync(GeometryRecipe recipe, GeometryQuery query, GeometrySettings settings,
        CancellationToken cancellationToken=default)
    {
        if(_disposed)throw new ObjectDisposedException(nameof(BasicGeometryKernel));
        settings.Validate();recipe.CheckBudget(settings.MaxOperations);cancellationToken.ThrowIfCancellationRequested();
        if (query.ExportFormat is not null)
            throw new GeometryKernelException("unsupported_format","Basic kernel does not export. Choose the OCCT kernel explicitly.");
        var p=recipe.Parameters;GeometryMass mass;
        switch(recipe.Operation)
        {
            case GeometryOperation.Box:
                mass=new(p[3]*p[4]*p[5],2*(p[3]*p[4]+p[3]*p[5]+p[4]*p[5]),
                    new Point3(p[0]+p[3]/2,p[1]+p[4]/2,p[2]+p[5]/2));break;
            case GeometryOperation.Cylinder:
                mass=new(Math.PI*p[3]*p[3]*p[4],2*Math.PI*p[3]*(p[3]+p[4]),new Point3(p[0],p[1],p[2]+p[4]/2));break;
            case GeometryOperation.Sphere:
                mass=new(4*Math.PI*p[3]*p[3]*p[3]/3,4*Math.PI*p[3]*p[3],new Point3(p[0],p[1],p[2]));break;
            case GeometryOperation.Torus when p[3]>p[4]:
                mass=new(2*Math.PI*Math.PI*p[3]*p[4]*p[4],4*Math.PI*Math.PI*p[3]*p[4],new Point3(p[0],p[1],p[2]));break;
            case GeometryOperation.Cone:
                double r=p[3],s=p[4],h=p[5],rr=r*r,ss=s*s,rs=r*s;
                mass=new(Math.PI*h*(rr+rs+ss)/3,Math.PI*((r+s)*Math.Sqrt(h*h+(r-s)*(r-s))+rr+ss),
                    new Point3(p[0],p[1],p[2]+h*(rr+2*rs+3*ss)/(4*(rr+rs+ss))));break;
            default:throw new GeometryKernelException("kernel_capability_unavailable","Basic mode cannot compute this operation; exact B-Rep requires OCCT.");
        }
        if(!double.IsFinite(mass.Volume)||mass.Volume<=0||!double.IsFinite(mass.SurfaceArea)||mass.SurfaceArea<=0 ||
            !double.IsFinite(mass.Centroid.X)||!double.IsFinite(mass.Centroid.Y)||!double.IsFinite(mass.Centroid.Z))
            throw new GeometryKernelException("invalid_geometry","Analytic mass properties overflow.");
        GeometryMesh? mesh=null;
        if(query.IncludeMesh)
        {
            if(recipe.Operation!=GeometryOperation.Box)
                throw new GeometryKernelException("kernel_capability_unavailable","Basic tessellation is available for boxes only.");
            mesh=BoxMesh(p,settings);
        }
        return Task.FromResult(new GeometryResult(new(KernelId,KernelVersion,settings.MillimetersPerUnit,settings.LinearTolerance,settings.AngularTolerance),
            recipe.SourceFidelity==GeometryFidelity.Approximate?GeometryFidelity.Approximate:GeometryFidelity.Analytic,mass,mesh));
    }
    private static GeometryMesh BoxMesh(IReadOnlyList<double> p,GeometrySettings settings)
    {
        if(settings.MaxTriangles<12)throw new GeometryKernelException("geometry_budget_exceeded","Box mesh requires twelve triangles.");
        var vertices=new[]{
            new Point3(p[0],p[1],p[2]),new Point3(p[0]+p[3],p[1],p[2]),
            new Point3(p[0]+p[3],p[1]+p[4],p[2]),new Point3(p[0],p[1]+p[4],p[2]),
            new Point3(p[0],p[1],p[2]+p[5]),new Point3(p[0]+p[3],p[1],p[2]+p[5]),
            new Point3(p[0]+p[3],p[1]+p[4],p[2]+p[5]),new Point3(p[0],p[1]+p[4],p[2]+p[5]) };
        var pos=new List<float>();var normals=new List<float>();var indices=new List<uint>();
        Face(3,2,1,0,0,0,-1); Face(4,5,6,7,0,0,1); Face(0,1,5,4,0,-1,0);
        Face(1,2,6,5,1,0,0);Face(2,3,7,6,0,1,0);Face(3,0,4,7,-1,0,0);
        return new GeometryMesh(pos,normals,indices);
        void Face(int a,int b,int c,int d,float x,float y,float z)
        {
            uint start=(uint)pos.Count/3;
            foreach(var index in new[]{a,b,c,d})
            {
                var v=vertices[index];pos.Add((float)v.X);pos.Add((float)v.Y);pos.Add((float)v.Z);
                normals.Add(x);normals.Add(y);normals.Add(z);
            }
            indices.AddRange(new[]{start,start+1,start+2,start,start+2,start+3});
        }
    }
    public void Dispose()=>_disposed=true;
}
