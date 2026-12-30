using System.Numerics;
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Navigation;

namespace Excavation;

/// The game knows one ground at each point, so a tunnel takes away the way over it, and what is left without a way to the rest of the world stops being
/// ground: whoever is up there can't take a step, not even to dig.
static class Route
{
    const int Part = 150; // pieces of ground: a few ledges on top of a tunnel are around 50, the upper half of a mountain around 500

    internal static NavWorld? Of(IWalkability ground) =>
        Hooks.Run("the paths of a world", NavigationSync.Paths, () => ((ground as NavAdapter)?.Navmesh ?? ground as NavmeshWalkability)?.World);

    /// Would the dig, with what is already planned, leave part of the land without a way to it?
    internal static bool Cuts(NavWorld world, Dig dig, IEnumerable<DigView> digs) => CutOff(world, dig, [.. digs.Where(o => !o.Finished)]) > Part;

    /// How many pieces of the ground people walk on the dig would cut off. Those of a zone that reach its border count as connected.
    internal static int CutOff(NavWorld world, Dig dig, DigView[] planned)
    {
        var plan = dig.Plan;
        float reach = plan.Shape.Reach + 36;
        ZoneCoordinate a = WorldLayout.ZoneOf(plan.Origin.X - reach, plan.Origin.Y - reach), b = WorldLayout.ZoneOf(plan.Origin.X + reach, plan.Origin.Y + reach);
        int lost = 0;
        for (int x = Math.Min(a.X, b.X); x <= Math.Max(a.X, b.X); x++)
            for (int z = Math.Min(a.Y, b.Y); z <= Math.Max(a.Y, b.Y); z++)
                if (world.Find(new(x, z)) is { } zone) lost += CutOff(zone, dig, planned);
        return lost;
    }

    static int CutOff(ZoneNavMesh zone, Dig dig, DigView[] planned)
    {
        bool[] dug = new bool[zone.PolygonCount], taken = new bool[dug.Length];
        bool any = false;
        void Mark(int n, Vector2 p)
        {
            taken[n] |= Array.Exists(planned, o => o.Covers(p, 9));
            dug[n] |= dig.Digs(p);
        }
        for (int n = 0; n < dug.Length; n++)
        {
            var middle = Vector2.Zero;
            foreach (int v in zone.Polygons[n])
            {
                Vector2 corner = new(zone.Vertices[v].X, zone.Vertices[v].Z);
                middle += corner / zone.Polygons[n].Length;
                Mark(n, corner);
            }
            Mark(n, middle);
            any |= dug[n];
            dug[n] |= taken[n];
        }
        if (!any) return 0;

        var before = Reached((bool[])taken.Clone());
        var after = Reached((bool[])dug.Clone());
        int lost = 0;
        for (int n = 0; n < dug.Length; n++)
            if (before[n] && !after[n]) lost++; // what is dug counts as reached in both
        return lost;

        bool[] Reached(bool[] seen)
        {
            var queue = new Queue<int>();
            foreach (var (dx, dz) in (ReadOnlySpan<(int, int)>)[(1, 0), (-1, 0), (0, 1), (0, -1)])
                for (int polygon = 0; polygon < seen.Length; polygon++)
                    if (!seen[polygon] && zone.Kept[polygon] && AtBorder(zone, polygon, dx, dz))
                    {
                        seen[polygon] = true;
                        queue.Enqueue(polygon);
                    }
            SeedPruner.Spread(zone, seen, queue, zone.InteriorStart);
            return seen;
        }
    }

    /// Whether a piece of ground has an open edge on the side of its zone toward (dx, dz). ZoneNavMesh.BorderEdges told this for the ground people walk on until
    /// Meitou 0.58.0; from 0.59.0 it takes other parameters and lists the ground left out too.
    static bool AtBorder(ZoneNavMesh zone, int polygon, int dx, int dz)
    {
        var beyond = zone.Neighbours[polygon];
        for (int edge = 0; edge < beyond.Length; edge++)
            if (beyond[edge] < 0 && zone.OnBorderLine(polygon, edge, dx, dz)) return true;
        return false;
    }
}
