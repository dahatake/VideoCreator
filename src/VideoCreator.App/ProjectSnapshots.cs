using VideoCreator.Models;
using VideoCreator.Storage;

namespace VideoCreator.App;

/// <summary>
/// Keeps each project's snapshot (<see cref="ProjectSnapshot"/>) in its folder up to date, and brings projects back from snapshots found in the projects folder.
/// Writes are batched until the store has been quiet for a couple of seconds (at most <see cref="MaxDelay"/> while it keeps changing) and paused while the projects folder is being moved.
/// </summary>
public sealed class ProjectSnapshots : BackgroundService
{
    readonly Runtime _rt;
    readonly ProjectsLocation _loc;
    readonly ILogger<ProjectSnapshots> _log;
    readonly SemaphoreSlim _wake = new(0);
    readonly SemaphoreSlim _gate = new(1);
    readonly Dictionary<string, string> _written = [];
    /// <summary>Projects whose snapshot file matched the store at <c>Key</c> (<see cref="ProjectSnapshot.ChangeKeys"/>): skipped until the key changes.</summary>
    readonly Dictionary<string, (string Key, string Dir, List<string> Shas)> _current = new(StringComparer.Ordinal);
    readonly HashSet<string> _awaitingImportChoice = new(StringComparer.Ordinal);

