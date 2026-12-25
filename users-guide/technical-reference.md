# Software Engineer向けテクニカルリファレンス

<!-- language-nav -->
[日本語](technical-reference.md) | [English](en/technical-reference.md) | [한국어](ko/technical-reference.md) | [简体中文](zh-CN/technical-reference.md)
<!-- /language-nav -->

[はじめに](../README.md) / [ガイド目次](README.md) / [詳細概要](overview.md) / [エンジニア向け](technical-reference.md)

[アプリREADME](../README.md) / [ガイド目次](README.md) / [クイックスタート](quickstart.md) / [画面説明](screens.md) / [困ったとき](troubleshooting.md) / [設定・API](configuration-api.md) / [検証と保守](verification.md)

対象は現在のC#/.NET 10実装です。これは汎用動画編集ライブラリやマルチユーザーサービスではなく、Windows上の単一ユーザー用ローカルWebアプリです。設計上の要求は[PRD](../docs/PRD.md)、過去の実測は[実装レポート](../docs/IMPLEMENTATION.md)にあります。過去の検証結果を最新条件の合格証拠として流用しないでください。

## 1. コンポーネント構成

![実装コンポーネントとローカル・外部の境界](images/components.svg)

| 層 | 責務・実装の入口 |
|---|---|
| Browser UI | [index.html](../src/VideoCreator.App/wwwroot/index.html)、[app.js](../src/VideoCreator.App/wwwroot/js/app.js)、[app.css](../src/VideoCreator.App/wwwroot/css/app.css)。Vanilla ES modules、Fluent Web Components v3、ハッシュルーティング |
| Hosting / HTTP | [Program.cs](../src/VideoCreator.App/Program.cs)。KestrelはIPv4 loopback、Host検証、独自ヘッダー、例外処理、CSP。認証付きの公開サーバーではない |
| API | [Api.cs](../src/VideoCreator.App/Api.cs)。入力検証、CRUD、承認、一括受付、プレビューと書き出しの入口 |
| Runtime | [Runtime.cs](../src/VideoCreator.App/Runtime.cs)。設定からFFmpeg、Store、Presets、ASR、LLM、音・顔サービスを構成。LLMは実行時変更可 |
| Background work | [JobQueue.cs](../src/VideoCreator.App/JobQueue.cs)。生成と最終書き出しを単一workerで直列処理。SSEのJobEventsと書き出し状態を保持 |
| OS integration | [FolderPicker.cs](../src/VideoCreator.App/FolderPicker.cs)、[ProjectDeletion.cs](../src/VideoCreator.App/ProjectDeletion.cs)、[ProjectsLocation.cs](../src/VideoCreator.App/ProjectsLocation.cs)。フォルダー選択、ごみ箱、移動・回復 |
| Optional work | [SceneCardService.cs](../src/VideoCreator.App/SceneCardService.cs)、[BrandKitWorker.cs](../src/VideoCreator.App/BrandKitWorker.cs)。カード抽出・登録動画の高画質化 |
| Pipeline | [PipelineRunner.cs](../src/VideoCreator.Core/Pipeline/PipelineRunner.cs)。各段の実行、キャッシュ、進捗、描画、QA、成果物 |
| Media / analysis | [MediaProbe](../src/VideoCreator.Core/Media/MediaProbe.cs)、[SignalExtractor](../src/VideoCreator.Core/Signals/SignalExtractor.cs)、[AudioSync](../src/VideoCreator.Core/Audio/AudioSync.cs)、[FaceService](../src/VideoCreator.Core/Faces/FaceService.cs)、[ScreenActivity](../src/VideoCreator.Core/Media/ScreenActivity.cs) |
| ASR / selection | [AzureFastTranscriber](../src/VideoCreator.Core/Asr/AzureFastTranscriber.cs)、[Providers](../src/VideoCreator.Core/Selection/Providers.cs)、[SelectionService](../src/VideoCreator.Core/Selection/SelectionService.cs)、[CandidateValidator](../src/VideoCreator.Core/Selection/CandidateValidator.cs) |
| Planning | [PlanBuilder](../src/VideoCreator.Core/Planning/PlanBuilder.cs)、[Solver](../src/VideoCreator.Core/Planning/Solver.cs)、[Planners](../src/VideoCreator.Core/Planning/Planners.cs)、[ScreenPlanner](../src/VideoCreator.Core/Planning/ScreenPlanner.cs)、[Series](../src/VideoCreator.Core/Planning/Series.cs)、[TelopBuilder](../src/VideoCreator.Core/Planning/TelopBuilder.cs) |
| Rendering / QA | [Renderer](../src/VideoCreator.Core/Rendering/Renderer.cs)、[AssWriter](../src/VideoCreator.Core/Rendering/AssWriter.cs)、[QaEngine](../src/VideoCreator.Core/Qa/QaEngine.cs)、[RenderProvenance](../src/VideoCreator.Core/Rendering/RenderProvenance.cs) |
| Storage / schemas | [Store](../src/VideoCreator.Core/Storage/Store.cs)、[Models](../src/VideoCreator.Core/Models/Models.cs)、[Json](../src/VideoCreator.Core/Json.cs)、[Preset](../src/VideoCreator.Core/Presets/Preset.cs) |

