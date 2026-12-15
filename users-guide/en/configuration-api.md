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
| Asr.Provider / Locale / Model | `azure` / `ja-JP` / `MAI-Transcribe-2.5`; ASR is enabled when the provider is azure and a Microsoft Foundry connection exists (same destination and sign-in as Foundry; there is no separate endpoint setting. `Asr.Endpoint` is a verification-only override that pins the destination and is not set normally). For app generation, project `language` overrides Locale. |
| Llm.TenantId | Azure Identity default if unset; tenant for Entra ID. The UI-saved connection takes precedence |
| Llm.Provider | `azure-openai`: `azure-openai` / `copilot` / `none` |
| Llm.Endpoint / Deployment | Empty / `gpt-chat-latest`; use your deployment name |
| Llm.CopilotCliPath / CopilotModel | CLI autodetection / default model if unset |
| Llm.SingleCallCharBudget | `12000`; character budget for Standard splitting, not a token limit |
| Dictionary | `[]`; proper nouns for ASR phrase lists and unsupported-token checks |

Example: another port, no AI selection (Speech still needs configuration).

```powershell
$env:VideoCreator__Port = '18765'
$env:VideoCreator__OpenBrowser = 'false'
$env:VideoCreator__LocalOnly = 'true'
dotnet run --project src\VideoCreator.App -c Release
```

