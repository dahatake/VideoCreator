using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using VideoCreator.App;
using VideoCreator.Models;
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
        Directory.Delete(_root, true);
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
