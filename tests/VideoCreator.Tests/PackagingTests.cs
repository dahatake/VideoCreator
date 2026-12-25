using System.Globalization;
using VideoCreator.Media;
using VideoCreator.Models;
using VideoCreator.Planning;
using VideoCreator.Pipeline;
using VideoCreator.Qa;
using VideoCreator.Rendering;
using VideoCreator.Selection;
using VideoCreator.Storage;

namespace VideoCreator.Tests;

/// <summary>Opening / closing videos and tsukkomi pause cards: timeline mapping, placement, QA, editing, and a real FFmpeg render.</summary>
public class PackagingTests : IAsyncLifetime
{
    static readonly Transcript Tr = Fixtures.Talk;
    static readonly CultureInfo IC = CultureInfo.InvariantCulture;
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    readonly string _dir = Path.Combine(Path.GetTempPath(), "vc-pack-" + Guid.NewGuid().ToString("N")[..8]);
    FFmpeg Ff => Fixtures.Ff ?? throw new InvalidOperationException("run scripts/get-tools.ps1");

    public ValueTask InitializeAsync() { Directory.CreateDirectory(_dir); return ValueTask.CompletedTask; }
    public ValueTask DisposeAsync() { try { Directory.Delete(_dir, true); } catch { } return ValueTask.CompletedTask; }

    static Clip C(string id, double masterIn, double len, string role = "body") => new() { ClipId = id, AssetId = "a1", SrcIn = masterIn, SrcOut = masterIn + len, Role = role };

    static List<Insert> Inserts(double total) =>
    [
        new() { Id = "opening", Kind = "opening", At = 0, Duration = 12.1 },
        new() { Id = "card1", Kind = "card", At = 10, Duration = 1.0, Text = "いや長い！" },
        new() { Id = "closing", Kind = "closing", At = total, Duration = 12.1 },
    ];

    [Fact]
    public async Task Pipeline_build_uses_the_registered_intro_video_even_when_the_body_uses_only_another_asset()
    {
        using var store = new Store(Path.Combine(_dir, "intro.db"));
        var project = new Project { Id = "p", Name = "intro", Directory = _dir };
        var main = new SourceAsset { Id = "a1", ProjectId = project.Id, Path = "body.mp4", Sha256 = "main", Media = Fixtures.Landscape() };
        var introAsset = main with { Id = "extra", Path = "cropped-meeting.mp4", Role = AssetRole.Wide,
            Media = Fixtures.Landscape() with { Width = 640, Height = 360 },
            MeetingView = new() { OriginalPath = "registered-meeting.mp4", OriginalMedia = Fixtures.Landscape(), Crop = new(0, 0, 640, 360) } };
        store.Put(Kinds.Project, project.Id, null, project);
        foreach (var a in new[] { main, introAsset }) store.Put(Kinds.Asset, a.Id, project.Id, a);
        var runner = new PipelineRunner(new() { Ff = Ff, Store = store, Presets = Fixtures.Presets, DataDir = _dir });
        var candidate = new Candidate { Id = "c", Segments = [new(0, 30)] };
        var job = new Job { Id = "j", ProjectId = project.Id, PresetIds = ["P4"], Options = new() { Bgm = "none", Sfx = false } };
        Task<(EditPlan plan, List<string> notes)> Build(Job j) => runner.BuildPlanAsync(candidate, Tr, Fixtures.Signals(Tr),
            Fixtures.Presets["P4"], main, [main], project.Id, j, new Dictionary<string, List<FaceSample>>(), null, null, Ct);
        var baseline = (await Build(job)).plan;
        var plan = (await Build(job with { Options = job.Options with { SpeakerIntroduction = new()
        {
            Enabled = true, AssetId = introAsset.Id, SourceT = 10, People = [
                new() { Name = "左", Title = "左の肩書", Width = .5 }, new() { Name = "右", Title = "右の肩書", X = .5, Width = .5 }],
        } } })).plan;
        Assert.All(plan.Timeline, c => Assert.Equal(main.Id, c.AssetId));
        Assert.Equal(2, plan.Inserts.Count(i => i.Kind == "speaker"));
        Assert.All(plan.Inserts.Where(i => i.Kind == "speaker"), i =>
        {
            Assert.Equal(introAsset.Id, i.ImageAssetId);
            Assert.Equal("registered-meeting.mp4", i.Path);
            Assert.Equal(960, i.SpeakerCrop!.W);
            Assert.Equal(1080, i.SpeakerCrop.H);
        });
        Assert.Equal(baseline.TotalDuration + 8, plan.TotalDuration, 3);
    }

    [Fact]
    public void Speaker_introductions_validate_order_bounds_and_source_time_and_preserve_body_timing()
    {
        var a = new SourceAsset { Id = "a1", ProjectId = "p", Path = "source.mp4", Sha256 = "x", Media = Fixtures.Landscape(20) };
        var left = new SpeakerPortrait { Name = @"名前{\pos(0,0)}", Title = "会社 代表", Width = .5 };
        var right = new SpeakerPortrait { Name = "右の人", Title = "大学 教授", X = .5, Width = .5 };
        var intro = new SpeakerIntroduction { Enabled = true, AssetId = a.Id, SourceT = 3, People = [left, right] };
        Assert.Null(SpeakerIntroductionPlanner.Validate(intro, [a]));
        Assert.NotNull(SpeakerIntroductionPlanner.Validate(intro with { People = [right, left] }, [a]));
        Assert.NotNull(SpeakerIntroductionPlanner.Validate(intro with { People = [left with { Width = 1.1 }] }, [a]));
        Assert.NotNull(SpeakerIntroductionPlanner.Validate(intro with { People = [left with { X = double.NaN }] }, [a]));
        Assert.NotNull(SpeakerIntroductionPlanner.Validate(intro with { SourceT = 18 }, [a]));
        Assert.NotNull(SpeakerIntroductionPlanner.Validate(intro with { AssetId = "other-project" }, [a]));
        Assert.NotNull(SpeakerIntroductionPlanner.Validate(intro with { People = [left with { Name = "" }] }, [a]));
        var clips = new List<Clip> { C("teaser", 10, 2, "teaser"), C("body", 0, 10) };
        var inserts = new List<Insert> { new() { Id = "opening", Kind = "opening", At = 2, Duration = 1 } };
        SpeakerIntroductionPlanner.Add(inserts, intro, [a], clips, Canvas.Landscape(), ["会社"]);
        var plan = new EditPlan { EditplanId = "speaker", ProjectId = "p", Preset = Fixtures.Presets["P4"].Ref,
            Canvas = Canvas.Landscape(), Timeline = clips, Inserts = inserts, Audio = new() { Master = a.Id } };
        Assert.Equal(["teaser", "opening", "speaker1", "speaker2", "body"], Renderer.Sequence(plan).Select(x => x.Insert?.Id ?? plan.Timeline[x.Clip].ClipId));
        Assert.Equal(21, plan.TotalDuration);
        Assert.Equal(11, InsertMap.ToFinal(plan, 2));
        Assert.Equal(clips, plan.Timeline);
        Assert.Equal("●● 代表", inserts[1].SpeakerTitle);
        Assert.Equal(new PixelRect(0, 0, 960, 1080), inserts[1].SpeakerCrop);
        Assert.False(BgmPlanner.Mutes(inserts[1]));
        Assert.False(inserts[1].HasAudio);
        var ass = AssWriter.Write(plan, Fixtures.Presets["P4"]);
        Assert.Contains("名前｛＼pos(0,0)｝", ass);
        Assert.Contains("0:00:03.00,0:00:07.00,SpeakerIntro", ass);
        Assert.Contains("0:00:07.00,0:00:11.00,SpeakerIntro", ass);
        var noOpening = plan with { Inserts = inserts.Where(i => i.Kind != "opening").ToList(), TodayAgenda = [new(0, "議題")] };
        Assert.Contains("0:00:10.00,0:00:18.00,TodayAgenda", AssWriter.Write(noOpening, Fixtures.Presets["P4"]));
        var disabled = PlanEditor.Apply(plan, [new PlanOp("set_type_enabled", Type: "speaker", Enabled: false)]);
        Assert.Equal(13, disabled.TotalDuration);
        var without = new List<Insert>();
        SpeakerIntroductionPlanner.Add(without, intro with { Enabled = false }, [a], clips, Canvas.Landscape(), []);
        Assert.Empty(without);
        SpeakerIntroductionPlanner.Add(without, intro, [a], clips, Canvas.Landscape(), []);
        Assert.All(without, i => Assert.Equal(2, i.At));
    }

    [Fact]
    public async Task Speaker_scene_search_needs_distinct_faces_in_each_region_at_three_points()
    {
        var source = new SourceAsset { Id = "a", ProjectId = "p", Path = "source.mp4", Sha256 = "x", Media = Fixtures.Landscape(14) };
        var regions = new[] { new SpeakerPortrait { Width = .5 }, new SpeakerPortrait { X = .5, Width = .5 } };
        var left = new FaceBox(.2, .2, .1, .1, 1);
        var right = new FaceBox(.7, .2, .1, .1, 1);
        var observed = new List<double>();
        Task<List<FaceBox>> Detect(double t, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            observed.Add(t);
            return Task.FromResult(t < 5 || t == 7 ? new List<FaceBox> { right } : [left, right]);
        }
        Assert.Equal(10, await SpeakerIntroductionPlanner.FindSceneAsync(source, 4, regions, Detect, Ct));
        Assert.Equal(new[] { 0d, 5, 7, 10, 12, 13.9 }, observed);

        var overlap = new[] { new SpeakerPortrait(), new SpeakerPortrait() };
        Assert.Null(await SpeakerIntroductionPlanner.FindSceneAsync(source, 4, overlap, (_, _) => Task.FromResult(new List<FaceBox> { right }), Ct));

        var shortSource = source with { Media = Fixtures.Landscape(6) };
        Assert.Equal(2, await SpeakerIntroductionPlanner.FindSceneAsync(shortSource, 4, regions,
            (t, _) => Task.FromResult(t < 2 ? new List<FaceBox> { right } : [left, right]), Ct));
        Assert.NotNull(SpeakerIntroductionPlanner.ValidateSceneSearch(shortSource, 7, regions));
        Assert.NotNull(SpeakerIntroductionPlanner.ValidateSceneSearch(shortSource, 4, [regions[0] with { X = double.NaN }]));
    }

