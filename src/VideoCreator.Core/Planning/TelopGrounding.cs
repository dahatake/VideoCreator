using System.Text;
using System.Text.RegularExpressions;
using VideoCreator.Models;
using VideoCreator.Selection;

namespace VideoCreator.Planning;

/// <summary>Conservative lexical evidence, not a semantic truth classifier (FR-TEL-12).</summary>
public static partial class TelopGrounding
{
    public static bool Applies(Telop t) => t.Type is TelopType.Emphasis or TelopType.Hook or TelopType.Headline or TelopType.Counter;

    public static bool IsSeriesStructure(Telop t, SeriesInfo? series) =>
        series != null && t.Type == TelopType.Headline && series.Labels.Any(label =>
            new[] { $"{label}のおさらい", $"{label}につづく", $"Recap: {label}", $"Next: {label}",
                $"{label}回顾", $"待续：{label}", $"{label} 다시 보기", $"다음: {label}" }.Contains(t.Text));

    static string ClaimText(Telop t, SeriesInfo? series)
    {
        if (IsSeriesStructure(t, series)) return "";
        var text = t.Text;
        if (series != null)
            foreach (var label in series.Labels.OrderByDescending(x => x.Length))
                text = text.Replace(label, "", StringComparison.Ordinal);
        return text;
    }

    public static bool RequiresWords(Telop t, IEnumerable<string>? dictionary = null, SeriesInfo? series = null)
    {
        if (t.SummarySource != null && t.Type == TelopType.Headline) return false;
        var text = ClaimText(t, series);
        return Applies(t) && (Quantity().IsMatch(text.Normalize(NormalizationForm.FormKC))
            || Names(text).Count > 0 || (dictionary ?? []).Any(d => d.Length > 0 && text.Contains(d, StringComparison.Ordinal)));
    }

    public static List<Word> Evidence(Telop t, IReadOnlyList<Clip> clips, Transcript tr)
    {
        if (t.SourceWordIds.Count == 0 || t.SourceWordIds.Distinct().Count() != t.SourceWordIds.Count) return [];
        var first = tr.Words.FindIndex(w => w.Id == t.SourceWordIds[0]);
        if (first < 0 || first + t.SourceWordIds.Count > tr.Words.Count) return [];
        var words = tr.Words.Skip(first).Take(t.SourceWordIds.Count).ToList();
        if (!words.Select(w => w.Id).SequenceEqual(t.SourceWordIds)) return [];
        return words.All(w => clips.Any(c => w.T0 >= c.MasterIn - 0.15 && w.T1 <= c.MasterOut + 0.15)) ? words : [];
    }

    public static List<string> Problems(Telop t, IReadOnlyList<Clip> clips, Transcript tr, IEnumerable<string>? dictionary = null,
        SeriesInfo? series = null, bool variety = false)
    {
        if (t.SummarySource is { } range)
        {
            if (t.Type != TelopType.Headline || t.SourceWordIds.Count > 0 || t.Speaker != null)
                return ["概要文は見出しとして、個別の単語や話者に結び付けずに検証してください"];
            if (!double.IsFinite(range.T0) || !double.IsFinite(range.T1) || range.T0 < 0 || range.T1 <= range.T0
                || range.T1 > clips.Sum(c => c.Length) + 0.01 || t.Start < range.T0 - 0.01 || t.End > range.T1 + 0.01)
                return ["概要文の根拠区間が表示区間と一致しません"];
            var summarySource = SceneDescriptionPlanner.SourceText(range.T0, range.T1, clips, tr);
            if (string.IsNullOrWhiteSpace(summarySource)) return ["概要文の根拠区間に発話がありません"];
            var problem = SceneDescriptionPlanner.Problem(t.Text, summarySource, tr.Language, SceneDescriptionPlanner.HardMaxDescriptionWidth,
                varietyReaction: variety && IsNegatedReaction(t.Text));
            return problem == null ? [] : [problem];
        }
        var words = Evidence(t, clips, tr);
        var problems = new List<string>();
        bool claim = RequiresWords(t, dictionary, series);
        if ((claim || t.Speaker != null || t.SourceWordIds.Count > 0) && words.Count == 0)
            problems.Add("根拠発話は区間内の連続した単語IDで指定してください");
        if (words.Count == 0) return problems;
        if (t.Speaker != null && words.Any(w => w.Speaker != t.Speaker))
            problems.Add("テロップと根拠発話の話者が異なります");
        if (!Applies(t)) return problems;
        var text = ClaimText(t, series);
        var source = VideoLanguages.JoinWords(words.Select(w => w.Text), tr.Language);
        foreach (var name in Names(text).Concat((dictionary ?? []).Where(d => d.Length > 0 && text.Contains(d, StringComparison.Ordinal))).Distinct())
            if (!source.Normalize(NormalizationForm.FormKC).Contains(name.Normalize(NormalizationForm.FormKC), StringComparison.OrdinalIgnoreCase))
                problems.Add($"「{name}」は根拠発話にありません");
        // A bag of numbers cannot prove their subject/unit relationship. Require an uninterrupted normalized phrase.
        if (Quantity().IsMatch(text.Normalize(NormalizationForm.FormKC)) && !Canonical(source).Contains(Canonical(text), StringComparison.Ordinal))
            problems.Add("数字・単位・対象の組み合わせを根拠発話で確認できません");
        return problems;
    }

