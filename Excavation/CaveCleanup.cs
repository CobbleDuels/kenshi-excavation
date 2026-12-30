using System.Numerics;
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Ground;
using Meitou.Simulation.Population;

namespace Excavation;

/// Local host command. It has no remote codec, and a seat sent by a client cannot request it.
public sealed record CleanCaves : SimCommand, IPausedCommand;

public sealed partial class DigWork
{
    bool _cavesDisabled;
    int? _cleaning; // the faction that asked: the residents can only leave in the slow world

    void Clean(World world, int faction)
    {
        var caveIds = Caves.Select(c => PatchId(c.Id)).ToHashSet(StringComparer.Ordinal);
        // Caves were once named "caverna-": old saves can still hold such patches.
        var patches = world.Terrain.Patches.All.Where(p => caveIds.Contains(p.Id)
            || _digs.Exists(d => TownOf(d.Planner) is not null && PatchId(d.Id) == p.Id)
            || p.Id.StartsWith(PatchId(CavePrefix), StringComparison.Ordinal)
            || p.Id.StartsWith(PatchId("caverna-"), StringComparison.Ordinal)).ToArray();
        string? AtRisk(Vector3 at, float footprint = 0)
        {
            foreach (var c in Caves)
                if (c.InPlan(at.X, at.Z) && at.Y >= c.FloorAt(at.X, at.Z) - 12 && at.Y <= c.Ceiling(at.X, at.Z) + 12)
                    return c.Id;
            var (left, top) = WorldLayout.ToSample(at.X - footprint, at.Z - footprint);
            var (right, bottom) = WorldLayout.ToSample(at.X + footprint, at.Z + footprint);
            int x0 = (int)Math.Floor(left), z0 = (int)Math.Floor(top);
            int x1 = (int)Math.Floor(right) + 2, z1 = (int)Math.Floor(bottom) + 2;
            foreach (var patch in patches)
                for (int j = Math.Max(z0, patch.Row0); j < Math.Min(z1, patch.Row1); j++)
                    for (int i = Math.Max(x0, patch.Column0); i < Math.Min(x1, patch.Column1); i++)
                        if (patch.Owns(i - patch.Column0, j - patch.Row0)) return patch.Id[(mod.Length + 1)..];
            return null;
        }

        for (int i = 0; i < world.Characters.HighWater; i++)
        {
            ref var person = ref world.Characters.Next[i];
            if (person.Alive && world.Characters.Cold(i) is { IsPlayer: true } cold && AtRisk(person.Position) is { } cave)
            {
                Notice(world, faction, TownLife.Obeys(world, cold) ? $"Move {cold.Name} away from {cave} before closing the caves."
                    : $"{cold.Name} lives in {cave} and takes no orders from you. The mod they belong to has to move them before the caves can close.");
                return;
            }
        }
        if (_vehicles.At(world, at => AtRisk(at) is not null))
        {
            Notice(world, faction, "Drive the vehicles out of the caves before closing them.");
            return;
        }
        var footprint = world.SystemOf<ConstructionSystem>()?.Settings.Footprint;
        foreach (var site in world.Buildings.All)
            if ((!site.TownBuilt || world.Players.Of(site.Owner) is not null)
                && AtRisk(site.Position, Math.Max(0, footprint?.Invoke(site.Record) ?? 0)) is { } cave)
            {
                Notice(world, faction, $"Move or dismantle {site.Name} at {cave} before closing the caves.");
                return;
            }

        var tags = Caves.SelectMany(c => c.Groups).Select(g => g.Tag).ToHashSet(StringComparer.Ordinal);
        var groups = world.Platoons.All.Where(p => p.ModSpawned && !CaveGuests.HasGuestTag(p, mod)
            && (p.HoldOwner == mod || p.ModTags.TryGetValue(mod, out string? tag) && (tags.Contains(tag) || tag == CaveLife.ReleasedTag))).ToArray();
        var population = world.SystemOf<PopulationSystem>();
        if (groups.Length > 0 && (population is null || groups.Any(p => p.State == PlatoonState.Activating)))
        {
            Notice(world, faction, "Cave residents are loading. Try closing the caves again in a moment.");
            return;
        }
        foreach (var group in groups)
        {
            if (!Protected(group) && !group.Pinned && !population!.Data.IsPlayerFaction(world, group.Faction)) continue;
            bool underground = world.Squads.Find(group.SquadId) is { } squad
                ? squad.Members.Any(id => world.Characters.TryResolveNext(id, out int slot)
                    && world.Characters.Next[slot].Alive && AtRisk(world.Characters.Next[slot].Position) is not null)
                : Caves.Any(c => c.InPlan(group.Position.X, group.Position.Y));
            if (!underground) continue;
            Notice(world, faction, "A protected squad is still underground. Move it out before closing the caves.");
            return;
        }

        if (world.SystemOf<CaveGuests>() is { } guests)
        {
            bool evacuated = true;
            foreach (var cave in Caves) evacuated &= guests.Evacuate(world, cave);
            if (!evacuated)
            {
                Notice(world, faction, "Travelers are leaving their shelter. Try closing the caves again in a moment.");
                return;
            }
            foreach (var cave in Caves) guests.Remove(world, cave);
        }

        bool Protected(Platoon group) => group.Captive || group.Campaign is not null
            || (group.Held || group.HoldOwner is not null) && group.HoldOwner != mod;
        foreach (var group in groups)
            if (Protected(group) || !population!.DespawnPlatoon(world, group.Id))
            {
                // The engine can pin a platoon with saved or protected state. Give it back to the world.
                PopulationSystem.HoldPlatoon(world, group.Id, mod, false);
                group.ModTags.Remove(mod);
            }

        var furniture = Caves.SelectMany(c => Residents.FurnitureIn(world, c)).Distinct().ToArray();
        RemoveFurniture(world, furniture);
        _cuts.RemoveAll(cut => cut is SetTerrainPatch { Patch: var patch } && caveIds.Contains(patch.Id));
        _cuts.AddRange(patches.Select(p => new RemoveTerrainPatch(p.Id) { Tick = world.Tick + 1 }));
        _digs.RemoveAll(d => TownOf(d.Planner) is not null);
        _activityChanged = true;
        Caves = [];
        _cavesDisabled = true;
        Notice(world, faction, "Natural caves closed. Your digs stay. Save this world before disabling Excavation.");
    }

    internal static void RemoveFurniture(World world, IEnumerable<BuildSite> sites)
    {
        var construction = world.SystemOf<ConstructionSystem>();
        foreach (var site in sites.OrderByDescending(site => site.Parent is not null))
            if (construction is not null) construction.Remove(world, site);
            else world.Buildings.Remove(site);
    }
}
