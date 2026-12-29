using System.Numerics;
using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Population;
using Meitou.Simulation.Production;

namespace Excavation;

/// Ore in the rock where nobody can see it: a room dug over a vein uncovers it. Where the veins are follows from the seed of the world, so loading the
/// save again finds the same, and players are only told of one once it is out.
sealed partial class Ore
{
    const string Vein = "vein/";
    const float Cell = 200, Region = 9000; // one ore for each region
    const int OneIn = 3; // cells of the ground with a vein in them
    const float Narrow = 60, FromWall = 26, FromDoor = 70; // half width a room needs at that spot; how far the rock stands from the wall and from a way in

    readonly SortedDictionary<string, int> _covered = new(StringComparer.Ordinal); // vein -> what was left when its room was filled in
    readonly SortedSet<string> _searched = new(StringComparer.Ordinal); // the rooms already looked at: a vein shows when the digging ends or never
    bool _fromOldSave = true; // until this world tells otherwise: rooms from before the veins stay as they are

    static bool IsVein(string id) => id.StartsWith(Vein, StringComparison.Ordinal);

    static (Vector2 At, int Amount, OreKind Kind)? VeinIn(ulong seed, int column, int row)
    {
        var r = new Random(Mixed(seed, column, row, 71));
        if (r.Next(OneIn) != 0) return null;
        var at = new Vector2(column + r.NextSingle(), row + r.NextSingle()) * Cell;
        int amount = 50 + r.Next(11) * 10;
        bool copper = _looks[(int)OreKind.Copper] is not null && new Random(Mixed(seed, (int)MathF.Floor(at.X / Region), (int)MathF.Floor(at.Y / Region), 73)).Next(5) < 2;
        return (at, amount, copper ? OreKind.Copper : OreKind.Iron);
    }

    static int Mixed(ulong seed, int x, int z, int salt) => unchecked((int)(seed ^ seed >> 32) * 31 + x * 73856093 ^ z * 19349663 ^ salt * 83492791);

    void LookForVeins(World world, DigWork work)
    {
        var rooms = work.Digs.Where(d => d is { Finished: true, Downward: false, IsRamp: false, Building: null, Tunnel: not null } && !d.Plan.Shape.IsStairs
            && DigWork.TownOf(d.Planner) is null).ToArray(); // the people of a town furnish theirs, and nobody fights over them
        foreach (var rock in _rocks.Values.Where(r => IsVein(r.Cave)).ToArray())
        {
            Vector2 at = new(rock.At.X, rock.At.Z);
            if (Array.Exists(rooms, d => d.IsOpenAt(at) && MathF.Abs(d.FloorAt(at) - rock.At.Y) < 5)) continue;
            // Its room is gone: the rest waits in there for the next one.
            _covered[rock.Cave] = Math.Max(rock.Left, 0);
            Drop(world, rock.Cave);
        }
        _searched.RemoveWhere(id => !Array.Exists(rooms, d => d.Id == id));
        if (_fromOldSave) _searched.UnionWith(rooms.Select(d => d.Id));
        _fromOldSave = false;
        foreach (var room in rooms)
        {
            if (!_searched.Add(room.Id)) continue;
            Vector2 middle = room.Plan.ToMap(new((room.Plan.Shape.Start + room.Plan.Shape.End) / 2, 0));
            float reach = room.Plan.Shape.Reach;
            for (int row = (int)MathF.Floor((middle.Y - reach) / Cell); row <= (int)MathF.Floor((middle.Y + reach) / Cell); row++)
                for (int column = (int)MathF.Floor((middle.X - reach) / Cell); column <= (int)MathF.Floor((middle.X + reach) / Cell); column++)
                {
                    string id = $"{Vein}{column}.{row}";
                    if (_rocks.ContainsKey(id) || _covered.TryGetValue(id, out int rest) && rest == 0 || VeinIn(world.Seed, column, row) is not { } vein) continue;
                    if (Spot(world, work, room, vein.At) is not { } at) continue;
                    bool known = _covered.Remove(id, out int left);
                    _rocks[id] = new(id, at, Math.Abs(column * 7 + row * 13) % 628 / 100f, known ? left : vein.Amount, room.Owner >= 0 ? [room.Owner] : [], vein.Kind);
                    _published = null;
                    if (!known && room.Owner >= 0) DigWork.Notice(world, room.Owner, $"The digging uncovered a vein of {NameOf(vein.Kind)}");
                }
        }
    }

