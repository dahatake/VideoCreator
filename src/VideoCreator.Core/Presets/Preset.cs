using System.Text.Json;
using VideoCreator.Models;

namespace VideoCreator.Presets;

public sealed record CaptionStyle
{
    public int FontPx { get; init; } = 78;
    public int MaxCharsPerLine { get; init; } = 14;
    public int MaxLines { get; init; } = 1;
    public double MaxCps { get; init; } = 6;
    public int MarginV { get; init; } = 620;
    public int MarginR { get; init; } = 160;
    /// <summary>Move a caption off the band when a face (or a PiP inset) is there: to the nearest free height inside the safe zone.</summary>
    public bool AvoidFaces { get; init; }
    /// <summary>With <see cref="AvoidFaces"/>: when the safe zone has no free height, a caption may sit outside it (an SNS app's UI may cover it there).</summary>
    public bool AllowOutsideSafe { get; init; }
}

public sealed record PresetTarget
{
    public string Aspect { get; init; } = "9:16";
    public double[] DurationSec { get; init; } = [25, 35];
    public double Min => DurationSec[0];
    public double Max => DurationSec[1];
}

public sealed record PresetHook
{
    public double MaxSec { get; init; } = 2.0;
    public List<string> Prefer { get; init; } = [];
}

public sealed record PresetCut
{
    public double? RemoveSilenceOverSec { get; init; } = 0.7;
    public double MinShotSec { get; init; } = 1.0;
    public double[] TargetAslSec { get; init; } = [1.5, 3.0];
    public List<string> SnapTo { get; init; } = ["sentence_end", "shot_boundary"];
    public double PunchInScale { get; init; } = 1.15;
    public string ColdOpen { get; init; } = "none";   // none | teaser
    /// <summary>P8: compress low-activity stretches. MaxFactor caps the speed, SpeechFactor is used while someone talks.</summary>
    public SpeedUp? SpeedUp { get; init; }
    /// <summary>Cross-fade length (seconds) at scene changes (source jumps > 3 s); 0 = hard cuts only.</summary>
    public double SceneFadeSec { get; init; }
}

public sealed record SpeedUp(double MaxFactor = 16, double SpeechFactor = 1.0, double TailSec = 4.0, double TeaserSec = 1.5);

/// <summary>P7: multi-camera switching rules (PRD FR-SWT-02..05).</summary>
public sealed record PresetSwitching(double MinHoldSec = 2.0, double ReactionSec = 1.2, double WideEverySec = 45, double WideOpenSec = 2.0);

/// <summary>
/// P10: screen recording + presenter camera. The screen (with the presenter as a circular inset) is shown while it changes or is referred to;
/// after <see cref="PresenterAfterStaticSec"/> of a still, unmentioned screen the presenter gets the full frame.
/// </summary>
/// <param name="LeadSec">Show the screen this long before a change starts (the viewer sees the action happen).</param>
/// <param name="TailSec">Stay on the screen this long after a change ends (time to read the result).</param>
/// <param name="HookPresenterSec">The first seconds show the presenter's face (a face holds attention), unless the screen is changing.</param>
/// <param name="MaxZoom">Largest magnification of screen pixels onto the canvas (beyond it text gets soft).</param>
/// <param name="MainMinScale">P11: the main picture may shrink to this share of the canvas width (top-anchored over its blurred copy) so the face clears the captions and the inset gets room; 1 = never.</param>
public sealed record PresetScreen(double MinHoldSec = 2.0, double PresenterAfterStaticSec = 4.0, double LeadSec = 0.6, double TailSec = 1.0,
    double HookPresenterSec = 2.0, double MaxZoom = 1.5, int PipDiameter = 360, double MainMinScale = 1.0, bool SplitAnchors = false);

