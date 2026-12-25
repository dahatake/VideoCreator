# 소프트웨어 엔지니어용 기술 참조

<!-- language-nav -->
[日本語](../technical-reference.md) | [English](../en/technical-reference.md) | [한국어](technical-reference.md) | [简体中文](../zh-CN/technical-reference.md)
<!-- /language-nav -->

[처음 시작](start.md) / [가이드 목차](README.md) / [상세 개요](overview.md) / [엔지니어용](technical-reference.md)



[앱 README](start.md) / [가이드 목차](README.md) / [빠른 시작](quickstart.md) / [화면 설명](screens.md) / [문제 해결](troubleshooting.md) / [설정·API](configuration-api.md) / [검증과 유지 관리](verification.md)

대상은 현재 C#/.NET 10 구현입니다. 범용 동영상 편집 라이브러리나 다중 사용자 서비스가 아니라 Windows의 단일 사용자용 로컬 웹 앱입니다. 설계 요구 사항은 [PRD](docs/PRD.md), 과거 실측은 [구현 보고서](docs/IMPLEMENTATION.md)에 있습니다. 과거 검증 결과를 최신 조건의 통과 증거로 재사용하지 마세요.

## 1. 구성 요소

![구현 구성 요소와 로컬·외부 경계](images/components.svg)

| 계층 | 책임·구현 진입점 |
|---|---|
| Browser UI | [index.html](../../src/VideoCreator.App/wwwroot/index.html), [app.js](../../src/VideoCreator.App/wwwroot/js/app.js), [app.css](../../src/VideoCreator.App/wwwroot/css/app.css). Vanilla ES modules, Fluent Web Components v3, 해시 라우팅 |
| Hosting / HTTP | [Program.cs](../../src/VideoCreator.App/Program.cs). Kestrel은 IPv4 loopback, Host 검증, 사용자 지정 헤더, 예외 처리, CSP. 인증된 공개 서버가 아님 |
| API | [Api.cs](../../src/VideoCreator.App/Api.cs). 입력 검증, CRUD, 승인, 일괄 접수, 미리 보기·내보내기 진입점 |
| Runtime | [Runtime.cs](../../src/VideoCreator.App/Runtime.cs). 설정으로 FFmpeg, Store, Presets, ASR, LLM, 음성·얼굴 서비스 구성. LLM은 실행 중 변경 가능 |
| Background work | [JobQueue.cs](../../src/VideoCreator.App/JobQueue.cs). 생성·최종 내보내기를 단일 worker로 직렬 처리. SSE의 JobEvents와 내보내기 상태 유지 |
| OS integration | [FolderPicker.cs](../../src/VideoCreator.App/FolderPicker.cs), [ProjectDeletion.cs](../../src/VideoCreator.App/ProjectDeletion.cs), [ProjectsLocation.cs](../../src/VideoCreator.App/ProjectsLocation.cs). 폴더 선택, 휴지통, 이동·복구 |
| Optional work | [SceneCardService.cs](../../src/VideoCreator.App/SceneCardService.cs), [BrandKitWorker.cs](../../src/VideoCreator.App/BrandKitWorker.cs). 카드 추출·등록 영상 화질 개선 |
| Pipeline | [PipelineRunner.cs](../../src/VideoCreator.Core/Pipeline/PipelineRunner.cs). 각 단계 실행, 캐시, 진행률, 렌더링, QA, 결과물 |
| Media / analysis | [MediaProbe](../../src/VideoCreator.Core/Media/MediaProbe.cs), [SignalExtractor](../../src/VideoCreator.Core/Signals/SignalExtractor.cs), [AudioSync](../../src/VideoCreator.Core/Audio/AudioSync.cs), [FaceService](../../src/VideoCreator.Core/Faces/FaceService.cs), [ScreenActivity](../../src/VideoCreator.Core/Media/ScreenActivity.cs) |
| ASR / selection | [AzureFastTranscriber](../../src/VideoCreator.Core/Asr/AzureFastTranscriber.cs), [Providers](../../src/VideoCreator.Core/Selection/Providers.cs), [SelectionService](../../src/VideoCreator.Core/Selection/SelectionService.cs), [CandidateValidator](../../src/VideoCreator.Core/Selection/CandidateValidator.cs) |
| Planning | [PlanBuilder](../../src/VideoCreator.Core/Planning/PlanBuilder.cs), [Solver](../../src/VideoCreator.Core/Planning/Solver.cs), [Planners](../../src/VideoCreator.Core/Planning/Planners.cs), [ScreenPlanner](../../src/VideoCreator.Core/Planning/ScreenPlanner.cs), [Series](../../src/VideoCreator.Core/Planning/Series.cs), [TelopBuilder](../../src/VideoCreator.Core/Planning/TelopBuilder.cs) |
| Rendering / QA | [Renderer](../../src/VideoCreator.Core/Rendering/Renderer.cs), [AssWriter](../../src/VideoCreator.Core/Rendering/AssWriter.cs), [QaEngine](../../src/VideoCreator.Core/Qa/QaEngine.cs), [RenderProvenance](../../src/VideoCreator.Core/Rendering/RenderProvenance.cs) |
| Storage / schemas | [Store](../../src/VideoCreator.Core/Storage/Store.cs), [Models](../../src/VideoCreator.Core/Models/Models.cs), [Json](../../src/VideoCreator.Core/Json.cs), [Preset](../../src/VideoCreator.Core/Presets/Preset.cs) |

