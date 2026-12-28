using System.Numerics;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay.Ai;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Crime;
using Meitou.Simulation.Items;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;

namespace Excavation;

/// Thieves of dangerous towns and the strict guards of lawless ones.
/// A thief is a resident who walks up to a player's character, takes a little of the purse or one loose item, and runs. The goods are in his inventory:
/// whoever brings him down has them back. Nothing is made or lost, and nobody is robbed who could not react.
sealed class Thieves(string mod, DigSettings settings) : IModSaveData, IKept, IStateHashed, ICrimeObserver
{
    const int Format = 1, Look = 60, Step = 15;
    internal const string UnitedCities = "defaultEmpireFactionSID"; // that is its id in the files of the game
    const float Reach = 24, LoseInterest = 700, Watched = 1200;
    const int LargestPurse = 1000, DearestItem = 1500, Bounty = 400;
    const double VisitGap = 6, Hunt = 3;
    // Per look, every two seconds: about one try in five minutes in a dangerous town.
    const double Chance = 1 / 150.0;

    /// One theft, from the first step to the end of the flight.
    sealed class Heist
    {
        public required int Town, Faction;
        public required LastingId Thief, Victim;
        public required long Until;
        public bool Fleeing;
        public long TellAt;
        public string Line = "";
    }

    sealed record Visit(int Thefts, double Seen);
    sealed record Crime(int Town, CrimeCode Code, int Faction);
    sealed record Wanted(int Town, CrimeCode Code, double Until);

    readonly List<Heist> _heists = [];
    readonly SortedDictionary<(int Town, int Faction), Visit> _visits = [];
    readonly SortedDictionary<ulong, Crime> _seen = []; // crimes noted in a lawless town, answered on the next tick
    readonly SortedDictionary<ulong, Wanted> _wanted = [];
    int _tries;

    internal int Running => _heists.Count;

    internal static int Limit(TownKind kind) => kind switch { TownKind.Dangerous => 2, TownKind.Ordinary => 1, _ => 0 };

    public void SlowWorld(World world)
    {
        if (Kept.Asleep) return;
        if (_seen.Count > 0) Answer(world);
        if (world.Tick % Step != 3) return;
        for (int i = _heists.Count - 1; i >= 0; i--)
            if (!Advance(world, _heists[i])) _heists.RemoveAt(i);
        if (world.Tick % Look != 3 || world.SystemOf<DigWork>() is not { } work || world.SystemOf<PopulationSystem>() is not { Data: var data }) return;
        var players = new List<int>();
        foreach (int i in world.Characters.Slots(ColdColumn.Player))
            if (world.Characters.Next[i].Alive && world.Characters.Cold(i) is { IsPlayer: true, DiedTick: < 0 }) players.Add(i);
        if (players.Count > 0)
            foreach (var cave in work.Caves)
                if (cave.IsTown) Watch(world, cave, data, players);
        foreach (var (who, wanted) in _wanted.ToArray())
            if (world.GameHours >= wanted.Until || !world.Characters.TryResolveNext(world.LastingIds.Find(new(who)), out int slot)
                || world.Characters.Cold(slot) is not { Medical: not { Incapacitated: true } }) _wanted.Remove(who);
    }

    #region Thieves

    void Watch(World world, Cave cave, PopulationData data, List<int> players)
    {
        var table = world.Characters;
        var kind = TownCharacter.Of(cave.Seed);
        var inside = players.FindAll(i => cave.Holds(table.Next[i].Position));
        if (inside.Count == 0) return;
        // The crime observer may not give ids, so everybody who could break the rules here has one.
        if (kind == TownKind.Lawless) foreach (int i in inside) world.LastingIds.GetOrGive(table.IdOf(i));

        foreach (int faction in inside.Select(i => table.Cold(i)!.Faction).Distinct().ToArray())
        {
            // Coming back within a few hours is the same visit.
            var visit = _visits.GetValueOrDefault((cave.Seed, faction));
            if (visit is null || world.GameHours - visit.Seen > VisitGap) visit = new(0, world.GameHours);
            _visits[(cave.Seed, faction)] = visit with { Seen = world.GameHours };
            if (visit.Thefts >= Limit(kind) || _heists.Exists(h => h.Town == cave.Seed && h.Faction == faction)) continue;

            var dice = Dice(world, cave.Seed, faction);
            float standing = data.Relations.Get(Owner(world, cave), faction);
            if (dice.NextDouble() >= Chance * settings.Thieves * (kind == TownKind.Dangerous ? 1 : 0.1) * Mood(standing)) continue;
            var victims = inside.Where(i => table.Cold(i)!.Faction == faction && CanBeRobbed(world, i)).ToArray();
            if (victims.Length == 0) continue;
            int victim = victims[dice.Next(victims.Length)];
            if (FindThief(world, cave, table.Next[victim].Position) is not { } thief) continue;
            _heists.Add(new()
            {
                Town = cave.Seed, Faction = faction, Until = world.Tick + 40 * 30,
                Thief = world.LastingIds.GetOrGive(thief), Victim = world.LastingIds.GetOrGive(table.IdOf(victim)),
            });
            _visits[(cave.Seed, faction)] = new(visit.Thefts + 1, world.GameHours);
        }
        foreach (var (key, visit) in _visits.ToArray())
            if (world.GameHours - visit.Seen > VisitGap) _visits.Remove(key);
    }

