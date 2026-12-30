using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using Meitou.Data.Ui;
using Meitou.Game;
using Meitou.Game.Ui;
using Meitou.Localisation;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Dialogue;
using DialogueLog = Meitou.Game.Ui.DialogueLog;

namespace Excavation;

/// The mod's texts in the language of the game, changed only where they are drawn. The simulation, the save and the network keep the English ones:
/// everybody on a server reads the same notice in a language of their own. What has no translation stays in English.
///
/// A text is found by its English source. {name} stands for anything and is kept, {n} for a number, {dig} for the name of a dig and {text} for
/// another text of the table; {name.2} is a second one.
static partial class Words
{
    sealed record Template(string English, Regex Pattern, string[] Holes, string Shown, string Longest);

    sealed record Table(Dictionary<string, string> Exact, Template[] Templates);

    /// Everything, for what the mod draws itself; and the whole sentences, for what the game draws among its own texts, where a short word may mean something else.
    static volatile Table? _all, _sentences;
    static readonly ConcurrentDictionary<(string Text, bool Sentence), string?> Known = new();
    const int MostKnown = 4096;

    static readonly string[] DigNames = [.. Shape.Known.Select(s => s.Name), Shape.RampName, Shape.StairsName];

    static (string English, string Shown)[] s_more = [], s_moreSentences = [];

    /// The Portuguese of the second mod, on top of this one's.
    internal static void Add(ModContext c, IEnumerable<(string English, string Shown)> everything, IEnumerable<(string English, string Shown)> sentences)
    {
        (s_more, s_moreSentences) = ([.. everything], [.. sentences]);
        if (Use(c.Language)) Tell(c, s_more);
    }

    /// Settings, keys and jobs go through the game's own lookup.
    static void Tell(ModContext c, IEnumerable<(string English, string Shown)> texts) =>
        c.AddTranslations(c.Language, texts.Where(t => !t.English.Contains('{')).Select(t => KeyValuePair.Create(t.English, t.Shown)));

    internal static void Install(ModContext c)
    {
        if (Use(c.Language)) Tell(c, Portuguese.Everything);
        c.AddUi(new Source());
        Hooks.Part(c, "SpeechBubbles.Place", () => Hooks.Patch(c, typeof(SpeechBubbles), "Place", prefix: new(typeof(Words), nameof(OnSpeech))));
        Hooks.Part(c, "DialogueLog.LogMessage", () => Hooks.Patch(c, typeof(DialogueLog), "LogMessage", prefix: new(typeof(Words), nameof(OnLog))));
        Hooks.Part(c, "DialogueWindow.BindDialogueScreen", () => Hooks.Patch(c, typeof(DialogueWindow), "BindDialogueScreen", postfix: new(typeof(Words), nameof(OnConversation))));
        Hooks.Part(c, "DialogueWindow.Choices", () => Hooks.Patch(c, typeof(DialogueWindow), "Choices", postfix: new(typeof(Words), nameof(OnChoices))));
        Hooks.Part(c, "StealthView.AddTaskBar", () => Hooks.Patch(c, typeof(StealthView), "AddTaskBar", prefix: new(typeof(Words), nameof(OnTaskBar))));
    }

    /// Takes the texts of that language, if there are any.
    internal static bool Use(string language)
    {
        bool portuguese = language.Split('_', '-')[0].Equals("pt", StringComparison.OrdinalIgnoreCase);
        (_all, _sentences) = portuguese ? (Read([.. Portuguese.Everything, .. s_more]), Read([.. Portuguese.Sentences, .. s_moreSentences])) : (null, null);
        Known.Clear();
        return portuguese;
    }

    /// Of the texts of the windows, those that are also notices: three words that are its own at least. Shorter ones could be a text of the game.
    internal static bool IsPhrase(string english) => Hole().Replace(english, " ").Split([' ', '\n', ':', ',', '.'], StringSplitOptions.RemoveEmptyEntries).Count(w => w.Any(char.IsLetter)) >= 3;

    /// The text as the player reads it.
    internal static string Of(string english) => Find(english, false) ?? english;

    static string? Find(string english, bool sentence)
    {
        if ((sentence ? _sentences : _all) is not { } table || english.Length == 0) return null;
        if (Known.TryGetValue((english, sentence), out var known)) return known;
        if (Known.Count >= MostKnown) Known.Clear();
        return Known[(english, sentence)] = Look(table, english);
    }

