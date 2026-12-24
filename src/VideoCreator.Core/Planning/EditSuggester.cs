using System.Text;
using System.Text.Json;
using VideoCreator.Models;
using VideoCreator.Selection;

namespace VideoCreator.Planning;

/// <summary>
/// One edit proposed by the AI for a plan in review. Kind "cut" = delete <see cref="Start"/>..<see cref="End"/> (body-timeline seconds, snapped to whole
/// sentences); "text" = replace telop <see cref="Target"/>'s text (<see cref="Before"/> → <see cref="Text"/>); "switch" = a scene switch at <see cref="Start"/>
/// (just before the sentence in <see cref="Excerpt"/>). Nothing is applied until the user does.
/// </summary>
public sealed record EditSuggestion(string Id, string Kind, string Reason, double? Start = null, double? End = null, string? Excerpt = null,
    string? Target = null, string? Before = null, string? Text = null);

/// <summary>A proposal the checks refused, with why (shown so the user sees what the AI wanted and why it is not offered).</summary>
public sealed record EditSuggestionSkip(string Kind, string Detail, string Reason);

public sealed record EditSuggestions(List<EditSuggestion> Items, List<EditSuggestionSkip> Skipped, string Llm, bool Truncated);

/// <summary>
/// 「AIに編集を提案させる」: asks the configured LLM where the body could be cut (repetition, restarts, digressions, long silences between sentences)
/// and which telops read wrong. Proposals name sentences by id, so every cut starts and ends on a sentence boundary; each is checked before it is shown
/// (inside the body, not overlapping another, leaving enough body; telop text within the length limit with no unspoken digits).
/// </summary>
public static class EditSuggester
{
    public const int MaxSuggestions = 20, MaxReasonLength = 200, MaxInputChars = 24000, MaxInstructionLength = 300;
    /// <summary>Pause kept on each side of a suggested cut (seconds; never past the neighbouring sentence).</summary>
    public const double Pad = 0.15;

    const string Schema = """{"type":"object","additionalProperties":false,"required":["suggestions"],"properties":{"suggestions":{"type":"array","items":{"type":"object","additionalProperties":false,"required":["kind","from","to","target","text","reason"],"properties":{"kind":{"type":"string","enum":["cut","text","switch"]},"from":{"type":"string"},"to":{"type":"string"},"target":{"type":"string"},"text":{"type":"string"},"reason":{"type":"string"}}}}}}""";
    const string System = """
あなたは動画の編集者です。既存の動画の文字起こし（文の id と本編での時刻）とテロップの一覧を読み、編集の提案を返します。
提案の種類:
- kind=cut: 削除すると見やすくなる区間。from に最初の文の id、to に最後の文の id（1 文なら同じ id）。言い直し・同じ内容の繰り返し・本題と関係のない脱線・言いよどみだけの文・撮影の段取りの会話などが対象。話の流れや意味が切れる削除はしない
- kind=text: 誤字・聞き違い・読みにくいテロップの修正。target にテロップの id、text に修正後の全文
- kind=switch: 話題が変わる所に入れる場面の切り替え（場面転換カード）。from に新しい話題の最初の文の id。「さて」「次に」「ところで」のような言葉で話題が移る所や、言葉がなくても明らかに次の話題に移る所が対象。「切り替え済み」の印がある文の近くには入れない
規則:
- reason には、何が問題で、どう直すと何が良くなるのかを、具体的に一文で書く（例:「直前の文と同じ説明の繰り返しで、削ると要点が早く伝わる」）
- 発話にない数字・固有名詞・事実を足さない
- 直す価値のあるものだけを返す。問題がなければ空の配列を返す
- 使わない項目は空文字にする
""";

    const string NoCuts = "\nこの動画は区間を削除できない（AI が見どころを切り出した動画、またはシリーズ）。kind=cut は返さず、kind=text と kind=switch だけを返す。\n";
    internal const string NoCutsReason = "この動画では区間を削除できないため提示しません（区間の削除は「解析しない」か本編の範囲を指定して作った動画でできます）";

    /// <summary>Whether <c>cut_range</c> applies to the plan: a kept body range that is not part of a series.</summary>
    public static bool CutsAllowed(EditPlan plan) => plan.BodyRange != null && plan.Series == null;

    sealed record Line(string Id, double Start, double End, string Text, Sentence Sentence);

