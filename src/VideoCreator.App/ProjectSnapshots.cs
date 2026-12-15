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

    /// <summary>
    /// Runs <paramref name="body"/> holding this service's gate and then the store lock — the one lock order used everywhere
    /// (<see cref="Flush"/> reads the store while holding the gate), so callers that also need the store never deadlock against a flush.
    /// </summary>
    public T Exclusive<T>(Func<T> body)
    {
        _gate.Wait();
        try { return _rt.Store.Atomic(body); }
        finally { _gate.Release(); }
    }

    /// <summary>Brings back projects saved in the projects folders (current and earlier) that this device does not know yet.</summary>
    public RestoreResult Restore() => Exclusive(() =>
    {
        var result = ProjectSnapshot.Restore(_rt.Store, _loc.KnownRoots, _rt.Options.ResolvedDataDir);
        if (result.Restored.Count > 0) _log.LogInformation("Restored {Count} project(s) from the projects folder", result.Restored.Count);
        foreach (var project in result.Restored)
        {
            var path = ProjectSnapshot.StatePath(project.Folder);
            if (File.Exists(path)) Accept(project.Id, File.ReadAllText(path));
        }
        foreach (var f in result.Failed) _log.LogWarning("Could not restore {Folder}: {Reason}", f.Folder, f.Reason);
        return result;
    });

    public ProjectFolderScan Scan()
    {
        _gate.Wait();
        try { return ProjectSnapshot.Scan(_rt.Store, _loc.KnownRoots); }
        finally { _gate.Release(); }
    }

    public ProjectImportResult Import(string folder, string mode) => Exclusive(() => ImportLocked(folder, mode));

    /// <summary>The import itself; the caller holds <see cref="Exclusive"/>.</summary>
    public ProjectImportResult ImportLocked(string folder, string mode)
    {
        var result = ProjectSnapshot.Import(_rt.Store, folder, _loc.KnownRoots, _rt.Options.ResolvedDataDir, mode);
        var project = _rt.Store.Get<Project>(Kinds.Project, result.Id);
        if (project != null && StorePaths.Normalize(project.Directory).Equals(StorePaths.Normalize(folder), StringComparison.OrdinalIgnoreCase))
        {
            var path = ProjectSnapshot.StatePath(folder);
            if (File.ReadAllText(path) == result.SnapshotText)
            {
                Accept(result.Id, result.SnapshotText);
                _awaitingImportChoice.Remove(result.Id);
                Signal();
            }
            else if (_awaitingImportChoice.Add(result.Id))
                _log.LogWarning("Project snapshot {Project} changed again during import; waiting for another import choice", result.Id);
        }
        return result;
    }

    // ---- snapshot texts this device wrote or accepted, kept across restarts so a crash between a store change and the
    // next snapshot write is not mistaken for an edit made on another device ----

    Dictionary<string, List<string>>? _accepted;
    string AcceptedPath => Path.Combine(_rt.Options.ResolvedDataDir, "snapshot-baselines.json");

    internal static string Hash(string text) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));

    Dictionary<string, List<string>> Accepted()
    {
        if (_accepted != null) return _accepted;
        try { _accepted = File.Exists(AcceptedPath) ? System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, List<string>>>(File.ReadAllText(AcceptedPath)) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            _log.LogWarning(ex, "Could not read the saved snapshot baselines");
        }
        return _accepted ??= new(StringComparer.Ordinal);
    }

    void SaveAccepted(string projectId, List<string> hashes)
    {
        Accepted()[projectId] = hashes;
        Directory.CreateDirectory(_rt.Options.ResolvedDataDir);
        var tmp = AcceptedPath + ".tmp";
        File.WriteAllText(tmp, System.Text.Json.JsonSerializer.Serialize(_accepted));
        File.Move(tmp, AcceptedPath, overwrite: true);
    }

    void Accept(string projectId, string text)
    {
        _written[projectId] = text;
        try { SaveAccepted(projectId, [Hash(text)]); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _log.LogWarning(ex, "Could not save the snapshot baseline of project {Project}", projectId); }
    }

    /// <summary>After a restart (no in-memory baseline): whether <paramref name="saved"/> is a snapshot this device wrote or accepted. Null when nothing was recorded (older versions).</summary>
    bool? IsOurs(string projectId, string saved) =>
        Accepted().TryGetValue(projectId, out var hashes) ? hashes.Contains(Hash(saved), StringComparer.OrdinalIgnoreCase) : null;

    /// <summary>Writes the snapshots that changed. Returns the number of projects written.</summary>
    public int Flush()
    {
        _gate.Wait();
        try
        {
            Interlocked.Increment(ref _flushes);
            var stamps = _rt.Store.Stamps();
            var keys = ProjectSnapshot.ChangeKeys(stamps, _rt.Store.Generation);
            var byParent = stamps.Where(s => s.Parent != null).ToLookup(s => s.Parent!, StringComparer.Ordinal);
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
                // only this project's documents (itself, its children and theirs), not every project's multi-MB edit plans
                var tree = byParent[projectId].ToList();
                var rows = _rt.Store.Rows(tree.SelectMany(s => byParent[s.Id]).Concat(tree).Select(s => (s.Kind, s.Id)).Prepend((Kinds.Project, projectId)));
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
                        var ours = hasBaseline ? saved == baseline : IsOurs(project.Id, saved) ?? saved == text;
                        if (!ours)
                        {
                            if (_awaitingImportChoice.Add(project.Id))
                                _log.LogWarning("Project snapshot {Project} changed outside this device; waiting for an import choice", project.Id);
                            continue;
                        }
                        if (!hasBaseline) Accept(project.Id, saved);
                    }
                    var shas = rows.Where(r => r.Kind == Kinds.Asset && r.Parent == project.Id).Select(r => Json.Deserialize<SourceAsset>(r.Json).Sha256).ToList();
                    ProjectSnapshot.MirrorCache(dir, _rt.Options.ResolvedDataDir, shas);
                    if (!(_written.TryGetValue(project.Id, out var last) && last == text && File.Exists(statePath)))
                    {
                        // record the new text before writing it (a crash mid-write leaves either text, both ours), then only the new one
                        var hash = Hash(text);
                        SaveAccepted(project.Id, _written.TryGetValue(project.Id, out var old) && File.Exists(statePath) ? [Hash(old), hash] : [hash]);
                        ProjectSnapshot.Write(dir, text);
                        Accept(project.Id, text);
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

    int _stopped;

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        _rt.Store.Changed -= Signal;
        // a host may stop its services twice (an explicit StopAsync, then Run's own shutdown); the final save belongs to the first,
        // by the second the store can already be closed and its folder gone
        if (Interlocked.Exchange(ref _stopped, 1) != 0) return;
        try { if (!_loc.IsMoving) Flush(); } catch (Exception ex) { _log.LogWarning(ex, "Final snapshot failed"); }
    }
}