    public static Telop Bind(Telop t, IReadOnlyList<Clip> clips, Transcript tr, IEnumerable<string>? dictionary = null, SeriesInfo? series = null)
    {
        if (!Applies(t) || t.SummarySource != null || t.SourceWordIds.Count > 0) return t;
        var claim = Canonical(t.Text);
        if (claim.Length == 0) return t;
        var mapped = TelopBuilder.MapWords(clips, tr);
        var candidates = new List<(Telop Telop, double Distance, int WordCount, double Start)>();
        foreach (var sentence in tr.Sentences)
        {
            var sentenceWords = tr.Words.Skip(sentence.FirstWord).Take(sentence.LastWord - sentence.FirstWord + 1).ToList();
            for (var clipIndex = 0; clipIndex < clips.Count; clipIndex++)
            {
                var clip = clips[clipIndex];
                for (var first = 0; first < sentenceWords.Count; first++)
                {
                    if (!Inside(sentenceWords[first], clip)) continue;
                    var source = new StringBuilder();
                    for (var last = first; last < sentenceWords.Count && Inside(sentenceWords[last], clip); last++)
                    {
                        source.Append(sentenceWords[last].Text);
                        if (!Canonical(source.ToString()).Contains(claim, StringComparison.Ordinal)) continue;
                        var words = sentenceWords.Skip(first).Take(last - first + 1).ToList();
                        var bound = t with { SourceWordIds = words.Select(w => w.Id).ToList() };
                        if (Problems(bound, clips, tr, dictionary, series).Count > 0) continue;
                        var firstMapped = mapped.FirstOrDefault(m => m.ClipIndex == clipIndex && m.Word.Id == words[0].Id);
                        var lastMapped = mapped.FirstOrDefault(m => m.ClipIndex == clipIndex && m.Word.Id == words[^1].Id);
                        if (firstMapped == null || lastMapped == null) continue;
                        candidates.Add((bound, Distance(firstMapped.Start, lastMapped.End, t.Start, t.End), words.Count, firstMapped.Start));
                        break;
                    }
                }
            }
        }
        return candidates.OrderBy(x => x.Distance).ThenBy(x => x.WordCount).ThenBy(x => x.Start)
            .Select(x => x.Telop).FirstOrDefault() ?? t;

        static bool Inside(Word word, Clip clip) => word.T0 >= clip.MasterIn - 0.15 && word.T1 <= clip.MasterOut + 0.15;
        static double Distance(double start, double end, double targetStart, double targetEnd) =>
            end < targetStart ? targetStart - end : targetEnd < start ? start - targetEnd : 0;
    }

