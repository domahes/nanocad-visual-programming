using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Graph.Core;

namespace Graph.Geometry.Worker;

public sealed record GeometryClashPair(int IndexA,int IndexB,double IntersectionVolume,bool IsClash,GeometryFidelity Fidelity);
/// <summary>Bounded exact B-Rep clash matrix. AABB is just a negative prefilter, never a positive result.</summary>
public static class GeometryClashDetector
{
    public static async Task<IReadOnlyList<GeometryClashPair>> DetectAsync(IGeometryKernel kernel,
        IReadOnlyList<GeometryRecipe> a,IReadOnlyList<GeometryRecipe> b,GeometrySettings settings,
        CancellationToken cancellationToken=default)
    {
        settings.Validate();
        if(a.Count==0||b.Count==0||(long)a.Count*b.Count>4096||a.Count+b.Count>1024)
            throw new GeometryKernelException("geometry_budget_exceeded","Clash matrix exceeds pair/body budget.");
        var ra=new GeometryResult[a.Count];var rb=new GeometryResult[b.Count];
        for(int i=0;i<a.Count;i++)ra[i]=await kernel.EvaluateAsync(a[i],new GeometryQuery(),settings,cancellationToken);
        for(int j=0;j<b.Count;j++)rb[j]=await kernel.EvaluateAsync(b[j],new GeometryQuery(),settings,cancellationToken);
        var result=new List<GeometryClashPair>(a.Count*b.Count);
        for(int i=0;i<a.Count;i++)for(int j=0;j<b.Count;j++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var left=ra[i];var right=rb[j];
            if(left.Bounds is null||right.Bounds is null||left.IsValid!=true||right.IsValid!=true)
                throw new GeometryKernelException("kernel_capability_unavailable","Clash detection needs validated native solid bounds.");
            var fidelity=left.Fidelity==GeometryFidelity.Approximate||right.Fidelity==GeometryFidelity.Approximate
                ?GeometryFidelity.Approximate:GeometryFidelity.ExactBRep;
            if(Disjoint(left.Bounds,right.Bounds,settings.LinearTolerance))
            { result.Add(new GeometryClashPair(i,j,0,false,fidelity));continue; }
            var comparison=await kernel.CompareAsync(a[i],b[j],settings,cancellationToken);
            result.Add(new GeometryClashPair(i,j,comparison.IntersectionVolume,comparison.IntersectionVolume>0,comparison.Fidelity));
        }
        return result.AsReadOnly();
    }
    private static bool Disjoint(GeometryBounds a,GeometryBounds b,double t)=>
        a.Maximum.X+t<b.Minimum.X||b.Maximum.X+t<a.Minimum.X||
        a.Maximum.Y+t<b.Minimum.Y||b.Maximum.Y+t<a.Minimum.Y||
        a.Maximum.Z+t<b.Minimum.Z||b.Maximum.Z+t<a.Minimum.Z;
}
