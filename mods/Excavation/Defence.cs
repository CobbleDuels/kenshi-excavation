using System.Numerics;
using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Items;
using Meitou.Simulation.Population;

namespace Excavation;

/// How an attack ended. Helped and Forsaken are of the towns of strangers that a clan protects.
enum RaidEnd : byte { Beaten, Paid, Plundered, Helped, Forsaken }
enum Toll : byte { Cats, Food, Iron }
/// Where the guards of a town stand.
enum GuardPost : byte { Door, Inside, Rounds }

readonly record struct PastRaid(double Hour, string Who, RaidEnd End, int Dead);

/// Those who are on their way to a town. Price: what they would take to turn around, or 0. Here: they have arrived. Helped: the hours its protectors stood by it.
sealed class Raid
{
    public string Faction = "", Model = "", Who = "";
    public int Size, Price;
    public double At, Helped, Seen;
    public bool Told, Here;
    /// What they want instead of a fight: Price of it. While they ask, they stand at the mouth and wait for an answer.
    public Toll Kind;
    public bool Asking, Haggled, Greeted;
    public double Until;
    internal CharacterId Speaker = CharacterId.None; // found again every time
}

/// What a town has against those who come to take from it. Saved with the town.
sealed class Defences
{
    internal const int MostPast = 6;
    public double Due;
    public int Count;
    public Raid? Coming;
    public GuardPost Post;
    public bool Alarm; // the grown who are no guards fight as well
    public readonly List<PastRaid> Past = [];
    /// The guards the town gave a weapon.
    public readonly SortedSet<int> Arms = [];

    public void Clear()
    {
        (Due, Count, Coming, Post, Alarm) = (0, 0, null, GuardPost.Door, false);
        Past.Clear(); Arms.Clear();
    }

    public void Write(BinaryWriter w)
    {
        w.Write(Due); w.Write(Count); w.Write((byte)Post); w.Write(Alarm);
        w.Write(Arms.Count);
        foreach (int one in Arms) w.Write(one);
        w.Write((byte)Past.Count);
        foreach (var p in Past) { w.Write(p.Hour); w.Write(p.Who); w.Write((byte)p.End); w.Write(p.Dead); }
        w.Write(Coming is not null);
        if (Coming is not { } c) return;
        w.Write(c.Faction); w.Write(c.Model); w.Write(c.Who); w.Write(c.Size); w.Write(c.Price); w.Write(c.At); w.Write(c.Helped); w.Write(c.Seen); w.Write(c.Told); w.Write(c.Here);
        w.Write((byte)c.Kind); w.Write(c.Asking); w.Write(c.Haggled); w.Write(c.Greeted); w.Write(c.Until);
    }

    public void Read(BinaryReader r)
    {
        Clear();
        (Due, Count, Post, Alarm) = (r.ReadDouble(), r.ReadInt32(), Known<GuardPost>(r.ReadByte()), r.ReadBoolean());
        int arms = r.ReadInt32();
        if (arms is < 0 or > 4096) throw new InvalidDataException("Invalid defence of a town");
        for (; arms > 0; arms--) Arms.Add(r.ReadInt32());
        for (int n = r.ReadByte(); n > 0; n--) Past.Add(new(r.ReadDouble(), r.ReadString(), Known<RaidEnd>(r.ReadByte()), r.ReadInt32()));
        if (r.ReadBoolean())
            Coming = new() { Faction = r.ReadString(), Model = r.ReadString(), Who = r.ReadString(), Size = r.ReadInt32(), Price = r.ReadInt32(), At = r.ReadDouble(), Helped = r.ReadDouble(), Seen = r.ReadDouble(), Told = r.ReadBoolean(), Here = r.ReadBoolean(), Kind = Known<Toll>(r.ReadByte()), Asking = r.ReadBoolean(), Haggled = r.ReadBoolean(), Greeted = r.ReadBoolean(), Until = r.ReadDouble() };

        static T Known<T>(byte value) where T : struct, Enum => Enum.IsDefined((T)(object)value) ? (T)(object)value : throw new InvalidDataException("Invalid defence of a town");
    }

