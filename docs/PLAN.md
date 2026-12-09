# Mac·Windows 개발 방향

- **공통 기술과 기능** — 검색 엔진과 색인·검색 기준을 가능한 한 공유한다. 파일·폴더·프로그램 검색, 문서 본문 검색, 유형별 결과 정렬은 양쪽에서 일관되게 제공하는 것을 목표로 한다.
- **플랫폼별 브랜딩** — Mac판과 Windows판의 제품 이름, 로고, 브랜드 색상은 각각 정한다.
- **작업 위치** — Mac판은 이 저장소의 [Mac 앱](../mac-app/)과 [Raycast 확장](../raycast-extension/)에서 작업한다. Windows판(컴피파일검색)의 소스, 설치 파일, 테스트, 기록은 모두 별도 Windows 저장소(comfy-search)에만 둔다. 공용 엔진(`mac-app/src/ComfySearch.Core`·`Cli`)을 바꾸면 그 폴더의 `src`에도 같이 반영한다.

## Mac판 공개 준비

- [x] Mac판 이름은 **Fast Search Itda**, Raycast 식별자는 `fast-search-itda`, 기본 명령 이름은 **Search Local Files**로 정한다.
- [x] 로컬 Raycast 확장 아이콘에 둥근 `#171717` 배경과 노란색 `#FFD447` 번개를 적용한다. [512×512 PNG](../raycast-extension/assets/icon.png)
- [x] 독립 Mac 앱을 Spotlight에서 이름으로 찾을 수 있게 설치한다. 다른 런처나 단축어는 `fast-search-itda://search`로 검색창을 열 수 있다. [Apple Spotlight 앱 안내](https://support.apple.com/guide/mac-help/open-apps-in-spotlight-mh35840/mac)
- [x] Raycast 화면, 설정, 색인 메시지와 README를 미국식 영어로 정리한다. `today`, `last 7 days` 등 영어 날짜 표현을 지원하고 한글과 일본어 본문 검색을 회귀 검사한다. [Raycast 준비 지침](https://developers.raycast.com/basics/prepare-an-extension-for-store)
- [x] 독립 앱에 로컬 엔진을 포함하고 Raycast에서 자동으로 찾게 한다. 기존 사용자의 색인과 검색 폴더를 재사용한다.
- [ ] 공개 배포 전 Developer ID 서명·공증, Intel 실기기, Store용 캡처, 공개 소스와 라이선스를 확인한다. 사용자가 공개를 승인하면 `raycast/extensions`에 PR로 제출한다. [Raycast 바이너리 지침](https://developers.raycast.com/basics/prepare-an-extension-for-store#binary-dependencies-and-additional-configuration) · [Raycast 제출 절차](https://developers.raycast.com/basics/publish-an-extension)

### 독립 Mac 앱과 영문 Raycast

- [x] 20% · 기존 색인과 Obsidian 링크 동작, Mac에 설치할 공개 진입점을 확인한다.
- [x] 55% · 독립 앱, Spotlight 실행, 외부 런처 링크, 영문 Raycast 및 영어 날짜 검색을 연결한다.
- [x] 25% · 영문 Raycast와 독립 앱에서 샘플 Obsidian 별칭·연결 노트, 검색어 전달, Spotlight 색인 등록을 검증한다. [Mac 화면](fast-search-itda-macos.jpg) · [Raycast 화면](fast-search-itda-raycast.jpg)

### Spotlight 기본 검색 결과 확장

- [x] 25% · Core Spotlight에 등록할 문서 속성과 선택한 폴더만 동기화하는 방법을 확인한다.
- [x] 55% · 기존 색인에서 문서 제목·별칭·본문 일부를 가져와 등록하고, 결과 열기와 등록 해제를 연결한다.
- [x] 20% · 실제 Mac 앱에서 샘플 노트 등록을 확인하고 macOS Core Spotlight API로 별칭·본문 검색과 등록 해제를 검증한다. [설정 화면](fast-search-itda-spotlight.jpg)

### Mac 메뉴 막대와 자동 갱신

- [x] 20% · 기존 색인·Spotlight 연동을 파악하고 자동 갱신 설계를 Claude에 검토 요청한다.
- [x] 55% · 메뉴 막대 설정과 파일 변경 감지, 색인 락 경합 재시도, Spotlight 갱신을 연결한다.
- [x] 25% · 파일 추가·편집·삭제와 설정 변경을 검증했다. Claude가 검토한 색인 경합, 자기 쓰기 재감지, Spotlight 부분 등록 복구를 반영하고 로컬 앱에 설치했다. [설정 화면](fast-search-itda-menu-settings.jpg)
- [x] 메뉴 막대 버튼 아래에 패널을 배치하고 화면 양쪽 가장자리를 보정한다. 설치된 Mac에서 다른 앱 클릭과 Esc로 패널이 닫히는 것을 확인했다. [메뉴 막대 패널](fast-search-itda-menu-bar.jpg)

기존 Raycast 색인과 설정은 앱 전용 저장소로 복사해 두 인터페이스가 공유한다. Spotlight 검색과 등록 해제는 실제 Mac에서 Core Spotlight API로 확인했다. Apple 검색 패널의 결과 표시와 로그인 시 시작은 이번 검사 범위에 포함하지 않았다.

# Raycast 본문 색인 개선

- [x] 45% · 선택한 폴더와 확장자의 전체 본문을 디스크에 저장하고, 파일별 상태와 재시도를 지원한다.
- [x] 30% · Raycast에서 파일 유형과 여러 폴더를 고르고, 진행률과 실패 이유를 확인한다.
- [x] 25% · 새 엔진을 설치하고 긴 문서, PDF 101페이지, 재개, 실제 Raycast 검색을 확인한다.

Windows판의 기존 소스와 빌드 환경은 확인했다. Mac 결과를 Windows판에 반영할 때는 기존 검색 및 설정 동작도 함께 검증한다.

# Mac·Windows 공통 색인 정책

- [x] 45% · 모든 파일의 메타데이터, 제한된 기본 본문, 선택한 전체 본문과 공통 제외·클라우드 규칙
- [x] 20% · Raycast 범위 설정, 예상 건수, 자동 제외 복원 및 결과 표시
- [x] 25% · Windows 상세·빠른 검색과 설정에 같은 정책 연결
- [ ] 10% · 자동 회귀 테스트, 로컬 빌드 및 실기기 검증

실기기 기본 테스트와 양쪽 UI 확인을 마쳤다. 실제 Windows 클라우드 제공자, GB급 전체 본문 스트레스 및 HEIF 샘플 검증은 구현 결과 문서에 기록했다.

# Raycast 검색 결과 유형

- [x] 30% · 폴더와 macOS 앱 번들이 검색 결과에 빠지는 원인을 확인한다.
- [x] 50% · 폴더와 앱을 색인하고 결과를 프로그램, 폴더, 문서, 기타 순으로 정렬한다.
- [x] 20% · 기존 색인 업그레이드, 제외 규칙, Raycast 화면을 검증한다.

# Mac 마무리 검토 (2026-12-03)

- [x] 30% · 엔진 테스트 5개, Swift 감시·Spotlight 테스트, Raycast 타입 검사·빌드를 실행했다. `ray lint`는 author·license 때문에 실패한다.
- [x] 50% · 검토에서 확인한 버그를 고쳤다. 심볼릭 링크 경로 폴더의 자동 갱신 누락, 엔진이 제외하는 build·dist·venv 폴더 변경 때 반복되던 전체 재검사, 끝에 `/`가 붙은 링크와 `+` 공백 처리, 링크 실행·로그인 실행 때 함께 뜨던 설정 창이다. 감시 테스트가 `/tmp`에서 실패하고 폴더를 남기던 문제도 고쳤다.
- [x] 20% · 다시 빌드해 `~/Applications`에 설치했다. 이전 설치본은 `.work/installed-app-backups.noindex/before-review-20261203`에 있다.
- [x] 메뉴 막대 아이콘이 업데이트 직후 첫 실행에서 클릭을 받지 못하던 문제를 고쳤다. macOS가 아이콘 창을 크기 0으로 두면 1초 뒤 아이콘을 다시 만든다. 아이콘 위치는 재설치 후에도 기억하고, 아이콘이 가려져 있으면 패널을 화면 오른쪽 위에 연다.
- [x] 공개 준비: 아키텍처별 빌드, Developer ID 서명·공증·DMG 스크립트, 엔진 entitlements, SQLite 라이선스 고지, Raycast license MIT. hardened runtime arm64·x86_64 빌드에서 엔진 테스트를 통과했다. [공개 절차](RELEASE-MAC.md)
- [ ] 공개: Developer ID 인증서와 공증 자격 증명, Intel 실기기 확인, Raycast author·스크린샷·lint (사용자 결정 필요)

# Windows판에 Mac 기능 반영 (2026-12-03)

- [x] 30% · 엔진 공유: Mac 엔진을 Windows에 맞췄다. 폴더·프로그램 색인과 결과 묶음(프로그램 → 폴더 → 문서 → 기타)을 Windows에서도 켰다. Windows 프로그램은 시작 메뉴 바로 가기(.lnk)에서 찾고, 제거 프로그램 링크는 뺀다. Core·Cli 소스는 이제 Mac과 Windows가 같다.
- [x] 40% · Windows 앱: 빠른 검색에 묶음 제목, 프로그램 아이콘, 바로 가기 이름(.lnk 숨김)을 넣었다. 트레이 메뉴는 Mac 메뉴 막대 패널처럼 색인 상태, 마지막 갱신, 지금 새로고침, 검색 폴더, 설정을 보여 준다. Windows 시작 시 실행을 추가했다(트레이에서 조용히 시작). 빠른 검색 창은 끌어 옮긴 위치를 모니터별로 기억하고, 빈 곳을 두 번 클릭하면 처음 위치로 돌아간다. 버전은 0.12.0이다. `windows-quick-groups.png`(Windows 작업 폴더 docs) · `windows-settings-startup.png`(Windows 작업 폴더 docs)
- [x] 20% · Windows 임시 폴더에서 빌드(경고·오류 0개)와 Functional checks, 결과 유형·색인 단계·카탈로그 테스트, Desktop checks를 통과했다. 원본 폴더에 21개 파일을 해시 검증하며 반영했다. 반영 전 원본은 Windows 쪽에 백업했다.
- [x] 10% · 실제 Windows 화면(예약 작업으로 로그인 세션에서 자동 조작)에서 빠른 검색 묶음, 단축키, 창 끌기 위치 기억과 두 번 클릭 복귀, 트레이 상태·새로고침·설정 열기, 시작 시 실행 켜기·끄기(레지스트리), 트레이에서 조용히 시작을 확인했다. 확인 중 찾은 문제도 고쳤다. 경로로만 일치한 프로그램·폴더가 결과를 차지하던 문제, .NET bin·obj 빌드 결과가 프로그램으로 잡히던 문제, 일부 바로 가기 아이콘 누락(셸 아이콘을 STA 스레드에서 읽음)이다. 배포 파일은 `dist\v0.12.0`과 `dist\v0.12.0-portable`이다. 화면 캡처는 Windows 작업 폴더 `docs\screenshots`에 있다.
- [ ] Microsoft Store 앱(메모장, 계산기 등)은 시작 메뉴 바로 가기가 없어 아직 찾지 못한다. Windows Search 연동(Spotlight에 해당)은 범위 밖이다.

# Mac 앱과 Raycast 역할 정리 (2026-12-03)

- [x] 설정은 Mac 앱이 맡는다. 설정 창을 일반(검색 폴더·자동 갱신·로그인 시 실행·Spotlight), 내용(읽을 파일 종류·사진 날짜·제외 폴더), 고급(폴더별 전체 본문·읽기 한도·색인 일시정지·Raycast AI 의미 검색 모델) 탭으로 나눴다. Raycast에만 있던 설정을 모두 옮겼고, 앱이 모르는 기존 설정 키(복원 폴더, 재시도 요청 등)는 저장할 때 그대로 둔다.
- [x] Raycast 확장은 검색 창 역할만 한다. 명령 이름을 앱과 같은 **Fast Search Itda**로 바꿨고, Raycast 확장 설정 칸(시작 폴더·엔진 파일·AI 모델)을 없앴다. 설정 동작(⌘,)은 앱 설정 창을 연다. 앱이 없으면 설치 안내를 보여 준다.
- [x] AI 의미 검색 모델은 앱 설정에서 정하고 `preferences.json`으로 Raycast와 공유한다.
- [ ] 실제 사용 확인: 앱 설정 창 세 탭의 모양과 저장, Raycast에서 ⌘,로 설정 열기

# 일반 파일의 연결점 찾기 (2026-12-09)

- [x] 1단계 폴더 맥락: 상위 폴더 이름을 파일의 주제로 본다. 가까운 폴더일수록 점수가 높고(한 단계마다 낮아짐), Downloads·새 폴더 같은 흔한 이름은 약하게, 검색 폴더보다 위의 경로(/Users/이름)는 맞추지 않는다. 실제 색인에서 "jo" 검색이 5,924개에서 94개로 줄었고, "연극 대본"이 `…_연극/` 폴더의 대본을 찾는다.
- [x] 2단계 관련 파일(`catalog-related`): 같은 이름 다른 형식, 다른 버전(v2·최종·(1)·날짜), 같은 폴더 같은 날, 함께 연 파일(연 시각 기록 `open_events`), 같은 때 만든 파일(20개 넘게 한꺼번에 생긴 경우 제외), 노트 위키 링크(링크함·링크됨). 파일은 읽지 않고 색인만 쓴다. 실제 색인에서 약 0.1초.
- [x] Mac 검색 창 오른쪽 "Related Files" 칸(툴바 Related로 켜고 끔), Raycast "Show Related Files"(⌘R). 각 항목에 연결 이유를 표시한다.
- [x] 테스트 `tests/catalog-related.py` 추가, 기존 엔진 테스트 모두 통과
- [x] Windows(comfy-search) 반영(2026-12-09, Windows 커밋 b28b35f): 엔진 4개 파일과 상세 검색 파일 정보의 "관련 파일" 칸. Windows 엔진 테스트 4개, 기능 검사, 데스크톱 검사 통과, 실제 화면 확인. Windows에서 추가된 `DocumentPreview.ReadStart`는 Mac에도 가져와 두 엔진 소스 23개 파일이 같다. 설치 파일과 버전 올리기는 Windows 배포 흐름(`build-installer.ps1`)에 맡겼다.
