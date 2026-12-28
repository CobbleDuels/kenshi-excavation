using System.Numerics;
using System.Reflection;
using Meitou.Content;
using Meitou.Localisation;
using Meitou.Data.Ui;
using Meitou.Game;
using Meitou.Game.Tutorials;
using Meitou.Game.Ui;
using Meitou.Modding;

namespace Excavation;

/// The guide for newcomers: a line in the game's tutorial list and its window, with the mod's pages. The "?" button opens it on the keys.
/// It stays out of the game's catalog because the tutorial file only accepts the game's own numbers: without the mod, it would reset them all.
public static class Guide
{
    const string Title = "How to dig a base", FileName = "excavation-guide.txt";

    enum State { Waiting, Listed, Dismissed }

    static State _state;
    static bool _open, _keysOnly;
    static int _page;
    static long _flash;
    static string? _action;
    static TutorialPanel? _panel;
    static readonly FieldInfo? Player = Hooks.Find(() => Hooks.UniqueField(typeof(TutorialPanel), typeof(PlayerInterface)));
    static readonly FieldInfo? TutorialList = Hooks.Find(() => Hooks.UniqueField(typeof(TutorialPanel), typeof(TutorialManager)));

    static string FilePath => DataFolder.Folder(FileName);

    public static void Install(ModContext c)
    {
        if (Player is null)
        {
            Hooks.Disable(c, "digging guide", "tutorial player field unavailable.");
            return;
        }
        try { _state = Enum.TryParse(File.ReadAllText(FilePath), out State e) ? e : State.Listed; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _state = State.Waiting; }
        if (TutorialList is null) Hooks.Disable(c, "the digging guide's tutorial list entry", "tutorial manager field unavailable.");
        if (Hooks.Part(c, "TutorialPanel.AddTutorialPanel", () => Hooks.Patch(c, typeof(TutorialPanel), nameof(TutorialPanel.AddTutorialPanel), postfix: new(typeof(Guide), nameof(Draw)))))
            c.AddUi(new Actions());
    }

    sealed class Actions : IUiExtension
    {
        public string Id => "excavation-guide";
        public void Register(UiRegistration registration) => _action = registration.RegisterAction("page", ctx => Clicked(ctx.Argument));
    }

