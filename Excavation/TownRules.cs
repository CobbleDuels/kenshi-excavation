using System.Numerics;
using Meitou.Simulation;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Population;

namespace Excavation;

/// How the towns under the ground live. Alone they are neighbours with shops and guards whose people dig new rooms and move into them. A second mod,
/// Excavation Towns, takes the place of this: how towns feed themselves, learn and are ruled. Without it, what the save knows of that is kept as it is.
class TownRules
{
    /// Those of the second mod, set once, before any world starts. Null without it.
    internal static TownRules? Active;
    static readonly TownRules Own = new();
    internal static TownRules Now => Active ?? Own;

    /// What the save had, on the way in (Cave.TownData), and what goes back into it. Null where there is nothing.
    internal virtual void Load(Cave cave) { }
    internal virtual byte[]? Save(Cave cave) => cave.TownData;
    internal virtual void Hash(Cave cave, ref StateHasher h) { }
    internal virtual void Clear(Cave cave) { }
    internal virtual void Renumber(Cave cave, int factions, Func<int, int> now)
    {
        if (cave.TownData is { } data) cave.TownData = KeptTowns.Renumber(data, factions, now);
    }

    /// A clan has a town of its own there: nobody else moves in, and the cave is not anybody's to claim.
    internal virtual bool Rules(Cave cave) => KeptTowns.Ruled(cave.TownData);
    internal virtual string? NameOf(Cave cave) => null;
    internal virtual void HandTo(Cave cave, int clan) { }

    /// Each tick, for every cave: the towns of clans, and who comes to attack or protect one.
    internal virtual void Live(World world, Cave cave, PopulationSystem population, DigWork digs, string mod, Action<int, string> notice, ref (int Faction, Vector3 At)[]? players) { }

    /// Those who dig the rooms.
    internal virtual RoomWork WorkFor(DigWork digs) => new(digs);

    /// On the turn of an underground town with somebody near, before its people are looked after: who else has a post there. False: the town is no more.
    internal virtual bool Grow(TownLife.Turn turn, List<TownLife.Post> posts)
    {
        var (_, cave, town, _, digs, _, _, _, _, _, _) = turn;
        if (cave.TownPosts.Count > 0) digs.Rooms.Expand(turn);
        posts.AddRange(RoomWork.Posts(town, [.. digs.RoomsOf(cave)]));
        return true;
    }

    /// Whether somebody may move in now, and of what race.
    internal virtual bool MayArrive(TownLife.Turn turn, TownLife.Post post) => true;
    internal virtual string? RaceOf(TownLife.Turn turn, TownLife.Post post) => null;
    internal virtual void Arrived(TownLife.Turn turn, TownLife.Post post)
    {
        if (post.Role == TownLife.Role.Digger) RoomWork.Arrive(turn.Cave);
    }

    /// Those of a post, where they are. True: they were told what to do.
    internal virtual bool Keep(TownLife.Turn turn, TownLife.Post post, Group group, Platoon platoon)
    {
        if (post.Role != TownLife.Role.Digger) return false;
        turn.Digs.Rooms.KeepRoom(turn.World, turn.Cave, turn.Town, group, platoon, turn.Digs.RoomsOf(turn.Cave).ElementAt(post.Lot));
        return true;
    }

    /// Where somebody of the town works at this hour, or null.
    internal virtual Vector2? Workplace(World world, DigWork digs, Cave cave, TownPlan town, CharacterId id, CharacterCold cold, Vector3 at) => null;
    /// Those who came to trade did not get home.
    internal virtual void Robbed(Cave cave) { }

    /// Whether somebody has replies of their own, as the leader of a town.
    internal virtual bool Speaks(WorldSnapshot snapshot, CharacterId npc) => false;

    /// The digs of the towns themselves.
    internal virtual void Dig(World world, DigWork digs, Dictionary<CharacterId, DigSound.Worker> workers)
    {
        digs.Rooms.WorkTowns(world, workers);
        digs.Rooms.LookForRoom(world);
    }
}
