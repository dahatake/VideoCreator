# VideoCreator 实现与验证报告

<!-- language-nav -->
[日本語](../../../docs/IMPLEMENTATION.md) | [English](../../en/docs/IMPLEMENTATION.md) | [한국어](../../ko/docs/IMPLEMENTATION.md) | [简体中文](IMPLEMENTATION.md)
<!-- /language-nav -->

[开始使用](../start.md) / [指南目录](../README.md) / [详细概览](../overview.md) / [工程师参考](../technical-reference.md)



- 对象：[PRD.md](PRD.md)，VC-PRD-001 v1.2.3；以前结果和本次再验证分别说明。
- 日期：2026-11-07；再验证2026-11-08；AT-13～15为2026-11-09。
- 实现：C#/.NET 10（ASP.NET Core Minimal API、本地Web应用）＋Fluent 2 Web Components v3。
- 环境：Windows 11 ARM64、FFmpeg N-128532（BtbN win-arm64 GPL）、Azure Japan East。

## 1. 实施方法

### 用于 Viva Engage 的 AI 图像

在“[设置]”界面的 Microsoft Foundry 中，选择或输入图像模型（GPT Image / FLUX-1.1-pro 等 OpenAI 兼容 Images API）的部署名称，也可以从 Azure Resource Manager 找到的部署中选择。Foundry 连接同时支持 Entra ID 和 API 密钥。在“1 编辑设置”界面“3. 编辑设置”的“Viva Engage AI 图片”组中，只需用开关选择生成／不生成。默认为“不生成”，设置保存在项目中。图像是导出产物，因此不是按生成编辑计划的任务的值，而是按**导出时的项目设置**（`PipelineRunner.EngageImageSettings`）判定（生成后再启用也无需重新生成）。即使聊天连接的是 Copilot，图像也使用 Foundry 连接。不使用 LLM 的模式下无法生成。

直接使用导出时生成的 Viva Engage 帖子，并追加“主持人和员工正兴奋地谈论这个话题”的动漫风格、居中构图的指示（这就是指定提示词）。由于 FLUX 等模型只理解英语，会先用已配置的 LLM 把指定提示词改写为英语场景描述（不含品牌名和文字）再发送（没有 LLM 或失败时按指定提示词原样发送）。尺寸先请求 5:1 的 1440×288，若只支持固定尺寸的模型（GPT Image）以 400/422 拒绝，则改为请求 1536×1024。无论哪种，都通过保持纵横比的缩放和居中裁剪生成 **1000×200 px 的 PNG**，并把指定提示词和实际发送的提示词记录到 `.engage-image.json`。不更改视频剪辑的缩略图。

产物为 `<视频名>.engage.png`（`engage_image`），以及记录帖子、发送的提示词、部署名称和尺寸的 `<视频名>.engage-image.json`（`engage_image_prompt`）。可在“成果物”界面的文件列表中预览和保存。重新生成帖子时图像也会重新生成，并产生额外费用（不包含在现有的语音识别、聊天估算中）。只把帖子文本发送到设置的目标，不会把视频或真实人物照片发送给图像模型。连接不完整、模型错误和图像转换失败都会明确显示，不会用替代缩略图当作成功。

验证：`EngageImageTests` 在 HTTP 边界确认请求尺寸（优先 5:1，回退到固定尺寸）、英语化后的发送提示词和指定提示词（帖子＋追加文字），并用真实 FFmpeg 转换合成图像，再用 ffprobe 测得 1000×200。`ProjectGenerationSettingsTests` 确认设置的持久化以及禁用时不生成。真实云端的图像质量和人物构图取决于模型输出，请在生成后的预览中确认。

对于 PRD 的每项功能，先在 `spikes/` 制作小型验证程序，以机器测量确认符合 PRD 阈值，再整合进应用。实现后执行了 67 项单元与集成测试，并使用真实 Microsoft Edge 浏览器和真实 Azure 服务进行端到端验证。`ui/e2e.mjs` 包含九项检查；v1.1 的 `ui/e2e-v11.mjs` 包含二十九项。

| spike | 验证内容 | 结果 | 发现及设计反映 |
|---|---|---|---|
| [01-ingest](../../../spikes/01-ingest.cs) | ffprobe、VFR、旋转、无效文件、CFR 代理。 | 全通过。 | MKV 元数据看不到 VFR，因此改为**通过包时刻差值判定 VFR**。 |
| [02-signals](../../../spikes/02-signals.cs) | scdet 镜头边界、100ms 音量、静音、峰值。 | 全通过，与正解差 ±0.1 秒。 | FFmpeg 标准 scdet 已足够，可替代 PySceneDetect，即 PRD D-4 的替代方案。 |
| [03-render](../../../spikes/03-render.cs) | ASS、模糊背景、推近、音量、确定性、竖屏素材。 | 全通过。 | ① `cropdetect` 会误判通过，改为自行从**原始像素测量文字外接矩形**。② 单遍 loudnorm 为 −17.3 LUFS；两遍 linear 也会默默回退到 dynamic，得到 −15.1。因此导出后实测，再循环修正音频。 |
| [04-asr](../../../spikes/04-asr.cs) | 无密钥 Fast Transcription、单词时刻、说话人分离。 | CER 11.5%，说话人纯度 97～99%，125 秒音频耗时 3.9 秒。 | 主要差异来自数字表记，如“一万→1万”，因此汉数字与阿拉伯数字按相同数值比较。 |
| [05-llm-select](../../../spikes/05-llm-select.cs) | Microsoft Foundry Structured Outputs。 | 四个候选全部项目通过。 | strict 模式不支持 `maxLength`、`minimum`、`maxItems`（Microsoft Learn），因此约束由代码强制执行。 |
| [06-copilot-sdk](../../../spikes/06-copilot-sdk.cs) | GitHub Copilot SDK 与操作系统已安装 CLI。 | 通过。 | 智能体会分两次发送“中间 JSON”和“修正版”，也可能违反时长、区间数限制；因此提取最新完整 JSON，并使用同一验证器。 |
| [07-make-long](../../../spikes/07-make-long.cs) | 由 LLM 台本和 TTS 生成 64 分钟日语测试视频。 | 1,252 行、64 分钟。 | 用于性能与长视频分块验证。 |
| [24-mai-transcribe](../../../spikes/24-mai-transcribe.cs) | 转录 A/B：标准模型与 MAI-Transcribe-2（同一 API 的 `enhancedMode`）。TTS 双说话人的标准答案台本，干净音频与噪声音频（SNR 5 dB） | CER 13.5%→**12.1%**，词时刻误差 p90 0.99 秒→**0.32 秒**，噪声下说话人纯度 85%→**96~100%**，处理 3.9 秒→1.6 秒 | MAI 在所有指标上胜出 → **字幕默认改为 MAI-Transcribe-2**。MAI 以 400 拒绝 `maxSpeakers`，词为单字、长度固定约 80ms → 将词结束时间延长到下一词开始（最多 0.3 秒）（有声区间覆盖率 61%→97%） |

为避免权利问题，本节全部测试素材均由 FFmpeg 测试图与 Azure TTS 音频合成。只有 §2.2 的 AT-10 再验证使用用户指定、明确允许外发的真实视频。§2.3 使用固定转写与 FFmpeg 合成媒体，没有发送给真实 Azure。

## 2. 验收测试（PRD §14.1）

> 此表记录 v1.1 以前条件下的历史结果。修订后 AT-01、AT-03 的判定见 §2.1，AT-10 见 §2.2，AT-13～AT-15 与最新质量门槛判定见 §2.3。PRD v1.2.4 新增的 AT-16、AT-17 见 §17 的“验证”。合成素材或模拟响应的部分验证，不等同于指定语料、真实云服务下的完整验收。

| ID | 结果 | 证据 |
|---|---|---|
| AT-01 | ✅※1 | 64 分钟日语双人视频生成三个 P4 候选，耗时 **193 秒**，目标为 25 分钟内。三条全部通过硬性 QA，均带四轴分数与理由。 |
| AT-02 | ✅ | E2E 导出经 ffprobe 测得 **1080×1920、30.90 秒**，loudnorm 测得 **−14.0 LUFS／−1.5 dBTP**。集成测试为 `Final_render_meets_platform_spec_passes_hard_qa_and_is_deterministic`。 |
| AT-03 | ✅ | 同一编辑计划渲染两次，视频流 SHA-256 相同，见 `Final_render_meets_platform_spec_passes_hard_qa_and_is_deterministic` 和 spike 03。 |
| AT-04 | ✅ | 原先指向句中位置的区间会移到句子边界，并通过 H-06。验证为 `Solver_snaps_mid_sentence_edges_and_never_cuts_words`。 |
| AT-05 | ✅ | 转写中不存在的“500万日元”被 H-07 判为不合格。验证为 `UngroundedClaims_flags_invented_numbers` 和 `Qa_fails_ungrounded_and_unapproved_telops`。 |
| AT-06 | ✅ | 字幕十四字以内，不以助词开头，没有孤立行。见 `Captions_respect_width…`、`Caption_lines_are_balanced_without_orphans`。 |
| AT-07 | ✅ | LLM 连续三次违反 schema 后，回退为信号候选并显示指定消息，见 `Selection_falls_back_to_signals_after_retries`。 |
| AT-08 | ✅ | 真实 API 确认：权利未确认时返回 409 `E-RIGHTS-REQUIRED`。 |
| AT-09 | ✅ | 将文字改成 22 字后，S-02 警告在 39～47ms 内显示。这是 E2E 实测，包含界面往返时间。 |
| AT-10 | ⚠ v1.0 结果，条件变更见右栏 | v1.1 改为“仅本地”时转写也发送 Azure，PRD 1.2 修订条件，修订后真实通信验证见 §2.2。旧结果是在仅本地模式运行 Job 时，每 100ms 监视应用及 FFmpeg 子进程 TCP，外部连接零次；阳性对照 Azure 模式以同样方法检出 `20.191.161.227:443`。 |
| AT-11 | ✅ | 竖屏源素材不添加模糊或黑带，与源素材 PSNR 为 45 dB，见 `Vertical_source_passes_through`。 |
| AT-12 | ✅ | 通过对真实绘制结果的测量判断安全区域，并确认设置成越界布局时确实会判为不合格。验证为 `SafeZone_check_detects_violations`。 |

※1 指定的内部录制对谈 TC-JA-60 并不存在，因此使用 LLM 编写台本、TTS 朗读的 64 分钟合成视频替代。  
※2 上述观测不是数据包捕获，而是对操作系统 TCP 连接表的采样。

### 2.1 PRD 1.2.1 再验证

2026-11-08 重新调查 v1.2 修订时的注意点，完成以下实现与验证。

在 §2.2 遥测修正之前，执行 `dotnet test --project .\tests\VideoCreator.Tests`，**191/191 通过、零跳过，耗时四分四秒**。追加修正后，相关 `PrdVerificationTests` **4/4 通过**，并完成 §2.2 真实生成验证。已有警告 CS8321（V11Tests）、CS8604（V12Tests）仍保留。三个 JavaScript 文件的语法检查及 `git diff --check` 也通过。这些是实现回归验证，不是尚未校正的质量门槛证据。

| 对象 | 结果 | 可复现证据及剩余条件 |
|---|---|---|
| UI 模式名称与发送目标 | 通过。 | 标头、设置页改称“不使用 LLM 模式”。生成按钮之前显示 ASR origin 和 Entra ID 认证发送目标，切换设置时重新显示。[verify-prd.mjs](../../../ui/verify-prd.mjs) 在真实 Edge **12/12 通过**；只有候选响应使用 UI fixture，没有执行云端生成。 |
| FR-TEL-02 延长限制 | 实现边界通过，质量值未校正。 | 最多 0.5 秒，受下一字幕与片段末端限制。[PrdVerificationTests.cs](../../../tests/VideoCreator.Tests/PrdVerificationTests.cs) 以长静音、短片段边界确认：不删正文，仍超速的字幕保留 S-01 警告。没有由日语读者评价可读性、同步感的证据。 |
| AT-01 | 仅部分验证，验收未通过 | [RenderingTests.cs](../../../tests/VideoCreator.Tests/RenderingTests.cs) 使用真实 FFmpeg，确认预览的 H-02～H-04 为 `stage=final,status=not_run`，已执行的计划 QA 带 `stage=plan,plan_hash`。Edge 也确认未执行项不显示为成功色。H-11 已在 §2.3 实现验证，但使用 TC-JA-60 真实对谈的 AT-01 整体仍未通过，按照用户要求保持未完成。 |
| AT-03 / NFR-REL-04 | 合成候选在当前环境通过 | 同一候选两次正式渲染的 `ffmpeg -map 0:v -f framemd5 -` 全部解码帧相同，七项复现条件值也相同。`Final_export_creates_exactly_one_render_record` 检查 SQLite 保存后的 `reproducibility` 和 `plan_hash`。文件路径使用 `{path,sha256}` 数组，以免 JSON 字典键转换破坏路径。 |
| AT-10 | 当前构成通过，见 §2.2。 | 除此前模拟验证外，使用授权真实视频，两模式都完成 P4 生成。不使用 LLM 时 ASR POST 一次、LLM POST 零次；普通模式 ASR POST 一次、LLM POST 七次。也确认生成前目标显示及代理绕过观测。范围、原始记录、限制见该节。 |
| AT-13～AT-15 | 通过，见 §2.3。 | 确认指定反例、真实 FFmpeg 的十秒拒绝和二十七秒单候选生成、真实 API／正式 QA 后的失效与渲染竞争。真实 Edge UI 另以响应 fixture 验证，不是质量门槛实测。 |
| 初始目标 95%／90%／CER +0.5 个百分点 | 未验证。 | 缺指定语料的 Job 日志、首次候选 QA、十素材人工正解，不以合成视频或单测通过率替代。定义、校正步骤和保留素材再评价条件见 [PRD](PRD.md) §15.6。 |

[RenderProvenance.cs](../../../src/VideoCreator.Core/Rendering/RenderProvenance.cs) 实现复现条件记录。当前字幕运行时公开 libass API／source、FriBidi／HarfBuzz 标识，但不公开 FreeType 版本。因此不记录猜测版本，而用静态链接 FFmpeg 可执行文件的 SHA-256 固定内置库。NFR-REL-04 已明确说明区别。

旧预览残留的“540×960 因而 H-02 通过”等结果，启动时迁移为正式检查 `not_run`。迁移是幂等的，不改写正式结果或未知 `plan_hash`。

重跑PowerShell：

```powershell
dotnet test --project .\tests\VideoCreator.Tests
node --check .\src\VideoCreator.App\wwwroot\js\app.js
node --check .\ui\e2e.mjs
node --check .\ui\verify-prd.mjs
```

UI 验证在独立 PowerShell 中用下列配置启动，避免混入普通数据，再从另一终端执行。`example.invalid` 只供显示、禁止 LLM 的检查，并非真实云端目标：

```powershell
$env:VideoCreator__DataDir = Join-Path $env:TEMP 'vc-prd-ui-data'
$env:VideoCreator__ProjectsDir = Join-Path $env:TEMP 'vc-prd-ui-projects'
$env:VideoCreator__OpenBrowser = 'false'
$env:VideoCreator__Port = '18765'
$env:VideoCreator__LocalOnly = 'true'
$env:VideoCreator__Asr__Endpoint = 'https://speech.example.invalid/'
dotnet run --project .\src\VideoCreator.App --no-build --no-launch-profile
# 另一终端执行；结束后 Ctrl+C 停止上述验证服务器。
node .\ui\verify-prd.mjs http://127.0.0.1:18765
```

**发布判定未通过**。AT-10、AT-13～AT-15 验证已完成，但指定素材 AT-01、人工评价和质量门槛证据尚未齐备，不能把整个 PRD 或 M2／M3 视为完成。AT-01 按用户指示保留。没有覆盖其他用途的修改，也没有提交。

### 2.2 AT-10 真实通信验证

2026-11-08 取得用户明确外发许可，以指定 MOV 全片完成两模式的 **P4 生成**。在本次 Azure CLI 认证构成下，**AT-10 通过**。

- 输入为 `20260615_024326000_iOS.MOV`，1081.42 秒，约十八分一秒，6,494,572,403 bytes，3840×2160 HEVC／AAC 48kHz 双声道。
- 输入 SHA-256 为 `fe9c763fdf6fe7be4f368bfba926a1f3f2407ceaf044ec7d055e0869e65c1a9f`，两项目注册结果一致。
- 按模式隔离项目、数据和 ASR 缓存。只复用本地生成的 `proxy.mp4`、`audio16k.flac`，不复制转写，两模式分别新调用 ASR。每次音频 multipart POST 为 36,502,012 bytes。
- 条件为 P4、balanced，无 BGM、SFX、吐槽、片头或片尾。仅普通模式使用 `gpt-chat-latest`。正式导出不在本次范围内。

| 记录 | 不使用LLM | 普通模式阳性对照 |
|---|---|---|
| Job | job_79d02f446d | job_9c43b77c99 |
| 开始→ready UTC | 15:06:47→15:13:35 | 15:09:24→15:24:53 |
| 候选预览 | 三条全生成、信号 | 三条全生成、LLM |
| ASR POST | 一、200 | 一、200 |
| LLM POST | **零** | **七，全200** |
| 非许可目标尝试／遮断／代理错 | 零 | 零 |
| 应用子进程直接外部TCP观测 | 零 | 零 |
| .NET socket ConnectStart | 一，专用代理 | 八，全专用代理 |
| 生成前显示 | 真实Edge与配置JSON | 真实Edge与配置JSON |

**观测及失败处理**

ASR 与 LLM 使用同一 Azure 主机，不能只依 IP 或主机名区分。为每个模式设置独立回环 HTTPS 代理，临时终止 TLS，以区别 `POST /speechtotext/transcriptions:transcribe` 和 `POST /openai/v1/chat/completions`。只记录时刻、目标、方法、排除查询的路径、响应状态和字节数；代理日志不存认证头、音频、转写或 LLM 响应正文。维持上游 TLS 证书验证，没有发送视频帧。

首次不使用 LLM 运行时，Azure CLI 认证子进程尝试连接 `dc.services.visualstudio.com` 发送遥测。即使被代理阻止，该次仍记录为 **AT-10 不合格**，不作为通过证据。[Runtime.cs](../../../src/VideoCreator.App/Runtime.cs) 在应用自身进程环境设置 `AZURE_CORE_COLLECT_TELEMETRY=false`，由认证子进程继承；没有修改用户全局 Azure CLI 设置。相关四项测试通过后，重跑两模式得到上表结果。

除代理记录外，同时监视 .NET socket 连接事件和应用／后代进程 IPv4、IPv6 TCP 表，确认检出 FFmpeg 并持续到应用结束。不使用 LLM 的 TCP 样本数为 11,439，普通模式 27,172。配置间隔 20ms，但实际最大间隔分别为 484ms、500ms。**仅凭采样不能否定全部短时原生连接**。这不等于全操作系统通信抓包，也不证明所有认证路径，以代理和 .NET 事件为主要证据。本次认证使用 Azure CLI 缓存 token，记录中没有 Entra ID HTTP 请求。

原始记录保留于该验证会话的 `files\at10`：`at10-summary.json` 保存判定、Job ID、输入哈希、观测条件及原始记录 SHA-256；`validate-evidence.py` 保存机械判定；按模式的 JSONL 保存通信、socket 原始记录；`preflight.json` 和画面保存生成前显示；`result.json` 保存生成完成结果。首次遥测失败记录也保留。没有将私有素材、转写、画面复制到仓库。验证应用、监控、代理均已停止，并确认删除临时 CurrentUser Root 证书及私钥文件。

这只是**一个素材、P4、本次 Azure CLI 认证路径**的 AT-10 证据。十八分钟视频不能替代 TC-JA-60 指定真实对谈或十素材人工正解，没有改变 AT-01、H-11、AT-13～AT-15、质量门槛的判定。

### 2.3 AT-13～AT-15 实现与验证

2026-11-09实现指定反例、错误文字、候选数、失效响应，三项通过。AT01按要求未完。质量必需证据未取得，不能报告整体至质量门槛完成。

| 对象 | 结果与原证据 |
|---|---|
| AT-13 | [AcceptanceGroundingTests.cs](../../../tests/VideoCreator.Tests/AcceptanceGroundingTests.cs) 的四个固定反例确认：A/B 公司金额混淆、P7 说话人误归属、仅存在于词典的产品名被 H-11 拒绝；“没卖出”变成“卖出”由 S-09 警告。同时确认 H-07 会漏过这些对应不一致。还验证正确金额和说话人、全角与汉数字、正负号和小数、词 ID 不连续／顺序错误／区间外，以及吐槽不适用的情形。 |
| AT-14 | [AcceptanceGenerationTests.cs](../../../tests/VideoCreator.Tests/AcceptanceGenerationTests.cs)真FFmpeg10/27秒＋固定ASR，10秒ASR前拒，27秒仅一真实预览记原因；[ApprovalExportTests.cs](../../../tests/VideoCreator.Tests/ApprovalExportTests.cs)API422 E-SOL-INFEASIBLE、“素材短于P4下限25秒”，不新增Job |
| AT-15 | ApprovalExportTests真实Kestrel/FFmpeg正式全硬QA及取得后改金额，hash变、批准QA结果失效、H11 fail，单批及附产物／视频／开文件夹409；正式中公开编辑拒不改。直接DB竞争E-PLAN-STALE、不存Render、隔离输出 |
| UI | [verify-acceptance.mjs](../../../ui/verify-acceptance.mjs)真Edge11/11：原话人时刻、改词ID、失效、H11禁导、旧预览QA不冒新成功、隐藏失效链接、正确重改批准、批准后导、单候选原因。API是UI fixture，后端另试 |

历史：

- 首相关22/22，零跳。
- 后跨域全回归208/208，零失败跳，2分35。
- 此后补共享ASR另项目失效及重导最新有效，最新ApprovalExportTests7/7，零失败跳，1分20；208为此前结果。
- JS语法过；CS8321/CS8604未修；UI助手停，18766不监听。

