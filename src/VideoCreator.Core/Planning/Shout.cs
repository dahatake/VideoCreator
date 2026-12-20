using System.Text;
using System.Text.RegularExpressions;
using VideoCreator.Models;
using VideoCreator.Presets;
using VideoCreator.Rendering;

namespace VideoCreator.Planning;

/// <summary>
/// Shouted retorts (ツッコミ) in the variety look (docs/IMPLEMENTATION.md §27): a speaker's own caption is drawn bigger in a display face with a hit,
/// as variety editors do for 「なんでやねん！」-type lines. Deterministic, from raw signals only — the caption's words (ids into the transcript),
/// their loudness (100 ms windows) against the same speaker's median, and retort words. Punctuation is not used: the recogniser writes no 「！」.
/// Every pick needs a retort word (≥ 3 characters, in the caption and in the words said) and a raised voice (≥ +3 dB): loudness alone is
/// not a retort — a loud 「本当にすごい」 is a reaction, not a ツッコミ, and the calibration talks' loudest lines were listeners agreeing.
/// Polite speech (「…ですね」) and backchannels never shout. Checked on the user's talks (about 5,400 captions, 0 picks).
/// </summary>
public static class ShoutDetector
{
    public const double CueDb = 3, MinGapSec = 4, SecondsPerShout = 15, SilenceDb = -60;
    public const int MaxShouts = 8, MinBaselineFrames = 20;

    /// <summary>Retort openings: 「いやいや」「おい」「ちょっと待って」「なんで」(not 「なんです」「なんでしょう」)「嘘でしょ」「マジで」「えっ」(not 「えっと」).
    /// A single 「いや」 is a discourse marker (「いやこれはすごい」 in a real talk, +2.9 dB), so it counts only doubled or with a retort ending.</summary>
    static readonly Regex Start = new(@"^(いやいや|おいおい|おい(?!し)|ちょっと待って|ちょっとまって|ちょ待|なんでやねん|なんでだよ|なんで(?![すし])|嘘でしょ|うそでしょ|嘘やん|うそやん|嘘だろ|うそだろ|マジで|まじで|マジか|まじか|えっ(?!と)|ええっ)", RegexOptions.Compiled);
    /// <summary>Retort endings; 「…んじゃないか」 suggests (「いいんじゃないか」), it does not retort.</summary>
    static readonly Regex End = new(@"(だろ|やろ|やん|じゃん|かよ|(?<!ん)やないか|(?<!ん)じゃないか|やねん|ちゃうわ|ないわ|すぎ|すぎる|すぎやろ|すぎだろ)$", RegexOptions.Compiled);
    static readonly Regex Has = new(@"(なんでやねん|どういうこと|どゆこと|なにしてん|何してん|何やってん|なにやってん|ありえない|あり得ない|ありえへん|なにそれ|何それ|なんだそれ|なんやそれ|知らんがな|しらんがな|もうええわ|いい加減にしろ|いいかげんにしろ|何言って|なに言って)", RegexOptions.Compiled);
    /// <summary>Loud but not retorts: a close-miked listener's backchannels were the loudest captions in the calibration talks.</summary>
    static readonly HashSet<string> Backchannels =
    [
        "はい", "はいはい", "うん", "うんうん", "ええ", "そう", "そうね", "そうそう", "そうですね", "そうですよね", "そうなんです", "そうなんですよ", "そうなんですね",
        "なるほど", "確かに", "たしかに", "ああ", "あー", "へー", "へえ", "ふーん", "おお", "おー", "ね", "ですね", "ありがとうございます",
    ];
    static readonly Regex Filler = new(@"^(えっと|えーと|えー|あの|まあ|まぁ|うーん|んー|なんか)", RegexOptions.Compiled);
    /// <summary>Polite endings: a retort is casual speech; 「バラバラですね」 shouted by a listener (+10.6 dB in a real talk) agrees, it does not retort.</summary>
    static readonly Regex Polite = new(@"(です|ます|でした|ました|ません|でしょう)(ね|よ|よね|か|かね)?$", RegexOptions.Compiled);

    /// <summary>Text without spaces and punctuation (NFKC), as the rules compare it.</summary>
    public static string Bare(string text) => new(text.Normalize(NormalizationForm.FormKC)
        .Where(ch => !char.IsWhiteSpace(ch) && "、。・,.…!?！？〜~「」『』()（）".IndexOf(ch) < 0).ToArray());

    /// <summary>Retort words in a Japanese line (the bare text).</summary>
    public static bool IsRetort(string text)
    {
        var b = Bare(text);
        return Start.IsMatch(b) || End.IsMatch(b) || Has.IsMatch(b);
    }

    public static bool IsBackchannel(string text) { var b = Bare(text); return Backchannels.Contains(b) || Filler.IsMatch(b); }

