using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using VideoCreator.Models;

namespace VideoCreator.Storage;

public sealed record SnapshotDoc(string Kind, string Id, string? Parent, string Updated, JsonNode Json);

/// <summary>Everything the app knows about one project, written into its own folder so that copying the folder to another device is enough to continue there.</summary>
public sealed record ProjectSnapshotFile(int Format, string ProjectId, string ProjectName, string SavedAt, List<SnapshotDoc> Docs);

public sealed record RestoredProject(string Id, string Name, string Folder);
public sealed record RestoreFailure(string Folder, string Reason);
public sealed record MissingSource(string Project, string Path);
public sealed record RestoreResult(int Scanned, List<RestoredProject> Restored, int AlreadyPresent, List<RestoreFailure> Failed, List<MissingSource> MissingSources);
public sealed record ProjectFolderInfo(string Id, string Name, string Folder, string SavedAt, int Documents, int Assets, bool AlreadyPresent, string? LocalName);
public sealed record ProjectFolderScan(int Scanned, List<ProjectFolderInfo> Projects, int AlreadyPresent, List<RestoreFailure> Failed);
public sealed record ProjectImportResult(string Id, string Name, string Mode, int DocumentsChanged, List<MissingSource> MissingSources,
    [property: System.Text.Json.Serialization.JsonIgnore] string SnapshotText);

/// <summary>
/// A project's documents (project, assets, rights, finished jobs, candidates, edit plans, renders, QA repair history, its own BGM) as one JSON file
/// at <c>&lt;project folder&gt;\.videocreator\state.json</c>, plus the small analysis results (transcripts, signals, faces) from the data folder.
/// Paths inside the project folder are stored as <c>{project}/relative</c>, so the folder can be copied anywhere. Jobs still in progress are not saved.
/// </summary>
public static class ProjectSnapshot
{
    public const string Folder = ".videocreator", FileName = "state.json", Token = "{project}";
    public const int Format = 1;
    const long MaxCacheFileBytes = 64L * 1024 * 1024;
    static readonly HashSet<string> RestorableKinds = [Kinds.Project, Kinds.Asset, Kinds.Rights, Kinds.Job, Kinds.Bgm, Kinds.EditPlan, Kinds.Candidate, Kinds.Render, Kinds.QaRepair];

    public static string StatePath(string projectDir) => Path.Combine(projectDir, Folder, FileName);

    /// <summary>The snapshot of one project, or null when the project is unknown or unreadable.</summary>
    public static ProjectSnapshotFile? Build(IReadOnlyList<DocRow> rows, string projectId)
    {
        var projectRow = rows.FirstOrDefault(r => r.Kind == Kinds.Project && r.Id == projectId);
        if (projectRow == null) return null;
        Project project;
        try { project = Json.Deserialize<Project>(projectRow.Json); } catch (JsonException) { return null; }
        if (string.IsNullOrWhiteSpace(project.Directory)) return null;
        var dir = StorePaths.Normalize(project.Directory);

        var running = new HashSet<string>();
        var finishedJobs = new List<DocRow>();
        foreach (var r in rows.Where(r => r.Kind == Kinds.Job && r.Parent == projectId))
        {
            try
            {
                if (Json.Deserialize<Job>(r.Json).Status is JobStatus.Ready or JobStatus.Done or JobStatus.Failed or JobStatus.Cancelled) finishedJobs.Add(r);
                else running.Add(r.Id);
            }
            catch (JsonException) { running.Add(r.Id); }
        }
        var jobIds = finishedJobs.Select(r => r.Id).ToHashSet();
        var plans = rows.Where(r => r.Kind == Kinds.EditPlan && r.Parent == projectId && (running.Count == 0 || !PlanOfRunningJob(r, running))).ToList();
        var planIds = plans.Select(r => r.Id).ToHashSet();

        var chosen = new List<DocRow> { projectRow };
        chosen.AddRange(rows.Where(r => r.Parent == projectId && r.Kind is Kinds.Asset or Kinds.Rights or Kinds.Bgm));
        chosen.AddRange(finishedJobs);
        chosen.AddRange(plans);
        chosen.AddRange(rows.Where(r => r.Kind == Kinds.Candidate && r.Parent is { } p && jobIds.Contains(p)));
        chosen.AddRange(rows.Where(r => r.Kind is Kinds.Render or Kinds.QaRepair && r.Parent is { } p && planIds.Contains(p)));

        var docs = new List<SnapshotDoc>();
        foreach (var r in chosen.OrderBy(r => r.Kind, StringComparer.Ordinal).ThenBy(r => r.Id, StringComparer.Ordinal))
        {
            var node = JsonNode.Parse(r.Json);
            if (node == null) continue;
            MapStrings(node, s => StorePaths.Reroot(s, dir, Token) is { } t ? Token + t[Token.Length..].Replace('\\', '/') : null);
            docs.Add(new(r.Kind, r.Id, r.Parent, r.Updated, node));
        }
        var savedAt = docs.Select(d => d.Updated).Max(StringComparer.Ordinal) ?? "";
        return new(Format, projectId, project.Name, savedAt, docs);
    }

