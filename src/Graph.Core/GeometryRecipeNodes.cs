using System;
using System.Collections.Generic;
using System.Linq;

namespace Graph.Core;

public sealed record GeometryRecipeOutput(string Id,GeometryRecipe Recipe);

/// <summary>Node functions construct immutable recipes only. Native realization is a separate
/// application service, never loaded by Graph.Core or cached as a native pointer.</summary>
internal static class GeometryRecipeNodes
{
    private static PortDescriptor P(string name,string type,string description)=>new(name,type,name,description);
    private static NodeDescriptor D(string id,string display,params PortDescriptor[] ports)=>new(id,display,"B-Rep · Recipes",
        "Детерминированный рецепт; требуется отдельный расчёт выбранным 3D-ядром. Без доступа к CAD или файлам.",
        "GeometryRecipe",Array.AsReadOnly(ports),IsOutputCandidate:true);
    private static PortDescriptor Origin()=>P("origin","Point3","Начало/центр примитива (единицы документа)");
    private static PortDescriptor Size(string name)=>P(name,"Number","Размер в единицах документа");
    private static PortDescriptor Solid(string name)=>P(name,"GeometryRecipe","Рецепт тела");

    internal static readonly NodeDescriptor[] Descriptors={
        D("Solid.Box","Box (B-Rep)",Origin(),Size("width"),Size("depth"),Size("height")),
        D("Solid.Cylinder","Cylinder (B-Rep)",Origin(),Size("radius"),Size("height")),
        D("Solid.Sphere","Sphere (B-Rep)",Origin(),Size("radius")),
        D("Solid.Cone","Cone/Frustum (B-Rep)",Origin(),Size("radius1"),Size("radius2"),Size("height")),
        D("Solid.Torus","Torus (B-Rep)",Origin(),Size("majorRadius"),Size("minorRadius")),
        D("Solid.Union","Union (B-Rep)",Solid("a"),Solid("b")),
        D("Solid.Subtract","Subtract (B-Rep)",Solid("a"),Solid("b")),
        D("Solid.Intersect","Intersect (B-Rep)",Solid("a"),Solid("b")),
        D("Solid.Prism","Polygon prism",P("profile","PointList","Вершины замкнутого контура XY"),Size("elevation"),Size("height")),
        D("Solid.LoftPolygons","Loft polygon profiles",P("profileA","PointList","Первый XY контур"),Size("elevationA"),
            P("profileB","PointList","Второй XY контур"),Size("elevationB")),
        D("Solid.LoftCircles","Loft exact circles",P("centerA","Point3","Центр первого круга"),Size("radiusA"),
            P("centerB","Point3","Центр второго круга"),Size("radiusB")),
        D("Solid.SweepPolygon","Sweep polygon along polyline",P("profile","PointList","Локальные XY координаты сечения"),
            P("spine","Point3List","Ломаная направляющая")),
        D("Solid.SweepCircle","Sweep exact circle along polyline",P("center","Point","Локальный XY центр сечения"),
            Size("radius"),P("spine","Point3List","Ломаная направляющая")),
        D("Solid.FilletAll","Fillet all edges",Solid("solid"),Size("radius")),
        D("Solid.ChamferAll","Chamfer all edges",Solid("solid"),Size("distance")),
        D("Solid.FromLegacy","Convert legacy solid",P("geometry","Geometry","Box3D или старое описание тела (приближённость сохраняется)"))
    };
    private static readonly HashSet<string> Types=new(Descriptors.Select(d=>d.Type),StringComparer.Ordinal);
    internal static bool Contains(string type)=>Types.Contains(type);