AppとTestsは `net10.0-windows`、Coreは `net10.0`。[Appのcsproj](../src/VideoCreator.App/VideoCreator.App.csproj)はWindows Formsを使います。Coreの[csproj](../src/VideoCreator.Core/VideoCreator.Core.csproj)はDirectMLのONNX Runtime等を参照するため、CoreのTFMだけを見て全機能をクロスプラットフォームと解釈しないでください。

## 2. 生成・書き出しの流れ

![処理と検証のパイプライン](images/pipeline.svg)

1. **取り込み**：存在・形式・尺を確認、SHA-256、プロキシ、解析用音声を作る。複数素材では音声基準・同期・役割を扱う。
2. **書き起こし**：ITranscriberから単語・文・話者・時刻を取得。辞書をフレーズリストとして渡す。キャッシュがあれば再利用。
3. **信号解析**：ショット、100ms音量、無音、イベント。LLMがない場合の選定根拠にもなる。
4. **候補選定**：IHighlightSelectorの結果をコードで検証・補正・重複除去。長尺は分割と信号による絞り込み、必要に応じて再ランキング。結果が得られなければ信号ベースへ。
5. **計画**：Solverからクリップを作り、プリセットに応じたspeech / switch / speed / beat / screen、シリーズ、顔追従、テロップ、音、挿入物、伏せ字を適用。
6. **プレビュー**：編集計画に基づき描画し、段階に応じたQAを保存。最大3件の候補を表示（ショート動画は指定した本数まで）。
7. **編集**：PlanEditor等で計画を更新、履歴保存、計画QA再実行。プレビューは明示更新。計画変更で候補承認の指紋が不一致になる。
8. **最終出力**：計画のハードQAを先に確認。Canvas（縦1080×1920／横1920×1080）で合成、音量調整、最終QA。すべてのハード結果がpassの場合だけ公開用出力を確定し、SRT・ASS・計画・サムネイル・メタデータを作る。

横動画の「人物を中心に寄せる」は既定オフです。[SpeakerFaceAnalysis](../src/VideoCreator.Core/Faces/SpeakerFaceAnalysis.cs)は安定した2人の位置と複数の長い発話の口元の動きをローカルで比較し、十分に一致するときだけ話者と左右を対応付けます。視線や身元は検出せず、動きには誤判定の可能性があります。[PeopleReframe](../src/VideoCreator.Core/Planning/PeopleReframe.cs)は1〜3人の画角と、2人のときの長い発話中の寄りを計画し、3人は寄らずに全員を収めます。根拠不足・4人以上・画面素材・PiPなどでは全員または元の画角を維持します。人物の体や手の届く位置にある、より弱い顔候補（身振りの手の誤検出）は人数に数えません。ただし、顔と重ならない同じくらいの大きさの隣の顔は、どれだけ近くても別の人物として残します。短いカットや根拠が足りないカットは、全員の顔が収まる場合に限り前後のカットの画角を引き継ぎます。0.8秒の滑らかな遷移と画質に基づく拡大上限を用い、[TelopLayout](../src/VideoCreator.Core/Rendering/TelopLayout.cs)は変更後の画角に顔を投影します。設定は新しい生成にのみ反映され、映り方と話者の対応はプレビューで確認してください。

