using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Graph.Core;

/// <summary>Immutable parametric 3D curve. t is normalized to [0,1], derivatives are with respect to t.
/// These values are not CAD export candidates. Tessellate explicitly to obtain a display polyline.</summary>
public abstract class Curve3D
{
    internal Curve3D() {}
    public const int MaxSegments = GraphEngine.MaxCollectionItems - 1;
    internal virtual IReadOnlyList<double> Breaks { get; } = Array.AsReadOnly(new[]{0.0,1.0});
    internal virtual double? ConstantSpeed => null;
    internal abstract string ContentKey();
    internal static string KeyPoint(Point3 p)=>FormattableString.Invariant($"{p.X:R},{p.Y:R},{p.Z:R}");
    internal static string KeyVector(Vector3 v)=>FormattableString.Invariant($"{v.X:R},{v.Y:R},{v.Z:R}");
    internal static double Parameter(double t) => double.IsFinite(t) && t >= 0 && t <= 1 ? t :
        throw new GraphException("Параметр кривой должен быть в диапазоне [0,1].", "invalid_parameter");
    public abstract Point3 PointAt(double t);
    public abstract Vector3 DerivativeAt(double t);
    public abstract Vector3 SecondDerivativeAt(double t);
    public Vector3 TangentAt(double t) => DerivativeAt(Parameter(t)).Normalized();
    public Vector3 NormalAt(double t)
    {
        var tangent = TangentAt(t); var acceleration = SecondDerivativeAt(t);
        var normal = acceleration - tangent * acceleration.Dot(tangent);
        if (normal.Length == 0) throw new GraphException("Нормаль Френе не определена при нулевой кривизне.", "undefined_frame");
        return normal.Normalized();
    }
    public CoordinateSystem FrameAt(double t) => CoordinateSystem.ByOriginVectors(PointAt(t),TangentAt(t),NormalAt(t));
    public double CurvatureAt(double t)
    {
        var d = DerivativeAt(Parameter(t)); double speed = d.Length;
        if (!double.IsFinite(speed) || speed == 0) throw new GraphException("Касательная вырождена.", "undefined_frame");
        // |d × d2| / |d|³; normalize to avoid overflow for large coordinates.
        return GeometryTolerance.Finite(d.Normalized().Cross(SecondDerivativeAt(t)/speed).Length/speed);
    }
    public double Length(double tolerance = GeometryTolerance.Linear, CancellationToken cancellationToken = default) =>
        CurveAnalysis.Length(this,1,tolerance,new CurveBudget(cancellationToken));
    public Point3 PointAtLength(double length, double tolerance = GeometryTolerance.Linear, CancellationToken cancellationToken = default)
    {
        var budget = new CurveBudget(cancellationToken);
        double total = CurveAnalysis.Length(this,1,tolerance,budget);
        return PointAt(CurveAnalysis.ParameterAtLength(this,length,total,tolerance,budget));
    }
    public IReadOnlyList<Point3> DivideByCount(int count, double tolerance = GeometryTolerance.Linear, CancellationToken cancellationToken = default)
    {
        if (count < 1 || count > MaxSegments) throw new GraphException("Число интервалов кривой вне допустимого диапазона.", "range_limit");
        var budget = new CurveBudget(cancellationToken); double total=CurveAnalysis.Length(this,1,tolerance,budget);
        var points=new Point3[count+1];
        points[0]=PointAt(0); points[count]=PointAt(1);
        for (int i=1;i<count;i++) points[i]=PointAt(CurveAnalysis.ParameterAtLength(this,total*((double)i/count),total,tolerance,budget));
        return Array.AsReadOnly(points);
    }
    public IReadOnlyList<Point3> DivideByLength(double spacing, double tolerance = GeometryTolerance.Linear, CancellationToken cancellationToken = default)
    {
        if (!double.IsFinite(spacing) || spacing<=0) throw new GraphException("Шаг длины должен быть положительным.", "invalid_distance");
        var budget=new CurveBudget(cancellationToken); double total=CurveAnalysis.Length(this,1,tolerance,budget);
        double intervals=Math.Ceiling(total/spacing);
        if (!double.IsFinite(intervals)||intervals>MaxSegments) throw new GraphException("Слишком много интервалов кривой.", "range_limit");
        var points=new List<Point3>{PointAt(0)};
        for(int i=1;i<intervals;i++)
        {
            double s=spacing*i;
            if (s>=total) break;
            points.Add(PointAt(CurveAnalysis.ParameterAtLength(this,s,total,tolerance,budget)));
        }
        points.Add(PointAt(1)); return points.AsReadOnly();
    }
    public ClosestCurvePoint ClosestPointTo(Point3 point, CancellationToken cancellationToken=default) =>
        CurveAnalysis.Closest(this,GeometryTolerance.Finite(point),new CurveBudget(cancellationToken));
    public bool IsClosed(double tolerance=GeometryTolerance.Linear) =>
        GeometryOps.Distance3(PointAt(0),PointAt(1))<=CurveAnalysis.Tolerance(tolerance);
    public Curve3D Reverse() => new RestrictedCurve3D(this,1,0);
    public Curve3D Trim(double start,double end)
    {
        Parameter(start); Parameter(end);
        if(start>=end) throw new GraphException("Интервал обрезки пуст или обращён.", "invalid_parameter");
        return new RestrictedCurve3D(this,start,end);
    }
    public IReadOnlyList<Curve3D> Split(double t)
    {
        Parameter(t); if(t==0||t==1) throw new GraphException("Разрез должен быть внутри кривой.", "invalid_parameter");
        return Array.AsReadOnly(new[]{Trim(0,t),Trim(t,1)});
    }
    public Polyline3 Tessellate(int segments,string id,CancellationToken cancellationToken=default)
    {
        if(segments<1 || segments>MaxSegments || (segments<3 && PointAt(0)==PointAt(1))) throw new GraphException("Число сегментов вне допустимого диапазона.", "range_limit");
        var points=new Point3[segments+1];
        for(int i=0;i<=segments;i++) { cancellationToken.ThrowIfCancellationRequested(); points[i]=PointAt((double)i/segments); }
        return new Polyline3(id,Array.AsReadOnly(points),false);
    }
}

