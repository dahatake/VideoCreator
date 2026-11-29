using VideoCreator.Asr;
using VideoCreator.Models;
using VideoCreator.Pipeline;
using VideoCreator.Storage;

namespace VideoCreator.Tests;

public sealed class AcceptanceGenerationTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "vc-at14-" + Guid.NewGuid().ToString("N")[..8]);
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }

    [Theory]
    [InlineData(10, false)]
    [InlineData(27, true)]
    public async Task AT14_short_input_fails_and_one_feasible_scene_is_not_inflated(double duration, bool feasible)
    {
        var ff = Fixtures.Ff ?? throw new InvalidOperationException("run scripts/get-tools.ps1");
        Directory.CreateDirectory(_root);
        var src = Path.Combine(_root, "source.mp4");
        await ff.RunFfmpegCheckedAsync(["-nostdin", "-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", $"testsrc2=s=360x640:r=30:d={duration}",
            "-f", "lavfi", "-i", $"sine=f=330:d={duration}", "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", "-shortest", src], Ct);
        using var store = new Store(Path.Combine(_root, "data", "db.sqlite"));
        var project = new Project { Id = "p_at14", Name = "AT14", Directory = Path.Combine(_root, "project") };
        store.Put(Kinds.Project, project.Id, null, project);
        var asset = new SourceAsset { Id = "a", ProjectId = project.Id, Path = src, Sha256 = new string('a', 64), Media = Fixtures.Landscape(duration) with { Width = 360, Height = 640 } };
        store.Put(Kinds.Asset, asset.Id, project.Id, asset);
        store.Put(Kinds.Rights, "rights", project.Id, new RightsConfirmation { Id = "rights", ProjectId = project.Id, AssetId = asset.Id });
        var asr = new FixedTranscriber(duration);
        var runner = new PipelineRunner(new PipelineServices { Ff = ff, Store = store, Presets = Fixtures.Presets, DataDir = Path.Combine(_root, "data"), Asr = asr });
        var job = new Job { Id = "job", ProjectId = project.Id, PresetIds = ["P4"], Options = new JobOptions { Bgm = "none", Sfx = false } };
        var progress = new VideoCreator.Media.SyncProgress<JobUpdate>(_ => { });
        if (!feasible)
        {
            var ex = await Assert.ThrowsAsync<PipelineException>(() => runner.GenerateAsync(job, progress, Ct));
            Assert.Equal("E-SOL-INFEASIBLE", ex.Code);
            Assert.Equal("素材がP4の尺の下限（25秒）より短い", ex.Message);
            Assert.Equal(0, asr.Calls);
            Assert.Empty(store.List<Candidate>(Kinds.Candidate));
            return;
        }
        var result = await runner.GenerateAsync(job, progress, Ct);
        Assert.Equal(JobStatus.Ready, result.Status);
        var candidate = Assert.Single(store.List<Candidate>(Kinds.Candidate, job.Id));
        Assert.Single(result.CandidateIds);
        Assert.Contains(result.Warnings, w => w.Contains("候補は1本") && w.Contains("重複"));
        var plan = store.Get<EditPlan>(Kinds.EditPlan, candidate.EditPlanId!)!;
        Assert.InRange(plan.Duration, 25, 35);
        Assert.NotNull(candidate.PreviewRenderId);
        Assert.Equal(1, asr.Calls);
        Assert.True(File.Exists(store.Get<Render>(Kinds.Render, candidate.PreviewRenderId!)!.Path));
    }

    [Fact]
    public async Task Trimmed_series_and_shorts_render_only_from_the_saved_body()
    {
        var ff = Fixtures.Ff ?? throw new InvalidOperationException("run scripts/get-tools.ps1");
        Directory.CreateDirectory(_root);
        var src = Path.Combine(_root, "trimmed-source.mp4");
        await ff.RunFfmpegCheckedAsync(["-v", "error", "-y", "-f", "lavfi", "-i", "color=c=red:s=320x180:r=30:d=150",
            "-f", "lavfi", "-i", "sine=f=330:d=150", "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", "-shortest", src], Ct);
        var data = Path.Combine(_root, "data");
        using var store = new Store(Path.Combine(data, "db.sqlite"));
        var project = new Project { Id = "p_trim_modes", Name = "Trimmed output", Directory = Path.Combine(_root, "project") };
        var asset = new SourceAsset { Id = "main", ProjectId = project.Id, Path = src, Sha256 = new string('b', 64),
            Role = AssetRole.Main, Media = Fixtures.Landscape(150) with { Width = 320, Height = 180 } };
        store.Put(Kinds.Project, project.Id, null, project);
        store.Put(Kinds.Asset, asset.Id, project.Id, asset);
        store.Put(Kinds.Rights, "rights", project.Id, new RightsConfirmation { Id = "rights", ProjectId = project.Id, AssetId = asset.Id });
        var runner = new PipelineRunner(new() { Ff = ff, Store = store, Presets = Fixtures.Presets, DataDir = data, Asr = new FixedTranscriber(150) });
        var options = new JobOptions { Bgm = "none", Sfx = false, BodyTrim = new(asset.Id, 10.25, 139.75), Parts = 2, ShortCount = 1 };
        var progress = new VideoCreator.Media.SyncProgress<JobUpdate>(_ => { });
        var series = await runner.GenerateAsync(new Job { Id = "series", ProjectId = project.Id, PresetIds = ["P4"], Options = options }, progress, Ct);
        var shorts = await runner.GenerateAsync(new Job { Id = "short", ProjectId = project.Id, PresetIds = ["P12"], Options = options }, progress, Ct);

        EditPlan LoadPlan(string id)
        {
            var candidate = store.Get<Candidate>(Kinds.Candidate, id)!;
            Assert.NotNull(candidate.PreviewRenderId);
            var plan = store.Get<EditPlan>(Kinds.EditPlan, candidate.EditPlanId!)!;
            Assert.Null(plan.BodyRange);
            Assert.All(plan.Timeline, c =>
            {
                Assert.InRange(c.MasterIn, 10.25, 139.75);
                Assert.InRange(c.MasterOut, 10.25, 139.75 + 1e-8);
            });
            return plan;
        }

        Assert.Equal(2, series.CandidateIds.Count);
        var seriesPlans = series.CandidateIds.Select(LoadPlan).ToList();
        Assert.Equal([1, 2], seriesPlans.Select(p => p.Series!.Part));
        Assert.Equal(10.25, seriesPlans[0].Series!.Body.T0);
        Assert.Equal(139.75, seriesPlans[1].Series!.Body.T1);
        var shortPlan = LoadPlan(Assert.Single(shorts.CandidateIds));
        Assert.Null(shortPlan.Series);
        Assert.False(shortPlan.Canvas.IsLandscape);
        Assert.InRange(shortPlan.Duration, Fixtures.Presets["P12"].Target.Min, Fixtures.Presets["P12"].Target.Max);
    }

    sealed class FixedTranscriber(double duration) : ITranscriber
    {
        public int Calls;
        public string Name => "fixed-at14";
        public Task<Transcript> TranscribeAsync(string audio, double seconds, IReadOnlyList<string> dictionary, int speakers, CancellationToken ct)
        {
            Calls++;
            var words = Enumerable.Range(0, (int)duration).Select(i => new Word($"w{i}", i, i + 0.8, "話です。", 1)).ToList();
            return Task.FromResult(new Transcript { Provider = Name, Duration = duration, Words = words,
                Sentences = words.Select((w, i) => new Sentence(i, w.T0, w.T1, w.Text, w.Speaker, i, i)).ToList() });
        }
    }

    [Fact]
    public async Task Pip_generation_persists_a_synced_two_source_plan_and_preview_without_covering_unknown_faces()
    {
        var ff = Fixtures.Ff ?? throw new InvalidOperationException("run scripts/get-tools.ps1");
        Directory.CreateDirectory(_root);
        var mainFile = Path.Combine(_root, "main.mp4");
        var screenFile = Path.Combine(_root, "screen.mp4");
        await ff.RunFfmpegCheckedAsync(["-v", "error", "-y", "-f", "lavfi", "-i", "color=c=red:s=360x640:r=30:d=27",
            "-f", "lavfi", "-i", "sine=f=330:d=27", "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", "-shortest", mainFile], Ct);
        await ff.RunFfmpegCheckedAsync(["-v", "error", "-y", "-f", "lavfi", "-i", "color=c=blue:s=640x360:r=30:d=29",
            "-c:v", "libx264", "-preset", "ultrafast", screenFile], Ct);
        using var store = new Store(Path.Combine(_root, "data", "db.sqlite"));
        var project = new Project { Id = "p_pip", Name = "PiP", Directory = Path.Combine(_root, "project") };
        store.Put(Kinds.Project, project.Id, null, project);
        var main = new SourceAsset
        {
            Id = "m", ProjectId = project.Id, Path = mainFile, Sha256 = new string('a', 64), Role = AssetRole.Main,
            Media = Fixtures.Landscape(27) with { Width = 360, Height = 640 },
        };
        var screen = main with
        {
            Id = "s", Path = screenFile, Sha256 = new string('b', 64), Role = AssetRole.Screen,
            Media = Fixtures.Landscape(29) with { Width = 640, Height = 360, AudioChannels = 0 },
            SyncOffset = 2, SyncConfidence = 9999, SyncMethod = "manual", PipScenes = [new(6, 14)],
        };
        foreach (var a in new[] { main, screen })
        {
            store.Put(Kinds.Asset, a.Id, project.Id, a);
            store.Put(Kinds.Rights, "r_" + a.Id, project.Id, new RightsConfirmation { Id = "r_" + a.Id, ProjectId = project.Id, AssetId = a.Id });
        }
        var runner = new PipelineRunner(new PipelineServices
        {
            Ff = ff, Store = store, Presets = Fixtures.Presets, DataDir = Path.Combine(_root, "data"), Asr = new FixedTranscriber(27),
        });
        var job = new Job { Id = "job_pip", ProjectId = project.Id, PresetIds = ["P11"], Options = new JobOptions { Bgm = "none", Sfx = false } };
        var progress = new VideoCreator.Media.SyncProgress<JobUpdate>(_ => { });
        var result = await runner.GenerateAsync(job, progress, Ct);
        Assert.Equal(JobStatus.Ready, result.Status);
        Assert.NotEmpty(result.CandidateIds);
        foreach (var candidate in store.List<Candidate>(Kinds.Candidate, job.Id))
        {
            var plan = store.Get<EditPlan>(Kinds.EditPlan, candidate.EditPlanId!)!;
            Assert.Equal("m", plan.Audio.Master);
            Assert.Contains(plan.Timeline, c => c.AssetId == "m");
            Assert.Contains(plan.Timeline, c => c.AssetId == "s");
            Assert.DoesNotContain(plan.Timeline, c => c.Pip != null);
            Assert.All(plan.Timeline.Where(c => c.AssetId == "s"), c =>
            {
                Assert.InRange(c.SrcIn, 6, 14);
                Assert.InRange(c.SrcOut, 6, 14.001);
                Assert.Equal(c.MasterIn + 2, c.SrcIn, 3);
            });
            Assert.True(File.Exists(store.Get<Render>(Kinds.Render, candidate.PreviewRenderId!)!.Path));
        }
    }
}
