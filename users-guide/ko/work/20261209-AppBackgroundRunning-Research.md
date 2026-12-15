# VideoCreator: 화면을 닫아도 백그라운드에서 처리를 계속하기 위한 아키텍처／구현 계획 조사 보고서

<!-- language-nav -->
[日本語](../../../work/20261209-AppBackgroundRunning-Research.md) | [English](../../en/work/20261209-AppBackgroundRunning-Research.md) | [한국어](20261209-AppBackgroundRunning-Research.md) | [简体中文](../../zh-CN/work/20261209-AppBackgroundRunning-Research.md)
<!-- /language-nav -->

- 작성일: 2026-12-09
- 대상: `src/VideoCreator.App`(ASP.NET Core / .NET 10, 로컬 Web UI), 배포 형태 win-x64 / win-arm64 / osx-arm64
- 조사 방법:
  1. 코드 판독(줄 번호와 함께 인용)
  2. 실제 기기에서의 라이프사이클 실험(Windows 11, Release 빌드, 격리된 DataDir)
  3. 1차 자료(Microsoft Learn / dotnet/runtime 소스 / Apple Developer)
- 표기: **[실측]**은 실제 기기 실험으로 확인, **[코드]**는 소스에서 도출, **[자료]**는 1차 자료, **[미검증]**은 이번에 확인하지 못한 사항

---

## 0. 결론(요약)

1. **현재의 "닫기"는 3종류가 있으며, 각각 동작이 다릅니다.** 브라우저를 닫아도 생성 작업(JobQueue)은 계속되도록 설계되어 있습니다. 작업은 `BackgroundService`의 워커가 앱 중지용 토큰(`stoppingToken`)으로 실행하며, HTTP 요청의 토큰은 사용하지 않습니다(`JobQueue.cs:64`, `JobQueue.cs:285-287`). [코드](실제 작업으로는 실측하지 않음. §8 AT-05)
   - 실제 기기에서 확인할 수 있었던 것은 "HTTP 클라이언트가 연결을 끊어도 서버 프로세스 자체는 계속 동작한다"는 데까지입니다. [실측]
   - 한편, **프리뷰 재렌더링·최적화·QA 수정·소재 등록 등 10개 안팎의 장시간 API는 HTTP 요청에 연결된 취소 토큰(`RequestAborted`)으로 동작하므로, 탭을 닫으면 중단됩니다**. [코드]
   - **검은 콘솔 창을 [X]로 닫으면 앱은 0.7초 이내에 즉사합니다**. 종료 처리는 전혀 실행되지 않습니다. [실측]
   - **자식 프로세스인 ffmpeg는 부모가 죽어도 계속 남아 고아가 됩니다**. [실측]
2. 즉사의 근본 원인은 **.NET 10의 호환성이 깨지는 변경**입니다. .NET 10은 CTRL_CLOSE_EVENT(≒SIGHUP)의 기본 핸들러를 갖지 않으며, `ConsoleLifetime`도 SIGHUP을 등록하지 않습니다. [자료]
3. 권장 아키텍처는 **"사용자 세션 안에 상주하는, 콘솔 없는 트레이(메뉴 막대) 앱"**입니다. Windows 서비스나 LaunchDaemon은 권장하지 않습니다.
   - Windows 서비스는 Session 0에서 동작하므로, 다음 기능이 모두 사용자의 자격 증명이나 UI에 의존하고 있어 사용할 수 없게 됩니다: 폴더 선택 대화 상자, DPAPI(CurrentUser)로 암호화한 AI 키, `az login` / VS Code의 토큰 캐시. [코드][자료]
4. 구현은 4단계로 나눕니다. **Phase 0(작은 수정만으로 "닫으면 망가진다"를 없앰)을 최우선**으로 합니다.

   | Phase | 내용 | 주요 효과 |
   |---|---|---|
   | 0 | SIGHUP 핸들러, 자식 프로세스의 Job Object, 내보내기 큐의 영속화, 장시간 API를 요청에서 분리 | 닫아도 망가지지 않음·고아가 생기지 않음·큐가 사라지지 않음 |
   | 1 | Windows 트레이 상주(WinExe화, NotifyIcon, WM_QUERYENDSESSION, 실행 중에만 절전 억제, 선택적 자동 시작) | 화면을 닫아도 처리가 계속됨 |
   | 2 | macOS 메뉴 막대 상주(.app화, NSStatusItem, IOPMAssertion, App Nap 회피, SMAppService) | 위와 같음(Mac) |
   | 3 | 배포·제거·4개 언어 문서·인수 테스트 자동화 | 운영 품질 |

5. **절전(덮개를 닫음) 중에는 어떤 방식이든 처리가 계속되지 않습니다.** 이는 OS의 사양입니다. 할 수 있는 것은 "유휴 절전을 막는 것"과 "복귀 후 재개하는 것"입니다. 설계상 이 두 가지를 명확히 구분합니다. [자료]

---

## 1. "화면을 닫는다"의 분해

사용자가 말하는 "화면을 닫는다"에는 실제로 서로 다른 OS 이벤트가 섞여 있습니다. 대책도 각각 다릅니다.

| # | 조작 | OS／런타임에서 일어나는 일 | 현재 결과 | 필요한 대책 |
|---|---|---|---|---|
| S1 | 브라우저의 탭／창을 닫음 | HTTP 연결 끊김 → `HttpContext.RequestAborted` 발생 | JobQueue의 작업은 계속 **[실측]**. 요청에 연결된 장시간 API는 중단 **[코드]** | 장시간 처리를 요청에서 분리(Phase 0) |
| S2 | 검은 콘솔 창의 [X] | CTRL_CLOSE_EVENT(.NET에서는 SIGHUP) → 기본적으로 즉시 `ExitProcess` | **0.7초 만에 즉사. 종료 처리 없음. `instance.json`이 남음** **[실측]** | SIGHUP 처리(Phase 0) → 콘솔을 없앰(Phase 1) |
| S3 | Ctrl+C | SIGINT → `ConsoleLifetime`이 `StopApplication` | 정상 종료 경로(작업은 다음 시작 시 재개) **[코드]** | 현상 유지 |
| S4 | 로그아웃 | WM_QUERYENDSESSION / CTRL_LOGOFF_EVENT | user32가 로드되어 있으므로 콘솔 핸들러에는 전달되지 않음 **[실측+자료]** | 숨겨진 창에서 WM_QUERYENDSESSION을 받음(Phase 1) |
| S5 | 종료／다시 시작(Windows Update 포함) | 위와 같음 + CTRL_SHUTDOWN_EVENT | 위와 같음 | 위와 같음 + `ShutdownBlockReasonCreate` + 다음 시작 시 재개 |
| S6 | 덮개를 닫음／절전 버튼 | 사용자 조작에 의한 절전. 전원 요청은 무시됨 | 모두 멈추고 복귀 후 계속(프로세스는 살아 있음) | 막을 수 없음. 복귀 시 상태 점검만 |
| S7 | 방치로 인한 유휴 절전 | 전원 요청이 없으면 절전에 들어감 | 장시간 내보내기 중에 절전에 들어갈 수 있음 | 처리 중에만 `ES_SYSTEM_REQUIRED`를 설정(Phase 1) |
| S8 | Mac에서 터미널을 닫음 | SIGHUP | .NET 10에서는 즉사(S2와 같은 구조) **[자료에서 추론·미검증]** | Phase 0의 SIGHUP 처리 + Phase 2 |
| S9 | 크래시／강제 종료 | TerminateProcess / SIGKILL | 작업은 다음 시작 시 재개. 내보내기 큐는 소실 **[코드]** | 큐 영속화 + Job Object |

---

## 2. 현재 아키텍처 분석 [코드]

### 2.1 프로세스 모델

