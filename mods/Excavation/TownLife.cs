using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Meitou.Data.Gameplay;
using Meitou.Data.Gameplay.Ai;
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Crime;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Population;
using Meitou.Simulation.Trading;

namespace Excavation;

/// The underground settlement uses normal NPC templates, shops, combat and recruitment.
static partial class TownLife
{
    internal const string Bar = "44856-rebirth.mod", Supplies = "44855-rebirth.mod";
    const string Traveller = "62658-Dialogue.mod", Drifters = "51707-rebirth.mod";
    const string GenericRecruits = "43975-rebirth.mod";
    const string Gate = "gate", Patrol = "patrol", Visit = "visit", Raid = "raid";
    const float Ahead = 2500; // a town is put together before anybody is at its mouth
    const float Nearby = 1700, SpawnBuffer = 120, OutsideSight = 1500;
    const double VendorHours = 24;
    internal static double NewcomerHours = 72; // before others take the place of residents and guards who died
    const int MaxPosts = 256;
    const int ShopOpens = 7, ShopCloses = 19;
    const float KeeperDepth = 19;
    static readonly string[] ShopPosts = ["shop-0", "shop-1", "shop-2", "shop-3"];
    static readonly (string Name, string Template, int Lot)[] LegacyShops =
        [("equipment", Residents.TownShop, 1), ("supplies", Supplies, 2), ("bar", Bar, 0)];
    static readonly float[] RoadAngles = [0, -0.3f, 0.3f, -0.65f, 0.65f];

    enum Role { Vendor, Recruit, Resident, Guard, Patrol, Folk, Digger, Leader }
    readonly record struct Post(string Name, string Template, Role Role, int Count, Vector2 At, int Lot = -1);
    readonly record struct Eye(Vector3 At, float Range);

    internal static void CheckVendors(World world, Cave[] caves, string mod)
    {
        if (world.SystemOf<TradeSystem>() is not { } trade) return;
        var locks = world.SystemOf<LockSystem>();
        foreach (var cave in caves)
        {
            if (!cave.IndoorTown || cave.Groups.Count == 0) continue;
            var town = cave.Town?.Identity;
            foreach (var group in cave.Groups)
            {
                int prefix = cave.Id.Length + Residents.TownTag.Length;
                if (group.Tag.Length <= prefix) continue;
                var name = group.Tag.AsSpan(prefix);
                int i = name switch
                {
                    "bar" => town is null ? 0 : Array.FindIndex(town.Posts, p => p.Use == TownUse.Bar),
                    "equipment" when town is null => 1,
                    "supplies" when town is null => 2,
                    ['s', 'h', 'o', 'p', '-', >= '0' and <= '3'] => name[^1] - '0',
                    _ => -1
                };
                if ((uint)i >= cave.Furniture.Count || Find(world, mod, group) is not { State: PlatoonState.Loaded } p
                    || world.Squads.Find(p.SquadId) is not { } squad) continue;
                string house = cave.Furniture[i];
                // Keep vanilla's replaced-vendor check in sync with this mod-owned post. The town
                // post already handles respawning, so the vanilla vendor watcher skips its shop.
                squad.ShopOwner = mod;
                bool closed = locks?.IsHouseLocked(world, house) == true; // not even through the door to somebody who leans on it from outside
                bool hasHome = cave.IsTown && !closed && squad.HomeBuilding?.Key == house
                    && world.Buildings.Find(house) is { Complete: true, Destroyed: false };
                foreach (var id in squad.Members)
                    if (world.Characters.TryResolveNext(id, out int slot) && world.Characters.Cold(slot) is { IsPlayer: false } cold)
                        cold.FormerVendor = !hasHome || world.Walkability.InteriorNear(world.Characters.Next[slot].Position, 2) != house;
            }
        }
        foreach (var window in trade._windows)
        {
            if (!window.Open || !world.Characters.TryResolveNext(window.Trader, out int vendor)
                || world.Characters.Cold(vendor) is not { FormerVendor: true } cold
                || world.Squads.Find(cold.SquadId)?.ShopOwner != mod) continue;
            trade.EndTrade(world, window.Seat);
        }
    }

    internal static Vector2 CounterAt(TownPlan town, int lot)
    {
        var building = town.Lots[lot];
        return town.Chambers.Length == 0 ? building.Front + building.Facing * 33 + town.Axis * 42
            : building.Front + building.Facing * 16 + town.Axis * 58;
    }

