using System.Numerics;
using Meitou.Modding;

namespace Excavation;

/// The volume about to be dug, as a hologram: the exact outline of the hole on the visible rock, the inside as a grid through it, and the rest
/// of the volume through the mountain. Where two figures meet there is no wall: the whole plan reads as one space. Computed per pixel over the scene depth, so it never disappears inside the stone.
public static class Hologram
{
    public enum Style { Tunnel = 1, Pit = 2, Ramp = 3 }

    /// X is forward from the origin. From and To cut the part still to dig; the profile runs the whole way from Start to End.
    public sealed record Figure(Style Style, Vector3 Origin, Vector2 Forward, float From, float To, Vector4 Plan, float Top, Vector3 Color, float Intensity, float XRay)
    {
        public float Start { get; init; }
        public float End { get; init; }
        /// Half width and half height of the tunnel at Columns points, from Start to End.
        public (float Width, float Height)[]? Profile { get; init; }
        /// 1 when the light runs along it: under the aim and where people are digging.
        public float Pulse { get; init; }
        /// Already dug: only seen through the mountain, never over the real rock.
        public bool Open { get; init; }
    }

    public const int Slots = 12;
    const int Columns = 64;
    const float MaxWidth = 256, MaxHeight = 128;

    /// What to draw; replaced as a whole every frame.
    public static volatile Figure[] Figures = [];

    static readonly PostTexture Profiles = new(Columns, Slots, PostTextureFormat.Rgba8, PostTextureFilter.Linear);
    static readonly byte[] Pixels = new byte[Columns * Slots * 4];
    static readonly string[] UA = UniformNames("uA"), UB = UniformNames("uB"), UC = UniformNames("uC"), UD = UniformNames("uD"), UE = UniformNames("uE");
    static readonly (float, float)[][] _uploadedProfiles = new (float, float)[Slots][];
    static readonly bool[] _uploadedHasProfile = new bool[Slots];

    static string[] UniformNames(string name)
    {
        var names = new string[Slots];
        for (int i = 0; i < Slots; i++) names[i] = $"{name}[{i}]";
        return names;
    }

    public static void Install(ModContext c) => c.AddPostPass(new PostPass("excavation preview", Shader) { Prepare = Prepare });

    public static readonly Vector3 Blue = new(0.16f, 0.52f, 1f), Red = new(1f, 0.22f, 0.12f);

    public static Figure From(Tunnel tunnel, float from, Vector3 color, float intensity, float xray)
    {
        var whole = tunnel with { End = tunnel.Plan.Shape.End + 4 };
        var profile = new (float, float)[Columns];
        for (int i = 0; i < Columns; i++) profile[i] = whole.Section(whole.Start + (whole.End - whole.Start) * i / (Columns - 1));
        return new(Style.Tunnel, tunnel.Origin, tunnel.Plan.Forward, MathF.Max(from, whole.Start), whole.End, default, 90, color, intensity, xray)
        {
            Start = whole.Start, End = whole.End, Profile = profile, Plan = new(0, 0, tunnel.Plan.Shape.IsStairs && tunnel.Ramp is { } r ? r.Floor - tunnel.Floor : 0, 0),
        };
    }

    public static Figure From(Plan plan, float floor, float top, Vector3 color, float intensity, float xray)
    {
        var f = plan.Shape;
        // Up to two boxes, one behind the other: width of the first, where it ends, width of the second. Or a radius.
        var p = f.CircleRadius > 0 ? new Vector4(0, 0, 0, f.CircleRadius) : new Vector4(f.Boxes[0].HalfWidth, f.Boxes[0].X1, f.Boxes[^1].HalfWidth, 0);
        return new(Style.Pit, new(plan.Origin.X, floor, plan.Origin.Y), plan.Forward, f.Start, f.End, p, top - floor, color, intensity, xray);
    }

    public static Figure Ramp(Plan plan, float floor, float rise, float from, Vector3 color, float intensity) =>
        new(Style.Ramp, new(plan.Origin.X, floor, plan.Origin.Y), plan.Forward, from, plan.Shape.End,
            new(plan.Shape.Boxes[0].HalfWidth, rise * plan.Shape.End, 0, 0), 0, color, intensity, 1);

