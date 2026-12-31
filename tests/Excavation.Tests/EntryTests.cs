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
                    var target = PlannerOf(game, world, work).AimAt(new(at.X + side.X * 100, 0, at.Y + side.Y * 100), at, Tool.Enter, 1, 1);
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
