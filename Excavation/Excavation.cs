using System.Reflection;
using System.Numerics;
using Meitou.Data.Gameplay;
using Meitou.Data.World;
using Meitou.Modding;
using Meitou.Simulation;

namespace Excavation;

public sealed class DigSettings
{
    [Setting("Digging speed", Hint = "1 is meant to hurt: a tunnel takes one untrained digger most of a day.", Min = 0.25, Max = 20, Step = 0.25)]
    public float Speed { get; set; } = 1;

    [Setting("Hunger while digging", Hint = "How many times faster someone gets hungry while swinging the pickaxe.", Min = 1, Max = 20, Step = 1)]
    public float Hunger { get; set; } = 8;

    [Setting("Pickaxe wear", Hint = "At 1 a new pickaxe lasts about two tunnels in untrained hands. 0: it never breaks.", Min = 0, Max = 5, Step = 0.25)]
    public float Wear { get; set; } = 1;

    [Setting("Stone from digging", Hint = "At 1 a tunnel leaves about 15 Raw Stone on the floor. 0: only rubble.", Min = 0, Max = 5, Step = 0.25)]
    public float Stone { get; set; } = 1;

    [Setting("Digging sounds", Hint = "Volume of pickaxe strikes and cave residents. 0: off.", Min = 0, Max = 1, Step = 0.05)]
    public float Sound { get; set; } = 1;

    [Setting("Cave sounds", Hint = "Volume of what a cave sounds like: drops, wind, settling stone. 0: off.", Min = 0, Max = 1, Step = 0.05)]
    public float CaveSound { get; set; } = 1;

    [Setting("Cave darkness", Hint = "How dark the corners and the depths of caves get. 0: evenly lit.", Min = 0, Max = 1.4, Step = 0.1)]
    public float Darkness { get; set; } = 1;

    [Setting("Days until a cave changes hands", Hint = "How long a cleared cave usually stays empty before people or animals of the region move in. Rivals take longer to fight over an occupied one. 0: caves never change and towns of players are never attacked.", Min = 0, Max = 30, Step = 0.5)]
    public float Retake { get; set; } = 3;

    [Setting("Days between rumours of towns", Hint = "How often travelers and people in bars tell a faction of an underground town it has not found. 0: never.", Min = 0, Max = 15, Step = 0.05)]
    public float Rumours { get; set; } = 1.5f;

    [Setting("Ask about underground towns", Hint = "Show \"Heard of any towns under the ground?\" when talking to people. Off: hide the reply.")]
    public bool AskRumours { get; set; } = true;

    [Setting("Thieves in underground towns", Hint = "How often residents go for a purse or a bag, most of all in dangerous towns. 0: never.", Min = 0, Max = 30, Step = 0.5)]
    public float Thieves { get; set; } = 1;

    [Setting("Days between guides to towns", Hint = "How often somebody born in an underground town offers to lead you there. 0: never.", Min = 0, Max = 30, Step = 0.05)]
    public float Guides { get; set; } = 5;

    [Setting("Guides who lie (%)", Hint = "How many of the guides never saw a town and lead you into a trap in a cave nearby. You can call them out on the way, but some honest ones talk like scoundrels too: ask what they know. 0: all are honest.", Min = 0, Max = 100, Step = 5)]
    public float Liars { get; set; } = 25;

    [Setting("Towns grow", Hint = "The people of underground towns dig new rooms and move into them. You can help them dig. Off: towns stay as they are.")]
    public bool TownGrowth { get; set; } = true;

    [Setting("Rock closes around buildings", Hint = "A building placed on a slope too steep for it is set into the rock, which changes the land around it. Off: it cannot be placed there. Buildings already set into the rock stay as they are.")]
    public bool Slopes { get; set; } = true;

    [Setting("Breaching", Hint = "Allow tunnels into an enemy clan at war while its players are online.")]
    public bool Breaching { get; set; } = true;
}

/// Digs the terrain the cursor points at. 10 units = 1 meter; the terrain has a point every 18 units.
/// Each dig is its own TerrainPatch, which the game keeps in the save; undo removes the last one.
public sealed class Excavation : IMod, IModDataPhase
{
    const float HoursPerSecond = 11f / 1200; // game clock

    ModContext _c = null!;
    readonly DigSettings _settings = new();
    DigSound _sound = null!;
    CaveSound _caveSound = null!;
    FloorView _floors = null!;
    WorldSnapshot _snapshot = null!;
    Func<int, bool>? _hallShare;
    Action<Vector3>? _splash;
    volatile DigWork? _digWork; // the one of the loaded world
    volatile DigLayouts? _layout;
    DigActivity? _activity;
    DigOptions? _options;
    int _faction = -1;
    int _world = -1;
    IReadOnlyDictionary<int, Cave> _residents = new Dictionary<int, Cave>();
    DigActivity? _residentActivity;
    DigLayouts? _residentLayout;
    readonly List<Hologram.Figure> _figures = [];
    string? _pointed;
    string? _filling; // the finished dig X was pressed on once
    int _warned, _known; // how often the player was told of what this version of the game lacks, and of how much
    readonly HashSet<int> _enemies = []; // factions at war with the player's

    public void EditData(ModDataContext data)
    {
        Pickaxe.StockShops(data);
        TownGuides.AddTalk(data);
        Settlers.AddFactions(data);
        Boulders.Add(data);
    }

