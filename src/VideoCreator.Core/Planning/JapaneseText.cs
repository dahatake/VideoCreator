using System.Text;
using System.Text.RegularExpressions;

namespace VideoCreator.Planning;

/// <summary>Japanese text rules used by telops (C-3, FR-TEL-03) and the faithfulness check (FR-TEL-09 / H-07).</summary>
public static partial class JapaneseText
{
    static readonly HashSet<string> Particles =
    [
        "は", "が", "を", "に", "で", "と", "の", "も", "へ", "や", "か", "ね", "よ", "な", "わ", "さ", "ぞ", "ぜ",
        "から", "まで", "より", "けど", "けれど", "ので", "のに", "って", "には", "では", "とは", "でも", "のは", "のが", "のを", "だけ", "だけで", "しか", "など", "ても", "でした", "です", "ます", "ません",
    ];
    /// <summary>
    /// 行頭禁則 (JIS X 4051): closing brackets cl-02, hyphens cl-03, dividing punctuation cl-04, middle dots cl-05, full stops cl-06,
    /// commas cl-07, inseparable cl-08, iteration marks cl-09, prolonged sound mark cl-10, small kana cl-11, postfixed units cl-18.
    /// </summary>
    public const string NoLineStart = "、。，．,.・･：；:;？！?!‼⁇⁈⁉）」』】〕〉》］｝〙〗〟’”)]}｠»｣‐゠–〜～ーｰ々〻ゝゞヽヾ" +
        "ぁぃぅぇぉっゃゅょゎゕゖァィゥェォッャュョヮヵヶㇰㇱㇲㇳㇴㇵㇶㇷㇸㇹㇺㇻㇼㇽㇾㇿｧｨｩｪｫｯｬｭｮ…‥%％‰℃°′″";
    /// <summary>行末禁則 (JIS X 4051): opening brackets cl-01 and prefixed currency/number signs cl-19.</summary>
    public const string NoLineEnd = "（「『【〔〈《［｛〘〖〝‘“([{｟«｢￥＄¥$＃#№";
    /// <summary>Marks that may be dropped from the head / tail of any displayed text without losing a word (letters, ー, small kana and prefixed ¥/$/# are never touched).</summary>
    const string DroppableHead = "、。，．・･：；？！‼⁇⁈⁉）」』】〕〉》］｝〙〗〟’”)]}｠»｣…‥";
    const string DroppableTail = "（「『【〔〈《［｛〘〖〝‘“([{｟«｢";
    /// <summary>Counters/units that must stay with the number before them (分離禁止: 「100｜円」).</summary>
    const string Counters = "円万億兆千百十個人回年月日時分秒歳本枚台件杯匹頭冊着足品点倍位度割番階号代周週種問曲話kKmMgGcC";
    /// <summary>Auxiliaries/suffixes that belong to the previous word; a caption starting with them reads as a broken word (「行き｜ました」).</summary>
    static readonly HashSet<string> Attached =
    [
        "た", "だ", "て", "ない", "なかった", "たい", "たかった", "れる", "られる", "せる", "させる", "ちゃう", "ちゃった", "じゃう", "てる", "てた",
        "ました", "まして", "ませ", "まし", "だった", "でしょ", "でしょう", "だろう", "ですか", "ですね", "ですよ", "ますか", "ますね", "ますよ", "ましょう",
    ];
    const string Punct = "、。，．！？!?…";

    /// <summary>Netflix-style counting: full-width = 1, half-width = 0.5 (S-02).</summary>
    public static double DisplayWidth(string s)
    {
        double w = 0;
        foreach (var c in s) w += c < 0x2E80 || (c >= 0xFF61 && c <= 0xFFDC) ? 0.5 : 1;
        return w;
    }

    /// <summary>Telop display text: half-width digits/latin (look tighter on screen), drop 。, 、 -> full-width space.</summary>
    public static string NormalizeTelop(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
        {
            if (c is >= '０' and <= '９' or >= 'Ａ' and <= 'Ｚ' or >= 'ａ' and <= 'ｚ') sb.Append((char)(c - 0xFEE0));
            else if (c == '。') continue;
            else if (c == '、' || c == ',') sb.Append('　');
            else sb.Append(c);
        }
        return MultiSpace().Replace(sb.ToString(), "　").Trim('　', ' ');
    }

