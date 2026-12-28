using System.Numerics;
using Meitou.Data.Characters;
using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Items;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Population;

namespace Excavation;

/// Why no skeleton can be built.
enum FrameLack : byte { None, Room, Study, Busy, Bed, Goods }

/// What sets the peoples of a town apart: skeletons do not rest and are built, not born; hivers follow a prince.
static class Peoples
{
    internal const int FrameIron = 20, FrameMaterials = 4;
    internal const double FrameHours = 240; // of one ordinary technician
    internal const float Tireless = 1.3f; // what working through the night adds to a skeleton's day
    const float MostNew = 15; // what one just built can do; all the rest it has to learn
    const double Called = 0.2, SoldierShare = 0.2, PrinceShare = 0.25; // a day; of those called; of those who ask while the hive has none

    internal static bool IsSkeleton(string race) => race == Townsfolk.Skeleton;

    /// By day everybody is at work, and skeletons at night as well.
    internal static bool AtWork(string race, float hour, int from, int to) => IsSkeleton(race) || hour >= from && hour < to;

    static bool Full(Cave cave) => cave.Colony is not { } own || cave.Growth.Folk.Count >= Math.Min(TownLife.MostPeople, own.Beds);

    internal static FrameLack Lack(Cave cave) => cave.Growth.Rooms(RoomUse.Machines) == 0 ? FrameLack.Room : !TownStudies.Knows(cave, Study.Assembly) ? FrameLack.Study
        : cave.Growth.FrameLeft > 0 ? FrameLack.Busy : Full(cave) ? FrameLack.Bed
        : TownEconomy.Has(cave, Good.Iron) < FrameIron || TownEconomy.Has(cave, Good.Materials) < FrameMaterials ? FrameLack.Goods : FrameLack.None;

    internal static bool Build(Cave cave)
    {
        if (cave.Colony is null || Lack(cave) != FrameLack.None) return false;
        TownEconomy.Add(cave, Good.Iron, -FrameIron);
        TownEconomy.Add(cave, Good.Materials, -FrameMaterials);
        cave.Growth.FrameLeft = FrameHours;
        return true;
    }

    /// An hour of the technicians at it. One that is ready waits for a place to sleep.
    internal static void Hour(Cave cave)
    {
        var town = cave.Growth;
        if (town.FrameLeft <= 0 || cave.Colony is not { } colony) return;
        town.FrameLeft = Math.Max(0.01, town.FrameLeft - TownLevels.Worth(cave, RoomUse.Machines));
        if (town.FrameLeft > 0.01 || Full(cave)) return;
        town.FrameLeft = 0;
        var one = Add(cave, Townsfolk.Skeleton);
        for (int i = 0; i < Townsman.Vocations; i++) one.Skill[i] = Math.Min(one.Skill[i], MostNew);
        colony.News.Add($"{one.Name} was built in {colony.Name}");
    }

    static Townsman Add(Cave cave, string race)
    {
        int number = ++cave.Growth.LastFolk;
        return cave.Growth.Folk[number] = Townsfolk.Born(cave.Seed, number, "home-own", race);
    }

    // Seeds that differ by an even step can miss for ever, so they are mixed.
    static Random Dice(Cave cave, string what, int number) => new(unchecked((int)Rng.StableHash($"{what} {cave.Seed} {number}")));

    static Townsman? PrinceOf(Cave cave) => cave.Growth.Rooms(RoomUse.Hive) == 0 ? null : cave.Growth.Folk.Values.FirstOrDefault(o => o.Race == Townsfolk.Prince);

    /// Now and then a hiver without a hive follows the call of a prince who has one.
    internal static void Day(Cave cave)
    {
        if (cave.Colony is not { } colony || PrinceOf(cave) is not { } prince || Full(cave) || cave.Growth.Hungry > 0
            || TownEconomy.Has(cave, Good.Food) < 3 * (cave.Growth.Folk.Count + 1)) return;
        var dice = Dice(cave, "called", (int)Math.Floor((cave.Growth.Counted ?? 0) / 24));
        if (dice.NextDouble() >= Called) return;
        var one = Add(cave, dice.NextDouble() < SoldierShare ? Townsfolk.Soldier : Townsfolk.Worker);
        colony.News.Add($"{one.Name} followed {prince.Name} to the hive of {colony.Name}");
    }