    public void Initialize(ModContext c)
    {
        _c = c;
        Hooks.Part(c, "Words", () => Words.Install(c));
        c.AddSettings(_settings);
        _sound = new(c.Streams);
        _caveSound = new(c.Streams);
        _floors = new(c);
        var job = DigWork.RegisterJob(c);
        var anchor = SystemAnchor.AfterPart(StandardParts.Combat);
        Net.Install(c);
        Hooks.Part(c, "Halls", () => Halls.Prepare(c));
        c.AddSystem("town-places", _ => new TownPlaces(c.Terrain), anchor);
        c.AddSystem("digs", _ =>
        {
            Surface.Look();
            FiefdomLink.Offer(job);
            return _digWork = new DigWork(c.Id, _settings, c.Terrain, job);
        }, anchor);
        c.AddSystem("chests", _ => new Chests(c.Id), anchor);
        c.AddSystem("guests", _ => new CaveGuests(c.Id), anchor);
        c.AddSystem("taken", _ => new TakenCaves(), anchor);
        c.AddSystem("dig-activity", _ => new DigActivitySource(), anchor);
        c.AddSystem("bare-hands", _ => new BareHandsSource(), anchor);
        c.RegisterSnapshotExtra("bare-hands", BareHandsSource.Codec);
        c.AddSystem("dig-options", _ => new DigOptionsSource(), anchor);
        c.AddSystem("breaches", _ => new BreachSource(), anchor);
        Hooks.Part(c, "Ore", () => Ore.Install(c));
        Hooks.Part(c, "Boulders", () => Boulders.Install(c));
        Hooks.Part(c, "Rumours", () => Rumours.Install(c, _settings));
        Hooks.Part(c, "TownGuides", () => TownGuides.Install(c, _settings));
        c.AddSystem("town-thieves", _ => new Thieves(c.Id, _settings), anchor);
        c.AddSystem("factions", _ => new FactionNumbers(c.Id), anchor); // after all that keep a faction
        Hooks.Part(c, "Handover", () => Handover.Install(c));
        Hooks.Part(c, "DigMode", () => DigMode.Install(c));
        Hooks.Part(c, "Guide", () => Guide.Install(c));
        Hooks.Part(c, "Pickaxe", () => Pickaxe.Install(c));
        c.AddItemUse(Pickaxe.Item, use => _digWork?.Repair(use) ?? false);
        c.AddSystem("shelter", _ => new RockShelter(), anchor);
        Hooks.Part(c, "Indoors", () => Indoors.Install(c));
        Hooks.Part(c, "CaveMap", () => c.AddUi(new CaveMap()));
        Hooks.Part(c, "BreachMap", () => c.AddUi(new BreachMap()));
        Hooks.Part(c, "CaveView", () => CaveView.Install(c));
        Hooks.Part(c, "TownGround", () => TownGround.Install(c, () => _layout, () => _activity));
        Hooks.Part(c, "NavigationSync", () => NavigationSync.Install(c));
        Hooks.Part(c, "Vehicles", () => Vehicles.Install(c));
        Surface.Install(c);
        Hooks.Part(c, "TownStock", () => TownStock.Install(c));
        Hooks.Part(c, "Hologram", () => Hologram.Install(c));
        Hooks.Part(c, "Stones", () => Stones.Install(c, () => _digWork?.PublishedDigs ?? _layout?.Digs ?? []));
        c.AddFrame(Frame);
    }

    #region Aim

    object? _aimed;
    Target? _target;
    int[] _aimOwners = [];

    bool Hidden(int owner) => _options?.Breaching == true && _enemies.Contains(owner);

    IEnumerable<(string Id, int Owner)> CaveOwners => _options?.Survey.Where(c => c.Owner >= 0).Select(c => (c.Id, c.Owner)) ?? [];

    bool IsOpen(Vector2 p, DigView? except = null) => Digs.Any(o => o != except && !Hidden(o.Owner) && o.IsOpenAt(p));

    bool IsLoose(DigView o) => o.Plan.Link > 0 && !IsOpen(o.Plan.Access, o) && !OpenDigs.Any(n => n != o && n.Covers(o.Plan.Access, 0));

    (DigView Neighbor, Vector2 Point)? Snap(WorldSnapshot snapshot, (Vector3 Origin, Vector3 Heading) ray)
    {
        if (DigMode.Tool == Tool.Ramp || ray.Heading.Y >= -1e-3f) return null;
        (DigView Neighbor, Vector2 Point, float Distance)? best = null;
        bool level = DigMode.Level != 0;
        var (fresh, reach) = level ? (Shape.Stairs(Levels.Shortest, Levels.Widths[DigMode.Turn]), Levels.Range) : (DigMode.Shape, Snapping.Range);
        foreach (var o in Digs)
        {
            if (o.IsRamp || DigMode.Tool == Tool.Down && !o.Downward || level && o.Downward || !Share(snapshot, o.Owner)) continue;
            if (Snapping.OnFloor(o, ray.Origin, ray.Heading) is not { } spot || Vector2.Distance(spot, o.Plan.Origin) > o.Plan.Shape.Reach + reach) continue;
            if ((level ? Snapping.Find(o, spot, fresh, Planner.ToGrid, reach) : Snapping.Find(o, spot, fresh, Planner.ToGrid)) is { } e && (best is not { } m || e.Distance < m.Distance))
                best = (o, spot, e.Distance);
        }
        return best is { } found ? (found.Neighbor, found.Point) : null;
    }

    bool Share(WorldSnapshot snapshot, int owner) => owner == _faction
        || snapshot.Treaties.Any(t => t.Treaty == FactionTreaty.Allied
            && (t.First == owner && t.Second == _faction || t.Second == owner && t.First == _faction))
        || snapshot.Coalitions.Any(c => c.Members.Contains(owner) && c.Members.Contains(_faction));

