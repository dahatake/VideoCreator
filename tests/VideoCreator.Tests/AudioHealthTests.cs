using System.Runtime.InteropServices;
using System.Text.Json;
using VideoCreator.Asr;
using VideoCreator.Audio;
using VideoCreator.Media;
using VideoCreator.Models;
using VideoCreator.Pipeline;
using VideoCreator.Storage;

namespace VideoCreator.Tests;

/// <summary>
/// The sound check and automatic repair: the detector finds periodic codec damage (the Shure MoveMic / MOTIV Video case: some sample positions of every
/// 32 are wrong from a dropout on), clipping and gaps; a recording with damaged sound is used through a working copy with the repaired sound.
/// The detector is verified on synthetic speech-like sound with the damage put in the way the real recording showed it (and on the real file by hand).
/// </summary>
public sealed class AudioHealthTests : IDisposable
{
    const int Sr = AudioHealth.SampleRate;
    readonly string _root = Path.Combine(Path.GetTempPath(), "vc-audio-" + Guid.NewGuid().ToString("N")[..8]);
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }

    [Theory]
    [InlineData(true, Architecture.Arm64, 13050, 12, 1, "env-arm64-cu134", "cu134", "win_arm64", "cuda")]
    [InlineData(true, Architecture.Arm64, 13050, 8, 9, "env-arm64-cu134", "cu134", "win_arm64", "cuda")]
    [InlineData(true, Architecture.Arm64, 13050, 10, 0, "env-x64-cu128", "cu128", "win_amd64", "cuda")]
    [InlineData(true, Architecture.Arm64, 12080, 12, 0, "env-x64-cu128", "cu128", "win_amd64", "cuda")]
    [InlineData(true, Architecture.X64, 12080, 12, 0, "env-x64-cu128", "cu128", "win_amd64", "cuda")]
    [InlineData(true, Architecture.X64, 12040, 8, 6, "env-x64-cu124", "cu124", "win_amd64", "cuda")]
    [InlineData(true, Architecture.X64, 11080, 7, 5, "env-x64-cu118", "cu118", "win_amd64", "cuda")]
    [InlineData(true, Architecture.Arm64, 0, 0, 0, "env-arm64-cpu", "cpu", "win_arm64", "cpu")]
    [InlineData(true, Architecture.X64, 11000, 8, 6, "env-x64-cpu", "cpu", "win_amd64", "cpu")]
    [InlineData(false, Architecture.Arm64, 0, 0, 0, "env", null, null, "cpu")]
    public void Setup_selects_a_compatible_device_python_and_torch(
        bool windows, Architecture architecture, int driver, int major, int minor, string env, string? tag, string? platform, string device)
    {
        var cuda = new CudaInfo(driver, major == 0 ? [] : [new CudaDevice(major, minor, "GPU-test")], "CUDA unavailable");
        var runtime = PythonAudioRepairer.SelectSetupRuntime(windows, architecture, null, cuda);
        Assert.Equal(env, runtime.EnvName);
        Assert.Equal(tag, runtime.TorchTag);
        Assert.Equal(platform, runtime.WheelPlatform);
        Assert.Equal(device, runtime.Device);
        Assert.Null(runtime.Error);
    }

    [Fact]
    public void Setup_honors_explicit_cpu_and_reports_unavailable_or_invalid_cuda()
    {
        var gpu = new CudaInfo(13050, [new CudaDevice(12, 1, "GPU-test")], "");
        var cpu = PythonAudioRepairer.SelectSetupRuntime(true, Architecture.Arm64, "CPU", gpu);
        Assert.Equal("cpu", cpu.Device);
        Assert.Equal("env-arm64-cpu", cpu.EnvName);
        Assert.Null(cpu.AudioVersion);
        Assert.Equal("env-x64-cpu", cpu.Fallback?.EnvName);
        Assert.Equal("env-x64-cpu", PythonAudioRepairer.SelectSetupRuntime(true, Architecture.Arm64, "cpu", gpu, "off").EnvName);
        Assert.Equal("env-arm64-cu134", PythonAudioRepairer.SelectSetupRuntime(true, Architecture.Arm64, "cuda", gpu, "off").EnvName);
        var missing = PythonAudioRepairer.SelectSetupRuntime(true, Architecture.Arm64, "cuda", new CudaInfo(0, [], "driver missing"));
        Assert.Contains("driver missing", missing.Error);
        var invalid = PythonAudioRepairer.SelectSetupRuntime(true, Architecture.X64, "gpu", gpu);
        Assert.Contains("cpu または cuda", invalid.Error);
    }

    [Fact]
    public void Setup_selects_a_compatible_device_from_multiple_visible_gpus()
    {
        var cuda = new CudaInfo(12080, [new CudaDevice(3, 5, "GPU-old"), new CudaDevice(12, 0, "GPU-new")], "");
        var runtime = PythonAudioRepairer.SelectSetupRuntime(true, Architecture.X64, null, cuda);
        Assert.Equal("cuda", runtime.Device);
        Assert.Equal("GPU-new", runtime.CudaDevice);
        Assert.Equal("cu128", runtime.TorchTag);
        var arm = new CudaInfo(13050, [new CudaDevice(8, 6, "GPU-emulated"), new CudaDevice(12, 1, "GPU-native")], "");
        var native = PythonAudioRepairer.SelectSetupRuntime(true, Architecture.Arm64, null, arm);
        Assert.Equal("env-arm64-cu134", native.EnvName);
        Assert.Equal("GPU-native", native.CudaDevice);
    }

    [Fact]
    public void Setup_keeps_the_old_environment_and_uses_a_version_specific_ready_marker()
    {
        if (!OperatingSystem.IsWindows()) return;
        var scripts = Path.Combine(_root, "scripts");
        Directory.CreateDirectory(Path.Combine(scripts, "vcrepair"));
        var oldPython = Path.Combine(_root, "env", "Scripts", "python.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(oldPython)!);
        File.WriteAllText(oldPython, "");
        File.WriteAllText(Path.Combine(_root, $"ready-v{AudioRepair.Version}.json"), "{}");
        var repairer = new PythonAudioRepairer(Fixtures.Ff ?? throw new InvalidOperationException("run scripts/get-tools.ps1"), new(), _root, scripts);
        Assert.NotEqual(oldPython, repairer.PythonPath);
        Assert.NotNull(repairer.SetupNeeded);
        Directory.CreateDirectory(Path.GetDirectoryName(repairer.PythonPath)!);
        File.WriteAllText(repairer.PythonPath, "");
        Assert.NotNull(repairer.SetupNeeded);
        File.WriteAllText(repairer.ReadyFile, "{}");
        Assert.Null(repairer.SetupNeeded);
        Assert.True(File.Exists(oldPython));
    }

    [Fact]
    public async Task Bundled_arm64_soxr_wheel_is_shipped_and_checked_before_install()
    {
        var shipped = Path.Combine(Fixtures.RepoRoot, "audio-repair");
        Assert.EndsWith(PythonAudioRepairer.SoxrArm64Wheel,
            await PythonAudioRepairer.BundledWheelAsync(shipped, PythonAudioRepairer.SoxrArm64Wheel, PythonAudioRepairer.SoxrArm64Sha256, Ct));
        var scripts = Path.Combine(_root, "scripts");
        await Assert.ThrowsAsync<PipelineException>(() =>
            PythonAudioRepairer.BundledWheelAsync(scripts, PythonAudioRepairer.SoxrArm64Wheel, PythonAudioRepairer.SoxrArm64Sha256, Ct));
        Directory.CreateDirectory(Path.Combine(scripts, "wheels"));
        await File.WriteAllTextAsync(Path.Combine(scripts, "wheels", PythonAudioRepairer.SoxrArm64Wheel), "tampered", Ct);
        await Assert.ThrowsAsync<PipelineException>(() =>
            PythonAudioRepairer.BundledWheelAsync(scripts, PythonAudioRepairer.SoxrArm64Wheel, PythonAudioRepairer.SoxrArm64Sha256, Ct));
    }

    [Fact]
    public void Gpu_setup_requires_the_selected_cuda_build_and_a_ready_gpu_model()
    {
        var gpu = new CudaInfo(13050, [new CudaDevice(12, 1, "GPU-test")], "");
        var runtime = PythonAudioRepairer.SelectSetupRuntime(true, Architecture.Arm64, null, gpu);
        const string ready = """VC {"torch":"2.14.0+cu134","torchaudio":"2.11.0+cu134","cuda":true,"device":"cuda","models":"ready","timing":"ready","dsp":"ready"}""";
        PythonAudioRepairer.ValidatePreparedWorker(ready, runtime);
        Assert.Throws<PipelineException>(() => PythonAudioRepairer.ValidatePreparedWorker(ready.Replace("\"cuda\":true", "\"cuda\":false"), runtime));
        Assert.Throws<PipelineException>(() => PythonAudioRepairer.ValidatePreparedWorker(ready.Replace("\"device\":\"cuda\"", "\"device\":\"cpu\""), runtime));
        Assert.Throws<PipelineException>(() => PythonAudioRepairer.ValidatePreparedWorker(ready.Replace("2.14.0+cu134", "2.6.0+cpu"), runtime));
        Assert.Throws<PipelineException>(() => PythonAudioRepairer.ValidatePreparedWorker(ready.Replace("2.11.0+cu134", "2.11.0+cpu"), runtime));
        Assert.Throws<PipelineException>(() => PythonAudioRepairer.ValidatePreparedWorker(ready.Replace("\"timing\":\"ready\"", "\"timing\":\"failed\""), runtime));
        Assert.Throws<PipelineException>(() => PythonAudioRepairer.ValidatePreparedWorker("not JSON", runtime));
    }

    [Fact]
    public void Native_cpu_requires_a_working_dsp_but_not_torchaudio()
    {
        var runtime = PythonAudioRepairer.SelectSetupRuntime(true, Architecture.Arm64, "cpu", null);
        const string ready = """VC {"torch":"2.15.0+cpu","cuda":false,"device":"cpu","models":"ready","timing":"ready","dsp":"ready"}""";
        PythonAudioRepairer.ValidatePreparedWorker(ready, runtime);
        Assert.Throws<PipelineException>(() => PythonAudioRepairer.ValidatePreparedWorker(ready.Replace("\"dsp\":\"ready\"", "\"dsp\":\"failed\""), runtime));
    }

    [Fact]
    public async Task Native_cpu_setup_failure_retries_once_and_reuses_the_saved_compatible_runtime()
    {
        Directory.CreateDirectory(_root);
        var native = PythonAudioRepairer.SelectSetupRuntime(true, Architecture.Arm64, "cpu", null);
        var attempts = new List<string>();
        var warnings = new List<string>();
        var selected = await PythonAudioRepairer.PrepareWithFallbackAsync(native, _root, runtime =>
        {
            attempts.Add(runtime.EnvName);
            return runtime == native ? Task.FromException(new HttpRequestException("wheel unavailable")) : Task.CompletedTask;
        }, warnings.Add, Ct);
        Assert.Equal(["env-arm64-cpu", "env-x64-cpu"], attempts);
        Assert.Contains("wheel unavailable", Assert.Single(warnings));
        Assert.Equal(selected, PythonAudioRepairer.UseSavedFallback(native, _root, warnings.Add));
        Assert.Equal(native with { TorchVersion = "new" }, PythonAudioRepairer.UseSavedFallback(native with { TorchVersion = "new" }, _root, null));
    }

    [Fact]
    public void Clarity_is_reported_by_the_channel_cleaned_least_and_a_missing_clarity_model_does_not_stop_the_repair()
    {
        Assert.Null(PythonAudioRepairer.ClarityProblem("log\nVC {\"models\":\"ready\",\"clarity\":\"ready\"}\n"));
        Assert.Equal("No module named 'clearvoice'", PythonAudioRepairer.ClarityProblem("VC {\"clarity\":\"No module named 'clearvoice'\"}"));
        Assert.Equal("not checked", PythonAudioRepairer.ClarityProblem("VC {\"models\":\"ready\"}"));
        Assert.Equal("no result", PythonAudioRepairer.ClarityProblem("only a log"));

        using var doc = JsonDocument.Parse("""
            {"kind":"result","output":"x","device":"cuda","seconds":{"total":12.5},"channels":{
              "0":{"bandwidth_hz":3900,"generative":{"applied":true},"noise_floor_db":{"before":-50,"after":-80}},
              "1":{"bandwidth_hz":20000,"generative":{"applied":false,"reason":"wide band"},"noise_floor_db":{"before":-60,"after":-72}}}}
            """);
        var r = PythonAudioRepairer.ReadClarity(doc.RootElement);
        Assert.Equal(new SpeechClarityReport(SpeechClarity.Version, "cuda", 12.5, -60, -72, 3900), r);
        Assert.Equal(12, r.NoiseReductionDb);
        using var plain = JsonDocument.Parse("""{"output":"x","seconds":{"total":1},"channels":{"0":{"bandwidth_hz":20000,"generative":{"applied":false},"noise_floor_db":{"before":-40,"after":-70}}}}""");
        var old = PythonAudioRepairer.ReadClarity(plain.RootElement);
        Assert.Null(old.BandExtended);
        Assert.Null(old.Runtime);
        Assert.Null(old.Timing);

        // the folders made before the clarity keep their names
        Assert.Equal("audio-repair-v2-balance-v1", AudioRepair.Folder(2, 1));
        Assert.Equal("audio-clarity-v1", AudioRepair.Folder(null, null, 1));
        Assert.Equal("audio-repair-v2-balance-v1-clarity-v1", AudioRepair.Folder(2, 1, 1));
    }

    [Fact]
    public void Clarity_reports_the_gpu_attempt_when_it_restarts_on_cpu()
    {
        using var doc = JsonDocument.Parse("""
            {"device":"cpu","seconds":{"total":12.5},"channels":{"0":{"noise_floor_db":{"before":-50,"after":-80}}},
             "runtime":{"torch":"2.6.0+cu124","arch":"amd64","gpu":"RTX 4060","batch":1,"precision":"fp32",
                        "fallback":"CUDA out of memory","retries":["8 -> 4"]},
             "vram_peak_mb":{"allocated":900,"reserved":975},"timing":{"model":10.2},"rtf":0.5}
            """);
        var report = PythonAudioRepairer.ReadClarity(doc.RootElement);
        Assert.Equal("cpu", report.Device);
        Assert.Equal("RTX 4060", report.Runtime!.Gpu);
        Assert.Equal("CUDA out of memory", report.Runtime.Fallback);
        Assert.Equal(["8 -> 4"], report.Runtime.Retries);
        Assert.Equal(975, report.VramPeakMb!.Reserved);
        Assert.Equal(10.2, report.Timing!["model"]);
        Assert.Equal(0.5, report.Rtf);
    }

    [Fact]
    public void Clarity_estimates_from_the_slower_median_for_the_selected_device()
    {
        Directory.CreateDirectory(Path.Combine(_root, "vcrepair"));
        File.WriteAllText(Path.Combine(_root, "rtf.json"), """
            {"configured:cpu:denoise":[0.9,0.8,1.4,1,1.1],
             "configured:cpu:sidon":[20,2,2.1,1.8,1.9],
             "configured:cuda:sidon":[0.1]}
            """);
        var worker = new PythonAudioRepairer(Fixtures.Ff!, new AudioRepairOptions { PythonExe = Environment.ProcessPath, Device = "cpu" }, _root, _root);
        Assert.Equal(new SpeechClarityEstimate("cpu", 120, false, true), worker.EstimateClarity(60));
    }

    [Fact]
    public async Task Setup_failure_keeps_stderr_when_stdout_is_long()
    {
        if (!OperatingSystem.IsWindows()) return;
        var repairer = new PythonAudioRepairer(Fixtures.Ff ?? throw new InvalidOperationException("run scripts/get-tools.ps1"), new(), _root, null);
        var command = Environment.GetEnvironmentVariable("ComSpec") ?? throw new InvalidOperationException("ComSpec is not set");
        var error = await Assert.ThrowsAsync<PipelineException>(() => repairer.RunToolAsync(command,
            ["/d", "/c", "echo important-error 1>&2 & for /l %n in (1,1,150) do @echo stdout & exit /b 7"], new Dictionary<string, string>(), Ct));
        Assert.Contains("important-error", error.Message);
    }

    [Fact]
    public void Managed_python_paths_support_windows_long_and_network_paths()
    {
        if (!OperatingSystem.IsWindows()) return;
        var local = Path.Combine(_root, "env", "Scripts", "python.exe");
        var extended = @"\\?\" + Path.GetFullPath(local);
        Assert.Equal(extended, PythonAudioRepairer.LongPath(local));
        Assert.Equal(extended, PythonAudioRepairer.LongPath(extended));
        Assert.Equal(@"\\?\UNC\server\share\python.exe", PythonAudioRepairer.LongPath(@"\\server\share\python.exe"));
    }

    /// <summary>A resonance around 700 Hz excited by noise with a syllable-like loudness: smooth, like a voice, so the second difference is small everywhere.</summary>
    static float[] Voice(double seconds, int seed, double peak = 0.3, bool pauses = true)
    {
        var rng = new Random(seed);
        int n = (int)(seconds * Sr);
        var x = new double[n];
        double r = Math.Exp(-Math.PI * 150 / Sr), a1 = 2 * r * Math.Cos(2 * Math.PI * 700 / Sr), a2 = -r * r, y1 = 0, y2 = 0, max = 0;
        for (int i = 0; i < n; i++)
        {
            double y = (rng.NextDouble() * 2 - 1) * 0.1 + a1 * y1 + a2 * y2;
            y2 = y1; y1 = y;
            double env = pauses ? 0.003 + Math.Sqrt(Math.Max(0, Math.Sin(2 * Math.PI * 1.5 * i / Sr))) : 1;   // pauses are quiet, not digital silence
            x[i] = y * env;
            max = Math.Max(max, Math.Abs(x[i]));
        }
        return x.Select(v => (float)(v / max * peak)).ToArray();
    }

    static float[] Interleave(float[] left, float[] right)
    {
        var o = new float[left.Length * 2];
        for (int i = 0; i < left.Length; i++) { o[2 * i] = left[i]; o[2 * i + 1] = right[i]; }
        return o;
    }

    /// <summary>Wrong values at some of the 32 sample positions from <paramref name="from"/> seconds on.</summary>
    static void Corrupt(float[] x, double from, int seed, double to = double.MaxValue, int[]? phases = null)
    {
        var rng = new Random(seed);
        for (int n = (int)(from * Sr); n < Math.Min(x.Length, to * Sr); n++)
            if (Array.IndexOf(phases ?? Bad, n % AudioHealth.Period) >= 0) x[n] += (float)((rng.NextDouble() * 2 - 1) * 0.05);
    }

    static readonly int[] Bad = [14, 15, 16, 17, 26, 27, 28, 29];

    [Fact]
    public void Healthy_speech_like_sound_has_no_damage_and_no_gaps()
    {
        var r = AudioHealth.Analyze(Interleave(Voice(60, 1), Voice(60, 2)), 2);
        Assert.Empty(r.Segments);
        Assert.Empty(r.Dropouts);
        Assert.False(r.NeedsRepair);
        Assert.InRange(r.Duration, 59.99, 60.01);
        Assert.All(r.ActiveRmsDb, v => Assert.InRange(v, -30, -10));
    }

    [Fact]
    public void Periodic_damage_is_found_in_its_channel_with_its_start_and_the_wrong_positions()
    {
        var left = Voice(70, 3);
        var right = Voice(70, 4);
        Corrupt(left, 25, 9);
        var r = AudioHealth.Analyze(Interleave(left, right), 2);
        var s = Assert.Single(r.Segments);
        Assert.Equal((0, AudioDamageKind.Periodic, 32), (s.Channel, s.Kind, s.Period));
        Assert.InRange(s.T0, 24, 26.2);
        Assert.InRange(s.T1, 69.5, 70);
        Assert.True(s.Contrast > 3, $"contrast {s.Contrast}");
        foreach (int p in Bad) Assert.True(s.Profile[p] > 3, $"position {p}: {s.Profile[p]}");
        foreach (int p in new[] { 0, 1, 8, 9, 10, 22, 23, 31 }) Assert.True(s.Profile[p] < 1.5, $"position {p}: {s.Profile[p]}");
        Assert.True(r.NeedsRepair);
        Assert.Equal([0], r.DamagedChannels);
    }

    [Fact] // a second state (another set of wrong positions after a new dropout) is a segment of its own, with the change found within a second or two
    public void A_change_of_the_wrong_positions_makes_a_second_segment()
    {
        var left = Voice(100, 5);
        Array.Copy(Voice(40, 6), 0, left, 60 * Sr, 40 * Sr);
        Corrupt(left, 20, 1, to: 60, phases: [14, 15, 16, 17]);
        Corrupt(left, 60, 3, to: 100, phases: [22, 23, 24, 25, 26]);
        var r = AudioHealth.Analyze(Interleave(left, Voice(100, 7)), 2);
        Assert.Equal(2, r.Segments.Count);
        Assert.InRange(r.Segments[0].T0, 19, 21.2);
        Assert.InRange(r.Segments[0].T1, 58.5, 61.5);
        Assert.Equal(r.Segments[0].T1, r.Segments[1].T0);
        Assert.True(r.Segments[0].Profile[15] > 3 && r.Segments[0].Profile[24] < 1.5);
        Assert.True(r.Segments[1].Profile[24] > 3 && r.Segments[1].Profile[15] < 1.5);
    }
    [Fact] // a short burst of the same damage (a few seconds) is a glitch, not a damaged recording
    public void A_few_seconds_of_distortion_is_not_reported()
    {
        var left = Voice(60, 8);
        for (int n = 30 * Sr; n < 34 * Sr; n++) if (Array.IndexOf(Bad, n % 32) >= 0) left[n] += 0.05f;
        Assert.Empty(AudioHealth.Analyze(Interleave(left, Voice(60, 9)), 2).Segments);
    }

    [Fact] // the feed of decoded audio arrives in pieces of any size
    public void The_report_does_not_depend_on_how_the_audio_is_cut_into_pieces()
    {
        var left = Voice(45, 10);
        Corrupt(left, 12, 4);
        left.AsSpan(20 * Sr, 1024).Clear();
        var all = Interleave(left, Voice(45, 11));
        var whole = Json.Serialize(AudioHealth.Analyze(all, 2));
        var a = new AudioHealthAnalyzer(2, Sr);
        for (int at = 0, size = 4999; at < all.Length;) { int n = Math.Min(size * 2, all.Length - at); a.Feed(all.AsSpan(at, n)); at += n; size = size * 3 % 20011 + 7; }
        Assert.Equal(whole, Json.Serialize(a.Finish()));
    }

    [Fact]
    public void Gaps_of_digital_silence_are_told_apart_by_speech_around_them_and_by_the_other_channel()
    {
        var left = Voice(40, 12, pauses: false);
        var right = Voice(40, 13, pauses: false);
        left.AsSpan(5 * Sr, 1024).Clear();                                    // in speech, the other channel plays on
        left.AsSpan(8 * Sr, 2400).Clear(); right.AsSpan(8 * Sr, 2400).Clear(); // both
        for (int i = 15 * Sr; i < 26 * Sr; i++) { left[i] *= 1e-5f; right[i] *= 1e-5f; }   // a quiet stretch (−100 dB, not digital silence) ...
        for (int i = 18 * Sr; i < 20 * Sr; i++) { left[i] = 0; right[i] = 0; }              // ... with a gap in it: nobody hears it
        var r = AudioHealth.Analyze(Interleave(left, right), 2);
        var inSpeech = Assert.Single(r.Dropouts, d => d.Channel == 0 && Math.Abs(d.T0 - 5) < 0.01);
        Assert.True(inSpeech.SpeechContext && inSpeech.OtherChannelAlive);
        Assert.InRange(inSpeech.DurationMs, 21, 22);
        var both = Assert.Single(r.Dropouts, d => d.Channel == 0 && Math.Abs(d.T0 - 8) < 0.01);
        Assert.True(both.SpeechContext && !both.OtherChannelAlive);
        var silent = r.Dropouts.Single(d => d.Channel == 0 && d.T0 > 17);
        Assert.InRange(silent.T0, 17.99, 18.01);
        Assert.False(silent.SpeechContext);
        Assert.Equal(3, r.SpeechDropouts);   // the gap of the left channel alone, and the shared one once per channel
    }

    [Fact]
    public void Runs_at_full_scale_are_clipping()
    {
        var right = Voice(40, 14, peak: 0.9, pauses: false);
        for (int i = 0; i < right.Length; i++) right[i] = Math.Clamp(right[i] * 3, -1f, 1f);
        var r = AudioHealth.Analyze(Interleave(Voice(40, 15), right), 2);
        var s = Assert.Single(r.Segments);
        Assert.Equal((1, AudioDamageKind.Clipping), (s.Channel, s.Kind));
        Assert.Equal(0, s.T0);
        Assert.True(s.T1 >= 30);
    }

    [Fact]
    public void The_pre_check_warnings_say_what_was_found_what_happens_and_what_has_to_be_set_up()
    {
        var left = Voice(70, 16);
        Corrupt(left, 25, 5);
        left.AsSpan(5 * Sr, 1024).Clear();
        var r = AudioHealth.Analyze(Interleave(left, Voice(70, 17)), 2);
        var w = AudioRepair.Warnings(r, "初回のみ準備します");
        Assert.Contains(w, x => x.StartsWith("E-AUDIO-DAMAGE: 左チャンネルに音割れ（周期的な歪み）を検出しました（0:2") && x.EndsWith("-1:10）。"));
        Assert.Contains(w, x => x.StartsWith("E-AUDIO-PLAN: 生成の前に自動で修復します（約"));
        Assert.Contains(w, x => x == "E-AUDIO-SETUP: 初回のみ準備します。");
        Assert.Contains(w, x => x == "E-AUDIO-GAPS: 音切れ（無音の欠落）が1か所あり、うち発話の途中が1か所です。");
        // one audible gap alone is no reason to repair: nothing is said
        var single = Voice(30, 1, pauses: false);
        single.AsSpan(5 * Sr, 1024).Clear();
        var gapOnly = AudioHealth.Analyze(Interleave(single, Voice(30, 2, pauses: false)), 2);
        Assert.Single(gapOnly.Dropouts);
        Assert.False(gapOnly.NeedsRepair);
        Assert.Empty(AudioRepair.Warnings(gapOnly, null));
    }

    [Fact]
    public void A_repaired_asset_remembers_its_registered_file_and_keeps_its_own_cache_folder()
    {
        var media = new MediaInfo { Duration = 60, Width = 640, Height = 360, AudioChannels = 2 };
        var report = new AudioHealthReport { Duration = 60, SampleRate = Sr, Channels = 2 };
        var a = new SourceAsset { Id = "a", ProjectId = "p", Path = "orig.mov", Sha256 = new string('a', 64), Media = media, AudioHealth = report };
        Assert.Equal("", a.ViewFolder);
        Assert.Equal(a.Sha256, a.ContentKey);
        var repaired = a with
        {
            Path = "copy.mkv", Media = media with { AudioCodec = "flac" },
            AudioRepair = new AudioRepairView { OriginalPath = "orig.mov", OriginalMedia = media, Report = report, Version = AudioRepair.Version },
        };
        Assert.Equal("orig.mov", repaired.OriginalPath);
        Assert.Equal($"audio-repair-v{AudioRepair.Version}", repaired.ViewFolder);
        Assert.NotEqual(a.ContentKey, repaired.ContentKey);
        Assert.Equal(a, repaired.Registered());
        var json = Json.Serialize(repaired);
        Assert.Contains("\"audio_repair\"", json);
        Assert.Equal(repaired.AudioRepair!.OriginalPath, Json.Deserialize<SourceAsset>(json).AudioRepair!.OriginalPath);
    }

    [Fact] // the user chooses per gap whether the edit removes it; kept pieces too short to use are dropped, and nothing is cut when nothing would be left
    public void Chosen_gaps_are_cut_out_of_the_edit_segments()
    {
        var media = new MediaInfo { Duration = 100, Width = 640, Height = 360, AudioChannels = 2 };
        var report = new AudioHealthReport { Duration = 100, SampleRate = Sr, Channels = 2 };
        var gaps = new List<AudioGap> { new(0, 10, 10.4), new(1, 10.45, 11), new(0, 50, 50.2) };
        var a = new SourceAsset
        {
            Id = "a", ProjectId = "p", Path = "c.mov", Sha256 = new string('a', 64), Media = media,
            AudioRepair = new AudioRepairView { OriginalPath = "o.mov", OriginalMedia = media, Report = report, Gaps = gaps },
        };
        Assert.Empty(AudioGapCuts.Resolve(a, AudioGapCuts.Keep, []));
        var all = AudioGapCuts.Resolve(a, AudioGapCuts.All, []);
        Assert.Equal(2, all.Count); // the first two gaps are 50 ms apart plus margins, so they merge
        Assert.Equal(9.95, all[0].T0, 3); Assert.Equal(11.05, all[0].T1, 3);
        var one = AudioGapCuts.Resolve(a, AudioGapCuts.Selected, [gaps[2].Id("a")]);
        Assert.Single(one);
        Assert.Equal("a:50000", gaps[2].Id("a"));

        var segs = new List<Interval> { new(0, 60) };
        var left = AudioGapCuts.Subtract(segs, all);
        Assert.Equal(3, left.Count);
        Assert.Equal(9.95, left[0].T1, 3); Assert.Equal(11.05, left[1].T0, 3); Assert.Equal(60, left[2].T1, 3);
        Assert.Equal(2, AudioGapCuts.Applied(segs, all).Count);
        Assert.Empty(AudioGapCuts.Applied([new Interval(70, 80)], all));
        Assert.Equal([new Interval(11.1, 11.2)], AudioGapCuts.Subtract([new Interval(11.1, 11.2)], all)); // all that is left is shorter than a piece worth keeping
        Assert.Equal([new Interval(0, 5)], AudioGapCuts.Subtract([new Interval(0, 5)], all)); // cuts outside the segments change nothing
    }

    [Fact]
    public async Task Clarity_makes_a_working_copy_of_a_healthy_recording_that_is_kept_until_switched_off()
    {
        const double duration = 20;
        var ff = Fixtures.Ff ?? throw new InvalidOperationException("run scripts/get-tools.ps1");
        Directory.CreateDirectory(_root);
        var raw = Path.Combine(_root, "voice.f32");
        await File.WriteAllBytesAsync(raw, MemoryMarshal.AsBytes<float>(Interleave(Voice(duration, 40), Voice(duration, 41))).ToArray(), Ct);
        var src = Path.Combine(_root, "talk.mkv");
        await ff.RunFfmpegCheckedAsync(["-v", "error", "-nostdin", "-y", "-f", "lavfi", "-i", $"testsrc2=s=640x360:r=30:d={duration}", "-f", "f32le", "-ar", "48000", "-ac", "2", "-i", raw,
            "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", "flac", "-sample_fmt", "s32", "-shortest", src], Ct);
        var media = await new MediaProbe(ff).ProbeAsync(src, Ct);
        var data = Path.Combine(_root, "data");
        using var store = new Store(Path.Combine(data, "db.sqlite"));
        var asset = new SourceAsset { Id = "a", ProjectId = "p", Path = src, Sha256 = new string('c', 64), Media = media };
        var repairer = new FakeRepairer();
        var runner = new PipelineRunner(new PipelineServices { Ff = ff, Store = store, Presets = Fixtures.Presets, DataDir = data, AudioRepairer = repairer });

        // off: nothing is done to a healthy recording
        var untouched = await runner.AudioRepairAsync(asset, [], Ct);
        Assert.Null(untouched.AudioRepair);
        Assert.Equal(src, untouched.Path);
        Assert.Equal(0, repairer.Clarified);

        var warnings = new List<string>();
        var fractions = new List<double>();
        var used = await runner.AudioRepairAsync(asset, warnings, Ct, new SyncProgress<AudioRepairProgress>(p => fractions.Add(p.Fraction)), clarity: true);
        Assert.Equal(0, repairer.Calls);
        Assert.Equal(1, repairer.Clarified);
        Assert.False(File.Exists(repairer.ClarityInput));                         // the decoded sound is a temporary file
        Assert.Equal($"audio-clarity-v{SpeechClarity.Version}", used.ViewFolder);
        Assert.Contains(used.ViewFolder, used.Path);
        Assert.Equal(src, used.OriginalPath);
        Assert.False(used.AudioRepair!.SoundRepaired);
        Assert.Null(used.AudioRepair.Balance);
        Assert.Equal(-78, used.AudioRepair.Clarity!.NoiseFloorAfterDb);
        Assert.Contains(warnings, w => w.StartsWith("talk.mkv: 生成の前に音声をクリア化します"));
        Assert.Contains("E-AUDIO-SETUP: 初回のみ準備します。", warnings);
        Assert.Contains("talk.mkv: 音声をクリア化しました（声以外の音を約28 dB 下げ、声の聞き取りやすさを整えました）。クリア化した音声で字幕と音量を取り直しています", warnings);
        Assert.DoesNotContain(warnings, w => w.StartsWith("E-AUDIO-PLAN:") || w.Contains("自動修復"));
        Assert.Equal(fractions.Order(), fractions);
        Assert.InRange(fractions[^1], 0.97, 1);
        Assert.InRange(used.Media.Duration, duration - 0.25, duration + 0.25);
        // the working copy carries the clarified sound (the fake doubles it: +6 dB)
        double Rms(string path)
        {
            var o = ff.RunFfmpegAsync(["-hide_banner", "-i", path, "-vn", "-af", "astats=measure_perchannel=none", "-f", "null", "-"], Ct).GetAwaiter().GetResult();
            return double.Parse(System.Text.RegularExpressions.Regex.Match(o.StdErr, @"RMS level dB: (-?[\d.]+)").Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        }
        Assert.InRange(Rms(used.Path) - Rms(src), 5.5, 6.5);

        // kept the next time, and while the worker is unavailable
        var again = new List<string>();
        Assert.Same(used, await runner.AudioRepairAsync(used, again, Ct, clarity: true));
        Assert.Equal(1, repairer.Clarified);
        Assert.Contains(again, w => w.StartsWith("talk.mkv: 音声をクリア化しました"));
        var noWorker = new PipelineRunner(new PipelineServices { Ff = ff, Store = store, Presets = Fixtures.Presets, DataDir = data });
        Assert.Same(used, await noWorker.AudioRepairAsync(used, [], Ct, clarity: true));
        // switched off: the registered file again
        var plain = await runner.AudioRepairAsync(used, [], Ct);
        Assert.Null(plain.AudioRepair);
        Assert.Equal(src, plain.Path);
        // asked for without the worker and no copy made: said so, the sound is used as it is
        var missing = new List<string>();
        var asIs = await noWorker.AudioRepairAsync(plain, missing, Ct, clarity: true);
        Assert.Null(asIs.AudioRepair);
        Assert.Equal(src, asIs.Path);
        Assert.Contains("talk.mkv: 音声修復の部品が無効なため、音声をクリア化できません", missing);
    }

    sealed class FakeRepairer : IAudioRepairer
    {
        public int Calls;
        public string? SetupNeeded => "初回のみ準備します";
        public Task EnsureReadyAsync(IProgress<AudioRepairProgress>? progress, CancellationToken ct) => Task.CompletedTask;
        // "repairs" by halving the level: the test can then tell whose sound the pipeline analysed
        public async Task<AudioRepairOutcome> RepairAsync(string source, MediaInfo media, AudioHealthReport report, string workDir, IProgress<AudioRepairProgress>? progress, CancellationToken ct)
        {
            Calls++;
            Directory.CreateDirectory(workDir);
            var raw = Path.Combine(workDir, "repaired.f32");
            await Fixtures.Ff!.RunFfmpegCheckedAsync([.. AudioHealth.DecodeArgs(source, 2), "-af", "volume=0.5", "-f", "f32le", "-c:a", "pcm_f32le", raw], ct);
            progress?.Report(new AudioRepairProgress(0.5, "half way"));
            return new AudioRepairOutcome(raw, 1, "cpu", true, null, [new AudioRepairReview(0, 13.2, 190, "could-not-fill")],
                [new AudioGap(0, 13.1, 13.42), new AudioGap(1, 20.0, 20.3)]);
        }
        public int Clarified;
        public string? ClarityInput;
        // "clarifies" by doubling the level of what it is given
        public async Task<SpeechClarityOutcome> ClarifyAsync(string inputF32, int channels, string workDir, IProgress<AudioRepairProgress>? progress, CancellationToken ct)
        {
            Clarified++;
            ClarityInput = inputF32;
            var samples = MemoryMarshal.Cast<byte, float>(await File.ReadAllBytesAsync(inputF32, ct)).ToArray();
            for (int i = 0; i < samples.Length; i++) samples[i] *= 2;
            var output = Path.Combine(workDir, "clear.f32");
            await File.WriteAllBytesAsync(output, MemoryMarshal.AsBytes<float>(samples).ToArray(), ct);
            progress?.Report(new AudioRepairProgress(0.5, "half way"));
            return new SpeechClarityOutcome(output, new SpeechClarityReport(SpeechClarity.Version, "cpu", 1, -50, -78));
        }
    }

    sealed class SecondsTranscriber(double duration) : ITranscriber
    {
        public string? LastAudio;
        public string Name => "seconds";
        public Task<Transcript> TranscribeAsync(string audio, double seconds, IReadOnlyList<string> dictionary, int speakers, CancellationToken ct)
        {
            LastAudio = audio;
            var words = Enumerable.Range(0, (int)duration).Select(i => new Word($"w{i}", i, i + 0.8, "話です。", 1)).ToList();
            return Task.FromResult(new Transcript { Provider = Name, Duration = duration, Words = words,
                Sentences = words.Select((w, i) => new Sentence(i, w.T0, w.T1, w.Text, w.Speaker, i, i)).ToList() });
        }
    }

    [Fact]
    public async Task A_recording_with_damaged_sound_is_generated_from_a_repaired_working_copy_once()
    {
        const double duration = 32;
        var ff = Fixtures.Ff ?? throw new InvalidOperationException("run scripts/get-tools.ps1");
        Directory.CreateDirectory(_root);
        var left = Voice(duration, 20);
        Corrupt(left, 6, 5);
        var raw = Path.Combine(_root, "voice.f32");
        await File.WriteAllBytesAsync(raw, System.Runtime.InteropServices.MemoryMarshal.AsBytes<float>(Interleave(left, Voice(duration, 21))).ToArray(), Ct);
        var src = Path.Combine(_root, "damaged.mkv");   // lossless sound: the damage survives the container
        await ff.RunFfmpegCheckedAsync(["-v", "error", "-nostdin", "-y", "-f", "lavfi", "-i", $"testsrc2=s=640x360:r=30:d={duration}", "-f", "f32le", "-ar", "48000", "-ac", "2", "-i", raw,
            "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", "flac", "-sample_fmt", "s32", "-shortest", src], Ct);
        var media = await new MediaProbe(ff).ProbeAsync(src, Ct);

        var data = Path.Combine(_root, "data");
        using var store = new Store(Path.Combine(data, "db.sqlite"));
        var project = new Project { Id = "p_audio", Name = "audio", Directory = Path.Combine(_root, "project") };
        store.Put(Kinds.Project, project.Id, null, project);
        var asset = new SourceAsset { Id = "a", ProjectId = project.Id, Path = src, Sha256 = new string('d', 64), Media = media };
        store.Put(Kinds.Asset, asset.Id, project.Id, asset);
        store.Put(Kinds.Rights, "rights", project.Id, new RightsConfirmation { Id = "rights", ProjectId = project.Id, AssetId = asset.Id });
        var repairer = new FakeRepairer();
        var asr = new SecondsTranscriber(duration);
        var runner = new PipelineRunner(new PipelineServices { Ff = ff, Store = store, Presets = Fixtures.Presets, DataDir = data, Asr = asr, AudioRepairer = repairer });
        Job Job(string id) => new() { Id = id, ProjectId = project.Id, PresetIds = ["P4"], Options = new JobOptions { Bgm = "none", Sfx = false } };

        var job = await runner.GenerateAsync(Job("job1"), new SyncProgress<JobUpdate>(_ => { }), Ct);
        Assert.Equal(JobStatus.Ready, job.Status);
        Assert.Contains(job.Warnings, w => w.StartsWith("E-AUDIO-DAMAGE: 左チャンネルに音割れ"));
        Assert.Contains(job.Warnings, w => w.StartsWith("E-AUDIO-PLAN:"));
        Assert.Contains(job.Warnings, w => w == "E-AUDIO-SETUP: 初回のみ準備します。");
        Assert.Contains(job.Warnings, w => w.Contains("音声を自動修復しました（この話者向けの追加学習あり）"));
        Assert.Contains(job.Warnings, w => w == "E-AUDIO-REVIEW: 修復しきれていない音切れが1か所あります。聞いて確認してください: L 0:13 (190 ms)");
        Assert.Contains(job.Warnings, w => w == "damaged.mkv: 録音が途切れていた2か所を、前後の声と周りの音で埋めました（途切れた間の言葉は録音に残っていないため、推定した音です）");

        var used = store.Get<SourceAsset>(Kinds.Asset, asset.Id)!;
        Assert.NotNull(used.AudioRepair);
        Assert.Equal(2, used.AudioRepair!.Filled);
        Assert.Equal([new AudioGap(0, 13.1, 13.42), new AudioGap(1, 20.0, 20.3)], used.AudioRepair.Gaps);   // the review gap lies inside a filled stretch: listed once
        Assert.Equal(src, used.OriginalPath);
        Assert.NotEqual(src, used.Path);
        Assert.EndsWith(".mkv", used.Path);
        Assert.Contains($"audio-repair-v{AudioRepair.Version}", used.Path);
        Assert.Equal((media.Width, media.Height), (used.Media.Width, used.Media.Height));
        Assert.InRange(used.Media.Duration, duration - 0.25, duration + 0.25);
        Assert.Equal(2, used.Media.AudioChannels);
        Assert.NotNull(used.AudioHealth);
        Assert.Contains($"audio-repair-v{AudioRepair.Version}", asr.LastAudio);       // the transcript is made from the repaired sound
        // the working copy has the repaired (here: halved) sound, and the picture of the original
        var volume = await ff.RunFfmpegAsync(["-hide_banner", "-i", used.Path, "-vn", "-af", "volumedetect", "-f", "null", "-"], Ct);
        var original = await ff.RunFfmpegAsync(["-hide_banner", "-i", src, "-vn", "-af", "volumedetect", "-f", "null", "-"], Ct);
        double Peak(string log) => double.Parse(System.Text.RegularExpressions.Regex.Match(log, @"max_volume: (-?[\d.]+) dB").Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(Peak(original.StdErr) - Peak(volume.StdErr), 4.5, 7.5);

        // the second generation uses the working copy as it is
        var again = await runner.GenerateAsync(Job("job2"), new SyncProgress<JobUpdate>(_ => { }), Ct);
        Assert.Equal(JobStatus.Ready, again.Status);
        Assert.Equal(1, repairer.Calls);
        Assert.Contains(again.Warnings, w => w.Contains("音声を自動修復しました"));
        // a removed working copy (it is a cache file) is made again when only a render needs it
        File.Delete(used.Path);
        var candidate = store.List<Candidate>(Kinds.Candidate, job.Id).First();
        var plan = store.Get<EditPlan>(Kinds.EditPlan, candidate.EditPlanId!)!;
        await runner.RenderAsync(plan, preview: true, Ct);
        Assert.Equal(2, repairer.Calls);
        Assert.True(File.Exists(used.Path));

        // a working copy made by an older repair is not reused: its gaps would come back as they were
        var stale = store.Get<SourceAsset>(Kinds.Asset, asset.Id)!;
        store.Put(Kinds.Asset, stale.Id, project.Id, stale with { AudioRepair = stale.AudioRepair! with { Version = AudioRepair.Version - 1 } });
        var third = await runner.GenerateAsync(Job("job3"), new SyncProgress<JobUpdate>(_ => { }), Ct);
        Assert.Equal(JobStatus.Ready, third.Status);
        Assert.Equal(3, repairer.Calls);
        Assert.Equal(AudioRepair.Version, store.Get<SourceAsset>(Kinds.Asset, asset.Id)!.AudioRepair!.Version);

        // the clarity asked for by the job runs on the repaired sound, in a copy of its own
        var clearJob = Job("job4") with { Options = new JobOptions { Bgm = "none", Sfx = false, SpeechClarity = true } };
        var fourth = await runner.GenerateAsync(clearJob, new SyncProgress<JobUpdate>(_ => { }), Ct);
        Assert.Equal(JobStatus.Ready, fourth.Status);
        Assert.Equal(4, repairer.Calls);
        Assert.Equal(1, repairer.Clarified);
        Assert.EndsWith("repaired.f32", repairer.ClarityInput);
        var clear = store.Get<SourceAsset>(Kinds.Asset, asset.Id)!;
        Assert.Equal($"audio-repair-v{AudioRepair.Version}-clarity-v{SpeechClarity.Version}", clear.ViewFolder);
        Assert.Contains(clear.ViewFolder, asr.LastAudio);
        Assert.True(clear.AudioRepair!.SoundRepaired);
        Assert.NotNull(clear.AudioRepair.Clarity);
        Assert.Contains(fourth.Warnings, w => w.StartsWith("damaged.mkv: 音声をクリア化しました"));
        Assert.Contains(fourth.Warnings, w => w.Contains("音声を自動修復しました"));
    }

    [Fact]
    public async Task Without_a_repairer_damaged_sound_is_reported_and_used_as_it_is()
    {
        const double duration = 32;
        var ff = Fixtures.Ff ?? throw new InvalidOperationException("run scripts/get-tools.ps1");
        Directory.CreateDirectory(_root);
        var left = Voice(duration, 22);
        Corrupt(left, 6, 5);
        var raw = Path.Combine(_root, "voice.f32");
        await File.WriteAllBytesAsync(raw, System.Runtime.InteropServices.MemoryMarshal.AsBytes<float>(Interleave(left, Voice(duration, 23))).ToArray(), Ct);
        var src = Path.Combine(_root, "damaged.mkv");
        await ff.RunFfmpegCheckedAsync(["-v", "error", "-nostdin", "-y", "-f", "lavfi", "-i", $"testsrc2=s=640x360:r=30:d={duration}", "-f", "f32le", "-ar", "48000", "-ac", "2", "-i", raw,
            "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", "flac", "-sample_fmt", "s32", "-shortest", src], Ct);
        var media = await new MediaProbe(ff).ProbeAsync(src, Ct);
        using var store = new Store(Path.Combine(_root, "data", "db.sqlite"));
        var asset = new SourceAsset { Id = "a", ProjectId = "p", Path = src, Sha256 = new string('e', 64), Media = media };
        var runner = new PipelineRunner(new PipelineServices { Ff = ff, Store = store, Presets = Fixtures.Presets, DataDir = Path.Combine(_root, "data") });
        var warnings = new List<string>();
        var used = await runner.AudioRepairAsync(asset, warnings, Ct);
        Assert.Null(used.AudioRepair);
        Assert.Equal(src, used.Path);
        Assert.NotNull(used.AudioHealth);
        Assert.Contains(warnings, w => w.StartsWith("E-AUDIO-DAMAGE:"));
        Assert.Contains(warnings, w => w.Contains("自動修復が無効なため"));
        Assert.True(File.Exists(AudioHealth.CacheFile(Path.Combine(_root, "data", "cache", asset.Sha256[..16]))));
    }

    /// <summary>
    /// Two speakers taking turns, one microphone each: A is close to the right microphone, B to the left one, whose level is <paramref name="quiet"/> of
    /// what it should be (the microphone badly set). Each microphone also hears the other speaker, 5 ms later; the quiet microphone stands close to A
    /// (its copy of A half as loud as its own speaker B), as in a small room. Background noise near −70 dBFS.
    /// </summary>
    static (float[] L, float[] R) Dialogue(double seconds, double quiet = 0.18, double bleedA = 0.5, double bleedB = 0.05)
    {
        var a = Voice(seconds, 31, 0.5);
        var b = Voice(seconds, 32, 0.5);
        var rng = new Random(9);
        int turn = 3 * Sr, delay = Sr / 200;
        float A(int i) => i >= 0 && i / turn % 2 == 0 ? a[i] : 0f;
        float B(int i) => i >= 0 && i / turn % 2 == 1 ? b[i] : 0f;
        var l = new float[a.Length]; var r = new float[a.Length];
        for (int i = 0; i < a.Length; i++)
        {
            l[i] = (float)(quiet * (B(i) + bleedA * A(i - delay)) + (rng.NextDouble() * 2 - 1) * 3e-4);
            r[i] = (float)(A(i) + bleedB * B(i - delay) + (rng.NextDouble() * 2 - 1) * 5e-4);
        }
        return (l, r);
    }

    static double RmsDb(float[] x, IEnumerable<(int From, int To)> spans)
    {
        double e = 0; long n = 0;
        foreach (var (from, to) in spans) for (int i = from; i < to; i++) { e += (double)x[i] * x[i]; n++; }
        return 10 * Math.Log10(e / n + 1e-30);
    }

    static IEnumerable<(int, int)> Turns(double seconds, int parity) =>
        Enumerable.Range(0, (int)(seconds / 3)).Where(k => k % 2 == parity).Select(k => (k * 3 * Sr + Sr / 2, (k + 1) * 3 * Sr - Sr / 4));

    [Fact]
    public void Channel_balance_finds_the_quiet_microphone_and_how_much_it_lacks()
    {
        var (l, r) = Dialogue(60);
        var b = AudioHealth.Analyze(Interleave(l, r), 2).Balance!;
        Assert.Equal(1, b.Loud);
        Assert.InRange(b.GainDb, 13, 17);           // 0.18 of the level: 14.9 dB
        Assert.False(b.CopyLoud);
        Assert.Empty(b.Dead);
        Assert.True(b.NeedsCorrection);
        // a normal pair of microphones (both voices about as loud) is left alone
        Assert.False(AudioHealth.Analyze(Interleave(Voice(60, 1), Voice(60, 2)), 2).NeedsBalance);
        Assert.False(AudioHealth.Analyze(Interleave(Voice(60, 1, 0.3), Voice(60, 2, 0.5)), 2).NeedsBalance);
        Assert.Null(AudioHealth.Analyze(Voice(10, 1), 1).Balance);
    }

    [Fact]
    public void A_microphone_that_recorded_nothing_or_stopped_for_a_while_is_replaced_by_the_other_one()
    {
        var rng = new Random(3);
        var hiss = Enumerable.Range(0, 60 * Sr).Select(_ => (float)((rng.NextDouble() * 2 - 1) * 3e-4)).ToArray();
        var off = AudioHealth.Analyze(Interleave(hiss, Voice(60, 4)), 2).Balance!;
        Assert.True(off.CopyLoud);
        Assert.Equal(1, off.Loud);
        Assert.True(off.NeedsCorrection);

        var left = Voice(60, 5);
        Array.Clear(left, 20 * Sr, 5 * Sr);
        var gap = AudioHealth.Analyze(Interleave(left, Voice(60, 6)), 2).Balance!;
        Assert.False(gap.CopyLoud);
        Assert.Equal(0, gap.GainDb);
        var dead = Assert.Single(gap.Dead);
        Assert.Equal(0, dead.Channel);
        Assert.InRange(dead.T0, 19.9, 20.2);
        Assert.InRange(dead.T1, 24.8, 25.1);
        Assert.True(gap.NeedsCorrection);
        // a short pause of one channel is not a dead microphone
        var pause = Voice(60, 5);
        Array.Clear(pause, 20 * Sr, Sr);
        Assert.Empty(AudioHealth.Analyze(Interleave(pause, Voice(60, 6)), 2).Balance!.Dead);
    }

    [Fact]
    public async Task Matching_raises_the_quiet_voice_lowers_the_far_bleed_and_keeps_the_peak_below_full_scale()
    {
        const double seconds = 60;
        Directory.CreateDirectory(_root);
        var (l, r) = Dialogue(seconds);
        Array.Clear(l, 40 * Sr, 4 * Sr);                       // the left microphone also stops for a moment
        for (int i = 0; i < Sr / 50; i++) l[50 * Sr + i] = (float)(0.6 * Math.Sin(i * 0.3) * (1 - i / (Sr / 50.0)));   // and is knocked once: 15 dB up it would clip
        var input = Path.Combine(_root, "in.f32");
        await File.WriteAllBytesAsync(input, MemoryMarshal.AsBytes<float>(Interleave(l, r)).ToArray(), Ct);
        var report = AudioHealth.Analyze(Interleave(l, r), 2).Balance!;
        Assert.Single(report.Dead);
        var output = Path.Combine(_root, "out.f32");
        var outcome = ChannelBalance.Apply(input, output, report);
        var o = MemoryMarshal.Cast<byte, float>(await File.ReadAllBytesAsync(output, Ct)).ToArray();
        Assert.Equal(l.Length * 2, o.Length);
        var ol = o.Where((_, i) => i % 2 == 0).ToArray();
        var or = o.Where((_, i) => i % 2 == 1).ToArray();
        var aTurns = Turns(38, 0).ToList();                   // before the stop
        var bTurns = Turns(38, 1).ToList();
        // B (left) now speaks as loud as A (right) did: was 15 dB apart
        Assert.InRange(RmsDb(r, aTurns) - RmsDb(l, bTurns), 13, 17);
        Assert.InRange(RmsDb(or, aTurns) - RmsDb(ol, bTurns), -1.5, 1.5);
        // while A talks, the raised left microphone's copy of A (late: an echo) stays well below A itself
        double staticBleed = RmsDb(l, aTurns) + report.GainDb - RmsDb(r, aTurns);
        Assert.InRange(staticBleed, -8, -5);
        Assert.True(RmsDb(ol, aTurns) - RmsDb(or, aTurns) <= staticBleed - 3, $"bleed {RmsDb(ol, aTurns) - RmsDb(or, aTurns):0.0} dB, static {staticBleed:0.0} dB");
        // the dominant voice itself is not lowered, nor is the rest of the recording for the knock
        Assert.InRange(RmsDb(or, aTurns) - RmsDb(r, aTurns), -0.5, 0.5);
        Assert.True(outcome.LimitDb < -3);
        Assert.InRange(outcome.LimitedShare, 0.0001, 0.02);
        // the stop of the left microphone is filled from the right one
        Assert.True(RmsDb(ol, [(41 * Sr, 43 * Sr)]) > -60);
        Assert.True(o.Max(Math.Abs) <= Math.Pow(10, ChannelBalance.PeakCeilingDb / 20) + 1e-4);
    }

    [Fact]
    public async Task A_recording_with_one_quiet_microphone_is_generated_from_a_matched_working_copy_without_the_repair_worker()
    {
        const double duration = 30;
        var ff = Fixtures.Ff ?? throw new InvalidOperationException("run scripts/get-tools.ps1");
        Directory.CreateDirectory(_root);
        var (l, r) = Dialogue(duration);
        var raw = Path.Combine(_root, "voice.f32");
        await File.WriteAllBytesAsync(raw, MemoryMarshal.AsBytes<float>(Interleave(l, r)).ToArray(), Ct);
        var src = Path.Combine(_root, "talk.mov");
        await ff.RunFfmpegCheckedAsync(["-v", "error", "-nostdin", "-y", "-f", "lavfi", "-i", $"testsrc2=s=640x360:r=30:d={duration}", "-f", "f32le", "-ar", "48000", "-ac", "2", "-i", raw,
            "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "256k", "-shortest", src], Ct);
        var media = await new MediaProbe(ff).ProbeAsync(src, Ct);
        var data = Path.Combine(_root, "data");
        using var store = new Store(Path.Combine(data, "db.sqlite"));
        var asset = new SourceAsset { Id = "a", ProjectId = "p", Path = src, Sha256 = new string('f', 64), Media = media };
        var repairer = new FakeRepairer();
        var runner = new PipelineRunner(new PipelineServices { Ff = ff, Store = store, Presets = Fixtures.Presets, DataDir = data, AudioRepairer = repairer });

        var warnings = new List<string>();
        var used = await runner.AudioRepairAsync(asset, warnings, Ct);
        Assert.Equal(0, repairer.Calls);                                          // nothing was damaged: the Python worker is not needed
        Assert.NotNull(used.AudioRepair);
        Assert.False(used.AudioRepair!.SoundRepaired);
        Assert.NotNull(used.AudioRepair.Balance);
        Assert.Equal($"audio-balance-v{ChannelBalance.Version}", used.ViewFolder);
        Assert.Contains(used.ViewFolder, used.Path);
        Assert.EndsWith(".mov", used.Path);
        Assert.Equal(src, used.OriginalPath);
        Assert.Contains(warnings, w => w.StartsWith("E-AUDIO-BALANCE: 左チャンネルの声が右チャンネルより約1"));
        Assert.Contains(warnings, w => w.StartsWith("talk.mov: 左右の声の大きさを揃えました（左チャンネルを約1"));
        Assert.DoesNotContain(warnings, w => w.StartsWith("E-AUDIO-PLAN:") || w.StartsWith("E-AUDIO-SETUP:") || w.Contains("自動修復"));
        Assert.InRange(used.Media.Duration, duration - 0.25, duration + 0.25);
        var copy = await ff.RunFfmpegAsync(["-hide_banner", "-i", used.Path, "-vn", "-af", "astats=measure_overall=none:measure_perchannel=RMS_level", "-f", "null", "-"], Ct);
        var levels = System.Text.RegularExpressions.Regex.Matches(copy.StdErr, @"RMS level dB: (-?[\d.]+)").Select(m => double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)).ToList();
        Assert.Equal(2, levels.Count);
        Assert.InRange(Math.Abs(levels[0] - levels[1]), 0, 3);                   // the original is 15 dB apart

        // used as it is the next time; switched off, the registered file is used again
        var again = new List<string>();
        Assert.Same(used, await runner.AudioRepairAsync(used, again, Ct));
        Assert.Contains(again, w => w.StartsWith("talk.mov: 左右の声の大きさを揃えました"));
        var off = new PipelineRunner(new PipelineServices { Ff = ff, Store = store, Presets = Fixtures.Presets, DataDir = data, AudioRepairer = repairer, BalanceChannels = false });
        var plain = await off.AudioRepairAsync(used, [], Ct);
        Assert.Null(plain.AudioRepair);
        Assert.Equal(src, plain.Path);
    }
}



