using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using VideoCreator.App;
using VideoCreator.Models;
using VideoCreator.Pipeline;
using VideoCreator.Storage;

namespace VideoCreator.Tests;

/// <summary>A project keeps several patterns (jobs) side by side; one can be deleted without touching the others.</summary>
public sealed class PatternTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "vc-pat-" + Guid.NewGuid().ToString("N")[..8]);
    string Data => Path.Combine(_root, "data");
    string Projects => Path.Combine(_root, "projects");

    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    static void Touch(string path) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, "x"); }

    /// <summary>One job → candidate → plan → (preview, final) with files on disk.</summary>
    static (Job Job, string Plan, string Preview, string Final) SeedPattern(Store store, Project p, string tag, string dataDir, string preset = "P4")
    {
        var job = new Job { Id = "job_" + tag, ProjectId = p.Id, PresetIds = [preset], Status = JobStatus.Ready, CandidateIds = ["c_" + tag] };
        store.Put(Kinds.Job, job.Id, p.Id, job);
        var plan = new EditPlan
        {
            EditplanId = "ep_" + tag, ProjectId = p.Id, Preset = Fixtures.Presets[preset].Ref, Audio = new AudioSpec { Master = "a_x" },
            Provenance = new Provenance { JobId = job.Id, CandidateId = "c_" + tag },
        };
        store.Put(Kinds.EditPlan, plan.EditplanId, p.Id, plan);
        store.Put(Kinds.Candidate, "c_" + tag, job.Id, new Candidate { Id = "c_" + tag, Segments = [new Interval(0, 30)], EditPlanId = plan.EditplanId, Approval = new CandidateApproval(DateTimeOffset.Now, "me", "h") });
        var preview = Path.Combine(p.Directory, "previews", $"r_prev_{tag}.mp4");
        var final = tag == "bbb"
            ? Path.Combine(PipelineRunner.ExportDirectory(p, Fixtures.Presets[preset]), "out_bbb.mp4")
            : Path.Combine(p.Directory, "Artifact", "r_fin_" + tag, "out.mp4");
        Touch(preview); Touch(final); Touch(Path.ChangeExtension(final, ".srt"));
        if (tag == "aaa") Touch(Path.Combine(p.Directory, "exports", "r_fin_aaa", "legacy.mp4"));
        store.Put(Kinds.Render, "r_prev_" + tag, plan.EditplanId, new Render { Id = "r_prev_" + tag, EditplanId = plan.EditplanId, Kind = "preview", Path = preview });
        store.Put(Kinds.Render, "r_fin_" + tag, plan.EditplanId, new Render { Id = "r_fin_" + tag, EditplanId = plan.EditplanId, Kind = "final", Path = final, Outputs = new() { ["srt"] = Path.ChangeExtension(final, ".srt") } });
        Touch(Path.Combine(dataDir, "qa", "r_fin_" + tag, "f.png"));
        return (job, plan.EditplanId, preview, final);
    }

    [Fact]
    public async Task Deleting_one_pattern_leaves_the_others_and_the_sources()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var app = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("VideoCreator:DataDir", Data);
            b.UseSetting("VideoCreator:ProjectsDir", Projects);
            b.UseSetting("VideoCreator:OpenBrowser", "false");
            b.ConfigureServices(s => s.AddSingleton<RemoveFolder>(ProjectDeletion.DeletePermanently));
        });
        using var http = app.CreateClient(new() { BaseAddress = new Uri("http://127.0.0.1") });
        http.DefaultRequestHeaders.Add("X-VideoCreator", "1");
        var store = app.Services.GetRequiredService<Runtime>().Store;

        var created = await (await http.PostAsJsonAsync("/api/projects", new { name = "複数パターン" }, ct)).Content.ReadFromJsonAsync<JsonElement>(ct);
        var id = created.GetProperty("id").GetString()!;
        var p = store.Get<Project>(Kinds.Project, id)!;
        var asset = new SourceAsset { Id = "a_x", ProjectId = id, Path = Path.Combine(_root, "src.mp4"), Sha256 = new string('9', 64), Media = Fixtures.Landscape() };
        Touch(asset.Path); store.Put(Kinds.Asset, asset.Id, id, asset);
        var a = SeedPattern(store, p, "aaa", Data);
        var b = SeedPattern(store, p, "bbb", Data, "P1");
        store.Put(Kinds.Project, id, null, p with { WorkflowState = new ProjectWorkflowState { Step = "review", EditPlanId = a.Plan } });

        var list = await http.GetFromJsonAsync<JsonElement>($"/api/projects/{id}/patterns", ct);
        Assert.Equal(2, list.GetArrayLength());
        var first = list.EnumerateArray().First(x => x.GetProperty("job").GetProperty("id").GetString() == a.Job.Id);
        Assert.Equal(1, first.GetProperty("candidates").GetInt32());
        Assert.Equal(1, first.GetProperty("approved").GetInt32());
        Assert.False(first.GetProperty("busy").GetBoolean());

        var res = await http.DeleteAsync($"/api/jobs/{a.Job.Id}", ct);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var body = await res.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Equal(2, body.GetProperty("renders").GetInt32());

        // pattern A: documents and files are gone
        Assert.Null(store.Get<Job>(Kinds.Job, a.Job.Id));
        Assert.Null(store.Get<EditPlan>(Kinds.EditPlan, a.Plan));
        Assert.Empty(store.List<Candidate>(Kinds.Candidate, a.Job.Id));
        Assert.Empty(store.List<Render>(Kinds.Render, a.Plan));
        Assert.False(File.Exists(a.Preview));
        Assert.False(Directory.Exists(Path.GetDirectoryName(a.Final)));
        Assert.False(Directory.Exists(Path.Combine(p.Directory, "exports", "r_fin_aaa")));
        Assert.False(Directory.Exists(Path.Combine(Data, "qa", "r_fin_aaa")));

        // pattern B, the source and the project survive
        Assert.NotNull(store.Get<Job>(Kinds.Job, b.Job.Id));
        Assert.NotNull(store.Get<EditPlan>(Kinds.EditPlan, b.Plan));
        Assert.Equal(2, store.List<Render>(Kinds.Render, b.Plan).Count);
        Assert.True(File.Exists(b.Preview)); Assert.True(File.Exists(b.Final));
        Assert.True(Directory.Exists(Path.Combine(Data, "qa", "r_fin_bbb")));
        Assert.True(File.Exists(asset.Path));
        Assert.NotNull(store.Get<SourceAsset>(Kinds.Asset, "a_x"));

        // the saved workflow position pointed into the deleted pattern → back to the settings screen
        var state = (await http.GetFromJsonAsync<JsonElement>($"/api/projects/{id}", ct)).GetProperty("resume_state");
        Assert.Equal("settings", state.GetProperty("step").GetString());

        Assert.Equal(HttpStatusCode.NotFound, (await http.DeleteAsync($"/api/jobs/{a.Job.Id}", ct)).StatusCode);
        Assert.Single((await http.GetFromJsonAsync<JsonElement>($"/api/projects/{id}/patterns", ct)).EnumerateArray());

        // finished videos live in "<project folder>/Artifacts/<pattern name>/": deleting the pattern removes them and the then-empty folders
        var patternFolder = Path.GetDirectoryName(b.Final)!;
        Assert.Equal(Path.Combine(p.Directory, PipelineRunner.ArtifactsFolder), Path.GetDirectoryName(patternFolder));
        Assert.Equal(HttpStatusCode.OK, (await http.DeleteAsync($"/api/jobs/{b.Job.Id}", ct)).StatusCode);
        Assert.False(Directory.Exists(patternFolder));
        Assert.False(Directory.Exists(PipelineRunner.ArtifactsDirectory(p)));
        Assert.True(Directory.Exists(p.Directory));
    }

    [Fact]
    public void Exports_of_earlier_versions_move_into_their_projects_Artifacts_folder()
    {
        using var store = new Store(Path.Combine(Data, "db.sqlite"));
        var pa = new Project { Id = "p_aaaaaaaaaa", Name = "a", Directory = Path.Combine(Projects, "a") };
        var pb = new Project { Id = "p_bbbbbbbbbb", Name = "b", Directory = Path.Combine(Projects, "b") };
        foreach (var p in new[] { pa, pb }) { store.Put(Kinds.Project, p.Id, null, p); Directory.CreateDirectory(p.Directory); }
        var legacy = Path.Combine(Projects, "切り抜き（長尺→30秒）");
        Render Legacy(Project p, string id, string stem)
        {
            store.Put(Kinds.EditPlan, "ep_" + id, p.Id, new EditPlan { EditplanId = "ep_" + id, ProjectId = p.Id, Preset = Fixtures.Presets["P4"].Ref, Audio = new AudioSpec { Master = "a" } });
            var video = Path.Combine(legacy, stem + ".mp4");
            foreach (var f in new[] { video, Path.ChangeExtension(video, ".srt"), Path.Combine(legacy, stem + "_thumb1.png"), Path.ChangeExtension(video, ".post.json") }) Touch(f);
            var r = new Render
            {
                Id = id, EditplanId = "ep_" + id, Kind = "final", Path = video,
                Outputs = new() { ["srt"] = Path.ChangeExtension(video, ".srt"), ["thumb1"] = Path.Combine(legacy, stem + "_thumb1.png") },
                Commands = [$"ffmpeg -i x \"{video}\""],
            };
            store.Put(Kinds.Render, id, r.EditplanId, r);
            return r;
        }
        var ra = Legacy(pa, "r_a", "a_P4_1");
        var rb = Legacy(pb, "r_b", "b_P4_1");
        var rLocked = Legacy(pa, "r_locked", "a_P4_2");
        Touch(Path.Combine(legacy, "not-recorded.txt"));

        int moved;
        using (new FileStream(rLocked.Path, FileMode.Open, FileAccess.Read, FileShare.None)) moved = PipelineRunner.MoveLegacyExports(store);

        Assert.Equal(2, moved);
        var target = Path.Combine(pa.Directory, PipelineRunner.ArtifactsFolder, "切り抜き（長尺→30秒）");
        var a = store.Get<Render>(Kinds.Render, "r_a")!;
        Assert.Equal(Path.Combine(target, "a_P4_1.mp4"), a.Path);
        Assert.Equal(Path.Combine(target, "a_P4_1_thumb1.png"), a.Outputs["thumb1"]);
        Assert.Contains(a.Path, a.Commands[0]);
        Assert.All(new[] { a.Path, a.Outputs["srt"], a.Outputs["thumb1"], Path.Combine(target, "a_P4_1.post.json") }, f => Assert.True(File.Exists(f), f));
        Assert.StartsWith(Path.Combine(pb.Directory, PipelineRunner.ArtifactsFolder), store.Get<Render>(Kinds.Render, "r_b")!.Path);
        // a file held open: none of that export's files moved, its record unchanged; the folder and unrecorded files stay
        Assert.Equal(rLocked.Path, store.Get<Render>(Kinds.Render, "r_locked")!.Path);
        Assert.True(File.Exists(rLocked.Outputs["srt"]) && File.Exists(rLocked.Outputs["thumb1"]));
        Assert.False(File.Exists(Path.Combine(target, "a_P4_2.srt")));
        Assert.True(File.Exists(Path.Combine(legacy, "not-recorded.txt")));

        // next start: the released export moves too, the moved ones are left as they are
        Assert.Equal(1, PipelineRunner.MoveLegacyExports(store));
        Assert.Equal(Path.Combine(target, "a_P4_2.mp4"), store.Get<Render>(Kinds.Render, "r_locked")!.Path);
        Assert.Equal(0, PipelineRunner.MoveLegacyExports(store));

        // a same-named file already in the Artifacts folder is never overwritten
        var rc = Legacy(pb, "r_clash", "b_P4_1");
        Assert.Equal(0, PipelineRunner.MoveLegacyExports(store));
        Assert.Equal(rc.Path, store.Get<Render>(Kinds.Render, "r_clash")!.Path);
        Assert.True(File.Exists(rc.Path));

        // stopped after the files were moved but before the record was re-pointed
        File.Delete(Path.Combine(legacy, "not-recorded.txt"));
        var rd = Legacy(pb, "r_half", "b_P4_3");
        var bTarget = Path.Combine(pb.Directory, PipelineRunner.ArtifactsFolder, "切り抜き（長尺→30秒）");
        foreach (var f in Directory.GetFiles(legacy, "b_P4_3*")) File.Move(f, Path.Combine(bTarget, Path.GetFileName(f)));
        Assert.Equal(1, PipelineRunner.MoveLegacyExports(store));
        Assert.Equal(Path.Combine(bTarget, "b_P4_3.mp4"), store.Get<Render>(Kinds.Render, "r_half")!.Path);
    }

    [Fact]
    public void A_running_pattern_cannot_be_deleted()
    {
        using var store = new Store(Path.Combine(Data, "db.sqlite"));
        var p = new Project { Id = "p_7777777777", Name = "n", Directory = Path.Combine(Projects, "n_777777") };
        store.Put(Kinds.Project, p.Id, null, p);
        var a = SeedPattern(store, p, "ccc", Data);
        var q = new VideoCreator.App.JobQueue(store, () => throw new NotSupportedException(), new JobEvents(), Microsoft.Extensions.Logging.Abstractions.NullLogger<VideoCreator.App.JobQueue>.Instance);
        Assert.False(q.IsJobBusy(a.Job.Id, [a.Plan]));
        q.EnqueueExport("r_new", store.Get<EditPlan>(Kinds.EditPlan, a.Plan)!, 1);
        Assert.True(q.IsJobBusy(a.Job.Id, [a.Plan]));
        Assert.False(q.IsJobBusy("job_other", ["ep_other"]));
        q.Previews[a.Plan] = new PreviewProgress(true, 0, null);
        q.Forget([], ["r_new"]);
        Assert.True(q.IsJobBusy(a.Job.Id, [a.Plan]), "a preview re-render also holds the files");
    }

    [Theory]
    [InlineData("Highlight clip (long → 30 s)", "Highlight clip (long → 30 s)")]
    [InlineData("精彩剪辑（长视频→30 秒）", "精彩剪辑（长视频→30 秒）")]
    [InlineData(" a/b: c. ", "a_b： c")]
    [InlineData(null, "切り抜き（長尺→30秒）")]
    [InlineData("..", "切り抜き（長尺→30秒）")]
    [InlineData("CON", "切り抜き（長尺→30秒）")]
    [InlineData("nul.txt", "切り抜き（長尺→30秒）")]
    [InlineData("→ ・", "切り抜き（長尺→30秒）")]
    public void The_export_folder_is_the_pattern_name_shown_on_screen_when_it_is_a_safe_folder_name(string? shown, string expected)
    {
        Assert.Equal(expected, PipelineRunner.PatternFolderName(Fixtures.Presets["P4"], shown));
        Assert.Equal("切り抜き（長尺→30秒）", PipelineRunner.PatternFolderName(Fixtures.Presets["P4"], new string('x', PipelineRunner.MaxPatternFolderName + 1)));
    }

    [Fact]
    public void A_locked_file_leaves_the_pattern_intact()
    {
        using var store = new Store(Path.Combine(Data, "db.sqlite"));
        var p = new Project { Id = "p_8888888888", Name = "n", Directory = Path.Combine(Projects, "n_888888") };
        store.Put(Kinds.Project, p.Id, null, p);
        var a = SeedPattern(store, p, "ddd", Data);
        Assert.Throws<FolderInUseException>(() => JobDeletion.Delete(store, p, a.Job, Data, _ => throw new IOException("locked"), out _));
        Assert.NotNull(store.Get<Job>(Kinds.Job, a.Job.Id));
        Assert.Equal(2, store.List<Render>(Kinds.Render, a.Plan).Count);
    }
}
