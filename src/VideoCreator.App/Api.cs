using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using VideoCreator.Asr;
using VideoCreator.Media;
using VideoCreator.Models;
using VideoCreator.Pipeline;
using VideoCreator.Planning;
using VideoCreator.Qa;
using VideoCreator.Storage;

namespace VideoCreator.App;

public static class Api
{
    public sealed record CreateProject(string? Name, string Language = "ja-JP", string? DefaultName = null);
    public sealed record RenameProject(string? Name, string? Language = null);
    public sealed record PutProjectProperNouns(List<ProjectProperNoun?>? ProperNouns);
    public sealed record AddEditPlanProperNoun(string? Target, string? DisplayText);
    public sealed record AddAsset(string Path, bool? MeetingRecording = null);
    public sealed record ConfirmRights(string AssetId, bool Confirmed);
    public sealed record StartJob(List<string> PresetIds, string? Instruction, JobOptions? Options = null, string? DerivedFromJobId = null);
    public sealed record PatchAsset(AssetRole? Role, int? Speaker, double? SyncOffset, bool? ClearSpeaker, List<Interval>? PipScenes = null, bool? AudioRef = null,
        bool? MeetingRecording = null, bool? KeepParticipants = null);
    /// <summary>A person's region in fractions of the registered video's displayed frame.</summary>
    public sealed record SpeakerSceneRegion(double X, double Y, double Width, double Height);
    /// <summary>Suggested regions from left to right, or an empty list when no faces were detected.</summary>
    public sealed record SpeakerRegionsResponse(List<SpeakerSceneRegion> Regions);
    /// <summary>Regions and per-person duration to use when suggesting a source scene.</summary>
    public sealed record FindSpeakerSceneRequest(double Duration, List<SpeakerSceneRegion?>? Regions);
    /// <summary>A sampled scene start, or null when no suitable scene was detected.</summary>
    public sealed record FindSpeakerSceneResponse(
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)] double? Time);
    /// <summary>Per-person duration and the start the editor is looking at (kept when everyone is visible there).</summary>
    public sealed record DetectSpeakerPeopleRequest(double Duration, double? Time);
    /// <summary>People found in the video, left to right, at <see cref="Time"/> (null when nobody was found); <see cref="Cast"/> counts everyone seen in the samples.</summary>
    public sealed record DetectSpeakerPeopleResponse(
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)] double? Time,
        List<SpeakerSceneRegion> People, int Cast, int Samples);
    public sealed record Regenerate(string? Instruction, List<string>? ExcludeCandidateIds);
    public sealed record PatchPlan(List<PlanOp> Ops);
    /// <summary>A BGM file that could not be added (the others in the same upload still are).</summary>
    public sealed record SkippedBgm(string Name, string Reason);
    public const int MaxBgmPerUpload = 20;
    /// <summary>「Copilotで自動修復」: the checks to repair (null/empty = every repairable warn/fail).</summary>
    public sealed record QaRepairRequest(List<string>? CheckIds);
    /// <summary>「Copilotで最適化」: one section of the review screen (telops, scenes, chapters, names, sfx, demo) or "all".</summary>
    public sealed record OptimizeRequest(string? Section);
    public sealed record SuggestRequest(string? Instruction);
    /// <summary>A check and the result hash observed by the reviewer.</summary>
    public sealed record QaApprovalTarget(string CheckId, string ResultHash);
    /// <summary>Review selected checks; ApproveAll also approves content and refreshes an existing candidate approval.</summary>
    public sealed record QaApprovalRequest(string? PlanHash, List<QaApprovalTarget>? Checks, bool Approved, bool ApproveAll = false);
    /// <summary>Plan as it was before an auto-repair; undo restores it only while the plan is still exactly the repaired one.</summary>
    public sealed record QaRepairSnapshot(string Id, string EditplanId, EditPlan Before, string AfterHash, DateTimeOffset At);
    public sealed record Settings(string LlmProvider);
    /// <summary>Template for the names of newly queued MP4 exports.</summary>
    public sealed record UpdateExportFileNameRequest(string? Template);
    /// <summary>Saved template, initial template, and a sample file name.</summary>
    public sealed record ExportFileNameResponse(string Template, string DefaultTemplate, string Example, int MaxLength);
    internal const string ExportFileNameSetting = "export_file_name";
    internal static string SavedExportFileName(Store store) =>
        store.Get<UpdateExportFileNameRequest>(Kinds.Setting, ExportFileNameSetting)?.Template ?? ExportFileName.Default;
    static ExportFileNameResponse ExportFileNameView(string template) =>
        new(template, ExportFileName.Default, ExportFileName.Example(template), ExportFileName.MaxLength);
    public sealed record WordEdit(string WordId, string Text);
    public sealed record PatchTranscript(List<WordEdit> Edits);
    public sealed record PutBrandKit(List<string>? Paths, bool RightsConfirmed, double? CardSec, bool? Upscale = null);
    /// <summary>Initial directory for the Windows folder selection dialog.</summary>
    public sealed record PickFolderRequest(string? InitialPath, string? Title = null);
    /// <summary>Selected absolute directory, or an explicit null when the user cancels.</summary>
    public sealed record PickFolderResponse(
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)] string? Path);
    /// <summary>Source — a project video (<c>asset_id</c>) or registered opening / closing video (<c>brand_path</c>), exactly one — target count (2–6), and whether to replace existing generated images.</summary>
    public sealed record GenerateSceneCardsRequest(string? AssetId, int Count = 4, string? BrandPath = null, bool Replace = false);
    /// <summary>作る (true) / 作らない (false) for this project's video-extracted scene-card images.</summary>
    public sealed record SceneCardSettingsRequest(bool Make);
    /// <summary>Approve (true) or withdraw the approval of (false) a candidate as it is now.</summary>
    public sealed record ApproveCandidateRequest(bool Approved);
    /// <summary>New projects folder and whether to move everything in the current one there (true) or leave it (false).</summary>
    public sealed record ChangeProjectsDirRequest(string? Path, bool Move);
    public sealed record BackgroundSettingsRequest(bool Autostart);

    static object BackgroundView(Runtime rt, AutoStartState a) => new
    {
        autostart = new { supported = a.Supported, enabled = a.Enabled, blocked = a.Blocked },
        log_dir = FileLogProvider.LogDirectory(rt.Options.ResolvedDataDir),
    };
    /// <summary>Current projects folder; <c>source</c> = default | config | app (chosen in the settings screen).</summary>
    public sealed record ProjectsDirResponse(string Path, string Source, string ConfiguredPath, int Projects, MoveProgress Progress);
    /// <summary>One selected project snapshot and the user's explicit merge / overwrite choice.</summary>
    public sealed record ImportProjectSnapshot(string? Folder, string? Mode);
    /// <summary>Approved candidates of one job to export, in any order (exported in rank / part order).</summary>
    /// <summary><c>PatternNames</c>: preset id → the pattern name the UI shows in its current language; it names the export folder (else the preset's name).</summary>
    public sealed record BatchExportRequest(List<string>? CandidateIds, Dictionary<string, string>? PatternNames = null);
    public sealed record ExportRequest(string? PatternName = null);
    /// <summary>One started export of a batch: poll <c>/api/renders/{render_id}</c>.</summary>
    public sealed record BatchExportItem(string CandidateId, string RenderId);
    /// <summary>The exports started by a batch request.</summary>
    public sealed record BatchExportResponse(List<BatchExportItem> Exports);
    /// <summary>Why one candidate of a refused batch cannot be exported. <c>code</c> is what <c>/editplans/{id}/render</c> would return for it;
    /// <c>detail</c> is the failed hard QA checks (<c>E-QA-HARDFAIL</c>) or the running export (<c>E-EXPORT-BUSY</c>).</summary>
    public sealed record BatchExportProblem(string CandidateId, string Name, string Code, string Reason, object? Detail = null)
    {
        /// <summary>Order of the single-export checks: a refused batch answers with the first code that any candidate hit.</summary>
        public static readonly (string Code, int Status)[] Precedence =
            [("E-NOT-FOUND", 404), ("E-JOB-NOT-READY", 409), ("E-NOT-APPROVED", 409), ("E-PLAN-STALE", 409), ("E-IMAGE-CONFIG", 422), ("E-QA-HARDFAIL", 422), ("E-EXPORT-BUSY", 409)];
    }

    /// <summary>Approval as shown in the UI: <c>stale</c> = approved, but the plan was edited afterwards.</summary>
    /// <param name="planHash">The current plan's <see cref="EditPlanFingerprint"/>; null when the plan is gone.</param>
    static object? ApprovalView(Candidate c, string? planHash) => c.Approval is not { } a ? null : new
    {
        a.At, a.By, Stale = planHash == null || planHash != a.PlanHash,
    };

    static bool Stale(Runtime rt, Render r) => RenderValidity.IsStale(r, PlanHash(rt, r.EditplanId));

    /// <summary>The stored plan's <see cref="EditPlanFingerprint"/> (null when it is gone), computed once per version of the plan.</summary>
    static string? PlanHash(Runtime rt, string editPlanId) =>
        rt.Store.Derived(Kinds.EditPlan, editPlanId, "fingerprint", json => EditPlanFingerprint.Of(Json.Deserialize<EditPlan>(json)));
    static IResult StaleError() => Error(409, "E-PLAN-STALE", "編集計画が変更されたため承認・QA・書き出し結果は失効しました。内容を確認して再承認してください");

    static IResult Busy(BackgroundWork.BusyException ex) =>
        Error(409, "E-BUSY", $"「{ex.Item.Label}」を実行中です。終わってから、もう一度お試しください", new { kind = ex.Item.Kind });

    /// <summary>
    /// Runs <paramref name="work"/> on the app's lifetime (see <see cref="BackgroundWork"/>); the request only waits for it, so closing the
    /// page does not stop it. With <paramref name="join"/> a repeated request gets the running work's result, otherwise E-BUSY.
    /// </summary>
    static async Task<IResult> Detach(BackgroundWork bg, string key, string kind, string label, string? projectId, CancellationToken ct, Func<CancellationToken, Task<IResult>> work, bool join = false)
    {
        try { return await bg.Run(key, kind, label, projectId, work, join).WaitAsync(ct); }
        catch (BackgroundWork.BusyException ex) { return Busy(ex); }
    }

    /// <summary>AI edits of one plan run one at a time.</summary>
    static Task<IResult> PlanEdit(BackgroundWork bg, EditPlan plan, string kind, string label, CancellationToken ct, Func<CancellationToken, Task<IResult>> work) =>
        Detach(bg, $"plan-edit:{plan.EditplanId}", kind, label, plan.ProjectId, ct, work);

    /// <summary>Saves an auto-repair / optimisation if the plan is still the one it started from, with an undo snapshot.</summary>
    static IResult SaveRepair(Runtime rt, JobQueue q, EditPlan plan, QaRepairResult res, Func<EditPlan, EditPlan, object> planView) => rt.Store.Atomic<IResult>(() =>
    {
        var id = plan.EditplanId;
        if (q.ActiveExport(id) != null || rt.Store.Get<EditPlan>(Kinds.EditPlan, id) is not { } current
            || EditPlanFingerprint.Of(current) != EditPlanFingerprint.Of(plan)) return StaleError();
        string? repairId = null;
        if (res.Changes.Count > 0)
        {
            rt.Store.Put(Kinds.EditPlan, id, plan.ProjectId, res.Plan);
            repairId = "qr_" + Guid.NewGuid().ToString("N")[..12];
            rt.Store.Put(Kinds.QaRepair, repairId, id, new QaRepairSnapshot(repairId, id, plan, EditPlanFingerprint.Of(res.Plan), DateTimeOffset.Now));
        }
        // nothing changed: only the record of what could not be fixed (outside the fingerprint) is kept, so 自動チェック stops offering it
        else if (res.Plan.RepairLeft != plan.RepairLeft) rt.Store.Put(Kinds.EditPlan, id, plan.ProjectId, res.Plan);
        var view = planView(plan, res.Plan);
        return Results.Json(new { repair = new { repair_id = repairId, changes = res.Changes, skipped = res.Skipped, llm = res.Llm,
            llm_destination = rt.LlmDestination, fixed_count = res.Changes.Count }, result = view }, Json.Options);
    });

    static ProjectWorkflowState ResolveWorkflowState(Runtime rt, JobQueue q, Project project, List<Job> jobs)
    {
        var saved = project.WorkflowState;
        if (saved != null)
        {
            if (saved.Step is "project" or "settings" && saved.JobId == null && saved.EditPlanId == null && saved.RenderId == null)
                return saved;
            if (saved.Step is "job" or "candidates" or "exports" && saved.JobId is string jobId
                && rt.Store.Get<Job>(Kinds.Job, jobId) is { ProjectId: var jobProject } job && jobProject == project.Id)
            {
                if (saved.Step == "job" || CanOpenReview(job))
                    return saved;
                return saved with { Step = "job", EditPlanId = null, RenderId = null };
            }
            if (saved.Step == "review" && saved.EditPlanId is string planId
                && rt.Store.Get<EditPlan>(Kinds.EditPlan, planId) is { } review && review.ProjectId == project.Id && CanReviewPlan(rt, review))
                return saved;
            if (saved.Step == "render" && saved.RenderId is string renderId)
            {
                var render = rt.Store.Get<Render>(Kinds.Render, renderId);
                var export = q.Exports.TryGetValue(renderId, out var currentExport) ? currentExport : null;
                var editPlanId = render?.EditplanId ?? export?.EditplanId ?? saved.EditPlanId;
                var plan = editPlanId == null ? null : rt.Store.Get<EditPlan>(Kinds.EditPlan, editPlanId);
                if (plan?.ProjectId == project.Id)
                    return render != null && File.Exists(render.Path) && !RenderValidity.IsStale(render, plan)
                        ? saved with { EditPlanId = editPlanId }
                        : new ProjectWorkflowState { Step = "review", EditPlanId = editPlanId };
            }
        }

        var resumeJob = jobs.FirstOrDefault(j => j.Status is not (JobStatus.Failed or JobStatus.Cancelled));
        return resumeJob == null
            ? new ProjectWorkflowState { Step = "project" }
            : new ProjectWorkflowState
            {
                Step = CanOpenReview(resumeJob) ? "candidates" : "job",
                JobId = resumeJob.Id,
            };
    }

    /// <summary>
    /// The kit plus which variant a portrait (1080x1920: opening / closing) and a landscape (1920x1080: opening_landscape / closing_landscape)
    /// output would use, how much it is upscaled at render time, and the registration-time upscale (judged against the canvas of the file's own shape, as BrandKitWorker does).
    /// </summary>
    static object BrandKitView(BrandKit? kit, List<string> problems, BrandKitWorker worker)
    {
        object? Pick(string kind, Canvas canvas) => kit == null ? null : Planning.BrandKitService.Pick(kit.Files, kind, canvas) is { } f
            ? new
            {
                f.Path, f.Width, f.Height, f.Duration, f.HasAudio, Lufs = double.IsNaN(f.Lufs) ? (double?)null : Math.Round(f.Lufs, 1),
                Upscale = Math.Round(Planning.BrandKitService.Upscale(f.Width, f.Height, canvas), 2), f.Enhancement,
                Needs = Planning.BrandKitEnhancer.Needs(f, Canvas.For(f.Width, f.Height)),
            } : null;
        Canvas portrait = new(), landscape = Canvas.Landscape();
        return new
        {
            Registered = kit != null, Kit = kit, Problems = problems,
            Opening = Pick("opening", portrait), Closing = Pick("closing", portrait),
            OpeningLandscape = Pick("opening", landscape), ClosingLandscape = Pick("closing", landscape), CardImages = kit?.Files.Count(f => f.Kind == "card") ?? 0,
            Enhance = worker.Current,
        };
    }

    static bool CanOpenReview(Job job) => job.Status is JobStatus.Ready or JobStatus.Done || job.FirstPreviewId != null;

    static bool InRoster(Job? job, Candidate c) => job == null || job.CandidateIds.Count == 0 || job.CandidateIds.Contains(c.Id);

    static bool CanReview(Job? job, Candidate? c) =>
        job == null || job.Status is JobStatus.Ready or JobStatus.Done ||
        (c is { PreviewRenderId: not null } && InRoster(job, c) && (job.CandidateIds.Count > 1 || job.FirstPreviewId != null));

    static bool CanReviewPlan(Runtime rt, EditPlan plan) =>
        plan.Provenance.JobId is not { } jobId || CanReview(rt.Store.Get<Job>(Kinds.Job, jobId),
            plan.Provenance.CandidateId is { } cid ? rt.Store.Get<Candidate>(Kinds.Candidate, cid) : null);

    const string PreviewNotReadyMessage = "この動画のプレビューが完成してから確認・修正できます";
    static IResult PreviewNotReadyError() => Error(409, "E-JOB-NOT-READY", PreviewNotReadyMessage);

    static IResult Error(int status, string code, string message, object? detail = null) =>
        Results.Json(new { error = new { code, message, detail } }, Json.Options, statusCode: status);

    public static void Map(WebApplication app)
    {
        var api = app.MapGroup("/api");
        BodyTrimApi.Map(api);

        api.MapGet("/health", async (Runtime rt) => Results.Json(new
        {
            version = AppVersion.Version,
            informational_version = AppVersion.InformationalVersion,
            ffmpeg = await rt.Ff.VersionAsync(),
            missing_filters = await rt.Ff.MissingFiltersAsync(),
            asr = rt.Asr?.Name ?? "none",
            asr_model = (rt.Asr as AzureFastTranscriber)?.ExpectedModel,
            llm_provider = rt.LlmProvider,
            llm_model = rt.Llm?.Model,
            copilot_cli = rt.CopilotCli,
            local_only = rt.LocalOnly,
            transmission = rt.Transmission,
            faces_model = rt.Faces.Available,
            bgm_tracks = rt.Audio.Tracks.Count,
            presets = rt.Presets.Count,
        }, Json.Options));

        api.MapGet("/settings", (Runtime rt) => Results.Json(new
        {
            llm_provider = rt.LlmProvider,
            local_only = rt.LocalOnly,
            transmission = rt.Transmission,
            copilot_cli = rt.CopilotCli,
            copilot_model = rt.Copilot.Model,
            azure_deployment = rt.Foundry?.Deployment ?? rt.Options.Llm.Deployment,
            azure_configured = rt.Foundry != null,
            asr_configured = rt.Asr != null,
            asr_model = (rt.Asr as AzureFastTranscriber)?.ExpectedModel,
            foundry = AiConnectionApi.FoundryView(rt),
            speech = AiConnectionApi.SpeechView(rt),
            copilot = AiConnectionApi.CopilotView(rt),
            secret_protection = rt.AiSettings.Protector.Kind,
            export_file_name = ExportFileNameView(SavedExportFileName(rt.Store)),
        }, Json.Options));
        AiConnectionApi.Map(api);
        SettingsDrafts.Map(api);
        api.MapPut("/settings", (Runtime rt, Settings s) =>
        {
            try { rt.SetLlmProvider(s.LlmProvider); return Results.Json(new { llm_provider = rt.LlmProvider }, Json.Options); }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return Error(400, "E-SETTINGS", ex.Message); }
        });
        api.MapPut("/settings/export-file-name", IResult (Runtime rt, UpdateExportFileNameRequest request, CancellationToken ct) =>
        {
            var template = request.Template?.Trim(' ') ?? "";
            if (ExportFileName.Validate(template) is { } error) return Error(400, "E-SETTINGS", error);
            rt.Store.Put(Kinds.Setting, ExportFileNameSetting, null, new UpdateExportFileNameRequest(template));
            return TypedResults.Json(ExportFileNameView(template), Json.Options);
        }).WithSummary("Save the MP4 file name template for new exports").Produces<ExportFileNameResponse>().Produces(400);

        // ---- projects folder: where projects are saved; changing it can move everything in the current folder ----
        api.MapGet("/settings/projects-dir", (Runtime rt, ProjectsLocation loc) => Results.Json(new ProjectsDirResponse(
            loc.Root, loc.Source, rt.Options.ResolvedProjectsDir, rt.Store.List<Project>(Kinds.Project).Count, loc.Progress), Json.Options))
            .WithSummary("Current projects folder, where it comes from (default / config / app) and the progress of a move in flight");
        api.MapPost("/settings/projects-dir/plan", (ProjectsLocation loc, ChangeProjectsDirRequest req) => Results.Json(loc.Plan(req.Path, req.Move), Json.Options))
            .WithSummary("Preview a change of the projects folder (what would move, size, free space, problems); changes nothing");
        api.MapPut("/settings/projects-dir", (Runtime rt, ProjectsLocation loc, BackgroundWork bg, ChangeProjectsDirRequest req, CancellationToken ct) =>
            // a move must never stop half-way because the settings page was closed
            Detach(bg, "projects-dir", "projects-dir", "プロジェクト保存先の変更", null, ct, async stopping =>
        {
            try
            {
                var changed = await loc.ChangeAsync(req.Path, req.Move, stopping);
                SettingsDrafts.Clear(rt.Store, SettingsDrafts.ProjectsDir);
                return Results.Json(changed, Json.Options);
            }
            catch (ProjectsBusyException ex) { return Error(409, "E-PROJECTS-BUSY", ex.Message); }
            catch (ArgumentException ex) { return Error(422, "E-VALIDATION", ex.Message); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                app.Logger.LogWarning(ex, "Changing the projects folder failed");
                return Error(500, "E-PROJECTS-DIR", "保存先を変更できませんでした。フォルダーの権限と空き容量を確認してください");
            }
        })).WithSummary("Change the projects folder; move=true carries every item of the current folder over and re-roots the stored paths");

        // ---- resident app: start at sign-in (Windows, off by default) and where the log is ----
        api.MapGet("/settings/background", (Runtime rt, AutoStart auto) => Results.Json(BackgroundView(rt, auto.Get()), Json.Options))
            .WithSummary("Whether VideoCreator starts at Windows sign-in (supported / enabled / turned off in Task Manager) and the log folder");
        api.MapPut("/settings/background", (Runtime rt, AutoStart auto, IHostEnvironment env, AppOptions options, BackgroundSettingsRequest req) =>
        {
            if (!auto.Get().Supported) return Error(422, "E-UNSUPPORTED", "サインイン時の起動は Windows でのみ設定できます");
            try { return Results.Json(BackgroundView(rt, auto.Set(req.Autostart, LaunchArgs.Command(env.ContentRootPath, options.DataDir))), Json.Options); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
                app.Logger.LogWarning(ex, "Changing the start at sign-in failed");
                return Error(500, "E-AUTOSTART", "サインイン時の起動を変更できませんでした");
            }
        }).WithSummary("Turn the start at Windows sign-in on or off (per user, no administrator rights; it starts in the notification area without opening the browser)");

        api.MapPost("/projects/restore", (ProjectSnapshots snapshots) => Results.Json(snapshots.Restore(), Json.Options))
            .WithSummary("Bring back the projects saved in the projects folder (their .videocreator snapshots) that this device does not know yet; known projects are left as they are");

        api.MapPost("/projects/scan", (ProjectSnapshots snapshots) => Results.Json(snapshots.Scan(), Json.Options))
            .WithSummary("List project snapshots in the configured projects folder without importing them");

        api.MapPost("/projects/import", (ProjectSnapshots snapshots, JobQueue q, SceneCardService cards, ImportProjectSnapshot req) =>
            // snapshot gate first, then the store lock: the order Flush uses, so an import never deadlocks against a background save
            snapshots.Exclusive<IResult>(() =>
        {
            if (string.IsNullOrWhiteSpace(req.Folder) || string.IsNullOrWhiteSpace(req.Mode)) return Error(422, "E-VALIDATION", "プロジェクトと読み込み方法を選んでください");
            if (!q.IsIdle || cards.AnyBusy) return Error(409, "E-PROJECTS-BUSY", "生成・書き出し・プレビュー・カード画像の作成が終わってから読み込んでください");
            try { return Results.Json(snapshots.ImportLocked(req.Folder, req.Mode), Json.Options); }
            catch (ArgumentException ex) { return Error(422, "E-VALIDATION", ex.Message); }
            catch (InvalidOperationException ex) { return Error(409, "E-PROJECT-SNAPSHOT", ex.Message); }
            catch (System.Text.Json.JsonException) { return Error(422, "E-PROJECT-SNAPSHOT", "プロジェクトの保存情報が壊れているため読み込めません"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                app.Logger.LogWarning(ex, "Importing a project snapshot failed");
                return Error(500, "E-PROJECT-SNAPSHOT", "プロジェクトを読み込めませんでした。保存先フォルダーの権限と空き容量を確認してください");
            }
        })).WithSummary("Import one selected project snapshot using add, merge, or overwrite");

        api.MapGet("/presets", (Runtime rt) => Results.Json(rt.Presets.Values.OrderBy(p => int.Parse(p.Id[1..])), Json.Options));

        // ---- projects ----
        api.MapPost("/projects", (Runtime rt, ProjectsLocation loc, CreateProject req) =>
        {
            if (!VideoLanguages.IsSupported(req.Language)) return Error(422, "E-VALIDATION", "language must be ja-JP | en-US | zh-CN | ko-KR");
            var id = "p_" + Guid.NewGuid().ToString("N")[..10];
            string name;
            if (string.IsNullOrWhiteSpace(req.Name))
            {
                // left empty: the default name (in the UI's language), numbered like "New project (2)" when its folder is taken
                if (ValidateProjectName(string.IsNullOrWhiteSpace(req.DefaultName) ? "新しいプロジェクト" : req.DefaultName, out var stem) is string derr) return Error(422, "E-VALIDATION", derr);
                name = stem;
                for (int n = 2; FolderNameConflict(rt, loc.Root, name, null) is string clash; n++)
                    if (n > 999 || ValidateProjectName($"{stem} ({n})", out name) != null) return Error(409, "E-NAME-IN-USE", clash);
            }
            else
            {
                if (ValidateProjectName(req.Name, out name) is string err) return Error(422, "E-VALIDATION", err);
                if (FolderNameConflict(rt, loc.Root, name, null) is string clash) return Error(409, "E-NAME-IN-USE", clash);
            }
            var dir = Path.Combine(loc.Root, ProjectFolderName(name));
            Directory.CreateDirectory(dir);
            var p = new Project { Id = id, Name = name, Directory = dir, Language = req.Language };
            rt.Store.Put(Kinds.Project, id, null, p);
            return Results.Json(p, Json.Options, statusCode: 201);
        });
        // Like the recent-projects list of a video editor's start-up dialog: newest work first, where to continue, and whether a source file went missing.
        api.MapGet("/projects", (Runtime rt, JobQueue q) => Results.Json(rt.Store.List<Project>(Kinds.Project).Select(p =>
        {
            var assets = rt.Store.Assets(p.Id);
            var jobs = rt.Store.List<Job>(Kinds.Job, p.Id);
            return new
            {
                p.Id, p.Name, p.CreatedAt, p.Directory, p.Language,
                assets = assets.Count,
                offline_assets = assets.Count(a => !File.Exists(a.Path)),
                resume_step = ResolveWorkflowState(rt, q, p, jobs).Step,
                last_job = jobs.FirstOrDefault(),
            };
        }), Json.Options));
        api.MapGet("/projects/{id}", (Runtime rt, JobQueue q, string id) =>
        {
            var p = rt.Store.Get<Project>(Kinds.Project, id);
            if (p == null) return Error(404, "E-NOT-FOUND", "プロジェクトがありません");
            var jobs = rt.Store.List<Job>(Kinds.Job, id);
            var resumeState = ResolveWorkflowState(rt, q, p, jobs);
            return Results.Json(new
            {
                project = p,
                assets = rt.Store.Assets(id),
                rights = rt.Store.List<RightsConfirmation>(Kinds.Rights, id),
                jobs,
                resume_state = resumeState,
                rights_statement = RightsStatement.Text,
            }, Json.Options);
        });
        // The folder is renamed with the project (the name and the folder name always match) and every stored absolute path follows it.
        api.MapPatch("/projects/{id}", (Runtime rt, ProjectsLocation loc, JobQueue q, SceneCardService cards, BackgroundWork bg, string id, RenameProject req) =>
        {
            var p = rt.Store.Get<Project>(Kinds.Project, id);
            if (p == null) return Error(404, "E-NOT-FOUND", "プロジェクトがありません");
            var language = req.Language ?? p.Language;
            if (req.Name == null && req.Language == null) return Error(422, "E-VALIDATION", "name or language is required");
            if (!VideoLanguages.IsSupported(language)) return Error(422, "E-VALIDATION", "language must be ja-JP | en-US | zh-CN | ko-KR");
            if (language != p.Language && q.IsBusy(id)) return Error(409, "E-PROJECT-BUSY", "生成または書き出しの終了後に動画の言語を変更してください");
            if (ValidateProjectName(req.Name ?? p.Name, out var name) is string err) return Error(422, "E-VALIDATION", err);
            var root = loc.KnownRoots.FirstOrDefault(r => ProjectDeletion.OwnsFolder(p, r));
            var folderDiffers = root != null && Directory.Exists(p.Directory)
                && !string.Equals(Path.GetFileName(StorePaths.Normalize(p.Directory)), ProjectFolderName(name), StringComparison.Ordinal);
            var renamed = name != p.Name;
            // anything that may be writing into the folder right now: generation, export, a preview re-render or scene-card images
            bool filesBusy() => q.IsBusy(id) || cards.IsBusy(id) || bg.Any(w => w.ProjectId == id) || q.Previews.Keys.Any(plan => rt.Store.Get<EditPlan>(Kinds.EditPlan, plan)?.ProjectId == id);
            // a new name always moves the folder; otherwise an older "<name>_<id>" folder is brought in line only when that is possible right now
            var moveFolder = folderDiffers && (renamed || (!filesBusy() && FolderNameConflict(rt, root!, name, id) == null));
            if (!renamed && language == p.Language && !moveFolder) return Results.Json(p, Json.Options);
            if (moveFolder)
            {
                if (filesBusy()) return Error(409, "E-PROJECT-BUSY", "生成または書き出しの終了後に名前を変更してください（フォルダー名も変わります）");
                if (FolderNameConflict(rt, root!, name, id) is string clash) return Error(409, "E-NAME-IN-USE", clash);
                var from = p.Directory;
                var to = Path.Combine(root!, ProjectFolderName(name));
                var moved = false;
                try { Directory.Move(from, to); moved = true; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    app.Logger.LogWarning(ex, "Renaming the project folder failed");
                    if (renamed) return Error(500, "E-PROJECT-FOLDER", "プロジェクトのフォルダー名を変更できませんでした。動画を開いているアプリ（プレーヤーやエクスプローラー）を閉じてから、もう一度お試しください");
                }
                if (moved)
                {
                    try { StorePaths.Rewrite(rt.Store, from, to); }
                    catch { Directory.Move(to, from); throw; }
                    p = rt.Store.Get<Project>(Kinds.Project, id) ?? p;
                }
            }
            p = p with { Name = name, Language = language };
            rt.Store.Put(Kinds.Project, id, null, p);
            return Results.Json(p, Json.Options);
        });
        api.MapPut("/projects/{id}/workflow-state", (Runtime rt, JobQueue q, string id, ProjectWorkflowState? state) =>
            rt.Store.Atomic<IResult>(() =>
            {
                var p = rt.Store.Get<Project>(Kinds.Project, id);
                if (p == null) return Error(404, "E-NOT-FOUND", "プロジェクトがありません");
                if (state == null) return Error(422, "E-VALIDATION", "ワークフロー状態がありません");

                ProjectWorkflowState saved;
                switch (state.Step)
                {
                    case "project":
                    case "settings":
                        if (state.JobId != null || state.EditPlanId != null || state.RenderId != null)
                            return Error(422, "E-VALIDATION", "プロジェクト画面にリソースIDは指定できません");
                        saved = state with { UpdatedAt = DateTimeOffset.UtcNow };
                        break;
                    case "job":
                    case "candidates":
                    case "exports":
                    {
                        var job = state.JobId == null ? null : rt.Store.Get<Job>(Kinds.Job, state.JobId);
                        if (job?.ProjectId != id || state.EditPlanId != null || state.RenderId != null)
                            return Error(422, "E-VALIDATION", "このプロジェクトの生成ジョブを指定してください");
                        if (state.Step != "job" && !CanOpenReview(job!))
                            return Error(422, "E-VALIDATION", "プレビューが完成した候補がある生成ジョブだけ候補画面を保存できます");
                        saved = state with { UpdatedAt = DateTimeOffset.UtcNow };
                        break;
                    }
                    case "review":
                    {
                        var plan = state.EditPlanId == null ? null : rt.Store.Get<EditPlan>(Kinds.EditPlan, state.EditPlanId);
                        if (plan?.ProjectId != id || state.JobId != null || state.RenderId != null)
                            return Error(422, "E-VALIDATION", "このプロジェクトの編集計画を指定してください");
                        if (!CanReviewPlan(rt, plan)) return PreviewNotReadyError();
                        saved = state with { UpdatedAt = DateTimeOffset.UtcNow };
                        break;
                    }
                    case "render":
                    {
                        var render = state.RenderId == null ? null : rt.Store.Get<Render>(Kinds.Render, state.RenderId);
                        var export = state.RenderId != null && q.Exports.TryGetValue(state.RenderId, out var currentExport) ? currentExport : null;
                        var editPlanId = render?.EditplanId ?? export?.EditplanId;
                        var plan = editPlanId == null ? null : rt.Store.Get<EditPlan>(Kinds.EditPlan, editPlanId);
                        if (plan?.ProjectId != id || (state.EditPlanId != null && state.EditPlanId != editPlanId) || state.JobId != null)
                            return Error(422, "E-VALIDATION", "このプロジェクトの書き出しを指定してください");
                        saved = state with { EditPlanId = editPlanId, UpdatedAt = DateTimeOffset.UtcNow };
                        break;
                    }
                    default:
                        return Error(422, "E-VALIDATION", "ワークフローの段階が正しくありません");
                }

                rt.Store.Put(Kinds.Project, id, null, p with { WorkflowState = saved });
                return Results.Json(saved, Json.Options);
            }));
        api.MapPut("/projects/{id}/generation-settings", (Runtime rt, string id, ProjectGenerationSettings? settings) =>
            rt.Store.Atomic<IResult>(() =>
            {
                var p = rt.Store.Get<Project>(Kinds.Project, id);
                if (p == null) return Error(404, "E-NOT-FOUND", "プロジェクトがありません");
                if (settings == null || settings.MaskWords == null || string.IsNullOrWhiteSpace(settings.Bgm))
                    return Error(422, "E-VALIDATION", "生成設定の形式が正しくありません");
                if (string.IsNullOrWhiteSpace(settings.PresetId) || !rt.Presets.TryGetValue(settings.PresetId, out var preset) || !preset.Available || preset.Short)
                    return Error(422, "E-VALIDATION", "利用できるパターンを選んでください");
                if (settings.PresetIds is { } savedIds && (savedIds.Distinct().Count() != savedIds.Count ||
                    savedIds.Any(pid => string.IsNullOrWhiteSpace(pid) || !rt.Presets.TryGetValue(pid, out var item) || !item.Available || item.Short)))
                    return Error(422, "E-VALIDATION", "利用できるパターンを選んでください");
                if (settings.Short is not ("off" or "with" or "only"))
                    return Error(422, "E-VALIDATION", "ショート動画は off / with / only のどれかを指定してください");
                if (settings.ShortCount is < 1 or > Selection.SelectionService.MaxShortCount)
                    return Error(422, "E-VALIDATION", $"ショート動画の本数は 1〜{Selection.SelectionService.MaxShortCount} 本で指定してください");
                if (settings.Scope is not ("full" or "balanced" or "economy"))
                    return Error(422, "E-VALIDATION", "絞り込みは full / balanced / economy のどれかを指定してください");
                if (settings.SeriesBy is not ("parts" or "minutes"))
                    return Error(422, "E-VALIDATION", "シリーズの分け方は parts / minutes のどちらかを指定してください");
                if (!Planning.TsukkomiPlacement.Styles.Contains(settings.TsukkomiStyle))
                    return Error(422, "E-VALIDATION", "ツッコミの見せ方は auto / telop / card のどれかを指定してください");
                if (!Canvas.Orientations.Contains(settings.Orientation))
                    return Error(422, "E-VALIDATION", "出力の向きは auto / portrait / landscape のどれかを指定してください");
                if (!Audio.AudioGapCuts.Modes.Contains(settings.AudioGapCut) || settings.AudioGapIds is not { Count: <= 500 })
                    return Error(422, "E-VALIDATION", "録音が途切れていた箇所の扱いは keep / all / selected のどれかを指定してください");
                if (settings.EngageImageDeployment is null || settings.EngageImageDeployment.Length > 200)
                    return Error(422, "E-VALIDATION", "画像デプロイ名は200文字以内で入力してください");
                if (settings.ProgramName is null || settings.ProgramName.Trim().Length > JobOptions.MaxProgramName)
                    return Error(422, "E-VALIDATION", $"番組名は{JobOptions.MaxProgramName}文字以内で入力してください");
                settings = settings with { ProgramName = settings.ProgramName.Trim() };
                var intro = settings.Short == "only" && rt.Presets.Values.Any(candidate => candidate.Short && candidate.Available) && settings.SpeakerIntroduction is { } savedIntro
                    ? savedIntro with { Enabled = false } : settings.SpeakerIntroduction;
                if (Planning.SpeakerIntroductionPlanner.Validate(intro, rt.Store.Assets(id)) is { } speakerError)
                    return Error(422, "E-SPEAKER-INTRO", speakerError);
                p = p with { GenerationSettings = settings };
                rt.Store.Put(Kinds.Project, id, null, p);
                return Results.Json(p.GenerationSettings, Json.Options);
            }));
        api.MapPut("/projects/{id}/proper-nouns", (Runtime rt, string id, PutProjectProperNouns req) =>
        {
            var p = rt.Store.Get<Project>(Kinds.Project, id);
            if (p == null) return Error(404, "E-NOT-FOUND", "プロジェクトがありません");
            if (req.ProperNouns == null || req.ProperNouns.Count > 100)
                return Error(422, "E-VALIDATION", "固有名詞は1プロジェクトあたり100件以内で指定してください");

            var properNouns = new List<ProjectProperNoun>(req.ProperNouns.Count);
            foreach (var item in req.ProperNouns)
            {
                if (item == null) return Error(422, "E-VALIDATION", "空の固有名詞は登録できません");
                var display = NormalizeProperNounText(item.DisplayText);
                var reading = NormalizeProperNounText(item.Reading);
                if (display.Length == 0 || TextLength(display) > 100 || TextLength(reading) > 100 ||
                    display.Any(char.IsControl) || reading.Any(char.IsControl))
                    return Error(422, "E-VALIDATION", "表記は必須、表記と読みはそれぞれ100文字以内で指定してください");
                if (!Enum.IsDefined(item.Type))
                    return Error(422, "E-VALIDATION", "固有名詞の種類が正しくありません");
                if (item.Variants == null || item.Variants.Count > 10)
                    return Error(422, "E-VALIDATION", "音声認識の別表記は1件あたり10個以内で指定してください");

                var variants = item.Variants.Select(NormalizeProperNounText).Where(v => v.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (variants.Any(v => TextLength(v) > 100 || v.Any(char.IsControl)))
                    return Error(422, "E-VALIDATION", "音声認識の別表記はそれぞれ100文字以内で指定してください");
                properNouns.Add(new ProjectProperNoun { DisplayText = display, Reading = reading, Variants = variants, Type = item.Type });
            }
            var phraseCount = rt.Options.Dictionary.Concat(properNouns.SelectMany(n => new[] { n.DisplayText, n.Reading }.Concat(n.Variants)))
                .Where(text => text.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            if (phraseCount > 500) return Error(422, "E-VALIDATION", "共有辞書を含む音声認識フレーズは500件以内にしてください");

            p = p with { ProperNouns = properNouns };
            rt.Store.Put(Kinds.Project, id, null, p);
            return Results.Json(p, Json.Options);
        });
        api.MapPost("/editplans/{id}/proper-nouns", (Runtime rt, JobQueue q, string id, AddEditPlanProperNoun req) =>
            rt.Store.Atomic<IResult>(() =>
            {
                var plan = rt.Store.Get<EditPlan>(Kinds.EditPlan, id);
                if (plan == null) return Error(404, "E-NOT-FOUND", "編集計画がありません");
                if (!CanReviewPlan(rt, plan)) return PreviewNotReadyError();
                if (q.ActiveExport(id) != null) return StaleError();
                var project = rt.Store.Get<Project>(Kinds.Project, plan.ProjectId);
                if (project == null) return Error(404, "E-NOT-FOUND", "プロジェクトがありません");
                var display = NormalizeProperNounText(req.DisplayText);
                var normalized = display.Normalize(System.Text.NormalizationForm.FormKC);
                if (req.Target is not { Length: > 0 } || display.Length == 0 || TextLength(display) > PlanEditor.MaxProperNounLength ||
                    display.Any(char.IsControl) ||
                    !JapaneseText.ProperTokens(normalized).Contains(normalized, StringComparer.OrdinalIgnoreCase))
                    return Error(422, "E-VALIDATION", "指摘された固有名詞を指定してください");

                var telop = plan.Telops.FirstOrDefault(t => t.Id == req.Target && t.Enabled);
                var runner = rt.CreateRunner();
                var finding = ShownQa(rt, runner, plan).FirstOrDefault(check => check.CheckId == "H-07")?.Items?
                    .FirstOrDefault(item => item.Kind == "telop" && item.Target == req.Target);
                if (telop == null || finding == null || !finding.Detail.Contains($"「{display}」", StringComparison.Ordinal))
                    return Error(409, "E-PLAN-STALE", "指摘が更新されています。自動チェックを確認してください");

                var projectNouns = project.ProperNouns ?? [];
                if (projectNouns.Count >= 100) return Error(422, "E-VALIDATION", "固有名詞は1プロジェクトあたり100件以内で指定してください");
                var planNouns = plan.ProperNouns ?? [];
                var alreadyInPlan = planNouns.Contains(display, StringComparer.OrdinalIgnoreCase);
                if (!alreadyInPlan && planNouns.Count >= PlanEditor.MaxProperNouns)
                    return Error(422, "E-VALIDATION", $"固有名詞は {PlanEditor.MaxProperNouns} 件までです");
                var updatedProjectNouns = projectNouns.Append(new ProjectProperNoun { DisplayText = display, Type = ProperNounType.Other }).ToList();
                var phraseCount = rt.Options.Dictionary.Concat(updatedProjectNouns.SelectMany(noun => new[] { noun.DisplayText, noun.Reading }.Concat(noun.Variants)))
                    .Where(text => text.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Count();
                if (phraseCount > 500) return Error(422, "E-VALIDATION", "共有辞書を含む音声認識フレーズは500件以内にしてください");

                var updated = PlanEditor.Apply(plan, [new PlanOp("set_proper_nouns", Text: string.Join('\n',
                    alreadyInPlan ? planNouns : planNouns.Append(display)))]);
                rt.Store.Put(Kinds.Project, project.Id, null, project with { ProperNouns = updatedProjectNouns });
                rt.Store.Put(Kinds.EditPlan, id, plan.ProjectId, updated);
                return Results.Json(PlanView(rt, runner, plan, updated), Json.Options);
            }));
        api.MapDelete("/projects/{id}", (Runtime rt, JobQueue q, SceneCardService cards, BackgroundWork bg, ProjectsLocation loc, RemoveFolder remove, string id) =>
        {
            var p = rt.Store.Get<Project>(Kinds.Project, id);
            if (p == null) return Error(404, "E-NOT-FOUND", "プロジェクトがありません");
            if (q.IsBusy(id) || cards.IsBusy(id) || bg.Any(w => w.ProjectId == id)) return Error(409, "E-PROJECT-BUSY", "このプロジェクトは生成または書き出しの途中です。終わるか、キャンセルしてから削除してください");
            try
            {
                var r = ProjectDeletion.Delete(rt.Store, p, loc.KnownRoots, rt.Options.ResolvedDataDir, remove, out var jobs, out var renders);
                q.Forget(jobs, renders);
                return Results.Json(r, Json.Options);
            }
            catch (FolderInUseException ex) { return Error(409, "E-FILE-IN-USE", ex.Message); }
        });

        // ---- assets (FR-ING-01/02/06) ----
        api.MapPost("/projects/{id}/assets", async (Runtime rt, BackgroundWork bg, string id, AddAsset req, CancellationToken ct) =>
        {
            if (rt.Store.Get<Project>(Kinds.Project, id) == null) return Error(404, "E-NOT-FOUND", "プロジェクトがありません");
            var path = req.Path?.Trim().Trim('"') ?? "";
            if (path.Length == 0 || !Path.IsPathFullyQualified(path)) return Error(422, "E-VALIDATION", "動画ファイルのフルパスを指定してください");
            return await RegisterAsset(rt, bg, id, Path.GetFullPath(path), ct, meeting: req.MeetingRecording);
        });
        api.MapPost("/projects/{id}/assets/upload", async (Runtime rt, BackgroundWork bg, string id, HttpRequest request, CancellationToken ct) =>
        {
            var p = rt.Store.Get<Project>(Kinds.Project, id);
            if (p == null) return Error(404, "E-NOT-FOUND", "プロジェクトがありません");
            request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize = null;
            if (!request.HasFormContentType) return Error(422, "E-VALIDATION", "multipart/form-data で送信してください");
            // Match the unlimited HTTP body policy for source videos, without lifting limits on other endpoints.
            var form = await request.ReadFormAsync(new FormOptions { MultipartBodyLengthLimit = long.MaxValue }, ct);
            var file = form.Files.FirstOrDefault();
            if (file == null) return Error(422, "E-VALIDATION", "ファイルがありません");
            // reading a large form takes a while; a rename may have moved the project folder meanwhile
            p = rt.Store.Get<Project>(Kinds.Project, id);
            if (p == null) return Error(404, "E-NOT-FOUND", "プロジェクトがありません");
            var dir = Path.Combine(p.Directory, "assets"); Directory.CreateDirectory(dir);
            var stem = SafeName(Path.GetFileNameWithoutExtension(file.FileName));
            var ext = new string(Path.GetExtension(file.FileName).Where(char.IsAsciiLetterOrDigit).ToArray()).ToLowerInvariant();
            ext = ext.Length == 0 ? "" : "." + ext;
            var part = Path.Combine(dir, $".upload-{Guid.NewGuid():N}.part");
            PipelineRunner.EnsureInside(p.Directory, Path.Combine(dir, stem + ext));   // NFR-SEC-05
            string dest; bool created;
            try
            {
                await using (var fs = File.Create(part)) await file.CopyToAsync(fs, ct);
                (dest, created) = await PlaceUploadAsync(dir, stem, ext, part, ct);
            }
            finally { File.Delete(part); }
            bool? meeting = form.TryGetValue("meeting_recording", out var mr) ? string.Equals(mr.ToString(), "true", StringComparison.OrdinalIgnoreCase) : null;
            return await RegisterAsset(rt, bg, id, dest, ct, onRejected: created ? () => File.Delete(dest) : null, meeting: meeting);
        }).DisableAntiforgery();
        api.MapPost("/projects/{id}/rights", (Runtime rt, string id, ConfirmRights req) =>
        {
            if (!req.Confirmed) return Error(422, "E-VALIDATION", "権利の確認にチェックしてください");
            var asset = rt.Store.Get<SourceAsset>(Kinds.Asset, req.AssetId);
            if (asset == null || asset.ProjectId != id) return Error(404, "E-NOT-FOUND", "素材がありません");
            var r = new RightsConfirmation { Id = "rc_" + req.AssetId, ProjectId = id, AssetId = req.AssetId };
            rt.Store.Put(Kinds.Rights, r.Id, id, r);
            return Results.Json(r, Json.Options, statusCode: 201);
        });
        api.MapGet("/projects/{id}/estimate", (Runtime rt, string id, string? preset) =>
        {
            var assets = rt.Store.Assets(id);
            var main = AssetRoles.Master(assets);
            if (main == null) return Error(404, "E-NOT-FOUND", "素材がありません");
            var runner = rt.CreateRunner();
            // series preview: the length after jump cuts when the source has been transcribed before (the transcript is cached), else null
            var tr = runner.LoadTranscript(main);
            var p = rt.Presets.GetValueOrDefault(preset ?? "P4") ?? rt.Presets["P4"];
            double seriesDuration = main.Media.Duration;
            var trim = rt.Store.Get<Project>(Kinds.Project, id)?.BodyTrim;
            if (trim != null && BodyTrimmer.Main(assets) is { } picture && BodyTrimmer.Valid(trim, picture))
            {
                seriesDuration = trim.End - trim.Start;
                if (picture.Id == main.Id) tr = new BodyWindow(new(trim.Start, trim.End)).Slice(tr);
                else tr = tr with { Sentences = [] }; // Sync may still change at ingest; only the raw trim length is known.
            }
            double? edited = tr.Sentences.Count > 0 ? Math.Round(Planning.SeriesPlanner.EditedLength(tr, p, seriesDuration), 1) : null;
            var series = new
            {
                edited_sec = edited, duration = seriesDuration,
                max_parts = Planning.SeriesPlanner.MaxPartsFor(edited ?? seriesDuration, tr.Sentences.Count > 0 ? tr.Sentences.Count : int.MaxValue),
            };
            var (transcriptCached, analyzedAt) = runner.CachedAnalysis(main);
            // reuse = what the default run costs (a cached transcript is free); redo = the same with the transcript made and paid for again
            var analysis = new { cached = analyzedAt != null, transcript_cached = transcriptCached, updated_at = analyzedAt, redo_scopes = runner.EstimateScopes(main, reuseAnalysis: false) };
            // PIP and body trim can involve other sources; estimate conservatively before audio sync resolves the final set.
            var claritySources = p.Planner == "pip" || trim != null ? assets.AsEnumerable() : [main];
            var clarityAudio = claritySources.Where(a => !a.MeetingRecording && a.MeetingView == null && a.Media.AudioChannels > 0).ToArray();
            var uncached = clarityAudio.Where(a => !CachedClarity(a)).ToArray();
            var clarity = clarityAudio.Length > 0 && uncached.Length == 0
                ? new Audio.SpeechClarityEstimate("cached", 0, false, false)
                : rt.AudioRepairer?.EstimateClarity(uncached.Sum(a => a.Media.Duration * Audio.AudioHealth.ChannelsOf(a.Media)));
            return Results.Json(new { cost = runner.EstimateCost(main), scopes = runner.EstimateScopes(main), duration = main.Media.Duration, series, analysis, clarity }, Json.Options);

            bool CachedClarity(SourceAsset a)
            {
                if (a.AudioRepair is not { Clarity.Version: Audio.SpeechClarity.Version } view || a.AudioHealth is not { } health)
                    return false;
                bool repair = health.NeedsRepair && (rt.AudioRepairer != null || view is { SoundRepaired: true, Version: Audio.AudioRepair.Version });
                bool balance = rt.BalanceChannels && health.NeedsBalance && Audio.AudioHealth.ChannelsOf(a.Media) == 2;
                return view.Folder == Audio.AudioRepair.Folder(repair ? Audio.AudioRepair.Version : null,
                    balance ? Audio.ChannelBalance.Version : null, Audio.SpeechClarity.Version) && File.Exists(a.Path);
            }
        });

        // where each video goes per preset, for the current roles (the UI animates it); faces come from an earlier analysis when there is one
        // the canvas follows the main video and the output orientation (query, else the saved generation setting), as PlanBuilder does
        api.MapGet("/projects/{id}/layouts", (Runtime rt, string id, string? orientation) =>
        {
            if (rt.Store.Get<Project>(Kinds.Project, id) is not { } project) return Error(404, "E-NOT-FOUND", "プロジェクトがありません");
            orientation ??= project.GenerationSettings.Orientation;
            if (!Canvas.Orientations.Contains(orientation)) return Error(422, "E-VALIDATION", "出力の向きは auto / portrait / landscape のどれかを指定してください");
            var assets = rt.Store.Assets(id);
            var main = AssetRoles.Master(assets);
            var shape = AssetRoles.Presenter(assets) ?? main;
            var faces = shape == null ? [] : rt.CreateRunner().CachedFaces(shape);
            var layouts = rt.Presets.Values.OrderBy(p => int.Parse(p.Id[1..]))
                .Select(p => Planning.LayoutPreview.For(p, assets, faces, main == null ? new Canvas() : Canvas.For((p.Planner == "pip" ? shape! : main).Media.Width, (p.Planner == "pip" ? shape! : main).Media.Height, p.Apply(new JobOptions { Orientation = orientation }).Orientation)))
                .ToList();
            return Results.Json(layouts, Json.Options);
        });

        api.MapPost("/assets/{id}/pip-scenes", async (Runtime rt, BackgroundWork bg, string id, CancellationToken ct) =>
        {
            var a = rt.Store.Get<SourceAsset>(Kinds.Asset, id);
            if (a == null) return Error(404, "E-NOT-FOUND", "素材がありません");
            // the analysis is cached on disk, so it finishes even if the page is closed and the next request is instant
            return await Detach(bg, $"pip-scenes:{id}", "pip-scenes", "スライド場面の解析", a.ProjectId, ct, async stopping =>
            {
                var cacheDir = Path.Combine(rt.Options.ResolvedDataDir, "cache", a.Sha256, a.ViewFolder);
                var analysis = await ScreenActivity.AnalyzeAsync(rt.Ff, a.Path, Path.Combine(cacheDir, "pip-scenes.v1.json"), stopping);
                // suggestions: the scenes that show the deck's slides (or, without a deck, a full-screen app such as a slideshow); the editor confirms
                var slides = await SlideDecks.AnalyzeAsync(rt.Ff, a, cacheDir, stopping);
                return Results.Json(SlideDecks.Suggest(ScreenScenes.Detect(analysis, a.Media.Duration), slides, a.Deck != null), Json.Options);
            }, join: true);
        });
        // the presentation shown in a screen recording: rendered to sharp images that replace the recorded slide in the PiP
        api.MapPost("/assets/{id}/deck", async (Runtime rt, JobQueue q, BackgroundWork bg, string id, HttpRequest request, CancellationToken ct) =>
        {
            var a = rt.Store.Get<SourceAsset>(Kinds.Asset, id);
            if (a == null) return Error(404, "E-NOT-FOUND", "素材がありません");
            if (q.IsBusy(a.ProjectId)) return DeckBusy();
            var p = rt.Store.Get<Project>(Kinds.Project, a.ProjectId);
            if (p == null) return Error(404, "E-NOT-FOUND", "プロジェクトがありません");
            // Decks may exceed Kestrel's 64 MiB default; keep the per-file 1 GiB multipart limit below.
            request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize = null;
            if (!request.HasFormContentType) return Error(422, "E-VALIDATION", "multipart/form-data で送信してください");
            var form = await request.ReadFormAsync(new FormOptions { MultipartBodyLengthLimit = 1L << 30 }, ct);
            var file = form.Files.FirstOrDefault();
            if (file == null) return Error(422, "E-VALIDATION", "ファイルがありません");
            var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
            if (!SlideDecks.DeckExtensions.Contains(ext)) return Error(422, "E-VALIDATION", "スライドは PowerPoint ファイル（.pptx）か、スライドを書き出した画像の zip を指定してください");
            p = rt.Store.Get<Project>(Kinds.Project, a.ProjectId);   // the folder may have been renamed while the form was read
            if (p == null) return Error(404, "E-NOT-FOUND", "プロジェクトがありません");
            var dir = Path.Combine(p.Directory, "assets"); Directory.CreateDirectory(dir);
            // a new name per upload: a deck never shares files with another video's deck (same file name in two folders),
            // and a replacement that fails leaves the current deck untouched
            var stem = $"{SafeName(Path.GetFileNameWithoutExtension(a.Path))}.deck-{Guid.NewGuid().ToString("N")[..8]}";
            var dest = Path.Combine(dir, stem + ext);
            var slidesDir = Path.Combine(dir, stem + "-slides");
            PipelineRunner.EnsureInside(p.Directory, dest);   // NFR-SEC-05
            PipelineRunner.EnsureInside(p.Directory, slidesDir);
            try { await using (var fs = File.Create(dest)) await file.CopyToAsync(fs, ct); }
            catch { File.Delete(dest); throw; }
            // From here the deck belongs to the app: closing the page keeps the slides being rendered and saved on the video.
            try
            {
                return await bg.Run<IResult>($"deck:{id}", "deck", "スライドの取り込み", a.ProjectId, async stopping =>
                {
                    var kept = false;
                    try
                    {
                        SlideDeck deck;
                        try { deck = await SlideDecks.RenderAsync(rt.Ff, dest, slidesDir, stopping); }
                        catch (SlideDeckException ex) { return Error(422, "E-DECK", ex.Message); }
                        var slides = await SlideDecks.AnalyzeAsync(rt.Ff, a with { Deck = deck }, Path.Combine(rt.Options.ResolvedDataDir, "cache", a.Sha256, a.ViewFolder), stopping);
                        SlideDeck? replaced = null;
                        var result = rt.Store.Atomic<IResult>(() =>
                        {
                            var cur = rt.Store.Get<SourceAsset>(Kinds.Asset, id);
                            if (cur == null) return Error(404, "E-NOT-FOUND", "素材がありません");
                            if (q.IsBusy(cur.ProjectId)) return DeckBusy();   // a job started while the slides were rendered
                            var u = cur with { Deck = deck, SlideSpans = slides.Spans };
                            rt.Store.Put(Kinds.Asset, id, cur.ProjectId, u);
                            replaced = cur.Deck;
                            kept = true;
                            return Results.Json(u, Json.Options);
                        });
                        if (replaced != null) RemoveUnusedDeckFiles(rt, p, replaced);
                        return result;
                    }
                    finally
                    {
                        if (!kept)
                        {
                            File.Delete(dest);
                            try { if (Directory.Exists(slidesDir)) Directory.Delete(slidesDir, true); }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { app.Logger.LogWarning(ex, "Could not remove the unused slides at {Path}", slidesDir); }
                        }
                    }
                }, join: false).WaitAsync(ct);
            }
            catch (BackgroundWork.BusyException ex) { File.Delete(dest); return Busy(ex); }
        }).DisableAntiforgery();
        api.MapDelete("/assets/{id}/deck", (Runtime rt, JobQueue q, string id) =>
        {
            SlideDeck? removed = null;
            var result = rt.Store.Atomic<IResult>(() =>
            {
                var a = rt.Store.Get<SourceAsset>(Kinds.Asset, id);
                if (a == null) return Error(404, "E-NOT-FOUND", "素材がありません");
                if (q.IsBusy(a.ProjectId)) return DeckBusy();
                removed = a.Deck;
                var u = a with { Deck = null, SlideSpans = [] };
                rt.Store.Put(Kinds.Asset, id, a.ProjectId, u);
                return Results.Json(u, Json.Options);
            });
            if (removed != null && rt.Store.Get<SourceAsset>(Kinds.Asset, id) is { } asset && rt.Store.Get<Project>(Kinds.Project, asset.ProjectId) is { } project)
                RemoveUnusedDeckFiles(rt, project, removed);
            return result;
        });
        api.MapGet("/assets/{id}/slides/{n:int}", async (Runtime rt, string id, int n, CancellationToken ct) =>
        {
            var a = rt.Store.Get<SourceAsset>(Kinds.Asset, id);
            var slide = a?.Deck?.Slides.Where(s => s.Number == n).MaxBy(s => s.Step);   // a slide with click builds: its final state
            if (slide == null || !File.Exists(slide.Path)) return Error(404, "E-NOT-FOUND", "スライドがありません");
            using var image = new MemoryStream();
            var result = await rt.Ff.RunFfmpegAsync(["-v", "error", "-nostdin", "-i", slide.Path, "-frames:v", "1", "-vf", "scale=480:-2", "-f", "image2pipe", "-c:v", "mjpeg", "-"], ct, stdout: image);
            if (result.ExitCode != 0 || image.Length == 0) return Error(422, "E-RND-FFMPEG", "スライドを読み込めませんでした");
            return Results.File(image.ToArray(), "image/jpeg");
        });
        api.MapGet("/assets/{id}/frame", async (Runtime rt, string id, double t, CancellationToken ct, bool original = false) =>
        {
            var a = rt.Store.Get<SourceAsset>(Kinds.Asset, id);
            if (a == null) return Error(404, "E-NOT-FOUND", "素材がありません");
            if (original) a = a.Registered();
            if (!double.IsFinite(t) || t < 0 || t >= a.Media.Duration) return Error(422, "E-VALIDATION", "フレーム時刻が不正です");
            using var image = new MemoryStream();
            var result = await rt.Ff.RunFfmpegAsync(["-v", "error", "-nostdin", "-ss", t.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture),
                "-i", a.Path, "-map", "0:v:0", "-an", "-frames:v", "1", "-vf", "scale=480:-2", "-f", "image2pipe", "-c:v", "mjpeg", "-"], ct, stdout: image);
            if (result.ExitCode != 0 || image.Length == 0) return Error(422, "E-RND-FFMPEG", "候補フレームを読み込めませんでした: " + FFmpeg.Tail(result.StdErr));
            return Results.File(image.ToArray(), "image/jpeg");
        });
        api.MapPost("/assets/{id}/speaker-scene", async (Runtime rt, string id, FindSpeakerSceneRequest req, CancellationToken ct) =>
        {
            var asset = rt.Store.Get<SourceAsset>(Kinds.Asset, id);
            var registered = asset?.Registered();
            var path = registered?.Path;
            if (asset == null || path == null || !File.Exists(path)) return Error(404, "E-NOT-FOUND", "素材がありません");
            if (req.Regions is null || req.Regions.Any(r => r is null))
                return Error(422, "E-SPEAKER-INTRO", "登壇者紹介の入力形式が正しくありません。");
            var regions = req.Regions.Select(r => new SpeakerPortrait { X = r!.X, Y = r.Y, Width = r.Width, Height = r.Height }).ToList();
            if (SpeakerIntroductionPlanner.ValidateSceneSearch(asset, req.Duration, regions) is { } error)
                return Error(422, "E-SPEAKER-INTRO", error);
            if (!rt.Faces.Available)
                return Error(503, "E-FACE-MODEL", "顔検出モデルがありません。設定またはツールを確認してください。");
            try
            {
                var time = await SpeakerIntroductionPlanner.FindSceneAsync(asset, req.Duration, regions,
                    (t, token) => rt.Faces.DetectSpeakerFrameAsync(path, (double)registered!.Media.Width / registered.Media.Height, t, token,
                        boxes => SpeakerIntroductionPlanner.ContainsFaces(regions, boxes)), ct);
                return Results.Json(new FindSpeakerSceneResponse(time), Json.Options);
            }
            catch (FFmpegException ex)
            {
                return Error(422, ex.Code, "顔が映る場面を検索できませんでした。", ex.Message);
            }
        }).WithSummary("各登壇者の範囲に顔が映る元動画の場面を探す")
          .WithDescription("元動画の複数時刻をローカルで調べます。候補は自動適用せず、見つからない場合は time が null です。")
          .Produces<FindSpeakerSceneResponse>().Produces(404).Produces(422).Produces(503);
        api.MapPost("/assets/{id}/speaker-people", async (Runtime rt, string id, DetectSpeakerPeopleRequest req, CancellationToken ct) =>
        {
            var a = rt.Store.Get<SourceAsset>(Kinds.Asset, id);
            if (a == null || !File.Exists(a.Registered().Path)) return Error(404, "E-NOT-FOUND", "素材がありません");
            if (SpeakerIntroductionPlanner.ValidateSource(a, req.Duration) is { } error) return Error(422, "E-SPEAKER-INTRO", error);
            if (!rt.Faces.Available)
                return Error(503, "E-FACE-MODEL", "顔検出モデルがありません。設定またはツールを確認してください。");
            try
            {
                var found = await SpeakerIntroductionPlanner.DetectPeopleAsync(a, req.Duration, req.Time,
                    (t, token) => rt.Faces.DetectDetailedAtAsync(a.Registered().Path, t, token), ct);
                return Results.Json(new DetectSpeakerPeopleResponse(found.People.Count > 0 ? found.Time : null,
                    found.People.Select(p => new SpeakerSceneRegion(p.X, p.Y, p.Width, p.Height)).ToList(), found.Cast, found.Samples), Json.Options);
            }
            catch (FFmpegException ex)
            {
                return Error(422, ex.Code, "映像から人物を検出できませんでした。", ex.Message);
            }
        }).WithSummary("元動画から登壇者を検出し、人物ごとの範囲と開始時刻を提案する")
          .WithDescription("元動画の複数時刻をローカルで調べ、繰り返し映る顔を人物とみなします。設定は変更しません。見つからない場合は time が null、people が空です。")
          .Produces<DetectSpeakerPeopleResponse>().Produces(404).Produces(422).Produces(503);
        api.MapGet("/assets/{id}/speaker-regions", async (Runtime rt, string id, double t, CancellationToken ct) =>
        {
            var source = rt.Store.Get<SourceAsset>(Kinds.Asset, id)?.Registered();
            if (source == null || !File.Exists(source.Path)) return Error(404, "E-NOT-FOUND", "素材がありません");
            var media = source.Media;
            if (media.Width < 2 || media.Height < 2 || !double.IsFinite(media.Duration) || !double.IsFinite(t) || t < 0 || t >= media.Duration)
                return Error(422, "E-SPEAKER-INTRO", "登壇者紹介に使う動画とフレーム時刻を確認してください。");
            if (!rt.Faces.Available)
                return Error(503, "E-FACE-MODEL", "顔検出モデルがありません。設定またはツールを確認してください。");
            try
            {
                var boxes = await rt.Faces.DetectSpeakerFrameAsync(source.Path, (double)media.Width / media.Height, t, ct);
                var regions = SpeakerIntroductionPlanner.SuggestRegions(media, boxes)
                    .Select(p => new SpeakerSceneRegion(p.X, p.Y, p.Width, p.Height)).ToList();
                return Results.Json(new SpeakerRegionsResponse(regions), Json.Options);
            }
            catch (FFmpegException ex)
            {
                return Error(422, ex.Code, "指定フレームから人物枠を検出できませんでした。", ex.Message);
            }
        }).WithSummary("指定フレームで登壇者の切り抜き範囲を検出する")
          .WithDescription("元動画のフレームをローカルで調べ、幅・高さに対する割合で人物枠を左から順に返します。編集設定は変更しません。")
          .Produces<SpeakerRegionsResponse>().Produces(404).Produces(422).Produces(503);
        api.MapPatch("/assets/{id}", (Runtime rt, JobQueue q, string id, PatchAsset req) => rt.Store.Atomic<IResult>(() =>
        {
            var a = rt.Store.Get<SourceAsset>(Kinds.Asset, id);
            if (a == null) return Error(404, "E-NOT-FOUND", "素材がありません");
            // Teams / Zoom recording settings: the picture changes (participant tiles in or out), so the asset goes back to the registered file
            // and the next generation finds the shared screen again; a running job would write its own version back over it
            bool meetingChanged = req.MeetingRecording is bool mrec && mrec != a.MeetingRecording || req.KeepParticipants is bool kp && kp != a.KeepParticipants;
            if (meetingChanged)
            {
                if (q.IsBusy(a.ProjectId)) return Error(409, "E-PROJECT-BUSY", "生成または書き出しの途中は「Teams/Zoom などの動画」の設定を変更できません。終わってから、もう一度お試しください");
                a = a.Registered() with { MeetingRecording = req.MeetingRecording ?? a.MeetingRecording, KeepParticipants = req.KeepParticipants ?? a.KeepParticipants };
            }
            if (req.PipScenes != null && !ScreenScenes.Valid(req.PipScenes, a.Media.Duration))
                return Error(422, "E-VALIDATION", "シーンの開始・終了は素材内の重ならない区間にしてください");
            var siblings = rt.Store.Assets(a.ProjectId);
            bool newRef = req.AudioRef == true && !a.AudioRef;
            // A role only one asset may hold moves the other holder to the role this asset gives up (a swap); the UI tells the user.
            var role = req.Role ?? a.Role;
            bool Taken(SourceAsset o) => req.Role != null && role != a.Role && AssetRoles.Exclusive(role) && o.Role == role;
            var after = siblings.Select(o => o.Id == id ? a with { Role = role, AudioRef = req.AudioRef ?? a.AudioRef }
                : o with { Role = Taken(o) ? a.Role : o.Role, AudioRef = newRef ? false : o.AudioRef }).ToList();
            if (AssetRoles.Master(siblings)?.Id != AssetRoles.Master(after)?.Id)
            {
                // Every stored offset is relative to the old master, including manual offsets. Never reuse it against a different master.
                for (int i = 0; i < after.Count; i++)
                    after[i] = after[i] with { SyncOffset = 0, SyncConfidence = null, SyncDriftPpm = 0, SyncMethod = null, SyncResidualMs = null, SyncWindows = null, SyncMap = [] };
            }
            foreach (var o in after.Where(o => o.Id != id)) rt.Store.Put(Kinds.Asset, o.Id, o.ProjectId, o);
            a = after.First(o => o.Id == id);
            var u = a with
            {
                PipScenes = req.PipScenes?.OrderBy(s => s.T0).ToList() ?? a.PipScenes,
                PipContent = req.PipScenes != null ? null : a.PipContent,
                Speaker = req.ClearSpeaker == true ? null : req.Speaker is int sp ? Math.Clamp(sp, 1, 8) : a.Speaker,
                SyncOffset = req.SyncOffset is double so ? Math.Round(Math.Clamp(so, -600, 600), 3) : a.SyncOffset,
                SyncConfidence = req.SyncOffset != null ? Audio.SyncResult.Manual : a.SyncConfidence,   // a manual offset is trusted
                SyncDriftPpm = req.SyncOffset != null ? 0 : a.SyncDriftPpm,
                SyncMethod = req.SyncOffset != null ? "manual" : a.SyncMethod,
                SyncResidualMs = req.SyncOffset != null ? null : a.SyncResidualMs,
                SyncWindows = req.SyncOffset != null ? null : a.SyncWindows,
                SyncMap = req.SyncOffset != null ? [] : a.SyncMap,
            };
            rt.Store.Put(Kinds.Asset, id, a.ProjectId, u);
            return Results.Json(u, Json.Options);
        }));

        // ---- sound check (damaged samples, clipping, gaps): made in the background at registration, repaired automatically when a video is generated ----
        api.MapGet("/assets/{id}/audio-health", (Runtime rt, string id) =>
        {
            var a = rt.Store.Get<SourceAsset>(Kinds.Asset, id);
            if (a == null) return Error(404, "E-NOT-FOUND", "素材がありません");
            var r = a.AudioRepair?.Report ?? a.AudioHealth;
            return Results.Json(new
            {
                checking = rt.AudioHealthCheck.IsChecking(id),
                report = r,
                needs_repair = r?.NeedsRepair ?? false,
                needs_balance = rt.BalanceChannels && (r?.NeedsBalance ?? false),
                repaired = a.AudioRepair != null,
                clarity = a.AudioRepair?.Clarity,
                setup_needed = rt.AudioRepairer?.SetupNeeded,
                estimated_minutes = r is { NeedsRepair: true } ? VideoCreator.Audio.AudioRepair.EstimateMinutes(r) : (int?)null,
                warnings = a.AudioRepair != null ? [] : a.Warnings.Where(w => w.StartsWith("E-AUDIO-", StringComparison.Ordinal)).ToList(),
            }, Json.Options);
        });

        // ---- transcript (FR-ASR-06) ----
        api.MapGet("/assets/{id}/transcript", (Runtime rt, string id) =>
        {
            var a = rt.Store.Get<SourceAsset>(Kinds.Asset, id);
            return a == null ? Error(404, "E-NOT-FOUND", "素材がありません") : Results.Json(rt.CreateRunner().LoadTranscript(a), Json.Options);
        });
        api.MapPatch("/assets/{id}/transcript", (Runtime rt, JobQueue q, string id, PatchTranscript req) => rt.Store.Atomic<IResult>(() =>
        {
            var a = rt.Store.Get<SourceAsset>(Kinds.Asset, id);
            if (a == null) return Error(404, "E-NOT-FOUND", "素材がありません");
            var masters = rt.Store.List<SourceAsset>(Kinds.Asset).Where(x => x.Sha256[..16] == a.Sha256[..16]).Select(x => x.Id).ToHashSet();
            var plans = rt.Store.List<EditPlan>(Kinds.EditPlan).Where(p => masters.Contains(p.Audio.Master)).ToList();
            if (plans.Any(p => q.ActiveExport(p.EditplanId) != null)) return StaleError();
            try
            {
                var transcript = rt.CreateRunner().EditTranscript(a, req.Edits.Select(e => (e.WordId, e.Text)));
                foreach (var plan in plans)
                    rt.Store.Put(Kinds.EditPlan, plan.EditplanId, plan.ProjectId, plan with
                    {
                        Provenance = plan.Provenance with { Edits = [.. plan.Provenance.Edits,
                            new EditRecord(DateTimeOffset.Now, "transcript", a.Id, null, string.Join(",", req.Edits.Select(e => e.WordId)))] },
                    });
                return Results.Json(transcript, Json.Options);
            }
            catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException) { return Error(422, "E-VALIDATION", ex.Message); }
        }));

        // ---- BGM (FR-AUD-01..04): synthesised library + user-supplied tracks with a rights confirmation; each track is measured at registration ----
        // Tracks belong to one project (Source "user") or to the whole app (Source "shared", offered to every project that keeps UseSharedBgm on).
        api.MapGet("/bgm", async (Runtime rt, string? project_id, CancellationToken ct) =>
        {
            var lib = await rt.Audio.MeasuredTracksAsync(ct);
            if (project_id == null) return Results.Json(lib, Json.Options);
            var runner = rt.CreateRunner();
            var user = runner.RegisteredBgm(project_id);
            // a shared track an existing plan already uses stays listed (named on the review screen) after the project stops using shared tracks
            var used = rt.Store.List<EditPlan>(Kinds.EditPlan, project_id).SelectMany(e => e.Audio.BgmCues.Select(c => c.Track).Append(e.Audio.Bgm)).OfType<string>().ToHashSet();
            var kept = rt.Store.List<BgmTrack>(Kinds.Bgm, PipelineRunner.SharedBgmParent).Where(t => used.Contains(t.Id) && user.All(u => u.Id != t.Id));
            return Results.Json(lib.Concat(user).Concat(kept), Json.Options);
        });
        api.MapGet("/bgm/shared", (Runtime rt) =>
            Results.Json(rt.Store.List<BgmTrack>(Kinds.Bgm, PipelineRunner.SharedBgmParent).OrderBy(t => t.Name, StringComparer.Ordinal), Json.Options));
        api.MapPost("/bgm/shared", async (Runtime rt, BackgroundWork bg, HttpRequest request, CancellationToken ct) =>
            await RegisterBgmAsync(rt, bg, request, Path.Combine(rt.Options.ResolvedDataDir, "bgm"), PipelineRunner.SharedBgmParent, null, ct)).DisableAntiforgery();
        api.MapPost("/projects/{id}/bgm", async (Runtime rt, BackgroundWork bg, string id, HttpRequest request, CancellationToken ct) =>
        {
            var p = rt.Store.Get<Project>(Kinds.Project, id);
            if (p == null) return Error(404, "E-NOT-FOUND", "プロジェクトがありません");
            return await RegisterBgmAsync(rt, bg, request, Path.Combine(p.Directory, "bgm"), id, p, ct);
        }).DisableAntiforgery();
        api.MapDelete("/projects/{id}/bgm/{bgmId}", (Runtime rt, string id, string bgmId) =>
        {
            var p = rt.Store.Get<Project>(Kinds.Project, id);
            var t = rt.Store.Get<BgmTrack>(Kinds.Bgm, bgmId);
            if (p == null || t == null || t.ProjectId != id) return Error(404, "E-NOT-FOUND", "BGM がありません");
            var using_ = PlansUsingBgm(rt, bgmId, id);
            if (using_ > 0) return Error(409, "E-BGM-IN-USE", $"この曲は {using_} 本の動画の編集計画で使われています。確認画面で別の曲に変えるか、その動画を削除してから外してください");
            rt.Store.Delete([(Kinds.Bgm, bgmId)]);
            try { PipelineRunner.EnsureInside(p.Directory, t.Path); if (File.Exists(t.Path)) File.Delete(t.Path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PipelineException) { }
            return Results.Json(new { deleted = bgmId }, Json.Options);
        });
        api.MapDelete("/bgm/shared/{bgmId}", (Runtime rt, string bgmId) =>
        {
            var t = rt.Store.Get<BgmTrack>(Kinds.Bgm, bgmId);
            if (t == null || t.Source != "shared") return Error(404, "E-NOT-FOUND", "BGM がありません");
            var using_ = PlansUsingBgm(rt, bgmId, null);
            if (using_ > 0) return Error(409, "E-BGM-IN-USE", $"この曲は {using_} 本の動画の編集計画で使われています。確認画面で別の曲に変えるか、その動画を削除してから外してください");
            rt.Store.Delete([(Kinds.Bgm, bgmId)]);
            try { PipelineRunner.EnsureInside(Path.Combine(rt.Options.ResolvedDataDir, "bgm"), t.Path); if (File.Exists(t.Path)) File.Delete(t.Path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PipelineException) { }
            return Results.Json(new { deleted = bgmId }, Json.Options);
        });
        // a project's track becomes app-wide: same id (plans that use it keep working), file moved into the app data folder
        api.MapPost("/projects/{id}/bgm/{bgmId}/share", (Runtime rt, string id, string bgmId) => rt.Store.Atomic<IResult>(() =>
        {
            var p = rt.Store.Get<Project>(Kinds.Project, id);
            var t = rt.Store.Get<BgmTrack>(Kinds.Bgm, bgmId);
            if (p == null || t == null || t.Source != "user" || t.ProjectId != id) return Error(404, "E-NOT-FOUND", "BGM がありません");
            if (!File.Exists(t.Path)) return Error(404, "E-BGM-NOTFOUND", "BGM ファイルがありません");
            var dir = Path.Combine(rt.Options.ResolvedDataDir, "bgm"); Directory.CreateDirectory(dir);
            var dest = Path.Combine(dir, Path.GetFileName(t.Path));
            if (File.Exists(dest) || rt.Store.List<BgmTrack>(Kinds.Bgm, PipelineRunner.SharedBgmParent).Any(x => string.Equals(x.Name, t.Name, StringComparison.OrdinalIgnoreCase)))
                return Error(409, "E-BGM-EXISTS", "同じ名前の曲がすでにアプリ共通の BGM にあります");
            try { File.Move(t.Path, dest); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Error(409, "E-FILE-IN-USE", "曲のファイルを移せませんでした。再生中なら止めてからもう一度試してください"); }
            var shared = t with { Source = "shared", ProjectId = null, Path = dest };
            rt.Store.Put(Kinds.Bgm, bgmId, PipelineRunner.SharedBgmParent, shared);
            return Results.Json(shared, Json.Options);
        }));

        // ---- brand kit: opening / closing videos and scene-card images (one per installation, rights confirmed at registration) ----
        api.MapPost("/dialogs/folder", async (IFolderPicker picker, PickFolderRequest req, CancellationToken ct) =>
        {
            try { return Results.Json(new PickFolderResponse(await picker.PickAsync(req.InitialPath, req.Title, ct)), Json.Options); }
            catch (PlatformNotSupportedException ex) { return Error(501, "E-FOLDER-PICKER", ex.Message); }
            catch (InvalidOperationException ex) { return Error(409, "E-FOLDER-PICKER", ex.Message); }
            catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or JsonException)
            {
                app.Logger.LogWarning(ex, "Folder selection failed");
                return Error(500, "E-FOLDER-PICKER", "フォルダー選択に失敗しました。フルパスを手入力するか、もう一度選択してください");
            }
        }).WithSummary("Open the Windows folder picker; cancellation returns a null path");
        api.MapPost("/projects/{id}/scene-cards", async (Runtime rt, SceneCardService service, BackgroundWork bg, HttpContext ctx, string id, GenerateSceneCardsRequest req, CancellationToken ct) =>
        {
            var project = rt.Store.Get<Project>(Kinds.Project, id);
            if (project == null) return Error(404, "E-NOT-FOUND", "プロジェクトがありません");
            var assetId = string.IsNullOrWhiteSpace(req.AssetId) ? null : req.AssetId;
            var brandPath = string.IsNullOrWhiteSpace(req.BrandPath) ? null : req.BrandPath;
            if ((assetId == null) == (brandPath == null)) return Error(422, "E-VALIDATION", "画像を取り出す元動画を1つ選んでください");
            if (req.Count is < 2 or > 6) return Error(422, "E-VALIDATION", "画像の枚数は 2〜6 枚で指定してください");
            var result = await Detach(bg, $"scene-cards:{id}", "scene-cards", "カード画像の作成", id, ct, async stopping =>
            {
                try
                {
                    var images = await service.GenerateAsync(project, assetId, brandPath, req.Count, req.Replace, stopping);
                    return Results.Json(new { images, message = images.Count < req.Count ? $"類似画像・黒画面を除き、{images.Count} 枚を作成しました" : $"{images.Count} 枚を作成しました" }, Json.Options, statusCode: 201);
                }
                catch (KeyNotFoundException ex) { return Error(404, "E-NOT-FOUND", ex.Message); }
                catch (ArgumentException ex) { return Error(422, "E-VALIDATION", ex.Message); }
                catch (InvalidOperationException ex) { return Error(409, "E-CARD-IMAGES", ex.Message); }
                catch (IngestException ex) { return Error(422, ex.Code, ex.Message); }
                catch (Exception ex) when (ex is FFmpegException or IOException or UnauthorizedAccessException)
                {
                    app.Logger.LogWarning(ex, "Scene-card generation failed for {Project}", id);
                    return Error(500, "E-CARD-IMAGES", "カード画像の作成に失敗しました。元動画と保存先の空き容量を確認してください");
                }
            });
            if (result is IStatusCodeHttpResult { StatusCode: 201 }) ctx.Response.Headers.Location = $"/api/projects/{Uri.EscapeDataString(id)}";
            return result;
        }).WithSummary("Extract distinct representative scene-card images from a project video or a registered opening / closing video");
        api.MapPut("/projects/{id}/scene-cards/settings", (SceneCardService service, string id, SceneCardSettingsRequest req) =>
            service.SetMake(id, req.Make) is { } p ? Results.Json(p, Json.Options) : Error(404, "E-NOT-FOUND", "プロジェクトがありません"))
            .WithSummary("作る / 作らない: whether this project makes and uses video-extracted scene-card images (existing images are kept)");
        api.MapGet("/projects/{id}/scene-cards/{index:int}", (Runtime rt, string id, int index) =>
        {
            var p = rt.Store.Get<Project>(Kinds.Project, id);
            if (p == null || index < 0 || index >= p.SceneCardImages.Count) return Error(404, "E-NOT-FOUND", "カード画像がありません");
            var path = p.SceneCardImages[index].Path;
            PipelineRunner.EnsureInside(p.Directory, path);
            return File.Exists(path) ? Results.File(path, "image/png") : Error(404, "E-NOT-FOUND", "カード画像が見つかりません");
        }).WithSummary("Preview a generated project scene-card image");
        api.MapGet("/brandkit", (Runtime rt, BrandKitWorker w) => Results.Json(BrandKitView(rt.Store.Get<BrandKit>(Kinds.BrandKit, PipelineRunner.BrandKitId), [], w), Json.Options));
        api.MapPut("/brandkit", async (Runtime rt, BrandKitWorker w, PutBrandKit req, CancellationToken ct) =>
        {
            if (!req.RightsConfirmed) return Error(422, "E-RIGHTS-REQUIRED", "オープニング・クロージング・カード画像を使う権利（著作権・ロゴ・肖像の利用許諾）の確認にチェックしてください");
            var paths = (req.Paths ?? []).Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
            if (paths.Count == 0) return Error(422, "E-VALIDATION", "フォルダーかファイルのフルパスを指定してください");
            var (kit, problems) = await Planning.BrandKitService.ScanAsync(rt.Ff, paths, true, req.CardSec ?? 2.5, ct);
            if (kit.Files.Count == 0) return Error(422, "E-BRANDKIT", "使えるファイルが見つかりませんでした" + (problems.Count > 0 ? ": " + string.Join(" / ", problems) : "（ファイル名に Opening / Closing を含む動画か、PNG/JPG 画像を置いてください）"));
            kit = kit with { Upscale = req.Upscale ?? true };
            rt.Store.Put(Kinds.BrandKit, PipelineRunner.BrandKitId, null, kit);
            // small openings / closings are upscaled in the background (cached per file, so re-registering is instant)
            if (kit.Upscale) w.Start(); else w.Cancel();
            return Results.Json(BrandKitView(kit, problems, w), Json.Options);
        });
        api.MapPost("/brandkit/enhance", (Runtime rt, BrandKitWorker w) =>
        {
            var kit = rt.Store.Get<BrandKit>(Kinds.BrandKit, PipelineRunner.BrandKitId);
            if (kit == null) return Error(404, "E-NOT-FOUND", "オープニング・クロージングが登録されていません");
            if (!kit.Upscale) rt.Store.Put(Kinds.BrandKit, PipelineRunner.BrandKitId, null, kit = kit with { Upscale = true });
            w.Start();
            return Results.Json(BrandKitView(kit, [], w), Json.Options, statusCode: 202);
        });
        api.MapDelete("/brandkit", (Runtime rt, BrandKitWorker w) =>
        {
            w.Cancel();
            rt.Store.Delete([(Kinds.BrandKit, PipelineRunner.BrandKitId)]);
            return Results.Json(BrandKitView(null, [], w), Json.Options);
        });

        // ---- jobs (FR-SEL, SSE) ----
        api.MapPost("/projects/{id}/jobs", (Runtime rt, JobQueue q, string id, StartJob req) => StartGeneration(rt, q, id, req.PresetIds, req.Instruction, [], req.Options,
            req.DerivedFromJobId != null && rt.Store.Get<Job>(Kinds.Job, req.DerivedFromJobId)?.ProjectId == id ? req.DerivedFromJobId : null));
        api.MapGet("/jobs/{jobId}", (Runtime rt, string jobId) => rt.Store.Get<Job>(Kinds.Job, jobId) is Job j ? Results.Json(j, Json.Options) : Error(404, "E-NOT-FOUND", "ジョブがありません"))
            .WithSummary("Get the generation job, including its first playable multi-video preview when available")
            .Produces<Job>().Produces(StatusCodes.Status404NotFound);
        api.MapPost("/jobs/{jobId}/cancel", (JobQueue q, string jobId) => q.Cancel(jobId) ? Results.Accepted() : Error(409, "E-NOT-RUNNING", "実行中ではありません"))
            .WithSummary("Cancel a queued, running or paused generation job");
        api.MapPost("/jobs/{jobId}/pause", (JobQueue q, string jobId) => q.Pause(jobId) ? Results.Accepted() : Error(409, "E-NOT-RUNNING", "実行中ではありません"))
            .WithSummary("Pause a queued or running generation job; it stays paused (also across restarts) until resumed, and continues from its cached stages");
        api.MapPost("/jobs/{jobId}/resume", (JobQueue q, string jobId) => q.Resume(jobId) ? Results.Accepted() : Error(409, "E-NOT-PAUSED", "一時停止中ではありません"))
            .WithSummary("Queue a paused generation job again");
        api.MapGet("/activity", (ActivityHub hub) => Results.Json(hub.Refresh(), Json.Options))
            .WithSummary("Everything the app is doing now (generation, exports, previews, analysis), so a page opened later can follow it");
        api.MapGet("/activity/events", async (HttpContext ctx, ActivityHub hub, IHostApplicationLifetime life, CancellationToken ct) =>
        {
            ctx.Response.Headers.ContentType = "text/event-stream";
            ctx.Response.Headers.CacheControl = "no-cache";
            using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, life.ApplicationStopping);
            var (sid, reader) = hub.Subscribe();
            try
            {
                await foreach (var s in reader.ReadAllAsync(both.Token))
                {
                    await ctx.Response.WriteAsync($"data: {Json.Serialize(s)}\n\n", both.Token);
                    await ctx.Response.Body.FlushAsync(both.Token);
                }
            }
            catch (OperationCanceledException) { }
            finally { hub.Unsubscribe(sid); }
        }).WithSummary("Server-sent events: the activity snapshot each time it changes (the first event is the current one)");
        api.MapGet("/jobs/{jobId}/events", async (HttpContext ctx, JobEvents ev, Runtime rt, string jobId, CancellationToken ct) =>
        {
            ctx.Response.Headers.ContentType = "text/event-stream";
            ctx.Response.Headers.CacheControl = "no-cache";
            if (rt.Store.Get<Job>(Kinds.Job, jobId) is Job j && j.Status is JobStatus.Ready or JobStatus.Failed or JobStatus.Cancelled or JobStatus.Done)
            {
                await ctx.Response.WriteAsync($"data: {Json.Serialize(new JobUpdate(j.Id, j.Status, j.Progress, j.Message, FirstPreviewId: j.FirstPreviewId))}\n\n", ct);
                return;
            }
            var (sid, reader) = ev.Subscribe(jobId);
            try
            {
                // a paused job has no live update after a restart: start from its stored state (read after subscribing, so a resume
                // in between is not missed) and keep listening for the resume
                if (rt.Store.Get<Job>(Kinds.Job, jobId) is { Status: JobStatus.Paused } p)
                {
                    await ctx.Response.WriteAsync($"data: {Json.Serialize(new JobUpdate(p.Id, p.Status, p.Progress, p.Message, FirstPreviewId: p.FirstPreviewId))}\n\n", ct);
                    await ctx.Response.Body.FlushAsync(ct);
                }
                await foreach (var u in reader.ReadAllAsync(ct))
                {
                    await ctx.Response.WriteAsync($"data: {Json.Serialize(u)}\n\n", ct);
                    await ctx.Response.Body.FlushAsync(ct);
                    if (u.Stage is JobStatus.Ready or JobStatus.Failed or JobStatus.Cancelled) break;
                }
            }
            catch (OperationCanceledException) { }
            finally { ev.Unsubscribe(jobId, sid); }
        });
        api.MapGet("/jobs/{jobId}/candidates", (Runtime rt, JobQueue q, string jobId) =>
        {
            // polled every second while exports run: a plan (several MB) is only read and hashed again after it changed
            var job = rt.Store.Get<Job>(Kinds.Job, jobId);
            var cands = rt.Store.List<Candidate>(Kinds.Candidate, jobId).Where(c => InRoster(job, c)).OrderBy(c => c.Rank).Select(c =>
            {
                var ready = CanReview(job, c);
                var hash = ready && c.EditPlanId is string ep ? PlanHash(rt, ep) : null;
                var preview = ready && c.PreviewRenderId is string r ? rt.Store.Get<Render>(Kinds.Render, r) : null;
                var finals = hash == null ? [] : rt.Store.List<Render>(Kinds.Render, c.EditPlanId!, "kind", "final");
                var shown = finals.FirstOrDefault(x => !RenderValidity.IsStale(x, hash));
                return new
                {
                    candidate = c,
                    review_available = ready,
                    preview,
                    preview_stale = preview != null && RenderValidity.IsStale(preview, hash),
                    preview_url = preview != null ? $"/api/media/{preview.Id}" : null,
                    approval = ApprovalView(c, hash),
                    // newest export of this plan in this session (queued / rendering / failed / cancelled / done)
                    export = hash == null ? null : q.LatestExport(c.EditPlanId!),
                    final_render_id = shown?.Id,
                    final_render_stale = finals.FirstOrDefault() is { } latest && RenderValidity.IsStale(latest, hash),
                    // the same brief summary as the exported file name's {subtitle}
                    subtitle = shown == null ? null : shown.Subtitle ?? ExportFileName.SubtitleFrom(SavedExportFileName(rt.Store), shown.Path),
                };
            });
            return Results.Json(cands, Json.Options);
        });
        api.MapPut("/jobs/{jobId}/candidates/{id}/approval", (Runtime rt, JobQueue q, string jobId, string id, ApproveCandidateRequest req) => rt.Store.Atomic<IResult>(() =>
        {
            var c = rt.Store.Get<Candidate>(Kinds.Candidate, id);
            var job = rt.Store.Get<Job>(Kinds.Job, jobId);
            if (c == null || !InRoster(job, c) || !rt.Store.Ids(Kinds.Candidate, jobId).Contains(id)) return Error(404, "E-NOT-FOUND", "候補がありません");
            if (!CanReview(job, c)) return PreviewNotReadyError();
            var plan = c.EditPlanId is string ep ? rt.Store.Get<EditPlan>(Kinds.EditPlan, ep) : null;
            if (plan == null) return Error(404, "E-NOT-FOUND", "編集計画がありません");
            if (q.ActiveExport(plan.EditplanId) != null) return StaleError();
            if (req.Approved)
            {
                var hard = QaEngine.PlanChecks(rt.CreateRunner().QaContextFor(plan) with { Approval = null }).Where(x => x.Hard && x.Status == QaStatus.Fail).ToList();
                if (hard.Count > 0) return Error(422, "E-QA-HARDFAIL", "自動チェックで不合格の項目があるため承認できません。「確認・修正」で直してください", hard);
            }
            var planHash = EditPlanFingerprint.Of(plan);
            c = c with { Approval = req.Approved ? new CandidateApproval(DateTimeOffset.Now, Environment.UserName, planHash) : null };
            rt.Store.Put(Kinds.Candidate, c.Id, jobId, c);
            return Results.Json(new { candidate_id = c.Id, approval = ApprovalView(c, planHash) }, Json.Options);
        })).WithSummary("Approve (bound to the current edit plan) or withdraw the approval of a candidate");
        api.MapPost("/jobs/{jobId}/exports", (Runtime rt, JobQueue q, HttpContext ctx, string jobId, BatchExportRequest req) => rt.Store.Atomic<IResult>(() =>
        {
            var job = rt.Store.Get<Job>(Kinds.Job, jobId);
            if (job == null) return Error(404, "E-NOT-FOUND", "ジョブがありません");
            var ids = (req.CandidateIds ?? []).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
            if (ids.Count == 0) return Error(422, "E-VALIDATION", "書き出す候補を1つ以上選んでください");
            var all = rt.Store.List<Candidate>(Kinds.Candidate, jobId).Where(c => InRoster(job, c)).ToDictionary(c => c.Id);
            var runner = rt.CreateRunner();
            var picked = new List<(Candidate C, EditPlan Plan)>();
            var problems = new List<BatchExportProblem>();
            // all-or-nothing: every selected candidate is checked before any export starts, in the same order as /editplans/{id}/render
            foreach (var id in ids)
            {
                if (!all.TryGetValue(id, out var c)) return Error(404, "E-NOT-FOUND", "この候補一覧にない候補が含まれています");
                string name = c.Series?.Label ?? $"#{c.Rank}";
                BatchExportProblem Problem(string code, string reason, object? failures = null) => new(id, name, code, reason, failures);
                if (!CanReview(job, c)) { problems.Add(Problem("E-JOB-NOT-READY", PreviewNotReadyMessage)); continue; }
                var plan = c.EditPlanId is string ep ? rt.Store.Get<EditPlan>(Kinds.EditPlan, ep) : null;
                if (plan == null) { problems.Add(Problem("E-NOT-FOUND", "編集計画がありません")); continue; }
                if (c.Approval == null) { problems.Add(Problem("E-NOT-APPROVED", "承認されていません")); continue; }
                if (c.Approval.PlanHash != EditPlanFingerprint.Of(plan)) { problems.Add(Problem("E-PLAN-STALE", "承認後に修正されています。もう一度確認して承認してください")); continue; }
                var image = runner.EngageImageSettings(plan);
                if (rt.ImageConfigurationError(image.Enabled, image.Deployment) is { } imageError)
                { problems.Add(Problem("E-IMAGE-CONFIG", imageError)); continue; }
                var hard = QaEngine.PlanChecks(runner.QaContextFor(plan)).Where(x => x.Hard && x.Status == QaStatus.Fail).ToList();
                if (hard.Count > 0) { problems.Add(Problem("E-QA-HARDFAIL", "自動チェックで不合格の項目があります", hard)); continue; }
                if (q.ActiveExport(plan.EditplanId) is { } active) { problems.Add(Problem("E-EXPORT-BUSY", active.State == "paused" ? "書き出しが一時停止中です" : "書き出し中です", new { render_id = active.RenderId })); continue; }
                picked.Add((c, plan));
            }
            if (problems.Count > 0)
            {
                // the response code is the one the single-export route would return first; each item keeps its own code
                var top = BatchExportProblem.Precedence.First(p => problems.Any(x => x.Code == p.Code));
                return Error(top.Status, top.Code, "書き出せない候補があるため、どれも書き出していません", problems);
            }
            // the exports run one after another into the same project folder, so the whole batch must fit
            var need = picked.Sum(x => DiskSpace.ExportNeed(x.Plan) - DiskSpace.Reserve) + DiskSpace.Reserve;
            if (rt.Store.Get<Project>(Kinds.Project, picked[0].Plan.ProjectId) is { } owner && rt.DiskShortage(owner.Directory, need) is { } disk)
                return Error(507, "E-DISK-SPACE", disk);
            var started = new List<BatchExportItem>();
            foreach (var (c, plan) in picked.OrderBy(x => x.C.Series?.Part ?? x.C.Rank))
            {
                var renderId = "r_" + Guid.NewGuid().ToString("N")[..12];
                // the approved snapshot is what gets rendered, even if it is edited while waiting in the queue
                q.EnqueueExport(renderId, plan, c.Rank, req.PatternNames?.GetValueOrDefault(plan.Preset.Id), includeTitle: picked.Count > 1);
                started.Add(new(c.Id, renderId));
            }
            ctx.Response.Headers.Location = $"/api/jobs/{Uri.EscapeDataString(jobId)}/candidates";
            return Results.Json(new BatchExportResponse(started), Json.Options, statusCode: 202);
        })).WithSummary("Export one or more approved candidates (validated together; none starts if any is not exportable)");
        api.MapPost("/jobs/{jobId}/regenerate", (Runtime rt, JobQueue q, string jobId, Regenerate req) =>
        {
            var prev = rt.Store.Get<Job>(Kinds.Job, jobId);
            if (prev == null) return Error(404, "E-NOT-FOUND", "ジョブがありません");
            var exclude = (req.ExcludeCandidateIds ?? []).Concat(prev.ExcludeCandidateIds).Concat(prev.CandidateIds).Distinct().ToList();
            // "別の候補を出す" always reuses the analysis: redoing it is a one-off choice made when starting a generation
            return StartGeneration(rt, q, prev.ProjectId, prev.PresetIds, req.Instruction, exclude, prev.Options with { ReuseAnalysis = true }, derivedFrom: prev.Id);
        });

        // ---- patterns: every generation (job) of a project, kept side by side ----
        api.MapGet("/projects/{id}/patterns", (Runtime rt, JobQueue q, string id) =>
        {
            if (rt.Store.Get<Project>(Kinds.Project, id) == null) return Error(404, "E-NOT-FOUND", "プロジェクトがありません");
            var patterns = rt.Store.List<Job>(Kinds.Job, id).Select(j =>
            {
                var cands = rt.Store.List<Candidate>(Kinds.Candidate, j.Id).Where(c => InRoster(j, c)).ToList();
                var reviewable = cands.Where(c => CanReview(j, c)).OrderBy(c => c.Rank).ToList();
                var planIds = JobDeletion.PlanIds(rt.Store, j);
                // a plan (several MB) is read and hashed only when it has exported files, and then once for all of them
                var finals = planIds.Sum(e =>
                {
                    var files = rt.Store.List<Render>(Kinds.Render, e).Where(r => r.Kind == "final" && File.Exists(r.Path)).ToList();
                    if (files.Count == 0) return 0;
                    var hash = PlanHash(rt, e);
                    return files.Count(r => !RenderValidity.IsStale(r, hash));
                });
                return new
                {
                    job = j,
                    preset_names = j.PresetIds.Select(p => rt.Presets.TryGetValue(p, out var pr) ? pr.Name : p).ToList(),
                    candidates = cands.Count,
                    reviewable_candidates = reviewable.Count,
                    approved = cands.Count(c => c.Approval != null),
                    exported = finals,
                    review_plan_id = (reviewable.FirstOrDefault(c => c.Approval == null) ?? reviewable.FirstOrDefault())?.EditPlanId,
                    busy = q.IsJobBusy(j.Id, planIds),
                };
            });
            return Results.Json(patterns, Json.Options);
        });
        api.MapDelete("/jobs/{jobId}", (Runtime rt, JobQueue q, ProjectsLocation loc, RemoveFolder remove, string jobId) => rt.Store.Atomic<IResult>(() =>
        {
            var job = rt.Store.Get<Job>(Kinds.Job, jobId);
            if (job == null) return Error(404, "E-NOT-FOUND", "ジョブがありません");
            var p = rt.Store.Get<Project>(Kinds.Project, job.ProjectId);
            if (p == null) return Error(404, "E-NOT-FOUND", "プロジェクトがありません");
            if (q.IsJobBusy(job.Id, JobDeletion.PlanIds(rt.Store, job))) return Error(409, "E-JOB-BUSY", "このパターンは生成または書き出しの途中です。終わるか、キャンセルしてから削除してください");
            try
            {
                var r = JobDeletion.Delete(rt.Store, p, job, rt.Options.ResolvedDataDir, remove, out var renders);
                q.Forget([job.Id], renders);
                if (p.WorkflowState is { } ws && (ws.JobId == job.Id || renders.Contains(ws.RenderId ?? "") || ws.EditPlanId is string ep && rt.Store.Get<EditPlan>(Kinds.EditPlan, ep) == null))
                    rt.Store.Put(Kinds.Project, p.Id, null, p with { WorkflowState = new ProjectWorkflowState { Step = "settings" } });
                return Results.Json(r, Json.Options);
            }
            catch (FolderInUseException ex) { return Error(409, "E-FILE-IN-USE", ex.Message); }
        })).WithSummary("Delete one pattern (job) with its candidates, edit plans and renders; other patterns stay");

        // ---- edit plans (FR-REV) ----
        api.MapGet("/editplans/{id}", (Runtime rt, string id) =>
        {
            var plan = rt.Store.Get<EditPlan>(Kinds.EditPlan, id);
            if (plan == null) return Error(404, "E-NOT-FOUND", "編集計画がありません");
            var candidate = plan.Provenance.CandidateId is { } cid ? rt.Store.Get<Candidate>(Kinds.Candidate, cid) : null;
            if (plan.Provenance.JobId is { } jobId && !CanReview(rt.Store.Get<Job>(Kinds.Job, jobId), candidate)) return PreviewNotReadyError();
            var hash = EditPlanFingerprint.Of(plan);
            var staleFinal = rt.Store.List<Render>(Kinds.Render, id).FirstOrDefault(r => r.Kind == "final") is { } latest && RenderValidity.IsStale(latest, hash);
            return Results.Json(new { plan, plan_hash = hash, qa = ShownQa(rt, rt.CreateRunner(), plan, planHash: hash),
                approval = candidate == null ? null : ApprovalView(candidate, hash), final_render_stale = staleFinal, qa_stale = staleFinal, duration = plan.Duration }, Json.Options);
        });
        api.MapPatch("/editplans/{id}", async (Runtime rt, JobQueue q, string id, PatchPlan req, CancellationToken ct) =>
        {
            var plan = rt.Store.Get<EditPlan>(Kinds.EditPlan, id);
            if (plan == null) return Error(404, "E-NOT-FOUND", "編集計画がありません");
            if (!CanReviewPlan(rt, plan)) return PreviewNotReadyError();
            if (q.ActiveExport(id) != null) return StaleError();
            var runner = rt.CreateRunner();
            try
            {
                if (req.Ops.Any(o => o.Op == "set_bgm" && o.Target != "none") && rt.Presets[plan.Preset.Id].Planner == "beat")
                    return Error(422, "E-VALIDATION", "ビート同期では BGM を変えるとカットも変わります。条件を変えて作り直してください");
                if (req.Ops.Any(o => o.Op is "cut_range" or "restore_cut") && !EditSuggester.CutsAllowed(plan))
                    return Error(422, "E-VALIDATION", "区間の削除は、本編をそのまま使う編集計画（本編範囲あり・分割なし）で使えます");
                if (plan.Series != null && req.Ops.Any(o => o.Op is "adjust" or "replan"))
                    return Error(422, "E-VALIDATION", "前編・後編の区切りは前後のパートとつながっているため、ここでは動かせません。本数か1本あたりの長さを変えて作り直してください");
                // a track already in this plan stays choosable (e.g. an app-wide one after the project stopped using them); new ones must be the project's
                var inPlan = plan.Audio.BgmCues.Select(c => c.Track).Append(plan.Audio.Bgm).OfType<string>().ToHashSet();
                if (req.Ops.Any(o => o.Op is "set_bgm" or "set_bgm_cue" && (o.Op == "set_bgm" ? o.Target : o.Text) is { Length: > 0 } t && t is not ("none" or "scene" or "auto") && !inPlan.Contains(t) && runner.SelectableBgm(plan.ProjectId, t) == null))
                    return Error(422, "E-BGM-NOTFOUND", "指定した BGM が見つかりません");
                // scene-matched music: edits look tracks up (measured), and duck depths are re-derived after every edit (inserts move the music too)
                var bgmCtx = plan.Audio.BgmCues.Count > 0 ? await runner.BgmContextAsync(plan.ProjectId, ct) : null;
                static bool Rebuilds(PlanOp o) => o.Op is "adjust" or "replan" or "cut_range" or "restore_cut";
                var simple = req.Ops.Where(o => !Rebuilds(o)).ToList();
                SwitchContext? swCtx = null;
                if (simple.Any(o => o.Op is "add_switch" or "move_switch"))
                {
                    var preset = rt.Presets[plan.Preset.Id];
                    var speech = rt.Store.Assets(plan.ProjectId).FirstOrDefault(a => a.Id == plan.Audio.Master);
                    swCtx = new(speech == null ? null : runner.PlanTranscript(plan, speech), preset.SceneCards.IsPause, preset.Audio.BgmDb);
                }
                var updated = PlanEditor.Apply(plan, simple, bgmCtx, swCtx);
                foreach (var adj in req.Ops.Where(Rebuilds))
                {
                    var cand = rt.Store.Get<Candidate>(Kinds.Candidate, plan.Provenance.CandidateId ?? "") ?? throw new KeyNotFoundException("candidate");
                    var job = rt.Store.Get<Job>(Kinds.Job, plan.Provenance.JobId ?? "") ?? throw new KeyNotFoundException("job");
                    if (adj.Op is "cut_range" or "restore_cut")
                    {
                        var (cuts, record) = CutEdit(updated, adj);
                        var (cutPlan, _) = await runner.ReplanAsync(cand, updated, job, [updated.BodyRange!], ct, cuts);
                        updated = PlanEditor.Reapply(cutPlan with { EditplanId = plan.EditplanId }, updated);
                        updated = updated with { Provenance = updated.Provenance with { Edits = [.. updated.Provenance.Edits, record] } };
                        continue;
                    }
                    var main = rt.Store.Assets(plan.ProjectId).First(a => a.Id == plan.Audio.Master);
                    var tr = runner.PlanTranscript(plan, main);
                    var segs = PlanEditor.AdjustSegments(MergedSegments(updated), tr, adj.Edge ?? "end", adj.Op == "replan" ? 0 : adj.Delta ?? 1);
                    var (rebuilt, _) = await runner.ReplanAsync(cand, updated, job, segs, ct);
                    updated = PlanEditor.Reapply(rebuilt with { EditplanId = plan.EditplanId }, updated, adj.Op == "replan");
                    updated = updated with { Provenance = updated.Provenance with { Edits = [.. updated.Provenance.Edits, new EditRecord(DateTimeOffset.Now, "adjust", adj.Edge ?? "end", null, (adj.Delta ?? 1).ToString())] } };
                }
                if (updated.Audio.BgmCues.Count > 0) updated = PlanEditor.RecomputeBgm(updated, bgmCtx ?? await runner.BgmContextAsync(plan.ProjectId, ct));
                return rt.Store.Atomic<IResult>(() =>
                {
                    var before = EditPlanFingerprint.Of(plan);
                    if (q.ActiveExport(id) != null || rt.Store.Get<EditPlan>(Kinds.EditPlan, id) is not { } current
                        || EditPlanFingerprint.Of(current) != before) return StaleError();
                    rt.Store.Put(Kinds.EditPlan, id, plan.ProjectId, updated);
                    var c = plan.Provenance.CandidateId is { } cid ? rt.Store.Get<Candidate>(Kinds.Candidate, cid) : null;
                    var after = EditPlanFingerprint.Of(updated);
                    var finalStale = rt.Store.List<Render>(Kinds.Render, id).FirstOrDefault(r => r.Kind == "final") is { } latest && RenderValidity.IsStale(latest, after);
                    return Results.Json(new { plan = updated, plan_hash = after,
                        qa = ShownQa(rt, runner, updated, planHash: after), duration = updated.Duration,
                        preview_stale = after != before,
                        approval = c == null ? null : ApprovalView(c, after), qa_stale = finalStale, final_render_stale = finalStale }, Json.Options);
                });
            }
            catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException) { return Error(422, "E-VALIDATION", ex.Message); }
            catch (PlanException ex) { return Error(422, ex.Code, ex.Message); }
        });
        // plan checks as shown in 自動チェック: each finding marked with whether 「Copilotで自動修復」 will fix it
        static List<QaResult> ShownQa(Runtime rt, PipelineRunner runner, EditPlan plan, QaContext? context = null, string? planHash = null)
        {
            var ctx = context ?? runner.QaContextFor(plan);
            var checks = QaRepair.Assess(ctx, QaEngine.PlanChecks(ctx), rt.Llm != null);
            var hash = planHash ?? EditPlanFingerprint.Of(plan);
            var preview = rt.Store.List<Render>(Kinds.Render, plan.EditplanId)
                .FirstOrDefault(r => r.Kind == "preview" && !RenderValidity.IsStale(r, hash));
            if (preview != null)
                checks.AddRange(preview.Qa.Where(q => q.PlanHash == hash && checks.All(c => c.CheckId != q.CheckId)));
            return QaApproval.Attach(plan, checks, hash);
        }
        object PlanView(Runtime rt, PipelineRunner runner, EditPlan before, EditPlan updated)
        {
            var c = before.Provenance.CandidateId is { } cid ? rt.Store.Get<Candidate>(Kinds.Candidate, cid) : null;
            var after = EditPlanFingerprint.Of(updated);
            var finalStale = rt.Store.List<Render>(Kinds.Render, before.EditplanId).FirstOrDefault(r => r.Kind == "final") is { } latest && RenderValidity.IsStale(latest, after);
            return new { plan = updated, plan_hash = after, qa = ShownQa(rt, runner, updated, planHash: after), duration = updated.Duration,
                preview_stale = after != EditPlanFingerprint.Of(before),
                approval = c == null ? null : ApprovalView(c, after), qa_stale = finalStale, final_render_stale = finalStale };
        }
        api.MapPut("/editplans/{id}/qa/approval", (Runtime rt, JobQueue q, string id, QaApprovalRequest req) => rt.Store.Atomic<IResult>(() =>
        {
            var plan = rt.Store.Get<EditPlan>(Kinds.EditPlan, id);
            if (plan == null) return Error(404, "E-NOT-FOUND", "編集計画がありません");
            if (req.ApproveAll && !req.Approved)
                return Error(422, "E-VALIDATION", "一括承認を取り消すことはできません");
            if (req.ApproveAll && q.ActiveExport(id) != null) return StaleError();
            if (req.Checks == null || req.Checks.Count == 0 || req.Checks.Any(c => c == null || string.IsNullOrWhiteSpace(c.CheckId) || string.IsNullOrWhiteSpace(c.ResultHash))
                || req.Checks.Select(c => c.CheckId).Distinct().Count() != req.Checks.Count)
                return Error(422, "E-VALIDATION", "承認するチェック項目を重複なく指定してください");
            var planHash = EditPlanFingerprint.Of(plan);
            if (req.PlanHash != planHash) return StaleError();
            var runner = rt.CreateRunner();
            var checks = ShownQa(rt, runner, plan);
            foreach (var target in req.Checks)
            {
                var check = checks.FirstOrDefault(c => c.CheckId == target.CheckId);
                if (check == null || check.Status == QaStatus.NotRun)
                    return Error(422, "E-VALIDATION", "存在しない項目・未実施の項目は承認できません");
                if (check.ReviewHash != target.ResultHash)
                    return Error(409, "E-QA-STALE", "チェック結果が変更されています。画面を再読み込みして内容を確認してください");
            }
            if (req.ApproveAll)
            {
                if (req.Checks.Count != checks.Count(c => c.Status != QaStatus.NotRun))
                    return Error(422, "E-VALIDATION", "一括承認には実施済みのチェック項目をすべて指定してください");
                var candidate = plan.Provenance.CandidateId is { } cid ? rt.Store.Get<Candidate>(Kinds.Candidate, cid) : null;
                if (plan.Provenance.CandidateId != null && candidate == null)
                    return Error(404, "E-NOT-FOUND", "候補がありません");
                if (candidate != null && candidate.EditPlanId != id)
                    return Error(422, "E-VALIDATION", "編集計画と候補の関連が正しくありません");

                var updatedPlan = PlanEditor.Apply(plan, [new PlanOp("approve_all_review_items")]);
                var updatedHash = EditPlanFingerprint.Of(updatedPlan);
                var updatedCandidate = candidate;
                var approvedAt = DateTimeOffset.Now;
                if (candidate?.Approval is { } existing && existing.PlanHash != updatedHash)
                    updatedCandidate = candidate with { Approval = new CandidateApproval(approvedAt, Environment.UserName, updatedHash) };
                var context = runner.QaContextFor(updatedPlan) with { Approval = updatedCandidate?.Approval };
                var updatedChecks = ShownQa(rt, runner, updatedPlan, context);
                var allApprovals = updatedChecks.Where(c => c.Status != QaStatus.NotRun)
                    .Select(c => c.ReviewApproval ?? new QaCheckApproval(c.CheckId, updatedHash, QaApproval.ResultHash(c), approvedAt, Environment.UserName)).ToList();
                updatedPlan = updatedPlan with { QaApprovals = allApprovals.Count == 0 ? null : allApprovals };
                var documents = new List<(string Kind, string Id, string Json)> { (Kinds.EditPlan, id, Json.Serialize(updatedPlan)) };
                if (updatedCandidate != candidate && updatedCandidate != null)
                    documents.Add((Kinds.Candidate, updatedCandidate.Id, Json.Serialize(updatedCandidate)));
                rt.Store.UpdateJson([.. documents]);
                return Results.Json(PlanView(rt, runner, plan, updatedPlan), Json.Options);
            }
            var ids = req.Checks.Select(c => c.CheckId).ToHashSet();
            var approvals = (plan.QaApprovals ?? []).Where(a => !ids.Contains(a.CheckId)).ToList();
            var now = DateTimeOffset.Now;
            if (req.Approved)
                approvals.AddRange(req.Checks.Select(c => plan.QaApprovals?.FirstOrDefault(a =>
                    a.CheckId == c.CheckId && a.PlanHash == planHash && a.ResultHash == c.ResultHash)
                    ?? new QaCheckApproval(c.CheckId, planHash, c.ResultHash, now, Environment.UserName)));
            var updated = plan with { QaApprovals = approvals.Count == 0 ? null : approvals };
            rt.Store.Put(Kinds.EditPlan, id, plan.ProjectId, updated);
            return Results.Json(PlanView(rt, runner, plan, updated), Json.Options);
        })).WithSummary("Review QA results, or approve all review items and refresh an existing candidate approval");
        api.MapPost("/editplans/{id}/qa/repair", async (Runtime rt, JobQueue q, BackgroundWork bg, string id, QaRepairRequest? req, CancellationToken ct) =>
        {
            var plan = rt.Store.Get<EditPlan>(Kinds.EditPlan, id);
            if (plan == null) return Error(404, "E-NOT-FOUND", "編集計画がありません");
            if (q.ActiveExport(id) != null) return StaleError();
            var runner = rt.CreateRunner();
            // AI work finishes and is saved even if the page is closed; the reloaded page shows the repaired plan
            return await PlanEdit(bg, plan, "qa-repair", "自動修復", ct, async stopping =>
            {
                var res = await QaRepair.RunAsync(runner.QaContextFor(plan), req?.CheckIds, rt.Llm, stopping);
                return SaveRepair(rt, q, plan, res, (before, after) => PlanView(rt, runner, before, after));
            });
        }).WithSummary("Auto-repair QA findings (rules first, then the configured LLM); every change is re-verified by the plan checks");
        api.MapPost("/editplans/{id}/optimize", async (Runtime rt, JobQueue q, BackgroundWork bg, string id, OptimizeRequest? req, CancellationToken ct) =>
        {
            var section = string.IsNullOrWhiteSpace(req?.Section) ? "all" : req!.Section!;
            if (section != "all" && !PlanOptimizer.Sections.Contains(section)) return Error(422, "E-VALIDATION", "最適化する項目が正しくありません");
            var plan = rt.Store.Get<EditPlan>(Kinds.EditPlan, id);
            if (plan == null) return Error(404, "E-NOT-FOUND", "編集計画がありません");
            if (q.ActiveExport(id) != null) return StaleError();
            if (rt.Llm == null) return Error(422, "E-LLM-NOT-CONFIGURED", "AI が設定されていないため最適化できません（設定で Microsoft Foundry / GitHub Copilot を選んでください）");
            var runner = rt.CreateRunner();
            return await PlanEdit(bg, plan, "optimize", "AI 解析結果の最適化", ct, async stopping =>
            {
                var res = await PlanOptimizer.RunAsync(runner.QaContextFor(plan), section, rt.Llm, stopping);
                return SaveRepair(rt, q, plan, res, (before, after) => PlanView(rt, runner, before, after));
            });
        }).WithSummary("Copilot optimisation of the AI analysis results (telops, scene changes, chapters, names, sound effects, demo); every edit is validated and re-checked");
        api.MapPost("/editplans/{id}/suggestions", async (Runtime rt, string id, SuggestRequest? req, CancellationToken ct) =>
        {
            var plan = rt.Store.Get<EditPlan>(Kinds.EditPlan, id);
            if (plan == null) return Error(404, "E-NOT-FOUND", "編集計画がありません");
            if (rt.Llm == null) return Error(422, "E-LLM-NOT-CONFIGURED", "AI が設定されていないため提案できません（設定で Microsoft Foundry / GitHub Copilot を選んでください）");
            var runner = rt.CreateRunner();
            var main = rt.Store.Assets(plan.ProjectId).FirstOrDefault(a => a.Id == plan.Audio.Master);
            if (main == null) return Error(404, "E-NOT-FOUND", "素材がありません");
            var tr = runner.PlanTranscript(plan, main);
            if (tr.Sentences.Count == 0)
                return Error(422, "E-NO-TRANSCRIPT", "文字起こしがないため提案できません（「解析しない」で作った動画は、解析して作り直すと提案できます）");
            try
            {
                var res = await EditSuggester.SuggestAsync(plan, tr, rt.Llm, req?.Instruction, ct);
                return Results.Json(new { suggestions = res.Items, skipped = res.Skipped, llm = res.Llm, truncated = res.Truncated, cuts_allowed = EditSuggester.CutsAllowed(plan) }, Json.Options);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return Error(502, "E-LLM-FAILED", "AI の呼び出しに失敗しました: " + ex.Message);
            }
        }).WithSummary("Ask the configured LLM for edit points (sentence-aligned cuts) and telop text fixes with reasons; nothing is applied until the user does");
        api.MapGet("/editplans/{id}/switch-candidates", (Runtime rt, string id) =>
        {
            var plan = rt.Store.Get<EditPlan>(Kinds.EditPlan, id);
            if (plan == null) return Error(404, "E-NOT-FOUND", "編集計画がありません");
            var main = rt.Store.Assets(plan.ProjectId).FirstOrDefault(a => a.Id == plan.Audio.Master);
            if (main == null) return Error(404, "E-NOT-FOUND", "素材がありません");
            var tr = rt.CreateRunner().PlanTranscript(plan, main);
            return Results.Json(new { candidates = SceneSwitches.Candidates(plan, tr), has_transcript = tr.Sentences.Count > 0 }, Json.Options);
        }).WithSummary("Sentences that open with a topic-change phrase (「さて、次に」…) and have no scene switch yet; each can be added with the add_switch op");
        api.MapPost("/editplans/{id}/qa/repair/{repairId}/undo", (Runtime rt, JobQueue q, string id, string repairId) => rt.Store.Atomic<IResult>(() =>
        {
            var plan = rt.Store.Get<EditPlan>(Kinds.EditPlan, id);
            var snap = rt.Store.Get<QaRepairSnapshot>(Kinds.QaRepair, repairId);
            if (plan == null || snap == null || snap.EditplanId != id) return Error(404, "E-NOT-FOUND", "元に戻せる自動修復がありません");
            if (q.ActiveExport(id) != null) return StaleError();
            if (EditPlanFingerprint.Of(plan) != snap.AfterHash) return Error(409, "E-PLAN-STALE", "自動修復の後に編集されたため、元に戻せません");
            // exact restore (no undo record): the hash returns to the one an approval / final render was made for
            var restored = snap.Before;
            rt.Store.Put(Kinds.EditPlan, id, plan.ProjectId, restored);
            rt.Store.Delete([(Kinds.QaRepair, repairId)]);
            return Results.Json(PlanView(rt, rt.CreateRunner(), plan, restored), Json.Options);
        })).WithSummary("Undo one auto-repair while the plan is unchanged since");
        api.MapPost("/editplans/{id}/preview", async (Runtime rt, JobQueue q, BackgroundWork bg, string id, CancellationToken ct) =>
        {
            var plan = rt.Store.Get<EditPlan>(Kinds.EditPlan, id);
            if (plan == null) return Error(404, "E-NOT-FOUND", "編集計画がありません");
            if (!CanReviewPlan(rt, plan)) return PreviewNotReadyError();
            // The render belongs to the app, not to this request: closing or reloading the page keeps it going, the result is
            // saved on the candidate, and asking again for the same plan content joins the running render.
            var hash = EditPlanFingerprint.Of(plan);
            var render = await bg.Run($"preview:{id}:{hash}", "preview", "プレビューの作成", plan.ProjectId, async stopping =>
            {
                q.ReportPreview(id, hash, 0, "準備しています", start: true);
                Render done;
                try
                {
                    done = await rt.CreateRunner().RenderAsync(plan, preview: true, stopping,
                        progress: new Media.SyncProgress<(double Progress, string Step)>(p => q.ReportPreview(id, hash, Math.Round(p.Progress, 4), p.Step)));
                }
                finally { q.EndPreview(id, hash); }
                // a render of content the plan no longer has is still returned to its caller, but never becomes the candidate's preview
                rt.Store.Atomic(() =>
                {
                    var current = rt.Store.Get<EditPlan>(Kinds.EditPlan, id);
                    if (current == null || EditPlanFingerprint.Of(current) != done.PlanHash) return;
                    if (plan.Provenance.CandidateId is string cid && rt.Store.Get<Candidate>(Kinds.Candidate, cid) is Candidate c)
                        rt.Store.Put(Kinds.Candidate, cid, plan.Provenance.JobId, c with { PreviewRenderId = done.Id });
                });
                return done;
            }).WaitAsync(ct);
            return Results.Json(new { render, preview_url = $"/api/media/{render.Id}" }, Json.Options);
        });
        api.MapGet("/editplans/{id}/preview/progress", (JobQueue q, string id) =>
            Results.Json(q.Previews.TryGetValue(id, out var p) ? p : new PreviewProgress(false, 0, null), Json.Options));
        api.MapPost("/editplans/{id}/render", (Runtime rt, JobQueue q, string id, ExportRequest? req) => rt.Store.Atomic<IResult>(() =>
        {
            var plan = rt.Store.Get<EditPlan>(Kinds.EditPlan, id);
            if (plan == null) return Error(404, "E-NOT-FOUND", "編集計画がありません");
            var candidate = plan.Provenance.CandidateId is { } cId ? rt.Store.Get<Candidate>(Kinds.Candidate, cId) : null;
            if (plan.Provenance.JobId is { } jobId && !CanReview(rt.Store.Get<Job>(Kinds.Job, jobId), candidate)) return PreviewNotReadyError();
            if (candidate?.Approval == null) return Error(409, "E-NOT-APPROVED", "内容を確認し、候補を承認してから書き出してください");
            if (candidate.Approval.PlanHash != EditPlanFingerprint.Of(plan)) return StaleError();
            var exportRunner = rt.CreateRunner();
            var image = exportRunner.EngageImageSettings(plan);
            if (rt.ImageConfigurationError(image.Enabled, image.Deployment) is { } imageError)
                return Error(422, "E-IMAGE-CONFIG", imageError);
            var hard = QaEngine.PlanChecks(exportRunner.QaContextFor(plan)).Where(x => x.Hard && x.Status == QaStatus.Fail).ToList();
            if (hard.Count > 0) return Error(422, "E-QA-HARDFAIL", "自動QAのハード制約に違反しています", hard);
            if (q.ActiveExport(id) is { } active)
                return Error(409, "E-EXPORT-BUSY", active.State == "paused" ? "この動画の書き出しは一時停止中です。再開するか取り消してください" : "この動画は書き出し中です。完了を待ってください", new { render_id = active.RenderId });
            if (rt.Store.Get<Project>(Kinds.Project, plan.ProjectId) is { } owner && rt.DiskShortage(owner.Directory, DiskSpace.ExportNeed(plan)) is { } disk)
                return Error(507, "E-DISK-SPACE", disk);
            var rank = plan.Provenance.CandidateId is string cid ? rt.Store.Get<Candidate>(Kinds.Candidate, cid)?.Rank ?? 1 : 1;
            var renderId = "r_" + Guid.NewGuid().ToString("N")[..12];
            q.EnqueueExport(renderId, plan, rank, req?.PatternName);
            return Results.Json(new { render_id = renderId }, Json.Options, statusCode: 202);
        }));
        api.MapGet("/renders/{id}", (Runtime rt, JobQueue q, string id) =>
        {
            if (rt.Store.Get<Render>(Kinds.Render, id) is Render r)
            {
                var stale = Stale(rt, r);
                return Results.Json(new { state = stale ? "stale" : "done", render = r,
                    qa_stale = stale, error_code = stale ? "E-PLAN-STALE" : null, editplan_id = r.EditplanId,
                    project_id = rt.Store.Parent(Kinds.EditPlan, r.EditplanId), job_id = JobDeletion.PlanJobId(rt.Store, r.EditplanId) }, Json.Options);
            }
            if (q.Exports.TryGetValue(id, out var s))
                return Results.Json(new { s.RenderId, s.EditplanId, s.State, s.Message, s.Failures, s.ErrorCode, s.Progress, s.Step, s.QueuedAt, s.PlanHash, s.PatternName,
                    project_id = rt.Store.Parent(Kinds.EditPlan, s.EditplanId), job_id = JobDeletion.PlanJobId(rt.Store, s.EditplanId) }, Json.Options);
            return Error(404, "E-NOT-FOUND", "書き出しがありません");
        });
        api.MapPost("/renders/{id}/cancel", (JobQueue q, string id) =>
            q.CancelExport(id) ? Results.Json(q.Exports[id], Json.Options)
            : q.Exports.ContainsKey(id) ? Error(409, "E-NOT-QUEUED", "この書き出しは終わっているため取り消せません") : Error(404, "E-NOT-FOUND", "書き出しがありません"))
            .WithSummary("Withdraw a queued, paused or rendering export (a rendering one stops and publishes nothing)");
        api.MapPost("/renders/{id}/pause", (JobQueue q, string id) =>
            q.PauseExport(id) ? Results.Json(q.Exports[id], Json.Options)
            : q.Exports.ContainsKey(id) ? Error(409, "E-NOT-QUEUED", "この書き出しは一時停止できません") : Error(404, "E-NOT-FOUND", "書き出しがありません"))
            .WithSummary("Pause a queued or rendering export; it stays paused (also across restarts) and renders again from the start when resumed");
        api.MapPost("/renders/{id}/resume", (JobQueue q, string id) =>
            q.ResumeExport(id) ? Results.Json(q.Exports[id], Json.Options)
            : q.Exports.ContainsKey(id) ? Error(409, "E-NOT-PAUSED", "一時停止中ではありません") : Error(404, "E-NOT-FOUND", "書き出しがありません"))
            .WithSummary("Queue a paused export again");
        api.MapGet("/renders/{id}/artifacts", (Runtime rt, string id) =>
        {
            var r = rt.Store.Get<Render>(Kinds.Render, id);
            if (r == null || r.Kind != "final") return Error(404, "E-NOT-FOUND", "書き出しがありません");
            if (Stale(rt, r)) return StaleError();
            return Results.Json(new
            {
                path = Path.GetFullPath(r.Path), available = File.Exists(r.Path),
                files = r.Outputs.Select(f => new
                {
                    key = f.Key, path = Path.GetFullPath(f.Value), available = File.Exists(f.Value),
                    preview_type = ArtifactPreviewType(f.Value),
                }),
            }, Json.Options);
        }).WithSummary("Recorded export artifacts, absolute paths and current availability (no generation)");
        api.MapGet("/renders/{id}/files/{key}/preview", async (Runtime rt, string id, string key, CancellationToken ct) =>
        {
            var r = rt.Store.Get<Render>(Kinds.Render, id);
            if (r != null && Stale(rt, r)) return StaleError();
            if (r == null || !r.Outputs.TryGetValue(key, out var file) || !File.Exists(file))
                return Error(404, "E-NOT-FOUND", "ファイルがありません");
            if (ArtifactPreviewType(file) != "text") return Error(422, "E-VALIDATION", "この形式はテキストプレビューに対応していません");
            const int limit = 64 * 1024;
            using var reader = File.OpenText(file);
            var buffer = new char[limit + 1];
            var length = await reader.ReadBlockAsync(buffer.AsMemory(), ct);
            return Results.Json(new { text = new string(buffer, 0, Math.Min(length, limit)), truncated = length > limit }, Json.Options);
        }).WithSummary("Plain-text preview of a recorded artifact (up to 65536 characters)");
        api.MapGet("/renders/{id}/files/{key}", (Runtime rt, string id, string key) =>
        {
            var r = rt.Store.Get<Render>(Kinds.Render, id);
            if (r != null && Stale(rt, r)) return StaleError();
            if (r == null || !r.Outputs.TryGetValue(key, out var f) || !File.Exists(f)) return Error(404, "E-NOT-FOUND", "ファイルがありません");
            var type = Path.GetExtension(f).ToLowerInvariant() switch
            {
                ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".webp" => "image/webp",
                ".mp4" => "video/mp4", ".srt" or ".md" or ".ass" or ".txt" => "text/plain; charset=utf-8",
                ".json" => "application/json", _ => "application/octet-stream",
            };
            return Results.File(f, type, enableRangeProcessing: true);
        });
        api.MapGet("/renders/{id}/post", async (Runtime rt, string id, CancellationToken ct) =>
        {
            // read-only: making the texts calls the AI (and may make an image), which only the explicit POST does
            var r = rt.Store.Get<Render>(Kinds.Render, id);
            if (r == null || r.Kind != "final") return Error(404, "E-NOT-FOUND", "書き出しがありません");
            if (Stale(rt, r)) return StaleError();
            if (!r.Outputs.TryGetValue("post", out var saved) || !File.Exists(saved)) return Error(404, "E-POST-NOT-MADE", "投稿用テキストはまだ作られていません");
            return Results.Text(await File.ReadAllTextAsync(saved, ct), "application/json; charset=utf-8");
        }).WithSummary("Saved copy-and-paste YouTube / Viva Engage texts and chapters of an export (<video>.post.json); never makes them");
        api.MapPost("/renders/{id}/post", (Runtime rt, BackgroundWork bg, string id, CancellationToken ct) => PostKitFor(rt, bg, id, ct))
            .WithSummary("Write the posting texts (a first draft, or another AI draft that replaces the saved one)");
        api.MapPost("/renders/{id}/open-folder", (Runtime rt, ILoggerFactory logs, string id) =>
        {
            var r = rt.Store.Get<Render>(Kinds.Render, id);
            if (r == null) return Error(404, "E-NOT-FOUND", "書き出しがありません");
            if (Stale(rt, r)) return StaleError();
            if (!File.Exists(r.Path)) return Error(404, "E-NOT-FOUND", "動画ファイルが見つかりません。表示された保存先を確認してください");
            if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS()) return Error(501, "E-PLATFORM", "フォルダーを開く操作は Windows と macOS のみ対応しています。保存先パスをコピーしてください");
            try
            {
                // macOS: Finder reveals and selects the file (argv only, no shell).
                var start = OperatingSystem.IsWindows()
                    ? new System.Diagnostics.ProcessStartInfo("explorer.exe") { Arguments = $"/select,\"{Path.GetFullPath(r.Path)}\"", UseShellExecute = true }
                    : new System.Diagnostics.ProcessStartInfo("/usr/bin/open") { ArgumentList = { "-R", Path.GetFullPath(r.Path) }, UseShellExecute = false };
                using var process = System.Diagnostics.Process.Start(start);
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                logs.CreateLogger("ExportArtifacts").LogWarning(ex, "Could not open export folder for {RenderId}", id);
                return Error(500, "E-OPEN-FOLDER", "フォルダーを開けませんでした。保存先パスをコピーしてエクスプローラーで開いてください");
            }
            return Results.Accepted();
        });
        api.MapGet("/media/{renderId}", (Runtime rt, string renderId) =>
        {
            var r = rt.Store.Get<Render>(Kinds.Render, renderId);
            if (r != null && r.Kind == "final" && Stale(rt, r)) return StaleError();
            return r != null && File.Exists(r.Path) ? Results.File(r.Path, "video/mp4", enableRangeProcessing: true) : Error(404, "E-NOT-FOUND", "動画がありません");
        });
    }

    static string? ArtifactPreviewType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".mp4" => "video",
        ".png" or ".jpg" or ".jpeg" or ".webp" => "image",
        ".srt" or ".ass" or ".md" or ".json" or ".txt" => "text",
        _ => null,
    };

    static Task<IResult> PostKitFor(Runtime rt, BackgroundWork bg, string id, CancellationToken ct)
    {
        var r = rt.Store.Get<Render>(Kinds.Render, id);
        if (r == null || r.Kind != "final") return Task.FromResult(Error(404, "E-NOT-FOUND", "書き出しがありません"));
        if (Stale(rt, r)) return Task.FromResult(StaleError());
        var plan = rt.Store.Get<EditPlan>(Kinds.EditPlan, r.EditplanId);
        // writing the post texts calls the AI and may make an image; it is saved with the export even if the page is closed
        return Detach(bg, $"post:{id}", "post", "投稿用テキストの作成", plan?.ProjectId, ct, stopping => PostKitWork(rt, r, plan, stopping), join: false);
    }

    static async Task<IResult> PostKitWork(Runtime rt, Render r, EditPlan? plan, CancellationToken ct)
    {
        var id = r.Id;
        var cand = plan?.Provenance.CandidateId is { } cid ? rt.Store.Get<Candidate>(Kinds.Candidate, cid) : null;
        if (plan == null || cand == null) return Error(404, "E-NOT-FOUND", "この書き出しの候補がありません");
        string? previous = null;
        if (r.Outputs.TryGetValue("post", out var old) && File.Exists(old))
            try { previous = Json.Deserialize<PostKit>(await File.ReadAllTextAsync(old, ct))?.Youtube; } catch (System.Text.Json.JsonException) { }
        var runner = rt.CreateRunner();
        var kit = await runner.PostKitAsync(cand, plan, ct, previous);
        Render updated;
        try { updated = await runner.EngageImageAsync(r, plan, kit, ct); }
        catch (PipelineException ex) when (ex.Code == "E-PLAN-STALE") { return StaleError(); }
        catch (PipelineException ex) { return Error(422, ex.Code, ex.Message); }
        updated = await PipelineRunner.WritePostFilesAsync(updated, kit, ct);
        return rt.Store.Atomic<IResult>(() =>
        {
            if (Stale(rt, r)) return StaleError();
            if (rt.Store.Get<Render>(Kinds.Render, id) is { } cur)
            {
                var outputs = new Dictionary<string, string>(cur.Outputs);
                foreach (var (key, path) in updated.Outputs) outputs[key] = path;
                rt.Store.Put(Kinds.Render, id, cur.EditplanId, cur with { Outputs = outputs });
            }
            return Results.Json(kit, Json.Options);
        });
    }

    /// <summary>
    /// 「区間を削除」/「復元」: the plan's deleted ranges after one op. cut_range takes the body-timeline seconds shown in review (Value..Value2) and keeps them
    /// in master time, so a later replan, music or caption change cannot move them; Type "ai" marks an accepted suggestion and Text keeps its reason.
    /// </summary>
    internal static (List<PlanCut> Cuts, EditRecord Record) CutEdit(EditPlan plan, PlanOp op)
    {
        var cuts = plan.Cuts ?? [];
        if (op.Op == "restore_cut")
        {
            if (cuts.All(c => c.Id != op.Target)) throw new ArgumentException("復元する区間がありません");
            return (cuts.Where(c => c.Id != op.Target).ToList(), new EditRecord(DateTimeOffset.Now, "restore_cut", op.Target!, null, null));
        }
        if (op.Value is not double b0 || op.Value2 is not double b1 || b1 - b0 < MinCutSeconds)
            throw new ArgumentException($"削除する区間は、開始と終了を {MinCutSeconds} 秒以上あけて指定してください");
        double m0 = TelopExtras.MasterTime(plan.Timeline, b0), m1 = TelopExtras.MasterTime(plan.Timeline, b1);
        if (m0 < 0 || m1 < 0 || m1 - m0 < MinCutSeconds) throw new ArgumentException("削除する区間は本編の中で指定してください");
        int n = cuts.Select(c => int.TryParse(c.Id.AsSpan(3), out var k) ? k : 0).DefaultIfEmpty().Max() + 1;
        var reason = op.Text?.Trim() is { Length: > 0 } r ? r[..Math.Min(r.Length, 300)] : null;
        var cut = new PlanCut($"cut{n}", Math.Round(m0, 3), Math.Round(m1, 3), op.Type == "ai" ? "ai" : "user", reason);
        return ([.. cuts, cut], new EditRecord(DateTimeOffset.Now, "cut_range", cut.Id, null, FormattableString.Invariant($"{b0:0.##}-{b1:0.##}")));
    }

    public const double MinCutSeconds = 0.1;

    static List<Interval> MergedSegments(EditPlan plan)
    {
        var body = plan.Timeline.Where(c => c.Role == "body").Select(c => new Interval(c.MasterIn, c.MasterOut)).OrderBy(i => i.T0).ToList();
        return Selection.CandidateValidator.MergeOverlaps(body, 2.0);
    }

    /// <summary>Edit plans whose music uses the track (in one project, or anywhere for an app-wide track).</summary>
    static int PlansUsingBgm(Runtime rt, string bgmId, string? projectId) =>
        rt.Store.List<EditPlan>(Kinds.EditPlan, projectId).Count(e => e.Audio.Bgm == bgmId || e.Audio.BgmCues.Any(c => c.Track == bgmId));

    /// <summary>
    /// Saves uploaded tracks into <paramref name="dir"/> under the store parent <paramref name="parent"/> (a project id, or the app-wide parent when
    /// <paramref name="project"/> is null), measuring each one exactly like every other registered track.
    /// </summary>
    static async Task<IResult> RegisterBgmAsync(Runtime rt, BackgroundWork bg, HttpRequest request, string dir, string parent, Project? project, CancellationToken ct)
    {
        request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize = 2000L * 1024 * 1024;
        if (!request.HasFormContentType) return Error(422, "E-VALIDATION", "multipart/form-data で送信してください");
        var form = await request.ReadFormAsync(ct);
        if (form["rights_confirmed"] != "true") return Error(422, "E-RIGHTS-REQUIRED", "BGM の権利（著作権・利用許諾）の確認にチェックしてください");
        if (form.Files.Count == 0) return Error(422, "E-VALIDATION", "ファイルがありません");
        if (form.Files.Count > MaxBgmPerUpload) return Error(422, "E-VALIDATION", $"一度に追加できるのは {MaxBgmPerUpload} 曲までです");
        Directory.CreateDirectory(dir);
        var skipped = new List<SkippedBgm>();
        var copied = new List<(string Name, string Dest)>();
        try
        {
            foreach (var file in form.Files)
            {
                var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
                if (ext is not (".mp3" or ".wav" or ".m4a" or ".aac" or ".flac" or ".ogg")) { skipped.Add(new SkippedBgm(file.FileName, "音声ファイル（mp3 / wav / m4a / aac / flac / ogg）ではありません")); continue; }
                var dest = Path.Combine(dir, SafeName(Path.GetFileNameWithoutExtension(file.FileName)) + ext);
                PipelineRunner.EnsureInside(dir, dest);
                if (!copied.Any(c => string.Equals(c.Dest, dest, StringComparison.OrdinalIgnoreCase))) copied.Add((file.FileName, dest));
                await using var fs = File.Create(dest);
                await file.CopyToAsync(fs, ct);
            }
        }
        catch { foreach (var (_, dest) in copied) File.Delete(dest); throw; }
        // the uploaded files are on disk: measuring them is the app's work and finishes even if the page is closed
        try
        {
            return await bg.Run<IResult>($"bgm:{parent}:{Guid.NewGuid():N}", "bgm", "BGM の登録", project?.Id, stopping => MeasureBgmAsync(rt, copied, skipped, parent, project, stopping), join: false).WaitAsync(ct);
        }
        catch (BackgroundWork.BusyException ex) { return Busy(ex); }
    }

    static async Task<IResult> MeasureBgmAsync(Runtime rt, List<(string Name, string Dest)> copied, List<SkippedBgm> skipped, string parent, Project? project, CancellationToken ct)
    {
        var added = new List<BgmTrack>();
        var existing = rt.Store.List<BgmTrack>(Kinds.Bgm, parent);
        foreach (var (name, dest) in copied)
        {
            (double Duration, int Channels) probe;
            try { probe = await new MediaProbe(rt.Ff).ProbeAudioAsync(dest, ct); }
            catch (IngestException ex) { File.Delete(dest); skipped.Add(new SkippedBgm(name, ex.Message)); continue; }
            if (probe.Channels == 0 || probe.Duration < 5) { File.Delete(dest); skipped.Add(new SkippedBgm(name, "5 秒以上の音声ではありません")); continue; }
            BgmAnalysis analysis;
            try { analysis = await Audio.BgmAnalyzer.AnalyzeAsync(rt.Ff, dest, ct); }
            catch (FFmpegException ex) { File.Delete(dest); skipped.Add(new SkippedBgm(name, ex.Message)); continue; }
            var (bpm, phase) = await Audio.TempoEstimator.AnalyzeFileAsync(rt.Ff, dest, ct);
            // the same file name again replaces that track (same id), instead of adding a duplicate that points at the overwritten file
            var same = existing.FirstOrDefault(t => string.Equals(t.Path, dest, StringComparison.OrdinalIgnoreCase));
            var track = new BgmTrack
            {
                Id = same?.Id ?? "bgm_" + Guid.NewGuid().ToString("N")[..8], Name = Path.GetFileName(name), Path = dest, Bpm = Math.Round(bpm, 1), Phase = Math.Round(phase, 3),
                Source = project == null ? "shared" : "user", ProjectId = project?.Id, RightsConfirmed = true, Analysis = analysis,
            };
            rt.Store.Put(Kinds.Bgm, track.Id, parent, track);
            added.Add(track);
        }
        if (added.Count == 0) return Error(422, "E-ING-UNSUPPORTED", "追加できる曲がありませんでした: " + string.Join(" / ", skipped.Select(s => $"{s.Name}: {s.Reason}")));
        return Results.Json(new { tracks = added, skipped }, Json.Options, statusCode: 201);
    }

    static IResult StartGeneration(Runtime rt, JobQueue q, string projectId, List<string> presetIds, string? instruction, List<string> exclude, JobOptions? options = null, string? derivedFrom = null)
    {
        options ??= new JobOptions();
        if (options.EngageImageDeployment is null || options.EngageImageDeployment.Length > 200)
            return Error(422, "E-VALIDATION", "画像デプロイ名は200文字以内で入力してください");
        if (rt.ImageConfigurationError(options.MakeEngageImage, options.EngageImageDeployment) is { } imageError)
            return Error(422, "E-IMAGE-CONFIG", imageError);
        if (options.ShortCount is < 1 or > Selection.SelectionService.MaxShortCount) return Error(422, "E-VALIDATION", $"ショート動画の本数は 1〜{Selection.SelectionService.MaxShortCount} 本で指定してください");
        if (options.Scope is not ("full" or "balanced" or "economy")) return Error(422, "E-VALIDATION", "絞り込みは full / balanced / economy のどれかを指定してください");
        if (!Planning.TsukkomiPlacement.Styles.Contains(options.TsukkomiStyle)) return Error(422, "E-VALIDATION", "ツッコミの見せ方は auto / telop / card のどれかを指定してください");
        if (!Canvas.Orientations.Contains(options.Orientation)) return Error(422, "E-VALIDATION", "出力の向きは auto / portrait / landscape のどれかを指定してください");
        if (!Audio.AudioGapCuts.Modes.Contains(options.AudioGapCut) || options.AudioGapIds is not { Count: <= 500 })
            return Error(422, "E-VALIDATION", "録音が途切れていた箇所の扱いは keep / all / selected のどれかを指定してください");
        options = options with { AudioGapIds = options.AudioGapIds.Distinct().ToList() };
        if (options.MaskWords.Count > Planning.Masking.MaxWords || options.MaskWords.Any(w => w.Trim().Length > Planning.Masking.MaxWordLength))
            return Error(422, "E-VALIDATION", $"伏せる語は {Planning.Masking.MaxWords} 語まで、1語 {Planning.Masking.MaxWordLength} 文字までです");
        options = options with { MaskWords = Planning.Masking.Clean(options.MaskWords) };
        if (options.ProgramName is null || options.ProgramName.Trim().Length > JobOptions.MaxProgramName)
            return Error(422, "E-VALIDATION", $"番組名は{JobOptions.MaxProgramName}文字以内で入力してください");
        options = options with { ProgramName = options.ProgramName.Trim() };
        if (options.Bgm is not ("auto" or "none" or "scene") && rt.CreateRunner().SelectableBgm(projectId, options.Bgm) == null) return Error(422, "E-BGM-NOTFOUND", "指定した BGM が見つかりません");
        var project = rt.Store.Get<Project>(Kinds.Project, projectId);
        if (project == null) return Error(404, "E-NOT-FOUND", "プロジェクトがありません");
        if (presetIds is not { Count: > 0 } || presetIds.Any(id => string.IsNullOrWhiteSpace(id) || !rt.Presets.ContainsKey(id)) || presetIds.Distinct().Count() != presetIds.Count) return Error(422, "E-VALIDATION", "パターンを選んでください");
        options = options with { BodyTrim = project.BodyTrim };
        // Each template is a separate job; incompatibilities apply to combining rules, not to independent jobs.
        var shorts = presetIds.Where(id => rt.Presets[id].Short).Distinct().ToList();
        var others = presetIds.Where(id => !rt.Presets[id].Short).ToList();
        if (shorts.Count > 1) return Error(422, "E-VALIDATION", "ショート動画のパターンは1つだけ選んでください");
        var groups = others.Select(id => new List<string> { id }).ToList();
        if (shorts.Count > 0) groups.Add(shorts);
        var assets = rt.Store.Assets(projectId);
        if (assets.Count == 0) return Error(422, "E-ING-UNSUPPORTED", "素材を追加してください");
        foreach (var ids in groups)
            if (Planning.SpeakerIntroductionPlanner.Validate(rt.Presets[ids[0]].Apply(options).SpeakerIntroduction, assets) is { } speakerError)
                return Error(422, "E-SPEAKER-INTRO", speakerError);
        if (options.BodyTrim is { } trim && (Planning.BodyTrimmer.Main(assets) is not { } picture || !Planning.BodyTrimmer.Valid(trim, picture)))
            return Error(422, "E-TRIM-RANGE", "主動画が変わったか本編範囲が不正です。範囲を指定し直してください。");
        var rights = rt.Store.List<RightsConfirmation>(Kinds.Rights, projectId).Select(r => r.AssetId).ToHashSet();
        if (assets.Any(a => !rights.Contains(a.Id))) return Error(409, "E-RIGHTS-REQUIRED", "素材の権利確認が完了していません（AT-08）");
        if (instruction is { Length: > 200 }) return Error(422, "E-VALIDATION", "追加指示は200文字以内にしてください");
        // a reused analysis writes little; a fresh one needs room for proxies, audio and caches (NFR-PERF-06)
        if (rt.DiskShortage(rt.Options.ResolvedDataDir, options.ReuseAnalysis || options.SkipAnalysis ? DiskSpace.Reserve : DiskSpace.GenerationNeed(assets)) is { } disk)
            return Error(507, "E-DISK-SPACE", disk);
        var runner = rt.CreateRunner();
        var mainAsset = AssetRoles.Master(assets)!;
        double duration = options.BodyTrim is { } body ? body.End - body.Start : mainAsset.Media.Duration;
        var jobs = new List<Job>();
        var requested = DateTimeOffset.UtcNow;
        foreach (var ids in groups)
        {
            var main = rt.Presets[ids[0]];
            var o = main.Apply(options);
            if (!main.Available) return Error(422, "E-PRESET-UNAVAILABLE", $"「{main.Name}」は未対応です（{main.UnavailableReason}）");
            if (o.Opening || o.Closing)
            {
                var kit = rt.Store.Get<BrandKit>(Kinds.BrandKit, PipelineRunner.BrandKitId);
                if (o.Opening && kit?.Files.Any(f => f.Kind == "opening") != true) return Error(422, "E-BRANDKIT", "オープニング動画が登録されていません。「オープニング・クロージング」で登録してください");
                if (o.Closing && kit?.Files.Any(f => f.Kind == "closing") != true) return Error(422, "E-BRANDKIT", "クロージング動画が登録されていません。「オープニング・クロージング」で登録してください");
            }
            if (o.SkipAnalysis && (main.Short || o.IsSeries || main.Planner is "pip" or "demo"))
                return Error(422, "E-BARE-UNSUPPORTED", $"「{main.Name}」は解析しないと作れません（ショート・前編後編の分割・ワイプ・操作説明は発話や画面の解析が必要です）。「解析する」を選んでください");
            if ((o.BodyTrim == null && !o.SkipAnalysis || main.Short) && !o.IsSeries && duration < main.Target.Min)
                return Error(422, "E-SOL-INFEASIBLE", $"素材が{main.Id}の尺の下限（{main.Target.Min:0.#}秒）より短い");
            if (o.PartMinutes != null && o.Parts != null) return Error(422, "E-VALIDATION", "本数と1本あたりの長さは、どちらか一方だけを指定してください");
            if (o.Parts is int np)
            {
                if (np < 2 || np > Planning.SeriesPlanner.MaxParts) return Error(422, "E-VALIDATION", $"本数は 2〜{Planning.SeriesPlanner.MaxParts} 本で指定してください");
                int max = Planning.SeriesPlanner.MaxPartsFor(duration, int.MaxValue);
                if (np > max) return Error(422, "E-SERIES-PARTS", max < 2 ? $"動画（{duration / 60:F1}分）が短いため分けられません" : $"{np}本に分けると1本あたり{Planning.SeriesPlanner.MinPartSec / 60:0}分未満になります。この動画（{duration / 60:F1}分）は最大 {max} 本まで分けられます");
            }
            if (o.IsSeries && main.Planner is not ("speech" or "switch" or "screen")) return Error(422, "E-SERIES-PRESET", $"「{main.Name}」は前編・後編の分割に使えません。発話を軸に編集するパターン（P1〜P4・P6・P7・P9・P10）を選んでください");
            if (o.PartMinutes is double pm)
            {
                if (!double.IsFinite(pm) || pm < MinPartMinutes || pm > MaxPartMinutes) return Error(422, "E-VALIDATION", $"1本あたりの長さは {MinPartMinutes}〜{MaxPartMinutes} 分で指定してください");
                if (duration < 1.5 * pm * 60) return Error(422, "E-SERIES-SHORT", $"動画（{duration / 60:F1}分）が短いため、{pm:0.#}分ずつに分けられません。1本あたりの長さを {Math.Floor(duration / 60 / 2 * 10) / 10:0.#}分以下にしてください");
            }
            // the second job runs after the first in the queue and reuses the analysis the first one just made
            bool after = jobs.Count > 0;
            if (after) o = o with { ReuseAnalysis = true };
            jobs.Add(new Job
            {
                // strictly increasing within the request: a restart resumes the jobs in this order (JobQueue)
                Id = "job_" + Guid.NewGuid().ToString("N")[..10], ProjectId = projectId, PresetIds = ids, Instruction = instruction, Options = o, CreatedAt = requested.AddTicks(jobs.Count),
                ExcludeCandidateIds = exclude, DerivedFromJobId = derivedFrom,
                Cost = o.SkipAnalysis ? runner.EstimateCost(mainAsset) with { AsrMinutes = 0, LlmInputTokens = 0, LlmOutputTokens = 0, EstimatedJpy = 0 }
                    : runner.EstimateCost(mainAsset, o.IsSeries ? "full" : o.Scope, o.ReuseAnalysis, transcribedBefore: after),
            });
        }
        if (others.Count > 0 && shorts.Count > 0)
        {
            int shortIndex = jobs.Count - 1;
            jobs[0] = jobs[0] with { CompanionJobId = jobs[shortIndex].Id };
            jobs[shortIndex] = jobs[shortIndex] with { CompanionJobId = jobs[0].Id };
        }
        foreach (var j in jobs) q.EnqueueJob(j);
        return Results.Json(new { job_id = jobs[0].Id, cost = jobs[0].Cost, companion_job_id = jobs[0].CompanionJobId, job_ids = jobs.Select(j => j.Id) },
            Json.Options, statusCode: 202);
    }

    static Task<IResult> RegisterAsset(Runtime rt, BackgroundWork bg, string projectId, string path, CancellationToken ct, Action? onRejected = null, bool? meeting = null) =>
        // hashing a long recording takes a while; it finishes and is registered even if the page is closed
        Detach(bg, $"asset:{projectId}:{path.ToUpperInvariant()}", "asset", "動画の登録", projectId, ct, async stopping =>
    {
        try
        {
            var probe = new MediaProbe(rt.Ff);
            var media = await probe.ProbeAsync(path, stopping);
            var warnings = MediaProbe.Validate(media);
            var sha = await MediaProbe.Sha256Async(path, stopping);
            var existing = rt.Store.Assets(projectId);
            var id = $"a_{sha[..10]}_{projectId[2..Math.Min(projectId.Length, 8)]}";   // per project: the same file can be used in several projects
            var prev = existing.FirstOrDefault(a => a.Id == id);
            var asset = new SourceAsset
            {
                Id = id, ProjectId = projectId, Path = path, Sha256 = sha, Media = media, Warnings = warnings,
                Role = prev?.Role ?? (existing.Count == 0 ? AssetRole.Main : AssetRole.CamB), Added = prev?.Added ?? DateTimeOffset.UtcNow,
                Speaker = prev?.Speaker, SyncOffset = prev?.SyncOffset ?? 0, SyncConfidence = prev?.SyncConfidence,
                SyncDriftPpm = prev?.SyncDriftPpm ?? 0, SyncMethod = prev?.SyncMethod, SyncResidualMs = prev?.SyncResidualMs, SyncWindows = prev?.SyncWindows, SyncMap = prev?.SyncMap ?? [],
                PipScenes = prev?.PipScenes ?? [], PipContent = prev?.MeetingView == null ? prev?.PipContent : null, AudioRef = prev?.AudioRef ?? false, AutoPipScenes = prev?.AutoPipScenes ?? [],
                // registered again: the file as it is (the participant-free copy is made again by the next generation)
                MeetingRecording = meeting ?? prev?.MeetingRecording ?? false, KeepParticipants = prev?.KeepParticipants ?? false,
                AudioHealth = prev?.AudioHealth,
            };
            rt.Store.Put(Kinds.Asset, asset.Id, projectId, asset);
            rt.AudioHealthCheck.Start(asset);
            return Results.Json(asset, Json.Options, statusCode: 201);
        }
        catch (IngestException ex) { onRejected?.Invoke(); return Error(422, ex.Code, ex.Message); }
    }, join: true);

    /// <summary>A running generation job holds the screen recording's deck in memory (and writes the asset back), so decks change only while the project is idle.</summary>
    static IResult DeckBusy() => Error(409, "E-PROJECT-BUSY", "生成または書き出しの途中はスライド資料を変更できません。終わってから、もう一度お試しください");

    /// <summary>
    /// Deletes the files of a deck that was replaced or removed, unless something still refers to them: another asset's deck, or an edit plan
    /// (its PiP shows slide images by path, so already generated videos keep rendering). Only files under the project's assets folder are touched.
    /// </summary>
    static void RemoveUnusedDeckFiles(Runtime rt, Project project, SlideDeck deck)
    {
        var assets = StorePaths.Normalize(Path.Combine(project.Directory, "assets")) + Path.DirectorySeparatorChar;
        bool Inside(string path) => Path.GetFullPath(path).StartsWith(assets, StringComparison.OrdinalIgnoreCase);
        var docs = rt.Store.RawAll().Where(d => d.Kind is Kinds.Asset or Kinds.EditPlan).Select(d => d.Json).ToList();
        bool Used(string path) { var json = Json.Serialize(path)[1..^1]; return docs.Any(d => d.Contains(json, StringComparison.OrdinalIgnoreCase)); }
        try
        {
            if (Inside(deck.Path) && File.Exists(deck.Path) && !Used(deck.Path)) File.Delete(deck.Path);
            foreach (var folder in deck.Slides.Select(s => Path.GetDirectoryName(Path.GetFullPath(s.Path))).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
                if (Inside(folder) && Directory.Exists(folder) && !Used(folder + Path.DirectorySeparatorChar)) Directory.Delete(folder, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }   // in use: left for the project deletion to clean up
    }

    /// <summary>
    /// Moves an uploaded file to "&lt;stem&gt;&lt;ext&gt;" in <paramref name="dir"/>, or "&lt;stem&gt; (2)&lt;ext&gt;"… when that name holds another video
    /// (two cameras both write GX010001.MP4): an existing source is never overwritten. The same video uploaded again reuses its file.
    /// </summary>
    static async Task<(string Path, bool Created)> PlaceUploadAsync(string dir, string stem, string ext, string part, CancellationToken ct)
    {
        for (int n = 1; ; n++)
        {
            var dest = Path.Combine(dir, n == 1 ? stem + ext : $"{stem} ({n}){ext}");
            if (File.Exists(dest))
            {
                if (await SameBytesAsync(dest, part, ct)) return (dest, false);
                continue;
            }
            try { File.Move(part, dest); return (dest, true); }
            catch (IOException) when (File.Exists(dest)) { n--; }   // another upload took the name meanwhile: compare with it
        }
    }

    static async Task<bool> SameBytesAsync(string a, string b, CancellationToken ct)
    {
        if (new FileInfo(a).Length != new FileInfo(b).Length) return false;
        await using var fa = new FileStream(a, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, true);
        await using var fb = new FileStream(b, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, true);
        var ba = new byte[1 << 20]; var bb = new byte[1 << 20];
        while (true)
        {
            var na = await fa.ReadAtLeastAsync(ba, ba.Length, false, ct);
            var nb = await fb.ReadAtLeastAsync(bb, bb.Length, false, ct);
            if (na != nb || !ba.AsSpan(0, na).SequenceEqual(bb.AsSpan(0, nb))) return false;
            if (na == 0) return true;
        }
    }

    public const int MaxProjectNameLength = 80;
    public const double MinPartMinutes = 1, MaxPartMinutes = 60;

    static string NormalizeProperNounText(string? value) =>
        (value ?? "").Trim().Normalize(System.Text.NormalizationForm.FormC);

    static int TextLength(string value) => new System.Globalization.StringInfo(value).LengthInTextElements;

    /// <summary>Shared by create and rename. Returns an error message, or null with the normalized name.</summary>
    public static string? ValidateProjectName(string? raw, out string name)
    {
        name = (raw ?? "").Normalize(System.Text.NormalizationForm.FormC).Trim();
        if (name.Length == 0) return "プロジェクト名を入力してください";
        if (name.Any(char.IsControl)) return "プロジェクト名に改行やタブなどの制御文字は使えません";
        if (new System.Globalization.StringInfo(name).LengthInTextElements > MaxProjectNameLength) return $"プロジェクト名は{MaxProjectNameLength}文字以内にしてください";
        return null;
    }

    static string SafeName(string s)
    {
        var bad = Path.GetInvalidFileNameChars();
        var r = new string(s.Select(c => bad.Contains(c) || char.IsControl(c) ? '_' : c).ToArray()).Trim().TrimEnd('.');
        return r.Length == 0 ? "file" : r.Length > 60 ? r[..60] : r;
    }

    /// <summary>The project's folder name is its name, as is: only characters Windows refuses in a folder name become "_".</summary>
    public static string ProjectFolderName(string name)
    {
        var bad = Path.GetInvalidFileNameChars();
        var r = new string(name.Select(c => bad.Contains(c) || char.IsControl(c) ? '_' : c).ToArray()).Trim().TrimEnd('.').Trim();
        if (r.Length == 0 || PipelineRunner.IsReservedDeviceName(r)) r = "_" + r;
        return r;
    }

    /// <summary>Why <paramref name="name"/> cannot be the folder of project <paramref name="self"/> (null = free): another project or any existing item already has that name.</summary>
    static string? FolderNameConflict(Runtime rt, string root, string name, string? self)
    {
        var folder = ProjectFolderName(name);
        var target = Path.Combine(root, folder);
        var other = rt.Store.List<Project>(Kinds.Project).FirstOrDefault(o => o.Id != self && !string.IsNullOrWhiteSpace(o.Directory)
            && string.Equals(StorePaths.Normalize(o.Directory), StorePaths.Normalize(target), StringComparison.OrdinalIgnoreCase));
        if (other != null) return $"同じ名前のフォルダーを使うプロジェクト「{other.Name}」があります。別の名前にしてください";
        var mine = self != null && rt.Store.Get<Project>(Kinds.Project, self) is { } me && !string.IsNullOrWhiteSpace(me.Directory)
            && string.Equals(StorePaths.Normalize(me.Directory), StorePaths.Normalize(target), StringComparison.OrdinalIgnoreCase);
        return !mine && Path.Exists(target) ? "同じ名前のフォルダーがすでにあります。別の名前にしてください" : null;
    }
}

