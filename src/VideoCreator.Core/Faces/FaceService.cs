using System.Globalization;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using VideoCreator.Media;
using VideoCreator.Models;

namespace VideoCreator.Faces;

/// <summary>UltraFace (version-RFB-320) via ONNX Runtime — verified in spikes/09-faces.cs (counts 1,1,1,4; error ≈ 23 px on a moving face).</summary>
public sealed class FaceDetector : IDisposable
{
    public const int W = 320, H = 240;
    readonly InferenceSession _session;
    readonly object _lock = new();

    public FaceDetector(string modelPath)
    {
        if (!File.Exists(modelPath)) throw new FileNotFoundException($"顔検出モデルがありません: {modelPath}（scripts/get-tools.ps1 を実行してください）");
        _session = new InferenceSession(modelPath, new SessionOptions { LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR });
    }

    /// <summary>rgb24 frame at 320x240 starting at offset → boxes in normalised coordinates.</summary>
    public List<FaceBox> Detect(byte[] rgb, int offset, float minScore = 0.7f)
    {
        var t = new DenseTensor<float>(new[] { 1, 3, H, W });
        for (int y = 0; y < H; y++) for (int x = 0; x < W; x++) for (int c = 0; c < 3; c++) t[0, c, y, x] = (rgb[offset + (y * W + x) * 3 + c] - 127f) / 128f;
        float[] scores, boxes; int n;
        lock (_lock)
        {
            using var res = _session.Run([NamedOnnxValue.CreateFromTensor("input", t)]);
            var s = res.First(r => r.Name == "scores").AsTensor<float>(); var b = res.First(r => r.Name == "boxes").AsTensor<float>();
            n = s.Dimensions[1]; scores = new float[n]; boxes = new float[n * 4];
            for (int i = 0; i < n; i++) { scores[i] = s[0, i, 1]; for (int k = 0; k < 4; k++) boxes[i * 4 + k] = b[0, i, k]; }
        }
        return SuppressDuplicates(Enumerable.Range(0, n).Where(i => scores[i] > minScore).Select(i =>
            new FaceBox(boxes[i * 4], boxes[i * 4 + 1], boxes[i * 4 + 2] - boxes[i * 4], boxes[i * 4 + 3] - boxes[i * 4 + 1], scores[i])));
    }

    internal static List<FaceBox> SuppressDuplicates(IEnumerable<FaceBox> boxes)
    {
        var keep = new List<FaceBox>();
        foreach (var face in boxes.OrderByDescending(f => f.Score))
        {
            bool dup = keep.Any(k =>
            {
                double ix = Math.Max(0, Math.Min(k.X + k.W, face.X + face.W) - Math.Max(k.X, face.X));
                double iy = Math.Max(0, Math.Min(k.Y + k.H, face.Y + face.H) - Math.Max(k.Y, face.Y));
                double inter = ix * iy, u = k.W * k.H + face.W * face.H - inter;
                return inter / u > 0.3;
            });
            if (!dup) keep.Add(face);
        }
        return keep;
    }

    /// <summary>Smallest face width (share of the frame width) kept by <see cref="DetectDetailed"/>; tiles also report a few px of texture as faces.</summary>
    public const double MinDetailedFace = 0.012;

    /// <summary>
    /// Faces in a larger rgb24 frame: the whole picture plus overlapping tiles of the detector's 4:3 shape, so small faces in a wide shot are not
    /// shrunk below the model's smallest anchor and keep their real proportions. A tile box touching an inner tile edge is a cut-off face that a
    /// neighbouring tile sees whole, so it is dropped; duplicates keep the highest score.
    /// </summary>
    public List<FaceBox> DetectDetailed(byte[] rgb, int width, int height, float minScore = 0.7f)
    {
        var found = new List<FaceBox>(Detect(Resample(rgb, width, height, 0, 0, width, height), 0, minScore));
        int th = Math.Min(height / 2, width * 3 / 4), tw = th * 4 / 3;
        if (th >= H)
        {
            foreach (var ty in Positions(height, th))
                foreach (var tx in Positions(width, tw))
                    foreach (var b in Detect(Resample(rgb, width, height, tx, ty, tw, th), 0, minScore))
                    {
                        const double edge = 0.01;
                        if (b.X < edge && tx > 0 || b.Y < edge && ty > 0 || b.X + b.W > 1 - edge && tx + tw < width || b.Y + b.H > 1 - edge && ty + th < height) continue;
                        found.Add(new FaceBox((tx + b.X * tw) / width, (ty + b.Y * th) / height, b.W * tw / width, b.H * th / height, b.Score));
                    }
        }
        var keep = new List<FaceBox>();
        foreach (var f in found.Where(f => f.W >= MinDetailedFace).OrderByDescending(f => f.Score))
        {
            bool dup = keep.Any(k =>
            {
                double ix = Math.Max(0, Math.Min(k.X + k.W, f.X + f.W) - Math.Max(k.X, f.X)), iy = Math.Max(0, Math.Min(k.Y + k.H, f.Y + f.H) - Math.Max(k.Y, f.Y));
                return ix * iy > 0.5 * Math.Min(k.W * k.H, f.W * f.H);
            });
            if (!dup) keep.Add(f);
        }
        return keep;
    }

