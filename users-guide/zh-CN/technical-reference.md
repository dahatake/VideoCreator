# 面向软件工程师的技术参考

<!-- language-nav -->
[日本語](../technical-reference.md) | [English](../en/technical-reference.md) | [한국어](../ko/technical-reference.md) | [简体中文](technical-reference.md)
<!-- /language-nav -->

[开始使用](start.md) / [指南目录](README.md) / [详细概览](overview.md) / [工程师参考](technical-reference.md)



[应用 README](start.md) / [指南目录](README.md) / [快速入门](quickstart.md) / [界面说明](screens.md) / [遇到问题](troubleshooting.md) / [配置与 API](configuration-api.md) / [验证与维护](verification.md)

对象为当前 C#/.NET 10 实现。它不是通用视频编辑库或多用户服务，而是 Windows 上面向单个用户的本地 Web 应用。设计需求见 [PRD](docs/PRD.md)，历史实测见[实现报告](docs/IMPLEMENTATION.md)。不要将历史验证结果用于证明最新条件已通过。

## 1. 组件架构

![实现组件与本地／外部边界](images/components.svg)

| 层 | 职责与实现入口 |
|---|---|
| Browser UI | [index.html](../../src/VideoCreator.App/wwwroot/index.html)、[app.js](../../src/VideoCreator.App/wwwroot/js/app.js)、[app.css](../../src/VideoCreator.App/wwwroot/css/app.css)。Vanilla ES modules、Fluent Web Components v3、哈希路由 |
| Hosting / HTTP | [Program.cs](../../src/VideoCreator.App/Program.cs)。Kestrel 使用 IPv4 回环、Host 验证、自定义标头、异常处理、CSP。不是带身份验证的公开服务器 |
| API | [Api.cs](../../src/VideoCreator.App/Api.cs)。输入验证、CRUD、批准、批量受理、预览与导出入口 |
| Runtime | [Runtime.cs](../../src/VideoCreator.App/Runtime.cs)。根据配置构建 FFmpeg、Store、Presets、ASR、LLM、音频与人脸服务。LLM 可运行时修改 |
| Background work | [JobQueue.cs](../../src/VideoCreator.App/JobQueue.cs)。单 worker 串行处理生成和最终导出，维护 SSE JobEvents 与导出状态 |
| OS integration | [FolderPicker.cs](../../src/VideoCreator.App/FolderPicker.cs)、[ProjectDeletion.cs](../../src/VideoCreator.App/ProjectDeletion.cs)、[ProjectsLocation.cs](../../src/VideoCreator.App/ProjectsLocation.cs)。文件夹选择、回收站、迁移与恢复 |
| Optional work | [SceneCardService.cs](../../src/VideoCreator.App/SceneCardService.cs)、[BrandKitWorker.cs](../../src/VideoCreator.App/BrandKitWorker.cs)。卡片提取与注册视频画质提升 |
| Pipeline | [PipelineRunner.cs](../../src/VideoCreator.Core/Pipeline/PipelineRunner.cs)。各阶段执行、缓存、进度、渲染、QA、产物 |
| Media / analysis | [MediaProbe](../../src/VideoCreator.Core/Media/MediaProbe.cs)、[SignalExtractor](../../src/VideoCreator.Core/Signals/SignalExtractor.cs)、[AudioSync](../../src/VideoCreator.Core/Audio/AudioSync.cs)、[FaceService](../../src/VideoCreator.Core/Faces/FaceService.cs)、[ScreenActivity](../../src/VideoCreator.Core/Media/ScreenActivity.cs) |
| ASR / selection | [AzureFastTranscriber](../../src/VideoCreator.Core/Asr/AzureFastTranscriber.cs)、[Providers](../../src/VideoCreator.Core/Selection/Providers.cs)、[SelectionService](../../src/VideoCreator.Core/Selection/SelectionService.cs)、[CandidateValidator](../../src/VideoCreator.Core/Selection/CandidateValidator.cs) |
| Planning | [PlanBuilder](../../src/VideoCreator.Core/Planning/PlanBuilder.cs)、[Solver](../../src/VideoCreator.Core/Planning/Solver.cs)、[Planners](../../src/VideoCreator.Core/Planning/Planners.cs)、[ScreenPlanner](../../src/VideoCreator.Core/Planning/ScreenPlanner.cs)、[Series](../../src/VideoCreator.Core/Planning/Series.cs)、[TelopBuilder](../../src/VideoCreator.Core/Planning/TelopBuilder.cs) |
| Rendering / QA | [Renderer](../../src/VideoCreator.Core/Rendering/Renderer.cs)、[AssWriter](../../src/VideoCreator.Core/Rendering/AssWriter.cs)、[QaEngine](../../src/VideoCreator.Core/Qa/QaEngine.cs)、[RenderProvenance](../../src/VideoCreator.Core/Rendering/RenderProvenance.cs) |
| Storage / schemas | [Store](../../src/VideoCreator.Core/Storage/Store.cs)、[Models](../../src/VideoCreator.Core/Models/Models.cs)、[Json](../../src/VideoCreator.Core/Json.cs)、[Preset](../../src/VideoCreator.Core/Presets/Preset.cs) |

