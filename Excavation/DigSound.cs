using System.Numerics;
using Meitou.Data.Audio;
using Meitou.Game.Audio;
using Meitou.Modding;
using Meitou.Simulation;

namespace Excavation;

/// Pickaxe strikes and resident noises, played on this machine from where the camera is. On a client the workers come from the host's snapshot.
sealed class DigSound(ModStreams streams)
{
    internal readonly record struct Worker(string Dig, Vector3 At, bool LastWall = false);
    sealed record Clip(float[] Samples, int Rate);
    sealed record Voice(ModStream Handle, Sample Sample, Vector3 At, double End);

    const float StrikeReach = 900, ResidentReach = 420;
    const int VoiceLimit = 10, GeneratedRate = 24000;
    const float HitPhase = 0.30f; // where in the stonemine animation loop the pick hits the rock
    const float Muffled = 42; // 4 m of rock muffles a sound fully
    const float HandHeight = 12; // sounds start this far above the feet
    readonly List<Voice> _voices = [];
    readonly Dictionary<Clip, Clip> _ringing = new(ReferenceEqualityComparer.Instance);
    Dictionary<CharacterId, (string Dig, float Phase)> _phases = [], _nextPhases = [];
    Task<Clip[]>? _stone;
    Clip? _fallback;
    int _world = -1;
    double _clock, _nextScan, _nextTrace, _nextStrike, _nextResident;

    public void Frame(ModFrame frame, float volume, IReadOnlyDictionary<CharacterId, Worker> workers,
        IReadOnlyDictionary<int, Cave> residents)
    {
        if (_world != frame.WorldNumber)
        {
            Stop();
            _world = frame.WorldNumber;
            return;
        }
        var eye = frame.CameraEye;
        if (frame.Paused || !(volume > 0) || frame.Snapshot.Tick < 0 || !float.IsFinite(streams.HeardDistanceSquared(eye)))
        {
            Stop();
            return;
        }
        if (_stone is null) Hooks.Run("the game's own pickaxe strikes", () => Load(frame)); // without them, those made here

        _clock += frame.Seconds;
        for (int i = _voices.Count - 1; i >= 0; i--)
        {
            var voice = _voices[i];
            if (voice.Handle.Alive && _clock < voice.End) continue;
            streams.Stop(voice.Handle, 0.02f);
            _voices.RemoveAt(i);
        }
        if (_clock >= _nextTrace)
        {
            foreach (var voice in _voices) voice.Sample.Obstruction = Trace(eye, voice.At);
            _nextTrace = _clock + 0.125;
        }
        if (_clock < _nextScan) return;
        _nextScan = _clock + 0.025;

        // Keep animation phase even for a hit we drop. A skipped hit is never replayed later.
        float strikeDistance = StrikeReach * StrikeReach, residentDistance = ResidentReach * ResidentReach;
        Worker? strike = null;
        CharacterSnapshot? resident = null;
        bool canStrike = _voices.Count < VoiceLimit && _clock >= _nextStrike;
        bool canListen = _voices.Count < VoiceLimit - 1 && _clock >= _nextResident && residents.Count > 0;
        if (workers.Count > 0 || canListen)
            foreach (var character in frame.Snapshot.Characters)
            {
                if (workers.TryGetValue(character.Id, out var worker) && SwingPhase(character) is { } phase)
                {
                    if (canStrike && _phases.TryGetValue(character.Id, out var before) && before.Dig == worker.Dig && HitBetween(before.Phase, phase))
                    {
                        float distance = streams.HeardDistanceSquared(worker.At);
                        if (distance < strikeDistance) (strike, strikeDistance) = (worker, distance);
                    }
                    _nextPhases[character.Id] = (worker.Dig, phase);
                }
                if (canListen && !character.Down && character.Body is not { Dead: true }
                    && residents.TryGetValue(character.SquadId, out var cave))
                {
                    var at = character.Position + Vector3.UnitY * HandHeight;
                    float distance = streams.HeardDistanceSquared(at);
                    if (distance < residentDistance && cave.Inside(at) > 0) (resident, residentDistance) = (character, distance);
                }
            }
        (_phases, _nextPhases) = (_nextPhases, _phases);
        _nextPhases.Clear();

        float db = 20 * MathF.Log10(Math.Clamp(volume, 0.0001f, 1));
        if (strike is { } hit)
        {
            var clip = _stone is { IsCompletedSuccessfully: true, Result: { Length: > 0 } stone }
                ? stone[Random.Shared.Next(stone.Length)] : _fallback ??= MakeImpact();
            Play(clip, eye, hit.At, db + (hit.LastWall ? -4 : -12), StrikeReach);
            _nextStrike = _clock + 0.12;
        }
        if (canListen)
        {
            if (resident is not null)
                Play(MakeResident(resident.Animal), eye, resident.Position + Vector3.UnitY * HandHeight, db - 22, ResidentReach);
            _nextResident = _clock + (resident is null ? 0.75 : 5 + Random.Shared.NextDouble() * 4);
        }
    }

