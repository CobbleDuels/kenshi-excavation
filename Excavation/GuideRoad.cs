using System.Globalization;
using System.Numerics;
using Meitou.Data.Gameplay.Ai;
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Network;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;

namespace Excavation;

/// The way there: a guide talks as he walks, and answers whoever asks him something.
sealed partial class TownGuides
{
    const float Nearly = 900;
    /// In game hours, of which one is not quite two minutes: between two lines of an exchange, and between two exchanges.
    const double Pause = 0.075, Silence = 0.22, MoreSilence = 0.2;
    /// Of the honest ones, how many talk like scoundrels.
    const double Rogues = 0.4;
    const double Rests = 0.5;

    [Flags] enum Remarks : byte { None = 0, Nearly = 1, Night = 2, Storm = 4, Fight = 8, Left = 16 }

    // In every exchange the guide speaks first, and then they take turns. Great heroes, all of them, until something moves.
    static readonly string[][] SmallTalk =
    [
        ["I once beat ten dust bandits with one hand.", "What was the other hand doing?", "Holding the door shut."],
        ["What was that noise?!", "Your stomach.", "I knew that. I was testing you."],
        ["They call me the Lion of the Deep.", "Who does?", "I do. Loudly. It keeps the beasts away."],
        ["I fought a beak thing once.", "And you won?", "I am here, am I not? My cousin was slower."],
        ["If somebody attacks us, I guard the bags.", "We carry the bags.", "Then I guard you. From behind."],
        ["I have a scar from the war. Want to see it?", "That is from a tin can.", "It was a very angry can."],
        ["I am not shaking. The ground is.", "The ground is not shaking.", "Then it is worse than I thought."],
        ["That rock moved.", "Rocks do not move.", "That is what the last one said."],
        ["I would carry something, but my back. You know. The war.", "Which war?", "All of them."],
        ["For a hundred cats more I sing.", "And for nothing?", "For nothing I also sing. It is a threat."],
        ["I never run from a fight. I walk. Quickly. To get help.", "Did you ever come back with help?", "The road was long."],
        ["Is that your sword? Nice. Keep it between me and everything else."],
        ["One more step and I would have hit that bush. It looked at me.", "It is a bush.", "A lucky bush."],
        ["I could have been a Shek warrior.", "You have no horns.", "It was the only thing missing."],
    ];

    // Every liar says such things, and some who keep their word too: a hint, and no proof. What he knows of the way and of the town tells more.
    static readonly string[][] Suspicious =
    [
        ["Does anybody know you came this way?", "Why?", "No reason! Why do you say why? Who said why?"],
        ["That bag looks heavy. I could hold it. Far away. While running.", "No.", "It was only a joke. Mostly."],
        ["How many of you can fight? Roughly. In numbers.", "Enough.", "Is that more than six? Asking for some friends."],
        ["When we arrive, you go in first. It is... an old custom.", "Whose custom?", "Mine. It is why I am old."],
        ["My last customers loved the place. They never left.", "Never?", "What a view. Look, a bird!"],
        ["If you hear voices inside, it is the wind.", "And if the wind has knives?", "You are too clever for this price."],
    ];

    internal static readonly string[] Left =
    [
        "Hey! Do not leave me alone out here! I am coming back. For you. Not for me.",
        "Wait! Where are you? Something here is breathing! Oh. It is me.",
        "Alone again. Fine. I will just walk back. Quickly. Because I like walking quickly.",
    ];

    internal static readonly string[] Again =
    [
        "There you are! I was not hiding. I was guarding this rock.",
        "On we go! I was not worried. This is sweat from... thinking.",
        "Rested? Good. My heart rested too. It stopped twice.",
    ];

    static readonly string[] Urging =
    [
        "You first. I guard the back.",
        "Go on! I would lead, but my knee. The other knee. Both.",
        "It gets lovely further in. I am told. I mean, I remember.",
        "I am not scared! It is only dark, and deep, and dark.",
    ];

    static string[][] FromHome(int seed)
    {
        string name = TownPlaces.NameOf(seed);
        return
        [
            ["You will hear the town before you see it. Hammers, and somebody singing badly.", "You?", "They pay me to stop."],
            TownCharacter.Of(seed) switch
            {
                TownKind.Dangerous => [$"Mind your purse in {name}. I know every thief there.", "Friends of yours?", "Family. Mind it twice."],
                TownKind.Lawless => [$"In {name} they sell anything. But never steal, and never draw a blade.", "Or else?", "The guards bury you. I still owe them a shovel."],
                _ => [$"{name} is quiet. A shop, some houses, good people. The only danger there was me.", "You?", "I once knocked over a lamp."],
            },
            [$"Why did I leave {name}? Adventure!", "Really?", "A goat. It hated me. It is still there."],
            [$"There is a shop in {name}. Tell them I sent you.", "Will it be cheaper?", "No. Run when you say it."],
        ];
    }

