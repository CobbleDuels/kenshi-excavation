using System.Numerics;
using System.Reflection;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay.Construction;
using Meitou.Data.World;
using Meitou.Game.Building;
using Meitou.Simulation;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Population;
using Meitou.Simulation.Saving;

namespace Excavation.Tests;

/// The mountain gives way to a new building where the game would refuse it, and nowhere else.
static class SlopeTests
{
    public static readonly (string, Action<Game>)[] All =
    [
        ("slope: the same answer as the game", SameAnswer),
        ("slope: rock closes only around what the game refuses", OnlyRefused),
        ("slope: loading a save leaves buildings alone", Loaded),
        ("slope: what was set into the rock survives an import", ImportedFused),
        ("slope: switched off", Off),
        ("slope: a town house that is taken over keeps its land", TownHouses),
    ];

    static BuildingBuildData[] Houses(Game game) => [.. game.Db.OfType(FcsRecordType.Building).OrderBy(r => r.StringId, StringComparer.Ordinal)
        .Where(r => r.Name.Contains("house", StringComparison.OrdinalIgnoreCase) || r.Name.Contains("shack", StringComparison.OrdinalIgnoreCase) || r.Name.Contains("tower", StringComparison.OrdinalIgnoreCase))
        .Select(BuildingBuildData.From).Where(b => !Footing.Snaps(b) && !b.IsWallGate && Halls.SizeOf(b.Id) is not null).Take(25)];

    /// Always the same places, in the same order.
    static IEnumerable<(Vector2 At, float Yaw)> Places(Game game)
    {
        var dice = new Random(11);
        while (true)
        {
            var p = new Vector2(dice.NextSingle() - 0.5f, dice.NextSingle() - 0.5f) * (WorldLayout.WorldSize * 0.8f);
            float yaw = dice.NextSingle() * MathF.Tau;
            if (game.Height(p) > 200) yield return (p, yaw);
        }
    }

