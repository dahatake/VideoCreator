using System.Globalization;
using VideoCreator.Faces;
using VideoCreator.Media;
using VideoCreator.Models;
using VideoCreator.Planning;
using VideoCreator.Presets;
using VideoCreator.Qa;
using VideoCreator.Rendering;

namespace VideoCreator.Tests;

/// <summary>
/// P14 demo video: the live demo is cut out of a screen recording, waits play fast, and the overview / STEP strip / operation frame / fast-forward badge / summary
/// are drawn. Checked on a synthetic recording whose typing times are known, and on the pixels libass draws into the rendered file.
/// </summary>
public class DemoTemplateTests : IAsyncLifetime
{
    static readonly CultureInfo IC = CultureInfo.InvariantCulture;
    readonly string _dir = Path.Combine(Path.GetTempPath(), "vc-demo-" + Guid.NewGuid().ToString("N")[..8]);
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    static Preset P14 => Fixtures.Presets["P14"];
    FFmpeg Ff => Fixtures.Ff ?? throw new InvalidOperationException("run scripts/get-tools.ps1");
    static string F(double x) => x.ToString("0.###", IC);
    string P(string name) => Path.Combine(_dir, name);

    public ValueTask InitializeAsync() { Directory.CreateDirectory(_dir); return ValueTask.CompletedTask; }
    public ValueTask DisposeAsync() { try { Directory.Delete(_dir, true); } catch { } return ValueTask.CompletedTask; }

    // Operations: someone types in the top right at 10–26 s and 60–70 s; the screen is still in between (a build runs). Talk: an intro, then one sentence per step.
    const double Dur = 90;
    static readonly (double T0, double T1, string Text)[] Talk =
    [
        (1, 4, "こんにちは今日はデモをします"), (11, 14, "まず設定画面を開きます"), (20, 24, "次にボタンを押します"), (62, 66, "最後に保存します"), (80, 83, "ご視聴ありがとうございました"),
    ];

    static Transcript Tr()
    {
        var words = new List<Word>(); var sentences = new List<Sentence>();
        foreach (var (t0, t1, text) in Talk)
        {
            int first = words.Count;
            for (int k = 0; k < 3; k++) words.Add(new Word($"w{words.Count}", t0 + (t1 - t0) * k / 3, t0 + (t1 - t0) * (k + 1) / 3, text, 0));
            sentences.Add(new Sentence(sentences.Count, t0, t1, text, 0, first, words.Count - 1));
        }
        return new Transcript { Provider = "test", Duration = Dur, Words = words, Sentences = sentences };
    }

    static ActivitySample Act(double t, double x0, double y0, double x1, double y1) => new(t, 0.001, x0, y0, x1, y1);

    /// <summary>The 2 fps activity of the synthetic recording without rendering it: typing boxes at the top right.</summary>
    static List<ActivitySample> Activity(params (double From, double To)[] typing)
    {
        var res = new List<ActivitySample>();
        for (double t = 0.5; t <= Dur; t += 0.5)
        {
            bool on = typing.Any(r => t >= r.From && t <= r.To);
            res.Add(on ? Act(t, 0.68, 0.16, 0.92, 0.32) : new ActivitySample(t, 0, 0, 0, 0, 0));
        }
        return res;
    }

    static SourceAsset Screen() => new()
    {
        Id = "a1", ProjectId = "p", Path = "screen.mp4", Sha256 = "x", Role = AssetRole.Screen,
        Media = new MediaInfo { Duration = Dur, Width = 1920, Height = 1080, Fps = 30, AudioChannels = 1 },
    };

    [Fact]
    public void Demo_preset_is_a_landscape_demo_planner()
    {
        Assert.Equal("demo", P14.Planner);
        Assert.Equal("16:9", P14.Target.Aspect);
        Assert.NotNull(P14.Demo);
        Assert.Throws<PresetValidationException>(() => PresetStore.Validate(P14 with { Demo = null }));
    }

