using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using VideoCreator.App;
using VideoCreator.Models;
using VideoCreator.Storage;

namespace VideoCreator.Tests;

/// <summary>A project folder carries its own state: copy it to another device and the projects come back as they were.</summary>
public sealed class ProjectSnapshotTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "vc-snap-" + Guid.NewGuid().ToString("N")[..8]);
    string RootA => Path.Combine(_root, "deviceA", "プロジェクト");
    string RootB => Path.Combine(_root, "deviceB", "Videos");
    Store _a = null!, _b = null!;
    string _outside = "";

    public void Dispose()
    {
        _a?.Dispose(); _b?.Dispose();
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    static readonly string Sha = new('a', 64);

    (Project Project, string Dir) Seed(Store store, string root, string workflowJob = "job_done")
    {
        var dir = Path.Combine(root, "動画_abc123");
        Directory.CreateDirectory(Path.Combine(dir, "assets")); Directory.CreateDirectory(Path.Combine(dir, "exports"));
        var upload = Path.Combine(dir, "assets", "clip.mp4"); File.WriteAllBytes(upload, [1, 2, 3]);
        var final = Path.Combine(dir, "exports", "out.mp4"); File.WriteAllBytes(final, [4, 5]);
        _outside = Path.Combine(_root, "elsewhere", "registered.mp4");
        var media = new MediaInfo { Duration = 10, Width = 640, Height = 360 };
        var p = new Project { Id = "p_abc123def0", Name = "動画", Directory = dir, WorkflowState = new ProjectWorkflowState { Step = "exports", JobId = workflowJob } };
        store.Put(Kinds.Project, p.Id, null, p);
        store.Put(Kinds.Asset, "a_up", p.Id, new SourceAsset { Id = "a_up", ProjectId = p.Id, Path = upload, Sha256 = Sha, Media = media });
        store.Put(Kinds.Asset, "a_out", p.Id, new SourceAsset { Id = "a_out", ProjectId = p.Id, Path = _outside, Sha256 = new string('b', 64), Media = media });
        store.Put(Kinds.Rights, "rt1", p.Id, new { id = "rt1", asset_id = "a_up" });
        store.Put(Kinds.Job, "job_done", p.Id, new Job { Id = "job_done", ProjectId = p.Id, PresetIds = ["P4"], Status = JobStatus.Done });
        store.Put(Kinds.Job, "job_run", p.Id, new Job { Id = "job_run", ProjectId = p.Id, PresetIds = ["P4"], Status = JobStatus.Analyzing });
        store.Put(Kinds.Candidate, "c_done", "job_done", new { id = "c_done" });
        store.Put(Kinds.Candidate, "c_run", "job_run", new { id = "c_run" });
        EditPlan Plan(string id, string job) => new()
        {
            EditplanId = id, ProjectId = p.Id, Preset = Fixtures.Presets["P4"].Ref, Timeline = [], Audio = new AudioSpec { Master = "a_up" },
            Provenance = new Provenance { JobId = job },
        };
        store.Put(Kinds.EditPlan, "ep_done", p.Id, Plan("ep_done", "job_done"));
        store.Put(Kinds.EditPlan, "ep_run", p.Id, Plan("ep_run", "job_run"));
        store.Put(Kinds.Render, "r_final", "ep_done", new Render { Id = "r_final", EditplanId = "ep_done", Kind = "final", Path = final, Outputs = new() { ["mp4"] = final } });
        store.Put(Kinds.QaRepair, "qr1", "ep_done", new { id = "qr1" });
        store.Put(Kinds.Bgm, "bgm_user", p.Id, new BgmTrack { Id = "bgm_user", Name = "song", Path = Path.Combine(dir, "bgm", "song.mp3"), Source = "user", ProjectId = p.Id });
        store.Put(Kinds.Bgm, "bgm_shared", "app", new BgmTrack { Id = "bgm_shared", Name = "shared", Path = Path.Combine(_root, "shared.mp3"), Source = "shared" });
        return (p, dir);
    }

    static void CopyDir(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var d in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories)) Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, d)));
        foreach (var f in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories)) File.Copy(f, Path.Combine(to, Path.GetRelativePath(from, f)));
    }

    /// <summary>Device A saves the project; its folder is the only thing that reaches device B.</summary>
    string SaveAndCopy(out string dirA)
    {
        _a = new Store(Path.Combine(_root, "deviceA", "data", "db.sqlite"));
        var (_, dir) = Seed(_a, RootA);
        dirA = dir;
        var cache = Path.Combine(_root, "deviceA", "data", "cache", Sha[..16]); Directory.CreateDirectory(cache);
        File.WriteAllText(Path.Combine(cache, "transcript_x.json"), "{\"words\":[]}");
        File.WriteAllBytes(Path.Combine(cache, "proxy.mp4"), new byte[100]);
        var rows = _a.Rows();
        var snap = ProjectSnapshot.Build(rows, "p_abc123def0")!;
        ProjectSnapshot.Write(dir, ProjectSnapshot.ToText(snap));
        Assert.Equal(1, ProjectSnapshot.MirrorCache(dir, Path.Combine(_root, "deviceA", "data"), [Sha]));
        var copy = Path.Combine(RootB, Path.GetFileName(dir));
        CopyDir(dir, copy);
        _b = new Store(Path.Combine(_root, "deviceB", "data", "db.sqlite"));
        return copy;
    }

    [Fact]
    public void A_value_derived_from_a_document_is_computed_once_per_version_of_it()
    {
        _a = new Store(Path.Combine(_root, "derived", "db.sqlite"));
        int computed = 0;
        string? Name() => _a.Derived(Kinds.Project, "p1", "name", json => { computed++; return Json.Deserialize<Project>(json).Name; });
        Assert.Null(Name());
        _a.Put(Kinds.Project, "p1", null, new Project { Id = "p1", Name = "一", Directory = _root });
        Assert.Equal(("一", "一", 1), (Name(), Name(), computed));
        _a.Put(Kinds.Project, "p1", null, new Project { Id = "p1", Name = "二", Directory = _root });
        Assert.Equal(("二", 2), (Name(), computed));
        // rewritten without a new update time (path maintenance): still a new version
        _a.ReplaceJson([(Kinds.Project, "p1", _a.GetJson(Kinds.Project, "p1")!.Replace("二", "三", StringComparison.Ordinal))]);
        Assert.Equal(("三", 3), (Name(), computed));
        _a.Delete([(Kinds.Project, "p1")]);
        Assert.Null(Name());
    }

    [Fact]
    public void A_copied_project_folder_restores_the_project_on_another_device()
    {
        var copy = SaveAndCopy(out var dirA);
        var dataB = Path.Combine(_root, "deviceB", "data");

        var result = ProjectSnapshot.Restore(_b, [RootB], dataB);

        Assert.Single(result.Restored);
        Assert.Empty(result.Failed);
        var p = _b.Get<Project>(Kinds.Project, "p_abc123def0")!;
        Assert.Equal(copy, p.Directory);
        var assets = _b.List<SourceAsset>(Kinds.Asset, p.Id).ToDictionary(a => a.Id);
        Assert.Equal(Path.Combine(copy, "assets", "clip.mp4"), assets["a_up"].Path);
        Assert.True(File.Exists(assets["a_up"].Path));
        Assert.Equal(_outside, assets["a_out"].Path);   // not inside the folder: stays as registered, and is reported
        var missing = Assert.Single(result.MissingSources);
        Assert.Equal(_outside, missing.Path);
        var render = _b.Get<Render>(Kinds.Render, "r_final")!;
        Assert.Equal(Path.Combine(copy, "exports", "out.mp4"), render.Path);
        Assert.Equal(Path.Combine(copy, "exports", "out.mp4"), render.Outputs["mp4"]);
        Assert.Equal(Path.Combine(copy, "bgm", "song.mp3"), _b.Get<BgmTrack>(Kinds.Bgm, "bgm_user")!.Path);
        Assert.NotNull(_b.Get<EditPlan>(Kinds.EditPlan, "ep_done"));
        Assert.NotNull(_b.Get<Job>(Kinds.Job, "job_done"));
        Assert.Single(_b.Ids(Kinds.Candidate, "job_done"));
        Assert.Single(_b.Ids(Kinds.QaRepair, "ep_done"));
        Assert.Single(_b.Ids(Kinds.Rights, p.Id));
        // not saved: the unfinished job, its candidate and edit plan, and the app-wide BGM
        Assert.Null(_b.Get<Job>(Kinds.Job, "job_run"));
        Assert.Empty(_b.Ids(Kinds.Candidate, "job_run"));
        Assert.Null(_b.Get<EditPlan>(Kinds.EditPlan, "ep_run"));
        Assert.Null(_b.Get<BgmTrack>(Kinds.Bgm, "bgm_shared"));
        // the transcript is not paid for again; the big proxy is rebuilt locally
        Assert.True(File.Exists(Path.Combine(dataB, "cache", Sha[..16], "transcript_x.json")));
        Assert.False(File.Exists(Path.Combine(dataB, "cache", Sha[..16], "proxy.mp4")));
        // update times survive, so "newest first" lists keep their order
        Assert.Equal(_a.Rows().First(r => r.Id == "r_final").Updated, _b.Rows().First(r => r.Id == "r_final").Updated);
        Assert.True(Directory.Exists(dirA));
    }

    [Fact]
    public void A_project_missing_from_this_device_can_be_added_from_the_snapshot_list()
    {
        var copy = SaveAndCopy(out _);
        var listed = Assert.Single(ProjectSnapshot.Scan(_b, [RootB]).Projects);
        Assert.False(listed.AlreadyPresent);

        var result = ProjectSnapshot.Import(_b, copy, [RootB], Path.Combine(_root, "deviceB", "data"), "add");

        Assert.Equal("p_abc123def0", result.Id);
        Assert.Equal("動画", result.Name);
        Assert.Equal(copy, _b.Get<Project>(Kinds.Project, result.Id)!.Directory);
        Assert.Equal(Path.Combine(copy, "assets", "clip.mp4"), _b.Get<SourceAsset>(Kinds.Asset, "a_up")!.Path);
    }

    [Fact]
    public void Scan_lists_a_project_and_merge_keeps_matching_local_records()
    {
        var copy = SaveAndCopy(out _);
        var localDir = Path.Combine(RootB, "local-copy");
        Directory.CreateDirectory(localDir);
        var localProject = new Project { Id = "p_abc123def0", Name = "この端末の名前", Directory = localDir };
        _b.Put(Kinds.Project, localProject.Id, null, localProject);
        var localAsset = new SourceAsset
        {
            Id = "a_up", ProjectId = localProject.Id, Path = "local-version.mp4", Sha256 = Sha,
            Media = new MediaInfo { Duration = 1, Width = 640, Height = 360 },
        };
        _b.Put(Kinds.Asset, localAsset.Id, localProject.Id, localAsset);

        var scan = ProjectSnapshot.Scan(_b, [RootB]);

        var listed = Assert.Single(scan.Projects);
        Assert.True(listed.AlreadyPresent);
        Assert.Equal("この端末の名前", listed.LocalName);
        Assert.Equal(copy, listed.Folder);

        var result = ProjectSnapshot.Import(_b, copy, [RootB], Path.Combine(_root, "deviceB", "data"), "merge");

        Assert.Equal("merge", result.Mode);
        Assert.Equal("この端末の名前", _b.Get<Project>(Kinds.Project, localProject.Id)!.Name);
        Assert.Equal("local-version.mp4", _b.Get<SourceAsset>(Kinds.Asset, "a_up")!.Path);
        Assert.Equal(_outside, _b.Get<SourceAsset>(Kinds.Asset, "a_out")!.Path);
        Assert.Equal(localDir, _b.Get<Project>(Kinds.Project, localProject.Id)!.Directory);
    }

    [Fact]
    public void Overwrite_replaces_only_the_selected_projects_records()
    {
        var copy = SaveAndCopy(out _);
        var localDir = Path.Combine(RootB, "local-copy");
        Directory.CreateDirectory(localDir);
        _b.Put(Kinds.Project, "p_abc123def0", null, new Project { Id = "p_abc123def0", Name = "local", Directory = localDir });
        _b.Put(Kinds.Asset, "a_local", "p_abc123def0", new SourceAsset
        {
            Id = "a_local", ProjectId = "p_abc123def0", Path = "local.mp4", Sha256 = new('c', 64),
            Media = new MediaInfo { Duration = 1, Width = 640, Height = 360 },
        });
        _b.Put(Kinds.Project, "p_other0000", null, new Project { Id = "p_other0000", Name = "unrelated", Directory = localDir });

        ProjectSnapshot.Import(_b, copy, [RootB], Path.Combine(_root, "deviceB", "data"), "overwrite");

        var replaced = _b.Get<Project>(Kinds.Project, "p_abc123def0")!;
        Assert.Equal("動画", replaced.Name);
        Assert.Equal(copy, replaced.Directory);
        Assert.Null(_b.Get<SourceAsset>(Kinds.Asset, "a_local"));
        Assert.NotNull(_b.Get<SourceAsset>(Kinds.Asset, "a_out"));
        Assert.Equal("unrelated", _b.Get<Project>(Kinds.Project, "p_other0000")!.Name);
    }

    [Fact]
    public void Restoring_twice_changes_nothing_and_never_overwrites_this_devices_project()
    {
        SaveAndCopy(out _);
        var dataB = Path.Combine(_root, "deviceB", "data");
        ProjectSnapshot.Restore(_b, [RootB], dataB);
        var p = _b.Get<Project>(Kinds.Project, "p_abc123def0")!;
        _b.Put(Kinds.Project, p.Id, null, p with { Name = "この端末で改名" });

        var again = ProjectSnapshot.Restore(_b, [RootB], dataB);

        Assert.Empty(again.Restored);
        Assert.Equal(1, again.AlreadyPresent);
        Assert.Equal("この端末で改名", _b.Get<Project>(Kinds.Project, p.Id)!.Name);
    }

    [Fact]
    public void A_current_step_pointing_at_an_unsaved_job_goes_back_to_settings()
    {
        _a = new Store(Path.Combine(_root, "deviceA", "data", "db.sqlite"));
        var (_, dir) = Seed(_a, RootA, workflowJob: "job_run");
        ProjectSnapshot.Write(dir, ProjectSnapshot.ToText(ProjectSnapshot.Build(_a.Rows(), "p_abc123def0")!));
        _b = new Store(Path.Combine(_root, "deviceB", "data", "db.sqlite"));

        ProjectSnapshot.Restore(_b, [RootA], Path.Combine(_root, "deviceB", "data"));

        // same id exists nowhere in B, so it is restored from A's folder; its step no longer names the unfinished job
        var step = _b.Get<Project>(Kinds.Project, "p_abc123def0")!.WorkflowState!;
        Assert.Equal("settings", step.Step);
        Assert.Null(step.JobId);
    }

    [Fact]
    public void A_snapshot_cannot_bring_in_settings_or_clash_with_another_projects_documents()
    {
        var copy = SaveAndCopy(out _);
        var file = ProjectSnapshot.StatePath(copy);
        var text = File.ReadAllText(file).Replace("\"kind\": \"rights\"", "\"kind\": \"setting\"");
        File.WriteAllText(file, text);
        var dataB = Path.Combine(_root, "deviceB", "data");

        var rejected = ProjectSnapshot.Restore(_b, [RootB], dataB);
        Assert.Empty(rejected.Restored);
        Assert.Single(rejected.Failed);
        Assert.Null(_b.Get<Project>(Kinds.Project, "p_abc123def0"));

        File.WriteAllText(file, File.ReadAllText(file).Replace("\"kind\": \"setting\"", "\"kind\": \"rights\""));
        _b.Put(Kinds.Asset, "a_up", "p_other", new { id = "a_up" });
        var clash = ProjectSnapshot.Restore(_b, [RootB], dataB);
        Assert.Empty(clash.Restored);
        Assert.Single(clash.Failed);
    }

    [Fact]
    public void A_snapshot_cannot_attach_records_to_another_project()
    {
        var copy = SaveAndCopy(out _);
        var statePath = ProjectSnapshot.StatePath(copy);
        var snapshot = Json.Deserialize<ProjectSnapshotFile>(File.ReadAllText(statePath))!;
        var tampered = snapshot with
        {
            Docs = snapshot.Docs.Select(d => d.Kind == Kinds.Asset ? d with { Parent = "p_other0000" } : d).ToList(),
        };
        File.WriteAllText(statePath, ProjectSnapshot.ToText(tampered));

        var scan = ProjectSnapshot.Scan(_b, [RootB]);

        Assert.Empty(scan.Projects);
        Assert.Single(scan.Failed);
        var error = Assert.Throws<InvalidOperationException>(() => ProjectSnapshot.Import(_b, copy, [RootB], Path.Combine(_root, "deviceB", "data"), "add"));
        Assert.Contains("別のプロジェクト", error.Message);
        Assert.Null(_b.Get<Project>(Kinds.Project, "p_abc123def0"));
    }

    [Fact]
    public void An_unreadable_snapshot_is_reported_and_does_not_stop_the_others()
    {
        var copy = SaveAndCopy(out _);
        var broken = Path.Combine(RootB, "broken_000001");
        Directory.CreateDirectory(Path.Combine(broken, ProjectSnapshot.Folder));
        File.WriteAllText(ProjectSnapshot.StatePath(broken), "{ not json");

        var result = ProjectSnapshot.Restore(_b, [RootB], Path.Combine(_root, "deviceB", "data"));

        Assert.Single(result.Restored);
        Assert.Equal(broken, Assert.Single(result.Failed).Folder);
        Assert.Equal(2, result.Scanned);
        Assert.True(Directory.Exists(copy));
    }
}

