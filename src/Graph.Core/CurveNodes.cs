using System;
using System.Collections.Generic;
using System.Linq;

namespace Graph.Core;

internal static class CurveNodes
{
    private const string Category="Точные кривые 3D";
    private static PortDescriptor P(string n,string type,string description)=>new(n,type,n,description);
    private static PortDescriptor Curve=>P("curve","Curve3D","Точная параметрическая кривая");
    private static PortDescriptor Parameter=>P("t","Number","Нормализованный параметр [0,1]");
    private static PortDescriptor Frame=>P("frame","CoordinateSystem","Ортонормированная система координат кривой");
    private static PortDescriptor Plane=>P("plane","Plane","Плоскость");
    private static PortDescriptor Point=>P("point","Point3","Точка");
    private static NodeDescriptor D(string type,string title,string description,string output,params PortDescriptor[] inputs)=>
        new(type,title,Category,description,output,Array.AsReadOnly(inputs),IsOutputCandidate:output=="Polyline3D");

    internal static NodeDescriptor[] Descriptors {get;} =
    {
        D("Curve.Line","Точная прямая 3D","Конечный отрезок в XYZ.","Curve3D",P("start","Point3","Начало"),P("end","Point3","Конец")),
        D("Curve.ArcByThreePoints","Дуга по 3 точкам","Точная круговая дуга через три различные неколлинеарные точки.","Curve3D",P("start","Point3","Начало"),P("mid","Point3","Точка дуги"),P("end","Point3","Конец")),
        D("Curve.ArcByCenterRadius","Дуга (центр/радиус)","Круговая дуга в заданной системе координат; углы в градусах.","Curve3D",Frame,P("radius","Number","Радиус"),P("startDeg","Number","Начальный угол"),P("sweepDeg","Number","Направленный угол обхода")),
        D("Curve.ArcByTangent","Дуга по касательной","Точная круговая дуга по началу, касательной в начале и конечной точке.","Curve3D",P("start","Point3","Начало"),P("tangent","Vector3","Касательная"),P("end","Point3","Конец")),
        D("Curve.Circle","Окружность 3D","Точная окружность в произвольной плоскости.","Curve3D",Frame,P("radius","Number","Радиус")),
        D("Curve.Ellipse","Эллипс 3D","Точный эллипс в произвольной плоскости.","Curve3D",Frame,P("radiusX","Number","Полуось X"),P("radiusY","Number","Полуось Y")),
        D("Curve.Nurbs","NURBS","Рациональная B-сплайн кривая: точки, положительные веса, неубывающий узловой вектор, степень 1..32.","Curve3D",
            P("controlPoints","Point3List","Контрольные точки"),P("weights","NumberList","Рациональные веса"),P("knots","NumberList","Узловой вектор"),P("degree","Number","Степень")),
        D("Curve.PolyCurve","Составная кривая","Последовательное соединение кривых; концы должны совпадать в пределах допуска.","Curve3D",P("curves","CurveList","Кривые в порядке обхода")),
        D("Curve.PointAtParameter","Точка по параметру","Вычисляет точную параметрическую точку.","Point3",Curve,Parameter),
        D("Curve.PointAtLength","Точка по длине","Длина аналитическая для прямой/круга, численное интегрирование для общих кривых.","Point3",Curve,P("length","Number","Длина от начала")),
        D("Curve.TangentAt","Касательная","Единичное направление первой производной.","Vector3",Curve,Parameter),
        D("Curve.NormalAt","Нормаль Френе","Нормаль по второй производной; вырожденная кривизна запрещена.","Vector3",Curve,Parameter),
        D("Curve.FrameAt","Репер Френе","Ортонормированный репер касательная/нормаль/бинормаль.","CoordinateSystem",Curve,Parameter),
        D("Curve.CurvatureAt","Кривизна","Кривизна по первой и второй производным.","Number",Curve,Parameter),
        D("Curve.Length","Длина кривой","Аналитическая длина прямой/круга; ограниченная численная квадратура для NURBS/эллипса.","Number",Curve),
        D("Curve.ClosestPointTo","Ближайшая точка","Аналитически для прямой/круга; для прочих типов ограниченный численный поиск (не сертифицированный глобальный минимум).","Point3",Curve,Point),
        D("Curve.ClosestAnalytical","Аналитический поиск?","Истина, если ближайшая точка вычислена аналитически.","Boolean",Curve,Point),
        D("Curve.DistanceTo","Расстояние до точки","Расстояние до найденной ближайшей точки; для общих кривых численная оценка.","Number",Curve,Point),
        D("Curve.DivideByCount","Деление по числу","Точки через одинаковые длины; включает оба конца.","Point3List",Curve,P("count","Number","Число интервалов")),
        D("Curve.DivideByLength","Деление по длине","Точки с заданным шагом длины; включает конечную точку.","Point3List",Curve,P("length","Number","Шаг")),
        D("Curve.Offset","Офсет кривой","Точный знаковый офсет прямой/круговой кривой в её плоскости; прочие формы отклоняются.","Curve3D",Curve,Plane,P("distance","Number","Положительное значение — налево")),
        D("Curve.Fillet","Скругление угла","Скругляет общую вершину двух последовательных прямых; возвращает точный составной контур.","Curve3D",P("a","Curve3D","Первая прямая"),P("b","Curve3D","Вторая прямая"),P("radius","Number","Радиус")),
        D("Curve.Chamfer","Фаска угла","Снимает фаску в общей вершине двух последовательных прямых.","Curve3D",P("a","Curve3D","Первая прямая"),P("b","Curve3D","Вторая прямая"),P("distance","Number","Отступ вдоль каждой прямой")),
        D("Curve.Trim","Обрезать кривую","Точное ограничение диапазона без дискретизации.","Curve3D",Curve,P("start","Number","Параметр начала"),P("end","Number","Параметр конца")),
        D("Curve.Extend","Продлить прямую","Точное продление прямой; прочие типы отклоняются.","Curve3D",Curve,P("before","Number","До начала"),P("after","Number","После конца")),
        D("Curve.Split","Разрезать кривую","Два точных диапазона исходной кривой.","CurveList",Curve,Parameter),
        D("Curve.Join","Соединить кривые","Соединение двух кривых в пределах линейного допуска.","Curve3D",P("a","Curve3D","Первая кривая"),P("b","Curve3D","Вторая кривая")),
        D("Curve.ProjectOntoPlane","Проекция на плоскость","Точная проекция прямой, NURBS и поддержанных конусов; другие типы отклоняются.","Curve3D",Curve,Plane),
        D("Curve.Reverse","Обратить кривую","Точная обратная параметризация.","Curve3D",Curve),
        D("Curve.Simplify","Упростить кривую","Объединяет точно коллинеарные смежные прямые; не меняет прочую геометрию.","Curve3D",Curve),
        D("Curve.Intersect","Пересечение кривых","Аналитические прямые/коники и поддержанные пары окружностей; общие NURBS-пары отклоняются.","Point3List",P("a","Curve3D","Первая кривая"),P("b","Curve3D","Вторая кривая")),
        D("Curve.IntersectPlane","Пересечение с плоскостью","Аналитическое пересечение прямой/коники с плоскостью.","Point3List",Curve,Plane),
        D("Curve.IsPlanar","Планарность","Проверка опорных точек точных представлений в пределах линейного допуска.","Boolean",Curve),
        D("Curve.IsClosed","Замкнутость","Проверка совпадения конечных точек в пределах линейного допуска.","Boolean",Curve),
        D("Curve.HasSelfIntersection","Самопересечение","Аналитическая проверка прямых, простых коник и составных прямолинейных контуров.","Boolean",Curve),
        D("Curve.Orientation","Ориентация CW/CCW","Направление обхода коники или замкнутого прямолинейного контура относительно заданной плоскости.","String",Curve,Plane),
        D("Curve.Tessellate","Аппроксимация для preview","Явно дискретизирует точную кривую в Polyline3D; это не точная CAD-кривая.","Polyline3D",Curve,P("segments","Number","Число интервалов параметра"))
    };
    private static readonly HashSet<string> Types=new(Descriptors.Select(d=>d.Type),StringComparer.Ordinal);
    internal static bool Contains(string type)=>Types.Contains(type);

