using System.Numerics;
using Meitou.Modding;
using Meitou.Simulation;

namespace Excavation;

/// For other mods, by reflection: plain types only, so neither mod needs the other. Call it from a game tick where the simulation runs (the server);
/// anywhere else there are no caves and nothing is taken. Nothing here throws. What is public here stays as it is between versions.
///
///   var api = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "Excavation")?.GetType("Excavation.ExcavationApi");
public static class ExcavationApi
{
    /// Goes up when something is added.
    public const int Version = 1;

    /// One row for each cave people can walk into. Caves are made when a player first comes within some 900 m, so the list grows as the world is explored.
    /// Id (string): the same for as long as the cave exists, also after loading.
    /// Kind (string): Den, Empty, Hideout, Base, Ruin or Town. Name (string): only towns have one, else "".
    /// X, Z (double): the entrance. InsideX, InsideY, InsideZ (double): on the floor of the room farthest from it.
    /// Occupied (bool): somebody of this mod lives or shelters there now, or a player holds it. Taken (bool): a mod has it, see Take.
    public static IReadOnlyList<IReadOnlyDictionary<string, object>> Caves()
    {
        if (Now is not var (world, work, taken)) return [];
        return [.. Open(work).Select(c =>
        {
            var inside = c.Rooms.MaxBy(r => Vector2.DistanceSquared(new(r.X, r.Z), c.Mouth));
            return new Dictionary<string, object>
            {
                ["Id"] = c.Id, ["Kind"] = c.Kind.ToString(), ["Name"] = c.Colony?.Name ?? (c.Kind == CaveKind.Town ? TownPlaces.NameOf(c.Seed) : ""),
                ["X"] = (double)c.Mouth.X, ["Z"] = (double)c.Mouth.Y, ["InsideX"] = (double)inside.X, ["InsideY"] = (double)inside.Y, ["InsideZ"] = (double)inside.Z,
                ["Occupied"] = IsOccupied(world, c), ["Taken"] = taken.IsTaken(world, c),
            };
        })];
    }

    /// Keeps this mod's residents and visitors out of an empty cave for 3 game days, for people of yours. Again by the same mod: 3 days from now.
    /// Kept in the save. false when there is no such cave, it is Occupied, it is a town, or another mod has it.
    public static bool Take(string caveId, string modId) => !string.IsNullOrWhiteSpace(modId) && Now is var (world, work, taken)
        && Open(work).FirstOrDefault(c => c.Id == caveId) is { Kind: not CaveKind.Town } cave && !IsOccupied(world, cave) && taken.Take(world, cave, modId);

    /// Gives it back before that. false when that mod does not have it. New residents take their usual time to come.
    public static bool Release(string caveId, string modId) => Now is var (world, _, taken) && taken.Release(world, caveId, modId);

    static (World, DigWork, TakenCaves)? Now => TakenCaves.World is { } world && world.SystemOf<DigWork>() is { Kept.Asleep: false, CavesClosed: false } work
        && world.SystemOf<TakenCaves>() is { } taken ? (world, work, taken) : null;

    static IEnumerable<Cave> Open(DigWork work) => work.Caves.Where(c => c.Rooms.Length > 0 && (c.Kind == CaveKind.Town || c is { Accessible: true, Populated: true }));

    static bool IsOccupied(World world, Cave c) => c.Groups.Count > 0 || c.Colony is not null || c.Owner >= 0 || world.SystemOf<CaveGuests>()?.IsIn(world, c) == true;
}

/// The caves other mods have taken for people of theirs, and until when.
sealed class TakenCaves : IModSaveData, IKept, IWorldReady, IStateHashed
{
    const int Format = 1;
    const double Hours = 72;

    static WeakReference<World>? s_world;

    /// The world that was loaded last.
    internal static World? World => s_world is { } last && last.TryGetTarget(out var world) ? world : null;

    readonly SortedDictionary<string, (string Mod, double Until)> _taken = new(StringComparer.Ordinal);

    public void Ready(World world, bool fromSave) => s_world = new(world);

    internal bool IsTaken(World world, Cave c) => _taken.Count > 0 && c.Owner < 0 && _taken.TryGetValue(c.Id, out var by) && by.Until > world.GameHours;

    internal bool Take(World world, Cave c, string mod)
    {
        if (IsTaken(world, c) && _taken[c.Id].Mod != mod) return false;
        foreach (string old in _taken.Where(t => t.Value.Until <= world.GameHours).Select(t => t.Key).ToArray()) _taken.Remove(old);
        _taken[c.Id] = (mod, world.GameHours + Hours);
        return true;
    }

    internal bool Release(World world, string cave, string mod) =>
        cave is not null && _taken.TryGetValue(cave, out var by) && by.Mod == mod && _taken.Remove(cave) && by.Until > world.GameHours;

    public void Hash(ref StateHasher h)
    {
        h.Add(_taken.Count);
        foreach (var (id, by) in _taken) { h.Add(Rng.StableHash(id)); h.Add(Rng.StableHash(by.Mod)); h.Add(by.Until); }
    }

    public Kept Kept { get; } = new("taken");

    public void Write(Stream s) => Kept.Write(s, Save);
    public void Read(Stream s) => Kept.Read(s, Load);

    void Save(Stream s)
    {
        using var w = new BinaryWriter(s, System.Text.Encoding.UTF8, leaveOpen: true);
        w.Write(Format);
        w.Write(_taken.Count);
        foreach (var (id, by) in _taken) { w.Write(id); w.Write(by.Mod); w.Write(by.Until); }
    }

    void Load(Stream s)
    {
        using var r = new BinaryReader(s, System.Text.Encoding.UTF8, leaveOpen: true);
        if (r.ReadInt32() is var format && format != Format) throw new InvalidDataException($"format {format}");
        _taken.Clear();
        for (int left = r.ReadInt32(); left > 0; left--) _taken[r.ReadString()] = (r.ReadString(), r.ReadDouble());
    }
}
