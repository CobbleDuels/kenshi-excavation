using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay.Construction;
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Carriers;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Ground;
using Meitou.Simulation.Navigation;
using Meitou.Simulation.Population;

namespace Excavation.Tests;

/// Targeted regression tests for edge cases in cave hot paths.
static class RegressionTests
{
    const BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    const BindingFlags AnyStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    public static readonly (string, Action<Game>)[] All =
    [
        ("regression: ore messenger survives release off screen", OreMessengerSurvivesRelease),
        ("regression: borrowed vanilla platoon is released not despawned", VanillaReleasedNotDespawned),
        ("regression: ore end keeps borrowed vanilla platoon", OreEndKeepsVanilla),
        ("regression: vanilla released tag is not swept", VanillaReleasedTagNotSwept),
        ("regression: released mod platoon is swept when eligible", ModReleasedSweptWhenEligible),
        ("regression: ore nodes follow world after publish before inputs", OreNodesAfterPublishBeforeInputs),
        ("regression: ore nodes follow load after publish before inputs", OreNodesAfterLoadBeforeInputs),
        ("regression: chest save is pure and prune matches twins", ChestSavePureAndPruneDeterministic),
        ("regression: idle dig workers dictionary is not mutated", IdleWorkersNotMutated),
        ("regression: idle town workers never alias published dictionary", IdleTownWorkersNotAliased),
        ("regression: broadphase covers tall tunnel ceiling", BroadphaseTallTunnel),
        ("regression: broadphase covers colossal cave height", BroadphaseColossalCave),
        ("regression: broadphase covers far floor slabs", BroadphaseFarFloor),
        ("regression: broadphase covers fused corners", BroadphaseFusedCorner),
        ("regression: ground click resets onTop on early misses", ClickGroundResetsOnTop),
        ("regression: aim point miss resets onTop", AimPointMissResetsOnTop),
        ("regression: gate cache invalidates on stow", GateCacheStow),
        ("regression: gate cache invalidates on move", GateCacheMove),
        ("regression: hall cache invalidates on stow", HallCacheStow),
        ("regression: hall cache retries after patches cap", HallCacheRetriesAfterCap),
        ("regression: cave claim sees owner edits", CaveClaimOwnerEdit),
        ("regression: cave claim sees moved buildings", CaveClaimMove),
        ("regression: indoors lookup pair is atomic", IndoorsPairAtomic),
        ("regression: settled caves cache follows hidden towns and caves", SettledCacheFollowsHidden),
        ("regression: cave survey bounds cover every sampled roof cell", SurveyBounds),
        ("regression: town mouth floor uses town kind", TownMouthFloor),
    ];

    #region Helpers

    static object? Get(object target, string name) =>
        target.GetType().GetField(name, AnyInstance) is { } f ? f.GetValue(target) : target.GetType().GetProperty(name, AnyInstance)!.GetValue(target);

    static void Set(object target, string name, object? value)
    {
        if (target.GetType().GetField(name, AnyInstance) is { } f) f.SetValue(target, value);
        else target.GetType().GetProperty(name, AnyInstance)!.SetValue(target, value);
    }

    static object? GetStatic(Type type, string name) => type.GetField(name, AnyStatic)!.GetValue(null);
    static void SetStatic(Type type, string name, object? value) => type.GetField(name, AnyStatic)!.SetValue(null, value);

    static object? CallStatic(Type type, string name, params object?[] args) =>
        type.GetMethods(AnyStatic).First(m => m.Name == name && m.GetParameters().Length == args.Length).Invoke(null, args);

    static object? Call(object target, string name, params object?[] args) =>
        target.GetType().GetMethods(AnyInstance).First(m => m.Name == name && m.GetParameters().Length == args.Length).Invoke(target, args);

    static void SetTick(World world, long tick) => typeof(World).GetProperty("Tick", AnyInstance)!.SetValue(world, tick);

    static ulong HashOf(Chests chests)
    {
        var h = new StateHasher();
        chests.Hash(ref h);
        return h.Value;
    }

    static Platoon SpawnPlatoon(Game game, World world, Vector2 around, bool modSpawned = true)
    {
        var pop = world.SystemOf<PopulationSystem>()!;
        var data = pop.Data;
        foreach (var shift in new[] { Vector2.Zero, new Vector2(500, 0), new Vector2(-500, 0), new Vector2(0, 500), new Vector2(0, -500) })
        {
            var spot = around + shift;
            foreach (var r in data.Db.OfType(FcsRecordType.SquadTemplate))
            {
                string? fid = r.GetReferences("faction").Select(f => f.TargetStringId).LastOrDefault();
                int fi = fid is null ? -1 : data.FactionIndex(fid);
                if (fi < 0 || data.IsPlayerFaction(world, fi)) continue;
                int id = pop.SpawnPlatoon(world, fi, r.StringId, 0, spot, 0, 350, maxMembers: 3);
                if (id < 0) continue;
                var p = world.Platoons.Find(id)!;
                p.ModSpawned = modSpawned;
                return p;
            }
        }
        throw new TestFailed("could not spawn a test platoon");
    }

    #endregion

    #region Platoon release (ReleasePlatoon / DespawnReleased / CaveLife.Release)

    static void OreMessengerSurvivesRelease(Game game)
    {
        using var world = game.NewWorld();
        var cave = game.FindCave(world, CaveKind.Den, 7200001, c => Ore.AmountIn(c) > 0);
        var ore = world.SystemOf<Ore>()!;
        var p = SpawnPlatoon(game, world, cave.Mouth - cave.Forward * 120);
        string tag = cave.Id + "/msg0";
        var group = new Group(tag, "guard", false) { Platoon = p.Id };
        p.ModTags[game.Mod] = tag;
        PopulationSystem.HoldPlatoon(world, p.Id, game.Mod, true);
        ore._rocks[cave.Id] = new OreRock(cave.Id, cave.DeadEnd, 0, 80, [], OreKind.Iron);
        Set(ore, "_published", null);
        ore.Witness(tag);

        CaveLife.Release(world, cave, group, p, game.Mod);

        Check.True(world.Platoons.Find(p.Id) is not null, "unloaded ore messenger was despawned on release");
        Check.True(p.ModTags.TryGetValue(game.Mod, out string? now) && now.StartsWith("fled/", StringComparison.Ordinal), $"messenger tag lost: {now}");
        Check.True(!p.Held, "messenger still held by mod after release");

        var pop = world.SystemOf<PopulationSystem>()!;
        Call(world.SystemOf<DigWork>()!, "DespawnReleased", world, pop);
        Check.True(world.Platoons.Find(p.Id) is not null, "messenger was swept by DespawnReleased");
        Check.Equal("fled/" + tag, p.ModTags[game.Mod], "messenger tag after sweep");
    }

