using System.Numerics;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Data.Gameplay.Ai;
using Meitou.Data.Gameplay.Construction;
using Meitou.Simulation;
using Meitou.Simulation.Carriers;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Production;

namespace Excavation;

readonly record struct Bench(Job Job, Vector2 At, string Clip);

/// The work of a town is there to be seen: whoever stands at the furniture of their trade does it, with the game's own movements. They are
/// told every 40 ticks with the rest of their day; between two times it only has to stop at once when they walk, fight or fall.
public sealed partial class DigWork
{
    readonly Dictionary<CharacterId, (string Clip, float Yaw, long Until)> _crafts = [];

    static string? ClipOf(Job job) => job switch
    {
        Job.Smith => Animation, // as at the game's weapon smith
        Job.Cook or Job.Medic => "medic", // as at its campfire
        Job.Farmer or Job.HiveWorker or Job.Technician or Job.Scholar => "generic use",
        Job.Trainer => "combatstance",
        _ => null,
    };

    /// The machines of the clan in its town, by the trade the game itself wants for them.
    internal static Bench[] Benches(World world, Cave cave, Dig[] rooms, int clan)
    {
        if (world.SystemOf<ProductionSystem>() is not { } production) return [];
        var all = new List<Bench>();
        foreach (var s in world.Buildings.All)
        {
            if (s.Owner != clan || s is not { Complete: true, Destroyed: false, Stowed: false } || !TownLife.IsInTown(cave, rooms, s.Position)
                || production.Data(s.Record) is not { } machine || TradeOf(machine) is not { } job) continue;
            all.Add(new(job, new(s.Position.X, s.Position.Z), machine.Animation));
        }
        return [.. all];
    }

    static Job? TradeOf(MachineData machine) => (StatsEnumerated)machine.Stat switch
    {
        StatsEnumerated.SmithingWeapon or StatsEnumerated.SmithingArmour or StatsEnumerated.SmithingBow => Job.Smith,
        StatsEnumerated.Cooking => Job.Cook,
        StatsEnumerated.Farming => Job.Farmer,
        StatsEnumerated.Science => Job.Scholar,
        StatsEnumerated.Medic => Job.Medic,
        StatsEnumerated.Robotics or StatsEnumerated.Engineering => Job.Technician,
        _ => machine.IsTraining ? Job.Trainer : null,
    };

    /// Whether there is something to do: a town of players shows what its smith and its cook really have on their hands.
    static bool Busy(Cave cave, Job job) => cave.Colony is null || job switch
    {
        Job.Smith => cave.Growth.Armory.Making != Making.None,
        Job.Cook => TownEconomy.Has(cave, Good.Food) > 0,
        _ => true,
    };

    /// Somebody is at work by a piece of furniture.
    internal void AtWork(World world, Cave cave, Job job, CharacterId id, CharacterCold cold, Vector3 at, Vector2 piece, string? movement = null)
    {
        var way = piece - new Vector2(at.X, at.Z);
        if ((movement ?? ClipOf(job)) is not { } clip || way.Length() > 60 || !Busy(cave, job) || !world.Characters.TryResolveNext(id, out int slot) || !Still(world, slot, cold)) return;
        long until = world.Tick + 50;
        _crafts[id] = (clip, MathF.Atan2(way.X, way.Y), until);
        cold.ModClip = new ModClip(clip, until);
    }

    static bool Still(World world, int slot, CharacterCold cold) =>
        world.Characters.Next[slot] is { Alive: true, Task: (byte)CharacterTask.Idle } && !cold.IsPlayer && TownLife.CanWalk(cold);

    void ShowCrafts(World world)
    {
        if (_crafts.Count == 0) return;
        List<CharacterId>? done = null;
        foreach (var (id, (clip, yaw, until)) in _crafts)
        {
            var cold = world.Characters.TryResolveNext(id, out int slot) ? world.Characters.Cold(slot) : null;
            if (cold is not null && world.Tick <= until && Still(world, slot, cold)) world.Characters.Next[slot].Yaw = yaw;
            else
            {
                if (cold?.ModClip is { } now && now.Name == clip && now.Until == until) cold.ModClip = null;
                (done ??= []).Add(id);
            }
        }
        foreach (var id in done ?? []) _crafts.Remove(id);
    }
}