    public static bool IsPunct(string token) => token.Length > 0 && token.All(c => Punct.Contains(c));
    public static bool IsParticle(string token) => Particles.Contains(token);
    public static bool CanStartLine(string token) => token.Length > 0 && !NoLineStart.Contains(token[0]) && !IsParticle(token) && !Attached.Contains(token);
    public static bool CanEndLine(string token) => token.Length > 0 && !EndsBadly(token);

    /// <summary>The text ends with a 行末禁則 mark; 「C#」「F#」 end with # as part of the name, not as a prefixed number sign.</summary>
    static bool EndsBadly(string text) => NoLineEnd.Contains(text[^1])
        && !(text[^1] is '#' or '＃' && text.Length > 1 && char.IsAsciiLetter(text[^2]));

    /// <summary>Particles that also work as a sentence-opening conjunction (「。で、えっと」「。でも」): fine at the head of a caption right after 。？！.</summary>
    static readonly HashSet<string> Conjunctions = ["で", "でも", "では", "と", "が", "けど", "けれど", "ので"];
    public static bool CanStartSentence(string token) => Conjunctions.Contains(token);
    /// <summary>Conjunctions that the recogniser may split at a leading 「だ」「で」 (「だ｜って」): judged on the displayed caption head.</summary>
    static readonly string[] OpeningConjunctions = ["だって", "だから", "だけど", "だけれど", "だったら", "だとしたら", "ですから", "でしたら"];
    public static bool OpensSentence(string text) => OpeningConjunctions.Any(c => text.StartsWith(c, StringComparison.Ordinal));
    public static bool EndsSentence(string token) => token.Length > 0 && "。！？!?".Contains(token[^1]);

    /// <summary>Words that open with a particle's letter but are whole words (相づち 「はい」, 「なりたて」の「なり」, 「できる」…): a caption starting with one is no left-over particle.
    /// The recogniser often splits them into tokens (は｜い, な｜り｜たて), so this is judged on the displayed text, not on the first token.</summary>
    static readonly string[] WordInitial =
    [
        "はい", "はあ", "はぁ", "はー", "へえ", "へぇ", "へー", "なるほど", "なんか", "なんて", "なんで", "なんだ", "なんと", "なにか", "なに", "なぜ",
        "なる", "なり", "なれ", "なっ", "なかっ", "なお", "できる", "できな", "でき", "とても", "とにかく", "ともかく", "もう", "もし", "もちろん", "もっと", "もっ",
        "よく", "よう", "よろしく", "やっぱ", "やはり", "やって", "やっ", "やる", "やり", "やれ", "わかる", "わから", "わかり", "わかっ", "わかん", "かなり",
    ];
    public static bool StartsWord(string displayed)
    {
        var s = displayed.TrimStart('　', ' ');
        return WordInitial.Any(w => s.StartsWith(w, StringComparison.Ordinal));
    }

    /// <summary>A break the layout must not make unless nothing else fits (kinsoku / inseparable).</summary>
    public const double Forbidden = 60;
    /// <summary>Starting a caption with a particle/auxiliary: avoided like kinsoku, but when every option breaks a rule this is the lesser evil.</summary>
    public const double Detached = 30;

    enum Kind { Other, Space, Hiragana, Katakana, Kanji, Digit, Latin }

    static Kind KindOf(char c) => c switch
    {
        ' ' or '　' => Kind.Space,
        >= 'ぁ' and <= 'ゖ' => Kind.Hiragana,
        >= 'ァ' and <= 'ヺ' or 'ー' or >= 'ｦ' and <= 'ﾟ' => Kind.Katakana,
        >= '0' and <= '9' or >= '０' and <= '９' => Kind.Digit,
        >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= 'Ａ' and <= 'Ｚ' or >= 'ａ' and <= 'ｚ' => Kind.Latin,
        >= '一' and <= '鿿' or '々' or '〆' or '〇' => Kind.Kanji,
        _ => Kind.Other,
    };

    static bool IsNumeral(char c) => KindOf(c) == Kind.Digit || "〇一二三四五六七八九十百千万億兆".Contains(c);