    static bool PlanOfRunningJob(DocRow r, HashSet<string> running)
    {
        try { return Json.Deserialize<EditPlan>(r.Json).Provenance?.JobId is { } j && running.Contains(j); }
        catch (JsonException) { return true; }
    }

    static bool Finished(string? jobJson)
    {
        try { return jobJson != null && Json.Deserialize<Job>(jobJson).Status is JobStatus.Ready or JobStatus.Done or JobStatus.Failed or JobStatus.Cancelled; }
        catch (JsonException) { return false; }
    }

    /// <summary>
    /// For each project, a key that changes whenever a document its snapshot (<see cref="Build"/>) may contain changes, read from the stamps only
    /// (no JSON). Running jobs and their candidates are left out, as in the snapshot, so a job's progress reports do not count as a change.
    /// </summary>
    public static Dictionary<string, string> ChangeKeys(IReadOnlyList<DocStamp> stamps, long generation)
    {
        var byParent = stamps.Where(s => s.Parent != null).ToLookup(s => s.Parent!, StringComparer.Ordinal);
        static IEnumerable<DocStamp> Sorted(IEnumerable<DocStamp> xs) => xs.OrderBy(s => s.Kind, StringComparer.Ordinal).ThenBy(s => s.Id, StringComparer.Ordinal);
        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var project in stamps.Where(s => s.Kind == Kinds.Project))
        {
            var key = new StringBuilder().Append(generation).Append('\n');
            void Add(DocStamp s) => key.Append(s.Kind).Append('|').Append(s.Id).Append('|').Append(s.Updated).Append('\n');
            Add(project);
            foreach (var s in Sorted(byParent[project.Id].Where(s => s.Kind is Kinds.Asset or Kinds.Rights or Kinds.Bgm or Kinds.Job or Kinds.EditPlan)))
            {
                if (s.Kind == Kinds.Job && !Finished(s.Json)) continue;
                Add(s);
                var children = s.Kind == Kinds.Job ? byParent[s.Id].Where(c => c.Kind == Kinds.Candidate)
                    : s.Kind == Kinds.EditPlan ? byParent[s.Id].Where(c => c.Kind is Kinds.Render or Kinds.QaRepair) : [];
                foreach (var c in Sorted(children)) Add(c);
            }
            keys[project.Id] = key.ToString();
        }
        return keys;
    }

    public static string ToText(ProjectSnapshotFile f) => Json.Serialize(f, true);

    /// <summary>Writes the file whole or not at all (a half-written snapshot would be worse than the previous one).</summary>
    public static void Write(string projectDir, string text)
    {
        var path = StatePath(projectDir);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, text, new UTF8Encoding(false));
        File.Move(tmp, path, true);
    }

    /// <summary>Forgets a project's snapshot (the project was deleted but its folder was kept).</summary>
    public static void Remove(string projectDir)
    {
        try { var d = Path.Combine(projectDir, Folder); if (Directory.Exists(d)) Directory.Delete(d, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Keeps a copy of the small analysis files (transcripts cost money to make again) beside the snapshot. Returns the number of files copied.</summary>
    public static int MirrorCache(string projectDir, string dataDir, IEnumerable<string> shas)
    {
        var copied = 0;
        foreach (var key in shas.Where(s => s.Length >= 16).Select(s => s[..16]).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var src = Path.Combine(dataDir, "cache", key);
            if (!Directory.Exists(src)) continue;
            var dst = Path.Combine(projectDir, Folder, "cache", key);
            foreach (var f in Directory.EnumerateFiles(src, "*.json"))
            {
                var info = new FileInfo(f);
                if (info.Length > MaxCacheFileBytes) continue;
                var target = Path.Combine(dst, info.Name);
                if (File.Exists(target) && new FileInfo(target).Length == info.Length && File.GetLastWriteTimeUtc(target) >= info.LastWriteTimeUtc) continue;
                Directory.CreateDirectory(dst);
                File.Copy(f, target, true);
                copied++;
            }
        }
        return copied;
    }

    /// <summary>Lists valid project snapshots found directly inside the configured projects roots.</summary>
    public static ProjectFolderScan Scan(Store store, IEnumerable<string> roots)
    {
        var known = store.List<Project>(Kinds.Project).ToDictionary(p => p.Id, StringComparer.Ordinal);
        var projects = new List<ProjectFolderInfo>();
        var failed = new List<RestoreFailure>();
        var scanned = 0;
        foreach (var root in roots.Where(r => !string.IsNullOrWhiteSpace(r)).Select(StorePaths.Normalize).Distinct(StringComparer.OrdinalIgnoreCase).Where(Directory.Exists))
        {
            IEnumerable<string> children;
            try { children = Directory.EnumerateDirectories(root).ToList(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failed.Add(new(root, "フォルダーを読めません")); continue; }
            foreach (var dir in children.Where(d => File.Exists(StatePath(d))).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
            {
                scanned++;
                try
                {
                    var file = Json.Deserialize<ProjectSnapshotFile>(File.ReadAllText(StatePath(dir)));
                    if (file == null || file.Format != Format) { failed.Add(new(dir, "このアプリより新しい形式のため読み込めません")); continue; }
                    var problem = Validate(file, []);
                    if (problem != null) { failed.Add(new(dir, problem)); continue; }
                    var projectDoc = file.Docs.Single(d => d.Kind == Kinds.Project && d.Id == file.ProjectId);
                    var project = Json.Deserialize<Project>(projectDoc.Json.ToJsonString(Json.Options));
                    if (string.IsNullOrWhiteSpace(project.Name)) { failed.Add(new(dir, "プロジェクト名が正しくありません")); continue; }
                    known.TryGetValue(file.ProjectId, out var local);
                    projects.Add(new(file.ProjectId, project.Name, StorePaths.Normalize(dir), file.SavedAt,
                        file.Docs.Count, file.Docs.Count(d => d.Kind == Kinds.Asset), local != null, local?.Name));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException)
                {
                    failed.Add(new(dir, "読み込めませんでした"));
                }
            }
        }
        return new(scanned, projects, projects.Count(p => p.AlreadyPresent), failed);
    }

    /// <summary>
    /// Imports one selected snapshot. Merge adds records missing on this device and keeps this device's value for matching record IDs;
    /// overwrite atomically replaces this project's recoverable records but leaves its files and unrelated projects untouched.
    /// </summary>
    public static ProjectImportResult Import(Store store, string folder, IEnumerable<string> roots, string dataDir, string mode)
    {
        mode = mode.Trim().ToLowerInvariant();
        if (mode is not ("add" or "merge" or "overwrite")) throw new ArgumentException("読み込み方法を選んでください");
        if (!Path.IsPathFullyQualified(folder)) throw new ArgumentException("作業フォルダーを選び直してください");
        folder = StorePaths.Normalize(folder);
        var parent = Path.GetDirectoryName(folder);
        if (parent == null || !roots.Where(r => !string.IsNullOrWhiteSpace(r)).Select(StorePaths.Normalize)
                .Any(r => r.Equals(parent, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("選んだプロジェクトは現在の保存先フォルダーにありません");
        var statePath = StatePath(folder);
        if (!File.Exists(statePath)) throw new ArgumentException("プロジェクトの保存情報が見つかりません。保存先を確認してください");
        var snapshotText = File.ReadAllText(statePath);
        var file = Json.Deserialize<ProjectSnapshotFile>(snapshotText);
        if (file == null || file.Format != Format) throw new InvalidOperationException("このアプリより新しい形式のため読み込めません");

        var imported = file.Docs.Select(d => ToRow(d, folder)).ToList();
        imported = FixWorkflow(imported, file.ProjectId);
        var changed = store.Atomic(() =>
        {
            var rows = store.Rows();
            var current = ProjectRows(rows, file.ProjectId);
            var projectIsPresent = current.Any(r => r.Kind == Kinds.Project && r.Id == file.ProjectId);
            if (mode == "add" && projectIsPresent) throw new ArgumentException("このプロジェクトはすでにあります。マージまたは上書きを選んでください");
            var owned = current.Select(r => (r.Kind, r.Id)).ToHashSet();
            var problem = Validate(file, rows.Select(r => (r.Kind, r.Id)).ToHashSet(), owned);
            if (problem != null) throw new InvalidOperationException(problem);
            return mode == "overwrite" && projectIsPresent
                ? store.ReplaceDocuments(owned, imported)
                : store.Import(imported);
        });

        RestoreCache(folder, dataDir);
        var name = store.Get<Project>(Kinds.Project, file.ProjectId)!.Name;
        var missing = store.List<SourceAsset>(Kinds.Asset, file.ProjectId)
            .Where(a => !File.Exists(a.OriginalPath))
            .Select(a => new MissingSource(name, a.OriginalPath)).ToList();
        return new(file.ProjectId, name, mode, changed, missing, snapshotText);
    }

    /// <summary>
    /// Brings back every project found in the given folders whose id the store does not know yet. A project the store already has is left as it is
    /// (this device's data wins); an unreadable or inconsistent snapshot is reported and skipped.
    /// </summary>
    public static RestoreResult Restore(Store store, IEnumerable<string> roots, string dataDir)
    {
        var rows = store.Rows();
        var known = rows.Select(r => (r.Kind, r.Id)).ToHashSet();
        int scanned = 0, present = 0;
        var restored = new List<RestoredProject>(); var failed = new List<RestoreFailure>(); var missing = new List<MissingSource>();
        foreach (var root in roots.Where(r => !string.IsNullOrWhiteSpace(r)).Select(StorePaths.Normalize).Distinct(StringComparer.OrdinalIgnoreCase).Where(Directory.Exists))
        {
            IEnumerable<string> children;
            try { children = Directory.EnumerateDirectories(root).ToList(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failed.Add(new(root, "フォルダーを読めません")); continue; }
            foreach (var dir in children.Where(d => File.Exists(StatePath(d))).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
            {
                scanned++;
                try
                {
                    var file = Json.Deserialize<ProjectSnapshotFile>(File.ReadAllText(StatePath(dir)));
                    if (file == null || file.Format != Format) { failed.Add(new(dir, "このアプリより新しい形式のため読み込めません")); continue; }
                    if (known.Contains((Kinds.Project, file.ProjectId))) { present++; continue; }
                    var problem = Validate(file, known);
                    if (problem != null) { failed.Add(new(dir, problem)); continue; }
                    var folder = StorePaths.Normalize(dir);
                    var imported = file.Docs.Select(d => ToRow(d, folder)).ToList();
                    imported = FixWorkflow(imported, file.ProjectId);
                    store.Import(imported);
                    foreach (var r in imported) known.Add((r.Kind, r.Id));
                    RestoreCache(dir, dataDir);
                    var name = file.ProjectName;
                    restored.Add(new(file.ProjectId, name, folder));
                    foreach (var r in imported.Where(r => r.Kind == Kinds.Asset))
                        if (Json.Deserialize<SourceAsset>(r.Json) is { } a && !File.Exists(a.OriginalPath)) missing.Add(new(name, a.OriginalPath));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException)
                {
                    failed.Add(new(dir, "読み込めませんでした"));
                }
            }
        }
        return new(scanned, restored, present, failed, missing);
    }

    static string? Validate(ProjectSnapshotFile f, HashSet<(string, string)> known, HashSet<(string, string)>? sameProject = null)
    {
        if (string.IsNullOrWhiteSpace(f.ProjectId) || f.ProjectId.Any(c => !char.IsLetterOrDigit(c) && c != '_' && c != '-')) return "プロジェクト ID が正しくありません";
        if (f.Docs == null) return "プロジェクトの情報が見つかりません";
        if (f.Docs.Count(d => d.Kind == Kinds.Project && d.Id == f.ProjectId) != 1) return "プロジェクトの情報が見つかりません";
        var jobIds = f.Docs.Where(d => d.Kind == Kinds.Job && d.Parent == f.ProjectId).Select(d => d.Id).ToHashSet(StringComparer.Ordinal);
        var planIds = f.Docs.Where(d => d.Kind == Kinds.EditPlan && d.Parent == f.ProjectId).Select(d => d.Id).ToHashSet(StringComparer.Ordinal);
        var seen = new HashSet<(string Kind, string Id)>();
        foreach (var d in f.Docs)
        {
            if (!RestorableKinds.Contains(d.Kind) || string.IsNullOrWhiteSpace(d.Id) || d.Json is not JsonObject) return "読み込めない種類のデータが含まれています";
            if (!seen.Add((d.Kind, d.Id))) return "プロジェクト内に重複したデータがあります";
            var belongsToProject = d.Kind switch
            {
                Kinds.Project => d.Id == f.ProjectId && d.Parent == null,
                Kinds.Asset or Kinds.Rights or Kinds.Job or Kinds.Bgm or Kinds.EditPlan => d.Parent == f.ProjectId,
                Kinds.Candidate => d.Parent != null && jobIds.Contains(d.Parent),
                Kinds.Render or Kinds.QaRepair => d.Parent != null && planIds.Contains(d.Parent),
                _ => false,
            };
            if (!belongsToProject) return "別のプロジェクトの情報が含まれています";
            if (known.Contains((d.Kind, d.Id)) && !(sameProject?.Contains((d.Kind, d.Id)) ?? false)) return "別のプロジェクトのデータと ID が重複しています";
        }
        return null;
    }

    static List<DocRow> ProjectRows(IEnumerable<DocRow> rows, string projectId)
    {
        var docs = rows.ToList();
        var jobs = docs.Where(r => r.Kind == Kinds.Job && r.Parent == projectId).Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        var plans = docs.Where(r => r.Kind == Kinds.EditPlan && r.Parent == projectId).Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        return docs.Where(r =>
            r.Kind == Kinds.Project && r.Id == projectId ||
            r.Parent == projectId && r.Kind is Kinds.Asset or Kinds.Rights or Kinds.Job or Kinds.Bgm or Kinds.EditPlan ||
            r.Kind == Kinds.Candidate && r.Parent != null && jobs.Contains(r.Parent) ||
            r.Kind is Kinds.Render or Kinds.QaRepair && r.Parent != null && plans.Contains(r.Parent)).ToList();
    }

    static DocRow ToRow(SnapshotDoc d, string folder)
    {
        MapStrings(d.Json, s => FromToken(s, folder));
        return new(d.Kind, d.Id, d.Parent, d.Json.ToJsonString(Json.Options), string.IsNullOrWhiteSpace(d.Updated) ? DateTimeOffset.UtcNow.ToString("O") : d.Updated);
    }

    static string? FromToken(string s, string folder) =>
        s == Token ? folder : s.StartsWith(Token + "/", StringComparison.Ordinal) ? Path.Combine(folder, s[(Token.Length + 1)..].Replace('/', Path.DirectorySeparatorChar)) : null;

    /// <summary>Jobs in progress were not saved; a saved "current step" that points at one of them would lead nowhere.</summary>
    static List<DocRow> FixWorkflow(List<DocRow> rows, string projectId)
    {
        var ids = rows.Select(r => (r.Kind, r.Id)).ToHashSet();
        var i = rows.FindIndex(r => r.Kind == Kinds.Project && r.Id == projectId);
        var p = Json.Deserialize<Project>(rows[i].Json);
        if (p.WorkflowState is not { } ws) return rows;
        bool dangling = ws.JobId != null && !ids.Contains((Kinds.Job, ws.JobId)) || ws.EditPlanId != null && !ids.Contains((Kinds.EditPlan, ws.EditPlanId))
            || ws.RenderId != null && !ids.Contains((Kinds.Render, ws.RenderId));
        if (!dangling) return rows;
        rows[i] = rows[i] with { Json = Json.Serialize(p with { WorkflowState = new ProjectWorkflowState { Step = "settings" } }) };
        return rows;
    }

    static void RestoreCache(string projectDir, string dataDir)
    {
        var src = Path.Combine(projectDir, Folder, "cache");
        if (!Directory.Exists(src)) return;
        foreach (var d in Directory.EnumerateDirectories(src))
        {
            var key = Path.GetFileName(d);
            var dst = Path.Combine(dataDir, "cache", key);
            foreach (var f in Directory.EnumerateFiles(d, "*.json"))
            {
                var target = Path.Combine(dst, Path.GetFileName(f));
                if (File.Exists(target)) continue;
                Directory.CreateDirectory(dst);
                File.Copy(f, target);
            }
        }
    }

    /// <summary>Replaces every string value for which <paramref name="map"/> returns a replacement.</summary>
    static void MapStrings(JsonNode node, Func<string, string?> map)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (var key in o.Select(p => p.Key).ToList())
                {
                    if (o[key] is JsonValue v && v.TryGetValue<string>(out var s)) { if (map(s) is { } r) o[key] = r; }
                    else if (o[key] is { } child) MapStrings(child, map);
                }
                break;
            case JsonArray a:
                for (int i = 0; i < a.Count; i++)
                {
                    if (a[i] is JsonValue v && v.TryGetValue<string>(out var s)) { if (map(s) is { } r) a[i] = r; }
                    else if (a[i] is { } child) MapStrings(child, map);
                }
                break;
        }
    }
}
