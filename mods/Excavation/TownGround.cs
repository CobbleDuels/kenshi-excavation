using System.Numerics;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Construction;

namespace Excavation;

/// Nobody builds in an inhabited underground town or in front of its mouth: one wall would shut everybody in or out.
static class TownGround
{
    const float Entrance = 260;

    static bool Within(Cave town, Vector3 p) => Vector2.DistanceSquared(new(p.X, p.Z), town.Mouth) < Entrance * Entrance
        || town.InPlan(p.X, p.Z) && p.Y < town.Ceiling(p.X, p.Z);

    /// Build mode says why. The server decides for itself in Sweep.
    public static void Install(ModContext c, Func<DigLayouts?> layout, Func<DigActivity?> activity) => c.AddPlacementRule(new()
    {
        Refuse = ask =>
        {
            if (layout() is not { } now || activity() is not { } people) return null;
            foreach (var cave in now.Caves)
                if (cave.Kind == CaveKind.Town && Within(cave, ask.Position) && people.Residents.Values.Contains(cave.Id))
                    return "The people of this town do not let anybody build here";
            return null;
        },
    });

    /// Takes away what a client had begun to build there all the same.
    public static void Sweep(World world, Cave town)
    {
        List<BuildSite>? begun = null;
        foreach (var site in world.Buildings.All)
            if (!site.TownBuilt && !site.Complete && Within(town, site.Position)) (begun ??= []).Add(site);
        if (begun is not null) DigWork.RemoveFurniture(world, begun);
    }
}
