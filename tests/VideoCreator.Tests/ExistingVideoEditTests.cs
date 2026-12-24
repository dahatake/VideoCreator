using VideoCreator.App;
using VideoCreator.Models;
using VideoCreator.Pipeline;
using VideoCreator.Planning;
using VideoCreator.Rendering;

namespace VideoCreator.Tests;

/// <summary>Editing an existing video: no-analysis plans, deleting ranges in review, telop colours, and AI edit suggestions.</summary>
public sealed class ExistingVideoEditTests
{
    static SourceAsset Asset(double duration = 20) => new()
    {
        Id = "main", ProjectId = "p", Path = "", Sha256 = new string('a', 64),
        Role = AssetRole.Main, Media = Fixtures.Landscape(duration),
    };

    static Transcript Speech() => new()
    {
        Provider = "fixture", Duration = 20,
        Words = [new("w1", 2, 4, "最初", 1), new("w2", 6, 8, "繰り返し", 1), new("w3", 12, 15, "結論", 1)],
        Sentences = [new(0, 2, 4, "最初の発話。", 1, 0, 0), new(1, 6, 8, "繰り返しの発話。", 1, 1, 1), new(2, 12, 15, "結論は3つです。", 1, 2, 2)],
    };

    static async Task<EditPlan> Build(Transcript tr, List<PlanCut>? cuts, double start = 0, double end = 20)
    {
        var main = Asset();
        var p = Fixtures.Presets["P4"];
        var job = new Job { Id = "j", ProjectId = "p", PresetIds = [p.Id], Options = new() { Bgm = "none", Sfx = false, BodyTrim = new(main.Id, start, end) } };
        var candidate = new Candidate { Id = "body", Segments = [new(start, end)] };
        return (await PlanBuilder.BuildAsync(new PlanRequest(candidate, tr, new SignalSet(), p, [main], main, "p", job,
            new Dictionary<string, List<FaceSample>>(), null, null, Cuts: cuts), TestContext.Current.CancellationToken)).Plan;
    }

    [Fact]
    public async Task Bare_plan_keeps_the_whole_video_and_a_deleted_range_shortens_it_by_exactly_that_range()
    {
        var bare = PipelineRunner.BareOptions(new JobOptions(), Asset());
        Assert.Equal(new BodyTrim("main", 0, 20), bare.BodyTrim);
        var empty = PipelineRunner.BareTranscript(Asset(), "ja");

        var full = await Build(empty, null);
        Assert.Equal(20, full.Duration, 3);
        Assert.DoesNotContain(full.Telops, t => t.Type == TelopType.Caption);

        var cut = new PlanCut("cut1", 6, 9, "user", null);
        var plan = await Build(empty, [cut]);
        Assert.Equal(17, plan.Duration, 3);
        Assert.Equal([cut], plan.Cuts);
        Assert.Equal(new Interval(0, 20), plan.BodyRange);
        Assert.DoesNotContain(plan.Timeline, c => c.MasterIn < 9 - 1e-6 && c.MasterOut > 6 + 1e-6);
        // body time 6 is the first frame after the cut: master 9
        Assert.Equal(9, TelopExtras.MasterTime(plan.Timeline, 6.0001), 2);
        Assert.Equal(5, TelopExtras.MasterTime(plan.Timeline, 5), 3);
        Assert.Equal(12 - 3, TelopExtras.OutputTime(plan.Timeline, 12), 3);
        Assert.True(TelopExtras.OutputTime(plan.Timeline, 7) < 0);
    }

    [Fact]
    public async Task Deleting_almost_the_whole_body_is_refused_with_a_code()
    {
        var ex = await Assert.ThrowsAsync<PlanException>(() => Build(PipelineRunner.BareTranscript(Asset(), "ja"), [new PlanCut("cut1", 0, 19.5)]));
        Assert.Equal("E-CUT-RANGE", ex.Code);
    }

