"""Exercise Spotlight export and open validation through the catalog CLI."""

import json
import sqlite3
import subprocess
import sys
from pathlib import Path
from tempfile import TemporaryDirectory


def main():
    engine = Path(sys.argv[1]).resolve()
    with TemporaryDirectory(prefix="itda-spotlight-") as temporary:
        directory = Path(temporary)
        root = directory / "search"
        vault, sibling, excluded = root / "Vault", root / "VaultOther", root / "Vault" / "Excluded"
        for folder in (vault, sibling, excluded):
            folder.mkdir(parents=True, exist_ok=True)
        config = directory / "scope.json"
        db = directory / "catalog.sqlite"
        config.write_text(json.dumps({"roots": [str(root)], "extensions": ["md", "txt"],
                                      "excludeRoots": [str(excluded)]}))
        other_scope = directory / "other"
        other_scope.mkdir()
        indexed = vault / "Field Notes.md"
        indexed.write_text("---\naliases: [zirconvoyager]\n---\n# Field Heading\n"
                           "glacierpreview " + "a" * 4000, encoding="utf-8")
        cloud = vault / "Download Pending.md"
        cloud.write_text("example", encoding="utf-8")
        for path in (sibling / "Other.md", excluded / "Excluded.md", other_scope / "Outside.md",
                     vault / "Ordinary.hwp"):
            path.write_text("unexported sample", encoding="utf-8")
        for index in range(135):
            (vault / f"Entry {index}.txt").write_text(f"Entry {index}", encoding="utf-8")

        def run(command, *args):
            output = subprocess.check_output([str(engine), command, str(db), str(config), *args],
                                             text=True, timeout=20)
            return json.loads(output) if output else None

        run("catalog-index")
        with sqlite3.connect(db) as connection:
            connection.execute("UPDATE files SET state = 3 WHERE path = ?", (str(cloud),))
        selected = json.dumps([str(vault), str(other_scope)])
        first = run("catalog-spotlight", selected, "0")
        assert len(first["documents"]) == 128 and first["next"] > 0
        second = run("catalog-spotlight", selected, str(first["next"]), first["generation"])
        assert second["generation"] == first["generation"] and "next" not in second
        all_docs = first["documents"] + second["documents"]
        assert len(all_docs) == 136
        assert len({doc["path"] for doc in all_docs}) == 136
        assert all(Path(doc["path"]).parent == vault for doc in all_docs)
        record = next(doc for doc in all_docs if doc["path"] == str(indexed))
        assert record["name"] == "Field Notes.md"
        assert record["title"].strip() == "field heading" and record["aliases"] == ["zirconvoyager"], (
            record["title"], record["aliases"])
        assert "glacierpreview" in record["preview"] and len(record["preview"]) == 2048
        assert run("catalog-spotlight-contains", selected, str(indexed))
        for path in (cloud, sibling / "Other.md", excluded / "Excluded.md", other_scope / "Outside.md",
                     vault / "Ordinary.hwp"):
            assert not run("catalog-spotlight-contains", selected, str(path)), path

        indexed.unlink()
        run("catalog-index")
        assert run("catalog-spotlight", selected, "0", first["generation"]) is None
        assert not run("catalog-spotlight-contains", selected, str(indexed))
    print("PASS: Spotlight document aliases/preview, bounded paging, scope/exclusion checks, cloud items, stale generation and opens")


if __name__ == "__main__":
    main()
