using VideoCreator.App;
using VideoCreator.Models;
using VideoCreator.Pipeline;
using VideoCreator.Storage;

namespace VideoCreator.Tests;

/// <summary>Project rename: shared name validation and that only the display name changes.</summary>
public class ProjectNameTests
{
    [Theory]
    [InlineData("  配信まとめ  ", "配信まとめ")]
    [InlineData("ｶﾞ", "ｶﾞ")]
    [InlineData("e\u0301", "\u00e9")]   // NFC
    public void Valid_names_are_trimmed_and_normalized(string raw, string expected)
    {
        Assert.Null(Api.ValidateProjectName(raw, out var name));
        Assert.Equal(expected, name);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a\nb")]
    [InlineData("a\tb")]
    public void Empty_or_control_characters_are_rejected(string? raw) =>
        Assert.NotNull(Api.ValidateProjectName(raw, out _));

    [Fact]
    public void Length_limit_counts_characters_not_utf16_units()
    {
        Assert.Null(Api.ValidateProjectName(new string('あ', 80), out _));
        Assert.NotNull(Api.ValidateProjectName(new string('あ', 81), out _));
        Assert.Null(Api.ValidateProjectName(string.Concat(Enumerable.Repeat("😀", 80)), out _));
        Assert.NotNull(Api.ValidateProjectName(string.Concat(Enumerable.Repeat("😀", 81)), out _));
    }

    [Fact]
    public void Export_title_uses_the_current_parts_content_and_is_safe_for_a_filename()
    {
        var plan = new EditPlan
        {
            EditplanId = "e", ProjectId = "p", Preset = new("P4", "1"), Audio = new AudioSpec { Master = "a" },
            Series = new() { Label = "前編", Body = new(10, 20), SeriesTitle = "全体の見出し", Chapters = [new(0, "確認: 保存/操作? 社外秘")] },
            Timeline = [new() { ClipId = "teaser", AssetId = "a", SrcIn = 0, SrcOut = 5, Role = "teaser" },
                new() { ClipId = "body", AssetId = "a", SrcIn = 10, SrcOut = 20 }],
        };
        var tr = new Transcript { Provider = "fixture", Words = [new("w1", 1, 2, "Microsoft", 0), new("w2", 12, 13, "保存操作", 0)] };
        var candidate = new Candidate { Id = "c", Segments = [new(10, 20)], Headline = "全体の見出し" };
        Assert.Equal("確認 保存 操作 ●●●", PipelineRunner.ExportTitle(plan, candidate, tr, ["Microsoft の話"], ["社外秘"], []));
        Assert.Equal("保存操作", PipelineRunner.ExportTitle(plan, candidate, tr, ["Microsoft の話", "保存操作"], [], []));
        var longTitle = new string('詳', 39);
        Assert.Equal(longTitle, PipelineRunner.ExportTitle(plan with { Series = null }, candidate with { Headline = longTitle + "😀題" }, tr, [], [], []));
    }

    [Fact]
    public void Rename_keeps_directory_and_new_exports_use_the_new_name()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vc-name-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            using var store = new Store(Path.Combine(dir, "db.sqlite"));
            var p = new Project { Id = "p_1", Name = "旧名", Directory = Path.Combine(dir, "旧名_1") };
            store.Put(Kinds.Project, p.Id, null, p);
            store.Put(Kinds.Project, p.Id, null, store.Get<Project>(Kinds.Project, p.Id)! with { Name = "新名/../x" });

            var got = store.Get<Project>(Kinds.Project, p.Id)!;
            Assert.Equal("新名/../x", got.Name);
            Assert.Equal(p.Directory, got.Directory);
            Assert.Equal(p.CreatedAt, got.CreatedAt);
            Assert.Single(store.List<Project>(Kinds.Project));

            var plan = new EditPlan { EditplanId = "e", ProjectId = p.Id, Preset = Fixtures.Presets["P4"].Ref, Audio = new AudioSpec { Master = "a1" } };
            var baseName = ExportFileName.Stem(ExportFileName.Default, got, plan, "動画の概要");
            Assert.Equal("Episode 000 新名_.._x 01編 - 動画の概要", baseName);
            Assert.DoesNotContain(Path.DirectorySeparatorChar, baseName);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void Export_template_keeps_the_whole_project_name_and_uses_the_current_parts_summary()
    {
        var project = new Project { Id = "p", Directory = ".", Name = "Episode 7 配信 - プロジェクト名" };
        var plan = new EditPlan
        {
            EditplanId = "e", ProjectId = project.Id, Preset = new("P4", "1"), Audio = new AudioSpec { Master = "a" },
            Series = new() { Label = "中編", Part = 2, Body = new(10, 20), SeriesTitle = "別のシリーズ名" },
        };
        Assert.Equal("Episode 007 配信 - プロジェクト名 02編 - 実際の概要",
            ExportFileName.Stem(ExportFileName.Default, project, plan, "実際の概要"));
        Assert.Equal("Episode 7 配信 - プロジェクト名", ExportFileName.Stem("{main_title}.mp4", project, plan, null));
        Assert.Equal("_CON", ExportFileName.Stem("{main_title}.mp4", project with { Name = "CON" }, plan, null));
        Assert.Equal("概要なし", ExportFileName.Stem("{subtitle}.mp4", project, plan, null));
        var longTitle = string.Concat(Enumerable.Repeat("あ", 150));
        var stem = ExportFileName.Stem("{main_title}.mp4", project with { Name = longTitle }, plan, null);
        Assert.Equal(new string('あ', 73), stem);
        stem = ExportFileName.Stem(ExportFileName.Default, project with { Name = longTitle }, plan, "概要");
        Assert.EndsWith(" 02編 - 概要", stem);
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(stem), 200, 220);
    }

    [Fact]
    public void Subtitle_is_read_back_from_an_exported_file_name()
    {
        Assert.Equal("Java中心からAI CTOへ！寺田さんの新たな挑戦", ExportFileName.SubtitleFrom(ExportFileName.Default,
            @"C:\p\Artifacts\x\Episode 024 寺田さん - SMECのお客様とSoftwareEngineerの未来 01編 - Java中心からAI CTOへ！寺田さんの新たな挑戦.mp4"));
        Assert.Equal("概要 - 続き", ExportFileName.SubtitleFrom(ExportFileName.Default, "Episode 001 名前 02編 - 概要 - 続き_2.mp4"));
        Assert.Null(ExportFileName.SubtitleFrom(ExportFileName.Default, "appr_P4_1_20261221-145900.mp4"));
        Assert.Null(ExportFileName.SubtitleFrom("{main_title}.mp4", "名前.mp4"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("video.mkv")]
    [InlineData("folder/{episode}.mp4")]
    [InlineData("..\\{subtitle}.mp4")]
    [InlineData("{unknown}.mp4")]
    [InlineData("CON.mp4")]
    public void Invalid_export_templates_are_rejected(string template) =>
        Assert.NotNull(ExportFileName.Validate(template));
}