    /// The preview under the cursor, and the click.
    void AimAndPlace(ModFrame frame, List<Hologram.Figure> figures)
    {
        bool clicked = DigMode.Clicked;
        DigMode.Clicked = false;
        DigMode.OverFriend = frame.Hovered is { } who && frame.Snapshot.Characters.Any(p => p.Id == who && p.Faction == _faction && p.IsPlayer);
        DigMode.Aim = ("", false);
        SendButtons();

        bool cancel = DigMode.Cancel, send = DigMode.Send, drop = DigMode.DropPlans;
        bool give = DigMode.Give, answer = DigMode.Answer;
        DigMode.Cancel = DigMode.DropPlans = DigMode.Send = DigMode.Give = DigMode.Answer = false;
        _pointed = null;
        if (frame.ModalOpen) return;
        if (answer) Hooks.Run(Giving, () => AnswerOffer(frame));
        if (drop) _c.Enqueue(new DropPlans { Tick = 0 });
        if (send) Send(frame, null);
        var ray = frame.Ray(frame.Pointer);
        var at = PointAt(frame, ray, _enemies.Count > 0);
        bool below = false;
        if (give) Hooks.Run(Giving, () => AskToGive(frame, ray, at));
        if (!cancel && Defend(frame, at, clicked)) return;
        bool free = frame.Ctrl, ramp = DigMode.Tool == Tool.Ramp, down = DigMode.Tool == Tool.Down;
        DigView? under = null;
        if (!free || cancel)
        {
            // Pointing at the floor picks the piece; pointing at the wall snaps another one to it.
            if (ray is { } r)
                under = (cancel ? OpenDigs : OpenDigs.Concat(TownDigs)).Where(o => !o.IsRamp && Snapping.OnFloor(o, r.Origin, r.Direction) is { } p && o.Plan.Contains(p.X, p.Y)
                    && (cancel || Snapping.Find(o, p, DigMode.Shape, q => q) is not { Distance: < 16 })).MaxBy(o => o.Floor);
            if (at is { } ground) under ??= OpenDigs.FirstOrDefault(o => (o.IsRamp || o.Downward) && o.Covers(new(ground.X, ground.Z), 0));
        }
        if (cancel)
        {
            under ??= Dug(ray, at);
            if (under is null) frame.Notify("Point at a dig of your faction to cancel it or fill it in", error: true);
            else if (under.Finished && _filling != under.Id) frame.Notify($"{under.Name}: press X again to fill it in for good");
            else _c.Enqueue(new GiveUpDig(under.Id) { Tick = 0 });
            _filling = under is { Finished: true } && _filling != under.Id ? under.Id : null;
            (under, _target, _aimed) = (null, null, null);
        }

        int people = frame.Selected.Count;
        // One level down from the floor of a room is a room under it; from a wall it is a room past the stairs.
        var upper = cancel || free || DigMode.Level >= 0 || at is not { } hit ? null : Digs.FirstOrDefault(d => d is { Finished: true, Below: null, IsRamp: false, Downward: false, Breach: null, Plan.Shape.IsStairs: false }
            && d.Owner == _faction && MathF.Abs(hit.Y - d.Floor) < 5 && d.Plan.Contains(hit.X, hit.Z));
        if (upper is not null) (below, down, under) = (true, true, null);
        if (under is not null)
        {
            PointAtPiece(frame, under, people, clicked);
            return;
        }

        var snapshot = frame.Snapshot;
        var characters = snapshot.Characters.Where(c => c.IsPlayer && c.Faction == _faction && !c.Down && c.Body is not { Dead: true });
        var character = people == 0 ? null : characters.FirstOrDefault(p => p.Id == frame.Selected[0]);
        if (ramp && character is null)
        {
            DigMode.Aim = ("Select the person the ramp starts from", true);
            return;
        }

        var snap = free || below || ray is not { } cursor ? null : Snap(snapshot, cursor);
        if (snap is null && at is null && !below)
        {
            DigMode.Aim = ("Point at the ground or a rock wall", false);
            return;
        }
        if (snap is null && DigMode.Level != 0 && !below)
        {
            DigMode.Aim = ("Point past a wall of your base to reach another level", true);
            return;
        }
        Vector2 point = snap?.Point ?? new(at!.Value.X, at.Value.Z);
        var neighbor = upper ?? snap?.Neighbor;
        var near = character ?? characters.MinBy(p => Vector2.DistanceSquared(new(p.Position.X, p.Position.Z), point));
        if (near is null || Vector2.Distance(new(near.Position.X, near.Position.Z), point) > Planner.MaxReach)
        {
            DigMode.Aim = ($"Bring someone you can command within {Planner.MaxReach / 10:0} m of the dig", true);
            return;
        }
        if (!Planner.InWorld(point))
        {
            DigMode.Aim = ("Too close to the edge of the map", true);
            return;
        }
        if (UpdateTarget(snapshot, near.Position, point, neighbor, below) is not { } aim) return;
        // Treaties can change without the cursor or the ground moving.
        if (_aimOwners.Any(owner => !Share(snapshot, owner) && !Hidden(owner))) aim = aim with { Dig = null, Reason = DigWork.Foreign };

        if (aim.Dig is { } dig)
        {
            float volume = dig.Volume + (aim.Way?.Volume ?? 0), hours = volume / ((_options?.Speed ?? 1) * Math.Max(people, 1)) * HoursPerSecond;
            string dimensions = dig.IsRamp ? FormattableString.Invariant($"{dig.Plan.Shape.End / 10:0} m long, {MathF.Atan(MathF.Abs(dig.Rise)) * 180 / MathF.PI:0}°") : dig.Plan.Shape.Dimensions;
            if (dig.Plan.Shape.IsStairs) dimensions += FormattableString.Invariant($", {(dig.Rise < 0 ? "down" : "up")} to your dig at {Levels.Degrees(dig.Plan.Shape.End, dig.Rise):0}°");
            DigMode.Aim = (FormattableString.Invariant($"{dig.Name}, {dimensions}{Reached(aim.Way)}{(aim.Neighbor is { } v ? $", joined to {v.Name}" : "")}: {volume:#,0} m3, up to {DigMode.Hours(hours)} for {PeopleCount(Math.Max(people, 1))}{Wears(volume)}"), false);
        }
        else DigMode.Aim = (aim.Reason!, true);

        var color = aim.Dig is null ? Hologram.Red : Hologram.Blue;
        if (aim.Dig?.Below is { } link)
            AddRamp(figures, aim.Plan, aim.Floor, link, color, 1);
        figures.Insert(0, (ramp ? Hologram.Ramp(aim.Plan, aim.Floor, aim.Rise, 0, color, 1)
            : down ? Hologram.From(aim.Plan, aim.Floor, below ? aim.Floor + FloorLink.Depth - 4 : aim.Dig?.Top ?? aim.Floor + 60, color, 1, 1)
            : Hologram.From(new Tunnel((aim.Dig?.Plan ?? aim.Plan), aim.Floor, 0, Ramp: Levels.Slope(aim.Plan, aim.Floor, aim.Rise)), DrawStart(aim.Plan), color, 1, 1)) with { Pulse = 1 });
        if (aim.Stairs is { } way) figures.Insert(1, Hologram.From(way, DrawStart(way.Plan), color, 1, 1) with { Pulse = 1 });
        if (!clicked) return;
        if (aim.Dig is null)
        {
            frame.Notify(aim.Reason!, error: true);
            return;
        }
        _c.Enqueue(new PlanDig(DigMode.Tool, (byte)DigMode.Index, (byte)(DigMode.Scale * 4), point,
            character?.Id ?? CharacterId.None, neighbor?.Id,
            DigMode.CanRaise ? (byte)DigMode.Roof : (byte)0, (byte)DigMode.Turn, below ? PlanDig.Under : neighbor is null ? (sbyte)0 : (sbyte)DigMode.Level) { Tick = 0 });
        (_target, _aimed) = (null, null);
    }

