# VideoCreator：关闭界面后仍在后台继续处理的架构／实施方案 调研报告

<!-- language-nav -->
[日本語](../../../work/20261209-AppBackgroundRunning-Research.md) | [English](../../en/work/20261209-AppBackgroundRunning-Research.md) | [한국어](../../ko/work/20261209-AppBackgroundRunning-Research.md) | [简体中文](20261209-AppBackgroundRunning-Research.md)
<!-- /language-nav -->

- 创建日期：2026-12-09
- 对象：`src/VideoCreator.App`（ASP.NET Core / .NET 10，本地 Web UI），分发形态 win-x64 / win-arm64 / osx-arm64
- 调研方法：
  1. 阅读代码（附行号引用）
  2. 在真机上进行生命周期实验（Windows 11，Release 构建，隔离的 DataDir）
  3. 一手资料（Microsoft Learn / dotnet/runtime 源码 / Apple Developer）
- 标记说明：**[实测]** 表示通过真机实验确认，**[代码]** 表示由源码推导，**[资料]** 表示来自一手资料，**[未验证]** 表示本次未能确认的事项

---

## 0. 结论（摘要）

1. **目前的“关闭”有 3 种，各自行为不同。** 按设计，关闭浏览器后生成作业（JobQueue）仍会继续。作业由 `BackgroundService` 的工作线程使用应用停止用的令牌（`stoppingToken`）执行，不使用 HTTP 请求的令牌（`JobQueue.cs:64`, `JobQueue.cs:285-287`）。[代码]（尚未用实际作业实测。见 §8 AT-05）
   - 在真机上确认到的只是“HTTP 客户端断开后，服务器进程本身仍继续运行”。[实测]
   - 另一方面，**预览重新渲染、优化、QA 修复、素材登记等约 10 个长时间 API 使用与 HTTP 请求绑定的取消令牌（`RequestAborted`）运行，因此关闭标签页就会中断**。[代码]
   - **用 [X] 关闭黑色控制台窗口后，应用会在 0.7 秒内立即终止。** 不执行任何退出处理。[实测]
   - **子进程 ffmpeg 在父进程终止后仍继续存在，成为孤儿进程。** [实测]
2. 立即终止的根本原因是 **.NET 10 的破坏性变更**。.NET 10 不再提供 CTRL_CLOSE_EVENT（≈SIGHUP）的默认处理程序，`ConsoleLifetime` 也不注册 SIGHUP。[资料]
3. 推荐的架构是 **“在用户会话内常驻、没有控制台的托盘（菜单栏）应用”**。不推荐 Windows 服务或 LaunchDaemon。
   - Windows 服务运行在 Session 0 中，以下功能全都依赖用户的凭据或 UI，因此将无法使用：文件夹选择对话框、用 DPAPI（CurrentUser）加密的 AI 密钥、`az login` / VS Code 的令牌缓存。[代码][资料]
4. 实施分为 4 个阶段。**最优先进行 Phase 0（只靠小修改消除“一关就坏”的问题）**。

   | Phase | 内容 | 主要效果 |
   |---|---|---|
   | 0 | SIGHUP 处理程序、子进程的 Job Object、导出队列的持久化、将长时间 API 与请求解耦 | 关闭后不会损坏、不产生孤儿进程、队列不会丢失 |
   | 1 | Windows 托盘常驻（改为 WinExe、NotifyIcon、WM_QUERYENDSESSION、仅在运行中阻止睡眠、可选的自动启动） | 关闭界面后处理仍会继续 |
   | 2 | macOS 菜单栏常驻（打包为 .app、NSStatusItem、IOPMAssertion、规避 App Nap、SMAppService） | 同上（Mac） |
   | 3 | 分发、卸载、4 种语言文档、验收测试自动化 | 运维质量 |

5. **在睡眠（合上盖子）期间，无论采用哪种方式处理都不会继续。** 这是操作系统的规定。能做的只有“阻止空闲睡眠”和“唤醒后恢复”。在设计上要明确区分这两者。[资料]

---

## 1. 拆解“关闭界面”

用户所说的“关闭界面”，实际上混杂了不同的操作系统事件。对策也各不相同。

| # | 操作 | 操作系统／运行时中发生的事情 | 当前结果 | 所需对策 |
|---|---|---|---|---|
| S1 | 关闭浏览器的标签页／窗口 | HTTP 连接断开 → 触发 `HttpContext.RequestAborted` | JobQueue 的作业继续 **[实测]**。与请求绑定的长时间 API 中断 **[代码]** | 将长时间处理与请求解耦（Phase 0） |
| S2 | 黑色控制台窗口的 [X] | CTRL_CLOSE_EVENT（在 .NET 中为 SIGHUP）→ 默认立即 `ExitProcess` | **0.7 秒内立即终止。无退出处理。`instance.json` 残留** **[实测]** | 处理 SIGHUP（Phase 0）→ 去掉控制台（Phase 1） |
| S3 | Ctrl+C | SIGINT → `ConsoleLifetime` 调用 `StopApplication` | 正常退出路径（作业在下次启动时恢复）**[代码]** | 保持现状 |
| S4 | 注销 | WM_QUERYENDSESSION / CTRL_LOGOFF_EVENT | 由于已加载 user32，控制台处理程序收不到 **[实测＋资料]** | 用隐藏窗口接收 WM_QUERYENDSESSION（Phase 1） |
| S5 | 关机／重启（含 Windows Update） | 同上 + CTRL_SHUTDOWN_EVENT | 同上 | 同上 + `ShutdownBlockReasonCreate` + 下次启动时恢复 |
| S6 | 合上盖子／按睡眠按钮 | 用户操作触发的睡眠。电源请求会被忽略 | 全部停止，唤醒后继续（进程存活） | 无法阻止。只在唤醒时做健康检查 |
| S7 | 闲置导致的空闲睡眠 | 若没有电源请求就会进入睡眠 | 长时间导出期间可能进入睡眠 | 仅在处理期间设置 `ES_SYSTEM_REQUIRED`（Phase 1） |
| S8 | 在 Mac 上关闭终端 | SIGHUP | 在 .NET 10 中立即终止（与 S2 结构相同）**[由资料推断・未验证]** | Phase 0 的 SIGHUP 处理 + Phase 2 |
| S9 | 崩溃／强制终止 | TerminateProcess / SIGKILL | 作业在下次启动时恢复。导出队列丢失 **[代码]** | 队列持久化 + Job Object |

---

## 2. 现状架构分析 [代码]

### 2.1 进程模型

