using System.Numerics;
using Meitou.Data;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay.Ai;
using Meitou.Data.Gameplay.Dialogue;
using Meitou.Game.Ui;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Dialogue;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Network;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;

namespace Excavation;

/// To a guide: only hear where it is, go there with him, or neither. On the way: how far it is, what it is like there, and that he lies.
public enum GuideAnswer : byte { Tell, Lead, Decline, Far, Life, Accuse }
public sealed record AnswerGuide(CharacterId Npc, CharacterId By, GuideAnswer Answer) : SimCommand;

/// The guides who can be answered, for the replies in the conversation window. Road: the offer was taken and they are on the way.
sealed record GuideOffer(CharacterId Npc, int Faction, string Town, int Price, bool Road = false);
sealed record GuideOffers(GuideOffer[] Offers);

/// Now and then somebody who was born in an underground town looks a faction up and offers to lead the way.
/// One per faction at a time. He leaves by himself when nobody answers, when he is left behind, and after the trip.
sealed partial class TownGuides(string mod, DigSettings settings) : ISnapshotSource, IModSaveData, IKept, IStateHashed
{
    const int Format = 2, Every = 30;
    const float Close = 70, Apart = 420, Lost = 2500, Together = 220, Beside = 110, TooFar = 65000;
    const byte Stroll = 0, Jog = 1, Run = 2;
    const double Patience = 8, LongestTrip = 48, Goodbye = 12;
    /// What he says when he is spoken to. The game's own people of his kind have no word for a player outside a cage, and then no window opens for the replies.
    internal const string Talk = "guide-talk-excavation.mod", TalkLine = "guide-line-excavation.mod", TalkLater = "guide-later-excavation.mod";
    internal const string Road = "guide-road-excavation.mod", RoadLine = "guide-road-line-excavation.mod", RoadLater = "guide-road-later-excavation.mod";

    enum Stage : byte { Coming, Offering, Leading, Leaving, Luring }

    sealed class Guide
    {
        public required int Town;
        public Stage Stage;
        public double Until, Alone;
        public bool Waiting;
        // A liar: the cave he leads to, by its seed, and what happens there. 0 for an honest one.
        public int Trap, Paid;
        public Trick Trick;
        // Talks like a liar. Every liar does, and so do some who keep their word.
        public bool Shady;
        // What he has told on the way.
        public int Chat, Step;
        public double Speak;
        // Beside those who stand still: until when he gives them time. And when he may complain again about being left.
        public double Rest, Fuss;
        public Remarks Said;
    }

    sealed class Turn { public double Next; public int Count; public Guide? Guide; public double GangUntil; public bool Hunting; }

    readonly SortedDictionary<int, Turn> _turns = []; // by faction
    GuideOffers _offers = new([]);

    internal static void Install(ModContext c, DigSettings settings)
    {
        c.AddSystem("town-guides", _ => new TownGuides(c.Id, settings), SystemAnchor.AfterPart(StandardParts.Combat));
        c.RegisterCommand("answer-guide", AnswerCodec, (world, o) => DigWork.Seat(world, o) is { } seat && DigWork.MayOrder(world, seat, o.By));
        c.RegisterSnapshotExtra("guides", OffersCodec);
        c.AddUi(new GuideUi());
    }

    public static void AddTalk(ModDataContext data)
    {
        AddOne(data, Talk, TalkLine, TalkLater, "Excavation guide", "Born under the rock, raised on danger. I fear nothing. Is that your dog? Does it bite? So, what do you say?", "Let me think about it.");
        AddOne(data, Road, RoadLine, RoadLater, "Excavation guide on the way", "AH! Do not sneak up on me like that! I mean... yes? I was ready for you.", "Nothing. Go on.");
    }

    /// A conversation of one line, for the replies of the mod.
    internal static void AddOne(ModDataContext data, string id, string lineId, string laterId, string name, string says, string reply)
    {
        var talk = data.Add(id, FcsRecordType.Dialogue, name);
        talk.References["lines"] = [new FcsReference(lineId, 0, 0, 0)];
        var line = data.Add(lineId, FcsRecordType.DialogueLine, name + " line");
        line.Ints["speaker"] = (int)Talker.Me;
        line.Strings["text0"] = says;
        line.References["lines"] = [new FcsReference(laterId, 0, 0, 0)]; // without an answer of its own the game shows the line over his head, not in the window
        var later = data.Add(laterId, FcsRecordType.DialogueLine, name + " later");
        later.Ints["speaker"] = (int)Talker.Target;
        later.Strings["text0"] = reply;
    }