    [Fact] // the talk before the first operation and after the last one is not part of the demo
    public void Live_demo_is_cut_out_of_the_recording()
    {
        var scr = Screen(); var ctx = new ScreenContext("a1", null, Activity((10, 26), (60, 70)));
        var spans = DemoPlanner.Spans(ctx, scr, scr, Tr(), P14.Demo!, Dur);
        var span = Assert.Single(spans).Span;
        Assert.InRange(span.T0, 5.5, 10);     // 4 s before the first operation, moved out of the intro sentence if it would end inside a word
        Assert.InRange(span.T1, 74, 80);      // 6 s after the last one; the outro ("ありがとう") stays out
        Assert.True(span.T0 > 4 && span.T1 < 80);
    }

    [Fact] // two demos far apart are two candidates; a lone cursor twitch is not a demo
    public void Distant_demos_are_separate_candidates_and_a_twitch_is_ignored()
    {
        var scr = Screen();
        var act = Activity((5, 20), (68, 82));
        act[(int)(40 / 0.5)] = Act(40.5, 0.1, 0.1, 0.12, 0.12);      // one stray step at 40 s
        var tr = Tr();
        for (int t = 22; t < 66; t++) tr.Words.Add(new Word($"c{t}", t, t + 0.9, "雑談", 0));   // talking in between: a break, not a wait
        var spans = DemoPlanner.Spans(new ScreenContext("a1", null, act), scr, scr, tr, P14.Demo!, Dur);
        Assert.Equal(2, spans.Count);
        Assert.All(spans, s => Assert.True(s.Span.Length >= 15));
        var cands = DemoPlanner.Candidates(new ScreenContext("a1", null, act), scr, scr, tr, P14);
        Assert.Equal([1, 2], cands.Select(c => c.Rank));
    }

    [Fact] // silent waits are fast-forwarded, speech never is; steps, frames, overview and summary follow from the narration and the changes
    public void Plan_fast_forwards_waits_and_names_the_steps()
    {
        var scr = Screen(); var tr = Tr(); var ctx = new ScreenContext("a1", null, Activity((10, 26), (60, 70)));
        var span = DemoPlanner.Spans(ctx, scr, scr, tr, P14.Demo!, Dur).Single().Span;
        var notes = new List<string>();
        var (clips, demo) = DemoPlanner.Plan(span, ctx, tr, [scr], scr, P14, Canvas.Landscape(), "", notes);

        // timeline: contiguous in the recording, one fast stretch over the wait
        var fast = Assert.Single(clips, c => c.Speed > 1);
        Assert.InRange(fast.Speed, 2, P14.Demo!.MaxFactor);
        Assert.InRange(fast.SrcIn, 26, 33);
        Assert.InRange(fast.SrcOut, 55, 60.5);
        for (int i = 1; i < clips.Count; i++) Assert.Equal(clips[i - 1].SrcOut, clips[i].SrcIn, 2);
        Assert.Equal(span.Length, clips.Sum(c => c.SrcOut - c.SrcIn), 2);
        Assert.All(clips, c => Assert.Equal("screen", c.Reframe.Mode));
        // no cut inside a word (H-06) and nothing said is sped up
        foreach (var c in clips)
        {
            Assert.DoesNotContain(tr.Words, w => c.MasterIn - w.T0 > 0.15 && w.T1 - c.MasterIn > 0.15);
            if (c.Speed > 1) Assert.DoesNotContain(tr.Words, w => w.T1 > c.MasterIn && w.T0 < c.MasterOut);
        }
        double total = clips.Sum(c => c.Length);
        Assert.Equal(total, demo.Fast.Sum(f => f.End - f.Start) + clips.Where(c => c.Speed == 1).Sum(c => c.Length), 2);
        Assert.Equal(fast.Speed, Assert.Single(demo.Fast).Factor);

        // steps: the first starts the demo; "次に" and "最後に" start the next ones; titles are what was said, without the connective
        Assert.Equal(0, demo.Steps[0].Start);
        Assert.True(demo.Steps.Count >= 3, string.Join(" | ", demo.Steps.Select(s => $"{s.Start:F1} {s.Title}")));
        Assert.Contains(demo.Steps, s => s.Title.StartsWith("ボタンを押します"));
        Assert.Contains(demo.Steps, s => s.Title.StartsWith("保存します"));
        Assert.All(demo.Steps, s => Assert.DoesNotMatch("^(まず|次に|最後に)", s.Title));
        Assert.Equal(total, demo.Steps[^1].End, 2);
        for (int i = 1; i < demo.Steps.Count; i++)
        {
            Assert.Equal(demo.Steps[i - 1].End, demo.Steps[i].Start, 3);
            Assert.True(demo.Steps[i].Start - demo.Steps[i - 1].Start >= P14.Demo.MinStepSec - 0.01);
        }

        // overview over the calm start, summary over the calm end, neither over the operations
        Assert.InRange(demo.OverviewEnd, DemoPlanner.MinOverviewSec, DemoPlanner.MaxOverviewSec);
        Assert.InRange(total - demo.SummaryStart, DemoPlanner.MinSummarySec, DemoPlanner.MaxSummarySec);
        // operation frames sit around the typing (top right of the 1920×1080 canvas) and never cover the overview or the summary
        Assert.NotEmpty(demo.Frames);
        Assert.All(demo.Frames, f =>
        {
            Assert.InRange(f.X, 1250, 1400); Assert.InRange(f.Y, 140, 200);
            Assert.True(f.X + f.W <= 1920 && f.Y + f.H <= 1080 && f.W >= 100);
            Assert.True(f.Start >= demo.OverviewEnd - 1e-6 && f.End <= demo.SummaryStart + 1e-6);
        });
        Assert.DoesNotContain(demo.Frames, f => demo.Fast.Any(x => f.Start < x.End && f.End > x.Start));
        Assert.Contains(notes, n => n.Contains("倍速"));
    }

