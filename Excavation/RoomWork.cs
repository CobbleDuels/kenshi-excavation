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

using static Excavation.DigWork;
using Dig = Excavation.Dig;

using static Excavation.TownLife;

namespace Excavation;

/// What is known of the rooms the people of a cave dig: when the next one can start, and who helped with the open one.
sealed class RoomState
{
    const int MostHelpers = 4096;

    /// The game hour from which the next room can be started. Null until the last one is settled.
    public double? NextRoom;
    /// The game hour up to which the open room was dug.
    public double? Worked;
    /// Since when somebody of the open room has no pickaxe; -1 while all do, null when they have just come.
    public double? Bare;
    /// How many of them have a pickaxe, and how many do not.
    public int Hands, Lacking;
    /// The m³ dug unseen that still have to wear their pickaxes.
    public double Worn;
    /// How many rooms players had a real part in.
    public int Helped;
    /// By faction: the m³ dug of the open room.
    public readonly SortedDictionary<int, double> Help = [];

    /// A room is started: nothing of the wait before it is left.
    public void Start(double now)
    {
        (NextRoom, Bare, Worked) = (null, null, now);
        (Hands, Lacking, Worn) = (0, 0, 0);
    }

    public void Clear()
    {
        Start(0);
        (Worked, Helped) = (null, 0);
        Help.Clear();
    }

    public void Write(BinaryWriter w)
    {
        w.Write(NextRoom ?? double.NaN); w.Write(Worked ?? double.NaN); w.Write(Bare ?? double.NaN); // no hour is ever NaN
        w.Write(Hands); w.Write(Lacking); w.Write(Worn); w.Write(Helped);
        w.Write(Help.Count);
        foreach (var (faction, m3) in Help) { w.Write(faction); w.Write(m3); }
    }

    public void Read(BinaryReader r)
    {
        Clear();
        ReadHead(r);
        ReadHelp(r);
    }

    /// The two parts of it, as version 2.0 has them inside what it knew of a town.
    internal void ReadHead(BinaryReader r)
    {
        (NextRoom, Worked, Bare) = (Hour(), Hour(), Hour());
        (Hands, Lacking, Worn, Helped) = (r.ReadInt32(), r.ReadInt32(), r.ReadDouble(), r.ReadInt32());
        double? Hour() => r.ReadDouble() is var hour && double.IsNaN(hour) ? null : hour;
    }

    internal void ReadHelp(BinaryReader r)
    {
        int n = r.ReadInt32();
        if (n is < 0 or > MostHelpers) throw new InvalidDataException("Invalid rooms of an underground town");
        for (; n > 0; n--) Help[r.ReadInt32()] = r.ReadDouble();
    }

    public void Hash(ref StateHasher h)
    {
        h.Add(NextRoom ?? -2); h.Add(Worked ?? -2); h.Add(Bare ?? -2);
        h.Add(Hands); h.Add(Lacking); h.Add(Worn); h.Add(Helped);
        h.Add(Help.Count);
        foreach (var (faction, m3) in Help) { h.Add(faction); h.Add(m3); }
    }
}

/// The people of an underground town dig new rooms into its walls and then live in them. A room is a dig like any other, owned by the town's faction.
/// What can be overridden is what a second mod knows better: what towns know, need and use their rooms for.
class RoomWork(DigWork owner)
{
    protected readonly DigWork digs = owner;

    const int RoomShape = 4; // Small house: a corridor and a room
    const float DiggerPace = 1.4f; // m³ per second of each
    internal const float AwayPace = 110; // m³ per game hour of all of them, nights included, while nobody is there to see
    protected const float HoursBetween = 48;
    const float RetryHours = 24;
    const float NewPickaxe = 24; // hours until the town gets another for whoever is left without
    const float Crust = 30; // rock left over the roof of a room

    readonly Dictionary<string, int> _searched = []; // how many places of its walls each town has looked at
    readonly Dictionary<CharacterId, (Dig Dig, Vector2 Spot, long Until)> _townsfolk = []; // who was sent to work and where to, and until when that holds

    /// Alone a town stops growing at some point; with help it goes a little further.
    internal virtual int Most(Cave cave) => Rooms(cave);
    internal static int Rooms(Cave cave) => (cave.Colossal is not null ? 5
        : cave.Town?.Identity?.Size switch { TownSize.Hamlet => 1, TownSize.City => 3, _ => 2 }) + Math.Min(2, cave.Digging.Helped);

