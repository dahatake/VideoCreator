using System.Text.Json;
using VideoCreator.Models;
using VideoCreator.Qa;
using VideoCreator.Selection;

namespace VideoCreator.Tests;

/// <summary>自動チェック: per-item timecodes, recommended fixes and 「Copilotで自動修復」 (docs/IMPLEMENTATION.md §QA 自動修復).
/// The oracle is QaEngine.PlanChecks itself: a repair is only kept when the re-check clears its finding without adding others.</summary>
public sealed class QaRepairTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static Transcript TranscriptOf(params (string Text, int Speaker)[] utterances)
    {
        var words = utterances.Select((u, i) => new Word($"w{i}", 1 + i * 3, 3 + i * 3, u.Text, u.Speaker)).ToList();
        return new Transcript
        {
            Provider = "fixed", Duration = 30, Words = words,
            Sentences = words.Select((w, i) => new Sentence(i, w.T0, w.T1, w.Text, w.Speaker, i, i)).ToList(),
        };
    }

    static EditPlan Plan(params Telop[] telops) => new()
    {
        EditplanId = "ep", ProjectId = "p", Preset = Fixtures.Presets["P4"].Ref,
        Timeline = [new Clip { ClipId = "c", AssetId = "a", SrcIn = 0, SrcOut = 30 }],
        Telops = telops.ToList(), Audio = new AudioSpec { Master = "a" },
    };

    static Telop T(string id, TelopType type, double s, double e, string text, params string[] ids) =>
        new() { Id = id, Type = type, Start = s, End = e, Text = text, SourceWordIds = ids.ToList(), Speaker = 1 };

    static QaContext Ctx(EditPlan plan, Transcript tr, IReadOnlyList<string>? mask = null) =>
        new(plan, Fixtures.Presets["P4"], tr, ["a"], [], null, mask);

    static QaResult Check(QaContext ctx, string id) => QaEngine.PlanChecks(ctx).Single(q => q.CheckId == id);

    static void AssertCaptionWordsPreserved(EditPlan before, EditPlan after)
    {
        static List<Telop> Caps(EditPlan p) => p.Telops.Where(t => t.Enabled && t.Type == TelopType.Caption).OrderBy(t => t.Start).ToList();
        static string Text(List<Telop> ts) => new(string.Concat(ts.Select(t => t.Text)).Where(c => !char.IsWhiteSpace(c)).ToArray());
        var a = Caps(before); var b = Caps(after);
        Assert.Equal(Text(a), Text(b));
        Assert.Equal(a.SelectMany(t => t.SourceWordIds), b.SelectMany(t => t.SourceWordIds));
    }

    /// <summary>Answers every requested id with fixed text and records the prompt.</summary>
    sealed class RepairLlm(Func<string, string?> answer) : IHighlightSelector
    {
        public List<string> Prompts { get; } = [];
        public string Name => "fake";
        public string Model => "fake-model";
        public Task<LlmResult> SelectAsync(string system, string user, CancellationToken ct) => throw new NotSupportedException();
        public Task<string> CompleteJsonAsync(string system, string user, string schemaName, string wireSchema, CancellationToken ct)
        {
            lock (Prompts) Prompts.Add(user);
            var ids = user.Split('\n').Where(l => l.StartsWith("id: ")).Select(l => l[4..].Trim());
            return Task.FromResult(JsonSerializer.Serialize(new { items = ids.Select(id => new { id, text = answer(id) }).Where(x => x.text != null) }));
        }
    }

    [Fact] // every warn/fail finding points at a target and a time in the rendered file (inserts push body content later)
    public void Findings_carry_items_on_the_final_timeline_and_advice()
    {
        var tr = TranscriptOf(("A社は100万円、B社は500万円", 1));
        var plan = Plan(T("e1", TelopType.Emphasis, 1, 3, "A社500万円", "w0")) with
        {
            Inserts = [new Insert { Id = "op", Kind = "opening", At = 0, Duration = 2, Path = "op.mp4", RightsConfirmed = true }],
        };
        var qa = QaEngine.PlanChecks(Ctx(plan, tr));
        var h11 = qa.Single(q => q.CheckId == "H-11");
        Assert.Equal(QaStatus.Fail, h11.Status);
        var item = Assert.Single(h11.Items!);
        Assert.Equal(("e1", "telop", 3.0, 5.0), (item.Target, item.Kind, item.Start!.Value, item.End!.Value));
        Assert.NotNull(h11.Advice);
        Assert.Equal("ai", h11.Advice!.Repair);
        Assert.All(qa.Where(q => q.Status is QaStatus.Warn or QaStatus.Fail), q => Assert.False(string.IsNullOrWhiteSpace(q.Advice?.Recommendation), q.CheckId));
        Assert.All(qa.Where(q => q.Status == QaStatus.Pass), q => Assert.Null(q.Advice));
        // rights and approval are people's decisions
        Assert.Equal("manual", Check(Ctx(plan, tr) with { RightsAssetIds = [] }, "H-09").Advice!.Repair);
        Assert.Equal("manual", Check(Ctx(Plan(T("k", TelopType.Tsukkomi, 1, 3, "なにそれ") with { Approved = false }), tr), "H-08").Advice!.Repair);
    }

    [Fact] // H-11: an AI rewrite that matches the utterance is kept, left unapproved, and may add itself (only) to H-08
    public async Task Llm_fix_for_grounding_is_accepted_but_needs_approval()
    {
        var tr = TranscriptOf(("A社は100万円、B社は500万円", 1));
        var ctx = Ctx(Plan(T("e1", TelopType.Emphasis, 1, 3, "A社500万円", "w0")), tr);
        var llm = new RepairLlm(_ => "A社100万円");
        var r = await QaRepair.RunAsync(ctx, null, llm, Ct);
        var c = Assert.Single(r.Changes);
        Assert.Equal(("H-11", "e1", "ai", "A社500万円", "A社100万円", true), (c.CheckId, c.Target, c.Method, c.Before, c.After, c.NeedsApproval));
        var t = r.Plan.Telops.Single();
        Assert.Equal("A社100万円", t.Text);
        Assert.False(t.Approved);
        Assert.Equal(QaStatus.Pass, r.After.Single(q => q.CheckId == "H-11").Status);
        Assert.Equal(QaStatus.Fail, r.After.Single(q => q.CheckId == "H-08").Status);   // a person still has to approve it
        Assert.Contains(r.Plan.Provenance.Edits, e => e.Op == "qa_repair" && e.Target == "e1");
        Assert.Contains("A社は100万円、B社は500万円", Assert.Single(llm.Prompts));         // the LLM sees the utterance it must stay faithful to
        Assert.Equal("fake (fake-model)", r.Llm);

        // a wrong amount is not accepted however it is phrased
        var bad = await QaRepair.RunAsync(ctx, null, new RepairLlm(_ => "B社100万円"), Ct);
        Assert.Empty(bad.Changes);
        Assert.Equal("A社500万円", bad.Plan.Telops.Single().Text);
        Assert.Contains(bad.Skipped, s => s.CheckId == "H-11" && s.Target == "e1");
    }

    [Theory]
    [InlineData("新しい方法を試します。")]
    [InlineData("売れなかったの！？")]
    public async Task Variety_summary_repair_uses_the_same_grounding_rules_as_the_check(string answer)
    {
        var tr = TranscriptOf(("先週は売れなかった。", 1), ("新しい方法を試します。", 1));
        var headline = T("h1", TelopType.Headline, 1, 3, "先週は売れました。") with
        {
            Speaker = null, SummarySource = new(0, 30),
        };
        var preset = Fixtures.Presets["P3"];
        var ctx = Ctx(Plan(headline) with { Preset = preset.Ref }, tr) with { Preset = preset };
        var r = await QaRepair.RunAsync(ctx, ["S-09"], new RepairLlm(_ => answer), Ct);
        Assert.True(Assert.Single(r.Changes).NeedsApproval);
        Assert.Equal(answer, Assert.Single(r.Plan.Telops).Text);
        Assert.Equal(QaStatus.Pass, r.After.Single(q => q.CheckId == "S-09").Status);
        Assert.Equal(QaStatus.Pass, r.After.Single(q => q.CheckId == "H-11").Status);
    }

    [Fact]
    public async Task Summary_repair_uses_the_full_source_range_and_retries_an_omitted_answer()
    {
        var tr = TranscriptOf(("範囲の外です。", 1), ("対策を検討します。", 1), ("費用は増えません。", 1), ("別の議題です。", 1));
        var ctx = Ctx(Plan(T("h1", TelopType.Headline, 4, 5, "費用は増えます。") with { Speaker = null, SummarySource = new(3.2, 9.3) }), tr);
        Assert.Equal(QaStatus.Warn, Check(ctx, "S-09").Status);
        int requests = 0;
        var llm = new RepairLlm(_ => ++requests == 1 ? null : "費用は増えません。");

        var r = await QaRepair.RunAsync(ctx, null, llm, Ct);

        Assert.Equal(2, llm.Prompts.Count);
        Assert.All(llm.Prompts, p =>
        {
            Assert.Contains("種類: summary", p);
            Assert.Contains("根拠区間の否定文（「費用は増えません。」）", p);   // S-09 names the sentence whose negation must stay
            Assert.Contains("費用は増えません。", p);
            Assert.DoesNotContain("範囲の外です。", p);
            Assert.DoesNotContain("別の議題です。", p);
        });
        Assert.Equal("費用は増えません。", Assert.Single(r.Plan.Telops).Text);
        Assert.True(Assert.Single(r.Changes).NeedsApproval);
        Assert.Empty(r.Skipped);
        Assert.Equal(QaStatus.Pass, Check(ctx with { Plan = r.Plan }, "S-09").Status);
        Assert.Equal(QaStatus.Fail, Check(ctx with { Plan = r.Plan }, "H-08").Status);
    }

    const string Long = "今日はみんなでパワーアップの方法を話します";

    static QaItem RepairItem(QaContext c, string check, string target) =>
        QaRepair.Assess(c, QaEngine.PlanChecks(c), llm: true).Single(q => q.CheckId == check).Items!.Single(i => i.Target == target);

    [Fact] // what a repair tried and could not fix is no longer offered as 「AI で修復できます」 on the plan it left; approving keeps that, editing offers it again
    public async Task Repair_records_what_it_could_not_fix_and_stops_offering_it()
    {
        var tr = TranscriptOf(("A社は100万円、B社は500万円", 1));
        var ctx = Ctx(Plan(T("e1", TelopType.Emphasis, 1, 3, "A社500万円", "w0")), tr);
        Assert.Equal("ai", RepairItem(ctx, "H-11", "e1").Repair);

        var r = await QaRepair.RunAsync(ctx, null, new RepairLlm(_ => "A社500万円"), Ct);   // the model gives the same text back

        Assert.Contains(r.Skipped, s => (s.CheckId, s.Target) == ("H-11", "e1"));
        Assert.Contains(r.Plan.RepairLeft!.Items, i => (i.CheckId, i.Target) == ("H-11", "e1"));
        var left = RepairItem(ctx with { Plan = r.Plan }, "H-11", "e1");
        Assert.Null(left.Repair);
        Assert.StartsWith("前回の自動修復でも直せませんでした", left.Note);
        var approved = r.Plan with { Telops = [.. r.Plan.Telops.Select(t => t with { Approved = true })] };
        Assert.Null(RepairItem(ctx with { Plan = approved }, "H-11", "e1").Repair);
        var edited = r.Plan with { Telops = [.. r.Plan.Telops.Select(t => t with { Text = "A社 500万円" })] };
        Assert.Equal("ai", RepairItem(ctx with { Plan = edited }, "H-11", "e1").Repair);
        Assert.Equal(EditPlanFingerprint.Of(r.Plan with { RepairLeft = null }), EditPlanFingerprint.Of(r.Plan));
    }

    [Fact] // a registered name wider than a whole caption (shrunk by the renderer): the 「って」 after it joins it instead of opening the next caption,
           // across the blank words TermSearch leaves behind the corrected name, and its S-02 is reported as not repairable rather than sent to the AI
    public async Task Overlong_registered_term_takes_its_particle_and_is_not_offered_to_the_ai()
    {
        const string term = "Azure Functions hosted skills";
        var tr = Timed((1, 2, term), (2, 3, ""), (3, 4, ""), (4, 4.3, "って"), (4.3, 5, "言って"));
        var p = Fixtures.Presets["P4"];
        p = p with { Telop = p.Telop with { Caption = p.Telop.Caption with { MaxLines = 1, MaxCharsPerLine = 10 } } };
        var plan = Plan(T("c1", TelopType.Caption, 1, 4, term, "w0", "w1", "w2"), T("c2", TelopType.Caption, 4, 6, "って言って", "w3", "w4")) with { ProperNouns = [term] };
        var ctx = Ctx(plan, tr) with { Preset = p };
        Assert.Contains(Check(ctx, "S-08").Items!, i => i.Target == "c2");
        Assert.Null(RepairItem(ctx, "S-02", "c1").Repair);

        var r = await QaRepair.RunAsync(ctx, null, new RepairLlm(_ => null), Ct);

        Assert.Contains(r.Changes, c => (c.CheckId, c.Method, c.After) == ("S-08", "rule", $"{term}って｜言って"));
        Assert.Equal(["w0", "w1", "w2", "w3"], r.Plan.Telops.Single(t => t.Id == "c1").SourceWordIds);
        var after = QaRepair.Assess(ctx with { Plan = r.Plan }, QaEngine.PlanChecks(ctx with { Plan = r.Plan }), llm: true);
        Assert.DoesNotContain(after.SelectMany(q => q.Items ?? []), i => i.Repair is "ai" or "rule");
        Assert.Contains("登録済みの固有名詞が字幕 1 枚より長く", RepairItem(ctx with { Plan = r.Plan }, "S-02", "c1").Note);
        AssertCaptionWordsPreserved(ctx.Plan, r.Plan);
    }

    /// <summary>One utterance split into recogniser words, 0.4 s each from <paramref name="t0"/>.</summary>
    static Transcript Words(double t0, params string[] words)
    {
        var ws = words.Select((x, i) => new Word($"w{i}", t0 + i * 0.4, t0 + (i + 1) * 0.4, x, 1)).ToList();
        return new Transcript { Provider = "fixed", Duration = 30, Words = ws, Sentences = [new Sentence(0, ws[0].T0, ws[^1].T1, string.Concat(words), 1, 0, ws.Count - 1)] };
    }

    static string[] Ids(int n) => Enumerable.Range(0, n).Select(i => $"w{i}").ToArray();

    [Theory]
    [InlineData("あのちょっと今日は方法を話します", "今日は方法を話します")]
    [InlineData("いいですかねこれはどうでしょうか", "これはどうでしょうか")]
    [InlineData("今日はみんなでパワーアップの方法を話します", "みんなで方法を話します")]
    public async Task Caption_wording_can_be_tightened_by_ai_but_needs_approval(string text, string answer)
    {
        var tr = Words(1, text);
        var ctx = Ctx(Plan(T("c1", TelopType.Caption, 1, 3, text, "w0")), tr);
        Assert.Equal(QaStatus.Warn, Check(ctx, "S-02").Status);
        Assert.Equal("ai", Check(ctx, "S-01").Advice!.Repair);
        Assert.Equal("ai", Check(ctx, "S-02").Advice!.Repair);
        Assert.Equal("ai", QaRepair.Assess(ctx, QaEngine.PlanChecks(ctx), llm: true).Single(q => q.CheckId == "S-02").Items!.Single().Repair);
        var llm = new RepairLlm(_ => answer);
        var r = await QaRepair.RunAsync(ctx, ["S-02"], llm, Ct);
        var c = Assert.Single(r.Changes);
        Assert.Equal(("S-02", "ai", answer, true), (c.CheckId, c.Method, c.After, c.NeedsApproval));
        var t = r.Plan.Telops.Single();
        Assert.Equal((answer, false), (t.Text, t.Approved));
        Assert.Equal(["w0"], t.SourceWordIds);
        Assert.Equal(QaStatus.Pass, r.After.Single(q => q.CheckId == "S-02").Status);
        Assert.Contains("種類: caption", Assert.Single(llm.Prompts));
        Assert.NotNull(r.Llm);
    }

    [Theory]
    [InlineData("今日はみんなでパワーアップの方法を話します", "100人でパワーアップの方法", "発話にない")]   // a number nobody said
    [InlineData("今日はみんなでパワーアップの方法を話します", "みんなでGPTの方法", "発話にない")]       // a name nobody said
    [InlineData("今日はこの方法は使いませんよ絶対に使えません", "この方法は使います", "否定")]            // the negation is gone
    public async Task Caption_rewrite_that_adds_a_fact_or_drops_a_negation_is_rejected(string text, string answer, string reason)
    {
        var tr = Words(1, text);
        var ctx = Ctx(Plan(T("c1", TelopType.Caption, 1, 3, text, "w0")), tr);
        var r = await QaRepair.RunAsync(ctx, ["S-02"], new RepairLlm(_ => answer), Ct);
        Assert.Empty(r.Changes);
        Assert.Contains(r.Skipped, s => s.Target == "c1" && s.Reason.Contains(reason));
        Assert.Equal(EditPlanFingerprint.Of(ctx.Plan), EditPlanFingerprint.Of(r.Plan));
    }

    [Fact] // without an LLM a caption the rules cannot fix keeps its warning, with the rule's reason and the missing LLM named
    public async Task Caption_the_rules_cannot_fix_stays_a_warning_without_llm()
    {
        var tr = Words(1, Long);
        var ctx = Ctx(Plan(T("c1", TelopType.Caption, 1, 3, Long, "w0")), tr);
        Assert.Null(QaRepair.Assess(ctx, QaEngine.PlanChecks(ctx), llm: false).Single(q => q.CheckId == "S-02").Items!.Single().Repair);
        var r = await QaRepair.RunAsync(ctx, null, null, Ct);
        Assert.Empty(r.Changes);
        var skip = Assert.Single(r.Skipped, s => s.Target == "c1" && s.CheckId == "S-02");
        Assert.Contains("LLM が設定されていない", skip.Reason);
        Assert.DoesNotContain("話した言葉どおり", skip.Reason);
    }

    [Fact] // S-01 is first fixed by timing: the caption stays on into the free time after it (≤0.5 s past its last word), words untouched
    public async Task Fast_caption_is_shown_longer_before_any_word_is_cut()
    {
        var tr = Words(1, "こんにちは", "それでは", "始めます");
        var ctx = Ctx(Plan(T("c1", TelopType.Caption, 1, 1.4, "こんにちは", "w0"), T("c2", TelopType.Caption, 3, 3.8, "それでは", "w1")), tr);
        Assert.Contains("c1", Check(ctx, "S-01").Items!.Select(i => i.Target));
        var llm = new RepairLlm(_ => "こんにち");
        var r = await QaRepair.RunAsync(ctx, null, llm, Ct);
        var c = Assert.Single(r.Changes, x => x.Target == "c1");
        Assert.Equal(("S-01", "rule"), (c.CheckId, c.Method));
        var t = r.Plan.Telops.Single(x => x.Id == "c1");
        Assert.Equal("こんにちは", t.Text);
        Assert.InRange(t.End, 1.84, 1.4 + 0.5);              // 5 chars at ≤6 cps, at most 0.5 s past 「こんにちは」
        Assert.True(t.Start >= 1 - 0.25);
        Assert.DoesNotContain(r.After.Single(q => q.CheckId == "S-01").Items!, i => i.Target == "c1");
        Assert.DoesNotContain("id: c1", string.Concat(llm.Prompts));
    }

    [Fact]
    public async Task Fast_captions_borrow_only_unused_lead_time_in_each_part()
    {
        const int count = 150;
        for (int part = 0; part < 2; part++)
        {
            double offset = part * count * 5;
            var words = Enumerable.Range(0, count).SelectMany(i => new[]
            {
                new Word($"a{i}", offset + i * 5, offset + i * 5 + 0.55, "お願いします", 1),
                new Word($"b{i}", offset + i * 5 + 1.25, offset + i * 5 + 2.5, "ありがとうございます", 1),
            }).ToList();
            var tr = new Transcript { Provider = "fixed", Duration = offset + count * 5, Words = words };
            var telops = Enumerable.Range(0, count).SelectMany(i => new[]
            {
                T($"a{i}", TelopType.Caption, i * 5, i * 5 + 0.55, "お願いします", $"a{i}"),
                T($"b{i}", TelopType.Caption, i * 5 + 0.65, i * 5 + 3, "ありがとうございます", $"b{i}") with { Approved = false },
            }).ToArray();
            var plan = Plan(telops) with
            {
                Timeline = [new Clip { ClipId = "c", AssetId = "a", SrcIn = offset, SrcOut = offset + count * 5 }],
                Series = new SeriesInfo
                {
                    Part = part + 1, Parts = 2, Label = $"第{part + 1}話",
                    Body = new(offset, offset + count * 5), MinSec = count * 5, MaxSec = count * 5,
                    Chapters = [new(0, "導入"), new(250, "解説"), new(500, "まとめ")],
                },
                Inserts = [new Insert { Id = "op", Kind = "opening", Duration = 1, Path = "opening.mp4", Width = 480, Height = 854, RightsConfirmed = true }],
            };
            var ctx = Ctx(plan, tr);
            Assert.Equal(count, Check(ctx, "S-01").Items!.Count);

            var r = await QaRepair.RunAsync(ctx, null, null, Ct);

            Assert.Equal(count, r.Changes.Count);
            Assert.Empty(r.Skipped);
            var after = ctx with { Plan = r.Plan };
            Assert.Equal(QaStatus.Pass, Check(after, "S-01").Status);
            Assert.Equal(count, Check(after, "H-08").Items!.Count);
            Assert.Single(Check(after, "S-12").Items!);
            AssertCaptionWordsPreserved(plan, r.Plan);
            Assert.All(r.Plan.Telops.Where(t => t.Id.StartsWith('b')),
                t => Assert.InRange(t.Start, Math.Floor(t.Start / 5) * 5 + 1, Math.Floor(t.Start / 5) * 5 + 1.25));
            Assert.Empty((await QaRepair.RunAsync(after, null, null, Ct)).Changes);
        }
    }

    [Fact] // a fix that clears its own finding but breaks another check is not applied (here: a faithful emphasis that is now too wide, S-02)
    public async Task Fix_that_makes_another_check_worse_is_rejected()
    {
        var tr = TranscriptOf(("A社の今年の売上は100万円でした、B社は500万円", 1));
        var ctx = Ctx(Plan(T("e1", TelopType.Emphasis, 1, 3, "A社500万円", "w0")), tr);
        Assert.Equal(QaStatus.Pass, Check(ctx, "S-02").Status);
        var r = await QaRepair.RunAsync(ctx, null, new RepairLlm(_ => "A社の今年の売上は100万円でした"), Ct);
        Assert.Empty(r.Changes);
        Assert.Contains(r.Skipped, s => s.Target == "e1" && s.Reason.Contains("S-02"));
        Assert.Equal(EditPlanFingerprint.Of(ctx.Plan), EditPlanFingerprint.Of(r.Plan));
    }

    [Fact]
    public async Task Presentation_telop_and_caption_can_both_be_shortened_by_ai()
    {
        var tr = TranscriptOf((Condensable, 1), (Long, 1));
        var ctx = Ctx(Plan(T("c1", TelopType.Caption, 1, 3, Condensable, "w0"),
            T("e1", TelopType.Emphasis, 4, 6, Long, "w1")), tr);
        Assert.Equal("ai", Check(ctx, "S-02").Advice!.Repair);
        var llm = new RepairLlm(_ => "方法を話します");
        var r = await QaRepair.RunAsync(ctx, ["S-02"], llm, Ct);
        Assert.Equal(["c1", "e1"], r.Changes.Select(c => c.Target).Order());
        Assert.All(r.Changes, c => Assert.Equal(("ai", "方法を話します", true), (c.Method, c.After, c.NeedsApproval)));
        Assert.All(r.Plan.Telops, t => Assert.False(t.Approved));
        Assert.Equal(["w0"], r.Plan.Telops.Single(t => t.Id == "c1").SourceWordIds);
        Assert.Empty(r.After.Single(q => q.CheckId == "S-02").Items ?? []);
        Assert.Contains("id: c1", Assert.Single(llm.Prompts));
    }

    [Fact]
    public async Task Short_caption_the_rules_cannot_fix_goes_to_the_llm_and_keeps_its_warning_when_it_declines()
    {
        var tr = Words(1, "撮", "り", "ま", "し", "た");
        // neighbours by another speaker: no merge / move across a speaker change
        var ctx = Ctx(Plan(T("c0", TelopType.Caption, 0.5, 0.9, "はい", "w0") with { Speaker = 2 }, T("c1", TelopType.Caption, 1, 1.4, "撮りました", Ids(5)), T("c2", TelopType.Caption, 1.5, 3, "それでは") with { Speaker = 2 }), tr);
        Assert.Contains("c1", Check(ctx, "S-01").Items!.Select(i => i.Target));
        var llm = new RepairLlm(_ => "");
        var r = await QaRepair.RunAsync(ctx, ["S-01"], llm, Ct);
        Assert.DoesNotContain(r.Changes, c => c.Target == "c1");
        Assert.Contains(r.Skipped, s => s.Target == "c1" && s.Reason.Contains("直せない") && s.Reason.Contains("結合"));
        Assert.Contains("id: c1", string.Concat(llm.Prompts));
    }

    [Fact] // the LLM declining deletes nothing: a short caption with content stays as it was
    public async Task Short_repetitions_are_not_deleted()
    {
        var tr = Words(1, "こんにちは", "こんにちは", "始めましょう");
        var ctx = Ctx(Plan(T("c1", TelopType.Caption, 1, 1.1, "こんにちは", "w0"),
            T("c2", TelopType.Caption, 1.1, 1.2, "こんにちは", "w1") with { Speaker = 2 },
            T("c3", TelopType.Caption, 1.2, 3.2, "始めましょう", "w2")), tr);
        var r = await QaRepair.RunAsync(ctx, ["S-01"], new RepairLlm(_ => ""), Ct);
        Assert.All(r.Changes, c => Assert.Equal("rule", c.Method));
        Assert.All(r.Plan.Telops, t => Assert.True(t.Enabled));
        Assert.Equal(["こんにちは", "こんにちは", "始めましょう"], r.Plan.Telops.Select(t => t.Text));
        Assert.Equal(["w0", "w1", "w2"], r.Plan.Telops.SelectMany(t => t.SourceWordIds));
    }

    [Theory] // a backchannel/filler gone before it can be read is left out as subtitlers do: switched off (not deleted), text and words kept
    [InlineData("はい", "うん")]
    [InlineData("えっと", "あの")]
    public async Task Unreadable_backchannels_are_switched_off_not_deleted(string first, string second)
    {
        var tr = Words(1, first, second, "始めましょう");
        var ctx = Ctx(Plan(T("c1", TelopType.Caption, 1, 1.1, first, "w0"),
            T("c2", TelopType.Caption, 1.1, 1.2, second, "w1") with { Speaker = 2 },
            T("c3", TelopType.Caption, 1.2, 3.2, "始めましょう", "w2")), tr);
        var r = await QaRepair.RunAsync(ctx, ["S-01"], new RepairLlm(_ => ""), Ct);
        Assert.Equal([first, second, "始めましょう"], r.Plan.Telops.Select(t => t.Text));
        Assert.Equal(["w0", "w1", "w2"], r.Plan.Telops.SelectMany(t => t.SourceWordIds));
        Assert.True(r.Plan.Telops.Single(t => t.Id == "c3").Enabled);
        Assert.Contains(r.Changes, c => c.Method == "rule" && c.After!.Contains("字幕にしない") && !c.NeedsApproval);
        Assert.All(r.Plan.Telops.Where(t => !t.Enabled), t => Assert.Contains(t.Id, new[] { "c1", "c2" }));
        Assert.Empty(r.After.Single(q => q.CheckId == "S-01").Items ?? []);
    }

    [Fact] // with word-level recognition, an AI shortening that cuts a spoken word in half (「はい」→「は」) is rejected
    public async Task Ai_shortening_that_cuts_inside_a_word_is_rejected()
    {
        const string text = "はいそれでは今日の方法";
        var tr = Words(1, "はい", "それでは", "今日の", "方法", "次です") with
        {
            Words = [new Word("w0", 1, 1.25, "はい", 1), new Word("w1", 1.25, 1.5, "それでは", 1), new Word("w2", 1.5, 1.75, "今日の", 1),
                new Word("w3", 1.75, 2, "方法", 1), new Word("w4", 2, 2.5, "次です", 2)],
        };
        var ctx = Ctx(Plan(T("c1", TelopType.Caption, 1, 2, text, "w0", "w1", "w2", "w3"),
            T("c2", TelopType.Caption, 2, 4, "次です", "w4") with { Speaker = 2 }), tr);
        var llm = new RepairLlm(_ => "は今日の方法");
        var r = await QaRepair.RunAsync(ctx, ["S-01"], llm, Ct);
        Assert.NotEmpty(llm.Prompts);
        Assert.DoesNotContain(r.Changes, c => c.Method == "ai");
        Assert.Contains(r.Skipped, s => s.Target == "c1" && s.Reason.Contains("語の途中"));
        Assert.Equal(text, r.Plan.Telops.Single(t => t.Id == "c1").Text);
    }

    [Fact] // regression: a boundary between captions spanning under 0.4s made Math.Clamp throw (E-INTERNAL)
    public async Task Tiny_caption_pair_does_not_crash_boundary_moves()
    {
        var tr = Words(1, "撮り", "ました", "それ", "では");
        var ctx = Ctx(Plan(T("c1", TelopType.Caption, 1, 1.15, "撮りました", "w0", "w1"),
            T("c2", TelopType.Caption, 1.15, 1.3, "それでは", "w2", "w3")), tr);
        var r = await QaRepair.RunAsync(ctx, ["S-01"], new RepairLlm(_ => ""), Ct);
        Assert.All(r.Plan.Telops, t => Assert.True(t.End > t.Start));
    }

    [Fact] // S-01 by regrouping: a flickering 「はい」 joins the caption after it (same speaker, no cut, short pause → a space)
    public async Task Fast_short_caption_is_merged_with_its_neighbour()
    {
        var tr = Words(1, "はいはい", "じゃあ皆さん");
        var ctx = Ctx(Plan(T("c1", TelopType.Caption, 1, 1.3, "はいはい", "w0"), T("c2", TelopType.Caption, 1.3, 3, "じゃあ皆さん", "w1")), tr with
        {
            Words = [new Word("w0", 1, 1.3, "はいはい", 1), new Word("w1", 1.7, 2.4, "じゃあ皆さん", 1)],
        });
        Assert.Contains("c1", Check(ctx, "S-01").Items!.Select(i => i.Target));
        var r = await QaRepair.RunAsync(ctx, ["S-01"], null, Ct);
        var c = Assert.Single(r.Changes);
        Assert.Equal(("rule", "はいはい｜じゃあ皆さん", "はいはい　じゃあ皆さん"), (c.Method, c.Before, c.After));
        var t = Assert.Single(r.Plan.Telops);
        Assert.Equal((1.0, 3.0), (t.Start, t.End));
        Assert.Equal(["w0", "w1"], t.SourceWordIds);
        Assert.True(t.Approved);
        Assert.Equal(QaStatus.Pass, r.After.Single(q => q.CheckId == "S-01").Status);
        AssertCaptionWordsPreserved(ctx.Plan, r.Plan);

        // never across a speaker change
        var other = ctx with { Plan = ctx.Plan with { Telops = [.. ctx.Plan.Telops.Select(x => x.Id == "c2" ? x with { Speaker = 2 } : x)] } };
        Assert.DoesNotContain((await QaRepair.RunAsync(other, ["S-01"], null, Ct)).Changes, x => x.Before!.Contains('｜'));
    }

    [Fact] // S-02 by regrouping: an over-long caption hands its first words to the caption before it, words and times move together
    public async Task Long_caption_hands_words_to_its_neighbour()
    {
        var tr = Words(0.5, "はい", "それでは", "みんなで", "早速始めましょう");
        var ctx = Ctx(Plan(T("c1", TelopType.Caption, 0, 1, "はい", "w0"), T("c2", TelopType.Caption, 1, 5, "それではみんなで早速始めましょう", "w1", "w2", "w3")), tr);
        Assert.Equal(QaStatus.Warn, Check(ctx, "S-02").Status);
        var r = await QaRepair.RunAsync(ctx, ["S-02"], null, Ct);
        var c = Assert.Single(r.Changes);
        Assert.Equal(("rule", "はいそれでは｜みんなで早速始めましょう"), (c.Method, c.After));
        var (a, b) = (r.Plan.Telops[0], r.Plan.Telops[1]);
        Assert.Equal(["w0", "w1"], a.SourceWordIds);
        Assert.Equal(["w2", "w3"], b.SourceWordIds);
        Assert.Equal(1.3, b.Start, 3);   // 「みんなで」 starts at 1.3 s
        Assert.True(a.End <= b.Start);
        Assert.Equal(QaStatus.Pass, r.After.Single(q => q.CheckId == "S-02").Status);
        AssertCaptionWordsPreserved(ctx.Plan, r.Plan);
    }

    [Fact] // S-08 judges what is on screen: a head removed by filler cleaning, a conjunction after 「。」 or another speaker's caption is no left-over particle
    public void Leading_particle_check_ignores_sentence_starts_and_hidden_heads()
    {
        static Transcript Tr(params string[] w) => new()
        {
            Provider = "fixed", Duration = 30, Sentences = [],
            Words = w.Select((x, i) => new Word($"w{i}", 1 + i * 0.4, 1.4 + i * 0.4, x, 1)).ToList(),
        };
        static List<string> Flagged(Transcript tr, params Telop[] ts) => Check(Ctx(Plan(ts), tr), "S-08").Items!.Select(i => $"{i.Target} {i.Detail}").ToList();
        var tr = Tr("話ですね", "。", "で", "コメントを");
        var c1 = T("c1", TelopType.Caption, 1, 1.8, "話ですね", "w0", "w1");
        Assert.Equal([], Flagged(tr, c1, T("c2", TelopType.Caption, 1.8, 2.6, "でコメントを", "w2", "w3")));            // 「。で、」 opens a sentence
        Assert.Equal(["c2 先頭が「で」"], Flagged(Tr("話ですね", "で", "コメントを"), T("c1", TelopType.Caption, 1, 1.4, "話ですね", "w0"), T("c2", TelopType.Caption, 1.4, 2.2, "でコメントを", "w1", "w2")));
        Assert.Equal([], Flagged(Tr("来た", "でも", "Copilot", "はね"), T("c1", TelopType.Caption, 1, 1.4, "来た", "w0"), T("c2", TelopType.Caption, 1.4, 2.6, "Copilotはね", "w1", "w2", "w3")));   // 「でも」 is not shown
        Assert.Equal([], Flagged(Tr("はい", "が", "実はね"), T("c1", TelopType.Caption, 1, 1.4, "はい", "w0") with { Speaker = 2 }, T("c2", TelopType.Caption, 1.4, 2.2, "が実はね", "w1", "w2")));
        Assert.Equal(["c2 先頭が「が」"], Flagged(Tr("はい", "が", "実はね"), T("c1", TelopType.Caption, 1, 1.4, "はい", "w0"), T("c2", TelopType.Caption, 1.4, 2.2, "が実はね", "w1", "w2")));
        // 「。だって」: the recogniser splits the conjunction into 「だ｜って」; without 「。」 the 「だって」 is a left-over hearsay ending
        Assert.Equal([], Flagged(Tr("いいですよね", "。", "だ", "って", ".NET"), T("c1", TelopType.Caption, 1, 1.8, "いいですよね", "w0", "w1"), T("c2", TelopType.Caption, 1.8, 3, "だって.NET", "w2", "w3", "w4")));
        Assert.Equal(["c2 先頭が「だ」"], Flagged(Tr("行くん", "だ", "って", "さ"), T("c1", TelopType.Caption, 1, 1.4, "行くん", "w0"), T("c2", TelopType.Caption, 1.4, 2.6, "だってさ", "w1", "w2", "w3")));
    }

    [Fact] // 「はい」(は｜い) is an 相づち, 「なりたて」(な｜り｜たて) a verb, and a caption after a pause opens a new utterance: none is a particle left over from the caption before
    public void Leading_particle_check_accepts_whole_words_and_new_utterances()
    {
        static List<string> Flagged(Transcript tr, params Telop[] ts) => Check(Ctx(Plan(ts), tr), "S-08").Items?.Select(i => $"{i.Target} {i.Detail}").ToList() ?? [];
        Assert.Equal([], Flagged(Timed((1, 1.4, "それで"), (1.4, 1.6, "は"), (1.6, 1.8, "い")),
            T("c1", TelopType.Caption, 1, 1.4, "それで", "w0"), T("c2", TelopType.Caption, 1.4, 2.2, "はい", "w1", "w2")));
        Assert.Equal([], Flagged(Timed((1, 1.6, "エンジニア"), (1.6, 1.8, "な"), (1.8, 2, "り"), (2, 2.4, "たて")),
            T("c1", TelopType.Caption, 1, 1.6, "エンジニア", "w0"), T("c2", TelopType.Caption, 1.6, 2.6, "なりたて", "w1", "w2", "w3")));
        Assert.Equal([], Flagged(Timed((1, 1.4, "今日"), (2.2, 2.6, "は"), (2.6, 3, "晴れ")),
            T("c1", TelopType.Caption, 1, 2.2, "今日", "w0"), T("c2", TelopType.Caption, 2.2, 3.2, "は晴れ", "w1", "w2")));
        Assert.Equal(["c2 先頭が「は」"], Flagged(Timed((1, 1.4, "今日"), (1.5, 1.9, "は"), (1.9, 2.3, "晴れ")),
            T("c1", TelopType.Caption, 1, 1.5, "今日", "w0"), T("c2", TelopType.Caption, 1.5, 2.5, "は晴れ", "w1", "w2")));
    }

    [Fact] // S-08 rule: the particle at the head of a caption moves (text, words, time) to the end of the previous caption
    public async Task Kinsoku_rule_moves_leading_particle_to_previous_caption()
    {
        var tr = Timed((1, 4, "今日"), (4, 4.5, "は"), (4.5, 5, "晴れ"));
        var ctx = Ctx(Plan(T("c1", TelopType.Caption, 1, 4, "今日", "w0"), T("c2", TelopType.Caption, 4, 9, "は晴れ", "w1", "w2")), tr);
        Assert.Equal(QaStatus.Warn, Check(ctx, "S-08").Status);
        Assert.Equal("ai", Check(ctx, "S-08").Advice!.Repair);
        Assert.Equal("rule", Assert.Single(QaRepair.Assess(ctx, QaEngine.PlanChecks(ctx), llm: false).Single(q => q.CheckId == "S-08").Items!).Repair);
        var r = await QaRepair.RunAsync(ctx, ["S-08"], null, Ct);   // no LLM needed
        var c = Assert.Single(r.Changes);
        Assert.Equal(("S-08", "rule"), (c.CheckId, c.Method));
        var (c1, c2) = (r.Plan.Telops[0], r.Plan.Telops[1]);
        Assert.Equal(("今日は", "晴れ"), (c1.Text, c2.Text));
        Assert.Equal(["w0", "w1"], c1.SourceWordIds);
        Assert.Equal(["w2"], c2.SourceWordIds);
        Assert.True(c1.End <= c2.Start);
        Assert.Equal(QaStatus.Pass, r.After.Single(q => q.CheckId == "S-08").Status);
        AssertCaptionWordsPreserved(ctx.Plan, r.Plan);

        var otherSpeaker = ctx with { Plan = ctx.Plan with { Telops = [ctx.Plan.Telops[0], ctx.Plan.Telops[1] with { Speaker = 2 }] } };
        Assert.Empty((await QaRepair.RunAsync(otherSpeaker, ["S-08"], null, Ct)).Changes);
        var acrossCut = ctx with { Plan = ctx.Plan with { Timeline = [
            new Clip { ClipId = "c1", AssetId = "a", SrcIn = 0, SrcOut = 4 },
            new Clip { ClipId = "c2", AssetId = "a", SrcIn = 4, SrcOut = 30 },
        ] } };
        Assert.Equal(QaStatus.Warn, Check(acrossCut, "S-08").Status);
        var blocked = await QaRepair.RunAsync(acrossCut, ["S-08"], null, Ct);
        Assert.Empty(blocked.Changes);
        AssertCaptionWordsPreserved(acrossCut.Plan, blocked.Plan);
    }

    [Fact]
    public async Task Kinsoku_rule_cleans_stored_caption_and_card_edges()
    {
        var tr = Timed((1, 3, "晴れです"));
        var plan = Plan(T("c1", TelopType.Caption, 1, 3, "」晴れです", "w0")) with
        {
            Inserts = [new Insert { Id = "card", Kind = "card", Duration = 1, Text = "」新しい話題" }],
        };
        var ctx = Ctx(plan, tr);
        var shown = QaRepair.Assess(ctx, QaEngine.PlanChecks(ctx), llm: false).Single(q => q.CheckId == "S-08");
        Assert.Equal(2, shown.Advice!.Fixable);

        var r = await QaRepair.RunAsync(ctx, ["S-08"], null, Ct);

        Assert.Equal(QaStatus.Pass, Check(ctx with { Plan = r.Plan }, "S-08").Status);
        Assert.Equal("晴れです", Assert.Single(r.Plan.Telops).Text);
        Assert.Equal(["w0"], r.Plan.Telops[0].SourceWordIds);
        Assert.Equal("新しい話題", Assert.Single(r.Plan.Inserts).Text);
    }

    /// <summary>Recogniser words with explicit times (start, end, text), one speaker.</summary>
    static Transcript Timed(params (double S, double E, string Text)[] ws)
    {
        var words = ws.Select((w, i) => new Word($"w{i}", w.S, w.E, w.Text, 1)).ToList();
        return new Transcript { Provider = "fixed", Duration = 30, Words = words, Sentences = [new Sentence(0, words[0].T0, words[^1].T1, string.Concat(ws.Select(w => w.Text)), 1, 0, words.Count - 1)] };
    }

    [Fact] // S-02 with no neighbour to take words: the caption is split in two at a word boundary (FR-TEL-02 分割), the 「この項目を修復」 mark agrees
    public async Task Long_caption_alone_is_split_in_two()
    {
        var tr = Timed((1, 2.2, "今日はみんなで"), (2.2, 3.4, "早速"), (3.4, 4.6, "方法を"), (4.6, 5.8, "話します"));
        var ctx = Ctx(Plan(T("c1", TelopType.Caption, 1, 5.8, "今日はみんなで早速方法を話します", Ids(4))), tr);
        var s02 = Check(ctx, "S-02");
        Assert.Equal(QaStatus.Warn, s02.Status);
        var shown = QaRepair.Assess(ctx, QaEngine.PlanChecks(ctx), llm: false).Single(q => q.CheckId == "S-02");
        Assert.Equal(("rule", 1, (string?)null), (shown.Advice!.Repair, shown.Advice.Fixable, shown.Advice.Remaining));
        Assert.Equal("rule", Assert.Single(shown.Items!).Repair);

        var r = await QaRepair.RunAsync(ctx, ["S-02"], null, Ct);
        var c = Assert.Single(r.Changes);
        Assert.Equal(("S-02", "rule", "今日はみんなで｜早速方法を話します"), (c.CheckId, c.Method, c.After));
        var caps = r.Plan.Telops.OrderBy(t => t.Start).ToList();
        Assert.Equal(["c1", "c1b"], caps.Select(t => t.Id));
        Assert.Equal(2.2, caps[1].Start, 3);              // the second half starts with 「早速」
        Assert.Equal(caps[0].End, caps[1].Start, 3);
        Assert.Equal(QaStatus.Pass, r.After.Single(q => q.CheckId == "S-02").Status);
        Assert.Equal(QaStatus.Pass, r.After.Single(q => q.CheckId == "S-01").Status);
        AssertCaptionWordsPreserved(ctx.Plan, r.Plan);
    }

    [Fact] // a caption spoken faster than the limit, boxed in by another speaker: no rule can fix it without dropping words, so it is shown as
           // a warning that stays (no repair button), with the measured speaking rate as the reason
    public async Task Inherently_fast_caption_is_marked_unfixable_with_its_speaking_rate()
    {
        var tr = Timed((0.4, 1, "はい"), (1, 1.6, "こんにちはみなさん"), (1.6, 2.4, "どうも"));
        var ctx = Ctx(Plan(T("c0", TelopType.Caption, 0.4, 1, "はい", "w0") with { Speaker = 2 },
            T("c1", TelopType.Caption, 1, 1.6, "こんにちはみなさん", "w1"),
            T("c2", TelopType.Caption, 1.6, 2.4, "どうも", "w2") with { Speaker = 2 }), tr);
        var shown = QaRepair.Assess(ctx, QaEngine.PlanChecks(ctx), llm: false).Single(q => q.CheckId == "S-01");
        var item = Assert.Single(shown.Items!, i => i.Target == "c1");
        Assert.Null(item.Repair);
        Assert.Contains("話す速さ", item.Note);
        Assert.Contains("毎秒 15.0 字", item.Note);   // 9 chars in 0.6 s
        Assert.DoesNotContain(shown.Items!, i => i.Repair != null);
        Assert.Equal(("none", 0), (shown.Advice!.Repair, shown.Advice.Fixable));
        Assert.Contains("警告のまま残ります", shown.Advice.Remaining);

        var r = await QaRepair.RunAsync(ctx, ["S-01"], null, Ct);
        Assert.Empty(r.Changes);
        Assert.Contains(r.Skipped, s => s.Target == "c1" && s.Reason.Contains("話す速さ"));
        Assert.Equal(EditPlanFingerprint.Of(ctx.Plan), EditPlanFingerprint.Of(r.Plan));
    }

    [Fact] // the per-item mark predicts the repair: every item marked "rule" is cleared, every unmarked one stays
    public async Task Assessment_agrees_with_what_the_repair_does()
    {
        var tr = Timed((1, 1.4, "こんにちは"), (3, 3.8, "それでは"), (5, 5.6, "今日はみんなで"), (5.6, 6, "方法を話します"), (6, 6.4, "では"));
        var ctx = Ctx(Plan(T("c1", TelopType.Caption, 1, 1.4, "こんにちは", "w0"), T("c2", TelopType.Caption, 3, 3.8, "それでは", "w1"),
            T("c3", TelopType.Caption, 5, 6, "今日はみんなで方法を話します", "w2", "w3") with { Speaker = 2 }, T("c4", TelopType.Caption, 6, 6.4, "では", "w4")), tr);
        var shown = QaRepair.Assess(ctx, QaEngine.PlanChecks(ctx), llm: false);
        var r = await QaRepair.RunAsync(ctx, null, null, Ct);
        foreach (var q in shown.Where(q => q.CheckId is "S-01" or "S-02" or "S-08" && q.Items != null))
        {
            var left = r.After.Single(x => x.CheckId == q.CheckId).Items?.Select(i => i.Target).ToHashSet() ?? [];
            Assert.All(q.Items!.Where(i => i.Repair == "rule"), i => Assert.DoesNotContain(i.Target, left));
            Assert.All(q.Items!.Where(i => i.Repair == null), i => Assert.Contains(i.Target, left));
        }
        Assert.Contains(shown.SelectMany(q => q.Items ?? []), i => i.Repair == "rule");
        Assert.Contains(shown.SelectMany(q => q.Items ?? []), i => i.Repair == null);
        AssertCaptionWordsPreserved(ctx.Plan, r.Plan);
    }

    [Fact] // H-11 rule: a telop whose evidence ids are missing is re-bound to the utterance it quotes, without an LLM
    public async Task Missing_evidence_is_rebound_by_rule()
    {
        var tr = TranscriptOf(("A社は100万円", 1), ("B社は500万円", 1));
        var ctx = Ctx(Plan(T("e1", TelopType.Emphasis, 4, 6, "B社は500万円")), tr);
        Assert.Equal(QaStatus.Fail, Check(ctx, "H-11").Status);
        // with no LLM, the rule is what will fix it: the card says so instead of 「AI で修復できます」
        var shown = QaRepair.Assess(ctx, QaEngine.PlanChecks(ctx), llm: false).Single(q => q.CheckId == "H-11");
        Assert.Equal(("rule", 1), (shown.Advice!.Repair, shown.Advice.Fixable));
        var r = await QaRepair.RunAsync(ctx, null, null, Ct);
        var c = Assert.Single(r.Changes);
        Assert.Equal(("H-11", "rule", false), (c.CheckId, c.Method, c.NeedsApproval));
        Assert.Equal(["w1"], r.Plan.Telops.Single().SourceWordIds);
        Assert.Equal("B社は500万円", r.Plan.Telops.Single().Text);
        Assert.Equal(QaStatus.Pass, r.After.Single(q => q.CheckId == "H-11").Status);
    }

    [Fact]
    public async Task H11_rebinds_the_shortest_matching_words_inside_a_mixed_speaker_sentence()
    {
        var words = new[]
        {
            new Word("w0", 1, 1.4, "前置き、", 2),
            new Word("w1", 1.4, 1.8, "A社", 1),
            new Word("w2", 1.8, 2.1, "は", 1),
            new Word("w3", 2.1, 2.5, "100万円", 1),
            new Word("w4", 2.5, 2.9, "です。", 2),
        };
        var tr = new Transcript
        {
            Provider = "fixed", Duration = 30, Words = words.ToList(),
            Sentences = [new Sentence(0, 1, 2.9, "前置き、A社は100万円です。", 1, 0, 4)],
        };
        var ctx = Ctx(Plan(T("e1", TelopType.Headline, 1.4, 2.5, "A社100万円")) with
        {
            Timeline = [new Clip { ClipId = "c", AssetId = "a", SrcIn = 0, SrcOut = 30 }],
        }, tr);

        Assert.Equal(QaStatus.Fail, Check(ctx, "H-11").Status);
        var shown = QaRepair.Assess(ctx, QaEngine.PlanChecks(ctx), llm: false).Single(q => q.CheckId == "H-11");
        Assert.Equal(("rule", 1), (shown.Advice!.Repair, shown.Advice.Fixable));
        var r = await QaRepair.RunAsync(ctx, ["H-11"], null, Ct);

        Assert.Equal(("H-11", "rule", false), (Assert.Single(r.Changes).CheckId, r.Changes[0].Method, r.Changes[0].NeedsApproval));
        Assert.Equal(["w1", "w2", "w3"], r.Plan.Telops.Single().SourceWordIds);
        Assert.Equal(QaStatus.Pass, r.After.Single(q => q.CheckId == "H-11").Status);
    }

    [Fact] // H-10 rule: a hand edit that brought a hidden word back is masked again
    public async Task Leaked_mask_word_is_masked_by_rule()
    {
        var tr = TranscriptOf(("今日は晴れ", 1));
        var ctx = Ctx(Plan(T("c1", TelopType.Caption, 1, 3, "今日は晴れ", "w0"), T("k", TelopType.Tsukkomi, 1, 3, "1万円かよ")), tr, ["1万円"]);
        var h10 = Check(ctx, "H-10");
        Assert.Equal(QaStatus.Fail, h10.Status);
        Assert.Equal("rule", h10.Advice!.Repair);
        var r = await QaRepair.RunAsync(ctx, ["H-10"], null, Ct);
        Assert.Contains(r.Changes, c => c.CheckId == "H-10" && c.Target == "k" && c.After!.Contains('●'));
        Assert.DoesNotContain("1万円", r.Plan.Telops.Single(t => t.Id == "k").Text);
    }

    /// <summary>A hand-edited caption with fillers that must stay verbatim.</summary>
    const string Condensable = "あの　ちょっと今日の方法を話します";

    [Fact] // a plan with hundreds of findings: bounded LLM work per click, a few requests in flight, H-* first, the rest reported for the next click
    public async Task Llm_work_is_batched_and_capped_per_run()
    {
        var n = QaRepair.MaxAiTargets + 5;
        var tr = TranscriptOf(Enumerable.Range(0, n).Select(_ => (Long, 1)).ToArray());
        var telops = Enumerable.Range(0, n).Select(i => T($"c{i}", TelopType.Emphasis, 1 + i * 3, 3 + i * 3, Long, $"w{i}")).ToArray();
        telops[^1] = telops[^1] with { Type = TelopType.Emphasis, Text = "A社500万円" };   // the last one in time, but blocking (H-11)
        var llm = new RepairLlm(_ => Long[..4]);
        var plan = Plan(telops) with { Timeline = [new Clip { ClipId = "c", AssetId = "a", SrcIn = 0, SrcOut = n * 3 + 1 }] };
        var r = await QaRepair.RunAsync(Ctx(plan, tr with { Duration = plan.Duration }), null, llm, Ct);
        Assert.Equal((QaRepair.MaxAiTargets + QaRepair.BatchSize - 1) / QaRepair.BatchSize, llm.Prompts.Count);
        Assert.All(llm.Prompts, p => Assert.True(p.Split('\n').Count(l => l.StartsWith("id: ")) <= QaRepair.BatchSize));
        Assert.Contains(llm.Prompts, p => p.Contains($"id: {telops[^1].Id}\n"));
        Assert.Equal(5, r.Skipped.Where(s => s.Reason.Contains("上限")).Select(s => s.Target).Distinct().Count());
        Assert.Equal(QaRepair.MaxAiTargets, llm.Prompts.SelectMany(p => p.Split('\n')).Count(l => l.StartsWith("id: ")));
        Assert.InRange(r.Changes.Count(c => c.Method == "ai"), QaRepair.MaxAiTargets - 1, QaRepair.MaxAiTargets);
    }

    [Fact]
    public async Task Generation_attempts_findings_beyond_the_interactive_cap()
    {
        var caps = Enumerable.Range(0, QaRepair.MaxAiTargets + 1)
            .Select(i => T($"e{i}", TelopType.Emphasis, i * 2, i * 2 + 1, "ここからおはなしをはじめてつづけていきます") with { Speaker = null })
            .ToArray();
        var plan = Plan(caps) with { Timeline = [new Clip { ClipId = "c", AssetId = "a", SrcOut = caps.Length * 2 }] };
        var tr = new Transcript { Provider = "fixed", Duration = plan.Duration };
        var llm = new RepairLlm(id => id == caps[^1].Id ? "おはなし" : null);

        var r = await QaRepair.RunAsync(Ctx(plan, tr), ["S-02"], llm, Ct, deferAiOverflow: false);

        Assert.Equal(caps.Length, r.Before.Single(q => q.CheckId == "S-02").Items!.Count);
        Assert.Equal(caps[^1].Id, Assert.Single(r.Changes).Target);
        Assert.Equal(QaRepair.MaxAiTargets, r.After.Single(q => q.CheckId == "S-02").Items!.Count);
        Assert.DoesNotContain(r.Skipped, s => s.Retry);
    }

    [Fact] // no LLM configured: AI items are skipped with a reason, and the check filter limits what is touched
    public async Task Without_llm_ai_items_are_skipped_and_filter_is_honoured()
    {
        var tr = TranscriptOf((Long, 1), ("A社は100万円、B社は500万円", 1));
        var ctx = Ctx(Plan(T("c1", TelopType.Caption, 1, 3, Condensable, "w0"), T("e1", TelopType.Emphasis, 4, 6, "A社500万円", "w1")), tr);
        var r = await QaRepair.RunAsync(ctx, null, null, Ct);
        Assert.DoesNotContain(r.Changes, c => c.Method == "ai");   // timing rules still apply
        Assert.Contains(r.Skipped, s => s.Target == "e1" && s.Reason.Contains("LLM が設定されていない"));
        Assert.Contains(r.Skipped, s => s.Target == "c1" && s.Reason.Contains("LLM が設定されていない"));

        var llm = new RepairLlm(id => id == "c1" ? "方法を話します" : "A社100万円");
        var only = await QaRepair.RunAsync(ctx, ["H-11"], llm, Ct);
        Assert.Equal(["e1"], only.Changes.Select(c => c.Target));
        Assert.DoesNotContain("id: c1", llm.Prompts.Single());
        Assert.Equal(Condensable, only.Plan.Telops.Single(t => t.Id == "c1").Text);
    }
}
