using System.Numerics;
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
    const float Nearby = 1500, GiveUpDistance = 3000, TownRange = 25000;

    public static void Update(World world, Cave c, PopulationData data, string mod, float days, Action<string, bool> notify)
    {
        if (world.Tick % 40 != c.Seed % 40) return;
        var people = Player(world);
        bool inside = people.Exists(p => Inside(c, p)), near = people.Exists(p => Vector2.Distance(new(p.X, p.Z), c.Mouth) < Nearby);
        if (world.Tick % 400 < 40) c.PlayerBuilt = HasBuilt(world, c, data);

        SettleFight(world, c, data, mod, near || inside, notify);
        // In a fight, the cave belongs to whoever is still there.
        bool beaten = true;
        foreach (var g in c.Groups)
            if (!IsBeaten(world, c, g, mod, inside))
            {
                if (beaten && Platoon(world, g, mod) is { } owner) (c.Who, c.Animal) = Residents.Name(data, owner.TemplateId, owner.Faction);
                beaten = false;
            }

        // The map only shows what has been seen: from outside, that there is a cave; from inside, whose it is.
        if (inside) c.Known = c.Who;
        else if (c.Known is null && people.Exists(p => Vector2.Distance(new(p.X, p.Z), c.Mouth) < 450))
        {
            c.Known = "?";
            notify("Found a cave. It is marked on the map", false);
        }

        bool occupied = c.Groups.Count > 0;
        if (occupied)
        {
            c.EmptyChecks = beaten ? c.EmptyChecks + 1 : 0;
            // A group the game already took out of the world no longer counts, when there is another left.
            foreach (var g in c.Groups) g.Misses = Platoon(world, g, mod) is null ? g.Misses + 1 : 0;
            if (!beaten) c.Groups.RemoveAll(g => g.Misses >= 4);
            if (c.EmptyChecks >= 4) MakeEmpty(world, c, data, mod, near || inside, notify);
            if (beaten) return;
        }
        if (c.ClearedAt < 0) c.ClearedAt = world.GameHours;
        if (days <= 0) return;
        var r = new Random(unchecked(c.Seed * 31 + c.Waves * 7919));
        if (world.GameHours - c.ClearedAt < days * (occupied ? 72 : 24) * (0.6 + r.NextDouble())) return; // taking it from someone is rarer
        if (occupied && !inside && !near)
        {
            // Out of sight the fight is already over: half of the time the residents lost.
            if (r.Next(2) == 0 || !c.Groups.TrueForAll(g => Platoon(world, g, mod) is not { State: not PlatoonState.Unloaded }))
            {
                (c.ClearedAt, c.Waves) = (world.GameHours, c.Waves + 1);
                return;
            }
            var population = world.SystemOf<PopulationSystem>()!;
            foreach (var g in c.Groups)
                if (Platoon(world, g, mod) is { } old) population.DespawnPlatoon(world, old.Id);
            c.Groups.Clear();
            c.Who = "";
            occupied = false;
        }

        bool yours = c.PlayerBuilt = HasBuilt(world, c, data);
        if (!yours && !occupied && !inside && r.Next(100) < 35)
        {
            // This time nobody wanted it.
            (c.ClearedAt, c.Waves) = (world.GameHours, c.Waves + 1);
            return;
        }
        Vector2? fromOutside = yours || near || inside ? PointOutside(world, c, people, r) : null;
        if ((yours || near || inside) && fromOutside is null || !Residents.Settle(world, c, mod, new(fromOutside, yours))) return; // no ground ready: tries again shortly
        (c.ClearedAt, c.Waves, c.EmptyChecks) = (world.GameHours, c.Waves + 1, 0);
        if (c.Groups.Count == 0) return;
        if (occupied)
        {
            notify("Fighting over a cave nearby: rivals are coming for it", false);
            return;
        }

        string spot = NearestTown(world, data, c.Mouth) is { } s ? $" near {s.Town.Name}" : "";
        if (yours || inside) notify($"{c.Who} are {(c.Animal ? "prowling toward" : "coming to take")} {(yours ? "your" : "this")} cave{spot}", true);
        else if (c.ClearedByPlayer) notify(c.Animal ? $"{c.Who} moved into the cave you cleared{spot}" : $"{c.Who} took over the cave you cleared{spot}", true);
        else return;
        c.Known = c.Who;
    }

    static List<Vector3> Player(World world)
    {
        var people = new List<Vector3>();
        for (int s = 0; s < world.Characters.HighWater; s++)
            if (world.Characters.Next[s].Alive && world.Characters.Cold(s) is { IsPlayer: true }) people.Add(world.Characters.Next[s].Position);
        return people;
    }

    static bool Inside(Cave c, Vector3 p) => c.InPlan(p.X, p.Z) && MathF.Abs(p.Y - c.FloorAt(p.X, p.Z)) < 25;

    static bool HasBuilt(World world, Cave c, PopulationData data) =>
        world.Buildings.All.Any(b => data.IsPlayerFaction(world, b.Owner) && c.InPlan(b.Position.X, b.Position.Z));

    static Platoon? Platoon(World world, Group g, string mod) => world.Platoons.Find(g.Platoon) ?? world.Platoons.FindByTag(mod, g.Tag);

    /// Nobody in the group defends the cave anymore: dead, jailed, too far away, or all down with the player in there.
    static bool IsBeaten(World world, Cave c, Group g, string mod, bool playerInside)
    {
        if (Platoon(world, g, mod) is not { Dead: false } p) return true;
        if (p.State != PlatoonState.Loaded || world.Squads.Find(p.SquadId) is not { Members.Count: > 0 } squad) return false;
        foreach (var id in squad.Members)
        {
            if (!world.Characters.TryResolveNext(id, out int s) || !world.Characters.Next[s].Alive || world.Characters.Cold(s) is not { } cold) continue;
            if (cold.InSomething != HeldState.None || !cold.CarriedBy.IsNone || playerInside && cold.Medical is { Incapacitated: true }) continue;
            var at = world.Characters.Next[s].Position;
            if (Vector2.Distance(new(at.X, at.Z), c.Mouth) < GiveUpDistance) return false;
        }
        return true;
    }

    /// The losers leave when they wake up, with the behavior the group had in the world.
    static void Release(World world, Platoon p, string mod)
    {
        p.ModTags.Remove(mod);
        PopulationSystem.HoldPlatoon(world, p.Id, mod, false);
        if (p is { SquadId: >= 0, Package: { } package }) world.Defer(new SetSquadPackages(p.SquadId, [new SquadPackage(0, package)]) { Tick = world.Tick + 1 });
    }

    /// Two owners: the faction with nobody standing while the other still has someone loses.
    static void SettleFight(World world, Cave c, PopulationData data, string mod, bool near, Action<string, bool> notify)
    {
        var sides = c.Groups.Select(g => (Group: g, Platoon: Platoon(world, g, mod))).Where(x => x.Platoon is not null).GroupBy(x => x.Platoon!.Faction).ToList();
        if (sides.Count < 2 || !c.Groups.TrueForAll(g => Platoon(world, g, mod) is null or { State: PlatoonState.Loaded })) return;
        var fallen = sides.Where(l => l.All(x => IsStanding(world, x.Platoon!) == 0)).ToList();
        if (fallen.Count == 0 || fallen.Count == sides.Count) return;
        var owner = sides.First(l => !fallen.Contains(l)).First().Platoon!;
        foreach (var side in fallen)
        {
            if (near) notify($"{Residents.Name(data, owner.TemplateId, owner.Faction).Name} beat {Residents.Name(data, side.First().Platoon!.TemplateId, side.Key).Name} and hold the cave", false);
            foreach (var (g, p) in side)
            {
                Release(world, p!, mod);
                c.Groups.Remove(g);
            }
        }
    }

    public static int IsStanding(World world, Platoon p) => world.Squads.Find(p.SquadId)?.Members.Count(id =>
        world.Characters.TryResolveNext(id, out int s) && world.Characters.Next[s].Alive && world.Characters.Cold(s) is { Medical: not { Incapacitated: true }, InSomething: HeldState.None }) ?? 0;

    static void MakeEmpty(World world, Cave c, PopulationData data, string mod, bool player, Action<string, bool> notify)
    {
        int previous = -1;
        foreach (var g in c.Groups)
            if (Platoon(world, g, mod) is { } p)
            {
                previous = p.Faction;
                Release(world, p, mod);
            }
        string who = c.Who;
        bool animal = c.Animal;
        c.Groups.Clear();
        (c.Who, c.Animal, c.ClearedAt, c.EmptyChecks, c.ClearedByPlayer) = ("", false, world.GameHours, 0, player);
        if (!player) return;
        c.Known = "";
        notify(c.PlayerBuilt ? $"Your cave is safe again: {who} beaten" : $"Cave cleared: {who} beaten", false);

        // One cave less to rob caravans: the closest town hears about it.
        if (NearestTown(world, data, c.Mouth) is not { } town) return;
        int holder = data.FactionOfSite(town.Index), self = data.PlayerFactionOf(world);
        if (previous < 0) previous = data.FactionIndex(Residents.FactionOf(data, who));
        var relations = data.Relations;
        if (holder == previous || previous >= 0 && !animal && relations.Get(holder, previous) > 0) return;
        float amount = animal ? 2 : c.Kind == CaveKind.Base ? 8 : 4;
        if (relations.Get(holder, self) >= 50) return;
        PlayerRelations.Add(world, relations, holder, self, amount, new(RelationCauseType.Deed), "a cave cleared");
        notify($"{town.Town.Name} is safer now: {data.Db.Find(data.FactionId(holder) ?? "")?.Name} relations +{amount:0}", false);
    }

    /// The closest inhabited town.
    static TownSite? NearestTown(World world, PopulationData data, Vector2 from)
    {
        (TownSite? Site, float Far) best = (null, TownRange);
        foreach (var s in data.Sites)
        {
            int holder = data.FactionOfSite(s.Index);
            if (holder < 0 || data.IsPlayerFaction(world, holder) || !Residents.HasTowns(data.FactionId(holder) ?? "") || s.Town.Name.Length == 0) continue;
            float far = Vector2.Distance(new(s.Position.X, s.Position.Z), from);
            if (far < best.Far) best = (s, far);
        }
        return best.Site;
    }

    /// A walkable point outside, out of the player's sight.
    static Vector2? PointOutside(World world, Cave c, List<Vector3> people, Random r)
    {
        for (int i = 0; i < 24; i++)
        {
            // In front of the mouth, opening to the sides when there is no ground.
            float side = (r.NextSingle() - 0.5f) * MathF.PI * (0.5f + i / 24f);
            var p = c.Mouth + Cave.Outward(c.Forward, side) * (1400 + 900 * r.NextSingle());
            if (world.Walkability.IsWalkable(p.X, p.Y) && !people.Exists(g => Vector2.Distance(new(g.X, g.Z), p) < 700)) return p;
        }
        return null;
    }
}

/// The caves the player has already found, on the game's world map.
sealed class CaveMap(Func<DigWork?> digWork) : IUiExtension
{
    static readonly Vector4 Red = new(0.95f, 0.45f, 0.35f, 1), Green = new(0.55f, 0.9f, 0.5f, 1), Grey = new(0.75f, 0.75f, 0.7f, 1), Yellow = new(0.95f, 0.85f, 0.45f, 1);

    public string Id => "excavation-map";

    public void Register(UiRegistration registration) => registration.AddMapMarkers(_ => Markers());

    IEnumerable<UiMapMarker> Markers()
    {
        foreach (var c in digWork()?.Caves ?? [])
        {
            if (c.Known is not { } known) continue;
            var (group, color, row) = c.PlayerBuilt ? ("Outpost", Green, "Yours") : known switch
            {
                "" => ("SmallPlace", Grey, "Empty"), "?" => ("SmallPlace", Yellow, "Unexplored"), _ => ("Nest", Red, known),
            };
            yield return new(c.Mouth, group, color, "Cave", $"Cave\nLast seen\t{row}", 0, 0.8f);
        }
    }
}
