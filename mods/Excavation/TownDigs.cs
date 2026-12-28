using Meitou.Simulation.Population;
using Meitou.Simulation.Factions;
using Meitou.Data.Gameplay.Ai;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Data.World;
using Meitou.Modding;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Carriers;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Ground;
using Meitou.Simulation.Items;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using Meitou.Simulation.Production;
using Meitou.Simulation;
using System.Globalization;
using System.Numerics;

namespace Excavation;

/// The people of an underground town dig new rooms into its walls and then live in them. A room is a dig like any other, owned by the town's faction.
public sealed partial class DigWork
{
    const string TownPrefix = "town:"; // before the cave's id, where other digs keep who planned them
    internal const int RoomPeople = 2;
    const int RoomShape = 4; // Small house: a corridor and a room
    const float DiggerPace = 1.4f; // m³ per second of each
    internal const float AwayPace = 110; // m³ per game hour of all of them, nights included, while nobody is there to see
    const float HoursBetween = 48, RetryHours = 24;
    const float Crust = 30; // rock left over the roof of a room

    internal static string? TownOf(string? planner) => planner?.StartsWith(TownPrefix, StringComparison.Ordinal) == true ? planner[TownPrefix.Length..] : null;

    readonly Dictionary<string, int> _searched = []; // how many places of its walls each town has looked at
    readonly Dictionary<CharacterId, (Dig Dig, Vector2 Spot, long Until)> _townsfolk = []; // who was sent to work and where to, and until when that holds

    /// The rooms of a town in the order they were made; the post of the people of each goes by its place here.
    internal IEnumerable<Dig> RoomsOf(Cave cave) => _digs.Where(d => TownOf(d.Planner) == cave.Id);

    /// Alone a town stops growing at some point; with help it goes a little further.
    internal static int MostRooms(Cave cave) => (cave.Colossal is not null ? 5
        : cave.Town?.Identity?.Size switch { TownSize.Hamlet => 1, TownSize.City => 3, _ => 2 }) + Math.Min(2, cave.Growth.Helped)
        + (TownStudies.Knows(cave, Study.Props) ? 1 : 0) + (TownStudies.Knows(cave, Study.GreatHalls) ? 1 : 0);

    /// Whether help could still make room for more.
    internal static bool CanGrow(Cave cave) => cave.Growth.Helped < 2;

    /// How many of those who dig the open room have nothing to dig with.
    internal int MissingPickaxes(Cave cave) => RoomsOf(cave).Any(d => !d.Finished) ? cave.Growth.Lacking : 0;

    /// A pickaxe a player brought goes to one of the diggers, as worn as it is.
    internal bool HandPickaxe(World world, Cave cave, string mod, ItemInstance piece)
    {
        var people = TownLife.PeopleOfRoom(world, cave, mod, Array.FindIndex(RoomsOf(cave).ToArray(), r => !r.Finished));
        if (people.FirstOrDefault(c => !HasPickaxe(c)) is not { Inventory: { } bag } || _data?.Items.Create(Pickaxe.Item, 1) is not { } same) return false;
        same.Charges = piece.Charges;
        if (!bag.Add(same)) return false;
        Equip(world, cave, people);
        return true;
    }

    /// Goods for the next room are here: that part of the wait is over. All of them make room for one more where the town is full.
    internal void Sooner(World world, Cave cave, double part)
    {
        double wait = Math.Max(0, (cave.Growth.NextRoom ?? 0) - world.GameHours);
        cave.Growth.NextRoom = world.GameHours + Math.Max(wait * (1 - part), Math.Min(wait, 2)); // time to say what it should be
        if (part >= 1 && RoomsOf(cave).Count() >= MostRooms(cave) && CanGrow(cave)) cave.Growth.Helped++;
    }

    /// Players can work on the room of a town that is not hostile to them.
    static bool Welcomes(World world, Dig dig, int faction) => TownOf(dig.Planner) is not null
        && world.SystemOf<PopulationSystem>()?.Data.Relations is { } all && !all.IsHostile(dig.Owner, faction) && !all.IsHostile(faction, dig.Owner);

