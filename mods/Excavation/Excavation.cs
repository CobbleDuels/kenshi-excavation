using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using Meitou.Data.World;
using Meitou.Game.Host.Input;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Construction;

namespace Excavation;

public sealed class DigSettings
{
    [Setting("Digging speed", Hint = "1 is meant to hurt: a tunnel takes one untrained digger most of a day.", Min = 0.25, Max = 20, Step = 0.25)]
    public float Speed { get; set; } = 1;

    [Setting("Hunger while digging", Hint = "How many times faster someone gets hungry while swinging the pickaxe.", Min = 1, Max = 20, Step = 1)]
    public float Hunger { get; set; } = 8;

    [Setting("Pickaxe wear", Hint = "At 1 a new pickaxe lasts about two tunnels in untrained hands. 0: it never breaks.", Min = 0, Max = 5, Step = 0.25)]
    public float Wear { get; set; } = 1;

    [Setting("Digging sounds", Hint = "Volume of pickaxe strikes and cave residents. 0: off.", Min = 0, Max = 1, Step = 0.05)]
    public float Sound { get; set; } = 1;

    [Setting("Days until a cave changes hands", Hint = "How long a cleared cave usually stays empty before people or animals of the region move in. Rivals take longer to fight over an occupied one. 0: caves never change.", Min = 0, Max = 30, Step = 0.5)]
    public float Retake { get; set; } = 3;
}

/// Digs the terrain the cursor points at. 10 units = 1 meter; the terrain has a point every 18 units.
/// Each dig is its own TerrainPatch, which the game keeps in the save; undo removes the last one.
public sealed class Excavation : IMod, IModDataPhase
{
    const float Layer = 30; // 3 m; a pick hit goes down half of it
    const float MaxReach = 1500; // 150 m from the character
    const float MaxSlope = 35; // the game only walks slopes up to 40 degrees
    const float LowestFloor = 110; // water sits at 100
    const float Step = 18;
    const float HoursPerSecond = 11f / 1200; // game clock

    ModContext _c = null!;
    readonly DigSettings _settings = new();
    DigSound _sound = null!;
    volatile DigWork? _digWork; // the one of the loaded world
    (string Id, long When)? _pending; // the game only undoes it on the next tick
    readonly List<Dig> _planned = []; // digs the simulation has not seen yet (game paused)
    readonly HashSet<string> _canceled = []; // the ones it has not seen canceled yet
    string? _pointed;

    public void EditData(ModDataContext data) => Pickaxe.StockShops(data);

    public void Initialize(ModContext c)
    {
        _c = c;
        c.AddSettings(_settings);
        _sound = new(c.Streams);
        c.AddJobType(DigWork.DigTask, "Dig");
        c.AddSystem("digs", _ => _digWork = new DigWork(c.Id, _settings, (x, z) => c.Terrain.HeightAt(x, z)), SystemAnchor.AfterPart(StandardParts.Combat));
        DigMode.Install(c);
        Guide.Install(c);
        Pickaxe.Install(c);
        c.AddItemUse(Pickaxe.Item, use => _digWork?.Repair(use) ?? false);
        Shelter.Install(c, () => _digWork);
        c.AddUi(new CaveMap(() => _digWork));
        CaveView.Install(c);
        Hologram.Install(c);
        Stones.Install(c, () => _digWork);
        c.AddFrame(Frame);
    }

    #region Aim

    /// What a click would dig now. Reason: why it can't.
    sealed record Target(Plan Plan, float Floor, Dig? Dig, string? Reason, float Rise = 0, Dig? Neighbor = null);

    object? _aimed;
    Target? _target;

    float Ground(Vector2 p) => _c.Terrain.HeightAt(p.X, p.Y);

    static Vector2 ToGrid(Vector3 p)
    {
        var (column, line) = WorldLayout.ToSample(p.X, p.Z);
        var (x, z) = WorldLayout.FromSample((int)Math.Round(column), (int)Math.Round(line));
        return new((float)x, (float)z);
    }

