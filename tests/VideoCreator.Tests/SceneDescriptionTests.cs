using VideoCreator.Models;
using VideoCreator.Planning;
using VideoCreator.Qa;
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
        Assert.Contains("会話のつながり", llm.User);
        Assert.Contains("会話の背景を説明しています", llm.User);
        Assert.Contains("話がつながらない原因を調べています", llm.User);
        Assert.DoesNotContain("次の話題に移っています", llm.User.Split("index: 1")[0]);
        Assert.Empty(notes);
    }

    [Fact]
    public async Task Missing_ai_uses_a_complete_sentence_based_on_the_topic()
    {
        var topic = new SeriesChapter(0, "話がつながらない原因");
        var notes = new List<string>();

        var descriptions = await SceneDescriptionPlanner.DescribeAsync([topic], [], new Transcript { Provider = "test" }, [], null, notes, CancellationToken.None);

        Assert.Equal("「話がつながらない原因」について話す場面です。", descriptions.Single().Title);
        Assert.NotEmpty(notes);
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

    sealed class DescriptionSelector(string response) : IHighlightSelector
    {
        public string Name => "test";
        public string Model => "test";
        public string User { get; private set; } = "";
        public Task<LlmResult> SelectAsync(string system, string user, CancellationToken ct) => throw new NotImplementedException();
        public Task<string> CompleteJsonAsync(string system, string user, string schemaName, string wireSchema, CancellationToken ct)
        {
            Assert.Equal("scene_descriptions", schemaName);
            User = user;
            return Task.FromResult(response);
        }
    }
}
