using System;
using System.Collections.Generic;
using System.Linq;

namespace Graph.Core;

internal static class SurfaceNodes
{
    private const string Category="Точные поверхности 3D";
    private static PortDescriptor P(string n,string type,string description)=>new(n,type,n,description);
    private static PortDescriptor Surface=>P("surface","Surface3D","Точная NURBS поверхность");
    private static PortDescriptor U=>P("u","Number","Параметр U [0,1]");
    private static PortDescriptor V=>P("v","Number","Параметр V [0,1]");
    private static NodeDescriptor D(string type,string name,string description,string output,params PortDescriptor[] ports)=>
        new(type,name,Category,description,output,Array.AsReadOnly(ports),IsOutputCandidate:output is "GeometryList" or "GeometryMesh");

    internal static NodeDescriptor[] Descriptors{get;}=
    {
        D("Surface.ByNurbs","Поверхность NURBS","Точная рациональная тензорная поверхность; сетка точек в порядке u*countV+v.","Surface3D",
            P("countU","Number","Количество точек по U"),P("countV","Number","Количество точек по V"),P("controlPoints","Point3List","Контрольные точки"),
            P("weights","NumberList","Положительные веса"),P("knotsU","NumberList","Узлы U"),P("knotsV","NumberList","Узлы V"),P("degreeU","Number","Степень U"),P("degreeV","Number","Степень V")),
        D("Surface.ByPatch","Билинейная поверхность по четырём углам","Точный билинейный патч; углы могут быть непланарны.","Surface3D",
            P("p00","Point3","U=0,V=0"),P("p01","Point3","U=0,V=1"),P("p10","Point3","U=1,V=0"),P("p11","Point3","U=1,V=1")),
        D("Surface.ByExtrude","Поверхность выдавливания","Точное поступательное выдавливание поддержанной кривой на вектор.","Surface3D",P("curve","Curve3D","Профиль"),P("vector","Vector3","Вектор")),
        D("Surface.ByLoft","Линейчатая поверхность","Точный линейчатый loft двух кривых с совместимым рациональным базисом.","Surface3D",P("a","Curve3D","Первое сечение"),P("b","Curve3D","Второе сечение")),
        D("Surface.ByRevolve","Поверхность вращения","Точная поверхность вращения поддержанной кривой, рациональный угловой базис.","Surface3D",
            P("curve","Curve3D","Профиль"),P("origin","Point3","Точка оси"),P("axis","Vector3","Ось"),P("angleDeg","Number","Угол в градусах")),
        D("Surface.BySweep","Поступательный sweep","Точный sweep по прямой; произвольная кривая траектории требует точного ядра.","Surface3D",P("curve","Curve3D","Профиль"),P("spine","Curve3D","Прямая траектория")),
        D("Surface.PointAtUV","Точка поверхности UV","Точная рациональная параметрическая точка.","Point3",Surface,U,V),
        D("Surface.NormalAtUV","Нормаль поверхности","Единичная нормаль по аналитическим производным Su×Sv.","Vector3",Surface,U,V),
        D("Surface.GaussianCurvature","Гауссова кривизна","Гауссова кривизна по аналитическим частным производным.","Number",Surface,U,V),
        D("Surface.MeanCurvature","Средняя кривизна","Знаковая средняя кривизна с нормалью Su×Sv.","Number",Surface,U,V),
        D("Surface.IsoCurveU","Изокривая U","Фиксирует U, возвращает точную рациональную кривую вдоль V.","Curve3D",Surface,U),
        D("Surface.IsoCurveV","Изокривая V","Фиксирует V, возвращает точную рациональную кривую вдоль U.","Curve3D",Surface,V),
        D("Surface.Tessellate","Тесселяция поверхности","Явная сетка поверхности UV, не точное B-Rep тело.","GeometryMesh",Surface,P("uSegments","Number","Интервалы U"),P("vSegments","Number","Интервалы V")),
        D("Surface.PanelizeQuad","UV-панели (четырёхугольники)","Явная выборка точных точек UV; результат — проволочные панели Polyline3D, не точные B-Rep грани.","GeometryList",
            Surface,P("uSegments","Number","Интервалы U"),P("vSegments","Number","Интервалы V")),
        D("Surface.PanelizeTri","UV-панели (треугольники)","Явная выборка UV и треугольники; результат — проволочные Polyline3D.","GeometryList",
            Surface,P("uSegments","Number","Интервалы U"),P("vSegments","Number","Интервалы V"))
    };
    private static readonly HashSet<string> Types=new(Descriptors.Select(d=>d.Type),StringComparer.Ordinal);
    internal static bool Contains(string type)=>Types.Contains(type);

