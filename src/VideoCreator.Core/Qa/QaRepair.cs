using System.Text.Json;
using VideoCreator.Models;
using VideoCreator.Planning;
using VideoCreator.Rendering;
using VideoCreator.Selection;

namespace VideoCreator.Qa;

public sealed record QaRepairChange(string CheckId, string Target, string Kind, string Method, string? Before, string? After, bool NeedsApproval, double? Start, double? End);
/// <summary>A finding the repair left; <paramref name="Retry"/> when only the per-run bound stopped it (another click continues).</summary>
public sealed record QaRepairSkip(string CheckId, string Target, string Reason, double? Start = null, bool Retry = false);
public sealed record QaRepairResult(EditPlan Plan, List<QaRepairChange> Changes, List<QaRepairSkip> Skipped, List<QaResult> Before, List<QaResult> After, string? Llm);

/// <summary>「Copilotで自動修復」: deterministic rule fixes first, then batched LLM requests for text.
/// Every proposal is applied to a copy of the plan and kept only when QaEngine.PlanChecks shows its finding gone with no other check getting worse
/// (the one allowed exception: AI-written telop/card/caption text is left unapproved, so it may add itself to H-08).
/// The recogniser is not perfect, so an LLM may also correct or tighten a caption's wording, but only without new numbers/names or a dropped negation.</summary>
public static class QaRepair
{
    sealed record Proposal(string CheckId, QaItem Item, string Method, EditPlan Plan, string? Before, string? After, bool NeedsApproval);
    sealed record Answer(string Text);

    const string Schema = """{"type":"object","additionalProperties":false,"required":["items"],"properties":{"items":{"type":"array","items":{"type":"object","additionalProperties":false,"required":["id","text"],"properties":{"id":{"type":"string"},"text":{"type":"string"}}}}}}""";
    const string System = """
あなたはショート動画のテロップ校正者です。自動チェックで指摘されたテロップを、指摘ごとの制約を守って直します。
規則:
- 発話（文字起こし）に出てこない数字・固有名詞・事実を足さない。数字と単位と対象の組み合わせは発話どおりにする
- 発話の否定（〜ない、〜ません など）を落とさない
- H-11 の修正では、根拠発話にある連続した語句をそのまま使い、言い換えない。根拠に結び付けられない場合は元の文字を返す
- 種類が caption（字幕）のときは、話し言葉のまま、音声認識の誤認識の訂正と、言いよどみ・繰り返し・フィラーの整理による短縮をする。意味を変えず、発話にない語を足さない
- caption の制約に「要約してよい」とあるときは、プロの字幕翻訳者が字数制限に合わせるように、意味・話し手の意図を保ったまま語尾・前置き・重複を簡潔にして字数内に収める
- caption の「現在」が｜で区切られているときは、続けて話された複数の字幕を 1 つにまとめた字幕を返す（｜は返さない）
- 語を途中で切らない（「はい」を「は」、「金属探知」を「金属」にしない）。返事・相づちだけの字幕は削り込まず、そのまま返すか言い切りの形を保つ
- caption の先頭・末尾にある、前後の字幕とつながる語（「って」「の」「た」など）を語の途中で切らない。削るなら「っていう」のように語のまとまりごと削る
- 種類が caption 以外の演出テロップ・カードは、読みやすさと見た目を優先して修正する
- 字数の上限を守る（全角 1 字・半角英数字 0.5 字で数える）
- 「前回の案」があるときは、その案が採用されなかった理由を直した案を返す
- 直せない場合は元の文字をそのまま返す
- 入力の id ごとに 1 件ずつ返す
""";

    static readonly string[] AiChecks = ["H-07", "H-11", "S-09", "S-02"];
    /// <summary>Telops/cards sent to the LLM per run, per request, and requests in flight at once; an answer the re-check rejects is asked again
    /// with the reason (<see cref="AiRounds"/> requests at most per telop).</summary>
    public const int MaxAiTargets = 1000, BatchSize = 25, MaxParallel = 4, AiRounds = 3, Passes = 2;

    public static async Task<QaRepairResult> RunAsync(QaContext ctx, IReadOnlyCollection<string>? checkIds, IHighlightSelector? llm, CancellationToken ct)
    {
        var first = await RunOnceAsync(ctx, checkIds, llm, ct);
        var r = first;
        var changes = new List<QaRepairChange>(first.Changes);
        // the edits change the neighbours' room and wording, so what was declined is tried again on the edited plan (one click does what two did)
        for (int pass = 1; pass < Passes && llm != null && r.Changes.Count > 0 && r.Skipped.Any(s => QaAdvisor.IsRepairable(s.CheckId) && !s.Retry); pass++)
        {
            r = await RunOnceAsync(ctx with { Plan = r.Plan }, checkIds, llm, ct);
            changes.AddRange(r.Changes);
        }
        return r with { Changes = changes, Before = first.Before };
    }

