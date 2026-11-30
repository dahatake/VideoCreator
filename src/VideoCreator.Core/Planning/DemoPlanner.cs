using VideoCreator.Media;
using VideoCreator.Models;
using VideoCreator.Presets;

namespace VideoCreator.Planning;

/// <summary>
/// P14 demo video. Only the live demo of a screen recording is kept: it starts <see cref="PresetDemo.LeadSec"/> before the first operation and ends
/// <see cref="PresetDemo.TailSec"/> after the last one, so the talk before and after it is dropped. Inside it, a stretch where nobody speaks and
/// that is at least <see cref="PresetDemo.FastMinSec"/> long plays fast (waiting for a build, an install, a long silent typing).
/// Steps come from the narration (a sentence that opens with "next", "finally" … or follows a wait or a window switch), the operation frame from
/// where the picture changed, and the overview and the summary are windows over the calm start and end of the demo.
/// Everything is measured from the screen's pixel changes and the word timestamps; nothing is guessed.
/// </summary>
public static class DemoPlanner
{
    public const double Step = 0.5;
    /// <summary>Operations further apart than this belong to different demos (candidates).</summary>
    public const double SplitGapSec = 45;
    /// <summary>A gap longer than <see cref="SplitGapSec"/> with less speech than this share is a wait inside one demo, not a break between two.</summary>
    public const double MaxWaitSpeechShare = 0.15;
    /// <summary>A cluster of operations needs this many active steps (of <see cref="Step"/>) to count as a demo and not a stray cursor move.</summary>
    const int MinActiveCells = 4;
    public const double MinOverviewSec = 2.5, MaxOverviewSec = 8, MinSummarySec = 3, MaxSummarySec = 8;
    /// <summary>Steps are only drawn when the demo has room for them.</summary>
    const double MinStepStripSec = 12;

    public sealed record Run(double M0, double M1, bool Fast, double Factor)
    {
        public double Length => (M1 - M0) / (Fast ? Factor : 1);
    }

    /// <summary>The demo's measurements on the master timeline: runs, and the first and last operation.</summary>
    public sealed record Analysis(List<Run> Runs, double FirstOp, double LastOp, double ActiveSec, double FastSourceSec)
    {
        public double OutLength => Runs.Sum(r => r.Length);
    }

    static string[] Cues => ["まず", "最初に", "はじめに", "初めに", "次に", "つぎに", "続いて", "次は", "次の", "それでは", "では", "最後に", "ここから", "今度は", "ステップ", "手順",
        "step", "first", "next", "then", "finally", "now", "let's", "let’s", "首先", "接下来", "然后", "最后", "现在", "먼저", "다음", "마지막", "이제"];

    // ---- measurement -------------------------------------------------------------------------------------------------------

    static Func<double, double, bool> ActiveIn(ScreenContext ctx, SourceAsset screen, SourceAsset master) =>
        (m0, m1) => ScreenActivity.AnyActive(ctx.Activity, screen.CameraTime(m0, master.Id), screen.CameraTime(m1, master.Id));

    static bool SpeechIn(Transcript tr, double a, double b) => tr.Words.Any(w => w.T1 > a && w.T0 < b);

    /// <summary>A cut inside a word is moved to the nearer edge of that word (H-06).</summary>
    static double Snap(Transcript tr, double t)
    {
        var w = tr.Words.FirstOrDefault(w => t - w.T0 > 0.1 && w.T1 - t > 0.1);
        return w == null ? t : t - w.T0 <= w.T1 - t ? w.T0 : w.T1;
    }