    [Fact]
    public async Task Detecting_people_finds_each_seated_person_and_ignores_hands_and_close_ups()
    {
        var source = new SourceAsset { Id = "a", ProjectId = "p", Path = "source.mp4", Sha256 = "x", Media = Fixtures.Landscape(120) };
        // the reported layout: one person on the left, two sitting close together on the right
        var seated = new[] { new FaceBox(.25, .30, .04, .07, .9), new FaceBox(.66, .31, .04, .07, .95), new FaceBox(.82, .30, .038, .07, .9) };
        var hand = new FaceBox(.74, .62, .03, .05, .8);
        var closeUp = new FaceBox(.45, .2, .12, .2, .99);
        List<FaceBox> Frame(double t) =>
            t is > 50 and < 51 ? [closeUp] :
            t is > 30 and < 31 ? [.. seated, hand] :
            t < 20 ? [seated[1], seated[2]] : [.. seated];
        var detect = (double t, CancellationToken ct) => Task.FromResult(Frame(t));

        var found = await SpeakerIntroductionPlanner.DetectPeopleAsync(source, 4, null, detect, Ct);
        Assert.Equal(3, found.Cast);
        Assert.Equal(SpeakerIntroductionPlanner.PeopleSamples, found.Samples);
        Assert.Equal(20.174, found.Time);
        Assert.Equal(3, found.People.Count);
        for (int i = 0; i < 3; i++)
        {
            var (p, f) = (found.People[i], seated[i]);
            Assert.InRange(f.Cx, p.X, p.X + p.Width);
            Assert.InRange(f.Y, p.Y, f.Y);
            Assert.True(p.Y + p.Height >= f.Y + f.H * 4, "the region reaches below the face to the upper body");
            if (i > 0) Assert.True(found.People[i - 1].X + found.People[i - 1].Width <= p.X, "regions do not overlap");
        }
        var named = found.People.Select((p, i) => p with { Name = $"N{i}", Title = "T" }).ToList();
        Assert.Null(SpeakerIntroductionPlanner.Validate(new SpeakerIntroduction { Enabled = true, AssetId = "a", SourceT = found.Time, People = named }, [source]));
        // the existing scene search (each region holds a different face) agrees with the detected regions as soon as everyone is seated
        Assert.Equal(20, await SpeakerIntroductionPlanner.FindSceneAsync(source, 4, found.People, detect, Ct));

        Assert.Equal(60, (await SpeakerIntroductionPlanner.DetectPeopleAsync(source, 4, 60, detect, Ct)).Time);
        Assert.Equal(20.174, (await SpeakerIntroductionPlanner.DetectPeopleAsync(source, 4, 10, detect, Ct)).Time);
        var empty = await SpeakerIntroductionPlanner.DetectPeopleAsync(source, 4, 10, (_, _) => Task.FromResult(new List<FaceBox>()), Ct);
        Assert.Equal((0, 0), (empty.People.Count, empty.Cast));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Speaker_video_crops_use_selected_source_time_show_names_and_do_not_repeat_dialogue(bool portrait, bool preview)
    {
        var source = Path.Combine(_dir, "speakers-source.mp4");
        await Ff.RunFfmpegCheckedAsync(["-v", "error", "-nostdin", "-y", "-f", "lavfi", "-i",
            "color=c=blue:s=640x360:r=30:d=4,drawbox=x=320:y=0:w=320:h=360:c=red:t=fill,drawbox=x=320:y=0:w=320:h=360:c=green:t=fill:enable='gte(t,1)'",
            "-f", "lavfi", "-i", "sine=f=440:r=48000:d=4", "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", source], Ct);
        var a = new SourceAsset { Id = "a1", ProjectId = "p", Path = source, Sha256 = "x",
            Media = Fixtures.Landscape(4) with { Width = 640, Height = 360 } };
        var canvas = portrait ? new Canvas(360, 640) : new Canvas(640, 360);
        var clips = new List<Clip> { C("body", 0, 1) };
        var inserts = new List<Insert> { new() { Id = "opening", Kind = "opening", Duration = .5, Path = source, Width = 640, Height = 360 } };
        SpeakerIntroductionPlanner.Add(inserts, new() { Enabled = true, AssetId = a.Id, SourceT = 1.2, Duration = 2,
            People = [new() { Name = "LEFT", Title = "Director", Width = .5 }, new() { Name = "RIGHT", Title = "Professor", X = .5, Width = .5 }] }, [a], clips, canvas, []);
        var preset = Fixtures.Presets["P4"];
        var plan = new EditPlan { EditplanId = "sp", ProjectId = "p", Preset = preset.Ref, Canvas = canvas,
            Timeline = clips, Inserts = inserts, Audio = new() { Master = a.Id, SfxEnabled = false } };
        var result = await new Renderer(Ff).RenderAsync(plan, preset, new Dictionary<string, SourceAsset> { [a.Id] = a },
            Path.Combine(_dir, "speakers.mp4"), preview, Ct);
        var probe = await new MediaProbe(Ff).ProbeAsync(result.Path, Ct);
        Assert.InRange(probe.Duration, 5.49, 5.56);
        int w = canvas.Width / (preview ? 2 : 1), h = canvas.Height / (preview ? 2 : 1);
        Assert.Equal(w, probe.Width); Assert.Equal(h, probe.Height);
        foreach (var (time, channel) in new[] { (1.0, 2), (3.0, 1) })
        {
            using var buffer = new MemoryStream();
            var frame = await Ff.RunFfmpegAsync(["-v", "error", "-ss", time.ToString(IC), "-i", result.Path, "-frames:v", "1",
                "-pix_fmt", "rgb24", "-f", "rawvideo", "-"], Ct, stdout: buffer);
            Assert.True(frame.ExitCode == 0, frame.StdErr);
            var bytes = buffer.ToArray();
            int offset = (h / 3 * w + w / 2) * 3;
            Assert.True(bytes[offset + channel] > bytes[offset] + 60, $"wrong person or source time at {time}");
            int white = 0;
            for (int y = h / 2; y < h * .9; y++)
                for (int x = (int)(w * .055); x < w * .55; x++)
                {
                    int pos = (y * w + x) * 3;
                    if (bytes[pos] > 170 && bytes[pos + 1] > 170 && bytes[pos + 2] > 170) white++;
                }
            Assert.True(white > 5, $"speaker text missing at {time}");
        }
        using var audio = new MemoryStream();
        var sound = await Ff.RunFfmpegAsync(["-v", "error", "-i", result.Path, "-vn", "-ac", "1", "-ar", "8000", "-f", "f32le", "-"], Ct, stdout: audio);
        Assert.True(sound.ExitCode == 0, sound.StdErr);
        var samples = audio.ToArray();
        double Rms(double t)
        {
            int start = (int)(t * 8000);
            return Math.Sqrt(Enumerable.Range(start, 1600).Average(i => Math.Pow(BitConverter.ToSingle(samples, i * 4), 2)));
        }
        Assert.True(Rms(1) < .001 && Rms(3) < .001, "introductions must not repeat source dialogue");
        Assert.True(Rms(4.7) > .01, "body dialogue must remain audible");
    }

    [Fact] // the merged review list: one type switch per row type, inserts included; tsukkomi covers overlay telops and pause cards
    public void Type_switches_cover_inserts_and_both_forms_of_tsukkomi()
    {
        var plan = new EditPlan
        {
            EditplanId = "types", ProjectId = "p", Preset = Fixtures.Presets["P4"].Ref, Timeline = [C("body", 0, 30)], Audio = new AudioSpec { Master = "a1" },
            Telops = [new Telop { Id = "t1", Type = TelopType.Caption, Start = 1, End = 2, Text = "字幕" },
                      new Telop { Id = "t2", Type = TelopType.Tsukkomi, Start = 3, End = 4, Text = "そこ？" }],
            Inserts = [.. Inserts(30), new Insert { Id = "tsukkomi4", Kind = "card", At = 20, Duration = 2.5, Text = "マジで!?" }],
        };
        var off = PlanEditor.Apply(plan, [new PlanOp("set_type_enabled", Type: "card", Enabled: false)]);
        Assert.False(off.Inserts.Single(i => i.Id == "card1").Enabled);
        Assert.True(off.Inserts.Single(i => i.Id == "tsukkomi4").Enabled);   // a tsukkomi pause card is not a scene-change card
        Assert.Equal(plan.TotalDuration - 1.0, off.TotalDuration, 3);
        Assert.Equal(plan.Telops, off.Telops);

        off = PlanEditor.Apply(plan, [new PlanOp("set_type_enabled", Type: "tsukkomi", Enabled: false)]);
        Assert.False(off.Telops.Single(t => t.Id == "t2").Enabled);
        Assert.False(off.Inserts.Single(i => i.Id == "tsukkomi4").Enabled);
        Assert.True(off.Telops.Single(t => t.Id == "t1").Enabled);
        Assert.True(off.Inserts.Single(i => i.Id == "card1").Enabled);

        off = PlanEditor.Apply(plan, [new PlanOp("set_type_enabled", Type: "opening", Enabled: false), new PlanOp("set_type_enabled", Type: "closing", Enabled: false)]);
        Assert.Equal(["card1", "tsukkomi4"], off.Inserts.Where(i => i.Enabled).Select(i => i.Id).ToList());
        var on = PlanEditor.Apply(off, [new PlanOp("set_type_enabled", Type: "opening", Enabled: true)]);
        Assert.True(on.Inserts.Single(i => i.Id == "opening").Enabled);
        Assert.Throws<ArgumentException>(() => PlanEditor.Apply(plan, [new PlanOp("set_type_enabled", Type: "bumper", Enabled: false)]));
    }

    [Fact]
    public void Scene_descriptions_follow_master_time_speed_cuts_and_series_chapters()
    {
        var tr = new Transcript
        {
            Provider = "test", Duration = 180,
            Sentences = [new(0, 0, 55, "まず、最初の話題です", 1, 0, 0),
                new(1, 60, 115, "次に、次の話題です", 1, 1, 1), new(2, 120, 175, "最後に、結論です", 1, 2, 2)],
        };
        var clips = new List<Clip> { C("a", 10, 60) with { Speed = 2, AudioIn = 10, SrcIn = 110, SrcOut = 170 },
            C("b", 120, 10), C("replay", 10, 10) };
        var chapters = SceneDescriptionPlanner.Build(clips, tr, Fixtures.Signals(tr), null, "", ["結論"], []);
        Assert.Equal([0d, 25d, 30d, 40d], chapters.Select(c => c.Start));
        Assert.Equal(["最初の話題", "次の話題", "●●", "最初の話題"], chapters.Select(c => c.Title));
        var series = new SeriesInfo { Label = "前編", Body = new(0, 180), Chapters = [new(0, "見どころ"), new(8, "章の説明")] };
        Assert.Equal(series.Chapters, SceneDescriptionPlanner.Build(clips, tr, Fixtures.Signals(tr), series, "", [], []));
    }

    [Fact]
    public void Scene_description_ass_is_continuous_across_inserts_and_escapes_and_fits_text()
    {
        var p = Fixtures.Presets["P4"];
        var plan = new EditPlan
        {
            EditplanId = "scenes", ProjectId = "p", Preset = p.Ref, Canvas = Canvas.Landscape(),
            Timeline = [C("a", 0, 10), C("b", 60, 10)], Audio = new() { Master = "a1" },
            SceneDescriptions = [new(0, @"説明{\pos(0,0)}"), new(10, new string('長', 500))],
            Inserts = [new() { Id = "opening", Kind = "opening", At = 0, Duration = 1 },
                new() { Id = "card", Kind = "card", At = 10, Duration = 2 },
                new() { Id = "closing", Kind = "closing", At = 20, Duration = 1 }],
        };
        var ass = AssWriter.Write(plan, p);
        var lines = ass.Split('\n');
        var text = lines.Where(l => l.StartsWith("Dialogue: 12,") && l.Contains(",SceneDescription,")).ToList();
        Assert.Equal(7, text.Count);   // two chapters x (full size, glide, corner) + the chapter card; opening / closing show none
        var badges = lines.Where(l => l.StartsWith("Dialogue: 11,") && l.Contains(",SceneDescription,")).Select(l => l[(l.LastIndexOf('}') + 1)..].TrimEnd('\r')).ToList();
        Assert.Equal(["01", "01", "01", "02", "02", "02", "02"], badges);   // a card at a chapter start carries that chapter's number
        Assert.Contains("0:00:01.00,0:00:06.00", text[0]);
        Assert.Contains("0:00:06.00,0:00:06.60", text[1]);
        Assert.Contains("0:00:06.60,0:00:11.00", text[2]);
        Assert.Contains("0:00:13.00,0:00:18.00", text[3]);
        Assert.Contains("0:00:11.00,0:00:13.00", text[6]);
        Assert.Contains(@"\move(", text[1]);
        Assert.Contains(@"\fscx55", text[2]);
        Assert.DoesNotContain(@"\fscx", text[0]);
        Assert.Contains("説明｛＼pos(0,0)｝", text[0]);
        Assert.DoesNotContain("…", text[3]);
        Assert.Equal(new string('長', 500), text[3][(text[3].LastIndexOf('}') + 1)..].Replace(@"\N", "").TrimEnd('\r'));
        Assert.DoesNotContain("SceneDescription", AssWriter.Write(plan with { SceneDescriptions = null }, p));
        Assert.NotEqual(EditPlanFingerprint.Of(plan), EditPlanFingerprint.Of(plan with { SceneDescriptions = null }));
        Assert.DoesNotContain("scene_descriptions", VideoCreator.Json.Serialize(plan with { SceneDescriptions = null }));
    }

    [Fact]
    public void Scene_description_program_name_is_escaped_masked_and_keeps_title_width()
    {
        Assert.Equal("Hub ●●● 2", PlanBuilder.ProgramNameFor("  Hub\nらじお \t 2 ", ["らじお"]));
        Assert.Null(PlanBuilder.ProgramNameFor(" \n ", []));
        Assert.Equal(JobOptions.MaxProgramName, PlanBuilder.ProgramNameFor(new string('名', 100), [])!.Length);
        var p = Fixtures.Presets["P4"];
        var plan = new EditPlan
        {
            EditplanId = "program", ProjectId = "p", Preset = p.Ref, Canvas = Canvas.Landscape(),
            Timeline = [C("a", 0, 10)], Audio = new() { Master = "a1" },
            SceneDescriptions = [new(0, new string('長', 24))], ProgramName = @"Hub{\pos(0,0)}らじお",
        };
        var lines = AssWriter.Write(plan, p).Split('\n');
        var program = lines.Where(l => l.StartsWith("Dialogue: 11,") && l.Contains(",SceneDescription,")).ToList();
        Assert.Equal(3, program.Count);
        Assert.All(program, l => Assert.EndsWith("01  /  Hub｛＼pos(0,0)｝らじお", l.TrimEnd('\r')));
        string Title(EditPlan x) => AssWriter.Write(x, p).Split('\n').First(l => l.StartsWith("Dialogue: 12,") && l.Contains(",SceneDescription,"));
        Assert.Contains(@"\N", Title(plan));
        Assert.Equal(Title(plan with { ProgramName = null }), Title(plan));
        Assert.NotEqual(EditPlanFingerprint.Of(plan), EditPlanFingerprint.Of(plan with { ProgramName = null }));
        Assert.DoesNotContain("program_name", VideoCreator.Json.Serialize(plan with { ProgramName = null }));
        Assert.Equal(AssWriter.SceneDescriptionArea(plan.Canvas), Planning.LayoutPreview.For(p, [], null, plan.Canvas).SceneCard);
    }

    [Theory]
    [InlineData("", 4.9946, 4.9954)]
    [InlineData("pause", 5.0054, 5.0046)]
    public void Card_text_and_scene_description_do_not_share_an_ass_timestamp(string look, double cardAt, double chapterAt)
    {
        var p = Fixtures.Presets["P4"];
        var plan = new EditPlan
        {
            EditplanId = "scenes", ProjectId = "p", Preset = p.Ref, Canvas = Canvas.Landscape(),
            Timeline = [C("a", 0, cardAt), C("b", 60, 2 * chapterAt - cardAt)], Audio = new() { Master = "a1" },
            SceneDescriptions = [new(0, "FIRST TOPIC"), new(chapterAt, "SECOND TOPIC")],
            // Five topics make two pages, so the agenda changes page at the chapter boundary too.
            TodayAgenda = [new(0, "One"), new(1, "Two"), new(2, "Three"), new(3, "Four"), new(4, "Five")],
            Inserts = [new() { Id = "card", Kind = "card", At = cardAt, Duration = 0.5, Text = "NEXT TOPIC", Look = look }],
        };
        var events = AssWriter.Write(plan, p).Split('\n').Where(l => l.StartsWith("Dialogue:")).Select(l => l.Split(',', 10)).ToList();
        (TimeSpan Start, TimeSpan End) Times(string[] e) => (TimeSpan.Parse(e[1], IC), TimeSpan.Parse(e[2], IC));
        var cardEvents = events.Where(e => e[3] is "Card" or "CardPause").ToList();
        Assert.InRange(cardEvents.Count, 1, 2);   // a regular card draws its white rim first, then the text
        Assert.All(cardEvents, e => Assert.Equal(Times(cardEvents[0]), Times(e)));
        var text = cardEvents[^1];
        Assert.EndsWith("NEXT TOPIC", text[9].TrimEnd('\r'));
        var card = Times(text);
        var descriptions = events.Where(e => e[3] == "SceneDescription").ToList();
        Assert.Contains(descriptions, e => e[9].Contains("FIRST TOPIC"));
        Assert.Contains(descriptions, e => e[9].Contains("SECOND TOPIC"));
        var agenda = events.Where(e => e[3] == "TodayAgenda").ToList();
        Assert.Contains(agenda, e => e[9].Contains("One"));
        Assert.Contains(agenda, e => e[9].Contains("Five"));
        Assert.All(descriptions.Concat(agenda), e =>
        {
            var (start, end) = Times(e);
            Assert.True(end <= card.Start || start >= card.End, $"{e[3]} overlaps transition at {start}–{end}");
        });
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, true, true)]
    public async Task Scene_description_card_and_text_overlay_without_shrinking_the_picture(bool portrait, bool preview, bool transitionText)
    {
        var canvas = portrait ? new Canvas(720, 1280) : new Canvas(1280, 720);
        var source = Path.Combine(_dir, "scene-source.mp4");
        await Ff.RunFfmpegCheckedAsync(["-hide_banner", "-nostdin", "-loglevel", "error", "-y", "-f", "lavfi", "-i",
            "color=c=blue:s=640x360:r=30:d=1", "-f", "lavfi", "-i", "sine=f=440:r=48000:d=1",
            "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", source], Ct);
        var asset = new SourceAsset { Id = "a1", ProjectId = "p", Path = source, Sha256 = "test",
            Media = Fixtures.Landscape(1) with { Width = 640, Height = 360, AudioChannels = 1 } };
        var p = Fixtures.Presets["P4"];
        var plan = new EditPlan
        {
            EditplanId = "pixels", ProjectId = "p", Preset = p.Ref, Canvas = canvas,
            Timeline = [C("a", 0, 0.5), C("b", 0.5, 0.5)], Audio = new() { Master = "a1", SfxEnabled = false },
            SceneDescriptions = [new(0, "FIRST TOPIC"), new(0.5, "SECOND TOPIC")],
            Inserts = [new() { Id = "opening", Kind = "opening", At = 0, Duration = 0.5, Path = source },
                new() { Id = "card", Kind = "card", At = 0.5, Duration = 0.5, Text = transitionText ? "NEXT TOPIC" : "" },
                new() { Id = "closing", Kind = "closing", At = 1, Duration = 0.5, Path = source }],
        };
        var result = await new Renderer(Ff).RenderAsync(plan, p, new Dictionary<string, SourceAsset> { [asset.Id] = asset },
            Path.Combine(_dir, "scenes.mp4"), preview, Ct);
        var area = AssWriter.SceneDescriptionArea(canvas);
        int scale = preview ? 2 : 1;
        int width = canvas.Width / scale;
        int top = (area.Y / scale & ~1) - 8;
        int height = Math.Max(area.Height(2, hasLabel: true) / scale + 8, canvas.Height / scale / 2 - top) & ~1;
        using var buffer = new MemoryStream();
        var frames = await Ff.RunFfmpegAsync(["-v", "error", "-i", result.Path, "-vf", $"crop=iw:{height}:0:{top}", "-pix_fmt", "rgb24", "-f", "rawvideo", "-"], Ct, stdout: buffer);
        Assert.True(frames.ExitCode == 0, frames.StdErr);
        var bytes = buffer.ToArray();
        int frameSize = width * height * 3;
        Assert.Equal(75 * frameSize, bytes.Length);
        for (int frame = 0; frame < 75; frame++)
        {
            int offset = frame * frameSize, white = 0, yellow = 0;
            int x0 = width, y0 = height, x1 = -1, y1 = -1;
            for (int i = 0; i < frameSize; i += 3)
            {
                if (bytes[offset + i] > 160 && bytes[offset + i + 1] > 140 && bytes[offset + i + 2] < 80)
                {
                    yellow++;
                    int px = i / 3 % width, py = i / 3 / width;
                    x0 = Math.Min(x0, px); x1 = Math.Max(x1, px); y0 = Math.Min(y0, py); y1 = Math.Max(y1, py);
                }
            }
            // the card text's own white rim (plus its tilt) is not a scene description
            int rim = (AssWriter.CardRimOutline + 40) / scale, rimWhite = 0;
            for (int i = 0; i < frameSize; i += 3)
            {
                int px = i / 3 % width, py = i / 3 / width;
                bool isWhite = bytes[offset + i] > 160 && bytes[offset + i + 1] > 160 && bytes[offset + i + 2] > 160;
                if (yellow > 10 && px >= x0 - rim && px <= x1 + rim && py >= y0 - rim && py <= y1 + rim) { if (isWhite) rimWhite++; continue; }
                if (isWhite) white++;
            }
            bool cardWithText = transitionText && frame is >= 30 and < 45;
            Assert.Equal(cardWithText, yellow > 10);
            if (cardWithText) Assert.True(rimWhite > yellow / 4, $"frame {frame}: the card text needs its white rim ({rimWhite} white / {yellow} yellow)");
            // Opening, closing and a transition with its own text show no scene description.
            if (frame < 15 || frame >= 60 || cardWithText) Assert.True(white <= 5, $"frame {frame} must not show a scene description");
            else if (frame is >= 20 and < 45 or >= 50 and < 60) Assert.True(white > 5, $"frame {frame} has no readable card text");
        }
        Assert.False(bytes.AsSpan(20 * frameSize, frameSize).SequenceEqual(bytes.AsSpan(50 * frameSize, frameSize)));
        int x = (area.X + area.Width - area.Padding * 2) / scale;
        int y = (area.Y + area.Padding) / scale - top;
        int Channel(int px, int py, int channel) => bytes[20 * frameSize + (py * width + px) * 3 + channel];
        Assert.InRange(Channel(x, y, 2), 55, 150);
        Assert.True(Channel(x, y, 2) > Channel(x, y, 0) + 35, "the blue source should remain visible through the dark card");
        Assert.True(Channel(x, 0, 2) > 200 && Channel(width - 8, y, 2) > 200, "the picture should fill the frame outside the card");
    }

