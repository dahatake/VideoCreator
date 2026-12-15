using System.Collections.Concurrent;
using System.Threading.Channels;
using VideoCreator.Models;
using VideoCreator.Pipeline;
using VideoCreator.Storage;

namespace VideoCreator.App;

/// <summary>Fan-out of job progress to SSE subscribers.</summary>
public sealed class JobEvents
{
    readonly ConcurrentDictionary<string, ConcurrentDictionary<Guid, Channel<JobUpdate>>> _subs = new();
    readonly ConcurrentDictionary<string, JobUpdate> _last = new();

    public (Guid id, ChannelReader<JobUpdate> reader) Subscribe(string jobId)
    {
        var ch = Channel.CreateUnbounded<JobUpdate>();
        var id = Guid.NewGuid();
        _subs.GetOrAdd(jobId, _ => new())[id] = ch;
        if (_last.TryGetValue(jobId, out var last)) ch.Writer.TryWrite(last);
        return (id, ch.Reader);
    }

    public void Unsubscribe(string jobId, Guid id) { if (_subs.TryGetValue(jobId, out var d) && d.TryRemove(id, out var ch)) ch.Writer.TryComplete(); }

    public void Forget(string jobId) => _last.TryRemove(jobId, out _);

    public void Publish(JobUpdate u)
    {
        _last[u.JobId] = u;
        if (_subs.TryGetValue(u.JobId, out var d)) foreach (var ch in d.Values) ch.Writer.TryWrite(u);
    }
}

/// <param name="Progress">Measured 0..1 of the whole export (null while queued).</param>
/// <param name="Step">What is running right now, e.g. the ffmpeg pass or QA.</param>
public sealed record ExportStatus(string RenderId, string EditplanId, string State, string? Message = null, List<QaResult>? Failures = null, string? ErrorCode = null, double? Progress = null, string? Step = null, DateTimeOffset? QueuedAt = null, string? PlanHash = null);

/// <summary>Progress of an on-demand preview re-render (review screen); <paramref name="Running"/> is false when none is in flight.
/// <paramref name="PlanHash"/> is the plan content the render was started for: renders of an older content of the same plan never overwrite or clear it.</summary>
public sealed record PreviewProgress(bool Running, double Progress, string? Step, [property: System.Text.Json.Serialization.JsonIgnore] string? PlanHash = null);

/// <summary>The persisted request of a queued or rendering export: the plan snapshot it was queued with, so a restart renders exactly that.
/// <paramref name="OutputPath"/> is the video file of the run that started rendering: if the app was killed meanwhile, its unchecked files are removed before the export runs again.</summary>
public sealed record QueuedExport(string RenderId, EditPlan Plan, int Rank, string? PatternName, DateTimeOffset QueuedAt, string? OutputPath = null);

/// <summary>Single worker: generation jobs and final exports run one at a time (predictable CPU, deterministic output).</summary>
public sealed class JobQueue(Store store, Func<PipelineRunner> runnerFactory, JobEvents events, ILogger<JobQueue> log) : BackgroundService
{
    sealed class JobWork
    {
        public CancellationTokenSource Cancellation { get; } = new();
        public volatile bool CancelRequested;
    }

    readonly Channel<Func<CancellationToken, Task>> _work = Channel.CreateUnbounded<Func<CancellationToken, Task>>();
    readonly ConcurrentDictionary<string, JobWork> _running = new();
    public ConcurrentDictionary<string, ExportStatus> Exports { get; } = new();
    public ConcurrentDictionary<string, PreviewProgress> Previews { get; } = new();

    /// <summary>Reports progress of the preview render of <paramref name="planId"/> at content <paramref name="planHash"/>; the latest started content owns the entry.</summary>
    public void ReportPreview(string planId, string planHash, double progress, string? step, bool start = false) =>
        Previews.AddOrUpdate(planId, new PreviewProgress(true, progress, step, planHash),
            (_, old) => start || old.PlanHash == planHash ? new PreviewProgress(true, progress, step, planHash) : old);