    /// <summary>The live demos of the recording as master-time spans, longest operations first.</summary>
    public static List<(Interval Span, double Active)> Spans(ScreenContext ctx, SourceAsset screen, SourceAsset master, Transcript tr, PresetDemo cfg, double masterDuration)
    {
        var active = ActiveIn(ctx, screen, master);
        var cells = new List<double>();   // start of each active cell
        double limit = Math.Min(masterDuration, screen.Media.Duration - screen.CameraTime(0, master.Id));
        for (double m = 0; m < limit - 1e-6; m += Step)
            if (screen.CameraTime(m, master.Id) >= -0.01 && active(m, Math.Min(limit, m + Step))) cells.Add(m);
        // operations closer than MinLiveGapSec are one cluster; a cluster needs enough activity to be a demo
        var clusters = new List<(double T0, double T1, int N)>();
        foreach (var m in cells)
        {
            if (clusters.Count > 0 && m - clusters[^1].T1 <= cfg.MinLiveGapSec) clusters[^1] = (clusters[^1].T0, m + Step, clusters[^1].N + 1);
            else clusters.Add((m, m + Step, 1));
        }
        clusters = clusters.Where(c => c.N >= MinActiveCells).ToList();
        var groups = new List<(double T0, double T1, int N)>();
        foreach (var c in clusters)
        {
            // far apart operations are one demo when nothing is said in between (a long build, an install); talking in between means two demos
            double gap = groups.Count > 0 ? c.T0 - groups[^1].T1 : 0;
            double spoken = groups.Count > 0 ? tr.Words.Where(w => w.T1 > groups[^1].T1 && w.T0 < c.T0).Sum(w => Math.Min(c.T0, w.T1) - Math.Max(groups[^1].T1, w.T0)) : 0;
            if (groups.Count > 0 && (gap <= SplitGapSec || spoken < MaxWaitSpeechShare * gap)) groups[^1] = (groups[^1].T0, c.T1, groups[^1].N + c.N);
            else groups.Add(c);
        }
        var res = new List<(Interval, double)>();
        foreach (var g in groups)
        {
            double a = Snap(tr, Math.Max(0, g.T0 - cfg.LeadSec)), b = Snap(tr, Math.Min(limit, g.T1 + cfg.TailSec));
            if (b - a >= 5) res.Add((new Interval(Math.Round(a, 3), Math.Round(b, 3)), g.N * Step));
        }
        return res;
    }

    /// <summary>Plays-live and plays-fast runs of a span (master time). The calm start (overview) and end (summary) always play live.</summary>
    public static Analysis Analyze(Interval span, ScreenContext ctx, SourceAsset screen, SourceAsset master, Transcript tr, PresetDemo cfg, double maxFactor)
    {
        var active = ActiveIn(ctx, screen, master);
        var cells = new List<(double M0, double M1, bool Speech, bool Active)>();
        for (double m = span.T0; m < span.T1 - 1e-6; m += Step)
        {
            double b = Math.Min(span.T1, m + Step);
            cells.Add((m, b, SpeechIn(tr, m, b), active(m, b)));
        }
        if (cells.Count == 0) return new Analysis([], span.T0, span.T0, 0, 0);
        var ops = cells.Where(c => c.Active).ToList();
        // the first and last real operation: a lone twitch of the pointer before or after does not count
        bool Sustained(int i) => ops.Count(o => Math.Abs(o.M0 - ops[i].M0) <= cfg.MinLiveGapSec) >= MinActiveCells;
        int fi = Enumerable.Range(0, ops.Count).Where(Sustained).DefaultIfEmpty(-1).First(), li = Enumerable.Range(0, ops.Count).Where(Sustained).DefaultIfEmpty(-1).Last();
        double first = fi >= 0 ? ops[fi].M0 : span.T0, last = li >= 0 ? ops[li].M1 : span.T1;
        // a word's neighbours are live too (breathing room); the calm start belongs to the overview and the calm end to the summary, so neither is skipped over
        var live = new bool[cells.Count];
        for (int i = 0; i < cells.Count; i++)
        {
            bool near = cells[i].Speech || i > 0 && cells[i - 1].Speech || i + 1 < cells.Count && cells[i + 1].Speech;
            live[i] = near || cells[i].M1 <= first + 1e-6 || cells[i].M0 >= last - 1e-6;
        }
        // silent operations: a short burst is the demo itself (it stays live, with a moment before and after); only a long stretch of them is sped up
        int need = (int)Math.Ceiling(cfg.FastActiveMinSec / Step);
        for (int i = 0; i < cells.Count;)
        {
            if (live[i] || !cells[i].Active) { i++; continue; }
            int j = i, lastActive = i;
            while (j < cells.Count && !live[j] && j - lastActive <= (int)(2 / Step)) { if (cells[j].Active) lastActive = j; j++; }
            if (lastActive - i + 1 < need)
                for (int k = Math.Max(0, i - 1); k <= Math.Min(cells.Count - 1, lastActive + (int)(1 / Step)); k++) live[k] = true;
            i = lastActive + 1;
        }
        var raw = new List<(double M0, double M1, bool Live, int Active)>();
        for (int i = 0; i < cells.Count; i++)
        {
            int a = cells[i].Active ? 1 : 0;
            if (raw.Count > 0 && raw[^1].Live == live[i]) raw[^1] = (raw[^1].M0, cells[i].M1, live[i], raw[^1].Active + a);
            else raw.Add((cells[i].M0, cells[i].M1, live[i], a));
        }
        var runs = new List<Run>();
        double fastSrc = 0;
        foreach (var r in raw)
        {
            double len = r.M1 - r.M0;
            // a wait (the screen hardly changes) plays fast from FastMinSec on; silent typing or clicking is the demo itself and only a long stretch of it is sped up
            double needed = r.Active * Step > 0.2 * len ? cfg.FastActiveMinSec : cfg.FastMinSec;
            if (r.Live || len < needed) { Append(runs, new Run(r.M0, r.M1, false, 1)); continue; }
            double factor = Math.Round(Math.Clamp(len / cfg.FastOutMinSec, 2, maxFactor) * 2) / 2;
            fastSrc += len;
            runs.Add(new Run(r.M0, r.M1, true, factor));
        }
        return new Analysis(runs, first, last, ops.Count * Step, fastSrc);
    }