    public void Hash(ref StateHasher h)
    {
        h.Add(Due); h.Add(Count); h.Add((int)Post); h.Add(Alarm ? 1 : 0); h.Add(Arms.Count);
        foreach (int one in Arms) h.Add(one);
        h.Add(Past.Count);
        foreach (var p in Past) { h.Add(p.Hour); h.Add((int)p.End); h.Add(p.Dead); }
        if (Coming is not { } c) return;
        h.Add(Rng.StableHash(c.Model)); h.Add(c.Size); h.Add(c.Price); h.Add(c.At); h.Add(c.Helped); h.Add(c.Told ? 1 : 0); h.Add(c.Here ? 1 : 0); h.Add((int)c.Kind); h.Add(c.Asking ? 1 : 0); h.Add(c.Haggled ? 1 : 0); h.Add(c.Greeted ? 1 : 0); h.Add(c.Until);
    }
}

/// Attacks on the towns of players, and the calls for help of those they protect. Out of sight an attack is settled by numbers, near it is fought.
static partial class TownLife
{
    internal const int MostRaiders = 16;
    const int Squad = 6, Bands = 3;
    const double Stay = 12, CallHours = 6, Musters = 16;

    static string HostTag(Cave cave, int band) => $"{cave.Id}/host/{band}";
    static Platoon[] Host(World world, Cave cave, string mod) => [.. Enumerable.Range(0, Bands).Select(b => world.Platoons.FindByTag(mod, HostTag(cave, b))).OfType<Platoon>()];

    /// Guards by what they can do and whether they have a weapon, the others if all are to fight; a shut gate and guard rooms help.
    internal static double Might(World world, Cave cave)
    {
        var d = cave.Growth.Defence;
        double all = 0;
        foreach (var (number, one) in cave.Growth.Folk)
            if (one.Grown >= 1 && (one.Job == Job.Guard || d.Alarm))
                all += (0.4 + Math.Max(one.Of(Vocation.Warrior), one.Of(Vocation.Archer)) / 25) * (one.Job != Job.Guard ? 0.35 : cave.Colony is null || d.Arms.Contains(number) ? 1 : 0.5);
        if (cave.Colony is { } own) all = (all + 0.8 * Math.Min(own.Turrets.Length, d.Arms.Count)) * (1 + 0.05 * Math.Min(5, own.Walls));
        return all * (cave.Barred(world) ? 1.4 : 1) * (1 + 0.1 * cave.Growth.Rooms(RoomUse.Guards));
    }

    /// One of them is worth a little more than an armed guard who has learned nothing yet, and half of one with a skill of 55. Measured in fights of the game.
    internal static double Threat(Raid raid) => 1.3 * raid.Size;

    internal static void UpdateDefence(World world, Cave cave, PopulationSystem population, DigWork digs, string mod, Action<int, string> notice, ref (int Faction, Vector3 At)[]? playerSpots)
    {
        if (world.Tick % 40 != ((uint)cave.Seed + 30) % 40) return;
        var d = cave.Growth.Defence;
        int clan = cave.Colony?.Founder ?? (cave.IsTown ? TownPact.Of(cave) : -1);
        if (clan < 0 || !digs.TownsGrow || digs.Retake <= 0 || world.Players.Of(clan) is null)
        {
            if (cave.Colony is null) d.Coming = null;
            return;
        }
        double now = world.GameHours;
        if (cave.Colony is not null && cave.Kind == CaveKind.Town && world.Tick % 400 < 40) cave.LookForGate(world);
        if (d.Due == 0) d.Due = now + (cave.Colony is not null ? 120 : 72); // time to settle in
        var dice = new Random(unchecked(cave.Seed * 131 + d.Count * 7919));
        if (d.Coming is not { } raid)
        {
            if (now < d.Due - Musters) return;
            if (cave.Colony is not null && cave.Growth.Folk.Count < 3)
            {
                d.Due = now + 48; // nothing worth the way yet
                return;
            }
            d.Coming = raid = Muster(world, cave, population.Data, clan, dice);
            raid.At = Math.Max(d.Due, now + 1);
        }
        string name = TownCouncil.TownName(cave);
        double ahead = cave.Colony is null ? 12 : 4 + 8 * Math.Min(1, Townsfolk.Cover(cave, Job.Scout)) + (TownStudies.Knows(cave, Study.RoadWatch) ? 4 : 0);
        if (!raid.Told && now >= raid.At - ahead)
        {
            raid.Told = true;
            int hours = (int)Math.Max(1, Math.Ceiling(raid.At - now));
            notice(clan, cave.Colony is null ? $"{name} calls for your help: {raid.Who} attack in {hours} hours"
                : raid.Price > 0 ? $"{raid.Who} come to {name} in {hours} hours. They want {Asked(raid)}, or they attack" : $"{raid.Who} are on their way to {name}: they attack in {hours} hours");
        }
        if (now < raid.At) return;
        var spots = playerSpots ??= Players(world);
        bool near = spots.Any(p => p.Faction == clan && (FlatDistance(p.At, cave.Mouth) <= Nearby || IsIn(cave, p.At)));
        if (cave.Colony is null) Call(cave, raid, clan, near, now, name, notice);
        else Assault(world, cave, population, mod, raid, clan, near, now, name, dice, notice, spots);
    }