    public static async Task<EditSuggestions> SuggestAsync(EditPlan plan, Transcript tr, IHighlightSelector llm, string? instruction, CancellationToken ct)
    {
        var cutsAllowed = CutsAllowed(plan);
        var (lines, truncated) = SentencesOnBody(plan, tr);
        var telops = plan.Telops.Where(t => t.Enabled && t.SummarySource == null).OrderBy(t => t.Start).ToList();
        var prompt = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(instruction))
            prompt.AppendLine("編集の希望: " + instruction.Trim()[..Math.Min(instruction.Trim().Length, MaxInstructionLength)]).AppendLine();
        prompt.AppendLine(FormattableString.Invariant($"本編の長さ: {plan.Timeline.Sum(c => c.Length):0.#} 秒")).AppendLine().AppendLine("文字起こし（id [開始秒-終了秒] 文）:");
        var cards = plan.Inserts.Where(i => i.Enabled && i.Kind is "card" or "recap").Select(i => i.At).ToList();
        foreach (var l in lines)
            prompt.AppendLine(FormattableString.Invariant($"{l.Id} [{l.Start:0.#}-{l.End:0.#}] {l.Text}") + (cards.Any(c => Math.Abs(c - l.Start) < SceneSwitches.MinGapSec) ? " [切り替え済み]" : ""));
        var telopBudget = Math.Max(0, MaxInputChars - prompt.Length);
        var telopText = new StringBuilder();
        foreach (var t in telops)
        {
            var row = FormattableString.Invariant($"{t.Id} [{t.Start:0.#}-{t.End:0.#}] {t.Type}: {t.Text}");
            if (telopText.Length + row.Length > telopBudget) { truncated = true; break; }
            telopText.AppendLine(row);
        }
        if (telopText.Length > 0) prompt.AppendLine().AppendLine("テロップ（id [開始秒-終了秒] 種類: 文字）:").Append(telopText);
        var json = await llm.CompleteJsonAsync(System + (cutsAllowed ? "" : NoCuts) + VideoLanguages.Prompt(plan.Language), prompt.ToString(), "edit_suggestions", Schema, ct);
        var result = Validate(plan, tr, lines, Parse(json));
        return result with { Llm = $"{llm.Name} ({llm.Model})", Truncated = truncated };
    }

    /// <summary>The transcript's sentences that are still in the body, on the body timeline, numbered s1, s2, … (capped by <see cref="MaxInputChars"/>).</summary>
    static (List<Line> Lines, bool Truncated) SentencesOnBody(EditPlan plan, Transcript tr)
    {
        var res = new List<Line>(); int chars = 0;
        foreach (var s in tr.Sentences)
        {
            double a = TelopExtras.OutputTime(plan.Timeline, s.T0), b = TelopExtras.OutputTime(plan.Timeline, s.T1);
            if (a < 0 || b < 0 || b <= a) continue;   // cut already, or across a cut
            if ((chars += s.Text.Length + 20) > MaxInputChars * 3 / 4) return (res, true);
            res.Add(new($"s{res.Count + 1}", Math.Round(a, 2), Math.Round(b, 2), s.Text, s));
        }
        return (res, false);
    }

    internal sealed record Raw(string Kind, string From, string To, string Target, string Text, string Reason);

    static List<Raw> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        string S(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "").Trim() : "";
        return doc.RootElement.GetProperty("suggestions").EnumerateArray()
            .Select(e => new Raw(S(e, "kind"), S(e, "from"), S(e, "to"), S(e, "target"), S(e, "text"), S(e, "reason"))).ToList();
    }

    /// <summary>Public for tests: checks the LLM's raw proposals against the plan (see the class summary).</summary>
    public static EditSuggestions Validate(EditPlan plan, Transcript tr, string json) => Validate(plan, tr, SentencesOnBody(plan, tr).Lines, Parse(json));

    static EditSuggestions Validate(EditPlan plan, Transcript tr, List<Line> lines, List<Raw> raws)
    {
        var items = new List<EditSuggestion>(); var skipped = new List<EditSuggestionSkip>();
        var byId = lines.Select((l, i) => (l, i)).ToDictionary(x => x.l.Id, x => x.i);
        var spoken = tr.FullText;
        var cutTaken = new List<(double A, double B)>();
        var textTaken = new HashSet<string>();
        var switchTaken = new List<double>();
        var cards = plan.Inserts.Where(i => i.Enabled && i.Kind is "card" or "recap").Select(i => i.At).ToList();
        double body = plan.Timeline.Sum(c => c.Length);
        foreach (var r in raws)
        {
            if (items.Count >= MaxSuggestions) { skipped.Add(new(r.Kind, r.From + r.Target, $"提案は {MaxSuggestions} 件までです")); continue; }
            if (r.Reason.Length == 0) { skipped.Add(new(r.Kind, r.From + r.Target, "理由がないため提示しません")); continue; }
            var reason = r.Reason.Length > MaxReasonLength ? r.Reason[..MaxReasonLength] : r.Reason;
            if (r.Kind == "cut")
            {
                var detail = r.From == r.To ? r.From : $"{r.From}–{r.To}";
                if (!CutsAllowed(plan)) { skipped.Add(new("cut", detail, NoCutsReason)); continue; }
                if (!byId.TryGetValue(r.From, out var i0) || !byId.TryGetValue(r.To.Length > 0 ? r.To : r.From, out var i1) || i1 < i0)
                { skipped.Add(new("cut", detail, "存在しない文を指しているため提示しません")); continue; }
                double a = lines[i0].Start - Pad, b = lines[i1].End + Pad;
                if (i0 > 0) a = Math.Max(a, (lines[i0 - 1].End + lines[i0].Start) / 2);
                if (i1 + 1 < lines.Count) b = Math.Min(b, (lines[i1].End + lines[i1 + 1].Start) / 2);
                a = Math.Round(Math.Max(0, a), 2); b = Math.Round(Math.Min(body, b), 2);
                if (b - a < 0.1) { skipped.Add(new("cut", detail, "区間が短すぎるため提示しません")); continue; }
                if (body - (b - a) - cutTaken.Sum(c => c.B - c.A) < PlanBuilder.MinBodyAfterCuts || b - a > body * 0.5)
                { skipped.Add(new("cut", detail, "本編の半分を超える削除は提示しません")); continue; }
                if (cutTaken.Any(c => a < c.B && b > c.A)) { skipped.Add(new("cut", detail, "ほかの提案と重なるため提示しません")); continue; }
                cutTaken.Add((a, b));
                var excerpt = string.Join(" ", lines.Skip(i0).Take(i1 - i0 + 1).Select(l => l.Text));
                items.Add(new($"ai{items.Count + 1}", "cut", reason, a, b, excerpt.Length > 120 ? excerpt[..120] + "…" : excerpt));
            }
            else if (r.Kind == "text")
            {
                var t = plan.Telops.FirstOrDefault(x => x.Id == r.Target && x.Enabled);
                if (t == null) { skipped.Add(new("text", r.Target, "存在しないテロップを指しているため提示しません")); continue; }
                if (r.Text.Length == 0 || r.Text == t.Text) { skipped.Add(new("text", r.Target, "文字が変わらないため提示しません")); continue; }
                if (textTaken.Contains(t.Id)) { skipped.Add(new("text", r.Target, "同じテロップへの提案が重なるため提示しません")); continue; }
                var digits = r.Text.Where(char.IsAsciiDigit).Distinct().Where(d => !spoken.Contains(d) && !t.Text.Contains(d)).ToList();
                if (digits.Count > 0) { skipped.Add(new("text", r.Target, "発話にない数字を含むため提示しません")); continue; }
                try { PlanEditor.Apply(plan, [new PlanOp("replace_text", t.Id, r.Text)]); }
                catch (ArgumentException ex) { skipped.Add(new("text", r.Target, ex.Message)); continue; }
                textTaken.Add(t.Id);
                items.Add(new($"ai{items.Count + 1}", "text", reason, t.Start, t.End, Target: t.Id, Before: t.Text, Text: r.Text));
            }
            else if (r.Kind == "switch")
            {
                if (!byId.TryGetValue(r.From, out var i0)) { skipped.Add(new("switch", r.From, "存在しない文を指しているため提示しません")); continue; }
                double at = SceneSwitches.SwitchPoint(plan.Timeline, tr, lines[i0].Sentence);
                if (at < SceneSwitches.EdgeSec || at > body - SceneSwitches.EdgeSec) { skipped.Add(new("switch", r.From, "本編の最初と最後には切り替えを置けないため提示しません")); continue; }
                if (cards.Any(c => Math.Abs(c - at) < SceneSwitches.MinGapSec)) { skipped.Add(new("switch", r.From, "すでに近くで切り替えているため提示しません")); continue; }
                if (switchTaken.Any(c => Math.Abs(c - at) < SceneSwitches.MinGapSec)) { skipped.Add(new("switch", r.From, "ほかの提案と近すぎるため提示しません")); continue; }
                switchTaken.Add(at);
                items.Add(new($"ai{items.Count + 1}", "switch", reason, at, at, lines[i0].Text.Length > 120 ? lines[i0].Text[..120] + "…" : lines[i0].Text));
            }
            else skipped.Add(new(r.Kind, r.From + r.Target, "未対応の提案のため提示しません"));
        }
        return new(items, skipped, "", false);
    }
}
