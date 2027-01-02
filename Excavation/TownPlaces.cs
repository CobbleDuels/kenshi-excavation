using System.Numerics;
using Meitou.Data.World;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Ground;
using Meitou.Simulation.Population;

namespace Excavation;

/// The towns of the whole world, settled from its seed before anybody finds one: a little per tick, always with the same answer.
/// The map is split into blocks far wider than a town, each with at most one in its core. Only the seed, the ground as the game made it and the game's
/// own towns decide. A player's building or an already settled square can only refuse a spot. A town enters the world when somebody comes near.
sealed class TownPlaces(ModTerrain terrain) : ITickSystem, IModSaveData, IKept, IStateHashed
{
    const int Format = 1;
    internal const float Block = 40000, Core = 19000; // two cores are never closer than a town may be to another
    const float Between = Block - Core, Around = 4000, Edge = 5000, FromTown = 1500, Reveal = 9000, Priority = 14000;
    internal const int Sides = (int)(WorldLayout.WorldSize / Block) + 2, Tries = 60;
    const int SpotsPerTick = 6, RowsPerTick = 4, Chance = 60, VastChance = 18, VastTries = 30, VastSteps = 5;
    const int FirstSeed = 900000; // the towns of old saves drew theirs below it

    sealed class Place(int block, int seed, Vector2 mouth)
    {
        public int Block => block;
        public int Seed => seed;
        public Vector2 Mouth => mouth;
        public Cave? Hidden; // until somebody comes near
        public IEnumerator<int>? Trench;
        public bool Ready;
    }

    sealed class Search(int block, Random dice)
    {
        public int Block => block;
        public Random Dice => dice;
        public bool Vast;
        public int Tried;
        public Scatterer.Candidate? Candidate;
        public int Seed;
    }

    readonly SortedSet<int> _done = [];
    readonly SortedDictionary<int, Place> _places = [];
    int _hidden, _hiddenVersion;
    Search? _search;
    bool _planned, _off;
    bool _none; // this game has no people for a town
    int _salt;

    internal bool Settled => _off || _planned && _done.Count == Sides * Sides;
    internal int Done => _done.Count;
    internal bool HasHidden => _hidden > 0;
    internal int HiddenCount => _hidden;
    internal int HiddenVersion => _hiddenVersion;
    internal IEnumerable<Cave> Hidden => _places.Values.Select(p => p.Hidden).OfType<Cave>();

    /// Copies the towns nobody has come near to yet into <paramref name="into"/> after <paramref name="at"/>.
    internal void CopyHidden(Cave[] into, int at)
    {
        foreach (var place in _places.Values)
            if (place.Hidden is { } cave) into[at++] = cave;
    }

    #region Names

    static readonly string[] First = ["Low", "Dim", "Deep", "Hollow", "Blind", "Cold", "Lamp", "Root", "Salt", "Ash", "Rust", "Still", "Candle", "Bone", "Grey", "Moth",
        "Black", "Iron", "Dust", "Ember", "Crooked", "Silent", "Lost", "Copper", "Old", "Bitter", "Narrow", "Thorn", "Drown", "Marrow", "Wind", "Tallow"];
    static readonly string[] Last = ["well", "gate", "rest", "market", "haven", "fold", "hearth", "ditch", "warren", "step", "cross", "side", "vault", "reach", "ford", "hall",
        "burrow", "hollow", "bend", "den", "cellar", "shaft", "mouth", "keep", "pit", "root", "drop", "arch", "court", "nest", "way", "lantern"];

    /// Settled with the world, not when a player walked by in an older save.
    internal static bool IsPlaced(int seed) => seed % 1000000 >= FirstSeed;

    internal static string NameOf(int seed)
    {
        if (!IsPlaced(seed)) return CaveLife.TownName;
        // By the square of the map it is in: two towns of a world never share a name.
        int n = seed / 1000000 * 397 % (First.Length * Last.Length);
        return First[n / Last.Length] + Last[n % Last.Length];
    }

