# 資料の検証と保守

<!-- language-nav -->
[日本語](verification.md) | [English](en/verification.md) | [한국어](ko/verification.md) | [简体中文](zh-CN/verification.md)
<!-- /language-nav -->

[はじめに](../README.md) / [ガイド目次](README.md) / [詳細概要](overview.md) / [エンジニア向け](technical-reference.md)

[アプリREADME](../README.md) / [ガイド目次](README.md) / [技術リファレンス](technical-reference.md) / [制作方針](documentation-brief.md)

## 4言語文書の再配置検証（2026-11-17）

利用者向けの入口を簡潔にし、元READMEの詳細を[詳細概要](overview.md)へ保存しました。翻訳文書・図は `users-guide/en`・`users-guide/ko`・`users-guide/zh-CN` に集約しています。下記はリポジトリ直下で実行します。

```powershell
node scripts\verify-localized-docs.mjs
```

2026-11-17の検証記録は **14原文×4言語＝56 Markdown、35 SVG** が対象です。[verify-localized-docs.mjs](../scripts/verify-localized-docs.mjs)は、未追跡の新規文書も含むファイル一覧、翻訳の構造・要件ID、ローカルリンク・アンカー、同一文書への4言語切り替えを検証し、実際の件数を出力します。すべてのSVG（画面・模式図）の構文・埋め込みPNG・タイトルと説明の有無・文字のはみ出しは、同梱の[validate.mjs](tools/validate.mjs)で検証します（翻訳文書の検査も同時に行います）。

```powershell
node users-guide\tools\validate.mjs
```

同時に行ったUI側の別検証では、835翻訳資源×4言語、LocalizationTests 29件、4言語の実ブラウザー操作（P1〜P11、P11シーン、共有BGM、ファイル選択とキーボード操作）が合格しました。アプリ内表示とOS・ブラウザー標準の選択画面の言語は別です。新しいクラウド要求は行っていません。文書検証だけでSpeech認識精度や最終動画品質を再実測したという意味ではありません。

## 一次資料と検証範囲

このガイドは、2026-12-05の作業ツリーのアプリを実際に起動して操作し、実装・設定・テストと照合して更新しました。特定のリリースタグに対する仕様保証ではありません。画面の文言・初期値・表示条件は [app.js](../src/VideoCreator.App/wwwroot/js/app.js) と表示中の画面を、処理の可否は実際の実行結果を優先しました。