    internal static int SizeOf(Cave cave) => Math.Min(MostRaiders, 1 + cave.Growth.Folk.Count / 6 + TownLevels.Town(TownLevels.Points(cave)) + Math.Min(3, cave.Growth.Defence.Count / 4));

    /// Bandits or animals of the region; now and then bandits who would rather be paid. The bigger the town and the more often they came, the more they are.
    static Raid Muster(World world, Cave cave, PopulationData data, int clan, Random dice)
    {
        var (raiders, animals) = Residents.TownWildlife(data, cave.Mouth);
        bool Foe(TownCrew c) => data.FactionIndex(c.Faction) is >= 0 and var f && !data.IsPlayerFaction(world, f) && !data.Relations.IsTacticalAlly(f, clan);
        var (people, beasts) = (raiders.Where(Foe).ToArray(), animals.Where(Foe).ToArray());
        bool wild = beasts.Length > 0 && (people.Length == 0 || dice.Next(4) == 0);
        var pool = wild ? beasts : people.Length > 0 ? people : [new(Residents.DustFaction, Residents.DustBandits)];
        var crew = pool[dice.Next(pool.Length)];
        var town = cave.Growth;
        int size = SizeOf(cave);
        // What they ask for: cats, or what the town has a lot of.
        var kind = (Toll)dice.Next(3);
        if (kind == Toll.Food && TownEconomy.Has(cave, Good.Food) < 3 * size || kind == Toll.Iron && TownEconomy.Has(cave, Good.Iron) < size) kind = Toll.Cats;
        return new()
        {
            Kind = kind, Faction = crew.Faction, Model = crew.Template, Who = Residents.Name(data, crew.Template, data.FactionIndex(crew.Faction)).Name, Size = size,
            Price = !wild && cave.Colony is not null && crew.Faction is not ("518-gamedata.base" or "18893-rebirth.mod") /* cannibals and fogmen want no cats */ && dice.Next(3) == 0 ? kind switch { Toll.Food => 2 * size, Toll.Iron => Math.Max(2, size / 2), _ => 100 * size } : 0,
        };
    }

    /// Protecting a town means being there when it is attacked. For an hour is enough.
    static void Call(Cave cave, Raid raid, int clan, bool near, double now, string name, Action<int, string> notice)
    {
        if (near)
        {
            if (!raid.Here) (raid.Here, cave.TownRaid) = (true, now); // those who raid towns come now
            if (raid.Seen > 0) raid.Helped += Math.Min(0.5, now - raid.Seen);
            raid.Seen = now;
        }
        else raid.Seen = 0;
        if (now < raid.At + CallHours) return;
        if (raid.Helped >= 1)
        {
            TownEconomy.Earn(cave, clan, 4);
            notice(clan, $"{name} thanks you: you stood by it");
            Close(cave, raid, RaidEnd.Helped, 0, now);
            return;
        }
        Plunder(cave, 0.25);
        cave.Growth.Trust[clan] = Math.Max(0, TownEconomy.Trust(cave, clan) - 15);
        notice(clan, $"{name} was plundered, and you were not there. It trusts you less");
        if (TownPact.Lapse(cave)) notice(clan, $"{name} is no longer under your protection");
        Close(cave, raid, RaidEnd.Forsaken, 0, now);
    }