范围兼容：

- [TelopGrounding.cs](../../../src/VideoCreator.Core/Planning/TelopGrounding.cs)共用生成编辑依据：区间连续词、数单位对象连续表达、说话人；数字异体正规化但不同符号小数不混，仅词典无效；自动不一致移除记因。
- 保守词比，不保证所有语义否定专名；未穷识词典外汉字专名。正确改写被拒需贴原话重关联，不用批准绕H11。
- 生成后检真实尺及求解后重叠；预告正文重叠按集合，不用相同素材灌候选。
- [Store.Atomic](../../../src/VideoCreator.Core/Storage/Store.cs) 保护批准、检查、队列预约和最终保存。正式文件及相关产物并排保存在项目文件夹的 `Artifacts/{模式名称}/` 中，模式名称即界面显示名称；删除项目文件夹即同时删除产物。写入位置限于项目文件夹内（NFR-SEC-05）。旧版本导出到工作文件夹（与项目文件夹同级）下 `{模式名称}/` 的视频，启动时由 `PipelineRunner.MoveLegacyExports` 移到各项目的 `Artifacts/{模式名称}/`，并改写渲染记录中的路径（不覆盖；某次导出只要有一个文件无法移动，就还原该导出并在下次启动时重试）。导出加入队列时锁定已保存的输出文件名格式；同名时追加 `_2` 等以防覆盖（FR-EXP-02）。失效产物移入 `rejected`，不分发。
- 不删旧正式，但无当前hash H11 pass需重批QA导；旧预览可警告看，不把旧QA改新证。
- 修转写亦令相关计划hash失效，含同素材hash缓存其他项目；相关正在导出拒。旧仍在不误把新有效标失效。
- 既有的说话人／相机一致性检查和 YouTube 章节检查改为 S-13、S-14，以区别 S-09、S-10。在共享工作期间被另一项工作删除的外部声音事件检测器没有恢复，只移除剩余流水线引用，并保持现有本地笑声检测。

#### 质量门槛判定

许可真实一素材及合成不足必需输入；**率CI和p值未测**。不以零填未知分母、不用测试通过率、不松阈值。

| ID | 当前判定 | 缺少原素材与独立证据 |
|---|---|---|
| QG-01 | 未通过，指定语料未跑 | TC-JA-60/P4/P7、LEC/P6、GAME/P4/P1/P3、COOK/P8/P9、VERT、EDGE及全日志；输出hash/QA、启动／ready／三条目标Job数、未改首次QA。本次安全仅a实现非全量 |
| QG-02 | 未通过，无独立样本 | ≥20授权P4/B1/B2，≥5未制作评者全对原票，次序左右seed刺激hash；素材簇10000bootstrap及混合逻辑敏感；非AI投票同素材重复 |
| QG-03 | 未通过，无参照 | 优先对话HiSum200固定subset/seed，重播前10%参考及P4段，每条1000同尺随机，10000单侧配对排列 |
| QG-04 | 未通过，无人工正解 | 十素材同段ASR字幕，NFKC去空白标点Levenshtein CER，素材10000 seed20261108差95%CI，+0.5百分点未测 |

保留AT01不授权略TC-JA-60或判质量过；无输入不能完成，发布仍未通过。

重跑PowerShell，UI服务器和build不同时，完后停：

```powershell
dotnet test --project .\tests\VideoCreator.Tests
dotnet test --project .\tests\VideoCreator.Tests --filter-class 'VideoCreator.Tests.ApprovalExportTests'
node --check .\src\VideoCreator.App\wwwroot\js\app.js
```

UI独立数据助手，另一终端`node .\ui\verify-acceptance.mjs http://127.0.0.1:18766`：

```powershell
$env:VideoCreator__DataDir = Join-Path $env:TEMP 'vc-acceptance-ui-data'
$env:VideoCreator__ProjectsDir = Join-Path $env:TEMP 'vc-acceptance-ui-projects'
$env:VideoCreator__OpenBrowser = 'false'
$env:VideoCreator__Port = '18766'
$env:VideoCreator__LocalOnly = 'true'
$env:VideoCreator__Asr__Provider = 'none'
$env:VideoCreator__Llm__Provider = 'none'
dotnet run --project .\src\VideoCreator.App --no-build --no-launch-profile
```

## 3. 非功能需求实测

| ID | 目标 | 实测 |
|---|---|---|
| NFR-PERF-01 | 60 分钟素材生成候选，p50 为 15 分钟 | 实测 193 秒：导入 28、转写 54、分析 19、AI 筛选 5、预览 84 秒。 |
| NFR-PERF-02 | 修改模式后两分钟内重新生成 | 实测 112 秒；转写与分析使用缓存，大部分时间用于预览。 |
| NFR-PERF-03 | 30 秒视频在 60 秒内导出 | spike 03 为 11.8 秒；应用中的 57 秒视频耗时 40 秒，包含两遍音量调整与 QA。 |
| NFR-COST-01 | 事前估价 | 64 分钟估 ¥65.6、实 ¥65.1；价格来自 Azure Retail Prices API 的 JPY、japaneast。 |
| NFR-COST-03 | AI 输入不超过全文 50% | 长片实测 46%，输入 token 从 34.2k 减至 18.8k；取舍见 §6。 |
| NFR-REL-02 | 中途恢复 | 重启时按请求顺序（`CreatedAt`）重新投递未完成任务，各阶段产物使用缓存；短视频在生成其复用分析的前一个任务之后运行。导出队列会保存并恢复；中断或失败的导出文件（包括尚未经过最终 QA 的视频）不会留在输出文件夹中（强制结束时在下次启动时删除）。测试：`ProgressTests.Jobs_resumed_after_restart_run_in_the_order_they_were_requested`、`ApprovalExportTests.Export_interrupted_after_the_video_was_encoded_leaves_no_unchecked_file_behind` |
| NFR-REL-04 | 确定性 | 结果见 AT-03。 |
| NFR-SEC-01/05/06 | 回环、路径、注入防护 | 仅监听 127.0.0.1；Host 非本机返回 400；无自定义头 POST 返回 403；限制写入项目内；FFmpeg 使用参数数组，ASS 做转义，均有测试。 |
| NFR-SEC-02 | 无密钥认证 | 使用 DefaultAzureCredential，资源本地认证已禁用。 |
| NFR-MNT-02 | 检查滤镜 | /api/health 报告必需滤镜缺失；当前环境没有缺失。 |

## 4. E2E 真实浏览器与 Azure

[ui/e2e.mjs](../../../ui/e2e.mjs)操作OS真实Edge headless，最后9/9、91秒。

- UX-01：文件选择→权利确认→模式→生成→候选，共五次点击。
- 所有候选四轴原因、预览硬QA通过。
- 正式导出的 H-01～H-09 九项全部通过，并产生 MP4、SRT、编辑计划、ASS、三张缩略图和元数据建议。

历史界面：[项目](../../../docs/screenshots/02-assets-patterns.png)／[进度](../../../docs/screenshots/03-progress.png)／[候选](../../../docs/screenshots/04-candidates.png)／[修改](../../../docs/screenshots/05-review.png)／[导出](../../../docs/screenshots/06-export.png)；为原日语记录，不冒充中文截图。

## 5. E2E 发现并修复的问题

| 发现 | 原因 | 对策防复发 |
|---|---|---|
| 权利文字不显 | Fluent v3 checkbox/switch无label slot | fluent-field label/input |
| 返回开发堆栈 | launchSettings强制Development | 删除并JSON异常处理 |
| 候选三文字越界H05 | 强调含13字整句不换 | 强调≤10，全部安全宽自动缩，回归 |
| 孤立行“…很多”＋“哟” | 贪心换行 | 动态规划均宽，回归 |
| 强调互重 | 近词同行 | 按时序解除，回归 |
| 步骤上下缺 | 含滚动容器grid行最小高0 | 修布局 |

## 6. 需要判断的问题

1. **长视频预筛选（NFR-COST-03）与质量的取舍，v1.1已可在应用内选择**。项目页“生成设置”可选节省／标准／全文，当场看到各项发送给AI的量与预计费用。64分素材`spikes/media/long.mp4`使用真实Azure实测如下；ASR已缓存，所以耗时从AI筛选开始。

   | 项目 | 发给AI的量 | 输入token | 实际费用 | 最高分 | 时间 |
   |---|---|---|---|---|---|
   | 节省 | 约31%，二区间 | 12010 | ¥62.72 | 9.06 | 66秒 |
   | 标准默认 | 约46%，三区间 | 18710 | ¥63.97 | 8.52 | 85秒 |
   | 全文 | 100% | 34224 | ¥65.09 | 9.40 | 103秒 |

   大部分费用来自转写，每小时¥57，所以每小时仅差约¥2～3。合成语音音量变化小，真实视频的预筛命中情况会不同。希望减少遗漏时推荐全文。
2. **字幕显示速度S-01**：快语速逐字字幕会有超过每秒六字处，仅警告。此处保留原报告历史描述：“FR-TEL-02第三阶段LLM缩短已实现；v1.2.1强制最多延长0.5秒及片段末端”。可读性校正见§2.1。当前实现已经按§7、§17改为不使用AI缩短字幕，不应把这一历史描述理解成当前行为。

## 7. 未实现项目与限制（如实列出）

v1.1实现了v1.0未实现项目。v1.1补充中，上次列为未验证／未实现的以下项目也已完成。

| 项目 | 实现和验证 |
|---|---|
| P8快进真实画面 | NASA公共领域真实影片`spikes/media/rollout.webm`叠已知时间发言成五分素材，110秒压到9.5秒即11.6倍，两处发言仍1倍，正式硬QA全过。将输出重新交Azure Speech转写，保留发言文字100%回收，作为第三方复核 |
| 交叉淡变 FR-SWT-05 | 仅在源时间向前跳过三秒以上的场景转换处使用。P6 为 0.3 秒，由预设 scene_fade_sec 指定。声音硬切，前一个片段画面延长重叠量，因此时长不变。通过真实帧颜色确认前景→混合→后景，并确认连续部分不会混合。 |
| 循环语义 FR-SOL-06 | 对启用循环的模式，LLM 根据与开头句的连接性为五个结束位置评分，采用最高分。E2E 三个候选全部应用。 |
| 字幕原文TEL02 | 生成和自动修复都不AI缩短，保留迟疑、尾语、附和、重复，只改时间分合。未解速度留S01；装饰文字卡AI另处理且需批准 |
| 手修转写 FR-ASR-06 | 在检查修改页“修改转写”修改单词，时刻不变。字幕重新生成，修正也保存至缓存，已通过 E2E 确认。 |
| 笑声 FR-SIG-04 | 无单词的大声音中，只把约 3～8Hz 脉动的“哈哈哈”判为笑声；排除掌声一类稳定噪声和单次冲击，已用合成声音确认。 |
| 自动说话人相机 FR-SWT-01 | 依据各机麦克风声音，分配相对音量最大的说话人。共用麦克风无法判断时警告，退回主机说话人 1、相机 B 说话人 2 的默认值，允许手动修改；已用合成声音确认。 |

剩余限制：

| 范围 | 状态 |
|---|---|
| 全离线转写 | 没有，字幕必需，所以始终使用Azure语音识别（默认MAI-Transcribe-2.5，不支持的区域用标准模型），声音发Azure |
| 真实笑声精度 | 只合成声验证，无真实笑掌声精度评价，缺评估数据 |
| 自动相机分配 | 仅各机独立麦；按脸位置分配切换相机未实现，与横屏聚焦人物在同一视频中区分两人的功能不同 |
| 拟声吐槽趣味 | 拟声规则、吐槽AI且需批，趣味用户目视判 |
| 循环SSIM | 仅LLM评价，PRD允许二选一 |
| QG01～04实素材质量 | 未通过，用户计划以后做不算完成；必要数据校正见PRD§15.6 |

## 8. Azure 资源

| 资源 | 内容 |
|---|---|
| 资源组 | rg-videocreator-speech，Southeast Asia |
| AI Services | videocreator-speech-0e93，S0，自定义域，local auth禁用；同时提供聊天、嵌入、图像和字幕 |
| 部署 | gpt-chat-latest，2026-10-07 Preview，GlobalStandard，100K TPM，自动升新默认版 |
| 角色 | 用户Cognitive Services User和Cognitive Services OpenAI User |
| 预算 | videocreator-monthly每月100000账单币种，实际80%与预测100%邮件 |

不再需要时可`az group delete -n rg-videocreator-speech`删除。

## 9. 上下集（指定长度的系列）

把全部长片按**2～20集**或每集**1～60分**二选一拆成上／下集，三集加中集，四集以上第n集，应用原模式相同编辑。适用以发言为轴P1～4、P6、P7、P9、P10。[Series.cs](../../../src/VideoCreator.Core/Planning/Series.cs)、[SeriesTests.cs](../../../tests/VideoCreator.Tests/SeriesTests.cs)、[13-series.cs](../../../spikes/13-series.cs)。

| 阶段 | 内容 |
|---|---|
| 分章 | Structured Outputs AI按带行号转写分话题，返回各边界易分度（前自然结束且想续看）、精彩行、强调词。代码验行号精彩标题强调，出界去，标题数字专名只取转写已有。无AI或失败以TextTiling（Hearst1997，内容词字符bigram词汇连接）与话题转换词代 |
| 集数 | 指定集数则恰好该数；编辑后每集不足一分钟则拒并显上限。指定长度则编辑后总长／指定长四舍五入N，<2报错。UI立即显示估计每集；已有转写按相同分割算法扣静音，否则注明源时长 |
| 分界 | 只句边界，动态规划最小化每集长偏均长平方减边界优度：词汇变、间隔、转题词、说话人变、AI易分度。容差±25%，无解放±40%并显示。非AI章边且非转题词，即集数多过话题时，警告哪两集间及时间。完整话结／承前／笑黑场／缺句点补充见§14 |
| 结构 | 每集开头先出该集一精彩句，第二起加前集末1～3句“上集回顾”，非末集尾放下集精彩“下集待续”。正文静音跳切推近、逐章标题，字幕强调同通常 |
| 覆盖 | 正文不重叠，每词恰属一集正文，回顾预告有意重复 |
| 长片导出 | ①倒序先出回顾预告按各连续向前组独立输入，以-ss准确seek，否则共享会为先播段缓存后段帧。②数百clip filtergraph超Windows32767字，用-/filter_complex文件。③同输入多片用split/asplit，快约25%。④预览直接半分辨率合成，ASS PlayRes同布局。⑤安全区实测用宽文字及均匀抽样最多160件 |
| QA | H-01 使用每集平均长度 ±30% 的范围。系列名称可能涉及其他集，所以 H-07 与全部转写比对；“第2集”等标签不当作事实主张。此处历史编号 S-10 的 YouTube 章节条件为从 00:00 开始、至少三章、每章至少十秒，当前已改为 S-14。S-11 使用不超过 60 分钟的 TikTok 实现上限，官方依据尚待确认，见 PRD Q-9。 |
| 元数据 | 标题加上集等，章<10秒并前满足章条件，各集链接填写栏。竖片>3分YouTube非Shorts，不加#Shorts |

### 验证（真实视频、真实 Azure，`dotnet run spikes/13-series.cs`）

素材为64分LLM台本TTS测试片的前30分。每话题以“接下来的企划是……”起，位置作19个正解话题边界。

| 项目 | 结果 |
|---|---|
| 15分×2分界 | 15:22恰正解，0.0秒；时钟15:00差22.8秒且切“今天”的词中 |
| AI分章 | 19与正解同，Pk0.000/WindowDiff0.000 |
| 无AI词汇间隔转题 | 16:45同正解，Pk0.115 |
| 无AI且去转题词 | 16:51差6秒，Pk0.384，无转题词无AI精度下降，为真实限制 |
| 覆盖 | 5563词恰属一正文 |
| ffprobe | 上13:35下13:31，编辑后26.9分均分、静音剪约三分；1080×1920 |
| ebur128独立测量 | 两者−14.0LUFS，TP−1.4/−1.5dBTP，非导出用loudnorm |
| QA | 两集全硬过，历史S10章9/10、S11过 |
| 第三方重转写 | 正文字符bigram召回98.4%/98.5%含ASR变动；先出回顾下集预告各位置100%听到 |
| seek正确 | 单测独立seek与旧单输入输出视频逐bit相同 |
| ARM64时间 | 生成10分含ASR章脸和两预览；每15分弱正式约11分含两遍音QA，是split前 |

#### 按集数验证（同30分三集，`dotnet run spikes/13-series.cs spikes/media/long30.mp4 parts=3`）

| 项目 | 结果 |
|---|---|
| 数量 | 恰三上中下 |
| 分界 | 10:33/20:06均正解差0；时钟10/20分切句中及“バ”词中 |
| 事前估计比ffprobe | 估8:57，实9:05/8:54/9:22，即+2%/−1%/+5% |
| ebur128 | 全−14.0，TP−1.4～−1.5 |
| 重转写 | 正文98.1%/98.5%/98.2%，先出回顾预告位置全部正确 |
| QA | 全硬过，历史S10六～七章、S11过 |
| 非法 | 集数长度同传422，超上限422，UI告上限 |
| 时间 | 缓存ASR生成五分；约九分每条导4.3～4.9分，为split后 |

## 10. 片头、片尾与场景转换吐槽卡

可插频道片头尾和像暂停一样显示2～3秒、默认2.5秒的吐槽卡。[Packaging.cs](../../../src/VideoCreator.Core/Planning/Packaging.cs)负责映射注册布局，[Renderer.cs](../../../src/VideoCreator.Core/Rendering/Renderer.cs)渲染，[PackagingTests.cs](../../../tests/VideoCreator.Tests/PackagingTests.cs)验证。

P3 AI吐槽生成时以tsukkomi_style选telop（不暂停，红底叠加）、card（发言后暂停卡）或默认auto。[TsukkomiPlacement](../../../src/VideoCreator.Core/Planning/Packaging.cs)逐条判，只有暂停不打断内容处才卡：①距正文端≥3秒；②对象字幕为完整陈述／疑问，SplitCues.Closure≥0.6，不停在“虽然”“这个”等半句；③下字幕非“对对”“因此”等应答连接，即Continuation不能≤−0.6；④距场景卡片头他吐槽卡≥8秒；⑤卡总长≤正文10%。满足②③按完整度＋至下发言间隔最高一秒排序，以④⑤选；落选不删，转叠加。候选备注逐条理由。[PackagingTests.cs](../../../tests/VideoCreator.Tests/PackagingTests.cs)各规则反例、[V11Tests.cs](../../../tests/VideoCreator.Tests/V11Tests.cs)三模式与批准门、[ProjectGenerationSettingsTests.cs](../../../tests/VideoCreator.Tests/ProjectGenerationSettingsTests.cs)保存均验证。

card及auto卡若位于clip中途则拆，维持源画声、相机／屏幕跟踪、PiP起始。卡中停原声，独立合成upbeat短淡入出，不依正文BGM选择；正文BGM静音避免双播。有注册图则图上文字，无图则原创全屏背景内黄框弹字。检查页卡区编辑批准。旧保存计划不自动转换叠字幕／卡声，重生成才新效果；旧注册一秒生成时修为两秒。

追加验证对有／无图真实FFmpeg测加2.5秒、暂停、恢复帧同无插入、文字像素、专用BGM及原声停复。另自动测倍速、独立音、PiP、水平垂直跟踪拆分。参考YouTube指定段未直接看，本规格基于用户结构描述，未复制图或曲。

| 阶段 | 内容 |
|---|---|
| 注册 | 在“3. 编辑设置”注册文件夹或文件完整路径，所有项目共用，必须确认权利。按文件名Opening/Intro/オープニング、Closing/Ending/Outro/エンディング区分，不可识别不猜而显示原因。PNG/JPG为卡图。注册以ffprobe测尺寸时长、ebur128测积分响度并保存 |
| 版本 | 同时有9:16/16:9选更近1080×1920者；比例不同则同正文用模糊背景装入 |
| 位置 | 片头放冷开场先出之后，这是日式综艺常见顺序，无先出则最前；片尾最后。短片卡放正文源时间向前跳≥3秒接点，同SWT05交叉定义，以卡代交叉；系列放章头，若四秒内无接点则拆clip造接点，即持续说话亦可转题插。卡间≥8秒，距正文端≥3秒，短片最多三卡 |
| 卡片 | 停前画略暗，注册图全屏。Renderer.CardCovers按与屏幕比例对数差绝对值<0.1时填满裁，其余同图模糊背景装全，透明处见停帧；无图有专用BGM则原创全屏内黄框。黄色粗字（黑描边外加粗白边，为增强与背景图对比，用同位置同动画的底层事件绘制）libass自动缩弹字，播专用BGM与hit。无论有图均可AI从前后字幕提≤14字代观众反应，如“为什么呀！”吐槽、“很棒！”称赞、共鸣惊讶期待；禁原样抄出演者、重复卡吐槽、禁词及字幕无数字专名；日语“イケ”“マジ”“ヤバ”等口语反应不视专名。**批准前禁导**。无AI或不可用以“好，接下来！”等中性模板。检查页可改批逐开关。旧有图空字候选重生成才填字 |
| 时间 | 字幕SE章以正文时间，统一InsertMap按插入后移，ASS/SRT/SE/BGM静音/章/缩略图/QA脸共用。跨插入文字拆两侧，避免压卡片片头 |
| 声音 | 片头尾先测正文mix并匹配响度，再整体−14LUFS。实测若先绝对−14，正文未正规时很小导致片头大12LU，已修。BGM在片头尾停，片尾头淡出 |
| 帧精度 | 原逐clip舍帧且concat取声画较长，导致每条约+17ms，25.95计划成26.10，几百切系列可差数秒。改累计时间定帧数，音频样本48k/30=1600每帧同长；AAC头priming−0.011秒致下段延约0.1，重采样后重打时戳解 |
| QA | H-01 对正文应用模式时长范围，对包含插入物的整体应用 Shorts 180 秒上限，同时确认文件长度与计划一致。H-07、H-08 包括卡片文字；H-09 检查插入素材权利。短片将片头放最前时 S-03 警告，因为观众可能开头数秒就离开。S-06 排除卡片、片头、片尾内的静止画面。S-12 对素材小于输出而被放大时警告。 |

