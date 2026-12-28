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
        Hooks.Part(c, "ConstructionSystem.Place", () => Hooks.Patch(c, typeof(ConstructionSystem), "Place", prefix: new(typeof(TownGround), nameof(Allow))));
        Hooks.Part(c, "ConstructionSystem.RelocateSite", () => Hooks.Patch(c, typeof(ConstructionSystem), "RelocateSite", prefix: new(typeof(TownGround), nameof(AllowMove))));
        c.AddPlacementRule(new()
        {
            Refuse = ask =>
            {
                if (ask.Carrier is not null || layout() is not { } now || activity() is not { } people) return null;
                foreach (var cave in now.Caves)
                    if (cave.Kind == CaveKind.Town && Within(cave, ask.Position) && people.Residents.Values.Contains(cave.Id)) return Reason;
                return null;
            },
        });
    }

    /// The server refuses it too, whatever the client says. A carrier's own floor is nobody's ground.
    static bool Allow(World world, PlannedBuilding plan, int faction, ref BuildSite? __result)
    {
        if (Free(world, plan.Position, faction)) return true;
        __result = null;
        return false;
    }

    /// By what they are, not by their names: Meitou 0.56 passes the parts of the move where it passed the move itself, and says whether an admin does it.
    static bool AllowMove(object[] __args)
    {
        if (__args.OfType<World>().FirstOrDefault() is not { } world || __args[^1] is true) return true;
        Vector3? to = __args.OfType<MoveBuilding>().FirstOrDefault()?.Position ?? __args.OfType<Vector3>().Cast<Vector3?>().FirstOrDefault();
        return to is not { } at || Free(world, at, __args.OfType<int>().LastOrDefault());
    }

    static bool Free(World world, Vector3 at, int faction)
    {
        if (world.SystemOf<DigWork>() is not { } work || !float.IsFinite(at.X + at.Y + at.Z) || world.CarrierSpaces.OpenAt(at) is not null
            || !Array.Exists(work.Caves, c => c.IsTown && c.Groups.Count > 0 && Within(c, at))) return true;
        world.PostAbout(faction, Reason);
        return false;
    }
}