App과 Tests는 `net10.0-windows`, Core는 `net10.0`입니다. [App csproj](../../src/VideoCreator.App/VideoCreator.App.csproj)는 Windows Forms를 사용합니다. Core의 [csproj](../../src/VideoCreator.Core/VideoCreator.Core.csproj)는 DirectML ONNX Runtime 등을 참조하므로 Core TFM만 보고 모든 기능이 크로스 플랫폼이라고 해석하지 마세요.

## 2. 생성·내보내기 흐름

![처리·검증 파이프라인](images/pipeline.svg)

1. **가져오기**: 존재·형식·길이를 확인하고 SHA-256, 프록시, 분석용 음성을 만듭니다. 복수 원본에서는 음성 기준·동기화·역할을 처리합니다.
2. **전사**: ITranscriber에서 단어·문장·화자·시간을 얻습니다. 사전을 구문 목록으로 전달합니다. 캐시가 있으면 재사용합니다.
3. **신호 분석**: 샷, 100ms 음량, 무음, 이벤트. LLM이 없을 때의 선정 근거이기도 합니다.
4. **후보 선정**: IHighlightSelector 결과를 코드로 검증·보정·중복 제거합니다. 긴 영상은 분할·신호 필터링과 필요시 재순위화를 수행합니다. 결과가 없으면 신호 기반으로 전환합니다.
5. **계획**: Solver로 클립을 만들고 프리셋에 따른 speech / switch / speed / beat / screen, 시리즈, 얼굴 추적, 텔롭, 소리, 삽입물, 단어 가림을 적용합니다.
6. **미리 보기**: 편집 계획에 따라 렌더링하고 단계에 맞는 QA를 저장합니다. 최대 3개 후보를 표시합니다(쇼츠는 지정한 개수까지).
7. **편집**: PlanEditor 등으로 계획 갱신, 이력 저장, 계획 QA 재실행. 미리 보기는 명시적으로 업데이트합니다. 계획이 바뀌면 후보 승인 지문이 일치하지 않습니다.
8. **최종 출력**: 계획의 하드 QA를 먼저 확인합니다. Canvas(세로 1080×1920/가로 1920×1080)로 합성, 음량 조절, 최종 QA 후 모든 하드 결과가 pass일 때만 게시용 출력을 확정하고 SRT·ASS·계획·썸네일·메타데이터를 만듭니다.

가로 영상의 「인물 중심으로 확대」는 기본 꺼짐입니다. [SpeakerFaceAnalysis](../../src/VideoCreator.Core/Faces/SpeakerFaceAnalysis.cs)는 안정적인 두 얼굴 위치와 여러 긴 발화의 입 주변 움직임을 로컬에서 비교하여 충분히 일치할 때만 좌우와 화자를 연결합니다. 시선이나 신원은 감지하지 않으며 움직임을 잘못 판별할 수 있습니다. [PeopleReframe](../../src/VideoCreator.Core/Planning/PeopleReframe.cs)는 한 명에서 세 명의 구도와 두 사람일 때 긴 발화 중 확대를 계획하며, 세 명은 확대 없이 모두 담습니다. 근거 부족·네 명 이상·화면 자료·PiP 등은 모두 또는 원래 구도를 유지합니다. 인물의 몸이나 손이 닿는 위치에 있는 더 약한 얼굴 후보(손짓을 얼굴로 잘못 감지한 것)는 인원수에 넣지 않습니다. 단, 얼굴과 겹치지 않는 비슷한 크기의 옆 얼굴은 아무리 가까워도 다른 인물로 남깁니다. 짧은 컷이나 근거가 부족한 컷은 모든 얼굴이 들어갈 때만 앞뒤 컷의 구도를 이어받습니다. 0.8초의 부드러운 전환과 화질 기반 확대 한도를 사용하며 [TelopLayout](../../src/VideoCreator.Core/Rendering/TelopLayout.cs)은 변경된 구도에 얼굴을 투영합니다. 설정은 새 생성에만 적용되므로 미리보기에서 구도와 화자 대응을 확인하세요.

