using System;
using System.Collections.Generic;

namespace Graph.Core;

/// <summary>Double precision scene-space tolerances; angles are expressed in radians.</summary>
public static class GeometryTolerance
{
    public const double Linear = 1e-6;
    public const double Angular = 1e-9;

    internal static double Finite(double value)
    {
        if (!double.IsFinite(value)) throw new GraphException("Переполнение или неконечное геометрическое значение.", "overflow");
        return value;
    }

    internal static Point3 Finite(Point3 p)
    {
        Finite(p.X); Finite(p.Y); Finite(p.Z);
        return p;
    }

    internal static Vector3 Finite(Vector3 v)
    {
        Finite(v.X); Finite(v.Y); Finite(v.Z);
        return v;
    }
}

public readonly record struct Vector3(double X, double Y, double Z)
{
    public static Vector3 UnitX => new(1, 0, 0);
    public static Vector3 UnitY => new(0, 1, 0);
    public static Vector3 UnitZ => new(0, 0, 1);
    public double Length => GeometryOps.Distance3(default, new Point3(X, Y, Z));
    public double Dot(Vector3 b) => GeometryTolerance.Finite(X * b.X + Y * b.Y + Z * b.Z);
    public Vector3 Cross(Vector3 b) => GeometryTolerance.Finite(new Vector3(Y * b.Z - Z * b.Y, Z * b.X - X * b.Z, X * b.Y - Y * b.X));
    public Vector3 Normalized()
    {
        GeometryTolerance.Finite(this);
        double m = Math.Max(Math.Abs(X), Math.Max(Math.Abs(Y), Math.Abs(Z)));
        if (m == 0) throw new GraphException("Нулевой вектор не задаёт направление.", "invalid_axis");
        var v = new Vector3(X / m, Y / m, Z / m);
        return v / v.Length;
    }
    public static Vector3 operator +(Vector3 a, Vector3 b) => GeometryTolerance.Finite(new Vector3(a.X + b.X, a.Y + b.Y, a.Z + b.Z));
    public static Vector3 operator -(Vector3 a, Vector3 b) => GeometryTolerance.Finite(new Vector3(a.X - b.X, a.Y - b.Y, a.Z - b.Z));
    public static Vector3 operator -(Vector3 a) => new(-a.X, -a.Y, -a.Z);
    public static Vector3 operator *(Vector3 v, double s) => GeometryTolerance.Finite(new Vector3(v.X * s, v.Y * s, v.Z * s));
    public static Vector3 operator /(Vector3 v, double s) => GeometryTolerance.Finite(new Vector3(v.X / s, v.Y / s, v.Z / s));
    public static Vector3 Between(Point3 a, Point3 b) => GeometryTolerance.Finite(new Vector3(b.X - a.X, b.Y - a.Y, b.Z - a.Z));
    public Point3 AddTo(Point3 p) => GeometryTolerance.Finite(new Point3(p.X + X, p.Y + Y, p.Z + Z));
    public override string ToString() => FormattableString.Invariant($"Vector3({X:R}, {Y:R}, {Z:R})");
}