```mermaid
flowchart LR
  U[사용자] -->|run.cmd / 단일 exe| C[콘솔 호스트<br/>conhost / Windows Terminal]
  C --> P[VideoCreator.App<br/>Kestrel 127.0.0.1:8765]
  P -->|Process.Start| B[기본 브라우저]
  B -->|HTTP + SSE| P
  P --> Q[JobQueue<br/>BackgroundService 워커 1개]
  P --> W[AudioHealthWorker / BrandKitWorker<br/>Task.Run fire-and-forget]
  Q --> F[ffmpeg / python 자식 프로세스]
  P --> D[(SQLite videocreator.db<br/>instance.lock / instance.json)]
```

| 관점 | 현재 | 근거 |
|---|---|---|
| 실행 형태 | 콘솔 앱. `OutputType` 지정 없음. Windows에서는 WinForms를 폴더 대화 상자 전용으로 활성화 | `src/VideoCreator.App/VideoCreator.App.csproj:8-10` |
| 수신 대기 | 루프백만(NFR-SEC-01) | `Program.cs:88`, `docs/PRD.md:764` |
| 단일 인스턴스 | DataDir의 `instance.lock`을 배타적으로 열고, `instance.json`에 url / pid / version을 공개. 두 번째 실행은 기존 URL을 엶 | `SingleInstance.cs:20-33`, `Program.cs:34` |
| 정상 종료 표시 | `ApplicationStopped` → `SingleInstance.Dispose`가 `instance.json`을 삭제 | `Program.cs:142`, `SingleInstance.cs:55-59` |
| 작업 | 워커 1개의 `BackgroundService`. 중지 시에는 "미완료 상태로 남기고 다음 시작 시 재개"(NFR-REL-02) | `JobQueue.cs:237-239`, `JobQueue.cs:271-273`, `docs/PRD.md:748` |
| 내보내기／프리뷰 상태 | **메모리상의 `ConcurrentDictionary`뿐** | `JobQueue.cs:53-54`, `JobQueue.cs:177` |
| 자식 프로세스 | `UseShellExecute=false, CreateNoWindow=true`. Kill은 `ct` 발생 시에만(`entireProcessTree`) | `src/VideoCreator.Core/Media/FFmpeg.cs:106-121` |
| 그 밖의 자식 프로세스 시작 위치 | AudioRepair(402, 431), SlideDecks(288), SuperResolution(162) | 각 파일의 해당 줄 |
| 사용자에 의존하는 리소스 | STA 스레드의 WinForms 폴더 대화 상자, DPAPI CurrentUser, DefaultAzureCredential(az / VS Code 캐시) | `FolderPicker.cs:52-53`, `AiSettingsStore.cs:20`, `src/VideoCreator.Core/Selection/AiConnection.cs:61-65` |
| macOS 배포 | `.app`이 아니라 ad-hoc 서명한 단일 실행 파일 | `scripts/publish-single-file.ps1:86-89` |

### 2.2 요청에 연결된 장시간 처리(S1에서 중단되는 것)

Minimal API 핸들러 인수 `CancellationToken`은 `HttpContext.RequestAborted`에 바인딩됩니다. [자료: ASP.NET Core의 parameter binding(특수 형식)]
따라서 아래 처리는 탭을 닫으면(또는 새로 고침·이동하면) 중단됩니다. FFmpeg도 `ct.Register(Kill)`로 중지됩니다.

| 엔드포인트 | 위치 | 처리 내용 |
|---|---|---|
| `POST /projects/{id}/assets`(및 `/upload`) | `Api.cs:493`, `Api.cs:500` | probe + SHA-256(대용량 파일에서는 수십 초) |
| `POST /assets/{id}/pip-scenes` | `Api.cs:584` | 장면 분석 |
| `POST /assets/{id}/deck` | `Api.cs:595` | 슬라이드 변환 |
| `POST /assets/{id}/speaker-scene` | `Api.cs:692` | 화자 장면 검출 |
| `POST /projects/{id}/scene-cards` | `Api.cs:881` | 장면 카드 생성(AI) |
| `POST /editplans/{id}/qa/repair` | `Api.cs:1239` | QA 수정 |
| `POST /editplans/{id}/optimize` | `Api.cs:1262` | 최적화 |
| `POST /editplans/{id}/preview` | `Api.cs:1301` | **프리뷰 재렌더링**(`Previews`로 진행률 공개) |
| body-trim analyze | `BodyTrimApi.cs:22` | 본편 트림 분석 |

PRD의 UX-05(`docs/PRD.md:725`)는 "브라우저를 닫아도 작업은 계속된다"고 정하고 있습니다. 그러나 이것이 성립하는 것은 JobQueue를 거치는 처리뿐입니다. 이 불일치는 사양과 구현의 차이로 다뤄야 합니다.

### 2.3 문서의 기술과 실제 동작

| 기술 | 위치 | 실제 |
|---|---|---|
| "검은 창은 닫지 마세요. 닫으면 앱이 멈춥니다" | `users-guide/quickstart.md:70` | 맞음. 다만 "멈춘다"의 실태는 **즉사**(종료 처리 없음·고아가 남음) |
| "열린 창을 닫거나 Ctrl+C"로 종료 | `users-guide/overview.md:126` | 창을 닫는 것은 비정상 종료. Ctrl+C만 정상 경로 |
| `run.cmd`의 echo "Close this window or press Ctrl+C to stop" | `run.cmd` | 위와 같음 |

---

## 3. 실제 기기 실험 [실측]

### 3.1 환경과 방법

- Windows 11(x64). 기본 터미널은 Windows Terminal(ConPTY). .NET 10. `VideoCreator.App.dll`의 Release 빌드.
- 격리 설정:

  ```
  VideoCreator__DataDir / __ProjectsDir = 임시 폴더
  VideoCreator__Port = 18765
  VideoCreator__OpenBrowser = false
  VideoCreator__AllowPortFallback = false
  ```
- [X] 버튼 재현: 보조 프로세스에서 `AttachConsole(pid)` → `GetConsoleWindow()` → `PostMessage(WM_CLOSE)`를 실행합니다(스크립트는 부록 A).
- 정상 종료 판정: `instance.json`이 남아 있지 않을 것(`ApplicationStopped`가 실행되었을 것)과, 로그에 `Application is shutting down`이 출력되어 있을 것.

### 3.2 결과

| 실험 | 결과 | 횟수 |
|---|---|---|
| 시작 → `/api/health` | 0~2초 만에 200 | 3 |
| HTTP 클라이언트 연결 끊김 후 health(서버 프로세스 생존 확인만. 생성 작업의 계속 여부는 검증하지 않음) | 200(서버 계속) | 2 |
| 콘솔 창에 WM_CLOSE | **0.7초 이내에 종료. `Application is shutting down` 없음. `instance.json`이 남음** | 2 |
| 고아 테스트: `CreateNoWindow`로 시작한 `ffmpeg -re ... -t 600`의 부모 콘솔을 닫음 | **부모는 종료되고 ffmpeg는 계속 살아 있었음**(수동으로 정리) | 1 |
| 앱 프로세스의 모듈 | `user32.dll`·`gdi32.dll`은 **시작 직후부터 로드되어 있음**(WinForms가 로드되지 않은 시점에도) | 1 |
| `Stop-Process`(TerminateProcess) | `instance.json`이 남음(예상대로) | 1 |

### 3.3 해석

- `instance.json`이 남아도 실제 피해는 작습니다. 잠금은 프로세스 종료 시 OS가 해제합니다. 다음 시작 시에는 `TryAcquire`에 성공해 덮어씁니다. 두 번째로 시작한 쪽도 health를 확인하므로 오래된 URL을 열지 않습니다(`SingleInstance.cs:46-52`).
  - 문제는 "종료 처리가 실행되지 않는 것" 그 자체입니다. 로그가 플러시되지 않고, 자식 프로세스는 고아가 되며, 내보내기 큐는 사라집니다.
