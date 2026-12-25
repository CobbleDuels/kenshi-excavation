using System.Collections;
using System.Numerics;
using System.Reflection;
using Meitou.Simulation;

namespace Excavation.Tests;

/// The vehicles of other mods (VehicleFramework and Mad Beep) on what this mod digs. Only with --vehicles.
static class VehicleTests
{
    public static readonly (string, Action<Game>)[] All =
    [
        ("vehicle: stands on the mountain over a cave", OverCave),
        ("vehicle: stands on the mountain over a tunnel", OverTunnel),
        ("vehicle: still stands over a cave after loading", Loaded),
        ("vehicle: rests on the floor of a cave", InCave),
        ("vehicle: stands on the floor between two levels", BetweenLevels),
        ("vehicle: drives into a tunnel dug after it looked", g => Drive(g, inwards: true)),
        ("vehicle: drives into a cave", IntoCave),
        ("vehicle: drives out of a tunnel", g => Drive(g, inwards: false)),
        ("vehicle: a dig with one inside is not filled in", NotFilled),
    ];

    const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    /// VehicleFramework is not known here at build time.
    sealed class Car
    {
        readonly World _world;
        readonly object _system, _id;
        readonly Type _type;

        public Car(Game game, World world, string kind, Vector3 at, float yaw = 0)
        {
            _world = world;
            _system = world.Systems.First(s => s.GetType().Name == "VehicleSystem");
            _type = _system.GetType();
            var known = (IEnumerable)_type.GetProperty("Definitions")!.GetValue(_system)!;
            string name = known.Cast<object>().Select(e => (string)e.GetType().GetProperty("Key")!.GetValue(e)!).First(k => k.Contains(kind, StringComparison.OrdinalIgnoreCase));
            _id = _type.GetMethod("Spawn", Any)!.Invoke(_system, [world, name, at, yaw, null])!;
            Place(at, yaw);
        }

        /// The one that is there already.
        public Car(World world)
        {
            _world = world;
            _system = world.Systems.First(s => s.GetType().Name == "VehicleSystem");
            _type = _system.GetType();
            _id = Body.GetType().GetProperty("Id", Any)!.GetValue(Body)!;
        }

        void Send(string command, params object[] args)
        {
            var order = (SimCommand)Activator.CreateInstance(_type.Assembly.GetType("VehicleFramework.Vehicles." + command)!, args)!;
            _world.Commands.Enqueue(order with { Tick = _world.Tick });
        }

        public void Place(Vector3 at, float yaw) => Send("PlaceVehicle", _id, at, Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw));

        object Body => ((IEnumerable)_type.GetField("_vehicles", Any)!.GetValue(_system)!).Cast<object>().First();
        public Vector3 Position => (Vector3)Body.GetType().GetField("Position", Any)!.GetValue(Body)!;
        public string Route => string.Join(" ", new[] { "Failure", "Goal", "Final" }.Select(n => Body.GetType().GetProperty("Route", Any)?.GetValue(Body) is { } r
            ? $"{n}={r.GetType().GetField(n, Any)?.GetValue(r) ?? r.GetType().GetProperty(n, Any)?.GetValue(r)}" : ""));

        public void Man()
        {
            var cheat = _type.Assembly.GetType("VehicleFramework.Vehicles.VehicleCheat")!;
            Send("SetVehicleCheat", Enum.Parse(cheat, "FreeFuel"), true);
            int slot = Enumerable.Range(0, _world.Characters.HighWater).First(i => _world.Characters.Next[i].Alive && _world.Characters.Cold(i) is { IsPlayer: true });
            var who = _world.Characters.IdOf(slot);
            Check.True((bool)_type.GetMethods(Any).First(m => m.Name == "Seat" && m.GetParameters().Length == 4).Invoke(_system, [_world, _id, who, 0])!, "nobody could take the wheel");
        }

