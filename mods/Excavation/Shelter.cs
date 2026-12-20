using System.Numerics;
using HarmonyLib;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Data.World;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Weather;

namespace Excavation;

/// No acid rain or blown sand gets under the rock: caves and tunnels shelter from the weather, like the game's own buildings.
static class Shelter
{
    static Func<DigWork?> _digWork = () => null;

    public static void Install(ModContext c, Func<DigWork?> digWork)
    {
        _digWork = digWork;
        Hooks.Patch(c, typeof(WeatherSystem), "RegionWeather", prefix: new(typeof(Shelter), nameof(RegionPasses)));
        Hooks.Patch(c, typeof(WeatherSystem), "LocalEffects", prefix: new(typeof(Shelter), nameof(LocalPasses)));
        Hooks.Patch(c, typeof(WeatherSystem), "AcidUnderfoot", prefix: new(typeof(Shelter), nameof(StepInAcid)));
    }

    static bool RegionPasses(World world, int i, RaceData race, WeatherHere here, Vector3 at) =>
        here.Affect is not (WeatherAffecting.Acid or WeatherAffecting.DustStorm)
        || world.Sight.Inside(i) || race.ImmuneTo(here.Affect) || !Covered(at);

    static bool LocalPasses(RaceData race, IReadOnlyList<WeatherAffectZone> zones, Vector3 at)
    {
        foreach (var zone in zones)
            if (zone.Affect is WeatherAffecting.Burning or WeatherAffecting.Gas && zone.Strength > 0
                && !race.ImmuneTo(zone.Affect) && Vector3.DistanceSquared(zone.Position, at) <= zone.Radius * zone.Radius)
                return !Covered(at);
        return true;
    }

    static void StepInAcid(World world, int i, WeatherHere here, ref bool outdoors)
    {
        if (outdoors && here.AcidicGround > 0 && Covered(world.Characters.Next[i].Position)) outdoors = false;
    }

    public static bool Covered(Vector3 p)
    {
        if (_digWork() is not { } t) return false;
        Vector2 point = new(p.X, p.Z);
        foreach (var c in t.PublishedCaves)
            if (Vector2.DistanceSquared(point, new(c.Origin.X, c.Origin.Z)) < c.Reach * c.Reach && c.Inward(p.X, p.Z) > c.Setback && c.InPlan(p.X, p.Z)) return true;
        foreach (var o in t.PublishedDigs)
        {
            float reach = o.Plan.Shape.Reach * 2 + 100;
            if (o.Started && !o.Downward && !o.IsRamp && Vector2.DistanceSquared(point, o.Plan.Origin) < reach * reach && o.IsOpenAt(point)) return true;
        }
        return false;
    }
}
