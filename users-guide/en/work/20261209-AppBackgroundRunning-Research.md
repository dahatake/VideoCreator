# VideoCreator: Research Report on the Architecture and Implementation Plan for Continuing Processing in the Background After the Window Is Closed

<!-- language-nav -->
[日本語](../../../work/20261209-AppBackgroundRunning-Research.md) | [English](20261209-AppBackgroundRunning-Research.md) | [한국어](../../ko/work/20261209-AppBackgroundRunning-Research.md) | [简体中文](../../zh-CN/work/20261209-AppBackgroundRunning-Research.md)
<!-- /language-nav -->

- Date: 2026-12-09
- Scope: `src/VideoCreator.App` (ASP.NET Core / .NET 10, local Web UI); distribution targets win-x64 / win-arm64 / osx-arm64
- Method:
  1. Code reading (quoted with line numbers)
  2. Lifecycle experiments on a real machine (Windows 11, Release build, isolated DataDir)
  3. Primary sources (Microsoft Learn / dotnet/runtime source / Apple Developer)
- Notation: **[Measured]** = confirmed by experiment on a real machine, **[Code]** = derived from the source, **[Source]** = primary source, **[Unverified]** = could not be confirmed this time

---

## 0. Conclusion (summary)

1. **There are currently 3 kinds of "close", and each behaves differently.** By design, generation jobs (JobQueue) continue even if the browser is closed. Jobs run on a `BackgroundService` worker with the app-shutdown token (`stoppingToken`), not the HTTP request token (`JobQueue.cs:64`, `JobQueue.cs:285-287`). [Code] (Not measured with a real job. See §8 AT-05.)
   - What was confirmed on a real machine is only that "the server process keeps running after the HTTP client disconnects". [Measured]
   - On the other hand, **about 10 long-running APIs, such as preview re-rendering, optimization, QA repair and asset registration, run with the cancellation token bound to the HTTP request (`RequestAborted`), so they are interrupted when the tab is closed**. [Code]
   - **If the black console window is closed with [X], the app dies immediately within 0.7 seconds.** No shutdown processing runs at all. [Measured]
   - **Child ffmpeg processes keep running after the parent dies and become orphans.** [Measured]
2. The root cause of the immediate death is a **.NET 10 breaking change**. .NET 10 has no default handler for CTRL_CLOSE_EVENT (≈ SIGHUP), and `ConsoleLifetime` does not register SIGHUP either. [Source]
3. The recommended architecture is **"a console-less tray (menu bar) app that stays resident in the user session"**. A Windows service or LaunchDaemon is not recommended.
   - A Windows service runs in Session 0, so the following features, which all depend on the user's credentials or UI, would stop working: the folder picker dialog, AI keys encrypted with DPAPI (CurrentUser), and the `az login` / VS Code token cache. [Code][Source]
4. The implementation is split into 4 phases. **Phase 0 (eliminating "it breaks when closed" with only small fixes) has top priority.**

   | Phase | Content | Main effect |
   |---|---|---|
   | 0 | SIGHUP handler, Job Object for child processes, persisting the export queue, detaching long-running APIs from the request | Nothing breaks on close, no orphans, the queue is not lost |
   | 1 | Windows tray residency (WinExe, NotifyIcon, WM_QUERYENDSESSION, sleep prevention only while running, optional auto-start) | Processing continues after the window is closed |
   | 2 | macOS menu bar residency (.app bundle, NSStatusItem, IOPMAssertion, App Nap avoidance, SMAppService) | Same as above (Mac) |
   | 3 | Distribution, uninstall, documentation in 4 languages, automated acceptance tests | Operational quality |

5. **No approach keeps processing during sleep (closing the lid).** This is how the OS works. What can be done is "preventing idle sleep" and "resuming after wake". The design keeps these two clearly separate. [Source]

---

## 1. Breaking down "closing the window"

What users call "closing the window" actually mixes different OS events. Each needs a different countermeasure.

| # | Action | What happens in the OS / runtime | Current result | Required countermeasure |
|---|---|---|---|---|
| S1 | Close the browser tab / window | HTTP connection drops → `HttpContext.RequestAborted` fires | JobQueue jobs continue **[Measured]**. Long-running APIs bound to the request are interrupted **[Code]** | Detach long-running work from the request (Phase 0) |
| S2 | [X] on the black console window | CTRL_CLOSE_EVENT (SIGHUP in .NET) → by default, immediate `ExitProcess` | **Dies in 0.7 seconds. No shutdown processing. `instance.json` is left behind** **[Measured]** | SIGHUP handling (Phase 0) → remove the console (Phase 1) |
| S3 | Ctrl+C | SIGINT → `ConsoleLifetime` calls `StopApplication` | Normal shutdown path (jobs resume on next start) **[Code]** | Keep as is |
| S4 | Sign out | WM_QUERYENDSESSION / CTRL_LOGOFF_EVENT | Because user32 is loaded, it does not reach the console handler **[Measured + Source]** | Receive WM_QUERYENDSESSION in a hidden window (Phase 1) |
| S5 | Shutdown / restart (including Windows Update) | Same as above + CTRL_SHUTDOWN_EVENT | Same as above | Same as above + `ShutdownBlockReasonCreate` + resume on next start |
| S6 | Close the lid / sleep button | Sleep initiated by the user. Power requests are ignored | Everything stops and continues after wake (the process survives) | Cannot be prevented. Only a health check on wake |
| S7 | Idle sleep after being left alone | Enters sleep if there is no power request | Can enter sleep during a long export | Set `ES_SYSTEM_REQUIRED` only while processing (Phase 1) |
| S8 | Close the terminal on Mac | SIGHUP | Dies immediately on .NET 10 (same structure as S2) **[Inferred from sources, unverified]** | Phase 0 SIGHUP handling + Phase 2 |
| S9 | Crash / forced termination | TerminateProcess / SIGKILL | Jobs resume on next start. The export queue is lost **[Code]** | Persist the queue + Job Object |

---

## 2. Analysis of the current architecture [Code]

### 2.1 Process model

```mermaid
flowchart LR
  U[User] -->|run.cmd / single exe| C[Console host<br/>conhost / Windows Terminal]
  C --> P[VideoCreator.App<br/>Kestrel 127.0.0.1:8765]
  P -->|Process.Start| B[Default browser]
  B -->|HTTP + SSE| P
  P --> Q[JobQueue<br/>BackgroundService 1 worker]
  P --> W[AudioHealthWorker / BrandKitWorker<br/>Task.Run fire-and-forget]
  Q --> F[ffmpeg / python child processes]
  P --> D[(SQLite videocreator.db<br/>instance.lock / instance.json)]
```

