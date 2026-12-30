using System;
using System.Collections.Generic;
using System.Linq;

namespace Graph.Core;

internal static class SpatialMathNodes
{
    private const string Category = "3D-математика";
    private static PortDescriptor P(string name, string type, string description) => new(name,type,name,description);
    private static NodeDescriptor D(string type, string title, string description, string output, params PortDescriptor[] inputs) =>
        new(type,title,Category,description,output,Array.AsReadOnly(inputs),IsOutputCandidate: output == "GeometryList");

    internal static NodeDescriptor[] Descriptors { get; } =
    {
        D("Vector3.ByComponents", "Вектор XYZ", "Вектор из трёх компонент.", "Vector3",
            P("x","Number","X"),P("y","Number","Y"),P("z","Number","Z")),
        D("Quaternion.ByAxisAngle", "Кватернион", "Правосторонний поворот вокруг оси; угол в градусах.", "Quaternion",
            P("axis","Vector3","Ось поворота"),P("angleDeg","Number","Угол в градусах")),
        D("Matrix4x4.ByTranslation", "Матрица переноса", "Аффинное преобразование переноса.", "Matrix4x4",
            P("vector","Vector3","Вектор переноса")),
        D("Matrix4x4.ByRotation", "Матрица поворота", "Аффинная матрица поворота из кватерниона.", "Matrix4x4",
            P("rotation","Quaternion","Поворот")),
        D("Matrix4x4.ByScale", "Матрица масштаба", "Независимые ненулевые коэффициенты масштаба по XYZ.", "Matrix4x4",
            P("x","Number","Масштаб X"),P("y","Number","Масштаб Y"),P("z","Number","Масштаб Z")),
        D("Matrix4x4.ByCoordinateSystem", "Матрица системы координат", "Из локальных координат в мировые.", "Matrix4x4",
            P("system","CoordinateSystem","Система координат")),
        D("Matrix4x4.Multiply", "Композиция преобразований", "a × b: сначала применяется b, затем a.", "Matrix4x4",
            P("a","Matrix4x4","Внешнее преобразование"),P("b","Matrix4x4","Внутреннее преобразование")),
        D("Matrix4x4.Inverse", "Обратная матрица", "Обратное аффинное преобразование; вырожденная матрица запрещена.", "Matrix4x4",
            P("matrix","Matrix4x4","Обратимая матрица")),
        D("Plane.ByOriginNormal", "Плоскость — точка и нормаль", "Плоскость из начала и ненулевой нормали.", "Plane",
            P("origin","Point3","Точка плоскости"),P("normal","Vector3","Нормаль")),
        D("Plane.ByThreePoints", "Плоскость по трём точкам", "Плоскость по трём неколлинеарным точкам.", "Plane",
            P("a","Point3","Первая точка"),P("b","Point3","Вторая точка"),P("c","Point3","Третья точка")),
        D("CoordinateSystem.ByOriginVectors", "Система координат", "Правая ортонормированная система из начала, направлений X и Y.", "CoordinateSystem",
            P("origin","Point3","Начало"),P("x","Vector3","Ось X"),P("y","Vector3","Направление Y")),
        D("Transform", "Преобразование 3D", "Применяет матрицу к геометрии. Basic отклоняет непредставимые точные формы.", "GeometryList",
            P("geometry","Geometry","Геометрия"),P("matrix","Matrix4x4","Аффинная матрица")),
        D("TransformPoint3D", "Преобразовать точку 3D", "Применяет матрицу к точке XYZ.", "Point3",
            P("point","Point3","Точка"),P("matrix","Matrix4x4","Аффинная матрица")),
        D("Translate", "Перенос (вектор)", "Переносит геометрию на вектор XYZ.", "GeometryList",
            P("geometry","Geometry","Геометрия"),P("vector","Vector3","Вектор")),
        D("Rotate3D", "Поворот 3D", "Правосторонний поворот геометрии вокруг оси через центр; угол в градусах.", "GeometryList",
            P("geometry","Geometry","Геометрия"),P("center","Point3","Центр"),P("axis","Vector3","Ось"),P("angleDeg","Number","Градусы")),
        D("Scale3D", "Масштаб 3D", "Независимый масштаб относительно центра; коэффициенты не равны нулю.", "GeometryList",
            P("geometry","Geometry","Геометрия"),P("center","Point3","Центр"),P("x","Number","Масштаб X"),P("y","Number","Масштаб Y"),P("z","Number","Масштаб Z")),
        D("Mirror3D", "Отражение 3D", "Отражает геометрию через плоскость.", "GeometryList",
            P("geometry","Geometry","Геометрия"),P("plane","Plane","Плоскость")),
        D("Units.Convert", "Конвертация единиц", "Явное преобразование длины между mm, cm, m.", "Number",
            P("value","Number","Длина"),P("from","String","Исходная единица"),P("to","String","Целевая единица"))
    };

