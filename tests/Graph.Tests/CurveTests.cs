using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Graph.Core;

namespace Graph.Tests;
internal static class CurveTests
{
    private static void Check(bool ok){if(!ok)throw new Exception("Curve assertion failed.");}
    private static void Near(double actual,double expected,double tolerance=1e-8)
    {if(!double.IsFinite(actual)||Math.Abs(actual-expected)>tolerance)throw new Exception($"Expected {expected:R}; got {actual:R}.");}
    private static void Near(Point3 a,Point3 b,double tol=1e-8){Near(a.X,b.X,tol);Near(a.Y,b.Y,tol);Near(a.Z,b.Z,tol);}
    private static void Reject(Action action,string code,string? id=null)
    {try{action();}catch(GraphException e){Check(e.Code==code&&(id==null||e.NodeId==id));return;}throw new Exception("Expected "+code);}
    private static NurbsCurve3D Quarter(double[]? knots=null)=>new(
        new[]{new Point3(1,0,0),new Point3(1,1,0),new Point3(0,1,0)},new[]{1,Math.Sqrt(.5),1},knots??new double[]{0,0,0,1,1,1},2);

    public static void AnalyticCurves()
    {
        var circle=new CircleCurve3D(CoordinateSystem.World,5);
        Near(circle.PointAt(0),new Point3(5,0,0));
        Near(circle.PointAt(.25),new Point3(0,5,0));
        Near(circle.Length(),10*Math.PI);
        Near(circle.CurvatureAt(.7),.2);
        Near(circle.PointAtLength(2.5*Math.PI),new Point3(0,5,0));
        Near(circle.TangentAt(.25).X,-1);
        Near(circle.NormalAt(.25).Y,-1);
        Check(circle.IsClosed());
        var rotated=new CircleCurve3D(CoordinateSystem.ByOriginVectors(new Point3(3,4,5),Vector3.UnitX,Vector3.UnitZ),2);
        Near(rotated.PointAt(.25),new Point3(3,4,7));
        var arc=ArcCurve3D.ByThreePoints(new Point3(2,0,0),new Point3(0,2,0),new Point3(-2,0,0));
        Near(arc.Radius,2); Near(arc.Length(),2*Math.PI);Near(arc.PointAt(.5),new Point3(0,2,0));
        var longArc=ArcCurve3D.ByThreePoints(new Point3(1,0,0),new Point3(-1,0,0),new Point3(0,1,0));
        Near(longArc.Length(),1.5*Math.PI);Near(longArc.PointAt(2.0/3.0),new Point3(-1,0,0));
        var tangentArc=ArcCurve3D.ByStartTangentEnd(new Point3(1,0,0),Vector3.UnitY,new Point3(0,1,0));
        Near(tangentArc.Radius,1);Near(tangentArc.Length(),Math.PI/2);Near(tangentArc.PointAt(1),new Point3(0,1,0));
        Check(tangentArc.TangentAt(0).Dot(Vector3.UnitY)>.999999);
        var ellipse=new EllipseCurve3D(CoordinateSystem.World,3,2);
        Near(ellipse.PointAt(.25),new Point3(0,2,0));
        Near(ellipse.Length(1e-9),15.86543958929059,1e-8);
        Near(ellipse.CurvatureAt(0),.75);
        var line=new LineCurve3D(default,new Point3(3,4,0));Near(line.Length(),5);Near(line.CurvatureAt(.5),0);
        Check(line.ClosestPointTo(new Point3(3,0,0)).Analytical);Near(line.ClosestPointTo(new Point3(3,0,0)).Distance,2.4);
        Near(circle.ClosestPointTo(new Point3(0,8,3)).Point,new Point3(0,5,0));
        Check(!ellipse.ClosestPointTo(new Point3(0,8,3)).Analytical);
        Near(ellipse.ClosestPointTo(new Point3(0,8,3)).Point,new Point3(0,2,0),1e-6);
        Reject(()=>line.NormalAt(.5),"undefined_frame");
        Reject(()=>ArcCurve3D.ByThreePoints(default,new Point3(1,0,0),new Point3(2,0,0)),"invalid_arc");
        Reject(()=>circle.PointAt(1.01),"invalid_parameter");
        var cancellation=new CancellationToken(true);
        try{ellipse.Length(cancellationToken:cancellation);throw new Exception("Expected cancellation.");}catch(OperationCanceledException){}
    }