    /// The ground under the cursor. In a war the game's own answer could tell where the enemy dug.
    static Vector3? PointAt(ModFrame frame, (Vector3 Origin, Vector3 Direction)? ray, bool war)
    {
        if (war && ray is { } r && Hooks.Run("aim in a war", ((Vector3?)null, false), () => (CaveView.AimPoint(r.Origin, r.Direction), true)) is (var at, true)) return at;
        return frame.MovePoint(frame.Pointer);
    }

    /// Undo and closing the caves, pressed since the last frame.
    void SendButtons()
    {
        if (DigMode.Undo)
        {
            DigMode.Undo = false;
            _c.Enqueue(new CancelDig { Tick = 0 });
            _target = null;
        }
        if (DigMode.CloseCaves)
        {
            DigMode.CloseCaves = false;
            _c.Enqueue(new CleanCaves { Tick = 0 });
        }
    }

    /// Pointing at a planned or dug piece: the click sends the selected people there.
    void PointAtPiece(ModFrame frame, DigView under, int people, bool clicked)
    {
        _pointed = under.Id;
        bool loose = IsLoose(under), ours = under.Owner == _faction;
        DigMode.Aim = (!ours ? people == 0 ? $"{under.Name} of the town: select people and click to help dig it" : $"{under.Name} of the town: click to send {Senders(frame)} to help"
            : loose ? $"{under.Name}: nothing connects to it, X removes it"
            : people == 0 ? $"{under.Name}: select people and click to dig it, X removes it"
            : $"{under.Name}: click to send {Senders(frame)} here, X removes it", loose);
        if (!clicked) return;
        if (loose) frame.Notify($"{under.Name}: nothing connects to it", error: true);
        else Send(frame, under);
    }

