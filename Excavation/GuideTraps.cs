using System.Numerics;
using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation;
using Meitou.Simulation.Crime;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;

namespace Excavation;

/// Some guides never saw a town. They lead to a cave nearby and let others do the rest, or cut the purse themselves.
/// Everything in it is part of the world: the cave and who lives there were there before, and a gang comes on foot from out of sight.
/// The pay is in his pocket: whoever brings him down has it back.
sealed partial class TownGuides
{
    const float ClosestTrap = 900, FarthestTrap = 14000;
    const double Urge = 0.2, Patient = 3, Hunt = 5;
    const int Bounty = 400;
    /// How often those he works for would rather have him too.
    const double Betrayed = 0.5;

    enum Trick : byte { None, Lair, Beasts, Gang, Purse }

    static string GangTag(int faction) => $"town-guide/{faction}/gang";

    /// Where he takes them: the town, or the cave of a liar.
    static Cave? Goal(World world, Guide guide) => world.SystemOf<DigWork>() is not { } work ? null
        : guide.Trap == 0 ? work.Towns(world).FirstOrDefault(t => t.Cave.Seed == guide.Town).Cave
        : Array.Find(work.Caves, c => c.Seed == guide.Trap && c.Owner < 0);

    /// A cave close by that nobody of the faction knows. Null when there is none: then he is honest.
    (int Seed, Trick Trick)? PickTrap(World world, PopulationData data, DigWork work, int faction, int count, Vector2 from)
    {
        var dice = Dice(faction, count * 101 + 11);
        if (dice.NextDouble() * 100 >= settings.Liars) return null;
        var near = work.Caves.Where(c => c.Kind != CaveKind.Town && c.Accessible && c.Populated && c.Owner < 0 && !c.Known.ContainsKey(faction)
                && world.SystemOf<TakenCaves>()?.IsTaken(world, c) != true
                && Vector2.Distance(c.Mouth, from) is > ClosestTrap and < FarthestTrap && !_turns.Values.Any(t => t.Guide?.Trap == c.Seed))
            .Select(c => (c.Seed, c.Mouth, Trick: TrickOf(world, data, c, faction, dice.Next(2) == 0))).Where(c => c.Trick != Trick.None)
            .OrderBy(c => Vector2.DistanceSquared(c.Mouth, from)).ThenBy(c => c.Seed).Take(4).ToArray();
        if (near.Length == 0) return null;
        var pick = near[dice.Next(near.Length)];
        return (pick.Seed, pick.Trick);
    }

    /// Who lives there decides. Peaceful people are no trap.
    Trick TrickOf(World world, PopulationData data, Cave cave, int faction, bool gang)
    {
        if (cave.Groups.Count == 0) return gang && data.FactionIndex(Residents.DustFaction) is >= 0 and var dust && !data.Relations.IsTacticalAlly(dust, faction) ? Trick.Gang : Trick.Purse;
        if (cave.Animal) return Trick.Beasts;
        return cave.Groups.Any(g => g.Behavior == Residents.AttackAll
            || world.Platoons.FindByTag(mod, g.Tag) is { } p && data.Relations.IsHostile(p.Faction, faction)) ? Trick.Lair : Trick.None;
    }

    /// At the mouth. Things may have changed since he chose the cave.
    void Arrive(World world, PopulationSystem population, int faction, Turn turn, Guide guide, (CharacterId Id, Vector3 At)[] clan, Cave cave)
    {
        guide.Stage = Stage.Luring;
        guide.Until = world.GameHours + Patient;
        guide.Speak = world.GameHours + Urge;
        if (guide.Trick != Trick.Purse) guide.Trick = TrickOf(world, population.Data, cave, faction, guide.Trick == Trick.Gang);
        if (guide.Trick == Trick.None) guide.Trick = Trick.Purse;
        if (guide.Trick != Trick.Gang) return;
        // They wait out of sight until their prey is inside.
        var dice = Dice(faction, turn.Count * 211 + 5);
        int id = CaveLife.PointOutside(world, cave.Mouth, cave.Forward, clan.Select(c => c.At).ToList(), dice) is { } spot
            ? population.SpawnPlatoon(world, population.Data.FactionIndex(Residents.DustFaction), Residents.DustBandits, 0, spot, 0, 120, maxMembers: 3 + dice.Next(3)) : -1;
        if (world.Platoons.Find(id) is not { } gang)
        {
            guide.Trick = Trick.Purse;
            return;
        }
        PopulationSystem.HoldPlatoon(world, id, mod, true);
        gang.ModTags[mod] = GangTag(faction);
        turn.GangUntil = world.GameHours + Patient + Hunt;
        turn.Hunting = false;
    }