    /// <summary>How long the store must be quiet before snapshots are written.</summary>
    internal TimeSpan Debounce { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>The longest a change waits while the store keeps changing (a running job reports progress every second).</summary>
    internal TimeSpan MaxDelay { get; set; } = TimeSpan.FromSeconds(30);

    long _changes;
    int _flushes;
    /// <summary>Snapshot passes run so far (each reads the whole store).</summary>
    internal int Flushes => Volatile.Read(ref _flushes);

    public ProjectSnapshots(Runtime rt, ProjectsLocation loc, ILogger<ProjectSnapshots> log)
    {
        _rt = rt; _loc = loc; _log = log;
        rt.Store.Changed += Signal;
        Signal();
    }

    void Signal()
    {
        Interlocked.Increment(ref _changes);
        if (_wake.CurrentCount == 0) { try { _wake.Release(); } catch (SemaphoreFullException) { } }
    }

    /// <summary>Brings back projects saved in the projects folders (current and earlier) that this device does not know yet.</summary>
    public RestoreResult Restore()
    {
        _gate.Wait();
        try
        {
            var result = ProjectSnapshot.Restore(_rt.Store, _loc.KnownRoots, _rt.Options.ResolvedDataDir);
            if (result.Restored.Count > 0) _log.LogInformation("Restored {Count} project(s) from the projects folder", result.Restored.Count);
            foreach (var project in result.Restored)
            {
                var path = ProjectSnapshot.StatePath(project.Folder);
                if (File.Exists(path)) _written[project.Id] = File.ReadAllText(path);
            }
            foreach (var f in result.Failed) _log.LogWarning("Could not restore {Folder}: {Reason}", f.Folder, f.Reason);
            return result;
        }
        finally { _gate.Release(); }
    }

    public ProjectFolderScan Scan()
    {
        _gate.Wait();
        try { return ProjectSnapshot.Scan(_rt.Store, _loc.KnownRoots); }
        finally { _gate.Release(); }
    }

    public ProjectImportResult Import(string folder, string mode)
    {
        _gate.Wait();
        try
        {
            var result = ProjectSnapshot.Import(_rt.Store, folder, _loc.KnownRoots, _rt.Options.ResolvedDataDir, mode);
            var project = _rt.Store.Get<Project>(Kinds.Project, result.Id);
            if (project != null && StorePaths.Normalize(project.Directory).Equals(StorePaths.Normalize(folder), StringComparison.OrdinalIgnoreCase))
            {
                var path = ProjectSnapshot.StatePath(folder);
                if (File.ReadAllText(path) == result.SnapshotText)
                {
                    _written[result.Id] = result.SnapshotText;
                    _awaitingImportChoice.Remove(result.Id);
                    Signal();
                }
                else if (_awaitingImportChoice.Add(result.Id))
                    _log.LogWarning("Project snapshot {Project} changed again during import; waiting for another import choice", result.Id);
            }
            return result;
        }
        finally { _gate.Release(); }
    }

    /// <summary>Writes the snapshots that changed. Returns the number of projects written.</summary>
    public int Flush()
    {
        _gate.Wait();
        try
        {
            Interlocked.Increment(ref _flushes);
            var keys = ProjectSnapshot.ChangeKeys(_rt.Store.Stamps(), _rt.Store.Generation);
            List<DocRow>? rows = null;   // the whole store (all JSON): read only when some project changed
            var written = 0;
            foreach (var (projectId, key) in keys)
            {
                // nothing in this project's snapshot changed since it was last written or found up to date
                if (_current.TryGetValue(projectId, out var known) && known.Key == key && !_awaitingImportChoice.Contains(projectId)
                    && Directory.Exists(known.Dir) && File.Exists(ProjectSnapshot.StatePath(known.Dir)))
                {
                    try { ProjectSnapshot.MirrorCache(known.Dir, _rt.Options.ResolvedDataDir, known.Shas); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _log.LogWarning(ex, "Could not save the snapshot of project {Project}", projectId); }
                    continue;
                }
                _current.Remove(projectId);
                rows ??= _rt.Store.Rows();
                var project = rows.FirstOrDefault(r => r.Kind == Kinds.Project && r.Id == projectId);
                if (project == null) continue;
                try
                {
                    var snap = ProjectSnapshot.Build(rows, project.Id);
                    var dir = snap == null ? null : Json.Deserialize<Project>(project.Json).Directory;
                    if (snap == null || !Directory.Exists(dir)) continue;
                    var text = ProjectSnapshot.ToText(snap);
                    var statePath = ProjectSnapshot.StatePath(dir);
                    if (_awaitingImportChoice.Contains(project.Id)) continue;
                    var hasBaseline = _written.TryGetValue(project.Id, out var baseline);
                    if (hasBaseline && !File.Exists(statePath))
                    {
                        if (_awaitingImportChoice.Add(project.Id))
                            _log.LogWarning("Project snapshot {Project} was removed outside this device; waiting for an import choice", project.Id);
                        continue;
                    }
                    if (File.Exists(statePath))
                    {
                        var saved = File.ReadAllText(statePath);
                        var previous = hasBaseline ? baseline! : text;
                        if (saved != previous)
                        {
                            if (_awaitingImportChoice.Add(project.Id))
                                _log.LogWarning("Project snapshot {Project} changed outside this device; waiting for an import choice", project.Id);
                            continue;
                        }
                    }
                    var shas = rows.Where(r => r.Kind == Kinds.Asset && r.Parent == project.Id).Select(r => Json.Deserialize<SourceAsset>(r.Json).Sha256).ToList();
                    ProjectSnapshot.MirrorCache(dir, _rt.Options.ResolvedDataDir, shas);
                    if (!(_written.TryGetValue(project.Id, out var last) && last == text && File.Exists(statePath)))
                    {
                        ProjectSnapshot.Write(dir, text);
                        _written[project.Id] = text;
                        written++;
                    }
                    _current[project.Id] = (key, dir, shas);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
                {
                    _log.LogWarning(ex, "Could not save the snapshot of project {Project}", project.Id);
                }
            }
            return written;
        }
        finally { _gate.Release(); }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (true)
            {
                await _wake.WaitAsync(stoppingToken);
                // wait until the store has been quiet for Debounce, but never longer than MaxDelay after the first change
                var first = System.Diagnostics.Stopwatch.GetTimestamp();
                long seen;
                do
                {
                    seen = Interlocked.Read(ref _changes);
                    await Task.Delay(Debounce, stoppingToken);
                }
                while (Interlocked.Read(ref _changes) != seen && System.Diagnostics.Stopwatch.GetElapsedTime(first) + Debounce <= MaxDelay);
                while (_loc.IsMoving) await Task.Delay(500, stoppingToken);
                // the changes signalled until now are all in this pass; a later one wakes the loop again
                while (_wake.Wait(0)) { }
                Flush();
            }
        }
        catch (OperationCanceledException) { }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        _rt.Store.Changed -= Signal;
        try { if (!_loc.IsMoving) Flush(); } catch (Exception ex) { _log.LogWarning(ex, "Final snapshot failed"); }
    }
}
