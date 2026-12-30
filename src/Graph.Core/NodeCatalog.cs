using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Encodings.Web;
using System.Text.Json;

[assembly: InternalsVisibleTo("Graph.Extensions.Tests")]

namespace Graph.Core;

public sealed record PortDescriptor(string Name, string Type, string DisplayName, string Description);

public sealed record NodeDescriptor(
    string Type,
    string DisplayName,
    string Category,
    string Description,
    string OutputType,
    IReadOnlyList<PortDescriptor> Inputs,
    bool HasNumericValue = false,
    bool IsOutputCandidate = false,
    IReadOnlyList<string>? Constraints = null,
    bool HasBooleanValue = false,
    bool HasStringValue = false)
{
    public IReadOnlyList<string> Constraints { get; init; } = Constraints ?? Array.Empty<string>();
}

/// <summary>Machine-readable catalog of node types, per-port data types, and metadata used by the parser, editor, and MCP.</summary>
public static class NodeCatalog
{
    private static PortDescriptor P(string name, string type, string description) =>
        new(name, type, name, description);

    private static IReadOnlyList<PortDescriptor> PortsOf(params PortDescriptor[] ports) =>
        ports.Length == 0 ? Array.Empty<PortDescriptor>() : Array.AsReadOnly(ports);

    private static IReadOnlyList<string> Rules(params string[] rules) =>
        rules.Length == 0 ? Array.Empty<string>() : Array.AsReadOnly(rules);