| Aspect | Current state | Evidence |
|---|---|---|
| Execution form | Console app. No `OutputType` specified. On Windows, WinForms is enabled only for the folder dialog | `src/VideoCreator.App/VideoCreator.App.csproj:8-10` |
| Listening | Loopback only (NFR-SEC-01) | `Program.cs:88`, `docs/PRD.md:764` |
| Single instance | Opens `instance.lock` in the DataDir exclusively and publishes url / pid / version in `instance.json`. A second launch opens the existing URL | `SingleInstance.cs:20-33`, `Program.cs:34` |
| Marker of normal shutdown | `ApplicationStopped` → `SingleInstance.Dispose` deletes `instance.json` | `Program.cs:142`, `SingleInstance.cs:55-59` |
| Jobs | `BackgroundService` with 1 worker. On stop, "leave unfinished and resume on next start" (NFR-REL-02) | `JobQueue.cs:237-239`, `JobQueue.cs:271-273`, `docs/PRD.md:748` |
| Export / preview state | **Only an in-memory `ConcurrentDictionary`** | `JobQueue.cs:53-54`, `JobQueue.cs:177` |
| Child processes | `UseShellExecute=false, CreateNoWindow=true`. Kill only when `ct` fires (`entireProcessTree`) | `src/VideoCreator.Core/Media/FFmpeg.cs:106-121` |
| Other places that start child processes | AudioRepair (402, 431), SlideDecks (288), SuperResolution (162) | The corresponding lines in each file |
| User-dependent resources | WinForms folder dialog on an STA thread, DPAPI CurrentUser, DefaultAzureCredential (az / VS Code cache) | `FolderPicker.cs:52-53`, `AiSettingsStore.cs:20`, `src/VideoCreator.Core/Selection/AiConnection.cs:61-65` |
| macOS distribution | Not a `.app`, but a single executable with ad-hoc signing | `scripts/publish-single-file.ps1:86-89` |

### 2.2 Long-running work bound to the request (interrupted in S1)

A `CancellationToken` parameter of a Minimal API handler is bound to `HttpContext.RequestAborted`. [Source: ASP.NET Core parameter binding (special types)]
Therefore, the following are interrupted when the tab is closed (or reloaded, or navigated away). FFmpeg is also stopped through `ct.Register(Kill)`.

| Endpoint | Location | Work |
|---|---|---|
| `POST /projects/{id}/assets` (and `/upload`) | `Api.cs:493`, `Api.cs:500` | probe + SHA-256 (tens of seconds for large files) |
| `POST /assets/{id}/pip-scenes` | `Api.cs:584` | Scene analysis |
| `POST /assets/{id}/deck` | `Api.cs:595` | Slide conversion |
| `POST /assets/{id}/speaker-scene` | `Api.cs:692` | Speaker scene detection |
| `POST /projects/{id}/scene-cards` | `Api.cs:881` | Scene card generation (AI) |
| `POST /editplans/{id}/qa/repair` | `Api.cs:1239` | QA repair |
| `POST /editplans/{id}/optimize` | `Api.cs:1262` | Optimization |
| `POST /editplans/{id}/preview` | `Api.cs:1301` | **Preview re-rendering** (progress is published through `Previews`) |
| body-trim analyze | `BodyTrimApi.cs:22` | Main-body trim analysis |

UX-05 in the PRD (`docs/PRD.md:725`) states that "jobs continue even if the browser is closed". However, this holds only for work that goes through JobQueue. This discrepancy should be treated as a gap between the specification and the implementation.

### 2.3 What the documentation says vs. actual behavior

| Statement | Location | Actual |
|---|---|---|
| "Do not close the black window. Closing it stops the app" | `users-guide/quickstart.md:70` | Correct. However, "stops" actually means **immediate death** (no shutdown processing, orphans remain) |
| Quit by "closing the opened window or pressing Ctrl+C" | `users-guide/overview.md:126` | Closing the window is an abnormal termination. Only Ctrl+C is the normal path |
| `run.cmd` echo "Close this window or press Ctrl+C to stop" | `run.cmd` | Same as above |

---

## 3. Experiments on a real machine [Measured]

### 3.1 Environment and method

- Windows 11 (x64). The default terminal is Windows Terminal (ConPTY). .NET 10. Release build of `VideoCreator.App.dll`.
- Isolation settings:

  ```
  VideoCreator__DataDir / __ProjectsDir = temporary folder
  VideoCreator__Port = 18765
  VideoCreator__OpenBrowser = false
  VideoCreator__AllowPortFallback = false
  ```
- Reproducing the [X] button: a helper process runs `AttachConsole(pid)` → `GetConsoleWindow()` → `PostMessage(WM_CLOSE)` (script in Appendix A).
- Criteria for normal shutdown: `instance.json` is not left behind (`ApplicationStopped` ran), and the log contains `Application is shutting down`.

### 3.2 Results

| Experiment | Result | Runs |
|---|---|---|
| Start → `/api/health` | 200 within 0–2 seconds | 3 |
| Health after the HTTP client disconnects (only checks that the server process survives; continuation of generation jobs was not verified) | 200 (server keeps running) | 2 |
| WM_CLOSE to the console window | **Exits within 0.7 seconds. No `Application is shutting down`. `instance.json` remains** | 2 |
| Orphan test: close the parent console of `ffmpeg -re ... -t 600` started with `CreateNoWindow` | **The parent exited and ffmpeg kept running** (cleaned up manually) | 1 |
| Modules of the app process | `user32.dll` and `gdi32.dll` are **loaded right after startup** (even before WinForms is loaded) | 1 |
| `Stop-Process` (TerminateProcess) | `instance.json` remains (as expected) | 1 |

### 3.3 Interpretation

- A leftover `instance.json` does little actual harm. The OS releases the lock when the process exits. On the next start, `TryAcquire` succeeds and overwrites it. The second-launch side also checks health, so it does not open a stale URL (`SingleInstance.cs:46-52`).
  - The problem is that "shutdown processing does not run" in itself. Logs are not flushed, child processes are orphaned, and the export queue is lost.
