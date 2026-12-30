using System.Numerics;
using Meitou.Data.Gameplay;
using Meitou.Game.Ui;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Population;

namespace Excavation;

/// The cave is part of the world: cleared, it stays empty for some days and then people or animals of the region come; occupied, from time to time a rival
/// contests it, with the player around or not. Whoever lives or builds in it gets that visit as an attack, coming from outside.
static class CaveLife
{
    const float Discover = 450; // how close to the mouth someone has to come to find a cave
    const float Nearby = 1500, GiveUpDistance = 3000, TownRange = 25000;
    internal const string TownName = "Underground town";
    internal const string ReleasedTag = "released";

    public static void Update(World world, Cave c, PopulationData data, string mod, float days, Action<int, string> notify, ref SortedDictionary<int, List<Vector3>>? cachedPlayers)
    {
        if (world.Tick % 40 != c.Seed % 40) return;
        if (world.Tick % 400 < 40)
        {
            long stamp = BuildingStamp.Of(world, tickBucket: 400);
            if (c.ClaimRevision != stamp)
            {
                c.ClaimRevision = stamp;
                int before = c.Owner;
                c.Claim(world);
                if (c.LookForGate(world) && (c.Owner >= 0 ? c.Owner : before) is >= 0 and var owner)
                    notify(owner, c.Gated ? "A gate at the mouth: this cave is your base now. Lock it and animals stay out" : "Your cave has no gate left at the mouth");
            }
        }
        var factions = cachedPlayers ??= Players(world);
        var people = factions.Values.SelectMany(p => p).ToList();
        var close = factions.Where(f => f.Value.Exists(p => Distance(p, c.Mouth) < Nearby || Inside(c, p))).Select(f => f.Key).ToArray();
        var within = factions.Where(f => f.Value.Exists(p => Inside(c, p))).Select(f => f.Key).ToArray();
        bool near = close.Length > 0, inside = within.Length > 0;
        if (inside || people.Exists(p => Distance(p, c.Mouth) < Discover))
        {
            Residents.LeaveLoot(world, c, data, mod);
            world.SystemOf<Chests>()?.Fill(world, c, data);
        }
        void Witnesses(string line)
        {
            foreach (int faction in close) notify(faction, line);
        }

        var ore = world.SystemOf<Ore>();
        bool rich = ore?.HasOre(c.Id) == true;
        if (rich)
        {
            foreach (var g in c.Groups)
                if (!ore!.Witnessed(g.Tag) && Platoon(world, g, mod) is { } p && !Residents.Name(data, p.TemplateId, p.Faction).Animal && HasEntered(world, c, p)) ore.Witness(g.Tag);
        }
        // Only those who are there to see it, and know of the ore themselves, hear that somebody runs with the news.
        ore?.Follow(world, c, data, mod, (faction, at) =>
        {
            foreach (var (clan, members) in factions)
                if (ore.IsSeen(c.Id, clan) && members.Exists(p => Distance(p, at) < Nearby))
                    notify(clan, $"{data.Db.Find(data.FactionId(faction) ?? "")?.Name} got away and will tell the others about the {ore.NameIn(c.Id)}");
        });

        if (SettleFight(world, c, data, mod, Witnesses) && rich) WastelandNews.OreWon(world, data, c, ore!.NameIn(c.Id));
        bool beaten = true;
        foreach (var g in c.Groups)
            if (!IsBeaten(world, c, g, mod, inside))
            {
                if (beaten && Platoon(world, g, mod) is { } owner) (c.Who, c.Animal) = Residents.Name(data, owner.TemplateId, owner.Faction);
                beaten = false;
            }

        foreach (var (faction, members) in factions)
        {
            if (within.Contains(faction))
            {
                c.Known[faction] = c.Who;
                ore?.See(c.Id, faction);
            }
            else if (members.Exists(p => Distance(p, c.Mouth) < Discover) && c.Known.TryAdd(faction, "?"))
                notify(faction, "Found a cave. It is marked on the map");
        }

        bool occupied = c.Groups.Count > 0;
        if (c.Bringing is { } wave)
        {
            if (!occupied || c.Owner >= 0) c.Bringing = null;
            else if (!near && !inside && !beaten && !c.Animal && c.Groups.Select(g => Platoon(world, g, mod)).OfType<Platoon>().ToArray() is var them
                && them.Select(p => p.Faction).Distinct().Count() == 1 && them.Any(p => p.State == PlatoonState.Unloaded || HasEntered(world, c, p))) // on paper they stop where they were last seen
            {
                c.Bringing = null;
                c.LootWave ??= wave;
                world.SystemOf<Chests>()?.Restock(world, c);
            }
        }
        ore?.Mine(world, c.Id, occupied && !beaten && !c.Animal);
        if (occupied)
        {
            c.EmptyChecks = beaten ? c.EmptyChecks + 1 : 0;
            foreach (var g in c.Groups) g.Misses = Platoon(world, g, mod) is null ? g.Misses + 1 : 0;
            if (!beaten) c.Groups.RemoveAll(g => g.Misses >= 4);
            if (c.EmptyChecks >= 4)
            {
                int cleared = (inside ? within : close).OrderBy(f => factions[f].Min(p => Distance(p, c.Mouth))).DefaultIfEmpty(-1).First();
                MakeEmpty(world, c, data, mod, cleared, notify);
            }
            if (beaten) return;
        }
        if (c.ClearedAt < 0) c.ClearedAt = world.GameHours;
        if (world.SystemOf<TakenCaves>()?.IsTaken(world, c) == true)
        {
            c.ClearedAt = world.GameHours; // people of another mod are in there: who would move in waits, and counts from when they leave
            return;
        }
        if (days <= 0 || c.Ruled) return; // who comes for a town of a clan is not decided here
        var r = new Random(unchecked(c.Seed * 31 + c.Waves * 7919));
        string[] wanting = rich ? [.. Residents.Coveting(world, data, c, c.Owner).Keys.Order(StringComparer.Ordinal)] : [];
        bool coveted = wanting.Length > 0; // those who know of the ore don't let the cave be: they come in half the time
        if (world.GameHours - c.ClearedAt < days * (occupied ? 72 : 24) * (0.6 + r.NextDouble()) * (coveted ? 0.5 : 1)) return;
        if (occupied)
        {
            var factionsIn = new HashSet<int>();
            foreach (var g in c.Groups)
                if (Platoon(world, g, mod) is { Dead: false } gp) factionsIn.Add(gp.Faction);
            if (factionsIn.Count >= 2)
            {
                if (!inside && !near && c.Owner < 0 && c.Groups.TrueForAll(g => Platoon(world, g, mod) is not { State: not PlatoonState.Unloaded }))
                {
                    var latest = c.Groups.Select(g => Platoon(world, g, mod)).LastOrDefault(p => p is { Dead: false });
                    if (latest is not null)
                    {
                        foreach (var g in c.Groups.ToArray())
                            if (Platoon(world, g, mod) is { } old && old.Faction != latest.Faction)
                            {
                                old.ModTags.Remove(mod);
                                ReleasePlatoon(world, old, mod);
                                c.Groups.Remove(g);
                            }
                    }
                    (c.ClearedAt, c.Waves) = (world.GameHours, c.Waves + 1);
                }
                else c.ClearedAt = world.GameHours;
                return;
            }
        }
        if (occupied && !inside && !near && c.Owner < 0)
        {
            if (r.Next(2) == 0 || !c.Groups.TrueForAll(g => Platoon(world, g, mod) is not { State: not PlatoonState.Unloaded }))
            {
                (c.ClearedAt, c.Waves) = (world.GameHours, c.Waves + 1);
                return;
            }
            foreach (var g in c.Groups)
                if (Platoon(world, g, mod) is { } old)
                {
                    if (ore?.Witnessed(g.Tag) == true && r.Next(2) == 0) Release(world, c, g, old, mod); // out of sight, half the time someone gets away
                    else
                    {
                        old.ModTags.Remove(mod);
                        ReleasePlatoon(world, old, mod);
                    }
                }
            c.Groups.Clear();
            c.Who = "";
            occupied = false;
        }

        bool claimed = c.Owner >= 0;
        if (!claimed && !occupied && !inside && !coveted && r.Next(100) < 35)
        {
            (c.ClearedAt, c.Waves) = (world.GameHours, c.Waves + 1);
            return;
        }
        string? forTheOre = coveted ? wanting[r.Next(wanting.Length)] : null; // chosen here: they come from the side where they heard of it
        Vector2? fromOutside = claimed || near || inside ? PointOutside(world, c.Mouth, c.Forward, people, r, forTheOre is null ? null : Residents.CameFrom(world, data, c, forTheOre)) : null;
        if ((claimed || near || inside) && fromOutside is null || !Residents.Settle(world, c, mod, new(fromOutside, c.Owner, c.Barred(world), forTheOre))) return;
        (c.ClearedAt, c.Waves, c.EmptyChecks) = (world.GameHours, c.Waves + 1, 0);
        if (c.Groups.Count == 0) return;
        bool forOre = rich && Platoon(world, c.Groups[^1], mod) is { } arrived && ore!.Coveting(c.Id).ContainsKey(data.FactionId(arrived.Faction) ?? "");
        if (occupied)
        {
            Witnesses("Fighting over a cave nearby: rivals are coming for it");
            if (claimed && !close.Contains(c.Owner)) notify(c.Owner, "Rivals are coming for your cave");
            return;
        }

        string spot = NearestTown(world, data, c.Mouth) is { } s ? $" near {s.Town.Name}" : "";
        foreach (int faction in within.Append(c.Owner).Append(c.ClearedFaction).Where(f => f >= 0).Distinct())
        {
            if (faction == c.Owner || within.Contains(faction))
                notify(faction, $"{c.Who} are {(c.Animal ? "prowling toward" : forOre ? $"coming for the {ore!.NameIn(c.Id)} in" : "coming to take")} {(faction == c.Owner ? "your" : "this")} cave{spot}");
            else notify(faction, c.Animal ? $"{c.Who} moved into the cave you cleared{spot}" : $"{c.Who} took over the cave you cleared{spot}");
            c.Known[faction] = c.Who;
        }
    }

