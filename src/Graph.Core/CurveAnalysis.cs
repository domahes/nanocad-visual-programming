using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Graph.Core;

internal sealed class CurveBudget
{
    private int _remaining = 100_000;
    private readonly CancellationToken _cancellation;
    internal CurveBudget(CancellationToken cancellation) => _cancellation=cancellation;
    internal void Step()
    {
        _cancellation.ThrowIfCancellationRequested();
        if(--_remaining<0)throw new GraphException("Исчерпан вычислительный бюджет анализа кривой.","curve_budget");
    }
}

public readonly record struct ClosestCurvePoint(Point3 Point,double Parameter,double Distance,bool Analytical);

internal static class CurveAnalysis
{
    internal static double Tolerance(double tolerance)=>double.IsFinite(tolerance)&&tolerance>0?tolerance:
        throw new GraphException("Допуск должен быть конечным и положительным.","invalid_tolerance");

    // Open Gauss-Legendre quadrature avoids sampling singular derivatives at knot boundaries.
    private static readonly double[] X5={0,-0.5384693101056831,0.5384693101056831,-0.9061798459386640,0.9061798459386640};
    private static readonly double[] W5={0.5688888888888889,0.4786286704993665,0.4786286704993665,0.2369268850561891,0.2369268850561891};
    private static readonly double[] X3={0,-0.7745966692414834,0.7745966692414834};
    private static readonly double[] W3={0.8888888888888889,0.5555555555555556,0.5555555555555556};
    internal static double Length(Curve3D curve,double end,double tolerance,CurveBudget budget)
    {
        Curve3D.Parameter(end);Tolerance(tolerance);budget.Step();
        if(curve.ConstantSpeed is double speed)return GeometryTolerance.Finite(speed*end);
        if(end==0)return 0;
        double sum=0;
        for(int i=1;i<curve.Breaks.Count;i++)
        {
            double a=curve.Breaks[i-1],b=Math.Min(end,curve.Breaks[i]);
            if(b>a)sum+=Integrate(a,b,tolerance*(b-a)/end,0);
            if(b>=end)break;
        }
        return GeometryTolerance.Finite(sum);

        double Rule(double a,double b,double[] xs,double[] ws)
        {
            double center=a+(b-a)/2,half=(b-a)/2,sum0=0;
            for(int i=0;i<xs.Length;i++)
            {
                budget.Step();
                sum0+=GeometryTolerance.Finite(curve.DerivativeAt(center+half*xs[i]).Length)*ws[i];
            }
            return GeometryTolerance.Finite(sum0*half);
        }
        double Integrate(double a,double b,double error,int depth)
        {
            double high=Rule(a,b,X5,W5),low=Rule(a,b,X3,W3);
            if(Math.Abs(high-low)<=error)return high;
            if(depth>=24||a+(b-a)/2==a||a+(b-a)/2==b)
                throw new GraphException("Заданный допуск длины не достигнут.","curve_tolerance");
            double mid=(a+b)/2;
            return GeometryTolerance.Finite(Integrate(a,mid,error/2,depth+1)+Integrate(mid,b,error/2,depth+1));
        }
    }

    internal static double ParameterAtLength(Curve3D curve,double length,double total,double tolerance,CurveBudget budget)
    {
        budget.Step();Tolerance(tolerance);
        if(!double.IsFinite(length)||length<0||length>total+tolerance)
            throw new GraphException("Расстояние должно быть в пределах длины кривой.","invalid_distance");
        if(length==0)return 0;
        if(total<=0)throw new GraphException("Кривая имеет нулевую длину.","zero_length");
        if(length>=total)return 1;
        if(curve.ConstantSpeed.HasValue)return length/total;
        double lo=0,hi=1;
        for(int i=0;i<56;i++)
        {
            budget.Step();double t=(lo+hi)/2;
            double s=Length(curve,t,tolerance/4,budget);
            if(Math.Abs(s-length)<=tolerance/2)return t;
            if(s<length)lo=t;else hi=t;
        }
        throw new GraphException("Параметр по длине не сошёлся к заданному допуску.","curve_tolerance");
    }

    internal static ClosestCurvePoint Closest(Curve3D curve,Point3 p,CurveBudget budget)
    {
        budget.Step();
        double bestT=0;Point3 bestPoint=curve.PointAt(0);double best=GeometryOps.Distance3(bestPoint,p);
        void Consider(double t)
        {
            budget.Step();var q=curve.PointAt(t);double distance=GeometryOps.Distance3(q,p);
            if(distance<best){bestT=t;bestPoint=q;best=distance;}
        }
        Consider(1);
        if(curve is LineCurve3D line)
        {
            var d=Vector3.Between(line.Start,line.End);
            double u=Vector3.Between(line.Start,p).Dot(d.Normalized())/d.Length;
            Consider(Math.Clamp(u,0,1));
            return new(bestPoint,bestT,GeometryTolerance.Finite(best),true);
        }
        if(curve is ConicCurve3D circle && circle.RadiusX==circle.RadiusY)
        {
            var local=circle.Local(p);
            if(local.X!=0||local.Y!=0)
                if(circle.TryParameterForAngle(Math.Atan2(local.Y,local.X),out double t))Consider(t);
            return new(bestPoint,bestT,GeometryTolerance.Finite(best),true);
        }
        if(curve is PolyCurve3D poly)
        {
            bool analytical=true;
            for(int i=0;i<poly.Curves.Count;i++)
            {
                var result=Closest(poly.Curves[i],p,budget);analytical&=result.Analytical;
                if(i>0&&poly.Curves[i-1].PointAt(1)!=poly.Curves[i].PointAt(0))analytical=false;
                Consider((i+result.Parameter)/poly.Curves.Count);
            }
            return new(bestPoint,bestT,GeometryTolerance.Finite(best),analytical);
        }
        // Numerical closest-point search is explicitly approximate: sample each smooth span,
        // bracket local minima, refine deterministically. No claim of a certified global solution.
        double Distance(double t){budget.Step();return GeometryOps.Distance3(curve.PointAt(t),p);}
        for(int i=1;i<curve.Breaks.Count;i++)
        {
            double a=curve.Breaks[i-1],b=curve.Breaks[i];
            const int count=16;
            var distances=new double[count+1];
            for(int j=0;j<=count;j++)
            {
                double t=a+(b-a)*j/count;
                distances[j]=Distance(t);Consider(t);
            }
            for(int j=1;j<count;j++)
            {
                if(distances[j]>distances[j-1]||distances[j]>distances[j+1])continue;
                if(distances[j]==distances[j-1]&&distances[j]==distances[j+1])continue;
                double lo=a+(b-a)*(j-1)/count,hi=a+(b-a)*(j+1)/count;
                // Golden-section search on the local bracket; keep sampled minima too.
                for(int k=0;k<40;k++)
                {
                    double q0=lo+(hi-lo)*0.3819660112501051,q1=hi-(hi-lo)*0.3819660112501051;
                    if(Distance(q0)<=Distance(q1))hi=q1;else lo=q0;
                }
                Consider((lo+hi)/2);
            }
        }
        return new(bestPoint,bestT,GeometryTolerance.Finite(best),false);
    }
}
