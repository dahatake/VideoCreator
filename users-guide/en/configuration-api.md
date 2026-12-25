# Configuration and API reference

<!-- language-nav -->
[日本語](../configuration-api.md) | [English](configuration-api.md) | [한국어](../ko/configuration-api.md) | [简体中文](../zh-CN/configuration-api.md)
<!-- /language-nav -->

[Start](start.md) / [Guide index](README.md) / [Detailed overview](overview.md) / [For engineers](technical-reference.md)



[App README](start.md) / [Guide index](README.md) / [Quickstart](quickstart.md) / [Screens](screens.md) / [Troubleshooting](troubleshooting.md) / [Architecture/extensions](technical-reference.md) / [Verification](verification.md)

## Startup configuration

The browser's language selector saves the UI display language independently of each project's video/audio language. Create a project with `POST /api/projects` and `{"name":"Example","language":"en-US"}`, or change it with `PATCH /api/projects/{id}` and `{"language":"ko-KR"}`. Supported values: `ja-JP` (default when omitted), `en-US`, `zh-CN`, `ko-KR`. Unsupported values return 422; changing language during generation/export returns 409. Generate new candidates after changing language: existing edit plans retain their creation language.

Use the `VideoCreator` section of [appsettings.json](../../src/VideoCreator.App/appsettings.json), environment variables, or command-line arguments. Environment variables use `__`, e.g. `VideoCreator__Llm__Endpoint`. Defaults below come from [AppOptions](../../src/VideoCreator.App/AppOptions.cs). Replace distributed endpoints with your own.

| Setting | Default / meaning |
|---|---|
| Port / OpenBrowser | `8765` / `true`: loopback port and browser launch |
| AllowPortFallback | `true`: if another program uses Port, listen on a free loopback port and open that URL. If a VideoCreator using the same DataDir is already running (`DataDir/instance.lock`), the second start does not launch; it opens the running app's page and exits |
| DataDir | `%LOCALAPPDATA%\VideoCreator` if unset; DB/cache |
| ProjectsDir | `VideoCreator` inside Windows MyVideos if unset; new projects. UI-saved value takes precedence |
| FfmpegBin / FontsDir / PresetsDir | If unset, searches ancestor repository tools etc. |
| FaceModel / UpscaleModel | If unset, tools UltraFace / Real-ESRGAN |
| LocalOnly | `false`; `true` forces LLM off, not ASR |
| SeriesPreviewConcurrency | `1` (sequential). To compare, start the app with `VideoCreator__SeriesPreviewConcurrency=2`. Episode 1 still runs on its own; up to two later episodes run at once |
| ExportConcurrency | `2` (range: `1`–`4`). Maximum concurrent final exports. Set `VideoCreator__ExportConcurrency=1` for one at a time. Candidate generation does not run alongside exports |
| Asr.Provider / Locale / Model | `azure` / `ja-JP` / `MAI-Transcribe-2.5`; ASR is enabled when the provider is azure and a Microsoft Foundry connection exists (same destination and sign-in as Foundry; there is no separate endpoint setting. `Asr.Endpoint` is a verification-only override that pins the destination and is not set normally). For app generation, project `language` overrides Locale. |
| Llm.TenantId | Azure Identity default if unset; tenant for Entra ID. The UI-saved connection takes precedence |
| Llm.Provider | `azure-openai`: `azure-openai` / `copilot` / `none` |
| Llm.Endpoint / Deployment | Empty / `gpt-chat-latest`; use your deployment name |
| Llm.EmbeddingDeployment / ImageDeployment | `text-embedding-3-large` / empty. The first is the embedding used to find where the subject changes when splitting a series (empty = vocabulary only); the second is the optional image deployment that creates the Viva Engage banner |
| Llm.RecapDeployment / DecisionDeployment | Empty / empty. The first is the chat deployment that writes chapter recaps ("Recap so far"; e.g. `model-router`, empty = the main Deployment); the second is the Microsoft Decision deployment that scores whether each recap is supported by that chapter's speech alone (e.g. `decision-1.1`, empty = no automatic check, a person confirms at approval). Microsoft Foundry only |
| Llm.CopilotCliPath / CopilotModel | CLI autodetection / default model if unset |
| Llm.SingleCallCharBudget | `12000`; character budget for Standard splitting, not a token limit |
| Dictionary | `[]`; proper nouns for ASR phrase lists and unsupported-token checks |
| AudioRepair | Automatic sound repair (`Enabled`, `PythonExe`, `AutoSetup`, `Adapt`, `Device`) and left/right level matching (`BalanceChannels`). On Windows ARM64, `Arm64Native=auto` (default) prefers native CPU; `off` uses x64 emulation for CPU. See "Sound pre-check and automatic repair" in the [technical reference](technical-reference.md) |

