using System.Globalization;
using System.Numerics;
using Meitou.Simulation.Construction;
using Meitou.Simulation;
using Meitou.Simulation.Ground;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;

namespace Excavation;

public sealed partial class DigWork
{
    internal const string Foreign = "That ground belongs to another faction", CaveInTheWay = "There is a cave in the way";

    internal int _lastId;
    bool _migrate;

    internal static PlayerSeat? Seat(World world, SimCommand command) =>
        world.Players.SeatOf(command) is { Faction.Exists: true } seat ? seat : null;

    internal static bool MayOrder(World world, PlayerSeat seat, CharacterId id) =>
        world.Characters.TryResolveNext(id, out int slot) && world.Characters.Next[slot].Alive
        && world.Characters.Cold(slot) is { IsPlayer: true, Medical: not { Incapacitated: true } } cold
        && seat.Faction.Exists && cold.Faction == seat.Faction.Index
        && (seat.Id == 0 || seat.Faction.Roles.MayControl(cold.SquadId, seat.MemberKey)); // as the game's PlayerSeat.MayOrder

    internal static bool CanOrder(World world, OrderDig order) =>
        Seat(world, order) is { } seat && order.Who.All(id => MayOrder(world, seat, id));

    internal static void Notice(World world, int faction, string line)
    {
        if (world.Players.Of(faction) is { } owner) world.Post(owner, line);
    }

    void Migrate(World world)
    {
        if (!_migrate || world.Players.Seat(0) is not { Faction.Exists: true } host) return;
        foreach (var dig in _digs.Where(o => o.Owner < 0))
            (dig.Owner, dig.Planner) = (host.Faction.Index, host.MemberKey);
        foreach (var cave in Caves) cave.Migrate(host.Faction.Index);
        _migrate = false;
    }

    static bool Share(World world, int a, int b) => a == b || a >= 0 && b >= 0
        && world.SystemOf<PopulationSystem>()?.Data.Relations.IsTacticalAlly(a, b) == true;

    bool ApplyPlan(World world, PlayerSeat seat, PlanDig command)
    {
        if (!Net.Valid(command)) return false;
        int owner = seat.Faction.Index;
        bool Refuse(string why)
        {
            Notice(world, owner, why);
            return false;
        }
        if (_digs.Count + 1 >= Net.MaxDigs || world.Terrain.Patches.Count + _digs.Count(o => !o.Started) + 1 >= WorldTerrain.MaxPatches)
            return Refuse("The land can't take more digs");

        var from = Builder(world, seat, command);
        if (from is null) return Refuse("Bring someone you can command within 150 m of the dig");

        var views = _digs.Select(o => o.View()).ToArray();
        var neighbor = command.Neighbor is { } id ? views.FirstOrDefault(d => d.Id == id) : null;
        if (command.Neighbor is not null && (neighbor is null || !Share(world, owner, neighbor.Owner)))
            return Refuse("The dig to join is gone");
        bool Hidden(int other) => MayPlanBreach(world, owner, other);
        var planner = new Planner(terrain, [.. views.Where(d => !Hidden(d.Owner))],
            BreachTerrain.Without(world.Terrain.Patches, mod, views.Where(d => Hidden(d.Owner)).Select(d => d.Id)
                .Concat(Caves.Where(c => Hidden(c.Owner)).Select(c => c.Id))), Route.Of(world.Walkability), [.. Caves.Where(c => !Hidden(c.Owner))]);

        Target? target = command.Below
            ? planner.AimBelow(command.Point, command.Shape, command.Scale / 4f, neighbor, owner)
            : command.Level != 0 && neighbor is not null
            ? planner.SnapLevel(neighbor, command.Point, command.Shape, command.Scale / 4f, Shape.Roofs[command.Roof], command.Level, command.Turn)
            : neighbor is not null
            ? planner.Snap(neighbor, command.Point, command.Tool, command.Shape, command.Scale / 4f, Shape.Roofs[command.Roof])
            : planner.AimAt(from.Value, command.Point, command.Tool, command.Shape, command.Scale / 4f, Shape.Roofs[command.Roof], command.Turn);
        if (target is null) return Refuse("Point at a wall to join it");
        if (Vector2.Distance(new(from.Value.X, from.Value.Z), target.Plan.Origin) > Planner.MaxReach)
            return Refuse("Too far from the selected person");
        if (neighbor is not null && TownOf(neighbor.Planner) is not null || _digs.Any(d => TownOf(d.Planner) is not null && (Meets(target.Plan, d.Plan) || target.Way is { } near && Meets(near.Plan, d.Plan))))
            return Refuse(IntoTown);
        if (_digs.Any(d => !Share(world, owner, d.Owner) && !Hidden(d.Owner) && (Meets(target.Plan, d.Plan) || target.Way is { } way && Meets(way.Plan, d.Plan)))) return Refuse(Foreign);
        if (target.Dig is not { } fresh) return Refuse(target.Reason ?? "Nothing left to dig here");
        if (Ore.InTheWay(target)) return Refuse(Ore.MineFirst);
        if (fresh.Below is { } floor)
        {
            if (views.Any(d => d.Id != floor.Parent && FloorLink.Intersects(fresh.Plan, floor, d)))
                return Refuse("The lower excavation or ramp would cut into another dig");
            if (Caves.Any(c => Meets(fresh.Plan, c) || Meets(floor.Cut(fresh.Plan.Forward), c)))
                return Refuse("There is no room for a lower excavation here");
            if (FloorObstruction(world, fresh, opening: true, checkPeople: false) is { } blocker) return Refuse(blocker);
        }
        else if (views.Any(d => d.Below is { } lower && FloorLink.Intersects(d.Plan, lower, fresh.View())))
            return Refuse("This would cut into a lower excavation or its ramp");
        foreach (var cave in Caves)
        {
            if (!Meets(fresh.Plan, cave) && !(target.Way is { } passage && Meets(passage.Plan, cave))) continue;
            if (cave.IsTown) return Refuse(IntoTown);
            cave.Claim(world);
            if (target.Way is not null && !Hidden(cave.Owner)) return Refuse(CaveInTheWay);
            if (cave.Owner >= 0 && !Share(world, owner, cave.Owner) && !Hidden(cave.Owner))
                return Refuse(Foreign);
        }

        var prefix = PatchId("");
        int highest = world.Terrain.Patches.All.Where(p => p.Id.StartsWith(prefix, StringComparison.Ordinal))
            .Select(p => Net.Number(p.Id[prefix.Length..])).DefaultIfEmpty(0).Max();
        _lastId = Math.Max(_lastId, highest);
        if (_lastId >= int.MaxValue - 1) return Refuse("The land can't take more digs");
        foreach (var piece in target.Way is { } stairs ? [stairs, fresh] : new[] { fresh })
        {
            piece.Id = (++_lastId).ToString("D5", CultureInfo.InvariantCulture);
            (piece.Owner, piece.Planner) = (owner, seat.MemberKey);
            _digs.Add(piece);
        }
        return true;
    }

