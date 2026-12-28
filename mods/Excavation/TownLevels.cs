namespace Excavation;

/// How far a town has come: its rooms are improved one at a time with goods and work, and what they are worth together is the level of the town.
/// From the third level on it can dig a room for a people of its own, if enough of them live there.
static class TownLevels
{
    internal const int MostRoom = 3, MostTown = 5, PeopleLevel = 3, PeopleNeeded = 3;
    static readonly int[] Steps = [0, 3, 6, 10, 15];

    internal static readonly RoomUse[] Peoples = [RoomUse.Hive, RoomUse.Yard, RoomUse.Machines];

    internal static bool ForPeople(RoomUse use) => use >= RoomUse.Hive;

    internal static int Of(Cave cave, string room) => 1 + cave.Growth.Levels.GetValueOrDefault(room);

    /// The levels past the first of all the rooms of that use.
    internal static int Extra(Cave cave, RoomUse use)
    {
        int all = 0;
        foreach (var (id, what) in cave.Growth.Ready) if (what == use) all += Of(cave, id) - 1;
        return all;
    }

    /// A finished room counts by its level, and three studies as much as one level.
    internal static int Points(Cave cave)
    {
        int all = 0;
        foreach (var (id, _) in cave.Growth.Ready) all += Of(cave, id);
        for (int s = 0, known = 0; s < TownStudies.Count; s++) if (TownStudies.Knows(cave, (Study)s) && ++known % 3 == 0) all++;
        return all;
    }

    internal static int Town(int points)
    {
        int level = 1;
        while (level < MostTown && points >= Steps[level]) level++;
        return level;
    }

    /// The points the next level takes, or 0 at the last one.
    internal static int Next(int points) => Town(points) is < MostTown and var level ? Steps[level] : 0;

    internal static int Town(Cave cave) => Town(Points(cave));

    #region Improving a room

    /// To get to the next level: goods, and hours of work.
    internal static (int Materials, int Iron, int Hours) Cost(int level) => (4 * level, 2 * level, 48 * level);

    /// Why a room cannot be improved now.
    internal static RoomLack Lack(Cave cave, string room)
    {
        int level = Of(cave, room);
        return level >= MostRoom ? RoomLack.Best : cave.Growth.Improving is not null ? RoomLack.Busy : level > Town(cave) ? RoomLack.Town
            : cave.Growth.Hungry > 0 || cave.Growth.Away > 0 ? RoomLack.Hungry
            : Cost(level) is var cost && (TownEconomy.Has(cave, Good.Materials) < cost.Materials || TownEconomy.Has(cave, Good.Iron) < cost.Iron) ? RoomLack.Goods : RoomLack.None;
    }

    internal static bool Improve(Cave cave, string room)
    {
        if (!cave.Growth.Ready.Exists(r => r.Id == room) || Lack(cave, room) != RoomLack.None) return false;
        var cost = Cost(Of(cave, room));
        TownEconomy.Add(cave, Good.Materials, -cost.Materials);
        TownEconomy.Add(cave, Good.Iron, -cost.Iron);
        (cave.Growth.Improving, cave.Growth.ImproveLeft) = (room, cost.Hours);
        return true;
    }

    /// An hour of work on it. Hungry people do none.
    internal static void Hour(Cave cave, double hour)
    {
        var town = cave.Growth;
        if (town.Improving is { } room)
        {
            if (!town.Uses.ContainsKey(room)) town.Improving = null; // the room is no more
            else if (town.Hungry <= 0 && town.Away == 0 && (town.ImproveLeft -= DigWork.Diggers(cave)) <= 0)
            {
                town.Levels[room] = Of(cave, room);
                (town.Improved, town.Improving, town.ImproveLeft) = (room, null, 0);
            }
            return;
        }
        // Left alone, a town improves its poorest room with what it does not need for the next one.
        if (hour % 24 != 0 || town.AskLeft >= 1 || TownEconomy.Has(cave, Good.Iron) < 4) return;
        string? poorest = null;
        foreach (var (id, _) in town.Ready) if (Lack(cave, id) == RoomLack.None && (poorest is null || Of(cave, id) < Of(cave, poorest))) poorest = id;
        if (poorest is not null && TownEconomy.Has(cave, Good.Iron) >= Cost(Of(cave, poorest)).Iron + 4) Improve(cave, poorest);
    }

    #endregion

    #region Rooms of a people

    internal static Job Work(RoomUse use) => use switch { RoomUse.Hive => Job.HiveWorker, RoomUse.Yard => Job.Trainer, RoomUse.Machines => Job.Technician, _ => Job.None };

    internal static Study Learned(RoomUse use) => use switch { RoomUse.Hive => Study.MushroomBeds, RoomUse.Yard => Study.Drill, _ => Study.BetterForge };

    internal static int Living(Cave cave, RoomUse use)
    {
        int all = 0;
        foreach (var one in cave.Growth.Folk.Values) if (Townsfolk.PeopleOf(one.Race) == use) all++;
        return all;
    }

    internal static PeopleLack LackOf(Cave cave, RoomUse use) => cave.Growth.Uses.ContainsValue(use) ? PeopleLack.Built : Town(cave) < PeopleLevel ? PeopleLack.Level
        : Living(cave, use) < PeopleNeeded ? PeopleLack.People : !TownStudies.Knows(cave, Learned(use)) ? PeopleLack.Study : PeopleLack.None;

    /// How many of that people work in their room.
    internal static int Places(Cave cave, RoomUse use)
    {
        foreach (var (id, what) in cave.Growth.Ready) if (what == use) return 1 + Of(cave, id);
        return 0;
    }

    /// What those who work in the room of their people are worth together. Nothing without the room.
    internal static double Worth(Cave cave, RoomUse use)
    {
        if (Places(cave, use) == 0) return 0;
        double all = 0;
        foreach (var one in cave.Growth.Folk.Values) if (one.Job == Work(use)) all += Townsfolk.Worth(one);
        return all;
    }

    #endregion
}

/// Why a room cannot be improved, and why that of a people cannot be dug.
enum RoomLack : byte { None, Best, Busy, Town, Hungry, Goods }
enum PeopleLack : byte { None, Built, Level, People, Study }
