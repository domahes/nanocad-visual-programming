using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Graph.Core;

namespace Graph.Tests;

internal static class SpatialMathTests
{
    private static void Check(bool ok)
    {
        if (!ok) throw new Exception("Spatial math assertion failed.");
    }
    private static void Near(double actual, double expected, double eps = 1e-10)
    {
        if (!double.IsFinite(actual) || Math.Abs(actual-expected)>eps)
            throw new Exception($"Expected {expected:R}, got {actual:R}.");
    }
    private static void Near(Point3 actual, Point3 expected, double eps = 1e-10)
    {
        Near(actual.X,expected.X,eps); Near(actual.Y,expected.Y,eps); Near(actual.Z,expected.Z,eps);
    }
    private static void Reject(Action action, string code, string? nodeId = null)
    {
        try { action(); }
        catch (GraphException ex) { Check(ex.Code == code && (nodeId == null || ex.NodeId == nodeId)); return; }
        throw new Exception($"Expected {code}.");
    }

    public static void VectorQuaternionMatrix()
    {
        Near(new Vector3(3,4,12).Length,13);
        var large = new Vector3(1e300,-1e300,1e300).Normalized();
        Near(large.Length,1);
        var tiny = new Vector3(1e-300,0,0).Normalized();
        Check(tiny == Vector3.UnitX);
        Check(Vector3.UnitX.Cross(Vector3.UnitY) == Vector3.UnitZ);
        Reject(()=>default(Vector3).Normalized(),"invalid_axis");
        Reject(()=>new Vector3(double.NaN,0,0).Normalized(),"overflow");

        var q = Quaternion.ByAxisAngle(Vector3.UnitZ,Math.PI/2);
        Near(q.Rotate(Vector3.UnitX).Y,1);
        Near(Quaternion.ByAxisAngle(Vector3.UnitZ,1e-16).Rotate(new Vector3(1e16,0,0)).Y,1);
        Near((q*q).Rotate(Vector3.UnitX).X,-1);
        var translate = Matrix4x4.ByTranslation(new Vector3(3,-4,5));
        var rotation = Matrix4x4.ByRotation(q);
        var scale = Matrix4x4.ByScale(2,3,-4);
        var transform = translate*rotation*scale;
        var point = new Point3(1,2,3);
        Near(transform.Transform(point),new Point3(-3,-2,-7));
        Near(transform.Inverse().Transform(transform.Transform(point)),point);
        Check(translate.Transform(Vector3.UnitZ) == Vector3.UnitZ);
        Near(Matrix4x4.About(new Point3(10,0,0),rotation).Transform(new Point3(11,0,0)),new Point3(10,1,0));
        var small = Matrix4x4.ByScale(1e-100,1e-100,1e-100);
        Near(small.Inverse().Transform(small.Transform(point)),point);
        var shear = new Matrix4x4(2,3,4,5,0,3,8,-6,0,0,-7,19);
        Near(shear.Inverse().Transform(shear.Transform(point)),point);
        var normalized = shear.Orthogonalized();
        Near(normalized.XAxis.Dot(normalized.YAxis),0);
        Near(normalized.XAxis.Length,1);
        Near(normalized.ZAxis.Z,-1);
        Check(normalized.Origin == shear.Origin);
        Reject(()=>default(Matrix4x4).Inverse(),"singular_matrix");
        Reject(()=>new Matrix4x4(1,1,0,0,1,1,0,0,0,0,1,0).Inverse(),"singular_matrix");
        Reject(()=>Matrix4x4.ByScale(0,1,1),"invalid_scale");
        Reject(()=>Matrix4x4.ByScale(double.PositiveInfinity,1,1),"overflow");

        // Deterministic nontrivial rotation/translation/anisotropic scale compositions.
        var random = new Random(371);
        for (int i=0; i<200; i++)
        {
            double Next() => random.NextDouble()*20-10;
            var m = Matrix4x4.ByTranslation(new Vector3(Next(),Next(),Next()))
                * Matrix4x4.ByRotation(Quaternion.ByAxisAngle(new Vector3(Next(),Next(),Next()),Next()))
                * Matrix4x4.ByScale(0.01+random.NextDouble()*10,0.01+random.NextDouble()*10,-(0.01+random.NextDouble()*10));
            var p = new Point3(Next(),Next(),Next());
            Near(m.Inverse().Transform(m.Transform(p)),p,1e-9);
        }
    }