    [Fact]
    public async Task Cut_edits_map_body_seconds_to_master_time_and_restore_removes_only_that_cut()
    {
        var plan = await Build(PipelineRunner.BareTranscript(Asset(), "ja"), [new PlanCut("cut1", 6, 9)]);
        // body 10..12 is master 13..15 (3 s were deleted before it)
        var (cuts, record) = Api.CutEdit(plan, new PlanOp("cut_range", Value: 10, Value2: 12, Type: "ai", Text: "  繰り返しです  "));
        Assert.Equal(2, cuts.Count);
        var added = cuts[^1];
        Assert.Equal("cut2", added.Id);
        Assert.Equal(13, added.T0, 3);
        Assert.Equal(15, added.T1, 3);
        Assert.Equal("ai", added.Source);
        Assert.Equal("繰り返しです", added.Reason);
        Assert.Equal("cut_range", record.Op);

        var user = Api.CutEdit(plan, new PlanOp("cut_range", Value: 1, Value2: 2, Type: "something")).Cuts[^1];
        Assert.Equal("user", user.Source);
        Assert.Null(user.Reason);

        var restored = Api.CutEdit(plan with { Cuts = cuts }, new PlanOp("restore_cut", "cut1")).Cuts;
        Assert.Equal(["cut2"], restored.Select(c => c.Id));
        Assert.Throws<ArgumentException>(() => Api.CutEdit(plan, new PlanOp("restore_cut", "cut9")));
        Assert.Throws<ArgumentException>(() => Api.CutEdit(plan, new PlanOp("cut_range", Value: 5, Value2: 5.05)));
        Assert.Throws<ArgumentException>(() => Api.CutEdit(plan, new PlanOp("cut_range", Value: 5, Value2: 4)));
        Assert.Throws<ArgumentException>(() => Api.CutEdit(plan, new PlanOp("cut_range", Value: 16, Value2: 30)));
    }

    static EditPlan WithTelops(params Telop[] telops) => new()
    {
        EditplanId = "e", ProjectId = "p", Preset = Fixtures.Presets["P4"].Ref, Audio = new() { Master = "a" }, Telops = [.. telops],
    };

    [Fact]
    public void Telop_colour_is_set_per_telop_or_per_type_validated_reset_and_written_to_ass()
    {
        var plan = WithTelops(
            new Telop { Id = "t1", Type = TelopType.Caption, Start = 0, End = 1, Text = "一つ目" },
            new Telop { Id = "t2", Type = TelopType.Caption, Start = 1, End = 2, Text = "二つ目" },
            new Telop { Id = "k1", Type = TelopType.Emphasis, Start = 0, End = 2, Text = "要点" });

        var one = PlanEditor.Apply(plan, [new PlanOp("set_telop_color", "t1", "#ff0000")]);
        Assert.Equal("#FF0000", one.Telops.Single(t => t.Id == "t1").Color);
        Assert.Null(one.Telops.Single(t => t.Id == "t2").Color);
        Assert.Contains(one.Provenance.Edits, e => e.Op == "set_telop_color" && e.Target == "t1");

        var all = PlanEditor.Apply(plan, [new PlanOp("set_telop_color", Type: "caption", Text: "#00FF00")]);
        Assert.All(all.Telops.Where(t => t.Type == TelopType.Caption), t => Assert.Equal("#00FF00", t.Color));
        Assert.Null(all.Telops.Single(t => t.Id == "k1").Color);

        var reset = PlanEditor.Apply(one, [new PlanOp("set_telop_color", "t1", "")]);
        Assert.Null(reset.Telops.Single(t => t.Id == "t1").Color);

        Assert.Throws<ArgumentException>(() => PlanEditor.Apply(plan, [new PlanOp("set_telop_color", "t1", "red")]));
        Assert.Throws<ArgumentException>(() => PlanEditor.Apply(plan, [new PlanOp("set_telop_color", "t1", "#FF00")]));

        var ass = AssWriter.Write(one, Fixtures.Presets["P4"]);
        Assert.Contains(@"{\c&H0000FF&}一つ目", ass);
        Assert.DoesNotContain(@"\c&H0000FF&}二つ目", ass);
        Assert.DoesNotContain(@"\c&H", AssWriter.Write(plan, Fixtures.Presets["P4"]));
    }