**設計上の境界**：AIは区間・文案を提案します。Rendererは確定した計画と素材から映像を作ります。LLMのプロンプトだけで品質制約を保証しません。元音声の意味や権利の最終判断は利用者に残します。

## 3. データモデルと永続化

| モデル | 保存・関係 |
|---|---|
| Project | フォルダー、言語、カード設定。Asset / Rights / Jobの親 |
| SourceAsset | 元ファイルの絶対パス、SHA-256、MediaInfo、役割、話者、同期値 |
| Transcript / Word / Sentence | キャッシュJSON。単語IDと時刻は字幕・切り出し・内容照合の根拠 |
| SignalSet | キャッシュJSON。ショット・無音・音量・イベント |
| Job | 生成設定、状態、コスト計算、段階時間、警告、候補ID |
| Candidate | Jobの子。選定区間・理由・スコア・EditPlanとプレビューRenderのID、承認 |
| EditPlan | Projectの子。Canvas、Timeline、Telops、Audio、Inserts、Series、Provenance |
| Render | EditPlanの子。preview / final、実ファイル、Outputs、段階別QA、再現記録 |
| BrandKit / BgmTrack / setting | 共通登録またはプロジェクト用の音、保存先設定 |
| QaRepair / ExportQueue | 自動修復を元に戻すための修復前の計画、再起動後も続ける書き出し待ち |

StoreはSQLiteの `docs(kind,id,parent,json,updated)` を使うJSON document storeです。JSONは共有の `Json.Options` によるsnake_caseと文字列enumです。`updated` は数MBになるJSONの後ろに保存されるため、版や親だけを読む処理は索引 `ix_docs_version(kind,id,updated,parent)` で本文を読まずに済ませ、編集計画の指紋など本文から求める値は `Store.Derived` で版（`updated` と `Generation`）ごとに1回だけ計算します。フォルダーのファイルとDBは別であり、出力JSONだけでプロジェクト全体をインポートするAPIはありません（保存先フォルダーの `.videocreator` に保存した状態からの復元・読み込みは `POST /api/projects/restore`・`/api/projects/import`）。

キャッシュはDataDirの `cache\<素材SHA-256の先頭16文字>`。[PipelineRunner.TranscriptFile](../src/VideoCreator.Core/Pipeline/PipelineRunner.cs)はASRのName・プロジェクトの動画言語・辞書をキーへ含め、言語別に書き起こしを分離します（`ja-JP` は既存キーとの互換のため言語接頭辞なし）。AzureFastTranscriber.Nameは一定であり、言語を含むNameではありません。[Runtime.AsrForLanguage](../src/VideoCreator.App/Runtime.cs)が実際の認識言語をプロバイダーへ渡します。**エンドポイントだけの変更ではキャッシュが無効になるとは限りません。** 信号は `signals.v2.json`（ショット境界・暗転・音量など）で、ほかに顔・画面解析等があります。新プロバイダーや解析アルゴリズムでは、キーの衝突・互換性・無効化方針をテストしてください。

素材の絶対パス変更は[StorePaths](../src/VideoCreator.Core/Storage/StorePaths.cs)による再ルート処理を使います。移動は同一ドライブでrename、別ドライブでcopy・ファイル数/サイズ照合を行い、JSON参照をトランザクションで更新します。これは全ファイル内容の暗号学的照合と同義ではありません。

## 4. 混同してはいけない3つの時間軸

![元動画・本編・完成ファイルの時間軸](images/timelines.svg)

