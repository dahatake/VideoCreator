# Documentation verification and maintenance

<!-- language-nav -->
[日本語](../verification.md) | [English](verification.md) | [한국어](../ko/verification.md) | [简体中文](../zh-CN/verification.md)
<!-- /language-nav -->

[Start](start.md) / [Guide index](README.md) / [Detailed overview](overview.md) / [For engineers](technical-reference.md)

[App README](start.md) / [Guide index](README.md) / [Technical reference](technical-reference.md) / [Documentation brief](documentation-brief.md)

## Four-language documentation migration checks (2026-11-17)

The employee entry is simplified; the [detailed overview](overview.md) preserves the original README detail. Translations and diagrams now live under `users-guide/en`, `users-guide/ko`, and `users-guide/zh-CN`. Run from the repository root:

```powershell
node scripts\verify-localized-docs.mjs
```

The 2026-11-17 verification record covered **14 sources × 4 languages = 56 Markdown files, 35 SVG figures**. [verify-localized-docs.mjs](../../scripts/verify-localized-docs.mjs) checks new/untracked inventory, translation structure/requirement IDs, local links/anchors, and same-document four-language switching, reporting actual counts. The bundled [validate.mjs](../tools/validate.mjs) checks every SVG (screens and diagrams) for syntax, embedded PNGs, the presence of a title and description, and text overflow (it also runs the translation checks).

```powershell
node users-guide\tools\validate.mjs
```

Separate UI checks in this change passed 835 resources × four languages, 29 LocalizationTests, and four-language browser workflows (all P1–P11, P11 scenes, shared BGM, file selection and keyboard use). App language is distinct from native OS/browser dialog language. No new cloud requests were made. Documentation checks do not remeasure Speech accuracy or final-video quality.

## Primary sources and verification scope

This guide was updated on 2026-12-05 by launching and operating the app from the working tree and comparing it with the implementation, settings, and tests. It is not a specification guarantee for a particular release tag. For labels, defaults, and display conditions, [app.js](../../src/VideoCreator.App/wwwroot/js/app.js) and the live screen took priority; for whether processing works, actual run results took priority.

