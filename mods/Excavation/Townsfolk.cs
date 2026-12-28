using System.Numerics;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Simulation;
using Meitou.Simulation.Saving;

namespace Excavation;

/// What somebody has a bent for: a handful of the game's own skills that go together.
enum Vocation : byte { None, Builder, Artisan, Warrior, Archer, Scholar, Healer, Provider, Nimble }

/// What they do in the town.
enum Job : byte { None, Digger, Smith, Cook, Farmer, Guard, Trader, Medic, Scholar, Scout, HiveWorker, Trainer, Technician }

/// One of the people of a town. Whoever they were born as, they can learn anything: the origin only weighs in the gift they start with.
sealed class Townsman
{
    internal const int Vocations = 8;

    public string Post = "", Name = "", Race = "";
    public Job Job;
    /// The trade was chosen for them, and the town does not change it by itself.
    public bool Chosen;
    /// What they learn fast, a second thing they learn a little faster, and what they learn slowly.
    public Vocation Gift, Second, Weak;
    /// By vocation less one, 0 to 100: for a child what they will have once grown.
    public readonly float[] Skill = new float[Vocations];

    /// 0 at birth, 1 from the day they are grown. Sex: 1 a man, 2 a woman, 0 for neither or not known yet. The others are numbers in the same town, or 0.
    public float Grown = 1;
    public byte Sex;
    public int Father, Mother, Partner;

    public float Of(Vocation v) => v == Vocation.None ? 0 : Skill[(int)v - 1] * Families.Share(Grown);

    public void Write(BinaryWriter w)
    {
        w.Write(Post); w.Write(Name); w.Write(Race);
        w.Write((byte)Job); w.Write((byte)Gift); w.Write((byte)Second); w.Write((byte)Weak);
        w.Write(Chosen); w.Write(Grown); w.Write(Sex); w.Write(Father); w.Write(Mother); w.Write(Partner);
        foreach (float s in Skill) w.Write(s);
    }

    public static Townsman Read(BinaryReader r)
    {
        var one = new Townsman { Post = r.ReadString(), Name = r.ReadString(), Race = r.ReadString(), Job = Enum<Job>(r.ReadByte(), (byte)Job.Technician) };
        (one.Gift, one.Second, one.Weak) = (Talent(), Talent(), Talent());
        one.Chosen = r.ReadBoolean();
        (one.Grown, one.Sex, one.Father, one.Mother, one.Partner) = (r.ReadSingle(), r.ReadByte(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32());
        for (int i = 0; i < Vocations; i++) one.Skill[i] = r.ReadSingle();
        return one;

        Vocation Talent() => Enum<Vocation>(r.ReadByte(), (byte)Vocation.Nimble);
        static T Enum<T>(byte value, byte last) where T : struct, System.Enum =>
            value <= last ? (T)System.Enum.ToObject(typeof(T), value) : throw new InvalidDataException("Invalid resident of an underground town");
    }

    public void Hash(ref StateHasher h)
    {
        h.Add(Rng.StableHash(Post)); h.Add(Rng.StableHash(Name)); h.Add(Rng.StableHash(Race));
        h.Add((int)Job); h.Add((int)Gift); h.Add((int)Second); h.Add((int)Weak); h.Add(Chosen ? 1 : 0); h.Add(Grown); h.Add(Sex); h.Add(Father); h.Add(Mother); h.Add(Partner);
        foreach (float s in Skill) h.Add(s);
    }
}

/// Who the people of a town are and what their work is worth. All of it is counted once in a game day, seen or not.
static class Townsfolk
{
    const string Key = "excavation resident";
    const float Mastery = 40; // what one is good at becomes a gift
    const float DayGain = 1.2f, OriginWeight = 4, OriginPace = 1.25f;
    internal const int Few = 4; // with fewer known than this the town is taken for an ordinary one

    internal const string Shek = "5276-chareditor.mod", Skeleton = "17946-stick_people.mod", Worker = "18960-gamedata.base", Soldier = "18961-gamedata.base", Prince = "5346-stick_people.mod";

