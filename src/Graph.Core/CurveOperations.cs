using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Graph.Core;

/// <summary>Analytical operations for the supported primitive pairings. General spline/conic
/// intersections and non-circular offsets are deliberately not replaced by sampled polylines.</summary>
public static class CurveOperations
{
    private static IReadOnlyList<Point3> None=>Array.Empty<Point3>();
    private static GraphException Unsupported()=>new("Для этой пары/операции требуется точное геометрическое ядро.","unsupported_curve_operation");
    private static GraphException Coincident()=>new("Пересечение содержит бесконечное множество точек.","coincident_curves");
    private static bool InSegment(double distance,double length,double tol)=>distance>=-tol&&distance<=length+tol;
    private static void AddUnique(List<Point3> points,Point3 point,double tol)
    {
        if(points.All(p=>GeometryOps.Distance3(p,point)>tol))
        {
            if(points.Count>=GraphEngine.MaxCollectionItems)throw new GraphException("Слишком много точек пересечения.","curve_budget");
            points.Add(point);
        }
    }

    public static IReadOnlyList<Point3> Intersect(Curve3D curve,Plane plane,double tolerance=GeometryTolerance.Linear,CancellationToken cancellationToken=default)
        =>IntersectPlane(curve,plane,CurveAnalysis.Tolerance(tolerance),new CurveBudget(cancellationToken));

    private static IReadOnlyList<Point3> IntersectPlane(Curve3D curve,Plane plane,double tol,CurveBudget budget)
    {
        budget.Step();
        if(curve is PolyCurve3D poly)
        {
            var points=new List<Point3>();
            foreach(var part in poly.Curves)foreach(var point in IntersectPlane(part,plane,tol,budget))AddUnique(points,point,tol);
            return points.AsReadOnly();
        }
        if(curve is LineCurve3D line)
        {
            var v=Vector3.Between(line.Start,line.End);double length=v.Length;
            double n=plane.Normal.Normalized().Dot(v.Normalized()),offset=plane.SignedDistance(line.Start);
            if(Math.Abs(n)<=GeometryTolerance.Angular)
            {
                if(Math.Abs(offset)<=tol&&Math.Abs(plane.SignedDistance(line.End))<=tol)throw Coincident();
                if(n==0)return None;
            }
            double s=-offset/n;
            return InSegment(s,length,tol)?Array.AsReadOnly(new[]{line.PointAt(Math.Clamp(s/length,0,1))}):None;
        }
        if(curve is ConicCurve3D conic)
        {
            var normal=plane.Normal.Normalized();
            double a=normal.Dot(conic.Frame.XAxis)*conic.RadiusX,b=normal.Dot(conic.Frame.YAxis)*conic.RadiusY,
                c=plane.SignedDistance(conic.Frame.Origin);
            double r=new Vector3(a,b,0).Length;
            if(!double.IsFinite(r))throw new GraphException("Переполнение при пересечении.","overflow");
            if(r<=tol){if(Math.Abs(c)<=tol)throw Coincident();return None;}
            if(Math.Abs(c)>r+tol)return None;
            double phase=Math.Atan2(b,a),angle=Math.Acos(Math.Clamp(-c/r,-1,1));
            var hits=new List<Point3>();
            foreach(double candidate in new[]{phase+angle,phase-angle})
                if(conic.TryParameterForAngle(candidate,out double t))
                {
                    var p=conic.PointAt(t);
                    if(Math.Abs(plane.SignedDistance(p))<=tol)AddUnique(hits,p,tol);
                }
            return hits.AsReadOnly();
        }
        throw Unsupported();
    }

    public static IReadOnlyList<Point3> Intersect(Curve3D a,Curve3D b,double tolerance=GeometryTolerance.Linear,CancellationToken cancellationToken=default)
        =>IntersectCurves(a,b,CurveAnalysis.Tolerance(tolerance),new CurveBudget(cancellationToken));

    private static IReadOnlyList<Point3> IntersectCurves(Curve3D a,Curve3D b,double tol,CurveBudget budget)
    {
        budget.Step();
        if(a is LineCurve3D la&&b is LineCurve3D lb)return Lines(la,lb,tol);
        if(a is LineCurve3D line&&b is ConicCurve3D conic)return LineConic(line,conic,tol);
        if(b is LineCurve3D line2&&a is ConicCurve3D conic2)return LineConic(line2,conic2,tol);
        if(a is ConicCurve3D ca&&b is ConicCurve3D cb&&ca.RadiusX==ca.RadiusY&&cb.RadiusX==cb.RadiusY)
            return Circles(ca,cb,tol);
        // Polycurves can be intersected component-wise; unknown component pair is not skipped.
        if(a is PolyCurve3D||b is PolyCurve3D)
        {
            var hits=new List<Point3>();var left=a is PolyCurve3D ap?ap.Curves:new[]{a};
            var right=b is PolyCurve3D bp?bp.Curves:new[]{b};
            if((long)left.Count*right.Count>10_000)throw new GraphException("Слишком много пар кривых.","curve_budget");
            foreach(var x in left)foreach(var y in right)
                foreach(var point in IntersectCurves(x,y,tol,budget))AddUnique(hits,point,tol);
            return hits.AsReadOnly();
        }
        throw Unsupported();
    }