/// <summary>Hamilton quaternion; an axis-angle rotation is right-handed and takes radians.</summary>
public readonly record struct Quaternion(double X, double Y, double Z, double W)
{
    public static Quaternion Identity => new(0, 0, 0, 1);
    public Quaternion Normalized()
    {
        GeometryTolerance.Finite(X); GeometryTolerance.Finite(Y); GeometryTolerance.Finite(Z); GeometryTolerance.Finite(W);
        double m = Math.Max(Math.Abs(W), Math.Max(Math.Abs(X), Math.Max(Math.Abs(Y), Math.Abs(Z))));
        if (m == 0) throw new GraphException("Нулевой кватернион.", "invalid_rotation");
        double x = X / m, y = Y / m, z = Z / m, w = W / m;
        double l = Math.Sqrt(x * x + y * y + z * z + w * w);
        return new(x / l, y / l, z / l, w / l);
    }
    public static Quaternion ByAxisAngle(Vector3 axis, double angleRad)
    {
        var v = axis.Normalized();
        double half = GeometryTolerance.Finite(angleRad) % (2 * Math.PI) / 2;
        double s, c;
        // Exact cardinal rotations must keep axis-aligned shapes axis-aligned.
        // Snap only exact multiples of a quarter turn, not arbitrary tiny angles.
        double abs = Math.Abs(half);
        if (abs == 0) { s = 0; c = 1; }
        else if (abs == Math.PI/4) { s = Math.CopySign(Math.Sqrt(0.5),half); c = Math.Sqrt(0.5); }
        else if (abs == Math.PI/2) { s = Math.CopySign(1,half); c = 0; }
        else if (abs == 3*Math.PI/4) { s = Math.CopySign(Math.Sqrt(0.5),half); c = -Math.Sqrt(0.5); }
        else { s = Math.Sin(half); c = Math.Cos(half); }
        return new Quaternion(v.X * s, v.Y * s, v.Z * s, c).Normalized();
    }
    public Quaternion Conjugate() => new(-X, -Y, -Z, W);
    public static Quaternion operator *(Quaternion a, Quaternion b)
    {
        a = a.Normalized(); b = b.Normalized();
        return new Quaternion(
            a.W * b.X + a.X * b.W + a.Y * b.Z - a.Z * b.Y,
            a.W * b.Y - a.X * b.Z + a.Y * b.W + a.Z * b.X,
            a.W * b.Z + a.X * b.Y - a.Y * b.X + a.Z * b.W,
            a.W * b.W - a.X * b.X - a.Y * b.Y - a.Z * b.Z).Normalized();
    }
    public Vector3 Rotate(Vector3 v) => Matrix4x4.ByRotation(this).Transform(v);
    public override string ToString() => FormattableString.Invariant($"Quaternion({X:R}, {Y:R}, {Z:R}, {W:R})");
}

