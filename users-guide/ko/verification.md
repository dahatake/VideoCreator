# 자료 검증과 유지 관리

<!-- language-nav -->
[日本語](../verification.md) | [English](../en/verification.md) | [한국어](verification.md) | [简体中文](../zh-CN/verification.md)
<!-- /language-nav -->

[처음 시작](start.md) / [가이드 목차](README.md) / [상세 개요](overview.md) / [엔지니어용](technical-reference.md)

[앱 README](start.md) / [가이드 목차](README.md) / [기술 참조](technical-reference.md) / [제작 방침](documentation-brief.md)

## 4개 언어 문서 이동 검증(2026-11-17)

사용자 입구를 간소화하고 원래 README 상세는 [상세 개요](overview.md)에 보존했습니다. 번역·그림은 `users-guide/en`, `users-guide/ko`, `users-guide/zh-CN`에 모았습니다. 저장소 루트에서 실행하세요.

```powershell
node scripts\verify-localized-docs.mjs
```

2026-11-17 검증 기록은 **원문 14개×4개 언어＝Markdown 56개, SVG 35개**가 대상입니다. [verify-localized-docs.mjs](../../scripts/verify-localized-docs.mjs)는 추적되지 않은 새 문서를 포함한 파일 목록, 번역 구조·요구 사항 ID, 로컬 링크·앵커, 같은 문서의 4개 언어 전환을 검증하고 실제 건수를 출력합니다. 모든 SVG(화면·모식도)의 구문·내장 PNG·제목과 설명의 유무·텍스트 넘침은 포함된 [validate.mjs](../tools/validate.mjs)로 검증합니다(번역 문서 검사도 함께 실행).

```powershell
node users-guide\tools\validate.mjs
```

별도 UI 검증은 리소스835개×4언어, LocalizationTests29개, 4언어 브라우저 작업(P1~P11 전체, P11 장면, 공통 BGM, 파일 선택·키보드 조작)에 합격했습니다. 앱 언어와 OS·브라우저 기본 대화상자 언어는 다릅니다. 새 클라우드 요청은 하지 않았으며 문서 검증이 Speech 정확도·최종 영상 품질 재측정을 뜻하지는 않습니다.

## 1차 자료와 검증 범위

이 가이드는 2026-12-05 작업 트리의 앱을 실제로 실행·조작하고 구현·설정·테스트와 대조하여 갱신했습니다. 특정 릴리스 태그에 대한 사양 보증은 아닙니다. 화면 문구·기본값·표시 조건은 [app.js](../../src/VideoCreator.App/wwwroot/js/app.js)와 실제 화면을, 처리 가능 여부는 실제 실행 결과를 우선했습니다.