    /// The vein shows in the wall of the room closest to it, clear of the ways in and of what stands there; null when it is not in this room.
    static Vector3? Spot(World world, DigWork work, Dig room, Vector2 vein)
    {
        if (!room.Covers(vein, 0) || !room.IsOpenAt(vein)) return null;
        var shape = room.Plan.Shape;
        var local = room.Plan.ToShape(vein.X, vein.Y);
        float half = shape.HalfWidthAt(local.X);
        if (half < Narrow || local.X < shape.Start + FromWall || local.X > shape.End - FromWall) return null;
        var at = room.Plan.ToMap(new(local.X, (half - FromWall) * (local.Y < 0 ? -1 : 1)));
        if (!room.IsOpenAt(at) || Vector2.Distance(room.Plan.Access, at) < FromDoor || Array.Exists(work.Caves, c => c.InPlan(at.X, at.Y))) return null;
        foreach (var other in work.Digs)
            if (other != room && (other.Covers(at, FromWall) || Vector2.Distance(other.Plan.Access, at) < FromDoor)) return null;
        Vector3 spot = new(at.X, room.FloorAt(at), at.Y);
        return world.Buildings.All.Any(b => Vector3.Distance(b.Position, spot) < Room + (Halls.SizeOf(b.Record) is { } f ? MathF.Max(f.Bounds.Max.Length(), f.Bounds.Min.Length()) : 0)) ? null : spot;
    }

    internal const string MineFirst = "The ore of a vein is in the way: mine it out first";

    /// Would the new dig open on a vein that still has ore, or take the floor from under it?
    internal static bool InTheWay(Target t) => InTheWay(t.Plan, t.Floor) || t.Way is { } way && InTheWay(way.Plan, null)
        || t.Dig?.Below is { } link && InTheWay(link.Cut(t.Plan.Forward), null);

    internal static bool InTheWay(Plan plan, float? floor) => Array.Exists(_shown ?? [], rock =>
        rock.Left > 0 && IsVein(rock.Cave) && (floor is not { } f || MathF.Abs(rock.At.Y - f) < 15)
        && new Vector2(rock.At.X, rock.At.Z) is var at && (Dig.Covers(plan, at, FromWall - 6) || plan.Link > 0 && Vector2.Distance(plan.Access, at) < FromDoor - 10));

    const float Sight = 250, Company = 1500;
    const double Between = 48, Stay = 24; // hours between two raids for the same vein, and how long one lasts at most

    /// Next: the game hour from which the next raid may come. Until: when the one under way ends, 0 for none.
    readonly record struct Raid(double Next, double Until, int Count);

    readonly SortedDictionary<string, Raid> _raids = new(StringComparer.Ordinal);

    static string RaidTag(string vein) => "raid/" + vein;

    /// Enemies who saw the vein of a base and got away tell their own, who come for it while the owner is home.
    void GuardVeins(World world, DigWork work, PopulationData data)
    {
        SortedDictionary<int, List<Vector3>>? players = null;
        foreach (var rock in _rocks.Values.Where(r => IsVein(r.Cave)).ToArray())
        {
            Vector2 at = new(rock.At.X, rock.At.Z);
            string vein = rock.Cave;
            if (work.Digs.FirstOrDefault(d => d.IsOpenAt(at) && MathF.Abs(d.FloorAt(at) - rock.At.Y) < 5) is not { Owner: >= 0 } room) continue;
            players ??= CaveLife.Players(world);
            var people = players;
            if (rock.Left > 0) Watch(world, work, data, rock, room.Owner);
            Follow(world, vein, at, data, _mod, (faction, where) =>
            {
                if (people.TryGetValue(room.Owner, out var own) && own.Exists(p => Vector2.Distance(OnMap(p), where) < Company))
                    DigWork.Notice(world, room.Owner, $"{data.Db.Find(data.FactionId(faction) ?? "")?.Name} got away and will tell the others about the {NameOf(rock.Kind)}");
            });
            bool home = people.TryGetValue(room.Owner, out var members) && members.Exists(p => Vector2.Distance(OnMap(p), at) < Company);
            Attack(world, work, data, rock, room, home, [.. people.Values.SelectMany(p => p)]);
        }
    }

    /// Enemies of the owner standing near the vein, inside the base, have seen it.
    void Watch(World world, DigWork work, PopulationData data, OreRock rock, int owner)
    {
        for (int s = 0; s < world.Characters.HighWater; s++)
        {
            var n = world.Characters.Next[s];
            if (!n.Alive || Vector3.DistanceSquared(n.Position, rock.At) > Sight * Sight || world.Characters.Cold(s) is not { IsPlayer: false } cold
                || !data.Relations.IsHostile(cold.Faction, owner) || cold.Medical is { Incapacitated: true }) continue;
            Vector2 at = OnMap(n.Position);
            if (!work.Digs.Any(d => d.Owner == owner && d.IsOpenAt(at) && MathF.Abs(d.FloorAt(at) - n.Position.Y) < 15)) continue;
            var id = world.Characters.IdOf(s);
            if (world.Platoons.All.FirstOrDefault(p => p.SquadId >= 0 && world.Squads.Find(p.SquadId)?.Members.Contains(id) == true) is not { Campaign: null, HoldOwner: null } platoon
                || platoon.ModTags.ContainsKey(_mod) || Residents.LedByUnique(data, platoon.TemplateId) || Residents.Name(data, platoon.TemplateId, platoon.Faction).Animal) continue;
            string tag = $"{Fled}{rock.Cave}/{platoon.Id}";
            platoon.ModTags[_mod] = tag;
            _fleeing[tag] = new(rock.Cave, "", 0);
        }
    }

