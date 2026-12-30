using System.Numerics;
using Meitou.Game.Audio;
using Meitou.Modding;

namespace Excavation;

/// What an empty cave sounds like: drops, settling stone, air at the mouth, a low presence and whatever the region adds. All of it is made here, with the
/// echo of a stone hall already in it; silence between sounds matters as much as they do.
sealed class CaveSound(ModStreams streams)
{
    public const int Rate = 24000;
    const int VoiceLimit = 6;

    enum Kind { Drop, Pebbles, Trickle, Groan, Creak, Chirp, Whisper }
    sealed record Voice(ModStream Handle, DigSound.Sample Sample, Vector3 At, double End);

    readonly List<Voice> _voices = [];
    readonly Dictionary<Bed.Kind, (ModStream Handle, Bed Bed)> _beds = [];
    readonly double[] _next = new double[Enum.GetValues<Kind>().Length];
    static Task<float[][][]>? _clips;
    readonly List<(double When, Vector3 At)> _splashes = [];
    string? _cave;
    Vector3[] _spots = [];
    Random _dice = new(0);
    int _world = -1;
    double _clock, _nextTrace, _nextSplash;

    public void Frame(ModFrame frame, float volume, IReadOnlyList<Cave> caves, Action<Vector3> splash)
    {
        var eye = frame.CameraEye;
        if (_world != frame.WorldNumber || !(volume > 0) || frame.Snapshot.Tick < 0 || !float.IsFinite(streams.HeardDistanceSquared(eye)))
        {
            Stop();
            _world = frame.WorldNumber;
            return;
        }
        _clips ??= Task.Run(() => Enum.GetValues<Kind>().Select(k => Enumerable.Range(0, k is Kind.Drop ? 10 : 5).Select(i => Make(k, new Random(i * 97 + (int)k * 13 + 1))).ToArray()).ToArray());
        if (frame.Paused) { Fade(0); return; }
        _clock += frame.Seconds;

        // The one the camera is in, or whose mouth it is close to.
        Cave? cave = null;
        float nearest = 700;
        for (int i = 0; i < caves.Count; i++)
        {
            var c = caves[i];
            float dx = eye.X - c.Origin.X, dz = eye.Z - c.Origin.Z, limit = c.Reach + nearest;
            if (dx * dx + dz * dz > limit * limit) continue;
            float d = c.Inside(eye) > 0 ? 0 : Vector3.Distance(eye, new(c.Mouth.X, c.MouthFloor + 15, c.Mouth.Y));
            if (d < nearest) (cave, nearest) = (c, d);
        }
        for (int i = _voices.Count - 1; i >= 0; i--)
        {
            if (_voices[i].Handle.Alive && _clock < _voices[i].End) continue;
            streams.Stop(_voices[i].Handle, 0.05f);
            _voices.RemoveAt(i);
        }
        for (int i = _splashes.Count - 1; i >= 0; i--)
            if (_clock >= _splashes[i].When)
            {
                splash(_splashes[i].At);
                _splashes.RemoveAt(i);
            }
        if (_clock >= _nextTrace)
        {
            foreach (var v in _voices) v.Sample.Obstruction = DigSound.Trace(eye, v.At);
            _nextTrace = _clock + 0.2;
        }
        if (cave is null) { Fade(0); return; }

        var mood = CaveView.MoodOf(cave);
        float quiet = cave.Kind == CaveKind.Town ? 0.3f : 1;
        bool inside = CaveView.Around(eye) is not null;
        float db = 20 * MathF.Log10(Math.Clamp(volume, 0.0001f, 1));
        if (_cave != cave.Id)
        {
            _cave = cave.Id;
            _spots = Spots(cave);
            _dice = new(unchecked(cave.Seed * 31 + 17));
            for (int i = 0; i < _next.Length; i++) _next[i] = _clock + 2 + _dice.NextDouble() * 6;
        }

        // Deeper means closer to the drone and further from the wind.
        var mouth = new Vector3(cave.Mouth.X, cave.FloorAt(cave.Mouth.X, cave.Mouth.Y) + 25, cave.Mouth.Y);
        float deep = inside ? Mood.Step(60, 420, Vector3.Distance(eye, mouth)) : 0;
        Keep(Bed.Kind.Wind, mood.Wind * (inside ? 1 : 0.5f), mouth, -17, 760);
        Keep(Bed.Kind.Drone, quiet * mood.Drone * (inside ? 0.25f + 0.75f * deep : 0.2f), inside ? eye : mouth, -19, 400);
        Keep(Bed.Kind.Surf, mood.Surf * (inside ? 1 - 0.55f * deep : 0.4f), mouth, -15, 1400);
        Keep(Bed.Kind.Insects, quiet * mood.Insects * (inside ? 1 - 0.6f * deep : 0.6f), mouth, -27, 900);

        if (CaveView.SpringOf(cave) is { } spring)
        {
            Keep(Bed.Kind.Water, inside ? 1 : 0.35f, spring.Foot + new Vector3(0, 8, 0), -14, 520);
            if (inside && _clock >= _nextSplash)
            {
                _nextSplash = _clock + 0.12;
                float a = MathF.Tau * _dice.NextSingle(), far = 1 + 6 * _dice.NextSingle();
                splash(new(spring.Foot.X + far * MathF.Cos(a), spring.Level, spring.Foot.Z + far * MathF.Sin(a)));
            }
        }
        else if (_beds.TryGetValue(Bed.Kind.Water, out var dry)) dry.Bed.Level = 0;

        if (!inside || _clips is not { IsCompletedSuccessfully: true } || _spots.Length == 0) return;
        Now(Kind.Drop, mood.Drips, -13, 520);
        Now(Kind.Pebbles, mood.Trickle * 0.8f, -17, 700);
        Now(Kind.Trickle, mood.Trickle, -23, 450);
        Now(Kind.Groan, quiet * 0.28f * mood.Drone, -17, 1600);
        Now(Kind.Creak, mood.Metal + (cave.Kind == CaveKind.Ruin ? 1.2f : 0), -21, 1200);
        Now(Kind.Chirp, quiet * mood.Insects * 3, -29, 420);
        Now(Kind.Whisper, quiet * mood.Whispers * 0.7f, -25, 700);

        void Now(Kind kind, float perMinute, float level, float reach)
        {
            if (perMinute <= 0 || _clock < _next[(int)kind]) return;
            // Uneven gaps, now and then a long one.
            double gap = -Math.Log(1 - 0.98 * _dice.NextDouble()) * 60 / perMinute;
            _next[(int)kind] = _clock + Math.Max(kind == Kind.Drop ? 0.35 : 4, gap);
            if (_voices.Count >= VoiceLimit) return;
            var random = _dice;
            // Far things are heard from the dark end; small ones from somewhere around the listener.
            var near = kind is Kind.Groan or Kind.Creak or Kind.Whisper
                ? _spots.Where(s => Vector3.Distance(s, eye) > 160).ToArray() : [.. _spots.Where(s => Vector3.Distance(s, eye) < reach * 0.8f)];
            if (near.Length == 0) near = _spots;
            var at = near[random.Next(near.Length)];
            var pool = _clips!.Result[(int)kind];
            var clip = pool[random.Next(pool.Length)];
            int rate = (int)(Rate * (0.86f + 0.3f * random.NextSingle()));
            var sample = new DigSound.Sample(clip, rate, DigSound.Trace(eye, at));
            if (streams.Play(sample, rate, at, db + level - 5 * random.NextSingle(), reach) is not { } handle) return;
            _voices.Add(new(handle, sample, at, _clock + (double)clip.Length / rate + 0.1));
            if (kind == Kind.Drop) _splashes.Add((_clock, at));
        }

        void Keep(Bed.Kind kind, float level, Vector3 at, float volumeDb, float reach)
        {
            if (!_beds.TryGetValue(kind, out var bed) || !bed.Handle.Alive)
            {
                if (level <= 0) return;
                var fresh = new Bed(kind);
                if (streams.Play(fresh, Rate, at, volumeDb, reach) is not { } handle) return;
                _beds[kind] = bed = (handle, fresh);
            }
            bed.Bed.Level = level * volume;
            streams.Move(bed.Handle, at);
        }
    }