    public static void PlaneCoordinateSystemRayAndBounds()
    {
        var origin = new Point3(1,2,3);
        var plane = Plane.ByThreePoints(origin,new Point3(3,2,3),new Point3(3,4,3));
        Check(plane.Normal == Vector3.UnitZ);
        Near(plane.SignedDistance(new Point3(4,5,10)),7);
        Near(plane.Project(new Point3(4,5,10)),new Point3(4,5,3));
        Check(plane.TryIntersect(new Ray3(new Point3(4,5,10),new Vector3(0,0,-5)),out var hit));
        Near(hit,new Point3(4,5,3));
        Check(!plane.TryIntersect(new Ray3(new Point3(4,5,10),Vector3.UnitX),out _));
        Check(!plane.TryIntersect(new Ray3(new Point3(4,5,10),Vector3.UnitZ),out _));
        Reject(()=>Plane.ByThreePoints(origin,new Point3(3,2,3),new Point3(4,2,3)),"invalid_axis");
        Reject(()=>Plane.ByOriginNormal(origin,default),"invalid_axis");
        var cs = CoordinateSystem.ByOriginVectors(origin,new Vector3(0,3,0),new Vector3(-4,7,0));
        Check(cs.XAxis == Vector3.UnitY && cs.YAxis == -Vector3.UnitX && cs.ZAxis == Vector3.UnitZ);
        Near(cs.ToLocal(cs.ToWorld.Transform(new Point3(3,4,5))),new Point3(3,4,5));
        Reject(()=>CoordinateSystem.ByOriginVectors(origin,Vector3.UnitX,new Vector3(-1,1e-12,0)),"invalid_axis");
        Near(Matrix4x4.ByReflection(plane).Transform(new Point3(4,5,10)),new Point3(4,5,-4));

        var box = new BoundingBox3(default,new Point3(1,2,3));
        var overlap = new BoundingBox3(new Point3(1,1,1),new Point3(4,5,6));
        Check(box.Intersect(overlap) == new BoundingBox3(new Point3(1,1,1),new Point3(1,2,3)));
        Check(box.Intersect(new BoundingBox3(new Point3(2,3,4),new Point3(3,4,5))) == null);
        Check(box.Union(overlap).Max == new Point3(4,5,6));
        Check(box.Include(new Point3(-1,-2,-3)).Min == new Point3(-1,-2,-3));
        Check(box.Expand(2).Min == new Point3(-2,-2,-2));
        Check(box.Corners().Count() == 8);
        Reject(()=>new BoundingBox3(new Point3(2,0,0),default),"invalid_bounds");
        Near(Units.Convert(1,UnitSystem.Meter,UnitSystem.Millimeter),1000);
        Near(Units.Convert(12.3,UnitSystem.Centimeter,UnitSystem.Meter),0.123);
        Near(Units.Convert(new Point3(10,20,30),Units.Parse("cm"),Units.Parse("m")),new Point3(.1,.2,.3));
        Reject(()=>Units.Parse("ft"),"invalid_unit");
        Reject(()=>Units.Convert(double.MaxValue,UnitSystem.Meter,UnitSystem.Millimeter),"overflow");
    }