    /// Far enough in that the way out is long.
    internal static bool IsDeep(Cave cave, Vector3 at) => cave.Holds(at)
        && Vector2.Distance(OnMap(at), cave.Mouth) > 0.35f * cave.Rooms.Max(r => Vector2.Distance(OnMap(r), cave.Mouth));

    /// Those who live there do not always wait for the plan: they come out to meet them, him included.
    static CharacterId? SpringsEarly(World world, Guide guide, (CharacterId Id, CharacterCold Cold, Vector3 At) body, (CharacterId Id, Vector3 At)[] clan, Cave cave)
    {
        if (guide.Trick is not (Trick.Lair or Trick.Beasts) || guide.Stage is not (Stage.Leading or Stage.Luring) || Vector2.Distance(OnMap(body.At), cave.Mouth) > Nearly
            || body.Cold is not { InSomething: Meitou.Simulation.Locks.HeldState.None, Medical: not { Incapacitated: true } } || !body.Cold.CarriedBy.IsNone) return null;
        foreach (var (id, at) in clan)
            if (Vector3.Distance(at, body.At) < Lost && (body.Cold.InCombat || world.Characters.Cold(id.Slot)?.InCombat == true)) return id;
        return null;
    }

    void Lure(World world, int faction, Turn turn, Guide guide, (CharacterId Id, CharacterCold Cold, Vector3 At) body, (CharacterId Id, Vector3 At)[] clan, Cave cave)
    {
        var inside = clan.Where(c => IsDeep(cave, c.At)).OrderBy(c => Vector3.DistanceSquared(c.At, body.At)).ToArray();
        if (inside.Length > 0 && guide.Trick != Trick.Purse)
        {
            Spring(world, faction, turn, guide, body, inside[0].Id, cave);
            return;
        }
        var near = clan.MinBy(c => Vector3.DistanceSquared(c.At, body.At));
        if (inside.Length > 0)
        {
            if (Vector3.Distance(inside[0].At, body.At) < Close) Spring(world, faction, turn, guide, body, inside[0].Id, cave);
            else Attend(world, body, inside[0].Id, Road);
            return;
        }
        Walk(world, body, Door(world, cave));
        if (world.GameHours >= guide.Speak && Vector3.Distance(near.At, body.At) < Apart
            && Rumours.Say(world, body.Id, near.Id, Urging[guide.Step % Urging.Length]))
        {
            guide.Step++;
            guide.Speak = world.GameHours + Urge * (1 + guide.Step);
        }
    }