    void Fade(float to)
    {
        foreach (var b in _beds.Values) b.Bed.Level = to;
    }

    public void Stop()
    {
        foreach (var v in _voices) streams.Stop(v.Handle, 0.05f);
        foreach (var b in _beds.Values) streams.Stop(b.Handle, 0.4f);
        _voices.Clear();
        _beds.Clear();
        _splashes.Clear();
        _cave = null;
    }

    /// Fixed places where water falls and stone settles: the same drip is always in the same corner.
    static Vector3[] Spots(Cave cave)
    {
        var r = new Random(cave.Seed + 11);
        var spots = new List<Vector3>();
        for (int i = 0; i < 400 && spots.Count < 26; i++)
        {
            var t = cave.Segments[r.Next(cave.Segments.Length)];
            float a = r.NextSingle() * MathF.Tau;
            var p = Vector2.Lerp(t.A, t.B, r.NextSingle()) + new Vector2(MathF.Cos(a), MathF.Sin(a)) * t.WidthA * 0.8f * r.NextSingle();
            if (cave.Clearance(p.X, p.Y) > 6 && cave.CeilingAt(p.X, p.Y) is not null) spots.Add(new(p.X, cave.FloorAt(p.X, p.Y) + 1.5f, p.Y));
        }
        return [.. spots];
    }

