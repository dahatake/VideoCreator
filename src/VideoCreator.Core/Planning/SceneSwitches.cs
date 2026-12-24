using VideoCreator.Models;

namespace VideoCreator.Planning;

/// <summary>What a switch placed in review needs from outside the plan: the transcript (to snap to sentences) and the preset's card look.</summary>
public sealed record SwitchContext(Transcript? Transcript, bool Pause = false, double BgmDb = -16);

/// <summary>A sentence that opens with a topic-change phrase (「さて、次に」…), and where its switch would go on the body timeline.</summary>
public sealed record SwitchCandidate(double At, double T, string Cue, string Sentence);

/// <summary>
/// FR-REV-20 「切り替え」: scene switches (scene-change cards) placed, moved or removed in review. The automatic ones come from source jumps
/// (<see cref="InsertPlanner.SceneChanges"/>), so continuous talk never gets one where the speaker says 「さて、次に」; these edits fill that gap.
/// A switch splits the clip at the chosen body time (no frames removed) and plays a card there. It is kept in master time (<see cref="EditPlan.Switches"/>),
/// so it is put back after the plan is rebuilt.
/// </summary>
public static class SceneSwitches
{
    /// <summary>Seconds kept clear at each end of the body, and between a switch and another card.</summary>
    public const double EdgeSec = 1.0, MinGapSec = 1.5;
    /// <summary>A time within this many seconds of a sentence start goes to that sentence; a switch comes at most <see cref="LeadSec"/> before the sentence.</summary>
    public const double SentenceSnapSec = 1.0, LeadSec = 0.3;
    public const int MaxReasonLength = 200, MaxCandidates = 50;

    public static bool IsSceneCard(Insert i) => i.Kind == "card" && !i.Id.StartsWith("tsukkomi", StringComparison.Ordinal);

    // longest first, so the reported cue is the whole phrase
    static readonly Dictionary<string, string[]> Cues = new()
    {
        ["ja-JP"] = ["それでは次", "じゃあ次", "では次", "話は変わ", "話を変え", "話を戻", "続きまして", "続いて", "次に", "次は", "ところで", "本題", "最後に", "さて", "それでは"],
        ["en-US"] = ["let's move on", "let's turn", "let's talk about", "moving on", "next up", "turning to", "by the way", "speaking of", "now let's", "anyway", "finally", "lastly", "next"],
        ["zh-CN"] = ["回到正题", "换个话题", "话说回来", "顺便说", "接下来", "下面", "那么", "另外", "说到", "最后"],
        ["ko-KR"] = ["마지막으로", "다음으로", "다음은", "이어서", "그러면", "그런데", "본론", "한편", "그럼", "이제", "자,", "자 "],
    };
    static readonly Dictionary<string, string[]> Fillers = new()
    {
        ["ja-JP"] = ["えーと", "えっと", "あのー", "えー", "あの", "まあ", "はい", "うん", "ええ"],
        ["en-US"] = ["all right", "alright", "okay", "ok", "so", "um", "uh", "well", "and", "right"],
        ["zh-CN"] = ["好的", "那个", "嗯", "呃", "好"],
        ["ko-KR"] = ["음", "어", "네"],
    };
    const string Separators = "、。，,.!?！？「」『』…・- \t\u3000";

    /// <summary>The topic-change phrase a sentence opens with (after fillers such as 「えー」), or null.</summary>
    public static string? Cue(string sentence, string language)
    {
        if (!Cues.TryGetValue(language, out var cues)) return null;
        bool latin = language == "en-US";
        var s = sentence.TrimStart(Separators.ToCharArray());
        if (latin) s = s.ToLowerInvariant();
        bool Word(string w) => s.StartsWith(w, StringComparison.Ordinal) && (!latin || s.Length == w.Length || !char.IsLetter(s[w.Length]));
        while (true)
        {
            if (cues.FirstOrDefault(Word) is { } cue) return cue.TrimEnd(',', ' ');
            if (Fillers[language].FirstOrDefault(f => s.Length > f.Length && Word(f)) is not { } filler) return null;
            s = s[filler.Length..].TrimStart(Separators.ToCharArray());
        }
    }

    /// <summary>Body time of a switch before sentence <paramref name="s"/>: a short beat before it (never into the previous sentence); -1 when it is not in the body.</summary>
    public static double SwitchPoint(IReadOnlyList<Clip> timeline, Transcript tr, Sentence s)
    {
        double b0 = TelopExtras.OutputTime(timeline, s.T0);
        if (b0 < 0) return -1;
        var prevEnd = tr.Sentences.Where(x => x.Index != s.Index && x.T1 <= s.T0 + 1e-6).Select(x => (double?)x.T1).Max();
        double lead = Math.Clamp(prevEnd is double p ? (s.T0 - p) / 2 : LeadSec, 0, LeadSec);
        double b = TelopExtras.OutputTime(timeline, s.T0 - lead);
        if (b < 0 || b > b0 + 1e-6 || b0 - b > lead + 0.01) b = b0;
        return Math.Round(b, 3);
    }

