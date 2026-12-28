using System.Numerics;
using Meitou.Data.Ui;
using Meitou.Game.Host.Input;
using Meitou.Game.Ui;
using Meitou.Modding;
using Meitou.Simulation;

namespace Excavation;

/// The window of an underground town, in both looks of the interface. It only shows what the server tells and asks it for things: a town of
/// strangers decides for itself, and what cannot be done there is greyed out with the reason.
sealed class TownScreen(ModContext c) : IUiExtension
{
    const string Font = "Kenshi_StandardFont_Medium";
    const float TextScale = 0.1f, LineHeight = 16; // the size of the HUD's text, as in ClassicPanel
    const float Width = 620, Height = 404, Side = 16;
    const float Asking = 250; // how near one has to stand

    static readonly Vector4 Dim = new(0.6f, 0.58f, 0.53f, 1), Lit = new(0.87f, 0.84f, 0.75f, 1), Bad = new(0.9f, 0.38f, 0.28f, 1), Fine = new(0.55f, 0.72f, 0.42f, 1);
    internal static string Asked(DefenceTold d) => d.Kind switch { Toll.Food => $"{d.Price} meals", Toll.Iron => $"{d.Price} Iron Plates", _ => $"c.{d.Price}" };

    static readonly string[] GoodIcons = ["materials", "iron", "fabrics", "food", "books"];
    static readonly string[] Tabs = ["Overview", "Stores", "Residents", "Research", "Rooms", "Defence"], GoodNames = ["Building Materials", "Iron Plates", "Fabrics", "Food", "Books"];

    static CharacterId? _of;
    static string? _own; // the cave of a town of the player's, or "" for the page where one is founded
    static string _sure = ""; // what has been pressed once and takes a second press
    static ModKeyAction _key = null!;
    internal static int Tab, Page;
    const int Rows = 10;

    static readonly Dictionary<string, Action> _presses = [];
    string _press = "", _button = "", _label = "", _centered = "", _frame = "", _empty = "", _filled = "", _ink = "";

    public string Id => "excavation-town";

    internal static bool Shown => _of is not null || _own is not null;

    internal static void Install(ModContext c)
    {
        _key = c.AddKeyAction("town", "Underground town", context =>
        {
            if (Shown) Close();
            else if (Mine(context.Snapshot) is { By: var by } there && by != CharacterId.None) OpenOwn(there.Cave);
            else if (Nearest(context.Snapshot) is { } council) Open(council.Npc);
            else OpenOwn(Mine(context.Snapshot)?.Cave ?? "");
        }, Key.U);
        Send = c.Enqueue;
        c.AddUi(new TownScreen(c));
    }

    internal static void Open(CharacterId leader) => (_of, _own, _sure, Tab, Page) = (leader, null, "", 0, 0);

    internal static void OpenOwn(string cave) => (_of, _own, _sure, Tab, Page) = (null, cave, "", 0, 0);

    internal static void Close() => (_of, _own) = (null, null);

    /// The town of the player's where somebody of theirs is, or else the first they have.
    static ColonyTold? Mine(WorldSnapshot snapshot) => snapshot.Extra<Colonies>()?.All.Where(c => c.Clan == snapshot.Viewer.Faction).MinBy(c => c.By == CharacterId.None ? 1 : 0);

    static Vector3? At(WorldSnapshot snapshot, CharacterId id)
    {
        foreach (var who in snapshot.Characters) if (who.Id == id) return who.Position;
        return null;
    }

    /// The town whose leader is closest to one of the player's people.
    static Council? Nearest(WorldSnapshot snapshot) => snapshot.Extra<Councils>()?.All.MinBy(t => Closest(snapshot, t.Npc)?.Far ?? float.MaxValue);

    /// Of the viewer's clan, and taking orders: not the people another mod keeps in it.
    static bool Mine(WorldSnapshot snapshot, CharacterSnapshot who) => who.IsPlayer && who.Faction == snapshot.Viewer.Faction && !snapshot.IndependentSquads.Any(s => s.Members.Contains(who.Id));

    static (CharacterId Id, float Far)? Closest(WorldSnapshot snapshot, CharacterId leader)
    {
        if (At(snapshot, leader) is not { } there) return null;
        (CharacterId, float)? best = null;
        foreach (var who in snapshot.Characters)
            if (Mine(snapshot, who) && Vector3.Distance(who.Position, there) is var far && !(best?.Item2 <= far)) best = (who.Id, far);
        return best;
    }

    public void Register(UiRegistration registration)
    {
        _press = registration.RegisterAction("press", a =>
        {
            if (!_presses.TryGetValue(a.Argument, out var press)) return;
            c.PostInterfaceSound("General_Click");
            press();
        });
        string Style(string name, UiStyle style) => registration.RegisterStyle(name, style with { FontName = Font, TextScale = TextScale });
        _button = Style("button", new() { Skin = "Kenshi_Button1Skin", TextAlign = "Center", Text = Dim, Hover = new(0.8f, 0.62f, 0.3f, 1) });
        _label = Style("label", new() { Text = Lit });
        _centered = Style("centered", new() { Text = Lit, TextAlign = "Center" });
        _frame = Style("frame", new() { Skin = "Kenshi_FloatingPanelSkin" });
        _empty = Style("empty", new() { Skin = "Kenshi_ProgressBarEmptySkin" });
        _filled = Style("filled", new() { Skin = "Kenshi_ProgressBarFilledSkin" });
        _ink = Style("ink", new() { Background = Lit });
        registration.AddKeyInput(input =>
        {
            if (!Shown || input.Key != Key.Escape) return false;
            Close();
            return true;
        });
        registration.Contribute(UiSlots.Overlay, Window, order: 50);
    }

