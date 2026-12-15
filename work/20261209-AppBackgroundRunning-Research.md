# VideoCreator: 画面を閉じてもバックグラウンドで処理を続けるためのアーキテクチャ／実装プラン 調査レポート

<!-- language-nav -->
[日本語](20261209-AppBackgroundRunning-Research.md) | [English](../users-guide/en/work/20261209-AppBackgroundRunning-Research.md) | [한국어](../users-guide/ko/work/20261209-AppBackgroundRunning-Research.md) | [简体中文](../users-guide/zh-CN/work/20261209-AppBackgroundRunning-Research.md)
<!-- /language-nav -->

- 作成日: 2026-12-09
- 対象: `src/VideoCreator.App`（ASP.NET Core / .NET 10, ローカル Web UI）、配布形態 win-x64 / win-arm64 / osx-arm64
- 調査方法:
  1. コードの読解（行番号つきで引用）
  2. 実機でのライフサイクル実験（Windows 11, Release ビルド, 隔離 DataDir）
  3. 一次資料（Microsoft Learn / dotnet/runtime ソース / Apple Developer）
- 表記: **[実測]** は実機実験で確認、**[コード]** はソースから導出、**[資料]** は一次資料、**[未検証]** は今回確認できなかった事項

---

## 0. 結論（要約）

1. **いまの「閉じる」は 3 種類あり、それぞれ挙動が違います。** ブラウザーを閉じても、生成ジョブ（JobQueue）は続く設計です。ジョブは `BackgroundService` のワーカーがアプリ停止用のトークン（`stoppingToken`）で実行しており、HTTP 要求のトークンは使っていません（`JobQueue.cs:64`, `JobQueue.cs:285-287`）。[コード]（実ジョブでの実測は未実施。§8 AT-05）
   - 実機で確認できたのは「HTTP クライアントが切断してもサーバープロセス自体は動き続ける」ことまでです。[実測]
   - 一方、**プレビュー再レンダリング・最適化・QA 修復・素材登録など 10 個前後の長時間 API は、HTTP 要求に紐づいたキャンセルトークン（`RequestAborted`）で動いているため、タブを閉じると中断されます**。[コード]
   - **黒いコンソールウィンドウを [X] で閉じると、アプリは 0.7 秒以内に即死します**。終了処理は一切走りません。[実測]
   - **子プロセスの ffmpeg は親が死んでも残り続け、孤児になります**。[実測]
2. 即死の根本原因は **.NET 10 の破壊的変更**です。.NET 10 は CTRL_CLOSE_EVENT（≒SIGHUP）の既定ハンドラーを持たず、`ConsoleLifetime` も SIGHUP を登録しません。[資料]
3. 推奨アーキテクチャは **「ユーザーセッション内で常駐する、コンソールなしのトレイ（メニューバー）アプリ」** です。Windows サービスや LaunchDaemon は推奨しません。
   - Windows サービスは Session 0 で動くため、次の機能がすべて利用者の資格情報や UI に依存しており、使えなくなります: フォルダー選択ダイアログ、DPAPI（CurrentUser）で暗号化した AI キー、`az login` / VS Code のトークンキャッシュ。[コード][資料]
4. 実装は 4 段階に分けます。**Phase 0（小さな修正だけで「閉じたら壊れる」をなくす）を最優先**にします。

   | Phase | 内容 | 主な効果 |
   |---|---|---|
   | 0 | SIGHUP ハンドラー、子プロセスの Job Object、エクスポートキューの永続化、長時間 API の要求からの切り離し | 閉じても壊れない・孤児が出ない・キューが消えない |
   | 1 | Windows トレイ常駐（WinExe 化、NotifyIcon、WM_QUERYENDSESSION、実行中のみスリープ抑止、任意の自動起動） | 画面を閉じても処理が続く |
   | 2 | macOS メニューバー常駐（.app 化、NSStatusItem、IOPMAssertion、App Nap 回避、SMAppService） | 同上（Mac） |
   | 3 | 配布・アンインストール・4 言語ドキュメント・受け入れテストの自動化 | 運用品質 |

5. **スリープ（蓋を閉じる）中は、どの方式でも処理は続きません。** これは OS の仕様です。できるのは「アイドルスリープを防ぐこと」と「復帰後に再開すること」です。設計上、この 2 つを明確に分けます。[資料]

---

## 1. 「画面を閉じる」の分解

ユーザーの言う「画面を閉じる」には、実際には異なる OS イベントが混在しています。対策もそれぞれ異なります。

| # | 操作 | OS／ランタイムで起きること | 現状の結果 | 必要な対策 |
|---|---|---|---|---|
| S1 | ブラウザーのタブ／ウィンドウを閉じる | HTTP 接続の切断 → `HttpContext.RequestAborted` が発火 | JobQueue のジョブは継続 **[実測]**。要求に紐づく長時間 API は中断 **[コード]** | 長時間処理を要求から切り離す（Phase 0） |
| S2 | 黒いコンソールウィンドウの [X] | CTRL_CLOSE_EVENT（.NET では SIGHUP）→ 既定では即 `ExitProcess` | **0.7 秒で即死。終了処理なし。`instance.json` が残る** **[実測]** | SIGHUP 処理（Phase 0）→ コンソールをなくす（Phase 1） |
| S3 | Ctrl+C | SIGINT → `ConsoleLifetime` が `StopApplication` | 正常終了の経路（ジョブは次回起動時に再開）**[コード]** | 現状維持 |
| S4 | サインアウト | WM_QUERYENDSESSION / CTRL_LOGOFF_EVENT | user32 がロード済みのため、コンソールハンドラーには届かない **[実測＋資料]** | 隠しウィンドウで WM_QUERYENDSESSION を受ける（Phase 1） |
| S5 | シャットダウン／再起動（Windows Update を含む） | 同上 + CTRL_SHUTDOWN_EVENT | 同上 | 同上 + `ShutdownBlockReasonCreate` + 次回起動時の再開 |
| S6 | 蓋を閉じる／スリープボタン | ユーザー操作によるスリープ。電源要求は無視される | すべて停止し、復帰後に続行（プロセスは生存） | 防げない。復帰時の健全性チェックのみ |
| S7 | 放置によるアイドルスリープ | 電源要求がなければスリープに入る | 長時間エクスポート中にスリープに入りうる | 処理中だけ `ES_SYSTEM_REQUIRED` を立てる（Phase 1） |
| S8 | Mac でターミナルを閉じる | SIGHUP | .NET 10 では即死（S2 と同じ構造）**[資料から推論・未検証]** | Phase 0 の SIGHUP 処理 + Phase 2 |
| S9 | クラッシュ／強制終了 | TerminateProcess / SIGKILL | ジョブは次回起動時に再開。エクスポートキューは消失 **[コード]** | キューの永続化 + Job Object |

