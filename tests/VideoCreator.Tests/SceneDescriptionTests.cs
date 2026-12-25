using System.Text.Json;
using VideoCreator.Media;
using VideoCreator.Models;
using VideoCreator.Planning;
using VideoCreator.Qa;
using VideoCreator.Rendering;
using VideoCreator.Selection;

namespace VideoCreator.Tests;

public class SceneDescriptionTests
{
    [Fact]
    public async Task Descriptions_are_written_from_today_topics_and_matching_transcript()
    {
        var transcript = new Transcript
        {
            Provider = "test", Duration = 10,
            Sentences =
            [
                new(0, 0, 2, "会話の背景を説明しています", 1, 0, 0),
                new(1, 3, 5, "話がつながらない原因を調べています", 1, 1, 1),
                new(2, 6, 8, "次の話題に移っています", 1, 2, 2),
            ],
        };
        var clips = new[] { new Clip { ClipId = "c1", AssetId = "a", SrcIn = 0, SrcOut = 10, Speed = 2 } };
        var topics = new[] { new SeriesChapter(0, "会話のつながり"), new SeriesChapter(3, "次の話題") };
        var llm = new DescriptionSelector("""{"items":[{"index":0,"text":"話の背景と、会話がつながらない原因を確認しています。"},{"index":1,"text":"次の話題に移っています。"}]}""");
        var notes = new List<string>();

        var descriptions = await SceneDescriptionPlanner.DescribeAsync(topics, clips, transcript, [], llm, notes, CancellationToken.None);

        Assert.Equal(["話の背景と、会話がつながらない原因を確認しています。", "次の話題に移っています。"], descriptions.Select(x => x.Title));
        using var input = JsonDocument.Parse(llm.Users.Single());
        var first = input.RootElement[0];
        Assert.Equal("会話のつながり", first.GetProperty("topic").GetString());
        var source = first.GetProperty("transcript").GetString()!;
        Assert.Contains("会話の背景を説明しています", source);
        Assert.Contains("話がつながらない原因を調べています", source);
        Assert.DoesNotContain("次の話題に移っています", source);
        Assert.Empty(notes);
    }

    [Fact]
    public async Task Missing_ai_does_not_disguise_a_fragment_as_a_summary()
    {
        var topic = new SeriesChapter(0, "話がつながらない原因");
        var notes = new List<string>();

        var error = await Assert.ThrowsAsync<PlanException>(() =>
            SceneDescriptionPlanner.DescribeAsync([topic], [], new Transcript { Provider = "test" }, [], null, notes, CancellationToken.None));

        Assert.Equal("E-TELOP-SUMMARY", error.Code);
    }

    [Theory]
    [InlineData("")]
    [InlineData("会場が広すぎたので")]
    [InlineData("会場が広すぎたので。")]
    [InlineData("会場の広さと移動の苦労。")]
    [InlineData("会場が広く…")]
    [InlineData("会場が広く...")]
    [InlineData("「会場」について話す場面です。")]
    [InlineData("会場について話しています。")]
    [InlineData("会場を紹介します。")]
    [InlineData("会話の要点を確認しています。")]
    [InlineData("会場は広いです。移動に苦労しました。")]
    [InlineData("Googleの会場は広いです。")]
    [InlineData("移動に99分かかりました。")]
    [InlineData("会場がとても広く会場と会場の間を歩いて移動するのに思ったよりも長い時間がかかりました。")]
    public async Task Invalid_summaries_are_rewritten_not_cut_or_completed_with_punctuation(string invalid)
    {
        const string summary = "会場が広く、移動に苦労しました。";
        var llm = new DescriptionSelector(Response((0, invalid)), Response((0, summary)));
        var notes = new List<string>();
        var result = await Describe(llm, notes);

        Assert.Equal(summary, result.Single().Title);
        Assert.Equal(2, llm.Users.Count);
        Assert.Contains("不適合", llm.Users[1]);
        Assert.NotEmpty(notes);
    }

    [Fact]
    public async Task Retry_preserves_valid_summaries_and_requests_only_missing_or_invalid_indices()
    {
        var topics = new[] { new SeriesChapter(0, "前半"), new SeriesChapter(5, "後半") };
        var llm = new DescriptionSelector(Response((0, "会場は広いです。"), (1, "移動の")),
            Response((1, "移動に苦労しました。")));
        var result = await SceneDescriptionPlanner.DescribeAsync(topics, Clips(), Speech(), [], llm, [], CancellationToken.None);

        Assert.Equal(["会場は広いです。", "移動に苦労しました。"], result.Select(c => c.Title));
        using var input = JsonDocument.Parse(llm.Users[1].Split("\n次の不適合")[0]);
        Assert.Equal(1, input.RootElement.GetArrayLength());
        Assert.Equal(1, input.RootElement[0].GetProperty("index").GetInt32());
    }

