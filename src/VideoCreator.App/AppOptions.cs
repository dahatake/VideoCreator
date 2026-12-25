namespace VideoCreator.App;

public sealed class AppOptions
{
    public const string Section = "VideoCreator";
    public int Port { get; set; } = 8765;
    /// <summary>When <see cref="Port"/> is taken by another program, listen on a free loopback port instead (a second VideoCreator on the same DataDir is stopped by <see cref="SingleInstance"/> first).</summary>
    public bool AllowPortFallback { get; set; } = true;
    public string? DataDir { get; set; }
    public string? ProjectsDir { get; set; }
    public string? FfmpegBin { get; set; }
    public string? FontsDir { get; set; }
    public string? PresetsDir { get; set; }
    public bool OpenBrowser { get; set; } = true;
    /// <summary>Experimental series preview scheduling after the first episode: 1 = sequential (default), 2 = concurrent.</summary>
    public int SeriesPreviewConcurrency { get; set; } = 1;
    /// <summary>Final exports rendered side by side (1–4). A generation job still runs on its own.</summary>
    public int ExportConcurrency { get; set; } = 2;
    /// <summary>US-11 / NFR-SEC-04 (v1.1): no LLM calls. Speech-to-text (Azure Speech: MAI-Transcribe-2.5 or the standard model) is still used because captions are mandatory.</summary>
    public bool LocalOnly { get; set; }
    public string? FaceModel { get; set; }
    /// <summary>Real-ESRGAN animevideov3 ONNX used to upscale small opening/closing videos (default tools/models/realesr-animevideov3.onnx).</summary>
    public string? UpscaleModel { get; set; }
    /// <summary>Damaged sound (periodic distortion, clipping, gaps) is found when a file is registered and repaired when a video is generated.</summary>
    public VideoCreator.Audio.AudioRepairOptions AudioRepair { get; set; } = new();
    public AsrOptions Asr { get; set; } = new();
    public LlmOptions Llm { get; set; } = new();
    public List<string> Dictionary { get; set; } = [];

    public string ResolvedDataDir => string.IsNullOrWhiteSpace(DataDir)
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VideoCreator") : DataDir;
    public string ResolvedProjectsDir => string.IsNullOrWhiteSpace(ProjectsDir)
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "VideoCreator") : ProjectsDir;
}

public sealed class AsrOptions
{
    public string Provider { get; set; } = "azure";   // azure | none. The Speech endpoint and sign-in are those of the Microsoft Foundry connection.
    /// <summary>Verification fixtures only (e.g. a loopback port so no audio can leave the machine). Empty = the Microsoft Foundry resource, which is what every real setup uses.</summary>
    public string Endpoint { get; set; } = "";
    public string Locale { get; set; } = "ja-JP";
    /// <summary>Speech model: MAI-Transcribe-2.5 (or MAI-Transcribe-2; Microsoft Foundry, more accurate in spike 24) or "standard". Regions without MAI fall back to standard.</summary>
    public string Model { get; set; } = VideoCreator.Asr.AzureFastTranscriber.MaiModel;
}

public sealed class LlmOptions
{
    public string Provider { get; set; } = "azure-openai";   // azure-openai | copilot | none
    public string Endpoint { get; set; } = "";               // https://<resource>.cognitiveservices.azure.com/openai/v1
    public string Deployment { get; set; } = "gpt-chat-latest";
    /// <summary>Embedding deployment used to find where the subject changes (series split). Empty = vocabulary-only detection.</summary>
    public string EmbeddingDeployment { get; set; } = "text-embedding-3-large";
    /// <summary>Optional Microsoft Foundry image deployment used to create the Viva Engage banner.</summary>
    public string ImageDeployment { get; set; } = "";
    /// <summary>Chat deployment that writes chapter recaps (「ここまでのまとめ」), e.g. "model-router". Empty = the main <see cref="Deployment"/>. Microsoft Foundry only.</summary>
    public string RecapDeployment { get; set; } = "";
    /// <summary>Microsoft Decision deployment that checks each recap against the chapter's speech (e.g. "decision-1.1"). Empty = no automatic check. Microsoft Foundry only.</summary>
    public string DecisionDeployment { get; set; } = "";
    public string? TenantId { get; set; }
    public string? CopilotCliPath { get; set; }
    public string? CopilotModel { get; set; }
    public int SingleCallCharBudget { get; set; } = VideoCreator.Selection.SelectionService.DefaultCharBudget;
}