    /// <summary>Tile starts covering <paramref name="length"/> with at least a quarter of each tile shared with the next.</summary>
    static IEnumerable<int> Positions(int length, int tile)
    {
        int n = length <= tile ? 1 : (int)Math.Ceiling((length - tile) / (tile * 0.75)) + 1;
        for (int i = 0; i < n; i++) yield return n == 1 ? 0 : (int)Math.Round((double)i * (length - tile) / (n - 1));
    }

    /// <summary>Box-filtered copy of a region of an rgb24 frame at the detector's input size.</summary>
    static byte[] Resample(byte[] rgb, int width, int height, int x0, int y0, int w, int h)
    {
        var dst = new byte[W * H * 3];
        for (int y = 0; y < H; y++)
        {
            int sy0 = y0 + y * h / H, sy1 = Math.Max(sy0 + 1, Math.Min(height, y0 + (y + 1) * h / H));
            for (int x = 0; x < W; x++)
            {
                int sx0 = x0 + x * w / W, sx1 = Math.Max(sx0 + 1, Math.Min(width, x0 + (x + 1) * w / W));
                int r = 0, g = 0, b = 0, n = 0;
                for (int sy = sy0; sy < sy1; sy++)
                    for (int sx = sx0, i = (sy * width + sx0) * 3; sx < sx1; sx++, i += 3) { r += rgb[i]; g += rgb[i + 1]; b += rgb[i + 2]; n++; }
                int o = (y * W + x) * 3;
                dst[o] = (byte)(r / n); dst[o + 1] = (byte)(g / n); dst[o + 2] = (byte)(b / n);
            }
        }
        return dst;
    }

    public void Dispose() => _session.Dispose();
}

/// <summary>Samples faces at 2 fps from the analysis proxy, only inside the ranges that are actually used; cached per asset.</summary>
public sealed class FaceService(FFmpeg ff, string modelPath)
{
    public const double Fps = 2;
    const int FrameBytes = FaceDetector.W * FaceDetector.H * 3;
    const int WideW = 2 * FaceDetector.W, WideH = 2 * FaceDetector.H;
    const int TileW = WideW * 5 / 8, TileH = WideH * 5 / 8;
    static readonly (int X, int Y)[] SpeakerTiles = [(0, 0), (WideW - TileW, 0), (0, WideH - TileH), (WideW - TileW, WideH - TileH)];
    static readonly string SpeakerViews = $"scale={WideW}:{WideH},setsar=1,split=5[full][a][b][c][d];" +
        $"[full]scale={FaceDetector.W}:{FaceDetector.H}[v0];" +
        string.Concat(SpeakerTiles.Select((p, i) => $"[{(char)('a' + i)}]crop={TileW}:{TileH}:{p.X}:{p.Y},scale={FaceDetector.W}:{FaceDetector.H}[v{i + 1}];")) +
        "[v0][v1][v2][v3][v4]vstack=inputs=5";
    FaceDetector? _det;
    readonly SemaphoreSlim _gate = new(1, 1);
    readonly object _detectorGate = new();

    public bool Available => File.Exists(modelPath);

    FaceDetector Detector()
    {
        lock (_detectorGate) return _det ??= new FaceDetector(modelPath);
    }

    sealed record Cache(List<Interval> Covered, List<FaceSample> Samples);

