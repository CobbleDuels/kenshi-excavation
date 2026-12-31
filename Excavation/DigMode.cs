using System.Reflection;
using Meitou.Data.Ui;
using Meitou.Game;
using Meitou.Game.Host.Input;
using Meitou.Game.Ui.Hud;
using Meitou.Game.Ui.Kit;
using Meitou.Modding;

namespace Excavation;

public enum Tool { Enter, Down, Ramp, Reinforce }

/// Digging mode: one key turns it on and off. While on, a click places the shape on the plan, and 1-5, Tab, F, Z, X, R, H, L, T, -, =, Esc and Shift+wheel belong to the mod;
/// while off, everything belongs to the game.
public static class DigMode
{
    const string Panel = "dig-bar";
    internal const float Width = 660, Height = 158;

    public static bool Active { get; private set; }
    public static Tool Tool { get; internal set; }
    public static int Index { get; private set; } = 1;
    public static float Scale { get; private set; } = 1;
    /// Which of Shape.Roofs, and how many quarter turns away from where the mod would face the shape.
    public static int Roof { get; private set; }
    public static int Turn { get; private set; }
    static int _level;
    /// One floor down, the same floor or one floor up.
    internal static bool CanChangeLevel => Tool == Tool.Enter;
    internal static int Level => CanChangeLevel ? _level : 0;
    internal static string LevelText => Level switch { -1 => "Level below", 1 => "Level above", _ => "Same level" };
    internal const string BelowTooltip = "Plan one floor lower [Alt + wheel down]", AboveTooltip = "Plan one floor higher [Alt + wheel up]";
    internal static void ChangeLevel(int steps)
    {
        if (CanChangeLevel) _level = Math.Clamp(_level + steps, -1, 1);
    }
    public static Shape Shape => Shape.All[Index].Scaled(Scale, Tool == Tool.Enter ? Shape.Roofs[Roof] : 1);

    /// What the player asked for since the last frame; whoever handles it reads and clears it.
    public static bool Clicked, Undo, Cancel, DropPlans, Send, CloseCaves, Give, Answer;
    /// Only whoever hosts the world may close its caves.
    public static bool Hosting;
    /// On a server where clans can break into each other's digs.
    public static bool Breaching;
    /// A base another clan offers, waiting for an answer.
    public static string? Offer;
    /// The cursor is over one of the player's people: the click selects, as always.
    public static bool OverFriend;
    /// The line that explains the aim, and the digs in progress.
    public static (string Text, bool Error) Aim = ("", false);
    public static (string Name, float Progress, int People, float Hours, Stall Why)[] Digs = [];
    /// How many plans can still be canceled at once.
    public static int Droppable;
    /// How many pieces are not dug yet, and how much is left.
    public static (int Pieces, float Volume, int Pickaxes) Planned;

    static ModKeyAction _key = null!;
    static ModHudHost.ModDock? _dock;
    static readonly FieldInfo? Canvas = Hooks.Find(() => Hooks.UniqueField(typeof(ModKitCanvasAdapter), typeof(KitCanvas)));
    static bool _knowsBuild; // the game's building mode is where the mod expects it
    /// Whether the panel has its place in the Meitou interface. Otherwise the classic one shows there too.
    internal static bool Docked { get; private set; }

    public static void Install(ModContext c)
    {
        _key = c.AddKeyAction("dig-mode", "Digging mode on / off", _ => Toggle(), Key.G);
        c.MeitouUi.AddUtilityPill("dig", 0, (_, ui, r) =>
        {
            if (ui.Button("dig", r, Words.Of($"Dig [{KeyName}]"), Active, tooltip: Words.Of(ButtonTooltip))) Toggle();
        });
        if (Canvas is null) Hooks.Disable(c, "Dig panel", "HUD canvas field unavailable.");
        else if (Docked = Hooks.Part(c, "ModHudHost.DrawDocks", () => Hooks.Patch(c, typeof(ModHudHost), nameof(ModHudHost.DrawDocks), prefix: new(typeof(DigMode), nameof(ShowPanel)))))
            c.MeitouUi.AddHudDock(Panel, new MeitouDockOptions("Digging", Width, Height, HudAnchor.BottomCenter, 0, -172), Draw);
        c.AddUi(new ClassicPanel(c)); // the button and the panel above only show in the Meitou interface
        _knowsBuild = Hooks.Part(c, "BuildMode.BuildClick", () => Hooks.Patch(c, typeof(Meitou.Game.Building.BuildMode), "BuildClick", prefix: new(typeof(DigMode), nameof(OnBuildClick))));
        // The game also asks what a click on the world selects. That comes later and selects too, so it is only for when the click itself is out of reach.
        if (!_knowsBuild) c.AddWorldObjects(pick =>
        {
            if (Active && !OverFriend && pick.Purpose == UiPickPurpose.Select) Clicked = true;
            return null;
        });
        Hooks.Part(c, "PlayerInterface.UiKey", () => Hooks.Patch(c, typeof(PlayerInterface), nameof(PlayerInterface.UiKey), prefix: new(typeof(DigMode), nameof(OnKey))));
        Hooks.Part(c, "PlayerInterface.UiScroll", () => Hooks.Patch(c, typeof(PlayerInterface), nameof(PlayerInterface.UiScroll), prefix: new(typeof(DigMode), nameof(OnWheel))));
    }

