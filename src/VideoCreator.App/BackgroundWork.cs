using System.Collections.Concurrent;

namespace VideoCreator.App;

/// <summary>
/// Long API work (preview renders, AI repair, analysis) that must finish even when the browser tab that asked for it is closed
/// or reloaded. The work runs on the app's lifetime instead of the request: the request only waits for it, so a disconnect
/// ends the wait, not the work, and saving the result is part of the work. A second request for the same key joins the running
/// work (the reloaded page gets the same result) or is told it is busy. Shutdown cancels the work and waits for it.
/// </summary>
public sealed class BackgroundWork(IHostApplicationLifetime life, ILogger<BackgroundWork> log) : IHostedService
{
    public sealed record Item(string Key, string Kind, string Label, string? ProjectId, DateTimeOffset StartedAt);

    sealed record Entry(Item Item, Task Task);

    readonly ConcurrentDictionary<string, Entry> _items = new();
    readonly Lock _gate = new();

    /// <summary>The work running now, oldest first.</summary>
    public IReadOnlyList<Item> Running => _items.Values.Select(e => e.Item).OrderBy(i => i.StartedAt).ToList();

    public bool IsRunning(string key) => _items.ContainsKey(key);

    public bool Any(Func<Item, bool> match) => _items.Values.Any(e => match(e.Item));

    /// <summary>
    /// Starts <paramref name="work"/> under <paramref name="key"/>, or returns the running work of that key when <paramref name="join"/> is set.
    /// Throws <see cref="BusyException"/> when the key is running and joining is not allowed.
    /// </summary>
    public Task<T> Run<T>(string key, string kind, string label, string? projectId, Func<CancellationToken, Task<T>> work, bool join = true)
    {
        lock (_gate)
        {
            if (_items.TryGetValue(key, out var running))
            {
                if (join && running.Task is Task<T> same) return same;
                throw new BusyException(running.Item);
            }
            var stopping = life.ApplicationStopping;
            var task = Task.Run(() => work(stopping), CancellationToken.None);
            var entry = new Entry(new Item(key, kind, label, projectId, DateTimeOffset.UtcNow), task);
            _items[key] = entry;
            _ = task.ContinueWith(t =>
            {
                _items.TryRemove(new KeyValuePair<string, Entry>(key, entry));
                if (t.IsFaulted && t.Exception?.GetBaseException() is { } ex && ex is not OperationCanceledException)
                    log.LogWarning(ex, "background work {Key} failed", key);
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return task;
        }
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>The host cancels <see cref="IHostApplicationLifetime.ApplicationStopping"/> first; this waits until the work has stopped.</summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        var tasks = _items.Values.Select(e => e.Task).ToArray();
        if (tasks.Length == 0) return;
        try { await Task.WhenAll(tasks).WaitAsync(cancellationToken); }
        catch (Exception) { /* outcomes are logged by the continuation; shutdown must go on */ }
    }

    public sealed class BusyException(Item item) : Exception($"{item.Label} is already running")
    {
        public Item Item { get; } = item;
    }
}