- Because user32 is already loaded, `SetConsoleCtrlHandler` cannot receive CTRL_LOGOFF_EVENT / CTRL_SHUTDOWN_EVENT. [Source]
  - Therefore, S4 / S5 can be reliably captured only through a window message (WM_QUERYENDSESSION).

### 3.4 What could not be measured

- Time taken by Ctrl+C: `GenerateConsoleCtrlEvent` sent from outside did not arrive, because the app runs under ConPTY in a different process group. The procedure to measure it with a manual Ctrl+C is in §8.
- Generation jobs continuing after the browser is closed: this needs a project with real assets, so it was not done with a real job. It is derived from jobs running with `stoppingToken` (`JobQueue.cs:285-287`). The verification procedure is in §8 AT-05.
- Preview interruption when the tab is closed: this needs a project with real assets. It was derived from the code and the binding specification. The verification procedure is in §8 AT-04.
- `powercfg /requests`: not done because it requires administrator rights.
- macOS: not done because no machine was available.

---

## 4. Constraints from primary sources [Source]

| # | Fact | Impact on the design | Source |
|---|---|---|---|
| R1 | .NET 10 removed the runtime's default handling of CTRL_CLOSE / CTRL_SHUTDOWN (≈ SIGHUP / SIGTERM). It is left to the OS default (immediate exit), and `ProcessExit` does not fire either. The fix is `PosixSignalRegistration.Create(PosixSignal.SIGHUP, …)` | Direct cause of the immediate death in S2 / S8. Register SIGHUP in Phase 0 | https://learn.microsoft.com/dotnet/core/compatibility/core-libraries/10.0/sigterm-signal-handler |
| R2 | `ConsoleLifetime` (release/10.0) registers only SIGINT / SIGQUIT / SIGTERM. It does not register SIGHUP | Same as above (matches the measurement) | https://raw.githubusercontent.com/dotnet/runtime/release/10.0/src/libraries/Microsoft.Extensions.Hosting/src/Internal/ConsoleLifetime.netcoreapp.cs |
| R3 | Handler grace period: CTRL_CLOSE is 5 seconds. LOGOFF is 5 seconds (500 ms in quick mode). Service SHUTDOWN is 20 seconds | On SIGHUP, limit the work to "record the interruption and exit" within about 4.5 seconds. Do not aim to finish the work | https://learn.microsoft.com/windows/console/handlerroutine |
| R4 | In a process that has loaded user32 / gdi32, LOGOFF / SHUTDOWN do not reach the console handler. Handle WM_QUERYENDSESSION in a hidden window | The hidden window in Phase 1 is required | https://learn.microsoft.com/windows/console/setconsolectrlhandler / https://learn.microsoft.com/windows/console/registering-a-control-handler-function |
| R5 | Show the reason for blocking shutdown with `ShutdownBlockReasonCreate`. Return from WM_QUERYENDSESSION quickly. A final refusal is not possible | Show "Exporting" while saving state, and rely on resume | https://learn.microsoft.com/windows/win32/shutdown/shutdown-changes-for-windows-vista / https://learn.microsoft.com/windows/win32/shutdown/wm-queryendsession |
| R6 | Set `SetThreadExecutionState(ES_CONTINUOUS\|ES_SYSTEM_REQUIRED)` only while working and clear it immediately (holding it all the time is an anti-pattern). `PowerSetRequest` has no effect on user-initiated sleep. On Modern Standby running on battery, it is disabled 5 minutes after entering sleep | S6 cannot be prevented. Only S7 is addressed | https://learn.microsoft.com/windows/win32/power/about-power-management / https://learn.microsoft.com/windows/win32/api/winbase/nf-winbase-powersetrequest |
| R7 | Session 0 isolation: services cannot have an interactive UI | The folder dialog would break. Basis for rejecting the service approach | https://learn.microsoft.com/windows/win32/services/service-changes-for-windows-vista |
| R8 | `ProcessStartInfo.KillOnParentExit` was added in **.NET 11** (internally `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`) | On .NET 10, build the Job Object ourselves via P/Invoke. Replace it when moving to .NET 11 | https://learn.microsoft.com/dotnet/api/system.diagnostics.processstartinfo.killonparentexit?view=net-11.0 |
| R9 | Notification area icons should be used only to show the status of a resident app. `RegisterApplicationRestart` lets the app take part in restarts after updates | Tray design and restart support | https://learn.microsoft.com/windows/win32/shell/notification-area / https://learn.microsoft.com/windows/win32/uxguide/winenv-notification / https://learn.microsoft.com/windows/win32/api/winbase/nf-winbase-registerapplicationrestart |
| R10 | On macOS 13+, register login items and LaunchAgents with `SMAppService` (requires a .app bundle and signing) | Phase 2 requires a .app bundle | https://developer.apple.com/documentation/servicemanagement/smappservice |
| R11 | Avoid macOS App Nap only while working with `NSProcessInfo.beginActivity`. Prevent sleep with IOKit `IOPMAssertionCreateWithName(kIOPMAssertionTypePreventUserIdleSystemSleep)` | Mac version of S7 | Apple Developer Documentation (ProcessInfo / IOKit Power Management) |
| R12 | A `CancellationToken` parameter of a Minimal API is bound to `HttpContext.RequestAborted` | Basis for §2.2 | https://learn.microsoft.com/aspnet/core/fundamentals/minimal-apis/parameter-binding |

---

## 5. Comparison of approaches

### 5.1 Evaluation criteria

- (a) Continues after the window is closed
- (b) Keeps existing features working (folder dialog, DPAPI, Azure credentials)
- (c) No administrator rights required
- (d) Works on both Windows and macOS
- (e) Easy to stop and uninstall
- (f) Amount of implementation
- (g) Change in security posture

### 5.2 Comparison table