---

## 2. 現状アーキテクチャの分析 [コード]

### 2.1 プロセスモデル

```mermaid
flowchart LR
  U[利用者] -->|run.cmd / 単一 exe| C[コンソールホスト<br/>conhost / Windows Terminal]
  C --> P[VideoCreator.App<br/>Kestrel 127.0.0.1:8765]
  P -->|Process.Start| B[既定ブラウザー]
  B -->|HTTP + SSE| P
  P --> Q[JobQueue<br/>BackgroundService 1 ワーカー]
  P --> W[AudioHealthWorker / BrandKitWorker<br/>Task.Run fire-and-forget]
  Q --> F[ffmpeg / python 子プロセス]
  P --> D[(SQLite videocreator.db<br/>instance.lock / instance.json)]
```

| 観点 | 現状 | 根拠 |
|---|---|---|
| 実行形態 | コンソールアプリ。`OutputType` の指定なし。Windows では WinForms をフォルダーダイアログ専用に有効化 | `src/VideoCreator.App/VideoCreator.App.csproj:8-10` |
| 待受 | ループバックのみ（NFR-SEC-01） | `Program.cs:88`, `docs/PRD.md:764` |
| 単一インスタンス | DataDir の `instance.lock` を排他オープンし、`instance.json` に url / pid / version を公開。2 回目の起動は既存の URL を開く | `SingleInstance.cs:20-33`, `Program.cs:34` |
| 正常終了の印 | `ApplicationStopped` → `SingleInstance.Dispose` が `instance.json` を削除 | `Program.cs:142`, `SingleInstance.cs:55-59` |
| ジョブ | 1 ワーカーの `BackgroundService`。停止時は「未完了のまま残し、次回起動時に再開」（NFR-REL-02） | `JobQueue.cs:237-239`, `JobQueue.cs:271-273`, `docs/PRD.md:748` |
| エクスポート／プレビュー状態 | **メモリ上の `ConcurrentDictionary` のみ** | `JobQueue.cs:53-54`, `JobQueue.cs:177` |
| 子プロセス | `UseShellExecute=false, CreateNoWindow=true`。Kill は `ct` 発火時のみ（`entireProcessTree`） | `src/VideoCreator.Core/Media/FFmpeg.cs:106-121` |
| その他の子プロセス起動箇所 | AudioRepair（402, 431）、SlideDecks（288）、SuperResolution（162） | 各ファイルの該当行 |
| ユーザー依存の資源 | STA スレッドの WinForms フォルダーダイアログ、DPAPI CurrentUser、DefaultAzureCredential（az / VS Code キャッシュ） | `FolderPicker.cs:52-53`, `AiSettingsStore.cs:20`, `src/VideoCreator.Core/Selection/AiConnection.cs:61-65` |
| macOS 配布 | `.app` ではなく、ad-hoc 署名した単一実行ファイル | `scripts/publish-single-file.ps1:86-89` |

### 2.2 要求に紐づく長時間処理（S1 で中断されるもの）

Minimal API のハンドラー引数 `CancellationToken` は `HttpContext.RequestAborted` にバインドされます。[資料: ASP.NET Core の parameter binding（特殊型）]
そのため、以下はタブを閉じる（またはリロード・ナビゲートする）と中断されます。FFmpeg も `ct.Register(Kill)` で停止されます。

| エンドポイント | 場所 | 処理内容 |
|---|---|---|
| `POST /projects/{id}/assets`（と `/upload`） | `Api.cs:493`, `Api.cs:500` | probe + SHA-256（大容量ファイルでは数十秒） |
| `POST /assets/{id}/pip-scenes` | `Api.cs:584` | シーン解析 |
| `POST /assets/{id}/deck` | `Api.cs:595` | スライド変換 |
| `POST /assets/{id}/speaker-scene` | `Api.cs:692` | 話者シーン検出 |
| `POST /projects/{id}/scene-cards` | `Api.cs:881` | シーンカード生成（AI） |
| `POST /editplans/{id}/qa/repair` | `Api.cs:1239` | QA 修復 |
| `POST /editplans/{id}/optimize` | `Api.cs:1262` | 最適化 |
| `POST /editplans/{id}/preview` | `Api.cs:1301` | **プレビュー再レンダリング**（`Previews` で進捗を公開） |
| body-trim analyze | `BodyTrimApi.cs:22` | 本編トリム解析 |

PRD の UX-05（`docs/PRD.md:725`）は「ブラウザーを閉じてもジョブは続く」と定めています。しかし、これが成り立つのは JobQueue 経由の処理だけです。この食い違いは仕様と実装の差分として扱うべきです。

### 2.3 ドキュメントの記述と実際の挙動

| 記述 | 場所 | 実際 |
|---|---|---|
| 「黒いウィンドウは閉じないでください。閉じるとアプリが止まります」 | `users-guide/quickstart.md:70` | 正しい。ただし「止まる」の実態は**即死**（終了処理なし・孤児が残る） |
| 「開いたウィンドウを閉じるか Ctrl+C」で終了 | `users-guide/overview.md:126` | ウィンドウを閉じるのは非正常終了。Ctrl+C だけが正常経路 |
| `run.cmd` の echo「Close this window or press Ctrl+C to stop」 | `run.cmd` | 同上 |

---

## 3. 実機実験 [実測]

### 3.1 環境と方法

- Windows 11（x64）。既定の端末は Windows Terminal（ConPTY）。.NET 10。`VideoCreator.App.dll` の Release ビルド。
- 隔離設定:

  ```
  VideoCreator__DataDir / __ProjectsDir = 一時フォルダー
  VideoCreator__Port = 18765
  VideoCreator__OpenBrowser = false
  VideoCreator__AllowPortFallback = false
  ```
- [X] ボタンの再現: 補助プロセスで `AttachConsole(pid)` → `GetConsoleWindow()` → `PostMessage(WM_CLOSE)` を実行します（スクリプトは付録 A）。
- 正常終了の判定: `instance.json` が残っていないこと（`ApplicationStopped` が走ったこと）と、ログに `Application is shutting down` が出ていること。

### 3.2 結果

| 実験 | 結果 | 回数 |
|---|---|---|
| 起動 → `/api/health` | 0〜2 秒で 200 | 3 |
| HTTP クライアント切断後の health（サーバープロセスの生存確認のみ。生成ジョブの継続は検証していない） | 200（サーバー継続） | 2 |
| コンソールウィンドウに WM_CLOSE | **0.7 秒以内に終了。`Application is shutting down` なし。`instance.json` が残存** | 2 |
| 孤児テスト: `CreateNoWindow` で起動した `ffmpeg -re ... -t 600` の親コンソールを閉じる | **親は終了し、ffmpeg は生き続けた**（手動で後始末） | 1 |
| アプリプロセスのモジュール | `user32.dll`・`gdi32.dll` は**起動直後からロード済み**（WinForms 未ロード時点でも） | 1 |
| `Stop-Process`（TerminateProcess） | `instance.json` が残存（想定どおり） | 1 |