**설계 경계**: AI는 구간·문안을 제안합니다. Renderer는 확정된 계획과 원본으로 영상을 만듭니다. LLM 프롬프트만으로 품질 제약을 보장하지 않습니다. 원음 의미와 권리의 최종 판단은 사용자에게 남깁니다.

## 3. 데이터 모델과 영구 저장

| 모델 | 저장·관계 |
|---|---|
| Project | 폴더, 언어, 카드 설정. Asset / Rights / Job의 부모 |
| SourceAsset | 원본 절대 경로, SHA-256, MediaInfo, 역할, 화자, 동기화 값 |
| Transcript / Word / Sentence | 캐시 JSON. 단어 ID·시간은 자막·추출·내용 대조의 근거 |
| SignalSet | 캐시 JSON. 샷·무음·음량·이벤트 |
| Job | 생성 설정, 상태, 비용 계산, 단계 시간, 경고, 후보 ID |
| Candidate | Job 자식. 선정 구간·이유·점수·EditPlan과 미리 보기 Render ID, 승인 |
| EditPlan | Project 자식. Canvas, Timeline, Telops, Audio, Inserts, Series, Provenance |
| Render | EditPlan 자식. preview / final, 실제 파일, Outputs, 단계별 QA, 재현 기록 |
| BrandKit / BgmTrack / setting | 공통 등록 또는 프로젝트용 소리, 저장 위치 설정 |
| QaRepair / ExportQueue | 자동 복구를 되돌리기 위한 복구 전 계획, 재시작 후에도 이어 가는 내보내기 대기 |

Store는 SQLite `docs(kind,id,parent,json,updated)`를 사용하는 JSON document store입니다. JSON은 공유 `Json.Options`에 따른 snake_case·문자열 enum입니다. `updated`는 수 MB가 될 수 있는 JSON 뒤에 저장되므로, 버전이나 부모만 읽는 처리는 인덱스 `ix_docs_version(kind,id,updated,parent)`로 본문을 읽지 않고 처리하며, 편집 계획의 지문처럼 본문에서 구하는 값은 `Store.Derived`가 버전(`updated`와 `Generation`)마다 한 번만 계산합니다. 폴더 파일과 DB는 별개이며 출력 JSON만으로 프로젝트 전체를 가져오는 API는 없습니다(저장 폴더의 `.videocreator`에 저장한 상태에서 복원·가져오기는 `POST /api/projects/restore`·`/api/projects/import`).

캐시는 DataDir의 `cache\<원본 SHA-256 앞 16자>`입니다. [PipelineRunner.TranscriptFile](../../src/VideoCreator.Core/Pipeline/PipelineRunner.cs)은 ASR Name·프로젝트 영상 언어·사전을 키에 포함하여 언어별 전사를 분리합니다(`ja-JP`는 이전 키 호환을 위해 언어 접두사 생략). AzureFastTranscriber.Name은 상수이며 locale을 포함하지 않습니다. [Runtime.AsrForLanguage](../../src/VideoCreator.App/Runtime.cs)가 실제 인식 언어를 전달합니다. **엔드포인트만 바꾸면 캐시가 무효화되지 않을 수 있습니다.** 신호는 `signals.v2.json`이며 얼굴·화면 캐시도 있습니다. 새 공급자·알고리즘은 키 충돌·호환성·무효화 방침을 시험하세요.

원본 절대 경로 변경은 [StorePaths](../../src/VideoCreator.Core/Storage/StorePaths.cs)의 재루트 처리를 사용합니다. 같은 드라이브는 rename, 다른 드라이브는 copy·파일 수/크기 대조 후 JSON 참조를 트랜잭션으로 갱신합니다. 모든 파일 내용의 암호학적 대조와 같은 의미는 아닙니다.

## 4. 혼동하면 안 되는 세 시간축

![원본·본편·완성 파일의 시간축](images/timelines.svg)

1. **원본/master 시간**: 단어 시간과 영상 위치. 변환은 반드시 [SourceAsset.CameraTime(masterT, masterId)](../../src/VideoCreator.Core/Models/Models.cs)를 사용합니다. 기준 자체는 항등, SyncMap 없을 때만 `masterT + offset + driftPpm × 10^-6 × masterT`입니다. 맵이 있으면 구간 지연을 사용하며 `audio-map`의 1/30초 초과 단차는 중간점에서 전환하고 작은 변화는 보간합니다. 역변환은 [PipPlanner.MasterTime](../../src/VideoCreator.Core/Planning/PipPlanner.cs), 고정 지연 조각 분리는 `SyncJumps`를 쓰고 선형식만 따로 구현하지 마세요.
2. **편집 본편 시간**: Timeline 각 클립 길이 `(src_out-src_in)/speed`를 누적합니다. Telops, SFX, 시리즈 챕터는 여기서 계획합니다.
3. **완성 파일 시간**: 본편에 Opening/Card/Closing을 삽입한 뒤의 시간. [InsertMap](../../src/VideoCreator.Core/Planning/Packaging.cs)으로 변환합니다. 시작이 삽입 위치와 같으면 삽입 뒤, 종료면 삽입 앞입니다.