    /// Everything he has to tell on this trip, in his order: something of his own before each bit of small talk, so that a short trip has its hint too.
    static string[][] Topics(int faction, int count, Guide guide)
    {
        var dice = Dice(faction, count * 17 + 3);
        string[][] own = Shuffled(guide.Trap != 0 ? Suspicious : guide.Shady ? [.. Suspicious, .. FromHome(guide.Town)] : FromHome(guide.Town)), common = Shuffled(SmallTalk);
        var all = new List<string[]>();
        for (int i = 0; i < common.Length; i++)
        {
            if (i < own.Length) all.Add(own[i]);
            all.Add(common[i]);
        }
        return [.. all];

        string[][] Shuffled(string[][] from)
        {
            var copy = from.ToArray();
            dice.Shuffle(copy);
            return copy;
        }
    }

    /// One word about being left, and not the same again for a good while.
    static void Fuss(World world, Guide guide, CharacterId him, CharacterId who, string[] lines)
    {
        bool left = lines == Left;
        // The welcome belongs to the complaint: without the one there is no other.
        if (left ? world.GameHours < guide.Fuss || guide.Said.HasFlag(Remarks.Left) : !guide.Said.HasFlag(Remarks.Left)) return;
        if (!Rumours.Say(world, him, who, lines[(int)((uint)(guide.Town + guide.Chat) % lines.Length)], free: false)) return;
        guide.Said ^= Remarks.Left;
        guide.Fuss = world.GameHours + 1.5;
        guide.Speak = Math.Max(guide.Speak, world.GameHours + Silence);
    }

    /// Do they go on? Somebody near him walks or follows him, or they have rested long enough.
    static bool SetsOut(World world, Guide guide, (CharacterId Id, Vector3 At)[] clan, Vector3 at)
    {
        if (guide.Rest == 0) guide.Rest = world.GameHours + Rests;
        return world.GameHours >= guide.Rest
            || clan.Any(c => Vector3.Distance(c.At, at) < Together && world.Characters.Cold(c.Id.Slot) is { OrderQueue.Front: { } order } && order.Row is TaskType.MoveCusOrdered or TaskType.FollowPlayerOrder);
    }

    void Chat(World world, int faction, Turn turn, Guide guide, (CharacterId Id, CharacterCold Cold, Vector3 At) body, (CharacterId Id, Vector3 At)[] clan, Cave goal)
    {
        double now = world.GameHours;
        if (now < guide.Speak) return;
        var table = world.Characters;
        // An animal of the group does not answer.
        var company = clan.Where(c => Vector3.Distance(c.At, body.At) < Together && Rumours.Talks(table, c.Id.Slot) && table.Cold(c.Id.Slot)!.Fighter?.IsAnimal != true)
            .OrderBy(c => Vector3.DistanceSquared(c.At, body.At)).Select(c => c.Id).ToArray();
        if (company.Length == 0) return;

        if (guide.Step == 0 && Remark(world, guide, body.At, goal) is { } remark)
        {
            if (!Rumours.Say(world, body.Id, company[0], remark.Line)) return;
            guide.Said |= remark.What;
            guide.Speak = now + Silence;
            return;
        }
        var topics = Topics(faction, turn.Count, guide);
        if (guide.Chat >= topics.Length) return;
        var topic = topics[guide.Chat];
        bool his = guide.Step % 2 == 0;
        if (!Rumours.Say(world, his ? body.Id : company[0], his ? company[0] : body.Id, topic[guide.Step])) return;
        if (++guide.Step < topic.Length) guide.Speak = now + Pause;
        else
        {
            (guide.Step, guide.Chat) = (0, guide.Chat + 1);
            guide.Speak = now + Silence + MoreSilence * Dice(faction, turn.Count * 31 + guide.Chat).NextDouble();
        }
    }