    /// Bad standing draws thieves, good standing keeps them away.
    internal static float Mood(float standing) => standing switch { < 0 => 1.6f, >= 50 => 0.4f, >= 20 => 0.7f, _ => 1 };

    /// Close seeds give Random close first numbers, so they are mixed well.
    Random Dice(World world, int a, int b)
    {
        ulong h = unchecked((ulong)a * 0x9E3779B97F4A7C15UL ^ (ulong)b * 0xC2B2AE3D27D4EB4FUL ^ (ulong)world.Tick * 0x165667B19E3779F9UL ^ (ulong)_tries++ << 40);
        h = unchecked((h ^ h >> 30) * 0xBF58476D1CE4E5B9UL);
        h = unchecked((h ^ h >> 27) * 0x94D049BB133111EBUL);
        return new((int)((h ^ h >> 31) & int.MaxValue));
    }

    /// Awake, on their feet, free, not in a fight, and somebody is there to see it.
    static bool CanBeRobbed(World world, int slot)
    {
        var table = world.Characters;
        if (table.Cold(slot) is not { IsPlayer: true, IsImprisoned: false, InSomething: HeldState.None } cold || !Rumours.Talks(table, slot)
            || cold.Fighter?.IsAnimal == true || cold.SlaveState != 0 || world.Players.Of(cold.Faction) is not { } owner) return false;
        // Goods on somebody's cursor belong to no inventory for a moment.
        var seats = world.Players.Seats.Where(s => s.Faction == owner && !s.Away).ToArray();
        if (seats.Any(s => s.Held is not null)) return false;
        return world.Settings.Server is null
            || seats.Any(s => s.ViewPosition is { } eye && Vector3.Distance(eye, table.Next[slot].Position) < Watched);
    }

    /// The closest free resident. Shopkeepers, guards and recruits stay at their posts.
    CharacterId? FindThief(World world, Cave cave, Vector3 from)
    {
        var table = world.Characters;
        CharacterId? best = null;
        float closest = LoseInterest;
        foreach (var group in cave.Groups)
        {
            if (!group.Tag.Contains("/home-", StringComparison.Ordinal) || world.Platoons.FindByTag(mod, group.Tag) is not { } home
                || world.Squads.Find(home.SquadId) is not { } squad) continue;
            foreach (var id in squad.Members)
                if (table.TryResolveNext(id, out int slot) && table.Cold(slot) is { IsPlayer: false, InSomething: HeldState.None, Pending: null }
                    && Rumours.Talks(table, slot) && Vector3.Distance(table.Next[slot].Position, from) is var d && d < closest
                    && !_heists.Exists(h => h.Thief == table.Cold(slot)!.LastingId))
                    (best, closest) = (id, d);
        }
        return best;
    }

