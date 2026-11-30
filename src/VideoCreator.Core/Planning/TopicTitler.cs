using System.Text;
using System.Text.RegularExpressions;
using VideoCreator.Models;

namespace VideoCreator.Planning;

/// <summary>
/// Titles for a stretch of talk taken from the transcript itself (grounded by construction) when no AI title is available or the AI's was rejected.
/// A chapter's first line is often 「はい」「なんですけど」 — a backchannel or a trailing filler — so it is used only when it carries content;
/// otherwise the most representative line of the chapter (terms weighted by how special they are to it) is, and failing that its key words.
/// </summary>
public sealed partial class TopicTitler
{
    readonly Transcript tr;
    readonly List<Dictionary<string, int>> words;
    readonly Dictionary<string, int> docFreq = [];

    public TopicTitler(Transcript tr)
    {
        this.tr = tr;
        words = tr.Sentences.Select(s => Words(s.Text)).ToList();
        foreach (var w in words) foreach (var k in w.Keys) docFreq[k] = docFreq.GetValueOrDefault(k) + 1;
    }

    // fillers that cannot start a real word are stripped anywhere; short ambiguous ones (「ま」「で」「もう」…「まず」「でも」) only when set off by punctuation or a space
    [GeneratedRegex(@"^(?:(?:はい|ええ|うん|えっと|えーっと|えー|あのー|あのう|なんですけど|なんですが|ですけど)[、，。 　\-ー!！?？…]*|(?:そうですね|そう|あの|あー|あ|まあ|まぁ|ま|で|じゃあ|ね|ほら|もう|けど)[、，。 　\-ー!！?？…]+)+")]
    private static partial Regex LeadingFiller();

    [GeneratedRegex(@"[\p{IsCJKUnifiedIdeographs}々]{2,}|[ァ-ヴー]{2,}|[A-Za-z][A-Za-z0-9]+")]
    private static partial Regex ContentWord();

    static readonly HashSet<string> Stop = ["今日", "最近", "感じ", "思い", "気持ち", "本当", "全然", "結構", "普通", "一応", "自分", "今回", "今度", "時間", "ところ", "ちょっと", "とても", "やっぱり", "こと", "もの"];

    static Dictionary<string, int> Words(string text)
    {
        var d = new Dictionary<string, int>();
        foreach (Match m in ContentWord().Matches(text.Normalize(NormalizationForm.FormKC)))
        {
            var v = m.Value.ToLowerInvariant();
            if (!Stop.Contains(v)) d[v] = d.GetValueOrDefault(v) + 1;
        }
        return d;
    }

    /// <summary>The line without its leading backchannel/filler, or "" when nothing with content is left.</summary>
    public static string Substance(string text)
    {
        var t = text.Trim();
        var m = LeadingFiller().Match(t);
        if (m.Success) t = t[m.Length..];
        t = t.Trim('、', '，', '。', ' ', '　');
        return JapaneseText.DisplayWidth(t) >= 8 && Words(t).Count > 0 ? t : "";
    }

    static bool Usable(string text) => Substance(text).Length > 0 && !JapaneseText.StartsWithDemonstrative(text);

    /// <summary>Title for sentences a..b (inclusive).</summary>
    public string For(int a, int b)
    {
        int n = tr.Sentences.Count;
        if (n == 0) return "";
        a = Math.Clamp(a, 0, n - 1); b = Math.Clamp(b, a, n - 1);
        // an announcing first line (「続いては、〜です」) is the best title there is, so long as it says something
        if (Usable(tr.Sentences[a].Text)) return SeriesPlanner.TitleFromSentence(Substance(tr.Sentences[a].Text));
        var tf = new Dictionary<string, int>();
        for (int i = a; i <= b; i++) foreach (var (k, v) in words[i]) tf[k] = tf.GetValueOrDefault(k) + v;
        double Weight(string k) => tf[k] * Math.Log(1 + (double)n / (1 + docFreq.GetValueOrDefault(k)));
        int best = -1; double bv = 0;
        for (int i = a; i <= b; i++)
        {
            if (!Usable(tr.Sentences[i].Text) || words[i].Count == 0) continue;
            // a title is a short subject, not a long ramble: normalise by length, and mildly prefer earlier lines
            double v = words[i].Keys.Sum(Weight) / Math.Sqrt(Math.Max(8, JapaneseText.DisplayWidth(tr.Sentences[i].Text))) * (1 - 0.1 * (i - a) / Math.Max(1, b - a));
            if (v > bv) { bv = v; best = i; }
        }
        if (best >= 0) return SeriesPlanner.TitleFromSentence(Substance(tr.Sentences[best].Text));
        var keys = tf.Keys.OrderByDescending(Weight).ThenBy(k => k, StringComparer.Ordinal).Take(3).ToList();
        if (keys.Count > 0) return SeriesPlanner.TitleFromSentence(string.Join("・", keys));
        return SeriesPlanner.TitleFromSentence(tr.Sentences[a].Text);
    }
}
