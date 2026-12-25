# VideoCreator

<!-- language-nav -->
[日本語](../overview.md) | [English](overview.md) | [한국어](../ko/overview.md) | [简体中文](../zh-CN/overview.md)
<!-- /language-nav -->

[Start](start.md) / [Guide index](README.md) / [Detailed overview](overview.md) / [For engineers](technical-reference.md)

A local web app that automatically finds highlights and produces **vertical shorts (1080×1920)** with subtitles and emphasis captions: choose a long video, then **choose an editing pattern**. (“Output orientation” matches the input by default, so landscape sources produce landscape 1920×1080; you can also force Portrait 9:16.)

## Documentation

Choose a language to open its complete document map. The map groups the user guide, project requirements and implementation records, research, and the Cowork prompt.

Screenshots use the corresponding interface language. The sample video's subtitles and posting text remain in Japanese because that is the sample's video language.

| Language | Documentation entry |
|---|---|
| 日本語 | [Japanese README](../overview.md) |
| English | [English README](overview.md) (this page) |
| 简体中文 | [Simplified Chinese documentation](../zh-CN/overview.md) |
| 한국어 | [Korean documentation](../ko/overview.md) |

## First-time users: preparation → operation → deliverables

**Create subtitled videos from footage you have permission to use, and review them before posting.** Selecting footage does not publish it. Compare and revise candidates, export the files, and post them yourself.

| What you need | What you do in the app | What you get |
|---|---|---|
| Windows 10/11 (x64 / ARM64), Internet, storage | Install prerequisites and launch with `run.cmd` | A local web app in your PC's browser |
| An authorized MP4 / MOV / MKV / WebM (10 seconds–3 hours); speech if you need subtitles | Create a project, add assets, confirm rights | Source analysis and timestamped transcription |
| **Your own** Azure Speech-compatible resource, endpoint, and permissions; a Microsoft Foundry deployment or signed-in Copilot CLI for AI selection | Choose a pattern, check costs and destinations, generate | Up to three short candidates and low-resolution previews (sometimes fewer than three) |
| Time to review | Check subtitles, sound, framing; revise and export | MP4 (portrait 1080×1920 / landscape 1920×1080, H.264/AAC), SRT, ASS, edit-plan JSON, three thumbnails, proposed posting metadata |

![From preparation to deliverables](images/overview.svg)

Start with **one video + P4 “Clip (long video → 30 seconds)” + Standard narrowing**. Series mode divides the whole source into installments rather than selecting highlights (it requires an AI connection—Microsoft Foundry or GitHub Copilot—because AI writes chapter headings). Try BGM, multiple cameras, opening clips, and transitions after successfully exporting your first video.

> **Important:** Although this is a local web app, it normally sends audio to Azure Speech for subtitles. “Do not use LLM” / “No-LLM mode” does not mean completely offline. Rights checkboxes and automatic QA do not guarantee actual authorization, faithful content, or compliance with posting-platform rules. Example endpoints belong to the distributor: replace them with your own. Setup does not create Azure resources or rewrite endpoints by default (only `run.cmd --provision-azure` creates resources with azd and supplies their endpoints through environment variables; `appsettings.json` is never rewritten).

### Display language and video language

The **UI display language and project video language are independent**. Choose the video language on the project screen. Supported video languages are Japanese (`ja-JP`), English (`en-US`), Simplified Chinese (`zh-CN`), and Korean (`ko-KR`). The Project field is `language`; the API's snake_case representation is also `language`. Changing the interface language does not change a project's video language. The browser stores UI language separately. Existing edit plans preserve their original language; generate new candidates after changing project language. Chinese/Korean rendering requires the matching fonts downloaded by `scripts/get-tools.ps1`, and explicitly fails if they are missing.

### Documentation map

Use the guide index for a goal-based reading path, or browse the complete hierarchy here:

- **User guide** — [Guide index](README.md)
  - [Quickstart](quickstart.md)
  - [Screens and components](screens.md)
  - [Troubleshooting and QA](troubleshooting.md)
  - [Configuration and API reference](configuration-api.md)
  - [Technical reference](technical-reference.md)
  - [Verification and screenshot regeneration](verification.md)
  - [Documentation brief](documentation-brief.md)