    public static void RationalNurbs()
    {
        var n=Quarter(new double[]{2,2,2,7,7,7});Check(n.Degree==2&&n.KnotDomainStart==2&&n.KnotDomainEnd==7);
        Near(n.PointAt(0),new Point3(1,0,0));Near(n.PointAt(1),new Point3(0,1,0));
        Near(n.PointAt(.5),new Point3(Math.Sqrt(.5),Math.Sqrt(.5),0));
        Near(n.Length(1e-10),Math.PI/2,1e-9);
        for(int i=0;i<=100;i++)
        {
            double t=i/100d;var p=n.PointAt(t);
            Near(p.X*p.X+p.Y*p.Y,1,1e-12);Near(n.CurvatureAt(t),1,1e-9);
        }
        Near(n.PointAtLength(Math.PI/4,1e-9),new Point3(Math.Sqrt(.5),Math.Sqrt(.5),0),1e-8);
        var divided=n.DivideByCount(8,1e-8);
        for(int i=0;i<divided.Count;i++)Near(divided[i],new Point3(Math.Cos(i*Math.PI/16),Math.Sin(i*Math.PI/16),0),1e-7);
        var spacing=n.DivideByLength(.5,1e-9);Check(spacing.Count==5);Near(spacing[1],new Point3(Math.Cos(.5),Math.Sin(.5),0));
        Near(n.DerivativeAt(0).Y,Math.Sqrt(2));
        var straight=new NurbsCurve3D(new[]{default(Point3),new Point3(5,0,0),new Point3(10,0,0)},
            new[]{1d,1d,1d},new[]{0d,0d,.5,1d,1d},1);
        Near(straight.Length(1e-9),10);Near(straight.PointAt(.5),new Point3(5,0,0));Near(straight.DerivativeAt(.75).X,10);
        var points=new[]{default(Point3),new Point3(1,0,0),new Point3(1,1,0)};
        var immutable=new NurbsCurve3D(points,new[]{1d,1d,1d},new[]{0d,0d,0d,1d,1d,1d},2);
        points[1]=new Point3(100,100,100);Near(immutable.PointAt(.5),new Point3(.75,.25,0));
        var nonplanar=new NurbsCurve3D(new[]{default(Point3),new Point3(1,0,0),new Point3(1,1,0),new Point3(1,1,1)},
            new[]{1d,1d,1d,1d},new[]{0d,0d,0d,0d,1d,1d,1d,1d},3);
        Check(CurveOperations.IsPlanar(n));Check(!CurveOperations.IsPlanar(nonplanar));
        Reject(()=>new NurbsCurve3D(points,new[]{1d,0d,1d},new[]{0d,0d,0d,1d,1d,1d},2),"invalid_nurbs");
        Reject(()=>new NurbsCurve3D(points,new[]{1d,1d,1d},new[]{0d,0d,0d,1d,.7,1d},2),"invalid_nurbs");
        Reject(()=>new NurbsCurve3D(points,new[]{1d,1d,1d},new[]{0d,0d,0d,0d,0d,0d},2),"invalid_nurbs");
    }

