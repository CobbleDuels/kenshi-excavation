using System.Numerics;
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

    static readonly Dictionary<string, (Vector3 Eye, int Frame, bool Hidden)> Known = new(StringComparer.Ordinal);
    static int _frame;

    public static void Install(ModContext c) =>
        Hooks.Part(c, "InteriorMaskRenderer.KeepMasksHoldingEye", () => Hooks.Patch(c, typeof(InteriorMaskRenderer), nameof(InteriorMaskRenderer.KeepMasksHoldingEye), postfix: new(typeof(Overlaps), nameof(Part))));

    static void Part(InteriorMaskRenderer __instance, Vector3 eye)
    {
        var near = __instance._near;
        _frame++;
        if (near.Count < 2)
        {
            Known.Clear();
            return;
        }
        if (CaveView.Height(eye.X, eye.Z) > eye.Y) return; // under the ground there is no hill to look over
        var boxes = near.Select(v => BoxOf(__instance, v)).OfType<Box>().OrderBy(b => Vector3.Distance(b.Center, eye) - b.Radius).ToArray();
        var hidden = new HashSet<InteriorVolume>(ReferenceEqualityComparer.Instance);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int far = 1; far < boxes.Length; far++)
            for (int i = 0; i < far; i++)
            {
                Box a = boxes[i], b = boxes[far];
                if (hidden.Contains(a.Volume) || hidden.Contains(b.Volume) || !InLine(a, b, eye)) continue;
                string pair = a.Volume.PlacementId + "|" + b.Volume.PlacementId;
                seen.Add(pair);
                bool looked = Known.TryGetValue(pair, out var known);
                if (!looked || (_frame + far + i) % Turns == 0 && (known.Eye != eye || _frame - known.Frame > 60))
                    Known[pair] = known = (eye, _frame, HillBetween(a, b, eye));
                // The one that is looked into keeps its cut, and so does a cave: without it its mouth is shut.
                if (known.Hidden && (Free(b) ? b : Free(a) ? a : null) is { } loses) hidden.Add(loses.Volume);
            }
        if (Known.Count > seen.Count)
            foreach (string gone in Known.Keys.Where(k => !seen.Contains(k)).ToArray()) Known.Remove(gone);
        if (hidden.Count > 0) near.RemoveAll(hidden.Contains);

        bool Free(Box box) => !__instance._objects.InteriorView.ContainsKey(box.Volume.PlacementId) && !CaveView.IsCave(box.Volume) && !box.Volume.Contains(eye, 2);
    }

    static Box? BoxOf(InteriorMaskRenderer masks, InteriorVolume volume)
    {
        if (!Matrix4x4.Invert(volume.Node, out var toLocal)) return null;
        Vector3 min = new(float.MaxValue), max = new(float.MinValue);
        foreach (string name in volume.MaskMeshes)
            if (masks.Mesh(name) is { Vertices: not null } mesh) (min, max) = (Vector3.Min(min, mesh.Min), Vector3.Max(max, mesh.Max));
        if (min.X > max.X) return null;
        var center = Vector3.Transform((min + max) / 2, volume.Node);
        return new(volume, toLocal, min, max, center, Vector3.Distance(center, Vector3.Transform(max, volume.Node)));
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