    static void Prepare(PostPassFrame q)
    {
        var figures = Figures;
        if (figures.Length == 0 || !q.HasScene)
        {
            q.Skip = true;
            return;
        }
        float high = MathF.Tan(q.FieldOfView / 2);
        var v = q.View;
        q.Set("uRight", new Vector3(v.M11, v.M21, v.M31) * high * q.Aspect);
        q.Set("uUp", new Vector3(v.M12, v.M22, v.M32) * (q.TopDown ? -high : high));
        q.Set("uBack", new Vector3(v.M13, v.M23, v.M33));
        q.Set("uPixel", 2 * high / q.Height);
        // Figures (and their Profile arrays) may be fresh each frame: skip the texture upload only when the profile data itself is unchanged.
        bool profilesChanged = false;
        for (int i = 0; i < Slots; i++)
        {
            if (i >= figures.Length)
            {
                q.Set(UA[i], Vector4.Zero);
                if (_uploadedHasProfile[i])
                {
                    ClearProfileRow(i);
                    profilesChanged = true;
                }
                continue;
            }
            var f = figures[i];
            q.Set(UA[i], new Vector4(f.Origin - q.Eye, (float)f.Style));
            q.Set(UB[i], new Vector4(f.Forward, f.From, f.To));
            q.Set(UC[i], f.Style == Style.Tunnel ? new(f.Start, f.End, f.Plan.Z, 0) : f.Plan);
            q.Set(UD[i], new Vector4(f.Color, f.Intensity));
            q.Set(UE[i], new Vector4(f.Top, f.XRay, f.Pulse, f.Open ? 1 : 0));
            var profile = f.Profile;
            if (profile is null || profile.Length != Columns)
            {
                if (_uploadedHasProfile[i])
                {
                    ClearProfileRow(i);
                    profilesChanged = true;
                }
                continue;
            }
            var snap = _uploadedProfiles[i] ??= new (float, float)[Columns];
            bool same = _uploadedHasProfile[i];
            for (int x = 0; same && x < Columns; x++)
                if (snap[x] != profile[x]) same = false;
            if (same) continue;
            for (int x = 0; x < Columns; x++)
            {
                snap[x] = profile[x];
                int n = (i * Columns + x) * 4;
                Pixels[n] = Byte(profile[x].Width / MaxWidth);
                Pixels[n + 1] = Byte(profile[x].Height / MaxHeight);
            }
            _uploadedHasProfile[i] = true;
            profilesChanged = true;
        }
        if (profilesChanged) Profiles.SetPixels(Pixels);
        q.Bind("uProfiles", Profiles);

        static byte Byte(float f) => (byte)MathF.Round(Math.Clamp(f, 0, 1) * 255);

        static void ClearProfileRow(int row)
        {
            for (int x = 0; x < Columns; x++)
            {
                int n = (row * Columns + x) * 4;
                Pixels[n] = 0;
                Pixels[n + 1] = 0;
            }
            _uploadedHasProfile[row] = false;
        }
    }

