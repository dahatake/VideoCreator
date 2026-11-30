using VideoCreator.Models;
using VideoCreator.Selection;

namespace VideoCreator.Tests;

/// <summary>Proper nouns the recogniser wrote by sound (「おーぱす」→「Opus」), confirmed by a page the web search returned.</summary>
public sealed class TermSearchTests
{
    static Transcript Tr(params string[] words)
    {
        var ws = words.Select((w, i) => new Word($"w{i}", i * 0.4, (i + 1) * 0.4, w, 1)).ToList();
        return new Transcript { Provider = "fixed", Duration = 10, Words = ws, Sentences = [new Sentence(0, 0, ws.Count * 0.4, string.Concat(words), 1, 0, ws.Count - 1)] };
    }

    static WebSearchReply Reply(string terms, params string[] urls) =>
        new($$"""{"topic":"生成AI","terms":{{terms}}}""", urls.Select(u => new WebSource(u, "公式")).ToList());

    [Fact] // the form is spread over recogniser words: the spelling goes into the first, the others keep their id and time with an empty text
    public void Apply_rewrites_a_name_spread_over_words_and_keeps_ids_and_times()
    {
        var tr = Tr("それは", "おー", "ぱす", "が", "エム", "エー", "アイ", "です");
        var fixes = new[] { new TermFix("おーぱす", "Opus", "https://x.example/a"), new TermFix("エムエーアイ", "MAI", "https://x.example/b") };
        var (res, counts) = TermSearch.Apply(tr, fixes);
        Assert.Equal(["それは", "Opus", "", "が", "MAI", "", "", "です"], res.Words.Select(w => w.Text));
        Assert.Equal(tr.Words.Select(w => (w.Id, w.T0, w.T1)), res.Words.Select(w => (w.Id, w.T0, w.T1)));
        Assert.Equal("それはOpusがMAIです", res.Sentences.Single().Text);
        Assert.Equal([1, 1], counts.Values);
    }

    [Fact]
    public void Apply_handles_a_form_inside_one_word_and_repeated_forms()
    {
        var tr = Tr("これはおーぱすと", "おーぱす", "です");
        var (res, counts) = TermSearch.Apply(tr, [new TermFix("おーぱす", "Opus", "https://x.example/a")]);
        Assert.Equal(["これはOpusと", "Opus", "です"], res.Words.Select(w => w.Text));
        Assert.Equal(2, counts.Values.Single());
        Assert.Same(tr, TermSearch.Apply(tr, [new TermFix("ぴーえむ", "PM", "https://x.example/a")]).Transcript);
    }

    [Fact] // a fix is kept only with a page the search itself returned, a form really in the transcript, and a short single name
    public void Build_keeps_only_verified_fixes()
    {
        var tr = Tr("今日は", "おーぱす", "と", "エムエーアイ", "の話");
        var terms = """
        [{"heard":["おーぱす"],"text":"Opus","source_url":"https://www.anthropic.com/claude/opus","source_title":"Claude Opus"},
         {"heard":["エムエーアイ"],"text":"MAI","source_url":"https://made-up.example/mai","source_title":"x"},
         {"heard":["じーぴーてぃー"],"text":"GPT","source_url":"https://www.anthropic.com/claude/opus","source_title":"x"},
         {"heard":["は"],"text":"Ha","source_url":"https://www.anthropic.com/claude/opus","source_title":"x"},
         {"heard":["おーぱす"],"text":"Opus","source_url":"https://www.anthropic.com/claude/opus","source_title":"dup"}]
        """;
        var (fixes, notes) = TermSearch.Build(Reply(terms, "https://anthropic.com/claude/opus?utm=1"), tr);
        var fix = Assert.Single(fixes!);
        Assert.Equal(("おーぱす", "Opus", "https://anthropic.com/claude/opus?utm=1"), (fix.Heard, fix.Text, fix.SourceUrl));
        Assert.Contains(notes, n => n.Contains("検索結果に無い出典"));
        Assert.Contains(notes, n => n.Contains("書き起こしにない"));
    }

    [Fact] // registered names and unreadable answers are not applied; an unreadable reply is not a "searched, nothing found"
    public void Build_skips_registered_names_and_unreadable_replies()
    {
        var tr = Tr("今日は", "おーぱす", "の話");
        var terms = """[{"heard":["おーぱす"],"text":"Opus","source_url":"https://a.example/x","source_title":"x"}]""";
        var (fixes, _) = TermSearch.Build(Reply(terms, "https://a.example/x"), tr, ["おーぱす"]);
        Assert.Empty(fixes!);
        Assert.Null(TermSearch.Build(new WebSearchReply("not json", []), tr).Fixes);
    }
}
