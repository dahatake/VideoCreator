using VideoCreator.Models;
using VideoCreator.Planning;

namespace VideoCreator.Tests;

/// <summary>Review-screen edits of the AI analysis results: scene changes, chapters, names, sound effects, demo steps and telop times.</summary>
public class AnalysisEditTests
{
    static EditPlan Plan() => new()
    {
        EditplanId = "ep", ProjectId = "p", Preset = new("P1", "1"),
        Audio = new AudioSpec { Master = "a", Sfx = [new("pop", 1, -3), new("whoosh", 5, 0)] },
        Timeline =
        [
            new Clip { ClipId = "c1", AssetId = "a", SrcIn = 0, SrcOut = 10 },
            new Clip { ClipId = "c2", AssetId = "a", SrcIn = 10, SrcOut = 14 },
        ],
        Telops = [new Telop { Id = "t1", Text = "x", Start = 1, End = 3 }],
        TodayAgenda = [new(0, "導入"), new(10, "まとめ")],
        ProgramName = "番組",
        Demo = new DemoInfo { Title = "デモ", Steps = [new(1, 0, 5, "開く"), new(2, 5, 14, "保存")] },
    };

    [Fact]
    public void Scene_change_is_bounded_by_both_clips()
    {
        var p = PlanEditor.Apply(Plan(), [new PlanOp("set_clip_transition", "c2", Value: 0.44)]);
        Assert.Equal(0.4, p.Timeline[1].TransitionSec);
        Assert.Throws<ArgumentException>(() => PlanEditor.Apply(Plan(), [new PlanOp("set_clip_transition", "c1", Value: 0.5)]));
        Assert.Throws<ArgumentException>(() => PlanEditor.Apply(Plan(), [new PlanOp("set_clip_transition", "c2", Value: 2.1)]));
        Assert.Throws<KeyNotFoundException>(() => PlanEditor.Apply(Plan(), [new PlanOp("set_clip_transition", "zz", Value: 0.3)]));
    }

    [Fact]
    public void Telop_time_stays_inside_the_body_and_records_the_edit()
    {
        var p = PlanEditor.Apply(Plan(), [new PlanOp("set_telop_time", "t1", Value: 2, Value2: 4.5)]);
        Assert.Equal((2, 4.5), (p.Telops[0].Start, p.Telops[0].End));
        Assert.Equal("set_telop_time", p.Provenance.Edits[^1].Op);
        Assert.Throws<ArgumentException>(() => PlanEditor.Apply(Plan(), [new PlanOp("set_telop_time", "t1", Value: 2, Value2: 2.1)]));
        Assert.Throws<ArgumentException>(() => PlanEditor.Apply(Plan(), [new PlanOp("set_telop_time", "t1", Value: 1, Value2: 99)]));
    }

    [Fact]
    public void Chapter_titles_program_name_and_nouns_are_validated()
    {
        var p = PlanEditor.Apply(Plan(), [new PlanOp("set_chapter_title", "agenda:1", " 結論 "), new PlanOp("set_program_name", Text: "新番組"),
            new PlanOp("set_proper_nouns", Text: "Copilot\nAzure、Copilot")]);
        Assert.Equal("結論", p.TodayAgenda![1].Title);
        Assert.Equal("新番組", p.ProgramName);
        Assert.Equal(["Copilot", "Azure"], p.ProperNouns);
        Assert.Throws<ArgumentException>(() => PlanEditor.Apply(Plan(), [new PlanOp("set_chapter_title", "agenda:0", new string('あ', SceneDescriptionPlanner.HardMaxDescriptionWidth + 1))]));
        Assert.Throws<ArgumentException>(() => PlanEditor.Apply(Plan(), [new PlanOp("set_chapter_title", "agenda:0", " ")]));
        Assert.Throws<KeyNotFoundException>(() => PlanEditor.Apply(Plan(), [new PlanOp("set_chapter_title", "agenda:9", "x")]));
        Assert.Throws<KeyNotFoundException>(() => PlanEditor.Apply(Plan(), [new PlanOp("set_chapter_title", "series:0", "x")]));
    }

    [Fact]
    public void Sound_effects_and_demo_steps_can_be_edited()
    {
        var p = PlanEditor.Apply(Plan(), [new PlanOp("set_sfx_event", "0", Value: -99), new PlanOp("delete_sfx_event", "1"), new PlanOp("set_demo_title", Text: "新タイトル"), new PlanOp("set_demo_step", "2", "保存する")]);
        Assert.Equal([new SfxEvent("pop", 1, PlanEditor.MinSfxGainDb)], p.Audio.Sfx);
        Assert.Equal("新タイトル", p.Demo!.Title);
        Assert.Equal("保存する", p.Demo.Steps[1].Title);
        Assert.Throws<KeyNotFoundException>(() => PlanEditor.Apply(Plan(), [new PlanOp("delete_sfx_event", "5")]));
        Assert.Throws<ArgumentException>(() => PlanEditor.Apply(Plan() with { Demo = null }, [new PlanOp("set_demo_title", Text: "x")]));
    }
}
