using System.Text.Json;
using VideoCreator.Media;
using VideoCreator.Models;
using VideoCreator.Planning;
using VideoCreator.Rendering;
using VideoCreator.Selection;

namespace VideoCreator.Tests;

public class ChapterRecapTests
{
    const string Chapter1 = """{"title":"現場の課題と対策","summary":"部門ごとに分かれたデータを一つの検索にまとめました。","layout":"cause","points":[{"text":"データが部門ごとに分散","evidence":"データが部門ごとに分かれていて"},{"text":"検索の仕組みをまとめた","evidence":"検索の仕組みを一つにまとめました"}]}""";
    const string Chapter2 = """{"title":"費用の変化","summary":"検索をまとめた結果、月の費用は半分になりました。","layout":"list","points":[{"text":"費用の話","evidence":"次に費用の話です"},{"text":"月の費用が半分に","evidence":"月の費用は半分になりました"}]}""";

    [Fact]
    public async Task Each_recap_is_written_only_from_its_own_chapter_and_plays_at_the_chapter_end()
    {
        var llm = new RecapSelector(user => user.Contains("費用", StringComparison.Ordinal) ? Chapter2 : Chapter1);
        var decision = new FakeDecision((_, _) => 0.95);
        var clips = Body();
        var inserts = new List<Insert>();
        var notes = new List<string>();

        await ChapterRecapPlanner.AddAsync(clips, inserts, Chapters(), Speech(), new Canvas(1920, 1080), -18, [], llm, decision, notes, CancellationToken.None);

        Assert.Equal(2, llm.Users.Count);
        var first = llm.Users.Select(Transcript).Single(t => t.Contains("現場の課題"));
        Assert.Contains("検索の仕組みを一つにまとめました", first);
        Assert.DoesNotContain("費用", first);
        var second = llm.Users.Select(Transcript).Single(t => t.Contains("費用"));
        Assert.DoesNotContain("現場の課題", second);

        var recaps = inserts.OrderBy(i => i.At).ToList();
        Assert.Equal(["recap1", "recap2"], recaps.Select(i => i.Id));
        Assert.All(recaps, r => Assert.True(r.Kind == "recap" && r.IsFreeze && !r.Approved && r.Recap!.Verifier == "decision-test"));
        Assert.Equal(60, recaps[0].At, 3);
        Assert.Equal(new Interval(0, 60), recaps[0].Recap!.Chapter);
        Assert.Equal(10, recaps[0].Duration, 2);
        // the recap sits on a cut: the body is split there and the next clip starts without a transition
        Assert.Equal(60, clips[0].Length, 3);
        Assert.Equal(0, clips[1].TransitionSec);
        Assert.Equal("cause", recaps[0].Recap!.Layout);
        Assert.All(recaps[0].Recap!.Points, p => Assert.Equal(0.95, p.Support));
    }