    /// Whether they have what the next room takes.
    protected virtual bool CanDig(Cave cave) => true;
    /// The hours between two rooms, when nobody helps.
    protected virtual double Pause(Cave cave, Dig[] rooms) => HoursBetween;
    /// How long they dug in the hours nobody saw. Only those with a pickaxe dig; after a day the town has got one for the others.
    protected virtual double Dug(Cave cave, double away) =>
        Math.Min(away, NewPickaxe) * cave.Digging.Hands / DigWork.RoomPeople + Math.Clamp(away - NewPickaxe, 0, 1000);
    /// How much faster or slower somebody is seen to dig.
    protected virtual float Pace(Dig room, CharacterCold cold) => 1;
    protected virtual void Begun(Cave cave, Dig room, double now) => cave.Digging.Start(now);
    protected virtual void Thank(Cave cave, int helper, float part) { }
    protected virtual void Settled(Cave cave, Dig[] rooms) { }
    /// By day everybody is at work. Skeletons need no sleep, so they go on at night.
    protected virtual bool AtWork(CharacterCold cold, float hour, int from, int to) => cold.Race is { IsRobot: true } || hour >= from && hour < to;
    /// Whether the people of that room work in it by day.
    protected virtual bool HasBench(Cave cave, Dig room) => false;
    /// What else stands in a room.
    protected virtual (string Record, float Along, float Across, float Yaw)[] Tools(Cave cave, Dig room, float yaw) => [(Residents.Barrels, -42, 58, yaw)];

    /// Players can work on the room of a town that is not hostile to them.
    internal static bool Welcomes(World world, Dig dig, int faction) => TownOf(dig.Planner) is not null
        && world.SystemOf<PopulationSystem>()?.Data.Relations is { } all && !all.IsHostile(dig.Owner, faction) && !all.IsHostile(faction, dig.Owner);

    internal void Help(Dig dig, int faction, float m3)
    {
        if (Array.Find(digs.Caves, c => c.Id == TownOf(dig.Planner)) is not { } cave) return;
        cave.Digging.Help[faction] = cave.Digging.Help.GetValueOrDefault(faction) + m3;
    }

    /// A room is done. The more of it players dug, the sooner the next one starts and the better the town thinks of them.
    void Complete(World world, Cave cave, Dig room, int faction)
    {
        double all = 0;
        foreach (var (helper, m3) in cave.Digging.Help.ToArray())
        {
            float part = Math.Clamp((float)m3 / MathF.Max(room.Volume, 1), 0, 1);
            cave.Digging.Help.Remove(helper);
            all += part;
            Thank(cave, helper, part);
            if (part < 0.05f || world.SystemOf<PopulationSystem>()?.Data is not { } data) continue;
            float amount = MathF.Max(1, MathF.Round(8 * part));
            if (data.Relations.Get(faction, helper) < 50) PlayerRelations.Add(world, data.Relations, faction, helper, amount, new(RelationCauseType.Deed), "a room dug for a town");
            else amount = 0;
            Notice(world, helper, $"The town has a new room thanks to you: {data.Db.Find(data.FactionId(faction) ?? "")?.Name} relations +{amount:0}");
        }
        if (all >= 0.25) cave.Digging.Helped++;
        var rooms = digs.RoomsOf(cave).ToArray();
        cave.Digging.NextRoom = world.GameHours + Pause(cave, rooms) * (1 - 0.75 * Math.Min(all, 1));
        Settled(cave, rooms);
    }

    /// The middle of the room, past its corridor.
    internal static Vector2 Middle(Dig dig, float along = 0, float across = 0)
    {
        var room = dig.Plan.Shape.Boxes[^1];
        return dig.Plan.ToMap(new((room.X0 + room.X1) / 2 + along, across));
    }

