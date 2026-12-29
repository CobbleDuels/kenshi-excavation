using System.Numerics;
using Meitou.Simulation;
using Meitou.Simulation.Population;

namespace Excavation;

/// Tells The Wasteland Remembers what happened, so people in towns nearby talk about it. Does nothing when that mod isn't there. The call is its author's.
static class WastelandNews
{
    internal static Lazy<Func<string, string, string, string, int, string, bool>?> Send = new(Find);

    internal static Func<string, string, string, string, int, string, bool>? Find()
    {
        try
        {
            return AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "LivingWastelandMeitou")
                ?.GetType("LivingWasteland.MeitouMod.WastelandApi")?.GetMethod("ReportAtNode")?.CreateDelegate<Func<string, string, string, string, int, string, bool>>();
        }
        catch (Exception e) { return Off(e); }
    }

    public static void TownFound(World world, PopulationData data, Cave c) =>
        Tell(world, data, c, "underground-town-found", town => $"Somebody found a whole town under the ground near {town}.", 60);

    public static void CaveCleared(World world, PopulationData data, Cave c) =>
        Tell(world, data, c, "cave-cleared", town => $"Somebody cleared out a cave near {town}. The roads are safer for it.", 50);

    public static void OreWon(World world, PopulationData data, Cave c, string ore) =>
        Tell(world, data, c, "ore-vein-won", town => $"There was a fight over {ore} in a cave near {town}, and it's been settled.", 50);

    /// The other mod takes the same kind at the same town once in 12 game hours.
    static void Tell(World world, PopulationData data, Cave c, string kind, Func<string, string> text, int weight)
    {
        if (Send.Value is not { } send || CaveLife.NearestTown(world, data, c.Mouth) is not { } town) return;
        try { send("town:" + town.InstanceId, kind, "", text(town.Town.Name), weight, "excavation"); }
        catch (Exception e) { Send = new(Off(e)); }
    }

    /// A fault over there must not stop the caves.
    static Func<string, string, string, string, int, string, bool>? Off(Exception e)
    {
        Console.Error.WriteLine($"mod       excavation: no news to The Wasteland Remembers: {e.GetBaseException().Message.ReplaceLineEndings(" ")}");
        return null;
    }
}
