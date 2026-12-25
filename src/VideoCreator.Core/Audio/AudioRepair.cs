using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VideoCreator.Media;
using VideoCreator.Models;
using VideoCreator.Pipeline;

namespace VideoCreator.Audio;

public sealed record AudioRepairProgress(double Fraction, string Message);

/// <summary>A gap in the sound that is still silent after the repair and its check: worth a listen.</summary>
public sealed record AudioRepairReview(int Channel, double T0, double DurationMs, string Handling);

/// <param name="Filled">Inaudible stretches (the zeros and the fades around them) whose sound is now estimated: from the other microphone, or the voice on both sides over the room tone.</param>
public sealed record AudioRepairOutcome(string Output, double Seconds, string Device, bool AdapterUsed, string? AdapterNote, IReadOnlyList<AudioRepairReview> Review, IReadOnlyList<AudioGap>? Filled = null);

public sealed class AudioRepairOptions
{
    /// <summary>Off = damaged sound is only reported, never repaired.</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>A Python with the worker's packages (empty = the environment the app sets up itself under its data folder).</summary>
    public string? PythonExe { get; set; }
    /// <summary>Set up the environment (about 3 GB, once) without asking when a repair needs it.</summary>
    public bool AutoSetup { get; set; } = true;
    /// <summary>Train Sidon's speaker adaptation on the speaker's own healthy sound when the damage is the periodic kind.</summary>
    public bool Adapt { get; set; } = true;
    /// <summary>"cuda" or "cpu" (empty = automatic).</summary>
    public string? Device { get; set; }
    /// <summary>"auto" prefers native Windows ARM64 CPU; "off" uses the x64 CPU environment instead.</summary>
    public string Arm64Native { get; set; } = "auto";
    /// <summary>Match the two channels of a recording whose one channel is much quieter (a microphone off or badly set): local, no extra setup.</summary>
    public bool BalanceChannels { get; set; } = true;
}

public interface IAudioRepairer
{
    /// <summary>Null = ready. Otherwise what is set up first (shown to the user before anything is fetched).</summary>
    string? SetupNeeded { get; }
    SpeechClarityEstimate? EstimateClarity(double channelSeconds) => null;
    Task EnsureReadyAsync(IProgress<AudioRepairProgress>? progress, CancellationToken ct);
    Task<AudioRepairOutcome> RepairAsync(string source, MediaInfo media, AudioHealthReport report, string workDir, IProgress<AudioRepairProgress>? progress, CancellationToken ct);
    /// <summary>Makes the voice of <paramref name="inputF32"/> (float32, 48 kHz, interleaved) clearer: <see cref="SpeechClarity"/>. Writes clear.f32 in <paramref name="workDir"/>.</summary>
    Task<SpeechClarityOutcome> ClarifyAsync(string inputF32, int channels, string workDir, IProgress<AudioRepairProgress>? progress, CancellationToken ct);
}

/// <param name="NoiseFloorBeforeDb">Level of the quietest stretches (the noise between words, dBFS) before; with <paramref name="NoiseFloorAfterDb"/>, how much the noise was lowered.</param>
/// <param name="BandExtended">Recorded band in Hz when it was narrow (telephone, old recorder) and the band above it was added by Sidon; null = not extended.</param>
public sealed record SpeechClarityReport(int Version, string Device, double Seconds, double NoiseFloorBeforeDb, double NoiseFloorAfterDb, double? BandExtended = null)
{
    [System.Text.Json.Serialization.JsonIgnore] public double NoiseReductionDb => Math.Max(0, NoiseFloorBeforeDb - NoiseFloorAfterDb);
    public SpeechClarityRuntime? Runtime { get; init; }
    public Dictionary<string, double>? Timing { get; init; }
    public SpeechClarityVram? VramPeakMb { get; init; }
    public double? Rtf { get; init; }
}

public sealed record SpeechClarityRuntime(string Torch, string Arch, string? Gpu, int Batch, string Precision, string? Fallback, string[] Retries)
{
    public string? Env { get; init; }
    public bool Emulated { get; init; }
}
public sealed record SpeechClarityVram(double Allocated, double Reserved);
public sealed record SpeechClarityEstimate(string Device, double? Seconds, bool SetupPending, bool Measured)
{
    public string? Arch { get; init; }
    public bool Emulated { get; init; }
}
public sealed record SpeechClarityOutcome(string Output, SpeechClarityReport Report);

/// <summary>
/// 「音声のクリア化」, done by the Python worker (<c>audio-repair/vcrepair/clarity.py</c>) on the sound after the repair and the channel matching:
/// MossFormer2_SE_48K (ClearerVoice-Studio, Apache-2.0) removes noise and room with a 48 kHz mask (it scales what was recorded, so no words are invented);
/// a narrow-band recording also gets the band above it from Sidon, only where Sidon's own low band matches the recording (STOI); a little of the original
/// is mixed back (the noise is lowered by at most 30 dB); then a linear-phase 80 Hz high-pass, a presence lift bounded to 3 dB towards the ANSI S3.5
/// standard speech spectrum, and a split-band de-esser. Loudness is left to the render.
/// </summary>
public static class SpeechClarity
{
    /// <summary>Bumped when the clarity changes what it produces: working copies of older versions are made again.</summary>
    public const int Version = 1;
}

public static class AudioRepair
{
    /// <summary>Bumped when the repair changes what it produces: working copies of older versions are made again.
    /// 2: a gap is the whole inaudible stretch around the zeros (the recorder's fades included) and every one is filled, then checked on the result.</summary>
    public const int Version = 2;

    public static string WorkDir(string baseCacheDir) => Path.Combine(baseCacheDir, Folder(Version, null));

    /// <summary>Folder of a working copy: what was done, in order, with its versions: "audio-repair-v2" (repaired), "audio-repair-v2-balance-v1" (repaired,
    /// channels matched), "audio-balance-v1" (only matched), "audio-repair-v2-clarity-v1" / "audio-clarity-v1" (and the voice made clearer).</summary>
    public static string Folder(int? repairVersion, int? balanceVersion, int? clarityVersion = null)
    {
        var parts = new List<string>();
        if (repairVersion is { } r) parts.Add($"repair-v{r}");
        if (balanceVersion is { } b) parts.Add($"balance-v{b}");
        if (clarityVersion is { } c) parts.Add($"clarity-v{c}");
        return parts.Count > 0 ? "audio-" + string.Join("-", parts) : throw new ArgumentException("nothing was done to the sound");
    }

    /// <summary>Rough minutes of work (GPU): keep-set search and interpolation, the adaptation, then Sidon at about a fifth of real time per damaged channel.</summary>
    public static int EstimateMinutes(AudioHealthReport r) =>
        (int)Math.Ceiling((r.Segments.Any(s => s.Kind == AudioDamageKind.Periodic) ? 10 : 1) + r.Duration / 60 * (0.2 * Math.Max(1, r.DamagedChannels.Count()) + 0.1));