    public static void ExactTransformRepresentations()
    {
        var bim = new BimMetadata("Column","C1","Steel","1");
        var box = new Box3("old",new Point3(0,0,0),2,3,4,bim);
        var quarter = Matrix4x4.ByRotation(Quaternion.ByAxisAngle(Vector3.UnitZ,Math.PI/2));
        var turned = (Box3)SpatialTransforms.Apply(box,quarter,"turned").Single();
        Near(turned.Origin,new Point3(-3,0,0)); Near(turned.Width,3); Near(turned.Depth,2); Near(turned.Volume,24);
        Check(turned.Bim == bim && turned.Id == "turned");
        var diagonal = Matrix4x4.ByRotation(Quaternion.ByAxisAngle(Vector3.UnitZ,Math.PI/4));
        var prism = (Extrusion3)SpatialTransforms.Apply(box,diagonal,"prism").Single();
        Near(prism.Volume,24); Check(prism.Profile.Count == 4 && prism.Bim == bim);
        var tilted = Matrix4x4.ByRotation(Quaternion.ByAxisAngle(Vector3.UnitX,Math.PI/5));
        Reject(()=>SpatialTransforms.Apply(box,tilted,"tilted"),"unsupported_transform","tilted");
        var segment = new Segment("seg",new Point2(0,0),new Point2(1,0),bim);
        var shifted = (Segment3)SpatialTransforms.Apply(segment,Matrix4x4.ByTranslation(new Vector3(1,2,3)),"shifted").Single();
        Near(shifted.Start,new Point3(1,2,3)); Near(shifted.End,new Point3(2,2,3));
        Check(shifted.Bim == bim && shifted.Id == "shifted");
        var c = new Circle2("c",default,4,bim);
        var scaled = (Circle2)SpatialTransforms.Apply(c,Matrix4x4.ByScale(2,2,1),"scale").Single();
        Near(scaled.Radius,8);
        Reject(()=>SpatialTransforms.Apply(c,Matrix4x4.ByScale(2,3,1),"ellipse"),"unsupported_transform","ellipse");
        Reject(()=>SpatialTransforms.Apply(c,Matrix4x4.ByTranslation(Vector3.UnitZ),"elevated"),"unsupported_transform","elevated");
        var arc = new Arc2("a",default,2,0,180,bim);
        var newArc = (Arc3)SpatialTransforms.Apply(arc,tilted,"arc3").Single();
        Near(newArc.Length(),Math.PI*2);
        Check(newArc.Bim == bim);
        var mirrored = (Arc2)SpatialTransforms.Apply(arc,Matrix4x4.ByReflection(Plane.ByOriginNormal(default,Vector3.UnitX)),"arc").Single();
        Near(mirrored.EndAngleDeg - mirrored.StartAngleDeg,-180);
        var reflection = Matrix4x4.ByReflection(Plane.ByOriginNormal(new Point3(0,0,5),Vector3.UnitZ));
        var flip = (Extrusion3)SpatialTransforms.Apply(prism,reflection,"flip").Single();
        Near(flip.Elevation,6); Near(flip.Height,4); Near(flip.Volume,24);
    }