    static string Tag(int faction) => $"town-guide/{faction}";
    static int Price(int count) => 600 + count % 3 * 200;
    /// One of the guides, who has better things to tell than rumours.
    internal bool Leads(World world, int squad) => squad >= 0 && world.Squads.Find(squad) is { Members.Count: > 0 } crew
        && _turns.Any(t => t.Value.Guide is { Stage: not Stage.Leaving } && world.Platoons.FindByTag(mod, Tag(t.Key))?.SquadId == crew.Id);

    internal DigSettings Settings => settings;
    internal string? StageOf(int faction) => _turns.GetValueOrDefault(faction)?.Guide?.Stage.ToString();

    public void Inputs(World world, IReadOnlyList<SimCommand> commands)
    {
        if (Kept.Asleep) return;
        foreach (var command in commands)
            if (command is AnswerGuide answer && DigWork.Seat(world, answer) is { } seat && DigWork.MayOrder(world, seat, answer.By)) Answer(world, seat.Faction, answer);
    }

    void Answer(World world, PlayerFaction owner, AnswerGuide answer)
    {
        var table = world.Characters;
        if (_turns.GetValueOrDefault(owner.Index) is not { Guide: { Stage: Stage.Offering or Stage.Leading or Stage.Luring } guide } turn || Body(world, owner.Index) is not { } body || body.Id != answer.Npc
            || !table.TryResolveNext(answer.By, out int by) || Vector3.Distance(table.Next[by].Position, body.At) > 250) return;
        // Each question has its time.
        if ((guide.Stage == Stage.Offering) == (answer.Answer is GuideAnswer.Far or GuideAnswer.Life or GuideAnswer.Accuse)) return;
        if (guide.Stage != Stage.Offering)
        {
            Reply(world, owner, turn, guide, body, answer);
            return;
        }
        if (answer.Answer == GuideAnswer.Decline)
        {
            Rumours.Say(world, body.Id, answer.By, "Your loss! I had ten other customers today. Nine. It was a dog.", free: false);
            Leave(world, owner.Index, guide);
            return;
        }
        if (answer.Answer == GuideAnswer.Tell)
        {
            if (guide.Shady) // a liar has nothing to mark, and a rogue wants the pay
            {
                Rumours.Say(world, body.Id, answer.By, "Just tell you? For free? My poor mother would weep. You come with me, or you stay lost.", free: false);
                return;
            }
            Rumours.Say(world, body.Id, answer.By, "Fine, I will mark it for you, roughly. Good. My knees hate that road anyway.", free: false);
            world.SystemOf<Rumours>()?.Mark(world, owner.Index, guide.Town);
            Leave(world, owner.Index, guide);
            return;
        }
        int price = Price(turn.Count);
        if (owner.Money < price)
        {
            Rumours.Say(world, body.Id, answer.By, $"{price} cats. I have expenses. Mostly bandages.", free: false);
            return;
        }
        owner.Money -= price;
        guide.Paid = price;
        Pocket(world, body.Cold, price); // whoever brings him down, on the road or later, finds it on him
        Dismiss(world, body);
        (guide.Stage, guide.Until, guide.Alone, guide.Waiting) = (Stage.Leading, world.GameHours + LongestTrip, 0, false);
        guide.Speak = world.GameHours + 0.12;
        Rumours.Say(world, body.Id, answer.By, "A wise investment! You walk in front if anything growls. I come back if you get lost.", free: false);
        DigWork.Notice(world, owner.Index, $"{body.Cold.Name} leads the way to {TownPlaces.NameOf(guide.Town)}");
    }

