using System.Runtime.InteropServices;
using VideoCreator.Media;
using VideoCreator.Models;

namespace VideoCreator.Audio;

public enum AudioDamageKind { Periodic, Clipping }

/// <summary>
/// A stretch of one channel whose samples are damaged. <see cref="AudioDamageKind.Periodic"/>: some sample positions of every <see cref="Period"/>
/// samples are wrong (a wireless microphone's sub-band codec that lost its state after a dropout: mirror images of the voice around multiples of
/// fs/period). <see cref="AudioDamageKind.Clipping"/>: runs of samples stuck at full scale.
/// </summary>
public sealed record AudioDamageSegment
{
    /// <summary>0-based channel of the decoded audio (0 = left).</summary>
    public int Channel { get; init; }
    public AudioDamageKind Kind { get; init; }
    public double T0 { get; init; }
    public double T1 { get; init; }
    public int Period { get; init; }
    /// <summary>Periodic: strongest / median residual of the sample positions (1.0 = none; healthy speech stays below 1.2).</summary>
    public double Contrast { get; init; }
    /// <summary>Periodic: residual of each sample position (n mod <see cref="Period"/>, n counted from the first decoded sample) relative to the median.</summary>
    public double[] Profile { get; init; } = [];
}

/// <summary>Digital silence (exact zeros) of at least 10 ms: a dropped packet or frame.</summary>
public sealed record AudioDropout
{
    public int Channel { get; init; }
    public double T0 { get; init; }
    public double DurationMs { get; init; }
    /// <summary>Speech (above −45 dBFS) right before or after: the gap is audible. Gaps inside silence are harmless.</summary>
    public bool SpeechContext { get; init; }
    /// <summary>The other channel kept sound during the gap (its recording of the same room can stand in).</summary>
    public bool OtherChannelAlive { get; init; }
}

public sealed record AudioHealthReport
{
    public int Version { get; init; } = AudioHealth.Version;
    public double Duration { get; init; }
    public int SampleRate { get; init; }
    public int Channels { get; init; }
    public List<AudioDamageSegment> Segments { get; init; } = [];
    public List<AudioDropout> Dropouts { get; init; } = [];
    /// <summary>Decoded loudness of the active parts of each channel (dBFS RMS) and the highest sample (dBFS).</summary>
    public List<double> ActiveRmsDb { get; init; } = [];
    public List<double> PeakDb { get; init; } = [];
    /// <summary>Two channels: how their speech levels compare (null for mono).</summary>
    public ChannelBalanceReport? Balance { get; init; }

    [System.Text.Json.Serialization.JsonIgnore] public bool Damaged => Segments.Count > 0;
    [System.Text.Json.Serialization.JsonIgnore] public int SpeechDropouts => Dropouts.Count(d => d.SpeechContext);
    /// <summary>Repair is worth running: damaged samples, or several audible gaps.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool NeedsRepair => Damaged || SpeechDropouts >= AudioHealth.MinAudibleDropouts;
    /// <summary>One channel is much quieter than the other, or silent for a while: the channels are matched (<see cref="ChannelBalance"/>).</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool NeedsBalance => Balance is { NeedsCorrection: true };
    [System.Text.Json.Serialization.JsonIgnore] public IEnumerable<int> DamagedChannels => Segments.Select(s => s.Channel).Distinct().Order();
}

public static class AudioHealth
{
    /// <summary>Bumped when the detector changes: reports of older versions are made again. 2: the channel balance.</summary>
    public const int Version = 2;
    public const int SampleRate = 48000;
    /// <summary>Sample-position period of the codec damage seen with the Shure MoveMic / MOTIV Video capture (1500 Hz at 48 kHz).</summary>
    public const int Period = 32;
    public const int MinAudibleDropouts = 3;

    public static string CacheFile(string baseCacheDir) => Path.Combine(baseCacheDir, $"audio-health.v{Version}.json");

    /// <summary>The decoded audio the detector (and the repair worker) look at: first audio stream, at most two channels, 48 kHz, 32-bit float.</summary>
    public static List<string> DecodeArgs(string file, int channels) =>
        ["-hide_banner", "-loglevel", "error", "-nostdin", "-i", file, "-map", "0:a:0", "-vn", "-ac", channels.ToString(), "-ar", SampleRate.ToString()];

    public static int ChannelsOf(MediaInfo m) => Math.Clamp(m.AudioChannels, 0, 2);

