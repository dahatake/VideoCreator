using System.Collections.Concurrent;
using System.Threading.Channels;
using VideoCreator.Models;
using VideoCreator.Storage;

namespace VideoCreator.App;

/// <summary>One piece of work the app is doing without anyone having to watch it.</summary>
/// <param name="State">running | queued | paused.</param>
/// <param name="Target">The job id (kind job) or render id (kind export*) the <paramref name="Actions"/> and links address.</param>
/// <param name="Actions">What the user can do with it now: pause, resume, cancel (empty for short work that cannot be stopped).</param>
/// <param name="Detail">Templates of a job (<paramref name="Presets"/> are their ids), pattern of an export.</param>
/// <param name="Since">When it started (running) or was queued.</param>
public sealed record ActivityItem(string Key, string Kind, string Label, string? ProjectId, double? Progress = null, string? Step = null,
    string State = "running", string? Target = null, List<string>? Actions = null, string? ProjectName = null, string? Detail = null, DateTimeOffset? Since = null,
    List<string>? Presets = null);

/// <summary>Everything running, waiting or paused now. <see cref="Busy"/> (paused work excluded: it holds no CPU or files)
/// is the count the tray, the sleep guard and the quit confirmation use.</summary>
public sealed record ActivitySnapshot(long Version, int Busy, List<ActivityItem> Items);

/// <summary>A big step for one video ended: <paramref name="Step"/> is "analysis" (generation) or "export". <paramref name="Target"/> is the page to open.</summary>
public sealed record ActivityCompletion(string Step, string ProjectId, string ProjectName, bool Ok, string Target);

/// <summary>
/// Turns the change between two activity snapshots into "this video's analysis / export is done" — once per video: while another
/// generation (or export) of the same project is still queued or running, the result waits for it. Work the user paused or cancelled,
/// work interrupted by shutdown and small work (previews, registrations…) is never reported.
/// </summary>
public sealed class CompletionTracker
{
    sealed class Pending { public bool Failed; public string Target = ""; }

    readonly Dictionary<(string Step, string ProjectId), Pending> _pending = [];
    List<ActivityItem> _previous = [];

    public static string? StepOf(ActivityItem item) => item.Kind switch { "job" => "analysis", "export" or "export-queued" => "export", _ => null };

    /// <param name="outcome">The final result of an item that is no longer running: true = finished, false = failed, null = not to report (paused, cancelled, interrupted).</param>
    public List<(string Step, string ProjectId, bool Ok, string Target)> Update(List<ActivityItem> current, Func<ActivityItem, bool?> outcome)
    {
        var running = current.Select(i => i.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var gone in _previous.Where(i => !running.Contains(i.Key)))
        {
            if (StepOf(gone) is not { } step || gone.ProjectId is not { } project || outcome(gone) is not { } ok) continue;
            var p = _pending.TryGetValue((step, project), out var found) ? found : _pending[(step, project)] = new Pending();
            p.Failed |= !ok;
            p.Target = gone.Key.Split(':', 2) is [_, var id] ? (step == "analysis" ? $"#/job/{id}" : $"#/render/{id}") : "";
        }
        _previous = current;
        var done = new List<(string, string, bool, string)>();
        foreach (var ((step, project), p) in _pending.ToList())
        {
            if (current.Any(i => i.ProjectId == project && StepOf(i) == step && i.State != "paused")) continue;
            _pending.Remove((step, project));
            done.Add((step, project, !p.Failed, p.Target));
        }
        return done;
    }
}

/// <summary>
/// One view of all long work (generation jobs, queued and running exports, preview renders, detached API work and the brand-kit
/// preparation), so a page opened later — or the tray — can see what is still running after the page that started it was closed.
/// The snapshot is rebuilt twice a second and pushed to subscribers only when it changed.
/// </summary>
public sealed class ActivityHub(Runtime rt, JobQueue q, BackgroundWork bg, BrandKitWorker brand) : BackgroundService
{
    static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(500);

    readonly ConcurrentDictionary<Guid, Channel<ActivitySnapshot>> _subs = new();
    readonly Lock _gate = new();
    readonly CompletionTracker _completions = new();
    ActivitySnapshot _current = new(0, 0, []);
    string _signature = "";

    public ActivitySnapshot Current => _current;

    /// <summary>Raised (on the refresh thread) when the busy count changes.</summary>
    public event Action<ActivitySnapshot>? BusyChanged;

    /// <summary>Raised (on the refresh thread) once when a video's analysis or export has ended (see <see cref="CompletionTracker"/>).</summary>
    public event Action<ActivityCompletion>? Completed;