    static void Append(List<Run> runs, Run r)
    {
        if (runs.Count > 0 && !runs[^1].Fast && Math.Abs(runs[^1].M1 - r.M0) < 1e-6) runs[^1] = runs[^1] with { M1 = r.M1 };
        else runs.Add(r);
    }

    /// <summary>The span as it will be edited: with the fast-forward as strong as the preset allows when the first try is longer than the template.</summary>
    public static Analysis Fit(Interval span, ScreenContext ctx, SourceAsset screen, SourceAsset master, Transcript tr, Preset p)
    {
        var cfg = p.Demo ?? new PresetDemo();
        var a = Analyze(span, ctx, screen, master, tr, cfg, cfg.MaxFactor);
        for (double f = cfg.MaxFactor * 2; a.OutLength > p.Target.Max && f <= 32; f *= 2) a = Analyze(span, ctx, screen, master, tr, cfg, f);
        return a;
    }

    // ---- candidates --------------------------------------------------------------------------------------------------------

    public static List<Candidate> Candidates(ScreenContext ctx, SourceAsset screen, SourceAsset master, Transcript tr, Preset p, int count = 3)
    {
        var cfg = p.Demo ?? new PresetDemo();
        var res = new List<Candidate>();
        foreach (var (span, activeSec) in Spans(ctx, screen, master, tr, cfg, master.Media.Duration))
        {
            var an = Fit(span, ctx, screen, master, tr, p);
            if (an.Runs.Count == 0) continue;
            string reason = $"ライブデモ {span.Length:0}秒（操作 {activeSec:0}秒"
                + (an.FastSourceSec > 0 ? $"、待ち時間 {an.FastSourceSec:0}秒を早送りして {an.OutLength:0}秒" : "") + "）";
            res.Add(new Candidate
            {
                Id = $"d{res.Count + 1}", Segments = [span], Source = "demo", Reason = reason,
                Scores = new Scores { Signal = Math.Round(activeSec, 1), Final = Math.Round(activeSec + Math.Min(5, tr.Words.Count(w => w.T0 >= span.T0 && w.T1 <= span.T1) / 40.0), 2) },
            });
        }
        return res.OrderByDescending(c => c.Scores.Final).Take(count).Select((c, i) => c with { Rank = i + 1 }).ToList();
    }

    // ---- plan --------------------------------------------------------------------------------------------------------------