    private static readonly NodeDescriptor[] Descriptors =
    {
        // Ввод (3)
        new("Number", "Число", "Ввод", "Конечное вещественное число.", "Number",
            PortsOf(), HasNumericValue: true, Constraints: Rules("Конечное число (не NaN и не Infinity)")),
        new("Boolean", "Логическое", "Ввод", "Логическое значение (истина или ложь).", "Boolean",
            PortsOf(), HasBooleanValue: true),
        new("String", "Текст", "Ввод", "Строковое значение.", "String",
            PortsOf(), HasStringValue: true),

        new("Relay", "Реле", "Граф", "Именованное подключение: передаёт входное значение без изменений.", "Any",
            PortsOf(P("value", "Any", "Входное значение"))),

        // Only the previously captured value is available to the evaluator.
        new("AiPromptNode", "Запрос к ИИ", "AI / MCP", "Текстовый ответ модели. Обновляется вручную.", "String", PortsOf()),
        new("McpToolNode", "Инструмент MCP", "AI / MCP", "Ответ разрешённого инструмента MCP. Обновляется вручную.", "String", PortsOf()),

        // Математика (11)
        new("Add", "Сложение", "Математика", "Сумма двух чисел.", "Number",
            PortsOf(P("a", "Number", "Первое слагаемое"), P("b", "Number", "Второе слагаемое")),
            Constraints: Rules("Результат должен быть конечным числом")),
        new("Subtract", "Вычитание", "Математика", "Разность двух чисел (a - b).", "Number",
            PortsOf(P("a", "Number", "Уменьшаемое"), P("b", "Number", "Вычитаемое"))),
        new("Multiply", "Умножение", "Математика", "Произведение двух чисел.", "Number",
            PortsOf(P("a", "Number", "Первый множитель"), P("b", "Number", "Второй множитель"))),
        new("Divide", "Деление", "Математика", "Частное двух чисел (a / b).", "Number",
            PortsOf(P("a", "Number", "Делимое"), P("b", "Number", "Делитель")),
            Constraints: Rules("Делитель b не должен быть равен 0")),
        new("Power", "Степень", "Математика", "Возведение числа в степень (base ^ exp).", "Number",
            PortsOf(P("base", "Number", "Основание"), P("exp", "Number", "Показатель степени"))),
        new("Abs", "Модуль", "Математика", "Абсолютное значение числа.", "Number",
            PortsOf(P("x", "Number", "Число"))),
        new("Round", "Округление", "Математика", "Округление числа до ближайшего целого.", "Number",
            PortsOf(P("x", "Number", "Число"))),
        new("Min", "Минимум", "Математика", "Меньшее из двух чисел.", "Number",
            PortsOf(P("a", "Number", "Первое число"), P("b", "Number", "Второе число"))),
        new("Max", "Максимум", "Математика", "Большее из двух чисел.", "Number",
            PortsOf(P("a", "Number", "Первое число"), P("b", "Number", "Второе число"))),
        new("Sin", "Синус", "Математика", "Синус угла в градусах.", "Number",
            PortsOf(P("deg", "Number", "Угол в градусах"))),
        new("Cos", "Косинус", "Математика", "Косинус угла в градусах.", "Number",
            PortsOf(P("deg", "Number", "Угол в градусах"))),

        // Логика (7)
        new("Equal", "Равно", "Логика", "Проверка равенства двух чисел (a == b).", "Boolean",
            PortsOf(P("a", "Number", "Первое число"), P("b", "Number", "Второе число"))),
        new("Less", "Меньше", "Логика", "Проверка неравенства (a < b).", "Boolean",
            PortsOf(P("a", "Number", "Первое число"), P("b", "Number", "Второе число"))),
        new("Greater", "Больше", "Логика", "Проверка неравенства (a > b).", "Boolean",
            PortsOf(P("a", "Number", "Первое число"), P("b", "Number", "Второе число"))),
        new("And", "И", "Логика", "Логическое И (a && b).", "Boolean",
            PortsOf(P("a", "Boolean", "Первое условие"), P("b", "Boolean", "Второе условие"))),
        new("Or", "ИЛИ", "Логика", "Логическое ИЛИ (a || b).", "Boolean",
            PortsOf(P("a", "Boolean", "Первое условие"), P("b", "Boolean", "Второе условие"))),
        new("Not", "НЕ", "Логика", "Логическое отрицание (!a).", "Boolean",
            PortsOf(P("a", "Boolean", "Условие"))),
        new("If", "Условие", "Логика", "Выбор значения по условию.", "Any",
            PortsOf(
                P("cond", "Boolean", "Условие"),
                P("then", "Any", "Если истина"),
                P("else", "Any", "Если ложь"))),

        // Списки (7)
        new("Range", "Диапазон", "Списки", "Список чисел с заданным началом, шагом и количеством.", "NumberList",
            PortsOf(
                P("start", "Number", "Начальное значение"),
                P("step", "Number", "Шаг"),
                P("count", "Number", "Количество элементов")),
            Constraints: Rules("count — целое число от 1 до 4096")),
        new("LinSpace", "Интервал", "Списки", "Равномерно распределённые числа от start до end.", "NumberList",
            PortsOf(
                P("start", "Number", "Начало интервала"),
                P("end", "Number", "Конец интервала"),
                P("count", "Number", "Количество точек")),
            Constraints: Rules("count — целое число от 1 до 4096")),
        new("ListCount", "Длина списка", "Списки", "Количество элементов в списке.", "Number",
            PortsOf(P("list", "List", "Список"))),
        new("ListGet", "Элемент списка", "Списки", "Получить элемент списка по индексу (с 0).", "Any",
            PortsOf(P("list", "List", "Список"), P("index", "Number", "Индекс элемента"))),
        new("ListJoin", "Объединить", "Списки", "Объединяет два геометрических узла или списка в один.", "GeometryList",
            PortsOf(P("a", "Geometry", "Первая геометрия"), P("b", "Geometry", "Вторая геометрия")),
            IsOutputCandidate: true),
        new("GridPoints", "Сетка точек", "Списки", "Прямоугольная сетка точек на плоскости XY.", "PointList",
            PortsOf(
                P("originX", "Number", "Начало X"),
                P("originY", "Number", "Начало Y"),
                P("stepX", "Number", "Шаг по X"),
                P("stepY", "Number", "Шаг по Y"),
                P("countX", "Number", "Колонок по X"),
                P("countY", "Number", "Рядов по Y")),
            Constraints: Rules("countX * countY <= 4096")),
        new("PointsZip", "Точки из списков", "Списки", "Собирает список точек из списков координат X и Y.", "PointList",
            PortsOf(P("xs", "NumberList", "Координаты X"), P("ys", "NumberList", "Координаты Y")),
            Constraints: Rules("Списки xs и ys должны быть одной длины")),
        new("ListFlatten", "Выровнять список", "Списки", "Убирает вложенность списка на указанную глубину (0 — полностью).", "List",
            PortsOf(P("list", "List", "Список"), P("depth", "Number", "Глубина (0 — полностью)"))),
        new("ListTranspose", "Транспонировать", "Списки", "Меняет местами строки и столбцы во вложенном списке.", "List",
            PortsOf(P("list", "List", "Вложенный список"))),
        new("ListChop", "Разбить список", "Списки", "Делит список на подсписки фиксированной длины.", "List",
            PortsOf(P("list", "List", "Список"), P("length", "Number", "Размер подсписка"))),
        new("ListGroupByKey", "Группировать по ключу", "Списки", "Группирует элементы списка по списку ключей.", "List",
            PortsOf(P("list", "List", "Список"), P("keys", "List", "Ключи"))),
        new("ListFilterByBoolMask", "Фильтр по маске", "Списки", "Оставляет элементы списка, для которых маска равна true.", "List",
            PortsOf(P("list", "List", "Список"), P("mask", "List", "Логическая маска"))),
        new("ListSortByKey", "Сортировать по ключу", "Списки", "Стабильно сортирует список по возрастанию ключей.", "List",
            PortsOf(P("list", "List", "Список"), P("keys", "List", "Ключи"))),
        new("ListUniqueItems", "Уникальные элементы", "Списки", "Удаляет дубликаты с сохранением порядка.", "List",
            PortsOf(P("list", "List", "Список"))),

        // Геометрия (9)
        new("Point", "Точка", "Геометрия", "Точка на плоскости XY.", "Point",
            PortsOf(P("x", "Number", "Координата X"), P("y", "Number", "Координата Y"))),
        new("Line", "Отрезок", "Геометрия", "Отрезок между двумя различными точками.", "Line",
            PortsOf(P("start", "Point", "Начальная точка"), P("end", "Point", "Конечная точка")),
            IsOutputCandidate: true,
            Constraints: Rules("Точки start и end не должны совпадать")),
        new("Circle", "Окружность", "Геометрия", "Окружность по центру и радиусу.", "Circle",
            PortsOf(P("center", "Point", "Центр"), P("radius", "Number", "Радиус")),
            IsOutputCandidate: true,
            Constraints: Rules("Радиус должен быть больше 0")),
        new("Arc", "Дуга", "Геометрия", "Дуга по центру, радиусу и углам в градусах.", "Arc",
            PortsOf(
                P("center", "Point", "Центр"),
                P("radius", "Number", "Радиус"),
                P("startAngle", "Number", "Начальный угол, град"),
                P("endAngle", "Number", "Конечный угол, град")),
            IsOutputCandidate: true,
            Constraints: Rules("Радиус должен быть больше 0")),
        new("Polyline", "Полилиния", "Геометрия", "Незамкнутая полилиния по списку точек.", "Polyline",
            PortsOf(P("points", "PointList", "Список точек")),
            IsOutputCandidate: true,
            Constraints: Rules("Минимум 2 точки")),
        new("LineChain", "Цепочка отрезков", "Геометрия", "Последовательные отрезки, соединяющие список точек.", "GeometryList",
            PortsOf(P("points", "PointList", "Список точек")),
            IsOutputCandidate: true,
            Constraints: Rules("Минимум 2 точки")),
        new("LineZip", "Отрезки по парам", "Геометрия", "Отрезки между соответствующими точками двух списков.", "GeometryList",
            PortsOf(P("starts", "PointList", "Начальные точки"), P("ends", "PointList", "Конечные точки")),
            IsOutputCandidate: true,
            Constraints: Rules("Списки starts и ends должны быть одной длины")),
        new("CircleAtPoints", "Окружности в точках", "Геометрия", "Окружности заданного радиуса в каждой точке списка.", "GeometryList",
            PortsOf(P("centers", "PointList", "Список центров"), P("radius", "Number", "Радиус")),
            IsOutputCandidate: true,
            Constraints: Rules("Радиус должен быть больше 0")),
        new("TotalLength", "Суммарная длина", "Геометрия", "Общая длина геометрического объекта или списка.", "Number",
            PortsOf(P("geometry", "Geometry", "Геометрия или список"))),
        new("Spline", "Сплайн", "Геометрия", "Гладкая сплайновая кривая по контрольным точкам.", "Geometry",
            PortsOf(P("points", "PointList", "Контрольные точки"), P("closed", "Boolean", "Замкнутый")),
            IsOutputCandidate: true,
            Constraints: Rules("Минимум 2 точки (3 для замкнутого)")),

        // Преобразования (6)
        new("Move", "Перенос", "Преобразования", "Сдвигает геометрию на вектор (dx, dy).", "GeometryList",
            PortsOf(
                P("geometry", "Geometry", "Исходная геометрия"),
                P("dx", "Number", "Сдвиг по X"),
                P("dy", "Number", "Сдвиг по Y")),
            IsOutputCandidate: true),
        new("Rotate", "Поворот", "Преобразования", "Поворачивает геометрию вокруг (cx, cy) на angleDeg градусов.", "GeometryList",
            PortsOf(
                P("geometry", "Geometry", "Исходная геометрия"),
                P("cx", "Number", "Центр поворота X"),
                P("cy", "Number", "Центр поворота Y"),
                P("angleDeg", "Number", "Угол поворота, град")),
            IsOutputCandidate: true),
        new("Scale", "Масштаб", "Преобразования", "Масштабирует геометрию относительно (cx, cy).", "GeometryList",
            PortsOf(
                P("geometry", "Geometry", "Исходная геометрия"),
                P("cx", "Number", "Центр масштабирования X"),
                P("cy", "Number", "Центр масштабирования Y"),
                P("factor", "Number", "Коэффициент масштаба")),
            IsOutputCandidate: true,
            Constraints: Rules("factor != 0")),
        new("Mirror", "Отражение", "Преобразования", "Отражает геометрию относительно прямой p1→p2.", "GeometryList",
            PortsOf(
                P("geometry", "Geometry", "Исходная геометрия"),
                P("p1", "Point", "Первая точка оси"),
                P("p2", "Point", "Вторая точка оси")),
            IsOutputCandidate: true,
            Constraints: Rules("Точки оси не должны совпадать")),
        new("ArrayLinear", "Линейный массив", "Преобразования", "Повторяет геометрию count раз с шагом (dx, dy).", "GeometryList",
            PortsOf(
                P("geometry", "Geometry", "Исходная геометрия"),
                P("dx", "Number", "Шаг по X"),
                P("dy", "Number", "Шаг по Y"),
                P("count", "Number", "Количество копий")),
            IsOutputCandidate: true,
            Constraints: Rules("count — целое число от 1 до 4096")),
        new("ArrayRadial", "Радиальный массив", "Преобразования", "Повторяет геометрию count раз по кругу вокруг (cx, cy).", "GeometryList",
            PortsOf(
                P("geometry", "Geometry", "Исходная геометрия"),
                P("cx", "Number", "Центр массива X"),
                P("cy", "Number", "Центр массива Y"),
                P("count", "Number", "Количество копий"),
                P("totalAngleDeg", "Number", "Полный угол, град")),
            IsOutputCandidate: true,
            Constraints: Rules("count — целое число от 1 до 4096")),

        // 3D-геометрия (8)
        new("Point3D", "Точка 3D", "3D-геометрия", "Точка в пространстве XYZ.", "Point3",
            PortsOf(
                P("x", "Number", "Координата X"),
                P("y", "Number", "Координата Y"),
                P("z", "Number", "Координата Z"))),
        new("Points3DZip", "Точки 3D из списков", "3D-геометрия", "Собирает список 3D-точек из списков X, Y и Z.", "Point3List",
            PortsOf(
                P("xs", "NumberList", "Координаты X"),
                P("ys", "NumberList", "Координаты Y"),
                P("zs", "NumberList", "Координаты Z")),
            Constraints: Rules("Списки xs, ys и zs должны быть одной длины")),
        new("Line3D", "Отрезок 3D", "3D-геометрия", "Пространственный отрезок между двумя различными 3D-точками.", "Line3D",
            PortsOf(
                P("start", "Point3", "Начальная точка 3D"),
                P("end", "Point3", "Конечная точка 3D")),
            IsOutputCandidate: true,
            Constraints: Rules("Точки start и end не должны совпадать")),
        new("Polyline3D", "Полилиния 3D", "3D-геометрия", "Незамкнутая пространственная полилиния по списку 3D-точек.", "Polyline3D",
            PortsOf(P("points", "Point3List", "Список 3D-точек")),
            IsOutputCandidate: true,
            Constraints: Rules("Минимум 2 точки")),
        new("Box3D", "Параллелепипед 3D", "3D-геометрия", "Твердотельный параллелепипед (Solid3d) по точке угла и размерам.", "Solid3D",
            PortsOf(
                P("origin", "Point3", "Минимальный угол XYZ"),
                P("width", "Number", "Ширина по X (> 0)"),
                P("depth", "Number", "Глубина по Y (> 0)"),
                P("height", "Number", "Высота по Z (> 0)")),
            IsOutputCandidate: true,
            Constraints: Rules("width, depth и height должны быть больше 0")),
        new("Extrude", "Выдавливание 3D", "3D-геометрия", "Выдавливает замкнутую полилинию или окружность вдоль оси +Z в Solid3d.", "Solid3D",
            PortsOf(
                P("profile", "Geometry", "Замкнутый 2D-контур (Polyline или Circle)"),
                P("height", "Number", "Высота выдавливания (> 0)"),
                P("elevation", "Number", "Отметка основания Z")),
            IsOutputCandidate: true,
            Constraints: Rules("height > 0, замкнутый контур ненулевой площади")),
        new("Move3D", "Перенос 3D", "3D-геометрия", "Сдвигает 2D/3D-геометрию на вектор (dx, dy, dz).", "GeometryList",
            PortsOf(
                P("geometry", "Geometry", "Исходная геометрия"),
                P("dx", "Number", "Сдвиг по X"),
                P("dy", "Number", "Сдвиг по Y"),
                P("dz", "Number", "Сдвиг по Z")),
            IsOutputCandidate: true),
        new("ArrayLinear3D", "Линейный массив 3D", "3D-геометрия", "Повторяет 2D/3D-геометрию count раз с шагом (dx, dy, dz).", "GeometryList",
            PortsOf(
                P("geometry", "Geometry", "Исходная геометрия"),
                P("dx", "Number", "Шаг по X"),
                P("dy", "Number", "Шаг по Y"),
                P("dz", "Number", "Шаг по Z"),
                P("count", "Number", "Количество копий")),
            IsOutputCandidate: true,
            Constraints: Rules("count — целое число от 1 до 4096")),
        new("Arc3D", "Дуга 3D", "3D-геометрия", "Пространственная дуга по трём точкам.", "Line3D",
            PortsOf(
                P("start", "Point3", "Начальная точка"),
                P("mid", "Point3", "Промежуточная точка"),
                P("end", "Point3", "Конечная точка")),
            IsOutputCandidate: true),
        new("Loft", "Лофт 3D", "3D-геометрия", "Твердотельный переход между двумя замкнутыми контурами по высоте.", "Solid3D",
            PortsOf(
                P("profileA", "Geometry", "Нижний замкнутый контур"),
                P("profileB", "Geometry", "Верхний замкнутый контур"),
                P("elevationA", "Number", "Отметка Z контура A"),
                P("elevationB", "Number", "Отметка Z контура B")),
            IsOutputCandidate: true),
        new("Sweep", "Вытягивание по пути", "3D-геометрия", "Вытягивает замкнутый 2D-контур вдоль 3D-кривой.", "Solid3D",
            PortsOf(
                P("profile", "Geometry", "Замкнутый 2D-контур"),
                P("path", "Geometry", "Направляющая кривая")),
            IsOutputCandidate: true),
        new("SolidUnion", "Объединение тел", "3D-геометрия", "Булево объединение двух 3D-тел (Solid3d Union).", "Solid3D",
            PortsOf(P("a", "Geometry", "Тело A"), P("b", "Geometry", "Тело B")),
            IsOutputCandidate: true),
        new("SolidSubtract", "Вычитание тел", "3D-геометрия", "Булево вычитание тела B из тела A (Solid3d Subtract).", "Solid3D",
            PortsOf(P("a", "Geometry", "Тело A"), P("b", "Geometry", "Вычитаемое тело B")),
            IsOutputCandidate: true),
        new("SolidIntersect", "Пересечение тел", "3D-геометрия", "Булево пересечение двух 3D-тел (Solid3d Intersect).", "Solid3D",
            PortsOf(P("a", "Geometry", "Тело A"), P("b", "Geometry", "Тело B")),
            IsOutputCandidate: true),

        // Оформление (7)
        new("Text", "Текст DWG", "Оформление", "Однострочная текстовая подпись DWG (DBText).", "Geometry",
            PortsOf(
                P("position", "Point", "Точка вставки"),
                P("text", "String", "Текст"),
                P("height", "Number", "Высота текста (> 0)"),
                P("rotationDeg", "Number", "Поворот, град")),
            IsOutputCandidate: true),
        new("MText", "Многострочный текст", "Оформление", "Многострочная выноска/примечание DWG (MText).", "Geometry",
            PortsOf(
                P("position", "Point", "Точка вставки"),
                P("text", "String", "Текст"),
                P("height", "Number", "Высота текста (> 0)"),
                P("width", "Number", "Ширина столбца")),
            IsOutputCandidate: true),
        new("DimensionAligned", "Размер выровненный", "Оформление", "Выровненный линейный размер DWG (AlignedDimension).", "Geometry",
            PortsOf(
                P("start", "Point", "Первая точка размера"),
                P("end", "Point", "Вторая точка размера"),
                P("offset", "Number", "Вынос размерной линии"),
                P("textOverride", "String", "Переопределение текста (или пусто)")),
            IsOutputCandidate: true),
        new("Hatch", "Штриховка", "Оформление", "Штриховка замкнутого контура DWG (Hatch).", "Geometry",
            PortsOf(
                P("boundary", "Geometry", "Замкнутый контур (Polyline или Circle)"),
                P("pattern", "String", "Образец штриховки (ANSI31, SOLID)"),
                P("scale", "Number", "Масштаб штриховки (> 0)")),
            IsOutputCandidate: true),
        new("BlockInsert", "Вставка блока", "Оформление", "Создаёт/вставляет блок DWG с атрибутами.", "Geometry",
            PortsOf(
                P("name", "String", "Имя блока"),
                P("position", "Point", "Точка вставки"),
                P("scale", "Number", "Масштаб (> 0)"),
                P("rotationDeg", "Number", "Поворот, град")),
            IsOutputCandidate: true),
        new("BlockSetAttr", "Задать атрибут блока", "Оформление", "Записывает значение атрибута в объект вставки блока.", "Geometry",
            PortsOf(
                P("block", "Geometry", "Вставка блока"),
                P("tag", "String", "Имя атрибута (TAG)"),
                P("value", "String", "Значение атрибута")),
            IsOutputCandidate: true),
        new("BlockGetAttr", "Читать атрибут блока", "Оформление", "Читает значение атрибута из вставки блока.", "String",
            PortsOf(
                P("block", "Geometry", "Вставка блока"),
                P("tag", "String", "Имя атрибута (TAG)"))),

        // Таблицы (3)
        new("TableFromBim", "Таблица из BIM", "Таблицы", "Формирует табличный JSON спецификации по BIM-метаданным геометрии.", "String",
            PortsOf(P("geometry", "Geometry", "Геометрия или список"))),
        new("TableToCsv", "Таблица в CSV", "Таблицы", "Преобразует табличный JSON ({columns, rows}) в RFC-4180 CSV.", "String",
            PortsOf(P("tableJson", "String", "Табличный JSON"))),
        new("TableFromCsv", "CSV в таблицу", "Таблицы", "Разбирает CSV-текст в табличный JSON ({columns, rows}).", "String",
            PortsOf(P("csv", "String", "Текст CSV"))),

        // BIM (3)
        new("BimElement", "BIM-элемент", "BIM", "Назначает геометрии BIM-метаданные (категория, марка, материал, уровень, слой).", "BimElement",
            PortsOf(
                P("geometry", "Geometry", "Геометрия элемента"),
                P("category", "String", "Категория (Column, Slab, Brace, …)"),
                P("mark", "String", "Марка элемента"),
                P("material", "String", "Материал"),
                P("level", "String", "Уровень / отметка"),
                P("layer", "String", "Слой DWG")),
            IsOutputCandidate: true,
            Constraints: Rules("Поле category обязательно, секреты запрещены")),
        new("TotalVolume", "Суммарный объём", "BIM", "Общий объём твёрдых 3D-тел (Box3D, Extrude).", "Number",
            PortsOf(P("geometry", "Geometry", "Геометрия или список"))),
        new("BimTakeoff", "Ведомость BIM", "BIM", "Формирует JSON-ведомость объёмов, длин и марок по категориям BIM.", "String",
            PortsOf(P("geometry", "Geometry", "Геометрия или список"))),

        // CAD (7)
        new("SelectEntity", "Объект CAD", "CAD", "Выбирает объект из активной выборки или модели по Handle (пустая строка — первый выбранный).", "CadEntity",
            PortsOf(P("handle", "String", "Handle объекта (или пусто для выборки)")),
            Constraints: Rules("Требует активный снимок CAD (Live CAD)")),
        new("SelectEntitiesByLayer", "Объекты слоя", "CAD", "Возвращает все объекты модели на указанном слое (пусто или * — вся модель).", "CadEntityList",
            PortsOf(P("layer", "String", "Имя слоя DWG (пусто или * — все)"))),
        new("GetEntityGeometry", "Геометрия CAD", "CAD", "Извлекает 2D/3D-геометрию из объекта или списка объектов CAD.", "Geometry",
            PortsOf(P("entity", "Any", "Объект или список объектов CAD")),
            IsOutputCandidate: true),
        new("GetEntityProps", "Свойства CAD", "CAD", "Читает свойство объекта CAD (handle, type, layer, color, length, area, volume) или JSON-сводку.", "String",
            PortsOf(
                P("entity", "Any", "Объект или список объектов CAD"),
                P("property", "String", "Имя свойства (или пусто для JSON)"))),
        new("GetBimProperty", "Свойство BIM", "CAD", "Читает BIM-поле объекта CAD (category, mark, material, level, layer).", "String",
            PortsOf(
                P("entity", "Any", "Объект или список объектов CAD"),
                P("field", "String", "Имя поля BIM"))),
        new("FilterByLayer", "Фильтр по слою", "CAD", "Отбирает объекты CAD на указанном слое без учёта регистра.", "CadEntityList",
            PortsOf(
                P("entities", "Any", "Объект или список объектов CAD"),
                P("layer", "String", "Имя слоя DWG"))),
        new("FilterByBim", "Фильтр по BIM", "CAD", "Отбирает объекты CAD по категории и марке BIM (пусто или * — без ограничения).", "CadEntityList",
            PortsOf(
                P("entities", "Any", "Объект или список объектов CAD"),
                P("category", "String", "Категория BIM (или пусто)"),
                P("mark", "String", "Марка BIM (или пусто)"))),

        // Контролы (5)
        new("NumberSlider", "Ползунок", "Контролы", "Вещественное число с интерактивным ползунком на канве.", "Number",
            PortsOf(), HasNumericValue: true, Constraints: Rules("Конечное число")),
        new("IntegerSlider", "Целый ползунок", "Контролы", "Целое число с интерактивным ползунком (шаг 1).", "Number",
            PortsOf(), HasNumericValue: true, Constraints: Rules("Округляется до целого")),
        new("Toggle", "Переключатель", "Контролы", "Логический переключатель (Вкл / Выкл).", "Boolean",
            PortsOf(), HasBooleanValue: true),
        new("LayerPicker", "Выбор слоя", "Контролы", "Выбор имени слоя из активного чертежа nanoCAD или ручной ввод.", "String",
            PortsOf(), HasStringValue: true),
        new("Dropdown", "Выпадающий список", "Контролы", "Выбор значения из инженерного пресета или ручной ввод.", "String",
            PortsOf(), HasStringValue: true),

        // Выражения (2)
        new("CodeBlock", "Блок кода", "Выражения", "Выражение, формула, список или диапазон Dynamo-стиля (0..100..10, sqrt(3^2+4^2)).", "Any",
            PortsOf(), HasStringValue: true, Constraints: Rules("Без I/O, сети и рефлексии")),
        new("Formula", "Формула (x, y)", "Выражения", "Вычисляет выражение с входными переменными x и y.", "Any",
            PortsOf(
                P("expr", "String", "Выражение (например x * 2 + y)"),
                P("x", "Number", "Переменная x"),
                P("y", "Number", "Переменная y")),
            Constraints: Rules("Без I/O, сети и рефлексии"))
    };