    /// <summary>Decodes the file's sound once (nothing is written to disk) and judges it. The report is cached next to the file's other analysis.</summary>
    public static async Task<AudioHealthReport> ScanAsync(FFmpeg ff, string file, MediaInfo media, string cacheFile, CancellationToken ct,
        IProgress<double>? progress = null, bool refresh = false)
    {
        if (!refresh && File.Exists(cacheFile))
            try { if (Json.Deserialize<AudioHealthReport>(File.ReadAllText(cacheFile)) is { Version: Version } cached) return cached; } catch (System.Text.Json.JsonException) { }
        int channels = ChannelsOf(media);
        if (channels == 0) return new AudioHealthReport { Duration = media.Duration, SampleRate = SampleRate };
        var analyzer = new AudioHealthAnalyzer(channels, SampleRate);
        long expected = (long)(media.Duration * SampleRate) * channels * sizeof(float);
        using (var sink = new AnalyzerStream(analyzer, channels, progress, expected))
        {
            var r = await ff.RunFfmpegAsync([.. DecodeArgs(file, channels), "-f", "f32le", "-c:a", "pcm_f32le", "pipe:1"], ct, stdout: sink);
            if (r.ExitCode != 0) throw new FFmpegException($"ffmpeg failed ({r.ExitCode}): {FFmpeg.Tail(r.StdErr)}");
        }
        var report = analyzer.Finish();
        Directory.CreateDirectory(Path.GetDirectoryName(cacheFile)!);
        var tmp = cacheFile + ".tmp";
        await File.WriteAllTextAsync(tmp, Json.Serialize(report), ct);
        File.Move(tmp, cacheFile, true);
        progress?.Report(1);
        return report;
    }

    public static AudioHealthReport Analyze(ReadOnlySpan<float> interleaved, int channels, int sampleRate = SampleRate)
    {
        var a = new AudioHealthAnalyzer(channels, sampleRate);
        a.Feed(interleaved);
        return a.Finish();
    }

    /// <summary>Receives ffmpeg's raw float output; bytes of a frame split across writes are carried over.</summary>
    sealed class AnalyzerStream(AudioHealthAnalyzer analyzer, int channels, IProgress<double>? progress, long expectedBytes) : Stream
    {
        readonly byte[] _carry = new byte[sizeof(float) * 2];
        int _carried;
        long _bytes;
        double _lastReported;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> data)
        {
            int frameBytes = sizeof(float) * channels;
            _bytes += data.Length;
            if (_carried > 0)
            {
                int need = frameBytes - _carried, take = Math.Min(need, data.Length);
                data[..take].CopyTo(_carry.AsSpan(_carried));
                _carried += take; data = data[take..];
                if (_carried < frameBytes) return;
                analyzer.Feed(MemoryMarshal.Cast<byte, float>(_carry.AsSpan(0, frameBytes)));
                _carried = 0;
            }
            int whole = data.Length / frameBytes * frameBytes;
            if (whole > 0) analyzer.Feed(MemoryMarshal.Cast<byte, float>(data[..whole]));
            if (whole < data.Length) { data[whole..].CopyTo(_carry); _carried = data.Length - whole; }
            if (progress != null && expectedBytes > 0 && (double)_bytes / expectedBytes - _lastReported >= 0.01)
            {
                _lastReported = Math.Min(0.99, (double)_bytes / expectedBytes);
                progress.Report(_lastReported);
            }
        }
    }
}

/// <summary>
/// Streaming judge of decoded audio: <b>periodic damage</b> by the per-sample-position size of the second difference (healthy speech has none; the
/// damaged codec output has some positions of every 32 samples far above the rest, in every sound level), <b>clipping</b> by runs at full scale, and
/// <b>dropouts</b> by runs of exact zeros. Memory stays small: per second only 32 sums are kept.
/// </summary>
public sealed class AudioHealthAnalyzer
{
    const int P = AudioHealth.Period;
    const int BlockSamples = 480;                      // 10 ms at 48 kHz: loudness around dropouts
    const int DropoutMinSamples = BlockSamples;
    const double WindowSeconds = 10;
    const double SuspectContrast = 1.5;                // damaged windows measured 3.1–4.8; healthy ones 1.01–1.15
    const double SameSegmentCorrelation = 0.85;
    const double MinSegmentSeconds = 15;
    const double ActiveRmsDb = -60;
    const double SpeechDb = -45;
    const int ClipRunSamples = 3, ClipRunsPerWindow = 10;