    const string Shader = """
        #version 330 core
        in vec2 vUv;
        out vec4 oColor;
        uniform sampler2D uImage;
        uniform sampler2D uDepth;
        uniform sampler2D uProfiles;
        uniform vec2 uPlanes;
        uniform float uTime;
        uniform vec3 uRight, uUp, uBack;
        uniform float uPixel;
        const int SLOTS = 12;
        uniform vec4 uA[SLOTS], uB[SLOTS], uC[SLOTS], uD[SLOTS], uE[SLOTS];
        """ + PostPass.DepthGlsl + """

        // The current figure: origin (relative to the eye) and style, forward and stretch, dimensions, color and intensity; top, x-ray, pulse and whether it is already open.
        vec4 A, B, C, D, E;
        int slot;

        void load(int i) { slot = i; A = uA[i]; B = uB[i]; C = uC[i]; D = uD[i]; E = uE[i]; }

        // Into the figure's space: x forward, y height, z sideways.
        vec3 toLocal(vec3 p) { return vec3(dot(p.xz, B.xy), p.y, dot(p.xz, vec2(-B.y, B.x))); }

        vec2 section(float x)
        {
            float u = (0.5 + 63.0 * clamp((x - C.x) / max(C.y - C.x, 1.0), 0.0, 1.0)) / 64.0;
            return max(textureLod(uProfiles, vec2(u, (float(slot) + 0.5) / float(SLOTS)), 0.0).rg * vec2(256.0, 128.0), vec2(0.5));
        }

        // How far the floor of the stairs is from that of their near end.
        float low(float x) { return A.w < 1.5 && C.z != 0.0 ? C.z * clamp((x - 18.0) / max(C.y - 58.0, 1.0), 0.0, 1.0) : 0.0; }

        // Approximate distance, positive inside, not counting the floor.
        float sides(vec3 p)
        {
            float f = min(p.x - B.z, B.w - p.x);
            if (A.w < 1.5)
            {
                p.y -= low(p.x);
                vec2 s = section(p.x);
                vec2 q = vec2(p.z / s.x, (p.y - 0.55 * s.y) / s.y);
                return min(f, (1.0 - length(q)) * min(s.x, s.y));
            }
            if (C.w > 0.0) return C.w - length(p.xz);
            float first = min(C.x - abs(p.z), C.y - p.x), second = min(C.z - abs(p.z), p.x - C.y + 0.01);
            return min(f, max(first, C.y >= B.w ? -1e5 : second));
        }

        float inside(vec3 p) { return min(sides(p), p.y - low(p.x)); }

        float gridLine(float where, float stride, float px)
        {
            float d = abs(fract(where / stride - 0.5) - 0.5) * stride, halfWidth = max(0.28, px * 0.55);
            return (1.0 - smoothstep(halfWidth, halfWidth + px, d)) * clamp(stride / (px * 5.0), 0.0, 1.0);
        }

        vec3 normal(vec3 p)
        {
            const float e = 0.6;
            float f = inside(p);
            return normalize(vec3(inside(p + vec3(e, 0, 0)) - f, inside(p + vec3(0, e, 0)) - f, inside(p + vec3(0, 0, e)) - f) + 1e-5);
        }

        // A 2 m grid on the surface of the volume.
        float grid(vec3 p, vec3 n, float px)
        {
            p.y -= low(p.x);
            if (p.y < 0.8) return max(gridLine(p.x, 20.0, px), gridLine(p.z, 20.0, px));
            if (A.w < 1.5 && abs(n.x) > 0.8) return max(gridLine(p.z, 20.0, px), gridLine(p.y, 20.0, px)); // the far wall
            float rings = gridLine(p.x, 20.0, px);
            if (A.w < 1.5)
            {
                vec2 s = section(p.x);
                float around = atan((p.y - 0.55 * s.y) / s.y, p.z / s.x) * 8.0 / 3.14159;
                return max(rings, gridLine(around * 18.0, 18.0, px));
            }
            float along = abs(n.x) > abs(n.z) ? p.z : p.x;
            if (C.w > 0.0) along = atan(p.z, p.x) * C.w;
            return max(gridLine(along, 20.0, px), gridLine(p.y, 10.0, px));
        }

        void paint(inout vec3 color, vec3 tone, float amount) { color = mix(color, tone, clamp(amount, 0.0, 1.0)); }

        // Does the point (from the eye) fall inside another figure? Which one; -1 for none.
        int otherAt(vec3 point)
        {
            int self = slot, found = -1;
            for (int i = 0; i < SLOTS && found < 0; i++)
            {
                if (i == self || uA[i].w < 0.5 || uA[i].w > 2.5) continue;
                load(i);
                vec3 p = toLocal(point - A.xyz);
                if (p.y - low(p.x) > -0.5 && p.y - low(p.x) < E.x && p.x > B.z && p.x < B.w && sides(p) > 0.4) found = i;
            }
            load(self);
            return found;
        }

        // Where the ray enters and leaves the figure's box.
        vec2 box(vec3 o, vec3 d)
        {
            float halfWidth = C.w > 0.0 ? C.w : A.w < 1.5 ? 256.0 : max(C.x, C.z);
            float rise = A.w < 1.5 ? C.z : 0.0;
            vec3 mn = vec3(B.z, min(rise, 0.0), -halfWidth) - 8.0, mx = vec3(B.w, E.x + max(rise, 0.0), halfWidth) + 8.0, inv = 1.0 / (d + vec3(equal(d, vec3(0.0))) * 1e-6);
            vec3 ta = (mn - o) * inv, tb = (mx - o) * inv, lo = min(ta, tb), hi = max(ta, tb);
            return vec2(max(max(lo.x, lo.y), max(lo.z, 0.0)), min(hi.x, min(hi.y, hi.z)));
        }

        // Walks the volume until it changes sides; -1 if it never does.
        float findCrossing(vec3 o, vec3 d, float from, float to, bool open)
        {
            float stride = (to - from) / 56.0, before = from, hit = -1.0;
            for (int i = 1; i <= 56; i++)
            {
                float t = from + stride * float(i);
                if (inside(o + d * t) > 0.0 != open) { hit = t; break; }
                before = t;
            }
            if (hit < 0.0) return hit;
            for (int i = 0; i < 7; i++)
            {
                float m = (before + hit) * 0.5;
                if (inside(o + d * m) > 0.0 != open) hit = m; else before = m;
            }
            return hit;
        }

        void volume(inout vec3 color, vec3 dir, float scene, bool sky)
        {
            vec3 o = toLocal(-A.xyz), d = toLocal(dir);
            vec2 span = box(o, d);
            if (span.x >= span.y || scene > span.y) return;

            vec4 tint = D;
            vec3 light = mix(tint.rgb, vec3(1.0), 0.6), ground = o + d * scene;
            float px = scene * uPixel, f = sides(ground), pulse = 0.0;
            bool open = scene >= span.x && !sky && f > 0.0 && ground.y - low(ground.x) > 1.5;
            if (E.w > 0.5 && (open || inside(o) > 0.0)) return;
            bool outline = !sky && scene >= span.x && E.w < 0.5 && abs(f) < 40.0 && otherAt(dir * scene) < 0;
            float xray = E.y, rise = smoothstep(0.5, 4.0, ground.y);

            float hit = findCrossing(o, d, max(span.x, scene), span.y, open);
            if (open)
            {
                // Through the passage, the gaze goes on into the neighboring piece.
                for (int n = 0; n < 4 && hit > 0.0; n++)
                {
                    int i = otherAt(dir * hit);
                    if (i < 0) break;
                    if (uE[i].w > 0.5) { hit = -1.0; break; }
                    load(i);
                    o = toLocal(-A.xyz); d = toLocal(dir);
                    hit = findCrossing(o, d, hit, box(o, d).y, true);
                }
            }
            else if (hit > 0.0 && (xray <= 0.0 || otherAt(dir * hit) >= 0)) hit = -1.0;

            if (hit > 0.0)
            {
                vec3 p = o + d * hit, n = normal(p), view = normalize(d);
                float depth = (hit - scene) * length(d), facing = abs(dot(n, view));
                float g = grid(p, n, hit * uPixel / max(facing, 0.2));
                pulse = E.z * exp(-abs(p.x - fract(uTime * 0.28) * (B.w - B.z + 60.0) - B.z + 30.0) / 9.0);
                if (open)
                {
                    // Through the hole: dark at the far end, with a grid on the walls.
                    float near = exp(-depth / 260.0);
                    paint(color, tint.rgb * (0.05 + 0.20 * near + 0.16 * pulse + 0.10 * (1.0 - facing)), 0.80 * tint.a);
                    paint(color, mix(tint.rgb, light, near), g * (0.25 + 0.65 * near) * tint.a);
                }
                else
                {
                    float fade = mix(0.65, 1.0, exp(-depth / 900.0)) * xray * tint.a, rim = pow(1.0 - facing, 2.5);
                    paint(color, tint.rgb, (0.15 + 0.40 * rim + 0.16 * pulse) * fade);
                    paint(color, light, (g * 0.38 + rim * 0.18) * fade);
                }
            }

            // The floor plan: the outline of the floor through the mountain, only around the whole space.
            if (!open && xray > 0.0 && d.y < 0.0 && low(1e5) == 0.0)
            {
                float t = (0.6 - o.y) / d.y;
                vec3 p = o + d * t;
                if (t > scene && t < span.y * 1.02)
                {
                    float q = t * uPixel / max(abs(normalize(d).y), 0.3), l = sides(p), thick = max(1.0, q);
                    if (l > -thick * 3.0 && otherAt(dir * t) < 0)
                    {
                        if (l > 0.0) paint(color, tint.rgb, 0.16 * xray * tint.a);
                        paint(color, light, (1.0 - smoothstep(thick, thick + q * 1.3, abs(l))) * 1.1 * xray * tint.a);
                    }
                }
            }

            // The outline of the hole on the surface, with a glow outward.
            if (outline)
            {
                float thick = max(0.8, px);
                paint(color, tint.rgb, exp(-max(-f, 0.0) / 5.0) * (f > 0.0 ? 0.0 : 0.45) * rise * tint.a);
                paint(color, light, (1.0 - smoothstep(thick, thick + px * 1.3, abs(f))) * rise * tint.a);
            }
        }

        void ramp(inout vec3 color, vec3 dir, float scene)
        {
            vec3 o = toLocal(-A.xyz), d = toLocal(dir);
            float rise = C.y / max(B.w, 1.0), t = (o.x * rise - o.y + 1.5) / (d.y - d.x * rise);
            vec3 p = o + d * t;
            float f = min(min(p.x - B.z, B.w - p.x), C.x - abs(p.z));
            if (t <= 0.0 || f < -8.0) return;
            float px = t * uPixel, strength = (t < scene ? 1.0 : 0.6) * D.a;
            float g = max(gridLine(p.x, 20.0, px / max(abs(normalize(d).y), 0.25)), gridLine(p.z, 20.0, px));
            vec3 light = mix(D.rgb, vec3(1.0), 0.6);
            if (f > 0.0)
            {
                paint(color, D.rgb, (0.30 + 0.2 * exp(-abs(p.x - fract(uTime * 0.28) * B.w) / 9.0)) * strength);
                paint(color, light, g * 0.5 * strength);
            }
            paint(color, light, (1.0 - smoothstep(1.1, 1.1 + px * 1.5, abs(f))) * strength);
        }

        // The depth between pixels, when they belong to the same surface: the outline does not go jagged.
        float sceneDepth(out bool sky)
        {
            ivec2 size = textureSize(uDepth, 0);
            vec2 p = vUv * vec2(size) - 0.5, q = fract(p);
            ivec2 i = ivec2(floor(p)), m = size - 1;
            float a = texelFetch(uDepth, clamp(i, ivec2(0), m), 0).r, b = texelFetch(uDepth, clamp(i + ivec2(1, 0), ivec2(0), m), 0).r,
                c = texelFetch(uDepth, clamp(i + ivec2(0, 1), ivec2(0), m), 0).r, e = texelFetch(uDepth, clamp(i + 1, ivec2(0), m), 0).r;
            float near = q.y < 0.5 ? (q.x < 0.5 ? a : b) : (q.x < 0.5 ? c : e);
            sky = depthIsSky(near);
            if (sky) return 1e7;
            float z = depthViewZ(near, uPlanes);
            vec4 zs = vec4(depthViewZ(a, uPlanes), depthViewZ(b, uPlanes), depthViewZ(c, uPlanes), depthViewZ(e, uPlanes));
            if (any(greaterThan(abs(zs - z), vec4(z * 0.03)))) return z;
            return mix(mix(zs.x, zs.y, q.x), mix(zs.z, zs.w, q.x), q.y);
        }

        void figure(inout vec3 color, vec3 dir, float scene, bool sky)
        {
            if (A.w < 0.5) return;
            if (A.w > 2.5) ramp(color, dir, scene);
            else volume(color, dir, scene, sky);
        }

        void main()
        {
            vec4 image = texture(uImage, vUv);
            vec3 color = image.rgb, dir = uRight * (vUv.x * 2.0 - 1.0) + uUp * (vUv.y * 2.0 - 1.0) - uBack;
            bool sky;
            float scene = sceneDepth(sky);
            for (int i = SLOTS - 1; i >= 0; i--)
            {
                load(i);
                figure(color, dir, scene, sky);
            }
            oColor = vec4(color, image.a);
        }
        """;
}