    /// <summary>
    /// Cost of a line/caption break between the characters <paramref name="a"/> and <paramref name="b"/> (0 = ideal):
    /// JIS X 4051 kinsoku and 分離禁止 are <see cref="Forbidden"/>; otherwise the character-class transition approximates a 文節 boundary
    /// (hiragana → kanji/katakana usually starts a new phrase; kanji → hiragana is usually 送り仮名 or an attached particle).
    /// </summary>
    public static double BreakPenalty(char a, char b)
    {
        if (NoLineStart.Contains(b) || NoLineEnd.Contains(a)) return Forbidden;
        var ka = KindOf(a); var kb = KindOf(b);
        if (ka == Kind.Digit && (kb == Kind.Digit || b is ',' or '.' or '，' or '．')) return Forbidden;
        if (IsNumeral(a) && Counters.Contains(b)) return Forbidden;
        if (ka == Kind.Latin && kb == Kind.Latin) return Forbidden;
        if (ka == Kind.Space || kb == Kind.Space || "、。，．！？!?…".Contains(a) || "）」』】〕〉》］｝”’".Contains(a)) return 0;
        if (NoLineEnd.Contains(b)) return 1;
        // a word followed by は/が/を/の… : the hiragana is almost always its particle (「パワープラットフォーム｜の話」)
        if (ka is Kind.Kanji or Kind.Katakana or Kind.Latin or Kind.Digit && "はがをにでとのもへや".Contains(b)) return 20;
        return (ka, kb) switch
        {
            (Kind.Hiragana, Kind.Kanji or Kind.Katakana or Kind.Digit or Kind.Latin) => 2,
            (Kind.Kanji, Kind.Katakana) or (Kind.Katakana, Kind.Kanji) or (Kind.Digit or Kind.Latin, Kind.Kanji or Kind.Katakana) => 4,
            (Kind.Hiragana, Kind.Hiragana) => 5,
            (Kind.Kanji, Kind.Kanji) => 6,
            (Kind.Kanji or Kind.Katakana or Kind.Digit or Kind.Latin, Kind.Hiragana) => 8,
            (Kind.Katakana, Kind.Katakana) => 10,
            _ => 4,
        };
    }

    /// <summary>True when the break lies inside one katakana / Latin / number word that ASR split into tokens (「パワープ｜ラットフォーム」).</summary>
    public static bool InsideWord(string prev, string next)
    {
        if (prev.Length == 0 || next.Length == 0) return false;
        var (ka, kb) = (KindOf(prev[^1]), KindOf(next[0]));
        return ka == kb && ka is Kind.Katakana or Kind.Latin or Kind.Digit;
    }

    /// <summary>True when position <paramref name="k"/> of <paramref name="text"/> falls strictly inside an occurrence of one of <paramref name="terms"/>
    /// (registered proper nouns, case-insensitive): a line, caption or reveal break there would show the noun cut (「Ignit｜e」「畠｜山」).
    /// A term wider than <paramref name="lineWidth"/> cannot stay on one line: a break at one of its own spaces (「Azure Functions｜hosted skills」) is allowed.</summary>
    public static bool InsideTerm(string text, int k, IReadOnlyList<string>? terms, double lineWidth = double.PositiveInfinity)
    {
        if (terms == null || k <= 0 || k >= text.Length) return false;
        bool atSpace = text[k - 1] is ' ' or '　' || text[k] is ' ' or '　';
        foreach (var term in terms)
        {
            if (term.Length < 2) continue;
            if (atSpace && DisplayWidth(term) > lineWidth) continue;
            for (int a = text.IndexOf(term, StringComparison.OrdinalIgnoreCase); a >= 0 && a < k; a = text.IndexOf(term, a + 1, StringComparison.OrdinalIgnoreCase))
                if (k < a + term.Length) return true;
        }
        return false;
    }

    /// <summary>Cost of starting a new caption with token <paramref name="next"/> after token <paramref name="prev"/> (ASR words): token rules + character rules.</summary>
    public static double TokenBreakCost(string prev, string next)
    {
        if (prev.Length == 0 || next.Length == 0) return 0;
        var c = BreakPenalty(prev[^1], next[0]);
        // two recognised English words (「Azure」「Functions」) are two words, like a space between them; a break there is allowed but not sought
        if (c >= Forbidden && KindOf(prev[^1]) == Kind.Latin && KindOf(next[0]) == Kind.Latin) return 6;
        if (c >= Forbidden) return c;
        if (IsParticle(next) || Attached.Contains(next)) return Detached;
        // no Japanese word starts with ん, and a hiragana る right after a word is its inflection (「やって｜るんです」)
        if (next[0] == 'ん' || next[0] == 'る' && KindOf(prev[^1]) is Kind.Hiragana or Kind.Kanji) return Detached;
        if (IsParticle(prev) || prev.Length > 1 && IsParticle(prev[^1].ToString()) && KindOf(prev[^2]) != Kind.Hiragana) c = Math.Min(c, 1);   // 文節 ends after a particle
        if (BreakScore(prev) >= 3) c = 0;
        return c;
    }

