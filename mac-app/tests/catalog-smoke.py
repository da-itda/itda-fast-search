"""Exercise the same catalog commands Raycast uses against isolated synthetic files."""

from contextlib import closing
import json
import os
import sqlite3
import subprocess
import sys
import tempfile
import time
import zipfile
from pathlib import Path


def write_pdf(path, pages, title=None, bookmark=None):
    font = 3 + len(pages) * 2
    children = " ".join(f"{3 + i * 2} 0 R" for i in range(len(pages)))
    objects = [
        "<< /Type /Catalog /Pages 2 0 R >>",
        f"<< /Type /Pages /Count {len(pages)} /Kids [{children}] >>",
    ]
    for index, text in enumerate(pages):
        objects.append(
            f"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 200]"
            f" /Resources << /Font << /F1 {font} 0 R >> >> /Contents {4 + index * 2} 0 R >>"
        )
        commands = f"BT /F1 12 Tf 20 100 Td ({text}) Tj ET"
        objects.append(f"<< /Length {len(commands)} >>\nstream\n{commands}\nendstream")
    objects.append("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>")
    if bookmark:
        outline = len(objects) + 1
        objects[0] = f"<< /Type /Catalog /Pages 2 0 R /Outlines {outline} 0 R >>"
        objects.append(f"<< /Type /Outlines /First {outline+1} 0 R /Last {outline+1} 0 R /Count 1 >>")
        objects.append(f"<< /Title ({bookmark}) /Parent {outline} 0 R /Dest [3 0 R /Fit] >>")
    info = ""
    if title:
        objects.append(f"<< /Title ({title}) >>")
        info = f" /Info {len(objects)} 0 R"
    pdf = bytearray(b"%PDF-1.4\n")
    offsets = [0]
    for i, obj in enumerate(objects, 1):
        offsets.append(len(pdf))
        pdf.extend(f"{i} 0 obj\n{obj}\nendobj\n".encode())
    xref = len(pdf)
    pdf.extend(f"xref\n0 {len(offsets)}\n0000000000 65535 f \n".encode())
    pdf.extend("".join(f"{offset:010d} 00000 n \n" for offset in offsets[1:]).encode())
    pdf.extend(f"trailer\n<< /Size {len(offsets)} /Root 1 0 R{info} >>\nstartxref\n{xref}\n%%EOF\n".encode())
    path.write_bytes(pdf)