    // Publish a complete batch at once. Existing readers can safely finish enumerating
    // the old snapshot while a host imports new types.
    private sealed class Snapshot
    {
        public IReadOnlyList<NodeDescriptor> All { get; }
        public IReadOnlyList<string> Types { get; }
        public Dictionary<string, NodeDescriptor> Entries { get; }
        public Dictionary<string, IReadOnlyList<string>> PortNames { get; }
        public Dictionary<string, Func<NodeExecutionContext, object>> Functions { get; }

        public Snapshot(NodeDescriptor[] descriptors, Dictionary<string, Func<NodeExecutionContext, object>> functions)
        {
            All = Array.AsReadOnly(descriptors);
            Types = Array.AsReadOnly(descriptors.Select(d => d.Type).ToArray());
            Entries = descriptors.ToDictionary(d => d.Type, StringComparer.Ordinal);
            PortNames = descriptors.ToDictionary(
                d => d.Type,
                d => (IReadOnlyList<string>)Array.AsReadOnly(d.Inputs.Select(p => p.Name).ToArray()),
                StringComparer.Ordinal);
            Functions = functions;
        }
    }

    private static readonly object RegistrationLock = new();
    private static volatile Snapshot _catalog = new(Descriptors.Concat(SpatialMathNodes.Descriptors).Concat(GeometryRecipeNodes.Descriptors).Concat(DataTreeNodes.Descriptors).Concat(CurveNodes.Descriptors).Concat(MeshNodes.Descriptors).Concat(SurfaceNodes.Descriptors).ToArray(), new(StringComparer.Ordinal));

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static IReadOnlyList<NodeDescriptor> All => _catalog.All;
    public static IReadOnlyList<string> Types => _catalog.Types;

