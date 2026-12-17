using System.Globalization;
using VideoCreator.Models;

namespace VideoCreator.Planning;

/// <summary>Edits of the AI analysis results other than telop text: telop times, scene changes, chapter titles, names, sound effects and the demo template.</summary>
public static partial class PlanEditor
{
    public const int MaxChapterTitleLength = 40, MaxProgramNameLength = 30, MaxDemoTextLength = 30, MaxProperNouns = 100, MaxProperNounLength = 30;
    public const double MaxTransitionSec = 1.0, MinTelopSec = 0.3, MinSfxGainDb = -30, MaxSfxGainDb = 6;

    static string Num(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);

    static EditPlan Recorded(EditPlan plan, string op, string target, string? from, string? to) => plan with
    {
        Provenance = plan.Provenance with { Edits = [.. plan.Provenance.Edits, new EditRecord(DateTimeOffset.Now, op, target, from, to)] },
    };

    static string ShortText(string? text, int max, string what)
    {
        var t = (text ?? "").Trim().ReplaceLineEndings(" ");
        if (t.Length == 0) throw new ArgumentException($"{what}が空です");
        if (t.Length > max) throw new ArgumentException($"{what}は{max}文字以内にしてください");
        return t;
    }

    static EditPlan SetTelopTime(EditPlan plan, string id, double start, double end)
    {
        start = Math.Round(start, 2); end = Math.Round(end, 2);
        if (!double.IsFinite(start) || !double.IsFinite(end) || start < 0 || end > plan.Duration + 0.01 || end - start < MinTelopSec)
            throw new ArgumentException($"表示時間は本編（0〜{plan.Duration:0.0} 秒）の中で {MinTelopSec} 秒以上にしてください");
        var old = plan.Telops.FirstOrDefault(t => t.Id == id) ?? throw new KeyNotFoundException($"telop {id} not found");
        return Update(plan, id, t => t with { Start = start, End = end }, "set_telop_time", $"{Num(old.Start)}-{Num(old.End)}", $"{Num(start)}-{Num(end)}");
    }

    /// <summary>The cross-fade into a clip: 0 = a cut. It must fit inside both clips it joins, and the first clip has no join.</summary>
    static EditPlan SetClipTransition(EditPlan plan, string clipId, double sec)
    {
        var i = plan.Timeline.FindIndex(c => c.ClipId == clipId);
        if (i < 0) throw new KeyNotFoundException($"clip {clipId} not found");
        if (!double.IsFinite(sec) || sec < 0 || sec > MaxTransitionSec) throw new ArgumentException($"場面転換は 0〜{MaxTransitionSec:0.#} 秒で指定してください（0 は切り替えのみ）");
        sec = Math.Round(sec, 1);
        if (i == 0 && sec > 0) throw new ArgumentException("最初の場面には前の場面とのつなぎ目がありません");
        if (sec > 0 && sec > Math.Min(plan.Timeline[i - 1].Length, plan.Timeline[i].Length) / 2)
            throw new ArgumentException("場面が短いため、そのクロスフェードの長さは入れられません");
        var old = plan.Timeline[i];
        return Recorded(plan with { Timeline = plan.Timeline.Select(c => c.ClipId == clipId ? c with { TransitionSec = sec } : c).ToList() },
            "set_clip_transition", clipId, Num(old.TransitionSec), Num(sec));
    }

    /// <summary>target: agenda:N (今日のテーマ), scene:N (シーンの説明) or series:N (前編・後編の章), N counted from 0.</summary>
    static EditPlan SetChapterTitle(EditPlan plan, string target, string? text)
    {
        var parts = target.Split(':');
        if (parts.Length != 2 || !int.TryParse(parts[1], out var n) || n < 0) throw new ArgumentException($"unknown chapter {target}");
        bool summary = parts[0] is "agenda" or "scene";
        var title = ShortText(text, summary ? SceneDescriptionPlanner.HardMaxDescriptionWidth * 2 : MaxChapterTitleLength, "見出し");
        if (summary && JapaneseText.DisplayWidth(title) > SceneDescriptionPlanner.HardMaxDescriptionWidth)
            throw new ArgumentException($"概要文は全角換算{SceneDescriptionPlanner.HardMaxDescriptionWidth}字以内にしてください");
        List<SeriesChapter>? Pick(string kind) => kind switch { "agenda" => plan.TodayAgenda, "scene" => plan.SceneDescriptions, "series" => plan.Series?.Chapters, _ => null };
        var list = Pick(parts[0]);
        if (list == null || n >= list.Count) throw new KeyNotFoundException($"chapter {target} not found");
        var edited = list.Select((c, k) => k == n ? c with { Title = title } : c).ToList();
        var next = parts[0] switch
        {
            "agenda" => plan with { TodayAgenda = edited },
            "scene" => plan with { SceneDescriptions = edited },
            _ => plan with { Series = plan.Series! with { Chapters = edited } },
        };
        return Recorded(next, "set_chapter_title", target, list[n].Title, title);
    }

