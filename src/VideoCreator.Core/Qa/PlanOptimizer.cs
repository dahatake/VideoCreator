using System.Text;
using System.Text.Json;
using VideoCreator.Models;
using VideoCreator.Planning;
using VideoCreator.Selection;

namespace VideoCreator.Qa;

/// <summary>
/// 「Copilotで最適化」 for every AI analysis result shown on the review screen. The telops are fixed by <see cref="QaRepair"/>; the other sections
/// (scene changes, chapter titles, names, sound effects, demo steps) ask the LLM for edits expressed as <see cref="PlanOp"/>s. Each op is validated by
/// <see cref="PlanEditor"/> and applied to a copy of the plan, and kept only when no automatic check gets worse.
/// </summary>
public static class PlanOptimizer
{
    public static readonly string[] Sections = ["telops", "scenes", "chapters", "names", "sfx", "demo"];

    const string Schema = """{"type":"object","additionalProperties":false,"required":["ops"],"properties":{"ops":{"type":"array","items":{"type":"object","additionalProperties":false,"required":["op","target","text","value"],"properties":{"op":{"type":"string"},"target":{"type":"string"},"text":{"type":"string"},"value":{"type":"number"}}}}}}""";
    const string System = """
あなたはショート動画の編集監督です。AI が作った編集計画の一部を見直し、より見やすく自然になるよう、指定された操作（op）だけで修正案を返します。
規則:
- 発話（文字起こし）に出てこない数字・固有名詞・事実を足さない
- 修正が不要な項目は返さない。直す価値のあるものだけを返す
- op は「許可する操作」にあるものだけ。target は入力にある値だけ。使わない text は空文字、value は 0 にする
- 文字数・範囲の制約を必ず守る
""";
    const int MaxOps = 60;

    public static bool Applies(EditPlan plan, string section) => section switch
    {
        "telops" => plan.Telops.Count > 0 || plan.Inserts.Count > 0,
        "scenes" => plan.Timeline.Count >= 2,
        "chapters" => plan.TodayAgenda is { Count: > 0 },
        "names" => true,
        "sfx" => plan.Audio.Sfx.Count > 0,
        "demo" => plan.Demo != null,
        _ => false,
    };

    /// <summary>One section, or every section that applies to the plan (<paramref name="section"/> = "all").</summary>
    public static async Task<QaRepairResult> RunAsync(QaContext ctx, string section, IHighlightSelector llm, CancellationToken ct)
    {
        var names = section == "all" ? Sections.Where(s => Applies(ctx.Plan, s)).ToArray() : [section];
        if (names.Any(s => !Sections.Contains(s))) throw new ArgumentException($"unknown section {section}");
        var before = QaEngine.PlanChecks(ctx with { Approval = null });
        var plan = ctx.Plan;
        var changes = new List<QaRepairChange>(); var skipped = new List<QaRepairSkip>();
        string? llmName = null;
        foreach (var name in names)
        {
            var c = ctx with { Plan = plan };
            var r = name == "telops" ? await QaRepair.RunAsync(c, null, llm, ct) : await RunSectionAsync(c, name, llm, ct);
            plan = r.Plan;
            changes.AddRange(name == "telops" ? r.Changes.Select(x => x with { CheckId = "telops" }) : r.Changes);
            skipped.AddRange(name == "telops" ? r.Skipped.Select(x => x with { CheckId = "telops" }) : r.Skipped);
            llmName ??= r.Llm;
        }
        return new(plan, changes, skipped, before, QaEngine.PlanChecks(ctx with { Plan = plan, Approval = null }), llmName);
    }

    sealed record Spec(string Allowed, string Items, HashSet<string> Ops, HashSet<string> Targets, string Kind);