- user32가 이미 로드되어 있으므로 `SetConsoleCtrlHandler`로는 CTRL_LOGOFF_EVENT / CTRL_SHUTDOWN_EVENT를 받을 수 없습니다. [자료]
  - 따라서 S4 / S5는 창 메시지(WM_QUERYENDSESSION)로만 확실하게 포착할 수 있습니다.

### 3.4 측정하지 못한 것

- Ctrl+C의 소요 시간: 외부에서 `GenerateConsoleCtrlEvent`를 보내도 ConPTY 아래·다른 프로세스 그룹이라 전달되지 않았습니다. 수동 Ctrl+C로 측정하는 절차는 §8에 있습니다.
- 브라우저를 닫은 뒤의 생성 작업 계속 여부: 실제 소재를 준비한 프로젝트가 필요하므로 실제 작업으로는 실시하지 않았습니다. 작업이 `stoppingToken`으로 동작한다는 점(`JobQueue.cs:285-287`)에서 도출했습니다. 검증 절차는 §8 AT-05에 있습니다.
- 탭을 닫았을 때의 프리뷰 중단: 실제 소재를 준비한 프로젝트가 필요합니다. 코드와 바인딩 사양에서 도출했습니다. 검증 절차는 §8 AT-04에 있습니다.
- `powercfg /requests`: 관리자 권한이 필요하므로 실시하지 않았습니다.
- macOS: 실제 기기가 없어 실시하지 않았습니다.

---

## 4. 1차 자료에서 얻은 제약 [자료]

| # | 사실 | 설계에 미치는 영향 | 출처 |
|---|---|---|---|
| R1 | .NET 10은 런타임에 의한 CTRL_CLOSE / CTRL_SHUTDOWN(≒SIGHUP / SIGTERM)의 기본 처리를 폐지. OS 기본값(즉시 종료)에 맡겨지며 `ProcessExit`도 발생하지 않음. 대처는 `PosixSignalRegistration.Create(PosixSignal.SIGHUP, …)` | S2 / S8 즉사의 직접 원인. Phase 0에서 SIGHUP을 등록 | https://learn.microsoft.com/dotnet/core/compatibility/core-libraries/10.0/sigterm-signal-handler |
| R2 | `ConsoleLifetime`(release/10.0)은 SIGINT / SIGQUIT / SIGTERM만 등록. SIGHUP은 등록하지 않음 | 위와 같음(실측과 일치) | https://raw.githubusercontent.com/dotnet/runtime/release/10.0/src/libraries/Microsoft.Extensions.Hosting/src/Internal/ConsoleLifetime.netcoreapp.cs |
| R3 | 핸들러의 유예: CTRL_CLOSE는 5초. LOGOFF는 5초(quick 모드에서는 500 ms). 서비스의 SHUTDOWN은 20초 | SIGHUP 시에는 약 4.5초로 "중단을 기록하고 종료"에 한정. 완주는 노리지 않음 | https://learn.microsoft.com/windows/console/handlerroutine |
| R4 | user32 / gdi32를 로드한 프로세스에서는 콘솔 핸들러에 LOGOFF / SHUTDOWN이 전달되지 않음. 숨겨진 창에서 WM_QUERYENDSESSION을 처리하라 | Phase 1의 숨겨진 창이 필수 | https://learn.microsoft.com/windows/console/setconsolectrlhandler / https://learn.microsoft.com/windows/console/registering-a-control-handler-function |
| R5 | 종료를 막고 싶은 이유는 `ShutdownBlockReasonCreate`로 표시. WM_QUERYENDSESSION은 짧은 시간 안에 반환. 최종적인 거부는 불가 | "내보내는 중입니다"라고 표시하면서 상태를 저장하고 재개에 의존 | https://learn.microsoft.com/windows/win32/shutdown/shutdown-changes-for-windows-vista / https://learn.microsoft.com/windows/win32/shutdown/wm-queryendsession |
| R6 | `SetThreadExecutionState(ES_CONTINUOUS\|ES_SYSTEM_REQUIRED)`는 작업 중에만 설정하고 바로 해제(상시 유지는 안티패턴). `PowerSetRequest`는 사용자 조작에 의한 절전에는 무효. Modern Standby의 배터리 구동 시에는 절전 전환 후 5분이면 무효 | S6은 막을 수 없음. S7만 대책 | https://learn.microsoft.com/windows/win32/power/about-power-management / https://learn.microsoft.com/windows/win32/api/winbase/nf-winbase-powersetrequest |
| R7 | Session 0 격리: 서비스는 대화형 UI를 가질 수 없음 | 폴더 대화 상자가 망가짐. 서비스 방식을 채택하지 않는 근거 | https://learn.microsoft.com/windows/win32/services/service-changes-for-windows-vista |
| R8 | `ProcessStartInfo.KillOnParentExit`는 **.NET 11**에서 추가(내부적으로 `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`) | .NET 10에서는 Job Object를 P/Invoke로 직접 구현. .NET 11 전환 시 교체 | https://learn.microsoft.com/dotnet/api/system.diagnostics.processstartinfo.killonparentexit?view=net-11.0 |
| R9 | 알림 영역의 아이콘은 상주 중인 상태를 나타내는 용도로 한정. `RegisterApplicationRestart`로 업데이트 후 다시 시작에 참여 가능 | 트레이 설계와 다시 시작 대응 | https://learn.microsoft.com/windows/win32/shell/notification-area / https://learn.microsoft.com/windows/win32/uxguide/winenv-notification / https://learn.microsoft.com/windows/win32/api/winbase/nf-winbase-registerapplicationrestart |
| R10 | macOS 13+의 `SMAppService`로 로그인 항목이나 LaunchAgent를 등록(.app 번들과 서명이 전제) | Phase 2에서 .app화가 전제가 됨 | https://developer.apple.com/documentation/servicemanagement/smappservice |
| R11 | macOS의 App Nap은 `NSProcessInfo.beginActivity`로 처리 중에만 회피. 절전 억제는 IOKit의 `IOPMAssertionCreateWithName(kIOPMAssertionTypePreventUserIdleSystemSleep)` | S7의 Mac 버전 | Apple Developer Documentation(ProcessInfo / IOKit Power Management) |
| R12 | Minimal API의 `CancellationToken` 인수는 `HttpContext.RequestAborted`에 바인딩됨 | §2.2의 근거 | https://learn.microsoft.com/aspnet/core/fundamentals/minimal-apis/parameter-binding |

---

## 5. 방식 비교

### 5.1 평가 축

- (a) 화면을 닫아도 계속됨
- (b) 기존 기능을 유지할 수 있음(폴더 대화 상자·DPAPI·Azure 자격 증명)
- (c) 관리자 권한이 필요 없음
- (d) Windows와 macOS 모두에서 구현 가능
- (e) 중지·제거가 알기 쉬움
- (f) 구현량
- (g) 보안 측면의 변화

### 5.2 비교표