| Approach | a | b | c | d | e | f | g | Verdict |
|---|---|---|---|---|---|---|---|---|
| A. Keep as is + Phase 0 only (keep the console; closing it shuts down correctly and resumes later) | △ (stops when closed, but nothing breaks) | ◎ | ◎ | ◎ | ◎ | Small | No change | **Required prerequisite** |
| B. **Tray-resident app in the user session** (WinExe + NotifyIcon / macOS NSStatusItem) | ◎ | ◎ | ◎ | ○ (Mac needs a .app bundle) | ○ (tray "Quit") | Medium | No change (loopback, same user) | **Recommended** |
| C. B + auto-start at logon (HKCU Run / SMAppService login item) | ◎ | ◎ | ◎ | ○ | ○ (ON/OFF in settings) | Small (on top of B) | Longer resident time | Optional (default OFF) |
| D. Windows service (LocalSystem or a dedicated account) | ◎ (continues after logoff) | ✕ (dialog, DPAPI CurrentUser and az / VS Code credentials cannot be used) | ✕ | ✕ (Windows only) | △ | Large | Worse (high-privilege resident HTTP) | Rejected |
| E. Task Scheduler (runs "hidden" at logon with user rights) | ○ | ○ (with user rights, everything except the dialog works) | ○ | ✕ | △ (hard to know how to stop it) | Small | No change | Alternative to C (when the Run key is forbidden on corporate PCs) |
| F. MSIX + StartupTask | ○ | ○ | ○ | ✕ | ◎ | Large (packaging, signing) | No change | Consider as a future distribution method |
| G. macOS LaunchAgent (per-user launchd) | ◎ | ○ (user session) | ◎ | Mac only | △ | Medium | No change | Candidate for the internal implementation of Phase 2 |
| H. LaunchDaemon (root) | ◎ | ✕ | ✕ | Mac only | △ | Large | Worse | Rejected |

### 5.3 Rationale (ADR format)

- **Decision:** Adopt B (+ optionally C). As a prerequisite, introduce A (Phase 0) first.
- **Reasons:**
  1. What is needed is "continues after the window is closed". "Continues after logoff" is not required.
  2. There are 3 dependencies on user resources (`FolderPicker.cs:52-53`, `AiSettingsStore.cs:20`, `AiConnection.cs:61-65`), and turning the app into a service would break them.
  3. No administrator rights are required.
  4. The existing single-instance mechanism and the loopback-only assumption can be used as they are.
- **Rejected options:**
  - D / H do not fit the privilege and credential model.
  - F has a high distribution cost, so it is deferred.

---

## 6. Recommended architecture

### 6.1 Structure

```mermaid
flowchart TB
  subgraph UserSession[User's logon session]
    T[Tray / menu bar<br/>NotifyIcon・NSStatusItem<br/>Open・Status・Pause・Quit]
    H[Hidden window<br/>WM_QUERYENDSESSION / WM_ENDSESSION<br/>WM_POWERBROADCAST]
    subgraph Proc[VideoCreator.App single process, no console]
      K[Kestrel 127.0.0.1]
      L[ActivityLease<br/>running count]
      J[JobQueue + persistent ExportQueue<br/>+ BackgroundWork registry]
      PW[PowerGuard<br/>ES_SYSTEM_REQUIRED / IOPMAssertion]
      SB[ShutdownGuard<br/>ShutdownBlockReasonCreate]
      JO[ChildProcessJob<br/>KILL_ON_JOB_CLOSE]
      LG[File log]
    end
    BR[Browser UI]
  end
  BR <-->|HTTP/SSE| K
  T --> Proc
  H --> SB
  J --> L
  L --> PW
  L --> SB
  J --> JO
  JO --> FF[ffmpeg / python]
```

### 6.2 Lifecycle

```mermaid
stateDiagram-v2
  [*] --> Starting
  Starting --> Idle: Kestrel started / tray shown / interrupted jobs resumed
  Idle --> Busy: job, export or preview starts (Lease acquired)
  Busy --> Idle: all done (Lease released → power request and shutdown reason cleared)
  Busy --> Busy: browser closed (no effect)
  Idle --> Stopping: tray "Quit" / Ctrl+C / SIGHUP / WM_ENDSESSION
  Busy --> ConfirmQuit: tray "Quit"
  ConfirmQuit --> Stopping: user confirms
  Busy --> Stopping: WM_ENDSESSION / SIGHUP (record interruption, resume next time)
  Stopping --> [*]: child processes ended, instance.json deleted, log flushed
```

### 6.3 Design principles

1. **The lifetime of long-running work belongs to the app, not to the HTTP request.** HTTP only handles "start" and "subscribe to status".
2. **Power requests and shutdown blocking are active only while the `ActivityLease` reference count is 1 or more.** They are not held all the time (R6).
3. **State is saved on every shutdown path.** Completion is not guaranteed; what is guaranteed is that work "can be resumed" (R3, R5).
4. **The OS enforces the lifetime of child processes** (Job Object / process group), so that no orphans remain even if the parent dies immediately.
5. **The security assumptions (loopback only, `X-VideoCreator` header, single user) do not change.** The resident time gets longer, but the attack surface does not grow.

---

## 7. Implementation plan

### Phase 0: "Nothing breaks when closed" (small, top priority)

| # | Change | Target | Key points |
|---|---|---|---|
| 0-1 | Register SIGHUP | `Program.cs` (just before `app.Run()`) | `PosixSignalRegistration.Create(PosixSignal.SIGHUP, ctx => { ctx.Cancel = true; lifetime.StopApplication(); stopped.Wait(TimeSpan.FromSeconds(4.5)); })`. On Windows it must return within the 5 seconds of CTRL_CLOSE (R3). Also align `HostOptions.ShutdownTimeout` to about 4 seconds |
| 0-2 | Put child processes into a Job Object | `FFmpeg.cs:106-121` and the other start sites in §2.1 | Create one `CreateJobObject` + `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE` for the whole process and call `AssignProcessToJobObject`. Consolidate into a shared `ChildProcesses.Start(psi)`. On macOS / Linux, use a process group + `kill(-pgid)` on exit. After moving to .NET 11, replace it with `KillOnParentExit=true` (R8) |
| 0-3 | Persist the export queue | `JobQueue.cs:53` | Save `Exports` to `Kinds.Export` in the Store (SQLite). On startup, re-enqueue `Queued`/`Running` (output uses an atomic `.part.mp4` → `File.Move` replacement, so re-running is safe: `Renderer.cs:839-843`) |
| 0-4 | Detach long-running APIs from the request | Each endpoint of §2.2 in `Api.cs` | Example: add `RunDetached(key, work)` to `JobQueue` so that it stops only on `stoppingToken` and explicit cancellation. The API returns 202 + a status URL. The UI polls or subscribes in the same way as the existing `Previews` / SSE. Work that finishes in a few seconds, such as asset registration, may be excluded |
| 0-5 | Stop integration for fire-and-forget workers | `AudioHealthWorker.cs:23`, `BrandKitWorker.cs:42` | Replace `CancellationToken.None` with `IHostApplicationLifetime.ApplicationStopping` |
| 0-6 | Correct the documentation | `users-guide/quickstart.md:70,150`, `overview.md:126,189`, `run.cmd` | State accurately that "closing = immediate stop (work resumes next time)". Following the repository rules, also update `users-guide/{en,ko,zh-CN}` and run `node scripts/verify-localized-docs.mjs` |