    [Fact]
    public void Reapply_keeps_a_user_colour_when_the_plan_is_rebuilt()
    {
        var previous = WithTelops(new Telop { Id = "t1", Type = TelopType.Caption, Start = 0, End = 1, Text = "一つ目", Color = "#123456" });
        var rebuilt = WithTelops(new Telop { Id = "t1", Type = TelopType.Caption, Start = 0, End = 1, Text = "一つ目" });
        Assert.Equal("#123456", PlanEditor.Reapply(rebuilt, previous).Telops.Single().Color);
    }

    [Fact]
    public async Task Ai_suggestions_are_snapped_to_sentences_checked_and_explained_before_they_are_shown()
    {
        var tr = Speech();
        var plan = await Build(tr, null);
        var caption = plan.Telops.First(t => t.Type == TelopType.Caption && t.Text.Contains("結論"));
        const string json = """
        {"suggestions":[
          {"kind":"cut","from":"s2","to":"s2","target":"","text":"","reason":"直前と同じ内容の繰り返しで、削ると要点が早く伝わる"},
          {"kind":"cut","from":"s2","to":"s2","target":"","text":"","reason":"重複"},
          {"kind":"cut","from":"s9","to":"s9","target":"","text":"","reason":"存在しない"},
          {"kind":"cut","from":"s1","to":"s3","target":"","text":"","reason":"全部消す"},
          {"kind":"cut","from":"s1","to":"s1","target":"","text":"","reason":""},
          {"kind":"text","from":"","to":"","target":"__TARGET__","text":"結論は5つです。","reason":"数字の誤り"},
          {"kind":"text","from":"","to":"","target":"__TARGET__","text":"__SAME__","reason":"変化なし"},
          {"kind":"text","from":"","to":"","target":"__TARGET__","text":"結論は三つ。","reason":"読みやすくする"},
          {"kind":"text","from":"","to":"","target":"__TARGET__","text":"結論は三つです！","reason":"二件目"},
          {"kind":"move","from":"s1","to":"s1","target":"","text":"","reason":"未対応"}
        ]}
        """;
        var result = EditSuggester.Validate(plan, tr, json.Replace("__TARGET__", caption.Id).Replace("__SAME__", caption.Text));

        Assert.Equal(2, result.Items.Count);
        var cut = result.Items[0];
        Assert.Equal(("ai1", "cut"), (cut.Id, cut.Kind));
        Assert.Equal("直前と同じ内容の繰り返しで、削ると要点が早く伝わる", cut.Reason);
        Assert.Equal(6 - EditSuggester.Pad, cut.Start!.Value, 2);  // pause kept around the sentence, never past the neighbours
        Assert.Equal(8 + EditSuggester.Pad, cut.End!.Value, 2);
        Assert.Equal("繰り返しの発話。", cut.Excerpt);

        var text = result.Items[1];
        Assert.Equal(("text", caption.Id, caption.Text, "結論は三つ。"), (text.Kind, text.Target, text.Before, text.Text));

        Assert.Equal(8, result.Skipped.Count);
        Assert.Contains(result.Skipped, s => s.Kind == "cut" && s.Reason.Contains("重なる"));
        Assert.Contains(result.Skipped, s => s.Kind == "cut" && s.Reason.Contains("存在しない"));
        Assert.Contains(result.Skipped, s => s.Kind == "cut" && s.Reason.Contains("半分"));
        Assert.Contains(result.Skipped, s => s.Reason.Contains("理由がない"));
        Assert.Contains(result.Skipped, s => s.Kind == "text" && s.Reason.Contains("数字"));
        Assert.Contains(result.Skipped, s => s.Kind == "text" && s.Reason.Contains("変わらない"));
        Assert.Contains(result.Skipped, s => s.Kind == "text" && s.Reason.Contains("重なる"));
        Assert.Contains(result.Skipped, s => s.Kind == "move");
    }