    /// <summary>Kinsoku cost of breaking <paramref name="text"/> at <paramref name="k"/> into the trimmed <paramref name="left"/> / <paramref name="right"/>:
    /// at a space between two Latin words or numbers (「Azure Functions｜hosted」) the line may break, as in English; inside one it may not.</summary>
    static double SeamPenalty(string left, string right, string text, int k)
    {
        var c = BreakPenalty(left[^1], right[0]);
        bool atSpace = text[k - 1] is ' ' or '　' || text[k] is ' ' or '　';
        return c >= Forbidden && atSpace && !NoLineStart.Contains(right[0]) && !NoLineEnd.Contains(left[^1]) ? 0 : c;
    }

    /// <summary>
    /// Splits caption text into at most <paramref name="maxLines"/> (1..2) lines of ≤ <paramref name="maxWidth"/>, breaking only where kinsoku allows,
    /// preferring 文節 boundaries and balanced (slightly bottom-heavy) lines. Text that fits stays on one line.
    /// Never breaks inside one of <paramref name="keep"/> (registered proper nouns).
    /// </summary>
    public static List<string> WrapLines(string text, double maxWidth, int maxLines, IReadOnlyList<string>? keep = null)
    {
        text = KinsokuSafe(text);
        if (maxLines <= 1 || text.Length < 2 || DisplayWidth(text) <= maxWidth) return [text];
        int best = -1; double bestCost = double.PositiveInfinity;
        for (int k = 1; k < text.Length; k++)
        {
            if (char.IsLowSurrogate(text[k])) continue;
            var left = text[..k].TrimEnd(' ', '　'); var right = text[k..].TrimStart(' ', '　');
            if (left.Length == 0 || right.Length == 0) continue;
            // kinsoku outranks fit and balance: a break that breaks a rule is never an option (the line then runs long and the font shrinks)
            if (SeamPenalty(left, right, text, k) >= Forbidden || InsideTerm(text, k, keep, maxWidth)) continue;
            double wl = DisplayWidth(left), wr = DisplayWidth(right);
            // splitting a word across lines reads worse than shrinking a slightly long line
            double cost = BreakPenalty(text[k - 1], text[k]) + (InsideWord(text[..k], text[k..]) ? 30 : 0) + Math.Abs(wl - wr) * 0.6 + (wl > wr ? 0.5 : 0)
                + (Math.Max(0, wl - maxWidth) + Math.Max(0, wr - maxWidth)) * 12;
            if (cost < bestCost) { bestCost = cost; best = k; }
        }
        return best < 0 ? [text] : [text[..best].TrimEnd(' ', '　'), text[best..].TrimStart(' ', '　')];
    }

    /// <summary>Like <see cref="WrapLines"/> but into up to three balanced lines, for text that does not fit two lines at the smallest readable size.</summary>
    public static List<string> WrapThreeLines(string text, double maxWidth, IReadOnlyList<string>? keep = null)
    {
        text = KinsokuSafe(text);
        if (text.Length < 3 || DisplayWidth(text) <= maxWidth) return [text];
        var breakCost = new double[text.Length];
        for (int k = 1; k < text.Length; k++)
            breakCost[k] = BreakPenalty(text[k - 1], text[k]) + (InsideWord(text[..k], text[k..]) ? 30 : 0);
        char[] blank = [' ', '　'];
        List<string>? best = null; double bestCost = double.PositiveInfinity;
        for (int k1 = 1; k1 < text.Length - 1; k1++)
        {
            if (char.IsLowSurrogate(text[k1]) || InsideTerm(text, k1, keep, maxWidth)) continue;
            for (int k2 = k1 + 1; k2 < text.Length; k2++)
            {
                if (char.IsLowSurrogate(text[k2]) || InsideTerm(text, k2, keep, maxWidth)) continue;
                string a = text[..k1].TrimEnd(blank), b = text[k1..k2].Trim(blank), c = text[k2..].TrimStart(blank);
                if (a.Length == 0 || b.Length == 0 || c.Length == 0) continue;
                if (SeamPenalty(a, b, text, k1) >= Forbidden || SeamPenalty(b, c, text, k2) >= Forbidden) continue;
                double wa = DisplayWidth(a), wb = DisplayWidth(b), wc = DisplayWidth(c);
                double cost = breakCost[k1] + breakCost[k2] + (Math.Abs(wa - wb) + Math.Abs(wb - wc)) * 0.6
                    + (Math.Max(0, wa - maxWidth) + Math.Max(0, wb - maxWidth) + Math.Max(0, wc - maxWidth)) * 60;
                if (cost < bestCost) { bestCost = cost; best = [a, b, c]; }
            }
        }
        return best ?? WrapLines(text, maxWidth, 2, keep);
    }

