using System.Numerics;
using HarmonyLib;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Network;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;
using Meitou.Simulation.Replication;

namespace Excavation;

/// Gives the base that dig belongs to. The other clan has to accept, except when an admin gives a base that isn't theirs.
public sealed record GiveBase(string Dig, int To, bool Admin = false) : SimCommand, IPausedCommand;

public enum BaseAnswer : byte { Accept, Decline, Withdraw }

public sealed record AnswerBase(int Offer, BaseAnswer Answer) : SimCommand, IPausedCommand;

/// Digs, From and To name what is given and who the two clans are; Scope tells whether the base is still the one that was offered.
sealed record BaseOffer(int Id, string Dig, int From, int To, int Digs, int Buildings, long Until, ulong Scope);

/// Clans: who can be given a base.
sealed record BaseOffers(BaseOffer[] Offers, int[] Clans);

sealed class BaseOffersSource : ISnapshotSource
{
    BaseOffers _last = new([], []);

    public object? Publish(World world)
    {
        if (world.SystemOf<DigWork>() is not { } work) return null;
        int[] clans = [.. world.Players.Factions.Where(f => DigWork.CanReceive(world, f)).Select(f => f.Index)];
        if (!ReferenceEquals(_last.Offers, work.Offers) || !_last.Clans.AsSpan().SequenceEqual(clans)) _last = new(work.Offers, clans);
        return _last;
    }
}

/// Digs that change hands: a clan gives its base to another, an admin puts right whose it is, or the game itself gives away the outpost inside.
static class Handover
{
    internal const float LifeSeconds = 300; // as long as the game's own offers of property

    /// Nobody can claim to be an admin: without this the orders of admins are refused.
    static bool _guarded;

    internal static void Install(ModContext c)
    {
        c.RegisterCommand("give-base", GiveCodec, (world, order) => Valid(order) && DigWork.Seat(world, order) is not null);
        c.RegisterCommand("answer-base", AnswerCodec, (world, order) => Enum.IsDefined(order.Answer) && DigWork.Seat(world, order) is not null);
        c.RegisterSnapshotExtra("base-offers", OffersCodec);
        c.AddSystem("base-offers", _ => new BaseOffersSource(), SystemAnchor.AfterPart(StandardParts.Combat));
        _guarded = Hooks.Part(c, "CommandGate.Admit", () => Hooks.Patch(c, typeof(CommandGate), nameof(CommandGate.Admit), prefix: new(typeof(Handover), nameof(OnlyAdmins)),
            parameters: [typeof(World), typeof(SimCommand), typeof(bool), typeof(SimCommand).MakeByRefType()]));
        Hooks.Part(c, "PropertyTransfers.Give", () => Hooks.Patch(c, typeof(PropertyTransfers), nameof(PropertyTransfers.Give), postfix: new(typeof(Handover), nameof(OutpostGiven))));
        Hooks.Part(c, "PropertyTransfers.TransferAll", () => Hooks.Patch(c, typeof(PropertyTransfers), nameof(PropertyTransfers.TransferAll), postfix: new(typeof(Handover), nameof(ClanJoined))));
    }

    internal static bool Valid(GiveBase order) => Net.ValidId(order.Dig) && order.To >= 0 && (!order.Admin || order.Seat == 0 || _guarded);

    static void OnlyAdmins(ref SimCommand command, bool admin)
    {
        if (!admin && command is GiveBase { Admin: true } forged) command = forged with { Admin = false };
    }

    static void OutpostGiven(World world, PropertyScope scope, int to)
    {
        if (scope.Property.IsOutpost && scope.Owner != to) world.SystemOf<DigWork>()?.Follow(world, scope.Owner, to, [.. scope.Sites]);
    }

    static void ClanJoined(World world, int from, int to)
    {
        if (from != to && from >= 0 && to >= 0) world.SystemOf<DigWork>()?.HandAll(world, from, to);
    }

    internal static readonly ICommandCodec<GiveBase> GiveCodec = Net.CodecOf<GiveBase>((w, c) =>
    {
        w.Write(c.Dig); w.Write(c.To); w.Write(c.Admin);
    }, (r, tick) => new(Net.OptionalId(r) ?? throw new InvalidDataException("Missing excavation id"), r.ReadInt32(), r.ReadBoolean()) { Tick = tick });