/// <summary>
/// P14 demo video: only the live demo is kept (from <see cref="LeadSec"/> before the first operation to <see cref="TailSec"/> after the last).
/// A stretch without speech of at least <see cref="FastMinSec"/> plays fast (up to <see cref="MaxFactor"/>×, never shorter than <see cref="FastOutMinSec"/> on screen);
/// if the screen is being operated in it, only <see cref="FastActiveMinSec"/> or more.
/// Steps start at least <see cref="MinStepSec"/> apart (at most <see cref="MaxSteps"/>). The overview shows over the lead, the summary over the tail.
/// </summary>
public sealed record PresetDemo(double LeadSec = 4.0, double TailSec = 6.0, double FastMinSec = 3.0, double FastOutMinSec = 1.0, double MaxFactor = 8,
    double MinStepSec = 10, int MaxSteps = 8, double MinLiveGapSec = 8, double FastActiveMinSec = 10);

public sealed record PresetTelop
{
    public List<string> Types { get; init; } = ["caption", "emphasis", "headline"];
    public CaptionStyle Caption { get; init; } = new();
    /// <summary>Legacy preset field. Caption colours are now automatic when multiple speakers are identified.</summary>
    public bool SpeakerColors { get; init; }
    /// <summary>standard | variety | study | corporate. variety = Japanese variety-show look (docs/IMPLEMENTATION.md §12, §23): condensed captions
    /// with a dark halo, emphasis words in red inside captions, one big punch telop at a time with layered strokes, Q-bar headline.
    /// study = quiz/explainer look (§23): colour-filled captions with a cream stroke, question-box headline, instant entrances, and staged selected emphasis.
    /// corporate = keynote look (§23): captions on a framed dark box, keyword pill, fades instead of bounces.
    /// short = vertical-shorts look (§24, P12): a title bar from the first frame, a big opening title, big captions coloured per speaker, one punch at a time.</summary>
    public string Look { get; init; } = "standard";
    public bool IsVariety => Look == "variety";
    public bool IsStudy => Look == "study";
    public bool IsCorporate => Look == "corporate";
    public bool IsShort => Look == "short";
    /// <summary>Looks whose big punch telops (emphasis, tsukkomi, onomatopoeia) are shown one at a time (TelopExtras.OnePunchAtATime).</summary>
    public bool OnePunch => IsVariety || IsShort;
}

public sealed record PresetLoudnorm(double I = -14, double TP = -1.5);

public sealed record PresetAudio
{
    public PresetLoudnorm Loudnorm { get; init; } = new();
    public double BgmDuckDb { get; init; } = -15;
    public string Sfx { get; init; } = "none";          // none | light | heavy
    /// <summary>none | auto (beat-synced patterns pick a library track) | library track id.</summary>
    public string Bgm { get; init; } = "none";
    public double BgmDb { get; init; } = -16;
    /// <summary>Scene-matched music (BgmPlanner): level in pauses relative to the speech (LU) and the speech-over-music difference while speaking (LU, ≥ 10).</summary>
    public double BgmGapLu { get; init; } = -8;
    public double BgmSpeechLd { get; init; } = 14;
    public bool Duck { get; init; } = true;
    public double DialogueGainDb { get; init; }
}

public sealed record PresetLoop(bool Enabled = false, bool Required = false);

/// <summary>
/// Scene-change and tsukkomi pause cards. Look "pop" (default): the original card (frozen scene or panel, big yellow text, card music and a hit).
/// "pause": the variety editor's silent pause measured in docs/IMPLEMENTATION.md §25 — off-white, dark static text about the caption's size,
/// silence, deadpan wording. Max: scene-change cards in a short (non-series) edit.
/// </summary>
public sealed record PresetSceneCards(string Look = "pop", int Max = 3)
{
    public bool IsPause => Look == "pause";
}

public sealed record PresetCard(string Opening, string Tempo, string Telop, string Sound);

public sealed record PresetExample(string Title, string Url);