    static void VanillaReleasedNotDespawned(Game game)
    {
        using var world = game.NewWorld();
        var cave = game.FindCave(world, CaveKind.Den, 7200011);
        var p = SpawnPlatoon(game, world, cave.Mouth, modSpawned: false);
        p.ModTags[game.Mod] = "fled/some-vein/42";
        p.ModGoal = cave.Mouth + new Vector2(900, 0);
        PopulationSystem.HoldPlatoon(world, p.Id, game.Mod, true);

        CaveLife.ReleasePlatoon(world, p, game.Mod);

        Check.True(world.Platoons.Find(p.Id) is not null, "borrowed vanilla platoon was despawned");
        Check.True(!p.ModTags.ContainsKey(game.Mod), "borrowed vanilla platoon kept Excavation tag");
        Check.True(!p.Held && p.HoldOwner is null, "borrowed vanilla platoon still held");
        Check.True(p.ModGoal is null, "borrowed vanilla platoon kept mod goal");
    }

    static void OreEndKeepsVanilla(Game game)
    {
        using var world = game.NewWorld();
        var cave = game.FindCave(world, CaveKind.Den, 7200013);
        var ore = world.SystemOf<Ore>()!;
        var p = SpawnPlatoon(game, world, cave.Mouth, modSpawned: false);
        string tag = "fled/vein-test/7";
        p.ModTags[game.Mod] = tag;
        PopulationSystem.HoldPlatoon(world, p.Id, game.Mod, true);

        Call(ore, "End", world, tag, p, game.Mod);

        Check.True(world.Platoons.Find(p.Id) is not null, "Ore.End despawned a borrowed vanilla platoon");
        Check.True(!p.ModTags.ContainsKey(game.Mod), "Ore.End left mod tag on vanilla platoon");
        Check.True(!p.Held && p.HoldOwner is null, "Ore.End left vanilla platoon held");
    }

    static void VanillaReleasedTagNotSwept(Game game)
    {
        using var world = game.NewWorld();
        var cave = game.FindCave(world, CaveKind.Den, 7200017);
        var p = SpawnPlatoon(game, world, cave.Mouth, modSpawned: false);
        p.ModTags[game.Mod] = CaveLife.ReleasedTag;

        Call(world.SystemOf<DigWork>()!, "DespawnReleased", world, world.SystemOf<PopulationSystem>()!);

        Check.True(world.Platoons.Find(p.Id) is not null, "DespawnReleased despawned a vanilla platoon carrying released tag");
        CaveLife.ReleasePlatoon(world, p, game.Mod);
        Check.True(world.Platoons.Find(p.Id) is not null, "ReleasePlatoon despawned a vanilla platoon with released tag");
    }

    static void ModReleasedSweptWhenEligible(Game game)
    {
        using var world = game.NewWorld();
        var cave = game.FindCave(world, CaveKind.Den, 7200019);
        var pop = world.SystemOf<PopulationSystem>()!;
        var work = world.SystemOf<DigWork>()!;

        var immediate = SpawnPlatoon(game, world, cave.Mouth);
        CaveLife.ReleasePlatoon(world, immediate, game.Mod);
        Check.True(world.Platoons.Find(immediate.Id) is null, "eligible unloaded mod platoon was not despawned immediately");

        var swept = SpawnPlatoon(game, world, cave.Mouth + new Vector2(50, 0));
        swept.ModTags[game.Mod] = CaveLife.ReleasedTag;
        var held = SpawnPlatoon(game, world, cave.Mouth + new Vector2(-50, 0));
        held.ModTags[game.Mod] = CaveLife.ReleasedTag;
        held.Held = true;
        held.HoldOwner = "someone-else";
        var loaded = SpawnPlatoon(game, world, cave.Mouth + new Vector2(0, 50));
        loaded.ModTags[game.Mod] = CaveLife.ReleasedTag;
        loaded.State = PlatoonState.Loaded;
        var captive = SpawnPlatoon(game, world, cave.Mouth + new Vector2(0, 75));
        captive.Imprisoned = true;
        CaveLife.ReleasePlatoon(world, captive, game.Mod);

        Call(work, "DespawnReleased", world, pop);

        Check.True(world.Platoons.Find(captive.Id) is not null, "captive platoon was despawned");
        captive.Imprisoned = false;
        Call(work, "DespawnReleased", world, pop);
        Check.True(world.Platoons.Find(captive.Id) is null, "freed platoon was never swept");
        Check.True(world.Platoons.Find(swept.Id) is null, "unloaded mod released platoon was not swept");
        Check.True(world.Platoons.Find(held.Id) is not null, "held platoon was swept by DespawnReleased");
        Check.True(world.Platoons.Find(loaded.Id) is not null, "loaded platoon vanished on the spot in DespawnReleased");

        var releasedLoaded = SpawnPlatoon(game, world, cave.Mouth + new Vector2(0, -50));
        releasedLoaded.State = PlatoonState.Loaded;
        CaveLife.ReleasePlatoon(world, releasedLoaded, game.Mod);
        Check.True(world.Platoons.Find(releasedLoaded.Id) is not null, "ReleasePlatoon made loaded characters vanish on the spot");
        Check.Equal(CaveLife.ReleasedTag, releasedLoaded.ModTags[game.Mod], "loaded released platoon not tagged for later sweep");
    }

    #endregion

    #region Ore.Show consistency