    /// How fast they get hungry, as in the game: skeletons never do.
    internal static double Appetite(string race) => race switch { Shek => 1.25, Skeleton => 0, Soldier => 0.6, Worker or Prince => 0.5, _ => 1 };

    /// Those who can go hungry. A skeleton neither starves nor leaves for want of food.
    internal static int[] WhoEat(Cave cave) => [.. cave.Growth.Folk.Where(f => Appetite(f.Value.Race) > 0).Select(f => f.Key)];

    /// Whether hunger has anybody left to take. Of a town where nobody has been met it is taken for granted.
    internal static bool AnyEats(Cave cave)
    {
        bool any = false;
        foreach (var one in cave.Growth.Folk.Values)
        {
            if (!one.Post.StartsWith("home-", StringComparison.Ordinal)) continue;
            if (Appetite(one.Race) > 0) return true;
            any = true;
        }
        return !any;
    }

    /// Whether anybody of that house of a town of others eats. Of those nobody knows yet it is taken for granted.
    internal static bool Eats(Cave cave, string post) => !cave.Growth.Folk.Values.Any(o => o.Post == post) || cave.Growth.Folk.Values.Any(o => o.Post == post && Appetite(o.Race) > 0);

    /// The room that is of their people alone, or a home for those who have none.
    internal static RoomUse PeopleOf(string race) => race switch
    {
        Worker or Soldier or Prince => RoomUse.Hive, Shek => RoomUse.Yard, Skeleton => RoomUse.Machines, _ => RoomUse.Home,
    };

    /// Who comes to live in such a room. Null where anybody does.
    internal static string? RaceFor(RoomUse use) => use switch { RoomUse.Hive => Worker, RoomUse.Yard => Shek, RoomUse.Machines => Skeleton, _ => null };

    internal static Vocation Origin(string race) => race switch
    {
        Shek or Soldier => Vocation.Warrior, Skeleton => Vocation.Artisan, Worker or Prince => Vocation.Provider, _ => Vocation.None,
    };

    internal static Vocation Needs(Job job) => job switch
    {
        Job.Digger => Vocation.Builder, Job.Smith or Job.Technician => Vocation.Artisan, Job.Cook or Job.Farmer or Job.HiveWorker => Vocation.Provider, Job.Guard or Job.Trainer => Vocation.Warrior,
        Job.Medic => Vocation.Healer, Job.Scholar => Vocation.Scholar, Job.Trader or Job.Scout => Vocation.Nimble, _ => Vocation.None,
    };

    /// The skills of the game that are behind each vocation.
    internal static StatsEnumerated[] Stats(Vocation v) => v switch
    {
        Vocation.Builder => [StatsEnumerated.Labouring, StatsEnumerated.Strength, StatsEnumerated.Engineering],
        Vocation.Artisan => [StatsEnumerated.SmithingWeapon, StatsEnumerated.SmithingArmour, StatsEnumerated.SmithingBow, StatsEnumerated.Robotics],
        Vocation.Warrior => [StatsEnumerated.MeleeAttack, StatsEnumerated.MeleeDefence, StatsEnumerated.Toughness, StatsEnumerated.Strength],
        Vocation.Archer => [StatsEnumerated.Crossbows, StatsEnumerated.FriendlyFire, StatsEnumerated.Turrets, StatsEnumerated.Perception],
        Vocation.Scholar => [StatsEnumerated.Science, StatsEnumerated.Engineering, StatsEnumerated.Robotics],
        Vocation.Healer => [StatsEnumerated.Medic, StatsEnumerated.Dexterity],
        Vocation.Provider => [StatsEnumerated.Farming, StatsEnumerated.Cooking],
        Vocation.Nimble => [StatsEnumerated.Stealth, StatsEnumerated.Thieving, StatsEnumerated.Athletics, StatsEnumerated.Dexterity],
        _ => [],
    };

