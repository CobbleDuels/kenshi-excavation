using System.Numerics;
using Meitou.Data.World;
using Meitou.Modding;
using Meitou.Simulation.Population;

namespace Excavation;

/// Puts caves all over the world: the map is split into squares and two in every five get one, picked when the camera first comes near
/// and kept in the save. It goes where the relief of that biome can hold the cave, away from towns.
sealed class Scatterer(ModContext c, DigWork digWork, Func<Cave, TerrainPatch> trench)
{
    const float Cell = 8000, Reach = 9000, Margin = 900, FromTown = 1500, BetweenLarge = 20000;
    const int Sides = (int)(WorldLayout.WorldSize / Cell) + 1;

    public DigWork DigWork => digWork;

    Task? _search;
    int _frame;

    public void Frame(Vector3 eye)
    {
        if (++_frame % 30 != 0 || _search is { IsCompleted: false } || digWork.Data is not { } data) return;
        var made = digWork.Cells;
        (int Id, float Far) best = (-1, Reach);
        int radius = (int)(Reach / Cell) + 1, cx = Index(eye.X), cz = Index(eye.Z);
        for (int z = cz - radius; z <= cz + radius; z++)
            for (int x = cx - radius; x <= cx + radius; x++)
            {
                if (x < 0 || z < 0 || x >= Sides || z >= Sides || made.Contains(z * Sides + x)) continue;
                var corner = Corner(x, z);
                float far = Vector2.Distance(new(eye.X, eye.Z), Vector2.Clamp(new(eye.X, eye.Z), corner, corner + new Vector2(Cell)));
                if (far < best.Far) best = (z * Sides + x, far);
            }
        if (best.Id < 0) return;
        _search = Task.Run(() =>
        {
            Cave? cave = null;
            try { cave = Search(data, Corner(best.Id % Sides, best.Id / Sides), new(eye.X, eye.Z), digWork.Redo.Contains(best.Id)); }
            finally { c.Enqueue(new SeedCell(best.Id, cave, cave is null ? null : trench(cave)) { Tick = 0 }); }
        });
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
            float before = c.Terrain.HeightAt(p.X, p.Y);
            bool free = true;
            for (float far = 40; far <= 1600 && free; far += 40)
            {
                float now = c.Terrain.HeightAt(p.X + heading.X * far, p.Y + heading.Y * far);
                free = MathF.Abs(now - before) < 26 && now > 105;
                before = now;
            }
            if (free) return true;
        }
        return false;
    }

    Cave? Search(PopulationData data, Vector2 corner, Vector2 eye, bool guaranteed)
    {
        var r = new Random();
        if (!guaranteed && r.Next(5) < 3) return null;
        int seed = r.Next(1, 1_000_000);
        var kind = Excavation.PickKind(seed);
        // The last points accept a small cave, which fits almost any relief.
        for (int i = 0; i < 90; i++)
        {
            var p = corner + new Vector2(Margin) + new Vector2(r.NextSingle(), r.NextSingle()) * (Cell - 2 * Margin);
            if (c.Terrain.HeightAt(p.X, p.Y) < 125 || Vector2.Distance(p, eye) < Margin) continue;
            if (data.Sites.Any(s => Vector2.Distance(new(s.Position.X, s.Position.Z), p) < s.Town.Radius + FromTown)) continue;
            // Facing the steepest climb: a wall, when there is one.
            var forward = Enumerable.Range(0, 12).Select(a => new Vector2(MathF.Cos(a * MathF.PI / 6), MathF.Sin(a * MathF.PI / 6)))
                .MaxBy(d => c.Terrain.HeightAt(p.X + d.X * 260, p.Y + d.Y * 260));
            if (!Reachable(p, forward)) continue;
            var t = Residents.FitToRegion(data, p, i < 44 ? kind : i < 68 ? CaveKind.Hideout : CaveKind.Empty);
            // Faction camps and ruins are rare: never two in the same area.
            if (t is CaveKind.Base or CaveKind.Ruin && digWork.Caves.Any(o => o.Kind is CaveKind.Base or CaveKind.Ruin && Vector2.Distance(o.Mouth, p) < BetweenLarge))
                t = Residents.FitToRegion(data, p, CaveKind.Den);
            var target = p + forward * 140;
            if (new Generator(seed, t, c.Terrain.HeightAt).Generate($"cave-{seed}", new(p.X, 0, p.Y), new(target.X, 0, target.Y)) is { } cave) return cave;
        }
        return null;
    }
}