    /// What a click would dig now. It is planned again only when the aim, the ground, the base or the treaties changed.
    Target? UpdateTarget(WorldSnapshot snapshot, Vector3 from, Vector2 point, DigView? neighbor, bool below)
    {
        static Vector2 Near(Vector2 p) => new(MathF.Round(p.X / 6), MathF.Round(p.Y / 6));
        object now = (Near(new(from.X, from.Z)), Near(point), DigMode.Tool, DigMode.Index, DigMode.Scale, DigMode.Roof, DigMode.Turn, DigMode.Level, below,
            neighbor?.Id, snapshot.TerrainPatchesRevision, _layout, snapshot.Treaties, snapshot.Coalitions, _options, snapshot.Extra<OreRocks>());
        if (_target is not null && now.Equals(_aimed)) return _target;
        // What an enemy dug is drawn like any other hole, but the preview must not tell where it runs inside the rock.
        var hidden = Digs.Where(d => Hidden(d.Owner)).Select(d => d.Id).Concat(CaveOwners.Where(c => Hidden(c.Owner)).Select(c => c.Id));
        var planner = new Planner(_c.Terrain, [.. Digs.Where(d => !Hidden(d.Owner))],
            BreachTerrain.Without(TerrainEditLayer.Shared.Current, _c.Id, hidden), NavigationSync.Paths,
            [.. (_layout?.Caves ?? []).Where(o => !CaveOwners.Any(c => c.Id == o.Id && Hidden(c.Owner)))]);
        _target = below ? planner.AimBelow(point, DigMode.Index, DigMode.Scale, neighbor, _faction)
            : neighbor is null ? planner.AimAt(from, point, DigMode.Tool, DigMode.Index, DigMode.Scale, Shape.Roofs[DigMode.Roof], DigMode.Turn)
            : DigMode.Level != 0 ? planner.SnapLevel(neighbor, point, DigMode.Index, DigMode.Scale, Shape.Roofs[DigMode.Roof], DigMode.Level, DigMode.Turn)
            : planner.Snap(neighbor, point, DigMode.Tool, DigMode.Index, DigMode.Scale, Shape.Roofs[DigMode.Roof]);
        if (_target is { Way: { } passage } level && _layout!.Caves.Any(o => !CaveOwners.Any(c => c.Id == o.Id && Hidden(c.Owner))
            && (DigWork.Meets(level.Plan, o) || DigWork.Meets(passage.Plan, o))))
            _target = level with { Dig = null, Way = null, Reason = DigWork.CaveInTheWay };
        if (_target is { Dig: not null } onOre && Hooks.Run("ore in the way of digs", false, () => Ore.InTheWay(onOre))) _target = onOre with { Dig = null, Way = null, Reason = Ore.MineFirst };
        _aimOwners = _target is { } found
            ? [.. Digs.Where(d => DigWork.Meets(found.Plan, d.Plan) || found.Way is { } way && DigWork.Meets(way.Plan, d.Plan)
                    || found.Dig?.Below is { } link && FloorLink.Intersects(found.Plan, link, d)).Select(d => d.Owner)
                .Concat(CaveOwners.Where(c => _layout!.Caves.Any(o => o.Id == c.Id && DigWork.Meets(found.Plan, o))).Select(c => c.Owner)).Distinct()] : [];
        _aimed = now;
        return _target;
    }

    /// With Reinforce chosen a click strengthens the room; otherwise, over a breach in the own base, it seals it. false leaves the click to the digging.
    bool Defend(ModFrame frame, Vector3? at, bool clicked)
    {
        var point = at is { } p ? new Vector2(p.X, p.Z) : default;
        bool reinforce = DigMode.Tool == Tool.Reinforce;
        var breach = at is null || reinforce ? null : frame.Snapshot.Extra<WallMarks>()?.Marks.FirstOrDefault(m =>
            m.Defender == _faction && !m.Sealed && Vector2.Distance(m.Point, point) < DigWork.WallReach / 2);
        if (breach is null && !reinforce) return false;
        _target = null;

        int people = frame.Selected.Count;
        string? missing = at is null ? "Point at the floor of your base"
            : people == 0 ? breach is null ? "Select someone carrying Iron Plates" : "Breach: select people nearby and click to seal it"
            : people > Net.MaxPeople ? "Select fewer people" : null;
        DigMode.Aim = (missing ?? (breach is null ? "Click a room of your base to reinforce it with one Iron Plates"
            : breach.Sealing ? "Breach: your people are sealing it" : $"Breach: click to seal it with {PeopleCount(people)}"), missing is not null);
        if (!clicked) return true;
        if (missing is not null) frame.Notify(missing, error: true);
        else _c.Enqueue(new WorkWall(breach is null ? WallWork.Reinforce : WallWork.Seal, point, [.. frame.Selected]) { Tick = 0 });
        return true;
    }

    static string Reached(Dig? way) => way is null ? "" : FormattableString.Invariant(
        $", {(way.Rise < 0 ? "down" : "up")} {(Levels.IsFlight(way.Plan.Shape) ? "stairs" : "a ramp")} {way.Plan.Shape.HalfWidthAt(0) / 5:0} m wide at {Levels.Degrees(way.Plan.Shape.End):0}°");

    /// What digging that much costs in pickaxes, in untrained hands.
    string Wears(float volume) => (_options?.Wear ?? 1) * volume / Pickaxe.Durability is > 0 and var worn
        ? FormattableString.Invariant($", {MathF.Max(1, worn * 100):0}% of a pickaxe") : "";

    /// The finished dig of the faction whose floor is under the cursor.
    DigView? Dug((Vector3 Origin, Vector3 Direction)? ray, Vector3? at)
    {
        var mine = Digs.Where(o => o.Owner == _faction && o.Finished).ToArray();
        return (ray is { } r ? mine.Where(o => !o.IsRamp && Snapping.OnFloor(o, r.Origin, r.Direction) is { } p && o.IsOpenAt(p)).MaxBy(o => o.Floor) : null)
            ?? (at is { } g ? Array.Find(mine, o => (o.IsRamp || o.Downward) && o.Covers(new(g.X, g.Z), 0)) : null);
    }

    #region Giving a base away

    const string Giving = "giving a base away";

    /// The oldest offer the player can answer.
    static BaseOffer? OfferTo(WorldSnapshot snapshot) => snapshot.Extra<BaseOffers>()?.Offers.FirstOrDefault(o => o.To == snapshot.Viewer.Faction);

    static string FactionName(ModFrame frame, int faction) => faction < 0 ? Words.Of("nobody") : frame.Ui.ShownFactionName(faction) ?? Words.Of("another faction");