    static readonly string[] Names =
    [
        "Ash", "Bram", "Cael", "Dorn", "Edda", "Farro", "Gant", "Hesk", "Ilsa", "Jorun", "Kael", "Lume", "Marn", "Nessa", "Orrin", "Pell",
        "Quill", "Rook", "Sable", "Tarn", "Ulla", "Vex", "Wren", "Yara", "Zeph", "Brisk", "Cinder", "Dusk", "Ember", "Flint", "Grit", "Hollow",
        "Iron", "Jasper", "Knot", "Loam", "Moss", "Nail", "Ochre", "Pike", "Quarry", "Rust", "Slate", "Thorn", "Umber", "Vale", "Whet", "Yarrow",
    ];

    internal static string NameOf(int number) => Names[(number & 0x7fffffff) % Names.Length];

    internal static float Pace(Townsman one, Vocation v) => (one.Gift == v ? 1.5f : one.Second == v ? 1.25f : one.Weak == v ? 0.7f : 1) * (Origin(one.Race) == v ? OriginPace : 1);

    /// The room where a trade is done. Diggers and those at the door have none.
    internal static RoomUse? RoomFor(Job job) => job switch
    {
        Job.Smith => RoomUse.Workshop, Job.Scholar => RoomUse.Study, Job.Trader => RoomUse.Shop, Job.Cook or Job.Farmer or Job.Medic => RoomUse.Home,
        Job.HiveWorker => RoomUse.Hive, Job.Trainer => RoomUse.Yard, Job.Technician => RoomUse.Machines, _ => null,
    };

    /// Everybody can take up any trade; those of a people take its room, and somebody of that people.
    internal static bool CanWork(Cave cave, Townsman one, Job job) => job is > Job.None and <= Job.Technician && (one.Grown >= 1 || Families.PhaseOf(one) == Phase.Youth && Families.CanLearn(job)) && (job < Job.HiveWorker
        || Array.Find(TownLevels.Peoples, u => TownLevels.Work(u) == job) is var use && PeopleOf(one.Race) == use && (one.Job == job || cave.Growth.Folk.Values.Count(o => o.Job == job) < TownLevels.Places(cave, use)));

    /// Somebody who lived elsewhere until now, as the game knows them.
    internal static Townsman Known(int seed, int number, CharacterCold cold)
    {
        var one = Born(seed, number, "home-own", cold.Race?.StringId ?? "");
        one.Name = cold.Name;
        one.Sex = PeopleOf(one.Race) is RoomUse.Hive or RoomUse.Machines || cold.Appearance?.Loadout is not { } kit ? (byte)0 : kit.Female ? (byte)2 : (byte)1;
        if (cold.Stats is not { } stats) return one;
        for (int i = 0; i < Townsman.Vocations; i++) one.Skill[i] = Math.Clamp(Stats((Vocation)(i + 1)).Average(s => stats[s]), 0, 100);
        var best = (Vocation)(1 + Array.IndexOf(one.Skill, one.Skill.Max()));
        if (one.Of(best) >= Mastery) one.Gift = best; // what they are good at is what they are for
        if (one.Second == one.Gift) one.Second = Vocation.None;
        if (one.Weak == one.Gift) one.Weak = Vocation.None;
        return one;
    }

    /// Somebody the town has not known before.
    internal static Townsman Born(int seed, int id, string post, string race)
    {
        var dice = new Random(unchecked(seed * 31 + id * 7919 + 15485863));
        var one = new Townsman { Post = post, Race = race, Name = Names[dice.Next(Names.Length)] };
        var origin = Origin(race);
        one.Gift = Draw(Vocation.None, origin);
        if (dice.NextDouble() < 0.35) one.Second = Draw(one.Gift, origin);
        if (dice.NextDouble() < 0.4) do one.Weak = Draw(one.Gift, Vocation.None); while (one.Weak == one.Second);
        for (int i = 0; i < Townsman.Vocations; i++)
        {
            var v = (Vocation)(i + 1);
            one.Skill[i] = dice.Next(5, 21) + (one.Gift == v ? dice.Next(12, 26) : one.Second == v ? 8 : 0) + (origin == v ? 5 : 0);
        }
        return one;

        Vocation Draw(Vocation not, Vocation heavy)
        {
            double all = Enumerable.Range(1, Townsman.Vocations).Sum(v => Weight((Vocation)v)), at = dice.NextDouble() * all;
            for (int v = 1; v <= Townsman.Vocations; v++) if ((at -= Weight((Vocation)v)) < 0) return (Vocation)v;
            return not == Vocation.Nimble ? Vocation.Builder : Vocation.Nimble;

            double Weight(Vocation v) => v == not ? 0 : v == heavy ? OriginWeight : 1;
        }
    }

