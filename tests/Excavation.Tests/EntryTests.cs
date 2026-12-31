using System.Numerics;
using Meitou.Data.World;
using Meitou.Simulation;

namespace Excavation.Tests;

/// A tunnel from outside into a space of another height: a second way in and out of a base or a cave.
static class EntryTests
{
    public static readonly (string, Action<Game>)[] All =
    [
        ("entry: a second way into a room on another level", g => Room(g, false)),
        ("entry: a second way into a cave on another level", g => Room(g, true)),
        ("stairs: from any wall of a room", Sides),
        ("stairs: every width and angle can be walked, and is kept", Stairs),
    ];

    static Planner PlannerOf(Game game, World world, DigWork work) =>
        new(game.Terrain, [.. work._digs.Select(d => d.View())], null, Route.Of(world.Walkability), [.. work.Caves]);

    static void Finish(World world, DigWork work, Dig dig)
    {
        foreach (var bite in dig._bites) bite.Done = bite.Volume;
        dig._view = null;
        work._checkTerrain = true;
    }

    /// The steepest step, in degrees, from the mouth to the space inside, in the middle and a step to each side. The game walks up to 40.
    /// These tests have no paths: that people really take the way is seen in the game.
    static float Steepest(World world, Game game, Plan plan)
    {
        float worst = 0;
        foreach (float aside in (float[])[-18, 0, 18])
            for (float x = -18; x + 18 <= plan.Shape.End - 18; x += 18)
            {
                Vector2 a = plan.ToMap(new(x, aside)), b = plan.ToMap(new(x + 18, aside));
                worst = MathF.Max(worst, MathF.Atan(MathF.Abs(game.Terrain.HeightAt(b.X, b.Y) - game.Terrain.HeightAt(a.X, a.Y)) / 18) * 180 / MathF.PI);
            }
        return worst;
    }

    /// Stairs from the back wall and from both side walls: nowhere from the room to the other room a step that nobody can walk.
    static void Sides(Game game)
    {
        var dice = new Random(3);
        var count = new Dictionary<(int Turn, int Level, int Wall), (int Good, int Bad)>();
        for (int place = 0; place < 3000 && count.Values.Sum(v => v.Good + v.Bad) < 32; place++)
        {
            var start = new Vector2(dice.NextSingle() - 0.5f, dice.NextSingle() - 0.5f) * (WorldLayout.WorldSize * 0.8f);
            if (game.Height(start) < 400) continue;
            bool used = false; // the next plan at this place would still read the ground as this one left it
            foreach (int turn in (int[])[2, 1, 0, 3]) // the ones with the fewest places first
                foreach (int level in (int[])[1, -1])
                    foreach (int wall in (int[])[1, -1, 0])
                    {
                        var had = count.GetValueOrDefault((turn, level, Math.Abs(wall)));
                        if (used || had.Good + had.Bad >= 2) continue;
                        if (new Planner(game.Terrain, []).AimAt(new(start.X - 60, 0, start.Y), start, Tool.Enter, 3, 1) is not { Dig: { } room } aim) continue;
                        (room.Id, room.Owner) = ("00001", game.Player);
                        foreach (var bite in room._bites) bite.Done = bite.Volume;
                        var toward = aim.Plan.ToMap(wall == 0 ? new(620, 0) : new(80, 520 * wall));
                        if (new Planner(game.Terrain, [room.View()]).SnapLevel(room.View(), toward, 3, 1, 1, level, turn) is not { Dig: { } upper, Way: { } way }) continue;
                        used = true;
                        using var world = game.NewWorld();
                        var work = world.SystemOf<DigWork>()!;
                        work._cavesDisabled = true;
                        game.AddPlayer(world, start);
                        world.TellReady(false);
                        (way.Id, upper.Id, way.Owner, upper.Owner) = ("00002", "00003", game.Player, game.Player);
                        foreach (var dig in new[] { room, way, upper })
                        {
                            Finish(world, work, dig);
                            work._digs.Add(dig);
                        }
                        game.Run(world, 60);
                        float worst = 0, at = 0;
                        foreach (float aside in (float[])[-12, 0, 12])
                            for (float x = -60; x + 18 <= way.Plan.Shape.End + 60; x += 9)
                            {
                                Vector2 a = way.Plan.ToMap(new(x, aside)), b = way.Plan.ToMap(new(x + 18, aside));
                                float step = MathF.Atan(MathF.Abs(game.Terrain.HeightAt(b.X, b.Y) - game.Terrain.HeightAt(a.X, a.Y)) / 18) * 180 / MathF.PI;
                                if (step > worst) (worst, at) = (step, x);
                            }
                        bool good = worst <= 38;
                        count[(turn, level, Math.Abs(wall))] = good ? (had.Good + 1, had.Bad) : (had.Good, had.Bad + 1);
                        if (!good) Console.WriteLine($"     place {place}: {way.Plan.Shape.HalfWidthAt(0) / 5:0} m wide, level {level}, wall {wall}, {way.Plan.Shape.End:0} long: {worst:0} degrees at {at:0}, forward {way.Plan.Forward}, patches {world.Terrain.Patches.Count}");
                    }
        }
        foreach (var (kind, found) in count.OrderBy(c => c.Key)) Console.WriteLine($"     width {kind.Turn}, level {kind.Level}, wall {kind.Wall}: {found.Good} good, {found.Bad} bad");
        Check.Equal(16, count.Count, "kinds of stairs and walls tried");
        Check.Equal(0, count.Values.Sum(v => v.Bad), "stairs with a step nobody can walk");
    }

