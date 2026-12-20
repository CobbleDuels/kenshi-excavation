using System.Numerics;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Population;

namespace Excavation;

/// Who lives in a cave and what is in it. The animals, bandits and factions are the ones the game already puts in that region.
static class Residents
{
    // The game's own behaviors: attack anyone, or only enemies; either way without wandering off across the map.
    const string AttackAll = "47957-rebirth.mod", AttackEnemies = "96361-rebirth.mod";
    const string RobotSpiders = "62778-rebirth.mod", Guards = "55647-rebirth.mod", AncientMachines = "42085-rebirth.mod", Savages = "3943-gamedata.base";
    const string DustBandits = "1302-gamedata.base", DustFaction = "200-gamedata.base";

    static readonly HashSet<string> Bandits =
    [
        DustFaction, "1305-gamedata.base", "1085-gamedata.base", "16860-gamedata.base", "96156-rebirth.mod", "42022-rebirth.mod", "54297-rebirth.mod",
        "42235-rebirth.mod", "96175-rebirth.mod", "1532482-__May 18 2.mod", "66292-rebirth.mod", "63028-Dialogue.mod", "95512-rebirth.mod",
    ];
    static readonly HashSet<string> Major =
    [
        "518-gamedata.base", "18893-rebirth.mod", "51638-rebirth.mod", "51652-rebirth.mod", "42257-rebirth.mod", "51357-rebirth.mod", // cannibals, fogmen, swamp ninjas, sabres, berserkers, Kral
        "11624-Dialogue (10).mod", "1083-gamedata.base", "defaultEmpireFactionSID", "56777-Dialogue.mod", "57737-rebirth.mod", "56595-Dialogue.mod", // shek, holy nation, united cities, southern hive, legion, bones
        "62805-rebirth.mod", "62806-rebirth.mod", "62792-rebirth.mod", "96261-rebirth.mod", "96359-rebirth.mod", "97613-rebirth.mod", // reavers, crab, skeleton bandits, gorillo, fishmen, thralls
        "55101-rebirth.mod", "54587-rebirth.mod", "49377-rebirth.mod", "18007-rebirth.mod", "16855-gamedata.base", "1084-gamedata.base", // slave hunters, manhunters, flotsam, black dragon, cannibal hunters, slavers
    ];
    /// The ones that own towns and care about what is around them: shek, holy nation, united cities and their farms, hives, tech hunters,
    /// traders, mongrel, swamp, anti-slavers, flotsam.
    static readonly HashSet<string> Towns =
    [
        "11624-Dialogue (10).mod", "1083-gamedata.base", "defaultEmpireFactionSID", "51646-Dialogue.mod", "56777-Dialogue.mod", "18000-gamedata.base",
        "1233-gamedata.base", "1088-gamedata.base", "18891-rebirth.mod", "41162-Dialogue.mod", "48814-Dialogue.mod", "58229-Dialogue.mod", "49377-rebirth.mod",
    ];
    static readonly string[] Beasts = ["wolf", "spider", "skimmer", "gorillo", "beak", "crab", "bat", "raptor"];
    static readonly string[] NotInCaves = ["caravan", "lost", "escape", "solo skeleton", "invasion", "dead", "alive", "broken", "override", "diaspora", "weakened", "robot", "massive", "elder", "mega"];

    const string Campfire = "16848-nodes_otto1.mod", Bed = "16845-nodes_otto1.mod", Chest = "3466-otto.mod", Torch = "5437-new_furniture_otto.mod", LargeTorch = "44905-rebirth.mod", Cage = "1783-gamedata.base",
        Boxes = "5193-TwoStorey.mod", Throne = "56107-Newwworld.mod", Barrels = "896-gamedata.base";
    static readonly string[] Tents = ["18026-small_changes_otto.mod", "2330-Cannibals.mod", "2614-Cannibals.mod"];
    const string LargeTent = "18028-small_changes_otto.mod";
    const string AncientHouse = "3793-TwoStorey.mod", Machine = "48455-rebirth.mod", RobotBed = "64650-Newwworld.mod", Refinery = "42169-gamedata.base", AncientCrate = "14394-Newwworld.mod";