    void Attack(World world, DigWork work, PopulationData data, OreRock rock, Dig room, bool home, List<Vector3> people)
    {
        string vein = rock.Cave;
        double now = world.GameHours;
        _raids.TryGetValue(vein, out var raid);
        if (raid.Until > 0)
        {
            var party = world.Platoons.FindByTag(_mod, RaidTag(vein));
            if (party is null || party.Dead || rock.Left <= 0 || now >= raid.Until || party.State == PlatoonState.Loaded && CaveLife.IsStanding(world, party) == 0)
            {
                Disband(world, vein, raid);
                _raids[vein] = raid with { Until = 0 };
            }
            else if (party.State == PlatoonState.Loaded) March(world, party, rock.At);
            return;
        }
        if (!home || rock.Left <= 0 || work.Retake <= 0 || now < raid.Next) return;
        var ready = Coveting(vein).Where(f => f.Value.From <= now && data.FactionIndex(f.Key) is >= 0 and var i && data.Relations.IsHostile(i, room.Owner)
            && !Residents.LedByUnique(data, f.Value.Squad)).ToArray();
        if (ready.Length == 0) return;
        var r = new Random(unchecked((int)Rng.StableHash(vein) * 31 + raid.Count * 7919));
        var (faction, told) = ready[r.Next(ready.Length)];
        // They walk in where the owner does: in front of the dig the base starts from.
        var gate = work.Digs.Where(d => d.Owner == room.Owner && d.Plan.Link == 0 && d.Started && !d.IsRamp).MinBy(d => (Vector2.DistanceSquared(d.Plan.Origin, OnMap(rock.At)), d.Id)) ?? room;
        var site = data.Sites.FirstOrDefault(s => s.InstanceId == told.Place);
        if (world.SystemOf<PopulationSystem>() is not { } population
            || CaveLife.PointOutside(world, gate.Plan.Origin, gate.Plan.Forward, people, r, site is null ? null : OnMap(site.Position)) is not { } start) return;
        int id = population.SpawnPlatoon(world, data.FactionIndex(faction), told.Squad, 0, start, 0, 120, maxMembers: r.Next(5, 10));
        _raids[vein] = new(now + Between * work.Retake / 3 * (0.6 + r.NextDouble()), id < 0 ? 0 : now + Stay, raid.Count + 1);
        if (id < 0) return;
        PopulationSystem.HoldPlatoon(world, id, _mod, true);
        world.Platoons.Find(id)!.ModTags[_mod] = RaidTag(vein);
        DigWork.Notice(world, room.Owner, $"{data.Db.Find(faction)?.Name} are coming for the {NameOf(rock.Kind)} in your base");
    }

    static void March(World world, Platoon party, Vector3 to)
    {
        if (world.Squads.Find(party.SquadId) is not { } squad) return;
        if (squad.HomeRadius != Sight)
        {
            (squad.HomeCentre, squad.HomeRadius) = (OnMap(to), Sight);
            world.Defer(new SetSquadPackages(squad.Id, [new SquadPackage(0, Residents.AttackAll)]) { Tick = world.Tick + 1 });
        }
        foreach (var id in squad.Members)
            if (world.Characters.TryResolveNext(id, out int s) && world.Characters.Next[s] is { Alive: true, Task: (byte)CharacterTask.Idle } n && Vector3.Distance(n.Position, to) > 60)
                world.GiveOrder(id, TaskType.MoveCusOrdered, point: to);
    }

    /// Whoever is left goes home.
    void Disband(World world, string vein, Raid raid)
    {
        if (raid.Until <= 0 || world.Platoons.FindByTag(_mod, RaidTag(vein)) is not { } party) return;
        party.ModTags.Remove(_mod);
        PopulationSystem.HoldPlatoon(world, party.Id, _mod, false);
        if (party is { SquadId: >= 0, Package: { } package }) world.Defer(new SetSquadPackages(party.SquadId, [new SquadPackage(0, package)]) { Tick = world.Tick + 1 });
    }
}