public sealed class LineCurve3D : Curve3D
{
    public Point3 Start { get; }
    public Point3 End { get; }
    private readonly Vector3 _direction;
    private readonly double _length;
    public LineCurve3D(Point3 start,Point3 end)
    {
        Start=GeometryTolerance.Finite(start); End=GeometryTolerance.Finite(end);
        _direction=Vector3.Between(start,end);
        _length=_direction.Length;
        if(!double.IsFinite(_length)||_length==0) throw new GraphException("Нулевая или неконечная длина прямой.", "zero_length");
    }
    internal override double? ConstantSpeed=>_length;
    public override Point3 PointAt(double t) { Parameter(t); return t==1?End:(_direction*t).AddTo(Start); }
    public override Vector3 DerivativeAt(double t) { Parameter(t); return _direction; }
    public override Vector3 SecondDerivativeAt(double t) { Parameter(t); return default; }
    internal override string ContentKey()=>$"L[{KeyPoint(Start)};{KeyPoint(End)}]";
    public override string ToString()=>$"LineCurve3D({Start}→{End})";
}

/// <summary>Exact trigonometric parametric conic segment in an orthonormal frame:
/// C = O + a cos(theta) X + b sin(theta) Y, theta = start+sweep*t.</summary>
public abstract class ConicCurve3D : Curve3D
{
    public CoordinateSystem Frame { get; }
    public double RadiusX { get; }
    public double RadiusY { get; }
    public double StartAngleRad { get; }
    public double SweepRad { get; }

    private protected ConicCurve3D(CoordinateSystem frame,double radiusX,double radiusY,double startAngleRad,double sweepRad)
    {
        Frame=CoordinateSystem.ByOriginVectors(frame.Origin,frame.XAxis,frame.YAxis);
        if(!double.IsFinite(radiusX)||!double.IsFinite(radiusY)||radiusX<=0||radiusY<=0)
            throw new GraphException("Радиусы кривой должны быть конечными и положительными.", "invalid_radius");
        if(!double.IsFinite(startAngleRad)||!double.IsFinite(sweepRad)||sweepRad==0||Math.Abs(sweepRad)>2*Math.PI)
            throw new GraphException("Угловой диапазон должен быть ненулевым и не более одного оборота.", "invalid_angle");
        RadiusX=radiusX; RadiusY=radiusY; StartAngleRad=startAngleRad%(2*Math.PI); SweepRad=sweepRad;
    }
    private double Angle(double t)=>StartAngleRad+SweepRad*Parameter(t);
    private static (double C,double S) SinCos(double angle)
    {
        double a=angle%(2*Math.PI);
        if(a==0)return(1,0);
        if(a==Math.PI/2||a==-3*Math.PI/2)return(0,1);
        if(a==Math.PI||a==-Math.PI)return(-1,0);
        if(a==-Math.PI/2||a==3*Math.PI/2)return(0,-1);
        return(Math.Cos(a),Math.Sin(a));
    }
    public override Point3 PointAt(double t)
    {
        var (c,s)=SinCos(Angle(t));
        return (Frame.XAxis*(RadiusX*c)+Frame.YAxis*(RadiusY*s)).AddTo(Frame.Origin);
    }
    public override Vector3 DerivativeAt(double t)
    {
        var(c,s)=SinCos(Angle(t));
        return (Frame.XAxis*(-RadiusX*s)+Frame.YAxis*(RadiusY*c))*SweepRad;
    }
    public override Vector3 SecondDerivativeAt(double t)
    {
        var(c,s)=SinCos(Angle(t));
        return (Frame.XAxis*(-RadiusX*c)+Frame.YAxis*(-RadiusY*s))*(SweepRad*SweepRad);
    }
    internal bool TryParameterForAngle(double radians,out double t)
    {
        double distance=(SweepRad>0?radians-StartAngleRad:StartAngleRad-radians)%(2*Math.PI);
        if(distance<0)distance+=2*Math.PI;
        double span=Math.Abs(SweepRad);
        if(distance>span+1e-12)
        {
            if(2*Math.PI-distance<=1e-12)distance=0;
            else {t=0;return false;}
        }
        t=Math.Clamp(distance/span,0,1);return true;
    }
    internal override string ContentKey()=>FormattableString.Invariant($"{GetType().Name}[{KeyPoint(Frame.Origin)};{KeyVector(Frame.XAxis)};{KeyVector(Frame.YAxis)};{RadiusX:R};{RadiusY:R};{StartAngleRad:R};{SweepRad:R}]");
    internal (double X,double Y,double Z) Local(Point3 point)
    {
        var v=Vector3.Between(Frame.Origin,point);
        return (v.Dot(Frame.XAxis),v.Dot(Frame.YAxis),v.Dot(Frame.ZAxis));
    }
}

