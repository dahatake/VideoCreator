# Technical reference for software engineers

<!-- language-nav -->
[日本語](../technical-reference.md) | [English](technical-reference.md) | [한국어](../ko/technical-reference.md) | [简体中文](../zh-CN/technical-reference.md)
<!-- /language-nav -->

[Start](start.md) / [Guide index](README.md) / [Detailed overview](overview.md) / [For engineers](technical-reference.md)



[App README](start.md) / [Guide index](README.md) / [Quickstart](quickstart.md) / [Screens](screens.md) / [Troubleshooting](troubleshooting.md) / [Configuration/API](configuration-api.md) / [Verification](verification.md)

Applies to the current C#/.NET 10 implementation: a single-user local Windows web app, not a general video-editing library or multiuser service. Design requirements: [PRD](docs/PRD.md); historical measurements: [implementation report](docs/IMPLEMENTATION.md). Historical results are not proof of passing under current conditions.

## 1. Components

![Components and local/external boundaries](images/components.svg)

| Layer | Responsibility / entry point |
|---|---|
| Browser UI | [index.html](../../src/VideoCreator.App/wwwroot/index.html), [app.js](../../src/VideoCreator.App/wwwroot/js/app.js), [app.css](../../src/VideoCreator.App/wwwroot/css/app.css): vanilla ES modules, Fluent Web Components v3, hash routing |
| Hosting/HTTP | [Program.cs](../../src/VideoCreator.App/Program.cs): IPv4 loopback Kestrel, Host validation, custom header, exceptions, CSP; not an authenticated public server |
| API | [Api.cs](../../src/VideoCreator.App/Api.cs): validation, CRUD, approvals, batch acceptance, preview/export entry |
| Runtime | [Runtime.cs](../../src/VideoCreator.App/Runtime.cs): configures FFmpeg, Store, Presets, ASR, LLM, audio/face services; LLM runtime switching |
| Background | [JobQueue.cs](../../src/VideoCreator.App/JobQueue.cs): single worker serializes generation/final export; holds SSE JobEvents/export state |
| OS | [FolderPicker.cs](../../src/VideoCreator.App/FolderPicker.cs), [ProjectDeletion.cs](../../src/VideoCreator.App/ProjectDeletion.cs), [ProjectsLocation.cs](../../src/VideoCreator.App/ProjectsLocation.cs): picker, recycle bin, move/recovery |
| Optional work | [SceneCardService.cs](../../src/VideoCreator.App/SceneCardService.cs), [BrandKitWorker.cs](../../src/VideoCreator.App/BrandKitWorker.cs): card extraction/registered-clip enhancement |
| Pipeline | [PipelineRunner.cs](../../src/VideoCreator.Core/Pipeline/PipelineRunner.cs): stages, cache, progress, rendering, QA, outputs |
| Media/analysis | [MediaProbe](../../src/VideoCreator.Core/Media/MediaProbe.cs), [SignalExtractor](../../src/VideoCreator.Core/Signals/SignalExtractor.cs), [AudioSync](../../src/VideoCreator.Core/Audio/AudioSync.cs), [FaceService](../../src/VideoCreator.Core/Faces/FaceService.cs), [ScreenActivity](../../src/VideoCreator.Core/Media/ScreenActivity.cs) |
| ASR/selection | [AzureFastTranscriber](../../src/VideoCreator.Core/Asr/AzureFastTranscriber.cs), [Providers](../../src/VideoCreator.Core/Selection/Providers.cs), [SelectionService](../../src/VideoCreator.Core/Selection/SelectionService.cs), [CandidateValidator](../../src/VideoCreator.Core/Selection/CandidateValidator.cs) |
| Planning | [PlanBuilder](../../src/VideoCreator.Core/Planning/PlanBuilder.cs), [Solver](../../src/VideoCreator.Core/Planning/Solver.cs), [Planners](../../src/VideoCreator.Core/Planning/Planners.cs), [ScreenPlanner](../../src/VideoCreator.Core/Planning/ScreenPlanner.cs), [Series](../../src/VideoCreator.Core/Planning/Series.cs), [TelopBuilder](../../src/VideoCreator.Core/Planning/TelopBuilder.cs) |
| Rendering/QA | [Renderer](../../src/VideoCreator.Core/Rendering/Renderer.cs), [AssWriter](../../src/VideoCreator.Core/Rendering/AssWriter.cs), [QaEngine](../../src/VideoCreator.Core/Qa/QaEngine.cs), [RenderProvenance](../../src/VideoCreator.Core/Rendering/RenderProvenance.cs) |
| Storage/schemas | [Store](../../src/VideoCreator.Core/Storage/Store.cs), [Models](../../src/VideoCreator.Core/Models/Models.cs), [Json](../../src/VideoCreator.Core/Json.cs), [Preset](../../src/VideoCreator.Core/Presets/Preset.cs) |

