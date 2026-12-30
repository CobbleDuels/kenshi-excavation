using System.Numerics;
using System.Runtime.CompilerServices;
using Meitou.Data.World;
using Meitou.Game.Rendering.Objects;
using Meitou.Modding;

namespace Excavation;

/// The game takes the ground out of buildings with one stretch of depth for each pixel: from the front of the first building there to the back of the last.
/// Where two of them are in line with a hill between, the hill goes too, and the far one shows through it. Then only one of the two keeps its cut.
static class Overlaps
{
    const float Step = 18, Thick = 10, Skin = 12;
    const int Turns = 6; // each pair is looked at every so many frames

    sealed record Box(InteriorVolume Volume, Matrix4x4 ToLocal, Vector3 Min, Vector3 Max, Vector3 Center, float Radius);
    sealed class CachedBox(Matrix4x4 node, Box? box) { public readonly Matrix4x4 Node = node; public readonly Box? Box = box; }
    readonly record struct OrderedBox(Box Box, float Distance);

    sealed class PairComparer : IEqualityComparer<(InteriorVolume A, InteriorVolume B)>
    {
        public static readonly PairComparer Instance = new();
        public bool Equals((InteriorVolume A, InteriorVolume B) x, (InteriorVolume A, InteriorVolume B) y) =>
            ReferenceEquals(x.A, y.A) && ReferenceEquals(x.B, y.B);
        public int GetHashCode((InteriorVolume A, InteriorVolume B) obj) =>
            HashCode.Combine(RuntimeHelpers.GetHashCode(obj.A), RuntimeHelpers.GetHashCode(obj.B));
    }

    static readonly ConditionalWeakTable<InteriorVolume, CachedBox> BoxCache = new();
    static readonly Dictionary<(InteriorVolume A, InteriorVolume B), (Vector3 Eye, int Frame, bool Hidden)> Known = new(PairComparer.Instance);
    static readonly List<OrderedBox> Boxes = [];
    static readonly HashSet<InteriorVolume> Hidden = new(ReferenceEqualityComparer.Instance);
    static readonly HashSet<(InteriorVolume A, InteriorVolume B)> Seen = new(PairComparer.Instance);
    static readonly List<(InteriorVolume A, InteriorVolume B)> Gone = [];
    static int _frame;

    public static void Install(ModContext c) =>
        Hooks.Part(c, "InteriorMaskRenderer.KeepMasksHoldingEye", () => Hooks.Patch(c, typeof(InteriorMaskRenderer), nameof(InteriorMaskRenderer.KeepMasksHoldingEye), postfix: new(typeof(Overlaps), nameof(Part))));

    static void Part(InteriorMaskRenderer __instance, Vector3 eye)
    {
        var near = __instance._near;
        _frame++;
        // Baseline also resolves vanilla-vs-vanilla hill overlaps, so only skip when fewer than two masks are near.
        if (near.Count < 2)
        {
            if (Known.Count > 0) Known.Clear();
            ClearScratch();
            return;
        }
        if (CaveView.Height(eye.X, eye.Z) > eye.Y) // under the ground there is no hill to look over
        {
            ClearScratch();
            return;
        }

        Boxes.Clear();
        for (int i = 0; i < near.Count; i++)
            if (BoxOf(__instance, near[i]) is { } box)
                Boxes.Add(new(box, Vector3.Distance(box.Center, eye) - box.Radius));
        if (Boxes.Count < 2)
        {
            Known.Clear();
            ClearScratch();
            return;
        }
        Boxes.Sort(static (a, b) => a.Distance.CompareTo(b.Distance));

        Hidden.Clear();
        Seen.Clear();
        for (int far = 1; far < Boxes.Count; far++)
            for (int i = 0; i < far; i++)
            {
                Box a = Boxes[i].Box, b = Boxes[far].Box;
                if (Hidden.Contains(a.Volume) || Hidden.Contains(b.Volume) || !InLine(a, b, eye)) continue;
                var pair = (a.Volume, b.Volume);
                Seen.Add(pair);
                bool looked = Known.TryGetValue(pair, out var known);
                if (!looked || (_frame + far + i) % Turns == 0 && (known.Eye != eye || _frame - known.Frame > 60))
                    Known[pair] = known = (eye, _frame, HillBetween(a, b, eye));
                // The one that is looked into keeps its cut, and so does a cave: without it its mouth is shut.
                if (known.Hidden && (Free(b) ? b : Free(a) ? a : null) is { } loses) Hidden.Add(loses.Volume);
            }
        if (Known.Count > Seen.Count)
        {
            Gone.Clear();
            foreach (var key in Known.Keys)
                if (!Seen.Contains(key)) Gone.Add(key);
            for (int i = 0; i < Gone.Count; i++) Known.Remove(Gone[i]);
        }
        if (Hidden.Count > 0)
            for (int i = near.Count - 1; i >= 0; i--)
                if (Hidden.Contains(near[i])) near.RemoveAt(i);
        ClearScratch();

        bool Free(Box box) => !__instance._objects.InteriorView.ContainsKey(box.Volume.PlacementId) && !CaveView.IsCave(box.Volume) && !box.Volume.Contains(eye, 2);
    }