### 3.3 解釈

- `instance.json` が残っても実害は小さいです。ロックは OS がプロセスの終了時に解放します。次回起動時は `TryAcquire` に成功して上書きします。2 回目の起動側も health を確認するので、古い URL を開くことはありません（`SingleInstance.cs:46-52`）。
  - 問題は「終了処理が走らないこと」そのものです。ログはフラッシュされず、子プロセスは孤児化し、エクスポートキューは消えます。
- user32 が既にロードされているため、`SetConsoleCtrlHandler` では CTRL_LOGOFF_EVENT / CTRL_SHUTDOWN_EVENT を受け取れません。[資料]
  - したがって S4 / S5 は、ウィンドウメッセージ（WM_QUERYENDSESSION）でしか確実に捕捉できません。

### 3.4 測れなかったこと

- Ctrl+C の所要時間: 外部から `GenerateConsoleCtrlEvent` を送っても、ConPTY 配下・別プロセスグループのため届きませんでした。手動の Ctrl+C で測る手順は §8 にあります。
- ブラウザーを閉じたあとの生成ジョブ継続: 実素材を用意したプロジェクトが必要なため、実ジョブでは未実施です。ジョブが `stoppingToken` で動くこと（`JobQueue.cs:285-287`）からの導出です。検証手順は §8 AT-05 にあります。
- タブを閉じたときのプレビュー中断: 実素材を用意したプロジェクトが必要です。コードとバインド仕様から導出しました。検証手順は §8 AT-04 にあります。
- `powercfg /requests`: 管理者権限が必要なため未実施です。
- macOS: 実機がないため未実施です。

---

## 4. 一次資料から得た制約 [資料]

| # | 事実 | 設計への影響 | 出典 |
|---|---|---|---|
| R1 | .NET 10 はランタイムによる CTRL_CLOSE / CTRL_SHUTDOWN（≒SIGHUP / SIGTERM）の既定処理を廃止。OS の既定（即終了）に任され、`ProcessExit` も発火しない。対処は `PosixSignalRegistration.Create(PosixSignal.SIGHUP, …)` | S2 / S8 の即死の直接原因。Phase 0 で SIGHUP を登録する | https://learn.microsoft.com/dotnet/core/compatibility/core-libraries/10.0/sigterm-signal-handler |
| R2 | `ConsoleLifetime`（release/10.0）は SIGINT / SIGQUIT / SIGTERM のみ登録。SIGHUP は登録しない | 同上（実測と一致） | https://raw.githubusercontent.com/dotnet/runtime/release/10.0/src/libraries/Microsoft.Extensions.Hosting/src/Internal/ConsoleLifetime.netcoreapp.cs |
| R3 | ハンドラーの猶予: CTRL_CLOSE は 5 秒。LOGOFF は 5 秒（quick モードでは 500 ms）。サービスの SHUTDOWN は 20 秒 | SIGHUP 時は約 4.5 秒で「中断を記録して終了」に限定する。完走は狙わない | https://learn.microsoft.com/windows/console/handlerroutine |
| R4 | user32 / gdi32 をロードしたプロセスでは、コンソールハンドラーに LOGOFF / SHUTDOWN は届かない。隠しウィンドウで WM_QUERYENDSESSION を処理せよ | Phase 1 の隠しウィンドウが必須 | https://learn.microsoft.com/windows/console/setconsolectrlhandler / https://learn.microsoft.com/windows/console/registering-a-control-handler-function |
| R5 | シャットダウンを止めたい理由は `ShutdownBlockReasonCreate` で表示する。WM_QUERYENDSESSION は短時間で返す。最終的な拒否はできない | 「エクスポート中です」と表示しつつ状態を保存し、再開に頼る | https://learn.microsoft.com/windows/win32/shutdown/shutdown-changes-for-windows-vista / https://learn.microsoft.com/windows/win32/shutdown/wm-queryendsession |
| R6 | `SetThreadExecutionState(ES_CONTINUOUS\|ES_SYSTEM_REQUIRED)` は作業中のみ設定してすぐ解除する（常時保持はアンチパターン）。`PowerSetRequest` はユーザー操作のスリープでは無効。Modern Standby のバッテリー駆動時は、スリープ移行から 5 分で無効 | S6 は防げない。S7 のみ対策する | https://learn.microsoft.com/windows/win32/power/about-power-management / https://learn.microsoft.com/windows/win32/api/winbase/nf-winbase-powersetrequest |
| R7 | Session 0 分離: サービスは対話 UI を持てない | フォルダーダイアログが壊れる。サービス方式を不採用とする根拠 | https://learn.microsoft.com/windows/win32/services/service-changes-for-windows-vista |
| R8 | `ProcessStartInfo.KillOnParentExit` は **.NET 11** で追加（内部は `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`） | .NET 10 では Job Object を P/Invoke で自作する。.NET 11 移行時に置き換える | https://learn.microsoft.com/dotnet/api/system.diagnostics.processstartinfo.killonparentexit?view=net-11.0 |
| R9 | 通知領域のアイコンは常駐中の状態を示す用途に限る。`RegisterApplicationRestart` で更新後の再起動に参加できる | トレイの設計と再起動対応 | https://learn.microsoft.com/windows/win32/shell/notification-area / https://learn.microsoft.com/windows/win32/uxguide/winenv-notification / https://learn.microsoft.com/windows/win32/api/winbase/nf-winbase-registerapplicationrestart |
| R10 | macOS 13+ の `SMAppService` でログイン項目や LaunchAgent を登録する（.app バンドルと署名が前提） | Phase 2 で .app 化が前提になる | https://developer.apple.com/documentation/servicemanagement/smappservice |
| R11 | macOS の App Nap は、`NSProcessInfo.beginActivity` で処理中だけ回避する。スリープ抑止は IOKit の `IOPMAssertionCreateWithName(kIOPMAssertionTypePreventUserIdleSystemSleep)` | S7 の Mac 版 | Apple Developer Documentation（ProcessInfo / IOKit Power Management） |
| R12 | Minimal API の `CancellationToken` 引数は `HttpContext.RequestAborted` にバインドされる | §2.2 の根拠 | https://learn.microsoft.com/aspnet/core/fundamentals/minimal-apis/parameter-binding |

---

## 5. 方式比較

### 5.1 評価軸

