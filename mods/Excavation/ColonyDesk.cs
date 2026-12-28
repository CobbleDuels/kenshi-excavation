using Meitou.Data.Gameplay.Bodies;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Network;
using Meitou.Simulation.Population;

namespace Excavation;

/// Somebody of a town of players, as the window shows them. Best: the three vocations they are best at. Price: what one who asks for a place wants, or -1 for those who live there.
readonly record struct Resident(int Number, string Name, string Race, Job Job, bool Chosen, int Level, Vocation Gift, Vocation Second, (Vocation Of, int Level)[] Best, bool Bed, bool Pickaxe, int Price, int Hours, Phase Phase, string Parents)
{
    internal bool Same(Resident o) => (Number, Name, Race, Job, Chosen, Level, Gift, Second, Bed, Pickaxe, Price, Hours, Phase, Parents) == (o.Number, o.Name, o.Race, o.Job, o.Chosen, o.Level, o.Gift, o.Second, o.Bed, o.Pickaxe, o.Price, o.Hours, o.Phase, o.Parents)
        && Best.AsSpan().SequenceEqual(o.Best);
}
/// By: somebody of the clan who is there, or none.
sealed record ColonyTold(string Cave, int Clan, CharacterId By, int Beds, Council Town, Resident[] People, FrameLack Frame, int FrameDone);
/// Where a clan has somebody in a cave without a town, and why they cannot found one.
readonly record struct FoundSite(int Clan, CharacterId By, string Cave, FoundLack Lack);
sealed record Colonies(ColonyTold[] All, FoundSite[] Sites);

/// Carries the orders of players to their towns and tells them how those are doing.
sealed class ColonyDesk(string mod, DigSettings settings) : ISnapshotSource
{
    internal const int Pickaxes = 5, Weapons = 6; // given and taken like goods, but each is a piece of its own
    const int Every = 20; // ticks
    Colonies _published = new([], []);
    long _told = -1;

    internal static void Install(ModContext c, DigSettings settings)
    {
        c.AddSystem("own-towns", _ => new ColonyDesk(c.Id, settings), SystemAnchor.AfterPart(StandardParts.Combat));
        c.RegisterCommand("run-town", Codec, (world, order) => DigWork.Seat(world, order) is { } seat && DigWork.MayOrder(world, seat, order.By));
        c.RegisterSnapshotExtra("own-towns", ToldCodec);
    }

    public void Inputs(World world, IReadOnlyList<SimCommand> commands)
    {
        foreach (var command in commands)
            if (command is RunTown order && settings.TownGrowth && DigWork.Seat(world, order) is { } seat && DigWork.MayOrder(world, seat, order.By) && world.SystemOf<DigWork>() is { } digs)
            {
                TownLife.Order(world, digs, mod, seat.Faction, order);
                _told = -1; // the window shows it at once
            }
    }

    public object Publish(World world)
    {
        if (_told >= 0 && world.Tick >= _told && world.Tick < _told + Every) return _published;
        _told = world.Tick;
        if (!settings.TownGrowth || world.SystemOf<DigWork>() is not { } digs || world.SystemOf<PopulationSystem>() is not { Data: var data }) return _published.All.Length + _published.Sites.Length == 0 ? _published : _published = new([], []);
        var (at, sites) = (new Dictionary<(int, string), CharacterId>(), new SortedDictionary<int, FoundSite>());
        var table = world.Characters;
        for (int s = 0; s < table.HighWater; s++)
        {
            if (!table.Next[s].Alive || table.Cold(s) is not { IsPlayer: true, Medical: not { Incapacitated: true } } cold || cold.Inventory is not { } bag || !TownLife.Obeys(world, cold)) continue;
            var spot = table.Next[s].Position;
            foreach (var cave in digs.Caves)
                if (cave.Colony is { } own && own.Founder == cold.Faction && !at.ContainsKey((cold.Faction, cave.Id)) && TownLife.IsIn(cave, spot)) at[(cold.Faction, cave.Id)] = table.IdOf(s);
            // Whoever carries what it takes speaks for the clan.
            if ((!sites.TryGetValue(cold.Faction, out var known) || known.Lack == FoundLack.Goods) && TownLife.Place(world, digs, cold.Faction, spot, bag.All()) is { Lack: not FoundLack.Town } place)
                sites[cold.Faction] = new(cold.Faction, table.IdOf(s), place.Cave.Id, place.Lack);
        }
        var all = digs.Caves.Where(c => c.Colony is not null).Select(c => new ColonyTold(c.Id, c.Colony!.Founder, at.GetValueOrDefault((c.Colony.Founder, c.Id), CharacterId.None), c.Colony.Beds,
            TownCouncil.Describe(world, c, digs, data, CharacterId.None), People(world, c, data), Peoples.Lack(c), c.Growth.FrameLeft <= 0 ? 0 : (int)(100 - 100 * c.Growth.FrameLeft / Peoples.FrameHours))).ToArray();
        FoundSite[] places = [.. sites.Values];
        if (all.Length == _published.All.Length && places.AsSpan().SequenceEqual(_published.Sites) && all.Zip(_published.All).All(p => Same(p.First, p.Second))) return _published;
        return _published = new(all, places);
    }