    private static GeometryMesh Tessellate(NurbsSurface3D surface,int u,int v,System.Threading.CancellationToken token)
    {
        var mesh=surface.Tessellate(u,v,token);return MeshGeometryOps.FromVertices(mesh.Points,mesh.Indices);
    }

    internal static object Execute(NodeExecutionContext c)
    {
        T Port<T>(string p)
        {
            if(c.Inputs.TryGetValue(p,out var value)&&value is T typed)return typed;
            throw new GraphException($"Вход «{c.Id}.{p}» должен иметь тип {typeof(T).Name}.","type_mismatch",c.Id,p);
        }
        IReadOnlyList<T> List<T>(string p)
        {
            if(c.Inputs.TryGetValue(p,out var value)&&ListEngine.TryAsTypedList<T>(value,out var typed))return typed;
            throw new GraphException($"Вход «{c.Id}.{p}» должен содержать список {typeof(T).Name}.","type_mismatch",c.Id,p);
        }
        double N(string p)=>Port<double>(p);
        int I(string p){double n=N(p);if(!double.IsFinite(n)||n!=Math.Truncate(n)||n<1||n>GraphEngine.MaxCollectionItems)
            throw new GraphException("Требуется положительное целое число в пределах лимита.","range_limit",c.Id,p);return(int)n;}
        NurbsSurface3D S()=>Port<NurbsSurface3D>("surface");
        Curve3D C(string p)=>Port<Curve3D>(p);
        Point3 Pt(string p)=>Port<Point3>(p);
        Vector3 Vec(string p)=>Port<Vector3>(p);
        var token=c.CancellationToken;token.ThrowIfCancellationRequested();
        try
        {
            return c.Type switch
            {
                "Surface.ByNurbs"=>new NurbsSurface3D(I("countU"),I("countV"),List<Point3>("controlPoints"),List<double>("weights"),List<double>("knotsU"),List<double>("knotsV"),I("degreeU"),I("degreeV")),
                "Surface.ByPatch"=>SurfaceOperations.ByCorners(Pt("p00"),Pt("p01"),Pt("p10"),Pt("p11")),
                "Surface.ByExtrude"=>SurfaceOperations.ByExtrude(C("curve"),Vec("vector")),
                "Surface.ByLoft"=>SurfaceOperations.ByLoft(C("a"),C("b")),
                "Surface.ByRevolve"=>SurfaceOperations.ByRevolve(C("curve"),Pt("origin"),Vec("axis"),N("angleDeg")/180*Math.PI),
                "Surface.BySweep"=>SurfaceOperations.BySweep(C("curve"),C("spine")),
                "Surface.PointAtUV"=>S().PointAtUV(N("u"),N("v")),
                "Surface.NormalAtUV"=>S().NormalAtUV(N("u"),N("v")),
                "Surface.GaussianCurvature"=>S().CurvatureAtUV(N("u"),N("v")).Gaussian,
                "Surface.MeanCurvature"=>S().CurvatureAtUV(N("u"),N("v")).Mean,
                "Surface.IsoCurveU"=>S().IsoCurveU(N("u")),
                "Surface.IsoCurveV"=>S().IsoCurveV(N("v")),
                "Surface.Tessellate"=>Tessellate(S(),I("uSegments"),I("vSegments"),token),
                "Surface.PanelizeQuad"=>S().Panelize(I("uSegments"),I("vSegments"),false,c.Id,token),
                "Surface.PanelizeTri"=>S().Panelize(I("uSegments"),I("vSegments"),true,c.Id,token),
                _=>throw new GraphException("Неизвестный узел поверхности.","unknown_type",c.Id)
            };
        }
        catch(GeometryKernelException ex){throw new GraphException(ex.Message,ex.Code,c.Id);}
        catch(GraphException ex)when(ex.NodeId==null){throw new GraphException(ex.Message,ex.Code,c.Id,ex.Port);}
    }
}