    sealed class Chan
    {
        public float Prev1, Prev2;
        public long ZeroStart = -1, ZeroLen;
        public int ClipRun;
        public double[] SecSum = new double[P];
        public double SecEnergy, BlockEnergy;
        public float BlockMax, Peak;
        public int SecClipRuns;
        public double ActiveEnergy; public long ActiveSamples;
        public readonly List<double[]> Profiles = [];
        public readonly List<double> SecRms = [];
        public readonly List<int> SecClips = [];
        public readonly List<float> BlockRms = [], BlockPeak = [];
        public readonly List<(long Start, long Len)> Zeros = [];
    }

    readonly int _ch, _sr;
    readonly Chan[] _c;
    readonly ChannelBalanceAnalyzer? _balance;
    long _n;

    public AudioHealthAnalyzer(int channels, int sampleRate)
    {
        if (channels is < 1 or > 2) throw new ArgumentOutOfRangeException(nameof(channels));
        if (sampleRate != AudioHealth.SampleRate) throw new ArgumentException("the detector works on 48 kHz audio", nameof(sampleRate));
        _ch = channels; _sr = sampleRate;
        _c = Enumerable.Range(0, channels).Select(_ => new Chan()).ToArray();
        if (channels == 2) _balance = new ChannelBalanceAnalyzer(sampleRate);
    }

    public void Feed(ReadOnlySpan<float> interleaved)
    {
        int frames = interleaved.Length / _ch;
        for (int c = 0; c < _ch; c++)
        {
            var s = _c[c];
            long n = _n;
            float p1 = s.Prev1, p2 = s.Prev2;
            for (int i = 0; i < frames; i++, n++)
            {
                float x = interleaved[i * _ch + c];
                if (n >= 2) s.SecSum[(int)((n - 1) & (P - 1))] += Math.Abs(p1 - 0.5f * (p2 + x));
                float ax = Math.Abs(x);
                double e = (double)x * x;
                s.SecEnergy += e; s.BlockEnergy += e;
                if (ax > s.BlockMax) s.BlockMax = ax;
                if (ax > s.Peak) s.Peak = ax;
                if (x == 0f) { if (s.ZeroLen == 0) s.ZeroStart = n; s.ZeroLen++; }
                else { if (s.ZeroLen >= DropoutMinSamples) s.Zeros.Add((s.ZeroStart, s.ZeroLen)); s.ZeroLen = 0; }
                if (ax >= 0.999f) s.ClipRun++;
                else { if (s.ClipRun >= ClipRunSamples) s.SecClipRuns++; s.ClipRun = 0; }
                p2 = p1; p1 = x;
                long done = n + 1;
                if (done % BlockSamples == 0)
                {
                    s.BlockRms.Add((float)Math.Sqrt(s.BlockEnergy / BlockSamples)); s.BlockPeak.Add(s.BlockMax);
                    s.BlockEnergy = 0; s.BlockMax = 0;
                    if (done % _sr == 0)
                    {
                        s.Profiles.Add(s.SecSum); s.SecSum = new double[P];
                        double rms = Math.Sqrt(s.SecEnergy / _sr);
                        s.SecRms.Add(rms); s.SecClips.Add(s.SecClipRuns);
                        if (Db(rms) > ActiveRmsDb) { s.ActiveEnergy += s.SecEnergy; s.ActiveSamples += _sr; }
                        s.SecEnergy = 0; s.SecClipRuns = 0;
                    }
                }
            }
            s.Prev1 = p1; s.Prev2 = p2;
        }
        _balance?.Feed(interleaved[..(frames * _ch)]);
        _n += frames;
    }

    static double Db(double v) => 20 * Math.Log10(Math.Max(v, 1e-9));

    public AudioHealthReport Finish()
    {
        var segments = new List<AudioDamageSegment>();
        var dropouts = new List<AudioDropout>();
        for (int c = 0; c < _ch; c++)
        {
            var s = _c[c];
            if (s.ZeroLen >= DropoutMinSamples) { s.Zeros.Add((s.ZeroStart, s.ZeroLen)); s.ZeroLen = 0; }
            segments.AddRange(PeriodicSegments(c, s));
            segments.AddRange(ClippingSegments(c, s));
            foreach (var (start, len) in s.Zeros) dropouts.Add(Classify(c, start, len));
        }
        return new AudioHealthReport
        {
            Duration = Math.Round(_n / (double)_sr, 3), SampleRate = _sr, Channels = _ch,
            Segments = segments.OrderBy(x => x.T0).ThenBy(x => x.Channel).ToList(),
            Dropouts = dropouts.OrderBy(x => x.T0).ThenBy(x => x.Channel).ToList(),
            ActiveRmsDb = _c.Select(s => Math.Round(Db(s.ActiveSamples == 0 ? 0 : Math.Sqrt(s.ActiveEnergy / s.ActiveSamples)), 1)).ToList(),
            PeakDb = _c.Select(s => Math.Round(Db(s.Peak), 1)).ToList(),
            Balance = _balance?.Finish(),
        };
    }