    internal static SortedDictionary<int, List<Vector3>> Players(World world)
    {
        var people = new SortedDictionary<int, List<Vector3>>();
        for (int s = 0; s < world.Characters.HighWater; s++)
            if (world.Characters.Next[s].Alive && world.Characters.Cold(s) is { IsPlayer: true } cold)
            {
                if (!people.TryGetValue(cold.Faction, out var members)) people[cold.Faction] = members = [];
                members.Add(world.Characters.Next[s].Position);
            }
        return people;
    }

    static float Distance(Vector3 p, Vector2 at) => Vector2.Distance(new(p.X, p.Z), at);
    static bool Inside(Cave c, Vector3 p) => c.Holds(p);

    static Platoon? Platoon(World world, Group g, string mod) => world.Platoons.Find(g.Platoon) ?? world.Platoons.FindByTag(mod, g.Tag);

    /// Nobody in the group defends the cave anymore: dead, jailed, too far away, or all down with the player in there.
    static bool IsBeaten(World world, Cave c, Group g, string mod, bool playerInside)
    {
        if (Platoon(world, g, mod) is not { Dead: false } p) return true;
        if (p.State != PlatoonState.Loaded || world.Squads.Find(p.SquadId) is not { Members.Count: > 0 } squad) return false;
        foreach (var id in squad.Members)
        {
            if (!world.Characters.TryResolveNext(id, out int s) || !world.Characters.Next[s].Alive || world.Characters.Cold(s) is not { } cold) continue;
            if (cold.Medical is { Dead: true } || cold.InSomething != HeldState.None || !cold.CarriedBy.IsNone || playerInside && cold.Medical is { Incapacitated: true }) continue;
            var at = world.Characters.Next[s].Position;
            if (Vector2.Distance(new(at.X, at.Z), c.Mouth) < GiveUpDistance) return false;
        }
        return true;
    }