    /// Called from the update of a town with somebody near: looks for the next room, and does what was dug while nobody was there.
    internal void Expand(Turn turn)
    {
        var (world, cave, _, _, _, _, faction, _, viewers, _, _) = turn;
        bool watched = viewers.Any(p => cave.Holds(p.At) || digs.InRoom(cave, p.At));
        var rooms = digs.RoomsOf(cave).ToArray();
        foreach (var room in rooms) room.Owner = faction;
        if (Array.Find(rooms, d => !d.Finished) is { } open)
        {
            double last = cave.Digging.Worked ?? world.GameHours, away = world.GameHours - last;
            if (away > 1 && !watched && Dug(cave, away) is > 0 and var hours)
            {
                float before = open.Done;
                Advance(world, open, (float)hours * AwayPace);
                cave.Digging.Worn += open.Done - before;
            }
            cave.Digging.Worked = world.GameHours;
            cave.Digging.NextRoom = null; // set again once this one is done
            if (open.Finished) Complete(world, cave, open, faction);
            return;
        }
        if (rooms.Length > 0 && cave.Digging.NextRoom is null) Complete(world, cave, rooms[^1], faction);
        foreach (var room in rooms) FurnishRoom(world, cave, room, faction);
        if (!digs.TownsGrow || rooms.Length >= Most(cave) || world.GameHours < cave.Digging.NextRoom || !CanDig(cave)) return;
        if (digs._digs.Count >= Net.MaxDigs / 2 || world.Terrain.Patches.Count >= WorldTerrain.MaxPatches * 3 / 4) return;
        _looking.Enqueue((cave, faction)); // the place is looked for in ticks of its own
    }

    /// Those who dig and live in each room.
    internal static IEnumerable<Post> Posts(TownPlan town, Dig[] rooms) => rooms.Select((room, i) =>
        new Post(RoomPost + i, town.Identity?.Posts.FirstOrDefault(p => p.Use == TownUse.Home).Template ?? Residents.TownFolk, Role.Digger, DigWork.RoomPeople, room.Plan.ToMap(new(-60, 0)), i));

    readonly Queue<(Cave Cave, int Faction)> _looking = [];
    (Cave Cave, int Faction, Plan Plan, Vector3 From, Vector2 Wall, Dig? Dig)? _found; // the place being looked at, one step of it in each tick

    /// One step in a tick, for one town at a time: each takes a few milliseconds.
    internal void LookForRoom(World world)
    {
        if (_found is not { } place)
        {
            if (_looking.TryDequeue(out var next) && next.Cave.IsTown && Array.IndexOf(digs.Caves, next.Cave) >= 0 && next.Cave.Town is { } town && digs.RoomsOf(next.Cave).All(d => d.Finished)
                && Search(world, next.Cave, town) is { } spot) _found = (next.Cave, next.Faction, spot.Plan, spot.From, spot.Wall, null);
            return;
        }
        if (place.Dig is null)
        {
            // Whether people can walk up to it.
            var target = new Planner(digs.Terrain, [.. digs._digs.Select(o => o.View())]).AimAt(place.From, place.Wall, Tool.Enter, RoomShape, 1);
            _found = target.Dig is { } dig && target.Plan.Forward == place.Plan.Forward && LevelDoor(place.Cave, target.Plan, target.Floor) && Fits(world, place.Cave, target.Plan, target.Floor)
                ? place with { Dig = dig } : null;
            return;
        }
        _found = null;
        if (Array.IndexOf(digs.Caves, place.Cave) < 0 || !place.Cave.IsTown || Route.Of(world.Walkability) is { } paths && Route.Cuts(paths, place.Dig, [.. digs._digs.Select(o => o.View())])) return;
        Begin(world, place.Cave, place.Faction, place.Dig);
    }

