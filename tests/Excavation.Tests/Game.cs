using System.Numerics;
using Meitou.Content;
using Meitou.Data;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay;
using Meitou.Data.Save;
using Meitou.Data.World;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Population;
using Meitou.Simulation.Saving;

namespace Excavation.Tests;

/// The game's simulation with the mod in it and the real map, without a window.
sealed class Game : IDisposable
{
    readonly WorldLevelData _levels;
    readonly TerrainHeightmap _map;
    readonly OpenGroundWalkability _walk;
    readonly ModHost _mods;
    readonly ModTerrain _terrain;
    readonly Lock _gate = new();
    readonly string _scratch = Directory.CreateTempSubdirectory("excavation-tests-").FullName;
    World? _world;

    public ModTerrain Terrain => _terrain;
    public GameDatabase Db { get; }
    public PopulationData Data { get; }
    public List<string> Faults { get; } = [];
    public string Mod => _mods.Mods[0].Manifest.Id;
    public string Version => _mods.Mods[0].Manifest.Version?.ToString() ?? "?";
    public Meitou.Simulation.Network.ModCommands Commands => _mods.Simulation!.Commands;
    public int Player => Data.PlayerFaction;

    /// Has the vehicles of other mods (VehicleFramework and MadBeep) too.
    public bool HasVehicles { get; }

    public Game(string kenshi, string mod, string? vehicles = null)
    {
        var install = GameInstall.Open(kenshi);
        List<ModInfo> enabled = [new ModInfo("Excavation", Path.Combine(mod, "Excavation.mod"), ModSource.Local)];
        if (HasVehicles = vehicles is not null)
            foreach (string name in new[] { "VehicleFramework", "MadBeep" })
                enabled.Add(new ModInfo(name, Path.Combine(vehicles!, name, name + ".mod"), ModSource.Local));
        _mods = ModHost.Prepare(enabled);
        // The mod changes the game's data while it loads, as in the game.
        Db = GameDatabase.Load(LoadOrder.FromInstall(install), data => _mods.EditData(data, enabled.Select(m => m.Name).ToHashSet()));
        _levels = WorldLevelData.Load(install, includeInteriors: true);
        _map = TerrainHeightmap.Open(install);
        var buildings = TownBuildings.Build(Db, _levels, new(Db, _levels.Interiors), (x, z) => Height((float)x, (float)z));
        Data = PopulationData.Create(Db, _levels.Towns().ToList(), new GeneratedAppearances(Db, install.Root), biomes: BiomeMap.Create(Db, WeatherAreas.Load(install)),
            buildings: buildings, roads: _levels.Roads(), townZones: _levels.TownZones(), level: _levels.Level);
        _mods.Start(new ModHostOptions(enabled, Db, Data, () => _world!));
        if (_mods.Mods.Count == 0) throw new InvalidOperationException("The game did not load the mod: " + string.Join("; ", _mods.Notices));
        if (_mods.Mods.Count != enabled.Count) throw new InvalidOperationException("The game did not load the vehicles: " + string.Join("; ", _mods.Notices));
        _mods.Terrain.Install = install;
        _terrain = new(_mods.Terrain, () => _world, Mod);
        _walk = new(Height);
        WaitForAssets();
    }

    static void WaitForAssets() => Halls.TownAssets?.Wait();

    /// The ground as it is now, with what the mod dug out of it.
    public float Height(float x, float z)
    {
        lock (_gate) return _map.HeightAt(x, z);
    }

    public float Height(Vector2 p) => Height(p.X, p.Y);

    /// Before each test: no clans, no digs in the ground, no errors.
    public void Reset()
    {
        Data.Relations.DropClans();
        TerrainEditLayer.Shared.Publish(TerrainPatches.Empty);
        Faults.Clear();
    }

    #region Worlds

    public World NewWorld()
    {
        TerrainEditLayer.Shared.Publish(TerrainPatches.Empty);
        var systems = StandardSystems.Build(Data, _walk, new StandardSystemOptions
        {
            SynchronousPaths = true, Extensions = _mods.Simulation, Population = new PopulationSettings { Background = false },
        }).Systems;
        _world = new(new WorldSettings { Seed = 1, Threads = 1, MinPartitionSize = 32, PublishSnapshots = false }, _walk, systems);
        _world.Terrain.PublishTo(TerrainEditLayer.Shared);
        return _world;
    }