    internal static void Update(World world, Cave cave, PopulationSystem population, DigWork digs, string mod,
        Action<int, string> notice, ref (int Faction, Vector3 At)[]? playerSpots)
    {
        bool turn = world.Tick % 40 == (uint)cave.Seed % 40;
        if (!turn && (cave.Accessible || !cave.IsTown)) return;
        var viewers = playerSpots ??= Players(world);
        var identity = cave.Town?.Identity;
        float reach = identity is null ? Nearby : 1300 + 400 * identity.Scale;
        if (!cave.Populated) reach += Ahead;
        bool Near(Vector3 at) => FlatDistance(at, cave.Mouth) <= reach || cave.Holds(at) || digs.InRoom(cave, at);
        int first = 0;
        while (first < viewers.Length && !Near(viewers[first].At)) first++;
        if (first == viewers.Length)
        {
            if (turn && cave.TownVisits > 0) StopStandIn(Visit);
            if (turn && cave.TownRaids > 0) StopStandIn(Raid);
            return;
        }
        if (!cave.Accessible && cave.IsTown && cave.Passage.Check(world, cave) is { } pass)
        {
            if (!pass)
            {
                digs.CloseCave(world, cave);
                return;
            }
            cave.Accessible = true;
        }
        if (!turn) return;
        var data = population.Data;
        int faction = data.FactionIndex(identity?.Faction ?? Residents.TownFaction);
        if (faction < 0 || data.IsPlayerFaction(world, faction))
        {
            if (cave.IsTown && RemoveParties(world, cave, mod)) CaveLife.MakeEmpty(world, cave, data, mod, -1, notice);
            return;
        }

        string name = identity?.Name ?? TownPlaces.NameOf(cave.Seed);
        foreach (var p in viewers.AsSpan(first))
        {
            if (!cave.Holds(p.At) && FlatDistance(p.At, cave.Mouth) >= 450) continue;
            if (!cave.IsTown) cave.Known[p.Faction] = "";
            else if (cave.Known.TryAdd(p.Faction, name))
            {
                if (cave.Known.Count == 1) WastelandNews.TownFound(world, data, cave);
                notice(p.Faction, TownPlaces.IsPlaced(cave.Seed) ? $"Found {name}, an underground town. It is marked on the map{(TownCharacter.Hint(cave.Seed) is { Length: > 0 } hint ? "." + hint : "")}"
                    : "Found an underground town. It is marked on the map");
            }
        }
        if (cave.Populated && viewers.Skip(first).Any(p => cave.Holds(p.At) || FlatDistance(p.At, cave.Mouth) < 450))
            world.SystemOf<Chests>()?.Fill(world, cave, data);
        if (!cave.Accessible) return;
        bool legacy = !cave.Chambered && cave.TownHall is null;
        if (cave.IsTown && !legacy && !cave.Populated && Halls.TownAssets is not { IsCompleted: true }) return;
        if (cave.IsTown && cave.Groups.Count + cave.TownPosts.Count > 0)
        {
            bool living = cave.Groups.Exists(group => Living(world, Find(world, mod, group)));
            if (living) cave.EmptyChecks = 0;
            else
            {
                if (++cave.EmptyChecks >= 4)
                {
                    foreach (var viewer in viewers.AsSpan(first))
                        if (Near(viewer.At)) cave.Known[viewer.Faction] = "";
                    CaveLife.MakeEmpty(world, cave, data, mod, viewers[first].Faction, notice);
                }
                return;
            }
        }
        if (legacy)
        {
            if (cave.IsTown)
            {
                if (!cave.Populated) cave.Populated = Residents.Settle(world, cave, mod);
                if (cave.Populated) Residents.Update(world, cave, mod);
            }
            return;
        }
        if (cave.Town is null)
        {
            if (Halls.TownAssets is not { IsCompletedSuccessfully: true } || (cave.Town = TownPlan.Fit(cave)) is null) return;
        }
        var town = cave.Town;
        if (!cave.IsTown)
        {
            Traffic(world, cave, town, population, mod, -1, faction, viewers, false);
            Traffic(world, cave, town, population, mod, -1, faction, viewers, true);
            return;
        }
        if (!cave.Populated)
        {
            cave.Populated = Residents.Settle(world, cave, mod);
            if (!cave.Populated) return;
        }

        if (digs.TownsGrow) foreach (int lost in TownEconomy.Betrayed(cave, f => Hostile(data, faction, f))) notice(lost, $"{name} does not trust you any more");
        if (cave.TownPosts.Count > 0) digs.Expand(world, cave, town, faction, viewers.Any(p => cave.Holds(p.At) || digs.InRoom(cave, p.At)));
        Dig[] rooms = [.. digs.RoomsOf(cave)];
        Post[] settled = [.. Posts(world, cave, town, faction)]; // whoever lived there before any room
        var posts = settled.Concat(rooms.Select((room, i) =>
            new Post(RoomPost + i, town.Identity?.Posts.FirstOrDefault(p => p.Use == TownUse.Home).Template ?? Residents.TownFolk, Role.Digger, DigWork.RoomPeople,
                room.Plan.ToMap(new(-60, 0)), i))).ToList();
        var council = digs.TownsGrow ? world.SystemOf<TownCouncil>() : null;
        if (council is not null && town.Chambers.Length > 0)
            posts.Add(new(TownCouncil.Leader, town.Identity?.Posts.FirstOrDefault(p => p.Use == TownUse.Home).Template ?? Residents.TownFolk, Role.Leader, 1, TownPlan.Street(town.Chambers[0]) + town.Axis * 20));
        for (int i = 0; i < rooms.Length; i++) // who works out of a room stands at its door, in the hall
            if (rooms[i].Finished && TownCouncil.UseOf(cave, rooms[i]) is var use and (RoomUse.Shop or RoomUse.Guards))
                posts.Add(use == RoomUse.Shop ? new($"stall-{100 + i}", Residents.TownShop, Role.Vendor, 1, rooms[i].Plan.ToMap(new(-60, 45)), 0)
                    : new($"guards-{i}", town.Identity?.Guard ?? Residents.TownGuards, Role.Guard, 2, rooms[i].Plan.ToMap(new(-60, -45))));
        if (TownStudies.Knows(cave, Study.SecondWatch)) // a post of its own: the two who are there already are not sent for again
            for (int i = 0; i < rooms.Length; i++)
                if (rooms[i].Finished && TownCouncil.UseOf(cave, rooms[i]) == RoomUse.Guards)
                    posts.Add(new($"watch-{i}", town.Identity?.Guard ?? Residents.TownGuards, Role.Guard, 1, rooms[i].Plan.ToMap(new(-60, 45))));
        if (Routed(world, cave, mod, posts))
        {
            // The guards, the watch and the leader are down: whoever still can runs, and the cave is there for the taking.
            int victor = viewers.Where(p => Near(p.At) && Hostile(data, faction, p.Faction)).Select(p => p.Faction).DefaultIfEmpty(-1).First();
            if (victor >= 0)
            {
                foreach (int viewer in viewers.Where(p => Near(p.At)).Select(p => p.Faction).Distinct().ToArray()) notice(viewer, $"The guards of {name} are beaten, and its people flee");
                foreach (var post in posts.Where(p => cave.TownPosts.ContainsKey(p.Name)).ToArray()) Leave(world, cave, mod, post.Name);
                CaveLife.MakeEmpty(world, cave, data, mod, victor, notice);
                return;
            }
        }
        if (digs.TownsGrow)
        {
            // In the order they would leave: those of the rooms, those between the houses, and last who has a house.
            var families = posts.Where(p => p.Role == Role.Digger).Reverse().Concat(posts.Where(p => p.Role == Role.Folk).Reverse()).Concat(posts.Where(p => p.Role == Role.Resident).Reverse()).ToList();
            Array.Clear(cave.Growth.Done);
            cave.Growth.Ready.Clear();
            foreach (var room in rooms)
            {
                if (!room.Finished) continue;
                cave.Growth.Done[(int)TownCouncil.UseOf(cave, room)]++;
                cave.Growth.Ready.Add((room.Id, TownCouncil.UseOf(cave, room)));
            }
            TownEconomy.Count(world.GameHours, cave, settled.Sum(p => p.Count) + posts.Count(p => p.Role == Role.Leader), People(cave, posts), families.Count, rooms.Count(r => r.Finished && TownCouncil.UseOf(cave, r) == RoomUse.Home), digs.Hardship);
            if (TownEconomy.Fell(cave))
            {
                foreach (int viewer in viewers.Where(p => Near(p.At)).Select(p => p.Faction).Distinct().ToArray()) notice(viewer, $"{name} has fallen: there was nothing left to eat");
                CaveLife.MakeEmpty(world, cave, data, mod, -1, notice);
                return;
            }
            foreach (var gone in families.Where(f => Townsfolk.Eats(cave, f.Name)).Take(cave.Growth.Away).ToArray())
            {
                posts.Remove(gone);
                Leave(world, cave, mod, gone.Name);
            }
            if (cave.Growth is { Short: <= 0, Told: 1 }) cave.Growth.Told = 0;
            string? news = null;
            if (cave.Growth is { Short: > 0, Told: 0 })
            {
                cave.Growth.Told = 1;
                news = $"{name} has nothing left to eat. Without food people will starve to death";
            }
            if (cave.Growth.Deaths > cave.Growth.Buried)
            {
                int dead = cave.Growth.Deaths - cave.Growth.Buried;
                Starve(world, cave, population, mod, families);
                news = $"{name}: {dead} starved to death. There is no food";
            }
            if (cave.Growth.Learned is { } learned)
            {
                cave.Growth.Learned = null;
                news ??= $"{name} found out something new: {TownStudies.All[learned].Name}";
            }
            if (cave.Growth.Improved is { } better)
            {
                cave.Growth.Improved = null;
                news ??= $"{name} improved a room to level {TownLevels.Of(cave, better)}: {TownCouncil.Called(cave.Growth.Uses.GetValueOrDefault(better))}";
            }
            if (news is not null) foreach (int viewer in viewers.Where(p => Near(p.At)).Select(p => p.Faction).Distinct().ToArray()) notice(viewer, news);
        }
        if (!cave.IndoorTown && cave.TownPosts.Count == 0) Residents.TownCounters(world, cave, town, faction);
        Adopt(world, cave, mod, [.. posts]);

        // SpawnPlatoon needs a real origin. Prefer places without a town roaming pool.
        int home = data.Sites.Where(s => s.Town.RoamingSquads.Count == 0 && (s.Record.Type is TownType.NestMarker or TownType.Null))
            .MinBy(s => FlatDistance(s.Position, cave.Mouth))?.Index
            ?? data.Sites.Where(s => s.Town.RoamingSquads.Count == 0)
                .MinBy(s => FlatDistance(s.Position, cave.Mouth))?.Index
            ?? data.Sites.MinBy(s => FlatDistance(s.Position, cave.Mouth))?.Index ?? -1;
        Eye[]? eyes = null;
        int market = identity is { Market.Length: > 0 }
            ? data.Sites.FirstOrDefault(s => s.InstanceId == identity.Market)?.Index ?? home : home;
        foreach (var post in posts)
        {
            string tag = Tag(cave, post.Name);
            var group = cave.Groups.Find(g => g.Tag == tag);
            var platoon = group is null ? null : Find(world, mod, group);
            if (Living(world, platoon))
            {
                cave.TownPosts[post.Name] = -1;
                if (platoon!.State == PlatoonState.Loaded)
                {
                    // Now and then: who of them is there, and what they know.
                    if (digs.TownsGrow && post.Role is not (Role.Leader or Role.Recruit) && ((world.Tick / 40 + (uint)post.Name.Length + (uint)post.Lot) % 8 == 0 || !cave.Growth.Folk.Values.Any(o => o.Post == post.Name)))
                        Townsfolk.Meet(world, cave, post.Name, post.Role is Role.Guard or Role.Patrol, post.Role == Role.Vendor, [.. Members(world, platoon).Select(m => (m.Id, m.Cold))], digs.HasChildren);
                    if (post.Role == Role.Digger) KeepRoom(world, cave, town, digs, group!, platoon, rooms[post.Lot]);
                    else KeepPost(world, digs, cave, town, group!, platoon, post);
                    if (post.Role == Role.Leader && Members(world, platoon).FirstOrDefault() is { Cold: not null } leader) council!.Seen(world, cave, leader.Id);
                }
                continue;
            }

            if (cave.TownPosts.TryGetValue(post.Name, out double missing))
            {
                double hours = post.Role switch
                {
                    Role.Vendor => world.Settings.Server is null || world.VendorRespawn ? VendorHours : 0,
                    Role.Recruit => world.Settings.Server is null ? ServerScaling.Default.BarRecruitRespawnHours : world.BarRecruitRespawnHours,
                    _ => NewcomerHours,
                };
                if (hours <= 0) continue;
                if (missing < 0)
                {
                    cave.TownPosts[post.Name] = world.GameHours;
                    continue;
                }
                if (world.GameHours - missing < hours) continue;
                if (digs.TownsGrow && cave.Growth.Hungry > 0 && post.Role is (Role.Folk or Role.Resident or Role.Digger)) continue; // nobody moves to where people starve
            }
            if (IndoorSpawn(world, cave, town, post, viewers, eyes ??= Eyes(world)) is not { } at) continue;
            if (Spawn(world, population, mod, tag, faction, post.Template, post.Role == Role.Vendor ? market : home, at, post.Count, post.Role == Role.Digger ? Townsfolk.RaceFor(TownCouncil.UseOf(cave, rooms[post.Lot])) : null) is not { } made) continue;
            if (group is not null)
            {
                if (platoon is not null) Release(world, platoon, mod);
                cave.Groups.Remove(group);
            }
            string behavior = post.Role is Role.Guard or Role.Patrol ? Residents.AttackEnemies : Residents.TownIdle;
            cave.Groups.Add(new(tag, behavior, post.Role == Role.Patrol) { Platoon = made.Id });
            cave.TownPosts[post.Name] = -1;
            Townsfolk.Forget(cave, post.Name);
            if (post.Role == Role.Digger) DigWork.Arrive(cave);
        }

        if (cave.Groups.Count > 0)
        {
            Traffic(world, cave, town, population, mod, home, faction, viewers, false, eyes);
            if (Traffic(world, cave, town, population, mod, home, faction, viewers, true, eyes))
                foreach (int viewer in viewers.Where(p => Near(p.At)).Select(p => p.Faction).Distinct())
                    notice(viewer, identity is null ? "Bandits are approaching the underground town" : $"Raiders are approaching {identity.Name}");
        }

        void StopStandIn(string role)
        {
            if (world.Platoons.FindByTag(mod, Tag(cave, role)) is not { State: PlatoonState.Unloaded } p) return;
            if ((!cave.IsTown || world.GameHours >= (role == Raid ? cave.TownRaidUntil : cave.TownVisitUntil))
                && !cave.InPlan(p.Position.X, p.Position.Y))
                Release(world, p, mod);
            else if (p.ModGoal is not null)
                PopulationSystem.SendPlatoon(world, p.Id, mod, (Vector2?)null);
        }
    }