    public static (List<Clip> Clips, DemoInfo Demo) Plan(Interval span, ScreenContext ctx, Transcript tr, IReadOnlyList<SourceAsset> assets, SourceAsset master,
        Preset p, Canvas canvas, string headline, List<string> notes)
    {
        var cfg = p.Demo ?? new PresetDemo();
        var screen = assets.FirstOrDefault(a => a.Id == ctx.ScreenAssetId) ?? throw new PlanException("E-SCR-NOSCREEN", "画面収録の素材が見つかりません。");
        var an = Fit(span, ctx, screen, master, tr, p);
        if (an.Runs.Count == 0) throw new PlanException("E-SOL-INFEASIBLE", "ライブデモの区間が見つかりませんでした");
        var lay = ScreenLayout.For(canvas, p);
        var reframe = new ReframeSpec { Mode = "screen", BoxY = lay.BoxY, BoxH = lay.BoxH };
        var clips = an.Runs.Select((r, i) =>
        {
            double s0 = screen.CameraTime(r.M0, master.Id);
            return new Clip
            {
                ClipId = $"c{i + 1}", AssetId = screen.Id, SrcIn = Math.Round(s0, 3), SrcOut = Math.Round(s0 + (r.M1 - r.M0), 3), AudioIn = Math.Round(r.M0, 3),
                Speed = r.Fast ? r.Factor : 1, Reframe = reframe,
            };
        }).ToList();

        double total = an.OutLength;
        double Out(double m)
        {
            double t = 0;
            foreach (var r in an.Runs)
            {
                if (m >= r.M1) { t += r.Length; continue; }
                if (m > r.M0) t += (m - r.M0) / (r.Fast ? r.Factor : 1);
                break;
            }
            return t;
        }
        var fast = an.Runs.Where(r => r.Fast).Select(r => new DemoFast(Math.Round(Out(r.M0), 3), Math.Round(Out(r.M1), 3), r.Factor)).ToList();
        var starts = StepStarts(an, tr, ctx, screen, master, span, cfg, Out, total);
        var steps = new List<DemoStep>();
        for (int i = 0; i < starts.Count; i++)
            steps.Add(new DemoStep(i + 1, Math.Round(starts[i].Out, 3), Math.Round(i + 1 < starts.Count ? starts[i + 1].Out : total, 3), starts[i].Title));
        double overview = total >= 15 ? Math.Round(Math.Clamp(Out(an.FirstOp), MinOverviewSec, MaxOverviewSec), 3) : 0;
        double summaryLen = Math.Clamp(total - Out(an.LastOp), MinSummarySec, MaxSummarySec);
        double summary = total >= 15 && total - summaryLen > overview + 3 ? Math.Round(total - summaryLen, 3) : total;
        var frames = Frames(an, ctx, screen, master, canvas, lay, Out, overview, summary);
        var demo = new DemoInfo { Title = headline, Steps = steps, Fast = fast, Frames = frames, OverviewEnd = overview, SummaryStart = summary };
        notes.Add($"ライブデモ {span.Length:0.#}秒を {total:0.#}秒に編集（操作 {an.ActiveSec:0.#}秒"
            + (fast.Count > 0 ? $"、待ち時間 {fast.Count} か所を最大 {fast.Max(f => f.Factor):0.#} 倍速" : "") + $"、STEP {steps.Count}、操作枠 {frames.Count}）");
        if (steps.Count < 2) notes.Add("STEP の区切りになる発話や待ち時間が見つからなかったため、STEP は 1 つです");
        return (clips, demo);
    }

    // ---- steps -------------------------------------------------------------------------------------------------------------

    sealed record Start(double Out, string Title, int Strength);