예: 본편 2초에 2초 Opening, 본편 6초에 1초 Card를 삽입하면 본편 6초 시작 자막은 완성 파일 9초에 시작합니다. 카드를 가로지르는 자막은 분할 렌더링하고 카드 위에는 표시하지 않습니다. 클립 배속과 카메라 동기화를 삽입물 시간 덧셈으로 대체하면 안 됩니다.

## 5. 승인·QA·재현성 계약

- `CandidateApproval`은 승인자·일시·`EditPlanFingerprint.Of(plan)`의 SHA-256을 기록합니다. 서명이나 사용자 인증은 아닙니다.
- 일괄 접수는 모든 후보의 소속·승인·지문·처리 중 여부·계획 QA를 먼저 검증합니다. 하나라도 불가하면 시작하지 않습니다. 접수 후 큐에서는 승인된 스냅샷을 사용합니다.
- 확인 화면의 직접 render API도 후보 승인이 필수입니다. [Api.cs](../../src/VideoCreator.App/Api.cs)는 미승인(409 `E-NOT-APPROVED`), 승인 PlanHash 불일치(`E-PLAN-STALE`), 이미지 배포 설정 오류(422 `E-IMAGE-CONFIG`), 하드 계획 QA 실패(422 `E-QA-HARDFAIL`), 출력 중(409 `E-EXPORT-BUSY`) 순으로 일괄 출력과 동일하게 검사합니다. QA 결과 확인 기록은 후보·AI 텔롭 승인을 대신하지 않습니다.
- 일괄 「사전 접수가 전부 아니면 0건」인 것과 실행 후 「모든 파일이 일괄 성공·실패」하는 것은 다릅니다. 실행 중 개별 실패는 각 후보에 표시합니다.
- QA의 `Stage`, `PlanHash`, `not_run`을 유지하며 오래된 결과나 미리 보기를 최종 통과로 재사용하지 않습니다.
- `Render.Reproducibility`는 계획·FFmpeg·buildconf·글꼴·프리셋·원본 해시, 텍스트 라이브러리 정보, encoder threads 등입니다. 비교 대상은 **디코딩된 프레임**이며 컨테이너 바이트 일치만이 아닙니다.
- 재현성의 전제는 원본·계획·도구·글꼴·환경을 일치시키는 것입니다. LLM을 다시 호출해서 같은 후보가 나온다는 보장은 아닙니다.

## 6. 사용자 지정 진입점과 검증

### 안전한 변경 절차

1. 사용자는 일상 편집에 [화면 설정](screens.md)을 사용하고 코드·프리셋 변경은 담당 엔지니어에게 요청합니다. 자막 가독성, 허용 길이 등 목적과 수용 기준을 먼저 합의합니다.
2. 작업 브랜치를 만듭니다. 앱을 중지하고 DB·설정·프로젝트를 [백업](troubleshooting.md)합니다. 운영 저장소가 아닌 별도 DataDir/ProjectsDir와 권한을 확인한 짧은 검증 영상을 사용합니다.
3. [설정·API](configuration-api.md)의 시작 설정이나 프리셋으로 해결 가능한지 먼저 확인합니다. 아래 진입점에서 작게 변경하고 원래 값·파일을 보존합니다. 키·토큰·사내 영상·전사문은 Git에 넣지 않습니다.
4. 아래 관련 테스트를 실행합니다. 같은 영상의 변경 전후 프리뷰와 최종 MP4, SRT 시각, 음량·QA·수정 후 재승인을 비교합니다. UI는 키보드 조작과 4개 언어도 확인합니다. 클라우드 테스트는 전송 대상·비용 승인을 별도로 받은 뒤 실행합니다.
5. 검토 후 설정 차이·앱 버전·재시작 필요 여부를 인계합니다. 되돌릴 때는 앱을 중지하고 이전 코드·설정을 복원합니다. 저장 형식이 바뀌었다면 구버전이 새 데이터를 읽는다고 가정하지 말고 검증한 백업을 복원합니다.

빌드·테스트 명령은 다음 절, 배포물 생성·버전 관리·릴리스·보안은 [상세 개요](overview.md)에 있습니다. 사용자 절차로 돌아가려면 [빠른 시작](quickstart.md)을 여세요.