/// <summary>Affine 4×4 matrix, column vectors. M41..M43=0, M44=1. A*B applies B first.
/// A direction is transformed without translation. Singular matrices are rejected by Inverse/geometry transforms.</summary>
public readonly record struct Matrix4x4
{
    public double M11 { get; } public double M12 { get; } public double M13 { get; } public double M14 { get; }
    public double M21 { get; } public double M22 { get; } public double M23 { get; } public double M24 { get; }
    public double M31 { get; } public double M32 { get; } public double M33 { get; } public double M34 { get; }
    public double M41 => 0; public double M42 => 0; public double M43 => 0; public double M44 => 1;

    public Matrix4x4(double m11, double m12, double m13, double m14,
        double m21, double m22, double m23, double m24,
        double m31, double m32, double m33, double m34)
    {
        M11 = GeometryTolerance.Finite(m11); M12 = GeometryTolerance.Finite(m12); M13 = GeometryTolerance.Finite(m13); M14 = GeometryTolerance.Finite(m14);
        M21 = GeometryTolerance.Finite(m21); M22 = GeometryTolerance.Finite(m22); M23 = GeometryTolerance.Finite(m23); M24 = GeometryTolerance.Finite(m24);
        M31 = GeometryTolerance.Finite(m31); M32 = GeometryTolerance.Finite(m32); M33 = GeometryTolerance.Finite(m33); M34 = GeometryTolerance.Finite(m34);
    }

    public static Matrix4x4 Identity => new(1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0);
    public Vector3 XAxis => new(M11, M21, M31);
    public Vector3 YAxis => new(M12, M22, M32);
    public Vector3 ZAxis => new(M13, M23, M33);
    public Point3 Origin => new(M14, M24, M34);
    public static Matrix4x4 ByAxes(Point3 origin, Vector3 x, Vector3 y, Vector3 z) =>
        new(x.X, y.X, z.X, origin.X, x.Y, y.Y, z.Y, origin.Y, x.Z, y.Z, z.Z, origin.Z);
    public static Matrix4x4 ByTranslation(Vector3 v) => ByAxes(new Point3(v.X, v.Y, v.Z), Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ);
    public static Matrix4x4 ByScale(double x, double y, double z)
    {
        if (x == 0 || y == 0 || z == 0) throw new GraphException("Коэффициент масштаба не должен быть нулём.", "invalid_scale");
        return new(x, 0, 0, 0, 0, y, 0, 0, 0, 0, z, 0);
    }

    public static Matrix4x4 ByRotation(Quaternion value)
    {
        var q = value.Normalized();
        double x = q.X, y = q.Y, z = q.Z, w = q.W;
        double xx=x*x, yy=y*y, zz=z*z, ww=w*w, d=xx+yy+zz+ww;
        // Equivalent normalized rotation formula preserves cancellation at exact
        // quadrants and retains genuinely small rotations (no epsilon snapping).
        return new(((ww-zz)+(xx-yy))/d, 2*(x*y-z*w)/d, 2*(x*z+y*w)/d, 0,
                   2*(x*y+z*w)/d, ((ww-zz)+(yy-xx))/d, 2*(y*z-x*w)/d, 0,
                   2*(x*z-y*w)/d, 2*(y*z+x*w)/d, ((ww+zz)-(xx+yy))/d, 0);
    }

    public static Matrix4x4 About(Point3 center, Matrix4x4 transform)
    {
        GeometryTolerance.Finite(center);
        var v = new Vector3(center.X, center.Y, center.Z);
        return ByTranslation(v) * transform * ByTranslation(-v);
    }

    public static Matrix4x4 ByReflection(Plane plane)
    {
        var n = plane.Normal.Normalized();
        var m = new Matrix4x4(1 - 2*n.X*n.X, -2*n.X*n.Y, -2*n.X*n.Z, 0,
            -2*n.Y*n.X, 1 - 2*n.Y*n.Y, -2*n.Y*n.Z, 0,
            -2*n.Z*n.X, -2*n.Z*n.Y, 1 - 2*n.Z*n.Z, 0);
        return About(plane.Origin, m);
    }

    public Vector3 Transform(Vector3 v) => GeometryTolerance.Finite(new Vector3(
        M11 * v.X + M12 * v.Y + M13 * v.Z, M21 * v.X + M22 * v.Y + M23 * v.Z, M31 * v.X + M32 * v.Y + M33 * v.Z));
    public Point3 Transform(Point3 p) => Transform(new Vector3(p.X, p.Y, p.Z)).AddTo(Origin);
    public static Matrix4x4 operator *(Matrix4x4 a, Matrix4x4 b) =>
        ByAxes(a.Transform(b.Origin), a.Transform(b.XAxis), a.Transform(b.YAxis), a.Transform(b.ZAxis));

    public Matrix4x4 Inverse()
    {
        // Scaled partial pivoting avoids rejecting small but valid uniform scales.
        var a = new double[,] {{ M11, M12, M13, 1, 0, 0 }, { M21, M22, M23, 0, 1, 0 }, { M31, M32, M33, 0, 0, 1 }};
        var scale = new double[3];
        for (int i = 0; i < 3; ++i)
        {
            scale[i] = Math.Max(Math.Abs(a[i,0]), Math.Max(Math.Abs(a[i,1]), Math.Abs(a[i,2])));
            if (scale[i] == 0) throw Singular();
        }
        for (int i = 0; i < 3; ++i)
        {
            int pivot = i; double best = Math.Abs(a[i,i]) / scale[i];
            for (int r = i + 1; r < 3; ++r)
            {
                double score = Math.Abs(a[r,i]) / scale[r];
                if (score > best) { best = score; pivot = r; }
            }
            if (!double.IsFinite(best) || best < 1e-15) throw Singular();
            if (pivot != i)
            {
                (scale[pivot], scale[i]) = (scale[i], scale[pivot]);
                for (int c = 0; c < 6; ++c) (a[pivot,c], a[i,c]) = (a[i,c], a[pivot,c]);
            }
            double d = a[i,i];
            for (int c = 0; c < 6; ++c) a[i,c] = GeometryTolerance.Finite(a[i,c] / d);
            for (int r = 0; r < 3; ++r)
            {
                if (r == i) continue;
                double f = a[r,i];
                if (f == 0) continue;
                for (int c = 0; c < 6; ++c) a[r,c] = GeometryTolerance.Finite(a[r,c] - f*a[i,c]);
            }
        }
        var inverse = new Matrix4x4(a[0,3],a[0,4],a[0,5],0,a[1,3],a[1,4],a[1,5],0,a[2,3],a[2,4],a[2,5],0);
        var t = inverse.Transform(new Vector3(-M14, -M24, -M34));
        return ByAxes(new Point3(t.X,t.Y,t.Z), inverse.XAxis, inverse.YAxis, inverse.ZAxis);
    }

    private static GraphException Singular() => new("Вырожденное аффинное преобразование.", "singular_matrix");

    /// <summary>Orthonormalize the linear part using Gram-Schmidt, preserving its handedness and origin.</summary>
    public Matrix4x4 Orthogonalized()
    {
        var cs = CoordinateSystem.ByOriginVectors(Origin, XAxis, YAxis);
        var z = cs.ZAxis;
        double alignment = z.Dot(ZAxis.Normalized());
        if (Math.Abs(alignment) <= GeometryTolerance.Angular) throw Singular();
        if (alignment < 0) z = -z;
        return ByAxes(Origin, cs.XAxis, cs.YAxis, z);
    }

    public override string ToString() => FormattableString.Invariant($"Matrix4x4([{M11:R},{M12:R},{M13:R},{M14:R}];[{M21:R},{M22:R},{M23:R},{M24:R}];[{M31:R},{M32:R},{M33:R},{M34:R}];[0,0,0,1])");
}