    private static IReadOnlyList<Point3> Lines(LineCurve3D a,LineCurve3D b,double tol)
    {
        var da=Vector3.Between(a.Start,a.End);var db=Vector3.Between(b.Start,b.End);
        double al=da.Length,bl=db.Length;var u=da.Normalized();var v=db.Normalized();
        var w=Vector3.Between(a.Start,b.Start);var n=u.Cross(v);double n2=n.Dot(n);
        if(n2<=1e-30)
        {
            if(w.Cross(u).Length>tol||Vector3.Between(a.Start,b.End).Cross(u).Length>tol)return None;
            // Collinear overlap versus a single endpoint.
            double s0=w.Dot(u),s1=Vector3.Between(a.Start,b.End).Dot(u);
            double lo=Math.Max(0,Math.Min(s0,s1)),hi=Math.Min(al,Math.Max(s0,s1));
            if(hi<lo-tol)return None;if(hi-lo>tol)throw Coincident();
            return Array.AsReadOnly(new[]{a.PointAt(Math.Clamp((lo+hi)/(2*al),0,1))});
        }
        double sa=w.Cross(v).Dot(n)/n2,sb=w.Cross(u).Dot(n)/n2;
        if(!InSegment(sa,al,tol)||!InSegment(sb,bl,tol))return None;
        var p=a.PointAt(Math.Clamp(sa/al,0,1));var q=b.PointAt(Math.Clamp(sb/bl,0,1));
        return GeometryOps.Distance3(p,q)<=tol?Array.AsReadOnly(new[]{p}):None;
    }

    private static bool OnConic(ConicCurve3D c,Point3 p,double tol)
    {
        var local=c.Local(p);
        if(Math.Abs(local.Z)>tol)return false;
        if(!c.TryParameterForAngle(Math.Atan2(local.Y/c.RadiusY,local.X/c.RadiusX),out double t))return false;
        return GeometryOps.Distance3(c.PointAt(t),p)<=tol;
    }

    private static IReadOnlyList<Point3> LineConic(LineCurve3D line,ConicCurve3D conic,double tol)
    {
        var plane=Plane.ByOriginNormal(conic.Frame.Origin,conic.Frame.ZAxis);
        double z0=plane.SignedDistance(line.Start),z1=plane.SignedDistance(line.End);
        if(Math.Abs(z0)>tol||Math.Abs(z1)>tol)
            return Array.AsReadOnly(Intersect(line,plane,tol).Where(p=>OnConic(conic,p,tol)).ToArray());
        var a=conic.Local(line.Start);var b=conic.Local(line.End);
        var p0=new Vector3(a.X/conic.RadiusX,a.Y/conic.RadiusY,0);
        var p1=new Vector3(b.X/conic.RadiusX,b.Y/conic.RadiusY,0);
        GeometryTolerance.Finite(p0);GeometryTolerance.Finite(p1);
        var d=p1-p0;double length=d.Length;var u=d.Normalized();
        double projection=-p0.Dot(u);
        double distance=Math.Abs(p0.Cross(u).Z);
        double scaledTol=tol/Math.Max(conic.RadiusX,conic.RadiusY);
        if(distance>1+scaledTol)return None;
        double delta=Math.Sqrt(Math.Max(0,1-Math.Min(1,distance)*Math.Min(1,distance)));
        var hits=new List<Point3>();
        foreach(double s in new[]{projection-delta,projection+delta})
        {
            double t=s/length;
            if(t < -tol/Vector3.Between(line.Start,line.End).Length || t>1+tol/Vector3.Between(line.Start,line.End).Length)continue;
            var point=line.PointAt(Math.Clamp(t,0,1));
            if(OnConic(conic,point,tol))AddUnique(hits,point,tol);
        }
        return hits.AsReadOnly();
    }

