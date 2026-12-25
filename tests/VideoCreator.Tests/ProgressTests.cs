using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using VideoCreator.App;
using VideoCreator.Asr;
using VideoCreator.Media;
using VideoCreator.Models;
using VideoCreator.Pipeline;
using VideoCreator.Planning;
using VideoCreator.Rendering;
using VideoCreator.Selection;
using VideoCreator.Storage;

namespace VideoCreator.Tests;

/// <summary>Progress shown on screen is measured from ffmpeg's own -progress output, never moves backwards, and reaches 100%.</summary>
public sealed class ProgressTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "vc-pg-" + Guid.NewGuid().ToString("N")[..8]);
    string Data => Path.Combine(_dir, "data");
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    static FFmpeg Ff => Fixtures.Ff ?? throw new InvalidOperationException("run scripts/get-tools.ps1");

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    sealed class Recorder<T> : IProgress<T>
    {
        public List<T> Values { get; } = [];
        public void Report(T value) { lock (Values) Values.Add(value); }
    }

    [Fact]
    public void Meter_parses_ffmpeg_progress_lines_monotonically_and_throttled()
    {
        var rec = new Recorder<double>();
        var m = new FFmpeg.ProgressMeter(rec, 10);
        foreach (var l in new[] { "frame=1", "out_time_us=N/A", "out_time_us=1000000", "out_time_ms=1001000", "out_time_us=500000", "out_time_us=5000000",
                     "speed=2x", "progress=continue", "out_time_us=12000000", "progress=end", "progress=end" })
            m.Line(l);
        // 0.1 → (0.1001 below the 1% step) → (0.05 backwards ignored) → 0.5 → capped 0.999 until progress=end → 1 once
        Assert.Equal([0.1, 0.5, 0.999, 1.0], rec.Values);
    }

    [Fact]
    public void Meter_idle_time_starts_at_the_first_report_and_resets_only_when_output_time_advances()
    {
        var m = new FFmpeg.ProgressMeter(new Recorder<double>(), 10);
        m.Line("out_time_us=N/A", 0);
        Assert.Null(m.Idle(60_000));
        m.Line("progress=continue", 1_000);
        m.Line("out_time_us=2000000", 2_000);
        m.Line("progress=continue", 2_000);
        m.Line("out_time_us=2000000", 9_000);
        m.Line("progress=continue", 9_000);
        Assert.Equal(TimeSpan.FromSeconds(8), m.Idle(10_000));
        m.Line("out_time_us=2500000", 10_000);
        Assert.Equal(TimeSpan.Zero, m.Idle(10_000));
    }

    [Fact]
    public async Task Ffmpeg_whose_output_time_stops_advancing_is_killed_and_reported_as_stalled()
    {
        var ff = new FFmpeg(Path.GetDirectoryName(Ff.FfmpegPath)!, Ff.FontsDir) { StallTimeout = TimeSpan.FromSeconds(2) };
        var sw = System.Diagnostics.Stopwatch.StartNew();
        // arealtime at 1/10000 speed: the first audio frame passes, the next one would take minutes while ffmpeg keeps reporting the same out_time
        var e = await Assert.ThrowsAsync<FFmpegException>(() => ff.RunFfmpegAsync(["-hide_banner", "-f", "lavfi", "-i", "sine=d=600", "-af", "arealtime=speed=0.0001", "-f", "null", "-"],
            Ct, progress: new Recorder<double>(), duration: 600));
        Assert.True(e.Stalled);
        Assert.InRange(sw.Elapsed.TotalSeconds, 2, 60);
    }

    [Fact]
    public async Task Noise_floor_keeps_digital_silence_from_reaching_the_encoder_inaudibly_and_reproducibly()
    {
        var ff = new FFmpeg(Path.GetDirectoryName(Ff.FfmpegPath)!, Ff.FontsDir);
        string[] Graph(string tail) => ["-hide_banner", "-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo:d=3",
            "-filter_complex", $"[0:a]anull[x];{Renderer.NoiseFloor("x", 48000, "y")};[y]{tail}", "-f", "null", "-"];
        var stats = await ff.RunFfmpegAsync(Graph("astats=measure_perchannel=none:measure_overall=Peak_level+Zero_crossings"), Ct);
        var peak = double.Parse(Regex.Match(stats.StdErr, @"Peak level dB: (\S+)").Groups[1].Value, CultureInfo.InvariantCulture);
        Assert.InRange(peak, -125, -119);
        var a = await ff.RunFfmpegAsync([.. Graph("anull")[..^3], "-f", "md5", "-"], Ct);
        var b = await ff.RunFfmpegAsync([.. Graph("anull")[..^3], "-f", "md5", "-"], Ct);
        Assert.Matches("MD5=", a.StdOut);
        Assert.Equal(a.StdOut, b.StdOut);
    }

    sealed class FixtureAsr : ITranscriber
    {
        public string Name => "fixture";
        public Task<Transcript> TranscribeAsync(string audioFile, double duration, IReadOnlyList<string> phrases, int maxSpeakers, CancellationToken ct) => Task.FromResult(Fixtures.Talk);
    }

    sealed class UnreachableSpeechHandler : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            throw new HttpRequestException("raw network error", new SocketException((int)SocketError.HostNotFound));
        }
    }

    [Fact]
    public async Task Speech_connection_failure_after_retries_surfaces_as_provider_error_in_the_job()
    {
        Directory.CreateDirectory(_dir);
        using var store = new Store(Path.Combine(Data, "db.sqlite"));
        var project = new Project { Id = "p_asr", Name = "asr", Directory = Path.Combine(_dir, "project") };
        var asset = new SourceAsset { Id = "a_asr", ProjectId = project.Id, Path = Path.Combine(_dir, "source.mp4"), Sha256 = new string('a', 64), Media = Fixtures.Landscape(30) };
        store.Put(Kinds.Project, project.Id, null, project);
        store.Put(Kinds.Asset, asset.Id, project.Id, asset);
        store.Put(Kinds.Rights, "rights", project.Id, new RightsConfirmation { Id = "rights", ProjectId = project.Id, AssetId = asset.Id });
        var cache = Path.Combine(Data, "cache", asset.Sha256[..16]);
        Directory.CreateDirectory(cache);
        await File.WriteAllBytesAsync(Path.Combine(cache, "proxy.mp4"), [0], Ct);
        await File.WriteAllBytesAsync(Path.Combine(cache, "audio16k.flac"), [0], Ct);
        using var handler = new UnreachableSpeechHandler();
        using var http = new HttpClient(handler);
        var asr = new AzureFastTranscriber(new Uri("https://speech.invalid/"), "secret", http);
        var events = new JobEvents();
        var q = new JobQueue(store, () => new PipelineRunner(new PipelineServices { Ff = Ff, Store = store, Presets = Fixtures.Presets, DataDir = Data, Asr = asr }), events, NullLogger<JobQueue>.Instance);
        var job = new Job { Id = "job_asr", ProjectId = project.Id, PresetIds = ["P4"] };
        var recovery = new Job { Id = "job_recovery", ProjectId = "missing", PresetIds = ["P4"] };
        store.Put(Kinds.Job, recovery.Id, recovery.ProjectId, recovery);
        var (recoverySubscriber, recoveryUpdates) = events.Subscribe(recovery.Id);
        var (subscriber, updates) = events.Subscribe(job.Id);
        await q.StartAsync(Ct);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            JobUpdate update;
            do { update = await recoveryUpdates.ReadAsync(timeout.Token); } while (update.Stage != JobStatus.Failed);
            q.EnqueueJob(job);
            do { update = await updates.ReadAsync(timeout.Token); } while (update.Stage is not (JobStatus.Failed or JobStatus.Cancelled or JobStatus.Ready));
            var result = store.Get<Job>(Kinds.Job, job.Id)!;
            Assert.Equal(JobStatus.Failed, result.Status);
            Assert.Equal("E-ASR-PROVIDER", result.ErrorCode);
            Assert.Contains("ネットワーク", result.Message);
            Assert.DoesNotContain("raw network error", result.Message);
            Assert.Equal(result.Message, update.Message);
            Assert.Equal(4, handler.Calls);
        }
        finally
        {
            events.Unsubscribe(recovery.Id, recoverySubscriber);
            events.Unsubscribe(job.Id, subscriber);
            await q.StopAsync(CancellationToken.None);
        }
    }

    sealed class BlockingAsr : ITranscriber
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CancellationObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool DelayCancellation { get; init; }
        public string Name => "blocking";
        public async Task<Transcript> TranscribeAsync(string audioFile, double duration, IReadOnlyList<string> phrases, int maxSpeakers, CancellationToken ct)
        {
            Started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) when (DelayCancellation)
            {
                CancellationObserved.TrySetResult();
                await Release.Task;
                throw;
            }
            throw new InvalidOperationException("unreachable");
        }
    }

    [Fact]
    public async Task Waiting_jobs_are_cancelled_without_waiting_for_the_active_job()
    {
        Directory.CreateDirectory(_dir);
        using var store = new Store(Path.Combine(Data, "db.sqlite"));
        var project = new Project { Id = "p_wait", Name = "wait", Directory = Path.Combine(_dir, "project") };
        var asset = new SourceAsset { Id = "a_wait", ProjectId = project.Id, Path = Path.Combine(_dir, "source.mp4"), Sha256 = new string('c', 64), Media = Fixtures.Landscape(30) };
        store.Put(Kinds.Project, project.Id, null, project);
        store.Put(Kinds.Asset, asset.Id, project.Id, asset);
        store.Put(Kinds.Rights, "rights", project.Id, new RightsConfirmation { Id = "rights", ProjectId = project.Id, AssetId = asset.Id });
        var cache = Path.Combine(Data, "cache", asset.Sha256[..16]);
        Directory.CreateDirectory(cache);
        await File.WriteAllBytesAsync(Path.Combine(cache, "proxy.mp4"), [0], Ct);
        await File.WriteAllBytesAsync(Path.Combine(cache, "audio16k.flac"), [0], Ct);

        var asr = new BlockingAsr { DelayCancellation = true };
        var events = new JobEvents();
        var q = new JobQueue(store, () => new PipelineRunner(new PipelineServices { Ff = Ff, Store = store, Presets = Fixtures.Presets, DataDir = Data, Asr = asr }), events, NullLogger<JobQueue>.Instance);
        var active = new Job { Id = "job_active", ProjectId = project.Id, PresetIds = ["P4"] };
        var waiting = new Job { Id = "job_waiting", ProjectId = project.Id, PresetIds = ["P4"] };
        var deleted = new Job { Id = "job_deleted", ProjectId = project.Id, PresetIds = ["P4"] };
        var (activeSubscriber, activeUpdates) = events.Subscribe(active.Id);
        var (waitingSubscriber, waitingUpdates) = events.Subscribe(waiting.Id);
        await q.StartAsync(Ct);
        try
        {
            q.EnqueueJob(active);
            await asr.Started.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);
            q.EnqueueJob(waiting);
            q.EnqueueJob(deleted);
            Assert.True(q.Cancel(waiting.Id));

            var cancelled = store.Get<Job>(Kinds.Job, waiting.Id)!;
            Assert.Equal(JobStatus.Cancelled, cancelled.Status);
            Assert.NotNull(cancelled.FinishedAt);
            Assert.False(q.IsJobBusy(waiting.Id, []));
            Assert.True(q.IsJobBusy(active.Id, []));
            Assert.False(q.Cancel(waiting.Id));

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            JobUpdate update;
            do { update = await waitingUpdates.ReadAsync(timeout.Token); } while (update.Stage != JobStatus.Cancelled);
            var (replaySubscriber, replayUpdates) = events.Subscribe(waiting.Id);
            try { Assert.Equal(JobStatus.Cancelled, (await replayUpdates.ReadAsync(timeout.Token)).Stage); }
            finally { events.Unsubscribe(waiting.Id, replaySubscriber); }

            Assert.True(q.Cancel(deleted.Id));
            store.Delete([(Kinds.Job, deleted.Id)]);
            Assert.True(q.Cancel(active.Id));
            await asr.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
            Assert.True(q.IsJobBusy(active.Id, []));
            Assert.NotEqual(JobStatus.Cancelled, store.Get<Job>(Kinds.Job, active.Id)!.Status);
            asr.Release.TrySetResult();
            do { update = await activeUpdates.ReadAsync(timeout.Token); } while (update.Stage != JobStatus.Cancelled);

            var next = new Job { Id = "job_next", ProjectId = "missing", PresetIds = ["P4"] };
            var (nextSubscriber, nextUpdates) = events.Subscribe(next.Id);
            try
            {
                q.EnqueueJob(next);
                do { update = await nextUpdates.ReadAsync(timeout.Token); } while (update.Stage != JobStatus.Failed);
            }
            finally { events.Unsubscribe(next.Id, nextSubscriber); }

            Assert.Equal(JobStatus.Cancelled, store.Get<Job>(Kinds.Job, waiting.Id)!.Status);
            Assert.Null(store.Get<Job>(Kinds.Job, deleted.Id));
            Assert.False(q.IsJobBusy(waiting.Id, []));
            Assert.False(q.IsJobBusy(deleted.Id, []));
        }
        finally
        {
            asr.Release.TrySetResult();
            events.Unsubscribe(active.Id, activeSubscriber);
            events.Unsubscribe(waiting.Id, waitingSubscriber);
            await q.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Cancelled_waiting_jobs_are_not_resumed_after_restart()
    {
        using var store = new Store(Path.Combine(Data, "db.sqlite"));
        var job = new Job { Id = "job_cancelled", ProjectId = "p_restart", PresetIds = ["P4"] };
        var first = new JobQueue(store, () => throw new InvalidOperationException("unexpected execution"), new JobEvents(), NullLogger<JobQueue>.Instance);
        first.EnqueueJob(job);
        Assert.True(first.Cancel(job.Id));

        var events = new JobEvents();
        var resumed = new JobQueue(store, () => throw new InvalidOperationException("fixture"), events, NullLogger<JobQueue>.Instance);
        var (cancelledSubscriber, cancelledUpdates) = events.Subscribe(job.Id);
        var next = new Job { Id = "job_after_restart", ProjectId = "missing", PresetIds = ["P4"] };
        var (nextSubscriber, nextUpdates) = events.Subscribe(next.Id);
        await resumed.StartAsync(Ct);
        try
        {
            resumed.EnqueueJob(next);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            JobUpdate update;
            do { update = await nextUpdates.ReadAsync(timeout.Token); } while (update.Stage != JobStatus.Failed);
            Assert.Equal(JobStatus.Cancelled, store.Get<Job>(Kinds.Job, job.Id)!.Status);
            Assert.False(cancelledUpdates.TryRead(out _));
            Assert.False(resumed.IsJobBusy(job.Id, []));
        }
        finally
        {
            events.Unsubscribe(job.Id, cancelledSubscriber);
            events.Unsubscribe(next.Id, nextSubscriber);
            await resumed.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Paused_jobs_stay_paused_across_a_restart_until_resumed_or_cancelled()
    {
        using var store = new Store(Path.Combine(Data, "db.sqlite"));
        var job = new Job { Id = "job_paused", ProjectId = "missing", PresetIds = ["P4"] };
        var other = new Job { Id = "job_paused2", ProjectId = "missing", PresetIds = ["P4"] };
        var first = new JobQueue(store, () => throw new InvalidOperationException("unexpected execution"), new JobEvents(), NullLogger<JobQueue>.Instance);
        first.EnqueueJob(job);
        first.EnqueueJob(other);
        Assert.False(first.Resume(job.Id));
        Assert.True(first.Pause(job.Id));
        Assert.False(first.Pause(job.Id));
        Assert.True(first.Pause(other.Id));
        Assert.Equal(JobStatus.Paused, store.Get<Job>(Kinds.Job, job.Id)!.Status);
        Assert.False(first.IsJobBusy(job.Id, []));
        Assert.Contains(job.Id, first.PausedJobIds);

        // after a restart the paused jobs wait: other work runs, they do not
        var events = new JobEvents();
        var resumed = new JobQueue(store, () => throw new InvalidOperationException("fixture"), events, NullLogger<JobQueue>.Instance);
        var (sub, updates) = events.Subscribe(job.Id);
        var next = new Job { Id = "job_after_pause", ProjectId = "missing", PresetIds = ["P4"] };
        var (nextSub, nextUpdates) = events.Subscribe(next.Id);
        await resumed.StartAsync(Ct);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            resumed.EnqueueJob(next);
            JobUpdate update;
            do { update = await nextUpdates.ReadAsync(timeout.Token); } while (update.Stage != JobStatus.Failed);
            Assert.Equal(JobStatus.Paused, store.Get<Job>(Kinds.Job, job.Id)!.Status);
            Assert.Equal(JobStatus.Paused, store.Get<Job>(Kinds.Job, other.Id)!.Status);
            Assert.Equal([job.Id, other.Id], resumed.PausedJobIds.Order(StringComparer.Ordinal));

            // a paused job can be withdrawn without being run
            Assert.True(resumed.Cancel(other.Id));
            Assert.Equal(JobStatus.Cancelled, store.Get<Job>(Kinds.Job, other.Id)!.Status);
            Assert.False(resumed.Resume(other.Id));

            // resuming queues it again: it runs (and here fails, the runner being a fixture)
            Assert.True(resumed.Resume(job.Id));
            Assert.False(resumed.Resume(job.Id));
            Assert.DoesNotContain(job.Id, resumed.PausedJobIds);
            var stages = new List<JobStatus>();
            do { update = await updates.ReadAsync(timeout.Token); stages.Add(update.Stage); } while (update.Stage != JobStatus.Failed);
            Assert.Equal(JobStatus.Queued, stages[0]);
        }
        finally
        {
            events.Unsubscribe(job.Id, sub);
            events.Unsubscribe(next.Id, nextSub);
            await resumed.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task A_running_job_pauses_at_its_next_cancellation_point_and_stays_paused()
    {
        Directory.CreateDirectory(_dir);
        using var store = new Store(Path.Combine(Data, "db.sqlite"));
        var project = new Project { Id = "p_pause", Name = "pause", Directory = Path.Combine(_dir, "project") };
        var asset = new SourceAsset { Id = "a_pause", ProjectId = project.Id, Path = Path.Combine(_dir, "source.mp4"), Sha256 = new string('d', 64), Media = Fixtures.Landscape(30) };
        store.Put(Kinds.Project, project.Id, null, project);
        store.Put(Kinds.Asset, asset.Id, project.Id, asset);
        store.Put(Kinds.Rights, "rights", project.Id, new RightsConfirmation { Id = "rights", ProjectId = project.Id, AssetId = asset.Id });
        var cache = Path.Combine(Data, "cache", asset.Sha256[..16]);
        Directory.CreateDirectory(cache);
        await File.WriteAllBytesAsync(Path.Combine(cache, "proxy.mp4"), [0], Ct);
        await File.WriteAllBytesAsync(Path.Combine(cache, "audio16k.flac"), [0], Ct);

        var asr = new BlockingAsr { DelayCancellation = true };
        var events = new JobEvents();
        var q = new JobQueue(store, () => new PipelineRunner(new PipelineServices { Ff = Ff, Store = store, Presets = Fixtures.Presets, DataDir = Data, Asr = asr }), events, NullLogger<JobQueue>.Instance);
        var job = new Job { Id = "job_running_pause", ProjectId = project.Id, PresetIds = ["P4"] };
        var (sub, updates) = events.Subscribe(job.Id);
        await q.StartAsync(Ct);
        try
        {
            q.EnqueueJob(job);
            await asr.Started.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);
            Assert.False(q.Resume(job.Id));
            Assert.True(q.Pause(job.Id));
            await asr.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
            // still busy until the interrupted step has unwound
            Assert.True(q.IsJobBusy(job.Id, []));
            asr.Release.TrySetResult();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            JobUpdate update;
            do { update = await updates.ReadAsync(timeout.Token); } while (update.Stage != JobStatus.Paused);
            var paused = store.Get<Job>(Kinds.Job, job.Id)!;
            Assert.Equal(JobStatus.Paused, paused.Status);
            Assert.Null(paused.ErrorCode);
            Assert.False(q.IsJobBusy(job.Id, []));
            Assert.Contains(job.Id, q.PausedJobIds);
            Assert.True(q.Cancel(job.Id));
            Assert.Equal(JobStatus.Cancelled, store.Get<Job>(Kinds.Job, job.Id)!.Status);
        }
        finally
        {
            asr.Release.TrySetResult();
            events.Unsubscribe(job.Id, sub);
            await q.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Jobs_resumed_after_restart_run_in_the_order_they_were_requested()
    {
        // two requests, each a main pattern and its short (FR-SHORT-01: the short reuses the analysis its main job made just before)
        using var store = new Store(Path.Combine(Data, "db.sqlite"));
        var t0 = DateTimeOffset.UtcNow.AddMinutes(-5);
        string[] ids = ["job_main1", "job_short1", "job_main2", "job_short2"];
        for (int i = 0; i < ids.Length; i++)
            store.Put(Kinds.Job, ids[i], "p_order", new Job { Id = ids[i], ProjectId = "p_order", PresetIds = [i % 2 == 0 ? "P4" : "P12"], CreatedAt = t0.AddTicks(i) });
        await Task.Delay(20, Ct);
        // the first job was running when the app stopped: its progress made it the most recently updated document
        store.Put(Kinds.Job, ids[0], "p_order", store.Get<Job>(Kinds.Job, ids[0])! with { Status = JobStatus.Transcribing, Progress = 0.3 });

        var order = new List<string>();
        var all = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var q = new JobQueue(store, () =>
        {
            lock (order)
            {
                order.Add(store.List<Job>(Kinds.Job).Single(j => j.Status == JobStatus.Ingesting).Id);
                if (order.Count == ids.Length) all.TrySetResult();
            }
            throw new InvalidOperationException("fixture");
        }, new JobEvents(), NullLogger<JobQueue>.Instance);
        await q.StartAsync(Ct);
        try
        {
            await all.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
            Assert.Equal(ids, order);
        }
        finally { await q.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task Waiting_job_cancellation_is_exposed_by_the_real_api_and_event_stream()
    {
        var asr = new BlockingAsr();
        var app = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("VideoCreator:DataDir", Data);
            b.UseSetting("VideoCreator:ProjectsDir", Path.Combine(_dir, "projects"));
            b.UseSetting("VideoCreator:OpenBrowser", "false");
            b.UseSetting("VideoCreator:Port", "0");
            b.UseSetting("VideoCreator:LocalOnly", "true");
            b.UseSetting("VideoCreator:Asr:Provider", "none");
            b.UseSetting("VideoCreator:Llm:Provider", "none");
            b.ConfigureServices(services =>
            {
                services.RemoveAll<JobQueue>();
                services.AddSingleton(sp =>
                {
                    var store = sp.GetRequiredService<Runtime>().Store;
                    return new JobQueue(store, () => new PipelineRunner(new PipelineServices { Ff = Ff, Store = store, Presets = Fixtures.Presets, DataDir = Data, Asr = asr }),
                        sp.GetRequiredService<JobEvents>(), NullLogger<JobQueue>.Instance);
                });
            });
        });
        using var http = app.CreateClient(new() { BaseAddress = new Uri("http://127.0.0.1") });
        http.DefaultRequestHeaders.Add("X-VideoCreator", "1");
        var store = app.Services.GetRequiredService<Runtime>().Store;
        var q = app.Services.GetRequiredService<JobQueue>();
        var events = app.Services.GetRequiredService<JobEvents>();
        try
        {
            var project = new Project { Id = "p_api_wait", Name = "api", Directory = Path.Combine(_dir, "project") };
            var asset = new SourceAsset { Id = "a_api_wait", ProjectId = project.Id, Path = Path.Combine(_dir, "source.mp4"), Sha256 = new string('d', 64), Media = Fixtures.Landscape(30) };
            store.Put(Kinds.Project, project.Id, null, project);
            store.Put(Kinds.Asset, asset.Id, project.Id, asset);
            store.Put(Kinds.Rights, "rights", project.Id, new RightsConfirmation { Id = "rights", ProjectId = project.Id, AssetId = asset.Id });
            var cache = Path.Combine(Data, "cache", asset.Sha256[..16]);
            Directory.CreateDirectory(cache);
            await File.WriteAllBytesAsync(Path.Combine(cache, "proxy.mp4"), [0], Ct);
            await File.WriteAllBytesAsync(Path.Combine(cache, "audio16k.flac"), [0], Ct);

            var active = new Job { Id = "job_api_active", ProjectId = project.Id, PresetIds = ["P4"] };
            var waiting = new Job { Id = "job_api_waiting", ProjectId = project.Id, PresetIds = ["P4"] };
            var (subscriber, updates) = events.Subscribe(active.Id);
            try
            {
                q.EnqueueJob(active);
                await asr.Started.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);
                q.EnqueueJob(waiting);
                using var cancel = await http.PostAsync($"/api/jobs/{waiting.Id}/cancel", null, Ct);
                Assert.Equal(HttpStatusCode.Accepted, cancel.StatusCode);

                var result = await http.GetFromJsonAsync<JsonElement>($"/api/jobs/{waiting.Id}", Ct);
                Assert.Equal("cancelled", result.GetProperty("status").GetString());
                Assert.NotEqual(JsonValueKind.Null, result.GetProperty("finished_at").ValueKind);
                using var stream = await http.GetAsync($"/api/jobs/{waiting.Id}/events", Ct);
                Assert.Equal(HttpStatusCode.OK, stream.StatusCode);
                Assert.Contains("\"stage\":\"cancelled\"", await stream.Content.ReadAsStringAsync(Ct));
                var patterns = await http.GetFromJsonAsync<JsonElement>($"/api/projects/{project.Id}/patterns", Ct);
                var cancelled = patterns.EnumerateArray().Single(p => p.GetProperty("job").GetProperty("id").GetString() == waiting.Id);
                Assert.False(cancelled.GetProperty("busy").GetBoolean());
                using var repeated = await http.PostAsync($"/api/jobs/{waiting.Id}/cancel", null, Ct);
                Assert.Equal(HttpStatusCode.Conflict, repeated.StatusCode);
                using var deleted = await http.DeleteAsync($"/api/jobs/{waiting.Id}", Ct);
                Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
                Assert.Null(store.Get<Job>(Kinds.Job, waiting.Id));
                Assert.True(q.IsJobBusy(active.Id, []));

                using var stopActive = await http.PostAsync($"/api/jobs/{active.Id}/cancel", null, Ct);
                Assert.Equal(HttpStatusCode.Accepted, stopActive.StatusCode);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                JobUpdate update;
                do { update = await updates.ReadAsync(timeout.Token); } while (update.Stage != JobStatus.Cancelled);
            }
            finally { events.Unsubscribe(active.Id, subscriber); }
        }
        finally
        {
            await app.DisposeAsync();
            store.Dispose();
        }
    }

    [Fact]
    public async Task App_shutdown_leaves_a_running_job_unfinished_so_the_next_start_resumes_it()
    {
        Directory.CreateDirectory(_dir);
        using var store = new Store(Path.Combine(Data, "db.sqlite"));
        var project = new Project { Id = "p_stop", Name = "stop", Directory = Path.Combine(_dir, "project") };
        var asset = new SourceAsset { Id = "a_stop", ProjectId = project.Id, Path = Path.Combine(_dir, "source.mp4"), Sha256 = new string('b', 64), Media = Fixtures.Landscape(30) };
        store.Put(Kinds.Project, project.Id, null, project);
        store.Put(Kinds.Asset, asset.Id, project.Id, asset);
        store.Put(Kinds.Rights, "rights", project.Id, new RightsConfirmation { Id = "rights", ProjectId = project.Id, AssetId = asset.Id });
        var cache = Path.Combine(Data, "cache", asset.Sha256[..16]);
        Directory.CreateDirectory(cache);
        await File.WriteAllBytesAsync(Path.Combine(cache, "proxy.mp4"), [0], Ct);
        await File.WriteAllBytesAsync(Path.Combine(cache, "audio16k.flac"), [0], Ct);
        var job = new Job { Id = "job_stop", ProjectId = project.Id, PresetIds = ["P4"] };

        var asr = new BlockingAsr();
        var q = new JobQueue(store, () => new PipelineRunner(new PipelineServices { Ff = Ff, Store = store, Presets = Fixtures.Presets, DataDir = Data, Asr = asr }), new JobEvents(), NullLogger<JobQueue>.Instance);
        await q.StartAsync(Ct);
        q.EnqueueJob(job);
        await asr.Started.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);
        await q.StopAsync(CancellationToken.None);
        var stopped = store.Get<Job>(Kinds.Job, job.Id)!;
        Assert.NotEqual(JobStatus.Cancelled, stopped.Status);
        Assert.Null(stopped.FinishedAt);

        // the next start picks it up again, and a cancel by the user is still recorded as cancelled
        var again = new BlockingAsr();
        var events = new JobEvents();
        var q2 = new JobQueue(store, () => new PipelineRunner(new PipelineServices { Ff = Ff, Store = store, Presets = Fixtures.Presets, DataDir = Data, Asr = again }), events, NullLogger<JobQueue>.Instance);
        var (subscriber, updates) = events.Subscribe(job.Id);
        await q2.StartAsync(Ct);
        try
        {
            await again.Started.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);
            Assert.True(q2.Cancel(job.Id));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            JobUpdate update;
            do { update = await updates.ReadAsync(timeout.Token); } while (update.Stage != JobStatus.Cancelled);
            Assert.Equal(JobStatus.Cancelled, store.Get<Job>(Kinds.Job, job.Id)!.Status);
        }
        finally
        {
            events.Unsubscribe(job.Id, subscriber);
            await q2.StopAsync(CancellationToken.None);
        }
    }

    async Task<(Store Store, Project Project, SourceAsset Asset)> SetupAsync()
    {
        Directory.CreateDirectory(_dir);
        var src = Path.Combine(_dir, "land.mp4");
        await Ff.RunFfmpegCheckedAsync(["-hide_banner", "-loglevel", "error", "-nostdin", "-y", "-f", "lavfi", "-i", "testsrc2=s=1280x720:r=30:d=130", "-f", "lavfi", "-i", "sine=f=330:d=130,volume=0.3",
            "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", "-shortest", src], Ct);
        var store = new Store(Path.Combine(Data, "db.sqlite"));
        var project = new Project { Id = "p_pg00000000", Name = "pg", Directory = Path.Combine(_dir, "pg_pg0000") };
        store.Put(Kinds.Project, project.Id, null, project);
        var media = new MediaInfo { Duration = 130, Width = 1280, Height = 720, Fps = 30, AudioChannels = 1 };
        var asset = new SourceAsset { Id = "a1", ProjectId = project.Id, Path = src, Sha256 = new string('7', 64), Media = media };
        store.Put(Kinds.Asset, asset.Id, project.Id, asset);
        store.Put(Kinds.Rights, "rt1", project.Id, new RightsConfirmation { Id = "rt1", ProjectId = project.Id, AssetId = asset.Id });
        return (store, project, asset);
    }

    [Fact]
    public async Task Series_preview_scheduler_finishes_first_episode_before_using_two_slots()
    {
        var started = System.Threading.Channels.Channel.CreateUnbounded<int>();
        var release = Enumerable.Range(0, 5).Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var run = PipelineRunner.RenderPreviewsAsync(release.Length, 2, async (i, token) =>
        {
            started.Writer.TryWrite(i);
            await release[i].Task.WaitAsync(token);
        }, timeout.Token);

        Assert.Equal(0, await started.Reader.ReadAsync(timeout.Token));
        Assert.False(started.Reader.TryRead(out _));
        release[0].SetResult();
        var second = await started.Reader.ReadAsync(timeout.Token);
        var third = await started.Reader.ReadAsync(timeout.Token);
        Assert.Equal(new[] { 1, 2 }, new[] { second, third }.Order());
        Assert.False(started.Reader.TryRead(out _));
        release[third].SetResult();
        var fourth = await started.Reader.ReadAsync(timeout.Token);
        Assert.InRange(fourth, 3, 4);
        Assert.False(started.Reader.TryRead(out _));
        release[fourth].SetResult();
        Assert.Equal(7 - fourth, await started.Reader.ReadAsync(timeout.Token));
        release[7 - fourth].SetResult();
        release[second].SetResult();
        await run;
    }

    [Fact]
    public async Task Series_preview_scheduler_cancels_and_awaits_the_other_slot_on_failure()
    {
        var bothStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        bool drained = false;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PipelineRunner.RenderPreviewsAsync(3, 2, async (i, token) =>
            {
                if (i == 0) return;
                if (i == 1)
                {
                    await bothStarted.Task.WaitAsync(token);
                    throw new InvalidOperationException("preview failed");
                }
                bothStarted.SetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                finally { drained = true; }
            }, timeout.Token));
        Assert.Equal("preview failed", error.Message);
        Assert.True(drained);
        Assert.False(timeout.IsCancellationRequested);
    }

    [Fact]
    public async Task Generation_job_reports_overall_and_measured_sub_task_progress()
    {
        var (store, project, _) = await SetupAsync();
        using var _s = store;
        var job = new Job { Id = "job_pg", ProjectId = project.Id, PresetIds = ["P4"] };
        var events = new JobEvents();
        var q = new JobQueue(store, () => new PipelineRunner(new PipelineServices { Ff = Ff, Store = store, Presets = Fixtures.Presets, DataDir = Data, Asr = new FixtureAsr() }), events, NullLogger<JobQueue>.Instance);
        var (subscriber, updates) = events.Subscribe(job.Id);
        await q.StartAsync(Ct);
        try
        {
            q.EnqueueJob(job);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(10));
            var u = new List<JobUpdate>();
            JobUpdate update;
            do { update = await updates.ReadAsync(timeout.Token); u.Add(update); } while (update.Stage is not (JobStatus.Ready or JobStatus.Failed or JobStatus.Cancelled));
            var done = store.Get<Job>(Kinds.Job, job.Id)!;
            Assert.Equal(JobStatus.Ready, done.Status);
            Assert.NotNull(done.FinishedAt);
            Assert.False(q.IsJobBusy(job.Id, []));

            // the whole-job bar never goes backwards
            Assert.Equal(u.Select(x => x.Progress).Order(), u.Select(x => x.Progress));
            // proxy creation and shot detection are measured from ffmpeg, not guessed
            Assert.Contains(u, x => x.Stage == JobStatus.Ingesting && x.StepProgress is > 0 and < 1);
            Assert.Contains(u, x => x.Stage == JobStatus.Analyzing && x.StepProgress is > 0 and < 1);
            // transcription has no measurable progress → indeterminate (null), not a fake number
            Assert.All(u.Where(x => x.Stage == JobStatus.Transcribing), x => Assert.Null(x.StepProgress));

            // every preview reports its own encode progress, monotonic per preview and finishing at 100%
            // the stage-entry update that freezes the roster carries no per-preview step
            var previews = u.Where(x => x.Stage == JobStatus.Previewing && x.Step != null).GroupBy(x => x.Step!.Split(':')[0]).ToList();
            Assert.Equal(done.CandidateIds.Count, previews.Count);
            foreach (var g in previews)
            {
                var steps = g.Select(x => x.StepProgress!.Value).ToList();
                Assert.Equal(steps.Order(), steps);
                Assert.Equal(1.0, steps[^1]);
                Assert.Contains(g, x => x.StepProgress is > 0 and < 0.9 && x.Step!.Contains("合成"));
                Assert.Contains(g, x => x.Step!.Contains("自動チェック"));
            }
            Assert.InRange(u.Where(x => x.Stage == JobStatus.Previewing).Max(x => x.Progress), 0.949, 0.951);
        }
        finally
        {
            events.Unsubscribe(job.Id, subscriber);
            await q.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Export_renders_with_posting_text_pending_but_publishes_only_after_both_finish()
    {
        var (store, project, asset) = await SetupAsync();
        using var _s = store;
        var p = Fixtures.Presets["P4"]; var tr = Fixtures.Talk;
        var res = Solver.Plan([new Interval(74, 103)], tr, Fixtures.Signals(tr), p, asset.Media, asset.Id, ["300円の商品"]);
        var plan = new EditPlan
        {
            EditplanId = "ep_pg", ProjectId = project.Id, Preset = p.Ref, Timeline = res.Clips,
            Audio = new AudioSpec { Master = asset.Id },
            Provenance = new() { CandidateId = "c_pg" },
        };
        store.Put(Kinds.Candidate, "c_pg", null, new Candidate { Id = "c_pg", Headline = "見どころ", Segments = [new(74, 103)] });
        store.Put(Kinds.EditPlan, plan.EditplanId, project.Id, plan);
        var cache = Path.Combine(Data, "cache", asset.Sha256[..16]);
        Directory.CreateDirectory(cache);
        await File.WriteAllTextAsync(Path.Combine(cache, "transcript_fixture.json"), Json.Serialize(tr), Ct);
        var llm = new PendingPostingModel();
        var q = new JobQueue(store, () => new PipelineRunner(new PipelineServices { Ff = Ff, Store = store, Presets = Fixtures.Presets, DataDir = Data, Llm = llm }), new JobEvents(), NullLogger<JobQueue>.Instance);
        await q.StartAsync(Ct);
        var seen = new List<(double Progress, string? Step)>();
        const string id = "r_pg00000001";
        try
        {
            q.EnqueueExport(id, plan, 1);
            await llm.Started.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
            var until = DateTime.UtcNow.AddMinutes(3);
            while (q.Exports[id] is { State: "queued" or "rendering" } st && DateTime.UtcNow < until)
            {
                if (st.Progress is double v) seen.Add((v, st.Step));
                if (st.Step == "投稿用のタイトル・説明文の案を作っています")
                {
                    Assert.Null(store.Get<Render>(Kinds.Render, id));
                    Assert.True(Directory.Exists(PipelineRunner.StagingDirectory(project, id)));
                    Assert.False(Directory.Exists(PipelineRunner.ExportDirectory(project, p)));
                    llm.Release.TrySetResult();
                }
                await Task.Delay(50, Ct);
            }
        }
        finally { await q.StopAsync(CancellationToken.None); }
        var fin = q.Exports[id];
        Assert.True(fin.State == "done", $"{fin.State}: {fin.ErrorCode} {fin.Message}");
        Assert.Equal(1.0, fin.Progress);
        Assert.Equal(seen.Select(x => x.Progress).Order(), seen.Select(x => x.Progress));
        Assert.Contains(seen, x => x.Progress is > 0.05 and < 0.85);
        Assert.Contains(seen, x => x.Step?.Contains("2 パス") == true);
        Assert.True(seen.Select(x => x.Progress).Distinct().Count() >= 3, string.Join(", ", seen.Select(x => x.Progress).Distinct()));
        Assert.All(store.Get<Render>(Kinds.Render, id)!.Outputs.Values, path => Assert.True(File.Exists(path)));
    }

    sealed class PendingPostingModel : IHighlightSelector
    {
        public string Name => "fixture";
        public string Model => "fixture";
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<LlmResult> SelectAsync(string system, string user, CancellationToken ct) => throw new NotSupportedException();
        public async Task<string> CompleteJsonAsync(string system, string user, string schemaName, string wireSchema, CancellationToken ct)
        {
            if (schemaName == "post_metadata")
            {
                Started.TrySetResult();
                await Release.Task.WaitAsync(ct);
                return """{"titles":[],"description":"","hashtags":[]}""";
            }
            return "{}";
        }
    }

    [Fact]
    public async Task Exports_pause_across_a_restart_and_cancel_while_rendering_without_publishing_anything()
    {
        var (store, project, asset) = await SetupAsync();
        using var _s = store;
        var p = Fixtures.Presets["P4"]; var tr = Fixtures.Talk;
        var res = Solver.Plan([new Interval(74, 103)], tr, Fixtures.Signals(tr), p, asset.Media, asset.Id, ["300円の商品"]);
        var plan = new EditPlan
        {
            EditplanId = "ep_pz", ProjectId = project.Id, Preset = p.Ref, Timeline = res.Clips,
            Audio = new AudioSpec { Master = asset.Id },
        };
        store.Put(Kinds.EditPlan, plan.EditplanId, project.Id, plan);
        const string rid = "r_pz00000001";
        JobQueue NewQueue() => new(store, () => new PipelineRunner(new PipelineServices { Ff = Ff, Store = store, Presets = Fixtures.Presets, DataDir = Data }), new JobEvents(), NullLogger<JobQueue>.Instance);
        async Task<string> WaitAsync(JobQueue q, Func<ExportStatus, bool> until)
        {
            var end = DateTime.UtcNow.AddMinutes(2);
            while (DateTime.UtcNow < end)
            {
                if (q.Exports.TryGetValue(rid, out var st) && until(st)) return st.State;
                await Task.Delay(25, Ct);
            }
            return q.Exports.TryGetValue(rid, out var last) ? $"timeout in {last.State}" : "timeout";
        }
        void NothingPublished()
        {
            Assert.Null(store.GetJson(Kinds.Render, rid));
            var files = Directory.Exists(project.Directory) ? Directory.GetFiles(project.Directory, "*", SearchOption.AllDirectories) : [];
            Assert.DoesNotContain(files, f => f.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase));
        }

        // pause while rendering: the unfinished files are discarded and the request is kept, paused
        var q1 = NewQueue();
        await q1.StartAsync(Ct);
        try
        {
            q1.EnqueueExport(rid, plan, 1);
            Assert.Equal("rendering", await WaitAsync(q1, s => s is { State: "rendering", Progress: > 0.05 }));
            Assert.False(q1.ResumeExport(rid));
            Assert.True(q1.PauseExport(rid));
            Assert.Equal("paused", await WaitAsync(q1, s => s.State != "rendering"));
            Assert.Equal(plan.EditplanId, q1.ActiveExport(plan.EditplanId)?.EditplanId);
            Assert.True(store.Get<QueuedExport>(Kinds.ExportQueue, rid)!.Paused);
        }
        finally { await q1.StopAsync(CancellationToken.None); }
        NothingPublished();

        // after a restart it is still paused (not rendered again on its own); resuming renders from the start; cancelling mid-render publishes nothing
        var q2 = NewQueue();
        await q2.StartAsync(Ct);
        try
        {
            Assert.Equal("paused", await WaitAsync(q2, _ => true));
            await Task.Delay(300, Ct);
            Assert.Equal("paused", q2.Exports[rid].State);
            Assert.True(q2.ResumeExport(rid));
            Assert.Equal("rendering", await WaitAsync(q2, s => s is { State: "rendering", Progress: > 0.05 }));
            Assert.True(q2.CancelExport(rid));
            Assert.Equal("cancelled", await WaitAsync(q2, s => s.State != "rendering"));
            Assert.False(q2.CancelExport(rid));
            Assert.Null(q2.ActiveExport(plan.EditplanId));
            Assert.Null(store.Get<QueuedExport>(Kinds.ExportQueue, rid));
        }
        finally { await q2.StopAsync(CancellationToken.None); }
        NothingPublished();
    }

    [Fact]
    public async Task Exports_render_side_by_side_up_to_the_limit_and_a_later_job_waits_for_them()
    {
        using var store = new Store(Path.Combine(Data, "db.sqlite"));
        var started = 0;
        using var release = new ManualResetEventSlim();
        PipelineRunner Runner()
        {
            Interlocked.Increment(ref started);
            release.Wait(TimeSpan.FromSeconds(30));
            throw new InvalidOperationException("fixture");
        }
        var q = new JobQueue(store, Runner, new JobEvents(), NullLogger<JobQueue>.Instance, exportConcurrency: 2);
        var plan = new EditPlan { EditplanId = "ep_side", ProjectId = "missing", Preset = Fixtures.Presets["P4"].Ref, Audio = new AudioSpec { Master = "a1" } };
        var job = new Job { Id = "job_after_exports", ProjectId = "missing", PresetIds = ["P4"] };
        async Task Until(Func<bool> done)
        {
            var end = DateTime.UtcNow.AddSeconds(30);
            while (!done() && DateTime.UtcNow < end) await Task.Delay(25, Ct);
            Assert.True(done());
        }
        await q.StartAsync(Ct);
        try
        {
            foreach (var r in new[] { "r_side000001", "r_side000002", "r_side000003" }) q.EnqueueExport(r, plan, 1);
            q.EnqueueJob(job);
            await Until(() => Volatile.Read(ref started) == 2);
            await Task.Delay(300, Ct);
            Assert.Equal(2, Volatile.Read(ref started));
            Assert.Equal(["rendering", "rendering", "queued"], new[] { "r_side000001", "r_side000002", "r_side000003" }.Select(r => q.Exports[r].State));
            Assert.Equal(JobStatus.Queued, store.Get<Job>(Kinds.Job, job.Id)!.Status);

            release.Set();
            await Until(() => store.Get<Job>(Kinds.Job, job.Id)!.Status == JobStatus.Failed);
            Assert.Equal(4, Volatile.Read(ref started));
            Assert.All(q.Exports.Values, e => Assert.Equal("failed", e.State));
        }
        finally
        {
            release.Set();
            await q.StopAsync(CancellationToken.None);
        }
    }
}