    static async Task<QaRepairResult> RunSectionAsync(QaContext ctx, string section, IHighlightSelector llm, CancellationToken ct)
    {
        var plan = ctx.Plan;
        var qctx = ctx with { Approval = null };
        var baseline = QaEngine.PlanChecks(qctx);
        var changes = new List<QaRepairChange>(); var skipped = new List<QaRepairSkip>();
        var llmName = $"{llm.Name} ({llm.Model})";
        if (!Applies(plan, section)) return new(plan, changes, skipped, baseline, baseline, llmName);
        var spec = Describe(plan, ctx, section);
        List<PlanOp> ops;
        try { ops = await AskAsync(llm, plan, spec, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            skipped.Add(new(section, section, "LLM の呼び出しに失敗しました: " + ex.Message));
            return new(plan, changes, skipped, baseline, baseline, llmName);
        }

        // deleting shifts the later sound-effect numbers, so the deletions run last, from the end
        var ordered = ops.Where(o => o.Op != "delete_sfx_event").Concat(ops.Where(o => o.Op == "delete_sfx_event").OrderByDescending(o => int.TryParse(o.Target, out var n) ? n : -1));
        var current = baseline;
        foreach (var op in ordered.Take(MaxOps))
        {
            var target = op.Target ?? "";
            if (!spec.Ops.Contains(op.Op) || !spec.Targets.Contains(target)) { skipped.Add(new(section, target, "許可されていない操作または対象のため採用しませんでした")); continue; }
            try
            {
                if (Reject(plan, ctx, op) is { } bad) { skipped.Add(new(section, target, bad)); continue; }
                var next = PlanEditor.Apply(plan, [op]);
                var after = QaEngine.PlanChecks(qctx with { Plan = next });
                var worse = after.FirstOrDefault(a => QaRepair.Rank(a.Status) > QaRepair.Rank(current.FirstOrDefault(c => c.CheckId == a.CheckId)?.Status ?? QaStatus.Pass));
                if (worse != null) { skipped.Add(new(section, target, $"自動チェック {worse.CheckId} が悪化するため採用しませんでした")); continue; }
                var record = next.Provenance.Edits[^1];
                if (record.From == record.To) continue;
                plan = next; current = after;
                changes.Add(new(section, target, spec.Kind, "ai", record.From, record.To, false, null, null));
            }
            catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException) { skipped.Add(new(section, target, ex.Message)); }
        }
        return new(plan, changes, skipped, baseline, current, llmName);
    }

