using System.Collections.Concurrent;
using System.Threading.Channels;
using VideoCreator.Models;
using VideoCreator.Storage;

namespace VideoCreator.App;

/// <summary>One piece of work the app is doing without anyone having to watch it.</summary>
public sealed record ActivityItem(string Key, string Kind, string Label, string? ProjectId, double? Progress = null, string? Step = null);

/// <summary>Everything running now. <see cref="Busy"/> is the count the tray, the sleep guard and the quit confirmation use.</summary>
public sealed record ActivitySnapshot(long Version, int Busy, List<ActivityItem> Items);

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
    ActivitySnapshot _current = new(0, 0, []);
    string _signature = "";

    public ActivitySnapshot Current => _current;

    /// <summary>Raised (on the refresh thread) when the busy count changes.</summary>
    public event Action<ActivitySnapshot>? BusyChanged;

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
            var busyChanged = items.Count != _current.Busy;
            _signature = signature;
            _current = new ActivitySnapshot(_current.Version + 1, items.Count, items);
            foreach (var ch in _subs.Values) ch.Writer.TryWrite(_current);
            if (busyChanged) BusyChanged?.Invoke(_current);
            return _current;
        }
    }

    List<ActivityItem> Collect()
    {
        var items = new List<ActivityItem>();
        foreach (var id in q.RunningJobIds.Order(StringComparer.Ordinal))
            if (rt.Store.Get<Job>(Kinds.Job, id) is { } job)
                items.Add(new($"job:{id}", "job", "動画の生成", job.ProjectId, Math.Round(job.Progress, 3), job.Message));
        foreach (var e in q.Exports.Values.Where(e => e.State is "queued" or "rendering").OrderBy(e => e.QueuedAt ?? DateTimeOffset.MaxValue).ThenBy(e => e.RenderId, StringComparer.Ordinal))
            items.Add(new($"export:{e.RenderId}", e.State == "queued" ? "export-queued" : "export", e.State == "queued" ? "書き出し待ち" : "書き出し",
                rt.Store.Get<EditPlan>(Kinds.EditPlan, e.EditplanId)?.ProjectId, e.Progress is { } p ? Math.Round(p, 3) : null, e.Step ?? e.Message));
        foreach (var w in bg.Running)
        {
            PreviewProgress? preview = null;
            if (w.Kind == "preview" && w.Key.Split(':') is [_, var planId, ..]) q.Previews.TryGetValue(planId, out preview);
            items.Add(new(w.Key, w.Kind, w.Label, w.ProjectId, preview is null ? null : Math.Round(preview.Progress, 3), preview?.Step));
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
