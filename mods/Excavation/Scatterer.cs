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

    const int Tries = 90, LayoutsPerTick = 2;
    const int OwnKindTries = 44, HideoutTries = 68; // after these, a hideout, then an empty cave

    /// A square being searched, a little per tick: all of it at once could freeze the game for over a second.
    sealed record Pending(int Cell, Vector2 At, int Seed, CaveKind Kind, Random Dice)
    {
        public int Tried;
        public Candidate? Candidate;
    }

    /// A place being tried: first the ways up to it, one per tick, then the layouts. It sees the terrain as it was when the try began.
    internal sealed class Candidate(Vector2 outside, Vector2 forward, CaveGround ground, Generator generator)
    {
        int _side = -2;
        bool _reachable, _begun;

        /// true when this place is settled, with its cave or with none.
        public bool Advance(string id, out Cave? cave)
        {
            cave = null;
            if (!_reachable)
            {
                _reachable = IsOpenAhead(_side);
                return !_reachable && ++_side > 2;
            }
            if (!_begun && !generator.Begin(outside, outside + forward * 140)) return true;
            _begun = true;
            return generator.Advance(id, LayoutsPerTick, out cave);
        }

        /// Can people walk up to it along this heading? On a plateau or halfway up a cliff none works.
        bool IsOpenAhead(int side)
        {
            var heading = Cave.Outward(forward, side * 0.4f);
            float before = ground.HeightAt(outside.X, outside.Y);
            for (float far = 40; far <= 1600; far += 40)
            {
                float now = ground.HeightAt(outside.X + heading.X * far, outside.Y + heading.Y * far);
                if (MathF.Abs(now - before) >= 26 || now <= 105) return false;
                before = now;
            }
            return true;
        }
    }

    Pending? _search;

    /// Makes each world's caves its own; kept in the save.
    internal int Salt;

    /// A square just settled, with its cave or with none. An unfinished search starts over after loading, with the same dice.
    internal (int Cell, Cave? Cave)? Find(World world, PopulationData data, IReadOnlySet<int> made,
        IReadOnlyDictionary<int, int> redo, IReadOnlyList<Cave> caves, Func<int, bool> waits)
    {
        // Nobody is near it any more: it waits, and starts over with the same dice when somebody comes back.
        if (_search is { } left && world.Tick % 60 == 0 && !Viewers(world).Any(eye => Far(left.Cell, eye) < Reach)) _search = null;
        if (_search is null)
        {
            if (world.Tick % 60 != 0 || Pick(world, made, waits) is not { } next) return null;
            int tries = redo.GetValueOrDefault(next.Cell);
            var dice = new Random(unchecked((next.Cell + 1) * 7919 + tries * 104729 + SaltOf(world)));
            if (tries == 0 && dice.Next(5) < 3) return (next.Cell, null);
            int seed = (next.Cell + 1) * 1000000 + tries * 100000 + dice.Next(1, 100000);
            _search = new(next.Cell, next.At, seed, Excavation.PickKind(seed), dice);
        }
        var s = _search;
        Cave? cave = null;
        s.Candidate ??= Try(world, data, s, caves);
        if (s.Candidate is { } place && !place.Advance($"{DigWork.CavePrefix}{s.Seed}", out cave)) return null;
        s.Candidate = null;
        if (cave is { } built && IsLarge(built.Kind) && NearLarge(caves, built.Mouth)) cave = null;
        if (cave is not null && UnderTown(data, cave)) cave = null;
        if (cave is null && ++s.Tried < Tries) return null;
        _search = null;
        return (s.Cell, cave);
    }

    internal int SaltOf(World world) => Salt != 0 ? Salt : unchecked((int)(world.Seed ^ (world.Seed >> 32)));

    static (int Cell, Vector2 At)? Pick(World world, IReadOnlySet<int> made, Func<int, bool> waits)
    {
        (int Id, float Far, Vector2 At) best = (-1, Reach, default);
        foreach (var eye in Viewers(world)) Consider(eye);

        return best.Id < 0 ? null : (best.Id, best.At);

        void Consider(Vector2 eye)
        {
            int radius = (int)(Reach / Cell) + 1, cx = Index(eye.X), cz = Index(eye.Y);
            for (int z = cz - radius; z <= cz + radius; z++)
                for (int x = cx - radius; x <= cx + radius; x++)
                {
                    int id = z * Sides + x;
                    if (x < 0 || z < 0 || x >= Sides || z >= Sides || made.Contains(id)) continue;
                    float far = Far(id, eye);
                    if (far < best.Far && !waits(id)) best = (id, far, eye);
                }
        }
    }

    /// Where squares are settled around: the view of a lone player, or every player's character on a server.
    internal static IEnumerable<Vector2> Viewers(World world)
    {
        if (world.Settings.Server is null)
        {
            if (world.ViewPosition is { } view) yield return new(view.X, view.Z);
            yield break;
        }
        for (int slot = 0; slot < world.Characters.HighWater; slot++)
            if (world.Characters.Next[slot].Alive && world.Characters.Cold(slot) is { IsPlayer: true })
                yield return new(world.Characters.Next[slot].Position.X, world.Characters.Next[slot].Position.Z);
    }

    static float Far(int cell, Vector2 eye)
    {
        var corner = Corner(cell % Sides, cell / Sides);
        return Vector2.Distance(eye, Vector2.Clamp(eye, corner, corner + new Vector2(Cell)));
    }

    public static int SquareOf(Vector2 p) => Index(p.Y) * Sides + Index(p.X);

    internal static (Vector2 Min, Vector2 Max) Bounds(int cell)
    {
        var corner = Corner(cell % Sides, cell / Sides);
        return (corner, corner + new Vector2(Cell));
    }

    static int Index(float v) => (int)MathF.Floor((v + WorldLayout.WorldSize / 2f) / Cell);
    static Vector2 Corner(int x, int z) => new(x * Cell - WorldLayout.WorldSize / 2f, z * Cell - WorldLayout.WorldSize / 2f);

    Candidate? Try(World world, PopulationData data, Pending s, IReadOnlyList<Cave> caves)
    {
        var p = Corner(s.Cell % Sides, s.Cell / Sides) + new Vector2(Margin) + new Vector2(s.Dice.NextSingle(), s.Dice.NextSingle()) * (Cell - 2 * Margin);
        var ground = new CaveGround(terrain._host.Patched, world.Terrain.Patches);
        if (ground.HeightAt(p.X, p.Y) < 125 || Vector2.Distance(p, s.At) < Margin) return null;
        if (data.Sites.Any(o => Vector2.Distance(new(o.Position.X, o.Position.Z), p) < o.Town.Radius + FromTown)) return null;
        // The last tries accept a small cave, which fits almost any relief.
        var kind = Residents.FitToRegion(world, data, p, s.Tried < OwnKindTries ? s.Kind : s.Tried < HideoutTries ? CaveKind.Hideout : CaveKind.Empty);
        if (IsLarge(kind) && NearLarge(caves, p))
            kind = Residents.FitToRegion(world, data, p, CaveKind.Den);
        return new(p, Climb(p, ground), ground, new(s.Seed, kind, ground.HeightAt)
        {
            Region = kind == CaveKind.Town ? mouth => TownRegion.At(data, mouth) : null,
        });
    }

    /// Facing the steepest climb: a wall, when there is one.
    static Vector2 Climb(Vector2 p, CaveGround ground) => Enumerable.Range(0, 12).Select(a => new Vector2(MathF.Cos(a * MathF.PI / 6), MathF.Sin(a * MathF.PI / 6)))
        .MaxBy(d => ground.HeightAt(p.X + d.X * 260, p.Y + d.Y * 260));

    /// A place for a town, tried with the same care; null under water.
    internal static Candidate? Look(Vector2 p, CaveGround ground, int seed, PopulationData data) => ground.HeightAt(p.X, p.Y) < 125 ? null
        : new(p, Climb(p, ground), ground, new(seed, CaveKind.Town, ground.HeightAt) { Region = mouth => TownRegion.At(data, mouth) });

    /// A colossal hall reaches far from the mouth, and no town may stand on the ground it takes.
    internal static bool UnderTown(PopulationData data, Cave cave) => cave.Colossal is { } hall
        && data.Sites.Any(o => hall.Outline(new(o.Position.X, o.Position.Z)) > -o.Town.Radius - 150);

    static bool IsLarge(CaveKind kind) => kind is CaveKind.Town or CaveKind.Base or CaveKind.Ruin;

    static bool NearLarge(IReadOnlyList<Cave> caves, Vector2 p) =>
        caves.Any(o => IsLarge(o.Kind) && Vector2.DistanceSquared(o.Mouth, p) < BetweenLarge * BetweenLarge);
}
