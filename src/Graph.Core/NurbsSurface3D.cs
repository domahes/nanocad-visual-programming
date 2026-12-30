using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using HPoint=Graph.Core.NurbsCurve3D.HPoint;

namespace Graph.Core;

public readonly record struct SurfaceCurvature(double Gaussian,double Mean);
public readonly record struct SurfaceDerivatives(Point3 Point,Vector3 Du,Vector3 Dv,Vector3 Duu,Vector3 Duv,Vector3 Dvv);

/// <summary>Exact tensor-product rational B-spline surface. The control net is U-major:
/// index u*CountV+v. Both knot domains are normalized to [0,1].</summary>
public sealed class NurbsSurface3D
{
    public int CountU{get;} public int CountV{get;} public int DegreeU{get;} public int DegreeV{get;}
    public IReadOnlyList<Point3> ControlPoints{get;}
    public IReadOnlyList<double> Weights{get;}
    public IReadOnlyList<double> KnotsU{get;} public IReadOnlyList<double> KnotsV{get;}
    private readonly HGrid _h,_du,_dv,_duv;
    private readonly HGrid? _duu,_dvv;

    private sealed class HGrid
    {
        internal HPoint[,] Values{get;}
        internal double[] U{get;} internal double[] V{get;}
        internal int Pu{get;} internal int Pv{get;}
        internal int Nu=>Values.GetLength(0);internal int Nv=>Values.GetLength(1);
        internal HGrid(HPoint[,] values,double[] u,double[] v,int pu,int pv)=>(Values,U,V,Pu,Pv)=(values,u,v,pu,pv);
        internal HPoint Eval(double u,double v)
        {
            int su=NurbsCurve3D.FindSpan(Nu,U,Pu,u),sv=NurbsCurve3D.FindSpan(Nv,V,Pv,v);
            var a=new HPoint[Pu+1];var row=new HPoint[Pv+1];
            for(int i=0;i<=Pu;i++)
            {
                for(int j=0;j<=Pv;j++)row[j]=Values[su-Pu+i,sv-Pv+j];
                a[i]=NurbsCurve3D.EvaluateSpan(row,V,Pv,sv,v);
            }
            return NurbsCurve3D.EvaluateSpan(a,U,Pu,su,u);
        }
        internal HGrid DifferentiateU()
        {
            var output=new HPoint[Nu-1,Nv];var column=new HPoint[Nu];
            for(int j=0;j<Nv;j++)
            {
                for(int i=0;i<Nu;i++)column[i]=Values[i,j];
                var d=NurbsCurve3D.DerivativeControls(column,U,Pu);
                for(int i=0;i<Nu-1;i++)output[i,j]=d[i];
            }
            return new HGrid(output,U[1..^1],V,Pu-1,Pv);
        }
        internal HGrid DifferentiateV()
        {
            var output=new HPoint[Nu,Nv-1];var row=new HPoint[Nv];
            for(int i=0;i<Nu;i++)
            {
                for(int j=0;j<Nv;j++)row[j]=Values[i,j];
                var d=NurbsCurve3D.DerivativeControls(row,V,Pv);
                for(int j=0;j<Nv-1;j++)output[i,j]=d[j];
            }
            return new HGrid(output,U,V[1..^1],Pu,Pv-1);
        }
    }

    public NurbsSurface3D(int countU,int countV,IReadOnlyList<Point3> controlPoints,IReadOnlyList<double> weights,
        IReadOnlyList<double> knotsU,IReadOnlyList<double> knotsV,int degreeU,int degreeV)
    {
        if(countU<2||countV<2||(long)countU*countV>GraphEngine.MaxCollectionItems||
            controlPoints.Count!=(long)countU*countV||weights.Count!=controlPoints.Count)
            throw new GraphException("Недопустимые размеры контрольной сетки NURBS.","invalid_nurbs");
        CountU=countU;CountV=countV;DegreeU=degreeU;DegreeV=degreeV;
        var ku=knotsU.ToArray();var kv=knotsV.ToArray();
        var u=NurbsCurve3D.NormalizeKnots(ku,countU,degreeU,out _,out _);
        var v=NurbsCurve3D.NormalizeKnots(kv,countV,degreeV,out _,out _);
        var p=controlPoints.ToArray();foreach(var point in p)GeometryTolerance.Finite(point);
        var w=weights.ToArray();
        if(w.Any(x=>!double.IsFinite(x)||x<=0))throw new GraphException("Веса поверхности должны быть положительными и конечными.","invalid_nurbs");
        KnotsU=Array.AsReadOnly(ku);KnotsV=Array.AsReadOnly(kv);ControlPoints=Array.AsReadOnly(p);Weights=Array.AsReadOnly(w);
        double max=w.Max();var grid=new HPoint[countU,countV];
        for(int i=0;i<countU;i++)for(int j=0;j<countV;j++)
        {
            int index=i*countV+j;double weight=w[index]/max;
            if(weight==0)throw new GraphException("Слишком большой диапазон весов поверхности.","invalid_nurbs");
            grid[i,j]=new HPoint(p[index].X*weight,p[index].Y*weight,p[index].Z*weight,weight);
        }
        _h=new HGrid(grid,u,v,degreeU,degreeV);
        _du=_h.DifferentiateU();_dv=_h.DifferentiateV();_duv=_du.DifferentiateV();
        _duu=degreeU>1?_du.DifferentiateU():null;
        _dvv=degreeV>1?_dv.DifferentiateV():null;
    }