```mermaid
flowchart LR
  U[用户] -->|run.cmd / 单一 exe| C[控制台主机<br/>conhost / Windows Terminal]
  C --> P[VideoCreator.App<br/>Kestrel 127.0.0.1:8765]
  P -->|Process.Start| B[默认浏览器]
  B -->|HTTP + SSE| P
  P --> Q[JobQueue<br/>BackgroundService 1 个工作线程]
  P --> W[AudioHealthWorker / BrandKitWorker<br/>Task.Run fire-and-forget]
  Q --> F[ffmpeg / python 子进程]
  P --> D[(SQLite videocreator.db<br/>instance.lock / instance.json)]
```

| 观点 | 现状 | 依据 |
|---|---|---|
| 运行形态 | 控制台应用。未指定 `OutputType`。在 Windows 上仅为文件夹对话框启用 WinForms | `src/VideoCreator.App/VideoCreator.App.csproj:8-10` |
| 监听 | 仅限环回地址（NFR-SEC-01） | `Program.cs:88`, `docs/PRD.md:764` |
| 单实例 | 以独占方式打开 DataDir 中的 `instance.lock`，并在 `instance.json` 中公开 url / pid / version。第二次启动会打开已有的 URL | `SingleInstance.cs:20-33`, `Program.cs:34` |
| 正常退出的标志 | `ApplicationStopped` → `SingleInstance.Dispose` 删除 `instance.json` | `Program.cs:142`, `SingleInstance.cs:55-59` |
| 作业 | 1 个工作线程的 `BackgroundService`。停止时“保留为未完成，下次启动时恢复”（NFR-REL-02） | `JobQueue.cs:237-239`, `JobQueue.cs:271-273`, `docs/PRD.md:748` |
| 导出／预览状态 | **仅保存在内存中的 `ConcurrentDictionary`** | `JobQueue.cs:53-54`, `JobQueue.cs:177` |
| 子进程 | `UseShellExecute=false, CreateNoWindow=true`。仅在 `ct` 触发时 Kill（`entireProcessTree`） | `src/VideoCreator.Core/Media/FFmpeg.cs:106-121` |
| 其他启动子进程的位置 | AudioRepair（402, 431）、SlideDecks（288）、SuperResolution（162） | 各文件的相应行 |
| 依赖用户的资源 | STA 线程上的 WinForms 文件夹对话框、DPAPI CurrentUser、DefaultAzureCredential（az / VS Code 缓存） | `FolderPicker.cs:52-53`, `AiSettingsStore.cs:20`, `src/VideoCreator.Core/Selection/AiConnection.cs:61-65` |
| macOS 分发 | 不是 `.app`，而是经过 ad-hoc 签名的单一可执行文件 | `scripts/publish-single-file.ps1:86-89` |

### 2.2 与请求绑定的长时间处理（会在 S1 中被中断的处理）

Minimal API 处理程序参数中的 `CancellationToken` 会绑定到 `HttpContext.RequestAborted`。[资料：ASP.NET Core 的 parameter binding（特殊类型）]
因此，关闭标签页（或刷新、导航离开）时，以下处理会被中断。FFmpeg 也会通过 `ct.Register(Kill)` 被停止。

| 端点 | 位置 | 处理内容 |
|---|---|---|
| `POST /projects/{id}/assets`（以及 `/upload`） | `Api.cs:493`, `Api.cs:500` | probe + SHA-256（大文件需要数十秒） |
| `POST /assets/{id}/pip-scenes` | `Api.cs:584` | 场景分析 |
| `POST /assets/{id}/deck` | `Api.cs:595` | 幻灯片转换 |
| `POST /assets/{id}/speaker-scene` | `Api.cs:692` | 说话人场景检测 |
| `POST /projects/{id}/scene-cards` | `Api.cs:881` | 生成场景卡片（AI） |
| `POST /editplans/{id}/qa/repair` | `Api.cs:1239` | QA 修复 |
| `POST /editplans/{id}/optimize` | `Api.cs:1262` | 优化 |
| `POST /editplans/{id}/preview` | `Api.cs:1301` | **预览重新渲染**（通过 `Previews` 公开进度） |
| body-trim analyze | `BodyTrimApi.cs:22` | 正片裁剪分析 |

PRD 的 UX-05（`docs/PRD.md:725`）规定“关闭浏览器后作业仍会继续”。但这只对经由 JobQueue 的处理成立。应将这一不一致视为规格与实现之间的差异来处理。

### 2.3 文档描述与实际行为

| 描述 | 位置 | 实际情况 |
|---|---|---|
| “请不要关闭黑色窗口。关闭后应用会停止” | `users-guide/quickstart.md:70` | 正确。但“停止”的实际情况是**立即终止**（无退出处理、留下孤儿进程） |
| 通过“关闭打开的窗口或按 Ctrl+C”退出 | `users-guide/overview.md:126` | 关闭窗口属于非正常退出。只有 Ctrl+C 是正常路径 |
| `run.cmd` 的 echo“Close this window or press Ctrl+C to stop” | `run.cmd` | 同上 |

---

## 3. 真机实验 [实测]

### 3.1 环境与方法

- Windows 11（x64）。默认终端为 Windows Terminal（ConPTY）。.NET 10。`VideoCreator.App.dll` 的 Release 构建。
- 隔离设置：

  ```
  VideoCreator__DataDir / __ProjectsDir = 临时文件夹
  VideoCreator__Port = 18765
  VideoCreator__OpenBrowser = false
  VideoCreator__AllowPortFallback = false
  ```
- 重现 [X] 按钮：由辅助进程执行 `AttachConsole(pid)` → `GetConsoleWindow()` → `PostMessage(WM_CLOSE)`（脚本见附录 A）。
- 正常退出的判定：`instance.json` 没有残留（说明 `ApplicationStopped` 已执行），并且日志中出现 `Application is shutting down`。

### 3.2 结果

| 实验 | 结果 | 次数 |
|---|---|---|
| 启动 → `/api/health` | 0〜2 秒内返回 200 | 3 |
| HTTP 客户端断开后的 health（仅确认服务器进程存活，未验证生成作业是否继续） | 200（服务器继续运行） | 2 |
| 向控制台窗口发送 WM_CLOSE | **0.7 秒内退出。没有 `Application is shutting down`。`instance.json` 残留** | 2 |
| 孤儿测试：关闭以 `CreateNoWindow` 启动的 `ffmpeg -re ... -t 600` 的父控制台 | **父进程退出，ffmpeg 仍继续运行**（手动清理） | 1 |
| 应用进程的模块 | `user32.dll`・`gdi32.dll` **在启动后立即就已加载**（即使在 WinForms 尚未加载时） | 1 |
| `Stop-Process`（TerminateProcess） | `instance.json` 残留（符合预期） | 1 |

### 3.3 解读

- 即使 `instance.json` 残留，实际危害也很小。锁会在进程终止时由操作系统释放。下次启动时 `TryAcquire` 会成功并覆盖它。第二次启动的一方也会检查 health，因此不会打开过时的 URL（`SingleInstance.cs:46-52`）。
  - 问题在于“退出处理没有执行”本身。日志不会被刷新，子进程会变成孤儿，导出队列会丢失。
