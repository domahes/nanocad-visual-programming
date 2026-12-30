using System;
using System.Collections.Generic;
using System.Linq;

namespace Graph.Core;

public sealed record GeometryMeshOutput(string Id,GeometryMesh Mesh);

internal static class MeshNodes
{
    private static PortDescriptor P(string name,string type,string description)=>new(name,type,name,description);
    private static PortDescriptor M()=>P("mesh","GeometryMesh","Триангулированная сетка");
    private static NodeDescriptor D(string id,string display,string output,string description,params PortDescriptor[] ports)=>
        new(id,display,"Mesh / planar",description,output,Array.AsReadOnly(ports),
            IsOutputCandidate:output is "GeometryMesh" or "GeometryList");
    internal static readonly NodeDescriptor[] Descriptors={
        D("Mesh.ByVerticesIndices","Mesh by vertices","GeometryMesh","Треугольная сетка из вершин и троек индексов (не B-Rep).",
            P("vertices","Point3List","Вершины"),P("indices","NumberList","Индексы треугольников с 0")),
        D("Mesh.Delaunay","Delaunay 2D","GeometryMesh","Триангуляция плоских точек (численная, double).",
            P("sites","PointList","Плоские точки")),
        D("Mesh.Voronoi","Voronoi clipped 2D","GeometryList","Ячейки Вороного, ограниченные прямоугольником; численная геометрия.",
            P("sites","PointList","Плоские точки"),P("minimum","Point","Нижняя граница"),P("maximum","Point","Верхняя граница")),
        D("Mesh.CheckWatertight","Check watertight","Boolean","Проверка инцидентности рёбер, ориентации и дубликатов; не тест самопересечений.",
            M(),P("weldTolerance","Number","Допуск сшивки вершин, 0 означает точное совпадение")),
        D("Mesh.Volume","Mesh algebraic volume","Number","Модуль алгебраического объёма замкнутой ориентированной сетки; не точный CAD-объём.",
            M(),P("weldTolerance","Number","Допуск сшивки")),
        D("Mesh.Smooth","Laplacian smooth","GeometryMesh","Сглаживание внутренних вершин; границы сохраняются, B-Rep не создаётся.",
            M(),P("iterations","Number","1–50 итераций"),P("factor","Number","Коэффициент (0;1]")),
        D("Mesh.Decimate","Grid-cluster decimate","GeometryMesh","Приближённое кластерное упрощение; топология может измениться.",
            M(),P("cellSize","Number","Размер ячейки")),
        D("Mesh.TriangleCount","Triangle count","Number","Число треугольников сетки.",M())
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
        IReadOnlyList<T> List<T>(string name)
        {
            if(values.TryGetValue(name,out var value)&&ListEngine.TryAsTypedList<T>(value,out var list))return list;
            throw new GraphException($"Вход «{id}.{name}» должен быть списком.","type_mismatch",id,name);
        }
        double N(string name)=>Need<double>(name);
        GeometryMesh Mesh()=>Need<GeometryMesh>("mesh");
        int Count(string name,int max)
        {
            double n=N(name);if(!double.IsFinite(n)||n<1||n>max||n!=Math.Truncate(n))
                throw new GeometryKernelException("invalid_mesh","Invalid integer mesh parameter.");
            return (int)n;
        }
        try
        {
            return type switch {
                "Mesh.ByVerticesIndices"=>MeshGeometryOps.FromVertices(List<Point3>("vertices"),List<double>("indices").Select(i=>
                    i>=0&&i<=uint.MaxValue&&i==Math.Truncate(i)?(uint)i:throw new GeometryKernelException("invalid_mesh","Invalid vertex index.")).ToArray()),
                "Mesh.Delaunay"=>PlanarMeshOps.Delaunay(List<Point2>("sites")),
                "Mesh.Voronoi"=>PlanarMeshOps.Voronoi(List<Point2>("sites"),Need<Point2>("minimum"),Need<Point2>("maximum"),id).Cast<object>().ToArray(),
                "Mesh.CheckWatertight"=>MeshGeometryOps.CheckTopology(Mesh(),N("weldTolerance")).IsWatertight,
                "Mesh.Volume"=>Math.Abs(MeshGeometryOps.SignedVolume(Mesh(),N("weldTolerance"))),
                "Mesh.Smooth"=>MeshGeometryOps.Smooth(Mesh(),Count("iterations",50),N("factor")),
                "Mesh.Decimate"=>MeshGeometryOps.Decimate(Mesh(),N("cellSize")),
                "Mesh.TriangleCount"=>(double)Mesh().TriangleCount,
                _=>throw new GeometryKernelException("unknown_geometry_node","Unknown mesh node.") };
        }
        catch(GeometryKernelException e){throw new GraphException(e.Message,e.Code,id);}
    }

    internal static void CollectOutputs(string outputId,object value,List<GeometryMeshOutput> output)
    {
        var meshes=new List<GeometryMesh>();int triangles=output.Sum(m=>m.Mesh.TriangleCount);Collect(value,0);
        if(meshes.Count==0)throw new GraphException("Пустой выход сетки.","invalid_mesh",outputId);
        for(int i=0;i<meshes.Count;i++)
            output.Add(new GeometryMeshOutput(meshes.Count==1?outputId:$"{outputId}_{i}",meshes[i]));
        void Collect(object item,int depth)
        {
            if(depth>ListEngine.MaxNestingDepth||output.Count+meshes.Count>=GraphEngine.MaxCollectionItems)
                throw new GraphException("Слишком много вложенных сеток.","geometry_budget_exceeded",outputId);
            if(item is GeometryMesh mesh)
            {
                triangles=checked(triangles+mesh.TriangleCount);
                if(triangles>1000000)throw new GraphException("Лимит треугольников выхода графа.","geometry_budget_exceeded",outputId);
                meshes.Add(mesh);return;
            }
            if(item is IReadOnlyList<object> list){foreach(var child in list)Collect(child,depth+1);return;}
            throw new GraphException("Выход ожидает сетку.","type_mismatch",outputId);
        }
    }
}