    /// <summary>Content rules the editor does not know: new proper nouns must be spoken; new digits in a title must be spoken or already there.</summary>
    static string? Reject(EditPlan plan, QaContext ctx, PlanOp op)
    {
        var spoken = ctx.Transcript.FullText;
        if (op.Op == "set_proper_nouns")
        {
            var known = (plan.ProperNouns ?? []).ToHashSet();
            var unspoken = (op.Text ?? "").Split(['\n', '\r', '、', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(n => !known.Contains(n) && !spoken.Contains(n, StringComparison.Ordinal)).ToList();
            return unspoken.Count == 0 ? null : $"発話にない語は固有名詞に加えません（{string.Join("、", unspoken.Take(3))}）";
        }
        if (op.Op == "set_chapter_title" && op.Target?.StartsWith("agenda:", StringComparison.Ordinal) == true
            && int.TryParse(op.Target["agenda:".Length..], out var index)
            && plan.TodayAgenda is { } agenda && index >= 0 && index < agenda.Count)
        {
            double end = index + 1 < agenda.Count ? agenda[index + 1].Start : plan.Duration;
            var source = Around(plan, ctx, agenda[index].Start, end);
            if (string.IsNullOrWhiteSpace(source)) return "概要文の根拠となる発話がありません";
            if (SceneDescriptionPlanner.Problem(op.Text ?? "", source, plan.Language) is { } problem) return problem;
        }
        if (op.Op is "set_chapter_title" or "set_demo_step" or "set_demo_title")
        {
            var old = string.Join(" ", plan.TodayAgenda?.Select(c => c.Title) ?? []) + string.Join(" ", plan.SceneDescriptions?.Select(c => c.Title) ?? [])
                + string.Join(" ", plan.Series?.Chapters.Select(c => c.Title) ?? []) + (plan.Demo?.Title ?? "") + string.Join(" ", plan.Demo?.Steps.Select(s => s.Title) ?? []);
            var invented = (op.Text ?? "").Where(char.IsAsciiDigit).Distinct().Where(d => !spoken.Contains(d) && !old.Contains(d)).ToList();
            return invented.Count == 0 ? null : "発話にない数字を含むため採用しませんでした";
        }
        return null;
    }

    static string Around(EditPlan plan, QaContext ctx, double from, double to) => QaRepair.Spoken(plan, ctx, from, to);

    static Spec Describe(EditPlan plan, QaContext ctx, string section)
    {
        var lines = new StringBuilder();
        var targets = new HashSet<string>();
        switch (section)
        {
            case "scenes":
            {
                double at = 0;
                for (int i = 0; i < plan.Timeline.Count; i++)
                {
                    var c = plan.Timeline[i];
                    if (i > 0)
                    {
                        targets.Add(c.ClipId);
                        lines.AppendLine($"id: {c.ClipId}\n役割: {c.Role}\n現在のクロスフェード秒: {c.TransitionSec}\n前の場面の長さ: {plan.Timeline[i - 1].Length:0.0} 秒\nこの場面の長さ: {c.Length:0.0} 秒\n直前の発話: {Around(plan, ctx, at - 5, at)}\n直後の発話: {Around(plan, ctx, at, at + 5)}\n");
                    }
                    at += c.Length;
                }
                return new("set_clip_transition（target=id, value=0〜1.0 秒。0 は切り替えのみ）。話題が変わる所は 0.3〜0.6 秒、同じ話題の続きは 0。連続して多用しない", lines.ToString(), ["set_clip_transition"], targets, "scene");
            }
            case "chapters":
            {
                void Add(string kind, List<SeriesChapter>? list)
                {
                    for (int i = 0; list != null && i < list.Count; i++)
                    {
                        var t = $"{kind}:{i}";
                        targets.Add(t);
                        var end = i + 1 < list.Count ? list[i + 1].Start : plan.Duration;
                        lines.AppendLine($"id: {t}\n現在の見出し: {list[i].Title}\nこの区間の発話: {Around(plan, ctx, list[i].Start, end)}\n");
                    }
                }
                Add("agenda", plan.TodayAgenda);
                return new($"set_chapter_title（target=id, text=区間全体の発話を根拠に、単独で意味が通る具体的な概要の一文。句点を含め全角換算 {SceneDescriptionPlanner.MaxDescriptionWidth} 字以内。名詞句・途中で切れた文・省略は禁止。否定や条件を保ち、発話にない事実を足さない）", lines.ToString(), ["set_chapter_title"], targets, "chapter");
            }
            case "names":
            {
                targets.Add("proper_nouns");
                var text = ctx.Transcript.FullText;
                lines.AppendLine($"登録済みの固有名詞: {string.Join("、", plan.ProperNouns ?? [])}\n発話全文:\n{(text.Length > 8000 ? text[..8000] : text)}");
                return new($"set_proper_nouns（target=proper_nouns, text=固有名詞を 1 行 1 件で全件。登録済みから外してよいのは誤りだけ。追加できるのは発話に実際に出る製品名・社名・人名・サービス名だけ）", lines.ToString(), ["set_proper_nouns"], targets, "names");
            }
            case "sfx":
            {
                var words = TelopBuilder.MapWords(plan.Timeline, ctx.Transcript);
                for (int i = 0; i < plan.Audio.Sfx.Count; i++)
                {
                    var e = plan.Audio.Sfx[i];
                    targets.Add(i.ToString());
                    bool speech = words.Any(w => w.End > e.T - 0.1 && w.Start < e.T + 0.4);
                    lines.AppendLine($"id: {i}\n種類: {e.Kind}\n時刻: {e.T:0.0} 秒\n現在の音量 dB: {e.GainDb}\n発話と重なる: {(speech ? "はい" : "いいえ")}\n");
                }
                return new($"set_sfx_event（target=id, value=音量 dB。{PlanEditor.MinSfxGainDb}〜{PlanEditor.MaxSfxGainDb}）または delete_sfx_event（target=id）。発話と重なる効果音は下げる（-6 dB 前後）。1 秒以内に続く同種の効果音は片方を削除。聞き取りを邪魔しないことを優先", lines.ToString(), ["set_sfx_event", "delete_sfx_event"], targets, "sfx");
            }
            default:
            {
                var demo = plan.Demo!;
                targets.Add("title");
                lines.AppendLine($"id: title\n現在のタイトル: {demo.Title}\n");
                foreach (var s in demo.Steps)
                {
                    targets.Add(s.Number.ToString());
                    lines.AppendLine($"id: {s.Number}\n現在の STEP 名: {s.Title}\nこの STEP の発話: {Around(plan, ctx, s.Start, s.End)}\n");
                }
                return new($"set_demo_title（target=title, text）、set_demo_step（target=STEP 番号, text）。{PlanEditor.MaxDemoTextLength} 文字以内。STEP 名は「〜する」の短い操作名にそろえる", lines.ToString(), ["set_demo_title", "set_demo_step"], targets, "demo");
            }
        }
    }

    static async Task<List<PlanOp>> AskAsync(IHighlightSelector llm, EditPlan plan, Spec spec, CancellationToken ct)
    {
        var user = $"許可する操作: {spec.Allowed}\n\n{spec.Items}";
        var json = await llm.CompleteJsonAsync(System + VideoLanguages.Prompt(plan.Language), user, "plan_optimize", Schema, ct);
        using var doc = JsonDocument.Parse(json);
        var ops = new List<PlanOp>();
        foreach (var it in doc.RootElement.GetProperty("ops").EnumerateArray())
        {
            var op = it.GetProperty("op").GetString() ?? "";
            var text = (it.GetProperty("text").GetString() ?? "").Trim();
            var value = it.GetProperty("value").GetDouble();
            ops.Add(new PlanOp(op, it.GetProperty("target").GetString(), text.Length > 0 ? text : null, Value: op is "set_clip_transition" or "set_sfx_event" ? value : null));
        }
        return ops;
    }
}
