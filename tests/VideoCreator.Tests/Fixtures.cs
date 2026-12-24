using VideoCreator.Asr;
using VideoCreator.Media;
using VideoCreator.Models;
using VideoCreator.Presets;
using VideoCreator.Selection;
using System.Text.Json;

namespace VideoCreator.Tests;

public static class Fixtures
{
    public static string Dir => Path.Combine(AppContext.BaseDirectory, "Fixtures");
    public static string RepoRoot
    {
        get
        {
            var d = new DirectoryInfo(AppContext.BaseDirectory);
            while (d != null && !File.Exists(Path.Combine(d.FullName, "VideoCreator.slnx"))) d = d.Parent;
            return d?.FullName ?? throw new DirectoryNotFoundException("repo root");
        }
    }

    static Transcript? _talk;
    /// <summary>Real Azure fast-transcription response (spikes/04-asr.cs) for a 125 s two-speaker Japanese clip.</summary>
    public static Transcript Talk => _talk ??= AzureFastTranscriber.Parse(File.ReadAllText(Path.Combine(Dir, "talk_transcript.json")), 125, "fixture");

    static IReadOnlyDictionary<string, Preset>? _presets;
    public static IReadOnlyDictionary<string, Preset> Presets => _presets ??= PresetStore.LoadDirectory(Path.Combine(RepoRoot, "presets")).ToDictionary(p => p.Id);

    public static MediaInfo Landscape(double duration = 125) => new() { Duration = duration, Width = 1920, Height = 1080, Fps = 30, AudioChannels = 1, VideoCodec = "h264" };

    /// <summary>
    /// Deletes a test's temp folder. A file the app has just closed (videocreator.db, instance.lock) can stay locked for a moment
    /// (e.g. an on-access virus scan), so it retries for about 3 seconds. A lock that outlasts that is a real leak — such as pooled
    /// SQLite connections left open when the Store is not disposed — so the last error is rethrown to fail the test.
    /// </summary>
    public static async Task DeleteDirectoryAsync(string path)
    {
        const int MaxAttempts = 30;
        for (int attempt = 1; ; attempt++)
        {
            try { if (Directory.Exists(path)) Directory.Delete(path, true); return; }
            catch (Exception e) when ((e is IOException or UnauthorizedAccessException) && attempt < MaxAttempts)
            {
                await Task.Delay(100);
            }
        }
    }

    public static SignalSet Signals(Transcript tr) => new()
    {
        Shots = tr.Sentences.Select(s => Math.Round(s.T0 - 0.05, 2)).ToList(),
        Loudness100Ms = Enumerable.Repeat(-25.0, (int)(tr.Duration * 10) + 10).ToList(),
        MedianLoudness = -25,
    };

    static FFmpeg? _ff;
    public static FFmpeg? Ff
    {
        get
        {
            if (_ff != null) return _ff;
            try { _ff = FFmpeg.Locate(start: AppContext.BaseDirectory); } catch (FileNotFoundException) { }
            return _ff;
        }
    }
}

public sealed class SummarySelector : IHighlightSelector
{
    public string Name => "synthetic";
    public string Model => "synthetic";
    public Task<LlmResult> SelectAsync(string system, string user, CancellationToken ct) => throw new NotSupportedException();
    public Task<string> CompleteJsonAsync(string system, string user, string schemaName, string wireSchema, CancellationToken ct)
    {
        if (schemaName != "scene_descriptions") throw new NotSupportedException(schemaName);
        return Task.FromResult(Response(user));
    }

    public static string Response(string user)
    {
        using var json = JsonDocument.Parse(user.Split("\n次の不適合")[0]);
        var items = json.RootElement.EnumerateArray().Select(item => new
        {
            index = item.GetProperty("index").GetInt32(),
            text = "準備を進めながら、今後の方針を確認しています。",
        }).ToArray();
        return JsonSerializer.Serialize(new { items });
    }
}

/// <summary>Scriptable LLM for selection tests.</summary>
public sealed class FakeSelector(Func<int, string, LlmResult> respond) : IHighlightSelector
{
    public FakeSelector(Func<int, LlmResult> respond) : this((n, _) => respond(n)) { }
    public int Calls;
    public List<string> Prompts { get; } = [];
    public string Name => "fake";
    public string Model => "fake-model";
    public Task<LlmResult> SelectAsync(string system, string user, CancellationToken ct)
    {
        lock (Prompts) { Prompts.Add(user); return Task.FromResult(respond(Interlocked.Increment(ref Calls), user)); }
    }
    public Task<string> CompleteJsonAsync(string system, string user, string schemaName, string wireSchema, CancellationToken ct) => Task.FromResult("""{"ranking":[]}""");
}