    static void Assault(World world, Cave cave, PopulationSystem population, string mod, Raid raid, int clan, bool near, double now, string name, Random dice, Action<int, string> notice, (int Faction, Vector3 At)[] spots)
    {
        var host = Host(world, cave, mod);
        if (!near)
        {
            foreach (var p in host) population.DespawnPlatoon(world, p.Id);
            if (raid.Price > 0 && (raid.Asking || !raid.Here) && now < raid.At + Patience)
            {
                raid.Here = raid.Asking = false; // they wait for somebody who can pay
                return;
            }
            ByNumbers(world, cave, population, mod, raid, clan, now, name, dice, notice);
            return;
        }
        if (!raid.Here)
        {
            if (CaveLife.PointOutside(world, cave.Mouth, cave.Forward, [.. spots.Select(p => p.At)], new Random(unchecked(cave.Seed ^ (int)world.Tick))) is not { } from)
            {
                if (now >= raid.At + 2) ByNumbers(world, cave, population, mod, raid, clan, now, name, dice, notice); // no way for them to be seen coming
                return;
            }
            bool asks = raid.Price > 0;
            int faction = population.Data.FactionIndex(asks ? Residents.TownFaction : raid.Faction), home = population.Data.Sites.Where(s => s.Town.RoamingSquads.Count == 0).MinBy(s => FlatDistance(s.Position, cave.Mouth))?.Index ?? -1;
            for (int b = 0, left = raid.Size; b < Bands && left > 0; b++, left -= Squad)
                if (Spawn(world, population, mod, HostTag(cave, b), faction, raid.Model, home, Ground(world, from) ?? new(from.X, 0, from.Y), Math.Min(Squad, left)) is { } band)
                {
                    PopulationSystem.SendPlatoon(world, band.Id, mod, cave.Mouth);
                    raid.Here = true;
                }
            if (raid.Here && asks)
            {
                (raid.Asking, raid.Until) = (true, Math.Max(raid.At, now) + Patience);
                notice(clan, $"{raid.Who} come to {name} for {Asked(raid)}. Talk to who leads them at the mouth");
            }
            else if (raid.Here) notice(clan, $"{raid.Who} attack the town of {name}");
            else if (raid.Model != Residents.DustBandits) // the game makes nobody of that kind here: bandits come instead of nobody
                (raid.Faction, raid.Model, raid.Who) = (Residents.DustFaction, Residents.DustBandits, Residents.Name(population.Data, Residents.DustBandits, population.Data.FactionIndex(Residents.DustFaction)).Name);
            else ByNumbers(world, cave, population, mod, raid, clan, now, name, dice, notice);
            return;
        }
        if (raid.Asking)
        {
            Parley(world, cave, population, mod, raid, clan, host, now, name, notice);
            return;
        }
        if (host.Length == 0 || host.All(p => p.Dead || p.State == PlatoonState.Loaded && CaveLife.IsStanding(world, p) == 0))
        {
            foreach (var p in host) Release(world, p, mod);
            notice(clan, $"{name} held out: {raid.Who} are beaten");
            Close(cave, raid, RaidEnd.Beaten, 0, now);
            return;
        }
        var victims = cave.Growth.Folk.Keys.Select(n => world.Platoons.FindByTag(mod, OwnTag(cave, n))).OfType<Platoon>().SelectMany(p => Members(world, p)).Where(m => m.Cold.Medical is not { Incapacitated: true }).Select(m => (m.Id, m.At)).ToList();
        for (int s = 0; s < world.Characters.HighWater; s++)
            if (world.Characters.Next[s].Alive && world.Characters.Cold(s) is { IsPlayer: true, Medical: not { Incapacitated: true } } cold && cold.Faction == clan) victims.Add((world.Characters.IdOf(s), world.Characters.Next[s].Position));
        var gate = cave.ShutGate(world);
        if (gate is not null && host.SelectMany(p => Members(world, p)).Any(m => cave.Holds(m.At))) gate = null; // some are in already
        bool beasts = host.SelectMany(p => Members(world, p)).All(m => m.Cold.Animal is not null);
        if (gate is not null && now >= raid.At + (beasts ? 2 : Stay))
        {
            notice(clan, $"{raid.Who} could not get past the gate of {name} and left");
            SendOff(world, cave, mod, host);
            Close(cave, raid, RaidEnd.Beaten, 0, now);
            return;
        }
        if (now >= raid.At + Stay || gate is null && now >= raid.At + 2 && host.All(p => p.State == PlatoonState.Loaded) && !victims.Any(v => IsIn(cave, v.At))) // or nobody is left on their feet
        {
            Plunder(cave, 0.35);
            notice(clan, $"{raid.Who} plundered {name} and left");
            SendOff(world, cave, mod, host);
            Close(cave, raid, RaidEnd.Plundered, 0, now);
            return;
        }
        foreach (var p in host)
            foreach (var m in Members(world, p).ToArray())
            {
                // Nobody fights through a gate: people break it down, and beasts wait in front of it until they have had enough.
                if (gate is not null)
                {
                    if (m.Cold.Medical is { Incapacitated: true } || victims.Any(v => !cave.Holds(v.At) && Vector3.DistanceSquared(v.At, m.At) < 240 * 240)) { if (!CanWalk(m.Cold)) continue; }
                    else
                    {
                        if (m.Cold.Running?.Row != TaskType.BashDoorPlayerOrder && m.Cold.Animal is null && world.Fixtures.OfBuilding(gate).FirstOrDefault(f => f.Kind == Meitou.Simulation.Locks.FixtureKind.Door && world.Fixtures.DoorSpotOf(f) is not null) is { } leaf)
                            world.GiveOrder(m.Id, TaskType.BashDoorPlayerOrder, site: leaf.Id);
                        continue;
                    }
                }
                if (!CanWalk(m.Cold)) continue;
                var victim = victims.Where(v => (gate is null || !cave.Holds(v.At)) && Vector3.DistanceSquared(v.At, m.At) < 240 * 240 && world.Walkability.LineOfSight(m.At, v.At)).OrderBy(v => Vector3.DistanceSquared(v.At, m.At)).FirstOrDefault();
                if (victim == default && cave.Holds(m.At)) victim = victims.Where(v => IsIn(cave, v.At)).OrderBy(v => Vector3.DistanceSquared(v.At, m.At)).FirstOrDefault(); // whoever hides is looked for
                if (victim != default && world.GiveOrder(m.Id, TaskType.FocusedMeleeAttack, victim.Id).CanRun) continue;
                if (m.Cold.Running?.Row != TaskType.MoveCusOrdered && Floor(world, cave, Spot(cave, cave.Holds(m.At) ? 0.85f : 0.3f)) is { } goal) world.GiveOrder(m.Id, TaskType.MoveCusOrdered, point: goal);
            }
    }