| 설명 대상 | 확인 방법 |
|---|---|
| 시작·준비 | [run.cmd](../../run.cmd), [setup.ps1](../../scripts/setup.ps1), [AppOptions](../../src/VideoCreator.App/AppOptions.cs) |
| 화면·입력·조작 | [app.js](../../src/VideoCreator.App/wwwroot/js/app.js)와 실제 브라우저 |
| API·승인·처리 조건 | [Api.cs](../../src/VideoCreator.App/Api.cs), [JobQueue](../../src/VideoCreator.App/JobQueue.cs), 기존 [HTTP 예시](../../src/VideoCreator.App/exports.http) |
| 모델·처리·출력 | [Models](../../src/VideoCreator.Core/Models/Models.cs), [PipelineRunner](../../src/VideoCreator.Core/Pipeline/PipelineRunner.cs), Renderer, QaEngine |
| Azure 전제 | Microsoft Learn [Fast Transcription](https://learn.microsoft.com/en-us/azure/ai-services/speech-service/fast-transcription-create) 및 구현의 연결·인증 코드 |
| 화면 SVG | 실제 앱을 Edge에서 조작해 촬영하고, PNG와 번호가 붙은 빨간 테두리를 SVG에 담음([capture.mjs](../tools/capture.mjs)). 모식도와 구별 |
| 설명·그림의 일관성 | 로컬 링크·제목 앵커·XML·이미지 삽입·문자 영역·브라우저 렌더링 기계 검증 |

### 이번 실행 확인

- 실행 중인 앱의 출력을 잠그지 않도록 **독립된 artifacts 출력 위치**에 Release 빌드(경고 0, 오류 0).
- 4개 표시 언어(일본어·영어·한국어·중국어 간체) 각각에 대해, 빈 전용 디렉터리에 [seed.cs](../tools/seed.cs)로 합성 소재를 만들고 전용 DataDir·ProjectsDir·포트·LLM 미사용으로 실행한 뒤 [capture.mjs](../tools/capture.mjs)를 실행. 4개 언어 모두 통과.
- 각 언어에서 실제 UI로 권리 확인→P4 후보 생성→확인 화면→최종 내보내기까지 조작하고, 최종 QA의 하드 항목이 모두 통과함을 확인.
- `mp4` / `srt` / `ass` / `editplan` / `metadata` / `thumb1` / `thumb2` / `thumb3`의 8개 키를 해당 API로 가져올 수 있음을 확인.
- **AI에 연결하지 않고 시리즈를 켜서 생성하면 장 제목을 만들 수 없어 `E-TELOP-SUMMARY`로 중단됨**을 4개 언어에서 확인. 따라서 시리즈에는 AI 연결이 필요하다고 각 문서에 명시했습니다(이전 기록의 「LLM 없이 시리즈 후보 생성」은 현재 동작에서 재현되지 않습니다).
- 브라우저 페이지 오류가 0건임을 확인.
- 화면 문구와 문서를 대조해 차이를 수정(예: 「오늘의 주제」「장면 설명」의 설정 위치, 프로젝트를 열 때 이어지는 위치, 패턴 복수 선택, 쇼트 동영상 칸, 내보내기 완료 화면 구성, 후보 화면의 「다른 후보 생성」). 앱 내 도움말의 「장면 설명」이 오프닝·클로징에도 표시된다고 읽힐 수 있어, 구현(표시하지 않음)에 맞게 도움말 문장을 수정.

**이번에 실행하지 않은 것:** 실제 Azure/Copilot으로 소재 전송, AI 연결 시의 시리즈 생성과 후보 내용, 실제 발화 인식 정확도 시험, 모든 패턴 생성, 모든 OS 대화 상자·저장 위치 이동·삭제 조작, SNS 게시, 제3자 초보자의 사용성 평가. 이 기능 설명은 소스와 기존 테스트를 근거로 하며 이번 실행 결과와 구별합니다.

음량 등의 QA를 통과하는 합성 데이터를 사용한 것은 실제 음성과 내용이 일치한다는 증거가 아닙니다. 실제 사용에서는 직접 허가받은 소재로 첫 한 편을 확인하세요.

## 내보내기 결과물 UI 회귀 확인(2026-11-11 추가)

- [ExportArtifactTests](../../tests/VideoCreator.Tests/ExportArtifactTests.cs): 결과물 절대 경로·누락·형식, 저장된 게시글, 텍스트 65,536자 제한, 전체 가져오기, 영상 Range 응답, 편집 후 무효화를 실제 API로 확인.
- [verify-export-artifacts.mjs](../../ui/verify-export-artifacts.mjs): Edge에서 실제 합성 H.264 영상 재생·탐색, 영상별 경로·복사 대상, 저장 시 원래 파일명, 게시글 읽기 전용 표시, 이미지·텍스트 미리 보기, 완료 후 자동 표시, 실패 표시·재시도, 좁은 화면, 화면 전환 경쟁 확인. API는 fixture이며 클립보드도 사용자 내용을 덮어쓰지 않는 테스트 구현. 탐색기 실제 실행·SNS 게시 미실행.
- [verify-multi-export.mjs](../../ui/verify-multi-export.mjs): 기존 승인·일괄 내보내기 흐름 회귀 확인.

격리 앱을 시작해 health 응답을 확인한 후 실행합니다(URL은 실행 포트에 맞춤).

```powershell
dotnet test --project tests\VideoCreator.Tests --filter-class VideoCreator.Tests.ExportArtifactTests VideoCreator.Tests.ApprovalExportTests VideoCreator.Tests.PostCopyTests
node ui\verify-export-artifacts.mjs http://127.0.0.1:18788
node ui\verify-multi-export.mjs http://127.0.0.1:18788
```

## 스크린샷 재생성

[users-guide/tools](../tools)의 스크립트 3개로 가이드의 화면 그림을 언제든 다시 만들 수 있습니다. 그림의 번호와 [화면 설명](screens.md)의 표가 대응하므로 UI가 바뀌면 그림과 표를 함께 갱신합니다.

| 스크립트 | 역할 |
|---|---|
| [seed.cs](../tools/seed.cs) | 빈 디렉터리에 260초 합성 동영상(테스트 패턴＋사인파), 프로젝트 「guide-demo」, 전사 캐시를 만듦 |
| [capture.mjs](../tools/capture.mjs) | 전용 인스턴스에서 후보를 생성하고, 나머지가 생성되는 동안 첫 미리 보기를 촬영한 뒤 검토 및 수정으로 이동. 빨간 테두리와 번호를 넣은 SVG를 출력하고, 최종 QA·출력 키 8개·AI 미연결 시 시리즈 중단을 검증한 뒤 `PASS` 표시 |
| [validate.mjs](../tools/validate.mjs) | SVG 구문·내장 PNG·제목과 설명·외부 참조와 스크립트 금지·텍스트 넘침·Edge 렌더링, 번역 문서 구조를 검사 |

### 1. 전제

.NET SDK 10, FFmpeg·글꼴·모델, Node.js, OS에 설치된 Microsoft Edge를 사용합니다. 앱 사용자는 Node.js가 필요 없지만 **화면을 다시 만드는 개발자에게는 필요**합니다. Playwright는 [ui/package.json](../../ui/package.json)의 기존 의존성을 사용합니다. 의존성이 없다면 `ui`에서 `npm ci`를 실행하세요. 브라우저 추가 다운로드는 필요 없습니다.

명령은 저장소 루트 PowerShell에서 실행합니다. 예시 경로를 본인 작업용 경로로 바꾸세요.

### 2. 격리 fixture 준비

[seed.cs](../tools/seed.cs)는 기존 데이터가 있는 폴더를 거부합니다. 언어마다 새 빈 디렉터리를 사용하세요(촬영 중 후보·내보내기를 만들기 때문에 같은 데이터를 재사용하면 화면이 달라집니다).

```powershell
dotnet run --file users-guide\tools\seed.cs -- C:\Temp\VideoCreatorGuideCapture
```

만들어지는 것은 260초 테스트 패턴 동영상과 사인파, 프로젝트/소재 DB 기록, [talk_transcript.json](../../tests/VideoCreator.Tests/Fixtures/talk_transcript.json)을 130초 어긋나게 두 번 나열한 전사 캐시입니다. 자막은 **이 사인파를 인식한 결과가 아닙니다**. 처음의 130초 fixture는 무음 컷 후 두 편 분량의 최소 길이를 채우지 못해 연장했습니다.

ASR 캐시 방식·사전·ASR Name이 바뀌면 seed.cs의 캐시 키도 함께 갱신하세요. 검증용 엔드포인트를 실제 사용에 전용하지 마세요.

### 3. 전용 포트 실행

먼저 실행 중인 앱의 출력과 충돌하지 않도록 리포지토리 안의 독립된 출력 위치에 빌드합니다(FFmpeg·글꼴을 리포지토리의 `tools`에서 찾으므로 출력 위치는 리포지토리 안이어야 합니다).

```powershell
dotnet build src\VideoCreator.App -c Release --artifacts-path .tmp-guide\build
```

다음으로 새 PowerShell에서 아래를 실행합니다. 실행 중인 앱이나 실제 프로젝트의 DataDir는 지정하지 않습니다. 추가 Dictionary 환경 변수 등 실제 사용의 덮어쓰기 설정이 남아 있지 않은 터미널을 사용합니다. 빌드 출력에서 직접 실행하므로 정적 파일(wwwroot)을 찾을 수 있도록 `ASPNETCORE_ENVIRONMENT=Development`도 지정합니다.설정 화면 촬영에서 `appsettings.json`의 연결 설정을 읽도록 `src\VideoCreator.App`으로 이동한 뒤 실행합니다(리포지토리 루트에서 실행하면 읽히지 않아 설정 화면 촬영이 실패합니다).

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

포트가 사용 중이면 다른 포트를 지정하고 이후 URL도 맞춥니다. LLM은 비활성이고 ASR은 fixture 캐시를 읽습니다. 캐시가 일치하지 않아도 외부 서비스가 아니라 loopback의 미사용 포트에서 실패하는 구성입니다.

### 4. 캡처·검증

실행한 뒤 다른 터미널에서 언어를 지정해 촬영합니다. 일본어는 `users-guide/images`, 다른 언어는 `users-guide/<언어>/images`에 출력됩니다. 언어당 몇 분 걸립니다.

```powershell
node users-guide\tools\capture.mjs http://127.0.0.1:18765 --lang ko
node users-guide\tools\validate.mjs
node scripts\verify-localized-docs.mjs
git diff --check -- README.md users-guide
```

capture.mjs는 loopback이 아닌 URL을 거부하고 작업 PC의 경로와 승인자 계정 이름을 회색으로 가립니다. 마지막에 `PASS (ko): …`가 표시되면 성공입니다. 언어를 바꿀 때는 앱을 멈춘 뒤 새 빈 디렉터리로 seed부터 다시 합니다. 촬영 후에는 실행 터미널에서 Ctrl+C를 누르고(Windows 버전은 알림 영역에 상주하므로, 멈추지 않으면 알림 영역의 VideoCreator 아이콘을 마우스 오른쪽 단추로 클릭해 「종료」) 전용 디렉터리와 빌드 출력을 삭제하세요.

## 갱신 체크리스트

1. UI 레이블·초기값·표시 조건이 바뀌면 [화면 설명](screens.md)과 캡처를 갱신한다.
2. 설정·API record·오류·상태가 바뀌면 [설정·API](configuration-api.md)와 조작 예시를 갱신한다.
3. 출력 키·QA·캐시·시간축이 바뀌면 [기술 자료](technical-reference.md)와 seed/capture를 갱신한다.
4. 처음 필요한 권한·요금·전송 대상이 바뀌면 [빠른 시작](quickstart.md)과 [README](overview.md)를 갱신한다.
5. SVG를 기계 검증하고 주요 그림을 눈으로 읽을 수 있는지 확인한다. 링크 검증은 외부 URL 가용성이나 설명의 진위까지 증명하지 않는다.
6. 개발자가 아닌 첫 사용자에게 가이드만으로 한 편을 내보내도록 하고 헷갈린 입력란·실패 조건을 기록한다. 이번에는 이 제3자 평가를 실행하지 않았다.
---