    public static string KeyName => _key.Keys is [var k, ..] ? k.ToString() : "-";

    public static void Toggle() => SetActive(!Active);

    public static void SetActive(bool active)
    {
        Active = active;
        if (!active) _confirmCleanup = false;
        _dropAsked = 0;
        if (active) Guide.Introduce();
        Clicked = Undo = Cancel = DropPlans = Send = CloseCaves = Give = Answer = OverFriend = false;
    }

    internal static void Choose(int index)
    {
        Index = index;
        if (Shapeless) Tool = Tool.Enter;
    }

    const float MinScale = 0.5f, MaxScale = 2.5f;
    internal const float ScaleStep = 0.25f;
    internal static bool CanShrink => !Shapeless && Scale > MinScale;
    internal static bool CanGrow => !Shapeless && Scale < MaxScale;

    internal static void Resize(float amount) => Scale = Math.Clamp(MathF.Round((Scale + amount) / ScaleStep) * ScaleStep, MinScale, MaxScale);

    internal static bool CanRaise => Tool == Tool.Enter;
    internal static string RoofText => FormattableString.Invariant($"Roof {Tunnel.RoofOf(Shape.All[Index].Scaled(Scale, Shape.Roofs[Roof])) / 10:0} m");
    internal static void Raise(int steps) => Roof = Math.Clamp(Roof + steps, 0, Shape.Roofs.Length - 1);
    internal static void Rotate() => Turn = (Turn + 1) % 4;

    #region Hooks into the game's input

    /// The left click on the world, after the interface passed on it.
    static bool OnBuildClick(Meitou.Game.Building.BuildMode __instance, ref bool __result)
    {
        if (!Active || __instance.Active || OverFriend) return true;
        Clicked = __result = true;
        return false;
    }

    static bool Builds(PlayerInterface player) => player.Build.Active;

    static bool OnKey(PlayerInterface __instance, Key key, bool ctrl, ref bool __result)
    {
        if (!Active || ctrl || !__instance.UiVisible || __instance.UiEditing || __instance.ModalOpen || _knowsBuild && Builds(__instance)) return true;
        if (key >= Key.D1 && key < Key.D1 + Shape.All.Length) Choose(key - Key.D1);
        else if (key == Key.Tab) Tool = (Tool)(((int)Tool + 1) % WayCount);
        else if (key == Key.Z) Undo = true;
        else if (key == Key.X && __instance.HeldModifiers.HasFlag(KeyModifiers.Shift)) PressDrop();
        else if (key == Key.X) Cancel = true;
        else if (key == Key.F) Send = true;
        else if (key == Key.T) Give = true;
        else if (key == Key.R) Rotate();
        else if (key == Key.L && CanChangeLevel) _level = _level switch { 0 => -1, < 0 => 1, _ => 0 };
        else if (key == Key.H) Roof = (Roof + 1) % Shape.Roofs.Length;
        else if (key is Key.Equal or Key.KeypadAdd) Resize(ScaleStep);
        else if (key is Key.Minus or Key.KeypadSubtract) Resize(-ScaleStep);
        else if (key == Key.Escape) { if (!Guide.Close()) SetActive(false); }
        else return true;
        __result = true;
        return false;
    }