    bool Advance(World world, Heist heist)
    {
        var table = world.Characters;
        if (heist.Line != "" && world.Tick >= heist.TellAt)
        {
            DigWork.Notice(world, heist.Faction, heist.Line);
            heist.Line = "";
        }
        bool more = world.Tick < heist.Until;
        if (!table.TryResolveNext(world.LastingIds.Find(heist.Thief), out int thief) || table.Cold(thief) is not { IsPlayer: false } t
            || world.SystemOf<DigWork>() is not { } work || Array.Find(work.Caves, c => c.Seed == heist.Town) is not { } cave)
            return more && heist.Line != "";
        bool found = table.TryResolveNext(world.LastingIds.Find(heist.Victim), out int victim);
        if (!Rumours.Talks(table, thief)) return more && (heist.Line != "" || heist.Fleeing);
        var id = table.IdOf(thief);
        var at = table.Next[thief].Position;
        if (heist.Fleeing)
        {
            // The far end of the town, as seen from the victim.
            if (more && found && cave.Town is { } town && t.Running?.Row != TaskType.MoveCusOrdered)
            {
                var from = table.Next[victim].Position;
                var hide = town.Lots.Select(l => l.Front + l.Facing * 24).MaxBy(p => Vector2.DistanceSquared(p, new(from.X, from.Z)));
                if (Vector2.Distance(hide, new(at.X, at.Z)) > 30) Walk(world, cave, id, hide);
            }
            return more;
        }

        if (!more || !found || !CanBeRobbed(world, victim)) return false;
        var to = table.Next[victim].Position;
        if (!cave.Holds(to) || Vector3.Distance(at, to) > LoseInterest) return false;
        if (Vector3.Distance(at, to) > Reach)
        {
            if (t.Running?.Row != TaskType.MoveCusOrdered || t.OrderQueue.Front?.Point is not { } goal || Vector3.Distance(goal, to) > Reach)
                Walk(world, cave, id, new(to.X, to.Z));
            return true;
        }
        Grab(world, cave, heist, thief, victim);
        return true;
    }

    static void Walk(World world, Cave cave, CharacterId who, Vector2 to)
    {
        if (world.Walkability.FloorNear(to.X, to.Y, cave.FloorAt(to.X, to.Y), 14) is { } floor) world.GiveOrder(who, TaskType.MoveCusOrdered, point: floor);
    }

    /// A price on somebody's head. Drifters and many others keep no such list: then the United Cities do, who pay for anybody.
    internal static void PriceOn(World world, CrimeSystem crime, CharacterId who, int faction, int cats)
    {
        if (crime.AssignBounty(world, who, faction, cats) < 0 && world.SystemOf<PopulationSystem>() is { Data: var data } && data.FactionIndex(UnitedCities) is >= 0 and var law)
            crime.AssignBounty(world, who, law, cats);
    }

    void Grab(World world, Cave cave, Heist heist, int thief, int victim)
    {
        var table = world.Characters;
        var (t, v) = (table.Cold(thief)!, table.Cold(victim)!);
        var (id, robbed) = (table.IdOf(thief), table.IdOf(victim));
        var dice = Dice(world, heist.Town, heist.Faction);
        heist.Fleeing = true;
        heist.Until = world.Tick + 90 * 30;
        heist.TellAt = world.Tick;

        // Friends close by keep an eye on each other.
        int friends = 0;
        for (int i = 0; i < table.HighWater; i++)
            if (i != victim && table.Next[i].Alive && table.Cold(i) is { IsPlayer: true } c && c.Faction == v.Faction && Rumours.Talks(table, i)
                && Vector3.Distance(table.Next[i].Position, table.Next[victim].Position) < 120) friends++;
        string? loot = dice.NextDouble() < 0.25 + 0.1 * Math.Min(friends, 4) ? null : Take(world, t, v, dice);

        // A deed against the player's faction: hitting him for it is no crime.
        if (world.SystemOf<CrimeSystem>() is { } crime)
        {
            crime.SetPending(world, thief, CrimeCode.Theft, v.Faction, robbed, 90);
            // With a price on his head anybody may bring him down and search him.
            if (loot is not null) PriceOn(world, crime, id, t.Faction, Bounty);
        }
        if (loot is null)
        {
            Rumours.Say(world, id, robbed, "What? I was only looking.");
            heist.Line = $"{v.Name} caught {t.Name} reaching for a bag. Nothing is missing";
        }
        else if (dice.NextDouble() < 0.7) heist.Line = $"Thief! {t.Name} took {loot} from {v.Name} and runs. Stop them to get it back";
        else
        {
            heist.TellAt = world.Tick + 20 * 30;
            heist.Line = $"{v.Name} is missing {loot}. {t.Name} was standing close by";
        }
    }