    void Help(Dig dig, int faction, float m3)
    {
        if (Array.Find(Caves, c => c.Id == TownOf(dig.Planner)) is not { } cave) return;
        cave.Growth.Help[faction] = cave.Growth.Help.GetValueOrDefault(faction) + m3;
    }

    /// A room is done. The more of it players dug, the sooner the next one starts and the better the town thinks of them.
    void Complete(World world, Cave cave, Dig room, int faction)
    {
        double all = 0;
        foreach (var (helper, m3) in cave.Growth.Help.ToArray())
        {
            float part = Math.Clamp((float)m3 / MathF.Max(room.Volume, 1), 0, 1);
            cave.Growth.Help.Remove(helper);
            all += part;
            if (part >= 0.25f) TownCouncil.Earn(cave, helper, 1);
            TownEconomy.Earn(cave, helper, 10 * part);
            if (part < 0.05f || world.SystemOf<PopulationSystem>()?.Data is not { } data) continue;
            float amount = MathF.Max(1, MathF.Round(8 * part));
            if (data.Relations.Get(faction, helper) < 50) PlayerRelations.Add(world, data.Relations, faction, helper, amount, new(RelationCauseType.Deed), "a room dug for a town");
            else amount = 0;
            Notice(world, helper, $"The town has a new room thanks to you: {data.Db.Find(data.FactionId(faction) ?? "")?.Name} relations +{amount:0}");
        }
        if (all >= 0.25) cave.Growth.Helped++;
        var rooms = RoomsOf(cave).ToArray();
        double usual = TownCouncil.Has(cave, rooms, RoomUse.Workshop) ? HoursBetween * 0.75 : HoursBetween;
        usual *= TownStudies.With(cave, Study.Timbering, 0.75);
        cave.Growth.NextRoom = world.GameHours + usual * (1 - 0.75 * Math.Min(all, 1));
        TownCouncil.Plan(cave, rooms);
    }

    /// Whether the point is on the floor of a room its people dug.
    internal bool InRoom(Cave cave, Vector3 p) => RoomsOf(cave).Any(d => d.IsOpenAt(new(p.X, p.Z)) && MathF.Abs(p.Y - d.Floor) < 25);

    /// The middle of the room, past its corridor.
    internal static Vector2 Middle(Dig dig, float along = 0, float across = 0)
    {
        var room = dig.Plan.Shape.Boxes[^1];
        return dig.Plan.ToMap(new((room.X0 + room.X1) / 2 + along, across));
    }

    /// Called from the update of a town with somebody near: looks for the next room, and does what was dug while nobody was there.
    internal void Expand(World world, Cave cave, TownPlan town, int faction, bool watched)
    {
        var rooms = RoomsOf(cave).ToArray();
        foreach (var room in rooms) room.Owner = faction;
        if (Array.Find(rooms, d => !d.Finished) is { } open)
        {
            double last = cave.Growth.Worked ?? world.GameHours, away = world.GameHours - last;
            if (away > 1 && !watched && cave.Growth.Away == 0) // hungry people dig nothing
            {
                // Only those with a pickaxe dig; those in store are fetched.
                double hours = Math.Min(away, 1000) * Math.Min(1, (cave.Growth.Hands + cave.Growth.Armory.Pickaxes) / (double)RoomPeople);
                float before = open.Done;
                Advance(world, open, (float)hours * AwayPace * Diggers(cave));
                cave.Growth.Worn += open.Done - before;
            }
            cave.Growth.Worked = world.GameHours;
            cave.Growth.NextRoom = null; // set again once this one is done
            if (open.Finished) Complete(world, cave, open, faction);
            return;
        }
        if (rooms.Length > 0 && cave.Growth.NextRoom is null) Complete(world, cave, rooms[^1], faction);
        foreach (var room in rooms) FurnishRoom(world, cave, room, faction);
        if (!settings.TownGrowth || rooms.Length >= MostRooms(cave) || world.GameHours < cave.Growth.NextRoom || !TownEconomy.CanDig(cave, settings.TownHardship)) return;
        if (_digs.Count >= Net.MaxDigs / 2 || world.Terrain.Patches.Count >= WorldTerrain.MaxPatches * 3 / 4) return;
        _looking.Enqueue((cave, faction)); // the place is looked for in ticks of its own
    }