    static bool OnWheel(PlayerInterface __instance, float steps, ref bool __result)
    {
        if (!Active || !__instance.UiVisible || __instance.UiEditing || __instance.ModalOpen || _knowsBuild && Builds(__instance) || steps == 0) return true;
        var held = __instance.HeldModifiers;
        if (held.HasFlag(KeyModifiers.Alt) && CanChangeLevel) ChangeLevel(Math.Sign(steps));
        else if (held.HasFlag(KeyModifiers.Shift)) Resize(steps > 0 ? ScaleStep : -ScaleStep);
        else return true;
        __result = true;
        return false;
    }

    static void ShowPanel(ModHudHost __instance, HudLayoutConfig layout)
    {
        _dock ??= __instance._docks.Find(d => d.FullId.EndsWith(":" + Panel, StringComparison.Ordinal));
        if (_dock is not { Options: var o } dock) return;
        layout.GetOrCreate(dock.FullId, new HudDockPlacement { Anchor = o.Anchor, OffsetX = o.OffsetX, OffsetY = o.OffsetY }).Visible = Active;
    }

    #endregion

    #region What both interfaces show

    internal readonly record struct Command(string Id, float X, float Width, string Label, string Tooltip, Action Press, bool Enabled = true);

    /// The buttons at the right end of the first line, in panel units.
    internal static Command[] Commands =>
    [
        new("send", 330, 114, "Dig it all [F]", "Send the selected people to dig everything planned", () => Send = true, Planned.Pieces > 0),
        new("undo", 450, 84, "Undo [Z]", "Undo the last shape", () => Undo = true),
        new("exit", 540, 78, $"Exit [{KeyName}]", "Back to exploring [Esc]", () => SetActive(false)),
        new("help", 624, 24, "?", "Keys and how digging works", Guide.ToggleKeys),
    ];

    internal const string LowerTooltip = "Lower roof [H]", RaiseTooltip = "Higher roof: more rock to dig out, and it needs a tall mountain [H]";

    internal const string ButtonTooltip = "Dig bases, tunnels and pits into the land";

    internal static readonly (string Name, string Tooltip)[] Ways =
    [
        ("Into rock", "Dig into the wall you point at, level with its foot [Tab]"),
        ("Down", "Dig a pit below the ground you point at [Tab]"),
        ("Ramp", "Cut and fill a straight ramp from the selected person to the cursor [Tab]"),
        ("Reinforce", "Make a room of yours three times harder to break into, for one Iron Plates [Tab]"),
    ];

    internal static int WayCount => Breaching ? 4 : 3;
    /// How far apart the buttons of the ways are, so they always fill the same room.
    internal static float WayStep => 312f / WayCount;
    /// The ways that don't use the shapes.
    internal static bool Shapeless => Tool is Tool.Ramp or Tool.Reinforce;

    /// How the first dig is going or, with nobody sent, what is planned.
    internal static string Status => Digs is [var dig, ..]
        ? $"{dig.Name} {dig.Progress * 100:0}%: {(dig.People == 0 ? Reason(dig.Why) : $"{dig.People} digging, {Hours(dig.Hours)} left")}{(Digs.Length > 1 ? $"  (+{Digs.Length - 1} more)" : "")}"
        : Planned.Pieces > 0 ? FormattableString.Invariant($"Planned: {Planned.Pieces} {(Planned.Pieces == 1 ? "shape" : "shapes")}, {Planned.Volume:#,0} m3{(Planned.Pickaxes > 0 ? $", up to {Planned.Pickaxes} {(Planned.Pickaxes == 1 ? "pickaxe" : "pickaxes")}" : "")}. Select people and press F.")
        : Tool == Tool.Reinforce ? $"The one who reinforces must be within {DigWork.WallReach / 10:0} m of where you click."
        : Level < 0 ? "One level down [L]: point past a wall of your base for stairs or a ramp, [R] changes their width, or at the floor of a large room to dig right under it."
        : Level > 0 ? "One level up [L]: point past a wall of your base, near it for stairs, farther for a ramp. [R] changes their width."
        : "Click places a shape. Near another one it snaps to the wall; hold Ctrl to place it freely.";

    internal static string Reason(Stall why) => why switch
    {
        Stall.Walking => "on the way",
        Stall.Repairing => "repairing the pickaxe first",
        Stall.NoPickaxe => "stopped, no pickaxe",
        Stall.Hungry => "stopped, too hungry to dig",
        Stall.NoPath => "stopped, no way to get there",
        Stall.Down => "stopped, the diggers are down",
        Stall.JobsOff => "stopped, turn on JOBS for the diggers",
        Stall.Busy => "the diggers are busy with something else",
        Stall.Nobody => "nobody sent, select people and press F",
        Stall.Elsewhere => "the diggers are on another shape",
        Stall.Blocked => "waits for the way to it",
        _ => "nobody digging",
    };