    /// Scratch lists/sets are reused across frames, but must not pin last frame's volumes between frames.
    static void ClearScratch()
    {
        Boxes.Clear();
        Hidden.Clear();
        Seen.Clear();
        Gone.Clear();
    }

    static Box? BoxOf(InteriorMaskRenderer masks, InteriorVolume volume)
    {
        if (BoxCache.TryGetValue(volume, out var cached) && cached.Node == volume.Node)
            return cached.Box;
        if (!Matrix4x4.Invert(volume.Node, out var toLocal))
        {
            BoxCache.AddOrUpdate(volume, new(volume.Node, null));
            return null;
        }
        Vector3 min = new(float.MaxValue), max = new(float.MinValue);
        int total = 0, loaded = 0;
        foreach (string name in volume.MaskMeshes)
        {
            total++;
            if (masks.Mesh(name) is not { Vertices: not null } mesh) continue;
            loaded++;
            (min, max) = (Vector3.Min(min, mesh.Min), Vector3.Max(max, mesh.Max));
        }
        // Never cache partial bounds when only some of the mask meshes have loaded yet.
        if (total == 0 || loaded < total) return null;
        var center = Vector3.Transform((min + max) / 2, volume.Node);
        var box = new Box(volume, toLocal, min, max, center, Vector3.Distance(center, Vector3.Transform(max, volume.Node)));
        BoxCache.AddOrUpdate(volume, new(volume.Node, box));
        return box;
    }

    /// Could the two cover the same pixel, one behind the other?
    static bool InLine(Box a, Box b, Vector3 eye)
    {
        Vector3 to = a.Center - eye, beyond = b.Center - eye;
        float near = to.Length(), far = beyond.Length();
        if (Vector3.Distance(a.Center, b.Center) < 40) return false;
        if (near <= a.Radius) return true;
        if (far <= b.Radius) return false;
        float angle = MathF.Acos(Math.Clamp(Vector3.Dot(to, beyond) / (near * far), -1, 1));
        return angle < MathF.Asin(a.Radius / near) + MathF.Asin(b.Radius / far);
    }

    /// Over the far one: is more of a hill lost with its cut than would be seen of the rock inside it without?
    static bool HillBetween(Box a, Box b, Vector3 eye)
    {
        int lost = 0, buried = 0;
        for (int x = 0; x <= 4; x++)
            for (int z = 0; z <= 4; z++)
                for (int y = 1; y <= 3; y++)
                {
                    var target = Vector3.Transform(b.Min + (b.Max - b.Min) * new Vector3(x / 4f, y / 3f, z / 4f), b.Volume.Node);
                    if (Across(b, eye, target) is not { } last) continue;
                    var way = target - eye;
                    float length = way.Length(), from = Across(a, eye, target) is { } first ? first.Out : 1;
                    if (Meets(from * length + Skin, last.In * length - Skin)) lost++;
                    else if (!Meets(Skin, last.In * length - Skin) && Meets(last.In * length, last.Out * length)) buried++;

                    bool Meets(float at, float to)
                    {
                        for (; at < to; at += Step)
                        {
                            var p = eye + way * (at / length);
                            if (CaveView.Height(p.X, p.Z) > p.Y + Thick) return true;
                        }
                        return false;
                    }
                }
        return lost > buried;
    }

    /// Where a line goes into the box and out of it, as shares of its length.
    static (float In, float Out)? Across(Box box, Vector3 from, Vector3 to)
    {
        Vector3 a = Vector3.Transform(from, box.ToLocal), d = Vector3.Transform(to, box.ToLocal) - a;
        float first = 0, last = 1;
        for (int i = 0; i < 3; i++)
        {
            if (MathF.Abs(d[i]) < 1e-4f)
            {
                if (a[i] < box.Min[i] || a[i] > box.Max[i]) return null;
                continue;
            }
            float t = (box.Min[i] - a[i]) / d[i], u = (box.Max[i] - a[i]) / d[i];
            (first, last) = (MathF.Max(first, MathF.Min(t, u)), MathF.Min(last, MathF.Max(t, u)));
        }
        return first <= last ? (first, last) : null;
    }
}