    void Begin(World world, Cave cave, int faction, Dig fresh)
    {
        fresh.Id = (++digs._lastId).ToString("D5", CultureInfo.InvariantCulture);
        (fresh.Owner, fresh.Planner) = (faction, TownPrefix + cave.Id);
        digs._digs.Add(fresh);
        digs._activityChanged = true;
        Begun(cave, fresh, world.GameHours);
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
            cave.Digging.NextRoom = world.GameHours + RetryHours;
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
        if (digs._digs.Exists(d => Meets(plan, d.Plan) || d.Below is { } lower && Meets(plan, lower.Cut(d.Plan.Forward)))) return false;
        if (digs.Settled(world).Any(c => c != cave && Meets(plan, c))) return false;
        for (float x = 0; x <= plan.Shape.End + 36; x += 18)
            for (float y = -half - 36; y <= half + 36; y += 18)
            {
                var p = plan.ToMap(new(x, y));
                // Its walls stay whole, away from the other rooms of the town, and it never shows on the mountain.
                if (x >= 90 && cave.Clearance(p.X, p.Y) > -25) return false;
                if (x >= 54 && x <= plan.Shape.End && MathF.Abs(y) <= half && digs.Terrain.BaseHeightAt(p.X, p.Y) < floor + 100 + Crust) return false;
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
        if (dig.Finished) digs.UpdateReady(world); // or players who help would still be sent to it
        if (cut is null) return;
        digs.QueueCut(world, cut, cut.Id);
        digs._activityChanged = true;
    }

    /// A bed for each one, light and what they own.
    void FurnishRoom(World world, Cave cave, Dig room, int faction)
    {
        if (world.SystemOf<ConstructionSystem>() is not { } construction) return;
        var center = Middle(room);
        if (cave.Furniture.Any(id => world.Buildings.Find(id) is { } site && Vector2.Distance(new(site.Position.X, site.Position.Z), center) < 110)) return;
        if (world.Walkability.FloorNear(center.X, center.Y, room.Floor, 6) is null) return; // the ground people walk on comes a moment later
        float yaw = MathF.Atan2(-room.Plan.Forward.X, -room.Plan.Forward.Y);
        foreach (var (record, along, across, spin) in ((string, float, float, float)[])[(Residents.Campfire, 0, 0, 0), (Residents.Bed, 34, -48, yaw), (Residents.Bed, 34, 48, yaw), (Residents.Torch, 54, 0, 0), .. Tools(cave, room, yaw)])
        {
            if (construction.Data(record) is not { } plan) continue;
            var at = Middle(room, along, across);
            cave.Furniture.Add(Sites.Add(construction, world, new(record, new(at.X, room.Floor, at.Y), Quaternion.CreateFromAxisAngle(Vector3.UnitY, spin)),
                plan, faction).Id);
        }
    }

    /// The people of a room dig with pickaxes of their own, like anybody: they bring one, it wears down, and without it they do not dig.
    internal virtual void Equip(World world, Cave cave, CharacterCold[] people)
    {
        if (people.Length == 0) return;
        WearDown(cave, people);
        var state = cave.Digging;
        bool came = state.Bare is null;
        if (!people.All(HasPickaxe))
        {
            if (state.Bare < 0) state.Bare = world.GameHours;
            if (came || world.GameHours - state.Bare >= NewPickaxe)
                foreach (var cold in people.Where(c => !HasPickaxe(c)))
                    if (digs._data?.Items.Create(Pickaxe.Item, 1) is { } fresh) cold.Inventory?.Add(fresh);
        }
        state.Hands = people.Count(HasPickaxe);
        state.Lacking = people.Length - state.Hands; // a family can be one person
        if (state.Lacking == 0 || came) state.Bare = -1;
    }

    /// What they dug while nobody saw it.
    protected void WearDown(Cave cave, CharacterCold[] people)
    {
        float worn = (float)cave.Digging.Worn;
        if (worn > 0) foreach (var cold in people) Pickaxe.WearDown(cold, worn * digs._wear / people.Length);
        cave.Digging.Worn = 0;
    }

    /// Newcomers bring their own.
    internal static void Arrive(Cave cave) => cave.Digging.Bare = null;

    internal static bool Armed(CharacterCold cold) => HasPickaxe(cold);

    internal const string RoomPost = "room-";

    internal static CharacterCold[] PeopleOfRoom(World world, Cave cave, string mod, int room) =>
        world.Platoons.FindByTag(mod, Tag(cave, RoomPost + room)) is { State: PlatoonState.Loaded } p ? [.. Members(world, p).Select(m => m.Cold)] : [];

    /// They dig by day until their room is open, and live in it from then on.
    internal void KeepRoom(World world, Cave cave, TownPlan town, Group group, Platoon platoon, Dig room)
    {
        if (world.Squads.Find(platoon.SquadId) is not { } squad) return;
        var home = room.Finished ? Middle(room) : room.Plan.ToMap(new(-60, 0));
        if (squad.HomeCentre != home || group.Squad != squad.Id)
        {
            group.Squad = squad.Id;
            (squad.HomeCentre, squad.HomeRadius) = (home, room.Finished ? 60 : 85);
            world.Defer(new SetSquadPackages(squad.Id, [new SquadPackage(0, group.Behavior)]) { Tick = world.Tick + 1 });
        }
        if (!room.Finished) Equip(world, cave, [.. Members(world, platoon).Select(m => m.Cold)]);
        int index = 0;
        foreach (var (id, cold, at) in Members(world, platoon))
        {
            int place = index++;
            if (!CanWalk(cold)) continue;
            Vector3? goal;
            if (!room.Finished && AtWork(cold, world.Hour, 6, 21) && Armed(cold)) goal = SendToRoom(world, room, id, place);
            else if (cold.Running?.Row == TaskType.MoveCusOrdered) continue;
            else if (!room.Finished) goal = Floor(world, cave, home + town.Axis * (place * 22));
            else if (AtWork(cold, world.Hour, 7, 19) && HasBench(cave, room))
            {
                var bench = Middle(room, -20, place % 2 == 0 ? 34 : -34); // the people of a workshop work there by day
                goal = world.Walkability.FloorNear(bench.X, bench.Y, room.Floor, 14);
            }
            else if (world.Hour is >= 7 and < 19 && ((int)(world.GameHours * 4) + id.Slot) % 3 != 0) goal = Floor(world, cave, Stroll(town, (int)(world.GameHours * 4) / 6 + id.Slot));
            else
            {
                var spot = Middle(room, 14, place % 2 == 0 ? -30 : 30);
                goal = world.Walkability.FloorNear(spot.X, spot.Y, room.Floor, 14);
            }
            if (goal is { } to && Vector3.DistanceSquared(at, to) > 16 * 16) world.GiveOrder(id, TaskType.MoveCusOrdered, point: to);
        }
    }

    /// Sends one of the town to the rock. Returns where to stand; null when there is nothing to do.
    internal Vector3? SendToRoom(World world, Dig dig, CharacterId id, int index)
    {
        if (dig.BiteFor(index) is not { } bite) return null;
        var at = digs.Station(world, dig, bite, index); // looks for footing: only here, once in 40 ticks
        _townsfolk[id] = (dig, at, world.Tick + 60);
        return world.Walkability.FloorNear(at.X, at.Y, digs.HeightAt(dig, at) ?? dig.Floor, 14);
    }

    /// Those of the towns who are at the rock strike it.
    internal void WorkTowns(World world, Dictionary<CharacterId, DigSound.Worker> workers)
    {
        if (_townsfolk.Count == 0) return;
        var struck = new Dictionary<Dig, (int People, float Total, TerrainPatch? Cut)>();
        foreach (var (id, (dig, spot, until)) in _townsfolk.OrderBy(p => p.Key.Slot).ToArray())
        {
            bool known = world.Characters.TryResolveNext(id, out int slot);
            var cold = known ? world.Characters.Cold(slot) : null;
            if (cold is null || cold.IsPlayer || world.Tick > until || dig.Finished || !digs._digs.Contains(dig) || !HasPickaxe(cold) || !TownLife.CanWalk(cold) || !world.Characters.Next[slot].Alive)
            {
                if (cold is not null) digs.PutDown(cold, id);
                else digs._bars.Remove(id);
                _townsfolk.Remove(id);
                continue;
            }
            ref var n = ref world.Characters.Next[slot];
            var (people, total, cut) = struck.GetValueOrDefault(dig);
            if (dig.BiteFor(people) is not { } bite) continue;
            Vector2 feet = new(n.Position.X, n.Position.Z), face = dig.Plan.ToMap(bite.Center);
            if (n.Task == (byte)CharacterTask.GoTo || Vector2.Distance(feet, spot) > Near * 1.5f)
            {
                digs.PutDown(cold, id);
                continue;
            }
            n.Yaw = MathF.Atan2(dig.Plan.Forward.X, dig.Plan.Forward.Y);
            cold.ModClip = new ModClip(Animation, world.Tick);
            if (!digs._bars.ContainsKey(id)) cold.SetBoneMesh(new BoneMesh(InHand, "Pickaxe.mesh", "Bip01 Prop2", Vector3.Zero, Quaternion.Identity));
            cold.ModTaskBar = digs._bars[id] = new TaskBar($"Digging {dig.Progress * 100:0}%", dig.Progress);
            var toward = face - feet;
            var offset = toward * MathF.Min(0.4f, 12 / MathF.Max(toward.Length(), 1));
            workers[id] = new(dig.Id, n.Position + new Vector3(offset.X, 12, offset.Y), false);
            float m3 = DiggerPace * world.Settings.TickSeconds * Pace(dig, cold);
            Pickaxe.WearDown(cold, m3 * digs._wear);
            struck[dig] = (people + 1, total + m3, dig.Strike(bite, m3) ?? cut);
        }
        foreach (var (dig, (people, total, cut)) in struck)
        {
            (dig.People, dig.Pace) = (dig.People + people, dig.Pace + total / world.Settings.TickSeconds); // players may be there too
            if (cut is not null) digs.QueueCut(world, cut, cut.Id);
            if (dig.Finished) digs.UpdateReady(world);
        }
    }
}