    private static Vector3 XYZ(HPoint h)=>new(h.X,h.Y,h.Z);
    private static Point3 Rational(HPoint h)
    {
        if(!double.IsFinite(h.W)||h.W<=0)throw new GraphException("Вырожденный рациональный знаменатель поверхности.","invalid_nurbs");
        return GeometryTolerance.Finite(new Point3(h.X/h.W,h.Y/h.W,h.Z/h.W));
    }
    private static void Parameters(double u,double v){Curve3D.Parameter(u);Curve3D.Parameter(v);}
    public Point3 PointAtUV(double u,double v){Parameters(u,v);return Rational(_h.Eval(u,v));}

    private SurfaceDerivatives Jet(double u,double v,bool second)
    {
        Parameters(u,v);var h=_h.Eval(u,v);var point=Rational(h);var p=new Vector3(point.X,point.Y,point.Z);
        var hu=_du.Eval(u,v);var hv=_dv.Eval(u,v);
        var du=(XYZ(hu)-p*hu.W)/h.W;var dv=(XYZ(hv)-p*hv.W)/h.W;
        if(!second)return new(point,du,dv,default,default,default);
        var huu=_duu?.Eval(u,v)??default;var hvv=_dvv?.Eval(u,v)??default;var huv=_duv.Eval(u,v);
        var duu=(XYZ(huu)-du*(2*hu.W)-p*huu.W)/h.W;
        var dvv=(XYZ(hvv)-dv*(2*hv.W)-p*hvv.W)/h.W;
        var duv=(XYZ(huv)-du*hv.W-dv*hu.W-p*huv.W)/h.W;
        return new(point,du,dv,duu,duv,dvv);
    }

    public SurfaceDerivatives DerivativesAtUV(double u,double v)=>Jet(u,v,true);
    private static Vector3 Normal(Vector3 du,Vector3 dv)
    {
        var cross=du.Normalized().Cross(dv.Normalized());
        if(cross.Length<=GeometryTolerance.Angular)throw new GraphException("Вырожденная параметризация поверхности.","undefined_normal");
        return cross.Normalized();
    }
    public Vector3 NormalAtUV(double u,double v){var d=Jet(u,v,false);return Normal(d.Du,d.Dv);}
    public SurfaceCurvature CurvatureAtUV(double u,double v)
    {
        var d=Jet(u,v,true);var normal=Normal(d.Du,d.Dv);
        double a=d.Du.Length,b=d.Dv.Length;
        if(!double.IsFinite(a)||!double.IsFinite(b)||a==0||b==0)throw new GraphException("Вырожденная параметризация поверхности.","undefined_normal");
        double cos=d.Du.Normalized().Dot(d.Dv.Normalized());
        double den=1-cos*cos;
        if(den<=1e-15)throw new GraphException("Вырожденная метрика поверхности.","undefined_normal");
        // Divide by lengths sequentially to avoid squaring large tangent magnitudes.
        double e=normal.Dot(d.Duu)/a/a,f=normal.Dot(d.Duv)/a/b,g=normal.Dot(d.Dvv)/b/b;
        return new(GeometryTolerance.Finite((e*g-f*f)/den),GeometryTolerance.Finite((e-2*cos*f+g)/(2*den)));
    }