    static EditPlan SetProgramName(EditPlan plan, string? text)
    {
        if (plan.ProgramName == null) throw new ArgumentException("この編集計画には番組名の表示がありません");
        var name = ShortText(text, MaxProgramNameLength, "番組名");
        return Recorded(plan with { ProgramName = name }, "set_program_name", "program", plan.ProgramName, name);
    }

    /// <summary>One proper noun per line (also accepts 、 or ,): captions, line wraps and reveals never cut inside one.</summary>
    static EditPlan SetProperNouns(EditPlan plan, string? text)
    {
        var items = (text ?? "").Split(['\n', '\r', '、', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal).ToList();
        if (items.Count > MaxProperNouns) throw new ArgumentException($"固有名詞は {MaxProperNouns} 件までです");
        if (items.Any(s => s.Length > MaxProperNounLength)) throw new ArgumentException($"固有名詞は 1 件 {MaxProperNounLength} 文字以内にしてください");
        return Recorded(plan with { ProperNouns = items.Count == 0 ? null : items }, "set_proper_nouns", "proper_nouns",
            string.Join("、", plan.ProperNouns ?? []), string.Join("、", items));
    }

    static int SfxIndex(EditPlan plan, string target) =>
        int.TryParse(target, out var n) && n >= 0 && n < plan.Audio.Sfx.Count ? n : throw new KeyNotFoundException($"効果音 {target} がありません");

    static EditPlan SetSfxEvent(EditPlan plan, string target, double gainDb)
    {
        var n = SfxIndex(plan, target);
        if (!double.IsFinite(gainDb)) throw new ArgumentException("効果音の音量が正しくありません");
        gainDb = Math.Round(Math.Clamp(gainDb, MinSfxGainDb, MaxSfxGainDb), 1);
        var old = plan.Audio.Sfx[n];
        return Recorded(plan with { Audio = plan.Audio with { Sfx = plan.Audio.Sfx.Select((e, k) => k == n ? e with { GainDb = gainDb } : e).ToList() } },
            "set_sfx_event", target, Num(old.GainDb), Num(gainDb));
    }

    static EditPlan DeleteSfxEvent(EditPlan plan, string target)
    {
        var n = SfxIndex(plan, target);
        var old = plan.Audio.Sfx[n];
        return Recorded(plan with { Audio = plan.Audio with { Sfx = plan.Audio.Sfx.Where((_, k) => k != n).ToList() } },
            "delete_sfx_event", target, $"{old.Kind}@{Num(old.T)}", null);
    }

    /// <summary>
    /// A caption as a shouted retort (§27) or back: the hit at its start comes and goes with it (a sound already within 0.25 s is kept, as SfxPlanner does).
    /// </summary>
    static EditPlan SetShout(EditPlan plan, string target, bool on)
    {
        var t = plan.Telops.FirstOrDefault(x => x.Id == target) ?? throw new KeyNotFoundException($"telop {target} not found");
        if (t.Type != TelopType.Caption) throw new ArgumentException("ツッコミの強調にできるのは話者の字幕だけです");
        if ((t.Style == "Shout") == on) return plan;
        var sfx = plan.Audio.Sfx;
        double at = Math.Round(t.Start, 3);
        if (on && !sfx.Any(e => Math.Abs(e.T - at) < 0.25)) sfx = [.. sfx, new SfxEvent("hit", at, SfxPlanner.ShoutHitDb)];
        if (!on) sfx = sfx.Where(e => !(e.Kind == "hit" && Math.Abs(e.T - at) < 0.05)).ToList();
        return Update(plan with { Audio = plan.Audio with { Sfx = sfx.OrderBy(e => e.T).ToList() } }, target,
            x => x with { Style = on ? "Shout" : "Caption" }, "set_shout", t.Style, on ? "Shout" : "Caption");
    }

    static EditPlan SetDemoTitle(EditPlan plan, string? text)
    {
        var title = ShortText(text, MaxDemoTextLength, "デモのタイトル");
        return SetDemo(plan, "set_demo_title", "title", d => d with { Title = title }, plan.Demo?.Title, title);
    }

    static EditPlan SetDemo(EditPlan plan, string op, string target, Func<DemoInfo, DemoInfo> f, string? from, string to)
    {
        var demo = plan.Demo ?? throw new ArgumentException("この編集計画はデモ動画ではありません");
        return Recorded(plan with { Demo = f(demo) }, op, target, from, to);
    }

    static EditPlan SetDemoStep(EditPlan plan, string target, string? text)
    {
        var title = ShortText(text, MaxDemoTextLength, "ステップの題");
        var step = plan.Demo?.Steps.FirstOrDefault(s => s.Number.ToString() == target) ?? throw new KeyNotFoundException($"ステップ {target} がありません");
        return SetDemo(plan, "set_demo_step", target, d => d with { Steps = d.Steps.Select(s => s.Number == step.Number ? s with { Title = title } : s).ToList() }, step.Title, title);
    }
}