    static void Stairs(Game game)
    {
        var dice = new Random(3);
        var angles = new SortedSet<int>();
        var problems = new List<string>();
        var seen = new HashSet<(int, int, float)>();
        for (int place = 0; place < 400 && seen.Count < 24; place++)
        {
            var start = new Vector2(dice.NextSingle() - 0.5f, dice.NextSingle() - 0.5f) * (WorldLayout.WorldSize * 0.8f);
            if (game.Height(start) < 400) continue;
            for (int turn = 0; turn < 4; turn++)
                foreach (int level in (int[])[-1, 1])
                    foreach (float far in (float[])[420, 560, 800])
                    {
                        if (seen.Contains((turn, level, far))) continue;
                        if (new Planner(game.Terrain, []).AimAt(new(start.X - 60, 0, start.Y), start, Tool.Enter, 3, 1) is not { Dig: { } room } aim) continue;
                        (room.Id, room.Owner) = ("00001", game.Player);
                        foreach (var bite in room._bites) bite.Done = bite.Volume;
                        if (new Planner(game.Terrain, [room.View()]).SnapLevel(room.View(), aim.Plan.ToMap(new(far, 0)), 3, 1, 1, level, turn) is not { Dig: { } upper, Way: { } way }) continue;
                        using var world = game.NewWorld();
                        var work = world.SystemOf<DigWork>()!;
                        work._cavesDisabled = true;
                        game.AddPlayer(world, start);
                        world.TellReady(false);
                        (way.Id, upper.Id, way.Owner, upper.Owner) = ("00002", "00003", game.Player, game.Player);
                        foreach (var dig in new[] { room, way, upper })
                        {
                            Finish(world, work, dig);
                            work._digs.Add(dig);
                        }
                        game.Run(world, 60);
                        Check.True(MathF.Abs(way.Plan.Shape.HalfWidthAt(0) - MathF.Max(45 * Levels.Widths[turn], 27)) < 0.1f, "the width asked for");
                        float steep = Steepest(world, game, way.Plan), goal = game.Terrain.HeightAt(upper.Plan.ToMap(new(80, 0)).X, upper.Plan.ToMap(new(80, 0)).Y);
                        int angle = (int)MathF.Round(Levels.Degrees(way.Plan.Shape.End));
                        string what = $"{way.Plan.Shape.HalfWidthAt(0) / 5:0} m wide, level {level}, {way.Plan.Shape.End:0} long: {angle} degrees, steepest {steep:0}, room at {goal - aim.Floor:0}";
                        if (steep > 38 || MathF.Abs(goal - aim.Floor - level * Levels.Height) > 2) problems.Add(what);
                        using (var file = new MemoryStream())
                        {
                            way.Save(new(file));
                            file.Position = 0;
                            var same = Dig.Read(new(file), DigWork.Format);
                            if (same.View().Tunnel!.Signature != way.View().Tunnel!.Signature || !same.Plan.Shape.Boxes.SequenceEqual(way.Plan.Shape.Boxes)) problems.Add("after a save, " + what);
                        }
                        using (var wire = new MemoryStream())
                        {
                            Net.WriteLayout(new(wire), way.View());
                            wire.Position = 0;
                            var same = Net.ReadLayout(new(wire));
                            if (!same.Plan.Shape.Boxes.SequenceEqual(way.Plan.Shape.Boxes) || same.Rise != way.View().Rise) problems.Add("over the network, " + what);
                        }
                        Console.WriteLine($"     place {place}: {what}");
                        angles.Add(angle);
                        seen.Add((turn, level, far));
                    }
        }
        Console.WriteLine($"     {seen.Count} of 24 kinds of stairs, angles {string.Join(" ", angles)}");
        Check.Equal(8, seen.Select(k => (k.Item1, k.Item2)).Distinct().Count(), "widths that went up and down");
        Check.Equal("", string.Join("; ", problems), "stairs that went wrong");
    }