    /// <summary>Text as displayed: marks that would sit at a line start (closing brackets, 、, ！ …) or line end (opening brackets) are dropped from its edges.</summary>
    public static string KinsokuSafe(string text)
    {
        var t = text.Trim(' ', '　');
        for (int guard = 0; guard < 64 && t.Length > 0; guard++)
        {
            if (DroppableHead.Contains(t[0])) t = t[1..].TrimStart(' ', '　');
            else if (DroppableTail.Contains(t[^1])) t = t[..^1].TrimEnd(' ', '　');
            else break;
        }
        return t.Length == 0 ? text : t;
    }

    /// <summary>Kinsoku problems of a displayed caption (line starts/ends that JIS X 4051 forbids), for QA.</summary>
    public static IEnumerable<string> KinsokuViolations(IEnumerable<string> lines)
    {
        foreach (var l in lines.Select(l => l.Trim(' ', '　')).Where(l => l.Length > 0))
        {
            if (NoLineStart.Contains(l[0])) yield return $"行頭「{l[0]}」";
            if (EndsBadly(l)) yield return $"行末「{l[^1]}」";
        }
    }

    /// <summary>Score for breaking AFTER a token (higher is better).</summary>
    public static int BreakScore(string token)
    {
        if (token.Length == 0) return 0;
        if ("。！？!?".Contains(token[^1])) return 4;
        if ("、,…".Contains(token[^1])) return 3;
        if (IsParticle(token)) return 2;
        return 1;
    }

    static readonly string[] Demonstratives = ["それ", "あれ", "これ", "その", "あの", "この", "そこ", "あそこ", "そういう", "ああいう", "で、", "でも", "だから"];
    public static bool StartsWithDemonstrative(string sentence) => Demonstratives.Any(d => sentence.TrimStart('　', ' ').StartsWith(d, StringComparison.Ordinal));

    // ---- numbers: canonical integer values for "1万", "一万", "九千九百", "100", "1,000" ----
    const string KanjiDigits = "〇一二三四五六七八九";
    static readonly Dictionary<char, long> SmallUnits = new() { ['十'] = 10, ['百'] = 100, ['千'] = 1000 };
    static readonly Dictionary<char, long> BigUnits = new() { ['万'] = 10_000, ['億'] = 100_000_000, ['兆'] = 1_000_000_000_000 };

    public static List<long> NumberValues(string text)
    {
        var res = new List<long>();
        foreach (var token in NumberTokens(text))
        {
            var v = ParseNumber(token);
            if (v is long x) res.Add(x);
        }
        return res;
    }

    static IEnumerable<string> NumberTokens(string text) => NumberToken().Matches(Fold(text)).SelectMany(m => SplitListedNumbers(m.Value));