    #endregion

    public void SlowWorld(World world)
    {
        if (Kept.Asleep) return;
        if (_off || world.SystemOf<DigWork>() is not { } work || world.SystemOf<PopulationSystem>() is not { Data: var data }) return;
        if (work.CavesClosed)
        {
            _off = true;
            _places.Clear();
            _hidden = 0;
            _hiddenVersion++;
            _search = null;
            return;
        }
        if (Halls.TownAssets is { IsCompleted: true, IsCompletedSuccessfully: false }) return;
        if (!_planned)
        {
            if (_salt == 0) _salt = work.Salt(world);
            _planned = true;
            Plan();
        }
        if (_done.Count < Sides * Sides) _none = Residents.FitToRegion(world, data, default, CaveKind.Town) != CaveKind.Town;
        if (_done.Count < Sides * Sides && !_none && Halls.TownAssets is { IsCompletedSuccessfully: true }) Advance(world, work, data);
        Approach(world, work);
    }

    /// Blocks that get no town whatever the ground is.
    void Plan()
    {
        for (int block = 0; block < Sides * Sides; block++)
            if (Dice(block).Next(100) >= Chance || !Overlaps(CoreOf(_salt, block), Edge)) _done.Add(block);
    }

    static bool Overlaps((Vector2 Min, Vector2 Max) core, float edge)
    {
        float half = WorldLayout.WorldSize / 2f - edge;
        return core.Min.X < half && core.Min.Y < half && core.Max.X > -half && core.Max.Y > -half;
    }

    Random Dice(int block) => new(unchecked((block + 1) * 15485863 + _salt * 31 + 5));

    /// The grid is shifted by the seed, so towns are not in the same regions of every world.
    internal static (Vector2 Min, Vector2 Max) CoreOf(int salt, int block)
    {
        var r = new Random(unchecked(salt * 7919 + 77));
        var min = new Vector2(block % Sides - r.NextSingle(), block / Sides - r.NextSingle()) * Block - new Vector2(WorldLayout.WorldSize / 2f - (Block - Core) / 2);
        return (min, min + new Vector2(Core));
    }

    /// Squares near a core not searched yet wait for it: otherwise a cave made first would decide where the town goes.
    internal bool Waits(int square)
    {
        if (_off || _none || Halls.TownAssets is { IsCompleted: true, IsCompletedSuccessfully: false }) return false;
        if (!_planned) return true;
        if (_done.Count == Sides * Sides) return false;
        var (min, max) = Scatterer.Bounds(square);
        for (int block = 0; block < Sides * Sides; block++)
        {
            if (_done.Contains(block)) continue;
            var core = CoreOf(_salt, block);
            if (core.Min.X - Around < max.X && core.Min.Y - Around < max.Y && core.Max.X + Around > min.X && core.Max.Y + Around > min.Y) return true;
        }
        return false;
    }

