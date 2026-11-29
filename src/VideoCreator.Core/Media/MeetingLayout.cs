using System.Globalization;
using VideoCreator.Models;

namespace VideoCreator.Media;

/// <summary>Where a meeting recording showed the shared screen: the crop and the times it held.</summary>
/// <param name="Status">"share" = a crop without the participant tiles was found; "full" = the screen fills the frame (nothing to remove);
/// "none" = no steady shared screen (gallery view only, or a layout that keeps changing).</param>
public sealed record MeetingLayoutResult(int Version, string Status, PixelRect? Crop, double Coverage, List<Interval> Shares, int Samples);

/// <summary>
/// Teams / Zoom / Webex / Google Meet recordings put the shared screen beside a strip of participant videos or avatar icons on the app's dark
/// background. The shared screen is the largest lit block of a frame (<see cref="ScreenScenes.ContentBox"/>); the layout that most frames agree
/// on is the crop, so a moment of gallery view or a speaker spotlight does not move it.
/// </summary>
public static class MeetingLayout
{
    public const int Version = 1;
    /// <summary>Boxes within this (normalised, per edge) belong to the same layout.</summary>
    const double Tolerance = 0.02;

    public static double StepFor(double duration) => Math.Max(2, duration / 600);

    public static MeetingLayoutResult Analyze(IReadOnlyList<(double T, (double X0, double Y0, double X1, double Y1)? Box)> frames, int width, int height, double duration, double step)
    {
        var boxes = frames.Where(f => f.Box != null).Select(f => (f.T, B: f.Box!.Value)).ToList();
        if (boxes.Count == 0) return new(Version, "none", null, 0, [], frames.Count);
        static bool Near((double X0, double Y0, double X1, double Y1) a, (double X0, double Y0, double X1, double Y1) b) =>
            Math.Max(Math.Max(Math.Abs(a.X0 - b.X0), Math.Abs(a.Y0 - b.Y0)), Math.Max(Math.Abs(a.X1 - b.X1), Math.Abs(a.Y1 - b.Y1))) <= Tolerance;
        var center = boxes.Select(c => (c.B, N: boxes.Count(o => Near(c.B, o.B)), Area: (c.B.X1 - c.B.X0) * (c.B.Y1 - c.B.Y0)))
            .OrderByDescending(c => c.N).ThenByDescending(c => c.Area).First();
        var agree = boxes.Where(o => Near(center.B, o.B)).ToList();
        double coverage = agree.Count / (double)frames.Count;
        if (agree.Count < Math.Max(2, Math.Ceiling(frames.Count * 0.1))) return new(Version, "none", null, coverage, [], frames.Count);
        // the union of the agreeing boxes: a slide with a dark edge must not trim the screen for the whole recording
        var union = (agree.Min(a => a.B.X0), agree.Min(a => a.B.Y0), agree.Max(a => a.B.X1), agree.Max(a => a.B.Y1));
        var shares = new List<Interval>();
        foreach (var t in agree.Select(a => a.T).Order())
        {
            double t0 = Math.Max(0, t - step / 2), t1 = Math.Min(duration, t + step / 2);
            if (t1 <= t0) continue;
            if (shares.Count > 0 && t0 <= shares[^1].T1 + 1e-6) shares[^1] = shares[^1] with { T1 = t1 };
            else shares.Add(new Interval(t0, t1));
        }
        var crop = ScreenScenes.ToPixels(union, width, height);
        return new(Version, crop == null ? "full" : "share", crop, coverage, shares, frames.Count);
    }

    /// <summary>Samples the analysis proxy every <see cref="StepFor"/> seconds and finds the layout; the result is cached next to the proxy.</summary>
    public static async Task<MeetingLayoutResult> DetectAsync(FFmpeg ff, string proxy, int width, int height, double duration, string cacheFile, CancellationToken ct, bool refresh = false)
    {
        if (!refresh && File.Exists(cacheFile))
        {
            try { var c = Json.Deserialize<MeetingLayoutResult>(await File.ReadAllTextAsync(cacheFile, ct)); if (c.Version == Version) return c; } catch (System.Text.Json.JsonException) { }
        }
        double step = StepFor(duration);
        var sink = new FrameSink(step);
        var r = await ff.RunFfmpegAsync(["-v", "error", "-nostdin", "-i", proxy, "-map", "0:v:0", "-an",
            "-vf", $"fps=1/{step.ToString("0.###", CultureInfo.InvariantCulture)},scale={ScreenScenes.GW}:{ScreenScenes.GH}:flags=area,format=gray",
            "-f", "rawvideo", "-pix_fmt", "gray", "-"], ct, stdout: sink);
        if (r.ExitCode != 0) throw new InvalidOperationException("会議録画のレイアウトを解析できませんでした（" + FFmpeg.Tail(r.StdErr, 1) + "）");
        var res = Analyze(sink.Frames, width, height, duration, step);
        Directory.CreateDirectory(Path.GetDirectoryName(cacheFile)!);
        await File.WriteAllTextAsync(cacheFile + ".tmp", Json.Serialize(res), ct);
        File.Move(cacheFile + ".tmp", cacheFile, true);
        return res;
    }

    /// <summary>Reads ffmpeg's raw gray frames one at a time, keeping only each frame's content box.</summary>
    sealed class FrameSink(double step) : Stream
    {
        readonly byte[] _frame = new byte[ScreenScenes.GW * ScreenScenes.GH];
        int _fill;
        public List<(double T, (double X0, double Y0, double X1, double Y1)? Box)> Frames { get; } = [];

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            while (buffer.Length > 0)
            {
                int n = Math.Min(buffer.Length, _frame.Length - _fill);
                buffer[..n].CopyTo(_frame.AsSpan(_fill));
                _fill += n; buffer = buffer[n..];
                if (_fill == _frame.Length) { Frames.Add((Frames.Count * step, ScreenScenes.ContentBox(_frame, meetingBackground: true))); _fill = 0; }
            }
        }
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) { Write(buffer.Span); return ValueTask.CompletedTask; }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) { Write(buffer.AsSpan(offset, count)); return Task.CompletedTask; }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