    internal static readonly ICommandCodec<AnswerBase> AnswerCodec = Net.CodecOf<AnswerBase>((w, c) =>
    {
        w.Write(c.Offer); w.Write((byte)c.Answer);
    }, (r, tick) => new(r.ReadInt32(), (BaseAnswer)r.ReadByte()) { Tick = tick });

    internal static readonly ISnapshotExtraCodec<BaseOffers> OffersCodec = Net.ExtraOf<BaseOffers>((w, all) =>
    {
        w.Write((ushort)all.Offers.Length);
        foreach (var o in all.Offers) { w.Write(o.Id); w.Write(o.Dig); w.Write(o.From); w.Write(o.To); w.Write(o.Digs); w.Write(o.Buildings); w.Write(o.Until); w.Write(o.Scope); }
        w.Write((ushort)all.Clans.Length);
        foreach (int clan in all.Clans) w.Write(clan);
    }, r =>
    {
        var offers = new BaseOffer[r.ReadUInt16()];
        for (int i = 0; i < offers.Length; i++) offers[i] = new(r.ReadInt32(), r.ReadString(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt64(), r.ReadUInt64());
        var clans = new int[r.ReadUInt16()];
        for (int i = 0; i < clans.Length; i++) clans[i] = r.ReadInt32();
        return new(offers, clans);
    });

    internal static string Contents(int digs, int buildings) => (digs == 1 ? "1 dig" : $"{digs} digs") + (buildings == 0 ? "" : buildings == 1 ? " and 1 building" : $" and {buildings} buildings");
}

public sealed partial class DigWork
{
    /// Everything of one owner that is joined: digs, the caves they open into, and what stands in them (Sites with their furniture, Buildings without).
    sealed record Base(int Owner, Dig[] Digs, Cave[] Caves, BuildSite[] Sites, int Buildings)
    {
        internal string Contents => Handover.Contents(Digs.Length, Buildings);

        internal ulong Scope
        {
            get
            {
                ulong h = Rng.Mix((ulong)(uint)Owner);
                foreach (string id in Digs.Select(d => d.Id).Concat(Caves.Select(c => c.Id)).Concat(Sites.Select(s => s.Id)).Order(StringComparer.Ordinal)) h = Rng.Mix(h ^ Rng.StableHash(id));
                return h;
            }
        }
    }

    int _lastOffer;

    /// Not saved, as the game's own offers of property aren't.
    internal BaseOffer[] Offers { get; private set; } = [];

    /// Not the empty place of the host on a dedicated server.
    internal static bool CanReceive(World world, PlayerFaction clan) => clan is { Exists: true, Dissolved: false }
        && (world.Settings.Server is null || clan != world.Players.Seat(0)?.Faction || world.Players.Seats.Any(s => s.Id > 0 && s.Faction == clan));

    Base BaseOf(World world, Dig first)
    {
        int owner = first.Owner;
        var digs = new HashSet<Dig> { first };
        var caves = new HashSet<Cave>();
        var rest = _digs.Where(d => d != first && d.Owner == owner).ToList();
        var restCaves = owner < 0 ? [] : Caves.Where(c => c.Owner == owner && !c.IsTown).ToList();
        var open = new Queue<object>([first]);
        while (open.TryDequeue(out var next))
        {
            for (int i = rest.Count - 1; i >= 0; i--)
            {
                var d = rest[i];
                if (!(next is Dig dug ? Joined(dug, d) : Meets(d.Plan, (Cave)next))) continue;
                rest.RemoveAt(i);
                digs.Add(d);
                open.Enqueue(d);
            }
            if (next is Dig piece)
                foreach (var cave in restCaves.Where(c => Meets(piece.Plan, c)).ToArray())
                {
                    restCaves.Remove(cave);
                    caves.Add(cave);
                    open.Enqueue(cave);
                }
        }

        var reg = world.Buildings;
        var roots = owner < 0 ? [] : reg.All.Where(s => s.Owner == owner && Movable(s) && reg.TownRoot(s) == s
            && (digs.Any(d => d.Building == s.Id || Holds(d, s.Position)) || caves.Any(c => c.Holds(s.Position) || c.Across(s)))).ToHashSet();
        var sites = roots.Count == 0 ? [] : reg.All.Where(s => s.Owner == owner && Movable(s) && roots.Contains(reg.TownRoot(s))).ToArray();
        return new(owner, [.. _digs.Where(digs.Contains)], [.. Caves.Where(caves.Contains)], sites, roots.Count);
    }

