using System.Numerics;
using Meitou.Data.Ui;
using Meitou.Game.Ui;
using Meitou.Modding;

namespace Excavation;

/// The button and the panel of the digging mode in the classic interface, in its own skins: the same functions as DigMode.Draw, which only shows in the Meitou one.
sealed class ClassicPanel(ModContext c) : IUiExtension
{
    const string Font = "Kenshi_StandardFont_Medium";
    const float TextScale = 0.1f; // the game never draws text smaller than its HUD's: this asks for exactly that size, which follows the player's settings
    const float LineHeight = 16; // of that text, in the units of the panel

    // The free room above the game's bottom bar, in fractions of the screen: from the information panel to the floor buttons, above the messages.
    const float Left = 0.1735f, Right = 0.679f, Bottom = 0.713f;

    static readonly Vector4 Dim = new(0.6f, 0.58f, 0.53f, 1), Lit = new(0.87f, 0.84f, 0.75f, 1), Bad = new(0.9f, 0.38f, 0.28f, 1);

    readonly Dictionary<string, Action> _presses = [];
    string _press = "", _button = "", _label = "", _centered = "", _frame = "", _empty = "", _filled = "", _ink = "";

    public string Id => "excavation-dig";

    public void Register(UiRegistration registration)
    {
        _press = registration.RegisterAction("press", a =>
        {
            c.PostInterfaceSound("General_Click");
            _presses[a.Argument]();
        });
        (_button, _label, _centered, _frame, _empty, _filled, _ink) = Styles(registration);

        registration.AddScreenControls(UiScreens.Hud, "SpeedButtonsPanel", UiAnchorPlacement.Above, context =>
        {
            float s = Unit(context.Frame);
            return Button("dig-mode", new(96 * s, 26 * s, 6 * s, Bottom: 4 * s), $"Dig [{DigMode.KeyName}]", DigMode.Toggle, DigMode.ButtonTooltip, DigMode.Active);
        });
        registration.Contribute(UiSlots.Overlay, Panel, mode: DigMode.Docked ? UiMode.Faithful : null);
    }

    /// How buttons, texts and bars look here and in the window of a town.
    internal static (string Button, string Label, string Centered, string Frame, string Empty, string Filled, string Ink) Styles(UiRegistration registration)
    {
        string Style(string name, UiStyle style) => registration.RegisterStyle(name, style with { FontName = Font, TextScale = TextScale });
        return (Style("button", new() { Skin = "Kenshi_Button1Skin", TextAlign = "Center", Text = Dim, Hover = new(0.8f, 0.62f, 0.3f, 1) }),
            Style("label", new() { Text = Lit }), Style("centered", new() { Text = Lit, TextAlign = "Center" }), Style("frame", new() { Skin = "Kenshi_FloatingPanelSkin" }),
            Style("empty", new() { Skin = "Kenshi_ProgressBarEmptySkin" }), Style("filled", new() { Skin = "Kenshi_ProgressBarFilledSkin" }), Style("ink", new() { Background = Lit }));
    }

    /// One unit of the panel in pixels: it grows with the text.
    internal static float Unit(UiFrameContext frame) => frame.Measure("0", Font, TextScale).Y is > 0 and var height ? height / LineHeight : frame.Viewport.Height / 900;

    UiNode Button(string id, UiPlacement at, string text, Action press, string tooltip, bool chosen = false, bool enabled = true)
    {
        _presses[id] = press;
        var button = new UiNode(id, UiNodeKind.Button)
        {
            Placement = at, Style = _button, Text = Words.Of(text), Action = _press, Argument = id, Tooltip = Words.Of(tooltip), Enabled = enabled,
            TextColour = chosen ? Lit : null, Opacity = enabled ? 1 : 0.5f,
        };
        // The skin's own lit state is out of reach of a mod: a line at the foot marks what is on.
        if (chosen) button.Children.Add(new(id + "-on") { Placement = new(new(-12, 1), 2, 6, Bottom: 2), Style = _ink, Pickable = false });
        return button;
    }