    [Fact]
    public async Task Evidence_that_is_not_in_the_chapter_is_sent_back_and_then_the_chapter_is_skipped()
    {
        // the evidence quotes the next chapter: it is not in this chapter's speech, so the recap is never shown
        string leaky = Chapter1.Replace("検索の仕組みを一つにまとめました", "月の費用は半分になりました", StringComparison.Ordinal);
        var llm = new RecapSelector(user => user.Contains("費用", StringComparison.Ordinal) ? Chapter2 : leaky);
        var inserts = new List<Insert>();
        var notes = new List<string>();

        await ChapterRecapPlanner.AddAsync(Body(), inserts, Chapters(), Speech(), new Canvas(1920, 1080), -18, [], llm, null, notes, CancellationToken.None);

        var firstChapterCalls = llm.Users.Where(u => !Transcript(u).Contains("費用")).Select(u => JsonDocument.Parse(u).RootElement).ToList();
        Assert.Equal(3, firstChapterCalls.Count);
        Assert.Contains(firstChapterCalls[1].GetProperty("problems").EnumerateArray(), p => p.GetString()!.Contains("evidence", StringComparison.Ordinal));
        Assert.Equal(["recap2"], inserts.Select(i => i.Id));
        Assert.Null(inserts[0].Recap!.Verifier);
        Assert.Contains(notes, n => n.Contains("まとめを入れません", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Decision_drops_an_unsupported_point_and_rejects_an_unsupported_summary()
    {
        const string three = """{"title":"現場の課題と対策","summary":"部門ごとに分かれたデータを一つの検索にまとめました。","layout":"list","points":[{"text":"データが部門ごとに分散","evidence":"データが部門ごとに分かれていて"},{"text":"探すのに時間がかかる","evidence":"探すのに時間がかかります"},{"text":"検索の仕組みをまとめた","evidence":"検索の仕組みを一つにまとめました"}]}""";
        var llm = new RecapSelector(_ => three);
        // point 1 is judged unsupported; everything else is supported
        var decision = new FakeDecision((id, _) => id == "p1" ? 0.2 : 0.9);
        var slot = ChapterRecapPlanner.Slots(Body(), [], Chapters(), Speech(), []).First();

        var (recap, summary, notes) = await ChapterRecapPlanner.RecapAsync(slot, "ja-JP", llm, decision, CancellationToken.None);

        Assert.NotNull(recap);
        Assert.Equal(["データが部門ごとに分散", "検索の仕組みをまとめた"], recap!.Points.Select(p => p.Text));
        Assert.Equal(0.9, recap.SummarySupport);
        Assert.Contains(notes, n => n.Contains("探すのに時間がかかる", StringComparison.Ordinal));
        Assert.Single(llm.Users);

        var strict = new FakeDecision((id, _) => id == "s" ? 0.1 : 0.9);
        var rejected = await ChapterRecapPlanner.RecapAsync(slot, "ja-JP", new RecapSelector(_ => three), strict, CancellationToken.None);
        Assert.Null(rejected.Recap);
        Assert.Equal(3, strict.Calls);
    }

    [Fact]
    public async Task A_failing_decision_call_keeps_the_recap_marked_as_unverified()
    {
        var slot = ChapterRecapPlanner.Slots(Body(), [], Chapters(), Speech(), []).First();
        var decision = new FakeDecision((_, _) => throw new HttpRequestException("boom"));

        var (recap, _, notes) = await ChapterRecapPlanner.RecapAsync(slot, "ja-JP", new RecapSelector(_ => Chapter1), decision, CancellationToken.None);

        Assert.NotNull(recap);
        Assert.Null(recap!.Verifier);
        Assert.Contains(notes, n => n.Contains("未検査", StringComparison.Ordinal));
    }

    [Fact]
    public void Decision_answers_are_read_and_a_missing_one_is_an_error()
    {
        var scores = FoundryDecisionScorer.Parse("""{"model":"microsoft-decision-1.1","answers":{"s":{"type":"noul","noul":0.963},"p0":{"type":"noul","noul":1.2}}}""", ["s", "p0"]);
        Assert.Equal(0.963, scores["s"]);
        Assert.Equal(1, scores["p0"]);
        Assert.Throws<InvalidOperationException>(() => FoundryDecisionScorer.Parse("""{"answers":{"s":{"type":"noul","noul":0.5}}}""", ["s", "p0"]));
    }

    [Fact]
    public async Task Decision_request_is_sent_with_a_content_length_and_noul_questions()
    {
        var handler = new CaptureHandler("""{"answers":{"s":{"type":"noul","noul":0.8}}}""");
        var scorer = new FoundryDecisionScorer(new Uri("https://example.cognitiveservices.azure.com/openai/v1/"), "decision-1.1",
            new FoundryConnection("https://example.cognitiveservices.azure.com/openai/v1/", "chat", null, Auth: "key", ApiKey: "k"),
            _ => throw new InvalidOperationException("no token with a key"), new HttpClient(handler), TimeSpan.FromSeconds(5));

        var scores = await scorer.ScoreAsync("state", new Dictionary<string, DecisionQuestion> { ["s"] = new("q", "yes", "no") }, CancellationToken.None);

        Assert.Equal(0.8, scores["s"]);
        Assert.Equal("https://example.cognitiveservices.azure.com/providers/microsoft/v1/systemone", handler.Url);
        Assert.NotNull(handler.ContentLength);
        Assert.Equal("k", handler.ApiKey);
        using var body = JsonDocument.Parse(handler.Body!);
        Assert.Equal("decision-1.1", body.RootElement.GetProperty("model").GetString());
        Assert.Equal("noul", body.RootElement.GetProperty("questions").GetProperty("s").GetProperty("type").GetString());
    }

    sealed class CaptureHandler(string response) : HttpMessageHandler
    {
        public string? Url, Body, ApiKey;
        public long? ContentLength;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Url = request.RequestUri!.ToString();
            ContentLength = request.Content!.Headers.ContentLength;
            Body = await request.Content.ReadAsStringAsync(ct);
            ApiKey = request.Headers.TryGetValues("api-key", out var v) ? v.Single() : null;
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(response) };
        }
    }

    [Theory]
    [InlineData(1920, 1080, "cause")]
    [InlineData(1080, 1920, "compare")]
    public void Recap_board_is_drawn_only_during_the_recap_insert(int width, int height, string layout)
    {
        var preset = Fixtures.Presets["P4"];
        var plan = RecapPlan(width, height, layout);

        var ass = AssWriter.Write(plan, preset);

        var lines = ass.Split('\n').Where(l => l.StartsWith("Dialogue:") && l.Contains(",Recap,")).ToList();
        Assert.Contains(ass.Split('\n'), l => l.StartsWith("Style: Recap,"));
        Assert.Contains(lines, l => l.Contains("ここまでのまとめ"));
        Assert.Contains(lines, l => l.Contains("データが部門ごとに分散") || l.Contains(@"データが部門ごとに\N分散"));
        Assert.Contains(lines, l => l.Contains("部門ごとに分かれた"));
        // the recap plays at body 5 s for 10 s: rendered 5–15 s
        Assert.All(lines, l =>
        {
            var parts = l.Split(',');
            Assert.True(TimeSpan.Parse(parts[1]).TotalSeconds >= 5 - 1e-6 && TimeSpan.Parse(parts[2]).TotalSeconds <= 15 + 1e-6, l);
        });
    }

    [Fact]
    public void A_recap_plays_before_a_scene_card_at_the_same_cut()
    {
        var plan = RecapPlan(1920, 1080, "list") is var p ? p with { Inserts = [new Insert { Id = "card1", Kind = "card", At = 5, Duration = 2, Enabled = true }, .. p.Inserts] } : null!;
        var spans = InsertMap.InsertSpans(InsertMap.Active(plan));
        Assert.Equal(["recap1", "card1"], spans.Select(s => s.Insert.Id));
    }

    [Fact]
    public async Task Libass_draws_the_recap_board()
    {
        var ff = Fixtures.Ff ?? throw new InvalidOperationException("FFmpeg is required");
        var dir = Path.Combine(Fixtures.RepoRoot, ".tmp-recap-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var preset = Fixtures.Presets["P4"];
            var plan = RecapPlan(480, 270, "flow");
            async Task<byte[]> Frame(EditPlan p, double at)
            {
                var ass = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".ass");
                await File.WriteAllTextAsync(ass, AssWriter.Write(p, preset), new System.Text.UTF8Encoding(false));
                using var output = new MemoryStream();
                var result = await ff.RunFfmpegAsync(["-v", "error", "-f", "lavfi", "-i", "color=black:s=480x270:r=10:d=20",
                    "-vf", $"subtitles={FFmpeg.FilterPath(ass)}:fontsdir={FFmpeg.FilterPath(ff.FontsDir)}",
                    "-ss", at.ToString(System.Globalization.CultureInfo.InvariantCulture), "-frames:v", "1", "-pix_fmt", "gray", "-f", "rawvideo", "-"], CancellationToken.None, stdout: output);
                Assert.Equal(0, result.ExitCode);
                return output.ToArray();
            }
            var board = await Frame(plan, 12);
            var none = await Frame(plan with { Inserts = [] }, 12);
            Assert.Equal(480 * 270, board.Length);
            // white boxes and the summary bar cover a good part of the frame
            Assert.True(board.Count(b => b > 200) > 480 * 270 / 10, "The recap board must be visible.");
            Assert.True(none.Count(b => b > 200) < 480 * 270 / 50);
        }
        finally { Directory.Delete(dir, true); }
    }

