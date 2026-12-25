using System.Text.Json.Serialization;

namespace VideoCreator.Models;

// ---- Project / assets (PRD §9.2) ----
public sealed record Project
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public string Language { get; init; } = "ja-JP";
    public required string Directory { get; init; }
    public List<ProjectProperNoun> ProperNouns { get; init; } = [];
    public ProjectGenerationSettings GenerationSettings { get; init; } = new();
    public ProjectWorkflowState? WorkflowState { get; init; }
    public BodyTrim? BodyTrim { get; init; }
    public List<SceneCardImage> SceneCardImages { get; init; } = [];
    /// <summary>The user's 作る / 作らない choice for video-extracted scene-card images. Null (older projects) = use them when some exist.</summary>
    public bool? MakeSceneCardImages { get; init; }
    public bool UsesSceneCardImages() => MakeSceneCardImages ?? SceneCardImages.Count > 0;
}

public sealed record ProjectWorkflowState
{
    public string Step { get; init; } = "";
    public string? JobId { get; init; }
    public string? EditPlanId { get; init; }
    public string? RenderId { get; init; }
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record ProjectGenerationSettings
{
    public bool MakeEngageImage { get; init; }
    public string EngageImageDeployment { get; init; } = "";
    public string PresetId { get; init; } = "P4";
    public List<string>? PresetIds { get; init; }
    public string Scope { get; init; } = "balanced";
    public string Bgm { get; init; } = "auto";
    /// <summary>Whether this project also chooses from the app-wide BGM (BgmTrack.Source "shared"). Missing in older projects = use them.</summary>
    public bool UseSharedBgm { get; init; } = true;
    public bool Sfx { get; init; } = true;
    public bool Tsukkomi { get; init; }
    public string TsukkomiStyle { get; init; } = "auto";
    public bool Series { get; init; }
    public string SeriesBy { get; init; } = "parts";
    public int Parts { get; init; } = 2;
    public double PartMinutes { get; init; } = 15;
    public bool Opening { get; init; } = true;
    public bool Closing { get; init; } = true;
    public bool SceneCards { get; init; }
    public bool SceneDescriptions { get; init; }
    public string ProgramName { get; init; } = "";
    public bool TodayAgenda { get; init; }
    /// <summary>「ここまでのまとめ」: a ~10 s recap card at the end of each chapter, from that chapter's speech only. Off unless the user turns it on.</summary>
    public bool ChapterRecap { get; init; }
    public SpeakerIntroduction? SpeakerIntroduction { get; init; }
    public string Orientation { get; init; } = "auto";
    /// <summary>Opt in to people-centred framing for supported landscape conversation videos.</summary>
    public bool PeopleFocus { get; init; }
    /// <summary>「音声のクリア化」: make the voice clearer (<see cref="VideoCreator.Audio.SpeechClarity"/>) before anything is generated. Off unless the user turns it on.</summary>
    public bool SpeechClarity { get; init; }
    /// <summary>The Shorts template (Preset.Short): off | with (also made, next to <see cref="PresetId"/>) | only (instead of it).</summary>
    public string Short { get; init; } = "off";
    /// <summary>How many short videos to propose (1..<see cref="VideoCreator.Selection.SelectionService.MaxShortCount"/>).</summary>
    public int ShortCount { get; init; } = 3;
    public List<string> MaskWords { get; init; } = [];
    public string AudioGapCut { get; init; } = "keep";
    public List<string> AudioGapIds { get; init; } = [];
}

public enum ProperNounType { Person, Place, Organization, Product, Other }

public sealed record ProjectProperNoun
{
    public string DisplayText { get; init; } = "";
    public string Reading { get; init; } = "";
    public List<string> Variants { get; init; } = [];
    public ProperNounType Type { get; init; }
}

/// <summary>User-assigned people, ordered from left to right in one source recording. Coordinates are fractions of its displayed frame.</summary>
public sealed record SpeakerPortrait
{
    public string Name { get; init; } = "";
    public string Title { get; init; } = "";
    public double X { get; init; }
    public double Y { get; init; }
    public double Width { get; init; } = 1;
    public double Height { get; init; } = 1;
}

/// <summary>Optional introduction clips before the body, using source pictures without repeating source dialogue.</summary>
public sealed record SpeakerIntroduction
{
    public bool Enabled { get; init; }
    public string AssetId { get; init; } = "";
    public double SourceT { get; init; }
    public double Duration { get; init; } = 4;
    public List<SpeakerPortrait> People { get; init; } = [];
}

/// <summary>
/// A project-only card image extracted from a video frame, with provenance for rights checks: either a project source
/// (<see cref="AssetId"/>, its rights confirmation) or a registered opening / closing video (<see cref="BrandPath"/>, the brand kit's confirmation).
/// </summary>
public sealed record SceneCardImage(string Path, int Width, int Height, string? AssetId, double SourceT, string? BrandPath = null);

public enum AssetRole { Main, CamA, CamB, Wide, AudioMaster, Screen }

/// <summary>Which recording plays which part. The audio source (time spine) and the picture roles are chosen separately.</summary>
public static class AssetRoles
{
    /// <summary>The audio source: the asset marked <see cref="SourceAsset.AudioRef"/> (with sound), else the one with role Main, else the first.</summary>
    public static SourceAsset? Master(IReadOnlyList<SourceAsset> assets) =>
        assets.FirstOrDefault(a => a.AudioRef && a.Media.AudioChannels > 0) ?? assets.FirstOrDefault(a => a.Role == AssetRole.Main) ?? assets.FirstOrDefault();

    /// <summary>The recording that shows the speaker for the picture-in-picture pattern: Main, then camera A, then any other camera (never a screen, wide shot or audio-only source).</summary>
    public static SourceAsset? Presenter(IReadOnlyList<SourceAsset> assets) =>
        assets.FirstOrDefault(a => a.Role == AssetRole.Main) ?? assets.FirstOrDefault(a => a.Role == AssetRole.CamA) ?? assets.FirstOrDefault(a => a.Role == AssetRole.CamB);

    public static List<SourceAsset> Screens(IReadOnlyList<SourceAsset> assets) => assets.Where(a => a.Role == AssetRole.Screen).ToList();

    /// <summary>Roles that only one asset may hold; any number of recordings can be screens.</summary>
    public static bool Exclusive(AssetRole role) => role != AssetRole.Screen;

    /// <summary>A project's assets in the order they were added, so lists, A/B labels and "first asset" fallbacks never move when one is edited.</summary>
    public static List<SourceAsset> InOrder(IEnumerable<SourceAsset> assets) =>
        assets.OrderBy(a => a.Added ?? DateTimeOffset.MinValue).ThenBy(a => a.Id, StringComparer.Ordinal).ToList();

    /// <summary>
    /// News anchors: every recording with a picture whose role shows a person (Main, camera A, camera B), Main first. Each one is a box of the split screen
    /// when no material is shown; with one anchor the pattern stays a single camera.
    /// </summary>
    public static List<SourceAsset> Anchors(IReadOnlyList<SourceAsset> assets) =>
        assets.Where(a => (a.Role is AssetRole.Main or AssetRole.CamA or AssetRole.CamB) && a.Media.Width > 0 && a.Media.Height > 0)
            .OrderBy(a => a.Role).ToList();

