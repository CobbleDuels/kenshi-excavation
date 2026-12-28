using Meitou.Data.World;
using Meitou.Modding;

namespace Excavation;

/// Reuses the raw samples that neighboring corridors and failed layouts read from the same terrain snapshot.
sealed class CaveGround(Func<int, int, ushort> land, int size, TerrainPatches patches)
{
    readonly Dictionary<int, ushort> _samples = [];

    internal CaveGround(TerrainHeightmap map, TerrainPatches patches) : this((column, row) => Untouched(map, column, row), map.Size, patches) { }

    /// The land with these patches on it, from the game's own map, or from what every mod may read when that map is out of reach.
    internal static CaveGround Of(ModTerrain terrain, TerrainPatches patches) =>
        Hooks.Run<CaveGround?>("the map of the land", null, () => new(terrain._host.Patched, patches)) ?? new(Pieces(terrain), WorldLayout.HeightmapSize, patches);

    /// A sample as the world was made: what TerrainHeightmap.Sample gives without patches.
    static ushort Untouched(TerrainHeightmap map, int column, int row) =>
        map.Repair is { } repair && repair.TryGet(column, row, out var value) ? value : map.Image.ReadSample(column, row);

    /// The same, in pieces: the game reads a whole row of the map for each row asked for.
    static Func<int, int, ushort> Pieces(ModTerrain terrain)
    {
        const int side = 32;
        var pieces = new Dictionary<(int, int), ushort[]>();
        return (column, row) =>
        {
            var at = (column / side, row / side);
            if (!pieces.TryGetValue(at, out var piece)) pieces[at] = piece = terrain.ReadBaseSamples(at.Item1 * side, at.Item2 * side, side, side);
            return piece[row % side * side + column % side];
        };
    }

    ushort Sample(int column, int row)
    {
        int key = row * size + column;
        if (_samples.TryGetValue(key, out var value)) return value;
        if (!patches.TryGet(column, row, out value)) value = land(column, row);
        _samples.Add(key, value);
        return value;
    }

    internal float HeightAt(float x, float z)
    {
        // Match TerrainHeightmap.HeightAt: interpolate raw values in double precision, then convert once.
        double scale = (size - 1) / (double)WorldLayout.WorldSize;
        double u = Math.Clamp(((double)x + WorldLayout.HalfWorldSize) * scale, 0, size - 1);
        double v = Math.Clamp(((double)z + WorldLayout.HalfWorldSize) * scale, 0, size - 1);
        int c = Math.Min((int)u, size - 2), r = Math.Min((int)v, size - 2);
        double fu = u - c, fv = v - r;
        double h = Sample(c, r) * (1 - fu) * (1 - fv) + Sample(c + 1, r) * fu * (1 - fv) +
                   Sample(c, r + 1) * (1 - fu) * fv + Sample(c + 1, r + 1) * fu * fv;
        return (float)(h * (WorldLayout.MaxHeight / ushort.MaxValue));
    }
}