    internal static void RegisterBatch(IEnumerable<(NodeDescriptor Descriptor, Func<NodeExecutionContext, object> Execute)> nodes)
    {
        var batch = nodes.Select(n => (Descriptor: NodeContract.Freeze(n.Descriptor), n.Execute)).ToArray();
        if (batch.Length == 0) return;
        lock (RegistrationLock)
        {
            var current = _catalog;
            var functions = new Dictionary<string, Func<NodeExecutionContext, object>>(current.Functions, StringComparer.Ordinal);
            foreach (var (node, execute) in batch)
            {
                if (execute == null)
                    throw new GraphException($"Не задан вычислитель «{node.Type}».", "invalid_node_descriptor");
                if (current.Entries.ContainsKey(node.Type) || !functions.TryAdd(node.Type, execute))
                    throw new GraphException($"Тип узла «{node.Type}» уже зарегистрирован.", "node_type_conflict");
            }
            _catalog = new Snapshot(current.All.Concat(batch.Select(n => n.Descriptor)).ToArray(), functions);
        }
    }

    public static object Execute(NodeExecutionContext context)
    {
        var catalog = _catalog;
        if (!catalog.Functions.TryGetValue(context.Type, out var execute))
            throw new GraphException($"Внешний узел «{context.Type}» не зарегистрирован.", "unknown_type", context.Id);
        return NodeContract.Run(catalog.Entries[context.Type], execute, context);
    }

