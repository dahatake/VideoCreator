using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using VideoCreator.App;
using VideoCreator.Media;
using VideoCreator.Models;
using VideoCreator.Planning;
using VideoCreator.Storage;

namespace VideoCreator.Tests;

public sealed class ProjectGenerationSettingsTests : IAsyncLifetime
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "vc-generation-settings-" + Guid.NewGuid().ToString("N"));
    WebApplicationFactory<Program> _app = null!;
    HttpClient _http = null!;
    string _id = "";

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("VideoCreator:DataDir", Path.Combine(_root, "data"));
            b.UseSetting("VideoCreator:ProjectsDir", Path.Combine(_root, "projects"));
            b.UseSetting("VideoCreator:OpenBrowser", "false");
            b.UseSetting("VideoCreator:Port", "0");
            b.UseSetting("VideoCreator:Asr:Provider", "none");
            b.UseSetting("VideoCreator:Llm:Provider", "none");
            b.UseSetting("VideoCreator:Llm:Endpoint", "");
        });
        _http = _app.CreateClient();
        // people detection runs ONNX over many frames: ~20 s alone, but over the default 100 s while the full suite loads every core
        _http.Timeout = TimeSpan.FromMinutes(5);
        _http.DefaultRequestHeaders.Add("X-VideoCreator", "1");
        using var response = await _http.PostAsJsonAsync("/api/projects", new { name = "保存設定" }, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var project = await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        _id = project.GetProperty("id").GetString()!;
    }

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        var store = _app.Services.GetRequiredService<Runtime>().Store;
        await _app.DisposeAsync();
        store.Dispose();
        await Fixtures.DeleteDirectoryAsync(_root);
    }

    [Fact]
    public async Task Generation_settings_are_saved_and_survive_reopening_the_store()
    {
        var ct = TestContext.Current.CancellationToken;
        using var response = await _http.PutAsJsonAsync($"/api/projects/{_id}/generation-settings", new
        {
            preset_id = "P3",
            preset_ids = new[] { "P3", "P9" },
            scope = "economy",
            bgm = "none",
            sfx = false,
            tsukkomi = true,
            tsukkomi_style = "telop",
            series = true,
            series_by = "minutes",
            parts = 3,
            part_minutes = 12.5,
            opening = false,
            closing = true,
            scene_cards = true,
            scene_descriptions = true,
            program_name = "  Hubらじお ",
            today_agenda = true,
            people_focus = true,
            make_engage_image = true,
            engage_image_deployment = "engage-gpt-image",
            mask_words = new[] { "秘密の語" },
        }, ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var reopened = new Store(Path.Combine(_root, "data", "videocreator.db"));
        var saved = reopened.Get<Project>(Kinds.Project, _id)!.GenerationSettings;
        Assert.Equal("P3", saved.PresetId);
        Assert.Equal(["P3", "P9"], saved.PresetIds);
        Assert.Equal("economy", saved.Scope);
        Assert.Equal("none", saved.Bgm);
        Assert.False(saved.Sfx);
        Assert.True(saved.Tsukkomi);
        Assert.Equal("telop", saved.TsukkomiStyle);
        Assert.True(saved.Series);
        Assert.Equal("minutes", saved.SeriesBy);
        Assert.Equal(3, saved.Parts);
        Assert.Equal(12.5, saved.PartMinutes);
        Assert.False(saved.Opening);
        Assert.True(saved.Closing);
        Assert.True(saved.SceneCards);
        Assert.True(saved.SceneDescriptions);
        Assert.Equal("Hubらじお", saved.ProgramName);
        Assert.True(saved.TodayAgenda);
        Assert.True(saved.PeopleFocus);
        Assert.True(saved.MakeEngageImage);
        Assert.Equal("engage-gpt-image", saved.EngageImageDeployment);
        Assert.Equal(["秘密の語"], saved.MaskWords);
    }

    [Fact]
    public async Task Speaker_assignments_persist_and_invalid_input_does_not_replace_them()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = _app.Services.GetRequiredService<Runtime>().Store;
        var asset = new SourceAsset { Id = "speaker-source", ProjectId = _id, Path = "source.mp4", Sha256 = "x", Media = Fixtures.Landscape(20) };
        store.Put(Kinds.Asset, asset.Id, _id, asset);
        var intro = new SpeakerIntroduction { Enabled = true, AssetId = asset.Id, SourceT = 2, Duration = 3,
            People = [new() { Name = "左の氏名", Title = "左の所属・肩書", Width = .5 },
                      new() { Name = "右の氏名", Title = "右の所属・肩書", X = .5, Width = .5 }] };
        using var saved = await _http.PutAsJsonAsync($"/api/projects/{_id}/generation-settings",
            new ProjectGenerationSettings { SpeakerIntroduction = intro }, VideoCreator.Json.Options, ct);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        using var reopened = new Store(Path.Combine(_root, "data", "videocreator.db"));
        Assert.Equal(VideoCreator.Json.Serialize(intro), VideoCreator.Json.Serialize(reopened.Get<Project>(Kinds.Project, _id)!.GenerationSettings.SpeakerIntroduction));
        foreach (var invalid in new[] { intro with { SourceT = 19 }, intro with { People = [intro.People[1], intro.People[0]] }, intro with { AssetId = "foreign" } })
        {
            using var response = await _http.PutAsJsonAsync($"/api/projects/{_id}/generation-settings",
                new ProjectGenerationSettings { SpeakerIntroduction = invalid }, VideoCreator.Json.Options, ct);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
            using var job = await _http.PostAsJsonAsync($"/api/projects/{_id}/jobs",
                new { preset_ids = new[] { "P4" }, options = new JobOptions { SpeakerIntroduction = invalid } }, VideoCreator.Json.Options, ct);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, job.StatusCode);
            Assert.Contains("E-SPEAKER-INTRO", await job.Content.ReadAsStringAsync(ct));
        }
        Assert.Equal(VideoCreator.Json.Serialize(intro), VideoCreator.Json.Serialize(store.Get<Project>(Kinds.Project, _id)!.GenerationSettings.SpeakerIntroduction));
    }

    [Fact]
    public async Task Speaker_scene_search_finds_later_pair_in_the_registered_video_without_changing_settings()
    {
        var ct = TestContext.Current.CancellationToken;
        var ff = Fixtures.Ff ?? throw new InvalidOperationException("FFmpeg is required");
        var source = Path.Combine(_root, "speakers.mp4");
        await ff.RunFfmpegCheckedAsync(["-v", "error", "-nostdin", "-y",
            "-f", "lavfi", "-i", "color=c=black:s=640x360:r=10:d=14",
            "-loop", "1", "-framerate", "10", "-i", Path.Combine(Fixtures.Dir, "faces", "face1.jpg"),
            "-loop", "1", "-framerate", "10", "-i", Path.Combine(Fixtures.Dir, "faces", "face2.jpg"),
            "-filter_complex", "[1:v]scale=240:300[left];[2:v]scale=240:300[right];[0:v][right]overlay=360:30:shortest=1[r];[r][left]overlay=40:30:enable='gte(t,5)':shortest=1,format=yuv420p[v]",
            "-map", "[v]", "-t", "14", "-c:v", "libx264", "-preset", "ultrafast", source], ct);
        var media = await new MediaProbe(ff).ProbeAsync(source, ct);
        var store = _app.Services.GetRequiredService<Runtime>().Store;
        var asset = new SourceAsset { Id = "speakers", ProjectId = _id, Path = Path.Combine(_root, "meeting-copy.mp4"), Sha256 = "x",
            Media = media with { Width = 320 },
            MeetingView = new() { OriginalPath = source, OriginalMedia = media, Crop = new(0, 0, 320, 360) } };
        store.Put(Kinds.Asset, asset.Id, _id, asset);
        var regions = new[] { new { x = 0d, y = 0d, width = .5, height = 1d }, new { x = .5, y = 0d, width = .5, height = 1d } };
        using var response = await _http.PostAsJsonAsync($"/api/assets/{asset.Id}/speaker-scene", new { duration = 4, regions }, ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Equal(5, result.GetProperty("time").GetDouble());
        Assert.Null(store.Get<Project>(Kinds.Project, _id)!.GenerationSettings.SpeakerIntroduction);
        using var frame = await _http.GetAsync($"/api/assets/{asset.Id}/frame?t=5&original=true", ct);
        Assert.Equal(HttpStatusCode.OK, frame.StatusCode);
        Assert.True((await frame.Content.ReadAsByteArrayAsync(ct)).Length > 0);

        var intro = new SpeakerIntroduction { Enabled = true, AssetId = asset.Id, SourceT = 5, Duration = 4,
            People = [new() { Name = "左", Title = "肩書", Width = .5 }, new() { Name = "右", Title = "肩書", X = .5, Width = .5 }] };
        using var saved = await _http.PutAsJsonAsync($"/api/projects/{_id}/generation-settings",
            new ProjectGenerationSettings { SpeakerIntroduction = intro }, VideoCreator.Json.Options, ct);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Equal(5, store.Get<Project>(Kinds.Project, _id)!.GenerationSettings.SpeakerIntroduction!.SourceT);
        var inserts = new List<Insert>();
        SpeakerIntroductionPlanner.Add(inserts, intro, [asset], [], Canvas.Landscape(), []);
        Assert.All(inserts, i => { Assert.Equal(5, i.SourceT); Assert.Equal(source, i.Path); });
        Assert.Equal(2, inserts.Count);

        using var notFound = await _http.PostAsJsonAsync("/api/assets/missing/speaker-scene", new { duration = 4, regions }, ct);
        Assert.Equal(HttpStatusCode.NotFound, notFound.StatusCode);
        using var invalid = await _http.PostAsJsonAsync($"/api/assets/{asset.Id}/speaker-scene", new { duration = 20, regions }, ct);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        using var noMatch = await _http.PostAsJsonAsync($"/api/assets/{asset.Id}/speaker-scene",
            new { duration = 4, regions = new[] { new { x = 0d, y = 0d, width = .1, height = .1 } } }, ct);
        Assert.Equal(HttpStatusCode.OK, noMatch.StatusCode);
        Assert.Equal(JsonValueKind.Null, (await noMatch.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("time").ValueKind);
        Assert.Equal(5, store.Get<Project>(Kinds.Project, _id)!.GenerationSettings.SpeakerIntroduction!.SourceT);
    }

    [Fact]
    public async Task Speaker_regions_isolate_three_faces_including_two_close_small_faces_on_the_right()
    {
        var ct = TestContext.Current.CancellationToken;
        var ff = Fixtures.Ff ?? throw new InvalidOperationException("FFmpeg is required");
        var source = Path.Combine(_root, "three-speakers.mp4");
        await ff.RunFfmpegCheckedAsync(["-v", "error", "-nostdin", "-y",
            "-f", "lavfi", "-i", "color=c=black:s=1280x720:r=5:d=5",
            "-i", Path.Combine(Fixtures.Dir, "faces", "face1.jpg"),
            "-i", Path.Combine(Fixtures.Dir, "faces", "face2.jpg"),
            "-i", Path.Combine(Fixtures.Dir, "faces", "face3.jpg"),
            "-filter_complex", "[1:v]scale=220:270[l];[2:v]scale=95:128[m];[3:v]scale=102:128[r];" +
                "[0:v][l]overlay=170:195:enable='gte(t,1)'[a];[a][m]overlay=840:205:enable='gte(t,1)'[b];[b][r]overlay=1000:201:enable='gte(t,1)'[v]",
            "-map", "[v]", "-c:v", "libx264", "-preset", "ultrafast", source], ct);
        var media = await new MediaProbe(ff).ProbeAsync(source, ct);
        var rt = _app.Services.GetRequiredService<Runtime>();
        var asset = new SourceAsset { Id = "three-speakers", ProjectId = _id, Path = Path.Combine(_root, "meeting-copy.mp4"), Sha256 = "x",
            Media = media with { Width = 640 },
            MeetingView = new() { OriginalPath = source, OriginalMedia = media, Crop = new(0, 0, 640, 720) } };
        rt.Store.Put(Kinds.Asset, asset.Id, _id, asset);
        string url = $"/api/assets/{asset.Id}/speaker-regions";

        using var response = await _http.GetAsync(url + "?t=1", ct);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(ct));
        var result = await response.Content.ReadFromJsonAsync<Api.SpeakerRegionsResponse>(VideoCreator.Json.Options, ct);
        var centers = new[] { (X: .22, Y: .40), (X: .69, Y: .36), (X: .82, Y: .35) };
        var regions = Assert.IsType<Api.SpeakerRegionsResponse>(result).Regions;
        Assert.Equal(centers.Length, regions.Count);
        bool Contains(Api.SpeakerSceneRegion r, (double X, double Y) p) =>
            p.X >= r.X && p.X <= r.X + r.Width && p.Y >= r.Y && p.Y <= r.Y + r.Height;
        for (int i = 0; i < regions.Count; i++)
            Assert.Equal(new[] { centers[i] }, centers.Where(p => Contains(regions[i], p)));
        Assert.True((await rt.Faces.DetectAtAsync(source, 1, ct)).Count < 3, "The fixture must exercise the zoomed views.");

        var intro = new SpeakerIntroduction { Enabled = true, AssetId = asset.Id, SourceT = 1, Duration = 2,
            People = regions.Select((r, i) => new SpeakerPortrait { Name = $"Person {i + 1}", Title = "Speaker",
                X = r.X, Y = r.Y, Width = r.Width, Height = r.Height }).ToList() };
        var inserts = new List<Insert>();
        SpeakerIntroductionPlanner.Add(inserts, intro, [asset], [], Canvas.Landscape(), []);
        Assert.Equal(centers.Length, inserts.Count);
        for (int i = 0; i < inserts.Count; i++)
        {
            var crop = Assert.IsType<PixelRect>(inserts[i].SpeakerCrop);
            Assert.InRange(centers[i].X * media.Width, crop.X, crop.X + crop.W);
            Assert.InRange(centers[i].Y * media.Height, crop.Y, crop.Y + crop.H);
        }

        using var scene = await _http.PostAsJsonAsync($"/api/assets/{asset.Id}/speaker-scene", new { duration = 2, regions }, ct);
        Assert.True(scene.IsSuccessStatusCode, await scene.Content.ReadAsStringAsync(ct));
        Assert.Equal(3, (await scene.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("time").GetDouble());
        Assert.Null(rt.Store.Get<Project>(Kinds.Project, _id)!.GenerationSettings.SpeakerIntroduction);

        using var noFaces = await _http.GetAsync(url + "?t=0", ct);
        Assert.Equal(HttpStatusCode.OK, noFaces.StatusCode);
        Assert.Empty((await noFaces.Content.ReadFromJsonAsync<Api.SpeakerRegionsResponse>(VideoCreator.Json.Options, ct))!.Regions);
        using var invalid = await _http.GetAsync(url + "?t=5", ct);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
    }

    [Fact]
    public async Task Speaker_scene_search_finds_people_at_the_end_of_a_low_frame_rate_video()
    {
        var ct = TestContext.Current.CancellationToken;
        var ff = Fixtures.Ff ?? throw new InvalidOperationException("FFmpeg is required");
        var source = Path.Combine(_root, "low-fps-speakers.mp4");
        await ff.RunFfmpegCheckedAsync(["-v", "error", "-nostdin", "-y",
            "-f", "lavfi", "-i", "color=c=black:s=640x360:r=1:d=14",
            "-loop", "1", "-framerate", "1", "-i", Path.Combine(Fixtures.Dir, "faces", "face1.jpg"),
            "-loop", "1", "-framerate", "1", "-i", Path.Combine(Fixtures.Dir, "faces", "face2.jpg"),
            "-filter_complex", "[1:v]scale=240:300[left];[2:v]scale=240:300[right];[0:v][right]overlay=360:30:enable='gte(t,10)':shortest=1[r];[r][left]overlay=40:30:enable='gte(t,10)':shortest=1,format=yuv420p[v]",
            "-map", "[v]", "-t", "14", "-c:v", "libx264", "-preset", "ultrafast", source], ct);
        var media = await new MediaProbe(ff).ProbeAsync(source, ct);
        Assert.Equal(1, media.Fps);
        var asset = new SourceAsset { Id = "slow-speakers", ProjectId = _id, Path = source, Sha256 = "x", Media = media };
        _app.Services.GetRequiredService<Runtime>().Store.Put(Kinds.Asset, asset.Id, _id, asset);
        var regions = new[] { new { x = 0d, y = 0d, width = .5, height = 1d }, new { x = .5, y = 0d, width = .5, height = 1d } };
        using var response = await _http.PostAsJsonAsync($"/api/assets/{asset.Id}/speaker-scene", new { duration = 4, regions }, ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(10, (await response.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("time").GetDouble());
    }

    [Fact]
    public async Task Speaker_people_detection_finds_three_small_people_the_whole_frame_detector_misses()
    {
        var ct = TestContext.Current.CancellationToken;
        var ff = Fixtures.Ff ?? throw new InvalidOperationException("FFmpeg is required");
        var source = Path.Combine(_root, "three-speakers.mp4");
        // a wide 1080p shot: one person on the left (seated from 5 s) and two sitting close together on the right
        await ff.RunFfmpegCheckedAsync(["-v", "error", "-nostdin", "-y",
            "-f", "lavfi", "-i", "color=c=0x404040:s=1920x1080:r=10:d=14",
            "-loop", "1", "-framerate", "10", "-i", Path.Combine(Fixtures.Dir, "faces", "face1.jpg"),
            "-loop", "1", "-framerate", "10", "-i", Path.Combine(Fixtures.Dir, "faces", "face2.jpg"),
            "-filter_complex", "[1:v]scale=150:187,split[a][c];[2:v]scale=150:187[b];[0:v][a]overlay=480:300:enable='gte(t,5)'[x];[x][b]overlay=1260:310[y];[y][c]overlay=1560:300:shortest=1,format=yuv420p[v]",
            "-map", "[v]", "-t", "14", "-c:v", "libx264", "-preset", "ultrafast", source], ct);
        var media = await new MediaProbe(ff).ProbeAsync(source, ct);
        var runtime = _app.Services.GetRequiredService<Runtime>();
        Assert.True((await runtime.Faces.DetectAtAsync(source, 6, ct)).Count < 3);
        var asset = new SourceAsset { Id = "three-speakers", ProjectId = _id, Path = source, Sha256 = "x", Media = media };
        runtime.Store.Put(Kinds.Asset, asset.Id, _id, asset);

        using var response = await _http.PostAsJsonAsync($"/api/assets/{asset.Id}/speaker-people", new { duration = 4, time = 0 }, ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Equal(3, result.GetProperty("cast").GetInt32());
        Assert.InRange(result.GetProperty("time").GetDouble(), 5, 10);
        var people = result.GetProperty("people").EnumerateArray()
            .Select(p => (X: p.GetProperty("x").GetDouble(), W: p.GetProperty("width").GetDouble())).ToList();
        Assert.Equal(3, people.Count);
        foreach (var (person, faceCenter) in people.Zip(new[] { 555 / 1920d, 1335 / 1920d, 1635 / 1920d }))
            Assert.InRange(faceCenter, person.X, person.X + person.W);
        Assert.True(people[0].X + people[0].W <= people[1].X && people[1].X + people[1].W <= people[2].X);
        Assert.Null(runtime.Store.Get<Project>(Kinds.Project, _id)!.GenerationSettings.SpeakerIntroduction);

        using var notFound = await _http.PostAsJsonAsync("/api/assets/missing/speaker-people", new { duration = 4 }, ct);
        Assert.Equal(HttpStatusCode.NotFound, notFound.StatusCode);
        using var invalid = await _http.PostAsJsonAsync($"/api/assets/{asset.Id}/speaker-people", new { duration = 20 }, ct);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
    }

    [Fact]
    public async Task Invalid_pattern_lists_are_rejected_without_overwriting_saved_settings()
    {
        var ct = TestContext.Current.CancellationToken;
        using var valid = await _http.PutAsJsonAsync($"/api/projects/{_id}/generation-settings", new { preset_id = "P4", preset_ids = new[] { "P4", "P6" } }, ct);
        Assert.Equal(HttpStatusCode.OK, valid.StatusCode);
        foreach (var ids in new[] { new[] { "P4", "P12" }, new[] { "P4", "P4" }, new[] { "P4", "missing" } })
        {
            using var invalid = await _http.PutAsJsonAsync($"/api/projects/{_id}/generation-settings", new { preset_id = "P4", preset_ids = ids }, ct);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        }
        Assert.Equal(["P4", "P6"], _app.Services.GetRequiredService<Runtime>().Store.Get<Project>(Kinds.Project, _id)!.GenerationSettings.PresetIds);
    }

    [Fact]
    public async Task Invalid_generation_settings_are_rejected_without_overwriting_saved_settings()
    {
        using var response = await _http.PutAsJsonAsync($"/api/projects/{_id}/generation-settings", new
        {
            preset_id = "P4",
            scope = "invalid",
            series_by = "parts",
        }, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var project = _app.Services.GetRequiredService<Runtime>().Store.Get<Project>(Kinds.Project, _id);
        Assert.Equal("P4", project!.GenerationSettings.PresetId);
        Assert.Equal("balanced", project.GenerationSettings.Scope);
        Assert.False(project.GenerationSettings.SceneDescriptions);
        Assert.False(VideoCreator.Json.Deserialize<JobOptions>("{}").SceneDescriptions);
        Assert.False(project.GenerationSettings.MakeEngageImage);
        Assert.False(VideoCreator.Json.Deserialize<JobOptions>("{}").MakeEngageImage);
        using var tooLong = await _http.PutAsJsonAsync($"/api/projects/{_id}/generation-settings",
            new { preset_id = "P4", program_name = new string('名', JobOptions.MaxProgramName + 1) }, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, tooLong.StatusCode);
        Assert.Equal("", VideoCreator.Json.Deserialize<ProjectGenerationSettings>("{}").ProgramName);
    }

    [Theory]
    [InlineData("")]
    [InlineData("gpt-image")]
    public async Task Image_generation_requires_a_connection_and_deployment_and_opt_out_skips_both(string deployment)
    {
        var ct = TestContext.Current.CancellationToken;
        using var enabled = await _http.PostAsJsonAsync($"/api/projects/{_id}/jobs",
            new { preset_ids = new[] { "P4" }, options = new { make_engage_image = true, engage_image_deployment = deployment } }, ct);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, enabled.StatusCode);
        var error = await enabled.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Equal("E-IMAGE-CONFIG", error.GetProperty("error").GetProperty("code").GetString());
        using var disabled = await _http.PostAsJsonAsync($"/api/projects/{_id}/jobs",
            new { preset_ids = new[] { "P4" }, options = new { make_engage_image = false } }, ct);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, disabled.StatusCode);
        error = await disabled.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Equal("E-ING-UNSUPPORTED", error.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public void Existing_project_documents_use_default_generation_settings()
    {
        var project = VideoCreator.Json.Deserialize<Project>("""
            {"id":"p_legacy","name":"以前のプロジェクト","directory":"C:\\Videos\\legacy"}
            """);

        Assert.Equal("P4", project.GenerationSettings.PresetId);
        Assert.Equal("balanced", project.GenerationSettings.Scope);
    }
}
