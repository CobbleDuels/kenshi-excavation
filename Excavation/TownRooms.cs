using System.Numerics;

namespace Excavation;

/// The rooms that the people of an underground town dug: digs like any other, owned by the town's faction.
public sealed partial class DigWork
{
    internal const string TownPrefix = "town:"; // before the cave's id, where other digs keep who planned them
    internal const int RoomPeople = 2;

    internal static string? TownOf(string? planner) => planner?.StartsWith(TownPrefix, StringComparison.Ordinal) == true ? planner[TownPrefix.Length..] : null;

    /// The rooms of a town in the order they were made; the post of the people of each goes by its place here.
    internal IEnumerable<Dig> RoomsOf(Cave cave) => _digs.Where(d => TownOf(d.Planner) == cave.Id);

    /// Whether the point is on the floor of a room its people dug.
    internal bool InRoom(Cave cave, Vector3 p) => RoomsOf(cave).Any(d => d.IsOpenAt(new(p.X, p.Z)) && MathF.Abs(p.Y - d.Floor) < 25);

    /// The rooms of a town nobody lives in any more go to whoever holds the cave.
    void InheritRooms(Cave cave)
    {
        if (cave.Owner < 0) return;
        foreach (var room in RoomsOf(cave).ToArray())
            if (room.Finished || room.Started) (room.Owner, room.Planner) = (cave.Owner, null);
            else _digs.Remove(room);
    }
}