    public static void GraphEntryPoint()
    {
        var nodes = new List<object>();
        void Number(string id,double value) => nodes.Add(new {id,type="Number",value});
        void String(string id,string value) => nodes.Add(new {id,type="String",value});
        void N(string id,string type,params (string Name,string Source)[] input) =>
            nodes.Add(new {id,type,inputs=input.ToDictionary(v=>v.Name,v=>v.Source)});
        Number("zero",0); Number("one",1); Number("two",2); Number("three",3); Number("four",4); Number("ninety",90);
        String("meter","m"); String("mm","mm");
        N("origin","Point3D",("x","zero"),("y","zero"),("z","zero"));
        N("xPoint","Point3D",("x","one"),("y","zero"),("z","zero"));
        N("yPoint","Point3D",("x","zero"),("y","one"),("z","zero"));
        N("x","Vector3.ByComponents",("x","one"),("y","zero"),("z","zero"));
        N("y","Vector3.ByComponents",("x","zero"),("y","one"),("z","zero"));
        N("z","Vector3.ByComponents",("x","zero"),("y","zero"),("z","one"));
        N("shift","Vector3.ByComponents",("x","one"),("y","two"),("z","three"));
        N("quat","Quaternion.ByAxisAngle",("axis","z"),("angleDeg","ninety"));
        N("trans","Matrix4x4.ByTranslation",("vector","shift"));
        N("rot","Matrix4x4.ByRotation",("rotation","quat"));
        N("scale","Matrix4x4.ByScale",("x","two"),("y","three"),("z","four"));
        N("compose","Matrix4x4.Multiply",("a","trans"),("b","rot"));
        N("inverse","Matrix4x4.Inverse",("matrix","compose"));
        N("cs","CoordinateSystem.ByOriginVectors",("origin","origin"),("x","x"),("y","y"));
        N("csMat","Matrix4x4.ByCoordinateSystem",("system","cs"));
        N("planeA","Plane.ByOriginNormal",("origin","origin"),("normal","z"));
        N("planeB","Plane.ByThreePoints",("a","origin"),("b","xPoint"),("c","yPoint"));
        N("b","Box3D",("origin","origin"),("width","two"),("depth","three"),("height","four"));
        N("output","Transform",("geometry","b"),("matrix","compose"));
        N("pt","TransformPoint3D",("point","xPoint"),("matrix","compose"));
        N("back","TransformPoint3D",("point","pt"),("matrix","inverse"));
        N("moved","Translate",("geometry","b"),("vector","shift"));
        N("scaled","Scale3D",("geometry","b"),("center","origin"),("x","two"),("y","two"),("z","two"));
        N("rotated","Rotate3D",("geometry","b"),("center","origin"),("axis","z"),("angleDeg","ninety"));
        N("mirror","Mirror3D",("geometry","b"),("plane","planeB"));
        N("units","Units.Convert",("value","two"),("from","meter"),("to","mm"));
        N("xs","Range",("start","zero"),("step","four"),("count","three"));
        N("vectors","Vector3.ByComponents",("x","xs"),("y","zero"),("z","zero"));
        N("laced","Translate",("geometry","b"),("vector","vectors"));
        string json = JsonSerializer.Serialize(new {version=1,nodes,outputs=new[]{"output","moved","scaled","rotated","mirror","laced"}});
        var cache = new GraphEvaluationCache();
        var evaluation = GraphEngine.Evaluate(json,cache);
        Check(evaluation.Boxes3D.Count == 8);
        var laced = evaluation.Boxes3D.Where(b=>b.Id.StartsWith("laced",StringComparison.Ordinal)).ToArray();
        Check(laced.Length==3 && laced.Select(b=>b.Id).Distinct().Count()==3);
        Check(laced.Select(b=>b.Origin.X).SequenceEqual(new double[]{0,4,8}));
        var a = evaluation.Boxes3D.Single(b=>b.Id=="output");
        Near(a.Origin,new Point3(-2,2,3)); Near(a.Volume,24);
        Near(evaluation.Boxes3D.Single(b=>b.Id=="scaled").Volume,192);
        Near(evaluation.Boxes3D.Single(b=>b.Id=="mirror").Origin.Z,-4);
        Near((Point3)evaluation.Nodes.Single(n=>n.Id=="back").Value!,new Point3(1,0,0));
        Near((double)evaluation.Nodes.Single(n=>n.Id=="units").Value!,2000);
        Check(evaluation.Nodes.Single(n=>n.Id=="planeA").ValueType=="Plane");
        Check(evaluation.Nodes.Single(n=>n.Id=="compose").ValueType=="Matrix4x4");
        Check(evaluation.Nodes.Single(n=>n.Id=="cs").ValueType=="CoordinateSystem");
        var repeat = GraphEngine.Evaluate(json,cache);
        Check(repeat.CachedNodeCount==evaluation.Nodes.Count && repeat.ComputedNodeCount==0);
        Check(repeat.Boxes3D.SequenceEqual(evaluation.Boxes3D));

        // Node-local error identifies the failing node and does not produce approximate geometry.
        string broken = json.Replace("\"axis\":\"z\",\"angleDeg\":\"ninety\"","\"axis\":\"origin\",\"angleDeg\":\"ninety\"");
        Reject(()=>GraphEngine.Evaluate(broken),"type_mismatch","quat");
    }
}