public sealed class CircleCurve3D : ConicCurve3D
{
    public double Radius=>RadiusX;
    public CircleCurve3D(CoordinateSystem frame,double radius):base(frame,radius,radius,0,2*Math.PI){}
    internal override double? ConstantSpeed=>GeometryTolerance.Finite(Radius*2*Math.PI);
    public override string ToString()=>FormattableString.Invariant($"CircleCurve3D({Frame.Origin}, r={Radius:R})");
}
public sealed class ArcCurve3D : ConicCurve3D
{
    public double Radius=>RadiusX;
    public ArcCurve3D(CoordinateSystem frame,double radius,double startAngleRad,double sweepRad)
        :base(frame,radius,radius,startAngleRad,sweepRad){}
    internal override double? ConstantSpeed=>GeometryTolerance.Finite(Radius*Math.Abs(SweepRad));

    public static ArcCurve3D ByThreePoints(Point3 start,Point3 mid,Point3 end)
    {
        var a=Vector3.Between(start,mid);var b=Vector3.Between(start,end);
        double scale=Math.Max(a.Length,b.Length);
        if(!double.IsFinite(scale)||scale==0)throw new GraphException("Вырожденная дуга.","invalid_arc");
        var aa=a/scale;var bb=b/scale;var n=aa.Cross(bb);
        double n2=n.Dot(n);
        if(n2<=1e-24)throw new GraphException("Точки дуги коллинеарны.","invalid_arc");
        var centerVector=(n.Cross(aa)*bb.Dot(bb)+bb.Cross(n)*aa.Dot(aa))*(0.5/n2);
        // For A=(1,0), B=(0,1), n=Z the circumcenter is (0.5,0.5).
        var center=(centerVector*scale).AddTo(start);
        var u=Vector3.Between(center,start);
        double radius=u.Length;
        var frame=CoordinateSystem.ByOriginVectors(center,u,n.Normalized().Cross(u.Normalized()));
        double Angle(Point3 p)
        {
            var v=Vector3.Between(center,p);
            double a0=Math.Atan2(v.Dot(frame.YAxis),v.Dot(frame.XAxis));
            return a0<0?a0+2*Math.PI:a0;
        }
        double middle=Angle(mid),last=Angle(end);
        if(last<=1e-12||Math.Abs(middle-last)<=1e-12||middle<=1e-12)
            throw new GraphException("Точки дуги не различимы.","invalid_arc");
        double sweep=middle<last?last:last-2*Math.PI;
        return new ArcCurve3D(frame,radius,0,sweep);
    }
    public static ArcCurve3D ByStartTangentEnd(Point3 start,Vector3 tangent,Point3 end)
    {
        var direction=tangent.Normalized();var chord=Vector3.Between(start,end);
        double length=chord.Length;
        if(!double.IsFinite(length)||length==0)throw new GraphException("Вырожденная дуга.","invalid_arc");
        var n=direction.Cross(chord.Normalized());
        if(n.Length<=GeometryTolerance.Angular)throw new GraphException("Касательная и хорда коллинеарны.","invalid_arc");
        var side=n.Normalized().Cross(direction).Normalized();
        double radius=GeometryTolerance.Finite(length/(2*chord.Normalized().Dot(side)));
        var center=(side*radius).AddTo(start);
        var frame=CoordinateSystem.ByOriginVectors(center,-side,direction);
        var final=Vector3.Between(center,end);
        double sweep=Math.Atan2(final.Dot(frame.YAxis),final.Dot(frame.XAxis));
        if(sweep<=0)sweep+=2*Math.PI;
        return new ArcCurve3D(frame,radius,0,sweep);
    }
    public override string ToString()=>FormattableString.Invariant($"ArcCurve3D({Frame.Origin}, r={Radius:R}, sweep={SweepRad:R})");
}