    /// Links the digger's ground to the cursor's in a straight line, cutting and filling.
    Target AimRamp(Vector3 from, Vector3 at)
    {
        Vector2 a = new(from.X, from.Z), b = new(at.X, at.Z);
        float floor = Ground(a), to = Ground(b), far = MathF.Max(Vector2.Distance(a, b), 1), high = MathF.Abs(to - floor);
        var plan = new Plan(Shape.Ramp(far), a, (b - a) / far);
        float rise = (to - floor) / far, degrees = MathF.Atan(MathF.Abs(rise)) * 180 / MathF.PI;
        string? blocker = far < 36 ? "Point farther away" : far > MaxReach ? "Too far from the selected person"
            : MathF.Min(floor, to) < LowestFloor ? "Too deep: water would flood it"
            : degrees > MaxSlope ? $"{degrees:0}° is too steep: stand at least {MathF.Ceiling(high / MathF.Tan(MaxSlope * MathF.PI / 180) / 10):0} m away" : null;
        var dig = blocker is null ? Dig.Create("", plan, floor, false, _c.Terrain.ReadSamples, rise) : null;
        return new(plan, floor, dig, dig is null ? blocker ?? "Nothing left to dig here" : null, rise);
    }

    Target AimAt(Vector3 from, Vector3 at)
    {
        if (DigMode.Tool == Tool.Ramp) return AimRamp(from, at);
        var shape = DigMode.Shape;
        var p = ToGrid(at);
        bool down = DigMode.Tool == Tool.Down;
        float floor;
        Vector2 forward;
        if (down)
        {
            forward = Plan.ForwardTo(from, at);
            floor = Ground(p) - (DigMode.Index == 0 ? Layer / 2 : Layer);
        }
        else
        {
            // Goes in facing the wall; on nearly flat ground, the way the player is looking.
            Vector2 rise = new(Ground(p + new Vector2(Step, 0)) - Ground(p - new Vector2(Step, 0)), Ground(p + new Vector2(0, Step)) - Ground(p - new Vector2(0, Step)));
            Vector2 gaze = new(at.X - from.X, at.Z - from.Z);
            if (gaze.LengthSquared() > 1) gaze = Vector2.Normalize(gaze);
            var heading = gaze * 0.5f + (rise.Length() > Step ? Vector2.Normalize(rise) : Vector2.Zero);
            forward = Plan.ForwardTo(default, new(heading.X, 0, heading.Y));

            // The mouth starts at the foot of the wall, not under the point aimed at: otherwise the dig would start buried.
            Vector2? Foot(float ledge)
            {
                var q = p;
                for (int n = 0; n < 24; n++, q -= forward * Step)
                    if (Ground(q) - Ground(q - forward * 2 * Step) < ledge) return q;
                return null;
            }
            if ((Foot(5) ?? Foot(13)) is not { } foot) return new(new(shape, p, forward), Ground(p), null, "Point lower, near the foot of the rock");
            p = foot;
            floor = Ground(p);
            for (int i = 0; i < 5 && Ground(p + forward * Step) - floor < 5; i++) p += forward * Step;
            float ownFloor = Ground(new(from.X, from.Z));
            if (MathF.Abs(floor - ownFloor) <= 8) floor = ownFloor; // lines up with the digger's own floor
            p += forward * MathF.Round(shape.CircleRadius * 0.6f / Step) * Step;
        }

        var plan = new Plan(shape, p, forward);
        Target Refuse(string reason) => new(plan, floor, null, reason);
        if (floor < LowestFloor) return Refuse("Too deep: water would flood it");
        if (Check(plan, floor, down) is { } reason) return Refuse(reason);
        return Dig.Create("", plan, floor, down, _c.Terrain.ReadSamples) is { } dig ? new(plan, floor, dig, null) : Refuse("Nothing left to dig here");
    }

