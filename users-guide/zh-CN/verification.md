# 资料验证与维护

<!-- language-nav -->
[日本語](../verification.md) | [English](../en/verification.md) | [한국어](../ko/verification.md) | [简体中文](verification.md)
<!-- /language-nav -->

[开始使用](start.md) / [指南目录](README.md) / [详细概览](overview.md) / [工程师参考](technical-reference.md)

[应用 README](start.md) / [指南目录](README.md) / [技术参考](technical-reference.md) / [制作方针](documentation-brief.md)

## 四语言文档迁移验证（2026-11-17）

简化了使用者入口，原 README 的详细内容保留于[详细概览](overview.md)。译文与图集中在 `users-guide/en`、`users-guide/ko`、`users-guide/zh-CN`。在仓库根目录执行：

```powershell
node scripts\verify-localized-docs.mjs
```

2026-11-17 的验证记录覆盖 **14 个原文×4 种语言＝56 个 Markdown、35 个 SVG**。[verify-localized-docs.mjs](../../scripts/verify-localized-docs.mjs) 会验证包括未跟踪新文档在内的文件清单、译文结构与需求 ID、本地链接与锚点，以及同一文档的四语言切换，并输出实际数量。所有 SVG（界面与示意图）的语法、内嵌 PNG、标题和说明是否存在以及文字是否溢出，由随附的 [validate.mjs](../tools/validate.mjs) 验证（同时执行译文检查）。

```powershell
node users-guide\tools\validate.mjs
```

本次另行进行的 UI 验证通过了835资源×4语言、29项 LocalizationTests，以及四语言浏览器流程（全部 P1～P11、P11场景、共享 BGM、文件选择与键盘操作）。应用语言与系统／浏览器原生对话框语言不同。没有发起新的云请求；文档验证不代表重新实测了 Speech 识别准确率或最终视频质量。

## 一手资料与验证范围

本指南于 2026-12-05 实际启动并操作工作树中的应用，并与实现、设置和测试对照后更新。这不是针对特定发布标签的规格保证。界面文字、默认值和显示条件以 [app.js](../../src/VideoCreator.App/wwwroot/js/app.js) 和实际界面为准；能否处理以实际运行结果为准。