| 방식 | a | b | c | d | e | f | g | 판정 |
|---|---|---|---|---|---|---|---|---|
| A. 현상 유지 + Phase 0만(콘솔은 남기고, 닫아도 올바르게 종료·재개) | △(닫으면 멈추지만 망가지지 않음) | ◎ | ◎ | ◎ | ◎ | 소 | 변화 없음 | **필수 전제** |
| B. **사용자 세션 내 트레이 상주 앱**(WinExe + NotifyIcon / macOS NSStatusItem) | ◎ | ◎ | ◎ | ○(Mac은 .app화 필요) | ○(트레이의 "종료") | 중 | 변화 없음(루프백·동일 사용자) | **권장** |
| C. B + 로그온 시 자동 시작(HKCU Run / SMAppService 로그인 항목) | ◎ | ◎ | ◎ | ○ | ○(설정에서 ON/OFF) | 소(B에 추가) | 상주 시간이 늘어남 | 선택(기본 OFF) |
| D. Windows 서비스(LocalSystem 또는 전용 계정) | ◎(로그오프 후에도 계속) | ✕(대화 상자·DPAPI CurrentUser·az / VS Code 자격 증명을 사용할 수 없음) | ✕ | ✕(Windows만) | △ | 대 | 악화(높은 권한으로 상주하는 HTTP) | 채택 안 함 |
| E. 작업 스케줄러(로그온 시·사용자 권한으로 "숨김" 실행) | ○ | ○(사용자 권한이면 대화 상자 외에는 가능) | ○ | ✕ | △(중지 방법을 알기 어려움) | 소 | 변화 없음 | C의 대안(회사 PC에서 Run 키가 금지된 경우) |
| F. MSIX + StartupTask | ○ | ○ | ○ | ✕ | ◎ | 대(패키지화·서명) | 변화 없음 | 향후 배포 방식으로 검토 |
| G. macOS LaunchAgent(사용자 단위 launchd) | ◎ | ○(사용자 세션) | ◎ | Mac만 | △ | 중 | 변화 없음 | Phase 2 내부 구현 후보 |
| H. LaunchDaemon(root) | ◎ | ✕ | ✕ | Mac만 | △ | 대 | 악화 | 채택 안 함 |

### 5.3 판단 이유(ADR 형식)

- **결정:** B(+ 선택적으로 C)를 채택합니다. 전제로 A(Phase 0)를 먼저 넣습니다.
- **이유:**
  1. 필요한 것은 "화면을 닫아도 계속되는 것"입니다. "로그오프 후에도 계속되는 것"까지는 요구되지 않습니다.
  2. 사용자 리소스에 대한 의존이 3곳 있으며(`FolderPicker.cs:52-53`, `AiSettingsStore.cs:20`, `AiConnection.cs:61-65`), 서비스화하면 이것들이 망가집니다.
  3. 관리자 권한이 필요 없습니다.
  4. 기존 단일 인스턴스 메커니즘과 루프백 한정이라는 전제를 그대로 사용할 수 있습니다.
- **기각한 안:**
  - D / H는 권한과 자격 증명 모델이 맞지 않습니다.
  - F는 배포 비용이 크므로 향후로 미룹니다.

---

## 6. 권장 아키텍처

### 6.1 구성

```mermaid
flowchart TB
  subgraph UserSession[사용자의 로그온 세션]
    T[트레이 / 메뉴 막대<br/>NotifyIcon・NSStatusItem<br/>열기・상태・일시 중지・종료]
    H[숨겨진 창<br/>WM_QUERYENDSESSION / WM_ENDSESSION<br/>WM_POWERBROADCAST]
    subgraph Proc[VideoCreator.App 단일 프로세스・콘솔 없음]
      K[Kestrel 127.0.0.1]
      L[ActivityLease<br/>실행 중 카운트]
      J[JobQueue + 영속 ExportQueue<br/>+ BackgroundWork 등록부]
      PW[PowerGuard<br/>ES_SYSTEM_REQUIRED / IOPMAssertion]
      SB[ShutdownGuard<br/>ShutdownBlockReasonCreate]
      JO[ChildProcessJob<br/>KILL_ON_JOB_CLOSE]
      LG[파일 로그]
    end
    BR[브라우저 UI]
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

### 6.2 라이프사이클

```mermaid
stateDiagram-v2
  [*] --> Starting
  Starting --> Idle: Kestrel 시작 / 트레이 표시 / 중단된 작업 재개
  Idle --> Busy: 작업・내보내기・프리뷰 시작(Lease 획득)
  Busy --> Idle: 모두 완료(Lease 해제 → 전원 요청과 종료 사유 해제)
  Busy --> Busy: 브라우저를 닫음(영향 없음)
  Idle --> Stopping: 트레이 "종료" / Ctrl+C / SIGHUP / WM_ENDSESSION
  Busy --> ConfirmQuit: 트레이 "종료"
  ConfirmQuit --> Stopping: 사용자가 확인
  Busy --> Stopping: WM_ENDSESSION / SIGHUP(중단을 기록, 다음에 재개)
  Stopping --> [*]: 자식 프로세스 종료・instance.json 삭제・로그 플러시