    /// Why the plan does not work there; null when it does.
    string? Check(Plan plan, float floor, bool down)
    {
        var f = plan.Shape;
        if (!down)
        {
            float high = 0;
            for (float x = MathF.Max(f.Start, 0); x <= f.End; x += Step) high = MathF.Max(high, Ground(plan.ToMap(new(x, 0))));
            if (high < floor + 40) return plan.Link > 0 ? "Not enough rock on this side" : "No rock wall here: point at one, or press Tab to dig down";
            int points = 0, repeated = 0;
            var tunnels = All.Where(o => !o.Downward && !o.IsRamp).ToArray();
            for (float x = f.Start; x <= f.End; x += Step)
                for (float y = -f.Reach; y <= f.Reach; y += Step)
                {
                    if (!f.Contains(new(x, y))) continue;
                    var m = plan.ToMap(new(x, y));
                    points++;
                    if (!tunnels.Any(o => o.Covers(m, 0))) continue;
                    if (tunnels.Any(o => MathF.Abs(o.Floor - floor) > 1 && o.Covers(m, 0))) return "This would break into another dig at a different level";
                    repeated++;
                }
            if (repeated > points * 0.7f) return "This spot is already part of your base";
        }
        return _c.Terrain.Ids.Count + OpenDigs.Count() >= 1000 ? "The land can't take more than 1000 digs" : null;
    }

    /// Has any dig already opened the ground at this point?
    bool IsOpen(Vector2 p, Dig? except = null) => All.Any(o => o != except && o.IsOpenAt(p));

    /// A linked piece that lost its neighbor: nobody can reach it.
    bool IsLoose(Dig o) => o.Plan.Link > 0 && !IsOpen(o.Plan.Access, o) && !OpenDigs.Any(n => n != o && n.Covers(o.Plan.Access, 0));

    /// The shape snapped to the wall closest to the cursor, when there is one.
    Target? Snap((Vector3 Origin, Vector3 Heading) ray)
    {
        if (DigMode.Tool == Tool.Ramp || ray.Heading.Y >= -1e-3f) return null;
        bool down = DigMode.Tool == Tool.Down;
        (Plan Plan, float Distance, Dig Neighbor)? best = null;
        foreach (var o in All)
        {
            if (o.IsRamp || down && !o.Downward || _canceled.Contains(o.Id)) continue;
            if (Snapping.OnFloor(o, ray.Origin, ray.Heading) is not { } spot || Vector2.Distance(spot, o.Plan.Origin) > o.Plan.Shape.Reach + 130) continue;
            if (Snapping.Find(o, spot, DigMode.Shape, p => ToGrid(new(p.X, 0, p.Y))) is { } e && (best is not { } m || e.Distance < m.Distance))
                best = (e.Plan, e.Distance, o);
        }
        if (best is not { } found) return null;
        var (plan, _, neighbor) = found;
        if (down) plan = plan with { Link = 0 }; // open to the sky, it is reached from above
        float floor = neighbor.Floor;
        object now = (plan, floor, down, All.Count(), _canceled.Count);
        if (now.Equals(_aimed)) return _target;
        _aimed = now;
        string? blocker = neighbor.Finished && !neighbor.IsOpenAt(plan.Access) ? "That part was never dug" : Check(plan, floor, down);
        var dig = blocker is null ? Dig.Create("", plan, floor, down, _c.Terrain.ReadSamples) : null;
        return new(plan, floor, dig, dig is null ? blocker ?? "Nothing left to dig here" : null, 0, neighbor);
    }