    #region What their work is worth

    /// For how many people one of them is enough.
    static float Ratio(Job job) => job switch { Job.Farmer => 8, Job.Digger => 10, Job.Guard => 6, Job.Trader => 15, Job.Medic => 25, _ => 20 };

    internal static float Worth(Townsman one) => (0.65f + one.Of(Needs(one.Job)) / 100) * (Peoples.IsSkeleton(one.Race) ? Peoples.Tireless : 1);

    /// How well a trade is looked after: 0 by nobody, 1 as in an ordinary town, 1.5 at the very best.
    internal static float Cover(Cave cave, Job job)
    {
        var folk = cave.Growth.Folk;
        if (cave.Colony is not null) return folk.Count == 0 ? 0 : Math.Min(1.5f, folk.Values.Where(o => o.Job == job).Sum(Worth) * Ratio(job) / folk.Count); // everybody is known there
        if (folk.Count < Few) return 1;
        float sum = 0;
        int grown = 0;
        foreach (var one in folk.Values)
        {
            if (one.Grown >= 1) grown++;
            if (one.Job == job) sum += Worth(one);
        }
        return Math.Min(1.5f, sum * Ratio(job) / Math.Max(grown, 1));
    }

    /// How many ordinary workers a trade is worth. A town nobody knows yet has the usual number.
    internal static double Hands(Cave cave, Job job)
    {
        var folk = cave.Growth.Folk;
        return folk.Count < Few && cave.Colony is null ? cave.Growth.People / (double)Ratio(job) : folk.Values.Where(o => o.Job == job).Sum(Worth);
    }

    /// Whoever can be given any work. Guards and traders were hired for theirs.
    static bool Free(Townsman one) => !one.Chosen && one.Grown >= 1 && (one.Post.StartsWith("home-", StringComparison.Ordinal) || one.Post.StartsWith("room-", StringComparison.Ordinal));

    static readonly Job[] Trades = [Job.Farmer, Job.Cook, Job.Smith, Job.Digger, Job.Trader, Job.Scout, Job.Medic, Job.Scholar];

