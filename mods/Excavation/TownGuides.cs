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

/// To a guide: only hear where it is, go there with him, or neither.
public enum GuideAnswer : byte { Tell, Lead, Decline }
public sealed record AnswerGuide(CharacterId Npc, CharacterId By, GuideAnswer Answer) : SimCommand;

/// The guides who wait for an answer, for the replies in the conversation window.
sealed record GuideOffer(CharacterId Npc, int Faction, string Town, int Price);
sealed record GuideOffers(GuideOffer[] Offers);

/// Now and then somebody who was born in an underground town looks a faction up and offers to lead the way.
/// One per faction at a time. He leaves by himself when nobody answers, when he is left behind, and after the trip.
sealed class TownGuides(string mod, DigSettings settings) : ISnapshotSource, IModSaveData, IStateHashed
{
    const int Format = 1, Every = 30;
    const float Close = 70, Apart = 420, Lost = 2500, Together = 220, TooFar = 65000;
    const double Patience = 8, LongestTrip = 48, Goodbye = 12;
    /// What he says when he is spoken to. The game's own people of his kind have no word for a player outside a cage, and then no window opens for the replies.
    internal const string Talk = "guide-talk-excavation.mod", TalkLine = "guide-line-excavation.mod", TalkLater = "guide-later-excavation.mod";

    enum Stage : byte { Coming, Offering, Leading, Leaving }

    sealed class Guide
    {
        public required int Town;
        public Stage Stage;
        public double Until, Alone;
        public bool Waiting;
    }

