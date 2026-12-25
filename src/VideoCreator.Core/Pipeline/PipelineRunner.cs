using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using VideoCreator.Asr;
using VideoCreator.Audio;
using VideoCreator.Faces;
using VideoCreator.Media;
using VideoCreator.Models;
using VideoCreator.Planning;
using VideoCreator.Presets;
using VideoCreator.Qa;
using VideoCreator.Rendering;
using VideoCreator.Selection;
using VideoCreator.Signals;
using VideoCreator.Storage;

namespace VideoCreator.Pipeline;

public sealed record JobUpdate(string JobId, JobStatus Stage, double Progress, string Message, double? StepProgress = null, string? Step = null, string? FirstPreviewId = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public Job? PlannedJob { get; init; }
}

/// <summary>Retail list prices (JPY, Japan East) from prices.azure.com, retrieved 2026-11-07.</summary>
public sealed record Pricing(double AsrJpyPerHour = 56.96, double LlmInJpyPer1M = 791.15, double LlmOutJpyPer1M = 4746.90)
{
    public const string Basis = "Azure Retail Prices API (JPY, japaneast, 2026-11-07): Fast Transcription ¥56.96/時間, gpt-chat-latest (2026-10-07, Global) 入力 ¥791.15/1M・出力 ¥4,746.90/1M トークン";
    public static int EstimateTokens(int chars) => (int)(chars * 1.1) + 1500;
}

public sealed class PipelineServices
{
    public int SeriesPreviewConcurrency { get; init; } = 1;
    /// <summary>App-wide budget shared by generation, on-demand previews and final renders.</summary>
    public SemaphoreSlim? RenderSlots { get; init; }
    public required FFmpeg Ff { get; init; }
    public required Store Store { get; init; }
    public required IReadOnlyDictionary<string, Preset> Presets { get; init; }
    public required string DataDir { get; init; }
    public ITranscriber? Asr { get; init; }
    public Func<string, ITranscriber?>? AsrForLanguage { get; init; }
    public IHighlightSelector? Llm { get; init; }
    /// <summary>Writes chapter recaps (null = <see cref="Llm"/>).</summary>
    public IHighlightSelector? RecapLlm { get; init; }
    /// <summary>Checks chapter recaps against the chapter's speech (null = checked by the user at approval only).</summary>
    public IDecisionScorer? Decision { get; init; }
    public ITextEmbedder? Embedder { get; init; }
    public Func<string, IImageGenerator>? ImageGenerator { get; init; }
    public Func<string, string>? ResolveImageDeployment { get; init; }
    public Pricing Pricing { get; init; } = new();
    public List<string> Dictionary { get; init; } = [];
    public int SelectionCharBudget { get; init; } = SelectionService.DefaultCharBudget;
    public Action<string> Log { get; init; } = _ => { };
    public AudioLibrary? Audio { get; init; }
    public FaceService? Faces { get; init; }
    /// <summary>Repairs damaged sound found by the pre-check (null = damage is only reported).</summary>
    public IAudioRepairer? AudioRepairer { get; init; }
    /// <summary>Match the two channels when one is much quieter than the other (<see cref="ChannelBalance"/>).</summary>
    public bool BalanceChannels { get; init; } = true;
    /// <summary>Real-ESRGAN model for final-render super-resolution of magnified screen content (null/missing = lanczos only).</summary>
    public string? UpscaleModel { get; init; }
    public MediaProbe Probe => new(Ff);
    public SignalExtractor Signals => new(Ff);
    public Renderer Renderer => new(Ff) { BgmResolver = id => Audio?.Find(id)?.Path ?? Store.Get<BgmTrack>(Kinds.Bgm, id)?.Path, SfxResolver = k => Audio?.SfxPath(k) };
    public QaEngine Qa => new(Ff) { Faces = Faces };
}

public sealed class PipelineException(string code, string message, Exception? innerException = null) : Exception(message, innerException)
{
    public string Code { get; } = code;
}

public sealed class PipelineRunner(PipelineServices s)
{
    /// <summary>Analysis of the picture actually used: a meeting recording's participant-free copy gets its own folder inside the file's.</summary>
    string CacheDir(SourceAsset a) => Path.Combine(BaseCacheDir(a), a.ViewFolder);
    /// <summary>The registered file's folder: what depends only on its sound (the paid transcript, laughs) is shared by the original and the copy.</summary>
    string BaseCacheDir(SourceAsset a) => Path.Combine(s.DataDir, "cache", a.Sha256[..16]);

    // JobOptions.ReuseAnalysis = false: every cached analysis is made again once in this run; the files rebuilt so far are reused within the run
    System.Collections.Concurrent.ConcurrentDictionary<string, byte>? _redo;
    int _asrCalls;
    bool Cached(string file) => File.Exists(file) && (_redo == null || _redo.ContainsKey(file));
    bool Redo(string file) => _redo?.TryAdd(file, 0) == true;
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> CacheLocks = new(StringComparer.OrdinalIgnoreCase);
    string ProxyFile(SourceAsset a) => Path.Combine(CacheDir(a), "proxy.mp4");
    async Task<(string proxy, string audio)> ProxyAsync(SourceAsset a, CancellationToken ct, IProgress<double>? progress = null)
    {
        var gate = CacheLocks.GetOrAdd(ProxyFile(a), _ => new(1));
        await gate.WaitAsync(ct);
        try { return await s.Probe.MakeProxyAsync(a.Path, a.Media, CacheDir(a), ct, progress, Redo(ProxyFile(a))); }
        finally { gate.Release(); }
    }

    /// <summary>Cache files are replaced whole, so a reader never sees a half-written file while a run makes them again.</summary>
    static async Task WriteCacheAsync(string file, string json, CancellationToken ct)
    {
        var tmp = file + ".tmp";
        await File.WriteAllTextAsync(tmp, json, ct);
        File.Move(tmp, file, true);
    }

    /// <summary>
    /// A meeting recording (Teams / Zoom / Webex / Google Meet) as it is used: with participant removal on, the shared screen is found
    /// (<see cref="MeetingLayout"/>) and cut out of the registered file into a working copy that keeps the timestamps and the audio stream
    /// untouched (so sync, transcript and selected scenes are unchanged); otherwise the asset as registered. Returns the asset unchanged
    /// when it already is in the wanted state.
    /// </summary>
    public async Task<SourceAsset> MeetingViewAsync(SourceAsset a, List<string> warnings, CancellationToken ct, IProgress<double>? progress = null)
    {
        bool want = a.MeetingRecording && !a.KeepParticipants;
        if (!want) return a.MeetingView == null ? a : a.Registered();
        var reg = a.Registered();
        string name = Path.GetFileName(reg.Path);
        if (a.MeetingView is { } cur && File.Exists(a.Path) && _redo == null)
        {
            warnings.Add($"{name}: 会議録画の参加者の映像を除き、画面共有の部分（{cur.Crop.W}×{cur.Crop.H}、元 {reg.Media.Width}×{reg.Media.Height}）だけを使います");
            MeetingWarnings(name, a, cur.Coverage, cur.Shares, warnings);
            return a;
        }
        if (!File.Exists(reg.Path)) throw new PipelineException("E-ING-UNSUPPORTED", $"素材のファイルが見つかりません: {reg.Path}");
        var (proxy, _) = await ProxyAsync(reg, ct);
        var layout = await MeetingLayout.DetectAsync(s.Ff, proxy, reg.Media.Width, reg.Media.Height, reg.Media.Duration,
            Path.Combine(BaseCacheDir(reg), $"meeting-layout.v{MeetingLayout.Version}.json"), ct, Redo(Path.Combine(BaseCacheDir(reg), $"meeting-layout.v{MeetingLayout.Version}.json")));
        s.Log($"meeting layout {name}: {layout.Status} crop {layout.Crop} coverage {layout.Coverage:P0} ({layout.Samples} samples)");
        if (layout.Crop is not { } crop)
        {
            warnings.Add(layout.Status == "full"
                ? $"{name}: 会議録画ですが、画面共有が画面全体に映っていて、除く参加者の映像はありませんでした"
                : $"{name}: 会議録画の画面共有の位置を判別できなかったため（ギャラリー表示だけの録画など）、参加者の映像を含む元の映像のまま使います");
            return reg;
        }
        // same extension as the source keeps every audio codec it already holds (stream copy); other containers go to Matroska
        var srcExt = Path.GetExtension(reg.Path).ToLowerInvariant();
        var ext = srcExt is ".mp4" or ".m4v" or ".mov" or ".mkv" ? srcExt : ".mkv";
        var dir = Path.Combine(BaseCacheDir(reg), $"meeting-{crop.X}_{crop.Y}_{crop.W}_{crop.H}");
        var file = Path.Combine(dir, Path.GetFileNameWithoutExtension(reg.Path) + ext);
        var gate = CacheLocks.GetOrAdd(file, _ => new(1));
        await gate.WaitAsync(ct);
        try
        {
            MediaInfo? media = null;
            if (File.Exists(file) && !Redo(file))
                try { media = await s.Probe.ProbeAsync(file, ct); } catch (IngestException) { }
            if (media == null || Math.Abs(media.Duration - reg.Media.Duration) > 0.25)
            {
                Directory.CreateDirectory(dir);
                var tmp = Path.Combine(dir, "tmp-" + Guid.NewGuid().ToString("N")[..8] + ext);
                try
                {
                    // near-lossless intermediate (it is encoded once more by the render); source timestamps kept (VFR screen recordings)
                    await s.Ff.RunFfmpegCheckedAsync(["-y", "-v", "error", "-nostdin", "-i", reg.Path, "-map", "0:v:0", "-map", "0:a?", "-map_metadata", "0",
                        "-vf", $"crop={crop.W}:{crop.H}:{crop.X}:{crop.Y}", "-c:v", "libx264", "-preset", "fast", "-crf", "14", "-pix_fmt", "yuv420p",
                        "-fps_mode", "passthrough", "-c:a", "copy", tmp], ct, progress: progress, duration: reg.Media.Duration);
                    media = await s.Probe.ProbeAsync(tmp, ct);
                    if (Math.Abs(media.Duration - reg.Media.Duration) > 0.25 || media.AudioChannels != reg.Media.AudioChannels)
                        throw new PipelineException("E-MEETING", $"{name}: 参加者の映像を除いた映像の長さか音声が元と一致しません（元 {reg.Media.Duration:0.##} 秒、作成 {media.Duration:0.##} 秒）");
                    File.Move(tmp, file, true);
                }
                finally { if (File.Exists(tmp)) File.Delete(tmp); }
            }
            // the copy keeps the source's audio; its frame timing is the source's (a VFR file stays VFR)
            media = media with { Vfr = media.Vfr || reg.Media.Vfr, AudioBitrate = reg.Media.AudioBitrate, AudioSampleRate = reg.Media.AudioSampleRate, AudioCodec = reg.Media.AudioCodec };
            var view = new MeetingView { OriginalPath = reg.Path, OriginalMedia = reg.Media, Crop = crop, Coverage = Math.Round(layout.Coverage, 3), Shares = layout.Shares };
            warnings.Add($"{name}: 会議録画の参加者の映像を除き、画面共有の部分（{crop.W}×{crop.H}、元 {reg.Media.Width}×{reg.Media.Height}）だけを使います");
            MeetingWarnings(name, a, view.Coverage, view.Shares, warnings);
            return reg with { Path = file, Media = media, MeetingView = view };
        }
        finally { gate.Release(); }
    }

    /// <summary>
    /// The sound check of a recording (cached with the file's other analysis): damaged samples and gaps. Reports of older detectors are made again.
    /// </summary>
    public async Task<AudioHealthReport> AudioHealthAsync(SourceAsset a, CancellationToken ct, IProgress<double>? progress = null)
    {
        var reg = a.Registered();
        if (!File.Exists(reg.Path)) throw new PipelineException("E-ING-UNSUPPORTED", $"素材のファイルが見つかりません: {reg.Path}");
        return await AudioHealth.ScanAsync(s.Ff, reg.Path, reg.Media, AudioHealth.CacheFile(BaseCacheDir(reg)), ct, progress);
    }