    /// Each trade that is short of hands gets the one with the most to give to it.
    internal static void Assign(Cave cave, int swaps = 1)
    {
        var folk = cave.Growth.Folk;
        while (true)
        {
            var idle = folk.Values.Where(o => o.Job == Job.None && Free(o)).ToList();
            if (idle.Count == 0) break;
            var want = Trades.Where(j => folk.Values.All(o => o.Job != j)).DefaultIfEmpty(Trades.MinBy(j => Raw(folk, j))).First();
            var best = idle.MaxBy(o => o.Of(Needs(want)) * Pace(o, Needs(want)))!;
            best.Job = want;
        }
        // Food before all else: with too few farmers somebody of the best-manned trade changes over, one a day.
        if (folk.Count >= Few && Raw(folk, Job.Farmer) < 0.8f && Trades.Skip(1).MaxBy(j => Raw(folk, j)) is var rich && Raw(folk, rich) > 1.2f
            && folk.Values.Where(o => o.Job == rich && Free(o)).MaxBy(o => o.Of(Vocation.Provider)) is { } helper) helper.Job = Job.Farmer;

        // Those of a people with a room of their own work there, the best first, and go back to other work when it is no more.
        foreach (var use in TownLevels.Peoples)
        {
            var (work, places) = (TownLevels.Work(use), TownLevels.Places(cave, use));
            var there = folk.Values.Where(o => o.Job == work).ToList();
            foreach (var extra in there.Where(Free).Skip(places)) extra.Job = Job.Digger;
            for (int left = places - there.Count; left > 0 && folk.Values.Where(o => PeopleOf(o.Race) == use && o.Job != work && Free(o)).MaxBy(o => Suits(o, work)) is { } best; left--) best.Job = work;
        }
        // And two who would both, taken together, do better at the work of the other trade places.
        for (var free = folk.Values.Where(o => Trades.Contains(o.Job) && Free(o)).ToArray(); swaps > 0; swaps--)
        {
            (Townsman A, Townsman B, float More) best = (null!, null!, 5);
            for (int a = 0; a < free.Length; a++)
                for (int b = a + 1; b < free.Length; b++)
                    if (free[a].Job != free[b].Job && Suits(free[a], free[b].Job) + Suits(free[b], free[a].Job) - Suits(free[a], free[a].Job) - Suits(free[b], free[b].Job) is var more && more > best.More)
                        best = (free[a], free[b], more);
            if (best.A is null) break;
            (best.A.Job, best.B.Job) = (best.B.Job, best.A.Job);
        }

        static float Suits(Townsman one, Job job) => one.Of(Needs(job)) * Pace(one, Needs(job));

        static float Raw(SortedDictionary<int, Townsman> folk, Job job) => folk.Values.Where(o => o.Job == job).Sum(Worth) * Ratio(job) / folk.Count;
    }

    /// A day of work teaches. Returns whether anything changed.
    internal static void Day(Cave cave)
    {
        if (cave.Growth.Folk.Count == 0) return;
        Assign(cave);
        float school = 0.8f + 0.2f * Cover(cave, Job.Scholar);
        float drilled = (float)(1 + 0.1 * TownLevels.Extra(cave, RoomUse.Guards) + 0.3 * Math.Min(3, TownLevels.Worth(cave, RoomUse.Yard)));
        foreach (var one in cave.Growth.Folk.Values)
        {
            var v = Needs(one.Job);
            if (v == Vocation.None) continue;
            float drill = one.Job == Job.Guard ? (float)TownStudies.With(cave, Study.Drill, 2) * drilled : 1;
            Learn(one, v, school * drill);
            if (one.Job == Job.Guard) Learn(one, Vocation.Archer, school * drill * 0.5f);
            // A shek who studies long enough is a scholar, and so may be the children.
            if (one.Of(v) >= Mastery && one.Gift != v && one.Second != v)
            {
                one.Second = v;
                if (one.Weak == v) one.Weak = Vocation.None;
            }
        }
        cave.Growth.Stamp++;
    }

    static void Learn(Townsman one, Vocation v, float rate)
    {
        float has = one.Skill[(int)v - 1], left = 1 - has / 100;
        one.Skill[(int)v - 1] = Math.Min(100, has + DayGain * rate * Pace(one, v) * left * left);
    }

    #endregion

