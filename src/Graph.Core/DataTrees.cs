using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;

namespace Graph.Core;

/// <summary>Immutable nonempty path. Components are nonnegative, ordered numerically, not lexically.</summary>
public sealed class TreePath : IEquatable<TreePath>, IComparable<TreePath>
{
    public const int MaxDepth = 16;
    public IReadOnlyList<int> Indices { get; }

    public TreePath(IEnumerable<int> indices)
    {
        if (indices == null) throw new ArgumentNullException(nameof(indices));
        var copy = indices.Take(MaxDepth + 1).ToArray();
        if (copy.Length is < 1 or > MaxDepth || copy.Any(i => i < 0))
            throw new GraphException("Путь дерева должен содержать от 1 до 16 неотрицательных целых.", "invalid_tree_path");
        Indices = Array.AsReadOnly(copy);
    }

    public static TreePath Parse(string text)
    {
        if (text == null || text.Length > 256)
            throw new GraphException("Недопустимая длина пути дерева.", "invalid_tree_path");
        text = text.Trim();
        if (!text.StartsWith("{", StringComparison.Ordinal) || !text.EndsWith("}", StringComparison.Ordinal))
            throw new GraphException("Путь дерева задаётся как {0;1}.", "invalid_tree_path");
        return new TreePath(text[1..^1].Split(';').Select(token =>
            int.TryParse(token.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value :
            throw new GraphException("Компонент пути должен быть неотрицательным целым.", "invalid_tree_path")));
    }

    public TreePath Append(int index) => new(Indices.Append(index));
    public bool StartsWith(TreePath prefix) =>
        prefix.Indices.Count <= Indices.Count && Indices.Take(prefix.Indices.Count).SequenceEqual(prefix.Indices);
    public int CompareTo(TreePath? other)
    {
        if (other == null) return 1;
        for (int i = 0; i < Math.Min(Indices.Count, other.Indices.Count); i++)
        {
            int c = Indices[i].CompareTo(other.Indices[i]);
            if (c != 0) return c;
        }
        return Indices.Count.CompareTo(other.Indices.Count);
    }
    public bool Equals(TreePath? other) => other != null && CompareTo(other) == 0;
    public override bool Equals(object? obj) => obj is TreePath path && Equals(path);
    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (int component in Indices) hash.Add(component);
        return hash.ToHashCode();
    }
    public override string ToString() => "{" + string.Join(";", Indices.Select(i => i.ToString(CultureInfo.InvariantCulture))) + "}";
}

public sealed record TreeBranch(TreePath Path, IReadOnlyList<object> Items);

/// <summary>Immutable, bounded tree. Paths are sorted; colliding paths concatenate in input order.
/// Not a ListEngine list: no implicit lacing may destroy branch paths.</summary>
public sealed class DataTree
{
    public const int MaxBranches = 4096;
    public const int MaxItems = 4096;
    private const int MaxSnapshotUnits = 65536;
    public IReadOnlyList<TreeBranch> Branches { get; }
    public int ItemCount { get; }

    public DataTree(IEnumerable<TreeBranch> branches)
    {
        if (branches == null) throw new ArgumentNullException(nameof(branches));
        var ordered = new SortedDictionary<TreePath, List<object>>();
        int inputBranches = 0, count = 0, budget = MaxSnapshotUnits;
        foreach (var branch in branches)
        {
            if (++inputBranches > MaxBranches) throw Limit();
            if (branch == null || branch.Path == null || branch.Items == null)
                throw new GraphException("Недопустимая ветвь дерева.", "invalid_tree");
            if (branch.Items.Count > MaxItems - count) throw Limit();
            if (!ordered.TryGetValue(branch.Path, out var items))
                ordered.Add(branch.Path, items = new List<object>());
            foreach (var item in branch.Items)
            {
                if (++count > MaxItems) throw Limit();
                items.Add(Freeze(item, ref budget, 0));
            }
        }
        ItemCount = count;
        Branches = Array.AsReadOnly(ordered.Select(kv =>
            new TreeBranch(kv.Key, Array.AsReadOnly(kv.Value.ToArray()))).ToArray());
    }

