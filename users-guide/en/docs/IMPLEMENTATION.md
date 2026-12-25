# VideoCreator implementation and verification report

<!-- language-nav -->
[日本語](../../../docs/IMPLEMENTATION.md) | [English](IMPLEMENTATION.md) | [한국어](../../ko/docs/IMPLEMENTATION.md) | [简体中文](../../zh-CN/docs/IMPLEMENTATION.md)
<!-- /language-nav -->

[Start](../start.md) / [Guide index](../README.md) / [Detailed overview](../overview.md) / [For engineers](../technical-reference.md)



- Target: [PRD.md](PRD.md), VC-PRD-001 v1.2.3; historical results and current rechecks are distinguished.
- Date: 2026-11-07; recheck 2026-11-08, AT-13–15 2026-11-09.
- Implementation: C#/.NET 10, ASP.NET Core Minimal API local web app, Fluent 2 Web Components v3.
- Environment: Windows 11 ARM64, FFmpeg N-128532 BtbN win-arm64 GPL, Azure Japan East.

## 1. Approach

### AI image for Viva Engage

On the Microsoft Foundry part of the Settings screen, choose or enter the deployment name of an image model (an OpenAI-compatible Images API such as GPT Image / FLUX-1.1-pro); deployments found through Azure Resource Manager can be picked as candidates. The Foundry connection supports both Entra ID and API keys. In the "AI image for Viva Engage" group of "3. Edit settings" on the "1 Edit settings" screen, a toggle alone chooses create / don't create. The default is "don't create", and the setting is saved in the project. Because the image is an export artifact, it is decided by the **project setting at export time** (`PipelineRunner.EngageImageSettings`), not by the value of the job that built the edit plan (enabling it after generation needs no regeneration). Even when chat uses Copilot, images use the Foundry connection. It cannot be generated in no-LLM mode.

The Viva Engage post created at export time is used as-is, with an instruction added for an anime-style, centered composition of "an MC and an employee excitedly talking about this topic" (this is the specified prompt). Some models such as FLUX understand only English, so the configured LLM first turns the specified prompt into an English scene description (no brand names or text) before sending (without an LLM, or on failure, the specified prompt is sent as-is). The size first requested is 5:1 at 1440×288; if a fixed-size-only model (GPT Image) rejects it with 400/422, it is re-requested at 1536×1024. Either way, aspect-preserving scaling and a center crop produce a **1000×200 px PNG**, and the specified prompt and the prompt actually sent are recorded in `.engage-image.json`. The video-clip thumbnail is not changed.

The artifacts are `<video name>.engage.png` (`engage_image`) and `<video name>.engage-image.json` (`engage_image_prompt`), which records the post, sent prompt, deployment name and dimensions. Both can be previewed and saved from the file list on the Deliverables screen. Regenerating the post also regenerates the image, which incurs extra charges (not included in the existing speech-recognition/chat estimates). Only the post text is sent to the configured destination; neither the video nor real photos of people are sent to the image model. Connection problems, model errors and image-conversion failures are reported explicitly, and a substitute thumbnail is never treated as success.

Verification: `EngageImageTests` checks, at the HTTP boundary, the requested size (5:1 first, with fallback to a fixed size), the English sent prompt and the specified prompt (post + added text), and converts a synthetic image with real FFmpeg and measures 1000×200 with ffprobe. `ProjectGenerationSettingsTests` checks persistence of the setting and that nothing is generated when disabled. Real-cloud image quality and the composition of people depend on the model output, so check the preview after generation.