    UiNode Panel(UiFrameContext frame)
    {
        if (!DigMode.Active) return new("dig-panel") { Visible = false };
        var screen = frame.Viewport;
        float s = MathF.Min(Unit(frame), (Right - Left) * screen.Width / DigMode.Width);
        // Whole pixels, so the strips of the icons show no seams.
        UiPlacement At(float x, float y, float w, float h) => new(MathF.Round(w * s), MathF.Round(h * s), MathF.Round(x * s), MathF.Round(y * s));
        var panel = new UiNode("dig-panel")
        {
            Style = _frame,
            Placement = At(0, 0, DigMode.Width, DigMode.Height) with
            {
                Left = MathF.Round(Right * screen.Width - DigMode.Width * s),
                Top = MathF.Round(Bottom * screen.Height - (DigMode.Height + 5) * s),
            },
        };
        void Add(UiNode node) => panel.Children.Add(node);
        UiNode Text(string id, UiPlacement at, string text, string style, Vector4? color = null) =>
            new(id, UiNodeKind.Label) { Placement = at, Text = Words.Of(text), Style = style, TextColour = color };

        for (int i = 0; i < DigMode.WayCount; i++)
        {
            var way = (Tool)i;
            Add(Button("dig-way" + i, At(12 + i * DigMode.WayStep, 10, DigMode.WayStep - 6, 24), DigMode.Ways[i].Name, () => DigMode.Tool = way, DigMode.Ways[i].Tooltip, DigMode.Tool == way));
        }
        foreach (var c in DigMode.Commands)
            Add(Button("dig-" + c.Id, At(c.X, 10, c.Width, 24), c.Label, c.Press, c.Tooltip, enabled: c.Enabled));

        bool shapeless = DigMode.Shapeless;
        for (int i = 0; i < Shape.All.Length; i++)
        {
            int index = i;
            bool chosen = i == DigMode.Index && !shapeless;
            var shape = Button("dig-shape" + i, At(12 + i * 96, 40, 90, 66), "", () => DigMode.Choose(index), DigMode.ShapeTooltip(i), chosen);
            foreach (var strip in DigMode.Icon(Shape.All[i], new(0, 4 * s, 90 * s, 40 * s)))
                shape.Children.Add(new("dig-icon" + i)
                {
                    Placement = new(strip.Width, strip.Height, strip.X, strip.Y), Style = _ink, Opacity = chosen ? 1 : shapeless ? 0.25f : 0.5f, Pickable = false,
                });
            shape.Children.Add(Text("dig-name" + i, At(0, 44, 90, 16), Shape.All[i].Name, _centered, chosen ? Lit : Dim));
            shape.Children.Add(Text("dig-number" + i, At(7, 3, 20, 16), $"{i + 1}", _label, chosen ? Lit : Dim));
            Add(shape);
        }

        Add(Button("dig-smaller", At(498, 40, 30, 20), "-", () => DigMode.Resize(-DigMode.ScaleStep), "Smaller [-] or [Shift + wheel]", enabled: DigMode.CanShrink));
        Add(Text("dig-scale", At(528, 42, 90, 16), $"Size {DigMode.Scale * 100:0}%", _centered));
        Add(Button("dig-bigger", At(618, 40, 30, 20), "+", () => DigMode.Resize(DigMode.ScaleStep), "Bigger [=] or [Shift + wheel]", enabled: DigMode.CanGrow));
        Add(Button("dig-lower", At(498, 63, 30, 20), "-", () => DigMode.Raise(-1), DigMode.LowerTooltip, enabled: DigMode.CanRaise && DigMode.Roof > 0));
        Add(Text("dig-roof", At(528, 65, 90, 16), DigMode.RoofText, _centered, DigMode.CanRaise ? null : Dim));
        Add(Button("dig-higher", At(618, 63, 30, 20), "+", () => DigMode.Raise(1), DigMode.RaiseTooltip, enabled: DigMode.CanRaise && DigMode.Roof < Shape.Roofs.Length - 1));
        Add(Button("dig-level-below", At(498, 86, 30, 20), "-", () => DigMode.ChangeLevel(-1), DigMode.BelowTooltip, enabled: DigMode.CanChangeLevel && DigMode.Level > -1));
        Add(Text("dig-level", At(528, 88, 90, 16), DigMode.LevelText, _centered, DigMode.CanChangeLevel ? null : Dim));
        Add(Button("dig-level-above", At(618, 86, 30, 20), "+", () => DigMode.ChangeLevel(1), DigMode.AboveTooltip, enabled: DigMode.CanChangeLevel && DigMode.Level < 1));

        Add(Text("dig-aim", At(12, 111, 636, 18), DigMode.Aim.Text, _label, DigMode.Aim.Error ? Bad : null));
        if (DigMode.OffersCleanup)
        {
            Add(Text("dig-cleanup-text", At(12, 131, DigMode.CleanupLeft - 16, 18), DigMode.CleanupText, _label, Dim));
            Add(Button("dig-cleanup", At(DigMode.CleanupLeft, 129, 648 - DigMode.CleanupLeft, 24), DigMode.CleanupLabel, DigMode.PressCleanup, ""));
            return panel;
        }
        if (DigMode.Offer is { } offer)
        {
            Add(Text("dig-offer", At(12, 131, DigMode.CleanupLeft - 16, 18), offer, _label));
            Add(Button("dig-answer", At(DigMode.CleanupLeft, 129, 648 - DigMode.CleanupLeft, 24), DigMode.AnswerLabel, DigMode.PressAnswer, ""));
            return panel;
        }
        if (DigMode.OffersDrop)
        {
            Add(Text("dig-status", At(12, 131, DigMode.CleanupLeft - 16, 18), DigMode.Status, _label, Dim));
            Add(Button("dig-drop", At(DigMode.CleanupLeft, 129, 648 - DigMode.CleanupLeft, 24), DigMode.DropLabel, DigMode.PressDrop, DigMode.DropTooltip));
            return panel;
        }
        bool digging = DigMode.Digs.Length > 0;
        Add(Text("dig-status", At(12, 131, digging ? 380 : 636, 18), DigMode.Status, _label, Dim));
        if (digging)
            Add(new("dig-work")
            {
                Placement = At(400, 135, 248, 11), Style = _empty, Pickable = false,
                Children = { new("dig-done") { Placement = new(UiLength.Percent(Math.Clamp(DigMode.Digs[0].Progress, 0, 1) * 100), UiLength.Fill), Style = _filled, Pickable = false } },
            });
        return panel;
    }
}