    /// Someone of the group has stood in the cave; a group that is only on paper is where the game keeps it.
    static bool HasEntered(World world, Cave c, Platoon p) => p.State == PlatoonState.Unloaded ? c.InPlan(p.Position.X, p.Position.Y)
        : world.Squads.Find(p.SquadId)?.Members.Any(id => world.Characters.TryResolveNext(id, out int s) && world.Characters.Next[s].Alive && Inside(c, world.Characters.Next[s].Position)) == true;

    /// Unholds a mod-spawned platoon and despawns it once unloaded so KeepRoamers does not leak it permanently. Vanilla borrowers and ore messengers are only returned.
    internal static void ReleasePlatoon(World world, Platoon p, string mod)
    {
        PopulationSystem.HoldPlatoon(world, p.Id, mod, false);
        if (!p.ModSpawned)
        {
            p.ModTags.Remove(mod);
            if (!p.Held) p.ModGoal = null;
            return;
        }
        if (p.ModTags.ContainsKey(mod)) return; // an ore messenger on its way: Ore.Follow finds it by that tag
        if (p.Held || p.HoldOwner is not null || p.Campaign is not null) return; // held by another owner or on campaign
        if (p.State == PlatoonState.Unloaded && !p.Pinned && !p.Captive && world.SystemOf<PopulationSystem>() is { } pop && pop.DespawnPlatoon(world, p.Id)) return;
        p.ModTags[mod] = ReleasedTag;
    }