    /// <param name="refresh">Detect again inside <paramref name="ranges"/> even when covered; samples cached for other ranges are kept.</param>
    public async Task<List<FaceSample>> AnalyzeAsync(string proxy, IReadOnlyList<Interval> ranges, string cacheFile, CancellationToken ct, bool refresh = false)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var cache = File.Exists(cacheFile) ? Json.Deserialize<Cache>(await File.ReadAllTextAsync(cacheFile, ct)) : new Cache([], []);
            bool changed = false;
            foreach (var r0 in ranges)
            {
                var r = new Interval(Math.Max(0, r0.T0 - 0.5), r0.T1 + 0.5);
                if (!refresh && cache.Covered.Any(c => c.T0 <= r.T0 + 1e-6 && c.T1 >= r.T1 - 1e-6)) continue;
                var detector = Detector();
                using var ms = new MemoryStream();
                var res = await ff.RunFfmpegAsync(["-hide_banner", "-loglevel", "error", "-ss", r.T0.ToString("0.###", CultureInfo.InvariantCulture), "-t", r.Length.ToString("0.###", CultureInfo.InvariantCulture),
                    "-i", proxy, "-an", "-vf", $"fps={Fps},scale={FaceDetector.W}:{FaceDetector.H}", "-f", "rawvideo", "-pix_fmt", "rgb24", "-"], ct, stdout: ms);
                if (res.ExitCode != 0) throw new FFmpegException("顔検出用のフレーム抽出に失敗しました: " + FFmpeg.Tail(res.StdErr));
                var buf = ms.ToArray(); int fsz = FaceDetector.W * FaceDetector.H * 3, n = buf.Length / fsz;
                var add = new List<FaceSample>();
                for (int k = 0; k < n; k++) add.Add(new FaceSample(Math.Round(r.T0 + k / Fps, 3), detector.Detect(buf, k * fsz)));
                cache.Samples.RemoveAll(s => s.T >= r.T0 - 1e-6 && s.T <= r.T1 + 1e-6);
                cache.Samples.AddRange(add);
                cache.Covered.Add(r); changed = true;
            }
            if (changed)
            {
                cache.Samples.Sort((a, b) => a.T.CompareTo(b.T));
                Directory.CreateDirectory(Path.GetDirectoryName(cacheFile)!);
                await File.WriteAllTextAsync(cacheFile, Json.Serialize(cache), ct);
            }
            return cache.Samples;
        }
        finally { _gate.Release(); }
    }

    public static List<FaceSample> Load(string cacheFile) =>
        File.Exists(cacheFile) ? Json.Deserialize<Cache>(File.ReadAllText(cacheFile)).Samples : [];

    /// <summary>Faces in one frame of any video (normalised boxes), e.g. a rendered output for QA S-05.</summary>
    public async Task<List<FaceBox>> DetectAtAsync(string video, double t, CancellationToken ct)
    {
        var detector = Detector();
        var buf = await ReadFrameAsync(video, t, $"scale={FaceDetector.W}:{FaceDetector.H}", 1, ct);
        return detector.Detect(buf, 0);
    }

    /// <summary>Faces in one frame found with <see cref="FaceDetector.DetectDetailed"/> on a copy whose long side is at most 1280 px.</summary>
    public async Task<List<FaceBox>> DetectDetailedAtAsync(string video, double t, CancellationToken ct)
    {
        var detector = Detector();
        using var ms = new MemoryStream();
        var r = await ff.RunFfmpegAsync(["-hide_banner", "-loglevel", "error", "-nostdin", "-ss", t.ToString("0.###", CultureInfo.InvariantCulture), "-i", video, "-map", "0:v:0", "-frames:v", "1",
            "-vf", "scale=w='if(gte(iw,ih),min(1280,iw),-2)':h='if(gte(iw,ih),-2,min(1280,ih))'", "-f", "image2pipe", "-c:v", "ppm", "-"], ct, stdout: ms);
        var buf = ms.ToArray();
        if (r.ExitCode != 0 || !TryReadPpm(buf, out int width, out int height, out int offset))
            throw new FFmpegException("顔検出用のフレーム抽出に失敗しました: " + FFmpeg.Tail(r.StdErr));
        return detector.DetectDetailed(buf.AsSpan(offset, width * height * 3).ToArray(), width, height);
    }

    static bool TryReadPpm(byte[] buf, out int width, out int height, out int offset)
    {
        width = height = offset = 0;
        var fields = new int[3]; int pos = 2, field = 0;
        if (buf.Length < 2 || buf[0] != 'P' || buf[1] != '6') return false;
        while (field < 3 && pos < buf.Length)
        {
            while (pos < buf.Length && char.IsWhiteSpace((char)buf[pos])) pos++;
            int start = pos;
            while (pos < buf.Length && char.IsAsciiDigit((char)buf[pos])) fields[field] = fields[field] * 10 + buf[pos++] - '0';
            if (pos == start) return false;
            field++;
        }
        (width, height, offset) = (fields[0], fields[1], pos + 1);
        return field == 3 && fields[2] == 255 && width > 0 && height > 0 && buf.Length >= offset + width * height * 3;
    }

    /// <summary>
    /// Small faces in a zoomed tile often score just under the usual 0.7 (and the exact score shifts with the CPU's floating-point kernels),
    /// so tile candidates down to this score are kept and must pass <see cref="ConfirmWeakAsync"/>.
    /// </summary>
    internal const float TileScore = 0.5f;

    /// <summary>Also checks overlapping zoomed tiles for small faces, without decoding the source frame again.</summary>
    /// <param name="aspect">Width / height of the decoded (rotated) frame, used to map a confirming zoom back onto the frame.</param>
    public async Task<List<FaceBox>> DetectSpeakerFrameAsync(string video, double aspect, double t, CancellationToken ct,
        Func<IReadOnlyList<FaceBox>, bool>? sufficient = null)
    {
        if (!double.IsFinite(aspect) || aspect <= 0) throw new ArgumentOutOfRangeException(nameof(aspect));
        var detector = Detector();
        var buf = await ReadFrameAsync(video, t, SpeakerViews, 1 + SpeakerTiles.Length, ct);
        var boxes = detector.Detect(buf, 0);
        if (sufficient?.Invoke(boxes) == true && await ConfirmWeakAsync(video, aspect, t, boxes, ct) is var confirmed && sufficient(confirmed))
            return confirmed;
        for (int i = 0; i < SpeakerTiles.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var (x, y) = SpeakerTiles[i];
            foreach (var f in detector.Detect(buf, (i + 1) * FrameBytes, TileScore))
            {
                // A face cut by an internal tile edge is better represented by another view.
                if ((x > 0 && f.X <= 0) || (x + TileW < WideW && f.X + f.W >= 1) ||
                    (y > 0 && f.Y <= 0) || (y + TileH < WideH && f.Y + f.H >= 1)) continue;
                boxes.Add(new((x + f.X * TileW) / WideW, (y + f.Y * TileH) / WideH,
                    f.W * TileW / WideW, f.H * TileH / WideH, f.Score));
            }
        }
        return await ConfirmWeakAsync(video, aspect, t, FaceDetector.SuppressDuplicates(boxes), ct);
    }

    const double ConfirmedScore = 0.95;

    /// <summary>
    /// Hands, logos and patterned backgrounds can pass the detector with a modest score in wide shots. A weak candidate is kept only when a
    /// zoomed crop centred on it (three face heights tall) finds a confident face near the centre; real but small faces do, false ones do not.
    /// The confirmed candidate takes the zoomed face's box, so several weak boxes on one face collapse into one.
    /// </summary>
    async Task<List<FaceBox>> ConfirmWeakAsync(string video, double aspect, double t, List<FaceBox> boxes, CancellationToken ct)
    {
        var detector = Detector();
        var kept = new List<FaceBox>();
        var IC = CultureInfo.InvariantCulture;
        bool replaced = false;
        foreach (var f in boxes)
        {
            if (f.Score >= ConfirmedScore) { kept.Add(f); continue; }
            ct.ThrowIfCancellationRequested();
            double h = Math.Clamp(f.H * 3, 0.01, 0.8);
            // Padding keeps the candidate at the crop centre even beside the frame edge.
            string filter = $"scale='min(1920,iw)':-2,pad=w=2*iw:h=2*ih:x=iw/2:y=ih/2,crop=w=ih/2*{h.ToString("0.######", IC)}*4/3:h=ih/2*{h.ToString("0.######", IC)}" +
                $":x=iw/4+iw/2*{f.Cx.ToString("0.######", IC)}-out_w/2:y=ih/4+ih/2*{f.Cy.ToString("0.######", IC)}-out_h/2," +
                $"scale={FaceDetector.W}:{FaceDetector.H},setsar=1";
            var zoomed = detector.Detect(await ReadFrameAsync(video, t, filter, 1, ct), 0, 0.9f)
                .Where(z => Math.Abs(z.Cx - 0.5) <= 0.3 && Math.Abs(z.Cy - 0.5) <= 0.3)
                .OrderBy(z => Math.Abs(z.Cx - 0.5) + Math.Abs(z.Cy - 0.5)).FirstOrDefault();
            if (zoomed is null) continue;
            // The crop is h of the frame height and h·4/3 of its height in pixels, i.e. h·4/3/aspect of the frame width.
            double cw = h * 4 / 3 / aspect;
            kept.Add(new FaceBox(f.Cx + (zoomed.X - 0.5) * cw, f.Cy + (zoomed.Y - 0.5) * h, zoomed.W * cw, zoomed.H * h, f.Score));
            replaced = true;
        }
        return replaced ? FaceDetector.SuppressDuplicates(kept) : kept;
    }

    async Task<byte[]> ReadFrameAsync(string video, double t, string filter, int views, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var r = await ff.RunFfmpegAsync(["-hide_banner", "-loglevel", "error", "-ss", t.ToString("0.######", CultureInfo.InvariantCulture), "-i", video,
            "-map", "0:v:0", "-an", "-frames:v", "1", "-vf", filter, "-f", "rawvideo", "-pix_fmt", "rgb24", "-"], ct, stdout: ms);
        if (r.ExitCode != 0 || ms.Length != views * FrameBytes)
            throw new FFmpegException("顔検出用のフレーム抽出に失敗しました: " + FFmpeg.Tail(r.StdErr));
        return ms.ToArray();
    }
}