    /// <summary>
    /// The working copy's file: QuickTime/MP4 sources stay QuickTime (their picture timestamps can start before zero, which Matroska cannot keep),
    /// everything else becomes Matroska.
    /// </summary>
    public static string WorkingCopyPath(string workDir, string original) =>
        Path.Combine(workDir, Path.GetFileNameWithoutExtension(original) + (Path.GetExtension(original).ToLowerInvariant() is ".mov" or ".mp4" or ".m4v" ? ".mov" : ".mkv"));

    /// <summary>
    /// The working copy: the registered file's picture copied as it is and the repaired sound (24-bit PCM in QuickTime, FLAC in Matroska). The sound is placed at
    /// the original audio stream's own start time, so picture and sound keep their offset; the copy's picture timestamps are checked against the original's.
    /// </summary>
    public static async Task<MediaInfo> MakeWorkingCopyAsync(FFmpeg ff, MediaProbe probe, string original, string repairedF32, int channels, string dest, CancellationToken ct, IProgress<double>? progress = null, double duration = 0)
    {
        double start = await AudioStartAsync(ff, original, ct);
        bool mov = dest.EndsWith(".mov", StringComparison.OrdinalIgnoreCase);
        var tmp = dest + ".tmp" + Path.GetExtension(dest);
        try
        {
            await ff.RunFfmpegCheckedAsync(["-y", "-v", "error", "-nostdin", "-i", original,
                "-f", "f32le", "-ar", AudioHealth.SampleRate.ToString(), "-ac", channels.ToString(), "-itsoffset", start.ToString("0.######", CultureInfo.InvariantCulture), "-i", repairedF32,
                "-map", "0:v:0", "-map", "1:a:0", "-map_metadata", "0", "-c:v", "copy", .. (mov ? new[] { "-c:a", "pcm_s24le" } : ["-c:a", "flac", "-sample_fmt", "s32"]), "-shortest", tmp], ct, progress: progress, duration: duration);
            File.Move(tmp, dest, true);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
        // a container that cannot hold the original's timestamps shifts the picture against the sound without any sign in start_time
        double a = await FirstPictureTimeAsync(ff, original, ct), b = await FirstPictureTimeAsync(ff, dest, ct);
        if (Math.Abs(a - b) > 0.001)
        {
            File.Delete(dest);
            throw new PipelineException("E-AUDIO-REPAIR", $"音声を直した動画で映像の時刻が元とずれました（{(b - a) * 1000:+0;-0} ミリ秒）。作成をやめました");
        }
        return await probe.ProbeAsync(dest, ct);
    }

    /// <summary>Time of the earliest of the first picture packets (with B-frames the first in file order is not the earliest); negative when the file starts with pre-roll.</summary>
    static async Task<double> FirstPictureTimeAsync(FFmpeg ff, string file, CancellationToken ct)
    {
        var r = await ff.RunProbeAsync(["-v", "error", "-select_streams", "v:0", "-read_intervals", "%+#8", "-show_entries", "packet=pts_time", "-of", "csv=p=0", file], ct);
        var times = r.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => double.TryParse(x.TrimEnd(','), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : double.NaN).Where(v => !double.IsNaN(v)).ToList();
        return times.Count == 0 ? 0 : times.Min();
    }

    static async Task<double> AudioStartAsync(FFmpeg ff, string file, CancellationToken ct)
    {
        var r = await ff.RunProbeAsync(["-v", "error", "-select_streams", "a:0", "-show_entries", "stream=start_time", "-of", "default=nw=1:nk=1", file], ct);
        return double.TryParse(r.StdOut.Trim().Split('\n')[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v > 0 ? v : 0;
    }

    /// <summary>The pre-check warnings, one fixed sentence each (the UI translates them). Empty = nothing to say. <paramref name="balance"/>: the channels are matched.</summary>
    public static List<string> Warnings(AudioHealthReport r, string? setupNeeded, bool balance = true)
    {
        var list = new List<string>();
        if (balance && r.Balance is { NeedsCorrection: true } b)
        {
            if (b.CopyLoud)
                list.Add($"E-AUDIO-BALANCE: {ChannelName(b.Quiet, 2)}には声がほとんど入っていないため、生成の前に自動で{ChannelName(b.Loud, 2)}の音を左右の両方に使います（操作は不要です）。");
            else if (b.GainDb >= ChannelBalance.MinDifferenceDb)
                list.Add($"E-AUDIO-BALANCE: {ChannelName(b.Quiet, 2)}の声が{ChannelName(b.Loud, 2)}より約{b.GainDb:0} dB小さいため、生成の前に自動で大きい方に揃えます（操作は不要です）。");
            foreach (var g in b.Dead.GroupBy(d => d.Channel))
                list.Add($"E-AUDIO-BALANCE: {ChannelName(g.Key, 2)}の音が{g.Count()}か所で途切れているため（{string.Join(", ", g.Take(3).Select(d => $"{Clock(d.T0)}-{Clock(d.T1)}"))}{(g.Count() > 3 ? ", ..." : "")}）、生成の前に自動でその間は{ChannelName(1 - g.Key, 2)}の音を使います（操作は不要です）。");
        }
        if (!r.NeedsRepair) return list;
        foreach (var ch in r.DamagedChannels)
            foreach (var kind in new[] { AudioDamageKind.Periodic, AudioDamageKind.Clipping })
            {
                var segs = r.Segments.Where(s => s.Channel == ch && s.Kind == kind).ToList();
                if (segs.Count == 0) continue;
                string what = kind == AudioDamageKind.Periodic ? "音割れ（周期的な歪み）" : "音割れ（振幅の頭打ち）";
                list.Add($"E-AUDIO-DAMAGE: {ChannelName(ch, r.Channels)}に{what}を検出しました（{string.Join(", ", segs.Take(3).Select(s => $"{Clock(s.T0)}-{Clock(s.T1)}"))}{(segs.Count > 3 ? ", ..." : "")}）。");
            }
        if (r.SpeechDropouts > 0) list.Add($"E-AUDIO-GAPS: 音切れ（無音の欠落）が{r.Dropouts.Count}か所あり、うち発話の途中が{r.SpeechDropouts}か所です。");
        list.Add($"E-AUDIO-PLAN: 生成の前に自動で修復します（約{EstimateMinutes(r)}分の追加処理。操作は不要です）。");
        if (setupNeeded != null) list.Add("E-AUDIO-SETUP: " + setupNeeded + "。");
        return list;
    }
    public static string ChannelName(int channel, int channels) => channels == 1 ? "音声" : channel == 0 ? "左チャンネル" : "右チャンネル";
    public static string Clock(double t) => TimeSpan.FromSeconds(Math.Round(t)).ToString(t >= 3600 ? @"h\:mm\:ss" : @"m\:ss");
}

/// <summary>Runs the Python worker (<c>audio-repair/vcrepair</c>) and keeps its environment: a private Python with PyTorch under the app's data folder.</summary>
public sealed class PythonAudioRepairer(FFmpeg ff, AudioRepairOptions options, string root, string? scriptsDir, Action<string>? log = null) : IAudioRepairer
{
    const string SetupMessage = "初回のみ、音声修復の部品（約 3 GB。PyTorch と音声修復・クリア化のモデル）をこの PC に取得します。音声は PC の外へ送りません";
    readonly Action<string> _log = log ?? (_ => { });
    static readonly SemaphoreSlim Gate = new(1);
    readonly Lazy<SetupRuntime> _runtime = new(() => ChooseSetupRuntime(options, root, log));
    SetupRuntime? _setupFallback;
    SetupRuntime Runtime => Volatile.Read(ref _setupFallback) ?? _runtime.Value;
    readonly object _rtfLock = new();
    string RtfPath => Path.Combine(root, "rtf.json");
    string ClarityEnv => Configured ? "configured" : Runtime.EnvName;
    string ClarityRtfKey(string device, bool sidon) => $"{ClarityEnv}:{device}:{(sidon ? "sidon" : "denoise")}";

    internal sealed record SetupRuntime(string PythonRequest, string EnvName, string? TorchTag, string? TorchVersion,
        string? AudioVersion, string? WheelPlatform, string Label, string Device, string? CudaDevice, string Detail,
        string? Error = null, string? WheelIndex = null, SetupRuntime? Fallback = null, string? SetupFallbackReason = null);

    public string EnvDir => Path.Combine(root, Runtime.EnvName);
    // Raised when an existing environment lacks packages the worker now needs (2: python-soxr on Windows ARM64; 3: ClearerVoice-Studio for the clarity).
    const int SetupRevision = 3;
    // The environment's own version, apart from AudioRepair.Version: a new repair does not need the 3 GB of packages fetched again.
    const int EnvVersion = 1;
    internal string ReadyFile => ReadyFileOf(root, Runtime, SetupRevision);
    static string ReadyFileOf(string root, SetupRuntime runtime, int revision) =>
        Path.Combine(root, $"ready-v{EnvVersion}.{revision}-{runtime.EnvName}-{runtime.TorchVersion ?? "default"}.json");
    static string PythonOf(string root, SetupRuntime runtime) => Path.Combine(root, runtime.EnvName,
        OperatingSystem.IsWindows() ? "Scripts" : "bin", OperatingSystem.IsWindows() ? "python.exe" : "python");
    static bool IsReady(string root, SetupRuntime runtime) =>
        File.Exists(ReadyFileOf(root, runtime, SetupRevision)) && File.Exists(PythonOf(root, runtime));
    static readonly string SetupBuild = typeof(PythonAudioRepairer).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? $"{EnvVersion}.{SetupRevision}";
    static string FallbackPath(string root, SetupRuntime runtime) => Path.Combine(root, $"fallback-{runtime.EnvName}.json");
    // ClearerVoice-Studio's package pins old numpy/torch and pulls a dozen training-only packages: it is installed without them, its few runtime needs being in requirements.txt.
    const string ClearVoicePackage = "clearvoice==0.1.2";
    public string PythonPath => Configured ? options.PythonExe! : PythonOf(root, Runtime);
    bool Configured => !string.IsNullOrWhiteSpace(options.PythonExe);
    string PythonProcessPath => Configured ? PythonPath : LongPath(PythonPath);
    public bool HasWorker => scriptsDir != null && Directory.Exists(Path.Combine(scriptsDir, "vcrepair"));

    // Python inherits this prefix as sys.prefix, allowing pip to extract deeply nested wheel files without changing Windows policy.
    internal static string LongPath(string path)
    {
        if (!OperatingSystem.IsWindows()) return path;
        var full = Path.GetFullPath(path);
        if (full.StartsWith(@"\\?\", StringComparison.Ordinal) || full.StartsWith(@"\\.\", StringComparison.Ordinal)) return full;
        return full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
    }

    public string? SetupNeeded => !HasWorker ? "音声修復の部品（audio-repair フォルダー）が見つからないため、修復できません"
        : Configured ? (File.Exists(PythonPath) ? null : $"設定した Python（{PythonPath}）が見つかりません")
        : Runtime.Error ?? (IsReady(root, Runtime) ? null : SetupMessage);

    public async Task EnsureReadyAsync(IProgress<AudioRepairProgress>? progress, CancellationToken ct)
    {
        if (!HasWorker) throw new PipelineException("E-AUDIO-REPAIR", "音声修復の部品（audio-repair フォルダー）が見つかりません");
        if (SetupNeeded == null) return;
        if (Configured) throw new PipelineException("E-AUDIO-REPAIR", SetupNeeded);
        if (Runtime.Error is { } error) throw new PipelineException("E-AUDIO-REPAIR", error);
        if (!options.AutoSetup) throw new PipelineException("E-AUDIO-REPAIR", "音声修復の部品が未取得です。設定で自動取得をオンにするか、scripts/get-audio-repair.ps1 を実行してください");
        await Gate.WaitAsync(ct);
        try
        {
            if (SetupNeeded == null) return;
            var runtime = Runtime;
            var ready = await PrepareWithFallbackAsync(runtime, root, selected => IsReady(root, selected)
                ? Task.CompletedTask : SetUpAsync(selected, progress, ct), message =>
            {
                progress?.Report(new AudioRepairProgress(0, message));
                _log("audio-repair setup: " + message);
            }, ct);
            if (ready != runtime) Volatile.Write(ref _setupFallback, ready);
        }
        finally { Gate.Release(); }
    }

    internal static async Task<SetupRuntime> PrepareWithFallbackAsync(SetupRuntime runtime, string root,
        Func<SetupRuntime, Task> prepare, Action<string> warn, CancellationToken ct)
    {
        string reason;
        try
        {
            await prepare(runtime);
            return runtime;
        }
        catch (Exception ex) when (runtime.Fallback != null && !ct.IsCancellationRequested
            && ex is PipelineException or HttpRequestException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or TimeoutException or OperationCanceledException)
        {
            reason = $"ARM64 CPU 用の準備に失敗したため、x64 互換実行でやり直します: {ex.Message}";
        }
        ct.ThrowIfCancellationRequested();
        warn(reason);
        var fallback = runtime.Fallback!;
        await prepare(fallback);
        try
        {
            var path = FallbackPath(root, runtime);
            var temporary = path + ".tmp";
            await File.WriteAllTextAsync(temporary, Json.Serialize(new { build = SetupBuild, torch = runtime.TorchVersion, reason }), ct);
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            warn($"互換実行の選択を保存できませんでした: {ex.Message}");
        }
        return fallback with { SetupFallbackReason = reason };
    }

    internal static SetupRuntime UseSavedFallback(SetupRuntime runtime, string root, Action<string>? log)
    {
        if (runtime.Fallback is not { } fallback || IsReady(root, runtime))
            return runtime;
        try
        {
            using var saved = JsonDocument.Parse(File.ReadAllText(FallbackPath(root, runtime)));
            var value = saved.RootElement;
            if (value.ValueKind == JsonValueKind.Object
                && value.TryGetProperty("build", out var build) && build.ValueKind == JsonValueKind.String && build.ValueEquals(SetupBuild)
                && value.TryGetProperty("torch", out var torch) && torch.ValueKind == JsonValueKind.String && torch.ValueEquals(runtime.TorchVersion)
                && value.TryGetProperty("reason", out var reason) && reason.ValueKind == JsonValueKind.String
                && reason.GetString() is { Length: > 0 } message)
            {
                log?.Invoke("audio-repair setup: " + message);
                return fallback with { SetupFallbackReason = message };
            }
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            log?.Invoke($"audio-repair setup: 互換実行の選択を読み取れませんでした: {ex.Message}");
        }
        return runtime;
    }

    async Task SetUpAsync(SetupRuntime runtime, IProgress<AudioRepairProgress>? progress, CancellationToken ct)
    {
        void P(double f, string m) { progress?.Report(new AudioRepairProgress(f, m)); _log("audio-repair setup: " + m); }
        var envDir = Path.Combine(root, runtime.EnvName);
        var python = LongPath(PythonOf(root, runtime));
        bool arm64 = runtime.WheelPlatform == "win_arm64";
        Directory.CreateDirectory(root);
        var pip = new Dictionary<string, string> { ["PIP_DISABLE_PIP_VERSION_CHECK"] = "1", ["PIP_NO_INPUT"] = "1" };
        var requirements = LongPath(Path.Combine(scriptsDir!, "requirements.txt"));
        if (Enumerable.Range(2, SetupRevision - 2).Any(r => File.Exists(ReadyFileOf(root, runtime, r))) && File.Exists(python))
        {
            // An environment of an earlier revision has Python and PyTorch: only the packages added since are fetched (a few MB, not 3 GB).
            P(0.3, "音声修復の準備: 音声クリア化のパッケージを追加しています");
            await InstallDependenciesAsync();
            await PrepareAsync(0.6);
            return;
        }
        P(0.01, $"音声修復の準備: {runtime.Label}を使用します（{runtime.Detail}）");
        P(0.02, "音声修復の準備: パッケージ管理ツール（uv）を取得しています");
        var uv = await FetchUvAsync(ct);
        var tools = new Dictionary<string, string>
        {
            ["UV_PYTHON_INSTALL_DIR"] = Path.Combine(root, "python"), ["UV_CACHE_DIR"] = Path.Combine(root, "uv-cache"),
            ["UV_NO_PROGRESS"] = "1", ["UV_PYTHON_PREFERENCE"] = "only-managed",
            // the system's TLS stack (and its certificates, as proxies of companies need) rather than uv's own: some gateways close its TLS 1.3 handshake
            ["UV_NATIVE_TLS"] = "1",
        };
        P(0.06, "音声修復の準備: Python を用意しています");
        await RunToolAsync(uv, ["venv", envDir, "--python", runtime.PythonRequest, "--allow-existing"], tools, ct);
        await RunToolAsync(python, ["-m", "ensurepip", "--upgrade"], new Dictionary<string, string>(), ct);
        if (OperatingSystem.IsWindows())
        {
            var platform = await RunToolAsync(python, ["-c", "import sysconfig; print(sysconfig.get_platform())"], new Dictionary<string, string>(), ct);
            var expected = arm64 ? "win-arm64" : "win-amd64";
            if (platform.Trim() != expected)
                throw new PipelineException("E-AUDIO-REPAIR", $"音声修復には {expected} Python が必要ですが、{platform.Trim()} が選ばれました（{python}）");
        }
        var wheels = new List<string>();
        if (runtime.TorchTag != null)
        {
            // PyTorch's own index, fetched with the system's TLS stack and checked against the SHA-256 the index publishes
            P(0.15, $"音声修復の準備: PyTorch（{runtime.Label}）を取得しています。数分かかります");
            var dir = Path.Combine(root, "wheels");
            Directory.CreateDirectory(dir);
            int reported = -1;
            wheels.Add(LongPath(await FetchTorchWheelAsync("torch", runtime, dir, f =>
            {
                int percent = (int)(f * 100);
                if (percent == reported) return;
                reported = percent;
                P(0.15 + 0.5 * f, $"音声修復の準備: PyTorch（{runtime.Label}）を取得しています（{f:P0}）");
            }, ct)));
            if (runtime.AudioVersion != null)
            {
                int audioReported = -1;
                wheels.Add(LongPath(await FetchTorchWheelAsync("torchaudio", runtime, dir, f =>
                {
                    int percent = (int)(f * 10);
                    if (percent == audioReported) return;
                    audioReported = percent;
                    P(0.65 + 0.03 * f, $"音声修復の準備: torchaudio を取得しています（{f:P0}）");
                }, ct)));
            }
        }
        P(0.7, "音声修復の準備: PyTorch と音声処理のパッケージを入れています");
        if (arm64)
        {
            wheels.Add(LongPath(await BundledWheelAsync(scriptsDir!, SoxrArm64Wheel, SoxrArm64Sha256, ct)));
            await RunToolAsync(python, ["-m", "pip", "install", "--ignore-installed", "--no-deps", .. wheels], pip, ct);
            await InstallDependenciesAsync();
        }
        else
        {
            await RunToolAsync(python, ["-m", "pip", "install", "--ignore-installed", .. (wheels.Count > 0 ? wheels : ["torch", "torchaudio"]),
                "-r", requirements], pip, ct);
            await RunToolAsync(python, ["-m", "pip", "install", "--no-deps", ClearVoicePackage], pip, ct);
        }
        try { Directory.Delete(Path.Combine(root, "wheels"), true); } catch (IOException) { }
        await PrepareAsync(0.8);

        async Task InstallDependenciesAsync()
        {
            if (arm64)
            {
                var locked = LongPath(Path.Combine(scriptsDir!, "requirements-win-arm64.lock"));
                await RunToolAsync(python, ["-m", "pip", "install", "--ignore-installed", "--require-hashes", "--only-binary=:all:", "--no-deps", "-r", locked], pip, ct);
            }
            else
            {
                await RunToolAsync(python, ["-m", "pip", "install", "-r", requirements], pip, ct);
                await RunToolAsync(python, ["-m", "pip", "install", "--no-deps", ClearVoicePackage], pip, ct);
            }
        }

        async Task PrepareAsync(double at)
        {
            P(at, "音声修復の準備: 音声修復モデル（Sidon）と音声クリア化モデル（MossFormer2）を取得しています");
            var check = await RunToolAsync(python, ["-m", "vcrepair", "prepare", runtime.Device], new Dictionary<string, string>(), ct, scriptsDir, runtime.CudaDevice);
            ValidatePreparedWorker(check, runtime);
            if (ClarityProblem(check) is { } problem)
            {
                if (runtime.Fallback != null) throw new PipelineException("E-AUDIO-REPAIR", "ARM64 の音声クリア化モデルを使用できません: " + problem);
                _log("audio-repair setup: clarity unavailable: " + problem);
            }
            await File.WriteAllTextAsync(ReadyFileOf(root, runtime, SetupRevision), Json.Serialize(new { version = AudioRepair.Version, at = DateTimeOffset.UtcNow, torch = runtime.Label, device = runtime.Device }), ct);
            P(1, "音声修復の準備が終わりました");
        }
    }

    /// <summary>Null when prepare loaded the clarity model; otherwise why not. The repair stays usable either way: the clarity's failure is reported when it is asked for.</summary>
    internal static string? ClarityProblem(string output)
    {
        var line = output.Split('\n').FirstOrDefault(s => s.StartsWith("VC ", StringComparison.Ordinal));
        if (line == null) return "no result";
        try
        {
            using var doc = JsonDocument.Parse(line[3..]);
            return doc.RootElement.TryGetProperty("clarity", out var c) && c.ValueKind == JsonValueKind.String ? (c.GetString() == "ready" ? null : c.GetString()) : "not checked";
        }
        catch (JsonException) { return "unreadable result"; }
    }

    static SetupRuntime ChooseSetupRuntime(AudioRepairOptions options, string root, Action<string>? log)
    {
        var requested = options.Device?.Trim().ToLowerInvariant();
        var cuda = OperatingSystem.IsWindows() && requested != "cpu" ? CudaDriver.Probe() : null;
        var selected = UseSavedFallback(SelectSetupRuntime(OperatingSystem.IsWindows(), RuntimeInformation.OSArchitecture, requested, cuda, options.Arm64Native), root, log);
        log?.Invoke($"audio-repair: {selected.Label} ({selected.Detail})");
        return selected;
    }

    internal static SetupRuntime SelectSetupRuntime(bool windows, Architecture architecture, string? requested, CudaInfo? cuda, string? arm64Native = "auto")
    {
        requested = string.IsNullOrWhiteSpace(requested) ? null : requested.Trim().ToLowerInvariant();
        string detail = requested == "cpu" ? "CPU が指定されています" : cuda?.Detail is { Length: > 0 } why ? why : "対応する CUDA GPU がありません";
        SetupRuntime cpu = windows
            ? new("cpython-3.12-windows-x86_64-none", "env-x64-cpu", "cpu", "2.6.0", "2.6.0", "win_amd64",
                architecture == Architecture.Arm64 ? "CPU 用（x64 互換実行）" : "CPU 用", "cpu", null, detail)
            : new("3.12", "env", null, null, null, null, "CPU 用", "cpu", null, detail);

        if (requested is not (null or "cpu" or "cuda"))
            return cpu with { Error = $"音声修復の Device は cpu または cuda を指定してください（{requested}）" };
        if (windows && architecture is not (Architecture.X64 or Architecture.Arm64))
            return cpu with { Error = $"この Windows のアーキテクチャ（{architecture}）には音声修復の Python がありません" };
        arm64Native = string.IsNullOrWhiteSpace(arm64Native) ? "auto" : arm64Native.Trim().ToLowerInvariant();
        if (windows && architecture == Architecture.Arm64 && arm64Native is not ("auto" or "off"))
            return cpu with { Error = $"音声修復の Arm64Native は auto または off を指定してください（{arm64Native}）" };
        if (requested != "cpu" && windows && cuda is { Devices.Count: > 0 })
        {
            if (architecture == Architecture.Arm64 && cuda.DriverVersion >= 13040)
            {
                // NVIDIA's ARM64 wheel contains sm_89, sm_103, sm_120 and sm_121 (plus compute_103/121 PTX).
                var native = cuda.Devices.FirstOrDefault(g => g.Major == 8 && g.Minor >= 9
                    || g.Major == 10 && g.Minor >= 3 || g.Major == 12);
                if (native != null)
                    return new("cpython-3.12-windows-aarch64-none", "env-arm64-cu134", "cu134", "2.14.0", "2.11.0", "win_arm64",
                        "NVIDIA GPU 用（ARM64 / CUDA 13.4）", "cuda", native.Uuid,
                        $"CUDA driver {cuda.DriverVersion}, compute capability {native.Major}.{native.Minor}",
                        WheelIndex: "https://pypi.nvidia.com/nvtorch_oot/");
            }
            foreach (var gpu in cuda.Devices)
            {
                string gpuDetail = $"CUDA driver {cuda.DriverVersion}, compute capability {gpu.Major}.{gpu.Minor}";
                if (gpu.Major is 10 or 12 && cuda.DriverVersion >= 12080)
                    return new("cpython-3.12-windows-x86_64-none", "env-x64-cu128", "cu128", "2.7.1", "2.7.1", "win_amd64",
                        "NVIDIA GPU 用（x64 / CUDA 12.8）", "cuda", gpu.Uuid, gpuDetail);
                if (gpu.Major is >= 5 and <= 9 && cuda.DriverVersion >= 12040)
                    return new("cpython-3.12-windows-x86_64-none", "env-x64-cu124", "cu124", "2.6.0", "2.6.0", "win_amd64",
                        "NVIDIA GPU 用（x64 / CUDA 12.4）", "cuda", gpu.Uuid, gpuDetail);
                if (gpu.Major is >= 5 and <= 9 && cuda.DriverVersion >= 11080)
                    return new("cpython-3.12-windows-x86_64-none", "env-x64-cu118", "cu118", "2.6.0", "2.6.0", "win_amd64",
                        "NVIDIA GPU 用（x64 / CUDA 11.8）", "cuda", gpu.Uuid, gpuDetail);
            }
            detail = $"対応する PyTorch がありません（CUDA driver {cuda.DriverVersion}; GPU {string.Join(", ", cuda.Devices.Select(g => $"{g.Major}.{g.Minor}"))}）";
        }
        cpu = cpu with { Detail = detail };
        if (requested == "cuda") return cpu with { Error = $"CUDA が指定されましたが利用できません: {detail}" };
        if (windows && architecture == Architecture.Arm64 && arm64Native == "auto")
            return new("cpython-3.12-windows-aarch64-none", "env-arm64-cpu", "cpu", "2.15.0", null, "win_arm64",
                "CPU 用（ARM64）", "cpu", null, detail, Fallback: cpu);
        return cpu;
    }

    internal static void ValidatePreparedWorker(string output, SetupRuntime runtime)
    {
        var line = output.Split('\n').FirstOrDefault(s => s.StartsWith("VC ", StringComparison.Ordinal));
        if (line == null) throw new PipelineException("E-AUDIO-REPAIR", "音声修復モデルの確認結果がありません: " + Tail(output));
        try
        {
            using var doc = JsonDocument.Parse(line[3..]);
            var result = doc.RootElement;
            if (result.ValueKind == JsonValueKind.Object)
            {
                static string? Field(JsonElement obj, string name) =>
                    obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                bool ready = Field(result, "models") == "ready" && Field(result, "timing") == "ready" && Field(result, "dsp") == "ready";
                bool device = Field(result, "device") == runtime.Device;
                bool cuda = result.TryGetProperty("cuda", out var available) && available.ValueKind == JsonValueKind.True;
                bool torch = runtime.TorchVersion == null || Field(result, "torch") == $"{runtime.TorchVersion}+{runtime.TorchTag}";
                bool audio = runtime.AudioVersion == null || Field(result, "torchaudio") == $"{runtime.AudioVersion}+{runtime.TorchTag}";
                if (ready && device && torch && audio && (runtime.Device != "cuda" || cuda)) return;
            }
        }
        catch (JsonException ex) { throw new PipelineException("E-AUDIO-REPAIR", "音声修復モデルの確認結果が不正です: " + ex.Message); }
        throw new PipelineException("E-AUDIO-REPAIR", "指定した PyTorch / デバイスで音声修復モデルを使用できません: " + Tail(line));
    }

    async Task<string> FetchTorchWheelAsync(string package, SetupRuntime runtime, string dir, Action<double> progress, CancellationToken ct)
    {
        var tag = runtime.TorchTag!;
        var version = package == "torch" ? runtime.TorchVersion! : runtime.AudioVersion!;
        var index = runtime.WheelIndex ?? $"https://download.pytorch.org/whl/{tag}/";
        var pageUrl = $"{index}{package}/";
        using var http = new HttpClient { Timeout = TimeSpan.FromHours(2) };
        var page = await http.GetStringAsync(pageUrl, ct);
        var m = System.Text.RegularExpressions.Regex.Match(page, $@"href=""([^""#]*{package}-{System.Text.RegularExpressions.Regex.Escape(version)}(?:%2B|\+){tag}-cp312-cp312-{runtime.WheelPlatform}\.whl)#sha256=([0-9a-f]{{64}})""", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!m.Success) throw new PipelineException("E-AUDIO-REPAIR", $"PyTorch の配布元に {package} {version}（{tag} / {runtime.WheelPlatform}）が見つかりませんでした");
        var url = new Uri(new Uri(pageUrl), System.Net.WebUtility.HtmlDecode(m.Groups[1].Value));
        var file = Path.Combine(dir, Uri.UnescapeDataString(Path.GetFileName(url.AbsolutePath)));
        if (!File.Exists(file) || await Sha256OfAsync(file, ct) != m.Groups[2].Value)
        {
            using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();
            long total = resp.Content.Headers.ContentLength ?? 0, done = 0;
            await using (var src = await resp.Content.ReadAsStreamAsync(ct))
            await using (var dst = File.Create(file))
            {
                var buffer = new byte[1 << 20]; int n;
                while ((n = await src.ReadAsync(buffer, ct)) > 0) { await dst.WriteAsync(buffer.AsMemory(0, n), ct); done += n; if (total > 0) progress((double)done / total); }
            }
            if (await Sha256OfAsync(file, ct) != m.Groups[2].Value) { File.Delete(file); throw new PipelineException("E-AUDIO-REPAIR", $"{package} のハッシュが配布元の公開値と一致しません。取得をやめました"); }
        }
        progress(1);
        return file;
    }

    static async Task<string> Sha256OfAsync(string file, CancellationToken ct)
    {
        await using var fs = File.OpenRead(file);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(fs, ct));
    }

    // PyPI has no Windows ARM64 build of python-soxr; scripts/build-soxr-arm64.ps1 builds this one from the pinned source release.
    internal const string SoxrArm64Wheel = "soxr-1.1.0-cp312-abi3-win_arm64.whl";
    internal const string SoxrArm64Sha256 = "e817b42f8a57db15612e0a003516fcc7e7506b7ccb96107837ac04373bddefcf";

    internal static async Task<string> BundledWheelAsync(string scriptsDir, string name, string sha256, CancellationToken ct)
    {
        var file = Path.Combine(scriptsDir, "wheels", name);
        if (!File.Exists(file))
            throw new PipelineException("E-AUDIO-REPAIR", $"音声修復の部品（audio-repair/wheels/{name}）が見つかりません。アプリを入れ直してください");
        if (await Sha256OfAsync(file, ct) != sha256)
            throw new PipelineException("E-AUDIO-REPAIR", $"音声修復の部品（audio-repair/wheels/{name}）が壊れています。アプリを入れ直してください");
        return file;
    }
    /// <summary>uv (Astral, MIT/Apache-2.0): downloads Python and the packages. The release's SHA-256 file is checked before it is run.</summary>
    async Task<string> FetchUvAsync(CancellationToken ct)
    {
        var dir = Path.Combine(root, "uv");
        var exe = Path.Combine(dir, OperatingSystem.IsWindows() ? "uv.exe" : "uv");
        if (File.Exists(exe)) return exe;
        string asset = OperatingSystem.IsWindows()
            ? (System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "uv-aarch64-pc-windows-msvc.zip" : "uv-x86_64-pc-windows-msvc.zip")
            : "uv-aarch64-apple-darwin.tar.gz";
        var url = "https://github.com/astral-sh/uv/releases/latest/download/" + asset;
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        var expected = (await http.GetStringAsync(url + ".sha256", ct)).Trim().Split(' ', '\t')[0].ToLowerInvariant();
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, asset);
        await using (var fs = File.Create(file)) await (await http.GetStreamAsync(url, ct)).CopyToAsync(fs, ct);
        string actual;
        await using (var fs = File.OpenRead(file)) actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(fs, ct));
        if (actual != expected) { File.Delete(file); throw new PipelineException("E-AUDIO-REPAIR", "パッケージ管理ツール（uv）のハッシュが公開値と一致しません。取得をやめました"); }
        if (asset.EndsWith(".zip", StringComparison.Ordinal))
        {
            using var zip = ZipFile.OpenRead(file);
            zip.GetEntry("uv.exe")!.ExtractToFile(exe, true);
        }
        else
        {
            await RunToolAsync("tar", ["-xzf", file, "-C", dir, "--strip-components=1"], new Dictionary<string, string>(), ct);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        File.Delete(file);
        return exe;
    }

    internal async Task<string> RunToolAsync(string exe, IEnumerable<string> args, IDictionary<string, string> env, CancellationToken ct,
        string? pythonPath = null, string? cudaDevice = null)
    {
        var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        psi.Environment["PYTHONIOENCODING"] = "utf-8";
        foreach (var a in args) psi.ArgumentList.Add(a);
        foreach (var (k, v) in env) psi.Environment[k] = v;
        if (pythonPath != null) { Env(psi, cudaDevice); psi.WorkingDirectory = LongPath(pythonPath); }
        _log($"audio-repair setup: {Path.GetFileName(exe)} {string.Join(' ', psi.ArgumentList)}");
        using var p = VideoCreator.Media.ChildProcesses.Start(psi) ?? throw new PipelineException("E-AUDIO-REPAIR", $"{Path.GetFileName(exe)} を起動できませんでした");
        using var reg = ct.Register(() => { try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { } });
        var err = p.StandardError.ReadToEndAsync(CancellationToken.None);
        var outText = await p.StandardOutput.ReadToEndAsync(CancellationToken.None);
        await p.WaitForExitAsync(CancellationToken.None);
        var errText = await err;
        ct.ThrowIfCancellationRequested();
        if (p.ExitCode != 0) throw new PipelineException("E-AUDIO-REPAIR", $"{Path.GetFileName(exe)} が失敗しました（{p.ExitCode}）: {Tail((outText + "\n" + errText).Trim())}");
        return outText;
    }
    static string Tail(string s) => s.Length <= 600 ? s : "…" + s[^600..];

    public async Task<AudioRepairOutcome> RepairAsync(string source, MediaInfo media, AudioHealthReport report, string workDir, IProgress<AudioRepairProgress>? progress, CancellationToken ct)
    {
        await EnsureReadyAsync(progress, ct);
        Directory.CreateDirectory(workDir);
        int channels = AudioHealth.ChannelsOf(media);
        var jobFile = Path.Combine(workDir, "job.json");
        var device = Configured ? options.Device?.Trim().ToLowerInvariant() : Runtime.Device;
        var job = new { ffmpeg = ff.FfmpegPath, source, work_dir = workDir, channels, report, options = new { adapt = options.Adapt, device } };
        await File.WriteAllTextAsync(jobFile, Json.Serialize(job), ct);
        var r = await RunWorkerAsync("run", jobFile, progress, Overall, "音声の修復に失敗しました: ", ct);
        var review = new List<AudioRepairReview>();
        var filled = new List<AudioGap>();
        if (r.TryGetProperty("dropouts", out var drops))
            foreach (var d in drops.EnumerateArray())
            {
                if (d.TryGetProperty("review", out var rv) && rv.GetBoolean())
                    review.Add(new AudioRepairReview(d.GetProperty("channel").GetInt32(), d.GetProperty("t0").GetDouble(), d.GetProperty("duration_ms").GetDouble(), d.GetProperty("handling").GetString() ?? ""));
                if (d.TryGetProperty("estimated", out var est) && est.GetBoolean() && d.TryGetProperty("span_t0", out var s0) && d.TryGetProperty("span_t1", out var s1))
                    filled.Add(new AudioGap(d.GetProperty("channel").GetInt32(), s0.GetDouble(), s1.GetDouble()));
            }
        bool adapterUsed = false; string? note = null;
        if (r.TryGetProperty("channels", out var chs))
            foreach (var c in chs.EnumerateObject())
            {
                if (c.Value.TryGetProperty("adapter_used", out var u) && u.GetBoolean()) adapterUsed = true;
                if (c.Value.TryGetProperty("adapter", out var ad))
                {
                    if (ad.TryGetProperty("reason", out var why)) note = why.GetString();
                    else if (ad.TryGetProperty("accepted", out var acc) && !acc.GetBoolean()) note = "追加学習は確認用の音声で改善が見られなかったため、使いませんでした";
                }
            }
        return new AudioRepairOutcome(r.GetProperty("output").GetString()!, r.GetProperty("seconds").GetProperty("total").GetDouble(), r.TryGetProperty("device", out var dev) ? dev.GetString() ?? "" : "", adapterUsed, note, review, filled.Distinct().ToList());
    }

    public async Task<SpeechClarityOutcome> ClarifyAsync(string inputF32, int channels, string workDir, IProgress<AudioRepairProgress>? progress, CancellationToken ct)
    {
        await EnsureReadyAsync(progress, ct);
        Directory.CreateDirectory(workDir);
        var jobFile = Path.Combine(workDir, "clarity.json");
        var device = Configured ? options.Device?.Trim().ToLowerInvariant() : Runtime.Device;
        var job = new { input = inputF32, work_dir = workDir, channels, options = new { device } };
        await File.WriteAllTextAsync(jobFile, Json.Serialize(job), ct);
        // the worker's progress is already the whole clarity's (0..1) whatever its stage
        var r = await RunWorkerAsync("clarity", jobFile, progress, (_, f) => f, "音声のクリア化に失敗しました: ", ct);
        var report = ReadClarity(r);
        if (report.Runtime is { } runtime)
        {
            report = report with { Runtime = runtime with
            {
                Env = ClarityEnv,
                Emulated = IsWindowsArm64 && runtime.Arch is ("amd64" or "x86_64"),
                Fallback = runtime.Fallback ?? (Configured ? null : Runtime.SetupFallbackReason)
            } };
            _log($"speech clarity runtime: {Json.Serialize(report)}");
            if (runtime.Fallback == null && report.Rtf is > 0 and var rtf && double.IsFinite(rtf))
                RecordClarityRtf(report.Device, r.GetProperty("sidon_used").GetBoolean(), rtf / r.GetProperty("channels").EnumerateObject().Count());
        }
        return new SpeechClarityOutcome(r.GetProperty("output").GetString()!, report);
    }

    static bool IsWindowsArm64 => OperatingSystem.IsWindows() && RuntimeInformation.OSArchitecture == Architecture.Arm64;

    public SpeechClarityEstimate? EstimateClarity(double channelSeconds)
    {
        if (!HasWorker || channelSeconds <= 0 || (!Configured && Runtime.Error != null)) return null;
        bool setupPending = SetupNeeded != null;
        if (setupPending && (Configured || !options.AutoSetup)) return null;
        var device = Configured ? options.Device?.Trim().ToLowerInvariant() : Runtime.Device;
        if (device is not ("cpu" or "cuda")) return new("auto", null, setupPending, false);
        Dictionary<string, List<double>> history;
        lock (_rtfLock) history = ReadClarityRtf();
        // Bandwidth is determined on the denoised signal, so use the slower applicable estimate up front.
        var wide = Median(ClarityRtfKey(device, false));
        var narrow = Median(ClarityRtfKey(device, true));
        double denoiseDefault = device == "cuda" ? 0.07 : 1.5;
        double sidonDefault = device == "cuda" ? 0.30 : 1.9;
        return new(device, channelSeconds * Math.Max(wide ?? denoiseDefault, narrow ?? sidonDefault), setupPending,
            wide.HasValue && narrow.HasValue)
        {
            Arch = IsWindowsArm64 && !Configured ? Runtime.WheelPlatform == "win_arm64" ? "arm64" : "amd64" : null,
            Emulated = IsWindowsArm64 && !Configured && Runtime.WheelPlatform == "win_amd64",
        };

        double? Median(string key)
        {
            if (!history.TryGetValue(key, out var runs) || runs is not { Count: > 0 }) return null;
            var sorted = runs.Where(x => double.IsFinite(x) && x > 0).Order().ToArray();
            return sorted.Length == 0 ? null : (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2;
        }
    }

    Dictionary<string, List<double>> ReadClarityRtf()
    {
        try { return JsonSerializer.Deserialize<Dictionary<string, List<double>>>(File.ReadAllText(RtfPath), Json.Options) ?? []; }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _log($"speech clarity: cannot read RTF history: {ex.Message}");
            return [];
        }
    }

    void RecordClarityRtf(string device, bool sidon, double rtf)
    {
        lock (_rtfLock)
        {
            var history = ReadClarityRtf();
            var key = ClarityRtfKey(device, sidon);
            history[key] = (history.GetValueOrDefault(key) ?? []).Append(rtf).TakeLast(5).ToList();
            try
            {
                Directory.CreateDirectory(root);
                var temp = RtfPath + ".tmp";
                File.WriteAllText(temp, Json.Serialize(history));
                File.Move(temp, RtfPath, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log($"speech clarity: cannot save RTF history: {ex.Message}");
            }
        }
    }

    /// <summary>The report of the worker's result: the noise floor and the band of the channel whose noise was lowered least (the one to judge by).</summary>
    internal static SpeechClarityReport ReadClarity(JsonElement r)
    {
        double before = 0, after = 0, worst = double.MaxValue;
        double? band = null;
        foreach (var c in r.GetProperty("channels").EnumerateObject())
        {
            var floor = c.Value.GetProperty("noise_floor_db");
            double b = floor.GetProperty("before").GetDouble(), a = floor.GetProperty("after").GetDouble();
            if (b - a < worst) (worst, before, after) = (b - a, b, a);
            if (c.Value.TryGetProperty("generative", out var g) && g.TryGetProperty("applied", out var applied) && applied.GetBoolean())
                band = Math.Min(band ?? double.MaxValue, c.Value.GetProperty("bandwidth_hz").GetDouble());
        }
        return new SpeechClarityReport(SpeechClarity.Version, r.TryGetProperty("device", out var dev) ? dev.GetString() ?? "" : "",
            r.GetProperty("seconds").GetProperty("total").GetDouble(), before, after, band)
        {
            Runtime = r.TryGetProperty("runtime", out var runtime) ? runtime.Deserialize<SpeechClarityRuntime>(Json.Options) : null,
            Timing = r.TryGetProperty("timing", out var timing) ? timing.Deserialize<Dictionary<string, double>>(Json.Options) : null,
            VramPeakMb = r.TryGetProperty("vram_peak_mb", out var vram) ? vram.Deserialize<SpeechClarityVram>(Json.Options) : null,
            Rtf = r.TryGetProperty("rtf", out var rtf) ? rtf.GetDouble() : null,
        };
    }

    async Task<JsonElement> RunWorkerAsync(string command, string jobFile, IProgress<AudioRepairProgress>? progress, Func<string?, double, double> overall, string failure, CancellationToken ct)
    {
        JsonElement? result = null;
        var stderr = new StringBuilder();
        var psi = new ProcessStartInfo(PythonProcessPath) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        foreach (var a in new[] { "-m", "vcrepair", command, LongPath(jobFile) }) psi.ArgumentList.Add(a);
        Env(psi, Configured ? null : Runtime.CudaDevice);
        psi.WorkingDirectory = LongPath(scriptsDir!);
        _log($"audio-repair: {PythonPath} -m vcrepair {command} {jobFile}");
        using var p = VideoCreator.Media.ChildProcesses.Start(psi) ?? throw new PipelineException("E-AUDIO-REPAIR", "音声修復の部品を起動できませんでした");
        using var reg = ct.Register(() => { try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { } });
        var err = Task.Run(async () => { while (await p.StandardError.ReadLineAsync(CancellationToken.None) is string l) lock (stderr) stderr.AppendLine(l); });
        while (await p.StandardOutput.ReadLineAsync(CancellationToken.None) is string line)
        {
            if (!line.StartsWith("VC ", StringComparison.Ordinal)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line[3..]);
                var root = doc.RootElement;
                switch (root.GetProperty("kind").GetString())
                {
                    case "progress":
                        progress?.Report(new AudioRepairProgress(overall(root.GetProperty("stage").GetString(), root.GetProperty("progress").GetDouble()), root.GetProperty("message").GetString() ?? ""));
                        break;
                    case "result": result = root.Clone(); break;
                }
            }
            catch (JsonException) { }
        }
        await p.WaitForExitAsync(CancellationToken.None);
        await err;
        ct.ThrowIfCancellationRequested();
        if (p.ExitCode != 0 || result is not { } r)
            throw new PipelineException("E-AUDIO-REPAIR", failure + Tail(stderr.ToString().Trim()));
        return r;
    }

    static double Overall(string? stage, double f) => stage switch
    {
        "decode" => 0.03 * f,
        "keepset" => 0.03 + 0.09 * f,
        "interpolate" => 0.12 + 0.13 * f,
        "adapt" => 0.25 + 0.2 * f,
        "restore" => 0.45 + 0.55 * f,
        _ => f,
    };

    void Env(ProcessStartInfo psi, string? cudaDevice)
    {
        psi.Environment["PYTHONPATH"] = LongPath(scriptsDir!);
        psi.Environment["PYTHONIOENCODING"] = "utf-8";
        psi.Environment["PYTHONUNBUFFERED"] = "1";
        psi.Environment["HF_HOME"] = LongPath(Path.Combine(root, "hf"));
        psi.Environment["HF_HUB_DISABLE_SYMLINKS_WARNING"] = "1";
        psi.Environment["HF_HUB_DISABLE_TELEMETRY"] = "1";
        psi.Environment["TOKENIZERS_PARALLELISM"] = "false";
        if (cudaDevice != null) psi.Environment["CUDA_VISIBLE_DEVICES"] = cudaDevice;
    }


}