    void Load(ModFrame frame)
    {
        if (frame._host.Sound.Audio is not { Player: var player }) return;
        var library = player._library;
        string bank = Path.Combine(player._bankDirectory, "SFX_General_Bank.bnk");
        _stone = Task.Run(() => ReadStone(bank, library));
    }

    static float? SwingPhase(CharacterSnapshot character)
    {
        foreach (var layer in character.Animations)
            if (layer.Name == DigWork.Animation && layer.Length > 0 && layer.Weight > 0.2f)
                return layer.Time / layer.Length;
        return null;
    }

    static bool HitBetween(float before, float now)
    {
        if (now >= before) return MathF.Floor(now - HitPhase) > MathF.Floor(before - HitPhase);
        // A held clip can wrap; a small reversal (e.g. an animation correction) is not another hit.
        return before <= 1 && now >= HitPhase && before - now > 0.5f;
    }

    void Play(Clip clip, Vector3 eye, Vector3 at, float volumeDb, float reach)
    {
        var random = Random.Shared;
        int rate = (int)(clip.Rate * (0.92f + 0.16f * random.NextSingle()));
        // Under the rock everything rings; the echo of each sound is made once.
        if (CaveView.Around(at) is not null)
        {
            if (!_ringing.TryGetValue(clip, out var heard))
            {
                heard = new(CaveSound.Echo(clip.Samples, 1.8f, 0.4f, 3600, clip.Rate), clip.Rate);
                if (_ringing.Count < 40 && reach == StrikeReach) _ringing[clip] = heard; // the residents' voices are new every time
            }
            clip = heard;
        }
        var sample = new Sample(clip.Samples, rate, Trace(eye, at));
        if (streams.Play(sample, rate, at, volumeDb - random.NextSingle() * 3, reach) is { } handle)
            _voices.Add(new(handle, sample, at, _clock + (double)clip.Samples.Length / rate + 0.06));
    }

    public void Stop()
    {
        foreach (var voice in _voices) streams.Stop(voice.Handle, 0.02f);
        _voices.Clear();
        _phases.Clear();
        _nextPhases.Clear();
        _nextScan = _nextTrace = _nextStrike = _nextResident = 0;
    }

    internal static float Trace(Vector3 ear, Vector3 at) => Obstruction(ear, at, static p => CaveView.Rock(p, 2));

    /// A few meters of solid rock is enough to reach maximum muffling; open cavities and open sky transmit sound.
    static float Obstruction(Vector3 ear, Vector3 at, Func<Vector3, bool> rock)
    {
        float distance = Vector3.Distance(ear, at);
        int points = Math.Clamp((int)MathF.Ceiling(distance / 12), 1, 80);
        float thickness = 0, step = distance / points;
        for (int i = 0; i < points && thickness < Muffled; i++)
            if (rock(Vector3.Lerp(ear, at, (i + 0.5f) / points))) thickness += step;
        return Math.Clamp(thickness / Muffled, 0, 1);
    }

    /// Audio-thread state. Only the obstruction target is written by the host after playback starts.
    internal sealed class Sample(float[] pcm, int rate, float obstruction) : ISampleStream
    {
        public volatile float Obstruction = obstruction;
        float _mix = obstruction, _low, _lower;
        int _at;
        readonly float _filter = 1 - MathF.Exp(-MathF.Tau * 850 / rate);
        readonly float _slew = 1 - MathF.Exp(-1f / (0.065f * rate));

        public void Read(Span<float> buffer)
        {
            float target = Obstruction;
            int n = Math.Min(buffer.Length, pcm.Length - _at);
            for (int i = 0; i < n; i++)
            {
                float x = pcm[_at++];
                _low += (x - _low) * _filter;
                _lower += (_low - _lower) * _filter;
                _mix += (target - _mix) * _slew;
                buffer[i] = (x + (_lower - x) * _mix) * (1 - 0.68f * _mix);
            }
            buffer[n..].Clear();
        }
    }