    readonly Queue<(Cave Cave, int Faction)> _looking = [];
    (Cave Cave, int Faction, Plan Plan, Vector3 From, Vector2 Wall, Dig? Dig)? _found; // the place being looked at, one step of it in each tick

    /// One step in a tick, for one town at a time: each takes a few milliseconds.
    void LookForRoom(World world)
    {
        if (_found is not { } place)
        {
            if (_looking.TryDequeue(out var next) && next.Cave.IsTown && Array.IndexOf(Caves, next.Cave) >= 0 && next.Cave.Town is { } town && RoomsOf(next.Cave).All(d => d.Finished)
                && Search(world, next.Cave, town) is { } spot) _found = (next.Cave, next.Faction, spot.Plan, spot.From, spot.Wall, null);
            return;
        }
        if (place.Dig is null)
        {
            // Whether people can walk up to it.
            var target = new Planner(terrain, [.. _digs.Select(o => o.View())]).AimAt(place.From, place.Wall, Tool.Enter, RoomShape, 1);
            _found = target.Dig is { } dig && target.Plan.Forward == place.Plan.Forward && LevelDoor(place.Cave, target.Plan, target.Floor) && Fits(world, place.Cave, target.Plan, target.Floor)
                ? place with { Dig = dig } : null;
            return;
        }
        _found = null;
        if (Array.IndexOf(Caves, place.Cave) < 0 || !place.Cave.IsTown || Route.Of(world.Walkability) is { } paths && Route.Cuts(paths, place.Dig, [.. _digs.Select(o => o.View())])) return;
        Begin(world, place.Cave, place.Faction, place.Dig);
    }

    void Begin(World world, Cave cave, int faction, Dig fresh)
    {
        fresh.Id = (++_lastId).ToString("D5", CultureInfo.InvariantCulture);
        (fresh.Owner, fresh.Planner) = (faction, TownPrefix + cave.Id);
        _digs.Add(fresh);
        _activityChanged = true;
        cave.Growth.Start(fresh.Id, world.GameHours);
    }

    /// One place of the walls each time.
    (Plan Plan, Vector3 From, Vector2 Wall)? Search(World world, Cave cave, TownPlan town)
    {
        // Straight from each street to the wall, in the four directions a dig can have.
        int spots = town.Chambers.Length * 12;
        int step = _searched.GetValueOrDefault(cave.Id);
        if (step >= spots)
        {
            _searched.Remove(cave.Id);
            cave.Growth.NextRoom = world.GameHours + RetryHours;
            return null;
        }
        _searched[cave.Id] = step + 1;
        // Not in the order of the walls: neighbors one after the other would fill one corner of the town.
        int stride = 7;
        while (spots % stride == 0) stride += 2;
        int n = (int)(((long)step * stride + (uint)cave.Seed) % spots);
        var from = TownPlan.Street(town.Chambers[n / 12]) + town.Axis * ((n % 3 - 1) * 60);
        var forward = (n / 3 % 4) switch { 0 => new Vector2(1, 0), 1 => new(0, 1), 2 => new(-1, 0), _ => new(0, -1) };
        if (cave.Clearance(from.X, from.Y) < 30) return null;
        float far = 0;
        while (far < 1400 && cave.Clearance((from + forward * far).X, (from + forward * far).Y) > 0) far += 9;
        var wall = from + forward * far;
        if (far >= 1400 || cave.Inward(wall.X, wall.Y) < cave.Setback + 150) return null;
        if (cave.Colossal is { } hall && (MathF.Abs(hall.Outline(wall)) > 40 || Vector2.Distance(wall, hall.Ledge) < 420)) return null;
        var stand = wall - forward * 45;
        float level = cave.FloorAt(stand.X, stand.Y);
        if (world.Walkability.FloorNear(stand.X, stand.Y, level, 14) is not { } foot || TownPlan.InWay(cave, wall, 0) && cave.Colossal is null) return null;

        var rough = new Plan(Shape.All[RoomShape], Planner.ToGrid(wall), forward);
        return Fits(world, cave, rough, level) ? (rough, foot, wall) : null;
    }

