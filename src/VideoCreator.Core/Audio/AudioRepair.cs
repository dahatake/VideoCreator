using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VideoCreator.Media;
using VideoCreator.Models;
using VideoCreator.Pipeline;

namespace VideoCreator.Audio;

public sealed record AudioRepairProgress(double Fraction, string Message);

/// <summary>A gap in the sound that the repair could not fill for certain (or filled from the other microphone): worth a listen.</summary>
public sealed record AudioRepairReview(int Channel, double T0, double DurationMs, string Handling);

public sealed record AudioRepairOutcome(string Output, double Seconds, string Device, bool AdapterUsed, string? AdapterNote, IReadOnlyList<AudioRepairReview> Review);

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
}

public interface IAudioRepairer
{
    /// <summary>Null = ready. Otherwise what is set up first (shown to the user before anything is fetched).</summary>
    string? SetupNeeded { get; }
    Task EnsureReadyAsync(IProgress<AudioRepairProgress>? progress, CancellationToken ct);
    Task<AudioRepairOutcome> RepairAsync(string source, MediaInfo media, AudioHealthReport report, string workDir, IProgress<AudioRepairProgress>? progress, CancellationToken ct);
}

public static class AudioRepair
{
    /// <summary>Bumped when the repair changes what it produces: working copies of older versions are made again.</summary>
    public const int Version = 1;

    public static string WorkDir(string baseCacheDir) => Path.Combine(baseCacheDir, $"audio-repair-v{Version}");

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