    [Fact]
    public async Task Ai_suggestions_only_see_sentences_still_in_the_body_after_a_cut()
    {
        var tr = Speech();
        var plan = await Build(tr, [new PlanCut("cut1", 5, 9)]);
        // s1 = 最初, s2 = 結論 (the repeated sentence was deleted); a proposal for "s3" points nowhere
        var result = EditSuggester.Validate(plan, tr, """
        {"suggestions":[
          {"kind":"cut","from":"s3","to":"s3","target":"","text":"","reason":"消された文"},
          {"kind":"cut","from":"s1","to":"s1","target":"","text":"","reason":"前置き"}
        ]}
        """);
        var item = Assert.Single(result.Items);
        Assert.Equal(2 - EditSuggester.Pad, item.Start!.Value, 2);
        Assert.Equal("最初の発話。", item.Excerpt);
        Assert.Contains(result.Skipped, s => s.Detail == "s3");
    }

    // continuous talk (no source jump), so no automatic scene card: 「さて次に」 opens the second topic
    static Transcript Topics() => new()
    {
        Provider = "fixture", Duration = 20,
        Words = [new("w1", 2, 4, "最初", 1), new("w2", 6, 8, "さて", 1), new("w3", 12, 15, "次回", 1), new("w4", 16, 18, "結論", 1)],
        Sentences = [new(0, 2, 4, "最初の話です。", 1, 0, 0), new(1, 6, 8, "えー、さて次に、価格の話です。", 1, 1, 1),
            new(2, 12, 15, "次回もお楽しみに。", 1, 2, 2), new(3, 16, 18, "結論は3つです。", 1, 3, 3)],
    };

    [Theory]
    [InlineData("えー、さて次に、価格の話です。", "ja-JP", "さて")]
    [InlineData("それでは次の話題です", "ja-JP", "それでは次")]
    [InlineData("次回もお楽しみに。", "ja-JP", null)]
    [InlineData("話の途中で、さて", "ja-JP", null)]
    [InlineData("Okay, moving on to pricing.", "en-US", "moving on")]
    [InlineData("Nextcloud is great.", "en-US", null)]
    [InlineData("接下来我们看价格", "zh-CN", "接下来")]
    [InlineData("음, 다음으로 가격입니다", "ko-KR", "다음으로")]
    public void Topic_change_cues_are_found_only_at_the_start_of_a_sentence(string sentence, string language, string? cue) =>
        Assert.Equal(cue, SceneSwitches.Cue(sentence, language));