    static PlacementQuery Query(Game game, BuildingBuildData b, Vector2 at, float yaw)
    {
        var box = Halls.SizeOf(b.Id)!.Bounds;
        var normal = PlacementCheck.GroundNormal(game.Height, at, yaw, box);
        float lean = MathF.Acos(Math.Clamp(normal.Y, -1, 1)) * (b.GhostMatchesSlope ? 1 : 0.2f);
        if (b.MaxSlope > 0) lean = MathF.Min(lean, b.MaxSlope * MathF.PI / 180);
        var axis = Vector3.Cross(Vector3.UnitY, normal);
        var turn = (axis.LengthSquared() < 1e-10f ? Quaternion.Identity : Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis), lean)) * Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw);
        var position = new Vector3(at.X, game.Height(at), at.Y);
        var parts = WorldObjectLayout.Building(game.Db, game.Db.Find(b.Id)!, "test", Vector3.Zero, Quaternion.Identity, new BuildingState { SeedPosition = position });
        return new(b, position, turn, yaw, 0, parts, [], [], [], [], "", new PlacementServices
        {
            Ground = game.Height, Footprint = Halls.Measure, StaticAround = (_, _) => [], PartBounds = Halls._footprints!.Value.PartBounds,
        });
    }

    static bool GameRefuses(PlacementQuery q) => PlacementCheck.SlopeBlock(q, q.Building, new(q.Position.X, q.Position.Z), null) == PlacementFailure.NotLevel;

    static void SameAnswer(Game game)
    {
        int refused = 0, taken = 0;
        var houses = Houses(game);
        Check.True(houses.Length > 5, "too few houses to try");
        foreach (var (at, yaw) in Places(game).Take(60))
            foreach (var b in houses)
            {
                var q = Query(game, b, at, yaw);
                bool game_ = GameRefuses(q);
                Check.Equal(game_, Footing.Refuses(b, at, yaw, Halls.SizeOf(b.Id)!.Bounds, game.Height), $"{b.Id} at {at} refused");
                if (game_) { refused++; continue; }
                taken++;
                // Where the game puts it down, the simulation finds nothing to cut either.
                float step = PlacementCheck.Settle(q)?.Step ?? 0;
                Check.True(!Footing.Buried(b, q.Position + new Vector3(0, step, 0), q.Rotation, Halls.SizeOf(b.Id)!.Bounds, game.Height), $"{b.Id} at {at} counts as buried where the game takes it");
            }
        Check.True(refused > 20 && taken > 20, $"the places prove nothing: {refused} refused, {taken} taken");
    }

    /// A house on a slope: one the game takes although the ground rises by 4 m or more under it, or one that it refuses and the mountain can take.
    static (BuildingBuildData Data, Vector3 Position, Quaternion Rotation) House(Game game, World world, bool refused)
    {
        var houses = Houses(game);
        foreach (var (at, yaw) in Places(game).Take(6000))
            foreach (var b in houses)
            {
                var flat = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw);
                var hull = Halls.SizeOf(b.Id)!.Place(new(at.X, 0, at.Y), flat);
                float low = hull.Min(game.Height), high = hull.Max(game.Height);
                if (high - low < 45 || high - low > 200) continue;
                var q = Query(game, b, at, yaw);
                if (GameRefuses(q) != refused) continue;
                if (world.SystemOf<ConstructionSystem>()!.Blocked(world, b, new(b.Id, q.Position, flat), game.Player) != PlacementFailure.None) continue; // by a town
                (Vector3 Position, Quaternion Rotation) pose = refused ? (new(at.X, low, at.Y), flat) : (q.Position + new Vector3(0, PlacementCheck.Settle(q)?.Step ?? 0, 0), q.Rotation);
                // The rule before this one would have cut here.
                if (Fused.Find("", Halls.SizeOf(b.Id)!, at, pose.Position.Y, pose.Rotation, game.Height, game.Height).Fits is null) continue;
                return (b, pose.Position, pose.Rotation);
            }
        throw new TestFailed("no such place found");
    }

    static BuildSite Build(Game game, World world, bool refused, string id = "house", bool complete = false)
    {
        var (data, position, rotation) = House(game, world, refused);
        var site = new BuildSite { Id = id, Record = data.Id, Name = id, Position = position, Rotation = rotation, Owner = game.Player, Materials = [], Complete = complete };
        world.Buildings.Add(site);
        return site;
    }

    static string[] Cuts(Game game, World world) => [.. world.Terrain.Patches.All.Select(p => p.Id).Where(p => p.StartsWith(game.Mod + "/" + Fused.Prefix) || p.StartsWith(game.Mod + "/" + Fused.WayPrefix)).Order(StringComparer.Ordinal)];

    static World NewWorld(Game game)
    {
        var world = game.NewWorld();
        world.SystemOf<DigWork>()!._cavesDisabled = true;
        return world;
    }

    static void OnlyRefused(Game game)
    {
        using (var world = NewWorld(game))
        {
            world.TellReady(false);
            Build(game, world, refused: false);
            game.Run(world, 30);
            Check.Equal(0, Cuts(game, world).Length, "pieces of land changed around a building the game takes");
        }
        using (var world = NewWorld(game))
        {
            world.TellReady(false);
            Build(game, world, refused: true);
            game.Run(world, 30);
            Check.True(Cuts(game, world).Length > 0, "the rock did not close around a building the game refuses");
        }
    }

    static void Loaded(Game game)
    {
        using var world = NewWorld(game);
        Build(game, world, refused: true, complete: true);
        world.TellReady(true);
        game.Run(world, 30);
        Check.Equal(0, Cuts(game, world).Length, "pieces of land changed around a building that was there before");
    }

    static void ImportedFused(Game game)
    {
        using var world = NewWorld(game);
        world.TellReady(false);
        // The way the game itself puts it down, with an outpost for it: only that goes into a save.
        var (data, position, rotation) = House(game, world, refused: true);
        game.AddPlayer(world, new Vector2(position.X, position.Z) + new Vector2(400, 0));
        var site = world.SystemOf<ConstructionSystem>()!.PlaceSites(world, [new(data.Id, position, rotation)], complete: true)[0] ?? throw new TestFailed("the game did not place it");
        game.Run(world, 30);
        var before = Cuts(game, world);
        Check.True(before.Length > 0, "nothing was set into the rock");
        var raw = before.Select(id => world.Terrain.Patches.Find(id)!.Raw.ToArray()).ToArray();
        string folder = game.Save(world, "slope");
        foreach (var import in new ImportOptions?[] { null, ImportOptions.Default })
        {
            using var again = game.Open(folder, import);
            string how = import is null ? "loading" : "importing";
            Check.True(again.Buildings.Find(site.Id) is not null, $"the building is gone after {how}");
            game.Run(again, 100);
            Check.Equal(string.Join(' ', before), string.Join(' ', Cuts(game, again)), $"land around the building after {how}");
            for (int i = 0; i < before.Length; i++) Check.True(again.Terrain.Patches.Find(before[i])!.Raw.SequenceEqual(raw[i]), $"the land has another shape after {how}");
        }
    }

    static void Off(Game game)
    {
        using var world = NewWorld(game);
        world.TellReady(false);
        var work = world.SystemOf<DigWork>()!;
        var settings = (DigSettings)typeof(DigWork).GetFields(BindingFlags.Instance | BindingFlags.NonPublic).Single(f => f.FieldType == typeof(DigSettings)).GetValue(work)!;
        settings.Slopes = false;
        try
        {
            Build(game, world, refused: true);
            game.Run(world, 30);
            Check.Equal(0, Cuts(game, world).Length, "pieces of land changed with the setting off");
        }
        finally { settings.Slopes = true; }
    }

    /// The houses of the towns, ruins too, become sites of the player's when they are bought. They were always there: the rock stays away from them.
    static void TownHouses(Game game)
    {
        var steep = new List<(TownSite Site, Meitou.Data.World.TownBuilding Building)>();
        int houses = 0;
        foreach (var site in game.Data.Sites)
            foreach (var b in site.Buildings)
            {
                if (!b.HasInterior || b.IsGate || b.IsWall || Halls.BuildData(b.BuildingId) is not { IsWallGate: false } data || Halls.SizeOf(b.BuildingId) is not { } size) continue;
                houses++;
                if (!Footing.Snaps(data) && Footing.Buried(data, b.Position, b.Resolved?.Placement.Rotation ?? Quaternion.CreateFromAxisAngle(Vector3.UnitY, b.Yaw), size.Bounds, game.Height)) steep.Add((site, b));
            }
        Console.WriteLine($"     {steep.Count} of {houses} houses stand where a new one would be set into the rock, {steep.Count(s => s.Building.Destroyed)} of them ruins: "
            + string.Join(", ", steep.GroupBy(s => s.Site.Record.Name).OrderByDescending(g => g.Count()).Take(25).Select(g => $"{g.Key} {g.Count()}")));
        Check.True(steep.Count > 0, "no house to try");
        var town = steep.Where(s => s.Site.Record.Name == "Squin").ToList();
        Check.True(town.Count > 2, "too few houses to try in Squin");
        using var world = NewWorld(game);
        world.TellReady(false);
        game.AddPlayer(world, new(town[0].Site.Position.X, town[0].Site.Position.Z));
        game.Run(world, 200);
        var fixtures = world.Fixtures;
        var bought = town.Where(s => fixtures.TakeOverBuilding(world, s.Building.Key)).Select(s => s.Building.Key).ToList();
        var sites = bought.Where(k => world.Buildings.Find(k) is not null).ToList();
        Console.WriteLine($"     bought {bought.Count} of {town.Count} in Squin, {sites.Count} of them sites");
        Check.True(sites.Count > 0, "none of the bought houses became a site");
        game.Run(world, 60);
        Check.Equal("", string.Join(' ', Cuts(game, world)), "land changed around houses of a town");
        // A save of an old version, with the rock around one of them.
        var hurt = world.Buildings.Find(sites[0])!;
        var work = world.SystemOf<DigWork>()!;
        Check.True(work.Fuse(world, hurt) || Fused.For(world, hurt, null, game.Terrain.ReadSamples, game.Terrain.BaseHeightAt) is { } old && Old(old), "could not make an old save");
        bool Old(TerrainPatch patch) { work.QueueCut(world, patch, patch.Id); return true; }
        game.Run(world, 5);
        Check.True(Cuts(game, world).Length > 0, "the old save has nothing to repair");
        // It waits for those who stand there to leave.
        int waited = 0;
        while (Cuts(game, world).Length > 0 && waited < 6000) { game.Run(world, 60); waited += 60; }
        Console.WriteLine($"     given back after {waited} ticks");
        Check.Equal("", string.Join(' ', Cuts(game, world)), "the land around a house of a town was not given back");
    }
}
