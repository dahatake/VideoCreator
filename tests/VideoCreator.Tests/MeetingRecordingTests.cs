using System.Globalization;
using VideoCreator.Asr;
using VideoCreator.Media;
using VideoCreator.Models;
using VideoCreator.Pipeline;
using VideoCreator.Rendering;
using VideoCreator.Storage;

namespace VideoCreator.Tests;

/// <summary>
/// Teams / Zoom / Webex / Google Meet recordings: the participant tiles beside the shared screen are left out, and every final file is HD with
/// audio no worse than the source. Verified on a synthetic Teams-style recording whose tiles have a colour nothing else uses.
/// </summary>
public sealed class MeetingRecordingTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "vc-meet-" + Guid.NewGuid().ToString("N")[..8]);
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }

    static readonly (double, double, double, double) Share = (24 / 960.0, 60 / 540.0, 744 / 960.0, 465 / 540.0);

    [Fact] // a moment of gallery view or a spotlight must not move the crop; it only shortens the time the share is on screen
    public void Layout_follows_the_box_most_frames_agree_on_and_reports_when_the_share_is_shown()
    {
        var frames = new List<(double, (double, double, double, double)?)>();
        for (int i = 0; i < 30; i++)
            frames.Add((i * 2.0, i is >= 10 and < 15 ? (0.05, 0.05, 0.95, 0.95) : i is >= 20 and < 22 ? null : (Share.Item1 + (i % 2) * 0.004, Share.Item2, Share.Item3, Share.Item4)));
        var r = MeetingLayout.Analyze(frames, 960, 540, 60, 2);
        Assert.Equal("share", r.Status);
        Assert.NotNull(r.Crop);
        Assert.InRange(r.Crop.X, 22, 26);
        Assert.InRange(r.Crop.X + r.Crop.W, 742, 746);   // ends before the participant column (x ≥ 790)
        Assert.InRange(r.Crop.Y, 58, 62);
        Assert.InRange(r.Crop.Y + r.Crop.H, 463, 467);
        Assert.True(r.Crop.W % 2 == 0 && r.Crop.H % 2 == 0);
        Assert.Equal(23 / 30.0, r.Coverage, 3);
        Assert.Equal([new Interval(0, 19), new(29, 39), new(43, 59)], r.Shares);
    }

    [Fact]
    public void Gallery_only_or_full_frame_recordings_are_not_cropped()
    {
        var none = Enumerable.Range(0, 20).Select(i => (i * 2.0, ((double, double, double, double)?)null)).ToList();
        Assert.Equal("none", MeetingLayout.Analyze(none, 1920, 1080, 40, 2).Status);
        // every frame a different layout: no steady shared screen
        var moving = Enumerable.Range(0, 20).Select(i => (i * 2.0, ((double, double, double, double)?)(0.03 * i, 0.1, 0.03 * i + 0.3, 0.6))).ToList();
        Assert.Equal("none", MeetingLayout.Analyze(moving, 1920, 1080, 40, 2).Status);
        var full = Enumerable.Range(0, 20).Select(i => (i * 2.0, ((double, double, double, double)?)(0.002, 0.004, 0.998, 0.996))).ToList();
        var r = MeetingLayout.Analyze(full, 1920, 1080, 40, 2);
        Assert.Equal("full", r.Status);
        Assert.Null(r.Crop);
    }

    [Theory] // Zoom ≈ black, Teams #1f1f1f, Google Meet #202124, a lighter tile column beside the share
    [InlineData(8)]
    [InlineData(31)]
    [InlineData(33)]
    [InlineData(48)]
    public void Shared_screen_is_found_on_each_meeting_apps_background(int background)
    {
        var g = new byte[640 * 360];
        Array.Fill(g, (byte)background);
        for (int y = 40; y < 310; y++) for (int x = 16; x < 496; x++) g[y * 640 + x] = (byte)(y % 40 is >= 20 and < 24 ? 40 : 235);
        for (int t = 0; t < 4; t++)
            for (int y = 40 + t * 70; y < 100 + t * 70; y++) for (int x = 526; x < 624; x++)
                g[y * 640 + x] = (byte)((x - 575) * (x - 575) + (y - 70 - t * 70) * (y - 70 - t * 70) < 400 ? 150 : background + 8);
        var b = ScreenScenes.ContentBox(g, meetingBackground: true);
        Assert.NotNull(b);
        Assert.Equal(16 / 640.0, b.Value.X0, 2);
        Assert.Equal(496 / 640.0, b.Value.X1, 2);
        Assert.Equal(40 / 360.0, b.Value.Y0, 2);
        Assert.Equal(310 / 360.0, b.Value.Y1, 2);
    }

    [Theory] // AAC never below 256 kb/s (transparent for stereo), and never below the source's bitrate up to AAC's useful ceiling
    [InlineData(0, 256)]
    [InlineData(96_000, 256)]
    [InlineData(320_000, 320)]
    [InlineData(330_000, 352)]
    [InlineData(2_000_000, 512)]
    public void Final_audio_bitrate_is_at_least_the_source(long source, int expected) => Assert.Equal(expected, Renderer.FinalAudioKbps(source));

    [Theory] // codec choice: lossy up to 48 kHz / 512 kb/s stays AAC 48 kHz; lossless, hi-res or very high bitrate sources get FLAC at their own rate
    [InlineData("aac", 48000, 96_000, false, 48000)]
    [InlineData("aac", 44100, 320_000, false, 48000)]
    [InlineData("opus", 48000, 510_000, false, 48000)]
    [InlineData("ac3", 48000, 640_000, true, 48000)]
    [InlineData("pcm_s24le", 48000, 2_304_000, true, 48000)]
    [InlineData("flac", 44100, 0, true, 48000)]
    [InlineData("aac", 96000, 256_000, true, 96000)]
    [InlineData("pcm_s32le", 384000, 0, true, 192000)]
    public void Final_audio_format_is_never_below_the_source(string codec, int rate, long bps, bool lossless, int outRate)
    {
        var f = Renderer.FinalAudioFormat(new MediaInfo { AudioChannels = 2, AudioCodec = codec, AudioSampleRate = rate, AudioBitrate = bps });
        Assert.Equal((lossless, outRate), (f.Lossless, f.SampleRate));
        Assert.Contains(lossless ? "flac" : "aac", f.Args);
    }

    [Fact]
    public async Task A_Teams_recording_is_generated_from_the_shared_screen_only_and_exported_in_HD_with_better_audio()
    {
        const double duration = 30;
        var ff = Fixtures.Ff ?? throw new InvalidOperationException("run scripts/get-tools.ps1");
        Directory.CreateDirectory(_root);
        // 960×540 (below HD) Teams layout: a slide on the dark app background, participant tiles (magenta) in a column on the right
        var src = Path.Combine(_root, "teams.mp4");
        var draw = string.Join(",",
            "drawbox=x=24:y=60:w=720:h=405:color=white:t=fill",
            "drawbox=x=60:y=120:w=600:h=14:color=0x303030:t=fill", "drawbox=x=60:y=200:w=480:h=14:color=0x303030:t=fill",
            "drawbox=x=60:y=280:w=520:h=14:color=0x303030:t=fill",
            "drawbox=x=790:y=60:w=140:h=80:color=magenta:t=fill", "drawbox=x=790:y=160:w=140:h=80:color=magenta:t=fill",
            "drawbox=x=790:y=260:w=140:h=80:color=magenta:t=fill");
        await ff.RunFfmpegCheckedAsync(["-nostdin", "-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", $"color=c=0x1f1f1f:s=960x540:r=30:d={duration}",
            "-f", "lavfi", "-i", $"sine=f=330:r=48000:d={duration}", "-vf", draw, "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
            "-c:a", "aac", "-b:a", "96k", "-ac", "2", "-shortest", src], Ct);
        var media = await new MediaProbe(ff).ProbeAsync(src, Ct);
        Assert.InRange(media.AudioBitrate, 60_000, 130_000);

        var data = Path.Combine(_root, "data");
        using var store = new Store(Path.Combine(data, "db.sqlite"));
        var project = new Project { Id = "p_meet", Name = "meeting", Directory = Path.Combine(_root, "project") };
        store.Put(Kinds.Project, project.Id, null, project);
        var asset = new SourceAsset { Id = "a", ProjectId = project.Id, Path = src, Sha256 = new string('c', 64), Media = media, MeetingRecording = true };
        store.Put(Kinds.Asset, asset.Id, project.Id, asset);
        store.Put(Kinds.Rights, "rights", project.Id, new RightsConfirmation { Id = "rights", ProjectId = project.Id, AssetId = asset.Id });
        var runner = new PipelineRunner(new PipelineServices { Ff = ff, Store = store, Presets = Fixtures.Presets, DataDir = data, Asr = new SecondsTranscriber(duration) });
        var job = await runner.GenerateAsync(new Job { Id = "job", ProjectId = project.Id, PresetIds = ["P4"], Options = new JobOptions { Bgm = "none", Sfx = false } },
            new SyncProgress<JobUpdate>(_ => { }), Ct);
        Assert.Equal(JobStatus.Ready, job.Status);
        Assert.Contains(job.Warnings, w => w.Contains("画面共有の部分"));

        var used = store.Get<SourceAsset>(Kinds.Asset, asset.Id)!;
        Assert.NotNull(used.MeetingView);
        Assert.Equal(src, used.MeetingView.OriginalPath);
        Assert.NotEqual(src, used.Path);
        var crop = used.MeetingView.Crop;
        Assert.True(crop.X + crop.W <= 790, $"crop {crop} reaches the participant tiles");
        Assert.True(crop.W >= 700 && crop.H >= 390, $"crop {crop} cuts the shared screen");
        Assert.Equal((crop.W, crop.H), (used.Media.Width, used.Media.Height));
        Assert.InRange(used.Media.Duration, duration - 0.25, duration + 0.25);
        Assert.Equal(2, used.Media.AudioChannels);

        var candidate = Assert.Single(store.List<Candidate>(Kinds.Candidate, job.Id));
        var plan = store.Get<EditPlan>(Kinds.EditPlan, candidate.EditPlanId!)!;
        Assert.Equal(used.ViewFolder, plan.SourceViews![asset.Id]);
        var render = await runner.RenderAsync(plan, preview: false, Ct, exportBaseName: "meeting");
        var output = await new MediaProbe(ff).ProbeAsync(render.Path, Ct);
        Assert.True(output.Width >= 1920 && output.Height >= 1080, $"{output.Width}×{output.Height}");
        Assert.True(output.AudioBitrate >= 240_000, $"audio {output.AudioBitrate} b/s");
        Assert.Equal(48000, output.AudioSampleRate);
        Assert.Equal(0, await MagentaPixelsAsync(ff, render.Path, plan.Duration / 2));
        Assert.True(await MagentaPixelsAsync(ff, src, duration / 2) > 100, "fixture: the source shows the tiles");

        // participants kept: the next generation works on the registered picture again (plans made from the copy are refused)
        store.Put(Kinds.Asset, asset.Id, project.Id, used.Registered() with { KeepParticipants = true });
        var stale = await Assert.ThrowsAsync<PipelineException>(() => runner.RenderAsync(plan, preview: true, Ct));
        Assert.Equal("E-PLAN-STALE", stale.Code);
    }

    static async Task<int> MagentaPixelsAsync(FFmpeg ff, string file, double t)
    {
        var raw = new MemoryStream();
        var r = await ff.RunFfmpegAsync(["-v", "error", "-nostdin", "-ss", t.ToString("0.###", CultureInfo.InvariantCulture), "-i", file, "-frames:v", "1",
            "-vf", "scale=320:180:flags=area", "-f", "rawvideo", "-pix_fmt", "rgb24", "-"], Ct, stdout: raw);
        Assert.Equal(0, r.ExitCode);
        var px = raw.ToArray();
        int n = 0;
        for (int i = 0; i + 2 < px.Length; i += 3) if (px[i] > 170 && px[i + 1] < 90 && px[i + 2] > 170) n++;
        return n;
    }

    sealed class SecondsTranscriber(double duration) : ITranscriber
    {
        public string Name => "seconds";
        public Task<Transcript> TranscribeAsync(string audio, double seconds, IReadOnlyList<string> dictionary, int speakers, CancellationToken ct)
        {
            var words = Enumerable.Range(0, (int)duration).Select(i => new Word($"w{i}", i, i + 0.8, "話です。", 1)).ToList();
            return Task.FromResult(new Transcript { Provider = Name, Duration = duration, Words = words,
                Sentences = words.Select((w, i) => new Sentence(i, w.T0, w.T1, w.Text, w.Speaker, i, i)).ToList() });
        }
    }
}
