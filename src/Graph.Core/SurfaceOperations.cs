using System;
using System.Collections.Generic;
using System.Linq;

namespace Graph.Core;

/// <summary>Managed exact tensor-product constructions where a compatible control-net representation exists.</summary>
public static class SurfaceOperations
{
    private static readonly double[] LinearKnots={0,0,1,1};
    private static GraphException Unsupported()=>new("Для этой поверхности требуется дополнительное точное геометрическое ядро.","unsupported_surface_operation");
    internal static (double[] Angles,double[] Weights,double[] Knots) AngularBasis(double start,double sweep)
    {
        if(!double.IsFinite(start)||!double.IsFinite(sweep)||sweep==0||Math.Abs(sweep)>2*Math.PI)
            throw new GraphException("Угол должен быть ненулевым и не более одного оборота.","invalid_angle");
        int segments=Math.Max(1,(int)Math.Ceiling(Math.Abs(sweep)/(Math.PI/2)));
        double step=sweep/segments;
        var angles=new double[2*segments+1];var weights=new double[angles.Length];
        for(int i=0;i<angles.Length;i++)
        {
            angles[i]=start+step*i/2;weights[i]=i%2==0?1:Math.Cos(step/2);
        }
        var knots=new List<double>{0,0,0};
        for(int i=1;i<segments;i++){knots.Add((double)i/segments);knots.Add((double)i/segments);}
        knots.AddRange(new[]{1d,1d,1d});
        return(angles,weights,knots.ToArray());
    }

    /// <summary>Exact conversion of a supported analytic curve to a rational spline, preserving shape
    /// but not necessarily its angle-linear parameterization.</summary>
    public static NurbsCurve3D ToNurbs(Curve3D curve)
    {
        if(curve is NurbsCurve3D n)return n;
        if(curve is LineCurve3D l)return new NurbsCurve3D(new[]{l.Start,l.End},new[]{1d,1d},LinearKnots,1);
        if(curve is not ConicCurve3D c)throw Unsupported();
        var (angles,weights,knots)=AngularBasis(c.StartAngleRad,c.SweepRad);
        var points=new Point3[weights.Length];
        for(int i=0;i<points.Length;i++)
        {
            double a=angles[i],w=weights[i];
            points[i]=(c.Frame.XAxis*(c.RadiusX*Math.Cos(a)/w)+c.Frame.YAxis*(c.RadiusY*Math.Sin(a)/w)).AddTo(c.Frame.Origin);
        }
        points[0]=c.PointAt(0);points[^1]=c.PointAt(1);
        return new NurbsCurve3D(points,weights,knots,2);
    }

    /// <summary>Exact bilinear patch of four corners (possibly nonplanar).</summary>
    public static NurbsSurface3D ByCorners(Point3 p00,Point3 p01,Point3 p10,Point3 p11)=>
        new(2,2,new[]{p00,p01,p10,p11},new[]{1d,1d,1d,1d},LinearKnots,LinearKnots,1,1);

    public static NurbsSurface3D ByExtrude(Curve3D curve,Vector3 vector)
    {
        if(vector.Length==0||!double.IsFinite(vector.Length))throw new GraphException("Вектор выдавливания вырожден.","invalid_axis");
        var n=ToNurbs(curve);int count=n.ControlPoints.Count;
        if(count>GraphEngine.MaxCollectionItems/2)throw new GraphException("Слишком много контрольных точек.","range_limit");
        var points=new Point3[2*count];var weights=new double[points.Length];
        for(int i=0;i<count;i++)
        {
            points[2*i]=n.ControlPoints[i];points[2*i+1]=vector.AddTo(n.ControlPoints[i]);
            weights[2*i]=weights[2*i+1]=n.Weights[i];
        }
        return new NurbsSurface3D(count,2,points,weights,n.Knots,LinearKnots,n.Degree,1);
    }

    /// <summary>Exact ruled loft between two parameter-compatible rational curves.
    /// Common normalized knot basis and proportional weights are required.</summary>
    public static NurbsSurface3D ByLoft(Curve3D a,Curve3D b)
    {
        var na=ToNurbs(a);var nb=ToNurbs(b);int n=na.ControlPoints.Count;
        if(n!=nb.ControlPoints.Count||na.Degree!=nb.Degree||n>GraphEngine.MaxCollectionItems/2)
            throw new GraphException("Сечения линейчатого loft должны иметь одинаковый базис.","incompatible_curves");
        double[] NormalizeK(NurbsCurve3D c)=>NurbsCurve3D.NormalizeKnots(c.Knots.ToArray(),c.ControlPoints.Count,c.Degree,out _,out _);
        if(!NormalizeK(na).SequenceEqual(NormalizeK(nb)))throw new GraphException("Сечения имеют разные узловые векторы.","incompatible_curves");
        double wa=na.Weights.Max(),wb=nb.Weights.Max();
        var points=new Point3[2*n];var weights=new double[2*n];
        for(int i=0;i<n;i++)
        {
            double x=na.Weights[i]/wa,y=nb.Weights[i]/wb;
            if(x!=y)throw new GraphException("Сечения имеют непропорциональные рациональные веса.","incompatible_curves");
            points[2*i]=na.ControlPoints[i];points[2*i+1]=nb.ControlPoints[i];
            weights[2*i]=weights[2*i+1]=x;
        }
        return new NurbsSurface3D(n,2,points,weights,na.Knots,LinearKnots,na.Degree,1);
    }

    /// <summary>Exact tensor-product surface of revolution of a supported profile around an axis.
    /// Angular chart is piecewise quadratic rational, not angle-linear.</summary>
    public static NurbsSurface3D ByRevolve(Curve3D profile,Point3 axisOrigin,Vector3 axis,double sweepRad)
    {
        var n=ToNurbs(profile);var direction=axis.Normalized();GeometryTolerance.Finite(axisOrigin);
        var(angles,aw,knots)=AngularBasis(0,sweepRad);int nu=n.ControlPoints.Count,nv=aw.Length;
        if((long)nu*nv>GraphEngine.MaxCollectionItems)throw new GraphException("Слишком много контрольных точек вращения.","range_limit");
        var points=new Point3[nu*nv];var weights=new double[points.Length];double max=n.Weights.Max();
        for(int i=0;i<nu;i++)
        {
            var relative=Vector3.Between(axisOrigin,n.ControlPoints[i]);
            var axial=direction*relative.Dot(direction);var center=axial.AddTo(axisOrigin);
            var radial=relative-axial;var tangent=direction.Cross(radial);
            for(int j=0;j<nv;j++)
            {
                double angle=angles[j];
                var rotated=(radial*Math.Cos(angle)+tangent*Math.Sin(angle))/aw[j];
                points[i*nv+j]=rotated.AddTo(center);
                weights[i*nv+j]=(n.Weights[i]/max)*aw[j];
            }
            points[i*nv]=n.ControlPoints[i];
            if(Math.Abs(sweepRad)==2*Math.PI)points[i*nv+nv-1]=n.ControlPoints[i];
        }
        return new NurbsSurface3D(nu,nv,points,weights,n.Knots,knots,n.Degree,2);
    }

    /// <summary>Exact translational sweep on a straight path; preserves profile's world position at path start.</summary>
    public static NurbsSurface3D BySweep(Curve3D profile,Curve3D spine)
    {
        if(spine is not LineCurve3D l)throw Unsupported();
        return ByExtrude(profile,Vector3.Between(l.Start,l.End));
    }
}
