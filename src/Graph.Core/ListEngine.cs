using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Graph.Core;

public enum LacingMode
{
    Auto,
    Shortest,
    Longest,
    CrossProduct
}

public sealed record InputLevelSpec(int Level, bool KeepListStructure = false);

public static class LacingCodec
{
    public static string Format(LacingMode mode) => mode switch
    {
        LacingMode.Auto => "auto",
        LacingMode.Shortest => "shortest",
        LacingMode.Longest => "longest",
        LacingMode.CrossProduct => "crossProduct",
        _ => "auto"
    };

    public static bool TryParse(string? value, out LacingMode mode)
    {
        switch (value)
        {
            case "auto":
            case "Auto":
                mode = LacingMode.Auto;
                return true;
            case "shortest":
            case "Shortest":
                mode = LacingMode.Shortest;
                return true;
            case "longest":
            case "Longest":
                mode = LacingMode.Longest;
                return true;
            case "crossProduct":
            case "CrossProduct":
                mode = LacingMode.CrossProduct;
                return true;
            default:
                mode = LacingMode.Auto;
                return false;
        }
    }
}

/// <summary>
/// Deterministic nested list runtime, Dynamo-style Lacing (Auto/Shortest/Longest/CrossProduct),
/// List@Level (@L1..@L3 with keepListStructure), and list transformation nodes.
/// </summary>
public static class ListEngine
{
    public const int MaxNestingDepth = 16;

    private static readonly HashSet<string> ListStructureNodes = new(StringComparer.Ordinal)
    {
        "ListCount", "ListGet", "ListJoin",
        "ListFlatten", "ListTranspose", "ListChop",
        "ListGroupByKey", "ListFilterByBoolMask", "ListSortByKey", "ListUniqueItems"
    };

    public static bool IsList(object? value) => value switch
    {
        null or string => false,
        IReadOnlyList<double> => true,
        IReadOnlyList<Point2> => true,
        IReadOnlyList<Point3> => true,
        IReadOnlyList<CadEntityData> => true,
        IReadOnlyList<object> => true,
        IList => true,
        _ => false
    };

    public static IReadOnlyList<object> AsObjectList(object value, string nodeId = "", string port = "")
    {
        switch (value)
        {
            case IReadOnlyList<object> ol:
                return ol;
            case IReadOnlyList<double> dl:
            {
                var arr = new object[dl.Count];
                for (int i = 0; i < dl.Count; i++) arr[i] = dl[i];
                return Array.AsReadOnly(arr);
            }
            case IReadOnlyList<Point2> pl:
            {
                var arr = new object[pl.Count];
                for (int i = 0; i < pl.Count; i++) arr[i] = pl[i];
                return Array.AsReadOnly(arr);
            }
            case IReadOnlyList<Point3> pl3:
            {
                var arr = new object[pl3.Count];
                for (int i = 0; i < pl3.Count; i++) arr[i] = pl3[i];
                return Array.AsReadOnly(arr);
            }
            case IList list when value is not string:
            {
                var arr = new object[list.Count];
                for (int i = 0; i < list.Count; i++) arr[i] = list[i]!;
                return Array.AsReadOnly(arr);
            }
            default:
                throw new GraphException($"Ожидался список{(string.IsNullOrEmpty(port) ? "" : $" на входе «{nodeId}.{port}»")}.",
                    "type_mismatch", string.IsNullOrEmpty(nodeId) ? null : nodeId, string.IsNullOrEmpty(port) ? null : port);
        }
    }

    public static bool TryAsTypedList<T>(object value, out IReadOnlyList<T> typed)
    {
        if (value is IReadOnlyList<T> direct)
        {
            typed = direct;
            return true;
        }
        if (value is IReadOnlyList<object> objList)
        {
            if (objList.Count == 0)
            {
                typed = Array.Empty<T>();
                return true;
            }
            var arr = new T[objList.Count];
            for (int i = 0; i < objList.Count; i++)
            {
                if (objList[i] is T item) arr[i] = item;
                else
                {
                    typed = Array.Empty<T>();
                    return false;
                }
            }
            typed = Array.AsReadOnly(arr);
            return true;
        }
        typed = Array.Empty<T>();
        return false;
    }

