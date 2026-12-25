using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using VideoCreator.App;
using VideoCreator.Media;
using VideoCreator.Models;
using VideoCreator.Pipeline;
using VideoCreator.Planning;
using VideoCreator.Rendering;
using VideoCreator.Selection;
using VideoCreator.Storage;

namespace VideoCreator.Tests;

/// <summary>Candidates are approved one by one (bound to the plan as it was approved) and one or more approved ones are exported together.</summary>
public sealed class ApprovalExportTests : IAsyncLifetime
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "vc-appr-" + Guid.NewGuid().ToString("N")[..8]);
    WebApplicationFactory<Program> _app = null!;
    HttpClient _http = null!;
    Runtime Rt => _app.Services.GetRequiredService<Runtime>();
    JobQueue Q => _app.Services.GetRequiredService<JobQueue>();
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    string _project = "";
    const string JobId = "job_appr";
    readonly ImageHandler _images = new();

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        StartApp();
        using var r = await _http.PostAsJsonAsync("/api/projects", new { name = "appr" }, Ct);
        r.EnsureSuccessStatusCode();
        _project = (await r.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetString()!;

        var src = Path.Combine(_root, "land.mp4");
        await Rt.Ff.RunFfmpegCheckedAsync(["-hide_banner", "-loglevel", "error", "-nostdin", "-y", "-f", "lavfi", "-i", "testsrc2=s=1280x720:r=30:d=130", "-f", "lavfi", "-i", "sine=f=330:d=130,volume=0.3",
            "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", "-shortest", src], Ct);
        var media = new MediaInfo { Duration = 130, Width = 1280, Height = 720, Fps = 30, AudioChannels = 1 };
        var asset = new SourceAsset { Id = "a1", ProjectId = _project, Path = src, Sha256 = new string('7', 64), Media = media };
        Rt.Store.Put(Kinds.Asset, asset.Id, _project, asset);
        ConfirmRights(true);
        var p = Fixtures.Presets["P4"]; var tr = Fixtures.Talk;
        var res = Solver.Plan([new Interval(74, 103)], tr, Fixtures.Signals(tr), p, asset.Media, asset.Id, ["300円の商品"]);
        var ids = new List<string>();
        for (int rank = 1; rank <= 3; rank++)
        {
            var cid = $"c{rank}"; ids.Add(cid);
            var plan = new EditPlan
            {
                EditplanId = $"ep{rank}", ProjectId = _project, Preset = p.Ref, Timeline = res.Clips, Audio = new AudioSpec { Master = asset.Id },
                Provenance = new Provenance { JobId = JobId, CandidateId = cid },
            };
            Rt.Store.Put(Kinds.EditPlan, plan.EditplanId, _project, plan);
            Rt.Store.Put(Kinds.Candidate, cid, JobId, new Candidate { Id = cid, Rank = rank, Headline = $"候補{rank}の見どころ", Segments = [new Interval(74, 103)], EditPlanId = plan.EditplanId });
        }
        Rt.Store.Put(Kinds.Job, JobId, _project, new Job { Id = JobId, ProjectId = _project, PresetIds = ["P4"], Status = JobStatus.Ready, CandidateIds = ids });
    }

    void StartApp()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("VideoCreator:DataDir", Path.Combine(_root, "data"));
            b.UseSetting("VideoCreator:ProjectsDir", Path.Combine(_root, "projects"));
            b.UseSetting("VideoCreator:OpenBrowser", "false");
            b.UseSetting("VideoCreator:Port", "0");
            b.UseSetting("VideoCreator:Asr:Provider", "none");
            b.UseSetting("VideoCreator:Llm:Provider", "none");
            b.UseSetting("VideoCreator:Llm:Endpoint", "");
            b.ConfigureServices(services => services.AddSingleton(new HttpClient(_images)));
        });
        _app.UseKestrel();
        _http = _app.CreateClient();
        _http.DefaultRequestHeaders.Add("X-VideoCreator", "1");
    }

    public async ValueTask DisposeAsync()
    {
        var store = Rt.Store;
        _http.Dispose();
        await _app.DisposeAsync();
        store.Dispose();
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    void ConfirmRights(bool on)
    {
        if (on) Rt.Store.Put(Kinds.Rights, "rt1", _project, new RightsConfirmation { Id = "rt1", ProjectId = _project, AssetId = "a1" });
        else Rt.Store.Delete([(Kinds.Rights, "rt1")]);
    }

    async Task<HttpResponseMessage> ApproveAsync(string cid, bool on) =>
        await _http.PutAsJsonAsync($"/api/jobs/{JobId}/candidates/{cid}/approval", new { approved = on }, Ct);

    async Task<HttpResponseMessage> ExportAsync(params string[] ids) =>
        await _http.PostAsJsonAsync($"/api/jobs/{JobId}/exports", new { candidate_ids = ids }, Ct);

    async Task<Dictionary<string, JsonElement>> ListAsync() =>
        (await _http.GetFromJsonAsync<JsonElement>($"/api/jobs/{JobId}/candidates", Ct)).EnumerateArray()
            .ToDictionary(x => x.GetProperty("candidate").GetProperty("id").GetString()!);

    static string? Code(JsonElement body) => body.GetProperty("error").GetProperty("code").GetString();

    [Fact]
    public async Task A_completed_preview_can_be_edited_approved_and_queued_while_the_rest_are_pending()
    {
        var job = Rt.Store.Get<Job>(Kinds.Job, JobId)!;
        var plan = Rt.Store.Get<EditPlan>(Kinds.EditPlan, "ep1")!;
        const string preview = "r_first";
        var asset = Rt.Store.Get<SourceAsset>(Kinds.Asset, "a1")!;
        Rt.Store.Put(Kinds.Render, preview, plan.EditplanId, new Render { Id = preview, EditplanId = plan.EditplanId, Kind = "preview", Path = asset.Path });
        var candidate = Rt.Store.Get<Candidate>(Kinds.Candidate, "c1")!;
        Rt.Store.Put(Kinds.Candidate, candidate.Id, JobId, candidate with { PreviewRenderId = preview });
        var partial = job with { Status = JobStatus.Previewing, Options = job.Options with { Parts = 3 }, FirstPreviewId = preview };
        Rt.Store.Put(Kinds.Job, JobId, job.ProjectId, partial);
        var saved = await _http.GetFromJsonAsync<JsonElement>($"/api/jobs/{JobId}", Ct);
        Assert.Equal(preview, saved.GetProperty("first_preview_id").GetString());
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/media/{preview}");
        request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 127);
        using var media = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Ct);
        Assert.Equal(HttpStatusCode.PartialContent, media.StatusCode);
        var list = await ListAsync();
        Assert.True(list["c1"].GetProperty("review_available").GetBoolean());
        Assert.False(list["c2"].GetProperty("review_available").GetBoolean());
        var patterns = await _http.GetFromJsonAsync<JsonElement>($"/api/projects/{_project}/patterns", Ct);
        Assert.Equal(1, patterns[0].GetProperty("reviewable_candidates").GetInt32());
        using (var workflow = await _http.PutAsJsonAsync($"/api/projects/{_project}/workflow-state", new { step = "exports", job_id = JobId }, Ct))
            workflow.EnsureSuccessStatusCode();
        using (var edit = await _http.PatchAsJsonAsync("/api/editplans/ep1", new { ops = new[] { new { op = "set_sfx", enabled = false } } }, Ct))
            edit.EnsureSuccessStatusCode();
        using (var approved = await ApproveAsync("c1", true)) approved.EnsureSuccessStatusCode();
        foreach (var response in new[] { await _http.GetAsync("/api/editplans/ep2", Ct), await ApproveAsync("c2", true),
            await ExportAsync("c1", "c2"), await _http.PostAsync("/api/editplans/ep2/render", null, Ct) })
        {
            using (response)
            {
                Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
                Assert.Equal("E-JOB-NOT-READY", Code(await response.Content.ReadFromJsonAsync<JsonElement>(Ct)));
            }
        }
        Assert.Empty(Q.Exports);
        using var batch = await ExportAsync("c1");
        Assert.Equal(HttpStatusCode.Accepted, batch.StatusCode);
        var item = (await batch.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("exports")[0];
        var renderId = item.GetProperty("render_id").GetString()!;
        var queued = await _http.GetFromJsonAsync<JsonElement>($"/api/renders/{renderId}", Ct);
        Assert.Equal(JobId, queued.GetProperty("job_id").GetString());
        Q.CancelExport(renderId);
        Rt.Store.Put(Kinds.Job, JobId, job.ProjectId, partial with { Status = JobStatus.Cancelled });
        list = await ListAsync();
        Assert.True(list["c1"].GetProperty("review_available").GetBoolean());
        Assert.False(list["c2"].GetProperty("review_available").GetBoolean());
    }

    [Fact]
    public async Task Enabled_engage_image_is_generated_from_the_saved_post_by_the_export_queue()
    {
        var image = Path.Combine(_root, "model.png");
        await Rt.Ff.RunFfmpegCheckedAsync(["-v", "error", "-nostdin", "-y", "-f", "lavfi", "-i", "color=blue:s=1536x1024",
            "-frames:v", "1", "-threads", "1", image], Ct);
        _images.Bytes = await File.ReadAllBytesAsync(image, Ct);
        // switched on in [2] after the plan was generated: the export uses the current project setting, without regenerating
        var project = Rt.Store.Get<Project>(Kinds.Project, _project)!;
        Rt.Store.Put(Kinds.Project, _project, null, project with { GenerationSettings = project.GenerationSettings with { MakeEngageImage = true, EngageImageDeployment = "my-gpt-image" } });
        using (var approved = await ApproveAsync("c1", true)) approved.EnsureSuccessStatusCode();
        using (var single = await _http.PostAsync("/api/editplans/ep1/render", null, Ct))
        using (var batch = await ExportAsync("c1"))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, single.StatusCode);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, batch.StatusCode);
            Assert.Equal("E-IMAGE-CONFIG", Code(await single.Content.ReadFromJsonAsync<JsonElement>(Ct)));
            Assert.Equal("E-IMAGE-CONFIG", Code(await batch.Content.ReadFromJsonAsync<JsonElement>(Ct)));
        }
        Assert.Empty(Q.Exports);
        Rt.SaveFoundry(new FoundryConnection("https://image.fixture.openai.azure.com/", "unused-chat", null, "key", ApiKey: "test-key"), DateTimeOffset.UtcNow);
        string rid;
        using (var exported = await ExportAsync("c1"))
        {
            Assert.Equal(HttpStatusCode.Accepted, exported.StatusCode);
            rid = (await exported.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("exports")[0].GetProperty("render_id").GetString()!;
        }
        var until = DateTime.UtcNow.AddMinutes(3);
        while (Q.Exports[rid].State is "queued" or "rendering" && DateTime.UtcNow < until) await Task.Delay(200, Ct);
        Assert.True(Q.Exports[rid].State == "done", Q.Exports[rid].Message);
        var render = Rt.Store.Get<Render>(Kinds.Render, rid)!;
        Assert.Equal("Episode 000 appr 01編 - 候補1の見どころ.mp4", Path.GetFileName(render.Path));
        Assert.True(File.Exists(render.Path));
        Assert.Equal("候補1の見どころ", render.Subtitle);
        // the deliverables screen shows the file name's summary even when the candidate's headline says something else
        var c1 = Rt.Store.Get<Candidate>(Kinds.Candidate, "c1")!;
        Rt.Store.Put(Kinds.Candidate, c1.Id, JobId, c1 with { Headline = "別の見出し" });
        Assert.Equal("候補1の見どころ", (await ListAsync())["c1"].GetProperty("subtitle").GetString());
        var post = Json.Deserialize<PostKit>(await File.ReadAllTextAsync(render.Outputs["post"], Ct));
        Assert.StartsWith(post.Engage + "\n\n" + EngageImage.Scene, Assert.Single(_images.Prompts));
        var provenance = Json.Deserialize<EngageImageProvenance>(await File.ReadAllTextAsync(render.Outputs["engage_image_prompt"], Ct));
        Assert.Equal(post.Engage, provenance.Post);
        Assert.True(File.Exists(render.Outputs["engage_image"]));
        Assert.True(File.Exists(render.Outputs["thumb1"]));
        var exportProject = Rt.Store.Get<Project>(Kinds.Project, _project)!;
        var artifactDirectory = Path.GetFullPath(PipelineRunner.ExportDirectory(exportProject, Rt.Presets[Rt.Store.Get<EditPlan>(Kinds.EditPlan, render.EditplanId)!.Preset.Id])) + Path.DirectorySeparatorChar;
        Assert.All(new[] { render.Path }.Concat(render.Outputs.Values), path =>
            Assert.True(Path.GetFullPath(path).StartsWith(artifactDirectory, StringComparison.OrdinalIgnoreCase), path));
        Assert.All(render.Outputs.Values, path => Assert.True(File.Exists(path), path));
        using var downloaded = await _http.GetAsync($"/api/renders/{rid}/files/engage_image", Ct);
        Assert.Equal(HttpStatusCode.OK, downloaded.StatusCode);
        Assert.Equal("image/png", downloaded.Content.Headers.ContentType!.MediaType);
    }

    sealed class ImageHandler : HttpMessageHandler
    {
        public byte[] Bytes = [];
        public List<string> Prompts { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.EndsWith("/openai/v1/images/generations", request.RequestUri!.AbsoluteUri);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            Prompts.Add(body.RootElement.GetProperty("prompt").GetString()!);
            return new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { created = 1, data = new[] { new { b64_json = Convert.ToBase64String(Bytes) } } }),
            };
        }
    }

    [Fact]
    public async Task Approval_is_bound_to_the_plan_and_approved_candidates_export_together()
    {
        var list = await ListAsync();
        Assert.All(list.Values, x => Assert.False(x.TryGetProperty("approval", out _)));

        // nothing is approved yet → refused, and nothing is queued
        using (var r = await ExportAsync("c1"))
        {
            Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
            Assert.Equal("E-NOT-APPROVED", Code(await r.Content.ReadFromJsonAsync<JsonElement>(Ct)));
        }

        Assert.Empty(Q.Exports);

        foreach (var c in new[] { "c1", "c2" })
        {
            using var r = await ApproveAsync(c, true);
            var a = (await r.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("approval");
            Assert.False(a.GetProperty("stale").GetBoolean());
        }
        // withdraw works
        using (var r = await ApproveAsync("c3", true)) Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        using (var r = await ApproveAsync("c3", false)) Assert.False((await r.Content.ReadFromJsonAsync<JsonElement>(Ct)).TryGetProperty("approval", out _));
        Assert.Null(Rt.Store.Get<Candidate>(Kinds.Candidate, "c3")!.Approval);

        // editing after approval makes it stale; a batch containing it starts nothing at all
        using (var r = await _http.PatchAsJsonAsync("/api/editplans/ep2", new { ops = new[] { new { op = "set_sfx", enabled = false } } }, Ct)) r.EnsureSuccessStatusCode();
        list = await ListAsync();
        Assert.True(list["c2"].GetProperty("approval").GetProperty("stale").GetBoolean());
        Assert.False(list["c1"].GetProperty("approval").GetProperty("stale").GetBoolean());
        using (var r = await ExportAsync("c1", "c2"))
        {
            Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
            var error = (await r.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("error");
            Assert.Equal("E-PLAN-STALE", error.GetProperty("code").GetString());
            var item = Assert.Single(error.GetProperty("detail").EnumerateArray());
            Assert.Equal("c2", item.GetProperty("candidate_id").GetString());
            Assert.Equal("E-PLAN-STALE", item.GetProperty("code").GetString());
        }
        Assert.Empty(Q.Exports);

        // a plan that fails a hard QA check (rights withdrawn) cannot be approved
        ConfirmRights(false);
        using (var r = await ApproveAsync("c3", true))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, r.StatusCode);
            Assert.Equal("E-QA-HARDFAIL", Code(await r.Content.ReadFromJsonAsync<JsonElement>(Ct)));
        }
        // ...nor exported: the batch answers with the same status and code as the single-export route (Q-10)
        using (var single = await _http.PostAsync("/api/editplans/ep1/render", null, Ct))
        using (var batch = await ExportAsync("c1"))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, single.StatusCode);
            Assert.Equal("E-QA-HARDFAIL", Code(await single.Content.ReadFromJsonAsync<JsonElement>(Ct)));
            Assert.Equal(single.StatusCode, batch.StatusCode);
            var error = (await batch.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("error");
            Assert.Equal("E-QA-HARDFAIL", error.GetProperty("code").GetString());
            var item = Assert.Single(error.GetProperty("detail").EnumerateArray());
            Assert.Equal("E-QA-HARDFAIL", item.GetProperty("code").GetString());
            Assert.NotEmpty(item.GetProperty("detail").EnumerateArray());
        }
        // mixed reasons: the response code is the first one the single-export checks hit (not approved before a hard failure); each item keeps its own
        using (var r = await ExportAsync("c1", "c3"))
        {
            Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
            var error = (await r.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("error");
            Assert.Equal("E-NOT-APPROVED", error.GetProperty("code").GetString());
            Assert.Equal(["c1:E-QA-HARDFAIL", "c3:E-NOT-APPROVED"],
                error.GetProperty("detail").EnumerateArray().Select(x => $"{x.GetProperty("candidate_id").GetString()}:{x.GetProperty("code").GetString()}"));
        }
        Assert.Empty(Q.Exports);
        ConfirmRights(true);

        using (var r = await ApproveAsync("c2", true)) r.EnsureSuccessStatusCode();
        using (var r = await ApproveAsync("c3", true)) r.EnsureSuccessStatusCode();
        using (var r = await _http.PostAsJsonAsync($"/api/jobs/{JobId}/exports", new { candidate_ids = Array.Empty<string>() }, Ct))
            Assert.Equal(HttpStatusCode.UnprocessableEntity, r.StatusCode);
        using (var r = await ExportAsync("c1", "nope")) Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);

        var initial = (await _http.GetFromJsonAsync<JsonElement>("/api/settings", Ct)).GetProperty("export_file_name");
        Assert.Equal("Episode 018 VideoCreator 02編 - Microsoft Ignite.mp4", initial.GetProperty("example").GetString());
        const string template = "{subtitle} — {main_title}.mp4";
        using (var r = await _http.PutAsJsonAsync("/api/settings/export-file-name", new { template }, Ct))
        {
            r.EnsureSuccessStatusCode();
            Assert.Equal("Microsoft Ignite — VideoCreator.mp4", (await r.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("example").GetString());
        }
        using (var r = await _http.PutAsJsonAsync("/api/settings/export-file-name", new { template = "../{subtitle}.mp4" }, Ct))
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Equal(template, (await _http.GetFromJsonAsync<JsonElement>("/api/settings", Ct))
            .GetProperty("export_file_name").GetProperty("template").GetString());

        // three approved, given out of order → exported in rank order
        List<(string Cid, string Rid)> started;
        using (var r = await ExportAsync("c3", "c2", "c1"))
        {
            Assert.Equal(HttpStatusCode.Accepted, r.StatusCode);
            started = (await r.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("exports").EnumerateArray()
                .Select(x => (x.GetProperty("candidate_id").GetString()!, x.GetProperty("render_id").GetString()!)).ToList();
        }
        Assert.Equal(["c1", "c2", "c3"], started.Select(x => x.Cid));
        using (var r = await _http.PutAsJsonAsync("/api/settings/export-file-name", new { template = "{part}.mp4" }, Ct))
            r.EnsureSuccessStatusCode();
        // the third is still waiting behind two full renders: withdraw it
        using (var r = await _http.PostAsync($"/api/renders/{started[2].Rid}/cancel", null, Ct)) Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        // the second is paused while waiting: it keeps its request (exporting it again is refused) until resumed
        using (var r = await _http.PostAsync($"/api/renders/{started[1].Rid}/resume", null, Ct)) Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        using (var r = await _http.PostAsync($"/api/renders/{started[1].Rid}/pause", null, Ct)) Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        string state = "";
        for (var end = DateTime.UtcNow.AddMinutes(1); DateTime.UtcNow < end && state != "paused"; await Task.Delay(100, Ct))
            state = (await _http.GetFromJsonAsync<JsonElement>($"/api/renders/{started[1].Rid}", Ct)).GetProperty("state").GetString()!;
        Assert.Equal("paused", state);
        using (var r = await ExportAsync("c2"))
        {
            Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
            Assert.Equal("E-EXPORT-BUSY", Code(await r.Content.ReadFromJsonAsync<JsonElement>(Ct)));
        }
        using (var r = await _http.PostAsync($"/api/renders/{started[1].Rid}/resume", null, Ct)) Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        // a second request for something already exporting is refused with the same code by both routes
        using (var batch = await ExportAsync("c1"))
        using (var single = await _http.PostAsync("/api/editplans/ep1/render", null, Ct))
        {
            Assert.Equal(HttpStatusCode.Conflict, batch.StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, single.StatusCode);
            Assert.Equal("E-EXPORT-BUSY", Code(await batch.Content.ReadFromJsonAsync<JsonElement>(Ct)));
            Assert.Equal("E-EXPORT-BUSY", Code(await single.Content.ReadFromJsonAsync<JsonElement>(Ct)));
        }
        // queued plans cannot change under an approved export (AT-15).
        using (var r = await _http.PatchAsJsonAsync("/api/editplans/ep2", new { ops = new[] { new { op = "set_sfx", enabled = true } } }, Ct))
        {
            Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
            Assert.Equal("E-PLAN-STALE", Code(await r.Content.ReadFromJsonAsync<JsonElement>(Ct)));
        }

        var until = DateTime.UtcNow.AddMinutes(6);
        while (started.Take(2).Any(s => Q.Exports[s.Rid].State is "queued" or "rendering") && DateTime.UtcNow < until) await Task.Delay(200, Ct);
        foreach (var (cid, rid) in started.Take(2))
        {
            var st = Q.Exports[rid];
            Assert.True(st.State == "done", $"{cid}: {st.State} {st.ErrorCode} {st.Message}");
        }
        Assert.Equal("cancelled", Q.Exports[started[2].Rid].State);
        using (var r = await _http.PostAsync($"/api/renders/{started[0].Rid}/cancel", null, Ct)) Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        using (var r = await _http.PostAsync($"/api/renders/{started[0].Rid}/pause", null, Ct)) Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);

        var renders = started.Take(2).Select(s => Rt.Store.Get<Render>(Kinds.Render, s.Rid)!).ToList();
        Assert.All(renders, r => { Assert.Equal("final", r.Kind); Assert.True(File.Exists(r.Path), r.Path); Assert.True(r.Outputs.ContainsKey("metadata")); });
        Assert.NotEqual(renders[0].Path, renders[1].Path);
        Assert.Equal(["ep1", "ep2"], renders.Select(r => r.EditplanId));
        foreach (var (render, index) in renders.Select((render, index) => (render, index)))
        {
            Assert.Equal($"候補{index + 1}の見どころ — appr.mp4", Path.GetFileName(render.Path));
            using var download = await _http.GetAsync($"/api/renders/{render.Id}/files/mp4", HttpCompletionOption.ResponseHeadersRead, Ct);
            Assert.Equal(HttpStatusCode.OK, download.StatusCode);
            var post = await _http.GetFromJsonAsync<PostKit>($"/api/renders/{render.Id}/post", Ct);
            Assert.NotNull(post);
            foreach (var (key, text) in new[] { ("youtube", post.Youtube), ("engage", post.Engage) })
            {
                var file = render.Outputs[key];
                Assert.Equal(Path.ChangeExtension(render.Path, $".{key}.txt"), file);
                Assert.Contains($"候補{index + 1}の見どころ", text);
                Assert.Equal(System.Text.Encoding.UTF8.GetBytes(text), await File.ReadAllBytesAsync(file, Ct));
            }
        }
        var exported = Json.Deserialize<EditPlan>(await File.ReadAllTextAsync(renders[1].Outputs["editplan"], Ct));
        Assert.False(exported.Audio.SfxEnabled);
        Assert.False(Rt.Store.Get<EditPlan>(Kinds.EditPlan, "ep2")!.Audio.SfxEnabled);
        var probe = await new MediaProbe(Rt.Ff).ProbeAsync(renders[0].Path, Ct);
        Assert.Equal((1080, 1920), (probe.Width, probe.Height));

        list = await ListAsync();
        Assert.Equal(started[0].Rid, list["c1"].GetProperty("final_render_id").GetString());
        Assert.Equal("done", list["c1"].GetProperty("export").GetProperty("state").GetString());
        Assert.Equal("cancelled", list["c3"].GetProperty("export").GetProperty("state").GetString());
        Assert.False(list["c3"].TryGetProperty("final_render_id", out _));
        Assert.False(list["c2"].GetProperty("approval").GetProperty("stale").GetBoolean());
    }

    [Fact]
    public async Task AT15_money_edit_invalidates_approval_final_QA_and_every_download_route()
    {
        var cache = Path.Combine(Rt.Options.ResolvedDataDir, "cache", new string('7', 16));
        Directory.CreateDirectory(cache);
        var tr = new Transcript
        {
            Provider = "fixed-at15", Duration = 130,
            Words = [new Word("amount", 75, 79, "A社は100万円、B社は500万円", 1)],
            Sentences = [new Sentence(0, 75, 79, "A社は100万円、B社は500万円", 1, 0, 0)],
        };
        await File.WriteAllTextAsync(Path.Combine(cache, "transcript_fixed.json"), Json.Serialize(tr), Ct);
        var original = Rt.Store.Get<EditPlan>(Kinds.EditPlan, "ep1")!;
        original = original with
        {
            Timeline = [new Clip { ClipId = "amount-clip", AssetId = "a1", SrcIn = 74, SrcOut = 103 }],
            Telops = [new Telop { Id = "amount", Type = TelopType.Emphasis, Start = 1, End = 3, Text = "A社100万円", Style = "Emph", SourceWordIds = ["amount"] }],
        };
        Rt.Store.Put(Kinds.EditPlan, "ep1", _project, original);
        using (var unapproved = await _http.PostAsync("/api/editplans/ep1/render", null, Ct))
        {
            Assert.Equal(HttpStatusCode.Conflict, unapproved.StatusCode);
            Assert.Equal("E-NOT-APPROVED", Code(await unapproved.Content.ReadFromJsonAsync<JsonElement>(Ct)));
        }
        using (var approved = await ApproveAsync("c1", true)) approved.EnsureSuccessStatusCode();
        string rid;
        using (var export = await ExportAsync("c1"))
        {
            Assert.Equal(HttpStatusCode.Accepted, export.StatusCode);
            rid = (await export.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("exports")[0].GetProperty("render_id").GetString()!;
        }
        var until = DateTime.UtcNow.AddMinutes(3);
        while (Q.Exports[rid].State == "queued" && DateTime.UtcNow < until) await Task.Delay(20, Ct);
        Assert.Equal("rendering", Q.Exports[rid].State);
        using (var patch = await _http.PatchAsJsonAsync("/api/editplans/ep1", new { ops = new[] { new { op = "replace_text", target = "amount", text = "A社500万円" } } }, Ct))
        {
            Assert.Equal(HttpStatusCode.Conflict, patch.StatusCode);
            Assert.Equal("E-PLAN-STALE", Code(await patch.Content.ReadFromJsonAsync<JsonElement>(Ct)));
        }
        Assert.Equal(EditPlanFingerprint.Of(original), EditPlanFingerprint.Of(Rt.Store.Get<EditPlan>(Kinds.EditPlan, "ep1")!));
        using (var transcriptPatch = await _http.PatchAsJsonAsync("/api/assets/a1/transcript",
            new { edits = new[] { new { word_id = "w1", text = "訂正" } } }, Ct))
        {
            Assert.Equal(HttpStatusCode.Conflict, transcriptPatch.StatusCode);
            Assert.Equal("E-PLAN-STALE", Code(await transcriptPatch.Content.ReadFromJsonAsync<JsonElement>(Ct)));
        }
        while (Q.Exports[rid].State is "queued" or "rendering" && DateTime.UtcNow < until) await Task.Delay(200, Ct);
        Assert.True(Q.Exports[rid].State == "done", Q.Exports[rid].Message);
        var final = Rt.Store.Get<Render>(Kinds.Render, rid)!;
        Assert.Equal(EditPlanFingerprint.Of(original), final.PlanHash);
        Assert.All(final.Qa.Where(q => q.Hard), q => Assert.Equal(QaStatus.Pass, q.Status));
        using (var download = await _http.GetAsync($"/api/renders/{rid}/files/mp4", Ct)) Assert.Equal(HttpStatusCode.OK, download.StatusCode);

        using (var patch = await _http.PatchAsJsonAsync("/api/editplans/ep1", new { ops = new[] { new { op = "replace_text", target = "amount", text = "A社500万円" } } }, Ct))
        {
            patch.EnsureSuccessStatusCode();
            var body = await patch.Content.ReadFromJsonAsync<JsonElement>(Ct);
            Assert.NotEqual(final.PlanHash, body.GetProperty("plan_hash").GetString());
            Assert.True(body.GetProperty("approval").GetProperty("stale").GetBoolean());
            Assert.True(body.GetProperty("qa_stale").GetBoolean());
            Assert.True(body.GetProperty("final_render_stale").GetBoolean());
            Assert.Equal("fail", body.GetProperty("qa").EnumerateArray().Single(q => q.GetProperty("check_id").GetString() == "H-11").GetProperty("status").GetString());
        }
        var status = await _http.GetFromJsonAsync<JsonElement>($"/api/renders/{rid}", Ct);
        Assert.Equal("stale", status.GetProperty("state").GetString());
        Assert.True(status.GetProperty("qa_stale").GetBoolean());
        foreach (var path in final.Outputs.Keys.Select(k => $"/api/renders/{rid}/files/{k}").Append($"/api/media/{rid}"))
        {
            using var download = await _http.GetAsync(path, Ct);
            Assert.Equal(HttpStatusCode.Conflict, download.StatusCode);
            Assert.Equal("E-PLAN-STALE", Code(await download.Content.ReadFromJsonAsync<JsonElement>(Ct)));
        }
        using (var open = await _http.PostAsync($"/api/renders/{rid}/open-folder", null, Ct)) Assert.Equal(HttpStatusCode.Conflict, open.StatusCode);
        using (var direct = await _http.PostAsync("/api/editplans/ep1/render", null, Ct))
            Assert.Equal("E-PLAN-STALE", Code(await direct.Content.ReadFromJsonAsync<JsonElement>(Ct)));
        using (var batch = await ExportAsync("c1"))
            Assert.Equal("E-PLAN-STALE", Code(await batch.Content.ReadFromJsonAsync<JsonElement>(Ct)));
        Assert.Single(Q.Exports);
        var list = await ListAsync();
        Assert.True(list["c1"].GetProperty("final_render_stale").GetBoolean());
        Assert.False(list["c1"].TryGetProperty("final_render_id", out _));
        Assert.True(list["c1"].GetProperty("approval").GetProperty("stale").GetBoolean());
    }

    [Fact]
    public async Task AT15_out_of_band_plan_change_during_render_is_not_published()
    {
        using (var approved = await ApproveAsync("c1", true)) approved.EnsureSuccessStatusCode();
        string rid;
        using (var export = await ExportAsync("c1"))
            rid = (await export.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("exports")[0].GetProperty("render_id").GetString()!;
        var until = DateTime.UtcNow.AddMinutes(3);
        while ((Q.Exports[rid].State == "queued" || Q.Exports[rid].Progress < 0.1) && DateTime.UtcNow < until) await Task.Delay(20, Ct);
        Assert.Equal("rendering", Q.Exports[rid].State);
        var plan = Rt.Store.Get<EditPlan>(Kinds.EditPlan, "ep1")!;
        Rt.Store.Put(Kinds.EditPlan, "ep1", _project, PlanEditor.Apply(plan, [new PlanOp("set_sfx", Enabled: false)]));
        while (Q.Exports[rid].State is "queued" or "rendering" && DateTime.UtcNow < until) await Task.Delay(200, Ct);
        Assert.Equal("failed", Q.Exports[rid].State);
        Assert.Equal("E-PLAN-STALE", Q.Exports[rid].ErrorCode);
        Assert.Null(Rt.Store.Get<Render>(Kinds.Render, rid));
        var staleProject = Rt.Store.Get<Project>(Kinds.Project, _project)!;
        var staleFolder = PipelineRunner.ExportDirectory(staleProject, Rt.Presets[plan.Preset.Id]);
        Assert.Empty(Directory.Exists(staleFolder) ? Directory.GetFiles(staleFolder, "*.mp4") : []);
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(Rt.Store.Get<Project>(Kinds.Project, _project)!.Directory, "rejected"), "*.mp4", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task AT14_API_rejects_ten_seconds_before_queueing_or_ASR()
    {
        var asset = Rt.Store.Get<SourceAsset>(Kinds.Asset, "a1")!;
        Rt.Store.Put(Kinds.Asset, asset.Id, _project, asset with { Media = asset.Media with { Duration = 10 } });
        using var request = await _http.PostAsJsonAsync($"/api/projects/{_project}/jobs", new { preset_ids = new[] { "P4" }, options = new { bgm = "none" } }, Ct);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, request.StatusCode);
        var body = await request.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("E-SOL-INFEASIBLE", Code(body));
        Assert.Equal("素材がP4の尺の下限（25秒）より短い", body.GetProperty("error").GetProperty("message").GetString());
        Assert.Equal([JobId], Rt.Store.Ids(Kinds.Job, _project));
    }

    [Fact]
    public async Task Current_final_is_not_labeled_stale_because_an_older_export_is_stale()
    {
        var plan = Rt.Store.Get<EditPlan>(Kinds.EditPlan, "ep1")!;
        var hash = EditPlanFingerprint.Of(plan);
        var old = new Render { Id = "old", EditplanId = plan.EditplanId, Kind = "final", Path = "unused.mp4", PlanHash = "old" };
        Rt.Store.Put(Kinds.Render, old.Id, plan.EditplanId, old);
        var current = old with
        {
            Id = "current", PlanHash = hash,
            Qa = new[] { "H-01", "H-05", "H-06", "H-07", "H-08", "H-09", "H-11" }
                .Select(id => new QaResult(id, QaStatus.Pass, "0", "0", "fixture") { PlanHash = hash, Stage = "plan" })
                .Concat(new[] { "H-01", "H-02", "H-03", "H-04", "H-05" }
                    .Select(id => new QaResult(id, QaStatus.Pass, "0", "0", "fixture") { PlanHash = hash, Stage = "final" })).ToList(),
        };
        Rt.Store.Put(Kinds.Render, current.Id, plan.EditplanId, current);
        var list = await ListAsync();
        Assert.False(list["c1"].GetProperty("final_render_stale").GetBoolean());
        Assert.Equal("current", list["c1"].GetProperty("final_render_id").GetString());
        var view = await _http.GetFromJsonAsync<JsonElement>("/api/editplans/ep1", Ct);
        Assert.False(view.GetProperty("final_render_stale").GetBoolean());
        using var download = await _http.GetAsync("/api/renders/old/files/mp4", Ct);
        Assert.Equal(HttpStatusCode.Conflict, download.StatusCode);
    }

    [Fact]
    public async Task Transcript_edits_invalidate_all_plans_sharing_the_cache_including_other_projects()
    {
        var asset = Rt.Store.Get<SourceAsset>(Kinds.Asset, "a1")!;
        var shared = asset with { Id = "shared", ProjectId = "other-project" };
        Rt.Store.Put(Kinds.Asset, shared.Id, shared.ProjectId, shared);
        var other = Rt.Store.Get<EditPlan>(Kinds.EditPlan, "ep1")! with
        {
            EditplanId = "ep-other", ProjectId = shared.ProjectId, Audio = new AudioSpec { Master = shared.Id },
        };
        Rt.Store.Put(Kinds.EditPlan, other.EditplanId, other.ProjectId, other);
        var dir = Path.Combine(Rt.Options.ResolvedDataDir, "cache", asset.Sha256[..16]);
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, "transcript_acceptance.json"), Json.Serialize(Fixtures.Talk), Ct);
        using (var approved = await ApproveAsync("c1", true)) approved.EnsureSuccessStatusCode();
        var before = Rt.Store.List<EditPlan>(Kinds.EditPlan).ToDictionary(p => p.EditplanId, EditPlanFingerprint.Of);
        using var response = await _http.PatchAsJsonAsync("/api/assets/a1/transcript",
            new { edits = new[] { new { word_id = Fixtures.Talk.Words[0].Id, text = "訂正" } } }, Ct);
        response.EnsureSuccessStatusCode();
        foreach (var plan in Rt.Store.List<EditPlan>(Kinds.EditPlan))
            Assert.NotEqual(before[plan.EditplanId], EditPlanFingerprint.Of(plan));
        Assert.Equal("訂正", Rt.CreateRunner().LoadTranscript(shared).Words[0].Text);
        var list = await ListAsync();
        Assert.True(list["c1"].GetProperty("approval").GetProperty("stale").GetBoolean());
    }

    [Fact]
    public void Fingerprint_changes_with_any_edit_and_is_stable_across_storage()
    {
        var plan = new EditPlan { EditplanId = "ep", ProjectId = "p", Preset = Fixtures.Presets["P4"].Ref, Timeline = [], Audio = new AudioSpec { Master = "a" } };
        var reloaded = Json.Deserialize<EditPlan>(Json.Serialize(plan));
        Assert.Equal(EditPlanFingerprint.Of(plan), EditPlanFingerprint.Of(reloaded));
        Assert.NotEqual(EditPlanFingerprint.Of(plan), EditPlanFingerprint.Of(plan with { Audio = plan.Audio with { SfxEnabled = false } }));
    }

    [Fact]
    public async Task Preview_keeps_rendering_and_is_saved_after_the_page_that_asked_for_it_is_closed()
    {
        using (var closed = new CancellationTokenSource(TimeSpan.FromMilliseconds(400)))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _http.PostAsync("/api/editplans/ep2/preview", null, closed.Token));
        var activity = await _http.GetFromJsonAsync<JsonElement>("/api/activity", Ct);
        Assert.Contains(activity.GetProperty("items").EnumerateArray(), i => i.GetProperty("kind").GetString() == "preview" && i.GetProperty("project_id").GetString() == _project);
        Assert.True(activity.GetProperty("busy").GetInt32() >= 1);
        var until = DateTime.UtcNow.AddMinutes(3);
        while (Rt.Store.Get<Candidate>(Kinds.Candidate, "c2")!.PreviewRenderId == null && DateTime.UtcNow < until) await Task.Delay(200, Ct);
        var rid = Rt.Store.Get<Candidate>(Kinds.Candidate, "c2")!.PreviewRenderId;
        Assert.NotNull(rid);
        Assert.True(File.Exists(Rt.Store.Get<Render>(Kinds.Render, rid)!.Path));
        // a page opened later sees nothing running any more
        until = DateTime.UtcNow.AddSeconds(5);
        while ((await _http.GetFromJsonAsync<JsonElement>("/api/activity", Ct)).GetProperty("busy").GetInt32() > 0 && DateTime.UtcNow < until) await Task.Delay(100, Ct);
        Assert.Equal(0, (await _http.GetFromJsonAsync<JsonElement>("/api/activity", Ct)).GetProperty("busy").GetInt32());
    }

    [Fact]
    public async Task Export_queued_when_the_app_stopped_resumes_on_the_next_start()
    {
        using (var approved = await ApproveAsync("c1", true)) approved.EnsureSuccessStatusCode();
        var plan = Rt.Store.Get<EditPlan>(Kinds.EditPlan, "ep1")!;
        Rt.Store.Put(Kinds.ExportQueue, "r_resume", _project, new QueuedExport("r_resume", plan, 1, null, DateTimeOffset.UtcNow.AddMinutes(-1)));
        Rt.Store.Put(Kinds.ExportQueue, "r_gone", _project, new QueuedExport("r_gone", plan with { EditplanId = "ep_gone" }, 2, null, DateTimeOffset.UtcNow));
        // a run killed in the middle (no handler ran) left its files; another video in the same folder must stay
        var folder = Path.Combine(_root, "projects", "killed");
        Directory.CreateDirectory(folder);
        string[] leftovers = ["appr_P4_1_20261201-000000.mp4", "appr_P4_1_20261201-000000.mp4.part.mp4", "appr_P4_1_20261201-000000.srt", "appr_P4_1_20261201-000000_thumb1.png"];
        foreach (var name in leftovers.Append("appr_P4_1_20261201-000000-other.mp4")) await File.WriteAllBytesAsync(Path.Combine(folder, name), [0], Ct);
        Rt.Store.Put(Kinds.ExportQueue, "r_resume", _project, Rt.Store.Get<QueuedExport>(Kinds.ExportQueue, "r_resume")! with { OutputPath = Path.Combine(folder, leftovers[0]) });
        var store = Rt.Store;
        _http.Dispose();
        await _app.DisposeAsync();
        store.Dispose();

        StartApp();
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!Q.Exports.ContainsKey("r_resume") && DateTime.UtcNow < until) await Task.Delay(50, Ct);
        Assert.True(Q.Exports.ContainsKey("r_resume"));
        Assert.False(Q.Exports.ContainsKey("r_gone"));
        Assert.Null(Rt.Store.Get<QueuedExport>(Kinds.ExportQueue, "r_gone"));
        until = DateTime.UtcNow.AddMinutes(3);
        while (Q.Exports["r_resume"].State is "queued" or "rendering" && DateTime.UtcNow < until) await Task.Delay(200, Ct);
        Assert.True(Q.Exports["r_resume"].State == "done", Q.Exports["r_resume"].Message);
        Assert.NotNull(Rt.Store.Get<Render>(Kinds.Render, "r_resume"));
        Assert.Null(Rt.Store.Get<QueuedExport>(Kinds.ExportQueue, "r_resume"));
        Assert.Equal(["appr_P4_1_20261201-000000-other.mp4"], Directory.GetFiles(folder).Select(Path.GetFileName));
    }

    Render Staged(string renderId, string planId)
    {
        var project = Rt.Store.Get<Project>(Kinds.Project, _project)!;
        var dir = PipelineRunner.StagingDirectory(project, renderId);
        Directory.CreateDirectory(dir);
        var mp4 = Path.Combine(dir, "export.mp4"); var srt = Path.Combine(dir, "export.srt"); var thumb = Path.Combine(dir, "export_thumb1.png");
        foreach (var f in new[] { mp4, srt, thumb }) File.WriteAllText(f, renderId);
        return new Render
        {
            Id = renderId, EditplanId = planId, Kind = "final", Path = mp4, PlanHash = EditPlanFingerprint.Of(Rt.Store.Get<EditPlan>(Kinds.EditPlan, planId)!),
            Outputs = new() { ["mp4"] = mp4, ["srt"] = srt, ["thumb1"] = thumb }, Commands = [$"ffmpeg -i x {mp4}"],
        };
    }

    [Fact]
    public async Task A_full_drive_refuses_generation_and_exports_up_front_with_the_space_needed()
    {
        using (var approved = await ApproveAsync("c1", true)) approved.EnsureSuccessStatusCode();
        var asked = new List<string>();
        Rt.FreeSpace = folder => { asked.Add(folder); return 100L << 20; };
        foreach (var call in new Func<Task<HttpResponseMessage>>[]
        {
            () => _http.PostAsync("/api/editplans/ep1/render", null, Ct),
            () => ExportAsync("c1"),
            () => _http.PostAsJsonAsync($"/api/projects/{_project}/jobs", new { preset_ids = new[] { "P4" }, options = new { bgm = "none" } }, Ct),
        })
        {
            using var r = await call();
            var body = await r.Content.ReadFromJsonAsync<JsonElement>(Ct);
            Assert.Equal((HttpStatusCode)507, r.StatusCode);
            Assert.Equal("E-DISK-SPACE", Code(body));
            Assert.Contains("1.", body.GetProperty("error").GetProperty("message").GetString());
        }
        Assert.Empty(Q.Exports);
        Assert.DoesNotContain(Rt.Store.List<Job>(Kinds.Job, _project), j => j.Id != JobId);
        var project = Rt.Store.Get<Project>(Kinds.Project, _project)!;
        Assert.Equal([project.Directory, project.Directory, Rt.Options.ResolvedDataDir], asked);

        Rt.FreeSpace = _ => 1L << 40;
        using var ok = await ExportAsync("c1");
        Assert.Equal(HttpStatusCode.Accepted, ok.StatusCode);
    }

    [Fact]
    public async Task A_preview_of_content_edited_meanwhile_never_becomes_the_candidates_preview()
    {
        var plan = Rt.Store.Get<EditPlan>(Kinds.EditPlan, "ep1")!;
        var call = _http.PostAsync("/api/editplans/ep1/preview", null, Ct);
        var until = DateTime.UtcNow.AddSeconds(60);
        while (!Q.Previews.ContainsKey("ep1") && !call.IsCompleted && DateTime.UtcNow < until) await Task.Delay(10, Ct);
        Assert.False(call.IsCompleted);
        Rt.Store.Put(Kinds.EditPlan, "ep1", _project, plan with { Provenance = plan.Provenance with { JobId = JobId + "_edited" } });
        using var r = await call;
        r.EnsureSuccessStatusCode();
        Assert.Null(Rt.Store.Get<Candidate>(Kinds.Candidate, "c1")!.PreviewRenderId);
    }

    [Fact]
    public void Preview_progress_of_older_content_neither_hides_nor_clears_the_newer_render()
    {
        Q.ReportPreview("ep_x", "old", 0, "a", start: true);
        Q.ReportPreview("ep_x", "new", 0, "b", start: true);
        Q.ReportPreview("ep_x", "old", 0.9, "a");
        Assert.Equal("b", Q.Previews["ep_x"].Step);
        Q.EndPreview("ep_x", "old");
        Assert.True(Q.Previews["ep_x"].Running);
        Q.EndPreview("ep_x", "new");
        Assert.False(Q.Previews.ContainsKey("ep_x"));
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("操作のコツ", "_操作のコツ")]
    public void Two_exports_with_the_same_name_keep_both_files_and_record_and_dequeue_together(string? title, string suffix)
    {
        var runner = Rt.CreateRunner();
        var plan = Rt.Store.Get<EditPlan>(Kinds.EditPlan, "ep1")!;
        Rt.Store.Put(Kinds.ExportQueue, "r_same1", _project, new QueuedExport("r_same1", plan, 1, null, DateTimeOffset.UtcNow));
        // the name carries the time to the second only: a second export within the same second gets the same base name
        var first = runner.CommitExport(Staged("r_same1", "ep1"), plan, "appr_P4_1_20261201-000000", null, "r_same1", title);
        var second = runner.CommitExport(Staged("r_same2", "ep1"), plan, "appr_P4_1_20261201-000000", null, fileTitle: title);

        Assert.NotEqual(first.Path, second.Path);
        Assert.EndsWith($"appr_P4_1_20261201-000000_2{suffix}.mp4", second.Path);
        Assert.Equal("r_same1", File.ReadAllText(first.Path));
        Assert.Equal("r_same2", File.ReadAllText(second.Path));
        Assert.Equal("r_same1", File.ReadAllText(first.Outputs["thumb1"]));
        Assert.EndsWith($"appr_P4_1_20261201-000000_2{suffix}_thumb1.png", second.Outputs["thumb1"]);
        Assert.Contains(second.Path, second.Commands[0]);
        Assert.Null(Rt.Store.Get<QueuedExport>(Kinds.ExportQueue, "r_same1"));
        Assert.Equal(first.Path, Rt.Store.Get<Render>(Kinds.Render, "r_same1")!.Path);
        Assert.False(Directory.Exists(PipelineRunner.StagingDirectory(Rt.Store.Get<Project>(Kinds.Project, _project)!, "r_same1")));
    }

    [Fact]
    public async Task On_start_a_recorded_export_is_published_and_a_finished_queue_entry_is_not_rendered_again()
    {
        var plan = Rt.Store.Get<EditPlan>(Kinds.EditPlan, "ep1")!;
        var project = Rt.Store.Get<Project>(Kinds.Project, _project)!;
        var folder = PipelineRunner.ExportDirectory(project, Fixtures.Presets["P4"]);
        Directory.CreateDirectory(folder);
        // stopped after the record was written but before the files were moved out of the staging folder
        var staged = Staged("r_moved", "ep1");
        var recorded = staged with
        {
            Path = Path.Combine(folder, "late.mp4"),
            Outputs = new() { ["mp4"] = Path.Combine(folder, "late.mp4"), ["srt"] = Path.Combine(folder, "late.srt"), ["thumb1"] = Path.Combine(folder, "late_thumb1.png") },
        };
        Rt.Store.Put(Kinds.Render, "r_moved", "ep1", recorded);
        // an earlier version recorded the render and was killed before removing the queue entry
        File.WriteAllText(Path.Combine(folder, "done.mp4"), "done");
        Rt.Store.Put(Kinds.Render, "r_done", "ep1", new Render { Id = "r_done", EditplanId = "ep1", Kind = "final", Path = Path.Combine(folder, "done.mp4") });
        Rt.Store.Put(Kinds.ExportQueue, "r_done", _project, new QueuedExport("r_done", plan, 1, null, DateTimeOffset.UtcNow) { OutputPath = Path.Combine(folder, "done.mp4") });
        // a staging folder nobody owns any more
        Directory.CreateDirectory(PipelineRunner.StagingDirectory(project, "r_orphan"));
        var store = Rt.Store;
        _http.Dispose();
        await _app.DisposeAsync();
        store.Dispose();

        StartApp();
        var until = DateTime.UtcNow.AddSeconds(10);
        while (Rt.Store.Get<QueuedExport>(Kinds.ExportQueue, "r_done") != null && DateTime.UtcNow < until) await Task.Delay(50, Ct);
        Assert.Null(Rt.Store.Get<QueuedExport>(Kinds.ExportQueue, "r_done"));
        Assert.False(Q.Exports.ContainsKey("r_done"));
        Assert.Equal("done", File.ReadAllText(Path.Combine(folder, "done.mp4")));
        foreach (var f in recorded.Outputs.Values) Assert.Equal("r_moved", File.ReadAllText(f));
        Assert.False(Directory.Exists(PipelineRunner.StagingDirectory(project, "r_moved")));
        Assert.False(Directory.Exists(PipelineRunner.StagingDirectory(project, "r_orphan")));
    }

    [Fact]
    public async Task Export_interrupted_after_the_video_was_encoded_leaves_no_unchecked_file_behind()
    {
        using (var approved = await ApproveAsync("c1", true)) approved.EnsureSuccessStatusCode();
        using (var started = await ExportAsync("c1")) Assert.Equal(HttpStatusCode.Accepted, started.StatusCode);
        var projects = Path.Combine(_root, "projects");
        string[] Exported() => Directory.Exists(projects)
            ? Directory.GetFiles(projects, "*", SearchOption.AllDirectories)
                .Where(f => !f.Split(Path.DirectorySeparatorChar).Any(d => d is "previews" or "rejected" or ".videocreator")).ToArray()
            : [];
        // the encoded video exists while loudness, final QA, subtitles and thumbnails are still being made — but only in the staging folder
        var staging = Path.Combine(Rt.Store.Get<Project>(Kinds.Project, _project)!.Directory, ".videocreator", "staging");
        string[] Staged() => Directory.Exists(staging) ? Directory.GetFiles(staging, "*.mp4", SearchOption.AllDirectories).Where(f => !f.EndsWith(".part.mp4", StringComparison.OrdinalIgnoreCase)).ToArray() : [];
        var until = DateTime.UtcNow.AddMinutes(3);
        while (Staged().Length == 0 && DateTime.UtcNow < until) await Task.Delay(10, Ct);
        Assert.NotEmpty(Staged());
        Assert.DoesNotContain(Exported(), f => f.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(Q.Exports.Values, e => e.State == "rendering");
        var store = Rt.Store;
        _http.Dispose();
        await _app.DisposeAsync();   // the app stops (sign-out, update restart) in the middle of the export
        store.Dispose();
        Assert.DoesNotContain(Exported(), f => f.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase));

        StartApp();
        until = DateTime.UtcNow.AddSeconds(10);
        while (Q.Exports.IsEmpty && DateTime.UtcNow < until) await Task.Delay(50, Ct);
        var resumed = Assert.Single(Q.Exports.Values);
        until = DateTime.UtcNow.AddMinutes(3);
        while (Q.Exports[resumed.RenderId].State is "queued" or "rendering" && DateTime.UtcNow < until) await Task.Delay(200, Ct);
        Assert.True(Q.Exports[resumed.RenderId].State == "done", Q.Exports[resumed.RenderId].Message);
        var render = Rt.Store.Get<Render>(Kinds.Render, resumed.RenderId)!;
        // only the finished export's own files are in the export folder: no unchecked video from the interrupted run
        var mine = render.Outputs.Values.Append(render.Path).Select(Path.GetFullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var orphans = Exported().Select(Path.GetFullPath).Where(f => !mine.Contains(f)).Select(Path.GetFileName).ToList();
        Assert.True(orphans.Count == 0, "left in the export folder: " + string.Join(", ", orphans));
        Assert.True(File.Exists(render.Path));
        Assert.Empty(Directory.Exists(staging) ? Directory.GetFileSystemEntries(staging) : []);
    }
}
