# 단계별 파일 색인 구현 결과

Mac Raycast를 업데이트했다. Windows 원본 작업 폴더에 검증한 소스 32개를 반영했다. Windows 테스트는 실기기의 임시 작업 폴더에서 실행했다. Git 푸시나 배포 없이 작업했다.

## 요구사항 및 상태

| 항목 | 상태 | 구현과 검증 범위 |
| --- | --- | --- |
| 1. 색인 단계 | 부분 | 모든 파일의 L0, 문서·텍스트 기본 L1, 폴더와 형식별 L2를 적용했다. L1은 텍스트 64KiB·PDF 5쪽 이하, CSV·TSV 기본 10MiB 이하에서 헤더와 앞 20행을 읽는다. Word 속성·제목 스타일, PDF 메타 제목·목차, JPEG 촬영일을 검증했다. HEIF는 제한된 앞부분에서 EXIF를 찾으며 실제 HEIF 샘플과 기타 사진 형식은 검증 범위 밖이다. 중단 시 완료된 파일은 유지되며 진행 중이던 개별 파일은 처음부터 다시 읽는다. |
| 2. 제외 규칙 | 완료 | 이름 기반과 프로젝트 표식 기반 규칙, 직접 선택·복원, 수동 하위 폴더 제외 우선순위를 적용했다. Mac·Windows 합성 파일 테스트가 통과했다. |
| 3. 클라우드 | 부분 | Mac dataless와 Windows 파일 속성으로 본문·EXIF 읽기를 차단한다. 실제 Mac 파일은 테스트 전후 dataless였고 파일명만 남겼다. 실제 Windows OneDrive·다른 제공자의 다운로드 계측과 속성 판별은 미검증이다. |
| 4. 검색 품질 | 완료 | 검색 키에 NFC를 적용하고 원본 경로를 보존한다. 공백·밑줄·하이픈, 부분 일치, 이름·제목·경로·본문 한글 초성, 분야별 검색 순위와 앱 열기 횟수를 반영한다. |
| 5. UI | 완료 | 예상 건수, 이름만 검색과 제한된 본문의 구분, 자동 제외·복원, 다운로드 대기를 연결했다. Raycast의 실제 문서 폴더에선 3,314개가 색인됐고 자동 제외 폴더는 21개였다. Windows에서 새 설정 화면을 캡처했다. |
| 6. 자동 테스트 | 부분 | 두 OS에서 1GiB 희소 CSV·JSONL 기본 모드를 확인했다. Mac RSS를 계측했다. Windows는 같은 파일에서 실행 시간과 본문 청크 0개를 확인했다. 20,030개 문서의 선택 본문과 중단 뒤 재개는 양쪽에서 통과했다. 실제 클라우드 다운로드 큐·네트워크 트래픽 측정과 GB급 L2 장시간 스트레스는 남았다. |

## 남은 위험

- 공급자에 따라 클라우드 상태를 알리는 속성이 다를 수 있다. 실제 Windows 클라우드 폴더에 대해 색인 전후 상태와 제공자의 다운로드 큐를 따로 확인해야 한다.
- 본문 초성 질의는 저장된 본문을 훑으므로 많이 색인한 범위에서 느려질 수 있다.
- 읽기 바이트 제한과 취소 확인 사이에 PDF 파서가 큰 압축 객체를 처리할 수 있다. GB급 실제 PDF·CSV·JSONL을 L2로 켰을 때의 최대 메모리와 디스크 사용량은 별도 스트레스 테스트가 필요하다.
- Windows 빠른 검색·상세 검색은 새 색인을 사용하며 Windows 앱의 실행 파일은 기존 배포본을 유지했다. 새 설정은 소스 및 격리된 Windows 테스트 빌드에 포함된다.
- Windows 상세 미리보기는 원본 대신 로컬 색인에 저장된 발췌를 표시한다. 기존 자동 이미지 미리보기와 발췌의 검색어 강조는 현재 새 정책 경로에서 제공되지 않는다.

## 테스트 원문

- [mac-engine-build.log](/docs/validation/mac-engine-build.log)
- [raycast-typecheck.log](/docs/validation/raycast-typecheck.log)
- [raycast-build.log](/docs/validation/raycast-build.log)
- [mac-index-levels.log](/docs/validation/mac-index-levels.log)
- [mac-catalog-smoke.log](/docs/validation/mac-catalog-smoke.log)
- [mac-cloud-placeholder.log](/docs/validation/mac-cloud-placeholder.log)