    sealed class Turn { public double Next; public int Count; public Guide? Guide; }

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
        var talk = data.Add(Talk, FcsRecordType.Dialogue, "Excavation guide");
        talk.References["lines"] = [new FcsReference(TalkLine, 0, 0, 0)];
        var line = data.Add(TalkLine, FcsRecordType.DialogueLine, "Excavation guide offer");
        line.Ints["speaker"] = (int)Talker.Me;
        line.Strings["text0"] = "I was born down there, under the rock. I know the way. So, what do you say?";
        line.References["lines"] = [new FcsReference(TalkLater, 0, 0, 0)]; // without an answer of its own the game shows the line over his head, not in the window
        var later = data.Add(TalkLater, FcsRecordType.DialogueLine, "Excavation guide later");
        later.Ints["speaker"] = (int)Talker.Target;
        later.Strings["text0"] = "Let me think about it.";
    }

    static string Tag(int faction) => $"town-guide/{faction}";
    static int Price(int count) => 600 + count % 3 * 200;
    internal string? StageOf(int faction) => _turns.GetValueOrDefault(faction)?.Guide?.Stage.ToString();

    public void Inputs(World world, IReadOnlyList<SimCommand> commands)
    {
        foreach (var command in commands)
            if (command is AnswerGuide answer && DigWork.Seat(world, answer) is { } seat && DigWork.MayOrder(world, seat, answer.By)) Answer(world, seat.Faction, answer);
    }

    void Answer(World world, PlayerFaction owner, AnswerGuide answer)
    {
        var table = world.Characters;
        if (_turns.GetValueOrDefault(owner.Index) is not { Guide: { Stage: Stage.Offering } guide } turn || Body(world, owner.Index) is not { } body || body.Id != answer.Npc
            || !table.TryResolveNext(answer.By, out int by) || Vector3.Distance(table.Next[by].Position, body.At) > 250) return;
        if (answer.Answer == GuideAnswer.Decline)
        {
            Rumours.Say(world, body.Id, answer.By, "Your loss. Safe digging.", free: false);
            Leave(world, owner.Index, guide);
            return;
        }
        if (answer.Answer == GuideAnswer.Tell)
        {
            Rumours.Say(world, body.Id, answer.By, "Suit yourself. I will mark it for you, roughly.", free: false);
            world.SystemOf<Rumours>()?.Mark(world, owner.Index, guide.Town);
            Leave(world, owner.Index, guide);
            return;
        }
        int price = Price(turn.Count);
        if (owner.Money < price)
        {
            Rumours.Say(world, body.Id, answer.By, $"{price} cats, or I stay where I am.", free: false);
            return;
        }
        owner.Money -= price;
        Dismiss(world, body);
        (guide.Stage, guide.Until, guide.Alone, guide.Waiting) = (Stage.Leading, world.GameHours + LongestTrip, 0, false);
        Rumours.Say(world, body.Id, answer.By, "Stay close. I wait if you fall behind.", free: false);
        DigWork.Notice(world, owner.Index, $"{body.Cold.Name} leads the way to {TownPlaces.NameOf(guide.Town)}");
    }

    public void SlowWorld(World world)
    {
        if (world.Tick % Every != 11 || world.SystemOf<PopulationSystem>() is not { } population || world.SystemOf<DigWork>() is not { } work) return;
        var players = Players(world);
        foreach (var group in players.GroupBy(p => p.Faction))
            if (settings.Guides > 0 && !_turns.ContainsKey(group.Key))
                _turns[group.Key] = new() { Next = world.GameHours + settings.Guides * 24 * (0.6 + Dice(group.Key, 0).NextDouble() * 0.6) };
        foreach (var (faction, turn) in _turns)
        {
            var clan = players.Where(p => p.Faction == faction).Select(p => (p.Id, p.At)).ToArray();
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
        turn.Guide = new() { Town = town.Seed, Until = world.GameHours + Patience };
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
        var cave = work.Towns(world).FirstOrDefault(t => t.Cave.Seed == guide.Town).Cave;
        if (p.Dead || p.State == PlatoonState.Loaded && Body(world, faction) is null)
        {
            // Dead, enslaved or recruited: whoever has him keeps him.
            if (guide.Stage != Stage.Leaving) DigWork.Notice(world, faction, "The guide will not come any more");
            Release(world, p);
            return false;
        }
        if (guide.Stage == Stage.Leaving)
        {
            // He walks his own way and is taken out of the world as soon as he is out of everybody's sight.
            if (p.State == PlatoonState.Unloaded && population.DespawnPlatoon(world, p.Id)) return false;
            if (now < guide.Until) return true;
            Release(world, p);
            return false;
        }
        if (cave is null || now >= guide.Until || guide.Stage != Stage.Leading && cave.Known.ContainsKey(faction)) return Leave(world, faction, guide);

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
        // Hurt, carried, in a cage or in a fight: his own mind first.
        if (!Rumours.Talks(world.Characters, body.Id.Slot)) return true;

        switch (guide.Stage)
        {
            case Stage.Coming when gap <= Close:
                guide.Stage = Stage.Offering;
                guide.Until = now + Patience;
                string name = TownPlaces.NameOf(guide.Town);
                Attend(world, body, near.Id);
                Rumours.Say(world, body.Id, near.Id, $"You dig, don't you? I was born in {name}, under the rock. For {Price(_turns[faction].Count)} cats I take you there.");
                DigWork.Notice(world, faction, $"{body.Cold.Name} knows the way to {name}. Talk to them");
                break;
            case Stage.Coming:
                Walk(world, body, near.At);
                break;
            // The offer is made once, and its time goes on.
            case Stage.Offering:
                Attend(world, body, near.Id);
                break;
            case Stage.Leading when cave.Holds(body.At) || Vector2.Distance(OnMap(body.At), cave.Mouth) < 130:
                if (gap > Together) break; // the last ones catch up first
                Rumours.Say(world, body.Id, near.Id, "Here it is. I go no further.");
                return Leave(world, faction, guide, arrived: true);
            case Stage.Leading when gap > Apart || guide.Waiting && gap > Together:
                guide.Waiting = true;
                Stay(world, body, near.Id);
                break;
            case Stage.Leading:
                guide.Waiting = false;
                var door = cave.Mouth - cave.Forward * 90;
                Walk(world, body, new(door.X, world.Walkability.GroundHeight(door.X, door.Y), door.Y));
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

    /// He stays with that person and can be spoken to. Left without an order, his own mind takes him for a walk.
    static void Attend(World world, (CharacterId Id, CharacterCold Cold, Vector3 At) body, CharacterId who)
    {
        if (world.SystemOf<DialogueSystem>() is { } dialogue && !dialogue.InOpenTalk(body.Id) && dialogue._interrupts.TryAdd(body.Id, Talk)) dialogue._talkVersion++;
        Stay(world, body, who);
    }

    /// He goes back to that person when he is away from them. An order to stand where he is ends at once, and then he walks on.
    static void Stay(World world, (CharacterId Id, CharacterCold Cold, Vector3 At) body, CharacterId who)
    {
        if (body.Cold.OrderQueue.Front is not { Row: TaskType.StayCloseToTarget } order || order.Target != who) world.GiveOrder(body.Id, TaskType.StayCloseToTarget, target: who);
    }

    /// The end of the offer: he goes his way, and says nothing about it any more.
    static void Dismiss(World world, (CharacterId Id, CharacterCold Cold, Vector3 At) body)
    {
        if (world.SystemOf<DialogueSystem>() is { } dialogue && dialogue._interrupts.GetValueOrDefault(body.Id) == Talk && dialogue._interrupts.Remove(body.Id)) dialogue._talkVersion++;
        if (body.Cold.OrderQueue.Front is { Row: TaskType.StayCloseToTarget }) PlayerOrders.Stop(world, body.Id.Slot, body.Cold);
    }

    static void Walk(World world, (CharacterId Id, CharacterCold Cold, Vector3 At) body, Vector3 to)
    {
        if (body.Cold.Running?.Row == TaskType.MoveCusOrdered && body.Cold.OrderQueue.Front?.Point is { } goal && Vector3.DistanceSquared(goal, to) < 60 * 60) return;
        world.GiveOrder(body.Id, TaskType.MoveCusOrdered, point: to);
    }

    static Vector2 OnMap(Vector3 p) => new(p.X, p.Z);

    public object Publish(World world)
    {
        if (world.Tick % 15 != 0) return _offers;
        var fresh = _turns.Where(t => t.Value.Guide?.Stage == Stage.Offering).Select(t => (t.Key, t.Value, Body: Body(world, t.Key))).Where(t => t.Body is not null)
            .Select(t => new GuideOffer(t.Body!.Value.Id, t.Key, TownPlaces.NameOf(t.Value.Guide!.Town), Price(t.Value.Count))).ToArray();
        if (!fresh.SequenceEqual(_offers.Offers)) _offers = new(fresh);
        return _offers;
    }

    public void Hash(ref StateHasher h)
    {
        h.Add(_turns.Count);
        foreach (var (faction, turn) in _turns)
        {
            h.Add(faction); h.Add(turn.Next); h.Add(turn.Count);
            if (turn.Guide is not { } g) { h.Add(-1); continue; }
            h.Add(g.Town); h.Add((int)g.Stage); h.Add(g.Until); h.Add(g.Alone); h.Add(g.Waiting ? 1 : 0);
        }
    }

    internal void Renumber(Func<int, int> now) => FactionNumbers.Renumber(_turns, now);

    public void Write(Stream s)
    {
        using var w = new BinaryWriter(s, System.Text.Encoding.UTF8, leaveOpen: true);
        w.Write(Format);
        w.Write(_turns.Count);
        foreach (var (faction, turn) in _turns)
        {
            w.Write(faction); w.Write(turn.Next); w.Write(turn.Count); w.Write(turn.Guide is not null);
            if (turn.Guide is { } g) { w.Write(g.Town); w.Write((byte)g.Stage); w.Write(g.Until); w.Write(g.Alone); w.Write(g.Waiting); }
        }
    }

    public void Read(Stream s)
    {
        using var r = new BinaryReader(s, System.Text.Encoding.UTF8, leaveOpen: true);
        if (r.ReadInt32() is not (>= 1 and <= Format)) throw new InvalidDataException("Unknown guide save format.");
        for (int n = r.ReadInt32(); n > 0; n--)
        {
            int faction = r.ReadInt32();
            var turn = new Turn { Next = r.ReadDouble(), Count = r.ReadInt32() };
            if (r.ReadBoolean()) turn.Guide = new() { Town = r.ReadInt32(), Stage = (Stage)r.ReadByte(), Until = r.ReadDouble(), Alone = r.ReadDouble(), Waiting = r.ReadBoolean() };
            _turns.Add(faction, turn);
        }
    }

    internal static readonly ICommandCodec<AnswerGuide> AnswerCodec = Net.CodecOf<AnswerGuide>((w, c) => { Net.Character(w, c.Npc); Net.Character(w, c.By); w.Write((byte)c.Answer); },
        (r, tick) => new(Net.Character(r), Net.Character(r), r.ReadByte() is <= (byte)GuideAnswer.Decline and var answer ? (GuideAnswer)answer : throw new InvalidDataException("Unknown answer to a guide")) { Tick = tick });

    internal static readonly ISnapshotExtraCodec<GuideOffers> OffersCodec = Net.ExtraOf<GuideOffers>((w, all) =>
    {
        w.Write((byte)1); // version
        w.Write((ushort)all.Offers.Length);
        foreach (var o in all.Offers) { Net.Character(w, o.Npc); w.Write(o.Faction); w.Write(o.Town); w.Write(o.Price); }
    }, r =>
    {
        if (r.ReadByte() != 1) throw new InvalidDataException("Unknown guide format");
        var all = new GuideOffer[r.ReadUInt16()];
        for (int i = 0; i < all.Length; i++) all[i] = new(Net.Character(r), r.ReadInt32(), r.ReadString(), r.ReadInt32());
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
