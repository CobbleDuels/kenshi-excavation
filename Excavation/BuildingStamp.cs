using System.Linq.Expressions;
using System.Reflection;
using Meitou.Simulation;
using Meitou.Simulation.Construction;

namespace Excavation;

/// One stamp for building caches: layout moves, carried flags, ownership and layout edits where the engine tracks them,
/// plus a bounded sim-tick bucket so unversioned fields (Stowed on 0.57, Stowed/Carried/Owner on 0.46.2) never stay stale forever.
internal static class BuildingStamp
{
    const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

    static readonly Func<BuildingRegistry, long>? _layoutRevision = Getter("LayoutRevision");
    static readonly Func<BuildingRegistry, long>? _accessRevision = Getter("AccessRevision");

    public static long Of(World world, int tickBucket = 10)
    {
        var b = world.Buildings;
        ulong s = Mix(0xCBF29CE484222325UL, (ulong)b.Revision);
        s = Mix(s, (ulong)b.Moves);
        if (_layoutRevision is not null) s = Mix(s, (ulong)_layoutRevision(b));
        if (_accessRevision is not null) s = Mix(s, (ulong)_accessRevision(b));
        s = Mix(s, (ulong)(world.Tick / Math.Max(1, tickBucket)));
        return (long)s;
    }

    static ulong Mix(ulong h, ulong v) => (h ^ v) * 0x100000001B3UL;

    static Func<BuildingRegistry, long>? Getter(string name)
    {
        try
        {
            var p = typeof(BuildingRegistry).GetProperty(name, Flags);
            if (p?.GetMethod is null) return null;
            var arg = Expression.Parameter(typeof(BuildingRegistry), "b");
            return Expression.Lambda<Func<BuildingRegistry, long>>(Expression.Convert(Expression.Property(arg, p), typeof(long)), arg).Compile();
        }
        catch (Exception)
        {
            return null;
        }
    }
}