    /// Those of a post who are there, each with the one of the list they are.
    internal static void Meet(World world, Cave cave, string post, bool guard, bool trader, (CharacterId Id, CharacterCold Cold)[] there, bool children)
    {
        var town = cave.Growth;
        var mine = town.Folk.Where(f => f.Value.Post == post).Select(f => f.Key).ToList();
        var fresh = new List<(CharacterId Id, CharacterCold Cold)>();
        foreach (var (id, cold) in there)
        {
            if (world.SaveFields.Int(id, CharacterSaveRecord.Orders, Key) is { } known && mine.Remove(known)) Teach(town.Folk[known], cold);
            else fresh.Add((id, cold));
        }
        foreach (var (id, cold) in fresh)
        {
            int number;
            if (mine.Count > 0)
            {
                number = mine[0]; // the game made them anew: the same people in other bodies
                mine.RemoveAt(0);
            }
            else
            {
                number = ++town.LastFolk;
                var one = town.Folk[number] = Born(cave.Seed, number, post, cold.Race?.StringId ?? "");
                if (guard) one.Job = Job.Guard;
                if (trader) one.Job = Job.Trader;
                if (children && !guard && !trader) one.Grown = Families.Young(cave, number, post, one);
            }
            world.SaveFields.SetInt(id, CharacterSaveRecord.Orders, Key, number);
            if (!trader) cold.Name = town.Folk[number].Name;
            Teach(town.Folk[number], cold);
            town.Stamp++;
        }
        if (world.SystemOf<Meitou.Simulation.Population.PopulationSystem>() is { Data: var data })
            foreach (var (id, cold) in there)
                if (world.SaveFields.Int(id, CharacterSaveRecord.Orders, Key) is { } who && town.Folk.TryGetValue(who, out var one) && (one.Grown < 1 || !Stature.IsGrown(cold)))
                    Families.Dress(world, data, id, cold, one.Grown);
        foreach (int gone in mine)
        {
            town.Folk.Remove(gone); // dead, or taken away
            town.Stamp++;
        }
        if (fresh.Count > 0) Assign(cave, 8); // while they get to know each other
    }

    /// What they learned shows in the game's own skills.
    internal static void Teach(Townsman one, CharacterCold cold)
    {
        if (cold.Stats is not { } stats) return;
        for (int i = 1; i <= Townsman.Vocations; i++)
        {
            float level = one.Of((Vocation)i);
            foreach (var stat in Stats((Vocation)i)) if (stats[stat] < level) stats[stat] = level;
        }
    }

    /// A family went away or was replaced by another.
    internal static void Forget(Cave cave, string post)
    {
        foreach (int gone in cave.Growth.Folk.Where(f => f.Value.Post == post).Select(f => f.Key).ToArray()) cave.Growth.Folk.Remove(gone);
        cave.Growth.Stamp++;
    }

    internal static Job? JobOf(World world, Cave cave, CharacterId id) =>
        world.SaveFields.Int(id, CharacterSaveRecord.Orders, Key) is { } known && cave.Growth.Folk.TryGetValue(known, out var one) ? one.Job : null;

    #region Where they work

    /// The furniture a trade works at.
    static string[] Tools(Job job) => job switch
    {
        Job.Smith => [TownFurnishing.Workbench, TownFurnishing.Rack], Job.Cook => [Residents.Campfire], Job.Farmer or Job.HiveWorker => [TownFurnishing.Barrels], Job.Technician => [TownFurnishing.Workbench], Job.Trainer => [TownFurnishing.Rack],
        Job.Trader => [TownFurnishing.Stall, TownFurnishing.Boxes], Job.Medic => [Residents.Bed], Job.Scholar => [TownFurnishing.Table, TownFurnishing.Bench],
        Job.Digger => [TownFurnishing.Boxes, TownFurnishing.Rack], _ => [],
    };

    /// Where somebody works by day. Null where the town has nothing for that trade.
    internal static Vector2? Workplace(World world, Cave cave, Job job, int who)
    {
        if (cave.Works is not { } works || works.Count != cave.Furniture.Count)
        {
            var spots = new Dictionary<Job, Vector2[]>();
            var pieces = cave.Furniture.Select(id => world.Buildings.Find(id)).Where(p => p is not null).Select(p => p!).ToArray();
            for (var j = Job.Digger; j <= Job.Technician; j++)
            {
                string[] tools = Tools(j);
                spots[j] = [.. pieces.Where(p => tools.Contains(p.Record)).Select(p => new Vector2(p.Position.X, p.Position.Z)).Where(p => cave.Clearance(p.X, p.Y) > 0)];
            }
            cave.Works = works = (cave.Furniture.Count, spots);
        }
        return works.Spots.TryGetValue(job, out var all) && all.Length > 0 ? all[(who & 0x7fffffff) % all.Length] : null;
    }

    #endregion
}