public sealed record Preset
{
    public required string Id { get; init; }
    public required string Version { get; init; }
    public required string Name { get; init; }
    public string Genre { get; init; } = "";
    public bool Available { get; init; } = true;
    public string? UnavailableReason { get; init; }
    public required PresetTarget Target { get; init; }
    public required PresetHook Hook { get; init; }
    public required PresetCut Cut { get; init; }
    public required PresetTelop Telop { get; init; }
    public required PresetAudio Audio { get; init; }
    public required PresetLoop Loop { get; init; }
    public PresetCard? Card { get; init; }
    public PresetSceneCards SceneCards { get; init; } = new();
    public List<PresetExample> Examples { get; init; } = [];
    public List<string> IncompatibleWith { get; init; } = [];
    public string SelectionRules { get; init; } = "";
    /// <summary>speech | switch | speed | beat | screen | pip | demo — which planner turns a candidate into an EditPlan.</summary>
    public string Planner { get; init; } = "speech";
    /// <summary>auto: follow a single face when there is one (else blurred background); blur: always blurred background.</summary>
    public string Reframe { get; init; } = "auto";
    public PresetSwitching? Switching { get; init; }
    public PresetScreen? Screen { get; init; }
    public PresetDemo? Demo { get; init; }
    /// <summary>
    /// A Shorts template (YouTube Shorts / TikTok / Instagram Reels). It can be chosen together with one other template (a second, linked job)
    /// and always renders 1080×1920 whatever the output-orientation setting, see <see cref="Apply"/>.
    /// </summary>
    public bool Short { get; init; }

    /// <summary>
    /// The options a job of this preset actually runs with. A short is always portrait, never a series, and starts on its hook:
    /// no opening / closing video, no 2–3 s pause cards (scene cards, tsukkomi cards become overlays) and no chapter recaps.
    /// </summary>
    public JobOptions Apply(JobOptions o) => !Short ? o : o with
    {
        Orientation = "portrait", Parts = null, PartMinutes = null, Opening = false, Closing = false, SceneCards = false, SpeakerIntroduction = null, ChapterRecap = false,
        Tsukkomi = o.Tsukkomi && HasTelop("tsukkomi"),
        TsukkomiStyle = o.Tsukkomi ? "telop" : o.TsukkomiStyle,
    };

    public bool HasTelop(string type) => Telop.Types.Contains(type);
    public PresetRef Ref => new(Id, Version);
}

public sealed class PresetValidationException(string message) : Exception(message);

public static class PresetStore
{
    public static IReadOnlyList<Preset> LoadDirectory(string dir)
    {
        var list = new List<Preset>();
        foreach (var f in Directory.GetFiles(dir, "P*.json").OrderBy(f => f, StringComparer.Ordinal))
        {
            var p = JsonSerializer.Deserialize<Preset>(File.ReadAllText(f), Json.Options) ?? throw new PresetValidationException($"{f}: empty");
            Validate(p, Path.GetFileName(f));
            list.Add(p);
        }
        return list;
    }