/// <summary>Turns face samples into a smoothed 9:16 crop path (FR-RFM-02/03). Rules verified in spike 09.</summary>
public static class FaceTrack
{
    public const double MinSingleFaceCoverage = 0.7, SmoothSec = 1.0, MaxSpeedPxPerSec = 400, SimplifyTol = 6;

    public static (int CropW, int CropH) CropSize(MediaInfo m)
    {
        int cropH = m.Height & ~1, cropW = (int)Math.Round(cropH * 9.0 / 16) & ~1;
        return (cropW, cropH);
    }

    /// <summary>Returns a face-follow ReframeSpec for source range [srcIn,srcOut] (output clip time = (t−srcIn)/speed), or null when blur-fit is the better choice.</summary>
    public static ReframeSpec? Plan(IReadOnlyList<FaceSample> samples, MediaInfo m, double srcIn, double srcOut, double speed, out string reason)
    {
        reason = "";
        var (cropW, cropH) = CropSize(m);
        if (cropW >= m.Width) { reason = "素材がすでに縦長"; return null; }
        var s = samples.Where(x => x.T >= srcIn - 0.5 && x.T <= srcOut + 0.5).OrderBy(x => x.T).ToList();
        if (s.Count == 0) { reason = "顔を検出できませんでした"; return null; }
        double single = s.Count(x => x.Boxes.Count == 1) / (double)s.Count, multi = s.Count(x => x.Boxes.Count >= 2) / (double)s.Count;
        if (multi > 0.3) { reason = "複数の顔が映っているため全体を表示"; return null; }
        if (single < MinSingleFaceCoverage) { reason = $"顔の検出率が低い（{single:P0}）"; return null; }

        // centre of the single face per sample; gaps are bridged by interpolation
        var pts = s.Where(x => x.Boxes.Count == 1).Select(x => (t: x.T, x: Math.Clamp(x.Boxes[0].Cx * m.Width - cropW / 2.0, 0, m.Width - cropW))).ToList();
        int n = Math.Max(2, (int)Math.Ceiling((srcOut - srcIn) * FaceService.Fps) + 1);
        var grid = new double[n];
        for (int i = 0; i < n; i++)
        {
            double t = srcIn + i / FaceService.Fps; if (t > srcOut) t = srcOut;
            grid[i] = Interp(pts, t);
        }
        // centred moving average ≈ SmoothSec, then a speed limit
        int half = Math.Max(1, (int)Math.Round(SmoothSec * FaceService.Fps / 2));
        var sm = new double[n];
        for (int i = 0; i < n; i++) { int a = Math.Max(0, i - half), b = Math.Min(n - 1, i + half); sm[i] = grid[a..(b + 1)].Average(); }
        double maxStep = MaxSpeedPxPerSec / FaceService.Fps;
        for (int i = 1; i < n; i++) sm[i] = sm[i - 1] + Math.Clamp(sm[i] - sm[i - 1], -maxStep, maxStep);

        var keys = Enumerable.Range(0, n).Select(i => (t: Math.Min(srcOut - srcIn, i / FaceService.Fps) / speed, x: sm[i])).ToList();
        if (keys.Max(k => k.x) - keys.Min(k => k.x) < 24) keys = [(0, keys.Average(k => k.x))];   // essentially still: static crop
        else keys = Simplify(keys, SimplifyTol);
        return new ReframeSpec
        {
            Mode = "face", CropW = cropW, CropH = cropH, CropY = 0,
            Track = keys.Select(k => new TrackPoint(Math.Round(k.t, 3), Math.Round(k.x, 1))).ToList(),
        };
    }