    /// Without a step between the floor of the town and that of the room, all along the door.
    static bool LevelDoor(Cave cave, Plan plan, float floor)
    {
        for (float x = -45; x <= -9; x += 18)
            for (float y = -45; y <= 45; y += 15)
            {
                var p = plan.ToMap(new(x, y));
                bool open = cave.Clearance(p.X, p.Y) > 0;
                // A wall that runs too much across the passage would close half of the door.
                if (open ? MathF.Abs(cave.FloorAt(p.X, p.Y) - floor) > 2 : x < -40 && MathF.Abs(y) < 40) return false;
            }
        return true;
    }

    bool Fits(World world, Cave cave, Plan plan, float floor)
    {
        float half = plan.Shape.Boxes.Max(b => b.HalfWidth);
        if (_digs.Exists(d => Meets(plan, d.Plan) || d.Below is { } lower && Meets(plan, lower.Cut(d.Plan.Forward)))) return false;
        if (Settled(world).Any(c => c != cave && Meets(plan, c))) return false;
        for (float x = 0; x <= plan.Shape.End + 36; x += 18)
            for (float y = -half - 36; y <= half + 36; y += 18)
            {
                var p = plan.ToMap(new(x, y));
                // Its walls stay whole, away from the other rooms of the town, and it never shows on the mountain.
                if (x >= 90 && cave.Clearance(p.X, p.Y) > -25) return false;
                if (x >= 54 && x <= plan.Shape.End && MathF.Abs(y) <= half && terrain.BaseHeightAt(p.X, p.Y) < floor + 100 + Crust) return false;
            }
        var middle = plan.ToMap(new(plan.Shape.End / 2, 0));
        float reach = plan.Shape.Reach / 2 + 150;
        return !world.Buildings.All.Any(b => !cave.Furniture.Contains(b.Id) && Vector2.Distance(new(b.Position.X, b.Position.Z), middle) < reach)
            && cave.Town!.Lots.All(l => !TownPlan.NearLot(l, plan.ToMap(new(-30, 0)), 60));
    }

    /// What they dug while nobody was around, bite by bite and drawn once.
    internal void Advance(World world, Dig dig, float m3)
    {
        TerrainPatch? cut = null;
        while (m3 > 0 && dig.BiteFor(0) is { } bite)
        {
            float work = MathF.Min(m3, bite.Volume - bite.Done + 0.01f);
            cut = dig.Strike(bite, work) ?? cut;
            m3 -= work;
        }
        if (dig.Finished) UpdateReady(world); // or players who help would still be sent to it
        if (cut is null) return;
        QueueCut(world, cut, cut.Id);
        _activityChanged = true;
    }

    /// A bed for each one, light and what they own.
    void FurnishRoom(World world, Cave cave, Dig room, int faction)
    {
        if (world.SystemOf<ConstructionSystem>() is not { } construction) return;
        var center = Middle(room);
        if (cave.Furniture.Any(id => world.Buildings.Find(id) is { } site && Vector2.Distance(new(site.Position.X, site.Position.Z), center) < 110)) return;
        if (world.Walkability.FloorNear(center.X, center.Y, room.Floor, 6) is null) return; // the ground people walk on comes a moment later
        float yaw = MathF.Atan2(-room.Plan.Forward.X, -room.Plan.Forward.Y);
        foreach (var (record, along, across, spin) in ((string, float, float, float)[])[(Residents.Campfire, 0, 0, 0), (Residents.Bed, 34, -48, yaw), (Residents.Bed, 34, 48, yaw), (Residents.Torch, 54, 0, 0), .. Tools(TownCouncil.UseOf(cave, room), yaw)])
        {
            if (construction.Data(record) is not { } plan) continue;
            var at = Middle(room, along, across);
            cave.Furniture.Add(construction.NewSite(world, new(record, new(at.X, room.Floor, at.Y), Quaternion.CreateFromAxisAngle(Vector3.UnitY, spin)),
                plan, true, faction, assignTown: false, townBuilt: true).Id);
        }
    }

