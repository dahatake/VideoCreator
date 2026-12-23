using System.Buffers;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;

namespace VideoCreator.Audio;

/// <summary>A stretch where one channel carries no sound at all (its microphone off or unplugged) while the other one does.</summary>
public sealed record DeadChannelStretch(int Channel, double T0, double T1);

/// <summary>
/// How the two channels of a two-microphone recording (one speaker per channel) compare. When one microphone was badly set (off, gain far too low,
/// farther from its speaker) one voice is much quieter than the other: <see cref="GainDb"/> raises the quiet channel to the loud one's speech level.
/// </summary>
public sealed record ChannelBalanceReport
{
    public int Version { get; init; } = ChannelBalance.Version;
    /// <summary>The channel with the louder speech (0 = left).</summary>
    public int Loud { get; init; }
    /// <summary>Speech level of each channel (dBFS, 95th percentile of 100 ms band-passed levels while anyone talks).</summary>
    public List<double> SpeechDb { get; init; } = [];
    /// <summary>Background level of each channel (dBFS, 10th percentile).</summary>
    public List<double> NoiseDb { get; init; } = [];
    /// <summary>Gain for the quiet channel (dB, 0 = none).</summary>
    public double GainDb { get; init; }
    /// <summary>The quiet channel holds no usable voice (only noise or silence): the loud channel is used on both sides instead.</summary>
    public bool CopyLoud { get; init; }
    /// <summary>Stretches of a channel without any sound: the other channel's sound is used there.</summary>
    public List<DeadChannelStretch> Dead { get; init; } = [];

    [JsonIgnore] public int Quiet => 1 - Loud;
    [JsonIgnore] public bool NeedsCorrection => CopyLoud || GainDb >= ChannelBalance.MinDifferenceDb || Dead.Count > 0;
}

public sealed record ChannelBalanceOutcome(double LimitDb, double LimitedShare, double DuckedShare);

/// <summary>
/// Matches the two channels of a recording made with one microphone per speaker (<see cref="ChannelBalanceReport"/>):
/// the quiet channel is raised by one fixed gain (a rolling gain would pump and would follow who talks more, not the microphone),
/// a channel without any sound is replaced by the other one, and — because the raised channel also carries the other speaker from afar
/// (with a delay, heard as an echo) — the channel that is not the dominant one at each moment is lowered a little (gain-sharing automix:
/// the dominant channel is never touched). The rare peaks the gain pushes above −1 dBFS are limited where they occur.
/// </summary>
public static class ChannelBalance
{
    /// <summary>Bumped when the correction changes: working copies of older versions are made again.</summary>
    public const int Version = 1;
    /// <summary>Smaller differences are a normal pair of microphones (one voice is a bit softer) and are left alone.</summary>
    public const double MinDifferenceDb = 6;
    public const double MaxGainDb = 30;
    /// <summary>Speech must stand this far above a channel's own background to count as a usable voice.</summary>
    public const double MinSpeechToNoiseDb = 10;
    public const double DeadDb = -90;
    public const double MinDeadSeconds = 2;
    public const double PeakCeilingDb = -1;
    public const double MaxDuckDb = 10;
    /// <summary>Within this distance of the dominant channel a channel is not lowered (both talk, or both are background).</summary>
    public const double DuckKneeDb = 2;
    /// <summary>Beyond the knee a channel is lowered twice as much as it lies below the dominant one: bleed 4 dB below ends up 8 dB below.</summary>
    public const double DuckSlope = 2;
    /// <summary>How long a pause in which nobody talks keeps the lowering as it was (between words and breaths).</summary>
    public const double CarrySeconds = 1;

    internal const double FrameSeconds = 0.1;

    public static string Describe(ChannelBalanceReport b, int channels) =>
        b.CopyLoud ? $"copy {AudioRepair.ChannelName(b.Loud, channels)}" : $"{(b.Quiet == 0 ? "L" : "R")} {b.GainDb:+0.0} dB, dead {b.Dead.Count}";