        public void DriveTo(Vector3 goal) => _type.GetMethod("DriveTo")!.Invoke(_system, [_id, (Vector3?)goal]);
    }

    /// Where the mountain is as it was made: what the player sees over a cave.
    static float Hill(World world, Vector2 p) => world.SystemOf<DigWork>()!.BaseHeight(p.X, p.Y);

    static void Stands(Game game, World world, Vector2 at)
    {
        float hill = Hill(world, at);
        Check.True(game.Height(at) < hill - 40, $"there is no hole under it: {game.Height(at)} under {hill}");
        var car = new Car(game, world, "mule", new(at.X, hill + 25, at.Y));
        game.Run(world, 60);
        var p = car.Position;
        Check.True(p.Y > Hill(world, new(p.X, p.Z)) - 5, $"it fell from {hill} to {p.Y}, the bottom is at {game.Height(new Vector2(p.X, p.Z))}");
    }

    static Cave Dug(Game game, World world)
    {
        var cave = game.FindCave(world, CaveKind.Empty, 7000001);
        var work = world.SystemOf<DigWork>()!;
        (work.Caves, work._checkTerrain) = ([cave], true);
        game.AddPlayer(world, cave.Mouth - cave.Forward * 200);
        world.TellReady(false);
        game.Run(world, 5);
        return cave;
    }

    static void OverCave(Game game)
    {
        using var world = game.NewWorld();
        var cave = Dug(game, world);
        var room = cave.Rooms.MaxBy(r => Hill(world, new(r.X, r.Z)) - game.Height(new Vector2(r.X, r.Z)));
        Stands(game, world, new(room.X, room.Z));
    }

    static void Loaded(Game game)
    {
        string folder;
        Vector2 at;
        float hill;
        using (var world = game.NewWorld())
        {
            var cave = Dug(game, world);
            var room = cave.Rooms.MaxBy(r => Hill(world, new(r.X, r.Z)) - game.Height(new Vector2(r.X, r.Z)));
            (at, hill) = (new(room.X, room.Z), Hill(world, new(room.X, room.Z)));
            _ = new Car(game, world, "mule", new(at.X, hill + 25, at.Y));
            game.Run(world, 60);
            folder = game.Save(world, "vehicle");
        }
        using var again = game.Open(folder, null);
        game.Run(again, 90);
        var p = new Car(again).Position;
        Check.True(p.Y > Hill(again, new(p.X, p.Z)) - 5, $"it fell from {hill} to {p.Y}");
    }

    static void InCave(Game game)
    {
        using var world = game.NewWorld();
        var cave = Dug(game, world);
        var room = cave.Rooms[0];
        float floor = game.Height(new Vector2(room.X, room.Z));
        var car = new Car(game, world, "rat", new(room.X, floor + 15, room.Z));
        game.Run(world, 60);
        Check.True(MathF.Abs(car.Position.Y - floor) < 25, $"it is at {car.Position.Y}, the floor at {floor}");
    }

    /// A tunnel into a hillside with flat ground in front: that place of the map has both.
    static (Dig Dig, Plan Plan) Tunnel(Game game, World world, bool now = true, Shape? shape = null)
    {
        Vector2 at = Planner.ToGrid(new(-99522, 85050)), forward = new(0, -1);
        var plan = new Plan(shape ?? Shape.Known[1], at, forward);
        var dig = Dig.Create("1", plan, game.Height(at), false, game.Terrain.ReadSamples) ?? throw new TestFailed("nothing to dig");
        dig.Owner = game.Player;
        if (now) Finish(world.SystemOf<DigWork>()!, dig);
        game.AddPlayer(world, at - forward * 300);
        world.TellReady(false);
        game.Run(world, 5);
        return (dig, plan);
    }

    static void Finish(DigWork work, Dig dig)
    {
        foreach (var bite in dig._bites) bite.Done = bite.Volume;
        work._digs.Add(dig);
        (work._lastId, work._checkTerrain) = (Math.Max(work._lastId, 1), true);
    }

    static void OverTunnel(Game game)
    {
        using var world = game.NewWorld();
        var (_, plan) = Tunnel(game, world);
        Stands(game, world, plan.ToMap(new(200, 0)));
    }

    static void NotFilled(Game game)
    {
        using var world = game.NewWorld();
        var (dig, plan) = Tunnel(game, world);
        var at = plan.ToMap(new(200, 0));
        _ = new Car(game, world, "rat", new(at.X, dig.Floor + 15, at.Y));
        game.Run(world, 30);
        var work = world.SystemOf<DigWork>()!;
        work.GiveUp(world, game.Player, dig.Id);
        Check.True(work._digs.Contains(dig), "it was filled in over a vehicle");
    }

    static void BetweenLevels(Game game)
    {
        using var world = game.NewWorld();
        // Wide enough to have floor left on both sides of the ramp.
        var wide = new Shape("Tunnel", [new(0, 288, 162)]);
        var (upper, plan) = Tunnel(game, world, shape: wide);
        var work = world.SystemOf<DigWork>()!;
        // The room below, reached by a ramp from the first part of the tunnel.
        var head = plan.ToMap(new(54, 0));
        var link = new FloorLink(upper.Id, head, 180, upper.Floor);
        var room = plan with { Shape = wide, Origin = plan.ToMap(new(36, 0)) };
        var lower = Dig.Create("2", room, upper.Floor - FloorLink.Depth, false, game.Terrain.ReadSamples, below: link) ?? throw new TestFailed("nothing to dig below");
        lower.Owner = game.Player;
        Finish(work, lower);
        work._lastId = 2;
        game.Run(world, 5);
        var slab = work._floors.Values.Single().Slabs.MaxBy(s => s.Half.X * s.Half.Z);
        var at = new Vector2(slab.Centre.X, slab.Centre.Z);
        Check.True(game.Height(at) < upper.Floor - 40, "there is nothing under the floor");
        var car = new Car(game, world, "rat", new(at.X, upper.Floor + 25, at.Y));
        game.Run(world, 60);
        Check.True(car.Position.Y > upper.Floor - 5, $"it fell from {upper.Floor} to {car.Position.Y}");
    }

    static void Drive(Game game, bool inwards)
    {
        using var world = game.NewWorld();
        var (dig, plan) = Tunnel(game, world, now: false);
        var (outside, inside) = (plan.ToMap(new(-300, 0)), plan.ToMap(new(200, 0)));
        float yaw = MathF.Atan2(plan.Forward.X, plan.Forward.Y);
        var car = new Car(game, world, "rat", new(outside.X, game.Height(outside) + 12, outside.Y), yaw);
        game.Run(world, 30);
        car.Man();
        // It has looked at the ground round here before the tunnel is there.
        var near = plan.ToMap(new(-250, 0));
        car.DriveTo(new(near.X, game.Height(near), near.Y));
        game.Run(world, 90);
        Finish(world.SystemOf<DigWork>()!, dig);
        game.Run(world, 10);
        if (!inwards)
        {
            car.Place(new(inside.X, dig.Floor + 12, inside.Y), yaw + MathF.PI);
            game.Run(world, 30);
        }
        Arrives(game, world, car, inwards ? inside : outside);
    }

    static void Arrives(Game game, World world, Car car, Vector2 goal)
    {
        car.DriveTo(new(goal.X, game.Height(goal), goal.Y));
        float left = float.MaxValue;
        for (int i = 0; i < 60 && left > 60; i++)
        {
            game.Run(world, 30);
            left = Vector2.Distance(new(car.Position.X, car.Position.Z), goal);
        }
        Check.True(left <= 60, $"it stopped {left:0} short of the place, at {car.Position} ({car.Route})");
        Check.True(MathF.Abs(car.Position.Y - game.Height(goal)) < 25, $"it is at {car.Position.Y}, the floor at {game.Height(goal)}");
    }

    static void IntoCave(Game game)
    {
        using var world = game.NewWorld();
        var cave = Dug(game, world);
        var outside = cave.Mouth - cave.Forward * 200;
        var car = new Car(game, world, "rat", new(outside.X, game.Height(outside) + 12, outside.Y), MathF.Atan2(cave.Forward.X, cave.Forward.Y));
        game.Run(world, 30);
        car.Man();
        Arrives(game, world, car, new(cave.Rooms[0].X, cave.Rooms[0].Z));
    }
}