App 和 Tests 为 `net10.0-windows`，Core 为 `net10.0`。[App csproj](../../src/VideoCreator.App/VideoCreator.App.csproj) 使用 Windows Forms。Core 的 [csproj](../../src/VideoCreator.Core/VideoCreator.Core.csproj) 引用 DirectML 的 ONNX Runtime 等，不应仅根据 Core TFM 就认为全部功能跨平台。

## 2. 生成与导出流程

![处理与验证流水线](images/pipeline.svg)

1. **导入**：检查存在、格式、时长，生成 SHA-256、代理和分析用音频。多素材处理音频基准、同步和角色。
2. **转写**：从 ITranscriber 获取词、句子、说话人和时间。词典作为短语列表传入，有缓存则复用。
3. **信号分析**：镜头、100ms 音量、静音、事件，也作为没有 LLM 时的筛选依据。
4. **候选筛选**：代码验证、修正 IHighlightSelector 结果并去重。长视频分块并基于信号筛选，必要时重新排名。没有结果则回退到信号筛选。
5. **规划**：Solver 生成片段，按预设应用 speech / switch / speed / beat / screen、系列、人脸跟随、屏幕文字、音频、插入物及屏蔽词。
6. **预览**：依据编辑计划渲染，按阶段保存 QA，显示最多 3 个候选（短视频最多为指定的数量）。
7. **编辑**：通过 PlanEditor 等更新计划、保存历史并重跑计划 QA。显式更新预览，修改计划使候选批准指纹不匹配。
8. **最终输出**：先检查计划硬性 QA。以 Canvas（竖屏 1080×1920／横屏 1920×1080）合成、调整音量、执行最终 QA。仅全部硬性结果 pass 时确定发布输出，并生成 SRT、ASS、计划、缩略图与元数据。

横屏“聚焦人物”默认关闭。[SpeakerFaceAnalysis](../../src/VideoCreator.Core/Faces/SpeakerFaceAnalysis.cs)在本地比较两个稳定的人脸位置与多个较长发言期间的嘴部运动，仅在证据充分一致时对应左右人物与说话人。不检测视线或身份，运动也可能误判。[PeopleReframe](../../src/VideoCreator.Core/Planning/PeopleReframe.cs)规划一至三人的画面及两人时较长发言的推近，三人时不推近而完整收入所有人；证据不足、四人以上、屏幕素材或画中画等保留所有人或原画面。位于人物身体或手可及范围内、置信度较低的人脸候选（手势被误检为人脸）不计入人数，但与人脸不重叠、大小相近的相邻人脸无论多近都作为另一人保留；较短或证据不足的镜头仅在所有人脸都能收入时沿用前后镜头的画面。使用 0.8 秒平滑过渡及基于画质的放大上限；[TelopLayout](../../src/VideoCreator.Core/Rendering/TelopLayout.cs)将人脸投影到调整后的画面。设置仅用于新生成，请在预览中确认构图及说话人对应关系。

**设计边界**：AI 建议区间和文案，Renderer 从已确定计划与素材生成视频。不能仅靠 LLM 提示保证质量约束。源音频含义与权利的最终判断仍由用户承担。

## 3. 数据模型与持久化