    static List<Start> StepStarts(Analysis an, Transcript tr, ScreenContext ctx, SourceAsset screen, SourceAsset master, Interval span, PresetDemo cfg,
        Func<double, double> Out, double total)
    {
        var inside = tr.Sentences.Where(s => s.T0 >= span.T0 - 1e-6 && s.T0 < span.T1 && s.Text.Trim().Length > 0).OrderBy(s => s.T0).ToList();
        string TitleAt(double m, double within)
        {
            var s = inside.FirstOrDefault(x => x.T0 >= m - 0.2 && x.T0 <= m + within);
            return s == null ? "" : Titleize(s.Text, tr.Language);
        }
        bool GlobalBefore(double m) =>
            ScreenActivity.Between(ctx.Activity, screen.CameraTime(m, master.Id) - 3, screen.CameraTime(m, master.Id)).Any(x => x.Active && x.Global);
        var cand = new List<Start>();
        foreach (var s in inside)
        {
            int strength = StartsWithCue(s.Text) ? 3 : an.Runs.Any(r => r.Fast && s.T0 - r.M1 is >= -0.3 and <= 2.0) ? 2 : GlobalBefore(s.T0) ? 1 : 0;
            if (strength > 0) cand.Add(new Start(Out(s.T0), Titleize(s.Text, tr.Language), strength));
        }
        foreach (var r in an.Runs.Where(r => r.Fast && r.M1 < span.T1 - 3))
            if (!cand.Any(c => Math.Abs(c.Out - Out(r.M1)) < 2.0)) cand.Add(new Start(Out(r.M1), TitleAt(r.M1, 6), 2));
        // the first step starts with the demo
        var first = new Start(0, inside.Count > 0 ? TitleAt(Math.Max(span.T0, an.FirstOp - cfg.LeadSec), cfg.LeadSec + 8) : "", 4);
        var picked = new List<Start> { first };
        double tail = Math.Max(cfg.MinStepSec * 0.6, 4);
        for (int level = 3; level >= 1; level--)
            foreach (var c in cand.Where(c => c.Strength == level).OrderBy(c => c.Out))
                if (picked.Count < cfg.MaxSteps && c.Out >= cfg.MinStepSec * 0.5 && total - c.Out >= tail
                    && picked.All(x => Math.Abs(x.Out - c.Out) >= cfg.MinStepSec)) picked.Add(c);
        return picked.OrderBy(x => x.Out).ToList();
    }