    /// <summary>Fix U, retain the exact NURBS basis along V.</summary>
    public NurbsCurve3D IsoCurveU(double u)
    {
        Curve3D.Parameter(u);
        var points=new Point3[CountV];var weights=new double[CountV];var column=new HPoint[CountU];
        for(int j=0;j<CountV;j++)
        {
            for(int i=0;i<CountU;i++)column[i]=_h.Values[i,j];
            var h=NurbsCurve3D.Evaluate(column,_h.U,DegreeU,u);
            points[j]=Rational(h);weights[j]=h.W;
        }
        return new NurbsCurve3D(points,weights,KnotsV,DegreeV);
    }
    /// <summary>Fix V, retain the exact NURBS basis along U.</summary>
    public NurbsCurve3D IsoCurveV(double v)
    {
        Curve3D.Parameter(v);
        var points=new Point3[CountU];var weights=new double[CountU];var row=new HPoint[CountV];
        for(int i=0;i<CountU;i++)
        {
            for(int j=0;j<CountV;j++)row[j]=_h.Values[i,j];
            var h=NurbsCurve3D.Evaluate(row,_h.V,DegreeV,v);
            points[i]=Rational(h);weights[i]=h.W;
        }
        return new NurbsCurve3D(points,weights,KnotsU,DegreeU);
    }

    private Point3[] Grid(int nu,int nv,CancellationToken cancellationToken)
    {
        long n=((long)nu+1)*(nv+1L);
        if(nu<1||nv<1||n>GraphEngine.MaxCollectionItems||
            n*(DegreeU+1L)*(DegreeV+1L)*(DegreeV+1L)>25_000_000)
            throw new GraphException("Превышен бюджет UV-панелизации.","curve_budget");
        var points=new Point3[(int)n];
        for(int i=0;i<=nu;i++)for(int j=0;j<=nv;j++)
        {
            cancellationToken.ThrowIfCancellationRequested();points[i*(nv+1)+j]=PointAtUV((double)i/nu,(double)j/nv);
        }
        return points;
    }

    public (IReadOnlyList<Point3> Points,IReadOnlyList<uint> Indices) Tessellate(int uSegments,int vSegments,CancellationToken cancellationToken=default)
    {
        var points=Grid(uSegments,vSegments,cancellationToken);
        var indices=new List<uint>(uSegments*vSegments*6);int stride=vSegments+1;
        for(int i=0;i<uSegments;i++)for(int j=0;j<vSegments;j++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            uint a=(uint)(i*stride+j),b=(uint)((i+1)*stride+j),c=b+1,d=a+1;
            indices.Add(a);indices.Add(b);indices.Add(c);indices.Add(a);indices.Add(c);indices.Add(d);
        }
        return(Array.AsReadOnly(points),indices.AsReadOnly());
    }

    /// <summary>Explicit sampled wire panels, not exact trimmed B-Rep faces.</summary>
    public IReadOnlyList<object> Panelize(int uSegments,int vSegments,bool triangles,string id,CancellationToken cancellationToken=default)
    {
        var points=Grid(uSegments,vSegments,cancellationToken);
        if((long)uSegments*vSegments*(triangles?2:1)>GraphEngine.MaxCollectionItems)
            throw new GraphException("Слишком много UV-панелей.","range_limit");
        var output=new List<object>();int stride=vSegments+1;
        for(int i=0;i<uSegments;i++)for(int j=0;j<vSegments;j++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var a=points[i*stride+j];var b=points[(i+1)*stride+j];var c=points[(i+1)*stride+j+1];var d=points[i*stride+j+1];
            string prefix=$"{id}_{i}_{j}";
            if(triangles)
            {
                output.Add(new Polyline3(prefix+"_0",Array.AsReadOnly(new[]{a,b,c}),true));
                output.Add(new Polyline3(prefix+"_1",Array.AsReadOnly(new[]{a,c,d}),true));
            }
            else output.Add(new Polyline3(prefix,Array.AsReadOnly(new[]{a,b,c,d}),true));
        }
        return output.AsReadOnly();
    }

    internal string ContentKey()=>FormattableString.Invariant($"Surface[{CountU},{CountV},{DegreeU},{DegreeV};")+
        string.Join("|",ControlPoints.Select(Curve3D.KeyPoint))+";"+
        string.Join(",",Weights.Select(x=>x.ToString("R",System.Globalization.CultureInfo.InvariantCulture)))+";"+
        string.Join(",",KnotsU.Select(x=>x.ToString("R",System.Globalization.CultureInfo.InvariantCulture)))+";"+
        string.Join(",",KnotsV.Select(x=>x.ToString("R",System.Globalization.CultureInfo.InvariantCulture)))+"]";
    public override string ToString()=>$"NurbsSurface3D({CountU}×{CountV}, degree {DegreeU}×{DegreeV})";
}