    /// <summary>The sound check never stops a generation: when it cannot run (file missing, undecodable audio) the later steps report that themselves.</summary>
    async Task<AudioHealthReport?> TryAudioHealthAsync(SourceAsset a, CancellationToken ct)
    {
        try { return await AudioHealthAsync(a, ct); }
        catch (Exception ex) when (ex is IOException or FFmpegException or PipelineException)
        {
            s.Log($"sound check of {Path.GetFileName(a.Path)} skipped: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// A recording as it is used: when its sound is damaged (periodic distortion, clipping, audible gaps) the sound is repaired, and when one of its two
    /// channels is much quieter than the other (a microphone off or badly set) the channels are matched (<see cref="ChannelBalance"/>); the recording is then
    /// used through a working copy (the picture copied as it is, the new sound), unless it already is in that state. With <paramref name="clarity"/> the voice
    /// is also made clearer (<see cref="SpeechClarity"/>), last, on the repaired and matched sound. Meeting recordings are left alone.
    /// The pre-check warnings and a summary of what was done go to <paramref name="warnings"/>.
    /// </summary>
    public async Task<SourceAsset> AudioRepairAsync(SourceAsset a, List<string> warnings, CancellationToken ct, IProgress<AudioRepairProgress>? progress = null, bool clarity = false)
    {
        if (a.Media.AudioChannels == 0 || a.MeetingRecording || a.MeetingView != null) return a;
        var reg = a.Registered();
        string name = Path.GetFileName(reg.Path);
        var report = await TryAudioHealthAsync(reg, ct);
        if (report == null) return a;
        if (a.AudioHealth != report && a.AudioRepair == null) a = a with { AudioHealth = report };
        var repairer = s.AudioRepairer;
        int channels = AudioHealth.ChannelsOf(reg.Media);
        bool balance = s.BalanceChannels && report.NeedsBalance && channels == 2;
        // a copy repaired earlier stays in use while the repair is switched off
        bool repair = report.NeedsRepair && (repairer != null || a.AudioRepair is { SoundRepaired: true, Version: AudioRepair.Version });
        // the same for a voice made clearer earlier
        bool clear = clarity && (repairer != null || a.AudioRepair?.Clarity is { Version: SpeechClarity.Version });
        string? Wanted() => repair || balance || clear ? AudioRepair.Folder(repair ? AudioRepair.Version : null, balance ? ChannelBalance.Version : null, clear ? SpeechClarity.Version : null) : null;
        var folder = Wanted();
        bool cached = a.AudioRepair is { } prev && prev.Folder == folder && File.Exists(a.Path);
        if (!cached && repairer == null && (repair || clear))
        {
            // without the worker a copy made earlier can be kept, but no other one made
            repair = clear = false;
            folder = Wanted();
        }
        if (clarity && !clear) warnings.Add($"{name}: 音声修復の部品が無効なため、音声をクリア化できません");
        if (folder == null)
        {
            if (report.NeedsRepair)
            {
                warnings.AddRange(AudioRepair.Warnings(report, null, false));
                warnings.Add($"{name}: 自動修復が無効なため、音声をそのまま使います");
            }
            return a.AudioRepair == null ? a : reg with { AudioHealth = report };
        }
        if (a.AudioRepair is { } cur && cur.Folder == folder && File.Exists(a.Path))
        {
            warnings.AddRange(RepairSummary(name, cur));
            return a;
        }
        warnings.AddRange(AudioRepair.Warnings(report, repair ? repairer?.SetupNeeded : null, balance));
        if (report.NeedsRepair && !repair) warnings.Add($"{name}: 自動修復が無効なため、音声をそのまま使います");
        if (clear)
        {
            warnings.Add($"{name}: 生成の前に音声をクリア化します（操作は不要です）");
            if (!repair && repairer!.SetupNeeded is { } setup) warnings.Add("E-AUDIO-SETUP: " + setup + "。");
        }
        // the share of the whole each step reports in
        double repairEnd = clear ? 0.5 : 1, soundEnd = clear ? (repair ? 0.5 : 0.1) : 0.5;
        IProgress<AudioRepairProgress>? Part(double from, double to) => progress == null ? null
            : new SyncProgress<AudioRepairProgress>(p => progress.Report(new AudioRepairProgress(from + (to - from) * p.Fraction, p.Message)));
        var work = Path.Combine(BaseCacheDir(reg), folder);
        Directory.CreateDirectory(work);
        var dest = AudioRepair.WorkingCopyPath(work, reg.Path);
        var temps = new List<string>();
        AudioRepairOutcome? outcome = null;
        ChannelBalanceOutcome? balanced = null;
        SpeechClarityOutcome? clarified = null;
        MediaInfo media;
        try
        {
            string sound;
            if (repair)
            {
                await repairer!.EnsureReadyAsync(Part(0, repairEnd), ct);
                var repairWork = AudioRepair.WorkDir(BaseCacheDir(reg));
                outcome = await repairer.RepairAsync(reg.Path, reg.Media, report, repairWork, Part(0, repairEnd), ct);
                sound = outcome.Output;
                temps.AddRange([outcome.Output, Path.Combine(repairWork, "source.f32")]);
            }
            else
            {
                sound = Path.Combine(work, "source.f32");
                temps.Add(sound);
                progress?.Report(new AudioRepairProgress(0, "音声を読み込んでいます"));
                await s.Ff.RunFfmpegCheckedAsync([.. AudioHealth.DecodeArgs(reg.Path, channels), "-y", "-f", "f32le", "-c:a", "pcm_f32le", sound], ct,
                    progress: progress == null ? null : new SyncProgress<double>(f => progress.Report(new AudioRepairProgress(soundEnd * f, "音声を読み込んでいます"))), duration: reg.Media.Duration);
            }
            if (balance)
            {
                progress?.Report(new AudioRepairProgress(repair && !clear ? 0.98 : soundEnd, "左右の音量を揃えています"));
                var matched = Path.Combine(work, "balanced.f32");
                temps.Add(matched);
                var b = report.Balance!;
                var input = sound;
                balanced = await Task.Run(() => ChannelBalance.Apply(input, matched, b), ct);
                sound = matched;
            }
            if (clear)
            {
                var part = Part(soundEnd, 0.97);
                await repairer!.EnsureReadyAsync(part, ct);
                clarified = await repairer.ClarifyAsync(sound, channels, work, part, ct);
                temps.Add(clarified.Output);
                sound = clarified.Output;
            }
            progress?.Report(new AudioRepairProgress(0.99, "直した音声を映像と合わせています"));
            media = await AudioRepair.MakeWorkingCopyAsync(s.Ff, s.Probe, reg.Path, sound, channels, dest, ct, duration: reg.Media.Duration);
        }
        finally
        {
            foreach (var f in temps) try { File.Delete(f); } catch (IOException) { }
        }
        if (Math.Abs(media.Duration - reg.Media.Duration) > 0.25 || media.AudioChannels == 0 || media.Width != reg.Media.Width || media.Height != reg.Media.Height)
            throw new PipelineException("E-AUDIO-REPAIR", $"{name}: 音声を直した動画の長さか大きさが元と一致しません（元 {reg.Media.Duration:0.##} 秒、作成 {media.Duration:0.##} 秒）");
        // the copy keeps the picture's frame timing; only the sound is new
        media = media with { Vfr = media.Vfr || reg.Media.Vfr, Rotation = reg.Media.Rotation };
        var filled = outcome?.Filled ?? [];
        var review = outcome?.Review ?? [];
        var view = new AudioRepairView
        {
            OriginalPath = reg.Path, OriginalMedia = reg.Media, Report = report, Version = AudioRepair.Version, RepairedAt = DateTimeOffset.UtcNow, AdapterUsed = outcome?.AdapterUsed ?? false,
            Review = review.Select(r => $"{(report.Channels == 1 ? "M" : r.Channel == 0 ? "L" : "R")} {AudioRepair.Clock(r.T0)} ({r.DurationMs:0} ms)").ToList(),
            Gaps = filled.Concat(review.Select(r => new AudioGap(r.Channel, r.T0, r.T0 + r.DurationMs / 1000))
                    .Where(g => !filled.Any(f => f.Channel == g.Channel && f.T0 <= g.T0 && g.T1 <= f.T1)))
                .OrderBy(g => g.T0).ThenBy(g => g.Channel).ToList(),
            Filled = filled.Count,
            SoundRepaired = repair,
            Balance = balance ? report.Balance : null,
            Clarity = clarified?.Report,
        };
        var repaired = reg with { AudioHealth = report, AudioRepair = view, Path = dest, Media = media };
        warnings.AddRange(RepairSummary(name, view));
        if (clarified?.Report.Runtime?.Fallback != null)
            warnings.Add($"{name}: GPU メモリが不足したため、CPU で音声のクリア化をやり直しました");
        if (outcome != null)
            s.Log($"audio repair {name}: {outcome.Seconds:F0}s on {outcome.Device}, adapter {(outcome.AdapterUsed ? "used" : outcome.AdapterNote ?? "off")}, {filled.Count} gaps filled, {outcome.Review.Count} gaps to review");
        if (clarified != null)
            s.Log($"speech clarity {name}: {clarified.Report.Seconds:F0}s on {clarified.Report.Device}, noise floor {clarified.Report.NoiseFloorBeforeDb:0.0} -> {clarified.Report.NoiseFloorAfterDb:0.0} dBFS" +
                (clarified.Report.BandExtended is { } bw ? $", band above {bw:0} Hz added" : ""));
        if (balanced != null)
            s.Log($"channel balance {name}: {ChannelBalance.Describe(report.Balance!, channels)}, peaks limited {balanced.LimitedShare:P2} of the time (at most {balanced.LimitDb:0.0} dB), bleed lowered {balanced.DuckedShare:P0} of the time");
        return repaired;
    }

    static IEnumerable<string> RepairSummary(string name, AudioRepairView v)
    {
        if (v.Balance is { } b)
        {
            if (b.CopyLoud)
                yield return $"{name}: {AudioRepair.ChannelName(b.Quiet, 2)}には声がほとんど入っていなかったため、{AudioRepair.ChannelName(b.Loud, 2)}の音を左右の両方に使いました";
            else if (b.GainDb >= ChannelBalance.MinDifferenceDb)
                yield return $"{name}: 左右の声の大きさを揃えました（{AudioRepair.ChannelName(b.Quiet, 2)}を約{b.GainDb:0} dB上げ、そのマイクに遠くから入ったもう一人の声は控えめにしています）。揃えた音声で字幕と音量を取り直しています";
            foreach (var g in b.Dead.GroupBy(d => d.Channel))
                yield return $"{name}: {AudioRepair.ChannelName(g.Key, 2)}の音が途切れていた{g.Count()}か所は、{AudioRepair.ChannelName(1 - g.Key, 2)}の音を使いました";
        }
        if (v.Clarity is { } c)
        {
            yield return $"{name}: 音声をクリア化しました（声以外の音を約{c.NoiseReductionDb:0} dB 下げ、声の聞き取りやすさを整えました）。クリア化した音声で字幕と音量を取り直しています";
            if (c.BandExtended is { } bw)
                yield return $"{name}: 録音の音域が狭かった（約{bw / 1000:0.#} kHz まで）ため、それより高い音域を AI で補いました（元の声と一致する区間だけに使っています）";
        }
        if (!v.SoundRepaired) yield break;
        yield return $"{name}: 音声を自動修復しました（" + (v.AdapterUsed ? "この話者向けの追加学習あり" : "追加学習なし") + "）。修復の前後で字幕と音量を取り直しています";
        if (v.Filled > 0)
            yield return $"{name}: 録音が途切れていた{v.Filled}か所を、前後の声と周りの音で埋めました（途切れた間の言葉は録音に残っていないため、推定した音です）";
        if (v.Review.Count > 0)
            yield return $"E-AUDIO-REVIEW: 修復しきれていない音切れが{v.Review.Count}か所あります。聞いて確認してください: " + string.Join(", ", v.Review.Take(5)) + (v.Review.Count > 5 ? $" +{v.Review.Count - 5}" : "");
    }
    static void MeetingWarnings(string name, SourceAsset a, double coverage, List<Interval> shares, List<string> warnings)
    {
        if (coverage >= 0.9) return;
        var dur = a.MeetingView?.OriginalMedia.Duration ?? a.Media.Duration;
        var gaps = new List<Interval>();
        double t = 0;
        foreach (var sh in shares) { if (sh.T0 - t >= 5) gaps.Add(new Interval(t, sh.T0)); t = sh.T1; }
        if (dur - t >= 5) gaps.Add(new Interval(t, dur));
        if (gaps.Count == 0) return;
        static string Ts(double x) => TimeSpan.FromSeconds(Math.Round(x)).ToString(x >= 3600 ? @"h\:mm\:ss" : @"m\:ss");
        warnings.Add($"{name}: 次の時間帯は画面共有が映っていない（ギャラリー表示など）ため、切り抜いた範囲に別の映像が映ります: "
            + string.Join("、", gaps.Take(5).Select(g => $"{Ts(g.T0)}〜{Ts(g.T1)}")) + (gaps.Count > 5 ? $" ほか {gaps.Count - 5} か所" : ""));
    }

    /// <summary>Face detections an earlier run cached for this source (empty when it has not been analysed).</summary>
    public List<FaceSample> CachedFaces(SourceAsset a) => FaceService.Load(Path.Combine(CacheDir(a), "faces.json"));

    /// <summary>What an earlier run left for this source: whether the transcript (the paid step) is cached, and when the analysis was last made.</summary>
    public (bool TranscriptCached, DateTimeOffset? UpdatedAt) CachedAnalysis(SourceAsset a)
    {
        var files = new[] { ProxyFile(a), Path.Combine(CacheDir(a), SignalsFile), TranscriptFile(a, DictionaryFor(a.ProjectId)) }.Where(File.Exists).ToList();
        bool transcript = a.Media.AudioChannels > 0 && s.Asr != null && File.Exists(TranscriptFile(a, DictionaryFor(a.ProjectId)));
        return (transcript, files.Count == 0 ? null : new DateTimeOffset(files.Max(File.GetLastWriteTimeUtc), TimeSpan.Zero));
    }

    /// <param name="reuseAnalysis">False = the transcript is made again, so it is paid for even when cached.</param>
    /// <param name="transcribedBefore">An earlier job in the queue makes the transcript (a short made together with another template), so it is free here.</param>
    public CostEstimate EstimateCost(SourceAsset main, string scope = "balanced", bool reuseAnalysis = true, bool transcribedBefore = false)
    {
        double minutes = main.Media.AudioChannels > 0 && s.Asr != null && !transcribedBefore && !(reuseAnalysis && CachedAnalysis(main).TranscriptCached) ? main.Media.Duration / 60 : 0;
        int chars = SelectionService.EstimateSent(main.Media.Duration, scope, s.SelectionCharBudget).chars;
        int inTok = s.Llm == null ? 0 : Pricing.EstimateTokens(chars), outTok = s.Llm == null ? 0 : 2500;
        double jpy = minutes / 60 * s.Pricing.AsrJpyPerHour + inTok / 1e6 * s.Pricing.LlmInJpyPer1M + outTok / 1e6 * s.Pricing.LlmOutJpyPer1M;
        return new CostEstimate(Math.Round(minutes, 1), inTok, outTok, Math.Round(jpy, 1), Pricing.Basis);
    }

    /// <summary>Per-scope estimate for the "長尺の絞り込み" choice (FR-SEL-10).</summary>
    public IReadOnlyList<object> EstimateScopes(SourceAsset main, bool reuseAnalysis = true) => new[] { "economy", "balanced", "full" }.Select(sc =>
    {
        var (chars, share) = SelectionService.EstimateSent(main.Media.Duration, sc, s.SelectionCharBudget);
        var c = EstimateCost(main, sc, reuseAnalysis);
        return (object)new { scope = sc, sent_chars = chars, share = Math.Round(share, 2), cost = c };
    }).ToList();

    BgmTrack? FindBgm(string id) => s.Audio?.Find(id) ?? s.Store.Get<BgmTrack>(Kinds.Bgm, id);

    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (double Bpm, double Phase)> TempoCache = new();

    public async Task<BgmTrack> AnalyzedBgmAsync(BgmTrack t, CancellationToken ct)
    {
        var key = t.Path + "|" + File.GetLastWriteTimeUtc(t.Path).Ticks;
        if (_redo != null || !TempoCache.TryGetValue(key, out var tp)) { tp = await TempoEstimator.AnalyzeFileAsync(s.Ff, t.Path, ct); TempoCache[key] = tp; }
        return t with { Bpm = t.Source == "library" && t.Bpm > 0 ? t.Bpm : tp.Bpm, Phase = tp.Phase };
    }

    /// <summary>The track with its loudness/energy measurement (BgmAnalyzer): library tracks are measured once per recipe; a user track registered
    /// before the measurement existed is measured now and stored.</summary>
    public async Task<BgmTrack> MeasuredBgmAsync(BgmTrack t, CancellationToken ct)
    {
        if (t.Analysis is { Version: BgmAnalyzer.Version }) return t;
        if (t.Source == "library" && s.Audio != null) return (await s.Audio.MeasuredTracksAsync(ct)).First(x => x.Id == t.Id);
        if (!File.Exists(t.Path)) throw new PipelineException("E-BGM-NOTFOUND", $"BGM ファイルがありません: {t.Path}");
        var m = t with { Analysis = await BgmAnalyzer.AnalyzeAsync(s.Ff, t.Path, ct), Bpm = t.Bpm };
        if (t.Source == "user" && t.ProjectId != null) s.Store.Put(Kinds.Bgm, t.Id, t.ProjectId, m);
        else if (t.Source == "shared") s.Store.Put(Kinds.Bgm, t.Id, SharedBgmParent, m);
        return m;
    }

    /// <summary>Store parent of the app-wide BGM tracks (registered once, offered to every project that uses them).</summary>
    public const string SharedBgmParent = "app";

    public bool UsesSharedBgm(string projectId) => s.Store.Get<Project>(Kinds.Project, projectId)?.GenerationSettings.UseSharedBgm ?? true;

    /// <summary>
    /// The registered tracks this project chooses from: its own, then the app-wide ones when the project uses them. A shared track with the
    /// same file name as one of the project's is left out, so one song is not offered (and picked for scenes) twice.
    /// </summary>
    public List<BgmTrack> RegisteredBgm(string projectId)
    {
        static bool Usable(BgmTrack t) => t.RightsConfirmed && File.Exists(t.Path);
        var own = s.Store.List<BgmTrack>(Kinds.Bgm, projectId).Where(Usable).OrderBy(t => t.Name, StringComparer.Ordinal).ToList();
        if (!UsesSharedBgm(projectId)) return own;
        var names = own.Select(t => t.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. own, .. s.Store.List<BgmTrack>(Kinds.Bgm, SharedBgmParent).Where(t => Usable(t) && !names.Contains(t.Name)).OrderBy(t => t.Name, StringComparer.Ordinal)];
    }

    /// <summary>A track this project may newly choose: synthesised, its own, or app-wide while the project uses those. Other projects' tracks never.</summary>
    public BgmTrack? SelectableBgm(string projectId, string id)
    {
        if (s.Audio?.Find(id) is { } lib) return lib;
        var t = s.Store.Get<BgmTrack>(Kinds.Bgm, id);
        return t == null ? null : t.Source == "shared" ? (UsesSharedBgm(projectId) ? t : null) : t.ProjectId == projectId ? t : null;
    }

    /// <summary>What "scene" chooses from: the project's registered tracks (its own + app-wide, rights confirmed) when there are any, otherwise the synthesised library.</summary>
    public async Task<List<BgmTrack>> BgmPoolAsync(string projectId, CancellationToken ct)
    {
        var user = RegisteredBgm(projectId);
        if (user.Count > 0)
        {
            var res = new List<BgmTrack>();
            foreach (var t in user) res.Add(await MeasuredBgmAsync(t, ct));
            return res;
        }
        return s.Audio == null ? [] : (await s.Audio.MeasuredTracksAsync(ct)).ToList();
    }

    /// <summary>Every track a plan of this project can use (measured), and the automatic pool — for edits on the review screen. App-wide tracks
    /// stay findable even after the project stops using them, so plans that already have one keep working.</summary>
    public async Task<BgmContext> BgmContextAsync(string projectId, CancellationToken ct)
    {
        var pool = await BgmPoolAsync(projectId, ct);
        var all = new Dictionary<string, BgmTrack>();
        if (s.Audio != null) foreach (var t in await s.Audio.MeasuredTracksAsync(ct)) all[t.Id] = t;
        foreach (var t in s.Store.List<BgmTrack>(Kinds.Bgm, SharedBgmParent).Concat(s.Store.List<BgmTrack>(Kinds.Bgm, projectId)).Where(t => t.RightsConfirmed && File.Exists(t.Path)))
            all[t.Id] = await MeasuredBgmAsync(t, ct);
        return new BgmContext(id => all.GetValueOrDefault(id), pool);
    }

    public async Task<Transcript> TranscriptAsync(SourceAsset a, string audio, CancellationToken ct)
    {
        var language = LanguageFor(a);
        var asr = s.AsrForLanguage != null ? s.AsrForLanguage(language) : s.Asr;
        if (a.Media.AudioChannels == 0 || asr == null) return new Transcript { Provider = "none", Duration = a.Media.Duration, Language = language };
        var phrases = DictionaryFor(a.ProjectId);
        var file = TranscriptFile(a, phrases);
        if (Cached(file))
        {
            var cached = Json.Deserialize<Transcript>(await File.ReadAllTextAsync(file, ct));
            // a fallback transcript (region without MAI-Transcribe) is redone once the connection serves MAI
            bool upgrade = false;
            if (cached.Provider == AzureFastTranscriber.StandardName && asr is AzureFastTranscriber { Name: AzureFastTranscriber.MaiName } fast)
                try { upgrade = await fast.ServesMaiAsync(ct); }
                catch (AsrException) { }   // offline or signed out: the cached transcript is still valid
            if (!upgrade)
            {
                var analyzed = await StereoSpeakersAsync(a, cached, ct);
                if (analyzed != cached) await WriteCacheAsync(file, Json.Serialize(analyzed), ct);
                return analyzed;
            }
        }
        _asrCalls++;
        var tr = await asr.TranscribeAsync(audio, a.Media.Duration, phrases, 4, ct);
        tr = await StereoSpeakersAsync(a, tr with { Language = language }, ct);
        await WriteCacheAsync(file, Json.Serialize(tr), ct);
        _redo?.TryAdd(file, 0);
        return tr;
    }

    async Task<Transcript> StereoSpeakersAsync(SourceAsset a, Transcript tr, CancellationToken ct)
    {
        if (a.Media.AudioChannels != 2 || a.AudioRepair?.Balance?.CopyLoud == true ||
            tr.StereoSpeakersChecked || tr.Words.Count == 0 || StereoSpeakers.KnownIds(tr).Count >= 2)
            return tr;
        try { return await StereoSpeakers.AnalyzeAsync(s.Ff, a.Path, tr, ct); }
        catch (FFmpegException ex)
        {
            s.Log($"stereo speaker analysis failed for {a.Id}: {ex.Message}");
            return tr;
        }
    }

    List<string> DictionaryFor(string projectId)
    {
        var project = s.Store.Get<Project>(Kinds.Project, projectId);
        return s.Dictionary.Concat(project?.ProperNouns.SelectMany(n => new[] { n.DisplayText, n.Reading }.Concat(n.Variants)) ?? [])
            .Select(text => text.Trim()).Where(text => text.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    string LanguageFor(SourceAsset a) => s.Store.Get<Project>(Kinds.Project, a.ProjectId)?.Language ?? "ja-JP";

    string TranscriptFile(SourceAsset a, IReadOnlyList<string> phrases, string? language = null)
    {
        var provider = s.Asr?.Name ?? "none";
        language ??= LanguageFor(a);
        var localeKey = language == "ja-JP" ? "" : language + "|";
        var key = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(provider + "|" + localeKey + string.Join("|", phrases) + (a.AudioRepair is { } r ? (r.Balance == null && r.Clarity == null ? "|sound-repair-v" + r.Version : "|" + r.Folder) : ""))))[..12];
        return Path.Combine(BaseCacheDir(a), $"transcript_{key}.json");
    }

    public async Task<SignalSet> SignalsAsync(SourceAsset a, string proxy, string? audio, CancellationToken ct, IProgress<double>? progress = null)
    {
        var file = Path.Combine(CacheDir(a), SignalsFile);
        if (Cached(file)) return Json.Deserialize<SignalSet>(await File.ReadAllTextAsync(file, ct));
        var sig = await s.Signals.ExtractAsync(proxy, audio, 0.5, ct, progress, a.Media.Duration);
        await WriteCacheAsync(file, Json.Serialize(sig), ct);
        _redo?.TryAdd(file, 0);
        return sig;
    }

    public async Task<BodyTrimAnalysis> AnalyzeBodyAsync(SourceAsset main, CancellationToken ct)
    {
        var gate = CacheLocks.GetOrAdd(Path.Combine(CacheDir(main), "body-analysis"), _ => new(1));
        await gate.WaitAsync(ct);
        try { return await AnalyzeBodyCoreAsync(main, ct); }
        finally { gate.Release(); }
    }

    async Task<BodyTrimAnalysis> AnalyzeBodyCoreAsync(SourceAsset main, CancellationToken ct)
    {
        var (proxy, audio) = await ProxyAsync(main, ct);
        var tr = await TranscriptAsync(main, audio, ct);
        var sig = await SignalsAsync(main, proxy, main.Media.AudioChannels > 0 ? audio : null, ct);
        var blackFile = Path.Combine(CacheDir(main), "trim-blacks-v1.json");
        List<Interval> blacks;
        if (File.Exists(blackFile)) blacks = Json.Deserialize<List<Interval>>(await File.ReadAllTextAsync(blackFile, ct));
        else
        {
            // Unlike scene-fade detection, do not call a mostly black title card an empty picture.
            var r = await s.Ff.RunFfmpegCheckedAsync(["-hide_banner", "-nostats", "-i", proxy, "-an",
                "-vf", "blackdetect=d=0.2:pix_th=0.02:pic_th=1", "-f", "null", "-"], ct);
            blacks = SignalExtractor.ParseBlacks(r.StdErr);
            await WriteCacheAsync(blackFile, Json.Serialize(blacks), ct);
        }
        sig = sig with { Blacks = blacks };
        return BodyTrimmer.Analyze(main, tr, sig);
    }

    public async Task<string> SourcePreviewAsync(SourceAsset asset, CancellationToken ct)
    {
        var gate = CacheLocks.GetOrAdd(Path.Combine(CacheDir(asset), "body-preview.mp4"), _ => new(1));
        await gate.WaitAsync(ct);
        try { return await SourcePreviewCoreAsync(asset, ct); }
        finally { gate.Release(); }
    }

    async Task<string> SourcePreviewCoreAsync(SourceAsset asset, CancellationToken ct)
    {
        var (proxy, audio) = await ProxyAsync(asset, ct);
        if (asset.Media.AudioChannels == 0) return proxy;
        var file = Path.Combine(CacheDir(asset), "body-preview.mp4");
        if (File.Exists(file)) return file;
        await s.Ff.RunFfmpegCheckedAsync(["-hide_banner", "-loglevel", "error", "-y",
            "-i", proxy, "-i", audio, "-map", "0:v:0", "-map", "1:a:0", "-c:v", "copy", .. Renderer.AacEncoder,
            "-af", "apad", "-t", asset.Media.Duration.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture),
            "-movflags", "+faststart", file + ".tmp.mp4"], ct);
        File.Move(file + ".tmp.mp4", file, true);
        return file;
    }

    /// <summary>Generate candidates + previews for a job (FR-SEL, FR-SOL, FR-TEL, FR-RND-02).</summary>
    public async Task<Job> GenerateAsync(Job job, IProgress<JobUpdate> progress, CancellationToken ct)
    {
        // Older jobs exposed their first series preview without yet recording the planned roster.
        if (job.CandidateIds.Count == 0 && job.FirstPreviewId != null)
            job = job with { CandidateIds = s.Store.List<Candidate>(Kinds.Candidate, job.Id).OrderBy(c => c.Rank).Select(c => c.Id).ToList() };
        if (job.CandidateIds.Count > 1)
            return await RenderJobPreviewsAsync(job, progress, ct);
        _redo = job.Options.ReuseAnalysis ? null : new(StringComparer.OrdinalIgnoreCase);
        _asrCalls = 0;
        try { return await GenerateCoreAsync(job, progress, ct); }
        finally { _redo = null; }
    }

    async Task<Job> GenerateCoreAsync(Job job, IProgress<JobUpdate> progress, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew(); var stageTimes = new Dictionary<string, double>();
        double overall = 0; var loggedTenth = -1;
        // overall never moves backwards; step = measured 0..1 of the current sub-task (null = not measurable → indeterminate bar)
        void Stage(JobStatus st, double pct, string msg, double? step = null, string? stepLabel = null)
        {
            overall = Math.Max(overall, pct);
            progress.Report(new JobUpdate(job.Id, st, Math.Round(overall, 4), msg, step is double v ? Math.Round(v, 4) : null, stepLabel));
            var tenth = step is double t ? (int)(t * 10) : -1;
            if (step == null || tenth != loggedTenth) s.Log($"[{job.Id}] {st} {overall:P0} {msg}{(step is double d ? $" — {stepLabel} {d:P0}" : "")}");
            loggedTenth = tenth;
        }
        IProgress<double> Sub(JobStatus st, double from, double to, string msg, string label) =>
            new SyncProgress<double>(v => Stage(st, from + (to - from) * Math.Clamp(v, 0, 1), msg, Math.Clamp(v, 0, 1), label));
        void Mark(string name) { stageTimes[name] = Math.Round(sw.Elapsed.TotalSeconds, 2); sw.Restart(); }

        var project = s.Store.Get<Project>(Kinds.Project, job.ProjectId) ?? throw new PipelineException("E-NOT-FOUND", "プロジェクトがありません");
        var assets = s.Store.Assets(project.Id);
        var main = AssetRoles.Master(assets) ?? throw new PipelineException("E-ING-UNSUPPORTED", "素材が登録されていません");
        var rights = s.Store.List<RightsConfirmation>(Kinds.Rights, project.Id).Select(r => r.AssetId).ToHashSet();
        if (assets.Any(a => !rights.Contains(a.Id))) throw new PipelineException("E-RIGHTS-REQUIRED", "素材の権利確認が完了していません");
        var preset = s.Presets[job.PresetIds[0]];
        if (!preset.Available) throw new PipelineException("E-PRESET-UNAVAILABLE", $"{preset.Name} は未対応です: {preset.UnavailableReason}");
        job = job with { Options = preset.Apply(job.Options) };
        var warnings = new List<string>();
        // "パターンに任せる" with music registered for this project (its own, or shared ones it uses): the music was supplied on purpose,
        // so it is always used, chosen per scene, even when the pattern itself would run without BGM
        if (EffectiveBgm(job.Options.Bgm, RegisteredBgm(project.Id).Count) is { } effectiveBgm && effectiveBgm != job.Options.Bgm)
        {
            job = job with { Options = job.Options with { Bgm = effectiveBgm } };
            warnings.Add($"BGM: 登録済みの BGM {RegisteredBgm(project.Id).Count} 曲から、場面に合わせて選びました");
        }
        bool bare = job.Options.SkipAnalysis;
        if (bare)
        {
            if (job.Options.IsSeries || preset.Short) throw new PipelineException("E-BARE-UNSUPPORTED", "「解析しない」は、前編・後編の分割やショート動画のパターンでは使えません");
            if (preset.Planner is "pip" or "demo") throw new PipelineException("E-BARE-UNSUPPORTED", $"「{preset.Name}」は画面とカメラの解析が必要なため、「解析しない」では使えません");
            job = job with { Options = BareOptions(job.Options, BodyTrimmer.Main(assets) ?? main) };
            warnings.Add("解析しない: 書き起こし・映像の解析・AI を使わず、素材をそのまま本編にしました。字幕・BGM・効果音は付きません。不要な区間は「確認・修正」の「区間を削除」で除けます");
        }
        var used = new List<SourceAsset> { main };
        if (preset.Planner == "switch")
        {
            if (assets.Count < 2) throw new PipelineException("E-SWT-ASSETS", "複数カメラの切り替えには、2 つ以上の素材（カメラ）を追加してください");
            used = assets.OrderBy(a => a.Id == main.Id ? 0 : 1).ToList();
        }
        else if (preset.Planner is "screen" or "demo") used = assets.OrderBy(a => a.Id == main.Id ? 0 : 1).ToList();
        else if (preset.Planner == "pip")
        {
            var screens = AssetRoles.Screens(assets);
            var presenter = AssetRoles.Presenter(assets);
            var anchors = preset.Screen?.SplitAnchors == true ? AssetRoles.Anchors(assets) : [];
            if (presenter == null || screens.Count == 0 && anchors.Count < 2)
                throw new PipelineException("E-PIP-ASSETS", anchors.Count > 0
                    ? "話し手のカメラ（役割「メイン」または「カメラA」）と、役割を「画面」にした素材、またはキャスター 2 人以上のカメラ（「メイン」「カメラA」「カメラB」）を指定してください"
                    : "話し手のカメラ（役割「メイン」または「カメラA」）と、役割を「画面」にした素材を指定してください");
            used = assets.Where(a => a.Id == main.Id || a.Id == presenter.Id || screens.Any(x => x.Id == a.Id) || anchors.Any(x => x.Id == a.Id))
                .OrderBy(a => a.Id == main.Id ? 0 : 1).ToList();
        }
        else if (assets.Count > 1) warnings.Add("このパターンは基準の素材（最初に選んだ動画）だけを使います");
        if (job.Options.BodyTrim != null)
            used = assets.OrderBy(a => a.Id == main.Id ? 0 : 1).ToList();
        if (bare)
            used = new[] { main, BodyTrimmer.Main(assets) ?? main }.DistinctBy(a => a.Id).ToList();
        if (job.Options.BodyTrim == null && !job.Options.IsSeries && main.Media.Duration < preset.Target.Min)
            throw new PipelineException("E-SOL-INFEASIBLE", $"素材が{preset.Id}の尺の下限（{preset.Target.Min:0.#}秒）より短い");
        if (!bare && preset.HasTelop("caption") && main.Media.AudioChannels > 0 && s.Asr == null)
            throw new PipelineException("E-ASR-PROVIDER", "字幕には書き起こしが必要ですが、書き起こしサービス（Azure Speech）が設定されていません。設定を確認してください。");

        if (!bare && used.Any(a => a.MeetingRecording || a.MeetingView != null))
        {
            const string meetMsg = "会議録画から参加者の映像を除いています";
            for (int i = 0; i < used.Count; i++)
            {
                var a = used[i];
                if (!a.MeetingRecording && a.MeetingView == null) continue;
                Stage(JobStatus.Ingesting, 0.01, meetMsg);
                var v = await MeetingViewAsync(a, warnings, ct, Sub(JobStatus.Ingesting, 0.01, 0.02, meetMsg, Path.GetFileName(a.OriginalPath)));
                if (v == a) continue;
                s.Store.Put(Kinds.Asset, v.Id, v.ProjectId, v);
                used[i] = v;
                assets = assets.Select(x => x.Id == v.Id ? v : x).ToList();
                if (main.Id == v.Id) main = v;
            }
        }

        // damaged sound (periodic distortion, clipping, audible gaps) is repaired before anything is analysed: transcript, loudness and the render use the repaired sound
        for (int i = 0; i < used.Count && !bare; i++)
        {
            var a = used[i];
            var v = await AudioRepairAsync(a, warnings, ct, new SyncProgress<AudioRepairProgress>(p => Stage(JobStatus.Ingesting, 0.01 + 0.09 * p.Fraction,
                job.Options.SpeechClarity ? "音声を整えています" : "音声を自動修復しています", p.Fraction, p.Message)), job.Options.SpeechClarity);
            if (v == a) continue;
            s.Store.Put(Kinds.Asset, v.Id, v.ProjectId, v);
            used[i] = v;
            assets = assets.Select(x => x.Id == v.Id ? v : x).ToList();
            if (main.Id == v.Id) main = v;
        }

        const string proxyMsg = "解析用のプロキシを作成しています";
        bool reuse = _redo == null;
        s.Log($"[{job.Id}] analysis: {(reuse ? "reuse the cached results of earlier runs" : "redo every step from the source")}");
        bool proxyCached = reuse && File.Exists(ProxyFile(main)) && (main.Media.AudioChannels == 0 || File.Exists(Path.Combine(CacheDir(main), "audio16k.flac")));
        if (!bare) Stage(JobStatus.Ingesting, 0.02, proxyCached ? "解析用のプロキシは前回の結果を使います" : proxyMsg);
        var (proxy, audio) = bare ? ("", "") : await ProxyAsync(main, ct, Sub(JobStatus.Ingesting, 0.02, 0.1, proxyMsg, "360p プロキシと 16kHz 音声の作成"));
        // multi-source: align every other recording to the master audio (full-length search + drift fit, FR-SWT-01 / FR-ING-05)
        for (int i = 0; i < used.Count; i++)
        {
            var a = used[i];
            if (a.Id == main.Id) continue;
            string name = Path.GetFileName(a.Path);
            // older versions measured one 90 s window (no drift, no late-start search) → measure again; manual offsets are kept (also when redoing the analysis)
            bool manual = a.SyncMethod == "manual" || a.SyncMethod == null && a.SyncConfidence == SyncResult.Manual;
            if (!bare && !manual && (a.SyncConfidence == null || a.SyncMethod == null || !reuse))
            {
                Stage(JobStatus.Ingesting, 0.1, $"素材の時間を音声で合わせています（{name}）");
                SyncFit fit;
                if (a.Media.AudioChannels > 0 && main.Media.AudioChannels > 0) fit = await AudioSync.AlignAsync(s.Ff, main.Path, main.Media.Duration, a.Path, a.Media.Duration, ct);
                else fit = new SyncFit { Method = "none" };
                // a meeting recording's network audio shifts in steps, so no straight line agrees; trace the delay instead (screen sources only)
                List<SyncAnchor> map = [];
                if (!fit.Reliable && fit.Method == "audio" && a.Role == AssetRole.Screen)
                {
                    map = await AudioSync.MapAsync(s.Ff, main.Path, main.Media.Duration, a.Path, a.Media.Duration, fit.Offset, ct);
                    s.Log($"[{job.Id}] sync map {name}: {map.Count} anchors" + (map.Count > 0 ? $", delay {map.Min(p => p.D):F3}…{map.Max(p => p.D):F3}s" : ""));
                    if (map.Count > 0) fit = fit with { Offset = map.OrderBy(p => p.D).ElementAt(map.Count / 2).D, DriftPpm = 0, Method = "audio-map", Windows = map.Count, Agreeing = map.Count };
                }
                if (!fit.Reliable && fit.Method != "audio-map" && await AudioSync.FromMetadataAsync(s.Ff, main.Path, main.Media.Duration, a.Path, a.Media.Duration, ct) is { } meta) fit = meta;
                a = a with
                {
                    SyncOffset = fit.Method is "audio" or "metadata" or "audio-map" ? Math.Round(fit.Offset, 4) : 0, SyncDriftPpm = fit.Method == "audio" ? fit.DriftPpm : 0,
                    SyncConfidence = Math.Round(fit.Confidence, 1), SyncMethod = fit.Reliable || fit.Method is "metadata" or "audio-map" ? fit.Method : "none",
                    SyncResidualMs = fit.Method == "audio" ? fit.ResidualMs : null, SyncWindows = fit.Method is "audio" or "audio-map" ? $"{fit.Agreeing}/{fit.Windows}" : null,
                    SyncMap = map,
                };
                s.Store.Put(Kinds.Asset, a.Id, a.ProjectId, a); used[i] = a;
                s.Log($"[{job.Id}] sync {name}: {fit.Method} offset {fit.Offset:F4}s drift {fit.DriftPpm:F1}ppm conf {fit.Confidence:F0} windows {fit.Agreeing}/{fit.Windows} residual {fit.ResidualMs:F2}ms");
            }
            switch (a.SyncMethod)
            {
                case "audio":
                    break;
                case "audio-map":
                    warnings.Add($"{name} は音声の遅れが一定でない（会議録画など）ため、区間ごとに測った遅れ（{a.SyncMap.Min(p => p.D):+0.00;-0.00}〜{a.SyncMap.Max(p => p.D):+0.00;-0.00} 秒）で合わせました");
                    break;
                case "metadata":
                    warnings.Add($"{name} は音声で同期できないため、撮影日時（メタデータ）で合わせました（{a.SyncOffset:+0.0;-0.0} 秒、誤差 ±1 秒程度）。ずれていれば「ずれ(秒)」で直せます");
                    break;
                case "manual":
                    break;
                default:
                    if (a.SyncMethod == null && a.SyncConfidence == SyncResult.Manual) break;
                    if (a.Media.AudioChannels == 0 || main.Media.AudioChannels == 0)
                    {
                        warnings.Add($"{name} は音声も撮影日時もないため同期できません。開始が同時として扱います（ずれていれば「ずれ(秒)」で直せます）");
                        break;
                    }
                    warnings.Add($"{name} の音声が基準映像と一致しません（信頼度 {a.SyncConfidence}）。この素材は使いません");
                    used.RemoveAt(i--);
                    break;
            }
        }
        if (preset.Planner == "pip")
        {
            if (used.Any(a => a.Id != main.Id && a.SyncMethod is not ("audio" or "audio-map" or "manual")))
                throw new PipelineException("E-PIP-SYNC", "映像を音声で同期できませんでした。同期結果を確認し、必要なら「ずれ(秒)」を指定してください");
            if (AssetRoles.Presenter(used) == null || AssetRoles.Screens(used).Count == 0 && (preset.Screen?.SplitAnchors != true || AssetRoles.Anchors(used).Count < 2))
                throw new PipelineException("E-PIP-SYNC", "話し手のカメラまたは画面の音声を同期できず、使えませんでした。同じ場面を録画した素材を選んでください");
        }
        if (preset.Planner == "pip")
            for (int i = 0; i < used.Count; i++)
            {
                if (used[i].Role != AssetRole.Screen) continue;
                var scr = used[i];
                // no scenes chosen by hand: show the screen while it is changing (typing, slides, scrolling) and a few seconds after
                var auto = scr.PipScenes.Count > 0 ? [] : ScreenScenes.Auto(await ScreenActivity.AnalyzeAsync(s.Ff, (await ProxyAsync(scr, ct)).Item1,
                    Path.Combine(CacheDir(scr), ScreenActivityFile), ct, Redo(Path.Combine(CacheDir(scr), ScreenActivityFile))), scr.Media.Duration);
                // a meeting recording without its participants: only while the screen was shared does the crop show it
                if (scr.MeetingView is { Shares.Count: > 0 } mv && mv.Coverage < 0.999)
                    auto = auto.SelectMany(x => mv.Shares.Where(sh => sh.T1 > x.T0 && sh.T0 < x.T1).Select(sh => new Interval(Math.Max(x.T0, sh.T0), Math.Min(x.T1, sh.T1))))
                        .Where(x => x.T1 - x.T0 >= 1).ToList();
                if (!auto.SequenceEqual(scr.AutoPipScenes)) scr = scr with { AutoPipScenes = auto };
                if (scr.EffectiveScenes.Count == 0) throw new PipelineException("E-PIP-SCENES", $"{Path.GetFileName(scr.Path)} に使える画面のシーンがありません。使うシーンを選んでください");
                if (scr.PipScenes.Count == 0) warnings.Add($"{Path.GetFileName(scr.Path)}: 使うシーンを選んでいないため、画面の動きと発話から {scr.AutoPipScenes.Sum(x => x.Length):0.#} 秒分を自動で選びました");
                // meeting recordings frame the shared slide with black bars and participant tiles: show only the content
                var content = await ScreenScenes.ContentAsync(s.Ff, scr, ct);
                if (content != null) warnings.Add($"{Path.GetFileName(scr.Path)}: 資料部分（{content.W}×{content.H}）だけを表示します。会議アプリの黒帯や参加者の映像は除きます");
                scr = scr with { PipContent = content };
                if (scr.Deck is { } deck)
                {
                    var missing = deck.Slides.Where(x => !File.Exists(x.Path)).ToList();
                    if (missing.Count > 0) throw new PipelineException("E-DECK", "スライドの画像が見つかりません。副画面のスライド資料を追加し直してください");
                    var slides = await SlideDecks.AnalyzeAsync(s.Ff, scr, Path.Combine(s.DataDir, "cache", scr.Sha256, scr.ViewFolder), ct);   // shared with the scene-split API
                    if (!slides.Spans.SequenceEqual(scr.SlideSpans)) scr = scr with { SlideSpans = slides.Spans };
                    double inScenes = scr.EffectiveScenes.Sum(sc => scr.SlideSpans.Where(p => p.T1 > sc.T0 && p.T0 < sc.T1).Sum(p => Math.Min(sc.T1, p.T1) - Math.Max(sc.T0, p.T0)));
                    warnings.Add(inScenes > 0
                        ? $"選んだシーンのうち {inScenes:0.#} 秒はスライド資料（{Path.GetFileName(deck.Path)}）と一致したため、録画の代わりに資料の高解像度画像を表示します"
                        : "スライド資料が、選んだシーンの画面と一致しませんでした（録画のまま表示します）。資料が録画と同じ版か確認してください");
                }
                if (scr != used[i]) { used[i] = scr; s.Store.Put(Kinds.Asset, scr.Id, scr.ProjectId, scr); }
            }
        if (preset.Planner == "switch" && used.Count < 2) throw new PipelineException("E-SWT-SYNC", "カメラの音声を同期できませんでした。同じ場面を撮影した素材を選んでください");
        if (job.Options.BodyTrim != null)
        {
            var picture = BodyTrimmer.Main(assets);
            foreach (var a in used.Where(a => a.Id != main.Id && a.Id != picture?.Id && a.SyncMethod is not ("audio" or "audio-map" or "manual")).ToList())
            {
                warnings.Add($"{Path.GetFileName(a.Path)} は同期が未確定のため、本編には使いません。ずれを手動指定してください。");
                used.Remove(a);
            }
            if (picture == null || used.All(a => a.Id != picture.Id))
                throw new PipelineException("E-TRIM-SYNC", "主動画を同期できませんでした。音声の元とのずれを手動指定してください。");
        }
        Mark("ingest");

        bool trCached = reuse && main.Media.AudioChannels > 0 && s.Asr != null && File.Exists(TranscriptFile(main, DictionaryFor(project.Id)));
        Stage(JobStatus.Transcribing, 0.15, bare ? "解析しない設定のため、書き起こしと解析は行いません" : s.Asr == null ? "書き起こしは無効です" : trCached ? "書き起こしは前回の結果を使います（費用はかかりません）"
            : s.Asr.Name == AzureFastTranscriber.MaiName ? "書き起こしています（MAI-Transcribe-2.5）" : "書き起こしています（Azure AI Speech）");
        Transcript tr;
        if (bare) tr = BareTranscript(main, LanguageFor(main));
        else
        {
            try { tr = await TranscriptAsync(main, audio, ct); }
            catch (AsrException ex) { throw new PipelineException("E-ASR-PROVIDER", "書き起こしに失敗しました: " + ex.Message, ex); }
        }
        if (!bare && tr.Words.Count == 0 && main.Media.AudioChannels > 0 && s.Asr != null) warnings.Add("発話が検出されませんでした");
        if (s.Asr?.Name == AzureFastTranscriber.MaiName && tr.Provider == AzureFastTranscriber.StandardName)
            warnings.Add("Speech の接続先が MAI-Transcribe-2.5 に対応していない（リージョン外か、録音が 2 時間・250 MB 以上）ため、標準モデルで書き起こしました");
        // series cuts are placed between sentences: restore sentence ends the recogniser ran together (「…と思います　あともう一個…」)
        if (!bare) tr = await ResolveTermsAsync(main, tr, warnings, (st, pct, msg) => Stage(st, pct, msg), ct);
        if (job.Options.IsSeries) tr = SplitCues.Resegment(tr);
        Mark("transcribe");

        const string sigMsg = "ショット・音量・無音を解析しています";
        if (!bare) Stage(JobStatus.Analyzing, 0.35, reuse && File.Exists(Path.Combine(CacheDir(main), SignalsFile)) ? "ショット・音量・無音は前回の解析結果を使います" : sigMsg);
        var sig = bare ? new SignalSet() : await SignalsAsync(main, proxy, main.Media.AudioChannels > 0 ? audio : null, ct, Sub(JobStatus.Analyzing, 0.35, 0.43, sigMsg, "ショットの切り替わり検出"));
        // laughter is only needed when planning; an external detector (minutes) runs while the AI selects
        var laughsTask = bare ? Task.FromResult(new List<Interval>()) : LaughsAsync(main, tr, sig, audio, ct);
        if (!bare && preset.Planner == "switch") await AutoAssignSpeakersAsync(used, main, tr, warnings, ct);
        else if (!bare && preset.Planner == "pip" && preset.Screen?.SplitAnchors == true && AssetRoles.Anchors(used) is { Count: >= 2 } anchorCams)
        {
            // split screen: the box of the anchor who is talking is highlighted, so each camera needs its speaker (mic levels)
            await AutoAssignSpeakersAsync(anchorCams, main, tr, warnings, ct);
            foreach (var u in anchorCams) used[used.FindIndex(x => x.Id == u.Id)] = u;
        }
        ScreenContext? screen = null;
        if (!bare && preset.Planner is "screen" or "demo")
        {
            Stage(JobStatus.Analyzing, 0.43, preset.Planner == "demo" ? "画面収録の操作を見つけています" : "画面収録と話し手のカメラを見分けています");
            screen = await AnalyzeScreenAsync(used, main, proxy, warnings, ct);
        }
        Mark("signals");

        BgmTrack? bgm = null;
        IReadOnlyList<BgmTrack>? bgmPool = null;
        var bgmId = PlanBuilder.ResolveBgmId(preset, job.Options);
        if (s.Audio != null && (job.Options.SceneCards || job.Options.Tsukkomi || job.Options.Sfx)) await s.Audio.EnsureAsync(ct);
        if (job.Options.Bgm == "scene")
        {
            Stage(JobStatus.Analyzing, 0.44, "BGM の音量と曲の勢いを測っています");
            bgmPool = await BgmPoolAsync(project.Id, ct);
            if (bgmPool.Count == 0) throw new PipelineException("E-BGM-NOTFOUND", "シーンに合わせて選べる BGM がありません");
            // a beat-synced edit follows one track: the most energetic one with a detectable tempo
            if (preset.Planner == "beat")
                bgm = await AnalyzedBgmAsync(bgmPool.Where(t => t.Analysis!.Bpm > 0).OrderByDescending(t => t.Analysis!.Energy).FirstOrDefault() ?? bgmPool[0], ct);
        }
        else if (bgmId != null)
        {
            if (s.Audio != null) await s.Audio.EnsureAsync(ct);
            var t0 = FindBgm(bgmId) ?? throw new PipelineException("E-BGM-NOTFOUND", $"BGM「{bgmId}」が見つかりません");
            if (t0.Source != "library" && !t0.RightsConfirmed) throw new PipelineException("E-RIGHTS-REQUIRED", "BGM の権利確認が完了していません");
            t0 = await MeasuredBgmAsync(t0, ct);
            bgm = preset.Planner == "beat" || t0.Bpm <= 0 ? await AnalyzedBgmAsync(t0, ct) : t0;
        }

        Stage(JobStatus.Selecting, 0.45, job.Options.IsSeries ? (s.Llm == null ? "話題の切れ目を書き起こしから探しています" : $"AI が話題の切れ目と章を探しています（{s.Llm.Model}）")
            : preset.Planner == "speed" ? "早送りに向く区間を探しています" : preset.Planner == "demo" ? "ライブデモの区間を探しています" : s.Llm == null ? "音声の盛り上がりから選んでいます" : $"AI がハイライトを選んでいます（{s.Llm.Model}）");
        var exclude = job.ExcludeCandidateIds.Select(id => s.Store.Get<Candidate>(Kinds.Candidate, id)).Where(c => c != null).SelectMany(c => c!.Segments).ToList();
        SelectionOutcome outcome;
        var seriesParts = new Dictionary<string, SeriesPart>();
        BodyWindow? window = null;
        if (job.Options.BodyTrim is { } trim)
        {
            var picture = BodyTrimmer.Main(used) ?? throw new PipelineException("E-TRIM-RANGE", "主動画がありません。");
            Interval body;
            try { body = BodyTrimmer.MasterRange(trim, picture, main); }
            catch (PlanException ex) { throw new PipelineException(ex.Code, ex.Message, ex); }
            window = new BodyWindow(body);
            foreach (var a in used.Where(a => a.Id != picture.Id))
            {
                double lo = a.CameraTime(body.T0, main.Id), hi = a.CameraTime(body.T1, main.Id);
                warnings.Add($"{Path.GetFileName(a.Path)}: 本編に対応する素材内時刻 {lo:0.###}〜{hi:0.###} 秒"
                    + (lo < 0 || hi > a.Media.Duration ? "（範囲外では主動画だけを使います）" : ""));
            }
        }
        if (job.Options.IsSeries)
        {
            var seriesLaughs = await laughsTask;
            var (o, partsById) = await SelectSeriesAsync(window?.Slice(tr) ?? tr, window?.Slice(sig) ?? sig, preset, main,
                job.Options.PartMinutes, job.Options.Parts, window?.Slice(seriesLaughs) ?? seriesLaughs, warnings, ct, window);
            outcome = o; seriesParts = partsById;
        }
        else if (window != null && !preset.Short)
        {
            outcome = new SelectionOutcome([new Candidate
            {
                Id = "body", Rank = 1, Segments = [window.Range], Source = "manual",
                Reason = "主動画で指定した本編全体を保持します。冒頭・末尾以外は削除しません。",
            }], "none", 0, 0, false, [], 0, 0);
        }
        else if (preset.Planner == "speed")
        {
            var spans = SpeedPlanner.Candidates(tr, sig, main.Media, preset).Where(c => exclude.Count == 0 || exclude.All(e => Math.Min(c.Segments[0].T1, e.T1) - Math.Max(c.Segments[0].T0, e.T0) < 0.5 * c.Segments[0].Length)).ToList();
            outcome = new SelectionOutcome(spans, "none", 0, 0, true, [], 0, 0);
        }
        else if (preset.Planner == "demo")
        {
            var scr = used.FirstOrDefault(a => a.Id == screen!.ScreenAssetId) ?? main;
            var spans = DemoPlanner.Candidates(screen!, scr, main, tr, preset).Where(c => exclude.Count == 0 || exclude.All(e => Math.Min(c.Segments[0].T1, e.T1) - Math.Max(c.Segments[0].T0, e.T0) < 0.5 * c.Segments[0].Length)).ToList();
            if (spans.Count == 0) throw new PipelineException("E-DEMO-NOOPS", "画面を操作している区間が見つかりませんでした。画面収録の素材（役割「画面」）を選んでください");
            outcome = new SelectionOutcome(spans, "none", 0, 0, true, [], 0, 0);
        }
        else
        {
            var selector = new SelectionService(s.Llm, s.Log, s.SelectionCharBudget);
            var instruction = job.Instruction;
            var pipWindows = preset.Planner == "pip" ? PipPlanner.SceneWindows(main, AssetRoles.Screens(used)) : [];
            if (pipWindows.Count > 0)
                instruction = (string.IsNullOrWhiteSpace(instruction) ? "" : instruction + "\n")
                    + $"副画面（資料）が映るのは次の時間帯だけです。この時間帯の会話を含む候補にしてください: {string.Join(", ", pipWindows.Select(w => $"{w.T0:F1}-{w.T1:F1}"))}";
            // a meeting recording used without its participants shows the shared screen only while it was shared
            else if (preset.Planner != "pip" && main.MeetingView is { Coverage: < 0.9, Shares: { Count: > 0 and <= 40 } shares })
                instruction = (string.IsNullOrWhiteSpace(instruction) ? "" : instruction + "\n")
                    + $"画面共有が映るのは次の時間帯だけです。できるだけこの時間帯から候補を選んでください: {string.Join(", ", shares.Select(w => $"{w.T0:F1}-{w.T1:F1}"))}";
            int want = preset.Short ? job.Options.ShortCount : SelectionService.PresentCount;
            outcome = await selector.SelectAsync(window?.Slice(tr) ?? tr, window?.Slice(sig) ?? sig, preset,
                window?.Range.Length ?? main.Media.Duration, instruction, window?.Slice(exclude) ?? exclude, ct, job.Options.Scope, want);
            if (window != null)
                outcome = outcome with { Candidates = outcome.Candidates.Select(c => c with { Segments = c.Segments.Select(window.Absolute).ToList() }).ToList() };
            if (preset.Planner == "pip" && pipWindows.Count > 0)
            {
                var (pref, built) = PipPlanner.PreferScenes(outcome.Candidates, pipWindows, tr, sig, preset, main.Media.Duration);
                if (built) warnings.Add("選ばれた区間が副画面の選択シーンと重ならないため、選択シーンの前後の会話で候補を作りました");
                else if (pref.Count < outcome.Candidates.Count) warnings.Add($"副画面の選択シーンと重ならない候補 {outcome.Candidates.Count - pref.Count} 件を除きました");
                outcome = outcome with { Candidates = pref };
            }
        }
        warnings.AddRange(outcome.Warnings);
        Mark("select");

        // faces are analysed only inside the ranges that will be used (2 fps from the proxy), then cached
        var faces = new Dictionary<string, List<FaceSample>>();
        if (!bare && s.Faces is { Available: true } fs)
        {
            Stage(JobStatus.Analyzing, 0.55, "顔の位置を解析しています");
            foreach (var a in used.Where(a => a.Media.Width > 0))
            {
                var ranges = outcome.Candidates.SelectMany(c => c.Segments).Select(x => new Interval(Math.Max(0, a.CameraTime(x.T0, main.Id)), a.CameraTime(x.T1, main.Id))).ToList();
                var apx = a.Id == main.Id ? proxy : (await ProxyAsync(a, ct)).Item1;
                faces[a.Id] = await fs.AnalyzeAsync(apx, ranges, Path.Combine(CacheDir(a), "faces.json"), ct, refresh: !reuse);
                // Zoom / Meet can lay the active speaker's thumbnail over the shared screen itself: that cannot be cropped away
                if (a.MeetingView != null && faces[a.Id] is { Count: >= 10 } fsmp && fsmp.Count(x => x.Boxes.Count > 0) > 0.2 * fsmp.Count)
                    warnings.Add($"{Path.GetFileName(a.OriginalPath)}: 画面共有の中に人の顔が映っています（会議アプリが共有画面の上に重ねた話し手の映像など）。気になる場合は、会議アプリの表示を変えて録画した素材を使ってください");
            }
            Mark("faces");
        }
        var speakerFaces = bare ? null : await AnalyzeSpeakerFacesAsync(preset, job, main, used, tr, faces, warnings, ct);

        var laughs = await laughsTask;

        Stage(JobStatus.Planning, 0.6, "編集計画を作成しています");
        var candidates = new List<Candidate>();
        var summaryErrors = new List<string>();
        foreach (var c0 in outcome.Candidates)
        {
            var cid = $"{job.Id}_{c0.Id}";
            (EditPlan plan, List<string> notes) built;
            try { built = await BuildPlanAsync(c0 with { Id = cid }, tr, sig, preset, main, used, project.Id, job, faces, bgm, null, ct, laughs, seriesParts.GetValueOrDefault(c0.Id), screen, bgmPool, speakerFaces); }
            catch (PlanException ex)
            {
                var message = $"{c0.Id}: {ex.Message}";
                warnings.Add(message);
                if (ex.Code == "E-TELOP-SUMMARY") summaryErrors.Add(message);
                continue;
            }
            var (plan, notes) = built;
            var segments = CandidateValidator.MergeOverlaps(plan.Timeline.Select(c => new Interval(c.MasterIn, c.MasterOut)).ToList(), 0);
            if (candidates.Any(c => CandidateValidator.IoU(c.Segments, segments) > 0.5))
            {
                warnings.Add($"{c0.Id}: 編集後の区間が他の候補と重なるため除外しました");
                continue;
            }
            if (preset.HasTelop("ticker") && s.Llm is IWebSearch search && tr.Sentences.Count > 0)
            {
                Stage(JobStatus.Planning, 0.6, $"速報帯の最新情報を Web 検索しています（{search.Name}）");
                var (ticker, tickerNotes) = await NewsTickerService.FetchAsync(search, tr, segments, plan.Language, DateTimeOffset.Now, ct);
                plan = plan with { Ticker = ticker };
                notes = [.. notes, .. tickerNotes];
                s.Log($"[{job.Id}] ticker {c0.Id}: {ticker?.Items.Count ?? 0} items via {search.Name}");
            }
            else if (preset.HasTelop("ticker") && s.Llm != null && candidates.Count == 0)
                warnings.Add("速報帯: 設定中の AI 接続は Web 検索に対応していないため、速報帯は付けません");
            else if (preset.HasTelop("ticker") && s.Llm == null && candidates.Count == 0)
                warnings.Add("速報帯: AI 接続が未設定のため、Web 検索による速報帯は付けません");
            Stage(JobStatus.Planning, 0.6 + 0.05 * candidates.Count / outcome.Candidates.Count,
                "自動チェックの修正をしています", stepLabel: "自動チェックの修正をしています");
            var repair = await QaRepair.RunAsync(QaContextFor(plan), null, bare ? null : s.Llm, ct, deferAiOverflow: false);
            plan = repair.Plan;
            if (repair.Changes.Count > 0)
                notes.Add($"{c0.Id}: 自動修復で {repair.Changes.Count} 件の変更を適用しました");
            var pending = repair.After.FirstOrDefault(q => q.CheckId == "H-08")?.Items?.Count ?? 0;
            if (pending > 0)
                warnings.Add($"{c0.Id}: 内容の確認・承認待ち {pending} 件。自動修復の失敗ではありません");
            var manual = repair.After.Where(q => q.CheckId != "H-08" && q.Status is QaStatus.Fail or QaStatus.Warn)
                .Select(q => (q.CheckId, Count: q.Items is { Count: > 0 } items
                    ? items.Count(i => QaRepair.RequiresManual(q.CheckId, i))
                    : QaAdvisor.IsRepairable(q.CheckId) ? 0 : 1)).Where(x => x.Count > 0).ToList();
            if (manual.Count > 0)
                warnings.Add($"{c0.Id}: 素材・設定などの確認が必要な指摘 {manual.Sum(x => x.Count)} 件（{string.Join(" / ", manual.Select(x => $"{x.CheckId}: {x.Count}"))}）。推奨修正は「自動チェック」を確認してください");
            var remaining = repair.Skipped.GroupBy(x => x.CheckId).ToList();
            if (remaining.Count > 0)
                warnings.Add($"{c0.Id}: 自動修復の対象で残った指摘 {remaining.Sum(g => g.Count())} 件（{string.Join(" / ", remaining.Select(g => $"{g.Key}: {g.Count()}"))}）。「自動チェック」で該当箇所を確認してください");
            if (repair.Changes.Count > 0 || repair.Skipped.Count > 0 || pending > 0 || manual.Count > 0)
                s.Log($"[{job.Id}] auto-repair {c0.Id}: {repair.Changes.Count} edits, {pending} to approve, {manual.Sum(x => x.Count)} manual, {repair.Skipped.Count} unresolved");
            s.Store.Put(Kinds.EditPlan, plan.EditplanId, project.Id, plan);
            var cand = c0 with { Id = cid, Rank = candidates.Count + 1, Segments = segments, EditPlanId = plan.EditplanId, Notes = [.. c0.Notes, .. notes], Series = plan.Series };
            candidates.Add(cand);
            s.Store.Put(Kinds.Candidate, cid, job.Id, cand);
        }
        if (summaryErrors.Count > 0 && (candidates.Count == 0 || seriesParts.Count > 0 && candidates.Count != seriesParts.Count))
            throw new PipelineException("E-TELOP-SUMMARY", "概要文の作成に失敗しました: " + string.Join(" / ", summaryErrors));
        if (candidates.Count == 0 && preset.Planner == "pip")
            throw new PipelineException("E-PIP-SCENES", "選択シーンと会話が重なる候補を作成できませんでした: " + string.Join(" / ", warnings.TakeLast(3)));
        if (candidates.Count == 0) throw new PipelineException("E-SOL-INFEASIBLE", "条件を満たす区間が見つかりませんでした。別のパターンを試してください。");
        if (seriesParts.Count > 0 && candidates.Count != seriesParts.Count) throw new PipelineException("E-SOL-INFEASIBLE", "一部のパートの編集計画を作れませんでした: " + string.Join(" / ", warnings.TakeLast(seriesParts.Count - candidates.Count)));
        int presented = preset.Short ? job.Options.ShortCount : SelectionService.PresentCount;
        if ((window == null || preset.Short) && !job.Options.IsSeries && candidates.Count < presented)
            warnings.Add($"条件を満たす重複しない区間が{candidates.Count}件だけのため、候補は{candidates.Count}本です（希望{presented}本）。重複する区間や条件外の区間は追加しません");
        Mark("plan");

        var cost = new CostEstimate(_asrCalls > 0 ? Math.Round(tr.Duration / 60, 1) : 0, outcome.InputTokens, outcome.OutputTokens,
            Math.Round((_asrCalls > 0 ? tr.Duration / 3600 * s.Pricing.AsrJpyPerHour : 0) + outcome.InputTokens / 1e6 * s.Pricing.LlmInJpyPer1M + outcome.OutputTokens / 1e6 * s.Pricing.LlmOutJpyPer1M, 2),
            Pricing.Basis + "（実績）");
        if (outcome.FullTextChars > 0 && outcome.SentChars > 0)
            s.Log($"[{job.Id}] LLM input chars {outcome.SentChars}/{outcome.FullTextChars} ({100.0 * outcome.SentChars / outcome.FullTextChars:F0}%)");
        return await RenderJobPreviewsAsync(job with
        {
            CandidateIds = candidates.Select(c => c.Id).ToList(),
            LlmModel = outcome.Model, PromptVersion = seriesParts.Count > 0 ? SeriesPromptVersion : SelectionPrompt.Version,
            StageSeconds = stageTimes, Cost = cost, Warnings = warnings,
        }, progress, ct);
    }

    async Task<Job> RenderJobPreviewsAsync(Job job, IProgress<JobUpdate> progress, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var candidates = job.CandidateIds.Select(id => s.Store.Get<Candidate>(Kinds.Candidate, id)
            ?? throw new PipelineException("E-NOT-FOUND", "プレビューを作成する候補がありません")).ToList();
        var fractions = candidates.Select(c => c.PreviewRenderId != null ? 1d : 0d).ToArray();
        string? firstPreviewId = job.FirstPreviewId ?? (candidates.Count > 1 ? candidates[0].PreviewRenderId : null);
        var previewProgress = new Lock();
        bool series = candidates[0].Series != null;
        int concurrency = series && candidates.Count > 2 ? s.SeriesPreviewConcurrency : 1;
        // Freeze the roster before opening any plan for editing. Resuming must never rebuild an exposed plan.
        progress.Report(new JobUpdate(job.Id, JobStatus.Previewing, Math.Round(0.65 + 0.3 * fractions.Average(), 4),
            "プレビューを作成しています", FirstPreviewId: firstPreviewId) { PlannedJob = candidates.Count > 1 ? job : null });
        async Task RenderCandidate(int i, CancellationToken token)
        {
            var candidate = candidates[i];
            if (candidate.PreviewRenderId != null) return;
            var label = series ? $"{candidate.Series?.Label} {i + 1}/{candidates.Count}" : $"{i + 1}/{candidates.Count}";
            var msg = series ? $"プレビューを作成しています（{label}・長いので数分かかります）" : $"プレビューを作成しています（{label}）";
            int loggedTenth = -1;
            void Report(double fraction, string? step = null, string? ready = null)
            {
                lock (previewProgress)
                {
                    if (ready != null) firstPreviewId = ready;
                    fractions[i] = Math.Max(fractions[i], fraction);
                    var combined = fractions.Average();
                    var parallel = concurrency == 2 && i > 0;
                    var stepProgress = parallel ? combined : fractions[i];
                    var stepLabel = parallel ? "全話のプレビュー" : step == null ? $"プレビュー {label}" : $"プレビュー {label}: {step}";
                    var overall = Math.Round(0.65 + 0.3 * combined, 4);
                    progress.Report(new JobUpdate(job.Id, JobStatus.Previewing, overall,
                        parallel ? "プレビューを並列で作成しています" : msg, Math.Round(stepProgress, 4), stepLabel, firstPreviewId));
                    var tenth = (int)(stepProgress * 10);
                    if (tenth != loggedTenth) s.Log($"[{job.Id}] {JobStatus.Previewing} {overall:P0} {msg} — {stepLabel} {stepProgress:P0}");
                    loggedTenth = tenth;
                }
            }
            Report(0);
            var plan = candidate.EditPlanId is { } ep ? s.Store.Get<EditPlan>(Kinds.EditPlan, ep) : null;
            if (plan == null) throw new PipelineException("E-NOT-FOUND", "プレビューを作成する編集計画がありません");
            var render = await RenderAsync(plan, preview: true, token, progress: new SyncProgress<(double Progress, string Step)>(p => Report(p.Progress, p.Step)));
            s.Store.Put(Kinds.Candidate, candidate.Id, job.Id, candidate with { PreviewRenderId = render.Id });
            Report(1, ready: candidates.Count > 1 && i == 0 ? render.Id : null);
        }
        await RenderPreviewsAsync(candidates.Count, concurrency, RenderCandidate, ct);
        return job with
        {
            Status = JobStatus.Ready, Progress = 1, Message = series ? $"{candidates.Count} 本のシリーズ（{string.Join("・", candidates.Select(c => c.Series?.Label))}）ができました" : $"{candidates.Count} 件の候補ができました",
            FirstPreviewId = firstPreviewId,
            StageSeconds = new(job.StageSeconds) { ["preview"] = Math.Round(sw.Elapsed.TotalSeconds, 2) },
        };
    }

    internal static async Task RenderPreviewsAsync(int count, int concurrency, Func<int, CancellationToken, Task> render, CancellationToken ct)
    {
        if (concurrency == 1 || count < 3)
        {
            for (int i = 0; i < count; i++)
            {
                ct.ThrowIfCancellationRequested();
                await render(i, ct);
            }
            return;
        }
        ct.ThrowIfCancellationRequested();
        await render(0, ct);
        await Parallel.ForEachAsync(Enumerable.Range(1, count - 1),
            new ParallelOptions { MaxDegreeOfParallelism = concurrency, CancellationToken = ct },
            async (i, token) => await render(i, token));
    }

    public const string SeriesPromptVersion = "series-1.2.0";

    /// <summary>Series mode: chapters (AI, or TextTiling without AI) → split into exactly <paramref name="parts"/> parts, or parts of about <paramref name="partMinutes"/> → one candidate per part, in order.</summary>
    async Task<(SelectionOutcome, Dictionary<string, SeriesPart>)> SelectSeriesAsync(Transcript tr, SignalSet sig, Preset preset, SourceAsset main, double? partMinutes, int? parts0, IReadOnlyList<Interval> laughs, List<string> warnings, CancellationToken ct, BodyWindow? window)
    {
        if (preset.Planner is not ("speech" or "switch" or "screen" or "pip")) throw new PipelineException("E-SERIES-PRESET", $"「{preset.Name}」は前編・後編の分割に使えません。発話を軸に編集するパターン（P1〜P4・P6・P7・P9〜P11）を選んでください");
        if (tr.Sentences.Count == 0) throw new PipelineException("E-SERIES-NOSPEECH", "前編・後編の分割は、話の切れ目を書き起こしから探します。発話のある動画を選んでください");
        ChapterOutline? outline = null;
        if (s.Llm != null)
        {
            try { outline = await SeriesPlanner.OutlineAsync(s.Llm, tr, s.Log, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { s.Log("series outline failed: " + ex.Message); }
            if (outline == null) warnings.Add("AI による章分けに失敗したため、書き起こしの語彙の変化と間から話題の切れ目を探しました");
        }
        double[]? semantic = null;
        if (s.Embedder != null)
        {
            try
            {
                var cache = Path.Combine(CacheDir(main), window == null ? "topic_embed.json" : "topic_embed_body.json");
                var vecs = await TopicEmbedding.LoadOrEmbedAsync(s.Embedder, tr, cache, ct, Redo(cache));
                if (vecs != null) semantic = TopicEmbedding.Depth(tr, vecs);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { s.Log("topic embedding failed: " + ex.Message); }
            if (semantic == null) warnings.Add("話の意味の変化の解析に失敗したため、語彙の変化と間から話題の切れ目を探しました");
        }
        outline ??= SeriesPlanner.FallbackOutline(tr, sig, semantic);
        var notes = new List<string>();
        List<SeriesPart> parts;
        try { parts = SeriesPlanner.Split(tr, sig, preset, window?.Range.Length ?? main.Media.Duration, partMinutes * 60, parts0, outline, notes, laughs, semantic); }
        catch (PlanException ex) { throw new PipelineException(ex.Code, ex.Message); }
        if (window != null) parts = parts.Select(pt => pt with { Body = window.Absolute(pt.Body) }).ToList();
        warnings.AddRange(notes);
        var cands = parts.Select(pt => new Candidate
        {
            Id = $"part{pt.Index + 1}", Rank = pt.Index + 1, Segments = [pt.Body], HookText = SeriesPlanner.HookText(pt), Headline = pt.SeriesTitle,
            EmphasisWords = pt.Emphasis, Reason = pt.Boundary, Source = "series",
        }).ToList();
        int inTok = outline.InputChars > 0 ? Pricing.EstimateTokens(outline.InputChars) : 0, outTok = outline.OutputChars;
        var outcome = new SelectionOutcome(cands, outline.Source == "llm" ? s.Llm?.Model ?? "none" : "none", inTok, outTok, outline.Source != "llm", [], tr.Sentences.Sum(x => x.Text.Length), outline.InputChars);
        return (outcome, parts.ToDictionary(pt => $"part{pt.Index + 1}"));
    }

    async Task<Dictionary<string, SpeakerFaceMap>> AnalyzeSpeakerFacesAsync(Preset preset, Job job, SourceAsset main,
        IReadOnlyList<SourceAsset> assets, Transcript transcript, IReadOnlyDictionary<string, List<FaceSample>> faces, List<string> warnings, CancellationToken ct)
    {
        var result = new Dictionary<string, SpeakerFaceMap>();
        var options = preset.Apply(job.Options);
        var shape = options.BodyTrim != null ? BodyTrimmer.Main(assets) ?? main : main;
        if (!options.PeopleFocus || preset.Planner != "speech" || preset.Reframe != "auto" ||
            !Canvas.For(shape.Media.Width, shape.Media.Height, options.Orientation).IsLandscape) return result;

        foreach (var a in assets.Where(a => a.Role is not (AssetRole.Screen or AssetRole.Wide) && !a.MeetingRecording && a.MeetingView == null))
        {
            if (!faces.TryGetValue(a.Id, out var samples) || SpeakerFaceAnalysis.StablePair(samples) == null ||
                a.Id != main.Id && a.SyncMethod is not ("audio" or "audio-map" or "manual")) continue;
            try
            {
                var proxy = (await ProxyAsync(a, ct)).proxy;
                var match = await SpeakerFaceAnalysis.AnalyzeAsync(s.Ff, proxy, a, main.Id, transcript, samples, ct);
                if (match != null) result[a.Id] = match;
            }
            catch (FFmpegException ex)
            {
                s.Log($"speaker face analysis {Path.GetFileName(a.Path)}: {ex.Message}");
                warnings.Add($"{Path.GetFileName(a.Path)}: 話者と人物の対応を解析できなかったため、1人への寄りは行いません: {ex.Message}");
            }
        }
        return result;
    }

    public async Task<(EditPlan plan, List<string> notes)> BuildPlanAsync(Candidate c, Transcript tr, SignalSet sig, Preset p, SourceAsset main, IReadOnlyList<SourceAsset> assets, string projectId, Job job,
        IReadOnlyDictionary<string, List<FaceSample>> faces, BgmTrack? bgm, IReadOnlyList<Interval>? overrideSegments, CancellationToken ct, IReadOnlyList<Interval>? bursts = null, SeriesPart? part = null, ScreenContext? screen = null,
        IReadOnlyList<BgmTrack>? bgmPool = null, IReadOnlyDictionary<string, SpeakerFaceMap>? speakerFaces = null, IReadOnlyList<PlanCut>? cuts = null)
        => await PlanBuilder.BuildAsync(new PlanRequest(c, tr, sig, p, assets, main, projectId, job, faces, bgm, job.Options.SkipAnalysis ? null : s.Llm, overrideSegments, bursts, part, BrandKitFor(projectId), screen, bgmPool,
            KeepWholeTerms(projectId).Concat(tr.Terms?.Select(t => t.Text) ?? []).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            IntroductionAssets: job.Options.SpeakerIntroduction is { Enabled: true } ? s.Store.Assets(projectId) : null, SpeakerFaces: speakerFaces,
            RecapLlm: job.Options.SkipAnalysis ? null : s.RecapLlm ?? s.Llm, Decision: job.Options.SkipAnalysis ? null : s.Decision, Cuts: cuts), ct) is var (plan, notes) && SourceViews(assets) is { Count: > 0 } views ? (plan with { SourceViews = views }, notes) : (plan, notes);

    /// <summary>"解析しない": the source as it is — its whole length (or the saved body range) as the body, nothing that needs analysis or AI.</summary>
    public static JobOptions BareOptions(JobOptions o, SourceAsset picture) => o with
    {
        BodyTrim = o.BodyTrim ?? new BodyTrim(picture.Id, 0, picture.Media.Duration),
        Bgm = "none", Sfx = false, Tsukkomi = false, SceneCards = false, SceneDescriptions = false, TodayAgenda = false, ChapterRecap = false,
        SpeakerIntroduction = null, MaskWords = [], PeopleFocus = false, MakeEngageImage = false, AudioGapCut = "keep", AudioGapIds = [],
    };

    /// <summary>The transcript a plan was made from: none for a plan generated without analysis (a cached one from another run must not give it captions or QA findings).</summary>
    public Transcript PlanTranscript(EditPlan plan, SourceAsset main) =>
        IsBare(plan) ? BareTranscript(main, plan.Language) : LoadTranscript(main, plan.Language);

    public bool IsBare(EditPlan plan) =>
        plan.Provenance.JobId is { } id && s.Store.Get<Job>(Kinds.Job, id)?.Options.SkipAnalysis == true;

    /// <summary>"解析しない": the transcript stands for no speech at all (no captions, nothing for the AI), over the source's whole length.</summary>
    public static Transcript BareTranscript(SourceAsset main, string language) =>
        new() { Provider = "none", Language = language, Duration = main.Media.Duration };

    /// <summary>The picture each meeting recording was planned on: its crop ("meeting-x_y_w_h"), or "" for the frame as registered.</summary>
    static Dictionary<string, string> SourceViews(IEnumerable<SourceAsset> assets) =>
        assets.Where(a => a.MeetingRecording || a.MeetingView != null).ToDictionary(a => a.Id, a => a.ViewFolder);

    /// <summary>A plan is drawn in the pixels of the picture it was planned on (crops, faces, zooms): rendering it on another one is refused.</summary>
    static void EnsureSourceViews(EditPlan plan, IReadOnlyDictionary<string, SourceAsset> assets)
    {
        var ids = plan.Timeline.Select(c => c.AssetId).Concat(plan.Timeline.Where(c => c.Pip != null).Select(c => c.Pip!.AssetId))
            .Concat(plan.Timeline.SelectMany(c => c.Panels ?? []).Select(x => x.AssetId)).Append(plan.Audio.Master).Distinct();
        var now = SourceViews(assets.Values);
        foreach (var id in ids)
            if (plan.SourceViews?.GetValueOrDefault(id) != now.GetValueOrDefault(id))
                throw new PipelineException("E-PLAN-STALE", "素材の設定（Teams/Zoom などの動画・参加者の映像を除く）が変わったため、この編集計画は使えません。もう一度生成してください");
    }

    /// <summary>
    /// The BGM a job really runs with. A chosen track, "scene" and "none" are kept as chosen; "パターンに任せる" (auto) becomes
    /// "scene" as soon as the project has music registered, so supplied music is always used.
    /// </summary>
    public static string? EffectiveBgm(string? chosen, int registeredTracks) =>
        chosen is null or "" or "auto" && registeredTracks > 0 ? "scene" : chosen;

    /// <summary>The project's registered proper nouns as written on screen (display text and spelling variants): telops never cut inside one.</summary>
    public List<string> KeepWholeTerms(string projectId) =>
        (s.Store.Get<Project>(Kinds.Project, projectId)?.ProperNouns ?? []).SelectMany(n => new[] { n.DisplayText }.Concat(n.Variants))
            .Select(text => text?.Trim() ?? "").Where(text => text.Length >= 2).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    public const string ScreenActivityFile = "screen_activity.v3.json";

    /// <summary>
    /// P10: per asset, how often the picture is still (screen activity from its proxy) and how often a face is seen (6 spread samples of 4 s);
    /// then which one is the screen recording and which the presenter. The decision and its evidence are reported to the user.
    /// </summary>
    async Task<ScreenContext> AnalyzeScreenAsync(List<SourceAsset> used, SourceAsset main, string mainProxy, List<string> warnings, CancellationToken ct)
    {
        var profiles = new Dictionary<string, SourceProfile>(); var activity = new Dictionary<string, ScreenAnalysis>();
        foreach (var a in used)
        {
            var apx = a.Id == main.Id ? mainProxy : (await ProxyAsync(a, ct)).Item1;
            var act = await ScreenActivity.AnalyzeAsync(s.Ff, apx, Path.Combine(CacheDir(a), ScreenActivityFile), ct, Redo(Path.Combine(CacheDir(a), ScreenActivityFile)));
            activity[a.Id] = act;
            double faceRatio = -1;
            if (s.Faces is { Available: true } fs)
            {
                double d = a.Media.Duration;
                var ranges = Enumerable.Range(0, 6).Select(k => d * (k + 0.5) / 6).Select(t => new Interval(Math.Max(0, t - 2), Math.Min(d, t + 2))).ToList();
                var samples = await fs.AnalyzeAsync(apx, ranges, Path.Combine(CacheDir(a), "faces.json"), ct, refresh: _redo != null);
                var inside = samples.Where(x => ranges.Any(r => x.T >= r.T0 && x.T <= r.T1)).ToList();
                faceRatio = inside.Count == 0 ? 0 : inside.Count(x => x.Boxes.Count > 0) / (double)inside.Count;
            }
            profiles[a.Id] = new SourceProfile(a.Id, ScreenActivity.StaticRatio(act.Samples), faceRatio);
        }
        var (scr, pres, reason) = ScreenRoles.Classify(used, profiles);
        s.Log("screen roles: " + reason);
        if (scr == null) throw new PipelineException("E-SCR-NOSCREEN", reason + "。素材の役割で「画面」を指定してください");
        warnings.Add("自動判定 — " + reason);
        if (pres == null) warnings.Add("話し手のカメラがないため、ワイプなしで画面だけを使います");
        return new ScreenContext(scr, pres, activity[scr].Samples, activity[scr].Details);
    }

    public ScreenContext? LoadScreenContext(IReadOnlyList<SourceAsset> used, EditPlan old)
    {
        var scr = old.Timeline.FirstOrDefault(c => c.Reframe.Mode == "screen")?.AssetId ?? used.FirstOrDefault(a => a.Role == AssetRole.Screen)?.Id;
        if (scr == null || used.FirstOrDefault(a => a.Id == scr) is not { } sa) return null;
        var f = Path.Combine(CacheDir(sa), ScreenActivityFile);
        if (!File.Exists(f)) return null;
        var pres = old.Timeline.FirstOrDefault(c => c.Pip != null)?.Pip!.AssetId ?? old.Timeline.FirstOrDefault(c => c.AssetId != scr)?.AssetId;
        var an = Json.Deserialize<ScreenAnalysis>(File.ReadAllText(f));
        return new ScreenContext(scr, pres, an.Samples, an.Details);
    }

    public const string BrandKitId = "default";
    /// <summary>Variety thumbnails are graded this much more saturated (the references measured 1.7–1.8× the saturation of their own frames).</summary>
    public const double ThumbnailSaturation = 1.6;
    /// <summary>The channel's registered opening / closing / card files (one per installation).</summary>
    public BrandKit? BrandKit => s.Store.Get<BrandKit>(Kinds.BrandKit, BrandKitId);

    public BrandKit? BrandKitFor(string projectId)
    {
        var kit = BrandKit;
        if (kit is { RightsConfirmed: true } && kit.Files.Any(f => f.Kind == "card")) return kit;
        var project = s.Store.Get<Project>(Kinds.Project, projectId);
        if (project == null || !project.UsesSceneCardImages()) return kit;
        var rights = s.Store.List<RightsConfirmation>(Kinds.Rights, projectId).Select(r => r.AssetId).ToHashSet();
        bool Allowed(SceneCardImage i) => i.BrandPath != null
            ? kit is { RightsConfirmed: true } && kit.Files.Any(f => f.Kind is "opening" or "closing" && string.Equals(f.Path, i.BrandPath, StringComparison.OrdinalIgnoreCase))
            : i.AssetId != null && rights.Contains(i.AssetId);
        var cards = project.SceneCardImages.Where(i => Allowed(i) && File.Exists(i.Path))
            .Select(i => new BrandFile { Path = i.Path, Kind = "card", Width = i.Width, Height = i.Height, ImageAssetId = i.AssetId }).ToList();
        if (cards.Count == 0) return kit;
        return (kit is { RightsConfirmed: true } ? kit : new BrandKit()) with
        {
            RightsConfirmed = true, Files = [.. kit is { RightsConfirmed: true } ? kit.Files : [], .. cards],
        };
    }

    /// <summary>FR-SWT-01: cameras without a user-set speaker get one from their own microphone, when the evidence is clear.</summary>
    async Task AutoAssignSpeakersAsync(List<SourceAsset> used, SourceAsset main, Transcript tr, List<string> warnings, CancellationToken ct)
    {
        var cams = used.Where(a => a.Role != AssetRole.Wide && a.Media.AudioChannels > 0).ToList();
        if (cams.Count < 2 || cams.Any(a => a.Speaker != null)) return;
        var audios = (await Task.WhenAll(cams.Select(a => AudioSync.LoadAsync(s.Ff, a.Path, 8000, 600, ct, Math.Max(0, a.CameraTime(0, main.Id)), 0)))).ToList();
        var res = SpeakerAssign.Assign(audios, 8000, tr);
        if (res == null) { warnings.Add("カメラと話者を自動では判定できませんでした（マイクが共通の可能性）。素材の「話者」欄で指定できます。いまは基準=話者1、カメラB=話者2として扱います"); return; }
        for (int i = 0; i < cams.Count; i++)
        {
            var u = cams[i] with { Speaker = res[i] };
            s.Store.Put(Kinds.Asset, u.Id, u.ProjectId, u);
            used[used.FindIndex(x => x.Id == u.Id)] = u;
        }
        warnings.Add("各カメラのマイク音量から話者を自動で割り当てました: " + string.Join("、", cams.Select((a, i) => $"{Path.GetFileName(a.Path)}=話者{res[i]}")));
    }

    /// <summary>FR-SIG-04: local non-speech laughter detection, cached per asset/transcript.</summary>
    public async Task<List<Interval>> LaughsAsync(SourceAsset a, Transcript tr, SignalSet sig, string audio, CancellationToken ct)
    {
        var file = LocalLaughsFile(a, tr.Language);
        if (Cached(file)) return Json.Deserialize<List<Interval>>(await File.ReadAllTextAsync(file, ct));
        var res = a.Media.AudioChannels > 0 && File.Exists(audio) ? await LaughDetector.DetectAsync(s.Ff, audio, NonSpeech.Bursts(sig, tr), ct) : [];
        await WriteCacheAsync(file, Json.Serialize(res), ct);
        _redo?.TryAdd(file, 0);
        return res;
    }

    string LocalLaughsFile(SourceAsset a, string? language = null) =>
        Path.Combine(BaseCacheDir(a), "laughs_" + Path.GetFileNameWithoutExtension(TranscriptFile(a, DictionaryFor(a.ProjectId), language)) + ".json");

    public List<Interval> LoadLaughs(SourceAsset a, string? language = null)
    {
        var f = LocalLaughsFile(a, language);
        return File.Exists(f) ? Json.Deserialize<List<Interval>>(File.ReadAllText(f)) : [];
    }

    /// <summary>Re-plan an existing plan's candidate after the user edited the segments (PATCH /editplans). <paramref name="cuts"/> null = keep the plan's deleted ranges.</summary>
    public async Task<(EditPlan plan, List<string> notes)> ReplanAsync(Candidate c, EditPlan old, Job job, IReadOnlyList<Interval> segments, CancellationToken ct, IReadOnlyList<PlanCut>? cuts = null)
    {
        var assets = s.Store.Assets(old.ProjectId);
        var main = assets.First(a => a.Id == old.Audio.Master);
        if (job.Options.SkipAnalysis) job = job with { Options = BareOptions(job.Options, BodyTrimmer.Main(assets) ?? main) };
        var p = s.Presets[old.Preset.Id];
        if (p.Planner == "pip" && AssetRoles.Master(assets)?.Id != main.Id)
            throw new PipelineException("E-PIP-SYNC", "音声の元が変更されています。現在の設定で新しく生成して、音声を再同期してください");
        var used = job.Options.BodyTrim != null ? assets :
            p.Planner == "pip"
            ? assets.Where(a => a.Id == main.Id || a.Role == AssetRole.Screen || AssetRoles.Presenter(assets)?.Id == a.Id
                || p.Screen?.SplitAnchors == true && AssetRoles.Anchors(assets).Any(x => x.Id == a.Id)).OrderBy(a => a.Id == main.Id ? 0 : 1).ToList()
            : p.Planner is "switch" or "screen" or "demo"
            ? assets.Where(a => a.Id == main.Id || old.Timeline.Any(t => t.AssetId == a.Id || t.Pip?.AssetId == a.Id)).ToList() : [main];
        var faces = new Dictionary<string, List<FaceSample>>();
        if (!job.Options.SkipAnalysis)
            foreach (var a in used) { var f = FaceService.Load(Path.Combine(CacheDir(a), "faces.json")); if (f.Count > 0) faces[a.Id] = f; }
        // the same music choice as before: scene-matched plans choose again from the pool (Reapply keeps the user's picks), others keep their track
        var oa = old.Audio;
        string bgmOption = oa.BgmMode == "scene" ? "scene" : oa.Bgm ?? oa.BgmCues.FirstOrDefault(c => c.Track != null)?.Track ?? "none";
        IReadOnlyList<BgmTrack>? pool = bgmOption == "scene" ? await BgmPoolAsync(old.ProjectId, ct) : null;
        BgmTrack? bgm = bgmOption is not ("scene" or "none") && FindBgm(bgmOption) is { } t ? (p.Planner == "beat" ? await AnalyzedBgmAsync(await MeasuredBgmAsync(t, ct), ct) : await MeasuredBgmAsync(t, ct)) : null;
        // a replan keeps the plan's canvas shape (plans made before the orientation option were portrait even from landscape footage)
        var orientation = old.Canvas.IsLandscape ? "landscape" : "portrait";
        var replanJob = job with { Options = job.Options with { Bgm = bgmOption, Orientation = orientation } };
        bool bare = job.Options.SkipAnalysis;
        var transcript = bare ? BareTranscript(main, old.Language) : LoadTranscript(main, old.Language);
        var warnings = new List<string>();
        var speakers = bare ? null : await AnalyzeSpeakerFacesAsync(p, replanJob, main, used, transcript, faces, warnings, ct);
        var built = await BuildPlanAsync(c, transcript, bare ? new SignalSet() : LoadSignals(main), p, main, used, old.ProjectId, replanJob, faces, bgm, segments, ct, bare ? [] : LoadLaughs(main, old.Language),
            screen: !bare && p.Planner is "screen" or "demo" ? LoadScreenContext(used, old) : null, bgmPool: pool, speakerFaces: speakers, cuts: cuts ?? old.Cuts);
        return (built.plan, [.. warnings, .. built.notes]);
    }

    public QaContext QaContextFor(EditPlan plan)
    {
        var assets = s.Store.Assets(plan.ProjectId);
        var main = assets.First(a => a.Id == plan.Audio.Master);
        var tr = PlanTranscript(plan, main);
        var rights = s.Store.List<RightsConfirmation>(Kinds.Rights, plan.ProjectId).Select(r => r.AssetId).ToHashSet();
        var mask = plan.Provenance.JobId is { } jobId ? s.Store.Get<Job>(Kinds.Job, jobId)?.Options.MaskWords : null;
        var approval = plan.Provenance.CandidateId is { } cid ? s.Store.Get<Candidate>(Kinds.Candidate, cid)?.Approval : null;
        return new QaContext(plan, s.Presets[plan.Preset.Id], tr, rights, DictionaryFor(plan.ProjectId), assets, mask, approval);
    }

    /// <summary>
    /// The recogniser writes English names by sound (「おーぱす」). When the AI connection can search the web, the names the talk is about are looked up and the
    /// words rewritten with the confirmed spelling (「Opus」); the result is saved with the transcript so a run searches once, and every fix is reported with its source.
    /// A failed search changes nothing and is retried by the next run. Not done in local-only mode (no AI connection).
    /// </summary>
    async Task<Transcript> ResolveTermsAsync(SourceAsset a, Transcript tr, List<string> warnings, Action<JobStatus, double, string> stage, CancellationToken ct)
    {
        if (tr.Terms != null || tr.Words.Count == 0 || s.Llm == null) return tr;
        if (s.Llm is not IWebSearch search)
        {
            warnings.Add("固有名詞の確認: 設定中の AI 接続は Web 検索に対応していないため、書き起こしのままにします");
            return tr;
        }
        stage(JobStatus.Transcribing, 0.3, $"字幕の固有名詞を Web 検索で確認しています（{search.Name}）");
        var project = s.Store.Get<Project>(Kinds.Project, a.ProjectId);
        var known = (project?.ProperNouns ?? []).SelectMany(n => new[] { n.DisplayText }.Concat(n.Variants)).Concat(s.Dictionary);
        var (fixes, notes) = await TermSearch.FetchAsync(search, tr, known, ct);
        warnings.AddRange(notes);
        if (fixes == null) return tr;
        var (fixed1, counts) = TermSearch.Apply(tr, fixes);
        var result = fixed1 with { Terms = fixes.Where(counts.ContainsKey).ToList() };
        await WriteCacheAsync(TranscriptFile(a, DictionaryFor(a.ProjectId)), Json.Serialize(result), ct);
        foreach (var (fix, n) in counts)
            warnings.Add($"固有名詞の補正: 「{fix.Heard}」→「{fix.Text}」（{n} 箇所。出典: {fix.SourceTitle} {fix.SourceUrl}）");
        s.Log($"[{a.ProjectId}] terms via {search.Name}: {counts.Count} fixed, {fixes.Count - counts.Count} not found in the words");
        return result;
    }

    public Transcript LoadTranscript(SourceAsset a, string? language = null)
    {
        language ??= LanguageFor(a);
        var dir = BaseCacheDir(a);
        var expected = TranscriptFile(a, DictionaryFor(a.ProjectId), language);
        if (File.Exists(expected)) return Json.Deserialize<Transcript>(File.ReadAllText(expected));
        var previous = Directory.Exists(dir) ? Directory.GetFiles(dir, "transcript_*.json").OrderByDescending(File.GetLastWriteTimeUtc)
            .Select(f => Json.Deserialize<Transcript>(File.ReadAllText(f))).FirstOrDefault(t => t.Language == language) : null;
        return previous ?? new Transcript { Provider = "none", Duration = a.Media.Duration, Language = language };
    }

    /// <summary>FR-ASR-06: correct misrecognised words. Timing is kept; sentence texts are rebuilt; the cached transcript is overwritten so later runs use the fix.</summary>
    public Transcript EditTranscript(SourceAsset a, IEnumerable<(string WordId, string Text)> edits)
    {
        var dir = BaseCacheDir(a);
        var expected = TranscriptFile(a, DictionaryFor(a.ProjectId));
        var f = File.Exists(expected) ? expected : Directory.Exists(dir) ? Directory.GetFiles(dir, "transcript_*.json").OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault(file => Json.Deserialize<Transcript>(File.ReadAllText(file)).Language == LanguageFor(a)) : null;
        if (f == null) throw new KeyNotFoundException("書き起こしがありません");
        var tr = Json.Deserialize<Transcript>(File.ReadAllText(f));
        var map = edits.ToDictionary(e => e.WordId, e => e.Text.Replace("\r", "").Replace("\n", " ").Trim());
        foreach (var (id, text) in map) { if (text.Length == 0 || text.Length > 30) throw new ArgumentException("単語は1〜30文字にしてください"); if (tr.Words.All(w => w.Id != id)) throw new KeyNotFoundException($"単語 {id} がありません"); }
        var words = tr.Words.Select(w => map.TryGetValue(w.Id, out var t) ? w with { Text = t } : w).ToList();
        var sents = tr.Sentences.Select(s => s with { Text = VideoLanguages.JoinWords(words.Skip(s.FirstWord).Take(s.LastWord - s.FirstWord + 1).Select(w => w.Text), tr.Language) }).ToList();
        var res = tr with { Words = words, Sentences = sents };
        File.WriteAllText(f, Json.Serialize(res));
        return res;
    }

    /// <summary>Signal cache name; bumped when the extracted signals change (v2: black frames) so older caches are recomputed.</summary>
    public const string SignalsFile = "signals.v2.json";

    public SignalSet LoadSignals(SourceAsset a)
    {
        var f = Path.Combine(CacheDir(a), SignalsFile);
        return File.Exists(f) ? Json.Deserialize<SignalSet>(File.ReadAllText(f)) : new SignalSet();
    }

    /// <summary>
    /// Render (preview or final) + QA. Final renders are blocked by hard QA failures (E-QA-HARDFAIL).
    /// When <paramref name="renderId"/> is given the caller owns that id and persists the Render itself (after adding its own outputs),
    /// so a final export is stored exactly once under the id the UI already polls.
    /// </summary>
    public async Task<Render> RenderAsync(EditPlan plan, bool preview, CancellationToken ct, string? exportBaseName = null, string? renderId = null, IProgress<(double Progress, string Step)>? progress = null, string? patternName = null, Action? exportPreflightPassed = null)
    {
        var slots = s.RenderSlots;
        if (slots != null) await slots.WaitAsync(ct);
        try { return await RenderCoreAsync(plan, preview, ct, exportBaseName, renderId, progress, patternName, exportPreflightPassed); }
        finally { slots?.Release(); }
    }

    async Task<Render> RenderCoreAsync(EditPlan plan, bool preview, CancellationToken ct, string? exportBaseName, string? renderId, IProgress<(double Progress, string Step)>? progress, string? patternName, Action? exportPreflightPassed)
    {
        var project = s.Store.Get<Project>(Kinds.Project, plan.ProjectId)!;
        var assets = s.Store.Assets(plan.ProjectId).ToDictionary(a => a.Id);
        EnsureSourceViews(plan, assets);
        if (assets.Values.Any(a => (a.MeetingView != null || a.AudioRepair != null) && !File.Exists(a.Path)))
        {
            var gate = CacheLocks.GetOrAdd(Path.Combine(project.Directory, ".videocreator", "restore-render-assets"), _ => new(1));
            await gate.WaitAsync(ct);
            try
            {
                assets = s.Store.Assets(plan.ProjectId).ToDictionary(a => a.Id);
                EnsureSourceViews(plan, assets);
                // The meeting and repaired working copies can be recreated if their cache files were deleted.
                foreach (var a in assets.Values.Where(a => a.MeetingView != null && !File.Exists(a.Path)).ToList())
                {
                    progress?.Report((0, "会議録画から参加者の映像を除いています"));
                    var v = await MeetingViewAsync(a, [], ct);
                    if (v.ViewFolder != a.ViewFolder) throw new PipelineException("E-PLAN-STALE", "会議録画の画面共有の位置が前回と変わったため、この編集計画は使えません。もう一度生成してください");
                    s.Store.Put(Kinds.Asset, v.Id, v.ProjectId, v);
                    assets[v.Id] = v;
                }
                foreach (var a in assets.Values.Where(a => a.AudioRepair != null && !File.Exists(a.Path)).ToList())
                {
                    progress?.Report((0, "音声を修復し直しています"));
                    var v = await AudioRepairAsync(a.Registered(), [], ct, clarity: a.AudioRepair!.Clarity != null);
                    if (v.ViewFolder != a.ViewFolder) throw new PipelineException("E-PLAN-STALE", "音声の修復の版が変わったため、この編集計画は使えません。もう一度生成してください");
                    s.Store.Put(Kinds.Asset, v.Id, v.ProjectId, v);
                    assets[v.Id] = v;
                }
            }
            finally { gate.Release(); }
        }
        var preset = s.Presets[plan.Preset.Id];
        var ctx = QaContextFor(plan);
        var persist = renderId == null;
        renderId ??= $"r_{Guid.NewGuid():N}"[..14];
        // the generated SFX are only made on demand; a plan with SFX but no BGM (e.g. P12) would otherwise render silently without them
        if (plan.Audio.SfxEnabled && plan.Audio.Sfx.Count > 0 && s.Audio != null) await s.Audio.EnsureAsync(ct);
        ct.ThrowIfCancellationRequested();
        if (!preview)
        {
            EnsureCurrentPlan(plan);
            var pre = QaEngine.PlanChecks(ctx).Where(q => q.Hard && q.Status == QaStatus.Fail).ToList();
            if (pre.Count > 0) throw new QaBlockedException(pre);
        }
        // a final export is made in a staging folder inside the project and published under its final name only once it passed QA and is recorded
        var file = preview ? Path.Combine(project.Directory, "previews", $"{renderId}.mp4") : Path.Combine(StagingDirectory(project, renderId), StagedStem + ".mp4");
        if (!preview)
        {
            EnsureInside(project.Directory, file);
            ct.ThrowIfCancellationRequested();
            exportPreflightPassed?.Invoke();
        }
        var encodeStep = preview ? "映像と音声を合成しています" : "映像を書き出し、音量を 2 パスで合わせています";
        var toRender = plan; var notes = new List<string>();
        // plans made before proper nouns were stored on them still keep the project's registered nouns whole on screen (render copy only: the plan hash is unchanged)
        var shown = plan.ProperNouns == null && KeepWholeTerms(plan.ProjectId) is { Count: > 0 } terms ? plan with { ProperNouns = terms } : plan;
        toRender = shown;
        var enhancing = CacheLocks.GetOrAdd(Path.Combine(s.DataDir, "cache", "screen-enhancer"), _ => new(1));
        if (!preview)
        {
            // exports may render side by side; the enhancer's self-check and pieces are cached per source in shared folders
            await enhancing.WaitAsync(ct);
            try
            {
                (toRender, notes) = await ScreenEnhancer.ApplyAsync(s.Ff, s.UpscaleModel, shown, assets, Path.Combine(s.DataDir, "cache"),
                    progress == null ? null : new SyncProgress<double>(v => progress.Report((0, $"拡大表示する画面録画を高画質化しています（{v:P0}）"))), ct);
            }
            finally { enhancing.Release(); }
            foreach (var n in notes) s.Log(n);
        }
        Render render;
        try
        {
            var outp = await s.Renderer.RenderAsync(toRender, preset, assets, file, preview, ct,
                progress == null ? null : new SyncProgress<double>(v => progress.Report((0.9 * v, encodeStep))));
            progress?.Report((0.9, "自動チェック（QA）をしています"));
            var qa = await s.Qa.RunAsync(ctx, file, preview, Path.Combine(s.DataDir, "qa", renderId), ct);
            if (outp.Bgm is { } mix)
            {
                var hashNow = EditPlanFingerprint.Of(plan);
                qa = [.. qa, QaAdvisor.Attach(QaEngine.SpeechOverMusic(mix)) with { Stage = preview ? "preview" : "final", PlanHash = hashNow }];
            }
            var outputs = new Dictionary<string, string> { ["mp4"] = file };
            RenderReproducibility? reproducibility = null;
            if (!preview)
            {
                var hard = qa.Where(q => q.Hard && q.Status is QaStatus.Fail or QaStatus.NotRun).ToList();
                if (hard.Count > 0)
                {
                    var rejected = Path.Combine(project.Directory, "rejected", renderId, (exportBaseName ?? renderId) + ".mp4");
                    Directory.CreateDirectory(Path.GetDirectoryName(rejected)!);
                    File.Move(file, rejected, true);
                    throw new QaBlockedException(hard);
                }
                progress?.Report((0.97, "字幕ファイルとサムネイル候補を作っています"));
                var srt = Path.ChangeExtension(file, ".srt"); await File.WriteAllTextAsync(srt, AssWriter.Srt(shown, preset), new UTF8Encoding(false), ct); outputs["srt"] = srt;
                var epj = Path.ChangeExtension(file, ".editplan.json"); await File.WriteAllTextAsync(epj, Json.Serialize(plan, true), ct); outputs["editplan"] = epj;
                Func<double, Task<double>>? faceScore = s.Faces is { Available: true } fs
                    ? async t => (await fs.DetectAtAsync(file, t, ct)).Select(f => f.W * f.H).DefaultIfEmpty(0).Max()
                    : null;
                var times = await ThumbnailPicker.PickAsync(plan, faceScore);
                var thumbs = await s.Renderer.ThumbnailsAsync(file, times, Path.ChangeExtension(file, null), preset.Telop.IsVariety ? ThumbnailSaturation : 1.0, ct);
                for (int i = 0; i < thumbs.Count; i++) outputs[$"thumb{i + 1}"] = thumbs[i];
                var ass = Path.ChangeExtension(file, ".ass"); if (File.Exists(ass)) outputs["ass"] = ass;
                if (!File.Exists(ass))
                    await File.WriteAllTextAsync(ass, AssWriter.Write(shown, preset, shoutFont: ShoutFont.Load(s.Ff.FontsDir)), new UTF8Encoding(false), ct);
                outputs["ass"] = ass;
                var sourcePaths = plan.Timeline.Select(c => assets[c.AssetId].Path)
                    .Concat(plan.Timeline.Where(c => c.Pip != null).Select(c => assets[c.Pip!.AssetId].Path))
                    .Concat(plan.Timeline.SelectMany(c => c.Panels ?? []).Select(x => assets[x.AssetId].Path))
                    .Append(assets[plan.Audio.Master].Path)
                    .Concat(InsertMap.Active(plan).Where(i => i.Path != null).Select(i => i.Path!)).ToList();
                if (plan.Audio.Bgm is { } bgm)
                {
                    var bgmIds = plan.Audio.BgmCues.Count > 0 ? plan.Audio.BgmCues.Where(c => c.Track != null).Select(c => c.Track!).Distinct() : [bgm];
                    foreach (var id in bgmIds)
                        if ((s.Audio?.Find(id)?.Path ?? s.Store.Get<BgmTrack>(Kinds.Bgm, id)?.Path) is { } bgmPath) sourcePaths.Add(bgmPath);
                }
                if (plan.Audio.SfxEnabled && s.Audio != null)
                    sourcePaths.AddRange(plan.Audio.Sfx.Select(e => s.Audio.SfxPath(e.Kind)).Where(path => path != null).Select(path => path!));
                reproducibility = await RenderProvenance.CaptureAsync(s.Ff, plan, preset, sourcePaths, ass, ct);
            }
            render = new Render
            {
                Id = renderId, EditplanId = plan.EditplanId, Kind = preview ? "preview" : "final", Path = file, Duration = plan.TotalDuration,
                PlanHash = EditPlanFingerprint.Of(plan),
                FfmpegVersion = await s.Ff.VersionAsync(), Commands = outp.Commands, Qa = qa, Outputs = outputs,
                Reproducibility = reproducibility, Notes = notes,
            };
            if (!preview)
            {
                if (persist) render = CommitExport(render, plan, exportBaseName ?? renderId, patternName);
                else
                {
                    // the caller adds its own outputs to the staging folder and then calls CommitExport; a plan changed meanwhile is caught here already
                    try { s.Store.Atomic(() => { EnsureCurrentPlan(plan); return true; }); }
                    catch (PipelineException ex) when (ex.Code == "E-PLAN-STALE") { Quarantine(render); throw; }
                }
            }
            else if (persist) s.Store.Put(Kinds.Render, render.Id, plan.EditplanId, render);
        }
        catch
        {
            if (preview && persist) DiscardExportFiles(file);
            else if (!preview) DiscardStaging(project, renderId);
            throw;
        }
        progress?.Report((1, "完了しました"));
        return render;
    }

    public void EnsureCurrentPlan(EditPlan plan)
    {
        var current = s.Store.Get<EditPlan>(Kinds.EditPlan, plan.EditplanId);
        if (current == null || EditPlanFingerprint.Of(current) != EditPlanFingerprint.Of(plan))
            throw new PipelineException("E-PLAN-STALE", "編集計画が変更されたため承認・QA・書き出し結果は失効しました。内容を確認して再承認してください");
    }

    public void Quarantine(Render render)
    {
        var plan = s.Store.Get<EditPlan>(Kinds.EditPlan, render.EditplanId);
        var project = plan == null ? null : s.Store.Get<Project>(Kinds.Project, plan.ProjectId);
        if (project == null) throw new PipelineException("E-NOT-FOUND", "失効した書き出しのプロジェクトがありません");
        var directory = Path.Combine(project.Directory, "rejected", render.Id);
        Directory.CreateDirectory(directory);
        foreach (var file in render.Outputs.Values.Append(render.Path).Distinct())
        {
            EnsureInside(ProjectsRootOf(project), file);
            if (File.Exists(file)) File.Move(file, Path.Combine(directory, Path.GetFileName(file)), true);
        }
    }

    /// <summary>The stem of every file in an export's staging folder (export.mp4, export.srt, export_thumb1.png …).</summary>
    public const string StagedStem = "export";

    /// <summary>Where a final export of <paramref name="renderId"/> is made before it is published (same volume as the export folder, so publishing is a rename).</summary>
    public static string StagingDirectory(Project project, string renderId) => Path.Combine(project.Directory, ".videocreator", "staging", renderId);

    /// <summary>Removes an unfinished export's staging folder (its video has not passed the final QA or was never recorded).</summary>
    public static void DiscardStaging(Project project, string renderId)
    {
        var dir = StagingDirectory(project, renderId);
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Publishes a staged final export (NFR-REL-01, FR-EXP-05⑥): under the store lock it re-checks the plan, picks a file name no other file in the
    /// export folder uses (the short's project/rank/title or <paramref name="baseName"/>, then <c>_2</c>, <c>_3</c> …, with the optional title last), records the render and removes its queue entry in one transaction,
    /// then moves the files to their final names (never overwriting). A crash after the record is written is finished on the next start (<see cref="RollForwardStaging"/>).
    /// </summary>
    public Render CommitExport(Render staged, EditPlan plan, string baseName, string? patternName, string? queuedId = null, string? fileTitle = null, int? rank = null, bool useTemplate = false)
    {
        var project = s.Store.Get<Project>(Kinds.Project, plan.ProjectId) ?? throw new PipelineException("E-NOT-FOUND", "プロジェクトがありません");
        var staging = StagingDirectory(project, staged.Id);
        try
        {
            return s.Store.Atomic(() =>
            {
                EnsureCurrentPlan(plan);
                var preset = s.Presets[plan.Preset.Id];
                var dir = ExportDirectory(project, preset, patternName);
                var namedBase = !useTemplate && preset.Short && plan.Series == null ? ShortExportBaseName(project, plan, rank) : baseName;
                EnsureInside(ArtifactsDirectory(project), Path.Combine(dir, namedBase + ".mp4"));
                Directory.CreateDirectory(dir);
                var from = Path.Combine(staging, StagedStem);
                if (fileTitle != null)
                {
                    var extensionLength = staged.Outputs.Values.Append(staged.Path)
                        .Where(p => p.StartsWith(from, StringComparison.OrdinalIgnoreCase)).Max(p => p.Length - from.Length);
                    // Reserve room for both separators and the largest collision counter.
                    fileTitle = FitExportTitle(fileTitle, 255 - namedBase.Length - extensionLength - 12);
                }
                var stem = UniqueStem(dir, namedBase, fileTitle);
                var to = Path.Combine(dir, stem);
                string Final(string p) => p.StartsWith(from, StringComparison.OrdinalIgnoreCase) ? to + p[from.Length..] : p;
                var final = staged with
                {
                    Path = Final(staged.Path),
                    Outputs = staged.Outputs.ToDictionary(kv => kv.Key, kv => Final(kv.Value)),
                    Commands = staged.Commands.Select(c => c.Replace(from, to, StringComparison.OrdinalIgnoreCase)
                        .Replace(from.Replace('\\', '/'), to.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase)).ToList(),
                };
                s.Store.PutAndDelete(Kinds.Render, final.Id, plan.EditplanId, final, queuedId == null ? [] : [(Kinds.ExportQueue, queuedId)]);
                // inside the lock: the next export choosing a name already sees these files
                Publish(project, final);
                return final;
            });
        }
        catch (PipelineException ex) when (ex.Code == "E-PLAN-STALE") { Quarantine(staged); throw; }
    }

    /// <summary>The first of <paramref name="baseName"/>, <c>_2</c>, <c>_3</c> … that no file in <paramref name="dir"/> uses as its stem.</summary>
    public static string UniqueStem(string dir, string baseName, string? fileTitle = null)
    {
        var suffix = fileTitle == null ? "" : "_" + fileTitle;
        var names = Directory.Exists(dir) ? Directory.EnumerateFiles(dir).Select(Path.GetFileName).ToList() : [];
        for (var n = 1; ; n++)
        {
            var stem = n == 1 ? baseName + suffix : $"{baseName}_{n}{suffix}";
            if (!names.Any(f => f!.StartsWith(stem + ".", StringComparison.OrdinalIgnoreCase) || f.StartsWith(stem + "_thumb", StringComparison.OrdinalIgnoreCase))) return stem;
        }
    }

    /// <summary>Moves a recorded export's files that are still in its staging folder to their final names, then removes the folder. Never overwrites.</summary>
    static void Publish(Project project, Render render)
    {
        var staging = StagingDirectory(project, render.Id);
        if (!Directory.Exists(staging)) return;
        var stem = Path.GetFileNameWithoutExtension(render.Path);
        var complete = true;
        foreach (var target in render.Outputs.Values.Append(render.Path).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(target);
            if (!name.StartsWith(stem, StringComparison.OrdinalIgnoreCase)) continue;
            var source = Path.Combine(staging, StagedStem + name[stem.Length..]);
            if (!File.Exists(source)) continue;
            try { if (!File.Exists(target)) File.Move(source, target); else complete = false; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { complete = false; }
        }
        if (complete) DiscardStaging(project, render.Id);
    }

    /// <summary>
    /// On start: finishes publishing exports that were recorded but whose files were still being moved when the app stopped, and removes staging
    /// folders of exports that were neither recorded nor are still queued (they render again from scratch when resumed).
    /// </summary>
    public static void RollForwardStaging(Store store)
    {
        foreach (var project in store.List<Project>(Kinds.Project))
        {
            var root = Path.Combine(project.Directory, ".videocreator", "staging");
            if (!Directory.Exists(root)) continue;
            foreach (var dir in Directory.EnumerateDirectories(root).ToList())
            {
                var id = Path.GetFileName(dir);
                if (store.Get<Render>(Kinds.Render, id) is { Kind: "final" } done) Publish(project, done);
                else if (store.GetJson(Kinds.ExportQueue, id) == null) DiscardStaging(project, id);
            }
        }
    }

    /// <summary>NFR-SEC-05: refuse to write outside the project directory.</summary>
    public static void EnsureInside(string root, string path)
    {
        var r = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var p = Path.GetFullPath(path);
        if (!p.StartsWith(r, StringComparison.OrdinalIgnoreCase)) throw new PipelineException("E-PATH", "プロジェクトフォルダの外には書き込めません");
    }

    /// <summary>The projects folder: project folders are created directly under it (earlier versions also put the pattern folders of finished videos there).</summary>
    public static string ProjectsRootOf(Project project) =>
        Path.GetDirectoryName(Path.GetFullPath(project.Directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        ?? throw new PipelineException("E-PATH", "プロジェクトフォルダの場所を特定できません");

    public const string ArtifactsFolder = "Artifacts";

    /// <summary>Every finished video of a project lives in its own folder, so removing the project folder removes them too.</summary>
    public static string ArtifactsDirectory(Project project) => Path.Combine(project.Directory, ArtifactsFolder);

    /// <summary>Finished videos go to "&lt;project folder&gt;/Artifacts/&lt;pattern name as shown on screen&gt;/", all files side by side.
    /// <paramref name="displayName"/> is the name the UI shows in its current language; without it the preset's own name is used.</summary>
    public static string ExportDirectory(Project project, Preset preset, string? displayName = null) => Path.Combine(ArtifactsDirectory(project), PatternFolderName(preset, displayName));

    /// <summary>Whether <paramref name="fileName"/> is one of the files of the export whose video has the stem <paramref name="stem"/> (video, sidecars, thumbnails).</summary>
    static bool IsExportFileOf(string stem, string fileName) =>
        fileName.StartsWith(stem + ".", StringComparison.OrdinalIgnoreCase) || fileName.StartsWith(stem + "_thumb", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// On start: moves finished videos that earlier versions wrote to "&lt;projects folder&gt;/&lt;pattern name&gt;/" into
    /// "&lt;project folder&gt;/Artifacts/&lt;pattern name&gt;/" and re-points their records. Never overwrites; an export whose files cannot all be moved
    /// (a player holds one, a same-named file is already there) is put back and left where it was, and is tried again on the next start.
    /// Returns the number of exports moved.
    /// </summary>
    public static int MoveLegacyExports(Store store, Action<string, Exception>? warn = null)
    {
        var moved = 0;
        var projects = store.List<Project>(Kinds.Project).Where(p => !string.IsNullOrWhiteSpace(p.Directory)).ToList();
        var projectDirs = projects.Select(p => StorePaths.Normalize(p.Directory)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var project in projects)
        {
            if (!Directory.Exists(project.Directory)) continue;
            var root = StorePaths.Normalize(ProjectsRootOf(project));
            foreach (var planId in store.Ids(Kinds.EditPlan, project.Id))
                foreach (var render in store.List<Render>(Kinds.Render, planId).Where(r => r.Kind == "final" && Path.IsPathFullyQualified(r.Path)))
                {
                    var from = Path.GetDirectoryName(StorePaths.Normalize(render.Path));
                    if (from == null || projectDirs.Contains(from) || !string.Equals(Path.GetDirectoryName(from), root, StringComparison.OrdinalIgnoreCase)) continue;
                    var to = Path.Combine(ArtifactsDirectory(project), Path.GetFileName(from));
                    try
                    {
                        if (!MoveExportFiles(Path.GetFileNameWithoutExtension(render.Path), from, to)) continue;
                        string Re(string p) => StorePaths.Reroot(p, from, to) ?? p;
                        store.Put(Kinds.Render, render.Id, planId, render with
                        {
                            Path = Re(render.Path),
                            Outputs = render.Outputs.ToDictionary(kv => kv.Key, kv => Re(kv.Value)),
                            Commands = render.Commands.Select(c => c.Replace(from, to, StringComparison.OrdinalIgnoreCase)
                                .Replace(from.Replace('\\', '/'), to.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase)).ToList(),
                        });
                        moved++;
                        if (Directory.Exists(from) && !Directory.EnumerateFileSystemEntries(from).Any()) Directory.Delete(from);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { warn?.Invoke(render.Id, ex); }
                }
        }
        return moved;
    }

    /// <summary>Moves one export's files from <paramref name="from"/> to <paramref name="to"/> all or nothing. False = nothing to re-point (left as it was).</summary>
    static bool MoveExportFiles(string stem, string from, string to)
    {
        var files = Directory.Exists(from) ? Directory.EnumerateFiles(from).Where(f => IsExportFileOf(stem, Path.GetFileName(f))).ToList() : [];
        // already moved by a run that stopped before re-pointing the record
        if (files.Count == 0) return Directory.Exists(to) && Directory.EnumerateFiles(to).Any(f => IsExportFileOf(stem, Path.GetFileName(f)));
        if (files.Any(f => File.Exists(Path.Combine(to, Path.GetFileName(f))))) return false;
        Directory.CreateDirectory(to);
        var done = new List<(string From, string To)>();
        try
        {
            foreach (var f in files)
            {
                var target = Path.Combine(to, Path.GetFileName(f));
                File.Move(f, target);
                done.Add((f, target));
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            foreach (var (src, dst) in done) try { File.Move(dst, src); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    /// <summary>The video file a final export of <paramref name="plan"/> named <paramref name="exportBaseName"/> is written to (its other files sit next to it with the same stem).</summary>
    public string ExportPath(EditPlan plan, string exportBaseName, string? patternName = null) =>
        Path.Combine(ExportDirectory(s.Store.Get<Project>(Kinds.Project, plan.ProjectId)!, s.Presets[plan.Preset.Id], patternName), exportBaseName + ".mp4");

    /// <summary>
    /// Deletes every file an unfinished export left next to <paramref name="videoPath"/>: the video (encoded but not yet checked by the final QA),
    /// partial encodes, subtitles, edit plan, thumbnails and posting texts. Only names with this export's stem are touched (NFR-REL-01, FR-EXP-05④).
    /// </summary>
    public static void DiscardExportFiles(string videoPath)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(videoPath));
        var stem = Path.GetFileNameWithoutExtension(videoPath);
        if (dir == null || stem.Length == 0 || !Directory.Exists(dir)) return;
        foreach (var f in Directory.EnumerateFiles(dir))
        {
            var name = Path.GetFileName(f);
            if (!name.StartsWith(stem + ".", StringComparison.OrdinalIgnoreCase) && !name.StartsWith(stem + "_thumb", StringComparison.OrdinalIgnoreCase)) continue;
            try { File.Delete(f); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    public const int MaxPatternFolderName = 80;

    public static string PatternFolderName(Preset preset, string? displayName = null)
    {
        var bad = Path.GetInvalidFileNameChars();
        static string Clean(string? text, char[] bad) =>
            new string((text ?? "").Select(ch => ch == ':' ? '：' : bad.Contains(ch) || char.IsControl(ch) ? '_' : ch).ToArray()).Trim().TrimEnd('.').Trim();
        var shown = Clean(displayName, bad);
        if (shown.Length is > 0 and <= MaxPatternFolderName && shown.Any(char.IsLetterOrDigit) && !IsReservedDeviceName(shown)) return shown;
        var name = Clean(preset.Name, bad);
        return name.Length == 0 ? preset.Id : name;
    }

    // Windows refuses these as folder names (with or without an extension)
    public static bool IsReservedDeviceName(string name) =>
        System.Text.RegularExpressions.Regex.IsMatch(name.Split('.')[0].TrimEnd(), @"^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    static string ExportProjectName(Project project)
    {
        var safe = new string(project.Name.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) || ch is '.' ? '_' : ch).ToArray()).Trim();
        return safe.Length == 0 ? "video" : safe;
    }

    public static string ExportBaseName(Project project, EditPlan plan, int rank)
    {
        var safe = ExportProjectName(project);
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        if (plan.Series is { } se) return $"{safe}_{plan.Preset.Id}_{se.Part:D2}{se.Label}_{stamp}";
        return $"{safe}_{plan.Preset.Id}_{rank}_{stamp}";
    }

    string ShortExportBaseName(Project project, EditPlan plan, int? rank)
    {
        var candidate = plan.Provenance.CandidateId is { } id ? s.Store.Get<Candidate>(Kinds.Candidate, id) : null;
        var prefix = $"{ExportProjectName(project)}-{rank ?? candidate?.Rank ?? 1:D2}-";
        var title = PostCopy.BodyTitle(plan);
        if (title.Length == 0 && candidate != null)
            title = Masking.MaskText(string.IsNullOrWhiteSpace(candidate.Headline) ? candidate.HookText : candidate.Headline, MaskWordsFor(plan));
        var safe = new string(title.Select(ch => char.IsControl(ch) || "<>:\"/\\|?*".Contains(ch) ? '_' : ch).ToArray()).Trim().TrimEnd('.', ' ');
        if (safe.Length == 0) safe = VideoLanguages.Text(plan.Language, "タイトルなし", "Untitled", "无标题", "제목 없음");
        // Leave room for sidecar extensions and collision suffixes within a 255-byte file name.
        int remaining = 230 - Encoding.UTF8.GetByteCount(prefix);
        var suffix = new StringBuilder();
        var elements = System.Globalization.StringInfo.GetTextElementEnumerator(safe);
        while (elements.MoveNext())
        {
            var element = elements.GetTextElement();
            int bytes = Encoding.UTF8.GetByteCount(element);
            if (bytes > remaining) break;
            suffix.Append(element);
            remaining -= bytes;
        }
        var shortened = suffix.ToString().TrimEnd('.', ' ');
        if (shortened.Length == 0)
            throw new PipelineException("E-PATH", "タイトルを付けるとファイル名が長すぎます。プロジェクト名を短くしてから書き出してください");
        return prefix + shortened;
    }

    List<string> MaskWordsFor(EditPlan plan) =>
        Masking.Clean(plan.Provenance.JobId is { } jobId ? s.Store.Get<Job>(Kinds.Job, jobId)?.Options.MaskWords : null);

    /// <summary>Copy-and-paste YouTube / Viva Engage texts with chapters on the rendered file's timeline.</summary>
    public Task<PostKit> PostKitAsync(Candidate c, EditPlan plan, CancellationToken ct, string? previous = null)
    {
        var main = s.Store.Assets(plan.ProjectId).First(a => a.Id == plan.Audio.Master);
        return PostCopy.BuildAsync(s.Llm, plan, c, PlanTranscript(plan, main), MaskWordsFor(plan), DictionaryFor(plan.ProjectId), s.Log, ct, previous);
    }

    public static async Task<Render> WritePostFilesAsync(Render render, PostKit post, CancellationToken ct)
    {
        var youtubeFile = Path.ChangeExtension(render.Path, ".youtube.txt");
        var engageFile = Path.ChangeExtension(render.Path, ".engage.txt");
        var postFile = Path.ChangeExtension(render.Path, ".post.json");
        await File.WriteAllTextAsync(youtubeFile, post.Youtube, ct);
        await File.WriteAllTextAsync(engageFile, post.Engage, ct);
        await File.WriteAllTextAsync(postFile, Json.Serialize(post), ct);
        return render with { Outputs = new Dictionary<string, string>(render.Outputs)
        {
            ["youtube"] = youtubeFile, ["engage"] = engageFile, ["post"] = postFile,
        } };
    }

    /// <summary>The image is an export artifact, so the project's current [2] setting applies (not the snapshot taken when the plan was generated).</summary>
    public (bool Enabled, string Deployment) EngageImageSettings(EditPlan plan)
    {
        var settings = s.Store.Get<Project>(Kinds.Project, plan.ProjectId)?.GenerationSettings;
        var deployment = s.ResolveImageDeployment?.Invoke(settings?.EngageImageDeployment?.Trim() ?? "") ?? settings?.EngageImageDeployment?.Trim() ?? "";
        return (settings?.MakeEngageImage == true, deployment);
    }

    public async Task<Render> EngageImageAsync(Render render, EditPlan plan, PostKit post, CancellationToken ct)
    {
        var (enabled, deployment) = EngageImageSettings(plan);
        if (!enabled) return render;
        if (s.ImageGenerator == null || deployment.Length == 0)
            throw new PipelineException("E-IMAGE-CONFIG", "画像生成用の Microsoft Foundry 接続と画像モデルのデプロイ名を設定してください");
        EnsureCurrentPlan(plan);
        var path = Path.ChangeExtension(render.Path, ".engage.png");
        var provenance = await EngageImage.WriteAsync(s.Ff, s.ImageGenerator(deployment), post.Engage, deployment, path, ct, s.Llm, s.Log);
        var promptPath = Path.ChangeExtension(render.Path, ".engage-image.json");
        await File.WriteAllTextAsync(promptPath, Json.Serialize(provenance, true), ct);
        return render with { Outputs = new Dictionary<string, string>(render.Outputs)
        {
            ["engage_image"] = path, ["engage_image_prompt"] = promptPath,
        } };
    }

    /// <summary>FR-EXP-03: posting metadata suggestions (LLM when available, otherwise a template).</summary>
    public async Task<(string Markdown, string? FileTitle)> MetadataAsync(Candidate c, EditPlan plan, CancellationToken ct, bool includeFileTitle = false)
    {
        var main = s.Store.Assets(plan.ProjectId).First(a => a.Id == plan.Audio.Master);
        var mask = MaskWordsFor(plan);
        var transcript = Masking.Apply(PlanTranscript(plan, main), mask).Masked;
        var text = CandidateValidator.TextOf(transcript, plan.Timeline.Select(x => new Interval(x.MasterIn, x.MasterOut)));
        string titles = "", desc = "", tags = "";
        string?[] suggestions = [];
        if (s.Llm != null && text.Length > 0)
        {
            try
            {
                const string schema = """{"type":"object","additionalProperties":false,"required":["titles","description","hashtags"],"properties":{"titles":{"type":"array","items":{"type":"string"}},"description":{"type":"string"},"hashtags":{"type":"array","items":{"type":"string"}}}}""";
                var json = await s.Llm.CompleteJsonAsync("あなたはショート動画の投稿担当です。書き起こしの内容だけに基づき、誇張や事実にない内容を書かずに、タイトル案3件（各40字以内）、説明文（200字以内）、ハッシュタグ5件以内を作ってください。" + VideoLanguages.Prompt(plan.Language), text, "post_metadata", schema, ct);
                using var d = JsonDocument.Parse(json);
                var generated = d.RootElement.GetProperty("titles").EnumerateArray().Select(t => t.GetString()).ToArray();
                desc = d.RootElement.GetProperty("description").GetString() ?? "";
                tags = string.Join(" ", d.RootElement.GetProperty("hashtags").EnumerateArray().Select(t => { var x = t.GetString() ?? ""; return x.StartsWith('#') ? x : "#" + x; }));
                titles = string.Join("\n", generated.Select((t, i) => $"{i + 1}. {t}"));
                suggestions = generated;
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { s.Log("metadata generation failed: " + ex.Message); }
        }
        if (titles.Length == 0) titles = $"1. {(c.Headline.Length > 0 ? c.Headline : c.HookText)}";
        var fileTitle = includeFileTitle ? ExportTitle(plan, c, transcript, suggestions, mask, DictionaryFor(plan.ProjectId)) : null;
        if (plan.Series is { } se) return (SeriesMetadata(se, plan, titles, desc, tags), fileTitle);
        if (plan.Language != "ja-JP") return (LocalizedMetadata(plan, titles, desc, tags + " #Shorts"), fileTitle);
        return ($"""
# 投稿用メタデータ案（AI による提案。投稿前に内容を確認してください）

## タイトル候補
{titles}

## 説明文
{desc}

元動画: （ここに元動画の URL を記入）

## ハッシュタグ
{tags} #Shorts

## AI 利用の開示（C-6 / FR-EXP-04）
この動画は既存の映像を切り出して字幕を付けたもので、AI による写実的な映像・音声の生成や改変は含みません。
YouTube の「AI use」は通常「いいえ」で問題ありません（YouTube ヘルプ「Disclosing use of GenAI content」）。
""", fileTitle);
    }

    internal static string? ExportTitle(EditPlan plan, Candidate candidate, Transcript transcript, IEnumerable<string?> suggestions, IReadOnlyList<string> mask, IReadOnlyList<string> dictionary)
    {
        const int max = 40;
        var clips = plan.Timeline.Where(c => c.Role is not ("teaser" or "recap" or "next")).ToList();
        var speech = VideoLanguages.JoinWords(clips.SelectMany(c => transcript.Words.Where(w => w.T0 >= c.MasterIn && w.T1 <= c.MasterOut))
            .Select(w => w.Text), transcript.Language);
        var ai = speech.Length == 0 ? Enumerable.Empty<string>() : suggestions.OfType<string>().Where(t => PostCopy.Check(t, max, speech, mask, dictionary).Ok);
        var headings = plan.Telops.Where(t => t.Enabled && t.Type == TelopType.Headline).Select(t => t.Text);
        var chapters = plan.Series?.Chapters.Select(c => c.Title) ?? [];
        var fallback = chapters.Concat(headings).Concat([PostCopy.BodyTitle(plan), plan.Demo?.Title, candidate.Headline, candidate.HookText]);
        foreach (var raw in ai.Concat(fallback).Append(speech))
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var masked = Masking.MaskText(raw, mask);
            var clean = string.Join(" ", new string(masked.Select(ch => ch is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*' or '.' || char.IsControl(ch) ? ' ' : ch).ToArray())
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (FitExportTitle(Masking.MaskText(clean, mask), max) is { } title) return title;
        }
        return null;
    }

    static string? FitExportTitle(string text, int max)
    {
        var elements = StringInfo.GetTextElementEnumerator(text);
        int end = 0;
        while (elements.MoveNext())
        {
            var next = elements.ElementIndex + elements.GetTextElement().Length;
            if (next > max) break;
            end = next;
        }
        var title = text[..end].TrimEnd();
        return title.EnumerateRunes().Any(Rune.IsLetterOrDigit) ? title : null;
    }

    /// <summary>Series parts: label-prefixed titles, YouTube chapters (validated against YouTube's rules), links between parts, no #Shorts (vertical videos over 3 min are regular videos on YouTube).</summary>
    public static string SeriesMetadata(SeriesInfo se, EditPlan plan, string titles, string desc, string tags)
    {
        var label = $"【{se.Label}】";
        var prefixed = string.Join("\n", titles.Split('\n').Select(l =>
        {
            var m = System.Text.RegularExpressions.Regex.Match(l, @"^(\d+\.\s*)(.*)$");
            return m.Success && !m.Groups[2].Value.Contains(se.Label, StringComparison.Ordinal) ? $"{m.Groups[1].Value}{label}{m.Groups[2].Value}" : l;
        }));
        if (se.SeriesTitle.Length > 0) prefixed += $"\n{titles.Split('\n').Length + 1}. {label}{se.SeriesTitle}";
        if (plan.Language != "ja-JP")
        {
            var chapterLines = SeriesPlanner.YouTubeChapters(QaEngine.FinalChapters(plan), plan.TotalDuration);
            return LocalizedMetadata(plan, prefixed, desc, tags, chapterLines, se);
        }
        double total = plan.TotalDuration;
        var chapters = SeriesPlanner.YouTubeChapters(QaEngine.FinalChapters(plan), total);
        var chapterText = chapters != null ? string.Join("\n", chapters)
            : "（チャプターが3つ未満、または10秒未満のため、YouTube のチャプター条件を満たしません。チャプターは付けずに投稿してください）";
        var links = string.Join("\n", se.Labels.Select((l, i) => i + 1 == se.Part ? $"{l}: この動画" : $"{l}: （ここに{l}の URL を記入）"));
        var length = total > 180
            ? $"長さ {SeriesPlanner.Stamp(total, total)}。縦型でも3分を超えるため、YouTube ではショートではなく通常の動画として扱われます（YouTube ヘルプ「Understand three-minute YouTube Shorts」）。TikTok のアップロードは60分まで"
            : $"長さ {SeriesPlanner.Stamp(total, total)}。3分以内の縦型動画は YouTube でショートとして扱われます";
        return $"""
# 投稿用メタデータ案 {label}（{se.Part}/{se.Parts}。AI による提案。投稿前に内容を確認してください）

## タイトル候補（シリーズで同じ書き方にそろえると、続きを探しやすくなります）
{prefixed}

## 説明文
{desc}

## チャプター（説明文に貼り付け。YouTube の条件: 先頭 00:00・3つ以上・各10秒以上）
{chapterText}

## シリーズ
{links}

元動画: （ここに元動画の URL を記入）

## ハッシュタグ
{tags}

## 長さ
{length}

## AI 利用の開示（C-6 / FR-EXP-04）
この動画は既存の映像を切り出して字幕を付けたもので、AI による写実的な映像・音声の生成や改変は含みません。
YouTube の「AI use」は通常「いいえ」で問題ありません（YouTube ヘルプ「Disclosing use of GenAI content」）。
""";
    }

    static string LocalizedMetadata(EditPlan plan, string titles, string desc, string tags, List<string>? chapters = null, SeriesInfo? series = null)
    {
        string T(string en, string zh, string ko) => VideoLanguages.Text(plan.Language, "", en, zh, ko);
        var text = new StringBuilder();
        text.AppendLine("# " + T("Posting suggestions — review before publishing", "发布建议——发布前请检查", "게시 제안 — 게시 전에 검토하세요"));
        text.AppendLine("\n## " + T("Title suggestions", "标题建议", "제목 제안")).AppendLine(titles);
        text.AppendLine("\n## " + T("Description", "简介", "설명")).AppendLine(desc);
        if (series != null)
        {
            text.AppendLine("\n## " + T("Chapters", "章节", "챕터"));
            text.AppendLine(chapters != null ? string.Join("\n", chapters) : T("Omitted: at least 3 chapters of 10 seconds are required.", "已省略：需要至少 3 章，每章至少 10 秒。", "생략: 각 10초 이상의 챕터가 3개 이상 필요합니다."));
            text.AppendLine("\n## " + T("Series links", "系列链接", "시리즈 링크"));
            foreach (var (label, i) in series.Labels.Select((l, i) => (l, i)))
                text.AppendLine(label + ": " + (i + 1 == series.Part ? T("This video", "本视频", "이 영상") : T("(Add URL)", "（填写 URL）", "(URL 입력)")));
        }
        text.AppendLine("\n" + T("Source video: (add URL)", "原视频：（填写 URL）", "원본 영상: (URL 입력)"));
        text.AppendLine("\n## " + T("Hashtags", "话题标签", "해시태그")).AppendLine(tags);
        text.AppendLine("\n## " + T("Duration", "时长", "길이")).AppendLine(SeriesPlanner.Stamp(plan.TotalDuration, plan.TotalDuration));
        text.AppendLine("\n## " + T("AI disclosure", "AI 使用说明", "AI 사용 고지"))
            .AppendLine(T("This video uses excerpts and captions from existing footage, not AI-generated realistic video or audio. Check the publishing platform's current disclosure requirements.",
                "本视频从已有素材中剪辑并添加字幕，不包含 AI 生成的逼真视频或音频。请确认发布平台当前的披露要求。",
                "이 영상은 기존 영상의 발췌와 자막을 사용하며 AI로 생성한 사실적인 영상이나 음성을 포함하지 않습니다. 게시 플랫폼의 최신 고지 요건을 확인하세요."));
        return text.ToString();
    }
}

public sealed class QaBlockedException(List<QaResult> failures) : Exception("自動QAのハード制約に違反したため書き出しを中止しました: " + string.Join(", ", failures.Select(f => $"{f.CheckId} {f.Message} ({f.Measured})")))
{
    public List<QaResult> Failures { get; } = failures;
}