    void Spring(World world, int faction, Turn turn, Guide guide, (CharacterId Id, CharacterCold Cold, Vector3 At) body, CharacterId prey, Cave cave)
    {
        string name = body.Cold.Name;
        var (line, news) = guide.Trick switch
        {
            Trick.Lair => ("They are all yours, boys! Not the face! Not MY face!", $"It is a trap! {name} led you to {(cave.Who == "" ? "a lair" : $"a lair of {cave.Who}")}"),
            Trick.Beasts => ("Eat them, not me! I am all bones! Goodbye!", $"It is a trap! {name} led you into a den{(cave.Who == "" ? "" : $" of {cave.Who}")}"),
            Trick.Gang => ("They are in! Get them! I will be... far away!", $"It is a trap! {name} called a gang, and they are coming in behind you"),
            _ => ("There is no town! Sorry! Do not chase me, I have a bad heart!", ""),
        };
        if (guide.Trick == Trick.Gang) (turn.Hunting, turn.GangUntil) = (true, world.GameHours + Hunt);
        if (guide.Trick == Trick.Purse)
        {
            string? loot = world.Characters.Cold(prey.Slot) is { } victim ? Thieves.Take(world, body.Cold, victim, Dice(faction, turn.Count * 307 + 9)) : null;
            news = $"It is a trap! {name} {(loot is null ? "only wanted the pay" : $"took {loot}")} and runs. Stop them to get it back";
        }
        // Nobody down there is his friend either.
        if (guide.Trick != Trick.Purse && Dice(faction, turn.Count * 409 + 13).NextDouble() < Betrayed && TurnOn(world, guide.Trick == Trick.Gang ? [GangTag(faction)] : cave.Groups.Select(g => g.Tag), body.Id, body.At))
            line = guide.Trick == Trick.Beasts ? "Eat them! Not me! THEM! Why are you looking at me?!" : "They are all yours, now where is my share? Wait. Why the clubs? We had a deal!";
        Rumours.Say(world, body.Id, prey, line, free: false);
        DigWork.Notice(world, faction, news);
        // A deed against the faction: hitting him for it is no crime, and there is a price on his head.
        if (world.SystemOf<CrimeSystem>() is { } crime)
        {
            crime.SetPending(world, body.Id.Slot, CrimeCode.Theft, faction, prey, 90);
            Thieves.PriceOn(world, crime, body.Id, body.Cold.Faction, Bounty);
        }
        Leave(world, faction, guide, arrived: true);
        Pace(world, body, Run);
        // The gang comes the other way, and he has seen what they do to people.
        Vector2? shun = guide.Trick == Trick.Gang && world.Platoons.FindByTag(mod, GangTag(faction)) is { } friends ? friends.Position : null;
        if (Away(world, cave.Mouth, -cave.Forward, shun) is { } away) world.GiveOrder(body.Id, TaskType.MoveCusOrdered, point: away);
    }

    /// The closest of them go for him, two at the most and never more than half: the others have work to do. What comes of it is up to them, and to his legs.
    internal bool TurnOn(World world, IEnumerable<string> groups, CharacterId him, Vector3 at)
    {
        var table = world.Characters;
        var angry = groups.Select(tag => world.Platoons.FindByTag(mod, tag)).OfType<Platoon>().Where(p => p.State == PlatoonState.Loaded)
            .SelectMany(p => world.Squads.Find(p.SquadId)?.Members ?? []).Where(id => table.TryResolveNext(id, out int slot) && CanFight(slot))
            .OrderBy(id => Vector3.DistanceSquared(table.Next[id.Slot].Position, at)).ThenBy(id => id.Slot).ToArray();
        angry = angry[..Math.Min(2, (angry.Length + 1) / 2)];
        foreach (var id in angry) world.GiveOrder(id, TaskType.FocusedMeleeAttack, him);
        return angry.Length > 0;

        // Those already on their way to a fight too: from Meitou 0.61 on, they count as fighting long before the first blow.
        bool CanFight(int slot) => table.Next[slot].Alive
            && table.Cold(slot) is { Fleeing: false, InSomething: HeldState.None or HeldState.Bed, DiedTick: < 0, Medical: not { Incapacitated: true } } cold && cold.CarriedBy.IsNone;
    }

    static void Pocket(World world, CharacterCold cold, int pay)
    {
        if (pay <= 0 || cold.Inventory is not { } pocket || world.SystemOf<PopulationSystem>() is not { Data.Items: { } items }) return;
        foreach (var coins in items.MoneyStacks(pay)) pocket.Add(coins);
    }

    /// Out of his pocket again, as much of it as is still there.
    static int Unpocket(World world, CharacterCold cold, int pay)
    {
        if (cold.Inventory is not { } pocket || world.SystemOf<PopulationSystem>() is not { Data.Items: { } items }) return 0;
        int found = 0;
        foreach (var coins in pocket.All().Where(i => i.ItemFunction == PlayerSystem.MoneyFunction).ToArray())
            for (int n = coins.Quantity; n > 0 && found < pay && pocket.RemoveOne(coins); n--) found += items.Info(coins.Record)?.Value ?? 0;
        Pocket(world, cold, found - pay); // his own change
        return Math.Min(found, pay);
    }