    public static object NormalizeList(List<object> items)
    {
        if (items.Count == 0) return Array.Empty<object>();
        object first = items[0];
        if (first is double)
        {
            var arr = new double[items.Count];
            bool ok = true;
            for (int i = 0; i < items.Count; i++)
            {
                if (items[i] is double d) arr[i] = d;
                else { ok = false; break; }
            }
            if (ok) return Array.AsReadOnly(arr);
        }
        else if (first is Point2)
        {
            var arr = new Point2[items.Count];
            bool ok = true;
            for (int i = 0; i < items.Count; i++)
            {
                if (items[i] is Point2 p) arr[i] = p;
                else { ok = false; break; }
            }
            if (ok) return Array.AsReadOnly(arr);
        }
        else if (first is Point3)
        {
            var arr = new Point3[items.Count];
            bool ok = true;
            for (int i = 0; i < items.Count; i++)
            {
                if (items[i] is Point3 p3) arr[i] = p3;
                else { ok = false; break; }
            }
            if (ok) return Array.AsReadOnly(arr);
        }
        else if (first is Curve3D)
        {
            var arr=new Curve3D[items.Count];
            bool ok=true;
            for(int i=0;i<items.Count;i++){if(items[i] is Curve3D c)arr[i]=c;else{ok=false;break;}}
            if(ok)return Array.AsReadOnly(arr);
        }
        else if (first is CadEntityData)
        {
            var arr = new CadEntityData[items.Count];
            bool ok = true;
            for (int i = 0; i < items.Count; i++)
            {
                if (items[i] is CadEntityData c) arr[i] = c;
                else { ok = false; break; }
            }
            if (ok) return Array.AsReadOnly(arr);
        }
        return items.AsReadOnly();
    }

    public static int GetRank(object? value, int depth = 0)
    {
        if (depth > MaxNestingDepth)
            throw new GraphException($"Превышена максимальная вложенность списков ({MaxNestingDepth}).", "range_limit");
        if (!IsList(value)) return 0;
        var list = AsObjectList(value!);
        if (list.Count == 0) return 1;
        int maxChild = 0;
        for (int i = 0; i < list.Count; i++)
        {
            int childRank = GetRank(list[i], depth + 1);
            if (childRank > maxChild) maxChild = childRank;
        }
        return 1 + maxChild;
    }

    public static int ExpectedPortRank(string nodeType, string portName)
    {
        if (ListStructureNodes.Contains(nodeType))
        {
            string pType = NodeCatalog.InputType(nodeType, portName);
            if (pType is "List" or "Geometry" or "GeometryList" or "Any") return -1;
        }
        string inputType = NodeCatalog.InputType(nodeType, portName);
        return inputType switch
        {
            "Number" or "Boolean" or "String" or "Point" or "Point3" or "CadEntity"
                or "GeometryRecipe" or "GeometryMesh" or "Vector3" or "Quaternion" or "Matrix4x4" or "Plane" or "CoordinateSystem" or "Curve3D" or "Surface3D" => 0,
            "NumberList" or "PointList" or "Point3List" or "CurveList" => 1,
            _ => -1
        };
    }

