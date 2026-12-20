using System.Numerics;
using Meitou.Data.World;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Population;

namespace Excavation;

/// Puts caves all over the world: the map is split into squares and two in every five get one, picked when a player first comes near
/// and kept in the save. It goes where the relief of that biome can hold the cave, away from towns.
sealed class Scatterer(ModTerrain terrain)
{
    const float Cell = 8000, Reach = 9000, Margin = 900, FromTown = 1500, BetweenLarge = 20000;
    const int Sides = (int)(WorldLayout.WorldSize / Cell) + 1;

    internal (int Cell, Cave? Cave)? Find(World world, PopulationData data, IReadOnlySet<int> made,
        IReadOnlyDictionary<int, int> redo, IReadOnlyList<Cave> caves)
    {
        (int Id, float Far, Vector2 At) best = (-1, Reach, default);
        if (world.Settings.Server is null && world.ViewPosition is { } view) Consider(view);
        else if (world.Settings.Server is not null)
            for (int slot = 0; slot < world.Characters.HighWater; slot++)
                if (world.Characters.Next[slot].Alive && world.Characters.Cold(slot) is { IsPlayer: true }) Consider(world.Characters.Next[slot].Position);

        if (best.Id < 0) return null;
        int tries = redo.GetValueOrDefault(best.Id);
        return (best.Id, Search(data, Corner(best.Id % Sides, best.Id / Sides), best.At, best.Id, tries, caves));

        void Consider(Vector3 at)
        {
            var eye = new Vector2(at.X, at.Z);
            int radius = (int)(Reach / Cell) + 1, cx = Index(at.X), cz = Index(at.Z);
            for (int z = cz - radius; z <= cz + radius; z++)
                for (int x = cx - radius; x <= cx + radius; x++)
                {
                    int id = z * Sides + x;
                    if (x < 0 || z < 0 || x >= Sides || z >= Sides || made.Contains(id)) continue;
                    var corner = Corner(x, z);
                    float far = Vector2.Distance(eye, Vector2.Clamp(eye, corner, corner + new Vector2(Cell)));
                    if (far < best.Far) best = (id, far, eye);
                }
        }
    }

    public static int SquareOf(Vector2 p) => Index(p.Y) * Sides + Index(p.X);

    static int Index(float v) => (int)MathF.Floor((v + WorldLayout.WorldSize / 2f) / Cell);
    static Vector2 Corner(int x, int z) => new(x * Cell - WorldLayout.WorldSize / 2f, z * Cell - WorldLayout.WorldSize / 2f);

    /// Can people walk up to it from the front? On a plateau or halfway up a cliff no heading works.
    bool Reachable(Vector2 p, Vector2 forward)
    {
        for (int side = -2; side <= 2; side++)
        {
            var heading = Cave.Outward(forward, side * 0.4f);
            float before = terrain.HeightAt(p.X, p.Y);
            bool free = true;
            for (float far = 40; far <= 1600 && free; far += 40)
            {
                float now = terrain.HeightAt(p.X + heading.X * far, p.Y + heading.Y * far);
                free = MathF.Abs(now - before) < 26 && now > 105;
                before = now;
            }
            if (free) return true;
        }
        return false;
    }

    Cave? Search(PopulationData data, Vector2 corner, Vector2 eye, int cell, int tries, IReadOnlyList<Cave> caves)
    {
        var r = new Random(unchecked((cell + 1) * 7919 + tries * 104729));
        if (tries == 0 && r.Next(5) < 3) return null;
        int seed = (cell + 1) * 1000000 + tries * 100000 + r.Next(1, 100000);
        var kind = Excavation.PickKind(seed);
        // The last points accept a small cave, which fits almost any relief.
        for (int i = 0; i < 90; i++)
        {
            var p = corner + new Vector2(Margin) + new Vector2(r.NextSingle(), r.NextSingle()) * (Cell - 2 * Margin);
            if (terrain.HeightAt(p.X, p.Y) < 125 || Vector2.Distance(p, eye) < Margin) continue;
            if (data.Sites.Any(s => Vector2.Distance(new(s.Position.X, s.Position.Z), p) < s.Town.Radius + FromTown)) continue;
            // Facing the steepest climb: a wall, when there is one.
            var forward = Enumerable.Range(0, 12).Select(a => new Vector2(MathF.Cos(a * MathF.PI / 6), MathF.Sin(a * MathF.PI / 6)))
                .MaxBy(d => terrain.HeightAt(p.X + d.X * 260, p.Y + d.Y * 260));
            if (!Reachable(p, forward)) continue;
            var t = Residents.FitToRegion(data, p, i < 44 ? kind : i < 68 ? CaveKind.Hideout : CaveKind.Empty);
            // Faction camps and ruins are rare: never two in the same area.
            if (t is CaveKind.Base or CaveKind.Ruin && caves.Any(o => o.Kind is CaveKind.Base or CaveKind.Ruin && Vector2.Distance(o.Mouth, p) < BetweenLarge))
                t = Residents.FitToRegion(data, p, CaveKind.Den);
            var target = p + forward * 140;
            if (new Generator(seed, t, terrain.HeightAt).Generate($"cave-{seed}", new(p.X, 0, p.Y), new(target.X, 0, target.Y)) is { } cave) return cave;
        }
        return null;
    }
}