    /// <summary>
    /// In one number the big units (万億兆) only go down, and so do the small units (十百千) within each big-unit section
    /// (1億2000万, 千五百万, 千一億); a unit that does not is the start of the next number said right after it
    /// (「1億10億」 is 1億 and 10億, not 11億). A small unit before a big one is that big unit's multiplier (2千万), not an ascent.
    /// </summary>
    internal static IEnumerable<string> SplitListedNumbers(string token)
    {
        int start = 0, runStart = 0, bigEnd = 0;
        long lastBig = long.MaxValue, lastSmall = long.MaxValue;
        for (int i = 0; i < token.Length; i++)
        {
            bool big = BigUnits.TryGetValue(token[i], out var unit);
            if (!big && !SmallUnits.TryGetValue(token[i], out unit)) continue;
            if (unit >= (big ? lastBig : lastSmall) && runStart > start)
            {
                // small units since the last big unit multiply this big unit, so they belong to the next number (一万|一千万)
                int cut = big ? bigEnd : runStart;
                yield return token[start..cut];
                start = cut;
                lastBig = long.MaxValue;
            }
            if (big) { lastBig = unit; bigEnd = i + 1; }
            lastSmall = big ? long.MaxValue : unit;
            runStart = i + 1;
        }
        if (start < token.Length) yield return token[start..];
    }