    private static readonly HashSet<string> Types = new(Descriptors.Select(d=>d.Type),StringComparer.Ordinal);
    internal static bool Contains(string type) => Types.Contains(type);

    internal static object Execute(NodeExecutionContext context)
    {
        T Port<T>(string name)
        {
            if (context.Inputs.TryGetValue(name,out var value) && value is T typed) return typed;
            throw new GraphException($"Вход «{context.Id}.{name}» должен иметь тип {typeof(T).Name}.",
                "type_mismatch",context.Id,name);
        }
        double Number(string port) => Port<double>(port);
        Point3 Point(string port) => Port<Point3>(port);
        Vector3 Vector(string port) => Port<Vector3>(port);
        Matrix4x4 Matrix(string port) => Port<Matrix4x4>(port);
        double Angle() => Number("angleDeg") % 360 * Math.PI / 180;
        Matrix4x4 Scale() => Matrix4x4.ByScale(Number("x"),Number("y"),Number("z"));
        IReadOnlyList<object> Apply(Matrix4x4 m) => SpatialTransforms.Apply(Port<object>("geometry"),m,context.Id,context.CancellationToken);

        context.CancellationToken.ThrowIfCancellationRequested();
        try
        {
            return context.Type switch
            {
                "Vector3.ByComponents" => GeometryTolerance.Finite(new Vector3(Number("x"),Number("y"),Number("z"))),
                "Quaternion.ByAxisAngle" => Quaternion.ByAxisAngle(Vector("axis"),Angle()),
                "Matrix4x4.ByTranslation" => Matrix4x4.ByTranslation(Vector("vector")),
                "Matrix4x4.ByRotation" => Matrix4x4.ByRotation(Port<Quaternion>("rotation")),
                "Matrix4x4.ByScale" => Scale(),
                "Matrix4x4.ByCoordinateSystem" => Port<CoordinateSystem>("system").ToWorld,
                "Matrix4x4.Multiply" => Matrix("a") * Matrix("b"),
                "Matrix4x4.Inverse" => Matrix("matrix").Inverse(),
                "Plane.ByOriginNormal" => Plane.ByOriginNormal(Point("origin"),Vector("normal")),
                "Plane.ByThreePoints" => Plane.ByThreePoints(Point("a"),Point("b"),Point("c")),
                "CoordinateSystem.ByOriginVectors" => CoordinateSystem.ByOriginVectors(Point("origin"),Vector("x"),Vector("y")),
                "Transform" => Apply(Matrix("matrix")),
                "TransformPoint3D" => Matrix("matrix").Transform(Point("point")),
                "Translate" => Apply(Matrix4x4.ByTranslation(Vector("vector"))),
                "Rotate3D" => Apply(Matrix4x4.About(Point("center"), Matrix4x4.ByRotation(Quaternion.ByAxisAngle(Vector("axis"),Angle())))),
                "Scale3D" => Apply(Matrix4x4.About(Point("center"),Scale())),
                "Mirror3D" => Apply(Matrix4x4.ByReflection(Port<Plane>("plane"))),
                "Units.Convert" => Units.Convert(Number("value"),Units.Parse(Port<string>("from")),Units.Parse(Port<string>("to"))),
                _ => throw new GraphException("Неизвестный математический узел.", "unknown_type", context.Id)
            };
        }
        catch (GraphException ex) when (ex.NodeId == null)
        {
            throw new GraphException(ex.Message,ex.Code,context.Id,ex.Port);
        }
    }
}