public sealed class EllipseCurve3D : ConicCurve3D
{
    public EllipseCurve3D(CoordinateSystem frame,double radiusX,double radiusY):base(frame,radiusX,radiusY,0,2*Math.PI){}
    public override string ToString()=>FormattableString.Invariant($"EllipseCurve3D({Frame.Origin}, a={RadiusX:R}, b={RadiusY:R})");
}

internal sealed class RestrictedCurve3D : Curve3D
{
    private readonly Curve3D _basis;
    internal Curve3D Basis => _basis;
    private readonly double _a,_b;
    private readonly IReadOnlyList<double> _breaks;
    internal RestrictedCurve3D(Curve3D basis,double a,double b)
    {
        _basis=basis;_a=a;_b=b;
        var breaks=basis.Breaks.Where(t=>t>Math.Min(a,b)&&t<Math.Max(a,b)).Select(t=>(t-a)/(b-a)).Append(0).Append(1).OrderBy(t=>t).ToArray();
        _breaks=Array.AsReadOnly(breaks);
    }
    internal override IReadOnlyList<double> Breaks=>_breaks;
    internal override double? ConstantSpeed=>_basis.ConstantSpeed is double speed?speed*Math.Abs(_b-_a):null;
    private double Map(double t){Parameter(t);return t==0?_a:t==1?_b:_a+(_b-_a)*t;}
    public override Point3 PointAt(double t)=>_basis.PointAt(Map(t));
    public override Vector3 DerivativeAt(double t)=>_basis.DerivativeAt(Map(t))*(_b-_a);
    public override Vector3 SecondDerivativeAt(double t)=>_basis.SecondDerivativeAt(Map(t))*((_b-_a)*(_b-_a));
    internal override string ContentKey()=>FormattableString.Invariant($"R[{_a:R};{_b:R};{_basis.ContentKey()}]");
    public override string ToString()=>FormattableString.Invariant($"RestrictedCurve3D({_basis}, {_a:R}→{_b:R})");
}

public sealed class PolyCurve3D : Curve3D
{
    public IReadOnlyList<Curve3D> Curves{get;}
    private readonly IReadOnlyList<double> _breaks;
    public PolyCurve3D(IEnumerable<Curve3D> curves,double tolerance=GeometryTolerance.Linear)
    {
        CurveAnalysis.Tolerance(tolerance);
        var values=curves.Take(MaxSegments+1).ToArray();
        if(values.Length<1||values.Length>MaxSegments||values.Any(c=>c==null))throw new GraphException("Недопустимое число частей PolyCurve.","range_limit");
        for(int i=1;i<values.Length;i++)
            if(GeometryOps.Distance3(values[i-1].PointAt(1),values[i].PointAt(0))>tolerance)
                throw new GraphException("Части PolyCurve не соединены в пределах допуска.","disconnected_curve");
        Curves=Array.AsReadOnly(values);
        _breaks=Array.AsReadOnly(values.SelectMany((c,i)=>c.Breaks.Select(t=>(i+t)/values.Length)).Distinct().OrderBy(t=>t).ToArray());
        if(_breaks.Count>GraphEngine.MaxCollectionItems)throw new GraphException("Слишком много интервалов PolyCurve.","range_limit");
    }
    internal override IReadOnlyList<double> Breaks=>_breaks;
    private (Curve3D Curve,double Local) At(double t)
    {
        Parameter(t);if(t==1)return(Curves[^1],1);
        double s=t*Curves.Count;int i=Math.Min(Curves.Count-1,(int)s);return(Curves[i],s-i);
    }
    public override Point3 PointAt(double t){var(c,u)=At(t);return c.PointAt(u);}
    public override Vector3 DerivativeAt(double t){var(c,u)=At(t);return c.DerivativeAt(u)*Curves.Count;}
    public override Vector3 SecondDerivativeAt(double t){var(c,u)=At(t);return c.SecondDerivativeAt(u)*((double)Curves.Count*Curves.Count);}
    internal override string ContentKey()=>"P["+string.Join(";",Curves.Select(c=>c.ContentKey()))+"]";
    public override string ToString()=>$"PolyCurve3D({Curves.Count})";
}