    static async Task<QaRepairResult> RunOnceAsync(QaContext ctx, IReadOnlyCollection<string>? checkIds, IHighlightSelector? llm, CancellationToken ct)
    {
        // a stale candidate approval is not something to repair; keep it out of the comparison
        var qctx = ctx with { Approval = null };
        var before = QaEngine.PlanChecks(ctx);
        var current = QaEngine.PlanChecks(qctx);
        var plan = ctx.Plan;
        // repairs never touch the timeline: word times, cut points and the caption checker are computed once
        var prep = new Prep(plan, ctx);
        var flags = Flags(plan, prep);
        var changes = new List<QaRepairChange>(); var skipped = new List<QaRepairSkip>();
        var targets = current.Where(q => q.Status is QaStatus.Warn or QaStatus.Fail && (checkIds is not { Count: > 0 } || checkIds.Contains(q.CheckId)))
            .SelectMany(q => (q.Items ?? []).Select(i => (q.CheckId, Item: i))).ToList();
        var done = new HashSet<(string, string)>();

        string? Try(Proposal pr)
        {
            // rule proposals keep every caption word (a rule that moves one is a bug); an AI proposal may correct the wording and is re-checked below
            if (pr.CheckId != "H-10" && pr.Method == "rule" && !CaptionsPreserved(plan, pr.Plan))
                return "字幕の語句や発話との対応が意図せず変わるため採用しませんでした";
            var after = QaEngine.PlanChecks(qctx with { Plan = pr.Plan });
            var why = Regression(current, plan, after, pr.Plan, pr);
            if (why != null) return why;
            plan = pr.Plan with { Provenance = pr.Plan.Provenance with { Edits = [.. pr.Plan.Provenance.Edits, new EditRecord(DateTimeOffset.Now, "qa_repair", pr.Item.Target, pr.Before, pr.After)] } };
            current = after;
            flags = Flags(plan, prep);
            changes.Add(new(pr.CheckId, pr.Item.Target, pr.Item.Kind, pr.Method, pr.Before, pr.After, pr.NeedsApproval, pr.Item.Start, pr.Item.End));
            // one edit can clear other findings too (H-07 and H-11 on one telop; a merge clears both captions it joins)
            foreach (var (c, i) in targets) if (!(current.FirstOrDefault(q => q.CheckId == c)?.Items ?? []).Any(x => x.Target == i.Target)) done.Add((c, i.Target));
            return null;
        }

        // 1) rules: candidates from the least to the most invasive, the first one the re-check accepts is kept
        var ruleWhy = new Dictionary<(string, string), string>();
        void RulePass()
        {
            foreach (var (check, item) in targets)
            {
                if (done.Contains((check, item.Target))) continue;
                var candidates = RuleProposals(check, plan, ctx, item, prep, flags).ToList();
                if (candidates.Count == 0)
                {
                    if (check is "S-01" or "S-02" or "S-08" && item.Kind == "telop" && plan.Telops.Any(t => t.Id == item.Target))
                        ruleWhy[(check, item.Target)] = Unfixable(check, plan, ctx, prep, item.Target);
                    continue;
                }
                string? why = null;
                foreach (var pr in candidates)
                {
                    var w = Try(pr);
                    if (w == null) { why = null; break; }
                    why ??= w;
                }
                if (why == null) { done.Add((check, item.Target)); continue; }
                ruleWhy[(check, item.Target)] = why;
            }
        }
        RulePass();
        // a rule that does not work out leaves AI-capable findings to the LLM step below
        foreach (var (check, item) in targets)
            if (!done.Contains((check, item.Target)) && !AiChecks.Contains(check) && ruleWhy.TryGetValue((check, item.Target), out var rw0) && !IsCaption(item.Target))
                skipped.Add(new(check, item.Target, rw0, item.Start));

        // 2) LLM text repair: presentation telops/cards, and captions the rules could not fix (ASR is not perfect; the answer is checked in TextProposal).
        var remaining = targets.Where(x => !done.Contains((x.CheckId, x.Item.Target))).ToList();
        bool IsCaption(string id) => plan.Telops.Any(t => t.Id == id && t.Type == TelopType.Caption);
        var aiTargets = remaining.Where(x => x.Item.Kind is "telop" or "insert"
            && (IsCaption(x.Item.Target) ? WordChecks.Contains(x.CheckId) : AiChecks.Contains(x.CheckId))).ToList();
        // the reason shown for a caption is the rule's, plus what the LLM did (or why it was not asked)
        foreach (var x in aiTargets.Where(x => IsCaption(x.Item.Target))) skipped.RemoveAll(s => s.CheckId == x.CheckId && s.Target == x.Item.Target);
        string? llmName = null;
        if (aiTargets.Count > 0)
        {
            if (llm == null)
                foreach (var (c, i) in aiTargets)
                    skipped.Add(new(c, i.Target, IsCaption(i.Target) && ruleWhy.TryGetValue((c, i.Target), out var rw0)
                        ? $"{rw0}。LLM が設定されていないため、AI による字幕の修正もできません（設定で Microsoft Foundry / GitHub Copilot を選んでください）"
                        : "LLM が設定されていないため自動修復できません（設定で Microsoft Foundry / GitHub Copilot を選んでください）", i.Start));
            else
            {
                llmName = $"{llm.Name} ({llm.Model})";
                // H-* (blocking) first, then the rarer checks (a flood of one check must not crowd out the others), then by time;
                // bounded per run (a few parallel LLM calls), the rest reported for the next click
                var freq = aiTargets.GroupBy(x => x.CheckId).ToDictionary(g => g.Key, g => g.Count());
                var all = aiTargets.GroupBy(x => x.Item.Target)
                    .OrderBy(g => g.Any(x => x.CheckId.StartsWith("H-", StringComparison.Ordinal)) ? 0 : 1)
                    .ThenBy(g => g.Min(x => freq[x.CheckId])).ThenBy(g => g.First().Item.Start ?? double.MaxValue).ToList();
                var groups = all.Take(MaxAiTargets).ToList();
                foreach (var g in all.Skip(MaxAiTargets)) foreach (var x in g) skipped.Add(new(x.CheckId, g.Key, $"一度に AI で直す上限（{MaxAiTargets} 件）を超えました。もう一度「Copilotで自動修復」を押すと続きを直します", x.Item.Start, Retry: true));
                // a rejected answer is asked again once, with what was wrong with it (as a reviewer sends a subtitle back to the translator)
                var feedback = new Dictionary<string, string>();
                var lastWhy = new Dictionary<string, string>();
                var pending = groups;
                for (int round = 0; round < AiRounds && pending.Count > 0; round++)
                {
                    var answers = new Dictionary<string, Answer>();
                    var failed = new Dictionary<string, string>();
                    using var gate = new SemaphoreSlim(MaxParallel);
                    var snapshot = plan;
                    // S-01 captions too short to say anything get condensed with their neighbours; a caption belongs to one unit per round
                    var units = new Dictionary<string, List<string>>();
                    var claimed = new HashSet<string>();
                    var owner = new Dictionary<string, string>();
                    var ask = new List<IGrouping<string, (string CheckId, QaItem Item)>>();
                    foreach (var g in pending)
                    {
                        if (claimed.Contains(g.Key)) continue;
                        var u = IsCaption(g.Key) && g.Any(x => x.CheckId == "S-01") ? Unit(snapshot, ctx, prep, g.Key, claimed, round == 0 ? 0.6 : 1.0) : [g.Key];
                        foreach (var id in u) { claimed.Add(id); if (id != g.Key) owner[id] = g.Key; }
                        units[g.Key] = u;
                        ask.Add(g);
                    }
                    var batches = await Task.WhenAll(ask.Chunk(BatchSize).Select(async b =>
                    {
                        await gate.WaitAsync(ct);
                        try { return (b, Answers: await AskAsync(llm, snapshot, ctx, prep, b.Select(g => (g.Key, g.Select(x => x.CheckId).ToList(), g.Select(x => x.Item.Detail).ToList(), feedback.GetValueOrDefault(g.Key), units[g.Key])).ToList(), ct), Error: (string?)null); }
                        // one failed request does not lose the others
                        catch (Exception ex) when (ex is not OperationCanceledException) { return (b, Answers: new Dictionary<string, Answer>(), Error: ex.Message); }
                        finally { gate.Release(); }
                    }));
                    foreach (var (b, ans, err) in batches)
                    {
                        foreach (var kv in ans) answers.TryAdd(kv.Key, kv.Value);
                        if (err != null) foreach (var g in b) failed[g.Key] = err;
                    }
                    var retry = new List<IGrouping<string, (string CheckId, QaItem Item)>>();
                    foreach (var g in pending)
                    {
                        if (g.All(x => done.Contains((x.CheckId, x.Item.Target)))) { lastWhy.Remove(g.Key); continue; }
                        // condensed into a neighbour's unit: what that unit's answer did decides
                        if (!units.ContainsKey(g.Key))
                        {
                            var o = owner.GetValueOrDefault(g.Key);
                            if (o != null && lastWhy.TryGetValue(o, out var ow) && !feedback.ContainsKey(g.Key)) lastWhy[g.Key] = ow;
                            else lastWhy[g.Key] = "前後の字幕とまとめた修正案が採用されませんでした";
                            retry.Add(g);
                            continue;
                        }
                        if (failed.TryGetValue(g.Key, out var err)) { lastWhy[g.Key] = "LLM の呼び出しに失敗しました: " + err; continue; }
                        if (!answers.TryGetValue(g.Key, out var answer)) { lastWhy[g.Key] = "LLM が修正案を返しませんでした"; continue; }
                        // the item may have been renamed or merged away by an earlier change in this run
                        var open = g.Where(x => !done.Contains((x.CheckId, x.Item.Target))).ToList();
                        var (pr, why) = TextProposal(plan, ctx, prep, open[0].CheckId, open[0].Item, answer, units[g.Key]);
                        why ??= pr == null ? "修正案を作れませんでした" : Try(pr);
                        if (why == null)
                        {
                            if (g.All(x => done.Contains((x.CheckId, x.Item.Target)))) { lastWhy.Remove(g.Key); continue; }
                            why = "修正後も指摘が残っています";
                        }
                        lastWhy[g.Key] = why;
                        feedback[g.Key] = $"前回の案「{answer.Text}」は採用されませんでした（{why}）";
                        retry.Add(g);
                    }
                    pending = retry;
                }
                foreach (var g in groups)
                {
                    if (!lastWhy.TryGetValue(g.Key, out var why)) continue;
                    string Why(string c) => why + (ruleWhy.TryGetValue((c, g.Key), out var rw) ? $"。ルールでも直せませんでした（{rw}）" : "");
                    foreach (var x in g.Where(x => !done.Contains((x.CheckId, x.Item.Target)))) skipped.Add(new(x.CheckId, g.Key, Why(x.CheckId), x.Item.Start));
                }
            }
        }

        // 3) an AI rewrite changes the neighbours' room (a shorter caption needs less time, a moved particle now fits): the rules get another pass
        if (changes.Any(c => c.Method == "ai"))
        {
            RulePass();
            skipped.RemoveAll(s => done.Contains((s.CheckId, s.Target)));
        }

        // 4) whatever is left needs a person
        foreach (var (c, i) in targets)
            if (!done.Contains((c, i.Target)) && !skipped.Any(s => s.CheckId == c && s.Target == i.Target))
                skipped.Add(new(c, i.Target, QaAdvisor.IsRepairable(c) ? "自動では直せない指摘です"
                    : c == "H-08" ? "テロップ・カードの承認は人が内容を確認して行います（自動では承認しません）" : "人の判断が必要な項目です（推奨する修正方法を参照）", i.Start));

        var final = QaEngine.PlanChecks(ctx with { Plan = plan });
        return new(plan, changes, skipped, before, final, llmName);
    }

    internal static int Rank(QaStatus s) => s switch { QaStatus.Fail => 2, QaStatus.Warn => 1, _ => 0 };