    /// <summary>Clears the preview progress only when it still belongs to the render of <paramref name="planHash"/>.</summary>
    public void EndPreview(string planId, string planHash)
    {
        while (Previews.TryGetValue(planId, out var p) && p.PlanHash == planHash)
            if (Previews.TryRemove(KeyValuePair.Create(planId, p))) return;
    }

    /// <summary>Jobs being generated (or waiting for their turn) right now.</summary>
    public IReadOnlyCollection<string> RunningJobIds => _running.Keys.ToList();

    public void EnqueueJob(Job job)
    {
        store.Atomic(() =>
        {
            var work = new JobWork();
            store.Put(Kinds.Job, job.Id, job.ProjectId, job);
            _running[job.Id] = work;
            events.Publish(new JobUpdate(job.Id, JobStatus.Queued, 0, "待機中"));
            _work.Writer.TryWrite(ct => RunJobAsync(job.Id, work, ct));
            return true;
        });
    }

    public bool Cancel(string jobId)
    {
        var work = store.Atomic(() =>
        {
            if (!_running.TryGetValue(jobId, out var item)) return null;
            var job = store.Get<Job>(Kinds.Job, jobId);
            if (job == null || job.Status is JobStatus.Ready or JobStatus.Done or JobStatus.Failed or JobStatus.Cancelled) return null;
            item.CancelRequested = true;
            if (job.Status == JobStatus.Queued)
            {
                store.Put(Kinds.Job, job.Id, job.ProjectId, job with { Status = JobStatus.Cancelled, Message = "キャンセルしました", FinishedAt = DateTimeOffset.UtcNow });
                RemoveRunning(jobId, item);
                events.Publish(new JobUpdate(job.Id, JobStatus.Cancelled, job.Progress, "キャンセルしました"));
            }
            return item;
        });
        if (work == null) return false;
        work.Cancellation.Cancel();
        return true;
    }

    // Called inside store.Atomic so a terminal transition cannot race cancellation or a replacement work item.
    void RemoveRunning(string jobId, JobWork work)
    {
        if (_running.TryGetValue(jobId, out var current) && ReferenceEquals(current, work)) _running.TryRemove(jobId, out _);
    }

    /// <summary>True while a generation job is queued/running or a final export is queued/rendering for the project.</summary>
    public bool IsBusy(string projectId) =>
        _running.Keys.Any(id => store.Parent(Kinds.Job, id) == projectId)
        || Exports.Values.Any(e => e.State is "queued" or "rendering" && store.Parent(Kinds.EditPlan, e.EditplanId) == projectId);

    /// <summary>True while the job is generating, or one of its edit plans is being exported or re-previewed.</summary>
    public bool IsJobBusy(string jobId, IReadOnlyCollection<string> planIds) =>
        _running.ContainsKey(jobId)
        || Previews.Keys.Any(planIds.Contains)
        || Exports.Values.Any(e => e.State is "queued" or "rendering" && planIds.Contains(e.EditplanId));

    /// <summary>No generation job, export or preview re-render is queued or running (nothing holds project files open).</summary>
    public bool IsIdle => _running.IsEmpty && Previews.IsEmpty && !Exports.Values.Any(e => e.State is "queued" or "rendering");

    /// <summary>Drops in-memory state for deleted documents.</summary>
    public void Forget(IEnumerable<string> jobIds, IEnumerable<string> renderIds)
    {
        foreach (var j in jobIds) events.Forget(j);
        foreach (var r in renderIds) { Exports.TryRemove(r, out _); ForgetQueued(r); }
    }

    public void EnqueueExport(string renderId, EditPlan plan, int rank, string? patternName = null) =>
        EnqueueExport(new QueuedExport(renderId, plan, rank, patternName, DateTimeOffset.UtcNow), "待機中");

