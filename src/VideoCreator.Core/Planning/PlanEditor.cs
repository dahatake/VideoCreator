using VideoCreator.Models;

namespace VideoCreator.Planning;

public sealed record PlanOp(string Op, string? Target = null, string? Text = null, bool? Enabled = null, string? Type = null, string? Edge = null, int? Delta = null, List<string>? SourceWordIds = null, double? Value = null, double? Value2 = null);

/// <summary>Registered tracks for BGM edits: lookup by id (measured) and the pool automatic choice picks from.</summary>
public sealed record BgmContext(Func<string, BgmTrack?> Find, IReadOnlyList<BgmTrack> Pool);

/// <summary>FR-REV-02..05: pure edits on an EditPlan; every edit is recorded in provenance (AP-1).</summary>
public static partial class PlanEditor
{
    public const int MaxTelopLength = 40;

    public static EditPlan Apply(EditPlan plan, IEnumerable<PlanOp> ops, BgmContext? bgm = null, SwitchContext? switches = null)
    {
        foreach (var op in ops)
        {
            plan = op.Op switch
            {
                "replace_text" => ReplaceText(plan, op.Target ?? throw new ArgumentException("target required"), op.Text ?? ""),
                "set_evidence" => Update(plan, op.Target ?? throw new ArgumentException("target required"),
                    t => t with { SourceWordIds = op.SourceWordIds ?? throw new ArgumentException("source_word_ids required") },
                    "set_evidence", null, string.Join(",", op.SourceWordIds ?? [])),
                "set_enabled" => Update(plan, op.Target!, t => t with { Enabled = op.Enabled ?? true }, "set_enabled", null, (op.Enabled ?? true).ToString()),
                "approve" => Update(plan, op.Target!, t => t with { Approved = true }, "approve", null, "true"),
                "set_type_enabled" => SetType(plan, op.Type ?? throw new ArgumentException("type required"), op.Enabled ?? true),
                "approve_all_review_items" => ApproveAllReviewItems(plan),
                "approve_all_tsukkomi" => plan with
                {
                    Telops = plan.Telops.Select(t => t.Type == TelopType.Tsukkomi ? t with { Approved = true } : t).ToList(),
                    Inserts = plan.Inserts.Select(i => i.Kind == "card" && i.Id.StartsWith("tsukkomi", StringComparison.Ordinal) ? i with { Approved = true } : i).ToList(),
                    Provenance = plan.Provenance with { Edits = [.. plan.Provenance.Edits, new EditRecord(DateTimeOffset.Now, "approve_all_tsukkomi", "tsukkomi", null, "true")] },
                },
                "set_bgm" when plan.Audio.BgmCues.Count > 0 => SetBgm(plan, op.Target, bgm),
                "set_bgm" => plan with
                {
                    Audio = plan.Audio with { Bgm = string.IsNullOrEmpty(op.Target) || op.Target == "none" ? null : op.Target, BgmMutes = string.IsNullOrEmpty(op.Target) || op.Target == "none" ? [] : plan.Audio.BgmMutes },
                    Provenance = plan.Provenance with { Edits = [.. plan.Provenance.Edits, new EditRecord(DateTimeOffset.Now, "set_bgm", "audio", plan.Audio.Bgm, op.Target)] },
                },
                "set_bgm_cue" => SetCue(plan, op.Target ?? throw new ArgumentException("target required"), op.Text ?? throw new ArgumentException("text required"), bgm),
                "set_bgm_trim" => UpdateCue(plan, op.Target ?? throw new ArgumentException("target required"),
                    c => c with { TrimDb = Math.Round(Math.Clamp(op.Value ?? 0, BgmPlanner.MinTrimDb, BgmPlanner.MaxTrimDb), 1) }, "set_bgm_trim", (op.Value ?? 0).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)),
                "set_bgm_level" => SetLevel(plan, op.Type ?? throw new ArgumentException("type required"), op.Value ?? throw new ArgumentException("value required")),
                "set_sfx" => plan with
                {
                    Audio = plan.Audio with { SfxEnabled = op.Enabled ?? true },
                    Provenance = plan.Provenance with { Edits = [.. plan.Provenance.Edits, new EditRecord(DateTimeOffset.Now, "set_sfx", "audio", plan.Audio.SfxEnabled.ToString(), (op.Enabled ?? true).ToString())] },
                },
                "set_insert_enabled" => UpdateInsert(plan, op.Target ?? throw new ArgumentException("target required"), i => i with { Enabled = op.Enabled ?? true }, "set_insert_enabled", null, (op.Enabled ?? true).ToString()),
                "replace_card_text" => ReplaceCardText(plan, op.Target ?? throw new ArgumentException("target required"), op.Text ?? ""),
                "approve_card" => UpdateInsert(plan, op.Target ?? throw new ArgumentException("target required"), i => i with { Approved = true }, "approve_card", null, "true"),
                "approve_all_cards" => plan with
                {
                    Inserts = plan.Inserts.Select(i => i.IsFreeze ? i with { Approved = true } : i).ToList(),
                    Provenance = plan.Provenance with { Edits = [.. plan.Provenance.Edits, new EditRecord(DateTimeOffset.Now, "approve_all_cards", "cards", null, "true")] },
                },
                "approve_ticker" => UpdateTicker(plan, op.Target ?? throw new ArgumentException("target required"), i => i with { Approved = true }, "approve_ticker", "true"),
                "set_ticker_enabled" => UpdateTicker(plan, op.Target ?? throw new ArgumentException("target required"), i => i with { Enabled = op.Enabled ?? true }, "set_ticker_enabled", (op.Enabled ?? true).ToString()),
                // a hand-written line is the user's own claim: approved, but the source stays as retrieved so the viewer can still check it
                "replace_ticker_text" => UpdateTicker(plan, op.Target ?? throw new ArgumentException("target required"), i => i with { Text = TickerText(op.Text), Approved = true }, "replace_ticker_text", TickerText(op.Text)),
                "approve_all_ticker" => plan.Ticker is not { } tk ? plan : plan with
                {
                    Ticker = tk with { Items = tk.Items.Select(i => i with { Approved = true }).ToList() },
                    Provenance = plan.Provenance with { Edits = [.. plan.Provenance.Edits, new EditRecord(DateTimeOffset.Now, "approve_all_ticker", "ticker", null, "true")] },
                },
                "set_telop_time" => SetTelopTime(plan, op.Target ?? throw new ArgumentException("target required"), op.Value ?? throw new ArgumentException("value required"), op.Value2 ?? throw new ArgumentException("value2 required")),
                "set_clip_transition" => SetClipTransition(plan, op.Target ?? throw new ArgumentException("target required"), op.Value ?? 0),
                "set_chapter_title" => SetChapterTitle(plan, op.Target ?? throw new ArgumentException("target required"), op.Text),
                "set_program_name" => SetProgramName(plan, op.Text),
                "set_proper_nouns" => SetProperNouns(plan, op.Text),
                "set_sfx_event" => SetSfxEvent(plan, op.Target ?? throw new ArgumentException("target required"), op.Value ?? throw new ArgumentException("value required")),
                "delete_sfx_event" => DeleteSfxEvent(plan, op.Target ?? throw new ArgumentException("target required")),
                "set_shout" => SetShout(plan, op.Target ?? throw new ArgumentException("target required"), op.Enabled ?? true),
                "set_demo_title" => SetDemoTitle(plan, op.Text),
                "set_demo_step" => SetDemoStep(plan, op.Target ?? throw new ArgumentException("target required"), op.Text),
                "set_telop_color" => SetTelopColor(plan, op.Target, op.Type, op.Text),
                "add_switch" => SceneSwitches.Add(plan, op.Value ?? throw new ArgumentException("value required"), op.Type, op.Text, switches),
                "move_switch" => SceneSwitches.Move(plan, op.Target ?? throw new ArgumentException("target required"), op.Value ?? throw new ArgumentException("value required"), switches),
                "remove_switch" => SceneSwitches.Remove(plan, op.Target ?? throw new ArgumentException("target required")),
                _ => throw new ArgumentException($"unknown op {op.Op}"),
            };
        }
        return plan;
    }

    static readonly System.Text.RegularExpressions.Regex HexColor = new("^#[0-9A-Fa-f]{6}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// Text colour of one telop (target) or of every telop of a type (type). "" / null resets to the style's colour.
    /// Only the fill changes: outlines, boxes and layout stay as the template made them.
    /// </summary>
    public static EditPlan SetTelopColor(EditPlan plan, string? target, string? type, string? color)
    {
        var c = string.IsNullOrWhiteSpace(color) ? null : color.Trim();
        if (c != null && !HexColor.IsMatch(c)) throw new ArgumentException("色は #RRGGBB で指定してください");
        c = c?.ToUpperInvariant();
        if (!string.IsNullOrEmpty(target))
        {
            var t = plan.Telops.FirstOrDefault(x => x.Id == target) ?? throw new KeyNotFoundException($"テロップ {target} がありません");
            return plan with
            {
                Telops = plan.Telops.Select(x => x.Id == target ? x with { Color = c } : x).ToList(),
                Provenance = plan.Provenance with { Edits = [.. plan.Provenance.Edits, new EditRecord(DateTimeOffset.Now, "set_telop_color", target, t.Color, c)] },
            };
        }
        if (string.IsNullOrEmpty(type) || !Enum.TryParse<TelopType>(type, ignoreCase: true, out var kind)) throw new ArgumentException("target または type が必要です");
        if (!plan.Telops.Any(x => x.Type == kind)) throw new KeyNotFoundException($"{type} のテロップがありません");
        return plan with
        {
            Telops = plan.Telops.Select(x => x.Type == kind ? x with { Color = c } : x).ToList(),
            Provenance = plan.Provenance with { Edits = [.. plan.Provenance.Edits, new EditRecord(DateTimeOffset.Now, "set_telop_color", "type:" + kind.ToString().ToLowerInvariant(), null, c)] },
        };
    }

    static EditPlan ApproveAllReviewItems(EditPlan plan)
    {
        if (plan.Telops.All(t => t.Approved) && plan.Inserts.All(i => !i.IsFreeze || i.Approved)
            && (plan.Ticker?.Items.All(i => i.Approved) ?? true)) return plan;
        return plan with
        {
            Telops = plan.Telops.Select(t => t.Approved ? t : t with { Approved = true }).ToList(),
            Inserts = plan.Inserts.Select(i => i.IsFreeze && !i.Approved ? i with { Approved = true } : i).ToList(),
            Ticker = plan.Ticker is { } ticker ? ticker with { Items = ticker.Items.Select(i => i.Approved ? i : i with { Approved = true }).ToList() } : null,
            Provenance = plan.Provenance with { Edits = [.. plan.Provenance.Edits, new EditRecord(DateTimeOffset.Now, "approve_all_review_items", "review", null, "true")] },
        };
    }

    public const int MaxTickerLength = 60;

    static string TickerText(string? text)
    {
        var t = (text ?? "").Trim().ReplaceLineEndings(" ");
        if (t.Length == 0) throw new ArgumentException("速報の文が空です");
        if (t.Length > MaxTickerLength) throw new ArgumentException($"速報の文は {MaxTickerLength} 文字以内にしてください");
        return t;
    }

    static EditPlan UpdateTicker(EditPlan plan, string id, Func<NewsTickerItem, NewsTickerItem> f, string op, string to)
    {
        var tk = plan.Ticker ?? throw new KeyNotFoundException("速報帯がありません");
        var item = tk.Items.FirstOrDefault(i => i.Id == id) ?? throw new KeyNotFoundException($"速報の項目 {id} がありません");
        return plan with
        {
            Ticker = tk with { Items = tk.Items.Select(i => i.Id == id ? f(i) : i).ToList() },
            Provenance = plan.Provenance with { Edits = [.. plan.Provenance.Edits, new EditRecord(DateTimeOffset.Now, op, id, item.Text, to)] },
        };
    }

    // ---------------- scene-matched BGM ----------------

    static EditPlan Recorded(EditPlan plan, AudioSpec audio, string op, string target, string? from, string? to) => plan with
    {
        Audio = audio,
        Provenance = plan.Provenance with { Edits = [.. plan.Provenance.Edits, new EditRecord(DateTimeOffset.Now, op, target, from, to)] },
    };

    static BgmTrack Track(BgmContext? ctx, string id) =>
        (ctx ?? throw new ArgumentException("BGM の一覧がありません")).Find(id) is { Analysis: not null } t ? t : throw new KeyNotFoundException($"BGM {id} が見つかりません");

    /// <summary>Whole edit: none = music off (scene choices are kept), scene = automatic choice again from the pool, a track id = that track in every scene.</summary>
    static EditPlan SetBgm(EditPlan plan, string? target, BgmContext? ctx)
    {
        var a = plan.Audio;
        if (string.IsNullOrEmpty(target) || target == "none") return Recorded(plan, a with { Bgm = null }, "set_bgm", "audio", a.Bgm, "none");
        if (a.BgmMode == "beat") throw new ArgumentException("ビート同期では BGM を変えるとカットも変わります。条件を変えて作り直してください");
        List<BgmCue> cues;
        string mode;
        if (target == "scene")
        {
            var pool = (ctx ?? throw new ArgumentException("BGM の一覧がありません")).Pool;
            if (pool.Count == 0) throw new ArgumentException("自動で選べる BGM がありません");
            cues = BgmPlanner.Assign(a.BgmCues.Select(c => c with { Auto = true }).ToList(), pool);
            mode = "scene";
        }
        else
        {
            var t = Track(ctx, target);
            cues = a.BgmCues.Select(c => BgmPlanner.Fill(c with { Auto = false, Reason = "全編この曲（あなたが選択）" }, t)).ToList();
            mode = "single";
        }
        var first = cues.FirstOrDefault(c => c.Track != null)?.Track;
        return Recorded(plan, a with { BgmCues = cues, BgmMode = mode, Bgm = first }, "set_bgm", "audio", a.Bgm, target);
    }

    /// <summary>One scene: a track id, none (no music in this scene) or auto (back to the automatic choice).</summary>
    static EditPlan SetCue(EditPlan plan, string cueId, string track, BgmContext? ctx)
    {
        var a = plan.Audio;
        if (a.BgmMode == "beat") throw new ArgumentException("ビート同期では曲を変えるとカットも変わります。条件を変えて作り直してください");
        var old = a.BgmCues.FirstOrDefault(c => c.Id == cueId) ?? throw new KeyNotFoundException($"BGM の場面 {cueId} がありません");
        List<BgmCue> cues;
        if (track == "auto")
        {
            var pool = (ctx ?? throw new ArgumentException("BGM の一覧がありません")).Pool;
            cues = BgmPlanner.Assign(a.BgmCues.Select(c => c.Id == cueId ? c with { Auto = true } : c).ToList(), pool);
        }
        else
        {
            var updated = track == "none" ? old with { Track = null, Auto = false, Reason = "この場面は BGM なし（あなたが選択）" }
                : BgmPlanner.Fill(old with { Auto = false, Reason = "あなたが選んだ曲" }, Track(ctx, track));
            cues = a.BgmCues.Select(c => c.Id == cueId ? updated : c).ToList();
        }
        var on = a.Bgm ?? cues.FirstOrDefault(c => c.Track != null)?.Track;
        return Recorded(plan, a with { BgmCues = cues, Bgm = on, BgmMode = a.BgmMode == "single" && cues.Select(c => c.Track).Distinct().Count() > 1 ? "scene" : a.BgmMode }, "set_bgm_cue", cueId, old.Track, track);
    }

    static EditPlan UpdateCue(EditPlan plan, string cueId, Func<BgmCue, BgmCue> f, string op, string to)
    {
        var old = plan.Audio.BgmCues.FirstOrDefault(c => c.Id == cueId) ?? throw new KeyNotFoundException($"BGM の場面 {cueId} がありません");
        return Recorded(plan, plan.Audio with { BgmCues = plan.Audio.BgmCues.Select(c => c.Id == cueId ? f(c) : c).ToList() }, op, cueId, null, to);
    }

    /// <summary>gap = music level in pauses relative to the speech (−30..0 LU); ld = speech − music while speaking (10..30 LU; 10 is the research floor).</summary>
    static EditPlan SetLevel(EditPlan plan, string type, double value)
    {
        var a = plan.Audio;
        if (a.BgmCues.Count == 0) throw new ArgumentException("この編集計画は以前の形式です。作り直すと BGM の音量を調整できます");
        var to = value.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
        return type switch
        {
            "gap" => Recorded(plan, a with { BgmGapLu = Math.Round(Math.Clamp(value, BgmPlanner.MinGapLu, BgmPlanner.MaxGapLu), 1) }, "set_bgm_level", "gap", a.BgmGapLu.ToString(System.Globalization.CultureInfo.InvariantCulture), to),
            "ld" => Recorded(plan, a with { BgmSpeechLd = Math.Round(Math.Clamp(value, BgmPlanner.ResearchFloorLd, BgmPlanner.MaxSpeechLd), 1) }, "set_bgm_level", "ld", a.BgmSpeechLd.ToString(System.Globalization.CultureInfo.InvariantCulture), to),
            _ => throw new ArgumentException($"unknown level {type}"),
        };
    }

    /// <summary>After any edit: duck depths follow the current tracks, levels and inserts (needs the tracks' loudness profiles).</summary>
    public static EditPlan RecomputeBgm(EditPlan plan, BgmContext? ctx) =>
        ctx == null || plan.Audio.BgmCues.Count == 0 ? plan : plan with { Audio = BgmPlanner.Recompute(plan.Audio, plan.Inserts, plan.Duration, ctx.Find) };

    public const int MaxCardTextLength = 20;

    static EditPlan ReplaceCardText(EditPlan plan, string target, string text)
    {
        text = text.Replace("\r", "").Replace("\n", " ").Trim();
        var old = plan.Inserts.FirstOrDefault(i => i.Id == target);
        if (old?.Kind == "recap")
        {
            // the recap's summary sentence: the user's own wording, shown as the board's bottom line
            if (text.Length == 0 || JapaneseText.DisplayWidth(text) > ChapterRecapPlanner.MaxSummaryWidth)
                throw new ArgumentException($"章のまとめの文は空にせず、全角換算{ChapterRecapPlanner.MaxSummaryWidth}字以内にしてください");
            return UpdateInsert(plan, target, i => i with { Text = text, TextSource = "user", Approved = true }, "replace_card_text", old.Text, text);
        }
        if (text.Length > MaxCardTextLength) throw new ArgumentException($"カードの文字は{MaxCardTextLength}文字以内にしてください（2〜3秒で読める長さ）");
        if (old?.Kind != "card") throw new KeyNotFoundException($"card {target} not found");
        // text the user typed is the user's own words: no AI approval needed (an emptied text leaves an image-only / silent still)
        return UpdateInsert(plan, target, i => i with { Text = text, TextSource = "user", Approved = true }, "replace_card_text", old.Text, text);
    }

    static EditPlan UpdateInsert(EditPlan plan, string target, Func<Insert, Insert> f, string op, string? from, string? to)
    {
        if (plan.Inserts.All(i => i.Id != target)) throw new KeyNotFoundException($"insert {target} not found");
        return plan with
        {
            Inserts = plan.Inserts.Select(i => i.Id == target ? f(i) : i).ToList(),
            Provenance = plan.Provenance with { Edits = [.. plan.Provenance.Edits, new EditRecord(DateTimeOffset.Now, op, target, from, to)] },
        };
    }

    static EditPlan ReplaceText(EditPlan plan, string target, string text)
    {
        text = text.Replace("\r", "").Replace("\n", " ").Trim();
        var oldTelop = plan.Telops.FirstOrDefault(t => t.Id == target);
        if (oldTelop?.SummarySource != null)
        {
            if (text.Length == 0 || JapaneseText.DisplayWidth(text) > SceneDescriptionPlanner.HardMaxDescriptionWidth)
                throw new ArgumentException($"概要文は空にせず、全角換算{SceneDescriptionPlanner.HardMaxDescriptionWidth}字以内にしてください");
        }
        else if (text.Length > MaxTelopLength) throw new ArgumentException($"テロップは{MaxTelopLength}文字以内にしてください");
        var old = oldTelop?.Text;
        // a human-edited telop counts as reviewed; tsukkomi still needs explicit approval
        return Update(plan, target, t => t with { Text = text, Approved = t.Type == TelopType.Tsukkomi ? t.Approved : true }, "replace_text", old, text);
    }

    static EditPlan Update(EditPlan plan, string target, Func<Telop, Telop> f, string op, string? from, string? to)
    {
        if (plan.Telops.All(t => t.Id != target)) throw new KeyNotFoundException($"telop {target} not found");
        return plan with
        {
            Telops = plan.Telops.Select(t => t.Id == target ? f(t) : t).ToList(),
            Provenance = plan.Provenance with { Edits = [.. plan.Provenance.Edits, new EditRecord(DateTimeOffset.Now, op, target, from, to)] },
        };
    }

    /// <summary>
    /// The review list's type switches: a telop type, or an insert kind (opening / card = scene-change cards / closing). "tsukkomi" covers both the
    /// overlay telops and the pause cards, since they are the same proposals shown two ways.
    /// </summary>
    static EditPlan SetType(EditPlan plan, string type, bool enabled)
    {
        static bool Tsukkomi(Insert i) => i.Kind == "card" && i.Id.StartsWith("tsukkomi", StringComparison.Ordinal);
        Func<Insert, bool>? insert = type switch
        {
            "opening" or "closing" or "speaker" or "recap" => i => i.Kind == type,
            "card" => i => i.Kind == "card" && !Tsukkomi(i),
            "tsukkomi" => Tsukkomi,
            _ => null,
        };
        TelopType? tt = Enum.TryParse<TelopType>(type, true, out var parsed) ? parsed : null;
        if (tt == null && insert == null) throw new ArgumentException($"unknown telop type {type}");
        return plan with
        {
            Telops = tt == null ? plan.Telops : plan.Telops.Select(t => t.Type == tt ? t with { Enabled = enabled } : t).ToList(),
            Inserts = insert == null ? plan.Inserts : plan.Inserts.Select(i => insert(i) ? i with { Enabled = enabled } : i).ToList(),
            Provenance = plan.Provenance with { Edits = [.. plan.Provenance.Edits, new EditRecord(DateTimeOffset.Now, "set_type_enabled", type, null, enabled.ToString())] },
        };
    }

    /// <summary>Re-apply earlier text edits / toggles to a rebuilt plan (after a ±1 sentence adjustment), matched by source words.</summary>
    public static EditPlan Reapply(EditPlan rebuilt, EditPlan previous, bool refreshCaptions = false)
    {
        var telops = rebuilt.Telops.Select(t =>
        {
            if (t.SummarySource is { } range)
            {
                var previousSummary = previous.Telops.FirstOrDefault(o => o.Id == t.Id && o.Type == t.Type && o.SummarySource == range);
                if (previousSummary == null) return t;
                bool edited = previous.Provenance.Edits.Any(e => e.Op == "replace_text" && e.Target == previousSummary.Id);
                bool sameSource = !refreshCaptions && SceneDescriptionPlanner.SourceSpans(range.T0, range.T1, rebuilt.Timeline)
                    .SequenceEqual(SceneDescriptionPlanner.SourceSpans(range.T0, range.T1, previous.Timeline));
                return t with
                {
                    Text = edited && sameSource ? previousSummary.Text : t.Text,
                    Enabled = previousSummary.Enabled,
                    Approved = edited && sameSource ? previousSummary.Approved : t.Approved,
                    Color = previousSummary.Color,
                };
            }
            var old = previous.Telops.FirstOrDefault(o => o.Type == t.Type && (o.SourceWordIds.Count > 0 ? o.SourceWordIds.SequenceEqual(t.SourceWordIds) : o.Text == t.Text || o.Type is TelopType.Hook or TelopType.Headline));
            if (old == null) return t;
            // after a transcript correction the caption text must come from the corrected words; other edits stay
            return t with { Text = refreshCaptions && t.Type == TelopType.Caption ? t.Text : old.Text, Enabled = old.Enabled, Approved = refreshCaptions && t.Type == TelopType.Caption ? t.Approved : old.Approved, Color = old.Color };
        }).ToList();
        // bumpers keep their on/off; a card keeps its text/approval/on-off when it still covers the same cut (matched by source time)
        var inserts = rebuilt.Inserts.Select(i =>
        {
            var old = i.Kind == "card"
                ? previous.Inserts.FirstOrDefault(o => o.Kind == "card" && o.SourceT is double a && i.SourceT is double b && Math.Abs(a - b) < 0.5)
                : previous.Inserts.FirstOrDefault(o => o.Id == i.Id);
            if (old == null) return i;
            // a recap is kept only while its chapter's speech is unchanged (a recap of other words would no longer be grounded)
            if (i.Kind == "recap")
                return old.Kind == "recap" && old.Recap is { } r && i.Recap is { } n && r.Sources.SequenceEqual(n.Sources)
                    ? i with { Text = old.Text, TextSource = old.TextSource, Approved = old.Approved, Enabled = old.Enabled, Recap = r with { Chapter = n.Chapter } }
                    : i with { Enabled = old.Enabled };
            return i.Kind == "card" && (old.TextSource == "user" || old.TextSource == "ai" && old.Approved)
                ? i with { Text = old.Text, TextSource = old.TextSource, Approved = old.Approved, Enabled = old.Enabled }
                : i with { Enabled = old.Enabled };
        }).ToList();
        return SceneSwitches.Restore(rebuilt with
        {
            Telops = telops,
            Inserts = inserts,
            // the headlines were retrieved (and checked) for the topic, not for the cut: keep them and their approvals
            Ticker = previous.Ticker ?? rebuilt.Ticker,
            Audio = BgmPlanner.Carry(rebuilt.Audio with { Bgm = previous.Audio.BgmCues.Count > 0 ? rebuilt.Audio.Bgm : previous.Audio.Bgm, SfxEnabled = previous.Audio.SfxEnabled, BgmMutes = previous.Audio.Bgm == null && previous.Audio.BgmCues.Count == 0 ? [] : rebuilt.Audio.BgmMutes }, previous.Audio),
            Provenance = previous.Provenance with { Edits = [.. previous.Provenance.Edits] },
        }, previous);
    }

    /// <summary>FR-REV-03: move the first/last edge by ±n whole sentences.</summary>
    public static List<Interval> AdjustSegments(IReadOnlyList<Interval> segs, Transcript tr, string edge, int delta)
    {
        var list = segs.ToList();
        if (list.Count == 0 || tr.Sentences.Count == 0 || delta == 0) return list;
        if (edge == "start")
        {
            var first = tr.Sentences.FindIndex(s => s.T1 > list[0].T0 + 0.05);
            int idx = Math.Clamp(first - delta, 0, tr.Sentences.Count - 1);   // delta>0 => earlier start (longer)
            list[0] = new Interval(tr.Sentences[idx].T0, Math.Max(list[0].T1, tr.Sentences[idx].T1));
        }
        else
        {
            var last = tr.Sentences.FindLastIndex(s => s.T0 < list[^1].T1 - 0.05);
            int idx = Math.Clamp(last + delta, 0, tr.Sentences.Count - 1);
            list[^1] = new Interval(Math.Min(list[^1].T0, tr.Sentences[idx].T0), tr.Sentences[idx].T1);
        }
        return list;
    }
}