### 验证

- [PackagingTests.cs](../../../tests/VideoCreator.Tests/PackagingTests.cs) 验证映射与拆分、文件名识别及版本选择、冷开场后／跳切／章节／没有接点章节的拆分与布局、QA、编辑继承、ASS/SRT 时刻。真实 FFmpeg 输出后，以 ffprobe 验证视频长度与计划在 ±1 帧内；以 scdet 检查切换时刻在 ±0.05 秒内；测量卡片时刻黄色文字像素、片头片尾颜色、片头与正文响度差小于 4 LU，以及所有硬性 QA 通过。
- 真实`C:\Work\HubRadio\OpeningClosing`为720p、AAC96kHz、文件12.1秒视频12.0；自动9:16，−14.0LUFS/−1.4dBTP，切2.767/14.867/39.033秒，对计划2.76/14.86/39.05，S12警告1.5倍。
- iPhone 4K 实录的四分钟节选使用真实 Azure 转写，三个短片候选都添加片头片尾。有先出片段时片头放在其后，没有时由 S-03 警告。上下集中，下集章头距原接点 16 秒，因此在章头拆分插卡，界面修改文字再导出，全部硬项通过：H-03 为 −14.5 LUFS，H-04 为 −1.0 dBTP。

限制：依规未下载YouTube参考片；先出→OP、转题短吐槽按类型惯例。注册1080×1920片头尾可免放大模糊。

### 小尺寸片头片尾的画质提升

注册片头尾低于1080×1920，如720×1280时，注册一次生成提升版，导出复用。[SuperResolution.cs](../../../src/VideoCreator.Core/Media/SuperResolution.cs)、Packaging.cs的BrandKitEnhancer、[BrandKitWorker.cs](../../../src/VideoCreator.App/BrandKitWorker.cs)实现，[UpscaleTests.cs](../../../tests/VideoCreator.Tests/UpscaleTests.cs)、[14-upscale.cs](../../../spikes/14-upscale.cs)验证。

**以测量决定方法**。有正解超分标准评价，将720×1280缩2/3，各法1.5倍回原，比FFmpeg libvmaf NEG（不因锐化虚增）、XPSNR、SSIM，压缩条件同。

| 片头方法 | VMAF-NEG | XPSNR-Y | SSIM | 判断 |
|---|---|---|---|---|
| 旧lanczos | 92.77 | 44.29 | 0.99792 | 基准 |
| lanczos＋CAS0.4锐化 | 94.81 | 39.86 | 0.99575 | VMAF升但XPSNR−4.4dB，更离原 |
| spline36 | 92.33 | 44.17 | 0.99792 | 无改善 |
| GPU libplacebo ewa_lanczossharp | 普通VMAF93.40，lanczos93.51 | — | 0.99686，lanczos0.99819 | 无改善 |
| 单Real-ESRGAN animevideov3 | 86.53 | 24.50 | 0.99275 | 字锐但改粉彩渐变亮度成斑，差图确认 |
| **lanczos＋模型与lanczos差高频×0.4，采用** | **93.88** | **44.70** | **0.99794** | 三指标均不低基准 |

片尾同设VMAF-NEG+1.11、XPSNR+0.71dB、SSIM+0.00007，确认非过拟单片。

| 阶段 | 内容 |
|---|---|
| 机制 | 色度低频色亮渐变取源YUV lanczos，仅亮细节用4倍模型面积平均降后差的高频高斯σ0.7乘0.4加入。单RGB往返已使XPSNR−4dB，故色不经模型 |
| 逐素材采用 | 注册片中央四秒同评价，VMAF-NEG不降且XPSNR降低≤0.1dB才采，比不忠实则原版并显因 |
| 执行 | 注册后后台显进度，ONNX DirectML GPU720×1280推理0.13秒帧，CPU6.3；无DX12 GPU退CPU。x264 CRF10几近无损，音频不变全部帧保。按名大小修改时缓存，重注册即完；缓存丢用原版 |
| 显示与 QA | 注册页显示“已提升至 1080×1920（GPU，89 秒；本视频实测 VMAF +1.1、XPSNR +0.35dB）”。已经提升画质时 S-12 通过，仍按原片放大时警告。 |
| 依赖 | OnnxRuntime改DirectML1.24.4含CPU，含脸全部旧测过。get-tools.ps1从Hugging Face取模型验SHA256，源Real-ESRGAN v0.2.5.0 BSD3-Clause |

实测发现修复：①progress?.Report(++n)在progress null时连++n亦不算，正常误零帧；②FFmpeg把父stdin当键导致即停，加-nostdin；③4400万元素拷贝逐像素转换0.69秒帧，改直传输出数组及逐行并行0.28，bit相同。

UI注册真实文件夹片头89秒采用（+1.1/+0.35dB），片尾98秒采用（+1.3/+0.84dB）；真实录制生成至导用1080×1920提升版，全硬与S12过。

限制：放大不恢复丢细节，VMAF约+1有限；最佳从制作源重导1080×1920。卡图缩小叠局部不属提升对象。

## 11. 多素材自动同步与屏幕讲解（P10：录屏＋讲者画中画）

同场相机PC录屏无需人工，以**小于一帧**对齐，自动分角色，在屏幕＋圆讲者和讲者全屏间切。[AudioSync.cs](../../../src/VideoCreator.Core/Audio/AudioSync.cs)、[ScreenActivity.cs](../../../src/VideoCreator.Core/Media/ScreenActivity.cs)、[ScreenPlanner.cs](../../../src/VideoCreator.Core/Planning/ScreenPlanner.cs)、Renderer.AppendScreen、[P10.json](../../../presets/P10.json)，[MultiSourceTests.cs](../../../tests/VideoCreator.Tests/MultiSourceTests.cs)验证。

### 同步（P7/P10共用）

旧法开头90秒、±20秒仅一次GCC-PHAT。已知偏差测出两类**静默错误**，现并测漂移：

| 素材 | 正解 | 旧 | 当前 |
|---|---|---|---|
| MP4/AAC基准声比画晚0.28秒，OBS手机常见 | +2秒 | +2.279，差8帧仍称可信 | +2.0002 |
| 相机晚35秒开录 | −35 | 不匹配丢相机 | −34.9999 |
| 150秒快200ppm | +1.5秒/−200ppm | 窗内变判不了 | +1.4999/−209ppm，端差1.5ms |
| 20分60ppm常见机 | 尾差72ms | 无补 | −62.5ppm，尾差3.1ms |
| 真实双人、带限噪声小声机 | +4.217 | — | +4.2168 |
| 无关音 | — | 拒 | 拒 |

| 阶段 | 方法 |
|---|---|
| 时间基准 | aresample=async=1:first_pts=0按时戳PCM，迟音补静、途中缺补；sample i即i/rate文件时，与trim/atrim同。ASR16k同，单素材亦不字幕剪切错位 |
| 粗搜 | 全长50Hz对数能包络流算不存全PCM，GCC-PHAT；范围全素材，含短片始于长基准后半 |
| 细搜 | 全重叠最多24个10秒8k窗GCC-PHAT，峰抛物线内插至亚样本 |
| 时钟 | 各窗偏差Theil–Sen直线，取线内8ms再拟；全重叠斜率变化<2ms视0 |
| 可信 | 不只峰高；漂移时峰14～70仍位置±2ms。≥3独立窗同线、≥半数一致才采用；无关音峰不上同线 |
| 长clip | 漂移片按半帧内长度拆重新对齐，60ppm每4.6分 |
| 无音 | 两文件有creation_time用之，警告约±1秒；无则旧法同始并警告。手填偏秒始终优先 |
| 显示 | 素材区域显示“声音同步：−7300.0 ms，5/5 区间一致，残差 0 ms”。有漂移时显示“每小时补偿 N ms”，对应 FR-ING-05。 |

**第三方验证**：同文件SciPy signal.correlate普通互相关，不用本timeline滤镜，显式加ffprobe stream start，全同+2.0000/−35.0000/−7.3000，20分−62.4ppm对实现−62.5。当前包feed无BBC audio-offset-finder，未用。

### 录屏与讲者（P10）

| 阶段 | 方法 |
|---|---|
| 角色 | 各proxy2fps640×360灰度比几乎不变0.5秒比例，6处×4秒脸检率；静≥30%且最静为screen，脸扣分；余脸最多为讲者。显式screen角色优先。显示依据如presenter静1%脸100%、screen静82%脸0 |
| 屏幕动 | 仅计同时异于前帧及前二帧像素，闪光标或恢复highlight非动。单字19～50像素，阈12，静0～2；存8×8块变化外框及每2秒16×9亮度梯度细节 |
| 切换 | 每0.25秒：−0.6至+1秒变化或句指“这里点击按钮”等→屏幕，否则持续4秒→讲者全屏。首2秒讲者除变化；<2秒吸邻，切贴近跳切，延长screen方向可2秒 |
| 缩放 | 9:16全屏缩1080字不可读，按屏幕带比例截变化范围75百分位加1.3余白；最多1.5倍免糊。中心1秒平滑限速跟随；整屏幻灯切则全显 |
| 布局 | 屏幕带在顶标题与底强调字幕之间，避免字压内容；余区模糊暗屏副本。讲者圆白边≤带高42%，geq仅一帧mask循环 |
| 画中画角 | 四角逆zoom/pan回源坐标，算变化重叠＋细节文字UI总量，最小者，不盖幻灯题或输入行；讲者脸中位中心含头肩方裁。讲者机位中**持续出现恰好 2 人**时（在有脸时点的 30% 以上出现，且脸高不低于该时点最大脸的一半；路人和背景小脸不计），像电视节目一样**每人一个画中画**，左边的人放左上、右边的人放右上（不做角选择）。各自按 1 人时的头肩正方形裁切，坐得近时收窄到不含另一人的脸（不窄于脸高的 1.6 倍）。预设直径过大、两个并排放不下时缩小到能并排（`ScreenLayout.PairD`）。**3 人以上**时，因画中画为圆形，裁出能让**所有人脸（略留余量）都在圆内**的最小正方形（不比 1 人时更紧）。相距太远、画面短边的正方形装不下，或脸会小于圆的 12% 时：**恰好 3 人**（如分开坐的三人对谈）则在**上方并排 3 个画中画**（左上、上中、右上），从左起每个显示 1 人，各自按头肩正方形并收窄到不含左右邻人的脸（不窄于脸高的 1.6 倍），直径缩小到 3 个能并排（`ScreenLayout.TrioD`）；**4 人以上**则裁出最显眼的 1 人，并在候选注记中说明（`ScreenPlanner.PresenterCrop`）。第二个及以后的画中画以 `PipSpec.Second` 链式保存，导出、文字布局、QA 与布局预览通过 `PipSpec.Wipes()` 处理全部画中画 |
| QA | H-09 的权利检查包括画中画素材，防止只在画中画中显示的素材漏掉权利确认。 |

### 验证

- `Screen_and_presenter_are_synced_switched_and_composited`合成嵌真值并实测输出：基准相机已知白闪beep；录屏晚2.5秒、声再晚0.3，右上输入及beep同品红。解码测beep按计划±20ms；每beep当前全屏或画中画闪≤1帧；screen marker≤1帧；screen区圆蓝讲者带灰屏，讲者区全蓝。
- 单测迟音、迟35秒、200ppm、鲁棒直线、漂移重齐、单字动非光标、画中画避幻灯字、带不压文字、系列seek输入声及画中画。
- 真实API不指定角色，用真实ASR/AI：讲者脸照加头动传感噪、真实对话；screen晚7.3秒声晚0.2，编辑器日文→幻灯→终端命令。角色对，同步−7.300、5/5残0。screen开始比编辑输入早0.8、幻灯早2.6（贴旧剪点）、终端恰开始；输入时画中画相反角且不盖题，三候选硬全过。
- **画中画多人**（`Pip_frames_everyone_who_keeps_appearing`、`Pip_gives_each_of_two_people_a_wipe_of_their_own`、`Pip_gives_three_spread_people_a_wipe_each_and_falls_back_for_a_larger_group`、`Pip_shows_each_person_of_a_real_photo_in_their_own_wipe`、`Pip_shows_each_of_three_spread_people_in_their_own_wipe`）：合成脸三人都在圆内；路人（40 时点中 4 个）与背景小脸不计；1 人时有背景脸裁切不变；相距很远的三人在左上、上中、右上画中画各 1 人（各自的脸在自己的圆内、不含左右邻人的脸，直径 540 的预设下三者也不重叠）；相距很远的四人取较大者并加注记。两人（并排或分在两端）各占左上、右上一个画中画，互不含对方的脸，直径 540 的预设下两者也不重叠。真实合影（2 人）走完检测→计划→导出，分别截出输出的两个画中画**另行人脸检测各得 1 人**，左上为左边的人。从合影中把 3 人逐一裁出、放在宽画面的左、中、右，走同一流程，输出的 3 个画中画各显示 1 人，并按从左到右的顺序。
- 修复：①原阈92漏360p19～50像素单字，改12且排闪；②切比剪早1.3秒造碎片，放宽延screen贴剪；③幻灯无位置数据盖题，加细节图；④系列别机音频从基准解析输入遇audio:ID失败，影响P7，已修。

限制：只以动细节猜重要，不理解哪个按钮；无声无拍摄时刻按同始，需手填偏秒；布局面向9:16。

### 人物背景＋资料画中画（P11）

以下保留现有实现及历史验证，不代表本次文档修改又执行了云端测试。

| 实现入口 | 职责 |
|---|---|
| [PipPlanner](../../../src/VideoCreator.Core/Planning/PipPlanner.cs)、[P11](../../../presets/P11.json) | 基准人物置于背景，一段 Screen 素材置于前景，不改变 P10 的反向布局 |
| [ScreenScenes](../../../src/VideoCreator.Core/Media/ScreenScenes.cs) | 以 2fps 分割变化候选，用户检查缩略图后保存素材自身时间轴的 PipScenes |

- 画面变化不能断定 PowerPoint 语义或与讲话的对应关系。用户必须选择并保存获准区间。P11 只接受音频或手动同步，不使用元数据或“同时开始”的假定；更改基准素材会连手动偏移也一并失效。
- Teams 等抖动缓冲使延迟阶梯式改变（实际样本 +2.96～3.69 秒）。Screen 无法线性拟合时，`AudioSync.MapAsync` 每秒取一个 2 秒 GCC-PHAT 窗，仅接受置信度 ≥15、与邻窗差 ≤12ms 的结果。合格窗口须覆盖重叠区间至少 40%，才建立 `SyncMap`（`audio-map`）。`CameraTime` 对超过 1/30 秒的阶跃在中点切换，小变化插值。`SyncJumps` 分割显示区间，并按局部延迟定位副视频；改基准或输入手动偏移会清除此表。
- 对选中场景中央帧，检测由暗背景（亮度 ≤24）分隔的最大明亮资料块，跨场景取并集为 `PipContent`。画中画和全屏仅裁取该区域，去除会议黑边、参与者小窗；任何场景不明确时回退整体画面。重新保存场景后清除并重新检测。
- 采用场景与讲话的交集，前留 0.3 秒、后留 0.5 秒；前 2 秒只显示人物。移除过短区间，最多每 6 秒求稳定布局，主音频连续，副素材依 `CameraTime` 对齐。`SceneWindows` 将许可区间换算到基准时间给 AI，`PreferScenes` 只保留重叠 ≥`min_hold_sec` 的候选并按重叠长短排序。AI 和后备均不重叠时，从场景前 2+0.3 秒附近按句界制作满足最短时长的一条候选（`source:"pip"`）。
- 对从首次到末次发言都在时长上限内的短素材（样本 33 秒），`sel-1.1.0` 明确要求即使短也返回候选，允许完整讲话。仍无结果或无 AI 时，`WholeTalk` 保留首末发言之间的完整句子，而不是在音量峰值切断。历史样本 4/4 次首次请求均返回候选。
- 将 2fps 人脸全移动范围通过 `TelopLayout.Project` 投影，以带边距人脸框及字幕带为障碍。依次尝试资料宽度 94/88/80/72%，优先偏下。缺少任何检测样本或宽度 ≥72% 无法放置时，切换资料全屏并预留字幕。`PipSpec.Shape` 默认圆形保持兼容，矩形以 `CropX/Y/W/H`（0 为整体）保留纵横比，复用副素材的权利、定位及漂移校正。
- 历史 [MultiSourceTests](../../../tests/VideoCreator.Tests/MultiSourceTests.cs) 检查带旋转素材、标记时刻、背景像素、移动人脸及字幕不重叠、缩放切换、未检测与漏检、漂移、场景、分段延迟、无关音频拒绝、黑边参与者排除。[AssetUploadTests](../../../tests/VideoCreator.Tests/AssetUploadTests.cs) 检查真实 API 的分割、取帧、保存／拒绝与基准变更失效。iPhone 竖向 HEVC＋Teams 16fps 样本在可唯一匹配的换页帧上，实际延迟 3.585～3.622 秒、计划 3.598 秒，落在 1/16 秒以内。静止页匹配任意时间，不能用平均相似度证明同步。

#### 使用 PowerPoint 幻灯片原稿替换

[SlideDecks](../../../src/VideoCreator.Core/Media/SlideDecks.cs) 通过 Screen 的 `POST /api/assets/{id}/deck` 接受原稿，导出宽 3840px 的 `assets/<recording>.deck-<8 位字符>-slides/slide-NNN.png`，点击阶段为 `slide-NNN-sKK.png`。每次添加都使用新名称，因此不会与文件名相同的其他录屏的资料混在一起，转换失败时已登记的资料也保持不变。替换或移除的资料文件仅在其他素材的资料和编辑计划（PiP 按路径引用幻灯片图像）都不再使用时才删除。生成或导出期间，运行中的任务在内存中持有该资料，因此不能添加或移除（409 `E-PROJECT-BUSY`）。zip 最多 500 张图像，按实际解压的字节数（而非 zip 声明的大小）计算，每张不超过 64MB、合计不超过 1GB。.pptx/.ppsx/.ppt/.pps 优先由 Windows PowerPoint COM 转换，使用独立 Windows PowerShell 进程与 ASCII 临时脚本；没有 PowerPoint 时使用 LibreOffice 自带 Python/UNO、独立 headless 配置、逐页 GraphicExportFilter 输出 PNG。Windows/macOS/Linux 非标准路径可设 `VIDEOCREATOR_SOFFICE`。两者都没有时接受按文件名自然排序的 PNG/JPEG ZIP。`deck.source` 为 `powerpoint/libreoffice/images`，DELETE 解除，GET slides/{n} 返回宽480 JPEG（有动画取最终阶段）。

- 入场、退场及按段落点击出现，按放映顺序生成 `SlideImage.Step` 0～N 阶段图，不绘制强调与运动路径。PowerPoint 读取 MainSequence 点击分组与入退场初始可见状态；LibreOffice 读取动画树点击组和 AnimateSet Visibility，以文字透明度100及透明项目符号隐藏段落，不改编号。匹配包含阶段，但同页不同阶段不作为其他竞争幻灯片。
- 录屏以 2fps 缩为灰度640×360，将资料区域与原图缩至64×36做 ZNCC。最佳 ≥0.85，且比不同幻灯片（相互相似度<0.95）高 ≥0.2 才匹配。历史25页：放映0.95～0.99、次高≤0.29，换页0.73～0.78，编辑界面／桌面≤0.30。短于1.5秒的换页空隙由前后页分担。`SlideSpans` 保存素材时间及阶段，按录屏与原稿缓存。
- PipPlanner 按换页切分 PiP／全屏片段，只给匹配片段设置 `PipSpec.Image/ReframeSpec.Image`，未匹配处仍用录屏。Renderer 按原资料位置、大小及纵横比显示；`SwitchFrame` 保留比例，过宽裁切则以中心向周围扩展。
- 场景类型为 `slide`（有原稿且匹配覆盖≥60%）、`fullscreen`（无任务栏全屏≥60%）、其他 `screen`，附上显示≥0.5秒的页码。没有保存选择时推荐 slide，无原稿则 fullscreen；必须经用户确认后才保存。
- `main_min_scale`（P11 为0.72）允许人物向上缩小并以同画面模糊背景填充。只有放不下才从0.85尝试到下限，1表示禁止缩小。`caption.avoid_faces` 将字幕移到安全区内最近的不遮挡高度；`allow_outside_safe` 才允许区外。S-04 最短镜头将同摄像机、原时间连续、布局相同、仅资料图改变的片段合为一个镜头。
- 历史测试检查原图 PiP／全屏像素、切换比例、空隙衔接与类型、字幕移动、主画面缩小与 `TelopLayout.Project` 一致、S-04。真实25页中选中页1～3分数0.98/0.90/0.95；独立比较输出 PiP 与全部原图，正确页1.000、次高≤0.28，并确认不遮挡 UltraFace 检出的人脸。
- 点击构建验证使用含3段逐次入场及形状退场的合成 PowerPoint。不是直接录放映，而是劣化阶段图生成合成录屏。PowerPoint／LibreOffice 的 `Slide_build_steps_match_their_own_step_in_the_recording` 与 `Click_build_steps_render_as_in_the_slideshow` 均匹配自身阶段（z≥0.986）及正确切换边界。实际25页 LibreOffice 导出19秒、PowerPoint8秒；匹配0.985/0.899/0.950 对0.984/0.901/0.953。抗锯齿及字位差异 PSNR20～24dB 未改变匹配结果。

限制：只呈现入场／退场，不呈现强调、运动路径及页内视频。LibreOffice 字体替换可能改变绘制，未匹配区间（演示、视频等）保持录屏。

#### 导出时改善放大的录屏

[ScreenEnhancer](../../../src/VideoCreator.Core/Planning/ScreenEnhancer.cs) 与 [UpscaleTests](../../../tests/VideoCreator.Tests/UpscaleTests.cs)：仅最终渲染、非原稿图的矩形 PiP 或固定 `screen` 全屏片段，且资料裁取放大率>1.05才处理。常见1920×1080录屏显示宽1014是缩小，notes 会记为不需要。