    /// Moves a little of the purse, or one loose item, to the thief. Null when nothing fits.
    internal static string? Take(World world, CharacterCold thief, CharacterCold victim, Random dice)
    {
        if (world.SystemOf<PopulationSystem>() is not { Data.Items: { } items } || thief.Inventory is not { } pocket || victim.Inventory is not { } bags) return null;
        var loose = bags.Items.Where(i => i.Section == "main").Concat(bags.Backpack?.Contents?.Items ?? [])
            .Where(i => MayTake(i, items.Info(i.Record)?.Value ?? 0) && pocket.HasRoomFor(i))
            .OrderByDescending(i => items.Info(i.Record)!.Value).ThenBy(i => i.Record, StringComparer.Ordinal).Take(6).ToArray();
        if (loose.Length > 0 && dice.Next(2) == 0)
        {
            var item = loose[dice.Next(loose.Length)];
            var unit = item.Quantity > 1 ? item.WithQuantity(1) : item;
            if (bags.RemoveOne(item))
            {
                if (pocket.Add(unit)) return unit.ShownName();
                bags.Add(unit);
            }
        }

        if (world.Players.Of(victim.Faction) is not { } owner) return null;
        int amount = (int)Math.Min(owner.Money * (3 + dice.Next(4)) / 100, LargestPurse) / 10 * 10;
        if (amount < 20 || items.MoneyStacks(amount) is not [{ } coins] || items.Info(coins.Record) is not { } coin
            || coin.Value * coins.Quantity != amount || !pocket.HasRoomFor(coins)) return null;
        // Stacks he carries may take only a part: what did not fit was never stolen.
        int taken = pocket.Add(coins) ? amount : amount - coin.Value * coins.Quantity;
        owner.Money -= taken;
        return taken > 0 ? $"{taken} cats" : null;
    }

    /// Loose, cheap and nothing anybody fights or walks with.
    static bool MayTake(ItemInstance item, int value) => value is > 0 and <= DearestItem && item.Contents is null && !item.Unique && item.Lock is null
        && item.ItemFunction != PlayerSystem.MoneyFunction && item.Saved is null
        && item.Type is not (FcsRecordType.Weapon or FcsRecordType.Armour or FcsRecordType.Crossbow or FcsRecordType.LimbReplacement);

    #endregion

    #region Strict guards

    public void CrimeNoted(World world, in CrimeEvent crime)
    {
        if (crime.Kind != CrimeEventKind.Witnessed || Price(crime.Code) == 0 || !world.Characters.TryResolveNext(crime.Culprit, out int slot)
            || world.Characters.Cold(slot) is not { IsPlayer: true, LastingId: { IsNone: false } id }
            || crime.VictimFaction < 0) return;
        var at = world.Characters.Next[slot].Position;
        foreach (var cave in world.SystemOf<DigWork>()?.Caves ?? [])
            if (cave.IsTown && TownCharacter.Of(cave.Seed) == TownKind.Lawless && Owner(world, cave) == crime.VictimFaction && cave.Holds(at)) _seen.TryAdd(id.Value, new(cave.Seed, crime.Code, crime.VictimFaction));
    }

    static int Owner(World world, Cave cave) => world.SystemOf<PopulationSystem>()?.Data.FactionIndex(cave.Town?.Identity?.Faction ?? Residents.TownFaction) ?? -1;

    static int Price(CrimeCode code) => code switch
    {
        CrimeCode.Murder or CrimeCode.Terrorism2 or CrimeCode.Kidnapping => 8000,
        CrimeCode.Assault or CrimeCode.Theft or CrimeCode.Burglary => 3000,
        CrimeCode.Looting => 1500,
        _ => 0,
    };

    void Answer(World world)
    {
        foreach (var (who, crime) in _seen)
        {
            var id = world.LastingIds.Find(new(who));
            if (!world.Characters.TryResolveNext(id, out int slot) || world.Characters.Cold(slot) is not { } cold) continue;
            // Several witnesses of one deed are one deed.
            bool known = _wanted.TryGetValue(who, out var before) && before.Town == crime.Town && Price(before.Code) >= Price(crime.Code);
            _wanted[who] = new(crime.Town, known ? before!.Code : crime.Code, world.GameHours + Hunt);
            if (known) continue;
            world.SystemOf<CrimeSystem>()?.AssignBounty(world, id, crime.Faction, Price(crime.Code));
            DigWork.Notice(world, cold.Faction, $"{TownPlaces.NameOf(crime.Town)} does not forgive. The guards are after {cold.Name}");
        }
        _seen.Clear();
    }

    /// The guards of a lawless town go for whoever broke its rules, until he is down, gone or a few hours have passed.
    internal static bool Punish(World world, Cave cave, CharacterId guard, CharacterCold cold, Vector3 at)
    {
        if (world.SystemOf<Thieves>() is not { _wanted.Count: > 0 } law || !Rumours.Talks(world.Characters, guard.Slot)) return false;
        var table = world.Characters;
        CharacterId? target = null;
        float closest = 1200;
        foreach (var (who, wanted) in law._wanted)
            if (wanted.Town == cave.Seed && table.TryResolveNext(world.LastingIds.Find(new(who)), out int slot)
                && table.Cold(slot) is { IsImprisoned: false, Medical: not { Incapacitated: true } } && cave.Holds(table.Next[slot].Position)
                && Vector3.Distance(table.Next[slot].Position, at) is var d && d < closest) (target, closest) = (table.IdOf(slot), d);
        return target is { } culprit && world.GiveOrder(guard, TaskType.FocusedMeleeAttack, culprit).CanRun;
    }