| 模型 | 保存与关系 |
|---|---|
| Project | 文件夹、语言、卡片设置；Asset / Rights / Job 的父对象 |
| SourceAsset | 源文件绝对路径、SHA-256、MediaInfo、角色、说话人、同步值 |
| Transcript / Word / Sentence | 缓存 JSON。词 ID 和时间是字幕、剪辑及内容比对依据 |
| SignalSet | 缓存 JSON，含镜头、静音、音量、事件 |
| Job | 生成配置、状态、费用计算、阶段时间、警告、候选 ID |
| Candidate | Job 子对象。筛选区间、原因、得分、EditPlan 与预览 Render ID、批准 |
| EditPlan | Project 子对象。Canvas、Timeline、Telops、Audio、Inserts、Series、Provenance |
| Render | EditPlan 子对象。preview / final、实际文件、Outputs、分阶段 QA、复现记录 |
| BrandKit / BgmTrack / setting | 共享注册或项目音频、保存位置配置 |
| QaRepair / ExportQueue | 用于撤销自动修复的修复前计划、重启后继续的待导出队列 |

Store 是使用 SQLite `docs(kind,id,parent,json,updated)` 的 JSON 文档存储。JSON 按共享 `Json.Options` 使用 snake_case 和字符串枚举。`updated` 保存在可能达数 MB 的 JSON 之后，因此只读取版本或父项的处理通过索引 `ix_docs_version(kind,id,updated,parent)` 完成而不读取正文；编辑计划指纹等由正文求得的值由 `Store.Derived` 按版本（`updated` 与 `Generation`）只计算一次。文件夹文件与 DB 分离，没有仅凭输出 JSON 导入整个项目的 API（从保存文件夹的 `.videocreator` 中保存的状态恢复或导入使用 `POST /api/projects/restore`、`/api/projects/import`）。

缓存位于 DataDir 的 `cache\<素材SHA-256前16字符>`。[PipelineRunner.TranscriptFile](../../src/VideoCreator.Core/Pipeline/PipelineRunner.cs) 将 ASR Name、项目视频语言和词典纳入键，按语言隔离转录（`ja-JP` 为兼容旧键省略语言前缀）。AzureFastTranscriber.Name 是常量，不包含 locale。[Runtime.AsrForLanguage](../../src/VideoCreator.App/Runtime.cs) 负责传递实际识别语言。**仅改变终结点不一定使缓存失效。** 信号使用 `signals.v2.json`，另有人脸、屏幕缓存。新增提供程序／算法须测试键冲突、兼容与失效策略。

素材绝对路径更改使用 [StorePaths](../../src/VideoCreator.Core/Storage/StorePaths.cs) 重新设根。同驱动器 rename，跨驱动器 copy 后核对文件数／大小，再事务更新 JSON 引用。这不等于对全部文件内容进行密码学比对。

## 4. 不可混淆的三个时间轴

![源视频、正文与成品时间轴](images/timelines.svg)

1. **素材／master 时间**：词时间与源视频位置。务必使用 [SourceAsset.CameraTime(masterT, masterId)](../../src/VideoCreator.Core/Models/Models.cs)。基准自身为恒等，仅在无 SyncMap 时采用 `masterT + offset + driftPpm × 10^-6 × masterT`。有映射时使用分段延迟表；`audio-map` 超过1/30秒的阶跃在中点切换，小变化插值。逆变换使用 [PipPlanner.MasterTime](../../src/VideoCreator.Core/Planning/PipPlanner.cs)，固定偏移片段必须在 `SyncJumps` 处分割，不要自行只实现仿射公式。
2. **编辑后正文时间**：累计 Timeline 各片段时长 `(src_out-src_in)/speed`。Telops、SFX、系列章节在此规划。
3. **成品文件时间**：向正文插入 Opening／Card／Closing 后，用 [InsertMap](../../src/VideoCreator.Core/Planning/Packaging.cs) 转换。开始时间与插入点相同时在插入后，结束时间相同时在插入前。

例如正文 2 秒处插入 2 秒 Opening，6 秒处插入 1 秒 Card，正文 6 秒开始的字幕在成品 9 秒开始。跨卡片字幕拆分渲染，卡片上不显示。不能用插入物时间相加替代片段加速和摄像机同步。

## 5. 批准、QA 与可复现性契约