- `SelfCheckAsync` 将该录屏裁取缩至2/3，用 lanczos／超分辨率还原与原图比较。仅 VMAF-NEG 提升≥0.01、XPSNR 损失≤0.1dB才采用；无提升或测不出指标仍用 lanczos。按录屏及裁切位置缓存。
- 采用的片段连同交叉淡化额外1秒放大至显示尺寸，存入 `cache/<recording>/sr/`，仅本次导出替换 `PipSpec.Video/ReframeSpec.Video`，不改保存的计划。模型缺失、不可读、不采用时保留 lanczos 并在 notes 写明原因。半尺寸预览不执行。
- 历史640×360→1032×580合成 PiP：VMAF-NEG+0.45、XPSNR+0.44dB，同帧输出比较 PSNR45.6dB（错前后1帧仅25.8dB），确认不移时；第二次复用缓存。也测了缩小、原稿和无模型。实际1626×912→1014×570为缩小，不适用。

人脸样本间快速移动、漏检、资料意义与小字可读性仍要人工预览。72%宽是布局下限，不是 OCR 可读性保证。

#### 多素材时的画面布局图

[LayoutPreview](../../../src/VideoCreator.Core/Planning/LayoutPreview.cs)、`GET /api/projects/{id}/layouts` 与 [layout-preview.js](../../../src/VideoCreator.App/wwwroot/js/layout-preview.js)，在素材至少2段时动画示意竖屏位置与切换顺序。

- 使用生成相同的 `TelopLayout.Project`、`PlaceInset/SwitchFrame`、P10 左下圆形 `ScreenLayout` 和 `AssWriter.Band`，不另造几何。主素材取 Main 否则首段；P11 恰好1段 Screen 且保存场景，P10 取 Screen 否则自动识别，P7 依说话人编号否则麦克风能量。
- 从 `faces.json` 取脸各边中位数，优先选中场景时间（`measured`）；未分析则显示上1/3典型脸并说明 `typical`。返回 `need_screen/no_scenes/many_screens/only_main/auto_speaker` 等不支持或不可见问题。
- 秒数是示意，循环4～12秒；实际依讲话与屏幕活动切换。素材列表、图与步骤采用相同 A/B 和颜色。大图有 role img 和文字替代步骤，小卡图为装饰；减少动态效果时停在代表 PiP／屏幕场景。
- 历史 `Layout_preview_uses_the_planner_geometry_and_flags_role_problems` 检查几何、字幕不重叠、实测脸导致缩小、P10圆窗及角色问题。[verify-layout](../../../ui/verify-layout.mjs) 检查2段合成素材、A/B、4场景循环、角色更新、API位置及减少动态；[verify-localization](../../../ui/verify-localization.mjs) 检查 C# 全部场景、问题和框标签的四语言文本。

## 12. 综艺外观（P1/P3）、屏蔽词与缩略图候选

依据两条日式综艺（电视剪辑与YouTuber企划各约14分）实测。所有帧每2秒、峰谷段4fps用Windows OCR，M PLUS1p校正字高，OCR高约0.63×Fontsize，也计算热图与评论时间相关。华丽感**不是快切**，ASL3.2～3.7秒，而是常驻信息、信息／发言／金句约1:3:5的强尺寸差、屏蔽词与编辑吐槽。

| 项目 | 仅telop.look=variety，P1/P3版1.1.0 |
|---|---|
| 字幕 | 旧80→124px，ScaleX85%，描边10，每行旧14→10字；外黑模糊halo为另层透明字粗边加\blur10，白摄影棚亦能读 |
| 强调红色 | AI从转写逐字提有效强调文字，在字幕中红，≥2字、长词先；逐字转义后插色标签 |
| 金句 | 强调黄210px黑边14影4；吐槽红底BorderStyle3白180；拟声160；一次仅一，后来者截已显≥0.8秒前者，否则不出后来，同刻强调>吐槽>拟声 |
| 标题 | 钩子后至尾常驻早已实现，只改Q.条浅蓝带深蓝56px |
| 尺寸表 | 在 AssWriter.Metrics、AssWriter.Band 一处统一字号、描边、ScaleX 和垂直显示带，让绘制、自动缩小、脸部重叠检查 S-05 使用相同值；standard 样式维持原值。 |
| 屏蔽 | 生成最多20词每30字，NFKC大小写不敏感跨ASR词界匹配；先屏蔽转写再制字幕即使跨两条不漏。AI钩子标题强调吐槽卡章名均●。词区间原声静音叠1kHz，只该区、在BGM duck前 |
| 新硬项 H-10 | 仅指定屏蔽词时显示。①有效文字与卡片中无屏蔽词残留，包括手动改回的内容；②独立从原转写重新计算区间，确认全部被提示音覆盖。任一不满足即不能导出。 |
| 缩略图 | 金句强调／已批吐槽／拟声／计数全显时start+0.45候选，在正式检脸选脸最大两张间≥2秒，再旧开头一。无模型按时序，variety饱和1.6倍，参考缩略比正文1.7～1.8 |

### 验证

- **文字频度与避脸**：强调词不仅在第一次匹配时出现，而是在每次出现的时刻显示；空闲区间以原发言短语按约四秒间隔补充，不改变字幕生成或 SRT。新计划的 `telop_faces` 保存素材坐标分析结果，`TelopLayout` 在绘制时重新安排，所以检查页修改文字、时刻或启用状态时也会重判。布局考虑脸部跟随、fit、模糊背景、缩放、screen、画中画、剪切和交叉淡变，在整段显示期间的脸部运动包络外再保护 32px，同时避开录屏显示带。找不到安全位置或分析范围缺失时，只隐藏装饰文字并在候选备注中说明原因。没有 `telop_faces` 的旧计划保留原布局，需重生成才应用。2fps 检测仍有漏脸、急动限制；S-05 在正式视频中独立重新检测，包括标题与 SFX 在开始附近、中央、结束附近的矩形相交。`TelopLayoutTests` 验证同一 30 秒输入的频度、坐标转换、缺失数据、运动、剪切边界，以及 standard/variety 真实 libass 像素与脸不相交。
- **他预设不变**：改前git worktree与后全十预设EditPlan文字音和ASS逐byte比，仅P1/P3不同，P2/P4～10同。
- **尺寸同libass**：1080×1920字幕强调吐槽真实像素外框在Band及安全区；几何验字幕金句、计数金句带不重。发现吐槽底与字幕1.2px重，金句上移10px。
- **行字数**：八字提案P3二十八条十一超6字秒，旧十八条六；十字P3六条P1七条与旧同，故十字，124px85%无缩可容。
- **第三方Windows OCR可读**：真实P3叠白棚，缩Shorts列表270px宽；字幕高49～51→76～81，强调61→129px；旧误“1万円なんで”，新正确。
- **beep**：440Hz发言2～3秒屏蔽，解码PCM Goertzel测区内440Hz比外低≥40dB，1k比外高≥40dB。
- **完整屏蔽**：真实转写1万円跨词，指定全角１万円，文字/SRT/ASS/AI钩子全无残，H10过，手还原或去beep即失败。
- 真实应用API21词或31字422，Edge Playwright验证输入保存重载。

限制：红仅AI选强调非语法主语；halo不论亮暗常加，暗不明显。实测参考横长片，转竖以宽比例换算。

## 13. 视频分析服务（Video Indexer / Content Understanding）验证

> 本节仅为历史比较与原型记录。文中的验证脚本、VI 集成、基础设施与专用测试不在当前仓库中，因此不能据此重新执行，也不能通过设置 `VideoIndexer.Enabled` 启用受支持功能。当前可定制入口请参考[技术参考](../technical-reference.md)。

**问题**：VI或CU（GA2025-11-01）可提升精度吗？**答案**：只证明笑掌声改善，仅此VI实现，默认关。转写镜头画面语义未优或无法证明。

> 此节保留历史实验完整结果。当前仓库已移除VI集成及部分实验文件；以下标为不可用的路径仅历史名称，不是可打开资源。

### 方法（正解独立于分析服务）

| 评集 | 真值制作 | 测项 |
|---|---|---|
| bench.mp4 515秒，历史spikes/15a-make-ai-bench.cs（不可用） | Hub电台真实固定一机，远／左／右裁已知时接44边：硬41含同构图跳11、溶2暗1；八文字已知时烧。音为Google FLEURS ja_jp test真实34句及人工转写，夹ESC-50真实笑5掌4混淆6 | CER、发言始、镜头F1±0.5秒、笑掌、屏字 |
| events.mp4 1475秒，历史spikes/15b-make-event-bench.cs（不可用） | ESC-50全部笑40掌40，咳敲狗婴打字步40，夹FLEURS120句 | 扩件数验证笑掌非偶然 |
| Hub真实18分 | 无正解 | 三法一致、CU描述、时间费用 |

三法同文件，保存VI Index JSON、CU result.contents、当前transcript/signals，用历史`spikes/15-video-analysis.cs`评分（现不可用）。CER先NFKC去符号、汉数转阿数，一万/1万→10000。VI Advanced音画ja-JP；CU基prebuilt-video区间分析器，gpt-4.1及日语摘要、屏字、非语音、精彩分字段。

发现真值一错：FLEURS静段约−45dB噪，以峰30dB内定发言导致早最多2.5秒，三法中位误1.4秒暴露。改噪底+12dB，仅重真值，声音hash同证明素材不变，始误中位0.08～0.13。

### bench.mp4 结果

| 项目 | 当前 | VI | CU |
|---|---|---|---|
| CER | **4.74%** | 9.74% | **4.34%** |
| 词时刻 | 有 | **无，仅短语** | 有 |
| 开始误中位/90% | 0.12/0.36秒 | 0.08/0.33 | 0.13/12.7，接缝缺 |
| 镜头F1±0.5秒 | 83%，P100% | 84%，P100% | 85%，P97% |
| 同构图跳 | 0/11 | 0/11 | 0/11 |
| 溶暗±1秒 | 0/3 | 1/3 | 2/3 |
| 五笑 | P29/R80 | P75/R60 | P50/R20，LLM猜 |
| 四掌 | 不支持 | **4/4** | 0/4 |
| 八屏字 | 不支持 | 7/8 | 7/8 |

### events.mp4 笑与掌（120事件）

| 方法 | 笑召回 | 笑精确 | 非笑80误判笑 | 掌F1 |
|---|---|---|---|---|
| 当前真实行为 | 23%，9/40 | 60% | 4 | 无 |
| 当前分类器全段 | 68%，27/40 | 39% | **21**，狗11掌9敲5等 | 无 |
| **VI应用仅16kFLAC音** | **68%，27/40** | **82%** | **4婴哭** | **79%，P100%** |

- 当前低召回不是分类器，而LaughDetector.DetectAsync仅首60区间，本素材1475中首310秒。去上限同VI召回但误42对6，狗掌加“哈哈”。去上限改变默认且增误，未做。
- VI对当前真实召回Fisher p=1.0×10⁻⁴。VI上传MP4与仅声音同精度，笑F175/74，掌81/79%。

### 真实录制（18分）

- CU与当前转写差2.6%，同Azure Speech系；VI差16.1%。
- 固定机正解镜头0，当前VI0，CU误十。
- 当前五笑VI四，仅一重；无真值不能判。已备前后音与表供听判，见剩余验证。
- CU十九段全为“两位男性坐椅讨论……”＋话摘要，精彩6～8近恒，不为现全文AI筛选添线索。

### 费用时间（Retail Prices API，JPY japaneast，2026-11-08）

| 方法 | 单价 | 18分 | 时间 |
|---|---|---|---|
| 当前Fast Transcription | ¥56.96/小时 | ¥17 | 20秒 |
| VI Advanced Audio采用路径 | ¥6.33/分 | ¥114 | 9～11分，与AI并行 |
| VI音画Advanced | ¥23.73/分 | ¥427 | 九分 |
| CU抽帧¥158/小时＋上下文¥0.16/1k token＋gpt4.1 | 约¥550/小时 | ¥165 | 13分 |

CU gpt4.1仅50K TPM时八分片429使全Job失败，升300K成功。月一万日元预算VI笑掌约26小时新视频，同源缓存再生成不计费。

### 判断与实现

| 分析 | 判断 | 理由 |
|---|---|---|
| 笑掌 | 任意VI默认关，历史决定 | 误检1/7且掌，误会直接成哈哈或反应镜头 |
| 转写 | 保当前 | VI CER两倍无词时，CU同系同等，1520字差6 |
| 镜头 | 保当前 | 差1～2，跳全0/11，CU真实误 |
| OCR | 不采 | 7/8虽佳，应用无用途 |
| CU画义 | 不采 | 对谈不超转写、分平，费用10倍时间40倍，无人工精彩真值不可称改善 |

历史实现`src/VideoCreator.Core/Audio/VideoIndexerAudioEvents.cs`（现不可用）：ARM generateAccessToken无密钥，AdvancedAudio/ja-JP私有上传→待完→audioEffects→**删上传**。当Enabled=true，PipelineRunner信号后起、与AI并行、计划前取，逐素材audio_events_video-indexer.json缓存，错警告退原不阻生成。UI显目标估实费。历史`infra/video-analysis.bicep`（现不可用）含VI账户、存储禁共享key默认拒仅可信Azure、用户分配MI、CU试验模型。历史`AudioEventTests.cs`现不可用。

### 剩余验证与限制

- **真实笑正确性**无真值；历史15-video-analysis.cs可制前后1.5秒听判表“笑／非笑”，人工齐可算精确；当前该程序已不可用。
- ESC-50单独笑不同对话中边说小笑。VI掌CrowdReactions不分欢呼，尚无掌拟声等消费功能。
- 画面语义可能对游戏、体育、作业演示等画面主导素材有用，但此次只测对谈，未按人工精彩真值如PRD§14.2 HiSum衡量前不能判。
- 组织策略把存储publicNetworkAccess改Disabled，但VI仍成功，配置为默认拒、仅可信Azure服务。

## 14. 将上下集分界对齐完整话语边界（SplitCues）

**问题**：真实Hub电台Ep.014十八分二集，上集以“……我觉得一定是某处，还有一件事呢这个有点”结束，下集“有点有趣的感想……”开始，切在话中。

**原数据原因**：虽然仅句边界，但Azure Fast Transcription将“……我觉得”和“还有一件……”无句点并一句。词时刻显示“思います”后间0.36秒，那才真边界。AI给下一“有点有趣”行易分9，原边界优度未考虑前句完整，所以采。固定相机零镜头，无视觉线索。

### 调查（YouTube/TikTok分法）

| 来源 | 发现 | 反映 |
|---|---|---|
| 投稿YouTube章YTSeg EACL2024及§9 | 章在话题边，前话说完之后 | 下表完整度 |
| TikTok Part1/2指导 | 前集问或铺垫完成才结束，答案留后，不能断铺垫中 | 问视完整，半句强减 |
| J/L声画错切 | 笑反应结束后切，暗场转场示边 | 笑后加，笑中减，黑场镜头加 |
| AutoShot短片约30%渐变、PySceneDetect F1<0.6 | scdet不拾溶暗，§13亦0/3 | blackdetect暗，溶未做 |

### 机制（[SplitCues.cs](../../../src/VideoCreator.Core/Planning/SplitCues.cs)，仅系列）

| 线索 | 判断 | 边界分 |
|---|---|---|
| 补缺句末Resegment | 同句词间左以ます/です/ました/でしょう强句末且间≥0.3秒拆，不改词，每词恰一新句；句文字不同词串联则不做 | 增候选 |
| 前末Closure | 完整+1，问+0.6，けど。等欲言未尽0，逗号接助けど/て/で/から、指词／填充これ/ちょっと/えっと等半句−1 | +0.3×完整，断句−2，强于AI最大+1.6 |
| 后始Continuation | で/だから/それで/そうですね承前−1，跳はい/まあ前置；指词始−0.6 | ×0.8，口语だから可仅前置故较弱 |
| 收束 | ということで/以上/ありがとうございました结尾 | +0.4 |
| 笑 | 边前恰结束／跨边 | +0.3/−0.5 |
| 画面 | blackdetect=d=0.2:pix_th=0.10同scdet解码／镜头 | +0.8/+0.4 |

series-1.1.0提示亦明确只有前行完整陈述问句、后行不承前才高分。容尺内仍无完整则UI警告哪集话中结束，理由显示完整句、黑场、笑后等。缓存改signals.v2.json，下次自动重析黑场，18分约+2秒。

### 验证（[16-split-cues.cs](../../../spikes/16-split-cues.cs)、[16-split-cues-check.py](../../../spikes/16-split-cues-check.py)）

| 项目 | 前 | 后 |
|---|---|---|
| Ep014两集AI重现失败 | 8:32“这个有点｜有点有趣”话中 | **8:30.8“我觉得一定是某处｜还有一件事呢”** |
| 两集无AI | 9:26“因为正度过｜于是完全”承前 | 8:30.8同上 |
| 四集无AI | 第二“这个｜ど”话中 | 三处均完整且后不承前，第二8:30.8 |
| 合成30分回归，接下企划真值 | 16:45.9正确 | 同，AI有无均 |
| janome/IPADIC全313边可共同判者 | — | 224/231=97%，七异为ぜひぜひ/そうそう等口语完整省略 |
| 前句janome独立 | 两集AI以副词ちょっと结束，半句 | 助动词ます原形，完整 |
| 合成52秒已知硬2溶2暗2 | scdet暗0/2 | 加blackdetect暗2/2、误0 |
| [SplitCuesTests.cs](../../../tests/VideoCreator.Tests/SplitCuesTests.cs) | 关线索两分界测试失败，证实起效 | 全238过 |

可输出各分界前后十秒音`spikes/out/split-cues/cut_<方法>_<before|after>_<n>.wav`供听比。

### Azure 使用（月预算十万日元）

无额外资源。原因是语言缺句末和评分不看，§13 VI/CU镜头F183～85同scdet；固定机画面无法供分界。仅既有AI章改提示，费用不变。

### 限制

- 溶解合成0/2不能检，渐变多的已编辑片需TransNetV2等未实现模型。
- 合成一硬切两近亮色scdet7.1低旧阈10未检，阈在§13已评未改。
- 权重手定，缺日语口语分界真值。完整度对形态分析、分界对真实失败和合成确认，但未测想看续集。
- 笑用当前低精分类器，权重小。

## 15. 仅按场景话题边界分集（场景优先）

至§14长度先，无话题边就选范围内容易语言断处，例如Azure七分Copilot三分十片切中央五。改三点：

1. **场景优先**：[Series.cs](../../../src/VideoCreator.Core/Planning/Series.cs) SceneStrength/Split只以话题变证据（词汇变、转题词、AI章始、黑场）造场景边，先仅这些候选分。可偏目标30～170%，但每条≥60秒，超±25%告UI。间隔完整笑镜头仅用于边界评分、不算场景证据；边数不足集数才退旧长优先并警告话中分。
2. **语义话题**：[TopicEmbedding.cs](../../../src/VideoCreator.Core/Planning/TopicEmbedding.cs)以既有Foundry text-embedding-3-large各句向量，前后30/60/90秒均向量TextTiling谷与词汇谷0.7:0.3混。EmbeddingDeployment空或离线仅词。词汇会同题改写ASR摇摆生谷、异题共同词谷浅；存cache/<素材>/topic_embed.json，18分<¥1。仅送既有Foundry，provider none/LocalOnly不启。
3. **多窗词谷**：旧45秒少词偶然谷，改30/60/90平均。

### 验证

| 方法 | 结果 |
|---|---|
| [TopicFidelityTests.cs](../../../tests/VideoCreator.Tests/TopicFidelityTests.cs)无预告有共词，中央放完整长间笑收束陷阱，5/5、6/4、4/6、7/3、3/7与两三分法 | 旧SceneFirst=false七例三落时钟中陷阱，已固定复现；新七均真题始±一句。仅词此合成偶然谷会错，需语义，单测代向量，真模型下面确认 |
| 单题十分钟 | 警告无边，明确话中分 |
| Ep014真实18分，别AI gpt4.1隐条件前后90秒0～10同题，[18-scene-check.cs](../../../spikes/18-scene-check.cs) | 全54处明确异≤2为11%，同≥7为63%，随机九成话中。两集8:31前后同位置2～3；三集旧6:35分7同题、13:04分2，新7:09分1、12:59分2；四集新三处全2，均异题 |
| 全测试 | 247/247 |

仅前后90秒cos不足区分同领域技术话题，0.81～0.88差小，故嵌入只造谷，另AI盲判核实。

### 限制

- 几乎同题连续时词语义差小也会成候选，会警告。
- 可大偏如7/3分，要均衡请选择合话题的集数长度。
- 仅一个AI判，未测人工一致；YTSeg无日语。

### 15.1 全文交给 AI 按时间码分章是否可行（包括非技术话题）

**可行，但只说章会过细，要要求主话题改变处**。应用原有全文AI[OutlineAsync](../../../src/VideoCreator.Core/Planning/Series.cs)，未区分细章主题；现返回major主题变／false同题小节，不把小节当场景，提示明确含非技术闲聊日常兴趣工作。

[19-topic-methods.cs](../../../spikes/19-topic-methods.cs)验证。gpt4.1分别写各题口语对话，大半非技术：料理、夜哭、职业棒球、家计、京都游、睡眠、电影、夏祭、婚恋、猫、转职、年金、登山、搬家、韩剧、饮食和运动相邻近题、副业、町内会、足球；技术仅Azure/Copilot一题。保留真始连三条38～48分、每六转换，判者不见真值。

| 检主题始±3句 | 精确 | 召回 | F1 |
|---|---|---|---|
| 仅词离线 | 30% | 83% | 44% |
| 词＋嵌入 | 77% | 94% | 85% |
| AI行号全部细章 | 23% | 100% | 38% |
| AI时间码全部细章 | 23% | 100% | 38% |
| **AI行号仅major** | **100%** | 94% | **97%** |
| AI时间码仅主变 | 100% | 100% | 100% |