### Phase 1: Windows tray residency

| # | Change | Key points |
|---|---|---|
| 1-1 | Switch to WinExe (no console) | `<OutputType>WinExe</OutputType>` in the Windows condition of `VideoCreator.App.csproj`. Keep the old display available with the `--console` argument (`AllocConsole`). Update the single-file publish profile and `verify-single-file.ps1` |
| 1-2 | File log | `{DataDir}/logs/app-YYYYMMDD.log` (daily rotation, 7-day retention). Required because the console goes away. "Open log" from the tray |
| 1-3 | Tray UI | `Application.Run(new TrayContext())` on a dedicated STA thread (WinForms is already enabled). Menu: Open / Running work (count) / Auto-start ON・OFF / Quit. Show progress % in the tooltip. A toast notification on completion is optional |
| 1-4 | Handle session end | Receive `WM_QUERYENDSESSION` in a hidden window inside `TrayContext`. If there is a Lease, show `ShutdownBlockReasonCreate("エクスポート中…")` and then return TRUE (do not refuse). On `WM_ENDSESSION(wParam=TRUE)`, call `StopApplication` and wait a few seconds (R4, R5) |
| 1-5 | Power | `PowerGuard`: when the Lease goes from 0 to 1, call `SetThreadExecutionState(ES_CONTINUOUS\|ES_SYSTEM_REQUIRED)`; when it goes from 1 to 0, clear it with `ES_CONTINUOUS`. The display may turn off (`ES_DISPLAY_REQUIRED` is not used). To make it reliable on Modern Standby machines, consider `PowerCreateRequest` + `PowerRequestExecutionRequired` (R6) |
| 1-6 | Take part in restarts | `RegisterApplicationRestart("--resume", RESTART_NO_CRASH\|RESTART_NO_HANG)`. The app comes back automatically after a Windows Update restart (R9). Whether to make it ON by default needs a decision |
| 1-7 | Single-instance activation | A second launch opens the browser using the existing `instance.json` (reuses the current mechanism; no new IPC needed) |
| 1-8 | Auto-start (optional, default OFF) | `HKCU\Software\Microsoft\Windows\CurrentVersion\Run\VideoCreator = "<exe>" --background` (does not open the browser). Toggle from the settings screen and the tray. The alternative for corporate PCs is approach E |
| 1-9 | Confirm "Quit" | If there is a Lease, confirm with "An export is in progress. If you quit, it resumes on the next start" |

### Phase 2: macOS

| # | Change | Key points |
|---|---|---|
| 2-1 | Package as a `.app` bundle | `LSUIElement=true` in `Info.plist` (hidden from the Dock). Currently only a single executable (`publish-single-file.ps1:86-89`). SMAppService and notifications require a bundle and signing (ideally notarization) |
| 2-2 | Menu bar | Call `NSStatusItem` through native interop (P/Invoke into the Objective-C runtime, or ship a small Swift helper). Same features as Windows |
| 2-3 | Power and App Nap | Use `IOPMAssertionCreateWithName(PreventUserIdleSystemSleep)` and `NSProcessInfo.beginActivity(.userInitiated)` tied to the Lease |
| 2-4 | Auto-start | `SMAppService.mainApp.register()` (login item). If a LaunchAgent is needed, `SMAppService.agent(plistName:)` |
| 2-5 | SIGHUP / SIGTERM | The registration from Phase 0-1 works as is. Once it is a `.app`, the action of closing a terminal no longer exists |

### Phase 3: Distribution and operations

- Uninstall: delete the Run key and the log folder. Keep the DataDir after asking the user. On Mac, call `SMAppService.unregister()`. Update `install.ps1` (Start menu shortcut) to support `--background`.
- PRD update: extend UX-05 to "including long-running work other than JobQueue", and add "coverage of all shutdown paths" to the NFRs.
- Of the acceptance tests (§8), automate AT-01 to AT-05 in CI (windows-latest).

### Rough estimate

| Phase | Size | Dependencies |
|---|---|---|
| 0 | Small to medium (the UI change in 0-4 is the largest) | None |
| 1 | Medium | Phase 0 |
| 2 | Medium to large (setting up the .app bundle and signing) | Phase 0 |
| 3 | Small | 1, 2 |

---

## 8. Acceptance tests (procedures a third party can reproduce)

Common preparation: run `pwsh scripts/get-tools.ps1`. Isolate with the environment variables `VideoCreator__DataDir` / `__ProjectsDir` / `__Port` / `__OpenBrowser=false`, and call the API with the `X-VideoCreator: 1` header.

| ID | Purpose | Procedure | Pass criteria | Current status |
|---|---|---|---|---|
| AT-01 | Console [X] results in a normal shutdown | `close` scenario in Appendix A | `Application is shutting down` in the log. `instance.json` disappears. Exits within 5 seconds | **Fail** (immediate death, file remains) |
| AT-02 | Child processes do not become orphans | Force-kill the app with `Stop-Process -Id <pid>` during a long export → after 10 seconds, check `Get-CimInstance Win32_Process -Filter "Name='ffmpeg.exe'"` | 0 ffmpeg processes working under the DataDir | **Fail** (same structure confirmed with `orphan` in Appendix A) |
| AT-03 | The export queue survives a restart | Queue 2 items → force-kill while the first is running → restart → check `/api/editplans/{id}/exports` | Both items complete | Fail (memory only) |
| AT-04 | Preview continues after the tab is closed | `curl -m 2 -X POST -H "X-VideoCreator: 1" .../api/editplans/{id}/preview` (disconnect after 2 seconds) → poll the progress API | Progress reaches 100% and the output is produced | Fail (derived from the code) |
| AT-05 | Generation continues after the window is closed | Start a job → close the browser → (Phase 1 and later) wait for completion with only the tray | The job is Ready. Tray notification | Browser: expected to pass (derived from the code, not done with a real job). Console: Phase 1 |
| AT-06 | Sleep is prevented only while processing | Run `powercfg /requests` in an administrator PowerShell (twice: while running and after completion) | VideoCreator in the SYSTEM section while running; gone after completion | Not done (requires administrator rights) |
| AT-07 | Sign-out / shutdown | Sign out while a job is running → sign in again → start (or auto-start) | The previous run ended with no `instance.json` left (Phase 1 and later). The job resumes and completes | Not done |
| AT-08 | Single instance | Launch the exe again while it is resident in the tray | The new process exits immediately and the existing URL opens | Expected to pass with the current mechanism |
| AT-09 | Closing the terminal on Mac | Start `./VideoCreator` → close the terminal window → `ls $DataDir/instance.json` | Does not exist (normal shutdown) | Not done (no Mac) |
| AT-10 | Auto-start cleanup | Turn ON → OFF in settings → `reg query HKCU\Software\Microsoft\Windows\CurrentVersion\Run /v VideoCreator` | No entry | Phase 1 |