- (a) 画面を閉じても継続する
- (b) 既存機能を維持できる（フォルダーダイアログ・DPAPI・Azure 資格情報）
- (c) 管理者権限が不要
- (d) Windows と macOS の両方で実現できる
- (e) 停止・アンインストールが分かりやすい
- (f) 実装量
- (g) セキュリティ面の変化

### 5.2 比較表

| 方式 | a | b | c | d | e | f | g | 判定 |
|---|---|---|---|---|---|---|---|---|
| A. 現状維持 + Phase 0 のみ（コンソールは残し、閉じても正しく終了・再開） | △（閉じると止まるが壊れない） | ◎ | ◎ | ◎ | ◎ | 小 | 変化なし | **必須の前提** |
| B. **ユーザーセッション内のトレイ常駐アプリ**（WinExe + NotifyIcon / macOS NSStatusItem） | ◎ | ◎ | ◎ | ○（Mac は .app 化が必要） | ○（トレイの「終了」） | 中 | 変化なし（ループバック・同一ユーザー） | **推奨** |
| C. B + ログオン時の自動起動（HKCU Run / SMAppService ログイン項目） | ◎ | ◎ | ◎ | ○ | ○（設定で ON/OFF） | 小（B への追加） | 常駐時間が延びる | 任意（既定 OFF） |
| D. Windows サービス（LocalSystem または専用アカウント） | ◎（ログオフ後も継続） | ✕（ダイアログ・DPAPI CurrentUser・az / VS Code 資格情報が使えない） | ✕ | ✕（Windows のみ） | △ | 大 | 悪化（高権限の常駐 HTTP） | 不採用 |
| E. タスクスケジューラ（ログオン時・ユーザー権限で「非表示」実行） | ○ | ○（ユーザー権限ならダイアログ以外は可） | ○ | ✕ | △（停止方法が分かりにくい） | 小 | 変化なし | C の代替（企業 PC で Run キーが禁止されている場合） |
| F. MSIX + StartupTask | ○ | ○ | ○ | ✕ | ◎ | 大（パッケージ化・署名） | 変化なし | 将来の配布方式として検討 |
| G. macOS LaunchAgent（ユーザー単位の launchd） | ◎ | ○（ユーザーセッション） | ◎ | Mac のみ | △ | 中 | 変化なし | Phase 2 の内部実装の候補 |
| H. LaunchDaemon（root） | ◎ | ✕ | ✕ | Mac のみ | △ | 大 | 悪化 | 不採用 |

### 5.3 判断理由（ADR 形式）

- **決定:** B（+ 任意で C）を採用します。前提として A（Phase 0）を先に入れます。
- **理由:**
  1. 必要なのは「画面を閉じても続く」ことです。「ログオフ後も続く」ことまでは求められていません。
  2. ユーザー資源への依存が 3 か所あり（`FolderPicker.cs:52-53`, `AiSettingsStore.cs:20`, `AiConnection.cs:61-65`）、サービス化するとこれらが壊れます。
  3. 管理者権限が不要です。
  4. 既存の単一インスタンス機構と、ループバック限定という前提をそのまま使えます。
- **却下した案:**
  - D / H は、権限と資格情報のモデルが合いません。
  - F は配布コストが大きいため、将来に回します。

---

## 6. 推奨アーキテクチャ

### 6.1 構成

```mermaid
flowchart TB
  subgraph UserSession[利用者のログオンセッション]
    T[トレイ / メニューバー<br/>NotifyIcon・NSStatusItem<br/>開く・状態・一時停止・終了]
    H[隠しウィンドウ<br/>WM_QUERYENDSESSION / WM_ENDSESSION<br/>WM_POWERBROADCAST]
    subgraph Proc[VideoCreator.App 単一プロセス・コンソールなし]
      K[Kestrel 127.0.0.1]
      L[ActivityLease<br/>実行中カウント]
      J[JobQueue + 永続 ExportQueue<br/>+ BackgroundWork 登録簿]
      PW[PowerGuard<br/>ES_SYSTEM_REQUIRED / IOPMAssertion]
      SB[ShutdownGuard<br/>ShutdownBlockReasonCreate]
      JO[ChildProcessJob<br/>KILL_ON_JOB_CLOSE]
      LG[ファイルログ]
    end
    BR[ブラウザー UI]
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

### 6.2 ライフサイクル

```mermaid
stateDiagram-v2
  [*] --> Starting
  Starting --> Idle: Kestrel 起動 / トレイ表示 / 中断ジョブを再開
  Idle --> Busy: ジョブ・エクスポート・プレビュー開始（Lease 取得）
  Busy --> Idle: すべて完了（Lease 解放 → 電源要求とシャットダウン理由を解除）
  Busy --> Busy: ブラウザーを閉じる（影響なし）
  Idle --> Stopping: トレイ「終了」 / Ctrl+C / SIGHUP / WM_ENDSESSION
  Busy --> ConfirmQuit: トレイ「終了」
  ConfirmQuit --> Stopping: 利用者が確認
  Busy --> Stopping: WM_ENDSESSION / SIGHUP（中断を記録、次回再開）
  Stopping --> [*]: 子プロセス終了・instance.json 削除・ログフラッシュ
