using Meitou.Data.Fcs;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Population;

namespace Excavation;

/// The people of the towns players found. The game never makes a squad for a player's own faction, so they have one of their own for each clan:
/// friends of the clan that founded the town, and of whoever it is at peace with.
static class Settlers
{
    internal const int Clans = 16; // towns of players in a world
    internal static string Id(int number) => $"settlers-{number}-excavation.mod";

    internal static void AddFactions(ModDataContext data)
    {
        for (int i = 1; i <= Clans; i++) data.Add(Id(i), FcsRecordType.Faction, "Settlers");
    }

    /// The number of the faction of the game, or -1 where the data has none.
    internal static int Faction(PopulationData data, int number) => data.FactionIndex(Id(number));

    /// They think of everybody what their clan does, and everybody of them. Cheap enough for a town's own turn; changes only what differs.
    internal static void Side(World world, PopulationData data, int settlers, int clan)
    {
        var all = data.Relations;
        for (int other = 0; other < all.Total; other++)
        {
            if (other == settlers) continue;
            float mine = other == clan ? 100 : all.Get(clan, other), theirs = other == clan ? 100 : all.Get(other, clan);
            if (all.Get(settlers, other) != mine) all.Set(settlers, other, mine);
            if (all.Get(other, settlers) != theirs) all.Set(other, settlers, theirs);
        }
    }
}