    /// T: the base under the cursor for another clan or, away from the own digs, the answer to an offer.
    void AskToGive(ModFrame frame, (Vector3 Origin, Vector3 Direction)? ray, Vector3? at)
    {
        var snapshot = frame.Snapshot;
        bool admin = frame.Ui.Session.MayCheat;
        DigView? Under(Func<DigView, bool> of) => (ray is { } r ? Digs.Where(o => of(o) && !o.IsRamp && Snapping.OnFloor(o, r.Origin, r.Direction) is { } p && o.Plan.Contains(p.X, p.Y)).MaxBy(o => o.Floor) : null)
            ?? (at is { } g ? Digs.FirstOrDefault(o => of(o) && (o.IsRamp || o.Downward) && o.Covers(new(g.X, g.Z), 0)) : null);
        var under = Under(o => o.Owner == _faction) ?? (admin ? Under(o => o.Owner != _faction) : null);
        var mine = snapshot.Extra<BaseOffers>()?.Offers.FirstOrDefault(o => o.From == _faction);
        if (under is null && OfferTo(snapshot) is not null)
        {
            AnswerOffer(frame);
            return;
        }
        if (under is null && mine is null)
        {
            frame.Notify("Point at a dig of your faction to give its base to another clan", error: true);
            return;
        }
        if (mine is not null && (under is null || under.Owner == _faction))
        {
            Ask(frame.Ui, "Give a base", $"You offered a base to {FactionName(frame, mine.To)} ({Handover.Contents(mine.Digs, mine.Buildings)}). They have not answered yet.",
                () => _c.Enqueue(new AnswerBase(mine.Id, BaseAnswer.Withdraw) { Tick = 0 }), yes: "Withdraw", cancel: "Close");
            return;
        }
        bool asAdmin = under!.Owner != _faction;
        int[] clans = [.. (snapshot.Extra<BaseOffers>()?.Clans ?? []).Where(f => f != under.Owner && (asAdmin || snapshot.Players.Any(p => p.Faction == f && !p.Away)))];
        if (clans.Length == 0) frame.Notify("There is no other clan here to give it to", error: true);
        else Choose(frame.Ui, under, clans, 0, asAdmin);
    }