| 바꿀 내용 | 변경 위치·유지 조건 | 대응 테스트 |
|---|---|---|
| 길이·템포·소리·장식 초기값 | [presets](../../presets), PresetStore.Validate. `P숫자` ID, semver, 시작 시 로드하므로 재시작 | [PlanningTests](../../tests/VideoCreator.Tests/PlanningTests.cs), [VarietyTests](../../tests/VideoCreator.Tests/VarietyTests.cs) |
| 글자 크기·외곽선·줄바꿈 | AssWriter Metrics/Band/CaptionLineChars, JapaneseText, TelopBuilder 공통 사용. 렌더링·자동 축소·QA에 별도 표를 만들지 않기 | [CaptionLayoutTests](../../tests/VideoCreator.Tests/CaptionLayoutTests.cs), [JapaneseTextTests](../../tests/VideoCreator.Tests/JapaneseTextTests.cs), [RenderingTests](../../tests/VideoCreator.Tests/RenderingTests.cs) |
| 후보 제안 방식 | IHighlightSelector, Providers, SelectionPrompt, SelectionService, Runtime과 설정 UI. 출력 검증·재시도·fallback·비용·전송 대상 일치 | [SelectionTests](../../tests/VideoCreator.Tests/SelectionTests.cs), [V12Tests](../../tests/VideoCreator.Tests/V12Tests.cs) |
| ASR | ITranscriber, Runtime, 설정·전송 대상, 캐시 키. 단어 ID·시간·화자·문장 구조 유지 | [PlanningTests](../../tests/VideoCreator.Tests/PlanningTests.cs), 사용 원본으로 시간·인식 정확도 별도 실측 |
| 카메라·화면 편집 | AudioSync, CameraTime, SwitchPlanner, ScreenPlanner. 동기화는 AudioSync.TimelineFilter의 시간 정합 PCM 사용 | [MultiSourceTests](../../tests/VideoCreator.Tests/MultiSourceTests.cs), [V11Tests](../../tests/VideoCreator.Tests/V11Tests.cs) |
| 시리즈·삽입물 | Series, Packaging, InsertMap. 텔롭·SRT·QA·메타데이터 시간 모두 일치 | [SeriesTests](../../tests/VideoCreator.Tests/SeriesTests.cs), [PackagingTests](../../tests/VideoCreator.Tests/PackagingTests.cs), [SceneCardTests](../../tests/VideoCreator.Tests/SceneCardTests.cs) |
| 게시용 글·챕터 | PostCopy(Planning). 챕터 시간은 코드가 InsertMap으로 내보낸 후 시간으로 변환하며 AI에 작성시키지 않음. AI에는 가림 처리한 전사만 전달하고 PostCopy.Check(길이·URL·시간·가린 단어·발화에 없는 단어)를 통과한 글만 사용. 거부한 부분은 이유와 함께 한 번만 재생성 | [PostCopyTests](../../tests/VideoCreator.Tests/PostCopyTests.cs) |
| UI 입력 구성 요소 | app.js, app.css, Fluent v3. checkbox/switch는 field의 label/input slot. esc(), 이벤트 후 상태 다시 렌더링, 키보드 조작 유지 | [E2E](../../ui/e2e.mjs), [v1.1 E2E](../../ui/e2e-v11.mjs), 실제 Edge |
| API·승인·저장 | Api, Models, Store, JobQueue, ProjectsLocation. snake_case, 코드가 있는 오류, 편집 후 재승인, 경로 경계 | [ApprovalExportTests](../../tests/VideoCreator.Tests/ApprovalExportTests.cs), [ProjectsLocationTests](../../tests/VideoCreator.Tests/ProjectsLocationTests.cs), [RenderRecordTests](../../tests/VideoCreator.Tests/RenderRecordTests.cs) |

프리셋은 JSON을 복사해 ID·version·name 등을 바꾸고, [server-resources.js](../../src/VideoCreator.App/wwwroot/js/server-resources.js)의 `presetDisplays`에 4개 언어 메타데이터와 새 조작·설명의 번역 리소스도 추가합니다. [verify-localization](../../ui/verify-localization.mjs)과 [브라우저 검사](../../ui/verify-localization-browser.mjs)로 4개 언어·키보드 조작을 확인한 후 재시작·재생성하세요. 일본어만 있는 이름·설명을 배포하지 마세요. 새 planner는 PlanBuilder/PresetStore 허용 목록도 변경해야 하며 JSON 이름만으로 기능이 늘지는 않습니다.