    static double Interp(List<(double t, double x)> p, double t)
    {
        if (t <= p[0].t) return p[0].x; if (t >= p[^1].t) return p[^1].x;
        for (int i = 0; i + 1 < p.Count; i++)
            if (t <= p[i + 1].t) return p[i].x + (p[i + 1].x - p[i].x) * (t - p[i].t) / Math.Max(1e-6, p[i + 1].t - p[i].t);
        return p[^1].x;
    }

    internal static List<(double t, double x)> Simplify(List<(double t, double x)> pts, double tol)
    {
        if (pts.Count < 3) return pts;
        double Dist(int i, int a, int b) { var (ta, xa) = pts[a]; var (tb, xb) = pts[b]; var xi = xa + (xb - xa) * (pts[i].t - ta) / Math.Max(1e-9, tb - ta); return Math.Abs(pts[i].x - xi); }
        var keep = new SortedSet<int> { 0, pts.Count - 1 }; var stack = new Stack<(int, int)>(); stack.Push((0, pts.Count - 1));
        while (stack.Count > 0)
        {
            var (a, b) = stack.Pop(); int far = -1; double md = tol;
            for (int i = a + 1; i < b; i++) { var d = Dist(i, a, b); if (d > md) { md = d; far = i; } }
            if (far >= 0) { keep.Add(far); stack.Push((a, far)); stack.Push((far, b)); }
        }
        return keep.Select(i => pts[i]).ToList();
    }