- `CandidateApproval` 记录批准人、时间及 `EditPlanFingerprint.Of(plan)` SHA-256，不是签名或用户认证。
- 批量受理先验证所有候选归属、批准、指纹、处理状态和计划 QA；任一不可则不启动。受理后的队列使用已批准快照。
- 检查界面的直接 render API 同样必须批准候选。[Api.cs](../../src/VideoCreator.App/Api.cs) 与批量导出依相同顺序检查：未批准（409 `E-NOT-APPROVED`）、批准 PlanHash 不符（`E-PLAN-STALE`）、图像部署设置错误（422 `E-IMAGE-CONFIG`）、计划硬 QA 失败（422 `E-QA-HARDFAIL`）、导出忙（409 `E-EXPORT-BUSY`）。QA 结果确认记录不能代替候选或 AI 文字批准。
- 批量“预受理全有或全无”不等于开始执行后“全部文件一起成功或失败”。运行中个别失败显示在对应候选。
- 保留 QA `Stage`、`PlanHash`、`not_run`，不将旧结果或预览复用为最终通过。
- `Render.Reproducibility` 包含计划、FFmpeg、buildconf、字体、预设、素材哈希、文本库信息、encoder threads 等。比较对象为**解码后的帧**，不只是容器字节一致。
- 复现前提是素材、计划、工具、字体和环境一致，不保证重新调用 LLM 得到相同候选。

## 6. 自定义入口与验证

### 安全修改流程

1. 使用者通过[界面设置](screens.md)进行日常编辑，代码和预设修改交给负责的工程师。先明确目的和验收标准，例如字幕可读性或允许时长。
2. 创建工作分支。停止应用后[备份](troubleshooting.md)数据库、配置和项目。使用已获许可的短测试素材和独立 DataDir／ProjectsDir，不要使用生产存储。
3. 先检查[配置与 API](configuration-api.md)中的启动设置或预设是否已能满足需求。在下表入口做小范围修改，保留原始值和文件。不要把密钥、令牌、内部视频或转录文本提交到 Git。
4. 运行下表对应测试。用同一素材对比修改前后的预览和最终 MP4，检查 SRT 时间、音量、QA 以及编辑后的重新批准。修改界面时还要检查键盘操作和四种语言。云测试须另行确认发送目标与费用并获得批准。
5. 审核后交接配置差异、应用版本和是否需重启。回退时先停止应用并恢复旧代码与配置。若存储格式有变，不要假定旧版能读取新数据，应恢复经过验证的备份。

构建与测试命令见下一节；打包、版本管理、发布和安全详情见[详细概览](overview.md)。使用者操作流程见[快速入门](quickstart.md)。

| 想修改什么 | 修改位置与约束 | 对应测试 |
|---|---|---|
| 时长、节奏、音频和装饰默认值 | [presets](../../presets)、PresetStore.Validate。ID 为 `P数字`、semver，启动加载因此需重启 | [PlanningTests](../../tests/VideoCreator.Tests/PlanningTests.cs)、[VarietyTests](../../tests/VideoCreator.Tests/VarietyTests.cs) |
| 字号、描边、换行 | 共用 AssWriter Metrics/Band/CaptionLineChars、JapaneseText、TelopBuilder。渲染、自动缩小、QA 不另建不同表 | [CaptionLayoutTests](../../tests/VideoCreator.Tests/CaptionLayoutTests.cs)、[JapaneseTextTests](../../tests/VideoCreator.Tests/JapaneseTextTests.cs)、[RenderingTests](../../tests/VideoCreator.Tests/RenderingTests.cs) |
| 候选建议方式 | IHighlightSelector、Providers、SelectionPrompt、SelectionService、Runtime 与设置 UI。统一输出验证、重试、fallback、费用及发送目标 | [SelectionTests](../../tests/VideoCreator.Tests/SelectionTests.cs)、[V12Tests](../../tests/VideoCreator.Tests/V12Tests.cs) |
| ASR | ITranscriber、Runtime、配置及发送目标、缓存键。保留词 ID、时间、说话人、句子结构 | [PlanningTests](../../tests/VideoCreator.Tests/PlanningTests.cs)，另用实际素材测量时间及识别精度 |
| 摄像机与屏幕编辑 | AudioSync、CameraTime、SwitchPlanner、ScreenPlanner，同步使用 AudioSync.TimelineFilter 时间一致 PCM | [MultiSourceTests](../../tests/VideoCreator.Tests/MultiSourceTests.cs)、[V11Tests](../../tests/VideoCreator.Tests/V11Tests.cs) |
| 系列与插入物 | Series、Packaging、InsertMap。统一文字、SRT、QA、元数据时间 | [SeriesTests](../../tests/VideoCreator.Tests/SeriesTests.cs)、[PackagingTests](../../tests/VideoCreator.Tests/PackagingTests.cs)、[SceneCardTests](../../tests/VideoCreator.Tests/SceneCardTests.cs) |
| 投稿文案与章节 | PostCopy（Planning）。代码用 InsertMap 转换导出后章节时间，不让 AI 编写。仅将已屏蔽转写提供给 AI，只使用通过 PostCopy.Check（长度、URL、时间、屏蔽词、发言中没有的词）的文本。拒绝部分附原因仅重写一次 | [PostCopyTests](../../tests/VideoCreator.Tests/PostCopyTests.cs) |
| UI 输入组件 | app.js、app.css、Fluent v3。checkbox/switch 使用 field 的 label/input slot。保留 esc()、事件后状态重绘及键盘操作 | [E2E](../../ui/e2e.mjs)、[v1.1 E2E](../../ui/e2e-v11.mjs)、真实 Edge |
| API、批准与保存 | Api、Models、Store、JobQueue、ProjectsLocation。snake_case、带代码错误、编辑后重新批准、路径边界 | [ApprovalExportTests](../../tests/VideoCreator.Tests/ApprovalExportTests.cs)、[ProjectsLocationTests](../../tests/VideoCreator.Tests/ProjectsLocationTests.cs)、[RenderRecordTests](../../tests/VideoCreator.Tests/RenderRecordTests.cs) |