    void Advance(World world, DigWork work, PopulationData data)
    {
        if (_search is null)
        {
            int next = Next(world);
            var dice = Dice(next);
            dice.Next(100); // the draw of Plan
            _search = new(next, dice) { Vast = dice.Next(100) < VastChance };
        }
        var s = _search;
        for (int spots = SpotsPerTick; s.Candidate is null; spots--)
        {
            if (s.Tried == Tries)
            {
                Finish(null);
                return;
            }
            if (spots == 0) return;
            s.Tried++;
            var core = CoreOf(_salt, s.Block);
            var at = core.Min + new Vector2(s.Dice.NextSingle(), s.Dice.NextSingle()) * Core;
            // A few blocks look for a colossal hall first. The other towns are ordinary ones.
            bool vast = s.Vast && s.Tried <= VastTries;
            do s.Seed = (Scatterer.SquareOf(at) + 1) * 1000000 + FirstSeed + s.Dice.Next(1, 100000);
            while (ColossalHall.Chosen(s.Seed) != vast);
            float half = WorldLayout.WorldSize / 2f - Edge;
            if (MathF.Abs(at.X) > half || MathF.Abs(at.Y) > half) continue;
            if (data.Sites.Any(o => Vector2.Distance(new(o.Position.X, o.Position.Z), at) < o.Town.Radius + FromTown)) continue;
            if (work.IsSettled(Scatterer.SquareOf(at)) || work.Caves.Any(c => c.Kind == CaveKind.Town && Vector2.Distance(c.Mouth, at) < Between)) continue;
            s.Candidate = Scatterer.Look(at, CaveGround.Of(terrain, TerrainPatches.Empty), s.Seed, data);
        }

        // Most of the ground a colossal hall asks for is only looked at, which is cheap.
        Cave? cave = null;
        for (int n = s.Vast && s.Tried <= VastTries ? VastSteps : 1; !s.Candidate.Advance($"{DigWork.CavePrefix}{s.Seed}", out cave);)
            if (--n <= 0) return;
        s.Candidate = null;
        if (cave is null || Scatterer.UnderTown(data, cave) || work.IsBlocked(world, cave) || Stones.Blocks(cave)) return;
        Finish(cave);

        void Finish(Cave? town)
        {
            _search = null;
            _done.Add(s.Block);
            if (town is null) return;
            _places[s.Block] = new(s.Block, town.Seed, town.Mouth) { Hidden = town, Ready = true };
            _hidden++;
            _hiddenVersion++;
            work.TakeSquare(Scatterer.SquareOf(town.Mouth));
        }
    }

    /// Where somebody is comes first: the caves around them are waiting. The order never changes the answer.
    int Next(World world)
    {
        (int Block, float Far) best = (-1, Priority);
        int first = -1;
        for (int block = 0; block < Sides * Sides; block++)
        {
            if (_done.Contains(block)) continue;
            if (first < 0) first = block;
            var (min, max) = CoreOf(_salt, block);
            foreach (var eye in Scatterer.Viewers(world))
                if (Vector2.Distance(eye, Vector2.Clamp(eye, min, max)) is var far && far < best.Far) best = (block, far);
        }
        return best.Block >= 0 ? best.Block : first;
    }

    /// Opens the towns somebody is getting near to. One under a player's building stays closed for as long as it stands there.
    void Approach(World world, DigWork work)
    {
        if (_places.Count == 0) return;
        foreach (var place in _places.Values)
            if (place is { Trench: { } rows })
            {
                for (int n = 0; n < RowsPerTick && place.Trench is not null; n++)
                    if (!rows.MoveNext()) (place.Trench, place.Ready) = (null, true);
                return;
            }
        if (world.Tick % 30 != 0) return;
        foreach (var place in _places.Values)
        {
            if (place.Hidden is not { } cave || !Scatterer.Viewers(world).Any(eye => Vector2.Distance(eye, place.Mouth) < Reveal)) continue;
            if (!place.Ready) place.Trench = cave.PrepareTownTrench().GetEnumerator();
            else if (work.Open(world, cave))
            {
                place.Hidden = null;
                _hidden--;
                _hiddenVersion++;
            }
        }
    }

    public void Hash(ref StateHasher h)
    {
        h.Add(_salt);
        h.Add(_off ? 1 : 0);
        h.Add(_done.Count);
        foreach (int block in _done) h.Add(block);
        foreach (var (block, place) in _places)
        {
            h.Add(block);
            h.Add(place.Seed);
            h.Add(place.Hidden is null ? 0 : 1);
        }
    }

    public Kept Kept { get; } = new("town-places");

    public void Write(Stream s) => Kept.Write(s, Save);
    public void Read(Stream s) => Kept.Read(s, Load);