Before integrating each PRD feature, **small standalone programs in spikes/** measured its thresholds. Afterwards, 67 unit/integration tests and real Edge + Azure E2E (`ui/e2e.mjs`, nine checks; `ui/e2e-v11.mjs`, 29) verified the implementation.

| Spike | Verification | Result | Discovery → design |
|---|---|---|---|
| [01-ingest](../../../spikes/01-ingest.cs) | ffprobe, VFR, rotation, invalid files, CFR proxies | All pass | MKV metadata does not reveal VFR → **detect it from packet timestamp differences**. |
| [02-signals](../../../spikes/02-signals.cs) | Shot boundaries (scdet), 100 ms loudness, silence, peaks | All pass, within ±0.1 seconds of ground truth | Standard FFmpeg scdet is sufficient instead of PySceneDetect, the PRD D-4 alternative. |
| [03-render](../../../spikes/03-render.cs) | ASS, blurred backgrounds, punch-ins, loudness, determinism, portrait sources | All pass | (1) cropdetect falsely passes → **measure text bounding boxes directly from raw pixels**. (2) One-pass loudnorm yields −17.3 LUFS; two-pass linear silently falls back to dynamic and yields −15.1 → **measure after export and loop audio-only corrections**. |
| [04-asr](../../../spikes/04-asr.cs) | Keyless Fast Transcription, word timings, diarization | CER 11.5%, speaker purity 97–99%, 125 seconds in 3.9 seconds | Numeral spelling, e.g. 一万→1万, dominates differences → **compare kanji and Arabic numerals by value**. |
| [05-llm-select](../../../spikes/05-llm-select.cs) | Microsoft Foundry Structured Outputs | Four candidates, all checks pass | Strict mode does not support `maxLength`/`minimum`/`maxItems`, per Microsoft Learn → **enforce constraints in code**. |
| [06-copilot-sdk](../../../spikes/06-copilot-sdk.cs) | GitHub Copilot SDK with OS-installed CLI | Pass | Agent sends intermediate and corrected JSON messages, with duration/interval-count violations → **extract latest complete JSON and apply the same validator**. |
| [07-make-long](../../../spikes/07-make-long.cs) | Generate a 64-minute Japanese video from an LLM script and TTS | 1,252 lines, 64 minutes | Used for performance and long-form splitting tests. |
| [24-mai-transcribe](../../../spikes/24-mai-transcribe.cs) | Transcription A/B: standard model vs MAI-Transcribe-2 (`enhancedMode` of the same API). Ground-truth script from 2-speaker TTS, clean audio and noisy audio (SNR 5 dB) | CER 13.5%→**12.1%**, word-time error p90 0.99 s→**0.32 s**, speaker purity under noise 85%→**96–100%**, processing 3.9 s→1.6 s | MAI wins on every metric → **MAI-Transcribe-2 becomes the caption default**. MAI rejects `maxSpeakers` with 400, and words are single characters with a fixed ~80 ms length → extend each word's end up to the next word's start (max 0.3 s) (voiced-span coverage 61%→97%) |

These sources are synthetic FFmpeg patterns + Azure TTS to avoid rights problems. Only §2.2 uses user-designated, explicitly transmission-authorized real footage. §2.3 uses fixed transcripts/synthetic FFmpeg media, not Azure.

## 2. Acceptance tests (PRD §14.1)

> **Note, PRD 1.2.3:** the following results use conditions from version 1.1 or earlier. Revised AT-01/AT-03 verdicts are in §2.1, AT-10 in §2.2, and AT-13–AT-15/latest quality gates in §2.3. See §17 verification for AT-16/AT-17 added in PRD 1.2.4. Partial synthetic/mock verification is not equivalent to full acceptance on the designated corpus and actual cloud.

| ID | Result | Evidence |
|---|---|---|
| AT-01 | ✅*1 | Three P4 candidates from a 64-minute Japanese two-speaker video in **193 seconds**, target ≤25 minutes. All pass hard QA, with four score axes and reasons. |
| AT-02 | ✅ | E2E export: ffprobe **1080×1920, 30.90 seconds**, loudnorm **−14.0 LUFS/−1.5 dBTP**. Integration test `Final_render_meets_platform_spec_passes_hard_qa_and_is_deterministic`. |
| AT-03 | ✅ | Render the same plan twice; video-stream SHA-256 matches (`Final_render_meets_platform_spec_passes_hard_qa_and_is_deterministic`, spike 03). |
| AT-04 | ✅ | Move mid-sentence intervals to sentence boundaries and pass H-06 (`Solver_snaps_mid_sentence_edges_and_never_cuts_words`). |
| AT-05 | ✅ | H-07 rejects “5 million yen,” absent from transcript (`UngroundedClaims_flags_invented_numbers`, `Qa_fails_ungrounded_and_unapproved_telops`). |
| AT-06 | ✅ | Captions ≤14 characters, no initial particles or orphan lines (`Captions_respect_width…`, `Caption_lines_are_balanced_without_orphans`). |
| AT-07 | ✅ | Three LLM schema violations → signal-based candidates and specified message (`Selection_falls_back_to_signals_after_retries`). |
| AT-08 | ✅ | Actual API returns 409 `E-RIGHTS-REQUIRED` without rights confirmation. |
| AT-09 | ✅ | Editing a telop to 22 characters displays S-02 warning in **39–47 ms**, E2E including UI round trip. |
| AT-10 | ⚠ Historical v1.0 result; v1.1 sends transcription to Azure even in “local only”; PRD 1.2 revised conditions; current verification in §2.2 | Sample app/FFmpeg-child TCP connections every 100 ms during local-only job: **zero external**. Positive-control Azure mode detects `20.191.161.227:443` with the same method. |
| AT-11 | ✅ | Portrait sources pass without blur/black bars, source comparison PSNR 45 dB (`Vertical_source_passes_through`). |
| AT-12 | ✅ | Judge safe areas by **measuring rendered output**; deliberately overflowing settings fail (`SafeZone_check_detects_violations`). |

*1 The PRD's TC-JA-60 in-house interview did not exist, so a 64-minute synthetic video using an LLM-written script read by TTS was substituted.
*2 This is OS TCP-table sampling, not packet capture.

### 2.1 PRD 1.2.1 revalidation

On 2026-11-08, reinvestigated the concerns raised in the v1.2 revision and implemented/verified the following.

Before the additional §2.2 telemetry correction, `dotnet test --project .\tests\VideoCreator.Tests` passed **191/191, zero skipped, in 4:04**. Afterwards, the relevant `PrdVerificationTests` passed **4/4**, and actual generation was checked in §2.2. Existing CS8321 (V11Tests) and CS8604 (V12Tests) warnings remain. Syntax checks of three JavaScript files and `git diff --check` also passed. These are implementation regressions, not evidence for uncalibrated quality gates.

| Target | Result | Reproducible evidence / conditions |
|---|---|---|
| UI mode labels/destinations | Pass | Header/settings renamed “No-LLM mode.” Before Generate, show ASR origin and Entra ID authentication transmission; refresh on setting changes. [verify-prd.mjs](../../../ui/verify-prd.mjs), real Edge, **12/12**. Only candidate responses use fixtures; no cloud generation. |
| FR-TEL-02 extension limit | Boundary behavior passes; quality uncalibrated | Limit to 0.5 seconds, next caption, and clip end. [PrdVerificationTests](../../../tests/VideoCreator.Tests/PrdVerificationTests.cs) checks long silence/short clips preserve text and warn S-01 for remaining excessive speed. No Japanese-reader readability/synchronization assessment. |
| AT-01 | Partial; acceptance not passed | [RenderingTests](../../../tests/VideoCreator.Tests/RenderingTests.cs), real FFmpeg, checks preview H-02–H-04 `stage=final,status=not_run`, performed plan QA `stage=plan,plan_hash`. Edge confirms not-run has no success coloring. H-11 done in §2.3, but designated TC-JA-60 interview acceptance remains incomplete by user instruction. |
| AT-03/NFR-REL-04 | Pass for synthetic candidate/current environment | Render twice; **all decoded frames** from `ffmpeg -map 0:v -f framemd5 -` match, as do reproduction conditions (1)–(7). `Final_export_creates_exactly_one_render_record` verifies SQLite-persisted `reproducibility`/`plan_hash`. Store file paths as `{path,sha256}` arrays to avoid JSON dictionary-key conversion damaging them. |
| AT-10 | Pass for this configuration, §2.2 | In addition to mocks, complete authorized real-video P4 generation in both modes. No-LLM: ASR POST one, LLM zero; normal: ASR one, LLM seven. Verify pre-generation destinations and proxy bypass observation; scope/raw records/limits in §2.2. |
| AT-13–AT-15 | Pass, §2.3 | Specified counterexamples; real FFmpeg 10-second rejection/27-second single candidate; real API final-QA invalidation and rendering races. Edge fixtures separately verify UI, not quality gates. |
| Initial targets 95%/90%/CER +0.5 percentage points | Unverified | No designated-corpus job logs/initial candidate QA/ten human references. Do not substitute synthetic footage or unit-test pass rates. Definitions, calibration, held-out reassessment in [PRD §15.6](PRD.md#156-initial-values-and-gates). |

[RenderProvenance.cs](../../../src/VideoCreator.Core/Rendering/RenderProvenance.cs) records reproduction conditions. The subtitle runtime exposes libass API/source and FriBidi/HarfBuzz identifiers, but not FreeType's version. Rather than guessing, fix embedded libraries through the statically linked FFmpeg executable's SHA-256. NFR-REL-04 explicitly distinguishes this.

At startup, convert legacy preview results such as “540×960, H-02 passes” to production checks marked `not_run`. This migration is idempotent and does not rewrite final results or unknown `plan_hash` values.

PowerShell:

```powershell
dotnet test --project .\tests\VideoCreator.Tests
node --check .\src\VideoCreator.App\wwwroot\js\app.js
node --check .\ui\e2e.mjs
node --check .\ui\verify-prd.mjs
```

For UI verification, use a separate PowerShell and isolated data, then run from another terminal. `example.invalid` tests destination display/LLM prohibition, not an actual cloud destination:

```powershell
$env:VideoCreator__DataDir = Join-Path $env:TEMP 'vc-prd-ui-data'
$env:VideoCreator__ProjectsDir = Join-Path $env:TEMP 'vc-prd-ui-projects'
$env:VideoCreator__OpenBrowser = 'false'
$env:VideoCreator__Port = '18765'
$env:VideoCreator__LocalOnly = 'true'
$env:VideoCreator__Asr__Endpoint = 'https://speech.example.invalid/'
dotnet run --project .\src\VideoCreator.App --no-build --no-launch-profile
# Run in another terminal; afterwards stop the server above with Ctrl+C.
node .\ui\verify-prd.mjs http://127.0.0.1:18765
```

**Shipping has not passed.** AT-10 and AT-13–AT-15 are complete, but neither the whole PRD nor M2/M3 is considered complete until designated-source AT-01, human evaluation, and quality gates are satisfied. AT-01 is held by user instruction. Unrelated changes were preserved; no commit was made.

### 2.2 AT-10 actual traffic

On 2026-11-08, with explicit transmission permission, **completed P4 generation in both modes on the entire designated MOV**. AT-10 passes for the Azure CLI authentication configuration tested.

- Input `20260615_024326000_iOS.MOV`: 1081.42 seconds, about18:01, 6,494,572,403 bytes, 3840×2160 HEVC/AAC48kHz stereo.
- SHA-256 `fe9c763fdf6fe7be4f368bfba926a1f3f2407ceaf044ec7d055e0869e65c1a9f`; registration results match in both projects.
- Separate projects/data/ASR caches by mode. Reuse only locally generated `proxy.mp4`/`audio16k.flac`, never transcripts; call ASR anew for each mode. Each multipart POST:36,502,012bytes.
- P4/balanced, no BGM/SFX/reactions/opening/closing. Model `gpt-chat-latest` only in normal mode. Final export excluded.

| Record | No-LLM | Normal positive control |
|---|---|---|
| Job |job_79d02f446d|job_9c43b77c99|
| Start→ready, UTC |15:06:47→15:13:35|15:09:24→15:24:53|
| Candidates/previews |All three generated, signal-based|All three generated, LLM|
| ASR POST |One, HTTP200|One, HTTP200|
| LLM POST |**Zero**|**Seven, all HTTP200**|
| Forbidden attempts/blocks/proxy errors |Zero|Zero|
| Direct external app/child TCP observed |Zero|Zero|
| .NET socket ConnectStart |One, dedicated proxy only|Eight, dedicated proxy only|
| Pre-generation destination |Verified real Edge/settings JSON|Verified real Edge/settings JSON|

**Observation and failures**

ASR and LLM share an Azure host, so IP/hostname alone cannot distinguish them. A dedicated loopback HTTPS proxy per mode temporarily terminated TLS, distinguishing `POST /speechtotext/transcriptions:transcribe` from `POST /openai/v1/chat/completions`. Logs contain only time/destination/method/path without query/response status/byte count. No authentication headers, audio, transcript, or LLM-response bodies were saved. Upstream TLS certificate checks remained enabled. No video frames were transmitted.

The first no-LLM run's Azure CLI authentication child attempted telemetry to `dc.services.visualstudio.com`. This **failed AT-10 even though the proxy blocked it**, and is excluded from passing evidence. [Runtime.cs](../../../src/VideoCreator.App/Runtime.cs) now sets `AZURE_CORE_COLLECT_TELEMETRY=false` in the app's own process environment, inherited by authentication children. The user's global Azure CLI configuration is untouched. After four relevant tests passed, both modes were rerun for the table above.

Also monitor .NET socket events and IPv4/IPv6 TCP tables for the app/descendants. Verify FFmpeg detection and observation through app exit. No-LLM/normal sample counts:11,439/27,172. Configured20ms interval, actual maximum484/500ms. **Sampling alone cannot exclude every brief native connection**; this is not full-OS packet capture or proof for all authentication methods. Proxy/.NET events are primary. Cached CLI tokens meant no Entra ID HTTP requests appeared.

Raw evidence remains in the verification session's `files\at10`: `at10-summary.json` has verdicts, job IDs, input hash, conditions, and evidence SHA-256; `validate-evidence.py` performs machine judgment; per-mode JSONL retains traffic/socket records; `preflight.json`/screenshots show destinations; `result.json` records completion. Initial failed telemetry evidence is retained too. Private footage/transcripts/screenshots were not copied into the repository. Apps/monitor/proxies stopped; temporary CurrentUser Root certificate and private-key file deletion verified.

This covers **one source, P4, this Azure CLI authentication route**. It does not substitute an18-minute video for TC-JA-60 or ten human references, and at that time did not change AT-01/H-11/AT-13–AT-15/quality-gate verdicts.

### 2.3 AT-13–15 implementation/verification

On 2026-11-09, implemented the specified counterexamples, error wording, candidate counts, and stale-result responses. **AT-13–AT-15 pass.** AT-01 remains incomplete as requested. Quality gates lack the mandatory evidence listed below and have not passed; the overall task cannot be reported as complete through quality-gate verification.

| Target | Evidence |
|---|---|
| AT-13 | [AcceptanceGroundingTests](../../../tests/VideoCreator.Tests/AcceptanceGroundingTests.cs), four fixed counterexamples: H-11 rejects company A/B amount confusion, wrong P7 speaker attribution, and a product found only in the dictionary. Changing “did not sell” to “sold” warns S-09. Simultaneously verify H-07 misses these association mismatches. Also test correct amounts/speakers, full-width/kanji numerals, signs/decimals, discontinuous/out-of-order/out-of-range word IDs, and reaction exemptions. |
| AT-14 | [AcceptanceGenerationTests](../../../tests/VideoCreator.Tests/AcceptanceGenerationTests.cs) uses real FFmpeg synthetic 10-/27-second media and fixed ASR. Reject ten seconds before ASR; generate **exactly one real preview** for 27 seconds and record shortage reason. [ApprovalExportTests](../../../tests/VideoCreator.Tests/ApprovalExportTests.cs) verifies API422 `E-SOL-INFEASIBLE`, exact message “Source is shorter than P4's minimum duration (25 seconds),” and no added Job. |
| AT-15 | [ApprovalExportTests](../../../tests/VideoCreator.Tests/ApprovalExportTests.cs) first verifies real Kestrel/FFmpeg production output, all hard checks passing, and successful retrieval. Change money text: hash changes, approval/QA/final results invalidate, H-11 fails; single/bulk exports, sidecars/media delivery/open-folder operations return409. Public edits during rendering reject without mutation; direct-DB race produces `E-PLAN-STALE`, no saved Render, quarantined output. |
| UI | [verify-acceptance.mjs](../../../ui/verify-acceptance.mjs), actual Edge, **11/11**: original speech/speaker/source times, evidence-ID rebinding, stale display, export blocked on H-11, no pre-edit preview shown as current QA success, no stale-output links, reapproval after correction, approval before export, one candidate and explanation. **API response fixtures**; backend verdicts come from the separate tests above. |

History:

- Initial related tests: **22/22 pass, zero skipped**.
- Full regression including cross-cutting changes: **208/208 pass, zero failures/skips, 2:35**.
- Afterwards additionally protect/verify invalidation of other projects sharing ASR caches, and the latest valid state after correct re-export. Latest `ApprovalExportTests`: **7/7, zero failures/skips, 1:20**. Distinguish the208-test full run as preceding this last addition.
- JavaScript syntax passes; existing CS8321/CS8604 warnings unchanged. Stop UI helper and verify no listener on18766.

Scope/compatibility:

- [TelopGrounding](../../../src/VideoCreator.Core/Planning/TelopGrounding.cs) is shared by generation/edit QA. Evidence is contiguous in-range words, contiguous number/unit/subject expressions, and speaker. Normalize numeral spelling without collapsing decimals/signs. Dictionaries alone are not evidence. Remove invalid generated items, recording why.
- This is conservative phrase matching, not guaranteed detection of all semantic changes/negation/names. It does not identify every kanji proper noun absent from dictionaries. Resolve false rejection of legitimate paraphrases through source-like wording and rebinding evidence; approval never bypasses H-11.
- After generation, check actual duration and post-solver overlap. Treat overlapping teaser/body intervals as sets, preventing duplicate-source padding.
- [Store.Atomic](../../../src/VideoCreator.Core/Storage/Store.cs) protects approval/checking/queue reservation/final save. Save production files and related artifacts side by side in `Artifacts/{pattern name}/` inside the project folder (using the pattern name shown on screen), so deleting the project folder deletes them too. Writes are confined to the project folder (NFR-SEC-05). Videos that earlier versions exported to `{pattern name}/` directly under the work folder (at the same level as project folders) are moved at startup by `PipelineRunner.MoveLegacyExports` into each project's `Artifacts/{pattern name}/`, and the render records are re-pointed (never overwriting; if any file of an export cannot be moved, that export is put back and retried at the next startup). The saved output file name format is captured when the export is queued. Append `_2`, etc., to duplicate names to avoid overwriting (FR-EXP-02). Quarantine stale artifacts in `rejected`, never distribute them.
- Keep old finals, but results without a current-hash H-11 pass require reapproval/rechecking/re-export. Old previews remain viewable with warnings; never rewrite old QA as proof for the new plan.
- Transcript correction invalidates related hashes, including other projects sharing the same source-hash cache; reject while any affected plan exports. Do not label the latest valid final stale merely because old output remains.
- Move camera/chapter checks to S-13/S-14, distinct from S-09/S-10. Do not restore an external detector separately removed during shared work; remove only remaining pipeline references, preserving local laughter detection.

#### Quality gate verdict

One authorized real source (§2.2) and synthetic fixtures do not supply these mandatory inputs. **Rates, confidence intervals, and p-values are unmeasured.** Never fill unknown denominators with zero, substitute test pass rates, or relax thresholds.

| ID | Current | Missing |
|---|---|---|
| QG-01 | Not passed: designated corpus not run | Required TC-JA-60/P4/P7, TC-JA-LEC/P6, TC-JA-GAME/P4/P1/P3, TC-COOK/P8/P9, TC-VERT, TC-EDGE and complete records: output hashes/QA, started/ready counts, jobs targeting three candidates, initial unedited-candidate QA. Safety tests prove implementation(a), not whole-corpus measurement. |
| QG-02 | Not passed: sample/independent ratings missing | Authorized ≥20 sources' P4/B1/B2 outputs, raw all-pair votes from ≥5 uninvolved judges, presentation-order/side seeds, stimulus hashes. Source-cluster bootstrap10,000 and mixed-effects logistic sensitivity analysis required. Neither AI votes nor repeated identical footage substitute. |
| QG-03 | Not passed: reference labels missing | Fixed conversation-first Mr.HiSum200 subset/selection seed, top10% replay reference intervals, P4 selections. Require1,000 same-duration random samples/video and10,000 one-sided paired permutations. |
| QG-04 | Not passed: human references missing | Ten human transcripts, ASR/caption① from identical extracts; same NFKC/whitespace-punctuation removal and Levenshtein CER. Source bootstrap10,000,seed20261108,95%CI of difference; upper +0.5percentage-point criterion unmeasured. |

Holding AT-01 does not authorize omitting TC-JA-60 from QG-01 or passing gates. Without these inputs, gates cannot be declared complete. Shipping remains not passed.

Rerun PowerShell;do not build and run UI server concurrently;stop server afterwards:

```powershell
dotnet test --project .\tests\VideoCreator.Tests
dotnet test --project .\tests\VideoCreator.Tests --filter-class 'VideoCreator.Tests.ApprovalExportTests'
node --check .\src\VideoCreator.App\wwwroot\js\app.js
```

UI dedicated server,other terminal `node .\ui\verify-acceptance.mjs http://127.0.0.1:18766`:

```powershell
$env:VideoCreator__DataDir = Join-Path $env:TEMP 'vc-acceptance-ui-data'
$env:VideoCreator__ProjectsDir = Join-Path $env:TEMP 'vc-acceptance-ui-projects'
$env:VideoCreator__OpenBrowser = 'false'
$env:VideoCreator__Port = '18766'
$env:VideoCreator__LocalOnly = 'true'
$env:VideoCreator__Asr__Provider = 'none'
$env:VideoCreator__Llm__Provider = 'none'
dotnet run --project .\src\VideoCreator.App --no-build --no-launch-profile
```

## 3. Nonfunctional measurements

| ID | Target | Measured |
|---|---|---|
| NFR-PERF-01 |60-minute input→candidates, p50≤15minutes|**193seconds**: ingest28,ASR54,analysis19,AI selection5,preview84.|
| NFR-PERF-02 |Regenerate changed pattern≤2minutes|**112seconds**; cached ASR/signals, most time in previews.|
| NFR-PERF-03 |30-second export≤60seconds|30-second export11.8seconds,spike03;app57-second export40seconds including two-pass volume/QA.|
| NFR-COST-01 |Pre-generation estimate|¥65.6 estimate→¥65.1 actual for64minutes; Azure Retail Prices API,JPY/japaneast.|
| NFR-COST-03 |AI input≤50% of full text|**46%**,34.2k→18.8k input tokens;tradeoff§6.|
| NFR-REL-02 |Resume|Restart requeues unfinished jobs in request order (`CreatedAt`); each stage's artifacts are cached, and a short runs after the job that makes the analysis it reuses. The export queue is saved and resumed; files of an interrupted or failed export (including a video not yet checked by the final QA) never stay in the output folder (after a forced kill they are removed on the next start). Tests: `ProgressTests.Jobs_resumed_after_restart_run_in_the_order_they_were_requested`, `ApprovalExportTests.Export_interrupted_after_the_video_was_encoded_leaves_no_unchecked_file_behind`|
| NFR-REL-04 |Determinism|See AT-03.|
| NFR-SEC-01/05/06 |Loopback/path/injection safety|127.0.0.1 only;other Host400;POST without custom header403;writes confined to project;FFmpeg argument arrays;ASS escaping, tested.|
| NFR-SEC-02 |Keyless|`DefaultAzureCredential`,resource local authentication disabled.|
| NFR-MNT-02 |Filter verification|`/api/health` reports missing required filters;none missing here.|

## 4. E2E: real browser/Azure

[ui/e2e.mjs](../../../ui/e2e.mjs) drives the app with OS-installed Microsoft Edge, headless. Latest **9/9 pass,91seconds**.

- UX-01: select file→rights→pattern→generate→candidate, **five clicks**.
- Every candidate has scores/reasons; previews pass hard QA.
- Export passes all nine H-01–H-09 checks and produces MP4/SRT/EditPlan/ASS/three thumbnails/metadata suggestions.

Historical capture paths in the source report: `docs/screenshots/02-assets-patterns.png`, `03-progress.png`, `04-candidates.png`, `05-review.png`, `06-export.png` (not available as tracked assets here).

## 5. E2E defects corrected

| Discovery | Cause | Prevention |
|---|---|---|
| Rights text invisible |Fluent v3 `fluent-checkbox`/`fluent-switch` lack label slots|Use `fluent-field` label/input slots.|
| Development exception/stack trace returned |`launchSettings.json` forces Development|Remove it;add JSON exception handler.|
| Candidate3 telop outside screen,detected H-05 |13-character sentence used as unwrapped emphasis|Limit emphasis to ten characters;autoshrink all text within safe width;regression test.|
| Orphan final line,「…いっぱい」/「ですよ」 |Greedy line wrapping|Balance line widths with dynamic programming;regression test.|
| Overlapping emphasis |Nearby events share same line|Resolve in time order;regression test.|
| Workflow steps clipped top/bottom |Grid row containing scroll container has zero minimum height|Fix layout.|

## 6. Decisions/tradeoffs

1. **Long-input narrowing, NFR-COST-03, versus quality: selectable in-app since v1.1.** Project generation settings offer Economy/Standard/Full, immediately displaying AI transmission amount/cost. Measurements on64-minute `spikes/media/long.mp4`,actual Azure;ASR cached,so time begins at AI selection:

   | Scope | Sent | Input tokens | Actual cost | Top score | Time |
   |---|---|---|---|---|---|
   | Economy |~31%,2ranges|12,010|¥62.72|9.06|66s|
   | Standard |~46%,3ranges|18,710|¥63.97|8.52|85s|
   | Full |100%|34,224|¥65.09|9.40|103s|

   Most cost is ASR,¥57/hour,so difference is about¥2–3/hour. Synthetic audio has little loudness variation; narrowing success/failure differs for real footage. Choose Full to reduce missed highlights.
2. **Subtitle display speed,S-01:** verbatim fast speech can exceed six characters/second,warning only. The source's historical record says FR-TEL-02 third-stage LLM shortening was implemented. The later verbatim policy in§7/§17 supersedes that behavior. v1.2.1 enforces≤0.5-second extension/clip end;readability calibration§2.1.

## 7. Unimplemented features and limitations: explicit inventory

Version1.1 implemented every previously unimplemented v1.0 item. Its addendum also completed the following formerly unverified/unimplemented items:

| Item | Implementation/verification |
|---|---|
| P8 real-footage speedup |Five-minute public-domain NASA `spikes/media/rollout.webm` with speech at known times. Compress110seconds into9.5,11.6×;two speech sections stay1×;all hard QA passes. **Azure Speech retranscription recovers100% of retained speech characters**, independent verification.|
| Crossfade,FR-SWT-05 |Only scene transitions jumping>3source seconds;P6 default0.3seconds,`scene_fade_sec`. Audio hard cuts;extend previous video by overlap so duration unchanged. Actual frame colors verify before→blend→after,and no blending for continuous sections.|
| Semantic loop,FR-SOL-06 |LLM scores five endings against opening sentence,selects highest;applied to all3/3E2E candidates.|
| Caption wording, FR-TEL-02 |Follow the transcript; ASR errors may be corrected. Timing/boundaries/merging first; only captions that still do not fit are AI-shortened (numbers, names, negations unchanged; adopted captions unapproved). Retain unresolved S-01 warnings;decorative/card AI edits also require approval.|
| Transcript editing,FR-ASR-06 |Review “Correct transcript” changes words,not timestamps;rebuilds captions and saves corrections in cache;E2E verified.|
| Laughter,FR-SIG-04 |Among loud nonword sounds,only3–8Hz pulses,like laughter. Exclude steady applause-like noise/single impacts;synthetic-audio tests.|
| Speaker-camera mapping,FR-SWT-01 |Assign relatively loudest speaker per camera microphone. Shared microphones that cannot distinguish warn/fall back master=speaker1/cameraB=speaker2;manual override;synthetic tests.|

Remaining:

| Scope | Status |
|---|---|
| Fully offline transcription |None;mandatory subtitles always use Azure speech recognition (default MAI-Transcribe-2.5; standard model in unsupported regions),transmitting audio.|
| Laughter accuracy on real audio |Synthetic behavior checked;no accuracy evaluation on recorded laughter/applause because evaluation data unavailable.|
| Speaker-camera mapping |Separate microphones only; assigning cameras by face position is unimplemented. This is separate from the optional landscape people framing that distinguishes two people within one video.|
| Humor of onomatopoeia/reactions |Rule-based effects/approval-gated AI reactions;user judges humor.|
| Loop SSIM |LLM evaluation only;PRD allows “or.”|
| QG-01–QG-04,real-material quality |Not passed. Planned future user evaluation is not completion;required data/calibration inPRD§15.6.|

## 8. Azure resources

| Resource | Value |
|---|---|
| Resource group |`rg-videocreator-speech`,Southeast Asia|
| AI Services |`videocreator-speech-0e93`,S0,custom domain,local authentication disabled; serves chat, embeddings, images and captions|
| Deployment |`gpt-chat-latest`,2026-10-07Preview,GlobalStandard100KTPM,automatic upgrade to new default versions|
| Roles |User assigned `Cognitive Services User`/`Cognitive Services OpenAI User`|
| Budget |`videocreator-monthly`,100,000/month billing currency;email at actual80%/forecast100%|

When no longer needed,delete with `az group delete -n rg-videocreator-speech`.

## 9. Series with a specified count or duration

Divide the entire long source by **count,2–20parts**, or target duration,1–60minutes/part,never both. Label first/last,add middle for three,number episodes for≥4;apply the same editing as existing patterns. Applies to speech-led P1–P4/P6/P7/P9/P10. Implementation:[Series.cs](../../../src/VideoCreator.Core/Planning/Series.cs);verification:[SeriesTests.cs](../../../tests/VideoCreator.Tests/SeriesTests.cs),[spikes/13-series.cs](../../../spikes/13-series.cs).

| Stage | Behavior |
|---|---|
| Outline |AI Structured Outputs groups a line-numbered transcript by topic,returning split ease—natural preceding end and interest in continuation—highlight lines and terms. Code validates line indices/highlights/headings/emphasis,discards out-of-range values,and permits heading numbers/names only from transcript. Without AI/on failure,use TextTiling,Hearst1997,content-word character bigram cohesion plus transition phrases.|
| Count |Exact requested count;reject counts giving<1edited minute/part and show maximum. Duration mode N=edited duration/target,rounded;error if<2. UI immediately estimates per-part duration;with transcript,use same post-silence-removal calculation as splitting,otherwise explicitly label original-duration estimate.|
| Boundaries |Candidates only at sentence boundaries. Dynamic programming minimizes squared deviations from equal durations minus boundary quality:lexical shifts,pauses,transition phrases,speaker changes,AI ease. Tolerance±25%;expand to±40%with notice if needed. If boundary is neither AI chapter nor transition phrase,as when parts exceed topics,warn which parts/time. Closure/continuation/laughter/fades/missing punctuation cues:§14.|
| Structure |Begin each part with its own highlight sentence,cold open. Parts after first recap preceding part's last1–3sentences. Nonlast parts end with next part's teaser marked continuation. Body uses silence jump cuts,punch-ins,chapter headings,and normal-pattern captions/emphasis.|
| Coverage |Bodies do not overlap;every word belongs to exactly one body. Recaps/previews intentionally repeat.|
| Long-form rendering |(1) Open reordered teaser/recap/preview clips as separate accurate`-ss`inputs per forward-moving run;sharing one input buffers later clip frames while waiting for an earlier-played clip. (2) Hundreds of cuts exceed Windows32,767-character command limit;pass graph via`-/filter_complex`file. (3) Branch many clips sharing input with`split`/`asplit`,~25%faster. (4) Compose previews directly at half resolution,ASSPlayRes preserving placement. (5) Measure safe areas on widest/evenly sampled telops,max160.|
| QA |H-01 uses per-part range,±30%equal duration. H-07 checks whole transcript because series names can refer to another part;part labels such as episode2 are not factual claims. Historical S-10 checks YouTube chapters:start00:00,≥3,each≥10seconds,YouTube Help“Video chapters”;subsequently S-14. S-11 checks≤60minutes,TikTok upload maximum.|
| Metadata |Add first/last labels to titles;merge chapters<10seconds backward to satisfy conditions;provide series-part link fields. No#Shorts for>3minutes,even portrait,as YouTube does not classify it as a Short.|

### Verification: source/Azure, `dotnet run spikes/13-series.cs`

Use the first30minutes of the64-minute LLM-script/TTS test video. Each topic begins“Next segment…”;these sentence positions supply **ground-truth topic boundaries**,19intervals.

| Item | Result |
|---|---|
| Two15-minute parts |Boundary **15:22**,exact topic start,0.0seconds error. Clock15:00 is22.8seconds from nearest topic and cuts midway through「今日は」.|
| AI outline |19chapters versus19true;**Pk0.000/WindowDiff0.000**.|
| No AI,lexical shift/pause/transition phrase |16:45,exact boundary;Pk0.115.|
| No AI or transition phrases,lexical shift/pause only |16:51,six-second error,Pk0.384. Honest limitation:without AI,accuracy falls when source lacks explicit transitions.|
| Coverage |All5,563words exactly once in bodies.|
| ffprobe |First13:35/last13:31,26.9edited minutes equally split;silence removal saves~3minutes;1080×1920.|
| ebur128,independent of rendering loudnorm |Both−14LUFS;TruePeak−1.4/−1.5dBTP.|
| QA |All hard checks pass;S-10 nine/ten chapters;S-11 passes.|
| Independent final-video AzureSpeech retranscription |Body character-bigram recall**98.4%/98.5%**,including ASR variability;cold open/recap/next preview audible at planned positions,100%each.|
| Accurate seeking |Unit test confirms new seek-input versus previous single-input paths produce **bit-identical video**.|
| WindowsARM64 time |Generation10minutes,ASR/outline/faces/two previews;~11minutes per nearly15-minute1080×1920export including two-pass volume/QA,measured before split optimization.|

#### Three parts: `dotnet run spikes/13-series.cs spikes/media/long30.mp4 parts=3`

| Item | Result |
|---|---|
| Count |Exactly**three**,first/middle/last.|
| Boundaries |**10:33/20:06**,both exact ground truth,0.0seconds. Clock10:00/20:00 cuts midsentence/midword「バ」.|
| UI estimate versus ffprobe |Estimated8:57;measured9:05/8:54/9:22,+2%/−1%/+5%.|
| ebur128 |All−14LUFS;TruePeak−1.4to−1.5dBTP.|
| Retranscription |Body recall98.1%/98.5%/98.2%;all cold opens/recaps/next previews audible at planned positions.|
| QA |All hard checks pass;S-10 six/seven chapters;S-11 passes.|
| Invalid requests |Both count/duration→422;excessive count→422,UI explains maximum.|
| Time |Generation5minutes,cached transcript;each~9-minute part exports in4.3–4.9minutes after split optimization.|

## 10. Openings, closings, and transition reaction cards

Insert a channel's opening/closing videos and 2–3-second reaction cards (default 2.5 seconds) that appear to pause the video. Implementation: [Packaging.cs](../../../src/VideoCreator.Core/Planning/Packaging.cs) (mapping, registration, placement), [Renderer.cs](../../../src/VideoCreator.Core/Rendering/Renderer.cs); verification: [PackagingTests.cs](../../../tests/VideoCreator.Tests/PackagingTests.cs).

Choose how P3's AI reactions appear using generation option `tsukkomi_style`: `telop` (a red-backed overlay without stopping the video), `card` (a pause card immediately after the associated statement), or `auto` (default). For `auto`, [TsukkomiPlacement](../../../src/VideoCreator.Core/Planning/Packaging.cs) decides individually. A card is allowed only where pausing interrupts nothing: (1) at least three seconds from either end of the main body; (2) the associated caption ends in a complete statement or question (`SplitCues.Closure` ≥ 0.6; do not interrupt a statement ending in “but…” or “this…”); (3) the next caption is not a response/continuation such as “Exactly” or “therefore” (`SplitCues.Continuation` ≤ −0.6); (4) at least eight seconds from transition cards, the opening, and other reaction cards, matching the transition-card interval; (5) total card time ≤10% of the body. Rank candidates satisfying (2)/(3) by “closure + pause before the next statement (capped at one second),” then apply (4)/(5). Items not selected become overlay text rather than being discarded. Candidate notes retain each decision's reason. Tests: rule-specific counterexamples in [PackagingTests.cs](../../../tests/VideoCreator.Tests/PackagingTests.cs), generation/approval gates for all three modes in [V11Tests.cs](../../../tests/VideoCreator.Tests/V11Tests.cs), and persistence in [ProjectGenerationSettingsTests.cs](../../../tests/VideoCreator.Tests/ProjectGenerationSettingsTests.cs).

If a `card`/`auto` card falls inside a clip, split there while preserving the original video/audio and starting positions for camera/screen tracking and PiP. Pause source audio during the card and briefly fade independently synthesized `upbeat` BGM in/out, independently of body BGM selection. Mute body BGM during the card to avoid doubling. If an image is registered, pop the text over it; otherwise use an original full-screen background panel with an inset yellow frame. Edit/approve in the review screen's card section. Existing saved overlays/card audio are not converted automatically: regenerate to receive the new presentation. Old one-second registered settings become two seconds for new generation.

Additional real-FFmpeg tests with/without an image measure the extra 2.5 seconds, a still image during the card, equality of resumed frames to output without inserts, text pixels, dedicated BGM, and source-audio stop/resume. Automated tests also cover splitting at changed speed, separate audio, PiP, and horizontal/vertical tracking. The specified YouTube reference interval could not be viewed directly; this implementation follows the user's description of its structure and does not copy source imagery/music.

| Stage | Details |
|---|---|
| Registration | Register a full folder/file path at “3. Edit settings” (shared by all projects; rights confirmation required). Detect Opening/Intro/オープニング and Closing/Ending/Outro/エンディング in filenames; explain unidentified videos instead of guessing. PNG/JPG are card images. Store resolution/duration measured by ffprobe and integrated loudness by ebur128. |
| Version selection | If both 9:16 and 16:9 exist, automatically select the one closest to 1080×1920 output. Fit differently shaped media with the same blurred background as the body. |
| Placement | Opening goes **after the cold open**, the usual Japanese variety-video sequence (at the beginning for patterns without a cold open). Closing goes last. In shorts, place cards at body joins jumping over three seconds in source time (same definition as FR-SWT-05; a card replaces the crossfade). In series, use chapter starts. If no join lies within four seconds of a chapter start, split the clip there to create one, allowing a card at a topic change even in continuous speech. At least eight seconds between cards, three seconds from body ends, at most three cards in a short. |
| Cards | Freeze/darken the preceding scene and show the registered image **full screen**. `Renderer.CardCovers` scales/crops to fill when the absolute logarithmic aspect-ratio difference is <0.1; otherwise fit the whole image over a blurred copy. Transparent regions reveal the frozen scene. Without an image, cards with dedicated BGM use an original full-screen background panel with inset yellow border. Pop bold yellow text over it (black outline wrapped in a thick white rim for contrast with the background image, drawn by an underlay event with the same position and motion; libass, automatic shrinking); play dedicated BGM and “hit” SFX. With AI, regardless of image presence, propose a ≤14-character **viewer reaction** from preceding/following captions: a quip (“What on earth!”), praise (“Looking good!”), empathy, surprise, or anticipation. Do not copy the speaker verbatim, duplicate another card/reaction, use prohibited terms, or invent numbers/names absent from captions. Reaction slang such as “cool,” “seriously,” or “wild” is not treated as a proper noun. **Export is blocked until approval.** Without AI, or when its text is unusable, use harmless templates such as “On to the next!” Review allows editing, approval, and individual enable/disable. Regenerate older candidates whose image cards were created with empty text to populate it. |
| Timing | Create telops, SFX, and chapters in body time. Centralize insert-duration shifts in `InsertMap`, used by ASS/SRT, SFX, BGM muting, chapters, thumbnails, and QA face detection. Split telops spanning inserts so captions do not appear over cards/openings. |
| Audio | First measure the **body mix and match opening/closing loudness**, then normalize the whole file to −14 LUFS. Measuring exposed that matching an absolute −14 before normalization made the opening 12 LU louder than the quiet body; this was corrected. Stop BGM during opening/closing and fade it out at the closing's start. |
| Frame precision | Rounding each clip separately, plus concat taking the longer audio/video duration, added about 17 ms per clip (a 25.95-second plan became 26.10; hundreds of series cuts drifted seconds). Determine frame counts from **cumulative plan time**, and align audio by sample counts (48 kHz/30 fps = 1,600 samples/frame). Reassign timestamps after resampling to remove the ~0.1-second next-section delay caused by AAC's initial −0.011-second priming. |
| QA | H-01 applies pattern duration to the **body**, and the Shorts 180-second ceiling to the **whole file**; verify file duration against the plan. Include card text in H-07/H-08. H-09 checks insert rights. S-03 warns if a short begins with an opening, since viewers may leave in those first seconds. S-06 excludes still periods inside cards/openings/closings. S-12 warns when a source is smaller than output and enlarged. |

### Verification

- Automated [PackagingTests.cs](../../../tests/VideoCreator.Tests/PackagingTests.cs): mapping/splitting, filename identification/version selection, placement (after cold open, jumps, chapters, splitting chapters without joins), QA, retaining edits, and ASS/SRT times. Real FFmpeg exports measure ffprobe duration = plan (±one frame), scdet transition times = plan (±0.05 seconds), yellow text pixels at card times, opening/closing colors, opening-to-body loudness difference <4 LU, and all hard-QA passes.
- Real assets (`C:\Work\HubRadio\OpeningClosing`, 720p/AAC 96 kHz/12.1 seconds, video 12.0 seconds): automatic 9:16 selection; −14.0 LUFS/−1.4 dBTP; transitions 2.767/14.867/39.033 seconds versus planned 2.76/14.86/39.05; S-12 warns about 1.5× enlargement.
- Real recording (four-minute iPhone 4K extract, actual Azure transcription): all three short candidates include opening/closing, after the cold open when present; otherwise S-03 warns. For a two-part series, split at the second part's chapter start, 16 seconds from a join, and add a card. Edit text on screen, export, and pass all hard QA (H-03 −14.5 LUFS; H-04 −1.0 dBTP).

Limitations: YouTube reference videos were not downloaded because of their terms. Their structure (cold open → opening, brief reaction inserts at topic changes) is implemented as a genre convention. Register openings/closings exported at 1080×1920 to avoid enlargement blur.

### Improving small opening/closing videos

When registered openings/closings are smaller than 1080×1920 (sample: 720×1280), create an enhanced version once during registration and use it for exports. Implementation: [SuperResolution.cs](../../../src/VideoCreator.Core/Media/SuperResolution.cs), `BrandKitEnhancer` in [Packaging.cs](../../../src/VideoCreator.Core/Planning/Packaging.cs), [BrandKitWorker.cs](../../../src/VideoCreator.App/BrandKitWorker.cs). Verification: [UpscaleTests.cs](../../../tests/VideoCreator.Tests/UpscaleTests.cs), [spikes/14-upscale.cs](../../../spikes/14-upscale.cs).

**The method was selected by measurement.** For a standard ground-truth super-resolution evaluation, reduce the original 720×1280 to two-thirds, enlarge 1.5× by each method, then compare with the original. Use FFmpeg libvmaf's **NEG model**, which does not reward sharpening, XPSNR, and SSIM with matched encoding settings.

| Method (opening) | VMAF-NEG | XPSNR-Y | SSIM | Decision |
|---|---|---|---|---|
| Lanczos (previous export-time enlargement) | 92.77 | 44.29 | 0.99792 | Baseline |
| Lanczos + CAS 0.4 sharpening | 94.81 | 39.86 | 0.99575 | VMAF rises but XPSNR falls 4.4 dB: less faithful |
| spline36 | 92.33 | 44.17 | 0.99792 | No improvement |
| libplacebo ewa_lanczossharp (GPU) | Ordinary VMAF 93.40, versus Lanczos 93.51 | — | 0.99686 (Lanczos 0.99819) | No improvement |
| Real-ESRGAN animevideov3 alone | 86.53 | 24.50 | 0.99275 | Sharper letters, but changes pastel-background brightness/gradients into blotches, confirmed in difference images |
| **Lanczos + high-frequency component of (model − Lanczos) ×0.4** (selected) | **93.88** | **44.70** | **0.99794** | All three metrics at least baseline |

The same settings on the closing yielded VMAF-NEG +1.11, XPSNR +0.71 dB, SSIM +0.00007, confirming settings were not fitted to one video.

| Stage | Details |
|---|---|
| Mechanism | Generate chroma/low frequencies (color, brightness, gradients) from original YUV using Lanczos. Add only luminance detail at 0.4×, from the high-frequency difference (Gaussian σ0.7) between the 4× model result downsampled by area averaging and Lanczos. An RGB round trip alone lost 4 dB XPSNR, so colors bypass the model. |
| Per-asset adoption | Repeat that comparison on the middle four seconds of the registered video itself. Adopt only if more faithful than Lanczos: VMAF-NEG does not fall and XPSNR loss ≤0.1 dB. Otherwise keep the original and display the reason. |
| Execution | Run in the background after registration with visible progress. ONNX Runtime DirectML GPU inference: 0.13 seconds per 720×1280 frame, CPU 6.3 seconds. Fall back to CPU without a DirectX 12 GPU. Store x264 CRF 10, effectively lossless, with unchanged audio and every original frame. Cache by filename/size/modification time for immediate repeated registration. If the cache disappears, export from the original. |
| Display/QA | Example: “→ Enhanced to 1080×1920 (GPU, 89 s; measured for this video: VMAF +1.1, XPSNR +0.35 dB).” S-12 passes for enhanced material, warns for unenhanced enlargement. |
| Dependency | Replace `Microsoft.ML.OnnxRuntime` with `Microsoft.ML.OnnxRuntime.DirectML` 1.24.4, including CPU. All existing tests, including face detection, pass. get-tools.ps1 downloads the model from Hugging Face and verifies SHA-256 (converted from Real-ESRGAN v0.2.5.0, BSD 3-Clause). |

Measurement uncovered and corrected: (1) `progress?.Report(++n)` skips `++n` when progress is null, falsely reporting a successful run as zero frames; (2) FFmpeg reads parent stdin as keyboard input, ending decoding immediately—use `-nostdin`; (3) copying 44 million inference elements and pixel-by-pixel conversion took 0.69 seconds/frame; direct destination arrays and row parallelism reduced this to 0.28 seconds, with bit-identical output.

Actual registration through the app for `C:\Work\HubRadio\OpeningClosing`: opening adopted after 89 seconds (VMAF-NEG +1.1, XPSNR +0.35 dB); closing after 98 seconds (+1.3, +0.84 dB). Real-recording generation/export used enhanced 1080×1920 versions, passed all hard QA and S-12.

Limitations: enlargement cannot restore lost detail; VMAF gains around +1 are modest. Best quality comes from re-exporting original production data at 1080×1920. Card images are excluded because they are reduced and overlaid in part of the screen.

## 11. Automatic multi-source synchronization and screen explanations (P10: screen recording + presenter inset)

Automatically align multiple cameras/PC screen recordings of the same event with **less than one frame** error, classify screen versus presenter, and switch between “screen + circular presenter inset” and “full-screen presenter.” Implementation: [AudioSync.cs](../../../src/VideoCreator.Core/Audio/AudioSync.cs), [ScreenActivity.cs](../../../src/VideoCreator.Core/Media/ScreenActivity.cs), [ScreenPlanner.cs](../../../src/VideoCreator.Core/Planning/ScreenPlanner.cs), `AppendScreen` in [Renderer.cs](../../../src/VideoCreator.Core/Rendering/Renderer.cs), [P10.json](../../../presets/P10.json). Verification: [MultiSourceTests.cs](../../../tests/VideoCreator.Tests/MultiSourceTests.cs).

### Synchronization (shared by P7 and P10)

Previously one GCC-PHAT measurement used the first 90 seconds and a ±20-second search. Testing known offsets exposed two **silent errors**:

| Material | Ground truth | Previous | Current |
|---|---|---|---|
| Master audio starts 0.28 s after video (MP4/AAC, common with OBS/phones) | +2.000 s | **+2.279 s: eight-frame error, yet “reliable”** | +2.0002 s |
| Camera recording starts 35 s late | −35.000 s | **Camera discarded** as unmatched | −34.9999 s |
| Camera clock 200 ppm fast (150 s) | +1.5 s, −200 ppm | Offset moves within window; cannot decide | +1.4999 s, −209 ppm; 1.5 ms edge error |
| 20 minutes, 60 ppm (typical camera) | 72 ms end drift | No correction | −62.5 ppm; 3.1 ms end error |
| Real two-person dialogue; band-limited/noisy/quiet camera | +4.217 s | — | +4.2168 s |
| Unrelated audio | — | Reject | Reject |

| Stage | Method |
|---|---|
| Time reference | Extract PCM **according to timestamps** with `aresample=async=1:first_pts=0`, padding late-starting audio and internal gaps with silence. Sample i = file time i/rate, matching trim/atrim. Use the same approach for 16 kHz transcription audio, preventing caption/cut drift even for one source. |
| Coarse search | GCC-PHAT correlation of the full-length logarithmic energy envelope at 50 Hz, calculated by streaming rather than storing all PCM. Search the entire source duration, including a short source starting in the latter half of a long master. |
| Fine search | GCC-PHAT over up to 24 ten-second windows, 8 kHz, across the full overlap; parabolic peak interpolation gives sub-sample precision. |
| Clock drift | Fit a Theil–Sen line to window offsets, refit using windows within 8 ms. Treat slopes totaling <2 ms over the overlap as zero. |
| Reliability | Do not judge peak height alone: drift blurred peaks to heights 14–70 while positions stayed within 2 ms. Accept when **≥3 independent windows lie on one line and at least half agree**. Peaks from unrelated audio do not form a line. |
| Long clips | Split drifting-source clips into lengths remaining within half a frame, realigning each section to the master—every 4.6 minutes at 60 ppm. |
| Sources without audio | Use `creation_time` when both files have it; warn accuracy is roughly ±1 second. Otherwise assume simultaneous starts and warn, as before. Manual “Offset (seconds)” always overrides. |
| Display | Source row: “Audio synchronization: −7300.0 ms; 5/5 intervals agree (residual 0 ms).” With drift: “Correcting N ms/hour” (FR-ING-05). |

**Independent verification:** measure the same files using ordinary SciPy `scipy.signal.correlate`, independently of this implementation. Do not use timeline filters; explicitly add ffprobe stream-start times. Results all agree (+2.0000/−35.0000/−7.3000 seconds; 20-minute drift −62.4 ppm versus implementation −62.5). BBC audio-offset-finder was unavailable in the environment's configured package feed and was not used.

### Screen recording and presenter (P10)

| Stage | Method |
|---|---|
| Role classification | Compare grayscale 2 fps/640×360 proxies for each source: proportion of almost unchanged half-second intervals plus face-detection rate over six four-second samples. Screen = quietest with ≥30% still intervals, penalizing faces; presenter = most faces among the rest. An explicit “Screen (PC recording)” role overrides. Show classification/evidence, e.g. “presenter.mp4: 1% still, 100% faces; screen.mp4: 82% still, 0% faces.” |
| Screen motion | Count pixels differing from **both previous and two-frames-back images**, excluding blinking cursors/reverting highlights. Threshold 12 pixels detects a typed character (measured 19–50), versus 0–2 on a still screen. Store change location (bounding box of 8×8 blocks), plus a 16×9 detail/luminance-gradient map every two seconds. |
| Switching | Every 0.25 seconds, choose screen when it changes between 0.6 seconds before and 1.0 after, or speech refers to screen (“here,” “click,” “button,” etc.). After four seconds without either, choose full-screen presenter. First two seconds show presenter unless the screen changes. Absorb intervals shorter than two seconds into neighbors; snap transitions to nearby jump cuts, allowing up to two seconds when extending screen visibility. |
| Zoom | In 9:16, shrinking the full screen to width 1080 makes text unreadable. Crop for the screen band using the 75th-percentile change-area size with 1.3× margin. Limit enlargement to 1.5× to avoid text blur. Pan by tracking change centers with one-second smoothing/speed limits. Show the whole screen for broad changes such as slide transitions. |
| Layout | Put the screen band **between** the top heading and lower emphasis/captions, preventing text overlays from hiding screen content. Fill remaining area with a blurred/darkened screen copy. Circular white-bordered inset height ≤42% of band. Compute its geq mask once, then loop rather than recalculating each frame. |
| Inset position | For each corner, invert zoom/pan back to source coordinates and minimize (1) overlap with change regions plus (2) detail density (text/UI). Do not hide slide titles or the line being typed. Crop presenter to a head-and-shoulders square centered on median face location. When **exactly two people keep appearing** on the presenter camera (seen in at least 30% of the moments with a face, at least half the height of the largest face at that moment; passers-by and small background faces do not count), give **each person their own inset** as on a TV show: the left person top-left, the right person top-right (no corner choice). Each is cropped to the same head-and-shoulders square as for one person, narrowed when they sit close so the other face stays out (never narrower than 1.6× the face height). If the preset diameter is too large for two side by side, shrink them to fit (`ScreenLayout.PairD`). With **three or more**, the inset is round, so crop the smallest square whose circle holds **every face with a small margin** (never tighter than one person). If they are too far apart for a square of the frame's short side, or faces would be smaller than 12% of the circle: with **exactly three** (e.g. three people seated apart), place **three insets along the top** (top-left, top-centre, top-right), one person each from the left, each a head-and-shoulders square narrowed so neither neighbour's face is included (never narrower than 1.6× the face height), shrunk so three fit side by side (`ScreenLayout.TrioD`); with **four or more**, crop the most prominent person and say so in the candidate's notes (`ScreenPlanner.PresenterCrop`). Further insets are chained through `PipSpec.Second`; rendering, caption layout, QA and the layout preview handle all of them through `PipSpec.Wipes()`. |
| QA | Include inset sources in H-09 rights confirmation so material visible only inside the inset is not overlooked. |

### Verification

- **Measure output of synthetic media with embedded ground truth** (`Screen_and_presenter_are_synced_switched_and_composited`): presenter/master has white flashes and beeps at known times; screen starts 2.5 seconds late, audio another 0.3 seconds late, with upper-right typing and magenta markers simultaneous with beeps. Decode export and verify (1) beep starts at plan ±20 ms; (2) each beep's flash in the visible full-screen/inset region is **within one frame**; (3) screen markers also within one frame; (4) screen intervals have a blue presenter inset and gray screen band; presenter intervals are blue.
- Unit tests: late audio, 35-second late start, 200 ppm drift, robust line fitting, drift clip realignment, detecting tiny typing but not blinking cursors, avoiding slide text, a band not overlapping telops, and inset/audio inputs in series with seeking.
- **Full real-app run** via API, no explicit roles, actual Azure transcription/AI selection: presenter face photograph with head wobble/sensor noise and real conversational audio; screen starts 7.3 seconds late with audio delayed 0.2 seconds, showing Japanese editor input → slide → terminal commands. Correct roles; −7.300-second sync, 5/5 windows, zero residual. Screen intervals begin 0.8 seconds before editor typing, 2.6 before slide (snapped to an existing cut), and exactly at terminal input. Terminal inset lies opposite the input line; slide title stays visible. All three candidates pass hard QA.
- **Several people in the inset** (`Pip_frames_everyone_who_keeps_appearing`, `Pip_gives_each_of_two_people_a_wipe_of_their_own`, `Pip_gives_three_spread_people_a_wipe_each_and_falls_back_for_a_larger_group`, `Pip_shows_each_person_of_a_real_photo_in_their_own_wipe`, `Pip_shows_each_of_three_spread_people_in_their_own_wipe`): with synthetic faces, all three faces fall inside the circle; a passer-by (4 of 40 moments) and a small background face do not count; one person's crop is unchanged by a background face; three people spread wide get one inset each, top-left, top-centre and top-right (each face in its own circle, neither neighbour's face included, and the three do not overlap even with a 540 diameter preset); four people spread wide give the larger one plus a note. Two people (side by side or at opposite edges) get one inset each, top-left and top-right, with neither face in the other's inset, and the two do not overlap even with a 540 diameter preset. A real two-person group photo goes through detection → plan → render; an **independent face detection on each rendered inset finds one person each**, the left person top-left. The same path with three people from the group photo, each cut out alone and placed left, centre and right in a wide shot, shows one person in each of the three rendered insets, in order from the left.
- Bugs discovered/fixed: (1) a character changes only 19–50 pixels at 360p, below the original 92-pixel threshold—use 12 plus blink exclusion; (2) switching 1.3 seconds before a cut created short fragments—widen snapping distance when extending screen; (3) slide changes lacked location data and inset hid titles—add detail map; (4) fix latent `audio:`-prefixed input-resolution failure for alternate-camera audio in series, affecting P7.

Limitations: importance is inferred from motion/detail, not semantics such as which button is being explained. Without screen audio or creation time, simultaneous starts are assumed; specify “Offset (seconds).” Layout targets portrait 9:16.

### Presenter background + slide PiP (P11)

The following records the existing P11 implementation and its historical verification, not a new cloud run in this documentation change.

| Entry | Responsibility |
|---|---|
| [PipPlanner](../../../src/VideoCreator.Core/Planning/PipPlanner.cs), [P11](../../../presets/P11.json) | Main presenter behind one Screen asset; P10's opposite layout remains unchanged |
| [ScreenScenes](../../../src/VideoCreator.Core/Media/ScreenScenes.cs) | Detect scene candidates at 2 fps; save user-authorized asset-time `SourceAsset.PipScenes` |

- Scene changes alone do not prove PowerPoint content or correspondence with speech. Users choose thumbnails and save permitted intervals. P11 accepts audio or manual synchronization, never assumed simultaneous starts/metadata-only alignment. Changing the main asset invalidates even manual offsets.
- Teams jitter buffers can change delay in steps (sample: +2.96–3.69 s). When linear fitting fails for Screen, `AudioSync.MapAsync` uses 2-second GCC-PHAT windows every second; only confidence ≥15 and agreement within 12 ms of neighbors qualify. Coverage ≥40% is required for `SourceAsset.SyncMap` (`audio-map`). `CameraTime` switches jumps above 1/30 s at their midpoint and interpolates small changes. `SyncJumps` split display intervals with local offsets; main changes/manual offsets clear the map.
- Selected midpoint frames detect the largest bright material block separated by dark background (luma ≤24); union across scenes becomes `PipContent`. PiP and full-screen crop out meeting borders/participant tiles. Any ambiguous dark scene falls back to full-frame. Resaving scenes clears this detection.
- Use speech intersections with 0.3-second lead / 0.5-second tail; first two seconds show the presenter only. Drop short holds and seek stable placement at most every six seconds while keeping main audio continuous. `SceneWindows` gives AI main-time allowed intervals; `PreferScenes` retains overlap ≥`min_hold_sec`, greatest overlap first. If neither AI nor fallback overlaps, make one sentence-aligned candidate from just before a selected scene (2+0.3 s lead), meeting the minimum length (`source:"pip"`).
- For short footage fitting the duration ceiling (sample 33 s), prompt `sel-1.1.0` explicitly requests candidates, even the whole talk. If absent, `SelectionService.WholeTalk` uses complete sentences from first to last speech rather than clipping at volume peaks. Historical sample: AI returned a candidate on its first attempt in 4/4 runs.
- Project the complete 2 fps face-motion envelope through `TelopLayout.Project`, with margins and subtitle bands as obstacles. Try material widths 94/88/80/72%, preferring lower placement. Missing face samples or no fit at ≥72% switches material full-screen with captions reserved. `PipSpec.Shape` retains circular compatibility; rectangular crops use `CropX/Y/W/H` (zero = full frame) with preserved aspect ratio. Existing secondary-footage rights, seeking and drift handling apply.
- Historical tests in [MultiSourceTests](../../../tests/VideoCreator.Tests/MultiSourceTests.cs) measure rotated-source rendering, marker timing/background pixels, moving-face/caption exclusion, shrink/switch behavior, absent faces, drift, scenes, stepped delay/unrelated-audio rejection and crop exclusion. [AssetUploadTests](../../../tests/VideoCreator.Tests/AssetUploadTests.cs) exercise detection/frame/save/rejection and sync invalidation. An iPhone portrait HEVC + Teams 16 fps sample matched unique slide-transition frames at delays 3.585–3.622 s against planned 3.598 s (within 1/16 s). Static slides cannot establish timing by average matching.

#### Replacing recordings with original PowerPoint slides

Optional originals avoid meeting-video compression. [SlideDecks](../../../src/VideoCreator.Core/Media/SlideDecks.cs) accepts Screen `POST /api/assets/{id}/deck`, writing 3840 px `assets/<recording>.deck-<8 chars>-slides/slide-NNN.png`, or `slide-NNN-sKK.png` for click builds. Each upload gets new names, so decks of different recordings with the same file name never mix and a failed conversion leaves the current deck intact; a replaced or removed deck's files are deleted unless another asset's deck or an edit plan (its PiP refers to slide images by path) still uses them. While the project generates or exports, a deck cannot be added or removed (409 `E-PROJECT-BUSY`): the running job holds it in memory. A zip may hold 500 images, each at most 64 MB and 1 GB in total, counted on the bytes actually inflated (not the sizes the zip declares). Windows PowerPoint COM runs in a separate Windows PowerShell process with an ASCII temporary script. Without PowerPoint, LibreOffice uses its bundled Python/UNO, a private headless profile and per-page GraphicExportFilter PNGs; use `VIDEOCREATOR_SOFFICE` outside standard Windows/macOS/Linux locations. Without either converter, accept naturally ordered PNG/JPEG ZIPs. `deck.source` is `powerpoint/libreoffice/images`; DELETE removes the deck; GET slides/{n} returns a width-480 JPEG, final step if built.

- Entrance/exit effects, including paragraph builds, produce click-step images (`SlideImage.Step` 0–N), not emphasis/motion paths. PowerPoint uses MainSequence click groups and initial entry/exit visibility. LibreOffice reads animation click groups and AnimateSet Visibility, hiding paragraphs with text transparency 100 and transparent bullets without changing numbering. Matching distinguishes steps but does not penalize another step of the same slide as a competing slide.
- Sample grayscale 640×360 at 2 fps; compare 64×36 material crops with originals using ZNCC. Accept best ≥0.85 and a margin ≥0.2 above another distinct slide (mutual similarity <0.95). Historical 25-slide scores: slideshow 0.95–0.99 (runner-up ≤0.29), transitions 0.73–0.78, edit/desktop ≤0.30. Bridge gaps shorter than 1.5 s between neighboring slides. Cache asset-time `SlideSpans` with Step by recording and deck.
- PipPlanner splits PiP/switch clips at slide boundaries and fills `PipSpec.Image` / `ReframeSpec.Image` only for matches; unmatched footage remains recorded video. Renderer preserves material placement/aspect. `SwitchFrame` preserves aspect and widens a too-wide crop centrally to include surroundings.
- Scene kinds are `slide` (originals match ≥60%), `fullscreen` (taskbar-free full screen ≥60%), otherwise `screen`; include slide numbers visible ≥0.5 s. Without saved selection, UI suggests slide scenes, or fullscreen without originals, but saves only after confirmation.
- `main_min_scale` (P11 0.72) permits top-aligned main-image shrink, with blurred background fill. Only if placement fails, try 0.85 down to the minimum (1 disables shrink). `caption.avoid_faces` moves subtitles to the nearest unoccupied safe-zone height, with `allow_outside_safe` permitting outside placement. S-04 shortest-shot QA merges adjacent same-camera, continuous-source, same-geometry clips split only by a slide image.
- Historical tests cover matching-image pixels in PiP/full-screen, switch aspect, bridged gaps/kinds, caption movement and `TelopLayout.Project` consistency, and S-04. The 25-slide real deck matched slides 1–3 at 0.98/0.90/0.95; independent output-crop ZNCC found the correct slide at 1.000 (runner-up ≤0.28), without PiP/UltraFace overlap.
- Synthetic click builds (three entering paragraphs and an exiting shape) were degraded into a synthetic recording rather than captured from a slideshow. Both PowerPoint and LibreOffice tests `Slide_build_steps_match_their_own_step_in_the_recording` / `Click_build_steps_render_as_in_the_slideshow` matched their own steps at z≥0.986 and correct boundaries. LibreOffice exported the real 25-page deck in 19 s vs PowerPoint 8 s, with matching scores 0.985/0.899/0.950 vs 0.984/0.901/0.953. Render differences (PSNR 20–24 dB) did not change matching.

Limitations: entrance/exit only, no emphasis/motion paths or embedded slide videos. Font substitution can alter LibreOffice output; unmatched intervals stay recorded footage, including demonstrations.

#### Improving enlarged screen recordings at final export

[ScreenEnhancer](../../../src/VideoCreator.Core/Planning/ScreenEnhancer.cs), tested by [UpscaleTests](../../../tests/VideoCreator.Tests/UpscaleTests.cs), enhances only final-render rectangular PiP/fixed `screen` reframes enlarged by >1.05, excluding original-slide images. Typical 1920×1080 meeting footage displayed at width 1014 is downscaled and logged as unnecessary.

- `BrandKitEnhancer.SelfCheckAsync` downscales the recording crop to 2/3 and reconstructs it with lanczos/super-resolution. Accept only VMAF-NEG improvement ≥0.01 and XPSNR loss ≤0.1 dB; no improvement/unmeasurable metrics retain lanczos. Cache per recording/crop.
- For accepted pieces, enhance to display size with one second of crossfade allowance, cache under `cache/<recording>/sr/`, and substitute `PipSpec.Video` / `ReframeSpec.Video` for that render only. Do not change saved plans. Missing/unreadable models or rejection retain lanczos with reasons in notes; half-size previews are not enhanced.
- Historical 640×360 → 1032×580 synthetic PiP: VMAF-NEG +0.45, XPSNR +0.44 dB; output crop PSNR 45.6 dB against same-frame lanczos, vs 25.8 dB at ±1 frame, confirming timing. Second run reused cache. Tests cover downscale/original slides/missing models. The real 1626×912 crop displayed at 1014×570 needed no enhancement.

Check fast face motion, missed detections, semantic relevance and small text manually. The 72% width floor is not an OCR readability guarantee.

#### Layout diagram for multiple assets

[LayoutPreview](../../../src/VideoCreator.Core/Planning/LayoutPreview.cs), `GET /api/projects/{id}/layouts`, and [layout-preview.js](../../../src/VideoCreator.App/wwwroot/js/layout-preview.js) show animated vertical composition when two or more assets exist.

- Reuse generation geometry: `TelopLayout.Project`, `PipPlanner.PlaceInset` / `SwitchFrame`, `ScreenLayout` lower-left circle and `AssWriter.Band`. Main is role Main or first asset; P11 requires exactly one Screen and saved scenes; P10 uses Screen or auto-detects; P7 uses speaker numbers or microphone energy.
- Cached `faces.json` gives median face edges, preferring selected-scene times (`face_basis:measured`). Otherwise show an upper-third typical face and disclose `typical`. Return role/visibility issues such as `need_screen/no_scenes/many_screens/only_main/auto_speaker`.
- Beat times are representative, looping 4–12 s; actual changes depend on speech/screen activity. A/B colors identify the same asset in list, diagram and steps. Large diagrams use role img and text steps; small card diagrams are decorative. Reduced motion freezes a representative PiP/screen beat.
- Historical `Layout_preview_uses_the_planner_geometry_and_flags_role_problems` checks geometry/caption exclusion, measured-face shrink, P10 circle and role problems. [verify-layout](../../../ui/verify-layout.mjs) checks two synthetic assets, A/B labels, four animated beats, role updates, API geometry and reduced-motion stills. [verify-localization](../../../ui/verify-localization.mjs) checks all C# beat/issue/box text in four languages.

## 12. Variety presentation (P1/P3), masking, and thumbnail candidates

The basis is measurement of two Japanese variety videos, about 14 minutes each: a TV clip and a YouTuber project. Windows OCR processed every two seconds across the entire videos and 4 fps at high/low-engagement intervals; character height was calibrated using M PLUS 1p (OCR character height ≈0.63×Fontsize). Measurements were correlated with heatmaps/comment timestamps. Liveliness came **not from faster cuts** (ASL 3.2–3.7 seconds), but (1) persistent information, (2) large text-size differences, information:speech:punchline ≈1:3:5, and (3) masking/editor reactions.

| Item | Change (only presets with `telop.look = "variety"`; P1/P3 version 1.1.0) |
|---|---|
| Captions | 124 px, formerly 80; condensed ScaleX 85%, outline 10; **ten characters/line**, formerly 14. Black blurred halo beyond outline, using a separate transparent-text/thick-outline/`\blur10` layer. White text remains readable on white sets. |
| Red emphasis words | Color AI's verbatim transcript-extracted emphasis terms red inside captions, using valid emphasis-telop text; at least two characters, longest terms first. Escape each character before inserting color tags. |
| Punchlines | Emphasis: yellow 210 px/black outline 14/shadow 4. Reactions: white 180 px on red backing, BorderStyle 3. Onomatopoeia: 160 px. **Only one at a time:** a later item cuts off a prior one shown ≥0.8 seconds, otherwise suppress the later. Simultaneous priority: emphasis > reaction > onomatopoeia. |
| Headings | Already persistent from after hook through end; change appearance only to a “Q. bar,” light-blue strip/navy 56 px text. |
| Metrics | Centralize font size, outline, ScaleX, and vertical bands in `AssWriter.Metrics`/`AssWriter.Band`; rendering, automatic shrink, and face-overlap S-05 use identical values. Standard values unchanged. |
| Masking | Generation accepts up to 20 masked terms, ≤30 characters each. Match case-insensitively with NFKC full/half-width normalization, **across ASR word boundaries**. Mask transcript before generating telops so caption splits cannot leak terms. Mask AI hooks/headings/emphasis/reactions/cards/series chapter names with ●. Silence dialogue over matching word intervals and overlay 1 kHz beeps only there, before BGM ducking. |
| H-10 (new hard check) | Shown only when terms exist. (1) No term remains in enabled telops/cards, including manual edits; (2) **independently recalculate intervals from the original transcript** and verify all are beep-covered. Either failure blocks export. |
| Thumbnail candidates | Sample punchlines (emphasis, approved reactions, onomatopoeia, counters) after full appearance, start+0.45 seconds. Detect faces in exported frames and select two with **largest faces**, ≥2 seconds apart, plus the original opening frame. Without face model, chronological selection. Variety saturation ×1.6; reference thumbnails were ×1.7–1.8 body saturation. |

### Verification

- **Telop frequency/face avoidance:** display emphasis at every occurrence rather than only the first, filling gaps with short verbatim phrases at roughly four-second intervals. Caption generation/SRT unchanged. New plans store source-coordinate face analysis in `telop_faces`; `TelopLayout` repositions at render time, reevaluating after review edits to text/time/enabled state. Account for face tracking, fit, blurred background, zoom, screen/insets, cuts, and crossfades. Protect movement envelopes between face samples plus 32 px; also avoid screen-recording bands. Without a safe position or with missing analysis, suppress only the decorative effect and record why. Old plans without `telop_faces` retain previous placement; regenerate to apply. Two-fps detection can miss faces/rapid motion. S-05 independently redetects exported video, checking rectangle intersections near start/middle/end, including headings/SFX. `TelopLayoutTests` compare frequency on identical 30-second input, coordinate conversion/missing data/motion/cut boundaries, and actual standard/variety libass pixels versus detected faces.
- **Other presets unchanged:** compare prechange git-worktree versus postchange EditPlan telop/audio and ASS bytes for all ten presets. Only P1/P3 differ; P2/P4–P10 match.
- **Metrics match libass:** render captions/emphasis/reactions at 1080×1920 and ensure pixel bounding boxes fit `Band` and safe zone. Geometrically check simultaneous bands (caption/punchline, counter/punchline) do not overlap. This found a 1.2 px backing/caption overlap; move punchline band up ten px.
- **Characters/line:** proposed eight-character limit made 11/28 P3 captions exceed six CPS, versus old 6/18. Ten characters gives six P3/seven P1 violations, comparable to previous behavior. Ten fits 124 px/ScaleX85 without shrink.
- **Readability, independent Windows OCR:** overlay actual P3 output on a white studio video, reduce to Shorts-list width 270 px, OCR it. Caption heights 49–51→76–81 px, emphasis 61→129. Previous OCR misread 「1万円なんで」; new appearance read correctly.
- **Beep:** mask 2.0–3.0 seconds in 440 Hz dialogue. Goertzel measurement of decoded PCM shows 440 Hz inside >40 dB lower than outside, and 1 kHz inside >40 dB higher.
- **End-to-end masking:** create a plan from real transcription where `1万円` spans words, specifying full-width `１万円`. Verify absent from telops/SRT/ASS/AI hooks; H-10 passes, manually restoring the text fails, removing beep fails.
- Real app: API rejects 21 terms/31 characters with 422. Playwright/Edge confirms generation input persists and restores on reload.

Limitations: only AI-selected emphasis terms turn red; grammatical subjects are not parsed. Halo is always present regardless of background brightness, unobtrusive on dark backgrounds. Reference measurements are long landscape videos; portrait Shorts conversion uses screen-width ratios.

## 13. Evaluating video-analysis services (Video Indexer / Content Understanding)

> Historical comparison/prototype record only. The evaluation scripts, VI integration, infrastructure and dedicated tests described here are absent from the current repository. These procedures cannot be rerun here, and setting `VideoIndexer.Enabled` does not enable a supported feature. Use the current [technical reference](../technical-reference.md) for available customization points.

**Question:** does Azure AI Video Indexer (VI) or Azure Content Understanding (CU, GA `2025-11-01`) improve analysis accuracy? **Answer:** only **laughter/applause detection** improved, so only that VI function was implemented, off by default. Transcription, shots, and semantic video descriptions were no better, or improvement could not be demonstrated.

### Method: establish ground truth independently of the services

| Evaluation set | Ground truth construction | Measurements |
|---|---|---|
| `bench.mp4`, 515 s, historical `spikes/15a-make-ai-bench.cs` (unavailable in this checkout) | Crop real single-fixed-camera Hub Radio recording wide/left/right, joining at **known times**: 44 boundaries, 41 hard cuts including 11 same-composition jump cuts, two dissolves, one fade to black. Burn in eight known-time texts. Audio: **34 real Google FLEURS ja_jp test recordings with human transcripts**, interleaved with **real ESC-50 recordings**, five laughs/four applause/six confusable sounds. | CER, speech onset, shot F1 ±0.5 s, laughter/applause, screen text |
| `events.mp4`, 1,475 s, historical `spikes/15b-make-event-bench.cs` (unavailable) | Insert **all 40 laughs and 40 applause** from ESC-50 plus 40 coughs/knocks/dogs/babies/typing/footsteps between 120 FLEURS utterances. | Laughter/applause, larger sample to check chance effects |
| Real 18-minute Hub Radio recording | No ground truth | Agreement across three methods, CU description content, time/cost |

Feed **the same file** to all three; save raw VI Index JSON, CU `result.contents`, and current transcript/signals; score with historical `spikes/15-video-analysis.cs` (unavailable). Normalize CER using NFKC, punctuation removal, and kanji/Arabic numerals (“一万”/“1万”→10000). VI: Advanced audio+video, ja-JP. CU: segmented analyzer based on `prebuilt-video`, gpt-4.1, with Japanese summary, screen text, nonspeech sounds, and highlight-score fields.

One ground-truth error was corrected: FLEURS silence contains ~−45 dB noise; defining speech as within 30 dB of peak placed onsets up to 2.5 seconds early, exposed by all methods' median errors of 1.4 seconds. Rebuild only ground truth using noise floor+12 dB; audio hashes confirm unchanged media. Median errors became 0.08–0.13 seconds.

### Results: bench.mp4

| Item | Current | Video Indexer | Content Understanding |
|---|---|---|---|
| Transcription CER | **4.74%** | 9.74% | **4.34%** |
| Word timings | Yes | **No**, phrase only | Yes |
| Speech-onset error, median/90th percentile | 0.12/0.36 s | 0.08/0.33 s | 0.13/12.7 s, omissions at segment joins |
| Shot F1 ±0.5 s | 83%, P100% | 84%, P100% | 85%, P97% |
| Same-composition jump cuts | 0/11 | 0/11 | 0/11 |
| Dissolve/fade ±1 s | 0/3 | 1/3 | 2/3 |
| Laughter, five events | P29% R80% | P75% R60% | P50% R20%, LLM inference |
| Applause, four events | Not supported | **4/4** | 0/4 |
| Screen text, eight items | Not supported | 7/8 | 7/8 |

### Laughter/applause: events.mp4, 120 events

| Method | Laugh recall | Laugh precision | False laughs among 80 nonlaugh events | Applause F1 |
|---|---|---|---|---|
| Current actual behavior | 23%, 9/40 | 60% | 4 | Not supported |
| Current classifier over all intervals | 68%, 27/40 | 39% | **21**, including dogs 11/applause 9/knocks 5 | Not supported |
| **VI app route: audio-only 16 kHz FLAC** | **68%, 27/40** | **82%** | **4**, babies crying | **79%, P100%** |

- Low current recall came from `LaughDetector.DetectAsync` evaluating **only the first 60 intervals**, the first 310/1,475 seconds here, not from its classifier. Removing the cap matches VI recall but more than doubles false detections, 42 versus six, adding laughter telops to dogs/applause. Do not change the cap here because it changes default behavior and raises false positives.
- VI versus actual-current recall difference: Fisher exact p=1.0×10⁻⁴. MP4 upload and app audio-only route gave similar accuracy: laughter F1 75%/74%, applause 81%/79%.

### Real recording: 18 minutes

- Transcription: CU/current differ 2.6%, both Azure Speech family; VI/current 16.1%.
- Shots: fixed camera, truth zero; current/VI zero, **CU ten false positives**.
- Laughs: current five, VI four, one shared. Cannot judge without ground truth. Audio extracts around detections and a marking sheet are available for listening, under remaining verification below.
- CU descriptions: all 19 segments say “two men sitting in chairs discussing…” plus conversation summaries; highlight scores nearly flat at 6–8. They add no new evidence beyond the full transcript already read by current AI selection.

### Cost/time: Azure Retail Prices API, JPY, japaneast, 2026-11-08

| Service | Unit price | 18-minute recording | Processing time |
|---|---|---|---|
| Current Fast Transcription | ¥56.96/hour | ¥17 | 20 s transcription |
| VI Advanced Audio, adopted route | ¥6.33/minute | ¥114 | About 9–11 min, parallel with AI selection |
| VI Advanced audio+video | ¥23.73/minute | ¥427 | About 9 min |
| CU: extraction ¥158/hour + contextualization ¥0.16/1K tokens + gpt-4.1 | About ¥550/hour | About ¥165 | About 13 min |

With gpt-4.1 at 50K TPM, CU's **entire job failed** with 429 even for eight minutes; 300K TPM succeeded. A ¥10,000 monthly budget buys about 26 hours of new-video VI laughter/applause detection. Cached results avoid charges on regeneration.

### Decision and implementation

| Analysis | Decision | Reason |
|---|---|---|
| Laughter/applause | **Adopt optional VI, off by default** | One-seventh false detections; also applause. False detections directly become on-screen laugh telops/reaction shots. |
| Transcription | Keep current | VI roughly doubles CER and lacks word times. CU comparable, six characters out of 1,520 difference, and same word-timing family. |
| Shot boundaries | Keep current | Difference one/two events; all miss 0/11 jump cuts; CU false positives on real recording. |
| Screen OCR | Do not adopt | Good 7/8, but no current app use. |
| CU semantic description | Do not adopt | No extra interview information beyond transcript, flat highlight scores, ~10× cost/~40× time. Without human highlight truth, cannot claim improvement. |

Historical implementation: `src/VideoCreator.Core/Audio/VideoIndexerAudioEvents.cs` (no longer available): keyless ARM `generateAccessToken`, AdvancedAudio/ja-JP/private upload → wait → read `audioEffects` → **delete upload**. When `VideoIndexer.Enabled=true`, [PipelineRunner](../../../src/VideoCreator.Core/Pipeline/PipelineRunner.cs) started immediately after signal analysis, waited in parallel with AI selection, and consumed results just before edit planning. Per-source `audio_events_video-indexer.json` cache. Failure warned/fell back to existing detection, not stopping generation. UI displayed destination and estimated/actual costs. Historical infrastructure `infra/video-analysis.bicep` (unavailable) included VI account/storage with shared keys disabled and default-deny except trusted Azure services/user-assigned managed identity/CU test model deployments. Historical tests: `tests/VideoCreator.Tests/AudioEventTests.cs` (unavailable). These references document the original evaluation, not currently available functionality.

### Remaining verification and limitations

- **Real-recording laugh correctness:** no ground truth. Follow `spikes/15-video-analysis.cs` to create ±1.5-second detection extracts and mark “laughter/not laughter.” Human labels permit precision measurement.
- ESC-50 isolated laughter differs from conversational laughing-while-speaking/quiet chuckles. VI returns applause as `CrowdReactions`, not distinct from cheers. No feature yet uses applause, such as applause telops.
- Semantic description might help visually driven games/sports/demonstrations. Only interviews were tested; no decision until measured against human highlights, such as PRD §14.2 Mr. HiSum.
- Organization policy changes storage `publicNetworkAccess` to `Disabled`; VI access still succeeds with default-deny/trusted-Azure-service access.

## 14. Aligning part boundaries with discourse breaks: SplitCues

**Problem:** the actual 18-minute Hub Radio Ep.014 two-part output ended part one “…I think you should definitely go somewhere, and one more thing, this is a little…” and began part two “a rather interesting impression, I thought….” It cut mid-thought.

**Cause from raw data:** candidates were sentence boundaries, but Azure Fast Transcription merged “…I think” and “and one more thing…” without punctuation. Word timings show a **0.36-second pause** after “I think,” the real break. AI outlining gave the next “a rather interesting…” line split ease nine. Boundary scoring ignored whether the preceding sentence was complete, so accepted it. The fixed camera produced zero shot boundaries, offering no clue.

### Research: YouTube/TikTok splitting

| Source | Finding | Applied |
|---|---|---|
| Creator YouTube chapters, YTSeg/EACL2024, and §9 | Chapters mark topic boundaries just after the previous point is completed. | Closure detection below |
| TikTok Part1/Part2 guidance | End a part with a completed question/setup, answer next part; **never midway through the setup**. | Questions count as closure; strong interruption penalty |
| J/L cuts, shifted audio/video | Editors wait until laughter/reactions finish; fade/scene change signals a break. | Bonus just after laughter; penalty inside; fade/shot bonus |
| AutoShot research: ~30% short-video transitions gradual; PySceneDetect F1<0.6 | Frame-difference scdet misses dissolves/fades, also §13 0/3. | Detect fades with `blackdetect`; dissolves excluded below |

### Mechanism: [SplitCues.cs](../../../src/VideoCreator.Core/Planning/SplitCues.cs), series only

| Cue | Decision | Boundary score |
|---|---|---|
| Restore missing sentence ends, `Resegment` | Split within a sentence between words when the left ends strongly, e.g. Japanese polite declarative endings, and a ≥0.3-second pause follows. Change only sentence boundaries, never words; every word belongs to exactly one sentence. Do nothing if sentence text does not match concatenated words. | More boundary candidates |
| Prior ending, `Closure` | Complete statement +1, question +0.6, trailing “…but.” zero; truncation at comma/conjunction (“but/and/because…”), demonstrative/filler (“this/a little/um…”) −1. | +0.3×closure; **interruption −2.0**, larger than max AI ease bonus1.6 |
| Next beginning, `Continuation` | Back-references such as “and,” “therefore,” “then,” “right,” skipping introductory “yes/well”: −1; demonstrative −0.6. | ×0.8, weaker because conversational “therefore” can be mere preamble |
| Summing-up words | Ends with “so,” “that is all,” “thank you.” | +0.4 |
| Laughter | Ends just before boundary / crosses boundary | +0.3 / −0.5 |
| Video | Fade, `blackdetect=d=0.2:pix_th=0.10`, same decode as scdet / shot boundary | +0.8 / +0.4 |

The AI-outline prompt (`series-1.1.0`) explicitly allows high split ease only when the previous line ends completely or as a question and the next line starts independently. If no complete boundary exists within duration tolerance, warn which part ends mid-thought. Explanations show evidence such as “complete sentence ending,” “video fade,” “just after laughter.” Renaming cache to `signals.v2.json` automatically reanalyzes fades next generation, about two extra seconds for 18 minutes.

### Verification: [spikes/16-split-cues.cs](../../../spikes/16-split-cues.cs), [spikes/16-split-cues-check.py](../../../spikes/16-split-cues-check.py)

| Item | Before | After |
|---|---|---|
| Ep.014, two parts, AI, reproducing actual failure | 8:32 “…this is a little｜a little interesting…” **interrupted** | **8:30.8 “…I think you should go somewhere｜and one more thing…”** |
| Ep.014, two parts, no AI | 9:26 “…because I'm doing it.｜And, completely…” continuation | 8:30.8, same as above |
| Ep.014, four parts, no AI | Second boundary “…somehow, this.｜do.” interrupted | All three complete/independent; second8:30.8 |
| Regression, 30-minute synthetic talk, truth “Next segment…” | 16:45.9 correct | 16:45.9 correct, with/without AI |
| Closure agreement with janome/IPADIC, all313 Ep.014 boundaries both could classify | — | **97.0%,224/231**; seven disagreements conversationally complete ellipses such as “Absolutely,” “Exactly.” |
| Sentence before boundary, independent janome | Two-part AI ends on adverb “a little,” incomplete | Auxiliary “ます” base form, complete |
| Synthetic52s, two cuts/two dissolves/two fades at known times | scdet fades0/2 | **scdet+blackdetect fades2/2**, zero false positives |
| [SplitCuesTests.cs](../../../tests/VideoCreator.Tests/SplitCuesTests.cs) | Two split tests fail when cues disabled, proving effect | All238tests pass |

For listening comparisons, export ten seconds either side of each boundary to `spikes/out/split-cues/cut_<method>_<before|after>_<n>.wav`.

### Azure use: ¥100,000/month budget

No additional resources. The failure was linguistic—missing sentence boundaries and scoring ignoring them. §13 found VI/CU shots comparable to scdet, F1 83–85%; fixed-camera interviews offer no visual boundary evidence. Existing AI outlining is reused with improved prompts at unchanged cost.

### Limitations

- Dissolves undetected, synthetic0/2. Edited sources with many gradual transitions need a trained model such as TransNetV2, not implemented.
- One synthetic hard cut between similar-brightness colors scored7.1, below existing10 threshold. Keep threshold evaluated in §13.
- Weights manually chosen because no Japanese conversational split-ground-truth data. Closure checked against morphology; splits against actual failure/synthetic truth. Viewer desire to continue was not measured.
- Laughter uses existing classifier; low §13 precision motivates small weight.

## 15. Choose only scene/topic boundaries: scene-first splitting

Through §14, equal duration came first; without a topic break in range, select a linguistically convenient point inside it. Example: splitting a ten-minute source containing seven minutes Azure then three Copilot around the five-minute midpoint. Three changes:

1. **Scene first**, `SceneStrength`/`Split` in [Series.cs](../../../src/VideoCreator.Core/Planning/Series.cs): establish scene boundaries solely from topic-change evidence—vocabulary shift, transition phrases, AI chapter starts, fades—then split using **only those boundaries first**. Permit 30–170% of target duration, minimum60seconds/part; notify when deviation exceeds ±25%. Pauses, closure, laughter, shot cutting score *where* to cut but are not scene evidence. Only if too few boundaries exist, fall back to length-first and warn “Splitting within a topic.”
2. **Semantic topics**, [TopicEmbedding.cs](../../../src/VideoCreator.Core/Planning/TopicEmbedding.cs): vectorize sentences with existing Microsoft Foundry `text-embedding-3-large`. Mix TextTiling valleys of mean vectors in adjacent30/60/90-second windows with lexical valleys at0.7:0.3. If `Llm.EmbeddingDeployment` empty/offline, lexical only. Vocabulary alone creates false valleys through paraphrase/ASR variability within one topic or hides real changes through shared terms. Cache vectors at `cache/<source>/topic_embed.json`, under ¥1/18minutes. Only existing Microsoft Foundry destination; never for `provider=none`/`LocalOnly`.
3. **Multiwindow lexical valleys:** replace single45-second window, prone to chance dips from sparse words, with30/60/90-second average.

### Verification

| Method | Result |
|---|---|
| Ground-truth synthetic talk, [TopicFidelityTests.cs](../../../tests/VideoCreator.Tests/TopicFidelityTests.cs), no topic announcements, shared terms, **complete sentence/long pause/laughter/“so” trap at clock midpoint**;5/5,6/4,4/6,7/3,3/7,and two three-part cases | Before, `SceneFirst=false`,3/7 cuts the midpoint trap, reproduced and fixed in test. After, **all seven within ±one sentence of true topic start**. Lexical-only fails this synthetic case at chance valleys; semantics required. Tests use substitute semantic vectors; real model checked below. |
| Ten minutes of one topic | Warns no break, explicitly within-topic |
| Real Ep.014,18minutes: independent gpt-4.1 **blinded to condition** rates ±90seconds around boundaries for same-topic0–10, [18-scene-check.cs](../../../spikes/18-scene-check.cs) | Across54locations, only **11%** clearly different≤2, **63%** same≥7; random cuts interrupt discussion nine times in ten. Two parts8:31 unchanged,2–3. Three: old6:35=**7**,13:04=2→new7:09=**1**,12:59=2. Four: all three new boundaries2. **All new boundaries separate topics.** |
| Full tests | 247/247 pass |

Cosine similarity over ±90seconds alone could not distinguish topic changes within the same technical domain, cos0.81–0.88. Embeddings therefore help propose valleys; verification uses another AI's blind judgment.

### Limitations

- Boundaries derive from vocabulary/semantics/AI topics. Near-monothematic videos offer only small differences, with warning.
- Durations can diverge substantially, e.g. seven/three minutes. For balance, choose count/duration compatible with topic boundaries.
- Only one judging AI; agreement with humans unmeasured. Public datasets such as YTSeg lack Japanese.

### 15.1 Does “send the entire transcript to AI and request timestamped chapters” work, including nontechnical topics?

Conclusion: **yes, but asking for “chapters” oversegments; request only main-topic changes.** The app already used full-transcript AI [OutlineAsync](../../../src/VideoCreator.Core/Planning/Series.cs), without distinguishing small headings from major changes. Ask AI to mark `major` for a new main topic versus `false` for a subheading; do not count subheadings as scenes. Prompt explicitly includes casual conversation, daily life, hobbies, work, not only technology.

[19-topic-methods.cs](../../../spikes/19-topic-methods.cs) joins separately gpt-4.1-written colloquial dialogues with known starts into three38–48-minute videos, six changes each. **Mostly nontechnical:** cooking, babies crying at night, professional baseball, household finances, Kyoto travel, sleep, movies, summer festivals, matchmaking, cats, changing jobs, pensions, hiking, moving, Korean dramas, dieting/exercise as adjacent related topics, side work, neighborhood associations, soccer. Technology: one Azure/Copilot topic. Evaluator does not see truth.

| Topic-start detection, match within ±3 sentences | Precision | Recall | F1 |
|---|---|---|---|
| Lexical only, offline | 30% | 83% | 44% |
| Lexical + semantic embeddings | 77% | 94% | 85% |
| AI chapters, line numbers, all small chapters | 23% | 100% | 38% |
| AI chapters, timestamps, same | 23% | 100% | 38% |
| **AI chapters, line numbers, major only** | **100%** | 94% | **97%** |
| AI chapters, timestamps, main-topic changes only | 100% | 100% | 100% |

- Position: over90% of AI chapters **exactly match** true sentence, zero-sentence error. Timestamp mm:ss differs from nearest sentence start by only0.3–0.5seconds on average. Both work. App retains line numbers, directly tied to transcript sentences without rounding/hallucinated times.
- Actual splitting,2/3/4parts×3videos=18boundaries: clock halves **11%**, lexical length-first72%, lexical scene-first72%, lexical+semantic scene-first83%, AI-outline scene-first **100%**, AI+semantic **100%**.
- Real Ep.014 new boundaries: blind gpt-4.1 four-part ratings2/4/2,three-part2/1; only7% of random locations clearly different.
- Limitations: synthetic LLM-written/LLM-judged dialogues may be easier than noisy ASR/tangential real conversations. No nontechnical real recordings or human agreement measured. Without AI, lexical only,F1 44%, raises within-topic risk and warns.

## 16. Keep multiple patterns (Jobs) per project and restart from earlier stages

`Project 1 --- n Job`: each generation adds a Job/pattern without deleting previous ones. Candidates/plans/exports belong to their Job; files live in `render_id` directories, avoiding cross-pattern overwrites.

- List: `GET /api/projects/{id}/patterns`, name/settings/status/candidate/approval/export counts/processing state; shown as “Created patterns” on source/pattern screen.
- Restart: “Create again from these settings” loads settings, edits then generation create a new Job with `derived_from_job_id`. Completed workflow steps (Edit settings/Generate/Review & edit) link back.
- Delete individually: `DELETE /api/jobs/{jobId}`, `JobDeletion`, deletes only that Job's candidates/plans/all preview/final renders, recorded export files (in `Artifacts/{pattern name}/`, plus the pattern folder and `Artifacts` once empty; also in earlier versions' `{work folder}/{pattern name}/`), `Artifact/{render}` via recycle bin (and legacy `exports/{render}`), previews, `rejected/{render}`, QA directories. Keep sources/rights/BGM/otherJobs/cache/project folder.
- Safe behavior: generation/export/preview rebuild returns409 `E-JOB-BUSY`. If files cannot be deleted, DB unchanged, `E-FILE-IN-USE`. If saved workflow points to deleted Job, return to source/pattern screen.
- Verification: [PatternTests.cs](../../../tests/VideoCreator.Tests/PatternTests.cs): delete one while preserving other/source/files, reject busy, unchanged on file failure. Real Edge/Playwright checks list/settings inheritance/delete confirmation/step links.
- Limitation: changing source roles/offset/transcript affects existing plans, but does not reselect their candidates. Use “Create again from these settings” for a new pattern.

### 16.1 Reuse previous analysis or restart from the beginning

Each generation chooses “Previous analysis results (from other patterns),” `JobOptions.ReuseAnalysis`, JSON `reuse_analysis`, default reuse. Choice is not saved; every time starts with reuse. Choose redo after app updates change analysis, for example.

| Item | Reuse, default | Redo |
|---|---|---|
| Analysis proxy/16kHz audio/transcript/shots/volume/silence/laughter/faces/screen classification/topic embeddings/BGM tempo | Use `DataDir/cache/<sha256[..16]>/` if present | Recreate each once in this generation and overwrite for subsequent reuse |
| Camera auto-sync | Reuse measured result | Measure again; keep manual offset |
| Speaker assignment | Preserve | Preserve |
| Review-corrected transcript | Preserve | Replace with new transcript; UI warns |
| AI highlight selection/plan/preview | Every time | Every time |

- Cost: estimate `GET /api/projects/{id}/estimate`, `scopes`/`analysis.redo_scopes`, and Job actual `cost` count reused ASR as zero minutes. UI shows extra redo cost and prior `analysis.updated_at`.
- “Create again from these settings” and candidate regeneration `/api/jobs/{id}/regenerate` use reuse, not inherited redo.
- Source-hash cache shared across projects. Redone results are reused by later generations in those projects. Atomic temporary-file replacement prevents concurrent preview rebuilds reading partial writes.
- [AnalysisReuseTests.cs](../../../tests/VideoCreator.Tests/AnalysisReuseTests.cs): first ASR once; second reuse no new call/no modified cache timestamp/zero cost; redo another ASR call and rebuilt proxy/signals/transcript.

## 17. Recommended QA fixes, “Automatically repair with Copilot,” and timestamped right-hand panel

Review/edit “Automatic checks” is an independent rightmost panel, below preview/telops at width≤1240px, single-column≤900px. Findings explain what/why/how to fix using **finished-video time**.

- Per-check approval/revocation records review of completed checks. “Approve all” also approves all captions, cards and ticker items, including disabled ones, refreshes an existing candidate approval for the new plan, and reevaluates and approves completed checks. It does not newly approve an unapproved candidate. Unrun checks are excluded; other failures, warnings and export constraints remain.
  - `PUT /api/editplans/{id}/qa/approval`: send `plan_hash`, `checks: [{check_id, result_hash}]`, `approved`; bulk adds `approve_all: true` and every performed check, including those already approved. Save plan and candidate together only when the observed hashes match. Empty, duplicate, unknown, unrun or incomplete bulk targets return 422; stale plans/results or an active export return 409; no partial save.
  - `EditPlan.qa_approvals` stores time, reviewer and plan/result hashes. Reevaluate after retrieval, editing, repair, undo and preview updates, returning matching `QaResult.review_approval` records. Edits invalidate all; changed external results invalidate affected checks. Review records themselves are excluded from `EditPlanFingerprint`, but bulk content approval invalidates previews and exports when it changes the plan. Display-only advice is excluded from result hashes.
  - A valid current-plan preview contributes measured H-05 and production-only unrun checks. H-05 can be approved individually or in bulk; changed measurements require reapproval. If bulk approval changes the plan, stale preview measurements are excluded.
- Locations: `QaResult.items`, `QaItem` target id/type `telop/insert/clip/asset/audio`, message, final `start`/`end`. Telop times are body time, shifted through `InsertMap.ToFinal` for openings/cards/closings, [QaEngine.cs](../../../src/VideoCreator.Core/Qa/QaEngine.cs). Panel timeline lists findings; clicking seeks video/highlights corresponding telop/transition. Playback synchronizes timeline playhead/current findings/telop row.
- Recommendations: `QaResult.advice`, `QaAdvice` text and `rule`/`ai`/`manual`/`none`. Per-check table: [QaAdvisor.cs](../../../src/VideoCreator.Core/Qa/QaAdvisor.cs).
- Repairability preassessment, `QaRepair.Assess`, attached to get/save/repair/undo responses: for each finding predict repair without executing, add `QaItem.repair` rule/ai/none and reason `QaItem.note`. S-01/S-02/S-08 captions run the same repair candidates through word-level `LocalOk`; any passing→rule. H-10/H-11 validate rule changes through full QA. AI only when LLM configured. Each check returns `advice.fixable` count and `advice.remaining`, e.g. “N unrepairable findings remain warnings (counts by reason).” Zero fixable→`advice.repair=none`. S-01 derives rates from word times: “Speech X chars/s; even including available surrounding time, Y chars/s (limit Z),” explaining why maximum verbatim duration still exceeds threshold.
  - UI shows “Repair this check (N findings)” only if≥1 fixable, fixable findings first; fold others with reasons under “N cannot be repaired automatically.” Unrepairable checks show that explicitly, no repair button. Top button shows item/finding counts beneath and disables at zero.
  - Real data,12plans/520–570captions each/P3-P4/noLLM, predicted versus actual: S-02 66/66,S-08 3/3,H-11 9/9,S-01 346/359,96%, since earlier repairs may consume later available time. One unpredicted repair. Plan retrieval≤0.52seconds. Previously S-02 fixed zero in plans with46/23findings; now66/76.
- In “2 Analyze automatically,” run `QaRepair.RunAsync` after each plan is built and before preview rendering. Accepted edits are recorded in EditPlan provenance, with their count in the candidate notes. Job warnings separate findings still present after repair, items awaiting approval (H-08), and findings requiring manual checks of media or settings. AI wording changes are not auto-approved. The repair buttons remain available in the review screen.
- Scene-summary length (`SceneDescriptionPlanner`): the AI standard is 36 full-width characters (aim 32). If three retries still exceed it, keep the shortest answer that passes every other check (polite form, grounding in the source speech, etc.) up to the longest length that can be shown in full at a readable size (`HardMaxDescriptionWidth` = 45), and leave the candidate note “shown in full at a smaller size.” Beyond that it still fails with the measured width. The scene card never drops below 70% of its standard size and moves the excess to a third line (`JapaneseText.WrapThreeLines`); the one-line headline shrinks to fit the safe width. Manual edits allow the same 45.
- Automatic repair: `POST /api/editplans/{id}/qa/repair`, filter `check_ids` for per-check button. [QaRepair.cs](../../../src/VideoCreator.Core/Qa/QaRepair.cs) follows:
  1. Rules, lightest candidates first, rerun QA and accept first passing: mask H-10; rebind H-11 evidence, matching shortest contiguous in-range phrase by speaker/names/numbers even when sentence grouping includes another speaker, preferring nearby displayed time; extend S-01 to two frames before next caption,≤0.5seconds after last word,≤0.25seconds before first. Borrow preceding caption's trailing display time only if still readable. Move initial particles back for S-08. Restructure S-01/S-02/S-08 by merging neighbors, moving boundary words, or splitting one at word boundaries (FR-TEL-02; prefer pauses/phrase breaks, then balanced lengths). New second-half id starts at its first word. Apply duration extension also after merge/move/split. Never cross speaker change/cut/pause>0.6seconds. Use full-width spaces at former pauses/punctuation. Never change caption wording, except that a backchannel/filler-only caption (はい, うん, えっと…; Japanese only) unreadable even at its longest possible display is switched off (`Enabled=false`, text and word ids kept, never deleted), as subtitlers do.
  2. With Microsoft Foundry or GitHub Copilot configured, AI handles remaining captions (S-01/S-02/S-08), decorative overlays and cards (H-07/H-11/S-09), and overlong emphasis (S-02). Review-screen runs cap work at 1,000 targets per click; generation also processes overflow. Batches hold up to 25 targets, normally within 12,000 characters, with four requests in flight. Captions get a reading budget based on available time and may be condensed with neighboring captions from the same speaker. Summary repair uses the entire source range plus the summary's format and width constraints, not just speech around the start. Missing or rejected responses are retried, with reasons for rejection. Rules run again after accepted AI edits; the sequence runs for up to two passes. The AI destination is shown below the repair button.
  3. Rerun `QaEngine.PlanChecks` after every change, keep only when targeted finding disappears, no other check worsens, no new findings. Exception: rewritten AI text may become unapproved H-08 for that target. Compare S-01/S-02/S-08 by `SourceWordIds`, not caption ids; merge/split may change ids, but targeted words must leave findings without new implicated words. Before full QA, lightweight same-criteria `LocalOk` checks changed caption and neighbors. Return rejected repairs with reasons; UI always shows reason counts.
- Caption versus decorative-text policy:
  - Captions follow the transcript, but ASR is imperfect, so wording may be corrected (manual edits, proper-noun fixes, AI proofreading in repair): recognition-error fixes and shortening by tidying hesitations/repetition only.
  - An AI-corrected caption (`TextProposal`) is rejected when it contains numbers/proper nouns that were not spoken (`JapaneseText.UngroundedClaims`, registered proper nouns excepted) or drops a spoken negation, or (with word-level ASR) cuts inside a spoken word (はい→は, `CutsWord`); adopted ones become unapproved (`Approved=false`). Rule repairs still verify that all displayed wording/order and `SourceWordIds` order are unchanged. Leave S-01/S-02/S-08 warnings when neither rules nor AI fix them, returning reasons; without an LLM the rule's reason gets “no LLM is configured, so AI cannot correct the caption either”. S-01/S-02/S-08 advice is `ai` (per-item marks: `rule` when rules fix it, `ai` when an LLM is set and rules cannot).
  - If emphasis duplicates simultaneous caption wording, omit the extra emphasis, not captions. Preserve full caption/SRT while avoiding double display.
  - Decorative telops/cards prioritize appearance/readability. Validate emphasis/headings against evidence then insert unapproved. Reactions/cards must pass existing `TsukkomiService.ValidateText`, also unapproved.
- Proper-noun web-search correction (FR-ASR-07): right after transcription, the AI connection's web search (`IWebSearch`: Foundry `web_search` or Copilot CLI) confirms the official spelling of names shown in captions (`TermSearch.cs`, `PipelineRunner.ResolveTermsAsync`).
  - Request: transcript (up to 6000 chars) and registered proper nouns; the model finds English names written in kana (おーぱす→Opus, エムエーアイ→MAI) from the topic and confirms the spelling by search. Search terms are names and the topic only.
  - Acceptance: the source URL is a page the search tool returned (matched with `NewsTickerService.NormalizeUrl`), the misheard form (≥3 chars) exists in the transcript, the spelling is ≤30 chars, and it is not a registered word. At most 20.
  - Application (`TermSearch.Apply`): longest misheard form first, across words. The spelling goes into the word where the form starts; words it spans keep their ID and time with the remaining text (possibly empty), so captions, evidence IDs and cuts stay valid.
  - Persistence: saved in the transcript cache as `Terms` (empty = searched, nothing to fix), so the same transcript is never searched twice. A failed search changes nothing and is retried next run. Fixes are reported in `warnings` with sources. Not run in local-only mode (no AI connection). Corrected spellings are also added to the never-cut-inside terms (`PlanRequest.ProperNouns`).
- S-08 false-positive correction: evaluate the **displayed caption's** initial particle. Do not flag hidden original words after filler removal/editing (“but｜Copilot…”), genuine sentence-opening conjunctions after transcript punctuation (`JapaneseText.CanStartSentence`), or following another speaker. Also not flagged: a head the recogniser split out of one word (は｜い → はい, な｜り｜たて → なりたて; the `JapaneseText.StartsWord` word-initial list) and a caption starting after a pause of 0.6 s or more (`CaptionChecks.NewUtteranceGap`). Nor is a sentence-opening conjunction the recogniser split after 。 (だ｜って: だって, だから, だけど…; `JapaneseText.OpensSentence`, judged on the displayed head). A # closing a name right after a Latin letter (C#, F#) is not treated as the line-end-forbidden prefix sign (#1).
- Undo: save prior plan as `qarepair` for every repair. `POST /api/editplans/{id}/qa/repair/{repairId}/undo` restores exactly, including hash and pre-repair approval/export validity. Editing after repair409 `E-PLAN-STALE`;second undo404. Delete with pattern/project.
- UI: per-check result appears in clicked card, or panel top if all findings vanish; scroll there. Always show fixed/unfixed counts and four most common reasons, descending; fold full list under “Items not repaired.” After a repair, findings it could not fix are no longer counted as “AI can fix” and move to the unfixable side with the reason. The record is saved on the repaired EditPlan as `repair_left` (`QaRepairLeft`) with the repaired plan's fingerprint, survives reloads and content approval, and lapses once the plan changes (it is excluded from the fingerprint). S-02 on a caption holding a registered proper noun longer than a whole caption cannot be fixed by regrouping or by the AI (which keeps names), so it is not counted as “AI can fix” and shows the name and its width as the reason (the caption is shrunk). Blank words left after a corrected name continue the word before them and never start a caption. For S-09, the AI repair is shown the negated source sentences and must keep the negation in a form the check accepts (〜ない, 〜ません). AI-edited telops are never approved automatically (H-08), so the result offers “Approve N reviewed AI edits” and the H-08 card “Review and approve the N listed items” for one-click approval after review.
- Verification:
  - [QaRepairTests.cs](../../../tests/VideoCreator.Tests/QaRepairTests.cs): final-video times; timing/merge/word-move/two-way split; full wording/word-id preservation; never delete short repetitions when the AI declines; unreadable backchannels switched off, not deleted (`Unreadable_backchannels_are_switched_off_not_deleted`); AI proposals cutting inside a word rejected (`Ai_shortening_that_cuts_inside_a_word_is_rejected`); AI caption proofreading with approval and rejection of unspoken numbers/names or dropped negations; decorative AI shortening and approval; S-08 false positives (はい, なりたて, utterances after a pause); speaker/cut boundaries; reject worsening other checks; cap/batching; noLLM; preassessment impossibleS-01rate/none, prediction agreement, noLLMH-11rule.
  - [TermSearchTests.cs](../../../tests/VideoCreator.Tests/TermSearchTests.cs): replacing names spread over words (おーぱす→Opus, エムエーアイ→MAI) keeps IDs and times; replacement inside one word and repeats; rejection of sources the search did not return, forms absent from the transcript, registered words and unreadable answers.
  - [V12Tests.cs](../../../tests/VideoCreator.Tests/V12Tests.cs): generated captions retain all source words regardless of LLM, unresolvable S-01 remains.
  - PRD AT-16,1.2.4: [AcceptanceQaRepairTests.cs](../../../tests/VideoCreator.Tests/AcceptanceQaRepairTests.cs), `Repair_promise_matches_result_and_can_be_undone`, via UI APIs GETplan→POSTrepair→POSTundo. PredictedS-02rule/one and S-01none/zero/15.0chars-per-second reason match actual. UnfixableS-01 leaveshash unchanged/no undo. S-02split preserves text/idsequence;undo restores originalhash.
  - PRD AT-17: `Caption_wording_can_be_tightened_by_ai_but_needs_approval`, `Caption_rewrite_that_adds_a_fact_or_drops_a_negation_is_rejected`, `Short_repetitions_and_fillers_are_not_deleted`, `Presentation_telop_and_caption_can_both_be_shortened_by_ai`. Captions fixed by rules keep every character and are not sent to the LLM; for captions the rules cannot fix, a proposal with unspoken numbers/names or a dropped negation is rejected; adopted captions and decorative text become unapproved.
  - Current-policy regression:80related QA-repair/generation/layout/PRD-boundary/existing-telop tests pass;JSsyntax/whitespace pass.
  - Earlier real-data/browser tests allowed caption deletion under old policy. Their AI-deletion counts are not current-policy repair results.
- Limitations: fast speech may retain warnings despite timing/boundary edits. This change does not automatically restore/regenerate saved captions. Old-policy deletions can be undone if that repair's undo remains valid; generation-shortened captions require rebuilding from transcript.

## 18. Review each video in a pattern, then export together

A Job/pattern can produce multiple candidates/series parts. Review & edit works per video; approved videos are exported together from the candidate list. Reuse server mechanisms—approval bound to plan hash, `POST /api/jobs/{id}/exports` prechecks all and starts none if any fails—adding UI navigation only.

- Review order: below heading, previous/next/selector with every video's status. Main button “Approve and go to next video (name)” selects next unapproved, wrapping to start but excluding current. Reload candidates after approval, so approval elsewhere never sends users back to already-approved videos. If all others approved, “Approve and export from the list,” returning to the candidate list (which has the batch-export box). Do not duplicate approval if current content already approved. Disable all approval buttons on hard failure. Single-video behavior remains “Approve this content and export.”
- Progress: candidate/series lists and the deliverables list show “Approved n/N · Exported m/N” and each status: unreviewed/approved/reapproval required/exporting/exported. Step bar Review & edit links to the candidate list; Deliverables to the deliverables list. The candidate list has “Review next” and “View deliverables (N exported)” buttons.
- Deliverables list `#/job/{id}/exports` (heading “Deliverables (N videos)”): view-only per-video results (final video, location, subtitles, thumbnails, posting text); no approve button, export selection, or bulk export. Not-yet-exported videos show “Not exported yet. Approve and export it in Review & edit.” with a link. Bulk export is in the candidate list’s “Export approved videos” (approved not-yet-exported videos preselected). Save workflow using `PUT /api/projects/{id}/workflow-state`, `step:"exports"`, required `job_id`, only ready/done, forbid `edit_plan_id`/`render_id`;resume here next time. Completion links back via “Back to the Review & edit list” and “Deliverables list.”
- Route switching: `router` sequence `routeGuard` prevents delayed old-screen responses overwriting newer screens.
- Verification:
  - [ProjectWorkflowResumeTests.cs](../../../tests/VideoCreator.Tests/ProjectWorkflowResumeTests.cs): save/restore exports state,422withedit_plan_id;all293tests pass.
  - [ui/verify-multi-export.mjs](../../../ui/verify-multi-export.mjs),Edge/Playwright with mock APIs,23checks/AT-18:three-video progress/switching,approve-next targeting only the viewed video,no redundant approval,last-video return to the candidate list for bulk export,four-step bar links,initial selection restricted to approved/unexported videos,one bulk request,deliverables list without approve/export controls and saved `exports` resume step,navigation after concurrent external approval,and bulk rejection starting nothing while showing per-video failures.
  - Existing [verify-acceptance.mjs](../../../ui/verify-acceptance.mjs),11checks including single-candidate approval before export,and [verify-qa-approval.mjs](../../../ui/verify-qa-approval.mjs),17checks,pass. Added the missing workflow-state mock that had stopped acceptance testing after workflow persistence was introduced.
- Limitations: exports start in rank/part order and, by default, up to two render at once (`ExportConcurrency`, 1–4). Bulk-export selection not persisted.
- Step reorganization (PRD 1.2.8): the step bar went from six stages (Assets/Pattern/Generate/Candidates/Review & edit/Export) to four steps (Edit settings/Generate/Review & edit/Deliverables). Following the post-production flow (edit → review & approval → delivery), approval and export (single or bulk) happen in Review & edit, and Deliverables is view-only. Project screen = “1 Edit settings”, running Job = “2 Generate”, candidate list and per-video review = “3 Review & edit”, deliverables list and export progress/completion (`#/render/{id}`) = “4 Deliverables”. Server APIs and workflow stages (`candidates`, `exports`, etc.) are unchanged.
- Unified errors,PRD1.2.6/Q-10decision(b): for each candidate, same check order as single `POST /api/editplans/{id}/render`: unapproved→changed after approval→hard plan failure→export busy. Each detail entry has `code`;hard failures include check results,busy includes `render_id` in itemdetail. Response uses earliest applicable priority across candidates:404 `E-NOT-FOUND`→409 `E-NOT-APPROVED`→409 `E-PLAN-STALE`→422 `E-QA-HARDFAIL`→409 `E-EXPORT-BUSY`. One-item bulk matches single. Previously busy/hardfail incorrectly409NOT-APPROVED. Candidate list displays failedchecks below video. [ApprovalExportTests.cs](../../../tests/VideoCreator.Tests/ApprovalExportTests.cs) compares single/bulk hardfail/busy and mixed-reason overall/per-itemcodes.

## 19. Multiple BGM tracks, scene-based selection, and automatic speech-friendly volume

Request: register multiple music files, select automatically for scenes, and adjust volume so speech remains clear, with review-screen adjustments before export.

### Mechanism

| Stage | Implementation | Rationale |
|---|---|---|
| Registration measurements | [BgmAnalyzer.cs](../../../src/VideoCreator.Core/Audio/BgmAnalyzer.cs):use FFmpeg ebur128M,400ms,and S,3seconds,at100msintervals to calculate BS.1770-gated integrated loudness,−70LUFS/−10LU,and EBU Tech3342LRA. Exclude head/tail regions>20LUbelow average to identify usable span;retain a three-second loudness curve. Normalize16kHzPCMto−20dBFSRMSand measure onsets with log-spectral-flux peaks,Dixon2006,absolute threshold40. Amplitude-weighted spectral centroid estimates brightness. Beatless tracks have unknown tempo. | Mastering levels can differ>10dB:normalize by loudness,not fixed attenuation. Sustained pads have flux<25;percussion/onsets100–1000,[spikes/21-onset-calibration.cs](../../../spikes/21-onset-calibration.cs). |
| Track energy | `BgmAnalyzer.Energy`:tempo70→150BPM,weight0.4;onsets1→7/second,0.35;spectral centroid150→3000Hz,0.25. | Acoustic arousal/energy is easier to estimate than happy/sad mood. Match energy only;users choose emotional mood. |
| Scenes | [BgmPlanner.Scenes](../../../src/VideoCreator.Core/Planning/BgmPlanner.cs):role switches/cards/chapters are strong boundaries;crossfades/source jumps≥3seconds are weak. Minimum scene length20seconds. | Avoid distracting frequent music changes. |
| Scene energy | Speech rate3→9characters/second,weight0.45;voice−6→+6dB,0.35;laughter0→6/minute,0.2. Add relative interscene z-score difference at one-quarter weight. | Japanese conversation is typically5–7characters/second. Low relative weighting avoids switching tracks just because a short scene is slightly livelier. |
| Selection | `BgmPlanner.Assign`:Viterbi over scenes×tracks,cost=energy difference×scene duration+0.15per switch. Fix manually selected scenes and reoptimize before/after them. | Display measured-value reasons for every scene. |
| Playback | `Renderer.AppendCueBus`:repeat each track's usable span with`aloop`. Continuing the same track keeps playback position across scenes,with seamless0.3-second linear fades. Returning tracks resume where they stopped. Different tracks use a two-second equal-power crossfade. At BGM-stopping inserts,opening/music cards,switch inside the insert. | |
| Volume | Without speech:set voice loudness+`bgm_gap_lu`,default−8LU. During speech:voice−BGM≥`bgm_speech_ld`,default14LU,minimum10LU. Derive speech intervals from ASRword times,joining gaps<0.8seconds. Reduction=gap+target−relative local voice level+the track's local excess over its average,the latter capped10dB. Begin0.25seconds early and release over0.6seconds. Multiply by a1kHzgain-waveform WAVusing`amultiply`. | Torcoli etal.,JAES67(12),2019,recommend commentary/music difference≥10LU;nonexperts prefer≈4LUmore than experts,so default14LU. Measure edited voice with`ebur128`at export,separately from planning estimates. |
| Review | Per-scene controls:track,reset to automatic,no BGM,and−12…+6dBvolume. Global controls:speech gap and non-speech level. Display music/ducking bands and playback position. | `PATCH /api/editplans/{id}`operations`set_bgm`,`set_bgm_cue`,`set_bgm_trim`,`set_bgm_level`enter edit history. Recalculate reduction after every change. |
| Measurement,S-15 | For preview/final,create voice/BGMstems with identical export processing. From`ebur128@dlg`/`ebur128@mus`400msblocks,derive integrated speech-time difference,bottom10%blocks,and non-speech BGMloudness. | Independent meter measures actual rendered sound. |

Per-pattern values:P1/P8use−6LUwithout speech;music-led P5uses0LUand10LUgap;explanation P6uses−14LUand18LUgap;others−8LUand14LU. Old plans without scene information retain one track plus`sidechaincompress`;adjust intervals/regenerate for the new method. P5beat synchronization cuts to one track's beats,so tracks cannot change,although volume can.

### Verification

- [BgmSceneTests.cs](../../../tests/VideoCreator.Tests/BgmSceneTests.cs),14tests using actual FFmpeg:calculated integrated loudness agrees with ebur128/loudnorm within±0.3LU;energy ordering chill<upbeat<hype;exclude initial three-second silence/fades;word-to-speech intervals including joined gaps/speed/clip position;minimum20-second scenes;Viterbi energy matching/no short-scene switching/fixed manual choices;ducking based on voice level/music peaks;gain lookahead/mute/fades;crossfade/loop positions;exported BGMducks before the first word,reaches planned depth,and releases over0.6seconds,measured against identical unducked music;measured speech gap meets target and agrees within±1.5LUwith independent mixed-audio-minus-voice power estimation;no audio gaps at scene changes;review operations/regeneration inheritance.
- Actual audio,[spikes/20-bgm-scene.cs](../../../spikes/20-bgm-scene.cs):three sections,total93seconds,from a30-minute recording,P3. Speech-time difference14.3LU,target14,unducked8.1;non-speech−8.0LU,target−8. Planning estimated voice−17.0LUFSversus measured−17.5. Azure AI Speech retranscription of the mix has94.6%character-bigram recall relative to voice-only transcription,versus96.1%without ducking. ASRdoes not break at8LU,so this checks only minimum intelligibility;the ebur128difference demonstrates ducking's effect.
- Actual app E2E,[ui/verify-bgm.mjs](../../../ui/verify-bgm.mjs),Edge:register two tracks together,excluding two seconds' initial silence;quiet pad energy0.01,fast drums0.84. Generate with“Automatically select for scenes”:preview S-15is18.5LU,P6target18. Change to drums and24LUgap in review:all reductions deepen6dB,and preview measures24.4LU. Target voice gap remains despite2.4LUtrack-level difference.
- Fixed registration:previously BGMused video probing requiring a video stream,so MP3without cover images failed500. Switched to audio-specific`MediaProbe.ProbeAudioAsync`.

### Limitations

- Energy weights/scales are explainable measured-value rules,not evaluated on labeled data. No happy/sad mood matching;choose in review.
- The bundled FFmpeg (BtbN latest master, N-128532, arm64) switched the default AAC coder to the new `nmr`, which never finishes (keeps using CPU) on input that begins after complete silence. This was confirmed at 192 kb/s stereo and for the body-range check preview (16 kHz mono analysis audio). Because the Windows build fetches the latest master, preview AAC outputs (preview and body-range check preview) set the former default `-aac_coder twoloop` (`Renderer.AacEncoder`); with it the same input finishes even at 16 kHz mono. Final exports (48 kHz stereo, ≥ 256 kb/s) keep the default coder: `nmr` outputs the requested constant bit rate, while `twoloop` undershoots on simple sound (about 240 kb/s when 256 kb/s is requested) and would miss the PRD's "256 kbps or more". Even under these settings `nmr` can stall: on a 17-minute mix it stopped where sound resumes after 1.1 s of exact digital silence (output time 13:40), at the same point for every rate from 256 to 320 kb/s; an excerpt starting 30 s earlier reproduces it, one starting 10 s earlier does not. Audio encoded to AAC therefore gets −120 dBFS white noise (`Renderer.NoiseFloor`; inaudible, seeded so renders stay reproducible) so the encoder never sees exact zeros. It is added to the final encode and to the loudness-fix passes (decoding the AAC turns silent stretches back into exact zeros). With it the same mix finished with `nmr`. As a last resort, `FFmpeg.RunAsync` kills the process when the progress output time does not advance for `StallTimeout` (3 minutes by default) and reports `FFmpegException.Stalled`; the final export and loudness-fix passes then re-encode that pass with `twoloop`. However, `twoloop` raises limited peaks in parts of speech by 2.5–3.4 dB (−2.0 → +0.5 dBTP on a 17-minute mix; three fix passes did not bring it down, and QA H-04 (True Peak) blocked the export). The loudness-fix passes (`Renderer.CorrectLoudnessAsync`) therefore start with the default coder even when the main encode switched to `twoloop` (the same file reached −1.6 dBTP in one pass). They use `twoloop` only when a fix pass itself stalls, and whatever still exceeds −1.0 dBTP is taken off the next pass's limiter ceiling (−2.05 dBFS first, −9 dBFS at most).

## 20. Multilingual UI, documentation, and videos

- UI languages are Japanese, English, Simplified Chinese, and Korean. Display language and video language are separate. Translations mirroring the originals belong in `users-guide/en`, `users-guide/zh-CN`, and `users-guide/ko`. Historical Japanese screenshots show the actual UI at capture time, not evidence of the translated interface.
- Project `language` is `ja-JP` (default), `en-US`, `zh-CN`, or `ko-KR`. Creation/update APIs validate it and reject changes during generation/export. `Runtime.AsrForLanguage` propagates it to Speech `locales`. Transcription/laughter caches are language-specific; QA, reediting, and posting text for old plans use transcripts in the plan's language.
- Subtitles remain verbatim. Restore spaces between ASR words for English/Korean; concatenate characters for Japanese/Chinese. `CaptionText` performs language-specific splitting, line breaking, and normalization. QA repair uses the same joining to preserve words/IDs/timing. Masking across multiple words also checks spaces.
- Specify video language in prompts for selection, series outlining, decorative text, cards, AI QA repair, and posting text. Stock cards, effects, recaps/previews, and posting templates also use video language. AI decorative changes remain unapproved and require human review.
- Save creation language in `EditPlan.language`. Japanese/English use M PLUS 1p; Chinese Noto Sans CJK SC; Korean Noto Sans CJK KR. `scripts/get-tools.ps1` downloads OFL fonts/licenses. Explicitly fail export if required CJK fonts are missing, rather than relying on OS fallback.
- [LocalizationTests.cs](../../../tests/VideoCreator.Tests/LocalizationTests.cs) verifies API persistence/invalid values, Speech request locale, language caches, word/space/masking preservation, AI prompts, ASS/SRT, actual libass rendering/missing glyphs, measured safe-zone pixels for long English/Chinese/Korean captions, and MP4 previews. Non-Japanese width estimation includes wide Latin glyphs; rendering and face-avoidance layout share the same font-fitting logic. Check document structure/completeness/links with `node scripts/verify-localized-docs.mjs`.
- Limitations: automated tests use synthetic video/audio and fixed responses. They do not guarantee Speech accuracy on real English/Chinese/Korean speech, natural AI wording, or native-speaker translation review. Automatic subtitle translation and automatic detection of mixed speech languages are out of scope.
---


## 21. AI connection settings (Microsoft Foundry / GitHub Copilot)

In Settings → "AI connections", the user enters connection details, and they are saved only after a connection test passes. Foundry resources and model deployments must already exist; the app does not create them.

### How it works
- **Microsoft Foundry** ([AiConnection.cs](../../../src/VideoCreator.Core/Selection/AiConnection.cs)): enter the endpoint, chat deployment name, optional embedding deployment name, auth method (Microsoft Entra ID (recommended) / API key), and optional tenant ID. Any endpoint form copied from the Azure portal or Foundry portal is normalized to `…/openai/v1/`; anything other than `https://` is rejected. The Entra ID scope is `https://ai.azure.com/.default`.
- **Connection test**: one chat call with the same strict JSON schema as real processing, plus an embedding call when an embedding deployment is given. Failures are classified from the actual response (`key_rejected`, `entra_rejected`, `forbidden`, `deployment_not_found`, `endpoint_not_found`, `wrong_model_kind`, `no_structured_output`, `rate_limited`, `timeout`, `unreachable`, `bad_reply`, etc.). The screen shows pass/fail, time and remedy per step, with the provider's raw text collapsed.
- **GitHub Copilot** ([CopilotCatalog](../../../src/VideoCreator.Core/Selection/AiConnection.cs)): authenticate as the GitHub user signed in to the Copilot CLI (recommended) or with a fine-grained personal access token. The SDK supplies the models the account can use, reasoning efforts, standard and long context (e.g. 200K / 1M) and prices (credits per million tokens). Choices change per model, and the server also rejects an effort or context size the model does not accept. The test gets one real reply with the chosen settings.
- **Storage** ([AiSettingsStore.cs](../../../src/VideoCreator.App/AiSettingsStore.cs)): `{DataDir}/ai-settings.json`. It overrides appsettings.json; "Delete saved connection" returns to appsettings.json. On Windows, API keys and tokens are encrypted with DPAPI (CurrentUser, app-specific entropy). Another Windows user or PC cannot decrypt them and is asked to re-enter. Where OS encryption is unavailable, saving a key or token is refused with `secret_storage_unavailable` (PRD NFR-SEC-02). Keyless authentication can be saved.
- **Azure Speech** ([AzureFastTranscriber.cs](../../../src/VideoCreator.Core/Asr/AzureFastTranscriber.cs)): the only Azure connection is Microsoft Foundry, and captions use Speech on the same resource (`https://<resource>.cognitiveservices.azure.com/`). There is no separate Speech connection, picker or API (`/api/settings/ai/speech*` was removed). The Foundry connection test checks chat, embeddings if given, and caption transcription (one second of synthetic silence); a failing caption step fails the test and nothing is saved. Credentials are never forwarded to hosts other than `*.cognitiveservices.azure.com` (e.g. gateways); ASR is then off. The model is `Asr.Model` (default MAI-Transcribe-2.5; standard in unsupported regions). `Asr.Endpoint` is a verification-only override that pins the destination and is not set normally. A separate Speech section (`speech`, `use_foundry_speech`) saved by an older version is ignored on load and dropped on the next save. Entra uses `https://cognitiveservices.azure.com/.default`; keys use `Ocp-Apim-Subscription-Key`, never together. Usable without an LLM; the destination is then the startup `Llm:Endpoint` ([Azure access](../azure-access.md)).
- **Caption model (MAI-Transcribe-2.5)**: because MAI-Transcribe-2 beat the standard model in the spike 24 A/B (table above), the default is `VideoCreator:Asr:Model = "MAI-Transcribe-2.5"` (`standard` pins the previous standard model). The default is now MAI-Transcribe-2.5 (same API, `enhancedMode.model='MAI-Transcribe-2.5'`, 65 languages, phrase list up to 10,000 words; source learn.microsoft.com/azure/ai-services/speech-service/mai-transcribe; verified live HTTP 200 on southeastasia), and the previous MAI-Transcribe-2 can still be selected via `VideoCreator:Asr:Model`. The word-time hold (0.3 s) is kept because v2.5 word timings are unverified on real speech. The same Fast Transcription API definition gets `enhancedMode{model, modelOptions{timestamps:"word", transcribeStyle:"verbatim"}}`. Verbatim matches the caption policy (keep disfluencies). MAI does not accept `diarization.maxSpeakers`, so it is not sent. MAI words are single characters with a fixed ~80 ms length, so `Parse` extends each word's end to the minimum of "next word's start, sentence end, start + 0.3 s" (never shortens). Checked against silence detection, voiced-span coverage goes 61%→97% and gaps of 0.3 s or more are almost all preserved. Supported regions are Central India / Central US / East US / North Europe / Southeast Asia / Sweden Central / West Europe / West US / West US 2 (Japan East returns 400 "Enhanced mode with model is currently not supported yet."). Before the first transcription, MAI is tried with 1 second of synthetic silence; on this 400 the result is remembered per endpoint and transcription uses the standard model. If the recording itself is rejected with 400/413 (2-hour / 250 MB limit), it is resent with the standard model. The transcript `Provider` is the model actually used (`azure-mai-transcribe-2-5` / `azure-fast-transcription`). Falling back to the standard model adds a job warning, and after switching to an MAI-capable endpoint, caches built with the standard model are rebuilt once. Connection-test steps, the Speech section of the settings screen, region display in "Select from Azure", and `asr_model` in `/api/health` and `/api/settings` show the model in use. `run.cmd --check` also diagnoses MAI availability. Azure AI Vision is not used and MAI has no image-analysis model, so there is nothing to replace.
- Speech authentication regression: 78 authentication, V12, localization and PRD tests passed, including mutually exclusive auth headers, preserving settings after failure, no key reuse across hosts/ports, project language, no secret disclosure and legacy startup compatibility. Live Speech/chat/embedding passed with an existing Entra account. Azure key policy and IAM were not changed; least-privilege access for a new shared user remains unverified.
- **Secret handling**: `GET /api/settings` returns no credentials, only `has_api_key` and `has_token`. Testing or saving with an empty key box uses the saved key, but only against the host it was saved for (never sent to another host). Tokens are stripped from error details. Switching to Entra ID deletes the saved key. In no-LLM mode, LLM connection tests are not sent (`local_only`); Speech is exempt.
- API: `POST /api/settings/ai/foundry/test`, `PUT`/`DELETE /api/settings/ai/foundry`, `POST /api/settings/ai/copilot/models`, `POST /api/settings/ai/copilot/test`, `PUT`/`DELETE /api/settings/ai/copilot` ([AiConnectionApi.cs](../../../src/VideoCreator.App/AiConnectionApi.cs)). A failed test or save returns HTTP 422 with per-step results.
- **Choose from Azure** ([AzureResourceCatalog.cs](../../../src/VideoCreator.Core/Selection/AzureResourceCatalog.cs)): `POST /api/settings/ai/azure/resources` reads ARM with an Entra ID token for the entered tenant (scope `https://management.azure.com/.default`) and returns `Microsoft.CognitiveServices/accounts` from every subscription. The type comes from API names in `properties.endpoints` (Speech to Text / OpenAI Language Model Instance API), falling back to `kind`. ARM can return an empty first page with a `nextLink`, so up to 50 pages are followed, only over https on the same ARM host (the token is never sent elsewhere). Unreadable subscriptions go to `issues` and the rest is returned. `can_transcribe`/`can_chat`/`can_embed` come from `Microsoft.Authorization/permissions` as `dataActions − notDataActions` (within one entry, wildcards supported); deny assignments, conditions and propagation are not reflected, so they are advisory and the connection test decides. `POST …/azure/deployments` splits candidates by `capabilities.chatCompletion`/`embeddings`. `listKeys` is never called. The screen only fills the inputs and switches to Entra ID when key auth is disabled; saving still requires a passing test.
- **Settings drafts, width and folder picker** ([SettingsDrafts.cs](../../../src/VideoCreator.App/SettingsDrafts.cs), [FolderPicker.cs](../../../src/VideoCreator.App/FolderPicker.cs)): unapplied Settings input (Speech/Foundry/Copilot connection fields, save location and move choice) is stored as `Kinds.Setting` `draft_<section>`. The screen sends it 500 ms after input and on Close/`pagehide` (`keepalive`), restores it on open with a timestamp and a discard button, and deletes it when the values equal the saved ones. Drafts hold no keys/tokens and are never used for connections (only settings saved after a passing test and an applied location are). A successful save, forget or location change deletes that section on the server. Width is `min(100vw − 32px, clamp(600px, 65vw, 1140px))`, based on Fluent 2's 600px default dialog, Bootstrap `modal-xl` 1140px and WCAG 1.4.8 line length (80 characters, 40 for CJK); prose is `min(80ch, 40em)` because `80ch` is about 43 Japanese characters. The folder dialog could appear behind other apps because of the Windows foreground lock, so after it shows the app retries `AttachThreadInput` with `SetWindowPos` (TOPMOST→NOTOPMOST), `BringWindowToTop` and `SetForegroundWindow` every 50 ms up to 60 times; the owner form is not TopMost. A purpose-specific title can be passed. Verification: automated tests (survives restart, no secrets, never used, removed on save/forget/change; dialog in front and not left topmost) and [ui/verify-settings-drafts.mjs](../../../ui/verify-settings-drafts.mjs) (width, line length and overflow at 5 viewports; restore, discard, removal when reverted).

### Verification
- Automated tests [AiConnectionTests.cs](../../../tests/VideoCreator.Tests/AiConnectionTests.cs) (28): endpoint normalization and rejection, API key header and path seen by a fake server, classification from real provider error bodies, per-model effort/context validation, no plaintext or base64 left in the file, the settings API never returns secrets, saved keys never sent to another host, nothing saved when the test fails, no key/token saved where encryption is unavailable, and the UI's `github_token` reaching the connection.
- Real Azure (2026-11-18, `videocreator-ai-40800`, `disableLocalAuth=true`): Entra ID passed (chat and embedding). A dummy key gave `key_rejected`, a missing deployment `deployment_not_found`, and the embedding deployment used for chat `wrong_model_kind`, all classified from the real response bodies. The saved `ai-settings.json` contains no secrets.
- Choose from Azure: 2 automated tests (fake ARM: empty first page with `nextLink`, Computer Vision excluded, a 403 subscription reported in `issues`, an attacker-host `nextLink` neither followed nor given the token, exclusion via `notDataActions`, `null` when permissions are unreadable, deployment capability split, tenant pass-through, non-Cognitive Services IDs rejected before sending). On real Azure (2026-11-18) the API matched the raw `az`/REST listing (2 AIServices, ComputerVision excluded, 4 deployments), and the selected `videocreator-ai-40800` passed the Entra ID Speech, chat and embedding tests. The real role definitions confirm Speech User's `SpeechServices/*/transcriptions/action` and OpenAI User's `chat/completions` and `embeddings` cover the checked operations. [ui/verify-azure-picker.mjs](../../../ui/verify-azure-picker.mjs) checks selection → inputs, the Entra ID switch, permission/custom-domain/partial-failure notes, label-based names and per-tenant caching. This check found that a saved key auth hid the key box on first render (Fluent radios not yet upgraded, so none was `checked`); it now falls back to the group `value`.
- Real GitHub Copilot: 25 models retrieved for the signed-in user. Tested and saved `claude-sonnet-5.5` with effort `low` and 1M. An unsupported effort is rejected with `copilot_model`, and an invalid token gives `copilot_auth`. This check found and fixed a bug where the snake_case naming policy turned `GitHubToken` into `git_hub_token`, so the UI's `github_token` was ignored.
- Real Edge (Playwright): in Japanese and English, the settings screen showed saved values, switched auth methods, changed choices per model, and passed the Foundry connection test from the UI. axe found input boxes with no name, which was fixed (`fluent-text-input` names its inner input only from its default-slot text).
- Radio accessibility: [ui/src/fluent.js](../../../ui/src/fluent.js) also synchronizes Fluent's role, checked/disabled states and group orientation to host attributes. With `ElementInternals` alone, roles were absent from Edge's accessibility tree and axe reported `aria-allowed-attr`; no audit exclusions are used. Changing Context Size updates only prices, preserving radio focus. [ui/verify-radio-accessibility.mjs](../../../ui/verify-radio-accessibility.mjs) (`node ui/verify-radio-accessibility.mjs`) verifies zero axe violations across the settings screen in all four languages, browser-exposed names and checked/disabled states, arrow and Home/End navigation, skipping disabled choices, and dynamic options after model changes. API responses are fixtures; no credentials or external services are used.

### Limitations
- Creating Foundry resources or deployments is out of scope (pick from the list or type names). Permission hints in the list are advisory.
- OS credential stores on macOS / Linux (such as Keychain) are not supported, so keys and tokens are not saved on those OSes.
- Copilot prices shown are the values the SDK returns and do not guarantee billing.

## 22. Making a short (P12, vertical 9:16) together with other patterns

Cuts a vertical short for YouTube Shorts, TikTok and Instagram Reels from the source video. PRD FR-SHORT-01, §8.1.

### How it works
- **Preset** ([P12.json](../../../presets/P12.json), [Preset.cs](../../../src/VideoCreator.Core/Presets/Preset.cs)): a pattern with `"short": true`. 15–60 seconds, hook within the first 2 seconds, teaser cold open, silence removal at 0.5 s, full captions, no BGM, loop enabled. `PresetStore.Validate` checks at load time that a short is 9:16 with a cap of 60 seconds or less. The cap is 60 seconds because a short longer than one minute is blocked worldwide when it receives a Content ID claim ([YouTube Help 15424877](https://support.google.com/youtube/answer/15424877)). The same length also works for TikTok and Reels.
- **Option normalization** (`Preset.Apply`): for a short, regardless of the user's choices, orientation becomes `portrait` (1080×1920), part splitting (`Parts`/`PartMinutes`), opening, closing and scene-change cards are removed, and quips become telops, so that no insert delays the first-2-second hook. Other patterns get the same instance back unchanged. It is applied in three places: the API (job registration and layout list), `PipelineRunner.GenerateCoreAsync` and `PlanBuilder.BuildAsync`, so re-editing and re-planning paths add no inserts either.
- **Selecting together** ([Api.cs](../../../src/VideoCreator.App/Api.cs) `StartGeneration`): shorts in `preset_ids` go into a separate group (only one short). Each group validates its brand kit, minimum length and parts with the options after `Apply`, and jobs are queued **only after all groups pass**, so only one of the pair is never registered. With two jobs, `Job.CompanionJobId` links them to each other; the later job gets `ReuseAnalysis=true` and a transcription estimate of 0. The queue runs one job at a time, so the later job uses the transcription and analysis cache built by the earlier job. If the earlier job fails, the later job analyzes on its own. The response is `{ job_id, cost, companion_job_id, job_ids }`.
- **Generation settings**: `ProjectGenerationSettings.Short` (`off` / `with` / `only`). A short cannot be the main pattern (`preset_id`).
- **UI** ([app.js](../../../src/VideoCreator.App/wwwroot/js/app.js)): a "Short video" radio group below the pattern list (Don't make / Make together / Short only). "Short only" disables the main pattern list (`inert`) and shows a note. The job, candidates and series screens link to the companion job. "Recreate from these settings" also restores the combination with the short.

### Verification
- Automated tests [ShortPresetTests.cs](../../../tests/VideoCreator.Tests/ShortPresetTests.cs):
  - A 16:9, 90-second short is rejected by validation.
  - Normalization by `Apply`, and other patterns stay unchanged.
  - Even with a landscape source and "Landscape 16:9" chosen, the plan is 1080×1920 with no inserts.
  - P6+P12 registers two linked jobs, and the short one is vertical, reuses analysis and has 0 transcription minutes.
  - Short only can be registered without a brand kit.
  - A missing brand kit or insufficient length registers neither job.
  - Generation-settings validation.
- Real-export results are below.
- Real export (2026-11-19, `spikes/media/talk.mp4`: 1920×1080, 125 s, with Azure transcription and an LLM, isolated data folder):
  - Selecting P6+P12 together registered two linked jobs. The P12 log confirmed reuse of transcription and analysis. Both finished with three candidates.
  - Previews (ffprobe): P6 960×540, 33–35 s; P12 540×960, 17–28 s.
  - Final exports (ffprobe): P6 1920×1080, 32.9 s; P12 1080×1920 (H.264/AAC), 20.3 s, within 60 s. P12 integrated loudness −14.0 LUFS. Extracted frames were checked by eye for the vertical frame and captions.
- Problems found and fixed during this check:
  - Exporting P12 in a new data folder failed. The sound-effect library (`sfx_pop.wav` etc.) was prepared only when scene-change cards, quips or BGM were on, so it was not prepared for a short. The renderer silently skips missing sound effects, but the export provenance record (`RenderProvenance`) failed while hashing that file. `PipelineRunner` now prepares the library at generation time when sound effects are on, and also at export time when the plan contains sound effects.
  - The QA length check (`QaEngine` DurationRange) had a 180-second upper bound. For a short, `Target.Max` (60 s) is the upper bound, confirming that the whole file, including any opening, fits within 60 seconds.

## 23. Stronger telop looks matched to the genre (variety, study, corporate)

Telops are made louder only in the templates whose genre calls for it. Each genre is "loud" in a different way, so frames of three reference videos were measured and turned into numbers. Captions (the spoken words) stay verbatim, and the safe zone, face avoidance and QA are reused unchanged.

| Look (`telop.look`) | Templates | Reference |
|---|---|---|
| `variety` (stronger, 1.2.0) | P1, P3 | [Ametalk! "Comedians who write their material vs. those who don't"](https://www.youtube.com/watch?v=sJSn1sRtZzo) |
| `study` (new, 1.1.0) | P6, P10 | [QuizKnock "Don't answer the fake quiz! Paranoid flash quiz!"](https://www.youtube.com/watch?v=blT0lRalHOQ) |
| `corporate` (new, 1.1.0) | P7, P11 | [Satya Nadella opens Microsoft Ignite 2026](https://www.youtube.com/watch?v=Nv8-Km25Qj4) |
| `standard` (unchanged) | P2, P4, P5, P8, P9 | — |

### Measurements (source frames at 1920×1080, measured with [spikes/27-telop-looks.cs](../../../spikes/27-telop-looks.cs), FFmpeg and Python; the videos are not stored in the repository)

- **Ametalk!**: punch telops are layered "fill → white inner stroke ≈ 4 px → black outer stroke ≈ 5 px → ≈ 16 px soft shadow". Glyphs are 128–164 px tall (12–15 % of the frame height). A telop appears whole in one frame (no scale animation), 0.53 s after the shot change. Information sits in gradient boxes.
- **QuizKnock**: captions have a per-speaker colour fill (green #008049, purple #AA0EAD) with a cream stroke ≈ 5 px and a thin dark edge. Questions are a white box with a red frame and black text. Yellow punch telops also appear in one frame; the second half follows 0.8 s later (staged reveal).
- **Ignite**: no captions or lower thirds over the speaker. Text is only on slides: the keyword in a cream pill (#FFFFE0) with dark text, the rest in dark boxes with a thin light frame. Changes are hard cuts or ≈ 0.2 s fades, never a bounce.

### How editors work (research)

No first-hand account from the programmes' staff was found. The usual industry workflow is: transcript → telop script (an AD or director writes time, wording and type) → a telop operator sets them in the programme's design → typo and compliance check. Sources: [the TV AD's job](https://www.f-its.co.jp/telecareer/tv-edit-ad-job-202501/), [Yoshimoto Broad Tech, editing](https://www.yoshimoto-broad-tech.jp/recruit/case/edit.html), [QuizKnock's production steps (question writing, proofreading)](https://realsound.jp/tech/2023/12/post-1505551.html). The app already has the same shape — "transcript → the AI picks types and words (only verbatim matches) → looks come from the template's table → QA" — so only the final "table of looks" changed. Reading-speed figures (Netflix Japanese subtitles 4–7 characters/s, [Netflix Japanese Timed Text Style Guide](https://partnerhelp.netflixstudios.com/hc/en-us/articles/215767517-Japanese-Timed-Text-Style-Guide)) are within the existing 6 characters/s limit, so they were not changed.

### How it works (`Variety`, `Study`, `Corporate`, `Metrics` and `Band` in [AssWriter.cs](../../../src/VideoCreator.Core/Rendering/AssWriter.cs))

- **Two-colour strokes and frames are drawn by an underlay event**: one ASS event has a single outline colour. An event with transparent text and a wider outline (or a larger box) is placed on a **separate layer** directly below (on the same layer libass would push the events apart). Position, animation and shrink-to-fit are the same as the main event's.
- **variety**: the punch keeps its yellow fill, black stroke 14 and shadow, and gains a blurred dark glow (underlay, outline 24, `\blur6`). The red tsukkomi box gets a white frame (box 14, frame 20) and SFX a black outer stroke (white 9, black 16). The outer extents are unchanged, so the bands are unchanged.
- **study**: captions have a white fill with a speaker-colour stroke (green #007040, purple #9A0C9D, blue #0050B4, 5 px) and a dark outer edge (7 px, underlay). The headline is a "question box": white box, red frame (#D81E1E, 4 px), black text. The outer extents equal the standard look's, so the bands and the P10 screen layout (`ScreenPlanner`) are unchanged.
- **corporate**: captions are white text on an opaque dark box (#1B1B1B) with a thin frame (underlay). In P7 the frame's colour tells the speakers apart (Microsoft logo blue, orange-red, green). The keyword is a cream pill with dark text, 140 px above the caption box. The headline is a dark box with a thin frame. Instead of the `pop` bounce, `\fad(200,120)` (Fluent motion "Normal", 200 ms). Boxes are visible, so `Band` includes the box and frame.

### Rejected designs (decided by a third party)

The judge was Windows OCR (Japanese): rendered frames scaled to a Shorts grid tile (270 px wide), compared by character-bigram recall (`spikes/27-telop-looks.cs ocr`).

| Design | OCR recall | Decision |
|---|---|---|
| Punch as in the reference: "fill → white inner → black outer" (5 phrases × 3 backgrounds) | 0.22 (before 0.46) | Rejected. The bright inner ring makes letters look hollow when small. A red fill gives 0.22–0.30 |
| Punch: yellow + black stroke + blurred dark glow | **0.69** (before 0.46) | Adopted |
| Caption (study) as in the reference: colour fill + cream stroke | 0.00–0.10 (before 0.60–0.73) | Rejected. It passed WCAG (contrast 5.8) but could not be read |
| Caption (study): white fill + speaker-colour stroke | **0.94** (before 0.89) | Adopted |
| Caption (corporate): translucent box | — | Rejected. The underlay frame's colour showed through, so the box colour changed per speaker (confirmed on pixels) |

### Verification

- **Other templates unchanged**: the same plan was written to ASS for every template from the previous commit (git worktree) and from the change, and compared byte by byte. Only P1, P3, P6, P7, P10 and P11 changed; P2, P4, P5, P8 and P9 are identical. P12 changes with the shorts look (§24); rechecked after the parallel work finished, with the same result.
- **What libass draws** ([TelopLookTests.cs](../../../tests/VideoCreator.Tests/TelopLookTests.cs)): for P6 and P7, captions, punch telops and headlines are drawn on grey; their pixel bounding boxes lie inside the safe zone, a caption and a punch shown together never touch, and corporate boxes lie inside their `Band`. In P7 the frame pixels have the speaker's colour while the box pixels are #1B1B1B for every speaker (a translucent box fails). The variety layer order is in [VarietyTests.cs](../../../tests/VideoCreator.Tests/VarietyTests.cs); the existing rendered-band tests still pass.
- **Readability (Windows OCR, 3 backgrounds: bright studio, quiz set, dark keynote; every telop of P1, P3, P6, P7, P10 and P11)**: mean recall 0.74 → 0.76 (90 items). No caption got worse. P7 captions 0.67 → 1.00, headline 0.58 → 0.75; P6 and P10 captions 0.89 → 0.94. The small dips of the P6/P10 punch and counter (one item each) are OCR noise from the neighbouring caption: their styles are byte-identical to before.
- **Contrast (WCAG 2.x; in brackets, as libass renders the colours in TV range)**: study white vs stroke 6.2–7.5 (5.1–6.2), headline text vs box 16.3 (11.9), corporate white vs box 17.2 (12.5), pill text 17.1 (12.5).

Limitations: the references are long landscape videos; they were converted to vertical Shorts by the ratio to the frame width. The reference's white inner stroke and colour-filled captions are not used, because readability when small comes first. Variety and study presentation telops now appear at their start time without scaling. In study, selected emphasis phrases reveal a prefix first and the full phrase 0.8 seconds later when the text and display duration allow it. Corporate fades and other templates' existing behavior are unchanged.

## 24. Making the short (P12) flashier, matched to measurements of reference shorts

The "flashiness" of reference shorts was turned into numbers and applied to P12's look, structure and sound. Not by impression: the references and the app's output were measured with the same yardstick, the gap was closed, and the output was measured again.

### Investigation (raw material and method)
- **Material**: 10 QuizKnock shorts (36–121 s) and 10 variety shorts from the official Snow Man channel (31–60 s; dance and song promotions were left out as a different genre). They were fetched into a temporary folder only for measuring and are not in the repository; only the numbers are kept.
- **Method** ([spikes/25-shorts-style.cs](../../../spikes/25-shorts-style.cs)): frames at 2 fps go through Windows OCR (Japanese) to measure text lines, glyph height, position and colour. Cuts come from ffmpeg `scdet`, sound from `ebur128` and `silencedetect`. Glyph heights are OCR values, and the app's output is measured the same way, so no font conversion is needed.
- **Editors' practice** (public sources): in an interview with QuizKnock's editors, the top priority for shorts is "not letting viewers get bored"; captions are "one colour per person", key moments alternate close and wide shots, and sound effects are layered. No first-hand source on Snow Man's editing was found, so only the measurements were used for it.

### Results (medians; the app is the three videos talk, duo and motiv, see Verification)

| Metric | QuizKnock | Snow Man | P12 before | P12 after |
|---|---|---|---|---|
| Frames with text | 97% | 59% | 93% | 95% |
| Frames with text at the top (top 25 % of the height) = title bar | 93% | 20% | 91% | 95% |
| Text in the first 2 s | 100% | 100% | 100% | 100% |
| Caption glyph height (OCR, px) | 69 | 94 | 48 | 68 |
| Largest glyph in a frame (px) | 102 | 105 | 49 | 85 |
| Text lines per frame | 2.7 | 1.7 | 2.3 | 2.1 |
| Telop appearances per minute | 55 | 53 | 51 | 49 |
| Integrated loudness (LUFS) | -14.1 | -19.5 | -14.0 | -14.0 |
| Length (s) | 54 | 52 | 29 | 29 |

What this shows:
- The flashiness comes from a **title bar that is always on at the top** (QuizKnock 93 %), **big captions** (about 1.4× the old size) and **the size of the biggest text**. Cutting speed (ASL 3.5 s) and telop frequency were already about the same before.
- Snow Man does not keep a title bar on (20 %); its core is big speech telops coloured per speaker (94 px). Common to both: big captions and text in the first 2 seconds.

### Changes (`telop.look = "short"`, P12 1.1.0; other templates unchanged)

| Item | What |
|---|---|
| Title bar | The AI headline in white on a red box with a white frame, shown at the top **from the first frame to the last** (150 px, shrunk to fit the width). Fixed at the top edge of the safe zone and never moved; left out only in the cuts where a face is under it (editors never move the bar). Not shown when every cut has a face there |
| Big title | The opening hook, 180 px yellow with a white inner and black outer stroke, under the bar for 2.5 s |
| Captions | 112 px (was 78), condensed to 90 %, 11 characters per line, **a fill colour per speaker** (yellow, light blue, light green), a black stroke plus a wider black edge on the layer below and a blurred halo. Captions stay verbatim |
| Punch telops | Emphasis, tsukkomi and onomatopoeia are big (200, 170, 160 px) and **one at a time**. When there is no room beside a face they are shrunk to 0.8, 0.65 or 0.5× (at least 48 px) instead of dropped, and never pushed under the title bar |
| Sound | Sound effects set to heavy (on the big title, emphasis and tsukkomi) |
| AI instructions | Headline: the project, question or situation in at most 10 characters (e.g. "〇〇クイズ", "ガチ反省会"); big title: the strongest line in at most 8 characters. Both made from words in the transcript |

### Verification
- **Measured again with the same yardstick**: before (HEAD in a git worktree) and after, [spikes/26-short-render.cs](../../../spikes/26-short-render.cs) renders P12 from the same inputs: the audio of a two-speaker talk over ① a test pattern (a colourful background), ② a landscape picture of two NASA portraits side by side ([spikes/faces](../../../spikes/faces), using the app's face detector), and ③ one real vertical selfie. As the results table shows, text size and the title bar are now within the references' range.
- **Legibility when small (third party: Windows OCR)**: the rendered videos were shrunk to the size of the Shorts feed (270 px wide) before OCR, and the share of the planned caption characters that were read was compared. Before 76 % → after **83 %** (talk 84→89 %, duo 79→87 %, selfie 68→71 %). Intermediate designs were rejected by OCR:
  - Red emphasis words inside captions: selfie 68→56–59 % ("日本語" read as "五ロ"); a white stroke did not help. The emphasis word is shown separately as a big emphasis telop, so captions keep one colour.
  - "Dark fill + white stroke" captions as in the references: 60 % overall (the thin fill collapses when shrunk).
- **Problem found and fixed**: in the selfie, an emphasis telop pushed up by the face was drawn under the title bar (found by the OCR comparison). The bar is now placed first and occupies its area while it is shown.
- **Automated tests** ([ShortPresetTests.cs](../../../tests/VideoCreator.Tests/ShortPresetTests.cs)): the bar starts at 0 s (other templates still start at 2.5 s); it is left out only in cuts with a face under it; punch telops shrink to avoid faces; nothing is pushed under the bar (confirmed to fail before the fix); per-speaker fills; what libass draws stays inside the bands and the safe zone. 509 of 510 tests pass (1 skipped as before).

Limitations: the references are 20 videos and include channel habits. The share of coloured captions is higher than the references' (34–64 %) because of the speaker colours. In a selfie with a very large face, punch telops may be left out (the title bar is shown in 56 % of frames). The real test is the "viewed vs. swiped away" share in YouTube Analytics after posting, which the app cannot measure.

## 25. Matching the variety "editor's comment" and scene-change cards to measurements of reference videos (P3)

Captions (the words as spoken) stay as they were. The text the editor adds — tsukkomi telops — and the scene-change / tsukkomi cards now follow measurements of two reference videos. Only P3 (1.4.0) changes.

### Research (raw material and method)

- **Material**: two videos of 超特急's official channel 「超チューバー」: [the snow-mountain first-take MV making-of (40 min)](https://www.youtube.com/watch?v=_WbTsHBuX7E) and [the LINE reply check (21 min)](https://www.youtube.com/watch?v=QoK7dnyVsW8). They were downloaded to a temporary folder for measurement only and are not in the repository; only numbers and short strings were kept.
- **Method**: [spikes/28-variety-telops.cs](../../../spikes/28-variety-telops.cs) runs Windows OCR (Japanese) on frames at 4 fps and records each line's box, glyph height and colours. [spikes/28-variety-telops.py](../../../spikes/28-variety-telops.py) links lines across frames into telop events and classifies them: text in a red box = the editor's comment, text matching the transcript = a caption. Speech timing comes from Azure AI Speech fast transcription (per word), cuts from ffmpeg `scdet`, and cards are frames that are almost entirely one flat colour.
- **Third-party signals**: YouTube's "most replayed" data and about 2,200 comments. Among comments about the editing, the most-liked ones mention the editor's red-box comments (205, 150 and 107 likes). One comment asked for the white cards to be softer on the eyes at night.

### Results (medians; all 18 cards)

| Measure | Snow | LINE | P3 before | P3 after |
|---|---|---|---|---|
| Comment frequency | 1.52/min (4 in the densest 30 s) | 1.48/min (also 4) | up to 4 per video, 1.5 s apart | at most 1 per 7.5 s (1–6), 5 s apart |
| Characters | 7 | 6 | — | 8 in AI text |
| Time on screen | 2.5 s | 2.25 s | 1.4 s | 2.4 s |
| After the line ends | 0.66 s (36 % on a cut within 0.3 s) | 0.59 s (52 %) | 0 s | on a cut 0.2–1.5 s later, else 0.6 s |
| Ends in 「。」 / uses 「！」 | 79 % / 0 % | 77 % / 0 % | AI text 0 % / 100 % | AI text 99 % / 0 % |
| Position | 84 % in the right third, bottom | 97 % in the right third, bottom | centre | right edge of the safe zone |
| Size relative to captions | 1.28× | — | 1.45× (180 px) | 1.29× (160 px) |
| Cards | white, 2.50 s, silent (−30 dB vs. before), 10 | same, 8 (4 of the 7 chapter starts have one 3–4 s before) | purple panel, tilted yellow text, music and a hit | off-white, dark static text, silent, at most 1 per video |
| Card text ends in 「。」 / 「？」 / 「！」 | 83 % / 17 % / 0 % (18 cards in both) | — | AI text 0 % / 18 % / 96 % | AI text 96 % / 4 % / 0 % |

What this shows: the entertainment does not come from making everything bigger and louder, but from **the contrast between the performers' loud lines (coloured captions) and the editor's calm, slightly detached comment (red box, ending in 「。」)**, and from **the pause created by a silent white card**.

### Changes (P3 1.4.0; no other template changes)

| Item | Change |
|---|---|
| Comment wording | The AI instruction is now "the editor's calm comment": reactions / tsukkomi (about 60 %), noun-ending labels for a person or situation (about 30 %), deadpan questions (about 10 %), 5–10 characters, no 「！」. Japanese AI text ending in 「！」 ends in 「。」 instead (`TsukkomiService.Deadpan`) |
| Comment timing | It starts on the cut after the line (0.2–1.5 s later), else 0.6 s later, and stays 2.4 s. If it would start just before or during the speaker's emphasis telop it waits until that ends (up to 2.8 s after the line = the measured 90th percentile), otherwise it is left out (the emphasis is never removed). It is not shown within 5 s of the previous comment (measured 10th percentile 5.5 s) |
| Comment look | White text in a red box at 160 px (1.29× the 124 px caption), aligned to the right edge of the safe zone; also anchored to the right edge when moved away from faces |
| Cards | `scene_cards.look = "pause"`: off-white (#F2EFE8, easier on the eyes than the references' white, 14.7:1 contrast with the text) with dark text (roughly caption size, no tilt or bounce), no card music or effect, and the body's BGM stops too. The text is the editor's comment (「。」, 「？」 only for questions). At most one scene-change card in a short edit (`scene_cards.max`). When the card has an image, it is shown without cropping, with white-outlined text outside it (below in landscape, above in portrait). Text never covers illustrated faces |
| Other templates | `scene_cards` defaults to the previous `pop` (up to 3), so nothing changes |

### Verification

- **Re-measured with the same yardstick**: fixed tsukkomi (`tsukkomi` / `cards`) were added to [spikes/26-short-render.cs](../../../spikes/26-short-render.cs); P3 was rendered from the same input before (git worktree) and after, and measured with spike 28's OCR and a separate Azure transcription. Comment on screen 1.1 → 2.4 s, after the line 1.53 → 0.54 s, horizontal centre 0.48 → 0.74.
- **AI text (third party = the real editor)**: [spikes/29-tsukkomi-eval.cs](../../../spikes/29-tsukkomi-eval.cs) turns the reference transcripts into the app's captions in 60 s windows (60 windows) and has the real LLM write comments with the old and the new instruction ("AI text" in the table above). [spikes/30-card-eval.cs](../../../spikes/30-card-eval.cs) does the same three times at each of the 18 real card positions.
- **Problems found and fixed**: delaying the comment made it land just before the speaker's emphasis, and the one-at-a-time rule then removed the emphasis (8 → 7 emphasis telops in the render). A wait-for-the-emphasis rule was added and confirmed with a test that fails without it. Caption normalisation removed the 「。」 from card text, so cards keep a sentence-final 「。」.
- **Legibility (Windows OCR at 270 px wide)**: the comment's recall stays 1.00 (no loss from 180 → 160 px).
- **Other templates**: ASS written from the same plan before and after, compared byte by byte. P2 and P4–P13 are identical; for P1 only the unused tsukkomi style lines change.
- **Automated tests** ([V11Tests.cs](../../../tests/VideoCreator.Tests/V11Tests.cs), [VarietyTests.cs](../../../tests/VideoCreator.Tests/VarietyTests.cs), [RenderingTests.cs](../../../tests/VideoCreator.Tests/RenderingTests.cs)): comment timing, spacing and that emphasis is never removed; the rendered right-edge position; the rendered card's off-white paper, dark text and silence (more than 30 dB below the body); that only P3 gets silent cards. 557 of 558 tests pass (1 skipped as before).

Limits: where the AI places a comment matches the real editor's positions at 0.10 before and 0.09 after (0.08 for random times) — essentially chance. Editors react to faces and actions, which a transcript does not show. Loud non-speech sounds such as laughter are near 43–48 % of the comments (1.2–1.7× chance), too weak a cue to use. A person decides the placement on the review screen (export is blocked until approval, H-08). The references are two videos of one channel; caption speaker colours vary between them (59 % coloured captions in Snow, 16 % in LINE) and diarization merged the eight voices into one speaker, so caption colours are unchanged. The hand-lettered typeface and the mascot are not bundled (register them as a card image to use them).

## 26. Demo video (P14): cutting only the live demo out of a screen recording, with STEPs, an operation frame, fast-forward and a summary

Request: make a demo video with commentary from a real recording or screen capture. The "demo video" template is the default: it keeps only the live demo and adds an overview, an operation frame, STEP commentary, fast-forward and a summary. The existing templates had P10 (screen + wipe) for screen recordings, but nothing that cuts out only the demo, fast-forwards the waits or shows STEPs.

- **The raw material used as the starting point**: the pixel differences of the screen recording (`ScreenActivity`, 2 fps, the rectangle that changed) and the word timestamps of the transcript. No AI summary or selection is used (the same input gives the same result every time).
- **Third-party evidence**: the pixels of the actually rendered video, decoded, and its length measured with ffprobe. Subtitle drawing was checked against what libass really drew.

### Changes (P14 1.0.0; other templates are unchanged)

| Item | Content |
|---|---|
| Range | A burst of activity lasting 2 s or more is an operation; one candidate runs from 4 s before the first operation to 6 s after the last one (`DemoPlanner.Spans`). A cut inside a word moves to the nearer word edge. Operations more than 45 s apart are one demo's wait when under 15% of the gap is speech, and separate candidates when people talk |
| Fast-forward | A wait without speech of 3 s or more (10 s or more while the screen is being operated) plays at 2–8×, raised to 16× and 32× when the result would exceed the duration limit (180 s). Speech and 0.5 s around it stay at 1×; so do silent operations under 10 s (with 0.5 s before and 1 s after) |
| STEP | Made from sentences starting with "first", "next", "finally" and similar, the sentence right after a fast-forward and the sentence right after the whole screen changed; at least 10 s apart, at most 8. A title is the first clause without the opening connective (no word that was not said is added) |
| Overlay shapes | Overview (before the first operation), "STEP n/N" with a title at the top left, the operation frame (yellow; not when the whole screen changes or during fast-forward), "Fast-forward ×N" at the top right, summary (last seconds). They are shapes added to the subtitle ASS; the picture, the audio and what needs approval do not change (`AssWriter.Demo.cs`) |
| Wiring | `planner: "demo"`. Uses the same screen-recording analysis as P10 and no AI selection. A recording with no operation gives E-DEMO-NOOPS; a replan without the analysis gives E-SCR-NOSCREEN. The two-part split is not available |

### Verification

- **A synthetic recording with known answers** ([DemoTemplateTests.cs](../../../tests/VideoCreator.Tests/DemoTemplateTests.cs)): in a 90 s recording someone types at 10–26 s and 60–70 s. The cut starts 4 s before and ends 6 s after the operations, and neither the intro (1–4 s) nor the closing remark (80–83 s) is included. The wait (26–60 s) is sped up 8× in exactly one place, clips with speech stay at 1×, and no clip boundary lies inside a word (H-06).
- **Rendered pixels**: the video that was actually analysed, planned and rendered was decoded, and the dark overview and summary panels, the STEP label at the top left, the outline of the operation frame around the typing and the yellow fast-forward badge at the top right were found in the pixels. The length is within 0.3 s of the plan.
- **Boundary tests**: a recording with two distant operations and chat in between gives 2 candidates, one with a silent wait in between gives 1. A single pointer twitch is not counted as an operation. A change over the whole screen (a window switch) gets no operation frame. A 1600 s recording (1460 s of waiting) is fitted into 180 s by raising the factor to 16×.
- **Problems found and fixed**: at first every silence of 3 s or more was fast-forwarded, so even typing between two sentences played at 5×. Silent operations are now sped up only from 10 s on, and short ones keep a moment before and after. The operation frame grew with every typed character and jumped between several frames, so it now grows as one frame up to 12% of the screen.
- **Other templates**: 670 of 671 tests in the whole suite pass (1 is skipped because LibreOffice is missing).

Limits: ranges and STEPs are decided from pixel changes and speech times alone, so an operation that does not change the screen (an audio-only explanation) is not counted. A STEP title is the first clause of what was said, not a summary. The operation frame is the rectangle that changed, not the exact place that was clicked. When the screen and the voice are separate files, the audio source must be specified.

## 27. Automatically emphasize shouted retorts with a bigger caption face and a sound effect (P1, P3)

Request: at a speaker's retort (ツッコミ such as 「なんでやねん」 or 「多すぎだろ」), automatically change the caption's size and typeface and emphasize it together with a sound effect (reference: [じんだい、思い出の定食屋に行く。](https://www.youtube.com/watch?v=TTu8AYgx1B4)). This is separate from the editor's remark in §25 (red box): it changes **the speaker's own caption**.

- **Raw material used as the starting point**: the words linked to each caption (`source_word_ids`) with their times and speakers, and loudness every 100 ms (`signals`). No AI judgement is used (the same input always gives the same result). The recognizer emits no 「！」, so punctuation is not used either.
- **Reference video**: not downloaded or measured this time (terms of service). The size uses the ratio measured from two reference videos in §25: retort text is 1.28 × the caption.

### Changes (P1 1.3.0, P3 1.5.0; other templates unchanged)

| Item | Details |
|---|---|
| Detection | For each caption, the average loudness of its words is compared with the same speaker's median (frames at −60 dB or below are ignored). Only captions where a retort word (starts with 「いやいや」「なんで」「マジか」, ends with 「だろ」「かよ」「すぎ」, contains 「どういうこと」「何それ」「知らんがな」, etc.; 3+ characters) appears in both the caption and the words actually said, at +3 dB or more, are picked. Loudness alone never picks a caption (a shouted 「本当にすごい」 is surprise, not a retort). A lone 「いや」 (「いやこれはすごい」) and 「…んじゃないか」 (a suggestion) do not count as retort words. Backchannels (「はい」「なるほど」…), lines starting with fillers, and polite endings (「…ですね」「…ます」) are excluded. Loudest first, at least 4 s apart, at most one per 15 s (1–8) (`ShoutDetector`) |
| Look | The caption becomes one line in the bundled heavy face Dela Gothic One at 192 px (the same glyph height as the caption face at 160 px = 1.29 × the 124 px caption). Without the font, when a character is missing from it, or for non-Japanese videos: the caption face at 160 px. Speaker color and caption position (bottom) are kept. A caption that does not fit on one line (up to 6 characters on P3) is not enlarged, and the reason is noted |
| Sound effect | A "hit" (−3 dB) at the caption start; not added if another sound is within 0.25 s. No sound in templates whose sound effects are "none" |
| Overlap | Captions shown at the same time as an emphasis, retort, or onomatopoeia telop are not enlarged (reason noted) |
| Review screen | A "Emphasize as a retort" switch in the caption details (edit op `set_shout`). On adds the sound effect, off removes it |
| Distribution | `scripts/get-tools.ps1` fetches the font (SIL Open Font License 1.1); it is bundled in the single-file build |
| Other templates | Only the variety look with `shout` in `telop.types` (P1, P3). Specifying `shout` with another look fails preset validation |

### Verification

- **Actual rendering (libass)**: drawing 「なんでやねん」 on P3, the glyph height grows from 79 px (caption) to 106 px (1.34 ×), the bottoms differ by at most 24 px, it stays inside the safe zone, and H-05 passes ([ShoutTests.cs](../../../tests/VideoCreator.Tests/ShoutTests.cs)). Rendering also showed that Dela Gothic One at 192 px has the same glyph height as the caption face at 160 px.
- **False positives (third party = real talks)**: the same detection as planning was run with P1 and P3 on the user's real talks (9 conversation parts and 3 short candidates, 5,458 captions). The first version picked 「バラバラ」 (actually said 「バラバラですね」, +10.6 dB), so detection now uses the words actually said rather than the caption text, excludes polite endings, and requires retort words of 3+ characters. The next version's rule "+9 dB or more at the start of an utterance picks a caption even without a retort word" was met by the non-retort 「それぞれ」 (+11.0 dB; it was only not picked because that caption was disabled), so the rule was removed. 13 captions matched a retort word, 12 of them a suggesting 「…んじゃないか」 or a lone 「いや」, so those were removed from the words (the one left is the quotation 「何言ってんのって思わ」, −2.9 dB). Captions picked: 0.
- **Synthetic talk with known answers**: a loud retort is picked; loudness without a retort word, a quiet retort, a backchannel, 「なんですよね」, a polite ending, the 2-character 「いや」, a second one within 4 s, and a caption overlapping an emphasis telop are not. In a two-person exchange, the retort of a partner far from the microphone (−1 dB on the room, +5 dB on their own median) is picked, and the excited shout of the one being retorted (+12 dB, no retort word) is not.
- **Other templates**: on P4, a `Shout` caption produces byte-identical ASS to a normal caption.

Limitations: thresholds and words were set so that non-variety talks produce no false positives; recall on real variety retorts was not measured. Phrasings missing from the retort word list (including wordless shouts) are not picked. A retort in the middle of a long caption is not found, and captions of 7+ characters are not enlarged (shrinking would not emphasize). Editing a caption's text does not rerun detection (use the switch on the review screen).

## 28. Edit an existing video inside the project (edit without analysis, delete a range, telop color, AI edit suggestions)

Request: let users edit an existing video choosing to analyze it or not at all. Delete a specified start–end range, fix the text and color of captions and telops, and have the available LLM propose edit points and edits, shown on screen with their reasons. Add no new screens; extend Review in the project.

- **Raw material used as the starting point**: the source itself (video and audio lengths), the transcript sentences (`transcript.sentences` ids and times), the edit plan's telops, the body range (`body_range`) and the insert mapping (`InsertMap`).
- **Existing features reused**: body-range selection, telop text fixes (FR-REV-02), rebuilding the plan while keeping fixes, preview rendering, and the LLM settings.

### Changes (PRD 1.3.0: FR-REV-16 to 19, AT-22, AT-23)

| Item | Details |
|---|---|
| No analysis | "No analysis" in the edit settings sets `options.skip_analysis`. No transcription, signal extraction, face detection or LLM; the plan uses the whole source (or the body range if set) as the body. Cost estimate is 0. Short, multi-part series, picture-in-picture and screen demo return 422 `E-BARE-UNSUPPORTED` (`PipelineRunner`) |
| Range deletion | `EditPlan.cuts` (`PlanCut`: start/end on the recording timeline, origin, reason). On-screen seconds are body time and are stored on the recording timeline via `MasterTime`, so rebuilds do not drift. `PlanBuilder` builds the plan from the body minus deleted ranges. Edit operations `cut_range` and `restore_cut` |
| Telop color | `Telop.color` (#RRGGBB). Edit operation `set_telop_color` changes one telop or a whole type; empty resets to default. Written as the ASS text color (`\c&HBBGGRR&`) and kept across rebuilds (`AssWriter`) |
| AI edit suggestions | `EditSuggester`: sends the sentences still in the body with ids to the LLM and has it return JSON with deletions (sentence-id ranges) and text fixes (telop ids), each with a reason. Deletions are snapped to sentence boundaries with 0.15 s of padding, validated by the FR-REV-19 rules, and rejected suggestions are returned with the reason. On plans whose ranges cannot be deleted, deletions are not requested and are not offered if returned. `POST /api/editplans/{id}/suggestions`. The plan is unchanged until applied |
| Screens | No new screens. "No analysis" in the edit settings; "Delete a range" and "AI edit suggestions" under Audio & BGM in Review; text color in the inspector |
| Translation | New UI text and server messages added for en, ko and zh-CN |

### Verification

- **Automated tests**: all 8 `ExistingVideoEditTests` pass (AT-22, AT-23, and no deletion suggestions on plans whose ranges cannot be deleted).
- **Real UI**: drove an app started with separate data folders using Playwright (Edge). On a plan made with "No analysis", deleted a range and restored it, changed telop colors and rendered a preview.
- **Real LLM (third party)**: asking for suggestions on an analyzed 35.6-second synthetic-speech talk returned 7 suggestions with reasons in 6 seconds (truncated text, duplicated fillers, etc.), and 1 (text unchanged) was listed as excluded with its reason. Caption colors survived applying a suggestion and the preview rendered.
- **Issue found and fixed**: at first, plans whose ranges cannot be deleted still received deletion suggestions whose "Apply" could not be pressed and no reason was shown. Deletions are now not requested, and any returned are listed as excluded with the reason.
- **Other features**: the only failing test in the full suite is one `TelopLookTests` case, which also fails before this change.

Limitations: plans made without analysis have no captions, so text and color fixes apply only to existing telops. AI suggestions need a transcript. Range deletion is only for plans with a body range (not series); highlight plans built by analysis get only text-fix suggestions. AI text fixes are checked against the speech only for numbers, so the substance of rewordings (e.g. replacing a filler with other words) must be checked by a person.

## 29. Fixing where scene switches go, by hand, in Review

Request: switch scenes where the speaker says something like "OK, next…"; when that does not happen automatically, add it by hand and fix its timing.

- **Raw material used as the starting point**: the times of transcript sentences and words (`transcript.sentences`, `words`), the edit plan's body (`timeline` clips with recording times) and inserts (`inserts`).
- **Existing features reused**: scene-change cards (`InsertPlanner`), turning cards on and off (`set_insert_enabled`), rebuilding with edits carried over (`PlanEditor.Reapply`), AI edit suggestions (`EditSuggester`), and the "Delete a range" panel in Review.

### Changes (PRD 1.3.1: FR-REV-20, AT-24)

| Item | Details |
|---|---|
| Recording switches | `EditPlan.switches` (`PlanSwitch`: id, recording time where the content after the switch starts, origin `user`/`cue`/`ai`, reason). The body is split at that point and a card (`sw1`…) is placed; no frames are removed |
| Placement | `SceneSwitches.Snap`: just before a sentence starting within 1 s (half the gap to the previous sentence, at most 0.3 s), otherwise the word start. Within 1 s of either end of the body or 1.5 s of another card is refused with the reason |
| Candidates | `SceneSwitches.Candidates`: sentences opening with a topic-change phrase (ja, en, zh, ko; fillers such as "um" are skipped) with no card nearby. `GET /api/editplans/{id}/switch-candidates` |
| Edit operations | `add_switch`, `move_switch`, `remove_switch`. Automatic cards are only turned off when moved or removed; a move places a manual switch with the same text |
| Rebuilding | `PlanEditor.Reapply` ends with `SceneSwitches.Restore`, which puts switches back from their recording times. Switches whose speech was deleted are dropped |
| AI suggestions | `switch` added to `EditSuggester`. The LLM returns the id of the first sentence of the new topic; sentences not in the body, the ends, and positions near existing cards or other suggestions are not offered, with reasons. Sentences that already have a card are marked "[切り替え済み]" in the transcript sent |
| Screen | No new screen. "Scene switches" sits between "Delete a range" and "AI edit suggestions" in "Audio & BGM" |

### Verification

- **Automated tests**: the 12 switch tests in `ExistingVideoEditTests` pass (8 phrase checks, candidates and adding, moving and removing, rebuilding, AI suggestions).
- **Real API and screen**: on an app started with a separate data folder, adding, the 422 for a position too close, moving, staying before the same speech after a range deletion, and removing were checked. With Playwright (Edge), adding from a candidate, adding at the playhead, moving, the messages for an invalid time and a server refusal, removing, and the message for a plan without a transcript were checked.

Limits: candidates are found from a list of topic-change phrases, so topic changes made without such a phrase need an AI suggestion or a manual add. The card shows the default fixed phrase; change it with a telop text edit.

## 30. Speech clarity on Windows ARM64

Use native CUDA 13.4 when a compatible NVIDIA GPU is available and prefer native `env-arm64-cpu` for CPU processing. The CPU environment does not require torchaudio and uses PyTorch 2.15.0 to load Sidon's TorchScript model (the ARM64 CPU wheel for 2.16.0 lacks `torch.jit.load`). On native CPU setup failure, record the reason and switch to x64 emulation. Keep existing environments and audio caches.

The shared DSP uses PyTorch. Only the feedback in Sidon's high-pass filter uses the existing NumPy dependency to preserve the FP32 rounding order.

Synthetic audio was evaluated on Windows 11 ARM64 / RTX Spark N1X (CC 12.1, driver 621.47) using the [benchmark procedure](../../../audio-repair/bench/README.md).

| Warm, FP32 | Overall RTF | Denoising RTF | Peak reserved VRAM |
|---|---:|---:|---:|
| CUDA, 60 minutes mono, no Sidon | 0.0256 (92.27 s) | 0.0209 | 1,674 MiB |
| CUDA, 60 seconds telephone band, with Sidon | 0.1422 | 0.0198 | 4,820 MiB |

- CUDA met E-1–E-3 against the previous x64 CPU output on five 60-second conditions (fan plus hum, babble, reverb, telephone, clean). Minimum reference waveform SI-SDR was 103.98 dB (threshold 40 dB). Repeat hashes matched on all five conditions and the 60-minute audio. The updated x64 CPU output also matched the previous output bit-for-bit on all five.
- Native ARM64 CPU also met E-1–E-3 on all five conditions (minimum 115.51 dB), with identical repeat hashes. Warm RTF was 0.62–0.65 without Sidon and 1.64 on the telephone condition with Sidon. First-time app setup passed; `env-arm64-cpu` occupied 579 MiB without the model cache.
- On the same machine, at four threads on the 60-second fan-plus-hum condition, mean warm RTF across two repeats was 0.383 → 0.345 with x64 emulation and 0.451 with native ARM64. Native ARM64 took 1.31× the updated emulated time in this condition.
- Constrained CUDA memory verified both continuation after batch 19 → 9 and an entire-file CPU restart after Sidon ran out of memory. The restarted telephone output also met E-1–E-3.
- Comparative performance on Snapdragon X Elite and physical 4 GiB GPU hardware remains unverified. These results are not a speed or memory guarantee on other hardware.