App/Tests target `net10.0-windows`; Core `net10.0`. [App csproj](../../src/VideoCreator.App/VideoCreator.App.csproj) uses Windows Forms. [Core csproj](../../src/VideoCreator.Core/VideoCreator.Core.csproj) references DirectML ONNX Runtime etc.; Core's TFM alone does not imply all features are cross-platform.

## 2. Generation and export

![Processing/verification pipeline](images/pipeline.svg)

1. **Ingest:** existence/format/duration validation, SHA-256, proxy, analysis audio; multisource audio master, sync, roles.
2. **Transcribe:** ITranscriber returns words/sentences/speakers/times; dictionary phrase list; cache reuse.
3. **Signals:** shots, 100 ms volume, silence, events; fallback selection evidence.
4. **Select:** validate/correct/deduplicate IHighlightSelector outputs; split/filter long sources, rerank when needed; signal fallback.
5. **Plan:** Solver clips, preset speech/switch/speed/beat/screen planners, series, face tracking, captions, audio, inserts, masking.
6. **Preview:** render plan, save stage-appropriate QA, show up to three candidates (Shorts: up to the requested count).
7. **Edit:** PlanEditor updates/history/plan QA; explicit preview refresh; plan changes invalidate candidate approval fingerprints.
8. **Final output:** preflight hard plan QA; rendering on the Canvas (portrait 1080×1920 / landscape 1920×1080), loudness, final QA. Commit publication outputs only when all hard checks pass; create SRT/ASS/plan/thumbnails/metadata.

“Focus on people” for landscape video is off by default. [SpeakerFaceAnalysis](../../src/VideoCreator.Core/Faces/SpeakerFaceAnalysis.cs) compares two stable face positions and mouth movement across several long turns locally, assigning speakers to sides only when the evidence agrees. It detects neither gaze nor identity, and motion can be misclassified. [PeopleReframe](../../src/VideoCreator.Core/Planning/PeopleReframe.cs) plans a one- to three-person frame and, for two people, close-ups during long turns; three people are framed together without close-ups. Insufficient evidence, four or more people, screen footage or PiP retain everyone or the original framing. A weaker face candidate on a person's body or within their reach (a gesturing hand misdetected as a face) is not counted; a similar-sized face beside another that does not overlap it is kept as a person however close it is. A short cut or one with too little evidence takes the neighbouring cut's framing only when every face fits. It uses smooth 0.8-second transitions and a quality-based enlargement limit; [TelopLayout](../../src/VideoCreator.Core/Rendering/TelopLayout.cs) projects faces through the resulting framing. The setting affects new generations only; review composition and speaker correspondence in the preview.

**Boundary:** AI proposes ranges/text. Renderer builds from confirmed plans/assets. Prompts alone do not ensure constraints. Users retain final responsibility for meaning/rights.

## 3. Models and persistence