    static string Fold(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s) sb.Append(c is >= '０' and <= '９' ? (char)(c - 0xFEE0) : c);
        return sb.ToString();
    }

    public static long? ParseNumber(string token)
    {
        token = token.Replace(",", "");
        if (token.Length == 0) return null;
        long total = 0, section = 0, current = 0; bool any = false; bool digitRun = false;
        for (int i = 0; i < token.Length; i++)
        {
            char c = token[i];
            if (char.IsAsciiDigit(c))
            {
                int j = i; while (j < token.Length && (char.IsAsciiDigit(token[j]) || token[j] == '.')) j++;
                if (!double.TryParse(token[i..j], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d)) return null;
                current = (long)d; any = true; digitRun = true; i = j - 1;
            }
            else if (KanjiDigits.IndexOf(c) is var k and >= 0) { current = digitRun ? current * 10 + k : k; digitRun = true; any = true; }
            else if (SmallUnits.TryGetValue(c, out var su)) { section += (current == 0 ? 1 : current) * su; current = 0; digitRun = false; any = true; }
            else if (BigUnits.TryGetValue(c, out var bu)) { total += (section + current == 0 ? 1 : section + current) * bu; section = 0; current = 0; digitRun = false; any = true; }
            else return null;
        }
        return any ? total + section + current : null;
    }

    /// <summary>Katakana runs and Latin words (proxy for proper nouns / product names) — H-07 checks these verbatim.</summary>
    public static List<string> ProperTokens(string text) =>
        ProperToken().Matches(text.Normalize(NormalizationForm.FormKC)).Select(m => m.Value).Where(v => v.Length >= 2 && v.Any(c => c != 'ー')).Distinct().ToList();

    /// <summary>Returns the claims in <paramref name="telop"/> that are not grounded in <paramref name="source"/> or the user dictionary.</summary>
    public static List<string> UngroundedClaims(string telop, string source, IEnumerable<string>? dictionary = null) =>
        new ClaimSource(source, dictionary).Ungrounded(telop);

    internal sealed class ClaimSource(string source, IEnumerable<string>? dictionary = null)
    {
        readonly HashSet<long> numbers = NumberValues(source).ToHashSet();
        readonly string normalized = NormalizeClaim(source);
        readonly List<string> names = (dictionary ?? []).Select(NormalizeClaim).ToList();

        static string NormalizeClaim(string text) => text.Normalize(NormalizationForm.FormKC).ToLowerInvariant();

        internal List<string> Ungrounded(string telop, IEnumerable<string>? additionalNames = null)
        {
            var problems = new List<string>();
            foreach (var token in NumberTokens(telop))
                if (ParseNumber(token) is long v && !numbers.Contains(v)) problems.Add(token);
            foreach (var tok in ProperTokens(telop))
            {
                var t = tok.ToLowerInvariant();
                if (!normalized.Contains(t) && !names.Any(d => d.Contains(t))
                    && (additionalNames == null || !additionalNames.Any(d => NormalizeClaim(d).Contains(t)))) problems.Add(tok);
            }
            return problems;
        }
    }

    /// <summary>
    /// Replaces a name in <paramref name="text"/> that <paramref name="source"/> does not contain with the source's own spelling of the
    /// same sound in the other script (speech recognition writes 「コパイロット」 where a writer writes 「Copilot」). Only an unambiguous
    /// match is used, so the result is grounded verbatim and an unrelated name stays ungrounded.
    /// </summary>
    public static string RespellNames(string text, string source)
    {
        var heard = ProperTokens(source);
        var spoken = source.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
        foreach (var claim in ProperTokens(text))
        {
            if (spoken.Contains(claim.ToLowerInvariant()) || SoundKey(claim) is not { } key) continue;
            var same = heard.Where(h => IsLatin(h) != IsLatin(claim) && SoundKey(h) == key).ToList();
            if (same.Count != 1) continue;
            var edge = IsLatin(claim) ? "A-Za-z0-9" : "ァ-ヴー";
            text = Regex.Replace(text, $"(?<![{edge}]){Regex.Escape(claim)}(?![{edge}])", same[0].Replace("$", "$$"));
        }
        return text;
    }

    static bool IsLatin(string token) => token.Any(char.IsAsciiLetter);

    /// <summary>
    /// Consonant skeleton shared by a katakana name and its Latin spelling (コパイロット / Copilot → "kprt").
    /// Null for acronyms (spelled out, not sounded), mixed scripts, digits, or skeletons too short to tell names apart.
    /// </summary>
    public static string? SoundKey(string token)
    {
        var t = token.Normalize(NormalizationForm.FormKC);
        if (t.All(char.IsAsciiLetter) && !t.Any(char.IsAsciiLetterLower)) return null;
        t = t.ToLowerInvariant();
        var sb = new StringBuilder();
        if (t.Length > 0 && t.All(c => c is >= 'ァ' and <= 'ヴ' or 'ー'))
            foreach (var c in t) sb.Append(KanaConsonant(c));
        else if (t.Length > 0 && t.All(char.IsAsciiLetter))
            for (int i = 0; i < t.Length; i++)
            {
                char c = t[i], next = i + 1 < t.Length ? t[i + 1] : '\0';
                string? pair = next switch
                {
                    'h' when c is 'p' => "f",
                    'h' when c is 's' => "s",
                    'h' when c is 'c' => "t",
                    'h' when c is 'g' => "",
                    'k' when c is 'c' => "k",
                    'u' when c is 'q' => "k",
                    _ => null,
                };
                if (pair != null) { sb.Append(pair); i++; continue; }
                sb.Append(c switch
                {
                    'a' or 'e' or 'i' or 'o' or 'u' or 'y' or 'w' => "",
                    'c' => next is 'e' or 'i' or 'y' ? "s" : "k",
                    'q' => "k",
                    'x' => "ks",
                    'j' or 'z' => "s",
                    'l' => "r",
                    'v' => "b",
                    // katakana drops a non-prevocalic r (server → サーバー)
                    'r' => next is 'a' or 'e' or 'i' or 'o' or 'u' or 'y' ? "r" : "",
                    _ => c.ToString(),
                });
            }
        else return null;
        var key = new StringBuilder();
        foreach (var c in sb.ToString()) if (key.Length == 0 || key[^1] != c) key.Append(c);
        if (key.Length < 3) return null;
        // transliteration keeps whether a name opens on a vowel (Center ≠ エージェント)
        bool vowelStart = t[0] is >= 'ァ' and <= 'ヴ' ? KanaConsonant(t[0]) == "" : t[0] is 'a' or 'e' or 'i' or 'o' or 'u' or 'y' or 'w';
        return (vowelStart ? "~" : "") + key;
    }

    static string KanaConsonant(char c) =>
        "カキクケコ".Contains(c) ? "k" : "ガギグゲゴ".Contains(c) ? "g" : "サシスセソザジズゼゾヂヅ".Contains(c) ? "s"
        : "タチツテト".Contains(c) ? "t" : "ダデド".Contains(c) ? "d" : "ナニヌネノン".Contains(c) ? "n"
        : "ハヒヘホ".Contains(c) ? "h" : c == 'フ' ? "f" : "バビブベボヴ".Contains(c) ? "b" : "パピプペポ".Contains(c) ? "p"
        : "マミムメモ".Contains(c) ? "m" : "ラリルレロ".Contains(c) ? "r" : "";

    [GeneratedRegex(@"[0-9][0-9,\.]*[万億兆千百十]?(?:[0-9]+[万億兆千百十]?)*|[〇一二三四五六七八九十百千万億兆]+")]
    private static partial Regex NumberToken();

    [GeneratedRegex(@"[ァ-ヴー]+|[A-Za-z][A-Za-z0-9\-']+")]
    private static partial Regex ProperToken();

    [GeneratedRegex("[　 ]{2,}")]
    private static partial Regex MultiSpace();
}
