using System.Numerics;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay;
using Meitou.Data.World;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Population;

namespace Excavation;

sealed record TownRegion(string Id, string Name, int Ambience, string Faction, string Market, string Style,
    TownRegion.BuildingChoice[] Buildings, string[] Shops, string[] Bars, string[] Residents, string[] Guards,
    TownCrew[] Raiders, TownCrew[] Animals)
{
    internal sealed record BuildingChoice(string Record, bool Bar, bool Shop, string Vendor);
    internal BuildingChoice[] FactionBuildings { get; init; } = [];
    internal string FactionStyle { get; init; } = "";

    internal static readonly TownRegion Default = new("", "Underground", 4, global::Excavation.Residents.TownFaction, "", "",
        [], [], [], [], [], [], []);

    internal static TownRegion At(PopulationData data, Vector2 point)
    {
        string id = data.BiomeGroupAt(point) ?? "";
        var biome = data.Db.Find(id);
        var (raiders, animals) = global::Excavation.Residents.TownWildlife(data, point);
        var region = Default with { Id = id, Name = biome?.BaseName ?? Default.Name,
            Ambience = biome?.GetInt("ambience", 4) ?? 4, Raiders = raiders, Animals = animals };
        var sites = data.Sites.Where(s => s.Record.Type is TownType.Town or TownType.Village
            && s.Record.Faction is { } f && f != FactionData.PlayerId && data.FactionIndex(f) >= 0)
            .OrderBy(s => s.InstanceId, StringComparer.Ordinal)
            .OrderBy(s => Vector2.DistanceSquared(point, Map(s.Position))).ToArray();
        var local = sites.Where(s => data.BiomeGroupAt(Map(s.Position)) == id).ToArray();
        var market = local.FirstOrDefault() ?? sites.FirstOrDefault();
        if (market?.Record.Faction is not { } owner) return region;

        // Use the placed town's original owner and building records. A later surface takeover cannot
        // change any of the records already stored for an underground settlement.
        var palette = local.Concat(sites).Where(s => s.Record.Faction == owner)
            .FirstOrDefault(s => s.Buildings.Any(Usable)) ?? market;
        var faction = data.FactionRecord(data.FactionIndex(owner));
        var homes = palette.Buildings.Where(Usable).ToArray();
        var templates = Templates(market.Record.Residents.Select(l => l.Id)
            .Concat(palette.Record.Residents.Select(l => l.Id))
            .Concat(homes.Select(b => b.ResidentsTemplate))
            .Concat(faction.Residents.Select(l => l.Id))
            .Concat(faction.DefaultResident.Select(l => l.Id)));
        var patrols = Templates(market.Record.RoamingSquads.Select(l => l.Id)
            .Concat(palette.Record.RoamingSquads.Select(l => l.Id))
            .Concat(templates.Where(t => t.RoamingMilitary || t.AiPackages.Any(p => data.Ai.Package(p.Id) is { } a
                && PackageClasses.Of(a.Signal) is PackageClass.Patrol or PackageClass.PatrolRunning)).Select(t => t.Id))
            .Concat(palette.Buildings.Where(b => b.IsGate || b.Spots.Any(p => p.Kind == HomeSpotKind.Guard))
                .Select(b => b.ResidentsTemplate))).Where(t => !t.HasShop).ToArray();
        var shops = templates.Where(t => t.HasShop).ToArray();
        var bars = shops.Where(t => homes.Any(b => b.IsBar && b.ResidentsTemplate == t.Id)
            || t.LayoutInterior.Contains("bar", StringComparison.OrdinalIgnoreCase)).ToArray();
        return region with
        {
            Faction = owner, Market = market.InstanceId, Style = homes.Length > 0 ? palette.Record.Name : "",
            Buildings = Choices(homes),
            FactionBuildings = Choices(sites.Where(s => s.Record.Faction == owner).SelectMany(s => s.Buildings).Where(Usable)),
            FactionStyle = faction.Name,
            Shops = [.. shops.Except(bars).Select(t => t.Id)],
            Bars = [.. bars.Select(t => t.Id)],
            Residents = [.. templates.Where(t => !t.HasShop && !patrols.Contains(t)).Select(t => t.Id)],
            Guards = [.. patrols.Select(t => t.Id)],
        };

        BuildingChoice[] Choices(IEnumerable<TownBuilding> buildings) => [.. buildings
            .Select(b => new BuildingChoice(b.BuildingId, b.IsBar, b.IsShop,
                shops.Any(t => t.Id == b.ResidentsTemplate) ? b.ResidentsTemplate : ""))
            .Distinct().OrderBy(b => b.Record, StringComparer.Ordinal).ThenBy(b => b.Vendor, StringComparer.Ordinal)];

        SquadTemplate[] Templates(IEnumerable<string> ids) => [.. ids.Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal).Select(data.Db.Find)
            .Where(r => r is { Type: FcsRecordType.SquadTemplate }).Select(r => SquadTemplate.From(r!))
            .Where(t => (t.Faction is null || t.Faction == owner) && t.WorldState.Count == 0
                && (t.Leader is not null || t.Squad.Count > 0 || t.Squad2.Count > 0 || t.ChooseFrom.Count > 0))];

        bool Usable(TownBuilding b) => b.HasInterior && !b.IsGate && !b.IsGateway && !b.IsWall && !b.LevelDestroyed
            && data.Db.Find(b.BuildingId)?.GetReferences("doors").Count > 0;
        static Vector2 Map(Vector3 p) => new(p.X, p.Z);
    }
}

readonly record struct TownCrew(string Faction, string Template);
