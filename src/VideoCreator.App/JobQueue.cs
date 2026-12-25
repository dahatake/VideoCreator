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
/// <param name="State">queued | rendering | paused | done | failed | cancelled. A paused export keeps its request and renders from the start when resumed.</param>
public sealed record ExportStatus(string RenderId, string EditplanId, string State, string? Message = null, List<QaResult>? Failures = null, string? ErrorCode = null, double? Progress = null, string? Step = null, DateTimeOffset? QueuedAt = null, string? PlanHash = null, string? PatternName = null);

/// <summary>Progress of an on-demand preview re-render (review screen); <paramref name="Running"/> is false when none is in flight.
/// <paramref name="PlanHash"/> is the plan content the render was started for: renders of an older content of the same plan never overwrite or clear it.</summary>
public sealed record PreviewProgress(bool Running, double Progress, string? Step, [property: System.Text.Json.Serialization.JsonIgnore] string? PlanHash = null);

/// <summary>The persisted request of a queued or rendering export: the plan snapshot it was queued with, so a restart renders exactly that.
/// <paramref name="OutputPath"/> is the video file of the run that started rendering: if the app was killed meanwhile, its unchecked files are removed before the export runs again.
/// <paramref name="Paused"/> keeps the request waiting for the user (also across restarts) instead of resuming it on the next start.</summary>
public sealed record QueuedExport(string RenderId, EditPlan Plan, int Rank, string? PatternName, DateTimeOffset QueuedAt, string? OutputPath = null, bool Paused = false)
{
    public bool IncludeTitle { get; init; }
    public string? FileNameTemplate { get; init; }
}

/// <summary>One queue in request order: a generation job runs alone; final exports render side by side up to <c>exportConcurrency</c> (x264 keeps a fixed
/// thread count, so the output stays deterministic). Pausing is a checkpoint, not a freeze: the work stops (releasing its slot, the CPU and its files) and resuming queues it again;
/// a generation continues from its cached stages, an export renders again from the start.</summary>
public sealed class JobQueue(Store store, Func<PipelineRunner> runnerFactory, JobEvents events, ILogger<JobQueue> log, int exportConcurrency = 1) : BackgroundService
{
    /// <summary>Largest accepted <c>VideoCreator:ExportConcurrency</c>.</summary>
    public const int MaxExportConcurrency = 4;
    readonly int _exportConcurrency = exportConcurrency is >= 1 and <= MaxExportConcurrency ? exportConcurrency
        : throw new ArgumentOutOfRangeException(nameof(exportConcurrency), $"VideoCreator:ExportConcurrency must be 1 to {MaxExportConcurrency}.");

    public const string PausedMessage = "一時停止中";
    public const string ResumeMessage = "再開待ち";
    const string CancelledMessage = "キャンセルしました";
    const string ExportCancelledMessage = "書き出しを取り消しました";

    sealed class JobWork
    {
        public CancellationTokenSource Cancellation { get; } = new();
        public volatile bool CancelRequested;
        public volatile bool PauseRequested;
    }

    /// <summary>A rendering export: why it is being stopped by the user (null = not), and the way to stop it.</summary>
    sealed class ExportRun
    {
        public CancellationTokenSource Cancellation { get; } = new();
        public volatile string? Stop;
    }

    /// <summary>A queued unit of work; exports may run side by side (<see cref="ExecuteAsync"/>), generation jobs never do.</summary>
    readonly record struct Work(Func<CancellationToken, Task> Run, bool Export);
    readonly Channel<Work> _work = Channel.CreateUnbounded<Work>();
    readonly ConcurrentDictionary<string, JobWork> _running = new();
    readonly ConcurrentDictionary<string, byte> _paused = new();
    readonly ConcurrentDictionary<string, ExportRun> _exportRuns = new();
    readonly Lock _exportGate = new();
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

    /// <summary>Jobs paused by the user (they wait until resumed or cancelled).</summary>
    public IReadOnlyCollection<string> PausedJobIds => _paused.Keys.ToList();

    static bool Finished(JobStatus s) => s is JobStatus.Ready or JobStatus.Done or JobStatus.Failed or JobStatus.Cancelled;

