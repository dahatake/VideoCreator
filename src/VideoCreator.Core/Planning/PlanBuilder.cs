using VideoCreator.Faces;
using VideoCreator.Models;
using VideoCreator.Presets;
using VideoCreator.Selection;

namespace VideoCreator.Planning;

public sealed record PlanRequest(
    Candidate Candidate, Transcript Transcript, SignalSet Signals, Preset Preset,
    IReadOnlyList<SourceAsset> Assets, SourceAsset Master, string ProjectId, Job Job,
    IReadOnlyDictionary<string, List<FaceSample>> Faces, BgmTrack? Bgm, IHighlightSelector? Llm,
    IReadOnlyList<Interval>? OverrideSegments = null, IReadOnlyList<Interval>? Bursts = null, SeriesPart? Part = null, BrandKit? Kit = null, ScreenContext? Screen = null,
    IReadOnlyList<BgmTrack>? BgmPool = null, IReadOnlyList<string>? ProperNouns = null, IReadOnlyList<SourceAsset>? IntroductionAssets = null,
    IReadOnlyDictionary<string, SpeakerFaceMap>? SpeakerFaces = null, IHighlightSelector? RecapLlm = null, IDecisionScorer? Decision = null,
    IReadOnlyList<PlanCut>? Cuts = null);

/// <summary>Candidate → EditPlan. Dispatches on preset.Planner, then reframes, adds telops, BGM and SFX (PRD FR-SOL, FR-SWT, FR-SPD, FR-BGM, FR-AUD).</summary>
public static class PlanBuilder
{
    /// <summary>Seconds of body that deleting ranges in review must leave.</summary>
    public const double MinBodyAfterCuts = 1.0;

    public static string DefaultBgmId(Preset p) => p.Audio.Bgm switch { "auto" => p.Planner == "beat" ? "hype" : "upbeat", var x => x };