    public void SlowWorld(World world)
    {
        if (Kept.Asleep) return;
        if (world.Tick % Every != 11 || world.SystemOf<PopulationSystem>() is not { } population || world.SystemOf<DigWork>() is not { } work) return;
        var players = Players(world);
        foreach (var group in players.GroupBy(p => p.Faction))
            if (settings.Guides > 0 && !_turns.ContainsKey(group.Key))
                _turns[group.Key] = new() { Next = world.GameHours + settings.Guides * 24 * (0.6 + Dice(group.Key, 0).NextDouble() * 0.6) };
        foreach (var (faction, turn) in _turns)
        {
            var clan = players.Where(p => p.Faction == faction).Select(p => (p.Id, p.At)).ToArray();
            Chase(world, population, faction, turn, clan);
            if (turn.Guide is { } guide)
            {
                if (Update(world, population, work, faction, guide, clan)) continue;
                turn.Guide = null;
                turn.Next = world.GameHours + Math.Max(settings.Guides, 0.05) * 24 * (0.75 + Dice(faction, turn.Count).NextDouble() * 0.5);
            }
            else if (settings.Guides > 0 && world.GameHours >= turn.Next && clan.Length > 0 && Present(world, faction)) Call(world, population, work, faction, turn, clan);
        }
    }

    static Random Dice(int faction, int count) => new(unchecked(faction * 7919 + count * 104729 + 60013));

    static bool Present(World world, int faction) => world.Settings.Server is null
        || world.Players.Of(faction) is { Exists: true } clan && world.Players.PresentSeatsOf(clan) > 0;

    static List<(CharacterId Id, int Faction, Vector3 At)> Players(World world)
    {
        var table = world.Characters;
        var all = new List<(CharacterId, int, Vector3)>();
        for (int i = 0; i < table.HighWater; i++)
            if (table.Next[i].Alive && table.Cold(i) is { IsPlayer: true, DiedTick: < 0, Faction: >= 0 } cold) all.Add((table.IdOf(i), cold.Faction, table.Next[i].Position));
        return all;
    }

    void Call(World world, PopulationSystem population, DigWork work, int faction, Turn turn, (CharacterId Id, Vector3 At)[] clan)
    {
        // Someone on the surface: a guide does not walk into a mine or a cave.
        var outside = clan.Where(p => Rumours.Talks(world.Characters, p.Id.Slot) && MathF.Abs(world.Walkability.GroundHeight(p.At.X, p.At.Z) - p.At.Y) < 25
            && !work.Caves.Any(c => c.Holds(p.At))).ToArray();
        int drifters = population.Data.FactionIndex(Rumours.Drifters);
        turn.Next = world.GameHours + 1; // tried again in an hour
        if (outside.Length == 0 || drifters < 0 || population.Data.Relations.IsHostile(drifters, faction)) return;
        var at = OnMap(outside[turn.Count % outside.Length].At);
        if (Rumours.Pick(world, faction, at, turn.Count + 500, t => Vector2.Distance(t.Mouth, at) < TooFar) is not { } town) return;
        int id = population.SpawnPlatoon(world, drifters, Rumours.Traveller, 0, at, 700, 1700, maxMembers: 1);
        if (world.Platoons.Find(id) is not { } made) return;
        PopulationSystem.HoldPlatoon(world, id, mod, true);
        made.ModTags[mod] = Tag(faction);
        turn.Count++;
        var trap = PickTrap(world, population.Data, work, faction, turn.Count, at);
        turn.Guide = new() { Town = town.Seed, Until = world.GameHours + Patience, Trap = trap?.Seed ?? 0, Trick = trap?.Trick ?? Trick.None,
            Shady = trap is not null || Dice(faction, turn.Count * 53 + 29).NextDouble() < Rogues };
    }

    (CharacterId Id, CharacterCold Cold, Vector3 At)? Body(World world, int faction)
    {
        if (world.Platoons.FindByTag(mod, Tag(faction)) is not { State: PlatoonState.Loaded } p || world.Squads.Find(p.SquadId) is not { } squad) return null;
        var table = world.Characters;
        foreach (var id in squad.Members)
            if (table.TryResolveNext(id, out int slot) && table.Next[slot].Alive && table.Cold(slot) is { IsPlayer: false, DiedTick: < 0 } cold)
                return (id, cold, table.Next[slot].Position);
        return null;
    }