    public static void Operations()
    {
        var xy=Plane.ByOriginNormal(default,Vector3.UnitZ);
        var plane=Plane.ByOriginNormal(new Point3(0,0,1),Vector3.UnitZ);
        var vertical=new LineCurve3D(default,new Point3(0,0,3));
        Near(CurveOperations.Intersect(vertical,plane).Single(),new Point3(0,0,1));
        var l=new LineCurve3D(new Point3(-2,0,0),new Point3(2,0,0));
        var l2=new LineCurve3D(new Point3(0,-2,0),new Point3(0,2,0));
        Near(CurveOperations.Intersect(l,l2).Single(),default);
        Check(CurveOperations.Intersect(l,new LineCurve3D(new Point3(0,-2,1),new Point3(0,2,1))).Count==0);
        Reject(()=>CurveOperations.Intersect(l,new LineCurve3D(default,new Point3(3,0,0))),"coincident_curves");
        var circle=new CircleCurve3D(CoordinateSystem.World,1);
        Check(CurveOperations.Intersect(l,circle).Count==2);
        var hits=CurveOperations.Intersect(circle,Plane.ByOriginNormal(default,Vector3.UnitX));
        Check(hits.Count==2);Near(hits[0].X,0);Near(Math.Abs(hits[0].Y),1);
        var ellipse=new EllipseCurve3D(CoordinateSystem.World,2,1);
        Check(CurveOperations.Intersect(new LineCurve3D(new Point3(-3,0,0),new Point3(3,0,0)),ellipse).Count==2);
        Check(CurveOperations.Intersect(new LineCurve3D(new Point3(-3,1,0),new Point3(3,1,0)),ellipse).Count==1);
        var c2=new CircleCurve3D(CoordinateSystem.ByOriginVectors(new Point3(1,0,0),Vector3.UnitX,Vector3.UnitY),1);
        var overlap=CurveOperations.Intersect(circle,c2);Check(overlap.Count==2);Near(overlap[0].X,.5);Near(Math.Abs(overlap[0].Y),Math.Sqrt(.75));
        Reject(()=>CurveOperations.Intersect(circle,xy),"coincident_curves");
        var verticalCircle=new CircleCurve3D(CoordinateSystem.ByOriginVectors(default,Vector3.UnitX,Vector3.UnitZ),1);
        var spatial=CurveOperations.Intersect(circle,verticalCircle);
        Check(spatial.Count==2);Check(spatial.All(p=>Math.Abs(Math.Abs(p.X)-1)<1e-8&&Math.Abs(p.Y)<1e-8&&Math.Abs(p.Z)<1e-8));
        var arc1=new ArcCurve3D(CoordinateSystem.World,1,0,Math.PI/2);
        var arc2=new ArcCurve3D(CoordinateSystem.World,1,Math.PI,Math.PI/2);
        var arc3=new ArcCurve3D(CoordinateSystem.World,1,Math.PI/2,Math.PI/2);
        Check(CurveOperations.Intersect(arc1,arc2).Count==0);
        Near(CurveOperations.Intersect(arc1,arc3).Single(),new Point3(0,1,0));
        Reject(()=>CurveOperations.Intersect(arc1,new ArcCurve3D(CoordinateSystem.World,1,.1,.5)),"coincident_curves");
        Reject(()=>CurveOperations.Intersect(Quarter(),xy),"unsupported_curve_operation");
        Reject(()=>CurveOperations.Intersect(Quarter(),circle),"unsupported_curve_operation");
        var offset=(CircleCurve3D)CurveOperations.Offset(circle,xy,.25);Near(offset.Radius,.75);
        Reject(()=>CurveOperations.Offset(ellipse,xy,.25),"unsupported_curve_operation");
        var trim=circle.Trim(.25,.75);Near(trim.Length(),Math.PI);Near(trim.Reverse().PointAt(0),trim.PointAt(1));
        Check(circle.Split(.5).Count==2);
        var a=new LineCurve3D(default,new Point3(2,0,0));var b=new LineCurve3D(new Point3(2,0,0),new Point3(2,2,0));
        var fillet=(PolyCurve3D)CurveOperations.Corner(a,b,.5,true);
        Near(fillet.Length(),3+Math.PI*.25);Near(((ArcCurve3D)fillet.Curves[1]).Radius,.5);
        Near(fillet.Curves[1].PointAt(0),new Point3(1.5,0,0));Near(fillet.Curves[1].PointAt(1),new Point3(2,.5,0));
        var chamfer=CurveOperations.Corner(a,b,.5,false);Near(chamfer.Length(),3+Math.Sqrt(.5));
        Near(CurveOperations.Extend(a,1,1).Length(),4);
        var projected=CurveOperations.ProjectOntoPlane(Quarter(),plane);
        Near(projected.PointAt(.5),new Point3(Math.Sqrt(.5),Math.Sqrt(.5),1));
        var simple=new PolyCurve3D(new Curve3D[]{a,new LineCurve3D(a.End,new Point3(3,0,0))});
        Check(CurveOperations.Simplify(simple) is LineCurve3D);
        var polygonPoints=new[]{default(Point3),new Point3(2,0,0),new Point3(2,2,0),new Point3(0,2,0),default(Point3)};
        var polygon=new PolyCurve3D(polygonPoints.Zip(polygonPoints.Skip(1),(p,q)=>(Curve3D)new LineCurve3D(p,q)));
        Check(!CurveOperations.HasSelfIntersection(polygon));Check(CurveOperations.Orientation(polygon,xy)=="CCW");
        var crossingPoints=new[]{default(Point3),new Point3(2,2,0),new Point3(2,0,0),new Point3(0,2,0),default(Point3)};
        var crossing=new PolyCurve3D(crossingPoints.Zip(crossingPoints.Skip(1),(p,q)=>(Curve3D)new LineCurve3D(p,q)));
        Check(CurveOperations.HasSelfIntersection(crossing));
    }

