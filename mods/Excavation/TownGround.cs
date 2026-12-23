using System.Numerics;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Construction;

namespace Excavation;

/// Nobody builds in an inhabited underground town or in front of its mouth: one wall would shut everybody in or out.
static class TownGround
{
    const float Entrance = 260;
    const string Reason = "The people of this town do not let anybody build here";

    static bool Within(Cave town, Vector3 p) => Vector2.DistanceSquared(new(p.X, p.Z), town.Mouth) < Entrance * Entrance
        || town.InPlan(p.X, p.Z) && p.Y < town.Ceiling(p.X, p.Z);

    /// Build mode says why before anything is ordered.
    public static void Install(ModContext c, Func<DigLayouts?> layout, Func<DigActivity?> activity)
    {
        Hooks.Patch(c, typeof(ConstructionSystem), "Place", prefix: new(typeof(TownGround), nameof(Allow)));
        c.AddPlacementRule(new()
        {
            Refuse = ask =>
            {
                if (layout() is not { } now || activity() is not { } people) return null;
                foreach (var cave in now.Caves)
                    if (cave.Kind == CaveKind.Town && Within(cave, ask.Position) && people.Residents.Values.Contains(cave.Id)) return Reason;
                return null;
            },
        });
    }

    /// The server refuses it too, whatever the client says. A carrier's own floor is nobody's ground.
    static bool Allow(World world, PlannedBuilding plan, int faction, ref BuildSite? __result)
    {
        if (world.SystemOf<DigWork>() is not { } work || world.CarrierSpaces.OpenAt(plan.Position) is not null
            || !Array.Exists(work.Caves, c => c.IsTown && c.Groups.Count > 0 && Within(c, plan.Position))) return true;
        world.PostAbout(faction, Reason);
        __result = null;
        return false;
    }
}