    [Fact]
    public async Task A_name_respelled_by_the_model_takes_the_scene_spelling_and_passes_headline_qa()
    {
        // Episode 021 part4 scene 9: the recognizer heard 「コパイロット」, the model wrote 「Copilot」 three times and the job failed.
        var tr = Speech() with
        {
            Sentences = [new(0, 0, 5, "会場は広いです。", 1, 0, 0),
                new(1, 5, 10, "議事録はコパイロットで作ります。", 1, 1, 1)],
        };
        var llm = new DescriptionSelector(Response((0, "会場は広いです。"), (1, "議事録はCopilotで作ります。")))
        {
            InspectRequest = (_, user) =>
            {
                using var input = JsonDocument.Parse(user);
                Assert.Equal("コパイロットで議事録", input.RootElement[1].GetProperty("topic").GetString());
                Assert.Contains("コパイロット", input.RootElement[1].GetProperty("source_spellings").EnumerateArray().Select(x => x.GetString()));
            },
        };
        var headlines = new[]
        {
            new Telop { Id = "h0", Type = TelopType.Headline, Text = "会場", Start = 0, End = 5 },
            new Telop { Id = "h1", Type = TelopType.Headline, Text = "Copilotで議事録", Start = 5, End = 10 },
        };
        var notes = new List<string>();
        var result = await SceneDescriptionPlanner.DescribeHeadlinesAsync(headlines, [new(0, 5), new(5, 10)],
            Clips(), tr, [], llm, notes, CancellationToken.None);

        Assert.Equal("議事録はコパイロットで作ります。", result[1].Text);
        Assert.Single(llm.Users);
        Assert.Contains(notes, n => n.Contains("Copilot") && n.Contains("コパイロット"));
        Assert.All(result, headline => Assert.Empty(TelopGrounding.Problems(headline, Clips(), tr)));
    }

    [Fact]
    public async Task A_name_from_another_scene_stays_ungrounded_and_the_failed_text_is_reported()
    {
        var tr = Speech() with
        {
            Sentences = [new(0, 0, 5, "Azureを使います。", 1, 0, 0),
                new(1, 5, 10, "議事録はコパイロットで作ります。", 1, 1, 1)],
        };
        const string otherScene = "議事録はAzureで作ります。";
        var llm = new DescriptionSelector(Response((0, otherScene)))
        {
            InspectRequest = (call, user) =>
            {
                using var input = JsonDocument.Parse(user.Split("\n次の不適合")[0]);
                var scene = input.RootElement[0];
                Assert.Equal(JsonValueKind.Null, scene.GetProperty("topic").ValueKind);
                if (call > 1) Assert.Equal(["Azure"], scene.GetProperty("unsupported_claims").EnumerateArray().Select(x => x.GetString()));
            },
        };
        var clips = new[] { new Clip { ClipId = "c1", AssetId = "a", SrcIn = 5, SrcOut = 10 } };

        var error = await Assert.ThrowsAsync<PlanException>(() => SceneDescriptionPlanner.DescribeAsync(
            [new(0, "Azureで議事録")], clips, tr, [], llm, [], CancellationToken.None));

        Assert.Equal("E-TELOP-SUMMARY", error.Code);
        Assert.Equal(3, llm.Users.Count);
        Assert.Contains(otherScene, error.Message);
    }

    [Fact]
    public async Task Repeated_unsupported_acronym_triggers_a_fresh_summary_from_the_scene()
    {
        const string speech = "異動後はJavaを書いていません。CopilotやCoworkなども扱うようになりました。";
        const string rejected = "異動後はJavaを書いていませんが、AI活用の幅が広がりました。";
        const string rewritten = "異動後は開発以外の製品も扱うようになりました。";
        var tr = Speech() with { Sentences = [new(0, 0, 10, speech, 1, 0, 0)] };
        var llm = new DescriptionSelector(Response((0, rejected)), Response((0, rejected)), Response((0, rewritten)))
        {
            InspectRequest = (call, user) =>
            {
                if (call == 1) return;
                using var input = JsonDocument.Parse(user.Split("\n次の不適合")[0]);
                var scene = input.RootElement[0];
                Assert.Equal(["AI"], scene.GetProperty("unsupported_claims").EnumerateArray().Select(x => x.GetString()));
                if (call == 2)
                {
                    Assert.Equal(rejected, scene.GetProperty("previous_text").GetString());
                    return;
                }
                Assert.Equal("rewrite_from_transcript", scene.GetProperty("repair_mode").GetString());
                Assert.Equal(JsonValueKind.Null, scene.GetProperty("topic").ValueKind);
                Assert.Equal(JsonValueKind.Null, scene.GetProperty("previous_text").ValueKind);
                Assert.Equal(speech, scene.GetProperty("transcript").GetString());
            },
        };

        var result = await SceneDescriptionPlanner.DescribeAsync([new(0, "異動")], Clips(), tr, [], llm, [], CancellationToken.None);

        Assert.Equal(rewritten, Assert.Single(result).Title);
        Assert.Equal(3, llm.Users.Count);
    }

