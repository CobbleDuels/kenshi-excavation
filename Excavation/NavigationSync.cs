using System.Numerics;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Meitou.Data.World;
using Meitou.Modding;
using Meitou.Simulation.Navigation;

namespace Excavation;

/// Checks that a completed nav build actually caught up to an excavation edit.
static class NavigationSync
{
    static readonly ConditionalWeakTable<NavSystem, Pending> Worlds = new();
    static ModContext _context = null!;
    static string _prefix = "";
    static volatile NavSystem? _nav;

    /// The paths of the game in progress; null before there are any.
    internal static NavWorld? Paths => _nav is null ? null : Hooks.Run("the game's paths", null, static () => _nav?.Walkability.World);

    internal static bool BuildingReady(string id, Vector3 at) => _nav is { } nav && nav.Runtime.Contains(id)
        && Idle(nav, WorldLayout.ZoneOf(at.X, at.Z));

    /// Whether the game has no work left on the paths of that zone. When it does not tell, whether there are any: who asks looks for a floor before using it.
    static bool Idle(NavSystem nav, ZoneCoordinate zone) => Hooks.Either("NavSystem.BuildStep", () => nav.BuildStep(zone) == NavBuildStep.None, () => nav.Walkability.World.Contains(zone));

    internal static void Install(ModContext context)
    {
        _context = context;
        _prefix = context.Id + "/";
        Hooks.Part(context, "NavSystem.FollowTerrain", () => Hooks.Patch(context, typeof(NavSystem), nameof(NavSystem.FollowTerrain),
            prefix: new HarmonyMethod(typeof(NavigationSync), nameof(Before)),
            postfix: new HarmonyMethod(typeof(NavigationSync), nameof(Check))));
    }

    static void Before(NavSystem __instance)
    {
        _nav = __instance;
        Worlds.GetValue(__instance, static nav => new(nav.Runtime.Terrain.Current));
    }

    static void Check(NavSystem __instance)
    {
        var current = __instance.Runtime.Terrain.Current;
        if (!Worlds.TryGetValue(__instance, out var pending)) return;
        pending.Collect(current);
        pending.Refresh(__instance, current);
    }

    sealed class Pending(TerrainPatches seen)
    {
        TerrainPatches _seen = seen;
        readonly Dictionary<ZoneCoordinate, HashSet<(int Column, int Row)>> _samples = [];

        internal void Collect(TerrainPatches current)
        {
            if (ReferenceEquals(current, _seen)) return;
            foreach (var patch in _seen.All.Except<TerrainPatch>(current.All, ReferenceEqualityComparer.Instance))
                Collect(patch, current);
            foreach (var patch in current.All.Except<TerrainPatch>(_seen.All, ReferenceEqualityComparer.Instance))
                Collect(patch, current);
            _seen = current;
        }

        void Collect(TerrainPatch patch, TerrainPatches current)
        {
            if (!patch.Id.StartsWith(_prefix, StringComparison.Ordinal) || Net.Number(patch.Id[_prefix.Length..]) <= 0) return;
            for (int row = patch.Row0; row < patch.Row1; row++)
                for (int column = patch.Column0; column < patch.Column1; column++)
                {
                    if (!patch.TryGet(column, row, out _)) continue;
                    bool had = _seen.TryGet(column, row, out ushort old);
                    bool has = current.TryGet(column, row, out ushort now);
                    if (had == has && old == now) continue;
                    var (x, z) = WorldLayout.FromSample(column, row);
                    var zone = WorldLayout.ZoneOf((float)x, (float)z);
                    if (!_samples.TryGetValue(zone, out var samples)) _samples[zone] = samples = [];
                    samples.Add((column, row));
                }
        }

        internal void Refresh(NavSystem nav, TerrainPatches current)
        {
            if (_samples.Count == 0) return;
            foreach (var (zone, samples) in _samples.ToArray())
            {
                // Let the engine finish its ordinary terrain rebuild first.
                if (!Idle(nav, zone)) continue;
                _samples.Remove(zone);
                if (!nav.Walkability.World.Contains(zone)) continue;
                if (!samples.Any(sample => Stale(nav, current, sample))) continue;
                _ = nav.RebuildZoneFresh(zone);
            }
        }
    }

    static bool Stale(NavSystem nav, TerrainPatches current, (int Column, int Row) sample)
    {
        var (x, z) = WorldLayout.FromSample(sample.Column, sample.Row);
        float expected = current.TryGet(sample.Column, sample.Row, out ushort raw)
            ? WorldLayout.RawToHeight(raw)
            : _context.Terrain.BaseHeightAt((float)x, (float)z);
        return MathF.Abs(nav.Walkability.TerrainHeight((float)x, (float)z) - expected) > 2;
    }
}