    Resident[] People(World world, Cave cave, PopulationData data)
    {
        int beds = cave.Colony!.Beds;
        return [.. cave.Colony.Visitors.Select(v => Tell(v.Key, v.Value.Who, v.Value)), .. cave.Growth.Folk.Select(f => Tell(f.Key, f.Value, null))];

        Resident Tell(int number, Townsman o, Visitor? asks) => new(number, o.Name, data.Db.Find(o.Race)?.Name ?? "?", o.Job, o.Chosen, (int)o.Of(Townsfolk.Needs(o.Job)), o.Gift, o.Second,
            [.. o.Skill.Select((s, i) => (Of: (Vocation)(i + 1), Level: (int)o.Of((Vocation)(i + 1)))).OrderByDescending(s => s.Level).Take(3)], asks is null && beds-- > 0, TownLife.HasPickaxe(world, cave, mod, number),
            asks?.Price ?? -1, asks is null ? 0 : (int)Math.Max(0, Math.Ceiling(asks.Until - world.GameHours)), Families.PhaseOf(o),
            o.Mother == 0 ? "" : $"{NameIn(o.Father)}, {NameIn(o.Mother)}");

        string NameIn(int number) => cave.Growth.Folk.TryGetValue(number, out var parent) ? parent.Name : "?";
    }

    static bool Same(ColonyTold a, ColonyTold b) => (a.Cave, a.Clan, a.By, a.Beds, a.Frame, a.FrameDone) == (b.Cave, b.Clan, b.By, b.Beds, b.Frame, b.FrameDone) && TownCouncil.Same(a.Town, b.Town)
        && a.People.Length == b.People.Length && a.People.Zip(b.People).All(p => p.First.Same(p.Second));

    #region Codecs

    internal static bool Valid(RunTown o) => Enum.IsDefined(o.What) && o.Cave.Length <= 64 && o.Room.Length <= 10 && o.What switch
    {
        ColonyDo.Work => o.B is > 0 and <= (int)Job.Technician,
        ColonyDo.Research => o.A is >= 0 and < TownStudies.Count,
        ColonyDo.Use => Enum.IsDefined((RoomUse)o.A),
        ColonyDo.Post => Enum.IsDefined((GuardPost)o.A),
        ColonyDo.Give or ColonyDo.Take => o.A is >= 0 and <= Weapons && o.B is > 0 and <= 1000,
        _ => true,
    };

    internal static readonly ICommandCodec<RunTown> Codec = Net.CodecOf<RunTown>((w, c) => { w.Write(c.Cave); Net.Character(w, c.By); w.Write((byte)c.What); w.Write(c.A); w.Write(c.B); w.Write(c.Room); },
        (r, tick) => new RunTown(r.ReadString(), Net.Character(r), (ColonyDo)r.ReadByte(), r.ReadInt32(), r.ReadInt32(), r.ReadString()) { Tick = tick } is var order && Valid(order) ? order
            : throw new InvalidDataException("Invalid order to a town"));

    internal static readonly ISnapshotExtraCodec<Colonies> ToldCodec = Net.ExtraOf<Colonies>((w, all) =>
    {
        w.Write((byte)1); // version
        w.Write((byte)all.All.Length);
        foreach (var c in all.All)
        {
            w.Write(c.Cave); w.Write(c.Clan); Net.Character(w, c.By); w.Write((ushort)c.Beds); w.Write((byte)c.Frame); w.Write((byte)c.FrameDone);
            TownCouncil.Write(w, c.Town);
            w.Write((byte)c.People.Length);
            foreach (var p in c.People)
            {
                w.Write(p.Number); w.Write(p.Name); w.Write(p.Race); w.Write((byte)p.Job); w.Write(p.Chosen); w.Write((byte)p.Level); w.Write((byte)p.Gift); w.Write((byte)p.Second);
                foreach (var (of, level) in p.Best) { w.Write((byte)of); w.Write((byte)level); }
                w.Write(p.Bed); w.Write(p.Pickaxe); w.Write(p.Price); w.Write((ushort)p.Hours); w.Write((byte)p.Phase); w.Write(p.Parents);
            }
        }
        w.Write((ushort)all.Sites.Length);
        foreach (var s in all.Sites) { w.Write(s.Clan); Net.Character(w, s.By); w.Write(s.Cave); w.Write((byte)s.Lack); }
    }, r =>
    {
        if (r.ReadByte() != 1) throw new InvalidDataException("Unknown format of the towns of players");
        var all = new ColonyTold[r.ReadByte()];
        for (int i = 0; i < all.Length; i++)
        {
            var (cave, clan, by, beds, frame, done, town) = (r.ReadString(), r.ReadInt32(), Net.Character(r), r.ReadUInt16(), (FrameLack)r.ReadByte(), r.ReadByte(), TownCouncil.Read(r));
            var people = new Resident[r.ReadByte()];
            for (int k = 0; k < people.Length; k++)
                people[k] = new(r.ReadInt32(), r.ReadString(), r.ReadString(), (Job)r.ReadByte(), r.ReadBoolean(), r.ReadByte(), (Vocation)r.ReadByte(), (Vocation)r.ReadByte(),
                    [((Vocation)r.ReadByte(), r.ReadByte()), ((Vocation)r.ReadByte(), r.ReadByte()), ((Vocation)r.ReadByte(), r.ReadByte())], r.ReadBoolean(), r.ReadBoolean(), r.ReadInt32(), r.ReadUInt16(), (Phase)r.ReadByte(), r.ReadString());
            all[i] = new(cave, clan, by, beds, town, people, frame, done);
        }
        var sites = new FoundSite[r.ReadUInt16()];
        for (int i = 0; i < sites.Length; i++) sites[i] = new(r.ReadInt32(), Net.Character(r), r.ReadString(), (FoundLack)r.ReadByte());
        return new(all, sites);
    });

    #endregion
}
