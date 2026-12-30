using System.Numerics;
using Meitou.Game.Ui;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Dialogue;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Network;
using Meitou.Simulation.Population;

namespace Excavation;

/// Asks somebody about towns under the ground, from a reply in the conversation window.
public sealed record AskRumour(CharacterId Npc, CharacterId By) : SimCommand;

/// A rough area told to one faction. At is not the mouth.
sealed record Rumour(int Faction, string Name, Vector2 At);
sealed record RumourMap(Rumour[] Rumours);

/// Travelers and people in bars talk of an underground town: a rough area goes on the map of the faction that heard it. Always true, never told twice.
sealed class Rumours(DigSettings settings) : ISnapshotSource, IModSaveData, IKept, IStateHashed
{
    const int Format = 1, Every = 40;
    const float Hearing = 90, Asking = 250, Near = 1200, Far = 2800;
    internal const string Drifters = "51707-rebirth.mod", Traveller = "62658-Dialogue.mod";

    /// What a faction has heard, and the game hour of the next rumour.
    sealed class Heard
    {
        public readonly SortedDictionary<int, Vector2> Areas = []; // by the seed of the town
        public double Next = -1;
        public int Count;
    }

    readonly SortedDictionary<int, Heard> _heard = [];
    readonly Dictionary<string, bool> _travelers = new(StringComparer.Ordinal);
    RumourMap _map = new([]);
    long _mapped = -1;

    internal static void Install(ModContext c, DigSettings settings)
    {
        c.AddSystem("rumours", _ => new Rumours(settings), SystemAnchor.AfterPart(StandardParts.Combat));
        c.RegisterCommand("ask-rumour", AskCodec, (world, ask) => DigWork.Seat(world, ask) is { } seat && DigWork.MayOrder(world, seat, ask.By));
        c.RegisterSnapshotExtra("rumours", MapCodec);
        c.AddUi(new RumourUi(settings));
    }

    public void Inputs(World world, IReadOnlyList<SimCommand> commands)
    {
        if (Kept.Asleep) return;
        foreach (var command in commands)
            if (command is AskRumour ask && DigWork.Seat(world, ask) is { } seat && DigWork.MayOrder(world, seat, ask.By)) Ask(world, seat.Faction.Index, ask);
    }

    void Ask(World world, int faction, AskRumour ask)
    {
        var table = world.Characters;
        if (!table.TryResolveNext(ask.Npc, out int npc) || !table.TryResolveNext(ask.By, out int by) || table.Cold(npc) is not { IsPlayer: false } || !Talks(table, npc)
            || Vector3.Distance(table.Next[npc].Position, table.Next[by].Position) > Asking) return;
        var heard = Of(faction);
        bool due = settings.Rumours > 0 && (heard.Next < 0 || world.GameHours >= heard.Next);
        if (!Knows(world, npc)) Say(world, ask.Npc, ask.By, "A town, down there? Only rats and rock.", free: false);
        else if (!due || !Tell(world, faction, heard, npc, by, free: false)) Say(world, ask.Npc, ask.By, "Nothing new. You know what I know.", free: false);
    }

    public void SlowWorld(World world)
    {
        if (Kept.Asleep) return;
        if (world.Tick % Every != 17 || settings.Rumours <= 0) return;
        var table = world.Characters;
        for (int by = 0; by < table.HighWater; by++)
        {
            if (!table.Next[by].Alive || table.Cold(by) is not { IsPlayer: true, Faction: var faction } || !Talks(table, by)) continue;
            var heard = Of(faction);
            // The first one takes a while: nobody opens a new world to a map full of marks.
            if (heard.Next < 0) heard.Next = world.GameHours + 1 + Dice(faction, 0).NextDouble() * 5 * Math.Min(1, settings.Rumours);
            if (world.GameHours < heard.Next) continue;
            var at = table.Next[by].Position;
            for (int npc = 0; npc < table.HighWater; npc++)
                if (table.Next[npc].Alive && table.Cold(npc) is { IsPlayer: false } && Vector3.DistanceSquared(table.Next[npc].Position, at) < Hearing * Hearing
                    && Talks(table, npc) && Knows(world, npc) && Tell(world, faction, heard, npc, by)) return;
        }
    }

    Heard Of(int faction)
    {
        if (!_heard.TryGetValue(faction, out var heard)) _heard[faction] = heard = new();
        return heard;
    }

    static Random Dice(int faction, int seed) => new(unchecked(seed * 31 + faction * 7919 + 40093));

    /// Awake, on their feet and not in a fight.
    internal static bool Talks(CharacterTable table, int slot) => table.Next[slot].Alive
        && table.Cold(slot) is { InCombat: false, Fleeing: false, InSomething: HeldState.None or HeldState.Bed, DiedTick: < 0, Medical: not { Incapacitated: true } } cold && cold.CarriedBy.IsNone;