    internal static object Execute(NodeExecutionContext c)
    {
        T Port<T>(string p)
        {
            if(c.Inputs.TryGetValue(p,out var value)&&value is T typed)return typed;
            throw new GraphException($"Вход «{c.Id}.{p}» должен иметь тип {typeof(T).Name}.","type_mismatch",c.Id,p);
        }
        IReadOnlyList<T> List<T>(string p)
        {
            if(c.Inputs.TryGetValue(p,out var value) && ListEngine.TryAsTypedList<T>(value,out var typed))return typed;
            throw new GraphException($"Вход «{c.Id}.{p}» должен содержать список {typeof(T).Name}.","type_mismatch",c.Id,p);
        }
        int Integer(string p)
        {
            double x=Port<double>(p);
            if(!double.IsFinite(x)||x!=Math.Truncate(x)||x<1||x>GraphEngine.MaxCollectionItems)
                throw new GraphException("Требуется целое положительное число в пределах лимита.","range_limit",c.Id,p);
            return (int)x;
        }
        Point3 Pt(string p)=>Port<Point3>(p);
        double Num(string p)=>Port<double>(p);
        double Rad(string p)=>GeometryTolerance.Finite(Num(p)/180*Math.PI);
        Curve3D C(string p="curve")=>Port<Curve3D>(p);
        Plane Pl()=>Port<Plane>("plane");
        CoordinateSystem F()=>Port<CoordinateSystem>("frame");
        var token=c.CancellationToken;token.ThrowIfCancellationRequested();
        try
        {
            return c.Type switch
            {
                "Curve.Line"=>new LineCurve3D(Pt("start"),Pt("end")),
                "Curve.ArcByThreePoints"=>ArcCurve3D.ByThreePoints(Pt("start"),Pt("mid"),Pt("end")),
                "Curve.ArcByCenterRadius"=>new ArcCurve3D(F(),Num("radius"),Rad("startDeg"),Rad("sweepDeg")),
                "Curve.ArcByTangent"=>ArcCurve3D.ByStartTangentEnd(Pt("start"),Port<Vector3>("tangent"),Pt("end")),
                "Curve.Circle"=>new CircleCurve3D(F(),Num("radius")),
                "Curve.Ellipse"=>new EllipseCurve3D(F(),Num("radiusX"),Num("radiusY")),
                "Curve.Nurbs"=>new NurbsCurve3D(List<Point3>("controlPoints"),List<double>("weights"),List<double>("knots"),Integer("degree")),
                "Curve.PolyCurve"=>new PolyCurve3D(List<Curve3D>("curves")),
                "Curve.PointAtParameter"=>C().PointAt(Num("t")),
                "Curve.PointAtLength"=>C().PointAtLength(Num("length"),cancellationToken:token),
                "Curve.TangentAt"=>C().TangentAt(Num("t")),
                "Curve.NormalAt"=>C().NormalAt(Num("t")),
                "Curve.FrameAt"=>C().FrameAt(Num("t")),
                "Curve.CurvatureAt"=>C().CurvatureAt(Num("t")),
                "Curve.Length"=>C().Length(cancellationToken:token),
                "Curve.ClosestPointTo"=>C().ClosestPointTo(Pt("point"),token).Point,
                "Curve.ClosestAnalytical"=>C().ClosestPointTo(Pt("point"),token).Analytical,
                "Curve.DistanceTo"=>C().ClosestPointTo(Pt("point"),token).Distance,
                "Curve.DivideByCount"=>C().DivideByCount(Integer("count"),cancellationToken:token),
                "Curve.DivideByLength"=>C().DivideByLength(Num("length"),cancellationToken:token),
                "Curve.Offset"=>CurveOperations.Offset(C(),Pl(),Num("distance")),
                "Curve.Fillet"=>CurveOperations.Corner(C("a"),C("b"),Num("radius"),true),
                "Curve.Chamfer"=>CurveOperations.Corner(C("a"),C("b"),Num("distance"),false),
                "Curve.Trim"=>C().Trim(Num("start"),Num("end")),
                "Curve.Extend"=>CurveOperations.Extend(C(),Num("before"),Num("after")),
                "Curve.Split"=>C().Split(Num("t")),
                "Curve.Join"=>new PolyCurve3D(new[]{C("a"),C("b")}),
                "Curve.ProjectOntoPlane"=>CurveOperations.ProjectOntoPlane(C(),Pl()),
                "Curve.Reverse"=>C().Reverse(),
                "Curve.Simplify"=>CurveOperations.Simplify(C()),
                "Curve.Intersect"=>CurveOperations.Intersect(C("a"),C("b"),cancellationToken:token),
                "Curve.IntersectPlane"=>CurveOperations.Intersect(C(),Pl(),cancellationToken:token),
                "Curve.IsPlanar"=>CurveOperations.IsPlanar(C()),
                "Curve.IsClosed"=>C().IsClosed(),
                "Curve.HasSelfIntersection"=>CurveOperations.HasSelfIntersection(C(),cancellationToken:token),
                "Curve.Orientation"=>CurveOperations.Orientation(C(),Pl()),
                "Curve.Tessellate"=>C().Tessellate(Integer("segments"),c.Id,token),
                _=>throw new GraphException("Неизвестный узел кривой.","unknown_type",c.Id)
            };
        }
        catch(GraphException ex)when(ex.NodeId==null){throw new GraphException(ex.Message,ex.Code,c.Id,ex.Port);}
    }
}