    /// <summary>
    /// Per finding, whether 「Copilotで自動修復」 will fix it, without running it: a rule finding counts when a candidate passes the same word-level
    /// test the repair applies (<see cref="LocalOk"/>), an AI finding when an LLM is configured. The rest get a reason, and a check with nothing
    /// fixable stops offering a repair button. Runs only where results are shown (PlanChecks stays fast for the repair loop itself).
    /// </summary>
    public static List<QaResult> Assess(QaContext ctx, List<QaResult> results, bool llm)
    {
        var plan = ctx.Plan;
        Prep? prep = null; Dictionary<string, HashSet<string>>? flags = null;
        var caption = plan.Telops.Where(t => t.Type == TelopType.Caption).Select(t => t.Id).ToHashSet();
        // H-10/H-11 have few findings: their rule is checked with the full re-check the repair applies (it may make another check worse)
        var qctx = ctx with { Approval = null };
        List<QaResult>? current = null;
        bool Accepted(Proposal? pr)
        {
            if (pr == null || pr.CheckId != "H-10" && pr.Method == "rule" && !CaptionsPreserved(plan, pr.Plan)) return false;
            current ??= QaEngine.PlanChecks(qctx);
            return Regression(current, plan, QaEngine.PlanChecks(qctx with { Plan = pr.Plan }), pr.Plan, pr) == null;
        }
        string? Mark(string check, QaItem i)
        {
            bool text = i.Kind is "telop" or "insert" && !caption.Contains(i.Target);
            switch (check)
            {
                case "H-10": return Accepted(MaskProposal(plan, ctx, i)) ? "rule" : null;
                case "H-11": return Accepted(BindProposal(plan, ctx, i)) ? "rule" : text && llm ? "ai" : null;
                case "H-07" or "S-09": return text && llm ? "ai" : null;
                case "S-01" or "S-02" or "S-08" when caption.Contains(i.Target):
                    prep ??= new Prep(plan, ctx); flags ??= Flags(plan, prep);
                    return RuleProposals(check, plan, ctx, i, prep, flags).Any() ? "rule" : llm ? "ai" : null;
                case "S-02": return text && llm ? "ai" : null;
                default: return null;
            }
        }
        var res = new List<QaResult>(results.Count);
        foreach (var q in results)
        {
            if (q.Advice is not { } a || q.Items is not { Count: > 0 } items || !QaAdvisor.IsRepairable(q.CheckId)) { res.Add(q); continue; }
            var marked = items.Select(i =>
            {
                var m = Mark(q.CheckId, i);
                string? note = null;
                if (m == null && i.Kind == "telop" && caption.Contains(i.Target) && q.CheckId is "S-01" or "S-02" or "S-08")
                {
                    prep ??= new Prep(plan, ctx);
                    note = Unfixable(q.CheckId, plan, ctx, prep, i.Target);
                }
                else if (m == null && q.CheckId is "H-07" or "H-11" or "S-02" or "S-09" && !llm && i.Kind is "telop" or "insert" && !caption.Contains(i.Target))
                    note = "LLM が設定されていないため自動では直せません";
                return i with { Repair = m, Note = note };
            }).ToList();
            int fixable = marked.Count(i => i.Repair != null);
            var reasons = marked.Where(i => i.Repair == null && i.Note != null).GroupBy(i => Category(i.Note!)).OrderByDescending(g => g.Count())
                .Select(g => $"{g.Count()} 件: {g.Key}").ToList();
            var remaining = fixable == marked.Count ? null
                : $"自動で直せない {marked.Count - fixable} 件は警告のまま残ります" + (reasons.Count > 0 ? $"（{string.Join(" / ", reasons)}）" : "");
            var repair = fixable == 0 ? a.Repair == "manual" ? "manual" : "none"
                : a.Repair == "ai" && !marked.Any(i => i.Repair == "ai") ? "rule" : a.Repair;
            var advice = a with { Fixable = fixable, Remaining = remaining, Repair = repair };
            res.Add(q with { Items = marked, Advice = advice });
        }
        return res;
    }

    // the reason without the per-caption numbers, to group findings
    static string Category(string note)
    {
        int k = note.IndexOf('：');
        return k > 0 ? note[..k] : note;
    }

    /// <summary>Why no rule fixes this caption finding. For S-01 the bound is computed from the words: even shown from <see cref="LeadIn"/> before
    /// its first word to <see cref="TelopBuilder.CaptionHoldMax"/> after its last (never over the neighbours' words), is it still too fast?</summary>
    static string Unfixable(string check, EditPlan plan, QaContext ctx, Prep prep, string id)
    {
        var limits = $"1 行 {prep.Checks.LineChars} 字・毎秒 {ctx.Preset.Telop.Caption.MaxCps} 字";
        if (check == "S-02") return $"話す速さか言葉の切れ目のため、区切り直すと別の字幕が基準を超えます：基準 {limits}";
        if (check == "S-08") return $"前の字幕へ移す・区切り直す・結合のどれでも、ほかの字幕が基準を超えるか話者・カットが変わります：基準 {limits}";
        var caps = Caps(plan);
        int i = caps.FindIndex(t => t.Id == id);
        if (i < 0 || prep.Span(caps[i]) is not { } s) return $"表示時間の延長や、前後の字幕への付け替え・結合では基準に収まりません：基準 {limits}";
        double w = JapaneseText.DisplayWidth(caps[i].Text), max = ctx.Preset.Telop.Caption.MaxCps;
        double lo = Math.Max(0, s.First - LeadIn), hi = Math.Min(plan.Duration, s.Last + TelopBuilder.CaptionHoldMax);
        if (i > 0 && prep.Span(caps[i - 1]) is { } a) lo = Math.Max(lo, a.Last + Gap);
        if (i + 1 < caps.Count && prep.Span(caps[i + 1]) is { } b) hi = Math.Min(hi, b.First - Gap);
        double spoken = w / Math.Max(0.05, s.Last - s.First), best = w / Math.Max(0.05, hi - lo);
        return best > max + 0.01
            ? $"話す速さが基準を超えています：発話は毎秒 {spoken:F1} 字、前後の空き時間まで表示しても毎秒 {best:F1} 字（基準 {max} 字）"
            : $"前後の字幕も速く、表示を延ばすと隣の字幕が基準を超えます：結合や付け替えでも収まりません（基準 {limits}）";
    }

    /// <summary>S-01/S-02/S-08 are judged by the spoken words they flag, not by telop ids: a split or a merge renames captions, yet only showing
    /// more words too fast / too wide / badly broken is a regression.</summary>
    static readonly string[] WordChecks = ["S-01", "S-02", "S-08"];

    static List<Telop> Caps(EditPlan p) => p.Telops.Where(t => t.Enabled && t.Type == TelopType.Caption).OrderBy(t => t.Start).ToList();
    static IEnumerable<string> Keys(Telop t) => t.SourceWordIds.Count > 0 ? t.SourceWordIds : ["#" + t.Id];
    static HashSet<string> TargetKeys(EditPlan plan, string target) =>
        plan.Telops.FirstOrDefault(t => t.Id == target) is { Type: TelopType.Caption } t ? Keys(t).ToHashSet() : ["#" + target];

    static HashSet<string> FlaggedKeys(List<QaResult> res, EditPlan plan, string check)
    {
        var set = new HashSet<string>();
        foreach (var i in res.FirstOrDefault(q => q.CheckId == check)?.Items ?? []) set.UnionWith(TargetKeys(plan, i.Target));
        return set;
    }

    /// <summary>Null when <paramref name="next"/> clears the proposal's finding and nothing else gets worse.</summary>
    static string? Regression(List<QaResult> prev, EditPlan prevPlan, List<QaResult> next, EditPlan nextPlan, Proposal pr)
    {
        bool stays = WordChecks.Contains(pr.CheckId)
            ? FlaggedKeys(next, nextPlan, pr.CheckId).Overlaps(TargetKeys(prevPlan, pr.Item.Target))
            : (next.FirstOrDefault(q => q.CheckId == pr.CheckId)?.Items ?? []).Any(i => i.Target == pr.Item.Target);
        if (stays) return "修正しても指摘が消えないため採用しませんでした";
        var worse = new List<string>();
        foreach (var n in next)
        {
            var p = prev.FirstOrDefault(q => q.CheckId == n.CheckId);
            bool added;
            if (WordChecks.Contains(n.CheckId))
            {
                var old = FlaggedKeys(prev, prevPlan, n.CheckId);
                added = FlaggedKeys(next, nextPlan, n.CheckId).Any(k => !old.Contains(k));
            }
            else
            {
                var old = (p?.Items ?? []).Select(i => i.Target).ToHashSet();
                var add = (n.Items ?? []).Where(i => !old.Contains(i.Target)).ToList();
                // the rewritten telop (for a condensed unit, the caption that now holds the others' words) waits for approval
                if (n.CheckId == "H-08" && pr.NeedsApproval && add.All(i => i.Target == pr.Item.Target || Rewritten(prevPlan, nextPlan, i.Target))) continue;
                added = add.Count > 0;
            }
            if (Rank(n.Status) > Rank(p?.Status ?? QaStatus.Pass) || added) worse.Add(n.CheckId);
        }
        return worse.Count == 0 ? null : $"修正すると {string.Join("・", worse)} の指摘が増えるため採用しませんでした";
    }

    static bool Rewritten(EditPlan prev, EditPlan next, string id) =>
        prev.Telops.FirstOrDefault(x => x.Id == id) is { } a && next.Telops.FirstOrDefault(x => x.Id == id) is { } b && (a.Text != b.Text || !a.SourceWordIds.SequenceEqual(b.SourceWordIds));

    /// <summary>Precomputed per timeline (repairs never change it).</summary>
    sealed class Prep
    {
        public readonly List<TelopBuilder.Mapped> MappedList;
        public readonly Dictionary<string, TelopBuilder.Mapped> Mapped;
        public readonly Dictionary<string, int> WordIndex = [];
        public readonly List<double> Cuts = [];
        public readonly CaptionChecks Checks;