- 由于 user32 已经加载，`SetConsoleCtrlHandler` 无法接收 CTRL_LOGOFF_EVENT / CTRL_SHUTDOWN_EVENT。[资料]
  - 因此 S4 / S5 只有通过窗口消息（WM_QUERYENDSESSION）才能可靠捕获。

### 3.4 未能测量的内容

- Ctrl+C 所需时间：从外部发送 `GenerateConsoleCtrlEvent` 时，由于处于 ConPTY 之下且属于不同的进程组，信号没有送达。手动按 Ctrl+C 测量的步骤见 §8。
- 关闭浏览器后生成作业是否继续：需要准备好实际素材的项目，因此未用实际作业执行。这是根据作业以 `stoppingToken` 运行（`JobQueue.cs:285-287`）推导出的结论。验证步骤见 §8 AT-05。
- 关闭标签页时预览是否中断：需要准备好实际素材的项目。由代码和绑定规格推导。验证步骤见 §8 AT-04。
- `powercfg /requests`：需要管理员权限，因此未执行。
- macOS：没有真机，因此未执行。

---

## 4. 从一手资料得到的约束 [资料]

| # | 事实 | 对设计的影响 | 出处 |
|---|---|---|---|
| R1 | .NET 10 取消了运行时对 CTRL_CLOSE / CTRL_SHUTDOWN（≈SIGHUP / SIGTERM）的默认处理。交由操作系统默认行为（立即退出），`ProcessExit` 也不会触发。对策是 `PosixSignalRegistration.Create(PosixSignal.SIGHUP, …)` | S2 / S8 立即终止的直接原因。在 Phase 0 中注册 SIGHUP | https://learn.microsoft.com/dotnet/core/compatibility/core-libraries/10.0/sigterm-signal-handler |
| R2 | `ConsoleLifetime`（release/10.0）只注册 SIGINT / SIGQUIT / SIGTERM，不注册 SIGHUP | 同上（与实测一致） | https://raw.githubusercontent.com/dotnet/runtime/release/10.0/src/libraries/Microsoft.Extensions.Hosting/src/Internal/ConsoleLifetime.netcoreapp.cs |
| R3 | 处理程序的宽限时间：CTRL_CLOSE 为 5 秒。LOGOFF 为 5 秒（quick 模式下为 500 ms）。服务的 SHUTDOWN 为 20 秒 | 收到 SIGHUP 时，在约 4.5 秒内只做“记录中断并退出”。不追求跑完处理 | https://learn.microsoft.com/windows/console/handlerroutine |
| R4 | 在加载了 user32 / gdi32 的进程中，控制台处理程序收不到 LOGOFF / SHUTDOWN。应使用隐藏窗口处理 WM_QUERYENDSESSION | Phase 1 必须有隐藏窗口 | https://learn.microsoft.com/windows/console/setconsolectrlhandler / https://learn.microsoft.com/windows/console/registering-a-control-handler-function |
| R5 | 想要阻止关机的理由用 `ShutdownBlockReasonCreate` 显示。WM_QUERYENDSESSION 要在短时间内返回。最终无法拒绝 | 一边显示“正在导出”，一边保存状态，依靠恢复机制 | https://learn.microsoft.com/windows/win32/shutdown/shutdown-changes-for-windows-vista / https://learn.microsoft.com/windows/win32/shutdown/wm-queryendsession |
| R6 | `SetThreadExecutionState(ES_CONTINUOUS\|ES_SYSTEM_REQUIRED)` 只在工作期间设置并立即解除（一直保持是反模式）。`PowerSetRequest` 对用户操作触发的睡眠无效。Modern Standby 机器在电池供电时，进入睡眠 5 分钟后失效 | S6 无法阻止。只对 S7 采取对策 | https://learn.microsoft.com/windows/win32/power/about-power-management / https://learn.microsoft.com/windows/win32/api/winbase/nf-winbase-powersetrequest |
| R7 | Session 0 隔离：服务不能拥有交互式 UI | 文件夹对话框会失效。这是不采用服务方式的依据 | https://learn.microsoft.com/windows/win32/services/service-changes-for-windows-vista |
| R8 | `ProcessStartInfo.KillOnParentExit` 在 **.NET 11** 中新增（内部为 `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`） | 在 .NET 10 中通过 P/Invoke 自行实现 Job Object。迁移到 .NET 11 时替换 | https://learn.microsoft.com/dotnet/api/system.diagnostics.processstartinfo.killonparentexit?view=net-11.0 |
| R9 | 通知区域的图标仅用于显示常驻期间的状态。可通过 `RegisterApplicationRestart` 参与更新后的重启 | 托盘设计与重启支持 | https://learn.microsoft.com/windows/win32/shell/notification-area / https://learn.microsoft.com/windows/win32/uxguide/winenv-notification / https://learn.microsoft.com/windows/win32/api/winbase/nf-winbase-registerapplicationrestart |
| R10 | 在 macOS 13+ 中用 `SMAppService` 注册登录项或 LaunchAgent（前提是 .app 包和签名） | Phase 2 以打包为 .app 为前提 | https://developer.apple.com/documentation/servicemanagement/smappservice |
| R11 | macOS 的 App Nap 通过 `NSProcessInfo.beginActivity` 仅在处理期间规避。阻止睡眠使用 IOKit 的 `IOPMAssertionCreateWithName(kIOPMAssertionTypePreventUserIdleSystemSleep)` | S7 的 Mac 版 | Apple Developer Documentation（ProcessInfo / IOKit Power Management） |
| R12 | Minimal API 的 `CancellationToken` 参数会绑定到 `HttpContext.RequestAborted` | §2.2 的依据 | https://learn.microsoft.com/aspnet/core/fundamentals/minimal-apis/parameter-binding |

---

## 5. 方式比较

### 5.1 评估维度

- (a) 关闭界面后仍能继续
- (b) 能保留现有功能（文件夹对话框、DPAPI、Azure 凭据）
- (c) 不需要管理员权限
- (d) 能在 Windows 和 macOS 上都实现
- (e) 停止和卸载容易理解
- (f) 实现工作量
- (g) 安全方面的变化

### 5.2 比较表