    static readonly MethodInfo? Question = Hooks.Find(() => Array.Find(typeof(Meitou.Game.PlayerInterface).GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic),
        m => m.Name == "Confirm" && m.GetParameters().Length >= 7));

    /// The game's own question. Found by name: Meitou 0.54 gave it one more parameter, and code compiled for one form does not find the other.
    static void Ask(Meitou.Game.PlayerInterface ui, string title, string text, Action action, string yes, (string, Action)? middle = null, string cancel = "Cancel", bool large = false)
    {
        if (Question is null) return;
        object?[] all = [title, text, action, yes, middle, cancel, large];
        Question.Invoke(ui, [.. all, .. Question.GetParameters().Skip(all.Length).Select(p => p.DefaultValue)]);
    }

    void Choose(Meitou.Game.PlayerInterface ui, DigView dig, int[] clans, int i, bool asAdmin)
    {
        int to = clans[i];
        string name = ui.ShownFactionName(to) ?? Words.Of("another faction"), owner = ui.ShownFactionName(dig.Owner) ?? Words.Of("another faction");
        string text = dig.Owner < 0 ? $"This base belongs to nobody. Give it to {name}? All joined digs go along."
            : asAdmin ? $"Take this base from {owner} and give it to {name}? All joined digs go along, with what {owner} built inside."
            : $"Offer this base to {name}? All joined digs go along, with what your faction built inside.";
        (string, Action)? next = clans.Length < 2 ? null : ("Next clan", () => Choose(ui, dig, clans, (i + 1) % clans.Length, asAdmin));
        Ask(ui, "Give a base", text, () => _c.Enqueue(new GiveBase(dig.Id, to, asAdmin) { Tick = 0 }), yes: asAdmin ? "Give" : "Offer", middle: next, cancel: "Cancel", large: true);
    }

    void AnswerOffer(ModFrame frame)
    {
        if (OfferTo(frame.Snapshot) is not { } offer) return;
        void Send(BaseAnswer answer) => _c.Enqueue(new AnswerBase(offer.Id, answer) { Tick = 0 });
        Ask(frame.Ui, "A base for you", $"{FactionName(frame, offer.From)} offers you a base: {Handover.Contents(offer.Digs, offer.Buildings)}.",
            () => Send(BaseAnswer.Accept), yes: "Accept", middle: ("Decline", () => Send(BaseAnswer.Decline)), cancel: "Later");
    }

    #endregion

    /// Who would go, and how many of them have nothing to dig with.
    static string Senders(ModFrame frame)
    {
        int people = frame.Selected.Count;
        var bare = frame.Snapshot.Extra<BareHands>()?.Who ?? [];
        int without = bare.Length == 0 ? 0 : frame.Selected.Count(id => bare.Contains(id));
        return without == 0 ? PeopleCount(people) : people == 1 ? "1 person (without a pickaxe)" : without == people ? $"{people} people (none with a pickaxe)" : $"{people} people ({without} without a pickaxe)";
    }

    static string PeopleCount(int n) => n == 1 ? "1 person" : $"{n} people";

    /// Where to draw from: a piece linked to an open space starts at the wall, so nothing hangs in the air in there.
    float DrawStart(Plan p) => p.Link > 0 && IsOpen(p.Access) ? p.Threshold - 2 : float.MinValue;

    /// Sends the selected people to dig one piece, or the whole plan.
    void Send(ModFrame frame, DigView? target)
    {
        int people = frame.Selected.Count;
        string? blocker = target is null && !OpenDigs.Any() ? "Nothing is planned yet: click to place a shape"
            : people == 0 ? "Select who is going to dig first" : people > Net.MaxPeople ? "Select fewer diggers" : null;
        if (blocker is not null) frame.Notify(blocker, error: true);
        else _c.Enqueue(new OrderDig([.. frame.Selected], target?.Id) { Tick = 0 });
    }

    #endregion

    /// The mix of natural caves. Towns are settled apart, with the world.
    internal static CaveKind PickKind(int seed) => new Random(seed * 13 + 5).Next(10) switch
    {
        < 3 => CaveKind.Den, < 6 => CaveKind.Empty, < 8 => CaveKind.Hideout, 8 => CaveKind.Base, _ => CaveKind.Ruin,
    };

    DigView[] Digs => _layout?.Digs ?? [];
    /// What the people of the towns are digging: players can help.
    IEnumerable<DigView> TownDigs => Digs.Where(o => o.Owner != _faction && !o.Finished && DigWork.TownOf(o.Planner) is not null);
    IEnumerable<DigView> OpenDigs => Digs.Where(o => o.Owner == _faction && !o.Finished);
    DigProgress Progress(DigView dig) => _activity?.Progress.GetValueOrDefault(dig.Id) ?? default;

    /// The open tunnels, what is left of each dig, and the preview.
    void Frame(ModFrame frame)
    {
        // The game stops calling this for good once it throws: what depends on the insides of the game goes on its own, so aiming stays when it is gone.
        if (frame.TitleOpen || frame.BuildModeActive || frame.PhotoModeActive) DigMode.SetActive(false);
        var snapshot = _snapshot = frame.Snapshot;
        if (frame.TitleOpen || snapshot.Extra<DigLayouts>() is not { } layout)
        {
            Hooks.RunWith("light of towns", this, static self => TownLight.Hide(self._c));
            Hooks.RunWith("floors between rooms", (Self: this, Frame: frame), static s => s.Self._floors.Frame(s.Frame, null));
            Hooks.RunWith("digging sounds", this, static self => self._sound.Stop());
            Hooks.RunWith("cave sounds", this, static self => self._caveSound.Stop());
            _layout = null;
            _target = null;
            Hologram.Figures = [];
            return;
        }
        if (_world != frame.WorldNumber || _faction != snapshot.Viewer.Faction)
        {
            _world = frame.WorldNumber;
            _target = null;
            _pointed = null;
            Hooks.Run("light of towns", TownLight.Reset);
        }

        (_layout, _activity, _options, _faction) = (layout, snapshot.Extra<DigActivity>(), snapshot.Extra<DigOptions>(), snapshot.Viewer.Faction);
        Hooks.RunWith("halls around buildings", (Self: this, Frame: frame), static s =>
        {
            Halls.Friends(s.Self._hallShare ??= s.Self.ShareForHalls);
            Halls.Standing(s.Self._snapshot, s.Frame.WorldNumber);
        });
        Hooks.RunWith("the land around caves", this, static self => CaveView.Follow(self._snapshot, self._layout!.Digs, self._layout.Caves));
        Hooks.RunWith("floors between rooms", (Self: this, Frame: frame), static s => s.Self._floors.Frame(s.Frame, s.Self._layout));
        DigMode.Breaching = _options?.Breaching == true;
        Hooks.RunWith("buildings set into the rock", this, static self => Fused.Allowed = self._options?.Slopes != false);
        if (!DigMode.Breaching && DigMode.Tool == Tool.Reinforce) DigMode.Tool = Tool.Enter;
        DigMode.Hosting = snapshot.Viewer is { SeatId: 0, Faction: >= 0 };
        DigMode.Offer = Hooks.RunWith<(Excavation Self, ModFrame Frame), string?>(Giving, (this, frame), null, static s =>
            OfferTo(s.Self._snapshot) is { } offer ? $"{FactionName(s.Frame, offer.From)} offers you a base: {Handover.Contents(offer.Digs, offer.Buildings)}" : null);
        _enemies.Clear();
        foreach (var t in snapshot.Treaties)
            if (t.Treaty == FactionTreaty.War && (t.First == _faction || t.Second == _faction)) _enemies.Add(t.First == _faction ? t.Second : t.First);
        Hooks.RunWith("drawing of caves", (Self: this, Frame: frame), static s =>
        {
            CaveView.Darkness = s.Self._settings.Darkness;
            if (!s.Frame.Paused) CaveView.Flow((float)s.Frame.Seconds);
            CaveView.Draw(s.Self._layout!.Digs, s.Self._layout.Caves);
        });
        Hooks.RunWith("light of towns", (Self: this, Frame: frame), static s => TownLight.Frame(s.Self._c, s.Self._layout!.Caves, s.Frame.CameraTarget));
        Hooks.RunWith("cave sounds", (Self: this, Frame: frame), static s => s.Self._caveSound.Frame(s.Frame, s.Self._settings.CaveSound, s.Self._layout!.Caves, s.Self._splash ??= s.Self.PlaySplash));
        if (_activity is { } activity)
        {
            bool residentsChanged = _residentActivity is null || !ReferenceEquals(_residentLayout, layout)
                || !ReferenceEquals(_residentActivity, activity) && !_residentActivity.Residents.SequenceEqual(activity.Residents);
            if (residentsChanged)
            {
                var caves = layout.Caves.ToDictionary(c => c.Id);
                _residents = activity.Residents.Where(x => caves.ContainsKey(x.Value)).ToDictionary(x => x.Key, x => caves[x.Value]);
                (_residentActivity, _residentLayout) = (activity, layout);
            }
            Hooks.RunWith("digging sounds", (Self: this, Frame: frame), static s => s.Self._sound.Frame(s.Frame, Math.Min(s.Self._settings.Sound, s.Self._options?.Sound ?? 1), s.Self._activity!.Workers, s.Self._residents));
            if (activity.Diggers.Contains(_faction)) Hooks.Run("digging guide", Guide.Introduce);
        }

        _figures.Clear();
        Hooks.RunWith("drawing of plans", (Self: this, Frame: frame), static s => s.Self.DrawPlans(s.Frame, s.Self._figures));
        if (DigMode.Active) Hooks.RunWith("aim", (Self: this, Frame: frame), static s => s.Self.AimAndPlace(s.Frame, s.Self._figures));
        else Hooks.RunWith("halls around buildings", this, static self => DrawHall(self._figures));
        if (_figures.Count == 0) Hologram.Figures = [];
        else
        {
            var published = new Hologram.Figure[Math.Min(_figures.Count, Hologram.Slots)];
            for (int i = 0; i < published.Length; i++) published[i] = _figures[i];
            Hologram.Figures = published;
        }
        Warn(frame);
    }

    bool ShareForHalls(int owner) => Share(_snapshot, owner);
    void PlaySplash(Vector3 at) => _c.PlayEffect("50920-Newwworld.mod", at);

    /// Tells the player what is off: at the start, and once more when something else stops later.
    void Warn(ModFrame frame)
    {
        int off = Hooks.Off.Count;
        if (_warned > 1 || off == _known) return;
        _warned++;
        _known = off;
        if (Hooks.Warning(off, typeof(World).Assembly.GetName().Version?.ToString(3) ?? "") is { } warning) frame.Notify(warning, error: true);
    }

    /// The room the rock will make for the building in hand.
    static void DrawHall(List<Hologram.Figure> figures)
    {
        if (Halls.Opening is not { } hall) return;
        foreach (var piece in (Tunnel[])[hall, .. Halls.Ways])
            if (figures.Count < Hologram.Slots) figures.Add(Hologram.From(piece, float.MinValue, Hologram.Blue, 0.8f, 0.6f));
    }

    bool HasOpenDigs()
    {
        var digs = Digs;
        for (int i = 0; i < digs.Length; i++)
            if (digs[i].Owner == _faction && !digs[i].Finished) return true;
        return false;
    }

    /// What is left of each dig, and the numbers of the panel.
    void DrawPlans(ModFrame frame, List<Hologram.Figure> figures)
    {
        if (!DigMode.Active && !HasOpenDigs())
        {
            DigMode.Digs = [];
            DigMode.Droppable = 0;
            DigMode.Planned = (0, 0, 0);
            return;
        }
        // Out of the mode, only a faint drawing on ground and rock; in the mode, the whole base through them, with the finished parts very faint.
        var center = frame.CameraTarget;
        float Far(DigView o) => Vector2.Distance(o.Plan.Origin, new(center.X, center.Z));
        var openDigs = OpenDigs.OrderBy(Far).ToArray();
        float xray = DigMode.Active ? 0.7f : 0;
        foreach (var o in openDigs)
        {
            if (figures.Count == Hologram.Slots - 1) break;
            var progress = Progress(o);
            float intensity = !DigMode.Active ? 0.25f : o.Id == _pointed ? 1 : progress.Ordered ? 0.85f : 0.7f; // the pointed one glows: it is the one the click and X act on
            var color = IsLoose(o) ? Hologram.Red : Hologram.Blue;
            if (o.Below is { } link && figures.Count < Hologram.Slots - 2)
                AddRamp(figures, o.Plan, o.Floor, link, color, intensity);
            figures.Add((o.IsRamp ? Hologram.Ramp(o.Plan, o.Floor, o.Rise, o.Advance, color, intensity)
                : o.Downward ? Hologram.From(o.Plan, o.Floor, o.Below is null ? o.Top : o.Floor + FloorLink.Depth - 4, color, intensity, xray)
                : Hologram.From(o.Whole, o.Tunnel is { } t ? t.End + 8 : DrawStart(o.Plan), color, intensity, xray)) with { Pulse = progress.People > 0 ? 1 : 0 });
        }
        if (DigMode.Active)
            foreach (var o in TownDigs.Where(o => o.Started && Far(o) < 1500))
                if (figures.Count < Hologram.Slots - 1) figures.Add(Hologram.From(o.Whole, o.Tunnel is { } t ? t.End + 8 : DrawStart(o.Plan), Hologram.Blue, o.Id == _pointed ? 1 : 0.45f, xray));
        if (DigMode.Active)
            foreach (var o in Digs.Where(o => o is { Finished: true, TunnelEnd: not null } && o.Owner == _faction && Far(o) < 1500).OrderBy(Far))
            {
                if (figures.Count == Hologram.Slots - 1) break;
                figures.Add(Hologram.From(o.Tunnel!, float.MinValue, Hologram.Blue, 0.35f, 0.5f) with { Open = true, To = o.Tunnel!.End });
            }
        var orders = openDigs.Select(o => (o.Name, Work: Progress(o))).ToArray();
        DigMode.Digs = [.. orders.Where(o => o.Work.Ordered).OrderByDescending(o => o.Work.People).ThenBy(o => o.Work.Why >= Stall.Elsewhere)
            .Select(o => (o.Name, o.Work.Fraction, o.Work.People, o.Work.Pace <= 0 ? 0 : (o.Work.Volume - o.Work.Done) / o.Work.Pace * HoursPerSecond, o.Work.Why))];
        DigMode.Droppable = openDigs.Count(o => DigWork.CanDrop(o.Planner, o.Started, o.Finished));
        float missing = orders.Sum(o => o.Work.Volume - o.Work.Done);
        DigMode.Planned = (openDigs.Length, missing, (int)MathF.Ceiling(missing * (_options?.Wear ?? 1) / Pickaxe.Durability));
    }

    static void AddRamp(List<Hologram.Figure> figures, Plan room, float floor, FloorLink link, Vector3 color, float intensity) =>
        figures.Insert(0, Hologram.Ramp(link.Ramp(room.Forward), link.Upper, (floor - link.Upper) / link.Run, 0, color, intensity));
}
