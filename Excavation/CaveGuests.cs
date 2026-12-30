using System.Numerics;
using Meitou.Data.Gameplay.Ai;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Data.World;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Population;

namespace Excavation;

/// One-off guests and temporary shelter, separate from the groups that own and fight over a cave.
sealed class CaveGuests(string mod) : ITickSystem, IModSaveData, IKept, IStateHashed
{
    const int Format = 1, Every = 40;
    const float Nearby = 450;
    const string Drifters = "51707-rebirth.mod", Traveller = "62658-Dialogue.mod", Recruits = "1371-gamedata.base";

    enum Guest : byte { Pending, Present, Spent }
    enum StormStage : byte { Entering, Sheltering, Leaving, Skipped }
    readonly record struct Storm(StormStage Stage, int Attempts = 0);
    readonly SortedDictionary<string, Guest> _guests = new(StringComparer.Ordinal);
    readonly SortedDictionary<string, Storm> _storms = new(StringComparer.Ordinal);

    internal static bool HasGuest(Cave c) => new Random(unchecked(c.Seed * 31 + 73939)).Next(4) == 0;
    internal static bool HasGuestTag(Platoon p, string mod) => p.ModTags.TryGetValue(mod, out string? tag)
        && (tag.EndsWith("/guest", StringComparison.Ordinal) || tag.EndsWith("/shelter", StringComparison.Ordinal));
    string GuestTag(Cave c) => $"{c.Id}/guest";
    string StormTag(Cave c) => $"{c.Id}/shelter";

    public void Update(World world, Cave c, PopulationSystem population)
    {
        if (c.IsTown) return;
        bool turn = world.Tick % Every == (uint)c.Seed % Every;
        if (!turn && _guests.GetValueOrDefault(c.Id, Guest.Spent) != Guest.Pending) return;
        bool empty = c.Accessible && c.Groups.Count == 0 && c.Owner < 0 && world.SystemOf<TakenCaves>()?.IsTaken(world, c) != true;
        bool guest = UpdateGuest(world, c, population, empty);
        if (turn) UpdateStorm(world, c, population, empty && !guest);
    }

    /// Somebody hurt or sheltering is in there, or on the way in.
    internal bool IsIn(World world, Cave c) => world.Platoons.FindByTag(mod, GuestTag(c)) is not null || world.Platoons.FindByTag(mod, StormTag(c)) is not null;

    bool UpdateGuest(World world, Cave c, PopulationSystem population, bool empty)
    {
        bool tracked = _guests.TryGetValue(c.Id, out var state);
        if (tracked && state == Guest.Spent) return false;
        bool captive = c.Kind is CaveKind.Hideout or CaveKind.Base;
        if (!HasGuest(c) || !captive && c.Kind is not (CaveKind.Empty or CaveKind.Den or CaveKind.Town)) return false;

        string tag = GuestTag(c);
        var p = world.Platoons.FindByTag(mod, tag);
        if (p is null && tracked)
        {
            _guests[c.Id] = Guest.Spent;
            return false;
        }

        if (p is null)
        {
            if (!c.Accessible || c.Owner >= 0 || (captive ? c.Groups.Count == 0 : !empty) || !PlayerNear(world, c)) return false;
            var cage = captive ? CageAt(world, c) : null;
            if (captive && cage is null) return false;
            var at = captive ? CageApproach(world, c, cage!) : Inside(world, c, c.Rooms.Reverse());
            if (at is not { } spot) return false;
            int faction = population.Data.FactionIndex(Drifters);
            int id = population.SpawnPlatoon(world, faction, captive ? Traveller : Recruits, 0, OnMap(spot), 0, 0, maxMembers: 1);
            if (world.Platoons.Find(id) is not { } spawned) return false;
            PopulationSystem.HoldPlatoon(world, id, mod, true);
            spawned.ModTags[mod] = tag;
            _guests[c.Id] = Guest.Pending;
            return true;
        }

        if (p.State != PlatoonState.Loaded) return true;
        foreach (var (id, cold, at) in Members(world, p))
        {
            if (state == Guest.Pending)
            {
                if (captive && (CageAt(world, c) is not { } cage || !world.Fixtures.Imprison(world, id, cage))) break;
                if (!captive) Wound(world, c, cold);
                _guests[c.Id] = Guest.Present;
                return true;
            }
            if (captive && cold.IsImprisoned) return true;
            if (!captive && cold.CarriedBy.IsNone)
            {
                // Left to its own mind it goes off on its rounds: it is lost, so it waits at the far end.
                if (Inside(world, c, c.Rooms.Reverse()) is { } home && Vector2.DistanceSquared(OnMap(at), OnMap(home)) > 40 * 40) Walk(world, id, cold, home);
                return true;
            }
        }
        Release(world, p, despawnWhenUnloaded: true);
        _guests[c.Id] = Guest.Spent;
        return false;
    }