    /// Set by the game view each frame: what is known of the world and how to ask for something.
    internal static WorldSnapshot? Snapshot;
    internal static CharacterId Selected = CharacterId.None;
    internal static Action<SimCommand>? Send;

    static float Unit(UiFrameContext frame) => frame.Measure("0", Font, TextScale).Y is > 0 and var height ? height / LineHeight : frame.Viewport.Height / 900;

    UiNode Window(UiFrameContext frame)
    {
        _presses.Clear();
        if (!Shown || Snapshot is not { } snapshot) return new("town") { Visible = false };
        var own = _own is { Length: > 0 } ? snapshot.Extra<Colonies>()?.All.FirstOrDefault(c => c.Cave == _own && c.Clan == snapshot.Viewer.Faction) : null;
        // The town that was just founded takes the place of the page where it was.
        if (_own == "" && Mine(snapshot) is { } born && _sure == "found") (own, _own, _sure) = (born, born.Cave, "");
        var leader = _of ?? CharacterId.None;
        bool founding = _own == "";
        if ((own?.Town ?? (_of is null ? null : CouncilUi.Of(snapshot, leader)) ?? (founding ? new Council(CharacterId.None, "A town of your own", "", 0, -1, []) : null)) is not { } town)
        {
            Close(); // out of sight, or fallen
            return new("town") { Visible = false };
        }
        var screen = frame.Viewport;
        float s = MathF.Min(Unit(frame), MathF.Min(screen.Width / (Width + 20), screen.Height * 0.72f / Height));
        UiPlacement At(float x, float y, float w, float h) => new(MathF.Round(w * s), MathF.Round(h * s), MathF.Round(x * s), MathF.Round(y * s));
        var window = new UiNode("town")
        {
            Style = _frame,
            Placement = At(0, 0, Width, Height) with { Left = MathF.Round((screen.Width - Width * s) / 2), Top = MathF.Round(MathF.Max(0, screen.Height * 0.4f - Height * s / 2)) },
        };

        void Text(string id, float x, float y, float w, string text, Vector4? color = null, bool centered = false) =>
            window.Children.Add(new(id, UiNodeKind.Label) { Placement = At(x, y, w, 20), Text = Words.Of(text), Style = centered ? _centered : _label, TextColour = color });
        void Button(string id, float x, float y, float w, string text, Action press, string tooltip = "", bool chosen = false, bool enabled = true)
        {
            _presses[id] = press;
            var button = new UiNode(id, UiNodeKind.Button)
            {
                Placement = At(x, y, w, 24), Style = _button, Text = Words.Of(text), Action = _press, Argument = id, Tooltip = Words.Of(tooltip), Enabled = enabled,
                TextColour = chosen ? Lit : null, Opacity = enabled ? 1 : 0.5f,
            };
            if (chosen) button.Children.Add(new(id + "-on") { Placement = new(new(-12, 1), 2, 6, Bottom: 2), Style = _ink, Pickable = false });
            window.Children.Add(button);
        }
        void Bar(string id, float x, float y, float w, float part)
        {
            var bar = new UiNode(id) { Placement = At(x, y + 3, w, 12), Style = _empty, Pickable = false };
            if (part > 0.01f) bar.Children.Add(new(id + "-fill") { Placement = new(new(0, Math.Clamp(part, 0, 1)), UiLength.Fill), Style = _filled, Pickable = false });
            window.Children.Add(bar);
        }

        void Icon(string id, float x, float y, string name) =>
            window.Children.Add(new(id, UiNodeKind.Image) { Placement = At(x, y, 20, 20), Image = Path.Combine(c.Folder, "icons", name + ".png") });

        Text("title", Side, 10, Width - 2 * Side - 40, town.Town, centered: false);
        Button("close", Width - Side - 28, 8, 28, "X", Close);
        if (founding)
        {
            Found(snapshot);
            return window;
        }
        for (int i = 0; i < Tabs.Length; i++)
        {
            int tab = i;
            Button("tab" + i, Side + i * 99, 38, 93, Tabs[i], () => (Tab, Page, _sure) = (tab, 0, ""), chosen: Tab == i);
        }

        // Who does the talking: the closest one to the leader.
        var closest = own is null ? Closest(snapshot, leader) : own.By != CharacterId.None ? (own.By, 0) : Anybody(snapshot);
        bool near = own is null ? closest?.Far <= Asking : own.By != CharacterId.None;
        string away = near ? "" : own is null ? "Somebody of yours has to stand by the leader." : "Somebody of yours has to be in the town.";
        void Run(ColonyDo what, int a = 0, int b = 0, string room = "")
        {
            if (own is not null && closest is { } by) Send?.Invoke(new RunTown(own.Cave, by.Id, what, a, b, room) { Tick = 0 });
        }
        void Twice(string id, float x, float y, float w, string text, string sure, Action press, string tooltip = "")
        {
            bool asked = _sure == id;
            Button(id, x, y, w, asked ? sure : text, () =>
            {
                _sure = asked ? "" : id;
                if (asked) press();
            }, tooltip, chosen: asked);
        }
        void Trade(int good, int count)
        {
            if (own is not null)
            {
                Run(count > 0 ? ColonyDo.Give : ColonyDo.Take, good, Math.Abs(count));
                return;
            }
            if (closest is { } by) Send?.Invoke(new TradeWithTown(leader, by.Id, (byte)good, count) { Tick = 0 });
        }
        void Ask(CouncilAsk what)
        {
            if (closest is { } by) Send?.Invoke(new AskCouncil(leader, by.Id, what) { Tick = 0 });
        }

        var n = town.Numbers;
        int trust = town.Trust.FirstOrDefault(t => t.Faction == snapshot.Viewer.Faction).Trust, food = town.Stock[(int)Good.Food];
        float days = n.Eaten > 0 ? food * 10f / n.Eaten : 99;
        float y = 78;
        void Row(string id, string name, string value, Vector4? color = null, float? part = null, string icon = "")
        {
            if (icon.Length > 0) Icon(id + "-icon", Side, y - 1, icon);
            float inset = Tab == 0 ? 28 : 0;
            Text(id, Side + inset, y, 180 - inset, name, Dim);
            if (part is { } p) Bar(id + "-bar", Side + 184, y, 130, p);
            float x = Side + (part is null ? 184 : 324);
            Text(id + "-value", x, y, Width - Side - x, value, color ?? Lit);
            y += Tab == 1 ? 24 : Tab == 0 ? 25 : 26;
        }
        if (Tab == 0)
        {
            int level = TownLevels.Town(town.Points), more = TownLevels.Next(town.Points);
            Row("level", "Level of the town", more > 0 ? $"{level} of {TownLevels.MostTown}, {more - town.Points} points to the next" : $"{level}, the highest", icon: "level");
            Row("people", "People", n.Away > 0 ? $"{n.People} people, {n.Away} families gone" : $"{n.People}", n.Away > 0 ? Bad : null, icon: "people");
            Row("rooms", "Rooms dug", own is not null ? $"{n.Rooms}" : n.Digging ? $"{n.Rooms} of {n.MostRooms}, digging one more" : $"{n.Rooms} of {n.MostRooms}", icon: "rooms");
            Row("food", "Food", n.Eaten == 0 ? "enough" : n.Hungry > 0 ? $"short for {n.Hungry} days" : $"for {days:0} days", n.Hungry > 0 ? Bad : days < 3 ? Bad : null, days / (float)TownEconomy.MostDays, icon: "food");
            Row("deaths", "Starved to death", n.NextDeath >= 0 ? $"{n.Deaths}. Without food, one more in {n.NextDeath} hours" : n.Deaths > 0 ? $"{n.Deaths}" : "nobody", n.NextDeath >= 0 ? Bad : null, icon: "deaths");
            if (own is null) Row("trust", "Trust in you", $"{trust} of 100", null, trust / 100f);
            if (own is null && town.Protector < 0 && trust >= TownPact.Asks) Button("protect", Side + 440, y - 28, 148, "Protect them", () => Ask(CouncilAsk.Protect), near ? "They always listen to you and put cats by for you. You owe them help when they are attacked." : away, enabled: near);
            else if (own is null && town.Protector == snapshot.Viewer.Faction) Button("tribute", Side + 440, y - 28, 148, $"Your share: c.{town.Tribute}", () => Ask(CouncilAsk.Tribute), near ? "They count on you." : away, enabled: near && town.Tribute > 0);
            if (own is not null) Row("beds", "Beds", $"{own.Beds} beds, {Math.Max(0, own.Beds - n.People)} free", own.Beds <= n.People ? Bad : null, icon: "beds");
            if (own is not null)
            {
                int asking = own.People.Count(p => p.Price >= 0);
                Row("asking", "Asking for a place", asking > 0 ? $"{asking}, in the tab of the residents" : own.Beds <= n.People ? "nobody comes without a free bed" : days < 3 || food < 10 ? "nobody comes without food put by" : "nobody yet", asking > 0 ? Fine : null, icon: "people");
                Button("feed", Side, Height - 72, 280, "Give 10 meals", () => Trade((int)Good.Food, 10), near ? "The smallest pieces first, from who is in the town." : away, enabled: near);
                Twice("abandon", Side + 296, Height - 72, 292, "Give up the town", "Everybody leaves. Sure?", () => Run(ColonyDo.Abandon));
            }
            else
            {
                Row("next", "Next room", town.Next < 0 ? "nothing planned" : UseNames[town.Next]);
                Row("need", "They need", town.Left > 0 ? $"{town.Left} {town.Item}" : n.Hungry > 0 || days < 3 ? "food" : "nothing", town.Left > 0 || days < 3 ? Bad : Fine, icon: "materials");
                Row("state", "Digging", n.Hungry > 0 || n.Away > 0 ? "stopped: people are hungry" : n.Digging ? "at work" : days < TownEconomy.ReserveDays ? "waits for food" : town.Left > 0 ? "waits for goods" : n.Rooms >= n.MostRooms ? "no place for more" : "soon",
                    n.Hungry > 0 || n.Away > 0 ? Bad : null, icon: "pickaxe");
                Button("give", Side, Height - 72, 280, town.Left > 0 ? $"Give {town.Left} {town.Item}" : "Give what they need", () => Ask(CouncilAsk.Give), near ? "Takes it from who stands by the leader." : away, enabled: near && town.Left > 0);
                Button("feed", Side + 296, Height - 72, 292, "Give food for a day", () => Trade((int)Good.Food, Math.Max(1, n.Eaten / 10)), near ? "The smallest pieces first, from who stands by the leader." : away, enabled: near && n.Eaten > 0);
            }
        }
        else if (Tab == 4)
        {
            bool heard = town.Voices.Contains(snapshot.Viewer.Faction);
            string say = own is not null ? "" : away.Length > 0 ? away : !heard ? "Help them first: a room or its goods earn you a say." : "";
            if (town.Rooms.Length == 0) Text("none", Side, y, 560, own is null ? "They have not dug a room yet." : "Dig rooms joined to the cave: they become rooms of the town.", Dim);
            for (int i = 0; i < town.Rooms.Length && i < 9; i++)
            {
                var room = town.Rooms[i];
                if (own is null || room.Done >= 0) Text("room" + i, Side, y, 150, UseNames[(int)room.Use]);
                else
                {
                    var next = Uses(town).SkipWhile(u => u != room.Use).Skip(1).FirstOrDefault(Uses(town)[0]);
                    Button("use" + i, Side, y - 3, 150, UseNames[(int)room.Use], () => Run(ColonyDo.Use, (int)next, room: room.Id), "Press for another use. What it was improved for is lost.");
                }
                Text("rank" + i, Side + 156, y, 60, $"level {room.Level}", Dim);
                Text("worth" + i, Side + 224, y, 250, Worths[(int)room.Use], Dim);
                if (room.Done >= 0) Bar("work" + i, Side + 484, y, 104, room.Done / 100f);
                else
                {
                    var cost = TownLevels.Cost(room.Level);
                    string why = room.Lack != RoomLack.None ? RoomLacks[(int)room.Lack] : say.Length > 0 ? say : own is not null ? "" : "Costs you a say.";
                    Button("improve" + i, Side + 484, y - 3, 104, room.Level >= TownLevels.MostRoom ? "best" : "Improve", () => { if (own is not null) Run(ColonyDo.Improve, room: room.Id); else if (closest is { } by) Send?.Invoke(new ImproveRoom(leader, by.Id, room.Id) { Tick = 0 }); },
                        (room.Level >= TownLevels.MostRoom ? "" : Words.Of($"{cost.Materials} Building Materials, {cost.Iron} Iron Plates and {cost.Hours} hours of work.") + " ") + Words.Of(why), enabled: room.Lack == RoomLack.None && say.Length == 0);
                }
                y += 23;
            }
            y = Math.Max(y + 6, 262);
            Text("peoples", Side, y, 560, "Rooms of one people: only they can work there.", Dim);
            y += 22;
            for (int i = 0; i < TownLevels.Peoples.Length; i++)
            {
                var use = TownLevels.Peoples[i];
                var (living, lack) = town.Peoples[i];
                Text("people" + i, Side, y, 168, UseNames[(int)use]);
                Text("lack" + i, Side + 172, y, 304, lack switch
                {
                    PeopleLack.None => PeopleWorths[i], PeopleLack.Built => "they have one", PeopleLack.Level => $"from level {TownLevels.PeopleLevel} of the town on",
                    PeopleLack.People => $"{living} of {TownLevels.PeopleNeeded} {PeopleNames[i]} live here", _ => $"needs research: {TownStudies.All[(int)TownLevels.Learned(use)].Name}",
                }, lack == PeopleLack.None ? Fine : Dim);
                string why = lack != PeopleLack.None ? "Not yet." : say.Length > 0 ? say : town.Next < 0 ? "They are not choosing a room now." : "Costs you a say.";
                if (own is null) Button("dig" + i, Side + 484, y - 3, 104, "Dig next", () => Ask((CouncilAsk)((int)CouncilAsk.Home + (int)use)), why, chosen: town.Next == (int)use, enabled: lack == PeopleLack.None && say.Length == 0 && town.Next >= 0 && town.Next != (int)use);
                else if (use == RoomUse.Machines && lack == PeopleLack.Built)
                {
                    if (own.Frame == FrameLack.Busy) Bar("frame", Side + 484, y, 104, own.FrameDone / 100f);
                    else Button("frame", Side + 484, y - 3, 104, "Build one", () => Run(ColonyDo.Assemble), Words.Of($"A new skeleton: {Peoples.FrameIron} Iron Plates, {Peoples.FrameMaterials} Building Materials and ten days of a technician.") + " " + Words.Of(FrameLacks[(int)own.Frame]), enabled: own.Frame == FrameLack.None);
                }
                y += 23;
            }
        }
        else if (Tab == 3)
        {
            bool heard = town.Voices.Contains(snapshot.Viewer.Faction);
            bool Knows(Study s) => town.Studied[(int)s] >= 100;
            for (int b = 0; b < TownStudies.Branches.Length; b++) Text("branch" + b, Side + b * 200, y - 4, 188, TownStudies.Branches[b], Dim, centered: true);
            for (int i = 0; i < TownStudies.Count; i++)
            {
                var study = (Study)i;
                float x = Side + TownStudies.BranchOf(study) * 200, at = y + 18 + TownStudies.Level(study) * 50;
                bool now = town.Studying == i, open = !Knows(study) && Array.TrueForAll(TownStudies.Before(study), Knows);
                string does = $"{Words.Of(TownStudies.All[i].Does)} ", cost = Words.Of($"{TownStudies.Days(study):0} days of a researcher, books: {TownStudies.Books(study)}.");
                string why = Knows(study) ? "They know this." : now ? "They are at it." : !open ? "Needs: " : own is not null ? "" : away.Length > 0 ? away : !heard ? "Help them first: a room or its goods earn you a say." : "Costs you a say.";
                string needs = open || Knows(study) ? "" : string.Join(", ", TownStudies.Before(study).Where(p => !Knows(p)).Select(p => Words.Of(TownStudies.All[(int)p].Name)));
                Button("study" + i, x, at, 188, TownStudies.All[i].Name, () => { if (own is not null) Run(ColonyDo.Research, (int)study); else if (closest is { } by) Send?.Invoke(new ChooseStudy(leader, by.Id, (byte)study) { Tick = 0 }); },
                    does + cost + " " + Words.Of(why) + needs, chosen: now, enabled: Knows(study) || now || open && (own is not null || near && heard));
                if (Knows(study)) Text("known" + i, x, at + 24, 188, "known", Fine, centered: true);
                else if (now || town.Studied[i] > 0) Bar("done" + i, x + 14, at + 22, 160, town.Studied[i] / 100f);
                else
                {
                    // What another branch has to find out first is named, or nobody would know.
                    string other = string.Concat(TownStudies.Before(study).Where(p => TownStudies.BranchOf(p) != TownStudies.BranchOf(study) && !Knows(p)).Select(p => " + " + Words.Of(TownStudies.All[(int)p].Name)));
                    Text("cost" + i, x + 14, at + 24, 174, Words.Of($"books: {TownStudies.Books(study)}") + other, Dim, centered: true);
                }
                if (TownStudies.Before(study).FirstOrDefault(p => TownStudies.BranchOf(p) == TownStudies.BranchOf(study), study) is var under && under != study)
                    window.Children.Add(new("way" + i) { Placement = At(x + 5, at - 26, 2, 26), Style = _ink, Opacity = Knows(under) ? 1 : 0.35f, Pickable = false });
            }
            Text("lack", Side, Height - 54, Width - 2 * Side, LackNames[(int)town.Lack], Bad, centered: true);
        }
        else if (Tab == 5)
        {
            var d = town.Defence;
            Row("guards", "Guards", d.Guards == 0 ? "nobody" : own is null || d.Armed == d.Guards ? $"{d.Guards}" : $"{d.Guards}, {d.Guards - d.Armed} without a weapon", d.Guards == 0 || d.Armed < d.Guards ? Bad : null);
            Row("gate", "Gate", d.Gated ? "there is one: shut, it helps" : "none at the mouth", d.Gated ? null : Dim);
            Row("might", "Strength of the town", $"{d.Might}", d.Who.Length > 0 && d.Might < d.Threat ? Bad : null);
            Row("raid", "Who is coming", d.Who.Length == 0 ? own is null ? "nobody that they know of" : "nobody that you know of" : d.Asking ? $"{d.Who}: they want to talk" : d.Here ? $"{d.Who}: they are here" : $"{d.Who}, in {d.Hours} hours", d.Who.Length > 0 ? Bad : Fine);
            if (d.Who.Length > 0) Row("threat", "Their strength", $"{d.Threat}, {d.Size} of them");
            y = 214;
            if (own is not null)
            {
                Text("posts", Side, y, 180, "The guards stand", Dim);
                for (int i = 0; i < PostNames.Length; i++) { int post = i; Button("post" + i, Side + 184 + i * 134, y - 3, 128, PostNames[i], () => Run(ColonyDo.Post, post), chosen: (int)d.Post == i); }
                y += 28;
                Text("others", Side, y, 180, "The others, in an attack", Dim);
                Button("hide", Side + 184, y - 3, 128, "hide", () => Run(ColonyDo.Alarm, 0), "At the back of the cave.", chosen: !d.Alarm);
                Button("fight", Side + 318, y - 3, 128, "fight", () => Run(ColonyDo.Alarm, 1), "More hands, and more dead. Children always hide.", chosen: d.Alarm);
                y += 30;
                if (d.Price > 0 && (!d.Here || d.Asking))
                {
                    Text("toll", Side, y, 180, d.Asking ? "They wait at the mouth" : "They want to be paid", Bad);
                    Button("payoff", Side + 184, y - 3, 128, $"Pay {Asked(d)}", () => Run(ColonyDo.PayOff), "They take it and turn around.");
                    if (d.Asking)
                    {
                        Button("haggle", Side + 318, y - 3, 128, "Haggle", () => Run(ColonyDo.Haggle), "Once. They ask for half if the town is stronger than they are.", enabled: !d.Haggled);
                        Button("refuse", Side + 452, y - 3, 136, "Refuse", () => Run(ColonyDo.Refuse), "They attack at once.");
                    }
                    y += 30;
                }
            }
            Text("history", Side, y, 300, "Attacks so far", Dim);
            y += 20;
            if (d.Past.Length == 0) Text("calm", Side, y, 400, "none so far");
            for (int i = 0; i < d.Past.Length && i < (own is null ? 6 : d.Price > 0 ? 3 : 4); i++, y += 20)
            {
                var p = d.Past[i];
                Text("when" + i, Side, y, 120, p.Days == 0 ? "today" : $"{p.Days} days ago", Dim);
                Text("who" + i, Side + 124, y, 200, p.Who);
                Text("end" + i, Side + 328, y, 260, p.Dead > 0 ? $"{Words.Of(EndNames[(int)p.End])}, {Words.Of($"{p.Dead} dead")}" : EndNames[(int)p.End], p.End is RaidEnd.Plundered or RaidEnd.Forsaken ? Bad : Fine);
            }
        }
        else if (Tab == 2 && own is not null) Own();
        else if (Tab == 2)
        {
            var people = snapshot.Extra<Census>()?.Towns.FirstOrDefault(t => t.Npc == leader).People ?? [];
            int pages = Math.Max(1, (people.Length + Rows - 1) / Rows);
            Page = Math.Clamp(Page, 0, pages - 1);
            float[] columns = [Side, Side + 92, Side + 210, Side + 330, Side + 390];
            string[] heads = ["Name", "Origin", "Trade", "Skill", "Gift"];
            for (int i = 0; i < heads.Length; i++) Text("head" + i, columns[i], y, 200, heads[i], Dim);
            y += 24;
            if (people.Length == 0) Text("nobody", Side, y, 400, "Nobody is known yet. Walk in and meet them.", Dim);
            for (int i = 0; i < Rows && Page * Rows + i < people.Length; i++)
            {
                var one = people[Page * Rows + i];
                Text("name" + i, columns[0], y, 90, one.Name);
                Text("race" + i, columns[1], y, 116, one.Race);
                Text("job" + i, columns[2], y, 116, JobNames[(int)one.Job], one.Job == Job.None ? Dim : null);
                Text("level" + i, columns[3], y, 56, $"{one.Level}");
                Text("gift" + i, columns[4], y, 120, VocationNames[(int)one.Gift], Fine);
                if (one.Second != Vocation.None) Text("second" + i, columns[4] + 96, y, 110, VocationNames[(int)one.Second], Dim);
                y += 22;
            }
            Button("back", Side, Height - 66, 60, "<", () => Page--, enabled: Page > 0);
            Text("page", Side + 70, Height - 62, 100, $"{Page + 1} / {pages}", centered: true);
            Button("next", Side + 180, Height - 66, 60, ">", () => Page++, enabled: Page < pages - 1);
        }
        else
        {
            Text("head-good", Side, y, 170, "In store", Dim);
            Text("head-have", Side + 204, y, 60, "Have", Dim);
            if (own is null) Text("head-price", Side + 262, y, 80, "Price", Dim);
            y += 26;
            for (int g = 0; g < GoodNames.Length; g++)
            {
                int good = g;
                Icon("icon" + g, Side, y, GoodIcons[g]);
                Text("good" + g, Side + 28, y + 2, 172, GoodNames[g]);
                Text("have" + g, Side + 204, y + 2, 50, $"{town.Stock[g]}", town.Stock[g] == 0 ? Bad : Lit);
                Button("give" + g, Side + 336, y, 120, g == (int)Good.Food ? $"Give {10} meals" : "Give 1", () => Trade(good, good == (int)Good.Food ? 10 : 1), away, enabled: near);
                if (g != (int)Good.Food && own is not null) Button("take" + g, Side + 464, y, 124, "Take 1", () => Trade(good, -1), away, enabled: near && town.Stock[g] > 0);
                else if (g != (int)Good.Food)
                {
                    Text("price" + g, Side + 262, y + 2, 88, $"c.{town.Prices[g]}");
                    string why = away.Length > 0 ? away : trust < TownEconomy.BuyTrust ? $"They sell from trust {TownEconomy.BuyTrust:0} on. You have {trust}." : town.ForSale[g] <= 0 ? "They need what they have." : "";
                    Button("buy" + g, Side + 464, y, 124, "Buy 1", () => Trade(good, -1), why, enabled: why.Length == 0);
                }
                y += 23;
            }
            foreach (var (kind, name1, have, making) in ((int, string, int, Making)[])[(ColonyDesk.Pickaxes, "Pickaxes", town.Tools.Pickaxes, Making.Pickaxe), (ColonyDesk.Weapons, "Weapons", town.Tools.Weapons, Making.Weapon)])
            {
                if (own is null && kind == ColonyDesk.Weapons) continue; // of their guards, and nobody's business
                Icon("icon" + kind, Side, y, kind == ColonyDesk.Pickaxes ? "pickaxe" : "weapon");
                Text("good" + kind, Side + 28, y + 2, 172, name1);
                Text("have" + kind, Side + 204, y + 2, 40, $"{have}", have == 0 ? Bad : Lit);
                if (town.Tools.Making == making) Text("making" + kind, Side + 236, y + 2, 100, $"forging: {town.Tools.Done}%", Fine);
                if (own is not null)
                {
                    Button("give" + kind, Side + 336, y, 120, "Give 1", () => Run(ColonyDo.Give, kind, 1), away, enabled: near);
                    Button("take" + kind, Side + 464, y, 124, "Take 1", () => Run(ColonyDo.Take, kind, 1), away, enabled: near && have > 0);
                }
                y += 23;
            }
            y += 4;
            Row("eaten", "Eaten in a day", $"{n.Eaten / 10f:0.#} meals");
            Row("grown", "Grown in a day", $"{n.Grown / 10f:0.#} meals");
            Row("caravan", "Next caravan", $"in {n.Caravan} hours", null);
            Row("last", "Last caravan", own is not null && !own.People.Any(p => p.Job == Job.Trader) ? "none comes without a trader" : n.Came ? "came through" : "robbed on the way", n.Came ? null : Bad);
        }
        Text("foot", Side, Height - 32, Width - 2 * Side, own is not null ? "The town is yours: beds, food and pickaxes are up to you." : near ? "The town decides for itself. Help it, and it listens." : away, Dim, centered: true);
        return window;

        void Own()
        {
            int pages = Math.Max(1, (own!.People.Length + OwnRows - 1) / OwnRows);
            Page = Math.Clamp(Page, 0, pages - 1);
            float[] columns = [Side, Side + 62, Side + 182, Side + 322, Side + 490];
            string[] heads = ["Name", "Origin", "Trade", "Best at", ""];
            for (int i = 0; i < heads.Length; i++) Text("head" + i, columns[i], y, 180, heads[i], Dim);
            y += 22;
            if (own.People.Length == 0) Text("nobody", Side, y, 560, "Nobody lives here yet. With a free bed and food put by, people come to ask.", Dim);
            for (int i = 0; i < OwnRows && Page * OwnRows + i < own.People.Length; i++)
            {
                var one = own.People[Page * OwnRows + i];
                bool asks = one.Price >= 0;
                Text("name" + i, columns[0], y, 74, one.Name);
                Text("race" + i, columns[1], y, 118, one.Race);
                bool small = one.Phase is Phase.Baby or Phase.Child;
                if (small) Text("small" + i, columns[2], y, 136, one.Phase == Phase.Baby ? "baby" : "child", Dim, centered: true);
                else if (asks) Text("asks" + i, columns[2], y, 136, $"waits {one.Hours} hours", Fine);
                else
                {
                    Button("less" + i, columns[2], y - 3, 20, "<", () => Run(ColonyDo.Work, one.Number, (int)Step(own, one, -1)));
                    Text("job" + i, columns[2] + 20, y, 96, JobNames[(int)one.Job], one.Chosen ? null : Dim, centered: true);
                    Button("more" + i, columns[2] + 116, y - 3, 20, ">", () => Run(ColonyDo.Work, one.Number, (int)Step(own, one, 1)));
                }
                if (one.Phase != Phase.Baby) Text("best" + i, columns[3], y - 1, 166, $"{Words.Of(VocationNames[(int)one.Best[0].Of])} {one.Best[0].Level}, {Words.Of(VocationNames[(int)one.Best[1].Of])} {one.Best[1].Level}", Fine);
                if (one.Parents.Length > 0 && one.Phase != Phase.Adult) Text("parents" + i, columns[3], y + 13, 166, $"child of {one.Parents}", Dim);
                else Text("third" + i, columns[3], y + 13, 166, $"{Words.Of(VocationNames[(int)one.Best[2].Of])} {one.Best[2].Level}", Dim);
                if (asks) Button("recruit" + i, columns[4], y - 3, 98, $"Take in: c.{one.Price}", () => Run(ColonyDo.Recruit, one.Number), own.Beds <= n.People ? "There is no free bed." : "They stay for good, eat every day and need a bed.", enabled: own.Beds > n.People);
                else
                {
                    Text("has" + i, columns[2], y + 15, 136, one.Phase == Phase.Youth ? "apprentice" : one.Pickaxe ? one.Bed ? "bed, pickaxe" : "pickaxe, no bed" : one.Bed ? "bed" : "no bed", one.Bed ? Dim : Bad, centered: true);
                    if (one.Phase == Phase.Adult) Twice("dismiss" + one.Number, columns[4], y - 3, 98, "Send away", "Sure?", () => Run(ColonyDo.SendAway, one.Number));
                }
                y += 34;
            }
            Button("back", Side, Height - 62, 60, "<", () => Page--, enabled: Page > 0);
            Text("page", Side + 70, Height - 58, 100, $"{Page + 1} / {pages}", centered: true);
            Button("next", Side + 180, Height - 62, 60, ">", () => Page++, enabled: Page < pages - 1);
            // The one who is selected stays for good; nobody else can be meant.
            var one1 = snapshot.Characters.FirstOrDefault(c => c.Id == Selected);
            string who = one1 is { IsPlayer: true } && one1.Faction == snapshot.Viewer.Faction ? one1.Name : "";
            if (who.Length > 0) Twice("settle" + Selected, Side + 256, Height - 62, 332, $"{who} stays to live here", "For good: not yours to command. Sure?",
                () => Send?.Invoke(new RunTown(own.Cave, Selected, ColonyDo.Settle) { Tick = 0 }), "They have to stand in the town and need a free bed.");
        }

        void Found(WorldSnapshot now)
        {
            var site = now.Extra<Colonies>()?.Sites.Where(p => p.Clan == now.Viewer.Faction).Select(p => (FoundSite?)p).FirstOrDefault();
            var lack = site?.Lack ?? FoundLack.Outside;
            float line = 60;
            string[] told = ["A cave can become a town: people come, you give them work, and they dig for you.", "Everybody needs a bed and food every day. Without food they starve to death.", "The bigger it gets, the more often somebody comes to take it."];
            for (int i = 0; i < told.Length; i++) { Text("told" + i, Side, line, Width - 2 * Side, told[i], Dim); line += 22; }
            line += 14;
            (string Name, bool Done)[] steps =
            [
                ("Somebody of yours stands in a cave", lack != FoundLack.Outside), ("Nobody lives in it any more", lack is not (FoundLack.Outside or FoundLack.Lived)),
                ("One finished bed of yours in it", lack is FoundLack.Goods or FoundLack.None),
                ($"{TownLife.FoundMaterials} Building Materials and {TownLife.FoundIron} Iron Plates in the bag of one of them", lack == FoundLack.None),
            ];
            for (int i = 0; i < steps.Length; i++)
            {
                Text("mark" + i, Side, line, 60, steps[i].Done ? "done" : "missing", steps[i].Done ? Fine : Bad);
                Text("step" + i, Side + 80, line, Width - 2 * Side - 80, steps[i].Name);
                line += 26;
            }
            if (lack == FoundLack.Clans) Text("full", Side, line, Width - 2 * Side, "There are as many towns of players in this world as it can hold.", Bad);
            Button("found", Side, Height - 72, 280, "Found a town here", () =>
            {
                if (site is not { } at) return;
                _sure = "found";
                Send?.Invoke(new RunTown(at.Cave, at.By, ColonyDo.Found) { Tick = 0 });
            }, lack == FoundLack.None ? "The goods are used up." : "Something is missing.", enabled: lack == FoundLack.None);
        }
    }