    public void EnqueueJob(Job job)
    {
        store.Atomic(() =>
        {
            var work = new JobWork();
            store.Put(Kinds.Job, job.Id, job.ProjectId, job);
            _running[job.Id] = work;
            _paused.TryRemove(job.Id, out _);
            events.Publish(new JobUpdate(job.Id, JobStatus.Queued, job.Progress, job.Message == ResumeMessage ? ResumeMessage : "待機中", FirstPreviewId: job.FirstPreviewId));
            _work.Writer.TryWrite(new(ct => RunJobAsync(job.Id, work, ct), Export: false));
            return true;
        });
    }

    public bool Cancel(string jobId)
    {
        var (ok, work) = store.Atomic(() =>
        {
            var job = store.Get<Job>(Kinds.Job, jobId);
            if (job is { Status: JobStatus.Paused } && !_running.ContainsKey(jobId))
            {
                MarkCancelled(job);
                return (true, (JobWork?)null);
            }
            if (!_running.TryGetValue(jobId, out var item)) return (false, null);
            if (job == null || Finished(job.Status)) return (false, null);
            item.CancelRequested = true;
            if (job.Status == JobStatus.Queued)
            {
                MarkCancelled(job);
                RemoveRunning(jobId, item);
                return (true, null);
            }
            return (true, item);
        });
        work?.Cancellation.Cancel();
        return ok;
    }

    /// <summary>Stops a queued or running job and keeps it paused (also across restarts). A running job stops at its next
    /// cancellation point; its finished stages are cached, so <see cref="Resume"/> continues from there.</summary>
    public bool Pause(string jobId)
    {
        var (ok, work) = store.Atomic(() =>
        {
            if (!_running.TryGetValue(jobId, out var item) || item.CancelRequested) return (false, (JobWork?)null);
            if (item.PauseRequested) return (true, null);
            var job = store.Get<Job>(Kinds.Job, jobId);
            if (job == null || Finished(job.Status) || job.Status == JobStatus.Paused) return (false, null);
            item.PauseRequested = true;
            if (job.Status == JobStatus.Queued)
            {
                MarkPaused(job);
                RemoveRunning(jobId, item);
                return (true, null);
            }
            return (true, item);
        });
        work?.Cancellation.Cancel();
        return ok;
    }

    /// <summary>Queues a paused job again (behind what is already waiting).</summary>
    public bool Resume(string jobId) => store.Atomic(() =>
    {
        var job = store.Get<Job>(Kinds.Job, jobId);
        if (job is not { Status: JobStatus.Paused } || _running.ContainsKey(jobId)) return false;
        EnqueueJob(job with { Status = JobStatus.Queued, Message = ResumeMessage });
        return true;
    });

    // Called inside store.Atomic.
    void MarkCancelled(Job job)
    {
        store.Put(Kinds.Job, job.Id, job.ProjectId, job with { Status = JobStatus.Cancelled, Message = CancelledMessage, FinishedAt = DateTimeOffset.UtcNow });
        _paused.TryRemove(job.Id, out _);
        events.Publish(new JobUpdate(job.Id, JobStatus.Cancelled, job.Progress, CancelledMessage, FirstPreviewId: job.FirstPreviewId));
    }