    /// How much stands over the way before it is dug.
    static float Rock(Game game, Dig way)
    {
        float most = 0;
        for (float x = 0; x <= way.Plan.Shape.End; x += 18)
            if (way.Plan.ToMap(new(x, 0)) is var m) most = MathF.Max(most, game.Terrain.HeightAt(m.X, m.Y) - way.FloorAt(m));
        return most;
    }

    static void Room(Game game, bool natural)
    {
        var dice = new Random(3);
        int rooms = 0, slopes = 0, up = 0, down = 0, walked = 0;
        var problems = new List<string>();
        for (int place = 0; place < 400 && walked < 6; place++)
        {
            using var world = game.NewWorld();
            var work = world.SystemOf<DigWork>()!;
            work._cavesDisabled = true;
            Vector2 middle, start;
            float level;
            if (natural)
            {
                if (place >= 20) break;
                var cave = game.FindCave(world, CaveKind.Empty, 7000001 + 97 * place);
                work.Caves = [cave];
                (middle, level) = (new(cave.Rooms[0].X, cave.Rooms[0].Z), cave.Rooms[0].Y);
                start = cave.Mouth;
                game.AddPlayer(world, cave.Mouth);
                world.TellReady(false);
                work._checkTerrain = true;
                game.Run(world, 60);
                Check.True(world.Terrain.Patches.All.Any(p => p.Id.EndsWith("/" + cave.Id)), $"the cave is not in the ground: {string.Join(' ', world.Terrain.Patches.All.Select(p => p.Id))}");
            }
            else
            {
                start = new Vector2(dice.NextSingle() - 0.5f, dice.NextSingle() - 0.5f) * (WorldLayout.WorldSize * 0.8f);
                if (game.Height(start) < 200) continue;
                var aim = PlannerOf(game, world, work).AimAt(new(start.X - 60, 0, start.Y), start, Tool.Enter, 3, 1);
                if (aim.Dig is not { } room) continue;
                (room.Id, room.Owner) = ("00001", game.Player);
                Finish(world, work, room);
                work._digs.Add(room);
                (middle, level) = (aim.Plan.ToMap(new(80, 0)), aim.Floor);
            }
            rooms++;
            // All around it, looking at its middle.
            Target? found = null;
            for (int i = 0; i < 32 && found is null; i++)
                for (float far = 200; far <= 520 && found is null; far += 40)
                {
                    var side = new Vector2(MathF.Cos(i * MathF.Tau / 32), MathF.Sin(i * MathF.Tau / 32));
                    var at = middle + side * far;
                    var target = PlannerOf(game, world, work).AimAt(new(at.X + side.X * 100, 0, at.Y + side.Y * 100), at, Tool.Enter, 1, 1.5f);
                    if (target.Dig is { Plan.Shape.IsStairs: true } && MathF.Abs(target.Rise) > 15) found = target;
                }
            if (found is not { Dig: { } entry }) continue;
            slopes++;
            if (found.Rise > 0) up++; else down++;
            var mouth = entry.Plan.ToMap(new(-70, 0));
            var inside = entry.Plan.ToMap(new(entry.Plan.Shape.End - 18, 0));
            if (!natural) { game.AddPlayer(world, mouth); world.TellReady(false); }
            game.Run(world, 90);
            var goal = new Vector3(inside.X, entry.FloorAt(inside), inside.Y);
            float before = Rock(game, entry);
            (entry.Id, entry.Owner) = ("00002", game.Player);
            Finish(world, work, entry);
            work._digs.Add(entry);
            game.Run(world, 120);
            float after = Steepest(world, game, entry.Plan), floor = game.Terrain.HeightAt(inside.X, inside.Y);
            string what = $"{(natural ? "cave" : "room")} {place}: {found.Rise:0} over {entry.Plan.Shape.End:0}, rock over it {before:0}, steepest {after:0}, floor inside {floor:0} for {goal.Y:0}";
            Console.WriteLine("     " + what);
            if (after > 38 || before < 10 || MathF.Abs(floor - goal.Y) > (natural ? 5 : 2)) // the floor of a cave waves
                problems.Add(what);
            walked++;
        }
        Console.WriteLine($"     {rooms} spaces, {slopes} with a sloped way in: {up} up, {down} down; {walked} walked");
        Check.True(walked >= (natural ? 1 : 4), "too few ways in to prove anything");
        Check.Equal("", string.Join("; ", problems), "ways in that nobody can walk");
    }
}