    public static NodeDescriptor Describe(string type) =>
        TryDescribe(type, out var entry)
            ? entry! : throw new GraphException($"Неизвестный тип узла «{type}».", "unknown_type");

    public static bool TryDescribe(string? type, out NodeDescriptor? descriptor)
    {
        if (type != null && _catalog.Entries.TryGetValue(type, out var entry))
        {
            descriptor = entry;
            return true;
        }
        descriptor = null;
        return false;
    }

    public static bool IsOutputType(string nodeType) =>
        TryDescribe(nodeType, out var d) && d!.IsOutputCandidate;

    public static bool IsCompatible(string sourceType, string targetType)
    {
        if (string.Equals(sourceType, targetType, StringComparison.Ordinal)) return true;
        if (targetType == "Any" || sourceType == "Any") return true;
        if (targetType is "Geometry" or "GeometryList")
            return sourceType is "Line" or "Circle" or "Arc" or "Polyline"
                or "Line3D" or "Polyline3D" or "Solid3D" or "BimElement"
                or "Geometry" or "GeometryList";
        if (targetType == "CadEntityList")
            return sourceType is "CadEntity" or "CadEntityList" or "List";
        if (targetType == "List")
            return sourceType is "NumberList" or "PointList" or "Point3List" or "GeometryList" or "CadEntityList" or "CurveList" or "List";
        // Allow list types to connect to scalar/list ports for Dynamo-style Lacing.
        if (sourceType == "NumberList" && targetType == "Number") return true;
        if (sourceType == "PointList" && targetType == "Point") return true;
        if (sourceType == "Point3List" && targetType == "Point3") return true;
        if (sourceType == "CadEntityList" && targetType == "CadEntity") return true;
        if (sourceType == "CurveList" && targetType == "Curve3D") return true;
        if (sourceType == "List" && targetType is "Number" or "Boolean" or "String" or "Point" or "Point3"
            or "Geometry" or "CadEntity" or "NumberList" or "PointList" or "Point3List" or "GeometryList" or "CadEntityList"
            or "Vector3" or "Quaternion" or "Matrix4x4" or "Plane" or "CoordinateSystem" or "Curve3D" or "CurveList" or "Surface3D")
            return true;
        return false;
    }

    public static IReadOnlyList<NodeDescriptor> Search(string? query = null, string? category = null)
    {
        string term = query?.Trim() ?? "";
        string cat = category?.Trim() ?? "";
        return All.Where(d =>
            (cat.Length == 0 || string.Equals(d.Category, cat, StringComparison.OrdinalIgnoreCase)) &&
            (term.Length == 0 ||
                d.Type.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                d.DisplayName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                d.Category.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                d.Description.Contains(term, StringComparison.OrdinalIgnoreCase)))
            .ToList()
            .AsReadOnly();
    }

    public static string ToJson() =>
        JsonSerializer.Serialize(new { schemaVersion = 1, nodes = All }, JsonOptions);

    public static IReadOnlyList<string> Ports(string type) =>
        _catalog.PortNames.TryGetValue(type, out var ports) ? ports
            : throw new GraphException($"Неизвестный тип узла «{type}».", "unknown_type");
    public static string OutputType(string type) => Describe(type).OutputType;

    public static string InputType(string type, string port)
    {
        var entry = Describe(type);
        var match = entry.Inputs.FirstOrDefault(p => p.Name == port);
        if (match == null)
            throw new GraphException($"Нет входа «{type}.{port}».", "unknown_port", port: port);
        return match.Type;
    }
}