    static void OreNodesAfterPublishBeforeInputs(Game game)
    {
        var oldShown = GetStatic(typeof(Ore), "_shown");
        var oldNodes = GetStatic(typeof(Ore), "_nodes");
        try
        {
            using var worldA = game.NewWorld();
            var oreA = worldA.SystemOf<Ore>()!;
            oreA._rocks["old-world-cave"] = new OreRock("old-world-cave", new Vector3(1000, 200, 1000), 0, 60, [], OreKind.Iron);
            Set(oreA, "_published", null);
            Set(oreA, "_caves", worldA.SystemOf<DigWork>()!.Caves);
            oreA.Inputs(worldA, []);

            var shownA = (OreRock[])GetStatic(typeof(Ore), "_shown")!;
            Check.Equal(1, shownA.Length, "world A rocks shown");

            using var worldB = game.NewWorld();
            var oreB = worldB.SystemOf<Ore>()!;
            oreB._rocks["new-cave-1"] = new OreRock("new-cave-1", new Vector3(2500, 300, 2500), 0, 40, [], OreKind.Iron);
            oreB._rocks["new-cave-2"] = new OreRock("new-cave-2", new Vector3(2800, 310, 2600), 0, 25, [], OreKind.Iron);
            Set(oreB, "_published", null);
            Set(oreB, "_caves", worldB.SystemOf<DigWork>()!.Caves);

            oreB.Publish(worldB); // PublishExtras before Inputs, as on load / snapshot
            oreB.Inputs(worldB, []);

            AssertShownMatches(oreB, "after Publish before Inputs");
        }
        finally
        {
            SetStatic(typeof(Ore), "_shown", oldShown);
            SetStatic(typeof(Ore), "_nodes", oldNodes);
        }
    }

    static void OreNodesAfterLoadBeforeInputs(Game game)
    {
        var oldShown = GetStatic(typeof(Ore), "_shown");
        var oldNodes = GetStatic(typeof(Ore), "_nodes");
        try
        {
            using var worldA = game.NewWorld();
            var oreA = worldA.SystemOf<Ore>()!;
            oreA._rocks["save-cave"] = new OreRock("save-cave", new Vector3(4100, 240, 4100), 0, 33, [], OreKind.Iron);
            oreA._rocks["save-cave"] = oreA._rocks["save-cave"] with { Seen = [game.Player] };
            Set(oreA, "_published", null);
            Set(oreA, "_caves", worldA.SystemOf<DigWork>()!.Caves);
            oreA.Inputs(worldA, []);

            byte[] saved;
            using (var ms = new MemoryStream())
            {
                oreA.Write(ms);
                saved = ms.ToArray();
            }

            using var worldB = game.NewWorld();
            var oreB = worldB.SystemOf<Ore>()!;
            oreB._rocks["previous-world-cave"] = new OreRock("previous-world-cave", new Vector3(600, 100, 600), 0, 90, [], OreKind.Iron);
            using (var ms = new MemoryStream(saved)) oreB.Read(ms);
            Set(oreB, "_caves", worldB.SystemOf<DigWork>()!.Caves);

            oreB.Publish(worldB);
            oreB.Inputs(worldB, []);
            AssertShownMatches(oreB, "after save load Publish before Inputs");
        }
        finally
        {
            SetStatic(typeof(Ore), "_shown", oldShown);
            SetStatic(typeof(Ore), "_nodes", oldNodes);
        }
    }

    static void AssertShownMatches(Ore ore, string what)
    {
        var expected = ore._rocks.Values.ToArray();
        var shown = (OreRock[])GetStatic(typeof(Ore), "_shown")!;
        var nodes = (ResourceNode[])GetStatic(typeof(Ore), "_nodes")!;
        Check.True(shown.Length == expected.Length && shown.All(expected.Contains), $"{what}: _shown does not match current world's rocks ({shown.Length} vs {expected.Length})");
        var wantPos = expected.Where(r => r.Left != 0).Select(r => r.At).ToArray();
        Check.True(nodes.Length == wantPos.Length && nodes.All(n => wantPos.Contains(n.Position)),
            $"{what}: _nodes positions do not match current world's rocks ({nodes.Length} nodes vs {wantPos.Length} rocks)");
    }

    #endregion

    #region Chests save / hash determinism

    static void ChestSavePureAndPruneDeterministic(Game game)
    {
        using var world1 = game.NewWorld();
        using var world2 = game.NewWorld();
        var chests1 = world1.SystemOf<Chests>()!;
        var chests2 = world2.SystemOf<Chests>()!;
        chests1.Ready(world1, false);
        chests2.Ready(world2, false);

        string record = game.Db.OfType(FcsRecordType.Building).First().StringId;
        foreach (var w in new[] { world1, world2 })
        {
            w.Buildings.Add(new BuildSite { Id = "live-chest-1", Record = record, Materials = [], Owner = game.Player });
        }
        foreach (var chests in new[] { chests1, chests2 })
        {
            var filled = (SortedSet<string>)Get(chests, "_filled")!;
            filled.Add("live-chest-1");
            filled.Add("dead-chest-1");
            filled.Add("dead-chest-2");
        }

        ulong before1 = HashOf(chests1), before2 = HashOf(chests2);
        Check.Equal(before1, before2, "twins start with equal chest hash");

        byte[] bytes1, bytes2;
        using (var ms = new MemoryStream()) { chests1.Write(ms); bytes1 = ms.ToArray(); }
        using (var ms = new MemoryStream()) { chests2.Write(ms); bytes2 = ms.ToArray(); }

        Check.True(bytes1.SequenceEqual(bytes2), "twins wrote different chest save bytes");
        Check.Equal(3, ((SortedSet<string>)Get(chests1, "_filled")!).Count, "Save() changed _filled contents");
        Check.Equal(before1, HashOf(chests1), "Save() changed chest Hash() on saving world");
        Check.Equal(before2, HashOf(chests2), "Save() changed chest Hash() on non-saving world");

        for (long t = 1; t <= 600; t++)
        {
            SetTick(world1, t);
            SetTick(world2, t);
            chests1.SlowWorld(world1);
            chests2.SlowWorld(world2);
            Check.Equal(HashOf(chests2), HashOf(chests1), $"chest hash diverged between saving and non-saving twins at tick {t}");
        }

        var f1 = (SortedSet<string>)Get(chests1, "_filled")!;
        var f2 = (SortedSet<string>)Get(chests2, "_filled")!;
        Check.True(!f1.Contains("dead-chest-1") && !f1.Contains("dead-chest-2"), "dead building ids not pruned in saving world SlowWorld");
        Check.True(!f2.Contains("dead-chest-1") && !f2.Contains("dead-chest-2"), "dead building ids not pruned in non-saving world SlowWorld");
        Check.True(f1.Contains("live-chest-1") && f2.Contains("live-chest-1"), "live building id was wrongly pruned");
    }