static partial class TownLife
{
    const float TurretReach = 26;

    /// Somebody of the player's is at the turret already.
    static bool Taken(World world, string turret, CharacterId but)
    {
        foreach (int s in world.Characters.Slots(ColdColumn.Player))
            if (s != but.Slot && world.Characters.Next[s].Alive && world.Characters.Cold(s)?.Gunning == turret) return true;
        return false;
    }

    /// The best shots go to the turrets of the town while it is attacked, and stay there as long as nobody is upon them. The game lets only its own
    /// towns and the player's characters man a turret, so they are held at it and given its gun the way a gunner of a vehicle is.
    static bool AtTurret(World world, Cave cave, Colony colony, int number, CharacterId id, CharacterCold cold, Vector3 at, bool wanted)
    {
        BuildSite? turret = null;
        var arms = cave.Growth.Defence.Arms;
        if (wanted && colony.Turrets.Length > 0 && CanWalk(cold) && cold.SlaveOwner < 0 && arms.Contains(number))
        {
            int post = arms.Where(cave.Growth.Folk.ContainsKey).OrderByDescending(a => cave.Growth.Folk[a].Of(Vocation.Archer)).ThenBy(a => a).TakeWhile(a => a != number).Count();
            if (post < colony.Turrets.Length && world.Buildings.Find(colony.Turrets[post]) is { Complete: true, Destroyed: false } site && world.Machines.Find(site.Id) is not { Broken: true } && !Pressed(world, cave, at) && !Taken(world, site.Id, id)) turret = site;
        }
        if (turret is null)
        {
            if (cold.CarriedTurret is not null) (cold.CarriedTurret, cold.ModHold) = (null, null);
            return false;
        }
        var facing = Vector3.Transform(Vector3.UnitZ, turret.Rotation);
        float yaw = MathF.Atan2(facing.X, facing.Z);
        if (cold.CarriedTurret?.Key != turret.Id && FlatDistance(at, new(turret.Position.X, turret.Position.Z)) > TurretReach)
        {
            (cold.CarriedTurret, cold.ModHold) = (null, null);
            var stand = turret.Position - facing * 12;
            if (world.Walkability.FloorNear(stand.X, stand.Z, turret.Position.Y, 14) is not { } floor) return false;
            if (cold.Running?.Row != TaskType.MoveCusOrdered || cold.OrderQueue.Front?.Point is not { } goal || Vector3.DistanceSquared(goal, floor) > 4) world.GiveOrder(id, TaskType.MoveCusOrdered, point: floor);
            return true;
        }
        if (cold.CarriedTurret?.Key != turret.Id)
        {
            cold.CarriedTurret = new(turret.Id, turret.Record);
            cold.ModHold = new(CarrierId.Of("excavation", number));
            world.Characters.Next[id.Slot].Yaw = yaw;
        }
        (cold.CarriedTurret!.Position, cold.CarriedTurret.Yaw) = (turret.Position, yaw);
        cold.ModClip = new ModClip("combatstance", world.Tick + 50);
        return true;
    }

    /// An enemy is so close that no turret helps any more.
    static bool Pressed(World world, Cave cave, Vector3 at)
    {
        foreach (var p in world.Platoons.All)
            if (p.State == Meitou.Simulation.Factions.PlatoonState.Loaded && p.ModTags.Values.Any(t => t.StartsWith(cave.Id + "/host/", StringComparison.Ordinal)))
                foreach (var m in Members(world, p)) if (m.Cold.Medical is not { Incapacitated: true } && Vector3.DistanceSquared(m.At, at) < 45 * 45) return true;
        return false;
    }
}