    static Fixture? CageAt(World world, Cave c) => Residents.FurnitureIn(world, c)
        .Where(s => s.Record == Residents.Cage)
        .SelectMany(s => world.Fixtures.OfBuilding(s.Id))
        .FirstOrDefault(f => f.Kind == FixtureKind.Cage && FixtureRegistry.IsFree(world.Characters, f));

    static Vector3? CageApproach(World world, Cave c, Fixture cage)
    {
        if (FixtureRegistry.ExitSpot(cage) is { } at && Inside(world, c, [at]) is { } near) return near;
        return Inside(world, c, c.PatrolPoints.Concat(c.Rooms).OrderBy(at => Vector3.DistanceSquared(at, cage.Position)));
    }

    static Vector3? Inside(World world, Cave c, IEnumerable<Vector3> points)
    {
        foreach (var at in points)
            if (c.Holds(at) && world.Walkability.IsWalkable(at.X, at.Z, at.Y)) return at;
        return null;
    }

    static bool PlayerNear(World world, Cave c)
    {
        var table = world.Characters;
        for (int i = 0; i < table.HighWater; i++)
            if (table.Next[i].Alive && table.Cold(i) is { IsPlayer: true }
                && (Vector2.DistanceSquared(OnMap(table.Next[i].Position), c.Mouth) <= Nearby * Nearby || c.Holds(table.Next[i].Position)))
                return true;
        return false;
    }

    static void Wound(World world, Cave c, CharacterCold cold)
    {
        if (world.SystemOf<BodySystem>() is not { } body || cold is not { Race: { } race, Medical: { } medical }) return;
        var arms = Enumerable.Range(0, medical.Parts.Count)
            .Where(i => medical.Parts[i].Template.Type == BodyPartType.Arm && medical.Parts[i].Limb == LimbState.Original).ToArray();
        if (arms.Length == 0) return;
        var r = new Random(unchecked(c.Seed + 43019));
        var context = new MedicalContext(body.Constants, body.Options, race);
        medical.ApplyHit(arms[r.Next(arms.Length)], new(r.Next(12, 19), 3, 0), context);
    }