    /// False once he is out of the mod's hands.
    bool Update(World world, PopulationSystem population, DigWork work, int faction, Guide guide, (CharacterId Id, Vector3 At)[] clan)
    {
        if (world.Platoons.FindByTag(mod, Tag(faction)) is not { } p) return false;
        double now = world.GameHours;
        var cave = Goal(world, guide);
        if (p.Dead || p.State == PlatoonState.Loaded && Body(world, faction) is null)
        {
            // Dead, enslaved or recruited: whoever has him keeps him.
            if (guide.Stage != Stage.Leaving) DigWork.Notice(world, faction, "The guide will not come any more");
            Release(world, p);
            return false;
        }
        if (guide.Stage == Stage.Leaving)
        {
            // He walks his own way and is taken out of the world as soon as he is out of everybody's sight. A liar runs.
            if (guide.Trap != 0 && Body(world, faction) is { } fleeing) Flee(world, fleeing, clan);
            if (p.State == PlatoonState.Unloaded && population.DespawnPlatoon(world, p.Id)) return false;
            if (now < guide.Until) return true;
            Release(world, p);
            return false;
        }
        if (cave is null || now >= guide.Until || guide.Stage is not (Stage.Leading or Stage.Luring) && cave.Known.ContainsKey(faction)) return Leave(world, faction, guide);

        if (Body(world, faction) is not { } body)
        {
            if (p.State != PlatoonState.Unloaded) return true;
            // Out of sight he comes after the closest of the clan, so nobody can lose him by accident.
            if (clan.Length > 0 && !work.Caves.Any(c => c.Holds(Closest(clan, p.Position).At))) PopulationSystem.SendPlatoon(world, p.Id, mod, Closest(clan, p.Position).Id);
            else PopulationSystem.SendPlatoon(world, p.Id, mod, (Vector2?)null);
            if (clan.Length == 0) return LeftAlone(world, faction, guide);
            guide.Alone = 0; // the way to them may take longer than his patience with those who are gone
            return true;
        }

        if (clan.Length == 0) return LeftAlone(world, faction, guide);
        var near = clan.MinBy(c => Vector3.DistanceSquared(c.At, body.At));
        float gap = Vector3.Distance(near.At, body.At);
        if (gap > Lost || !Present(world, faction)) { if (!LeftAlone(world, faction, guide)) return false; }
        else guide.Alone = 0;
        if (SpringsEarly(world, guide, body, clan, cave) is { } first)
        {
            Spring(world, faction, _turns[faction], guide, body, first, cave);
            return true;
        }
        // Hurt, carried, in a cage or in a fight: his own mind first.
        if (!Rumours.Talks(world.Characters, body.Id.Slot))
        {
            if (body.Cold.InCombat && guide.Stage is Stage.Leading or Stage.Luring) CryForHelp(world, guide, body.Id, near.Id);
            return true;
        }

        var turn = _turns[faction];
        if (guide.Stage is Stage.Leading or Stage.Luring)
        {
            Hear(world, body.Id, Road);
            if (IsAddressed(world, body.Id, clan))
            {
                Attend(world, body, near.Id, Road);
                return true;
            }
        }

        switch (guide.Stage)
        {
            case Stage.Coming when gap <= Close:
                guide.Stage = Stage.Offering;
                guide.Until = now + Patience;
                string name = TownPlaces.NameOf(guide.Town);
                Attend(world, body, near.Id, Talk);
                Rumours.Say(world, body.Id, near.Id, $"Diggers! You are in luck. I was born in {name}, under the rock. {Price(turn.Count)} cats, and the bravest guide in the land is yours.");
                DigWork.Notice(world, faction, $"{body.Cold.Name} knows the way to {name}. Talk to them");
                break;
            case Stage.Coming:
                Walk(world, body, near.At);
                break;
            // The offer is made once, and its time goes on.
            case Stage.Offering:
                Attend(world, body, near.Id, Talk);
                break;
            case Stage.Leading when cave.Holds(body.At) || Vector2.Distance(OnMap(body.At), cave.Mouth) < 130:
                if (gap > Together) // the last ones catch up first
                {
                    Attend(world, body, near.Id, Road);
                    break;
                }
                if (guide.Trap != 0)
                {
                    Rumours.Say(world, body.Id, near.Id, "Here it is! You first. I guard the back. Somebody has to.", free: false);
                    Arrive(world, population, faction, turn, guide, clan, cave);
                    break;
                }
                Rumours.Say(world, body.Id, near.Id, guide.Shady ? "Here it is. What, did you think I would rob you? I thought about it. You looked strong." : "Here it is, and nobody died! I go no further. I owe someone money in there.", free: false);
                return Leave(world, faction, guide, arrived: true);
            case Stage.Leading when gap > Apart || guide.Waiting && gap > Together:
                if (!guide.Waiting) Fuss(world, guide, body.Id, near.Id, Left);
                (guide.Waiting, guide.Rest) = (true, 0);
                Attend(world, body, near.Id, Road); // standing alone, his own mind would take him for a walk
                break;
            // He is back with them. Those who rest get a while of rest, or he would walk to and fro all day.
            case Stage.Leading when guide.Waiting && !SetsOut(world, guide, clan, body.At):
                Attend(world, body, near.Id, Road);
                break;
            case Stage.Leading:
                if (guide.Waiting) Fuss(world, guide, body.Id, near.Id, Again);
                guide.Waiting = false;
                Walk(world, body, Door(world, cave), gap < Beside ? Jog : Stroll); // no faster than they come along
                Chat(world, faction, turn, guide, body, clan, cave);
                break;
            case Stage.Luring:
                Lure(world, faction, turn, guide, body, clan, cave);
                break;
        }
        return true;
    }

