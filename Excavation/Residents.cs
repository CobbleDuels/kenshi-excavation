using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.CompilerServices;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay;
using Meitou.Data.Gameplay.Construction;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Data.Gameplay.Ai;
using Meitou.Data.Characters;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Population;

namespace Excavation;

/// Who lives in a cave and what is in it. The animals, bandits and factions are the ones the game already puts in that region.
static class Residents
{
    // The game's own behaviors: attack anyone, or only enemies; either way without wandering off across the map.
    internal const string AttackAll = "47957-rebirth.mod";
    internal const string AttackEnemies = "96361-rebirth.mod";
    const string RobotSpiders = "62778-rebirth.mod", Guards = "55647-rebirth.mod", Savages = "3943-gamedata.base";
    internal const string AncientMachines = "42085-rebirth.mod";
    internal const string DustBandits = "1302-gamedata.base", DustFaction = "200-gamedata.base";
    internal const string TownFaction = "1233-gamedata.base", TownGuards = "98561-rebirth.mod", TownFolk = "1125-gamedata.base";
    internal const string TownShop = "50357-rebirth.mod", TownRecruits = "50563-Dialogue.mod", TownIdle = "3011-gamedata.base";
    internal const string Counter = "3469-otto.mod";
    const string Table = "3471-otto.mod";
    internal const string TownTag = "/town/";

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
    // Squads the map's own events use, or too big for a cave. Only a veto: a name that says nothing is judged by its data.
    static readonly string[] NotInCaves = ["caravan", "lost", "escape", "solo skeleton", "invasion", "dead", "alive", "broken", "override", "diaspora", "weakened", "robot", "massive", "elder", "mega"];
    static readonly string[] TooBig = ["massive", "levi", "army"];

    static readonly HashSet<string> OpenGroundRaces =
    [
        "3966-gamedata.base", // leviathan
        "3985-gamedata.base", "3992-gamedata.base", "3998-gamedata.base", // bull, goat, garru
    ];
    static readonly HashSet<string> GrazingRaces = ["44910-rebirth.mod", "42071-small_changes_otto.mod"]; // river and swamp raptors

    static readonly HashSet<string> PassingSquads =
    [
        "51389-rebirth.mod", "51390-rebirth.mod", // the two camps at Bugmaster's
        "46994-rebirth.mod", // hireable bar mercenaries
        "62658-Dialogue.mod", "42087-rebirth.mod", // traveller and skeleton searcher
    ];

    internal const string Cage = "1783-gamedata.base", Chest = "3466-otto.mod", AncientCrate = "14394-Newwworld.mod";
    internal const string Campfire = "16848-nodes_otto1.mod", Bed = "16845-nodes_otto1.mod", Torch = "5437-new_furniture_otto.mod", LargeTorch = "44905-rebirth.mod",
        Boxes = "5193-TwoStorey.mod", Throne = "56107-Newwworld.mod", Barrels = "896-gamedata.base";
    static readonly string[] Tents = ["18026-small_changes_otto.mod", "2330-Cannibals.mod", "2614-Cannibals.mod"];
    const string LargeTent = "18028-small_changes_otto.mod";
    const string AncientHouse = "3793-TwoStorey.mod", Machine = "48455-rebirth.mod", RobotBed = "64650-Newwworld.mod", Refinery = "42169-gamedata.base";

    internal static readonly (string Item, int Limit)[] Common =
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

    readonly record struct Crew(string Model, string Faction, int Weight = 1);

    /// Who comes to take an empty cave. FromOutside: appears there and walks in; without it they are already inside. Owner: the player faction that holds it, or -1. ForOre: the faction that comes for the ore.
    /// Barred: a locked gate at the mouth, which turns animals away.
    public readonly record struct Wave(Vector2? FromOutside, int Owner, bool Barred = false, string? ForOre = null);

    static readonly ConditionalWeakTable<PopulationData, ConcurrentDictionary<(string Model, int Faction), (string Name, bool Animal)>> NameCache = new();