        public Prep(EditPlan plan, QaContext ctx)
        {
            MappedList = TelopBuilder.MapWords(plan.Timeline, ctx.Transcript);
            Mapped = MappedList.GroupBy(m => m.Word.Id).ToDictionary(g => g.Key, g => g.First());
            for (int k = 0; k < ctx.Transcript.Words.Count; k++) WordIndex.TryAdd(ctx.Transcript.Words[k].Id, k);
            double acc = 0;
            foreach (var c in plan.Timeline) { acc += c.Length; Cuts.Add(acc); }
            Checks = new CaptionChecks(ctx.Preset, plan.Canvas.Width, ctx.Transcript, plan.ProperNouns);
        }

        /// <summary>Output time of the caption's first and last recognised word.</summary>
        public (double First, double Last)? Span(Telop x)
        {
            double first = double.MaxValue, last = double.MinValue;
            foreach (var id in x.SourceWordIds)
                if (Mapped.TryGetValue(id, out var m)) { first = Math.Min(first, m.Start); last = Math.Max(last, m.End); }
            return first <= last ? (first, last) : null;
        }
    }

    // a caption can only start with a particle of a caption that is still on screen, a few captions back at most
    static IEnumerable<Telop> Earlier(List<Telop> caps, int i) => caps.Skip(Math.Max(0, i - 4)).Take(i - Math.Max(0, i - 4));

    /// <summary>Spoken words (or #id of a caption without words) flagged by S-01/S-02/S-08 in <paramref name="plan"/>.</summary>
    static Dictionary<string, HashSet<string>> Flags(EditPlan plan, Prep prep)
    {
        var caps = Caps(plan);
        var res = WordChecks.ToDictionary(c => c, _ => new HashSet<string>());
        for (int i = 0; i < caps.Count; i++)
            foreach (var c in WordChecks)
                if (prep.Checks.Of(c, caps[i], Earlier(caps, i)) != null) res[c].UnionWith(Keys(caps[i]));
        return res;
    }

    static bool Same(Telop a, Telop b) => a.Start == b.Start && a.End == b.End && a.Text == b.Text && a.SourceWordIds.SequenceEqual(b.SourceWordIds);

    /// <summary>The word-level regression test of <see cref="Regression"/>, run only on the captions a candidate touches (and the one after each,
    /// whose 「先頭が」 depends on it): the target's words leave <paramref name="check"/> and no caption check flags a word it did not flag before.</summary>
    static bool LocalOk(EditPlan before, EditPlan after, Dictionary<string, HashSet<string>> flags, string check, string targetId, Prep prep)
    {
        var old = new Dictionary<string, Telop>();
        foreach (var t in before.Telops) if (t.Enabled && t.Type == TelopType.Caption) old.TryAdd(t.Id, t);
        var targetKeys = TargetKeys(before, targetId);
        var caps = Caps(after);
        var window = new SortedSet<int>();
        for (int i = 0; i < caps.Count; i++)
        {
            var x = caps[i];
            if (!old.TryGetValue(x.Id, out var o) || !Same(o, x) || Keys(x).Any(targetKeys.Contains))
            {
                window.Add(i);
                if (i + 1 < caps.Count) window.Add(i + 1);
            }
        }
        foreach (var i in window)
        {
            var keys = Keys(caps[i]).ToList();
            foreach (var c in WordChecks)
            {
                if (prep.Checks.Of(c, caps[i], Earlier(caps, i)) == null) continue;
                if (c == check && keys.Any(targetKeys.Contains)) return false;
                if (!keys.All(flags[c].Contains)) return false;
            }
        }
        return true;
    }

    static EditPlan SetTelop(EditPlan plan, string id, Func<Telop, Telop> f) => plan with { Telops = plan.Telops.Select(t => t.Id == id ? f(t) : t).ToList() };
    static EditPlan SetInsert(EditPlan plan, string id, Func<Insert, Insert> f) => plan with { Inserts = plan.Inserts.Select(i => i.Id == id ? f(i) : i).ToList() };

    /// <summary>
    /// S-01 for a caption that only says «はい», «うん», «あの»… and is gone before it can be read even shown over all the free time around it:
    /// subtitlers leave such backchannels and fillers out. The caption is switched off (kept in the plan, so it can be turned back on).
    /// </summary>
    static Proposal? DropProposal(EditPlan plan, QaContext ctx, QaItem item, Prep prep)
    {
        if (plan.Language != "ja-JP" || plan.Telops.FirstOrDefault(x => x.Id == item.Target) is not { Enabled: true, Type: TelopType.Caption } t || !Interjection(t.Text)) return null;
        if (Window(plan, ctx, t.Id, prep) is { } w && JapaneseText.DisplayWidth(t.Text) / ctx.Preset.Telop.Caption.MaxCps <= w.MaxEnd - w.MinStart) return null;
        return new("S-01", item, "rule", SetTelop(plan, t.Id, x => x with { Enabled = false }), t.Text, "（字幕にしない：相づち・言いよどみ）", false);
    }

    static readonly System.Text.RegularExpressions.Regex InterjectionRx = new(
        @"^(?:(?:はい|ええ|えー|え|うん|うーん|うむ|ん|んー|ああ|あー|あ|おお|おー|お|へえ|へー|ほう|ほー|はあ|はー|わあ|わー|うわ|あの|あのー|えっと|えーっと|まあ|まぁ|なんか|ね|ねえ)[、，。！？!?…ー\s　]*)+$");

    static bool Interjection(string text) => text.Length > 0 && InterjectionRx.IsMatch(text.Trim());

    static bool CaptionsPreserved(EditPlan before, EditPlan after)
    {
        // a backchannel/filler caption switched off by DropProposal is the one caption change a rule may make
        var off = after.Telops.Where(t => !t.Enabled && t.Type == TelopType.Caption && Interjection(t.Text)).Select(t => t.Id).ToHashSet();
        List<Telop> Caps(EditPlan p) => p.Telops.Where(t => t.Enabled && t.Type == TelopType.Caption && !off.Contains(t.Id)).OrderBy(t => t.Start).ToList();
        var a = Caps(before); var b = Caps(after);
        return Clean(string.Concat(a.Select(t => t.Text))) == Clean(string.Concat(b.Select(t => t.Text)))
            && a.SelectMany(t => t.SourceWordIds).SequenceEqual(b.SelectMany(t => t.SourceWordIds));
    }

    static Proposal? MaskProposal(EditPlan plan, QaContext ctx, QaItem item)
    {
        var mask = Masking.Clean(ctx.MaskWords);
        if (item.Kind == "telop" && plan.Telops.FirstOrDefault(t => t.Id == item.Target) is { } t)
        {
            var s = Masking.MaskText(t.Text, mask);
            return s == t.Text ? null : new("H-10", item, "rule", SetTelop(plan, t.Id, x => x with { Text = s }), t.Text, s, false);
        }
        if (item.Kind == "insert" && plan.Inserts.FirstOrDefault(i => i.Id == item.Target) is { } ins)
        {
            var s = Masking.MaskText(ins.Text, mask);
            return s == ins.Text ? null : new("H-10", item, "rule", SetInsert(plan, ins.Id, x => x with { Text = s }), ins.Text, s, false);
        }
        return null;
    }

    static Proposal? BindProposal(EditPlan plan, QaContext ctx, QaItem item)
    {
        if (plan.Telops.FirstOrDefault(t => t.Id == item.Target) is not { } t || !TelopGrounding.Applies(t)) return null;
        var bound = TelopGrounding.Bind(t with { SourceWordIds = [] }, plan.Timeline, ctx.Transcript, ctx.Dictionary, plan.Series);
        if (bound.SourceWordIds.Count == 0 || bound.SourceWordIds.SequenceEqual(t.SourceWordIds)
            || TelopGrounding.Problems(bound, plan.Timeline, ctx.Transcript, ctx.Dictionary, plan.Series).Count > 0) return null;
        string Words(Telop x) => string.Concat(ctx.Transcript.Words.Where(w => x.SourceWordIds.Contains(w.Id)).Select(w => w.Text));
        return new("H-11", item, "rule", SetTelop(plan, t.Id, _ => bound), t.SourceWordIds.Count == 0 ? "（根拠なし）" : Words(t), "根拠: " + Words(bound), false);
    }