public sealed class ProjectSnapshotServiceTests : IAsyncLifetime
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "vc-snapsvc-" + Guid.NewGuid().ToString("N")[..8]);
    Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> _app = null!;
    HttpClient _http = null!;
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync()
    {
        _app = new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("VideoCreator:DataDir", Path.Combine(_root, "data"));
            b.UseSetting("VideoCreator:ProjectsDir", Path.Combine(_root, "projects"));
            b.UseSetting("VideoCreator:OpenBrowser", "false");
            b.UseSetting("VideoCreator:Port", "0");
            b.UseSetting("VideoCreator:Asr:Provider", "none");
            b.UseSetting("VideoCreator:Llm:Provider", "none");
        });
        _app.UseKestrel();
        _http = _app.CreateClient();
        _http.DefaultRequestHeaders.Add("X-VideoCreator", "1");
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        await _app.DisposeAsync();
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    [Fact]
    public async Task A_new_project_writes_its_snapshot_and_the_restore_endpoint_reports_it_as_known()
    {
        using var created = await _http.PostAsJsonAsync("/api/projects", new { name = "自動保存" }, Ct);
        created.EnsureSuccessStatusCode();
        var dir = (await created.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(Ct)).GetProperty("directory").GetString()!;
        var state = ProjectSnapshot.StatePath(dir);
        for (var i = 0; i < 100 && !File.Exists(state); i++) await Task.Delay(100, Ct);
        Assert.True(File.Exists(state), "the snapshot is written shortly after the change");
        Assert.Contains("自動保存", File.ReadAllText(state));

        using var r = await _http.PostAsync("/api/projects/restore", null, Ct);
        r.EnsureSuccessStatusCode();
        var body = await r.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(Ct);
        Assert.Equal(1, body.GetProperty("scanned").GetInt32());
        Assert.Equal(1, body.GetProperty("already_present").GetInt32());
        Assert.Equal(0, body.GetProperty("restored").GetArrayLength());

        using var scanResponse = await _http.PostAsync("/api/projects/scan", null, Ct);
        scanResponse.EnsureSuccessStatusCode();
        var scan = await scanResponse.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(Ct);
        var listed = Assert.Single(scan.GetProperty("projects").EnumerateArray());
        Assert.True(listed.GetProperty("already_present").GetBoolean());
        Assert.Equal("自動保存", listed.GetProperty("local_name").GetString());
    }

    [Fact]
    public async Task Automatic_saves_wait_for_an_explicit_choice_when_the_shared_snapshot_changes()
    {
        using var created = await _http.PostAsJsonAsync("/api/projects", new { name = "元の名前" }, Ct);
        created.EnsureSuccessStatusCode();
        var project = await created.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(Ct);
        var directory = project.GetProperty("directory").GetString()!;
        var state = ProjectSnapshot.StatePath(directory);
        for (var i = 0; i < 100 && !File.Exists(state); i++) await Task.Delay(100, Ct);
        await Task.Delay(500, Ct);
        Assert.True(File.Exists(state));

        var remoteSnapshot = File.ReadAllText(state).Replace("元の名前", "別端末の名前", StringComparison.Ordinal);
        Assert.NotEqual(File.ReadAllText(state), remoteSnapshot);
        File.WriteAllText(state, remoteSnapshot);
        var snapshots = _app.Services.GetRequiredService<ProjectSnapshots>();

        snapshots.Flush();

        Assert.Equal(remoteSnapshot, File.ReadAllText(state));
        Assert.Equal("元の名前", _app.Services.GetRequiredService<Runtime>().Store.Get<Project>(Kinds.Project, project.GetProperty("id").GetString()!)!.Name);

        using var imported = await _http.PostAsJsonAsync("/api/projects/import", new { folder = directory, mode = "overwrite" }, Ct);
        imported.EnsureSuccessStatusCode();

        Assert.Equal("別端末の名前", _app.Services.GetRequiredService<Runtime>().Store.Get<Project>(Kinds.Project, project.GetProperty("id").GetString()!)!.Name);
        snapshots.Flush();
        Assert.Contains("別端末の名前", File.ReadAllText(state));
    }

    [Fact]
    public async Task A_change_saved_just_before_a_crash_is_written_after_restart_but_an_outside_edit_still_waits()
    {
        using var created = await _http.PostAsJsonAsync("/api/projects", new { name = "落ちる前" }, Ct);
        created.EnsureSuccessStatusCode();
        var project = await created.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(Ct);
        var id = project.GetProperty("id").GetString()!;
        var state = ProjectSnapshot.StatePath(project.GetProperty("directory").GetString()!);
        for (var i = 0; i < 100 && !File.Exists(state); i++) await Task.Delay(100, Ct);
        Assert.True(File.Exists(state));
        // the running service stops (and saves); then a change lands in the store but the process dies before the next snapshot
        await _app.Services.GetRequiredService<ProjectSnapshots>().StopAsync(Ct);
        var rt = _app.Services.GetRequiredService<Runtime>();
        var p = rt.Store.Get<Project>(Kinds.Project, id)!;
        rt.Store.Put(Kinds.Project, id, null, p with { Name = "落ちた後" });
        Assert.DoesNotContain("落ちた後", File.ReadAllText(state));

        // a fresh process (no in-memory baseline) recognises the older snapshot as its own and brings it up to date
        var restarted = new ProjectSnapshots(rt, _app.Services.GetRequiredService<ProjectsLocation>(), Microsoft.Extensions.Logging.Abstractions.NullLogger<ProjectSnapshots>.Instance);
        Assert.Equal(1, restarted.Flush());
        Assert.Contains("落ちた後", File.ReadAllText(state));

        // an edit from another device after that is still not overwritten, also by yet another restart
        var remote = File.ReadAllText(state).Replace("落ちた後", "別端末", StringComparison.Ordinal);
        File.WriteAllText(state, remote);
        rt.Store.Put(Kinds.Project, id, null, p with { Name = "この端末" });
        Assert.Equal(0, restarted.Flush());
        Assert.Equal(0, new ProjectSnapshots(rt, _app.Services.GetRequiredService<ProjectsLocation>(), Microsoft.Extensions.Logging.Abstractions.NullLogger<ProjectSnapshots>.Instance).Flush());
        Assert.Equal(remote, File.ReadAllText(state));
    }

    [Fact]
    public async Task Restoring_and_importing_at_the_same_time_never_deadlocks()
    {
        using var created = await _http.PostAsJsonAsync("/api/projects", new { name = "同時" }, Ct);
        created.EnsureSuccessStatusCode();
        var project = await created.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(Ct);
        var id = project.GetProperty("id").GetString()!;
        var directory = project.GetProperty("directory").GetString()!;
        for (var i = 0; i < 100 && !File.Exists(ProjectSnapshot.StatePath(directory)); i++) await Task.Delay(100, Ct);
        var rt = _app.Services.GetRequiredService<Runtime>();
        // restore (which imports projects this device does not know) and import both need the snapshot gate and the store lock
        for (var i = 0; i < 30; i++)
        {
            rt.Store.Delete([(Kinds.Project, id)]);
            var restore = _http.PostAsync("/api/projects/restore", null, Ct);
            var import = _http.PostAsJsonAsync("/api/projects/import", new { folder = directory, mode = "merge" }, Ct);
            var both = Task.WhenAll(restore, import);
            var finished = await Task.WhenAny(both, Task.Delay(TimeSpan.FromSeconds(15), Ct));
            Assert.True(finished == both, $"restore and import finished (round {i})");
            restore.Result.Dispose(); import.Result.Dispose();
        }
        Assert.NotNull(rt.Store.Get<Project>(Kinds.Project, id));
    }

    [Fact]
    public async Task A_second_device_restores_a_project_from_the_shared_projects_folder_on_startup()
    {
        using var created = await _http.PostAsJsonAsync("/api/projects", new { name = "共有プロジェクト" }, Ct);
        created.EnsureSuccessStatusCode();
        var project = await created.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(Ct);
        var id = project.GetProperty("id").GetString()!;
        var directory = project.GetProperty("directory").GetString()!;
        var state = ProjectSnapshot.StatePath(directory);
        for (var i = 0; i < 100 && !File.Exists(state); i++) await Task.Delay(100, Ct);
        Assert.True(File.Exists(state), "the first device saves the project state in the shared folder");

        await using var secondDevice = new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("VideoCreator:DataDir", Path.Combine(_root, "second-device-data"));
            b.UseSetting("VideoCreator:ProjectsDir", Path.Combine(_root, "projects"));
            b.UseSetting("VideoCreator:OpenBrowser", "false");
            b.UseSetting("VideoCreator:Port", "0");
            b.UseSetting("VideoCreator:Asr:Provider", "none");
            b.UseSetting("VideoCreator:Llm:Provider", "none");
        });
        secondDevice.UseKestrel();
        using var secondClient = secondDevice.CreateClient();

        var restored = secondDevice.Services.GetRequiredService<Runtime>().Store.Get<Project>(Kinds.Project, id);
        Assert.NotNull(restored);
        Assert.Equal("共有プロジェクト", restored.Name);
        Assert.Equal(directory, restored.Directory);
    }

    [Fact] // the host stops it once explicitly and again from Run's shutdown, when the store may already be closed and its folder gone
    public async Task Only_the_first_stop_writes_the_final_snapshot()
    {
        using var warmup = await _http.GetAsync("/api/projects", Ct);
        var snapshots = _app.Services.GetRequiredService<ProjectSnapshots>();
        var before = snapshots.Flushes;
        await snapshots.StopAsync(Ct);
        Assert.Equal(before + 1, snapshots.Flushes);
        await snapshots.StopAsync(Ct);
        Assert.Equal(before + 1, snapshots.Flushes);
    }

    [Fact]
    public async Task A_store_that_keeps_changing_is_saved_once_per_max_delay_and_its_last_state_once_quiet()
    {
        var snapshots = _app.Services.GetRequiredService<ProjectSnapshots>();
        snapshots.Debounce = TimeSpan.FromMilliseconds(200);
        snapshots.MaxDelay = TimeSpan.FromSeconds(1);
        using var created = await _http.PostAsJsonAsync("/api/projects", new { name = "連続変更" }, Ct);
        created.EnsureSuccessStatusCode();
        var project = await created.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(Ct);
        var id = project.GetProperty("id").GetString()!;
        var state = ProjectSnapshot.StatePath(project.GetProperty("directory").GetString()!);
        for (var i = 0; i < 100 && !File.Exists(state); i++) await Task.Delay(100, Ct);
        await Task.Delay(500, Ct);

        // like a running job reporting progress: a change every 50 ms, until two saves happened during the burst (time-boxed; a loaded machine stretches the timers)
        var store = _app.Services.GetRequiredService<Runtime>().Store;
        var before = snapshots.Flushes;
        var n = 0;
        var burst = System.Diagnostics.Stopwatch.StartNew();
        for (; (snapshots.Flushes - before < 2 || burst.Elapsed < TimeSpan.FromSeconds(3)) && burst.Elapsed < TimeSpan.FromSeconds(30); n++)
        {
            store.Put(Kinds.Job, "job_burst", id, new Job { Id = "job_burst", ProjectId = id, PresetIds = ["P4"], Status = JobStatus.Done, Message = $"step {n}" });
            await Task.Delay(50, Ct);
        }
        var during = snapshots.Flushes - before;
        // saved while the changes never stop (MaxDelay bounds the debounce), but about every MaxDelay, not every Debounce (that would be ~5x as many)
        Assert.InRange(during, 2, (int)Math.Ceiling(burst.Elapsed / snapshots.MaxDelay) + 1);

        var last = $"step {n - 1}";
        for (var i = 0; i < 50 && !File.ReadAllText(state).Contains(last); i++) await Task.Delay(100, Ct);
        Assert.Contains(last, File.ReadAllText(state));
    }

    [Fact]
    public async Task Unchanged_projects_are_skipped_but_every_change_in_the_snapshot_is_still_written()
    {
        var snapshots = _app.Services.GetRequiredService<ProjectSnapshots>();
        var store = _app.Services.GetRequiredService<Runtime>().Store;
        snapshots.Debounce = TimeSpan.FromMinutes(10);   // only the explicit flushes below run
        await Task.Delay(2500, Ct);   // the startup pass (old debounce) has finished
        using var created = await _http.PostAsJsonAsync("/api/projects", new { name = "差分保存" }, Ct);
        created.EnsureSuccessStatusCode();
        var id = (await created.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(Ct)).GetProperty("id").GetString()!;
        var state = ProjectSnapshot.StatePath(store.Get<Project>(Kinds.Project, id)!.Directory);
        snapshots.Flush();
        Assert.True(File.Exists(state));

        // a running job's progress is not part of the snapshot: the file stays as it is
        var saved = File.ReadAllText(state);
        store.Put(Kinds.Job, "job_running", id, new Job { Id = "job_running", ProjectId = id, PresetIds = ["P4"], Status = JobStatus.Analyzing, Message = "解析中" });
        Assert.Equal(0, snapshots.Flush());
        Assert.Equal(saved, File.ReadAllText(state));

        // finishing it is
        store.Put(Kinds.Job, "job_running", id, new Job { Id = "job_running", ProjectId = id, PresetIds = ["P4"], Status = JobStatus.Ready, Message = "完了" });
        Assert.Equal(1, snapshots.Flush());
        Assert.Contains("job_running", File.ReadAllText(state));

        // a rewrite that keeps the update time (moving the projects folder rewrites paths this way) is a change too
        var json = store.GetJson(Kinds.Project, id)!.Replace("\"name\":\"差分保存\"", "\"name\":\"書き換え後\"", StringComparison.Ordinal);
        Assert.Equal(1, store.ReplaceJson([(Kinds.Project, id, json)]));
        Assert.Equal(1, snapshots.Flush());
        Assert.Contains("書き換え後", File.ReadAllText(state));

        // a snapshot file deleted outside the app is noticed even though nothing changed here
        File.Delete(state);
        snapshots.Flush();
        Assert.False(File.Exists(state));   // waits for an import choice instead of writing again
    }
}