| Model | Storage/relationships |
|---|---|
| Project | Folder, language, card settings; parent of Assets/Rights/Jobs |
| SourceAsset | Absolute path, SHA-256, MediaInfo, role, speaker, sync |
| Transcript / Word / Sentence | Cached JSON; word IDs/times underpin captions/cuts/factuality |
| SignalSet | Cached shots/silence/volume/events |
| Job | Options/state/costs/stage timings/warnings/candidate IDs |
| Candidate | Job child; range/reason/score/EditPlan/preview Render IDs/approval |
| EditPlan | Project child; Canvas/Timeline/Telops/Audio/Inserts/Series/Provenance |
| Render | EditPlan child; preview/final, files, Outputs, staged QA, reproduction record |
| BrandKit / BgmTrack / setting | Shared/project audio registrations and storage settings |
| QaRepair / ExportQueue | The plan before an auto repair (for undo); queued exports resumed after a restart |

Store is a SQLite JSON-document store, `docs(kind,id,parent,json,updated)`. Shared `Json.Options` uses snake_case/string enums. `updated` is stored after the JSON, which can be several MB, so reads of only a version or parent use the index `ix_docs_version(kind,id,updated,parent)` without reading the JSON, and values computed from the JSON (such as an edit plan's fingerprint) are computed once per version (`updated` and `Generation`) by `Store.Derived`. Files and DB are separate; exported JSON is not a full-project import format/API (restoring or importing the state saved in `.videocreator` in the projects folder uses `POST /api/projects/restore` / `/api/projects/import`).

Cache: DataDir `cache\<first 16 source SHA-256 characters>`. [PipelineRunner.TranscriptFile](../../src/VideoCreator.Core/Pipeline/PipelineRunner.cs) keys transcripts by ASR Name, project video language and dictionary, separating languages (`ja-JP` omits the language prefix for backward compatibility). AzureFastTranscriber.Name is constant, not locale-dependent. [Runtime.AsrForLanguage](../../src/VideoCreator.App/Runtime.cs) supplies the actual recognition language. **Changing only the endpoint does not necessarily invalidate transcripts.** Signals use `signals.v2.json` (shots/fades/volume); face/screen caches also exist. Test collision/compatibility/invalidation policies for new providers/algorithms.

Absolute path changes use [StorePaths](../../src/VideoCreator.Core/Storage/StorePaths.cs) rerooting. Same-drive rename or cross-drive copy plus count/size verification, then transactional JSON references. This is not cryptographic verification of all file contents.

## 4. Three distinct timelines

![Source, edited main content, final file](images/timelines.svg)

1. **Source/master:** word/source times. Always use [SourceAsset.CameraTime(masterT, masterId)](../../src/VideoCreator.Core/Models/Models.cs): identity for the main asset; affine `masterT + offset + driftPpm × 10^-6 × masterT` only without SyncMap. Otherwise it uses the measured delay map, switching `audio-map` jumps >1/30 s at their midpoint and interpolating smaller changes. Use [PipPlanner.MasterTime](../../src/VideoCreator.Core/Planning/PipPlanner.cs) for the inverse and split constant-offset pieces at `SyncJumps`; never reimplement only the affine formula.
2. **Edited main:** accumulated `(src_out-src_in)/speed`; captions/SFX/series chapters planned here.
3. **Final file:** main with Opening/Card/Closing insertions; [InsertMap](../../src/VideoCreator.Core/Planning/Packaging.cs) converts. Starts at insertion points map after insert; ends map before it.

Example: a 2-second opening at main time 2, a 1-second card at main time 6: a subtitle starting at main 6 starts at final 9. Spanning captions split around cards, never overlay them. Insertion offsets cannot substitute for clip speed/camera synchronization.

## 5. Approval, QA, reproducibility

- `CandidateApproval` records approver/time/`EditPlanFingerprint.Of(plan)` SHA-256, not signatures/user authentication.
- Batch preflight verifies membership, approval, fingerprint, busy state, plan QA for every candidate; any failure starts none. Queued work uses approved snapshots.
- Direct render from Review also requires candidate approval. [Api.cs](../../src/VideoCreator.App/Api.cs) checks unapproved (409 `E-NOT-APPROVED`), approval PlanHash mismatch (`E-PLAN-STALE`), image deployment misconfiguration (422 `E-IMAGE-CONFIG`), hard plan failure (422 `E-QA-HARDFAIL`), then active export (409 `E-EXPORT-BUSY`), in the same order as batch export. QA-result review is not a substitute for candidate or AI-caption approval.
- All-or-zero acceptance is not atomic all-file success after execution starts; individual runtime failures appear per candidate.
- Preserve QA `Stage`, `PlanHash`, `not_run`; do not reuse old/preview results as final passes.
- `Render.Reproducibility`: plan/FFmpeg/buildconf/font/preset/source hashes, text-library information, encoder threads. Compare **decoded frames**, not just container bytes.
- Reproduction requires matching assets/plans/tools/fonts/environment; no guarantee that a fresh LLM call proposes identical candidates.

## 6. Customization entry points and tests

### A safe change workflow

1. Employees should use [on-screen settings](screens.md) for daily editing and ask the responsible engineer to change code/presets. Agree on the goal and acceptance criteria first, such as caption readability or allowed duration.
2. Create a working branch. Stop the app before [backing up](troubleshooting.md) the database, settings and projects. Test with authorized short footage and separate DataDir/ProjectsDir values, never production storage.
3. Check whether startup settings or presets in [Configuration/API](configuration-api.md) suffice. Make a small change at the entry point below and keep the original values/files. Never commit keys, tokens, internal footage or transcripts.
4. Run the relevant tests below. Compare before/after previews and final MP4s using the same footage; inspect SRT timing, audio, QA and reapproval after edits. For UI changes, check keyboard use and all four languages. Obtain separate destination/cost approval before cloud tests.
5. After review, hand over the settings diff, app version and restart requirements. To roll back, stop the app and restore previous code/settings. If storage formats changed, do not assume old code reads new data: restore a tested backup.

Build/test commands follow. Packaging, versioning, releases and security details remain in the [detailed overview](overview.md). Return to the [quickstart](quickstart.md) for the employee workflow.

| Change | Location / conditions | Tests |
|---|---|---|
| Duration/tempo/audio/decor defaults | [presets](../../presets), PresetStore.Validate; `P<number>` ID, semver; restart | [PlanningTests](../../tests/VideoCreator.Tests/PlanningTests.cs), [VarietyTests](../../tests/VideoCreator.Tests/VarietyTests.cs) |
| Font/outline/line breaking | Share AssWriter Metrics/Band/CaptionLineChars, JapaneseText, TelopBuilder; no divergent tables for rendering/shrinking/QA | [CaptionLayoutTests](../../tests/VideoCreator.Tests/CaptionLayoutTests.cs), [JapaneseTextTests](../../tests/VideoCreator.Tests/JapaneseTextTests.cs), [RenderingTests](../../tests/VideoCreator.Tests/RenderingTests.cs) |
| Candidate proposals | IHighlightSelector, Providers, SelectionPrompt, SelectionService, Runtime/settings UI; align validation/retries/fallback/cost/destinations | [SelectionTests](../../tests/VideoCreator.Tests/SelectionTests.cs), [V12Tests](../../tests/VideoCreator.Tests/V12Tests.cs) |
| ASR | ITranscriber, Runtime, settings/destinations/cache keys; preserve word IDs/times/speakers/sentences | [PlanningTests](../../tests/VideoCreator.Tests/PlanningTests.cs); separately measure real-footage timing/accuracy |
| Camera/screen editing | AudioSync, CameraTime, SwitchPlanner, ScreenPlanner; aligned PCM via AudioSync.TimelineFilter | [MultiSourceTests](../../tests/VideoCreator.Tests/MultiSourceTests.cs), [V11Tests](../../tests/VideoCreator.Tests/V11Tests.cs) |
| Series/inserts | Series, Packaging, InsertMap; align captions/SRT/QA/metadata times | [SeriesTests](../../tests/VideoCreator.Tests/SeriesTests.cs), [PackagingTests](../../tests/VideoCreator.Tests/PackagingTests.cs), [SceneCardTests](../../tests/VideoCreator.Tests/SceneCardTests.cs) |
| Posting copy/chapters | Planning PostCopy; code converts chapter times with InsertMap, never AI. Send masked transcript only; use text passing PostCopy.Check (length/URLs/times/masking/unsupported words). Rejected parts retry once with reasons | [PostCopyTests](../../tests/VideoCreator.Tests/PostCopyTests.cs) |
| UI controls | app.js/app.css/Fluent v3; checkbox/switch field label/input slots; preserve esc(), event rerendering, keyboard access | [E2E](../../ui/e2e.mjs), [v1.1 E2E](../../ui/e2e-v11.mjs), actual Edge |
| API/approval/storage | Api/Models/Store/JobQueue/ProjectsLocation; snake_case, coded errors, reapproval, path boundaries | [ApprovalExportTests](../../tests/VideoCreator.Tests/ApprovalExportTests.cs), [ProjectsLocationTests](../../tests/VideoCreator.Tests/ProjectsLocationTests.cs), [RenderRecordTests](../../tests/VideoCreator.Tests/RenderRecordTests.cs) |

For a new preset, copy JSON and change ID/version/name/needed fields. Also add all four languages' metadata to `presetDisplays` in [server-resources.js](../../src/VideoCreator.App/wwwroot/js/server-resources.js), plus translation resources for new controls/descriptions. Run [verify-localization](../../ui/verify-localization.mjs) and [browser checks](../../ui/verify-localization-browser.mjs) across four languages and keyboard use before restarting/regenerating; do not ship Japanese-only names/descriptions. New planners also require PlanBuilder/PresetStore allow-list changes; a JSON name alone adds no implementation.

The Canvas is portrait 1080×1920 or landscape 1920×1080, chosen by the generation option `orientation` (`auto` / `portrait` / `landscape`). Adding other resolutions or aspect ratios requires consistent changes/tests across rendering, export UI and QA. Public networking requires separate authentication/authorization/CSRF/file-access/job-isolation design, not just changing Listen.

FFmpeg uses argument arrays. Preserve `-nostdin` for raw-frame pipe subprocesses. Do not extend through shell-concatenated commands; preserve ASS/user/LLM escaping.

## 7. Build and test

From repository root; no need to reacquire already-installed tools.

```powershell
pwsh scripts\get-tools.ps1
dotnet build src\VideoCreator.App\VideoCreator.App.csproj -c Release
dotnet test --project tests\VideoCreator.Tests
```

[global.json](../../global.json) selects Microsoft.Testing.Platform. Test counts change; do not use a fixed count as acceptance. UI bundle: [ui/package.json](../../ui/package.json) `npm run build`. Against a running app: `node e2e.mjs <video> <URL>`. E2E may use paid external services/update existing screenshots; isolate storage.

Documentation-production checks are recorded separately in [verification](verification.md).

## 8. Sound pre-check and automatic repair

A recording's sound can be damaged (periodic distortion after a wireless microphone loses its link, clipping, dropouts). In a two-person recording made with one microphone per stereo channel, one voice can also be far too quiet because one microphone was off or badly set. It is judged when the file is registered and repaired automatically at the start of generation. In projects where “Speech clarity” is turned on in the edit settings, noise and room echo around the voice are then removed as well.

| Part | Where | Role |
|---|---|---|
| Detection | `VideoCreator.Core/Audio/AudioHealth.cs` | Decodes the sound once and judges it. Periodic distortion shows as an imbalance in the size of the second difference at each of 32 sample positions, clipping as runs at full scale, dropouts as runs of exact zeros. With two channels it also measures how loud the voice on each side is. The result is cached as `audio-health.v2.json` |
| Left/right level | `VideoCreator.Core/Audio/ChannelBalance.cs` | From 100 ms levels band-limited to 100 Hz–4 kHz it finds each channel's background (10th percentile) and its speech level while anyone talks (95th percentile). If the voices differ by 6 dB or more, the quiet channel is raised to the loud one by a single fixed gain (up to 30 dB); a gain that changes over time would follow whoever talks more and make the level pump, so it is not used. If the quiet channel holds no usable voice (not 10 dB above its background), the loud channel is used on both sides, and stretches of 2 seconds or more of complete silence use the other channel for that time. The raised microphone also picks up the other speaker late, which sounds like an echo, so every 10 ms the louder voice is left as it is and the other channel is lowered by up to 10 dB according to the difference; the lowering is lifted before a word starts and applied slowly. The rare peaks that the gain pushes above −1 dBFS are lowered only around where they occur. Everything runs on this PC |
| Repair | `audio-repair/vcrepair` (Python) | Measures each dropout's inaudible stretch (around the exact zeros, everything more than 10 dB below the surrounding sound), interpolates damaged positions and short dropouts, fills longer dropouts (the same voice from the other microphone, or the voice continued from both sides over the room tone), runs Sidon (University of Tokyo, MIT), corrects timing drift, then checks the result (anything still far below the surrounding sound is filled again). Timing correction uses python-soxr. PyPI has no Windows ARM64 build, so the app bundles one built from source (`audio-repair/wheels`, rebuilt by `scripts/build-soxr-arm64.ps1`) and checks its SHA-256 before installing it. For periodic distortion it trains a small correction network on the same speaker's healthy sound and uses it only if held-out sound improves |
| Clarity | `audio-repair/vcrepair/clarity.py` (Python) | MossFormer2_SE_48K (ClearerVoice-Studio, Apache-2.0) removes sounds other than the voice and reverberation at 48 kHz. It works on 4-second windows moved 3 seconds at a time and joins the overlaps with a sin² crossfade. The original sound is mixed back at −30 dB to cover voice detail removed by mistake. For recordings whose band ends below 7 kHz (phone calls and the like), only the part above the recorded band of a version remade by Sidon is added; every 10 seconds the two are compared inside the recorded band, and it is used only where STOI is 0.75 or more and the level is within 3 dB. Finally an 80 Hz high-pass is applied; 2–5 kHz (voice presence) is lifted by up to 3 dB only when it is weaker than the ANSI S3.5 standard speech spectrum, and sibilance at 5–10 kHz is lowered by up to 6 dB. All of it is linear-phase, so the timing against the picture does not move. Identical left and right channels are processed once |
| Integration | `PipelineRunner.AudioRepairAsync` | Called at the start of generation (before analysis). The picture is copied as it is and a working copy with the repaired sound (FLAC) is made in `cache/<sha>/audio-repair-v2/` (`audio-repair-v2-balance-v1/` when the left/right level is matched too, and `audio-balance-v1/`, without Python, when only the level is matched); the asset's `Path` points to it while `OriginalPath` keeps the registered file. Transcript, loudness and laughs are made again from the repaired sound When the voice is made clearer too, `-clarity-v1` is added to the folder name (`audio-clarity-v1/` when only that is done); clarity runs after the repair and the level matching. |
| Setup | `PythonAudioRepairer` | On first use, uv creates a private Python 3.12 and PyTorch. Windows checks the CUDA driver and GPU: x64 selects a compatible CUDA 12.8 / 12.4 / 11.8 build; ARM64 selects native CUDA 13.4 when supported, otherwise a compatible x64 GPU build under emulation. If no compatible CUDA GPU is available, it uses CPU. Environments are separated by device and version, and downloads' SHA-256 and the model's execution device are verified The clarity's `clearvoice` package is installed with `--no-deps` to keep the pinned dependencies; an environment prepared before the clarity existed only gets what is missing at its next setup. |

- Settings are under `VideoCreator:AudioRepair` (`Enabled`, `PythonExe`, `AutoSetup`, `Adapt`, `Device`, `BalanceChannels`). `Enabled=false` only warns; `BalanceChannels=false` leaves the left/right level as it is (default `true`, independent of `Enabled`); `Device=cpu` forces CPU, while `Device=cuda` fails if CUDA is unavailable. A configured `PythonExe` uses that Python environment. Clarity is chosen per project in the edit setting `speech_clarity` (off by default); with `Enabled=false` it cannot be done, and a warning says so.
- On Windows ARM64, the default CPU environment is `env-arm64-cpu` (PyTorch 2.15.0, no torchaudio). If setup fails, the app shows the reason and switches to `env-x64-cpu` under emulation. `VideoCreator:AudioRepair:Arm64Native=off` forces x64 emulation for CPU. ARM64 environments use a SHA-256-pinned dependency lock.
- On Windows x64 and ARM64 with NVIDIA CUDA, speech clarity computes features, STFT, and inverse STFT on the GPU and batches windows according to available VRAM. It uses FP32. If GPU memory runs out, it reduces the batch size; if necessary, it restarts the entire file on CPU, including Sidon. The report and log record the device, architecture, peak VRAM, stage timings, and any fallback reason. The estimate before generation excludes initial downloads.
- To prepare the source edition in advance, close the app and run `run.cmd --setup --with-audio-repair --no-start` or `powershell -File scripts\get-audio-repair.ps1`. Otherwise setup runs automatically when repair is needed.
- Detection runs in memory and writes no files. It took about 8 seconds on a real 13 GB, 37-minute recording.
- The adaptation does not change Sidon's feature extractor (w2v-BERT 2.0) because the released weights are frozen; what is trained is a residual network between its output and the vocoder.
- CPU repair takes longer than GPU repair; the time estimate shown is for GPU use. On Windows ARM64, there is no need to delete the partially installed `env`; the dedicated environment is reused after setup completes. Its installation does not require changing the Windows long-path setting.
- Scope of verification: the 32-sample periodic distortion was verified on one recording made with a Shure MoveMic (captured in MOTIV Video). Other distortion is not detected apart from clipping and dropouts. On Windows ARM64, x64 CPU setup and native CUDA 13.4 model preparation were verified, as were GPU repair and remuxing of a short real-recording excerpt (adaptation disabled). Full-length repair and adaptation on ARM64, and macOS, remain untested.
- Matching the left/right level was verified on a 67-minute two-person recording in which one microphone's voice was about 15 dB quieter. Detection took about 16 seconds and correction about 40 seconds. Afterwards the two speakers' average voice levels were about 1 dB apart, the other speaker's voice picked up by the raised microphone was about 4 dB lower, the louder voice was unchanged, and peaks were lowered during 0.2% of the time.
- Scope of verification for clarity: measured on synthetic Japanese speech with added noise. Fan and hum (SNR 5 dB): SI-SDR 5.0→15.4 dB, ESTOI 0.77→0.93; babble (5 dB): 5.0→12.4 dB, 0.71→0.91; reverberation (RT60 0.6 s): SI-SDR 8.9→10.2 dB. Clean speech is left almost unchanged. For telephone-band speech (up to about 3.9 kHz), denoising alone widened the log-spectral distance over 4–12 kHz to 35.3 dB (the high band disappears); with the band restored it was 6.9 dB, and all three blocks were accepted at STOI 0.83–0.85. On a CPU (Core i7-13800H) it took about 1.5–1.9× the recording length per channel. A separate 60-minute synthetic clip took about 4 min 42 s on the second run on an RTX 4060 Laptop GPU (one channel, no band restoration). Band restoration takes more time and GPU memory. Listening tests (MOS) on real recordings have not been performed.
- Tests are in `AudioHealthTests` (damage detection, left/right level difference, working copies, the clarity's working copy and result parsing, GPU/CPU selection) and `audio-repair/tests` (device selection, timing correction, and the clarity's windows, filters and band-restoration gate).
---