Example: another port, no AI selection (Speech still needs configuration).

```powershell
$env:VideoCreator__Port = '18765'
$env:VideoCreator__OpenBrowser = 'false'
$env:VideoCreator__LocalOnly = 'true'
dotnet run --project src\VideoCreator.App -c Release
```

Variables apply to that PowerShell process and its children; reset in a new terminal. `VideoCreator__Asr__Provider=none` disables ASR for screen inspection, not normal subtitle generation.

To compare modes, generate a series of at least three episodes with the same source, settings and cache conditions at `1` and `2`, then compare total preview time (`stage_seconds.preview` on the job, in seconds). Speedup depends on the PC's load, so the default remains `1`. Final export concurrency is configured separately in the table above. Within each export, preparing posting text overlaps video processing; image generation and finalizing output files wait for the video to pass automatic checks.

## Setting lifetimes

- MAI-Transcribe-2.5 is used through a [Speech resource in a supported region](https://learn.microsoft.com/azure/ai-services/speech-service/mai-transcribe), not a separate model deployment. Captions use the Speech of the same Microsoft Foundry resource, so there is no separate connection setting (the model is `Asr.Model`). The Foundry test and save also check caption transcription and show the model that answered. Unsupported regions fall back to standard, so check the model reported by the test. Billing is usage-based; Azure budget alerts are not hard spending caps.
- UI LLM selection and Foundry/Copilot connections persist in `DataDir/ai-settings.json` across restart and override startup configuration. Connections save only after a passing test; removing one restores startup configuration. A separate Speech connection saved by an older version is ignored and dropped on the next save. Keys/tokens use Windows DPAPI; unsupported OSes refuse secret storage.
- UI project-location changes persist in Store settings and override startup configuration.
- Patterns/generation options persist per project, restore after restart, and are recorded in Job.Options on generation.
- Last workflow stage/job/edit-plan/export is saved in Project.WorkflowState; invalid references fall back.
- BrandKit uses shared Store; BGM is library/project scoped; image creation on/off belongs to Project.
- Presets load at startup; restart after file edits.

## HTTP contract

- Default base URL `http://127.0.0.1:8765`; prefix every route below with `/api`.
- JSON uses `snake_case`; enums are strings. Shared [Json](../../src/VideoCreator.Core/Json.cs), [Models](../../src/VideoCreator.Core/Models/Models.cs).
- Writes require `X-VideoCreator: 1`; JSON requires `Content-Type: application/json`.
- GET/HEAD do not need that header. It is a cross-site-write guard, not authentication/API key.
- Normal errors: `{ "error": { "code": "...", "message": "...", "detail": ... } }`. Handle HTTP status and code. Under `/api`, a missing header (`E-CSRF`), malformed JSON (`E-VALIDATION`), an unknown route (`E-NOT-FOUND`) or method (`E-METHOD`) use the same shape; only a Host rejection is plain text.
- Async export `202` means accepted, not finished; poll returned render ID.
- General limit 64 MiB. **Video uploads remove the route-specific limit**, buffer multipart temporarily, then copy. BGM raises HTTP body limit to 2000 MiB (up to 20 tracks), with a separate multipart parser limit. Do not assume other routes are unlimited.

## Routes

[Api.cs](../../src/VideoCreator.App/Api.cs) is authoritative for handlers/request records. `{id}` identifies each resource.

| Area | Method / route | Behavior |
|---|---|---|
| Diagnostics | GET `/health` | FFmpeg/missing filters/ASR/LLM/models; configuration/detection, not guaranteed cloud connectivity |
| Settings | GET / PUT `/settings` | Read / switch LLM, e.g. `{"llm_provider":"none"}` |
| Output file name | PUT `/settings/export-file-name` | Save with `{"template":"{main_title} - {subtitle}.mp4"}`. `export_file_name` in `GET /settings` includes the saved format, default and example. Invalid formats return 400 |
| Foundry connection | POST `/settings/ai/foundry/test`, PUT / DELETE `/settings/ai/foundry` | `{"endpoint":"https://<resource>.cognitiveservices.azure.com/","deployment":"…","embedding_deployment":"…","image_deployment":"…","auth":"entra","tenant_id":"<tenant-guid>"}`; auth is `entra` or `key` (`api_key`). Tests chat, embeddings if given, and caption transcription (one second of synthetic silence); a failing caption step fails the test. Captions have no connection of their own and use this resource. Blocked when LLM-disabled mode is forced |
| Copilot connection | POST `/settings/ai/copilot/models`, POST `/settings/ai/copilot/test`, PUT / DELETE `/settings/ai/copilot` | `{"auth":"user","model":"…","reasoning_effort":"…","context_tier":"default"}` (`auth` is `user` / `token`; token auth uses `github_token`). models lists selectable models, test checks the connection without saving, PUT saves only when the test passes. Not available when LLM use is fixed off |
| Azure resource list | POST `/settings/ai/azure/resources` | `{"tenant_id":"<tenant-guid>"}` (optional). Reads ARM with the signed-in Entra ID identity and returns `subscriptions`, `accounts` (`endpoint`, `speech`, `foundry`, `key_auth_disabled`, `custom_domain`, `can_transcribe`/`can_chat`/`can_embed`; `null` when permissions cannot be read) and `issues` (subscriptions that could not be listed). Never reads keys. Failures return 422 (`arm_unauthorized`/`arm_forbidden`/`entra_signin`, etc.) |
| Settings drafts | GET `/settings/drafts`; PUT/DELETE `/settings/drafts/{foundry\|copilot\|projects_dir}` | Unapplied Settings input. GET returns only sections with a draft. PUT trims text, stores empty as null, returns 422 above 2048 characters, drops out-of-range enum values, and returns the draft with `updated_at`. No key/token fields. DELETE returns 204 (404 for an unknown section). Drafts are never used for connections and are removed when save, forget or location change succeeds |
| Azure deployment list | POST `/settings/ai/azure/deployments` | `{"tenant_id":"…","account_id":"/subscriptions/…/providers/Microsoft.CognitiveServices/accounts/<name>"}`. Returns `deployments` (`name`, `model`, `chat`, `embeddings`, `provisioning_state`). Non-Cognitive Services IDs get 422 (`invalid_input`) before any request |
| Storage | GET `/settings/projects-dir` | path, source, configured_path, counts, move progress |
| Storage | POST `/settings/projects-dir/plan` | Preflight `{"path":"D:\\Videos\\VideoCreator","move":true}` |
| Storage | PUT `/settings/projects-dir` | Same body; change/move |
| Storage | POST `/projects/restore` | Restore projects this computer lacks from `.videocreator\state.json` in the projects folder; returns `scanned`, `restored`, `already_present`, `failed`, `missing_sources` (never overwrites existing projects) |
| Storage | POST `/projects/scan`, POST `/projects/import` | scan lists the project snapshots in the projects folder without importing them. import reads one with `{"folder":"…","mode":"add"}` (`mode` is `add` / `merge` / `overwrite`). 409 `E-PROJECTS-BUSY` while generation, export or card creation is running |
| Background | GET / PUT `/settings/background` | `{autostart:{supported,enabled,blocked},log_dir}`. PUT `{"autostart":true}` toggles starting at Windows sign-in (422 `E-UNSUPPORTED` outside Windows) |
| Activity | GET `/activity`, GET `/activity/events` | What the app is doing or has paused (generation, exports, previews, analysis). Each item has `state` (running / queued / paused), `target` (job ID / export ID), `actions` (pause / resume / cancel available now), `project_name` and `progress`. The latter is SSE |
| Patterns | GET `/presets` | Presets loaded at startup |
| Project | GET / POST `/projects` | List / create `{"name":"Project name"}` (409 when a folder with that name exists). With an empty `name`, `default_name` is used, numbered like "Name (2)" when taken |
| Project | GET / PATCH / DELETE `/projects/{id}` | Details (`resume_state` includes stage/IDs) / `{"name":"New name"}` (and/or `language`) / delete |
| Project | PUT `/projects/{id}/proper-nouns` | `{"proper_nouns":[{"display_text":"…","reading":"…","variants":["…"],"type":"…"}]}`; at most 100 |
| Project | GET `/projects/{id}/patterns` | Candidates and exports for each pattern (job) made in the project |
| Project | PUT `/projects/{id}/generation-settings` | Save pattern/options |
| Project | PUT `/projects/{id}/workflow-state` | Save `project` / `settings` / `job` / `candidates` / `exports` / `review` / `render`; `exports` requires `job_id` and Job `ready` / `done` |
| Asset | POST `/projects/{id}/assets` | `{"path":"C:\\Videos\\talk.mp4"}` (optional `meeting_recording`); no copy |
| Asset | POST `/projects/{id}/assets/upload` | Copy video from multipart `file` (the first file is used). Another video with the same file name is saved as "Name (2)"; an existing source is never overwritten |
| Rights | POST `/projects/{id}/rights` | `{"asset_id":"...","confirmed":true}` |
| Estimate | GET `/projects/{id}/estimate?preset=P4` | Scope-specific transmission/unit-price estimates |
| Asset | PATCH `/assets/{id}` | role, speaker, sync_offset, clear_speaker, pip_scenes, audio_ref, meeting_recording, keep_participants |
| Asset | GET `/assets/{id}/audio-health` | Sound check made at import (after repair, the repaired result) |
| Speaker introductions | POST `/assets/{id}/speaker-scene`, POST `/assets/{id}/speaker-people`, GET `/assets/{id}/speaker-regions?t=sec` | Local face detection: find a scene where each speaker's region shows a face (`{"duration":…,"regions":[{x,y,width,height}]}`) / detect the speakers (`{"duration":…,"time":…}`) / return the person boxes at a time. Changes no settings. 503 `E-FACE-MODEL` without the face model, 422 `E-SPEAKER-INTRO` for invalid input |
| Body range | POST `/projects/{id}/body-trim/analyze`, PUT `/projects/{id}/body-trim`, GET `/assets/{id}/source-preview` | Analyze the main video and propose body edit points; save `{"mode":"off\|manual\|auto","asset_id":"…","start":…,"end":…}` (all errors use `E-TRIM-RANGE`); play the source to check edit points |
| Transcript | GET / PATCH `/assets/{id}/transcript` | Read / `{"edits":[{"word_id":"...","text":"Correction"}]}` |
| Audio | GET `/bgm?project_id=...` | Library/project tracks; `analysis` (lufs, lra, start, end, bpm, onset_rate, brightness, energy, short_term) |
| Audio | POST `/projects/{id}/bgm` | Multipart file(s), max 20; `rights_confirmed`. Analyze on registration. 201 `{tracks, skipped}`; unreadable / <5-second tracks skipped with reasons |
| Audio | DELETE `/projects/{id}/bgm/{bgmId}` | Unregister and delete file; 409 `E-BGM-IN-USE` when referenced |
| OS | POST `/dialogs/folder` | `{"initial_path":"...","title":"..."}` (`title` optional, dialog heading). The dialog opens in front; cancel `{"path":null}` |
| Cards | POST `/projects/{id}/scene-cards` | asset_id **or** brand_path (exclusive), count 2–6, default 4, optional `replace`; 201 |
| Cards | PUT `/projects/{id}/scene-cards/settings` | `{"make":true}` enables images for future generation |
| Cards | GET `/projects/{id}/scene-cards/{index}` | Extracted image, zero-based |
| BrandKit | GET / PUT / DELETE `/brandkit` | Shared registration; PUT paths, rights_confirmed, card_sec, upscale |
| BrandKit | POST `/brandkit/enhance` | Start enhancement of registered clips (202) |
| Generation | POST `/projects/{id}/jobs` | preset_ids, instruction, options, optional derived_from_job_id; 202 `{job_id, cost, companion_job_id, job_ids}` |
| Job | GET `/jobs/{id}` | State, candidate IDs, warnings; `first_preview_id` once the first video of a multi-video job is ready |
| Job | DELETE `/jobs/{id}` | Delete a pattern (job) with its candidates, edit plans and exports; 409 `E-JOB-BUSY` while generating or exporting |
| Job | POST `/jobs/{id}/cancel` | 202 means accepted. Queued and paused jobs cancel immediately; running jobs become `cancelled` after stopping (check GET/SSE). |
| Job | POST `/jobs/{id}/pause`, POST `/jobs/{id}/resume` | Pause (a queued job leaves the line; a running one stops at its next safe point and becomes `paused`; kept across restarts) / put back in line (finished steps are reused). 202; otherwise 409 `E-NOT-RUNNING` / `E-NOT-PAUSED` |
| Job | GET `/jobs/{id}/events` | SSE/EventSource stage/progress; `first_preview_id` when the first video becomes playable |
| Candidates | GET `/jobs/{id}/candidates` | candidate, review_available (can be reviewed and edited), preview, preview_url, preview_stale, approval, export, final_render_id, final_render_stale |
| Approval | PUT `/jobs/{id}/candidates/{candidateId}/approval` | `{"approved":true}`; false revokes. Attempts to review, edit, approve or export a pending candidate return 409 `E-JOB-NOT-READY` |
| Batch | POST `/jobs/{id}/exports` | `{"candidate_ids":["..."],"pattern_names":{"P4":"Highlight clip (long → 30 s)"}}` (`pattern_names` is optional: names the destination pattern folder with the on-screen display name; omitted or invalid names fall back to the preset name); 202 after all validated. Any invalid candidate starts nothing; returns first applicable single-export code (`E-NOT-APPROVED`, `E-PLAN-STALE`, 422 `E-IMAGE-CONFIG`, 422 `E-QA-HARDFAIL`, `E-EXPORT-BUSY`) plus per-candidate `code` / `reason` |
| Regeneration | POST `/jobs/{id}/regenerate` | instruction, exclude_candidate_ids; reselect excluding prior candidates |
| Edit | GET / PATCH `/editplans/{id}` | Plan/plan QA; edit with ops |
| QA review | PUT `/editplans/{id}/qa/approval` | `plan_hash`, `checks:[{check_id,result_hash}]`, `approved`, optional `approve_all`; individual review/revocation or bulk content approval |
| Auto repair | POST `/editplans/{id}/qa/repair`, POST `/editplans/{id}/qa/repair/{repairId}/undo` | Repairs the QA findings in `{"check_ids":[…]}` (optional), rules first and then the configured LLM, and re-checks with plan QA. undo restores only when the plan has not been edited since (otherwise 409 `E-PLAN-STALE`) |
| Optimize | POST `/editplans/{id}/optimize` | `{"section":"all"}` (`telops` / `scenes` / `chapters` / `names` / `sfx` / `demo`) optimizes the AI analysis results; 422 `E-LLM-NOT-CONFIGURED` without an LLM |
| Preview | POST `/editplans/{id}/preview` | Rebuild plan preview |
| Preview | GET `/editplans/{id}/preview/progress` | running, progress, step |
| Direct output | POST `/editplans/{id}/render` | Body optional; `{"pattern_name":"..."}` sets the destination pattern folder name (on-screen display name). Validate candidate approval → approval PlanHash match → image deployment configuration → hard plan QA → export busy → free disk space; accept individual export (202 `{render_id}`) |
| Render | GET `/renders/{id}` | queued / rendering / paused / done / stale (invalidated by a plan change) / failed / cancelled etc. |
| Render | POST `/renders/{id}/cancel` | Cancel a queued, paused or rendering export (rendering stops and nothing is published; 409 `E-NOT-QUEUED` once finished) |
| Render | POST `/renders/{id}/pause`, POST `/renders/{id}/resume` | Pause a queued or rendering export (partial files are discarded; kept across restarts) / put it back in line (renders from the start). 200; otherwise 409 `E-NOT-QUEUED` / `E-NOT-PAUSED` |
| Artifacts | GET `/renders/{id}/artifacts` | Completed export `path` (absolute), `available`, `files:[{key,path,available,preview_type}]`; types `video` / `image` / `text`, unsupported omitted. Recorded outputs only; does not generate posting text |
| Files | GET `/renders/{id}/files/{key}` | Output-key file; video supports Range |
| Preview | GET `/renders/{id}/files/{key}/preview` | Text `{text,truncated}`, first 65,536 characters; unsupported 422, missing 404, stale 409 |
| Post | GET / POST `/renders/{id}/post` | GET only returns the saved copy (read-only; 404 `E-POST-NOT-MADE` if none); POST creates and saves it, replacing an existing one with an alternative. UI checks saved-file existence and explicitly calls POST when absent |
| OS | POST `/renders/{id}/open-folder` | Select completed file in Explorer (Finder on macOS); 202. Missing 404, launch failure 500 `E-OPEN-FOLDER`, other than Windows and macOS 501 `E-PLATFORM` |
| Media | GET `/media/{renderId}` | Primarily preview video; Range supported |
| Layout | GET `/projects/{id}/layouts` | Optional `?orientation=auto\|portrait\|landscape` (default: the saved generation setting). Array per preset: `preset_id, planner, width, height, captions, beats:[{kind,sec,speaker,boxes:[{slot,asset_id,shape,x,y,w,h,backdrop}]}], issues, face_basis`. Geometry uses the generation calculations/current roles/scenes/cached faces; sec is illustrative, null asset_id is an example asset. Issues include `need_screen`, `no_scenes`, `many_screens`, `only_main`, `auto_screen`, `auto_speaker`, `one_camera`, `implicit_main`, `no_place` |
| Audio | GET `/bgm/shared` | Shared tracks (`source: "shared"`). Included in project `/bgm` when generation setting `use_shared_bgm` is true (default); same-name project tracks win |
| Audio | POST `/bgm/shared` | Same multipart format as project BGM; saves under app data `bgm` |
| Audio | DELETE `/bgm/shared/{bgmId}` | Removes file; 409 `E-BGM-IN-USE` if any project's plan references it |
| Audio | POST `/projects/{id}/bgm/{bgmId}/share` | Promote project track, keeping ID and moving file to app data. Same-name conflict: 409 `E-BGM-EXISTS` |
| PiP | POST `/assets/{id}/pip-scenes` | Local scene detection returns asset-time `[{t0,t1,kind,suggested,slides,coverage}]`; kind `slide` / `fullscreen` / `screen`. slides lists numbers visible ≥0.5 s; suggested is a recommendation, not saved permission |
| PiP | GET `/assets/{id}/frame?t=seconds` | JPEG from registered footage for scene review |
| PiP | PATCH `/assets/{id}` | `{"pip_scenes":[{"t0":34,"t1":38}]}` saves authorized intervals: ≤500, finite, within footage, positive length, nonoverlapping. Empty clears; P11 requires one main and one screen |
| PiP | POST `/assets/{id}/deck` | Multipart .pptx/.ppsx/.ppt/.pps or image ZIP; outputs 3840 px PNGs and returns asset with `deck` / `slide_spans`. PowerPoint on Windows, otherwise LibreOffice (`VIDEOCREATOR_SOFFICE`); click builds have `slides[].step`. Missing converter/failure: 422 `E-DECK`; source `powerpoint` / `libreoffice` / `images` |
| PiP | DELETE `/assets/{id}/deck` | Remove slide originals; later generation uses recorded frames |
| PiP | GET `/assets/{id}/slides/{n}` | Slide n JPEG thumbnail, width 480 |

`pip_scenes` authorizes ranges; it does not force every range to appear. P11 intersects speech, avoids faces/subtitles and switches to full-screen slides if too small or faces unknown. Failed synchronization: `E-PIP-SYNC`; missing/nonoverlapping scenes: `E-PIP-SCENES`. Changing the main asset clears all sync values, including manual ones; generate again.

Stepwise meeting-recording delays use `sync_method: "audio-map"` with `sync_map:[{"t":…,"d":…}]`: at main time t, secondary footage is d seconds late. `sync_offset` is the median. Generation detects `pip_content:{"x","y","w","h"}` in secondary pixels; saving scenes again clears it for redetection.

Slide matching samples at 2 fps, accepting correlation ≥0.85 and ≥0.2 above another slide. `slide_spans` replaces matched intervals only, splitting on slide changes; continuous identical geometry counts as one shortest-shot QA shot. `screen.main_min_scale` is 0.5–1 (P11: 0.72); `telop.caption.avoid_faces` moves captions away from faces/slides and `allow_outside_safe` permits leaving the safe zone. Render `notes` report final-export screen-upscaling decisions/measurements. Project BGM lists include shared tracks when enabled, and always include shared tracks already referenced by a plan.

See [Api.cs](../../src/VideoCreator.App/Api.cs) for BGM multipart rights fields. Path APIs/OS dialogs serve a single local user, not general remote automation.

QA review uses the plan GET `plan_hash` and each check's `review_hash`. Individual review only records check review; `approved: false` revokes it. Bulk sends `approved: true`, `approve_all: true` and every performed check, including already approved ones. It approves all captions, cards and ticker items, refreshes existing candidate approval, then reevaluates and approves the performed results. It does not newly approve an unapproved candidate. A changed plan invalidates old previews; other failures and export constraints remain. Empty, duplicate, unknown, unrun or incomplete bulk targets return 422; changed plans/results or an active export return 409, without partial saves.

## Job.Options

| Key | Values/constraints |
|---|---|
| scope | economy / balanced / full (default balanced) |
| bgm | auto / none / scene (automatic per-scene selection from project tracks, otherwise built-ins) / track ID |
| sfx / tsukkomi | bool; AI reactions used by P3 |
| tsukkomi_style | `auto` (default) / `telop` / `card`. telop overlays without pausing; card freezes 2–3 seconds after an utterance, using image/panel, text, dedicated BGM. Auto cards require completed speech, no dependent reply next, ≥8 seconds from main-content edges/other cards/opening, and total cards ≤10% of main duration; otherwise overlays. Other values: 422 |
| parts / part_minutes | 2–20 parts **or** 1–60 minutes per part; mutually exclusive; both null means shorts |
| opening / closing / scene_cards | bool; checks usable shared registrations |
| mask_words | Array of words to mask (up to 20 words, 30 characters each) |
| short_count | Maximum candidates a Shorts pattern proposes (1–30, default 3). Other patterns always present 3 |
| orientation | `auto` (default: 1920×1080 when the main video is landscape, otherwise 1080×1920) / `portrait` / `landscape` |
| scene_descriptions / program_name / today_agenda | Always-visible topic strip, program name at its right end (up to 40 characters), agenda shown right after the opening |
| chapter_recap | Chapter recaps (default false). At the end of each chapter (30 seconds or longer) adds an animated "Recap so far" board of about 10 seconds (title, a diagram of 2–4 points, a one-sentence summary). Written only from that chapter's speech, with a verbatim quote as evidence for every point. Cannot be exported until approved. Not used for shorts |
| people_focus | bool. Center people in landscape conversation videos (default false) |
| speech_clarity | bool. Before generation, remove noise and room echo around the voice with AI so it is easier to hear (default false; needs the audio repair component) |
| audio_gap_cut / audio_gap_ids | Handling of recording dropouts: `keep` (default) / `all` / `selected` (only those in `audio_gap_ids`) |
| reuse_analysis | bool (default true). false redoes the analysis of the same source from scratch |
| make_engage_image / engage_image_deployment | Whether to create the Viva Engage image, and the image deployment name (up to 200 characters) |

Both the UI and the API accept several patterns in `preset_ids`. Each non-Shorts pattern is generated as a separate job in order (only one Shorts pattern), and the response lists every job ID in `job_ids`. It is not an API that compares several presets within one job.

## Editing operations

PATCH `/editplans/{id}` with `{"ops":[...]}`. Follow [PlanEditor](../../src/VideoCreator.Core/Planning/PlanEditor.cs) and API restrictions.

| op | Additional keys |
|---|---|
| replace_text | target (telop ID), text |
| set_enabled | target, enabled |
| set_type_enabled | type (caption/emphasis/headline/hook/counter/sfx/tsukkomi/opening/speaker/card/closing), enabled. tsukkomi affects reaction overlays/cards; card affects non-reaction transitions |
| approve / approve_all_tsukkomi | First requires target |
| set_bgm / set_sfx | First target (track ID = whole-video track / none / scene = reselect automatically); second enabled |
| set_bgm_cue | target = scene ID (`bgm1`…), text = track ID / none / auto |
| set_bgm_trim | target = scene ID, value = scene track gain (dB, −12–+6) |
| set_bgm_level | type = `ld` (voice minus BGM while speaking, 10–30 LU) / `gap` (BGM without voice, −30–0 LU relative to voice), value |
| set_insert_enabled | target (insert ID), enabled |
| replace_card_text | target, text (≤20 characters) |
| approve_card / approve_all_cards | First requires target |
| approve_all_review_items | Approve every unapproved telop, card and ticker item |
| set_telop_time | target (telop ID), value = start sec, value2 = end sec (within the body, at least 0.3 s) |
| set_clip_transition | target (clip ID), value = cross-fade sec (0–1; 0 = cut) |
| set_chapter_title / set_program_name | The former takes target (`agenda:N` / `scene:N` / `series:N`) and text; the latter text (up to 30 characters) |
| set_proper_nouns | text (one word per line; up to 100 items, 30 characters each) |
| set_sfx_event / delete_sfx_event | target = sound effect index (from 0). The former takes value = gain (dB, −30 to +6) |
| set_shout | target (caption ID), enabled. Makes a variety (P1, P3) caption a retort in the bigger face with a sound effect at its start (off removes them) |
| approve_ticker / set_ticker_enabled / replace_ticker_text / approve_all_ticker | News ticker items: target, enabled, text |
| set_demo_title / set_demo_step | Demo video title / step title with the step number as target (up to 30 characters) |
| adjust | edge=start/end, delta; UI start+1 = previous sentence, end+1 = next |
| replan | Replan current candidate range |

API rejects series `adjust` / `replan`, and P5 (beat sync) `set_bgm` other than `none`. Transcript PATCH corrects cached words, not all existing EditPlans. UI subsequently requests replan: observe series restrictions.

## Local API example

Requires speech footage and working ASR settings; may transmit externally/incur charges. Replace the source path.

```powershell
$base = 'http://127.0.0.1:8765/api'
$headers = @{ 'X-VideoCreator' = '1' }
$p = Invoke-RestMethod "$base/projects" -Method Post -Headers $headers `
  -ContentType 'application/json' -Body '{"name":"First API project"}'
$a = Invoke-RestMethod "$base/projects/$($p.id)/assets" -Method Post -Headers $headers `
  -ContentType 'application/json' -Body '{"path":"C:\\Videos\\talk.mp4"}'
Invoke-RestMethod "$base/projects/$($p.id)/rights" -Method Post -Headers $headers `
  -ContentType 'application/json' -Body (@{ asset_id=$a.id; confirmed=$true } | ConvertTo-Json)
$j = Invoke-RestMethod "$base/projects/$($p.id)/jobs" -Method Post -Headers $headers `
  -ContentType 'application/json' -Body '{"preset_ids":["P4"],"options":{"scope":"balanced"}}'
Invoke-RestMethod "$base/jobs/$($j.job_id)"
```

After `status=ready`, fetch candidates and review in the UI. Approval/batch examples: [exports.http](../../src/VideoCreator.App/exports.http). Progress: [progress.http](../../src/VideoCreator.App/progress.http); storage: [projects-dir.http](../../src/VideoCreator.App/projects-dir.http); cards: [scene-cards.http](../../src/VideoCreator.App/scene-cards.http).
---

