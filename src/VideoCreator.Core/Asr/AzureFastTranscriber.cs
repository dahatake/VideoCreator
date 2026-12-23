using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Azure.Core;
using VideoCreator.Models;

namespace VideoCreator.Asr;

public interface ITranscriber
{
    string Name { get; }
    Task<Transcript> TranscribeAsync(string audioFile, double duration, IReadOnlyList<string> phrases, int maxSpeakers, CancellationToken ct);
}

public sealed class AsrException(string message, bool transient, Exception? innerException = null) : Exception(message, innerException)
{
    public bool Transient { get; } = transient;
    public HttpStatusCode? StatusCode { get; init; }
    /// <summary>The resource's region does not serve MAI-Transcribe (400 "Enhanced mode with model is currently not supported yet.").</summary>
    public bool MaiUnavailable => StatusCode == HttpStatusCode.BadRequest && Message.Contains("Enhanced mode", StringComparison.OrdinalIgnoreCase);
}

public sealed record SpeechConnection(string Endpoint, string Auth = "entra", string? TenantId = null, string? ApiKey = null, string? Model = null)
{
    public bool UsesKey => Auth == "key";

    public static Uri NormalizeEndpoint(string? input)
    {
        if (!Uri.TryCreate(input?.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || uri.Host.Length == 0 || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0
            || uri.AbsolutePath != "/")
            throw new ArgumentException("Speech endpoint must be an HTTPS resource root without a path, credentials, query or fragment.");
        return uri;
    }
}

/// <summary>
/// Azure Speech fast transcription using either Entra ID or a resource key. With <c>model</c> = <see cref="MaiModel"/> it calls Microsoft AI's
/// MAI-Transcribe-2.5 (or 2 when configured) through the same API (<c>enhancedMode</c>); resources in regions without MAI-Transcribe fall back to the standard model.
/// </summary>
public sealed class AzureFastTranscriber : ITranscriber
{
    public const string MaiModel = "MAI-Transcribe-2.5";
    public const string StandardName = "azure-fast-transcription", MaiName = "azure-mai-transcribe-2-5";
    /// <summary>Regions that serve MAI-Transcribe-2 and 2.5 (learn.microsoft.com/azure/ai-services/speech-service/mai-transcribe, 2026-12).</summary>
    public static readonly IReadOnlyList<string> MaiRegions = ["centralindia", "centralus", "eastus", "northeurope", "southeastasia", "swedencentral", "westeurope", "westus", "westus2"];
    /// <summary>MAI word times are onsets with a fixed placeholder length; each word is extended towards the next onset by at most this much.</summary>
    public const double MaiWordHoldSec = 0.3;

    // endpoint origin → whether it serves MAI-Transcribe (learned once per process from a one-second silent request)
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> MaiSupport = new(StringComparer.OrdinalIgnoreCase);

    readonly Uri _endpoint;
    readonly TokenCredential? _credential;
    readonly string? _apiKey;
    readonly HttpClient _http;
    readonly string _locale;
    readonly string? _model;

    public AzureFastTranscriber(Uri endpoint, TokenCredential credential, HttpClient http, string locale = "ja-JP", string? model = null)
        : this(endpoint, credential ?? throw new ArgumentNullException(nameof(credential)), null, http, locale, model) { }

    public AzureFastTranscriber(Uri endpoint, string apiKey, HttpClient http, string locale = "ja-JP", string? model = null)
        : this(endpoint, null, string.IsNullOrWhiteSpace(apiKey) ? throw new ArgumentException("Speech API key is required.", nameof(apiKey)) : apiKey.Trim(), http, locale, model) { }

    AzureFastTranscriber(Uri endpoint, TokenCredential? credential, string? apiKey, HttpClient http, string locale, string? model)
    {
        _endpoint = endpoint; _credential = credential; _apiKey = apiKey; _http = http; _locale = locale;
        _model = string.IsNullOrWhiteSpace(model) || model.Trim().Equals("standard", StringComparison.OrdinalIgnoreCase) ? null : model.Trim();
    }

    /// <summary>The preferred model (also the transcript cache key); <see cref="Transcript.Provider"/> records the model that actually answered.</summary>
    public string Name => _model == null ? StandardName : MaiName;
    public const string ApiVersion = "2025-10-15";

    public static string ModelLabel(string? provider) => provider == MaiName ? MaiModel : "Azure AI Speech";

    public async Task<Transcript> TranscribeAsync(string audioFile, double duration, IReadOnlyList<string> phrases, int maxSpeakers, CancellationToken ct)
    {
        // learn region support from one second of silence, so a long recording is never uploaded twice
        var mai = await ServesMaiAsync(ct);
        Task<Transcript> Run(bool useMai) => TranscribeAudioAsync(() => File.OpenRead(audioFile), Path.GetFileName(audioFile), "audio/flac", duration, phrases, maxSpeakers, useMai, ct);
        if (!mai) return await Run(false);
        // a recording MAI rejects (e.g. its stricter length/size limits: < 2 h, < 250 MB) is still captioned by the standard model; Provider shows which answered
        try { return await Run(true); }
        catch (AsrException e) when (e.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge) { return await Run(false); }
    }