    static readonly (string Item, int Limit)[] Common =
    [
        ("1866-gamedata.base", 6), // raw iron
        ("42158-gamedata.base", 4), // copper
        ("42159-gamedata.base", 3), // iron plates
        ("42334-changes_otto.mod", 3), // dried meat
        ("209-gamedata.base", 1), // first aid kit
        ("5348-gamedata.base", 1), // lantern
        (Pickaxe.Item, 1),
    ];
    static readonly string[] Rare =
    [
        "43953-rebirth.mod", // ancient science book
        "43951-rebirth.mod", // engineering research
        "43395-changes_otto.mod", // skeleton muscle
        "1359-gamedata.base", // advanced first aid kit
    ];

    readonly record struct Crew(string Model, string Faction);

    /// Who comes to take an empty cave. FromOutside: appears there and walks in; without it they are already inside. Occupied: the player lives in it.
    public readonly record struct Wave(Vector2? FromOutside, int Owner);

    /// What to call a group: the faction, or the name of the animal.
    public static (string Name, bool Animal) Name(PopulationData data, string model, int faction)
    {
        string owner = data.Db.Find(data.FactionId(faction) ?? "")?.Name ?? "Somebody";
        if (data.Db.Find(model) is not { } crew || crew.GetReferences("squad").Count + crew.GetReferences("leader").Count > 0) return (owner, false);
        string? animal = crew.GetReferences("animals").Select(a => data.Db.Find(a.TargetStringId)?.Name).FirstOrDefault(n => !string.IsNullOrEmpty(n));
        if (animal is not null && !animal.EndsWith('s')) animal += "s";
        return (animal ?? owner, animal is not null);
    }

    public static string FactionOf(PopulationData data, string name) => Bandits.Concat(Major).FirstOrDefault(f => data.Db.Find(f)?.Name == name) ?? "";

    /// Bandits don't say thanks for a cleared cave.
    public static bool HasTowns(string faction) => Towns.Contains(faction);

