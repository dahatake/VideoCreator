using VideoCreator.Asr;
using VideoCreator.Models;
using VideoCreator.Pipeline;
using VideoCreator.Selection;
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
        var updates = new List<JobUpdate>();
        var progress = new VideoCreator.Media.SyncProgress<JobUpdate>(updates.Add);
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
        Assert.Contains(updates, u => u.Stage == JobStatus.Planning && u.Step?.StartsWith("自動チェックの修正をしています", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task Trimmed_series_and_shorts_render_only_from_the_saved_body()
    {
        var ff = Fixtures.Ff ?? throw new InvalidOperationException("run scripts/get-tools.ps1");
        Directory.CreateDirectory(_root);
        var src = Path.Combine(_root, "trimmed-source.mp4");
        const int duration = 210;
        const double trimStart = 10.25, trimEnd = 199.75;
        await ff.RunFfmpegCheckedAsync(["-v", "error", "-y", "-f", "lavfi", "-i", $"color=c=red:s=320x180:r=30:d={duration}",
            "-f", "lavfi", "-i", $"sine=f=330:d={duration}", "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", "-shortest", src], Ct);
        var data = Path.Combine(_root, "data");
        using var store = new Store(Path.Combine(data, "db.sqlite"));
        var project = new Project { Id = "p_trim_modes", Name = "Trimmed output", Directory = Path.Combine(_root, "project") };
        var asset = new SourceAsset { Id = "main", ProjectId = project.Id, Path = src, Sha256 = new string('b', 64),
            Role = AssetRole.Main, Media = Fixtures.Landscape(duration) with { Width = 320, Height = 180 } };
        store.Put(Kinds.Project, project.Id, null, project);
        store.Put(Kinds.Asset, asset.Id, project.Id, asset);
        store.Put(Kinds.Rights, "rights", project.Id, new RightsConfirmation { Id = "rights", ProjectId = project.Id, AssetId = asset.Id });
        // Headline telops must be grounded AI summaries (E-TELOP-SUMMARY without AI), so the series needs a summary-capable model.
        PipelineRunner Runner(int concurrency) => new(new() { Ff = ff, Store = store, Presets = Fixtures.Presets, DataDir = data,
            Asr = new FixedTranscriber(duration), Llm = new SummarySelector(), SeriesPreviewConcurrency = concurrency });
        var runner = Runner(1);
        var options = new JobOptions { Bgm = "none", Sfx = false, BodyTrim = new(asset.Id, trimStart, trimEnd), Parts = 3, ShortCount = 1 };
        var progress = new VideoCreator.Media.SyncProgress<JobUpdate>(_ => { });
        var seriesJob = new Job { Id = "series", ProjectId = project.Id, PresetIds = ["P4"], Options = options };
        var serial = await runner.GenerateAsync(seriesJob, progress, Ct);
        string? earlyId = null;
        Job? planned = null;
        var updates = new List<JobUpdate>();
        using var pause = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Runner(2).GenerateAsync(seriesJob with { Id = "series-two" },
            new VideoCreator.Media.SyncProgress<JobUpdate>(u =>
            {
                updates.Add(u);
                planned ??= u.PlannedJob;
                if (earlyId != null || u.FirstPreviewId == null) return;
                earlyId = u.FirstPreviewId;
                Assert.Equal(JobStatus.Previewing, u.Stage);
                var ready = Assert.Single(store.List<Candidate>(Kinds.Candidate, u.JobId), c => c.PreviewRenderId != null);
                Assert.Equal(1, ready.Series!.Part);
                Assert.Equal(earlyId, ready.PreviewRenderId);
                var render = store.Get<Render>(Kinds.Render, earlyId)!;
                Assert.True(File.Exists(render.Path));
                Assert.NotEmpty(render.Qa);
                pause.Cancel();
            }), pause.Token));
        Assert.NotNull(planned);
        var first = store.Get<Candidate>(Kinds.Candidate, planned.CandidateIds[0])!;
        var firstPlan = store.Get<EditPlan>(Kinds.EditPlan, first.EditPlanId!)!;
        var edited = firstPlan with { Audio = firstPlan.Audio with { SfxEnabled = !firstPlan.Audio.SfxEnabled } };
        store.Put(Kinds.EditPlan, edited.EditplanId, project.Id, edited);
        var parallel = await Runner(2).GenerateAsync(planned with { FirstPreviewId = earlyId },
            new VideoCreator.Media.SyncProgress<JobUpdate>(updates.Add), Ct);
        Assert.Equal(planned.CandidateIds, parallel.CandidateIds);
        Assert.Equal(edited.Audio.SfxEnabled, store.Get<EditPlan>(Kinds.EditPlan, edited.EditplanId)!.Audio.SfxEnabled);
        Assert.Equal(earlyId, store.Get<Candidate>(Kinds.Candidate, first.Id)!.PreviewRenderId);
        var shorts = await runner.GenerateAsync(new Job { Id = "short", ProjectId = project.Id, PresetIds = ["P12"], Options = options }, progress, Ct);

        EditPlan LoadPlan(string id)
        {
            var candidate = store.Get<Candidate>(Kinds.Candidate, id)!;
            Assert.NotNull(candidate.PreviewRenderId);
            var plan = store.Get<EditPlan>(Kinds.EditPlan, candidate.EditPlanId!)!;
            Assert.Null(plan.BodyRange);
            Assert.All(plan.Timeline, c =>
            {
                Assert.InRange(c.MasterIn, trimStart, trimEnd);
                Assert.InRange(c.MasterOut, trimStart, trimEnd + 1e-8);
            });
            return plan;
        }

        Assert.NotNull(earlyId);
        Assert.Equal(earlyId, parallel.FirstPreviewId);
        Assert.Equal(updates.Select(u => u.Progress).Order(), updates.Select(u => u.Progress));
        Assert.Contains(updates, u => u.Step == "全話のプレビュー" && u.StepProgress == 1);
        var seriesPlans = parallel.CandidateIds.Select(LoadPlan).ToList();
        Assert.Equal([1, 2, 3], seriesPlans.Select(p => p.Series!.Part));
        Assert.Equal(trimStart, seriesPlans[0].Series!.Body.T0);
        Assert.Equal(trimEnd, seriesPlans[^1].Series!.Body.T1);
        async Task<string> DecodedHash(string candidateId)
        {
            var c = store.Get<Candidate>(Kinds.Candidate, candidateId)!;
            var file = store.Get<Render>(Kinds.Render, c.PreviewRenderId!)!.Path;
            return (await ff.RunFfmpegCheckedAsync(["-v", "error", "-i", file, "-map", "0:v:0", "-map", "0:a:0",
                "-c:v", "rawvideo", "-threads:v", "1", "-c:a", "pcm_s16le", "-f", "streamhash", "-"], Ct)).StdOut;
        }
        Assert.Equal(serial.CandidateIds.Count, parallel.CandidateIds.Count);
        foreach (var (left, right) in serial.CandidateIds.Zip(parallel.CandidateIds))
        {
            var expected = await DecodedHash(left);
            Assert.Equal(2, expected.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Count(line => char.IsAsciiDigit(line[0])));
            Assert.Equal(expected, await DecodedHash(right));
        }
        TestContext.Current.TestOutputHelper?.WriteLine($"Synthetic series preview seconds: serial={serial.StageSeconds["preview"]:F2}, two slots={parallel.StageSeconds["preview"]:F2}");
        var shortPlan = LoadPlan(Assert.Single(shorts.CandidateIds));
        Assert.Null(shortPlan.Series);
        Assert.False(shortPlan.Canvas.IsLandscape);
        Assert.InRange(shortPlan.Duration, Fixtures.Presets["P12"].Target.Min, Fixtures.Presets["P12"].Target.Max);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Generation_preserves_summary_errors_instead_of_reporting_no_feasible_ranges(bool series, bool partial)
    {
        var ff = Fixtures.Ff ?? throw new InvalidOperationException("run scripts/get-tools.ps1");
        Directory.CreateDirectory(_root);
        var src = Path.Combine(_root, "summary-source.mp4");
        await ff.RunFfmpegCheckedAsync(["-v", "error", "-y", "-f", "lavfi", "-i", "color=c=red:s=160x90:r=10:d=150",
            "-f", "lavfi", "-i", "sine=f=330:d=150", "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", "-shortest", src], Ct);
        var data = Path.Combine(_root, "data");
        using var store = new Store(Path.Combine(data, "db.sqlite"));
        var project = new Project { Id = "p_summary", Name = "Summary failure", Directory = Path.Combine(_root, "project") };
        var asset = new SourceAsset { Id = "main", ProjectId = project.Id, Path = src, Sha256 = new string('c', 64),
            Role = AssetRole.Main, Media = Fixtures.Landscape(150) with { Width = 160, Height = 90, Fps = 10 } };
        store.Put(Kinds.Project, project.Id, null, project);
        store.Put(Kinds.Asset, asset.Id, project.Id, asset);
        store.Put(Kinds.Rights, "rights", project.Id, new RightsConfirmation { Id = "rights", ProjectId = project.Id, AssetId = asset.Id });
        var runner = new PipelineRunner(new() { Ff = ff, Store = store, Presets = Fixtures.Presets, DataDir = data,
            Asr = new FixedTranscriber(150), Llm = partial ? new FailingFirstSummarySelector() : null });
        var job = new Job { Id = "summary", ProjectId = project.Id, PresetIds = ["P4"],
            Options = new() { Bgm = "none", Sfx = false, BodyTrim = new(asset.Id, 0, 150), Parts = series ? 2 : null, SceneDescriptions = true } };

        var error = await Assert.ThrowsAsync<PipelineException>(() =>
            runner.GenerateAsync(job, new VideoCreator.Media.SyncProgress<JobUpdate>(_ => { }), Ct));

        Assert.Equal("E-TELOP-SUMMARY", error.Code);
        Assert.Contains(partial ? "全角換算" : "AI 接続が必要", error.Message);
        Assert.DoesNotContain("条件を満たす区間が見つかりませんでした", error.Message);
        Assert.Equal(partial ? 1 : 0, store.List<Candidate>(Kinds.Candidate, job.Id).Count);
        Assert.Empty(store.List<Render>(Kinds.Render));
    }

    sealed class FailingFirstSummarySelector : IHighlightSelector
    {
        int _calls;
        public string Name => "test";
        public string Model => "test";
        public Task<LlmResult> SelectAsync(string system, string user, CancellationToken ct) => throw new NotSupportedException();
        public Task<string> CompleteJsonAsync(string system, string user, string schemaName, string wireSchema, CancellationToken ct)
        {
            if (schemaName != "scene_descriptions") return Task.FromResult("{}");
            if (++_calls > 3) return Task.FromResult(SummarySelector.Response(user));
            using var input = System.Text.Json.JsonDocument.Parse(user.Split("\n次の不適合")[0]);
            return Task.FromResult(System.Text.Json.JsonSerializer.Serialize(new
            {
                items = input.RootElement.EnumerateArray().Select(i => new
                {
                    index = i.GetProperty("index").GetInt32(), text = new string('広', 37) + "です。",
                }),
            }));
        }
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