    internal static bool RemoveParties(World world, Cave cave, string mod)
    {
        if (world.SystemOf<PopulationSystem>() is not { } population) return false;
        string prefix = cave.Id + Residents.TownTag;
        var parties = world.Platoons.All.Where(p => p.ModTags.GetValueOrDefault(mod)?.StartsWith(prefix, StringComparison.Ordinal) == true).ToArray();
        if (parties.Any(p => p.Pinned || p.State == PlatoonState.Activating || population.Data.IsPlayerFaction(world, p.Faction))) return false;
        foreach (var party in parties)
            if (!population.DespawnPlatoon(world, party.Id)) return false;
        return true;
    }

    static IEnumerable<Post> Posts(World world, Cave cave, TownPlan town, int faction)
    {
        var gate = cave.Mouth + cave.Forward * (cave.Setback + 42);
        if (town.Identity is { } identity)
        {
            int firstShop = Array.FindIndex(identity.Posts, p => p.Use == TownUse.Shop);
            int strict = TownCharacter.Guards(cave.Seed) - 2;
            yield return new(Gate, identity.Guard, Role.Guard, 1 + identity.Scale + strict, gate);
            if (identity.Size != TownSize.Hamlet)
                yield return new(Patrol, identity.Guard, Role.Patrol, 1 + identity.Scale + strict, town.At(45, 0));
            for (int i = 0; i < identity.Posts.Length; i++)
            {
                var post = identity.Posts[i];
                var lot = town.Lots[i];
                if (post.Use is TownUse.Shop or TownUse.Bar)
                {
                    if (ShopCounter(world, cave, lot, i, faction) is not { } counter)
                    {
                        // No room for a counter in this house: its keeper trades at the door. These goods need no shop around them.
                        if (i < cave.Furniture.Count && world.Buildings.Find(cave.Furniture[i]) is { Complete: true, Destroyed: false } full
                            && NavigationSync.BuildingReady(full.Id, full.Position))
                            yield return new($"stall-{i}", Residents.TownShop, Role.Vendor, 1, lot.Front + lot.Facing * 16, i);
                        continue;
                    }
                    bool bar = post.Use == TownUse.Bar;
                    UpdateShopDoor(world, cave.Furniture[i], faction, bar);
                    yield return new(bar ? "bar" : i < ShopPosts.Length ? ShopPosts[i] : $"shop-{i}", i == firstShop ? TownCharacter.Supplies(cave.Seed, post.Template) : post.Template, Role.Vendor, 1,
                        Map(counter.Position) - lot.Facing * KeeperDepth, i);
                }
                else
                {
                    if (i >= cave.Furniture.Count || world.Buildings.Find(cave.Furniture[i]) is not { Destroyed: false }) continue;
                    yield return new($"home-{i}", post.Template, post.Use == TownUse.Tower ? Role.Guard : Role.Resident,
                        1 + identity.Scale, lot.Front + lot.Facing * 24, i);
                }
            }
            // Those between the houses. In a city only guards and traders have one.
            var folk = identity.Posts.Where(p => p.Use == TownUse.Home).Select(p => p.Template).DefaultIfEmpty(Residents.TownFolk).ToArray();
            for (int i = 0, n = identity.Size switch { TownSize.Hamlet => 2, TownSize.Town => 4, _ => 10 }; i < n; i++)
                yield return new($"home-out-{i}", folk[i % folk.Length], Role.Folk, 2, Stroll(town, i));
            yield break;
        }
        yield return new(Gate, Residents.TownGuards, Role.Guard, TownCharacter.Guards(cave.Seed), gate);
        yield return new(Patrol, Residents.TownGuards, Role.Patrol, TownCharacter.Guards(cave.Seed), town.At(45, 0));
        foreach (var (name, usual, lot) in LegacyShops)
        {
            string template = name == "supplies" ? TownCharacter.Supplies(cave.Seed, usual) : usual;
            if (!cave.IndoorTown)
                yield return new(name, template, Role.Vendor, 1, CounterAt(town, lot) + town.Axis * 19, lot);
            else if (ShopCounter(world, cave, town.Lots[lot], lot, faction) is { } counter)
            {
                UpdateShopDoor(world, cave.Furniture[lot], faction, name == "bar");
                yield return new(name, template, Role.Vendor, 1, Map(counter.Position) - town.Lots[lot].Facing * KeeperDepth, lot);
            }
        }
        yield return new("recruit-1", GenericRecruits, Role.Recruit, 1, town.Lots[0].Front + town.Lots[0].Facing * 27 - town.Axis * 20, 0);
        yield return new("recruit-2", GenericRecruits, Role.Recruit, 1, town.Lots[0].Front + town.Lots[0].Facing * 27 - town.Axis * 55, 0);
        for (int lot = 3; lot < town.Lots.Length; lot++)
        {
            var house = town.Lots[lot];
            yield return new($"home-{lot}", Residents.TownFolk, Role.Resident, 2, house.Front + house.Facing * 24, lot);
            // A second family in the large houses: a group of the game's townsfolk is never more than two or three.
            if ((house.Max.X - house.Min.X) * (house.Max.Y - house.Min.Y) > 45000)
                yield return new($"home-{lot}b", Residents.TownFolk, Role.Resident, 2, house.Front + house.Facing * 24 + town.Axis * 30, lot);
        }
        if (cave.Colossal is not { } hall) yield break;
        for (int i = 0, n = hall.IsCity ? 8 : 4; i < n; i++)
            yield return new($"home-out-{i}", Residents.TownFolk, Role.Folk, 2, Stroll(town, i));
        if (!hall.IsCity) yield break;
        yield return new("guard-square", Residents.TownGuards, Role.Guard, 3, town.At(-150, 0));
        for (int i = 0; i < 2; i++)
            yield return new($"stall-{i}", Residents.TownShop, Role.Vendor, 1, town.At(i == 0 ? 165 : -165, i == 0 ? 34 : -34), 0);
    }

