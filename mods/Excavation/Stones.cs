using System.Numerics;
using HarmonyLib;
using Meitou.Data.World;
using Meitou.Modding;
using Meitou.Simulation.Navigation;

namespace Excavation;

/// The map's loose rocks that stood where people dug leave together with the soil: without this the navigation mesh keeps a hole where they were.
/// The game builds the mesh on other threads, so only DigWork's public copies are read.
static class Stones
{
    const float Clearance = 24; // half a rock
    const float Far = 500; // the largest pile of rocks
    const float Body = 9;
    static Func<DigWork?> _digWork = null!;

    static Dig[] Digs => _digWork()?.Visible ?? [];

    public static void Install(ModContext c, Func<DigWork?> digWork)
    {
        _digWork = digWork;
        c.Harmony.Patch(AccessTools.Method(typeof(ZoneGeometryGatherer), "AddFoliageObstacle"), prefix: new(typeof(Stones), nameof(Stays)));
    }

    static bool Stays(ZoneGeometryGatherer __instance, FoliageObstacles.FoliageObstacle o)
    {
        Vector2 p = new(o.Position.X, o.Position.Z);
        var near = Digs.Where(dig => dig.Progress > 0 && dig.Covers(p, Clearance)).ToArray();
        if (near.Length > 0) return false;
        // Large piles of rock reach far from their own center: what counts is the size of each chunk.
        near = [.. Digs.Where(dig => dig.Progress > 0 && dig.Covers(p, Far))];
        if (near.Length == 0 || o.Collision is null || o.Walkable || __instance._collision.Get(o.Collision) is not { } stone) return true;
        foreach (var chunk in stone.Shapes)
        {
            Vector3 min = new(float.MaxValue), max = new(float.MinValue);
            foreach (var v in chunk.Vertices)
            {
                var m = Vector3.Transform(v, o.Transform);
                (min, max) = (Vector3.Min(min, m), Vector3.Max(max, m));
            }
            if (Array.Exists(near, dig => min.Y < dig.Floor + 25 && max.Y > dig.Floor && dig.IsOpenInBox(new(min.X - Body, min.Z - Body), new(max.X + Body, max.Z + Body)))) return false;
        }
        return true;
    }
}
