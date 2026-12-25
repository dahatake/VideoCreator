# VideoCreator

<!-- language-nav -->
[日本語](../overview.md) | [English](../en/overview.md) | [한국어](overview.md) | [简体中文](../zh-CN/overview.md)
<!-- /language-nav -->

[처음 시작](start.md) / [가이드 목차](README.md) / [상세 개요](overview.md) / [엔지니어용](technical-reference.md)

## 문서

언어를 선택하면 해당 언어의 전체 문서 안내가 열립니다. 사용자 가이드, 프로젝트 요구 사항과 구현 기록, 조사 보고서, Cowork 프롬프트로 구성되어 있습니다.

| 언어 | 문서 시작 |
|---|---|
| 日本語 | [일본어 README](../overview.md) |
| English | [영어 문서](../en/overview.md) |
| 简体中文 | [중국어 간체 문서](../zh-CN/overview.md) |
| 한국어 | [한국어 README](overview.md) (현재 페이지) |

### 표시 언어와 동영상 언어

화면의 언어 선택에서 일본어·영어·중국어(간체)·한국어를 선택할 수 있습니다. 표시 언어는 브라우저에 저장되며 동영상 언어와 독립적입니다. 프로젝트 화면의 동영상 언어(`ja-JP` / `en-US` / `zh-CN` / `ko-KR`)는 원본 발화에 맞추세요. 자막은 원래 언어의 발화를 그대로 유지하며 자동 번역하지 않습니다. 훅·제목·반응 문구·장면 전환 카드·시리즈 라벨·게시용 문장도 동영상 언어를 사용합니다. 기존 편집 계획은 생성 당시의 언어를 유지하므로 동영상 언어를 바꾸면 새로 생성하세요.

중국어·한국어 렌더링에는 `scripts/get-tools.ps1`에서 받는 Noto Sans CJK SC / KR(OFL)이 필요합니다. 없으면 내보내기 시 명시적인 오류를 반환합니다. 번역 문서는 `users-guide/`에 원문과 같은 구조로 배치합니다. 기존 일본어 스크린샷은 번역 문서에서도 촬영 당시의 실제 화면으로 취급합니다.

긴 동영상을 고르고 **편집 패턴만 선택**하면 AI가 핵심 장면을 찾아 자막·강조 텔롭을 넣은 **세로형 짧은 영상(1080×1920)**을 자동으로 만드는 로컬 웹 앱입니다(「출력 방향」은 기본적으로 입력에 맞추므로 가로 영상에서는 가로 1920×1080이 되며, 세로 9:16으로 고정할 수도 있습니다).

## 처음 사용하는 분께: 준비 → 조작 → 결과물

**사용 권리를 가진 원본으로 게시 전에 확인할 수 있는 자막 영상을 만드는 앱입니다.** 원본을 고른 것만으로 공개되지 않습니다. 후보를 비교·수정하고 내보낸 파일을 직접 게시합니다.

| 준비할 것 | 앱에서 할 일 | 얻는 것 |
|---|---|---|
| Windows 10/11(x64 / ARM64), 인터넷, 저장 공간 | `run.cmd`로 필수 도구 설치·실행 | 본인 PC 브라우저에서 사용하는 로컬 웹 앱 |
| 이용 허가를 확인한 MP4 / MOV / MKV / WebM(10초~3시간). 자막이 필요하면 발화 영상 | 프로젝트 생성, 원본 추가·권리 확인 | 원본 분석 정보·시간 포함 전사 |
| **본인** Azure Speech 지원 리소스·엔드포인트·사용 권한. AI 선정 시 Microsoft Foundry 배포 또는 로그인된 Copilot CLI | 패턴 선택, 비용·전송 대상 확인 후 생성 | 최대 3개 짧은 영상 후보·저해상도 미리 보기(조건에 따라 3개 미만) |
| 내용 확인 시간 | 자막·소리·추출 구간 확인, 필요시 수정·내보내기 | MP4(세로 1080×1920/가로 1920×1080, H.264/AAC), SRT, ASS, 편집 계획 JSON, 썸네일 3장, 게시용 메타데이터 제안 |

![준비부터 결과물까지](images/overview.svg)

처음에는 **동영상 한 편+P4 「클립 추출(긴 영상→30초)」+표준 필터링**을 권장합니다. 시리즈를 켜면 핵심 장면 후보 대신 긴 영상 전체를 전편·후편 등으로 나눕니다(장 제목을 AI가 만들기 때문에 설정에서 AI〔Microsoft Foundry 또는 GitHub Copilot〕에 연결해야 합니다). BGM, 다중 카메라, 오프닝, 장면 전환은 먼저 한 편을 내보낸 뒤 시도하세요.

> **중요**: 로컬 웹 앱이지만 보통 자막용 음성을 Azure Speech로 전송합니다. 「LLM 미사용」「LLM 미사용 모드」는 완전한 오프라인이 아닙니다. 화면 권리 확인·자동 QA도 실제 이용 허가·내용 충실성·게시 대상 약관을 보장하지 않습니다. 예시 엔드포인트는 배포자의 것이므로 본인 값으로 바꾸세요. 설정은 기본적으로 Azure 리소스 생성·엔드포인트 변경까지 수행하지 않습니다(`run.cmd --provision-azure`를 붙인 경우에만 azd로 리소스를 만들고 그 엔드포인트를 환경 변수로 사용하며, `appsettings.json`은 바꾸지 않습니다).

### 문서 안내

목적별 읽기 순서는 사용자 가이드 목차에서, 전체 계층은 아래에서 확인할 수 있습니다.

- **사용자 가이드** — [가이드 목차](README.md)
  - [빠른 시작](quickstart.md)
  - [화면·구성 요소 설명](screens.md)
  - [문제 해결·QA](troubleshooting.md)
  - [설정·API 참조](configuration-api.md)
  - [소프트웨어 엔지니어용 기술 참조](technical-reference.md)
  - [검증·스크린샷 재생성](verification.md)
  - [제작 방침](documentation-brief.md)
