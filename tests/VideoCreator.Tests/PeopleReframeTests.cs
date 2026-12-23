using System.Globalization;
using VideoCreator.Asr;
using VideoCreator.Faces;
using VideoCreator.Media;
using VideoCreator.Models;
using VideoCreator.Planning;
using VideoCreator.Qa;
using VideoCreator.Rendering;

namespace VideoCreator.Tests;

public class PeopleReframeTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    static FFmpeg Ff => Fixtures.Ff ?? throw new InvalidOperationException("run scripts/get-tools.ps1");
    static MediaInfo Media => Fixtures.Landscape(40) with { Width = 3840, Height = 2160 };
    static SourceAsset Asset => new() { Id = "a", ProjectId = "p", Path = "source.mp4", Sha256 = "x", Media = Media };
    static Clip Clip => new() { ClipId = "c", AssetId = "a", SrcIn = 0, SrcOut = 15, Reframe = new() { Mode = "fit" } };
    static FaceBox Left => new(0.24, 0.31, 0.05, 0.10, 0.99);
    static FaceBox Right => new(0.70, 0.30, 0.05, 0.10, 0.99);
    static List<FaceSample> Samples(double end = 15) =>
        Enumerable.Range(0, (int)(end * 2) + 1).Select(i => new FaceSample(i * 0.5, [Left, Right])).ToList();
    static Transcript Transcript => new()
    {
        Provider = AzureFastTranscriber.MaiName, Duration = 15,
        Sentences = [new(0, 2, 12, "one", 1, 0, 0), new(1, 13, 14.5, "two", 2, 1, 1)],
    };
    static SpeakerFaceMap Map => new(1, 2, Left.Cx, Right.Cx);

    static Clip Plan(List<FaceSample> samples, SpeakerFaceMap? map = null, Clip? clip = null, SourceAsset? asset = null, Transcript? transcript = null)
    {
        var face = new Dictionary<string, List<FaceSample>> { ["a"] = samples };
        var speakers = map == null ? null : new Dictionary<string, SpeakerFaceMap> { ["a"] = map };
        return Assert.Single(PeopleReframe.Apply([clip ?? Clip], [asset ?? Asset], transcript ?? Transcript, face, speakers, Canvas.Landscape(), []));
    }

    [Fact]
    public void Speaker_mapping_requires_consistent_independent_windows()
    {
        var strong = new List<SpeakerMotion>
        {
            new(0, 0.9), new(0, 0.7), new(0, 0.8), new(0, 0.6),
            new(1, -0.8), new(1, -0.7), new(1, -0.5), new(1, -0.9),
        };
        var map = Assert.IsType<SpeakerFaceMap>(SpeakerFaceAnalysis.Resolve(strong, 0.27, 0.73));
        Assert.Equal((1, 0), (map.LeftSpeaker, map.RightSpeaker));
        Assert.Null(SpeakerFaceAnalysis.Resolve(strong.Take(7).ToList(), 0.27, 0.73));
        Assert.Null(SpeakerFaceAnalysis.Resolve(strong.Select(o => o with { Contrast = Math.Abs(o.Contrast) }).ToList(), 0.27, 0.73));
        Assert.Null(SpeakerFaceAnalysis.Resolve(strong.Select((o, i) => i == 0 ? o with { Contrast = double.NaN } : o).ToList(), 0.27, 0.73));
        Assert.Null(SpeakerFaceAnalysis.Resolve([.. strong, new(3, -1)], 0.27, 0.73));
        var conflict = strong.Select((o, i) => i is 1 or 3 ? o with { Contrast = -o.Contrast } : o).ToList();
        Assert.Null(SpeakerFaceAnalysis.Resolve(conflict, 0.27, 0.73));
    }

    [Fact]
    public void Zero_is_a_speaker_only_for_mai_and_unknown_speech_breaks_a_turn()
    {
        var tr = new Transcript
        {
            Provider = AzureFastTranscriber.MaiName,
            Sentences = [new(0, 0, 2, "a", 0, 0, 0), new(1, 2.5, 6, "b", 0, 0, 0),
                         new(2, 6.2, 7, "unknown", -1, 0, 0), new(3, 7.1, 10, "c", 0, 0, 0)],
        };
        Assert.Equal([(0d, 6d), (7.1, 10d)], SpeakerFaceAnalysis.Turns(tr).Select(t => (t.T0, t.T1)).ToArray());
        Assert.Empty(SpeakerFaceAnalysis.Turns(tr with { Provider = AzureFastTranscriber.StandardName }));
    }

    [Fact]
    public void Long_turn_zooms_in_then_returns_to_a_two_person_frame()
    {
        var clip = Plan(Samples(), Map);
        var keys = Assert.IsType<List<ReframeKey>>(clip.Reframe.Motion);
        Assert.True(keys.Count >= 5);
        var wide = PeopleReframe.At(keys, 0);
        var close = PeopleReframe.At(keys, 5);
        var after = PeopleReframe.At(keys, 14);
        Assert.True(wide.Zoom > 1 && close.Zoom > wide.Zoom + 0.5);
        Assert.Equal(wide.Zoom, after.Zoom, 4);
        var canvas = Canvas.Landscape();
        var left = TelopLayout.Project(Left, clip, Media, canvas, 5);
        var right = TelopLayout.Project(Right, clip, Media, canvas, 5);
        Assert.True(left.Left >= 0 && left.Right <= canvas.Width && left.Top >= 0 && left.Bottom <= canvas.Height);
        Assert.True(right.Left > canvas.Width || right.Right < 0);
        var wideLeft = TelopLayout.Project(Left, clip, Media, canvas, 0);
        var wideRight = TelopLayout.Project(Right, clip, Media, canvas, 0);
        Assert.True(wideLeft.Left >= 0 && wideRight.Right <= canvas.Width);

        var plan = new EditPlan
        {
            EditplanId = "e", ProjectId = "p", Preset = Fixtures.Presets["P3"].Ref, Canvas = canvas,
            Timeline = [clip], Audio = new() { Master = "a" }, TelopFaces = new() { ["a"] = new(Media, Samples()) },
        };
        var obstacles = TelopLayout.Obstacles(plan, new Telop { Id = "t", Text = "text", Start = 4, End = 6 }, out bool known);
        Assert.True(known);
        var visible = Assert.Single(obstacles);
        Assert.Equal(left.Left, visible.Left, 2);
        Assert.Equal(left.Right, visible.Right, 2);
    }

    [Fact] // three people who stay in the shot: everyone is framed together; no close-up, since a diarized speaker is only tied to a face for two people
    public void Three_people_are_framed_together_without_a_close_up()
    {
        var mid = new FaceBox(0.47, 0.32, 0.05, 0.10, 0.99);
        var trio = Samples().Select(s => s with { Boxes = [Left, mid, Right] }).ToList();
        var notes = new List<string>();
        var face = new Dictionary<string, List<FaceSample>> { ["a"] = trio };
        var clip = Assert.Single(PeopleReframe.Apply([Clip], [Asset], Transcript, face, new Dictionary<string, SpeakerFaceMap> { ["a"] = Map }, Canvas.Landscape(), notes));
        var key = Assert.Single(Assert.IsType<List<ReframeKey>>(clip.Reframe.Motion));
        Assert.True(key.Zoom > 1, $"{key}");
        var canvas = Canvas.Landscape();
        foreach (var t in new[] { 0.0, 5, 14 })
        foreach (var f in new[] { Left, mid, Right })
        {
            var r = TelopLayout.Project(f, clip, Media, canvas, t);
            Assert.True(r.Left >= 0 && r.Right <= canvas.Width && r.Top >= 0 && r.Bottom <= canvas.Height, $"{f} at {t}: {r}");
        }
        Assert.Contains(notes, n => n.Contains("話者を特定せず全員を表示"));

        var fourth = trio.Select((s, i) => i == 10 ? s with { Boxes = [.. s.Boxes, new(0.10, 0.3, 0.04, 0.08, 0.9)] } : s).ToList();
        Assert.Equal("fit", Plan(fourth, Map).Reframe.Mode);
        var sometimesTwo = trio.Select((s, i) => i % 3 == 0 ? s with { Boxes = [Left, Right] } : s).ToList();
        Assert.Equal("fit", Plan(sometimesTwo, Map).Reframe.Mode);
    }

    [Fact]
    public void Uncertain_or_ineligible_scenes_do_not_crop_a_person_out()
    {
        var group = Plan(Samples());
        Assert.Single(Assert.IsType<List<ReframeKey>>(group.Reframe.Motion));

        var missing = Samples().Where(s => s.T < 5 || s.T > 8).ToList();
        Assert.Equal("fit", Plan(missing, Map).Reframe.Mode);
        var extra = Samples();
        extra[10] = extra[10] with { Boxes = [Left, Right, new(0.46, 0.3, 0.04, 0.08, 0.9)] };
        Assert.Equal("fit", Plan(extra, Map).Reframe.Mode);
        var oneSometimesTwo = Samples().Select(s => s with { Boxes = s.T == 5 ? [Left, Right] : [Left] }).ToList();
        Assert.Equal("fit", Plan(oneSometimesTwo).Reframe.Mode);
        Assert.Equal("fit", Plan(Samples(), Map, asset: Asset with { Role = AssetRole.Screen }).Reframe.Mode);
        Assert.Equal("fit", Plan(Samples(), Map, asset: Asset with { MeetingRecording = true }).Reframe.Mode);
        Assert.Equal("fit", Plan(Samples(), Map, clip: Clip with { Role = "wide" }).Reframe.Mode);
        Assert.Equal("fit", Plan(Samples(), Map, clip: Clip with { Pip = new() { AssetId = "b" } }).Reframe.Mode);

        var lowResolution = Asset with { Media = Media with { Width = 1920, Height = 1080 } };
        var low = Plan(Samples(), Map, asset: lowResolution);
        Assert.True(low.Reframe.Motion!.Max(k => k.Zoom) <= PeopleReframe.MaxUpscale);
    }

    [Fact] // measured on a real two-person talk: every extra "face" was a hand, some held for seconds, and each one used to cancel the framing of its whole cut
    public void A_gesturing_hand_detected_as_a_face_does_not_cancel_the_framing()
    {
        var expected = Assert.Single(Plan(Samples()).Reframe.Motion!);
        var beside = new FaceBox(0.17, 0.34, 0.03, 0.06, 0.78);   // smaller, beside the left face at shoulder height
        var below = new FaceBox(0.72, 0.52, 0.05, 0.08, 0.93);    // under the right face, on the table
        var hands = Samples().Select((s, i) => i is >= 6 and < 14 ? s with { Boxes = [Left, beside, Right] } : i is 20 or 21 ? s with { Boxes = [Left, Right, below] } : s).ToList();
        var key = Assert.Single(Plan(hands).Reframe.Motion!);
        Assert.Equal(expected, key);

        // a face of the same size beside another at head height is another person, not a hand
        var neighbour = Samples().Select((s, i) => i == 10 ? s with { Boxes = [Left, new(0.34, 0.31, 0.05, 0.10, 0.9), Right] } : s).ToList();
        Assert.Equal("fit", Plan(neighbour).Reframe.Mode);

        // even shoulder to shoulder (1.2 face widths apart) and with a weaker score; only a box overlapping the face's columns is a hand
        var close = new FaceBox(0.76, 0.30, 0.05, 0.10, 0.80);
        Assert.Equal(3, PeopleReframe.WithoutHands(new(0, [Left, Right, close])).Boxes.Count);
        Assert.Equal(2, PeopleReframe.WithoutHands(new(0, [Left, Right, new(0.73, 0.31, 0.05, 0.10, 0.80)])).Boxes.Count);
        var trio = Samples().Select(s => s with { Boxes = [Left, Right, close] }).ToList();
        var clip = Plan(trio);
        var canvas = Canvas.Landscape();
        foreach (var f in new[] { Left, Right, close })
        {
            var r = TelopLayout.Project(f, clip, Media, canvas, 5);
            Assert.True(r.Left >= 0 && r.Right <= canvas.Width && r.Top >= 0 && r.Bottom <= canvas.Height, $"{f}: {r}");
        }
    }

    [Fact]
    public void A_short_cut_keeps_the_neighbouring_framing_only_when_everyone_fits()
    {
        var samples = Samples(40);
        Clip Cut(string id, double t0, double t1) => Clip with { ClipId = id, SrcIn = t0, SrcOut = t1 };
        List<Clip> Run(List<FaceSample> s, List<string> notes) => PeopleReframe.Apply(
            [Cut("a", 0, 10), Cut("b", 10.5, 11.8), Cut("c", 12, 13.2), Cut("d", 14, 30)], [Asset], Transcript,
            new Dictionary<string, List<FaceSample>> { ["a"] = s }, null, Canvas.Landscape(), notes);

        var notes = new List<string>();
        var clips = Run(samples, notes);
        Assert.All(clips, c => Assert.Equal(clips[0].Reframe.Motion![^1] with { T = 0 }, Assert.Single(c.Reframe.Motion!)));
        Assert.Contains(notes, n => n.Contains("2 カットは前後のカットの画角を引き継ぎ"));

        // someone at the frame edge during the short cut would be cut off: that cut keeps the original picture
        var edge = samples.Select(s => s.T is >= 10.5 and <= 11.8 ? s with { Boxes = [new(0.02, 0.3, 0.05, 0.10, 0.99), Right] } : s).ToList();
        var guarded = Run(edge, []);
        Assert.Equal("fit", guarded[1].Reframe.Mode);
        Assert.Equal("face", guarded[2].Reframe.Mode);
    }

    [Fact]
    public void A_split_during_a_zoom_preserves_the_easing_and_qa_seam()
    {
        var original = Plan(Samples(), Map);
        var clips = new List<Clip> { original };
        const double cut = 2.65;
        InsertPlanner.SplitAt(clips, cut);
        Assert.Equal(2, clips.Count);
        Assert.True(clips[1].Reframe.Motion![0].T < 0);
        Assert.True(QaEngine.Seamless(clips[0], clips[1]));
        for (double t = 0; t < clips[1].Length; t += 0.1)
        {
            var before = PeopleReframe.At(original.Reframe.Motion!, cut + t);
            var after = PeopleReframe.At(clips[1].Reframe.Motion!, t);
            Assert.Equal(before.X, after.X, 6);
            Assert.Equal(before.Y, after.Y, 6);
            Assert.Equal(before.Zoom, after.Zoom, 6);
        }
        var jump = clips[1] with { Reframe = clips[1].Reframe with { Motion = [new(0, 0, 0, 1)] } };
        Assert.False(QaEngine.Seamless(clips[0], jump));
    }

    [Fact]
    public void Adjacent_long_turns_do_not_cause_a_rapid_zoom_out_and_back()
    {
        var tr = Transcript with { Sentences = [new(0, 0, 6, "a", 1, 0, 0), new(1, 6.2, 6.6, "b", 2, 0, 0), new(2, 6.8, 13, "c", 1, 0, 0)] };
        var keys = Plan(Samples(), Map, transcript: tr).Reframe.Motion!;
        var wideKeys = keys.Where(k => Math.Abs(k.Zoom - keys[0].Zoom) < 1e-6).ToList();
        Assert.True(wideKeys.Count >= 3);
        Assert.True(wideKeys[2].T - wideKeys[1].T >= PeopleReframe.MinWideHoldSec);
    }

    [Fact]
    public async Task Opt_in_gates_the_landscape_planner_and_portrait_is_unchanged()
    {
        var asset = Asset;
        var tr = Fixtures.Talk;
        var candidate = new Candidate { Id = "c", Segments = [new(8.8, 40)], HookText = "1万円で帰れない", Headline = "100円だけで1万円" };
        var preset = Fixtures.Presets["P3"];
        var job = new Job { Id = "j", ProjectId = "p", PresetIds = ["P3"], Options = new() { Orientation = "landscape" } };
        var faces = new Dictionary<string, List<FaceSample>> { ["a"] = Samples(40) };
        async Task<EditPlan> Build(Job j) => (await PlanBuilder.BuildAsync(new(candidate, tr, Fixtures.Signals(tr), preset,
            [asset], asset, "p", j, faces, null, new SummarySelector()), Ct)).Plan;

        var baseline = await Build(job);
        Assert.All(baseline.Timeline, c => Assert.Null(c.Reframe.Motion));
        var focused = await Build(job with { Options = job.Options with { PeopleFocus = true } });
        Assert.Contains(focused.Timeline, c => c.Reframe.Motion is { Count: > 0 });
        var portrait = await Build(job with { Options = job.Options with { PeopleFocus = true, Orientation = "portrait" } });
        Assert.All(portrait.Timeline, c => Assert.Null(c.Reframe.Motion));
    }

    [Fact]
    public async Task Actual_ffmpeg_render_changes_the_frame_and_keeps_audio_in_sync()
    {
        string dir = Path.Combine(Path.GetTempPath(), "vc-people-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string input = Path.Combine(dir, "source.mp4"), output = Path.Combine(dir, "result.mp4");
            await Ff.RunFfmpegCheckedAsync(["-v", "error", "-y", "-f", "lavfi", "-i",
                "color=black:s=640x360:r=30:d=6,drawbox=x=80:y=120:w=80:h=80:color=red:t=fill,drawbox=x=480:y=120:w=80:h=80:color=blue:t=fill",
                "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=6",
                "-af", "volume='if(between(t,2,4),1,0)':eval=frame", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
                "-c:a", "aac", "-aac_coder", "twoloop", "-shortest", input], Ct);
            var media = new MediaInfo { Width = 640, Height = 360, Duration = 6, Fps = 30, AudioChannels = 1, AudioSampleRate = 48000, AudioCodec = "aac" };
            var asset = Asset with { Path = input, Media = media };
            var clip = Clip with { SrcOut = 6, Reframe = new() { Mode = "face", Motion = [new(0, 0, 0, 1), new(1, 0, 0, 1), new(2, 0, 40, 2), new(4, 0, 40, 2), new(5, 0, 0, 1)] } };
            var preset = Fixtures.Presets["P3"];
            var plan = new EditPlan { EditplanId = "e", ProjectId = "p", Preset = preset.Ref, Canvas = new(320, 180, 30), Timeline = [clip], Audio = new() { Master = "a", SfxEnabled = false } };
            await new Renderer(Ff).RenderAsync(plan, preset, new Dictionary<string, SourceAsset> { ["a"] = asset }, output, false, Ct);

            async Task<(int red, int blue)> Colours(double t)
            {
                using var buffer = new MemoryStream();
                var r = await Ff.RunFfmpegAsync(["-v", "error", "-ss", t.ToString(CultureInfo.InvariantCulture), "-i", output,
                    "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "rgb24", "-"], Ct, stdout: buffer);
                Assert.Equal(0, r.ExitCode);
                var bytes = buffer.ToArray(); Assert.Equal(320 * 180 * 3, bytes.Length);
                int red = 0, blue = 0;
                for (int i = 0; i < bytes.Length; i += 3)
                {
                    if (bytes[i] > 120 && bytes[i + 1] < 80 && bytes[i + 2] < 80) red++;
                    if (bytes[i + 2] > 120 && bytes[i] < 80 && bytes[i + 1] < 80) blue++;
                }
                return (red, blue);
            }
            var wide = await Colours(0.5);
            var close = await Colours(3);
            var back = await Colours(5.5);
            Assert.True(wide.red > 1200 && wide.blue > 1200, $"wide red={wide.red}, blue={wide.blue}");
            Assert.True(close.red > wide.red * 3.2 && close.blue < 20, $"wide={wide}, close={close}");
            Assert.InRange(back.red, wide.red * 0.9, wide.red * 1.1);
            Assert.InRange(back.blue, wide.blue * 0.9, wide.blue * 1.1);

            async Task<double> Rms(double t)
            {
                using var buffer = new MemoryStream();
                var r = await Ff.RunFfmpegAsync(["-v", "error", "-ss", t.ToString(CultureInfo.InvariantCulture), "-i", output, "-t", "0.4",
                    "-vn", "-ac", "1", "-ar", "8000", "-f", "s16le", "-"], Ct, stdout: buffer);
                Assert.Equal(0, r.ExitCode);
                var bytes = buffer.ToArray();
                return Math.Sqrt(Enumerable.Range(0, bytes.Length / 2).Average(i => Math.Pow(BitConverter.ToInt16(bytes, 2 * i), 2)));
            }
            Assert.True(await Rms(2.5) > 500);
            Assert.True(await Rms(0.5) < 30);
            Assert.True(await Rms(5) < 30);
            var probe = await Ff.RunProbeAsync(["-v", "error", "-show_entries", "stream=width,height,r_frame_rate:format=duration",
                "-of", "default=noprint_wrappers=1", output], Ct);
            Assert.Contains("width=320", probe.StdOut);
            Assert.Contains("height=180", probe.StdOut);
            Assert.Contains("r_frame_rate=30/1", probe.StdOut);
            Assert.InRange(double.Parse(probe.StdOut.Split('\n').Single(s => s.StartsWith("duration="))[9..], CultureInfo.InvariantCulture), 5.95, 6.05);
        }
        finally { Directory.Delete(dir, true); }
    }
}