    internal static object ExecuteWithLacing(
        Node node,
        IReadOnlyDictionary<string, object> rawInputs,
        Func<string, IReadOnlyDictionary<string, object>, object> invokeSingle)
    {
        var ports = NodeCatalog.Ports(node.Type);
        if (ports.Count == 0)
            return invokeSingle(node.Id, rawInputs);

        var peels = new Dictionary<string, int>(ports.Count, StringComparer.Ordinal);
        var working = new Dictionary<string, object>(rawInputs, StringComparer.Ordinal);
        bool anyPeel = false;

        foreach (string port in ports)
        {
            object val = working[port];
            int rank = GetRank(val);
            int peel = 0;

            if (node.InputLevels != null && node.InputLevels.TryGetValue(port, out var levelSpec))
            {
                if (levelSpec.Level is < 1 or > 3)
                    throw new GraphException($"Уровень @L{levelSpec.Level} на входе «{node.Id}.{port}» должен быть от 1 до 3.",
                        "invalid_input_level", node.Id, port);
                int targetRank = Math.Max(0, levelSpec.Level - 1);
                peel = Math.Max(0, rank - targetRank);
                if (!levelSpec.KeepListStructure && peel > 1)
                {
                    int flatCount = 0;
                    working[port] = FlattenOuterLevels(val, peel, node.Id, ref flatCount);
                    peel = 1;
                }
            }
            else
            {
                int exp = ExpectedPortRank(node.Type, port);
                if (exp >= 0 && rank > exp)
                    peel = rank - exp;
            }

            peels[port] = peel;
            if (peel > 0) anyPeel = true;
        }

        // Allow If([true, false], [1, 2], [10, 20]) to lace elementwise when cond is laced (or explicit lacing is set).
        if (node.Type == "If" && (anyPeel || node.Lacing != LacingMode.Auto))
        {
            foreach (string branch in new[] { "then", "else" })
            {
                if (peels[branch] == 0 && (node.InputLevels == null || !node.InputLevels.ContainsKey(branch)))
                {
                    int rank = GetRank(working[branch]);
                    if (rank > 0)
                    {
                        peels[branch] = rank;
                        anyPeel = true;
                    }
                }
            }
        }

        if (!anyPeel)
            return invokeSingle(node.Id, rawInputs);

        int opCount = 0;
        return ApplyLacing(node.Id, working, peels, ref opCount);

        object ApplyLacing(string idPrefix, Dictionary<string, object> current, Dictionary<string, int> curPeels, ref int ops)
        {
            bool hasActive = false;
            for (int i = 0; i < ports.Count; i++)
            {
                if (curPeels[ports[i]] > 0) { hasActive = true; break; }
            }
            if (!hasActive)
            {
                ops++;
                if (ops > GraphEngine.MaxCollectionItems)
                    throw new GraphException($"Превышен предел в {GraphEngine.MaxCollectionItems} элементов при сопоставлении в узле «{node.Id}».",
                        "range_limit", node.Id);
                return invokeSingle(idPrefix, current);
            }

            if (node.Lacing == LacingMode.CrossProduct)
            {
                string activePort = ports.First(p => curPeels[p] > 0);
                var list = AsObjectList(current[activePort], node.Id, activePort);
                var results = new List<object>(list.Count);
                for (int i = 0; i < list.Count; i++)
                {
                    object elem = list[i];
                    var nextInputs = new Dictionary<string, object>(current, StringComparer.Ordinal) { [activePort] = elem };
                    var nextPeels = new Dictionary<string, int>(curPeels, StringComparer.Ordinal)
                    {
                        [activePort] = Math.Min(curPeels[activePort] - 1, GetRank(elem))
                    };
                    results.Add(ApplyLacing($"{idPrefix}_{i}", nextInputs, nextPeels, ref ops));
                }
                return NormalizeList(results);
            }

            // Auto / Shortest / Longest advance all active ports together by 1 level.
            var activePorts = new List<string>();
            var activeLists = new List<IReadOnlyList<object>>();
            int minLen = int.MaxValue;
            int maxLen = 0;
            foreach (string p in ports)
            {
                if (curPeels[p] <= 0) continue;
                var list = AsObjectList(current[p], node.Id, p);
                activePorts.Add(p);
                activeLists.Add(list);
                if (list.Count < minLen) minLen = list.Count;
                if (list.Count > maxLen) maxLen = list.Count;
            }

            if (minLen == 0)
                return Array.Empty<object>();

            int count = node.Lacing == LacingMode.Longest ? maxLen : minLen;
            var output = new List<object>(count);
            for (int i = 0; i < count; i++)
            {
                var nextInputs = new Dictionary<string, object>(current, StringComparer.Ordinal);
                var nextPeels = new Dictionary<string, int>(curPeels, StringComparer.Ordinal);
                for (int j = 0; j < activePorts.Count; j++)
                {
                    string p = activePorts[j];
                    var list = activeLists[j];
                    object elem = list[Math.Min(i, list.Count - 1)];
                    nextInputs[p] = elem;
                    nextPeels[p] = Math.Min(curPeels[p] - 1, GetRank(elem));
                }
                output.Add(ApplyLacing($"{idPrefix}_{i}", nextInputs, nextPeels, ref ops));
            }
            return NormalizeList(output);
        }
    }

    private static object FlattenOuterLevels(object value, int levels, string nodeId, ref int itemCount)
    {
        var output = new List<object>();
        Collect(value, levels, ref itemCount);
        return NormalizeList(output);

        void Collect(object item, int remaining, ref int count)
        {
            if (remaining <= 0 || !IsList(item))
            {
                count++;
                if (count > GraphEngine.MaxCollectionItems)
                    throw new GraphException($"Превышен предел в {GraphEngine.MaxCollectionItems} элементов в узле «{nodeId}».",
                        "range_limit", nodeId);
                output.Add(item);
                return;
            }
            var list = AsObjectList(item, nodeId);
            for (int i = 0; i < list.Count; i++)
                Collect(list[i], remaining - 1, ref count);
        }
    }