    /// What shows the use of a room.
    static (string Record, float Along, float Across, float Yaw)[] Tools(RoomUse use, float yaw) => use switch
    {
        RoomUse.Workshop => [(TownFurnishing.Workbench, -42, 58, yaw), (TownFurnishing.Boxes, -42, -58, yaw)],
        RoomUse.Shop => [(TownFurnishing.Boxes, -42, 58, yaw), (TownFurnishing.Boxes, -42, -58, yaw)],
        RoomUse.Hive => [(TownFurnishing.Barrels, -42, 58, yaw), (TownFurnishing.Barrels, -42, -58, yaw)],
        RoomUse.Yard => [(TownFurnishing.Rack, -42, 58, yaw), (TownFurnishing.Rack, -42, -58, yaw)],
        RoomUse.Machines => [(TownFurnishing.Workbench, -42, 58, yaw), (TownFurnishing.Rack, -42, -58, yaw)],
        RoomUse.Study => [(TownFurnishing.Table, -42, 58, yaw), (TownFurnishing.Bench, -42, -58, yaw)],
        RoomUse.Guards => [(TownFurnishing.Rack, -42, 58, yaw), (TownFurnishing.Bench, -42, -58, yaw)],
        _ => [(Residents.Barrels, -42, 58, yaw)],
    };

    /// The people of a room dig with pickaxes of their own, like anybody: it comes out of the store of the town, it wears down, and without it they do not dig.
    internal void Equip(World world, Cave cave, CharacterCold[] people)
    {
        if (people.Length == 0) return;
        float worn = (float)cave.Growth.Worn;
        if (worn > 0) foreach (var cold in people) Pickaxe.WearDown(cold, worn * _wear / people.Length);
        cave.Growth.Worn = 0;

        if (_data is not null)
            foreach (var cold in people.Where(c => !HasPickaxe(c)))
                if (cold.Inventory is { } bag && cave.Growth.Armory.Take(_data, true) is { } next && !bag.Add(next)) cave.Growth.Armory.Put(next);
        int hands = people.Count(HasPickaxe);
        if (hands == people.Length) cave.Growth.Bare = -1;
        else if (cave.Growth.Bare is null or < 0) cave.Growth.Bare = world.GameHours;
        cave.Growth.Hands = hands;
        cave.Growth.Lacking = people.Length - hands; // a family can be one person
    }

    /// Newcomers have none.
    internal static void Arrive(Cave cave) => cave.Growth.Bare = null;

    internal static bool Armed(CharacterCold cold) => HasPickaxe(cold);

    /// Sends one of the town to the rock. Returns where to stand; null when there is nothing to do.
    internal Vector3? SendToRoom(World world, Dig dig, CharacterId id, int index)
    {
        if (dig.BiteFor(index) is not { } bite) return null;
        var at = Station(world, dig, bite, index); // looks for footing: only here, once in 40 ticks
        _townsfolk[id] = (dig, at, world.Tick + 60);
        return world.Walkability.FloorNear(at.X, at.Y, HeightAt(dig, at) ?? dig.Floor, 14);
    }

    /// What the town of a room knows about pickaxes makes those who are seen at it faster too.
    internal float Sharpness(Dig room) => Array.Find(Caves, c => c.Id == TownOf(room.Planner)) is { } home || (home = Array.Find(Caves, c => c.Colony is { } own && Array.IndexOf(own.Digs, room) >= 0)) is not null ? (float)TownStudies.With(home, Study.SharperPicks, 1.25) : 1;

    /// The digs of a clan that can be walked to from the cave.
    internal Dig[] JoinedTo(Cave cave, int clan)
    {
        var rest = _digs.Where(d => d.Owner == clan && TownOf(d.Planner) is null).ToList();
        var all = new List<Dig>();
        for (int i = rest.Count - 1; i >= 0; i--)
            if (Meets(rest[i].Plan, cave)) { all.Add(rest[i]); rest.RemoveAt(i); }
        for (int k = 0; k < all.Count; k++)
            for (int i = rest.Count - 1; i >= 0; i--)
                if (Joined(all[k], rest[i])) { all.Add(rest[i]); rest.RemoveAt(i); }
        return [.. all.OrderBy(d => d.Id, StringComparer.Ordinal)];
    }

