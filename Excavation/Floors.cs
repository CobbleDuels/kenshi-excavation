using System.Numerics;
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Carriers;
using Meitou.Simulation.Navigation;
using Meitou.Simulation.Ragdolls;

namespace Excavation;

sealed record FloorGeometry(DigView Lower, Vector3 Origin, CarrierFloor Slab, NavBox[] Slabs, NavBox Ramp)
{
    internal string Key => "floor-" + Lower.Id;
    internal NavRuntimeShape Navigation => new(Key, Origin, Slabs);
    internal CarrierId RampId => Slab.Carrier with { Number = -Slab.Carrier.Number };

    internal static FloorGeometry Create(uint owner, DigView lower, DigView upper)
    {
        var link = lower.Below!;
        var origin = new Vector3(link.Head.X, link.Upper, link.Head.Y);
        var slabs = link.Slabs(lower, upper);
        var areas = slabs.Select(box =>
        {
            var center = new Vector2(box.Centre.X - origin.X, box.Centre.Z - origin.Z);
            var half = new Vector2(box.Half.X, box.Half.Z);
            return new FloorArea(center - half, center + half);
        }).ToArray();
        var id = new CarrierId(owner, Net.Number(lower.Id));
        return new(lower, origin, new(id, origin, Quaternion.Identity, 0, areas), slabs, link.RampBox(lower.Plan.Forward, lower.Floor));
    }

    internal void AddCollision(MovingObstacles obstacles)
    {
        if (Slabs.Length != 0)
            obstacles.Set(Slab.Carrier, [.. Slabs.Select(b => new MovingObstacles.Part(b.Centre - Origin, 2 * b.Half))],
                Origin, Quaternion.Identity, Vector3.Zero, Vector3.Zero);
        obstacles.Set(RampId, [new(Vector3.Zero, Ramp.Half * 2)], Ramp.Centre, Ramp.Rotation, Vector3.Zero, Vector3.Zero);
    }
}

public sealed partial class DigWork
{
    readonly uint _floorOwner = CarrierId.OwnerOf(mod);
    TerrainPatches? _floorPatches;
    readonly Dictionary<string, FloorGeometry> _floors = new(StringComparer.Ordinal);

    void PublishFloors(World world)
    {
        var patches = world.Terrain.Patches;
        if (ReferenceEquals(patches, _floorPatches)) return;
        _floorPatches = patches;
        if (_floors.Count == 0 && !_digs.Exists(d => d.Below is not null && d.Started)) return;

        var obstacles = world.SystemOf<RagdollSystem>()?.Obstacles;
        var views = _digs.Select(d => d.View()).ToArray();
        var next = new Dictionary<string, FloorGeometry>(StringComparer.Ordinal);
        var byId = views.ToDictionary(d => d.Id, StringComparer.Ordinal);
        foreach (var dig in views)
        {
            if (dig is not { Started: true, Below: { } link } || !byId.TryGetValue(link.Parent, out var upper)
                || patches.Find(PatchId(dig.Id)) is null) continue;
            var geometry = _floors.GetValueOrDefault(dig.Id);
            if (geometry is null)
            {
                geometry = FloorGeometry.Create(_floorOwner, dig, upper);
                if (obstacles is not null) geometry.AddCollision(obstacles);
            }
            next.Add(dig.Id, geometry);
        }

        if (obstacles is not null)
            foreach (var floor in _floors.Values.Where(f => !next.ContainsKey(f.Lower.Id)))
            {
                obstacles.Remove(floor.Slab.Carrier);
                obstacles.Remove(floor.RampId);
            }
        if (_floors.Keys.SequenceEqual(next.Keys)) return;
        _floors.Clear();
        foreach (var (id, floor) in next) _floors.Add(id, floor);
        world.CarrierSpaces.SetFloors(_floorOwner, [.. _floors.Values.Where(f => f.Slabs.Length > 0).Select(f => f.Slab)]);
    }

    string? FloorObstruction(World world, Dig dig, bool opening, bool checkPeople = true)
    {
        var link = dig.Below!;
        var corridor = link.Cut(dig.Plan.Forward);
        var upper = _digs.Find(d => d.Id == link.Parent);
        if (opening && upper is null) return "The upper excavation is gone";

        bool InCut(Vector3 p) => dig.Covers(new(p.X, p.Z), 18) || Dig.Covers(corridor, new(p.X, p.Z), 18);
        bool Supported(Vector3 p)
        {
            var point = new Vector2(p.X, p.Z);
            return MathF.Abs(p.Y - link.Upper) < 10 && upper?.IsOpenAt(point) == true && !link.Opens(point, dig.Plan.Forward, 9);
        }

        if (world.Buildings.All.Any(b => !b.Stowed && b.Carried is null && InCut(b.Position) && (opening || !Supported(b.Position))))
            return "Dismantle the buildings in the excavation and ramp first";
        if (!checkPeople) return null;
        if (world.GroundItems.All.Any(i => InCut(i.Position) && (!opening || !Supported(i.Position))))
            return "Clear the ground items from the excavation first";
        var table = world.Characters;
        for (int i = 0; i < table.HighWater; i++)
            if (table.Cold(i) is not null && table.Next[i].Position is var p && InCut(p) && !Supported(p))
                return "Clear the excavation and ramp, then try again";
        if (_vehicles.At(world, p => InCut(p) && !(opening && Supported(p with { Y = MathF.Min(p.Y, MathF.Max(link.Upper, p.Y - 30)) }))))
            return "Drive the vehicle away from the excavation and ramp first";
        return null;
    }
}