    /// <summary>The strip's program name: one trimmed line, capped, with masked words hidden. Null when empty.</summary>
    public static string? ProgramNameFor(string? name, IReadOnlyList<string> maskWords)
    {
        var line = string.Join(' ', (name ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (line.Length == 0) return null;
        if (line.Length > JobOptions.MaxProgramName) line = line[..JobOptions.MaxProgramName];
        return Masking.MaskText(line, maskWords);
    }

    /// <summary>Which BGM this job uses (null = none): job option first, otherwise the preset's default. "scene" picks per scene from a pool (PipelineRunner), so no single id.</summary>
    public static string? ResolveBgmId(Preset p, JobOptions o)
    {
        if (o.Bgm is "none" or "scene") return null;
        if (o.Bgm != "auto" && !string.IsNullOrEmpty(o.Bgm)) return o.Bgm;
        var d = DefaultBgmId(p);
        return d == "none" ? (p.Planner == "beat" ? "hype" : null) : d;
    }

    public static async Task<(EditPlan Plan, List<string> Notes)> BuildAsync(PlanRequest r, CancellationToken ct)
    {
        var p = r.Preset; var tr = r.Transcript; var sig = r.Signals; var notes = new List<string>(); var master = r.Master;
        r = r with { Job = r.Job with { Options = p.Apply(r.Job.Options) } };
        var segs = r.OverrideSegments ?? r.Candidate.Segments;
        var trim = r.Job.Options.BodyTrim;
        var picture = trim != null ? BodyTrimmer.Main(r.Assets) ?? throw new PlanException("E-TRIM-RANGE", "主動画がありません。") : null;
        var window = trim != null ? new BodyWindow(BodyTrimmer.MasterRange(trim, picture!, master)) : null;
        bool keepBody = window != null && !p.Short && r.Part == null;
        if (window != null && segs.Any(s => s.T0 < window.Range.T0 || s.T1 > window.Range.T1 || s.Length < 0.1))
            throw new PlanException("E-TRIM-RANGE", "編集区間は保存した本編範囲内にしてください。");
        // stretches where the recording dropped out (filled with estimated sound by the repair), when the user chose to cut them
        var uncutSegs = segs;
        var gapCuts = VideoCreator.Audio.AudioGapCuts.Resolve(master, r.Job.Options.AudioGapCut, r.Job.Options.AudioGapIds);
        if (gapCuts.Count > 0)
        {
            var cutSegs = VideoCreator.Audio.AudioGapCuts.Subtract(segs, gapCuts);
            var applied = VideoCreator.Audio.AudioGapCuts.Applied(segs, gapCuts);
            if (applied.Count > 0 && cutSegs.Sum(x => x.Length) < segs.Sum(x => x.Length) - 1e-6)
            {
                notes.Add($"録音が途切れていた {applied.Count} か所を編集から除きました");
                segs = cutSegs;
            }
        }
        // ranges deleted in review (body plans only): the body keeps its range, the deleted seconds count as cut
        var reviewCuts = keepBody && r.Cuts is { Count: > 0 } ? r.Cuts.OrderBy(c => c.T0).ToList() : null;
        if (reviewCuts != null)
        {
            var removed = MergeCuts(reviewCuts.Select(c => new Interval(c.T0, c.T1)));
            var remaining = VideoCreator.Audio.AudioGapCuts.Subtract(segs, removed);
            if (remaining.Sum(x => x.Length) < MinBodyAfterCuts)
                throw new PlanException("E-CUT-RANGE", "削除すると本編が残りません。");
            segs = remaining;
        }
        var planningTr = window != null && !keepBody ? window.Slice(tr) : tr;
        var planningSig = window != null && !keepBody ? window.Slice(sig) : sig;
        var planningMedia = window != null && !keepBody ? master.Media with { Duration = window.Range.Length } : master.Media;
        var planningSegments = window != null && !keepBody ? segs.Select(window.Relative).ToList() : segs;
        List<Clip> Restore(List<Clip> local)
        {
            if (window == null) return local;
            return local.SelectMany(c =>
            {
                var span = window.Absolute(new(c.SrcIn, c.SrcOut));
                if (span.Length <= 0) return [];
                return BodyTrimmer.Clips(span, picture!, master).Select((mapped, i) => c with
                {
                    ClipId = $"{c.ClipId}_{i}", AssetId = mapped.AssetId, AudioIn = mapped.AudioIn, SrcIn = mapped.SrcIn, SrcOut = mapped.SrcOut,
                });
            }).ToList();
        }
        // the picture-in-picture pattern follows the speaker's recording, which need not be the audio source
        var shape = picture ?? (p.Planner == "pip" && AssetRoles.Presenter(r.Assets) is { } speaker ? speaker : master);
        var canvas = Canvas.For(shape.Media.Width, shape.Media.Height, r.Job.Options.Orientation);
        var bursts = r.Bursts ?? [];
        if (!keepBody && p.Loop.Enabled && p.Planner == "speech" && r.Llm != null && r.OverrideSegments == null && r.Part == null && planningTr.Sentences.Count > 0)
        {
            try { if (await LoopEnding.ChooseAsync(r.Llm, planningTr, planningSegments, planningSig, p, planningMedia, master.Id, ct) is { } lp) { planningSegments = lp.Segments; notes.Add(lp.Note); } }
            catch (Exception ex) when (ex is not OperationCanceledException) { notes.Add("ループの終わりの判定に失敗しました: " + ex.Message); }
        }
        List<Clip> clips;
        DemoInfo? demo = null;
        switch (keepBody ? "body" : r.Part != null ? "series" : p.Planner)
        {
            case "body":
            {
                clips = segs.SelectMany(s => BodyTrimmer.Clips(s, picture!, master)).ToList();
                if (p.Planner == "switch") clips = SwitchPlanner.Plan(clips, tr, r.Assets, master, p, bursts, notes, picture);
                clips = Screen(clips, r, canvas, notes);
                notes.Add("本編全体を保持し、ハイライト抽出・無音の中抜き・早送り・ループ編集は行いません。");
                break;
            }
            case "series":
            {
                var localPart = r.Part!;
                if (window != null) localPart = localPart with { Body = window.Relative(localPart.Body) };
                clips = Restore(SeriesPlanner.Clips(localPart, planningTr, planningSig, p, planningMedia, master.Id, notes));
                if (p.Planner == "switch")
                {
                    var cams = r.Assets.Where(a => SwitchPlanner.SpeakerOf(a) > 0 || a.Role == AssetRole.Wide).ToList();
                    if (cams.Count >= 2) clips = SwitchPlanner.Plan(clips, tr, r.Assets, master, p, bursts, notes, picture);
                    else notes.Add("カメラ素材が 2 つ以上ないため、切り替えは行いませんでした");
                }
                clips = Screen(clips, r, canvas, notes);
                break;
            }
            case "speed":
                clips = SpeedPlanner.Plan(segs[0], tr, p, master.Id, master.Media, notes);
                break;
            case "demo":
            {
                var ctx = r.Screen ?? throw new PlanException("E-SCR-NOSCREEN", "画面収録の解析結果がありません。「この設定から作り直す」で新しく生成してください。");
                var span = new Interval(segs.Min(s => s.T0), segs.Max(s => s.T1));
                (clips, demo) = DemoPlanner.Plan(span, ctx, tr, r.Assets, master, p, canvas, Masking.MaskText(r.Candidate.Headline, Masking.Clean(r.Job.Options.MaskWords)), notes);
                break;
            }
            case "beat":
            {
                var bgm = r.Bgm ?? throw new PlanException("E-SOL-INFEASIBLE", "ビート同期には BGM が必要です");
                if (bgm.Bpm <= 0) throw new PlanException("E-SOL-INFEASIBLE", "BGM のテンポを検出できませんでした");
                clips = BeatPlanner.Plan(segs, sig, tr, p, master.Id, master.Media, bgm.Bpm, notes);
                if (clips.Sum(c => c.Length) < p.Target.Min - 0.5)
                {
                    clips = BeatPlanner.Plan([new Interval(0, master.Media.Duration)], sig, tr, p, master.Id, master.Media, bgm.Bpm, notes);
                    notes.Add("選んだ区間だけでは尺が足りないため、動画全体から拍に合わせて集めました");
                }
                break;
            }
            default:
            {
                var res = Solver.Plan(planningSegments, planningTr, planningSig, p, planningMedia, master.Id, r.Candidate.EmphasisWords);
                notes.AddRange(res.Notes);
                clips = Restore(res.Clips);
                if (p.Planner == "switch")
                {
                    var cams = r.Assets.Where(a => SwitchPlanner.SpeakerOf(a) > 0 || a.Role == AssetRole.Wide).ToList();
                    if (cams.Count >= 2) clips = SwitchPlanner.Plan(clips, tr, r.Assets, master, p, bursts, notes);
                    else notes.Add("カメラ素材が 2 つ以上ないため、切り替えは行いませんでした");
                }
                clips = Screen(clips, r, canvas, notes);
                break;
            }
        }
        if (clips.Count == 0) throw new PlanException("E-SOL-INFEASIBLE", "条件を満たす区間が見つかりませんでした");

        clips = ApplyDrift(clips, r.Assets, master.Id, canvas.Fps);
        clips = ApplyFades(clips, p, r.Assets, notes, window?.Range.T1);
        clips = Orient(clips, r.Assets, canvas);
        clips = ApplyFaces(clips, r, canvas, notes);

        double total = clips.Sum(c => c.Length);
        // 伏せ字: telops are built from a masked transcript (so a name split across words/captions is hidden too); LLM texts are masked afterwards
        var maskWords = Masking.Clean(r.Job.Options.MaskWords);
        var (maskedTr, maskSpans) = Masking.Apply(window != null && !keepBody ? window.Slice(tr, relative: false) : tr, maskWords);
        var telopTr = maskedTr;
        // registered proper nouns are kept whole in captions, line wraps and staged reveals
        var keep = r.ProperNouns?.Select(t => t.Trim()).Where(t => t.Length >= 2).Distinct(StringComparer.OrdinalIgnoreCase).ToList() is { Count: > 0 } kept ? kept : null;
        SeriesInfo? series = null;
        List<Telop> telops;
        if (r.Part is { } part)
        {
            telops = TelopBuilder.Build(clips, telopTr, p, "", "", part.Emphasis.Select(w => Masking.MaskText(w, maskWords)).ToList(), notes, keep);
            var (st, chapters) = SeriesPlanner.Telops(part, clips, telopTr, p);
            telops.AddRange(st);
            series = new SeriesInfo
            {
                Part = part.Index + 1, Parts = part.Count, Label = part.Label, Labels = part.Labels, SeriesTitle = part.SeriesTitle,
                TargetSec = part.TargetSec, RequestedParts = part.RequestedParts, MinSec = part.MinSec, MaxSec = part.MaxSec, Body = part.Body, Chapters = chapters, Boundary = part.Boundary,
            };
        }
        else telops = TelopBuilder.Build(clips, telopTr, p, Masking.MaskText(r.Candidate.HookText, maskWords), Masking.MaskText(r.Candidate.Headline, maskWords), r.Candidate.EmphasisWords.Select(w => Masking.MaskText(w, maskWords)).ToList(), notes, keep);
        int n = telops.Count + 100;
        var tsukkomi = new List<(double At, string Text)>();
        var mapped = TelopBuilder.MapWords(clips, telopTr);
        if (p.HasTelop("counter")) telops.AddRange(TelopExtras.Counters(mapped, telops, total, ref n));
        if (p.HasTelop("sfx")) telops.AddRange(TelopExtras.Onomatopoeia(clips, bursts, telops, total, ref n, tr.Language));
        var (packed, inserts) = InsertPlanner.Plan(clips.ToList(), r.Job.Options, r.Kit, canvas, p.Audio.Loudnorm.I, series, notes, tr.Language, p.SceneCards.Max);
        SpeakerIntroductionPlanner.Add(inserts, r.Job.Options.SpeakerIntroduction, r.IntroductionAssets ?? r.Assets, packed, canvas, maskWords);
        if (p.HasTelop("tsukkomi") && r.Job.Options.Tsukkomi)
        {
            if (r.Llm == null) notes.Add("ツッコミテロップには AI が必要です（現在は無効）");
            else
            {
                try
                {
                    var caps = telops.Where(t => t.Type == TelopType.Caption).OrderBy(t => t.Start).ToList();
                    var src = CandidateValidator.TextOf(telopTr, clips.Select(c => new Interval(c.MasterIn, c.MasterOut)));
                    var items = await TsukkomiService.GenerateAsync(r.Llm, caps, src, ct, tr.Language, TsukkomiService.MaxItems(total));
                    var style = r.Job.Options.TsukkomiStyle;
                    var picks = TsukkomiPlacement.Choose(style, items.Select(x =>
                    {
                        int i = caps.FindIndex(c => c.Id == x.CaptionId);
                        return (caps[i], i + 1 < caps.Count ? caps[i + 1] : null, x.Text);
                    }).ToList(), total, inserts, InsertPlanner.CardDuration(r.Kit, canvas));
                    // the editor's narration comes in on the reaction cut after the line, else 0.6 s after it (§25)
                    var cuts = new List<double>(); double cutAt = 0;
                    foreach (var c in clips.SkipLast(1)) cuts.Add(cutAt += c.Length);
                    foreach (var pick in picks)
                    {
                        if (pick.Card) { tsukkomi.Add((pick.At, pick.Text)); }
                        else
                        {
                            double at = TsukkomiService.Onset(pick.At, cuts, total);
                            // the speaker's own emphasis is never pushed off by the comment: the comment waits until it has been read (§25)
                            Telop? Blocking(double s) => telops.Where(t => t.Type == TelopType.Emphasis && t.Start - 0.8 < s && s < t.End).OrderBy(t => t.End).LastOrDefault();
                            while (Blocking(at) is { } emph && emph.End - pick.At <= TsukkomiService.MaxDelaySec && emph.End <= total - 1.0) at = Math.Round(emph.End, 3);
                            if (Blocking(at) is { } still)
                            {
                                notes.Add($"ツッコミ「{pick.Text}」は強調「{still.Text}」と重なり、発言から {TsukkomiService.MaxDelaySec:0.0} 秒以内に出せないため表示しません");
                                continue;
                            }
                            if (telops.FirstOrDefault(t => t.Type == TelopType.Tsukkomi && Math.Abs(t.Start - at) < TsukkomiService.MinGapSec) is { } near)
                            {
                                notes.Add($"ツッコミ「{pick.Text}」は「{near.Text}」から {TsukkomiService.MinGapSec:0} 秒以内のため表示しません");
                                continue;
                            }
                            telops.Add(new Telop { Id = $"t{++n}", Type = TelopType.Tsukkomi, Start = at, End = Math.Round(Math.Min(total, at + TsukkomiService.DisplaySec), 3), Text = pick.Text, Style = "Tsukkomi", Animation = "pop", Approved = false });
                        }
                        if (style == "auto") notes.Add($"ツッコミ「{pick.Text}」は{(pick.Card ? "停止カード" : "重ねテロップ")}にしました: {pick.Reason}");
                    }
                    var label = style switch { "telop" => "重ねテロップ", "card" => "停止カード", _ => "自動" };
                    notes.Add(items.Count > 0
                        ? $"ツッコミ {items.Count} 件を提案しました（見せ方: {label}。停止カード {picks.Count(x => x.Card)} 件・重ねテロップ {picks.Count(x => !x.Card)} 件。承認するまで書き出せません）"
                        : "ツッコミは提案できませんでした");
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { notes.Add("ツッコミの生成に失敗しました: " + ex.Message); }
            }
        }
        telops = telops.OrderBy(t => t.Start).ThenBy(t => t.Type).ToList();
        if (p.Telop.OnePunch) telops = TelopExtras.OnePunchAtATime(telops, notes);
        if (maskWords.Count > 0) telops = telops.Select(t => t with { Text = Masking.MaskText(t.Text, maskWords) }).ToList();
        if (p.HasTelop("shout")) telops = ShoutDetector.Apply(telops, tr, sig, p, canvas, total, notes);
        var bleeps = Masking.ToOutput(clips, maskSpans);
        if (maskWords.Count > 0) notes.Add($"伏せ字: {maskWords.Count} 語を ● にし、{bleeps.Count} か所の音声をピー音にしました");

        string? bgmId = r.Bgm?.Id;
        bool hasMusic = bgmId != null || r.Job.Options.Bgm == "scene" && r.BgmPool is { Count: > 0 };
        var (sfx, mutes) = r.Job.Options.Sfx ? SfxPlanner.Plan(clips, telops, p.Audio.Sfx, total) : ([], []);
        var audio = new AudioSpec
        {
            Master = master.Id, TargetLufs = p.Audio.Loudnorm.I, TruePeak = p.Audio.Loudnorm.TP,
            Bgm = bgmId, BgmGainDb = p.Audio.BgmDb, Duck = p.Audio.Duck, DialogueGainDb = p.Audio.DialogueGainDb,
            BgmPhase = p.Planner == "beat" ? r.Bgm?.Phase ?? 0 : 0,
            SfxEnabled = r.Job.Options.Sfx, Sfx = sfx, BgmMutes = hasMusic ? mutes : [], Bleeps = bleeps,
        };
        InsertPlanner.AddTsukkomi(packed, inserts, tsukkomi, r.Kit, canvas, notes);
        bool pause = p.SceneCards.IsPause;
        // pause look (§25): the measured cards are silent — no card music, no hit, the body's music muted — and never shout
        inserts = inserts.Select(i => i.Kind != "card" ? i
            : pause ? i with { Look = "pause", Sfx = null, Bgm = null, Text = i.TextSource == "fixed" ? TsukkomiService.Deadpan(i.Text, tr.Language) : i.Text }
            : i with { Bgm = "upbeat", GainDb = p.Audio.BgmDb }).ToList();
        if (pause && inserts.Any(i => i.IsPause)) notes.Add("カードは無音の「間」にしました（白い背景・静止した文字・BGM と効果音なし）");
        if (r.Llm != null && inserts.Any(i => i.Kind == "card" && i.TextSource != "ai"))
        {
            try
            {
                var src = CandidateValidator.TextOf(telopTr, packed.Select(c => new Interval(c.MasterIn, c.MasterOut)));
                int ai = await InsertPlanner.AiTextAsync(r.Llm, inserts, telops, src, ct, tr.Language, pause);
                int rest = inserts.Count(i => i.Kind == "card" && i.TextSource == "fixed");
                if (ai > 0) notes.Add(pause ? $"場面転換カード {ai} 枚の文字を、編集者のひとこととして AI が提案しました（承認するまで書き出せません）"
                    : $"場面転換カード {ai} 枚の文字を、視聴者の代弁として AI が提案しました（承認するまで書き出せません）");
                if (rest > 0) notes.Add($"場面転換カード {rest} 枚は AI の文が使えなかったため、定型の文にしました");
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { notes.Add("場面転換カードのツッコミの生成に失敗しました（定型の文を使います）: " + ex.Message); }
        }
        if (maskWords.Count > 0) inserts = inserts.Select(i => i with { Text = Masking.MaskText(i.Text, maskWords) }).ToList();
        var sceneChapters = r.Job.Options.SceneDescriptions || r.Job.Options.TodayAgenda || r.Job.Options.ChapterRecap && !p.Short
            ? SceneDescriptionPlanner.Build(packed, telopTr, sig, series, r.Candidate.Headline, maskWords, notes) : null;
        // the same chapters as the agenda / scene descriptions; recaps are already masked, so they are added after the card text pass
        if (r.Job.Options.ChapterRecap && !p.Short && sceneChapters != null)
            await ChapterRecapPlanner.AddAsync(packed, inserts, sceneChapters, telopTr, canvas, p.Audio.BgmDb, maskWords, r.RecapLlm ?? r.Llm, r.Decision, notes, ct);
        if (maskWords.Count > 0 && series != null)
            series = series with { SeriesTitle = Masking.MaskText(series.SeriesTitle, maskWords), Chapters = series.Chapters.Select(c => c with { Title = Masking.MaskText(c.Title, maskWords) }).ToList() };
        var headlines = telops.Where(t => t.Type == TelopType.Headline && !TelopGrounding.IsSeriesStructure(t, series)).ToList();
        if (headlines.Count > 0)
        {
            var marks = series?.Chapters.OrderBy(c => c.Start).ToList() ?? [];
            var ranges = headlines.Select(t =>
            {
                var index = marks.FindLastIndex(c => c.Start <= t.Start + 0.01);
                double start = index >= 0 ? marks[index].Start : 0;
                double end = index >= 0 && index + 1 < marks.Count ? marks[index + 1].Start : packed.Sum(c => c.Length);
                return new Interval(start, end);
            }).ToList();
            var replacements = (await SceneDescriptionPlanner.DescribeHeadlinesAsync(headlines, ranges, packed, telopTr, maskWords, r.Llm, notes, ct))
                .ToDictionary(t => t.Id);
            telops = telops.Select(t => replacements.GetValueOrDefault(t.Id) ?? t).ToList();
            notes.Add("見出しの概要文は自動検査だけでは意味の正確さを保証できません。発話と照合してください。");
        }
        telops = telops.Select(t => TelopGrounding.IsSeriesStructure(t, series) ? t : TelopGrounding.Bind(t, packed, telopTr, series: series)).ToList();
        foreach (var t in telops.Where(t => TelopGrounding.RequiresWords(t, series: series)
                     && TelopGrounding.Problems(t, packed, telopTr, series: series).Count > 0).ToList())
        {
            notes.Add($"テロップ「{t.Text}」は区間内の発話との対応を確認できないため表示しません");
            telops.Remove(t);
        }
        // scene-matched music and speech-keyed ducking: needs measured tracks (registration / BgmAnalyzer); otherwise the older single-track bed
        var (bgmMode, bgmPool) = r.Job.Options.Bgm == "scene" && p.Planner != "beat" && r.BgmPool is { Count: > 0 } pool ? ("scene", pool)
            : r.Bgm != null ? (p.Planner == "beat" ? "beat" : "single", (IReadOnlyList<BgmTrack>)[r.Bgm]) : ("", []);
        if (bgmPool.Count > 0 && bgmPool.All(t => t.Analysis != null))
        {
            audio = BgmPlanner.Build(audio, packed, inserts, series, tr, sig, bursts, bgmMode, bgmPool, audio.BgmPhase, p.Audio.BgmGapLu, p.Audio.BgmSpeechLd, notes);
            audio = BgmPlanner.Recompute(audio, inserts, packed.Sum(c => c.Length), id => bgmPool.FirstOrDefault(t => t.Id == id));
        }
        var scenes = r.Job.Options.SceneDescriptions || r.Job.Options.TodayAgenda ? sceneChapters : null;
        // The agenda lists the same scenes, so it shows the same grounded summaries instead of raw transcript-derived headings.
        var summaries = scenes != null
            ? await SceneDescriptionPlanner.DescribeAsync(scenes, packed, telopTr, maskWords, r.Llm, notes, ct) : null;
        var sceneDescriptions = r.Job.Options.SceneDescriptions ? summaries : null;
        var plan = new EditPlan
        {
            EditplanId = $"ep_{r.Candidate.Id}", ProjectId = r.ProjectId, Preset = p.Ref, Canvas = canvas, Timeline = packed, Telops = telops, Audio = audio,
            CaptionSpeakers = VideoCreator.Asr.StereoSpeakers.KnownIds(tr),
            Provenance = new Provenance { JobId = r.Job.Id, CandidateId = r.Candidate.Id, LlmModel = r.Job.LlmModel ?? r.Llm?.Model, PromptVersion = SelectionPrompt.Version },
            Series = series, Inserts = inserts, Language = tr.Language, ProperNouns = keep,
            SceneDescriptions = sceneDescriptions,
            ProgramName = r.Job.Options.SceneDescriptions ? ProgramNameFor(r.Job.Options.ProgramName, maskWords) : null,
            TodayAgenda = r.Job.Options.TodayAgenda ? summaries : null,
            Demo = demo == null ? null : demo with
            {
                Steps = demo.Steps.Select(s => s with { Title = Masking.MaskText(s.Title, maskWords) }).ToList(),
            },
            BodyRange = keepBody ? new Interval(uncutSegs.Min(s => s.T0), uncutSegs.Max(s => s.T1)) : null,
            BodyCutSeconds = keepBody ? Math.Max(0, uncutSegs.Sum(s => s.Length) - segs.Sum(s => s.Length)) : 0,
            Cuts = reviewCuts,
            TelopFaces = r.Assets.ToDictionary(a => a.Id, a => new TelopFaceSource(a.Media, r.Faces.GetValueOrDefault(a.Id) ?? [])),
        };
        var layout = Rendering.TelopLayout.Resolve(plan, p);
        foreach (var t in plan.Telops.Where(t => t.Enabled))
            if (layout[t.Id].Reason is { } reason)
                notes.Add($"テロップ「{t.Text}」: {reason}");
        var (min, max, durationCap) = Qa.QaEngine.DurationRange(plan, p);
        if (plan.Duration < min - 0.05 || plan.Duration > max + 0.05 || plan.TotalDuration > durationCap + 0.05)
            throw new PlanException("E-SOL-INFEASIBLE", $"編集後の尺（本編{plan.Duration:0.##}秒・全体{plan.TotalDuration:0.##}秒）が条件を満たしません");
        return (plan, notes);
    }

    /// <summary>Sorted, overlapping or touching intervals joined.</summary>
    public static List<Interval> MergeCuts(IEnumerable<Interval> cuts)
    {
        var merged = new List<Interval>();
        foreach (var c in cuts.Where(c => c.T1 > c.T0).OrderBy(c => c.T0))
            if (merged.Count > 0 && c.T0 <= merged[^1].T1 + 1e-6) merged[^1] = new Interval(merged[^1].T0, Math.Max(merged[^1].T1, c.T1));
            else merged.Add(c);
        return merged;
    }

    static List<Clip> Screen(List<Clip> clips, PlanRequest r, Canvas canvas, List<string> notes)
    {
        if (r.Preset.Planner == "pip")
        {
            var screens = AssetRoles.Screens(r.Assets);
            var presenter = AssetRoles.Presenter(r.Assets);
            var anchors = r.Preset.Screen?.SplitAnchors == true ? AssetRoles.Anchors(r.Assets) : [];
            if (presenter == null || screens.Count == 0 && anchors.Count < 2)
                throw new PlanException("E-PIP-ASSETS", "話し手のカメラ（役割「メイン」または「カメラA」）と、役割を「画面」にした素材、またはキャスター 2 人以上のカメラ（「メイン」「カメラA」「カメラB」）を指定してください");
            return PipPlanner.Plan(clips, r.Transcript, r.Master, presenter, screens, r.Preset, canvas, notes, r.Faces.GetValueOrDefault(presenter.Id), anchors, r.Faces);
        }
        if (r.Preset.Planner != "screen") return clips;
        if (r.Screen == null) { notes.Add("画面収録の解析結果がないため、基準映像だけで編集しました"); return clips; }
        return ScreenPlanner.Plan(clips, r.Transcript, r.Assets, r.Master, r.Screen, r.Faces, r.Preset, canvas, notes);
    }

    /// <summary>
    /// A drifting clock moves a synced asset away from the master inside a long clip (60 ppm ≈ 17 ms after 4.6 min). Clips on such assets are split
    /// so that every piece re-anchors at <see cref="SourceAsset.CameraTime"/> and stays within half a frame; pieces join with a sub-frame jump.
    /// </summary>
    public static List<Clip> ApplyDrift(List<Clip> clips, IReadOnlyList<SourceAsset> assets, string masterId, int fps)
    {
        var byId = assets.ToDictionary(a => a.Id);
        double Ppm(string? id) => id != null && id != masterId && byId.TryGetValue(id, out var a) ? Math.Abs(a.SyncDriftPpm) : 0;
        var res = new List<Clip>();
        foreach (var c in clips)
        {
            double ppm = Math.Max(Math.Max(Ppm(c.AssetId), Ppm(c.Pip?.AssetId)), c.Panels?.Max(x => Ppm(x.AssetId)) ?? 0);
            double maxLen = ppm > 0 ? 0.5 / fps / (ppm * 1e-6) : double.MaxValue, span = c.MasterOut - c.MasterIn;
            if (span <= maxLen) { res.Add(c); continue; }
            int n = (int)Math.Ceiling(span / maxLen);
            for (int k = 0; k < n; k++)
            {
                double m0 = c.MasterIn + span * k / n, m1 = c.MasterIn + span * (k + 1) / n;
                double s0 = byId.TryGetValue(c.AssetId, out var a) ? a.CameraTime(m0, masterId) : c.SrcIn + (m0 - c.MasterIn);
                // a pan/face track is in clip time: re-base it at this piece's start (value interpolated at the cut)
                double dt = (m0 - c.MasterIn) / c.Speed;
                List<TrackPoint>? Shift(List<TrackPoint>? t) => t == null || dt <= 0 ? t
                    : [new TrackPoint(0, Math.Round(Faces.FaceTrack.XAt(t, dt), 1)), .. t.Where(p => p.T > dt + 1e-6).Select(p => p with { T = Math.Round(p.T - dt, 3) })];
                res.Add(c with
                {
                    ClipId = $"{c.ClipId}_{k + 1}", SrcIn = Math.Round(s0, 3), SrcOut = Math.Round(s0 + (m1 - m0), 3), AudioIn = Math.Round(m0, 3),
                    TransitionSec = k == 0 ? c.TransitionSec : 0,
                    Reframe = c.Reframe with { Track = Shift(c.Reframe.Track), TrackY = Shift(c.Reframe.TrackY), Motion = PeopleReframe.Shift(c.Reframe.Motion, dt) },
                    Pip = c.Pip is { } pip && byId.TryGetValue(pip.AssetId, out var pa) ? pip with { SrcIn = Math.Round(pa.CameraTime(m0, masterId), 3) } : c.Pip,
                    Panels = c.Panels?.Select(x => byId.TryGetValue(x.AssetId, out var xa) ? x with { SrcIn = Math.Round(xa.CameraTime(m0, masterId), 3) } : x).ToList(),
                });
            }
        }
        return res;
    }

    /// <summary>FR-SWT-05: a short cross-fade only where the story jumps (source gap > 3 s between consecutive body clips of one camera).</summary>
    public static List<Clip> ApplyFades(List<Clip> clips, Preset p, IReadOnlyList<SourceAsset> assets, List<string> notes, double? bodyEnd = null)
    {
        double d = p.Cut.SceneFadeSec; if (d <= 0) return clips;
        var dur = assets.ToDictionary(a => a.Id, a => a.Media.Duration);
        int n = 0; var res = new List<Clip>();
        for (int i = 0; i < clips.Count; i++)
        {
            var c = clips[i];
            if (i > 0)
            {
                var prev = clips[i - 1];
                bool jump = prev.AssetId == c.AssetId && Math.Abs(c.MasterIn - prev.MasterOut) > 3.0 && prev.Role == "body" && c.Role == "body";
                bool room = prev.Length >= 2 * d + 0.3 && c.Length >= 2 * d + 0.3 && dur.TryGetValue(prev.AssetId, out var D)
                    && prev.SrcOut + d * prev.Speed <= D && (bodyEnd == null || prev.MasterOut + d * prev.Speed <= bodyEnd);
                if (jump && room) { c = c with { TransitionSec = d }; n++; }
            }
            res.Add(c);
        }
        if (n > 0) notes.Add($"場面が飛ぶ {n} か所に {d:0.0#} 秒のクロスフェードを入れました");
        return res;
    }

    /// <summary>The planners frame for the portrait canvas; on a landscape canvas whole-frame clips are reframed with <see cref="ReframeSpec.Default"/>.</summary>
    public static List<Clip> Orient(List<Clip> clips, IReadOnlyList<SourceAsset> assets, Canvas canvas)
    {
        if (!canvas.IsLandscape) return clips;
        var byId = assets.ToDictionary(a => a.Id);
        return clips.Select(c => c.Reframe.Mode is "fit" or "blur_bg" && c.Reframe.FgScale == 0 && byId.TryGetValue(c.AssetId, out var a)
            ? c with { Reframe = c.Reframe with { Mode = ReframeSpec.Default(a.Media, canvas).Mode, FgOffsetY = 0 } }
            : c).ToList();
    }

    static List<Clip> ApplyFaces(List<Clip> clips, PlanRequest r, Canvas canvas, List<string> notes)
    {
        if (r.Preset.Reframe != "auto") return clips;
        if (canvas.IsLandscape)
        {
            if (!r.Job.Options.PeopleFocus || r.Preset.Planner != "speech") return clips;
            return PeopleReframe.Apply(clips, r.Assets, r.Transcript, r.Faces, r.SpeakerFaces, canvas, notes);
        }
        if (r.Faces.Count == 0) return clips;
        var byId = r.Assets.ToDictionary(a => a.Id);
        int followed = 0, eligible = 0; var reasons = new HashSet<string>();
        var res = new List<Clip>();
        foreach (var c in clips)
        {
            if (c.Reframe.Mode == "screen" || !byId.TryGetValue(c.AssetId, out var a) || a.Media.Aspect < 0.9 || !r.Faces.TryGetValue(a.Id, out var samples)) { res.Add(c); continue; }
            eligible++;
            var spec = FaceTrack.Plan(samples, a.Media, c.SrcIn, c.SrcOut, c.Speed, out var why);
            if (spec != null) { followed++; res.Add(c with { Reframe = spec }); }
            else { if (why.Length > 0) reasons.Add(why); res.Add(c); }
        }
        if (eligible > 0) notes.Add($"顔追従の縦型化: {followed}/{eligible} カット" + (reasons.Count > 0 ? $"（それ以外は背景ぼかし: {string.Join("、", reasons)}）" : ""));
        return res;
    }
}

public sealed class PlanException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
