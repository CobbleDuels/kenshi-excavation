using Meitou.Data.Gameplay;
using Meitou.Data.Gameplay.Construction;
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Population;

namespace Excavation;

/// Furniture and houses that stand finished, in no town of the game.
static class Sites
{
    internal static BuildSite Add(ConstructionSystem construction, World world, PlannedBuilding plan, BuildingBuildData data, int owner) =>
        Hooks.Either("ConstructionSystem.NewSite", () => construction.NewSite(world, plan, data, true, owner, assignTown: false, townBuilt: true), () => Own(world, plan, data, owner));

    /// The same site made with what the game offers to every mod, for when its own way has changed.
    internal static BuildSite Own(World world, PlannedBuilding plan, BuildingBuildData data, int owner)
    {
        var population = world.SystemOf<PopulationSystem>()?.Data;
        bool bed = population?.Db.Find(data.Id) is { } record && Meitou.Simulation.Locks.FixtureRegistry.BedFunctionOf(population.Db, record) is not null;
        var site = new BuildSite
        {
            Id = world.Buildings.NewId(WorldLayout.ZoneOf(plan.Position.X, plan.Position.Z), population?.LevelBuildingIds),
            Record = data.Id, Name = data.Name, Position = plan.Position, Rotation = plan.Rotation, Floor = plan.Floor, Parent = plan.Parent, Outside = plan.Outside,
            Owner = owner, Materials = [.. data.Materials.Select(m => new MaterialSlot(m.Item, m.Required) { Delivered = m.Required })],
            Target = data.Target, Rate = data.Rate, Progress = data.Target, TownBuilt = true, UseAccess = bed ? AccessTier.Ally : AccessTier.Private,
        };
        site.Complete = true;
        (site.Town, site.ForeignTown, site.InNoTown) = (0, Meitou.Data.Save.Hand.NoTown, true);
        world.Buildings.Add(site);
        return site;
    }
}
