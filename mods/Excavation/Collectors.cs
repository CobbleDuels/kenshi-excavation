using Meitou.Game.Ui;
using Meitou.Modding;

namespace Excavation;

/// The talk with who leads those that want to be paid. What they do is in Defence.cs.
sealed class Collectors : IUiExtension
{
    internal const string Talk = "excavation-toll-talk", TalkLine = "excavation-toll-line", TalkLater = "excavation-toll-later";

    public string Id => "excavation-collectors";

    internal static void AddTalk(ModDataContext data) =>
        TownGuides.AddOne(data, Talk, TalkLine, TalkLater, "Excavation collector", "A nice hole you have here. It would be a pity if something happened to it. We can see to it that nothing does.", "I have to think about it.");

    public void Register(UiRegistration registration) => registration.AddDialogueReplies(Replies);

    static IEnumerable<UiDialogueReply> Replies(UiDialogueContext talk)
    {
        var npc = talk.Conversation.Npc;
        if (talk.Player is not { } player || talk.Snapshot.Extra<Colonies>()?.All.FirstOrDefault(c => c.Town.Defence.Asker == npc && c.Clan == talk.Snapshot.Viewer.Faction) is not { } town) yield break;
        yield return new($"Take it and go. ({TownScreen.Asked(town.Town.Defence)})", () => Send(ColonyDo.PayOff));
        if (!town.Town.Defence.Haggled) yield return new("That is too much. Look at our guards.", () => Send(ColonyDo.Haggle));
        yield return new("You get nothing here.", () => Send(ColonyDo.Refuse));

        void Send(ColonyDo what)
        {
            talk.Enqueue(new RunTown(town.Cave, player.Id, what) { Tick = talk.Tick });
            talk.Leave();
        }
    }
}