    /// The losers leave when they wake up, with the behavior the group had in the world.
    static void Release(World world, Cave c, Group g, Platoon p, string mod)
    {
        p.ModTags.Remove(mod);
        world.SystemOf<Ore>()?.Leave(c, g, p, mod);
        if (p is { SquadId: >= 0, Package: { } package }) world.Defer(new SetSquadPackages(p.SquadId, [new SquadPackage(0, package)]) { Tick = world.Tick + 1 });
        ReleasePlatoon(world, p, mod);
    }

    /// Two owners: the faction with nobody standing while the other still has someone loses.
    static bool SettleFight(World world, Cave c, PopulationData data, string mod, Action<string> notify)
    {
        if (c.Groups.Count < 2) return false;
        var sides = c.Groups.Select(g => (Group: g, Platoon: Platoon(world, g, mod))).Where(x => x.Platoon is not null).GroupBy(x => x.Platoon!.Faction).ToList();
        if (sides.Count < 2 || !c.Groups.TrueForAll(g => Platoon(world, g, mod) is null or { State: PlatoonState.Loaded })) return false;
        var fallen = sides.Where(l => l.All(x => IsStanding(world, x.Platoon!) == 0)).ToList();
        if (fallen.Count == 0 || fallen.Count == sides.Count) return false;
        var owner = sides.First(l => !fallen.Contains(l)).First().Platoon!;
        foreach (var side in fallen)
        {
            notify($"{Residents.Name(data, owner.TemplateId, owner.Faction).Name} beat {Residents.Name(data, side.First().Platoon!.TemplateId, side.Key).Name} and hold the cave");
            foreach (var (g, p) in side)
            {
                Release(world, c, g, p!, mod);
                c.Groups.Remove(g);
            }
        }
        return true;
    }