AT-01 / AT-02 are judged only by external observation (the OS process list, presence of files, logs). They do not rely on the app's own reports.

---

## 9. Risks and failure modes

| Risk | Description | Mitigation |
|---|---|---|
| Users do not notice the app is resident | The tray icon tends to be hidden in the overflow (∧) | Show a "Running in the background" toast only the first time. Let users choose "quit when closed" in settings |
| Power consumption | The power request is not cleared | Reference-count with the Lease and always clear it in `finally`. Check with AT-06 |
| Misunderstanding about closing the lid | Users expect work to progress during sleep | State clearly in the UI and documentation that "work stops during sleep and continues after wake" |
| Exceeding the 5-second grace period | Shutdown processing does not finish in time on SIGHUP / logoff | At shutdown, only "record the state"; do not try to finish rendering. Leave job resume to the existing NFR-REL-02 |
| Job Object and an existing Job | The parent already belongs to a Job (some terminals and CI) | Nested Jobs are possible on Windows 8 and later. On failure, log it and fall back to the existing Kill via `ct` |
| Harder to diagnose after switching to WinExe | Console output goes away | File log, the `--console` argument, and "Open log" in the tray |
| A second DataDir | Two instances with different DataDirs show two icons side by side in the tray | Show the DataDir in the tooltip |
| Local attack surface | Resident time gets longer | Keep loopback-only and the CSRF header. Do not add new ports or IPC |
| macOS signing | Ad-hoc signing has restrictions for login items, notifications and Gatekeeper | Make Developer ID signing and notarization a prerequisite for Phase 2 |

---

## 10. Open issues and decisions needed

1. Whether the default behavior on "closing the window" should be **stay resident (remain in the tray)** or **quit (but shut down normally and resume next time)**. The recommendation is a setting that stays resident only while processing and lets users choose to quit when idle.
2. The default for auto-start at logon (recommended: OFF).
3. Whether to enable `RegisterApplicationRestart` by default.
4. How the UI tracks status for detached long-running APIs (0-4) (integrate into the existing SSE, or poll).
5. Unverified items: time taken by the Ctrl+C path, generation jobs continuing after the browser is closed, preview interruption when the tab is closed, `powercfg /requests`, and macOS in general. Confirm them with AT-04 / AT-05 / AT-06 / AT-09.

**Decision (2026-12-09):** 1 = stay resident (remain in the notification area whether or not work is running), 2 = OFF, 3 = enabled, 4 = integrate into the existing SSE, 5 = measure everything and finalize the approach. The implementation and measurement results are summarized in §11.

---

## 11. Implementation results and measurements (Phase 0 + Phase 1)

Following the decisions in §10, Phase 0 (all OSes) and Phase 1 (Windows) were implemented. On macOS only the Phase 0 part applies, and it was confirmed only that the osx-arm64 build succeeds.

### 11.1 What was implemented

| Element | Implementation | Phase |
|---|---|---|
| Child processes terminate with the app | `ChildProcesses.cs`. On Windows, FFmpeg and others are put into a Job Object with `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE` | 0 |
| Detaching from the request | `BackgroundWork.cs`. Preview, optimization, QA repair, asset registration and so on run with the app-shutdown token instead of the request token. Requests with the same key join the work already running | 0 |
| Persisting the export queue | `JobQueue.cs`. The queue is saved to a file and resumed on the next start | 0 |
| Visibility of running work | `ActivityHub.cs` and `/api/activity`. Integrated into the existing SSE; the header of every screen shows "{0} running" with a link to the target project (`activity.js`) | 0 (decision 4) |
| File log | `FileLog.cs`. Creates a file per day in `logs` under the DataDir and deletes files older than 7 days | 1 |
| Console-less residency | WinExe and `TrayIcon.cs` ("Open VideoCreator" / "Start when I sign in to Windows" / "Open the log folder" / "Quit"). Quitting asks for confirmation while work is running. A balloon announces residency only the first time. Completion is announced once per big step of one video (“The analysis of “…” has finished.” / the export; failures too, but not pausing, cancelling, shutdown interruptions or small work such as previews; clicking it opens that page) | 1 (decision 1) |
| Start at sign-in | `AutoStart` (`DesktopIntegration.cs`). Writes `--background` to the HKCU Run value. Off by default and needs no administrator rights. If it has been disabled in Task Manager's [Startup apps], this is detected and shown | 1 (decision 2) |
| Restart after updates | Passes `--background` and the DataDir to `RegisterApplicationRestart`. Saves the `VideoCreator__*` environment variables of an interactive launch to `background-launch.json` (excluding secrets) and restores them on a background launch | 1 (decision 3) |
| Sleep prevention | `PowerGuard`. Holds `ES_SYSTEM_REQUIRED` only while work is running. Does not prevent the display from turning off, or sleep caused by closing the lid or pressing the power button | 1 |
| Session end | A hidden window returns 1 for `WM_QUERYENDSESSION` and stops normally on `WM_ENDSESSION` | 1 |
| Diagnostics | `--console` opens a console that shows the log. With `dotnet run`, the app attaches to the launching terminal and can be stopped with Ctrl+C | 1 |
| Settings screen | Settings → "Background running and start at sign-in" (`/api/settings/background`) | 1 |

No Windows service is used (§0 item 3). Listening is loopback only, and the CSRF header is still required as before. No new ports or IPC were added.

### 11.2 Acceptance test results

Judged by external observation (OS process list, window enumeration, presence of files, logs, registry, power state, Restart Manager, event log). The Release single-file build was started with an isolated DataDir. AT-06 and AT-07 were run twice with `at06-at07.ps1` in Appendix A, with the same results both times.