1. **素材／master時間**：単語時刻と元動画の位置。他カメラへの変換は必ず [SourceAsset.CameraTime(masterT, masterId)](../src/VideoCreator.Core/Models/Models.cs)を使います。基準自身は恒等、SyncMapがなければ `masterT + offset + driftPpm × 10^-6 × masterT`、あれば区間ごとの遅れ表を使います。`audio-map` の1/30秒を超える段差は中点で切り替え、小さい変化は補間します。逆変換は [PipPlanner.MasterTime](../src/VideoCreator.Core/Planning/PipPlanner.cs)、一定ずれの区間分割は `SyncJumps` を使い、アフィン式だけを独自実装しないでください。
2. **編集した本編時間**：Timelineの各クリップの長さ `(src_out-src_in)/speed` を積算。Telops、SFX、シリーズチャプターはここで計画。
3. **完成ファイル時間**：本編にOpening／Card／Closingを挿入した後。[InsertMap](../src/VideoCreator.Core/Planning/Packaging.cs)で変換。開始が挿入位置と同時なら挿入の後、終了なら挿入の前。

例：本編2秒で2秒のOpening、本編6秒で1秒のCardを挿入すると、本編6秒開始の字幕は完成9秒開始になります。カードにまたがる字幕は分割して描画し、カード上には出しません。クリップの早送りとカメラ同期を、挿入物の加算で代用してはいけません。

## 5. 承認・QA・再現性の契約

- `CandidateApproval` は承認者・日時・ `EditPlanFingerprint.Of(plan)` のSHA-256を記録。署名や利用者認証ではありません。
- 一括受付は全候補の所属・承認・指紋・処理中・計画QAを先に検証。どれか不可なら開始しません。受付後のキューでは承認済みスナップショットを使います。
- 確認画面の直接render APIも候補承認が必須です。[Api.cs](../src/VideoCreator.App/Api.cs)は未承認（409 `E-NOT-APPROVED`）、承認時のPlanHash不一致（`E-PLAN-STALE`）、画像デプロイの設定不備（422 `E-IMAGE-CONFIG`）、計画ハードQA不合格（422 `E-QA-HARDFAIL`）、処理中（409 `E-EXPORT-BUSY`）の順で検証します。一括も同じ順です。QA結果の確認記録は候補やAIテロップの承認の代わりにはなりません。
- 一括の「事前受付が全件かゼロ」と、実行開始後に「全ファイルが一括成功・失敗する」は別です。実行中の個別失敗は各候補に表示します。
- QAの `Stage`、`PlanHash`、`not_run` を保持し、古い結果やプレビューを最終合格として再利用しません。
- `Render.Reproducibility` は計画・FFmpeg・buildconf・フォント・プリセット・素材のハッシュ、テキストライブラリ情報、encoder threads等。比較対象は**デコード済みフレーム**で、コンテナーのバイト一致だけではありません。
- 再現性の前提は素材・計画・ツール・フォント・環境をそろえること。LLMをもう一度呼んで同じ候補になる保証ではありません。

## 6. カスタマイズの入口と検証

### 安全な変更の進め方