    /// <summary>
    /// Writes the corrected two-channel 32-bit float file <paramref name="output"/> from <paramref name="input"/> (same format, 48 kHz).
    /// Two passes over the file: the levels and peaks after gain and copy, then the result with the bleed lowered and the rare peaks above −1 dBFS limited.
    /// </summary>
    public static ChannelBalanceOutcome Apply(string input, string output, ChannelBalanceReport b, int sampleRate = AudioHealth.SampleRate)
    {
        var p = new Processor(b, sampleRate);
        int block = sampleRate / 100;                         // 10 ms: the envelope that decides which channel dominates
        var env = new List<float>[] { [], [] };
        var peaks = new List<float>[] { [], [] };
        var bp = new[] { new BandPass(sampleRate), new BandPass(sampleRate) };
        double e0 = 0, e1 = 0, p0 = 0, p1 = 0; int inBlock = 0;
        void Close(int n)
        {
            env[0].Add((float)Db(Math.Sqrt(e0 / n))); env[1].Add((float)Db(Math.Sqrt(e1 / n)));
            peaks[0].Add((float)Db(p0)); peaks[1].Add((float)Db(p1));
            e0 = e1 = p0 = p1 = 0; inBlock = 0;
        }
        Stream(input, null, (buf, start) =>
        {
            for (int i = 0; i < buf.Length / 2; i++)
            {
                var (l, r) = p.Process(start + i, buf[2 * i], buf[2 * i + 1]);
                p0 = Math.Max(p0, Math.Abs(l)); p1 = Math.Max(p1, Math.Abs(r));
                double fl = bp[0].Next(l), fr = bp[1].Next(r);
                e0 += fl * fl; e1 += fr * fr;
                if (++inBlock == block) Close(block);
            }
        });
        if (inBlock > 0) Close(inBlock);

        var duck = b.CopyLoud ? null : Ducking(env, b, out _);
        var limit = new[] { Limiter(peaks[0]), Limiter(peaks[1]) };
        int blocks = limit[0].Length;
        double ducked = duck == null || blocks == 0 ? 0 : Enumerable.Range(0, blocks).Count(k => duck[0][k] < -1 || duck[1][k] < -1) / (double)blocks;
        double limited = blocks == 0 ? 0 : Enumerable.Range(0, blocks).Count(k => limit[0][k] < -0.1 || limit[1][k] < -0.1) / (double)blocks;
        double deepest = blocks == 0 ? 0 : Math.Min(limit[0].Min(), limit[1].Min());
        var tmp = output + ".tmp";
        try
        {
            Stream(input, tmp, (buf, start) =>
            {
                for (int i = 0; i < buf.Length / 2; i++)
                {
                    long n = start + i;
                    var (l, r) = p.Process(n, buf[2 * i], buf[2 * i + 1]);
                    buf[2 * i] = l * Gain(duck?[0], limit[0], n, block);
                    buf[2 * i + 1] = r * Gain(duck?[1], limit[1], n, block);
                }
            });
            File.Move(tmp, output, true);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
        return new ChannelBalanceOutcome(Math.Round(deepest, 2), Math.Round(limited, 4), Math.Round(ducked, 3));
    }

    /// <summary>
    /// Gain per 10 ms block (dB, ≤ 0) that keeps a channel's peaks at or below <see cref="PeakCeilingDb"/>: only the few blocks around a peak
    /// (a laugh, a knock on the raised microphone) are lowered, sloping in ahead of the peak and back out after it, instead of lowering the whole recording.
    /// Each block's gain is at most the one its own and its neighbours' peaks need, so the gain interpolated between block centres never lets a peak through.
    /// </summary>
    internal static float[] Limiter(List<float> peakDb)
    {
        int n = peakDb.Count;
        var need = new float[n];
        for (int k = 0; k < n; k++) need[k] = (float)Math.Min(0, PeakCeilingDb - peakDb[k]);
        var g = new float[n];
        for (int k = 0; k < n; k++) g[k] = Math.Min(need[k], Math.Min(k > 0 ? need[k - 1] : 0, k + 1 < n ? need[k + 1] : 0));
        const float attack = 1.5f, release = 0.3f;              // dB per 10 ms: in over a few tens of ms ahead of the peak, out over a few hundred ms
        for (int k = n - 2; k >= 0; k--) g[k] = Math.Min(g[k], g[k + 1] + attack);
        for (int k = 1; k < n; k++) g[k] = Math.Min(g[k], g[k - 1] + release);
        return g;
    }

    /// <summary>Gain per 10 ms block (dB, ≤ 0) of each channel: the one below the dominant channel is lowered by twice its distance beyond the knee, up to <see cref="MaxDuckDb"/>.
    /// The gain returns to 0 dB fast and ahead of time (a word's onset is never lowered), and goes down slowly (no pumping between words).</summary>
    internal static float[][] Ducking(List<float>[] env, ChannelBalanceReport b, out int blocks)
    {
        blocks = Math.Min(env[0].Count, env[1].Count);
        // the background after the static gain: below it nobody talks and nothing is lowered
        double[] floor = [b.NoiseDb.ElementAtOrDefault(0), b.NoiseDb.ElementAtOrDefault(1)];
        floor[b.Quiet] += b.GainDb;
        var result = new float[2][];
        for (int c = 0; c < 2; c++)
        {
            var target = new float[blocks];
            float last = 0; int quiet = 0;
            for (int k = 0; k < blocks; k++)
            {
                double me = Smooth(env[c], k), other = Smooth(env[1 - c], k);
                double rel = me - Math.Max(me, other);
                if (other - floor[1 - c] >= MinSpeechToNoiseDb) { last = (float)Math.Clamp(DuckSlope * (rel + DuckKneeDb), -MaxDuckDb, 0); quiet = 0; }
                else if (++quiet > CarrySeconds * 100) last = 0;   // a pause between words keeps the state; a long silence releases it
                target[k] = last;
            }
            const int hold = 7;                                    // ±70 ms: the median of 150 ms keeps a change of speaker sharp and ignores single blocks
            const float rise = 2.5f, fall = 0.6f;                  // dB per 10 ms: back up within 40 ms, down over about 170 ms
            var held = new float[blocks];
            var window = new float[2 * hold + 1];
            for (int k = 0; k < blocks; k++)
            {
                int n = 0;
                for (int j = Math.Max(0, k - hold); j <= Math.Min(blocks - 1, k + hold); j++) window[n++] = target[j];
                Array.Sort(window, 0, n);
                held[k] = window[n / 2];
            }
            for (int k = blocks - 2; k >= 0; k--) held[k] = Math.Max(held[k], held[k + 1] - rise);
            for (int k = 1; k < blocks; k++) held[k] = Math.Max(held[k], held[k - 1] - fall);
            result[c] = held;
        }
        return result;
    }

    static double Smooth(List<float> env, int k) =>
        Db(Math.Sqrt((Pow(env, k - 1) + Pow(env, k) + Pow(env, k + 1)) / 3));
    static double Pow(List<float> env, int k) => k < 0 || k >= env.Count ? 0 : Math.Pow(10, env[k] / 10.0);

    static float Gain(float[]? duckDb, float[] limitDb, long n, int block)
    {
        if (limitDb.Length == 0) return 1;
        double pos = (n + 0.5) / block - 0.5;
        int k = (int)Math.Floor(pos);
        double f = pos - k;
        int k0 = Math.Clamp(k, 0, limitDb.Length - 1), k1 = Math.Clamp(k + 1, 0, limitDb.Length - 1);
        float a = limitDb[k0] + (duckDb?[k0] ?? 0), c = limitDb[k1] + (duckDb?[k1] ?? 0);
        return (float)Math.Pow(10, (a + (c - a) * f) / 20);
    }

    static void Stream(string input, string? output, Action<float[], long> each)
    {
        const int frames = 48000;
        var bytes = ArrayPool<byte>.Shared.Rent(frames * 8);
        try
        {
            using var src = new FileStream(input, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
            using var dst = output == null ? null : new FileStream(output, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
            long start = 0; int have = 0;
            while (true)
            {
                int got = src.Read(bytes, have, frames * 8 - have);
                have += got;
                int whole = have / 8 * 8;
                if (whole == 0) { if (got == 0) break; continue; }
                var buf = new float[whole / 4];
                MemoryMarshal.Cast<byte, float>(bytes.AsSpan(0, whole)).CopyTo(buf);
                each(buf, start);
                dst?.Write(MemoryMarshal.AsBytes(buf.AsSpan()));
                start += whole / 8;
                Buffer.BlockCopy(bytes, whole, bytes, 0, have - whole);
                have -= whole;
                if (got == 0) break;
            }
        }
        finally { ArrayPool<byte>.Shared.Return(bytes); }
    }

    internal static double Db(double v) => 20 * Math.Log10(Math.Max(v, 1e-9));

    /// <summary>The static part of the correction, sample by sample: the quiet channel's gain, the copy of the loud channel, and the dead stretches filled from the other channel.</summary>
    sealed class Processor(ChannelBalanceReport b, int sampleRate)
    {
        readonly float _gain = (float)Math.Pow(10, b.GainDb / 20);
        readonly (int Channel, long S0, long S1)[] _dead = b.Dead.Select(d => (d.Channel, (long)(d.T0 * sampleRate), (long)(d.T1 * sampleRate))).ToArray();
        readonly long _fade = sampleRate / 20;                       // 50 ms, inside the dead stretch (it is silent there anyway)
        int _next;

        public (float L, float R) Process(long n, float l, float r)
        {
            if (b.CopyLoud) { var x = b.Loud == 0 ? l : r; return (x, x); }
            if (b.Quiet == 0) l *= _gain; else r *= _gain;
            if (_dead.Length == 0) return (l, r);
            if (_next > 0 && n < _dead[_next - 1].S1) _next = 0;          // a new pass started from the beginning
            while (_next < _dead.Length && _dead[_next].S1 <= n) _next++;
            for (int i = _next; i < _dead.Length && _dead[i].S0 <= n; i++)
            {
                var d = _dead[i];
                if (n >= d.S1) continue;
                float w = (float)Math.Clamp(Math.Min(n - d.S0, d.S1 - n) / (double)_fade, 0, 1);
                if (d.Channel == 0) l = l * (1 - w) + r * w; else r = r * (1 - w) + l * w;
            }
            return (l, r);
        }
    }
}

/// <summary>Speech band (100 Hz–4 kHz, two second-order sections) so rumble and hiss do not count as voice.</summary>
sealed class BandPass(int sampleRate)
{
    readonly Biquad _hp = Biquad.HighPass(100, sampleRate), _lp = Biquad.LowPass(4000, sampleRate);
    public double Next(double x) => _lp.Next(_hp.Next(x));

    sealed class Biquad(double b0, double b1, double b2, double a1, double a2)
    {
        double _z1, _z2;
        public double Next(double x)
        {
            double y = b0 * x + _z1;
            _z1 = b1 * x - a1 * y + _z2;
            _z2 = b2 * x - a2 * y;
            return y;
        }
        public static Biquad HighPass(double f, int sr) => Make(f, sr, true);
        public static Biquad LowPass(double f, int sr) => Make(f, sr, false);
        static Biquad Make(double f, int sr, bool high)
        {
            double w = 2 * Math.PI * f / sr, cos = Math.Cos(w), alpha = Math.Sin(w) / (2 * Math.Sqrt(0.5)), a0 = 1 + alpha;
            double b0 = high ? (1 + cos) / 2 : (1 - cos) / 2, b1 = high ? -(1 + cos) : 1 - cos;
            return new Biquad(b0 / a0, b1 / a0, b0 / a0, -2 * cos / a0, (1 - alpha) / a0);
        }
    }
}

/// <summary>Streaming measurement of the two channels (fed by <see cref="AudioHealthAnalyzer"/> in its single decode): per 100 ms the speech-band level and the raw peak.</summary>
public sealed class ChannelBalanceAnalyzer(int sampleRate)
{
    readonly int _frame = (int)(sampleRate * ChannelBalance.FrameSeconds);
    readonly BandPass[] _bp = [new(sampleRate), new(sampleRate)];
    readonly List<float>[] _level = [[], []], _peak = [[], []];
    readonly double[] _energy = new double[2];
    readonly float[] _max = new float[2];
    int _in;

    public void Feed(ReadOnlySpan<float> interleaved)
    {
        int frames = interleaved.Length / 2;
        for (int i = 0; i < frames; i++)
        {
            for (int c = 0; c < 2; c++)
            {
                float x = interleaved[2 * i + c];
                double y = _bp[c].Next(x);
                _energy[c] += y * y;
                float ax = Math.Abs(x);
                if (ax > _max[c]) _max[c] = ax;
            }
            if (++_in == _frame) Close();
        }
    }

    void Close()
    {
        for (int c = 0; c < 2; c++)
        {
            _level[c].Add((float)ChannelBalance.Db(Math.Sqrt(_energy[c] / _frame)));
            _peak[c].Add((float)ChannelBalance.Db(_max[c]));
            _energy[c] = 0; _max[c] = 0;
        }
        _in = 0;
    }

    public ChannelBalanceReport Finish() => ChannelBalanceAnalysis.Judge(_level, _peak, ChannelBalance.FrameSeconds);
}

static class ChannelBalanceAnalysis
{
    public static ChannelBalanceReport Judge(List<float>[] level, List<float>[] peak, double frameSeconds)
    {
        int n = Math.Min(level[0].Count, level[1].Count);
        var dead = new List<DeadChannelStretch>();
        var deadFrame = new bool[2][];
        int minDead = (int)Math.Ceiling(ChannelBalance.MinDeadSeconds / frameSeconds);
        for (int c = 0; c < 2; c++)
        {
            deadFrame[c] = new bool[n];
            int run = 0;
            for (int k = 0; k <= n; k++)
            {
                bool d = k < n && peak[c][k] <= ChannelBalance.DeadDb && peak[1 - c][k] > ChannelBalance.DeadDb + 20;
                if (d) { run++; continue; }
                if (run >= minDead)
                {
                    for (int j = k - run; j < k; j++) deadFrame[c][j] = true;
                    dead.Add(new DeadChannelStretch(c, Math.Round((k - run) * frameSeconds, 2), Math.Round(k * frameSeconds, 2)));
                }
                run = 0;
            }
        }
        var live = Enumerable.Range(0, n).Where(k => !deadFrame[0][k] && !deadFrame[1][k]).ToList();
        if (live.Count < 20) return new ChannelBalanceReport { Dead = dead.OrderBy(d => d.T0).ToList() };
        double[] noise = [Percentile(live.Select(k => (double)level[0][k]), 10), Percentile(live.Select(k => (double)level[1][k]), 10)];
        // frames where somebody talks: either channel clearly above its own background
        var active = live.Where(k => level[0][k] - noise[0] >= ChannelBalance.MinSpeechToNoiseDb || level[1][k] - noise[1] >= ChannelBalance.MinSpeechToNoiseDb).ToList();
        if (active.Count < 20) active = live;
        double[] speech = [Percentile(active.Select(k => (double)level[0][k]), 95), Percentile(active.Select(k => (double)level[1][k]), 95)];
        int loud = speech[1] > speech[0] ? 1 : 0, quiet = 1 - loud;
        double diff = speech[loud] - speech[quiet];
        bool loudUsable = speech[loud] - noise[loud] >= ChannelBalance.MinSpeechToNoiseDb;
        bool copy = loudUsable && diff >= ChannelBalance.MinDifferenceDb && (speech[quiet] - noise[quiet] < ChannelBalance.MinSpeechToNoiseDb || speech[quiet] <= ChannelBalance.DeadDb);
        double gain = !loudUsable || copy || diff < ChannelBalance.MinDifferenceDb ? 0 : Math.Min(diff, ChannelBalance.MaxGainDb);
        return new ChannelBalanceReport
        {
            Loud = loud, SpeechDb = [.. speech.Select(v => Math.Round(v, 1))], NoiseDb = [.. noise.Select(v => Math.Round(v, 1))],
            GainDb = Math.Round(gain, 1), CopyLoud = copy, Dead = copy ? [] : dead.OrderBy(d => d.T0).ToList(),
        };
    }

    static double Percentile(IEnumerable<double> values, double p)
    {
        var a = values.Order().ToArray();
        if (a.Length == 0) return -180;
        double pos = p / 100 * (a.Length - 1);
        int i = (int)Math.Floor(pos);
        return i + 1 < a.Length ? a[i] + (a[i + 1] - a[i]) * (pos - i) : a[i];
    }
}