    static bool Movable(BuildSite site) => site is { TownBuilt: false, LevelPlacement: null };

    static bool Joined(Dig a, Dig b) => a.Below?.Parent == b.Id || b.Below?.Parent == a.Id || a.Building is { } hall && hall == b.Building || Meets(a.Plan, b.Plan);

    /// Also the gate at the way in, which stands a little outside.
    static bool Holds(Dig dig, Vector3 at)
    {
        Vector2 p = new(at.X, at.Z);
        return dig.Covers(p, 60) && (dig.Downward ? at.Y < dig.Top + 30 : at.Y < dig.FloorAt(p) + 30) && at.Y > dig.FloorAt(p) - 30;
    }

    bool ApplyHandover(World world, PlayerSeat seat, SimCommand command) => command switch
    {
        GiveBase give when Handover.Valid(give) => Give(world, seat, give),
        AnswerBase answer => Answer(world, seat, answer),
        _ => false,
    };

    bool Give(World world, PlayerSeat seat, GiveBase order)
    {
        int faction = seat.Faction.Index;
        bool Refuse(string why)
        {
            Notice(world, faction, why);
            return false;
        }
        if (_digs.Find(d => d.Id == order.Dig) is not { } dig) return Refuse("That dig is gone");
        if (TownOf(dig.Planner) is not null) return Refuse("That room belongs to the people of the town");
        if (dig.Owner != faction && !order.Admin) return Refuse("You can only give away a base of your faction");
        if (world.Players.Of(order.To) is not { } to || !CanReceive(world, to) || to.Index == dig.Owner) return Refuse("There is no such faction to give it to");
        var all = BaseOf(world, dig);
        if (order.Admin)
        {
            Hand(world, all, to.Index);
            string line = $"An admin gave a base to {NameOf(world, to.Index)}: {all.Contents}";
            foreach (int who in new[] { faction, all.Owner, to.Index }.Distinct()) Notice(world, who, line);
            return true;
        }
        if (!world.Players.Seats.Any(s => s.Faction == to && ClanMembership.IsPlayed(world, s))) return Refuse("Nobody of that faction is here to answer");
        if (Invaded(all)) return Refuse("Seal the breach in the base before giving it away");
        long until = world.Tick + (long)(Handover.LifeSeconds / world.TickSeconds);
        // One at a time: a new offer takes the place of the last one.
        Offers = [.. Offers.Where(o => o.From != faction), new(++_lastOffer, dig.Id, faction, to.Index, all.Digs.Length, all.Buildings, until, all.Scope)];
        Notice(world, faction, $"Offered your base to {NameOf(world, to.Index)}: {all.Contents}");
        Notice(world, to.Index, $"{NameOf(world, faction)} offers you a base: {all.Contents}. Open digging mode to answer");
        return false;
    }

    bool Answer(World world, PlayerSeat seat, AnswerBase answer)
    {
        int faction = seat.Faction.Index;
        if (Offers.FirstOrDefault(o => o.Id == answer.Offer && faction == (answer.Answer == BaseAnswer.Withdraw ? o.From : o.To)) is not { } offer)
        {
            Notice(world, faction, "The offer is no longer open");
            return false;
        }
        Offers = [.. Offers.Where(o => o != offer)];
        void Tell(string line)
        {
            Notice(world, offer.From, line);
            Notice(world, offer.To, line);
        }
        switch (answer.Answer)
        {
            case BaseAnswer.Withdraw:
                Tell("The offer of the base was withdrawn");
                return false;
            case BaseAnswer.Decline:
                Tell("The offer of the base was declined");
                return false;
        }
        if (seat.Faction.Dissolved || _digs.Find(d => d.Id == offer.Dig && d.Owner == offer.From) is not { } dig || BaseOf(world, dig) is not { } all || all.Scope != offer.Scope || Invaded(all))
        {
            Tell("The offer of the base is void: the base changed since then");
            return false;
        }
        Hand(world, all, offer.To);
        Tell($"The base now belongs to {NameOf(world, offer.To)}: {all.Contents}");
        return true;
    }