    #region Making the sounds

    static float[] Make(Kind kind, Random r)
    {
        float Rand() => 2 * r.NextSingle() - 1;
        float seconds = kind switch { Kind.Drop => 0.16f, Kind.Pebbles => 1.4f, Kind.Trickle => 2.6f, Kind.Groan => 4.5f, Kind.Creak => 1.7f, Kind.Chirp => 0.9f, _ => 3.2f };
        var dry = new float[(int)(seconds * Rate)];
        switch (kind)
        {
            case Kind.Drop:
            {
                // A drop is a bubble ringing: a short tone that rises as it closes, sometimes two.
                int times = r.Next(3) == 0 ? 2 : 1;
                for (int n = 0; n < times; n++)
                {
                    float start = n * (0.045f + 0.04f * r.NextSingle()), low = 620 + 900 * r.NextSingle(), rise = 1.25f + 0.9f * r.NextSingle(), phase = 0;
                    for (int i = (int)(start * Rate); i < dry.Length; i++)
                    {
                        float t = (float)i / Rate - start;
                        phase += MathF.Tau * low * (1 + (rise - 1) * MathF.Min(1, t * 22)) / Rate;
                        dry[i] += (n == 0 ? 0.8f : 0.45f) * MathF.Sin(phase) * MathF.Exp(-46 * t) * MathF.Min(1, t * 900);
                        if (t < 0.004f) dry[i] += 0.16f * Rand();
                    }
                }
                return Echo(dry, 1.9f, 0.5f, 5200);
            }
            case Kind.Pebbles:
            {
                float at = 0.02f, gap = 0.05f + 0.1f * r.NextSingle(), force = 0.8f;
                for (int n = r.Next(5, 12); n > 0 && at < seconds - 0.1f; n--)
                {
                    float tone = 900 + 2400 * r.NextSingle(), second = tone * (1.6f + 0.5f * r.NextSingle());
                    for (int i = (int)(at * Rate); i < Math.Min(dry.Length, (int)((at + 0.06f) * Rate)); i++)
                    {
                        float t = (float)i / Rate - at;
                        dry[i] += force * MathF.Exp(-120 * t) * (0.5f * Rand() + 0.3f * MathF.Sin(MathF.Tau * tone * t) + 0.2f * MathF.Sin(MathF.Tau * second * t));
                    }
                    at += gap * (0.5f + r.NextSingle());
                    gap *= 1.06f;
                    force *= 0.6f + 0.42f * r.NextSingle();
                }
                return Echo(dry, 1.7f, 0.42f, 4200);
            }
            case Kind.Trickle:
            {
                float low = 0;
                for (int i = 0; i < dry.Length; i++)
                {
                    float t = (float)i / dry.Length, x = Rand();
                    low += (x - low) * 0.35f;
                    float grains = r.NextSingle() < 0.02f ? Rand() * 1.6f : 0;
                    dry[i] = (0.35f * (x - low) + grains) * MathF.Sin(MathF.PI * MathF.Pow(t, 0.4f)) * 0.5f;
                }
                return Echo(dry, 1, 0.22f, 5000);
            }
            case Kind.Groan:
            {
                // The mountain settling, or something else.
                float phase = 0, second = 0, low = 0, tone = 38 + 22 * r.NextSingle();
                for (int i = 0; i < dry.Length; i++)
                {
                    float t = (float)i / dry.Length, pitch = tone * (1 + 0.28f * MathF.Sin(MathF.PI * t) - 0.2f * t);
                    phase += MathF.Tau * pitch / Rate;
                    second += MathF.Tau * pitch * 2.42f / Rate;
                    low += (Rand() - low) * 0.02f;
                    dry[i] = MathF.Pow(MathF.Sin(MathF.PI * t), 1.6f) * (0.5f * MathF.Sin(phase + 0.8f * MathF.Sin(second * 0.5f)) + 0.22f * MathF.Sin(second) + 2.2f * low);
                }
                return Echo(dry, 3.2f, 0.6f, 900);
            }
            case Kind.Creak:
            {
                // Metal under load: it slips and rings at notes that do not belong together.
                float[] notes = [1, 1.47f, 2.09f, 2.76f, 3.93f];
                float tone = 170 + 260 * r.NextSingle(), since = 1;
                for (int i = 0; i < dry.Length; i++)
                {
                    float t = (float)i / dry.Length, slip = 18 + 60 * MathF.Sin(MathF.PI * t);
                    since += 1f / Rate;
                    if (r.NextSingle() < slip / Rate) since = 0;
                    float ring = 0;
                    foreach (float n in notes) ring += MathF.Sin(MathF.Tau * tone * n * (1 + 0.12f * t) * i / Rate) / n;
                    dry[i] = 0.4f * MathF.Sin(MathF.PI * t) * MathF.Exp(-26 * since) * ring;
                }
                return Echo(dry, 2.8f, 0.6f, 2600);
            }
            case Kind.Chirp:
            {
                float tone = 3300 + 1500 * r.NextSingle(), pulse = 26 + 14 * r.NextSingle();
                for (int i = 0; i < dry.Length; i++)
                {
                    float t = (float)i / Rate, on = MathF.Max(0, MathF.Sin(MathF.Tau * pulse * t));
                    dry[i] = 0.4f * on * on * on * MathF.Sin(MathF.Tau * tone * t) * MathF.Sin(MathF.PI * i / dry.Length);
                }
                return Echo(dry, 1, 0.3f, 6000);
            }
            default:
            {
                // Air shaped like speech, with nothing in it to understand.
                float a = 0, b = 0, vowel = 700, target = 700;
                for (int i = 0; i < dry.Length; i++)
                {
                    float t = (float)i / Rate;
                    if (i % (Rate / 6) == 0) target = 420 + 1300 * r.NextSingle();
                    vowel += (target - vowel) * 0.0006f;
                    float f = MathF.Tau * vowel / Rate;
                    float x = Rand() * 0.12f + 1.93f * MathF.Cos(f) * a - 0.94f * b;
                    (b, a) = (a, x);
                    dry[i] = 0.35f * x * MathF.Pow(MathF.Abs(MathF.Sin(MathF.PI * 2.7f * t)), 1.5f) * MathF.Sin(MathF.PI * i / dry.Length);
                }
                return Echo(dry, 2.6f, 0.6f, 2400);
            }
        }
    }