    public static int IsStanding(World world, Platoon p) => world.Squads.Find(p.SquadId)?.Members.Count(id =>
        world.Characters.TryResolveNext(id, out int s) && world.Characters.Next[s].Alive && world.Characters.Cold(s) is { Medical: not { Incapacitated: true }, InSomething: HeldState.None }) ?? 0;

    internal static void MakeEmpty(World world, Cave c, PopulationData data, string mod, int faction, Action<int, string> notify)
    {
        int previous = -1;
        foreach (var g in c.Groups)
            if (Platoon(world, g, mod) is { } p)
            {
                previous = p.Faction;
                Release(world, c, g, p, mod);
            }
        bool wasTown = c.IsTown;
        string who = c.Who;
        bool animal = c.Animal;
        c.Groups.Clear();
        (c.Who, c.Animal, c.ClearedAt, c.EmptyChecks, c.ClearedFaction) = ("", false, world.GameHours, 0, faction);
        if (wasTown)
        {
            DigWork.RemoveFurniture(world, Residents.FurnitureIn(world, c));
            c.Furniture.Clear();
            c.Furnished = false;
        }
        if (faction < 0) return;
        c.Known[faction] = "";
        if (wasTown)
        {
            notify(faction, "Underground town deserted");
            return;
        }
        notify(faction, c.Owner == faction ? $"Your cave is safe again: {who} beaten" : $"Cave cleared: {who} beaten");

        if (c.Owner != faction)
        {
            if (world.SystemOf<Ore>() is { } ore && ore.HasOre(c.Id)) WastelandNews.OreWon(world, data, c, ore.NameIn(c.Id));
            else WastelandNews.CaveCleared(world, data, c);
        }

        // One cave less to rob caravans: the closest town hears about it.
        if (NearestTown(world, data, c.Mouth) is not { } town) return;
        int holder = data.FactionOfSite(town.Index);
        if (previous < 0) previous = data.FactionIndex(Residents.FactionOf(data, who));
        var relations = data.Relations;
        if (holder == previous || previous >= 0 && !animal && relations.Get(holder, previous) > 0) return;
        float amount = animal ? 2 : c.Kind == CaveKind.Base ? 8 : 4;
        if (relations.Get(holder, faction) >= 50) return;
        PlayerRelations.Add(world, relations, holder, faction, amount, new(RelationCauseType.Deed), "a cave cleared");
        notify(faction, $"{town.Town.Name} is safer now: {data.Db.Find(data.FactionId(holder) ?? "")?.Name} relations +{amount:0}");
    }

    /// The closest inhabited town.
    internal static TownSite? NearestTown(World world, PopulationData data, Vector2 from)
    {
        (TownSite? Site, float Far) best = (null, TownRange);
        foreach (var s in data.Sites)
        {
            int holder = data.FactionOfSite(s.Index);
            if (holder < 0 || data.IsPlayerFaction(world, holder) || s.Town.Type is not (TownType.Town or TownType.Village) || s.Town.Name.Length == 0) continue;
            float far = Vector2.Distance(new(s.Position.X, s.Position.Z), from);
            if (far >= TownRange) continue;
            if (Residents.PrefersTown(data.FactionId(holder) ?? "")) far *= 0.9f;
            if (far < best.Far) best = (s, far);
        }
        return best.Site;
    }

    /// A walkable point outside, out of the player's sight, on the side where they come from if that is known.
    internal static Vector2? PointOutside(World world, Vector2 mouth, Vector2 forward, List<Vector3> people, Random r, Vector2? from = null)
    {
        float toward = 0;
        if (from is { } place && Vector2.DistanceSquared(place, mouth) > 1)
        {
            // The way out of the mouth is the middle; places behind the mountain are reached around it.
            var way = Vector2.Normalize(place - mouth);
            float best = float.MinValue;
            for (float turn = -1; turn <= 1; turn += 0.25f)
                if (Vector2.Dot(Cave.Outward(forward, turn), way) is var dot && dot > best) (best, toward) = (dot, turn);
        }
        for (int i = 0; i < 24; i++)
        {
            // In front of the mouth, opening to the sides when there is no ground.
            float side = toward * (1 - i / 24f) + (r.NextSingle() - 0.5f) * MathF.PI * ((from is null ? 0.5f : 0.15f) + i / 24f);
            var p = mouth + Cave.Outward(forward, side) * (1400 + 900 * r.NextSingle());
            if (world.Walkability.IsWalkable(p.X, p.Y) && !people.Exists(g => Vector2.Distance(new(g.X, g.Z), p) < 700)) return p;
        }
        return null;
    }
}