    /// Whether the next one who asks is a prince: only where a hive waits for one.
    internal static bool PrinceComes(Cave cave, int number) => cave.Growth.Rooms(RoomUse.Hive) > 0 && PrinceOf(cave) is null
        && Dice(cave, "prince", number).NextDouble() < PrinceShare;
}

/// Somebody with wounds. Robot: only a repair kit helps.
readonly record struct Hurt(CharacterId Who, Vector3 At, bool Robot);

static partial class TownLife
{
    const string Bandages = "209-gamedata.base", Repairs = "18020-gamedata.base";

    static bool Treating(CharacterCold cold) => cold.Running?.Row is TaskType.FirstAidOrder or TaskType.FirstAidRobot;

    /// Those of a town of players who need a hand, and nobody sees to yet.
    static List<Hurt> Wounded(World world, Cave cave, string mod)
    {
        var (all, seen) = (new List<Hurt>(), new HashSet<CharacterId>());
        foreach (int number in cave.Growth.Folk.Keys)
            if (world.Platoons.FindByTag(mod, OwnTag(cave, number)) is { State: PlatoonState.Loaded } p)
                foreach (var (id, cold, at) in Members(world, p))
                {
                    if (Treating(cold)) seen.Add(cold.TreatTarget);
                    if (cold is { Race: { } race, Medical: { Dead: false } body } && cold.CarriedBy.IsNone && body.NeedsAid(race, race.IsRobot)) all.Add(new(id, at, race.IsRobot));
                }
        all.RemoveAll(h => seen.Contains(h.Who));
        return all;
    }

    /// A medic looks after flesh with bandages out of the fabrics in store, a smith or a technician after skeletons with a plate of iron. The game does the rest.
    static bool Tends(World world, Cave cave, Colony colony, PopulationData data, Townsman one, CharacterId id, CharacterCold cold, Vector3 at)
    {
        if (Treating(cold)) return true;
        bool robots = one.Job is Job.Smith or Job.Technician;
        if (colony.Wounded.Count == 0 || one.Grown < 1 || !robots && one.Job != Job.Medic || cold.Inventory is not { } bag) return false;
        int next = -1;
        for (int i = 0; i < colony.Wounded.Count; i++)
            if (colony.Wounded[i].Robot == robots && (next < 0 || Vector3.DistanceSquared(colony.Wounded[i].At, at) < Vector3.DistanceSquared(colony.Wounded[next].At, at))) next = i;
        if (next < 0) return false;
        var (patient, good, kit) = (colony.Wounded[next].Who, robots ? Good.Iron : Good.Fabrics, robots ? Repairs : Bandages);
        bool paid = colony.Paid.GetValueOrDefault(patient) > world.Tick;
        if (!paid && TownEconomy.Has(cave, good) < 1) return false;
        if (!bag.All().Any(i => i.Record == kit) && (data.Items.Create(kit, 1) is not { } fresh || !bag.Add(fresh))) return false;
        if (!world.GiveOrder(id, robots ? TaskType.FirstAidRobot : TaskType.FirstAidOrder, patient).CanRun) return false;
        colony.Wounded.RemoveAt(next);
        if (paid) return true;
        TownEconomy.Add(cave, good, -1);
        colony.Paid[patient] = world.Tick + 3200; // one that was broken off costs nothing more
        return true;
    }

    static string FrameTag(Cave cave) => cave.Id + "/colony/frame";

    static BuildSite? RepairBed(World world, PopulationData data, Cave cave, Colony colony) => world.Buildings.All.FirstOrDefault(s => s.Owner == colony.Founder
        && s is { Complete: true, Destroyed: false, Stowed: false } && data.Db.Find(s.Record) is { } record && FixtureRegistry.BedFunctionOf(data.Db, record)?.GetInt("function") == 25 // skeletons only
        && IsInTown(cave, colony.Digs, s.Position));