    /// The echo of a stone hall: "seconds" until it dies, "wet" how loud, "bright" what the rock gives back.
    public static float[] Echo(float[] dry, float seconds, float wet, float bright, int rate = Rate)
    {
        var sound = new float[dry.Length + (int)(seconds * 0.9f * rate)];
        dry.CopyTo(sound, 0);
        var tail = new float[sound.Length];
        float damp = 1 - MathF.Exp(-MathF.Tau * bright / rate);
        foreach (float delay in (float[])[0.0437f, 0.0531f, 0.0613f, 0.0719f, 0.0851f, 0.0973f])
        {
            var line = new float[(int)(delay * rate)];
            float back = MathF.Pow(10, -3 * delay / seconds), low = 0;
            for (int i = 0, k = 0; i < sound.Length; i++)
            {
                float leaving = line[k];
                low += (leaving - low) * damp;
                line[k] = (i < dry.Length ? dry[i] : 0) + low * back;
                tail[i] += leaving / 6;
                k = k + 1 == line.Length ? 0 : k + 1;
            }
        }
        foreach (float delay in (float[])[0.0113f, 0.0047f])
        {
            var line = new float[(int)(delay * rate)];
            for (int i = 0, k = 0; i < tail.Length; i++)
            {
                float held = line[k], x = tail[i] - 0.6f * held;
                line[k] = x;
                tail[i] = held + 0.6f * x;
                k = k + 1 == line.Length ? 0 : k + 1;
            }
        }
        float loudest = 0.001f;
        int fade = rate / 5;
        for (int i = 0; i < sound.Length; i++)
        {
            sound[i] = (sound[i] + 2.2f * wet * tail[i]) * Math.Min(1, (sound.Length - i) / (float)fade);
            loudest = MathF.Max(loudest, MathF.Abs(sound[i]));
        }
        if (loudest > 0.95f) for (int i = 0; i < sound.Length; i++) sound[i] *= 0.95f / loudest;
        return sound;
    }