    private static IReadOnlyList<Point3> Circles(ConicCurve3D a,ConicCurve3D b,double tol)
    {
        var na=a.Frame.ZAxis;var nb=b.Frame.ZAxis;var cross=na.Cross(nb);
        var between=Vector3.Between(a.Frame.Origin,b.Frame.Origin);
        if(cross.Length>1e-14)
        {
            // The two support planes meet in a line. Intersect that line analytically
            // with A's circle and validate the resulting points on B and each arc.
            var direction=cross.Normalized();
            var projection=nb-na*na.Dot(nb);
            double den=projection.Dot(projection);
            if(den==0)throw Unsupported();
            var offset=projection*(between.Dot(nb)/den);
            var nearest=offset-direction*offset.Dot(direction);
            double dist=nearest.Length,radius=a.RadiusX;
            if(dist>radius+tol)return None;
            double ratio=Math.Min(1,dist/radius),delta=radius*Math.Sqrt(Math.Max(0,1-ratio*ratio));
            var planeLineCenter=nearest.AddTo(a.Frame.Origin);
            var intersections=new List<Point3>();
            foreach(var point in new[]{(direction*delta).AddTo(planeLineCenter),(-direction*delta).AddTo(planeLineCenter)})
                if(OnConic(a,point,tol)&&OnConic(b,point,tol))AddUnique(intersections,point,tol);
            return intersections.AsReadOnly();
        }
        if(Math.Abs(between.Dot(na))>tol)return None;
        double d=between.Length,r=a.RadiusX,s=b.RadiusX;
        if(d<=tol)
        {
            if(Math.Abs(r-s)>tol)return None;
            return CoincidentSupportArcs(a,b,tol);
        }
        if(d>r+s+tol||d<Math.Abs(r-s)-tol)return None;
        double scale=Math.Max(d,Math.Max(r,s));
        double ds=d/scale,rs=r/scale,ss=s/scale;
        double axial=(rs*rs-ss*ss+ds*ds)/(2*ds);
        double height=Math.Sqrt(Math.Max(0,rs*rs-axial*axial))*scale;
        var u=between.Normalized();var v=a.Frame.ZAxis.Cross(u).Normalized();
        var center=(u*(axial*scale)).AddTo(a.Frame.Origin);
        var hits=new List<Point3>();
        foreach(var point in new[]{(v*height).AddTo(center),(-v*height).AddTo(center)})
            if(OnConic(a,point,tol)&&OnConic(b,point,tol))AddUnique(hits,point,tol);
        return hits.AsReadOnly();
    }

    private static IReadOnlyList<Point3> CoincidentSupportArcs(ConicCurve3D a,ConicCurve3D b,double tol)
    {
        // Convert both angular ranges to A's counterclockwise frame and compare
        // intervals, distinguishing a shared endpoint from a nonzero arc overlap.
        const double Tau=2*Math.PI;
        (double Start,double End)[] Intervals(ConicCurve3D c)
        {
            var local=a.Local(c.PointAt(0));
            double start=Math.Atan2(local.Y,local.X);
            double sweep=c.SweepRad*Math.Sign(a.Frame.ZAxis.Dot(c.Frame.ZAxis));
            double lo=(sweep<0?start+sweep:start)%Tau;
            if(lo<0)lo+=Tau;double hi=lo+Math.Abs(sweep);
            return hi<=Tau?new[]{(lo,hi)}:new[]{(lo,Tau),(0d,hi-Tau)};
        }
        double angularTol=Math.Min(1e-9,tol/a.RadiusX);
        foreach(var x in Intervals(a))foreach(var y in Intervals(b))
            if(Math.Min(x.End,y.End)-Math.Max(x.Start,y.Start)>angularTol)throw Coincident();
        var hits=new List<Point3>();
        foreach(var p in new[]{a.PointAt(0),a.PointAt(1),b.PointAt(0),b.PointAt(1)})
            if(OnConic(a,p,tol)&&OnConic(b,p,tol))AddUnique(hits,p,tol);
        return hits.AsReadOnly();
    }

    /// <summary>Exact signed offset of a line or circular curve in its containing plane (positive = left).</summary>
    public static Curve3D Offset(Curve3D curve,Plane plane,double distance,double tolerance=GeometryTolerance.Linear)
    {
        double tol=CurveAnalysis.Tolerance(tolerance);GeometryTolerance.Finite(distance);
        if(curve is LineCurve3D line)
        {
            if(Math.Abs(plane.SignedDistance(line.Start))>tol||Math.Abs(plane.SignedDistance(line.End))>tol)throw Unsupported();
            var shift=plane.Normal.Cross(line.TangentAt(0)).Normalized()*distance;
            return new LineCurve3D(shift.AddTo(line.Start),shift.AddTo(line.End));
        }
        if(curve is ConicCurve3D c&&c.RadiusX==c.RadiusY)
        {
            if(Math.Abs(plane.SignedDistance(c.Frame.Origin))>tol||plane.Normal.Cross(c.Frame.ZAxis).Length>GeometryTolerance.Angular)throw Unsupported();
            double r=c.RadiusX-distance*Math.Sign(c.SweepRad)*Math.Sign(plane.Normal.Dot(c.Frame.ZAxis));
            return c is CircleCurve3D?new CircleCurve3D(c.Frame,r):new ArcCurve3D(c.Frame,r,c.StartAngleRad,c.SweepRad);
        }
        throw Unsupported();
    }