## 변경 파일 절대 경로

### Mac

- `/mac-app/README.md`
- `/raycast-extension/README.md`
- `/raycast-extension/src/index-scope.tsx`
- `/raycast-extension/src/search-engine.ts`
- `/raycast-extension/src/search-files.tsx`
- `/mac-app/src/ComfySearch.Cli/Program.cs`
- `/mac-app/src/ComfySearch.Cli/SearchSession.cs`
- `/mac-app/src/ComfySearch.Core/CatalogPreview.cs`
- `/mac-app/src/ComfySearch.Core/ContentCatalog.cs`
- `/mac-app/src/ComfySearch.Core/FileAvailability.cs`
- `/mac-app/src/ComfySearch.Core/IndexPolicy.cs`
- `/mac-app/src/ComfySearch.Core/FileSearch.cs`
- `/mac-app/src/ComfySearch.Core/FolderIndex.cs`
- `/mac-app/src/ComfySearch.Core/SearchQuestion.cs`
- `/mac-app/src/ComfySearch.Core/WordDocument.cs`
- `/mac-app/tests/catalog-smoke.py`
- `/mac-app/tests/index-levels.py`
- `/mac-app/tests/index-cloud-placeholder.py`
- `/mac-app/dist/raycast-macos-arm64/comfy-search`
- `/mac-app/dist/raycast-catalog-macos-arm64/comfy-search`
- `/docs/PLAN.md`
- `/docs/INDEXING-IMPLEMENTATION.md`
- `/docs/raycast-index-levels.png`

### Windows

- `<Windows repo>\src\ComfySearch.Core\CatalogPreview.cs`
- `<Windows repo>\src\ComfySearch.Core\CatalogText.cs`
- `<Windows repo>\src\ComfySearch.Core\ContentCatalog.cs`
- `<Windows repo>\src\ComfySearch.Core\FileAvailability.cs`
- `<Windows repo>\src\ComfySearch.Core\IndexPolicy.cs`
- `<Windows repo>\src\ComfySearch.Core\FileSearch.cs`
- `<Windows repo>\src\ComfySearch.Core\FolderIndex.cs`
- `<Windows repo>\src\ComfySearch.Core\SearchQuestion.cs`
- `<Windows repo>\src\ComfySearch.Core\NoteIndex.cs`
- `<Windows repo>\src\ComfySearch.Core\PdfText.cs`
- `<Windows repo>\src\ComfySearch.Core\WordDocument.cs`
- `<Windows repo>\src\ComfySearch.Core\ComfySearch.Core.csproj`
- `<Windows repo>\src\ComfySearch.Cli\Program.cs`
- `<Windows repo>\src\ComfySearch.Cli\SearchSession.cs`
- `<Windows repo>\src\ComfySearch\MainWindow.xaml.cs`
- `<Windows repo>\src\ComfySearch\LocalState.cs`
- `<Windows repo>\src\ComfySearch\QuickSearchWindow.xaml.cs`
- `<Windows repo>\src\ComfySearch\QuickSearchController.cs`
- `<Windows repo>\src\ComfySearch\QuickResultRows.cs`
- `<Windows repo>\src\ComfySearch\IndexPolicyDialog.cs`
- `<Windows repo>\src\ComfySearch\SettingsWindow.xaml`
- `<Windows repo>\src\ComfySearch\SettingsWindow.xaml.cs`
- `<Windows repo>\tests\ComfySearch.DesktopChecks\Program.cs`
- `<Windows repo>\tests\index-levels.py`
- `<Windows repo>\tests\index-cloud-placeholder.py`
- `<Windows repo>\tests\catalog-smoke.py`
- `<Windows repo>\README.md`
- `<Windows repo>\extensions\raycast\package.json`
- `<Windows repo>\extensions\raycast\README.md`
- `<Windows repo>\extensions\raycast\src\search-engine.ts`
- `<Windows repo>\extensions\raycast\src\search-files.tsx`
- `<Windows repo>\extensions\raycast\src\index-scope.tsx`