- **프로젝트 문서**
  - [제품 요구 사항(PRD)](docs/PRD.md)
  - [구현·검증 기록](docs/IMPLEMENTATION.md)
  - [분석·조사 보고서](docs/VideoCreator-AnalyticsReport.md)
- **Cowork**
  - [VideoCreator 프롬프트](work/VideoCreator-Prompt.md)

![후보 비교 화면(합성 영상·테스트 전사를 사용한 실제 화면)](images/screen-candidates.svg)

스크린샷은 실제 앱 캡처를 SVG에 삽입한 것입니다. 표시 자막은 테스트용이며 합성 영상·음성의 인식 결과가 아닙니다. 화면 비용은 계산값이지 이번 실제 과금 내역은 아닙니다.

- 요구 사항: [docs/PRD.md](docs/PRD.md) / 조사: [docs/VideoCreator-AnalyticsReport.md](docs/VideoCreator-AnalyticsReport.md)
- 구현·검증 기록: [docs/IMPLEMENTATION.md](docs/IMPLEMENTATION.md)

## 주요 기능

**화자별 자막 색상**: 여러 화자를 구분할 수 있으면 미리 보기, 내보낸 동영상, ASS 자막에서 화자마다 다른 글자 색상을 사용합니다. 음성 인식으로 여러 화자를 구분할 수 없는 경우에는 마이크가 좌우로 분리된 2채널 녹음의 음량 차이도 활용합니다. 화자가 한 명이거나 발화자를 구분할 수 없으면 흰색으로 표시합니다. SRT에는 색상을 적용하지 않습니다. 기존 미리 보기를 갱신하려면 후보를 다시 생성하세요.