    const int OwnRows = 6;

    static (CharacterId Id, float Far)? Anybody(WorldSnapshot snapshot)
    {
        foreach (var who in snapshot.Characters) if (Mine(snapshot, who)) return (who.Id, 0);
        return null;
    }

    /// What a room of a town can be now.
    static RoomUse[] Uses(Council town) => [.. Enumerable.Range(0, 5).Select(u => (RoomUse)u), .. TownLevels.Peoples.Where((_, i) => town.Peoples[i].Lack == PeopleLack.None || Array.Exists(town.Rooms, r => r.Use == TownLevels.Peoples[i]))];

    /// The next trade in the list that they can take up.
    static Job Step(ColonyTold town, Resident one, int by)
    {
        int count = (int)Job.Technician, job = (int)one.Job;
        for (int i = 0; i < count; i++)
        {
            job = (job - 1 + by + count) % count + 1;
            if (job < (int)Job.HiveWorker || Array.Exists(town.Town.Rooms, r => TownLevels.ForPeople(r.Use) && TownLevels.Work(r.Use) == (Job)job)) return (Job)job;
        }
        return one.Job;
    }

    static readonly string[] PostNames = ["at the mouth", "inside", "on rounds"], EndNames = ["beaten back", "paid off", "they plundered", "you helped", "you were not there"];
    static readonly string[] LackNames = ["", "They have no study to do it in.", "They have no researcher.", "They have no books for it."];
    static readonly string[] Worths = ["grows more food", "pickaxes for less iron", "caravans bring more", "guards learn faster", "research goes faster", "hive workers bring food", "guards are trained by shek", "iron out of scrap"];
    static readonly string[] RoomLacks = ["", "It cannot get better.", "They improve one room at a time.", "The town has to reach the next level first.", "Hungry people do no work.", "They lack the goods for it."];
    static readonly string[] PeopleNames = ["hivers", "shek", "skeletons"], PeopleWorths = ["can be dug: brings food", "can be dug: trains the guards", "can be dug: makes iron out of scrap"];
    static readonly string[] FrameLacks = ["", "The workshop is not dug yet.", "Needs the research Assembly.", "", "There is no free bed.", "They lack the goods for it."];
    static readonly string[] JobNames = ["no work", "digger", "smith", "cook", "mushroom farmer", "guard", "trader", "medic", "researcher", "scout", "hive worker", "trainer", "technician"];
    static readonly string[] VocationNames = ["none", "builder", "artisan", "warrior", "archer", "scholar", "healer", "provider", "nimble"];
    static readonly string[] UseNames = ["a home", "a workshop", "a shop", "a guard room", "a study", "a hive", "a shek yard", "a skeleton workshop"];
}