    static void ChangeState(State next)
    {
        _state = next;
        try { File.WriteAllText(FilePath, next.ToString()); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // it just shows up again next time
    }

    /// Entered digging mode or got a pickaxe: the line shows up, only once.
    public static void Introduce()
    {
        if (_state == State.Waiting) ChangeState(State.Listed);
    }

    public static bool Close()
    {
        bool wasOpen = _open;
        _open = false;
        return wasOpen;
    }

    public static bool KeysOpen => _open && _keysOnly;

    /// The "?" button: opens on the keys; PREVIOUS goes back to the rest of the guide.
    public static void ToggleKeys()
    {
        if (Close()) return;
        (_open, _keysOnly, _page) = (true, true, Pages().Length - 1);
    }

    static string[] Pages()
    {
        static string T(string key) => $"[{key}]";
        string g = T(DigMode.KeyName);
        return
        [
            $"The land itself can be your base: halls inside a mountain, pits in the ground, ramps between levels.\n\nEveryone who digs must carry a Pickaxe. It does not need to be equipped. Mechanical shops, adventure shops and stone camps sell them; caves sometimes hide a worn one.\n\nPress {g} or the Dig button to start.",
            $"PLAN\n\nPick a shape, point at a rock wall and click to place it. Blue shows exactly what will be dug.\n\n{T("Tab")} changes the way to dig: into rock, straight down, or a ramp from the selected person to the cursor.\n\n{T("R")} turns the shape. {T("H")} raises the roof for taller buildings: it takes much more digging and a taller mountain.\n\nPlanning is free and nobody digs yet.",
            $"CONNECT\n\nPoint at the wall of a shape, planned or already dug, and the next one snaps to it. Rooms and tunnels become one base.\n\nHold {T("Ctrl")} to place a shape freely. A red shape lost its connection: {T("X")} removes it.",
            $"SEND PEOPLE\n\nSelect people and click a planned shape. They open the way to it first, then dig it.\n\nOr press {T("F")} to dig everything planned. A team splits up between the shapes it can reach.",
            "IT IS HARD WORK\n\nOne untrained person may need most of a day for a tunnel. Labouring and Strength make it faster.\n\nThe rock leaves some Raw Stone on the floor. Whoever has the job of hauling to a stone storage nearby picks it up.\n\nPickaxes wear down and break. Right-click a worn one in the backpack to repair it with Iron Plates.\n\nDigging makes people hungry very quickly, and the starving stop working. Bring food, and lanterns: it is dark in there.",
            "SOUND AND OWNERSHIP\n\nPickaxe strikes come from the direction of the work and sound muffled through rock. The Digging sounds setting controls their volume.\n\nOn a server, the faction owns the dig. Allies can join onto it. Only your faction can order or cancel its work, and Undo acts on your own last shape.\n\nPoint at a dig of yours and press [T] to offer the whole base, with what you built inside, to another clan. A player of that clan has to accept.",
            $"BREACHING\n\nIf server Breaching is on, a tunnel can break into an online enemy clan's base during war. The last wall takes three times the work and is louder. The last stretch slopes to the defender's floor if there is room. A breach makes a map mark for the defender.\n\nReinforce makes a room of yours three times harder to break into: choose it, select someone nearby carrying Iron Plates and click the floor.\n\nTo seal a breach, select idle people within {DigWork.WallReach / 10:0} m, on your side, and click it. Keep the entrance clear until they finish.",
            $"LEVELS\n\nPress {T("L")} for one level down or up. Point past a wall of your base: near it you get stairs, farther away a ramp.\n\nPoint at the floor of a large finished room, one level down, to dig another room right under it. A ramp opens in the floor above. Both rooms keep their buildings, and the lower one has to be filled in before the upper one.",
            "BUILDINGS\n\nPlace a building inside a dig or a cave. If it does not fit, the rock opens a hall around it, deep enough for all of it, with a way down. Several buildings can share a hall. Dismantle the last one, pick up what lies on the floor, and the hall closes.\n\nPlace a building on a slope too steep for it and the mountain closes around its walls. Where it can stand as it is, the land stays as it is.\n\nA gate placed at a mouth turns to fit it, and the rock closes around its frame.",
            "CAVES\n\nThe map marks the caves you find and who was last seen there.\n\nClear one and the nearest town thanks you, but in a few days bandits or animals of the region move in. Build inside or put a gate at its mouth and the cave is your base. A locked gate keeps animals out.\n\nBy day its people hunt and rob nearby. Deep rock shelters from acid rain and dust.",
            "WHAT CAVES HOLD\n\nIron: some caves end in a rich vein. It runs out, and factions send people to fight you for it.\n\nPeople: prisoners to free, a lost explorer who waits for an escort, caravans that come in from a storm.\n\nTowns: a few large caves hold a town, with guards, a shop and people looking for work. Bring its leader what they ask for and it grows. Travelers and people in bars may tell you of one: a rough area goes on your map. Now and then somebody born in one offers to lead you there. Some towns have thieves, stop them and the goods are yours again. Lawless ones sell anything, but their guards forgive nothing.",
            "A TOWN OF YOUR OWN\n\nClear a cave, build a bed in it and press [U]: 2 Building Materials and 2 Iron Plates found a town. With a free bed and food put by, people come to ask for a place.\n\nEveryone eats every day, and without food they starve to death. A farmer feeds three or four. You choose what each one does: diggers dig the rooms you plan next to the cave, with pickaxes that a smith makes from the town's iron, a caravan sells or you bring. Build them machines and they work there.\n\nCouples have children, who take after both parents and grow up in 24 days. Nothing spares them what can happen to the grown.\n\nPeoples differ. Skeletons eat nothing, work at night too and are mended by a smith or technician with iron, not by a medic; their workshop can build new ones, and on a Skeleton Repair Bed you can watch it. A hive with a prince draws more hivers.",
            "DEFENCE\n\nThe bigger your town, the more often it is attacked and by more people. You hear of it a few hours before; a scout sees them sooner. Some want to be paid and wait at the mouth of the cave: pay, haggle or refuse.\n\nGuards need weapons: a smith makes them from the town's iron, or you bring them. Count on one trained guard for every five people, and more while they are green. A shut gate helps, and so do walls and turrets. If you are away, the strength of both sides decides, and a lost fight costs goods and lives.\n\nTowns of strangers live by themselves. Help them and they trust you, sell to you and listen to you. From trust 80 on you can protect one: it pays you, and you have to be there when it calls.",
            $"{g}  Digging mode on / off\n{T("1 - 5")}  Shape\n{T("Tab")}  Into rock, down, ramp or Reinforce\n{T("- / =")} or {T("Shift + wheel")}  Size\n{T("H")}  Roof height\n{T("R")}  Turn the shape\n{T("L")} or {T("Alt + wheel")}  One level down or up\n{T("Click")}  Place a shape, send people to a planned one, or seal a breach\n{T("Ctrl + click")}  Place without snapping\n{T("F")}  Dig everything planned\n{T("U")}  Window of an underground town\n{T("X")}  Remove the shape under the cursor, or fill in a finished one\n{T("Shift + X")}  Cancel all plans not started, press twice\n{T("Z")}  Undo the last shape\n{T("T")}  Give a base to another clan, or answer an offer",
        ];
    }

    #region Hooks into the tutorial panel

    /// How many lines the game shows; null when its list is off.
    static int? Listed(TutorialPanel panel) => TutorialList!.GetValue(panel) is TutorialManager { Enabled: true } list ? list.Active.Count : null;

    static void Draw(TutorialPanel __instance, List<UiControl> controls)
    {
        var player = (PlayerInterface)Player!.GetValue(__instance)!;
        if (_action is null || __instance.TutorialLineLayout is null || __instance.TutorialPanelLayout is not { } layout || !player.Viewer.Exists || player.CharacterEditor.EditorOpen) return;
        _panel = __instance;
        if (__instance.TutorialShown is not null) _open = false;

        if (_state == State.Listed && TutorialList is not null && Listed(__instance) is { } above)
        {
            float tallness = MathF.Round(TutorialPanel.TutorialLineHeight * player.UiScale), wide = MathF.Round(player.Width * TutorialPanel.TutorialListWidth);
            float y = player.Height * TutorialPanel.TutorialListHeight - (above + 1) * tallness;
            var line = __instance.TutorialLine(new(0, Words.Of(Title), wide, tallness, y, player.UiScale, __instance.TutorialLineLayout, player.UiResources.Layers, Loc.Language));
            foreach (var control in line)
                controls.Add(control with
                {
                    Name = control.Name.Replace("tutorial-0-", "tutorial-excavation-", StringComparison.Ordinal),
                    Action = control.Action == "meitou:tutorial" ? _action : control.Action,
                    Argument = control.Action == "meitou:tutorial" ? control.Argument.Split(':')[0] : control.Argument,
                });
            if (_flash == 0)
            {
                _flash = Environment.TickCount64;
                player.InterfaceSounds.Sound("Thing_Complete");
            }
            float glow = 1 - (Environment.TickCount64 - _flash) / 1000f;
            if (glow > 0) controls.Add(new("tutorial-excavation-flash", "Widget", new UiRect(0, y, wide, tallness), "", "", "", true, new Dictionary<string, string>(), new Vector4(1, 1, 1, glow), Pickable: false));
        }

        if (!_open) return;
        string[] pages = Pages();
        bool last = _page == pages.Length - 1;
        var b = new UiBindings { TextHeight = c => player.UiTextHeight(c, player.StandardPixels) };
        b.Hidden.Add("TooltipsPanel");
        b.Text["TutorialWindow"] = Words.Of(last ? "Digging keys" : Title);
        b.Text["TutorialDescription"] = Words.Of(pages[_page]);
        b.Text["PagingText"] = $"{_page + 1} / {pages.Length}";
        b.Text["NextTutorialButton"] = Words.Of(!last ? "CONTINUE" : _keysOnly ? "CLOSE" : "FINISH");
        b.Text["DismissButton"] = Words.Of("DISMISS");
        if (last || _keysOnly) b.Hidden.Add("DismissButton");
        if (_page == 0) b.Disabled.Add("PrevTutorialButton");
        foreach (var c in MyGuiPresentation.Arrange(layout, player.Width, player.Height, b, player.UiResources.Layers))
        {
            string? button = c.Name switch { "NextTutorialButton" => "next", "PrevTutorialButton" => "prev", "DismissButton" => "dismiss", _ => null };
            if (button is null && c.Action.StartsWith("mygui:close", StringComparison.Ordinal)) button = "hide";
            var control = c with { Name = c.Name.Length > 0 ? "tutorial-window-" + c.Name : c.Name };
            if (button is not null) control = control with { Action = _action, Argument = button };
            else if (c.Name == "Root") control = control with { Pickable = false };
            controls.Add(control);
        }
    }

    static void Clicked(string argument)
    {
        if (_panel is not { } panel || Player?.GetValue(panel) is not PlayerInterface player) return;
        player.InterfaceSounds.Sound("General_Click");
        switch (argument)
        {
            case "open":
                panel.TutorialShown = null;
                (_open, _keysOnly, _page) = (true, false, 0);
                break;
            case "next" when _page < Pages().Length - 1: _page++; break;
            case "next" when _keysOnly: _open = false; break;
            case "prev": _page = Math.Max(0, _page - 1); break;
            case "hide": _open = false; break;
            default: // FINISH, DISMISS or the X of the line
                _open = false;
                ChangeState(State.Dismissed);
                break;
        }
    }

    #endregion
}