    /// <summary>Enforces the PRD §20.1 schema ranges in code.</summary>
    public static void Validate(Preset p, string source = "")
    {
        void Req(bool ok, string msg) { if (!ok) throw new PresetValidationException($"{source} {p.Id}: {msg}"); }
        Req(System.Text.RegularExpressions.Regex.IsMatch(p.Id, "^P[0-9]+$"), "id must match ^P[0-9]+$");
        Req(System.Text.RegularExpressions.Regex.IsMatch(p.Version, @"^\d+\.\d+\.\d+$"), "version must be semver");
        Req(p.Target.Aspect is "9:16" or "1:1" or "16:9", "aspect");
        Req(!p.Short || p.Target.Aspect == "9:16" && p.Target.Max <= 60, "a short must be 9:16 and at most 60 s (Shorts, TikTok and Reels alike)");
        Req(p.Target.DurationSec.Length == 2 && p.Target.Min >= 5 && p.Target.Max <= 180 && p.Target.Min < p.Target.Max, "duration_sec must be [min,max] within 5..180 (C-1)");
        Req(p.Hook.MaxSec is >= 0.5 and <= 5, "hook.max_sec 0.5..5");
        Req(p.Cut.RemoveSilenceOverSec is null || p.Cut.RemoveSilenceOverSec >= 0.2, "remove_silence_over_sec >= 0.2");
        Req(p.Cut.MinShotSec >= 0.3, "min_shot_sec >= 0.3");
        Req(p.Cut.PunchInScale is >= 1.0 and <= 1.3, "punch_in_scale 1.0..1.3");
        var c = p.Telop.Caption;
        Req(c.FontPx is >= 48 and <= 128, "caption.font_px 48..128");
        Req(p.Telop.Look is "standard" or "variety" or "study" or "corporate" or "short", "telop.look must be standard|variety|study|corporate|short");
        Req(c.MaxCharsPerLine is >= 8 and <= 16, "caption.max_chars_per_line 8..16");
        Req(c.MaxLines is 1 or 2, "caption.max_lines 1..2");
        Req(c.MaxCps is >= 3 and <= 10, "caption.max_cps 3..10");
        Req(c.MarginV >= 580, "caption.margin_v >= 580 (C-4 safe zone)");
        Req(c.MarginR >= 160, "caption.margin_r >= 160 (C-4 safe zone)");
        Req(!c.AllowOutsideSafe || c.AvoidFaces, "caption.allow_outside_safe needs caption.avoid_faces");
        Req(p.Screen is null || p.Screen.MainMinScale is >= 0.5 and <= 1, "screen.main_min_scale 0.5..1");
        Req(p.Planner is "speech" or "switch" or "speed" or "beat" or "screen" or "pip" or "demo", "planner must be speech|switch|speed|beat|screen|pip|demo");
        Req(p.Planner != "demo" || p.Demo is { LeadSec: >= 1 and <= 10, TailSec: >= 3 and <= 15, FastMinSec: >= 1.5 and <= 30, FastActiveMinSec: >= 3 and <= 60, FastOutMinSec: >= 0.5 and <= 3, MaxFactor: >= 2 and <= 32, MinStepSec: >= 5 and <= 60, MaxSteps: >= 2 and <= 12 },
            "demo planner needs demo: lead_sec 1..10, tail_sec 3..15, fast_min_sec 1.5..30, fast_out_min_sec 0.5..3, max_factor 2..32, min_step_sec 5..60, max_steps 2..12");
        Req(p.SceneCards.Look is "pop" or "pause", "scene_cards.look must be pop|pause");
        Req(p.SceneCards.Max is >= 0 and <= 3, "scene_cards.max 0..3");
        Req(p.Reframe is "auto" or "blur", "reframe must be auto|blur");
        Req(p.Audio.Sfx is "none" or "light" or "heavy", "audio.sfx must be none|light|heavy");
        Req(p.Audio.BgmDb is >= -40 and <= -6, "audio.bgm_db -40..-6");
        Req(p.Audio.BgmGapLu is >= -30 and <= 0, "audio.bgm_gap_lu -30..0");
        Req(p.Audio.BgmSpeechLd is >= 10 and <= 30, "audio.bgm_speech_ld 10..30 (≥ 10 LU: Torcoli et al. 2019)");
        Req(p.Planner != "switch" || p.Switching is { MinHoldSec: >= 1.0 and <= 4.0 }, "switch planner needs switching.min_hold_sec 1..4 (FR-SWT-02)");
        Req(p.Screen is null || p.Screen is { MinHoldSec: >= 1.0 and <= 4.0, MaxZoom: >= 1.0 and <= 3.0, PipDiameter: >= 200 and <= 540 }, "screen: min_hold_sec 1..4, max_zoom 1..3, pip_diameter 200..540");
        Req(p.Cut.SpeedUp is null || p.Cut.SpeedUp.MaxFactor is >= 1 and <= 64, "speed_up.max_factor 1..64");
        Req(p.Audio.Loudnorm.I == -14, "loudnorm.I must be -14 (C-5)");
        Req(p.Audio.Loudnorm.TP <= -1.0, "loudnorm.TP <= -1.0 (C-5)");
        var known = new HashSet<string> { "caption", "emphasis", "tsukkomi", "headline", "sfx", "counter", "ticker", "shout" };
        Req(p.Telop.Types.All(known.Contains), "unknown telop type");
        Req(!p.Telop.Types.Contains("shout") || p.Telop.IsVariety, "telop type shout needs telop.look variety (§27)");
    }
}