    void EnqueueExport(QueuedExport request, string message)
    {
        var (renderId, plan, rank, patternName, queuedAt, _) = request;
        store.Put(Kinds.ExportQueue, renderId, plan.ProjectId, request);
        Exports[renderId] = new ExportStatus(renderId, plan.EditplanId, "queued", message, QueuedAt: queuedAt, PlanHash: EditPlanFingerprint.Of(plan));
        _work.Writer.TryWrite(async ct =>
        {
            // queued → rendering only if nobody cancelled it meanwhile (CancelExport makes the opposite transition atomically)
            if (!Exports.TryGetValue(renderId, out var queued) || queued.State != "queued"
                || !Exports.TryUpdate(renderId, queued with { State = "rendering", Message = "書き出しています（2パス音量調整・QA を含みます）", Progress = 0 }, queued)) return;
            Render? render = null; bool kept = false;
            try
            {
                var runner = runnerFactory();
                var project = store.Get<Project>(Kinds.Project, plan.ProjectId)!;
                DiscardInterrupted(renderId);
                var baseName = PipelineRunner.ExportBaseName(project, plan, rank);
                var report = new Media.SyncProgress<(double Progress, string Step)>(p =>
                    Exports[renderId] = Exports[renderId] with { Progress = Math.Round(Math.Max(Exports[renderId].Progress ?? 0, 0.95 * p.Progress), 4), Step = p.Step });
                // the video and every other file are made in the export's staging folder and published together by CommitExport
                render = await runner.RenderAsync(plan, preview: false, ct, baseName, renderId, report, patternName);
                var cand = plan.Provenance.CandidateId is string cid ? store.Get<Candidate>(Kinds.Candidate, cid) : null;
                if (cand != null)
                {
                    Exports[renderId] = Exports[renderId] with { Progress = 0.95, Step = "投稿用のタイトル・説明文の案を作っています" };
                    var md = await runner.MetadataAsync(cand, plan, ct);
                    var post = await runner.PostKitAsync(cand, plan, ct);
                    Exports[renderId] = Exports[renderId] with { Progress = 0.97, Step = "投稿用の成果物を作っています（設定時は Viva Engage 画像も生成します）" };
                    render = await runner.EngageImageAsync(render, plan, post, ct);
                    var mdFile = Path.ChangeExtension(render.Path, ".metadata.md");
                    await File.WriteAllTextAsync(mdFile, md + Planning.PostCopy.Markdown(post), ct);
                    render = await PipelineRunner.WritePostFilesAsync(render, post, ct);
                    render.Outputs["metadata"] = mdFile;
                }
                // the record and the removal of the queue entry are one transaction: a crash never leaves a finished export queued (it would render again)
                render = runner.CommitExport(render, plan, baseName, patternName, renderId);
                kept = true;
                Exports[renderId] = Exports[renderId] with { State = "done", Message = "書き出しが完了しました", Progress = 1, Step = null };
            }
            catch (QaBlockedException qa) { Exports[renderId] = Exports[renderId] with { State = "failed", Message = qa.Message, Failures = qa.Failures, ErrorCode = "E-QA-HARDFAIL" }; }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "export {Render} failed", renderId);
                Exports[renderId] = Exports[renderId] with { State = "failed", Message = ex.Message, ErrorCode = (ex as Media.FFmpegException)?.Code ?? (ex as PipelineException)?.Code ?? "E-RND-FFMPEG" };
            }
            finally
            {
                // rendered but not recorded (the posting texts failed, or the app stopped): nothing of it is published.
                // RenderAsync already cleans up after its own failures.
                if (!kept && render != null && store.Get<Project>(Kinds.Project, plan.ProjectId) is { } owner) PipelineRunner.DiscardStaging(owner, renderId);
                // Shutdown keeps the request so the export resumes on the next start (NFR-REL-02); any other end is final.
                if (!ct.IsCancellationRequested) ForgetQueued(renderId);
                else log.LogInformation("export {Render} interrupted by shutdown; it resumes on the next start", renderId);
            }
        });
    }

    /// <summary>Removes what a run of this export left when the app was killed in the middle of it (nothing could clean up then).</summary>
    void DiscardInterrupted(string renderId)
    {
        try
        {
            var queued = store.Get<QueuedExport>(Kinds.ExportQueue, renderId);
            // a recorded export's files are published, never discarded
            if (store.GetJson(Kinds.Render, renderId) != null) return;
            if (queued != null && store.Get<Project>(Kinds.Project, queued.Plan.ProjectId) is { } project) PipelineRunner.DiscardStaging(project, renderId);
            // versions before the staging folder rendered under the final name directly
            if (queued?.OutputPath is { } earlier) PipelineRunner.DiscardExportFiles(earlier);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { log.LogWarning(ex, "could not remove the files of the interrupted export {Render}", renderId); }
    }

    void ForgetQueued(string renderId)
    {
        try { store.Delete([(Kinds.ExportQueue, renderId)]); }
        catch (Exception ex) { log.LogWarning(ex, "could not clear the queued export {Render}", renderId); }
    }

    /// <summary>Withdraws an export that has not started yet. A running export is left to finish (no half-written files).</summary>
    public bool CancelExport(string renderId)
    {
        if (!(Exports.TryGetValue(renderId, out var cur) && cur.State == "queued"
            && Exports.TryUpdate(renderId, cur with { State = "cancelled", Message = "書き出しを取り消しました" }, cur))) return false;
        DiscardInterrupted(renderId);
        ForgetQueued(renderId);
        return true;
    }

    /// <summary>The queued or rendering export of an edit plan, if any.</summary>
    public ExportStatus? ActiveExport(string editplanId) =>
        Exports.Values.FirstOrDefault(e => e.EditplanId == editplanId && e.State is "queued" or "rendering");

    /// <summary>The most recently queued export of an edit plan in this run of the app, whatever its state.</summary>
    public ExportStatus? LatestExport(string editplanId) =>
        Exports.Values.Where(e => e.EditplanId == editplanId).MaxBy(e => e.QueuedAt);

    async Task RunJobAsync(string jobId, JobWork work, CancellationToken stopping)
    {
        var job = store.Atomic(() =>
        {
            if (!_running.TryGetValue(jobId, out var current) || !ReferenceEquals(current, work)) return null;
            var queued = store.Get<Job>(Kinds.Job, jobId);
            if (queued == null || queued.Status is JobStatus.Cancelled or JobStatus.Failed or JobStatus.Done or JobStatus.Ready)
            {
                RemoveRunning(jobId, work);
                return null;
            }
            queued = queued with { Status = JobStatus.Ingesting, StartedAt = DateTimeOffset.UtcNow };
            store.Put(Kinds.Job, queued.Id, queued.ProjectId, queued);
            return queued;
        });
        if (job == null) return;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stopping, work.Cancellation.Token);
        var ct = linked.Token;
        DateTime lastPut = default; string? lastKey = null;
        // synchronous + in order (Progress<T> would post to the thread pool and could show an older value last)
        var progress = new Media.SyncProgress<JobUpdate>(u =>
        {
            store.Atomic(() =>
            {
                if (!_running.TryGetValue(jobId, out var current) || !ReferenceEquals(current, work) || work.CancelRequested) return false;
                var key = $"{u.Stage}|{u.Message}";
                if (key != lastKey || DateTime.UtcNow - lastPut > TimeSpan.FromSeconds(1))
                {
                    var cur = store.Get<Job>(Kinds.Job, jobId);
                    if (cur == null || cur.Status is JobStatus.Cancelled or JobStatus.Failed or JobStatus.Ready or JobStatus.Done) return false;
                    store.Put(Kinds.Job, jobId, cur.ProjectId, cur with { Status = u.Stage, Progress = u.Progress, Message = u.Message });
                    lastKey = key; lastPut = DateTime.UtcNow;
                }
                events.Publish(u);
                return true;
            });
        });
        try
        {
            ct.ThrowIfCancellationRequested();
            var done = await runnerFactory().GenerateAsync(job, progress, ct);
            done = done with { FinishedAt = DateTimeOffset.UtcNow };
            store.Atomic(() =>
            {
                if (work.CancelRequested) throw new OperationCanceledException(work.Cancellation.Token);
                store.Put(Kinds.Job, job.Id, job.ProjectId, done);
                RemoveRunning(jobId, work);
                events.Publish(new JobUpdate(job.Id, JobStatus.Ready, 1, done.Message));
                return true;
            });
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested || work.CancelRequested)
        {
            store.Atomic(() =>
            {
                if (stopping.IsCancellationRequested && !work.CancelRequested)
                {
                    // Shutdown leaves the job unfinished so it resumes on the next start (NFR-REL-02).
                    RemoveRunning(jobId, work);
                    log.LogInformation("job {Job} interrupted by shutdown; it resumes on the next start", jobId);
                }
                else if (store.Get<Job>(Kinds.Job, jobId) is Job cur)
                {
                    store.Put(Kinds.Job, cur.Id, cur.ProjectId, cur with { Status = JobStatus.Cancelled, Message = "キャンセルしました", FinishedAt = DateTimeOffset.UtcNow });
                    RemoveRunning(jobId, work);
                    events.Publish(new JobUpdate(cur.Id, JobStatus.Cancelled, cur.Progress, "キャンセルしました"));
                }
                return true;
            });
        }
        catch (Exception ex)
        {
            var code = ex switch { PipelineException p => p.Code, Media.IngestException i => i.Code, Media.FFmpegException f => f.Code, _ => "E-INTERNAL" };
            log.LogError(ex, "job {Job} failed", jobId);
            store.Atomic(() =>
            {
                if (store.Get<Job>(Kinds.Job, jobId) is Job cur)
                {
                    store.Put(Kinds.Job, cur.Id, cur.ProjectId, cur with { Status = JobStatus.Failed, ErrorCode = code, Message = ex.Message, FinishedAt = DateTimeOffset.UtcNow });
                    RemoveRunning(jobId, work);
                    events.Publish(new JobUpdate(cur.Id, JobStatus.Failed, cur.Progress, ex.Message));
                }
                return true;
            });
        }
        finally
        {
            store.Atomic(() => { RemoveRunning(jobId, work); return true; });
        }
    }

    /// <summary>Re-queues exports interrupted by a restart, oldest first; a request whose plan or project is gone is dropped.</summary>
    void ResumeExports()
    {
        List<QueuedExport> pending;
        try { pending = store.List<QueuedExport>(Kinds.ExportQueue); }
        catch (Exception ex) { log.LogWarning(ex, "could not read the queued exports"); return; }
        foreach (var e in pending.OrderBy(e => e.QueuedAt))
        {
            if (Exports.ContainsKey(e.RenderId)) continue;
            // finished, but an earlier version stopped between recording the render and removing its queue entry: rendering again would publish a duplicate
            if (store.GetJson(Kinds.Render, e.RenderId) != null)
            {
                ForgetQueued(e.RenderId);
                continue;
            }
            if (store.Get<EditPlan>(Kinds.EditPlan, e.Plan.EditplanId) == null || store.Get<Project>(Kinds.Project, e.Plan.ProjectId) == null)
            {
                DiscardInterrupted(e.RenderId);
                ForgetQueued(e.RenderId);
                continue;
            }
            log.LogInformation("resuming export {Render} of {Plan}", e.RenderId, e.Plan.EditplanId);
            EnqueueExport(e, "再開待ち");
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // NFR-REL-02 / UX-05: resume jobs interrupted by a restart (stages are cached, so this is cheap), in the order they were requested:
        // the store lists by last update, and a short must still run after the job whose analysis it reuses (FR-SHORT-01)
        foreach (var j in store.List<Job>(Kinds.Job).Where(j => j.Status is not (JobStatus.Ready or JobStatus.Done or JobStatus.Failed or JobStatus.Cancelled))
                     .OrderBy(j => j.CreatedAt).ThenBy(j => j.Id, StringComparer.Ordinal))
        {
            store.Atomic(() =>
            {
                var current = store.Get<Job>(Kinds.Job, j.Id);
                if (current == null || current.Status is JobStatus.Ready or JobStatus.Done or JobStatus.Failed or JobStatus.Cancelled || _running.ContainsKey(j.Id)) return false;
                log.LogInformation("resuming job {Job} ({Status})", current.Id, current.Status);
                EnqueueJob(current with { Status = JobStatus.Queued, Message = "再開待ち" });
                return true;
            });
        }
        try { PipelineRunner.RollForwardStaging(store); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log.LogWarning(ex, "could not finish publishing interrupted exports"); }
        ResumeExports();
        await foreach (var work in _work.Reader.ReadAllAsync(stoppingToken))
        {
            try { await work(stoppingToken); }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "work item failed"); }
        }
    }
}