```

### 6.3 設計上の原則

1. **長時間処理の寿命は HTTP 要求ではなくアプリに属させます。** HTTP は「開始」と「状態の購読」だけを担います。
2. **電源要求とシャットダウン抑止は、`ActivityLease` の参照カウントが 1 以上の間だけ有効にします。** 常時保持はしません（R6）。
3. **どの終了経路でも状態が保存される**ようにします。完了を保証するのではなく、「再開できる」ことを保証します（R3, R5）。
4. **子プロセスの寿命は OS に強制させます**（Job Object / プロセスグループ）。親が即死しても孤児を残さないためです。
5. **セキュリティの前提（ループバック限定・`X-VideoCreator` ヘッダー・単一ユーザー）は変えません。** 常駐時間が延びても、攻撃面は増やしません。

---

## 7. 実装プラン

### Phase 0: 「閉じても壊れない」（小規模・最優先）

| # | 変更 | 対象 | 要点 |
|---|---|---|---|
| 0-1 | SIGHUP を登録 | `Program.cs`（`app.Run()` の直前） | `PosixSignalRegistration.Create(PosixSignal.SIGHUP, ctx => { ctx.Cancel = true; lifetime.StopApplication(); stopped.Wait(TimeSpan.FromSeconds(4.5)); })`。Windows では CTRL_CLOSE の 5 秒以内に戻る必要がある（R3）。`HostOptions.ShutdownTimeout` も 4 秒程度にそろえる |
| 0-2 | 子プロセスを Job Object に入れる | `FFmpeg.cs:106-121` ほか、§2.1 の起動箇所 | `CreateJobObject` + `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE` をプロセス全体で 1 つ作り、`AssignProcessToJobObject` する。共通の `ChildProcesses.Start(psi)` に集約する。macOS / Linux はプロセスグループ + 終了時の `kill(-pgid)`。.NET 11 に移行したら `KillOnParentExit=true` に置き換える（R8） |
| 0-3 | エクスポートキューの永続化 | `JobQueue.cs:53` | `Exports` を Store（SQLite）の `Kinds.Export` に保存する。起動時は `Queued`/`Running` を再投入する（出力は `.part.mp4` → `File.Move` の原子的置換なので再実行しても安全: `Renderer.cs:839-843`） |
| 0-4 | 長時間 API を要求から切り離す | `Api.cs` の §2.2 の各エンドポイント | 例: `JobQueue` に `RunDetached(key, work)` を追加し、`stoppingToken` と明示キャンセルだけで止まるようにする。API は 202 + 状態 URL を返す。UI は既存の `Previews` / SSE と同じ方式でポーリングまたは購読する。素材登録のように数秒で終わる処理は対象外にしてよい |
| 0-5 | fire-and-forget ワーカーの停止連携 | `AudioHealthWorker.cs:23`, `BrandKitWorker.cs:42` | `CancellationToken.None` を `IHostApplicationLifetime.ApplicationStopping` に置き換える |
| 0-6 | ドキュメントの訂正 | `users-guide/quickstart.md:70,150`, `overview.md:126,189`, `run.cmd` | 「閉じる＝即時停止（処理は次回再開）」と正確に書く。リポジトリーの規約に従い `users-guide/{en,ko,zh-CN}` にも反映し、`node scripts/verify-localized-docs.mjs` を実行する |

### Phase 1: Windows トレイ常駐

| # | 変更 | 要点 |
|---|---|---|
| 1-1 | WinExe 化（コンソールなし） | `VideoCreator.App.csproj` の Windows 条件に `<OutputType>WinExe</OutputType>`。`--console` 引数で従来の表示も残す（`AllocConsole`）。単一ファイル発行プロファイルと `verify-single-file.ps1` を更新する |
| 1-2 | ファイルログ | `{DataDir}/logs/app-YYYYMMDD.log`（日次ローテーション・7 日保持）。コンソールがなくなるので必須。トレイから「ログを開く」 |
| 1-3 | トレイ UI | 専用 STA スレッドで `Application.Run(new TrayContext())`（WinForms は既に有効）。メニュー: 開く / 実行中の処理（件数）/ 自動起動 ON・OFF / 終了。ツールチップに進捗 % を出す。完了時のトースト通知は任意 |
| 1-4 | セッション終了の処理 | `TrayContext` 内の隠しウィンドウで `WM_QUERYENDSESSION` を受ける。Lease があれば `ShutdownBlockReasonCreate("エクスポート中…")` を出したうえで TRUE を返す（拒否はしない）。`WM_ENDSESSION(wParam=TRUE)` で `StopApplication` を呼び、数秒待つ（R4, R5） |
| 1-5 | 電源 | `PowerGuard`: Lease が 0 から 1 になったら `SetThreadExecutionState(ES_CONTINUOUS\|ES_SYSTEM_REQUIRED)`、1 から 0 になったら `ES_CONTINUOUS` で解除する。ディスプレイは消してよい（`ES_DISPLAY_REQUIRED` は使わない）。Modern Standby 機で確実にしたい場合は `PowerCreateRequest` + `PowerRequestExecutionRequired` を検討する（R6） |
| 1-6 | 再起動への参加 | `RegisterApplicationRestart("--resume", RESTART_NO_CRASH\|RESTART_NO_HANG)`。Windows Update による再起動後に自動で戻る（R9）。既定 ON にするかは要判断 |
| 1-7 | 単一インスタンスの活性化 | 2 回目の起動は既存の `instance.json` を使ってブラウザーを開く（現行の仕組みを流用。新しい IPC は不要） |
| 1-8 | 自動起動（任意・既定 OFF） | `HKCU\Software\Microsoft\Windows\CurrentVersion\Run\VideoCreator = "<exe>" --background`（ブラウザーを開かない）。設定画面とトレイから切り替える。企業 PC 向けの代替は E 案 |
| 1-9 | 「終了」の確認 | Lease があれば「エクスポート中です。終了すると次回起動時に再開します」と確認する |

### Phase 2: macOS

| # | 変更 | 要点 |
|---|---|---|
| 2-1 | `.app` バンドル化 | `Info.plist` に `LSUIElement=true`（Dock 非表示）。現状は単一の実行ファイルのみ（`publish-single-file.ps1:86-89`）。SMAppService と通知には、バンドルと署名（理想的には公証）が必要 |
| 2-2 | メニューバー | `NSStatusItem` をネイティブ相互運用で呼ぶ（Objective-C ランタイムの P/Invoke、または小さな Swift ヘルパーを同梱）。機能は Windows と同じ |
| 2-3 | 電源・App Nap | Lease に連動して `IOPMAssertionCreateWithName(PreventUserIdleSystemSleep)` と `NSProcessInfo.beginActivity(.userInitiated)` を使う |
| 2-4 | 自動起動 | `SMAppService.mainApp.register()`（ログイン項目）。LaunchAgent が必要なら `SMAppService.agent(plistName:)` |
| 2-5 | SIGHUP / SIGTERM | Phase 0-1 の登録がそのまま効く。`.app` 化すれば端末を閉じる操作自体がなくなる |

### Phase 3: 配布・運用

- アンインストール: Run キーとログフォルダーを削除します。DataDir は確認のうえ残します。Mac は `SMAppService.unregister()` を呼びます。`install.ps1`（スタートメニューのショートカット）を `--background` 対応に更新します。
- PRD の更新: UX-05 を「JobQueue 以外の長時間処理も含む」に拡張し、NFR に「終了経路の網羅」を追加します。
- 受け入れテスト（§8）のうち、AT-01〜AT-05 を CI（windows-latest）で自動化します。

### 見積もりの目安

| Phase | 規模感 | 依存 |
|---|---|---|
| 0 | 小〜中（0-4 の UI 変更が最大） | なし |
| 1 | 中 | Phase 0 |
| 2 | 中〜大（.app 化と署名の整備） | Phase 0 |
| 3 | 小 | 1, 2 |

---

## 8. 受け入れテスト（第三者が再現できる手順）

共通の準備: `pwsh scripts/get-tools.ps1` を実行します。環境変数 `VideoCreator__DataDir` / `__ProjectsDir` / `__Port` / `__OpenBrowser=false` で隔離し、`X-VideoCreator: 1` ヘッダーを付けて API を呼びます。

| ID | 目的 | 手順 | 合格基準 | 現状 |
|---|---|---|---|---|
| AT-01 | コンソールの [X] で正常終了する | 付録 A の `close` シナリオ | ログに `Application is shutting down`。`instance.json` が消える。終了まで 5 秒以内 | **不合格**（即死・残存） |
| AT-02 | 子プロセスが孤児にならない | 長時間エクスポートの実行中にアプリを `Stop-Process -Id <pid>` で強制終了 → 10 秒後に `Get-CimInstance Win32_Process -Filter "Name='ffmpeg.exe'"` を確認 | DataDir 配下を処理する ffmpeg が 0 件 | **不合格**（付録 A の `orphan` で同じ構造を確認済み） |
| AT-03 | エクスポートキューが再起動後も残る | 2 件をキューに入れる → 1 件目の実行中に強制終了 → 再起動 → `/api/editplans/{id}/exports` を確認 | 2 件とも完了する | 不合格（メモリのみ） |
| AT-04 | タブを閉じてもプレビューが続く | `curl -m 2 -X POST -H "X-VideoCreator: 1" .../api/editplans/{id}/preview`（2 秒で切断）→ 進捗 API をポーリング | 進捗が 100% まで進み、成果物ができる | 不合格（コードから導出） |
| AT-05 | 画面を閉じても生成が続く | ジョブを開始する → ブラウザーを閉じる →（Phase 1 以降）トレイだけの状態で完了を待つ | ジョブが Ready。トレイの通知 | ブラウザー: 合格見込み（コードから導出、実ジョブでは未実施）。コンソール: Phase 1 |
| AT-06 | 処理中だけスリープを抑止する | 管理者 PowerShell で `powercfg /requests`（実行中と完了後の 2 回） | 実行中は SYSTEM 欄に VideoCreator、完了後は消える | 未実施（管理者権限が必要） |
| AT-07 | サインアウト／シャットダウン | ジョブの実行中にサインアウト → 再ログオン → 起動（または自動起動） | `instance.json` がない状態で前回終了している（Phase 1 以降）。ジョブが再開して完了する | 未実施 |
| AT-08 | 単一インスタンス | トレイ常駐中に exe をもう一度起動 | 新しいプロセスは即終了し、既存の URL が開く | 現行の仕組みで合格見込み |
| AT-09 | Mac で端末を閉じる | `./VideoCreator` を起動 → ターミナルのウィンドウを閉じる → `ls $DataDir/instance.json` | 存在しない（正常終了） | 未実施（Mac なし） |
| AT-10 | 自動起動の掃除 | 設定で ON → OFF → `reg query HKCU\Software\Microsoft\Windows\CurrentVersion\Run /v VideoCreator` | エントリーがない | Phase 1 |

AT-01 / AT-02 の判定には、外部の観測（OS のプロセス一覧・ファイルの有無・ログ）だけを使います。アプリ自身の報告には依存しません。

---

## 9. リスクと失敗モード

| リスク | 内容 | 緩和策 |
|---|---|---|
| 常駐していることに気付かない | トレイはオーバーフロー（∧）に隠れやすい | 初回だけ「バックグラウンドで実行中」とトースト通知を出す。設定で「閉じたら終了」も選べるようにする |
| 電力消費 | 電源要求の解除漏れ | Lease で参照カウントし、`finally` で必ず解除する。AT-06 で確認 |
| 蓋を閉じたときの誤解 | スリープ中に処理が進むと期待される | UI とドキュメントで「スリープ中は止まり、復帰後に続く」と明記する |
| 5 秒の猶予超過 | SIGHUP / ログオフで終了処理が間に合わない | 終了時は「状態の記録」だけを行い、レンダリングの完走は狙わない。ジョブの再開は既存の NFR-REL-02 に任せる |
| Job Object と既存の Job | 親が既に Job に属している場合（一部の端末や CI） | Windows 8 以降はネストした Job が可能。失敗時はログに記録し、従来の `ct` による Kill にフォールバックする |
| WinExe 化で診断しにくくなる | コンソール出力がなくなる | ファイルログ、`--console` 引数、トレイの「ログを開く」 |
| 2 つ目の DataDir | 別 DataDir の 2 インスタンスがトレイに 2 個並ぶ | ツールチップに DataDir を表示する |
| ローカル攻撃面 | 常駐時間が延びる | ループバック限定・CSRF ヘッダーを維持する。新しいポートや IPC は追加しない |
| macOS の署名 | ad-hoc 署名では、ログイン項目・通知・Gatekeeper で制約がある | Developer ID と公証の整備を Phase 2 の前提にする |

---

## 10. 未解決・要判断事項

1. 「画面を閉じたら」の既定動作を **常駐（トレイに残る）** にするか、**終了（ただし正常終了して次回再開）** にするか。推奨は、処理中だけ常駐し、アイドル時は終了を選べる設定です。
2. ログオン時の自動起動の既定値（推奨は OFF）。
3. `RegisterApplicationRestart` を既定で有効にするか。
4. 長時間 API の切り離し（0-4）で、UI が状態をどう追うか（既存の SSE に統合するか、ポーリングにするか）。
5. 未検証の項目: Ctrl+C 経路の所要時間、ブラウザーを閉じたあとの生成ジョブ継続、タブを閉じたときのプレビュー中断、`powercfg /requests`、macOS 全般。AT-04 / AT-05 / AT-06 / AT-09 で確認してください。

**決定（2026-12-09）:** 1 = 常駐（処理の有無にかかわらず通知領域に残る）、2 = OFF、3 = 有効、4 = 既存の SSE に統合、5 = すべて実測して方式を確定する。実装と実測の結果は §11 にまとめます。

---

## 11. 実装結果と実測（Phase 0 + Phase 1）

§10 の決定に従い、Phase 0（全 OS）と Phase 1（Windows）を実装しました。macOS は Phase 0 の部分だけが対象で、osx-arm64 のビルドが通ることまでを確認しています。

### 11.1 実装した構成

| 要素 | 実装 | 対応する Phase |
|---|---|---|
| 子プロセスの道連れ終了 | `ChildProcesses.cs`。Windows では `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE` の Job Object に FFmpeg などを入れる | 0 |
| 要求からの切り離し | `BackgroundWork.cs`。プレビュー・最適化・QA 修復・素材登録などを、要求のトークンではなくアプリ停止のトークンで実行する。同じキーの要求は実行中の処理に合流する | 0 |
| エクスポートキューの永続化 | `JobQueue.cs`。待ち行列をファイルに保存し、次の起動時に再開する | 0 |
| 実行中の処理の可視化 | `ActivityHub.cs` と `/api/activity`。既存の SSE に統合し、全画面のヘッダーに「実行中 N 件」と対象プロジェクトへのリンクを表示する（`activity.js`） | 0（決定 4） |
| ファイルログ | `FileLog.cs`。DataDir の `logs` に日ごとのファイルを作り、7 日を過ぎたものを削除する | 1 |
| コンソールなしの常駐 | WinExe 化と `TrayIcon.cs`（開く／サインイン時に起動／ログのフォルダーを開く／終了）。終了は処理中に確認する。初回だけバルーンで常駐を知らせる。完了の通知は1本の動画の大きなステップごとに1回だけ（「「…」動画の分析が終わりました。」／書き出し。失敗も知らせ、一時停止・キャンセル・終了による中断やプレビューなどの小さな処理では出さない。クリックでその画面を開く） | 1（決定 1） |
| サインイン時の起動 | `AutoStart`（`DesktopIntegration.cs`）。HKCU の Run 値に `--background` を書く。既定はオフで、管理者権限は不要。タスク マネージャーの［スタートアップ アプリ］で無効にされていると検出して表示する | 1（決定 2） |
| 更新後の再起動 | `RegisterApplicationRestart` に `--background` と DataDir を渡す。対話起動時の `VideoCreator__*` 環境変数を `background-launch.json` に保存し（秘密情報は除く）、バックグラウンド起動時に戻す | 1（決定 3） |
| スリープ抑止 | `PowerGuard`。処理中だけ `ES_SYSTEM_REQUIRED` を保持する。ディスプレイの消灯や、蓋を閉じる・電源ボタンによるスリープは妨げない | 1 |
| セッション終了 | 隠しウィンドウで `WM_QUERYENDSESSION` に 1 を返し、`WM_ENDSESSION` で正常に停止する | 1 |
| 診断 | `--console` でログを表示するコンソールを開く。`dotnet run` では起動元の端末に接続し、Ctrl+C で止められる | 1 |
| 設定画面 | 設定 →「常駐とサインイン時の起動」（`/api/settings/background`） | 1 |

Windows サービスは使っていません（§0 の 3）。待ち受けはループバック限定で、CSRF ヘッダーも従来どおり必要です。新しいポートや IPC は追加していません。

### 11.2 受け入れテストの結果

外部の観測（OS のプロセス一覧・ウィンドウ列挙・ファイルの有無・ログ・レジストリ・電源状態・Restart Manager・イベント ログ）で判定しました。Release の単一ファイル版を隔離 DataDir で起動しています。AT-06 と AT-07 は付録 A の `at06-at07.ps1` で 2 回実行し、2 回とも同じ結果でした。

| ID | 実装前 | 実装後 | 根拠 |
|---|---|---|---|
| AT-01 | コンソールの [X] で 0.7 秒以内に即死、`instance.json` が残る | 通常の起動ではコンソール自体がない。`--console` のウィンドウを閉じると 0.1 秒で正常終了し、`instance.json` も消える。Ctrl+C でも即座に正常終了する | 実測 |
| AT-02 | 親を強制終了しても ffmpeg が残る（孤児） | アプリを強制終了すると、ffmpeg は 0.24 秒で終了する | 実測 |
| AT-03 | キューはメモリにしかない | 停止時にキューにあった書き出しが、次の起動で再開して完了する | 自動テスト `Export_queued_when_the_app_stopped_resumes_on_the_next_start` |
| AT-04 | タブを閉じると中断（コードから導出） | 2 秒で切断してもプレビューは 100% まで進み、成果物が保存される | 実測と自動テスト `Preview_keeps_rendering_and_is_saved_after_the_page_that_asked_for_it_is_closed` |
| AT-05 | 未実施 | SSE を切断しても生成ジョブは Ready まで進む。表示されたウィンドウは 0 個 | 実測 |
| AT-06 | 未実施 | OS の電源状態（`CallNtPowerInformation(SystemExecutionState)`）が、アイドル時は none、書き出し中は `SYSTEM_REQUIRED`、終了後と完了後は none に戻る。再起動後の書き出し中も `SYSTEM_REQUIRED` になる。ログの「keeping the PC awake: True/False」とも一致する | 実測（OS 側の観測）と自動テスト `Sleep_guard_is_held_only_while_busy` |
| AT-07 | 未実施 | Windows Update やインストーラーと同じ経路である Restart Manager の `RmShutdown`（強制なし）を、書き出し中（ffmpeg 1 本）に呼ぶと、0.15〜0.17 秒で成功（rc=0）する。アプリは「Windows is ending the session」と記録して正常に停止し、ffmpeg は 0 本、`instance.json` も消える。書き出しは「interrupted by shutdown」として保存される | 実測（OS 側の観測とログ） |
| AT-08 | 合格見込み | 2 つ目のバックグラウンド起動は 0.43〜0.46 秒で静かに終了する（終了コード 0） | 実測 |
| AT-09 | 未実施 | Mac がないため未実施。osx-arm64 のビルドは成功 | ビルド |
| AT-10 | Phase 1 | 設定画面で ON → OFF にすると、HKCU の Run 値が元に戻る | `ui/verify-background.mjs` と自動テスト |

上記以外にも実測した項目:

- 環境変数を消した状態でバックグラウンド起動しても、0.8〜0.9 秒で応答した。ポートは `background-launch.json` から復元され、表示されたウィンドウとブラウザーの子プロセスはどちらも 0 個だった。
- 再起動登録のログには「--background --VideoCreator:DataDir "<path>"」が出力されることを確認した。
- 処理中に開いた別のページにも、「実行中 1 件」の表示が出ることを確認した（`ui/verify-background.mjs`）。
- 決定 3 は Restart Manager で確認した。`VideoCreator__*` 環境変数をすべて消した状態で `RmRestart` を呼ぶと成功し（rc=0）、OS が `"…\VideoCreator.exe" --background --VideoCreator:DataDir "<path>"` で再起動した。同じポートで 0.8 秒後に応答し、表示されたウィンドウとブラウザーの子プロセスはどちらも 0 個だった。中断された書き出しは「resuming export」として再開し、8 秒で done になった。Windows の Application ログには、Restart Manager のイベント 10000 / 10002（終了）/ 10003（再起動）/ 10001 が記録された。
- AT-06 の測定方法は、別プロセスで `PowerSetRequest(PowerRequestSystemRequired)` を保持させ、none → `SYSTEM_REQUIRED` → none と変わることで事前に確かめた。これにより、管理者権限が必要な `powercfg /requests` の代わりに使えることを確認している。

### 11.3 実測で見つかり、修正した不具合

| 症状 | 原因 | 修正 |
|---|---|---|
| 起動に失敗すると、メッセージを出さずに 0xE0434352 で異常終了する | `app.Run()` の後に `app.Logger` でログを書いていたが、その時点でロガー（EventLog）は破棄済みで `ObjectDisposedException` になった | そのログを削除した（ホストが「Hosting failed to start」を記録する）。いまは `#32770` のメッセージボックスが出て、終了コード 1 で終わる |
| `--console` で Ctrl+C を押しても止まらない | 起動元から「Ctrl+C を無視する」フラグを引き継いでいた | `AllocConsole` の後に `SetConsoleCtrlHandler(NULL, FALSE)` を呼ぶ |
| WinExe 化で、`dotnet run` の Ctrl+C が効かず、ログも端末に出ない | GUI のサブシステムではコンソールに接続されない。.NET はリダイレクト時にしか標準ハンドルを渡さない | 標準出力がリダイレクトされている場合か、親が `dotnet` の場合に限り、`AttachConsole(ATTACH_PARENT_PROCESS)` で接続する |
| 上の接続で、リダイレクトしたログが失われる | `AttachConsole` が標準ハンドルを上書きする | 接続前にハンドルを保存し、有効なものを接続後に戻す |
| 設定 API のテストを実行するたびに、一時フォルダー `vc-bg-*` が残る（負荷が高いときはテストも失敗する） | アプリの破棄よりも先にフォルダーを削除していた。ログ ファイルと SQLite の接続プールがファイルを開いたままだった | アプリを破棄し、`Store.Dispose()` で接続プールを解放してから削除する。3 回連続で成功し、フォルダーが残らないことを確認した |