    void UpdateStorm(World world, Cave c, PopulationSystem population, bool empty)
    {
        string tag = StormTag(c);
        if (_storms.TryGetValue(c.Id, out var storm))
        {
            bool calm = world.Weather is not null && BadWeather(world, c) < 0.15f;
            if (storm.Stage == StormStage.Skipped)
            {
                if (calm) _storms.Remove(c.Id);
                return;
            }
            if (world.Platoons.FindByTag(mod, tag) is not { } sheltered)
            {
                _storms.Remove(c.Id);
                return;
            }
            bool leaving = storm.Stage == StormStage.Leaving || !empty || calm;
            bool turningBack = leaving && storm.Stage != StormStage.Leaving;
            var members = Members(world, sheltered).ToArray();
            bool inside = members.Any(m => c.Holds(m.At));
            int attempts = turningBack || !leaving && inside ? 0 : storm.Attempts + 1;
            if (leaving && !inside || attempts >= 45 || sheltered.HoldOwner != mod)
            {
                if (turningBack && !inside && Exit(world, c) is { } outside)
                    foreach (var m in members) Walk(world, m.Id, m.Cold, outside, redirect: true);
                Release(world, sheltered);
                if (calm) _storms.Remove(c.Id);
                else _storms[c.Id] = new(StormStage.Skipped);
                return;
            }
            _storms[c.Id] = new(leaving ? StormStage.Leaving : inside ? StormStage.Sheltering : StormStage.Entering, attempts);
            Vector3? goal = leaving ? Exit(world, c) : Inside(world, c, c.Rooms);
            if (goal is { } to)
                foreach (var m in members)
                    if (c.Holds(m.At) == leaving) Walk(world, m.Id, m.Cold, to, redirect: turningBack);
            return;
        }

        if (!empty || BadWeather(world, c) < 0.35f || Exit(world, c) is null) return;
        if (Inside(world, c, c.Rooms) is not { } room) return;
        foreach (var p in world.Platoons.All.Where(p => p.State == PlatoonState.Loaded && !p.Pinned && !p.Held
            && p.Campaign is null && !p.ModTags.ContainsKey(mod) && Vector2.DistanceSquared(p.Position, c.Mouth) <= Nearby * Nearby)
            .OrderBy(p => Vector2.DistanceSquared(p.Position, c.Mouth)).ThenBy(p => p.Id))
        {
            string name = population.Data.Db.Find(p.TemplateId)?.BaseName ?? "";
            if (!name.Contains("caravan", StringComparison.OrdinalIgnoreCase)
                && !name.Contains("traveller", StringComparison.OrdinalIgnoreCase)
                && !name.Contains("traveler", StringComparison.OrdinalIgnoreCase)) continue;
            var members = Members(world, p).ToArray();
            if (members.Length == 0 || members.Any(m => m.Cold.InCombat || m.Cold.IsImprisoned)
                || !PopulationSystem.HoldPlatoon(world, p.Id, mod, true)) continue;
            p.ModTags[mod] = tag;
            _storms[c.Id] = new(StormStage.Entering);
            foreach (var m in members) Walk(world, m.Id, m.Cold, room, redirect: true);
            break;
        }
    }

    static float BadWeather(World world, Cave c)
    {
        if (world.Weather is not { } weather) return 0;
        float strength = weather.At(c.Mouth.X, c.Mouth.Y) is { Affect: WeatherAffecting.DustStorm or WeatherAffecting.Acid } here ? here.Strength : 0;
        var at = new Vector3(c.Mouth.X, world.Walkability.GroundHeight(c.Mouth.X, c.Mouth.Y), c.Mouth.Y);
        foreach (var zone in weather.Zones)
            if (zone.Affect is WeatherAffecting.Gas or WeatherAffecting.Burning && Vector3.DistanceSquared(zone.Position, at) < zone.Radius * zone.Radius)
                strength = Math.Max(strength, zone.Strength);
        return strength;
    }

    static Vector3? Exit(World world, Cave c)
    {
        var sideways = new Vector2(-c.Forward.Y, c.Forward.X);
        foreach (float side in (float[])[0, -24, 24])
        {
            var at = c.Mouth - 64 * c.Forward + side * sideways;
            if (world.Walkability.IsWalkable(at.X, at.Y))
                return new(at.X, world.Walkability.GroundHeight(at.X, at.Y), at.Y);
        }
        return null;
    }

    static void Walk(World world, CharacterId id, CharacterCold cold, Vector3 to, bool redirect = false)
    {
        if (cold.InCombat || cold.InSomething != HeldState.None || !cold.CarriedBy.IsNone || cold.Medical is { Incapacitated: true }) return;
        if (redirect || cold.Running?.Row != TaskType.MoveCusOrdered) world.GiveOrder(id, TaskType.MoveCusOrdered, point: to);
    }