    static bool StartsWithCue(string text)
    {
        var t = text.TrimStart('　', ' ', '「', '“', '"');
        return Cues.Any(c => t.StartsWith(c, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>A short step name from the sentence that opens the step: the opening connective and filler go, the first clause stays.</summary>
    public static string Titleize(string sentence, string language)
    {
        var t = sentence.Trim().TrimStart('　', ' ', '「', '“', '"');
        bool again = true;
        while (again)
        {
            again = false;
            foreach (var c in Cues.OrderByDescending(c => c.Length))
                if (t.StartsWith(c, StringComparison.OrdinalIgnoreCase) && t.Length > c.Length)
                {
                    t = t[c.Length..].TrimStart('、', ',', '，', ' ', '　', ':', '：', 'は', 'に');
                    again = true; break;
                }
        }
        bool cjk = language is "ja-JP" or "zh-CN" or "ko-KR" && !t.Any(char.IsWhiteSpace) || language is "ja-JP" or "zh-CN";
        int max = cjk ? 20 : 44;
        var clause = t.Split(['、', '。', ',', '，', '.', '！', '？', '!', '?'], StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
        string title = clause.Count == 0 ? "" : clause[0];
        if (title.Length < 4 && clause.Count > 1) title = title + (cjk ? "" : " ") + clause[1];
        if (title.Length > max)
        {
            title = title[..max];
            if (!cjk) { int sp = title.LastIndexOf(' '); if (sp > max / 2) title = title[..sp]; }
        }
        return title.Trim();
    }

    // ---- operation frames --------------------------------------------------------------------------------------------------

    sealed record Box(double X0, double Y0, double X1, double Y1)
    {
        public double Area => Math.Max(0, X1 - X0) * Math.Max(0, Y1 - Y0);
        public Box Union(Box o) => new(Math.Min(X0, o.X0), Math.Min(Y0, o.Y0), Math.Max(X1, o.X1), Math.Max(Y1, o.Y1));
    }

    const double FrameHoldSec = 0.8, FrameMinSec = 1.0, FrameJoinGapSec = 1.0, MinBoxW = 0.07, MinBoxH = 0.06, FramePad = 0.012;
    /// <summary>A frame may grow freely up to this share of the screen (typing a line grows it character by character); a steady frame reads better than a jumping one.</summary>
    const double MaxSmallFrameArea = 0.12;

    /// <summary>
    /// Where the picture changed, as a rectangle on the canvas. Changes over most of the screen (a slide change, a window switch) say when, not where,
    /// so they get no frame. Nearby changes share a frame until it would grow to more than 2.5 times the larger of its parts.
    /// </summary>
    static List<DemoFrame> Frames(Analysis an, ScreenContext ctx, SourceAsset screen, SourceAsset master, Canvas canvas, ScreenLayout lay, Func<double, double> Out,
        double overviewEnd, double summaryStart)
    {
        int sw = screen.Media.Width, sh = screen.Media.Height;
        if (sw <= 0 || sh <= 0) return [];
        double scale = Math.Min((double)canvas.Width / sw, (double)lay.BoxH / sh);
        double dx = (canvas.Width - sw * scale) / 2, dy = lay.BoxY + (lay.BoxH - sh * scale) / 2;
        var parts = new List<(double T0, double T1, Box Box)>();
        foreach (var r in an.Runs.Where(r => !r.Fast))
            for (double m = r.M0; m < r.M1 - 1e-6; m += Step)
            {
                double b = Math.Min(r.M1, m + Step);
                double s0 = screen.CameraTime(m, master.Id), s1 = screen.CameraTime(b, master.Id);
                var boxes = ScreenActivity.Between(ctx.Activity, s0, s1).Where(x => x.Active && !x.Global && x.X1 > x.X0 && x.Y1 > x.Y0)
                    .Select(x => new Box(x.X0, x.Y0, x.X1, x.Y1)).ToList();
                if (boxes.Count == 0) continue;
                parts.Add((Out(m), Out(b), boxes.Aggregate((x, y) => x.Union(y))));
            }
        var groups = new List<(double T0, double T1, Box Box, double Largest)>();
        foreach (var p in parts)
        {
            if (groups.Count > 0)
            {
                var g = groups[^1];
                var u = g.Box.Union(p.Box);
                double largest = Math.Max(g.Largest, p.Box.Area);
                if (p.T0 - g.T1 <= FrameJoinGapSec && u.Area <= Math.Max(largest * 2.5, MaxSmallFrameArea))
                {
                    groups[^1] = (g.T0, p.T1, u, largest);
                    continue;
                }
            }
            groups.Add((p.T0, p.T1, p.Box, p.Box.Area));
        }
        var res = new List<DemoFrame>();
        double total = an.OutLength;
        foreach (var g in groups)
        {
            double t0 = Math.Max(g.T0, overviewEnd), t1 = Math.Min(Math.Min(g.T1 + FrameHoldSec, total), summaryStart);
            if (t1 - t0 < FrameMinSec) t1 = Math.Min(t0 + FrameMinSec, Math.Min(total, summaryStart));
            if (t1 - t0 < FrameMinSec - 1e-6) continue;
            var b = g.Box;
            double w = Math.Max(b.X1 - b.X0 + 2 * FramePad, MinBoxW), h = Math.Max(b.Y1 - b.Y0 + 2 * FramePad, MinBoxH);
            double cx = (b.X0 + b.X1) / 2, cy = (b.Y0 + b.Y1) / 2;
            double x0 = Math.Clamp(cx - w / 2, 0, 1 - Math.Min(w, 1)), y0 = Math.Clamp(cy - h / 2, 0, 1 - Math.Min(h, 1));
            int X = (int)Math.Round(dx + x0 * sw * scale) & ~1, Y = (int)Math.Round(dy + y0 * sh * scale) & ~1;
            int W = (int)Math.Round(Math.Min(w, 1) * sw * scale) & ~1, H = (int)Math.Round(Math.Min(h, 1) * sh * scale) & ~1;
            res.Add(new DemoFrame(Math.Round(t0, 3), Math.Round(t1, 3), X, Y, W, H));
        }
        // frames never overlap in time: a frame ends where the next begins
        for (int i = 0; i + 1 < res.Count; i++)
            if (res[i].End > res[i + 1].Start) res[i] = res[i] with { End = res[i + 1].Start };
        return res.Where(f => f.End - f.Start >= 0.3 && f.W >= 8 && f.H >= 8).ToList();
    }
}