Canvas는 세로 1080×1920과 가로 1920×1080 두 종류이며, 생성 옵션 `orientation`(`auto` / `portrait` / `landscape`)으로 고릅니다. 다른 해상도·화면비를 추가하려면 렌더링·내보내기 UI·QA의 일관된 변경과 검증이 필요합니다. 공개 네트워크화도 Listen만 바꾸지 말고 인증, 권한, CSRF, 파일 접근, 작업 격리를 별도로 설계하세요.

FFmpeg 호출은 인수 배열로 합니다. raw frame을 pipe로 전달하는 자식 프로세스에서는 `-nostdin`을 유지하세요. 명령 문자열을 셸로 연결하는 확장은 피하세요. ASS 제어 문자와 사용자/LLM 문자열 이스케이프도 유지하세요.

## 7. 빌드와 테스트

저장소 루트에서 실행합니다. 의존 도구가 있다면 다시 받을 필요가 없습니다.

```powershell
pwsh scripts\get-tools.ps1
dotnet build src\VideoCreator.App\VideoCreator.App.csproj -c Release
dotnet test --project tests\VideoCreator.Tests
```

[global.json](../../global.json)은 Microsoft.Testing.Platform runner를 지정합니다. 테스트 수는 변하므로 고정값을 수용 기준으로 삼지 않습니다. UI 번들을 바꾼다면 [ui/package.json](../../ui/package.json)의 `npm run build`, E2E는 실행 중 앱에 `node e2e.mjs <동영상> <URL>`을 사용합니다. E2E는 외부 서비스 사용·과금과 기존 스크린샷 갱신을 수반하므로 격리된 저장 위치를 지정하세요.

이번 자료 작성에서 실행한 검증은 [검증과 유지 관리](verification.md)에 따로 기록했습니다.

## 8. 오디오 사전 점검과 자동 복구

소재의 오디오가 손상되어 있을 수 있습니다(무선 마이크 연결이 끊긴 뒤의 주기적 왜곡, 진폭 클리핑, 무음 구간). 마이크 2개를 좌우 채널에 하나씩 녹음한 2인 녹음에서는 한쪽 마이크의 전원이나 설정 실수로 한 사람의 목소리만 매우 작아지기도 합니다. 파일을 등록할 때 판정하고, 생성을 시작할 때 자동으로 복구합니다. 편집 설정에서 「음성 선명화」를 켠 프로젝트에서는 이어서 목소리 이외의 잡음과 방 울림도 제거합니다.