1. 利用者は日常の編集を[画面の設定](screens.md)で行い、ソースやプリセットの変更は担当エンジニアへ依頼します。変更する目的と受け入れ条件（字幕の読みやすさ、許される尺など）を先に決めます。
2. エンジニアは作業ブランチを作り、アプリ停止後にDB・設定・プロジェクトを[バックアップ](troubleshooting.md#保存とバックアップ)します。本番の保存先では試さず、権利を確認した短い検証動画と別のDataDir／ProjectsDirを使います。
3. まず[設定・API](configuration-api.md)の起動設定やプリセットで対応できるか確認します。下表の入口で小さく変更し、変更前の値とファイルを残します。キー・トークン・社内動画・書き起こしをGitへ入れません。
4. 下表の対応テストを実行し、同じ素材の変更前後でプレビューと最終MP4、SRTの時刻、音量・QA・承認の再要求を確認します。UIならキーボード操作と4言語も確認します。クラウドを使うテストは送信先・費用を別途承認してから実施します。
5. 担当者のレビュー後、設定の差分・アプリのバージョン・再起動要否を利用者へ引き継ぎます。戻すときはアプリを停止し、以前のコード／設定へ戻します。保存形式を変えた場合は旧版が新データを読めると仮定せず、検証済みバックアップから復元します。

ビルド・テストは次節、配布物の作成・バージョン管理・リリース・セキュリティの詳細は[詳細概要](overview.md)へ。利用者向けの手順へ戻る場合は[クイックスタート](quickstart.md)を使ってください。

| 変更したいもの | 変更箇所・守る条件 | 対応テスト |
|---|---|---|
| 尺・テンポ・音・装飾の初期値 | [presets](../presets)、PresetStore.Validate。`P数字`のID、semver、読み込みは起動時なので再起動 | [PlanningTests](../tests/VideoCreator.Tests/PlanningTests.cs)、[VarietyTests](../tests/VideoCreator.Tests/VarietyTests.cs) |
| 文字サイズ・縁・改行 | AssWriterのMetrics/Band/CaptionLineChars、JapaneseText、TelopBuilderを共通利用。描画・自動縮小・QAで別の表を作らない | [CaptionLayoutTests](../tests/VideoCreator.Tests/CaptionLayoutTests.cs)、[JapaneseTextTests](../tests/VideoCreator.Tests/JapaneseTextTests.cs)、[RenderingTests](../tests/VideoCreator.Tests/RenderingTests.cs) |
| 候補の提案方式 | IHighlightSelector、Providers、SelectionPrompt、SelectionService、Runtimeと設定UI。出力検証・再試行・fallback・コスト・送信先をそろえる | [SelectionTests](../tests/VideoCreator.Tests/SelectionTests.cs)、[V12Tests](../tests/VideoCreator.Tests/V12Tests.cs) |
| ASR | ITranscriber、Runtime、設定・送信先、キャッシュキー。単語ID・時刻・話者・文の構造を維持 | [PlanningTests](../tests/VideoCreator.Tests/PlanningTests.cs)、使用素材で時刻と認識精度を別途実測 |
| カメラ・画面編集 | AudioSync、CameraTime、SwitchPlanner、ScreenPlanner。同期はAudioSync.TimelineFilterの時間整合PCMを使う | [MultiSourceTests](../tests/VideoCreator.Tests/MultiSourceTests.cs)、[V11Tests](../tests/VideoCreator.Tests/V11Tests.cs) |
| シリーズ・挿入物 | Series、Packaging、InsertMap。テロップ・SRT・QA・メタデータの時間をすべて合わせる | [SeriesTests](../tests/VideoCreator.Tests/SeriesTests.cs)、[PackagingTests](../tests/VideoCreator.Tests/PackagingTests.cs)、[SceneCardTests](../tests/VideoCreator.Tests/SceneCardTests.cs) |
| 投稿用の文章・チャプター | PostCopy（Planning）。章の時刻はコードが InsertMap で書き出し後の時刻に変換し、AI には書かせない。AI の文は伏せ字済みの書き起こしだけを渡し、PostCopy.Check（長さ・URL・時刻・伏せ字・発話にない語）を通ったものだけ使う。断られた部分は理由を添えて1回だけ作り直す | [PostCopyTests](../tests/VideoCreator.Tests/PostCopyTests.cs) |
| UIの入力部品 | app.js、app.css、Fluent v3。checkbox/switchはfieldのlabel/input slot。esc()とイベント後の状態再描画、キーボード操作を維持 | [E2E](../ui/e2e.mjs)、[v1.1 E2E](../ui/e2e-v11.mjs)、実Edge |
| API・承認・保存 | Api、Models、Store、JobQueue、ProjectsLocation。snake_case、コード付きエラー、編集後の再承認、パス境界 | [ApprovalExportTests](../tests/VideoCreator.Tests/ApprovalExportTests.cs)、[ProjectsLocationTests](../tests/VideoCreator.Tests/ProjectsLocationTests.cs)、[RenderRecordTests](../tests/VideoCreator.Tests/RenderRecordTests.cs) |

プリセットを増やす場合は既存JSONをコピーし、ID・version・nameと必要項目を変更します。同時に [server-resources.js](../src/VideoCreator.App/wwwroot/js/server-resources.js)の `presetDisplays` に4言語の表示メタデータを追加し、追加するボタン・説明の翻訳資源もそろえます。[verify-localization.mjs](../ui/verify-localization.mjs)と[ブラウザー検証](../ui/verify-localization-browser.mjs)で4言語・キーボード操作を確認してから再起動・再生成します。日本語だけの名前・説明で配布しないでください。新plannerを追加する場合はPlanBuilderやPresetStoreの許可リストまで変更します。JSONに名前を足すだけでは処理は増えません。

Canvasは縦1080×1920と横1920×1080の2種類で、生成オプション `orientation`（`auto` / `portrait` / `landscape`）で選びます。ほかの解像度・縦横比を追加する場合は、描画・書き出しUI・QAの一貫した変更と検証が必要です。公開ネットワーク化も、単にListenを変えるのではなく認証、権限、CSRF、ファイルアクセス、ジョブ分離の設計を別途行ってください。

FFmpeg呼び出しは引数配列で行います。生フレームをpipeで渡す子プロセスでは `-nostdin` を維持してください。コマンド文字列をシェル経由で連結する拡張は避けます。ASS制御文字やユーザー／LLM文字列のエスケープも維持します。

## 7. ビルドとテスト

リポジトリ直下から実行します。既に依存ツールがある場合は再取得は不要です。

```powershell
pwsh scripts\get-tools.ps1
dotnet build src\VideoCreator.App\VideoCreator.App.csproj -c Release
dotnet test --project tests\VideoCreator.Tests
```

[global.json](../global.json)はMicrosoft.Testing.Platform runnerを指定します。テスト数は変わるため固定値を受け入れ基準にしません。UIバンドルを変更する場合は[ui/package.json](../ui/package.json)の `npm run build`、E2Eは起動済みアプリに対し `node e2e.mjs <動画> <URL>` を使います。E2Eは外部サービスの利用・課金と既存スクリーンショットの更新を伴うので、隔離した保存先を指定してください。

今回の資料作成で実行した検証は[検証と保守](verification.md)に分けて記録しています。

## 8. 音声の事前チェックと自動修復

素材の音声が壊れていることがあります（ワイヤレスマイクの通信断のあとに起きる周期的な歪み、振幅の頭打ち、無音の欠落）。2本のマイクを左右のチャンネルに1本ずつ録った2人の録音では、片方のマイクの電源や設定の誤りで、一方の声だけがとても小さくなることもあります。取り込み時に判定し、生成の最初に自動で直します。編集設定の「音声のクリア化」をオンにしたプロジェクトでは、続けて声以外の雑音や部屋の響きも取り除きます。

| 部品 | 場所 | 役割 |
|---|---|---|
| 判定 | `VideoCreator.Core/Audio/AudioHealth.cs` | 音声を1回デコードして判定します。周期的な歪みは「32サンプルの各位置の2階差分の大きさ」の偏り、頭打ちは満幅の連続、音切れは完全な0の連続で見つけます。2チャンネルでは左右の声の大きさの差も測ります。結果は `audio-health.v2.json` にキャッシュします |
| 左右の音量 | `VideoCreator.Core/Audio/ChannelBalance.cs` | 100 Hz〜4 kHz に絞った100ミリ秒ごとの音量から、各チャンネルの背景音（下位10%）と、どちらかが話している間の声の大きさ（上位5%）を求めます。声の差が 6 dB 以上なら、小さい方を1つの固定ゲイン（最大 30 dB）で大きい方にそろえます。時間とともに変わるゲインは、話す量の多い人に引っ張られ、音量が揺れるため使いません。小さい方に使える声がない（背景音より 10 dB 以上大きくない）場合は大きい方の音を左右に使い、2秒以上完全な無音の区間はその間だけもう片方の音を使います。上げたマイクにはもう1人の声も遅れて入り、こだまのように聞こえるため、10ミリ秒ごとに声の大きい方は変えず、もう片方を差に応じて最大 10 dB 下げます。この処理は、話し始めの前に戻し、ゆっくり下げます。上げた結果 −1 dBFS を超えるまれなピークは、その前後だけを下げます。すべてこの PC 上で処理します |
| 修復 | `audio-repair/vcrepair`（Python） | 音切れの範囲の測定（完全な0の前後で、周りの音より10 dB以上小さい部分まで含めます）、壊れた位置と短い音切れの補間、長い音切れの穴埋め（もう片方のマイクの同じ声、または前後の声の続きと周りの音）、Sidon（東京大学、MIT）、時間ずれの補正、修復後の確認（落ち込みが残れば埋め直します）の順に処理します。時間ずれの補正には python-soxr を使います。PyPI に Windows ARM64 版がないため、ソースからビルドした ARM64 版（`audio-repair/wheels`、`scripts/build-soxr-arm64.ps1` で再作成）を同梱し、導入前に SHA-256 を確認します。周期的な歪みでは同じ話者の健全な音声で小さな補正網を追加学習し、改善が確認できたときだけ使います |
| クリア化 | `audio-repair/vcrepair/clarity.py`（Python） | MossFormer2_SE_48K（ClearerVoice-Studio、Apache-2.0）で、48 kHz のまま声以外の音と残響を取り除きます。4秒の窓を3秒ずつずらして処理し、重なりは sin² で滑らかにつなぎます。取り除きすぎた声の成分を補うため、元の音を −30 dB で重ねます。音域が 7 kHz に届かない録音（電話など）では、Sidon で作り直した音声のうち、元の音域より上だけを足します。10秒ごとに元の音域内を比べ、STOI 0.75 以上・音量差 3 dB 以内の区間だけで使います。最後に 80 Hz のハイパスをかけます。2〜5 kHz（声の明瞭さ）が ANSI S3.5 の標準音声スペクトルより弱いときだけ最大 3 dB 持ち上げ、5〜10 kHz の歯擦音は最大 6 dB 抑えます。すべて線形位相で、映像との時間はずれません。左右が同じ音なら1回だけ処理します |
| 統合 | `PipelineRunner.AudioRepairAsync` | 生成の最初（解析の前）に呼びます。映像はそのまま複製し、修復した音声（FLAC）を載せた作業用コピーを `cache/<sha>/audio-repair-v2/` に作って素材の `Path` を差し替えます（左右の音量もそろえる場合は `audio-repair-v2-balance-v1/`、音量をそろえるだけなら Python を使わずに `audio-balance-v1/`。クリア化も行う場合は末尾に `-clarity-v1` が付き、クリア化だけなら `audio-clarity-v1/`）。クリア化は修復と音量合わせの後に行います。元の `OriginalPath` は残ります。書き起こし・音量・笑いは修復後の音声でやり直します |
| 準備 | `PythonAudioRepairer` | 初回に uv で専用の Python 3.12 と PyTorch を用意します。Windows では CUDA ドライバーと GPU の対応を確認し、x64 は対応する CUDA 12.8 / 12.4 / 11.8 版、ARM64 は対応時にネイティブ CUDA 13.4 版を選びます。ARM64 でネイティブ版に対応しない場合は、対応する x64 GPU 版を互換実行します。利用できる CUDA GPU がなければ CPU 版を使います。GPU・CPU とバージョンごとに環境を分け、配布物の SHA-256 とモデルの実行デバイスを確認します。クリア化の `clearvoice` は依存関係を固定するため `--no-deps` で入れます。クリア化より前に準備した環境は、次の準備で不足分だけを追加します |

- 設定は `VideoCreator:AudioRepair`（`Enabled`、`PythonExe`、`AutoSetup`、`Adapt`、`Device`、`BalanceChannels`）です。`Enabled=false` では警告だけを出します。`BalanceChannels=false` では左右の音量をそろえません（既定は `true`。`Enabled` とは別に効きます）。クリア化はプロジェクトごとの編集設定 `speech_clarity`（既定オフ）で選びます。`Enabled=false` ではクリア化もできず、その旨を警告します。`Device=cpu` は CPU を指定し、`Device=cuda` は CUDA が使えなければエラーにします。`PythonExe` を指定した場合は、その Python の環境を使います。
- Windows ARM64 の CPU は、既定で `env-arm64-cpu`（PyTorch 2.15.0、torchaudio 不要）を使います。準備に失敗すると理由を表示して `env-x64-cpu` の互換実行に切り替えます。`VideoCreator:AudioRepair:Arm64Native=off` で CPU の互換実行を指定できます。ARM64 環境は SHA-256 付きの依存関係ロックを使います。
- Windows x64／ARM64 の NVIDIA CUDA では、音声のクリア化の特徴量・STFT・逆 STFT を GPU 上で計算し、空き VRAM に合わせて窓をまとめます。精度は FP32 です。GPU メモリが不足するとバッチを縮小し、それでも処理できない場合は Sidon を含め音声全体を CPU でやり直します。実際のデバイス、アーキテクチャ、VRAM のピーク、段階別の時間、切り替え理由は処理結果とログに残ります。開始前の目安に初回のダウンロード時間は含みません。
- ソース版で先に準備する場合はアプリを終了して `run.cmd --setup --with-audio-repair --no-start`、または `powershell -File scripts\get-audio-repair.ps1` を実行します。通常は修復が必要になったときに自動準備します。
- 判定はメモリー上で行い、ファイルを書き出しません。13 GB・37分の実録音で約8秒でした。
- 追加学習は Sidon の特徴抽出（w2v-BERT 2.0）の中身を変えません。配布版は重みが固定されているためです。学習するのは、その出力とボコーダーの間の残差ネットワークです。
- CPU での修復は GPU より時間がかかります。画面の概算時間は GPU を使う場合の目安です。Windows ARM64 では失敗途中の `env` を削除する必要はなく、準備が完了した専用環境を次回から再利用します。Windows の長いパス設定を変更せずに専用環境を導入できます。
- 確認した範囲：周期32サンプルの歪みは、Shure MoveMic（MOTIV Video で収録）の1本の録音で確認しました。ほかの原因の歪みは、頭打ちと音切れ以外は検出しません。Windows ARM64 では x64 CPU 環境とネイティブ CUDA 13.4 のモデル準備、実録音の短い区間の GPU 修復・映像との再結合を確認しました（追加学習は無効）。ARM64 での全編修復・追加学習と macOS は未確認です。左右の音量合わせは、片方のマイクの声が約 15 dB 小さい67分の2人録音で確認しました。判定に約16秒、補正に約40秒かかりました。補正後は、話者ごとの声の平均の差が約1 dBになり、上げた側に入るもう1人の声は約4 dB下がりました。大きい方の声は変わらず、ピークを下げた時間は全体の0.2%でした。
- クリア化で確認した範囲：日本語の合成音声に雑音を加えて測りました。換気扇とハム（SNR 5 dB）は SI-SDR 5.0→15.4 dB・ESTOI 0.77→0.93、話し声の雑踏（5 dB）は 5.0→12.4 dB・0.71→0.91、残響（RT60 0.6 秒）は SI-SDR 8.9→10.2 dB でした。雑音のない音声はほとんど変わりません。電話帯域（約 3.9 kHz まで）の音声では、雑音除去だけだと 4〜12 kHz の対数スペクトル距離が 35.3 dB に広がりました（高い音域が消えるため）。帯域を補うと 6.9 dB になり、3区間とも STOI 0.83〜0.85 で採用されました。CPU（Core i7-13800H）では1チャンネルあたり録音の長さの約1.5〜1.9倍かかりました。別の60分の合成音声では、RTX 4060 Laptop での処理は2回目に約4分42秒でした（1チャンネル、帯域補完なし）。帯域補完のある録音はより時間と GPU メモリを要します。実際の収録音声での聴取評価（MOS）は未実施です。
- テストは `AudioHealthTests`（破損判定、左右の音量差、作業用コピー、クリア化の作業用コピーと結果の読み取り、GPU・CPU の選択）と `audio-repair/tests`（デバイス指定、時間補正、クリア化の窓・フィルター・帯域補完の判定）です。