    const string IntoTown = "This excavation would cut into an underground town";

    static Vector3? Builder(World world, PlayerSeat seat, PlanDig command)
    {
        const float limit = Planner.MaxReach * Planner.MaxReach;
        var characters = world.Characters;
        if (!command.From.IsNone)
        {
            if (!MayOrder(world, seat, command.From)) return null;
            var at = characters.Next[command.From.Slot].Position;
            return Vector2.DistanceSquared(command.Point, new(at.X, at.Z)) <= limit ? at : null;
        }
        if (command.Tool == Tool.Ramp) return null;

        Vector3? best = null;
        float far = limit;
        for (int slot = 0; slot < characters.HighWater; slot++)
        {
            var at = characters.Next[slot].Position;
            float distance = Vector2.DistanceSquared(command.Point, new(at.X, at.Z));
            if (distance >= far || !MayOrder(world, seat, characters.IdOf(slot))) continue;
            (best, far) = (at, distance);
        }
        return best;
    }

    /// Tests both footprints on the terrain grid. The margin covers the edge samples and the mouth's cut.
    internal static bool Meets(Plan a, Plan b)
    {
        if (Vector2.Distance(a.Origin, b.Origin) > a.Shape.Reach + b.Shape.Reach + 180) return false;
        return Samples(a, p => Within(b, p, 27)) || Samples(b, p => Within(a, p, 27));
    }

    internal static bool Meets(Plan a, Cave b)
    {
        if (Vector2.Distance(a.Origin, new(b.Origin.X, b.Origin.Z)) > a.Shape.Reach + b.Reach + 110) return false;
        return Samples(a, p => b.InPlan(p.X, p.Y) || b.InPlan(p.X + 18, p.Y) || b.InPlan(p.X - 18, p.Y)
            || b.InPlan(p.X, p.Y + 18) || b.InPlan(p.X, p.Y - 18));
    }

    static bool Samples(Plan a, Func<Vector2, bool> test)
    {
        var s = a.Shape;
        float width = s.CircleRadius > 0 ? s.CircleRadius : s.Boxes.Max(b => b.HalfWidth);
        for (float x = MathF.Min(s.Start, -a.Setback) - 9; x <= s.End + 9; x += 9)
            for (float y = -width - 9; y <= width + 9; y += 9)
            {
                var p = a.ToMap(new(x, y));
                if (Within(a, p, 9) && test(p)) return true;
            }
        return false;
    }