    /// Nobody of the clan was there to see it.
    static void ByNumbers(World world, Cave cave, PopulationSystem population, string mod, Raid raid, int clan, double now, string name, Random dice, Action<int, string> notice)
    {
        double ours = Might(world, cave), theirs = Threat(raid);
        bool held = dice.NextDouble() * (ours * ours + theirs * theirs) < ours * ours;
        var folk = cave.Growth.Folk;
        int fallen = held ? dice.NextDouble() < 0.3 * theirs / (ours + theirs) ? 1 : 0 : 1 + (int)(folk.Count * 0.15 * dice.NextDouble());
        var dead = new List<string>();
        for (; fallen > 0 && folk.Count > 0; fallen--)
        {
            // Those who stand in the way first; when it is lost, anybody.
            int[] all = [.. held ? folk.Where(f => f.Value.Job == Job.Guard).Select(f => f.Key).DefaultIfEmpty(folk.Keys.First()) : folk.Keys];
            int number = all[dice.Next(all.Length)];
            dead.Add(folk[number].Name);
            if (held) HandBack(world, cave, mod, number); else cave.Growth.Defence.Arms.Remove(number); // the victors take what the dead had
            folk.Remove(number);
            cave.Growth.Stamp++;
            if (world.Platoons.FindByTag(mod, OwnTag(cave, number)) is { } p) population.DespawnPlatoon(world, p.Id);
        }
        if (!held) Plunder(cave, 0.2 + 0.2 * dice.NextDouble());
        notice(clan, held ? $"{name} held out: {raid.Who} are beaten" : $"{raid.Who} plundered {name} and left");
        if (dead.Count > 0) notice(clan, $"The town of {name} lost {string.Join(", ", dead)}");
        Close(cave, raid, held ? RaidEnd.Beaten : RaidEnd.Plundered, dead.Count, now);
    }