    AudioDropout Classify(int c, long start, long len)
    {
        long end = start + len;
        float Around(Chan s, long from, long to)
        {
            int b0 = (int)Math.Max(0, from / BlockSamples), b1 = (int)Math.Min(s.BlockRms.Count - 1, to / BlockSamples);
            float m = 0;
            for (int b = b0; b <= b1; b++) m = Math.Max(m, s.BlockRms[b]);
            return m;
        }
        long ctx = (long)(0.15 * _sr);
        var me = _c[c];
        bool speech = Db(Around(me, start - ctx, start - 1)) > SpeechDb || Db(Around(me, end, end + ctx)) > SpeechDb;
        bool alive = false;
        if (_ch == 2)
        {
            var other = _c[1 - c];
            int b0 = (int)(start / BlockSamples), b1 = (int)Math.Min(other.BlockPeak.Count - 1, (end - 1) / BlockSamples);
            int live = 0, total = Math.Max(1, b1 - b0 + 1);
            for (int b = b0; b <= b1; b++) if (other.BlockPeak[b] > 1e-9f) live++;
            alive = live * 2 >= total;
        }
        return new AudioDropout { Channel = c, T0 = Math.Round(start / (double)_sr, 3), DurationMs = Math.Round(len * 1000.0 / _sr, 1), SpeechContext = speech, OtherChannelAlive = alive };
    }

    // ---- periodic damage ----

    sealed record Window(int Sec0, int Sec1, double[] Profile, double Contrast, bool Active);

    static double[] Normalized(double[] sum)
    {
        var sorted = sum.Order().ToArray();
        double med = (sorted[P / 2 - 1] + sorted[P / 2]) / 2;
        return med <= 0 ? new double[P] : sum.Select(v => v / med).ToArray();
    }

    static double Correlation(double[] a, double[] b)
    {
        double ma = a.Average(), mb = b.Average(), sab = 0, saa = 0, sbb = 0;
        for (int i = 0; i < a.Length; i++) { sab += (a[i] - ma) * (b[i] - mb); saa += (a[i] - ma) * (a[i] - ma); sbb += (b[i] - mb) * (b[i] - mb); }
        return saa <= 0 || sbb <= 0 ? 0 : sab / Math.Sqrt(saa * sbb);
    }

    static double[] LogProfile(double[] sum)
    {
        var n = Normalized(sum);
        return n.Select(v => Math.Log(Math.Max(v, 1e-3))).ToArray();
    }

    List<Window> Windows(Chan s)
    {
        var list = new List<Window>();
        int secs = s.Profiles.Count, step = (int)WindowSeconds;
        for (int a = 0; a < secs; a += step)
        {
            int b = Math.Min(secs, a + step);
            if (secs - b < step / 2) b = secs;
            var sum = new double[P]; double energy = 0;
            for (int i = a; i < b; i++) { for (int k = 0; k < P; k++) sum[k] += s.Profiles[i][k]; energy += s.SecRms[i] * s.SecRms[i]; }
            bool active = Db(Math.Sqrt(energy / (b - a))) > ActiveRmsDb;
            var norm = Normalized(sum);
            list.Add(new Window(a, b, norm, norm.Max(), active));
            if (b == secs) break;
        }
        return list;
    }