    public void Run(World world, int ticks, Action<int>? each = null)
    {
        for (int i = 0; i < ticks; i++)
        {
            world.RunTick();
            each?.Invoke(i);
        }
        // Not the notices: the game gives one for a mod and is silent about what stops after it.
        for (int i = 0; i < world.Systems.Count; i++)
            if (world.ModFaults.IsStopped(i)) Faults.Add($"{world.Systems[i].GetType().Name} stopped after an error (see above)");
    }

    /// What the mod writes into a save, by system.
    public Dictionary<string, byte[]> ModData(World world)
    {
        var files = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        _mods.CaptureSaveData(world, files);
        return ModSaveFile.Read(files[Mod]);
    }

    public void Restore(World world, Dictionary<string, byte[]> data) => _mods.RestoreSaveData(world,
        new Dictionary<string, byte[]> { [Mod] = ModSaveFile.Write([.. data.Select(e => (e.Key, e.Value))]) });

    /// Saves the world to a folder of its own.
    public string Save(World world, string name)
    {
        string folder = Path.Combine(_scratch, name);
        if (Directory.Exists(folder)) Directory.Delete(folder, true);
        var save = SaveCapture.Capture(world, Data, new SaveClock(1, 12, 0));
        _mods.CaptureSaveData(world, save.ModData);
        save.Write(folder);
        return folder;
    }

    /// null for the options: loads the save instead of importing it.
    public World Open(string folder, ImportOptions? import)
    {
        var save = SaveGame.Load(SaveFolder.Open(folder));
        if (import is { } options) save = SaveImport.Filter(save, options, Data);
        var world = NewWorld();
        SaveLoader.Load(world, save, Data, new SaveLoadOptions { Appearances = Data.Appearances });
        _mods.RestoreSaveData(world, save.ModData);
        world.TellReady(new WorldStart(import is null ? WorldStartKind.Load : WorldStartKind.Import, folder));
        return world;
    }

    #endregion

    #region Places

    /// A place of the map where the mod's own generator fits such a cave. Always the same one.
    public Cave FindCave(World world, CaveKind kind, int seed, Func<Cave, bool>? fits = null)
    {
        var dice = new Random(5);
        for (int tries = 0; tries < 20000; tries++, seed++)
        {
            var p = new Vector2(dice.NextSingle() - 0.5f, dice.NextSingle() - 0.5f) * (WorldLayout.WorldSize * 0.8f);
            if (Height(p) < 200) continue;
            var ground = new CaveGround(_mods.Terrain.Patched, world.Terrain.Patches);
            var candidate = kind == CaveKind.Town ? Scatterer.Look(p, ground, seed, Data) : new(p, Scatterer.Climb(p, ground), ground, new(seed, kind, ground.HeightAt));
            if (candidate is null) continue;
            Cave? cave = null;
            for (int i = 0; i < 20000 && !candidate.Advance("cave-" + seed, out cave); i++) { }
            if (cave is null || fits?.Invoke(cave) == false) continue;
            cave.Accessible = true;
            return cave;
        }
        throw new TestFailed($"no place found for a cave of kind {kind}");
    }

    /// A finished room dug down from the surface.
    public Dig? DigDown(string id, Vector2 at, Vector2 forward, int owner, float depth = 40)
    {
        if (Dig.Create(id, new(Shape.Known[3], at, forward), Height(at) - depth, true, _terrain.ReadSamples) is not { } dig) return null;
        foreach (var bite in dig._bites) bite.Done = bite.Volume;
        dig.Owner = owner;
        return dig;
    }

    /// Somebody of the player's stands there, and the camera looks at them.
    public void AddPlayer(World world, Vector2 at)
    {
        string player = Data.FactionRecord(Player).Id;
        var person = Db.OfType(FcsRecordType.Character).First(r => Data.Appearances!.Create(r.StringId, player, 1) is not null);
        world.SystemOf<PopulationSystem>()!.SpawnSandbox(world, person.StringId, at, player: true);
        world.ViewPosition = new Vector3(at.X, Height(at), at.Y);
        world.Commands.Enqueue(new FocusCommand(world.ViewPosition.Value) { Tick = world.Tick });
    }

    #endregion

    public void Dispose() => Directory.Delete(_scratch, true);
}
