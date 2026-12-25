using VideoCreator.Models;

namespace VideoCreator.Planning;

public static class CaptionText
{
    public static string Normalize(string text, string language) =>
        language == "ja-JP" ? JapaneseText.NormalizeTelop(text) : text.Trim();

    public static string Join(IEnumerable<string> words, string language) =>
        Normalize(language is "ja-JP" or "zh-CN" ? JoinSpacingLatin(words) : VideoLanguages.JoinWords(words, language), language);

    /// <summary>True between two recognised words that are both Latin at the seam (「Azure」「Functions」). Japanese/Chinese join words without spaces,
    /// which would run the English words together into one token a line can never break (「AzureFunctionsSkill」); a subtitler writes them spaced.</summary>
    public static bool LatinSeam(string previous, string next) =>
        previous.Length > 0 && next.Length > 0 && char.IsAsciiLetter(Half(previous[^1])) && char.IsAsciiLetter(Half(next[0]));

    static char Half(char c) => c is >= 'Ａ' and <= 'Ｚ' or >= 'ａ' and <= 'ｚ' ? (char)(c - 0xFEE0) : c;

    static string JoinSpacingLatin(IEnumerable<string> words)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var w in words)
        {
            if (w.Length == 0) continue;
            if (sb.Length > 0 && LatinSeam(sb[^1].ToString(), w)) sb.Append(' ');
            sb.Append(w);
        }
        return sb.ToString();
    }

    public static double BreakCost(string previous, string next, string language) =>
        language == "ja-JP" ? JapaneseText.TokenBreakCost(previous, next)
        : previous.Length > 0 && next.Length > 0 && (JapaneseText.NoLineStart.Contains(next[0]) || JapaneseText.NoLineEnd.Contains(previous[^1]))
            ? JapaneseText.Forbidden : 0;

    public static List<string> WrapLines(string text, double maxWidth, int maxLines, string language, IReadOnlyList<string>? keep = null)
    {
        if (language is "ja-JP" or "zh-CN") return JapaneseText.WrapLines(text, maxWidth, maxLines, keep);
        text = JapaneseText.KinsokuSafe(text);
        if (maxLines <= 1 || JapaneseText.DisplayWidth(text) <= maxWidth) return [text];
        var choices = Enumerable.Range(1, Math.Max(0, text.Length - 1))
            .Where(i => char.IsWhiteSpace(text[i]) && !char.IsWhiteSpace(text[i - 1]) && !JapaneseText.InsideTerm(text, i, keep, maxWidth))
            .Select(i => (Left: text[..i].TrimEnd(), Right: text[i..].TrimStart()))
            .Where(x => x.Left.Length > 0 && x.Right.Length > 0 && !JapaneseText.NoLineStart.Contains(x.Right[0]) && !JapaneseText.NoLineEnd.Contains(x.Left[^1]))
            .Select(x => (x.Left, x.Right, Wl: JapaneseText.DisplayWidth(x.Left), Wr: JapaneseText.DisplayWidth(x.Right)))
            .OrderBy(x => Math.Max(0, x.Wl - maxWidth) + Math.Max(0, x.Wr - maxWidth))
            .ThenBy(x => Math.Abs(x.Wl - x.Wr)).ToList();
        return choices.Count == 0 ? [text] : [choices[0].Left, choices[0].Right];
    }
}