| | |
|---|---|
| 원본 | 끌어서 놓기/전체 경로 지정. ffprobe 검증(VFR·회전·음성 없음 탐지). 권리 확인 필수 |
| 전사 | Azure AI Speech **Fast Transcription**(단어 타임스탬프·화자 분리·구문 목록, 기본은 키 없는 인증. API 키 인증도 선택 가능) |
| 선정 | Microsoft Foundry(**Structured Outputs**) 또는 **GitHub Copilot(OS에 설치된 CLI를 SDK로 호출)**. 긴 영상은 신호 필터링·분할·재순위화. 실패 시 음성 고조 구간으로 선정 |
| 편집 | 문장 경계 스냅, 길이 맞춤, 콜드 오픈(선공개), 무음 점프 컷+펀치인, 9:16 흐린 배경 |
| 텔롭 | 일본어 줄바꿈 규칙(조사·작은 글자로 시작하지 않음, 균형 잡힌 2분할), 강조·훅·제목, 넘침 방지 자동 축소 |
| 품질 | 자동 QA(PRD §13): 길이·해상도·**−14 LUFS / −1 dBTP**·**텔롭 안전 영역 실측**·발화 중 컷·**텔롭 사실 확인**·권리. 하드 위반은 내보내기 금지 |
| 출력 | MP4(H.264/AAC)·SRT·편집 계획 JSON·ASS·썸네일 3장·게시용 메타데이터 제안 |
| 전편·후편 | **AI 연결 필요**(장 제목을 AI가 만들기 때문. 미연결 시 `E-TELOP-SUMMARY`로 중단). **편수(2~20) 또는 편당 길이(예: 15분)**를 지정하면(선택 즉시 편당 길이 기준, 전사 완료 시 무음 컷 후 추정 표시) 긴 영상 전체를 동일 편집(자막·강조·점프 컷·세로형·QA)으로 **전편/후편(3편은 중편, 4편 이상은 제n화)**으로 나눕니다. 경계는 시계가 아니라 **주제 경계**(AI 챕터+어휘·의미(임베딩) 변화+전환어. **먼저 주제 경계만 후보로 삼고 길이가 다소 달라도 경계를 우선**. 부족할 때만 경고 후 길이 우선)와 **발화 경계**(앞 문장 완결 여부, 다음이 「그래서」「그러니까」처럼 이어지는지, 웃음 직후인지, 영상 암전·컷)를 바탕으로 동적 계획법을 써서 편수·균등 길이를 맞춥니다. 「그렇지만」「이거 좀」 같은 미완결 부분을 피하고 전사에 마침표가 빠진 문장 끝도 쉼으로 보완합니다(주제 도중 분할·말 도중 끝난 파트는 경고. [docs/IMPLEMENTATION.md §14·§15](docs/IMPLEMENTATION.md)). 각 파트는 「핵심 장면 선공개→이전 파트 요약→본편(챕터 제목)→『~에 계속』·다음 예고」. 메타데이터에는 YouTube 조건을 충족한 챕터·시리즈 링크란이 포함됩니다(3분 초과이므로 #Shorts 없음) |
| 오프닝·클로징 | 채널 **오프닝/클로징 영상**을 「3. 편집 설정」에서 폴더 단위 등록(파일명 Opening / Closing으로 판별, 9:16·16:9가 있으면 출력에 맞게 선택, 권리 확인 필수). 오프닝은 선공개 뒤, 클로징은 마지막. 음량을 본편에 맞춘 뒤 전체 −14 LUFS 정규화. **출력(1080×1920)보다 작은 영상은 등록 시 한 번만 화질 개선**(lanczos 확대에 AI 초해상도 Real-ESRGAN 윤곽 세부만 추가. 해당 영상에서 lanczos보다 원본에 충실한지 VMAF·XPSNR 실측 후 유리할 때만 사용. GPU로 한 편 1~2분, 백그라운드) |
| 반응 정지 카드 | AI 반응 코멘트(P3)는 발언 직후, 전환 카드는 주제 전환에 영상·원음을 멈추는 **2~3초(기본 2.5초) 카드** 삽입. 일반 전환 카드는 전체 화면의 등록 이미지(없으면 자체 배경 패널) 위에 글자가 나타나고 카드 전용 BGM 후 본편 재개. AI가 앞뒤 장면으로 **시청자 반응**(「말도 안 돼!」「멋진데!」 같은 코멘트·칭찬·공감)을 작성(AI 없으면 정형문). 「자동(권장, 기본)/반응 텔롭(영상 정지 없음)/카드」 선택 가능. 자동은 발언이 끝나고 쉼이 있는 곳만 카드, 문답 중·다른 카드 근처·정지 시간이 본편 10% 초과이면 오버레이(이유는 메모). AI 글은 승인 전 내보내기 불가. 확인 화면에서 수정·승인·개별 켜기/끄기. 자막·효과음·챕터는 삽입만큼 자동 이동, 카드 위 일반 자막 없음. **P3**는 참고 버라이어티 영상 실측에 맞춰 카드를 무음의 "간"(미색 배경에 진한 정지 글자, BGM·효과음 없음, 장면 전환 카드는 한 편에 1장까지)으로 하고, 문자는 「！」를 쓰지 않는 편집자의 차분한 한마디(「。」로 끝남)로 합니다. 이미지가 있는 카드는 이미지를 자르지 않고 흰색 테두리 글자를 이미지 밖(가로 영상은 아래, 세로 영상은 위)에 표시합니다. 오버레이는 발언 0.6초 뒤(바로 뒤에 컷이 있으면 그 컷)에 오른쪽 아래 빨간 상자로 2.4초 표시([구현·검증](docs/IMPLEMENTATION.md#10-오프닝클로징장면-전환의-반응-카드)) |
| 다중 원본 자동 동기화 | 같은 장면의 여러 카메라·화면 녹화를 **음성으로 1프레임 미만 자동 동기화**. 녹화 시작이 몇 분 달라도 전체에서 탐색하며 음성 트랙이 영상보다 늦게 시작하는 파일도 올바로 처리, 장기 녹화 **시계 어긋남(ppm)도 측정·보정**. 여러 구간이 일치할 때만 채택, 어긋남(ms)·드리프트·일치 구간 수 표시. 음성 없는 원본은 촬영 시간으로 맞추고 경고 |
| 화면 해설(P10) | **PC 화면 녹화+발표자 카메라** 자동 구분(낮은 움직임·얼굴 유무, 근거 표시). 화면 조작 중(「여기」「클릭」 등 화면 지시 발화 포함)은 **화면+발표자 원형 인셋**(발표자 카메라에 2명이 보이면 TV 프로그램처럼 왼쪽 위·오른쪽 위 인셋에 1명씩, 떨어져 앉은 3명은 왼쪽 위·위 가운데·오른쪽 위 인셋에 1명씩), 화면이 멈추면 **발표자 전체 화면**. 세로형은 글이 읽히도록 **조작 위치로 자동 줌·팬**, 인셋은 조작·글자 많은 곳을 피해 모서리에 배치, 텔롭은 화면과 겹치지 않음([구현·검증](docs/IMPLEMENTATION.md#11-다중-원본-자동-동기화와-화면-해설p10-화면-녹화발표자-인셋)) |

편집 패턴 **P1~P14 모두** 사용 가능합니다(BGM·효과음, 반응·의성어 텔롭, 얼굴 추적 세로화, 다중 카메라 전환, 화면 녹화+인셋, 인물+자료 PiP, 비트 동기, 배속 포함. P12 「ショート動画（縦 9:16）」(쇼트 영상, 세로) 외에 P13 「ニュース（キャスター＋資料）」(뉴스: 앵커+자료)와 P14 「デモ動画（ライブデモの解説）」(데모 영상: 라이브 데모 해설)는 가로 16:9용입니다. [presets/](../../presets)). 긴 영상 필터링(절약/표준/전체 텍스트)은 화면에서 선택합니다. 장면 승인·원본 슬라이드 대체·배치 제한은 [P11 상세](docs/IMPLEMENTATION.md)를 확인하세요.

“2. 패턴 선택”에서 여러 패턴을 선택해 한 번에 각각의 후보를 만들 수 있습니다. 생성은 순서대로 진행되며 진행 상황과 결과를 각각 확인할 수 있습니다. 표시된 비용은 패턴 하나의 예상치이며 여러 패턴의 총액이 아닙니다.

오프닝·클로징 등록은 **「폴더 선택…」의 폴더 선택 화면**(.NET 표준 `FolderBrowserDialog`. 탐색기와 같은 주소창·검색·빠른 접근, 이전 폴더 기억)을 사용할 수 있습니다. 선택 후 권리 확인·「등록」을 누르세요. 전체 경로 수동 입력도 유지하며 취소 시 입력은 바뀌지 않습니다.

카드 이미지가 없다면 **「영상에서 장면 전환 이미지 만들기」**에서 프로젝트별 [만들기]/[만들지 않음]을 선택합니다(기본 [만들지 않음], 기존 이미지 프로젝트는 [만들기]). 만들기를 고르면 권리 확인된 원본 또는 **등록된 오프닝·클로징 영상**(세로·가로 각 버전)에서 최대 2~6장(기본 4장)을 추출할 수 있습니다. 오프닝·클로징은 등록 시 권리 확인을 근거로 사용하며 미등록 파일은 지정할 수 없습니다. 등록 해제하면 해당 이미지도 사용하지 않습니다. 만들지 않음은 생성 파일을 지우지 않고 이후 후보에서 사용하지 않습니다(전환은 문자 카드). 영상 변화·밝기·시간 분포를 이용하고 검정·흰색·유사 이미지를 제외합니다(정지 영상은 지정 수보다 적을 수 있으며 의미상 핵심 장면 보장 아님). 이미지·원본 시간을 화면에서 확인할 수 있습니다. 외부 AI 전송 없이 프로젝트 `scene-cards`에 PNG를 저장하며 공통·생성 이미지를 덮어쓰지 않습니다. 생성 후 전환이 켜지고 **이후 생성·재생성 후보**에서 순서대로 사용합니다. 공통 등록 이미지가 있으면 우선합니다. 문자 카드·AI 글 승인 흐름은 유지하며 추출 원본 권리 확인이 해제되면 이미지 사용 내보내기도 막습니다.

「생성」·내보내기·「미리 보기 업데이트」 중에는 **전체 진행률**과 **현재 하위 작업 진행률**을 표시합니다. 프록시·샷 탐지·미리 보기 합성·내보내기는 FFmpeg `-progress`(출력 완료 시간÷출력 길이) 실측이며 전체 막대는 역행하지 않습니다. 전사·AI 선정 등 측정 불가 처리는 숫자를 만들지 않고 불확정 막대를 표시합니다. 실측 중 하위 작업은 경과 시간으로 남은 시간도 추정합니다. 재미리 보기 진행률은 `GET /api/editplans/{id}/preview/progress`([progress.http](../../src/VideoCreator.App/progress.http)).

「검토 및 수정」 단계의 후보 목록(시리즈도 동일)에서 후보별 **「이 내용으로 승인」** 후 **하나 또는 여러 개**를 선택해 「승인한 영상 내보내기」로 일괄 내보낼 수 있습니다. 당시 편집 계획 SHA-256 지문·승인자·일시를 기록합니다. 승인 후 확인·수정으로 바꾸면 「승인 후 수정됨(재승인 필요)」으로 바뀌며 재승인 전 내보낼 수 없습니다. 하드 QA 실패 후보는 승인 불가입니다. 일괄은 전체 사전 검증 후 하나라도 미승인·수정됨·처리 중·실패이면 **모두 시작하지 않고** 이유를 표시합니다. 순위(시리즈는 파트)순 한 편씩 처리하고 대기 중 편집하더라도 승인 시점 내용으로 내보냅니다. 각 후보에 진행률·완료 링크·실패 이유를 표시하며, 내보내기는 대기 중이든 출력 중이든 일시 중지·재개·취소할 수 있습니다(불완전 파일은 공개하지 않고, 재개하면 처음부터 다시 내보냄). 모든 프로젝트의 실행 중·일시 중지된 분석과 내보내기는 화면 위쪽의 **실행 중인 작업**에서 함께 확인·조작할 수 있습니다. 영상별 확인 화면의 개별 내보내기도 계속 사용할 수 있습니다([exports.http](../../src/VideoCreator.App/exports.http)). 내보낸 영상·자막·섬네일·게시글은 마지막 단계 「결과물」에서 확인합니다(보기 전용이며 여기서는 내보내기를 시작하지 않습니다).

**[설정]→「프로젝트 저장 위치」**에서 폴더를 입력하거나 OS 「폴더 선택…」으로 고르고 현재 내용을 [모두 이동]/[이동하지 않음] 중 선택합니다(기본 선택 없음). 「내용 확인」으로 프로젝트·기타 파일·합계 크기·같은 드라이브 여부·여유·문제를 확인 후 변경합니다. 같은 드라이브는 폴더 이름만 바꾸고, 다른 드라이브는 복사·파일 수/크기 대조 후 원본을 지웁니다. 이동 대상의 저장된 절대 경로는 단일 트랜잭션으로 갱신합니다(기록 FFmpeg 명령은 유지). 동명 충돌·용량 부족·자기 내부 또는 프로젝트 내부 선택·생성/내보내기 중이면 이동하지 않습니다. 중간 실패 시 이동·잔여 항목을 표시하며 앱 중지 후 다음 실행 때 `projects-move.json`으로 복구합니다. 프로젝트 상태는 각 폴더의 `.videocreator\state.json`에, 전사 등 작은 분석 결과는 `.videocreator\cache`에 변경 몇 초 뒤 자동 저장됩니다(폴더 안 경로는 상대 경로). 다른 컴퓨터에서 저장 폴더를 지정하면 아직 없는 프로젝트는 시작 시 복원됩니다. **「프로젝트 저장 폴더 확인」**으로 목록을 보고 없는 프로젝트를 추가할 수 있습니다. 같은 프로젝트가 이미 있으면 [병합] 또는 [덮어쓰기]를 명시적으로 선택합니다. 병합은 같은 종류·ID의 기존 정보를 이 장치 우선으로 유지하고 저장 폴더에만 있는 정보를 추가합니다. 덮어쓰기는 확인 후 해당 프로젝트의 등록 정보만 원자적으로 바꿉니다. 어느 방법도 미디어 파일이나 다른 프로젝트를 삭제하지 않습니다. 공유 스냅샷이 다른 장치에서 바뀌면 자동 저장은 이를 덮어쓰지 않고 선택을 기다립니다. 실행 중 작업·앱 공통 BGM·오프닝/클로징·설정과 연결 정보는 포함되지 않습니다. 폴더 밖 원본 영상은 찾을 수 없는 항목으로 표시되므로 같은 위치로 복사하거나 다시 추가하세요.

여러 장치에서 같은 저장 위치를 사용하려면 OneDrive 등 동기화 폴더를 각 장치의 프로젝트 저장 위치로 지정하세요. 이전 장치에서 앱을 닫고 동기화가 완료될 때까지 기다린 뒤 다음 장치에서 여세요. 두 장치에서 동시에 편집하지 마세요. 기존 프로젝트 변경은 다른 장치에 자동 적용되지 않으므로 스냅샷을 확인한 뒤 병합 또는 덮어쓰기를 선택하세요.

이름 충돌 참고: 전체 이동을 취소하는 대신, 이름이 같은 폴더나 파일만 덮어쓰지 않고 원래 위치에 남깁니다. 나머지 항목을 이동해 새 프로젝트 저장 위치를 적용하고, 결과에 남은 항목과 이유를 표시합니다.

「1. 원본 선택」 파일 선택/드롭은 128 MiB 초과 MOV 등 큰 파일을 지원하며 앱 자체 수신 크기 상한을 두지 않습니다. `ASPNETCORE_TEMP`(미설정 시 OS 임시 폴더)에 버퍼링한 뒤 프로젝트 `assets`로 복사하므로 두 곳에 각각 원본 크기 여유가 필요합니다. 같은 드라이브라면 약 2배를 확보하세요. **전체 경로면 복사가 필요 없습니다**(원본 참조). 다른 API 상한은 바꾸지 않습니다.

단일·일괄 내보내기 모두 설정에 저장한 출력 파일 이름 형식을 사용합니다. 기본 형식에는 프로젝트 이름과 영상의 짧은 요약이 들어갑니다. 지정 방법은 [빠른 시작](quickstart.md)을 참조하세요.

## 필요한 것

- Windows 10/11(x64 / ARM64)·인터넷. **다른 소프트웨어는 `run.cmd`가 자동 설치**(아래).
- Azure(자막 전사 필수, 선정 AI 선택): Microsoft Foundry(Azure AI Services) 리소스 1개와 사용자 `Cognitive Services Speech User` 역할. AI 선정도 쓸 때는 지원 모델 배포·`Cognitive Services OpenAI User` 필요. 기본은 키 대신 Azure CLI 등 로그인 인증(설정 화면에서 API 키 인증도 선택 가능. 키는 Windows에서 DPAPI로 암호화해 저장하며 Windows 외에서는 저장할 수 없음). 준비 방법은 [빠른 시작](quickstart.md#2-설치하기3단계)과 [Azure 접근 설정](azure-access.md) 참조.
- GitHub Copilot 사용 시: GitHub Copilot CLI(`run.cmd --setup --with-copilot` 설치) 로그인 완료.

## 설정과 실행

**간편 실행(Windows)**: 저장소 루트 `run.cmd` 두 번 클릭(또는 터미널 `.\run.cmd`).

1. 처음만 부족한 항목 자동 설치·설정(이후 간단 검사).
2. 매번 현재 소스 빌드·실행 후 **PC에 설치·구성된 Windows 기본 브라우저**로 <http://127.0.0.1:8765/> 열기(포트 변경 시 해당 URL. 8765가 사용 중이면 비어 있는 다른 포트로 시작해 그 URL을 엶). 같은 위치의 앱이 이미 실행 중이면 빌드하지 않고 그 화면을 엽니다. `run.cmd`는 브라우저 열기를 명시 활성화하며 추가 설치·프로필 생성은 하지 않습니다. 실패 시 경고·URL 표시. 빌드 실패·`--check`·`--no-start`는 앱·브라우저 모두 시작하지 않습니다.
3. 앱은 알림 영역(작업 표시줄 오른쪽 끝)에 상주하며, 브라우저나 `run.cmd` 창을 닫아도 작업을 계속합니다. 종료하려면 알림 영역의 VideoCreator 아이콘을 마우스 오른쪽 버튼으로 클릭하고 [종료]를 선택합니다.

**설치(Windows)**: 저장소 루트에서 `.\install.ps1`을 실행하면 필요한 도구를 설치하고 Release 빌드 후 현재 체크아웃을 가리키는 시작 메뉴 바로 가기를 만듭니다. 안전하게 다시 실행할 수 있습니다. Azure 확인을 생략하려면 `.\install.ps1 -SkipAzure`, 확인 화면을 표시하지 않으려면 `.\install.ps1 -NonInteractive`, 음성 복구 환경도 미리 준비하려면 `.\install.ps1 -WithAudioRepair`를 지정합니다. 소스 버전 설정이며 저장소를 다른 위치로 복사하거나 기본 데이터·프로젝트 저장 위치를 바꾸지 않습니다.

초기 설정([scripts/setup.ps1](../../scripts/setup.ps1))이 하는 일. 기본 Windows PowerShell 5.1에서 동작하므로 사전 설치가 필요 없습니다. 반복 실행해도 설치된 것은 건너뜁니다.

| 대상 | 방법 |
|---|---|
| .NET SDK 10(`global.json` 충족) | winget. 없으면 공식 `dotnet-install.ps1`로 사용자 영역 설치(관리자 불필요) |
| FFmpeg·글꼴(일본어 M PLUS 1p, 중국어·한국어 Noto Sans CJK SC/KR)·얼굴 모델·화질 모델 | [scripts/get-tools.ps1](../../scripts/get-tools.ps1)로 `tools/` 획득(모델 해시 검증) |
| Azure CLI | winget. 없으면 공식 MSI(관리자 확인) |
| Azure 로그인 | 미로그인 시 `az login` 화면 |
| Azure 연결 검사 | 설정 Speech·OpenAI에 **실제 토큰 최소 요청**(1초 무음 전사·짧은 응답), HTTP 판정. 403 역할 부족이면 부여 명령 표시, 동의 시 본인에게 부여 |
| GitHub Copilot CLI | 선택. `--with-copilot`일 때만 설치 |
| Azure 리소스 생성 | 선택. `--provision-azure`일 때만. Azure Developer CLI(azd)를 winget으로 설치하고 `azd provision`으로 리소스 그룹 `rg-<환경 이름>`·AI Services·채팅/임베딩 모델 배포·본인의 Speech/OpenAI 역할을 생성. 엔드포인트는 `tools\setup-env.cmd`의 환경 변수(`VideoCreator__…`)에 쓰며 `appsettings.json`은 변경하지 않음 |

결과는 `OK` / `INSTALLED` / `SKIP` / `WARN` / `FAIL`. `FAIL`이면 시작하지 않습니다. Azure 연결·로그인 문제는 `WARN`으로 앱은 시작하지만 자막이 붙지 않습니다(Azure CLI를 설치하지 못한 경우는 `FAIL`).

| 명령 | 내용 |
|---|---|
| `run.cmd` | 첫 설정·이후 간단 검사, 매번 빌드 후 실행 |
| `run.cmd --check` | 변경 없이 상태 확인(Azure 연결 포함) |
| `run.cmd --setup` | 설정 재실행 후 시작(역할 부여·PC 구성 변경 후) |
| `--with-copilot` / `--with-audio-repair` / `--assign-roles` / `--skip-azure` / `--non-interactive` / `--no-start` | Copilot CLI 설치/오디오 복구 미리 준비/부족 역할 확인 없이 부여/Azure 미처리/확인·로그인 화면 없음/설정만 수행 |
| `--provision-azure` [`--azure-location <리전>`] [`--azure-env <이름>`] | azd로 Azure 리소스를 만든 뒤 시작(기본 리전 `southeastasia`, 환경 이름 `videocreator`) |

참고: 앱은 `DefaultAzureCredential`로 인증합니다. Visual Studio의 다른 계정이 우선할 수 있으므로 `AZURE_TOKEN_CREDENTIALS=AzureCliCredential`로 Azure CLI 로그인을 고정할 수 있습니다.

**수동 실행**

```powershell
powershell -ExecutionPolicy Bypass -File scripts/setup.ps1   # 처음만(-CheckOnly는 확인만)
dotnet run --project src/VideoCreator.App -c Release
# → http://127.0.0.1:8765/ 브라우저 열기
```

`dotnet run`으로 시작하면 로그가 그 터미널에 표시되며, Ctrl+C를 누르거나 터미널을 닫으면 종료됩니다. exe를 `--console`과 함께 시작하면 로그를 표시하는 콘솔이 열립니다(닫거나 Ctrl+C로 종료). 어떤 방법으로 시작하든 로그는 데이터 폴더의 `logs`에도 저장됩니다(7일).

### 앱 시작 옵션

| 옵션 | 동작 |
|---|---|
| `--background` | 브라우저를 열지 않고 알림 영역에서 앱을 시작합니다. 로그인 시 자동 시작과 업데이트 후 재시작에 사용합니다 |
| `--console` | 로그를 표시하는 콘솔을 엽니다. 콘솔을 닫거나 Ctrl+C를 누르면 앱도 종료됩니다 |
| `--prepare-audio` | 오디오 복구 실행 환경을 준비한 뒤 종료합니다. 같은 데이터 폴더를 사용하는 앱을 먼저 종료하세요 |

`src/VideoCreator.App/appsettings.json`의 `VideoCreator`에서 설정합니다.

| 키 | 기본값 | 설명 |
|---|---|---|
| `Asr:Provider` / `Model` | `azure` / `MAI-Transcribe-2.5` | 자막은 `Llm:Endpoint`와 같은 Microsoft Foundry 리소스의 Speech를 사용합니다 |
| `Llm:Provider` | `azure-openai` | `azure-openai` / `copilot` / `none`(화면 설정 전환 가능) |
| `Llm:Endpoint` / `Deployment` | — / `gpt-chat-latest` | `https://<resource>.cognitiveservices.azure.com/openai/v1` |
| `Llm:SingleCallCharBudget` | 12000 | 초과 전사는 신호 필터링·분할(NFR-COST-03). 품질 우선 시 증가 |
| `LocalOnly` | false | true는 AI(LLM) 선정 미사용(자막 전사는 Azure AI Speech) |
| `DataDir` / `ProjectsDir` | `%LOCALAPPDATA%\VideoCreator` / `동영상\VideoCreator` | DB·캐시/프로젝트·내보내기 위치(ProjectsDir 화면 설정 가능, 화면 선택 우선) |
| `Dictionary` | [] | 고유명사(전사 구문 목록·텔롭 사실 확인) |

## 단일 실행 파일(Windows / macOS)

배포 버전은 설치 프로그램이나 별도 .NET SDK·FFmpeg·Node.js 없이 실행합니다. 런타임·UI·프리셋·FFmpeg/ffprobe·글꼴·얼굴 검출 및 업스케일 모델을 포함합니다.

| 파일 | 대상 |
|---|---|
| `VideoCreator.exe` | Windows 10/11 x64 |
| `VideoCreator-<version>-win-arm64.exe` | Windows 11 ARM64 |
| `VideoCreator-<version>-osx-arm64.tar.gz` | Apple Silicon macOS. ONNX Runtime의 Intel macOS 패키지가 없어 Intel Mac은 미지원 |

### 사용자·관리자 준비

1. Azure CLI를 설치하고 로그인합니다(Windows: `winget install -e --id Microsoft.AzureCLI` 후 터미널을 다시 열고 `az login`, macOS: `brew install azure-cli` → `az login`).
   필요한 역할은 [필요한 것](#필요한-것)과 같습니다. API 키 인증을 사용하면 Azure CLI가 필요 없습니다. Copilot을 쓰려면 로그인된 Copilot CLI도 필요합니다.
2. [Releases](https://github.com/dahatake/VideoCreator/releases/latest)에서 본인의 OS / CPU용 파일 하나를 받습니다.
3. Windows에서는 exe를 더블 클릭합니다(SmartScreen이 표시되면 [추가 정보] → [실행]). 기본 브라우저에 <http://127.0.0.1:8765/>가 열립니다(8765가 사용 중이면 비어 있는 다른 포트 사용). 앱은 알림 영역에 상주하며, 브라우저를 닫아도 생성과 내보내기를 계속합니다. 종료하려면 알림 영역 아이콘을 마우스 오른쪽 버튼으로 클릭하고 [종료]를 선택합니다(작업 중에는 확인이 표시됨). 로그인 시 시작은 **설정** → 「백그라운드 실행과 로그인 시 시작」에서 선택할 수 있습니다(기본값은 꺼짐).
4. 화면의 **설정 → AI 연결**에서 Microsoft Foundry 리소스를 선택하고(**Azure에서 선택**) **테스트 후 저장**합니다. 저장 위치는 `%LOCALAPPDATA%\VideoCreator\ai-settings.json`이며 `appsettings.json`보다 우선합니다.
   설정 파일로 배포할 때는 대신 `appsettings.json`을 실행 파일과 같은 폴더에 두고 `VideoCreator:Llm:Endpoint` / `Llm:Deployment`를 설정하거나 `Llm:Provider`를 `copilot` / `none`으로 지정합니다. 자막 Speech도 같은 리소스를 사용합니다.

배포 버전에는 설정 스크립트가 필요 없습니다([scripts/setup.ps1](../../scripts/setup.ps1)은 소스 버전용 .NET SDK·FFmpeg 등의 설치와 빌드를 위한 것이며, 배포 버전은 이를 포함하고 있습니다). 연결 전 설정 화면에는 「Microsoft Foundry가 아직 연결되지 않았습니다」가 표시됩니다(이전 릴리스(태그 v1.2.2 이전)는 「scripts/setup.ps1을 실행하세요」). 어느 쪽이든 4단계로 해결됩니다. 실행 중에 다시 실행하면 두 번째 앱은 시작되지 않고 실행 중인 화면을 엽니다(같은 `DataDir`를 두 앱이 함께 쓰지 않기 위해).

macOS에서는 PATH의 `az`를 찾을 수 있도록 Terminal에서 실행합니다.

```sh
tar -xzf VideoCreator-<version>-osx-arm64.tar.gz
./VideoCreator
```

macOS 버전은 임시 서명만 있으며 공증되지 않았습니다. 브라우저 다운로드가 차단되면 파일 확인 후 시스템 설정 → 개인정보 보호 및 보안에서 허용하거나 `xattr -d com.apple.quarantine VideoCreator`를 사용합니다. `gh release download` / `curl` 다운로드는 일반적으로 격리를 피합니다. Windows도 코드 서명이 없어 SmartScreen이 표시될 수 있습니다. 회사 통제를 우회하지 말고 IT 정책을 따르세요.

설정 우선순위(뒤가 우선): 내장 기본값 → **실행 파일 옆** `appsettings.json` → `VideoCreator__Llm__Endpoint` 등 환경 변수 → `--VideoCreator:Llm:Endpoint=https://...` 등 실행 인수. 시작 로그의 `User settings file:`에서 읽은 파일을 확인합니다.

실행 파일이 하나여도 디스크에 쓰기는 합니다. 첫 실행 시 .NET은 `%TEMP%\.net`(macOS: `$TMPDIR/.net`)에 종속 파일을 풀므로 쓰기 권한·공간이 필요합니다. `DOTNET_BUNDLE_EXTRACT_BASE_DIR`로 바꿀 수 있지만 다른 사용자가 수정할 수 있는 폴더는 피하세요. DB·캐시는 `%LOCALAPPDATA%\VideoCreator`(macOS: `~/Library/Application Support/VideoCreator`), 프로젝트는 비디오/VideoCreator(macOS: `~/Movies/VideoCreator`)에 저장합니다. 삭제한 프로젝트는 휴지통으로 갑니다. 영상·인증 정보·기존 프로젝트는 실행 파일에 포함되지 않습니다. Speech와 인터넷은 계속 필요하며 오프라인 버전이 아닙니다.

### 유지 관리자: 빌드·검증·공개

[릴리스 워크플로](../../.github/workflows/release.yml)는 수동(`workflow_dispatch`)으로만 실행됩니다. 각 OS에서 빌드 후 실행 파일 하나만 격리된 임시 폴더에 복사하여 최소 PATH·클라우드 호출 없이 시작·UI·FFmpeg/libass 자막·ffprobe/SQLite 등록·인접 설정·프로젝트 삭제를 검사합니다. Windows x64는 테스트 호스트 종료와 SQLite 정리를 다른 테스트와 분리하도록 전체 테스트를 순차 실행합니다. `publish=true`일 때만 `v<version>` 릴리스를 만들고 바이너리·설정·`SHA256SUMS.txt`와 attestation을 게시합니다. 기존 태그가 있으면 실패하므로 먼저 `VersionPrefix`를 올리세요.

```powershell
gh workflow run release.yml
gh workflow run release.yml -f publish=true
gh workflow run release.yml -f publish=true -f version_suffix=rc.1 -f prerelease=true
gh run watch
```

다운로드 검증: `sha256sum -c SHA256SUMS.txt --ignore-missing`(macOS: `shasum -a 256 -c SHA256SUMS.txt --ignore-missing`), `gh attestation verify VideoCreator.exe --repo dahatake/VideoCreator`.

로컬 빌드는 FFmpeg가 아키텍처별이므로 SDK 10이 있는 **대상과 동일 OS/CPU**에서 수행합니다. macOS에는 PowerShell 7(`brew install powershell`)이 필요합니다. 저장소 루트에서 실행하세요.

```powershell
pwsh scripts\get-tools.ps1
pwsh scripts\publish-single-file.ps1
pwsh scripts\publish-single-file.ps1 -NeutralSettings
pwsh scripts\verify-single-file.ps1 -ExePath artifacts\single-file\win-arm64\VideoCreator.exe -RequireNeutralSettings
```

Windows에서는 `pwsh` 대신 `powershell -ExecutionPolicy Bypass -File`을 쓸 수 있습니다. 기본 RID는 `win-x64` / `win-arm64` / `osx-arm64`, 결과는 Windows의 `artifacts/single-file/<RID>/VideoCreator.exe`, macOS의 `artifacts/single-file/osx-arm64/VideoCreator.App`입니다. 배포 전 [타사 고지](../../THIRD-PARTY-NOTICES.txt), 특히 GPL FFmpeg의 대응 소스 제공 의무를 확인하세요. 게시 작업만으로 모든 법적 배포 요건이 충족되지는 않습니다.

## 버전 관리

앱 버전은 루트 [Directory.Build.props](../../Directory.Build.props)의 `VersionPrefix`만으로 관리합니다. App/Core 어셈블리, `dotnet build`/`dotnet publish` 결과물 공통 적용입니다. 설정의 앱 버전, `GET /api/health`의 `version`, 시작 로그로 확인합니다. `informational_version`·화면 빌드 정보에는 Git 빌드 시 .NET SDK의 커밋 ID(`+...`)도 포함됩니다. 미커밋 변경 내용까지 식별하지는 않습니다.

Semantic Versioning(`MAJOR.MINOR.PATCH`)을 따라 호환성 파괴는 MAJOR, 호환 기능 추가는 MINOR, 수정은 PATCH를 올립니다. `ui/package.json` 버전은 비공개 UI 빌드 도구용이지 앱 버전이 아닙니다. 프리셋·저장 스키마 버전도 독립적입니다.

릴리스 절차:

1. `Directory.Build.props`의 `VersionPrefix` 갱신. `.csproj` 중복 지정 금지.
2. 아래 테스트·빌드 실행, 설정 화면·`/api/health` 확인.
3. 커밋 후 해당 커밋에 `v<version>`(예: `v1.0.0`) 태그. 태그는 기록용이며 버전을 자동 변경하지 않습니다. 공개 태그는 재지정하지 않습니다.

```powershell
dotnet test --project tests\VideoCreator.Tests --filter-class "*VersionTests"
dotnet build src\VideoCreator.App -c Release
# 실행 중 앱 API·설정 화면 Edge 검증(ui 의존성 필요)
node ui\verify-version.mjs http://127.0.0.1:8765 0.9.0
# 필요한 경우에만 배포 결과물 생성
dotnet publish src\VideoCreator.App -c Release
# 사전 릴리스 예(정식 버전은 VersionSuffix 미지정)
dotnet build src\VideoCreator.App -c Release -p:VersionSuffix=rc.1
```

어셈블리·파일 숫자 버전은 SDK 표준 `MAJOR.MINOR.PATCH.0`, 표시·제품 버전은 `MAJOR.MINOR.PATCH[-suffix][+commit]`입니다. 사전 릴리스 검증 후 일반 빌드를 다시 실행해 정식 결과물로 되돌리세요.

## 테스트

```powershell
dotnet test --project tests/VideoCreator.Tests   # FFmpeg·얼굴 모델 결합 테스트 포함, tools/ 필요
cd ui; npm ci; node e2e.mjs ..\path\to\video.mp4 # 실행 중 앱 E2E(OS Microsoft Edge 헤드리스)
```

`spikes/*.cs`는 기능별 본체 통합 전 검증 프로그램입니다(`dotnet run spikes/01-ingest.cs`처럼 단독 실행).

## 구성

```
src/VideoCreator.Core   가져오기·신호·ASR·선정·제약 솔버·텔롭·ASS·렌더러·QA·저장(SQLite)
src/VideoCreator.App    ASP.NET Core(127.0.0.1 전용)+Fluent 2 Web Components UI
presets/                편집 패턴 P1~P14(JSON, 앱 갱신 없이 조정 가능)
tests/                  xUnit v3
ui/                     Fluent UI 번들(esbuild), 아이콘 생성, E2E
spikes/                 작은 검증 프로그램
```

설계 핵심(PRD §6.1): **AI는 「결정」하고 렌더러는 「결정적으로 생성」합니다.** AI 출력을 편집 계획 JSON으로 바꾸고 영상은 해당 JSON만으로 FFmpeg 생성합니다. 하드 제약은 프롬프트에 의존하지 않고 코드로 강제합니다.

## 보안

- 127.0.0.1 전용, 인증 없음(단일 사용자 로컬). DNS 리바인딩 방어(Host 검증), 상태 변경 API에 교차 사이트에서 보낼 수 없는 `X-VideoCreator: 1` 요구. CSP 적용.
- Azure는 기본적으로 키 없음(`DefaultAzureCredential`). API 키 인증을 고르면 키는 Windows DPAPI로 암호화해 저장(Windows 외에서는 저장하지 않음). `--provision-azure`(`infra/main.bicep`)로 만드는 리소스는 로컬 인증 비활성화.
- 클라우드 전송 정보는 기능과 설정에 따라 다릅니다. 자막 생성은 원본에서 추출한 음성을 Microsoft Foundry Speech로 보내며, Speech 연결 테스트는 1초 합성 무음을 보냅니다. 기능에 따라 하이라이트 선택·문장 생성은 전사 전체 또는 일부, 사용자 지시, 편집 계획 정보, 음성 신호 요약 등을 선택한 Microsoft Foundry 또는 GitHub Copilot 서비스로 보냅니다. 임베딩을 사용하면 전사 문장을 Foundry 임베딩 모델로 보냅니다. 고유명사 확인과 속보 띠는 전사 텍스트를 바탕으로 웹 검색을 수행하며, 검색어와 관련 텍스트는 AI 연결에서 사용하는 검색 서비스로 전달됩니다. Viva Engage 이미지를 만들 때는 게시글과 주제를 포함한 텍스트 프롬프트를 Foundry 텍스트/이미지 모델로 보냅니다. 이러한 기능은 원본 영상이나 영상 프레임을 업로드하지 않습니다. LLM 미사용 설정에서도 자막용 음성은 Speech로 전송됩니다. 웹 검색은 조직의 컴플라이언스 경계 밖에서 처리될 수 있습니다.
- FFmpeg 인수 배열 실행(셸 없음). ASS 제어 문자 이스케이프. 프로젝트 폴더 내 쓰기 제한.

## 라이선스

MIT([LICENSE](../../LICENSE)). 포함 예정 M PLUS 1p와 Noto Sans CJK SC/KR은 SIL Open Font License, FFmpeg(Windows는 BtbN, macOS는 martin-riedl.de의 GPL 빌드)는 GPL, 얼굴 검출 모델 UltraFace는 MIT, Real-ESRGAN realesr-animevideov3(Xintao Wang)는 BSD 3-Clause입니다(`scripts/get-tools.ps1`로 받으며 저장소 미포함).