    // Called inside store.Atomic.
    void MarkPaused(Job job)
    {
        store.Put(Kinds.Job, job.Id, job.ProjectId, job with { Status = JobStatus.Paused, Message = PausedMessage });
        _paused[job.Id] = 0;
        events.Publish(new JobUpdate(job.Id, JobStatus.Paused, job.Progress, PausedMessage, FirstPreviewId: job.FirstPreviewId));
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

    /// <summary>No generation job, export or preview re-render is queued or running (nothing holds project files open).
    /// Paused work holds no files: it is not counted.</summary>
    public bool IsIdle => _running.IsEmpty && Previews.IsEmpty && !Exports.Values.Any(e => e.State is "queued" or "rendering");

    /// <summary>Drops in-memory state for deleted documents.</summary>
    public void Forget(IEnumerable<string> jobIds, IEnumerable<string> renderIds)
    {
        foreach (var j in jobIds) { events.Forget(j); _paused.TryRemove(j, out _); }
        foreach (var r in renderIds) { Exports.TryRemove(r, out _); ForgetQueued(r); }
    }

    public void EnqueueExport(string renderId, EditPlan plan, int rank, string? patternName = null, bool includeTitle = false) =>
        EnqueueExport(new QueuedExport(renderId, plan, rank, patternName, DateTimeOffset.UtcNow)
        {
            IncludeTitle = includeTitle,
            FileNameTemplate = Api.SavedExportFileName(store),
        }, "待機中");

    void EnqueueExport(QueuedExport request, string message)
    {
        var (renderId, plan, rank, patternName, queuedAt, _, _) = request;
        request = request with { Paused = false };
        store.Put(Kinds.ExportQueue, renderId, plan.ProjectId, request);
        Exports[renderId] = new ExportStatus(renderId, plan.EditplanId, "queued", message, QueuedAt: queuedAt, PlanHash: EditPlanFingerprint.Of(plan), PatternName: patternName);
        _work.Writer.TryWrite(new(async stopping =>
        {
            // queued → rendering only if nobody cancelled or paused it meanwhile (CancelExport/PauseExport make the opposite transition atomically)
            var run = new ExportRun();
            lock (_exportGate)
            {
                if (!Exports.TryGetValue(renderId, out var queued) || queued.State != "queued"
                    || !Exports.TryUpdate(renderId, queued with { State = "rendering", Message = "書き出しています（2パス音量調整・QA を含みます）", Progress = 0, Step = null }, queued)) return;
                _exportRuns[renderId] = run;
            }
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stopping, run.Cancellation.Token);
            var ct = linked.Token;
            Render? render = null; bool kept = false;
            try
            {
                var runner = runnerFactory();
                var project = store.Get<Project>(Kinds.Project, plan.ProjectId)!;
                DiscardInterrupted(renderId);
                var baseName = request.FileNameTemplate == null ? PipelineRunner.ExportBaseName(project, plan, rank) : null;
                var report = new Media.SyncProgress<(double Progress, string Step)>(p =>
                    Exports[renderId] = Exports[renderId] with { Progress = Math.Round(Math.Max(Exports[renderId].Progress ?? 0, 0.95 * p.Progress), 4), Step = p.Step });
                var cand = plan.Provenance.CandidateId is string cid ? store.Get<Candidate>(Kinds.Candidate, cid) : null;
                using var prepStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                Task<(string Markdown, string? Title, Planning.PostKit Post)>? posting = null;
                async Task<(string, string?, Planning.PostKit)> PreparePostingAsync(Candidate candidate)
                {
                    var (markdown, title) = await runner.MetadataAsync(candidate, plan, prepStop.Token, includeFileTitle: true);
                    prepStop.Token.ThrowIfCancellationRequested();
                    var post = await runner.PostKitAsync(candidate, plan, prepStop.Token);
                    return (markdown, title, post);
                }
                try
                {
                    // Text needs only the approved plan. Images and files still wait for the checked video.
                    render = await runner.RenderAsync(plan, preview: false, ct, baseName, renderId, report, patternName,
                        exportPreflightPassed: cand == null ? null : () => posting = PreparePostingAsync(cand));
                }
                finally
                {
                    // Do not leave a posting task running after the render fails or is stopped.
                    if (render == null && posting != null)
                    {
                        await prepStop.CancelAsync();
                        try { await posting; }
                        catch (OperationCanceledException) when (prepStop.IsCancellationRequested) { }
                        catch (Exception ex) { log.LogWarning(ex, "posting text preparation for export {Render} also failed", renderId); }
                    }
                }
                string? fileTitle = null;
                if (posting != null)
                {
                    if (!posting.IsCompleted)
                        Exports[renderId] = Exports[renderId] with { Progress = 0.95, Step = "投稿用のタイトル・説明文の案を作っています" };
                    var (md, title, post) = await posting;
                    fileTitle = title;
                    Exports[renderId] = Exports[renderId] with { Progress = 0.97, Step = "投稿用の成果物を作っています（設定時は Viva Engage 画像も生成します）" };
                    render = await runner.EngageImageAsync(render, plan, post, ct);
                    var mdFile = Path.ChangeExtension(render.Path, ".metadata.md");
                    await File.WriteAllTextAsync(mdFile, md + Planning.PostCopy.Markdown(post), ct);
                    render = await PipelineRunner.WritePostFilesAsync(render, post, ct);
                    render.Outputs["metadata"] = mdFile;
                }
                if (request.FileNameTemplate == null && request.IncludeTitle && fileTitle == null)
                    log.LogWarning("export {Render} has no usable content title", renderId);
                var formattedStem = request.FileNameTemplate is { } format ? ExportFileName.Stem(format, project, plan, fileTitle) : null;
                render = render with { Subtitle = fileTitle };
                ct.ThrowIfCancellationRequested();
                // the record and the removal of the queue entry are one transaction: a crash never leaves a finished export queued (it would render again)
                render = runner.CommitExport(render, plan, formattedStem ?? baseName ?? renderId, patternName, renderId,
                    fileTitle: formattedStem == null && request.IncludeTitle ? fileTitle : null, rank: rank, useTemplate: formattedStem != null);
                kept = true;
                Exports[renderId] = Exports[renderId] with { State = "done", Message = "書き出しが完了しました", Progress = 1, Step = null };
            }
            // stopped by the user: whatever the interrupted step threw (an ffmpeg run killed by the token may report a failure)
            catch (Exception) when (run.Stop != null && !stopping.IsCancellationRequested) { }
            catch (QaBlockedException qa) { Exports[renderId] = Exports[renderId] with { State = "failed", Message = qa.Message, Failures = qa.Failures, ErrorCode = "E-QA-HARDFAIL" }; }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "export {Render} failed", renderId);
                Exports[renderId] = Exports[renderId] with { State = "failed", Message = ex.Message, ErrorCode = (ex as Media.FFmpegException)?.Code ?? (ex as PipelineException)?.Code ?? "E-RND-FFMPEG" };
            }
            finally
            {
                // rendered but not recorded (the posting texts failed, the user stopped it, or the app stopped): nothing of it is published.
                // RenderAsync already cleans up after its own failures.
                if (!kept && render != null && store.Get<Project>(Kinds.Project, plan.ProjectId) is { } owner) PipelineRunner.DiscardStaging(owner, renderId);
                lock (_exportGate)
                {
                    _exportRuns.TryRemove(renderId, out _);
                    var stop = kept ? null : run.Stop;
                    if (stop == "pause")
                    {
                        // the request stays (marked paused, so a restart does not resume it); resuming renders from the start
                        DiscardInterrupted(renderId);
                        if (store.Get<QueuedExport>(Kinds.ExportQueue, renderId) is { } saved) store.Put(Kinds.ExportQueue, renderId, plan.ProjectId, saved with { Paused = true });
                        Exports[renderId] = Exports[renderId] with { State = "paused", Message = PausedMessage, Progress = null, Step = null };
                    }
                    else if (stop == "cancel")
                    {
                        DiscardInterrupted(renderId);
                        ForgetQueued(renderId);
                        Exports[renderId] = Exports[renderId] with { State = "cancelled", Message = ExportCancelledMessage, Step = null };
                    }
                    // Shutdown keeps the request so the export resumes on the next start (NFR-REL-02); any other end is final.
                    else if (!stopping.IsCancellationRequested) ForgetQueued(renderId);
                    else log.LogInformation("export {Render} interrupted by shutdown; it resumes on the next start", renderId);
                }
            }
        }, Export: true));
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

    /// <summary>Withdraws an export: a queued or paused one at once; a rendering one stops at its next step and publishes nothing
    /// (its files are made in the staging folder and removed). Returns false when there is nothing to stop.</summary>
    public bool CancelExport(string renderId)
    {
        lock (_exportGate)
        {
            if (!Exports.TryGetValue(renderId, out var cur)) return false;
            if (cur.State == "rendering") return StopRendering(renderId, "cancel");
            if (cur.State is not ("queued" or "paused")
                || !Exports.TryUpdate(renderId, cur with { State = "cancelled", Message = ExportCancelledMessage }, cur)) return false;
            DiscardInterrupted(renderId);
            ForgetQueued(renderId);
            return true;
        }
    }

    /// <summary>Keeps a queued or rendering export waiting until <see cref="ResumeExport"/> (also across restarts).
    /// A rendering export stops and discards its unfinished files; resuming renders it again from the start.</summary>
    public bool PauseExport(string renderId)
    {
        lock (_exportGate)
        {
            if (!Exports.TryGetValue(renderId, out var cur)) return false;
            if (cur.State == "rendering") return StopRendering(renderId, "pause");
            if (cur.State != "queued" || !Exports.TryUpdate(renderId, cur with { State = "paused", Message = PausedMessage, Progress = null, Step = null }, cur)) return false;
            if (store.Get<QueuedExport>(Kinds.ExportQueue, renderId) is { } saved) store.Put(Kinds.ExportQueue, renderId, saved.Plan.ProjectId, saved with { Paused = true });
            return true;
        }
    }

    /// <summary>Queues a paused export again (behind what is already waiting).</summary>
    public bool ResumeExport(string renderId)
    {
        lock (_exportGate)
        {
            if (!Exports.TryGetValue(renderId, out var cur) || cur.State != "paused") return false;
            if (store.Get<QueuedExport>(Kinds.ExportQueue, renderId) is not { } saved) return false;
            EnqueueExport(saved, ResumeMessage);
            return true;
        }
    }

    // Called under _exportGate. Cancelling wins over a pause that has not taken effect yet.
    bool StopRendering(string renderId, string why)
    {
        if (!_exportRuns.TryGetValue(renderId, out var run)) return false;
        if (run.Stop == "cancel") return why == "cancel";
        run.Stop = why;
        run.Cancellation.Cancel();
        return true;
    }

    /// <summary>The queued, rendering or paused export of an edit plan, if any (a paused one still holds its request).</summary>
    public ExportStatus? ActiveExport(string editplanId) =>
        Exports.Values.FirstOrDefault(e => e.EditplanId == editplanId && e.State is "queued" or "rendering" or "paused");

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
        DateTime lastPut = default; string? lastKey = null; string? lastPreview = null;
        // synchronous + in order (Progress<T> would post to the thread pool and could show an older value last)
        var progress = new Media.SyncProgress<JobUpdate>(u =>
        {
            store.Atomic(() =>
            {
                if (!_running.TryGetValue(jobId, out var current) || !ReferenceEquals(current, work)) return false;
                if (work.CancelRequested || work.PauseRequested)
                {
                    // Save a checkpoint reached just as a stop was requested, without posting more running progress.
                    if ((u.PlannedJob != null || u.FirstPreviewId != lastPreview) && store.Get<Job>(Kinds.Job, jobId) is { } interrupted)
                        store.Put(Kinds.Job, jobId, interrupted.ProjectId, (u.PlannedJob ?? interrupted) with
                        {
                            Status = interrupted.Status, Progress = interrupted.Progress, Message = interrupted.Message,
                            FirstPreviewId = u.FirstPreviewId ?? interrupted.FirstPreviewId,
                        });
                    lastPreview = u.FirstPreviewId;
                    return false;
                }
                var key = $"{u.Stage}|{u.Message}";
                if (u.PlannedJob != null || key != lastKey || u.FirstPreviewId != lastPreview || DateTime.UtcNow - lastPut > TimeSpan.FromSeconds(1))
                {
                    var cur = store.Get<Job>(Kinds.Job, jobId);
                    if (cur == null || Finished(cur.Status) || cur.Status == JobStatus.Paused) return false;
                    store.Put(Kinds.Job, jobId, cur.ProjectId, (u.PlannedJob ?? cur) with { Status = u.Stage, Progress = u.Progress, Message = u.Message, FirstPreviewId = u.FirstPreviewId });
                    lastKey = key; lastPut = DateTime.UtcNow; lastPreview = u.FirstPreviewId;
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
                if (work.CancelRequested || work.PauseRequested) throw new OperationCanceledException(work.Cancellation.Token);
                store.Put(Kinds.Job, job.Id, job.ProjectId, done);
                RemoveRunning(jobId, work);
                events.Publish(new JobUpdate(job.Id, JobStatus.Ready, 1, done.Message, FirstPreviewId: done.FirstPreviewId));
                return true;
            });
        }
        // stopped by the user, or by shutdown (whatever the interrupted step threw: an ffmpeg run killed by the token may report a failure)
        catch (Exception ex) when (ex is OperationCanceledException && stopping.IsCancellationRequested || work.CancelRequested || work.PauseRequested)
        {
            store.Atomic(() =>
            {
                if (work.CancelRequested)
                {
                    if (store.Get<Job>(Kinds.Job, jobId) is Job cur) MarkCancelled(cur);
                }
                else if (work.PauseRequested)
                {
                    // the finished stages are cached: resuming continues from them (NFR-REL-02); a shutdown meanwhile keeps it paused
                    if (store.Get<Job>(Kinds.Job, jobId) is Job cur && !Finished(cur.Status)) MarkPaused(cur);
                }
                else log.LogInformation("job {Job} interrupted by shutdown; it resumes on the next start", jobId);
                RemoveRunning(jobId, work);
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
                    events.Publish(new JobUpdate(cur.Id, JobStatus.Failed, cur.Progress, ex.Message, FirstPreviewId: cur.FirstPreviewId));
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
            if (e.Paused)
            {
                Exports[e.RenderId] = new ExportStatus(e.RenderId, e.Plan.EditplanId, "paused", PausedMessage, QueuedAt: e.QueuedAt, PlanHash: EditPlanFingerprint.Of(e.Plan), PatternName: e.PatternName);
                continue;
            }
            log.LogInformation("resuming export {Render} of {Plan}", e.RenderId, e.Plan.EditplanId);
            EnqueueExport(e, ResumeMessage);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // NFR-REL-02 / UX-05: resume jobs interrupted by a restart (stages are cached, so this is cheap), in the order they were requested:
        // the store lists by last update, and a short must still run after the job whose analysis it reuses (FR-SHORT-01).
        // A job the user paused stays paused until it is resumed.
        foreach (var j in store.List<Job>(Kinds.Job).Where(j => !Finished(j.Status))
                     .OrderBy(j => j.CreatedAt).ThenBy(j => j.Id, StringComparer.Ordinal))
        {
            store.Atomic(() =>
            {
                var current = store.Get<Job>(Kinds.Job, j.Id);
                if (current == null || Finished(current.Status) || _running.ContainsKey(j.Id)) return false;
                if (current.Status == JobStatus.Paused) { _paused[current.Id] = 0; return false; }
                log.LogInformation("resuming job {Job} ({Status})", current.Id, current.Status);
                EnqueueJob(current with { Status = JobStatus.Queued, Message = ResumeMessage });
                return true;
            });
        }
        try { PipelineRunner.RollForwardStaging(store); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log.LogWarning(ex, "could not finish publishing interrupted exports"); }
        var movedExports = PipelineRunner.MoveLegacyExports(store, (id, ex) => log.LogWarning(ex, "could not move export {Render} into its project's Artifacts folder", id));
        if (movedExports > 0) log.LogInformation("moved {Count} exports into their projects' Artifacts folders", movedExports);
        ResumeExports();
        // Requests start in the order they were made. Up to _exportConcurrency exports render side by side: one export keeps only a part of the CPU busy
        // (x264 runs with a fixed thread count for deterministic output, and the loudness, QA and thumbnail passes are single-threaded).
        // A generation job still runs alone: it starts once the exports queued before it are finished, and nothing after it starts until it ends.
        using var slots = new SemaphoreSlim(_exportConcurrency);
        var exports = new List<Task>();
        try
        {
            await foreach (var work in _work.Reader.ReadAllAsync(stoppingToken))
            {
                if (work.Export)
                {
                    await slots.WaitAsync(stoppingToken);
                    exports.RemoveAll(t => t.IsCompleted);
                    exports.Add(Task.Run(async () =>
                    {
                        try { await RunAsync(work, stoppingToken); }
                        finally { slots.Release(); }
                    }, CancellationToken.None));
                }
                else
                {
                    await Task.WhenAll(exports);
                    exports.Clear();
                    await RunAsync(work, stoppingToken);
                }
            }
        }
        // shutdown: running exports observe the token and keep their requests for the next start; wait for that before the store goes away
        finally { await Task.WhenAll(exports); }
    }

    async Task RunAsync(Work work, CancellationToken stoppingToken)
    {
        try { await work.Run(stoppingToken); }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "work item failed"); }
    }
}