| 説明対象 | 確認方法 |
|---|---|
| 起動・準備 | [run.cmd](../run.cmd)、[setup.ps1](../scripts/setup.ps1)、[AppOptions](../src/VideoCreator.App/AppOptions.cs) |
| 画面・入力・操作 | [app.js](../src/VideoCreator.App/wwwroot/js/app.js)と実ブラウザー |
| API・承認・処理条件 | [Api.cs](../src/VideoCreator.App/Api.cs)、[JobQueue](../src/VideoCreator.App/JobQueue.cs)、既存[HTTP例](../src/VideoCreator.App/exports.http) |
| モデル・処理・出力 | [Models](../src/VideoCreator.Core/Models/Models.cs)、[PipelineRunner](../src/VideoCreator.Core/Pipeline/PipelineRunner.cs)、Renderer、QaEngine |
| Azureの前提 | Microsoft Learnの[Fast Transcription](https://learn.microsoft.com/en-us/azure/ai-services/speech-service/fast-transcription-create)と、実装内の接続・認証コード |
| 画面SVG | 実アプリをEdgeで操作して撮影し、PNGと番号付きの赤枠をSVGに収める（[capture.mjs](tools/capture.mjs)）。模式図とは区別 |
| 説明・図の整合性 | ローカルリンク・見出しアンカー・XML・画像埋め込み・文字領域・ブラウザー描画の機械検証 |

### 今回の実行確認

- 起動中のアプリの出力をロックしないよう、**独立したartifacts出力先**にReleaseビルド（警告0、エラー0）。
- 4つの表示言語（日本語・英語・韓国語・簡体字中国語）それぞれについて、空の専用ディレクトリに[seed.cs](tools/seed.cs)で合成素材を作り、専用DataDir・ProjectsDir・ポート・LLM不使用で起動して[capture.mjs](tools/capture.mjs)を実行。4言語とも合格。
- 各言語で、実UIの権利確認→P4の候補生成→確認画面→最終書き出しまでを操作し、最終QAのハード項目がすべて合格であることを確認。
- `mp4` / `srt` / `ass` / `editplan` / `metadata` / `thumb1` / `thumb2` / `thumb3` の8キーを対応APIで取得できることを確認。
- **AI に接続しないままシリーズをオンにして生成すると、章の見出しを作れず `E-TELOP-SUMMARY` で止まる**ことを4言語で確認。このため、シリーズには AI の接続が必要であると各文書に明記しました（以前の記録にあった「LLMなしでシリーズ候補を生成」は現在の動作では再現しません）。
- ブラウザーのページエラーが0件であることを確認。
- 画面の文言と文書を照合し、ずれを修正（例：「今日のテーマ」「シーンの説明」の設定場所、プロジェクトを開いたときの再開位置、パターンの複数選択、ショート動画の欄、書き出し完了画面の構成、候補画面の「ほかの候補を出す」）。アプリ内ヘルプの「シーンの説明」がオープニング・クロージングにも表示すると読める記述だったため、実装（表示しない）に合わせてヘルプ文を修正。

**今回実行していないこと**：実Azure/Copilotへの素材送信、AI接続時のシリーズ生成と候補の内容、実発話の認識精度試験、全パターンの生成、すべてのOSダイアログ・保存先移動・削除の操作、SNSへの投稿、第三者の初心者によるユーザビリティ評価。これらの機能説明はソースと既存テストを根拠とし、今回の実行済み結果とは区別します。

音量等のQAが通る合成データを使ったことは、本物の音声との内容一致を検証した証拠ではありません。実利用では、自分の許諾済み素材で最初の1本を確認してください。

## 書き出し成果物UIの回帰確認（2026-11-11追加）

- [ExportArtifactTests](../tests/VideoCreator.Tests/ExportArtifactTests.cs)：成果物の絶対パス・欠損・形式、保存済み投稿文、テキストの65,536文字制限、全文取得、動画Range応答、編集後の失効を実APIで確認。
- [verify-export-artifacts.mjs](../ui/verify-export-artifacts.mjs)：Edgeで実際の合成H.264動画の再生・シーク、動画ごとのパスとコピー対象、保存時の元ファイル名、投稿文の読み取り専用表示、画像・テキストのプレビュー、完了後の自動表示、失敗表示・再試行、狭い画面、画面遷移の競合を確認。APIはfixtureで、クリップボードもユーザーの内容を上書きしないテスト用実装。エクスプローラーの実起動やSNS投稿は行わない。
- [verify-multi-export.mjs](../ui/verify-multi-export.mjs)：既存の承認・一括書き出しフローの回帰確認。

隔離したアプリを起動し、health応答を確認した後に実行します（URLは起動したポートに合わせます）。

```powershell
dotnet test --project tests\VideoCreator.Tests --filter-class VideoCreator.Tests.ExportArtifactTests VideoCreator.Tests.ApprovalExportTests VideoCreator.Tests.PostCopyTests
node ui\verify-export-artifacts.mjs http://127.0.0.1:18788
node ui\verify-multi-export.mjs http://127.0.0.1:18788
```

## スクリーンショットの再作成

[users-guide/tools](tools) の3つのスクリプトで、ガイドの画面図をいつでも作り直せます。図の番号と[画面説明](screens.md)の表は対応しているため、UIを変えたら図と表を一緒に更新します。

| スクリプト | 役割 |
|---|---|
| [seed.cs](tools/seed.cs) | 空のディレクトリに260秒の合成動画（テストパターン＋正弦波）、プロジェクト「guide-demo」、書き起こしキャッシュを作る |
| [capture.mjs](tools/capture.mjs) | 専用インスタンスで生成し、1本目の先行プレビューが出たら残りの生成中に撮影して「確認・修正」へ進む。赤枠・番号付きSVGを出力。最終QA・8つの出力キー・AIなしのシリーズ停止を検証し、最後に `PASS` を表示 |
| [validate.mjs](tools/validate.mjs) | SVGの構文・埋め込みPNG・タイトルと説明・外部参照とスクリプトの禁止・文字のはみ出し・Edgeでの描画、翻訳文書の構造を検査 |

### 1. 前提

.NET SDK 10、FFmpeg・フォント・モデル、Node.js、OSにインストールされたMicrosoft Edgeを使います。アプリ利用者はNode.js不要ですが、**画面を再作成する開発者には必要**です。Playwrightは[ui/package.json](../ui/package.json)の既存依存を利用します。依存がない場合は `ui` で `npm ci` を実行します。ブラウザーの追加ダウンロードは不要です。

コマンドはリポジトリ直下のPowerShellで実行します。例のパスは自分の作業用パスに変更してください。

### 2. 隔離fixtureを準備

[seed.cs](tools/seed.cs) は既存データのあるフォルダーを拒否します。言語ごとに新しい空のディレクトリを使ってください（撮影中に候補・書き出しを作るため、同じデータを使い回すと画面が変わります）。

```powershell
dotnet run --file users-guide\tools\seed.cs -- C:\Temp\VideoCreatorGuideCapture
```

作られるのは260秒のテストパターン動画と正弦波、プロジェクト／素材のDB記録、[talk_transcript.json](../tests/VideoCreator.Tests/Fixtures/talk_transcript.json)を130秒ずらして2回並べた書き起こしキャッシュです。字幕は**この正弦波を認識した結果ではありません**。初回の130秒fixtureは無音カット後に2本分の最小尺を満たさなかったため、延長しました。

ASRキャッシュの方式・辞書・ASR Nameが変わったら、seed.csのキャッシュキーも合わせて更新してください。検証用エンドポイントを実利用に転用しないでください。

### 3. 専用ポートで起動

まず、起動中のアプリの出力と競合しないよう、リポジトリ内の独立した出力先にビルドします（FFmpeg・フォントはリポジトリの `tools` から見つけるため、出力先はリポジトリの中にします）。

```powershell
dotnet build src\VideoCreator.App -c Release --artifacts-path .tmp-guide\build
```

次に、新しいPowerShellで次を実行します。起動中のアプリや本物のプロジェクトのDataDirは指定しません。追加のDictionary環境変数など、実利用の上書き設定が残っていないターミナルを使います。ビルド出力から直接起動するため、静的ファイル（wwwroot）を解決できるよう `ASPNETCORE_ENVIRONMENT=Development` も指定します。設定画面の撮影で `appsettings.json` の接続設定を読み込むため、`src\VideoCreator.App` に移動してから起動します（リポジトリ直下から起動すると読み込まれず、設定画面の撮影が失敗します）。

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

portが使用中なら別portを指定し、以後のURLもそろえます。LLMは無効、ASRはfixtureキャッシュを読みます。万一キャッシュが一致しない場合も外部サービスではなくloopbackの未使用ポートへの失敗になる構成です。

### 4. 取得して検証

起動したら、別のターミナルで言語を指定して撮影します。日本語は `users-guide/images`、ほかの言語は `users-guide/<言語>/images` に出力されます。1言語あたり数分かかります。

```powershell
node users-guide\tools\capture.mjs http://127.0.0.1:18765 --lang ja
node users-guide\tools\validate.mjs
node scripts\verify-localized-docs.mjs
git diff --check -- README.md users-guide
```

capture.mjs はループバックのURL以外を拒否し、作業PCのパスと承認者のアカウント名を灰色で隠します。最後に `PASS (ja): …` が表示されれば成功です。言語を変えるときは、アプリを止めてから新しい空のディレクトリで seed からやり直します。撮影後は起動用ターミナルでCtrl+Cを押し（Windows版は通知領域に常駐するため、止まらない場合は通知領域のVideoCreatorアイコンを右クリックして「終了」）、専用ディレクトリとビルド出力を削除してください。

## 更新時のチェックリスト

1. UIラベル・初期値・表示条件が変わったら[画面説明](screens.md)とキャプチャを更新する。
2. 設定・API record・エラー・状態が変わったら[設定・API](configuration-api.md)と操作例を更新する。
3. 出力キー・QA・キャッシュ・時間軸が変わったら[技術資料](technical-reference.md)とseed/captureを更新する。
4. 初回の権限・料金・送信先が変わったら[クイックスタート](quickstart.md)と[README](../README.md)を更新する。
5. SVGを機械検証し、主要図を目視して読めるか確認する。リンク検証は外部URLの可用性や説明の真偽までは証明しない。
6. 開発者以外の初回利用者に、ガイドだけで1本を書き出してもらい、迷った欄と失敗条件を記録する。今回この第三者評価は未実施。