    /// What to call a group: the faction, or the name of the animal.
    public static (string Name, bool Animal) Name(PopulationData data, string model, int faction)
    {
        var cache = NameCache.GetOrCreateValue(data);
        return cache.GetOrAdd((model, faction), key =>
        {
            string owner = data.Db.Find(data.FactionId(key.Faction) ?? "")?.Name ?? "Somebody";
            if (data.Db.Find(key.Model) is not { } crew) return (owner, false);
            var template = SquadTemplate.From(crew);
            if (HasMembers(template)) return (owner, false);
            string? animal = template.Animals.Concat(template.Animals2)
                .Select(a => data.Db.Find(a.Id)?.Name).FirstOrDefault(n => !string.IsNullOrEmpty(n));
            if (animal is not null && !animal.EndsWith('s')) animal += "s";
            return (animal ?? owner, animal is not null);
        });
    }

    static bool HasMembers(SquadTemplate template) => template.Leader is not null || template.Squad.Count > 0
        || template.Squad2.Count > 0 || template.ChooseFrom.Count > 0 && Math.Max(template.NumRandomChars, template.NumRandomCharsMax) > 0;

    public static string FactionOf(PopulationData data, string name) => data.Factions.FirstOrDefault(f => f.Name == name)?.Id ?? "";

    /// The factions that know of the ore and would come for it now, with a squad of each: not those already in there, still on the road, or friends of the owner.
    public static Dictionary<string, string> Coveting(World world, PopulationData data, Cave cave, int owner)
    {
        if (world.SystemOf<Ore>()?.Coveting(cave.Id) is not { Count: > 0 } all) return [];
        var residents = cave.Groups.Select(g => world.Platoons.Find(g.Platoon)?.Faction ?? -1).ToArray();
        return all.Where(f => f.Value.From <= world.GameHours && data.FactionIndex(f.Key) is >= 0 and var i && !residents.Contains(i) && (owner < 0 || !data.Relations.IsTacticalAlly(i, owner)) && !LedByUnique(data, f.Value.Squad)).ToDictionary(f => f.Key, f => f.Value.Squad);
    }

    /// A squad with a leader there is only one of, like the named outlaws of other mods: in a cave, he would be missing from his own band.
    internal static bool LedByUnique(PopulationData data, string squad) => data.Db.Find(squad) is { } record
        && record.GetReferences("leader").Any(l => Meitou.Simulation.Factions.UniqueCharacters.IsUnique(data.Db.Find(l.TargetStringId)));

    /// The place where a faction heard of the ore.
    public static Vector2? CameFrom(World world, PopulationData data, Cave cave, string faction) =>
        world.SystemOf<Ore>()?.Coveting(cave.Id).TryGetValue(faction, out var told) == true && data.Sites.FirstOrDefault(s => s.InstanceId == told.Place) is { } site
            ? new(site.Position.X, site.Position.Z) : null;

    /// Bandits don't say thanks for a cleared cave.
    public static bool PrefersTown(string faction) => Towns.Contains(faction);