    /// Somewhere on the ways through the halls of the town.
    static Vector2 Stroll(TownPlan town, int step)
    {
        int halls = town.Chambers.Length;
        float along = (step / halls % 3) switch { 0 => 38, 1 => -38, _ => 0 };
        return TownPlan.Street(town.Chambers[step % halls]) + town.Axis * along + town.Side * (step % 2 == 0 ? 9 : -9);
    }

    static BuildSite? ShopCounter(World world, Cave cave, TownPlan.Lot lot, int index, int faction)
    {
        if (index >= cave.Furniture.Count || world.Buildings.Find(cave.Furniture[index]) is not { Complete: true, Destroyed: false } house)
            return null;
        for (int i = cave.Town?.Lots.Length ?? 4; i < cave.Furniture.Count; i++)
            if (world.Buildings.Find(cave.Furniture[i]) is { Record: Residents.Counter } counter && counter.Parent == house.Id)
                return counter is { Complete: true, Destroyed: false } ? counter : null;

        if (!NavigationSync.BuildingReady(house.Id, house.Position) || world.SystemOf<ConstructionSystem>() is not { } construction
            || construction.Data(Residents.Counter) is not { } plan) return null;
        var side = new Vector2(lot.Facing.Y, -lot.Facing.X);
        float[] spans = cave.Town?.Identity is null ? [27, -27, 35, -35] : [27, -27, 35, -35, 19, -19, 0];
        foreach (float depth in new[] { 23f, 31f, 39f, 47f, 55f, 63f })
            foreach (float offset in spans)
            {
                var point = lot.Inward(depth) + side * offset;
                if (ShopFloor(world, house, point) is not { } floor || ShopFloor(world, house, point - lot.Facing * KeeperDepth) is null
                    || !CounterFits(world, house, floor, point, side, lot.Facing)) continue;

                var rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.Atan2(lot.Facing.X, lot.Facing.Y));
                var made = Sites.Add(construction, world, new(Residents.Counter, floor, rotation, Parent: house.Id), plan, faction);
                cave.Furniture.Add(made.Id);
                return made;
            }
        return null;
    }

    static bool CounterFits(World world, BuildSite house, Vector3 floor, Vector2 point, Vector2 side, Vector2 facing)
    {
        foreach (float across in new[] { -17.5f, 17.5f })
            foreach (float along in new[] { -6.5f, 6.5f })
                if (ShopFloor(world, house, point + side * across + facing * along) is not { } corner || MathF.Abs(corner.Y - floor.Y) > 2)
                    return false;
        return true;
    }

    static bool Outdoors(Post post) => post.Name.StartsWith("stall-", StringComparison.Ordinal);

    /// The lowest floor of the house at that point. Houses on stilts have it well above the ground.
    static Vector3? ShopFloor(World world, BuildSite house, Vector2 point)
    {
        for (float lift = 4; lift <= 48; lift += 11)
            if (world.Walkability.FloorNear(point.X, point.Y, house.Position.Y + lift, 11) is { } floor
                && Vector2.DistanceSquared(Map(floor), point) < 1 && world.Walkability.InteriorNear(floor, 2) == house.Id) return floor;
        return null;
    }

    static void UpdateShopDoor(World world, string house, int faction, bool bar)
    {
        if (world.SystemOf<LockSystem>() is not { } locks) return;
        bool open = bar || world.Hour >= ShopOpens && world.Hour < ShopCloses;
        // Locked up once each evening. Whoever picks the lock or breaks in after that finds it open.
        if (!open && locks.IsHouseLocked(world, house)) return;
        bool locked = false;
        foreach (var door in world.Fixtures.OfBuilding(house))
        {
            if (door.Kind != FixtureKind.Door || door.DoorBroken || !open && door.Lock is null) continue;
            if (open)
            {
                if (door.Lock is { Locked: true }) world.Fixtures.SetLocked(door, false);
                if (door.Motion == DoorMotion.Closed) locks.OpenBy(world, door, faction);
            }
            else
            {
                FixtureRegistry.CloseDoor(door);
                if (door.Lock is { Locked: false }) world.Fixtures.SetLocked(door, true);
                locked |= door.Lock is { Locked: true };
            }
        }

        if (locks.IsHouseLocked(world, house) == locked) return;
        if (locked) locks.MarkHouseLocked(house);
        else locks.ClearHouseLocked(house);
    }

    /// The first town layout used numbered tags. Keep its actual NPCs and their state when a saved town is upgraded.
    static void Adopt(World world, Cave cave, string mod, Post[] posts)
    {
        if (cave.TownPosts.Count != 0) return;
        for (int i = 0; i < cave.Groups.Count; i++)
        {
            var old = cave.Groups[i];
            int prefix = cave.Id.Length + Residents.TownTag.Length;
            if (old.Tag.Length <= prefix || !int.TryParse(old.Tag.AsSpan(prefix), out _)) continue;
            var platoon = Find(world, mod, old);
            string? template = platoon?.TemplateId ?? old.Behavior switch
            {
                Residents.AttackEnemies => Residents.TownGuards,
                _ => null,
            };
            if (template == Residents.TownRecruits) template = GenericRecruits;
            var post = posts.FirstOrDefault(p => p.Template == template && !cave.TownPosts.ContainsKey(p.Name));
            if (post.Name is null) continue;
            string tag = Tag(cave, post.Name);
            if (platoon is not null) platoon.ModTags[mod] = tag;
            cave.Groups[i] = old with { Tag = tag };
            cave.TownPosts[post.Name] = -1;
        }
    }

    static readonly Action<World, Squad, TownBuilding?>? HomeSetter = FindSetHome();

    /// Found by name: Meitou 0.52 also asks for the world, and code compiled for one form does not find the other.
    static Action<World, Squad, TownBuilding?>? FindSetHome()
    {
        if (AccessTools.Method(typeof(AiSystem), "SetHome", [typeof(World), typeof(Squad), typeof(TownBuilding)]) is { } current)
            return current.CreateDelegate<Action<World, Squad, TownBuilding?>>();
        if (AccessTools.Method(typeof(AiSystem), "SetHome", [typeof(Squad), typeof(TownBuilding)]) is not { } older) return null;
        var set = older.CreateDelegate<Action<Squad, TownBuilding?>>();
        return (_, squad, home) => set(squad, home);
    }

    static readonly ConditionalWeakTable<PopulationData, ConcurrentDictionary<string, bool>> Keepers = [];

    /// Whether squads of that template have something to sell.
    static bool KeepsShop(World world, string template) => world.SystemOf<PopulationSystem>()?.Data is { } data
        && Keepers.GetValue(data, _ => []).GetOrAdd(template, id => data.Db.Find(id) is { } record && SquadFactory.IsTemplate(record) && SquadTemplate.From(record).HasShop);

    static void SetHome(World world, Squad squad, TownBuilding? home) => HomeSetter?.Invoke(world, squad, home);

    static void KeepPost(World world, DigWork digs, Cave cave, TownPlan town, Group group, Platoon platoon, Post post)
    {
        if (world.Squads.Find(platoon.SquadId) is not { } squad) return;
        Vector3? shopGoal = null;
        if (cave.IndoorTown && post.Role == Role.Vendor && !Outdoors(post) && world.Buildings.Find(cave.Furniture[post.Lot]) is { } house)
        {
            shopGoal = ShopFloor(world, house, post.At);
            // The game stocks a keeper with a home only from that home's stock containers, and ours has none: the shop has to be made first.
            bool stocked = squad.Shop is not null || !KeepsShop(world, squad.TemplateId);
            if (!stocked && squad.HomeBuilding is not null) SetHome(world, squad, null);
            // The cave saves the lot's construction ID, even when the population loader cannot resolve a mod-built home in the origin town.
            if (stocked && squad.HomeBuilding?.Key != house.Id)
            {
                var lot = town.Lots[post.Lot];
                var spot = shopGoal ?? new Vector3(post.At.X, house.Position.Y, post.At.Y);
                var home = new TownBuilding(house.Id, house.Record, post.Name, house.Position,
                    MathF.Atan2(lot.Facing.X, lot.Facing.Y), post.Name != "bar", post.Name == "bar",
                    [new(HomeSpotKind.Shopkeeper, spot, MathF.Atan2(lot.Facing.X, lot.Facing.Y))]) { RuntimeKey = house.Id };
                SetHome(world, squad, home);
            }
        }
        if (group.Squad != squad.Id)
        {
            group.Squad = squad.Id;
            squad.HomeCentre = post.Role is Role.Patrol or Role.Folk ? town.Center : post.At;
            squad.HomeRadius = post.Role is Role.Patrol or Role.Folk ? cave.Chambered ? cave.Reach * 2 : 550 : 85;
            world.Defer(new SetSquadPackages(squad.Id, [new SquadPackage(0, group.Behavior)]) { Tick = world.Tick + 1 });
        }

        Vector2[] circuit = post.Role != Role.Patrol ? [] : cave.Chambered ? town.Circuit
            : [town.At(-325, 0), town.At(-325, 55), town.At(325, 55), town.At(325, 0), town.At(325, -55), town.At(-325, -55)];
        if (circuit.Length > 0 && (uint)cave.TownPatrolLeg >= circuit.Length) cave.TownPatrolLeg = 0;
        if (circuit.Length > 0 && world.Characters.TryResolveNext(squad.Leader, out int leader)
            && FlatDistance(world.Characters.Next[leader].Position, circuit[cave.TownPatrolLeg]) <= 28)
            cave.TownPatrolLeg = (cave.TownPatrolLeg + 1) % circuit.Length;
        foreach (var (id, cold, at) in Members(world, platoon))
        {
            if (post.Role is Role.Guard or Role.Patrol && (Thieves.Punish(world, cave, id, cold, at) || Defend(world, cave, id, cold, at))) continue;
            if (!CanWalk(cold) || cold.Running?.Row == TaskType.MoveCusOrdered) continue;

            int hour = (int)(world.GameHours * 4);
            Vector2 to = post.At;
            if (post.Role == Role.Patrol) to = circuit[cave.TownPatrolLeg];
            else if (post.Role == Role.Folk) to = Stroll(town, hour / 6 + id.Slot); // on to another hall every hour and a half
            else if (post.Role is Role.Resident or Role.Recruit)
            {
                var lot = town.Lots[post.Lot];
                if ((world.Hour < 7 || world.Hour >= 19 || post.Role == Role.Recruit)
                    && Floor(world, cave, lot.Inward(36)) is { } inside
                    && post.Lot < cave.Furniture.Count && world.Walkability.InteriorNear(inside, 8) == cave.Furniture[post.Lot])
                    to = lot.Inward(36) + (post.Role == Role.Recruit && post.Name == "recruit-2" ? town.Axis * 12 : Vector2.Zero);
                else if (post.Role == Role.Resident && (hour + id.Slot) % 3 == 0)
                    to = lot.Front + lot.Facing * 54 - town.Axis * 24;
            }
            // By day everybody is at their work, a few steps from it.
            if (post.Role is Role.Folk or Role.Resident && Peoples.AtWork(cold.Race?.StringId ?? "", world.Hour, 7, 19) && (hour + id.Slot) % 4 != 0 && Townsfolk.JobOf(world, cave, id) is { } job
                && (job == Job.Scout ? cave.Mouth + cave.Forward * (cave.Setback + 60) : Townsfolk.Workplace(world, cave, job, id.Slot)) is { } work)
            {
                to = work + Vector2.Normalize(town.Center - work + new Vector2(0.01f, 0)) * (24 + id.Slot % 3 * 8);
                digs.AtWork(world, cave, job, id, cold, at, work);
            }
            if (post.Role == Role.Guard && id != squad.Leader) to += new Vector2(-cave.Forward.Y, cave.Forward.X) * 23;
            bool indoorVendor = cave.IndoorTown && post.Role == Role.Vendor && !Outdoors(post);
            if ((indoorVendor ? shopGoal : Floor(world, cave, to)) is { } goal
                && (Vector3.DistanceSquared(at, goal) > (post.Role == Role.Vendor ? 9 * 9 : 16 * 16)
                    || indoorVendor && world.Walkability.InteriorNear(at, 2) != squad.HomeBuilding?.Key))
                world.GiveOrder(id, TaskType.MoveCusOrdered, point: goal);
        }
    }

    const string RoomPost = "room-";

    internal static CharacterCold[] PeopleOfRoom(World world, Cave cave, string mod, int room) =>
        world.Platoons.FindByTag(mod, Tag(cave, RoomPost + room)) is { State: PlatoonState.Loaded } p ? [.. Members(world, p).Select(m => m.Cold)] : [];

    /// They dig by day until their room is open, and live in it from then on.
    static void KeepRoom(World world, Cave cave, TownPlan town, DigWork digs, Group group, Platoon platoon, Dig room)
    {
        if (world.Squads.Find(platoon.SquadId) is not { } squad) return;
        var home = room.Finished ? DigWork.Middle(room) : room.Plan.ToMap(new(-60, 0));
        if (squad.HomeCentre != home || group.Squad != squad.Id)
        {
            group.Squad = squad.Id;
            (squad.HomeCentre, squad.HomeRadius) = (home, room.Finished ? 60 : 85);
            world.Defer(new SetSquadPackages(squad.Id, [new SquadPackage(0, group.Behavior)]) { Tick = world.Tick + 1 });
        }
        if (!room.Finished) digs.Equip(world, cave, [.. Members(world, platoon).Select(m => m.Cold)]);
        int index = 0;
        foreach (var (id, cold, at) in Members(world, platoon))
        {
            int place = index++;
            if (!CanWalk(cold)) continue;
            Vector3? goal;
            if (!room.Finished && Peoples.AtWork(cold.Race?.StringId ?? "", world.Hour, 6, 21) && DigWork.Armed(cold)) goal = digs.SendToRoom(world, room, id, place);
            else if (cold.Running?.Row == TaskType.MoveCusOrdered) continue;
            else if (!room.Finished) goal = Floor(world, cave, home + town.Axis * (place * 22));
            else if (Peoples.AtWork(cold.Race?.StringId ?? "", world.Hour, 7, 19) && TownCouncil.UseOf(cave, room) is RoomUse.Workshop or RoomUse.Study)
            {
                var bench = DigWork.Middle(room, -20, place % 2 == 0 ? 34 : -34); // the people of a workshop work there by day
                goal = world.Walkability.FloorNear(bench.X, bench.Y, room.Floor, 14);
            }
            else if (world.Hour is >= 7 and < 19 && ((int)(world.GameHours * 4) + id.Slot) % 3 != 0) goal = Floor(world, cave, Stroll(town, (int)(world.GameHours * 4) / 6 + id.Slot));
            else
            {
                var spot = DigWork.Middle(room, 14, place % 2 == 0 ? -30 : 30);
                goal = world.Walkability.FloorNear(spot.X, spot.Y, room.Floor, 14);
            }
            if (goal is { } to && Vector3.DistanceSquared(at, to) > 16 * 16) world.GiveOrder(id, TaskType.MoveCusOrdered, point: to);
        }
    }

    static bool Defend(World world, Cave cave, CharacterId guard, CharacterCold cold, Vector3 at)
    {
        if (!CanWalk(cold) || world.SystemOf<CrimeSystem>() is not { } crime) return false;
        var table = world.Characters;
        int suspect = -1;
        float distance = 240 * 240;
        for (int i = 0; i < table.HighWater; i++)
        {
            if (i == guard.Slot || !table.Next[i].Alive
                || table.Cold(i) is not { Medical.Incapacitated: false, Pending: { Code: CrimeCode.Assault or CrimeCode.Terrorism2 } offence } culprit) continue;
            var pos = table.Next[i].Position;
            float d = Vector3.DistanceSquared(at, pos);
            if (d >= distance || !table.TryResolveNext(offence.Victim, out int victim) || !cave.Holds(table.Next[victim].Position)
                || crime.Factions.Lawless(offence.VictimFaction) || crime.Relations.IsHostile(cold.Faction, offence.VictimFaction)
                || crime.Factions.Books(cold.Faction) && crime.Factions.Bandit(offence.VictimFaction)
                || crime.Friendly(cold.Faction, culprit.Faction) && offence.VictimFaction != cold.Faction
                || !world.Walkability.LineOfSight(at, pos)) continue;
            suspect = i;
            distance = d;
        }
        return suspect >= 0 && world.GiveOrder(guard, TaskType.FocusedMeleeAttack, table.IdOf(suspect)).CanRun;
    }

    static bool Traffic(World world, Cave cave, TownPlan town, PopulationSystem population, string mod, int home,
        int owner, (int Faction, Vector3 At)[] players, bool raid, Eye[]? eyes = null)
    {
        string tag = Tag(cave, raid ? Raid : Visit);
        ref double due = ref (raid ? ref cave.TownRaid : ref cave.TownVisit);
        ref double until = ref (raid ? ref cave.TownRaidUntil : ref cave.TownVisitUntil);
        ref int waves = ref (raid ? ref cave.TownRaids : ref cave.TownVisits);
        double now = world.GameHours;
        var party = world.Platoons.FindByTag(mod, tag);
        if (party is null && !cave.IsTown) return false;
        if (party is null && due > now) return false;
        Vector3? exit = Roadside(world, cave, 138);
        Vector2 outside = exit is { } path ? Map(path) : cave.Mouth - cave.Forward * 138;
        Vector2 approach = Roadside(world, cave, 60) is { } entry ? Map(entry) : cave.Mouth;
        if (party is { Dead: false })
        {
            var relations = population.Data.Relations;
            bool wildlife = !raid && town.Identity is { } region && region.Animals.Any(c => c.Template == party.TemplateId);
            if (wildlife && Roadside(world, cave, 320) is { } verge) approach = Map(verge);
            bool leaving = !cave.IsTown || now >= until || (raid
                ? relations.IsTacticalAlly(party.Faction, owner)
                : Hostile(population.Data, party.Faction, owner));
            if (party.State == PlatoonState.Loaded)
            {
                var members = Members(world, party).ToArray();
                bool leaveStragglers = now >= until + 4;
                if (leaving && members.All(m => !m.Cold.InCombat
                    && (!cave.Holds(m.At) && FlatDistance(m.At, cave.Mouth) > 65 || leaveStragglers && !CanWalk(m.Cold))))
                    Release(world, party, mod);
                else
                {
                    var victims = raid && !leaving
                        ? cave.Groups.Select(g => Find(world, mod, g)).OfType<Platoon>()
                            .SelectMany(p => Members(world, p)).Where(m => cave.Holds(m.At) && m.Cold.Medical is { Incapacitated: false }).ToArray()
                        : [];
                    Vector3? target = leaving ? exit : wildlife ? Ground(world, approach)
                        : Floor(world, cave, raid ? town.Center : cave.Chambered ? TownPlan.Street(town.Chambers[Math.Min(3, town.Chambers.Length - 1)])
                            : town.Lots[0].Front + town.Lots[0].Facing * 45);
                    foreach (var m in members)
                    {
                        if (!CanWalk(m.Cold)) continue;
                        // The assault has a town as its objective. The squad keeps its normal faction towards everyone else.
                        // Visitors have no victims, and raiders may have none in sight: MinBy throws on an empty sequence of tuples.
                        var victim = victims.Where(v => Vector3.DistanceSquared(v.At, m.At) < 210 * 210
                            && world.Walkability.LineOfSight(m.At, v.At)).OrderBy(v => Vector3.DistanceSquared(v.At, m.At)).FirstOrDefault();
                        if (victim.Cold is not null && world.GiveOrder(m.Id, TaskType.FocusedMeleeAttack, victim.Id).CanRun) continue;
                        if (target is { } goal && (m.Cold.Running?.Row != TaskType.MoveCusOrdered || leaving && goal != m.Cold.OrderQueue.Front?.Point)
                            && Vector3.DistanceSquared(goal, m.At) > 18 * 18)
                            world.GiveOrder(m.Id, TaskType.MoveCusOrdered, point: goal);
                    }
                }
            }
            else if (party.State == PlatoonState.Unloaded)
            {
                if (leaving && !cave.InPlan(party.Position.X, party.Position.Y)) Release(world, party, mod);
                else
                {
                    Vector2 goal = leaving ? outside : approach;
                    if (party.ModGoal != goal) PopulationSystem.SendPlatoon(world, party.Id, mod, goal);
                }
            }
            return false;
        }
        if (party is not null)
        {
            // Those who came to trade were killed on the way: the next goods do not come either.
            if (!raid && cave.IsTown && (town.Identity is not { } land || land.Animals.All(c => c.Template != party.TemplateId))) cave.Growth.Lost = Math.Min(cave.Growth.Lost + 1, 3);
            Release(world, party, mod);
        }
        if (!cave.IsTown) return false;
        var random = new Random(unchecked(cave.Seed * 31 + waves * 7919 + (raid ? 83737 : 37861)));
        var identity = town.Identity;
        if (due == 0) due = now + Interval();
        if (now < due || cave.Barred(world)) return false;

        var data = population.Data;
        (int Faction, string Model)[] candidates;
        if (!raid)
        {
            candidates = identity is not null && waves % 3 == 0 ? RegionalCrews(identity.Animals, false)
                .Where(c => !Hostile(data, c.Faction, owner)).ToArray() : [];
            if (candidates.Length == 0) candidates = [(data.FactionIndex(Drifters), Traveller)];
            else if (Roadside(world, cave, 320) is { } verge) approach = Map(verge);
        }
        else if (identity is null) candidates = Residents.TownRaiders(world, data, cave, owner);
        else
        {
            candidates = RegionalCrews(identity.Raiders, false);
            if (candidates.Length == 0) candidates = RegionalCrews(identity.Animals, true);
        }
        if (candidates.Length == 0 || !raid && Hostile(data, candidates[0].Faction, owner))
        {
            due = now + 24;
            return false;
        }
        var position = OutsideSpawn(world, cave, players, eyes ?? Eyes(world), new Random(unchecked(cave.Seed ^ (int)world.Tick ^ (raid ? 13 : 23))));
        if (position is not { } at) return false;
        int start = random.Next(candidates.Length);
        for (int i = 0; i < candidates.Length; i++)
        {
            var crew = candidates[(start + i) % candidates.Length];
            if (Spawn(world, population, mod, tag, crew.Faction, crew.Model, home, at,
                raid ? identity is null ? 5 : 2 + 2 * identity.Scale : 1) is not { } made) continue;
            PopulationSystem.SendPlatoon(world, made.Id, mod, approach);
            until = now + (raid ? 18 : 12);
            due = now + Interval();
            waves++;
            return raid;
        }
        return false;

        int Interval() => raid ? (identity is null ? 96 : 144 - 24 * identity.Scale) + random.Next(97) : 18 + random.Next(19);

        (int Faction, string Model)[] RegionalCrews(TownCrew[] choices, bool hostile) => [.. choices
            .Select(c => (Faction: data.FactionIndex(c.Faction), Model: c.Template))
            .Where(c => c.Faction >= 0 && c.Faction != owner && !data.IsPlayerFaction(world, c.Faction)
                && (!raid || !data.Relations.IsTacticalAlly(c.Faction, owner)) && (!hostile || Hostile(data, c.Faction, owner))
                && !Residents.LedByUnique(data, c.Model))]; // a town made before that was looked at may have one on its list
    }

    static bool Hostile(PopulationData data, int a, int b) => a >= 0 && b >= 0
        && (data.Relations.IsHostile(a, b) || data.Relations.IsHostile(b, a));

    static Platoon? Spawn(World world, PopulationSystem population, string mod, string tag, int faction, string template, int home, Vector3 at, int count, string? race = null)
    {
        int id = population.SpawnPlatoon(world, faction, template, home, Map(at), 0, 0, new SpawnOptions { MaxMembers = count, RaceOverrides = race is null ? null : [new(race)] });
        if (world.Platoons.Find(id) is not { } made) return null;
        PopulationSystem.HoldPlatoon(world, id, mod, true);
        made.ModTags[mod] = tag;
        return made;
    }

    /// Those who live there: by name where they have been met, and as many as the place is for where they have not.
    static int People(Cave cave, List<Post> posts)
    {
        var met = new Dictionary<string, int>();
        foreach (var one in cave.Growth.Folk.Values) met[one.Post] = met.GetValueOrDefault(one.Post) + 1;
        return posts.Sum(p => met.TryGetValue(p.Name, out int there) ? there : p.Count);
    }

    /// Those who died while nobody looked are gone with their family. The last one dies there and then, the way the game has people starve.
    static void Starve(World world, Cave cave, PopulationSystem population, string mod, List<Post> families)
    {
        var left = families.Where(f => Townsfolk.Eats(cave, f.Name)).Select(f => cave.Groups.Find(g => g.Tag == Tag(cave, f.Name))).OfType<Group>().Select(g => Find(world, mod, g)).OfType<Platoon>().Where(p => !p.Dead)
            .OrderBy(p => p.State == PlatoonState.Loaded && world.Squads.Find(p.SquadId) is { } s && s.Members.Count > Members(world, p).Count()).ToList(); // a body stays where it lies
        for (int dead = cave.Growth.Deaths - cave.Growth.Buried; dead >= 2 && left.Count > 1; dead -= 2)
        {
            population.DespawnPlatoon(world, left[0].Id);
            left.RemoveAt(0);
        }
        if ((cave.Growth.Deaths - cave.Growth.Buried) % 2 == 1)
            foreach (var platoon in left)
            {
                if (platoon.State != PlatoonState.Loaded || Members(world, platoon).FirstOrDefault(m => m.Cold.Medical is not null && Townsfolk.Appetite(m.Cold.Race?.StringId ?? "") > 0) is not { Cold.Medical: { } body }) continue;
                body.Hunger = -0.1f;
                break;
            }
        cave.Growth.Buried = cave.Growth.Deaths;
    }

    /// They pack up and walk out. Whoever comes back is somebody new.
    /// Nobody who fights for the town has stood for a few checks. Those who are away count as standing.
    static bool Routed(World world, Cave cave, string mod, List<Post> posts)
    {
        bool any = false;
        foreach (var post in posts)
        {
            if (post.Role is not (Role.Guard or Role.Patrol or Role.Leader)) continue;
            if (cave.Groups.Find(g => g.Tag == Tag(cave, post.Name)) is not { } group || Find(world, mod, group) is not { } p) continue;
            any = true;
            if (p.State != PlatoonState.Loaded || Members(world, p).Any(m => m.Cold.Medical is not { Incapacitated: true })) return (cave.Routed = 0) > 0;
        }
        return any && ++cave.Routed >= 4;
    }

    static void Leave(World world, Cave cave, string mod, string post)
    {
        cave.TownPosts.Remove(post);
        Townsfolk.Forget(cave, post);
        string tag = Tag(cave, post);
        if (cave.Groups.Find(g => g.Tag == tag) is not { } group) return;
        if (Find(world, mod, group) is { } platoon)
        {
            if (platoon.State == PlatoonState.Loaded && Roadside(world, cave, 320) is { } road)
                foreach (var m in Members(world, platoon).ToArray())
                    if (CanWalk(m.Cold)) world.GiveOrder(m.Id, TaskType.MoveCusOrdered, point: road);
            Release(world, platoon, mod);
        }
        cave.Groups.Remove(group);
    }

    static void Release(World world, Platoon p, string mod)
    {
        foreach (var m in Members(world, p)) if (m.Cold.CarriedTurret is not null) (m.Cold.CarriedTurret, m.Cold.ModHold) = (null, null);
        PopulationSystem.HoldPlatoon(world, p.Id, mod, false);
        p.ModTags.Remove(mod);
    }

    static string Tag(Cave cave, string role) => cave.Id + Residents.TownTag + role;

    static Platoon? Find(World world, string mod, Group group)
    {
        var p = world.Platoons.Find(group.Platoon);
        if (p is null || p.ModTags.GetValueOrDefault(mod) != group.Tag)
        {
            p = world.Platoons.FindByTag(mod, group.Tag);
            group.Platoon = p?.Id ?? -1;
        }
        return p;
    }

    static bool Living(World world, Platoon? p) => p is { Dead: false }
        && (p.State != PlatoonState.Loaded || Members(world, p).Any());

    internal static bool CanWalk(CharacterCold cold) => !cold.InCombat && !cold.Fleeing && cold.InSomething == HeldState.None
        && cold.CarriedBy.IsNone && cold.Medical is not { Incapacitated: true };

    static IEnumerable<(CharacterId Id, CharacterCold Cold, Vector3 At)> Members(World world, Platoon platoon)
    {
        if (world.Squads.Find(platoon.SquadId) is not { } squad) yield break;
        var table = world.Characters;
        foreach (var id in squad.Members)
            if (table.TryResolveNext(id, out int slot) && table.Next[slot].Alive
                && table.Cold(slot) is { IsPlayer: false, DiedTick: < 0, Medical: not { Dead: true } } cold)
                yield return (id, cold, table.Next[slot].Position);
    }

    /// The slots of everybody of a player, in order.
    internal static IEnumerable<int> PlayersIn(CharacterTable table)
    {
        for (int i = 0; i < table.HighWater; i++)
            if (table.Cold(i) is { IsPlayer: true }) yield return i;
    }

    static (int Faction, Vector3 At)[] Players(World world)
    {
        var table = world.Characters;
        var spots = new List<(int, Vector3)>();
        foreach (int i in PlayersIn(table))
            if (table.Next[i].Alive && table.Cold(i) is { IsPlayer: true, DiedTick: < 0 } cold)
                spots.Add((cold.Faction, table.Next[i].Position));
        return [.. spots];
    }

    static Vector3? IndoorSpawn(World world, Cave cave, TownPlan town, Post post, (int Faction, Vector3 At)[] players, Eye[] eyes)
    {
        if (town.Identity is not null && post.Role == Role.Vendor && !Outdoors(post))
        {
            return world.Buildings.Find(cave.Furniture[post.Lot]) is { } house && ShopFloor(world, house, post.At) is { } inside
                && Hidden(world, cave, inside, players, eyes, false) ? inside : null;
        }
        int start = (int)(Rng.StableHash(post.Name) % (ulong)town.Lots.Length);
        var lots = town.Lots.Skip(start).Concat(town.Lots.Take(start));
        foreach (var point in lots.SelectMany(l => new[] { l.Inward(38), l.Front + l.Facing * 25 }).Prepend(post.At))
        {
            if (Floor(world, cave, point) is not { } floor || Ground(world, point) is not { } ground || MathF.Abs(ground.Y - floor.Y) > 12) continue;
            var edge = point + SquadFactory.Offset(post.Count - 1);
            if (Ground(world, edge) is { } end && (!cave.Holds(end) || !Hidden(world, cave, end, players, eyes, false))) continue;
            if (Hidden(world, cave, ground, players, eyes, false)) return ground;
        }
        return null;
    }

    static Eye[] Eyes(World world)
    {
        if (world.Settings.Server is null)
            return world.View is null && world.ViewPosition is { } position ? [new(position, MedicalTimeBudget.NpcRange)] : [];

        var eyes = new List<Eye>();
        foreach (var seat in world.Players.Seats)
            if (seat.ViewPosition is { } at)
                eyes.Add(new(at, seat.Reach?.Near ?? world.NearRadius));
        return [.. eyes];
    }

    static Vector3? OutsideSpawn(World world, Cave cave, (int Faction, Vector3 At)[] players, Eye[] eyes, Random random)
    {
        float far = Math.Max(OutsideSight, eyes.Select(e => Math.Min(e.Range, 9500)).DefaultIfEmpty().Max());
        if (world.Settings.Server is null && world.View is { } view) far = Math.Max(far, Math.Min(view.NpcRange, 9500));
        for (int i = 0; i < 32; i++)
        {
            float angle = (random.NextSingle() - 0.5f) * MathF.PI;
            float radius = 1050 + i / 31f * (far + 1300) + random.NextSingle() * 550;
            var point = cave.Mouth + Cave.Outward(cave.Forward, angle) * radius;
            if (!cave.InPlan(point.X, point.Y) && Ground(world, point) is { } ground && Hidden(world, cave, ground, players, eyes, true))
                return ground;
        }
        return null;
    }

    // The server receives a view position and reach from each client, without a camera direction.
    static bool Hidden(World world, Cave cave, Vector3 at, (int Faction, Vector3 At)[] players, Eye[] eyes, bool outside)
    {
        if (world.Settings.Server is null && world.View is { } view
            && MedicalClock.OnScreen(view with { NpcRange = view.NpcRange + SpawnBuffer }, at)
            && (outside || !RockBetween(cave, at, view.Eye))) return false;

        foreach (var eye in eyes)
        {
            float reach = eye.Range + SpawnBuffer;
            if (Vector3.DistanceSquared(eye.At, at) <= reach * reach && (outside || !RockBetween(cave, at, eye.At)))
                return false;
        }

        foreach (var player in players)
        {
            float d = Vector3.DistanceSquared(player.At, at);
            if (d < SpawnBuffer * SpawnBuffer) return false;
            if (d >= OutsideSight * OutsideSight) continue;
            if (outside && cave.Holds(player.At) && RockBetween(cave, player.At, at + Vector3.UnitY * 32)
                || !outside && RockBetween(cave, at, player.At + Vector3.UnitY * 32)) continue;
            if (world.Walkability.LineOfSight(player.At, at)) return false;
        }
        return true;
    }

    static bool RockBetween(Cave cave, Vector3 inside, Vector3 eye)
    {
        var from = inside + Vector3.UnitY * 30;
        int steps = Math.Max(1, (int)MathF.Ceiling(Vector3.Distance(from, eye) / 12));
        for (int i = 1; i < steps; i++)
        {
            var p = Vector3.Lerp(from, eye, i / (float)steps);
            if (cave.Inward(p.X, p.Z) <= cave.Setback) return false;
            if (cave.Field(p) < -18) return true;
        }
        return false;
    }

    static Vector3? Roadside(World world, Cave cave, float distance)
    {
        foreach (float angle in RoadAngles)
            if (Ground(world, cave.Mouth + Cave.Outward(cave.Forward, angle) * distance) is { } at
                && !world.Walkability.AwaitsMesh(at.X, at.Z)) return at;
        return null;
    }

    static Vector3? Floor(World world, Cave cave, Vector2 p) => world.Walkability.FloorNear(p.X, p.Y, cave.FloorAt(p.X, p.Y), 14) is { } floor
        && cave.Holds(floor) ? floor : null;
    static Vector3? Ground(World world, Vector2 p) => WalkableSpots.GroundLevel(world.Walkability, p) is { } y ? new(p.X, y, p.Y) : null;
    static Vector2 Map(Vector3 at) => new(at.X, at.Z);
    static float FlatDistance(Vector3 at, Vector2 point) => Vector2.Distance(Map(at), point);

    internal static void Write(Cave cave, BinaryWriter w)
    {
        w.Write(cave.TownPosts.Count);
        foreach (var (name, since) in cave.TownPosts) { w.Write(name); w.Write(since); }
        w.Write(cave.TownVisit); w.Write(cave.TownVisitUntil); w.Write(cave.TownVisits);
        w.Write(cave.TownRaid); w.Write(cave.TownRaidUntil); w.Write(cave.TownRaids);
        w.Write(cave.EmptyChecks); w.Write(cave.TownPatrolLeg);
    }

    internal static void Read(Cave cave, BinaryReader r)
    {
        int posts = r.ReadInt32();
        if (posts is < 0 or > MaxPosts) throw new InvalidDataException("Invalid underground town post count");
        for (int n = 0; n < posts; n++)
            if (!cave.TownPosts.TryAdd(r.ReadString(), r.ReadDouble()))
                throw new InvalidDataException("Duplicate underground town post");
        cave.TownVisit = r.ReadDouble(); cave.TownVisitUntil = r.ReadDouble(); cave.TownVisits = r.ReadInt32();
        cave.TownRaid = r.ReadDouble(); cave.TownRaidUntil = r.ReadDouble(); cave.TownRaids = r.ReadInt32();
        cave.EmptyChecks = r.ReadInt32(); cave.TownPatrolLeg = r.ReadInt32();
    }

    internal static void Hash(Cave cave, ref StateHasher h)
    {
        h.Add(cave.Populated ? 1 : 0);
        h.Add(cave.ClearedAt);
        h.Add(cave.EmptyChecks);
        h.Add(cave.TownPatrolLeg);
        h.Add(cave.TownPosts.Count);
        foreach (var (name, since) in cave.TownPosts) { h.Add(Rng.StableHash(name)); h.Add(since); }
        h.Add(cave.TownVisit); h.Add(cave.TownVisitUntil); h.Add(cave.TownVisits);
        h.Add(cave.TownRaid); h.Add(cave.TownRaidUntil); h.Add(cave.TownRaids);
    }
}