新增预设时复制 JSON 并修改 ID、version、name 等，同时在 [server-resources.js](../../src/VideoCreator.App/wwwroot/js/server-resources.js) 的 `presetDisplays` 中添加四语言显示信息，并补齐新控件与说明的翻译资源。使用 [verify-localization](../../ui/verify-localization.mjs) 和[浏览器检查](../../ui/verify-localization-browser.mjs)验证四语言及键盘操作，再重启、重新生成。不要发布只有日语的名称／说明。新增 planner 还要修改 PlanBuilder／PresetStore 允许列表，JSON 名称本身不会增加功能。

Canvas 有竖屏 1080×1920 和横屏 1920×1080 两种，由生成选项 `orientation`（`auto` / `portrait` / `landscape`）选择。添加其他分辨率或宽高比时，需要对渲染、导出 UI 和 QA 进行一致的修改与验证。公开网络服务也不能仅修改 Listen，需另行设计认证、授权、CSRF、文件访问和任务隔离。

FFmpeg 使用参数数组调用。经管道传输原始帧的子进程需保留 `-nostdin`。避免经 shell 拼接命令字符串，保留 ASS 控制字符及用户／LLM 文本转义。

## 7. 构建与测试

从仓库根目录执行。已有依赖工具时无需重新获取。

```powershell
pwsh scripts\get-tools.ps1
dotnet build src\VideoCreator.App\VideoCreator.App.csproj -c Release
dotnet test --project tests\VideoCreator.Tests
```

[global.json](../../global.json) 指定 Microsoft.Testing.Platform runner。测试数量会变化，不将固定数值作为验收标准。修改 UI 包时使用 [ui/package.json](../../ui/package.json) 的 `npm run build`；E2E 对运行中的应用使用 `node e2e.mjs <视频> <URL>`。E2E 涉及外部服务、费用和已有截图更新，请指定隔离保存位置。

本次资料制作中实际执行的验证单独记录于[验证与维护](verification.md)。

## 8. 音频预检查与自动修复

素材的音频可能已损坏（无线麦克风连接中断后出现的周期性失真、削波、静音缺口）。在左右声道各用一支麦克风录制的两人录音中，也可能因一支麦克风未开电源或设置错误而导致只有一人的声音非常小。应用会在登记文件时判定，并在生成开始时自动修复。在编辑设置中开启“语音清晰化”的项目，还会接着去除人声以外的噪声和房间混响。