    static (CharacterId Id, Vector3 At) Closest((CharacterId Id, Vector3 At)[] clan, Vector2 to) => clan.MinBy(c => Vector2.DistanceSquared(OnMap(c.At), to));

    /// A few hours by himself and he gives up.
    bool LeftAlone(World world, int faction, Guide guide)
    {
        if (guide.Alone == 0) guide.Alone = world.GameHours;
        return world.GameHours - guide.Alone < 3 || Leave(world, faction, guide);
    }

    bool Leave(World world, int faction, Guide guide, bool arrived = false)
    {
        if (!arrived && guide.Stage == Stage.Leading && world.SystemOf<DigWork>()?.Caves.Any(c => c.Seed == guide.Town && c.Known.ContainsKey(faction)) != true)
            DigWork.Notice(world, faction, "The guide went his own way");
        guide.Stage = Stage.Leaving;
        guide.Until = world.GameHours + Goodbye;
        if (Body(world, faction) is { } body) Dismiss(world, body);
        if (world.Platoons.FindByTag(mod, Tag(faction)) is { } p) PopulationSystem.HoldPlatoon(world, p.Id, mod, false);
        return true;
    }

    void Release(World world, Platoon p)
    {
        PopulationSystem.HoldPlatoon(world, p.Id, mod, false);
        p.ModTags.Remove(mod);
    }

    /// The next talk with him opens this conversation.
    internal static void Hear(World world, CharacterId him, string talk)
    {
        if (world.SystemOf<DialogueSystem>() is not { } dialogue || dialogue.InOpenTalk(him) || dialogue._interrupts.GetValueOrDefault(him) == talk) return;
        dialogue._interrupts[him] = talk;
        dialogue._talkVersion++;
    }

    /// He stays with that person and can be spoken to. Left without an order, his own mind takes him for a walk.
    static void Attend(World world, (CharacterId Id, CharacterCold Cold, Vector3 At) body, CharacterId who, string talk)
    {
        Hear(world, body.Id, talk);
        if (body.Cold.OrderQueue.Front is not { Row: TaskType.StayCloseToTarget } order || order.Target != who) world.GiveOrder(body.Id, TaskType.StayCloseToTarget, target: who);
    }

    /// The end of the offer or of the trip: he goes his way, and says nothing about it any more.
    static void Dismiss(World world, (CharacterId Id, CharacterCold Cold, Vector3 At) body)
    {
        if (world.SystemOf<DialogueSystem>() is { } dialogue && dialogue._interrupts.GetValueOrDefault(body.Id) is Talk or Road && dialogue._interrupts.Remove(body.Id)) dialogue._talkVersion++;
        if (body.Cold.OrderQueue.Front is { Row: TaskType.StayCloseToTarget }) PlayerOrders.Stop(world, body.Id.Slot, body.Cold);
    }