    /// Whether somebody could dig it now, sent there or not: in a town of players it is enough to plan a room.
    internal bool IsReady(World world, Dig dig) => !dig.Finished && (dig.Plan.Link == 0 || dig.Started || Reachable(world, dig));

    /// How fast a town digs, by those who know how to.
    internal static float Diggers(Cave cave) => (0.7f + 0.3f * Townsfolk.Cover(cave, Job.Digger)) * (float)TownStudies.With(cave, Study.SharperPicks, 1.25);

    /// Those of the towns who are at the rock strike it.
    void WorkTowns(World world, Dictionary<CharacterId, DigSound.Worker> workers)
    {
        if (_townsfolk.Count == 0) return;
        var struck = new Dictionary<Dig, (int People, float Total, TerrainPatch? Cut)>();
        foreach (var (id, (dig, spot, until)) in _townsfolk.OrderBy(p => p.Key.Slot).ToArray())
        {
            bool known = world.Characters.TryResolveNext(id, out int slot);
            var cold = known ? world.Characters.Cold(slot) : null;
            if (cold is null || cold.IsPlayer || world.Tick > until || dig.Finished || !_digs.Contains(dig) || !HasPickaxe(cold) || !TownLife.CanWalk(cold) || !world.Characters.Next[slot].Alive)
            {
                if (cold is not null) PutDown(cold, id);
                else _bars.Remove(id);
                _townsfolk.Remove(id);
                continue;
            }
            ref var n = ref world.Characters.Next[slot];
            var (people, total, cut) = struck.GetValueOrDefault(dig);
            if (dig.BiteFor(people) is not { } bite) continue;
            Vector2 feet = new(n.Position.X, n.Position.Z), face = dig.Plan.ToMap(bite.Center);
            if (n.Task == (byte)CharacterTask.GoTo || Vector2.Distance(feet, spot) > Near * 1.5f)
            {
                PutDown(cold, id);
                continue;
            }
            n.Yaw = MathF.Atan2(dig.Plan.Forward.X, dig.Plan.Forward.Y);
            cold.ModClip = new ModClip(Animation, world.Tick);
            if (!_bars.ContainsKey(id)) cold.SetBoneMesh(new BoneMesh(InHand, "Pickaxe.mesh", "Bip01 Prop2", Vector3.Zero, Quaternion.Identity));
            cold.ModTaskBar = _bars[id] = new TaskBar($"Digging {dig.Progress * 100:0}%", dig.Progress);
            var toward = face - feet;
            var offset = toward * MathF.Min(0.4f, 12 / MathF.Max(toward.Length(), 1));
            workers[id] = new(dig.Id, n.Position + new Vector3(offset.X, 12, offset.Y), false);
            float sharp = Sharpness(dig);
            float m3 = DiggerPace * world.Settings.TickSeconds * (0.7f + 0.3f * Math.Clamp(0.65f + (cold.Stats?[Meitou.Data.Gameplay.Bodies.StatsEnumerated.Labouring] ?? 35) / 100, 0, 1.5f)) * sharp;
            Pickaxe.WearDown(cold, m3 * _wear);
            struck[dig] = (people + 1, total + m3, dig.Strike(bite, m3) ?? cut);
        }
        foreach (var (dig, (people, total, cut)) in struck)
        {
            (dig.People, dig.Pace) = (dig.People + people, dig.Pace + total / world.Settings.TickSeconds); // players may be there too
            if (cut is not null) QueueCut(world, cut, cut.Id);
            if (dig.Finished) UpdateReady(world);
        }
    }

    /// The rooms of a town nobody lives in any more go to whoever holds the cave.
    void InheritRooms(Cave cave)
    {
        if (cave.Owner < 0) return;
        foreach (var room in RoomsOf(cave).ToArray())
            if (room.Finished || room.Started) (room.Owner, room.Planner) = (cave.Owner, null);
            else _digs.Remove(room);
    }
}
