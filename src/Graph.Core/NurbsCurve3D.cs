using System;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;

namespace Graph.Core;

/// <summary>Rational B-spline, evaluated in homogeneous coordinates using de Boor.
/// Control points, positive rational weights, knot vector and degree are immutable snapshots.
/// Input knot domain [U[p], U[n+1]] is normalized to t=[0,1].</summary>
public sealed class NurbsCurve3D : Curve3D
{
    public IReadOnlyList<Point3> ControlPoints { get; }
    public IReadOnlyList<double> Weights { get; }
    public IReadOnlyList<double> Knots { get; }
    public int Degree { get; }
    public double KnotDomainStart { get; }
    public double KnotDomainEnd { get; }
    private readonly double[] _normalizedKnots;
    private readonly HPoint[] _control, _d1, _d2;
    private readonly double[] _knots1,_knots2;
    private readonly IReadOnlyList<double> _breaks;
    internal readonly record struct HPoint(double X,double Y,double Z,double W)
    {
        public static HPoint operator +(HPoint a,HPoint b)=>new(a.X+b.X,a.Y+b.Y,a.Z+b.Z,a.W+b.W);
        public static HPoint operator -(HPoint a,HPoint b)=>new(a.X-b.X,a.Y-b.Y,a.Z-b.Z,a.W-b.W);
        public static HPoint operator *(HPoint a,double b)=>new(a.X*b,a.Y*b,a.Z*b,a.W*b);
    }
    public NurbsCurve3D(IReadOnlyList<Point3> controlPoints,IReadOnlyList<double> weights,IReadOnlyList<double> knots,int degree)
    {
        int count=controlPoints.Count;
        if(count<2||count>GraphEngine.MaxCollectionItems||degree<1||degree>=count||degree>32)
            throw new GraphException("Число точек и степень NURBS вне допустимого диапазона (степень 1..32).","invalid_nurbs");
        if(weights.Count!=count||knots.Count!=count+degree+1)
            throw new GraphException("Количество весов или узлов вектора NURBS некорректно.","invalid_nurbs");
        var points=controlPoints.ToArray();foreach(var p in points)GeometryTolerance.Finite(p);
        var w=weights.ToArray();if(w.Any(x=>!double.IsFinite(x)||x<=0))throw new GraphException("Веса NURBS должны быть положительными и конечными.","invalid_nurbs");
        var k=knots.ToArray();
        _normalizedKnots=NormalizeKnots(k,count,degree,out double domainStart,out double domainEnd);
        KnotDomainStart=domainStart;KnotDomainEnd=domainEnd;
        ControlPoints=Array.AsReadOnly(points);Weights=Array.AsReadOnly(w);Knots=Array.AsReadOnly(k);Degree=degree;
        double maxWeight=w.Max();_control=new HPoint[count];
        for(int i=0;i<count;i++) {double weight=w[i]/maxWeight;if(weight==0)throw new GraphException("Слишком большой диапазон весов NURBS.","invalid_nurbs");
            _control[i]=new HPoint(points[i].X*weight,points[i].Y*weight,points[i].Z*weight,weight);}
        _d1=DerivativeControls(_control,_normalizedKnots,degree);
        _knots1=_normalizedKnots[1..^1];
        _d2=degree>1?DerivativeControls(_d1,_knots1,degree-1):Array.Empty<HPoint>();
        _knots2=degree>1?_knots1[1..^1]:Array.Empty<double>();
        _breaks=Array.AsReadOnly(_normalizedKnots.Where(x=>x>=0&&x<=1).Distinct().ToArray());
    }
    internal static double[] NormalizeKnots(double[] k,int count,int degree,out double domainStart,out double domainEnd)
    {
        if(count<2||degree<1||degree>=count||degree>32||k.Length!=count+degree+1)
            throw new GraphException("Недопустимые размеры узлового вектора NURBS.","invalid_nurbs");
        if(k.Any(x=>!double.IsFinite(x)))throw new GraphException("Узловой вектор должен быть конечным.","invalid_nurbs");
        for(int i=1;i<k.Length;i++)if(k[i]<k[i-1])throw new GraphException("Узловой вектор должен быть неубывающим.","invalid_nurbs");
        domainStart=k[degree];domainEnd=k[count];
        double domain=domainEnd-domainStart;
        if(!double.IsFinite(domain)||domain<=0)throw new GraphException("Параметрический диапазон NURBS пуст.","invalid_nurbs");
        double start=domainStart;var normalizedKnots=k.Select(x=>(x-start)/domain).ToArray();
        if(normalizedKnots.Any(x=>!double.IsFinite(x)))throw new GraphException("Слишком широкий узловой диапазон NURBS.","invalid_nurbs");
        int multiplicity=1;
        for(int i=1;i<k.Length;i++)
        {
            if(k[i]!=k[i-1]&&normalizedKnots[i]==normalizedKnots[i-1])
                throw new GraphException("Различные узлы NURBS неразличимы в нормализованном диапазоне.","invalid_nurbs");
            multiplicity=k[i]==k[i-1]?multiplicity+1:1;
            if(multiplicity>degree+1||(k[i]>domainStart&&k[i]<domainEnd&&multiplicity>degree))
                throw new GraphException("Кратность узла создаёт недопустимый разрыв кривой.","invalid_nurbs");
        }
        return normalizedKnots;
    }
    internal override IReadOnlyList<double> Breaks=>_breaks;
    internal static HPoint[] DerivativeControls(HPoint[] values,double[] knots,int p)
    {
        var derivative=new HPoint[values.Length-1];
        for(int i=0;i<derivative.Length;i++)
        {
            double den=knots[i+p+1]-knots[i+1];
            derivative[i]=den==0?default:(values[i+1]-values[i])*(p/den);
        }
        return derivative;
    }
    internal static int FindSpan(int count,double[] knots,int degree,double t)
    {
        int n=count-1;
        if(t>=knots[n+1])return n;
        int low=degree,high=n+1;
        while(high-low>1){int middle=(low+high)/2;if(t<knots[middle])high=middle;else low=middle;}
        return low;
    }
    internal static HPoint EvaluateSpan(HPoint[] d,double[] knots,int degree,int span,double t)
    {
        for(int r=1;r<=degree;r++)
        for(int j=degree;j>=r;j--)
        {
            int i=span-degree+j;
            double den=knots[i+degree-r+1]-knots[i];
            double alpha=den==0?0:(t-knots[i])/den;
            d[j]=d[j-1]*(1-alpha)+d[j]*alpha;
        }
        return d[degree];
    }
    internal static HPoint Evaluate(HPoint[] values,double[] knots,int degree,double t)
    {
        int span=FindSpan(values.Length,knots,degree,t);
        var d=new HPoint[degree+1];
        Array.Copy(values,span-degree,d,0,d.Length);
        return EvaluateSpan(d,knots,degree,span,t);
    }
    private (Point3 Point,Vector3 First,Vector3 Second) Jet(double t,int order)
    {
        Parameter(t);var h=Evaluate(_control,_normalizedKnots,Degree,t);
        if(!double.IsFinite(h.W)||h.W<=0)throw new GraphException("Вырожденный рациональный знаменатель NURBS.","invalid_nurbs");
        var point=GeometryTolerance.Finite(new Point3(h.X/h.W,h.Y/h.W,h.Z/h.W));
        if(order==0)return(point,default,default);
        var hd=Evaluate(_d1,_knots1,Degree-1,t);
        var c=new Vector3(point.X,point.Y,point.Z);
        var d1=GeometryTolerance.Finite((new Vector3(hd.X,hd.Y,hd.Z)-c*hd.W)/h.W);
        if(order==1)return(point,d1,default);
        var hdd=Degree>1?Evaluate(_d2,_knots2,Degree-2,t):default;
        var d2=GeometryTolerance.Finite((new Vector3(hdd.X,hdd.Y,hdd.Z)-d1*(2*hd.W)-c*hdd.W)/h.W);
        return(point,d1,d2);
    }
    public override Point3 PointAt(double t)=>Jet(t,0).Point;
    public override Vector3 DerivativeAt(double t)=>Jet(t,1).First;
    public override Vector3 SecondDerivativeAt(double t)=>Jet(t,2).Second;
    internal override string ContentKey() =>
        "N["+Degree.ToString(CultureInfo.InvariantCulture)+";"+string.Join("|",ControlPoints.Select(KeyPoint))+";"+
        string.Join(",",Weights.Select(x=>x.ToString("R",CultureInfo.InvariantCulture)))+";"+
        string.Join(",",Knots.Select(x=>x.ToString("R",CultureInfo.InvariantCulture)))+"]";
    public override string ToString()=>$"NurbsCurve3D({ControlPoints.Count} control points, degree={Degree})";
}