    [Fact] // a window switch / slide change (most of the screen) says when, not where: it gets no frame
    public void Changes_over_most_of_the_screen_get_no_operation_frame()
    {
        var scr = Screen();
        var act = Activity();
        for (double t = 10; t <= 24; t += 0.5) act[(int)(t / 0.5) - 1] = Act(t, 0.02, 0.02, 0.98, 0.98);
        var ctx = new ScreenContext("a1", null, act);
        var span = new Interval(6, 30);
        var (_, demo) = DemoPlanner.Plan(span, ctx, Tr(), [scr], scr, P14, Canvas.Landscape(), "", []);
        Assert.Empty(demo.Frames);
    }

    [Fact] // a demo too long for the template is fast-forwarded harder, up to 32×, to fit it
    public void Long_waits_are_compressed_to_fit_the_template()
    {
        var scr = Screen() with { Media = new MediaInfo { Duration = 1600, Width = 1920, Height = 1080, Fps = 30, AudioChannels = 1 } };
        var act = new List<ActivitySample>();
        for (double t = 0.5; t <= 1600; t += 0.5)
            act.Add(t is >= 10 and <= 40 or >= 1500 and <= 1520 ? Act(t, 0.7, 0.2, 0.9, 0.3) : new ActivitySample(t, 0, 0, 0, 0, 0));
        var ctx = new ScreenContext("a1", null, act);
        var tr = new Transcript { Provider = "t", Duration = 1600 };
        var span = DemoPlanner.Spans(ctx, scr, scr, tr, P14.Demo!, 1600).Single().Span;
        var (clips, demo) = DemoPlanner.Plan(span, ctx, tr, [scr], scr, P14, Canvas.Landscape(), "", []);
        Assert.True(clips.Sum(c => c.Length) <= P14.Target.Max, $"{clips.Sum(c => c.Length):F1}s");
        Assert.True(demo.Fast.Single().Factor > P14.Demo!.MaxFactor);
    }

    [Theory]
    [InlineData("まず、設定画面を開きます。", "ja-JP", "設定画面を開きます")]
    [InlineData("それでは次に、ボタンを押して保存します", "ja-JP", "ボタンを押して保存します")]
    [InlineData("Next, click the Save button to store the file.", "en-US", "click the Save button to store the file")]
    [InlineData("最後に", "ja-JP", "最後に")]
    public void Step_titles_drop_the_opening_connective(string sentence, string language, string expected) =>
        Assert.Equal(expected, DemoPlanner.Titleize(sentence, language));