    public static object Flatten(string nodeId, object input, double rawDepth)
    {
        if (!double.IsFinite(rawDepth) || rawDepth != Math.Truncate(rawDepth))
            throw new GraphException($"Вход «{nodeId}.depth» ожидает целое число (0 — полностью).", "invalid_count", nodeId, "depth");
        int depth = (int)rawDepth;
        if (depth < 0)
            throw new GraphException($"Вход «{nodeId}.depth» не может быть отрицательным.", "invalid_count", nodeId, "depth");
        var list = AsObjectList(input, nodeId, "list");
        var output = new List<object>();
        int remaining = depth == 0 ? int.MaxValue : depth;
        Collect(list, remaining);
        return NormalizeList(output);

        void Collect(IReadOnlyList<object> current, int rem)
        {
            for (int i = 0; i < current.Count; i++)
            {
                object item = current[i];
                if (rem > 0 && IsList(item))
                {
                    Collect(AsObjectList(item, nodeId, "list"), rem - 1);
                }
                else
                {
                    if (output.Count >= GraphEngine.MaxCollectionItems)
                        throw new GraphException($"Превышен предел в {GraphEngine.MaxCollectionItems} элементов в узле «{nodeId}».",
                            "range_limit", nodeId);
                    output.Add(item);
                }
            }
        }
    }

    public static object Transpose(string nodeId, object input)
    {
        var outer = AsObjectList(input, nodeId, "list");
        if (outer.Count == 0) return Array.Empty<object>();
        var rows = new List<IReadOnlyList<object>>(outer.Count);
        int maxCols = 0;
        for (int i = 0; i < outer.Count; i++)
        {
            var row = IsList(outer[i]) ? AsObjectList(outer[i], nodeId, "list") : new[] { outer[i] };
            rows.Add(row);
            if (row.Count > maxCols) maxCols = row.Count;
        }
        var result = new List<object>(maxCols);
        long total = 0;
        for (int c = 0; c < maxCols; c++)
        {
            var col = new List<object>(rows.Count);
            for (int r = 0; r < rows.Count; r++)
            {
                if (c < rows[r].Count)
                {
                    total++;
                    if (total > GraphEngine.MaxCollectionItems)
                        throw new GraphException($"Превышен предел в {GraphEngine.MaxCollectionItems} элементов в узле «{nodeId}».",
                            "range_limit", nodeId);
                    col.Add(rows[r][c]);
                }
            }
            result.Add(NormalizeList(col));
        }
        return result.AsReadOnly();
    }

    public static object Chop(string nodeId, object input, double rawLength)
    {
        if (!double.IsFinite(rawLength) || rawLength != Math.Truncate(rawLength) || rawLength < 1 || rawLength > GraphEngine.MaxCollectionItems)
            throw new GraphException($"Вход «{nodeId}.length» ожидает целое число от 1 до {GraphEngine.MaxCollectionItems}.",
                rawLength > GraphEngine.MaxCollectionItems ? "range_limit" : "invalid_count", nodeId, "length");
        int size = (int)rawLength;
        var list = AsObjectList(input, nodeId, "list");
        var chunks = new List<object>((list.Count + size - 1) / size);
        for (int i = 0; i < list.Count; i += size)
        {
            int take = Math.Min(size, list.Count - i);
            var chunk = new List<object>(take);
            for (int j = 0; j < take; j++) chunk.Add(list[i + j]);
            chunks.Add(NormalizeList(chunk));
        }
        return chunks.AsReadOnly();
    }

    public static object GroupByKey(string nodeId, object input, object keysInput)
    {
        var list = AsObjectList(input, nodeId, "list");
        var keys = AsObjectList(keysInput, nodeId, "keys");
        if (list.Count != keys.Count)
            throw new GraphException($"Списки list ({list.Count}) и keys ({keys.Count}) в узле «{nodeId}» имеют разную длину.",
                "length_mismatch", nodeId);

        var order = new List<string>();
        var groups = new Dictionary<string, List<object>>(StringComparer.Ordinal);
        for (int i = 0; i < list.Count; i++)
        {
            string key = CanonicalKey(keys[i]);
            if (!groups.TryGetValue(key, out var bucket))
            {
                bucket = new List<object>();
                groups[key] = bucket;
                order.Add(key);
            }
            bucket.Add(list[i]);
        }
        var result = new List<object>(order.Count);
        foreach (string key in order)
            result.Add(NormalizeList(groups[key]));
        return result.AsReadOnly();
    }

    public static object FilterByBoolMask(string nodeId, object input, object maskInput)
    {
        var list = AsObjectList(input, nodeId, "list");
        var mask = AsObjectList(maskInput, nodeId, "mask");
        int count = Math.Min(list.Count, mask.Count);
        var kept = new List<object>();
        for (int i = 0; i < count; i++)
        {
            if (mask[i] is not bool flag)
                throw new GraphException($"Элемент маски [{i}] в узле «{nodeId}.mask» должен быть логическим значением.",
                    "type_mismatch", nodeId, "mask");
            if (flag) kept.Add(list[i]);
        }
        return NormalizeList(kept);
    }

