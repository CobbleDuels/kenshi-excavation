using System.Numerics;

namespace Excavation;

enum TownSize : byte { Hamlet, Town, City }
enum TownUse : byte { Home, Shop, Bar, Tower }

sealed partial record TownPlan
{
    internal TownIdentity? Identity { get; init; }

    internal static IEnumerable<int> FitRegional(Cave cave, TownRegion region, int wanted)
    {
        var rooms = cave.Segments.Where(t => t.WidthA >= ChamberWidth).ToArray();
        var size = rooms.Length >= 7 ? TownSize.City : rooms.Length >= 4 ? TownSize.Town : TownSize.Hamlet;
        var square = rooms[0];
        var side = Vector2.Normalize(square.B - square.A);
        var axis = new Vector2(side.Y, -side.X);
        int hand = (cave.Seed & 1) == 0 ? 1 : -1;
        var slots = size switch
        {
            TownSize.City => new[] { (0, hand, TownUse.Bar), (0, -hand, TownUse.Tower), (1, hand, TownUse.Shop), (2, hand, TownUse.Shop) },
            TownSize.Town => [(0, hand, TownUse.Shop), (0, -hand, TownUse.Home),
                (1, hand, rooms.Length >= 5 ? TownUse.Shop : TownUse.Home), (2, hand, TownUse.Home)],
            _ => rooms.Length == 2 ? [(0, hand, TownUse.Shop), (1, hand, TownUse.Home)]
                : [(0, hand, TownUse.Shop), (1, hand, TownUse.Home), (2, hand, TownUse.Home)],
        };
        // Keep houses and businesses in one palette. The compact tower can serve any palette
        // whose surface towers need more headroom than the square can supply.
        foreach (var (palette, style) in new[] { (region.Buildings, region.Style), (region.FactionBuildings, region.FactionStyle), (null, "Fallback") })
        {
            if (palette is { Length: 0 } || palette == region.FactionBuildings && palette.SequenceEqual(region.Buildings)) continue;
            var dice = new Random(unchecked(cave.Seed * 43 + 11));
            var lots = new List<Lot>(slots.Length);
            var posts = new List<TownLotUse>(slots.Length);
            foreach (var (room, bank, use) in slots)
            {
                int before = lots.Count;
                string[] vendors = use == TownUse.Bar
                    ? region.Bars.Length > 0 ? region.Bars : region.Shops
                    : region.Shops.Length > 0 ? region.Shops : region.Bars;
                var choices = palette ?? Fallback(use, room);
                var ordered = choices.Select(b => (Building: b, Order: dice.Next()))
                    .OrderBy(b => use == TownUse.Bar ? !b.Building.Bar : use == TownUse.Shop && !b.Building.Shop)
                    .ThenBy(b => lots.Any(l => l.Record == b.Building.Record)).ThenBy(b => b.Order)
                    .Select(b => b.Building).DistinctBy(b => b.Record);
                if (use == TownUse.Tower && palette is not null && !palette.Any(b => b.Record == Tallhouse))
                    ordered = ordered.Concat(Fallback(use, room));
                foreach (var building in ordered)
                {
                    string record = building.Record;
                    var assets = Halls.TownLot(record);
                    while (!assets.IsCompleted) yield return Generator.TownWorkPerTick;
                    if (!assets.IsCompletedSuccessfully || assets.Result.Size is not { Hull.Length: >= 3 } dimensions
                        || use == TownUse.Tower && dimensions.YMax < 128) continue;
                    bool placed = false;
                    foreach (var door in assets.Result.Doors)
                    {
                        var outward = new Vector2(door.Outward.X, door.Outward.Z);
                        if (door.HalfWidth <= 0 || outward.LengthSquared() < 0.5f || MathF.Abs(door.Foot) > 12) continue;
                        var street = Street(rooms[room]);
                        var facing = -bank * side;
                        var spin = Quaternion.CreateFromAxisAngle(Vector3.UnitY, Heading(facing) - Heading(outward));
                        var turnedDoor = Turn(new(door.Centre.X, door.Centre.Z), spin);
                        var min = new Vector2(float.MaxValue);
                        var max = new Vector2(float.MinValue);
                        foreach (var edge in dimensions.Hull)
                        {
                            var p = Turn(edge, spin);
                            var local = new Vector2(Vector2.Dot(p, axis), Vector2.Dot(p, side));
                            min = Vector2.Min(min, local);
                            max = Vector2.Max(max, local);
                        }
                        float front = bank > 0 ? min.Y : -max.Y;
                        float frontage = room == 0 ? 73 : 51;
                        foreach (float inset in palette is null ? new[] { 0f } : new[] { 0f, 12f, 24f })
                        {
                            float edge = frontage - inset;
                            var offset = new Vector2(-Vector2.Dot(turnedDoor, axis), bank * (edge - front));
                            var pos = street + axis * offset.X + side * offset.Y;
                            var threshold = pos + turnedDoor;
                            var lot = new Lot(record, new(pos.X, rooms[room].FloorA, pos.Y), spin, threshold, facing,
                                street - facing * edge, min, max, dimensions.YMax, axis);
                            if (Vector2.Dot(street - threshold, facing) < 18 || !Enumerable.Range(0, 9).All(i =>
                            {
                                var p = lot.Door + facing * (i * 4);
                                return cave.LotColumn(p, lot.Position.Y, 16);
                            })) continue;
                            bool free = true;
                            foreach (bool clear in LotRows(cave, lot))
                            {
                                yield return 1;
                                if (!clear) { free = false; break; }
                            }
                            if (!free) continue;
                            string template = use switch
                            {
                                TownUse.Shop => Vendor(lots.Count % 2 == 0 ? Residents.TownShop : TownLife.Supplies),
                                TownUse.Bar => Vendor(TownLife.Bar),
                                TownUse.Tower => Pick(region.Guards, Pick(region.Residents, Residents.TownGuards)),
                                _ => Pick(region.Residents, Pick(region.Guards, Residents.TownFolk)),
                            };
                            lots.Add(lot);
                            posts.Add(new(use, template));
                            placed = true;
                            break;
                        }
                        if (placed) break;

                        string Vendor(string otherwise)
                        {
                            var unused = vendors.Where(v => !posts.Any(p => p.Template == v)).ToArray();
                            var pool = unused.Length == 0 ? vendors : unused;
                            return pool.Contains(building.Vendor, StringComparer.Ordinal) ? building.Vendor : Pick(pool, otherwise);
                        }
                    }
                    if (placed) break;
                    yield return 1;
                }
                if (lots.Count == before) break;
            }
            if (lots.Count != slots.Length) continue;
            // More homes on the square of the larger towns, wherever one fits beside what stands there.
            if (size != TownSize.Hamlet)
                foreach (int work in MoreHomes(palette ?? Fallback(TownUse.Home, 1), size == TownSize.City ? 4 : 2)) yield return work;
            var guard = Pick(region.Guards, Pick(region.Residents, Residents.TownGuards));
            string[] names = ["Hollow", "Passage", "Well", "Bend", "Lantern", "Burrow", "Gate", "Steps", "Hearth", "Crossing", "Vault", "Court"];
            string[] namesOf = ["Hidden", "Low", "Quiet", "Deep", "Lost", "Still", "Sunken", "Twisted"];
            byte[] sideUses = [3, 4, 5, 6];
            dice.Shuffle(sideUses);
            byte[] uses = [0, 1, .. (rooms.Length > 2 ? new byte[] { 2 } : []), .. sideUses.Take(Math.Max(0, rooms.Length - 3))];
            var identity = new TownIdentity(size, region.Id, region.Ambience, region.Faction, region.Market,
                style, TownPlaces.IsPlaced(cave.Seed) ? TownPlaces.NameOf(cave.Seed) : $"{region.Name} {namesOf[dice.Next(namesOf.Length)]} {names[dice.Next(names.Length)]}", guard,
                [.. posts], uses, region.Raiders, region.Animals, wanted);
            var plan = RegionalPlan(cave, identity, [.. lots], []);
            var lamps = new List<Vector2>();
            float interval = (size switch { TownSize.Hamlet => 210, TownSize.Town => 176, _ => 158 }) + dice.Next(-10, 11);
            int maxPassageLamps = size switch { TownSize.Hamlet => 8, TownSize.Town => 15, _ => 19 };
            float since = interval / 2;
            foreach (var t in cave.Segments.TakeWhile(t => t.WidthA < ChamberWidth))
            {
                if (lamps.Count == maxPassageLamps) break;
                float length = Vector2.Distance(t.A, t.B);
                since += length;
                if (since < interval || length < 15) continue;
                var p = (t.A + t.B) / 2;
                if (cave.Inward(p.X, p.Y) < cave.Setback + 35) continue;
                var direction = (t.B - t.A) / length;
                p += new Vector2(-direction.Y, direction.X) * (hand * (lamps.Count % 2 == 0 ? 27 : -27));
                if (cave.Clearance(p.X, p.Y) < 13 || InWay(cave, p, 8) || lots.Any(l => NearLot(l, p, 12))
                    || lamps.Any(l => Vector2.DistanceSquared(l, p) < 125 * 125)) continue;
                lamps.Add(p);
                since = 0;
            }
            cave.Town = plan with { Lamps = [.. lamps] };
            yield break;

            IEnumerable<int> MoreHomes(TownRegion.BuildingChoice[] choices, int most)
            {
                var street = Street(square);
                foreach (string record in choices.Where(b => !b.Bar && !b.Shop).Concat(Fallback(TownUse.Home, 1)).Select(b => b.Record).Distinct())
                {
                    var assets = Halls.TownLot(record);
                    while (!assets.IsCompleted) yield return Generator.TownWorkPerTick;
                    if (!assets.IsCompletedSuccessfully || assets.Result.Size is not { Hull.Length: >= 3 } dimensions || assets.Result.Doors.Length == 0) continue;
                    var door = assets.Result.Doors[0];
                    var outward = new Vector2(door.Outward.X, door.Outward.Z);
                    if (door.HalfWidth <= 0 || outward.LengthSquared() < 0.5f || MathF.Abs(door.Foot) > 12) continue;
                    foreach (int bank in new[] { hand, -hand })
                        foreach (var (along, frontage) in HomeSpots)
                        {
                            if (lots.Count >= slots.Length + most) yield break;
                            var facing = -bank * side;
                            var spin = Quaternion.CreateFromAxisAngle(Vector3.UnitY, Heading(facing) - Heading(outward));
                            var turnedDoor = Turn(new(door.Centre.X, door.Centre.Z), spin);
                            var local = dimensions.Hull.Select(edge => Turn(edge, spin)).Select(p => new Vector2(Vector2.Dot(p, axis), Vector2.Dot(p, side))).ToArray();
                            Vector2 min = local.Aggregate(Vector2.Min), max = local.Aggregate(Vector2.Max);
                            var from = street + axis * along;
                            var pos = from + axis * -Vector2.Dot(turnedDoor, axis) + side * (bank * (frontage - (bank > 0 ? min.Y : -max.Y)));
                            var lot = new Lot(record, new(pos.X, square.FloorA, pos.Y), spin, pos + turnedDoor, facing, from - facing * frontage, min, max, dimensions.YMax, axis);
                            if (lots.Any(l => MathF.Abs(l.Position.Y - lot.Position.Y) < 1 && Meet(l, lot, Way))) continue;
                            bool free = true;
                            foreach (bool clear in LotRows(cave, lot))
                            {
                                yield return 1;
                                if (!clear) { free = false; break; }
                            }
                            if (!free) continue;
                            lots.Add(lot);
                            posts.Add(new(TownUse.Home, Pick(region.Residents, Residents.TownFolk)));
                        }
                }
            }

            bool Meet(Lot a, Lot b, float way)
            {
                var apart = new Vector2(b.Position.X - a.Position.X, b.Position.Z - a.Position.Z);
                var d = new Vector2(Vector2.Dot(apart, axis), Vector2.Dot(apart, side));
                return a.Min.X - way < b.Max.X + d.X && a.Max.X + way > b.Min.X + d.X && a.Min.Y - way < b.Max.Y + d.Y && a.Max.Y + way > b.Min.Y + d.Y;
            }

            string Pick(string[] pool, string otherwise) => pool.Length == 0 ? otherwise : pool[dice.Next(pool.Length)];
        }
    }