    [Fact]
    public void Scene_description_card_avoids_faces_and_moves_to_a_top_corner()
    {
        var p = Fixtures.Presets["P4"];
        var media = Fixtures.Landscape(20);
        var plan = new EditPlan
        {
            EditplanId = "faces", ProjectId = "p", Preset = p.Ref, Canvas = Canvas.Landscape(),
            Timeline = [C("a", 0, 20)], Audio = new() { Master = "a1" },
            SceneDescriptions = [new(0, "TOPIC")],
            TelopFaces = new() { ["a1"] = new(media, Enumerable.Range(0, 41).Select(i => new FaceSample(i * 0.5, [new(0.02, 0.2, 0.46, 0.6, 1)])).ToList()) },
        };
        var text = AssWriter.Write(plan, p).Split('\n').Where(l => l.StartsWith("Dialogue: 12,") && l.Contains(",SceneDescription,")).ToList();
        Assert.Equal(3, text.Count);
        double X(string line) => double.Parse(System.Text.RegularExpressions.Regex.Match(line, @"\\(?:pos|move)\((-?[\d.]+),").Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        Assert.All(text, line => Assert.True(X(line) > plan.Canvas.Width / 2.0, "the card must sit on the side without the face"));
        Assert.Contains("0:00:05.60,0:00:11.60", text[2]);
    }

    /// <summary>Faces fill everything below the top band ("blocked"), leave room on the sides ("room"), or fill the top half under the agenda ("agenda").</summary>
    static EditPlan SceneOverTelopsPlan(string faces, bool portrait)
    {
        var media = Fixtures.Landscape(20);
        FaceBox box = faces switch
        {
            "blocked" => new(0, 0.4, 1, 0.55, 1),
            "room" => new(0.3, 0.7, 0.4, 0.3, 1),
            _ => new(0, 0, 1, 0.5, 1),
        };
        bool agenda = faces == "agenda";
        return new EditPlan
        {
            EditplanId = "scene-telops", ProjectId = "p", Preset = Fixtures.Presets["P4"].Ref, Canvas = portrait ? new Canvas(1080, 1920) : Canvas.Landscape(),
            Timeline = [C("a", 0, 20)], Audio = new() { Master = "a1" },
            SceneDescriptions = [new(0, "業務の仮説を起点に技術を検証し、当事者意識を保ちます。"), new(agenda ? 10 : 12, "次の話題")],
            ProgramName = "Hub らじお",
            TodayAgenda = agenda ? [new(0, "一つ目"), new(6, "二つ目")] : null,
            Telops = [new() { Id = "headline", Type = TelopType.Headline, Style = "Headline", Start = 2, End = agenda ? 12 : 4,
                Text = "業務の仮説を起点に、必要な新技術だけを検証することが重要です。" }],
            TelopFaces = new() { ["a1"] = new(media, Enumerable.Range(0, 41).Select(i => new FaceSample(i * 0.5, [box])).ToList()) },
        };
    }

    static readonly System.Text.RegularExpressions.Regex AssAt = new(@"\\(?:pos|move)\((-?[\d.]+),(-?[\d.]+)(?:,(-?[\d.]+),(-?[\d.]+))?");

    /// <summary>Drawn rectangles of shape events (\p1 with \an7) at both ends of a move, scaled like libass does.</summary>
    static TelopLayout.Rect ShapeExtent(string fields)
    {
        var m = AssAt.Match(fields);
        double D(int g) => double.Parse(m.Groups[g].Value, IC);
        var scale = System.Text.RegularExpressions.Regex.Matches(fields, @"\\fscx([\d.]+)").Select(x => double.Parse(x.Groups[1].Value, IC) / 100).DefaultIfEmpty(1).Max();
        var shape = fields[(fields.IndexOf('}') + 1)..].Replace(@"{\p0}", "");
        var numbers = System.Text.RegularExpressions.Regex.Matches(shape, @"-?[\d.]+").Select(x => double.Parse(x.Value, IC)).ToList();
        double w = numbers.Where((_, i) => i % 2 == 0).Max(), h = numbers.Where((_, i) => i % 2 == 1).Max();
        double x0 = D(1), y0 = D(2), x1 = m.Groups[3].Success ? D(3) : x0, y1 = m.Groups[4].Success ? D(4) : y0;
        return new(Math.Min(x0, x1), Math.Min(y0, y1), Math.Max(x0, x1) + w * scale, Math.Max(y0, y1) + h * scale);
    }

    [Theory]
    [InlineData("blocked", false)]
    [InlineData("blocked", true)]
    [InlineData("room", false)]
    [InlineData("agenda", false)]
    public void Scene_description_card_never_shares_a_frame_and_area_with_headline_or_agenda(string faces, bool portrait)
    {
        var p = Fixtures.Presets["P4"];
        var plan = SceneOverTelopsPlan(faces, portrait);
        var headline = TelopLayout.Resolve(plan, p)["headline"].Bounds!;
        var events = AssWriter.Write(plan, p).Split('\n').Where(l => l.StartsWith("Dialogue:")).Select(l => l.TrimEnd('\r').Split(',', 10)).ToList();
        (double Start, double End) Times(string[] e) => (TimeSpan.Parse(e[1], IC).TotalSeconds, TimeSpan.Parse(e[2], IC).TotalSeconds);
        var cards = events.Where(e => e[3] == "SceneDescription" && e[0] == "Dialogue: 10").Select(e => (Time: Times(e), Rect: ShapeExtent(e[9]))).ToList();
        var others = events.Where(e => e[3] is "Headline" or "HeadlineFrame").Select(e => (Time: Times(e), Rect: headline))
            .Concat(events.Where(e => e[3] == "TodayAgenda" && e[0] == "Dialogue: 6").Select(e => (Time: Times(e), Rect: ShapeExtent(e[9])))).ToList();
        Assert.NotEmpty(cards);
        Assert.Contains(others, o => o.Rect == headline);
        if (faces == "agenda") Assert.Contains(others, o => o.Rect != headline);
        foreach (var card in cards)
        foreach (var other in others)
            Assert.False(card.Time.Start < other.Time.End && other.Time.Start < card.Time.End && card.Rect.Intersects(other.Rect),
                $"scene card {card.Rect} at {card.Time} overlaps {other.Rect} at {other.Time}");
        // The first chapter's card is still on screen around the headline, not dropped for the whole chapter (with the agenda there is no free area).
        if (faces != "agenda") Assert.Contains(cards, c => c.Time.Start < 2 && c.Time.End > 1);
        if (faces == "room") Assert.Contains(cards, c => c.Time.Start <= 2 && c.Time.End >= 4);
        else if (faces == "agenda") Assert.Contains(cards, c => c.Time.Start >= 12 && c.Time.Start < 15);
        else Assert.Contains(cards, c => c.Time.Start >= 4 && c.Time.Start < 12);
    }

    [Theory]
    [InlineData("blocked", false)]
    [InlineData("agenda", false)]
    public async Task Scene_description_and_headline_pixels_never_overlap_in_libass(string faces, bool portrait)
    {
        var p = Fixtures.Presets["P4"];
        var plan = SceneOverTelopsPlan(faces, portrait);
        var lines = AssWriter.Write(plan, p).Split('\n');
        Directory.CreateDirectory(_dir);
        async Task<byte[]> Render(Func<string, bool> keep, string name)
        {
            var ass = Path.Combine(_dir, name + ".ass");
            await File.WriteAllLinesAsync(ass, lines.Where(l => !l.StartsWith("Dialogue:") || keep(l)), Ct);
            using var buffer = new MemoryStream();
            var r = await Ff.RunFfmpegAsync(["-v", "error", "-f", "lavfi", "-i", $"color=c=black:s={plan.Canvas.Width}x{plan.Canvas.Height}:r=10:d=16",
                "-vf", $"subtitles={FFmpeg.FilterPath(ass)}:fontsdir={FFmpeg.FilterPath(Ff.FontsDir)},scale=iw/2:ih/2:flags=area",
                "-pix_fmt", "gray", "-f", "rawvideo", "-"], Ct, stdout: buffer);
            Assert.True(r.ExitCode == 0, r.StdErr);
            return buffer.ToArray();
        }
        var scene = await Render(l => l.Contains(",SceneDescription,"), "scene");
        var rest = await Render(l => !l.Contains(",SceneDescription,"), "rest");
        int frameSize = plan.Canvas.Width / 2 * (plan.Canvas.Height / 2);
        Assert.Equal(160 * frameSize, scene.Length);
        Assert.Equal(scene.Length, rest.Length);
        int sceneFrames = 0, restFrames = 0;
        for (int f = 0; f < 160; f++)
        {
            int both = 0, s = 0, o = 0;
            for (int i = f * frameSize; i < (f + 1) * frameSize; i++)
            {
                bool a = scene[i] > 6, b = rest[i] > 6;
                if (a) s++;
                if (b) o++;
                if (a && b) both++;
            }
            if (s > 100) sceneFrames++;
            if (o > 100) restFrames++;
            Assert.True(both == 0, $"frame {f}: {both} pixels are drawn by both the scene card and another overlay");
        }
        Assert.True(sceneFrames > 20 && restFrames > 10, $"scene {sceneFrames} / other {restFrames} frames");
    }

    [Fact]
    public void Body_times_map_past_inserts_and_spans_split_around_them()
    {
        var ins = Inserts(30).OrderBy(i => i.At).ToList();
        Assert.Equal(12.1, InsertMap.ToFinal(ins, 0), 3);              // content at 0 starts after the opening
        Assert.Equal(23.1, InsertMap.ToFinal(ins, 10), 3);             // a start at the card plays after it
        Assert.Equal(22.1, InsertMap.ToFinal(ins, 10, end: true), 3);  // an end at the card plays before it
        Assert.Equal(43.1, InsertMap.ToFinal(ins, 30, end: true), 3);
        Assert.Equal([(20.1, 22.1), (23.1, 25.1)], InsertMap.Span(ins, 8, 12).Select(x => (Math.Round(x.Start, 3), Math.Round(x.End, 3))).ToList());
        var spans = InsertMap.InsertSpans(ins);
        Assert.Equal([0, 22.1, 43.1], spans.Select(s => Math.Round(s.Start, 3)).ToList());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Agenda_starts_after_enabled_opening_skips_cards_and_preserves_captions_and_duration(bool opening)
    {
        var p = Fixtures.Presets["P4"];
        var plan = new EditPlan
        {
            EditplanId = "agenda", ProjectId = "p", Preset = p.Ref, Canvas = Canvas.Landscape(),
            Timeline = [C("teaser", 0, 2, "teaser"), C("body", 2, 18)], Audio = new() { Master = "a1" },
            TodayAgenda = [new(10, "SECOND"), new(0, @"FIRST{\pos(0,0)}")],
            Telops = [new() { Id = "caption", Start = 0, End = 18, Text = "字幕" },
                new() { Id = "headline", Type = TelopType.Headline, Style = "Headline", Start = 0, End = 18, Text = "見出し" }],
            Inserts = [new() { Id = "opening", Kind = "opening", At = 2, Duration = 1, Enabled = opening },
                new() { Id = "card", Kind = "card", At = 4, Duration = 1 }],
        };
        var ass = AssWriter.Write(plan, p);
        var panels = ass.Split('\n').Where(l => l.StartsWith("Dialogue: 6,")).ToList();
        Assert.Equal(2, panels.Count);
        Assert.Contains(opening ? "0:00:03.00,0:00:05.00" : "0:00:00.00,0:00:04.00", panels[0]);
        Assert.Contains(opening ? "0:00:06.00,0:00:12.00" : "0:00:05.00,0:00:09.00", panels[1]);
        Assert.Contains("今日のテーマ", ass);
        Assert.Contains("FIRST｛＼pos(0,0)｝", ass);
        Assert.True(ass.IndexOf("FIRST", StringComparison.Ordinal) < ass.IndexOf("SECOND", StringComparison.Ordinal));
        var without = plan with { TodayAgenda = null };
        Assert.Equal(AssWriter.Srt(without), AssWriter.Srt(plan));
        Assert.Equal(without.TotalDuration, plan.TotalDuration);
        var captions = ass.Split('\n').Where(l => l.Contains(",Caption,")).ToList();
        Assert.Equal(AssWriter.Write(without, p).Split('\n').Where(l => l.Contains(",Caption,")), captions);
        Assert.DoesNotContain("TodayAgenda", AssWriter.Write(without, p));
        Assert.NotEqual(EditPlanFingerprint.Of(plan), EditPlanFingerprint.Of(without));
        Assert.DoesNotContain("today_agenda", VideoCreator.Json.Serialize(without));
    }

    [Theory]
    [InlineData(false, "ja-JP", "今日のテーマ")]
    [InlineData(true, "en-US", "Today's topics")]
    [InlineData(false, "zh-CN", "今日主题")]
    [InlineData(true, "ko-KR", "오늘의 주제")]
    public void Agenda_paginates_all_topics_and_long_titles_without_truncation(bool portrait, string language, string heading)
    {
        var p = Fixtures.Presets["P4"];
        var chapters = Enumerable.Range(0, 9).Select(i => new SeriesChapter(i * 10, $"Topic {i + 1}")).ToList();
        chapters.Add(new(90, new string('長', 300)));
        var plan = new EditPlan
        {
            EditplanId = "pages", ProjectId = "p", Preset = p.Ref, Canvas = portrait ? new Canvas() : Canvas.Landscape(),
            Timeline = [C("body", 0, 300)], Audio = new() { Master = "a1" }, Language = language, TodayAgenda = chapters,
        };
        var ass = AssWriter.Write(plan, p);
        Assert.Contains(heading, ass);
        Assert.Contains("Topic 9", ass);
        Assert.DoesNotContain("…", ass);
        Assert.Equal(300, ass.Count(c => c == '長'));
        Assert.True(ass.Split('\n').Count(l => l.StartsWith("Dialogue: 6,")) > 2);
        Assert.Contains($",{AssWriter.FontFor(language)},", ass);
    }

    [Fact]
    public void Agenda_respects_moved_caption_bounds_and_rejects_unrenderable_page_timing()
    {
        var p = Fixtures.Presets["P4"];
        var plan = new EditPlan
        {
            EditplanId = "caption-bounds", ProjectId = "p", Preset = p.Ref, Canvas = Canvas.Landscape(),
            Timeline = [C("body", 0, 30)], Audio = new() { Master = "a1" },
            TodayAgenda = [new(0, "テーマ")],
            Telops = [new() { Id = "caption", Start = 0, End = 10, Text = "移動した字幕" }],
        };
        var layout = new Dictionary<string, TelopLayout.Placement>
        {
            ["caption"] = new(new(100, 700, 1800, 820), 78, true),
        };
        var panel = AssWriter.Write(plan, p, layout).Split('\n').Single(l => l.StartsWith("Dialogue: 6,"));
        var match = System.Text.RegularExpressions.Regex.Match(panel, @"\\pos\(\d+,(\d+)\).*l \d+ 0 \d+ (\d+)");
        Assert.True(match.Success);
        Assert.True(int.Parse(match.Groups[1].Value, IC) + int.Parse(match.Groups[2].Value, IC) < 700);
        Assert.Throws<InvalidOperationException>(() => AssWriter.Write(plan with { Timeline = [C("brief", 0, 0.01)] }, p, layout));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Agenda_panel_renders_after_opening_not_during_cards_or_closing(bool portrait, bool preview)
    {
        var canvas = portrait ? new Canvas(360, 640) : new Canvas(640, 360);
        var source = Path.Combine(_dir, "agenda-source.mp4");
        await Ff.RunFfmpegCheckedAsync(["-v", "error", "-y", "-f", "lavfi", "-i", "color=c=blue:s=640x360:r=30:d=3",
            "-f", "lavfi", "-i", "sine=f=440:r=48000:d=3", "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", source], Ct);
        var asset = new SourceAsset { Id = "a1", ProjectId = "p", Path = source, Sha256 = "test",
            Media = Fixtures.Landscape(3) with { Width = 640, Height = 360 } };
        var p = Fixtures.Presets["P4"];
        var plan = new EditPlan
        {
            EditplanId = "agenda-pixels", ProjectId = "p", Preset = p.Ref, Canvas = canvas,
            Timeline = [C("a", 0, 3)], Audio = new() { Master = "a1", SfxEnabled = false },
            TodayAgenda = [new(0, "FIRST TOPIC"), new(1, "SECOND TOPIC"), new(2, "THIRD TOPIC"), new(2.5, "FOURTH TOPIC")],
            Inserts = [new() { Id = "opening", Kind = "opening", At = 0, Duration = 0.5, Path = source },
                new() { Id = "card", Kind = "card", At = 1.5, Duration = 0.5 },
                new() { Id = "closing", Kind = "closing", At = 3, Duration = 0.5, Path = source }],
        };
        var result = await new Renderer(Ff).RenderAsync(plan, p, new Dictionary<string, SourceAsset> { [asset.Id] = asset },
            Path.Combine(_dir, "agenda.mp4"), preview, Ct);
        var media = await new MediaProbe(Ff).ProbeAsync(result.Path, Ct);
        Assert.InRange(media.Duration, 4.45, 4.55);
        Assert.True(media.AudioChannels > 0);
        int width = preview ? canvas.Width / 2 : canvas.Width, height = preview ? canvas.Height / 2 : canvas.Height;
        async Task<byte[]> Frame(double at)
        {
            using var buffer = new MemoryStream();
            var decoded = await Ff.RunFfmpegAsync(["-v", "error", "-ss", at.ToString(IC), "-i", result.Path,
                "-frames:v", "1", "-pix_fmt", "rgb24", "-f", "rawvideo", "-"], Ct, stdout: buffer);
            Assert.True(decoded.ExitCode == 0, decoded.StdErr);
            return buffer.ToArray();
        }
        var before = await Frame(0.25);
        var shown = await Frame(0.75);
        var card = await Frame(2.25);
        var closing = await Frame(4.25);
        int offset = ((int)(height * 0.7) * width + (int)(width * 0.88)) * 3;
        Assert.True(shown[offset + 2] < before[offset + 2] - 40, "navy panel must overlay the blue body");
        Assert.InRange(closing[offset + 2], before[offset + 2] - 10, before[offset + 2] + 10);
        Assert.False(shown.AsSpan().SequenceEqual(card));
        int white = 0, cyan = 0;
        for (int y = (int)(height * 0.4); y < height * 0.78; y++)
        for (int x = (int)(width * 0.08); x < width * 0.92; x++)
        {
            int i = (y * width + x) * 3;
            if (shown[i] > 150 && shown[i + 1] > 150 && shown[i + 2] > 150) white++;
            if (shown[i] < 140 && shown[i + 1] > 130 && shown[i + 2] > 130) cyan++;
        }
        Assert.True(white > 10, "agenda titles must be visibly rendered");
        Assert.True(cyan > 5, "cyan numbered badges must be visibly rendered");
    }

    [Fact]
    public void Pause_cards_clamp_duration_and_split_synced_sources_without_loss()
    {
        Assert.Equal(2.5, InsertPlanner.CardDuration(null, new Canvas()));
        Assert.Equal(2, InsertPlanner.CardDuration(new BrandKit { CardSec = 1 }, new Canvas()));
        Assert.Equal(3, InsertPlanner.CardDuration(new BrandKit { CardSec = 10 }, new Canvas()));
        var clips = new List<Clip>
        {
            C("c", 10, 12) with
            {
                Speed = 2, AudioIn = 8,
                Pip = new PipSpec { AssetId = "p", SrcIn = 15 },
                Reframe = new ReframeSpec { Track = [new(0, 100), new(6, 160)], TrackY = [new(0, 0), new(6, 60)] },
            },
        };
        var inserts = new List<Insert>();
        InsertPlanner.AddTsukkomi(clips, inserts, [(2.5, "そこ？"), (2.6, "近すぎ！")], null, new Canvas(), []);
        var card = Assert.Single(inserts);
        Assert.False(card.Approved);
        Assert.Equal(2.5, card.At);
        Assert.Equal(13, card.SourceT);
        Assert.Equal(6, clips.Sum(c => c.Length));
        Assert.Equal(clips[0].SrcOut, clips[1].SrcIn);
        Assert.Equal(clips[0].MasterOut, clips[1].MasterIn);
        Assert.Equal(20, clips[1].Pip!.SrcIn);
        Assert.Equal(new TrackPoint(0, 125), clips[1].Reframe.Track![0]);
        Assert.Equal(new TrackPoint(0, 25), clips[1].Reframe.TrackY![0]);
    }

    [Fact]
    public void Auto_tsukkomi_pauses_only_at_finished_lines_with_room_and_overlays_the_rest()
    {
        static Telop T(double s, double e, string text) => new() { Id = $"c{s}", Start = s, End = e, Text = text };
        List<(Telop, Telop?, string)> Items() =>
        [
            (T(0.5, 1.5, "最高です！"), T(1.6, 3, "うん"), "edge"),
            (T(8, 10, "それは多すぎます。"), T(10.8, 12, "いや本当に"), "A"),
            (T(12.5, 14, "行きましたよ。"), T(14.2, 15, "はい"), "D"),
            (T(18, 20, "だから行ったんだけど"), T(20.1, 21, "高くて"), "mid"),
            (T(23, 25, "全部食べました。"), null, "G"),
            (T(29, 30, "これ美味しいですね"), T(30.2, 32, "そうそう、本当に"), "reply"),
            (T(36, 38, "もう帰ります。"), T(39, 40, "え"), "F"),
        ];
        var inserts = new List<Insert> { new() { Id = "card1", Kind = "card", At = 45, Duration = 2.5 }, new() { Id = "closing", Kind = "closing", At = 120, Duration = 5 } };
        var picks = TsukkomiPlacement.Choose("auto", Items(), 120, inserts, 2.5).ToDictionary(p => p.Text);
        Assert.Equal(["A", "G"], picks.Values.Where(p => p.Card).Select(p => p.Text).Order().ToList());
        Assert.Contains("端", picks["edge"].Reason);
        Assert.Contains("発言の途中", picks["mid"].Reason);
        Assert.Contains("受け答え", picks["reply"].Reason);
        Assert.Contains("近く", picks["D"].Reason);       // 4 s after A
        Assert.Contains("近く", picks["F"].Reason);       // 7 s before the scene card
        Assert.Equal(10, picks["A"].At);

        // a 60 s body allows floor(10 % × 60 / 2.5) = 2 cards; the scene card uses one, so only the best-scored line pauses
        var tight = TsukkomiPlacement.Choose("auto", Items(), 60, [inserts[0]], 2.5);
        Assert.Equal(["G"], tight.Where(p => p.Card).Select(p => p.Text).ToList());
        Assert.Contains("テンポ", tight.Single(p => p.Text == "A").Reason);
        Assert.Equal(7, tight.Count);

        Assert.All(TsukkomiPlacement.Choose("telop", Items(), 120, inserts, 2.5), p => Assert.False(p.Card));
        Assert.All(TsukkomiPlacement.Choose("card", Items(), 120, inserts, 2.5), p => Assert.True(p.Card));
    }

    [Fact]
    public void Card_text_uses_the_full_screen_width_of_an_image_card_in_both_telop_styles()
    {
        foreach (var id in new[] { "P3", "P4" })
        {
            var p = Fixtures.Presets[id];
            string text = new('あ', 20);
            var plan = new EditPlan
            {
                EditplanId = "fit", ProjectId = "p", Preset = p.Ref, Timeline = [C("body", 0, 8)],
                Audio = new AudioSpec { Master = "a1" },
                Inserts = [new Insert { Id = "card", Kind = "card", At = 4, Duration = 2.5, Path = "portrait.png",
                    Width = 1080, Height = 1920, Text = text, Bgm = "upbeat" }],
            };
            int m = p.Telop.Caption.MarginR, safe = 1080 - 2 * Math.Max(AssWriter.MarginL, m);
            int fit = AssWriter.FitFontSize(text, AssWriter.CardFontPx, AssWriter.CardRimOutline, safe + AssWriter.MarginL + m, m);
            Assert.True(fit > AssWriter.FitFontSize(text, AssWriter.CardFontPx, AssWriter.CardRimOutline, 540 + AssWriter.MarginL + m, m), "wider than the old half-height image");
            var ass = AssWriter.Write(plan, p);
            Assert.Contains($@"\fs{fit}", ass);
            Assert.Contains(@"\pos(540,806)", ass);
        }
        Assert.True(Renderer.CardCovers(new Insert { Id = "c", Kind = "card", Width = 1080, Height = 1920 }, 1080, 1920));
        Assert.True(Renderer.CardCovers(new Insert { Id = "c", Kind = "card", Width = 1000, Height = 1920 }, 540, 960));
        Assert.False(Renderer.CardCovers(new Insert { Id = "c", Kind = "card", Width = 1920, Height = 1080 }, 1080, 1920));
        Assert.False(Renderer.CardCovers(new Insert { Id = "c", Kind = "card" }, 1080, 1920));
    }

    [Fact]
    public void Brand_files_are_classified_by_name_and_the_canvas_shaped_variant_is_picked()
    {
        Assert.Equal("opening", BrandKitService.Classify(@"C:\x\Opening-9x16.mp4"));
        Assert.Equal("closing", BrandKitService.Classify(@"C:\x\Closing-16x9.mp4"));
        Assert.Equal("opening", BrandKitService.Classify(@"C:\x\channel_intro.mov"));
        Assert.Equal("closing", BrandKitService.Classify(@"C:\x\エンディング.mp4"));
        Assert.Equal("card", BrandKitService.Classify(@"C:\x\stamp.png"));
        Assert.Null(BrandKitService.Classify(@"C:\x\random.mp4"));
        Assert.Null(BrandKitService.Classify(@"C:\x\notes.txt"));
        var files = new List<BrandFile>
        {
            new() { Path = "o169", Kind = "opening", Width = 1280, Height = 720, Duration = 12.1 },
            new() { Path = "o916", Kind = "opening", Width = 720, Height = 1280, Duration = 12.1 },
        };
        Assert.Equal("o916", BrandKitService.Pick(files, "opening", new Canvas())!.Path);
        Assert.Equal("o169", BrandKitService.Pick(files, "opening", new Canvas(1920, 1080))!.Path);
        Assert.Equal(1.5, BrandKitService.Upscale(720, 1280, new Canvas()), 3);
    }

    [Fact] // scene changes = source jumps between body clips; cards replace the cross-fade there; the opening goes after the cold open
    public void Planner_places_opening_after_teaser_cards_at_jumps_and_closing_at_end()
    {
        var clips = new List<Clip> { C("t", 60, 2, "teaser"), C("c1", 10, 6), C("c2", 16.3, 6), C("c3", 50, 6) with { TransitionSec = 0.3 }, C("c4", 56.2, 6) };
        var kit = new BrandKit
        {
            RightsConfirmed = true, CardSec = 1.0,
            Files = [new() { Path = "op.mp4", Kind = "opening", Width = 720, Height = 1280, Duration = 12.1, HasAudio = true, Lufs = -15.4 },
                     new() { Path = "ed.mp4", Kind = "closing", Width = 720, Height = 1280, Duration = 12.1, HasAudio = true, Lufs = -15.0 }],
        };
        var notes = new List<string>();
        var (packed, ins) = InsertPlanner.Plan(clips, new JobOptions { Opening = true, Closing = true, SceneCards = true }, kit, new Canvas(), -14, null, notes);
        Assert.Equal(["opening", "card1", "closing"], ins.Select(i => i.Id).ToList());
        Assert.Equal(2, ins[0].At, 3);                     // after the 2 s teaser
        Assert.Equal(1.4, ins[0].GainDb, 2);               // -15.4 LUFS → -14 LUFS
        Assert.Equal(14, ins[1].At, 3);                    // the 16.3 → 50 jump (the 16 → 16.3 jump cut is not a scene change)
        Assert.Equal(22.3, ins[1].SourceT!.Value, 3);
        Assert.Equal(0, packed[3].TransitionSec);          // the card replaces the cross-fade
        Assert.Equal(26, ins[2].At, 3);
        Assert.False(string.IsNullOrEmpty(ins[1].Text));   // no AI: a neutral fixed phrase
        Assert.Contains(notes, n => n.Contains("場面転換カード"));

        var none = InsertPlanner.Plan(clips.ToList(), new JobOptions { Opening = true }, null, new Canvas(), -14, null, notes);
        Assert.Empty(none.Inserts);                        // nothing registered → nothing inserted (and a note says so)
        Assert.Contains(notes, n => n.Contains("オープニング動画が登録されていない"));
    }

    [Fact]
    public void Series_cards_go_to_chapter_starts_snapped_to_a_cut()
    {
        var clips = new List<Clip> { C("t", 300, 3, "teaser") };
        for (int i = 0; i < 20; i++) clips.Add(C($"b{i}", 10 + i * 6.5, 6));
        var se = new SeriesInfo { Label = "前編", Body = new Interval(10, 140), Chapters = [new(0, "見どころ"), new(3, "第1章"), new(40.5, "第2章"), new(90, "第3章")] };
        var b = InsertPlanner.SceneChanges(clips, se);
        Assert.Equal([39, 87], b.Select(x => x.At).ToList());   // nearest cuts to 40.5 and 90; the first chapter (body start) gets none
    }

    [Fact] // real-data case: continuous talk, the nearest cut is 16 s from the chapter start → the clip is cut at the chapter instead
    public void Series_chapter_far_from_any_cut_splits_the_clip()
    {
        var clips = new List<Clip> { C("t", 140, 2.8, "teaser"), C("r", 78, 8, "recap"), C("b1", 101.68, 10.23), C("b2", 112.41, 35.82), C("b3", 148.65, 28.14), C("b4", 177.29, 35.76) };
        var se = new SeriesInfo { Label = "後編", Body = new Interval(101, 213), Chapters = [new(0, "見どころ"), new(2.8, "前編のおさらい"), new(10.8, "第1章"), new(101.3, "第2章")] };
        var (packed, ins) = InsertPlanner.Plan(clips, new JobOptions { SceneCards = true }, null, new Canvas(), -14, se, []);
        Assert.Equal(clips.Count + 1, packed.Count);
        Assert.Equal(clips.Sum(c => c.Length), packed.Sum(c => c.Length), 6);           // nothing moves
        var card = Assert.Single(ins);
        Assert.Equal(101.3, card.At, 3);
        var k = packed.FindIndex(c => c.ClipId == "b4s");
        Assert.Equal(packed[k - 1].SrcOut, packed[k].SrcIn);                             // contiguous halves
        Assert.Equal(177.29 + (101.3 - 84.99), packed[k].SrcIn, 2);
    }

    [Fact]
    public void Qa_counts_cards_for_approval_rights_grounding_and_warns_about_a_leading_opening()
    {
        var p = Fixtures.Presets["P4"];
        var res = Solver.Plan([new Interval(74, 103)], Tr, Fixtures.Signals(Tr), p, Fixtures.Landscape(), "a1");
        var plan = new EditPlan { EditplanId = "ep", ProjectId = "p", Preset = p.Ref, Timeline = res.Clips, Audio = new AudioSpec { Master = "a1" } };
        var at = res.Clips[0].Length;
        var ai = plan with { Inserts = [new() { Id = "card1", Kind = "card", At = at, Duration = 1, Text = "そこ？", TextSource = "ai", Approved = false }] };
        QaStatus Check(EditPlan x, string id) => QaEngine.PlanChecks(new QaContext(x, p, Tr, ["a1"], [])).Single(q => q.CheckId == id).Status;
        Assert.Equal(QaStatus.Fail, Check(ai, "H-08"));
        Assert.Equal(QaStatus.Pass, Check(PlanEditor.Apply(ai, [new PlanOp("approve_all_cards")]), "H-08"));
        Assert.Equal(QaStatus.Pass, Check(PlanEditor.Apply(ai, [new PlanOp("set_insert_enabled", "card1", Enabled: false)]), "H-08"));
        var invented = PlanEditor.Apply(ai, [new PlanOp("replace_card_text", "card1", "500万円！")]);
        Assert.Equal(QaStatus.Fail, Check(invented, "H-07"));     // a number never said in the clip
        var noRights = plan with { Inserts = [new() { Id = "opening", Kind = "opening", At = 0, Duration = 3, Path = @"C:\x\op.mp4", Width = 720, Height = 1280 }] };
        Assert.Equal(QaStatus.Fail, Check(noRights, "H-09"));
        var ok = noRights with { Inserts = [noRights.Inserts[0] with { RightsConfirmed = true }] };
        Assert.Equal(QaStatus.Pass, Check(ok, "H-09"));
        Assert.Equal(QaStatus.Warn, Check(ok, "S-03"));            // the hook is pushed behind the opening
        Assert.Equal(QaStatus.Warn, Check(ok, "S-12"));            // 720x1280 → 1.5x upscale
        // the preset range is for the body; the whole file must stay under the Shorts cap
        Assert.Equal(QaStatus.Pass, Check(ok, "H-01"));
        var tooLong = ok with { Inserts = [ok.Inserts[0] with { Duration = 160 }] };
        Assert.Equal(QaStatus.Fail, Check(tooLong, "H-01"));
    }

    [Fact]
    public void Card_edits_survive_a_rebuild_and_ass_srt_use_the_final_timeline()
    {
        var p = Fixtures.Presets["P4"];
        var res = Solver.Plan([new Interval(74, 103)], Tr, Fixtures.Signals(Tr), p, Fixtures.Landscape(), "a1");
        var telops = TelopBuilder.Build(res.Clips, Tr, p, "あと2個", "300円の商品", [], []);
        double at = res.Clips[0].Length;
        var plan = new EditPlan
        {
            EditplanId = "ep", ProjectId = "p", Preset = p.Ref, Timeline = res.Clips, Telops = telops, Audio = new AudioSpec { Master = "a1" },
            Inserts = [new() { Id = "opening", Kind = "opening", At = 0, Duration = 3 }, new() { Id = "card1", Kind = "card", At = at, Duration = 1, Text = "さて、次！", TextSource = "fixed", SourceT = 80 }],
        };
        var edited = PlanEditor.Apply(plan, [new PlanOp("replace_card_text", "card1", "そこ？"), new PlanOp("set_insert_enabled", "opening", Enabled: false)]);
        Assert.Throws<ArgumentException>(() => PlanEditor.Apply(plan, [new PlanOp("replace_card_text", "card1", new string('あ', 25))]));
        var rebuilt = plan with { Inserts = [plan.Inserts[0], plan.Inserts[1] with { SourceT = 80.2 }] };
        var re = PlanEditor.Reapply(rebuilt, edited);
        Assert.Equal("そこ？", re.Inserts.Single(i => i.Id == "card1").Text);
        Assert.False(re.Inserts.Single(i => i.Id == "opening").Enabled);

        var ass = AssWriter.Write(plan, p);
        Assert.Contains("Style: Card,", ass);
        Assert.Contains(",Card,,0,0,0,,", ass);
        // the card text is drawn twice: a white rim underneath, then the yellow text with its black outline on top
        var cardLines = ass.Split('\n').Where(l => l.Contains(",Card,,")).ToList();
        Assert.Equal(2, cardLines.Count);
        Assert.Contains($@"\3c&HFFFFFF&\bord{AssWriter.CardRimOutline}}}さて、次！", cardLines[0]);
        Assert.Contains(@"\shad0}さて、次！", cardLines[1]);
        Assert.Equal(cardLines[0].Split(',')[0], cardLines[1].Split(',')[0]);
        var hook = telops.First(t => t.Type == TelopType.Hook);
        Assert.Contains($"{AssWriter.Time(hook.Start + 3)},", ass);                  // shifted past the 3 s opening
        Assert.DoesNotContain($"Dialogue: 2,{AssWriter.Time(hook.Start)},", ass);
        var srt = AssWriter.Srt(plan);
        Assert.DoesNotContain("00:00:00,", srt.Split('\n').First(l => l.Contains("-->")));
        // nothing is drawn over the card: no event spans the card's final time range
        double cs = InsertMap.ToFinal(plan, at, end: true), ce = cs + 1;
        foreach (var line in ass.Split('\n').Where(l => l.StartsWith("Dialogue:") && !l.Contains(",Card,")))
        {
            var f = line.Split(',');
            double s = TimeSpan.Parse("0" + f[1], IC).TotalSeconds, e = TimeSpan.Parse("0" + f[2], IC).TotalSeconds;
            Assert.False(s < ce - 0.02 && e > cs + 0.02, line);
        }
    }

    sealed class CardLlm(string json) : IHighlightSelector
    {
        public string Name => "fake";
        public string Model => "fake";
        public string? LastUser;
        public Task<LlmResult> SelectAsync(string system, string user, CancellationToken ct) => throw new NotSupportedException();
        public Task<string> CompleteJsonAsync(string system, string user, string schemaName, string wireSchema, CancellationToken ct) { LastUser = user; return Task.FromResult(json); }
    }

    [Fact]
    public async Task Ai_card_text_is_validated_and_unapproved()
    {
        var caps = new List<Telop> { new() { Id = "t1", Start = 1, End = 2, Text = "100個買います" }, new() { Id = "t2", Start = 3, End = 4, Text = "次の話" } };
        var ins = new List<Insert> { new() { Id = "card1", Kind = "card", At = 2.5, Duration = 1, Text = "さて、次！", TextSource = "fixed" }, new() { Id = "card2", Kind = "card", At = 2.6, Duration = 1, Text = "ところで…", TextSource = "fixed" } };
        var llm = new CardLlm("""{"items":[{"card_id":"card1","text":"いや多すぎ！"},{"card_id":"card2","text":"バカなの？"}]}""");
        var n = await InsertPlanner.AiTextAsync(llm, ins, caps, "100個買います次の話", Ct);
        Assert.Equal(1, n);
        Assert.Equal(("いや多すぎ！", "ai", false), (ins[0].Text, ins[0].TextSource, ins[0].Approved));
        Assert.Equal(("ところで…", "fixed", true), (ins[1].Text, ins[1].TextSource, ins[1].Approved));   // the insult was rejected; the safe phrase stays
        Assert.Contains("100個買います", llm.LastUser);
    }

    [Fact]
    public async Task Ai_card_text_covers_image_cards_and_rejects_echoes_repeats_and_user_text()
    {
        var caps = new List<Telop> { new() { Id = "t1", Start = 1, End = 2, Text = "肉を全部焦がしました" }, new() { Id = "t2", Start = 3, End = 4, Text = "次は花火" } };
        const string src = "肉を全部焦がしました次は花火";
        var ins = new List<Insert>
        {
            new() { Id = "card1", Kind = "card", At = 2.5, Duration = 2.5, Path = "a.png", Width = 1080, Height = 1920, Text = "さて、次！", TextSource = "fixed" },
            new() { Id = "card2", Kind = "card", At = 2.6, Duration = 2.5, Path = "b.png", Text = "ところで…", TextSource = "fixed" },
            new() { Id = "card3", Kind = "card", At = 2.7, Duration = 2.5, Text = "話は変わって", TextSource = "fixed" },
            new() { Id = "card4", Kind = "card", At = 2.8, Duration = 2.5, Text = "私の文", TextSource = "user" },
            new() { Id = "tsukkomi1", Kind = "card", At = 2.9, Duration = 2.5, Text = "なんでやねん！", TextSource = "ai" },
        };
        var tel = caps.Append(new Telop { Id = "t9", Type = TelopType.Tsukkomi, Start = 1.5, End = 2.9, Text = "マジで!?" }).ToList();
        var llm = new CardLlm("""{"items":[{"card_id":"card1","text":"いや焦がしすぎ！"},{"card_id":"card2","text":"全部焦がしました！"},{"card_id":"card3","text":"なんでやねん"},{"card_id":"card4","text":"上書き"}]}""");
        var n = await InsertPlanner.AiTextAsync(llm, ins, tel, src, Ct);
        Assert.Equal(1, n);
        Assert.Equal(("いや焦がしすぎ！", "ai", false), (ins[0].Text, ins[0].TextSource, ins[0].Approved));   // the image card gets the viewer's line
        Assert.Equal("fixed", ins[1].TextSource);   // echo of the speaker's words
        Assert.Equal("fixed", ins[2].TextSource);   // repeat of an existing tsukkomi card
        Assert.Equal(("私の文", "user"), (ins[3].Text, ins[3].TextSource));
        Assert.DoesNotContain("card4", llm.LastUser);
        Assert.Contains("使用済み: 私の文 / なんでやねん！ / マジで!?", llm.LastUser);
        Assert.Equal("echo", TsukkomiService.ValidateText("全部焦がしました！", src));
        Assert.Null(TsukkomiService.ValidateText("イケてる！", src));   // colloquial reactions are not invented names
        Assert.Null(TsukkomiService.ValidateText("マジで!?", src));
        Assert.Null(TsukkomiService.ValidateText("ワクワク！", src));
        Assert.Equal("ungrounded", TsukkomiService.ValidateText("ディズニーかよ！", src));
    }

    async Task<string> MakeAsync(string name, string video, double tone, double gain, double dur, string vf = "null")
    {
        var f = Path.Combine(_dir, name);
        await Ff.RunFfmpegCheckedAsync(["-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", $"{video}:d={dur.ToString(IC)}", "-f", "lavfi", "-i", $"sine=f={tone.ToString(IC)}:d={dur.ToString(IC)}",
            "-vf", vf, "-af", $"volume={gain.ToString(IC)}", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", "aac", "-ar", "96000", "-shortest", f], Ct);
        return f;
    }

    async Task<(int R, int G, int B)> PixelAsync(string file, double t, string crop)
    {
        using var ms = new MemoryStream();
        await Ff.RunFfmpegAsync(["-hide_banner", "-loglevel", "error", "-ss", t.ToString("0.###", IC), "-i", file, "-frames:v", "1", "-vf", $"crop={crop},scale=1:1:flags=area", "-f", "rawvideo", "-pix_fmt", "rgb24", "-"], Ct, stdout: ms);
        var b = ms.ToArray(); return (b[0], b[1], b[2]);
    }

    async Task<double> YellowShareAsync(string file, double t, string crop)
    {
        using var ms = new MemoryStream();
        await Ff.RunFfmpegAsync(["-hide_banner", "-loglevel", "error", "-ss", t.ToString("0.###", IC), "-i", file, "-frames:v", "1", "-vf", $"crop={crop}", "-f", "rawvideo", "-pix_fmt", "rgb24", "-"], Ct, stdout: ms);
        var b = ms.ToArray(); int n = 0;
        for (int i = 0; i + 2 < b.Length; i += 3) if (b[i] > 200 && b[i + 1] > 170 && b[i + 2] < 90) n++;
        return n / (b.Length / 3.0);
    }

    async Task<double> RedShareAsync(string file, double t, string crop)
    {
        using var ms = new MemoryStream();
        await Ff.RunFfmpegAsync(["-hide_banner", "-loglevel", "error", "-ss", t.ToString("0.###", IC), "-i", file, "-frames:v", "1", "-vf", $"crop={crop}", "-f", "rawvideo", "-pix_fmt", "rgb24", "-"], Ct, stdout: ms);
        var b = ms.ToArray(); int n = 0;
        for (int i = 0; i + 2 < b.Length; i += 3) if (b[i] > 180 && b[i + 1] < 80 && b[i + 2] < 80) n++;
        return n / (b.Length / 3.0);
    }

    /// <summary>Share of pixels close to the image-less card panel colour 0x352044 (grey source frames never match: they have B ≈ G).</summary>
    async Task<double> PanelShareAsync(string file, double t, string crop)
    {
        using var ms = new MemoryStream();
        await Ff.RunFfmpegAsync(["-hide_banner", "-loglevel", "error", "-ss", t.ToString("0.###", IC), "-i", file, "-frames:v", "1", "-vf", $"crop={crop}", "-f", "rawvideo", "-pix_fmt", "rgb24", "-"], Ct, stdout: ms);
        var b = ms.ToArray(); int n = 0;
        for (int i = 0; i + 2 < b.Length; i += 3)
            if (Math.Abs(b[i] - 0x35) < 25 && Math.Abs(b[i + 1] - 0x20) < 25 && Math.Abs(b[i + 2] - 0x44) < 25 && b[i + 2] - b[i + 1] > 15) n++;
        return n / (b.Length / 3.0);
    }

    async Task<double> LufsAsync(string file, double t0, double t1)
    {
        var r = await Ff.RunFfmpegAsync(["-hide_banner", "-ss", t0.ToString("0.###", IC), "-t", (t1 - t0).ToString("0.###", IC), "-i", file, "-vn", "-af", "ebur128", "-f", "null", "-"], Ct);
        var m = System.Text.RegularExpressions.Regex.Matches(r.StdErr, @"I:\s+(-?[\d.]+) LUFS");
        return double.Parse(m[^1].Groups[1].Value, IC);
    }

    async Task<byte[]> FrameAsync(string file, double t)
    {
        using var ms = new MemoryStream();
        var result = await Ff.RunFfmpegAsync(["-hide_banner", "-loglevel", "error", "-ss", t.ToString(IC), "-i", file, "-frames:v", "1",
            "-vf", "crop=540:120:0:0", "-f", "rawvideo", "-pix_fmt", "rgb24", "-"], Ct, stdout: ms);
        Assert.True(result.ExitCode == 0, result.StdErr);
        return ms.ToArray();
    }

    async Task<double> ToneDbAsync(string file, double start, double frequency)
    {
        using var ms = new MemoryStream();
        var r = await Ff.RunFfmpegAsync(["-hide_banner", "-loglevel", "error", "-ss", start.ToString(IC), "-i", file, "-t", "0.5",
            "-vn", "-ac", "1", "-ar", "48000", "-f", "f32le", "-"], Ct, stdout: ms);
        Assert.True(r.ExitCode == 0, r.StdErr);
        var pcm = ms.ToArray(); int count = pcm.Length / 4;
        Assert.Equal(24000, count);
        double sin = 0, cos = 0;
        for (int i = 0; i < count; i++)
        {
            double phase = 2 * Math.PI * frequency * i / 48000;
            float sample = BitConverter.ToSingle(pcm, i * 4);
            sin += sample * Math.Sin(phase); cos += sample * Math.Cos(phase);
        }
        return 20 * Math.Log10(Math.Max(1e-12, Math.Sqrt(2 * (sin * sin + cos * cos)) / count));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("540x360")]   // other shape: shown whole over a blurred copy of itself
    [InlineData("540x960")]   // canvas shape: covers the screen
    public async Task Pause_card_has_music_text_and_exact_resume_with_or_without_registered_image(string? imageSize)
    {
        bool image = imageSize != null;
        var src = await MakeAsync("pause-source.mp4", "testsrc2=s=540x960:r=30", 330, 0.8, 8, "hue=s=0");
        var music = Path.Combine(_dir, "music.wav");
        await Ff.RunFfmpegCheckedAsync(["-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "sine=f=880:d=4", music], Ct);
        string? picture = null;
        int iw = 0, ih = 0;
        if (image)
        {
            picture = Path.Combine(_dir, $"card-{imageSize}.png");
            (iw, ih) = (int.Parse(imageSize!.Split('x')[0], IC), int.Parse(imageSize.Split('x')[1], IC));
            await Ff.RunFfmpegCheckedAsync(["-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", $"color=c=red:s={imageSize}",
                "-frames:v", "1", picture], Ct);
        }
        var p = Fixtures.Presets["P4"];
        var clips = new List<Clip> { C("body", 0, 8) with { Reframe = new ReframeSpec { Mode = "fit" } } };
        var original = new EditPlan
        {
            EditplanId = "pause", ProjectId = "p", Preset = p.Ref, Canvas = new Canvas(540, 960),
            Timeline = clips.ToList(), Audio = new AudioSpec { Master = "a1", Bgm = null, SfxEnabled = false },
        };
        InsertPlanner.SplitAt(clips, 4);
        var plan = original with
        {
            Timeline = clips,
            Inserts = [new Insert { Id = "pause", Kind = "card", At = 4, Duration = 2.5, Text = "そこ？", Bgm = "upbeat",
                Path = picture, Width = iw, Height = ih, RightsConfirmed = image, GainDb = 0 }],
        };
        var assets = new Dictionary<string, SourceAsset> { ["a1"] = new() { Id = "a1", ProjectId = "p", Path = src, Sha256 = "x",
            Media = new MediaInfo { Duration = 8, Width = 540, Height = 960, Fps = 30, AudioChannels = 1 } } };
        var renderer = new Renderer(Ff) { BgmResolver = _ => music };
        var baseline = await renderer.RenderAsync(original, p, assets, Path.Combine(_dir, "baseline.mp4"), preview: false, Ct);
        var output = await renderer.RenderAsync(plan, p, assets, Path.Combine(_dir, "pause.mp4"), preview: false, Ct);
        var probe = await Ff.RunProbeAsync(["-v", "error", "-select_streams", "v:0", "-show_entries", "stream=duration", "-of", "csv=p=0", output.Path], Ct);
        Assert.InRange(double.Parse(probe.StdOut.Trim(), IC), 10.5 - 1.0 / 30, 10.5 + 1.0 / 30);
        static double Error(byte[] a, byte[] b)
        {
            Assert.NotEmpty(a); Assert.Equal(a.Length, b.Length);
            return a.Zip(b).Average(x => Math.Abs(x.First - x.Second));
        }
        Assert.True(Error(await FrameAsync(output.Path, 4.3), await FrameAsync(output.Path, 6.2)) < 2, "source is frozen throughout the card");
        Assert.True(Error(await FrameAsync(output.Path, 6.7), await FrameAsync(baseline.Path, 4.2)) < 3, "resume at the original frame without skipping content");
        Assert.True(await YellowShareAsync(output.Path, 5.2, "432:200:54:300") > 0.01, "text is on the image/panel");
        if (image)
        {
            // full screen: the top and bottom bands (where the frozen scene showed around the old centred image) are the card image too
            Assert.True(await RedShareAsync(output.Path, 5.2, "540:120:0:0") > 0.95, "card image reaches the top edge");
            Assert.True(await RedShareAsync(output.Path, 5.2, "540:120:0:840") > 0.95, "card image reaches the bottom edge");
            Assert.True(await RedShareAsync(output.Path, 5.2, "540:960:0:0") > 0.8, "card image fills the screen apart from the text");
            Assert.True(await RedShareAsync(output.Path, 3.0, "540:960:0:0") < 0.01, "no card image before the card");
        }
        else
        {
            // full screen without an image too: the panel (not the frozen grey scene) reaches the top and bottom edges
            Assert.True(await PanelShareAsync(output.Path, 5.2, "540:120:0:0") > 0.9, "panel reaches the top edge");
            Assert.True(await PanelShareAsync(output.Path, 5.2, "540:120:0:840") > 0.9, "panel reaches the bottom edge");
            Assert.True(await PanelShareAsync(output.Path, 5.2, "540:960:0:0") > 0.75, "panel fills the screen apart from the text and frame");
            Assert.True(await PanelShareAsync(output.Path, 3.0, "540:960:0:0") < 0.01, "no panel before the card");
        }
        Assert.True(await ToneDbAsync(output.Path, 5, 880) > -35, "card BGM plays even when body BGM is none");
        Assert.True(await ToneDbAsync(output.Path, 5, 330) < -45, "source dialogue is paused");
        Assert.True(await ToneDbAsync(output.Path, 3, 330) > -35, "dialogue before the card");
        Assert.True(await ToneDbAsync(output.Path, 7, 330) > -35, "dialogue resumes after the card");
        Assert.True(await ToneDbAsync(output.Path, 7, 880) < -45, "card BGM stops on resume");
        Assert.Contains(new Interval(4, 6.5), Renderer.FinalAudio(plan).BgmMutes);
        var disabled = PlanEditor.Apply(plan, [new PlanOp("set_insert_enabled", "pause", Enabled: false)]);
        Assert.Equal(8, disabled.TotalDuration);
        Assert.Throws<FFmpegException>(() => new Renderer(Ff).ResolveInputs(plan, assets));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Image_pause_card_renders_white_outlined_text_clear_of_the_entire_picture(bool portrait, bool preview)
    {
        var canvas = portrait ? new Canvas() : Canvas.Landscape();
        var source = await MakeAsync("body.mp4", "color=c=gray:s=320x180:r=30", 330, 0.5, 2);
        var image = Path.Combine(_dir, "character.png");
        int iw = portrait ? 320 : 640, ih = 360;
        // A green face across the old text position, and a yellow stripe at the bottom edge to catch cropping.
        await Ff.RunFfmpegCheckedAsync(["-v", "error", "-y", "-f", "lavfi", "-i",
            $"color=c=blue:s={iw}x{ih},drawbox=x=iw/4:y=180:w=iw/2:h=90:c=lime:t=fill,drawbox=x=0:y=348:w=iw:h=12:c=yellow:t=fill",
            "-frames:v", "1", image], Ct);
        var p = Fixtures.Presets["P3"];
        var asset = new SourceAsset { Id = "a1", ProjectId = "p", Path = source, Sha256 = "x",
            Media = new() { Duration = 2, Width = 320, Height = 180, Fps = 30, AudioChannels = 1 } };
        var plan = new EditPlan
        {
            EditplanId = "image-pause", ProjectId = "p", Preset = p.Ref, Canvas = canvas,
            Timeline = [C("before", 0, 1), C("after", 1, 1)],
            Audio = new() { Master = asset.Id, SfxEnabled = false },
            Series = preview ? new() { Part = 1, Parts = 2, Label = "前編", Body = new(0, 2) } : null,
            Inserts = [new() { Id = "tsukkomi1", Kind = "card", At = 1, Duration = 2.5, Look = "pause",
                Text = portrait ? "肩書きの圧が強いにもほどがあると思う。" : "肩書きの圧が強い。",
                Path = image, Width = iw, Height = ih, RightsConfirmed = true }],
        };
        var result = await new Renderer(Ff).RenderAsync(plan, p, new Dictionary<string, SourceAsset> { [asset.Id] = asset },
            Path.Combine(_dir, "image-pause.mp4"), preview, Ct);
        using var frame = new MemoryStream();
        var read = await Ff.RunFfmpegAsync(["-v", "error", "-ss", "1.5", "-i", result.Path, "-frames:v", "1",
            "-f", "rawvideo", "-pix_fmt", "rgb24", "-"], Ct, stdout: frame);
        Assert.True(read.ExitCode == 0, read.StdErr);
        int w = canvas.Width / (preview ? 2 : 1), h = canvas.Height / (preview ? 2 : 1);
        Assert.Equal(w * h * 3, frame.Length);
        var rgb = frame.GetBuffer();
        int textFirst = h, textLast = -1, artFirst = h, artLast = -1, green = 0, yellow = 0, ink = 0, white = 0;
        for (int y = 0, k = 0; y < h; y++)
            for (int x = 0; x < w; x++, k += 3)
            {
                int r = rgb[k], g = rgb[k + 1], b = rgb[k + 2];
                bool dark = r < 80 && g < 80 && b < 80, bright = r > 248 && g > 248 && b > 248;
                if (dark || bright)
                {
                    textFirst = Math.Min(textFirst, y); textLast = y;
                    if (dark) ink++;
                    else white++;
                }
                if (Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b)) > 100)
                {
                    artFirst = Math.Min(artFirst, y); artLast = y;
                    if (r < 80 && g > 180 && b < 80) green++;
                    if (r > 180 && g > 180 && b < 80) yellow++;
                }
            }
        Assert.True(ink > 500 && white > 150, $"missing dark glyphs or white outline: {ink}, {white} pixels");
        Assert.True(green > 1000 && yellow > 500, "the face and edge stripe must survive the picture fit");
        Assert.True(portrait ? textLast < artFirst : textFirst > artLast,
            $"text rows {textFirst}–{textLast} overlap image rows {artFirst}–{artLast}");
        var safe = await new QaEngine(Ff).SafeZoneAsync(new QaContext(plan, p, Tr, [asset.Id], []), Path.Combine(_dir, "qa"), Ct);
        Assert.True(safe.Status == QaStatus.Pass, safe.Measured);
    }

    [Fact] // real FFmpeg: register a kit like C:\Work\HubRadio\OpeningClosing (720p, 96 kHz, both shapes), render opening + card + closing, verify by measurement
    public async Task Final_render_with_opening_card_and_closing_is_measured_correct()
    {
        var kitDir = Path.Combine(_dir, "kit"); Directory.CreateDirectory(kitDir);
        // loud green 9:16 opening, a 16:9 decoy, a blue 16:9-only closing (exercises the blurred-background fit), an unknown file
        File.Move(await MakeAsync("o1.mp4", "color=c=0x00C000:s=720x1280:r=30", 660, 0.9, 3), Path.Combine(kitDir, "Opening-9x16.mp4"));
        File.Move(await MakeAsync("o2.mp4", "color=c=0xC00000:s=1280x720:r=30", 660, 0.9, 3), Path.Combine(kitDir, "Opening-16x9.mp4"));
        File.Move(await MakeAsync("c1.mp4", "color=c=0x0000C0:s=1280x720:r=30", 440, 0.05, 2), Path.Combine(kitDir, "Closing-16x9.mp4"));
        File.Move(await MakeAsync("x.mp4", "color=c=gray:s=320x240:r=30", 440, 0.5, 2), Path.Combine(kitDir, "random.mp4"));
        var (kit, problems) = await BrandKitService.ScanAsync(Ff, [kitDir], true, 1.0, Ct);
        Assert.Contains(problems, x => x.Contains("random.mp4"));
        Assert.Equal(3, kit.Files.Count);
        Assert.All(kit.Files, f => Assert.InRange(f.Lufs, -60, 0));
        Assert.True(kit.Files.Single(f => f.Path.EndsWith("Opening-9x16.mp4")).Lufs > kit.Files.Single(f => f.Kind == "closing").Lufs + 20);

        var src = await MakeAsync("src.mp4", "testsrc2=s=1280x720:r=30", 330, 0.3, 130, "hue=s=0");   // grey, so only the card text is yellow
        var p = Fixtures.Presets["P4"];
        var media = new MediaInfo { Duration = 130, Width = 1280, Height = 720, Fps = 30, AudioChannels = 1 };
        var res = Solver.Plan([new Interval(74, 103)], Tr, Fixtures.Signals(Tr), p, media, "a1", ["300円の商品"]);
        var clips = res.Clips;
        var (packed, ins) = InsertPlanner.Plan(clips.ToList(), new JobOptions { Opening = true, Closing = true }, kit, new Canvas(), -14, null, []);
        double cardAt = clips.Take(2).Sum(c => c.Length);
        ins.Insert(1, new Insert { Id = "card1", Kind = "card", At = Math.Round(cardAt, 3), Duration = 1, Text = "いや長い！", TextSource = "user", Sfx = InsertPlanner.CardSfx, SourceT = clips[1].MasterOut });
        var plan = new EditPlan
        {
            EditplanId = "ep", ProjectId = "p", Preset = p.Ref, Timeline = packed, Inserts = ins,
            Telops = TelopBuilder.Build(packed, Tr, p, "あと2個", "300円の商品", ["300円の商品"], []),
            Audio = new AudioSpec { Master = "a1" },
        };
        Assert.Equal(3.0, plan.Inserts.Single(i => i.Id == "opening").Duration, 2);
        var assets = new Dictionary<string, SourceAsset> { ["a1"] = new() { Id = "a1", ProjectId = "p", Path = src, Sha256 = "x", Media = media } };
        var ctx = new QaContext(plan, p, Tr, ["a1"], []);
        var outp = await new Renderer(Ff).RenderAsync(plan, p, assets, Path.Combine(_dir, "final.mp4"), preview: false, Ct);
        var qa = await new QaEngine(Ff).RunAsync(ctx, outp.Path, preview: false, Path.Combine(_dir, "qa"), Ct);
        Assert.All(qa.Where(q => q.Hard), q => Assert.True(q.Status == QaStatus.Pass, $"{q.CheckId} {q.Measured} vs {q.Threshold}"));
        Assert.Equal(QaStatus.Pass, qa.Single(q => q.CheckId == "S-06").Status);   // the frozen card is not reported as a freeze

        var probe = await Ff.RunProbeAsync(["-v", "error", "-select_streams", "v:0", "-show_entries", "stream=duration", "-of", "csv=p=0", outp.Path], Ct);
        // frame-exact video: no drift from rounding each clip (the audio stream only adds AAC padding)
        Assert.InRange(double.Parse(probe.StdOut.Trim(), IC) - plan.TotalDuration, -0.034, 0.034);

        var spans = InsertMap.InsertSpans(InsertMap.Active(plan)).ToDictionary(x => x.Insert.Id);
        var (_, os, oe) = spans["opening"];
        Assert.Equal(packed.TakeWhile(c => c.Role == "teaser").Sum(c => c.Length), os, 3);   // P4 has a cold open: teaser first, then the title
        var op = await PixelAsync(outp.Path, (os + oe) / 2, "1080:1920:0:0");
        Assert.True(op.G > 150 && op.R < 60 && op.B < 60, $"opening should be the green 9:16 variant: {op}");
        var capBand = await PixelAsync(outp.Path, (os + oe) / 2, "1080:200:0:1150");
        Assert.True(capBand.G > 150 && capBand.R < 60, $"no caption over the opening: {capBand}");
        var (_, cs, ce) = spans["card1"];
        var yellow = await YellowShareAsync(outp.Path, (cs + ce) / 2, "560:160:210:726");
        Assert.True(yellow > 0.08, $"yellow card text expected, share {yellow:P1}");
        Assert.True(await YellowShareAsync(outp.Path, cs - 0.3, "560:160:210:726") < 0.01, "no card text before the card");
        var (_, ls, le) = spans["closing"];
        var mid = await PixelAsync(outp.Path, (ls + le) / 2, "200:200:440:860");
        Assert.True(mid.B > 150 && mid.R < 60, $"closing (fitted 16:9) in the middle: {mid}");

        // the picture cuts exactly where the plan says (telops, SFX and card text are timed from the plan)
        var cuts = System.Text.RegularExpressions.Regex.Matches((await Ff.RunFfmpegAsync(["-hide_banner", "-i", outp.Path, "-an", "-vf", "scale=135:-2,scdet=threshold=25", "-f", "null", "-"], Ct)).StdErr, @"lavfi\.scd\.time: ([\d.]+)")
            .Select(m => double.Parse(m.Groups[1].Value, IC)).ToList();
        foreach (var t in new[] { os, oe, ls })
            Assert.Contains(cuts, c => Math.Abs(c - t) <= 0.05);

        // the bumpers' own music sits at the same loudness as the body (normalised before mixing), not 15+ LU apart
        double lOpen = await LufsAsync(outp.Path, os + 0.2, oe - 0.2), lBody = await LufsAsync(outp.Path, oe + 0.5, cs - 0.2);
        Assert.True(Math.Abs(lOpen - lBody) < 4, $"opening {lOpen:F1} LUFS vs body {lBody:F1} LUFS");
    }
}
