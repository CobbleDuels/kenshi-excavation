using System.Numerics;
using System.Runtime.CompilerServices;
using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Production;

namespace Excavation;

/// Lets Fiefdom run a base dug in the rock as one of its towns. Its people can be hired to dig, whoever stands on the rock above is not in the town,
/// and nobody who lives in a cave of this mod is taken on. Does nothing when that mod isn't there. All of it goes through what Fiefdom offers to other mods.
static class FiefdomLink
{
    internal const string Id = "excavation", Digger = "excavation:digger", Tag = "fiefdom";
    /// How much higher than the town the open ground has to be to count as the rock above it, and how far off the ground somebody on it can be.
    const float Above = 60, Standing = 25;

    /// Called for each world: the other mod is loaded by then, whatever the order. The same names again only take the place of the old ones.
    internal static void Offer(TaskType job)
    {
        if (AppDomain.CurrentDomain.GetAssemblies().LastOrDefault(a => a.GetName().Name == "Fiefdom") is not { } fiefdom) return;
        try
        {
            var api = fiefdom.GetType("Fiefdom.FiefdomApi") ?? throw new MissingMemberException("FiefdomApi");
            void Call(string name, object what) => (api.GetMethod(name) ?? throw new MissingMethodException(name)).Invoke(null, what is Delegate ? [Id, what] : [what]);
            Call("RegisterTownArea", (Func<World, string, Vector3, bool?>)Contains);
            Call("RegisterResidentFilter", (Func<World, ulong, bool>)MayHire);

            TakeOrders(job);
            var type = fiefdom.GetType("Fiefdom.FiefdomJobKind") ?? throw new MissingMemberException("FiefdomJobKind");
            object kind = Activator.CreateInstance(type)!;
            void Set(string name, object value) => (type.GetProperty(name) ?? throw new MissingMemberException(name)).SetValue(kind, value);
            Set("Id", Digger);
            Set("DisplayName", "Digger");
            Set("Task", job);
            Set("TownPlaces", (Func<int, int>)Places);
            var hours = type.GetProperty("DefaultHours") ?? throw new MissingMemberException("DefaultHours");
            hours.SetValue(kind, Enum.Parse(hours.PropertyType, "Day")); // they sleep at night
            Call("RegisterJobKind", kind);
        }
        catch (Exception e)
        {
            // An older Fiefdom without these, or a newer one with others: both mods go on, each by itself.
            Console.Error.WriteLine($"mod       excavation: no link to Fiefdom: {e.GetBaseException().Message.ReplaceLineEndings(" ")}");
        }
    }

    /// Fiefdom hands out work as the player does, by an order, and the game takes only orders it has a row for: one digging job each, without a target.
    /// Apart from Offer, so that a game without that table stops here and not before.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void TakeOrders(TaskType job) => PermaJobs.Rules.TryAdd(job, new(1, false, 0, 0));

    /// One digger for each three people, and one in the smallest town.
    internal static int Places(int residents) => residents <= 0 ? 0 : Math.Clamp(residents / 3, 1, 8);

    /// False: not in the town nor near it. Null: as far as the town reaches.
    internal static bool? Contains(World world, string key, Vector3 at)
    {
        if (world.SystemOf<DigWork>() is not { Kept.Asleep: false } work || Find(world, key) is not { } town) return null;
        float ground = work.BaseHeight(at.X, at.Z);
        if (at.Y > ground - Standing)
        {
            // Out in the open. A town in the rock ends at its roof.
            var center = town.Position;
            bool buried = center.Y < work.BaseHeight(center.X, center.Z) - Above;
            return buried && ground > center.Y + Above ? false : null;
        }
        // Under the ground: in the clan's own rooms, or in a cave or a dig of somebody else, which is another place.
        foreach (var dig in work._digs)
            if (DigWork.Holds(dig, at)) return dig.Owner == town.Owner ? null : false;
        foreach (var cave in work.Caves)
            if (cave.Holds(at)) return cave.Owner == town.Owner ? null : false;
        return null;
    }

    static PlayerTown? Find(World world, string key)
    {
        foreach (var town in world.Buildings.Towns)
            if (town.ModTags.TryGetValue(Tag, out string? tag) && tag.EndsWith(":" + key, StringComparison.Ordinal)) return town; // it writes on or off before the key
        return null;
    }

    /// Those who live in the caves and towns of this mod have their own lives there.
    internal static bool MayHire(World world, ulong person) => !world.Characters.TryResolveNext(world.LastingIds.Find(new(person)), out int slot)
        || world.Characters.Cold(slot) is not { } cold || world.Squads.Find(cold.SquadId) is not { } squad
        || world.Platoons.Find(squad.PlatoonId)?.ModTags.ContainsKey(Id) != true;
}