    static EditPlan RecapPlan(int width, int height, string layout)
    {
        var points = layout == "compare"
            ? new List<RecapPoint> { new("データが部門ごとに分散", "データが部門ごとに分かれていて", 0.9), new("検索の仕組みをまとめた", "検索の仕組みを一つにまとめました", 0.9) }
            : [new("データが部門ごとに分散", "データが部門ごとに分かれていて", 0.9), new("探すのに時間がかかる", "探すのに時間がかかります", 0.9), new("検索の仕組みをまとめた", "検索の仕組みを一つにまとめました", 0.9)];
        var recap = new Insert
        {
            Id = "recap1", Kind = "recap", At = 5, Duration = 10, Enabled = true, Text = "部門ごとに分かれたデータを一つの検索にまとめました。", TextSource = "ai",
            Recap = new ChapterRecap { Title = "現場の課題と対策", Layout = layout, Points = points, Chapter = new(0, 5), Sources = [new(0, 5)] },
        };
        return new EditPlan
        {
            EditplanId = "recap", ProjectId = "p", Preset = Fixtures.Presets["P4"].Ref, Canvas = new(width, height), Language = "ja-JP",
            Timeline = [new Clip { ClipId = "c1", AssetId = "a", SrcIn = 0, SrcOut = 10 }], Audio = new() { Master = "a" }, Inserts = [recap],
        };
    }