    private static GraphException Limit() => new("Превышен лимит дерева (4096 ветвей/значений или 65536 единиц снимка).", "tree_limit");
    private static void Spend(ref int budget, int amount)
    {
        if (amount < 0 || amount > budget) throw Limit();
        budget -= amount;
    }
    private static IReadOnlyList<T> Copy<T>(IReadOnlyList<T> items, ref int budget)
    {
        Spend(ref budget, items.Count);
        return Array.AsReadOnly(items.ToArray());
    }

    // Copy the mutable containers of known built-in geometry. Never retain arbitrary plugin objects.
    private static object Freeze(object? value, ref int budget, int depth)
    {
        if (depth > TreePath.MaxDepth) throw Limit();
        Spend(ref budget, 1);
        switch (value)
        {
            case double d when double.IsFinite(d): return d;
            case bool b: return b;
            case string s: Spend(ref budget, s.Length); return s;
            case Point2 p when double.IsFinite(p.X) && double.IsFinite(p.Y): return p;
            case Point3 p when double.IsFinite(p.X) && double.IsFinite(p.Y) && double.IsFinite(p.Z): return p;
            case Vector3 vector: return GeometryTolerance.Finite(vector);
            case Quaternion q when double.IsFinite(q.X) && double.IsFinite(q.Y) && double.IsFinite(q.Z) && double.IsFinite(q.W): return q;
            case Matrix4x4 or Plane or CoordinateSystem or Ray3 or BoundingBox3 or SurfaceCurvature or SurfaceDerivatives:
                Spend(ref budget, 32); return value;
            // New geometry values are immutable managed recipes/snapshots; no native handles retained.
            case GeometryRecipe recipe:
                Spend(ref budget, recipe.Parameters.Count);
                foreach (var child in recipe.Operands) _ = Freeze(child, ref budget, depth + 1);
                return recipe;
            case GeometryMesh mesh:
                Spend(ref budget, mesh.Positions.Count);
                Spend(ref budget, mesh.Normals.Count);
                Spend(ref budget, mesh.Indices.Count);
                return mesh;
            case NurbsCurve3D nurbs:
                Spend(ref budget, nurbs.ControlPoints.Count * 16);
                Spend(ref budget, nurbs.Knots.Count * 4);
                return nurbs;
            case NurbsSurface3D surface:
                Spend(ref budget, surface.ControlPoints.Count * 24);
                Spend(ref budget, (surface.KnotsU.Count + surface.KnotsV.Count) * 4);
                return surface;
            case RestrictedCurve3D restricted:
                Spend(ref budget, restricted.Breaks.Count);
                _ = Freeze(restricted.Basis, ref budget, depth + 1);
                return restricted;
            case PolyCurve3D poly:
                Spend(ref budget, poly.Breaks.Count);
                foreach (var curve in poly.Curves) _ = Freeze(curve, ref budget, depth + 1);
                return poly;
            case LineCurve3D or ConicCurve3D:
                Spend(ref budget, 32); return value;
            case Segment or Segment3 or Circle2 or Arc2 or Arc3 or Box3 or TextNote2 or Dimension2: return value;
            case Polyline2 p: return p with { Points = Copy(p.Points, ref budget) };
            case Polyline3 p: return p with { Points = Copy(p.Points, ref budget) };
            case Extrusion3 e: return e with { Profile = Copy(e.Profile, ref budget) };
            case Spline2 s: return s with { ControlPoints = Copy(s.ControlPoints, ref budget) };
            case Hatch2 h: return h with { Boundary = Copy(h.Boundary, ref budget) };
            case BlockInsert2 b:
                Spend(ref budget, b.Attributes.Count);
                foreach (var pair in b.Attributes) { Spend(ref budget, pair.Key.Length); Spend(ref budget, pair.Value.Length); }
                return b with { Attributes = new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(b.Attributes, StringComparer.OrdinalIgnoreCase)) };
            case SolidOp3 op:
                Spend(ref budget, op.Operands.Count);
                var operands = new object[op.Operands.Count];
                for (int i = 0; i < operands.Length; i++) operands[i] = Freeze(op.Operands[i], ref budget, depth + 1);
                return op with { Operands = Array.AsReadOnly(operands),
                    ProfileA = op.ProfileA == null ? null : Copy(op.ProfileA, ref budget),
                    ProfileB = op.ProfileB == null ? null : Copy(op.ProfileB, ref budget),
                    Spine = op.Spine == null ? null : Copy(op.Spine, ref budget) };
            case CadEntityData cad:
                return cad with { Geometry = cad.Geometry == null ? null : Freeze(cad.Geometry, ref budget, depth + 1) };
            default:
                throw new GraphException("Дерево поддерживает конечные числа, строки, логические значения, точки и встроенную неизменяемую геометрию.", "invalid_tree_item");
        }
    }

    public static DataTree FromList(object value)
    {
        if (value is DataTree tree) return tree;
        var branches = new List<TreeBranch>();
        int count = 0;
        void Visit(object? item, TreePath path)
        {
            if (branches.Count >= MaxBranches) throw Limit();
            if (!ListEngine.IsList(item))
            {
                if (++count > MaxItems) throw Limit();
                branches.Add(new TreeBranch(path, Array.AsReadOnly(new[] { item! })));
                return;
            }
            int size = item switch
            {
                IReadOnlyList<object> objects => objects.Count,
                IReadOnlyList<double> doubles => doubles.Count,
                IReadOnlyList<Point2> points => points.Count,
                IReadOnlyList<Point3> points3 => points3.Count,
                System.Collections.ICollection collection => collection.Count,
                _ => 0
            };
            if (size > MaxItems) throw Limit();
            var list = ListEngine.AsObjectList(item!);
            if (list.Count > MaxItems) throw Limit();
            var scalars = new List<object>();
            for (int i = 0; i < list.Count; i++)
                if (ListEngine.IsList(list[i])) Visit(list[i], path.Append(i));
                else
                {
                    if (++count > MaxItems) throw Limit();
                    scalars.Add(list[i]);
                }
            if (scalars.Count > 0 || list.Count == 0)
                branches.Add(new TreeBranch(path, scalars.AsReadOnly()));
            if (branches.Count > MaxBranches) throw Limit();
        }
        Visit(value, new TreePath(new[] { 0 }));
        return new DataTree(branches);
    }

    public IReadOnlyList<object> Branch(TreePath path) => Branches.FirstOrDefault(b => b.Path.Equals(path))?.Items
        ?? throw new GraphException($"Ветвь {path} не найдена.", "tree_branch_not_found");

    public DataTree Graft() => new(Branches.SelectMany(b => b.Items.Count == 0
        ? new[] { b } : b.Items.Select((value, i) => new TreeBranch(b.Path.Append(i), Array.AsReadOnly(new[] { value })))));

    public DataTree Flatten() => new(new[] { new TreeBranch(new TreePath(new[] { 0 }), Branches.SelectMany(b => b.Items).ToArray()) });

    /// <summary>Remove the longest common prefix while keeping at least one component.</summary>
    public DataTree Simplify()
    {
        if (Branches.Count == 0) return this;
        int depth = Branches.Min(b => b.Path.Indices.Count) - 1;
        int common = 0;
        while (common < depth && Branches.All(b => b.Path.Indices[common] == Branches[0].Path.Indices[common])) common++;
        return common == 0 ? this : new DataTree(Branches.Select(b => b with { Path = new TreePath(b.Path.Indices.Skip(common)) }));
    }

    /// <summary>Positive offset removes leading components; negative offset removes trailing components.
    /// At least one component is retained. Collisions concatenate in original path order.</summary>
    public DataTree ShiftPaths(int offset)
    {
        if (offset < -TreePath.MaxDepth || offset > TreePath.MaxDepth)
            throw new GraphException("Сдвиг пути должен быть от -16 до 16.", "invalid_tree_path");
        return new DataTree(Branches.Select(b =>
        {
            int cut = Math.Min(Math.Abs(offset), b.Path.Indices.Count - 1);
            return b with { Path = new TreePath(offset >= 0 ? b.Path.Indices.Skip(cut) : b.Path.Indices.Take(b.Path.Indices.Count - cut)) };
        }));
    }

    /// <summary>Transpose rectangular siblings under a common parent; ragged or mixed-depth groups fail.</summary>
    public DataTree FlipMatrix()
    {
        if (Branches.Count == 0) return this;
        int depth = Branches[0].Path.Indices.Count;
        int columns = Branches[0].Items.Count;
        if (Branches.Any(b => b.Path.Indices.Count != depth ||
            !b.Path.Indices.Take(depth - 1).SequenceEqual(Branches[0].Path.Indices.Take(depth - 1)) || b.Items.Count != columns))
            throw new GraphException("TreeFlipMatrix ожидает прямоугольную матрицу ветвей с общим родителем.", "tree_ragged_matrix");
        if (columns == 0) return new DataTree(Array.Empty<TreeBranch>());
        return new DataTree(Enumerable.Range(0, columns).Select(column => new TreeBranch(
            new TreePath(Branches[0].Path.Indices.Take(depth - 1).Append(column)),
            Branches.Select(b => b.Items[column]).ToArray())));
    }

    public DataTree Split(TreePath prefix, bool matching) => new(Branches.Where(b => b.Path.StartsWith(prefix) == matching));

    /// <summary>Map all paths with a finite selector template, e.g. {$1;$0;7}. $n is an index into the source path;
    /// a numeric literal inserts a component. No expressions, reflection, wildcard parser, or runtime code.</summary>
    public DataTree MapPaths(string template)
    {
        if (template == null || template.Length > 256)
            throw new GraphException("Недопустимый шаблон пути.", "invalid_tree_path");
        template = template.Trim();
        if (!template.StartsWith("{", StringComparison.Ordinal) || !template.EndsWith("}", StringComparison.Ordinal))
            throw new GraphException("Шаблон пути задаётся как {$1;$0;7}.", "invalid_tree_path");
        var parts = template[1..^1].Split(';');
        if (parts.Length is < 1 or > TreePath.MaxDepth) throw new GraphException("Недопустимая длина шаблона.", "invalid_tree_path");
        var selectors = parts.Select(part =>
        {
            string token = part.Trim();
            bool index = token.StartsWith("$", StringComparison.Ordinal);
            if (!int.TryParse(index ? token[1..] : token, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed) ||
                (index && parsed >= TreePath.MaxDepth))
                throw new GraphException("Допустимы только $индекс и неотрицательное целое.", "invalid_tree_path");
            return (index, parsed);
        }).ToArray();
        return new DataTree(Branches.Select(b => b with { Path = new TreePath(selectors.Select(s =>
            !s.index ? s.parsed : s.parsed < b.Path.Indices.Count ? b.Path.Indices[s.parsed] :
                throw new GraphException($"Нет компонента ${s.parsed} в {b.Path}.", "invalid_tree_path"))) }));
    }

    public override string ToString()
    {
        const int shown = 8;
        string paths = string.Join(", ", Branches.Take(shown).Select(b => $"{b.Path} ({b.Items.Count})"));
        return $"Tree: {Branches.Count} ветвей, {ItemCount} значений" + (Branches.Count == 0 ? "" : $" — {paths}" +
            (Branches.Count > shown ? $", +{Branches.Count - shown}" : ""));
    }
}
