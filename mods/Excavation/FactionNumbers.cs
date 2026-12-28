using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Population;

namespace Excavation;

/// The game numbers its factions anew in every session: the clans of players come after the factions of the game data, so another mod with a faction moves them all.
/// The mod keeps numbers, so the ids behind them go into the save as well, and the numbers are put right before the first tick.
sealed class FactionNumbers(string mod) : IModSaveData, IKept, IWorldReady
{
    const int Format = 2; // 2: the chests are kept too

    World? _world;
    string[] _saved = []; // by number; empty for a save made before the ids were kept

    static string[] Ids(World world) => world.SystemOf<PopulationSystem>()?.Data.Relations is { } all ? [.. Enumerable.Range(0, all.Total).Select(i => all.Record(i).Id)] : [];

    /// After the systems that read an imported save themselves.
    public void Ready(World world, bool fromSave)
    {
        _world = world;
        if (_saved.Length == 0 && Imported.Open(world, mod, "factions") is { } data) Read(data);
        var saved = _saved;
        _saved = [];
        var now = Ids(world);
        if (saved.Length == 0 || now.Length == 0) return;

        var numbers = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < now.Length; i++) numbers.TryAdd(now[i], i);
        var moved = saved.Select(id => numbers.GetValueOrDefault(id, -1)).ToArray();
        if (moved.Index().All(m => m.Index == m.Item)) return;

        // A faction that is gone leaves nobody: its number may be another's by now.
        int Now(int faction) => (uint)faction < (uint)moved.Length ? moved[faction] : faction;
        world.SystemOf<DigWork>()?.Renumber(world, Now);
        world.SystemOf<Rumours>()?.Renumber(Now);
        world.SystemOf<TownGuides>()?.Renumber(world, Now);
        world.SystemOf<Thieves>()?.Renumber(Now);
        Console.WriteLine($"mod       {mod}: the factions are numbered differently since the save; the owners of the digs were matched by id");
    }

    public Kept Kept { get; } = new("factions");

    public void Write(Stream s) => Kept.Write(s, Save);
    public void Read(Stream s) => Kept.Read(s, Load);

    void Save(Stream s)
    {
        using var w = new BinaryWriter(s, System.Text.Encoding.UTF8, leaveOpen: true);
        w.Write(Format);
        var ids = _world is { } world ? Ids(world) : _saved;
        w.Write(ids.Length);
        foreach (string id in ids) w.Write(id);
    }

    void Load(Stream s)
    {
        using var r = new BinaryReader(s, System.Text.Encoding.UTF8, leaveOpen: true);
        if (r.ReadInt32() is not (1 or Format)) throw new InvalidDataException("Unknown faction save format.");
        _saved = new string[r.ReadInt32()];
        for (int i = 0; i < _saved.Length; i++) _saved[i] = r.ReadString();
    }

    /// The entries of a table by faction under their new numbers, without those of a faction that is gone.
    internal static void Renumber<T>(SortedDictionary<int, T> table, Func<int, int> now)
    {
        var all = table.ToArray();
        table.Clear();
        foreach (var (faction, value) in all)
            if (now(faction) is >= 0 and var number) table.TryAdd(number, value);
    }
}

public sealed partial class DigWork
{
    internal void Renumber(World world, Func<int, int> now)
    {
        foreach (var dig in _digs) dig.Renumber(now);
        foreach (var cave in Settled(world))
        {
            (cave.Owner, cave.ClearedFaction) = (now(cave.Owner), now(cave.ClearedFaction));
            FactionNumbers.Renumber(cave.Known, now);
            cave.Growth.Renumber(now);
            if (cave.Colony is { } own && (own.Founder = now(own.Founder)) < 0) cave.Colony = null; // the clan is no more
        }
    }
}