    #endregion

    #region DigWork idle workers

    sealed class ProbeTownRules : TownRules
    {
        public Dictionary<CharacterId, DigSound.Worker>? LastSeen;
        public override void Dig(World world, DigWork digs, Dictionary<CharacterId, DigSound.Worker> workers)
        {
            LastSeen = workers;
            workers[new CharacterId(9, 3)] = new DigSound.Worker("town-room", new Vector3(11, 12, 13), false);
        }
    }

    static Cave TownStubCave() =>
        new("town-stub", 12345,
            [new Segment(new Vector2(0, 0), new Vector2(100, 0), 100, 100, 50, 50, 30, 30),
             new Segment(new Vector2(100, 0), new Vector2(200, 0), 100, 100, 50, 50, 30, 30)],
            new Vector2(0, 0), new Vector2(1, 0), 20) { Kind = CaveKind.Town };

    static void IdleWorkersNotMutated(Game game)
    {
        using var world = game.NewWorld();
        var work = world.SystemOf<DigWork>()!;
        work.Caves = [];
        Set(work, "_needsIdleCleanup", false);
        var key = new CharacterId(4, 2);
        work._workers = new Dictionary<CharacterId, DigSound.Worker> { [key] = new("old-dig", new Vector3(1, 2, 3), true) };
        var published = work._workers;
        var snapshot = published.ToArray();
        work._activityChanged = true;
        var activityBefore = work.Activity(world);

        SetTick(world, 5);
        work.DigOn(world);

        Check.Equal(snapshot.Length, published.Count, "idle fast-path mutated previously published _workers count");
        Check.True(published.SequenceEqual(snapshot), "idle fast-path mutated previously published _workers contents");
        Check.True(activityBefore.Workers.SequenceEqual(snapshot), "published activity Workers changed after idle tick");
        Check.True(!ReferenceEquals(published, work._workers) || work._workers.Count == snapshot.Length, "workers alias still shared after non-empty change");
    }

    static void IdleTownWorkersNotAliased(Game game)
    {
        using var world = game.NewWorld();
        var work = world.SystemOf<DigWork>()!;
        work.Caves = [TownStubCave()];
        Set(work, "_needsIdleCleanup", false);
        work._workers = [];
        var prev = TownRules.Active;
        var probe = new ProbeTownRules();
        try
        {
            TownRules.Active = probe;
            SetTick(world, 5);
            work.DigOn(world); // fills _workers with town worker, publishes it
            var published = work._workers;
            var snapshot = published.ToArray();
            work._activityChanged = true;
            var act1 = work.Activity(world);
            Check.True(snapshot.Length > 0, "town rules probe did not add a worker");

            SetTick(world, 6);
            work.DigOn(world); // next idle tick must not write into `published`
            work._activityChanged = true;
            var act2 = work.Activity(world);

            Check.True(published.SequenceEqual(snapshot), "second idle tick mutated the previously published town workers dictionary");
            Check.True(!ReferenceEquals(probe.LastSeen, published), "TownRules.Active received the previously published dictionary instance");
            Check.True(work._workers.SequenceEqual(snapshot), "current workers differ from expected town workers");
            Check.True(act1.Workers.SequenceEqual(snapshot), "activity snapshot 1 workers changed");
            Check.True(act2.Workers.SequenceEqual(work._workers), "activity snapshot 2 workers do not match current workers");
        }
        finally
        {
            TownRules.Active = prev;
        }
    }

    #endregion

    #region Ray broadphase and _onTop

    static bool RayHitsAny(Vector3 origin, Vector3 direction, float maxDistance) =>
        (bool)CallStatic(typeof(CaveView), "RayHitsAny", origin, direction, maxDistance)!;

    static void WithCaveStatics(Cave[]? caves, ICavity[]? tunnels, (FloorGeometry Floor, bool Hidden)[] floors, Fused[] fused, Action body)
    {
        object? oldSpaces = GetStatic(typeof(CaveView), "_spaces");
        object? oldFloors = GetStatic(typeof(CaveView), "Floors");
        object? oldStanding = GetStatic(typeof(Fused), "_standing");
        try
        {
            if (tunnels is not null) typeof(CaveView).GetProperty("_tunnels", AnyStatic)!.SetValue(null, tunnels);
            else if (caves is not null) typeof(CaveView).GetProperty("_tunnels", AnyStatic)!.SetValue(null, caves.Cast<ICavity>().ToArray());
            SetStatic(typeof(CaveView), "Floors", floors);
            SetStatic(typeof(Fused), "_standing", fused);
            body();
        }
        finally
        {
            SetStatic(typeof(CaveView), "_spaces", oldSpaces);
            SetStatic(typeof(CaveView), "Floors", oldFloors);
            SetStatic(typeof(Fused), "_standing", oldStanding);
        }
    }

    static void BroadphaseTallTunnel(Game game)
    {
        var shape = new Shape("tall", [], CircleRadius: 30, Scale: 1, Tallness: 2.5f);
        var plan = new Plan(shape, new Vector2(0, 0), new Vector2(1, 0));
        var tunnel = new Tunnel(plan, 500, shape.End + 24);
        var target = new Vector3(0, 605, 0);
        Check.True(tunnel.Inside(target) > 0, "test point must be inside the tall tunnel");
        Check.True(Vector3.Distance(target, tunnel.Origin) > tunnel.Reach + 30, "test point must lie outside old Origin sphere");

        WithCaveStatics(null, [tunnel], [], [], () =>
        {
            Check.True(RayHitsAny(new Vector3(-400, 605, 0), new Vector3(1, 0, 0), 1000), "horizontal ray through upper tunnel missed broadphase");
            Check.True(!RayHitsAny(new Vector3(-400, 605, 900), new Vector3(1, 0, 0), 1000), "ray far outside cavity footprint falsely hit broadphase");
        });
    }