```

### 6.3 설계 원칙

1. **장시간 처리의 수명은 HTTP 요청이 아니라 앱에 속하게 합니다.** HTTP는 "시작"과 "상태 구독"만 담당합니다.
2. **전원 요청과 종료 억제는 `ActivityLease`의 참조 카운트가 1 이상인 동안만 유효하게 합니다.** 상시 유지하지 않습니다(R6).
3. **어떤 종료 경로에서도 상태가 저장되도록** 합니다. 완료를 보장하는 것이 아니라 "재개할 수 있음"을 보장합니다(R3, R5).
4. **자식 프로세스의 수명은 OS가 강제하게 합니다**(Job Object / 프로세스 그룹). 부모가 즉사해도 고아를 남기지 않기 위해서입니다.
5. **보안 전제(루프백 한정·`X-VideoCreator` 헤더·단일 사용자)는 바꾸지 않습니다.** 상주 시간이 늘어나도 공격 표면은 늘리지 않습니다.

---

## 7. 구현 계획

### Phase 0: "닫아도 망가지지 않음"(소규모·최우선)

| # | 변경 | 대상 | 요점 |
|---|---|---|---|
| 0-1 | SIGHUP 등록 | `Program.cs`(`app.Run()` 직전) | `PosixSignalRegistration.Create(PosixSignal.SIGHUP, ctx => { ctx.Cancel = true; lifetime.StopApplication(); stopped.Wait(TimeSpan.FromSeconds(4.5)); })`. Windows에서는 CTRL_CLOSE의 5초 이내에 반환해야 함(R3). `HostOptions.ShutdownTimeout`도 4초 정도로 맞춤 |
| 0-2 | 자식 프로세스를 Job Object에 넣음 | `FFmpeg.cs:106-121` 외 §2.1의 시작 위치 | `CreateJobObject` + `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`를 프로세스 전체에서 하나 만들고 `AssignProcessToJobObject`함. 공통 `ChildProcesses.Start(psi)`로 집약. macOS / Linux는 프로세스 그룹 + 종료 시 `kill(-pgid)`. .NET 11로 전환하면 `KillOnParentExit=true`로 교체(R8) |
| 0-3 | 내보내기 큐 영속화 | `JobQueue.cs:53` | `Exports`를 Store(SQLite)의 `Kinds.Export`에 저장. 시작 시 `Queued`/`Running`을 다시 투입(출력은 `.part.mp4` → `File.Move`의 원자적 교체이므로 다시 실행해도 안전: `Renderer.cs:839-843`) |
| 0-4 | 장시간 API를 요청에서 분리 | `Api.cs`의 §2.2 각 엔드포인트 | 예: `JobQueue`에 `RunDetached(key, work)`를 추가하고 `stoppingToken`과 명시적 취소로만 멈추게 함. API는 202 + 상태 URL을 반환. UI는 기존 `Previews` / SSE와 같은 방식으로 폴링 또는 구독. 소재 등록처럼 몇 초 만에 끝나는 처리는 대상에서 제외해도 됨 |
| 0-5 | fire-and-forget 워커의 중지 연동 | `AudioHealthWorker.cs:23`, `BrandKitWorker.cs:42` | `CancellationToken.None`을 `IHostApplicationLifetime.ApplicationStopping`으로 교체 |
| 0-6 | 문서 정정 | `users-guide/quickstart.md:70,150`, `overview.md:126,189`, `run.cmd` | "닫기＝즉시 중지(처리는 다음에 재개)"라고 정확히 기술. 저장소 규약에 따라 `users-guide/{en,ko,zh-CN}`에도 반영하고 `node scripts/verify-localized-docs.mjs`를 실행 |

### Phase 1: Windows 트레이 상주

| # | 변경 | 요점 |
|---|---|---|
| 1-1 | WinExe화(콘솔 없음) | `VideoCreator.App.csproj`의 Windows 조건에 `<OutputType>WinExe</OutputType>`. `--console` 인수로 기존 표시도 남김(`AllocConsole`). 단일 파일 게시 프로필과 `verify-single-file.ps1`을 업데이트 |
| 1-2 | 파일 로그 | `{DataDir}/logs/app-YYYYMMDD.log`(일별 로테이션·7일 보존). 콘솔이 없어지므로 필수. 트레이에서 "로그 열기" |
| 1-3 | 트레이 UI | 전용 STA 스레드에서 `Application.Run(new TrayContext())`(WinForms는 이미 활성화됨). 메뉴: 열기 / 실행 중인 처리(건수) / 자동 시작 ON・OFF / 종료. 도구 설명에 진행률 %를 표시. 완료 시 토스트 알림은 선택 |
| 1-4 | 세션 종료 처리 | `TrayContext` 안의 숨겨진 창에서 `WM_QUERYENDSESSION`을 받음. Lease가 있으면 `ShutdownBlockReasonCreate("내보내는 중…")`를 표시한 뒤 TRUE를 반환(거부하지 않음). `WM_ENDSESSION(wParam=TRUE)`에서 `StopApplication`을 호출하고 몇 초 대기(R4, R5) |
| 1-5 | 전원 | `PowerGuard`: Lease가 0에서 1이 되면 `SetThreadExecutionState(ES_CONTINUOUS\|ES_SYSTEM_REQUIRED)`, 1에서 0이 되면 `ES_CONTINUOUS`로 해제. 디스플레이는 꺼져도 됨(`ES_DISPLAY_REQUIRED`는 사용하지 않음). Modern Standby 기기에서 확실히 하려면 `PowerCreateRequest` + `PowerRequestExecutionRequired`를 검토(R6) |
| 1-6 | 다시 시작에 참여 | `RegisterApplicationRestart("--resume", RESTART_NO_CRASH\|RESTART_NO_HANG)`. Windows Update로 다시 시작한 뒤 자동으로 돌아옴(R9). 기본 ON으로 할지는 판단 필요 |
| 1-7 | 단일 인스턴스 활성화 | 두 번째 실행은 기존 `instance.json`을 사용해 브라우저를 엶(현행 메커니즘 재사용. 새 IPC는 불필요) |
| 1-8 | 자동 시작(선택·기본 OFF) | `HKCU\Software\Microsoft\Windows\CurrentVersion\Run\VideoCreator = "<exe>" --background`(브라우저를 열지 않음). 설정 화면과 트레이에서 전환. 회사 PC용 대안은 E안 |
| 1-9 | "종료" 확인 | Lease가 있으면 "내보내는 중입니다. 종료하면 다음 시작 시 재개합니다"라고 확인 |

### Phase 2: macOS

| # | 변경 | 요점 |
|---|---|---|
| 2-1 | `.app` 번들화 | `Info.plist`에 `LSUIElement=true`(Dock 숨김). 현재는 단일 실행 파일뿐(`publish-single-file.ps1:86-89`). SMAppService와 알림에는 번들과 서명(이상적으로는 공증)이 필요 |
| 2-2 | 메뉴 막대 | `NSStatusItem`을 네이티브 상호 운용으로 호출(Objective-C 런타임의 P/Invoke 또는 작은 Swift 헬퍼를 동봉). 기능은 Windows와 같음 |
| 2-3 | 전원·App Nap | Lease에 연동해 `IOPMAssertionCreateWithName(PreventUserIdleSystemSleep)`과 `NSProcessInfo.beginActivity(.userInitiated)`를 사용 |
| 2-4 | 자동 시작 | `SMAppService.mainApp.register()`(로그인 항목). LaunchAgent가 필요하면 `SMAppService.agent(plistName:)` |
| 2-5 | SIGHUP / SIGTERM | Phase 0-1의 등록이 그대로 작동. `.app`화하면 터미널을 닫는 조작 자체가 없어짐 |

### Phase 3: 배포·운영

- 제거: Run 키와 로그 폴더를 삭제합니다. DataDir은 확인 후 남깁니다. Mac은 `SMAppService.unregister()`를 호출합니다. `install.ps1`(시작 메뉴 바로 가기)을 `--background` 대응으로 업데이트합니다.
- PRD 업데이트: UX-05를 "JobQueue 이외의 장시간 처리도 포함"으로 확장하고, NFR에 "종료 경로의 망라"를 추가합니다.
- 인수 테스트(§8) 중 AT-01~AT-05를 CI(windows-latest)에서 자동화합니다.

### 견적 기준

| Phase | 규모감 | 의존 |
|---|---|---|
| 0 | 소~중(0-4의 UI 변경이 가장 큼) | 없음 |
| 1 | 중 | Phase 0 |
| 2 | 중~대(.app화와 서명 정비) | Phase 0 |
| 3 | 소 | 1, 2 |

---

## 8. 인수 테스트(제삼자가 재현할 수 있는 절차)

공통 준비: `pwsh scripts/get-tools.ps1`을 실행합니다. 환경 변수 `VideoCreator__DataDir` / `__ProjectsDir` / `__Port` / `__OpenBrowser=false`로 격리하고, `X-VideoCreator: 1` 헤더를 붙여 API를 호출합니다.

| ID | 목적 | 절차 | 합격 기준 | 현재 |
|---|---|---|---|---|
| AT-01 | 콘솔의 [X]로 정상 종료됨 | 부록 A의 `close` 시나리오 | 로그에 `Application is shutting down`. `instance.json`이 사라짐. 종료까지 5초 이내 | **불합격**(즉사·남음) |
| AT-02 | 자식 프로세스가 고아가 되지 않음 | 장시간 내보내기 실행 중에 앱을 `Stop-Process -Id <pid>`로 강제 종료 → 10초 후 `Get-CimInstance Win32_Process -Filter "Name='ffmpeg.exe'"`를 확인 | DataDir 아래를 처리하는 ffmpeg가 0개 | **불합격**(부록 A의 `orphan`으로 같은 구조를 확인함) |
| AT-03 | 내보내기 큐가 다시 시작 후에도 남음 | 2개를 큐에 넣음 → 첫 번째 실행 중에 강제 종료 → 다시 시작 → `/api/editplans/{id}/exports`를 확인 | 2개 모두 완료됨 | 불합격(메모리뿐) |
| AT-04 | 탭을 닫아도 프리뷰가 계속됨 | `curl -m 2 -X POST -H "X-VideoCreator: 1" .../api/editplans/{id}/preview`(2초에 끊음) → 진행률 API를 폴링 | 진행률이 100%까지 진행되고 결과물이 생성됨 | 불합격(코드에서 도출) |
| AT-05 | 화면을 닫아도 생성이 계속됨 | 작업 시작 → 브라우저를 닫음 →(Phase 1 이후) 트레이만 있는 상태에서 완료를 기다림 | 작업이 Ready. 트레이 알림 | 브라우저: 합격 예상(코드에서 도출, 실제 작업으로는 실시하지 않음). 콘솔: Phase 1 |
| AT-06 | 처리 중에만 절전을 억제함 | 관리자 PowerShell에서 `powercfg /requests`(실행 중과 완료 후 2회) | 실행 중에는 SYSTEM 칸에 VideoCreator, 완료 후에는 사라짐 | 실시하지 않음(관리자 권한 필요) |
| AT-07 | 로그아웃／종료 | 작업 실행 중에 로그아웃 → 다시 로그온 → 시작(또는 자동 시작) | `instance.json`이 없는 상태로 이전에 종료되어 있음(Phase 1 이후). 작업이 재개되어 완료됨 | 실시하지 않음 |
| AT-08 | 단일 인스턴스 | 트레이 상주 중에 exe를 한 번 더 실행 | 새 프로세스는 즉시 종료되고 기존 URL이 열림 | 현행 메커니즘으로 합격 예상 |
| AT-09 | Mac에서 터미널을 닫음 | `./VideoCreator`를 시작 → 터미널 창을 닫음 → `ls $DataDir/instance.json` | 존재하지 않음(정상 종료) | 실시하지 않음(Mac 없음) |
| AT-10 | 자동 시작 정리 | 설정에서 ON → OFF → `reg query HKCU\Software\Microsoft\Windows\CurrentVersion\Run /v VideoCreator` | 항목이 없음 | Phase 1 |

AT-01 / AT-02 판정에는 외부 관측(OS의 프로세스 목록·파일 유무·로그)만 사용합니다. 앱 자체의 보고에는 의존하지 않습니다.

---

## 9. 위험과 실패 모드

| 위험 | 내용 | 완화책 |
|---|---|---|
| 상주하고 있다는 것을 알아채지 못함 | 트레이는 오버플로(∧)에 숨겨지기 쉬움 | 처음 한 번만 "백그라운드에서 실행 중"이라고 토스트 알림을 표시. 설정에서 "닫으면 종료"도 선택할 수 있게 함 |
| 전력 소비 | 전원 요청 해제 누락 | Lease로 참조 카운트하고 `finally`에서 반드시 해제. AT-06으로 확인 |
| 덮개를 닫았을 때의 오해 | 절전 중에 처리가 진행된다고 기대함 | UI와 문서에 "절전 중에는 멈추고, 복귀 후 계속된다"고 명기 |
| 5초 유예 초과 | SIGHUP / 로그오프 시 종료 처리가 시간 안에 끝나지 않음 | 종료 시에는 "상태 기록"만 하고 렌더링 완주는 노리지 않음. 작업 재개는 기존 NFR-REL-02에 맡김 |
| Job Object와 기존 Job | 부모가 이미 Job에 속해 있는 경우(일부 터미널이나 CI) | Windows 8 이후에는 중첩 Job이 가능. 실패 시 로그에 기록하고 기존 `ct`에 의한 Kill로 폴백 |
| WinExe화로 진단이 어려워짐 | 콘솔 출력이 없어짐 | 파일 로그, `--console` 인수, 트레이의 "로그 열기" |
| 두 번째 DataDir | 다른 DataDir의 인스턴스 2개가 트레이에 2개 나란히 표시됨 | 도구 설명에 DataDir을 표시 |
| 로컬 공격 표면 | 상주 시간이 늘어남 | 루프백 한정·CSRF 헤더를 유지. 새 포트나 IPC는 추가하지 않음 |
| macOS 서명 | ad-hoc 서명으로는 로그인 항목·알림·Gatekeeper에서 제약이 있음 | Developer ID와 공증 정비를 Phase 2의 전제로 함 |

---

## 10. 미해결·판단 필요 사항

1. "화면을 닫으면"의 기본 동작을 **상주(트레이에 남음)**로 할지, **종료(단, 정상 종료하고 다음에 재개)**로 할지. 권장은 처리 중에만 상주하고 유휴 시에는 종료를 선택할 수 있는 설정입니다.
2. 로그온 시 자동 시작의 기본값(권장은 OFF).
3. `RegisterApplicationRestart`를 기본으로 활성화할지.
4. 장시간 API 분리(0-4)에서 UI가 상태를 어떻게 추적할지(기존 SSE에 통합할지, 폴링으로 할지).
5. 미검증 항목: Ctrl+C 경로의 소요 시간, 브라우저를 닫은 뒤의 생성 작업 계속 여부, 탭을 닫았을 때의 프리뷰 중단, `powercfg /requests`, macOS 전반. AT-04 / AT-05 / AT-06 / AT-09로 확인하십시오.

**결정(2026-12-09):** 1 = 상주(처리 유무와 관계없이 알림 영역에 남음), 2 = OFF, 3 = 활성화, 4 = 기존 SSE에 통합, 5 = 모두 실측하여 방식을 확정한다. 구현과 실측 결과는 §11에 정리합니다.

---

## 11. 구현 결과와 실측(Phase 0 + Phase 1)

§10의 결정에 따라 Phase 0(모든 OS)과 Phase 1(Windows)을 구현했습니다. macOS는 Phase 0 부분만 대상이며, osx-arm64 빌드가 통과하는 것까지 확인했습니다.

### 11.1 구현한 구성

| 요소 | 구현 | 대응하는 Phase |
|---|---|---|
| 자식 프로세스 동반 종료 | `ChildProcesses.cs`. Windows에서는 `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`의 Job Object에 FFmpeg 등을 넣음 | 0 |
| 요청에서 분리 | `BackgroundWork.cs`. 프리뷰·최적화·QA 수정·소재 등록 등을 요청의 토큰이 아니라 앱 중지 토큰으로 실행. 같은 키의 요청은 실행 중인 처리에 합류 | 0 |
| 내보내기 큐 영속화 | `JobQueue.cs`. 대기열을 파일에 저장하고 다음 시작 시 재개 | 0 |
| 실행 중인 처리의 가시화 | `ActivityHub.cs`와 `/api/activity`. 기존 SSE에 통합하고, 모든 화면의 헤더에 「실행 중 N개」와 대상 프로젝트로의 링크를 표시(`activity.js`) | 0(결정 4) |
| 파일 로그 | `FileLog.cs`. DataDir의 `logs`에 일별 파일을 만들고 7일이 지난 것은 삭제 | 1 |
| 콘솔 없는 상주 | WinExe화와 `TrayIcon.cs`(「VideoCreator 열기」／「Windows 로그인 시 시작」／「로그 폴더 열기」／「종료」). 종료는 처리 중에 확인. 처음 한 번만 풍선 알림으로 상주를 알림. 완료 알림은 동영상 하나의 큰 단계마다 한 번만(「「…」 동영상의 분석이 끝났습니다.」／내보내기. 실패도 알리고, 일시 중지·취소·종료에 의한 중단이나 미리 보기 같은 작은 처리에서는 알리지 않음. 클릭하면 해당 화면을 엶) | 1(결정 1) |
| 로그인 시 시작 | `AutoStart`(`DesktopIntegration.cs`). HKCU의 Run 값에 `--background`를 씀. 기본은 꺼짐이며 관리자 권한은 필요 없음. 작업 관리자의 [시작 앱]에서 비활성화되어 있으면 감지해서 표시 | 1(결정 2) |
| 업데이트 후 다시 시작 | `RegisterApplicationRestart`에 `--background`와 DataDir을 전달. 대화형 시작 시의 `VideoCreator__*` 환경 변수를 `background-launch.json`에 저장하고(비밀 정보는 제외), 백그라운드 시작 시 복원 | 1(결정 3) |
| 절전 억제 | `PowerGuard`. 처리 중에만 `ES_SYSTEM_REQUIRED`를 유지. 디스플레이 꺼짐이나 덮개를 닫음·전원 버튼에 의한 절전은 방해하지 않음 | 1 |
| 세션 종료 | 숨겨진 창에서 `WM_QUERYENDSESSION`에 1을 반환하고 `WM_ENDSESSION`에서 정상적으로 중지 | 1 |
| 진단 | `--console`로 로그를 표시하는 콘솔을 엶. `dotnet run`에서는 시작한 터미널에 연결되어 Ctrl+C로 멈출 수 있음 | 1 |
| 설정 화면 | 설정 → 「백그라운드 실행과 로그인 시 시작」(`/api/settings/background`) | 1 |

Windows 서비스는 사용하지 않았습니다(§0의 3). 수신 대기는 루프백 한정이며, CSRF 헤더도 기존과 같이 필요합니다. 새 포트나 IPC는 추가하지 않았습니다.

### 11.2 인수 테스트 결과

외부 관측(OS의 프로세스 목록·창 열거·파일 유무·로그·레지스트리·전원 상태·Restart Manager·이벤트 로그)으로 판정했습니다. Release 단일 파일 버전을 격리된 DataDir로 시작했습니다. AT-06과 AT-07은 부록 A의 `at06-at07.ps1`로 2회 실행했으며, 2회 모두 같은 결과였습니다.

| ID | 구현 전 | 구현 후 | 근거 |
|---|---|---|---|
| AT-01 | 콘솔의 [X]로 0.7초 이내에 즉사, `instance.json`이 남음 | 일반 시작에서는 콘솔 자체가 없음. `--console`의 창을 닫으면 0.1초 만에 정상 종료되고 `instance.json`도 사라짐. Ctrl+C로도 즉시 정상 종료 | 실측 |
| AT-02 | 부모를 강제 종료해도 ffmpeg가 남음(고아) | 앱을 강제 종료하면 ffmpeg는 0.24초 만에 종료 | 실측 |
| AT-03 | 큐는 메모리에만 있음 | 중지 시 큐에 있던 내보내기가 다음 시작 시 재개되어 완료 | 자동 테스트 `Export_queued_when_the_app_stopped_resumes_on_the_next_start` |
| AT-04 | 탭을 닫으면 중단(코드에서 도출) | 2초 만에 연결을 끊어도 프리뷰는 100%까지 진행되고 결과물이 저장됨 | 실측과 자동 테스트 `Preview_keeps_rendering_and_is_saved_after_the_page_that_asked_for_it_is_closed` |
| AT-05 | 실시하지 않음 | SSE를 끊어도 생성 작업은 Ready까지 진행. 표시된 창은 0개 | 실측 |
| AT-06 | 실시하지 않음 | OS의 전원 상태(`CallNtPowerInformation(SystemExecutionState)`)가 유휴 시에는 none, 내보내기 중에는 `SYSTEM_REQUIRED`, 종료 후와 완료 후에는 none으로 돌아감. 재시작 후 내보내기 중에도 `SYSTEM_REQUIRED`가 됨. 로그의 "keeping the PC awake: True/False"와도 일치 | 실측(OS 측 관측)과 자동 테스트 `Sleep_guard_is_held_only_while_busy` |
| AT-07 | 실시하지 않음 | Windows Update나 설치 프로그램과 같은 경로인 Restart Manager의 `RmShutdown`(강제 없음)을 내보내기 중(ffmpeg 1개)에 호출하면 0.15~0.17초 만에 성공(rc=0). 앱은 "Windows is ending the session"을 기록하고 정상 정지하며, ffmpeg는 0개, `instance.json`도 사라짐. 내보내기는 "interrupted by shutdown"으로 저장됨 | 실측(OS 측 관측과 로그) |
| AT-08 | 합격 예상 | 두 번째 백그라운드 시작은 0.43~0.46초 만에 조용히 종료(종료 코드 0) | 실측 |
| AT-09 | 실시하지 않음 | Mac이 없어 실시하지 않음. osx-arm64 빌드는 성공 | 빌드 |
| AT-10 | Phase 1 | 설정 화면에서 ON → OFF로 하면 HKCU의 Run 값이 원래대로 돌아옴 | `ui/verify-background.mjs`와 자동 테스트 |

위 외에도 실측한 항목:

- 환경 변수를 지운 상태로 백그라운드 시작해도 0.8~0.9초 만에 응답했다. 포트는 `background-launch.json`에서 복원되었고, 표시된 창과 브라우저 자식 프로세스는 모두 0개였다.
- 다시 시작 등록 로그에 "--background --VideoCreator:DataDir "<path>""가 출력되는 것을 확인했다.
- 처리 중에 연 다른 페이지에도 「실행 중 1개」 표시가 나오는 것을 확인했다(`ui/verify-background.mjs`).
- 결정 3은 Restart Manager로 확인했다. `VideoCreator__*` 환경 변수를 모두 지운 상태에서 `RmRestart`를 호출하면 성공했고(rc=0), OS가 `"…\VideoCreator.exe" --background --VideoCreator:DataDir "<path>"`로 다시 시작했다. 같은 포트에서 0.8초 후에 응답했고, 표시된 창과 브라우저 자식 프로세스는 모두 0개였다. 중단된 내보내기는 "resuming export"로 재개되어 8초 만에 done이 되었다. Windows의 Application 로그에는 Restart Manager 이벤트 10000 / 10002(종료) / 10003(재시작) / 10001이 기록되었다.
- AT-06의 측정 방법은 다른 프로세스에 `PowerSetRequest(PowerRequestSystemRequired)`를 유지시켜 none → `SYSTEM_REQUIRED` → none으로 바뀌는 것으로 사전에 확인했다. 이로써 관리자 권한이 필요한 `powercfg /requests` 대신 사용할 수 있음을 확인했다.

### 11.3 실측에서 발견하여 수정한 결함

| 증상 | 원인 | 수정 |
|---|---|---|
| 시작에 실패하면 메시지 없이 0xE0434352로 비정상 종료됨 | `app.Run()` 뒤에 `app.Logger`로 로그를 썼으나, 그 시점에 로거(EventLog)는 이미 해제되어 `ObjectDisposedException`이 발생 | 해당 로그를 삭제(호스트가 "Hosting failed to start"를 기록). 이제 `#32770` 메시지 상자가 나오고 종료 코드 1로 끝남 |
| `--console`에서 Ctrl+C를 눌러도 멈추지 않음 | 시작한 쪽에서 "Ctrl+C를 무시하는" 플래그를 물려받았음 | `AllocConsole` 뒤에 `SetConsoleCtrlHandler(NULL, FALSE)`를 호출 |
| WinExe화로 `dotnet run`의 Ctrl+C가 작동하지 않고 로그도 터미널에 나오지 않음 | GUI 하위 시스템에서는 콘솔에 연결되지 않음. .NET은 리디렉션 시에만 표준 핸들을 전달함 | 표준 출력이 리디렉션된 경우나 부모가 `dotnet`인 경우에만 `AttachConsole(ATTACH_PARENT_PROCESS)`로 연결 |
| 위 연결로 인해 리디렉션한 로그가 사라짐 | `AttachConsole`이 표준 핸들을 덮어씀 | 연결 전에 핸들을 저장하고, 유효한 것을 연결 후에 복원 |
| 설정 API 테스트를 실행할 때마다 임시 폴더 `vc-bg-*`가 남음(부하가 높을 때는 테스트도 실패) | 앱을 폐기(Dispose)하기 전에 폴더를 삭제했음. 로그 파일과 SQLite 연결 풀이 파일을 연 채로 있었음 | 앱을 폐기하고 `Store.Dispose()`로 연결 풀을 해제한 뒤 삭제. 3회 연속 성공하고 폴더가 남지 않음을 확인 |