    public static bool IsPolite(string text) => Polite.IsMatch(Bare(text));

    /// <summary>How many shouts a body of this length may carry: one per 15 s, at least 1, at most <see cref="MaxShouts"/>.</summary>
    public static int MaxItems(double totalSec) => Math.Clamp((int)Math.Floor(totalSec / SecondsPerShout), 1, MaxShouts);

    sealed record Candidate(Telop Telop, double RelDb);

    /// <summary>Marks the chosen captions with Style "Shout"; everything else is returned unchanged. Retort words are Japanese, so other languages never shout.</summary>
    public static List<Telop> Apply(IReadOnlyList<Telop> telops, Transcript tr, SignalSet sig, Preset p, Canvas canvas, double total, List<string> notes)
    {
        if (tr.Language != "ja-JP") return telops.ToList();
        var words = tr.Words.Where(w => w.T1 > w.T0).OrderBy(w => w.T0).ToList();
        var index = new Dictionary<string, int>();
        for (int i = 0; i < words.Count; i++) index.TryAdd(words[i].Id, i);
        var lo = sig.Loudness100Ms;
        IEnumerable<double> Frames(Word w)
        {
            int a = Math.Max(0, (int)(w.T0 * 10)), b = Math.Min(lo.Count, Math.Max(a + 1, (int)Math.Ceiling(w.T1 * 10)));
            for (int k = a; k < b; k++) if (lo[k] > SilenceDb) yield return lo[k];
        }
        var baseline = words.GroupBy(w => w.Speaker).ToDictionary(g => g.Key, g =>
        {
            var f = g.SelectMany(Frames).Order().ToList();
            return f.Count >= MinBaselineFrames ? f[f.Count / 2] : sig.MedianLoudness;
        });
        var geo = AssWriter.Geo(p, canvas);
        bool Fits(string text) => AssWriter.FitFontSize(text, AssWriter.Variety.ShoutFontPx, AssWriter.Variety.CaptionOutline, canvas.Width, geo.MarginR,
            AssWriter.Variety.CaptionScaleX, tr.Language, geo.MarginL) == AssWriter.Variety.ShoutFontPx;
        var punches = telops.Where(t => t.Enabled && t.Type is TelopType.Emphasis or TelopType.Tsukkomi or TelopType.Sfx).ToList();

        var candidates = new List<Candidate>();
        foreach (var t in telops.Where(t => t.Enabled && t.Type == TelopType.Caption && t.Style == "Caption"))
        {
            var mine = t.SourceWordIds.Where(index.ContainsKey).Select(id => index[id]).Order().ToList();
            if (mine.Count == 0 || IsBackchannel(t.Text)) continue;
            var frames = mine.SelectMany(i => Frames(words[i])).ToList();
            if (frames.Count == 0) continue;
            var first = words[mine[0]];
            double rel = Math.Round(frames.Average() - baseline[first.Speaker], 1);
            double width = JapaneseText.DisplayWidth(Bare(t.Text));
            // judged on what was said: a condensed caption (「バラバラ」) can drop the ending that shows the tone (「バラバラですね」)
            var spoken = string.Concat(mine.Select(i => words[i].Text));
            if (IsPolite(spoken) || IsBackchannel(spoken)) continue;
            if (width < 3 || rel < CueDb || !IsRetort(spoken) || !IsRetort(t.Text)) continue;
            if (!Fits(t.Text)) { notes.Add($"「{t.Text}」はツッコミの声ですが、大きくすると 1 行に収まらないため通常の字幕のままにしました"); continue; }
            if (punches.FirstOrDefault(x => x.Start < t.End && x.End > t.Start) is { } punch)
            {
                notes.Add($"「{t.Text}」はツッコミの声ですが、「{punch.Text}」と同時に出るため通常の字幕のままにしました");
                continue;
            }
            candidates.Add(new(t, rel));
        }
        var picked = new List<Candidate>();
        foreach (var c in candidates.OrderByDescending(c => c.RelDb).ThenBy(c => c.Telop.Start))
        {
            if (picked.Count >= MaxItems(total)) break;
            if (picked.Any(x => Math.Abs(x.Telop.Start - c.Telop.Start) < MinGapSec)) continue;
            picked.Add(c);
        }
        if (picked.Count == 0) return telops.ToList();
        var ids = picked.Select(c => c.Telop.Id).ToHashSet();
        notes.Add($"ツッコミの声 {picked.Count} 件の字幕を大きな書体にし、効果音を付けました: "
            + string.Join("、", picked.OrderBy(c => c.Telop.Start).Select(c => $"「{c.Telop.Text}」（声 {c.RelDb:+0.0;-0.0} dB）")));
        return telops.Select(t => ids.Contains(t.Id) ? t with { Style = "Shout" } : t).ToList();
    }
}