| ID | Before | After | Evidence |
|---|---|---|---|
| AT-01 | Dies within 0.7 seconds on console [X]; `instance.json` remains | A normal launch has no console at all. Closing the `--console` window shuts down normally in 0.1 seconds, and `instance.json` is removed. Ctrl+C also shuts down normally right away | Measured |
| AT-02 | ffmpeg remains after force-killing the parent (orphan) | When the app is force-killed, ffmpeg exits in 0.24 seconds | Measured |
| AT-03 | The queue exists only in memory | Exports that were in the queue at shutdown resume and complete on the next start | Automated test `Export_queued_when_the_app_stopped_resumes_on_the_next_start` |
| AT-04 | Interrupted when the tab is closed (derived from the code) | Even when disconnected after 2 seconds, the preview reaches 100% and the output is saved | Measured and automated test `Preview_keeps_rendering_and_is_saved_after_the_page_that_asked_for_it_is_closed` |
| AT-05 | Not done | The generation job reaches Ready even after the SSE is disconnected. 0 windows were shown | Measured |
| AT-06 | Not done | The OS power state (`CallNtPowerInformation(SystemExecutionState)`) is none when idle, `SYSTEM_REQUIRED` while exporting, and back to none after shutdown and after completion. It is `SYSTEM_REQUIRED` again while the export runs after the restart. This matches "keeping the PC awake: True/False" in the log | Measured (OS-side observation) and automated test `Sleep_guard_is_held_only_while_busy` |
| AT-07 | Not done | Calling the Restart Manager's `RmShutdown` (no force), the same path Windows Update and installers use, during an export (1 ffmpeg) succeeds (rc=0) in 0.15–0.17 seconds. The app logs "Windows is ending the session" and stops normally; 0 ffmpeg processes remain and `instance.json` is removed. The export is saved as "interrupted by shutdown" | Measured (OS-side observation and log) |
| AT-08 | Expected to pass | A second background launch exits quietly in 0.43–0.46 seconds (exit code 0) | Measured |
| AT-09 | Not done | Not done because no Mac was available. The osx-arm64 build succeeds | Build |
| AT-10 | Phase 1 | Turning it ON → OFF on the settings screen restores the HKCU Run value | `ui/verify-background.mjs` and automated tests |

Other items that were measured:

- A background launch with the environment variables cleared still responded within 0.8–0.9 seconds. The port was restored from `background-launch.json`, and there were 0 visible windows and 0 browser child processes.
- Confirmed that the restart registration log outputs "--background --VideoCreator:DataDir "<path>"".
- Confirmed that the "1 running" indicator also appears on another page opened while work is running (`ui/verify-background.mjs`).
- Decision 3 was confirmed with the Restart Manager. With every `VideoCreator__*` environment variable cleared, `RmRestart` succeeded (rc=0) and the OS restarted the app as `"…\VideoCreator.exe" --background --VideoCreator:DataDir "<path>"`. It responded on the same port after 0.8 seconds, with 0 visible windows and 0 browser child processes. The interrupted export resumed ("resuming export") and reached done in 8 seconds. The Windows Application log recorded Restart Manager events 10000 / 10002 (shutdown) / 10003 (restart) / 10001.
- The AT-06 measurement method was checked beforehand by having another process hold `PowerSetRequest(PowerRequestSystemRequired)` and seeing none → `SYSTEM_REQUIRED` → none. This confirms it can replace `powercfg /requests`, which requires administrator rights.

### 11.3 Bugs found by measurement and fixed

| Symptom | Cause | Fix |
|---|---|---|
| When startup failed, the app crashed with 0xE0434352 without any message | A log was written with `app.Logger` after `app.Run()`, but by then the logger (EventLog) had been disposed, causing `ObjectDisposedException` | Removed that log (the host records "Hosting failed to start"). Now a `#32770` message box appears and the app exits with exit code 1 |
| Ctrl+C does not stop the app with `--console` | The "ignore Ctrl+C" flag was inherited from the launcher | Call `SetConsoleCtrlHandler(NULL, FALSE)` after `AllocConsole` |
| After switching to WinExe, Ctrl+C does not work with `dotnet run` and the log does not appear in the terminal | A GUI subsystem app is not attached to a console. .NET passes standard handles only when they are redirected | Attach with `AttachConsole(ATTACH_PARENT_PROCESS)` only when standard output is redirected or the parent is `dotnet` |
| With the attach above, redirected logs are lost | `AttachConsole` overwrites the standard handles | Save the handles before attaching and restore the valid ones afterwards |
| Each run of the settings API test leaves a `vc-bg-*` temporary folder behind (and the test fails under heavy load) | The folder was deleted before the app was disposed. The log file and the SQLite connection pool still held files open | Dispose the app, release the connection pool with `Store.Dispose()`, then delete. Passed 3 times in a row with no folder left behind |

Unconditionally attaching to the parent's console was not adopted. With `start` in `run.cmd` (the parent is cmd), the app would also attach to that console, leaving the cmd window open, and closing it would also terminate the app.

### 11.4 Remaining constraints

- Work does not progress during sleep (§0 item 5). Only idle sleep is prevented.
- `instance.json` remains after a forced termination. Exclusivity uses a lock file (`instance.lock`) that the OS releases, so the next start is not affected, and `instance.json` is overwritten.
- macOS menu bar residency (Phase 2) and distribution/uninstall work (Phase 3) are not implemented yet.
- AT-07 was confirmed with the Restart Manager rather than an actual sign-out, because signing out would end the session of the user running the verification. On sign-out the OS sends the same `WM_QUERYENDSESSION` and `WM_ENDSESSION`. However, how long the OS waits at sign-out, and how it force-closes apps after that time, were not confirmed.

---

## Appendix A: Experiment scripts

`lifecycle-exp.ps1` (argument `-Scenario close|orphan`). Change `$repo` and the DLL path to match your environment. The helper `hwnd.ps1` calls `AttachConsole` on the console of the specified process and sends `WM_CLOSE` to that window (the same action as clicking [X]).