    /// <summary>Whether this connection transcribes with MAI-Transcribe (preferred and the region serves it); probed once per endpoint and process.</summary>
    public async Task<bool> ServesMaiAsync(CancellationToken ct) =>
        _model != null && (MaiSupport.TryGetValue(_endpoint.GetLeftPart(UriPartial.Authority), out var known) ? known : await ProbeMaiAsync(ct));

    /// <summary>The model this connection uses as far as known without a request: MAI unless a probe found the region unsupported.</summary>
    public string ExpectedModel => _model != null && !(MaiSupport.TryGetValue(_endpoint.GetLeftPart(UriPartial.Authority), out var known) && !known) ? _model : "standard";

    /// <summary>Same API as generation, with one second of synthetic silence instead of user audio. Provider tells which model answered.</summary>
    public async Task<Transcript> ProbeAsync(CancellationToken ct) =>
        _model != null && await ProbeMaiAsync(ct) ? Silence(MaiName) : await SilenceAsync(false, ct);

    async Task<bool> ProbeMaiAsync(CancellationToken ct)
    {
        var origin = _endpoint.GetLeftPart(UriPartial.Authority);
        try { await SilenceAsync(true, ct); }
        catch (AsrException e) when (e.MaiUnavailable) { MaiSupport[origin] = false; return false; }
        MaiSupport[origin] = true;
        return true;
    }

    static Transcript Silence(string provider) => new() { Provider = provider, Duration = 1 };

    Task<Transcript> SilenceAsync(bool mai, CancellationToken ct)
    {
        using var wav = new MemoryStream();
        using (var writer = new BinaryWriter(wav, Encoding.ASCII, leaveOpen: true))
        {
            writer.Write("RIFF"u8); writer.Write(36 + 32000); writer.Write("WAVEfmt "u8);
            writer.Write(16); writer.Write((short)1); writer.Write((short)1); writer.Write(16000);
            writer.Write(32000); writer.Write((short)2); writer.Write((short)16);
            writer.Write("data"u8); writer.Write(32000); writer.Write(new byte[32000]);
        }
        var bytes = wav.ToArray();
        return TranscribeAudioAsync(() => new MemoryStream(bytes, writable: false), "connection-test.wav", "audio/wav", 1, [], 2, mai, ct);
    }

    async Task<Transcript> TranscribeAudioAsync(Func<Stream> openAudio, string fileName, string contentType, double duration, IReadOnlyList<string> phrases, int maxSpeakers, bool mai, CancellationToken ct)
    {
        var definition = new Dictionary<string, object>
        {
            ["locales"] = new[] { _locale },
            ["profanityFilterMode"] = "None",
        };
        if (mai)
        {
            // verbatim keeps fillers and false starts (captions are what was said); MAI rejects maxSpeakers
            definition["enhancedMode"] = new { enabled = true, model = _model, modelOptions = new { timestamps = "word", transcribeStyle = "verbatim" } };
            definition["diarization"] = new { enabled = true };
        }
        else definition["diarization"] = new { enabled = true, maxSpeakers = Math.Clamp(maxSpeakers, 2, 35) };
        if (phrases.Count > 0) definition["phraseList"] = new { phrases };
        var defJson = JsonSerializer.Serialize(definition);

        string body = "";
        // NFR-REL-03: 1 s, 4 s, 16 s backoff on transient failures
        foreach (var delay in new[] { 0, 1, 4, 16 })
        {
            if (delay > 0) await Task.Delay(TimeSpan.FromSeconds(delay), ct);
            using var form = new MultipartFormDataContent();
            var audio = new StreamContent(openAudio());
            audio.Headers.ContentType = new MediaTypeHeaderValue(contentType);
            form.Add(audio, "audio", fileName);
            form.Add(new StringContent(defJson, Encoding.UTF8, "application/json"), "definition");
            using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(_endpoint, $"speechtotext/transcriptions:transcribe?api-version={ApiVersion}")) { Content = form };
            if (_apiKey != null) req.Headers.Add("Ocp-Apim-Subscription-Key", _apiKey);
            else
            {
                var token = await _credential!.GetTokenAsync(new TokenRequestContext(["https://cognitiveservices.azure.com/.default"]), ct);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
            }
            try
            {
                using var resp = await _http.SendAsync(req, ct);
                body = await resp.Content.ReadAsStringAsync(ct);
                if (resp.IsSuccessStatusCode) return Parse(body, duration, mai ? MaiName : StandardName, _locale);
                if (_apiKey != null) body = body.Replace(_apiKey, "***", StringComparison.Ordinal);
                bool transient = resp.StatusCode is HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError;
                if (!transient || delay == 16) throw new AsrException($"Speech API {(int)resp.StatusCode}: {Truncate(body)}", transient) { StatusCode = resp.StatusCode };
            }
            catch (HttpRequestException ex)
            {
                ct.ThrowIfCancellationRequested();
                if (delay == 16) throw new AsrException("Speech に接続できません。接続先、ネットワーク、プロキシやファイアウォールを確認してください。", true, ex);
            }
            catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
            {
                if (delay == 16) throw new AsrException("Speech の応答がタイムアウトしました。接続先とネットワークを確認して、もう一度お試しください。", true, ex);
            }
        }
        throw new AsrException("Speech API failed: " + Truncate(body), true);
    }