    /// His own mind would stroll. The order starts with the pace he had, so both are set.
    static void Pace(World world, (CharacterId Id, CharacterCold Cold, Vector3 At) body, byte pace)
    {
        body.Cold.RunSpeed = pace;
        if (body.Cold.Running?.Row == TaskType.MoveCusOrdered) world.Characters.Next[body.Id.Slot].Mode = pace;
    }

    static void Walk(World world, (CharacterId Id, CharacterCold Cold, Vector3 At) body, Vector3 to, byte pace = Jog)
    {
        Pace(world, body, pace);
        if (body.Cold.Running?.Row == TaskType.MoveCusOrdered && body.Cold.OrderQueue.Front?.Point is { } goal && Vector3.DistanceSquared(goal, to) < 60 * 60) return;
        world.GiveOrder(body.Id, TaskType.MoveCusOrdered, point: to);
    }

    static Vector2 OnMap(Vector3 p) => new(p.X, p.Z);

    public object Publish(World world)
    {
        if (world.Tick % 15 != 0) return _offers;
        var fresh = _turns.Where(t => t.Value.Guide?.Stage is Stage.Offering or Stage.Leading or Stage.Luring).Select(t => (t.Key, t.Value, Body: Body(world, t.Key))).Where(t => t.Body is not null)
            .Select(t => new GuideOffer(t.Body!.Value.Id, t.Key, TownPlaces.NameOf(t.Value.Guide!.Town), Price(t.Value.Count), t.Value.Guide.Stage != Stage.Offering)).ToArray();
        if (!fresh.SequenceEqual(_offers.Offers)) _offers = new(fresh);
        return _offers;
    }

    public void Hash(ref StateHasher h)
    {
        h.Add(_turns.Count);
        foreach (var (faction, turn) in _turns)
        {
            h.Add(faction); h.Add(turn.Next); h.Add(turn.Count); h.Add(turn.GangUntil); h.Add(turn.Hunting ? 1 : 0);
            if (turn.Guide is not { } g) { h.Add(-1); continue; }
            h.Add(g.Town); h.Add((int)g.Stage); h.Add(g.Until); h.Add(g.Alone); h.Add(g.Waiting ? 1 : 0);
            h.Add(g.Shady ? 1 : 0); h.Add(g.Trap); h.Add(g.Paid); h.Add((int)g.Trick); h.Add(g.Chat); h.Add(g.Step); h.Add(g.Speak); h.Add(g.Rest); h.Add(g.Fuss); h.Add((int)g.Said);
        }
    }

    internal void Renumber(World world, Func<int, int> now)
    {
        // Their marks carry the number too. All are looked up before the first one changes.
        var marked = _turns.Keys.SelectMany(f => new[] { (Faction: f, Of: (Func<int, string>)Tag), (Faction: f, Of: GangTag) })
            .Select(m => (m.Faction, m.Of, Platoon: world.Platoons.FindByTag(mod, m.Of(m.Faction)))).Where(m => m.Platoon is not null).ToArray();
        foreach (var (faction, of, platoon) in marked)
            if (now(faction) is >= 0 and var number) platoon!.ModTags[mod] = of(number);
            else Release(world, platoon!);
        FactionNumbers.Renumber(_turns, now);
    }

    public Kept Kept { get; } = new("town-guides");

    public void Write(Stream s) => Kept.Write(s, Save);
    public void Read(Stream s) => Kept.Read(s, Load);

    void Save(Stream s)
    {
        using var w = new BinaryWriter(s, System.Text.Encoding.UTF8, leaveOpen: true);
        w.Write(Format);
        w.Write(_turns.Count);
        foreach (var (faction, turn) in _turns)
        {
            w.Write(faction); w.Write(turn.Next); w.Write(turn.Count); w.Write(turn.GangUntil); w.Write(turn.Hunting); w.Write(turn.Guide is not null);
            if (turn.Guide is not { } g) continue;
            w.Write(g.Town); w.Write((byte)g.Stage); w.Write(g.Until); w.Write(g.Alone); w.Write(g.Waiting);
            w.Write(g.Shady); w.Write(g.Trap); w.Write(g.Paid); w.Write((byte)g.Trick); w.Write(g.Chat); w.Write(g.Step); w.Write(g.Speak); w.Write(g.Rest); w.Write(g.Fuss); w.Write((byte)g.Said);
        }
    }

