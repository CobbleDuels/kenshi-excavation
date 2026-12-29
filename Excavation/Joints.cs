using System.Collections.Concurrent;
using System.Numerics;
using Meitou.Data.World;

namespace Excavation;

/// The dug ground goes a little past the wall that is seen. When two pieces end up side by side, or one stops right before another, the ground of
/// both becomes a single one and people walk through a wall. Here that wall gives way to a passage, drawn like any other piece.
static class Joints
{
    const float Step = WorldLayout.SampleSpacing, Eye = 16;
    const int Thickest = 3; // terrain steps between the two spaces
    const float Into = 27; // how far the passage goes into each side, past the rounding of its own end

    static DigView[] _digs = [], _seen = [];
    static readonly ConcurrentDictionary<(float Far, float Half), Shape> Passages = []; // shapes compare by reference: the same passage keeps its own
    static (string Id, Tunnel Piece)[] _found = [];

    public static (string Id, Tunnel Piece)[] Between(DigView[] digs)
    {
        if (ReferenceEquals(digs, _digs)) return _found;
        var pieces = digs.Where(o => o is { Tunnel: not null, Finished: true, Breach: null, Plan.Shape.IsStairs: false }).ToArray();
        if (pieces.AsSpan().SequenceEqual(_seen)) // a bite in a piece still being dug changes nothing here
        {
            _digs = digs;
            return _found;
        }
        var found = new List<(string, Tunnel)>();
        for (int i = 0; i < pieces.Length; i++)
            for (int j = i + 1; j < pieces.Length; j++)
                if (MathF.Abs(pieces[i].Floor - pieces[j].Floor) < 1
                    && Vector2.Distance(pieces[i].Plan.Origin, pieces[j].Plan.Origin) < pieces[i].Plan.Shape.Reach + pieces[j].Plan.Shape.Reach + 4 * Step)
                    found.AddRange(Between(pieces[i], pieces[j]));
        _found = [.. found];
        (_seen, _digs) = (pieces, digs); // last: another thread may be asking
        return _found;
    }

    internal static IEnumerable<(string Id, Tunnel Piece)> Between(DigView a, DigView b)
    {
        Tunnel ta = a.Tunnel!, tb = b.Tunnel!;
        int n = 0;
        foreach (var forward in (Vector2[])[new(1, 0), new(-1, 0), new(0, 1), new(0, -1)])
        {
            // Rows of terrain points where one walks straight from the space of one into that of the other, through what is drawn as rock.
            var side = new Vector2(-forward.Y, forward.X);
            var rows = new Dictionary<(int Along, int Across), int>();
            for (int row = 0; row < a.Rows; row++)
                for (int column = 0; column < a.Columns; column++)
                {
                    var (x, z) = WorldLayout.FromSample(a.Column + column, a.Row + row);
                    var p = new Vector2((float)x, (float)z);
                    if (!a.IsOpenAt(p) || !Seen(ta, p) || Seen(ta, p + forward * Step)) continue;
                    for (int far = 1; far <= Thickest + 1; far++)
                    {
                        var q = p + forward * Step * far;
                        if (Seen(tb, q))
                        {
                            if (Walled(p, q)) rows[((int)MathF.Round(Vector2.Dot(p, forward) / Step), (int)MathF.Round(Vector2.Dot(p, side) / Step))] = far;
                            break;
                        }
                        if (!a.IsOpenAt(q) && !b.IsOpenAt(q)) break;
                    }
                }
            // Neighboring rows make one passage; a single one is too narrow to walk.
            foreach (var line in rows.GroupBy(r => r.Key.Along))
            {
                var across = line.OrderBy(r => r.Key.Across).ToArray();
                for (int from = 0, to; from < across.Length; from = to)
                {
                    for (to = from + 1; to < across.Length && across[to].Key.Across == across[to - 1].Key.Across + 1; to++) { }
                    if (to - from < 2) continue;
                    float mid = (across[from].Key.Across + across[to - 1].Key.Across) / 2f * Step, half = MathF.Max((to - from) * Step / 2, 27);
                    float far = across[from..to].Max(r => r.Value) * Step;
                    var origin = forward * (line.Key * Step) + side * mid;
                    yield return ($"{a.Id}~{b.Id}~{n++}", new(new(Passages.GetOrAdd((far, half), p => new($"Joint {p.Far} {p.Half}", [new(0, p.Far, p.Half)])), origin, forward, 0, Into), a.Floor, far + Into));
                }
            }
        }

        bool Walled(Vector2 p, Vector2 q)
        {
            for (float t = 0; t <= 1; t += 0.125f)
                if (Vector2.Lerp(p, q, t) is var m && !Seen(ta, m) && !Seen(tb, m)) return true;
            return false;
        }

        static bool Seen(Tunnel t, Vector2 p) => t.Inside(new(p.X, t.Floor + Eye, p.Y)) > 0;
    }
}