    static (Remarks What, string Line)? Remark(World world, Guide guide, Vector3 at, Cave goal)
    {
        bool shady = guide.Shady;
        if (!guide.Said.HasFlag(Remarks.Nearly) && Vector2.Distance(OnMap(at), goal.Mouth) < Nearly)
            return (Remarks.Nearly, shady ? "Nearly there! Put the weapons away, they make... everybody nervous. Me. They make me nervous." : "Smell that? Smoke and stew! We are close, and I was brave the whole way.");
        if (!guide.Said.HasFlag(Remarks.Storm) && world.Weather?.At(at.X, at.Z) is { Affect: WeatherAffecting.DustStorm or WeatherAffecting.Acid, Strength: > 0.35f })
            return (Remarks.Storm, shady ? "A storm! We are going to die! Unless you pay more. No? Then we only might." : "A storm! Stand there. No, there. Yes, you make a fine wall.");
        if (!guide.Said.HasFlag(Remarks.Night) && !world.Daytime)
            return (Remarks.Night, shady ? "Dark already. Nobody can see us. That is good! Is it good? Hold my hand." : "Born under the rock and afraid of the dark? Me? Ha! Light a lantern. Please.");
        return null;
    }

    /// The road has no mercy on him either.
    static void CryForHelp(World world, Guide guide, CharacterId him, CharacterId who)
    {
        if (guide.Said.HasFlag(Remarks.Fight)) return;
        guide.Said |= Remarks.Fight;
        Rumours.Say(world, him, who, (guide.Town + guide.Chat) % 2 == 0 ? "HELP! Hit it! Hit it for me! I am the brains here!" : "Not me! Take them! They have more meat!", free: false);
    }

    /// Somebody talks to him, or is on the way to: then he stops for them.
    static bool IsAddressed(World world, CharacterId him, (CharacterId Id, Vector3 At)[] clan) =>
        world.SystemOf<Meitou.Simulation.Dialogue.DialogueSystem>()?.InOpenTalk(him) == true
        || clan.Any(c => world.Characters.Cold(c.Id.Slot)?.OrderQueue.Front is { Row: TaskType.PlayerTalkTo } order && order.Target == him);

    /// What is asked of him on the way.
    void Reply(World world, PlayerFaction owner, Turn turn, Guide guide, (CharacterId Id, CharacterCold Cold, Vector3 At) body, AnswerGuide question)
    {
        var goal = Goal(world, guide);
        bool lies = guide.Trap != 0;
        switch (question.Answer)
        {
            case GuideAnswer.Far:
                Say(lies ? "Not far! Near, even. Behind the... thing. Do not ask me numbers, I am an artist." : goal is null ? "It was here yesterday! Do not look at me like that." : Distance(goal.Mouth - OnMap(body.At)));
                break;
            case GuideAnswer.Life:
                Say(lies ? "Oh, it is a town! Very town. Houses, people, more houses. Is it hot here? I am hot." : TownCharacter.Of(guide.Town) switch
                {
                    TownKind.Dangerous => "Loud and crowded, and mind your purse there. I learned that from both sides.",
                    TownKind.Lawless => "They sell anything there. But steal or fight, and the guards bury you. I walk on tiptoe.",
                    _ => "Quiet. A shop, some houses, honest folk. Terrible place for business.",
                });
                break;
            case GuideAnswer.Accuse when lies:
                Say("Not the face! There is no town, all right? It was my cousin's idea! Take your cats! I have children! Probably!");
                int back = Unpocket(world, body.Cold, guide.Paid);
                owner.Money += back;
                DigWork.Notice(world, owner.Index, $"{body.Cold.Name} was leading you into a trap. You have {back} cats back");
                Leave(world, owner.Index, guide, arrived: true);
                break;
            case GuideAnswer.Accuse:
                Say("ME? A liar? Today of all days, when I am not? Find it yourself! It is over there. Somewhere. I am not crying.");
                world.SystemOf<Rumours>()?.Mark(world, owner.Index, guide.Town);
                Leave(world, owner.Index, guide);
                break;
        }
        guide.Speak = world.GameHours + Silence;
        guide.Step = 0;

        void Say(string line) => Rumours.Say(world, body.Id, question.By, line, free: false);
    }

    internal static string Distance(Vector2 way)
    {
        float meters = way.Length() / 10;
        if (meters < 60) return "Look ahead. You could throw a stone at the door. Do not, they throw back.";
        string far = meters < 1000 ? $"{MathF.Round(meters / 50) * 50:0} meters" : $"{(meters / 1000).ToString("0.0", CultureInfo.InvariantCulture)} kilometers";
        return $"About {far} still, {Rumours.Heading(way)} of here. I could run it. I will not, but I could.";
    }
}