    /// People in a bar, and those the game sends from town to town.
    bool Knows(World world, int slot)
    {
        if (world.Characters.Cold(slot) is not { IsPlayer: false, SquadId: >= 0 } cold || cold.Fighter?.IsAnimal == true || world.Squads.Find(cold.SquadId) is not { } squad
            || world.SystemOf<PopulationSystem>() is not { Data: var data }) return false;
        if (world.SystemOf<TownGuides>()?.Leads(world, squad.Id) == true) return false;
        if (squad.HomeBuilding is { IsBar: true }) return true;
        if (!_travelers.TryGetValue(squad.TemplateId, out bool travels))
        {
            string name = data.Db.Find(squad.TemplateId)?.BaseName ?? "";
            _travelers[squad.TemplateId] = travels = squad.TemplateId == Traveller || Array.Exists(["traveller", "traveler", "caravan", "nomad", "wanderer"],
                word => name.Contains(word, StringComparison.OrdinalIgnoreCase));
        }
        return travels || data.FactionId(cold.Faction) == Drifters;
    }

    bool Tell(World world, int faction, Heard heard, int npc, int by, bool free = true)
    {
        var table = world.Characters;
        if (world.SystemOf<PopulationSystem>() is not { Data: var data }) return false;
        if (data.Relations.IsHostile(table.Cold(npc)!.Faction, faction)) return false;
        var from = OnMap(table.Next[npc].Position);
        if (Pick(world, faction, from, heard.Count, town => !heard.Areas.ContainsKey(town.Seed)) is not { } town) return false;
        var area = Area(town.Seed, faction, town.Mouth);
        string name = TownPlaces.NameOf(town.Seed), called = TownPlaces.IsPlaced(town.Seed) ? $" {name}, they call it." : "";
        string line = $"There is a whole town under the rock, {Heading(area - from)} of here.{called}{TownCharacter.Hint(town.Seed)}";
        if (!Say(world, table.IdOf(npc), table.IdOf(by), line, free)) return false;
        heard.Areas[town.Seed] = area;
        heard.Count++;
        heard.Next = world.GameHours + settings.Rumours * 24 * (0.75 + Dice(faction, heard.Count).NextDouble() * 0.5);
        DigWork.Notice(world, faction, $"Rumour of {(called == "" ? "an underground town" : name)}. The area is marked on the map");
        return true;
    }

    /// A guide's word: the rough area without a new rumour.
    internal void Mark(World world, int faction, int seed)
    {
        if (world.SystemOf<DigWork>()?.Towns(world).FirstOrDefault(t => t.Cave.Seed == seed).Cave is { } cave) Of(faction).Areas.TryAdd(seed, Area(seed, faction, cave.Mouth));
    }

    /// One of the closest towns the faction has not found and nothing of a player stands over.
    internal static (int Seed, Vector2 Mouth)? Pick(World world, int faction, Vector2 from, int draw, Func<(int Seed, Vector2 Mouth), bool> wanted)
    {
        if (world.SystemOf<DigWork>() is not { } work) return null;
        var near = work.Towns(world).Where(t => !t.Cave.Known.ContainsKey(faction) && wanted((t.Cave.Seed, t.Cave.Mouth)) && (t.Open || !work.IsBlocked(world, t.Cave)))
            .OrderBy(t => Vector2.DistanceSquared(t.Cave.Mouth, from)).ThenBy(t => t.Cave.Seed).Take(3).ToArray();
        if (near.Length == 0) return null;
        // The closest one half of the time.
        int pick = Dice(faction, draw * 13 + 7).Next(near.Length + 1);
        var cave = near[Math.Max(0, pick - 1)].Cave;
        return (cave.Seed, cave.Mouth);
    }

    /// Never the mouth, and each faction hears its own version.
    internal static Vector2 Area(int seed, int faction, Vector2 mouth)
    {
        var r = Dice(faction, seed);
        var (sin, cos) = MathF.SinCos(r.NextSingle() * MathF.Tau);
        return mouth + new Vector2(cos, sin) * (Near + (Far - Near) * r.NextSingle());
    }

    internal static string Heading(Vector2 way)
    {
        // The map has north toward smaller z.
        int octant = (int)MathF.Round(MathF.Atan2(way.X, -way.Y) / (MathF.PI / 4));
        return new[] { "north", "northeast", "east", "southeast", "south", "southwest", "west", "northwest" }[(octant + 8) % 8];
    }

    /// free: not while they talk to somebody. The answer to a question comes with that window still open.
    internal static bool Say(World world, CharacterId who, CharacterId to, string line, bool free = true) =>
        world.SystemOf<DialogueSystem>() is not { } dialogue
        || dialogue.Say(world, who, line, new SpeechOptions { Facing = to, Logged = true, OnlyWhenFree = free, Seconds = 7 });

    static Vector2 OnMap(Vector3 p) => new(p.X, p.Z);

    /// A town that was found, or is gone, needs no rumour any more.
    public object Publish(World world)
    {
        if (_mapped >= 0 && world.Tick >= _mapped && world.Tick < _mapped + 15) return _map;
        _mapped = world.Tick;
        var towns = (world.SystemOf<DigWork>()?.Towns(world) ?? []).ToDictionary(t => t.Cave.Seed, t => t.Cave);
        var fresh = _heard.SelectMany(h => h.Value.Areas.Where(a => towns.TryGetValue(a.Key, out var cave) && !cave.Known.ContainsKey(h.Key))
            .Select(a => new Rumour(h.Key, TownPlaces.NameOf(a.Key), a.Value))).ToArray();
        if (!fresh.SequenceEqual(_map.Rumours)) _map = new(fresh);
        return _map;
    }