    /// The skeleton being built, on a repair bed of the town: switched off, and with one more limb each fifth of the work. Without such a bed only the bar tells.
    static void ShowFrame(World world, Cave cave, Colony colony, PopulationSystem population, string mod, int people)
    {
        colony.Frame = null;
        var p = world.Platoons.FindByTag(mod, FrameTag(cave));
        double left = cave.Growth.FrameLeft;
        if (left <= 0)
        {
            if (p is not null) population.DespawnPlatoon(world, p.Id); // whoever it became has taken it over already
            return;
        }
        if (p is { State: PlatoonState.Unloaded }) return;
        if (RepairBed(world, population.Data, cave, colony) is not { } bed || world.Fixtures.OfBuilding(bed.Id).FirstOrDefault(f => f.Kind == FixtureKind.Bed) is not { } place)
        {
            if (p is not null) population.DespawnPlatoon(world, p.Id);
            return;
        }
        if (p is null)
        {
            // The bed takes the ground away under it, so it is brought in from the first free spot around.
            if (place.Occupants.Count > 0 || Enumerable.Range(0, 80).Select(i => Map(bed.Position) + (12 + i / 8 * 6) * new Vector2(MathF.Cos(i % 8 * MathF.PI / 4), MathF.Sin(i % 8 * MathF.PI / 4)))
                .Select(spot => world.Walkability.FloorNear(spot.X, spot.Y, bed.Position.Y, 14)).FirstOrDefault(spot => spot is { } free && IsInTown(cave, colony.Digs, free)) is not { } beside) return;
            Spawn(world, population, mod, FrameTag(cave), people, Residents.TownFolk, HomeOf(population.Data, cave), beside, 1, Townsfolk.Skeleton);
            return;
        }
        if (Members(world, p).Select(m => ((CharacterId Id, CharacterCold Cold)?)(m.Id, m.Cold)).FirstOrDefault() is not { } one || one.Cold.Medical is not { } body)
        {
            population.DespawnPlatoon(world, p.Id); // broken for good: they start with another body
            return;
        }
        one.Cold.Name = "Skeleton";
        if (!one.Cold.CarriedBy.IsNone) return;
        body.KnockOut(20); // longer than until the next turn, and short enough to get up soon when it is done
        if (one.Cold.Inventory is { } bag) foreach (var item in bag.All().ToArray()) bag.Remove(item);
        Limbs(world, population.Data, one.Id, body, Math.Min(4, (int)(5 * left / Peoples.FrameHours)));
        if (one.Cold.InSomething != HeldState.Bed && !world.Fixtures.EnterBed(world, one.Id, place)) return;
        colony.Frame = new(Job.Technician, new(bed.Position.X, bed.Position.Z), "medic");
    }

    /// Leaves it without that many limbs, the legs last to come.
    static void Limbs(World world, PopulationData data, CharacterId id, MedicalState body, int missing)
    {
        var limbs = body.Parts.Where(part => part.Template.LimbSlot >= 0).OrderByDescending(part => part.Template.LimbSlot).ToArray();
        for (int i = 0; i < limbs.Length; i++)
        {
            int slot = limbs[i].Template.LimbSlot;
            if (i < missing)
            {
                if (limbs[i].Limb == LimbState.Original) LimbSurgery.Amputate(world, data, id, slot, new() { BloodLoss = 0, Bleeding = 0, TreatedStump = true, DropLimb = false, Experience = false });
            }
            else if (limbs[i].Limb != LimbState.Original)
            {
                (limbs[i].Limb, limbs[i].Bandage) = (LimbState.Original, 0);
                limbs[i].Flesh = limbs[i].MaxHp;
                if (world.Characters.TryResolveNext(id, out int at)) world.Characters.LimbsChanged.Enqueue((at, slot, false));
            }
        }
    }

    /// The body on the bed becomes the new resident.
    static bool WakeFrame(World world, Cave cave, PopulationSystem population, string mod, int number)
    {
        if (world.Platoons.FindByTag(mod, FrameTag(cave)) is not { State: PlatoonState.Loaded } p || Members(world, p).Select(m => ((CharacterId Id, CharacterCold Cold)?)(m.Id, m.Cold)).FirstOrDefault() is not { } one
            || one.Cold.Medical is not { } body || !one.Cold.CarriedBy.IsNone) return false;
        Limbs(world, population.Data, one.Id, body, 0);
        p.ModTags[mod] = OwnTag(cave, number);
        return true;
    }
}