    IEnumerable<AudioDamageSegment> PeriodicSegments(int c, Chan s)
    {
        var windows = Windows(s);
        var runs = new List<(int First, int Last, List<Window> Members)>();
        List<Window>? cur = null; int first = 0, last = 0;
        double[]? mean = null;
        void Close() { if (cur != null) runs.Add((first, last, cur)); cur = null; mean = null; }
        for (int w = 0; w < windows.Count; w++)
        {
            var win = windows[w];
            if (!win.Active) continue;                       // a pause: neither proves nor ends the damage
            bool suspect = win.Contrast >= SuspectContrast;
            if (!suspect) { Close(); continue; }
            if (cur != null && Correlation(win.Profile, mean!) < SameSegmentCorrelation) Close();
            if (cur == null) { cur = []; first = w; mean = new double[P]; }
            cur.Add(win); last = w;
            mean = Enumerable.Range(0, P).Select(k => cur.Average(m => m.Profile[k])).ToArray();
        }
        Close();
        runs = runs.Where(r => windows[r.Last].Sec1 - windows[r.First].Sec0 >= MinSegmentSeconds).ToList();
        if (runs.Count == 0) yield break;

        var profiles = runs.Select(r => Enumerable.Range(0, P).Select(k => r.Members.Average(m => m.Profile[k])).ToArray()).ToList();
        var logs = profiles.Select(p => p.Select(v => Math.Log(Math.Max(v, 1e-3))).ToArray()).ToList();
        var flat = new double[P];
        // where one state turns into the next (or into healthy sound): the cut that explains every second best, then the quietest 10 ms near it
        double Boundary(double[] before, double[] after, int lo, int hi)
        {
            lo = Math.Clamp(lo, 0, s.Profiles.Count); hi = Math.Clamp(hi, lo, s.Profiles.Count);
            static double Dist(double[] l, double[] state) { double d = 0; for (int k = 0; k < P; k++) d += (l[k] - state[k]) * (l[k] - state[k]); return d; }
            var secLogs = Enumerable.Range(lo, hi - lo).Select(i => (Active: Db(s.SecRms[i]) > ActiveRmsDb, Log: LogProfile(s.Profiles[i]))).ToArray();
            int best = 0; double bestCost = double.MaxValue;
            for (int k = 0; k <= secLogs.Length; k++)
            {
                double cost = 0;
                for (int i = 0; i < secLogs.Length; i++) if (secLogs[i].Active) cost += Dist(secLogs[i].Log, i < k ? before : after);
                if (cost < bestCost - 1e-9) { bestCost = cost; best = k; }
            }
            if (best == 0 && lo == 0) return 0;
            if (best == secLogs.Length && hi == s.Profiles.Count) return Math.Round(_n / (double)_sr, 3);
            double t = lo + best;
            // snap into the quietest 10 ms block within a second of the cut (a pause: the switch of the repair is inaudible there)
            int b0 = (int)Math.Max(0, (t - 1) * 100), b1 = (int)Math.Min(s.BlockRms.Count - 1, (t + 1) * 100);
            int quiet = b0;
            for (int b = b0; b <= b1; b++) if (s.BlockRms[b] < s.BlockRms[quiet]) quiet = b;
            return Math.Round((quiet + 0.5) / 100.0, 3);
        }

        int stepSec = (int)WindowSeconds;
        for (int r = 0; r < runs.Count; r++)
        {
            var run = runs[r];
            int startSec = windows[run.First].Sec0, endSec = windows[run.Last].Sec1;
            bool joinsPrev = r > 0 && startSec - windows[runs[r - 1].Last].Sec1 <= 2 * stepSec;
            bool joinsNext = r + 1 < runs.Count && windows[runs[r + 1].First].Sec0 - endSec <= 2 * stepSec;
            double t0 = joinsPrev ? Boundary(logs[r - 1], logs[r], windows[runs[r - 1].Last].Sec1 - 12, startSec + 12) : Boundary(flat, logs[r], startSec - 12, startSec + 12);
            double t1 = joinsNext ? Boundary(logs[r], logs[r + 1], endSec - 12, windows[runs[r + 1].First].Sec0 + 12) : Boundary(logs[r], flat, endSec - 12, endSec + 12);
            if (t1 <= t0) continue;
            yield return new AudioDamageSegment
            {
                Channel = c, Kind = AudioDamageKind.Periodic, T0 = t0, T1 = t1, Period = P,
                Contrast = Math.Round(run.Members.Average(m => m.Contrast), 2), Profile = profiles[r].Select(v => Math.Round(v, 3)).ToArray(),
            };
        }
    }

    // ---- clipping ----

    IEnumerable<AudioDamageSegment> ClippingSegments(int c, Chan s)
    {
        int secs = s.Profiles.Count, step = (int)WindowSeconds;
        int? from = null; int lastBad = 0;
        for (int a = 0; a < secs; a += step)
        {
            int b = Math.Min(secs, a + step);
            bool bad = s.SecClips.Skip(a).Take(b - a).Sum() >= ClipRunsPerWindow;
            if (bad) { from ??= a; lastBad = b; }
            else if (from != null && a - lastBad >= step) { yield return Clip(c, from.Value, lastBad); from = null; }
        }
        if (from != null) yield return Clip(c, from.Value, lastBad);
    }

    static AudioDamageSegment Clip(int c, int a, int b) => new() { Channel = c, Kind = AudioDamageKind.Clipping, T0 = a, T1 = b };
}