    public static void GraphEntry()
    {
        var nodes=new List<object>();
        void Number(string id,double value)=>nodes.Add(new{id,type="Number",value});
        void Code(string id,string value)=>nodes.Add(new{id,type="CodeBlock",value});
        void N(string id,string type,params(string n,string s)[] ports)=>nodes.Add(new{id,type,inputs=ports.ToDictionary(x=>x.n,x=>x.s)});
        Number("zero",0);Number("one",1);Number("two",2);Number("eight",8);Number("half",.5);
        Code("xs","[1,1,0]");Code("ys","[0,1,1]");Code("zs","[0,0,0]");
        Code("weights","[1,sqrt(0.5),1]");Code("knots","[0,0,0,1,1,1]");
        N("points","Points3DZip",("xs","xs"),("ys","ys"),("zs","zs"));
        N("curve","Curve.Nurbs",("controlPoints","points"),("weights","weights"),("knots","knots"),("degree","two"));
        N("length","Curve.Length",("curve","curve"));
        N("point","Curve.PointAtParameter",("curve","curve"),("t","half"));
        N("curvature","Curve.CurvatureAt",("curve","curve"),("t","half"));
        N("split","Curve.Split",("curve","curve"),("t","half"));
        N("joined","Curve.PolyCurve",("curves","split"));
        N("preview","Curve.Tessellate",("curve","joined"),("segments","eight"));
        string Graph(string output)=>JsonSerializer.Serialize(new{version=1,nodes,outputs=new[]{output}});
        var cache=new GraphEvaluationCache();var result=GraphEngine.Evaluate(Graph("preview"),cache);
        Check(result.Polylines3D.Count==1&&result.Polylines3D[0].Points.Count==9);
        Near(result.Polylines3D[0].Points[4],new Point3(Math.Sqrt(.5),Math.Sqrt(.5),0));
        Near((double)result.Nodes.Single(n=>n.Id=="length").Value!,Math.PI/2,1e-6);
        Near((double)result.Nodes.Single(n=>n.Id=="curvature").Value!,1);
        Check(result.Nodes.Single(n=>n.Id=="curve").ValueType=="Curve3D");
        Check(result.Nodes.Single(n=>n.Id=="split").ValueType=="CurveList");
        var repeat=GraphEngine.Evaluate(Graph("preview"),cache);Check(repeat.CachedNodeCount==result.Nodes.Count);
        // Exact curves cannot be passed to a legacy export candidate accidentally.
        Check(!NodeCatalog.IsOutputType("Curve.Nurbs")&&NodeCatalog.IsOutputType("Curve.Tessellate"));
        Reject(()=>GraphEngine.Evaluate(Graph("curve")),"invalid_graph");
        Check(NodeCatalog.All.Count(n=>n.Type.StartsWith("Curve.",StringComparison.Ordinal))==37);
    }
}