    /// The preview under the cursor, and the click.
    void AimAndPlace(ModFrame frame, List<Hologram.Figure> figures)
    {
        bool clicked = DigMode.Clicked;
        DigMode.Clicked = false;
        DigMode.OverFriend = frame.Hovered is { } who && frame.Snapshot.Characters.FirstOrDefault(p => p.Id == who)?.IsPlayer == true;
        DigMode.Aim = ("", false);
        if (DigMode.Undo)
        {
            DigMode.Undo = false;
            if (UndoBlocker(frame.Snapshot) is { } blocker) frame.Notify(blocker, error: true);
            else frame.Notify(Undo());
            _target = null;
        }

        bool cancel = DigMode.Cancel, send = DigMode.Send;
        DigMode.Cancel = DigMode.Send = false;
        _pointed = null;
        if (frame.ModalOpen) return;
        if (send) Send(frame, null);
        var at = frame.MovePoint(frame.Pointer);
        var ray = frame.Ray(frame.Pointer);
        bool free = frame.Ctrl, ramp = DigMode.Tool == Tool.Ramp, down = DigMode.Tool == Tool.Down;
        Dig? under = null;
        if (!free || cancel)
        {
            // Pointing at the floor picks the piece; pointing at the wall snaps another one to it.
            if (ray is { } r)
                under = OpenDigs.Where(o => !o.IsRamp && Snapping.OnFloor(o, r.Origin, r.Direction) is { } p && o.Plan.Contains(p.X, p.Y)
                    && (cancel || Snapping.Find(o, p, DigMode.Shape, q => q) is not { Distance: < 16 })).MaxBy(o => o.Floor);
            if (at is { } ground) under ??= OpenDigs.FirstOrDefault(o => (o.IsRamp || o.Downward) && o.Covers(new(ground.X, ground.Z), 0));
        }
        if (cancel)
        {
            frame.Notify(under is null ? "Point at a marked dig to cancel it" : Cancel(under), error: under is null);
            (under, _target, _aimed) = (null, null, null);
        }

        int people = frame.Selected.Count;
        if (under is not null)
        {
            _pointed = under.Id;
            bool loose = IsLoose(under);
            DigMode.Aim = (loose ? $"{under.Name}: nothing connects to it, X removes it"
                : people == 0 ? $"{under.Name}: select people and click to dig it, X removes it"
                : $"{under.Name}: click to send {PeopleCount(people)} here, X removes it", loose);
            if (!clicked) return;
            if (loose) frame.Notify($"{under.Name}: nothing connects to it", error: true);
            else Send(frame, under);
            return;
        }

        var character = people == 0 ? null : frame.Snapshot.Characters.FirstOrDefault(p => p.Id == frame.Selected[0]);
        if (ramp && character is null)
        {
            DigMode.Aim = ("Select the person the ramp starts from", true);
            return;
        }
        var aim = free || ray is not { } cursor ? null : Snap(cursor);
        if (aim is null)
        {
            if (at is not { } target)
            {
                DigMode.Aim = ("Point at the ground or a rock wall", false);
                return;
            }
            // From whoever is close, or from where the player is looking.
            var from = character is { Position: var there } && (ramp || Vector3.Distance(there, target) < MaxReach) ? there : frame.CameraEye;
            // Read the terrain again only when the aim moves.
            static Vector3 Near(Vector3 p) => new(MathF.Round(p.X / 6), MathF.Round(p.Y / 6), MathF.Round(p.Z / 6));
            object now = (Near(from), Near(target), DigMode.Tool, DigMode.Index, DigMode.Scale, HashCode.Combine(_c.Terrain.Ids.Count, OpenDigs.Count(), All.Count()));
            aim = _target is null || !now.Equals(_aimed) ? AimAt(from, target) : _target;
            _aimed = now;
        }
        _target = aim;

        if (aim.Dig is { } dig)
        {
            float hours = dig.Volume / (_settings.Speed * Math.Max(people, 1)) * HoursPerSecond;
            string dimensions = dig.IsRamp ? FormattableString.Invariant($"{dig.Plan.Shape.End / 10:0} m long, {MathF.Atan(MathF.Abs(dig.Rise)) * 180 / MathF.PI:0}°") : dig.Plan.Shape.Dimensions;
            DigMode.Aim = (FormattableString.Invariant($"{dig.Name}, {dimensions}{(aim.Neighbor is { } v ? $", joined to {v.Name}" : "")}: {dig.Volume:#,0} m³, up to {DigMode.Hours(hours)} for {PeopleCount(Math.Max(people, 1))}"), false);
        }
        else DigMode.Aim = (aim.Reason!, true);

        var color = aim.Dig is null ? Hologram.Red : Hologram.Blue;
        figures.Insert(0, (ramp ? Hologram.Ramp(aim.Plan, aim.Floor, aim.Rise, 0, color, 1)
            : down ? Hologram.From(aim.Plan, aim.Floor, aim.Dig?.Top ?? aim.Floor + 60, color, 1, 1)
            : Hologram.From(new Tunnel((aim.Dig?.Plan ?? aim.Plan), aim.Floor, 0), DrawStart(aim.Plan), color, 1, 1)) with { Pulse = 1 });
        if (!clicked) return;
        if (aim.Dig is null)
        {
            frame.Notify(aim.Reason!, error: true);
            return;
        }
        if (Dig.Create(NextId(), aim.Plan, aim.Floor, down, _c.Terrain.ReadSamples, aim.Rise) is not { } fresh) return;
        _planned.Add(fresh);
        _c.Enqueue(new PlanDig(fresh) { Tick = 0 });
        (_target, _aimed) = (null, null);
    }

