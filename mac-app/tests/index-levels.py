"""Regression checks for filename coverage, preview budgets and explicit full content."""

from contextlib import closing
import json
import os
import sqlite3
import struct
import subprocess
import sys
import tempfile
import time
import unicodedata
import zipfile
from pathlib import Path

from importlib.machinery import SourceFileLoader

write_pdf = SourceFileLoader("catalog_smoke", str(Path(__file__).with_name("catalog-smoke.py"))).load_module().write_pdf


def make_exif(path):
    first_ifd = struct.pack("<HHHI", 1, 0x8769, 4, 1) + struct.pack("<II", 26, 0)
    exif_ifd = struct.pack("<HHHIII", 1, 0x9003, 2, 20, 44, 0)
    data = b"Exif\0\0II*\0" + struct.pack("<I", 8) + first_ifd + exif_ifd + b"2021:07:04 10:12:13\0"
    path.write_bytes(b"\xff\xd8\xff\xe1" + struct.pack(">H", len(data) + 2) + data + b"\xff\xd9")


def main():
    app = Path(sys.argv[1]).absolute()
    with tempfile.TemporaryDirectory(prefix="comfy-level-checks-") as tmp:
        base = Path(tmp)
        root = base / "root"
        root.mkdir()
        db, config = (base / "data.sqlite", base / "scope.json")
        windows = sys.platform.startswith("win")

        def write(rel, text):
            dest = root / rel
            dest.parent.mkdir(parents=True, exist_ok=True)
            dest.write_text(text, encoding="utf-8")
            return dest

        write("pack-one.zip", "not text that should be indexed")
        write("한글문서.hwp", "unsupportedfixture")
        nfd = unicodedata.normalize("NFD", "가나다_파일")
        write(nfd + ".txt", "가 나-다_단서")
        write("primary.md", "# 회의-일정\n문서 첫 문단\n" + "x" * 65538 + "\n뒤쪽전용단서")
        write("업무-문서.md", "이름 우선")
        write("title.md", "# 업무-문서\n제목 일치")
        write("업무-문서/경로항목.md", "경로 일치")
        write("body.md", "본문의 업무 문서")
        write("datefixture-current.txt", "France 日本語 English")
        old_date = write("datefixture event today fixture.txt", "An older search result")
        past = time.time() - 12 * 86400
        os.utime(old_date, (past, past))
        for folder in ("build", "output", "cache", ".config", "env"):
            write(f"사용자/{folder}/visible-{folder}.txt", "사용자기록")
        write("project/ComfySearch.slnx", "solution")
        write("project/build/hidden-build.txt", "숨김")
        write("project/.venv/pyvenv.cfg", "Python")
        write("project/.venv/venv-note.txt", "복원전용 단서")
        write("project/.venv/node_modules/nested-hidden.txt", "숨김")
        write("project/node_modules/hidden-pkg.txt", "숨김")
        write("logs/main.jsonl", "로그전용단서\n")
        write("logs/run.log", "일반로그텍스트\n")
        sparse = write("data/gb.csv", "컬럼,구분\n큰파일전용단서,1\n")
        large_json = write("logs/gb.jsonl", '{"text":"대용량로그단서"}\n')
        for path in (sparse, large_json):
            with path.open("r+b") as handle:
                if windows:
                    import ctypes
                    import msvcrt
                    from ctypes import wintypes
                    out = wintypes.DWORD()
                    if not ctypes.windll.kernel32.DeviceIoControl(
                        wintypes.HANDLE(msvcrt.get_osfhandle(handle.fileno())), 0x900C4,
                        None, 0, None, 0, ctypes.byref(out), None,
                    ):
                        raise OSError("could not mark synthetic test file as sparse")
                handle.truncate(1024**3 + 1)
        write("data/small.csv", "컬럼,다른컬럼\n" + "일반값,2\n" * 20 + "csv다음행,2\n")
        write_pdf(root / "pages.pdf", ["pdfpreviewsample"] * 5 + ["pdfsixthpageonly"],
                  title="PdfTitleOnly", bookmark="PdfBookmarkOnly")
        make_exif(root / "camera.jpg")
        with zipfile.ZipFile(root / "office.docx", "w") as doc:
            doc.writestr("docProps/core.xml", '<cp:coreProperties xmlns:cp="http://schemas.openxmlformats.org/package/2006/metadata/core-properties" xmlns:dc="http://purl.org/dc/elements/1.1/"><dc:title>WordTitleOnly</dc:title><dc:creator>KimAuthor</dc:creator></cp:coreProperties>')
            doc.writestr("word/styles.xml", '<w:styles xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:style w:styleId="제목"><w:pPr><w:outlineLvl w:val="0"/></w:pPr></w:style></w:styles>')
            doc.writestr("word/document.xml", '<w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body><w:p><w:pPr><w:pStyle w:val="제목"/></w:pPr><w:r><w:t>제목스타일검증</w:t></w:r></w:p></w:body></w:document>')

        default = {"roots": [str(root)], "extensions": ["txt", "md", "docx", "pdf", "csv"],
                   "options": {"photoDates": True}}

        def set_scope(scope):
            config.write_text(json.dumps(scope), encoding="utf-8")

        def call(command, *args, timeout=30, english=False):
            language = {**os.environ, "FAST_SEARCH_ITDA_LANGUAGE": "en-US" if english else ""}
            output = subprocess.check_output([str(app), command, str(db), str(config), *args],
                                             text=True, timeout=timeout, env=language)
            return json.loads(output) if output else None

        def find(query):
            return call("catalog-search", query)["hits"]

        def expect(query, name, source=None):
            matches = find(query)
            assert any(hit["name"] == name and (source is None or source in hit["sources"]) for hit in matches), (query, matches)
            return next(hit for hit in matches if hit["name"] == name)

        set_scope(default)
        estimate = call("catalog-estimate")
        assert {Path(item["path"]).name for item in estimate["excluded"]} == {"build", "node_modules", ".venv"}, estimate
        assert not db.exists(), "preflight must not create an index"
        start = time.monotonic()
        call("catalog-index")
        seconds = time.monotonic() - start
        assert seconds < 15, seconds
        memory = ""
        if not windows:
            import resource
            peak = resource.getrusage(resource.RUSAGE_CHILDREN).ru_maxrss
            peak_mib = peak / (1024**2 if sys.platform == "darwin" else 1024)
            assert peak_mib < 512, peak_mib
            memory = f", peak child RSS {peak_mib:.1f} MiB"
        status = call("catalog-status", "--details")
        assert status["phase"] == "ready" and status["excluded"] == 3 and status["total"] == estimate["files"], status
        assert expect("packone", "pack-one.zip")["contentStatus"] == "내용 미검색"
        assert call("catalog-search", "packone", english=True)["hits"][0]["contentStatus"] == "Name only"
        assert [hit["name"] for hit in find("datefixture modified in the last 7 days")] == ["datefixture-current.txt"]
        assert [hit["name"] for hit in find('datefixture "event today fixture"')] == [old_date.name]
        expect("日本語", "datefixture-current.txt", "Body")
        expect("한글문서", "한글문서.hwp")
        hit = expect("가나다파일", "가나다_파일.txt", "Name")
        assert Path(hit["path"]).read_text(encoding="utf-8") == "가 나-다_단서", hit
        expect("ㄱㄴㄷㅍㅇ", "가나다_파일.txt", "Name")
        expect("가나다단서", "가나다_파일.txt", "Body")
        expect("ㄱㄴㄷㄷㅅ", "가나다_파일.txt", "Body")
        for folder in ("build", "output", "cache", ".config", "env"):
            expect(f"visible-{folder}", f"visible-{folder}.txt")
        assert not find("hidden-build")
        assert not find("venv-note")
        expect("회의일정", "primary.md", "Title")
        expect("WordTitleOnly", "office.docx", "Title")
        expect("제목스타일검증", "office.docx", "Title")
        ranked = find("업무문서")
        ranked = [hit for hit in ranked if hit["kind"] == "document"]
        assert [hit["name"] for hit in ranked][:4] == [
            "업무-문서.md", "title.md", "경로항목.md", "body.md"
        ]
        expect("pdfpreviewsample", "pages.pdf", "Body")
        expect("PdfTitleOnly", "pages.pdf", "Title")
        expect("PdfBookmarkOnly", "pages.pdf", "Title")
        assert expect("camera", "camera.jpg")["captured"].startswith("2021-07-04")
        for missing in ("뒤쪽전용단서", "pdfsixthpageonly", "csv다음행", "로그전용단서", "대용량로그단서"):
            assert not find(missing), missing
        assert not find("큰파일전용단서")
        with closing(sqlite3.connect(db)) as sql:
            assert sql.execute(
                "SELECT count(*) FROM chunks JOIN files ON file_id=files.id WHERE path IN (?,?)",
                (str(sparse), str(large_json)),
            ).fetchone()[0] == 0
            assert db.stat().st_size < 2 * 1024 * 1024, db.stat().st_size

        set_scope({**default, "options": {**default["options"], "full": [
            {"folder": str(root), "extensions": [".md", ".pdf"]},
            {"folder": str(root / "logs"), "extensions": [".log"]},
        ]}})
        call("catalog-index")
        expect("뒤쪽전용단서", "primary.md", "Body")
        expect("pdfsixthpageonly", "pages.pdf", "Body")
        expect("일반로그텍스트", "run.log", "Body")
        assert not find("로그전용단서")

        set_scope({**default, "roots": [str(root), str(root / "project/build")]})
        call("catalog-index")
        expect("hidden-build", "hidden-build.txt")
        assert not find("nested-hidden")
        set_scope({**default, "options": {**default["options"], "restoredRoots": [str(root / "project/.venv")]}})
        call("catalog-index")
        expect("복원전용단서", "venv-note.txt")
        assert not find("nested-hidden")
        set_scope({**default, "excludeRoots": [str(root / "project")],
                   "options": {**default["options"], "restoredRoots": [str(root / "project/.venv")]}})
        call("catalog-index")
        assert not find("venv-note")
        print(f"PASS: L0/L1/L2, exclusions/restore, NFC/initials/spacing/rank, Word/PDF/EXIF, "
              f"first indexing {seconds:.2f}s{memory}, 1 GiB CSV/JSONL metadata only")


if __name__ == "__main__":
    main()
