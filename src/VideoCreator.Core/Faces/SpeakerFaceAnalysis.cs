using System.Globalization;
using VideoCreator.Asr;
using VideoCreator.Media;
using VideoCreator.Models;

namespace VideoCreator.Faces;

public sealed record SpeakerFaceMap(int LeftSpeaker, int RightSpeaker, double LeftCenter, double RightCenter);
public sealed record SpeakerMotion(int Speaker, double Contrast);
public sealed record SpeakerTurn(double T0, double T1, int Speaker);

/// <summary>Associates two stable face positions with diarized speakers only when independent long turns agree.</summary>
public static class SpeakerFaceAnalysis
{
    public const double MinTurnSec = 5, MaxGapSec = 0.8, PositionTolerance = 0.1;
    const int Width = 640, Height = 360, Fps = 4, PatchW = 24, PatchH = 20, MaxWindows = 8;
    const double WindowSec = 5;

    public static List<SpeakerTurn> Turns(Transcript transcript)
    {
        var turns = new List<SpeakerTurn>();
        foreach (var s in transcript.Sentences.Where(s => double.IsFinite(s.T0) && double.IsFinite(s.T1) && s.T1 > s.T0).OrderBy(s => s.T0))
        {
            bool known = s.Speaker > 0 || s.Speaker == 0 && transcript.Provider == AzureFastTranscriber.MaiName;
            int speaker = known ? s.Speaker : -1;
            if (turns.Count > 0 && speaker >= 0 && turns[^1].Speaker == speaker && s.T0 <= turns[^1].T1 + MaxGapSec)
                turns[^1] = turns[^1] with { T1 = Math.Max(turns[^1].T1, s.T1) };
            else turns.Add(new(s.T0, s.T1, speaker));
        }
        return turns.Where(t => t.Speaker >= 0).ToList();
    }

    internal static bool Valid(FaceBox f) =>
        double.IsFinite(f.X) && double.IsFinite(f.Y) && double.IsFinite(f.W) && double.IsFinite(f.H) &&
        f.X >= 0 && f.Y >= 0 && f.W >= 0.015 && f.H >= 0.04 && f.X + f.W <= 1.01 && f.Y + f.H <= 1.01;

    internal static (FaceBox Left, FaceBox Right)? Pair(FaceSample sample) => Group(sample, 2) is { } g ? (g[0], g[1]) : null;

    /// <summary>Exactly <paramref name="n"/> valid faces, left to right, each clearly beside the next (not one person detected twice).</summary>
    internal static FaceBox[]? Group(FaceSample sample, int n)
    {
        if (sample.Boxes.Count != n || sample.Boxes.Any(f => !Valid(f))) return null;
        var g = sample.Boxes.OrderBy(f => f.Cx).ToArray();
        return g.Zip(g.Skip(1)).All(p => p.Second.Cx - p.First.Cx >= 0.08) ? g : null;
    }

    static double Median(IEnumerable<double> values)
    {
        var a = values.OrderBy(x => x).ToArray();
        return a.Length % 2 == 1 ? a[a.Length / 2] : (a[a.Length / 2 - 1] + a[a.Length / 2]) / 2;
    }

    public static (double Left, double Right)? StablePair(IReadOnlyList<FaceSample> samples)
    {
        var pairs = samples.Select(Pair).Where(p => p != null).Select(p => p!.Value).ToList();
        if (pairs.Count < 10 || pairs.Count < samples.Count * 0.8) return null;
        double left = Median(pairs.Select(p => p.Left.Cx)), right = Median(pairs.Select(p => p.Right.Cx));
        if (right - left < 0.12 || pairs.Count(p => Math.Abs(p.Left.Cx - left) <= PositionTolerance &&
                Math.Abs(p.Right.Cx - right) <= PositionTolerance) < samples.Count * 0.8) return null;
        return (left, right);
    }

    static FaceSample? Nearest(IReadOnlyList<FaceSample> samples, double t)
    {
        int lo = 0, hi = samples.Count;
        while (lo < hi) { int mid = (lo + hi) / 2; if (samples[mid].T < t) lo = mid + 1; else hi = mid; }
        int i = lo == samples.Count ? lo - 1 : lo == 0 || Math.Abs(samples[lo].T - t) < Math.Abs(samples[lo - 1].T - t) ? lo : lo - 1;
        return i >= 0 && Math.Abs(samples[i].T - t) <= 0.4 ? samples[i] : null;
    }

    static (FaceBox Left, FaceBox Right)? PairAt(IReadOnlyList<FaceSample> samples, double t, double left, double right)
    {
        var sample = Nearest(samples, t);
        var pair = sample == null ? null : Pair(sample);
        return pair is { } p && Math.Abs(p.Left.Cx - left) <= PositionTolerance && Math.Abs(p.Right.Cx - right) <= PositionTolerance ? p : null;
    }

