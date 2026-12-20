using System.Numerics;
using Meitou.Data.Ogre;
using Meitou.Game.Rendering.Objects;

namespace Excavation;

/// What keeps the cave from looking like a tunnel: stones, stalactites, roots and bones, picked by its seed.
/// The shapes are the game's own; they are copied into one mesh per texture and side, because a loose mod mesh comes out untextured.
public static class Decorations
{
    public readonly record struct Part(Mesh Mesh, string Material, bool Inside);

    public const string Bones = "skeleton.dds|vurt_rib_n.dds", LooseBones = "BoneLoop_DIF_WHITE.dds|BoneLoop_NML.dds", Trees = "TreesAtlas01.dds|TreesAtlas01_N.dds|cutout",
        Concrete = "Concrete_Damaged_DIF.dds|Concrete_Damaged_NML.dds", Metal = "OutpostParts_Non-Concrete_DIF.dds|OutpostParts_Non-Concrete_NML.dds",
        Roots = "RootCluster_DIF.dds|RootCluster_NML.dds|cutout";

    static readonly string[] Stones = ["01", "04", "05", "06", "11", "12", "14", "big08", "big09", "big10", "big13"];
    static readonly string[] Pebbles = ["02", "03", "16", "17", "small18", "small19", "small20", "small21"];
    static readonly Dictionary<string, Mesh> Models = [];