    [Fact]
    public async Task A_switch_is_offered_where_the_speaker_changes_topic_and_added_just_before_that_sentence()
    {
        var tr = Topics();
        var plan = await Build(tr, null);
        Assert.DoesNotContain(plan.Inserts, i => i.Kind == "card");
        var cand = Assert.Single(SceneSwitches.Candidates(plan, tr));
        Assert.Equal((5.7, 6.0, "さて"), (cand.At, cand.T, cand.Cue));   // 0.3 s before the sentence, in the pause after the previous one

        // a time picked by ear near the sentence goes to it; nothing is removed from the picture
        var added = PlanEditor.Apply(plan, [new PlanOp("add_switch", Value: 5.2, Type: "cue", Text: " 「さて」で話題が変わる ")], switches: new SwitchContext(tr));
        var card = Assert.Single(added.Inserts, i => i.Kind == "card");
        Assert.Equal(("sw1", 5.7, 5.7, true, true), (card.Id, card.At, card.SourceT, card.Enabled, card.Approved));
        Assert.Equal("fixed", card.TextSource);
        Assert.Equal([new PlanSwitch("sw1", 5.7, "cue", "「さて」で話題が変わる")], added.Switches);
        Assert.Equal(plan.Duration, added.Duration, 3);
        Assert.Equal(plan.Timeline.Count + 1, added.Timeline.Count);
        Assert.Contains(added.Timeline, c => Math.Abs(c.MasterOut - 5.7) < 1e-3);
        Assert.Contains(added.Provenance.Edits, e => e.Op == "add_switch" && e.Target == "sw1" && e.To == "5.7");
        Assert.Empty(SceneSwitches.Candidates(added, tr));

        // another one too close, or at the very start, is refused with the reason
        var near = Assert.Throws<ArgumentException>(() => PlanEditor.Apply(added, [new PlanOp("add_switch", Value: 6.5)], switches: new SwitchContext(tr)));
        Assert.Contains("カードがあります", near.Message);
        Assert.Contains("最初と最後", Assert.Throws<ArgumentException>(() => PlanEditor.Apply(plan, [new PlanOp("add_switch", Value: 0.5)], switches: new SwitchContext(tr))).Message);

        // a time inside a word goes to the start of that word, never into it
        var inWord = PlanEditor.Apply(plan, [new PlanOp("add_switch", Value: 13.5)], switches: new SwitchContext(tr));
        Assert.Equal(12, inWord.Inserts.Single(i => i.Kind == "card").At, 3);
        Assert.Equal("user", inWord.Switches!.Single().Source);
    }

    [Fact]
    public async Task Switches_move_and_are_removed_and_an_automatic_card_is_only_turned_off()
    {
        var tr = Topics();
        var ctx = new SwitchContext(tr);
        var added = PlanEditor.Apply(await Build(tr, null), [new PlanOp("add_switch", Value: 5.7)], switches: ctx);

        var moved = PlanEditor.Apply(added, [new PlanOp("move_switch", "sw1", Value: 15.5)], switches: ctx);
        var card = Assert.Single(moved.Inserts, i => i.Kind == "card");
        Assert.Equal(("sw1", 15.7), (card.Id, card.At));
        Assert.Equal(15.7, Assert.Single(moved.Switches!).T, 3);
        Assert.Contains(moved.Provenance.Edits, e => e.Op == "move_switch" && e.From == "5.7" && e.To == "15.7");

        var removed = PlanEditor.Apply(moved, [new PlanOp("remove_switch", "sw1")]);
        Assert.DoesNotContain(removed.Inserts, i => i.Kind == "card");
        Assert.Null(removed.Switches);
        Assert.Equal(added.Duration, removed.Duration, 3);

        // an automatic card (not in Switches): moving turns it off and puts a review switch with its text in its place; removing turns it off
        var auto = added with { Switches = null, Inserts = added.Inserts.Select(i => i with { Id = "card1", Text = "価格の話", TextSource = "user" }).ToList() };
        var movedAuto = PlanEditor.Apply(auto, [new PlanOp("move_switch", "card1", Value: 11.8)], switches: ctx);
        Assert.False(movedAuto.Inserts.Single(i => i.Id == "card1").Enabled);
        var replacement = movedAuto.Inserts.Single(i => i.Id != "card1" && i.Kind == "card");
        Assert.Equal((11.7, "価格の話", true), (replacement.At, replacement.Text, replacement.Enabled));
        Assert.Equal(replacement.Id, Assert.Single(movedAuto.Switches!).Id);
        Assert.False(PlanEditor.Apply(auto, [new PlanOp("remove_switch", "card1")]).Inserts.Single().Enabled);

        Assert.Throws<KeyNotFoundException>(() => PlanEditor.Apply(added, [new PlanOp("remove_switch", "sw9")]));
    }

