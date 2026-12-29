using System.Numerics;
using Meitou.Game.Rendering.Objects;

namespace Excavation;

/// What keeps the cave from looking like a tunnel: stones, stalactites, roots and bones, picked by its seed.
/// The shapes are the game's own; they are copied into one mesh per texture and side, because a loose mod mesh comes out untextured.
static class Decorations
{
    public readonly record struct Part(Mesh Mesh, string Material, bool Inside);

    public const string Bones = "skeleton.dds|vurt_rib_n.dds", LooseBones = "BoneLoop_DIF_WHITE.dds|BoneLoop_NML.dds", Trees = "TreesAtlas01.dds|TreesAtlas01_N.dds|cutout",
        Concrete = "Concrete_Damaged_DIF.dds|Concrete_Damaged_NML.dds", Metal = "OutpostParts_Non-Concrete_DIF.dds|OutpostParts_Non-Concrete_NML.dds",
        Roots = "RootCluster_DIF.dds|RootCluster_NML.dds|cutout", Water = "mudpool_Liquid_DIF.dds|Water_TurbulentSmall.dds|water", Web = "web|web|web", SkullBone = "Bleached_Skull01_DIF.dds|Bleached_Skull01_NML.dds";

    [Flags]
    public enum Signs { None = 0, Webs = 1, Prey = 2, Skulls = 4 }

    /// From the name shown for whoever lives there.
    public static Signs Of(Cave c)
    {
        bool Has(params string[] words) => words.Any(w => c.Who.Contains(w, StringComparison.OrdinalIgnoreCase));
        if (c.Who.Length == 0) return Signs.None;
        if (Has("iron spider", "security", "robot")) return Signs.None;
        if (Has("spider")) return Signs.Webs | Signs.Prey;
        if (Has("cannibal", "fog", "deadhive", "reaver")) return Signs.Skulls | Signs.Prey;
        return c.Animal || Has("fishm") ? Signs.Prey : Signs.None;
    }

    static readonly string[] Stones = ["01", "04", "05", "06", "11", "12", "14", "big08", "big09", "big10", "big13"];
    static readonly string[] Pebbles = ["02", "03", "16", "17", "small18", "small19", "small20", "small21"];
    static readonly Dictionary<string, Mesh> Models = [];