    /// "dug" tells whether the player already opened space there, with that clearance: what stood there left with the rock.
    public static Part[] From(Cave c, Func<float, float, float> terrain, string folder, string cliff, Func<Vector3, float, bool> dug)
    {
        var r = new Random(c.Seed * 31 + 7);
        var parts = new Dictionary<(string, bool), Mesh>();
        Vector2 forward = c.Forward, side = new(-forward.Y, forward.X);
        float plane = MathF.Max(c.Setback - 18, 0);

        float height(float x, float z) => c.VisibleGround(x, z, terrain);

        Corridors();
        Rooms();
        MeshFor(cliff, false).Append(c.Outcrop(height), Matrix4x4.Identity);
        MouthRoots();
        Surroundings();
        if (c.Kind == CaveKind.Ruin) Debris();
        return [.. parts.Where(p => !p.Value.Empty).Select(p => new Part(p.Value, p.Key.Item1, p.Key.Item2))];

        void Corridors()
        {
            foreach (var t in c.Segments)
            {
                var ab = t.B - t.A;
                float length = ab.Length();
                if (length < 5) continue;
                Vector2 d = ab / length, n = new(-d.Y, d.X);
                for (float s = Between(0, 14); s < length; s += Between(12, 26))
                    for (int l = -1; l <= 1; l += 2)
                    {
                        var p = t.A + d * s;
                        if (c.Inward(p.X, p.Y) < plane + 12 || Wall(p, n * l, 1.5f * MathF.Max(t.WidthA, t.WidthB)) is not { } wall) continue;
                        AgainstWall(wall, n * l);
                    }
            }
        }

        void Rooms()
        {
            foreach (var (room, radius) in c.Rooms.Zip(c.Radii))
            {
                var center = new Vector2(room.X, room.Z);
                float times = radius / 80;
                for (float a = Between(0, 0.3f); a < MathF.Tau; a += Between(0.12f, 0.3f) / times)
                    if (Wall(center, Toward(a), radius * 1.6f + 30) is { } wall) AgainstWall(wall, Toward(a));
                for (int i = (int)(r.Next(5, 10) * times * times); i > 0; i--)
                {
                    var p = center + Toward(Between(0, MathF.Tau)) * Between(0, radius * 0.95f);
                    if (c.Clearance(p.X, p.Y) > 14) Stalactites(p, 30);
                }
                for (int i = (int)(14 * times); i > 0; i--) Pebble(center + Toward(Between(0, MathF.Tau)) * Between(radius * 0.3f, radius), true);
            }

            var deep = c.Rooms.MaxBy(s => Vector2.DistanceSquared(new(s.X, s.Z), c.Mouth));
            if (c.Kind is CaveKind.Den or CaveKind.Empty) Skeleton(new(deep.X, deep.Z), 50);
            Skeleton(new(c.DeadEnd.X, c.DeadEnd.Z), 12);
        }

        /// Stones against the wall, sometimes with a stalagmite, a column or stalactites.
        void AgainstWall(Vector2 wall, Vector2 outward)
        {
            float random = r.NextSingle(), floor = c.FloorAt(wall.X, wall.Y);
            if (random < 0.55f)
            {
                float e = Between(1f, 2.6f);
                Place(Stone(Stones), cliff, true, At(wall + outward * Between(1, 8), floor + Between(-2, 4) * e), e, RandomSpin());
                if (r.Next(2) == 0) Place(Stone(Stones), cliff, true, At(wall - outward * 4 + Turn(outward) * Between(-22, 22), floor), e * 0.5f, RandomSpin());
            }
            else if (random < 0.7f)
                for (int i = r.Next(1, 4); i > 0; i--)
                {
                    var p = wall + Turn(outward) * Between(-14, 14) + outward * Between(-5, 4);
                    float tall = Between(8, 30);
                    Cone(At(p, c.FloorAt(p.X, p.Y) - 3), tall, 3 + tall * 0.17f);
                }
            else if (random < 0.78f && c.CeilingAt(wall.X - outward.X * 3, wall.Y - outward.Y * 3) is { } ceiling && ceiling - floor < 110)
            {
                float tall = ceiling - floor, thickness = Between(6, 11);
                var p = wall + outward * 2;
                Cone(At(p, floor - 3), tall * 0.62f, thickness);
                Cone(At(p, ceiling + 4), -tall * 0.62f, thickness);
            }
            var near = wall - outward * Between(6, 26);
            if (r.Next(2) == 0) Stalactites(near, 12);
            for (int i = r.Next(0, 4); i > 0; i--) Pebble(wall - outward * Between(2, 20) + Turn(outward) * Between(-12, 12), true);
        }

        void Stalactites(Vector2 p, float radius)
        {
            for (int i = r.Next(2, 6); i > 0; i--)
            {
                var q = p + Toward(Between(0, MathF.Tau)) * Between(0, radius);
                if (c.Inward(q.X, q.Y) < plane + 25 || c.Clearance(q.X, q.Y) < 3 || c.CeilingAt(q.X, q.Y) is not { } ceiling) continue;
                float available = ceiling - c.FloorAt(q.X, q.Y) - 34, tall = MathF.Min(Between(6, 34), available);
                if (tall > 5) Cone(At(q, ceiling + 3), -tall, 2.5f + tall * 0.15f);
            }
        }

        void Pebble(Vector2 p, bool inside)
        {
            float y;
            if (inside)
            {
                if (c.Inward(p.X, p.Y) < plane + 4 || c.Clearance(p.X, p.Y) < -4) return;
                y = c.FloorAt(p.X, p.Y);
            }
            else y = height(p.X, p.Y);
            Place(Stone(Pebbles), cliff, inside, At(p, y), Between(0.6f, 2f), RandomSpin());
        }

        void Skeleton(Vector2 spot, float radius)
        {
            Bone("foliage/rocks/skeleton.mesh", Bones, spot, radius, Between(0.5f, 0.8f), 3);
            Bone("foliage/rocks/ribcage.mesh", Bones, spot, radius, Between(0.5f, 0.9f), 8);
            for (int i = 12; i > 0; i--) Bone($"newland/Assets/Things/Foliage_BoneSET_{r.Next(1, 13):00}.mesh", LooseBones, spot, radius + 18, Between(0.7f, 1.5f), 1);
        }

        void Bone(string model, string material, Vector2 spot, float radius, float scale, float above)
        {
            var p = spot + Toward(Between(0, MathF.Tau)) * Between(0, radius);
            if (c.Clearance(p.X, p.Y) < 4) p = spot;
            var lying = Align(c.FloorNormal(p.X, p.Y)) is var q ? q * Quaternion.CreateFromAxisAngle(Vector3.UnitY, Between(0, MathF.Tau)) : q;
            Place(Model(model), material, true, At(p, c.FloorAt(p.X, p.Y) + above * scale), scale, lying);
        }

        /// Roots coming out of the ceiling, right after the entrance.
        void MouthRoots()
        {
            float half = c.Segments[0].WidthA;
            for (int i = r.Next(3, 6); i > 0; i--)
            {
                var p = c.Mouth + forward * (plane + Between(8, 70)) + side * Between(-0.6f, 0.6f) * half;
                if (c.CeilingAt(p.X, p.Y) is { } ceiling)
                    Place(Model("newland/Assets/Plants/RootTuft01.mesh"), Roots, true, At(p, ceiling + 2), Between(0.18f, 0.3f),
                        Quaternion.CreateFromAxisAngle(Vector3.UnitY, Between(0, MathF.Tau)));
            }
        }

        void Surroundings()
        {
            // Rubble where the outside light ends, so the ground does not change along a straight line.
            for (int i = r.Next(12, 18); i > 0; i--)
            {
                var p = c.Mouth + forward * (plane + Between(-12, 14)) + side * Between(-1.05f, 1.05f) * c.Segments[0].WidthA;
                bool inside = c.Inward(p.X, p.Y) > plane;
                if (r.Next(3) == 0) Pebble(p, inside);
                else
                {
                    float e = Between(0.15f, 0.5f);
                    Place(Stone(Stones), cliff, inside, At(p, (inside ? c.FloorAt(p.X, p.Y) : height(p.X, p.Y)) - 2 * e), e, RandomSpin());
                }
            }
            // Stones that rolled down, half buried and in very different sizes, and gravel on the ramp.
            for (int i = r.Next(5, 10); i > 0; i--)
            {
                var p = c.Mouth + forward * Between(-70, plane + 10) + side * ((r.Next(2) * 2 - 1) * (c.Segments[0].WidthA + Between(14, 90)));
                float random = r.NextSingle(), e = 0.4f + 2.2f * random * random * random;
                Place(Stone(Stones), cliff, false, At(p, height(p.X, p.Y) - 3 * e), e, RandomSpin());
                for (int n = r.Next(0, 4); n > 0; n--) Pebble(p + Toward(Between(0, MathF.Tau)) * Between(6, 20) * e, false);
            }
            for (int i = r.Next(10, 18); i > 0; i--) Pebble(c.Mouth + forward * Between(0, plane) + side * Between(-1, 1) * c.Segments[0].WidthA, false);
            for (int i = 24; i > 0; i--) Pebble(c.Mouth + Toward(Between(0, MathF.Tau)) * Between(20, 150), false);
            for (int i = r.Next(2, 4); i > 0; i--)
            {
                var p = c.Mouth + forward * Between(-90, plane * 0.6f) + side * ((r.Next(2) * 2 - 1) * Between(90, 150));
                Place(Model($"foliage/Trees/deadtree0{r.Next(1, 3)}.mesh"), Trees, false, At(p, height(p.X, p.Y) - 2), Between(1.4f, 2.4f),
                    Quaternion.CreateFromAxisAngle(Vector3.UnitY, Between(0, MathF.Tau)));
            }
            var bone = c.Mouth - forward * Between(10, 60) + side * ((r.Next(2) * 2 - 1) * Between(55, 85));
            Place(Model("foliage/rocks/ribcage.mesh"), Bones, false, At(bone, height(bone.X, bone.Y) + 4), Between(0.7f, 1.1f),
                Quaternion.CreateFromAxisAngle(Vector3.UnitY, Between(0, MathF.Tau)));
        }

        /// Concrete and metal from the old world, leaning on the walls of the hall.
        void Debris()
        {
            int largest = Array.IndexOf(c.Radii, c.Radii.Max());
            var center = new Vector2(c.Rooms[largest].X, c.Rooms[largest].Z);
            for (float a = Between(0, 0.3f); a < MathF.Tau; a += Between(0.25f, 0.5f))
            {
                if (Wall(center, Toward(a), 400) is not { } wall) continue;
                bool metal = r.Next(3) == 0;
                int pick = metal ? 1 : r.Next(1, 12);
                float e = pick is 1 or 3 ? Between(0.35f, 0.6f) : Between(0.6f, 1.1f);
                var p = wall - Toward(a) * Between(0, 12);
                Place(Model(metal ? "newland/Assets/Buildings/Outpost01_RUIN_METAL_Junk01.mesh" : $"newland/Assets/Buildings/Outpost01_RUIN_CONCRETE_Junk{pick:00}.mesh"),
                    metal ? Metal : Concrete, true, At(p, c.FloorAt(p.X, p.Y) + Between(4, 16)), e, RandomSpin());
            }
        }

        /// First point, going from inside out, where the plan ends. null where there is a passage.
        Vector2? Wall(Vector2 from, Vector2 d, float to)
        {
            for (float s = 0; s < to; s += 4)
                if (c.Clearance(from.X + d.X * s, from.Y + d.Y * s) <= 0) return from + d * s;
            return null;
        }

        void Cone(Vector3 foot, float tall, float radius)
        {
            const int sides = 7, rings = 6;
            var mesh = MeshFor(cliff, true);
            float skew = Between(0, MathF.Tau), turned = Between(0, MathF.Tau);
            var points = new Vector3[(rings + 1) * sides];
            for (int j = 0; j <= rings; j++)
            {
                float t = j / (float)rings, girth = radius * MathF.Pow(1 - t, 0.8f) * Between(0.85f, 1.15f) + 0.15f;
                var mid = foot + new Vector3(MathF.Cos(skew) * radius * 0.5f * t * t, tall * t, MathF.Sin(skew) * radius * 0.5f * t * t);
                for (int i = 0; i < sides; i++)
                {
                    var d = Toward(turned + i * MathF.Tau / sides) * girth * Between(0.8f, 1.2f);
                    points[j * sides + i] = mid + new Vector3(d.X, 0, d.Y);
                }
            }
            if (dug(foot + new Vector3(0, tall * 0.2f, 0), radius) || dug(foot + new Vector3(0, tall * 0.7f, 0), radius)) return;
            for (int j = 0; j < rings; j++)
                for (int i = 0; i < sides; i++)
                {
                    int k = (i + 1) % sides;
                    mesh.Quad(P(j, i), P(j, k), P(j + 1, k), P(j + 1, i));

                    Mesh.Vertex P(int ring, int n)
                    {
                        var m = points[ring * sides + n];
                        var outside = m - foot;
                        var normal = Vector3.Normalize(new Vector3(outside.X, 0, outside.Z) + new Vector3(0.001f, MathF.Sign(tall) * 0.2f, 0));
                        float lap = (n < i ? n + sides : n) / (float)sides;
                        return new(m - c.Origin, normal, Vector3.Normalize(new(-normal.Z, 0, normal.X)), new(lap * radius * 6 / 140, -m.Y / 140));
                    }
                }
        }

        void Place(Mesh model, string material, bool inside, Vector3 spot, float scale, Quaternion spin)
        {
            if (inside && dug(spot + new Vector3(0, 6, 0), material == cliff ? 14 * scale : 6)) return;
            MeshFor(material, inside).Append(model, Matrix4x4.CreateScale(scale) * Matrix4x4.CreateFromQuaternion(spin) * Matrix4x4.CreateTranslation(spot - c.Origin),
                material == cliff ? scale * 0.35f : 1);
        }

        Mesh MeshFor(string material, bool inside) => parts.TryGetValue((material, inside), out var m) ? m : parts[(material, inside)] = new();
        Mesh Stone(string[] choices) => Model($"newland/Assets/Rocks/Boulder{choices[r.Next(choices.Length)]}.mesh");
        Mesh Model(string name) => Models.TryGetValue(name, out var m) ? m : Models[name] = Mesh.Load(Path.Combine(folder, name));
        Quaternion RandomSpin() => Quaternion.CreateFromYawPitchRoll(Between(0, MathF.Tau), Between(-0.6f, 0.6f), Between(-0.6f, 0.6f));
        float Between(float a, float b) => a + (b - a) * r.NextSingle();
    }

    static Vector3 At(Vector2 p, float y) => new(p.X, y, p.Y);
    static Vector2 Toward(float a) => new(MathF.Cos(a), MathF.Sin(a));
    static Vector2 Turn(Vector2 d) => new(-d.Y, d.X);

    static Quaternion Align(Vector3 normal)
    {
        var axis = Vector3.Cross(Vector3.UnitY, normal);
        return axis.Length() < 1e-4f ? Quaternion.Identity : Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis), MathF.Acos(Math.Clamp(normal.Y, -1, 1)));
    }
}