    /// false while the cave floor can't be walked on yet.
    public static bool Settle(World world, Cave cave, string mod, Wave? wave = null)
    {
        var rooms = cave.Rooms;
        if (!Array.TrueForAll(rooms, s => world.Walkability.IsWalkable(s.X, s.Z, s.Y))) return false;
        if (world.SystemOf<PopulationSystem>() is not { } population || world.SystemOf<ConstructionSystem>() is not { } digs) return true;

        var data = population._data;
        var r = new Random(unchecked(cave.Seed + (wave is null ? 0 : 104729 * (cave.Waves + 1))));
        var radii = cave.Radii;
        int deep = Enumerable.Range(0, rooms.Length).MaxBy(i => Vector2.DistanceSquared(Planned(rooms[i]), cave.Mouth));
        int largest = Enumerable.Range(0, rooms.Length).MaxBy(i => radii[i]);
        var (beasts, people, camp) = OfRegion(data, cave.Mouth);
        if (wave is { } incoming)
        {
            Arrive(incoming);
            return true;
        }

        cave.Furnished = cave.Kind is not (CaveKind.Den or CaveKind.Empty);
        switch (cave.Kind)
        {
            case CaveKind.Den:
                var animal = beasts.Count > 0 ? beasts[r.Next(beasts.Count)] : new(RobotSpiders, AncientMachines);
                MoveIn(animal, deep, r.Next(3, 7), AttackAll, false);
                if (rooms.Length > 2) MoveIn(animal, 1 + r.Next(rooms.Length - 1), r.Next(1, 4), AttackAll, true);
                break;

            case CaveKind.Hideout:
            {
                var crew = PickKind(Bandits, PickKind(Major, new(DustBandits, DustFaction)));
                MoveIn(crew, largest, r.Next(4, 8), BehaviorOf(crew), false);
                MoveIn(crew, largest, 2, BehaviorOf(crew), true);
                SetUpCamp(crew.Faction, largest, r.Next(2, 4), false);
                break;
            }

            case CaveKind.Base:
            {
                var crew = PickKind(Major, PickKind(Bandits, new(DustBandits, DustFaction)));
                string style = BehaviorOf(crew);
                MoveIn(crew, largest, 8, style, false);
                for (int i = 0; i < 3; i++) MoveIn(crew, i == 0 ? 0 : largest, r.Next(3, 6), style, true);
                for (int i = 0; i < rooms.Length; i++)
                {
                    if (i != largest) MoveIn(crew, i, r.Next(2, 5), style, false);
                    SetUpCamp(crew.Faction, i, i == largest ? 8 : 3, i == largest);
                }
                break;
            }

            case CaveKind.Ruin:
                MoveIn(new(Guards, AncientMachines), largest, r.Next(3, 6), AttackAll, false);
                MoveIn(new(RobotSpiders, AncientMachines), largest, r.Next(2, 5), AttackAll, true);
                Laboratory();
                break;
        }

        bool inhabited = cave.Kind is CaveKind.Hideout or CaveKind.Base;
        for (int i = 0; i < rooms.Length; i++)
            for (int n = r.Next(1, inhabited ? 6 : 3); n > 0; n--)
            {
                var (item, limit) = Common[r.Next(Common.Length)];
                DropItems(item, r.Next(1, limit + 1), rooms[i], radii[i] * 0.5f);
            }
        for (int n = cave.Kind is CaveKind.Ruin or CaveKind.Base ? 4 : 1; n > 0; n--)
            DropItems(Rare[r.Next(Rare.Length)], 1, n > 1 ? rooms[largest] : cave.DeadEnd, n > 1 ? radii[largest] * 0.6f : 6);
        return true;

        // Ancient robots don't come back; otherwise the size of the cave favors whoever fits it, and always people or animals of this region.
        void Arrive(Wave incoming)
        {
            beasts.RemoveAll(f => f.Faction == AncientMachines || data.Db.Find(f.Model)?.Name.Contains("lone", StringComparison.OrdinalIgnoreCase) == true);
            if (incoming.Owner >= 0)
                people.RemoveAll(crew => data.Relations.IsTacticalAlly(data.FactionIndex(crew.Faction), incoming.Owner));
            // A rival, not reinforcements: whoever contests it is always someone else.
            if (cave.Groups.Count > 0)
            {
                beasts.RemoveAll(f => Name(data, f.Model, data.FactionIndex(f.Faction)).Name == cave.Who);
                people.RemoveAll(g => Name(data, g.Model, data.FactionIndex(g.Faction)).Name == cave.Who);
            }
            bool contested = cave.Groups.Count > 0;
            var (animal, majors) = cave.Kind switch { CaveKind.Den => (60, 8), CaveKind.Empty => (50, 10), CaveKind.Hideout => (30, 15), CaveKind.Ruin => (35, 25), _ => (20, 50) };
            int random = r.Next(100);
            Crew none = default;
            var crew = random < animal && beasts.Count > 0 ? beasts[r.Next(beasts.Count)]
                : random >= 100 - majors ? PickKind(Major, PickKind(Bandits, none)) : PickKind(Bandits, PickKind(Major, none));
            if (crew.Model is null)
            {
                if (beasts.Count == 0) return;
                crew = beasts[r.Next(beasts.Count)];
            }
            bool beast = beasts.Contains(crew), large = cave.Kind == CaveKind.Base;
            string style = beast || contested || incoming.Owner >= 0 ? AttackAll : BehaviorOf(crew);
            MoveIn(crew, largest, large ? 8 : beast ? r.Next(3, 7) : r.Next(4, 8), style, false);
            MoveIn(crew, largest, r.Next(2, 4), style, true);
            if (large && !beast)
                for (int i = 0; i < rooms.Length; i++)
                    if (i != largest) MoveIn(crew, i, r.Next(2, 5), style, i % 2 == 0);
            if (incoming.FromOutside is not null || cave.Groups.Count == 0) return; // with the player around, nothing appears out of nowhere
            if (!beast && !cave.Furnished)
            {
                SetUpCamp(crew.Faction, largest, r.Next(2, 4), false);
                cave.Furnished = true;
            }
            // What they brought, or what is left of the people they caught.
            for (int i = 0; i < rooms.Length; i++)
                if (r.Next(3) > 0)
                {
                    var (item, limit) = Common[r.Next(Common.Length)];
                    DropItems(item, r.Next(1, limit + 1), rooms[i], radii[i] * 0.5f);
                }
            if (r.Next(large ? 2 : 5) == 0) DropItems(Rare[r.Next(Rare.Length)], 1, rooms[largest], radii[largest] * 0.6f);
        }

        // Bandits and hostile factions attack whoever comes in; the others only enemies.
        string BehaviorOf(Crew crew) => data.Db.Find(crew.Faction)?.GetInt("default relation") < 0 || Bandits.Contains(crew.Faction) ? AttackAll : AttackEnemies;

        Crew PickKind(HashSet<string> factions, Crew fallback)
        {
            var locals = people.FindAll(t => factions.Contains(t.Faction));
            return locals.Count > 0 ? locals[r.Next(locals.Count)] : fallback;
        }

        void MoveIn(Crew crew, int room, int count, string behavior, bool patrols)
        {
            // Some of the game's groups come out of the draw empty; then another one of the same faction goes in.
            int id = -1;
            foreach (var t in beasts.Concat(people).Where(t => t.Faction == crew.Faction && beasts.Contains(t) == beasts.Contains(crew)).OrderBy(_ => r.Next()).Prepend(crew))
            {
                id = population.SpawnPlatoon(world, data.FactionIndex(t.Faction), t.Model, 0, wave?.FromOutside ?? Planned(rooms[room]), 0, wave?.FromOutside is null ? radii[room] * 0.6f : 120, maxMembers: count);
                if (id < 0) continue;
                crew = t;
                break;
            }
            if (id >= 0)
            {
                // Held by the mod, so the game does not send it wandering between towns off screen; the tag finds it again after loading.
                string tag = $"{cave.Id}/{(wave is null ? "" : $"{cave.Waves + 1}.")}{cave.Groups.Count}";
                if (cave.Groups.Count == 0) (cave.Who, cave.Animal) = Name(data, crew.Model, data.FactionIndex(crew.Faction));
                PopulationSystem.HoldPlatoon(world, id, mod, true);
                world.Platoons.Find(id)!.ModTags[mod] = tag;
                cave.Groups.Add(new(tag, behavior, patrols) { Platoon = id });
            }
        }

        void SetUpCamp(string faction, int room, int beds, bool headquarters)
        {
            var center = Planned(rooms[room]);
            float radius = radii[room];
            Build(Campfire, center, 0);
            string[] furniture = camp.TryGetValue(faction, out var own) ? own : [];
            float a = r.NextSingle() * MathF.Tau;
            // Beds facing the fire, then what stands against the walls.
            for (int i = 0; i < beds; i++, a += MathF.Tau / beds) Build(Bed, center + Toward(a) * MathF.Min(radius * 0.42f, 60), a);
            a += 0.4f;
            var rest = new List<string> { Chest, Torch, Boxes };
            if (headquarters) rest.AddRange([Torch, Chest, Torch, Chest, LargeTorch, Barrels, Torch, Boxes, LargeTorch, Cage, Torch, Cage, LargeTorch]);
            else if (radius > 70) rest.Add(LargeTorch);
            rest.AddRange(furniture.OrderBy(_ => r.Next()).Take(headquarters ? 6 : 2));
            for (int i = 0; i < rest.Count; i++) Build(rest[i], center + Toward(a + i * MathF.Tau / rest.Count) * radius * 0.74f, a + i * MathF.Tau / rest.Count);
            if (radius < 85) return;
            for (int i = 0, n = headquarters ? 4 : 1; i < n; i++)
                Build(headquarters && i == 0 ? LargeTent : Tents[r.Next(Tents.Length)], center + Toward(a + 0.35f + i * MathF.Tau / n) * radius * 0.74f, a + i * MathF.Tau / n);
            // The game's fire reaches 14 m and the torch 7: a large hall needs several.
            for (int i = 0, n = headquarters ? 4 : 1; i < n; i++) Build(Campfire, center + Toward(a + 0.8f + i * MathF.Tau / n) * radius * 0.6f, 0);
            if (headquarters) Build(Throne, center + Toward(a + 0.35f + 0.5f) * radius * 0.5f, a + 0.85f);

            void Build(string piece, Vector2 spot, float spin) => Assemble(piece, faction, spot, spin, 12);
        }

        /// The old structure in the middle of the hall, machines around it.
        void Laboratory()
        {
            var center = Planned(rooms[largest]);
            float radius = radii[largest], a = r.NextSingle() * MathF.Tau;
            Assemble(AncientHouse, AncientMachines, center, a, 100);
            string[] pieces = [Refinery, Machine, AncientCrate, Machine, RobotBed, AncientCrate, Machine, RobotBed, Machine, AncientCrate];
            for (int i = 0; i < pieces.Length; i++)
                Assemble(pieces[i], AncientMachines, center + Toward(a + 0.6f + i * MathF.Tau / pieces.Length) * radius * 0.8f, a + i * 1.3f, i == 0 ? 30 : 10);
        }

        void Assemble(string piece, string faction, Vector2 spot, float spin, float clearance)
        {
            if (cave.Clearance(spot.X, spot.Y) < clearance || digs.Data(piece) is not { } plan) return;
            var place = new Vector3(spot.X, cave.FloorAt(spot.X, spot.Y), spot.Y);
            digs.NewSite(world, new PlannedBuilding(piece, place, Quaternion.CreateFromAxisAngle(Vector3.UnitY, spin)), plan, true, data.FactionIndex(faction),
                assignTown: false, townBuilt: true);
            world.Buildings.Touch();
        }

        void DropItems(string item, int count, Vector3 spot, float radius)
        {
            if (data.Items.Create(item, count) is not { } stack) return;
            if (item == Pickaxe.Item) stack.Charges = stack.MaxCharges * (0.2f + 0.5f * r.NextSingle()); // abandoned, already used
            var p = Planned(spot) + Toward(r.NextSingle() * MathF.Tau) * r.NextSingle() * radius;
            world.GroundItems.Place(stack, new(p.X, cave.FloorAt(p.X, p.Y), p.Y), r.NextSingle() * MathF.Tau, null, -1);
        }
    }