    /// <summary>Each side must win on most turns in both alternating folds; inconclusive movement never identifies a person.</summary>
    public static SpeakerFaceMap? Resolve(IReadOnlyList<SpeakerMotion> observations, double leftCenter, double rightCenter)
    {
        if (observations.Any(o => !double.IsFinite(o.Contrast))) return null;
        var groups = observations.GroupBy(o => o.Speaker).Select(g => (Speaker: g.Key, Values: g.Select(x => x.Contrast).ToArray()))
            .Where(g => g.Values.Length >= 4).ToList();
        if (groups.Count != 2 || observations.Select(x => x.Speaker).Distinct().Count() != 2) return null;
        var ranked = groups.Select(g => (g.Speaker, g.Values, Median: Median(g.Values))).OrderBy(g => g.Median).ToList();
        var left = ranked[0]; var right = ranked[1];
        if (left.Median > -0.18 || right.Median < 0.18 || right.Median - left.Median < 0.65) return null;
        bool Agrees(double[] values, int sign)
        {
            bool Wins(double v) => sign * v > 0;
            return values.Count(Wins) >= Math.Ceiling(values.Length * 0.7)
                && Enumerable.Range(0, 2).All(fold => values.Where((_, i) => i % 2 == fold).Count(Wins)
                    >= Math.Ceiling(values.Where((_, i) => i % 2 == fold).Count() * 0.5));
        }
        return Agrees(left.Values, -1) && Agrees(right.Values, 1)
            ? new(left.Speaker, right.Speaker, leftCenter, rightCenter) : null;
    }

    public static async Task<SpeakerFaceMap?> AnalyzeAsync(FFmpeg ff, string proxy, SourceAsset source, string masterId,
        Transcript transcript, IReadOnlyList<FaceSample> faceSamples, CancellationToken ct)
    {
        var samples = faceSamples.OrderBy(s => s.T).ToList();
        if (StablePair(samples) is not { } pair) return null;
        var turns = Turns(transcript);
        if (turns.Select(t => t.Speaker).Distinct().Count() != 2) return null;

        var windows = new List<(int Speaker, double SourceStart)>();
        foreach (var group in turns.Where(t => t.T1 - t.T0 >= MinTurnSec).GroupBy(t => t.Speaker))
        {
            var choices = new List<(int Speaker, double SourceStart)>();
            foreach (var turn in group)
            {
                double start = (turn.T0 + turn.T1 - WindowSec) / 2, end = start + WindowSec;
                if (turns.Any(t => t.Speaker != turn.Speaker && t.T0 < end && t.T1 > start) || source.SyncJumps(start, end).Any()) continue;
                double src = source.CameraTime(start, masterId), srcEnd = source.CameraTime(end, masterId);
                if (src < 0 || srcEnd > source.Media.Duration || Math.Abs(srcEnd - src - WindowSec) > 0.05) continue;
                if (new[] { src + 0.2, src + WindowSec / 2, srcEnd - 0.2 }.Any(t => PairAt(samples, t, pair.Left, pair.Right) == null)) continue;
                choices.Add((turn.Speaker, src));
            }
            int count = Math.Min(MaxWindows, choices.Count);
            for (int i = 0; i < count; i++)
                windows.Add(choices[count == 1 ? 0 : (int)Math.Round(i * (choices.Count - 1.0) / (count - 1))]);
        }
        if (windows.GroupBy(w => w.Speaker).Count(g => g.Count() >= 4) != 2) return null;

        var observations = new List<SpeakerMotion>();
        foreach (var window in windows)
        {
            using var output = new MemoryStream();
            var r = await ff.RunFfmpegAsync(["-hide_banner", "-loglevel", "error", "-ss", window.SourceStart.ToString("0.###", CultureInfo.InvariantCulture),
                "-t", WindowSec.ToString(CultureInfo.InvariantCulture), "-i", proxy, "-an", "-vf", $"fps={Fps},scale={Width}:{Height}:flags=area,format=gray",
                "-f", "rawvideo", "-"], ct, stdout: output);
            if (r.ExitCode != 0) throw new FFmpegException("話者と人物の対応を調べるフレームの抽出に失敗しました: " + FFmpeg.Tail(r.StdErr));
            if (Measure(output.ToArray(), window.SourceStart, samples, pair.Left, pair.Right) is double contrast)
                observations.Add(new(window.Speaker, contrast));
        }
        return Resolve(observations, pair.Left, pair.Right);
    }

    static double? Measure(byte[] frames, double start, IReadOnlyList<FaceSample> samples, double left, double right)
    {
        int frameSize = Width * Height, count = frames.Length / frameSize, measured = 0;
        double sumLeft = 0, sumRight = 0;
        double[]? previousLeft = null, previousRight = null;
        for (int i = 0; i < count; i++)
        {
            var pair = PairAt(samples, start + (i + 0.5) / Fps, left, right);
            if (pair == null) { previousLeft = null; previousRight = null; continue; }
            var a = Mouth(frames, i * frameSize, pair.Value.Left);
            var b = Mouth(frames, i * frameSize, pair.Value.Right);
            if (previousLeft != null && previousRight != null)
            {
                sumLeft += a.Zip(previousLeft, (x, y) => Math.Abs(x - y)).Average();
                sumRight += b.Zip(previousRight, (x, y) => Math.Abs(x - y)).Average();
                measured++;
            }
            previousLeft = a; previousRight = b;
        }
        if (measured < 10 || (sumLeft + sumRight) / measured < 2) return null;
        return Math.Log((sumRight / measured + 2) / (sumLeft / measured + 2));
    }

    static double[] Mouth(byte[] frame, int offset, FaceBox face)
    {
        var pixels = new double[PatchW * PatchH]; double sum = 0;
        for (int y = 0; y < PatchH; y++)
        for (int x = 0; x < PatchW; x++)
        {
            int px = Math.Clamp((int)((face.X + face.W * (0.2 + 0.6 * x / (PatchW - 1))) * Width), 0, Width - 1);
            int py = Math.Clamp((int)((face.Y + face.H * (0.58 + 0.4 * y / (PatchH - 1))) * Height), 0, Height - 1);
            sum += pixels[y * PatchW + x] = frame[offset + py * Width + px];
        }
        double mean = sum / pixels.Length;
        for (int i = 0; i < pixels.Length; i++) pixels[i] -= mean;
        return pixels;
    }
}