    public (Guid Id, ChannelReader<ActivitySnapshot> Reader) Subscribe()
    {
        var ch = Channel.CreateBounded<ActivitySnapshot>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });
        var id = Guid.NewGuid();
        _subs[id] = ch;
        ch.Writer.TryWrite(_current);
        return (id, ch.Reader);
    }

    public void Unsubscribe(Guid id) { if (_subs.TryRemove(id, out var ch)) ch.Writer.TryComplete(); }

    /// <summary>Rebuilds the snapshot now; publishes it when it differs from the last one.</summary>
    public ActivitySnapshot Refresh()
    {
        var items = Collect();
        var signature = Json.Serialize(items);
        lock (_gate)
        {
            if (signature == _signature) return _current;
            var busy = items.Count(i => i.State != "paused");
            var busyChanged = busy != _current.Busy;
            _signature = signature;
            _current = new ActivitySnapshot(_current.Version + 1, busy, items);
            foreach (var ch in _subs.Values) ch.Writer.TryWrite(_current);
            if (busyChanged) BusyChanged?.Invoke(_current);
            foreach (var (step, project, ok, target) in _completions.Update(items, Outcome))
                Completed?.Invoke(new ActivityCompletion(step, project, rt.Store.Get<Project>(Kinds.Project, project)?.Name ?? "", ok, target));
            return _current;
        }
    }

    bool? Outcome(ActivityItem item)
    {
        var id = item.Key.Split(':', 2) is [_, var rest] ? rest : "";
        if (item.Kind == "job")
            return rt.Store.Get<Job>(Kinds.Job, id)?.Status switch { JobStatus.Ready or JobStatus.Done => true, JobStatus.Failed => false, _ => null };
        return q.Exports.TryGetValue(id, out var e) ? e.State switch { "done" => true, "failed" => false, _ => null } : null;
    }

    List<ActivityItem> Collect()
    {
        var items = new List<ActivityItem>();
        var names = new Dictionary<string, string?>();
        string? ProjectName(string? id) =>
            id == null ? null : names.TryGetValue(id, out var n) ? n : names[id] = rt.Store.Get<Project>(Kinds.Project, id)?.Name;
        // the queue runs one generation or export at a time, in the order requested
        var running = q.RunningJobIds.ToHashSet();
        var jobs = running.Concat(q.PausedJobIds).Distinct()
            .Select(id => rt.Store.Get<Job>(Kinds.Job, id)).OfType<Job>()
            .OrderBy(j => j.CreatedAt).ThenBy(j => j.Id, StringComparer.Ordinal);
        foreach (var job in jobs)
        {
            var state = job.Status switch { JobStatus.Paused => "paused", JobStatus.Queued => "queued", _ => "running" };
            if (state != "paused" && !running.Contains(job.Id)) continue;
            List<string> actions = state == "paused" ? ["resume", "cancel"] : ["pause", "cancel"];
            var presets = string.Join("・", job.PresetIds.Select(p => rt.Presets.TryGetValue(p, out var pr) ? pr.Name : p));
            items.Add(new($"job:{job.Id}", "job", "自動編集の分析", job.ProjectId, Math.Round(job.Progress, 3), job.Message, state, job.Id, actions,
                ProjectName(job.ProjectId), presets, state == "running" ? job.StartedAt ?? job.CreatedAt : job.CreatedAt, job.PresetIds));
        }
        foreach (var e in q.Exports.Values.Where(e => e.State is "queued" or "rendering" or "paused").OrderBy(e => e.QueuedAt ?? DateTimeOffset.MaxValue).ThenBy(e => e.RenderId, StringComparer.Ordinal))
        {
            var state = e.State switch { "rendering" => "running", var s => s };
            var pid = rt.Store.Parent(Kinds.EditPlan, e.EditplanId);
            List<string> actions = state == "paused" ? ["resume", "cancel"] : ["pause", "cancel"];
            items.Add(new($"export:{e.RenderId}", state == "queued" ? "export-queued" : "export", state == "queued" ? "書き出し待ち" : "書き出し",
                pid, e.Progress is { } p ? Math.Round(p, 3) : null, e.Step ?? e.Message, state, e.RenderId, actions, ProjectName(pid), e.PatternName, e.QueuedAt));
        }
        foreach (var w in bg.Running)
        {
            PreviewProgress? preview = null;
            if (w.Kind == "preview" && w.Key.Split(':') is [_, var planId, ..]) q.Previews.TryGetValue(planId, out preview);
            items.Add(new(w.Key, w.Kind, w.Label, w.ProjectId, preview is null ? null : Math.Round(preview.Progress, 3), preview?.Step, ProjectName: ProjectName(w.ProjectId)));
        }
        if (brand.Current is { State: "running" } b)
            items.Add(new("brandkit", "brandkit", "ブランドキットの準備", null, Math.Round(b.Progress, 3), b.Stage));
        return items;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        try
        {
            do
            {
                try { Refresh(); }
                catch (Exception ex) when (ex is not OperationCanceledException) { /* a store read raced a delete; the next tick sees a settled state */ }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) { }
        foreach (var id in _subs.Keys) Unsubscribe(id);
    }
}