    /// <summary>S-08 「先頭が「は」」: move the caption's leading particles/auxiliaries to the end of the previous caption, with their words and time.</summary>
    static Proposal? KinsokuProposal(EditPlan plan, QaContext ctx, QaItem item, Prep prep)
    {
        if (!item.Detail.StartsWith("先頭が", StringComparison.Ordinal)) return null;
        var caps = plan.Telops.Where(x => x.Enabled && x.Type == TelopType.Caption).ToList();
        if (caps.FirstOrDefault(x => x.Id == item.Target) is not { } t) return null;
        var prev = caps.Where(o => o.End >= t.Start - 0.05 && o.Start < t.Start).OrderByDescending(o => o.Start).FirstOrDefault();
        if (prev == null || prev.Speaker != t.Speaker) return null;
        if (prep.Cuts.Any(cut => cut > prev.Start + 0.05 && cut < t.End - 0.05)) return null;
        var words = ctx.Transcript.Words;
        int n = 0; var prefix = "";
        while (n < t.SourceWordIds.Count - 1 && prep.WordIndex.TryGetValue(t.SourceWordIds[n], out var wi) && words[wi] is var w && !JapaneseText.IsPunct(w.Text) && !JapaneseText.CanStartLine(w.Text)) { prefix += w.Text; n++; }
        if (n == 0 || !t.Text.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var rest = t.Text[prefix.Length..].TrimStart();
        var joined = prev.Text + prefix;
        if (rest.Length == 0 || joined.Length > PlanEditor.MaxTelopLength) return null;
        var lastMoved = prep.Mapped.GetValueOrDefault(t.SourceWordIds[n - 1]);
        var nextWord = prep.Mapped.GetValueOrDefault(t.SourceWordIds[n]);
        if (lastMoved == null) return null;
        double start = Math.Round(Math.Max(t.Start, nextWord?.Start ?? lastMoved.End), 3);
        if (start > t.End - 0.3) return null;
        double prevEnd = Math.Round(Math.Min(start, Math.Max(prev.End, lastMoved.End)), 3);
        var p2 = SetTelop(plan, prev.Id, x => x with { Text = joined, End = prevEnd, SourceWordIds = [.. x.SourceWordIds, .. t.SourceWordIds.Take(n)] });
        p2 = SetTelop(p2, t.Id, x => x with { Text = rest, Start = start, SourceWordIds = t.SourceWordIds.Skip(n).ToList() });
        return new("S-08", item, "rule", p2, $"{prev.Text}｜{t.Text}", $"{joined}｜{rest}", false);
    }

    /// <summary>S-08 on a telop or card: drop the closing bracket / 、 at its head or the opening bracket at its tail (no word is lost). Captions are left to the renderer and the resegmenter.</summary>
    static Proposal? EdgeProposal(EditPlan plan, QaItem item)
    {
        if (item.Kind == "telop" && plan.Telops.FirstOrDefault(t => t.Id == item.Target) is { Type: not TelopType.Caption } t)
        {
            var s = JapaneseText.KinsokuSafe(t.Text);
            return s == t.Text ? null : new("S-08", item, "rule", SetTelop(plan, t.Id, x => x with { Text = s }), t.Text, s, false);
        }
        if (item.Kind == "insert" && plan.Inserts.FirstOrDefault(i => i.Id == item.Target) is { } ins)
        {
            var s = JapaneseText.KinsokuSafe(ins.Text);
            return s == ins.Text ? null : new("S-08", item, "rule", SetInsert(plan, ins.Id, x => x with { Text = s }), ins.Text, s, false);
        }
        return null;
    }

    static IEnumerable<Proposal> One(Proposal? p) => p == null ? [] : [p];

    /// <summary>Rule candidates for one finding, least invasive first. Captions keep the speaker's exact words: only time, grouping and word boundaries move.
    /// Caption candidates must pass <see cref="LocalOk"/> (the cheap form of the word-level re-check) before the full re-check sees them.</summary>
    static IEnumerable<Proposal> RuleProposals(string check, EditPlan plan, QaContext ctx, QaItem item, Prep prep, Dictionary<string, HashSet<string>> flags)
    {
        var all = check switch
        {
            "H-10" => One(MaskProposal(plan, ctx, item)),
            "H-11" => One(BindProposal(plan, ctx, item)),
            "S-08" => One(EdgeProposal(plan, item)).Concat(One(KinsokuProposal(plan, ctx, item, prep))).Concat(Resegment(plan, ctx, item, check, prep)),
            "S-01" => One(TimingProposal(plan, ctx, item, prep)).Concat(Resegment(plan, ctx, item, check, prep)).Concat(One(DropProposal(plan, ctx, item, prep))),
            "S-02" => Resegment(plan, ctx, item, check, prep),
            _ => [],
        };
        return WordChecks.Contains(check) ? all.Where(pr => LocalOk(plan, pr.Plan, flags, check, item.Target, prep)) : all;
    }

    /// <summary>S-01 by timing, before touching words: show the caption longer, into the free time around it
    /// (≤ <see cref="TelopBuilder.CaptionHoldMax"/> after its last word, ≤ <see cref="LeadIn"/> before its first, 2-frame gap to the neighbouring captions).
    /// The previous caption gives up its hold after its last word when it can still be read in the time left.</summary>
    static Proposal? TimingProposal(EditPlan plan, QaContext ctx, QaItem item, Prep prep)
    {
        if (plan.Telops.FirstOrDefault(x => x.Id == item.Target) is not { Enabled: true, Type: TelopType.Caption } t) return null;
        if (Stretch(plan, ctx, t.Id, prep) is not { } s) return null;
        return new("S-01", item, "rule", s.Plan, $"表示 {t.End - t.Start:F2} 秒", $"表示 {s.End - s.Start:F2} 秒{s.Note}", false);
    }

    /// <summary>The caption <paramref name="id"/> shown long enough to read, within the free time around it; null when it already is or cannot be.</summary>
    static (EditPlan Plan, double Start, double End, string Note)? Stretch(EditPlan plan, QaContext ctx, string id, Prep prep)
    {
        if (Window(plan, ctx, id, prep) is not { } w) return null;
        var (t, prev, minStart, maxEnd) = w;
        double need = JapaneseText.DisplayWidth(t.Text) / ctx.Preset.Telop.Caption.MaxCps + 0.02;
        if (t.End - t.Start >= need) return null;
        double end = Math.Max(t.End, Math.Min(maxEnd, t.Start + need));
        double start = Math.Min(t.Start, Math.Max(minStart, end - need));
        end = Math.Floor(end * 100) / 100; start = Math.Ceiling(start * 100) / 100;
        if (end - start < need - 0.02 - 1e-6 || (end <= t.End && start >= t.Start)) return null;
        var p2 = SetTelop(plan, t.Id, x => x with { Start = start, End = end });
        var note = "";
        if (prev != null && start < prev.End + Gap - 1e-6)
        {
            double prevEnd = Math.Floor((start - Gap) * 100) / 100;
            p2 = SetTelop(p2, prev.Id, x => x with { End = prevEnd });
            note = $"（前の字幕の余韻を {prev.End - prevEnd:F2} 秒ゆずる）";
        }
        return (p2, start, end, note);
    }

    /// <summary>The longest the caption <paramref name="id"/> may be shown: from <see cref="LeadIn"/> before its first word (after the previous caption,
    /// which keeps the time it needs to be read) to <see cref="TelopBuilder.CaptionHoldMax"/> after its last word (before the next caption).</summary>
    static (Telop Caption, Telop? Prev, double MinStart, double MaxEnd)? Window(EditPlan plan, QaContext ctx, string id, Prep prep)
    {
        var caps = plan.Telops.Where(x => x.Enabled && x.Type == TelopType.Caption).ToList();
        if (caps.FirstOrDefault(x => x.Id == id) is not { } t) return null;
        double cps = ctx.Preset.Telop.Caption.MaxCps;
        (double First, double Last) Span(Telop x) => prep.Span(x) ?? (x.Start, x.End);
        var (first, last) = Span(t);
        double nextStart = caps.Where(o => o.Id != t.Id && o.Start >= t.End - 1e-3).Select(o => o.Start).DefaultIfEmpty(double.MaxValue).Min();
        var prev = caps.Where(o => o.Id != t.Id && o.End <= t.Start + 1e-3).OrderByDescending(o => o.End).FirstOrDefault();
        double prevFloor = 0;
        if (prev != null)
        {
            double prevNeed = JapaneseText.DisplayWidth(prev.Text) / cps + 0.02;
            prevFloor = Math.Min(prev.End, Math.Max(Span(prev).Last, prev.Start + prevNeed));
        }
        double maxEnd = Math.Max(t.End, Math.Min(Math.Min(nextStart - Gap, last + TelopBuilder.CaptionHoldMax), plan.Duration));
        double minStart = Math.Min(t.Start, Math.Max(Math.Max(prevFloor + Gap, first - LeadIn), 0));
        return (t, prev, minStart, maxEnd);
    }

    const double Gap = 2 / 30.0, LeadIn = 0.25, MaxJoinGap = 0.6, MaxUnitSec = 7;

    static bool JoinableCaps(Telop a, Telop b, Prep prep) => b.Start - a.End <= MaxJoinGap && a.Speaker == b.Speaker && !prep.Cuts.Any(c => c > a.Start + 0.05 && c < b.End - 0.05);

    /// <summary>
    /// The captions the LLM condenses together for S-01. A caption whose free time holds well under the words it carries cannot be shortened
    /// without losing what was said («はい»→«は»), so, as a subtitler builds one subtitle event over several short utterances, it is joined
    /// with up to 3 neighbours (same speaker, no cut, ≤ <see cref="MaxJoinGap"/> apart, ≤ <see cref="MaxUnitSec"/> s) into one caption shown over
    /// their whole time. The smallest run whose budget keeps ≥ 60% of the text wins, else the run that keeps the most.
    /// </summary>
    static List<string> Unit(EditPlan plan, QaContext ctx, Prep prep, string id, IReadOnlySet<string> claimed, double need = 0.6)
    {
        var caps = plan.Telops.Where(x => x.Enabled && x.Type == TelopType.Caption).OrderBy(x => x.Start).ToList();
        int i = caps.FindIndex(x => x.Id == id);
        if (i < 0) return [id];
        double ratio(int lo, int hi)
        {
            if (Window(plan, ctx, caps[lo].Id, prep) is not { } a || Window(plan, ctx, caps[hi].Id, prep) is not { } b) return 0;
            double width = 0;
            for (int k = lo; k <= hi; k++) if (caps[k].Speaker == caps[lo].Speaker) width += JapaneseText.DisplayWidth(caps[k].Text);
            return Math.Min(CaptionBudget(plan, ctx), ctx.Preset.Telop.Caption.MaxCps * (b.MaxEnd - a.MinStart)) / Math.Max(1, width);
        }
        double alone = ratio(i, i);
        if (alone >= need) return [id];
        (int Lo, int Hi, double R)? best = null;
        foreach (var size in new[] { 2, 3, 4, 5 })
        {
            for (int lo = Math.Max(0, i - size + 1); lo <= i && lo + size - 1 < caps.Count; lo++)
            {
                int hi = lo + size - 1;
                // one speaker's lines; the other speaker may only chip in with a backchannel between them, which is then not subtitled
                bool ok = caps[hi].End - caps[lo].Start <= MaxUnitSec && caps[hi].Speaker == caps[lo].Speaker;
                for (int k = lo; ok && k <= hi; k++)
                    ok = (k == i || !claimed.Contains(caps[k].Id)) && (caps[k].Speaker == caps[lo].Speaker || Backchannel(caps[k]))
                        && (k == lo || (caps[k].Start - caps[k - 1].End <= MaxJoinGap && !prep.Cuts.Any(c => c > caps[k - 1].Start + 0.05 && c < caps[k].End - 0.05)));
                if (!ok) continue;
                double r = ratio(lo, hi);
                if (best == null || r > best.Value.R + 1e-9) best = (lo, hi, r);
            }
            if (best is { } b0 && b0.R >= need) break;
        }
        if (best is not { } u || u.R <= alone + 0.05) return [id];
        return caps.Skip(u.Lo).Take(u.Hi - u.Lo + 1).Select(x => x.Id).ToList();
    }

    /// <summary>A listener's short interjection («はい», «うん», «すごい») between the speaker's lines; subtitlers leave it out.</summary>
    static bool Backchannel(Telop t) => t.End - t.Start <= 1.2 && JapaneseText.DisplayWidth(t.Text) <= 6;

    /// <summary>Characters one caption may show on screen (line width × lines).</summary>
    static int CaptionBudget(EditPlan plan, QaContext ctx) => AssWriter.CaptionLineChars(ctx.Preset, plan.Canvas.Width) * Math.Max(1, ctx.Preset.Telop.Caption.MaxLines);

    /// <summary>
    /// Captions regrouped with a neighbour, words untouched: join it with the caption before/after (as subtitle editors merge a
    /// flickering 「はい」), or move words across the boundary (「…ですね｜で」, an over-long line handing its tail to the next caption).
    /// Never across a speaker change, a cut, or a pause longer than <see cref="MaxJoinGap"/>; the re-check decides what is kept.
    /// </summary>
    static IEnumerable<Proposal> Resegment(EditPlan plan, QaContext ctx, QaItem item, string check, Prep prep)
    {
        var caps = plan.Telops.Where(x => x.Enabled && x.Type == TelopType.Caption).OrderBy(x => x.Start).ToList();
        int i = caps.FindIndex(x => x.Id == item.Target);
        if (i < 0) yield break;
        var t = caps[i];
        bool Joinable(Telop a, Telop b) => JoinableCaps(a, b, prep);
        var prev = i > 0 && Joinable(caps[i - 1], t) ? caps[i - 1] : null;
        var next = i + 1 < caps.Count && Joinable(t, caps[i + 1]) ? caps[i + 1] : null;
        var p = ctx.Preset.Telop.Caption;
        double maxWidth = AssWriter.CaptionLineChars(ctx.Preset, plan.Canvas.Width) * Math.Max(1, p.MaxLines);
        // cheap pre-check: every caption the candidate produces fits on screen and stays up long enough to see (speed is judged by LocalOk)
        bool Fits(params Telop[] xs) => xs.All(x => JapaneseText.DisplayWidth(x.Text) <= maxWidth && x.End - x.Start >= 0.2);
        var wordIndex = prep.WordIndex;
        var mapped = prep.Mapped;
        // the regrouped captions then take the free time around them (as the timing rule does); the pre-check runs on the result
        EditPlan? Settle(EditPlan p2, params string[] ids)
        {
            foreach (var id in ids) if (Stretch(p2, ctx, id, prep) is { } s) p2 = s.Plan;
            return Fits([.. p2.Telops.Where(x => ids.Contains(x.Id))]) ? p2 : null;
        }

        Proposal? Merge(params Telop[] xs)
        {
            var text = xs[0].Text;
            for (int k = 1; k < xs.Length; k++)
            {
                var (a, b) = (xs[k - 1], xs[k]);
                // a sentence/clause break or a breath pause between them stays visible as a space
                bool punct = b.SourceWordIds.Count > 0 && wordIndex.TryGetValue(b.SourceWordIds[0], out var wi) && wi > 0 && JapaneseText.IsPunct(ctx.Transcript.Words[wi - 1].Text);
                bool pause = a.SourceWordIds.Count > 0 && b.SourceWordIds.Count > 0 && mapped.TryGetValue(a.SourceWordIds[^1], out var la) && mapped.TryGetValue(b.SourceWordIds[0], out var fb) && fb.Start - la.End >= 0.25;
                bool latin = text.Length > 0 && b.Text.Length > 0 && char.IsAsciiLetterOrDigit(text[^1]) && char.IsAsciiLetterOrDigit(b.Text[0]);
                text = plan.Language == "ja-JP" ? text + (punct || pause || latin ? "　" : "") + b.Text
                    : VideoLanguages.JoinWords([text, b.Text], plan.Language);
            }
            var merged = xs[0] with { End = xs[^1].End, Text = text, SourceWordIds = xs.SelectMany(x => x.SourceWordIds).ToList(), Approved = xs.All(x => x.Approved) };
            if (JapaneseText.DisplayWidth(merged.Text) > maxWidth) return null;
            var drop = xs.Skip(1).Select(x => x.Id).ToHashSet();
            if (Settle(plan with { Telops = plan.Telops.Where(x => !drop.Contains(x.Id)).Select(x => x.Id == merged.Id ? merged : x).ToList() }, merged.Id) is not { } p2) return null;
            return new(check, item, "rule", p2, string.Join("｜", xs.Select(x => x.Text)), merged.Text, false);
        }

        // words of a caption that still shows exactly its recognised words, with their output times
        List<TelopBuilder.Mapped>? Words(Telop x)
        {
            var ws = x.SourceWordIds.Select(id => mapped.GetValueOrDefault(id)).ToList();
            if (ws.Count == 0 || ws.Any(w => w == null) || Clean(string.Concat(ws.Select(w => w!.Word.Text))) != Clean(x.Text)) return null;
            return ws!;
        }
        // Math.Clamp throws when the span is shorter than 0.4s (min > max); fall back to the midpoint
        static double SafeBoundary(double at, double start, double end) =>
            Math.Round(end - start < 0.4 ? (start + end) / 2 : Math.Clamp(at, start + 0.2, end - 0.2), 3);
        IEnumerable<Proposal> Moves(Telop a, Telop b)
        {
            if (Words(a) is not { } wa || Words(b) is not { } wb) yield break;
            var all = wa.Concat(wb).ToList();
            foreach (var k in Enumerable.Range(1, all.Count - 1).Where(k => k != wa.Count && Math.Abs(k - wa.Count) <= 3).OrderBy(k => Math.Abs(k - wa.Count)))
            {
                if (JapaneseText.IsPunct(all[k].Word.Text) || CaptionText.BreakCost(all[k - 1].Word.Text, all[k].Word.Text, plan.Language) >= JapaneseText.Detached) continue;
                var (A, B) = (all.Take(k).ToList(), all.Skip(k).ToList());
                var ta = CaptionText.Join(A.Select(w => w.Word.Text), plan.Language);
                var tb = CaptionText.Join(B.Select(w => w.Word.Text), plan.Language);
                if (ta.Length == 0 || tb.Length == 0) continue;
                double boundary = SafeBoundary(B[0].Start, a.Start, b.End);
                var na = a with { Text = ta, End = boundary, SourceWordIds = A.Select(w => w.Word.Id).ToList() };
                var nb = b with { Text = tb, Start = boundary, SourceWordIds = B.Select(w => w.Word.Id).ToList() };
                if (JapaneseText.DisplayWidth(ta) > maxWidth || JapaneseText.DisplayWidth(tb) > maxWidth) continue;
                if (Settle(SetTelop(SetTelop(plan, a.Id, _ => na), b.Id, _ => nb), a.Id, b.Id) is not { } p2) continue;
                yield return new(check, item, "rule", p2, $"{a.Text}｜{b.Text}", $"{ta}｜{tb}", false);
            }
        }

        // FR-TEL-02 分割: an over-long caption becomes two at its best word boundary (a pause or a clause break first, then the more even halves);
        // the first keeps the id, the second gets a new one and starts where its first word is spoken
        IEnumerable<Proposal> Splits(Telop x)
        {
            if (Words(x) is not { Count: >= 2 } ws || x.End - x.Start < 0.4) yield break;
            var ids = plan.Telops.Select(o => o.Id).ToHashSet();
            var newId = x.Id + "b";
            for (int n = 2; ids.Contains(newId); n++) newId = $"{x.Id}b{n}";
            var options = Enumerable.Range(1, ws.Count - 1)
                .Where(k => !JapaneseText.IsPunct(ws[k].Word.Text))
                .Select(k => (k, cost: CaptionText.BreakCost(ws[k - 1].Word.Text, ws[k].Word.Text, plan.Language)))
                .Where(o => o.cost < JapaneseText.Detached)
                .Select(o =>
                {
                    var ta = CaptionText.Join(ws.Take(o.k).Select(w => w.Word.Text), plan.Language);
                    var tb = CaptionText.Join(ws.Skip(o.k).Select(w => w.Word.Text), plan.Language);
                    bool pause = ws[o.k].Start - ws[o.k - 1].End >= 0.25;
                    double score = (pause ? 0 : o.cost) + Math.Abs(JapaneseText.DisplayWidth(ta) - JapaneseText.DisplayWidth(tb)) * 0.5;
                    return (o.k, ta, tb, score);
                })
                .Where(o => o.ta.Length > 0 && o.tb.Length > 0 && JapaneseText.DisplayWidth(o.ta) <= maxWidth && JapaneseText.DisplayWidth(o.tb) <= maxWidth)
                .OrderBy(o => o.score).Take(4);
            foreach (var (k, ta, tb, _) in options)
            {
                double boundary = SafeBoundary(ws[k].Start, x.Start, x.End);
                var a = x with { Text = ta, End = boundary, SourceWordIds = ws.Take(k).Select(w => w.Word.Id).ToList() };
                var b = x with { Id = newId, Text = tb, Start = boundary, SourceWordIds = ws.Skip(k).Select(w => w.Word.Id).ToList() };
                var telops = plan.Telops.SelectMany(o => o.Id == x.Id ? new[] { a, b } : [o]).ToList();
                if (Settle(plan with { Telops = telops }, a.Id, b.Id) is not { } p2) continue;
                yield return new(check, item, "rule", p2, x.Text, $"{ta}｜{tb}", false);
            }
        }

        var merges = new[] { prev != null ? Merge(prev, t) : null, next != null ? Merge(t, next) : null };
        var moves = (prev != null ? Moves(prev, t) : []).Concat(next != null ? Moves(t, next) : []);
        var last = prev != null && next != null ? Merge(prev, t, next) : null;
        // a flickering caption is best joined; an over-long one is best re-split; a badly-started one takes its head from / gives it to a neighbour
        IEnumerable<Proposal?> ordered = check switch
        {
            "S-01" => merges.Concat(moves).Append(last),
            "S-02" => moves.Concat(Splits(t)).Concat(merges).Append(last),
            _ => moves.Concat(merges).Append(last).Concat(Splits(t)),
        };
        foreach (var pr in ordered) if (pr != null) yield return pr;
    }

    static string Clean(string s) => new(JapaneseText.NormalizeTelop(s).Where(c => !char.IsWhiteSpace(c) && !JapaneseText.IsPunct(c.ToString())).ToArray());

    internal static string Spoken(EditPlan plan, QaContext ctx, double from, double to)
    {
        var mapped = TelopBuilder.MapWords(plan.Timeline, ctx.Transcript);
        return VideoLanguages.JoinWords(mapped.Where(m => m.End > from && m.Start < to).Select(m => m.Word.Text), ctx.Transcript.Language);
    }

    static (string Kind, string Text, string Constraint, string Context)? Describe(EditPlan plan, QaContext ctx, Prep prep, string target, IReadOnlyCollection<string> checks, IReadOnlyList<string> unit)
    {
        var p = ctx.Preset;
        if (plan.Telops.FirstOrDefault(t => t.Id == target) is { } t)
        {
            var near = Spoken(plan, ctx, t.Start - 1.5, t.End + 1.5);
            var evidence = VideoLanguages.JoinWords(TelopGrounding.Evidence(t, plan.Timeline, ctx.Transcript).Select(w => w.Text), ctx.Transcript.Language);
            var context = evidence.Length > 0 ? $"根拠発話: {evidence}／前後の発話: {near}" : $"前後の発話: {near}";
            switch (t.Type)
            {
                case TelopType.Caption:
                    int lineChars = AssWriter.CaptionLineChars(p, plan.Canvas.Width);
                    var caps = plan.Telops.Where(x => x.Enabled && x.Type == TelopType.Caption).OrderBy(x => x.Start).ToList();
                    var members = caps.Where(x => unit.Contains(x.Id)).ToList();
                    if (members.Count == 0) members = [t];
                    // the caption is re-timed into the free time around it after the rewrite, so the budget is that window, not the current display
                    double room = Window(plan, ctx, members[0].Id, prep) is { } w0 && Window(plan, ctx, members[^1].Id, prep) is { } w1 ? w1.MaxEnd - w0.MinStart : t.End - t.Start;
                    int fit = (int)Math.Floor(p.Telop.Caption.MaxCps * Math.Max(0.5, room) - 0.2);
                    int cap = Math.Min(PlanEditor.MaxTelopLength, Math.Max(2, checks.Contains("S-01") ? Math.Min(fit, CaptionBudget(plan, ctx)) : Math.Max(fit, lineChars)));
                    int k0 = caps.IndexOf(members[0]), k1 = caps.IndexOf(members[^1]);
                    var around = $"前の字幕: {(k0 > 0 ? caps[k0 - 1].Text : "（なし）")}／次の字幕: {(k1 >= 0 && k1 + 1 < caps.Count ? caps[k1 + 1].Text : "（なし）")}";
                    if (members.Count > 1)
                        context = $"根拠発話: {Spoken(plan, ctx, members[0].Start - 0.05, members[^1].End + 0.05)}／前後の発話: {Spoken(plan, ctx, members[0].Start - 1.5, members[^1].End + 1.5)}";
                    var summarize = checks.Contains("S-01")
                        ? "字幕の読み速度の基準を守るため要約してよい（意味・話し手の意図は保つ）。"
                        : "音声認識の誤認識の訂正、言いよどみ・繰り返し・フィラーの整理による短縮ができる。";
                    var merge = members.Count > 1 ? $"続けて話された {members.Count(x => x.Speaker == members[0].Speaker)} 個の字幕（｜区切り）を、全体の時間に表示する 1 つの字幕にまとめる。（相手の相づち: …）は字幕にしない。" : "";
                    return ("caption", string.Join("｜", members.Select(x => x.Speaker == members[0].Speaker ? x.Text : $"（相手の相づち: {x.Text}）")), $"字幕（話し言葉）。{merge}{summarize}数字・固有名詞・否定は変えず、発話にない語を足さない。表示できるのは最長 {room:F1} 秒・毎秒 {p.Telop.Caption.MaxCps} 字以内、1 行 {lineChars} 字以内、{cap} 文字以内", $"{context}／{around}");
                case TelopType.Tsukkomi:
                    return ("tsukkomi", t.Text, "視聴者のツッコミ。14 文字以内。発話をそのまま引用しない。発話にない数字・名前を使わない", context);
                case TelopType.Emphasis or TelopType.Hook or TelopType.Headline or TelopType.Counter:
                    int max = t.Type == TelopType.Emphasis ? Math.Min(PlanEditor.MaxTelopLength, p.Telop.Caption.MaxCharsPerLine) : PlanEditor.MaxTelopLength;
                    return (t.Type.ToString().ToLowerInvariant(), t.Text, $"{TypeName(t.Type)}テロップ。根拠発話の一節をそのまま使う（数字・単位・固有名詞・否定は発話どおり）。{max} 文字以内", context);
            }
            return null;
        }
        if (plan.Inserts.FirstOrDefault(i => i.Id == target) is { Kind: "card" } card)
            return ("card", card.Text, "場面転換カード。14 文字以内の短い一言。発話をそのまま引用しない。発話にない数字・名前を使わない", "前後の発話: " + Spoken(plan, ctx, card.At - 6, card.At + 6));
        return null;
    }

    static string TypeName(TelopType t) => t switch { TelopType.Emphasis => "強調", TelopType.Hook => "冒頭フック", TelopType.Headline => "見出し", TelopType.Counter => "カウンター", _ => "" };

    static async Task<Dictionary<string, Answer>> AskAsync(IHighlightSelector llm, EditPlan plan, QaContext ctx, Prep prep, List<(string Target, List<string> Checks, List<string> Details, string? Feedback, List<string> Unit)> items, CancellationToken ct)
    {
        var lines = new List<string>();
        foreach (var (target, checks, details, feedback, unit) in items)
            if (Describe(plan, ctx, prep, target, checks, unit) is { } d)
                lines.Add($"id: {target}\n種類: {d.Kind}\n指摘: {string.Join(" / ", checks.Zip(details, (c, x) => $"{c} {x}"))}\n制約: {d.Constraint}\n現在: {d.Text}\n{d.Context}" + (feedback != null ? $"\n{feedback}" : ""));
        if (lines.Count == 0) return [];
        var json = await llm.CompleteJsonAsync(System + VideoLanguages.Prompt(plan.Language), string.Join("\n\n", lines), "qa_repair", Schema, ct);
        using var doc = JsonDocument.Parse(json);
        var res = new Dictionary<string, Answer>();
        foreach (var it in doc.RootElement.GetProperty("items").EnumerateArray())
        {
            res[it.GetProperty("id").GetString() ?? ""] = new((it.GetProperty("text").GetString() ?? "").Replace("\r", "").Replace("\n", " ").Trim());
        }
        return res;
    }

    /// <summary>
    /// When the answer only deletes from the recognised words, each kept stretch must start and end on a word boundary: «はい»→«は» or
    /// «金属探知»→«金属» drops part of a word, which no subtitler would. Returns the cut word, or null (also for a reworded answer).
    /// </summary>
    static string? CutsWord(string answer, IEnumerable<string> texts, List<Word> words)
    {
        var src = Clean(string.Concat(texts));
        var parts = words.Select(w => Clean(w.Text)).ToList();
        if (src.Length == 0 || string.Concat(parts) != src) return null;
        // coarse recogniser pieces (a whole phrase as one "word") say nothing about where words end
        if (parts.Any(p => p.Length > 8)) return null;
        var bounds = new HashSet<int> { 0 };
        int pos = 0;
        foreach (var p in parts) bounds.Add(pos += p.Length);
        var a = Clean(answer);
        int i = 0, j = 0;
        var pieces = new List<(int From, int To)>();
        while (j < a.Length)
        {
            // the longest match of the rest of the answer, earliest first
            int bestAt = -1, bestLen = 0;
            for (int s = i; s < src.Length; s++)
            {
                int len = 0;
                while (s + len < src.Length && j + len < a.Length && src[s + len] == a[j + len]) len++;
                if (len > bestLen) (bestAt, bestLen) = (s, len);
            }
            if (bestLen == 0) return null;
            pieces.Add((bestAt, bestAt + bestLen));
            i = bestAt + bestLen; j += bestLen;
        }
        foreach (var (from, to) in pieces)
            foreach (var edge in new[] { from, to })
                if (!bounds.Contains(edge))
                {
                    int k = 0, at = 0;
                    while (k < parts.Count && at + parts[k].Length <= edge) at += parts[k++].Length;
                    return k < parts.Count ? parts[k] : null;
                }
        return null;
    }

    /// <summary>Type-specific validation of an LLM answer before the QA re-check.</summary>
    static (Proposal? Proposal, string? Why) TextProposal(EditPlan plan, QaContext ctx, Prep prep, string check, QaItem item, Answer answer, IReadOnlyList<string>? unit = null)
    {
        var text = answer.Text;
        if (plan.Telops.FirstOrDefault(t => t.Id == item.Target) is { } t)
        {
            var variety = ctx.Preset.Telop.IsVariety;
            var s = variety && t is { Type: TelopType.Headline, SummarySource: not null }
                ? text.Trim() : CaptionText.Normalize(text, plan.Language);
            if (t.Type == TelopType.Caption)
            {
                // a unit (S-01) condenses this caption and its neighbours into one caption over their whole time
                var members = unit is { Count: > 1 }
                    ? plan.Telops.Where(x => x.Enabled && x.Type == TelopType.Caption && unit.Contains(x.Id)).OrderBy(x => x.Start).ToList() : [t];
                if (members.Count != Math.Max(1, unit?.Count ?? 1)) return (null, "ほかの修正で字幕が変わったため、まとめられませんでした");
                var mains = members.Where(x => x.Speaker == members[0].Speaker).ToList();
                var was = string.Join("｜", members.Select(x => x.Speaker == members[0].Speaker ? x.Text : $"（{x.Text}）"));
                if (s.Length == 0 || s == was || s == string.Join("｜", mains.Select(x => x.Text)) || (members.Count == 1 && s == t.Text)) return (null, "LLM が直せないと判断しました");
                if (s.Length > PlanEditor.MaxTelopLength) return (null, $"修正案が {PlanEditor.MaxTelopLength} 文字を超えました");
                var ids = mains.SelectMany(x => x.SourceWordIds).ToHashSet();
                var ownWords = ctx.Transcript.Words.Where(w => ids.Contains(w.Id)).ToList();
                var own = VideoLanguages.JoinWords(ownWords.Select(w => w.Text), plan.Language);
                var near = Spoken(plan, ctx, members[0].Start - 1.5, members[^1].End + 1.5);
                // a corrected wording may use a registered name; anything else new (a number, a name) is not what was said
                if (JapaneseText.UngroundedClaims(s, near + own, ctx.Dictionary.Concat(plan.ProperNouns ?? [])) is { Count: > 0 } bad)
                    return (null, $"修正案に発話にない数字・固有名詞（{string.Join("・", bad.Take(3))}）があります");
                if (TelopGrounding.HasNegation(own) && !TelopGrounding.HasNegation(s)) return (null, "修正案で否定が抜けています");
                if (CutsWord(s, mains.Select(x => x.Text), ownWords) is { } cut) return (null, $"修正案が語の途中で切れています（{cut}）");
                // the shorter wording is then shown as long as the free time around it allows, so the reading speed can come down;
                // a backchannel inside the unit is switched off (kept in the plan, so it can be turned back on)
                var p2 = members.Count == 1
                    ? SetTelop(plan, t.Id, x => x with { Text = s, Approved = false })
                    : plan with
                    {
                        Telops = plan.Telops.Where(x => x.Id == members[0].Id || !mains.Any(m => m.Id == x.Id))
                            .Select(x => x.Id == members[0].Id ? x with { End = members[^1].End, Text = s, SourceWordIds = [.. mains.SelectMany(m => m.SourceWordIds)], Approved = false }
                                : members.Any(m => m.Id == x.Id) ? x with { Enabled = false } : x).ToList()
                    };
                if (Stretch(p2, ctx, members[0].Id, prep) is { } st) p2 = st.Plan;
                // the change is recorded on the caption that now holds the text (the one to approve)
                return (new(check, item with { Target = members[0].Id }, "ai", p2, was, s, true), null);
            }
            if (s.Length == 0 || s == t.Text) return (null, "LLM が直せないと判断しました");
            if (s.Length > PlanEditor.MaxTelopLength) return (null, $"修正案が {PlanEditor.MaxTelopLength} 文字を超えました");
            switch (t.Type)
            {
                case TelopType.Tsukkomi:
                    if (TsukkomiService.ValidateText(s, Spoken(plan, ctx, t.Start - 1.5, t.End + 1.5)) is { } bad) return (null, $"ツッコミの基準を満たしません（{bad}）");
                    return (new(check, item, "ai", SetTelop(plan, t.Id, x => x with { Text = s, Approved = false }), t.Text, s, true), null);
                default:
                    var kept = t with { Text = s, Approved = false };
                    var cand = TelopGrounding.Problems(kept, plan.Timeline, ctx.Transcript, ctx.Dictionary, plan.Series, variety).Count == 0 && !TelopGrounding.NegationDropped(kept, plan.Timeline, ctx.Transcript, variety)
                        ? kept : TelopGrounding.Bind(kept with { SourceWordIds = [] }, plan.Timeline, ctx.Transcript, ctx.Dictionary, plan.Series);
                    if (TelopGrounding.Problems(cand, plan.Timeline, ctx.Transcript, ctx.Dictionary, plan.Series, variety).Count > 0) return (null, "修正案を根拠発話で確認できませんでした");
                    if (TelopGrounding.NegationDropped(cand, plan.Timeline, ctx.Transcript, variety)) return (null, "修正案で否定が抜けています");
                    return (new(check, item, "ai", SetTelop(plan, t.Id, _ => cand), t.Text, s, true), null);
            }
        }
        if (plan.Inserts.FirstOrDefault(i => i.Id == item.Target) is { Kind: "card" } card)
        {
            var s = text.Trim();
            if (s.Length == 0 || s == card.Text) return (null, "LLM が直せないと判断しました");
            if (TsukkomiService.ValidateText(s, Spoken(plan, ctx, card.At - 6, card.At + 6)) is { } bad) return (null, $"カードの基準を満たしません（{bad}）");
            return (new(check, item, "ai", SetInsert(plan, card.Id, x => x with { Text = s, TextSource = "ai", Approved = false }), card.Text, s, true), null);
        }
        return (null, "対象が見つかりません");
    }
}