| Subject | Verification |
|---|---|
| Startup/preparation | [run.cmd](../../run.cmd), [setup.ps1](../../scripts/setup.ps1), [AppOptions](../../src/VideoCreator.App/AppOptions.cs) |
| Screens/input/operations | [app.js](../../src/VideoCreator.App/wwwroot/js/app.js), real browser |
| API/approval/conditions | [Api.cs](../../src/VideoCreator.App/Api.cs), [JobQueue](../../src/VideoCreator.App/JobQueue.cs), [HTTP examples](../../src/VideoCreator.App/exports.http) |
| Models/processing/output | [Models](../../src/VideoCreator.Core/Models/Models.cs), [PipelineRunner](../../src/VideoCreator.Core/Pipeline/PipelineRunner.cs), Renderer, QaEngine |
| Azure prerequisites | Microsoft Learn [Fast Transcription](https://learn.microsoft.com/en-us/azure/ai-services/speech-service/fast-transcription-create), implementation connection/authentication code |
| Screen SVGs | Captured by operating the real app in Edge; the PNG and numbered red frames are stored in the SVG ([capture.mjs](../tools/capture.mjs)). Distinguished from schematics |
| Documentation/diagram consistency | Automated local links, heading anchors, XML, embedded images, text bounds, browser rendering |

### Execution checks performed

- Built Release to an **independent artifacts output** so a running app's output is not locked (zero warnings/errors).
- For each of the four display languages (Japanese, English, Korean, Simplified Chinese), created synthetic assets with [seed.cs](../tools/seed.cs) in a new empty directory, launched with a dedicated DataDir/ProjectsDir/port and no LLM, and ran [capture.mjs](../tools/capture.mjs). All four languages passed.
- In each language, operated the real UI through rights confirmation → P4 candidate generation → review → final export, and confirmed that all final hard QA items passed.
- Confirmed that the eight keys `mp4` / `srt` / `ass` / `editplan` / `metadata` / `thumb1` / `thumb2` / `thumb3` are retrievable through the APIs.
- Confirmed in all four languages that **generating with Series on and no AI connection stops with `E-TELOP-SUMMARY` because chapter headings cannot be written**. Each document now states that series requires an AI connection (the earlier record of “series candidates generated without an LLM” does not reproduce with the current behavior).
- Confirmed zero browser page errors.
- Compared the on-screen text with the documents and fixed differences (for example, where “Today's topics” and “Scene descriptions” are set, where opening a project resumes, multi-selection of patterns, the short-video field, the layout of the export-finished screen, and “Generate other candidates” on the candidates screen). The in-app help for scene descriptions could be read as showing them on the opening/closing; it was corrected to match the implementation (not shown).

**Not performed:** sending footage to real Azure/Copilot, series generation and candidate content with AI connected, real-speech recognition accuracy, generation of every pattern, every OS dialog/storage move/deletion, social posting, independent novice usability testing. These feature explanations use source/existing tests, distinct from this execution evidence.

Passing loudness QA on synthetic data does not prove speech/content correspondence. Check your first real authorized source yourself.

## Export-artifact UI regression (added 2026-11-11)

- [ExportArtifactTests](../../tests/VideoCreator.Tests/ExportArtifactTests.cs): real API checks for absolute paths, missing files/formats, saved posting text, 65,536-character previews, full retrieval, video Range, edit invalidation.
- [verify-export-artifacts.mjs](../../ui/verify-export-artifacts.mjs): Edge playback/seeking of actual synthetic H.264, per-video paths/copy targets, original download names, read-only posting text, image/text previews, automatic completion display, failures/retry, narrow screen, navigation races. APIs are fixtures; clipboard uses a test implementation without overwriting user contents. No actual Explorer launch/social posting.
- [verify-multi-export.mjs](../../ui/verify-multi-export.mjs): approval/batch-export regression.

Launch an isolated app, verify health, then run (match the port):

```powershell
dotnet test --project tests\VideoCreator.Tests --filter-class VideoCreator.Tests.ExportArtifactTests VideoCreator.Tests.ApprovalExportTests VideoCreator.Tests.PostCopyTests
node ui\verify-export-artifacts.mjs http://127.0.0.1:18788
node ui\verify-multi-export.mjs http://127.0.0.1:18788
```

## Recreating screenshots

The three scripts in [users-guide/tools](../tools) recreate the guide's screen figures at any time. The figure numbers correspond to the tables in [screens](screens.md), so update figures and tables together when the UI changes.

| Script | Role |
|---|---|
| [seed.cs](../tools/seed.cs) | Creates a 260-second synthetic video (test pattern + sine tone), the “guide-demo” project, and a transcript cache in an empty directory |
| [capture.mjs](../tools/capture.mjs) | Generates candidates in the dedicated instance, captures the first preview while others are still generating, then opens Review & edit. Writes numbered, red-framed SVGs and checks final QA, eight output keys, and the stop without AI for series before printing `PASS` |
| [validate.mjs](../tools/validate.mjs) | Checks SVG syntax, embedded PNGs, title/description, no external references or scripts, text overflow, rendering in Edge, and the structure of translated documents |

### 1. Prerequisites

.NET SDK 10, FFmpeg/fonts/models, Node.js, installed OS Microsoft Edge. End users need no Node.js; **developers recreating screens do**. Use existing Playwright dependency in [ui/package.json](../../ui/package.json); run `npm ci` in `ui` if absent. No extra browser download.

Run PowerShell from repository root; replace example paths with your workspace paths.

### 2. Prepare isolated fixtures

[seed.cs](../tools/seed.cs) rejects folders with existing data. Use a new empty directory for each language (capturing creates candidates and exports, so reusing data changes the screens).

```powershell
dotnet run --file users-guide\tools\seed.cs -- C:\Temp\VideoCreatorGuideCapture
```

It creates a 260-second test-pattern/sine-wave video, project/asset DB records, and [talk_transcript.json](../../tests/VideoCreator.Tests/Fixtures/talk_transcript.json) repeated twice with a 130-second offset as the transcript cache. Subtitles are **not recognition of the sine wave**. The first 130-second fixture could not satisfy two minimum-length parts after silence removal, so it was extended.

If the ASR cache scheme, dictionary, or ASR Name changes, update the cache key in seed.cs accordingly. Do not reuse verification endpoints in production.

### 3. Start on a dedicated port

First build to an independent output inside the repository so it does not conflict with a running app (FFmpeg and fonts are found from the repository's `tools`, so the output must be inside the repository).

```powershell
dotnet build src\VideoCreator.App -c Release --artifacts-path .tmp-guide\build
```

Then run the following in a fresh PowerShell without real-use overrides such as extra Dictionary variables; never point at a running app's or real project's DataDir. Because the app starts directly from the build output, also set `ASPNETCORE_ENVIRONMENT=Development` so static files (wwwroot) resolve. Start it from `src\VideoCreator.App` so the settings capture reads the connection settings in `appsettings.json` (started from the repository root, they are not loaded and the settings capture fails).

```powershell
$env:VideoCreator__DataDir = 'C:\Temp\VideoCreatorGuideCapture\data'
$env:VideoCreator__ProjectsDir = 'C:\Temp\VideoCreatorGuideCapture\projects'
$env:VideoCreator__Port = '18765'
$env:VideoCreator__AllowPortFallback = 'false'
$env:VideoCreator__OpenBrowser = 'false'
$env:VideoCreator__LocalOnly = 'true'
$env:VideoCreator__Asr__Provider = 'azure'
$env:VideoCreator__Asr__Endpoint = 'http://127.0.0.1:1/'
$env:VideoCreator__Asr__Model = 'standard'
$env:ASPNETCORE_ENVIRONMENT = 'Development'
Set-Location src\VideoCreator.App
..\..\.tmp-guide\build\bin\VideoCreator.App\release\VideoCreator.App.exe
```

Choose another port if busy and update all URLs. LLM disabled; ASR reads fixtures. Even a cache mismatch fails at unused loopback rather than an external service.

### 4. Capture and validate

After launch, capture in another terminal with the language specified. Japanese goes to `users-guide/images`; other languages go to `users-guide/<language>/images`. Each language takes a few minutes.

```powershell
node users-guide\tools\capture.mjs http://127.0.0.1:18765 --lang en
node users-guide\tools\validate.mjs
node scripts\verify-localized-docs.mjs
git diff --check -- README.md users-guide
```

capture.mjs rejects non-loopback URLs and greys out local paths and the approver's account name. Success ends with `PASS (en): …`. To switch languages, stop the app and start again from seed with a new empty directory. After capturing, press Ctrl+C in the launch terminal (the Windows build stays in the notification area; if it does not stop, right-click the VideoCreator icon there and choose "Quit") and delete the dedicated directory and build output.

## Update checklist

1. Changed UI labels/defaults/conditions: update [screens](screens.md) and captures.
2. Changed settings/API records/errors/states: update [configuration/API](configuration-api.md) and examples.
3. Changed outputs/QA/cache/timelines: update [technical reference](technical-reference.md), seed/capture.
4. Changed first-use permissions/costs/destinations: update [quickstart](quickstart.md), [README](overview.md).
5. Mechanically validate SVGs and visually inspect primary diagrams. Link validation proves neither external availability nor explanation truth.
6. Ask an independent nondeveloper first-time user to export using only the guide; record confusing fields/failures. This third-party evaluation has not been performed.
---