    static void BroadphaseColossalCave(Game game)
    {
        var segments = new[]
        {
            new Segment(new Vector2(4000, 4000), new Vector2(4030, 4000), 100, 100, 60, 60, 420, 420),
            new Segment(new Vector2(4030, 4000), new Vector2(4060, 4000), 100, 100, 60, 60, 420, 420),
        };
        var cave = new Cave("vast-test", 77, segments, new Vector2(4000, 4000), new Vector2(1, 0), 10);
        Check.True(cave.Heights.Max - cave.Origin.Y > 400, $"expected tall Y span, got {cave.Heights.Max - cave.Origin.Y}");
        float y = cave.Origin.Y + 420;
        Check.True(MathF.Abs(y - cave.Origin.Y) > cave.Reach + 30, "test ray height must exceed old Origin sphere radius");

        WithCaveStatics([cave], null, [], [], () =>
        {
            Check.True(RayHitsAny(new Vector3(cave.Origin.X - 400, y, cave.Origin.Z), new Vector3(1, 0, 0), 1000), "ray at upper span over cave missed broadphase");
            Check.True(!RayHitsAny(new Vector3(cave.Origin.X - 400, y, cave.Origin.Z + 5000), new Vector3(1, 0, 0), 1000), "distant ray falsely hit cave broadphase");
        });
    }

    static void BroadphaseFarFloor(Game game)
    {
        var dig = game.DigDown("floor-ray-test", new Vector2(0, 0), new Vector2(1, 0), game.Player, 40)!;
        var lower = dig.View();
        var origin = new Vector3(0, 200, 0);
        var slab = new CarrierFloor(new CarrierId(1, 7), origin, Quaternion.Identity, 0,
            [new FloorArea(new Vector2(850, -20), new Vector2(950, 20))]);
        var ramp = new NavBox(new Vector3(900, 200, 0), Quaternion.Identity, new Vector3(50, 4, 20), true);
        var floor = new FloorGeometry(lower, origin, slab, [], ramp);

        WithCaveStatics(null, null, [(floor, false)], [], () =>
        {
            Check.True(RayHitsAny(new Vector3(900, 200, -400), new Vector3(0, 0, 1), 1000), "ray hitting floor slab/ramp at 900 units missed broadphase");
            Check.True(!RayHitsAny(new Vector3(5000, 200, -400), new Vector3(0, 0, 1), 1000), "ray far from floor falsely hit floor broadphase");
        });

        var rotation = Quaternion.CreateFromYawPitchRoll(0.8f, 1.2f, 0);
        var half = new Vector3(4, 4, 400);
        var tilted = new NavBox(origin, rotation, half, true);
        var box = CavePicking.FloorBounds(new FloorGeometry(lower, origin, slab, [], tilted));
        var corner = origin + Vector3.Transform(half, rotation);
        Check.True(box.Max.X >= corner.X && box.Min.Y <= corner.Y && box.Max.Z >= corner.Z,
            "rotated ramp corner outside floor bounds");
    }

    static void BroadphaseFusedCorner(Game game)
    {
        var c = new Vector2(5000, 5000);
        const float r = 100;
        var fused = new Fused
        {
            Id = "fused-corner-test",
            Hull = [c + new Vector2(r, 0), c + new Vector2(0, r), c + new Vector2(-r, 0), c + new Vector2(0, -r)],
            Floor = 100,
            Top = 300,
        };
        var p = new Vector3(5095, 295, 5000);
        Check.True(fused.Holds(p), "test point must be inside fused volume");
        var centre = new Vector3(fused.Center.X, (fused.Floor + fused.Top) * 0.5f, fused.Center.Y);
        Check.True(Vector3.Distance(p, centre) > MathF.Max(fused.Radius, (fused.Top - fused.Floor) * 0.5f) + 30, "test point must lie outside old fused sphere");

        WithCaveStatics(null, null, [], [fused], () =>
        {
            Check.True(RayHitsAny(new Vector3(p.X, p.Y, 4800), new Vector3(0, 0, 1), 500), "ray through fused corner missed broadphase");
            Check.True(!RayHitsAny(new Vector3(p.X + 3000, p.Y, 4800), new Vector3(0, 0, 1), 500), "ray far from fused missed broadphase negative control");
        });
    }

    static object NewPicking(bool groundHidden)
    {
        var type = AppDomain.CurrentDomain.GetAssemblies().First(a => a.GetName().Name == "MeitouClient").GetType("Meitou.Game.Ui.WorldPicking")!;
        var instance = RuntimeHelpers.GetUninitializedObject(type);
        type.GetProperty("GroundHidden")!.SetValue(instance, groundHidden);
        return instance;
    }

    static void ClickGroundResetsOnTop(Game game)
    {
        var tunnel = new Tunnel(new Plan(new Shape("t", [new Box(0, 100, 30)]), new Vector2(0, 0), new Vector2(1, 0)), 100, 100);
        WithCaveStatics(null, [tunnel], [], [], () =>
        {
            var picking = NewPicking(groundHidden: false);
            var args = new object?[] { picking, new Vector3(9000, 500, 9000), new Vector3(1, 0, 0), 500f, null };

            SetStatic(typeof(CaveView), "_onTop", true);
            bool skip1 = (bool)CallStatic(typeof(CaveView), "ClickGround", args)!;
            Check.True(skip1, "miss ray should defer to game picking");
            Check.True(!(bool)GetStatic(typeof(CaveView), "_onTop")!, "OnTop stayed true after broadphase miss early return");

            SetStatic(typeof(CaveView), "_onTop", true);
            picking.GetType().GetProperty("GroundHidden")!.SetValue(picking, true);
            bool skip2 = (bool)CallStatic(typeof(CaveView), "ClickGround", args)!;
            Check.True(skip2, "GroundHidden should defer to game picking");
            Check.True(!(bool)GetStatic(typeof(CaveView), "_onTop")!, "OnTop stayed true after GroundHidden early return");

            SetStatic(typeof(CaveView), "_onTop", true);
            picking.GetType().GetProperty("GroundHidden")!.SetValue(picking, false);
            typeof(CaveView).GetProperty("_tunnels", AnyStatic)!.SetValue(null, Array.Empty<ICavity>());
            bool skip3 = (bool)CallStatic(typeof(CaveView), "ClickGround", args)!;
            Check.True(skip3, "empty cavities should defer to game picking");
            Check.True(!(bool)GetStatic(typeof(CaveView), "_onTop")!, "OnTop stayed true after empty-cavities early return");
        });
    }