    public static object SortByKey(string nodeId, object input, object keysInput)
    {
        var list = AsObjectList(input, nodeId, "list");
        var keys = AsObjectList(keysInput, nodeId, "keys");
        if (list.Count != keys.Count)
            throw new GraphException($"Списки list ({list.Count}) и keys ({keys.Count}) в узле «{nodeId}» имеют разную длину.",
                "length_mismatch", nodeId);
        if (list.Count == 0) return Array.Empty<object>();

        var indices = Enumerable.Range(0, list.Count).ToList();
        indices.Sort((a, b) =>
        {
            int cmp = CompareKeys(keys[a], keys[b], nodeId);
            return cmp != 0 ? cmp : a.CompareTo(b);
        });
        var sorted = new List<object>(list.Count);
        for (int i = 0; i < indices.Count; i++) sorted.Add(list[indices[i]]);
        return NormalizeList(sorted);
    }

    public static object UniqueItems(string nodeId, object input)
    {
        var list = AsObjectList(input, nodeId, "list");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<object>();
        for (int i = 0; i < list.Count; i++)
        {
            if (seen.Add(CanonicalKey(list[i])))
                result.Add(list[i]);
        }
        return NormalizeList(result);
    }

    public static string FormatLabel(object? value, int depth = 0)
    {
        if (value == null) return "null";
        if (depth > MaxNestingDepth) return "[...]";
        switch (value)
        {
            case double d: return d.ToString("G7", CultureInfo.InvariantCulture);
            case bool b: return b ? "true" : "false";
            case string s: return s;
            case IReadOnlyList<double> dl: return $"[{dl.Count} чисел]";
            case IReadOnlyList<Point2> pl: return $"[{pl.Count} точек]";
            case IReadOnlyList<Point3> pl3: return $"[{pl3.Count} точек 3D]";
            case CadEntityData ce: return $"{ce.Type} #{ce.Handle} ({ce.Layer})";
            case IReadOnlyList<CadEntityData> cl: return $"[{cl.Count} объектов CAD]";
            case IReadOnlyList<object> ol:
                if (ol.Count == 0) return "[]";
                if (ol.Any(IsList))
                {
                    int show = Math.Min(ol.Count, 3);
                    var parts = new string[show];
                    for (int i = 0; i < show; i++) parts[i] = FormatLabel(ol[i], depth + 1);
                    string tail = ol.Count > show ? $", +{ol.Count - show}" : "";
                    return "[" + string.Join(", ", parts) + tail + "]";
                }
                return $"[{ol.Count} объектов]";
            default:
                return Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
        }
    }

    private static string CanonicalKey(object? value)
    {
        if (value == null) return "n:";
        switch (value)
        {
            case double d: return "d:" + BitConverter.DoubleToInt64Bits(d == 0 ? 0.0 : d).ToString(CultureInfo.InvariantCulture);
            case bool b: return b ? "b:1" : "b:0";
            case string s: return "s:" + s;
            case Point2 p: return $"p2:{p.X:R},{p.Y:R}";
            case Point3 p3: return $"p3:{p3.X:R},{p3.Y:R},{p3.Z:R}";
            case CadEntityData ce: return "cad:" + ce.Handle;
            case Curve3D c: return "curve:" + c.ContentKey();
            case NurbsSurface3D s: return "surface:" + s.ContentKey();
            case IReadOnlyList<double> dl: return "ld:[" + string.Join(",", dl.Select(v => CanonicalKey(v))) + "]";
            case IReadOnlyList<object> ol: return "lo:[" + string.Join(",", ol.Select(CanonicalKey)) + "]";
            default:
                if (IsList(value))
                    return "ll:[" + string.Join(",", AsObjectList(value).Select(CanonicalKey)) + "]";
                return "o:" + value.GetType().Name + ":" + (Convert.ToString(value, CultureInfo.InvariantCulture) ?? "");
        }
    }

    private static int CompareKeys(object? a, object? b, string nodeId)
    {
        if (a is double da && b is double db) return da.CompareTo(db);
        if (a is string sa && b is string sb) return StringComparer.Ordinal.Compare(sa, sb);
        if (a is bool ba && b is bool bb) return ba.CompareTo(bb);
        throw new GraphException($"Несравнимые ключи сортировки в узле «{nodeId}» (нужны числа, строки или bool).",
            "type_mismatch", nodeId, "keys");
    }
}