    const int DropWait = 5000; // ms to press again
    static long _dropAsked;
    static bool DropAsked => _dropAsked > 0 && Environment.TickCount64 - _dropAsked < DropWait;

    /// In the room of the progress bar, while nobody is digging. For a single plan there is X.
    internal static bool OffersDrop => Droppable > 1 && !(Digs is [var dig, ..] && dig.People > 0);
    internal static string DropLabel => DropAsked ? $"Cancel all {Droppable}?" : "Cancel plans";
    internal const string DropTooltip = "Cancel every shape nobody started to dig. Press twice [Shift + X]";

    internal static void PressDrop()
    {
        if (DropAsked || Droppable == 0) (DropPlans, _dropAsked) = (true, 0);
        else _dropAsked = Environment.TickCount64;
    }

    static bool _confirmCleanup;

    /// With the "?" window open, the last line offers the way out of the mod: without it, the natural caves would stay behind as open pits.
    internal static bool OffersCleanup => Hosting && Guide.KeysOpen || (_confirmCleanup = false);
    internal const float CleanupLeft = 508;
    internal const string AnswerLabel = "Answer";
    internal static void PressAnswer() => Answer = true;
    internal static string CleanupText => _confirmCleanup ? "Fill in all natural caves for good? Your own digs stay. Save the game afterwards."
        : "Removing the mod? Close the natural caves first, or they stay behind as open pits.";
    internal static string CleanupLabel => _confirmCleanup ? "Yes, close them" : "Close all caves";

    internal static void PressCleanup()
    {
        if (_confirmCleanup) CloseCaves = true;
        _confirmCleanup = !_confirmCleanup;
    }

    internal static string ShapeTooltip(int i) => $"{Shape.All[i].Name}, {Shape.All[i].Scaled(Scale).Dimensions} [{i + 1}]";

    #endregion

