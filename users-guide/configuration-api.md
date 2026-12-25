# 設定・APIリファレンス

<!-- language-nav -->
[日本語](configuration-api.md) | [English](en/configuration-api.md) | [한국어](ko/configuration-api.md) | [简体中文](zh-CN/configuration-api.md)
<!-- /language-nav -->

[はじめに](../README.md) / [ガイド目次](README.md) / [詳細概要](overview.md) / [エンジニア向け](technical-reference.md)

[アプリREADME](../README.md) / [ガイド目次](README.md) / [クイックスタート](quickstart.md) / [画面](screens.md) / [困ったとき](troubleshooting.md) / [構成・拡張](technical-reference.md) / [検証と保守](verification.md)

## 起動設定

UIの表示言語はブラウザーの言語切り替えで保存します。動画の音声言語はプロジェクトごとに指定します。`POST /api/projects` は `{"name":"Example","language":"en-US"}`、`PATCH /api/projects/{id}` は `{"language":"ko-KR"}` のように指定できます。対応値は `ja-JP`（省略時の既定）・`en-US`・`zh-CN`・`ko-KR`。非対応値は422、生成・書き出し中の言語変更は409です。変更後は新しい候補を生成してください。既存の編集計画は作成時の言語を保持します。

[appsettings.json](../src/VideoCreator.App/appsettings.json)の `VideoCreator` セクション、環境変数、コマンドラインで設定します。環境変数は `VideoCreator__Llm__Endpoint` のように区切りを `__` にします。下表は[AppOptions](../src/VideoCreator.App/AppOptions.cs)の既定です。配布ファイルの具体的なエンドポイントは自分の値へ変更してください。

| 設定 | 既定・意味 |
|---|---|
| Port / OpenBrowser | `8765` / `true`。loopbackの待受と起動後のブラウザー表示 |
| AllowPortFallback | `true`。Port を別のソフトが使っていたら空いているloopbackポートで待ち受け、そのURLを開く。同じ DataDir の VideoCreator が起動中なら（`DataDir/instance.lock`）、2つ目は起動せずに起動中の画面を開いて終了する |
| DataDir | 未指定なら `%LOCALAPPDATA%\VideoCreator`。DBとキャッシュ |
| ProjectsDir | 未指定ならWindowsのMyVideos内 `VideoCreator`。新規プロジェクト用。画面で保存した値が優先 |
| FfmpegBin / FontsDir / PresetsDir | 未指定ならリポジトリ上位のtools等を探索 |
| FaceModel / UpscaleModel | 未指定ならtoolsのUltraFace / Real-ESRGANモデル |
| LocalOnly | `false`。`true`ならLLMを使わないことを固定。ASRは停止しない |
| SeriesPreviewConcurrency | `1`（順次）。比較実験では `VideoCreator__SeriesPreviewConcurrency=2` を設定してアプリを起動。第1話は単独で作り、第2話以降を最大2本同時に作る |
| ExportConcurrency | `2`（設定範囲は `1`〜`4`）。最終書き出しの同時実行数。`VideoCreator__ExportConcurrency=1` で1本ずつにできる。候補の生成は書き出しと同時に実行しない |
| Asr.Provider / Locale / Model | `azure` / `ja-JP` / `MAI-Transcribe-2.5`。Providerがazureで、Microsoft Foundry の接続があるとASR有効（送信先・認証は Foundry と同じ。別のEndpoint設定はなし。`Asr.Endpoint` は検証用に送信先を固定する上書きで、通常は設定しません）。アプリからの生成ではプロジェクトの `language` が Locale より優先されます |
| Llm.TenantId | 未指定ならAzure Identityの既定。Entra IDで使うテナント。画面に保存した接続の設定が優先 |
| Llm.Provider | `azure-openai`。`azure-openai` / `copilot` / `none` |
| Llm.Endpoint / Deployment | 空 / `gpt-chat-latest`。自分のデプロイ名を設定 |
| Llm.EmbeddingDeployment / ImageDeployment | `text-embedding-3-large` / 空。前者はシリーズ分割で話題の変わり目を探す埋め込み（空なら語彙だけで判定）、後者は Viva Engage 用バナー画像を作る画像デプロイ（任意） |
| Llm.RecapDeployment / DecisionDeployment | 空 / 空。前者は章のまとめ（ここまでのまとめ）を書くチャットデプロイ（例 `model-router`、空ならメインの Deployment）、後者は各まとめが章の発話だけで裏付けられるかを確率で判定する Microsoft Decision のデプロイ（例 `decision-1.1`、空なら自動検査なしで承認時に人が確認）。どちらも Microsoft Foundry のみ |
| Llm.CopilotCliPath / CopilotModel | 未指定ならCLI検出／既定モデル |
| Llm.SingleCallCharBudget | `12000`。標準の分割判断用文字量。トークン上限そのものではない |
| Dictionary | `[]`。ASRのフレーズリストと未出現語チェックに使う固有名詞 |
| AudioRepair | 音声の自動修復（`Enabled`・`PythonExe`・`AutoSetup`・`Adapt`・`Device`）と左右の音量合わせ（`BalanceChannels`）。Windows ARM64 の CPU は `Arm64Native=auto`（既定）でネイティブ、`off` で x64 互換実行。詳細は[テクニカルリファレンス](technical-reference.md)の「音声の事前チェックと自動修復」 |

