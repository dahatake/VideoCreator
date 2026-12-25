using VideoCreator.Models;
using VideoCreator.Storage;

namespace VideoCreator.App;

public sealed record JobDeletionResult(string JobId, int Documents, int Renders, int Files);

/// <summary>
/// Deletes one generation (パターン) of a project: the job, its candidates, their edit plans and every render of those plans,
/// with the render files (Artifact and legacy exports folders to the Recycle Bin, previews, rejected copies) and per-render QA dirs.
/// The project's assets, rights, BGM, other jobs and the shared analysis caches are never touched.
/// Files go first: a folder that cannot be removed leaves the DB unchanged.
/// </summary>
public static class JobDeletion
{
    internal static string? PlanJobId(Store store, string planId) =>
        store.Derived(Kinds.EditPlan, planId, "job", json => Json.Deserialize<EditPlan>(json).Provenance.JobId ?? "") is { Length: > 0 } id ? id : null;

    /// <summary>Edit plans that belong to the job: referenced by a candidate or stamped with the job id.</summary>
    public static List<string> PlanIds(Store store, Job job)
    {
        var ids = store.List<Candidate>(Kinds.Candidate, job.Id).Select(c => c.EditPlanId).OfType<string>().ToHashSet();
        // the job a plan was made by never changes, so each (multi-MB) plan is parsed for it once per version, not on every listing
        foreach (var id in store.Ids(Kinds.EditPlan, job.ProjectId))
            if (PlanJobId(store, id) == job.Id) ids.Add(id);
        return [.. ids];
    }

    public static JobDeletionResult Delete(Store store, Project project, Job job, string dataDir, RemoveFolder removeFolder, out List<string> renderIds)
    {
        var planIds = PlanIds(store, job);
        var renders = planIds.SelectMany(e => store.List<Render>(Kinds.Render, e)).ToList();
        renderIds = renders.Select(r => r.Id).ToList();

        var files = 0;
        try
        {
            foreach (var r in renders)
            {
                files += RemoveFolderInside(project.Directory, Path.Combine(project.Directory, "Artifact", r.Id), removeFolder);
                files += RemoveFolderInside(project.Directory, Path.Combine(project.Directory, "exports", r.Id), removeFolder);
                files += RemoveFolderInside(project.Directory, Path.Combine(project.Directory, "rejected", r.Id), removeFolder);
            }
            files += DeleteRecordedFiles(renders, project);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FolderInUseException)
        {
            throw new FolderInUseException($"このパターンのファイルを削除できませんでした。動画を開いているアプリ（プレーヤーやエクスプローラー）を閉じてから、もう一度お試しください（{ex.Message}）");
        }

        var docs = new List<(string, string)>();
        docs.AddRange(store.Ids(Kinds.Candidate, job.Id).Select(id => (Kinds.Candidate, id)));
        docs.AddRange(renderIds.Select(id => (Kinds.Render, id)));
        docs.AddRange(planIds.SelectMany(e => store.Ids(Kinds.QaRepair, e)).Select(id => (Kinds.QaRepair, id)));
        docs.AddRange(planIds.Select(id => (Kinds.EditPlan, id)));
        docs.Add((Kinds.Job, job.Id));
        var n = store.Delete(docs);

        foreach (var r in renderIds) ProjectDeletion.TryDeleteInside(Path.Combine(dataDir, "qa"), r);
        return new JobDeletionResult(job.Id, n, renderIds.Count, files);
    }

    /// <summary>Deletes the files a render recorded (in the project's Artifacts folder, or a pattern folder under the projects folder from earlier versions),
    /// then the pattern folders (and the Artifacts folder) left empty.</summary>
    internal static int DeleteRecordedFiles(IEnumerable<Render> renders, Project project)
    {
        var root = Path.GetFullPath(VideoCreator.Pipeline.PipelineRunner.ProjectsRootOf(project)).TrimEnd(Path.DirectorySeparatorChar);
        var artifacts = Path.GetFullPath(VideoCreator.Pipeline.PipelineRunner.ArtifactsDirectory(project)).TrimEnd(Path.DirectorySeparatorChar);
        var files = 0;
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in renders.SelectMany(r => new[] { r.Path }.Concat(r.Outputs.Values)).Where(f => IsInside(root, f)))
        {
            if (File.Exists(f)) { File.Delete(f); files++; }
            if (Path.GetDirectoryName(Path.GetFullPath(f)) is { } d && !string.Equals(d, root, StringComparison.OrdinalIgnoreCase)) folders.Add(d);
        }
        foreach (var d in folders)
        {
            var parent = Path.GetDirectoryName(d);
            if (!string.Equals(parent, root, StringComparison.OrdinalIgnoreCase) && !string.Equals(parent, artifacts, StringComparison.OrdinalIgnoreCase)) continue;
            if (Directory.Exists(d) && !Directory.EnumerateFileSystemEntries(d).Any() && !IsProjectFolder(d, project))
                try { Directory.Delete(d); } catch (IOException) { }
        }
        if (Directory.Exists(artifacts) && !Directory.EnumerateFileSystemEntries(artifacts).Any())
            try { Directory.Delete(artifacts); } catch (IOException) { }
        return files;
    }

    static bool IsProjectFolder(string dir, Project project) =>
        string.Equals(Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar), Path.GetFullPath(project.Directory).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);

    static bool IsInside(string root, string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return false;
        var r = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return Path.GetFullPath(path).StartsWith(r, StringComparison.OrdinalIgnoreCase);
    }

    static int RemoveFolderInside(string root, string dir, RemoveFolder remove)
    {
        if (!IsInside(root, dir) || !Directory.Exists(dir)) return 0;
        var count = Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Length;
        remove(dir);
        if (Directory.Exists(dir)) throw new FolderInUseException("フォルダを削除できませんでした");
        return count;
    }
}