    /// <summary>A time picked by hand, moved to the start of a sentence nearby (else to the start of the word it falls in), so a switch never cuts into a word.</summary>
    public static double Snap(EditPlan plan, Transcript? tr, double at)
    {
        if (tr == null) return Math.Round(at, 3);
        var best = tr.Sentences.Select(s => SwitchPoint(plan.Timeline, tr, s)).Where(b => b >= 0 && Math.Abs(b - at) <= SentenceSnapSec)
            .OrderBy(b => Math.Abs(b - at)).Select(b => (double?)b).FirstOrDefault();
        if (best is double sentence) return sentence;
        double m = TelopExtras.MasterTime(plan.Timeline, at);
        if (m >= 0 && tr.Words.FirstOrDefault(w => w.T0 < m - 0.01 && m < w.T1) is { } word && TelopExtras.OutputTime(plan.Timeline, word.T0) is var wb && wb >= 0 && wb <= at)
            return Math.Round(wb, 3);
        return Math.Round(at, 3);
    }

    /// <summary>Sentences that open with a topic-change phrase and have no card near them yet (each one a switch the user may add).</summary>
    public static List<SwitchCandidate> Candidates(EditPlan plan, Transcript tr)
    {
        double total = plan.Duration;
        var cards = plan.Inserts.Where(i => i.Enabled && i.Kind is "card" or "recap").Select(i => i.At).ToList();
        var res = new List<SwitchCandidate>();
        foreach (var s in tr.Sentences.OrderBy(s => s.T0))
        {
            if (Cue(s.Text, tr.Language) is not { } cue) continue;
            double at = SwitchPoint(plan.Timeline, tr, s);
            if (at < EdgeSec || at > total - EdgeSec || cards.Any(c => Math.Abs(c - at) < MinGapSec) || res.Any(r => Math.Abs(r.At - at) < 0.01)) continue;
            res.Add(new(at, Math.Round(s.T0, 3), cue, s.Text));
            if (res.Count >= MaxCandidates) break;
        }
        return res;
    }

    static string NextId(EditPlan plan)
    {
        for (int n = 1; ; n++)
            if (plan.Inserts.All(i => i.Id != $"sw{n}") && (plan.Switches ?? []).All(s => s.Id != $"sw{n}")) return $"sw{n}";
    }

    static void Check(EditPlan plan, double at)
    {
        double total = plan.Duration;
        if (double.IsNaN(at) || at < EdgeSec || at > total - EdgeSec)
            throw new ArgumentException(FormattableString.Invariant($"切り替えは本編の最初と最後の {EdgeSec:0.#} 秒を除いた位置（{EdgeSec:0.#}〜{total - EdgeSec:0.#} 秒）に置いてください"));
        if (plan.Inserts.FirstOrDefault(i => i.Enabled && i.Kind is "card" or "recap" && Math.Abs(i.At - at) < MinGapSec) is { } near)
            throw new ArgumentException(FormattableString.Invariant($"{near.At:0.#} 秒にカードがあります。{MinGapSec:0.#} 秒以上離してください"));
    }

    /// <summary>Split the timeline at <paramref name="at"/> and play <paramref name="card"/> there; returns the plan and the master time where the content after it starts.</summary>
    static (EditPlan Plan, double T) Place(EditPlan plan, double at, Insert card)
    {
        var clips = plan.Timeline.ToList();
        InsertPlanner.SplitAt(clips, at);
        double off = 0, sourceT = -1, t = -1;
        for (int k = 0; k < clips.Count; k++)
        {
            off += clips[k].Length;
            if (Math.Abs(off - at) < 0.002 && k + 1 < clips.Count)
            {
                sourceT = clips[k].MasterOut; t = clips[k + 1].MasterIn;
                clips[k + 1] = clips[k + 1] with { TransitionSec = 0 };
                break;
            }
        }
        if (t < 0) throw new ArgumentException("切り替えを置けない位置です");
        var placed = card with { At = Math.Round(at, 3), SourceT = Math.Round(sourceT, 3) };
        return (plan with { Timeline = clips, Inserts = [.. plan.Inserts, placed] }, Math.Round(t, 3));
    }

    static Insert NewCard(EditPlan plan, string id, SwitchContext? ctx)
    {
        // same look as the plan's other scene cards (image, pause look, music); otherwise the preset's
        var like = plan.Inserts.FirstOrDefault(IsSceneCard);
        bool pause = like != null ? like.IsPause : ctx?.Pause ?? false;
        var phrase = InsertPlanner.FixedPhrase(plan.Language, plan.Inserts.Count(IsSceneCard));
        return new Insert
        {
            Id = id, Kind = "card", Duration = like?.Duration ?? InsertPlanner.CardDuration(null, plan.Canvas),
            Path = like?.Path, Width = like?.Width ?? 0, Height = like?.Height ?? 0, RightsConfirmed = like?.RightsConfirmed ?? false, ImageAssetId = like?.ImageAssetId,
            Text = pause ? TsukkomiService.Deadpan(phrase, plan.Language) : phrase, TextSource = "fixed", Approved = true,
            Look = pause ? "pause" : null, Sfx = like != null ? like.Sfx : pause ? null : InsertPlanner.CardSfx,
            Bgm = like != null ? like.Bgm : pause ? null : "upbeat", GainDb = like?.GainDb ?? ctx?.BgmDb ?? -16,
        };
    }

