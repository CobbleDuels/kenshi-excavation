using System.Numerics;
using Meitou.Simulation.Carriers;
using Meitou.Simulation.Navigation;

namespace Excavation;

/// Conservative 3D bounds and ray tests for ground picking over caves, floor decks and set-in buildings.
internal static class CavePicking
{
    internal readonly record struct Box3(Vector3 Min, Vector3 Max);

    const float Margin = 30, FarTop = 1e7f;

    /// Full-height column over a cavity's footprint, from below its lowest floor upward: a ray landing on the mountain above a tunnel still runs AimPoint and sets OnTop.
    public static Box3 CavityBounds(ICavity c)
    {
        float minX, maxX, minZ, maxZ;
        if (c is Tunnel t)
        {
            float half = t.Plan.Shape.CircleRadius > 0 ? t.Plan.Shape.CircleRadius : t.Plan.Shape.Boxes.Max(b => b.HalfWidth);
            float x0 = t.Start - Margin, x1 = t.End + Margin, side = 1.25f * half + Margin;
            minX = minZ = float.MaxValue;
            maxX = maxZ = float.MinValue;
            for (int i = 0; i < 4; i++)
            {
                float lx = (i & 1) == 0 ? x0 : x1, ly = (i & 2) == 0 ? -side : side;
                var p = t.Plan.ToMap(new(lx, ly));
                minX = MathF.Min(minX, p.X);
                maxX = MathF.Max(maxX, p.X);
                minZ = MathF.Min(minZ, p.Y);
                maxZ = MathF.Max(maxZ, p.Y);
            }
        }
        else
        {
            // Reach is the half-diagonal of a cave's plan bounds; fold Corners in as well for any other cavity shape.
            minX = c.Origin.X - c.Reach - Margin;
            maxX = c.Origin.X + c.Reach + Margin;
            minZ = c.Origin.Z - c.Reach - Margin;
            maxZ = c.Origin.Z + c.Reach + Margin;
            foreach (var p in c.Corners)
            {
                minX = MathF.Min(minX, p.X - Margin);
                maxX = MathF.Max(maxX, p.X + Margin);
                minZ = MathF.Min(minZ, p.Y - Margin);
                maxZ = MathF.Max(maxZ, p.Y + Margin);
            }
        }
        return new(new(minX, c.Heights.Min - Margin, minZ), new(maxX, FarTop, maxZ));
    }

    public static Box3 FloorBounds(FloorGeometry floor)
    {
        Vector3 min = new(float.MaxValue), max = new(float.MinValue);
        Include(ref min, ref max, floor.Origin);
        var slab = floor.Slab;
        for (int i = 0; i < slab.Areas.Count; i++)
        {
            var a = slab.Areas[i];
            Include(ref min, ref max, OnSlab(slab, a.Min.X, a.Min.Y));
            Include(ref min, ref max, OnSlab(slab, a.Min.X, a.Max.Y));
            Include(ref min, ref max, OnSlab(slab, a.Max.X, a.Min.Y));
            Include(ref min, ref max, OnSlab(slab, a.Max.X, a.Max.Y));
        }
        foreach (var box in floor.Slabs) IncludeBox(ref min, ref max, box);
        IncludeBox(ref min, ref max, floor.Ramp);
        return new(min - new Vector3(Margin), max + new Vector3(Margin));
    }

    public static Box3 FusedBounds(Fused f)
    {
        Vector3 min = new(float.MaxValue), max = new(float.MinValue);
        foreach (var p in f.Hull) Include(ref min, ref max, new Vector3(p.X, f.Floor, p.Y));
        if (f.Hull.Length == 0)
        {
            min = new Vector3(f.Center.X - f.Radius, f.Floor, f.Center.Y - f.Radius);
            max = new Vector3(f.Center.X + f.Radius, f.Top, f.Center.Y + f.Radius);
        }
        return new(new(min.X - Margin, f.Floor - Margin, min.Z - Margin), new(max.X + Margin, f.Top + Margin, max.Z + Margin));
    }

    /// Ray segment origin + direction * t for t in [0, maxDistance] against a world-space AABB (slab test).
    public static bool RayHitsBox(Vector3 origin, Vector3 direction, float maxDistance, in Box3 box) =>
        RayHitsBox(origin, direction, maxDistance, box.Min, box.Max);

    public static bool RayHitsBox(Vector3 origin, Vector3 direction, float maxDistance, Vector3 min, Vector3 max)
    {
        if (maxDistance < 0) return false;
        float lo = 0, hi = maxDistance;
        for (int i = 0; i < 3; i++)
        {
            float o = origin[i], d = direction[i];
            if (MathF.Abs(d) < 1e-8f)
            {
                if (o < min[i] || o > max[i]) return false;
                continue;
            }
            float inv = 1f / d;
            float t0 = (min[i] - o) * inv, t1 = (max[i] - o) * inv;
            lo = MathF.Max(lo, MathF.Min(t0, t1));
            hi = MathF.Min(hi, MathF.Max(t0, t1));
            if (lo > hi) return false;
        }
        return true;
    }

    static Vector3 OnSlab(CarrierFloor slab, float x, float z) =>
        Vector3.Transform(new Vector3(x, slab.Height, z), slab.Rotation) + slab.Position;

    static void Include(ref Vector3 min, ref Vector3 max, Vector3 p) => (min, max) = (Vector3.Min(min, p), Vector3.Max(max, p));

    static void IncludeBox(ref Vector3 min, ref Vector3 max, NavBox box)
    {
        var m = Matrix4x4.CreateFromQuaternion(box.Rotation);
        var e = new Vector3(
            MathF.Abs(m.M11) * box.Half.X + MathF.Abs(m.M21) * box.Half.Y + MathF.Abs(m.M31) * box.Half.Z,
            MathF.Abs(m.M12) * box.Half.X + MathF.Abs(m.M22) * box.Half.Y + MathF.Abs(m.M32) * box.Half.Z,
            MathF.Abs(m.M13) * box.Half.X + MathF.Abs(m.M23) * box.Half.Y + MathF.Abs(m.M33) * box.Half.Z);
        Include(ref min, ref max, box.Centre - e);
        Include(ref min, ref max, box.Centre + e);
    }
}