    /// Read only the stone branch of the original Impact event, using the game's Wwise decoder.
    static Clip[] ReadStone(string path, WwiseCodebookLibrary library)
    {
        try
        {
            var bank = WwiseBank.ReadFile(path);
            if (bank.Find<WwiseEvent>(WwiseHash.Id("Impact")) is not { } impact) return [];
            var seen = new HashSet<uint>();
            return [.. impact.Actions.Select(id => bank.Find<WwiseAction>(id)).OfType<WwiseAction>()
                .Where(a => a.Kind == WwiseActionKind.Play).SelectMany(a => Media(a.Target)).Distinct()
                .Select(id => Decode(bank, id, library)).OfType<Clip>()];

            IEnumerable<uint> Media(uint id)
            {
                if (!seen.Add(id)) return [];
                return bank.Find(id) switch
                {
                    WwiseSwitchContainer sw when sw.GroupId == WwiseHash.Id("Impacts") =>
                        (sw.Switches.FirstOrDefault(s => s.SwitchId == WwiseHash.Id("Stone")).Nodes ?? []).SelectMany(Media),
                    WwiseRandomSequence seq => seq.Children.SelectMany(Media),
                    WwiseSound sound => [sound.Source.SourceId],
                    _ => []
                };
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException
            or InvalidOperationException or IndexOutOfRangeException)
        {
            return [];
        }
    }

    static Clip? Decode(WwiseBank bank, uint id, WwiseCodebookLibrary library)
    {
        if (bank.FindMedia(id) is not { } media) return null;
        var bytes = bank.MediaBytes(media);
        if (WwisePcm.TryRead(bytes) is { } pcm) return Mono(pcm.Samples, pcm.Channels, pcm.SampleRate);
        var wem = WwiseVorbis.Read(bytes);
        return Mono(wem.Decode(library), wem.Channels, wem.SampleRate);
    }

    static Clip? Mono(ReadOnlySpan<float> samples, int channels, int rate)
    {
        var mono = new float[samples.Length / channels];
        if (mono.Length == 0) return null;
        for (int i = 0; i < mono.Length; i++)
            for (int ch = 0; ch < channels; ch++) mono[i] += samples[i * channels + ch] / channels;
        return new(mono, rate);
    }

    static Clip MakeImpact()
    {
        var pcm = new float[GeneratedRate / 4];
        for (int i = 0; i < pcm.Length; i++)
        {
            float t = (float)i / GeneratedRate;
            float grain = (2 * Random.Shared.NextSingle() - 1) * MathF.Exp(-65 * t);
            float ring = (MathF.Sin(MathF.Tau * 1050 * t) + 0.45f * MathF.Sin(MathF.Tau * 2150 * t)) * MathF.Exp(-34 * t);
            float thud = MathF.Sin(MathF.Tau * 180 * t) * MathF.Exp(-38 * t);
            pcm[i] = MathF.Min(1, t * 1500) * (0.42f * grain + 0.24f * ring + 0.27f * thud);
        }
        return new(pcm, GeneratedRate);
    }

    static Clip MakeResident(bool animal)
    {
        // Soft, wordless syllables or a low, rough call. No recordings are shipped with the mod.
        var random = Random.Shared;
        int syllables = animal ? 2 : random.Next(2, 5);
        var pcm = new float[GeneratedRate * syllables / 5];
        float tone = (animal ? 58 : 114) * (0.8f + 0.45f * random.NextSingle()), phase = 0;
        float resonance = 2;
        for (int i = 0; i < pcm.Length; i++)
        {
            float t = (float)i / GeneratedRate;
            float syllable = t * 5;
            float mouth = MathF.Sin(MathF.PI * (syllable - MathF.Floor(syllable)));
            if (i % (GeneratedRate / 5) == 0) resonance = random.Next(2, 6);
            float pitch = tone * (1 + 0.13f * MathF.Sin(11 * t) - 0.19f * i / pcm.Length);
            phase += MathF.Tau * pitch / GeneratedRate;
            float breath = 2 * random.NextSingle() - 1;
            float voice = 0.38f * MathF.Sin(phase) + 0.23f * MathF.Sin(resonance * phase) + 0.15f * MathF.Sin((resonance + 3) * phase);
            pcm[i] = mouth * mouth * (voice * (animal ? 0.75f + 0.25f * MathF.Sin(91 * t) : 1) + breath * (animal ? 0.19f : 0.08f));
        }
        return new(pcm, GeneratedRate);
    }
}
