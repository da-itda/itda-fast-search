"""Check folder-context matching and related files through the catalog CLI."""

import json
import os
import subprocess
import sys
import time
from pathlib import Path
from tempfile import TemporaryDirectory


def main():
    engine = Path(sys.argv[1]).resolve()
    with TemporaryDirectory(prefix="zzparentword-") as temp:
        directory = Path(temp)
        root = directory / "workroot"
        config = directory / "scope.json"
        db = directory / "catalog.sqlite"
        config.write_text(json.dumps({"roots": [str(root)], "extensions": [".md", ".txt"]}))

        def run(command, *args):
            output = subprocess.check_output([str(engine), command, str(db), str(config), *args],
                                             text=True, timeout=60)
            return json.loads(output) if output.strip() else None

        def write(relative, text="", age_hours=0):
            path = root / relative
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text(text, encoding="utf-8")
            if age_hours:
                stamp = time.time() - age_hours * 3600
                os.utime(path, (stamp, stamp))
            return path

        # Folder context
        quote = write("고객사A/2026 제안/견적서.txt", "", 48)
        write("견적 안내.txt", "", 48)
        near = write("프로젝트해솔/개요.txt", "", 300)
        deep = write("프로젝트해솔/자료/2025/세부.txt", "", 1)

        # Related files
        plan = write("기획/기획서_v2.txt", "본문")
        write("기획/기획서_v2.pdf")
        v1 = write("기획/기획서_v1.txt", "", 72)
        final = write("기획/기획서_최종.txt", "", 1)
        copy = write("Downloads/기획서 (1).txt", "", 400)
        sibling = write("기획/일정표.txt", "", 2)
        budget = write("재무/예산표.txt", "", 800)
        img1 = write("사진/IMG_0001.txt", "", 500)
        write("사진/IMG_0002.txt", "", 500)
        note_a = write("notes/회의 메모.md", "다음 단계는 [[실행 계획]]을 본다.")
        note_b = write("notes/실행 계획.md", "# 실행 계획")

        run("catalog-index")

        def search(query):
            return [hit["path"] for hit in run("catalog-search", query)["hits"]]

        hits = search("고객사a 견적")
        assert hits and hits[0] == str(quote), f"A term in a parent folder should find the file: {hits}"
        assert not search("zzparentword"), "Folders above the search folder must not match every file."
        hits = search("프로젝트해솔")
        assert hits.index(str(near)) < hits.index(str(deep)), f"The nearer folder should rank first: {hits}"

        for opened in (plan, budget):
            subprocess.check_call([str(engine), "catalog-open", str(db), str(opened)], timeout=30)

        def related(path):
            return {Path(item["path"]).name: item["reasons"] for item in run("catalog-related", str(path))}

        found = related(plan)
        assert found.get("기획서_v2.pdf", [None])[0] == "sameName", found
        for name in ("기획서_v1.txt", "기획서_최종.txt", "기획서 (1).txt"):
            assert "version" in found.get(name, []), (name, found)
        assert "sameDay" in found.get("일정표.txt", []), found
        assert "openedTogether" in found.get("예산표.txt", []), found
        assert "version" not in related(img1).get("IMG_0002.txt", []), "Camera names are too common to be versions."
        assert "linksTo" in related(note_a).get("실행 계획.md", []), related(note_a)
        assert "linkedFrom" in related(note_b).get("회의 메모.md", []), related(note_b)
        assert run("catalog-related", str(directory / "outside.txt")) == [], "Files outside the scope have no relations."
        print("PASS: parent-folder topics, nearer folders first, no matches above the scope, "
              "same name, versions, same-day siblings, opened together, note links")


if __name__ == "__main__":
    main()
