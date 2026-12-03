# Fast Search Itda Mac 공개 절차

공개 전 준비는 끝났다. 아래 1~3은 계정과 결정이 필요해 아직 하지 않았다.

## 준비된 것

- `mac-app/src/FastSearchItda.Mac/build.sh`: `ARCH=arm64|x86_64`로 Apple Silicon용·Intel용을 따로 빌드한다. .NET 단일 파일 엔진은 Universal로 합칠 수 없다. `SIGN_IDENTITY`를 주면 Developer ID와 hardened runtime, 보안 타임스탬프로 서명한다.
- `mac-app/src/FastSearchItda.Mac/Engine.entitlements`: .NET 엔진의 JIT와 내장 SQLite 로드에 필요한 예외다. hardened runtime을 켠 두 아키텍처 빌드에서 엔진 테스트 5개가 통과했다(Intel은 Rosetta로 실행).
- `mac-app/src/FastSearchItda.Mac/release.sh`: 빌드, 서명, 공증, 스테이플, DMG 생성, DMG 공증을 한 번에 한다. `DRY_RUN=1`이면 서명과 업로드 없이 DMG만 만든다.
- 라이선스 고지: `mac-app/third-party/`에 PdfPig, .NET, SQLite(Microsoft.Data.Sqlite, SQLitePCLRaw, SQLite) 고지가 있고 앱의 `Resources/ThirdPartyNotices`에 들어간다.
- Raycast `package.json`의 `license`는 Store 필수값인 `MIT`로 바꿨다.

## 공개할 때 할 일

1. Apple Developer Program 계정에서 "Developer ID Application" 인증서를 만들어 키체인에 넣는다.
2. 공증 자격 증명을 한 번 저장한다.
   `xcrun notarytool store-credentials fast-search-itda --apple-id <Apple ID> --team-id <TEAMID>`
3. 아키텍처별로 실행한다.
   `SIGN_IDENTITY="Developer ID Application: <이름> (<TEAMID>)" NOTARY_PROFILE=fast-search-itda ARCH=arm64 ./mac-app/src/FastSearchItda.Mac/release.sh`
   `… ARCH=x86_64 …`도 같은 방식으로 실행한다. 결과는 `mac-app/dist/release-<버전>.noindex/`에 생긴다.
4. Intel Mac 실기기에서 Intel DMG를 설치해 실행한다.
5. Raycast Store에 내려면 `package.json`의 `author`를 실제 Raycast 사용자 이름으로 바꾼다. `metadata/`에 Raycast 창 스크린샷(2000×1250)을 넣고, `npm run lint`(`ray lint`)가 통과하는지 확인한 뒤 `raycast/extensions`에 PR을 낸다. 공증된 앱을 먼저 공개해야 심사에서 엔진 설치 안내가 통한다.

## 버전 올리기

`mac-app/src/FastSearchItda.Mac/Info.plist`의 `CFBundleShortVersionString`과 `CFBundleVersion`, `raycast-extension/package.json`의 `version`을 함께 올린다.
