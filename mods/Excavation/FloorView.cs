using System.Numerics;
using Meitou.Data.World;
using Meitou.Modding;
using Meitou.Simulation.Carriers;
using Meitou.Simulation.Navigation;

namespace Excavation;

/// Installs the same server-approved floors on the host and each viewing client.
sealed class FloorView(ModContext context)
{
    readonly uint _owner = CarrierId.OwnerOf(context.Id);
    readonly Dictionary<string, (FloorGeometry Floor, bool Installed, ModMesh[]? Slab, ModMesh[]? Ramp)> _draw = new(StringComparer.Ordinal);
    DigLayouts? _layout;
    TerrainPatches? _patches;
    int _generation = -1, _world = -1;

    internal void Frame(ModFrame frame, DigLayouts? layout)
    {
        int generation = context.Navigation.Generation;
        if (_generation != generation || _world != frame.WorldNumber)
        {
            Clear();
            (_generation, _world) = (generation, frame.WorldNumber);
        }
        var patches = TerrainEditLayer.Shared.Current;
        if (!ReferenceEquals(layout, _layout) || !ReferenceEquals(patches, _patches))
        {
            (_layout, _patches) = (layout, patches);
            if (layout is null || _draw.Count > 0 || layout.Digs.Any(d => d.Below is not null && d.Started))
            {
                var active = layout?.Digs.Where(d => d is { Started: true, Below: not null }
                    && patches.Find(context.Id + "/" + d.Id) is not null).ToDictionary(d => d.Id) ?? [];
                foreach (string id in _draw.Keys.Where(id => !active.ContainsKey(id)).ToArray()) Remove(id);
                foreach (var (id, lower) in active)
                    if (!_draw.ContainsKey(id) && layout!.Digs.FirstOrDefault(d => d.Id == lower.Below!.Parent) is { } upper)
                        _draw.Add(id, (FloorGeometry.Create(_owner, lower, upper), false, null, null));
            }
        }

        Vector3 target = frame.CameraTarget;
        var hidden = new HashSet<CarrierId>();
        foreach (string id in _draw.Keys.ToArray())
        {
            var item = _draw[id];
            var floor = item.Floor;
            if (!item.Installed) item.Installed = floor.Slabs.Length == 0 || context.Navigation.Set(floor.Navigation);
            var link = floor.Lower.Below!;
            if (target.Y < floor.Origin.Y - 20 && target.Y > floor.Lower.Floor - 24
                && (floor.Lower.IsOpenAt(new(target.X, target.Z)) || link.Cut(floor.Lower.Plan.Forward).Contains(target.X, target.Z)))
                hidden.Add(floor.Slab.Carrier);

            if (Vector3.DistanceSquared(target, floor.Origin) < 3000 * 3000)
            {
                item.Slab ??= CaveView.FloorMesh(floor, floor.Slabs, floor.Key + "-slab");
                item.Ramp ??= CaveView.FloorMesh(floor, [floor.Ramp], floor.Key + "-ramp");
                if (item.Slab.Length > 0) context.Meshes.Draw(floor.Key, item.Slab, null, floor.Slab.Carrier);
                context.Meshes.Draw(floor.Key + "-ramp", item.Ramp);
            }
            _draw[id] = item;
        }
        frame.HiddenCarriers = hidden;
        CaveView.Floors = [.. _draw.Values.Select(x => (x.Floor, hidden.Contains(x.Floor.Slab.Carrier)))];
    }

    void Clear()
    {
        foreach (string id in _draw.Keys.ToArray()) Remove(id);
        (_layout, _patches) = (null, null);
    }

    void Remove(string id)
    {
        if (!_draw.Remove(id, out var item)) return;
        context.Navigation.Remove(item.Floor.Key);
        CaveView.RetireFloorMeshes(item.Slab, item.Ramp);
    }

    internal static Vector3 Normal(NavBox box) => Vector3.Transform(Vector3.UnitY, box.Rotation);

    internal static float? Surface(NavBox box, float x, float z)
    {
        var normal = Normal(box);
        var top = box.Centre + normal * box.Half.Y;
        float y = top.Y - ((x - top.X) * normal.X + (z - top.Z) * normal.Z) / normal.Y;
        var p = Vector3.Transform(new Vector3(x, y, z) - box.Centre, Quaternion.Conjugate(box.Rotation));
        return MathF.Abs(p.X) <= box.Half.X + 0.01f && MathF.Abs(p.Z) <= box.Half.Z + 0.01f ? y : null;
    }
}