    static string PeopleCount(int n) => n == 1 ? "1 person" : $"{n} people";

    /// Where to draw from: a piece linked to an open space starts at the wall, so nothing hangs in the air in there.
    float DrawStart(Plan p) => p.Link > 0 && IsOpen(p.Access) ? p.Threshold - 2 : float.MinValue;

    /// Sends the selected people to dig one piece, or the whole plan.
    void Send(ModFrame frame, Dig? target)
    {
        int people = frame.Selected.Count;
        bool any = OpenDigs.Any();
        frame.Notify(!any ? "Nothing is planned yet: click to place a shape" : people == 0 ? "Select who is going to dig first"
            : target is null ? $"{PeopleCount(people)} sent to dig the whole plan" : $"{PeopleCount(people)} sent to the {target.Name}", error: !any || people == 0);
        if (any && people > 0) _c.Enqueue(new OrderDig([.. frame.Selected], target?.Id) { Tick = 0 });
    }

    #endregion

    /// Out of every ten: three dens, three empty, two hideouts, one faction camp and one ruin. Where a large one does not fit, a small one opens.
    internal static CaveKind PickKind(int seed) => new Random(seed * 13 + 5).Next(10) switch
    {
        < 3 => CaveKind.Den, < 6 => CaveKind.Empty, < 8 => CaveKind.Hideout, 8 => CaveKind.Base, _ => CaveKind.Ruin,
    };

    Scatterer? _scatterer;

    Dig[] Digs => _digWork?.Visible ?? [];

    IEnumerable<Dig> All => Digs.Concat(_planned);
    IEnumerable<Dig> OpenDigs => All.Where(o => !o.Finished && !_canceled.Contains(o.Id));

    string NextId() => (_c.Terrain.Ids.Concat(All.Select(o => o.Id)).Select(Number).DefaultIfEmpty(0).Max() + 1)
        .ToString("D5", CultureInfo.InvariantCulture);

    /// The open tunnels, what is left of each dig, the preview and the notices.
    void Frame(ModFrame frame)
    {
        if (frame.TitleOpen || frame.BuildModeActive || frame.PhotoModeActive) DigMode.SetActive(false);
        if (frame.TitleOpen || _digWork is not { } digWork)
        {
            if (_digWork is { } previous) previous.ObserveSound = false;
            _sound.Stop();
            _planned.Clear();
            Hologram.Figures = [];
            return;
        }
        CaveView.Draw(Digs, digWork.Caves);
        digWork.ObserveSound = _sound.Frame(frame, _settings.Sound, digWork.SoundWorkers, digWork.SoundResidents);
        if (digWork.HasDigger) Guide.Introduce();
        if (_scatterer?.DigWork != digWork)
        {
            _scatterer = new(_c, digWork, cave => cave.Trench(_c.Terrain.ReadSamples));
            _planned.Clear();
            _target = null;
        }
        if (CaveView.Eye is { } eye)
        {
            _scatterer.Frame(eye);
            CaveView.Eye = null;
        }
        _planned.RemoveAll(m => Array.Exists(Digs, o => o.Id == m.Id));
        _canceled.RemoveWhere(id => !Array.Exists(Digs, o => o.Id == id && !o.Finished));
        while (digWork.Notices.TryDequeue(out var warning)) frame.Notify(warning.Text, warning.Error);

        // Out of the mode, only a faint drawing on ground and rock; in the mode, the whole base through them, with the finished parts very faint.
        var center = frame.CameraTarget;
        float Far(Dig o) => Vector2.Distance(o.Plan.Origin, new(center.X, center.Z));
        var openDigs = OpenDigs.OrderBy(Far).ToArray();
        var figures = new List<Hologram.Figure>();
        float xray = DigMode.Active ? 0.7f : 0;
        foreach (var o in openDigs)
        {
            if (figures.Count == Hologram.Slots - 1) break;
            float intensity = !DigMode.Active ? 0.25f : o.Id == _pointed ? 1 : o.Ordered ? 0.85f : 0.7f; // the pointed one glows: it is the one the click and X act on
            var color = IsLoose(o) ? Hologram.Red : Hologram.Blue;
            figures.Add((o.IsRamp ? Hologram.Ramp(o.Plan, o.Floor, o.Rise, o.Advance, color, intensity)
                : o.Downward ? Hologram.From(o.Plan, o.Floor, o.Top, color, intensity, xray)
                : Hologram.From(new Tunnel(o.Plan, o.Floor, 0), o.Tunnel is { } t ? t.End + 8 : DrawStart(o.Plan), color, intensity, xray)) with { Pulse = o.People > 0 ? 1 : 0 });
        }
        if (DigMode.Active)
            foreach (var o in Digs.Where(o => o is { Finished: true, Tunnel: not null } && Far(o) < 1500).OrderBy(Far))
            {
                if (figures.Count == Hologram.Slots - 1) break;
                figures.Add(Hologram.From(o.Tunnel!, float.MinValue, Hologram.Blue, 0.35f, 0.5f) with { Open = true, To = o.Tunnel!.End });
            }
        var ordered = openDigs.Where(o => o.Ordered).OrderByDescending(o => o.People);
        DigMode.Digs = [.. ordered.Select(o => (o.Name, o.Progress, o.People, o.Pace <= 0 ? 0 : (o.Volume - o.Done) / o.Pace * HoursPerSecond))];
        float missing = openDigs.Sum(o => o.Volume - o.Done);
        DigMode.Planned = (openDigs.Length, missing, (int)MathF.Ceiling(missing * _settings.Wear / Pickaxe.Durability));
        if (DigMode.Active) AimAndPlace(frame, figures);
        Hologram.Figures = [.. figures];
    }