    static void Plunder(Cave cave, double share)
    {
        for (int g = 0; g < TownEconomy.Kinds; g++) TownEconomy.Add(cave, (Good)g, -share * TownEconomy.Has(cave, (Good)g));
        cave.Growth.Armory.Lose(share);
    }

    static void Close(Cave cave, Raid raid, RaidEnd end, int dead, double now)
    {
        var d = cave.Growth.Defence;
        d.Past.Insert(0, new(now, raid.Who, end, dead));
        if (d.Past.Count > Defences.MostPast) d.Past.RemoveAt(Defences.MostPast);
        d.Count++;
        d.Coming = null;
        var dice = new Random(unchecked(cave.Seed * 271 + d.Count * 7919));
        d.Due = now + (cave.Colony is null ? 144 : 168 / (1 + cave.Growth.Folk.Count / 40.0)) * (0.7 + 0.6 * dice.NextDouble());
        cave.Growth.Stamp++;
    }

    #region Those who want to be paid

    const double Patience = 3; // hours they wait for an answer

    internal static string Asked(Raid raid) => raid.Kind switch { Toll.Food => $"{raid.Price} meals", Toll.Iron => $"{raid.Price} Iron Plates", _ => $"c.{raid.Price}" };

    /// Who speaks for them: the first of them who stands.
    static (CharacterId Id, CharacterCold Cold, Vector3 At)? Speaker(World world, Platoon[] host) =>
        host.Where(p => p.State == PlatoonState.Loaded).SelectMany(p => Members(world, p)).Where(m => CanWalk(m.Cold)).Select(m => ((CharacterId, CharacterCold, Vector3)?)m).FirstOrDefault();

    internal static CharacterId SpeakerOf(World world, Cave cave) => cave.Growth.Defence.Coming is { Asking: true, Speaker: var who } && world.Characters.TryResolveNext(who, out _) ? who : CharacterId.None;

    /// They stand in front of the mouth and harm nobody, until they have an answer, are attacked or lose their patience.
    static void Parley(World world, Cave cave, PopulationSystem population, string mod, Raid raid, int clan, Platoon[] host, double now, string name, Action<int, string> notice)
    {
        if (host.Length == 0)
        {
            raid.Here = raid.Asking = false; // they were not there yet
            return;
        }
        if (population.Data.FactionIndex(Residents.TownFaction) is >= 0 and var calm) foreach (var p in host) if (p.State == PlatoonState.Loaded) Side(world, population.Data, p, calm);
        var all = host.Where(p => p.State == PlatoonState.Loaded).SelectMany(p => Members(world, p)).ToArray();
        if (all.Any(m => !CanWalk(m.Cold) || m.Cold.InCombat) || now >= raid.Until)
        {
            TurnOn(world, population, raid, host);
            if (!raid.Asking) notice(clan, $"{raid.Who} attack the town of {name}");
            return;
        }
        if (Speaker(world, host) is not { } leader) return;
        raid.Speaker = leader.Id;
        var side = new Vector2(-cave.Forward.Y, cave.Forward.X);
        for (int i = 0; i < all.Length; i++)
        {
            var (id, cold, at) = all[i];
            var to = cave.Mouth - cave.Forward * (id == leader.Id ? 55 : 85 + i / 5 * 22) + side * (id == leader.Id ? 0 : (i % 5 - 2) * 20);
            if (cold.Running?.Row != TaskType.MoveCusOrdered && Vector2.DistanceSquared(Map(at), to) > 25 * 25 && Ground(world, to) is { } goal) world.GiveOrder(id, TaskType.MoveCusOrdered, point: goal);
        }
        TownGuides.Hear(world, leader.Id, Collectors.Talk);
        if (raid.Greeted) return;
        foreach (var p in Players(world))
            if (p.Faction == clan && Vector3.DistanceSquared(p.At, leader.At) < 200 * 200)
            {
                raid.Greeted = true;
                for (int s = 0; s < world.Characters.HighWater; s++)
                    if (world.Characters.Next[s].Alive && world.Characters.Next[s].Position == p.At)
                    {
                        Rumours.Say(world, leader.Id, world.Characters.IdOf(s), $"{Asked(raid)}, and {name} sleeps well tonight. Come here and let us talk.", free: false);
                        return;
                    }
            }
    }