| 组成部分 | 位置 | 作用 |
|---|---|---|
| 判定 | `VideoCreator.Core/Audio/AudioHealth.cs` | 将音频解码一次并判定。周期性失真通过“32 个采样位置各自二阶差分大小”的偏差发现，削波通过满幅连续段发现，中断通过完全为 0 的连续段发现。双声道时还会测量左右声音大小的差异。结果缓存为 `audio-health.v2.json` |
| 左右音量 | `VideoCreator.Core/Audio/ChannelBalance.cs` | 根据限定在 100 Hz–4 kHz 的每 100 毫秒音量，求出各声道的背景声（下 10%）和有人说话期间的人声大小（上 5%）。人声相差 6 dB 以上时，用一个固定增益（最多 30 dB）把小的一侧提升到大的一侧。随时间变化的增益会被说话多的人带偏并使音量起伏，因此不使用。小的一侧没有可用人声（不比背景声高 10 dB 以上）时，左右都使用大的一侧的声音；完全无声 2 秒以上的区间，只在该期间使用另一侧的声音。被提升的麦克风也会延迟收进另一人的声音，听起来像回声，因此每 10 毫秒保持较大的人声不变，并按差值把另一侧最多降低 10 dB；在开口前恢复，并缓慢降低。提升后超过 −1 dBFS 的少量峰值只在其前后降低。全部在本机处理 |
| 修复 | `audio-repair/vcrepair`（Python） | 依次进行中断范围测量（包括完全为 0 的部分前后比周围声音低 10 dB 以上的部分）、损坏位置与短中断的插值、长中断的填补（另一支麦克风的同样声音，或前后人声的延续加周围的声音）、Sidon（东京大学，MIT）处理、时间偏移校正，以及修复后检查（若仍有低落部分则重新填补）。时间偏移校正使用 python-soxr。PyPI 没有 Windows ARM64 版本，因此随附从源代码构建的 ARM64 版本（`audio-repair/wheels`，可用 `scripts/build-soxr-arm64.ps1` 重新构建），并在安装前校验 SHA-256。对周期性失真，用同一说话人的正常音频追加训练小型修正网络，仅在保留音频确认有改善时使用 |
| 清晰化 | `audio-repair/vcrepair/clarity.py`（Python） | 使用 MossFormer2_SE_48K（ClearerVoice-Studio，Apache-2.0）在 48 kHz 下直接去除人声以外的声音和混响。以 4 秒窗口、每次移动 3 秒处理，重叠部分用 sin² 平滑衔接。为弥补被过度去除的人声成分，以 −30 dB 叠回原始声音。对于频带不到 7 kHz 的录音（电话等），只加入 Sidon 重建的声音中高于原频带的部分；每 10 秒在原频带内比较，仅在 STOI 0.75 以上且音量差在 3 dB 以内的区间使用。最后施加 80 Hz 高通；仅当 2–5 kHz（人声清晰度）弱于 ANSI S3.5 标准语音频谱时最多提升 3 dB，并将 5–10 kHz 的齿音最多降低 6 dB。全部为线性相位，与画面的时间不会错位。左右声音相同时只处理一次 |
| 集成 | `PipelineRunner.AudioRepairAsync` | 在生成开始时（分析之前）调用。画面原样复制，并在 `cache/<sha>/audio-repair-v2/` 中生成带有修复后音频（FLAC）的工作副本（同时匹配左右音量时为 `audio-repair-v2-balance-v1/`，只匹配音量时不使用 Python，为 `audio-balance-v1/`），将素材的 `Path` 指向它；原文件保留在 `OriginalPath`。转写、音量和笑声基于修复后的音频重新生成同时进行清晰化时，文件夹名末尾加上 `-clarity-v1`，只做清晰化时为 `audio-clarity-v1/`。清晰化在修复和音量匹配之后进行。 |
| 准备 | `PythonAudioRepairer` | 首次使用时，由 uv 准备专用的 Python 3.12 和 PyTorch。Windows 会检查 CUDA 驱动和 GPU 兼容性：x64 选择兼容的 CUDA 12.8 / 12.4 / 11.8 版本，ARM64 在支持时选择原生 CUDA 13.4 版本；不支持 ARM64 原生版本时，通过模拟运行兼容的 x64 GPU 版本。没有可用的兼容 CUDA GPU 时使用 CPU 版本。环境按设备和版本隔离，并验证发布文件的 SHA-256 和模型运行设备清晰化所用的 `clearvoice` 以 `--no-deps` 安装，以保持固定的依赖项；在清晰化之前准备的环境，会在下次准备时只补充缺少的部分。 |