/// <summary>Normalized plane equation N·(P-Origin)=0.</summary>
public readonly record struct Plane
{
    public Point3 Origin { get; }
    public Vector3 Normal { get; }
    private Plane(Point3 origin, Vector3 normal) => (Origin, Normal) = (GeometryTolerance.Finite(origin), normal.Normalized());
    public static Plane ByOriginNormal(Point3 origin, Vector3 normal) => new(origin, normal);
    public static Plane ByThreePoints(Point3 a, Point3 b, Point3 c) =>
        new(a, CoordinateSystem.ByOriginVectors(a, Vector3.Between(a,b), Vector3.Between(a,c)).ZAxis);
    public double SignedDistance(Point3 p) => Normal.Normalized().Dot(Vector3.Between(Origin,p));
    public Point3 Project(Point3 p) => (Normal.Normalized() * -SignedDistance(p)).AddTo(p);
    public bool TryIntersect(Ray3 ray, out Point3 point)
    {
        var n = Normal.Normalized();
        var direction = ray.Direction.Normalized();
        double d = n.Dot(direction);
        point = default;
        if (Math.Abs(d) <= GeometryTolerance.Angular) return false;
        double distance = -SignedDistance(ray.Origin) / d;
        if (!double.IsFinite(distance) || distance < 0) return false;
        point = ray.At(distance);
        return true;
    }
    public override string ToString() => $"Plane({Origin}, {Normal})";
}

public readonly record struct CoordinateSystem
{
    public Point3 Origin { get; }
    public Vector3 XAxis { get; }
    public Vector3 YAxis { get; }
    public Vector3 ZAxis { get; }
    private CoordinateSystem(Point3 origin, Vector3 x, Vector3 y, Vector3 z) => (Origin, XAxis, YAxis, ZAxis) = (GeometryTolerance.Finite(origin), x, y, z);
    public static CoordinateSystem World => ByOriginVectors(default, Vector3.UnitX, Vector3.UnitY);
    /// <summary>Right-handed orthonormal frame; Y is orthogonalized against X. Parallel axes are invalid.</summary>
    public static CoordinateSystem ByOriginVectors(Point3 origin, Vector3 x, Vector3 y)
    {
        x = x.Normalized(); y = y.Normalized();
        var z = x.Cross(y);
        if (z.Length <= GeometryTolerance.Angular)
            throw new GraphException("Оси системы координат параллельны.", "invalid_axis");
        z = z.Normalized();
        return new(origin, x, z.Cross(x).Normalized(), z);
    }
    public Matrix4x4 ToWorld => Matrix4x4.ByAxes(Origin, XAxis, YAxis, ZAxis);
    public Point3 ToLocal(Point3 world) => ToWorld.Inverse().Transform(world);
    public override string ToString() => $"CoordinateSystem({Origin}, {XAxis}, {YAxis}, {ZAxis})";
}