```powershell
# hwnd.ps1
param([uint32]$TargetPid, [switch]$Close)
Add-Type -Namespace W -Name K -MemberDefinition @"
[DllImport("kernel32.dll")] public static extern bool FreeConsole();
[DllImport("kernel32.dll")] public static extern bool AttachConsole(uint p);
[DllImport("kernel32.dll")] public static extern System.IntPtr GetConsoleWindow();
[DllImport("user32.dll")] public static extern bool PostMessage(System.IntPtr h, uint m, System.IntPtr w, System.IntPtr l);
"@
[W.K]::FreeConsole() | Out-Null
[W.K]::AttachConsole($TargetPid) | Out-Null
$h = [W.K]::GetConsoleWindow()
[W.K]::FreeConsole() | Out-Null
if ($Close) { [W.K]::PostMessage($h, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero) | Out-Null }   # WM_CLOSE
```

```powershell
# lifecycle-exp.ps1 -Scenario close (key parts)
$envs = "set VideoCreator__DataDir=$tmp\data&& set VideoCreator__ProjectsDir=$tmp\projects&& set VideoCreator__Port=18765&& set VideoCreator__OpenBrowser=false&& set VideoCreator__AllowPortFallback=false"
$host1 = Start-Process conhost.exe -ArgumentList "cmd.exe /c $envs&& dotnet `"$dll`" > `"$tmp\app.log`" 2>&1" -PassThru
# Wait until /api/health returns 200 → get the app pid from Win32_Process
# hwnd.ps1 -TargetPid <appPid> -Close
# Check: process exit time / Test-Path "$tmp\data\instance.json" / whether the end of app.log contains "Application is shutting down"
```

```powershell
# lifecycle-exp.ps1 -Scenario orphan (key parts): start a child with the same flags as FFmpeg.cs, then close the parent console
$p = New-Object System.Diagnostics.Process
$p.StartInfo = New-Object System.Diagnostics.ProcessStartInfo($ff, '-hide_banner -loglevel error -re -f lavfi -i nullsrc=s=320x240 -t 600 -f null -')
$p.StartInfo.UseShellExecute = $false; $p.StartInfo.CreateNoWindow = $true; $p.StartInfo.RedirectStandardError = $true
[void]$p.Start(); $p.WaitForExit()
# From another process, send WM_CLOSE to the parent PowerShell's console → after 8 seconds, check survival with Get-Process -Id <ffmpegPid>
```

`at06-at07.ps1` (arguments `-Exe <path to the single-file build> -Port <free port>`) judges AT-06, AT-07, and decision 3 together. It does not need administrator rights. Whether the power state reading is correct is checked beforehand with the helper `hold-power.ps1`, which holds `PowerSetRequest(PowerRequestSystemRequired)` for 8 seconds in another process.

```powershell
# at06-at07.ps1 (key parts)
[DllImport("powrprof.dll")] static extern uint CallNtPowerInformation(int level, IntPtr i, uint il, out uint o, uint ol);
# 16 = SystemExecutionState. A system-wide value that also reflects power requests from other processes. 1 = ES_SYSTEM_REQUIRED
# 1) Calibration: read before, while, and after hold-power.ps1 runs, and confirm none → SYSTEM_REQUIRED → none
# 2) Start the exe with an isolated DataDir → register a source → P8 job → approve → wait until 62+ seconds after start (the OS restarts only apps that ran 60+ seconds)
#    → start the export and poll every 0.2 seconds until state = rendering and at least 1 ffmpeg child exists → read the power state
# 3) RmStartSession → RmRegisterResources(RM_UNIQUE_PROCESS = pid and start time) → RmGetList (type and restartability)
#    → RmShutdown(flags = 0, never force) → check elapsed time, process survival, ffmpeg count, instance.json, and the log
# 4) Clear every VideoCreator__* environment variable, then RmRestart → check health, command line, visible window count,
#    and browser child count, follow the export until done → check RestartManager events in the Application log
```

```powershell
# hold-power.ps1 <marker> <seconds> (key parts)
$c = New-Object P+C; $c.F = 1; $c.S = [Runtime.InteropServices.Marshal]::StringToHGlobalUni('vc-calibration')   # REASON_CONTEXT (SIMPLE_STRING)
$h = [P]::PowerCreateRequest([ref]$c)
$ok = [P]::PowerSetRequest($h, 1)             # 1 = PowerRequestSystemRequired
"$h $ok" | Set-Content $Marker; Start-Sleep $Hold   # the OS releases the request when the process exits
```

## Appendix B: References

- .NET 10 breaking change (removal of the default SIGTERM / SIGHUP handler): https://learn.microsoft.com/dotnet/core/compatibility/core-libraries/10.0/sigterm-signal-handler
- ConsoleLifetime (release/10.0 source): https://github.com/dotnet/runtime/blob/release/10.0/src/libraries/Microsoft.Extensions.Hosting/src/Internal/ConsoleLifetime.netcoreapp.cs
- HandlerRoutine: https://learn.microsoft.com/windows/console/handlerroutine
- SetConsoleCtrlHandler: https://learn.microsoft.com/windows/console/setconsolectrlhandler
- Registering a Control Handler Function: https://learn.microsoft.com/windows/console/registering-a-control-handler-function
- Shutdown Changes for Windows Vista: https://learn.microsoft.com/windows/win32/shutdown/shutdown-changes-for-windows-vista
- WM_QUERYENDSESSION: https://learn.microsoft.com/windows/win32/shutdown/wm-queryendsession
- About Power Management: https://learn.microsoft.com/windows/win32/power/about-power-management
- PowerSetRequest: https://learn.microsoft.com/windows/win32/api/winbase/nf-winbase-powersetrequest
- CallNtPowerInformation: https://learn.microsoft.com/windows/win32/api/powerbase/nf-powerbase-callntpowerinformation
- Restart Manager (RmShutdown / RmRestart): https://learn.microsoft.com/windows/win32/rstmgr/using-restart-manager-with-a-primary-installer
- Service Changes for Windows Vista (Session 0): https://learn.microsoft.com/windows/win32/services/service-changes-for-windows-vista
- ProcessStartInfo.KillOnParentExit (.NET 11): https://learn.microsoft.com/dotnet/api/system.diagnostics.processstartinfo.killonparentexit?view=net-11.0
- Notifications and the Notification Area: https://learn.microsoft.com/windows/win32/shell/notification-area
- Notification area UX guidelines: https://learn.microsoft.com/windows/win32/uxguide/winenv-notification
- RegisterApplicationRestart: https://learn.microsoft.com/windows/win32/api/winbase/nf-winbase-registerapplicationrestart
- Minimal API parameter binding: https://learn.microsoft.com/aspnet/core/fundamentals/minimal-apis/parameter-binding
- SMAppService: https://developer.apple.com/documentation/servicemanagement/smappservice