    /// <summary>The pre-check warnings, one fixed sentence each (the UI translates them). Empty = nothing to say.</summary>
    public static List<string> Warnings(AudioHealthReport r, string? setupNeeded)
    {
        var list = new List<string>();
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
    const string SetupMessage = "初回のみ、音声修復の部品（約 3 GB。PyTorch と音声修復モデル）をこの PC に取得します。音声は PC の外へ送りません";
    readonly Action<string> _log = log ?? (_ => { });
    static readonly SemaphoreSlim Gate = new(1);

    public string EnvDir => Path.Combine(root, "env");
    string ReadyFile => Path.Combine(root, $"ready-v{AudioRepair.Version}.json");
    public string PythonPath => !string.IsNullOrWhiteSpace(options.PythonExe) ? options.PythonExe
        : Path.Combine(EnvDir, OperatingSystem.IsWindows() ? "Scripts" : "bin", OperatingSystem.IsWindows() ? "python.exe" : "python");
    bool Configured => !string.IsNullOrWhiteSpace(options.PythonExe);
    public bool HasWorker => scriptsDir != null && Directory.Exists(Path.Combine(scriptsDir, "vcrepair"));

    public string? SetupNeeded => !HasWorker ? "音声修復の部品（audio-repair フォルダー）が見つからないため、修復できません"
        : Configured ? (File.Exists(PythonPath) ? null : $"設定した Python（{PythonPath}）が見つかりません")
        : File.Exists(ReadyFile) && File.Exists(PythonPath) ? null : SetupMessage;

    public async Task EnsureReadyAsync(IProgress<AudioRepairProgress>? progress, CancellationToken ct)
    {
        if (!HasWorker) throw new PipelineException("E-AUDIO-REPAIR", "音声修復の部品（audio-repair フォルダー）が見つかりません");
        if (SetupNeeded == null) return;
        if (Configured) throw new PipelineException("E-AUDIO-REPAIR", SetupNeeded);
        if (!options.AutoSetup) throw new PipelineException("E-AUDIO-REPAIR", "音声修復の部品が未取得です。設定で自動取得をオンにするか、scripts/get-audio-repair.ps1 を実行してください");
        await Gate.WaitAsync(ct);
        try
        {
            if (SetupNeeded == null) return;
            await SetUpAsync(progress, ct);
        }
        finally { Gate.Release(); }
    }

    async Task SetUpAsync(IProgress<AudioRepairProgress>? progress, CancellationToken ct)
    {
        void P(double f, string m) { progress?.Report(new AudioRepairProgress(f, m)); _log("audio-repair setup: " + m); }
        Directory.CreateDirectory(root);
        P(0.01, "音声修復の準備: パッケージ管理ツール（uv）を取得しています");
        var uv = await FetchUvAsync(ct);
        var tools = new Dictionary<string, string>
        {
            ["UV_PYTHON_INSTALL_DIR"] = Path.Combine(root, "python"), ["UV_CACHE_DIR"] = Path.Combine(root, "uv-cache"),
            ["UV_NO_PROGRESS"] = "1", ["UV_PYTHON_PREFERENCE"] = "only-managed",
            // the system's TLS stack (and its certificates, as proxies of companies need) rather than uv's own: some gateways close its TLS 1.3 handshake
            ["UV_NATIVE_TLS"] = "1",
        };
        P(0.06, "音声修復の準備: Python を用意しています");
        await RunToolAsync(uv, ["venv", EnvDir, "--python", "3.12", "--allow-existing"], tools, ct);
        await RunToolAsync(PythonPath, ["-m", "ensurepip", "--upgrade"], new Dictionary<string, string>(), ct);   // the pip that ships with Python: needs no download
        var pip = new Dictionary<string, string> { ["PIP_DISABLE_PIP_VERSION_CHECK"] = "1", ["PIP_NO_INPUT"] = "1" };
        var (tag, label) = await TorchBuildAsync(ct);
        var wheels = new List<string>();
        if (tag != null)
        {
            // PyTorch's own index, fetched with the system's TLS stack and checked against the SHA-256 the index publishes
            P(0.15, $"音声修復の準備: PyTorch（{label}、約 2.5 GB）を取得しています。数分かかります");
            var dir = Path.Combine(root, "wheels");
            Directory.CreateDirectory(dir);
            wheels.Add(await FetchTorchWheelAsync("torch", tag, dir, f => P(0.15 + 0.5 * f, $"音声修復の準備: PyTorch（{label}、約 2.5 GB）を取得しています（{f:P0}）"), ct));
            wheels.Add(await FetchTorchWheelAsync("torchaudio", tag, dir, f => P(0.65 + 0.03 * f, "音声修復の準備: torchaudio を取得しています"), ct));
        }
        P(0.7, "音声修復の準備: PyTorch と音声処理のパッケージを入れています");
        await RunToolAsync(PythonPath, ["-m", "pip", "install", .. (wheels.Count > 0 ? wheels : ["torch", "torchaudio"]), "-r", Path.Combine(scriptsDir!, "requirements.txt")], pip, ct);
        try { Directory.Delete(Path.Combine(root, "wheels"), true); } catch (IOException) { }        P(0.8, "音声修復の準備: 音声修復モデル（Sidon）を取得しています");
        var check = await RunToolAsync(PythonPath, ["-m", "vcrepair", "prepare"], new Dictionary<string, string>(), ct, scriptsDir);
        if (!check.Contains("\"models\": \"ready\"", StringComparison.Ordinal)) throw new PipelineException("E-AUDIO-REPAIR", "音声修復モデルの確認に失敗しました: " + Tail(check));
        await File.WriteAllTextAsync(ReadyFile, Json.Serialize(new { version = AudioRepair.Version, at = DateTimeOffset.UtcNow, torch = label }), ct);
        P(1, "音声修復の準備が終わりました");
    }

    /// <summary>NVIDIA GPU on Windows: CUDA build; Windows without one: CPU build; macOS: the default build from PyPI (CPU is used there).</summary>
    async Task<(string? Tag, string Label)> TorchBuildAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return (null, "macOS");
        try
        {
            var r = await RunToolAsync("nvidia-smi", ["-L"], new Dictionary<string, string>(), ct);
            if (r.Contains("GPU", StringComparison.OrdinalIgnoreCase)) return ("cu124", "NVIDIA GPU 用");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or PipelineException) { }
        return ("cpu", "CPU 用");
    }

    const string TorchVersion = "2.6.0";