    void Load(Stream s)
    {
        using var r = new BinaryReader(s, System.Text.Encoding.UTF8, leaveOpen: true);
        if (r.ReadInt32() is not (>= 1 and <= Format and var format)) throw new InvalidDataException("Unknown guide save format.");
        for (int n = r.ReadInt32(); n > 0; n--)
        {
            int faction = r.ReadInt32();
            var turn = new Turn { Next = r.ReadDouble(), Count = r.ReadInt32() };
            if (format >= 2) (turn.GangUntil, turn.Hunting) = (r.ReadDouble(), r.ReadBoolean());
            if (r.ReadBoolean()) turn.Guide = new() { Town = r.ReadInt32(), Stage = (Stage)r.ReadByte(), Until = r.ReadDouble(), Alone = r.ReadDouble(), Waiting = r.ReadBoolean() };
            if (format >= 2 && turn.Guide is { } g)
                (g.Shady, g.Trap, g.Paid, g.Trick, g.Chat, g.Step, g.Speak, g.Rest, g.Fuss, g.Said) = (r.ReadBoolean(), r.ReadInt32(), r.ReadInt32(), (Trick)r.ReadByte(), r.ReadInt32(), r.ReadInt32(), r.ReadDouble(), r.ReadDouble(), r.ReadDouble(), (Remarks)r.ReadByte());
            _turns.Add(faction, turn);
        }
    }

    internal static readonly ICommandCodec<AnswerGuide> AnswerCodec = Net.CodecOf<AnswerGuide>((w, c) => { Net.Character(w, c.Npc); Net.Character(w, c.By); w.Write((byte)c.Answer); },
        (r, tick) => new(Net.Character(r), Net.Character(r), r.ReadByte() is <= (byte)GuideAnswer.Accuse and var answer ? (GuideAnswer)answer : throw new InvalidDataException("Unknown answer to a guide")) { Tick = tick });

    internal static readonly ISnapshotExtraCodec<GuideOffers> OffersCodec = Net.ExtraOf<GuideOffers>((w, all) =>
    {
        w.Write((byte)2); // version
        w.Write((ushort)all.Offers.Length);
        foreach (var o in all.Offers) { Net.Character(w, o.Npc); w.Write(o.Faction); w.Write(o.Town); w.Write(o.Price); w.Write(o.Road); }
    }, r =>
    {
        if (r.ReadByte() != 2) throw new InvalidDataException("Unknown guide format");
        var all = new GuideOffer[r.ReadUInt16()];
        for (int i = 0; i < all.Length; i++) all[i] = new(Net.Character(r), r.ReadInt32(), r.ReadString(), r.ReadInt32(), r.ReadBoolean());
        return new(all);
    });
}

sealed class GuideUi : IUiExtension
{
    public string Id => "excavation-guides";

    public void Register(UiRegistration registration) => registration.AddDialogueReplies(Replies);

    static IEnumerable<UiDialogueReply> Replies(UiDialogueContext talk)
    {
        var npc = talk.Conversation.Npc;
        if (talk.Player is not { } player || talk.Snapshot.Extra<GuideOffers>()?.Offers.FirstOrDefault(o => o.Npc == npc && o.Faction == talk.Snapshot.Viewer.Faction) is not { } offer) yield break;
        if (offer.Road)
        {
            yield return new("How far is it?", () => Send(GuideAnswer.Far));
            yield return new($"What is {offer.Town} like?", () => Send(GuideAnswer.Life));
            yield return new("You are lying to me.", () => Send(GuideAnswer.Accuse));
            yield break;
        }
        yield return new($"Take me to {offer.Town}. ({offer.Price} cats)", () => Send(GuideAnswer.Lead));
        yield return new("Just tell me where it is.", () => Send(GuideAnswer.Tell));
        yield return new("Not interested.", () => Send(GuideAnswer.Decline));

        void Send(GuideAnswer answer)
        {
            talk.Enqueue(new AnswerGuide(npc, player.Id, answer) { Tick = talk.Tick });
            talk.Leave();
        }
    }
}