    /// Along the square and away from the middle of its street: close to the buildings that stand there first.
    static readonly (float Along, float Frontage)[] HomeSpots = [.. new[] { 73f, 49f }.SelectMany(front => Enumerable.Range(0, 9)
        .SelectMany(i => new[] { (90f + 10 * i, front), (-90f - 10 * i, front) }))];

    internal static TownPlan RegionalPlan(Cave cave, TownIdentity identity, Lot[] lots, Vector2[] lamps)
    {
        var rooms = cave.Segments.Where(s => s.WidthA >= ChamberWidth).ToArray();
        var square = rooms[0];
        var side = Vector2.Normalize(square.B - square.A);
        var patrol = rooms.Select(Street).ToArray();
        return new(Street(square), new(side.Y, -side.X), lots)
        {
            Identity = identity, Chambers = rooms, Lamps = lamps,
            Circuit = [.. patrol, .. patrol.Skip(1).SkipLast(1).Reverse()],
        };
    }

    static TownRegion.BuildingChoice[] Fallback(TownUse use, int room)
    {
        string[] records = use switch
        {
            TownUse.Tower => [Tallhouse],
            TownUse.Bar => [Saloon],
            TownUse.Shop when room > 0 => [Houses[1][1]],
            _ when room == 0 => [Houses[1][1], Houses[0][1], Saloon],
            _ => [Houses[1][1], Houses[0][1]],
        };
        return [.. records.Select(r => new TownRegion.BuildingChoice(r, false, false, ""))];
    }
}

readonly record struct TownLotUse(TownUse Use, string Template);

sealed record TownIdentity(TownSize Size, string Region, int Ambience, string Faction, string Market, string Style, string Name,
    string Guard, TownLotUse[] Posts, byte[] RoomUses, TownCrew[] Raiders, TownCrew[] Animals, int RequestedRooms)
{
    internal int Scale => (int)Size;
}