    /// The last undo has not been applied yet: another one now would read a stale state. Expires in 2 s (world change).
    bool IsBusy() => _pending is { } p && Stopwatch.GetElapsedTime(p.When).TotalSeconds < 2
        && _c.Terrain.Find(p.Id) is not null;

    /// Removes only this dig; what was already dug stays.
    string Cancel(Dig dig)
    {
        if (!_planned.Remove(dig)) _canceled.Add(dig.Id);
        _c.Enqueue(new GiveUpDig(dig.Id) { Tick = 0 });
        return dig.Started ? $"{dig.Name} canceled, what was dug stays" : $"{dig.Name} canceled";
    }

    /// Filling the rock back would bury what was built in the last dig: people end up on top of it, buildings stay where they are.
    string? UndoBlocker(WorldSnapshot world)
    {
        if (All.LastOrDefault() is not { Started: true } dig) return null;
        bool Buried(BuildingSnapshot b)
        {
            Vector2 p = new(b.Position.X, b.Position.Z);
            return !b.TownBuilt && !b.Stowed && b.Carrier is null && dig.IsOpenAt(p)
                && (dig.Downward || dig.IsRamp || b.Position.Y < dig.Floor + 30) // above a tunnel there is still the mountain to build on
                && !All.Any(o => o != dig && o.IsOpenAt(p)) && !Array.Exists(_digWork!.Caves, c => c.InPlan(p.X, p.Y));
        }
        return world.Buildings.Any(Buried) ? $"Dismantle what is built in the last dig first ({dig.Name})" : null;
    }

    string Undo()
    {
        if (IsBusy()) return "Wait for the last one to finish";
        var ids = _c.Terrain.Ids.Where(i => Number(i) > 0).ToArray(); // caves are terrain patches too, and those stay
        // The last dig, even one that has opened nothing yet, if nothing was done after it.
        if (All.LastOrDefault() is { } dig && !ids.Any(i => Number(i) > Number(dig.Id)))
        {
            if (!_planned.Remove(dig)) _canceled.Add(dig.Id);
            _c.Enqueue(new CancelDig(dig.Id) { Tick = 0 });
            if (ids.Contains(dig.Id)) _c.Terrain.Remove(dig.Id);
            return $"{dig.Name} undone";
        }
        if (ids.Length == 0) return "Nothing to undo";
        string id = ids.MaxBy(Number)!;
        _c.Terrain.Remove(id);
        _pending = (id, Stopwatch.GetTimestamp());
        return "Last dig undone";
    }

    static int Number(string id) => int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out int n) ? n : 0;
}