- AI九成以上恰真始差零句，mm:ss与最近句头均差0.3～0.5秒。两种可定位，保留行号因直连句、无时舍或幻觉。
- 实分2/3/4集×三片十八边真主变率：时钟11%，词长优先72%，词场景72%，词语义场景83%，AI章场景100%，AI＋语义100%。
- Ep014改后四集盲分2/4/2，三集2/1，随机明确异7%。
- 局限：LLM写另LLM判合成，比真ASR摇摆跑题可能容易；无真实非技术或人工一致。AI不可用仅词F144%，更可能非题边，会警告。

## 16. 一个项目保留多个模式 Job，并从前面步骤重做

Project1:nJob，每次候选新Job即模式，旧不消。候选计划导出属Job，文件render_id目录互不覆盖。

- GET /api/projects/{id}/patterns列模式名设置状态候选批准已导数是否处理中，在素材模式页“已制作的模式”。
- “从此配置重做”读配置可改再生成新Job，derived_from_job_id留源；已完成步骤（编辑设置、生成、检查与修改）均可返回。
- DELETE /api/jobs/{jobId}由JobDeletion删该Job候选计划全部预览正式、已记录的导出文件（`Artifacts/{模式名称}/`内，变空的模式名称文件夹和`Artifacts`也删；也含旧版`{工作文件夹}/{模式名称}/`内）及Artifact/render（进回收站，也处理旧exports/render）、preview、rejected/render、QA；保素材权利BGM他Job缓存及项目文件夹。
- 生成导出预览重建中409 E-JOB-BUSY，文件删不了不改DB E-FILE-IN-USE。保存位置指被删Job则回素材模式。
- [PatternTests.cs](../../../tests/VideoCreator.Tests/PatternTests.cs)验证删一保另素材文件、忙拒、文件不能删不变；真实Edge Playwright测列表继承删除确认步骤链接。
- 素材角色偏移转写修改会反映既有计划，但不重选候选；需新模式则从配置重做。

### 16.1 复用上次分析还是从头分析

生成页“上次分析结果（其他模式制作）”逐次选，JobOptions.ReuseAnalysis/JSON reuse_analysis默认复用。选择不保存，每次从复用始。更新分析机制等可重做。

| 对象 | 复用默认 | 重做 |
|---|---|---|
| proxy/16k声/转写/镜头音量静音笑脸屏判话题嵌入BGM节奏 | DataDir/cache/<sha256[..16]>有则用 | 本次各重一次覆盖，之后复用 |
| 自动同步 | 有测用 | 重测，保手填偏秒 |
| 说话人指定 | 不变 | 不变 |
| 手修转写 | 不变 | 新替换，UI警告 |
| AI精彩计划预览 | 每次 | 每次 |

- estimate的scopes/analysis.redo_scopes及Job.cost复用ASR计零分钟；选重做显增费和analysis.updated_at。
- 从配置重做及候选regenerate都复用，不继承重做。
- 缓存按素材hash跨项目共享，重做结果其他项目以后亦用；临时文件原子替换，并发预览不读半成。
- [AnalysisReuseTests.cs](../../../tests/VideoCreator.Tests/AnalysisReuseTests.cs)：首ASR一次，次复用ASR无增、缓存mtime同费0，重做再ASR并重proxy信号转写。

## 17. 自动检查建议修正、“用 Copilot 自动修复”与右侧时间码面板

检查修改页中的“自动检查”已成为独立面板，放在界面最右侧。宽度不超过 1240px 时，面板排列在预览与字幕下方；不超过 900px 时采用单列布局。每条指摘都使用最终导出视频的时刻，说明“哪里有问题、为什么、如何修正”。

- 逐项批准／撤销记录对已执行结果的确认。批量批准还会批准所有字幕、卡片和快讯（包括隐藏项），将已有候选批准更新至新计划，再重判并批准已执行检查。不会新批准未批准的候选；未执行项除外，其他失败、警告和导出约束仍保留。
  - `PUT /api/editplans/{id}/qa/approval` 传 `plan_hash`、`checks: [{check_id, result_hash}]`、`approved`。批量时还需 `approve_all: true` 和全部已执行检查（包括已批准项）；仅在所见计划和结果哈希匹配时一并保存计划与候选。空、重复、未知、未执行或缺少批量目标返回 422；旧计划、旧结果或正在导出返回 409；不部分保存。
  - `EditPlan.qa_approvals` 保存时间、批准人及计划／结果哈希。获取、编辑、修复、撤销、更新预览后重判，仅返回匹配的 `QaResult.review_approval`。编辑后全部重批，外部结果变化则相关项重批。确认记录本身不计入 `EditPlanFingerprint`，但批量批准改变内容状态时会使预览与导出失效；显示建议不计入结果哈希。
  - 当前计划的有效预览显示安全区域实测 H-05 和正式输出才检查的未执行项。H-05 可单独或批量确认；重新测量结果变化时需重批。批量批准改变计划后，不再使用旧预览测量值。
- 位置QaResult.items：QaItem含目标ID、telop/insert/clip/asset/audio类型、内容、成品start/end。文字原正文时间经InsertMap.ToFinal含片头卡尾，[QaEngine.cs](../../../src/VideoCreator.Core/Qa/QaEngine.cs)。上带列问题，点定位并强调相应字幕场景行；播放中带位置当前问题行跟视频。
- 建议QaResult.advice/QaAdvice含建议及rule规则／ai／manual／none不可自动，逐检查表[QaAdvisor.cs](../../../src/VideoCreator.Core/Qa/QaAdvisor.cs)。
- 事前QaRepair.Assess在取存修撤响应逐指摘不执行而判断，给QaItem.repair及不能原因note。S01/02/08字幕走与实际同词级LocalOk，任一候选过才rule；H10/11规则重跑全QA确认；仅LLM配置才ai。advice.fixable及remaining含按因余数，零则repair none。S01从词时算发言X字秒、用尽空隙仍Y、标准Z，说明不改词最长仍超。
  - UI只≥1可修项有“修此项，N件目标”，可修先、不可折叠含原因N；零显不能自动无按钮。顶部显项目数件数，零禁。
  - 真实12条各520～570字幕P3/P4无LLM，事前实际一致S02 66/66、S08 3/3、H11 9/9、S01 346/359=96%；前修占空隙会使后不修。未预判但修一件。GET最大0.52秒。旧S02两计划46/23均0，新66/76。
- 在“2 自动编辑分析”中，每个计划生成后、预览渲染前运行 `QaRepair.RunAsync`。采纳的修改写入 EditPlan provenance，数量显示在候选备注中。作业警告区分修复后仍存在的问题、内容待批准（H-08）、以及需人工检查素材或设置的问题。AI 修改的文案不会自动批准，检查修改页保留修复按钮。
- 场景概要句长度（`SceneDescriptionPlanner`）：给 AI 的标准为全角换算 36 字（目标 32 字）。重试 3 次仍超出时，在通过其他检查（敬体、与依据发言核对等）的方案中采用最短者，上限为能以可读大小完整显示的长度（`HardMaxDescriptionWidth` = 45 字），并在候选提示中留下“缩小字号完整显示”。超过上限仍按原来方式失败，并显示实测字数。场景卡片不小于标准大小的 70%，超出部分移到第 3 行（`JapaneseText.WrapThreeLines`）；单行标题则缩小字号直至适合安全区宽度。手动编辑的上限同为 45 字。
- POST /api/editplans/{id}/qa/repair可check_ids筛，面板修此项。[QaRepair.cs](../../../src/VideoCreator.Core/Qa/QaRepair.cs)顺：
  1. 规则候选由轻至重，重QA取首过：H10屏蔽；H11重关联，即句含别人词亦以区间最短连续词按人专名数字、近显示时优先；S01延至下字幕前两帧、末词后0.5秒、首词前0.25，前条余韵可在仍可读内让；S08首助移前；S01/02/08邻并、边词移、词界分二，优先间文节再均长，后半新ID从其首词发时；合移分后亦延。  不跨说话人剪或>0.6间，原间标点以全角空格分。**规则下字幕的词与顺序不变**（AI 校对见下一步）。例外：即使显示最长时间仍无法读完的仅附和、迟疑字幕（はい、うん、えっと等，仅日语）按字幕制作惯例不显示（`Enabled=false`，保留文字与词ID，不删除）。
    2. 配置 Microsoft Foundry 或 GitHub Copilot 后，AI 修复规则未能处理的字幕（S-01/S-02/S-08）、装饰字幕及卡片（H-07/H-11/S-09）和过长的强调文字（S-02）。检查页每次最多处理 1,000 项，生成时也会处理超出部分。每批最多 25 项，通常不超过 12,000 字符，最多四个并行请求。字幕按可用显示时间提供字数预算，也可与同一说话人的相邻字幕合并精简。概要句使用完整依据区间内的发言及概要格式和宽度限制。对未返回或未采纳的方案重试，并附上不采纳的理由。应用 AI 更改后重新执行规则，整个流程最多两遍。修复按钮下方显示发送目标。
  3. 全重QaEngine.PlanChecks，仅目标消失、其他不恶化、无新问题留；唯一例外AI改文目标H08未批准。字幕S01/02/08按SourceWordIds不按ID，分合后目标词脱离且无新增问题词才留。全重前先以LocalOk同标准查变更及前后条。不留附因，UI常显各因数量。
- 字幕和演出政策：
  - 字幕以转写为基础，但语音识别并不完美，可修改措辞（手动修改、专有名词修正、自动修复中的AI校对）：仅限纠正识别错误及整理迟疑、重复后缩短。
  - AI改过的字幕（`TextProposal`）若含未说出的数字、专有名词（`JapaneseText.UngroundedClaims`，已登记专有名词除外）或丢失原话否定、或在词级转写中从词中间截断（はい→は，`CutsWord`）则不采纳，采纳的为未批准（`Approved=false`）。规则修复仍机械验全显示词顺和SourceWordIds序前后同；规则和AI都不能解的S01/02/08留警告及因，无LLM时在规则原因后加“未设置LLM，AI也无法修改字幕”。S01/02/08建议为`ai`（逐项标记：规则能修为`rule`，已设LLM且规则不能修为`ai`）。
  - 强调同字幕重时省强调不省字幕，字幕和SRT全文保、免双显。
  - 装饰卡优先外观可读；强调标题按依据验证后未批，吐槽卡经TsukkomiService.ValidateText旧标准后未批。
- 专有名词网络搜索修正（FR-ASR-07）：转写后立即通过 AI 连接的网络搜索（`IWebSearch`：Foundry `web_search` 或 Copilot CLI）确认字幕中名称的官方拼写（`TermSearch.cs`、`PipelineRunner.ResolveTermsAsync`）。
  - 请求：传入转写（至多6000字）和已登记专有名词，按话题找出用假名写成的英文名称（おーぱす→Opus、エムエーアイ→MAI）并搜索确认；搜索词只含名称与话题。
  - 采纳条件：来源URL为搜索工具返回的页面（用`NewsTickerService.NormalizeUrl`比对）、听错的写法（≥3字）确实在转写中、拼写≤30字、不是已登记词。最多20条。
  - 应用（`TermSearch.Apply`）：由长到短跨词替换。拼写放入该写法起始的词，被跨越的词保留ID与时间，文字为剩余部分（可为空），因此字幕、依据ID、剪辑点仍有效。
  - 保存：以`Terms`写入转写缓存（空表示已搜索但无需修正），同一转写不再搜索。搜索失败则不改动，下次运行重试。修正连同来源显示在`warnings`。无AI连接（仅本地）时不运行。修正后的拼写也加入不可从中间切断的词（`PlanRequest.ProperNouns`）。
- **S-08 的误检修正**：开头助词检查以实际显示在画面上的字幕为准。若先前去除迟疑或手动修正已让原首词不再显示，例如“でも｜Copilotはね”中的“でも”，则不再指摘。转写中紧接句号的句首接续词，例如“。で、えっと”中的“で”，由 `JapaneseText.CanStartSentence` 允许。前一字幕属于另一说话人时，也不将其作为违规指出。识别器把一个词拆开的开头（は｜い→はい、な｜り｜たて→なりたて，`JapaneseText.StartsWord` 词首列表）以及与前一词间隔 0.6 秒以上后开始的字幕（`CaptionChecks.NewUtteranceGap`）同样不指摘。紧接句号、被识别器拆成“だ｜って”的句首接续词（だって、だから、だけど 等，`JapaneseText.OpensSentence`，按画面字幕开头判定）也不指摘。像“C#”“F#”这样紧跟英文字母、结束名称的“#”，不作为行末禁则的前置符号（“#1”）处理。
- 修前计划存qarepair，POST /api/editplans/{id}/qa/repair/{repairId}/undo精确回含hash，所以旧批准导出有效性亦回。修后又编409 E-PLAN-STALE，第二撤404；删模式项目一起删。
- 结果在点击项卡内，若全部问题消失则面板顶，并滚入；常显已修未修及最多四种最多原因，全部折叠未修项。修复后，上次修复未能修好的问题不再计为“可用AI修复”，并附原因移到不可修一侧。该记录与修复后计划的指纹一起保存在修复后 EditPlan 的 `repair_left`（`QaRepairLeft`）中，重新加载或批准内容都不会消失，计划改变后失效（不计入指纹）。含有比一张字幕还长的已登记专有名词的字幕，其 S-02 无论重新分段还是 AI（不改专有名词）都无法修复，因此不计为“可用AI修复”，并以专有名词及其字数为原因显示（字幕缩小显示）。识别器修正的专有名词之后留下的空词视为前一词的延续，不作为字幕开头。S-09 的 AI 修复会向 LLM 展示依据区间中的否定句，并要求以检查认可的否定形式（〜ない、〜ません）保留。AI改过的字幕不自动批准（H-08），因此结果中显示“批准已确认的N项AI修改”，H-08卡片显示“确认并批准列表中的N项”，确认后一键批准。
- 验证：
  - [QaRepairTests.cs](../../../tests/VideoCreator.Tests/QaRepairTests.cs)：成品时、延合移二分、全文词ID保、短重复在AI拒绝时不删、无法读完的附和不删除而不显示（`Unreadable_backchannels_are_switched_off_not_deleted`）、拒绝从词中间截断的AI方案（`Ai_shortening_that_cuts_inside_a_word_is_rejected`）、AI字幕校对及批准、未说出数字/名称或丢失否定的拒绝、仅装饰AI短未批、S08误检（はい、なりたて、停顿后发言）、不跨人剪、拒恶化、限额分批、无LLM、事前none快语因及事前实际同、无LLM H11 rule。
  - [TermSearchTests.cs](../../../tests/VideoCreator.Tests/TermSearchTests.cs)：跨词名称替换（おーぱす→Opus、エムエーアイ→MAI）保ID与时间；词内、重复替换；拒绝搜索未返回的来源、转写中没有的写法、已登记词、无法读取的回答。
  - [V12Tests.cs](../../../tests/VideoCreator.Tests/V12Tests.cs)有无LLM都逐字依据全文、未解S01留。
  - AT16 [AcceptanceQaRepairTests.cs](../../../tests/VideoCreator.Tests/AcceptanceQaRepairTests.cs) Repair_promise_matches_result_and_can_be_undone通过GET→repair→undo真实UI所用API：S02 rule1/S01 none0且15.0字秒因同实际；S01无改hash无撤对象；S02二分字词ID同；撤hash回。
  - AT17 Caption_wording_can_be_tightened_by_ai_but_needs_approval、Caption_rewrite_that_adds_a_fact_or_drops_a_negation_is_rejected、Short_repetitions_and_fillers_are_not_deleted、Presentation_telop_and_caption_can_both_be_shortened_by_ai：规则能修的字幕一字不变不发LLM；规则不能修的字幕若含未说出数字/名称或丢失否定则拒绝；采纳的字幕和装饰文字未批准。
  - 当前政策相关80测试全过，涵QA修生成布局PRD边界旧文字，JS语法及差分空白亦过。
  - 以前真实数据浏览器结果属允许删字幕旧政策，AI删除数量不计当前修复实绩。
- 限制：语快仅时间分隔无法合标准留警告；此改不自动恢复旧字幕。旧修删若undo有效可还原，生成已短需从转写重建。

## 18. 逐条检查一个模式生成的多个视频，并批量导出

同Job有候选或系列多条。“检查与修改”逐条，在候选列表批量导出已批。后端原hash批准及全件预检任一不可则零启动不变，仅添界面流程。

- 顺序：标题下同Job前后／含状态选单。主“批准并下一视频（名）”找下个未批，到尾回头且排当前。批准后重读列表，因此他页进展不回已批；其他全批则主“批准并在列表中导出”，回到含批量导出栏的候选列表。当前同内容已批不重复记录，硬失败任何批准禁。单条旧批准并导出。
- 进度：候选含系列、成果物列表“批准n/N，已导m/N”，逐未检查／已批／需重批／导中／已导；步骤“检查与修改”链接候选列表，“成果物”链接成果物列表；候选列表有“检查下一个”与“查看成果物（已导出 N 段）”按钮。
- 成果物列表#/job/{id}/exports（标题“成果物（N 段）”）：只读显示逐视频结果（成品、保存位置、字幕、缩略图、投稿文案），无批准按钮、导出选择和批量导出；未导出视频显示“尚未导出。请在检查与修改中批准并导出。”及链接。批量导出在候选列表“导出已批准视频”（默认选已批未导，用同批API）。workflow-state存step exports且job_id必需，仅ready/done，不可edit_plan_id/render_id，下次恢复；完成界面可用“返回检查与修改列表”“成果物列表”返回。
- router递增routeGuard防旧页迟API覆盖新页。
- 验证：
  - [ProjectWorkflowResumeTests.cs](../../../tests/VideoCreator.Tests/ProjectWorkflowResumeTests.cs)exports往返、带edit_plan_id422；全293过。
  - [verify-multi-export.mjs](../../../ui/verify-multi-export.mjs) 使用真实 Edge 和 Playwright，API 为模拟响应。三条视频 Job 共 23 项检查，对应 PRD AT-18：显示进度、切换视频、只批准当前视频后进入下一个、不重复批准已批准内容、最后一个视频返回候选列表批量导出、四步步骤栏链接、仅默认选择已批准未导出内容、一次批量请求导出所选视频、成果物列表无批准导出操作并保存 exports、检查期间另一界面已批准时不再返回它，以及批量拒绝时零启动并逐视频显示硬性失败项。
  - verify-acceptance十一单条批准先于导、[verify-qa-approval.mjs](../../../ui/verify-qa-approval.mjs)十七全过；前者workflow-state新增后缺mock停，已补。
- 限制：按排名／分集顺序开始，默认最多同时渲染两个（`ExportConcurrency`，1–4），批量导出选择不存。
- 步骤整理（PRD 1.2.8）：步骤栏由六阶段（素材、模式、生成、候选、检查与修改、导出）改为四步（编辑设置、生成、检查与修改、成果物）。按后期流程（编辑→检查与批准→交付），批准与导出（单条、批量）在“检查与修改”进行，“成果物”只读。项目界面＝“1 编辑设置”，生成中 Job＝“2 生成”，候选列表与逐视频检查＝“3 检查与修改”，成果物列表与导出进度／完成（`#/render/{id}`）＝“4 成果物”。服务端 API 与工作位置阶段（`candidates`、`exports` 等）不变。
- code统一PRD1.2.6 Q10b：逐候选同单render依未批→批后改→硬失败→忙。detail逐code，硬含check结果、忙含render_id；全局取所有最先404 NOT-FOUND→409 NOT-APPROVED→409 PLAN-STALE→422 QA-HARDFAIL→409 EXPORT-BUSY。只选一即同单。旧忙硬皆NOT-APPROVED；现候选列表硬下列项。ApprovalExportTests验证硬忙单批同、混因全局和逐code。

## 19. 多首 BGM、按场景选曲与不干扰人声的自动音量

需求：注册多首，按场景自动选，不妨人声自动调，导出前检查可改。

### 机制

| 阶段 | 实现 | 依据想法 |
|---|---|---|
| 注册测量 | [BgmAnalyzer.cs](../../../src/VideoCreator.Core/Audio/BgmAnalyzer.cs)：FFmpeg ebur128每100ms M400ms/S3s，BS1770门−70LUFS/−10LU积分，EBUTech3342 LRA，去较均值低20LU头尾可用段及3s趋势。16k PCM规范−20dBFS RMS，对数谱通量峰Dixon2006绝阈40测onset，振幅加权谱心亮度与节奏，无拍不明 | 母带响度可差>10dB，用LU非固定dB。pad通量<25，打击onset100～1000，[21-onset-calibration.cs](../../../spikes/21-onset-calibration.cs) |
| 曲能量 | BgmAnalyzer.Energy：70→150BPM权0.4，onset1→7次秒0.35，谱心150→3000Hz0.25 | 比快乐悲伤更易推唤醒度，只配能量，情绪人选 |
| 场景 | [BgmPlanner.Scenes](../../../src/VideoCreator.Core/Planning/BgmPlanner.cs)：角色换卡章强，交叉源跳≥3秒弱，不造<20秒 | 防频繁换 |
| 场景能量 | 语速3→9字秒0.45、声−6→+6dB0.35、笑0→6次分0.2，场景间z值仅加1/4 | 日语常5～7字秒，略热闹短景不换，故相对弱 |
| 选曲 | Assign场景×曲Viterbi，cost能量差×景长＋每换0.15；人选固定，前后重选 | 逐景显测因 |
| 播放 | Renderer.AppendCueBus可用段aloop，同曲继续同位置0.3秒线淡无缝，返回曲从停处续；异曲2秒等功率，片头／有曲卡停BGM插入内完成换 | |
| 音量 | 无声人声LU＋bgm_gap_lu默认−8；讲话声−乐≥bgm_speech_ld默认14最小10。ASR词时，小于0.8秒间连。下降=gap＋目标−段相对声＋该曲处高均量最多10dB。提前0.25降，0.6恢复，以1kHz gain WAV amultiply | Torcoli等JAES67(12)2019推荐≥10LU，非专业更偏好比专家大约4，故14。导出ebur128实测编辑后声，非计划估 |
| 检查 | 逐景曲自动／无、−12～+6dB，全局讲话差无声量，BGM流降带播放位 | PATCH set_bgm/set_bgm_cue/set_bgm_trim/set_bgm_level记史，每改重降 |
| 测量 S-15 | 预览与正式输出均使用与导出完全相同的流程，分别生成对话与 BGM。以 `ebur128@dlg`、`ebur128@mus` 的 400ms 块计算讲话期间的积分响度差、差值最低 10% 的块，以及没有人声处的 BGM 响度。 | 使用第三方计量器，从实际导出的声音本身测量，而不是用计划估值代替。 |