    [Fact]
    public async Task A_switch_stays_on_its_speech_when_the_plan_is_rebuilt_and_goes_with_it_when_that_speech_is_deleted()
    {
        var tr = Topics();
        var added = PlanEditor.Apply(await Build(tr, null), [new PlanOp("add_switch", Value: 5.7, Type: "ai", Text: "話題が変わる")], switches: new SwitchContext(tr));

        // 0.5–1.2 s deleted before it: the switch is 0.7 s earlier on the body, still at master 5.7
        var kept = PlanEditor.Reapply(await Build(tr, [new PlanCut("cut1", 0.5, 1.2)]), added);
        var card = Assert.Single(kept.Inserts, i => i.Kind == "card");
        Assert.Equal(5.0, card.At, 3);
        Assert.Equal(new PlanSwitch("sw1", 5.7, "ai", "話題が変わる"), Assert.Single(kept.Switches!));
        Assert.Contains(kept.Timeline, c => Math.Abs(c.MasterOut - 5.7) < 1e-3);

        var gone = PlanEditor.Reapply(await Build(tr, [new PlanCut("cut1", 5, 9)]), added);
        Assert.DoesNotContain(gone.Inserts, i => i.Kind == "card");
        Assert.Null(gone.Switches);
    }

    [Fact]
    public async Task Ai_switch_suggestions_go_just_before_the_new_topic_and_never_next_to_another_switch()
    {
        var tr = Topics();
        var plan = await Build(tr, null);
        const string json = """
        {"suggestions":[
          {"kind":"switch","from":"s2","to":"","target":"","text":"","reason":"「さて次に」から価格の話に移る"},
          {"kind":"switch","from":"s2","to":"","target":"","text":"","reason":"重複"},
          {"kind":"switch","from":"s9","to":"","target":"","text":"","reason":"存在しない"},
          {"kind":"switch","from":"s4","to":"","target":"","text":"","reason":"結論に移る"}
        ]}
        """;
        var result = EditSuggester.Validate(plan, tr, json);
        Assert.Equal([("switch", 5.7, "えー、さて次に、価格の話です。"), ("switch", 15.7, "結論は3つです。")],
            result.Items.Select(i => (i.Kind, i.Start!.Value, i.Excerpt)));
        Assert.Equal("「さて次に」から価格の話に移る", result.Items[0].Reason);
        Assert.Contains(result.Skipped, s => s.Reason.Contains("近すぎる"));
        Assert.Contains(result.Skipped, s => s.Detail == "s9");

        var withSwitch = PlanEditor.Apply(plan, [new PlanOp("add_switch", Value: 5.7)], switches: new SwitchContext(tr));
        var again = EditSuggester.Validate(withSwitch, tr, json);
        Assert.Equal([15.7], again.Items.Select(i => i.Start!.Value));
        Assert.Contains(again.Skipped, s => s.Reason.Contains("すでに近く"));
    }

    [Fact]
    public async Task Ai_cut_suggestions_are_not_offered_where_ranges_cannot_be_deleted()
    {
        var tr = Speech();
        var plan = await Build(tr, null);
        var caption = plan.Telops.First(t => t.Type == TelopType.Caption && t.Text.Contains("結論"));
        var json = """
        {"suggestions":[
          {"kind":"cut","from":"s2","to":"s2","target":"","text":"","reason":"繰り返し"},
          {"kind":"text","from":"","to":"","target":"__TARGET__","text":"結論は三つ。","reason":"読みやすくする"}
        ]}
        """.Replace("__TARGET__", caption.Id);
        foreach (var noCuts in new[] { plan with { BodyRange = null }, plan with { Series = new SeriesInfo { Part = 1, Parts = 2, Label = "前編", Body = new Interval(0, 10) } } })
        {
            Assert.False(EditSuggester.CutsAllowed(noCuts));
            var result = EditSuggester.Validate(noCuts, tr, json);
            Assert.Equal("text", Assert.Single(result.Items).Kind);
            Assert.Contains(result.Skipped, s => s.Kind == "cut" && s.Reason.Contains("区間を削除できない"));
        }
        Assert.True(EditSuggester.CutsAllowed(plan));
    }
}