    /// The animals, the armed groups and the camp furniture of the region, taken from the game's data.
    static (List<Crew> Beasts, List<Crew> People, Dictionary<string, string[]> Camp) OfRegion(PopulationData data, Vector2 spot)
    {
        List<Crew> beasts = [], people = [];
        var furniture = new Dictionary<string, string[]>();
        if (data.BiomeGroupAt(spot) is not { } id || data.Db.Find(id) is not { } region) return (beasts, people, furniture);

        foreach (var nest in region.GetReferences("nests"))
        {
            if (data.Db.Find(nest.TargetStringId) is not { } place) continue;
            string? owner = place.GetReferences("faction").Select(f => f.TargetStringId).LastOrDefault();
            if (owner is not null && place.GetReferences("debris building") is { Count: > 0 } m) furniture[owner] = [.. m.Select(x => x.TargetStringId)];
            foreach (var resident in place.GetReferences("roaming squads")) Look(resident.TargetStringId, owner);
        }
        foreach (var wanderer in region.GetReferences("homeless spawns")) Look(wanderer.TargetStringId, null);
        return (beasts, people, furniture);

        void Look(string model, string? owner)
        {
            if (data.Db.Find(model) is not { Type: FcsRecordType.SquadTemplate } crew) return;
            string name = crew.Name.ToLowerInvariant();
            string faction = crew.GetReferences("faction").Select(f => f.TargetStringId).LastOrDefault() ?? owner ?? Savages;
            bool members = crew.GetReferences("squad").Count + crew.GetReferences("leader").Count > 0;
            if (!members)
            {
                bool robot = faction == AncientMachines;
                if (crew.GetReferences("animals").Count > 0 && (robot || Array.Exists(Beasts, name.Contains)) && !name.Contains("massive") && !name.Contains("levi") && !name.Contains("army")) beasts.Add(new(model, faction));
            }
            else if ((Bandits.Contains(faction) || Major.Contains(faction)) && !Array.Exists(NotInCaves, name.Contains)) people.Add(new(model, faction));
        }
    }

