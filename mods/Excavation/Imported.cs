using Meitou.Data.Save;
using Meitou.Data.World;
using Meitou.Modding;
using Meitou.Simulation;

namespace Excavation;

/// Importing a save makes a new world and leaves the data of the mods and the changed terrain behind, while the squads and their buildings come along.
/// So the mod reads its own part of the old save itself: a base would be buried otherwise.
static class Imported
{
    /// What a system wrote into the save this world was imported from; null for any other world, and for a save without it.
    internal static Stream? Open(World world, string mod, string system)
    {
        if (world.Start is not { Kind: WorldStartKind.Import, SaveFolder: { } path }) return null;
        try
        {
            var folder = SaveFolder.Open(path);
            string name = SaveFolder.ModDataName(mod);
            return folder.ModDataFiles.Any(f => f.Id == mod) && ModSaveFile.Read(folder.ReadAllBytes(name)).TryGetValue(system, out var data) ? new MemoryStream(data, writable: false) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Console.Error.WriteLine($"mod       {mod}: '{system}' of the imported save not read: {e.Message}");
            return null;
        }
    }
}

public sealed partial class DigWork : IWorldReady
{
    /// The terrain an imported world was loaded with, until its first tick.
    TerrainPatches? _uncut;

    public void Ready(World world, bool fromSave)
    {
        if (_readDigs || Imported.Open(world, mod, "digs") is not { } data) return; // the game brought them itself, or there are none
        Read(data);
        // The residents and their furniture stayed in the old world: who lived in a cave is drawn again. A cleared cave stays empty, and one with an owner stays theirs.
        foreach (var c in Caves)
        {
            bool lived = c.Groups.Count > 0 && c.Owner < 0;
            c.Groups.Clear();
            c.Furniture.Clear();
            c.TownPosts.Clear();
            (c.Furnished, c.LegacyFurniture, c.LootWave, c.EmptyChecks) = (false, false, null, 0);
            if (lived) (c.Populated, c.Who, c.Animal) = (false, "", false);
        }
        // The terrain stayed behind too. Caves first: the digs that open into them were cut later.
        foreach (var c in Caves) QueueCut(world, c.Trench(terrain.ReadSamples), c.Id);
        foreach (var dig in _digs)
            if (dig.Started && (dig.Building is null || dig.HasSoil)) QueueCut(world, dig.Terrain(), dig.Id);
        // Right away: the rock is drawn from the ground of the first tick. The people loaded on top of the caves only go down in that tick.
        _uncut = world.Terrain.Patches;
        world.Terrain.Take(_cuts);
        PublishFloors(world);
        _cuts.Clear();
        _checkTerrain = false;
    }
}

/// The ore left in each cave and what is known about it.
sealed partial class Ore : IWorldReady
{
    public void Ready(World world, bool fromSave)
    {
        if (_rocks.Count == 0 && Imported.Open(world, _mod, "ore") is { } data) Read(data);
    }
}