public readonly record struct Ray3
{
    public Point3 Origin { get; }
    public Vector3 Direction { get; }
    public Ray3(Point3 origin, Vector3 direction) => (Origin, Direction) = (GeometryTolerance.Finite(origin), direction.Normalized());
    public Point3 At(double distance)
    {
        if (!double.IsFinite(distance) || distance < 0) throw new GraphException("Расстояние вдоль луча должно быть конечным и неотрицательным.", "invalid_distance");
        return (Direction.Normalized() * distance).AddTo(Origin);
    }
}

public readonly record struct BoundingBox3
{
    public Point3 Min { get; }
    public Point3 Max { get; }
    public BoundingBox3(Point3 min, Point3 max)
    {
        Min = GeometryTolerance.Finite(min); Max = GeometryTolerance.Finite(max);
        if (min.X > max.X || min.Y > max.Y || min.Z > max.Z)
            throw new GraphException("Границы задают пустой диапазон.", "invalid_bounds");
    }
    public BoundingBox3 Include(Point3 p) => Union(new BoundingBox3(p, p));
    public BoundingBox3 Expand(double distance)
    {
        if (!double.IsFinite(distance) || distance < 0) throw new GraphException("Расширение границ должно быть конечным и неотрицательным.", "invalid_distance");
        var v = new Vector3(distance,distance,distance);
        return new((-v).AddTo(Min), v.AddTo(Max));
    }
    public BoundingBox3 Union(BoundingBox3 b) => new(
        new Point3(Math.Min(Min.X,b.Min.X),Math.Min(Min.Y,b.Min.Y),Math.Min(Min.Z,b.Min.Z)),
        new Point3(Math.Max(Max.X,b.Max.X),Math.Max(Max.Y,b.Max.Y),Math.Max(Max.Z,b.Max.Z)));
    public BoundingBox3? Intersect(BoundingBox3 b)
    {
        var min = new Point3(Math.Max(Min.X,b.Min.X),Math.Max(Min.Y,b.Min.Y),Math.Max(Min.Z,b.Min.Z));
        var max = new Point3(Math.Min(Max.X,b.Max.X),Math.Min(Max.Y,b.Max.Y),Math.Min(Max.Z,b.Max.Z));
        return min.X > max.X || min.Y > max.Y || min.Z > max.Z ? null : new BoundingBox3(min,max);
    }
    public bool Contains(Point3 p) => p.X >= Min.X && p.X <= Max.X && p.Y >= Min.Y && p.Y <= Max.Y && p.Z >= Min.Z && p.Z <= Max.Z;
    public IEnumerable<Point3> Corners()
    {
        foreach (double x in new[]{Min.X,Max.X})
        foreach (double y in new[]{Min.Y,Max.Y})
        foreach (double z in new[]{Min.Z,Max.Z})
            yield return new Point3(x,y,z);
    }
}

public enum UnitSystem { Millimeter, Centimeter, Meter }

/// <summary>Explicit length conversion; old documents retain their numerical coordinates unchanged.</summary>
public static class Units
{
    public static UnitSystem Parse(string code) => code switch
    {
        "mm" => UnitSystem.Millimeter, "cm" => UnitSystem.Centimeter, "m" => UnitSystem.Meter,
        _ => throw new GraphException("Поддерживаются единицы mm, cm, m.", "invalid_unit")
    };
    public static double MillimetersPerUnit(UnitSystem unit) => unit switch
    {
        UnitSystem.Millimeter => 1, UnitSystem.Centimeter => 10, UnitSystem.Meter => 1000,
        _ => throw new GraphException("Недопустимая единица измерения.", "invalid_unit")
    };
    public static double Convert(double length, UnitSystem from, UnitSystem to) =>
        GeometryTolerance.Finite(GeometryTolerance.Finite(length) * (MillimetersPerUnit(from) / MillimetersPerUnit(to)));
    public static Point3 Convert(Point3 p, UnitSystem from, UnitSystem to) =>
        new(Convert(p.X,from,to), Convert(p.Y,from,to), Convert(p.Z,from,to));
}