    void ExpireOffers(World world)
    {
        if (Offers.Length == 0 || Offers.All(o => o.Until > world.Tick)) return;
        foreach (var offer in Offers.Where(o => o.Until <= world.Tick)) Notice(world, offer.From, "Your offer of the base ran out");
        Offers = [.. Offers.Where(o => o.Until > world.Tick)];
    }

    static string NameOf(World world, int faction) => world.SystemOf<PopulationSystem>()?.Data is { } data && world.Players.Of(faction) is { } clan ? ClanMembership.FactionLabel(data, clan) : "another faction";

    /// An enemy tunnel is open into it: the base can't change sides in the middle of a raid.
    bool Invaded(Base all) => _digs.Exists(d => d.Breakthrough is { Sealed: false } b && (all.Digs.Any(o => o.Id == b.Defense) || all.Caves.Any(c => c.Id == b.Defense)));

    void Hand(World world, Base all, int to)
    {
        SetOwner(world, all.Digs, all.Caves, to);
        foreach (var dig in all.Digs) dig.Ordered = false; // its new owner decides what is still dug
        if (all.Sites.Length == 0 || all.Owner < 0) return;

        // An outpost that lies in the base goes over as the game gives one, with its name; of any other only what stands in the base does.
        var given = all.Sites.ToHashSet();
        foreach (var town in all.Sites.Select(s => PropertyScope.RefOf(world, s.Id, all.Owner)).OfType<PropertyRef>().Where(p => p.IsOutpost).Distinct().ToArray())
            if (PropertyScope.Of(world, town, all.Owner) is { } scope && scope.Sites.TrueForAll(given.Contains)) PropertyTransfers.Give(world, scope, to);
        var left = all.Sites.Where(s => s.Owner == all.Owner).ToArray();
        if (left.Length == 0) return;
        var ids = left.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        PropertyTransfers.CloseWindows(world, all.Owner, ids);
        foreach (var site in left)
        {
            site.Owner = to;
            world.Fixtures.GiveFixtures(site.Id, to);
        }
        PropertyTransfers.ForgetHomes(world, ids);
        world.Buildings.Changed();
    }

    void SetOwner(World world, IReadOnlyCollection<Dig> digs, IReadOnlyCollection<Cave> caves, int to)
    {
        foreach (var dig in digs) dig.Owner = to;
        if (Offers.Any(o => digs.Any(d => d.Id == o.Dig))) Offers = [.. Offers.Where(o => !digs.Any(d => d.Id == o.Dig))];
        foreach (var cave in caves)
        {
            cave.Owner = to;
            if (cave.Colony is { } own) (own.Founder, own.Turn) = (to, 0);
            cave.Known.TryAdd(to, "?");
        }
        var ids = digs.Select(d => d.Id).Concat(caves.Select(c => c.Id)).ToHashSet(StringComparer.Ordinal);
        foreach (var dig in _digs) dig.Defend(ids, to);
        world.SystemOf<Ore>()?.Show(digs, caves, to);
        _wallMarksDirty = _activityChanged = _readDigs = true;
    }

    /// The game gave an outpost away: the bases it stood in go along once nothing else of the old owner stands in them.
    internal void Follow(World world, int from, int to, BuildSite[] given)
    {
        var looked = new HashSet<Dig>();
        foreach (var dig in _digs.Where(d => d.Owner == from).ToArray())
        {
            if (looked.Contains(dig) || !given.Any(s => dig.Building == s.Id || Holds(dig, s.Position))) continue;
            var all = BaseOf(world, dig);
            looked.UnionWith(all.Digs);
            if (all.Buildings > 0) continue;
            SetOwner(world, all.Digs, all.Caves, to);
            foreach (var piece in all.Digs) piece.Ordered = false;
            string line = $"The digs around it now belong to {NameOf(world, to)}: {all.Contents}";
            Notice(world, from, line);
            Notice(world, to, line);
        }
    }

    /// A player who joined a clan brings the digs too.
    internal void HandAll(World world, int from, int to) =>
        SetOwner(world, [.. _digs.Where(d => d.Owner == from)], [.. Caves.Where(c => c.Owner == from)], to);
}

public sealed partial class Dig
{
    /// The base it broke into has a new owner.
    internal void Defend(HashSet<string> given, int owner)
    {
        if (Breakthrough is { } b && given.Contains(b.Defense)) Breakthrough = b with { Defender = owner };
    }
}