    async Task<string> FetchTorchWheelAsync(string package, string tag, string dir, Action<double> progress, CancellationToken ct)
    {
        if (System.Runtime.InteropServices.RuntimeInformation.OSArchitecture != System.Runtime.InteropServices.Architecture.X64)
            throw new PipelineException("E-AUDIO-REPAIR", "音声修復の部品は、いまのところ Windows（x64）だけで動作を確認しています");
        using var http = new HttpClient { Timeout = TimeSpan.FromHours(2) };
        var page = await http.GetStringAsync($"https://download.pytorch.org/whl/{tag}/{package}/", ct);
        var m = System.Text.RegularExpressions.Regex.Match(page, $@"href=""([^""#]*{package}-{TorchVersion.Replace(".", "\\.")}%2B{tag}-cp312-cp312-win_amd64\.whl)#sha256=([0-9a-f]{{64}})""");
        if (!m.Success) throw new PipelineException("E-AUDIO-REPAIR", $"PyTorch の配布元に {package} {TorchVersion}（{tag}）が見つかりませんでした");
        var url = new Uri(new Uri($"https://download.pytorch.org/whl/{tag}/{package}/"), System.Net.WebUtility.HtmlDecode(m.Groups[1].Value));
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

    async Task<string> RunToolAsync(string exe, IEnumerable<string> args, IDictionary<string, string> env, CancellationToken ct, string? pythonPath = null)
    {
        var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        foreach (var a in args) psi.ArgumentList.Add(a);
        foreach (var (k, v) in env) psi.Environment[k] = v;
        if (pythonPath != null) { Env(psi); psi.WorkingDirectory = pythonPath; }
        _log($"audio-repair setup: {Path.GetFileName(exe)} {string.Join(' ', psi.ArgumentList)}");
        using var p = Process.Start(psi) ?? throw new PipelineException("E-AUDIO-REPAIR", $"{Path.GetFileName(exe)} を起動できませんでした");
        using var reg = ct.Register(() => { try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { } });
        var err = p.StandardError.ReadToEndAsync(CancellationToken.None);
        var outText = await p.StandardOutput.ReadToEndAsync(CancellationToken.None);
        await p.WaitForExitAsync(CancellationToken.None);
        var errText = await err;
        ct.ThrowIfCancellationRequested();
        if (p.ExitCode != 0) throw new PipelineException("E-AUDIO-REPAIR", $"{Path.GetFileName(exe)} が失敗しました（{p.ExitCode}）: {Tail((errText + outText).Trim())}");
        return outText;
    }
    static string Tail(string s) => s.Length <= 600 ? s : "…" + s[^600..];

    public async Task<AudioRepairOutcome> RepairAsync(string source, MediaInfo media, AudioHealthReport report, string workDir, IProgress<AudioRepairProgress>? progress, CancellationToken ct)
    {
        await EnsureReadyAsync(progress, ct);
        Directory.CreateDirectory(workDir);
        int channels = AudioHealth.ChannelsOf(media);
        var jobFile = Path.Combine(workDir, "job.json");
        var job = new { ffmpeg = ff.FfmpegPath, source, work_dir = workDir, channels, report, options = new { adapt = options.Adapt, device = string.IsNullOrWhiteSpace(options.Device) ? null : options.Device } };
        await File.WriteAllTextAsync(jobFile, Json.Serialize(job), ct);
        JsonElement? result = null;
        var stderr = new StringBuilder();
        var psi = new ProcessStartInfo(PythonPath) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        foreach (var a in new[] { "-m", "vcrepair", "run", jobFile }) psi.ArgumentList.Add(a);
        Env(psi);
        psi.WorkingDirectory = scriptsDir!;
        _log($"audio-repair: {PythonPath} -m vcrepair run {jobFile}");
        using var p = Process.Start(psi) ?? throw new PipelineException("E-AUDIO-REPAIR", "音声修復の部品を起動できませんでした");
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
                        progress?.Report(new AudioRepairProgress(Overall(root.GetProperty("stage").GetString(), root.GetProperty("progress").GetDouble()), root.GetProperty("message").GetString() ?? ""));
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
            throw new PipelineException("E-AUDIO-REPAIR", "音声の修復に失敗しました: " + Tail(stderr.ToString().Trim()));
        var review = new List<AudioRepairReview>();
        if (r.TryGetProperty("dropouts", out var drops))
            foreach (var d in drops.EnumerateArray())
                if (d.TryGetProperty("review", out var rv) && rv.GetBoolean())
                    review.Add(new AudioRepairReview(d.GetProperty("channel").GetInt32(), d.GetProperty("t0").GetDouble(), d.GetProperty("duration_ms").GetDouble(), d.GetProperty("handling").GetString() ?? ""));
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
        return new AudioRepairOutcome(r.GetProperty("output").GetString()!, r.GetProperty("seconds").GetProperty("total").GetDouble(), r.TryGetProperty("device", out var dev) ? dev.GetString() ?? "" : "", adapterUsed, note, review);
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

    void Env(ProcessStartInfo psi)
    {
        psi.Environment["PYTHONPATH"] = scriptsDir!;
        psi.Environment["PYTHONIOENCODING"] = "utf-8";
        psi.Environment["PYTHONUNBUFFERED"] = "1";
        psi.Environment["HF_HOME"] = Path.Combine(root, "hf");
        psi.Environment["HF_HUB_DISABLE_SYMLINKS_WARNING"] = "1";
        psi.Environment["HF_HUB_DISABLE_TELEMETRY"] = "1";
        psi.Environment["TOKENIZERS_PARALLELISM"] = "false";
    }


}