    static string? Reason(string? reason)
    {
        var r = reason?.ReplaceLineEndings(" ").Trim();
        return string.IsNullOrEmpty(r) ? null : r.Length > MaxReasonLength ? r[..MaxReasonLength] : r;
    }

    static EditPlan Record(EditPlan plan, string op, string target, string? from, string? to) =>
        plan with { Provenance = plan.Provenance with { Edits = [.. plan.Provenance.Edits, new EditRecord(DateTimeOffset.Now, op, target, from, to)] } };

    static string Sec(double t) => t.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>add_switch: a new switch at body time <paramref name="at"/> (snapped to a sentence start when the transcript is known).</summary>
    public static EditPlan Add(EditPlan plan, double at, string? source, string? reason, SwitchContext? ctx)
    {
        at = Snap(plan, ctx?.Transcript, at);
        Check(plan, at);
        var id = NextId(plan);
        var (placed, t) = Place(plan, at, NewCard(plan, id, ctx));
        var src = source is "ai" or "cue" ? source : "user";
        return Record(placed with { Switches = [.. plan.Switches ?? [], new PlanSwitch(id, t, src, Reason(reason))] }, "add_switch", id, null, Sec(at));
    }

    /// <summary>move_switch: a review switch moves with its card text; an automatic card is turned off and a review switch with its text takes its place.</summary>
    public static EditPlan Move(EditPlan plan, string id, double at, SwitchContext? ctx)
    {
        var card = plan.Inserts.FirstOrDefault(i => i.Id == id && IsSceneCard(i)) ?? throw new KeyNotFoundException($"切り替え {id} がありません");
        var own = plan.Switches?.FirstOrDefault(s => s.Id == id);
        var rest = own != null
            ? plan with { Inserts = plan.Inserts.Where(i => i.Id != id).ToList(), Switches = plan.Switches!.Where(s => s.Id != id).ToList() }
            : plan with { Inserts = plan.Inserts.Select(i => i.Id == id ? i with { Enabled = false } : i).ToList() };
        at = Snap(rest, ctx?.Transcript, at);
        Check(rest, at);
        var newId = own?.Id ?? NextId(rest);
        var (placed, t) = Place(rest, at, card with { Id = newId, Enabled = true });
        var sw = own != null ? own with { T = t } : new PlanSwitch(newId, t, "user", null);
        return Record(placed with { Switches = [.. rest.Switches ?? [], sw] }, "move_switch", id, Sec(card.At), Sec(at));
    }

    /// <summary>remove_switch: a review switch is deleted (the split it made stays; nothing is removed from the picture); an automatic card is turned off.</summary>
    public static EditPlan Remove(EditPlan plan, string id)
    {
        var card = plan.Inserts.FirstOrDefault(i => i.Id == id && IsSceneCard(i)) ?? throw new KeyNotFoundException($"切り替え {id} がありません");
        var updated = plan.Switches?.Any(s => s.Id == id) == true
            ? plan with { Inserts = plan.Inserts.Where(i => i.Id != id).ToList(), Switches = plan.Switches.Where(s => s.Id != id).ToList() is { Count: > 0 } left ? left : null }
            : plan with { Inserts = plan.Inserts.Select(i => i.Id == id ? i with { Enabled = false } : i).ToList() };
        return Record(updated, "remove_switch", id, Sec(card.At), null);
    }

    /// <summary>
    /// After a rebuild: put the review switches of <paramref name="previous"/> back where their master time now plays, with their card as it was (text, approval, on/off).
    /// A switch whose speech was deleted, or that now lands on another card, is dropped.
    /// </summary>
    public static EditPlan Restore(EditPlan rebuilt, EditPlan previous)
    {
        if (previous.Switches is not { Count: > 0 } switches) return rebuilt with { Switches = null };
        var plan = rebuilt with { Switches = null };
        var kept = new List<PlanSwitch>();
        foreach (var sw in switches.OrderBy(s => s.T))
        {
            if (previous.Inserts.FirstOrDefault(i => i.Id == sw.Id) is not { } card) continue;
            double at = TelopExtras.OutputTime(plan.Timeline, sw.T);
            if (at < 0.001 || at > plan.Duration - 0.001) continue;
            if (plan.Inserts.Any(i => i.Id == sw.Id || i.Enabled && i.Kind is "card" or "recap" && Math.Abs(i.At - at) < 0.5)) continue;
            (plan, var t) = Place(plan, at, card);
            kept.Add(sw with { T = t });
        }
        return plan with { Switches = kept.Count > 0 ? kept : null };
    }
}
