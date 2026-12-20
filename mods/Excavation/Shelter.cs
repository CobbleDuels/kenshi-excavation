using System.Numerics;
using HarmonyLib;
using Meitou.Modding;
using Meitou.Simulation.Weather;

namespace Excavation;

/// No acid rain or blown sand gets under the rock: caves and tunnels shelter from the weather, like the game's own buildings.
static class Shelter
{
    static Func<DigWork?> _digWork = () => null;

    public static void Install(ModContext c, Func<DigWork?> digWork)
    {
        _digWork = digWork;
        foreach (string effect in (string[])["RegionWeather", "LocalEffects"])
            c.Harmony.Patch(AccessTools.Method(typeof(WeatherSystem), effect), prefix: new(typeof(Shelter), nameof(Passes)));
        c.Harmony.Patch(AccessTools.Method(typeof(WeatherSystem), "AcidUnderfoot"), prefix: new(typeof(Shelter), nameof(StepInAcid)));
    }

    static bool Passes(Vector3 at) => !Covered(at);

    static void StepInAcid(Meitou.Simulation.World world, int i, ref bool outdoors)
    {
        if (outdoors && Covered(world.Characters.Next[i].Position)) outdoors = false;
    }

    public static bool Covered(Vector3 p)
    {
        if (_digWork() is not { } t) return false;
        foreach (var c in t.PublishedCaves)
            if (Vector2.DistanceSquared(new(p.X, p.Z), new(c.Origin.X, c.Origin.Z)) < c.Reach * c.Reach && c.Inward(p.X, p.Z) > c.Setback && c.InPlan(p.X, p.Z)) return true;
        foreach (var o in t.PublishedDigs)
            if (!o.Downward && !o.IsRamp && Vector2.Distance(new(p.X, p.Z), o.Plan.Origin) < o.Plan.Shape.Reach * 2 + 100 && o.IsOpenAt(new(p.X, p.Z))) return true;
        return false;
    }
}