P1/P8无声−6LU，P5主乐0差10，P6−14差18，其他−8/14。旧无场景计划仍单曲sidechaincompress，调区间重建才新。P5拍同步按单曲剪不能换曲但可改量。

### 验证

- [BgmSceneTests.cs](../../../tests/VideoCreator.Tests/BgmSceneTests.cs)十四真实FFmpeg：积分与ebur128/loudnorm±0.3LU；能量chill<upbeat<hype；去头3秒静淡；词→讲话间连及速度clip；景≥20；Viterbi能量／短景不换／固定人选；降幅声与乐涨；gain预读静音淡；交叉循环位置；实际BGM首词前降、计划深0.6回，以不降同乐差测；讲话差满足目标与混声减纯声功率独立法±1.5LU；换景无断；UI与重建继承。
- 真实音[20-bgm-scene.cs](../../../spikes/20-bgm-scene.cs)，30分实录三处93秒P3：差14.3目标14，不降8.1；无声−8目标−8；估声−17实−17.5LUFS。混声Azure重转相纯声bigram94.6%，不降96.1；机器8LU亦能听故仅最低可听确认，效果以ebur128差表示。
- [verify-bgm.mjs](../../../ui/verify-bgm.mjs)真Edge一次两曲去头2秒，静pad能0.01快鼓0.84，自动P6预览S15 18.5目标18；改鼓与差24，全降深6dB实24.4，曲差2.4仍目标。
- 旧注册用视频probe要求画轨，无封面MP3 500；改MediaProbe.ProbeAudioAsync。

### 限制

- 权重刻度可解释、显测值，但无标注集评估，不判快乐凄美等情绪，需人重选。
- 附带的 FFmpeg（BtbN master 最新版，N-128532，arm64）把 AAC 默认编码方式改成了新的 `nmr`，在完全静音之后才出声的输入上不会结束（持续占用 CPU）。已在 192kbps 立体声和正片范围确认用预览（16kHz 单声道分析音频）上确认。Windows 版获取 master 最新版，因此预览用 AAC 输出（预览、正片范围确认用预览）指定以前的默认值 `-aac_coder twoloop`（`Renderer.AacEncoder`）；这样同样的输入在 16kHz 单声道下也能完成。最终导出（48kHz 立体声、256kbps 以上）保持默认方式：`nmr` 按指定的固定码率输出，而 `twoloop` 在简单声音上会低于指定值（指定 256kbps 时约 240kbps），无法满足 PRD 的“256kbps 以上”。但即使在此条件下，`nmr` 也可能停止：在 17 分钟的混音上，它在 1.1 秒完全静音之后声音恢复的位置（输出 13:40）不再前进（256〜320kbps 都停在同一位置；从 30 秒前开始截取也能复现，从 10 秒前开始则不能）。因此以 AAC 导出的音频会加入 −120dBFS 的白噪声（`Renderer.NoiseFloor`；听不见，固定种子可复现），使编码器永远不会收到完全的静音。对象是最终导出的正式编码和响度修正处理（AAC 解码后静音部分又会变回完全的 0，所以这里也要加入）。这样同样的混音用 `nmr` 完成了导出。作为最后手段，ffmpeg 执行（`FFmpeg.RunAsync`）在进度的输出时间 `StallTimeout`（默认 3 分钟）内没有前进时会终止进程，并报告 `FFmpegException.Stalled`；最终导出和响度修正处理收到后，用 `twoloop` 重新编码该处理。但 `twoloop` 会把限幅后的部分说话峰值抬高 2.5〜3.4dB（17 分钟混音上 −2.0 → +0.5dBTP；修正三次也降不下来，导出被 QA H-04（True Peak）阻止）。因此响度修正处理（`Renderer.CorrectLoudnessAsync`）即使正式编码已切换到 `twoloop`，也从默认方式开始（同一文件一次即达到 −1.6dBTP）。只有修正处理本身停止时才使用 `twoloop`，修正后仍超过 −1.0dBTP 的部分从下一次处理的限幅上限中扣除（初次 −2.05dBFS，最低 −9dBFS）。

## 20. 界面、文档与视频多语言

- 界面支持日语、英语、简体中文、韩语，显示与视频语言分离。同结构译文位于users-guide/en、zh-CN、ko。历史日语图是当时实画，不是翻译UI证据。
- Project.language为ja-JP默认、en-US、zh-CN、ko-KR，创建修改API验证，生成导出中拒变。Runtime.AsrForLanguage传Speech locales，转写笑缓存分语言，旧计划QA编辑文案读计划语言转写。
- 字幕逐字，英韩复原ASR词间空格，日中连接字。CaptionText按语拆换正规，QA修同连接保词ID时对应，跨词屏蔽含空格检查。
- 筛选系列章装饰卡QA AI修投稿提示指定视频语言；定型卡效果字回顾预告模板亦同。AI改演出仍未批需人。
- EditPlan.language存创建时语言，日英M PLUS1p，中Noto Sans CJK SC，韩KR。get-tools.ps1取OFL字体许可；缺所需CJK明确失败，不靠OS替代。
- [LocalizationTests.cs](../../../tests/VideoCreator.Tests/LocalizationTests.cs) 验证 API 持久化和非法值、Speech 请求语言、按语言区分的缓存、单词／空格／屏蔽词保持、AI 提示、ASS/SRT、libass 实际绘制与字形缺失、长英语／中文／韩语字幕的安全区域像素实测，以及 MP4 预览。非日语宽度估计也考虑较宽的拉丁字母，绘制和避脸布局使用相同的字体适配逻辑。文档结构、覆盖完整性和链接通过 `node scripts/verify-localized-docs.mjs` 检查。
- 限制：自动测用合成声画固定响应，不保证英中韩真实Speech精度、AI自然、母语校译。无自动字幕翻译或混语自动检测。
---


## 21. AI 连接设置（Microsoft Foundry / GitHub Copilot）

在设置界面的“AI 连接”中，用户输入连接信息，仅在连接测试通过时保存。前提是 Foundry 资源和模型部署已经创建，应用不负责创建。

### 机制
- **Microsoft Foundry**（[AiConnection.cs](../../../src/VideoCreator.Core/Selection/AiConnection.cs)）：输入端点、聊天部署名、嵌入部署名（可选）、认证方式（Microsoft Entra ID（推荐）/ API 密钥）、租户 ID（可选）。无论从 Azure 门户还是 Foundry 门户复制哪种形式的端点，都会规范化为 `…/openai/v1/`，非 `https://` 一律拒绝。Entra ID 范围为 `https://ai.azure.com/.default`。
- **连接测试**：用与实际处理相同的严格 JSON 架构调用一次聊天；若填写了嵌入部署名，也调用嵌入。失败根据实际响应分类（`key_rejected`、`entra_rejected`、`forbidden`、`deployment_not_found`、`endpoint_not_found`、`wrong_model_kind`、`no_structured_output`、`rate_limited`、`timeout`、`unreachable`、`bad_reply` 等）。界面按步骤显示是否通过、耗时和对策，提供方的原文折叠显示。
- **GitHub Copilot**（[CopilotCatalog](../../../src/VideoCreator.Core/Selection/AiConnection.cs)）：以已登录 Copilot CLI 的 GitHub 用户（推荐）或 fine-grained personal access token 认证。从 SDK 获取该账户可用的模型、推理深度（Reasoning Effort）、标准与长上下文（如 200K / 1M）和价格（每百万令牌的点数）并显示。选项随模型变化，模型不接受的推理深度和 Context Size 在服务端同样拒绝。测试时用所选设置实际获取一次回复。
- **保存**（[AiSettingsStore.cs](../../../src/VideoCreator.App/AiSettingsStore.cs)）：`{DataDir}/ai-settings.json`。优先于 appsettings.json，“删除已保存的连接”后恢复为 appsettings.json 的设置。在 Windows 上，API 密钥和令牌用 DPAPI（CurrentUser、应用专用熵）加密。其他 Windows 用户或其他电脑无法解密，此时要求重新输入。无法使用操作系统加密的环境中，以 `secret_storage_unavailable` 拒绝保存密钥和令牌（PRD NFR-SEC-02）。无密钥认证可以保存。
- **Azure Speech**（[AzureFastTranscriber.cs](../../../src/VideoCreator.Core/Asr/AzureFastTranscriber.cs)）：Azure 连接只有 Microsoft Foundry 一个，字幕也使用同一资源（`https://<resource>.cognitiveservices.azure.com/`）的 Speech。没有单独的 Speech 连接、选择界面或 API（`/api/settings/ai/speech*` 已删除）。Foundry 连接测试会检查聊天、指定时的嵌入和字幕转写（一秒合成静音）；字幕失败则测试不通过且不保存。不会向 `*.cognitiveservices.azure.com` 以外的主机（如网关）转发凭据，此时 ASR 关闭。模型为 `Asr.Model`（默认 MAI-Transcribe-2.5；不支持的区域为标准模型）。`Asr.Endpoint` 是用于验证的固定目标覆盖项，通常不设置。旧版本保存的单独 Speech 设置（`speech`、`use_foundry_speech`）加载时被忽略，下次保存时删除。Entra 使用 `https://cognitiveservices.azure.com/.default`，密钥使用 `Ocp-Apim-Subscription-Key`，不同时发送。禁用 LLM 时仍可用，此时目标为启动配置的 `Llm:Endpoint`（[Azure 访问](../azure-access.md)）。
- **字幕模型（MAI-Transcribe-2.5）**：由于 spike 24 的 A/B（上表）中 MAI-Transcribe-2 优于标准模型，默认设为 `VideoCreator:Asr:Model = "MAI-Transcribe-2.5"`（设为 `standard` 则固定为原来的标准模型）。默认值现为 MAI-Transcribe-2.5（同一 API，`enhancedMode.model='MAI-Transcribe-2.5'`，65 种语言，短语列表最多 10,000 个词；来源 learn.microsoft.com/azure/ai-services/speech-service/mai-transcribe；已在 southeastasia 实际连接验证 HTTP 200），原来的 MAI-Transcribe-2 仍可通过 `VideoCreator:Asr:Model` 选择。由于 v2.5 的词时刻尚未在真实语音上验证，保留词结束时间的延长（0.3 秒）。在同一快速转录 API 的定义中附加 `enhancedMode{model, modelOptions{timestamps:"word", transcribeStyle:"verbatim"}}`。逐字（verbatim）符合字幕方针（保留口误和停顿词）。MAI 不接受 `diarization.maxSpeakers`，因此不发送。MAI 的词为单字、长度固定约 80ms，因此 `Parse` 将词结束时间延长到“下一词开始、句子结束、开始+0.3 秒”中的最小值（不缩短）。与静音检测对照，有声区间覆盖率 61%→97%，0.3 秒以上的间隔基本保留。支持的区域为 Central India / Central US / East US / North Europe / Southeast Asia / Sweden Central / West Europe / West US / West US 2（Japan East 返回 400 "Enhanced mode with model is currently not supported yet."）。首次转录前用一秒合成静音试用 MAI，若返回此 400，则按终结点记住并使用标准模型转录。录音本身被 400/413（2 小时、250MB 上限）拒绝时，也用标准模型重新发送。转录的 `Provider` 为实际使用的模型（`azure-mai-transcribe-2-5` / `azure-fast-transcription`）。切换到标准模型时会给任务发出警告；改为支持 MAI 的终结点后，用标准模型生成的缓存只重建一次。连接测试各步骤、设置界面的 Speech 栏、“从 Azure 选择”的区域显示，以及 `/api/health` 和 `/api/settings` 的 `asr_model` 都会显示所用模型。`run.cmd --check` 也会诊断 MAI 是否可用。未使用 Azure AI Vision，MAI 也没有图像分析模型，因此没有替换对象。
- Speech 身份验证回归验证：身份验证、V12、多语言和 PRD 共 78 项通过。涵盖身份验证头互斥、失败时保留配置、禁止跨主机或端口复用密钥、项目语言、机密不泄露及旧启动配置兼容性。实际 Azure Speech、聊天、嵌入使用已有 Entra 权限账户成功。没有更改密钥策略或 IAM，未验证新共享用户的最小权限。
- **机密处理**：`GET /api/settings` 不含凭据，只返回 `has_api_key`、`has_token`。密钥栏留空进行测试或保存时使用已保存的密钥，但仅用于保存时的同一主机（不发送到其他主机）。从错误详情中去除令牌。切换到 Entra ID 时删除已保存的密钥。不使用 LLM 模式下不发送 LLM 连接测试（`local_only`），但 Speech 不受限制。
- API：`POST /api/settings/ai/foundry/test`、`PUT`/`DELETE /api/settings/ai/foundry`、`POST /api/settings/ai/copilot/models`、`POST /api/settings/ai/copilot/test`、`PUT`/`DELETE /api/settings/ai/copilot`（[AiConnectionApi.cs](../../../src/VideoCreator.App/AiConnectionApi.cs)）。测试或保存失败时返回 HTTP 422 及各步骤结果。
- **从 Azure 选择**（[AzureResourceCatalog.cs](../../../src/VideoCreator.Core/Selection/AzureResourceCatalog.cs)）：`POST /api/settings/ai/azure/resources` 使用所输入租户的 Entra ID 令牌（作用域 `https://management.azure.com/.default`）读取 ARM，返回所有订阅中的 `Microsoft.CognitiveServices/accounts`。类型依据 `properties.endpoints` 中的 API 名称（Speech to Text / OpenAI Language Model Instance API）判断，缺失时用 `kind` 补充。ARM 可能在第一页为空时仍返回 `nextLink`，因此仅在同一 ARM 主机的 https 上最多跟随 50 页（不会把令牌发送到其他主机）。无法读取的订阅放入 `issues`，其余照常返回。`can_transcribe`/`can_chat`/`can_embed` 由 `Microsoft.Authorization/permissions` 的 `dataActions − notDataActions`（同一条目内，支持通配符）得出，但不反映拒绝分配、条件和生效延迟，因此仅供参考，以连接测试为准。`POST …/azure/deployments` 按 `capabilities.chatCompletion`/`embeddings` 区分候选项。不调用 `listKeys`。界面只把所选值填入输入框，资源禁用密钥时切换为 Entra ID。保存仍需测试通过。
- **设置草稿、宽度和文件夹选择**（[SettingsDrafts.cs](../../../src/VideoCreator.App/SettingsDrafts.cs)、[FolderPicker.cs](../../../src/VideoCreator.App/FolderPicker.cs)）：设置界面中未应用的输入（Speech/Foundry/Copilot 连接字段、保存位置和移动方式）以 `Kinds.Setting` 的 `draft_<部分>` 保存。界面在输入 500ms 后以及“关闭”/`pagehide`（`keepalive`）时发送，打开时恢复并显示时间和放弃按钮；与已保存的值相同时删除草稿。草稿不含密钥/令牌，也不会用于连接（只使用测试通过后保存的设置和已确认的保存位置）。保存、删除或更改保存位置成功后，服务器删除对应部分。宽度为 `min(100vw − 32px, clamp(600px, 65vw, 1140px))`，依据 Fluent 2 对话框默认 600px、Bootstrap `modal-xl` 1140px 和 WCAG 1.4.8 行长（80 字符，CJK 40 字）；说明文字为 `min(80ch, 40em)`（`80ch` 约等于 43 个日文字符）。文件夹对话框可能因 Windows 前台锁定而显示在其他应用后面，因此显示后以 50ms 间隔最多 60 次尝试 `AttachThreadInput` 加 `SetWindowPos`（TOPMOST→NOTOPMOST）、`BringWindowToTop`、`SetForegroundWindow`；所有者窗体不设为 TopMost。可按用途传入标题。验证：自动测试（重启后保留、不含秘密、不用于连接、保存/删除/更改后删除；对话框在前且不保持置顶）和 [ui/verify-settings-drafts.mjs](../../../ui/verify-settings-drafts.mjs)（5 种视口下的宽度、行长和横向溢出；恢复、放弃、恢复为已保存值后删除）。

### 验证
- 自动测试 [AiConnectionTests.cs](../../../tests/VideoCreator.Tests/AiConnectionTests.cs)（28 项）：端点规范化与拒绝、假服务器收到的 API 密钥标头和路径、根据提供方实际错误正文分类、按模型校验推理深度和 Context Size、文件中不留明文也不留 base64、设置 API 不返回机密、已保存的密钥不发送到其他主机、测试未通过则不保存、无法加密的环境不保存密钥和令牌、UI 发送的 `github_token` 能到达连接。
- 真实 Azure（2026-11-18，`videocreator-ai-40800`，`disableLocalAuth=true`）：Entra ID 通过（聊天和嵌入）。假密钥为 `key_rejected`，不存在的部署为 `deployment_not_found`，把嵌入部署用于聊天为 `wrong_model_kind`，均根据实际响应正文分类。保存后的 `ai-settings.json` 不含机密。
- 从 Azure 选择：2 个自动测试（伪 ARM：空的第一页与 `nextLink`、排除 Computer Vision、403 的订阅放入 `issues`、不跟随攻击者主机的 `nextLink` 且不发送令牌、`notDataActions` 排除、无法读取权限时为 `null`、部署功能分类、租户传递、发送前拒绝非 Cognitive Services 的 ID）。在真实 Azure（2026-11-18）上，API 结果与 `az`/REST 的原始列表一致（2 个 AIServices、排除 ComputerVision、4 个部署），所选 `videocreator-ai-40800` 通过了 Entra ID 的 Speech、聊天和嵌入连接测试。通过真实角色定义确认 Speech User 的 `SpeechServices/*/transcriptions/action`、OpenAI User 的 `chat/completions` 和 `embeddings` 涵盖了所检查的操作。[ui/verify-azure-picker.mjs](../../../ui/verify-azure-picker.mjs) 验证选择→输入框、切换到 Entra ID、权限/自定义域/部分失败提示、基于标签的名称和按租户缓存。此次验证发现：已保存的认证方式为密钥时，首次显示会隐藏密钥输入框（Fluent 单选按钮尚未升级，没有 `checked`），已改为回退到组的 `value`。
- 真实 GitHub Copilot：以已登录用户获取到 25 个模型。用 `claude-sonnet-5.5`、推理深度 `low` 和 1M 测试并保存。不支持的推理深度以 `copilot_model` 拒绝，无效令牌为 `copilot_auth`。此次验证发现并修复了 snake_case 命名规则把 `GitHubToken` 变成 `git_hub_token`、导致 UI 的 `github_token` 被忽略的缺陷。
- 真实 Edge（Playwright）：用日语和英语打开设置界面，确认了已保存值的显示、认证方式切换、选项随模型变化，以及从界面进行的 Foundry 连接测试通过。axe 发现输入框没有名称并已修复（`fluent-text-input` 只把默认插槽中的文字作为内部输入框的名称）。
- 单选按钮无障碍：[ui/src/fluent.js](../../../ui/src/fluent.js) 将 Fluent 的角色、选中状态、禁用状态和组方向同步到宿主属性。仅使用 `ElementInternals` 时，Edge 无障碍树中没有角色，axe 也报告 `aria-allowed-attr`；没有排除任何检查。切换 Context Size 时只更新价格，保留单选按钮焦点。[ui/verify-radio-accessibility.mjs](../../../ui/verify-radio-accessibility.mjs)（`node ui/verify-radio-accessibility.mjs`）在四种语言下验证整个设置界面 axe 违规为零、浏览器公开的名称及选中/禁用状态、方向键和 Home/End 操作、跳过禁用选项，以及模型切换后的动态选项。API 使用固定响应，不使用凭据或外部服务。

### 限制
- 不包括创建 Foundry 资源或部署（从列表选择或输入名称）。列表中的权限提示仅供参考。
- 暂不支持 macOS / Linux 的操作系统凭据存储（如钥匙串），因此这些系统上不保存密钥和令牌。
- 显示的 Copilot 价格是 SDK 返回的值，不保证实际计费。

## 22. 与其他模式同时制作短视频（P12，竖屏 9:16）

从源视频剪出适用于 YouTube Shorts、TikTok、Instagram Reels 的竖屏短视频。PRD FR-SHORT-01，§8.1。

