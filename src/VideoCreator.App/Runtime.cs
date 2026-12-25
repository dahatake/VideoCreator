using Azure.Core;
using VideoCreator.Asr;
using VideoCreator.Audio;
using VideoCreator.Faces;
using VideoCreator.Media;
using VideoCreator.Pipeline;
using VideoCreator.Planning;
using VideoCreator.Presets;
using VideoCreator.Rendering;
using VideoCreator.Selection;
using VideoCreator.Storage;

namespace VideoCreator.App;

/// <summary>Holds configured services; the LLM provider can be switched at runtime from the settings UI.</summary>
public sealed class Runtime : IDisposable
{
    readonly AppOptions _o;
    readonly ILogger _log;
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, TokenCredential> _creds = new();
    readonly HttpClient _http;
    readonly SemaphoreSlim? _renderSlots;
    TokenCredential Credential(string? tenantId) => _creds.GetOrAdd(tenantId ?? "", t => CredentialFactory(t.Length == 0 ? null : t));
    public Func<string?, TokenCredential> CredentialFor => Credential;
    /// <summary>Entra ID credential per tenant (tests replace it before the first use).</summary>
    internal Func<string?, TokenCredential> CredentialFactory { get; set; } = FoundryAuth.DefaultCredential;
    /// <summary>The Azure Speech / Foundry resources the signed-in identity can see, read from Azure Resource Manager.</summary>
    public AzureResourceCatalog AzureCatalog(string? tenantId) => new(Credential(tenantId), _http);

    public FFmpeg Ff { get; }
    public Store Store { get; }
    public IReadOnlyDictionary<string, Preset> Presets { get; }
    public string LlmProvider { get; private set; }
    public bool LocalOnly => _o.LocalOnly;
    public AppOptions Options => _o;
    public AiSettingsStore AiSettings { get; internal set; }
    /// <summary>The Foundry connection in use: the one saved in the settings screen, else appsettings.json (Entra ID). Null = not configured.</summary>
    public FoundryConnection? Foundry => AiSettings.Load().Foundry is { } f ? f.ToConnection(AiSettings)
        : string.IsNullOrWhiteSpace(_o.Llm.Endpoint) ? null : new FoundryConnection(_o.Llm.Endpoint, _o.Llm.Deployment, _o.Llm.EmbeddingDeployment, TenantId: _o.Llm.TenantId, ImageDeployment: _o.Llm.ImageDeployment);
    /// <summary>Captions use the same Microsoft Foundry resource as everything else (there is no separate Speech connection). Null = not configured or ASR off.</summary>
    public SpeechConnection? Speech => _o.Asr.Provider != "azure" ? null
        : !string.IsNullOrWhiteSpace(_o.Asr.Endpoint) ? new SpeechConnection(_o.Asr.Endpoint)
        : Foundry is { } f ? SharedSpeech(f) : null;

    // Use the same Azure account origin; never forward credentials to a guessed sibling host or gateway.
    internal static SpeechConnection? SharedSpeech(FoundryConnection c) =>
        TryEndpoint(c) is { } uri
        && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0
        && uri.AbsolutePath == "/openai/v1/"
        && System.Text.RegularExpressions.Regex.IsMatch(uri.Host, @"^[a-z0-9-]+\.cognitiveservices\.azure\.com$")
            ? new SpeechConnection(uri.GetLeftPart(UriPartial.Authority) + "/", c.Auth, c.TenantId, c.ApiKey)
            : null;
    public CopilotConnection Copilot => AiSettings.Load().Copilot is { } c ? c.ToConnection(AiSettings) : new CopilotConnection(Model: _o.Llm.CopilotModel);
    public string CopilotWorkDir => Path.Combine(_o.ResolvedDataDir, "copilot");

    public AudioLibrary Audio { get; }
    public FaceService Faces { get; }
    public string UpscaleModel { get; }
    /// <summary>Repairs damaged sound (null = switched off in the settings).</summary>
    public VideoCreator.Audio.IAudioRepairer? AudioRepairer { get; }
    /// <summary>Two channels whose levels differ a lot are matched before a video is made (AudioRepair:BalanceChannels).</summary>
    public bool BalanceChannels => _o.AudioRepair.BalanceChannels;
    public AudioHealthWorker AudioHealthCheck { get; }
    /// <summary>Signalled when the app shuts down; background work outside the job queue stops on it instead of running unowned.</summary>
    public CancellationToken Stopping { get; set; }