    /// Ties each group to the cave as soon as it shows up, and walks the patrols.
    public static void Update(World world, Cave cave, string mod)
    {
        if (cave.Groups.Count == 0 || world.Tick % 40 != cave.Seed % 40) return;
        Vector3[]? patrolPoints = null;
        // Every other day, the patrols go out by day to hunt or rob nearby; at night everyone comes back.
        int hour = world.Hour, day = (int)(world.GameHours / 24);
        bool exit = cave.Kind != CaveKind.Ruin && hour is >= 8 and < 18 && (cave.Seed + day) % 2 == 0;
        // In a fight over the cave, each side looks for whoever still stands on the other.
        var rivals = new List<(int Faction, Vector3 Where)>();
        var owners = cave.Groups.Select(g => world.Platoons.Find(g.Platoon)).OfType<Meitou.Simulation.Factions.Platoon>().ToList();
        if (owners.Exists(p => p.Faction != owners[0].Faction))
            foreach (var p in owners)
                foreach (var id in world.Squads.Find(p.SquadId)?.Members ?? [])
                    if (world.Characters.TryResolveNext(id, out int s) && world.Characters.Next[s].Alive && world.Characters.Cold(s) is { Medical: not { Incapacitated: true } })
                        rivals.Add((p.Faction, world.Characters.Next[s].Position));
        foreach (var group in cave.Groups)
        {
            if (group.Platoon < 0 && !group.Searched) (group.Platoon, group.Searched) = (world.Platoons.FindByTag(mod, group.Tag)?.Id ?? -1, true);
            // Off screen, whoever strayed goes back home.
            if (world.Platoons.Find(group.Platoon) is { State: Meitou.Simulation.Factions.PlatoonState.Unloaded, ModGoal: null } far && Vector2.Distance(far.Position, cave.Mouth) > cave.Reach * 2 + 300)
                PopulationSystem.SendPlatoon(world, far.Id, mod, cave.Mouth);
            if (world.Platoons.Find(group.Platoon) is not { SquadId: >= 0 } platoon || world.Squads.Find(platoon.SquadId) is not { } squad) continue;
            if (group.Squad != squad.Id)
            {
                group.Squad = squad.Id;
                world.Defer(new SetSquadPackages(squad.Id, [new SquadPackage(0, group.Behavior)]) { Tick = world.Tick + 1 });
            }
            foreach (var id in squad.Members)
            {
                if (!world.Characters.TryResolveNext(id, out int slot)) continue;
                ref var n = ref world.Characters.Next[slot];
                if (!n.Alive || n.Task != (byte)CharacterTask.Idle || world.Characters.Cold(slot) is null) continue;
                var random = new Random(unchecked((int)(world.Tick * 31 + slot * 7919 + cave.Seed)));
                if (rivals.Where(v => v.Faction != platoon.Faction).Select(v => (Vector3?)v.Where).MinBy(v => Vector3.Distance(v!.Value, world.Characters.Next[slot].Position)) is { } rival)
                {
                    world.GiveOrder(id, TaskType.MoveCusOrdered, point: rival);
                    continue;
                }
                // On patrol, stops a little at each point; guards only go back when a fight took them outside.
                bool left = cave.Clearance(n.Position.X, n.Position.Z) < 0;
                bool outside = exit && group.Patrols;
                if ((!left || outside) && (!group.Patrols || random.Next(5) != 0)) continue;
                if (outside && Surroundings(world, cave, random) is { } there)
                {
                    world.GiveOrder(id, TaskType.MoveCusOrdered, point: there);
                    continue;
                }
                patrolPoints ??= [.. cave.PatrolPoints, .. cave.Rooms];
                var to = patrolPoints[random.Next(patrolPoints.Length)];
                world.GiveOrder(id, TaskType.MoveCusOrdered, point: to);
            }
        }
    }