例：別ポートで起動し、AI選定を使わない場合（Speechの設定は別途必要）。

```powershell
$env:VideoCreator__Port = '18765'
$env:VideoCreator__OpenBrowser = 'false'
$env:VideoCreator__LocalOnly = 'true'
dotnet run --project src\VideoCreator.App -c Release
```

環境変数はそのPowerShellと子プロセスに適用されます。次のターミナルでは設定し直します。ASRも無効にして画面だけ確認する場合は `VideoCreator__Asr__Provider=none` を指定しますが、字幕生成の通常利用ではありません。

並列の効果を比べるには、同じ素材・設定・キャッシュ条件で、3話以上のシリーズを `1` と `2` で生成し、全話のプレビュー作成時間（ジョブの `stage_seconds.preview`、秒）を比べます。PCの負荷によっては短縮しないため、既定は `1` です。最終書き出しの同時実行数は上表の別設定です。各書き出しでは投稿文の準備を映像処理と重ね、画像生成と配布用ファイルの確定は映像の自動チェック後に行います。

## 設定の寿命

- MAI-Transcribe-2.5 は個別のモデルデプロイではなく、[対応リージョンの Speech リソース](https://learn.microsoft.com/azure/ai-services/speech-service/mai-transcribe)から利用します。字幕は Microsoft Foundry と同じリソースの Speech を使うため、別の接続設定はありません（モデルは `Asr.Model`）。Foundry の「接続テスト」「テストして保存」で字幕の書き起こしも確認し、使われたモデル名を表示します。非対応リージョンでは標準モデルへ切り替わるため、テスト結果のモデル名を確認してください。従量課金で、Azure の予算アラートは利用額のハード上限ではありません。
- LLM方式・Foundry／Copilotの画面設定は `DataDir/ai-settings.json` に保存され、再起動後も起動設定より優先。接続情報はテスト合格後に保存。保存した接続を削除すると起動設定へ戻ります。旧版で保存した個別の Speech 接続は使われず、次の保存で消えます。キー・トークンはWindows DPAPIで暗号化し、非対応OSでは保存を拒否します。
- プロジェクト保存先の画面変更はStoreのsettingに永続化。起動設定より優先。
- パターン・生成オプションの画面選択はプロジェクトごとにStoreへ保存し、再起動後も復元。生成時にはJob.Optionsにも記録。
- ワークフローの最終表示段階と対象ジョブ・編集計画・書き出しはProject.WorkflowStateに保存。参照先が無効な場合は前段階へ戻る。
- BrandKitは共通Store、BGMはライブラリまたはプロジェクト、画像生成の作る／作らないはProject。
- プリセットは起動時にロード。ファイルを編集したら再起動。

## HTTP契約

- 既定のbase URL：`http://127.0.0.1:8765`。以下のルートにはすべて `/api` を付けます。
- JSONは `snake_case`。enumも文字列。共有定義は[Json](../src/VideoCreator.Core/Json.cs)と[Models](../src/VideoCreator.Core/Models/Models.cs)。
- 書き込み系は `X-VideoCreator: 1` が必須。JSONは `Content-Type: application/json`。
- GET/HEADにはこのヘッダーを要求しません。ヘッダーは認証やAPIキーではなく、クロスサイト書き込みを防ぐガードです。
- 通常のエラーは `{ "error": { "code": "...", "message": "...", "detail": ... } }`。HTTP statusとcodeの両方を扱う。`/api` では、ヘッダー不足（`E-CSRF`）・不正な JSON（`E-VALIDATION`）・存在しない API（`E-NOT-FOUND`）・未対応のメソッド（`E-METHOD`）も同じ形です。Host の拒否だけはプレーンテキストです。
- 非同期書き出しの `202` は受付であり、完了ではありません。返されたrender IDをポーリングします。
- 一般の要求上限は64MiB。**動画uploadルートは独自の上限を解除**し、multipartを一時バッファしてコピーします。BGMはHTTP bodyを2000MiBへ変更します（1回で最大20曲）が、multipart解析にも別の上限があります。他ルートに動画と同じ無制限条件を適用しないでください。

## ルート一覧

完全なハンドラーと要求recordは[Api.cs](../src/VideoCreator.App/Api.cs)が一次資料です。下表の `{id}` は各リソースのIDです。

| 分野 | Method・ルート | 内容 |
|---|---|---|
| 診断 | GET `/health` | FFmpeg・不足フィルタ・ASR・LLM・モデル等。設定・検出でありクラウド疎通を保証しない |
| 設定 | GET / PUT `/settings` | 読取／`{"llm_provider":"none"}` 等でLLM切替 |
| 出力ファイル名 | PUT `/settings/export-file-name` | `{"template":"{main_title} - {subtitle}.mp4"}` で保存。保存済み形式・既定形式・例は `GET /settings` の `export_file_name`。無効な形式は 400 |
| Foundry接続 | POST `/settings/ai/foundry/test`、PUT / DELETE `/settings/ai/foundry` | `{"endpoint":"https://<resource>.cognitiveservices.azure.com/","deployment":"…","embedding_deployment":"…","image_deployment":"…","auth":"entra","tenant_id":"<tenant-guid>"}`。`auth` は `entra` / `key`（キー方式は `api_key`）。チャット・指定時の埋め込み・字幕の書き起こし（1秒の合成無音）を検証し、字幕が失敗すれば不合格。字幕は別の接続を持たず、この接続（同じリソース）を使う。LLM不使用固定ではテスト・保存不可 |
| Copilot接続 | POST `/settings/ai/copilot/models`、POST `/settings/ai/copilot/test`、PUT / DELETE `/settings/ai/copilot` | `{"auth":"user","model":"…","reasoning_effort":"…","context_tier":"default"}`（`auth` は `user` / `token`、トークン方式は `github_token`）。modelsは選べるモデルの一覧、testは保存せずに接続を確認、PUTはテスト合格時だけ保存。LLM不使用固定ではテスト・保存不可 |
| Azureリソース一覧 | POST `/settings/ai/azure/resources` | `{"tenant_id":"<tenant-guid>"}`（省略可）。サインイン中の Entra ID で ARM を読み、`subscriptions`・`accounts`（`endpoint`・`speech`・`foundry`・`key_auth_disabled`・`custom_domain`・`can_transcribe`/`can_chat`/`can_embed`。権限を読めなければ `null`）・`issues`（読めなかったサブスクリプション）を返す。キーは読まない。失敗は422（`arm_unauthorized`/`arm_forbidden`/`entra_signin` 等） |
| 設定の下書き | GET `/settings/drafts`／PUT・DELETE `/settings/drafts/{foundry\|copilot\|projects_dir}` | 設定画面の未適用の入力。GETは下書きのある節だけを返す。PUTは文字列を前後空白除去・空はnull・2048字超は422、範囲外の列挙値は捨てて保存し `updated_at` を付けて返す。キー・トークンの欄は持たない。DELETEは204（不明な節は404）。下書きは接続に使われず、保存・削除・保存先の変更が成功すると消える |
| Azureデプロイ一覧 | POST `/settings/ai/azure/deployments` | `{"tenant_id":"…","account_id":"/subscriptions/…/providers/Microsoft.CognitiveServices/accounts/<name>"}`。`deployments`（`name`・`model`・`chat`・`embeddings`・`provisioning_state`）を返す。Cognitive Services 以外のIDは送信前に422（`invalid_input`） |
| 保存先 | GET `/settings/projects-dir` | path、source、configured_path、件数、移動進捗 |
| 保存先 | POST `/settings/projects-dir/plan` | `{"path":"D:\\Videos\\VideoCreator","move":true}` の事前確認 |
| 保存先 | PUT `/settings/projects-dir` | 同形式で実際に変更／移動 |
| 保存先 | POST `/projects/restore` | 保存先フォルダー内の `.videocreator\state.json` から、このPCに無いプロジェクトを復元。`scanned`・`restored`・`already_present`・`failed`・`missing_sources` を返す（既存は上書きしない） |
| 保存先 | POST `/projects/scan`、POST `/projects/import` | scanは保存先フォルダーのプロジェクトの保存情報を読み込まずに一覧。importは `{"folder":"…","mode":"add"}`（`mode` は `add` / `merge` / `overwrite`）で1件を読み込む。生成・書き出し・カード作成中は409 `E-PROJECTS-BUSY` |
| 常駐 | GET / PUT `/settings/background` | `{autostart:{supported,enabled,blocked},log_dir}`。PUTは `{"autostart":true}` でWindowsのサインイン時の起動を切り替え（Windows以外は422 `E-UNSUPPORTED`） |
| 動作状況 | GET `/activity`、GET `/activity/events` | アプリで実行中・一時停止中の処理（生成・書き出し・プレビュー・解析など）。各項目は `state`（running / queued / paused）、`target`（ジョブID／書き出しID）、`actions`（いま可能な pause / resume / cancel）、`project_name`、`progress` を持つ。後者はSSE |
| パターン | GET `/presets` | 起動時ロード済みプリセット |
| Project | GET / POST `/projects` | 一覧／`{"name":"作業名"}` で作成（同じ名前のフォルダーがあれば 409）。`name` を空にすると `default_name` を名前にし、使用中なら「名前 (2)」のように番号を付ける |
| Project | GET / PATCH / DELETE `/projects/{id}` | 詳細（`resume_state` に再開段階と対象IDを返す）／`{"name":"新しい名前"}`（`language` との片方または両方）／削除 |
| Project | PUT `/projects/{id}/proper-nouns` | `{"proper_nouns":[{"display_text":"…","reading":"…","variants":["…"],"type":"…"}]}`。最大100件 |
| Project | GET `/projects/{id}/patterns` | プロジェクトで作ったパターン（ジョブ）ごとの候補・書き出しの一覧 |
| Project | PUT `/projects/{id}/generation-settings` | パターンと生成オプションをプロジェクトに保存 |
| Project | PUT `/projects/{id}/workflow-state` | 現在の段階（`project` / `settings` / `job` / `candidates` / `exports` / `review` / `render`）を保存。`exports` は `job_id` 必須で、Job が `ready` / `done` のときだけ |
| Asset | POST `/projects/{id}/assets` | `{"path":"C:\\Videos\\talk.mp4"}`（任意で `meeting_recording`）。コピーしない |
| Asset | POST `/projects/{id}/assets/upload` | multipartの `file` フィールド（先頭のファイルを使用）で動画をコピー。同じファイル名の別の動画は「名前 (2)」として保存し、既存の素材を上書きしない |
| Rights | POST `/projects/{id}/rights` | `{"asset_id":"...","confirmed":true}` |
| 見積もり | GET `/projects/{id}/estimate?preset=P4` | scope別の送信量・単価ベースの推定 |
| 画面構成 | GET `/projects/{id}/layouts` | 任意の `?orientation=auto\|portrait\|landscape`（省略時は保存済みの生成設定）。パターンごとの画面構成の図データの配列 `[{preset_id, planner, width, height, captions, beats:[{kind, sec, speaker, boxes:[{slot, asset_id, shape, x, y, w, h, backdrop}]}], issues, face_basis}]`。位置は生成と同じ計算（現在の役割・選択シーン・解析済みの顔）、`sec` は代表値。`asset_id` が null の枠は未登録の素材の例示。`issues` は生成できない・映らない組み合わせ（`need_screen`・`no_scenes`・`many_screens`・`only_main`・`auto_screen`・`auto_speaker`・`one_camera`・`implicit_main`・`no_place`） |
| Asset | PATCH `/assets/{id}` | role、speaker、sync_offset、clear_speaker、pip_scenes、audio_ref、meeting_recording、keep_participants |
| Asset | GET `/assets/{id}/audio-health` | 取り込み時の音声の判定結果（修復済みなら修復後の結果） |
| 登壇者紹介 | POST `/assets/{id}/speaker-scene`、POST `/assets/{id}/speaker-people`、GET `/assets/{id}/speaker-regions?t=秒` | ローカルの顔検出で、各登壇者の範囲に顔が映る場面を探す（`{"duration":…,"regions":[{x,y,width,height}]}`）／登壇者を検出する（`{"duration":…,"time":…}`）／指定時刻の人物枠を返す。設定は変更しない。顔検出モデルがなければ503 `E-FACE-MODEL`、入力不正は422 `E-SPEAKER-INTRO` |
| 本編範囲 | POST `/projects/{id}/body-trim/analyze`、PUT `/projects/{id}/body-trim`、GET `/assets/{id}/source-preview` | 主動画を解析して本編の編集点を提案、`{"mode":"off\|manual\|auto","asset_id":"…","start":…,"end":…}` の保存（エラーはすべて `E-TRIM-RANGE`）、編集点確認用の元動画の再生 |
| Transcript | GET / PATCH `/assets/{id}/transcript` | 読取／`{"edits":[{"word_id":"...","text":"修正文"}]}` |
| 音 | GET `/bgm?project_id=...` | ライブラリ、プロジェクトの曲、使う設定ならアプリ共通の曲（使わない設定でも、編集計画で使っている共通曲は含む）。各曲の `analysis`（lufs, lra, start, end, bpm, onset_rate, brightness, energy, short_term） |
| 音 | POST `/projects/{id}/bgm` | multipart。file（複数可、最大20）、権利確認 `rights_confirmed`。登録時に曲を測定。201 `{tracks, skipped}`（読めない・5秒未満の曲は skipped に理由） |
| 音 | DELETE `/projects/{id}/bgm/{bgmId}` | 登録を外す（ファイルも削除）。編集計画で使っていると 409 `E-BGM-IN-USE` |
| 音 | GET `/bgm/shared` | アプリ共通の曲（`source: "shared"`）。プロジェクトの生成設定 `use_shared_bgm`（標準 true）が true のとき、そのプロジェクトの `/bgm?project_id=...` にも含まれる（同じファイル名はプロジェクトの曲を優先） |
| 音 | POST `/bgm/shared` | multipart。`/projects/{id}/bgm` と同じ形式で、アプリのデータフォルダーの `bgm` に保存 |
| 音 | DELETE `/bgm/shared/{bgmId}` | アプリ共通から外す（ファイルも削除）。どのプロジェクトでも編集計画で使っていると 409 `E-BGM-IN-USE` |
| 音 | POST `/projects/{id}/bgm/{bgmId}/share` | プロジェクトの曲をアプリ共通にする（同じ id のまま、ファイルをアプリのデータフォルダーへ移動）。同じ名前の共通曲があると 409 `E-BGM-EXISTS` |
| OS | POST `/dialogs/folder` | `{"initial_path":"...","title":"..."}`（`title` は省略可、ダイアログの見出し）。ダイアログは最前面に表示。取消は `{"path":null}` |
| カード | POST `/projects/{id}/scene-cards` | asset_id **か** brand_path、count 2〜6（既定4）、任意の `replace`。両方指定不可。201 |
| カード | PUT `/projects/{id}/scene-cards/settings` | `{"make":true}`。以後の生成で画像を使用 |
| カード | GET `/projects/{id}/scene-cards/{index}` | 抽出画像（0始まり） |
| BrandKit | GET / PUT / DELETE `/brandkit` | 共通登録。PUTはpaths、rights_confirmed、card_sec、upscale |
| BrandKit | POST `/brandkit/enhance` | 登録済みの高画質化を開始（202） |
| 生成 | POST `/projects/{id}/jobs` | preset_ids、instruction、options、任意の derived_from_job_id。202 `{job_id, cost, companion_job_id, job_ids}` |
| Job | GET `/jobs/{id}` | 状態、候補ID、警告等。複数本を生成するジョブでは1本目ができると `first_preview_id` を返す |
| Job | DELETE `/jobs/{id}` | パターン（ジョブ）を候補・編集計画・書き出しごと削除。生成・書き出し中は409 `E-JOB-BUSY` |
| Job | POST `/jobs/{id}/cancel` | 202 は受付。待機中・一時停止中は即時中止、実行中は停止後に `cancelled`（GET／SSE で確認） |
| Job | POST `/jobs/{id}/pause`、POST `/jobs/{id}/resume` | 一時停止（待機中は順番から外し、実行中は次の区切りで止めて `paused`。再起動後も保つ）／順番待ちに戻す（終わった工程は使い回す）。202、不可は409 `E-NOT-RUNNING`／`E-NOT-PAUSED` |
| Job | GET `/jobs/{id}/events` | SSE（EventSource）、stage・progress等。1本目の再生を開始できると `first_preview_id` を通知 |
| 候補 | GET `/jobs/{id}/candidates` | candidate、review_available（確認・修正できるか）、preview、preview_url、preview_stale、approval、export、final_render_id、final_render_stale |
| 承認 | PUT `/jobs/{id}/candidates/{candidateId}/approval` | `{"approved":true}`／falseで取り消し。未完成の候補を確認・修正、承認、書き出ししようとすると409 `E-JOB-NOT-READY` |
| 一括 | POST `/jobs/{id}/exports` | `{"candidate_ids":["..."],"pattern_names":{"P4":"Highlight clip (long → 30 s)"}}`（`pattern_names` は任意。画面の表示名で書き出し先のパターンフォルダーを名付け、省略・不正な名前ならプリセット名）。全件事前検証後202。不可が1件でもあれば何も始めず、単独の書き出しと同じコード（`E-NOT-APPROVED`・`E-PLAN-STALE`・422 `E-IMAGE-CONFIG`・422 `E-QA-HARDFAIL`・`E-EXPORT-BUSY` のうち最も先に当たったもの）と、候補ごとの `code`・`reason` を返す |
| 再生成 | POST `/jobs/{id}/regenerate` | instruction、exclude_candidate_ids。前候補を除外して再選定 |
| 編集 | GET / PATCH `/editplans/{id}` | 計画と計画QA／opsで編集 |
| QA承認 | PUT `/editplans/{id}/qa/approval` | `plan_hash`、`checks:[{check_id,result_hash}]`、`approved`、任意の `approve_all`。個別確認の取り消し、または内容を含む一括承認 |
| 自動修復 | POST `/editplans/{id}/qa/repair`、POST `/editplans/{id}/qa/repair/{repairId}/undo` | `{"check_ids":[…]}`（省略可）のQA指摘をルール→設定済みのLLMの順に修復し、計画QAで再確認。undoはその後に編集していない場合だけ元に戻す（編集済みは409 `E-PLAN-STALE`） |
| 最適化 | POST `/editplans/{id}/optimize` | `{"section":"all"}`（`telops` / `scenes` / `chapters` / `names` / `sfx` / `demo`）でAI解析結果を最適化。LLM未設定は422 `E-LLM-NOT-CONFIGURED` |
| Preview | POST `/editplans/{id}/preview` | その計画のプレビュー再作成 |
| Preview | GET `/editplans/{id}/preview/progress` | running、progress、step |
| 直接出力 | POST `/editplans/{id}/render` | 本文は省略可。`{"pattern_name":"..."}` で書き出し先のパターンフォルダー名（画面の表示名）を指定。候補承認→承認PlanHash一致→画像デプロイの設定→計画ハードQA→処理中→空き容量の順に検証し、単独書き出し受付（202 `{render_id}`） |
| Render | GET `/renders/{id}` | queued / rendering / paused / done / stale（計画の変更で失効）/ failed / cancelled等。`notes` は書き出し時の補足（拡大表示する画面録画の高画質化の採否と実測値など） |
| Render | POST `/renders/{id}/cancel` | 待機中・一時停止中・書き出し中を取り消し（書き出し中は止めて何も公開しない。終わったものは409 `E-NOT-QUEUED`） |
| Render | POST `/renders/{id}/pause`、POST `/renders/{id}/resume` | 待機中・書き出し中の一時停止（書きかけは破棄。再起動後も保つ）／順番待ちに戻す（最初から描画し直す）。200、不可は409 `E-NOT-QUEUED`／`E-NOT-PAUSED` |
| Artifacts | GET `/renders/{id}/artifacts` | 完了した書き出しの `path`（絶対パス）、`available`、`files:[{key,path,available,preview_type}]`。種類は `video` / `image` / `text`（非対応は省略）。記録済み成果物のみで、投稿文を生成しない |
| Files | GET `/renders/{id}/files/{key}` | outputsのキーに対応するファイル。動画はRange対応 |
| Preview | GET `/renders/{id}/files/{key}/preview` | テキスト成果物の `{text,truncated}`。先頭65,536文字まで。非対応形式は422、ファイル欠損は404、失効は409 |
| Post | GET / POST `/renders/{id}/post` | GETは保存済み投稿文を返すだけ（読み取り専用。なければ404 `E-POST-NOT-MADE`）。POSTは作成・保存し、既にあれば別案で上書き。画面は保存済みファイルの有無を確認し、未生成時は明示操作でPOSTを呼び出す |
| OS | POST `/renders/{id}/open-folder` | 完了ファイルをエクスプローラー（macOSはFinder）で選択。202。ファイル欠損は404、起動失敗は500 `E-OPEN-FOLDER`、WindowsとmacOS以外は501 `E-PLATFORM` |
| Media | GET `/media/{renderId}` | 主にプレビュー動画。Range対応 |
| PiP | POST `/assets/{id}/pip-scenes` | ローカルで画面変化を検出し、副映像自身の時刻によるシーン候補 `[{t0,t1,kind,suggested,slides,coverage}]` を返す。`kind` は `slide`（スライド原本と一致）／`fullscreen`（タスクバーのない全画面）／`screen`、`suggested` は初期選択の推奨、`slides` は 0.5 秒以上写るスライド番号。使用許可の保存は行わない |
| PiP | GET `/assets/{id}/frame?t=秒` | 登録素材から候補確認用JPEGを取得 |
| PiP | PATCH `/assets/{id}` | `{"pip_scenes":[{"t0":34,"t1":38}]}` で使用可能シーンを保存。最大500区間、有限・素材内・正の長さ・重複なし。空配列は全解除。P11生成時に1本の基準映像＋1本の `screen` が必要 |
| PiP | POST `/assets/{id}/deck` | multipart で スライド原本（.pptx/.ppsx/.ppt/.pps、またはスライド画像の .zip）を登録。幅 3840 px の PNG に書き出し、録画と照合して `deck`・`slide_spans` を保存した素材を返す。.pptx の変換は Windows の PowerPoint、なければ LibreOffice（環境変数 `VIDEOCREATOR_SOFFICE` で `soffice` を指定可）。クリックのビルドは段階ごとの画像（`slides[].step`）。どちらもない・変換失敗は422 `E-DECK`。`deck.source` は `powerpoint` / `libreoffice` / `images` |
| PiP | DELETE `/assets/{id}/deck` | スライド原本を解除（以後は録画のフレームを表示） |
| PiP | GET `/assets/{id}/slides/{n}` | スライド n のサムネイルJPEG（幅480） |

P11の `pip_scenes` は使用を許可する範囲であり、全区間を表示する指定ではありません。発話との重なりで絞り、顔・字幕を避けて自動配置し、小さすぎる場合や顔位置不明時は資料へ切り替えます。音声同期不能は `E-PIP-SYNC`、使用区間未設定・重なりなしは `E-PIP-SCENES`。主映像の変更は全素材の同期値（手入力を含む）を初期化します。反映には新しい生成が必要です。

会議録画のように遅れが段階的に変わる副映像は `sync_method: "audio-map"` となり、`sync_map: [{"t":…, "d":…}]`（基準映像の秒 `t` で副映像が `d` 秒遅い）に区間ごとの遅れを保存します。`sync_offset` はその中央値です。生成時に選択シーンから資料部分を検出し、`pip_content: {"x","y","w","h"}`（副映像の画素）に保存します。PiP・切り替えはこの範囲だけを表示します。`pip_scenes` を保存し直すと `pip_content` は消え、次回生成時に再検出されます。

スライド原本を登録すると、録画の資料部分を 2fps で各スライドと照合し（正規化相互相関、スコア 0.85 以上かつ他スライドより 0.2 以上高いときだけ一致）、一致区間を `slide_spans` に保存します。生成時は一致した区間だけ録画の代わりに原本画像を表示し、スライドの変わり目でクリップを分けます（QA の最短ショットは同じ配置の連続を1ショットとして数えます）。パターンの `screen.main_min_scale`（0.5〜1、P11 は 0.72）は顔と資料・字幕が重なるときに人物映像を縮小できる下限、`telop.caption.avoid_faces` は字幕を顔・資料と重ならない高さへ移す設定、`allow_outside_safe` はセーフゾーン外への移動の許可です。

BGM multipartの権利確認等は[Api.csの実装](../src/VideoCreator.App/Api.cs)を参照してください。パスを渡すAPIやOSダイアログは単一ローカルユーザー向けで、リモート操作の汎用契約ではありません。

QA承認のハッシュは編集計画GET応答の `plan_hash` と各QA項目の `review_hash` を使います。個別操作は従来どおりチェック結果の確認だけを記録し、`approved: false` で取り消します。一括は `approved: true`、`approve_all: true` と実施済みの全項目（承認済みを含む）を送ります。全テロップ・カード・速報を承認し、既存の候補承認を更新して再判定した実施済み結果を承認します。未承認の候補は新規承認しません。変更された計画の古いプレビューは失効し、ほかの不合格や書き出し制約は残ります。空・重複・未知・未実施・不足した一括対象は422、計画や結果の変更・書き出し中は409で、部分保存しません。

## Job.Options

| キー | 値・制約 |
|---|---|
| scope | economy / balanced / full（既定balanced） |
| bgm | auto / none / scene（場面ごとに自動選曲。プロジェクトの曲、なければ内蔵曲から）/ 曲ID |
| sfx / tsukkomi | bool。AIツッコミはP3で使用 |
| tsukkomi_style | `auto`（既定）/ `telop` / `card`。AIツッコミの見せ方。`telop` は映像を止めずに重ねるテロップ、`card` は発言直後に2〜3秒の停止カード（画像／パネル＋文字＋専用BGM）。`auto` は発言が終わり、次の発言が受け答えでなく、本編の端・ほかのカード／オープニングから離れ（8秒以上）、カードの合計が本編の10%以内に収まる所だけカード、それ以外はテロップ。それ以外の値は 422 |
| parts / part_minutes | 本数2〜20 **か** 1本の分数1〜60。互いに排他。両方nullならショート |
| opening / closing / scene_cards | bool。使用可能な共通登録等を確認 |
| mask_words | 伏せる語の配列（20語まで、1語30文字まで） |
| short_count | ショート動画のパターンが提案する候補数の上限（1〜30、既定3）。ほかのパターンは常に3件 |
| orientation | `auto`（既定。主動画が横長なら1920×1080、それ以外は1080×1920）/ `portrait` / `landscape` |
| scene_descriptions / program_name / today_agenda | 話題の常時表示帯、その右端の番組名（40文字まで）、オープニング直後のアジェンダ表示 |
| chapter_recap | 章のまとめ（既定 false）。各章（30秒以上）の終わりに約10秒の「ここまでのまとめ」ボード（見出し・2〜4個の要点の図・一文の要約、アニメーション付き）を入れる。その章の発話だけから作り、要点ごとに発話の引用を根拠として付ける。承認するまで書き出せない。ショートでは使わない |
| people_focus | bool。横長の対話動画で人物を中心に寄せる（既定false） |
| speech_clarity | bool。生成前に声以外の雑音・部屋の響きをAIで取り除き、声を聞き取りやすくする（既定false。音声修復の部品が必要） |
| audio_gap_cut / audio_gap_ids | 録音が途切れた箇所の扱い。`keep`（既定）/ `all` / `selected`（`audio_gap_ids` の箇所だけ） |
| reuse_analysis | bool（既定true）。falseなら同じ素材の解析を最初からやり直す |
| make_engage_image / engage_image_deployment | Viva Engage 用画像を作るか、使う画像デプロイ名（200文字まで） |

画面・APIとも `preset_ids` に複数のパターンを指定できます。ショート以外はパターンごとに別のジョブとして順に生成され（ショートのパターンは1つだけ）、応答の `job_ids` に全ジョブのIDを返します。1つのジョブで複数プリセットを比較するAPIではありません。

## 編集操作

PATCH `/editplans/{id}` に `{"ops":[...]}` を送ります。[PlanEditor](../src/VideoCreator.Core/Planning/PlanEditor.cs)とAPIの追加制約に従います。

| op | 追加キー |
|---|---|
| replace_text | target（telop ID）、text |
| set_enabled | target、enabled |
| set_type_enabled | type（caption・emphasis・headline・hook・counter・sfx・tsukkomi・opening・speaker・card・closing）、enabled。tsukkomi はツッコミのテロップとカードの両方、card はツッコミ以外の場面転換カード |
| approve / approve_all_tsukkomi | 前者はtarget |
| set_bgm / set_sfx | 前者はtarget（曲ID＝全編この曲 / none / scene＝自動選曲し直し）、後者はenabled |
| set_bgm_cue | target＝場面ID（`bgm1`…）、text＝曲ID / none / auto（自動の選曲に戻す） |
| set_bgm_trim | target＝場面ID、value＝その場面の曲の音量（dB、−12〜+6） |
| set_bgm_level | type＝`ld`（話している間の声−BGM、10〜30 LU）/ `gap`（声のない所のBGM、声に対して −30〜0 LU）、value |
| set_insert_enabled | target（insert ID）、enabled |
| replace_card_text | target、text（20文字まで） |
| approve_card / approve_all_cards | 前者はtarget |
| approve_all_review_items | テロップ・カード・速報の未承認をすべて承認 |
| set_telop_time | target（telop ID）、value＝開始秒、value2＝終了秒（本編内、0.3秒以上） |
| set_clip_transition | target（clip ID）、value＝クロスフェード秒（0〜1、0は切り替えのみ） |
| set_chapter_title / set_program_name | 前者はtarget（`agenda:N` / `scene:N` / `series:N`）とtext、後者はtext（30文字まで） |
| set_proper_nouns | text（1行に1語、100件・1件30文字まで） |
| set_sfx_event / delete_sfx_event | target＝効果音の番号（0始まり）。前者はvalue＝音量（dB、−30〜+6） |
| set_shout | target（字幕 ID）、enabled。バラエティ（P1・P3）の字幕をツッコミとして大きな書体にし、始まりに効果音を付ける（オフで外す） |
| approve_ticker / set_ticker_enabled / replace_ticker_text / approve_all_ticker | 速報帯の項目。target、enabled、text |
| set_demo_title / set_demo_step | デモ動画のタイトル／ステップ番号をtargetにした題（30文字まで） |
| adjust | edge=start/end、delta。画面では開始+1＝前の文、終了+1＝後の文 |
| replan | 現在の候補範囲から再計画 |

APIはシリーズの `adjust` / `replan`、P5（ビート同期）の `none` 以外の `set_bgm` を拒否します。Transcript PATCHはキャッシュの単語修正で、すべての既存EditPlanを自動更新するわけではありません。UIはその後replanを要求するため、シリーズでは制約に注意します。

## ローカルAPIの操作例

発話動画と自分のASR設定が使える環境で実行します。料金・外部送信が発生し得ます。実際の素材パスに置き換えます。

```powershell
$base = 'http://127.0.0.1:8765/api'
$headers = @{ 'X-VideoCreator' = '1' }
$p = Invoke-RestMethod "$base/projects" -Method Post -Headers $headers `
  -ContentType 'application/json' -Body '{"name":"初めてのAPI"}'
$a = Invoke-RestMethod "$base/projects/$($p.id)/assets" -Method Post -Headers $headers `
  -ContentType 'application/json' -Body '{"path":"C:\\Videos\\talk.mp4"}'
Invoke-RestMethod "$base/projects/$($p.id)/rights" -Method Post -Headers $headers `
  -ContentType 'application/json' -Body (@{ asset_id=$a.id; confirmed=$true } | ConvertTo-Json)
$j = Invoke-RestMethod "$base/projects/$($p.id)/jobs" -Method Post -Headers $headers `
  -ContentType 'application/json' -Body '{"preset_ids":["P4"],"options":{"scope":"balanced"}}'
Invoke-RestMethod "$base/jobs/$($j.job_id)"
```

`status=ready` 後にcandidatesを取得し、UIで内容を確認します。APIによる承認と一括出力の具体例は既存の[exports.http](../src/VideoCreator.App/exports.http)。進捗は[progress.http](../src/VideoCreator.App/progress.http)、保存先は[projects-dir.http](../src/VideoCreator.App/projects-dir.http)、カードは[scene-cards.http](../src/VideoCreator.App/scene-cards.http)にあります。