    /// <summary>Which transcript speaker (1-based) an anchor shows: its assigned speaker, else its place in <see cref="Anchors"/>.</summary>
    public static int AnchorSpeaker(IReadOnlyList<SourceAsset> anchors, SourceAsset a) => a.Speaker ?? anchors.ToList().FindIndex(x => x.Id == a.Id) + 1;
}

public sealed record MediaInfo
{
    public double Duration { get; init; }
    public int Width { get; init; }            // display width (rotation applied)
    public int Height { get; init; }           // display height (rotation applied)
    public int Rotation { get; init; }
    public double Fps { get; init; }
    public bool Vfr { get; init; }
    public int AudioChannels { get; init; }
    /// <summary>First audio stream: codec, sample rate (Hz) and bit rate (bit/s); 0 / "" = unknown (assets probed by older versions).</summary>
    public string AudioCodec { get; init; } = "";
    public int AudioSampleRate { get; init; }
    public long AudioBitrate { get; init; }
    public string VideoCodec { get; init; } = "";
    public string Container { get; init; } = "";
    public double Aspect => Height == 0 ? 0 : (double)Width / Height;
}

/// <summary>
/// A meeting recording (Teams / Zoom / Webex / Google Meet) used without its participant tiles: <see cref="SourceAsset.Path"/> and
/// <see cref="SourceAsset.Media"/> then describe a cropped working copy of the shared screen, and this keeps the registered file.
/// The copy has the source's timestamps and audio stream unchanged, so sync, transcript and selected scenes stay valid.
/// </summary>
public sealed record MeetingView
{
    public required string OriginalPath { get; init; }
    public required MediaInfo OriginalMedia { get; init; }
    /// <summary>The shared screen in the registered file's pixels (rotation applied).</summary>
    public required PixelRect Crop { get; init; }
    /// <summary>Share of the analysed frames that showed this layout (0..1).</summary>
    public double Coverage { get; init; }
    /// <summary>When the recording showed the shared screen (own time); outside these the crop may show other content.</summary>
    public List<Interval> Shares { get; init; } = [];
}

/// <summary>
/// A recording whose sound was repaired (<see cref="VideoCreator.Audio.AudioRepair"/>): <see cref="SourceAsset.Path"/>/<see cref="SourceAsset.Media"/> then describe the working copy
/// (the picture copied as it is, the repaired sound), and this keeps the registered file. Timestamps and duration are the source's, so sync, scenes and
/// plans stay valid; the sound itself is new, so what depends on it (transcript, loudness, laughs) is made again.
/// </summary>
public sealed record AudioRepairView
{
    public required string OriginalPath { get; init; }
    public required MediaInfo OriginalMedia { get; init; }
    /// <summary>What the check found before the repair.</summary>
    public required VideoCreator.Audio.AudioHealthReport Report { get; init; }
    public int Version { get; init; }
    public DateTimeOffset RepairedAt { get; init; }
    /// <summary>The speaker adaptation was trained, passed its held-out check and was used (otherwise the released Sidon is used as it is).</summary>
    public bool AdapterUsed { get; init; }
    /// <summary>Gaps still silent after the repair and its check (listen to them): "m:ss" and length.</summary>
    public List<string> Review { get; init; } = [];
    /// <summary>Stretches whose sound is estimated (the filled gaps, fades included) and the <see cref="Review"/> gaps, with their times (recording time,
    /// seconds), so the edit can cut them out on request.</summary>
    public List<AudioGap> Gaps { get; init; } = [];
    /// <summary>How many of <see cref="Gaps"/> were filled with estimated sound.</summary>
    public int Filled { get; init; }
    /// <summary>The damaged sound was repaired (false = only the channels were matched, <see cref="Balance"/>).</summary>
    public bool SoundRepaired { get; init; } = true;
    /// <summary>The two channels were matched with this correction (null = not matched).</summary>
    public VideoCreator.Audio.ChannelBalanceReport? Balance { get; init; }
    /// <summary>The voice was made clearer (<see cref="VideoCreator.Audio.SpeechClarity"/>) after the repair and the matching (null = not done).</summary>
    public VideoCreator.Audio.SpeechClarityReport? Clarity { get; init; }
    /// <summary>The working copy's folder inside the file's cache folder: what was done, with its versions.</summary>
    [JsonIgnore] public string Folder => VideoCreator.Audio.AudioRepair.Folder(SoundRepaired ? Version : null, Balance?.Version, Clarity?.Version);
}

/// <summary>A gap whose sound is estimated or still missing after the repair (own time of the recording; channel 0 = left / mono).</summary>
public sealed record AudioGap(int Channel, double T0, double T1)
{
    public string Id(string assetId) => $"{assetId}:{(long)Math.Round(T0 * 1000, MidpointRounding.AwayFromZero)}";
}

public sealed record SourceAsset
{
    public required string Id { get; init; }
    public required string ProjectId { get; init; }
    public required string Path { get; init; }
    public required string Sha256 { get; init; }
    public required MediaInfo Media { get; init; }
    public AssetRole Role { get; init; } = AssetRole.Main;
    /// <summary>When the asset was first added to its project (null for assets added before this was recorded); fixes its place in the list.</summary>
    public DateTimeOffset? Added { get; init; }
    /// <summary>
    /// This asset's audio is the dialogue master (transcript and time spine), independent of <see cref="Role"/>: the video of such an asset is used as
    /// its role says. Several recordings can show the scene while only the one with the clearest sound is chosen as the audio source.
    /// </summary>
    public bool AudioRef { get; init; }
    /// <summary>Screen intervals chosen automatically from the recording's activity (own time), used while <see cref="PipScenes"/> is empty.</summary>
    public List<Interval> AutoPipScenes { get; init; } = [];
    /// <summary>The scenes a background-first PiP may show: the user's selection, else the automatic one.</summary>
    public IReadOnlyList<Interval> EffectiveScenes => PipScenes.Count > 0 ? PipScenes : AutoPipScenes;
    /// <summary>Which speaker this camera shows (1-based, order of first appearance in the transcript). Null = wide / no single speaker.</summary>
    public int? Speaker { get; init; }
    /// <summary>Seconds such that cameraTime = masterTime + SyncOffset + SyncDriftPpm·1e-6·masterTime (audio alignment, metadata or manual).</summary>
    public double SyncOffset { get; init; }
    public double? SyncConfidence { get; init; }
    /// <summary>Clock-rate difference to the master (parts per million); 0 = none measured.</summary>
    public double SyncDriftPpm { get; init; }
    /// <summary>audio | metadata | manual | none. Null = aligned by an older version (single window) → aligned again.</summary>
    public string? SyncMethod { get; init; }
    /// <summary>Median disagreement of the measurement windows with the fit (ms) and how many windows agreed.</summary>
    public double? SyncResidualMs { get; init; }
    public string? SyncWindows { get; init; }
    /// <summary>
    /// Measured delay over master time for a recording whose delay is not a straight line (a meeting recording's network audio: the jitter buffer
    /// shifts it by tenths of a second). Non-empty only for <see cref="SyncMethod"/> "audio-map"; it then replaces SyncOffset/SyncDriftPpm.
    /// </summary>
    public List<SyncAnchor> SyncMap { get; init; } = [];
    /// <summary>User-approved screen intervals in this asset's own time. Empty means no scene is eligible for background-first PiP.</summary>
    public List<Interval> PipScenes { get; init; } = [];
    /// <summary>Where the shared content sits inside the selected scenes (meeting chrome, black bars and participant tiles excluded). Null = whole frame.</summary>
    public PixelRect? PipContent { get; init; }
    /// <summary>Screen assets: the slides shown in the recording, supplied by the user (optional).</summary>
    public SlideDeck? Deck { get; init; }
    /// <summary>Where the recording shows a slide of <see cref="Deck"/> (this asset's own time); empty without a deck.</summary>
    public List<SlideSpan> SlideSpans { get; init; } = [];
    public List<string> Warnings { get; init; } = [];
    /// <summary>A Teams / Zoom / Webex / Google Meet recording: participant faces and icons beside the shared screen are removed unless <see cref="KeepParticipants"/>.</summary>
    public bool MeetingRecording { get; init; }
    /// <summary>Meeting recordings only: use the whole frame, participant tiles included (default false = only the shared screen).</summary>
    public bool KeepParticipants { get; init; }
    /// <summary>Set while <see cref="Path"/>/<see cref="Media"/> are the participant-free working copy of a meeting recording.</summary>
    public MeetingView? MeetingView { get; init; }
    /// <summary>The result of the sound check made when the file was registered (null = not checked yet): damaged samples and gaps, repaired when a video is made.</summary>
    public VideoCreator.Audio.AudioHealthReport? AudioHealth { get; init; }
    /// <summary>Set while <see cref="Path"/>/<see cref="Media"/> are the working copy with the repaired sound.</summary>
    public AudioRepairView? AudioRepair { get; init; }
    /// <summary>The registered file (the original, also while a meeting recording or a repaired copy is used instead).</summary>
    [JsonIgnore] public string OriginalPath => AudioRepair?.OriginalPath ?? MeetingView?.OriginalPath ?? Path;
    /// <summary>Identifies the picture and sound of <see cref="Path"/>: the file hash, plus the crop or the repair while a working copy is used.</summary>
    [JsonIgnore] public string ContentKey => ViewFolder.Length == 0 ? Sha256 : $"{Sha256}|{ViewFolder}";
    /// <summary>Sub-folder for analysis of a working copy inside the file's cache folder ("" for the registered file).</summary>
    [JsonIgnore] public string ViewFolder => MeetingView is { Crop: var c } ? $"meeting-{c.X}_{c.Y}_{c.W}_{c.H}" : AudioRepair is { } r ? r.Folder : "";
    /// <summary>This asset as registered (the meeting crop and the sound repair undone).</summary>
    public SourceAsset Registered() => MeetingView is { } v ? this with { Path = v.OriginalPath, Media = v.OriginalMedia, MeetingView = null, PipContent = null }
        : AudioRepair is { } r ? this with { Path = r.OriginalPath, Media = r.OriginalMedia, AudioRepair = null } : this;