부모 콘솔에 무조건 연결하는 방식은 채택하지 않았습니다. `run.cmd`의 `start`(부모는 cmd)에서도 콘솔에 연결되어 cmd 창이 남고, 그것을 닫으면 앱까지 종료되기 때문입니다.

### 11.4 남아 있는 제약

- 절전 중에는 처리가 진행되지 않습니다(§0의 5). 억제하는 것은 유휴 절전뿐입니다.
- 강제 종료하면 `instance.json`이 남습니다. 배타 제어에는 OS가 해제하는 잠금 파일(`instance.lock`)을 사용하므로 다음 시작에 지장은 없으며, `instance.json`은 덮어쓰입니다.
- macOS 메뉴 막대 상주(Phase 2)와 배포·제거 정비(Phase 3)는 구현되지 않았습니다.
- AT-07은 실제 로그아웃이 아니라 Restart Manager로 확인했습니다. 실제로 로그아웃하면 검증을 수행하는 사용자의 세션이 끝나기 때문입니다. 로그아웃 시 OS가 보내는 것도 같은 `WM_QUERYENDSESSION`과 `WM_ENDSESSION`입니다. 다만 로그아웃 시 OS가 기다리는 시간과, 그 시간이 지난 뒤의 강제 종료 동작은 확인하지 않았습니다.