    public static bool NegationDropped(Telop t, IReadOnlyList<Clip> clips, Transcript tr, bool variety = false)
    {
        if (!Applies(t) || HasNegation(t.Text) || variety && IsNegatedReaction(t.Text)) return false;
        if (t.SummarySource is not { } range)
            return HasNegation(VideoLanguages.JoinWords(Evidence(t, clips, tr).Select(w => w.Text), tr.Language));
        if (!variety || t.Type != TelopType.Headline)
            return HasNegation(SceneDescriptionPlanner.SourceText(range.T0, range.T1, clips, tr));

        var sentences = CandidateValidator.SentencesOf(tr, SceneDescriptionPlanner.SourceSpans(range.T0, range.T1, clips)).ToList();
        if (!HasNegation(VideoLanguages.JoinWords(sentences.Select(s => s.Text), tr.Language))) return false;
        // A complete affirmative source sentence confirms the headline; unrelated negation elsewhere does not.
        var headline = TrimSentenceEnd(t.Text);
        return headline.Length == 0 || !sentences.Any(s => !HasNegation(s.Text)
            && string.Equals(TrimSentenceEnd(s.Text), headline, StringComparison.OrdinalIgnoreCase));

        static string TrimSentenceEnd(string text) => text.Trim().TrimEnd('。', '.', '！', '!', '？', '?').TrimEnd();
    }

    static bool IsNegatedReaction(string text) =>
        ReactionEnd().IsMatch(text) && (HasNegation(text) || VarietyNegation().IsMatch(text));

    [GeneratedRegex(@"[!！]*[?？][!?！？]*\s*$")]
    private static partial Regex ReactionEnd();

    [GeneratedRegex(@"(?:で|では)なく|(?:せ|れ|ら|か|き|し|でき)ぬ")]
    private static partial Regex VarietyNegation();

    static List<string> Names(string text) => JapaneseText.ProperTokens(text)
        .Concat(LatinName().Matches(text.Normalize(NormalizationForm.FormKC)).Select(m => m.Value))
        .Where(n => n is not ("DAY" or "day")).Distinct().ToList();

    static string Canonical(string text)
    {
        text = text.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
        text = Regex.Replace(text, @"(?:¥|￥)\s*([0-9,]+)", "$1円");
        text = Regex.Replace(text, @"day\s*([0-9]+)", "$1日", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"-(?=[0-9])", "minus");
        text = Quantity().Replace(text, m =>
        {
            var token = m.Value.Replace(",", "");
            if (decimal.TryParse(token, System.Globalization.NumberStyles.AllowDecimalPoint, System.Globalization.CultureInfo.InvariantCulture, out var number))
                return number.ToString("G29", System.Globalization.CultureInfo.InvariantCulture).Replace(".", "decimal", StringComparison.Ordinal);
            return JapaneseText.ParseNumber(token)?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? token;
        });
        text = Regex.Replace(text, @"[はがをにでとの]", "");
        return string.Concat(text.Where(c => !char.IsWhiteSpace(c) && !char.IsPunctuation(c)));
    }

    [GeneratedRegex(@"[0-9][0-9,.]*[万億兆千百十]?(?:[0-9]+[万億兆千百十]?)*|[〇一二三四五六七八九十百千万億兆]+")]
    private static partial Regex Quantity();

    [GeneratedRegex(@"[A-Za-z][A-Za-z0-9\-']*")]
    private static partial Regex LatinName();

    /// <summary>Says no (〜ない、〜ません、〜ず): S-09 / H-11 keep it, and auto-repair never drops it.</summary>
    public static bool HasNegation(string text) => Negation().IsMatch(text);

    [GeneratedRegex(@"ない|なかった|なかっ|ません|じゃない|ではない|(?:せ|れ|ら|か|き|し|でき)ず|\b(?:not|never|no|cannot|can't|don't|doesn't|didn't|isn't|aren't|wasn't|weren't|won't|wouldn't|shouldn't)\b|不是|没有|不能|不要|아니|않|못", RegexOptions.IgnoreCase)]
    private static partial Regex Negation();
}
