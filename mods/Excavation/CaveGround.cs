using Meitou.Data.World;

namespace Excavation;

/// Reuses the raw samples that neighboring corridors and failed layouts read from the same terrain snapshot.
sealed class CaveGround(TerrainHeightmap map, TerrainPatches patches)
{
    readonly Dictionary<int, ushort> _samples = [];

    ushort Sample(int column, int row)
    {
        int key = row * map.Size + column;
        if (_samples.TryGetValue(key, out var value)) return value;
        value = map.Sample(column, row, patches);
        _samples.Add(key, value);
        return value;
    }

    internal float HeightAt(float x, float z)
    {
        // Match TerrainHeightmap.HeightAt: interpolate raw values in double precision, then convert once.
        double scale = (map.Size - 1) / (double)WorldLayout.WorldSize;
        double u = Math.Clamp(((double)x + WorldLayout.HalfWorldSize) * scale, 0, map.Size - 1);
        double v = Math.Clamp(((double)z + WorldLayout.HalfWorldSize) * scale, 0, map.Size - 1);
        int c = Math.Min((int)u, map.Size - 2), r = Math.Min((int)v, map.Size - 2);
        double fu = u - c, fv = v - r;
        double h = Sample(c, r) * (1 - fu) * (1 - fv) + Sample(c + 1, r) * fu * (1 - fv) +
                   Sample(c, r + 1) * (1 - fu) * fv + Sample(c + 1, r + 1) * fu * fv;
        return (float)(h * (WorldLayout.MaxHeight / ushort.MaxValue));
    }
}