    [Theory]
    [InlineData("議事録はCopilotで作ります。", "あれコパイロットなんで。", "議事録はコパイロットで作ります。")]
    [InlineData("ギットハブを使います。", "GitHubを使ってます。", "GitHubを使います。")]
    [InlineData("Microsoftの拠点です。", "マイクロソフトの拠点。", "マイクロソフトの拠点です。")]
    [InlineData("GitHubCopilotを使います。", "コパイロットを使います。", "GitHubCopilotを使います。")]
    [InlineData("KPIを確認します。", "コパを確認します。", "KPIを確認します。")]
    [InlineData("Azureを使います。", "ソルを使います。", "Azureを使います。")]
    [InlineData("Claudeを使います。", "クラウドとクロードの話。", "Claudeを使います。")]
    [InlineData("ツールを使います。", "テラ君を使います。", "ツールを使います。")]
    public void Only_an_unambiguous_same_sound_name_in_the_other_script_is_respelled(string text, string source, string expected) =>
        Assert.Equal(expected, JapaneseText.RespellNames(text, source));

    [Theory]
    [InlineData("Copilot", "コパイロット", true)]
    [InlineData("GitHub", "ギットハブ", true)]
    [InlineData("Microsoft", "マイクロソフト", true)]
    [InlineData("Foundry", "ファンダリー", true)]
    [InlineData("Copilot", "コパイロ", false)]
    [InlineData("Copilot", "コワーク", false)]
    [InlineData("Center", "エージェント", false)]
    [InlineData("Excel", "エクセル", true)]
    public void Sound_keys_match_katakana_and_latin_spellings_of_the_same_name(string latin, string kana, bool same)
    {
        Assert.NotNull(JapaneseText.SoundKey(latin));
        Assert.Equal(same, JapaneseText.SoundKey(latin) == JapaneseText.SoundKey(kana));
    }