    static List<Clip> Body() => [new Clip { ClipId = "c1", AssetId = "a", SrcIn = 0, SrcOut = 120 }];
    static List<SeriesChapter> Chapters() => [new(0, "現場の課題"), new(60, "費用")];
    static Transcript Speech() => new()
    {
        Provider = "test", Language = "ja-JP", Duration = 120,
        Sentences =
        [
            new(0, 0, 10, "最初に現場の課題を聞きます。", 1, 0, 0),
            new(1, 10, 30, "データが部門ごとに分かれていて探すのに時間がかかります。", 1, 1, 1),
            new(2, 30, 55, "そこで検索の仕組みを一つにまとめました。", 1, 2, 2),
            new(3, 60, 80, "次に費用の話です。", 1, 3, 3),
            new(4, 80, 115, "検索をまとめた結果、月の費用は半分になりました。", 1, 4, 4),
        ],
    };

    static string Transcript(string user) => JsonDocument.Parse(user).RootElement.GetProperty("transcript").GetString()!;

    sealed class RecapSelector(Func<string, string> respond) : IHighlightSelector
    {
        public string Name => "test";
        public string Model => "test";
        public List<string> Users { get; } = [];
        public Task<LlmResult> SelectAsync(string system, string user, CancellationToken ct) => throw new NotImplementedException();
        public Task<string> CompleteJsonAsync(string system, string user, string schemaName, string wireSchema, CancellationToken ct)
        {
            Assert.Equal("chapter_recap", schemaName);
            lock (Users) Users.Add(user);
            return Task.FromResult(respond(Transcript(user)));
        }
    }

    sealed class FakeDecision(Func<string, DecisionQuestion, double> score) : IDecisionScorer
    {
        public string Model => "decision-test";
        public int Calls;
        public Task<IReadOnlyDictionary<string, double>> ScoreAsync(string state, IReadOnlyDictionary<string, DecisionQuestion> questions, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult<IReadOnlyDictionary<string, double>>(questions.ToDictionary(q => q.Key, q => score(q.Key, q.Value)));
        }
    }
}