    static void AimPointMissResetsOnTop(Game game)
    {
        var tunnel = new Tunnel(new Plan(new Shape("t", [new Box(0, 100, 30)]), new Vector2(0, 0), new Vector2(1, 0)), 100, 100);
        WithCaveStatics(null, [tunnel], [], [], () =>
        {
            SetStatic(typeof(CaveView), "_onTop", true);
            var result = CaveView.AimPoint(new Vector3(20000, 6000, 20000), new Vector3(0, 1, 0), 300);
            Check.True(result is null, $"upward sky ray should miss ground, got {result}");
            Check.True(!(bool)GetStatic(typeof(CaveView), "_onTop")!, "OnTop stayed true after AimPoint returned null");
        });
    }

    #endregion

    #region Building caches (Gates / Halls / CaveLife)

    static BuildSite FindFittingGate(World world, Cave cave)
    {
        foreach (var r in DbOf(world).OfType(FcsRecordType.Building))
        {
            string id = r.StringId;
            if (Halls.BuildData(id) is not { IsWallGate: true } || Halls.Measure(id) is not { } size) continue;
            if (!Halls.Doors(id).Any()) continue;
            var wall = cave.Wall;
            for (float angleOff = 0; angleOff < MathF.Tau - 0.01f; angleOff += MathF.PI / 4)
            {
                var dir = new Vector2(MathF.Cos(angleOff), MathF.Sin(angleOff));
                var side = new Vector2(-dir.Y, dir.X);
                for (float d = -60; d <= 60; d += 10)
                    for (float s = -30; s <= 30; s += 30)
                    {
                        var p = wall.Point + dir * d + side * s;
                        foreach (float yaw in new[] { 0f, MathF.PI / 2, MathF.PI, -MathF.PI / 2 })
                        {
                            var rot = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw);
                            var pos = new Vector3(p.X, cave.FloorAt(p.X, p.Y), p.Y);
                            if (Fused.MouthOf(size.Place(pos, rot), [cave], []) is null) continue;
                            return new BuildSite { Id = "gate-test-1", Record = id, Materials = [], Position = pos, Rotation = rot, Complete = true };
                        }
                    }
            }
        }
        throw new TestFailed("could not place a gate across cave mouth for test");
    }

    static Meitou.Data.GameDatabase DbOf(World world) => world.SystemOf<PopulationSystem>()!.Data.Db;

    static int GateCacheCount(DigWork work) => ((Array)Get(work, "_gates")!).Length;

    static (World World, DigWork Work, BuildSite Gate, Vector3 Home) GateSetup(Game game)
    {
        var world = game.NewWorld();
        var cave = game.FindCave(world, CaveKind.Den, 7300001);
        var gate = FindFittingGate(world, cave);
        world.Buildings.Add(gate);
        var work = world.SystemOf<DigWork>()!;
        work.Caves = [cave];
        Call(work, "HoldGates", world);
        Check.Equal(1, GateCacheCount(work), "gate initially cached");
        return (world, work, gate, gate.Position);
    }

    static void GateCacheStow(Game game)
    {
        var (world, work, gate, _) = GateSetup(game);
        using (world)
        {
            long rev = world.Buildings.Revision;
            SetTick(world, 10);
            Call(work, "HoldGates", world);
            Check.Equal(1, GateCacheCount(work), "gate cached at tick 10");
            gate.Stowed = true;
            SetTick(world, 40); // advance past the bounded tick bucket that catches unversioned Stowed edits
            Call(work, "HoldGates", world);
            Check.Equal(rev, world.Buildings.Revision, "Stowed toggle bumped Buildings.Revision");
            Check.Equal(0, GateCacheCount(work), "stowed gate stayed in cached _gates without Buildings.Revision change");
            gate.Stowed = false;
            SetTick(world, 70);
            Call(work, "HoldGates", world);
            Check.Equal(1, GateCacheCount(work), "unstowed gate did not return to cached _gates");
        }
    }

    static void GateCacheMove(Game game)
    {
        var (world, work, gate, home) = GateSetup(game);
        using (world)
        {
            var far = home + new Vector3(8000, 0, 8000);
            world.Buildings.Move(gate, far, gate.Rotation);
            Call(work, "HoldGates", world);
            Check.Equal(0, GateCacheCount(work), "moved-away gate stayed in cached _gates");
            world.Buildings.Move(gate, home, gate.Rotation);
            Call(work, "HoldGates", world);
            Check.Equal(1, GateCacheCount(work), "moved-back gate did not return to cached _gates");
        }
    }

    static BuildSite FindHallBuilding(Game game, World world, Cave cave, DigWork work)
    {
        var buildings = new Vector3[0];
        foreach (var r in game.Db.OfType(FcsRecordType.Building))
        {
            if (Halls.SizeOf(r.StringId) is not { } shape) continue;
            foreach (var room in cave.Rooms)
                for (float ox = -60; ox <= 60; ox += 30)
                    for (float oz = -60; oz <= 60; oz += 30)
                    {
                        float x = room.X + ox, z = room.Z + oz;
                        if (!cave.InPlan(x, z)) continue;
                        var pos = new Vector3(x, cave.FloorAt(x, z), z);
                        foreach (float yaw in new[] { 0f, MathF.PI / 2 })
                        {
                            var rot = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw);
                            var at = new Vector2(pos.X, pos.Z);
                            var fit = Halls.Find("candidate", shape, at, pos.Y, rot, work.PublishedDigs.Length == 0 ? [] : [.. work._digs.Select(d => d.View())], work.Caves,
                                game.Terrain.ReadSamples, game.Terrain.BaseHeightAt, _ => false, buildings);
                            if (fit.Dig is null) continue;
                            return new BuildSite { Id = "hall-building-1", Record = r.StringId, Materials = [], Position = pos, Rotation = rot, Owner = game.Player, Complete = true };
                        }
                    }
        }
        throw new TestFailed("no fitting hall building spot found inside test cave");
    }

    static void HallCacheStow(Game game)
    {
        using var world = game.NewWorld();
        var cave = game.FindCave(world, CaveKind.Base, 7300011);
        var work = world.SystemOf<DigWork>()!;
        work.Caves = [cave];
        var b = FindHallBuilding(game, world, cave, work);
        world.Buildings.Add(b);

        b.Stowed = true;
        SetTick(world, 10);
        Call(work, "UpdateHalls", world); // latches current stamp while b is stowed and skipped
        long rev = world.Buildings.Revision;
        var fitted = (HashSet<string>)Get(work, "_fitted")!;
        Check.True(!fitted.Contains(b.Id), "stowed building should not have been fitted yet");

        b.Stowed = false; // does not bump Buildings.Revision; bounded tick bucket must catch it
        SetTick(world, 120); // % 10 == 0 and past the bounded tick bucket
        Call(work, "UpdateHalls", world);
        Check.Equal(rev, world.Buildings.Revision, "Stowed toggle bumped Buildings.Revision");
        Check.True(fitted.Contains(b.Id), "hall cache missed building unstowed after stamp latch");
    }

    static void HallCacheRetriesAfterCap(Game game)
    {
        using var world = game.NewWorld();
        var cave = game.FindCave(world, CaveKind.Base, 7300021);
        var work = world.SystemOf<DigWork>()!;
        work.Caves = [cave];
        var b = FindHallBuilding(game, world, cave, work);
        world.Buildings.Add(b);

        // Fill terrain patches to MaxPatches so UpdateHalls breaks on the cap before making pieces.
        var pad = new TerrainPatch[WorldTerrain.MaxPatches];
        for (int i = 0; i < pad.Length; i++) pad[i] = new TerrainPatch($"pad-{i}", i * 2, 0, 1, 1, new ushort[] { 1 });
        typeof(WorldTerrain).GetProperty("Patches", AnyInstance)!.SetValue(world.Terrain, TerrainPatches.Of(pad));
        Check.True(world.Terrain.Patches.Count >= WorldTerrain.MaxPatches, "patch padding did not reach MaxPatches");

        int digsBefore = work._digs.Count;
        SetTick(world, 10);
        Call(work, "UpdateHalls", world);
        Check.Equal(digsBefore, work._digs.Count, "hall pieces should have been capped by MaxPatches");

        // Space frees without any Buildings.Revision change; next 10-tick pass must resume and fit b.
        typeof(WorldTerrain).GetProperty("Patches", AnyInstance)!.SetValue(world.Terrain, TerrainPatches.Empty);
        SetTick(world, 20);
        Call(work, "UpdateHalls", world);
        Check.True(work._digs.Count > digsBefore && work._digs.Any(d => d.Building == b.Id), "hall was never retried after MaxPatches cap break");
    }

    static void RunClaimAt(World world, Cave c, string mod, long tick)
    {
        SetTick(world, tick);
        SortedDictionary<int, List<Vector3>>? players = null;
        CaveLife.Update(world, c, world.SystemOf<PopulationSystem>()!.Data, mod, 30, (_, _) => { }, ref players);
    }

    static int HumanFaction(Game game, World world)
    {
        for (int f = 0; f < game.Data.Factions.Count; f++)
            if (world.Players.Of(f) is not null) return f;
        return -1;
    }

    static BuildSite PlayerHouse(World world, Game game, Vector3 pos, string id)
    {
        var site = new BuildSite { Id = id, Record = game.Db.OfType(FcsRecordType.Building).First().StringId, Materials = [], Position = pos, Owner = HumanFaction(game, world), Complete = true };
        world.Buildings.Add(site);
        return site;
    }

    static void CaveClaimOwnerEdit(Game game)
    {
        using var world = game.NewWorld();
        var c = game.FindCave(world, CaveKind.Den, 7300031);
        game.AddPlayer(world, c.Mouth - c.Forward * 60);
        int pf = HumanFaction(game, world);
        Check.True(pf >= 0, "no human faction registered in world.Players");
        var b = PlayerHouse(world, game, c.Rooms[0], "claim-house-1");
        long t0 = c.Seed % 40;

        RunClaimAt(world, c, game.Mod, t0);
        Check.Equal(pf, c.Owner, "cave should be claimed by player building inside it");

        int other = -1;
        for (int f = 0; f < game.Data.Factions.Count; f++)
            if (world.Players.Of(f) is null) { other = f; break; }
        Check.True(other >= 0, "no non-player faction found");
        b.Owner = other; // direct Owner edit does not bump Buildings.Revision

        RunClaimAt(world, c, game.Mod, t0 + 400);
        Check.True(c.Owner != pf, $"cave Owner stayed {c.Owner} (expected change from {pf}) after Owner edit to {other}; ClaimRevision={c.ClaimRevision} Rev={world.Buildings.Revision} Buildings.Count={world.Buildings.All.Count} Holds={c.Holds(b.Position)}");
    }

    static void CaveClaimMove(Game game)
    {
        using var world = game.NewWorld();
        var c = game.FindCave(world, CaveKind.Den, 7300041);
        game.AddPlayer(world, c.Mouth - c.Forward * 60);
        int pf = HumanFaction(game, world);
        Check.True(pf >= 0, "no human faction registered in world.Players");
        var b = PlayerHouse(world, game, c.Rooms[0], "claim-house-2");
        long t0 = c.Seed % 40;

        RunClaimAt(world, c, game.Mod, t0);
        Check.Equal(pf, c.Owner, "cave should be claimed before move");

        world.Buildings.Move(b, b.Position + new Vector3(5000, 0, 0), b.Rotation);

        RunClaimAt(world, c, game.Mod, t0 + 400);
        Check.True(c.Owner != pf, $"cave Owner stayed {c.Owner} (expected change from {pf}) after building moved to {b.Position}; ClaimRevision={c.ClaimRevision} Rev={world.Buildings.Revision} Holds={c.Holds(b.Position)} Across={c.Across(b)} InBuildings={world.Buildings.Find(b.Id) is not null}");
    }

    #endregion

    #region Indoors cache

    static void IndoorsPairAtomic(Game game)
    {
        using var world1 = game.NewWorld();
        using var world2 = game.NewWorld();
        var sight1 = world1.Sight;
        var sight2 = world2.Sight;
        var refresh = typeof(Indoors).GetMethod("Refresh", AnyStatic)!;
        refresh.Invoke(null, [sight1, world1]);
        refresh.Invoke(null, [sight2, world2]);

        bool ok1 = Indoors.TryGetMap(sight1, out var m1), ok2 = Indoors.TryGetMap(sight2, out var m2);
        Check.True(ok1 && ok2 && !ReferenceEquals(m1, m2), "two sights must map to two distinct maps");
        object expected1 = m1!, expected2 = m2!;

        int mismatches = 0;
        Parallel.For(0, 8, _ =>
        {
            for (int i = 0; i < 50_000; i++)
            {
                if ((i & 1) == 0)
                {
                    if (!Indoors.TryGetMap(sight1, out var got) || !ReferenceEquals(got, expected1)) Interlocked.Increment(ref mismatches);
                }
                else
                {
                    if (!Indoors.TryGetMap(sight2, out var got) || !ReferenceEquals(got, expected2)) Interlocked.Increment(ref mismatches);
                }
            }
        });
        Check.Equal(0, mismatches, "parallel TryGetMap returned a torn sight/map pair");
    }

    #endregion

    #region Hot-path caches and survey bounds

    static (int Column, int Row) SampleCell(float x, float z)
    {
        var (column, row) = WorldLayout.ToSample(x, z);
        return ((int)Math.Round(column), (int)Math.Round(row));
    }

    static void SettledCacheFollowsHidden(Game game)
    {
        using var world = game.NewWorld();
        var work = world.SystemOf<DigWork>()!;
        var places = world.SystemOf<TownPlaces>()!;
        var cave = game.FindCave(world, CaveKind.Empty, 7000001);
        var town = game.FindCave(world, CaveKind.Town, 5000001, c => c.Chambered);
        work.Caves = [cave];
        places._places.Add(5, new(5, 1, town.Mouth) { Hidden = town, Ready = true });
        Set(places, "_hidden", 1);
        Set(places, "_hiddenVersion", (int)Get(places, "_hiddenVersion")! + 1);

        var combined = work.Settled(world);
        Check.Equal(2, combined.Length, "settled caves with one hidden town");
        Check.True(ReferenceEquals(cave, combined[0]) && ReferenceEquals(town, combined[1]), "settled order: world caves then hidden towns");
        Check.True(ReferenceEquals(combined, work.Settled(world)), "settled array should be reused while caves and hidden towns stay the same");

        places._places[5].Hidden = null;
        Set(places, "_hidden", 0);
        Set(places, "_hiddenVersion", (int)Get(places, "_hiddenVersion")! + 1);
        var opened = work.Settled(world);
        Check.Equal(1, opened.Length, "settled caves after the hidden town opens");
        Check.True(ReferenceEquals(cave, opened[0]), "opened town should no longer be listed as hidden");

        places._places[5].Hidden = town;
        Set(places, "_hidden", 1);
        Set(places, "_hiddenVersion", (int)Get(places, "_hiddenVersion")! + 1);
        var extra = new Cave("extra", 4242,
            [new Segment(new Vector2(0, 0), new Vector2(200, 0), 100, 100, 40, 40, 30, 30)],
            new Vector2(0, 0), new Vector2(1, 0), 20);
        work.Caves = [cave, extra];
        var grown = work.Settled(world);
        Check.Equal(3, grown.Length, "settled caves after the world cave array grew");
        Check.True(ReferenceEquals(extra, grown[1]) && ReferenceEquals(town, grown[2]), "grown settled array should follow the new caves");
        Check.True(!ReferenceEquals(combined, grown), "settled array must be rebuilt when the world caves change");
    }

    static void SurveyBounds(Game game)
    {
        using var world = game.NewWorld();
        var cases = new[]
        {
            game.FindCave(world, CaveKind.Empty, 7000001),
            game.FindCave(world, CaveKind.Ruin, 7000002),
            game.FindCave(world, CaveKind.Town, 5000001, c => c.Chambered),
        };
        float step = WorldLayout.SampleSpacing;
        foreach (var cave in cases)
        {
            var (min, max) = cave.Bounds;
            var (c0, r0) = SampleCell(min.X - step, min.Y - step);
            var (c1, r1) = SampleCell(max.X + step, max.Y + step);
            var (oldC0, oldR0) = SampleCell(cave.Origin.X - cave.Reach, cave.Origin.Z - cave.Reach);
            var (oldC1, oldR1) = SampleCell(cave.Origin.X + cave.Reach, cave.Origin.Z + cave.Reach);
            for (int row = Math.Min(oldR0, oldR1); row <= Math.Max(oldR0, oldR1); row++)
                for (int column = Math.Min(oldC0, oldC1); column <= Math.Max(oldC0, oldC1); column++)
                {
                    if (column >= Math.Min(c0, c1) && column <= Math.Max(c0, c1) && row >= Math.Min(r0, r1) && row <= Math.Max(r0, r1)) continue;
                    var (x, z) = WorldLayout.FromSample(column, row);
                    float clearance = cave.Clearance((float)x, (float)z);
                    Check.True(clearance < -step, $"{cave.Id}: sample ({column}, {row}) outside the cave AABB is inside its survey square (clearance {clearance:0.0})");
                }
        }
    }

    #endregion

    static void TownMouthFloor(Game game)
    {
        var segments = new[]
        {
            new Segment(new Vector2(0, 0), new Vector2(200, 0), 100, 100, 40, 40, 30, 30),
            new Segment(new Vector2(200, 0), new Vector2(300, 0), 220, 220, TownPlan.SquareWidth, TownPlan.SquareEnd, 120, 120),
        };
        var mouth = new Vector2(150, 0);
        var town = new Cave("town-mouth", 4242, segments, mouth, new Vector2(1, 0), 20) { Kind = CaveKind.Town };
        var den = new Cave("den-mouth", 4242, segments, mouth, new Vector2(1, 0), 20) { Kind = CaveKind.Den };
        float expected = town.FloorAt(mouth.X, mouth.Y);
        Check.True(MathF.Abs(expected - den.FloorAt(mouth.X, mouth.Y)) > 1f, "test layout must produce different chambered vs den floor at mouth");
        Check.True(MathF.Abs(town.MouthFloor - expected) < 0.01f, $"MouthFloor computed for wrong Kind: {town.MouthFloor} vs FloorAt {expected}");
    }
}