    static bool Within(Plan plan, Vector2 p, float clearance)
    {
        var q = plan.ToShape(p.X, p.Y);
        if (Dig.Covers(plan, p, clearance)) return true;
        return plan.Shape.Boxes.Any(b => q.X >= b.X0 - clearance && q.X <= b.X1 + clearance && MathF.Abs(q.Y) <= b.HalfWidth + clearance);
    }

    bool Undo(World world, PlayerSeat seat)
    {
        int owner = seat.Faction.Index;
        // A player's identity remains stable between connections. A legacy dig belongs to the save's host.
        var dig = _digs.FindLast(o => o.Owner == owner && o.Planner == seat.MemberKey);
        if (dig is null)
        {
            Notice(world, owner, "You have no dig to undo");
            return false;
        }
        return Fill(world, owner, dig, "undone");
    }

    /// Puts the rock back, as long as nothing would be left behind in it.
    bool Fill(World world, int owner, Dig dig, string done, bool quiet = false)
    {
        void Say(string line)
        {
            if (!quiet) Notice(world, owner, line);
        }

        if (dig.Building is { } building && world.Buildings.Find(building) is { } standing)
        {
            Say($"This space holds {standing.Name}: dismantle it first");
            return false;
        }
        if (_digs.Any(d => d.Below?.Parent == dig.Id))
        {
            Notice(world, owner, "Undo the lower excavation before undoing its upper floor");
            return false;
        }
        if (dig.Below is not null && dig.Started && FloorObstruction(world, dig, opening: false) is { } blocker)
        {
            Notice(world, owner, blocker);
            return false;
        }

        if (dig.Breakthrough is not null)
        {
            Say("This passage can only be closed by sealing the breach");
            return false;
        }

        if (_digs.Exists(o => o.Breakthrough is { Sealed: false } b && b.Defense == dig.Id))
        {
            Say($"Seal the breach in it first ({dig.Name})");
            return false;
        }

        // On ground that only this dig opened.
        bool Buried(Vector3 at)
        {
            Vector2 p = new(at.X, at.Z);
            return dig.IsOpenAt(p) && (dig.Downward || dig.IsRamp || at.Y < dig.FloorAt(p) + 30)
                && !_digs.Exists(o => o != dig && o.IsOpenAt(p)) && !Caves.Any(c => c.InPlan(p.X, p.Y));
        }

        if (dig.Below is null && dig.Started && world.Buildings.All.Any(b => !b.TownBuilt && !b.Stowed && b.Carried is null && Buried(b.Position)))
        {
            Say($"Dismantle what is built in it first ({dig.Name})");
            return false;
        }
        var lying = dig.Started ? world.GroundItems.All.Where(i => i.Slot is null && i.Camp is null && Buried(i.Position)).ToArray() : [];
        if (Array.Exists(lying, i => i.Item.Record != RawStone))
        {
            Say($"Pick up what is on the floor first ({dig.Name})");
            return false;
        }

        bool Leads(Dig o) => o != dig && o.Started && !o.Downward && o.Plan.Link > 0 && dig.Covers(o.Plan.Access, 0)
            && !_digs.Exists(n => n != dig && n != o && n.IsOpenAt(o.Plan.Access)) && !Caves.Any(c => c.InPlan(o.Plan.Access.X, o.Plan.Access.Y));
        if (dig.Started && _digs.Find(Leads) is { } beyond)
        {
            Say($"It is the way into another dig: fill that one in first ({beyond.Name})");
            return false;
        }
        bool Inside(Vector3 p) => dig.IsOpenAt(new(p.X, p.Z)) && p.Y < dig.FloorAt(new Vector2(p.X, p.Z)) + 30;
        if (dig.Finished && !dig.Downward && !dig.IsRamp && AnyoneAt(world, Inside))
        {
            Say($"Someone is still inside ({dig.Name})");
            return false;
        }

        // A vehicle is measured at the middle of its body, higher than a person's feet.
        if (dig.Started && _vehicles.At(world, p => dig.IsOpenAt(new(p.X, p.Z)) && p.Y < dig.FloorAt(new Vector2(p.X, p.Z)) + 60))
        {
            Say($"Drive the vehicle out first ({dig.Name})");
            return false;
        }

        foreach (var stone in lying) world.GroundItems.Take(stone.Id); // back into the rock
        _digs.Remove(dig);
        _reinforced.Remove(dig.Id);
        _wallHits.Remove(dig.Id);
        _cuts.RemoveAll(c => c is SetTerrainPatch cut && cut.Patch.Id == PatchId(dig.Id));
        if (dig.Started || world.Terrain.Patches.Find(PatchId(dig.Id)) is not null)
            ApplyTerrain(world, [new RemoveTerrainPatch(PatchId(dig.Id)) { Tick = world.Tick }]);
        Say($"{dig.Name} {done}");
        return true;
    }
}