| 구성 요소 | 위치 | 역할 |
|---|---|---|
| 판정 | `VideoCreator.Core/Audio/AudioHealth.cs` | 오디오를 한 번 디코딩해 판정합니다. 주기적 왜곡은 “32개 샘플 위치별 2차 차분 크기”의 편차로, 클리핑은 최대 진폭 연속 구간으로, 음 끊김은 완전한 0의 연속으로 찾습니다. 2채널이면 좌우 목소리 크기의 차이도 측정합니다. 결과는 `audio-health.v2.json`에 캐시합니다 |
| 좌우 음량 | `VideoCreator.Core/Audio/ChannelBalance.cs` | 100 Hz~4 kHz로 좁힌 100밀리초 단위 음량에서 각 채널의 배경음(하위 10%)과 누군가 말하는 동안의 목소리 크기(상위 5%)를 구합니다. 목소리 차이가 6 dB 이상이면 작은 쪽을 하나의 고정 게인(최대 30 dB)으로 큰 쪽에 맞춥니다. 시간에 따라 바뀌는 게인은 말을 많이 하는 사람에게 끌려가고 음량이 출렁이므로 쓰지 않습니다. 작은 쪽에 쓸 수 있는 목소리가 없으면(배경음보다 10 dB 이상 크지 않으면) 큰 쪽 소리를 좌우에 쓰고, 2초 이상 완전히 무음인 구간은 그동안만 다른 쪽 소리를 씁니다. 올린 마이크에는 다른 사람의 목소리도 늦게 들어가 메아리처럼 들리므로, 10밀리초마다 큰 목소리는 그대로 두고 다른 쪽을 차이에 따라 최대 10 dB 낮춥니다. 말이 시작되기 전에 되돌리고 천천히 낮춥니다. 올린 결과 −1 dBFS를 넘는 드문 피크는 그 앞뒤만 낮춥니다. 모두 이 PC에서 처리합니다 |
| 복구 | `audio-repair/vcrepair`(Python) | 음 끊김 구간 측정(완전한 0 앞뒤로 주변 소리보다 10 dB 이상 작은 부분까지 포함), 손상된 위치와 짧은 음 끊김 보간, 긴 음 끊김 메우기(다른 마이크의 같은 목소리, 또는 앞뒤 목소리의 연장과 주변 소리), Sidon(도쿄대학, MIT), 시간 어긋남 보정, 복구 후 확인(떨어진 부분이 남으면 다시 메움) 순으로 처리합니다. 시간 어긋남 보정에는 python-soxr를 사용합니다. PyPI에 Windows ARM64 빌드가 없어 소스에서 빌드한 ARM64 빌드(`audio-repair/wheels`, `scripts/build-soxr-arm64.ps1`로 다시 생성)를 포함하며, 설치 전에 SHA-256을 확인합니다. 주기적 왜곡이면 같은 화자의 정상 오디오로 작은 보정 망을 추가 학습하고 개선이 확인된 경우에만 사용합니다 |
| 선명화 | `audio-repair/vcrepair/clarity.py`(Python) | MossFormer2_SE_48K(ClearerVoice-Studio, Apache-2.0)로 48 kHz 그대로 목소리 이외의 소리와 잔향을 제거합니다. 4초 창을 3초씩 옮기며 처리하고 겹치는 부분은 sin²로 부드럽게 잇습니다. 지나치게 제거된 목소리 성분을 보완하기 위해 원래 소리를 −30 dB로 겹칩니다. 음역이 7 kHz에 미치지 않는 녹음(전화 등)에서는 Sidon으로 다시 만든 음성 중 원래 음역보다 위쪽만 더합니다. 10초마다 원래 음역 안을 비교해 STOI 0.75 이상·음량 차이 3 dB 이내인 구간에서만 사용합니다. 마지막으로 80 Hz 하이패스를 적용합니다. 2~5 kHz(목소리 명료도)가 ANSI S3.5 표준 음성 스펙트럼보다 약할 때만 최대 3 dB 올리고, 5~10 kHz 치찰음은 최대 6 dB 낮춥니다. 모두 선형 위상이라 영상과의 시간이 어긋나지 않습니다. 좌우가 같은 소리면 한 번만 처리합니다 |
| 통합 | `PipelineRunner.AudioRepairAsync` | 생성 시작 시(분석 전에) 호출합니다. 영상은 그대로 복제하고 복구한 오디오(FLAC)를 얹은 작업용 사본을 `cache/<sha>/audio-repair-v2/`에 만들어(좌우 음량도 맞추면 `audio-repair-v2-balance-v1/`, 음량만 맞추면 Python 없이 `audio-balance-v1/`) 소재의 `Path`를 바꿉니다. 원래 파일은 `OriginalPath`에 남습니다. 받아쓰기·음량·웃음은 복구한 오디오로 다시 구합니다 선명화도 하면 폴더 이름 끝에 `-clarity-v1`이 붙고, 선명화만 하면 `audio-clarity-v1/`입니다. 선명화는 복구와 음량 맞춤 뒤에 합니다. |
| 준비 | `PythonAudioRepairer` | 처음 사용할 때 uv로 전용 Python 3.12와 PyTorch를 준비합니다. Windows에서 CUDA 드라이버와 GPU 호환성을 확인하여 x64는 호환되는 CUDA 12.8 / 12.4 / 11.8 버전을, ARM64는 지원 시 네이티브 CUDA 13.4 버전을 선택합니다. ARM64 네이티브 버전이 호환되지 않으면 호환되는 x64 GPU 버전을 에뮬레이션으로 실행합니다. 사용 가능한 CUDA GPU가 없으면 CPU 버전을 사용합니다. 장치·버전별로 환경을 분리하고 SHA-256과 모델 실행 장치를 확인합니다 선명화용 `clearvoice`는 고정한 의존성을 유지하기 위해 `--no-deps`로 설치합니다. 선명화 이전에 준비한 환경은 다음 준비 때 부족한 것만 추가합니다. |