    static string Truncate(string s) => s.Length > 300 ? s[..300] : s;

    public static Transcript Parse(string json, double duration, string provider, string language = "ja-JP")
    {
        using var doc = JsonDocument.Parse(json);
        var words = new List<Word>();
        var raw = new List<(double t0, double t1, string text, int spk, int first, int last)>();
        foreach (var p in doc.RootElement.GetProperty("phrases").EnumerateArray())
        {
            int spk = p.TryGetProperty("speaker", out var s) ? s.GetInt32() : provider == MaiName ? -1 : 0;
            double t0 = p.GetProperty("offsetMilliseconds").GetInt64() / 1000.0, t1 = t0 + p.GetProperty("durationMilliseconds").GetInt64() / 1000.0;
            int first = words.Count;
            if (p.TryGetProperty("words", out var ws))
                foreach (var w in ws.EnumerateArray())
                {
                    double w0 = w.GetProperty("offsetMilliseconds").GetInt64() / 1000.0;
                    words.Add(new Word($"w{words.Count}", w0, w0 + w.GetProperty("durationMilliseconds").GetInt64() / 1000.0, w.GetProperty("text").GetString() ?? "", spk));
                }
            // MAI-Transcribe words are one character with a fixed ~80 ms length: hold each until the next onset (≤ MaiWordHoldSec, within the phrase)
            // so masking, jump cuts and ducking see the voiced span (spike 24: 61% → 97% of voiced audio covered, pauses ≥0.3 s stay visible)
            if (provider == AzureFastTranscriber.MaiName)
                for (int i = first; i < words.Count; i++)
                {
                    var w = words[i];
                    double next = i + 1 < words.Count ? words[i + 1].T0 : t1;
                    double end = Math.Min(Math.Min(next, t1), w.T0 + AzureFastTranscriber.MaiWordHoldSec);
                    if (end > w.T1) words[i] = w with { T1 = end };
                }
            raw.Add((t0, t1, p.GetProperty("text").GetString() ?? "", spk, first, words.Count - 1));
        }
        return new Transcript
        {
            Provider = provider,
            Language = language,
            Duration = doc.RootElement.TryGetProperty("durationMilliseconds", out var d) ? d.GetInt64() / 1000.0 : duration,
            Words = words,
            Sentences = SentenceBuilder.Build(raw, words),
        };
    }
}

/// <summary>Split ASR phrases into sentences at 。！？ using word timing (phrases can hold several sentences).</summary>
public static class SentenceBuilder
{
    static readonly char[] Enders = ['。', '！', '？', '!', '?'];

    public static List<Sentence> Build(IEnumerable<(double t0, double t1, string text, int spk, int first, int last)> phrases, IReadOnlyList<Word> words)
    {
        var res = new List<Sentence>();
        foreach (var p in phrases)
        {
            var parts = SplitText(p.text);
            if (parts.Count <= 1 || p.last < p.first) { res.Add(new Sentence(res.Count, p.t0, p.t1, p.text.Trim(), p.spk, p.first, Math.Max(p.first, p.last))); continue; }
            // assign words to parts by cumulative character length (display text includes punctuation; lexical words don't)
            var lens = parts.Select(x => Letters(x)).ToList();
            int wi = p.first;
            for (int k = 0; k < parts.Count; k++)
            {
                int start = Math.Min(wi, p.last), end;
                if (k == parts.Count - 1) { end = p.last; wi = p.last + 1; }
                else
                {
                    int got = 0;
                    while (wi <= p.last && got < lens[k]) { got += Letters(words[wi].Text); wi++; }
                    end = Math.Max(start, wi - 1);
                }
                res.Add(new Sentence(res.Count, words[start].T0, words[end].T1, parts[k].Trim(), p.spk, start, end));
            }
        }
        return res;
    }

    static int Letters(string s) => s.Count(char.IsLetterOrDigit);

    public static List<string> SplitText(string text)
    {
        var res = new List<string>(); var sb = new StringBuilder();
        for (int i = 0; i < text.Length; i++)
        {
            sb.Append(text[i]);
            bool period = text[i] == '.' && (i + 1 == text.Length || char.IsWhiteSpace(text[i + 1]));
            if ((Enders.Contains(text[i]) || period) && (i + 1 >= text.Length || !Enders.Contains(text[i + 1]))) { if (sb.ToString().Trim().Length > 0) res.Add(sb.ToString()); sb.Clear(); }
        }
        if (sb.ToString().Trim().Length > 0) res.Add(sb.ToString());
        return res;
    }
}