| 方式 | a | b | c | d | e | f | g | 判定 |
|---|---|---|---|---|---|---|---|---|
| A. 维持现状 + 仅 Phase 0（保留控制台，关闭时也能正确退出并恢复） | △（关闭会停止但不会损坏） | ◎ | ◎ | ◎ | ◎ | 小 | 无变化 | **必需的前提** |
| B. **用户会话内的托盘常驻应用**（WinExe + NotifyIcon / macOS NSStatusItem） | ◎ | ◎ | ◎ | ○（Mac 需要打包为 .app） | ○（托盘的“退出”） | 中 | 无变化（环回、同一用户） | **推荐** |
| C. B + 登录时自动启动（HKCU Run / SMAppService 登录项） | ◎ | ◎ | ◎ | ○ | ○（在设置中 ON/OFF） | 小（在 B 基础上追加） | 常驻时间变长 | 可选（默认 OFF） |
| D. Windows 服务（LocalSystem 或专用账户） | ◎（注销后仍继续） | ✕（对话框、DPAPI CurrentUser、az / VS Code 凭据不可用） | ✕ | ✕（仅 Windows） | △ | 大 | 变差（高权限常驻 HTTP） | 不采用 |
| E. 任务计划程序（登录时以用户权限“隐藏”运行） | ○ | ○（以用户权限运行时，除对话框外均可用） | ○ | ✕ | △（停止方法不易理解） | 小 | 无变化 | C 的替代方案（企业 PC 禁止使用 Run 键时） |
| F. MSIX + StartupTask | ○ | ○ | ○ | ✕ | ◎ | 大（打包、签名） | 无变化 | 作为将来的分发方式考虑 |
| G. macOS LaunchAgent（按用户的 launchd） | ◎ | ○（用户会话） | ◎ | 仅 Mac | △ | 中 | 无变化 | Phase 2 内部实现的候选 |
| H. LaunchDaemon（root） | ◎ | ✕ | ✕ | 仅 Mac | △ | 大 | 变差 | 不采用 |

### 5.3 判断理由（ADR 形式）

- **决定：** 采用 B（+ 可选的 C）。作为前提，先引入 A（Phase 0）。
- **理由：**
  1. 需要的是“关闭界面后仍能继续”，并不要求“注销后仍能继续”。
  2. 有 3 处依赖用户资源（`FolderPicker.cs:52-53`, `AiSettingsStore.cs:20`, `AiConnection.cs:61-65`），改为服务后这些都会失效。
  3. 不需要管理员权限。
  4. 可以直接沿用现有的单实例机制以及仅限环回地址的前提。
- **否决的方案：**
  - D / H 的权限与凭据模型不匹配。
  - F 的分发成本较高，留待将来。

---

## 6. 推荐架构

### 6.1 构成

```mermaid
flowchart TB
  subgraph UserSession[用户的登录会话]
    T[托盘 / 菜单栏<br/>NotifyIcon・NSStatusItem<br/>打开・状态・暂停・退出]
    H[隐藏窗口<br/>WM_QUERYENDSESSION / WM_ENDSESSION<br/>WM_POWERBROADCAST]
    subgraph Proc[VideoCreator.App 单一进程・无控制台]
      K[Kestrel 127.0.0.1]
      L[ActivityLease<br/>运行中计数]
      J[JobQueue + 持久化 ExportQueue<br/>+ BackgroundWork 登记簿]
      PW[PowerGuard<br/>ES_SYSTEM_REQUIRED / IOPMAssertion]
      SB[ShutdownGuard<br/>ShutdownBlockReasonCreate]
      JO[ChildProcessJob<br/>KILL_ON_JOB_CLOSE]
      LG[文件日志]
    end
    BR[浏览器 UI]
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

### 6.2 生命周期

```mermaid
stateDiagram-v2
  [*] --> Starting
  Starting --> Idle: Kestrel 启动 / 显示托盘 / 恢复中断的作业
  Idle --> Busy: 开始作业・导出・预览（获取 Lease）
  Busy --> Idle: 全部完成（释放 Lease → 解除电源请求和关机理由）
  Busy --> Busy: 关闭浏览器（无影响）
  Idle --> Stopping: 托盘“退出” / Ctrl+C / SIGHUP / WM_ENDSESSION
  Busy --> ConfirmQuit: 托盘“退出”
  ConfirmQuit --> Stopping: 用户确认
  Busy --> Stopping: WM_ENDSESSION / SIGHUP（记录中断，下次恢复）
  Stopping --> [*]: 子进程退出・删除 instance.json・刷新日志