- **Project documentation**
  - [Product requirements (PRD)](docs/PRD.md)
  - [Implementation and verification history](docs/IMPLEMENTATION.md)
  - [Analytics and research report](docs/VideoCreator-AnalyticsReport.md)
- **Cowork**
  - [VideoCreator prompt](work/VideoCreator-Prompt.md)

![Candidate comparison screen (real app with synthetic footage and a test transcript)](images/screen-candidates.svg)

Screenshots embed actual app captures in SVG. Their subtitles are test data, not recognition results for the synthetic footage/audio. Displayed costs are calculated estimates, not charges incurred in this verification.

- Requirements: [docs/PRD.md](docs/PRD.md) / research: [docs/VideoCreator-AnalyticsReport.md](docs/VideoCreator-AnalyticsReport.md)
- Implementation and verification history: [docs/IMPLEMENTATION.md](docs/IMPLEMENTATION.md)

## Main features

**Caption colors by speaker**: When multiple speakers can be identified, preview and exported videos and ASS captions use a distinct text color for each speaker. If transcription cannot tell the speakers apart, the app can also use level differences in a two-channel recording with a separate microphone on each side. Single-speaker and unidentified speech stays white. SRT remains uncolored. Regenerate existing candidates to update their previews.

| | |
|---|---|
| Assets | Drag/drop or full path; ffprobe validation (VFR, rotation, missing audio); mandatory rights confirmation |
| Transcription | Azure AI Speech **Fast Transcription** (word timestamps, diarization, phrase lists; keyless authentication by default, API key optional) |
| Selection | Microsoft Foundry (**Structured Outputs**) or **GitHub Copilot (SDK invokes the CLI installed on the OS)**. Long sources are signal-filtered, split, and reranked. Falls back to audio excitement when selection fails |
| Editing | Sentence-boundary snapping, duration adjustment, cold opens (highlight teasers), silence jump cuts + punch-ins, 9:16 blurred backgrounds |
| Captions | Japanese line-breaking rules (no initial particles/small kana, balanced two-way splits), emphasis, hooks, headings, automatic shrinking to prevent overflow |
| Quality | Automatic QA (PRD §13): duration, resolution, **−14 LUFS / −1 dBTP**, **measured caption safe areas**, speech truncation, **caption factuality**, rights. Hard violations block export |
| Output | MP4 (H.264/AAC), SRT, edit-plan JSON, ASS, three thumbnails, proposed posting metadata |
| Series | **Requires an AI connection** (AI writes chapter headings; without it generation stops with `E-TELOP-SUMMARY`). Specify **2–20 parts or a duration per part (e.g. 15 minutes)**; immediately see an estimated part length (after estimated silence removal when a transcript exists). The whole source receives the same subtitles, emphasis, jump cuts, vertical framing, and QA, divided into **first/last parts (a middle part for three; episode n for four or more)**. Boundaries follow **topics**, not the clock: AI chapters, lexical/semantic embedding changes, and topic-transition expressions. **Topic boundaries are the primary candidates; modest duration imbalance is preferable to breaking a topic.** Only insufficient boundaries trigger a warning and length-first fallback. Dynamic programming combines topic and **discourse boundaries** (complete preceding sentences, whether the next sentence depends on the previous one—“so,” “because,” etc.—laughter endings, fades/cuts), to produce the requested count and balanced lengths. Avoids unfinished speech (“…but,” “this is a little…”); pauses recover sentence endings missing punctuation. Warns about within-topic splits and incomplete endings; see [implementation §§14–15](docs/IMPLEMENTATION.md). Each part contains “highlight teaser → recap → main content with chapter headings → continuation notice and next-part teaser.” Metadata includes YouTube-eligible chapters and series-link placeholders (no #Shorts for videos longer than three minutes) |
| Opening / closing | Register a folder of channel **opening/closing videos** under “3. Edit settings.” Filenames containing Opening / Closing identify roles; matching 9:16 or 16:9 variants are selected automatically. Rights confirmation is mandatory. The opening follows the highlight teaser; the closing comes last. Volume is matched to the main video, then the whole output is normalized to −14 LUFS. **Clips smaller than the output (1080×1920) are enhanced once during registration**: lanczos enlargement plus only contour details from Real-ESRGAN AI super-resolution. VMAF/XPSNR measured on that same clip must show better source fidelity than lanczos before enhancement is used. Runs in the background; approximately 1–2 minutes per clip on GPU |
| Reaction freeze cards | After a P3 AI reaction or at a topic transition, insert a **2–3 second (default 2.5 s) card that pauses footage and source audio**. On standard transition cards, a registered image (or background panel) fills the screen; text pops in, card-specific BGM plays, then the video resumes. AI derives **the audience's reaction** (“Come on!”, “Awesome!”, sympathy/praise/reactions) from adjacent scenes; fixed phrases are used without AI. Choose Automatic (recommended; default), overlay reaction captions (no freeze), or Cards. Auto freezes only after completed utterances with a pause; ongoing exchanges, proximity to another card, or total freeze time above 10% use overlays instead. Notes explain the choice. AI text blocks export until approved. Review lets you edit, approve, or individually disable text. Subtitles, sound effects, and chapters shift automatically by inserted durations; normal subtitles do not appear over cards. **P3** follows measurements of reference variety videos: its cards are a silent pause (off-white with dark static text, no BGM or effect, at most one scene-change card per video), and the text is the editor's calm comment without 「！」 (ending in 「。」). Cards with images show them uncropped and keep white-outlined text outside the picture (below in landscape, above in portrait). Overlays appear in a red box at the lower right 0.6 s after the line (or on the cut right after it) for 2.4 s ([implementation and verification](docs/IMPLEMENTATION.md)) |
| Automatic multi-asset synchronization | Synchronize cameras/screen recordings of the same scene from **audio with subframe precision**. Searches the entire recording despite start times minutes apart, handles audio tracks starting later than video, and measures/corrects **clock drift (ppm)** in long recordings. Accepts only agreement across multiple windows; shows offset (ms), drift, matching-window count. Assets without audio use capture timestamps and show warnings |
| Screen explanation (P10) | Automatically distinguishes **PC screen recording + presenter camera** using low motion and face presence, with reasoning displayed. During screen activity or screen-referencing speech (“here,” “click”), uses **screen + circular presenter inset** (two people on the presenter camera get one inset each, top-left and top-right, as on a TV show; three people seated apart get one each, top-left, top-centre and top-right); during idle screens, switches to **full-screen presenter**. Vertical output **automatically zooms/pans to the active area** for readable text, positions the inset away from active/text-dense areas, and keeps captions off the screen ([implementation and verification](docs/IMPLEMENTATION.md)) |

All **P1–P14 editing patterns** are available, including BGM/SFX, reaction/onomatopoeia captions, face-following vertical framing, multicamera switching, screen + inset, presenter + slide PiP, beat synchronization, and fast-forward; besides P12 “ショート動画（縦 9:16）” (short video, vertical), P13 “ニュース（キャスター＋資料）” (news: anchor + materials) and P14 “デモ動画（ライブデモの解説）” (demo video: live-demo walkthrough) target landscape 16:9 ([presets](../../presets)). Long-source narrowing (Economy / Standard / Full text) is selectable in the UI. See [P11 details](docs/IMPLEMENTATION.md) for scene approval, original-slide replacement and layout limits.

In “2. Choose a pattern”, select multiple patterns to create candidates for each in one action. They run sequentially, with separate progress and results. The displayed cost is an estimate for one pattern, not the total for multiple selections.

Use **“Choose folder…”** for opening/closing registration: the standard .NET `FolderBrowserDialog` has Explorer-style address bar, search, Quick Access, and remembers the previous folder. Confirm rights after selection, then click Register. Manual full-path entry remains available; Cancel leaves input unchanged.

Without a card image, choose **Create / Do not create** under **“Create transition images from video”** per project (default Do not create; existing projects with images default Create). Create extracts 2–6 representative frames (default four) from rights-confirmed sources or **registered opening/closing clips** (vertical/horizontal variants). Registration's rights confirmation authorizes those clips; arbitrary unregistered files cannot be supplied. Unregistering a clip disables images derived from it. Do not create retains existing images but excludes them from subsequently generated candidates (transitions become text cards). Visual change, brightness, and time distribution reject black/white/similar frames; nearly static footage can yield fewer images. This does not guarantee semantic highlights. Review images and source times on screen. PNGs stay in project `scene-cards`; no external AI receives them. Registered shared images and previously created images are not overwritten. Extraction enables transitions and cycles images through **subsequently generated/regenerated candidates**. Shared registered card images take precedence. Text-card and AI-text approval flows remain unchanged; revoking source rights also blocks image-based exports.

During “Generate,” export, and “Update preview,” bars show **overall progress** and **the running subtask's progress**. Proxy creation, shot detection, preview composition, and export measure FFmpeg `-progress` (output time / output duration); overall progress never moves backward. Transcription/AI selection use an indeterminate animated bar rather than invented percentages. Measured subtasks also estimate remaining time from elapsed time. Preview-refresh progress is available at `GET /api/editplans/{id}/preview/progress` ([progress.http](../../src/VideoCreator.App/progress.http)).

**You do not have to wait for all candidates.** When the early preview appears in Generate, open Review & edit. Remaining previews are generated in the background.

Select **Approve this content** for each candidate, then export one or several approved selections with **Export approved videos**. Approval records a SHA-256 fingerprint of the edit plan, approver, and time. Edits require reapproval; hard-QA failures block approval. Batch export checks every selection first. If any is unapproved, modified, exporting, or failing, none starts and the reasons are shown.

Exports are queued by rank (part order for series), but up to two can run at once by default and may finish in a different order. Exports use the approved snapshot. The screen shows progress, finished-video links, or failure reasons. Use **Running jobs** to pause, resume, or cancel. Resuming starts that export again; partial files are not shown. You can also export one video from its review screen ([exports.http](../../src/VideoCreator.App/exports.http)). In **Deliverables**, open each finished video, subtitles, thumbnails, and posting text without waiting for the rest. That screen does not start exports.

In **Settings → Project storage**, type a folder or select it with the OS “Choose folder…” dialog, then explicitly choose **Move everything / Do not move** (no default). “Review details” lists projects, other files, total size, same-drive status, free space, and problems before applying. Same-drive moves rename directories; cross-drive moves copy, verify file counts/sizes, then remove originals. Stored absolute paths to moved assets are rewritten in one transaction; historical FFmpeg command records stay unchanged. Name collisions, insufficient space, nested/self/project-folder destinations, or generation/export in progress prevent any move. A locked item stops the process and lists moved and retained items. After interruption, startup automatically recovers from data-folder `projects-move.json`. With Do not move, deleting a project still recycles its original folder ([projects-dir.http](../../src/VideoCreator.App/projects-dir.http)). Each project folder also keeps its state as `.videocreator\state.json` and small analysis results such as transcripts under `.videocreator\cache`, written automatically a few seconds after a change (paths inside the folder are stored relative). Copy the projects folder to another computer and set it there under Settings → Project storage; projects not yet registered on that device are restored at startup. Use **Scan projects folder** to review snapshots and add a missing project. If the project already exists on this device, choose **Merge** or **Overwrite** explicitly: merge keeps this device's value for matching record IDs and adds folder-only records; overwrite asks for confirmation and atomically replaces only that project's registered data. Neither option deletes media files or unrelated projects. When a shared snapshot has changed, automatic saving waits for your choice instead of overwriting it. Running jobs, app-wide BGM, opening/closing videos, and settings or connections are not included. Source videos outside the folder are listed as not found after loading—copy them to the same place or add them again.

To use one projects folder across devices, set a synced folder such as OneDrive as the projects folder on each device. Close the app on the previous device and wait for sync to finish before opening it on the next; avoid editing on both devices at once. Changes to an existing project are not automatically applied to another device; review the snapshot and choose merge or overwrite.

Name-conflict note: instead of canceling the entire move, only the folder or file with the duplicate name is left in its original location without being overwritten. Other items move and the new projects-folder setting is applied; the result lists items left behind and why.

File selection/drag-and-drop in “1. Choose assets” supports large MOVs above 128 MiB without an app-specific asset request limit. Incoming data buffers in `ASPNETCORE_TEMP` (OS temporary folder if unset), then copies to project `assets`; both locations need the source size in free space. On one drive allow roughly twice the source size. **Full-path input avoids this copy** by referencing the original. Other API request limits are unchanged.

Both single and batch exports use the output file name format saved in Settings. The default includes the project name and a brief video overview. See the [quickstart](quickstart.md) for instructions.

## Requirements

- Windows 10/11 (x64 / ARM64) and Internet. **`run.cmd` installs the other software automatically** (below).
- Azure (required for transcription/subtitles; AI selection optional): one Microsoft Foundry (Azure AI Services) resource and the `Cognitive Services Speech User` role for the user. AI selection additionally needs a compatible model deployment and the `Cognitive Services OpenAI User` role. Keyless authentication (the default) uses an Azure CLI or equivalent sign-in; Settings also offers API key authentication (keys are encrypted with DPAPI on Windows and cannot be stored on other OSes). See the [quickstart](quickstart.md#2-install-3-steps) and [Azure access](azure-access.md).
- For GitHub Copilot: signed-in GitHub Copilot CLI (install with `run.cmd --setup --with-copilot`).

## Setup and launch

**Easy launch (Windows):** double-click root `run.cmd` (or run `.\run.cmd` in a terminal).

1. First run installs/configures missing prerequisites; later runs perform quick checks.
2. Every launch builds current sources, starts the app, then opens <http://127.0.0.1:8765/> in the **installed/configured Windows default browser** (or the configured-port URL; if 8765 is in use, another free port is used and opened). If the app from the same location is already running, its page opens without rebuilding. `run.cmd` explicitly enables browser launch; it installs no browser and creates no profiles. Failure to open shows a warning/URL. Build failure, `--check`, and `--no-start` launch neither app nor browser.
3. The app stays in the notification area (right end of the taskbar) and keeps working after you close the browser or the `run.cmd` window. To stop it, right-click the VideoCreator icon in the notification area and choose [Quit].

**Install (Windows):** run `.\install.ps1` in the repository root to install the required tools, build Release, and create a Start Menu shortcut to the current checkout. It is safe to re-run. Use `.\install.ps1 -SkipAzure` to skip the Azure checks, `.\install.ps1 -NonInteractive` to suppress prompts, and `.\install.ps1 -WithAudioRepair` to also prepare the audio-repair environment. This sets up the source edition; it does not copy the repository elsewhere or change the default data/project folders.

First-run [scripts/setup.ps1](../../scripts/setup.ps1) runs under built-in Windows PowerShell 5.1; no prior installation is needed. Reruns skip installed components.

| Component | Method |
|---|---|
| .NET SDK 10 satisfying `global.json` | winget; without winget, official `dotnet-install.ps1` installs per user without administrator access |
| FFmpeg, fonts (M PLUS 1p for Japanese, Noto Sans CJK SC/KR for Chinese/Korean), face detector, enhancement model | [scripts/get-tools.ps1](../../scripts/get-tools.ps1) downloads to `tools/`; model hashes verified |
| Azure CLI | winget, or official MSI with administrator prompt |
| Azure sign-in | Opens `az login` if not signed in |
| Azure connectivity | **Minimal requests with real tokens** to configured Speech/OpenAI (one-second silent transcription, short response); checks HTTP responses. For 403 (missing roles), displays assignment command and assigns to the user on consent |
| GitHub Copilot CLI | Optional; installed only with `--with-copilot` |
| Azure resource creation | Optional; only with `--provision-azure`. Installs the Azure Developer CLI (azd) with winget and runs `azd provision` to create resource group `rg-<env>`, an AI Services account, chat/embedding deployments and your Speech/OpenAI roles. Endpoints are written as `VideoCreator__…` environment variables in `tools\setup-env.cmd`; `appsettings.json` is not modified |

Results show `OK` / `INSTALLED` / `SKIP` / `WARN` / `FAIL`. Any `FAIL` prevents launch. Azure connectivity/sign-in issues are `WARN`: the app starts, but subtitles will not work (failing to install the Azure CLI is `FAIL`).

| Command | Behavior |
|---|---|
| `run.cmd` | Initial setup or later quick checks, then always build and launch |
| `run.cmd --check` | Inspect without changing anything (includes Azure connectivity) |
| `run.cmd --setup` | Repeat setup then launch (after role assignments or PC changes) |
| `--with-copilot` / `--with-audio-repair` / `--assign-roles` / `--skip-azure` / `--non-interactive` / `--no-start` | Install Copilot CLI / prepare audio repair in advance / assign missing roles without confirmation / skip Azure / no prompts or sign-in windows / setup only |
| `--provision-azure` [`--azure-location <region>`] [`--azure-env <name>`] | Create Azure resources with azd before launch (default region `southeastasia`, environment name `videocreator`) |

The app uses `DefaultAzureCredential`. A different Visual Studio account may take precedence; set `AZURE_TOKEN_CREDENTIALS=AzureCliCredential` to force Azure CLI credentials.

**Manual launch**

```powershell
powershell -ExecutionPolicy Bypass -File scripts/setup.ps1   # First run only; -CheckOnly just checks
dotnet run --project src/VideoCreator.App -c Release
# → Opens http://127.0.0.1:8765/ in your browser
```

Started with `dotnet run`, the log shows in that terminal, and pressing Ctrl+C or closing the terminal stops the app. Starting the exe with `--console` opens a console that shows the log (close it or press Ctrl+C to stop). However the app is started, the log is also saved in `logs` in the data folder (7 days).

### App launch options

| Option | Behavior |
|---|---|
| `--background` | Starts in the notification area without opening a browser; used for sign-in startup and restart after updates |
| `--console` | Opens a console for logs. Closing it or pressing Ctrl+C also stops the app |
| `--prepare-audio` | Prepares the audio-repair runtime and exits. Stop any app instance using the same data folder first |

Configure the `VideoCreator` section of `src/VideoCreator.App/appsettings.json`.

| Key | Default | Description |
|---|---|---|
| `Asr:Provider` / `Model` | `azure` / `MAI-Transcribe-2.5` | Captions use Speech on the same Microsoft Foundry resource as `Llm:Endpoint` |
| `Llm:Provider` | `azure-openai` | `azure-openai` / `copilot` / `none` (also selectable in Settings) |
| `Llm:Endpoint` / `Deployment` | — / `gpt-chat-latest` | `https://<resource>.cognitiveservices.azure.com/openai/v1` |
| `Llm:SingleCallCharBudget` | 12000 | Longer transcripts are signal-filtered and split (NFR-COST-03); increase for quality |
| `LocalOnly` | false | true disables AI (LLM) selection; subtitles still use Azure AI Speech |
| `DataDir` / `ProjectsDir` | `%LOCALAPPDATA%\VideoCreator` / `Videos\VideoCreator` | Database/cache / projects and exports (`ProjectsDir` is editable in Settings; the UI value takes precedence) |
| `Dictionary` | [] | Proper nouns for transcription phrase lists and caption factuality checks |

## Single executable (Windows / macOS)

The packaged edition runs without an installer or a separate .NET SDK, FFmpeg or Node.js. It bundles the runtime, UI, presets, FFmpeg/ffprobe, fonts and face/upscaling models.

| File | Platform |
|---|---|
| `VideoCreator.exe` | Windows 10/11 x64 |
| `VideoCreator-<version>-win-arm64.exe` | Windows 11 ARM64 |
| `VideoCreator-<version>-osx-arm64.tar.gz` | Apple Silicon macOS; Intel Mac is unsupported because ONNX Runtime has no Intel macOS package |

### Employee / administrator setup

1. Install Azure CLI and sign in (Windows: `winget install -e --id Microsoft.AzureCLI`, then reopen the terminal and run `az login`; macOS: `brew install azure-cli` → `az login`).
   The required roles are the same as in [Requirements](#requirements). Azure CLI is not needed if you use API key authentication. Copilot selection additionally needs a signed-in Copilot CLI.
2. Download the one file for your OS / CPU from [Releases](https://github.com/dahatake/VideoCreator/releases/latest).
3. On Windows, double-click the exe (if SmartScreen appears, choose [More info] → [Run anyway]). The default browser opens <http://127.0.0.1:8765/> (another free port is used if 8765 is busy). The app stays in the notification area and keeps generating and exporting after you close the browser. To stop it, right-click the notification-area icon and choose [Quit] (you are asked first while work is running). Starting at sign-in can be chosen in **Settings** → “Background running and start at sign-in” (off by default).
4. In the app, open **Settings → AI connections**, select your Microsoft Foundry resource (**Choose from Azure**) and choose **Test and save**. The connection is saved to `%LOCALAPPDATA%\VideoCreator\ai-settings.json` and takes priority over `appsettings.json`.
   To distribute a settings file instead, place `appsettings.json` in the same folder as the executable and set `VideoCreator:Llm:Endpoint` / `Llm:Deployment` (or set `Llm:Provider` to `copilot` / `none`). Captions use Speech on the same resource.

The packaged edition needs no setup script ([scripts/setup.ps1](../../scripts/setup.ps1) installs the .NET SDK, FFmpeg and other tools and builds the source edition; the packaged edition bundles them). Before you connect, Settings shows “Microsoft Foundry is not connected yet” (older releases, tag v1.2.2 and earlier: “Run scripts/setup.ps1.”); step 4 resolves either message. Starting the app again while it is running does not start a second copy; it opens the running app's page instead (so that two apps never use the same `DataDir`).

On macOS, launch from Terminal so `az` is found on PATH:

```sh
tar -xzf VideoCreator-<version>-osx-arm64.tar.gz
./VideoCreator
```

The macOS build is ad-hoc signed, not notarized. If a browser download is blocked, use System Settings → Privacy & Security, or `xattr -d com.apple.quarantine VideoCreator` after verifying the file. `gh release download` / `curl` downloads generally avoid this quarantine. Windows builds are unsigned and may trigger SmartScreen; follow IT policy rather than bypassing company controls.

Settings precedence, lowest to highest: bundled defaults → `appsettings.json` **beside the executable** → environment variables such as `VideoCreator__Llm__Endpoint` → command-line arguments such as `--VideoCreator:Llm:Endpoint=https://...`. The startup log's `User settings file:` identifies the loaded file.

One executable does not mean no disk writes. .NET extracts dependencies to `%TEMP%\.net` (macOS: `$TMPDIR/.net`) on first launch, requiring writable space. `DOTNET_BUNDLE_EXTRACT_BASE_DIR` changes this location; never use a directory writable by other users. Database/cache live in `%LOCALAPPDATA%\VideoCreator` (macOS: `~/Library/Application Support/VideoCreator`); projects in Videos/VideoCreator (macOS: `~/Movies/VideoCreator`). Deleted projects go to the Recycle Bin/Trash. Footage, credentials and existing projects are not bundled. Speech and Internet remain necessary: this is not an offline edition.

### Maintainers: build, verify and publish

The [release workflow](../../.github/workflows/release.yml) is manual (`workflow_dispatch`). Each OS builds and copies only its executable to an isolated temporary folder to test startup, UI assets, FFmpeg/libass subtitles, ffprobe/SQLite ingest, adjacent settings and project deletion with a minimal PATH and no cloud calls. Windows x64 also runs all tests sequentially to isolate test-host shutdown and SQLite cleanup from other tests. Only `publish=true` creates a `v<version>` release, uploads binaries, settings and `SHA256SUMS.txt`, and records attestations. Existing tags fail publication; increase `VersionPrefix` first.

```powershell
gh workflow run release.yml
gh workflow run release.yml -f publish=true
gh workflow run release.yml -f publish=true -f version_suffix=rc.1 -f prerelease=true
gh run watch
```

Verify a download with `sha256sum -c SHA256SUMS.txt --ignore-missing` (macOS: `shasum -a 256 -c SHA256SUMS.txt --ignore-missing`) and `gh attestation verify VideoCreator.exe --repo dahatake/VideoCreator`.

Build locally with SDK 10 on the **same OS/CPU as the target** because FFmpeg is architecture-specific. On macOS install PowerShell 7 (`brew install powershell`). Run from the repository root:

```powershell
pwsh scripts\get-tools.ps1
pwsh scripts\publish-single-file.ps1
pwsh scripts\publish-single-file.ps1 -NeutralSettings
pwsh scripts\verify-single-file.ps1 -ExePath artifacts\single-file\win-arm64\VideoCreator.exe -RequireNeutralSettings
```

On Windows, `powershell -ExecutionPolicy Bypass -File` can replace `pwsh`. Default RIDs are `win-x64`, `win-arm64`, `osx-arm64`; artifacts are `artifacts/single-file/<RID>/VideoCreator.exe` on Windows and `artifacts/single-file/osx-arm64/VideoCreator.App` on macOS. Before distribution review [third-party notices](../../THIRD-PARTY-NOTICES.txt), especially GPL FFmpeg corresponding-source obligations. Publishing alone does not satisfy every legal distribution requirement.

## Versioning

Root [Directory.Build.props](../../Directory.Build.props) `VersionPrefix` is the single source for app version, shared by App/Core assemblies and `dotnet build` / `dotnet publish`. Find it in Settings → App version, `GET /api/health` `version`, and startup logs. `informational_version` and UI Build information include the SDK-added Git commit identifier (`+...`) for Git builds, but do not identify uncommitted changes.

Follow Semantic Versioning (`MAJOR.MINOR.PATCH`): breaking changes increase MAJOR, compatible features MINOR, fixes PATCH. `ui/package.json` identifies private UI build tooling, not the app. Preset and stored-data schema versions are independent.

Release steps:

1. Update `VersionPrefix` in `Directory.Build.props`, without duplicate `.csproj` values.
2. Run the tests/build below; inspect Settings and `/api/health`.
3. After committing, tag that commit `v<version>` (e.g. `v1.0.0`). Tags record releases; they do not set versions. Do not retarget published tags.

```powershell
dotnet test --project tests\VideoCreator.Tests --filter-class R*VersionTestsR
dotnet build src\VideoCreator.App -c Release
# Verify a running app's API and Settings in Edge (requires ui dependencies)
node ui\verify-version.mjs http://127.0.0.1:8765 0.9.0
# Produce distribution artifacts only if needed
dotnet publish src\VideoCreator.App -c Release
# Prerelease example (omit VersionSuffix for stable releases)
dotnet build src\VideoCreator.App -c Release -p:VersionSuffix=rc.1
```

Assembly/file numeric versions use SDK-standard `MAJOR.MINOR.PATCH.0`; display/product versions use `MAJOR.MINOR.PATCH[-suffix][+commit]`. Rebuild normally after prerelease verification to restore stable artifacts.

## Tests

```powershell
dotnet test --project tests/VideoCreator.Tests   # Includes FFmpeg/face-model integration tests; requires tools/
cd ui; npm ci; node e2e.mjs ..\path\to\video.mp4 # Running-app E2E; headless OS Microsoft Edge
```

`spikes/*.cs` are standalone proofs made before integrating features (e.g. `dotnet run spikes/01-ingest.cs`).

## Structure

```
src/VideoCreator.Core   Ingest, signals, ASR, selection, constraint solver, captions, ASS, renderer, QA, SQLite storage
src/VideoCreator.App    ASP.NET Core (127.0.0.1 only) + Fluent 2 Web Components UI
presets/                P1–P14 editing patterns (JSON; adjustable without app updates)
tests/                  xUnit v3
ui/                     Fluent UI bundle (esbuild), icon generation, E2E
spikes/                 Small verification programs
```

Design principle (PRD §6.1): **AI decides; the renderer builds deterministically.** AI decisions become an edit-plan JSON; FFmpeg generates footage solely from it. Code, not prompts, enforces hard constraints.

## Security

- Listens only on 127.0.0.1, without authentication (single-user local use). Host validation prevents DNS rebinding; mutating APIs require `X-VideoCreator: 1` (cross-site requests cannot send it). CSP enabled.
- Keyless Azure by default (`DefaultAzureCredential`); if you choose API key authentication, keys are encrypted with Windows DPAPI (never stored on other OSes). Resources created by `--provision-azure` (`infra/main.bicep`) have local authentication disabled.
- Data sent to cloud services depends on the feature and settings. For captions, extracted source audio is sent to Microsoft Foundry Speech; its connection test sends one second of synthetic silence. Depending on the feature, highlight selection and text generation send all or part of the transcript, user instructions, edit-plan details or audio-signal summaries to the selected Microsoft Foundry or GitHub Copilot service. If embeddings are enabled, transcript sentences are sent to the Foundry embedding model. Proper-noun checking and the news ticker use web search based on transcript text; search terms or relevant text are sent to the search service used by that AI connection. Viva Engage image generation sends a text prompt containing the post and topic to Foundry text/image models. These features do not upload the source video or its frames. Speech transcription still sends audio when LLM use is disabled. Web search may be processed outside the organization’s compliance boundary.
- FFmpeg starts with an argument array, without a shell. ASS control characters are escaped. Writes are confined to project directories.

## License

MIT ([LICENSE](../../LICENSE)). Intended fonts M PLUS 1p and Noto Sans CJK SC/KR use SIL Open Font License; FFmpeg (BtbN GPL build on Windows, martin-riedl.de GPL build on macOS) uses GPL; the UltraFace face detector uses MIT; Real-ESRGAN realesr-animevideov3 enhancement model (Xintao Wang) uses BSD 3-Clause. These are downloaded by `scripts/get-tools.ps1`, not included in the repository.
