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
        ("vehicle: no gap in the mountain over a cave", g => Gaps(g, CaveKind.Empty)),
        ("vehicle: no gap in the mountain over a town", g => Gaps(g, CaveKind.Town)),
        ("vehicle: crosses the mountain over a cave at speed", Crosses),
        ("vehicle: stands on the mountain over the way in", OverEntrance),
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

        public void Shove(Vector3 velocity) => Send("ShoveVehicle", _id, velocity);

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

    /// Each place where the ground is lower than the mountain the player sees there has to be closed for vehicles, but for the way in.
    static void Gaps(Game game, CaveKind kind)
    {
        using var world = game.NewWorld();
        var cave = game.FindCave(world, kind, 7000001);
        var work = world.SystemOf<DigWork>()!;
        (work.Caves, work._checkTerrain) = ([cave], true);
        game.AddPlayer(world, cave.Mouth - cave.Forward * 200);
        world.TellReady(false);
        game.Run(world, 5);
        _ = new Car(game, world, "rat", new(cave.Mouth.X - cave.Forward.X * 200, game.Height(cave.Mouth - cave.Forward * 200) + 15, cave.Mouth.Y - cave.Forward.Y * 200));
        game.Run(world, 5);
        var cover = Vehicles.s_cover!;
        var gaps = new List<(float Depth, Vector2 At)>();
        int holes = 0;
        var triangles = new List<Vector3>();
        foreach (var patch in cover.Ground.All)
            for (int r = patch.Row0; r < patch.Row1; r++)
                for (int c = patch.Column0; c < patch.Column1; c++)
                {
                    var (x, z) = Meitou.Data.World.WorldLayout.FromSample(c + 0.5, r + 0.5);
                    var at = new Vector2((float)x, (float)z);
                    float seen = Seen(cover, at), depth = seen - game.Height(at);
                    if (depth < 8) continue;
                    holes++;
                    triangles.Clear();
                    cover.Add(new(at.X - 1, 0, at.Y - 1), new(at.X + 1, 0, at.Y + 1), triangles);
                    if (!Closed(triangles, at, seen)) gaps.Add((depth, at));
                }
        gaps.Sort((a, b) => b.Depth.CompareTo(a.Depth));
        Console.WriteLine($"     {kind}: {holes} places over a hole, {gaps.Count} open; from the mouth: "
            + string.Join("  ", gaps.Take(40).Select(g => $"{g.Depth:0}@{cave.Inward(g.At.X, g.At.Y):0}/{Vector2.Distance(g.At, cave.Mouth):0}")));
        Check.True(holes > 50, $"only {holes} places over the cave");
        Check.True(gaps.Count == 0, $"{gaps.Count} of {holes} places are open, the deepest {(gaps.Count > 0 ? gaps[0].Depth : 0):0}");
    }

    static float Seen(RockCover cover, Vector2 p)
    {
        var (c, r) = Meitou.Data.World.WorldLayout.ToSample(p.X, p.Y);
        int i = (int)Math.Floor(c), j = (int)Math.Floor(r);
        float u = (float)(c - i), v = (float)(r - j);
        float H(int a, int b) => cover.Point(a, b).At.Y;
        return float.Lerp(float.Lerp(H(i, j), H(i + 1, j), u), float.Lerp(H(i, j + 1), H(i + 1, j + 1), u), v);
    }

    static bool Closed(List<Vector3> triangles, Vector2 p, float height)
    {
        for (int i = 0; i + 2 < triangles.Count; i += 3)
        {
            Vector3 a = triangles[i], b = triangles[i + 1], c = triangles[i + 2];
            float Side(Vector3 m, Vector3 n) => (n.X - m.X) * (p.Y - m.Z) - (n.Z - m.Z) * (p.X - m.X);
            float x = Side(a, b), y = Side(b, c), z = Side(c, a);
            if (!(x >= -0.01f && y >= -0.01f && z >= -0.01f || x <= 0.01f && y <= 0.01f && z <= 0.01f)) continue;
            float whole = x + y + z;
            if (whole != 0 && (y * a.Y + z * b.Y + x * c.Y) / whole > height - 25) return true;
        }
        return false;
    }

    static void Crosses(Game game)
    {
        using var world = game.NewWorld();
        var cave = Dug(game, world);
        var fell = new List<string>();
        Car? car = null;
        int runs = 0;
        foreach (string kind in new[] { "mule", "rat" })
        {
            var room = cave.Rooms.MaxBy(r => Hill(world, new(r.X, r.Z)) - game.Height(new Vector2(r.X, r.Z)));
            var middle = new Vector2(room.X, room.Z);
            foreach (float speed in new[] { 150f, 400f })
                for (int i = 0; i < 8; i++)
                {
                    var (sin, cos) = MathF.SinCos(MathF.Tau * i / 8);
                    var way = new Vector2(cos, sin);
                    var from = middle - way * 350;
                    car ??= new Car(game, world, kind, new(from.X, Hill(world, from) + 20, from.Y));
                    car.Place(new(from.X, Hill(world, from) + 20, from.Y), MathF.Atan2(way.X, way.Y));
                    game.Run(world, 40);
                    runs++;
                    float worst = 0;
                    Vector3 where = default;
                    for (int t = 0; t < 120; t++)
                    {
                        if (t % 10 == 0 && t < 80) car.Shove(new(way.X * speed, 0, way.Y * speed));
                        game.Run(world, 1);
                        var p = car.Position;
                        float under = Seen(Vehicles.s_cover!, new(p.X, p.Z)) - p.Y;
                        if (under > worst) (worst, where) = (under, p);
                    }
                    if (worst > 12) fell.Add($"{kind} {speed} way {i}: {worst:0} under at {Vector2.Distance(new(where.X, where.Z), cave.Mouth):0} from the mouth, {cave.Inward(where.X, where.Z):0} inward");
                }
            car = null;
        }
        Check.True(fell.Count == 0, $"{fell.Count} of {runs} went under the mountain:\n       " + string.Join("\n       ", fell));
    }

    /// Where the rock over the way in ends: put down all along that edge, on the side that is rock.
    static void OverEntrance(Game game)
    {
        using var world = game.NewWorld();
        var cave = Dug(game, world);
        _ = new Car(game, world, "rat", new(cave.Rooms[0].X, Hill(world, new(cave.Rooms[0].X, cave.Rooms[0].Z)) + 20, cave.Rooms[0].Z));
        game.Run(world, 5);
        var cover = Vehicles.s_cover!;
        var edge = new List<Vector2>();
        foreach (var patch in cover.Ground.All)
            for (int r = patch.Row0 + 1; r < patch.Row1; r++)
                for (int c = patch.Column0 + 1; c < patch.Column1; c++)
                    if (cover.Point(c, r) is { Covered: true, At: var at } && new[] { (c - 1, r), (c + 1, r), (c, r - 1), (c, r + 1) }.Any(n => cover.Point(n.Item1, n.Item2).Open)) edge.Add(new(at.X, at.Z));
        Check.True(edge.Count > 1, "no way in found");
        var fell = new List<string>();
        var car = new Car(world);
        foreach (var at in edge)
        {
            float hill = Hill(world, at);
            car.Place(new(at.X, hill + 20, at.Y), MathF.Atan2(cave.Forward.X, cave.Forward.Y));
            // Down through the rock in the place it was put; what rolls off the front and lands before the door did not fall through.
            float worst = 0;
            for (int i = 0; i < 60; i++)
            {
                game.Run(world, 1);
                var p = car.Position;
                if (Vector2.Distance(new(p.X, p.Z), at) < 12) worst = MathF.Max(worst, hill - p.Y);
            }
            if (worst > 20) fell.Add($"{worst:0} under at {cave.Inward(at.X, at.Y):0} inward");
        }
        Console.WriteLine($"     {edge.Count} places along the edge");
        Check.True(fell.Count == 0, $"{fell.Count} of {edge.Count} fell in: {string.Join(", ", fell)}");
    }
}