```

### 6.3 设计原则

1. **长时间处理的生命周期属于应用，而不属于 HTTP 请求。** HTTP 只负责“开始”和“订阅状态”。
2. **电源请求和关机阻止只在 `ActivityLease` 的引用计数为 1 及以上时有效。** 不一直保持（R6）。
3. **确保任何退出路径都会保存状态。** 保证的不是完成，而是“能够恢复”（R3, R5）。
4. **让操作系统强制管理子进程的生命周期**（Job Object / 进程组）。这样即使父进程立即终止也不会留下孤儿进程。
5. **不改变安全前提（仅限环回、`X-VideoCreator` 请求头、单一用户）。** 即使常驻时间变长，也不增加攻击面。

---

## 7. 实施方案

### Phase 0：“关闭也不会损坏”（小规模・最优先）

| # | 变更 | 对象 | 要点 |
|---|---|---|---|
| 0-1 | 注册 SIGHUP | `Program.cs`（`app.Run()` 之前） | `PosixSignalRegistration.Create(PosixSignal.SIGHUP, ctx => { ctx.Cancel = true; lifetime.StopApplication(); stopped.Wait(TimeSpan.FromSeconds(4.5)); })`。在 Windows 上必须在 CTRL_CLOSE 的 5 秒内返回（R3）。`HostOptions.ShutdownTimeout` 也统一设为 4 秒左右 |
| 0-2 | 将子进程放入 Job Object | `FFmpeg.cs:106-121` 以及 §2.1 中的其他启动位置 | 为整个进程创建 1 个 `CreateJobObject` + `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`，并执行 `AssignProcessToJobObject`。汇总到通用的 `ChildProcesses.Start(psi)` 中。macOS / Linux 使用进程组 + 退出时 `kill(-pgid)`。迁移到 .NET 11 后替换为 `KillOnParentExit=true`（R8） |
| 0-3 | 导出队列的持久化 | `JobQueue.cs:53` | 将 `Exports` 保存到 Store（SQLite）的 `Kinds.Export`。启动时重新投入 `Queued`/`Running`（输出采用 `.part.mp4` → `File.Move` 的原子替换，因此重新执行也是安全的：`Renderer.cs:839-843`） |
| 0-4 | 将长时间 API 与请求解耦 | `Api.cs` 中 §2.2 列出的各端点 | 例如：在 `JobQueue` 中添加 `RunDetached(key, work)`，使其只会因 `stoppingToken` 和显式取消而停止。API 返回 202 + 状态 URL。UI 以与现有 `Previews` / SSE 相同的方式轮询或订阅。像素材登记这样几秒就能完成的处理可以不纳入对象 |
| 0-5 | fire-and-forget 工作线程的停止联动 | `AudioHealthWorker.cs:23`, `BrandKitWorker.cs:42` | 将 `CancellationToken.None` 替换为 `IHostApplicationLifetime.ApplicationStopping` |
| 0-6 | 更正文档 | `users-guide/quickstart.md:70,150`, `overview.md:126,189`, `run.cmd` | 准确写明“关闭＝立即停止（处理在下次启动时恢复）”。按照仓库规约同时反映到 `users-guide/{en,ko,zh-CN}`，并运行 `node scripts/verify-localized-docs.mjs` |

### Phase 1：Windows 托盘常驻

| # | 变更 | 要点 |
|---|---|---|
| 1-1 | 改为 WinExe（无控制台） | 在 `VideoCreator.App.csproj` 的 Windows 条件中设置 `<OutputType>WinExe</OutputType>`。通过 `--console` 参数保留原有的显示方式（`AllocConsole`）。更新单文件发布配置文件和 `verify-single-file.ps1` |
| 1-2 | 文件日志 | `{DataDir}/logs/app-YYYYMMDD.log`（按日轮换・保留 7 天）。由于不再有控制台，这是必需的。可从托盘“打开日志” |
| 1-3 | 托盘 UI | 在专用的 STA 线程上运行 `Application.Run(new TrayContext())`（WinForms 已启用）。菜单：打开 / 运行中的处理（件数）/ 自动启动 ON・OFF / 退出。在工具提示中显示进度 %。完成时的 Toast 通知为可选 |
| 1-4 | 会话结束的处理 | 在 `TrayContext` 内的隐藏窗口中接收 `WM_QUERYENDSESSION`。如果有 Lease，先调用 `ShutdownBlockReasonCreate("正在导出…")`，然后返回 TRUE（不拒绝）。在 `WM_ENDSESSION(wParam=TRUE)` 时调用 `StopApplication` 并等待几秒（R4, R5） |
| 1-5 | 电源 | `PowerGuard`：Lease 从 0 变为 1 时调用 `SetThreadExecutionState(ES_CONTINUOUS\|ES_SYSTEM_REQUIRED)`，从 1 变为 0 时用 `ES_CONTINUOUS` 解除。允许关闭显示器（不使用 `ES_DISPLAY_REQUIRED`）。若要在 Modern Standby 机器上确保生效，可考虑 `PowerCreateRequest` + `PowerRequestExecutionRequired`（R6） |
| 1-6 | 参与重启 | `RegisterApplicationRestart("--resume", RESTART_NO_CRASH\|RESTART_NO_HANG)`。在 Windows Update 引起的重启后自动恢复（R9）。是否默认 ON 有待决定 |
| 1-7 | 单实例的激活 | 第二次启动时利用已有的 `instance.json` 打开浏览器（沿用现有机制，不需要新的 IPC） |
| 1-8 | 自动启动（可选・默认 OFF） | `HKCU\Software\Microsoft\Windows\CurrentVersion\Run\VideoCreator = "<exe>" --background`（不打开浏览器）。可在设置画面和托盘中切换。面向企业 PC 的替代方案为 E 案 |
| 1-9 | “退出”的确认 | 如果有 Lease，则确认“正在导出。退出后将在下次启动时恢复” |

### Phase 2：macOS

| # | 变更 | 要点 |
|---|---|---|
| 2-1 | 打包为 `.app` 包 | 在 `Info.plist` 中设置 `LSUIElement=true`（不在 Dock 中显示）。目前只有单一可执行文件（`publish-single-file.ps1:86-89`）。SMAppService 和通知需要包和签名（理想情况下还需公证） |
| 2-2 | 菜单栏 | 通过原生互操作调用 `NSStatusItem`（使用 Objective-C 运行时的 P/Invoke，或附带一个小型 Swift 辅助程序）。功能与 Windows 相同 |
| 2-3 | 电源・App Nap | 与 Lease 联动，使用 `IOPMAssertionCreateWithName(PreventUserIdleSystemSleep)` 和 `NSProcessInfo.beginActivity(.userInitiated)` |
| 2-4 | 自动启动 | `SMAppService.mainApp.register()`（登录项）。如果需要 LaunchAgent，则用 `SMAppService.agent(plistName:)` |
| 2-5 | SIGHUP / SIGTERM | Phase 0-1 的注册直接生效。打包为 `.app` 后，关闭终端这一操作本身就不存在了 |

### Phase 3：分发・运维

- 卸载：删除 Run 键和日志文件夹。DataDir 经确认后保留。Mac 调用 `SMAppService.unregister()`。将 `install.ps1`（开始菜单快捷方式）更新为支持 `--background`。
- 更新 PRD：将 UX-05 扩展为“也包括 JobQueue 以外的长时间处理”，并在 NFR 中添加“覆盖所有退出路径”。
- 在验收测试（§8）中，将 AT-01〜AT-05 在 CI（windows-latest）上自动化。

### 估算参考

| Phase | 规模 | 依赖 |
|---|---|---|
| 0 | 小〜中（0-4 的 UI 变更最大） | 无 |
| 1 | 中 | Phase 0 |
| 2 | 中〜大（打包为 .app 及完善签名） | Phase 0 |
| 3 | 小 | 1, 2 |

---

## 8. 验收测试（第三方可重现的步骤）

通用准备：运行 `pwsh scripts/get-tools.ps1`。通过环境变量 `VideoCreator__DataDir` / `__ProjectsDir` / `__Port` / `__OpenBrowser=false` 进行隔离，并在调用 API 时附加 `X-VideoCreator: 1` 请求头。

| ID | 目的 | 步骤 | 合格标准 | 现状 |
|---|---|---|---|---|
| AT-01 | 用控制台的 [X] 能正常退出 | 附录 A 的 `close` 场景 | 日志中有 `Application is shutting down`。`instance.json` 消失。5 秒内退出 | **不合格**（立即终止・残留） |
| AT-02 | 子进程不会变成孤儿 | 在长时间导出运行期间用 `Stop-Process -Id <pid>` 强制终止应用 → 10 秒后检查 `Get-CimInstance Win32_Process -Filter "Name='ffmpeg.exe'"` | 处理 DataDir 下内容的 ffmpeg 为 0 个 | **不合格**（已通过附录 A 的 `orphan` 确认了相同结构） |
| AT-03 | 导出队列在重启后仍保留 | 将 2 项放入队列 → 在第 1 项运行期间强制终止 → 重启 → 检查 `/api/editplans/{id}/exports` | 2 项均完成 | 不合格（仅在内存中） |
| AT-04 | 关闭标签页后预览仍继续 | `curl -m 2 -X POST -H "X-VideoCreator: 1" .../api/editplans/{id}/preview`（2 秒后断开）→ 轮询进度 API | 进度达到 100%，并生成成果物 | 不合格（由代码推导） |
| AT-05 | 关闭界面后生成仍继续 | 开始作业 → 关闭浏览器 →（Phase 1 以后）在只剩托盘的状态下等待完成 | 作业变为 Ready。托盘发出通知 | 浏览器：预计合格（由代码推导，未用实际作业执行）。控制台：Phase 1 |
| AT-06 | 仅在处理期间阻止睡眠 | 在管理员 PowerShell 中运行 `powercfg /requests`（运行期间和完成后各 1 次） | 运行期间 SYSTEM 栏中有 VideoCreator，完成后消失 | 未执行（需要管理员权限） |
| AT-07 | 注销／关机 | 在作业运行期间注销 → 重新登录 → 启动（或自动启动） | 上次以没有 `instance.json` 的状态退出（Phase 1 以后）。作业恢复并完成 | 未执行 |
| AT-08 | 单实例 | 在托盘常驻期间再次启动 exe | 新进程立即退出，并打开已有的 URL | 按现有机制预计合格 |
| AT-09 | 在 Mac 上关闭终端 | 启动 `./VideoCreator` → 关闭终端窗口 → `ls $DataDir/instance.json` | 不存在（正常退出） | 未执行（没有 Mac） |
| AT-10 | 自动启动的清理 | 在设置中 ON → OFF → `reg query HKCU\Software\Microsoft\Windows\CurrentVersion\Run /v VideoCreator` | 没有该条目 | Phase 1 |

AT-01 / AT-02 的判定只使用外部观测（操作系统的进程列表、文件是否存在、日志），不依赖应用自身的报告。

---

## 9. 风险与失效模式

| 风险 | 内容 | 缓解措施 |
|---|---|---|
| 没有注意到应用在常驻 | 托盘图标容易被隐藏在溢出区（∧）中 | 仅在首次显示“正在后台运行”的 Toast 通知。在设置中也可以选择“关闭后退出” |
| 电力消耗 | 忘记解除电源请求 | 用 Lease 做引用计数，并在 `finally` 中一定解除。通过 AT-06 确认 |
| 合上盖子时的误解 | 用户期望睡眠期间处理仍会进行 | 在 UI 和文档中明确写出“睡眠期间会停止，唤醒后继续” |
| 超出 5 秒宽限时间 | 在 SIGHUP / 注销时退出处理来不及完成 | 退出时只做“记录状态”，不追求完成渲染。作业的恢复交给现有的 NFR-REL-02 |
| Job Object 与已有的 Job | 父进程已属于某个 Job 的情况（部分终端或 CI） | Windows 8 以后可以嵌套 Job。失败时记录到日志，并回退到原有的基于 `ct` 的 Kill |
| 改为 WinExe 后难以诊断 | 不再有控制台输出 | 文件日志、`--console` 参数、托盘的“打开日志” |
| 第二个 DataDir | 使用不同 DataDir 的 2 个实例会在托盘中并排出现 2 个图标 | 在工具提示中显示 DataDir |
| 本地攻击面 | 常驻时间变长 | 保持仅限环回、CSRF 请求头。不新增端口或 IPC |
| macOS 的签名 | 使用 ad-hoc 签名时，登录项、通知和 Gatekeeper 方面存在限制 | 将完善 Developer ID 与公证作为 Phase 2 的前提 |

---

## 10. 未解决・待决定事项

1. “关闭界面”时的默认行为是 **常驻（留在托盘中）**，还是 **退出（但正常退出并在下次恢复）**。推荐做法是：仅在处理期间常驻，空闲时可通过设置选择退出。
2. 登录时自动启动的默认值（推荐 OFF）。
3. 是否默认启用 `RegisterApplicationRestart`。
4. 在长时间 API 的解耦（0-4）中，UI 如何跟踪状态（是整合到现有的 SSE，还是采用轮询）。
5. 未验证的项目：Ctrl+C 路径所需时间、关闭浏览器后生成作业是否继续、关闭标签页时预览是否中断、`powercfg /requests`、macOS 全部内容。请通过 AT-04 / AT-05 / AT-06 / AT-09 确认。

**决定（2026-12-09）：** 1 = 常驻（无论有无处理都留在通知区域），2 = OFF，3 = 启用，4 = 整合到现有的 SSE，5 = 全部实测后确定方式。实现和实测的结果汇总在 §11。

---

## 11. 实现结果与实测（Phase 0 + Phase 1）

按照 §10 的决定，实现了 Phase 0（所有操作系统）和 Phase 1（Windows）。macOS 只涉及 Phase 0 的部分，已确认 osx-arm64 的构建能够通过。

### 11.1 实现的构成

| 要素 | 实现 | 对应的 Phase |
|---|---|---|
| 子进程随父进程一同终止 | `ChildProcesses.cs`。在 Windows 上将 FFmpeg 等放入带有 `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE` 的 Job Object | 0 |
| 与请求解耦 | `BackgroundWork.cs`。预览、优化、QA 修复、素材登记等不使用请求的令牌，而使用应用停止的令牌执行。相同键的请求会合并到正在运行的处理中 | 0 |
| 导出队列的持久化 | `JobQueue.cs`。将等待队列保存到文件，并在下次启动时恢复 | 0 |
| 运行中处理的可视化 | `ActivityHub.cs` 和 `/api/activity`。整合到现有的 SSE 中，在所有画面的页眉中显示“正在运行 N 项”以及指向相应项目的链接（`activity.js`） | 0（决定 4） |
| 文件日志 | `FileLog.cs`。在 DataDir 的 `logs` 中按日创建文件，并删除超过 7 天的文件 | 1 |
| 无控制台常驻 | 改为 WinExe 以及 `TrayIcon.cs`（打开 VideoCreator／登录 Windows 时启动／打开日志文件夹／退出）。在处理期间退出时会进行确认。仅在首次通过气泡提示告知常驻。完成通知按单个视频的大步骤各发一次（““…”视频的分析已完成。”／导出。失败也会通知；暂停、取消、退出导致的中断以及预览等小处理不通知。点击即打开对应页面） | 1（决定 1） |
| 登录时启动 | `AutoStart`（`DesktopIntegration.cs`）。向 HKCU 的 Run 值写入 `--background`。默认关闭，不需要管理员权限。如果在任务管理器的［启动应用］中被禁用，会检测并显示出来 | 1（决定 2） |
| 更新后的重启 | 向 `RegisterApplicationRestart` 传入 `--background` 和 DataDir。将交互式启动时的 `VideoCreator__*` 环境变量保存到 `background-launch.json`（不含机密信息），并在后台启动时恢复 | 1（决定 3） |
| 阻止睡眠 | `PowerGuard`。仅在处理期间保持 `ES_SYSTEM_REQUIRED`。不妨碍关闭显示器，也不妨碍合上盖子或按电源按钮引起的睡眠 | 1 |
| 会话结束 | 在隐藏窗口中对 `WM_QUERYENDSESSION` 返回 1，并在 `WM_ENDSESSION` 时正常停止 | 1 |
| 诊断 | 使用 `--console` 打开显示日志的控制台。在 `dotnet run` 时附加到启动它的终端，可以用 Ctrl+C 停止 | 1 |
| 设置画面 | 设置 →“后台运行与登录时启动”（`/api/settings/background`） | 1 |

没有使用 Windows 服务（§0 的 3）。监听仍仅限环回地址，CSRF 请求头也和以前一样是必需的。没有新增端口或 IPC。

### 11.2 验收测试结果

通过外部观测（操作系统的进程列表、窗口枚举、文件是否存在、日志、注册表、电源状态、Restart Manager、事件日志）进行判定。在隔离的 DataDir 下启动 Release 单文件版。AT-06 和 AT-07 用附录 A 的 `at06-at07.ps1` 执行了 2 次，2 次结果相同。

| ID | 实现前 | 实现后 | 依据 |
|---|---|---|---|
| AT-01 | 用控制台的 [X] 在 0.7 秒内立即终止，`instance.json` 残留 | 正常启动时根本没有控制台。关闭 `--console` 的窗口后在 0.1 秒内正常退出，`instance.json` 也会消失。按 Ctrl+C 也会立即正常退出 | 实测 |
| AT-02 | 强制终止父进程后 ffmpeg 仍残留（孤儿） | 强制终止应用后，ffmpeg 在 0.24 秒内退出 | 实测 |
| AT-03 | 队列只存在于内存中 | 停止时位于队列中的导出会在下次启动时恢复并完成 | 自动测试 `Export_queued_when_the_app_stopped_resumes_on_the_next_start` |
| AT-04 | 关闭标签页就中断（由代码推导） | 即使 2 秒后断开，预览仍进行到 100%，成果物被保存 | 实测和自动测试 `Preview_keeps_rendering_and_is_saved_after_the_page_that_asked_for_it_is_closed` |
| AT-05 | 未执行 | 即使断开 SSE，生成作业仍会进行到 Ready。显示的窗口为 0 个 | 实测 |
| AT-06 | 未执行 | 操作系统的电源状态（`CallNtPowerInformation(SystemExecutionState)`）在空闲时为 none，导出期间为 `SYSTEM_REQUIRED`，退出后和完成后恢复为 none。重启后的导出期间也为 `SYSTEM_REQUIRED`。与日志中的“keeping the PC awake: True/False”一致 | 实测（操作系统侧观测）和自动测试 `Sleep_guard_is_held_only_while_busy` |
| AT-07 | 未执行 | 在导出期间（1 个 ffmpeg）调用 Restart Manager 的 `RmShutdown`（不强制，与 Windows Update 和安装程序相同的路径），0.15〜0.17 秒内成功（rc=0）。应用记录“Windows is ending the session”后正常停止，ffmpeg 为 0 个，`instance.json` 也消失。导出以“interrupted by shutdown”保存 | 实测（操作系统侧观测和日志） |
| AT-08 | 预计合格 | 第二次后台启动在 0.43〜0.46 秒内静默退出（退出代码 0） | 实测 |
| AT-09 | 未执行 | 没有 Mac，因此未执行。osx-arm64 构建成功 | 构建 |
| AT-10 | Phase 1 | 在设置画面中 ON → OFF 后，HKCU 的 Run 值恢复原状 | `ui/verify-background.mjs` 和自动测试 |

除上述之外还实测了以下项目：

- 在清除环境变量的状态下进行后台启动，也在 0.8〜0.9 秒内响应。端口从 `background-launch.json` 中恢复，显示的窗口和浏览器子进程均为 0 个。
- 确认重启注册的日志中输出了“--background --VideoCreator:DataDir "<path>"”。
- 确认在处理期间打开的其他页面上也会显示“正在运行 1 项”（`ui/verify-background.mjs`）。
- 决定 3 通过 Restart Manager 确认。在清除所有 `VideoCreator__*` 环境变量的状态下调用 `RmRestart` 成功（rc=0），操作系统以 `"…\VideoCreator.exe" --background --VideoCreator:DataDir "<path>"` 重新启动了应用。0.8 秒后在同一端口响应，显示的窗口和浏览器子进程均为 0 个。中断的导出以“resuming export”恢复，8 秒后变为 done。Windows 的 Application 日志中记录了 Restart Manager 事件 10000 / 10002（关闭）/ 10003（重启）/ 10001。
- AT-06 的测量方法已事先确认：让另一个进程保持 `PowerSetRequest(PowerRequestSystemRequired)`，观察到 none → `SYSTEM_REQUIRED` → none 的变化。由此确认它可以代替需要管理员权限的 `powercfg /requests`。

### 11.3 通过实测发现并修复的缺陷

| 症状 | 原因 | 修复 |
|---|---|---|
| 启动失败时不显示任何消息，以 0xE0434352 异常退出 | 在 `app.Run()` 之后用 `app.Logger` 写日志，但此时记录器（EventLog）已被释放，导致 `ObjectDisposedException` | 删除了这条日志（由宿主记录“Hosting failed to start”）。现在会出现 `#32770` 消息框，并以退出代码 1 结束 |
| 使用 `--console` 时按 Ctrl+C 无法停止 | 从启动方继承了“忽略 Ctrl+C”的标志 | 在 `AllocConsole` 之后调用 `SetConsoleCtrlHandler(NULL, FALSE)` |
| 改为 WinExe 后，`dotnet run` 中 Ctrl+C 无效，日志也不输出到终端 | GUI 子系统不会连接到控制台。.NET 仅在重定向时才传递标准句柄 | 仅在标准输出被重定向或父进程为 `dotnet` 时，才用 `AttachConsole(ATTACH_PARENT_PROCESS)` 连接 |
| 上述连接导致重定向的日志丢失 | `AttachConsole` 会覆盖标准句柄 | 连接前保存句柄，连接后恢复其中有效的句柄 |
| 每次运行设置 API 的测试都会残留临时文件夹 `vc-bg-*`（负载高时测试也会失败） | 在释放应用之前就删除了文件夹。日志文件和 SQLite 连接池仍打开着文件 | 释放应用，用 `Store.Dispose()` 释放连接池后再删除。确认连续 3 次成功且没有残留文件夹 |