### 机制
- **预设**（[P12.json](../../../presets/P12.json)、[Preset.cs](../../../src/VideoCreator.Core/Presets/Preset.cs)）：`"short": true` 的模式。15～60 秒，钩子在开头 2 秒内，teaser 冷开场，静音去除 0.5 秒，全文字幕，无 BGM，启用循环。`PresetStore.Validate` 在加载时检查短视频是否为 9:16 且上限不超过 60 秒。上限设为 60 秒，是因为超过 1 分钟的短视频一旦收到 Content ID 版权主张，就会在全球范围内被屏蔽（[YouTube 帮助 15424877](https://support.google.com/youtube/answer/15424877)）。TikTok 和 Reels 也可以使用同样的时长。
- **选项规范化**（`Preset.Apply`）：对于短视频，不论用户如何选择，都将方向设为 `portrait`（1080×1920），去掉前后篇分割（`Parts`/`PartMinutes`）、片头、片尾和场景转换卡，并把吐槽改为字幕，以免插入内容推迟开头 2 秒的钩子。其他模式原样返回同一实例。在 API（任务登记、布局列表）、`PipelineRunner.GenerateCoreAsync`、`PlanBuilder.BuildAsync` 三处应用，因此重新编辑和重新规划的路径中也不会加入插入内容。
- **同时选择**（[Api.cs](../../../src/VideoCreator.App/Api.cs) `StartGeneration`）：`preset_ids` 中的短视频分到另一组（短视频只能有 1 个）。每组用 `Apply` 之后的选项验证品牌套件、时长下限和前后篇，**全部通过后**才放入队列，不会只登记其中一个。有 2 个任务时，用 `Job.CompanionJobId` 互相关联，后一个任务设为 `ReuseAnalysis=true`，预估的转写费用为 0。队列逐个按顺序处理，因此后一个任务使用前一个任务生成的转写和分析缓存。前一个任务失败时，后一个任务自行分析。响应为 `{ job_id, cost, companion_job_id, job_ids }`。
- **生成设置**：`ProjectGenerationSettings.Short`（`off` / `with` / `only`）。主模式（`preset_id`）不能指定为短视频。
- **UI**（[app.js](../../../src/VideoCreator.App/wwwroot/js/app.js)）：在模式列表下方有“短视频”单选项（不制作／一起制作／只制作短视频）。选择“只制作短视频”时，主模式列表被禁用（`inert`）并显示说明。任务界面、候选界面和系列界面显示指向关联任务的链接。“用此设置重新制作”也会恢复与短视频的组合。

### 验证
- 自动测试 [ShortPresetTests.cs](../../../tests/VideoCreator.Tests/ShortPresetTests.cs)：
  - 验证会拒绝 16:9、90 秒的短视频。
  - `Apply` 的规范化，以及不改变其他模式。
  - 即使横屏源视频选择了“横屏 16:9”，计划仍为 1080×1920 且没有插入内容。
  - P6+P12 会登记 2 个关联任务，短的那个为竖屏、复用分析、转写 0 分钟。
  - 只制作短视频时，即使没有品牌套件也能登记。
  - 品牌套件不足或时长不足时，两个任务都不登记。
  - 生成设置的验证。
- 实际导出的验证结果如下。
- 实际导出（2026-11-19，`spikes/media/talk.mp4`：1920×1080、125 秒，使用 Azure 转写和 LLM，独立的数据文件夹）：
  - 同时选择 P6+P12，登记了 2 个关联任务。在 P12 的日志中确认复用了转写和分析。两者都以 3 个候选完成。
  - 预览（ffprobe）：P6 为 960×540、33～35 秒，P12 为 540×960、17～28 秒。
  - 最终导出（ffprobe）：P6 为 1920×1080、32.9 秒，P12 为 1080×1920（H.264/AAC）、20.3 秒，不超过 60 秒。P12 的综合响度为 -14.0 LUFS。用提取的帧目视确认了竖屏画面和字幕。
- 此次验证中发现并修复的问题：
  - 在新的数据文件夹中导出 P12 时失败。音效库（`sfx_pop.wav` 等）只在场景转换卡、吐槽或 BGM 打开时才准备，因此短视频没有准备。渲染器会静默跳过找不到的音效，但导出的可复现记录（`RenderProvenance`）在计算该文件哈希时失败。已修改 `PipelineRunner`：音效打开时在生成时准备音效库，计划中有音效时在导出时也准备。
  - QA 时长检查（`QaEngine` 的 DurationRange）上限为 180 秒。对于短视频，以 `Target.Max`（60 秒）为上限，确认包括片头等在内的整个文件都在 60 秒以内。

## 23. 按类型加强字幕条的外观（综艺·学习·企业）

只在类型合适的模板中让字幕条更醒目。不同类型的"醒目"方式不同，因此实测了 3 个参考视频的画面并转换为数值。字幕（说出的原话）的逐字性、安全区域、避开人脸和 QA 保持不变。

| 外观（`telop.look`） | 模板 | 参考视频 |
|---|---|---|
| `variety`（加强，1.2.0） | P1·P3 | [アメトーーク!『ネタ書いてる芸人vsネタ書いてない芸人』](https://www.youtube.com/watch?v=sJSn1sRtZzo) |
| `study`（新增，1.1.0） | P6·P10 | [QuizKnock「嘘クイズには答えちゃダメ！疑心暗鬼フラッシュクイズ！」](https://www.youtube.com/watch?v=blT0lRalHOQ) |
| `corporate`（新增，1.1.0） | P7·P11 | [Satya Nadella opens Microsoft Ignite 2026](https://www.youtube.com/watch?v=Nv8-Km25Qj4) |
| `standard`（不变） | P2·P4·P5·P8·P9 | — |

### 实测（1920×1080 原始画面，用 [spikes/27-telop-looks.cs](../../../spikes/27-telop-looks.cs) 和 FFmpeg·Python 测量；视频不放入仓库）

- **アメトーーク!**：重点字幕是"填充 → 白色内描边约 4 px → 黑色外描边约 5 px → 约 16 px 的柔和阴影"的叠加。字高 128～164 px（画面高度的 12～15 %）。在 1 帧内整体出现（无缩放动画），在镜头切换 0.53 秒后出现。信息放在渐变框中。
- **QuizKnock**：字幕按说话人着色填充（绿 #008049、紫 #AA0EAD），带约 5 px 的奶油色描边和细暗边。题目是白框、红色边框、黑色文字。黄色重点字幕也在 1 帧内出现，后半部分晚 0.8 秒出现（分段显示）。
- **Ignite**：说话人画面上没有字幕或下三分之一标题。文字只在幻灯片上：关键词是奶油色药丸框（#FFFFE0）配深色文字，其余是带细亮边框的深色框。切换是硬切或约 0.2 秒的淡入淡出，没有弹跳。

### 制作现场的流程（调研）

没有找到节目工作人员的一手资料。业界常见流程是：转写 → 字幕条稿（AD 或导演写出时间、文字和类型）→ 字幕条操作员按节目的设计放入 → 检查错字和合规。参考：[电视节目 AD 的工作](https://www.f-its.co.jp/telecareer/tv-edit-ad-job-202501/)、[吉本 Broad Tech 的剪辑工作](https://www.yoshimoto-broad-tech.jp/recruit/case/edit.html)、[QuizKnock 的制作流程（出题、校对）](https://realsound.jp/tech/2023/12/post-1505551.html)。本应用已经是同样的结构——"转写 → AI 选择类型和词语（仅限与原文一致者）→ 外观来自模板的表 → QA"——因此只改了最后的"外观表"。阅读速度等数值（Netflix 日语字幕每秒 4～7 字，[Netflix Japanese Timed Text Style Guide](https://partnerhelp.netflixstudios.com/hc/en-us/articles/215767517-Japanese-Timed-Text-Style-Guide)）在现有每秒 6 字上限之内，未作修改。

### 实现（[AssWriter.cs](../../../src/VideoCreator.Core/Rendering/AssWriter.cs) 的 `Variety`、`Study`、`Corporate`、`Metrics`、`Band`）

- **双色描边和边框用底层事件绘制**：一个 ASS 事件只有一种描边颜色。把文字透明、描边更粗（或框更大）的事件放在正下方的**另一图层**（同一图层时 libass 会为避免重叠而上下推开）。位置、动画和自动缩小与主事件相同。
- **variety**：重点字幕保留黄色填充、黑色描边 14 和阴影，并加上模糊的深色光晕（底层，描边 24、`\blur6`）。吐槽的红色坐垫框加白色边框（框 14、边框 20），拟声词加黑色外描边（白 9、黑 16）。外侧尺寸不变，因此区域带不变。
- **study**：字幕为白色填充，带说话人颜色描边（绿 #007040、紫 #9A0C9D、蓝 #0050B4，5 px）和深色外边（7 px，底层）。标题是"题目框"：白框、红色边框（#D81E1E，4 px）、黑色文字。外侧尺寸与 standard 相同，因此区域带和 P10 的画面布局（`ScreenPlanner`）不变。
- **corporate**：字幕为不透明深色框（#1B1B1B）上的白字，带细边框（底层）。P7 用边框颜色区分说话人（Microsoft 标志的蓝、橙红、绿）。重点字幕是奶油色药丸框配深色文字，位于字幕框上方 140 px。标题是深色框加细边框。用 `\fad(200,120)`（Fluent 动效"Normal"200 ms）代替 `pop` 的弹跳。框是可见的，因此 `Band` 包含框和边框。

### 未采用的方案（由第三方判定排除）

判定使用 Windows OCR（日语）：把导出的画面缩小到 Shorts 列表大小（宽 270 px）后识别，比较字符二元组召回率（`spikes/27-telop-looks.cs ocr`）。

| 方案 | OCR 召回率 | 判断 |
|---|---|---|
| 重点字幕：按参考"填充 → 白色内描边 → 黑色外描边"（5 个词 × 3 张背景） | 0.22（之前 0.46） | 不采用。明亮的内圈使文字缩小时看起来像空心字。红色填充也只有 0.22～0.30 |
| 重点字幕：黄色＋黑色描边＋模糊深色光晕 | **0.69**（之前 0.46） | 采用 |
| 字幕（study）：按参考彩色填充＋奶油色描边 | 0.00～0.10（之前 0.60～0.73） | 不采用。WCAG 对比度 5.8 合格，但无法识别 |
| 字幕（study）：白色填充＋说话人颜色描边 | **0.94**（之前 0.89） | 采用 |
| 字幕（corporate）：半透明框 | — | 不采用。底层边框的颜色透过框显示，框的颜色随说话人变化（已用像素确认） |

### 验证

- **其他模板未改变**：用同一个计划分别从修改前的提交（git worktree）和修改后输出所有模板的 ASS，并逐字节比较。只有 P1、P3、P6、P7、P10、P11 改变；P2、P4、P5、P8、P9 一致。P12 因短视频外观（§24）而改变（并行工作完成后已重新确认，结果相同）。
- **libass 的实际绘制**（[TelopLookTests.cs](../../../tests/VideoCreator.Tests/TelopLookTests.cs)）：在 P6 和 P7 中把字幕、重点字幕和标题绘制在灰色背景上，确认像素外接矩形位于安全区域内、同时出现的字幕和重点字幕不接触、corporate 的框位于 `Band` 区域带内。还确认 P7 边框像素是说话人的颜色，而框的像素对任何说话人都是 #1B1B1B（半透明框会失败）。variety 的图层顺序见 [VarietyTests.cs](../../../tests/VideoCreator.Tests/VarietyTests.cs)，原有的区域带实际绘制测试也仍然通过。
- **可读性（Windows OCR，3 张背景：明亮演播室、问答布景、暗色主题演讲；P1、P3、P6、P7、P10、P11 的全部字幕条）**：平均召回率 0.74 → 0.76（90 项）。没有字幕变差。P7 字幕 0.67 → 1.00，标题 0.58 → 0.75；P6、P10 字幕 0.89 → 0.94。P6、P10 重点字幕和计数器的小幅下降（各差 1 项）是相邻字幕变化引起的 OCR 波动：它们的样式与之前逐字节相同。
- **对比度（WCAG 2.x；括号内为 libass 以 TV 范围绘制颜色时的值）**：study 白字与描边 6.2～7.5（5.1～6.2），标题文字与框 16.3（11.9），corporate 白字与框 17.2（12.5），药丸框文字 17.1（12.5）。

限制：参考视频是横屏长视频，按与画面宽度的比例换算为竖屏 Shorts。为优先保证缩小时的可读性，没有使用参考中的白色内描边和彩色填充字幕。variety 和 study 的演出字幕现在会在开始时刻直接显示，不再缩放。study 中由 AI 选定的强调短语仅在文本长度和显示时长足够时先显示前半部分，并在 0.8 秒后显示全文。corporate 的淡入淡出及其他模板的原有行为保持不变。

## 24. 按参考短视频的实测让短视频（P12）更醒目

把参考短视频的"醒目程度"变成数值，并反映到 P12 的外观、结构和声音上。不是凭印象：用同一把尺子测量参考视频和应用的输出，缩小差距后再测一次。

### 调查（原始素材与方法）
- **素材**：QuizKnock 的短视频 10 条（36〜121 秒）和 Snow Man 官方频道的综艺类短视频 10 条（31〜60 秒；舞蹈和歌曲宣传属于不同类型，已排除）。仅为测量下载到临时文件夹，未放入仓库，只保留数值。
- **方法**（[spikes/25-shorts-style.cs](../../../spikes/25-shorts-style.cs)）：以 2 fps 抽帧，用 Windows OCR（日语）测量文字行、字高、位置和颜色。镜头切换用 ffmpeg `scdet`，声音用 `ebur128` 和 `silencedetect`。字高是 OCR 的值，应用的输出也用同样方法测量，因此无需换算字体。
- **剪辑师的做法**（公开信息调查）：据 QuizKnock 剪辑师的采访，短视频最重要的是"不让观众感到无聊"，字幕"一人一色"，看点处特写与全景交替，并叠加音效。未找到 Snow Man 剪辑方法的一手资料，因此只以实测为依据。

### 结果（中位数；应用为 talk、duo、motiv 三条，见下方验证）

| 指标 | QuizKnock | Snow Man | P12 修改前 | P12 修改后 |
|---|---|---|---|---|
| 有文字的帧 | 97% | 59% | 93% | 95% |
| 顶部（高度的 25% 以内）有文字的帧 = 标题条 | 93% | 20% | 91% | 95% |
| 开头 2 秒内有文字 | 100% | 100% | 100% | 100% |
| 字幕字高（OCR，px） | 69 | 94 | 48 | 68 |
| 帧内最大字高（px） | 102 | 105 | 49 | 85 |
| 每帧文字行数 | 2.7 | 1.7 | 2.3 | 2.1 |
| 字幕条出现次数（次/分） | 55 | 53 | 51 | 49 |
| 综合响度（LUFS） | -14.1 | -19.5 | -14.0 | -14.0 |
| 时长（秒） | 54 | 52 | 29 | 29 |

由此可见：
- "醒目"来自**始终显示在顶部的标题条**（QuizKnock 93%）、**大字幕**（约为修改前的 1.4 倍）和**最大文字的尺寸**。剪辑速度（ASL 3.5 秒）和出现频率在修改前就已相近。
- Snow Man 不常驻标题条（20%），核心是按说话人区分颜色的大号发言字幕（94 px）。两者的共同点是大字幕和开头 2 秒内的文字。

### 修改（`telop.look = "short"`，P12 1.1.0；其他模板不变）

| 项目 | 内容 |
|---|---|
| 标题条 | 把 AI 的标题（headline）以红底白字、白框显示在顶部，**从第一帧到最后**（150 px，按宽度缩小）。固定在顶部安全区域的边缘，不移动；只在脸位于标题条下方的镜头中不显示（剪辑师不会移动标题条）。所有镜头都重叠时不显示 |
| 大标题 | 开头的钩子（hook）在标题条下方以 180 px 黄色、白色内描边、黑色外描边显示 2.5 秒 |
| 字幕 | 112 px（原 78），长体 90%，每行 11 字，**按说话人的填充色**（黄、浅蓝、浅绿），黑色描边及其外侧更宽的黑边（下层）和模糊光晕。字幕保持逐字 |
| 关键语 | 强调、吐槽、拟声词放大（200、170、160 px），**一次只显示一个**。脸旁没有位置时，不删除，而是缩小到 0.8、0.65、0.5 倍（最小 48 px）再放置；不会挤到标题条下面 |
| 声音 | 音效改为 heavy（在大标题、强调、吐槽出现时） |
| AI 指示 | 标题为 10 字以内的企划名、问题或情况（如"〇〇クイズ""ガチ反省会"），大标题为 8 字以内最有力的一句。两者都用转写中的词语生成 |

### 验证
- **用同一把尺子重新测量**：修改前（git worktree 中的 HEAD）和修改后，[spikes/26-short-render.cs](../../../spikes/26-short-render.cs) 用相同输入导出 P12。输入是两人对话的音频，配以 ① 测试图案（色彩丰富的背景）、② 两张 NASA 肖像照并排的横屏画面（[spikes/faces](../../../spikes/faces)，使用应用的人脸检测）、③ 一条真实的竖屏自拍，共三种。如结果表所示，文字大小和标题条已进入参考范围。
- **缩小后的可读性（第三方：Windows OCR）**：把导出的视频缩小到 Shorts 列表的大小（宽 270 px）后再 OCR，比较计划字幕中被读出的字符比例。修改前 76% → 修改后 **83%**（talk 84→89%，duo 79→87%，自拍 68→71%）。中间方案被 OCR 否决：
  - 把字幕中的强调词标红：自拍中 68→56〜59%（"日本語"被读成"五ロ"），加白描边也没有改善。强调词会作为大号强调字幕另行显示，因此字幕内不改颜色。
  - 参考视频那样的"深色填充＋白描边"字幕：整体 60%（缩小后细的填充会糊掉）。
- **发现并修复的问题**：在自拍中，被脸挤上去的强调字幕画在了标题条下面（通过 OCR 比对发现）。现在先放置标题条，并在其显示的镜头中作为占用区域。
- **自动测试**（[ShortPresetTests.cs](../../../tests/VideoCreator.Tests/ShortPresetTests.cs)）：标题条从 0 秒开始（其他模板仍从 2.5 秒开始）；只在脸位于其下方的镜头中不显示；关键语缩小以避开人脸；不会挤到标题条下面（已确认修复前会失败）；按说话人填充；libass 的实际绘制在条带和安全区域内。510 项测试中 509 项通过（1 项照旧跳过）。

限制：参考只有 20 条，混有频道的习惯。由于说话人颜色，彩色字幕的比例高于参考（34〜64%）。在脸非常大的自拍中，关键语可能因没有位置而被省略（标题条在 56% 的帧中显示）。真正的评价是发布后 YouTube 分析中的"未被划走的观看比例"，应用无法测量。

## 25. 按参考视频的实测调整综艺的“编辑一句话”和转场卡（P3）

字幕（说出的原话）保持不变；编辑加入的文字（吐槽文字）以及转场卡和吐槽卡按两条参考视频的实测调整。只有 P3（1.4.0）改变。

### 调查（原始素材与方法）

- **素材**：超特急官方频道「超チューバー」的[雪山一镜到底 MV 拍摄幕后（40 分钟）](https://www.youtube.com/watch?v=_WbTsHBuX7E)和[LINE 理解度测试（21 分钟）](https://www.youtube.com/watch?v=QoK7dnyVsW8)。仅为测量下载到临时文件夹，不放入仓库，只保留数值和短字符串。
- **方法**：[spikes/28-variety-telops.cs](../../../spikes/28-variety-telops.cs) 以 4 fps 抽帧做 Windows OCR（日语），逐行记录框、字高和颜色。[spikes/28-variety-telops.py](../../../spikes/28-variety-telops.py) 把各帧的行连接成文字的出现到消失，并分类：红框中的文字 = 编辑一句话，与转写一致的文字 = 字幕。发言时间来自 Azure AI Speech 快速转写（逐词），镜头切换来自 ffmpeg `scdet`，卡片是画面几乎全为单色的帧。
- **第三方线索**：YouTube 的“最常重播的部分”和约 2,200 条评论。提到剪辑的评论中点赞最多的，是关于红框编辑一句话的评论（205、150、107）。对白色卡片有“夜里看太刺眼，希望换成柔和一点的颜色”的请求。

### 结果（中位数；卡片为全部 18 张）

| 指标 | 雪山 | LINE | P3 修改前 | P3 修改后 |
|---|---|---|---|---|
| 一句话的频率 | 1.52 次/分（最密的 30 秒内 4 次） | 1.48 次/分（同为 4 次） | 每条最多 4 个，间隔 1.5 秒 | 每 7.5 秒最多 1 个（1～6 个），间隔 5 秒 |
| 字数 | 7 | 6 | — | AI 文本为 8 |
| 显示时间 | 2.5 秒 | 2.25 秒 | 1.4 秒 | 2.4 秒 |
| 发言结束后 | 0.66 秒（36% 在 0.3 秒内的切换处出现） | 0.59 秒（52%） | 0 秒 | 0.2～1.5 秒后的切换处，没有则 0.6 秒 |
| 句末「。」／「！」 | 79%／0% | 77%／0% | AI 文本 0%／100% | AI 文本 99%／0% |
| 位置 | 84% 在右侧 1/3，下方 | 97% 在右侧 1/3，下方 | 居中 | 安全区右边缘 |
| 大小（相对字幕） | 1.28 倍 | — | 1.45 倍（180 px） | 1.29 倍（160 px） |
| 卡片 | 白色、2.50 秒、无声（比之前低 30 dB）、10 张 | 相同、8 张（7 个章节边界中有 4 个在其前 3～4 秒） | 紫色面板、倾斜的黄字、BGM 和音效 | 米白色、深色静止文字、无声、每条最多 1 张 |
| 卡片句末「。」／「？」／「！」 | 83%／17%／0%（两条共 18 张） | — | AI 文本 0%／18%／96% | AI 文本 96%／4%／0% |

结论：娱乐性的强度不是来自“更大、更花哨”，而是来自**出演者的大嗓门（彩色字幕）与稍微抽离的编辑冷静一句话（红框、以「。」结尾）之间的落差**，以及**无声白卡制造的“间”**。

### 修改（P3 1.4.0；其他模板不变）

| 项目 | 内容 |
|---|---|
| 一句话的文字 | AI 指示改为“编辑的冷静一句话”：感想与吐槽（约 6 成）、给人物或状况起名的名词结尾（约 3 成）、装傻的疑问（约 1 成），5～10 字，不用「！」。AI 以「！」结尾的日语改为「。」（`TsukkomiService.Deadpan`） |
| 一句话的时间 | 在发言后的切换处（0.2～1.5 秒后）或 0.6 秒后出现，显示 2.4 秒。若落在说话人强调文字的前一刻或期间，则等强调结束（发言后 2.8 秒以内 = 实测第 90 百分位），等不到就不显示（不删除强调）。与前一句相隔不足 5 秒则不显示（实测第 10 百分位 5.5 秒） |
| 一句话的外观 | 红框白字 160 px（字幕 124 px 的 1.29 倍），对齐安全区右边缘；为避开人脸而移动时也以右边缘为基准 |
| 卡片 | `scene_cards.look = "pause"`：米白色（#F2EFE8，比参考的纯白柔和，与文字对比度 14.7:1）配深色文字（大小接近字幕，不倾斜不弹跳），没有卡片音乐和音效，正文 BGM 也停止。文字为编辑一句话（「。」，只有疑问用「？」）。短视频的转场卡最多 1 张（`scene_cards.max`）。带图片的卡片会完整显示图片，不裁剪；带白色描边的文字放在图片之外（横屏在下方，竖屏在上方），不会遮挡角色的脸 |
| 其他模板 | `scene_cards` 默认是原来的 `pop`（最多 3 张），不变 |

### 验证

- **用同一把尺子重新测量**：在 [spikes/26-short-render.cs](../../../spikes/26-short-render.cs) 中加入固定吐槽（`tsukkomi` / `cards`），由同一输入导出修改前（git worktree）和修改后的 P3，用 spike 28 的 OCR 和另行获取的 Azure 转写测量。一句话显示 1.1 → 2.4 秒，发言结束后 1.53 → 0.54 秒，横向位置（中心）0.48 → 0.74。
- **AI 文本（第三方 = 实际的编辑）**：[spikes/29-tsukkomi-eval.cs](../../../spikes/29-tsukkomi-eval.cs) 把参考视频的转写每 60 秒（60 个区间）做成应用的字幕，让真实 LLM 用修改前和修改后的指示生成（上表的“AI 文本”）。[spikes/30-card-eval.cs](../../../spikes/30-card-eval.cs) 在 18 张真实卡片的位置各生成 3 次。
- **发现并修复的问题**：推迟一句话后，若落在说话人强调文字的前一刻，“一次一个”的规则会删除强调（导出中强调 8 → 7）。加入等强调结束的规则，并用修复前会失败的测试确认。卡片文字在字幕规整时丢了「。」，因此只有卡片保留句末「。」。
- **可读性（Windows OCR，缩到 270 px 宽）**：一句话的召回率保持 1.00（180 → 160 px 也未下降）。
- **其他模板**：从同一计划导出修改前后的 ASS 逐字节比较。P2、P4～P13 一致；P1 只有未使用的吐槽样式行改变。
- **自动测试**（[V11Tests.cs](../../../tests/VideoCreator.Tests/V11Tests.cs)、[VarietyTests.cs](../../../tests/VideoCreator.Tests/VarietyTests.cs)、[RenderingTests.cs](../../../tests/VideoCreator.Tests/RenderingTests.cs)）：一句话的时间、间隔、不删除强调；右边缘的实际渲染；卡片米白底、深色文字、无声（比正文低 30 dB 以上）的实际渲染；只有 P3 是无声卡片。共 558 项中 557 项通过（1 项照旧跳过）。

限制：AI 放置一句话的位置与实际编辑位置的一致率，修改前 0.10、修改后 0.09（随机时刻为 0.08），几乎等同偶然。编辑是看着表情和动作加入的，仅凭转写无法选出。笑声等较大非语音声音附近的比例也只有 43～48%（偶然的 1.2～1.7 倍），作为线索太弱，没有采用。位置由人在确认画面中决定（批准前不能导出 H-08）。参考是同一频道的两条视频，字幕的说话人颜色因视频而异（彩色字幕雪山 59%、LINE 16%），且 8 人的声音在说话人分离中合并成 1 人，因此没有改字幕颜色。手写风字体和吉祥物没有附带（注册为卡片图片即可使用）。

## 26. 演示视频（P14）：只从录屏中截取现场演示，并加上 STEP、操作框、快进和总结

需求：用真实录制或屏幕捕捉制作带讲解的演示视频。"演示视频"模板为默认，只保留现场演示，并加上概要、操作框、STEP 讲解、快进和总结。此前的模板中虽有处理录屏的 P10（屏幕＋画中画），但没有只截取演示、对等待时间快进或显示 STEP 的功能。

- **作为出发点的原始素材**：录屏的像素差（`ScreenActivity`，2 fps，发生变化的矩形）和转写的单词时间。不使用 AI 摘要或选择结果（相同输入每次结果相同）。
- **第三方线索**：对实际渲染的视频解码后的像素，以及用 ffprobe 测得的时长。字幕绘制以 libass 实际画出的结果确认。

### 变更（P14 1.0.0。其他模板不变）

| 项目 | 内容 |
|---|---|
| 区间 | 持续 2 秒以上的活动算作操作，从第一次操作前 4 秒到最后一次操作后 6 秒生成一个候选（`DemoPlanner.Spans`）。位于单词中间的切点移到较近的单词边缘。两次操作相隔超过 45 秒时，发言不足 15% 视为同一演示的等待，在交谈则作为不同候选 |
| 快进 | 无发言的等待达到 3 秒（操作期间为 10 秒）即以 2～8 倍播放，时长超过上限（180 秒）时提高到 16 倍、32 倍。发言及其前后 0.5 秒保持 1 倍，不足 10 秒的无声操作也保持 1 倍（含前 0.5 秒、后 1 秒） |
| STEP | 取自以"首先""接下来""最后"等开头的句子、快进之后的第一句、整个画面变化之后的第一句，间隔至少 10 秒，最多 8 个。标题是去掉句首连接词的第一个分句（不添加未说过的词） |
| 叠加图形 | 概要（第一次操作之前）、左上角的"STEP n/N"和标题、操作框（黄色；整个画面变化时和快进期间不显示）、右上角的"快进 ×N"、总结（结尾几秒）。这是追加到字幕 ASS 的图形，画面、音频和需要批准的内容都不变（`AssWriter.Demo.cs`） |
| 接入 | `planner: "demo"`。使用与 P10 相同的录屏分析，不使用 AI 选择。没有操作的录屏返回 E-DEMO-NOOPS，没有分析结果的重新规划返回 E-SCR-NOSCREEN。不能用于前后篇分割 |

### 验证

- **有已知答案的合成录屏**（[DemoTemplateTests.cs](../../../tests/VideoCreator.Tests/DemoTemplateTests.cs)）：在 90 秒录屏中，于 10～26 秒和 60～70 秒输入文字。截取从操作前 4 秒开始、到操作后 6 秒结束，开头的介绍（1～4 秒）和结尾的致谢（80～83 秒）不会进入。等待（26～60 秒）只有一处被加速 8 倍，有发言的片段保持 1 倍，任何片段边界都不在单词中间（H-06）。
- **实际渲染的像素**：对实际经过分析、规划和渲染的视频解码，在像素中确认了概要和总结的深色面板、左上角的 STEP 标签、围住输入位置的操作框轮廓，以及右上角快进标记的黄色。时长与计划相差在 0.3 秒以内。
- **边界测试**：两次操作相距较远且其间有闲聊时为 2 个候选，其间是无声等待时为 1 个。仅一次指针抖动不算操作。整个画面的变化（切换窗口）不显示操作框。1600 秒的录屏（等待 1460 秒）把倍率提高到 16 倍后收进 180 秒。
- **发现并修复的问题**：最初把所有 3 秒以上的无声都快进，导致两句话之间的输入操作也变成 5 倍。现在无声操作只在 10 秒以上才快进，较短的保留前后片刻。操作框随每个输入的字符变大而多次切换，因此现在在不超过画面 12% 时作为一个框扩大。
- **其他模板**：全部 671 项测试中 670 项通过（1 项因缺少 LibreOffice 而跳过）。

限制：区间和 STEP 仅由像素变化和发言时间决定，因此不改变画面的操作（仅语音说明）不算操作。STEP 标题是所说内容的第一个分句，不是摘要。操作框是发生变化的矩形，不是点击的确切位置。画面和声音是不同文件时，需要指定音频来源。

## 27. 用大号字体的字幕和音效自动强调吐槽的喊声（P1・P3）

需求：在说话人吐槽（ツッコミ，如「なんでやねん」「多すぎだろ」）的瞬间，改变字幕的字号和字体，并与音效一起自动强调（参考：[じんだい、思い出の定食屋に行く。](https://www.youtube.com/watch?v=TTu8AYgx1B4)）。这与 §25 的编辑者一句话（红框）不同，改变的是**说话人自己的字幕**。

- **作为出发点的原始素材**：与字幕关联的单词（`source_word_ids`）及其时间、说话人，以及每 100 ms 的响度（`signals`）。不使用 AI 判断（相同输入结果始终相同）。识别结果中不会出现「！」，因此也不使用标点。
- **参考视频**：本次未获取或测量（使用条款）。大小采用 §25 从 2 个参考视频实测的「吐槽文字与字幕之比 1.28」。

### 变更（P1 1.3.0・P3 1.5.0。其他模板不变）

| 项目 | 内容 |
|---|---|
| 判定 | 对每条字幕，将其单词的平均响度与同一说话人的中位数比较（忽略 −60 dB 及以下的静音）。只选择吐槽词（以「いやいや」「なんで」「マジか」开头、以「だろ」「かよ」「すぎ」结尾、包含「どういうこと」「何それ」「知らんがな」等，3 字以上）同时出现在字幕和实际发话中且 +3 dB 以上的字幕。仅凭音量不会选中（大声的「本当にすごい」是惊讶，不是吐槽）。单独的「いや」（「いやこれはすごい」）和「…んじゃないか」（建议）不算吐槽词。附和（「はい」「なるほど」等）、以口头禅开头的句子、礼貌句尾（「…ですね」「…ます」）除外。按音量从大到小，间隔 4 秒以上，每 15 秒最多 1 个（1〜8 个）（`ShoutDetector`） |
| 外观 | 字幕改为 1 行，使用随附的粗体字体 Dela Gothic One 192 px（字高与字幕字体 160 px 相同 = 字幕 124 px 的 1.29 倍）。没有该字体、字体中缺字或非日语视频时，使用字幕字体 160 px。说话人颜色和字幕位置（底部）不变。1 行放不下的字幕（P3 最多 6 字）不放大，并在备注中说明原因 |
| 音效 | 在字幕开始处加「hit」（−3 dB）。0.25 秒内已有其他音效则不添加。音效为「无」的模板中没有声音 |
| 重叠 | 与强调、吐槽、拟声词字幕同时出现的字幕不放大（备注中说明原因） |
| 确认画面 | 字幕详情中的「作为吐槽强调」开关（编辑操作 `set_shout`）。打开时添加音效，关闭时移除 |
| 分发 | `scripts/get-tools.ps1` 获取字体（SIL Open Font License 1.1），并随附在单文件版中 |
| 其他模板 | 仅限 `telop.types` 中含 `shout` 的综艺外观（P1・P3）。在其他外观中指定 `shout` 会在预设验证中被拒绝 |

### 验证

- **实际渲染（libass）**：在 P3 上绘制「なんでやねん」，字高从字幕的 79 px 变为 106 px（1.34 倍），底部差在 24 px 以内，位于安全区域内，H-05 通过（[ShoutTests.cs](../../../tests/VideoCreator.Tests/ShoutTests.cs)）。也通过实际渲染测得 Dela Gothic One 192 px 与字幕字体 160 px 的字高相同。
- **误检（第三方 = 真实对话）**：对用户的真实对话（对谈 9 个部分和短视频候选 3 个，5,458 条字幕）以 P1・P3 执行与计划相同的判定。第一版选中了「バラバラ」（实际发话为「バラバラですね」，+10.6 dB），因此改为根据实际发话而非字幕文字判定，排除礼貌句尾，并要求吐槽词 3 字以上。下一版中「发话开头 +9 dB 以上即使没有吐槽词也选中」的条件被非吐槽的「それぞれ」（+11.0 dB）满足（只是因为该字幕被停用才没有选中），因此删除了该条件。匹配吐槽词的字幕有 13 条，其中 12 条是表示建议的「…んじゃないか」和单独的「いや」，因此将它们从吐槽词中去除（剩下的 1 条是引用「何言ってんのって思わ」，−2.9 dB）。选中的字幕为 0 条。
- **已知答案的合成对话**：选中大声的吐槽；不选没有吐槽词的大声、小声的吐槽、附和、「なんですよね」、礼貌句尾、2 字的「いや」、4 秒内的第二个，以及与强调字幕重叠的字幕。在两人的对话中，选中离麦克风较远的搭档的吐槽（比整体低 1 dB，比本人中位数高 5 dB），不选被吐槽一方兴奋的大声（+12 dB，没有吐槽词）。
- **其他模板**：在 P4 中，`Shout` 字幕与普通字幕生成逐字节相同的 ASS。

限制：阈值和吐槽词是为了让非综艺对话不出现误检而设定的，未测量综艺真实吐槽的召回率。不在吐槽词列表中的说法（包括没有词的喊叫）不会选中。长字幕中间的吐槽无法发现，7 字以上的字幕不放大（缩小就起不到强调作用）。修改字幕文字后不会重新判定（请用确认画面的开关修正）。

## 28. 在项目中编辑已有视频（不分析的编辑・删除区间・字幕颜色・AI 编辑建议）

请求：让用户可以选择分析或完全不分析来编辑已有视频。删除指定的开始〜结束区间，修改字幕・字幕条的文字和颜色，并让可用的 LLM 提出剪辑点和编辑建议，连同理由显示在画面上。不增加新画面，而是加到项目的“检查・修改”中。

- **作为出发点的原始素材**：素材本身（视频和音频的长度）、转写的句子（`transcript.sentences` 的 id 和时间）、剪辑计划的字幕条、正片范围（`body_range`）和插入对应（`InsertMap`）。
- **复用的已有功能**：正片范围的指定、字幕条文字修改（FR-REV-02）、保留修改的计划重建、预览输出、LLM 设置。

### 变更（PRD 1.3.0：FR-REV-16〜19、AT-22・AT-23）

| 项目 | 内容 |
|---|---|
| 不分析 | 编辑设置中的“不分析”对应 `options.skip_analysis`。不进行转写・信号提取・人脸检测・LLM，以素材整体（若指定了正片范围则为该范围）作为正片创建计划。费用估算为 0。短视频・前后篇・画中画・操作说明返回 422 `E-BARE-UNSUPPORTED`（`PipelineRunner`） |
| 删除区间 | `EditPlan.cuts`（`PlanCut`：录制时间轴上的开始・结束、来源、理由）。画面上的秒是正片时间轴，通过 `MasterTime` 换算到录制时间轴保存，因此重建也不会错位。`PlanBuilder` 从正片中去掉删除的区间来创建计划。编辑操作 `cut_range`・`restore_cut` |
| 字幕颜色 | `Telop.color`（#RRGGBB）。编辑操作 `set_telop_color` 修改一个或按类型修改，留空恢复默认。作为 ASS 的文字颜色（`\c&HBBGGRR&`）输出，重建时也保留（`AssWriter`） |
| AI 编辑建议 | `EditSuggester`：把仍在正片中的句子连同 id 交给 LLM，让其以带理由的 JSON 返回删除（句子 id 范围）和文字修改（字幕条 id）。删除对齐到句子边界并加 0.15 秒余量，按 FR-REV-19 的条件验证，不提示的建议连同原因返回。在无法删除区间的计划中不请求删除，即使返回也不提示。`POST /api/editplans/{id}/suggestions`。应用之前不改变计划 |
| 画面 | 不新建画面。编辑设置中的“不分析”，检查・修改中“音频与 BGM”下的“删除区间”和“AI 编辑建议”，检查器中的文字颜色 |
| 翻译 | 为 en・ko・zh-CN 添加新画面的文字和服务器文案 |

### 验证

- **自动测试**：`ExistingVideoEditTests` 的 8 项全部通过（AT-22・AT-23，以及在无法删除区间的计划中不提出删除建议）。
- **实际画面**：用 Playwright（Edge）操作以独立数据文件夹启动的应用。在用“不分析”创建的计划中删除区间并恢复，修改字幕条颜色，并输出预览。
- **实际 LLM（第三方）**：对分析过的 35.6 秒合成语音讲话计划请求建议，6 秒内返回 7 条带理由的建议（文字缺失、口头禅重复等），1 条（文字不变）作为排除项连同原因显示。应用后字幕颜色仍保留，预览也能输出。
- **发现并修复的问题**：最初在无法删除区间的计划中也会出现删除建议，“应用”无法点击却不显示原因。现在不请求删除，即使返回也显示排除原因。
- **其他功能**：全部测试中失败的只有 `TelopLookTests` 的 1 项，变更前就已失败。

限制：不分析的计划没有字幕，因此文字・颜色修改只针对已有的字幕条。AI 建议需要转写。删除区间只适用于有正片范围的计划（系列除外），分析生成的精彩片段计划只会提出文字修改。AI 的文字修改只把数字与发言对照，因此改写的内容（把口头禅换成别的话等）需要人工确认。

## 29. 在“检查・修改”中手动修改场景切换的位置

需求：希望在“那么，接下来”这类发言处切换场景；没有自动插入时，可以手动插入并修改时机。

- **作为起点的原始素材**：转写的句子和词的时间（`transcript.sentences`・`words`）、剪辑计划的正片（`timeline` 片段及录制时间）和插入（`inserts`）。
- **复用的已有功能**：转场卡片（`InsertPlanner`）、卡片的启用・停用（`set_insert_enabled`）、沿用修改的重新生成（`PlanEditor.Reapply`）、AI 编辑建议（`EditSuggester`）、“检查・修改”的“删除区间”界面。

### 变更（PRD 1.3.1：FR-REV-20、AT-24）

| 项目 | 内容 |
|---|---|
| 切换的记录 | `EditPlan.switches`（`PlanSwitch`：id、切换后内容开始的录制时间、来源 `user`・`cue`・`ai`、理由）。在该位置分割正片并放置卡片（`sw1`…），不删减画面 |
| 位置对齐 | `SceneSwitches.Snap`：1 秒内句子开头之前（与前一句间隔的一半，最多 0.3 秒），否则为词的开头。正片开头和结尾 1 秒内、距其他卡片 1.5 秒内附理由拒绝 |
| 候选 | `SceneSwitches.Candidates`：以转换话题的词语（ja・en・zh・ko，跳过开头的“嗯”等）开头且附近没有卡片的句子。`GET /api/editplans/{id}/switch-candidates` |
| 编辑操作 | `add_switch`・`move_switch`・`remove_switch`。自动卡片在移动・删除时只被停用，移动时放置相同文字的手动切换 |
| 重新生成 | 在 `PlanEditor.Reapply` 最后用 `SceneSwitches.Restore` 按录制时间重新放置。发言被删除的切换会被去掉 |
| AI 建议 | 在 `EditSuggester` 中增加 `switch`。让其返回新话题第一句的 id；正片中没有的句子・开头和结尾・靠近已有卡片或其他建议的附理由不予提示。传给它的转写中，已有卡片的句子标上“[切り替え済み]” |
| 界面 | 不新增界面。在“音频与 BGM”的“删除区间”和“AI 编辑建议”之间加入“场景切换” |

### 验证

- **自动测试**：`ExistingVideoEditTests` 中切换相关的 12 项（词语判定 8 项、候选与添加、移动与删除、重新生成、AI 建议）通过。
- **实际 API 和界面**：在用单独数据文件夹启动的应用中，确认了添加・过近位置的 422・移动・删除区间后仍留在同一发言之前・删除。用 Playwright（Edge）确认了从候选添加、在播放位置添加、移动、无效时间和服务器拒绝的提示、删除、没有转写的计划的提示。

限制：候选通过转换话题的词语列表查找，因此不使用这类词语而转换话题的地方，需要 AI 建议或手动插入。卡片文字为默认固定短语，要修改请使用字幕文字修改。

## 30. Windows ARM64 上的语音清晰化

有兼容的 NVIDIA GPU 时使用原生 CUDA 13.4，CPU 优先使用原生 `env-arm64-cpu`。CPU 环境不依赖 torchaudio，使用可以加载 Sidon TorchScript 的 PyTorch 2.15.0（2.16.0 ARM64 CPU wheel 没有 `torch.jit.load`）。原生 CPU 环境准备失败时记录原因并切换到 x64 模拟，保留已有环境与音频缓存。

共用 DSP 使用 PyTorch，仅 Sidon 高通滤波器的反馈部分用已有的 NumPy 依赖保持 FP32 舍入顺序。

按照[基准测试步骤](../../../audio-repair/bench/README.md)，在 Windows 11 ARM64 / RTX Spark N1X（CC 12.1，驱动 621.47）上评估了合成音频。

| 条件（热运行，FP32） | 清晰化总 RTF | 降噪 RTF | 峰值预留显存 |
|---|---:|---:|---:|
| CUDA，60 分钟单声道，不用 Sidon | 0.0256（92.27 秒） | 0.0209 | 1,674 MiB |
| CUDA，电话频带 60 秒，使用 Sidon | 0.1422 | 0.0198 | 4,820 MiB |

- 在五个 60 秒条件（风扇加嗡声、人群声、混响、电话频带、无噪声）下，CUDA 对比改动前的 x64 CPU 输出满足 E-1～E-3。最小参考波形 SI-SDR 为 103.98 dB（门槛 40 dB）。五个条件及 60 分钟音频的重复运行输出哈希一致。改动后的 x64 CPU 输出在五个条件下也与原输出逐位一致。
- 原生 ARM64 CPU 在五个条件下也均通过 E-1～E-3（最低 115.51 dB），重复运行的输出哈希相同。不使用 Sidon 时的热运行 RTF 为 0.62～0.65，使用 Sidon 的电话频带为 1.64。应用的首次准备通过，不含模型缓存的 `env-arm64-cpu` 占用 579 MiB。
- 在同一设备上用 4 个线程运行 60 秒风扇加嗡声条件，两次热运行的平均 RTF 在 x64 模拟下为 0.383 → 0.345、在原生 ARM64 下为 0.451。这个条件中，原生 ARM64 耗时为更新后的 x64 模拟的 1.31 倍。
- 限制 CUDA 显存后，验证了批量从 19 降到 9 继续执行，以及 Sidon 显存不足时从头在 CPU 处理整个文件。后者的电话频带输出也符合 E-1～E-3。
- 尚未在 Snapdragon X Elite 上比较性能，也未在物理 4 GiB GPU 上验证。上述结果不保证其他硬件的速度或内存用量。