    /// A walkable point around the mouth, on the outside.
    static Vector3? Surroundings(World world, Cave c, Random random)
    {
        for (int i = 0; i < 6; i++)
        {
            var p = c.Mouth - c.Forward * 700 + Toward(random.NextSingle() * MathF.Tau) * random.NextSingle() * 900;
            if (c.Inward(p.X, p.Y) < 0 && world.Walkability.IsWalkable(p.X, p.Y)) return new(p.X, world.Walkability.GroundHeight(p.X, p.Y), p.Y);
        }
        return null;
    }

    /// The kind drawn, changed when nobody in the region could live there: with no faction or bandit it becomes a ruin or a den, with no animal it stays empty.
    public static CaveKind FitToRegion(PopulationData? data, Vector2 spot, CaveKind kind)
    {
        if (data is null) return kind;
        var (beasts, people, _) = OfRegion(data, spot);
        bool bandits = people.Exists(t => Bandits.Contains(t.Faction)), majors = people.Exists(t => Major.Contains(t.Faction));
        return kind switch
        {
            CaveKind.Base when !bandits && !majors => CaveKind.Ruin,
            CaveKind.Hideout when !bandits && !majors => beasts.Count > 0 ? CaveKind.Den : CaveKind.Empty,
            CaveKind.Den when beasts.Count == 0 => majors || bandits ? CaveKind.Hideout : CaveKind.Empty,
            _ => kind,
        };
    }

    static Vector2 Planned(Vector3 p) => new(p.X, p.Z);
    static Vector2 Toward(float a) => new(MathF.Cos(a), MathF.Sin(a));
}