    public Runtime(AppOptions o, ILogger<Runtime> log, HttpClient? speechHttp = null)
    {
        if (o.SeriesPreviewConcurrency is not (1 or 2))
            throw new ArgumentOutOfRangeException(nameof(o), "VideoCreator:SeriesPreviewConcurrency must be 1 or 2.");
        if (o.SeriesPreviewConcurrency == 2) _renderSlots = new(2);
        _o = o; _log = log;
        // Some Azure gateways close TLS 1.3 handshakes instead of negotiating TLS 1.2. Keep certificate validation enabled.
        _http = speechHttp ?? new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            SslProtocols = System.Security.Authentication.SslProtocols.Tls12,
        }) { Timeout = TimeSpan.FromMinutes(30) };
        // AzureCliCredential inherits this process setting; token acquisition must not emit CLI telemetry.
        Environment.SetEnvironmentVariable("AZURE_CORE_COLLECT_TELEMETRY", "false", EnvironmentVariableTarget.Process);
        Directory.CreateDirectory(o.ResolvedDataDir);
        Ff = FFmpeg.Locate(o.FfmpegBin, o.FontsDir, AppContext.BaseDirectory);
        Ff.Log = s => _log.LogDebug("{Cmd}", s);
        Audio = new AudioLibrary(Ff, Path.Combine(o.ResolvedDataDir, "audio"));
        Faces = new FaceService(Ff, o.FaceModel ?? Path.Combine(FindUp(Path.Combine("tools", "models")) ?? "", "ultraface.onnx"));
        UpscaleModel = o.UpscaleModel ?? Path.Combine(FindUp(Path.Combine("tools", "models")) ?? "", SuperResolution.ModelFile);
        AudioRepairer = o.AudioRepair.Enabled ? new VideoCreator.Audio.PythonAudioRepairer(Ff, o.AudioRepair, Path.Combine(o.ResolvedDataDir, "audio-repair"), FindUp("audio-repair"), s => _log.LogInformation("{Msg}", s)) : null;
        Store = new Store(Path.Combine(o.ResolvedDataDir, "videocreator.db"));
        AudioHealthCheck = new AudioHealthWorker(this, _log);
        var presetsDir = o.PresetsDir ?? FindUp("presets") ?? throw new DirectoryNotFoundException("presets folder not found");
        Presets = PresetStore.LoadDirectory(presetsDir).ToDictionary(p => p.Id);
        AiSettings = new AiSettingsStore(Path.Combine(o.ResolvedDataDir, "ai-settings.json"), AiSettingsStore.DefaultProtector());
        var saved = AiSettings.Load().Provider;
        LlmProvider = o.LocalOnly ? "none" : saved is "azure-openai" or "copilot" or "none" ? saved : o.Llm.Provider;
    }

    internal static string? FindUp(string name, string? baseDirectory = null)
    {
        for (var d = new DirectoryInfo(baseDirectory ?? AppContext.BaseDirectory); d != null; d = d.Parent)
            if (Directory.Exists(Path.Combine(d.FullName, name))) return Path.Combine(d.FullName, name);
        return null;
    }

    public void SetLlmProvider(string provider)
    {
        if (LocalOnly && provider != "none") throw new InvalidOperationException("LLM不使用モードでは選定用の AI（LLM）を使えません。字幕のための音声は ASR に送信します");
        if (provider is not ("azure-openai" or "copilot" or "none")) throw new ArgumentException("provider must be azure-openai | copilot | none");
        if (provider == "azure-openai" && Foundry == null) throw new InvalidOperationException("Microsoft Foundry の接続が設定されていません。設定の「AI の接続」で Microsoft Foundry を入力し、接続テストをして保存してください");
        if (provider == "copilot" && CopilotCli == null) throw new InvalidOperationException("GitHub Copilot CLI が見つかりません。winget install GitHub.Copilot でインストールしてください");
        LlmProvider = provider;
        AiSettings.Update(s => s with { Provider = provider });
    }

    public void SaveFoundry(FoundryConnection c, DateTimeOffset testedAt)
    {
        var keep = AiSettings.Load().Foundry;
        // switching to Entra ID deletes the stored key; an empty key field keeps the stored one
        var key = c.UsesKey ? (string.IsNullOrWhiteSpace(c.ApiKey) ? keep?.ApiKeyProtected : AiSettings.Protect(c.ApiKey)) : null;
        AiSettings.Update(s => s with { Foundry = new SavedFoundry(c.Endpoint, c.Deployment, c.EmbeddingDeployment, c.Auth, c.TenantId, key, testedAt, c.ImageDeployment) });
    }

    public void SaveCopilot(CopilotConnection c, string? login, DateTimeOffset testedAt)
    {
        var keep = AiSettings.Load().Copilot;
        var token = c.Auth == "token" ? (string.IsNullOrWhiteSpace(c.GitHubToken) ? keep?.TokenProtected : AiSettings.Protect(c.GitHubToken)) : null;
        AiSettings.Update(s => s with { Copilot = new SavedCopilot(c.Auth, token, c.Model, c.ReasoningEffort, c.ContextTier, login, testedAt) });
    }

    public IHighlightSelector FoundrySelector(FoundryConnection c, TimeSpan? timeout = null) =>
        new AzureOpenAISelector(FoundryEndpoint.Normalize(c.Endpoint), c.Deployment.Trim(), FoundryAuth.Policy(c, Credential), timeout, _http);

    public ITextEmbedder FoundryEmbedder(FoundryConnection c, TimeSpan? timeout = null) =>
        new AzureOpenAIEmbedder(FoundryEndpoint.Normalize(c.Endpoint), c.EmbeddingDeployment!.Trim(), FoundryAuth.Policy(c, Credential), timeout, _http);

    public string SpeechModel()
    {
        var model = _o.Asr.Model?.Trim();
        return string.IsNullOrEmpty(model) || model.Equals("standard", StringComparison.OrdinalIgnoreCase) ? "standard" : model;
    }

    public AzureFastTranscriber SpeechTranscriber(SpeechConnection c, string language) => c.UsesKey
        ? new AzureFastTranscriber(new Uri(c.Endpoint), c.ApiKey ?? throw new InvalidOperationException("Saved Foundry API key cannot be read. Enter it again in Settings."),         _http, language, SpeechModel())
                : new AzureFastTranscriber(new Uri(c.Endpoint), Credential(c.TenantId), _http, language, SpeechModel());

    public ITranscriber? Asr => AsrForLanguage(_o.Asr.Locale);

    // An unreadable saved key must fail the job, not silently turn speech recognition off.
    public ITranscriber? AsrForLanguage(string language) => Speech is not { } speech ? null
        : speech.UsesKey && speech.ApiKey == null ? new UnreadableKeyTranscriber() : SpeechTranscriber(speech, language);

    sealed class UnreadableKeyTranscriber : ITranscriber
    {
        public const string Message = "保存した Microsoft Foundry の API キーをこの Windows ユーザーでは読めません。設定画面でキーを入力し直してください";
        public string Name => AzureFastTranscriber.StandardName;
        public Task<VideoCreator.Models.Transcript> TranscribeAsync(string audioFile, double duration, IReadOnlyList<string> phrases, int maxSpeakers, CancellationToken ct) =>
            throw new AsrException(Message, transient: false);
    }

    public string? CopilotCli => _o.Llm.CopilotCliPath ?? CopilotSelector.FindInstalledCli();

    static string Origin(Uri endpoint) => new UriBuilder(endpoint) { UserName = "", Password = "", Path = "", Query = "", Fragment = "" }
        .Uri.GetLeftPart(UriPartial.Authority);

    public object Transmission
    {
        get
        {
            var speech = Speech;
            return new
            {
                llm_disabled = LlmProvider == "none",
                asr_endpoint = speech != null && Uri.TryCreate(speech.Endpoint, UriKind.Absolute, out var endpoint) ? Origin(endpoint) : null,
                authentication = speech == null ? null : speech.UsesKey ? "API key" : "Microsoft Entra ID（Azure Identity の認証先。音声・書き起こしは送りません）",
                llm_destination = LlmDestination,
            };
        }
    }

    public string? LlmDestination => LlmProvider switch
    {
        "azure-openai" when Foundry is { } f && TryEndpoint(f) is { } llmEndpoint => Origin(llmEndpoint),
        "copilot" => "GitHub Copilot",
        _ => null,
    };

    static Uri? TryEndpoint(FoundryConnection f) { try { return FoundryEndpoint.Normalize(f.Endpoint); } catch (ArgumentException) { return null; } }

    /// <summary>Null when the provider is off or its stored connection cannot be used (e.g. a key saved by another Windows user).</summary>
    public IHighlightSelector? Llm => LlmProvider switch
    {
        "azure-openai" when Foundry is { } f && TryEndpoint(f) != null && (!f.UsesKey || f.ApiKey != null) => FoundrySelector(f),
        "copilot" when CopilotCli != null && (Copilot is var c && (c.Auth != "token" || c.GitHubToken != null)) => new CopilotSelector(CopilotCli, CopilotWorkDir, Copilot),
        _ => null,
    };

    /// <summary>Meaning-level topic detection; same Microsoft Foundry resource as the chat model, so nothing new leaves the machine's configured destination.</summary>
    public ITextEmbedder? Embedder => LlmProvider == "azure-openai" && Foundry is { } f && TryEndpoint(f) != null && !string.IsNullOrWhiteSpace(f.EmbeddingDeployment) && (!f.UsesKey || f.ApiKey != null)
        ? FoundryEmbedder(f) : null;

    /// <summary>Writes chapter recaps: <see cref="LlmOptions.RecapDeployment"/> (e.g. Model Router) on the same Foundry resource, else the main chat model.</summary>
    public IHighlightSelector? RecapLlm => LlmProvider == "azure-openai" && !string.IsNullOrWhiteSpace(_o.Llm.RecapDeployment) && Foundry is { } f && TryEndpoint(f) != null && (!f.UsesKey || f.ApiKey != null)
        ? FoundrySelector(f with { Deployment = _o.Llm.RecapDeployment.Trim() }) : Llm;

    /// <summary>Microsoft Decision on the same Foundry resource; checks that each recap is supported by its chapter's speech. Null = not configured.</summary>
    public IDecisionScorer? Decision => LlmProvider == "azure-openai" && !string.IsNullOrWhiteSpace(_o.Llm.DecisionDeployment) && Foundry is { } f && TryEndpoint(f) is { } endpoint && (!f.UsesKey || f.ApiKey != null)
        ? new FoundryDecisionScorer(endpoint, _o.Llm.DecisionDeployment.Trim(), f, Credential, _http, TimeSpan.FromSeconds(60)) : null;

    /// <summary>Free bytes on the drive of a folder (tests replace it to simulate a full drive).</summary>
    internal Func<string, long?> FreeSpace { get; set; } = DiskSpace.Free;

    /// <summary>The E-DISK-SPACE message when the drive of <paramref name="folder"/> has less than <paramref name="need"/> bytes free; null when it fits or cannot be measured.</summary>
    public string? DiskShortage(string folder, long need) =>
        FreeSpace(folder) is long free && free < need
            ? $"ディスクの空き容量が足りません（必要な空き容量の目安 {DiskSpace.Size(need)}・現在の空き {DiskSpace.Size(free)}）。不要なファイルを削除するか、設定で保存先を変更してください"
            : null;

    public string? ImageConfigurationError(bool enabled, string? deployment)
    {
        if (!enabled) return null;
        if (LocalOnly) return "LLM不使用モードでは画像生成を使えません";
        var f = Foundry;
        if (f is null || TryEndpoint(f) == null) return "設定の「AI の接続」で Microsoft Foundry を設定してください（画像生成はこの接続を使用します）";
        var resolved = !string.IsNullOrWhiteSpace(f.ImageDeployment) ? f.ImageDeployment.Trim() : deployment?.Trim();
        if (string.IsNullOrWhiteSpace(resolved)) return "設定画面の Microsoft Foundry に画像モデルのデプロイ名を設定してください";
        if (f.UsesKey && string.IsNullOrWhiteSpace(f.ApiKey)) return "保存した Foundry API キーを読めません。設定画面で入力し直してください";
        return null;
    }

    IImageGenerator ImageGenerator(string deployment)
    {
        if (ImageConfigurationError(true, deployment) is { } error) throw new PipelineException("E-IMAGE-CONFIG", error);
        var f = Foundry!;
        var resolved = !string.IsNullOrWhiteSpace(f.ImageDeployment) ? f.ImageDeployment.Trim() : deployment.Trim();
        return new FoundryImageGenerator(FoundryEndpoint.Normalize(f.Endpoint), resolved, FoundryAuth.Policy(f, Credential), _http);
    }

    public PipelineRunner CreateRunner() => new(new PipelineServices
    {
        Ff = Ff, Store = Store, Presets = Presets, DataDir = _o.ResolvedDataDir, Asr = Asr, AsrForLanguage = AsrForLanguage, Llm = Llm, Embedder = Embedder, Dictionary = _o.Dictionary, SelectionCharBudget = _o.Llm.SingleCallCharBudget,
        SeriesPreviewConcurrency = _o.SeriesPreviewConcurrency, RenderSlots = _renderSlots,
        RecapLlm = RecapLlm, Decision = Decision,
        Log = s => _log.LogInformation("{Msg}", s), Audio = Audio, Faces = Faces, UpscaleModel = UpscaleModel, AudioRepairer = AudioRepairer, BalanceChannels = _o.AudioRepair.BalanceChannels, ImageGenerator = ImageGenerator,
        ResolveImageDeployment = legacy => !string.IsNullOrWhiteSpace(Foundry?.ImageDeployment) ? Foundry.ImageDeployment.Trim() : legacy,
    });

    /// <summary>Called by the DI container after the host stops: closes the pooled SQLite connections so videocreator.db is released.</summary>
    public void Dispose()
    {
        Store.Dispose();
        _renderSlots?.Dispose();
    }
}