Variables apply to that PowerShell process and its children; reset in a new terminal. `VideoCreator__Asr__Provider=none` disables ASR for screen inspection, not normal subtitle generation.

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
| Foundry connection | POST `/settings/ai/foundry/test`, PUT / DELETE `/settings/ai/foundry` | `{"endpoint":"https://<resource>.cognitiveservices.azure.com/","deployment":"…","embedding_deployment":"…","image_deployment":"…","auth":"entra","tenant_id":"<tenant-guid>"}`; auth is `entra` or `key` (`api_key`). Tests chat, embeddings if given, and caption transcription (one second of synthetic silence); a failing caption step fails the test. Captions have no connection of their own and use this resource. Blocked when LLM-disabled mode is forced |
| Azure resource list | POST `/settings/ai/azure/resources` | `{"tenant_id":"<tenant-guid>"}` (optional). Reads ARM with the signed-in Entra ID identity and returns `subscriptions`, `accounts` (`endpoint`, `speech`, `foundry`, `key_auth_disabled`, `custom_domain`, `can_transcribe`/`can_chat`/`can_embed`; `null` when permissions cannot be read) and `issues` (subscriptions that could not be listed). Never reads keys. Failures return 422 (`arm_unauthorized`/`arm_forbidden`/`entra_signin`, etc.) |
| Settings drafts | GET `/settings/drafts`; PUT/DELETE `/settings/drafts/{foundry\|copilot\|projects_dir}` | Unapplied Settings input. GET returns only sections with a draft. PUT trims text, stores empty as null, returns 422 above 2048 characters, drops out-of-range enum values, and returns the draft with `updated_at`. No key/token fields. DELETE returns 204 (404 for an unknown section). Drafts are never used for connections and are removed when save, forget or location change succeeds |
| Azure deployment list | POST `/settings/ai/azure/deployments` | `{"tenant_id":"…","account_id":"/subscriptions/…/providers/Microsoft.CognitiveServices/accounts/<name>"}`. Returns `deployments` (`name`, `model`, `chat`, `embeddings`, `provisioning_state`). Non-Cognitive Services IDs get 422 (`invalid_input`) before any request |
| Storage | GET `/settings/projects-dir` | path, source, configured_path, counts, move progress |
| Storage | POST `/settings/projects-dir/plan` | Preflight `{"path":"D:\\Videos\\VideoCreator","move":true}` |
| Storage | PUT `/settings/projects-dir` | Same body; change/move |
| Storage | POST `/projects/restore` | Restore projects this computer lacks from `.videocreator\state.json` in the projects folder; returns `scanned`, `restored`, `already_present`, `failed`, `missing_sources` (never overwrites existing projects) |
| Patterns | GET `/presets` | Presets loaded at startup |
| Project | GET / POST `/projects` | List / create `{"name":"Project name"}` (409 when a folder with that name exists). With an empty `name`, `default_name` is used, numbered like "Name (2)" when taken |
| Project | GET / PATCH / DELETE `/projects/{id}` | Details (`resume_state` includes stage/IDs) / `{"name":"New name"}` / delete |
| Project | PUT `/projects/{id}/generation-settings` | Save pattern/options |
| Project | PUT `/projects/{id}/workflow-state` | Save `project` / `settings` / `job` / `candidates` / `exports` / `review` / `render`; `exports` requires `job_id` and Job `ready` / `done` |
| Asset | POST `/projects/{id}/assets` | `{"path":"C:\\Videos\\talk.mp4"}`; no copy |
| Asset | POST `/projects/{id}/assets/upload` | Copy video from multipart `file`. Another video with the same file name is saved as "Name (2)"; an existing source is never overwritten |
| Rights | POST `/projects/{id}/rights` | `{"asset_id":"...","confirmed":true}` |
| Estimate | GET `/projects/{id}/estimate?preset=P4` | Scope-specific transmission/unit-price estimates |
| Asset | PATCH `/assets/{id}` | role, speaker, sync_offset, clear_speaker |
| Transcript | GET / PATCH `/assets/{id}/transcript` | Read / `{"edits":[{"word_id":"...","text":"Correction"}]}` |
| Audio | GET `/bgm?project_id=...` | Library/project tracks; `analysis` (lufs, lra, start, end, bpm, onset_rate, brightness, energy, short_term) |
| Audio | POST `/projects/{id}/bgm` | Multipart file(s), max 20; `rights_confirmed`. Analyze on registration. 201 `{tracks, skipped}`; unreadable / <5-second tracks skipped with reasons |
| Audio | DELETE `/projects/{id}/bgm/{bgmId}` | Unregister and delete file; 409 `E-BGM-IN-USE` when referenced |
| OS | POST `/dialogs/folder` | `{"initial_path":"...","title":"..."}` (`title` optional, dialog heading). The dialog opens in front; cancel `{"path":null}` |
| Cards | POST `/projects/{id}/scene-cards` | asset_id **or** brand_path (exclusive), count 2–6, default 4 |
| Cards | PUT `/projects/{id}/scene-cards/settings` | `{"make":true}` enables images for future generation |
| Cards | GET `/projects/{id}/scene-cards/{index}` | Extracted image, zero-based |
| BrandKit | GET / PUT / DELETE `/brandkit` | Shared registration; PUT paths, rights_confirmed, card_sec, upscale |
| BrandKit | POST `/brandkit/enhance` | Start enhancement of registered clips |
| Generation | POST `/projects/{id}/jobs` | preset_ids, instruction, options |
| Job | GET `/jobs/{id}` | State, candidate IDs, warnings |
| Job | POST `/jobs/{id}/cancel` | 202 means accepted. Queued jobs cancel immediately; running jobs become `cancelled` after stopping (check GET/SSE). |
| Job | GET `/jobs/{id}/events` | SSE/EventSource stage/progress |
| Candidates | GET `/jobs/{id}/candidates` | candidate, preview, preview_url, approval, export, final_render_id |
| Approval | PUT `/jobs/{id}/candidates/{candidateId}/approval` | `{"approved":true}`; false revokes |
| Batch | POST `/jobs/{id}/exports` | `{"candidate_ids":["..."],"pattern_names":{"P4":"Highlight clip (long → 30 s)"}}` (`pattern_names` is optional: names the destination pattern folder with the on-screen display name; omitted or invalid names fall back to the preset name); 202 after all validated. Any invalid candidate starts nothing; returns first applicable single-export code (`E-NOT-APPROVED`, `E-PLAN-STALE`, 422 `E-QA-HARDFAIL`, `E-EXPORT-BUSY`) plus per-candidate `code` / `reason` |
| Regeneration | POST `/jobs/{id}/regenerate` | instruction, exclude_candidate_ids; reselect excluding prior candidates |
| Edit | GET / PATCH `/editplans/{id}` | Plan/plan QA; edit with ops |
| QA review | PUT `/editplans/{id}/qa/approval` | `plan_hash`, `checks:[{check_id,result_hash}]`, `approved`, optional `approve_all`; individual review/revocation or bulk content approval |
| Preview | POST `/editplans/{id}/preview` | Rebuild plan preview |
| Preview | GET `/editplans/{id}/preview/progress` | running, progress, step |
| Direct output | POST `/editplans/{id}/render` | Body optional; `{"pattern_name":"..."}` sets the destination pattern folder name (on-screen display name). Validate candidate approval → approval PlanHash match → hard plan QA → export busy; accept individual export |
| Render | GET `/renders/{id}` | queued / rendering / done / failed / cancelled etc. |
| Render | POST `/renders/{id}/cancel` | Cancel queued only |
| Artifacts | GET `/renders/{id}/artifacts` | Completed export `path` (absolute), `available`, `files:[{key,path,available,preview_type}]`; types `video` / `image` / `text`, unsupported omitted. Recorded outputs only; does not generate posting text |
| Files | GET `/renders/{id}/files/{key}` | Output-key file; video supports Range |
| Preview | GET `/renders/{id}/files/{key}/preview` | Text `{text,truncated}`, first 65,536 characters; unsupported 422, missing 404, stale 409 |
| Post | GET / POST `/renders/{id}/post` | GET only returns the saved copy (read-only; 404 `E-POST-NOT-MADE` if none); POST creates and saves it, replacing an existing one with an alternative. UI checks saved-file existence and explicitly calls POST when absent |
| OS | POST `/renders/{id}/open-folder` | Select completed file in Explorer; missing 404, launch failure 500 `E-OPEN-FOLDER`, non-Windows 501 `E-PLATFORM` |
| Media | GET `/media/{renderId}` | Primarily preview video; Range supported |
| Layout | GET `/projects/{id}/layouts` | Array per preset: `preset_id, planner, width, height, captions, beats:[{kind,sec,speaker,boxes:[{slot,asset_id,shape,x,y,w,h,backdrop}]}], issues, face_basis`. Geometry uses the generation calculations/current roles/scenes/cached faces; sec is illustrative, null asset_id is an example asset. Issues include `need_screen`, `no_scenes`, `many_screens`, `only_main`, `auto_screen`, `auto_speaker`, `one_camera`, `implicit_main`, `no_place` |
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
| mask_words | Array of words to mask |

