using Meitou.Data.World;

namespace Excavation;

/// The mountain as it is drawn: whole over the digs and the caves, open only where they come out. In the real ground each of them is a trench.
static class Outside
{
    internal static TerrainPatches Of(TerrainPatches patches, string mod, IEnumerable<DigView> digs, IReadOnlyList<Cave> caves,
        Func<DigView, TerrainPatch?> mouth, Func<Cave, TerrainPatch, TerrainPatch> entrance)
    {
        foreach (var o in digs)
            if (o.Below is not null) patches = patches.Without(mod + "/" + o.Id);
            else if (!o.Downward && !o.IsRamp)
            {
                patches = patches.Without(mod + "/" + o.Id);
                if (mouth(o) is { } open) patches = patches.With(open);
            }
        foreach (var cave in caves)
        {
            string id = mod + "/" + cave.Id;
            if (patches.Find(id) is { } trench) patches = patches.Without(id).With(entrance(cave, trench));
        }
        // The way down to a gate is dug into the trench of the cave.
        foreach (var way in patches.All)
            if (way.Id.StartsWith(mod + "/" + Fused.WayPrefix, StringComparison.Ordinal)) patches = patches.Without(way.Id).With(way);
        return patches;
    }
}