- 设置位于 `VideoCreator:AudioRepair`（`Enabled`、`PythonExe`、`AutoSetup`、`Adapt`、`Device`、`BalanceChannels`）。`Enabled=false` 时只显示警告；`BalanceChannels=false` 时不匹配左右音量（默认 `true`，与 `Enabled` 独立生效）；`Device=cpu` 指定 CPU，`Device=cuda` 在 CUDA 不可用时会报错。指定 `PythonExe` 时使用该 Python 环境。清晰化通过各项目的编辑设置 `speech_clarity`（默认关闭）选择；`Enabled=false` 时无法清晰化，并会给出警告。
- Windows ARM64 的 CPU 默认使用 `env-arm64-cpu`（PyTorch 2.15.0，无需 torchaudio）。如果准备失败，应用会显示原因并回退到 `env-x64-cpu` 模拟运行。`VideoCreator:AudioRepair:Arm64Native=off` 可为 CPU 强制使用 x64 模拟。ARM64 环境通过带 SHA-256 的锁文件固定依赖项。
- 在 Windows x64 和 ARM64 的 NVIDIA CUDA 上，语音清晰化在 GPU 上计算特征、STFT 和逆 STFT，并按可用显存对窗口分批，精度为 FP32。显存不足时会缩小批量；仍无法处理时，整个文件（包括 Sidon）将在 CPU 上重新处理。报告和日志记录设备、架构、峰值显存、各阶段耗时及回退原因。生成前的估算不包含首次下载时间。
- 如需提前准备源码版，请关闭应用并运行 `run.cmd --setup --with-audio-repair --no-start` 或 `powershell -File scripts\get-audio-repair.ps1`。否则会在需要修复时自动准备。
- 判定在内存中进行，不写入文件。对一段 13 GB、37 分钟的真实录音约需 8 秒。
- 追加训练不会改变 Sidon 的特征提取器（w2v-BERT 2.0），因为发布版的权重是固定的；训练的是其输出与声码器之间的残差网络。
- CPU 修复比 GPU 更慢，界面中的预计时间以 GPU 为基准。在 Windows ARM64 上无需删除安装中途失败的 `env`，准备完成后将重复使用专用环境。安装专用环境时无需更改 Windows 长路径设置。
- 验证范围：32 采样周期的失真仅在一段使用 Shure MoveMic（经 MOTIV Video 录制）的录音上得到验证。除削波和中断外，不检测其他失真。在 Windows ARM64 上已验证 x64 CPU 环境和原生 CUDA 13.4 模型的准备，以及真实录音短片段的 GPU 修复和画面重新封装（未启用追加训练）。尚未验证 ARM64 上的全长修复、追加训练以及 macOS。
- 左右音量匹配已在一段 67 分钟的两人录音上验证，其中一支麦克风的人声约小 15 dB。判定约 16 秒，校正约 40 秒。校正后两位说话人的平均人声相差约 1 dB，被提升一侧收进的另一人的声音降低约 4 dB，较大的人声保持不变，降低峰值的时间占全部的 0.2%。
- 清晰化的验证范围：在日语合成语音中加入噪声进行测量。换气扇和交流哼声（SNR 5 dB）为 SI-SDR 5.0→15.4 dB、ESTOI 0.77→0.93；嘈杂人声（5 dB）为 5.0→12.4 dB、0.71→0.91；混响（RT60 0.6 秒）为 SI-SDR 8.9→10.2 dB。无噪声的语音几乎不变。对于电话频带（约 3.9 kHz 以下）的语音，仅去噪时 4–12 kHz 的对数谱距离扩大到 35.3 dB（因为高频消失）；补全频带后为 6.9 dB，3 个区间均以 STOI 0.83–0.85 被采用。在 CPU（Core i7-13800H）上，每个声道约需录音时长的 1.5–1.9 倍。另一段 60 分钟的合成音频在 RTX 4060 Laptop GPU 上第二次运行约需 4 分 42 秒（单声道，不补全频带）。频带补全需要更多时间和显存。尚未对真实录音进行听感评价（MOS）。
- 测试位于 `AudioHealthTests`（损坏判定、左右音量差、工作副本、清晰化工作副本与结果读取、GPU/CPU 选择）和 `audio-repair/tests`（设备指定、时间校正、清晰化的窗口、滤波器与频带补全判定）。
---