    /// The squads of the game come with the faction their template names, whatever they were asked for with.
    static void Side(World world, PopulationData data, Platoon p, int faction)
    {
        if (world.Squads.Find(p.SquadId) is { } squad && squad.Faction != faction) Defection.DefectSquad(world, data, p.SquadId, faction);
        if (p.Faction != faction) p.SetFaction(faction);
    }

    /// The talking is over. They are the same people; only now everybody knows whose they are.
    static void TurnOn(World world, PopulationSystem population, Raid raid, Platoon[] host)
    {
        int faction = population.Data.FactionIndex(raid.Faction);
        if (faction < 0) return;
        (raid.Asking, raid.At) = (false, world.GameHours);
        if (!host.Any(p => p.State == PlatoonState.Loaded))
        {
            // Still on the road: they come all the same, and not to talk.
            foreach (var p in host) population.DespawnPlatoon(world, p.Id);
            (raid.Here, raid.Price) = (false, 0);
            return;
        }
        foreach (var p in host) Side(world, population.Data, p, faction);
    }

    static void SendOff(World world, Cave cave, string mod, Platoon[] host)
    {
        foreach (var p in host)
        {
            if (p.State == PlatoonState.Loaded && Roadside(world, cave, 320) is { } road)
                foreach (var m in Members(world, p).ToArray()) if (CanWalk(m.Cold)) world.GiveOrder(m.Id, TaskType.MoveCusOrdered, point: road);
            Release(world, p, mod);
        }
    }

    /// Pays them, talks them down once, or sends them away. They can be paid by a word sent ahead as well.
    static void Settle(World world, Cave cave, PopulationSystem population, string mod, Meitou.Simulation.Player.PlayerFaction clan, ColonyDo what, CharacterId by, Action<string> say)
    {
        if (cave.Growth.Defence.Coming is not { Told: true, Price: > 0 } raid || raid.Here && !raid.Asking || what != ColonyDo.PayOff && !raid.Asking) return;
        var host = Host(world, cave, mod);
        var leader = raid.Asking ? Speaker(world, host) : null;
        void Answer(string line) { if (leader is { } who) Rumours.Say(world, who.Id, by, line, free: false); else say(line); }
        if (what == ColonyDo.Refuse)
        {
            Answer("Then we take it.");
            TurnOn(world, population, raid, host);
            return;
        }
        if (what == ColonyDo.Haggle)
        {
            if (raid.Haggled)
            {
                Answer("You heard the price.");
                return;
            }
            raid.Haggled = true;
            // Nobody fights for the last cat against those who would beat them.
            if (Might(world, cave) >= Threat(raid))
            {
                raid.Price = Math.Max(1, raid.Price / 2);
                Answer($"You have more blades here than I was told. {Asked(raid)}, and we were never here.");
            }
            else Answer("I count your guards, and I count mine. The price stays.");
            cave.Growth.Stamp++;
            return;
        }
        if (raid.Kind == Toll.Cats ? clan.Money < raid.Price : TownEconomy.Has(cave, raid.Kind == Toll.Food ? Good.Food : Good.Iron) < raid.Price)
        {
            Answer(raid.Kind == Toll.Cats ? "You cannot pay for it." : "Your stores do not hold that much.");
            return;
        }
        if (raid.Kind == Toll.Cats) clan.Money -= raid.Price;
        else TownEconomy.Add(cave, raid.Kind == Toll.Food ? Good.Food : Good.Iron, -raid.Price);
        if (leader is not null) Answer("Always a pleasure. Until next time.");
        say($"{raid.Who} took {Asked(raid)} and leave {TownCouncil.TownName(cave)} alone");
        SendOff(world, cave, mod, host);
        Close(cave, raid, RaidEnd.Paid, 0, world.GameHours);
    }

