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
}