    /// <summary>FFmpeg expression for the crop's left edge as a function of clip time t: the first value before the first key, linear ramps between keys,
    /// the last value after it. Built as a binary search (<see cref="FfExpr.Piecewise"/>): a long pan-and-zoom track has hundreds of keys, and a flat sum of one term
    /// per ramp exceeds FFmpeg's expression depth limit (~96 ramps), which made the whole render fail.</summary>
    public static string XExpression(IReadOnlyList<TrackPoint> k, string time = "t", string format = "0.#", bool smooth = false)
    {
        var IC = CultureInfo.InvariantCulture;
        if (k.Count == 1) return k[0].X.ToString(format, IC);
        var pieces = new List<string> { k[0].X.ToString(format, IC) }; var starts = new List<string>();
        for (int i = 0; i + 1 < k.Count; i++)
        {
            double t0 = k[i].T, t1 = k[i + 1].T;
            if (t1 <= t0) continue;
            starts.Add(t0.ToString("0.###", IC));
            string u = $"(({time}-{t0.ToString("0.###", IC)})/{(t1 - t0).ToString("0.###", IC)})";
            string progress = smooth ? $"(pow({u},2)*(3-2*{u}))" : u;
            string value = k[i].X.ToString(format, IC);
            pieces.Add(k[i].X == k[i + 1].X ? value : $"({value}+({(k[i + 1].X - k[i].X).ToString(format, IC)})*{progress})");
        }
        starts.Add(k[^1].T.ToString("0.###", IC));
        pieces.Add(k[^1].X.ToString(format, IC));
        return FfExpr.Piecewise(pieces, starts, time);
    }

    /// <summary>Expected crop-left at clip time t (used by QA S-05 to know where the face is on the output).</summary>
    public static double XAt(IReadOnlyList<TrackPoint> k, double t)
    {
        if (k.Count == 1 || t <= k[0].T) return k[0].X; if (t >= k[^1].T) return k[^1].X;
        for (int i = 0; i + 1 < k.Count; i++) if (t < k[i + 1].T) return k[i].X + (k[i + 1].X - k[i].X) * (t - k[i].T) / Math.Max(1e-9, k[i + 1].T - k[i].T);
        return k[^1].X;
    }
}