    #endregion

    /// Those who came for a town that is no more go their own way.
    static void Dismiss(World world, Cave cave, string mod)
    {
        foreach (var p in Host(world, cave, mod)) Release(world, p, mod);
    }

    /// Whoever needs a weapon or a pickaxe for their work fetches it from the store of the town, and brings it back when they change trades.
    static void Outfit(Cave cave, PopulationData data, int number, Townsman one, CharacterCold cold)
    {
        if (cold.Inventory is not { } bag) return;
        var (store, arms) = (cave.Growth.Armory, cave.Growth.Defence.Arms);
        var weapon = bag.All().FirstOrDefault(Armory.IsWeapon);
        if (one is { Job: Job.Guard, Grown: >= 1 })
        {
            if (weapon is null && store.Take(data, false, one.Of(Vocation.Archer) > one.Of(Vocation.Warrior)) is { } blade)
            {
                if (InventoryCommands.TryEquip(bag, blade, cold) || bag.Add(blade))
                {
                    weapon = blade;
                    Armory.Hands(data, cold);
                }
                else store.Put(blade);
            }
            if (weapon is null) arms.Remove(number); else arms.Add(number);
            if (weapon is { Type: Meitou.Data.Fcs.FcsRecordType.Crossbow }) Armory.Bolts(cave, data, bag, weapon);
        }
        else if (arms.Remove(number) && weapon is not null && store.Put(weapon))
        {
            bag.Remove(weapon);
            Armory.Hands(data, cold);
        }
        var pickaxe = Pickaxe.CarriedBy(cold);
        if (one.Job == Job.Digger && one.Grown >= 1)
        {
            if (pickaxe is null && store.Take(data, true) is { } fresh && !bag.Add(fresh)) store.Put(fresh);
        }
        else if (pickaxe is not null && store.Put(pickaxe)) bag.RemoveOne(pickaxe);
    }

    /// What the town gave somebody who goes away stays there.
    static void HandBack(World world, Cave cave, string mod, int number)
    {
        bool armed = cave.Growth.Defence.Arms.Remove(number);
        if (world.Platoons.FindByTag(mod, OwnTag(cave, number)) is not { State: PlatoonState.Loaded } p) return;
        foreach (var m in Members(world, p).ToArray())
            if (m.Cold.Inventory is { } bag)
            {
                foreach (var item in bag.All().Where(i => armed && Armory.IsWeapon(i) || i.Record == Pickaxe.Item).ToArray()) if (cave.Growth.Armory.Put(item)) bag.RemoveOne(item);
                if (armed && world.SystemOf<PopulationSystem>() is { Data: var data }) Armory.Hands(data, m.Cold);
            }
    }

    /// Goes for the closest enemy in sight: the raiders, and whoever else is hostile to the town.
    static bool Fight(World world, Cave cave, PopulationData data, string mod, CharacterId id, CharacterCold cold, Vector3 at)
    {
        if (cave.Growth.Defence.Coming is { Asking: true }) return false; // nobody strikes while they talk
        var table = world.Characters;
        var host = Host(world, cave, mod);
        bool shut = cave.Barred(world), inside = cave.Holds(at);
        (int Slot, float Far) best = (-1, 260 * 260);
        for (int s = 0; s < table.HighWater; s++)
        {
            if (!table.Next[s].Alive || Vector3.DistanceSquared(table.Next[s].Position, at) is var far && far >= best.Far) continue;
            if (table.Cold(s) is not { Medical: not { Incapacitated: true }, InSomething: Meitou.Simulation.Locks.HeldState.None } other || other.Faction == cold.Faction || other.Faction == cave.Colony?.Founder) continue;
            if (!Array.Exists(host, p => p.SquadId == other.SquadId) && !Hostile(data, cold.Faction, other.Faction) || !world.Walkability.LineOfSight(at, table.Next[s].Position)) continue;
            if (shut && cave.Holds(table.Next[s].Position) != inside) continue; // not through the gate
            best = (s, far);
        }
        return best.Slot >= 0 && world.GiveOrder(id, TaskType.FocusedMeleeAttack, table.IdOf(best.Slot)).CanRun;
    }
}