/// The caves the player has already found, on the game's world map.
sealed class CaveMap : IUiExtension
{
    static readonly Vector4 Red = new(0.95f, 0.45f, 0.35f, 1), Green = new(0.55f, 0.9f, 0.5f, 1), Grey = new(0.75f, 0.75f, 0.7f, 1), Yellow = new(0.95f, 0.85f, 0.45f, 1);

    DigOptions? _options;
    DigLayouts? _layout;
    OreRocks? _rocks;
    int _faction = int.MinValue;
    UiMapMarker[] _markers = [];

    public string Id => "excavation-map";

    public void Register(UiRegistration registration) => registration.AddMapMarkers(m => Markers(m.Snapshot));

    IReadOnlyList<UiMapMarker> Markers(WorldSnapshot snapshot)
    {
        var options = snapshot.Extra<DigOptions>();
        var layout = snapshot.Extra<DigLayouts>();
        if (options is null || layout is null) return [];
        int faction = snapshot.Viewer.Faction;
        var rocks = snapshot.Extra<OreRocks>();
        if (ReferenceEquals(options, _options) && ReferenceEquals(layout, _layout) && ReferenceEquals(rocks, _rocks) && faction == _faction)
            return _markers;
        (_options, _layout, _rocks, _faction) = (options, layout, rocks, faction);
        _markers = BuildMarkers(options, layout, rocks?.Rocks ?? [], faction);
        return _markers;
    }

    static UiMapMarker[] BuildMarkers(DigOptions options, DigLayouts layout, OreRock[] rocks, int faction)
    {
        var list = new List<UiMapMarker>();
        for (int i = 0; i < layout.Caves.Length; i++)
        {
            var c = layout.Caves[i];
            if (i >= options.Survey.Length || options.Survey[i] is not { } survey || survey.Id != c.Id
                || !survey.Known.TryGetValue(faction, out string? known)) continue;
            if (c.Kind == CaveKind.Town && known == (c.Town?.Identity?.Name ?? CaveLife.TownName))
            {
                string name = TownPlaces.NameOf(c.Seed);
                int rooms = layout.Digs.Count(d => d.Finished && DigWork.TownOf(d.Planner) == c.Id);
                string about = name == known ? known : Words.Of($"{name}\n{known}");
                list.Add(new(c.Mouth, "SmallPlace", Green, name, rooms == 0 ? about : $"{about}\n{Words.Of("Rooms dug")}\t{rooms}", 0, 0.8f));
                continue;
            }
            var (group, color, row) = survey.Owner == faction ? ("Outpost", Green, survey.Gated ? "Your base" : "Yours") : known switch
            {
                "" => ("SmallPlace", Grey, "Empty"), "?" => ("SmallPlace", Yellow, "Unexplored"), _ => ("Nest", Red, known),
            };
            // The ore is known only to who has been in there.
            string ore = Array.Find(rocks, o => o.Cave == c.Id) is { } rock && rock.Seen.Contains(faction)
                ? $"\n{(rock.Kind == OreKind.Copper ? "Copper" : "Iron")}\t{(rock.Left > 0 ? rock.Left : "Exhausted")}" : "";
            list.Add(new(c.Mouth, group, color, Words.Of("Cave"), Words.Of($"Cave\nLast seen\t{row}{ore}"), 0, 0.8f));
        }
        return [.. list];
    }
}