    /// <summary>This asset's own time for master time <paramref name="masterT"/> (identity for the master itself).</summary>
    public double CameraTime(double masterT, string masterId) => Id == masterId ? masterT : masterT + (SyncMap.Count > 0 ? MapDelay(masterT) : SyncOffset + SyncDriftPpm * 1e-6 * masterT);

    /// <summary>Master times inside (<paramref name="t0"/>, <paramref name="t1"/>) where the mapped delay jumps by more than <paramref name="minJump"/>: a constant-offset piece must not span them.</summary>
    public IEnumerable<double> SyncJumps(double t0, double t1, double minJump = 1 / 30.0)
    {
        for (int i = 1; i < SyncMap.Count; i++)
        {
            double m = (SyncMap[i - 1].T + SyncMap[i].T) / 2;
            if (m > t0 && m < t1 && Math.Abs(SyncMap[i].D - SyncMap[i - 1].D) > minJump) yield return m;
        }
    }

    double MapDelay(double t)
    {
        if (t <= SyncMap[0].T) return SyncMap[0].D;
        if (t >= SyncMap[^1].T) return SyncMap[^1].D;
        int lo = 0, hi = SyncMap.Count - 1;
        while (hi - lo > 1) { int m = (lo + hi) / 2; if (SyncMap[m].T <= t) lo = m; else hi = m; }
        var (a, b) = (SyncMap[lo], SyncMap[hi]);
        // a delay jump is a step at the midpoint between anchors; a slow change is interpolated
        if (Math.Abs(b.D - a.D) > 1 / 30.0) return t < (a.T + b.T) / 2 ? a.D : b.D;
        return a.D + (b.D - a.D) * (t - a.T) / (b.T - a.T);
    }
}

/// <summary>At master time <see cref="T"/> the other recording is <see cref="D"/> seconds later (cameraTime = T + D).</summary>
public sealed record SyncAnchor(double T, double D);

/// <summary>A rectangle in source pixels (display orientation).</summary>
public sealed record PixelRect(int X, int Y, int W, int H);

/// <summary>One page of a slide deck rendered at full resolution (1-based slide number). <see cref="Step"/> &gt; 0: the page after click build
/// Step-1 of its animations (1 = before the first click); 0 = the page without click builds.</summary>
public sealed record SlideImage(int Number, string Path, int Width, int Height, int Step = 0);

/// <summary>
/// The original slides shown in a screen recording (a PowerPoint file rendered to images, or images exported from it). Where the recording
/// shows one of these slides, the PiP shows the sharp image instead of the compressed video frame.
/// </summary>
public sealed record SlideDeck
{
    public required string Path { get; init; }
    public required string Sha256 { get; init; }
    /// <summary>powerpoint (rendered here from .pptx) | libreoffice (rendered here without PowerPoint) | images (a .zip of exported pages).</summary>
    public required string Source { get; init; }
    public List<SlideImage> Slides { get; init; } = [];
}

/// <summary>The recording shows slide <see cref="Number"/> (build <see cref="Step"/>, see <see cref="SlideImage.Step"/>) from <see cref="T0"/> to
/// <see cref="T1"/> (the screen asset's own time); <see cref="Score"/> = image correlation.</summary>
public sealed record SlideSpan(double T0, double T1, int Number, double Score, int Step = 0);

public sealed record BgmTrack
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Path { get; init; }
    public double Bpm { get; init; }
    public double Phase { get; init; }
    /// <summary>library (synthesised) | user (one project's, ProjectId set) | shared (registered for the whole app, store parent PipelineRunner.SharedBgmParent).</summary>
    public string Source { get; init; } = "library";
    public string? ProjectId { get; init; }
    public bool RightsConfirmed { get; init; }
    /// <summary>Measured at registration (Audio.BgmAnalyzer); null for tracks registered before the analysis existed (made on first use).</summary>
    public BgmAnalysis? Analysis { get; init; }
}

/// <summary>What a BGM track measures as (Audio.BgmAnalyzer): loudness per ITU-R BS.1770 (FFmpeg ebur128) and the audio features its energy is judged from.</summary>
public sealed record BgmAnalysis
{
    public int Version { get; init; }
    public double Duration { get; init; }
    /// <summary>Integrated loudness (LUFS) and loudness range (LU) of the playable part.</summary>
    public double Lufs { get; init; }
    public double Lra { get; init; }
    /// <summary>The playable part: leading / trailing silence and fade tails are skipped, and loops repeat only [Start, End).</summary>
    public double Start { get; init; }
    public double End { get; init; }
    /// <summary>Short-term (3 s) loudness every <see cref="ProfileStep"/> seconds of the file, LUFS (value i = window ending at i·step).</summary>
    public List<double> ShortTerm { get; init; } = [];
    public double ProfileStep { get; init; } = 0.5;
    public double Bpm { get; init; }
    /// <summary>Note attacks per second (peaks of the log-spectral flux, Dixon 2006).</summary>
    public double OnsetRate { get; init; }
    /// <summary>Mean spectral centroid (Hz, ≤ 8 kHz analysis band): a brightness measure.</summary>
    public double Brightness { get; init; }
    /// <summary>0 (calm) .. 1 (energetic) from tempo, attack rate and brightness on fixed scales (Audio.BgmAnalyzer.Energy).</summary>
    public double Energy { get; init; }
}

public sealed record FaceBox(double X, double Y, double W, double H, double Score)
{
    public double Cx => X + W / 2;
    public double Cy => Y + H / 2;
}

public sealed record FaceSample(double T, List<FaceBox> Boxes);
public sealed record TelopFaceSource(MediaInfo Media, List<FaceSample> Samples);

public sealed record RightsConfirmation
{
    public required string Id { get; init; }
    public required string ProjectId { get; init; }
    public required string AssetId { get; init; }
    public string ConfirmedBy { get; init; } = Environment.UserName;
    public DateTimeOffset ConfirmedAt { get; init; } = DateTimeOffset.UtcNow;
    public string StatementVersion { get; init; } = RightsStatement.Version;
}

public static class RightsStatement
{
    public const string Version = "1.0";
    public const string Text = "この素材の著作権・肖像権などの権利を自分が持っている、または権利者から利用の許諾を得ています。";
}

// ---- Transcript (FR-ASR) ----
public sealed record Word(string Id, double T0, double T1, string Text, int Speaker, double Conf = 1);

public sealed record Sentence(int Index, double T0, double T1, string Text, int Speaker, int FirstWord, int LastWord);

/// <summary>A proper noun the recogniser misheard (<see cref="Heard"/>, e.g. 「おーぱす」) and its spelling confirmed by a web page (<see cref="Text"/> 「Opus」, <see cref="SourceUrl"/>).</summary>
public sealed record TermFix(string Heard, string Text, string SourceUrl, string SourceTitle = "");

