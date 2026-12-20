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

    const int Tries = 90;

    /// A square being searched. It takes one try per tick: all of them at once could freeze the game for over a second.
    sealed record Pending(int Cell, Vector2 At, int Seed, CaveKind Kind, Random Dice)
    {
        public int Tried;
    }
    Pending? _search;

    /// Makes each world's caves its own; kept in the save.
    internal int Salt;

    /// A square just settled, with its cave or with none. An unfinished search starts over after loading, with the same dice.
    internal (int Cell, Cave? Cave)? Find(World world, PopulationData data, IReadOnlySet<int> made,
        IReadOnlyDictionary<int, int> redo, IReadOnlyList<Cave> caves)
    {
        if (_search is null)
        {
            if (world.Tick % 60 != 0 || Pick(world, made) is not { } next) return null;
            int tries = redo.GetValueOrDefault(next.Cell);
            int salt = Salt != 0 ? Salt : unchecked((int)(world.Seed ^ (world.Seed >> 32)));
            var dice = new Random(unchecked((next.Cell + 1) * 7919 + tries * 104729 + salt));
            if (tries == 0 && dice.Next(5) < 3) return (next.Cell, null);
            int seed = (next.Cell + 1) * 1000000 + tries * 100000 + dice.Next(1, 100000);
            _search = new(next.Cell, next.At, seed, Excavation.PickKind(seed), dice);
        }
        int cell = _search.Cell;
        if (Try(world, data, _search, caves) is { } cave)
        {
            _search = null;
            return (cell, cave);
        }
        if (++_search.Tried < Tries) return null;
        _search = null;
        return (cell, null);
    }

    static (int Cell, Vector2 At)? Pick(World world, IReadOnlySet<int> made)
    {
        (int Id, float Far, Vector2 At) best = (-1, Reach, default);
        if (world.Settings.Server is null && world.ViewPosition is { } view) Consider(view);
        else if (world.Settings.Server is not null)
            for (int slot = 0; slot < world.Characters.HighWater; slot++)
                if (world.Characters.Next[slot].Alive && world.Characters.Cold(slot) is { IsPlayer: true }) Consider(world.Characters.Next[slot].Position);

        return best.Id < 0 ? null : (best.Id, best.At);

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

    Cave? Try(World world, PopulationData data, Pending s, IReadOnlyList<Cave> caves)
    {
        var p = Corner(s.Cell % Sides, s.Cell / Sides) + new Vector2(Margin) + new Vector2(s.Dice.NextSingle(), s.Dice.NextSingle()) * (Cell - 2 * Margin);
        if (terrain.HeightAt(p.X, p.Y) < 125 || Vector2.Distance(p, s.At) < Margin) return null;
        if (data.Sites.Any(o => Vector2.Distance(new(o.Position.X, o.Position.Z), p) < o.Town.Radius + FromTown)) return null;
        // Facing the steepest climb: a wall, when there is one.
        var forward = Enumerable.Range(0, 12).Select(a => new Vector2(MathF.Cos(a * MathF.PI / 6), MathF.Sin(a * MathF.PI / 6)))
            .MaxBy(d => terrain.HeightAt(p.X + d.X * 260, p.Y + d.Y * 260));
        if (!Reachable(p, forward)) return null;
        // The last tries accept a small cave, which fits almost any relief.
        var kind = Residents.FitToRegion(world, data, p, s.Tried < 44 ? s.Kind : s.Tried < 68 ? CaveKind.Hideout : CaveKind.Empty);
        // Faction camps and ruins are rare: never two in the same area.
        if (kind is CaveKind.Base or CaveKind.Ruin && caves.Any(o => o.Kind is CaveKind.Base or CaveKind.Ruin && Vector2.Distance(o.Mouth, p) < BetweenLarge))
            kind = Residents.FitToRegion(world, data, p, CaveKind.Den);
        var target = p + forward * 140;
        return new Generator(s.Seed, kind, terrain.HeightAt).Generate($"cave-{s.Seed}", new(p.X, 0, p.Y), new(target.X, 0, target.Y));
    }
}