- 설정은 `VideoCreator:AudioRepair`(`Enabled`, `PythonExe`, `AutoSetup`, `Adapt`, `Device`, `BalanceChannels`)입니다. `Enabled=false`이면 경고만 표시합니다. `BalanceChannels=false`이면 좌우 음량을 맞추지 않습니다(기본값 `true`, `Enabled`와 별개로 작동). `Device=cpu`는 CPU를 지정하고 `Device=cuda`는 CUDA를 사용할 수 없으면 오류를 냅니다. `PythonExe`를 지정하면 해당 Python 환경을 사용합니다. 선명화는 프로젝트별 편집 설정 `speech_clarity`(기본값 꺼짐)로 선택합니다. `Enabled=false`이면 선명화도 할 수 없으며 그 사실을 경고합니다.
- Windows ARM64에서 CPU는 기본적으로 `env-arm64-cpu`(PyTorch 2.15.0, torchaudio 불필요)를 사용합니다. 준비에 실패하면 이유를 표시하고 `env-x64-cpu` 에뮬레이션으로 전환합니다. `VideoCreator:AudioRepair:Arm64Native=off`를 설정하면 CPU에서 x64 에뮬레이션을 사용합니다. ARM64 환경은 SHA-256으로 고정된 의존성 잠금 파일을 사용합니다.
- Windows x64 및 ARM64의 NVIDIA CUDA에서는 음성 선명화의 특징량, STFT, 역 STFT를 GPU에서 계산하고 가용 VRAM에 따라 창을 묶습니다. 정밀도는 FP32입니다. GPU 메모리가 부족하면 배치 크기를 줄이고, 그래도 실패하면 Sidon을 포함한 파일 전체를 CPU에서 다시 처리합니다. 결과와 로그에는 처리 장치, 아키텍처, 최대 VRAM, 단계별 시간 및 전환 이유가 기록됩니다. 시작 전 예상 시간에는 첫 다운로드가 포함되지 않습니다.
- 소스 버전을 미리 준비하려면 앱을 종료하고 `run.cmd --setup --with-audio-repair --no-start` 또는 `powershell -File scripts\get-audio-repair.ps1`을 실행하세요. 그렇지 않으면 복구가 필요할 때 자동으로 준비합니다.
- 판정은 메모리에서 수행하며 파일을 쓰지 않습니다. 13 GB, 37분짜리 실제 녹음에서 약 8초 걸렸습니다.
- 추가 학습은 Sidon의 특징 추출기(w2v-BERT 2.0)를 바꾸지 않습니다. 배포된 가중치가 고정되어 있기 때문입니다. 학습하는 것은 그 출력과 보코더 사이의 잔차 신경망입니다.
- CPU 복구는 GPU보다 오래 걸리며 화면의 예상 시간은 GPU 사용 기준입니다. Windows ARM64에서는 설치 중 실패한 `env`를 삭제할 필요가 없으며, 준비가 끝난 전용 환경을 다음부터 다시 사용합니다. 전용 환경 설치에 Windows 긴 경로 설정 변경은 필요하지 않습니다.
- 확인한 범위: 32샘플 주기 왜곡은 Shure MoveMic(MOTIV Video로 녹음) 녹음 1건에서 확인했습니다. 클리핑과 음 끊김 외의 다른 왜곡은 검출하지 않습니다. Windows ARM64에서 x64 CPU 환경과 네이티브 CUDA 13.4 모델 준비, 실제 녹음의 짧은 구간 GPU 복구·영상 재결합을 확인했습니다(추가 학습은 비활성). ARM64 전체 복구·추가 학습과 macOS는 확인하지 않았습니다.
- 좌우 음량 맞춤은 한쪽 마이크의 목소리가 약 15 dB 작은 67분짜리 2인 녹음에서 확인했습니다. 판정에 약 16초, 보정에 약 40초 걸렸습니다. 보정 후 두 화자의 평균 목소리 차이는 약 1 dB가 되었고, 올린 쪽에 들어간 다른 사람의 목소리는 약 4 dB 낮아졌습니다. 큰 쪽 목소리는 바뀌지 않았고, 피크를 낮춘 시간은 전체의 0.2%였습니다.
- 선명화를 확인한 범위: 일본어 합성 음성에 잡음을 더해 측정했습니다. 환기팬과 험(SNR 5 dB)은 SI-SDR 5.0→15.4 dB·ESTOI 0.77→0.93, 주변 말소리(5 dB)는 5.0→12.4 dB·0.71→0.91, 잔향(RT60 0.6초)은 SI-SDR 8.9→10.2 dB였습니다. 잡음 없는 음성은 거의 바뀌지 않습니다. 전화 대역(약 3.9 kHz까지) 음성에서는 잡음 제거만 하면 4~12 kHz 로그 스펙트럼 거리가 35.3 dB로 벌어졌습니다(높은 음역이 사라지기 때문). 대역을 보완하자 6.9 dB가 되었고, 세 구간 모두 STOI 0.83~0.85로 채택되었습니다. CPU(Core i7-13800H)에서는 채널당 녹음 길이의 약 1.5~1.9배가 걸렸습니다. 별도의 60분 합성 음성은 RTX 4060 Laptop GPU의 두 번째 실행에서 약 4분 42초가 걸렸습니다(1채널, 대역 보완 없음). 대역 보완에는 시간과 GPU 메모리가 더 필요합니다. 실제 녹음의 청취 평가(MOS)는 수행하지 않았습니다.
- 테스트는 `AudioHealthTests`(손상 판정, 좌우 음량 차이, 작업용 사본, 선명화 작업용 사본과 결과 읽기, GPU·CPU 선택)와 `audio-repair/tests`(장치 지정, 시간 보정, 선명화의 창·필터·대역 보완 판정)입니다.
---

