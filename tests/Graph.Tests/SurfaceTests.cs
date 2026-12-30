using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Graph.Core;

namespace Graph.Tests;
internal static class SurfaceTests
{
    private static void Check(bool ok){if(!ok)throw new Exception("Surface assertion failed.");}
    private static void Near(double actual,double expected,double tol=1e-8)
    {if(!double.IsFinite(actual)||Math.Abs(actual-expected)>tol)throw new Exception($"Expected {expected:R}; actual {actual:R}");}
    private static void Near(Point3 a,Point3 b,double tol=1e-8){Near(a.X,b.X,tol);Near(a.Y,b.Y,tol);Near(a.Z,b.Z,tol);}
    private static void Near(Vector3 a,Vector3 b,double tol=1e-8){Near(a.X,b.X,tol);Near(a.Y,b.Y,tol);Near(a.Z,b.Z,tol);}
    private static void Reject(Action action,string code)
    {try{action();}catch(GraphException ex){Check(ex.Code==code);return;}throw new Exception("Expected "+code);}
    public static void TensorMath()
    {
        var saddle=SurfaceOperations.ByCorners(default,new Point3(0,3,0),new Point3(2,0,0),new Point3(2,3,6));
        var d=saddle.DerivativesAtUV(.5,.25);
        Near(d.Point,new Point3(1,.75,.75));Near(d.Du,new Vector3(2,0,1.5));Near(d.Dv,new Vector3(0,3,3));
        Near(d.Duv,new Vector3(0,0,6));Near(d.Duu,default(Vector3));Near(d.Dvv,default(Vector3));
        Near(saddle.CurvatureAtUV(0,0).Gaussian,-1);Near(saddle.NormalAtUV(0,0),Vector3.UnitZ);
        var plane=SurfaceOperations.ByCorners(default,new Point3(0,3,0),new Point3(2,0,0),new Point3(2,3,0));
        Near(plane.CurvatureAtUV(.1,.3).Gaussian,0);Near(plane.CurvatureAtUV(.7,.5).Mean,0);
        Near(plane.IsoCurveU(.25).Length(),3);Near(plane.IsoCurveU(.25).PointAt(.5),new Point3(.5,1.5,0));
        Near(plane.IsoCurveV(.25).Length(),2);
        var quarter=new NurbsCurve3D(new[]{new Point3(1,0,0),new Point3(1,1,0),new Point3(0,1,0)},
            new[]{1d,Math.Sqrt(.5),1d},new[]{0d,0d,0d,1d,1d,1d},2);
        var cylinder=SurfaceOperations.ByExtrude(quarter,new Vector3(0,0,4));
        for(int i=0;i<=50;i++)
        {
            double u=i/50d,v=(i%7)/6d;var p=cylinder.PointAtUV(u,v);
            Near(p.X*p.X+p.Y*p.Y,1,1e-12);Near(p.Z,4*v);Near(cylinder.NormalAtUV(u,v),new Vector3(p.X,p.Y,0));
            var curvature=cylinder.CurvatureAtUV(u,v);Near(curvature.Gaussian,0);Near(curvature.Mean,-.5);
            Near(cylinder.IsoCurveV(v).PointAt(u),p);Near(cylinder.IsoCurveU(u).PointAt(v),p);
        }
        Near(cylinder.IsoCurveV(.5).Length(1e-9),Math.PI/2);
        Reject(()=>cylinder.PointAtUV(-.1,.5),"invalid_parameter");
        Reject(()=>new NurbsSurface3D(2,2,new Point3[4],new[]{1d,1d,0d,1d},new[]{0d,0d,1d,1d},new[]{0d,0d,1d,1d},1,1),"invalid_nurbs");
        var singular=SurfaceOperations.ByCorners(default,default,default,default);
        Reject(()=>singular.NormalAtUV(.5,.5),"invalid_axis");
        var grid=cylinder.Tessellate(4,3);Check(grid.Points.Count==20&&grid.Indices.Count==72&&grid.Indices.All(i=>i<20));
        Check(cylinder.Panelize(4,3,false,"uv").Count==12);Check(cylinder.Panelize(4,3,true,"uv").Count==24);
        Reject(()=>cylinder.Tessellate(1000,1000),"curve_budget");
        try{plane.Panelize(4,3,true,"uv",new CancellationToken(true));throw new Exception("Expected cancellation.");}catch(OperationCanceledException){}
    }
    public static void FactoryMath()
    {
        var line=new LineCurve3D(new Point3(2,0,0),new Point3(2,0,5));
        var revolution=SurfaceOperations.ByRevolve(line,default,Vector3.UnitZ,2*Math.PI);
        Check(revolution.CountU==2&&revolution.CountV==9&&revolution.DegreeV==2);
        for(int i=0;i<=80;i++)
        {
            double u=(i%11)/10d,v=i/80d;var p=revolution.PointAtUV(u,v);
            Near(p.X*p.X+p.Y*p.Y,4);Near(p.Z,5*u);
            Near(revolution.CurvatureAtUV(u,v).Gaussian,0);Near(Math.Abs(revolution.CurvatureAtUV(u,v).Mean),.25);
        }
        Near(revolution.IsoCurveU(.5).Length(1e-9),4*Math.PI,1e-7);
        var circle=new CircleCurve3D(CoordinateSystem.World,2);var converted=SurfaceOperations.ToNurbs(circle);
        Near(converted.Length(1e-8),4*Math.PI,1e-7);
        for(int i=0;i<=100;i++){var p=converted.PointAt(i/100d);Near(p.X*p.X+p.Y*p.Y,4);}
        var extruded=SurfaceOperations.ByExtrude(circle,new Vector3(0,0,7));
        var elevated=new CircleCurve3D(CoordinateSystem.ByOriginVectors(new Point3(0,0,7),Vector3.UnitX,Vector3.UnitY),2);
        var loft=SurfaceOperations.ByLoft(circle,elevated);
        var sweep=SurfaceOperations.BySweep(circle,new LineCurve3D(default,new Point3(0,0,7)));
        for(int i=0;i<=8;i++)for(int j=0;j<=8;j++)
        {double u=i/8d,v=j/8d;Near(loft.PointAtUV(u,v),extruded.PointAtUV(u,v));Near(sweep.PointAtUV(u,v),extruded.PointAtUV(u,v));}
        Reject(()=>SurfaceOperations.BySweep(circle,circle),"unsupported_surface_operation");
        Reject(()=>SurfaceOperations.ByLoft(circle,line),"incompatible_curves");
    }
    public static void GraphEntry()
    {
        var nodes=new List<object>();
        void Num(string id,double value)=>nodes.Add(new{id,type="Number",value});
        void Code(string id,string value)=>nodes.Add(new{id,type="CodeBlock",value});
        void N(string id,string type,params(string n,string s)[] ports)=>nodes.Add(new{id,type,inputs=ports.ToDictionary(x=>x.n,x=>x.s)});
        Num("one",1);Num("two",2);Num("quarter",.25);Num("half",.5);
        Code("xs","[0,0,2,2]");Code("ys","[0,3,0,3]");Code("zs","[0,0,0,6]");Code("weights","[1,1,1,1]");Code("knots","[0,0,1,1]");
        N("points","Points3DZip",("xs","xs"),("ys","ys"),("zs","zs"));
        N("surface","Surface.ByNurbs",("countU","two"),("countV","two"),("controlPoints","points"),("weights","weights"),
            ("knotsU","knots"),("knotsV","knots"),("degreeU","one"),("degreeV","one"));
        N("p","Surface.PointAtUV",("surface","surface"),("u","half"),("v","quarter"));
        N("normal","Surface.NormalAtUV",("surface","surface"),("u","half"),("v","quarter"));
        N("gaussian","Surface.GaussianCurvature",("surface","surface"),("u","half"),("v","quarter"));
        N("iso","Surface.IsoCurveU",("surface","surface"),("u","half"));N("isoLength","Curve.Length",("curve","iso"));
        N("panels","Surface.PanelizeQuad",("surface","surface"),("uSegments","two"),("vSegments","two"));
        N("surfaceMesh","Surface.Tessellate",("surface","surface"),("uSegments","two"),("vSegments","two"));
        N("triangles","Surface.PanelizeTri",("surface","surface"),("uSegments","two"),("vSegments","two"));
        string Graph(params string[] outputs)=>JsonSerializer.Serialize(new{version=1,nodes,outputs});
        var cache=new GraphEvaluationCache();var result=GraphEngine.Evaluate(Graph("panels","triangles"),cache);
        Check(result.Polylines3D.Count==12);
        Check(result.Polylines3D.Where(x=>x.Id.StartsWith("panels")).All(x=>x.Closed&&x.Points.Count==4));
        Check(result.Polylines3D.Where(x=>x.Id.StartsWith("triangles")).All(x=>x.Closed&&x.Points.Count==3));
        Near((Point3)result.Nodes.Single(n=>n.Id=="p").Value!,new Point3(1,.75,.75));
        Near((double)result.Nodes.Single(n=>n.Id=="isoLength").Value!,Math.Sqrt(18));
        Check(result.Nodes.Single(n=>n.Id=="surface").ValueType=="Surface3D");
        Check(result.Nodes.Single(n=>n.Id=="iso").ValueType=="Curve3D");
        Check(GraphEngine.Evaluate(Graph("panels","triangles"),cache).ComputedNodeCount==0);
        var meshResult=GraphEngine.Evaluate(Graph("surfaceMesh"));
        Check(meshResult.GeometryMeshes.Count==1&&meshResult.GeometryMeshes[0].Mesh.TriangleCount==8);
        Check(!MeshGeometryOps.CheckTopology(meshResult.GeometryMeshes[0].Mesh).IsWatertight);
        Check(!NodeCatalog.IsOutputType("Surface.ByNurbs")&&NodeCatalog.IsOutputType("Surface.PanelizeQuad"));
        Reject(()=>GraphEngine.Evaluate(Graph("surface")),"invalid_graph");Check(NodeCatalog.All.Count(n=>n.Type.StartsWith("Surface.",StringComparison.Ordinal))==15);
    }
}