    public void Hash(ref StateHasher h)
    {
        h.Add(_heard.Count);
        foreach (var (faction, heard) in _heard)
        {
            h.Add(faction); h.Add(heard.Next); h.Add(heard.Count);
            foreach (var (seed, at) in heard.Areas) { h.Add(seed); h.Add(at.X); h.Add(at.Y); }
        }
    }

    internal void Renumber(Func<int, int> now) => FactionNumbers.Renumber(_heard, now);

    public Kept Kept { get; } = new("rumours");

    public void Write(Stream s) => Kept.Write(s, Save);
    public void Read(Stream s) => Kept.Read(s, Load);

    void Save(Stream s)
    {
        using var w = new BinaryWriter(s, System.Text.Encoding.UTF8, leaveOpen: true);
        w.Write(Format);
        w.Write(_heard.Count);
        foreach (var (faction, heard) in _heard)
        {
            w.Write(faction); w.Write(heard.Next); w.Write(heard.Count); w.Write(heard.Areas.Count);
            foreach (var (seed, at) in heard.Areas) { w.Write(seed); w.Write(at.X); w.Write(at.Y); }
        }
    }

    void Load(Stream s)
    {
        using var r = new BinaryReader(s, System.Text.Encoding.UTF8, leaveOpen: true);
        if (r.ReadInt32() is not (>= 1 and <= Format)) throw new InvalidDataException("Unknown rumour save format.");
        for (int n = r.ReadInt32(); n > 0; n--)
        {
            var heard = Of(r.ReadInt32());
            (heard.Next, heard.Count) = (r.ReadDouble(), r.ReadInt32());
            for (int k = r.ReadInt32(); k > 0; k--) heard.Areas.Add(r.ReadInt32(), new(r.ReadSingle(), r.ReadSingle()));
        }
    }

    internal static readonly ICommandCodec<AskRumour> AskCodec = Net.CodecOf<AskRumour>((w, c) => { Net.Character(w, c.Npc); Net.Character(w, c.By); },
        (r, tick) => new(Net.Character(r), Net.Character(r)) { Tick = tick });

    internal static readonly ISnapshotExtraCodec<RumourMap> MapCodec = Net.ExtraOf<RumourMap>((w, map) =>
    {
        w.Write((byte)1); // version
        w.Write((ushort)map.Rumours.Length);
        foreach (var o in map.Rumours) { w.Write(o.Faction); w.Write(o.Name); w.Write(o.At.X); w.Write(o.At.Y); }
    }, r =>
    {
        if (r.ReadByte() != 1) throw new InvalidDataException("Unknown rumour format");
        var all = new Rumour[r.ReadUInt16()];
        for (int i = 0; i < all.Length; i++) all[i] = new(r.ReadInt32(), r.ReadString(), new(r.ReadSingle(), r.ReadSingle()));
        return new(all);
    });
}

public sealed partial class DigWork
{
    /// Every inhabited town, and whether it is in the world already.
    internal IEnumerable<(Cave Cave, bool Open)> Towns(World world) => Settled(world).Where(c => c.IsTown).Select(c => (c, Array.IndexOf(Caves, c) >= 0));
}

/// The rough areas on the map, and the question in the conversation window.
sealed class RumourUi(DigSettings settings) : IUiExtension
{
    static readonly Vector4 Pale = new(0.95f, 0.85f, 0.45f, 0.75f);

    public string Id => "excavation-rumours";

    public void Register(UiRegistration registration)
    {
        registration.AddMapMarkers(m => Markers(m.Snapshot));
        registration.AddDialogueReplies(Replies);
    }

    static IEnumerable<UiMapMarker> Markers(WorldSnapshot snapshot)
    {
        foreach (var rumour in snapshot.Extra<RumourMap>()?.Rumours ?? [])
            if (rumour.Faction == snapshot.Viewer.Faction)
                yield return new(rumour.At, "SmallPlace", Pale, $"{rumour.Name}?", Words.Of($"Rumour\n{rumour.Name}\nSomewhere within 300 m of here"), 0, 1.3f);
    }

    IEnumerable<UiDialogueReply> Replies(UiDialogueContext talk)
    {
        if (!settings.AskRumours) yield break;
        if (!talk.Conversation.PlayerStarted || talk.Npc is null || talk.Player is not { } player) yield break;
        var npc = talk.Conversation.Npc;
        if (talk.Snapshot.Extra<GuideOffers>()?.Offers.Any(o => o.Npc == npc) == true) yield break; // a guide has replies of his own
        if (TownRules.Now.Speaks(talk.Snapshot, npc)) yield break; // so has the leader of a town
        yield return new("Heard of any towns under the ground?", () =>
        {
            talk.Enqueue(new AskRumour(npc, player.Id) { Tick = talk.Tick });
            talk.Leave();
        });
    }
}