The UI selects one pattern. Even though API preset_ids is an array, the pipeline uses its first item; do not treat it as multipreset comparison in one generation.

## Editing operations

PATCH `/editplans/{id}` with `{"ops":[...]}`. Follow [PlanEditor](../../src/VideoCreator.Core/Planning/PlanEditor.cs) and API restrictions.

| op | Additional keys |
|---|---|
| replace_text | target (telop ID), text |
| set_enabled | target, enabled |
| set_type_enabled | type (caption/emphasis/headline/sfx/tsukkomi/opening/card/closing), enabled. tsukkomi affects reaction overlays/cards; card affects non-reaction transitions |
| approve / approve_all_tsukkomi | First requires target |
| set_bgm / set_sfx | First target (track ID = whole-video track / none / scene = reselect automatically); second enabled |
| set_bgm_cue | target = scene ID (`bgm1`…), text = track ID / none / auto |
| set_bgm_trim | target = scene ID, value = scene track gain (dB, −12–+6) |
| set_bgm_level | type = `ld` (voice minus BGM while speaking, 10–30 LU) / `gap` (BGM without voice, −30–0 LU relative to voice), value |
| set_insert_enabled | target (insert ID), enabled |
| replace_card_text | target, text (≤20 characters) |
| approve_card / approve_all_cards | First requires target |
| adjust | edge=start/end, delta; UI start+1 = previous sentence, end+1 = next |
| replan | Replan current candidate range |

API rejects series `adjust` / `replan`, and P5 `set_bgm`. Transcript PATCH corrects cached words, not all existing EditPlans. UI subsequently requests replan: observe series restrictions.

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