    public static Curve3D Extend(Curve3D curve,double before,double after)
    {
        if(!double.IsFinite(before)||!double.IsFinite(after)||before<0||after<0)throw new GraphException("Удлинения должны быть неотрицательными.","invalid_distance");
        if(curve is not LineCurve3D line)throw Unsupported();
        var u=line.TangentAt(0);return new LineCurve3D((u*(-before)).AddTo(line.Start),(u*after).AddTo(line.End));
    }

    public static Curve3D ProjectOntoPlane(Curve3D curve,Plane plane)
    {
        if(curve is LineCurve3D line)return new LineCurve3D(plane.Project(line.Start),plane.Project(line.End));
        if(curve is ConicCurve3D c&&plane.Normal.Cross(c.Frame.ZAxis).Length<=1e-14)
        {
            var f=CoordinateSystem.ByOriginVectors(plane.Project(c.Frame.Origin),c.Frame.XAxis,c.Frame.YAxis);
            return c switch {CircleCurve3D=>new CircleCurve3D(f,c.RadiusX),EllipseCurve3D=>new EllipseCurve3D(f,c.RadiusX,c.RadiusY),
                _=>new ArcCurve3D(f,c.RadiusX,c.StartAngleRad,c.SweepRad)};
        }
        if(curve is NurbsCurve3D n)
            return new NurbsCurve3D(n.ControlPoints.Select(plane.Project).ToArray(),n.Weights,n.Knots,n.Degree);
        if(curve is PolyCurve3D p)return new PolyCurve3D(p.Curves.Select(c=>ProjectOntoPlane(c,plane)));
        throw Unsupported();
    }

    public static Curve3D Corner(Curve3D first,Curve3D second,double size,bool fillet,double tolerance=GeometryTolerance.Linear)
    {
        double tol=CurveAnalysis.Tolerance(tolerance);
        if(first is not LineCurve3D a||second is not LineCurve3D b)throw Unsupported();
        if(!double.IsFinite(size)||size<=0)throw new GraphException("Размер скругления/фаски должен быть положительным.","invalid_distance");
        // An exact common endpoint is required; never move the supplied input lines.
        if(a.End!=b.Start)throw new GraphException("Линии не имеют общей конечной/начальной точки.","disconnected_curve");
        var corner=a.End;var u=Vector3.Between(corner,a.Start).Normalized();var v=Vector3.Between(corner,b.End).Normalized();
        double theta=Math.Acos(Math.Clamp(u.Dot(v),-1,1));
        if(theta<=GeometryTolerance.Angular||Math.PI-theta<=GeometryTolerance.Angular)throw new GraphException("Угол вырожден.","invalid_arc");
        double cut=fillet?size/Math.Tan(theta/2):size;
        if(!double.IsFinite(cut)||cut>=a.Length()-tol||cut>=b.Length()-tol)throw new GraphException("Скругление/фаска не помещается на линиях.","invalid_distance");
        var p=(u*cut).AddTo(corner);var q=(v*cut).AddTo(corner);
        Curve3D join;
        if(fillet)
        {
            var center=((u+v).Normalized()*(size/Math.Sin(theta/2))).AddTo(corner);
            var middle=(Vector3.Between(center,corner).Normalized()*size).AddTo(center);
            join=ArcCurve3D.ByThreePoints(p,middle,q);
        }
        else join=new LineCurve3D(p,q);
        return new PolyCurve3D(new Curve3D[]{new LineCurve3D(a.Start,p),join,new LineCurve3D(q,b.End)},tol);
    }

    public static Curve3D Simplify(Curve3D curve)
    {
        if(curve is not PolyCurve3D poly)return curve;
        var result=new List<Curve3D>();
        foreach(var part in poly.Curves)
        {
            if(result.Count>0&&result[^1] is LineCurve3D a&&part is LineCurve3D b&&a.End==b.Start)
            {
                var u=a.TangentAt(0);var v=b.TangentAt(0);
                // Merge only identical normalized directions, not almost-collinear bends.
                if(u==v){result[^1]=new LineCurve3D(a.Start,b.End);continue;}
            }
            result.Add(part);
        }
        return result.Count==1?result[0]:new PolyCurve3D(result);
    }