    /// Something that never ends, on the audio thread. Only its level comes from outside.
    internal sealed class Bed(Bed.Kind kind) : ISampleStream
    {
        public enum Kind { Wind, Drone, Surf, Insects, Water }
        public volatile float Level;
        float _level, _a, _b, _c, _phase, _second;
        long _at;
        uint _noise = 2463534242;

        public void Read(Span<float> buffer)
        {
            float target = Level;
            for (int i = 0; i < buffer.Length; i++)
            {
                _level += (target - _level) * 0.00005f;
                float t = (float)(_at++ % (Rate * 3600L)) / Rate;
                _noise ^= _noise << 13; _noise ^= _noise >> 17; _noise ^= _noise << 5;
                float x = _noise / 2147483648f - 1;
                buffer[i] = _level * kind switch
                {
                    Kind.Wind => Wind(x, t),
                    Kind.Drone => Drone(x, t),
                    Kind.Surf => Surf(x, t),
                    Kind.Water => Water(x, t),
                    _ => Insects(t),
                };
            }
        }

        /// Air through a hole: noise around a note that wanders with the gusts.
        float Wind(float x, float t)
        {
            float gust = 0.5f + 0.27f * MathF.Sin(t * 0.37f) + 0.23f * MathF.Sin(t * 0.83f + 1.3f), f = MathF.Tau * (170 + 230 * gust) / Rate;
            float y = 0.02f * x + 1.976f * MathF.Cos(f) * _a - 0.9761f * _b;
            (_b, _a) = (_a, y);
            _c += (x - _c) * 0.05f;
            return gust * gust * (0.62f * y + 0.55f * _c);
        }

        /// Two notes too low and too close to agree, and the breath of a large space.
        float Drone(float x, float t)
        {
            _phase = (_phase + MathF.Tau * 47.3f / Rate) % MathF.Tau;
            _second = (_second + MathF.Tau * 71.9f / Rate) % MathF.Tau;
            _a += (x - _a) * 0.012f;
            _b += (_a - _b) * 0.03f;
            float swell = 0.55f + 0.45f * MathF.Sin(t * 0.113f) * MathF.Sin(t * 0.071f + 2);
            return swell * (0.24f * MathF.Sin(_phase) + 0.15f * MathF.Sin(_second) * (0.5f + 0.5f * MathF.Sin(t * 0.29f))) + 5 * _b * (0.6f + 0.4f * MathF.Sin(t * 0.19f));
        }

        /// The sea heard through rock.
        float Surf(float x, float t)
        {
            float wave = MathF.Pow(0.5f + 0.5f * MathF.Sin(t * 0.72f + 0.9f * MathF.Sin(t * 0.13f)), 2.4f);
            _a += (x - _a) * (0.02f + 0.07f * wave);
            _b += (_a - _b) * 0.12f;
            return (0.18f + wave) * 2.1f * _b;
        }

        /// Water falling in a pool: a hiss over a rumble, neither of them even.
        float Water(float x, float t)
        {
            _a += (x - _a) * 0.35f;
            _b += (_a - _b) * 0.06f;
            _c += (_b - _c) * 0.02f;
            float splash = 0.7f + 0.18f * MathF.Sin(t * 5.3f) * MathF.Sin(t * 3.1f + 1) + 0.12f * MathF.Sin(t * 11.7f + 2 * MathF.Sin(t * 1.9f));
            return splash * (0.22f * (_a - _b) + 1.3f * (_b - _c));
        }

        static float Insects(float t)
        {
            float One(float tone, float pulse, float rest, float shift)
            {
                float on = MathF.Max(0, MathF.Sin(MathF.Tau * pulse * t)), sings = Mood.Step(0.1f, 0.5f, MathF.Sin(t * rest + shift));
                return on * on * sings * MathF.Sin(MathF.Tau * (tone * t % 1));
            }
            return 0.3f * One(4127, 31, 0.41f, 0) + 0.22f * One(3581, 23, 0.29f, 2) + 0.15f * One(5023, 44, 0.53f, 4);
        }
    }

    #endregion
}