    internal static object Compute(string id,string type,IReadOnlyDictionary<string,object> values)
    {
        T Need<T>(string name)
        {
            if(values.TryGetValue(name,out var value)&&value is T valid)return valid;
            throw new GraphException($"Вход «{id}.{name}» имеет неподходящий тип.","type_mismatch",id,name);
        }
        IReadOnlyList<T> Points<T>(string name)
        {
            if(values.TryGetValue(name,out var value)&&ListEngine.TryAsTypedList<T>(value,out var list))return list;
            throw new GraphException($"Вход «{id}.{name}» должен быть списком точек.","type_mismatch",id,name);
        }
        double N(string name)=>Need<double>(name);
        Point3 Origin()=>Need<Point3>("origin");
        GeometryRecipe Recipe(string name)=>Need<GeometryRecipe>(name);
        try
        {
            GeometryRecipe result=type switch {
                "Solid.Box"=>GeometryRecipe.Box(Origin(),N("width"),N("depth"),N("height")),
                "Solid.Cylinder"=>GeometryRecipe.Cylinder(Origin(),N("radius"),N("height")),
                "Solid.Sphere"=>GeometryRecipe.Sphere(Origin(),N("radius")),
                "Solid.Cone"=>GeometryRecipe.Cone(Origin(),N("radius1"),N("radius2"),N("height")),
                "Solid.Torus"=>GeometryRecipe.Torus(Origin(),N("majorRadius"),N("minorRadius")),
                "Solid.Union"=>GeometryRecipe.Boolean(GeometryOperation.Union,Recipe("a"),Recipe("b")),
                "Solid.Subtract"=>GeometryRecipe.Boolean(GeometryOperation.Subtract,Recipe("a"),Recipe("b")),
                "Solid.Intersect"=>GeometryRecipe.Boolean(GeometryOperation.Intersect,Recipe("a"),Recipe("b")),
                "Solid.Prism"=>GeometryRecipe.PolygonPrism(Points<Point2>("profile"),N("elevation"),N("height")),
                "Solid.LoftPolygons"=>GeometryRecipe.PolygonLoft(Points<Point2>("profileA"),N("elevationA"),Points<Point2>("profileB"),N("elevationB")),
                "Solid.LoftCircles"=>GeometryRecipe.CircleLoft(Need<Point3>("centerA"),N("radiusA"),Need<Point3>("centerB"),N("radiusB")),
                "Solid.SweepPolygon"=>GeometryRecipe.PolygonSweep(Points<Point2>("profile"),Points<Point3>("spine")),
                "Solid.SweepCircle"=>GeometryRecipe.CircleSweep(Need<Point2>("center"),N("radius"),Points<Point3>("spine")),
                "Solid.FilletAll"=>GeometryRecipe.Fillet(Recipe("solid"),N("radius")),
                "Solid.ChamferAll"=>GeometryRecipe.Chamfer(Recipe("solid"),N("distance")),
                "Solid.FromLegacy"=>FromLegacy(Need<object>("geometry")),
                _=>throw new GeometryKernelException("unknown_geometry_node","Unknown geometry recipe node.") };
            result.CheckBudget(4096);
            return result;
        }
        catch(GeometryKernelException e){throw new GraphException(e.Message,e.Code,id);}
    }
    private static GeometryRecipe FromLegacy(object geometry)
    {
        var items=GeometryOps.FlattenGeometry(geometry,"Solid.FromLegacy");
        if(items.Count!=1)throw new GeometryKernelException("invalid_recipe","Expected exactly one legacy solid.");
        return GeometryRecipe.FromGeometry(items[0]);
    }

    internal static void CollectOutputs(string outputId,object value,List<GeometryRecipeOutput> output)
    {
        var recipes=new List<GeometryRecipe>();
        Collect(value,0);
        if(recipes.Count==0)throw new GraphException("Рецепт тела пуст.","invalid_recipe",outputId);
        for(int i=0;i<recipes.Count;i++)
            output.Add(new GeometryRecipeOutput(recipes.Count==1?outputId:$"{outputId}_{i}",recipes[i]));
        void Collect(object item,int depth)
        {
            if(depth>ListEngine.MaxNestingDepth||output.Count+recipes.Count>=GraphEngine.MaxCollectionItems)
                throw new GraphException("Слишком много вложенных рецептов.","geometry_budget_exceeded",outputId);
            if(item is GeometryRecipe r){recipes.Add(r);return;}
            if(item is IReadOnlyList<object> list){foreach(var child in list)Collect(child,depth+1);return;}
            throw new GraphException("Выход ожидает рецепт тела.","type_mismatch",outputId);
        }
    }
}