    [Fact]
    public async Task Overlength_summaries_are_repaired_with_the_previous_text_and_measured_width()
    {
        const string first = "会場がとても広く会場と会場の間を歩いて移動するのに思ったよりも長い時間がかかりました。";
        const string second = "会場が広く会場間を歩いて移動するのに予想していたよりも長い時間がかかりました。";
        const string summary = "会場が広く、移動に苦労しました。";
        var llm = new DescriptionSelector(Response((0, first)), Response((0, second)), Response((0, summary)))
        {
            InspectRequest = (call, user) =>
            {
                if (call == 1) return;
                using var input = JsonDocument.Parse(user.Split("\n次の不適合")[0]);
                var repair = input.RootElement[0];
                var previous = call == 2 ? first : second;
                Assert.Equal(previous, repair.GetProperty("previous_text").GetString());
                Assert.Equal(JapaneseText.DisplayWidth(previous), repair.GetProperty("previous_width").GetDouble());
                Assert.Equal(36, repair.GetProperty("max_width").GetInt32());
                Assert.True(repair.GetProperty("target_width").GetInt32() < 36);
                Assert.Contains("全角換算", repair.GetProperty("problem").GetString());
                Assert.Contains("移動に苦労しました。", repair.GetProperty("transcript").GetString());
            },
        };
        var notes = new List<string>();

        var result = await Describe(llm, notes);

        Assert.Equal(summary, Assert.Single(result).Title);
        Assert.Equal(3, llm.Users.Count);
        Assert.Equal(2, notes.Count);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public async Task Repair_uses_display_width_including_half_width_characters(int extraHalfWidthChars, bool fits)
    {
        var text = new string('広', 33) + new string('a', extraHalfWidthChars) + "です。";
        var tr = Speech() with { Sentences = [new(0, 0, 10, text, 1, 0, 0)] };
        var llm = new DescriptionSelector(Response((0, text)), Response((0, "会場は広いです。")));

        var result = await SceneDescriptionPlanner.DescribeAsync([new(0, "会場")], Clips(), tr, [], llm, [], CancellationToken.None);

        Assert.Equal(fits ? text : "会場は広いです。", Assert.Single(result).Title);
        Assert.Equal(fits ? 1 : 2, llm.Users.Count);
        if (!fits)
        {
            using var input = JsonDocument.Parse(llm.Users[1].Split("\n次の不適合")[0]);
            Assert.Equal(36.5, input.RootElement[0].GetProperty("previous_width").GetDouble());
        }
    }

    [Fact]
    public async Task Persistent_overlength_within_the_readable_limit_is_kept_in_full_with_a_notice()
    {
        var text = new string('広', 33) + "a" + "です。";
        var llm = new DescriptionSelector(Response((0, text)));
        var notes = new List<string>();

        var result = await Describe(llm, notes);

        Assert.Equal(text, Assert.Single(result).Title);
        Assert.Equal(3, llm.Users.Count);
        Assert.Contains(notes, note => note.Contains("36.5") && note.Contains("文字を小さくして"));
    }

    [Fact]
    public async Task The_shortest_overlength_answer_is_kept_when_none_fits_the_standard_width()
    {
        var shorter = new string('広', 36) + "です。";
        var llm = new DescriptionSelector(Response((0, new string('広', 40) + "です。")), Response((0, shorter)), Response((0, new string('広', 38) + "です。")));

        var result = await Describe(llm, []);

        Assert.Equal(shorter, Assert.Single(result).Title);
    }

    [Fact]
    public async Task Persistent_overlength_beyond_the_readable_limit_fails_with_measurements_instead_of_truncating_the_summary()
    {
        var text = new string('広', 47) + "aです。";
        var llm = new DescriptionSelector(Response((0, text)));
        var notes = new List<string>();

        var error = await Assert.ThrowsAsync<PlanException>(() => Describe(llm, notes));

        Assert.Equal("E-TELOP-SUMMARY", error.Code);
        Assert.Contains("50.5", error.Message);
        Assert.Contains("上限36字", error.Message);
        Assert.Equal(3, llm.Users.Count);
        Assert.Equal(3, notes.Count);
    }

    [Theory]
    [InlineData("""{"items":[]}""")]
    [InlineData("""{"items":[{"index":0,"text":"会場は広いです。"},{"index":0,"text":"会場は広いです。"}]}""")]
    [InlineData("""{"items":[{"index":9,"text":"会場は広いです。"}]}""")]
    [InlineData("""{"items":[{"index":0,"text":null}]}""")]
    [InlineData("not json")]
    public async Task Invalid_responses_fail_explicitly_after_bounded_retries(string response)
    {
        var llm = new DescriptionSelector(response);
        var notes = new List<string>();
        var error = await Assert.ThrowsAsync<PlanException>(() => Describe(llm, notes));

        Assert.Equal("E-TELOP-SUMMARY", error.Code);
        Assert.Equal(3, llm.Users.Count);
        Assert.NotEmpty(notes);
    }

    [Fact]
    public async Task Full_scene_context_including_its_ending_is_sent_without_substring_truncation()
    {
        var tr = Speech() with
        {
            Sentences = [new(0, 0, 5, new string('広', 1700), 1, 0, 0),
                new(1, 5, 10, "最後は移動に苦労しました。", 1, 1, 1)],
        };
        var llm = new DescriptionSelector(Response((0, "移動に苦労しました。")));
        await SceneDescriptionPlanner.DescribeAsync([new(0, "会場の")], Clips(), tr, [], llm, [], CancellationToken.None);

        using var input = JsonDocument.Parse(llm.Users.Single());
        var source = input.RootElement[0].GetProperty("transcript").GetString()!;
        Assert.Contains(new string('広', 1700), source);
        Assert.EndsWith("最後は移動に苦労しました。", source);
    }

    [Fact]
    public async Task Batching_preserves_each_scene_including_a_single_large_scene()
    {
        var tr = Speech() with
        {
            Duration = 20,
            Sentences = [new(0, 0, 10, new string('広', 13000) + "会場は広いです。", 1, 0, 0),
                new(1, 10, 20, "移動に苦労しました。", 1, 1, 1)],
        };
        var llm = new DescriptionSelector(Response((0, "会場は広いです。")), Response((1, "移動に苦労しました。")));
        var clips = new[] { new Clip { ClipId = "c1", AssetId = "a", SrcIn = 0, SrcOut = 20 } };
        var result = await SceneDescriptionPlanner.DescribeAsync([new(0, "会場"), new(10, "移動")], clips, tr, [], llm, [], CancellationToken.None);

        Assert.Equal(2, result.Count);
        Assert.Equal(2, llm.Users.Count);
        using var input = JsonDocument.Parse(llm.Users[0]);
        Assert.EndsWith("会場は広いです。", input.RootElement[0].GetProperty("transcript").GetString());
    }

    [Fact]
    public async Task Cancellation_is_not_replaced_with_a_topic_template()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var llm = new DescriptionSelector(Response((0, "会場は広いです。")));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            SceneDescriptionPlanner.DescribeAsync([new(0, "会場")], Clips(), Speech(), [], llm, [], cts.Token));
        Assert.Empty(llm.Users);
    }

    [Fact]
    public async Task Missing_speech_does_not_turn_an_unverified_heading_into_a_claim()
    {
        var llm = new DescriptionSelector(Response((0, "会場は広いです。")));
        var error = await Assert.ThrowsAsync<PlanException>(() =>
            SceneDescriptionPlanner.DescribeAsync([new(0, "会場は広い")], Clips(),
                new Transcript { Provider = "none" }, [], llm, [], CancellationToken.None));

        Assert.Equal("E-TELOP-SUMMARY", error.Code);
        Assert.Contains("根拠となる発話がありません", error.Message);
        Assert.Empty(llm.Users);
    }

    [Fact]
    public async Task Chapter_headlines_use_the_full_chapter_and_qa_rechecks_its_source()
    {
        var headlines = new[]
        {
            new Telop { Id = "h1", Type = TelopType.Headline, Start = 2, End = 5, Text = "会場が広すぎたので", Style = "Headline" },
            new Telop { Id = "h2", Type = TelopType.Headline, Start = 5, End = 10, Text = "移動の", Style = "Headline" },
        };
        var llm = new DescriptionSelector(Response((0, "会場は広いです。"), (1, "移動に苦労しました。")));
        var summaries = await SceneDescriptionPlanner.DescribeHeadlinesAsync(headlines, [new(0, 5), new(5, 10)], Clips(), Speech(), [], llm, [], CancellationToken.None);

        using var request = JsonDocument.Parse(llm.Users.Single());
        Assert.Contains("会場は広いです。", request.RootElement[0].GetProperty("transcript").GetString());
        Assert.DoesNotContain("移動に苦労", request.RootElement[0].GetProperty("transcript").GetString());
        Assert.Equal("会場は広いです。", summaries[0].Text);
        Assert.Equal(new Interval(0, 5), summaries[0].SummarySource);
        Assert.Empty(TelopGrounding.Problems(summaries[0], Clips(), Speech()));
        Assert.NotEmpty(TelopGrounding.Problems(summaries[0] with { Text = "移動に99分かかりました。" }, Clips(), Speech()));
        Assert.NotEmpty(TelopGrounding.Problems(summaries[0] with { Text = "会場が広すぎたので" }, Clips(), Speech()));
        Assert.NotEmpty(TelopGrounding.Problems(summaries[0] with { SummarySource = new(3, 5) }, Clips(), Speech()));
        Assert.NotEmpty(TelopGrounding.Problems(summaries[0] with { SourceWordIds = ["w1"] }, Clips(), Speech()));
    }

    [Theory]
    [InlineData(38, "会場が広く、会場間を歩いて移動するのには当初予想したよりも長くかかりました。")]
    [InlineData(45, "会場が予想以上に広く、会場間を歩いて移動するのには事前に見込んでいたより長くかかりました。")]
    public async Task Over_standard_width_headline_survives_generation_and_plan_qa(int width, string summary)
    {
        var headline = new Telop { Id = "h", Type = TelopType.Headline, Start = 0, End = 10, Text = "移動" };
        var llm = new DescriptionSelector(Response((0, summary)));
        var notes = new List<string>();

        var result = await SceneDescriptionPlanner.DescribeHeadlinesAsync([headline], [new(0, 10)], Clips(), Speech(), [], llm, notes, CancellationToken.None);

        var saved = Assert.Single(result);
        Assert.Equal(width, JapaneseText.DisplayWidth(saved.Text));
        Assert.Equal(summary, saved.Text);
        Assert.Equal(3, llm.Users.Count);
        Assert.Contains(notes, note => note.Contains("文字を小さくして全文を表示します"));
        Assert.Empty(TelopGrounding.Problems(saved, Clips(), Speech()));
        Assert.NotEmpty(TelopGrounding.Problems(saved with { Text = new string('広', 43) + "です。" }, Clips(), Speech()));
    }

    [Fact]
    public async Task Headline_summary_requires_ai_and_speech_even_without_scene_cards()
    {
        var headline = new Telop { Id = "h", Type = TelopType.Headline, Start = 0, End = 10, Text = "会場の" };
        var error = await Assert.ThrowsAsync<PlanException>(() =>
            SceneDescriptionPlanner.DescribeHeadlinesAsync([headline], [new(0, 10)], Clips(), Speech(), [], null, [], CancellationToken.None));
        Assert.Equal("E-TELOP-SUMMARY", error.Code);
    }

    [Fact]
    public async Task Headline_summary_rejects_a_source_range_that_does_not_cover_its_display()
    {
        var headline = new Telop { Id = "h", Type = TelopType.Headline, Start = 2, End = 6, Text = "会場の" };
        var llm = new DescriptionSelector(Response((0, "会場は広いです。")));

        var error = await Assert.ThrowsAsync<PlanException>(() =>
            SceneDescriptionPlanner.DescribeHeadlinesAsync([headline], [new(0, 5)], Clips(), Speech(), [], llm, [], CancellationToken.None));

        Assert.Equal("E-TELOP-SUMMARY", error.Code);
        Assert.Contains("概要文の根拠区間が表示区間と一致しません", error.Message);
    }

    [Theory]
    [InlineData(480, 270)]
    [InlineData(1080, 1920)]
    [InlineData(1920, 1080)]
    public void Headline_summary_is_rendered_in_full_and_fits_the_safe_width(int width, int height)
    {
        const string summary = "会場が広いため、会場間の移動に長い時間がかかりました。";
        var preset = Fixtures.Presets["P4"];
        var headline = new Telop { Id = "h", Type = TelopType.Headline, Text = summary, Start = 0, End = 10, Style = "Headline", SummarySource = new(0, 10) };
        var plan = new EditPlan
        {
            EditplanId = "summary", ProjectId = "p", Preset = preset.Ref, Canvas = new(width, height),
            Timeline = Clips().ToList(), Audio = new() { Master = "a" }, Telops = [headline],
        };
        var ass = AssWriter.Write(plan, preset);
        Assert.Contains(summary, ass);
        var placement = TelopLayout.Resolve(plan, preset)["h"];
        var geo = AssWriter.Geo(preset, plan.Canvas);
        var (_, outline, scaleX) = AssWriter.Metrics("Headline", preset);
        Assert.True(JapaneseText.DisplayWidth(summary) * placement.FontSize * AssWriter.GlyphRatio * scaleX / 100
            <= width - geo.MarginL - geo.MarginR - 2 * outline);
        Assert.Equal(headline.SummarySource, VideoCreator.Json.Deserialize<Telop>(VideoCreator.Json.Serialize(headline)).SummarySource);
    }

    [Fact]
    public async Task Libass_renders_the_end_of_the_headline_summary()
    {
        var ff = Fixtures.Ff ?? throw new InvalidOperationException("FFmpeg is required");
        var dir = Path.Combine(Path.GetTempPath(), "vc-summary-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var preset = Fixtures.Presets["P4"];
            var headline = new Telop
            {
                Id = "h", Type = TelopType.Headline, Text = "会場間の移動に時間がかかりました。",
                Start = 0, End = 10, Style = "Headline", SummarySource = new(0, 10),
            };
            var plan = new EditPlan
            {
                EditplanId = "summary", ProjectId = "p", Preset = preset.Ref, Canvas = new(480, 270),
                Timeline = Clips().ToList(), Audio = new() { Master = "a" }, Telops = [headline],
            };
            async Task<byte[]> Frame(string name, EditPlan p)
            {
                var ass = Path.Combine(dir, name + ".ass");
                await File.WriteAllTextAsync(ass, AssWriter.Write(p, preset), new System.Text.UTF8Encoding(false));
                using var output = new MemoryStream();
                var result = await ff.RunFfmpegAsync(["-v", "error", "-f", "lavfi", "-i", "color=black:s=480x270:r=1:d=1",
                    "-vf", $"subtitles={FFmpeg.FilterPath(ass)}:fontsdir={FFmpeg.FilterPath(ff.FontsDir)}",
                    "-frames:v", "1", "-pix_fmt", "gray", "-f", "rawvideo", "-"], CancellationToken.None, stdout: output);
                Assert.Equal(0, result.ExitCode);
                return output.ToArray();
            }
            var positive = await Frame("positive", plan);
            var negative = await Frame("negative", plan with { Telops = [headline with { Text = "会場間の移動に時間がかかりません。" }] });
            Assert.Equal(480 * 270, positive.Length);
            Assert.Equal(positive.Length, negative.Length);
            Assert.False(positive.SequenceEqual(negative), "Changing the final predicate must change the rendered frame.");
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Replanning_does_not_restore_legacy_or_stale_headline_fragments()
    {
        var preset = Fixtures.Presets["P4"];
        var headline = new Telop { Id = "h", Type = TelopType.Headline, Text = "会場は広いです。", Start = 0, End = 10, Style = "Headline", SummarySource = new(0, 10) };
        var plan = new EditPlan
        {
            EditplanId = "summary", ProjectId = "p", Preset = preset.Ref,
            Timeline = Clips().ToList(), Audio = new() { Master = "a" }, Telops = [headline],
        };
        var legacy = plan with { Telops = [headline with { Text = "会場が広すぎたので", SummarySource = null }] };
        Assert.Equal(headline.Text, Assert.Single(PlanEditor.Reapply(plan, legacy).Telops).Text);

        var edited = PlanEditor.Apply(plan, [new("replace_text", "h", "会場が広く、移動に苦労しました。")]);
        Assert.Equal(edited.Telops[0].Text, Assert.Single(PlanEditor.Reapply(plan, edited).Telops).Text);
        Assert.Equal(headline.Text, Assert.Single(PlanEditor.Reapply(plan, edited, refreshCaptions: true).Telops).Text);
        var changedSource = plan with { Timeline = [new Clip { ClipId = "c1", AssetId = "a", SrcIn = 10, SrcOut = 20 }] };
        Assert.Equal(headline.Text, Assert.Single(PlanEditor.Reapply(changedSource, edited).Telops).Text);
    }

    [Fact]
    public void Summary_headline_edits_are_rechecked_against_their_source_in_plan_qa()
    {
        var preset = Fixtures.Presets["P4"];
        var headline = new Telop { Id = "h", Type = TelopType.Headline, Text = "会場は広いです。", Start = 2, End = 5, Style = "Headline", SummarySource = new(0, 5) };
        var plan = new EditPlan
        {
            EditplanId = "summary", ProjectId = "p", Preset = preset.Ref,
            Timeline = Clips().ToList(), Audio = new() { Master = "a" }, Telops = [headline],
        };
        QaStatus Status(EditPlan p) => QaEngine.PlanChecks(new(p, preset, Speech(), ["a"], [])).Single(q => q.CheckId == "H-11").Status;
        Assert.Equal(QaStatus.Pass, Status(plan));
        var invalid = PlanEditor.Apply(plan, [new("replace_text", "h", "移動に99分かかりました。")]);
        Assert.Equal(QaStatus.Fail, Status(invalid));
        var fragment = PlanEditor.Apply(plan, [new("replace_text", "h", "会場が広すぎたので")]);
        Assert.Equal(QaStatus.Fail, Status(fragment));
    }

    [Fact]
    public void Summary_warns_when_its_source_contains_an_omitted_negation()
    {
        var source = Speech() with { Sentences = [new(0, 0, 5, "会場は狭くありません。", 1, 0, 0)] };
        var headline = new Telop { Id = "h", Type = TelopType.Headline, Text = "会場は狭いです。", Start = 0, End = 5, SummarySource = new(0, 5) };
        Assert.True(TelopGrounding.NegationDropped(headline, Clips(), source));
        Assert.False(TelopGrounding.NegationDropped(headline with { Text = "会場は狭くありません。" }, Clips(), source));
    }

    [Fact]
    public void Summary_edits_allow_long_half_width_text_but_enforce_display_width()
    {
        const string english = "The event team explains how attendees move between venues.";
        var plan = new EditPlan
        {
            EditplanId = "summary", ProjectId = "p", Preset = new("P4", "1"), Audio = new() { Master = "a" },
            Telops = [new Telop { Id = "h", Type = TelopType.Headline, Text = "Old.", SummarySource = new(0, 10) }],
            TodayAgenda = [new(0, "Old.")],
        };
        Assert.True(english.Length > 40);
        var edited = PlanEditor.Apply(plan, [new("replace_text", "h", english), new("set_chapter_title", "agenda:0", english)]);
        Assert.Equal(english, edited.Telops[0].Text);
        Assert.Equal(english, edited.TodayAgenda![0].Title);
        Assert.Throws<ArgumentException>(() => PlanEditor.Apply(plan, [new("replace_text", "h", new string('あ', 46))]));
        Assert.Throws<ArgumentException>(() => PlanEditor.Apply(plan, [new("set_chapter_title", "agenda:0", new string('あ', 46))]));
        Assert.Equal(45, JapaneseText.DisplayWidth(PlanEditor.Apply(plan, [new("replace_text", "h", new string('あ', 45))]).Telops[0].Text));
    }

    [Fact]
    public async Task Masking_is_applied_to_the_summary_and_failed_validation_messages()
    {
        var tr = Speech() with { Sentences = [new(0, 0, 10, "会場で秘密製品を見ました。", 1, 0, 0)] };
        var llm = new DescriptionSelector(Response((0, "会場で秘密製品を見ました。")));
        var result = await SceneDescriptionPlanner.DescribeAsync([new(0, "会場")], Clips(), tr, ["秘密製品"], llm, [], CancellationToken.None);
        Assert.Equal("会場で●●●●を見ました。", result.Single().Title);

        llm = new DescriptionSelector(Response((0, "SecretProductは便利です。")));
        var notes = new List<string>();
        var error = await Assert.ThrowsAsync<PlanException>(() =>
            SceneDescriptionPlanner.DescribeAsync([new(0, "会場")], Clips(), tr, ["SecretProduct"], llm, notes, CancellationToken.None));
        Assert.DoesNotContain("SecretProduct", error.Message);
        Assert.All(notes, note => Assert.DoesNotContain("SecretProduct", note));
    }

    [Theory]
    [InlineData("en-US", "The venue is large.", "The venue is large.")]
    [InlineData("zh-CN", "会场很大。", "会场很大。")]
    [InlineData("ko-KR", "행사장이 넓습니다.", "행사장이 넓습니다.")]
    public async Task Summaries_keep_the_video_language(string language, string source, string summary)
    {
        var tr = Speech() with { Language = language, Sentences = [new(0, 0, 10, source, 1, 0, 0)] };
        var llm = new DescriptionSelector(Response((0, summary)));
        var result = await SceneDescriptionPlanner.DescribeAsync([new(0, "topic")], Clips(), tr, [], llm, [], CancellationToken.None);
        Assert.Equal(summary, result.Single().Title);
    }

    [Theory]
    [InlineData(1920, 1080)]
    [InlineData(1080, 1920)]
    public async Task Generated_summary_reaches_ass_intact_and_at_readable_size(int width, int height)
    {
        const string summary = "会場が広いため、会場間の移動に長い時間がかかりました。";
        var tr = Speech() with { Sentences = [new(0, 0, 10, summary, 1, 0, 0)] };
        var llm = new DescriptionSelector(Response((0, summary)));
        var scenes = await SceneDescriptionPlanner.DescribeAsync([new(0, "会場の")], Clips(), tr, [], llm, [], CancellationToken.None);
        var preset = Fixtures.Presets["P4"];
        var plan = new EditPlan
        {
            EditplanId = "summary", ProjectId = "p", Preset = preset.Ref, Canvas = new(width, height),
            Timeline = Clips().ToList(), Audio = new() { Master = "a" }, SceneDescriptions = scenes,
        };
        var title = AssWriter.Write(plan, preset).Split('\n').First(l => l.StartsWith("Dialogue: 12,") && l.Contains(",SceneDescription,"));
        Assert.Equal(summary, title[(title.LastIndexOf('}') + 1)..].Replace(@"\N", "").TrimEnd('\r'));
        var match = System.Text.RegularExpressions.Regex.Match(title, @"\\fs(\d+)");
        Assert.True(int.Parse(match.Groups[1].Value) >= AssWriter.SceneDescriptionArea(plan.Canvas).TitleFont * 0.7);
    }

    [Theory]
    [InlineData(480, 270)]
    [InlineData(1920, 1080)]
    [InlineData(1080, 1920)]
    public void A_summary_at_the_readable_limit_is_shown_in_full_without_going_below_the_minimum_size(int width, int height)
    {
        string[] summaries =
        [
            "会場が広く会場間の移動に予想より長い時間がかかり参加者の皆さんがとても疲れてしまいました。",
            "新製品の発表会では多くの来場者が長い列に並び入場まで想定の倍の時間がかかってしまいました。",
            "担当者は来週の会議までに見積もりの根拠を整理し関係する部署へ共有すると約束しました。",
            "この機能は設定を変更するだけで既存のアプリを止めずに切り替えられると説明しました。",
        ];
        var preset = Fixtures.Presets["P4"];
        foreach (var summary in summaries)
        {
            Assert.InRange(JapaneseText.DisplayWidth(summary), 40, SceneDescriptionPlanner.HardMaxDescriptionWidth);
            var plan = new EditPlan
            {
                EditplanId = "summary", ProjectId = "p", Preset = preset.Ref, Canvas = new(width, height),
                Timeline = Clips().ToList(), Audio = new() { Master = "a" }, SceneDescriptions = [new(0, summary)],
            };
            var title = AssWriter.Write(plan, preset).Split('\n').First(l => l.StartsWith("Dialogue: 12,") && l.Contains(",SceneDescription,"));
            Assert.Equal(summary, title[(title.LastIndexOf('}') + 1)..].Replace(@"\N", "").TrimEnd('\r'));
            Assert.Contains(@"\N", title);
            var size = int.Parse(System.Text.RegularExpressions.Regex.Match(title, @"\\fs(\d+)").Groups[1].Value);
            Assert.True(size >= AssWriter.SceneDescriptionArea(plan.Canvas).TitleFont * 0.7, $"font {size} of {AssWriter.SceneDescriptionArea(plan.Canvas).TitleFont}: {title}");
        }
    }

    [Fact]
    public void Chapter_optimization_only_applies_to_today_topics()
    {
        var plan = new EditPlan
        {
            EditplanId = "ep", ProjectId = "p", Preset = new("P1", "1"), Audio = new() { Master = "a" },
            SceneDescriptions = [new(0, "シーン説明")],
            Series = new SeriesInfo { Label = "前編", Body = new(0, 10), Chapters = [new(0, "シリーズ章")] },
        };

        Assert.False(PlanOptimizer.Applies(plan, "chapters"));
        Assert.True(PlanOptimizer.Applies(plan with { TodayAgenda = [new(0, "今日のテーマ")] }, "chapters"));
    }

    [Theory]
    [InlineData("会場が広すぎたので", false)]
    [InlineData("会場が広く、移動に苦労しました。", true)]
    public async Task Optimizing_today_topics_keeps_complete_grounded_summaries(string proposed, bool accepted)
    {
        var preset = Fixtures.Presets["P4"];
        var plan = new EditPlan
        {
            EditplanId = "ep", ProjectId = "p", Preset = preset.Ref,
            Timeline = Clips().ToList(), Audio = new() { Master = "a" },
            TodayAgenda = [new(0, "会場の様子を確認しました。")],
        };
        var tr = Speech() with
        {
            Words = [new("w1", 0, 5, "会場は広いです。", 1), new("w2", 5, 10, "移動に苦労しました。", 1)],
        };
        var llm = new OptimizeSelector(proposed);
        var result = await PlanOptimizer.RunAsync(new(plan, preset, tr, ["a"], []), "chapters", llm, CancellationToken.None);

        Assert.Equal(accepted ? proposed : "会場の様子を確認しました。", result.Plan.TodayAgenda![0].Title);
        Assert.Contains("概要の一文", llm.User);
        if (!accepted) Assert.NotEmpty(result.Skipped);
    }

    static Clip[] Clips() => [new() { ClipId = "c1", AssetId = "a", SrcIn = 0, SrcOut = 10 }];
    static Transcript Speech() => new()
    {
        Provider = "test", Language = "ja-JP", Duration = 10,
        Sentences = [new(0, 0, 5, "会場は広いです。", 1, 0, 0), new(1, 5, 10, "移動に苦労しました。", 1, 1, 1)],
    };
    static string Response(params (int Index, string Text)[] items) =>
        JsonSerializer.Serialize(new { items = items.Select(i => new { index = i.Index, text = i.Text }) });
    static Task<List<SeriesChapter>> Describe(DescriptionSelector llm, List<string> notes) =>
        SceneDescriptionPlanner.DescribeAsync([new(0, "会場が広すぎたので")], Clips(), Speech(), [], llm, notes, CancellationToken.None);

    sealed class DescriptionSelector(params string[] responses) : IHighlightSelector
    {
        public string Name => "test";
        public string Model => "test";
        public List<string> Users { get; } = [];
        public Action<int, string>? InspectRequest { get; init; }
        public Task<LlmResult> SelectAsync(string system, string user, CancellationToken ct) => throw new NotImplementedException();
        public Task<string> CompleteJsonAsync(string system, string user, string schemaName, string wireSchema, CancellationToken ct)
        {
            Assert.Equal("scene_descriptions", schemaName);
            Users.Add(user);
            InspectRequest?.Invoke(Users.Count, user);
            return Task.FromResult(responses[Math.Min(Users.Count - 1, responses.Length - 1)]);
        }
    }

    sealed class OptimizeSelector(string text) : IHighlightSelector
    {
        public string Name => "test";
        public string Model => "test";
        public string User { get; private set; } = "";
        public Task<LlmResult> SelectAsync(string system, string user, CancellationToken ct) => throw new NotSupportedException();
        public Task<string> CompleteJsonAsync(string system, string user, string schemaName, string wireSchema, CancellationToken ct)
        {
            Assert.Equal("plan_optimize", schemaName);
            User = user;
            return Task.FromResult(JsonSerializer.Serialize(new { ops = new[] { new { op = "set_chapter_title", target = "agenda:0", text, value = 0 } } }));
        }
    }
}