親のコンソールに無条件に接続する方式は採用しませんでした。`run.cmd` の `start`（親は cmd）でもコンソールに接続してしまい、cmd のウィンドウが残るうえ、それを閉じるとアプリまで終了するためです。

### 11.4 残っている制約

- スリープ中は処理が進みません（§0 の 5）。抑止するのはアイドルスリープだけです。
- 強制終了すると `instance.json` が残ります。排他には OS が解放するロック ファイル（`instance.lock`）を使っているため、次の起動に支障はなく、`instance.json` は上書きされます。
- macOS のメニューバー常駐（Phase 2）と、配布・アンインストールの整備（Phase 3）は未実装です。
- AT-07 は、実際のサインアウトではなく Restart Manager で確認しました。実際にサインアウトすると、検証を行っているユーザーのセッションが終わってしまうためです。サインアウト時に OS が送るのも同じ `WM_QUERYENDSESSION` と `WM_ENDSESSION` です。ただし、サインアウトのときに OS が待つ時間と、その時間を過ぎた後の強制終了の動作は確認していません。

---

## 付録 A: 実験スクリプト

`lifecycle-exp.ps1`（引数 `-Scenario close|orphan`）。`$repo` と DLL のパスは環境に合わせて変更してください。補助の `hwnd.ps1` は、指定プロセスのコンソールに `AttachConsole` し、そのウィンドウへ `WM_CLOSE` を送ります（[X] クリックと同じ操作）。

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
# /api/health が 200 になるまで待つ → アプリの pid を Win32_Process から取得
# hwnd.ps1 -TargetPid <appPid> -Close
# 判定: プロセスの終了時間 / Test-Path "$tmp\data\instance.json" / app.log の末尾に "Application is shutting down" があるか
```

```powershell
# lifecycle-exp.ps1 -Scenario orphan（要点）: FFmpeg.cs と同じフラグで子を起動し、親のコンソールを閉じる
$p = New-Object System.Diagnostics.Process
$p.StartInfo = New-Object System.Diagnostics.ProcessStartInfo($ff, '-hide_banner -loglevel error -re -f lavfi -i nullsrc=s=320x240 -t 600 -f null -')
$p.StartInfo.UseShellExecute = $false; $p.StartInfo.CreateNoWindow = $true; $p.StartInfo.RedirectStandardError = $true
[void]$p.Start(); $p.WaitForExit()
# 別プロセスから親 PowerShell のコンソールに WM_CLOSE → 8 秒後に Get-Process -Id <ffmpegPid> で生存を確認
```

`at06-at07.ps1`（引数 `-Exe <単一ファイル版のパス> -Port <空きポート>`）は、AT-06・AT-07・決定 3 をまとめて判定します。管理者権限は不要です。電源状態の読み取りが正しいかどうかは、補助の `hold-power.ps1` で事前に確認します。`hold-power.ps1` は、別プロセスで `PowerSetRequest(PowerRequestSystemRequired)` を 8 秒間保持します。

```powershell
# at06-at07.ps1（要点）
[DllImport("powrprof.dll")] static extern uint CallNtPowerInformation(int level, IntPtr i, uint il, out uint o, uint ol);
# 16 = SystemExecutionState。システム全体の値で、他プロセスの電源要求も反映される。1 = ES_SYSTEM_REQUIRED
# 1) キャリブレーション: hold-power.ps1 の実行前・保持中・終了後に読み、none → SYSTEM_REQUIRED → none を確認する
# 2) 隔離 DataDir で exe を起動 → 素材登録 → P8 ジョブ → 承認 → 起動から 62 秒以上待つ（OS は 60 秒以上動いたアプリだけを再起動する）
#    → 書き出しを開始し、state = rendering かつ ffmpeg の子が 1 本以上になるまで 0.2 秒間隔で待つ → 電源状態を読む
# 3) RmStartSession → RmRegisterResources(RM_UNIQUE_PROCESS = pid と開始時刻) → RmGetList（種別と再起動可否）
#    → RmShutdown(flags = 0。強制しない) → 所要時間・プロセスの生存・ffmpeg の本数・instance.json・ログを確認する
# 4) VideoCreator__* 環境変数をすべて消してから RmRestart → health・コマンドライン・表示ウィンドウ数・
#    ブラウザーの子プロセス数を調べ、書き出しが done になるまで追う → Application ログの RestartManager イベントを確認する
```

```powershell
# hold-power.ps1 <marker> <秒数>（要点）
$c = New-Object P+C; $c.F = 1; $c.S = [Runtime.InteropServices.Marshal]::StringToHGlobalUni('vc-calibration')   # REASON_CONTEXT（SIMPLE_STRING）
$h = [P]::PowerCreateRequest([ref]$c)
$ok = [P]::PowerSetRequest($h, 1)             # 1 = PowerRequestSystemRequired
"$h $ok" | Set-Content $Marker; Start-Sleep $Hold   # 終了時に OS が要求を解放する
```

## 付録 B: 参考資料

- .NET 10 breaking change（SIGTERM / SIGHUP の既定ハンドラー削除）: https://learn.microsoft.com/dotnet/core/compatibility/core-libraries/10.0/sigterm-signal-handler
- ConsoleLifetime（release/10.0 のソース）: https://github.com/dotnet/runtime/blob/release/10.0/src/libraries/Microsoft.Extensions.Hosting/src/Internal/ConsoleLifetime.netcoreapp.cs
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