    /// Three lines: the way to dig; the shapes and the size; what the aim says and how the dig is going.
    static void Draw(MeitouHudContext ctx, IMeitouCanvas ui)
    {
        if (_dock is not { LastBounds: var b }) return;
        if (Canvas?.GetValue(ui) is not KitCanvas canvas) return;
        var colors = ui.Tokens;
        float s = ui.Scale;
        UiRect R(float x, float y, float w, float h) => new(b.X + x * s, b.Y + y * s, w * s, h * s);

        bool Button(string id, UiRect r, string label, bool selected = false, bool disabled = false, string? tooltip = null) =>
            ui.Button(id, r, Words.Of(label), selected, disabled: disabled, tooltip: tooltip is null ? null : Words.Of(tooltip));

        for (int i = 0; i < WayCount; i++)
            if (Button("way" + i, R(12 + i * WayStep, 10, WayStep - 6, 24), Ways[i].Name, (int)Tool == i, tooltip: Ways[i].Tooltip)) Tool = (Tool)i;
        foreach (var c in Commands)
            if (Button(c.Id, R(c.X, 10, c.Width, 24), c.Label, disabled: !c.Enabled, tooltip: c.Tooltip)) c.Press();

        bool shapeless = Shapeless;
        for (int i = 0; i < Shape.All.Length; i++)
        {
            var r = R(12 + i * 96, 40, 90, 66);
            bool chosen = i == Index && !shapeless;
            if (Button("shape" + i, r, "", chosen, tooltip: ShapeTooltip(i))) Choose(i);
            foreach (var strip in Icon(Shape.All[i], new(r.X, r.Y + 4 * s, r.Width, 42 * s)))
                canvas.Renderer.Rect(strip, chosen ? new(0.45f, 0.75f, 1, 1) : colors.PaperLight with { W = shapeless ? 0.35f : 0.8f });
            canvas.DrawCenteredText(Words.Of(Shape.All[i].Name), new(r.X, r.Y + 47 * s, r.Width, 16 * s), 10.5f * s, chosen ? colors.PaperLight : colors.Main);
            canvas.DrawCenteredText((i + 1).ToString(), new(r.X + 2 * s, r.Y + 2 * s, 14 * s, 16 * s), 10.5f * s, colors.Main with { W = 0.8f });
        }

        if (Button("smaller", R(498, 40, 30, 20), "-", disabled: !CanShrink, tooltip: "Smaller [-] or [Shift + wheel]")) Resize(-ScaleStep);
        canvas.DrawCenteredText(Words.Of($"Size {Scale * 100:0}%"), R(528, 40, 90, 20), 12 * s, colors.PaperLight);
        if (Button("bigger", R(618, 40, 30, 20), "+", disabled: !CanGrow, tooltip: "Bigger [=] or [Shift + wheel]")) Resize(ScaleStep);
        if (Button("lower", R(498, 63, 30, 20), "-", disabled: !CanRaise || Roof == 0, tooltip: LowerTooltip)) Raise(-1);
        canvas.DrawCenteredText(Words.Of(RoofText), R(528, 63, 90, 20), 12 * s, CanRaise ? colors.PaperLight : colors.Main);
        if (Button("higher", R(618, 63, 30, 20), "+", disabled: !CanRaise || Roof == Shape.Roofs.Length - 1, tooltip: RaiseTooltip)) Raise(1);
        if (Button("level-below", R(498, 86, 30, 20), "-", disabled: !CanChangeLevel || Level == -1, tooltip: BelowTooltip)) ChangeLevel(-1);
        canvas.DrawCenteredText(Words.Of(LevelText), R(528, 86, 90, 20), 12 * s, CanChangeLevel ? colors.PaperLight : colors.Main);
        if (Button("level-above", R(618, 86, 30, 20), "+", disabled: !CanChangeLevel || Level == 1, tooltip: AboveTooltip)) ChangeLevel(1);

        string text = canvas.Renderer.FitText(Words.Of(Aim.Text), 636 * s, 12 * s);
        ui.Text(text, b.X + 12 * s, b.Y + 112 * s, 12, Aim.Error ? colors.BadBright : colors.PaperLight);
        if (OffersCleanup)
        {
            ui.Text(Words.Of(CleanupText), b.X + 12 * s, b.Y + 133 * s, 11, colors.Main);
            if (Button("cleanup", R(CleanupLeft, 130, 648 - CleanupLeft, 22), CleanupLabel, _confirmCleanup)) PressCleanup();
            return;
        }
        if (Offer is { } offer)
        {
            ui.Text(canvas.Renderer.FitText(Words.Of(offer), (CleanupLeft - 20) * s, 11 * s), b.X + 12 * s, b.Y + 133 * s, 11, colors.PaperLight);
            if (Button("answer", R(CleanupLeft, 130, 648 - CleanupLeft, 22), AnswerLabel, true)) PressAnswer();
            return;
        }
        if (OffersDrop)
        {
            ui.Text(canvas.Renderer.FitText(Words.Of(Status), (CleanupLeft - 20) * s, 11 * s), b.X + 12 * s, b.Y + 133 * s, 11, colors.Main);
            if (Button("drop", R(CleanupLeft, 130, 648 - CleanupLeft, 22), DropLabel, DropAsked, tooltip: DropTooltip)) PressDrop();
            return;
        }
        ui.Text(Words.Of(Status), b.X + 12 * s, b.Y + 133 * s, 11, colors.Main);
        if (Digs is [var dig, ..]) ui.ProgressBar("work", R(400, 136, 248, 10), dig.Progress);
    }

    /// Game hours, short.
    public static string Hours(float h) => h < 1 ? $"{MathF.Max(1, h * 60):0} min" : $"{h:0.#} h";

    /// The shape seen from above, with the entrance at the bottom, in strips from side to side.
    internal static IEnumerable<UiRect> Icon(Shape shape, UiRect r)
    {
        const int strips = 20;
        float depth = shape.End - shape.Start, wide = 0;
        for (int i = 0; i < strips; i++) wide = MathF.Max(wide, 2 * shape.HalfWidthAt(shape.Start + depth * (i + 0.5f) / strips));
        float u = MathF.Min(r.Height / 320, MathF.Min(r.Height * 0.94f / depth, r.Width * 0.8f / wide)), rowHeight = depth * u / strips;
        float bottom = r.Y + (r.Height + depth * u) / 2;
        for (int i = 0; i < strips; i++)
        {
            float half = shape.HalfWidthAt(shape.Start + depth * (i + 0.5f) / strips) * u;
            float y0 = MathF.Round(bottom - (i + 1) * rowHeight), y1 = MathF.Round(bottom - i * rowHeight); // whole pixels: strips without seams
            yield return new(r.X + r.Width / 2 - half, y0, 2 * half, y1 - y0);
        }
    }
}