    void Save(Stream s)
    {
        using var w = new BinaryWriter(s, System.Text.Encoding.UTF8, leaveOpen: true);
        w.Write(Format);
        w.Write(DigWork.Format); // of the caves below
        w.Write(_planned); w.Write(_off); w.Write(_salt);
        w.Write(_done.Count);
        foreach (int block in _done) w.Write(block);
        w.Write(_places.Count);
        foreach (var (block, place) in _places)
        {
            w.Write(block); w.Write(place.Seed); w.Write(place.Mouth.X); w.Write(place.Mouth.Y);
            w.Write(place.Hidden is not null);
            place.Hidden?.Save(w);
        }
    }

    void Load(Stream s)
    {
        using var r = new BinaryReader(s, System.Text.Encoding.UTF8, leaveOpen: true);
        int version = r.ReadInt32();
        if (version is < 1 or > Format) throw new InvalidDataException("Unknown underground town save format.");
        int caves = r.ReadInt32();
        _planned = r.ReadBoolean(); _off = r.ReadBoolean(); _salt = r.ReadInt32();
        for (int n = r.ReadInt32(); n > 0; n--) _done.Add(r.ReadInt32());
        _hidden = 0;
        for (int n = r.ReadInt32(); n > 0; n--)
        {
            int block = r.ReadInt32();
            var place = new Place(block, r.ReadInt32(), new(r.ReadSingle(), r.ReadSingle()));
            if (r.ReadBoolean())
            {
                place.Hidden = Cave.Read(r, caves);
                _hidden++;
            }
            _places.Add(block, place);
        }
        _hiddenVersion++;
    }
}

public sealed partial class DigWork
{
    TownPlaces? _townPlaces;
    TownPlaces? _settledPlaces;
    Cave[]? _settledCaves;
    Cave[]? _settled;
    int _settledHiddenVersion;

    internal bool CavesClosed => _cavesDisabled || _cleaning is not null;
    internal int Salt(World world) => _scatterer.SaltOf(world);
    internal bool IsSettled(int square) => _cells.Contains(square);
    internal void TakeSquare(int square) => _cells.Add(square);

    /// Every cave there is, with the towns nobody has come near to yet. Same array while neither changes.
    internal Cave[] Settled(World world)
    {
        var places = _townPlaces ??= world.SystemOf<TownPlaces>();
        if (places is not { HasHidden: true })
        {
            _settled = null;
            return Caves;
        }
        if (_settled is { } settled && ReferenceEquals(_settledPlaces, places) && ReferenceEquals(_settledCaves, Caves)
            && _settledHiddenVersion == places.HiddenVersion)
            return settled;
        var all = new Cave[Caves.Length + places.HiddenCount];
        Caves.CopyTo(all, 0);
        places.CopyHidden(all, Caves.Length);
        (_settledPlaces, _settledCaves, _settledHiddenVersion) = (places, Caves, places.HiddenVersion);
        return _settled = all;
    }

    bool WaitsForTown(int square) => _townPlaces?.Waits(square) == true;

    /// Is something of a player, or another cave, where this town would be?
    internal bool IsBlocked(World world, Cave c)
    {
        Vector2 center = new(c.Origin.X, c.Origin.Z);
        return world.Buildings.All.Any(b => !b.TownBuilt && Vector2.Distance(new(b.Position.X, b.Position.Z), center) < c.Reach + 150)
            || Settled(world).Any(o => o != c && Vector3.Distance(o.Origin, c.Origin) < o.Reach + c.Reach + 100)
            || _digs.Any(d => Meets(d.Plan, c));
    }

    internal bool Open(World world, Cave town)
    {
        if (IsBlocked(world, town) || Occupied(world, town) || world.Terrain.Patches.Count >= WorldTerrain.MaxPatches) return false;
        Caves = [.. Caves, town];
        var trench = town.Trench(terrain.ReadSamples);
        QueueCut(world, trench, trench.Id);
        return true;
    }
}