| 说明对象 | 确认方法 |
|---|---|
| 启动与准备 | [run.cmd](../../run.cmd)、[setup.ps1](../../scripts/setup.ps1)、[AppOptions](../../src/VideoCreator.App/AppOptions.cs) |
| 界面、输入与操作 | [app.js](../../src/VideoCreator.App/wwwroot/js/app.js) 与实际浏览器 |
| API、批准与处理条件 | [Api.cs](../../src/VideoCreator.App/Api.cs)、[JobQueue](../../src/VideoCreator.App/JobQueue.cs)、现有 [HTTP 示例](../../src/VideoCreator.App/exports.http) |
| 模型、处理与输出 | [Models](../../src/VideoCreator.Core/Models/Models.cs)、[PipelineRunner](../../src/VideoCreator.Core/Pipeline/PipelineRunner.cs)、Renderer、QaEngine |
| Azure 前提 | Microsoft Learn 的 [Fast Transcription](https://learn.microsoft.com/en-us/azure/ai-services/speech-service/fast-transcription-create) 和实现中的连接及认证代码 |
| 界面 SVG | 在 Edge 中操作真实应用截图，将 PNG 和带编号的红框保存在 SVG 中（[capture.mjs](../tools/capture.mjs)）。与示意图区分 |
| 说明与图的一致性 | 对本地链接、标题锚点、XML、图像嵌入、文字区域及浏览器渲染进行机械验证 |

### 本次执行确认

- 为避免锁定正在运行的应用的输出，以 Release 构建到**独立的 artifacts 输出位置**（警告 0、错误 0）。
- 对四种显示语言（日语、英语、韩语、简体中文）分别用 [seed.cs](../tools/seed.cs) 在新的空目录中创建合成素材，以专用 DataDir、ProjectsDir、端口和不使用 LLM 的方式启动，并运行 [capture.mjs](../tools/capture.mjs)。四种语言均通过。
- 在每种语言中通过真实 UI 完成权利确认→P4 候选生成→检查界面→最终导出，并确认最终 QA 的硬性项目全部通过。
- 确认可通过相应 API 获取 `mp4` / `srt` / `ass` / `editplan` / `metadata` / `thumb1` / `thumb2` / `thumb3` 这 8 个键。
- 在四种语言中确认：**未连接 AI 时开启系列生成，因无法生成章节标题而以 `E-TELOP-SUMMARY` 停止**。因此已在各文档中写明系列需要 AI 连接（以前记录中的“未使用 LLM 生成系列候选”在当前行为下无法复现）。
- 确认浏览器页面错误为 0。
- 对照界面文字与文档并修正差异（例如“今日主题”“场景说明”的设置位置、打开项目时继续的位置、模式多选、短视频栏、导出完成界面的构成、候选界面的“生成其他候选”）。应用内“场景说明”的帮助可能被理解为片头和片尾也显示，已按实现（不显示）修改帮助文字。

**本次未执行：** 向真实 Azure/Copilot 发送素材、连接 AI 时的系列生成及候选内容、真实讲话识别精度测试、全部模式的生成、所有 OS 对话框以及保存位置移动和删除操作、SNS 发布、第三方新手的可用性评估。这些功能说明以源代码和现有测试为依据，与本次执行结果区分。

使用能通过响度等 QA 的合成数据，并不能证明与真实语音的内容一致。实际使用时，请用自己已获许可的素材确认第一条视频。

## 导出产物 UI 回归确认（2026-11-11 追加）

- [ExportArtifactTests](../../tests/VideoCreator.Tests/ExportArtifactTests.cs)：通过真实 API 检查产物绝对路径、缺失、格式、已保存投稿文案、文本 65,536 字符限制、全文获取、视频 Range 响应及编辑后失效。
- [verify-export-artifacts.mjs](../../ui/verify-export-artifacts.mjs)：在 Edge 检查实际合成 H.264 视频播放及定位、各视频路径与复制对象、保存时原文件名、投稿文案只读显示、图片与文本预览、完成后自动显示、失败显示与重试、窄屏及导航竞争。API 使用 fixture，剪贴板也是不覆盖用户内容的测试实现。不实际启动资源管理器或投稿。
- [verify-multi-export.mjs](../../ui/verify-multi-export.mjs)：回归检查现有批准和批量导出流程。

启动隔离应用并确认 health 响应后执行（URL 与实际端口一致）。

```powershell
dotnet test --project tests\VideoCreator.Tests --filter-class VideoCreator.Tests.ExportArtifactTests VideoCreator.Tests.ApprovalExportTests VideoCreator.Tests.PostCopyTests
node ui\verify-export-artifacts.mjs http://127.0.0.1:18788
node ui\verify-multi-export.mjs http://127.0.0.1:18788
```

## 重新制作截图

使用 [users-guide/tools](../tools) 中的 3 个脚本，可随时重新生成指南的界面图。图中编号与[界面说明](screens.md)中的表格对应，因此 UI 变化时请同时更新图和表。

| 脚本 | 作用 |
|---|---|
| [seed.cs](../tools/seed.cs) | 在空目录中创建 260 秒合成视频（测试图案＋正弦波）、项目“guide-demo”和转写缓存 |
| [capture.mjs](../tools/capture.mjs) | 在专用实例中生成候选，在其余预览仍在生成时截取首个预览，再打开检查与修改。输出带红框和编号的 SVG，验证最终 QA、8 个输出键及无 AI 时系列停止，最后显示 `PASS` |
| [validate.mjs](../tools/validate.mjs) | 检查 SVG 语法、内嵌 PNG、标题和说明、禁止外部引用和脚本、文字溢出、Edge 渲染，以及译文文档结构 |

### 1. 前提

使用 .NET SDK 10、FFmpeg、字体、模型、Node.js 和 OS 已安装的 Microsoft Edge。应用用户不需要 Node.js，但**重新制作界面的开发者需要**。Playwright 使用 [ui/package.json](../../ui/package.json) 的已有依赖。缺少依赖时在 `ui` 执行 `npm ci`，无需额外下载浏览器。

命令在仓库根目录的 PowerShell 执行，请将示例路径改为自己的工作路径。

### 2. 准备隔离 fixture

[seed.cs](../tools/seed.cs) 会拒绝已有数据的文件夹。请为每种语言使用新的空目录（截图过程中会创建候选和导出，重复使用同一数据会使界面发生变化）。

```powershell
dotnet run --file users-guide\tools\seed.cs -- C:\Temp\VideoCreatorGuideCapture
```

生成的内容包括 260 秒测试图案视频和正弦波、项目／素材的 DB 记录，以及将 [talk_transcript.json](../../tests/VideoCreator.Tests/Fixtures/talk_transcript.json) 错开 130 秒排列两次的转写缓存。字幕**并非识别该正弦波的结果**。最初 130 秒的 fixture 在移除静音后无法满足两条的最短时长，因此进行了延长。

如果 ASR 缓存方式、词典或 ASR Name 发生变化，请同时更新 seed.cs 中的缓存键。不要将验证用端点用于实际使用。

### 3. 使用专用端口启动

首先，为避免与正在运行的应用的输出冲突，构建到仓库内的独立输出位置（FFmpeg 和字体从仓库的 `tools` 查找，因此输出位置必须在仓库内）。

```powershell
dotnet build src\VideoCreator.App -c Release --artifacts-path .tmp-guide\build
```

然后在新的 PowerShell 中执行以下命令。不要指定正在运行的应用或真实项目的 DataDir。请使用没有残留额外 Dictionary 环境变量等实际使用覆盖设置的终端。由于直接从构建输出启动，还需指定 `ASPNETCORE_ENVIRONMENT=Development` 以解析静态文件（wwwroot）。为使设置界面的截图读取 `appsettings.json` 中的连接设置，请先进入 `src\VideoCreator.App` 再启动（从仓库根目录启动时不会读取，设置界面的截图会失败）。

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

端口被占用时请指定其他端口，并同步修改之后的 URL。LLM 已禁用，ASR 读取 fixture 缓存。即使缓存不一致，也只会在 loopback 的未使用端口上失败，而不会连接外部服务。

### 4. 获取并验证

启动后，在另一个终端中指定语言进行截图。日语输出到 `users-guide/images`，其他语言输出到 `users-guide/<语言>/images`。每种语言需要几分钟。

```powershell
node users-guide\tools\capture.mjs http://127.0.0.1:18765 --lang zh-CN
node users-guide\tools\validate.mjs
node scripts\verify-localized-docs.mjs
git diff --check -- README.md users-guide
```

capture.mjs 会拒绝非 loopback 的 URL，并以灰色遮盖工作电脑的路径和批准者的账户名。最后显示 `PASS (zh-CN): …` 即为成功。切换语言时，请停止应用，并使用新的空目录从 seed 重新开始。截图完成后，在启动终端按 Ctrl+C（Windows 版常驻通知区域；如果未停止，请右键单击通知区域中的 VideoCreator 图标并选择“退出”），并删除专用目录和构建输出。

## 更新检查清单

1. UI 标签、默认值、显示条件改变时更新[界面说明](screens.md)和截图。
2. 配置、API record、错误、状态改变时更新[配置与 API](configuration-api.md)和操作示例。
3. 输出键、QA、缓存、时间轴改变时更新[技术资料](technical-reference.md)和 seed/capture。
4. 首次使用权限、费用、发送目标改变时更新[快速入门](quickstart.md)和 [README](overview.md)。
5. 机械验证 SVG，并目视确认主要图可读。链接验证不能证明外部 URL 可用或说明真实。
6. 请开发者之外的首次用户仅凭指南导出一个视频，记录困惑的输入框和失败条件。本次未执行此第三方评价。
---