    #endregion

    #region State

    public void Hash(ref StateHasher h)
    {
        h.Add(_tries);
        h.Add(_heists.Count);
        foreach (var o in _heists)
        {
            h.Add(o.Town); h.Add(o.Faction); h.Add(o.Thief.Value); h.Add(o.Victim.Value); h.Add(o.Until);
            h.Add(o.Fleeing ? 1 : 0); h.Add(o.TellAt); h.Add(Rng.StableHash(o.Line));
        }
        h.Add(_visits.Count);
        foreach (var (key, visit) in _visits) { h.Add(key.Town); h.Add(key.Faction); h.Add(visit.Thefts); h.Add(visit.Seen); }
        h.Add(_seen.Count);
        foreach (var (who, crime) in _seen) { h.Add(who); h.Add(crime.Town); h.Add((int)crime.Code); h.Add(crime.Faction); }
        h.Add(_wanted.Count);
        foreach (var (who, wanted) in _wanted) { h.Add(who); h.Add(wanted.Town); h.Add((int)wanted.Code); h.Add(wanted.Until); }
    }

    internal void Renumber(Func<int, int> now)
    {
        foreach (var o in _heists) o.Faction = now(o.Faction);
        _heists.RemoveAll(o => o.Faction < 0);
        var visits = _visits.ToArray();
        _visits.Clear();
        foreach (var (key, visit) in visits)
            if (now(key.Faction) is >= 0 and var number) _visits.TryAdd((key.Town, number), visit);
        foreach (var (who, crime) in _seen.ToArray())
            if (now(crime.Faction) is >= 0 and var victim) _seen[who] = crime with { Faction = victim };
            else _seen.Remove(who);
    }

    public Kept Kept { get; } = new("town-thieves");

    public void Write(Stream s) => Kept.Write(s, Save);
    public void Read(Stream s) => Kept.Read(s, Load);

    void Save(Stream s)
    {
        using var w = new BinaryWriter(s, System.Text.Encoding.UTF8, leaveOpen: true);
        w.Write(Format);
        w.Write(_tries);
        w.Write(_heists.Count);
        foreach (var o in _heists)
        {
            w.Write(o.Town); w.Write(o.Faction); w.Write(o.Thief.Value); w.Write(o.Victim.Value); w.Write(o.Until);
            w.Write(o.Fleeing); w.Write(o.TellAt); w.Write(o.Line);
        }
        w.Write(_visits.Count);
        foreach (var (key, visit) in _visits) { w.Write(key.Town); w.Write(key.Faction); w.Write(visit.Thefts); w.Write(visit.Seen); }
        w.Write(_seen.Count);
        foreach (var (who, crime) in _seen) { w.Write(who); w.Write(crime.Town); w.Write((int)crime.Code); w.Write(crime.Faction); }
        w.Write(_wanted.Count);
        foreach (var (who, wanted) in _wanted) { w.Write(who); w.Write(wanted.Town); w.Write((int)wanted.Code); w.Write(wanted.Until); }
    }

    void Load(Stream s)
    {
        using var r = new BinaryReader(s, System.Text.Encoding.UTF8, leaveOpen: true);
        if (r.ReadInt32() is not (>= 1 and <= Format)) throw new InvalidDataException("Unknown thieves save format.");
        _tries = r.ReadInt32();
        for (int n = r.ReadInt32(); n > 0; n--)
            _heists.Add(new()
            {
                Town = r.ReadInt32(), Faction = r.ReadInt32(), Thief = new(r.ReadUInt64()), Victim = new(r.ReadUInt64()), Until = r.ReadInt64(),
                Fleeing = r.ReadBoolean(), TellAt = r.ReadInt64(), Line = r.ReadString(),
            });
        for (int n = r.ReadInt32(); n > 0; n--) _visits.Add((r.ReadInt32(), r.ReadInt32()), new(r.ReadInt32(), r.ReadDouble()));
        for (int n = r.ReadInt32(); n > 0; n--) _seen.Add(r.ReadUInt64(), new(r.ReadInt32(), (CrimeCode)r.ReadInt32(), r.ReadInt32()));
        for (int n = r.ReadInt32(); n > 0; n--) _wanted.Add(r.ReadUInt64(), new(r.ReadInt32(), (CrimeCode)r.ReadInt32(), r.ReadDouble()));
    }

    #endregion
}