    static Vector2 OnMap(Vector3 at) => new(at.X, at.Z);

    static IEnumerable<(CharacterId Id, CharacterCold Cold, Vector3 At)> Members(World world, Platoon p)
    {
        if (world.Squads.Find(p.SquadId) is not { } squad) yield break;
        foreach (var id in squad.Members)
            if (world.Characters.TryResolveNext(id, out int i) && world.Characters.Next[i].Alive
                && world.Characters.Cold(i) is { IsPlayer: false } cold)
                yield return (id, cold, world.Characters.Next[i].Position);
    }

    void Release(World world, Platoon p, bool despawnWhenUnloaded = false)
    {
        if (despawnWhenUnloaded)
        {
            p.ModTags.Remove(mod);
            CaveLife.ReleasePlatoon(world, p, mod);
            return;
        }
        PopulationSystem.HoldPlatoon(world, p.Id, mod, false);
        p.ModTags.Remove(mod);
    }

    public bool Evacuate(World world, Cave c)
    {
        if (world.Platoons.FindByTag(mod, StormTag(c)) is not { } p || !Members(world, p).Any(m => c.Holds(m.At))) return true;
        if (_storms.GetValueOrDefault(c.Id).Stage != StormStage.Leaving)
        {
            _storms[c.Id] = new(StormStage.Leaving);
            if (Exit(world, c) is { } outside)
                foreach (var m in Members(world, p)) Walk(world, m.Id, m.Cold, outside, redirect: true);
        }
        return false;
    }

    public void Remove(World world, Cave c)
    {
        if (world.Platoons.FindByTag(mod, GuestTag(c)) is { } guest) Release(world, guest, despawnWhenUnloaded: true);
        if (world.Platoons.FindByTag(mod, StormTag(c)) is { } travelers)
        {
            if (Exit(world, c) is { } outside)
                foreach (var m in Members(world, travelers)) Walk(world, m.Id, m.Cold, outside, redirect: true);
            Release(world, travelers);
        }
        _guests.Remove(c.Id);
        _storms.Remove(c.Id);
    }

    public void Hash(ref StateHasher h)
    {
        h.Add(_guests.Count);
        foreach (var (id, state) in _guests) { h.Add(Rng.StableHash(id)); h.Add((int)state); }
        h.Add(_storms.Count);
        foreach (var (id, storm) in _storms) { h.Add(Rng.StableHash(id)); h.Add((int)storm.Stage); h.Add(storm.Attempts); }
    }

    public Kept Kept { get; } = new("guests");

    public void Write(Stream s) => Kept.Write(s, Save);
    public void Read(Stream s) => Kept.Read(s, Load);

    void Save(Stream s)
    {
        using var w = new BinaryWriter(s, System.Text.Encoding.UTF8, leaveOpen: true);
        w.Write(Format);
        w.Write(_guests.Count);
        foreach (var (id, state) in _guests) { w.Write(id); w.Write((byte)state); }
        w.Write(_storms.Count);
        foreach (var (id, storm) in _storms) { w.Write(id); w.Write((byte)storm.Stage); w.Write(storm.Attempts); }
    }

    void Load(Stream s)
    {
        using var r = new BinaryReader(s, System.Text.Encoding.UTF8, leaveOpen: true);
        if (r.ReadInt32() != Format) throw new InvalidDataException("Unknown cave guest save format.");
        _guests.Clear();
        for (int n = r.ReadInt32(); n > 0; n--) _guests.Add(r.ReadString(), (Guest)r.ReadByte());
        _storms.Clear();
        for (int n = r.ReadInt32(); n > 0; n--) _storms.Add(r.ReadString(), new((StormStage)r.ReadByte(), r.ReadInt32()));
    }
}