    static string? Look(Table table, string english)
    {
        if (table.Exact.TryGetValue(english, out var exact)) return exact;
        foreach (var t in table.Templates)
        {
            if (!english.Contains(t.Longest, StringComparison.Ordinal) || t.Pattern.Match(english) is not { Success: true } match) continue;
            string shown = t.Shown;
            var filled = new StringBuilder();
            int from = 0;
            foreach (Match hole in Hole().Matches(shown))
            {
                filled.Append(shown, from, hole.Index - from);
                string value = match.Groups[1 + Array.IndexOf(t.Holes, hole.Value)].Value;
                filled.Append(hole.Groups[1].Value switch { "n" => Number(value), "dig" => DigName(value), "text" => Of(value), _ => value });
                from = hole.Index + hole.Length;
            }
            return filled.Append(shown, from, shown.Length - from).ToString();
        }
        return null;
    }

    /// 1,234.5 becomes 1.234,5.
    static string Number(string n) => string.Concat(n.Select(c => c switch { ',' => '.', '.' => ',', _ => c }));

    static string DigName(string name)
    {
        int end = name.IndexOf(" (", StringComparison.Ordinal);
        return end < 0 ? Of(name) : $"{Of(name[..end])} {Of(name[(end + 1)..])}";
    }

    static Table Read(IEnumerable<(string English, string Shown)> texts)
    {
        var exact = new Dictionary<string, string>(StringComparer.Ordinal);
        var templates = new List<Template>();
        foreach (var (english, shown) in texts)
        {
            if (!english.Contains('{'))
            {
                exact.Add(english, shown);
                continue;
            }
            var pattern = new StringBuilder("^");
            var holes = new List<string>();
            string longest = "";
            int from = 0;
            foreach (Match hole in Hole().Matches(english))
            {
                Literal(english[from..hole.Index]);
                holes.Add(hole.Value);
                pattern.Append(hole.Groups[1].Value switch
                {
                    "n" => @"([\d.,]*\d)",
                    "dig" => $@"((?:{string.Join('|', DigNames.OrderByDescending(n => n.Length).Select(Regex.Escape))})(?: \((?:down|lower level)\))?)",
                    _ => "(.+?)",
                });
                from = hole.Index + hole.Length;
            }
            Literal(english[from..]);
            templates.Add(new(english, new(pattern.Append('$').ToString(), RegexOptions.CultureInvariant | RegexOptions.Singleline), [.. holes], shown, longest));

            void Literal(string text)
            {
                pattern.Append(Regex.Escape(text));
                if (text.Length > longest.Length) longest = text;
            }
        }
        // The one that says the most first: what is left for the holes is less.
        return new(exact, [.. templates.OrderByDescending(t => Hole().Replace(t.English, "").Length)]);
    }

    [GeneratedRegex(@"\{(name|n|dig|text)(?:\.\d)?\}")]
    internal static partial Regex Hole();

    #region Where the game draws them

    /// What goes through the game's lookup: notices, questions, tooltips, refusals. It is asked only for display, on the player's own machine.
    sealed class Source : IUiExtension
    {
        public string Id => "excavation-words";
        public void Register(UiRegistration registration) => registration.AddText(Shown);
    }

    internal static string? Shown(ShownTextContext asked) => asked.Kind switch
    {
        ShownTextKind.Message when asked.Text == asked.Key => Find(asked.Key, true), // the game has no translation of its own
        ShownTextKind.Record when asked is { Key: Pickaxe.Item, Field: "description" } => Find(asked.Text, true),
        _ => null,
    };

    /// Over the heads; not what players write to each other.
    static void OnSpeech(ref SpeechBubble __0, object? __1)
    {
        if (__1 is null && Find(__0.Text, true) is { } shown) __0 = __0 with { Text = shown };
    }

    static void OnLog(ref string __1) => __1 = Find(__1, true) ?? __1;

    static void OnConversation(UiBindings __0)
    {
        if (_sentences is null) return;
        if (__0.Text.TryGetValue("NpcDialog", out string? line) && Find(line, true) is { } shown) __0.Text["NpcDialog"] = shown;
        // The leader of a town has a title for a name.
        foreach (var (key, name) in __0.Text.Where(t => t.Value?.StartsWith("Leader of ", StringComparison.Ordinal) == true).ToArray()) __0.Text[key] = Find(name, true) ?? name;
    }

    static void OnChoices(ref IReadOnlyList<string> __result)
    {
        if (_sentences is not null) __result = [.. __result.Select(c => Find(c, true) ?? c)];
    }

    static void OnTaskBar(ref TaskBar __4)
    {
        if (Find(__4.Text, true) is { } shown) __4 = __4 with { Text = shown };
    }

    #endregion
}