def main():
    engine = Path(sys.argv[1]).resolve()
    with tempfile.TemporaryDirectory(prefix="comfy-catalog-checks-") as test:
        temp = Path(test)
        root, other, excluded = (temp / name for name in ("자료", "다른 폴더", "미선택"))
        for directory in (root, other, excluded):
            directory.mkdir()
        config, db = temp / "scope.json", temp / "test.sqlite"
        boundary_text = "자정경계토큰"
        long_phrase = "긴검색구문" * 70
        (root / "긴 메모.txt").write_text(
            "a" * (16384 - 2) + boundary_text + "\n" + "b" * 15800 + long_phrase
            + "\n" + "c" * 300000 + "\n보고\n마지막바다문구", encoding="utf-8"
        )
        (root / "태그노트.md").write_text("---\naliases: [별단서]\n---\n연결문구 [[목표노트]]", encoding="utf-8")
        (root / "목표노트.md").write_text("본문입니다.", encoding="utf-8")
        (root / "비어있음.txt").touch()
        (root / "손상.pdf").write_text("not a PDF", encoding="utf-8")
        (root / "제외.csv").write_text("제외단어", encoding="utf-8")
        (other / "문서.txt").write_bytes("구형한글본문".encode("cp949"))
        (excluded / "미선택.txt").write_text("제외단어", encoding="utf-8")
        with zipfile.ZipFile(root / "긴 워드.docx", "w") as doc:
            doc.writestr("word/document.xml", '<w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body>'
                '<w:p><w:r><w:t>' + "a" * 80000 + " 워드끝기록</w:t></w:r></w:p></w:body></w:document>")
        write_pdf(root / "긴 PDF.pdf", ["first page"] * 100 + ["lastpdfneedle"])

        config.write_text(json.dumps({"roots": [str(root), str(other), str(temp / "찾을 수 없음")],
                                      "extensions": [".txt", ".md", ".pdf", ".docx"],
                                      "options": {"full": [{"folder": str(folder),
                                            "extensions": [".txt", ".md", ".pdf", ".docx"]} for folder in (root, other)]}}))

        def command(mode, *args):
            return [str(engine), mode, str(db), str(config), *args]

        def run(mode, *args):
            output = subprocess.check_output(command(mode, *args), text=True)
            return json.loads(output) if output else None

        def hit(query, name, source="Body"):
            result = run("catalog-search", query)
            assert any(item["name"] == name and source in item["sources"] for item in result["hits"]), (query[:40], result)

        run("catalog-index")
        status = run("catalog-status", "--details")
        assert (status["phase"], status["total"], status["indexed"], status["failed"], status["empty"],
                status["foldersFailed"]) == ("ready", 9, 6, 1, 1, 1), status
        assert len(status["issues"]) == 3, status
        assert any(issue["kind"] == "empty" for issue in status["issues"]), status
        for query in (boundary_text, long_phrase, "마지막바다문구", "보고"):
            hit(query, "긴 메모.txt")
        hit("워드끝기록", "긴 워드.docx")
        hit("lastpdfneedle", "긴 PDF.pdf")
        hit("구형한글본문", "문서.txt")
        hit("별단서", "태그노트.md", "Alias")
        hit("연결문구", "목표노트.md", "Link")
        assert run("catalog-search", "제외단어")["total"] == 0

        with closing(sqlite3.connect(db)) as connection:
            # Leave the actual local file intact to simulate a formerly cloud-only file becoming available.
            path = str(other / "문서.txt")
            connection.execute("UPDATE files SET state = 3, reason = ? WHERE path = ?",
                               ("로컬로 다운로드되지 않은 파일입니다.", path))
            connection.commit()
        run("catalog-index")
        assert run("catalog-status")["failed"] == 1
        hit("구형한글본문", "문서.txt")

        (root / "비어있음.txt").write_text("고쳐서추가된문구", encoding="utf-8")
        (root / "긴 메모.txt").unlink()
        (other / "문서.txt").rename(other / "이동.txt")
        run("catalog-index")
        hit("고쳐서추가된문구", "비어있음.txt")
        hit("구형한글본문", "이동.txt")
        assert run("catalog-search", "마지막바다문구")["total"] == 0

        def file_id(path):
            with closing(sqlite3.connect(db)) as connection:
                return connection.execute("SELECT id FROM files WHERE path = ?", (str(path),)).fetchone()

        unchanged = file_id(root / "긴 워드.docx")
        config.write_text(json.dumps({"roots": [str(root)], "extensions": ["docx", "csv"]}))
        run("catalog-index")
        assert file_id(root / "긴 워드.docx") == unchanged
        assert run("catalog-status")["indexed"] == 2
        hit("제외단어", "제외.csv")
        assert run("catalog-search", "구형한글본문")["total"] == 0

        nested = root / "exclude-this-folder"
        nested.mkdir()
        (nested / "unsearchable.csv").write_text("제외폴더본문", encoding="utf-8")
        config.write_text(json.dumps({"roots": [str(root)], "extensions": ["docx", "csv"],
                                      "excludeRoots": [str(nested)]}))
        run("catalog-index")
        assert run("catalog-status")["indexed"] == 2
        assert run("catalog-search", "제외폴더본문")["total"] == 0

        # AI meaning search was removed. Older apps may still pass a model, and older catalogs hold its data.
        with closing(sqlite3.connect(db)) as connection, connection:
            connection.executescript("""
                CREATE TABLE vectors(id INTEGER PRIMARY KEY, file_id INTEGER NOT NULL, piece INTEGER NOT NULL, data BLOB NOT NULL);
                CREATE TRIGGER chunks_vectors_remove AFTER DELETE ON chunks BEGIN DELETE FROM vectors WHERE file_id = old.file_id; END;
                INSERT INTO meta(key, value) VALUES('vector_model', 'old@digest'), ('vector_problem', 'old');
            """)
        leftovers = [db.with_name(db.name + suffix) for suffix in (".meaning", ".vectors.lock", ".meaning.0a1b.tmp")]
        for leftover in leftovers:
            leftover.write_bytes(b"old")
        run("catalog-index", "--model", "old-model")
        with closing(sqlite3.connect(db)) as connection:
            assert connection.execute("SELECT count(*) FROM sqlite_master WHERE name IN ('vectors', 'chunks_vectors_remove')"
                                      ).fetchone()[0] == 0
            assert connection.execute("SELECT count(*) FROM meta WHERE key LIKE 'vector_%'").fetchone()[0] == 0
        assert not any(leftover.exists() for leftover in leftovers)
        status = run("catalog-status")
        assert not any(key.startswith("embed") for key in status), status
        plain = run("catalog-search", "제외")
        assert run("catalog-search", "제외", "old-model") == plain
        streamed = subprocess.check_output(command("catalog-search", "제외", "old-model", "--stream"), text=True).splitlines()
        assert len(streamed) == 1 and json.loads(streamed[0]) == plain and "documentsCompared" not in plain, streamed
        for removed in ("catalog-embed", "model-status"):
            assert subprocess.run([str(engine), removed, str(db), str(config), "x"], capture_output=True).returncode == 2

        if "--large" in sys.argv[2:]:
            large = temp / "대량"
            large.mkdir()
            for index in range(20030):
                (large / f"{index:05}.txt").write_text(f"synthetic body {index}\n", encoding="utf-8")
            config.write_text(json.dumps({"roots": [str(large)], "extensions": ["txt"],
                                          "options": {"full": [{"folder": str(large), "extensions": ["txt"]}]}}))
            worker = subprocess.Popen(command("catalog-index"))
            try:
                deadline = time.monotonic() + 45
                while time.monotonic() < deadline and worker.poll() is None:
                    progress = run("catalog-status")
                    if 0 < progress["indexed"] < 20030:
                        worker.terminate()
                        break
                    time.sleep(0.05)
                assert worker.wait(timeout=10) != 0, "the worker finished before a partial build could be tested"
                partial = run("catalog-status")
                assert 0 < partial["indexed"] < 20030, partial
            finally:
                if worker.poll() is None:
                    worker.kill()
                    worker.wait()
            run("catalog-index")
            assert run("catalog-status")["indexed"] == 20030
            hit("synthetic body 20029", "20029.txt")

        print("PASS: scopes, Korean/long queries, full TXT/Word/PDF, aliases/links, issue details, changes, removed AI data and arguments"
              + (", interruption and 20,030 documents" if "--large" in sys.argv[2:] else ""))


if __name__ == "__main__":
    main()