    static Vector3 Door(World world, Cave cave)
    {
        var door = cave.Mouth - cave.Forward * 90;
        return new(door.X, world.Walkability.GroundHeight(door.X, door.Y), door.Y);
    }

    /// Left to his own mind he would come strolling back to those he cheated.
    static void Flee(World world, (CharacterId Id, CharacterCold Cold, Vector3 At) body, (CharacterId Id, Vector3 At)[] clan)
    {
        if (!Rumours.Talks(world.Characters, body.Id.Slot)) return;
        Pace(world, body, Run);
        if (clan.Length == 0 || body.Cold.OrderQueue.Front is { Row: TaskType.MoveCusOrdered }) return;
        var way = OnMap(body.At) - OnMap(Closest(clan, OnMap(body.At)).At);
        if (way.Length() > 1 && Away(world, OnMap(body.At), Vector2.Normalize(way)) is { } away) world.GiveOrder(body.Id, TaskType.MoveCusOrdered, point: away);
    }

    static Vector3? Away(World world, Vector2 from, Vector2 way, Vector2? shun = null)
    {
        float[] turns = [0, 0.5f, -0.5f, 1, -1];
        foreach (float turn in shun is { } them ? turns.OrderByDescending(t => Vector2.DistanceSquared(To(t), them)) : turns.AsEnumerable())
        {
            var at = To(turn);
            if (world.Walkability.IsWalkable(at.X, at.Y)) return new(at.X, world.Walkability.GroundHeight(at.X, at.Y), at.Y);
        }
        return null;

        Vector2 To(float turn) => from + Vector2.TransformNormal(way, Matrix3x2.CreateRotation(turn)) * 1800;
    }

    /// The gang of a liar: they come in after their prey, and are ordinary bandits again when it is over.
    void Chase(World world, PopulationSystem population, int faction, Turn turn, (CharacterId Id, Vector3 At)[] clan)
    {
        if (turn.GangUntil == 0) return;
        var p = world.Platoons.FindByTag(mod, GangTag(faction));
        var table = world.Characters;
        var prey = clan.Where(c => table.Cold(c.Id.Slot) is { IsImprisoned: false, Medical: not { Incapacitated: true } }).ToArray();
        if (p is null || p.Dead || world.GameHours >= turn.GangUntil || prey.Length == 0 || !turn.Hunting && turn.Guide?.Stage != Stage.Luring)
        {
            if (p is not null)
            {
                Release(world, p);
                if (!p.Dead && p.State == PlatoonState.Unloaded) population.DespawnPlatoon(world, p.Id);
            }
            (turn.GangUntil, turn.Hunting) = (0, false);
            return;
        }
        if (!turn.Hunting) return;
        if (p.State == PlatoonState.Unloaded) PopulationSystem.SendPlatoon(world, p.Id, mod, Closest(prey, p.Position).Id);
        if (p.State != PlatoonState.Loaded || world.Squads.Find(p.SquadId) is not { } squad) return;
        foreach (var id in squad.Members)
            if (table.TryResolveNext(id, out int slot) && Rumours.Talks(table, slot) && table.Cold(slot) is { IsPlayer: false } cold)
            {
                // One who is after the liar gets him first.
                if (cold.OrderQueue.Front is { Row: TaskType.FocusedMeleeAttack } grudge && table.TryResolveNext(grudge.Target, out int other)
                    && table.Cold(other) is { IsPlayer: false, Medical: not { Incapacitated: true } }) continue;
                var target = prey.MinBy(c => Vector3.DistanceSquared(c.At, table.Next[slot].Position)).Id;
                if (cold.OrderQueue.Front is not { Row: TaskType.FocusedMeleeAttack } order || order.Target != target) world.GiveOrder(id, TaskType.FocusedMeleeAttack, target);
            }
    }
}