public sealed record Transcript
{
    public required string Provider { get; init; }
    public string ModelVersion { get; init; } = "";
    public string Language { get; init; } = "ja-JP";
    public double Duration { get; init; }
    public List<Word> Words { get; init; } = [];
    public List<Sentence> Sentences { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool StereoSpeakersChecked { get; init; }
    /// <summary>The spellings already applied to <see cref="Words"/> by the proper-noun search; null = not searched yet (an empty list = searched, nothing to fix).</summary>
    public List<TermFix>? Terms { get; init; }
    public string FullText => VideoLanguages.JoinWords(Sentences.Select(s => s.Text), Language);
}

// ---- Signals (FR-SIG) ----
public sealed record Interval(double T0, double T1)
{
    public double Length => T1 - T0;
}

/// <summary>Non-destructive body boundaries in the main video's own time, snapshotted into each job.</summary>
public sealed record BodyTrim(string AssetId, double Start, double End, string Mode = "manual");

public sealed record SignalEvent(double T, string Kind, double Strength);

public sealed record SignalSet
{
    public List<double> Shots { get; init; } = [];            // shot boundary times
    public List<double> Loudness100Ms { get; init; } = [];    // dBFS per 100 ms window
    public List<Interval> Silences { get; init; } = [];
    public List<SignalEvent> Events { get; init; } = [];      // loudness peaks etc.
    public double MedianLoudness { get; init; }
    public List<Interval> Blacks { get; init; } = [];         // black frames (fade-outs / dip-to-black transitions)
}

// ---- Candidates (FR-SEL) ----
public sealed record Scores
{
    public int Hook { get; init; }
    public int Standalone { get; init; }
    public int Payoff { get; init; }
    public int Emotion { get; init; }
    public double Signal { get; init; }
    public double Final { get; init; }
    public double LlmAverage => (Hook + Standalone + Payoff + Emotion) / 4.0;
}

public sealed record Candidate
{
    public required string Id { get; init; }
    public int Rank { get; init; }
    public required List<Interval> Segments { get; init; }
    public string HookText { get; init; } = "";
    public string Headline { get; init; } = "";
    public List<string> EmphasisWords { get; init; } = [];
    public string Reason { get; init; } = "";
    public Scores Scores { get; init; } = new();
    public string Source { get; init; } = "llm";       // llm | fallback
    public List<string> Notes { get; init; } = [];     // validator adjustments, warnings
    public string? EditPlanId { get; init; }
    public string? PreviewRenderId { get; init; }
    /// <summary>The user's approval, bound to the edit plan as it was when approved; any later edit makes it stale.</summary>
    public CandidateApproval? Approval { get; init; }
    /// <summary>Set when this candidate is one part of a 前編/後編 series (JobOptions.PartMinutes).</summary>
    public SeriesInfo? Series { get; init; }
    public double TotalDuration => Segments.Sum(s => s.Length);
}

/// <summary>Who approved a candidate, when, and the <see cref="EditPlanFingerprint"/> of the plan they saw.</summary>
public sealed record CandidateApproval(DateTimeOffset At, string By, string PlanHash);

public static class EditPlanFingerprint
{
    /// <summary>SHA-256 of the plan's canonical JSON: every edit (telops, cuts, BGM, inserts…) changes it.
    /// The JSON is hashed as it is written, so a plan of several MB is never held as a string or byte array.</summary>
    public static string Of(EditPlan plan)
    {
        using var sink = new HashingStream();
        System.Text.Json.JsonSerializer.Serialize(sink, plan with { QaApprovals = null, RepairLeft = null }, Json.Options);
        return Convert.ToHexString(sink.Hash());
    }

    /// <summary>A write-only stream that feeds everything written to it into SHA-256.</summary>
    sealed class HashingStream : Stream
    {
        readonly System.Security.Cryptography.IncrementalHash _hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        public byte[] Hash() => _hash.GetHashAndReset();
        public override void Write(ReadOnlySpan<byte> buffer) => _hash.AppendData(buffer);
        public override void Write(byte[] buffer, int offset, int count) => _hash.AppendData(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) { _hash.AppendData(buffer.Span); return ValueTask.CompletedTask; }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) _hash.Dispose(); base.Dispose(disposing); }
    }
}

// ---- Series (前編/後編): a long source edited into consecutive parts of a user-chosen length ----
/// <summary>A chapter on the part's OUTPUT timeline (seconds).</summary>
public sealed record SeriesChapter(double Start, string Title);

public sealed record SeriesInfo
{
    public int Part { get; init; }                 // 1-based
    public int Parts { get; init; }
    public required string Label { get; init; }    // 前編 / 中編 / 後編 / 第n話
    /// <summary>Labels of every part in order (structural text, used by the H-07 grounding check).</summary>
    public List<string> Labels { get; init; } = [];
    public string SeriesTitle { get; init; } = "";
    public double TargetSec { get; init; }
    /// <summary>Set when the user chose the number of parts (TargetSec is then the balanced length).</summary>
    public int? RequestedParts { get; init; }
    public double MinSec { get; init; }
    public double MaxSec { get; init; }
    /// <summary>Source range (master time) of this part's main body; bodies of consecutive parts tile the source.</summary>
    public required Interval Body { get; init; }
    public List<SeriesChapter> Chapters { get; init; } = [];
    /// <summary>Why the split before / after this part was placed where it is.</summary>
    public string Boundary { get; init; } = "";
}

// ---- EditPlan (PRD §9.3) ----
public sealed record TrackPoint(double T, double X);

public sealed record ReframeKey(double T, double X, double Y, double Zoom);

public sealed record ReframeSpec
{
    public string Mode { get; init; } = "blur_bg";   // blur_bg | fit | face | screen
    public int FgOffsetY { get; init; } = -120;
    /// <summary>face / screen mode: crop window (source pixels), left edge over clip time (seconds after the clip start).</summary>
    public List<TrackPoint>? Track { get; init; }
    /// <summary>Face framing on a landscape canvas: source-pixel crop origin and magnification over clip time.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ReframeKey>? Motion { get; init; }
    public int CropW { get; init; }
    public int CropH { get; init; }
    public int CropY { get; init; }
    /// <summary>screen mode: crop top edge over clip time (null = <see cref="CropY"/>). CropW = 0 shows the whole screen fitted to the box.</summary>
    public List<TrackPoint>? TrackY { get; init; }
    /// <summary>screen mode: the band of the canvas (full-size pixels) the screen is shown in; the rest is its blurred, dimmed copy.</summary>
    public int BoxY { get; init; }
    public int BoxH { get; init; }
    /// <summary>screen mode: a still slide image shown in the box instead of the recording.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string? Image { get; init; }
    /// <summary>screen mode, final render only (never stored): the clip already cropped and super-resolved to the box size, starting at the clip's SrcIn.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string? Video { get; init; }
    /// <summary>blur_bg mode: the sharp picture's width as a share of the canvas (0 or 1 = full width); below 1 it is centred horizontally with its top at FgOffsetY (canvas pixels).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public double FgScale { get; init; }

    /// <summary>
    /// Whole-frame framing of a source on a canvas. Portrait (AT-11): a vertical source passes through, anything wider sits on its blurred copy,
    /// raised for the captions. Landscape: a source of (nearly) the canvas shape fills it, any other shape is centred whole on its blurred copy.
    /// </summary>
    public static ReframeSpec Default(MediaInfo media, Canvas? canvas = null) => canvas is { IsLandscape: true } c
        ? new() { Mode = media.Height > 0 && Math.Abs(Math.Log(media.Aspect / c.Aspect)) < 0.05 ? "fit" : "blur_bg", FgOffsetY = 0 }
        : new() { Mode = media.Aspect < 0.9 ? "fit" : "blur_bg" };
}