    /// false while the cave floor can't be walked on yet. Those who walk in from outside don't need it: a bed in the middle of a room must not keep them away.
    public static bool Settle(World world, Cave cave, string mod, Wave? wave = null)
    {
        var rooms = cave.Rooms;
        if (wave is not { FromOutside: not null } && !Array.TrueForAll(rooms, s => world.Walkability.IsWalkable(s.X, s.Z, s.Y))) return false;
        if (world.SystemOf<PopulationSystem>() is not { } population || world.SystemOf<ConstructionSystem>() is not { } digs) return !cave.IsTown;

        var data = population.Data;
        var r = new Random(unchecked(cave.Seed + (wave is null ? 0 : 104729 * (cave.Waves + 1))));
        var radii = cave.Radii;
        int deep = Enumerable.Range(0, rooms.Length).MaxBy(i => Vector2.DistanceSquared(Planned(rooms[i]), cave.Mouth));
        int largest = Enumerable.Range(0, rooms.Length).MaxBy(i => radii[i]);
        var (beasts, people, camp) = OfRegion(data, cave.Mouth, world);
        if (wave is { } incoming)
        {
            Arrive(incoming);
            return true;
        }
        if (cave.Kind == CaveKind.Town) return SettleTown();

        cave.Furnished = cave.Kind is not (CaveKind.Den or CaveKind.Empty);
        switch (cave.Kind)
        {
            case CaveKind.Den when CaveGuests.HasGuest(cave):
                break;

            case CaveKind.Den:
                var animal = Pick(beasts, t => t.Weight, new(RobotSpiders, AncientMachines));
                MoveIn(animal, deep, r.Next(3, 7), AttackAll, false);
                if (rooms.Length > 2) MoveIn(animal, 1 + r.Next(rooms.Length - 1), r.Next(1, 4), AttackAll, true);
                break;

            case CaveKind.Hideout:
            {
                var crew = PickKind(large: false, new(DustBandits, DustFaction));
                MoveIn(crew, largest, r.Next(4, 8), BehaviorOf(crew), false);
                MoveIn(crew, largest, 2, BehaviorOf(crew), true);
                SetUpCamp(crew.Faction, largest, r.Next(2, 4), false);
                break;
            }

            case CaveKind.Base:
            {
                var crew = PickKind(large: true, new(DustBandits, DustFaction));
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

        cave.LootWave = 0;
        return true;

        bool SettleTown()
        {
            if (!cave.Chambered && cave.TownHall is null) return SettleOldTown();
            if ((cave.Town ??= TownPlan.Fit(cave)) is not { } town) return false;
            int owner = data.FactionIndex(town.Identity?.Faction ?? TownFaction);
            if (owner < 0 || data.IsPlayerFaction(world, owner)) return false;
            if (cave.Furniture.Count == 0)
            {
                foreach (var lot in town.Lots)
                {
                    if (digs.Data(lot.Record) is { } plan) BuildSite(plan, new(lot.Record, lot.Position, lot.Rotation));
                    else cave.Furniture.Add(""); // Keep the remaining buildings at their saved lot indices.
                }
                return false;
            }

            var shop = town.Lots[0];
            if (cave.IndoorTown)
            {
                if (Halls.TownAssets is { IsCompletedSuccessfully: true })
                    TownFurnishing.Place(world, cave, town, digs, owner);
            }
            else if (cave.Chambered)
            {
                foreach (var lamp in town.Lamps) Build(Torch, lamp);
                foreach (var room in town.Chambers.Skip(3))
                {
                    var center = TownPlan.Street(room);
                    var bank = town.Side * ((cave.Seed & 1) == 0 ? 1 : -1);
                    float yaw = MathF.Atan2(bank.X, bank.Y);
                    switch ((int)(room.WidthA - TownPlan.ChamberWidth))
                    {
                        case 3:
                            Build(Campfire, center + bank * 48);
                            Build(Bed, center + bank * 55 - town.Axis * 29, yaw);
                            Build(Bed, center + bank * 55 + town.Axis * 29, yaw);
                            break;
                        case 4:
                            Build(Table, center + bank * 47, yaw);
                            Build(Barrels, center + bank * 54 + town.Axis * 30, yaw);
                            break;
                        case 5:
                            Build(Boxes, center + bank * 48, yaw);
                            Build(Barrels, center + bank * 55 - town.Axis * 27, yaw);
                            break;
                        case 6:
                            Build(Table, center + bank * 47, yaw);
                            Build(Boxes, center + bank * 54 - town.Axis * 31, yaw);
                            Build(Torch, center + bank * 56 + town.Axis * 32);
                            break;
                    }
                }
            }
            else
            {
                var post = cave.Mouth + cave.Forward * (cave.Setback + 42);
                var side = new Vector2(-cave.Forward.Y, cave.Forward.X);
                Build(Torch, post - cave.Forward * 22 + side * 22);
                Build(Torch, post - cave.Forward * 22 - side * 22);

                var market = shop.Front - town.Axis * 74 + shop.Facing * 32;
                Build(Table, market, MathF.Atan2(town.Side.X, town.Side.Y));
                Build(Barrels, market - town.Axis * 28, MathF.Atan2(town.Side.X, town.Side.Y));
                Build(Table, market + shop.Facing * 9 - town.Axis * 56, MathF.Atan2(town.Side.X, town.Side.Y));
                foreach (var lot in town.Lots)
                    Build(LargeTorch, lot.Front + lot.Facing * 11 + town.Axis * 26);
                for (int i = -4; i <= 4; i++)
                    Build(LargeTorch, town.At(i * 105, (i % 2 == 0 ? 1 : -1) * 45));
                for (float along = Vector2.Dot(post - town.Center, town.Axis) + 90; along < -470; along += 105)
                    Build(LargeTorch, town.At(along, 21));
            }
            cave.Furnished = true;
            return true;

            void Build(string piece, Vector2 spot, float spin = 0)
            {
                float margin = cave.Chambered && piece == Torch ? 12 : 18;
                if (cave.Clearance(spot.X, spot.Y) < margin || digs.Data(piece) is not { } plan) return;
                if (cave.Chambered && TownPlan.InWay(cave, spot, piece == Torch ? 8 : 15)) return;
                var at = new Vector3(spot.X, cave.FloorAt(spot.X, spot.Y), spot.Y);
                BuildSite(plan, new(piece, at, Quaternion.CreateFromAxisAngle(Vector3.UnitY, spin)));
            }

            void BuildSite(BuildingBuildData plan, PlannedBuilding place)
            {
                var site = Sites.Add(digs, world, place, plan, owner);
                cave.Furniture.Add(site.Id);
            }
        }

        bool SettleOldTown()
        {
            if (data.FactionIndex(TownFaction) < 0) return false;
            var hall = Planned(rooms[largest]);
            var side = new Vector2(-cave.Forward.Y, cave.Forward.X);
            if (r.Next(2) == 0) side = -side;
            var counter = hall + side * 58;
            if (!MoveIn(new(TownShop, TownFaction), largest, 1, TownIdle, false, counter + side * 30, 4)
                && !MoveIn(new(TownShop, TownFaction), largest, 1, TownIdle, false)) return false;
            var post = cave.Mouth + cave.Forward * (cave.Setback + 42) + side * 18;
            int guards = r.Next(2, 4);
            if (!MoveIn(new(TownGuards, TownFaction), 0, guards, AttackEnemies, false, post, 8))
                MoveIn(new(TownGuards, TownFaction), 0, guards, AttackEnemies, false);
            MoveIn(new(TownRecruits, TownFaction), largest, 2, TownIdle, false, hall - side * 60, 10);
            bool furnish = !cave.Furnished;
            var lamps = post - cave.Forward * 28;
            Build(Counter, counter, MathF.Atan2(side.X, side.Y));
            Build(Torch, lamps, 0);
            Build(Torch, lamps - side * 36, 0);
            for (int i = 0; i < rooms.Length; i++)
            {
                var center = Planned(rooms[i]);
                float radius = radii[i], a = r.NextSingle() * MathF.Tau;
                if (i > 0 && i != largest) MoveIn(new(TownFolk, TownFaction), i, 3, TownIdle, false);
                int lights = i == largest ? 8 : 6;
                for (int j = 0; j < lights; j++)
                    Build(j % 2 == 0 ? Campfire : LargeTorch, center + Toward(a + j * MathF.Tau / lights) * radius * 0.74f, a);
                if (i == largest)
                {
                    Build(Table, hall - side * 42 + cave.Forward * 32, a);
                    Build(Barrels, counter + cave.Forward * 34, a);
                    continue;
                }
                Build(Table, center + Toward(a + 0.6f) * radius * 0.5f, a);
                Build(Barrels, center + Toward(a + 2.6f) * radius * 0.68f, a);
                if (i == 0) continue;
                Build(LargeTent, center + Toward(a + 4.6f) * radius * 0.52f, a);
                Build(Bed, center + Toward(a + 3.6f) * radius * 0.52f, a);
                Build(Bed, center + Toward(a + 5.6f) * radius * 0.52f, a);
            }
            cave.Furnished = true;
            return true;

            void Build(string piece, Vector2 spot, float spin)
            {
                if (furnish) Assemble(piece, TownFaction, spot, spin, 16);
            }
        }

        // Ancient robots don't come back; otherwise the size of the cave favors whoever fits it, and always people or animals of this region.
        void Arrive(Wave incoming)
        {
            beasts.RemoveAll(f => f.Faction == AncientMachines);
            if (incoming.Owner >= 0)
                people.RemoveAll(crew => data.Relations.IsTacticalAlly(data.FactionIndex(crew.Faction), incoming.Owner));
            // A rival, not reinforcements: whoever contests it is always someone else.
            bool contested = cave.Groups.Count > 0;
            if (contested)
            {
                var residents = cave.Groups.Select(g => world.Platoons.FindByTag(mod, g.Tag)).OfType<Meitou.Simulation.Factions.Platoon>().ToArray();
                beasts.RemoveAll(t => residents.Any(p => p.TemplateId == t.Model));
                people.RemoveAll(t => residents.Any(p => p.Faction == data.FactionIndex(t.Faction)));
            }
            // Whoever knows of the ore comes for it before anyone else.
            if (Coveting(world, data, cave, incoming.Owner) is { Count: > 0 } coveting)
            {
                if (incoming.ForOre is { } chosen && coveting.TryGetValue(chosen, out var squad)) coveting = new() { [chosen] = squad };
                people.RemoveAll(t => !coveting.ContainsKey(t.Faction));
                people.AddRange(coveting.Where(f => !people.Exists(t => t.Faction == f.Key)).Select(f => new Crew(f.Value, f.Key)));
                beasts.Clear();
            }
            var (animal, majors) = cave.Kind switch { CaveKind.Den => (60, 8), CaveKind.Empty or CaveKind.Town => (50, 10), CaveKind.Hideout => (30, 15), CaveKind.Ruin => (35, 25), _ => (20, 50) };
            int random = r.Next(100);
            Crew none = default;
            if (incoming.Barred && random < animal) return;
            var crew = random < animal && beasts.Count > 0 ? Pick(beasts, t => t.Weight, none) : PickKind(random >= 100 - majors, none);
            if (crew.Model is null)
            {
                if (beasts.Count == 0 || incoming.Barred) return;
                crew = Pick(beasts, t => t.Weight, none);
            }
            bool beast = beasts.Contains(crew), large = cave.Kind == CaveKind.Base;
            string style = beast || contested || incoming.Owner >= 0 ? AttackAll : BehaviorOf(crew);
            int before = cave.Groups.Count;
            MoveIn(crew, largest, large ? 8 : beast ? r.Next(3, 7) : r.Next(4, 8), style, false);
            MoveIn(crew, largest, r.Next(2, 4), style, true);
            if (large && !beast)
                for (int i = 0; i < rooms.Length; i++)
                    if (i != largest) MoveIn(crew, i, r.Next(2, 5), style, i % 2 == 0);
            if (cave.Groups.Count == before) return;
            if (incoming.FromOutside is not null) // with the player around, nothing appears out of nowhere
            {
                if (!beast && incoming.Owner < 0) cave.Bringing = cave.Waves + 1;
                return;
            }
            cave.Bringing = null;
            if (!beast && !cave.Furnished)
            {
                SetUpCamp(crew.Faction, largest, r.Next(2, 4), false);
                cave.Furnished = true;
            }
            cave.LootWave = cave.Waves + 1;
            if (!beast) world.SystemOf<Chests>()?.Restock(world, cave);
        }

        // Bandits and hostile factions attack whoever comes in; the others only enemies.
        string BehaviorOf(Crew crew) => IsBandit(data, crew.Faction) ? AttackAll : AttackEnemies;

        Crew PickKind(bool large, Crew fallback) =>
            Pick(people, t => t.Weight * ((large ? Major : Bandits).Contains(t.Faction)
                || (large ? RoleOf(data, t.Faction) == FundamentalType.Military : IsBandit(data, t.Faction)) ? 3 : 1), fallback);

        Crew Pick(List<Crew> candidates, Func<Crew, int> weight, Crew fallback)
        {
            int draw = r.Next(candidates.Sum(weight));
            foreach (var crew in candidates)
                if ((draw -= weight(crew)) < 0) return crew;
            return fallback;
        }

        bool MoveIn(Crew crew, int room, int count, string behavior, bool patrols, Vector2? at = null, float? radius = null)
        {
            // Some of the game's groups come out of the draw empty; then another one of the same faction goes in.
            int id = -1;
            var alternatives = beasts.Concat(people)
                .Where(t => t.Faction == crew.Faction && beasts.Contains(t) == beasts.Contains(crew)).OrderBy(_ => r.Next());
            foreach (var t in alternatives.Prepend(crew))
            {
                id = population.SpawnPlatoon(world, data.FactionIndex(t.Faction), t.Model, 0, at ?? wave?.FromOutside ?? Planned(rooms[room]), 0,
                    radius ?? (wave?.FromOutside is null ? radii[room] * 0.6f : 120), maxMembers: count);
                if (id < 0) continue;
                crew = t;
                break;
            }
            if (id >= 0)
            {
                // Held by the mod, so the game does not send it wandering between towns off screen; the tag finds it again after loading.
                string prefix = cave.Kind == CaveKind.Town ? TownTag : "/";
                string tag = $"{cave.Id}{prefix}{(wave is null ? "" : $"{cave.Waves + 1}.")}{cave.Groups.Count}";
                if (cave.Groups.Count == 0) (cave.Who, cave.Animal) = Name(data, crew.Model, data.FactionIndex(crew.Faction));
                PopulationSystem.HoldPlatoon(world, id, mod, true);
                world.Platoons.Find(id)!.ModTags[mod] = tag;
                cave.Groups.Add(new(tag, behavior, patrols) { Platoon = id });
            }
            return id >= 0;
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
            if (cave.Kind == CaveKind.Hideout && wave is null && CaveGuests.HasGuest(cave)) rest.Add(Cage);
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
            var site = Sites.Add(digs, world, new PlannedBuilding(piece, place, Quaternion.CreateFromAxisAngle(Vector3.UnitY, spin)), plan, data.FactionIndex(faction));
            cave.Furniture.Add(site.Id);
        }
    }

    /// Stock a cave when it is visited, with room left in the world's loose-item limit for ordinary drops.
    public static void LeaveLoot(World world, Cave cave, PopulationData data, string mod)
    {
        if (cave.LootWave is not { } wave) return;
        var ground = world.GroundItems;
        if (ground.All.Any(i => i.Item.TagOf(mod) == cave.Id && cave.InPlan(i.Position.X, i.Position.Z))) return;
        int free = ground.Limit - ground.All.Count(i => i.Item.Saved is null && i.Slot is null && i.Camp is null);
        int budget = Math.Min(12, free - Math.Max(1, ground.Limit / 8));
        if (budget < 1) return;
        cave.LootWave = null;
        var r = new Random(unchecked(cave.Seed * 17 + 104729 * wave));
        var rooms = cave.Rooms;
        var radii = cave.Radii;
        int largest = Enumerable.Range(0, rooms.Length).MaxBy(i => radii[i]);
        bool rich = cave.Kind is CaveKind.Ruin or CaveKind.Base;
        if (wave == 0 || r.Next(rich ? 2 : 5) == 0)
            DropItems(Rare[r.Next(Rare.Length)], 1, Ore.AmountIn(cave) > 0 ? cave.BeforeDeadEnd : cave.DeadEnd, 6);
        for (int i = 0; i < rooms.Length && budget > 0; i++)
        {
            if (wave > 0 && r.Next(3) == 0) continue;
            for (int n = wave > 0 ? 1 : r.Next(1, cave.Kind is CaveKind.Hideout or CaveKind.Base ? 6 : 3); n > 0 && budget > 0; n--)
            {
                var (item, limit) = Common[r.Next(Common.Length)];
                DropItems(item, r.Next(1, limit + 1), rooms[i], radii[i] * 0.5f);
            }
        }
        if (wave == 0 && rich)
            for (int n = 0; n < 3 && budget > 0; n++)
                DropItems(Rare[r.Next(Rare.Length)], 1, rooms[largest], radii[largest] * 0.6f);

        void DropItems(string item, int count, Vector3 spot, float radius)
        {
            if (data.Items.Create(item, count) is not { } stack) return;
            stack.SetTag(mod, cave.Id);
            if (item == Pickaxe.Item) stack.Charges = stack.MaxCharges * (0.2f + 0.5f * r.NextSingle()); // abandoned, already used
            var p = Planned(spot) + Toward(r.NextSingle() * MathF.Tau) * r.NextSingle() * radius;
            ground.Place(stack, new(p.X, cave.FloorAt(p.X, p.Y), p.Y), r.NextSingle() * MathF.Tau, null, -1);
            budget--;
        }
    }

    static readonly HashSet<string> CaveFurniture =
    [
        Campfire, Bed, Chest, Torch, LargeTorch, Cage, Boxes, Throne, Barrels, LargeTent,
        AncientHouse, Machine, RobotBed, Refinery, AncientCrate, .. Tents,
    ];

    internal static BuildSite[] FurnitureIn(World world, Cave cave)
    {
        var exact = cave.Furniture.ToHashSet(StringComparer.Ordinal);
        var legacy = CaveFurniture;
        if (cave.LegacyFurniture && world.SystemOf<PopulationSystem>() is { Data: var data })
            legacy = [.. CaveFurniture, .. OfRegion(data, cave.Mouth).Camp.Values.SelectMany(items => items)];
        return [.. world.Buildings.All.Where(site =>
        {
            if (!site.TownBuilt || world.Players.Of(site.Owner) is not null) return false;
            if (exact.Contains(site.Id)) return true;
            var p = site.Position;
            return cave.LegacyFurniture && site.LevelPlacement is null && site.Parent is null && legacy.Contains(site.Record)
                && cave.InPlan(p.X, p.Z) && MathF.Abs(p.Y - cave.FloorAt(p.X, p.Z)) < 1;
        })];
    }

    /// What kind of faction this is in the game's data.
    static FundamentalType RoleOf(PopulationData data, string faction) =>
        (FundamentalType)(data.Db.Find(faction)?.GetInt("fundamental type") ?? 0);

    static bool IsBandit(PopulationData data, string faction) => RoleOf(data, faction) == FundamentalType.Bandit || Bandits.Contains(faction);

    internal static void TownCounters(World world, Cave cave, TownPlan town, int owner)
    {
        if (world.SystemOf<ConstructionSystem>() is not { } construction || construction.Data(Counter) is not { } data) return;
        var existing = FurnitureIn(world, cave).Where(site => site.Record == Counter).Select(site => site.Position).ToArray();
        for (int i = 0; i < 3; i++)
        {
            var point = TownLife.CounterAt(town, i);
            var at = new Vector3(point.X, cave.FloorAt(point.X, point.Y), point.Y);
            if (cave.Clearance(point.X, point.Y) < 18 || existing.Any(p => Vector3.DistanceSquared(p, at) < 30 * 30)) continue;
            var facing = town.Lots[i].Facing;
            var rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.Atan2(facing.X, facing.Y));
            var site = Sites.Add(construction, world, new(Counter, at, rotation), data, owner);
            cave.Furniture.Add(site.Id);
        }
    }

    internal static (int Faction, string Model)[] TownRaiders(World world, PopulationData data, Cave cave, int owner)
    {
        var (_, people, _) = OfRegion(data, cave.Mouth, world);
        return [.. people.Where(crew => IsBandit(data, crew.Faction))
            .Select(crew => (Faction: data.FactionIndex(crew.Faction), crew.Model))
            .Where(crew => !data.Relations.IsTacticalAlly(crew.Faction, owner))
            .Distinct().OrderBy(crew => crew.Faction).ThenBy(crew => crew.Model, StringComparer.Ordinal)];
    }

    internal static (TownCrew[] Raiders, TownCrew[] Animals) TownWildlife(PopulationData data, Vector2 point)
    {
        var (beasts, people, _) = OfRegion(data, point);
        return (Crews(people.Where(c => IsBandit(data, c.Faction) ||
            data.Db.Find(c.Model) is { } model && SquadTemplate.From(model).AiPackages.Any(p =>
                data.Ai.Package(p.Id) is { } a && PackageClasses.Of(a.Signal) is PackageClass.PassingAssault or PackageClass.CannibalsAtHome))),
            Crews(beasts));

        static TownCrew[] Crews(IEnumerable<Crew> crews) => [.. crews.OrderByDescending(c => c.Weight)
            .ThenBy(c => c.Faction, StringComparer.Ordinal).ThenBy(c => c.Model, StringComparer.Ordinal)
            .Select(c => new TownCrew(c.Faction, c.Model)).Distinct().Take(64)];
    }

    /// The animals, the armed groups and the camp furniture of the region, taken from the game's data.
    static (List<Crew> Beasts, List<Crew> People, Dictionary<string, string[]> Camp) OfRegion(PopulationData data, Vector2 spot, World? world = null)
    {
        List<Crew> beasts = [], people = [];
        var furniture = new Dictionary<string, string[]>();
        if (data.BiomeGroupAt(spot) is not { } id || data.Db.Find(id) is not { } region) return (beasts, people, furniture);

        int[] players = world is null ? [] : data.PlayerFactionsOf(world);
        foreach (var nest in region.GetReferences("nests"))
        {
            if (data.Db.Find(nest.TargetStringId) is not { } place) continue;
            string? owner = place.GetReferences("faction").Select(f => f.TargetStringId).LastOrDefault();
            if (owner is not null && place.GetReferences("debris building") is { Count: > 0 } m) furniture[owner] = [.. m.Select(x => x.TargetStringId)];
            foreach (var resident in place.GetReferences("roaming squads")) Look(resident.TargetStringId, owner);
        }
        foreach (var wanderer in region.GetReferences("homeless spawns")) Look(wanderer.TargetStringId, null);
        // Grazing animals only where nothing hunts.
        if (beasts.Exists(b => b.Weight > 1)) beasts.RemoveAll(b => b.Weight == 1);
        return (beasts, people, furniture);

        void Look(string model, string? owner)
        {
            if (data.Db.Find(model) is not { Type: FcsRecordType.SquadTemplate } crew) return;
            string name = crew.BaseName.ToLowerInvariant();
            bool original = Meitou.Data.LoadOrder.BaseFiles.Contains(crew.DefinedBy);
            string faction = crew.GetReferences("faction").Select(f => f.TargetStringId).LastOrDefault() ?? owner ?? Savages;
            int index = data.FactionIndex(faction);
            if (index < 0 || faction == FactionData.PlayerId || world is not null && data.IsPlayerFaction(world, index)) return;
            if (LedByUnique(data, model)) return;
            var template = SquadTemplate.From(crew);
            var role = RoleOf(data, faction);
            if (template.IsTrader || template.Vendors.Count > 0 || role == FundamentalType.Trader || PassingSquads.Contains(model)
                || template.AiPackages.Any(p => data.Ai.Package(p.Id) is { } a && PackageClasses.Of(a.Signal) == PackageClass.WanderingTrader)) return;

            bool hostile = players.Any(player => data.Relations.IsHostile(index, player));
            if (!HasMembers(template))
            {
                if (original && Array.Exists(TooBig, name.Contains)) return;
                bool any = false, predator = false;
                foreach (var link in template.Animals.Concat(template.Animals2))
                {
                    if (data.Db.Find(link.Id) is not { Type: FcsRecordType.AnimalCharacter } animal
                        || CharacterAppearance.AnimalRaceId(animal) is not { } race
                        || data.Db.Find(race) is not { Type: FcsRecordType.Race }) continue;
                    if (OpenGroundRaces.Contains(race)) return;
                    any = true;
                    predator |= !GrazingRaces.Contains(race) && (hostile || animal.GetReferences("weapon").Count > 0);
                }
                if (any) beasts.Add(new(model, faction, predator ? 3 : 1));
            }
            else if (faction != AncientMachines && (!original || !Array.Exists(NotInCaves, name.Contains))
                && (hostile || IsBandit(data, faction) || Major.Contains(faction)
                    || role is FundamentalType.Military or FundamentalType.Slaver or FundamentalType.Adventurer))
                people.Add(new(model, faction, hostile ? 3 : 1));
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
    public static CaveKind FitToRegion(World world, PopulationData data, Vector2 spot, CaveKind kind)
    {
        if (kind == CaveKind.Town)
        {
            int faction = data.FactionIndex(TownFaction);
            if (faction >= 0 && !data.IsPlayerFaction(world, faction)
                && data.Ai.Package(TownIdle) is not null
                && data.Db.Find(TownShop) is { Type: FcsRecordType.SquadTemplate } shop && SquadTemplate.From(shop).HasShop
                && data.Db.Find(TownGuards) is { Type: FcsRecordType.SquadTemplate }
                && data.Db.Find(TownFolk) is { Type: FcsRecordType.SquadTemplate }) return kind;
            kind = CaveKind.Base;
        }
        var (beasts, people, _) = OfRegion(data, spot, world);
        return kind switch
        {
            CaveKind.Base when people.Count == 0 => CaveKind.Ruin,
            CaveKind.Hideout when people.Count == 0 => beasts.Count > 0 ? CaveKind.Den : CaveKind.Empty,
            CaveKind.Den when beasts.Count == 0 => people.Count > 0 ? CaveKind.Hideout : CaveKind.Empty,
            _ => kind,
        };
    }

    static Vector2 Planned(Vector3 p) => new(p.X, p.Z);
    static Vector2 Toward(float a) => new(MathF.Cos(a), MathF.Sin(a));
}