    [Fact] // the whole planner path: the preset dispatches to the demo planner and the plan carries the demo's overlays; the ASS has every element
    public async Task Plan_builder_dispatches_and_the_overlays_reach_the_subtitle_file()
    {
        var scr = Screen(); var tr = Tr(); var ctx = new ScreenContext("a1", null, Activity((10, 26), (60, 70)));
        var span = DemoPlanner.Spans(ctx, scr, scr, tr, P14.Demo!, Dur).Single().Span;
        var cand = DemoPlanner.Candidates(ctx, scr, scr, tr, P14).Single();
        Assert.Equal(span, cand.Segments.Single());
        var job = new Job { Id = "j", ProjectId = "p", PresetIds = ["P14"], Options = new JobOptions { Bgm = "none" } };
        var (plan, _) = await PlanBuilder.BuildAsync(new PlanRequest(cand, tr, Fixtures.Signals(tr), P14, [scr], scr, "p", job, new Dictionary<string, List<FaceSample>>(), null, null, Screen: ctx), Ct);
        Assert.NotNull(plan.Demo);
        Assert.True(plan.Canvas.IsLandscape);
        Assert.Equal(plan.Duration, plan.Timeline.Sum(c => c.Length), 3);
        var ass = AssWriter.Write(plan, P14);
        Assert.Contains($"STEP 1/{plan.Demo!.Steps.Count}", ass);
        Assert.Contains("早送り ×", ass);
        Assert.Contains("デモの流れ", ass);
        Assert.Contains("まとめ", ass);
        Assert.Contains(@"\3c&H00C0FF&", ass);       // the operation frame
        // the overlays are not telops: nothing to approve, nothing the QA treats as speech
        Assert.All(plan.Telops, t => Assert.NotEqual(TelopType.Headline, t.Type));
        // without a screen analysis the plan cannot be made (and says so)
        await Assert.ThrowsAsync<PlanException>(() => PlanBuilder.BuildAsync(new PlanRequest(cand, tr, Fixtures.Signals(tr), P14, [scr], scr, "p", job, new Dictionary<string, List<FaceSample>>(), null, null), Ct));
    }

    // ---- the pixels ----------------------------------------------------------------------------------------------------------

    async Task<string> RecordingAsync()
    {
        // light-grey desktop; a black "character" every 0.5 s at the top right while typing; room tone under it
        var chars = new List<string>();
        foreach (var (from, to) in new[] { (10.0, 26.0), (60.0, 70.0) })
            for (int k = 0; k < (int)((to - from) / 0.5); k++)
                chars.Add($"drawbox=x={1300 + (k % 16) * 30}:y={170 + (k / 16) * 60}:w=24:h=40:color=black:t=fill:enable='between(t,{F(from + k * 0.5)},{F(to + 0.2)})'");
        var file = P("demo-screen.mp4");
        await Ff.RunFfmpegCheckedAsync(["-hide_banner", "-loglevel", "error", "-nostdin", "-y", "-f", "lavfi", "-i", $"color=c=0xE0E0E0:s=1920x1080:r=30:d={F(Dur)}",
            "-f", "lavfi", "-i", $"anoisesrc=c=pink:r=48000:d={F(Dur)}:seed=5,volume=0.05", "-vf", string.Join(",", chars), "-map", "0:v", "-map", "1:a", "-ac", "1",
            "-c:v", "libx264", "-preset", "ultrafast", "-g", "30", "-c:a", "aac", file], Ct);
        return file;
    }