    /// "dug" tells whether the player already opened space there, with that clearance: what stood there left with the rock. "taken": a gate stands there, or the way down to it.
    public static Part[] From(Cave c, Func<float, float, float> terrain, string folder, string cliff, Func<Vector3, float, bool> dug, Func<Vector3, bool> taken, Mood mood, Signs signs, List<Vector3> glows)
    {
        var r = new Random(c.Seed * 31 + 7);
        if (c.Chambered && c.Town is null) c.Town = TownPlan.Fit(c);
        var parts = new Dictionary<(string, bool), Mesh>();
        Vector2 forward = c.Forward, side = new(-forward.Y, forward.X);
        float plane = MathF.Max(c.Setback - 18, 0);

        float height(float x, float z) => c.VisibleGround(x, z, terrain);

        Corridors();
        Rooms();
        var outcrop = c.Outcrop(height);
        // Before a gate the ground is the gate's: what juts out there would lie around it in pieces.
        if (Fused.GateOf(c) is not null) outcrop = outcrop.Clip(p => Vector2.Dot(new Vector2(p.X, p.Z) + new Vector2(c.Origin.X, c.Origin.Z) - c.Wall.Point, c.Forward) - Fused.Behind);
        MeshFor(cliff, false).Append(outcrop, Matrix4x4.Identity);
        MouthRoots();
        Surroundings();
        if (c.Kind == CaveKind.Ruin) Debris();
        if (c.TownHall is null)
        {
            Growth();
            if (mood.Wet > 0.3f) Puddles();
            if (Springs.Of(c, mood) is { } spring && !dug(spring.Foot + new Vector3(0, 8, 0), spring.Reach)) Pool(spring);
        }
        if (c.Chambered && c.Town?.Identity is null) { Growth(); Puddles(); }
        Residents();
        Threshold();
        return [.. parts.Where(p => !p.Value.Empty).Select(p => new Part(p.Value, p.Key.Item1, p.Key.Item2))];

        void Corridors()
        {
            if (c.TownHall is not null) return;
            foreach (var t in c.Segments)
            {
                var ab = t.B - t.A;
                float length = ab.Length();
                if (length < 5) continue;
                Vector2 d = ab / length, n = new(-d.Y, d.X);
                for (float s = Between(0, 14); s < length; s += c.Chambered ? Between(30, 49) : Between(12, 26))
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
            if (c.TownHall is not null) return;
            foreach (var (room, radius) in c.Rooms.Zip(c.Radii))
            {
                var center = new Vector2(room.X, room.Z);
                float times = radius / 80;
                for (float a = Between(0, 0.3f); a < MathF.Tau; a += Between(0.12f, 0.3f) / times)
                    if (Wall(center, Toward(a), radius * 1.6f + 30) is { } wall) AgainstWall(wall, Toward(a));
                for (int i = c.Chambered ? 0 : (int)(r.Next(5, 10) * times * times); i > 0; i--)
                {
                    var p = center + Toward(Between(0, MathF.Tau)) * Between(0, radius * 0.95f);
                    if (c.Clearance(p.X, p.Y) > 14) Stalactites(p, 30);
                }
                for (int i = (int)(14 * times); i > 0; i--) Pebble(center + Toward(Between(0, MathF.Tau)) * Between(radius * 0.3f, radius), true);
            }

            var deep = c.Rooms.MaxBy(s => Vector2.DistanceSquared(new(s.X, s.Z), c.Mouth));
            if (c.Kind is CaveKind.Den or CaveKind.Empty) Skeleton(new(deep.X, deep.Z), 50);
            if (c.Kind != CaveKind.Town && Ore.AmountIn(c) == 0) Skeleton(new(c.DeadEnd.X, c.DeadEnd.Z), 12);
        }

        /// Stones against the wall, sometimes with a stalagmite, a column or stalactites.
        void AgainstWall(Vector2 wall, Vector2 outward)
        {
            float random = r.NextSingle(), floor = c.FloorAt(wall.X, wall.Y);
            if (random < 0.55f)
            {
                float e = c.Chambered ? Between(0.42f, 0.95f) : Between(1f, 2.6f);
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

        /// What grows in caves of this region, in patches.
        void Growth()
        {
            bool regional = c.Town?.Identity is not null;
            int chamberPlants = 0, budget = mood.Wet > 0.6f ? 28 : mood.Wet > 0 ? 12 : 4;
            foreach (var plant in mood.Plants)
            {
                // The way in shows what the cave is like before the first room does.
                var model = Model(plant.Mesh);
                var (min, max) = model.Bounds;
                float largest = MathF.Max(max.X - min.X, MathF.Max(max.Y - min.Y, max.Z - min.Z));
                foreach (var t in c.Segments)
                {
                    bool chamber = regional && t.WidthA >= TownPlan.ChamberWidth;
                    float length = Vector2.Distance(t.A, t.B), wide = (t.WidthA + t.WidthB) / 2;
                    float expected = chamber ? plant.Each * mood.Wet : plant.Each * (length + 2 * wide) / 100;
                    for (int i = (int)(expected + r.NextSingle()); i > 0; i--)
                    {
                        var point = Vector2.Lerp(t.A, t.B, r.NextSingle());
                        var direction = Toward(Between(0, MathF.Tau));
                        float radius = chamber ? Between(0.88f, 1.3f) : MathF.Sqrt(r.NextSingle());
                        var p = point + direction * wide * radius;
                        if (c.Chambered && !chamber && Vector2.DistanceSquared(p, c.Mouth) > (c.Setback + 150) * (c.Setback + 150)) continue;
                        if (chamber)
                        {
                            if (chamberPlants >= budget || plant.Light || plant.Glows || TownPlan.KeepClear(c, p, plant.Large)) continue;
                            Grow(p);
                            chamberPlants++;
                            continue;
                        }
                        if (plant.Light && r.NextSingle() > MathF.Exp(-Vector2.Distance(p, c.Mouth) / 260)) continue;
                        for (int n = plant.Glows || plant.Spot != Mood.Spot.Floor ? r.Next(1, 3) : r.Next(2, 6); n > 0; n--) Grow(p + Toward(Between(0, MathF.Tau)) * Between(0, 26));
                    }
                }

                float first = c.Segments[0].WidthA;
                for (int i = (int)(plant.Each * 2.2f + r.NextSingle()); i > 0; i--)
                {
                    var p = c.Mouth + forward * (plane + Between(4, 150)) + side * ((r.Next(2) * 2 - 1) * Between(0.5f, 1.05f) * first); // the way through stays clear
                    for (int n = r.Next(1, 4); n > 0; n--) Grow(p + Toward(Between(0, MathF.Tau)) * Between(0, 18));
                }

                void Grow(Vector2 p)
                {
                    if (c.Inward(p.X, p.Y) < plane + 3) return;
                    float scale = Between(plant.Small, plant.Large) / largest, clearance = c.Clearance(p.X, p.Y);
                    var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitY, Between(0, MathF.Tau));
                    if (plant.Spot == Mood.Spot.Ceiling)
                    {
                        if (clearance < 10 || c.CeilingAt(p.X, p.Y) is not { } ceiling || ceiling - c.FloorAt(p.X, p.Y) < 44 + (max.Y - min.Y) * scale) return;
                        Place(model, plant.Material, true, At(p, ceiling + 2 - max.Y * scale), scale, turn);
                        return;
                    }
                    if (plant.Spot == Mood.Spot.Wall)
                    {
                        var outward = Toward(Between(0, MathF.Tau));
                        if (Wall(p, outward, 220) is not { } wall) return;
                        p = wall - outward * 3;
                        clearance = 3;
                    }
                    if (clearance < 2) return;
                    var spot = At(p, c.FloorAt(p.X, p.Y) - min.Y * scale - 0.6f);
                    if (c.Chambered && TownPlan.KeepClear(c, p, Vector3.Max(Vector3.Abs(min), Vector3.Abs(max)).Length() * scale)) return;
                    Place(model, plant.Material, true, spot, scale, Align(c.FloorNormal(p.X, p.Y)) * turn);
                    if (plant.Glows && !dug(spot + new Vector3(0, 6, 0), 6)) glows.Add(spot + new Vector3(0, max.Y * scale, 0));
                }
            }
        }

        /// Outside, around the mouth: what grows within spills out, thinner with every step, and whoever lives here leaves marks.
        void Threshold()
        {
            float half = c.Segments[0].WidthA;
            foreach (var plant in mood.Plants)
            {
                if (plant.Glows || plant.Spot != Mood.Spot.Floor) continue;
                var model = Model(plant.Mesh);
                var (min, max) = model.Bounds;
                float largest = MathF.Max(max.X - min.X, MathF.Max(max.Y - min.Y, max.Z - min.Z));
                for (int i = (int)(plant.Each * 11 + r.NextSingle()); i > 0; i--)
                {
                    float away = r.NextSingle() * r.NextSingle();
                    var p = c.Mouth + forward * (plane - 8 - 150 * away) + side * ((r.Next(2) * 2 - 1) * (half * Between(0.55f, 1.15f) + 70 * away));
                    for (int n = r.Next(1, 5); n > 0; n--) Outside(p + Toward(Between(0, MathF.Tau)) * Between(0, 20), model, plant.Material, Between(plant.Small, plant.Large) * (1 - 0.35f * away) / largest, min.Y);
                }
            }
            if (signs.HasFlag(Signs.Skulls))
                for (int i = r.Next(4, 8); i > 0; i--)
                {
                    var skull = Model("newland/Assets/Things/Bleached_Skull01.mesh");
                    var (min, max) = skull.Bounds;
                    Outside(Beside(20, 100), skull, SkullBone, Between(11, 17) / MathF.Max(max.X - min.X, MathF.Max(max.Y - min.Y, max.Z - min.Z)), min.Y);
                }
            if (signs.HasFlag(Signs.Prey))
                for (int i = r.Next(8, 14); i > 0; i--)
                    Outside(Beside(5, 120), Model($"newland/Assets/Things/Foliage_BoneSET_{r.Next(1, 13):00}.mesh"), LooseBones, Between(0.8f, 1.6f), 0);

            Vector2 Beside(float from, float to) => c.Mouth + forward * (plane - Between(from, to)) + side * ((r.Next(2) * 2 - 1) * half * Between(0.3f, 1.3f));

            void Outside(Vector2 p, Mesh model, string material, float scale, float foot)
            {
                if (c.Inward(p.X, p.Y) > plane - 4) return;
                float y = height(p.X, p.Y);
                var slope = Vector3.Normalize(new(height(p.X - 4, p.Y) - height(p.X + 4, p.Y), 8, height(p.X, p.Y - 4) - height(p.X, p.Y + 4)));
                if (slope.Y < 0.6f) return; // nothing stands on the cliff itself
                Place(model, material, false, At(p, y - foot * scale - 0.6f), scale, Align(slope) * Quaternion.CreateFromAxisAngle(Vector3.UnitY, Between(0, MathF.Tau)));
            }
        }

        /// Still water in the low spots: a level sheet, seen only where the floor is lower.
        void Puddles()
        {
            const float step = 5;
            foreach (var t in c.Segments)
                for (int i = c.Chambered ? r.Next(0, 2) : r.Next(0, 2 + (int)(2 * mood.Wet)); i > 0; i--)
                {
                    var p = Vector2.Lerp(t.A, t.B, r.NextSingle());
                    if (c.Chambered)
                    {
                        var direction = t.B - t.A;
                        var bank = Vector2.Normalize(Turn(direction)) * (r.Next(2) == 0 ? -1 : 1);
                        if (Wall(p, bank, MathF.Max(t.WidthA, t.WidthB) * 1.6f) is not { } wall) continue;
                        p = wall - bank * Between(12, 19);
                    }
                    else p += Toward(Between(0, MathF.Tau)) * MathF.Min(t.WidthA, t.WidthB) * 0.6f * r.NextSingle();
                    if (c.Clearance(p.X, p.Y) < (c.Chambered ? 8 : 16) || c.Inward(p.X, p.Y) < plane + 20) continue;
                    float reach = c.Chambered ? Between(7, 12) : Between(14, 34);
                    if (TownPlan.KeepClear(c, p, reach)) continue;
                    float level = c.FloorAt(p.X, p.Y) + Between(0.5f, 0.9f), seed = Between(0, 900);
                    if (dug(At(p, level + 6), reach)) continue;
                    var sheet = new Mesh();
                    for (float x = -reach; x < reach; x += step)
                        for (float z = -reach; z < reach; z += step) sheet.Quad(Q(x, z), Q(x, z + step), Q(x + step, z + step), Q(x + step, z));
                    MeshFor(Water, true).Append(sheet.Clip(m =>
                    {
                        var at = new Vector2(m.X + c.Origin.X, m.Z + c.Origin.Z);
                        float edge = reach * (0.55f + 0.5f * Mood.Noise(new Vector3(at.X / 11, seed, at.Y / 11))) - Vector2.Distance(at, p);
                        return MathF.Min(edge * 0.05f, MathF.Min(level + 0.15f - c.FloorAt(at.X, at.Y), c.Clearance(at.X, at.Y) * 0.05f));
                    }), Matrix4x4.Identity);

                    Mesh.Vertex Q(float x, float z) => new(new Vector3(p.X + x, level + 0.35f, p.Y + z) - c.Origin, Vector3.UnitY, Vector3.UnitX, new Vector2(x, z) / 60);
                }
        }

        /// The basin the water falls in: a sheet with a ring of stones around it.
        void Pool(Springs.Spring s)
        {
            float step = s.Reach > 60 ? 16 : 4;
            var middle = new Vector2(s.Foot.X, s.Foot.Z);
            var sheet = new Mesh();
            for (float x = -s.Reach; x < s.Reach; x += step)
                for (float z = -s.Reach; z < s.Reach; z += step) sheet.Quad(Q(x, z), Q(x, z + step), Q(x + step, z + step), Q(x + step, z));
            MeshFor(Water, true).Append(sheet.Clip(m => Shore(new Vector2(m.X + c.Origin.X, m.Z + c.Origin.Z) - middle)), Matrix4x4.Identity);
            for (float a = 0; a < MathF.Tau && s.Reach <= 60; a += Between(2.2f, 4) / s.Reach)
            {
                var p = middle + Toward(a) * (s.Reach + Shore(Toward(a) * s.Reach) + Between(0.2f, 2));
                if (c.Clearance(p.X, p.Y) < -3) continue;
                float size = Between(0.14f, 0.3f);
                Place(Stone(Stones), cliff, true, At(p, s.Foot.Y + Between(-0.6f, 0.4f)), size, RandomSpin());
            }
            for (int i = 5; i > 0; i--) // wet stones the water breaks on
                Place(Stone(Stones), cliff, true, At(new Vector2(s.Pour.X, s.Pour.Z) + Toward(Between(0, MathF.Tau)) * Between(3, 8), s.Foot.Y), Between(0.12f, 0.26f), RandomSpin());
            // The cleft it comes out of: rocks that hang around the water, so it does not just start at a flat ceiling.
            for (int i = 0; i < 9; i++)
            {
                float a = i * MathF.Tau / 9 + Between(-0.2f, 0.2f);
                var along = Turn(s.Wall);
                var p = new Vector2(s.Pour.X, s.Pour.Z) + along * (MathF.Cos(a) * Between(9.5f, 12)) + s.Wall * (MathF.Sin(a) * Between(5.5f, 8));
                if (c.CeilingAt(p.X, p.Y) is { } roof) Place(Stone(Stones), cliff, true, At(p, roof - Between(0, 3)), Between(0.3f, 0.55f), RandomSpin());
            }

            // Never a circle: how far that point is inside the water.
            float Shore(Vector2 d)
            {
                var way = d.LengthSquared() > 0.01f ? Vector2.Normalize(d) : Vector2.UnitX;
                return s.Reach * (0.8f + 0.22f * Mood.Noise(new Vector3(way.X * 1.6f + 7, c.Seed % 97, way.Y * 1.6f + 7))) - d.Length();
            }

            Mesh.Vertex Q(float x, float z) => new(new Vector3(middle.X + x, s.Level, middle.Y + z) - c.Origin, Vector3.UnitY, Vector3.UnitX, new Vector2(x, z) / 60);
        }

        /// What tells who lives here before they are seen.
        void Residents()
        {
            var home = c.Rooms.Zip(c.Radii).ToArray();
            if (signs.HasFlag(Signs.Webs))
                foreach (var t in c.Segments)
                    for (int i = r.Next(3, 6) + (int)(t.WidthA / 22); i > 0; i--)
                    {
                        var p = Vector2.Lerp(t.A, t.B, r.NextSingle());
                        var outward = Toward(Between(0, MathF.Tau));
                        if (Wall(p, outward, 260) is not { } wall || c.Inward(wall.X, wall.Y) < plane + 6) continue;
                        float size = Between(22, 48);
                        Vector2 near = wall - outward * size * 0.8f, along = Turn(outward) * size * 0.6f;
                        if (c.CeilingAt(near.X, near.Y) is not { } ceiling) continue;
                        float foot = c.FloorAt(wall.X, wall.Y), top = MathF.Min(ceiling + 1, foot + 95);
                        if (top - foot < 40 || dug(At(near, top - 12), 14)) continue;
                        // From the wall to the ceiling, tilted, a little slack in the middle.
                        Vector3 a = At(wall + outward * 3 + along, top - size * Between(0.8f, 1.2f)), b = At(wall + outward * 3 - along, top - size * Between(0.5f, 1)), d = At(near + along * 0.7f, top), e = At(near - along, top);
                        var n = Vector3.Normalize(Vector3.Cross(b - a, d - a));
                        var middle = (a + b + d + e) / 4 - new Vector3(0, size * 0.08f, 0);
                        var web = MeshFor(Web, true);
                        Vector3[] rim = [a, b, e, d];
                        Vector2[] uv = [new(0, 0), new(1, 0), new(1, 1), new(0, 1)];
                        for (int k = 0; k < 4; k++) web.Triangle(V(rim[k], uv[k]), V(rim[(k + 1) % 4], uv[(k + 1) % 4]), V(middle, new(0.5f, 0.5f)));

                        Mesh.Vertex V(Vector3 at, Vector2 spot) => new(at - c.Origin, n, Vector3.UnitX, spot);
                    }
            if (signs.HasFlag(Signs.Prey))
                foreach (var (room, radius) in home)
                    for (int i = 1 + (int)(radius / 70); i > 0; i--)
                    {
                        var p = new Vector2(room.X, room.Z) + Toward(Between(0, MathF.Tau)) * Between(radius * 0.3f, radius * 0.8f);
                        Bone("foliage/rocks/ribcage.mesh", Bones, p, 14, Between(0.25f, 0.55f), 8);
                        for (int n = 9; n > 0; n--) Bone($"newland/Assets/Things/Foliage_BoneSET_{r.Next(1, 13):00}.mesh", LooseBones, p, 24, Between(0.6f, 1.2f), 1);
                    }
            if (signs.HasFlag(Signs.Skulls))
            {
                var skull = Model("newland/Assets/Things/Bleached_Skull01.mesh");
                var (min, max) = skull.Bounds;
                foreach (var (room, radius) in home)
                {
                    var p = new Vector2(room.X, room.Z) + Toward(Between(0, MathF.Tau)) * radius * 0.6f;
                    for (int n = r.Next(6, 12); n > 0; n--)
                    {
                        var q = p + Toward(Between(0, MathF.Tau)) * Between(0, 16);
                        float scale = Between(5, 8) / (max - min).Length();
                        if (c.Clearance(q.X, q.Y) > 4) Place(skull, SkullBone, true, At(q, c.FloorAt(q.X, q.Y) - min.Y * scale), scale, RandomSpin());
                    }
                }
            }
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
            if (TownPlan.KeepClear(c, new(foot.X, foot.Z), radius * 2) || taken(foot) || dug(foot + new Vector3(0, tall * 0.2f, 0), radius) || dug(foot + new Vector3(0, tall * 0.7f, 0), radius)) return;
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
            if (c.Chambered && (inside || c.Inward(spot.X, spot.Z) >= -25))
            {
                var (min, max) = model.Bounds;
                float reach = Vector3.Max(Vector3.Abs(min), Vector3.Abs(max)).Length() * scale;
                if (TownPlan.KeepClear(c, new(spot.X, spot.Z), reach)) return;
            }
            if (taken(spot) || inside && dug(spot + new Vector3(0, 6, 0), material == cliff ? 14 * scale : 6)) return;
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