    private static IEnumerable<Point3> Supports(Curve3D c)
    {
        switch(c)
        {
            case LineCurve3D l: yield return l.Start;yield return l.End;break;
            case ConicCurve3D a:
                yield return a.Frame.Origin;yield return (a.Frame.XAxis*a.RadiusX).AddTo(a.Frame.Origin);
                yield return (a.Frame.YAxis*a.RadiusY).AddTo(a.Frame.Origin);break;
            case NurbsCurve3D n: foreach(var p in n.ControlPoints)yield return p;break;
            case PolyCurve3D p: foreach(var part in p.Curves)foreach(var support in Supports(part))yield return support;break;
            default:throw Unsupported();
        }
    }

    public static bool IsPlanar(Curve3D curve,double tolerance=GeometryTolerance.Linear)
    {
        double tol=CurveAnalysis.Tolerance(tolerance);
        var points=Supports(curve).Take(GraphEngine.MaxCollectionItems+1).ToArray();
        if(points.Length>GraphEngine.MaxCollectionItems)throw new GraphException("Слишком много опорных точек.","curve_budget");
        var origin=points[0];var far=points.OrderByDescending(p=>GeometryOps.Distance3(origin,p)).First();
        var x=Vector3.Between(origin,far);
        if(x.Length<=tol)return true;
        var u=x.Normalized();
        double max=0;Vector3 normal=default;
        foreach(var p in points)
        {
            var cross=u.Cross(Vector3.Between(origin,p));double distance=cross.Length;
            if(distance>max){max=distance;normal=cross;}
        }
        if(max<=tol)return true;
        var plane=Plane.ByOriginNormal(origin,normal);
        return points.All(p=>Math.Abs(plane.SignedDistance(p))<=tol);
    }

    public static bool HasSelfIntersection(Curve3D curve,double tolerance=GeometryTolerance.Linear,CancellationToken cancellationToken=default)
    {
        double tol=CurveAnalysis.Tolerance(tolerance);
        if(curve is LineCurve3D||curve is ConicCurve3D)return false;
        if(curve is not PolyCurve3D poly||poly.Curves.Any(c=>c is not LineCurve3D))throw Unsupported();
        int count=poly.Curves.Count;
        if((long)count*count>100_000)throw new GraphException("Слишком много пар кривых.","curve_budget");
        bool closed=poly.IsClosed(tol);
        for(int i=0;i<count;i++)for(int j=i+1;j<count;j++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var hits=Intersect(poly.Curves[i],poly.Curves[j],tol);
                foreach(var p in hits)
                {
                    bool next=j==i+1&&GeometryOps.Distance3(p,poly.Curves[i].PointAt(1))<=tol;
                    bool closure=closed&&i==0&&j==count-1&&GeometryOps.Distance3(p,poly.PointAt(0))<=tol;
                    if(!next&&!closure)return true;
                }
            }
            catch(GraphException ex) when(ex.Code=="coincident_curves"){return true;}
        }
        return false;
    }

    public static string Orientation(Curve3D curve,Plane plane,double tolerance=GeometryTolerance.Linear)
    {
        double tol=CurveAnalysis.Tolerance(tolerance);
        if(curve is ConicCurve3D c)
        {
            if(Math.Abs(plane.SignedDistance(c.Frame.Origin))>tol||plane.Normal.Cross(c.Frame.ZAxis).Length>GeometryTolerance.Angular)throw Unsupported();
            return Math.Sign(c.SweepRad)*Math.Sign(plane.Normal.Dot(c.Frame.ZAxis))>0?"CCW":"CW";
        }
        if(curve is not PolyCurve3D poly||poly.Curves.Any(c=>c is not LineCurve3D)||!poly.IsClosed(tol))throw Unsupported();
        double area=0;var origin=poly.PointAt(0);
        foreach(var part in poly.Curves)
        {
            Point3 a=part.PointAt(0),b=part.PointAt(1);
            if(Math.Abs(plane.SignedDistance(a))>tol||Math.Abs(plane.SignedDistance(b))>tol)throw Unsupported();
            area+=Vector3.Between(origin,a).Cross(Vector3.Between(origin,b)).Dot(plane.Normal);
        }
        if(!double.IsFinite(area)||Math.Abs(area)<=tol*tol)throw new GraphException("Ориентация вырожденного контура не определена.","invalid_profile");
        return area>0?"CCW":"CW";
    }
}