    [Fact] // AT: analyse a real recording, plan, render; measure what is drawn (frame, badge, strip, overview) and the length of the file
    public async Task The_rendered_demo_shows_the_overview_steps_frame_badge_and_summary()
    {
        var file = await RecordingAsync();
        var an = await ScreenActivity.AnalyzeAsync(Ff, file, P("act.json"), Ct);
        var scr = Screen() with { Path = file };
        var tr = Tr(); var ctx = new ScreenContext("a1", null, an.Samples, an.Details);
        var cand = DemoPlanner.Candidates(ctx, scr, scr, tr, P14).First();
        var job = new Job { Id = "j", ProjectId = "p", PresetIds = ["P14"], Options = new JobOptions { Bgm = "none" } };
        var (plan, _) = await PlanBuilder.BuildAsync(new PlanRequest(cand, tr, Fixtures.Signals(tr), P14, [scr], scr, "p", job, new Dictionary<string, List<FaceSample>>(), null, null, Screen: ctx), Ct);
        var demo = plan.Demo!;
        Assert.NotEmpty(demo.Frames);
        var outp = await new Renderer(Ff).RenderAsync(plan, P14, new Dictionary<string, SourceAsset> { ["a1"] = scr }, P("demo.mp4"), preview: true, Ct);

        const int vw = 480, vh = 270; const double sc = 1920.0 / vw;
        using var ms = new MemoryStream();
        await Ff.RunFfmpegAsync(["-hide_banner", "-loglevel", "error", "-i", outp.Path, "-vf", $"scale={vw}:{vh}:flags=area", "-r", "10", "-f", "rawvideo", "-pix_fmt", "rgb24", "-"], Ct, stdout: ms);
        var px = ms.ToArray(); int fsz = vw * vh * 3, nf = px.Length / fsz;
        Assert.InRange(nf / 10.0, plan.Duration - 0.3, plan.Duration + 0.3);
        (int R, int G, int B) At(double t, int x, int y) { int o = Math.Min(nf - 1, (int)(t * 10)) * fsz + (y * vw + x) * 3; return (px[o], px[o + 1], px[o + 2]); }
        bool Amber((int R, int G, int B) c) => c.R > 220 && c.G is > 150 and < 215 && c.B < 70;
        bool Dark((int R, int G, int B) c) => c.R < 70 && c.G < 70 && c.B < 90;
        bool AmberNear(double t, int x0, int y0, int x1, int y1)
        {
            for (int y = Math.Max(0, (int)(y0 / sc)); y <= Math.Min(vh - 1, (int)(y1 / sc)); y++)
                for (int x = Math.Max(0, (int)(x0 / sc)); x <= Math.Min(vw - 1, (int)(x1 / sc)); x++)
                    if (Amber(At(t, x, y))) return true;
            return false;
        }

        // overview: a dark panel over the calm start, with the steps in it; the summary at the end
        Assert.True(Dark(At(demo.OverviewEnd / 2 + 0.3, 380, 55)), $"overview panel at t={demo.OverviewEnd / 2 + 0.3:F1}: {At(demo.OverviewEnd / 2 + 0.3, 380, 55)}; {demo.OverviewEnd}");
        Assert.True(Dark(At(demo.SummaryStart + 1.2, 380, 55)), "summary panel");
        // the screen itself is untouched: while the frame is shown the rest of the desktop is still plain light grey
        double calm = (demo.Frames[0].Start + demo.Frames[0].End) / 2;
        Assert.True(At(calm, vw / 2, vh / 2).R > 200, $"desktop at t={calm:F1}: {At(calm, vw / 2, vh / 2)}");
        // STEP strip top left (amber label), once the overview is gone
        var step = demo.Steps.First(s => s.End - Math.Max(s.Start, demo.OverviewEnd) > 2);
        double ts = Math.Max(step.Start, demo.OverviewEnd) + 1.2;
        Assert.True(AmberNear(ts, 40, 20, 200, 80), $"STEP label at t={ts:F1}");
        // operation frame: amber on the outline of the first frame around the typing
        var fr = demo.Frames[0]; double tf = (fr.Start + fr.End) / 2;
        Assert.True(AmberNear(tf, fr.X - 8, fr.Y - 8, fr.X + fr.W + 8, fr.Y + 8) || AmberNear(tf, fr.X - 8, fr.Y + fr.H - 8, fr.X + fr.W + 8, fr.Y + fr.H + 8), $"frame outline at t={tf:F1} {fr}");
        // fast-forward badge top right: amber triangles
        var ff = demo.Fast[0]; double tb = (ff.Start + ff.End) / 2;
        Assert.True(AmberNear(tb, 1300, 20, 1900, 90), $"fast-forward badge at t={tb:F1}");
        // QA: no rule of the plan fails
        var qa = QaEngine.PlanChecks(new QaContext(plan, P14, tr, ["a1"], []));
        Assert.DoesNotContain(qa, q => q.Status == QaStatus.Fail && q.CheckId is "H-01" or "H-06" or "H-08");
    }
}
