using System;
using System.Linq;
using Graph.Core;

namespace Graph.Tests;

internal static class TreeGeometryInteropTests
{
    public static void ImmutableGeometry()
    {
        var points = new[] { new Point3(0,0,0), new Point3(2,0,0) };
        var knots = new[] { 0d,0d,1d,1d };
        var nurbs = new NurbsCurve3D(points, new[] { 1d,1d }, knots, 1);
        var restricted = nurbs.Trim(.1,.9);
        var surface = new NurbsSurface3D(2,2,new[] { new Point3(0,0,0),new Point3(0,1,0),new Point3(1,0,0),new Point3(1,1,0) },
            new[] { 1d,1d,1d,1d },knots,knots,1,1);
        var recipe = GeometryRecipe.Boolean(GeometryOperation.Subtract, GeometryRecipe.Box(default,2,2,2),
            GeometryRecipe.Cylinder(default,.5,2));
        var mesh = new GeometryMesh(new float[] { 0,0,0,1,0,0,0,1,0 },new float[] { 0,0,1,0,0,1,0,0,1 },new uint[] { 0,1,2 });
        var tree = DataTree.FromList(new object[] { restricted,surface,recipe,mesh,new Vector3(1,2,3) });
        points[0] = new Point3(100,100,100);
        var branch = tree.Flatten().Branch(TreePath.Parse("{0}"));
        if (branch.Count != 5 || ((Curve3D)branch[0]).PointAt(0).X > .21 ||
            !ReferenceEquals(branch[1],surface) || !ReferenceEquals(branch[2],recipe) || !ReferenceEquals(branch[3],mesh) ||
            !branch[4].Equals(new Vector3(1,2,3)))
            throw new Exception("Tree lost immutable exact geometry values.");
        try
        {
            DataTree.FromList(new GeometryMesh(new float[36000],new float[36000],new uint[] { 0,1,2 }));
            throw new Exception("Expected mesh tree storage budget.");
        }
        catch (GraphException ex) when (ex.Code=="tree_limit") { }
    }
}