---

## 부록 A: 실험 스크립트

`lifecycle-exp.ps1`(인수 `-Scenario close|orphan`). `$repo`와 DLL 경로는 환경에 맞게 변경하십시오. 보조 `hwnd.ps1`은 지정한 프로세스의 콘솔에 `AttachConsole`하고 그 창에 `WM_CLOSE`를 보냅니다([X] 클릭과 같은 조작).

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
# lifecycle-exp.ps1 -Scenario close(요점)
$envs = "set VideoCreator__DataDir=$tmp\data&& set VideoCreator__ProjectsDir=$tmp\projects&& set VideoCreator__Port=18765&& set VideoCreator__OpenBrowser=false&& set VideoCreator__AllowPortFallback=false"
$host1 = Start-Process conhost.exe -ArgumentList "cmd.exe /c $envs&& dotnet `"$dll`" > `"$tmp\app.log`" 2>&1" -PassThru
# /api/health가 200이 될 때까지 대기 → 앱의 pid를 Win32_Process에서 가져옴
# hwnd.ps1 -TargetPid <appPid> -Close
# 판정: 프로세스 종료 시간 / Test-Path "$tmp\data\instance.json" / app.log 끝에 "Application is shutting down"이 있는지
```

```powershell
# lifecycle-exp.ps1 -Scenario orphan(요점): FFmpeg.cs와 같은 플래그로 자식을 시작하고 부모 콘솔을 닫음
$p = New-Object System.Diagnostics.Process
$p.StartInfo = New-Object System.Diagnostics.ProcessStartInfo($ff, '-hide_banner -loglevel error -re -f lavfi -i nullsrc=s=320x240 -t 600 -f null -')
$p.StartInfo.UseShellExecute = $false; $p.StartInfo.CreateNoWindow = $true; $p.StartInfo.RedirectStandardError = $true
[void]$p.Start(); $p.WaitForExit()
# 다른 프로세스에서 부모 PowerShell의 콘솔에 WM_CLOSE → 8초 후 Get-Process -Id <ffmpegPid>로 생존 확인
```

`at06-at07.ps1`(인수 `-Exe <단일 파일 버전의 경로> -Port <빈 포트>`)은 AT-06·AT-07·결정 3을 한꺼번에 판정합니다. 관리자 권한은 필요하지 않습니다. 전원 상태 읽기가 올바른지는 보조 스크립트 `hold-power.ps1`로 사전에 확인합니다. `hold-power.ps1`은 다른 프로세스에서 `PowerSetRequest(PowerRequestSystemRequired)`를 8초 동안 유지합니다.

```powershell
# at06-at07.ps1(요점)
[DllImport("powrprof.dll")] static extern uint CallNtPowerInformation(int level, IntPtr i, uint il, out uint o, uint ol);
# 16 = SystemExecutionState. 시스템 전체의 값으로, 다른 프로세스의 전원 요청도 반영됨. 1 = ES_SYSTEM_REQUIRED
# 1) 보정: hold-power.ps1 실행 전·유지 중·종료 후에 읽어 none → SYSTEM_REQUIRED → none을 확인
# 2) 격리된 DataDir로 exe를 시작 → 소재 등록 → P8 작업 → 승인 → 시작 후 62초 이상 대기(OS는 60초 이상 실행된 앱만 다시 시작함)
#    → 내보내기를 시작하고 state = rendering이면서 ffmpeg 자식이 1개 이상이 될 때까지 0.2초 간격으로 대기 → 전원 상태를 읽음
# 3) RmStartSession → RmRegisterResources(RM_UNIQUE_PROCESS = pid와 시작 시각) → RmGetList(종류와 재시작 가능 여부)
#    → RmShutdown(flags = 0, 강제하지 않음) → 소요 시간·프로세스 생존·ffmpeg 개수·instance.json·로그를 확인
# 4) VideoCreator__* 환경 변수를 모두 지운 뒤 RmRestart → health·명령줄·표시 창 수·
#    브라우저 자식 프로세스 수를 조사하고 내보내기가 done이 될 때까지 추적 → Application 로그의 RestartManager 이벤트를 확인
```

```powershell
# hold-power.ps1 <marker> <초>(요점)
$c = New-Object P+C; $c.F = 1; $c.S = [Runtime.InteropServices.Marshal]::StringToHGlobalUni('vc-calibration')   # REASON_CONTEXT(SIMPLE_STRING)
$h = [P]::PowerCreateRequest([ref]$c)
$ok = [P]::PowerSetRequest($h, 1)             # 1 = PowerRequestSystemRequired
"$h $ok" | Set-Content $Marker; Start-Sleep $Hold   # 프로세스가 끝나면 OS가 요청을 해제함
```

## 부록 B: 참고 자료

- .NET 10 breaking change(SIGTERM / SIGHUP 기본 핸들러 삭제): https://learn.microsoft.com/dotnet/core/compatibility/core-libraries/10.0/sigterm-signal-handler
- ConsoleLifetime(release/10.0 소스): https://github.com/dotnet/runtime/blob/release/10.0/src/libraries/Microsoft.Extensions.Hosting/src/Internal/ConsoleLifetime.netcoreapp.cs
- HandlerRoutine: https://learn.microsoft.com/windows/console/handlerroutine
- SetConsoleCtrlHandler: https://learn.microsoft.com/windows/console/setconsolectrlhandler
- Registering a Control Handler Function: https://learn.microsoft.com/windows/console/registering-a-control-handler-function
- Shutdown Changes for Windows Vista: https://learn.microsoft.com/windows/win32/shutdown/shutdown-changes-for-windows-vista
- WM_QUERYENDSESSION: https://learn.microsoft.com/windows/win32/shutdown/wm-queryendsession
- About Power Management: https://learn.microsoft.com/windows/win32/power/about-power-management
- PowerSetRequest: https://learn.microsoft.com/windows/win32/api/winbase/nf-winbase-powersetrequest
- CallNtPowerInformation: https://learn.microsoft.com/windows/win32/api/powerbase/nf-powerbase-callntpowerinformation
- Restart Manager(RmShutdown / RmRestart): https://learn.microsoft.com/windows/win32/rstmgr/using-restart-manager-with-a-primary-installer
- Service Changes for Windows Vista(Session 0): https://learn.microsoft.com/windows/win32/services/service-changes-for-windows-vista
- ProcessStartInfo.KillOnParentExit(.NET 11): https://learn.microsoft.com/dotnet/api/system.diagnostics.processstartinfo.killonparentexit?view=net-11.0
- Notifications and the Notification Area: https://learn.microsoft.com/windows/win32/shell/notification-area
- Notification area UX guidelines: https://learn.microsoft.com/windows/win32/uxguide/winenv-notification
- RegisterApplicationRestart: https://learn.microsoft.com/windows/win32/api/winbase/nf-winbase-registerapplicationrestart
- Minimal API parameter binding: https://learn.microsoft.com/aspnet/core/fundamentals/minimal-apis/parameter-binding
- SMAppService: https://developer.apple.com/documentation/servicemanagement/smappservice