/// <summary>A synchronised inset. Existing plans default to a circular presenter; rectangular insets show the whole screen.</summary>
public sealed record PipSpec
{
    public required string AssetId { get; init; }
    /// <summary>Start in the PiP asset's own time; it runs as long as the clip, at the clip's speed.</summary>
    public double SrcIn { get; init; }
    /// <summary>Null (legacy) = circle; rectangle = whole-screen inset.</summary>
    public string? Shape { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int Width { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int Height { get; init; }
    /// <summary>Square crop in the PiP asset (source pixels), usually around the face.</summary>
    public int CropX { get; init; }
    public int CropY { get; init; }
    public int CropS { get; init; }
    /// <summary>Rectangle insets: the shared-content box in the source (source pixels, with <see cref="CropX"/>/<see cref="CropY"/>); 0 = the whole frame.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int CropW { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int CropH { get; init; }
    /// <summary>Rectangle insets: a still slide image shown instead of the recording (the original of what the recording shows at this time).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string? Image { get; init; }
    /// <summary>Final render only (never stored): this piece already cropped and super-resolved to the box size, starting at <see cref="SrcIn"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string? Video { get; init; }
    /// <summary>Position (top-left of the ring) and inner diameter on the full-size canvas; <see cref="Border"/> = white ring width.</summary>
    public int X { get; init; }
    public int Y { get; init; }
    public int D { get; init; }
    public int Border { get; init; } = 8;
    /// <summary>tl | tr | bl | br — chosen to cover the least on-screen activity.</summary>
    public string Corner { get; init; } = "br";
    /// <summary>
    /// Circle insets only: a second wipe of the same recording at the same time (two or three people on the presenter camera, one per wipe, left to right;
    /// a third person's wipe is this one's <see cref="Second"/>'s <see cref="Second"/>). Only its crop, position, diameter, ring and corner are used; asset and time are this inset's.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PipSpec? Second { get; init; }

    /// <summary>This inset followed by its chained <see cref="Second"/> wipes, left to right.</summary>
    public IReadOnlyList<PipSpec> Wipes()
    {
        var list = new List<PipSpec>();
        for (var w = this; w != null && list.Count < 8; w = w.Second) list.Add(w);
        return list;
    }
}

public sealed record Clip
{
    public required string ClipId { get; init; }
    public required string AssetId { get; init; }
    /// <summary>Range in the VIDEO asset's own time.</summary>
    public double SrcIn { get; init; }
    public double SrcOut { get; init; }
    /// <summary>Start in MASTER time (transcript/audio). Null = same as SrcIn (single source).</summary>
    public double? AudioIn { get; init; }
    public double Speed { get; init; } = 1.0;
    public ReframeSpec Reframe { get; init; } = new();
    /// <summary>Optional inset of a second asset (screen layout: the presenter over the screen recording).</summary>
    public PipSpec? Pip { get; init; }
    /// <summary>
    /// Split screen (news pattern with several anchors): every camera in its own box (Shape "panel", cover-cropped by CropX/CropY/CropW/CropH),
    /// over a dimmed copy of this clip's own camera (the current speaker); the speaker's box has <see cref="PipSpec.Border"/> &gt; 0. Null = no split.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<PipSpec>? Panels { get; init; }
    public double Zoom { get; init; } = 1.0;
    public string TransitionIn { get; init; } = "cut";
    public string Role { get; init; } = "body";      // body | teaser | reaction | wide | recap | next (series)
    /// <summary>> 0: this clip is entered with a video cross-fade of that many seconds (scene changes only, FR-SWT-05). Audio stays a hard cut; the previous clip's video is extended by the same amount, so the duration is unchanged.</summary>
    public double TransitionSec { get; init; }
    public double MasterIn => AudioIn ?? SrcIn;
    public double MasterOut => MasterIn + (SrcOut - SrcIn);
    /// <summary>Length on the OUTPUT timeline.</summary>
    public double Length => (SrcOut - SrcIn) / Speed;
}
public enum TelopType { Caption, Emphasis, Tsukkomi, Headline, Hook, Sfx, Counter }

public sealed record Telop
{
    public required string Id { get; init; }
    public TelopType Type { get; init; }
    public double Start { get; init; }
    public double End { get; init; }
    public required string Text { get; init; }
    public string Style { get; init; } = "Caption";
    public string? Animation { get; init; }
    public List<string> SourceWordIds { get; init; } = [];
    public Interval? SummarySource { get; init; }
    public bool Approved { get; init; } = true;
    public bool Enabled { get; init; } = true;
    public int? Speaker { get; init; }
    /// <summary>Text colour chosen in review ("#RRGGBB"); null = the style's (or speaker's) colour.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Color { get; init; }
}

/// <summary>
/// A stretch of the body removed in review (MASTER time, inside <see cref="EditPlan.BodyRange"/>). Source "user" = deleted by hand, "ai" = an accepted suggestion
/// (<see cref="Reason"/> keeps why). The plan is rebuilt without it, so captions, music and chapters follow.
/// </summary>
public sealed record PlanCut(string Id, double T0, double T1, string Source = "user", string? Reason = null);

/// <summary>
/// A scene switch (「切り替え」) placed in review: a scene card played where the content from MASTER time <see cref="T"/> on starts. Source "user" = placed by hand
/// (or a moved automatic switch), "cue" = a detected topic-change phrase such as 「さて、次に」, "ai" = an accepted AI suggestion; <see cref="Reason"/> keeps why.
/// The card itself is the insert with the same <see cref="Id"/>; master time lets it survive rebuilds (deleted ranges, ±1 sentence).
/// </summary>
public sealed record PlanSwitch(string Id, double T, string Source = "user", string? Reason = null);

public sealed record SfxEvent(string Kind, double T, double GainDb = 0);

public sealed record AudioSpec
{
    /// <summary>Asset whose audio is the dialogue master (also the transcript timeline).</summary>
    public required string Master { get; init; }
    public string? Bgm { get; init; }                // BgmTrack id, null = none
    public double BgmGainDb { get; init; } = -16;
    public bool Duck { get; init; } = true;
    public double DialogueGainDb { get; init; }
    /// <summary>Seconds into the BGM where the first beat of the output falls (beat-synced patterns).</summary>
    public double BgmPhase { get; init; }
    public bool SfxEnabled { get; init; } = true;
    public List<SfxEvent> Sfx { get; init; } = [];
    public List<Interval> BgmMutes { get; init; } = [];
    /// <summary>伏せ字: dialogue is silenced and a 1 kHz tone plays inside these spans (body timeline; shifted past inserts by Renderer.FinalAudio).</summary>
    public List<Interval> Bleeps { get; init; } = [];
    public double TargetLufs { get; init; } = -14;
    public double TruePeak { get; init; } = -1.5;
    public double Lra { get; init; } = 11;

    /// <summary>
    /// Scene-by-scene music (Planning.BgmPlanner). Empty = an older plan: one track (<see cref="Bgm"/>) under a sidechain compressor.
    /// When set, <see cref="Bgm"/> only says whether music is on (null = off) and which track the plan started with.
    /// </summary>
    public List<BgmCue> BgmCues { get; init; } = [];
    /// <summary>scene (tracks chosen per scene from a pool) | single (one track chosen by the user or the pattern) | beat (beat-synced, one track).</summary>
    public string? BgmMode { get; init; }
    /// <summary>Where the music is lowered under speech (body timeline), from the ASR word times.</summary>
    public List<DuckSpan> DuckSpans { get; init; } = [];
    /// <summary>Music level where nobody speaks, relative to the speech loudness (LU, ≤ 0).</summary>
    public double BgmGapLu { get; init; } = -8;
    /// <summary>Target loudness difference speech − music while speaking (LU). Research floor 10 LU (Torcoli et al., JAES 2019).</summary>
    public double BgmSpeechLd { get; init; } = 14;
    /// <summary>Loudness of the edited dialogue (LUFS): estimated when planning; the renderer measures the edited dialogue and uses that.</summary>
    public double? SpeechLufs { get; init; }
    /// <summary>Rate (Hz) the renderer mixes at: set for each final render from the source (Renderer.FinalAudioFormat), never stored in the plan.</summary>
    [JsonIgnore] public int SampleRate { get; init; } = 48000;
}

/// <summary>
/// One scene's music (body timeline). The track plays from <see cref="Offset"/> seconds into its playable part [<see cref="In"/>, <see cref="Out"/>), looping
/// inside it; its level in pauses is SpeechLufs + BgmGapLu + TrimDb (the track's own loudness <see cref="TrackLufs"/> is compensated).
/// </summary>
public sealed record BgmCue
{
    public required string Id { get; init; }
    public double T0 { get; init; }
    public double T1 { get; init; }
    /// <summary>BgmTrack id; null = no music in this scene.</summary>
    public string? Track { get; init; }
    public double In { get; init; }
    public double Out { get; init; }
    public double Offset { get; init; }
    public double TrackLufs { get; init; } = -16;
    public double TrimDb { get; init; }
    /// <summary>True while the track is the automatic choice; a user's choice is kept when the plan is rebuilt.</summary>
    public bool Auto { get; init; } = true;
    public double SceneEnergy { get; init; }
    public double TrackEnergy { get; init; }
    public string Scene { get; init; } = "";
    public string Reason { get; init; } = "";
}

/// <summary>
/// Speech where the music is lowered (body timeline). <see cref="LocalDb"/> = this stretch's speech level relative to the whole edit (quieter speech is ducked deeper);
/// <see cref="Db"/> = the attenuation applied (BgmPlanner.Recompute: target gap, local level, and loud passages of the track under it).
/// </summary>
public sealed record DuckSpan(double T0, double T1, double LocalDb, double Db);
public sealed record EditRecord(DateTimeOffset At, string Op, string Target, string? From, string? To);

public sealed record Provenance
{
    public string? JobId { get; init; }
    public string? CandidateId { get; init; }
    public string? LlmModel { get; init; }
    public string? PromptVersion { get; init; }
    public List<EditRecord> Edits { get; init; } = [];
}

public sealed record Canvas(int Width = 1080, int Height = 1920, int Fps = 30)
{
    public static readonly string[] Orientations = ["auto", "portrait", "landscape"];
    [System.Text.Json.Serialization.JsonIgnore] public bool IsLandscape => Width > Height;
    [System.Text.Json.Serialization.JsonIgnore] public double Aspect => (double)Width / Height;
    public static Canvas Landscape(int fps = 30) => new(1920, 1080, fps);
    /// <summary>
    /// The output canvas: "auto" follows the master's shape (wider than tall → 1920×1080, otherwise 1080×1920);
    /// "portrait" / "landscape" force it (e.g. a 9:16 short from landscape footage).
    /// </summary>
    public static Canvas For(double width, double height, string? orientation = "auto", int fps = 30) => orientation switch
    {
        "portrait" => new(Fps: fps),
        "landscape" => Landscape(fps),
        _ => width > height * 1.05 ? Landscape(fps) : new(Fps: fps),
    };
}

public sealed record PresetRef(string Id, string Version);

public sealed record EditPlan
{
    public string SchemaVersion { get; init; } = "1.0";
    public string Language { get; init; } = "ja-JP";
    public required string EditplanId { get; init; }
    public required string ProjectId { get; init; }
    public required PresetRef Preset { get; init; }
    public Canvas Canvas { get; init; } = new();
    public List<Clip> Timeline { get; init; } = [];
    public List<Telop> Telops { get; init; } = [];
    /// <summary>Speaker IDs in palette order, retained when rendering only part of the plan. Null for older plans.</summary>
    public List<int>? CaptionSpeakers { get; init; }
    /// <summary>Source-coordinate face evidence for placement at render time. Null on legacy plans; regenerate to enable face avoidance.</summary>
    public Dictionary<string, TelopFaceSource>? TelopFaces { get; init; }
    public required AudioSpec Audio { get; init; }
    public Provenance Provenance { get; init; } = new();
    public SeriesInfo? Series { get; init; }
    public Interval? BodyRange { get; init; }
    /// <summary>Seconds of <see cref="BodyRange"/> cut out on request (stretches where the recording dropped out); the body is that much shorter than its range.</summary>
    public double BodyCutSeconds { get; init; }
    /// <summary>Ranges deleted in review (master time); counted in <see cref="BodyCutSeconds"/>. Null = none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<PlanCut>? Cuts { get; init; }
    /// <summary>Scene switches placed or moved in review (see <see cref="PlanSwitch"/>); each has its card in <see cref="Inserts"/>. Null = none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<PlanSwitch>? Switches { get; init; }
    /// <summary>Opening / closing videos and scene-change cards placed between timeline clips. Telops, SFX and chapters stay on the BODY timeline; see Planning.InsertMap.</summary>
    public List<Insert> Inserts { get; init; } = [];
    /// <summary>Review acknowledgements, excluded from the rendered-content fingerprint.</summary>
    public List<QaCheckApproval>? QaApprovals { get; init; }
    /// <summary>What the last 「Copilotで自動修復」 tried and could not fix, valid only while the plan is the one it left (<see cref="QaRepairLeft.PlanHash"/>);
    /// excluded from the fingerprint. Null = none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public QaRepairLeft? RepairLeft { get; init; }
    /// <summary>News pattern: the fixed lower ticker with related items found by web search (each with its source and retrieval time). Null = no ticker.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public NewsTicker? Ticker { get; init; }
    /// <summary>Continuous scene descriptions, with chapter starts on the body timeline. Null = feature off (including legacy plans).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<SeriesChapter>? SceneDescriptions { get; init; }
    /// <summary>Program name at the right end of the scene-description strip (masked). Null = none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProgramName { get; init; }
    /// <summary>All scene topics in playback order, shown after the opening. Null = feature off.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<SeriesChapter>? TodayAgenda { get; init; }
    /// <summary>Registered proper nouns of the project (display text and variants): captions, line wraps and staged reveals never cut inside one. Null = none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? ProperNouns { get; init; }
    /// <summary>Meeting recordings planned on their participant-free copy: asset id → the crop ("meeting-x_y_w_h", "" = whole frame). Rendering refuses a plan whose sources were changed since.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? SourceViews { get; init; }
    /// <summary>Length of the edited body (the timeline) — what the preset's duration range applies to.</summary>
    public double Duration => Timeline.Sum(c => c.Length);
    /// <summary>Length of the rendered file: body + enabled inserts.</summary>
    public double TotalDuration => Duration + Inserts.Where(i => i.Enabled).Sum(i => i.Duration);
    /// <summary>Demo template: steps, fast-forward stretches, operation frames, overview and summary windows (all on the BODY timeline). Null = not a demo edit.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DemoInfo? Demo { get; init; }
}

public sealed record DemoStep(int Number, double Start, double End, string Title);

/// <summary>A stretch of the body played fast; the badge shows <see cref="Factor"/>.</summary>
public sealed record DemoFast(double Start, double End, double Factor);

/// <summary>The operation frame: a rectangle (canvas pixels) around where the screen is being operated, shown from <see cref="Start"/> to <see cref="End"/>.</summary>
public sealed record DemoFrame(double Start, double End, int X, int Y, int W, int H);

public sealed record DemoInfo
{
    public string Title { get; init; } = "";
    public List<DemoStep> Steps { get; init; } = [];
    public List<DemoFast> Fast { get; init; } = [];
    public List<DemoFrame> Frames { get; init; } = [];
    /// <summary>The overview (steps to come) covers the body from 0 to this time.</summary>
    public double OverviewEnd { get; init; }
    /// <summary>The summary (the steps done) covers the body from this time to its end.</summary>
    public double SummaryStart { get; init; }
}

/// <summary>
/// The fixed news ticker (lower band) of one edit. Items come from a web search on the topics of the selected speech: an item is kept only with a
/// source URL the search actually returned, and it is shown with that source and the time of retrieval. AI-found items start unapproved (H-08).
/// </summary>
public sealed record NewsTicker
{
    /// <summary>Label on the left of the band (速報 / BREAKING …), in the plan's language.</summary>
    public string Label { get; init; } = "";
    public List<NewsTickerItem> Items { get; init; } = [];
    /// <summary>azure-openai | copilot — the AI connection whose web search found the items.</summary>
    public string? Provider { get; init; }
    /// <summary>The search queries sent (derived from the speech), for review.</summary>
    public List<string> Queries { get; init; } = [];
    public DateTimeOffset? RetrievedAt { get; init; }
}

public sealed record NewsTickerItem
{
    public required string Id { get; init; }
    public required string Text { get; init; }
    public required string SourceUrl { get; init; }
    public string SourceTitle { get; init; } = "";
    /// <summary>Publication date the source states (yyyy-MM-dd), when known.</summary>
    public string? Published { get; init; }
    public DateTimeOffset RetrievedAt { get; init; }
    public bool Approved { get; init; }
    public bool Enabled { get; init; } = true;
}

/// <summary>Something played between timeline clips: a bumper, a speaker introduction or a scene card.</summary>
public sealed record Insert
{
    public required string Id { get; init; }
    public required string Kind { get; init; }       // opening | speaker | closing | card | recap
    /// <summary>Body-timeline time (a clip boundary) where the insert plays; body content from this time on starts after it.</summary>
    public double At { get; init; }
    public double Duration { get; init; }
    /// <summary>Bumper video, or the card's image (null = text card over the frozen last frame of the previous scene).</summary>
    public string? Path { get; init; }
    /// <summary>The registered file when <see cref="Path"/> is its upscaled copy (also the fallback if the cached copy has been deleted).</summary>
    public string? OriginalPath { get; init; }
    public int OriginalWidth { get; init; }
    public int OriginalHeight { get; init; }
    /// <summary>How <see cref="Path"/> was made from <see cref="OriginalPath"/> (null = used as registered).</summary>
    public string? Enhanced { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public bool HasAudio { get; init; }
    /// <summary>Gain that brings the bumper's own audio to the plan's loudness target (from the loudness measured at registration).
    /// At render time it is re-based on the body's measured loudness, so the bumper ends up exactly as loud as the speech after the whole-file normalisation.</summary>
    public double GainDb { get; init; }
    public bool RightsConfirmed { get; init; }
    /// <summary>Source asset of an extracted card image or speaker introduction; checked again when exporting.</summary>
    public string? ImageAssetId { get; init; }
    /// <summary>Card text or speaker name. Empty for bumpers and for image cards without text.</summary>
    public string Text { get; init; } = "";
    public string? SpeakerTitle { get; init; }
    public PixelRect? SpeakerCrop { get; init; }
    public string TextSource { get; init; } = "";    // ai | fixed | user
    public bool Approved { get; init; } = true;
    public bool Enabled { get; init; } = true;
    /// <summary>Card: master time of the cut. Speaker: start in the registered video's own time.</summary>
    public double? SourceT { get; init; }
    public string? Sfx { get; init; }
    /// <summary>Card-only music, independent of the body's BGM choice. Null preserves older plans' audio.</summary>
    public string? Bgm { get; init; }
    /// <summary>
    /// Card look. Null = the pop card (frozen scene or panel, big yellow text, card music and a hit). "pause" = the variety editor's silent pause
    /// (docs/IMPLEMENTATION.md §25): an off-white card with dark static text, no music, no effect, the body's music muted.
    /// </summary>
    public string? Look { get; init; }
    /// <summary>Recap insert (<see cref="Kind"/> "recap"): the diagram and its evidence. <see cref="Text"/> holds the summary sentence (editable like card text).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ChapterRecap? Recap { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsPause => Kind == "card" && Look == "pause";
    /// <summary>A text card drawn over the frozen last frame of the previous scene (scene card, tsukkomi card or chapter recap).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsFreeze => Kind is "card" or "recap";
}

/// <summary>
/// 「ここまでのまとめ」 of one chapter. Everything shown is generated from <see cref="Sources"/> (the chapter's own speech) only, and each point
/// carries a verbatim quote from it. <see cref="Verifier"/> names the groundedness model that scored the summary and points (null = not scored).
/// </summary>
public sealed record ChapterRecap
{
    /// <summary>Chapter heading shown under 「ここまでのまとめ」.</summary>
    public string Title { get; init; } = "";
    /// <summary>flow (A → B → C) | list (checklist) | cause (cause ↓ effect) | compare (two sides).</summary>
    public string Layout { get; init; } = "list";
    public List<RecapPoint> Points { get; init; } = [];
    /// <summary>The chapter on the body timeline.</summary>
    public Interval Chapter { get; init; } = new(0, 0);
    /// <summary>The chapter's speech on the master timeline (what the AI read).</summary>
    public List<Interval> Sources { get; init; } = [];
    public double? SummarySupport { get; init; }
    public string? Verifier { get; init; }
}

/// <param name="Evidence">A verbatim quote from the chapter's speech that supports the point.</param>
/// <param name="Support">Probability that the chapter's speech alone supports the point (Verifier); null = not scored.</param>
public sealed record RecapPoint(string Text, string Evidence, double? Support = null);

// ---- Brand kit: the channel's opening / closing videos and card images (registered once, used by every project) ----
public sealed record BrandFile
{
    public required string Path { get; init; }
    public required string Kind { get; init; }       // opening | closing | card
    public int Width { get; init; }
    public int Height { get; init; }
    public double Duration { get; init; }
    public bool HasAudio { get; init; }
    /// <summary>Integrated loudness of the file's audio (EBU R128, measured at registration). NaN when silent / no audio.</summary>
    public double Lufs { get; init; } = double.NaN;
    public double Aspect => Height == 0 ? 0 : (double)Width / Height;
    /// <summary>Set when a smaller-than-canvas video was upscaled at registration and the per-file quality check accepted it; renders use this file.</summary>
    public BrandEnhancement? Enhancement { get; init; }
    public string? ImageAssetId { get; init; }
}

/// <summary>
/// Result of the registration-time upscale. <see cref="Gain"/> is measured on THIS file (its own downscaled copy upscaled back and compared with it):
/// the enhanced file is only used when it is at least as faithful as the render-time lanczos.
/// </summary>
public sealed record BrandEnhancement
{
    public string? Path { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public required string Method { get; init; }
    public string Device { get; init; } = "";
    public double Seconds { get; init; }
    public QualityGain? Gain { get; init; }
    public bool Adopted => Path != null;
    public string Note { get; init; } = "";
}

/// <summary>Enhanced minus lanczos on the same test (FFmpeg libvmaf NEG model, XPSNR luma, SSIM).</summary>
public sealed record QualityGain(double Vmaf, double Xpsnr, double Ssim);

public sealed record BrandKit
{
    public List<string> Sources { get; init; } = [];
    public List<BrandFile> Files { get; init; } = [];
    public bool RightsConfirmed { get; init; }
    public string ConfirmedBy { get; init; } = Environment.UserName;
    public DateTimeOffset ConfirmedAt { get; init; } = DateTimeOffset.UtcNow;
    /// <summary>Scene-change card length (seconds).</summary>
    public double CardSec { get; init; } = 2.5;
    /// <summary>Upscale opening / closing videos smaller than the output once, at registration (kept only where it measurably helps).</summary>
    public bool Upscale { get; init; } = true;
}

// ---- Jobs / renders / QA ----
/// <remarks><see cref="Paused"/> is not finished: the job keeps its progress and waits (also across restarts) until it is resumed or cancelled.</remarks>
public enum JobStatus { Queued, Ingesting, Transcribing, Analyzing, Selecting, Planning, Previewing, Ready, Rendering, Done, Failed, Cancelled, Paused }

public sealed record CostEstimate(double AsrMinutes, int LlmInputTokens, int LlmOutputTokens, double EstimatedJpy, string Basis);

/// <summary>User-selectable options for one generation (PRD FR-SEL-10 and §7.9/7.6).</summary>
public sealed record JobOptions
{
    public BodyTrim? BodyTrim { get; init; }
    public bool MakeEngageImage { get; init; }
    public string EngageImageDeployment { get; init; } = "";
    /// <summary>How much of a long transcript is sent to the AI: full | balanced | economy.</summary>
    public string Scope { get; init; } = "balanced";
    /// <summary>auto (preset default) | none | scene (choose per scene from the project's registered tracks, else the library) | library/user track id.</summary>
    public string Bgm { get; init; } = "auto";
    public bool Sfx { get; init; } = true;
    public bool Tsukkomi { get; init; }
    /// <summary>How AI tsukkomi are shown: auto (per tsukkomi, see TsukkomiPlacement) | telop (overlay, the video keeps playing) | card (2–3 s pause card).</summary>
    public string TsukkomiStyle { get; init; } = "auto";
    /// <summary>Series mode: edit the whole source into consecutive parts (前編/後編…) of about this many minutes each. Null = short candidates.</summary>
    public double? PartMinutes { get; init; }
    /// <summary>Series mode by count: exactly this many parts of balanced length. Mutually exclusive with <see cref="PartMinutes"/>.</summary>
    public int? Parts { get; init; }
    /// <summary>How many candidates a Shorts template (Preset.Short) proposes, at most (1..<see cref="VideoCreator.Selection.SelectionService.MaxShortCount"/>). Other templates always present 3.</summary>
    public int ShortCount { get; init; } = 3;
    public bool IsSeries => PartMinutes != null || Parts != null;
    /// <summary>Play the registered opening video (after the cold open when there is one).</summary>
    public bool Opening { get; init; }
    /// <summary>Play the registered closing video at the end.</summary>
    public bool Closing { get; init; }
    /// <summary>2–3 s tsukkomi cards at scene changes.</summary>
    public bool SceneCards { get; init; }
    /// <summary>Keep the current topic visible in a fixed strip at the top of the video.</summary>
    public bool SceneDescriptions { get; init; }
    /// <summary>Program name at the right end of the scene-description strip (at most <see cref="MaxProgramName"/> characters; empty = none).</summary>
    public string ProgramName { get; init; } = "";
    public const int MaxProgramName = 40;
    /// <summary>Show the scene agenda over the body immediately after the opening (or at the body start).</summary>
    public bool TodayAgenda { get; init; }
    /// <summary>「ここまでのまとめ」: after each chapter, a ~10 s animated recap (summary sentence + diagram) built only from that chapter's speech (Planning.ChapterRecapPlanner).</summary>
    public bool ChapterRecap { get; init; }
    public SpeakerIntroduction? SpeakerIntroduction { get; init; }
    /// <summary>Output shape: auto (follow the master: landscape → 1920×1080, else 1080×1920) | portrait | landscape. See <see cref="Canvas.For"/>.</summary>
    public string Orientation { get; init; } = "auto";
    /// <summary>Opt in to people-centred framing for supported landscape conversation videos.</summary>
    public bool PeopleFocus { get; init; }
    /// <summary>Make the voice of each recording clearer before the analysis (<see cref="VideoCreator.Audio.SpeechClarity"/>): noise and room removed by a model, a gentle finish.</summary>
    public bool SpeechClarity { get; init; }
    /// <summary>伏せ字: words hidden as ● in every telop/SRT/card, with the dialogue under them replaced by a tone (Planning.Masking).</summary>
    public List<string> MaskWords { get; init; } = [];
    /// <summary>
    /// Stretches where the recording dropped out (<see cref="AudioRepairView.Gaps"/>): keep (default, they stay in the video with the repair's estimated sound) | all (cut every one out of the edit) |
    /// selected (cut those in <see cref="AudioGapIds"/>). See <see cref="VideoCreator.Audio.AudioGapCuts"/>.
    /// </summary>
    public string AudioGapCut { get; init; } = "keep";
    public List<string> AudioGapIds { get; init; } = [];
    /// <summary>
    /// True (default): reuse the analysis made for the same source by an earlier run (proxy, transcript, signals, laughter, faces, screen activity,
    /// topic vectors, automatic sync). False: redo all of it from the source (e.g. after an app update); manual sync offsets and speakers are kept.
    /// </summary>
    public bool ReuseAnalysis { get; init; } = true;
    /// <summary>
    /// Edit the source as it is, without any analysis (no speech recognition, signals, faces or AI): one body candidate over the whole source
    /// (or the body range), no captions, no music or effects. Telops, range cuts and colours are then edited by hand. Not with series or Shorts templates.
    /// </summary>
    public bool SkipAnalysis { get; init; }
}

public sealed record Job
{
    public required string Id { get; init; }
    public required string ProjectId { get; init; }
    public required List<string> PresetIds { get; init; }
    public JobStatus Status { get; init; } = JobStatus.Queued;
    public double Progress { get; init; }
    public string Message { get; init; } = "";
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? FinishedAt { get; init; }
    public string? ErrorCode { get; init; }
    public string? LlmModel { get; init; }
    public string? PromptVersion { get; init; }
    public string? Instruction { get; init; }
    public JobOptions Options { get; init; } = new();
    public List<string> ExcludeCandidateIds { get; init; } = [];
    public List<string> CandidateIds { get; init; } = [];
    /// <summary>First completed preview of a multi-video job.</summary>
    public string? FirstPreviewId { get; init; }
    /// <summary>The job this one was made from ("別の候補を出す" / "この設定で作り直す"); informational, survives the parent's deletion.</summary>
    public string? DerivedFromJobId { get; init; }
    /// <summary>The other job started by the same request: a short (Preset.Short) made together with another template, and vice versa.</summary>
    public string? CompanionJobId { get; init; }
    public Dictionary<string, double> StageSeconds { get; init; } = [];
    public CostEstimate? Cost { get; init; }
    public List<string> Warnings { get; init; } = [];
}

public enum QaStatus { Pass, Warn, Fail, NotRun }

public sealed record QaCheckApproval(string CheckId, string PlanHash, string ResultHash, DateTimeOffset At, string By);

/// <summary>Findings an auto-repair left on the plan with fingerprint <paramref name="PlanHash"/>, with why (see <see cref="EditPlan.RepairLeft"/>).</summary>
public sealed record QaRepairLeft(string PlanHash, List<QaRepairLeftItem> Items);
public sealed record QaRepairLeftItem(string CheckId, string Target, string Reason);

public sealed record QaResult(string CheckId, QaStatus Status, string Measured, string Threshold, string Message)
{
    public bool Hard => CheckId.StartsWith("H-", StringComparison.Ordinal);
    public string? Stage { get; init; }
    public string? PlanHash { get; init; }
    /// <summary>Every finding of this check (Measured only summarises the first few), each with its target and place in the rendered file.</summary>
    public List<QaItem>? Items { get; init; }
    /// <summary>Recommended fix for a Warn/Fail result (Qa.QaAdvice).</summary>
    public QaAdvice? Advice { get; init; }
    public string? ReviewHash { get; init; }
    public QaCheckApproval? ReviewApproval { get; init; }
}

/// <summary>One finding. Target is a telop / insert / clip id (Kind says which); Start/End are seconds in the rendered file (inserts included).</summary>
public sealed record QaItem(string Target, string Kind, string Detail, double? Start = null, double? End = null)
{
    /// <summary>Set by QaRepair.Assess: "rule" when a verified rule candidate exists for this finding, "ai" when the LLM step takes it, null when nothing automatic can fix it.</summary>
    public string? Repair { get; init; }
    /// <summary>Why this finding stays (e.g. the speaker talks faster than the caption limit even with all the free time around it).</summary>
    public string? Note { get; init; }
}

/// <summary>Repair: "rule" = fixed by a deterministic rule, "ai" = the LLM proposes and QA verifies, "manual" = a person has to decide (approval, rights, cut range).
/// Fixable: findings QaRepair.Assess expects the repair to fix (null when not assessed); Remaining: why the others stay.</summary>
public sealed record QaAdvice(string Recommendation, string Repair)
{
    public int? Fixable { get; init; }
    public string? Remaining { get; init; }
}

public sealed record Render
{
    public required string Id { get; init; }
    public required string EditplanId { get; init; }
    public required string Kind { get; init; }   // preview | final
    public required string Path { get; init; }
    public string? PlanHash { get; init; }
    public string FfmpegVersion { get; init; } = "";
    public RenderReproducibility? Reproducibility { get; init; }
    public List<string> Commands { get; init; } = [];
    public double Duration { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public List<QaResult> Qa { get; init; } = [];
    public Dictionary<string, string> Outputs { get; init; } = [];
    /// <summary>Final exports: the video's brief summary chosen at export; the file name's {subtitle} and the deliverables screen both show it.</summary>
    public string? Subtitle { get; init; }
    /// <summary>Render-time decisions worth telling the user (e.g. whether small screen content was super-resolved).</summary>
    public List<string> Notes { get; init; } = [];
}

public static class RenderValidity
{
    public static bool IsStale(Render render, EditPlan? plan) =>
        plan == null || RenderHash(render) == null || IsStale(render, EditPlanFingerprint.Of(plan));

    /// <summary>The same test against the current plan's hash (<see cref="EditPlanFingerprint.Of"/>), already computed; null = the plan is gone.</summary>
    public static bool IsStale(Render render, string? planHash)
    {
        var hash = RenderHash(render);
        return planHash == null || hash == null || hash != planHash
            || !render.Qa.Any(q => q.CheckId == "H-11" && q.Status == QaStatus.Pass && q.PlanHash == hash)
            || render.Kind == "final" && render.Qa.Any(q => q.Hard && (q.Status is QaStatus.Fail or QaStatus.NotRun || q.PlanHash != hash));
    }

    static string? RenderHash(Render render) => render.PlanHash ?? render.Reproducibility?.PlanHash ?? render.Qa.FirstOrDefault(q => q.PlanHash != null)?.PlanHash;
}

public sealed record RenderReproducibility
{
    public required string PlanHash { get; init; }
    public required string FfmpegSha256 { get; init; }
    public required string BuildconfSha256 { get; init; }
    public required string TextLibraryInfo { get; init; }
    public required List<HashedFile> FontSha256 { get; init; }
    public required PresetRef Preset { get; init; }
    public required string PresetSha256 { get; init; }
    public required List<HashedFile> SourceSha256 { get; init; }
    public required string EncoderThreads { get; init; }
}

public sealed record HashedFile(string Path, string Sha256);