没有采用无条件连接到父控制台的方式。因为这样在 `run.cmd` 的 `start`（父进程是 cmd）中也会连接到控制台，cmd 窗口会残留，而且关闭它时应用也会一起退出。

### 11.4 仍然存在的约束

- 睡眠期间处理不会进行（§0 的 5）。阻止的只是空闲睡眠。
- 强制终止时 `instance.json` 会残留。由于互斥使用的是由操作系统释放的锁文件（`instance.lock`），下次启动不受影响，`instance.json` 会被覆盖。
- macOS 的菜单栏常驻（Phase 2）以及分发・卸载的完善（Phase 3）尚未实现。
- AT-07 不是通过实际注销，而是通过 Restart Manager 确认的。因为实际注销会结束执行验证的用户的会话。注销时操作系统发送的也是相同的 `WM_QUERYENDSESSION` 和 `WM_ENDSESSION`。但注销时操作系统等待的时间，以及超过该时间后的强制结束行为，尚未确认。

---

## 附录 A：实验脚本

`lifecycle-exp.ps1`（参数 `-Scenario close|orphan`）。请根据环境修改 `$repo` 和 DLL 的路径。辅助脚本 `hwnd.ps1` 会对指定进程的控制台执行 `AttachConsole`，并向该窗口发送 `WM_CLOSE`（与点击 [X] 的操作相同）。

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
# lifecycle-exp.ps1 -Scenario close（要点）
$envs = "set VideoCreator__DataDir=$tmp\data&& set VideoCreator__ProjectsDir=$tmp\projects&& set VideoCreator__Port=18765&& set VideoCreator__OpenBrowser=false&& set VideoCreator__AllowPortFallback=false"
$host1 = Start-Process conhost.exe -ArgumentList "cmd.exe /c $envs&& dotnet `"$dll`" > `"$tmp\app.log`" 2>&1" -PassThru
# 等待 /api/health 返回 200 → 从 Win32_Process 获取应用的 pid
# hwnd.ps1 -TargetPid <appPid> -Close
# 判定：进程的退出时间 / Test-Path "$tmp\data\instance.json" / app.log 末尾是否有 "Application is shutting down"
```

```powershell
# lifecycle-exp.ps1 -Scenario orphan（要点）：用与 FFmpeg.cs 相同的标志启动子进程，然后关闭父控制台
$p = New-Object System.Diagnostics.Process
$p.StartInfo = New-Object System.Diagnostics.ProcessStartInfo($ff, '-hide_banner -loglevel error -re -f lavfi -i nullsrc=s=320x240 -t 600 -f null -')
$p.StartInfo.UseShellExecute = $false; $p.StartInfo.CreateNoWindow = $true; $p.StartInfo.RedirectStandardError = $true
[void]$p.Start(); $p.WaitForExit()
# 从另一个进程向父 PowerShell 的控制台发送 WM_CLOSE → 8 秒后用 Get-Process -Id <ffmpegPid> 确认是否存活
```

`at06-at07.ps1`（参数 `-Exe <单文件版的路径> -Port <空闲端口>`）一次性判定 AT-06、AT-07 和决定 3。不需要管理员权限。电源状态的读取是否正确，事先用辅助脚本 `hold-power.ps1` 确认。`hold-power.ps1` 在另一个进程中保持 `PowerSetRequest(PowerRequestSystemRequired)` 8 秒。

```powershell
# at06-at07.ps1（要点）
[DllImport("powrprof.dll")] static extern uint CallNtPowerInformation(int level, IntPtr i, uint il, out uint o, uint ol);
# 16 = SystemExecutionState。系统整体的值，也反映其他进程的电源请求。1 = ES_SYSTEM_REQUIRED
# 1) 校准：在 hold-power.ps1 运行前、保持期间、结束后读取，确认 none → SYSTEM_REQUIRED → none
# 2) 在隔离的 DataDir 下启动 exe → 登记素材 → P8 作业 → 批准 → 等到启动后 62 秒以上（操作系统只重启运行 60 秒以上的应用）
#    → 开始导出，每 0.2 秒轮询，直到 state = rendering 且 ffmpeg 子进程至少 1 个 → 读取电源状态
# 3) RmStartSession → RmRegisterResources(RM_UNIQUE_PROCESS = pid 和启动时间) → RmGetList（类型和是否可重启）
#    → RmShutdown(flags = 0，不强制) → 确认所需时间、进程是否存活、ffmpeg 数量、instance.json 和日志
# 4) 清除所有 VideoCreator__* 环境变量后 RmRestart → 检查 health、命令行、显示的窗口数、
#    浏览器子进程数，跟踪导出直到 done → 确认 Application 日志中的 RestartManager 事件
```

```powershell
# hold-power.ps1 <marker> <秒数>（要点）
$c = New-Object P+C; $c.F = 1; $c.S = [Runtime.InteropServices.Marshal]::StringToHGlobalUni('vc-calibration')   # REASON_CONTEXT（SIMPLE_STRING）
$h = [P]::PowerCreateRequest([ref]$c)
$ok = [P]::PowerSetRequest($h, 1)             # 1 = PowerRequestSystemRequired
"$h $ok" | Set-Content $Marker; Start-Sleep $Hold   # 进程结束时操作系统会释放请求
```

## 附录 B：参考资料

- .NET 10 breaking change（删除 SIGTERM / SIGHUP 的默认处理程序）: https://learn.microsoft.com/dotnet/core/compatibility/core-libraries/10.0/sigterm-signal-handler
- ConsoleLifetime（release/10.0 的源码）: https://github.com/dotnet/runtime/blob/release/10.0/src/libraries/Microsoft.Extensions.Hosting/src/Internal/ConsoleLifetime.netcoreapp.cs
- HandlerRoutine: https://learn.microsoft.com/windows/console/handlerroutine
- SetConsoleCtrlHandler: https://learn.microsoft.com/windows/console/setconsolectrlhandler
- Registering a Control Handler Function: https://learn.microsoft.com/windows/console/registering-a-control-handler-function
- Shutdown Changes for Windows Vista: https://learn.microsoft.com/windows/win32/shutdown/shutdown-changes-for-windows-vista
- WM_QUERYENDSESSION: https://learn.microsoft.com/windows/win32/shutdown/wm-queryendsession
- About Power Management: https://learn.microsoft.com/windows/win32/power/about-power-management
- PowerSetRequest: https://learn.microsoft.com/windows/win32/api/winbase/nf-winbase-powersetrequest
- CallNtPowerInformation: https://learn.microsoft.com/windows/win32/api/powerbase/nf-powerbase-callntpowerinformation
- Restart Manager（RmShutdown / RmRestart）: https://learn.microsoft.com/windows/win32/rstmgr/using-restart-manager-with-a-primary-installer
- Service Changes for Windows Vista（Session 0）: https://learn.microsoft.com/windows/win32/services/service-changes-for-windows-vista
- ProcessStartInfo.KillOnParentExit（.NET 11）: https://learn.microsoft.com/dotnet/api/system.diagnostics.processstartinfo.killonparentexit?view=net-11.0
- Notifications and the Notification Area: https://learn.microsoft.com/windows/win32/shell/notification-area
- Notification area UX guidelines: https://learn.microsoft.com/windows/win32/uxguide/winenv-notification
- RegisterApplicationRestart: https://learn.microsoft.com/windows/win32/api/winbase/nf-winbase-registerapplicationrestart
- Minimal API parameter binding: https://learn.microsoft.com/aspnet/core/fundamentals/minimal-apis/parameter-binding
- SMAppService: https://developer.apple.com/documentation/servicemanagement/smappservice
