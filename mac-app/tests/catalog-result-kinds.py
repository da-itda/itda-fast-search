"""Exercise folder and app discovery and grouping through the macOS catalog CLI."""

import json
import sqlite3
import subprocess
import sys
from pathlib import Path
from tempfile import TemporaryDirectory


def main():
    if sys.platform != "darwin":
        raise SystemExit("This check requires macOS.")
    engine = Path(sys.argv[1]).resolve()
    old_engine = Path(sys.argv[2]).resolve() if len(sys.argv) > 2 else engine
    with TemporaryDirectory(prefix="comfy-result-kinds-") as temp:
        directory = Path(temp)
        root = directory / "comfyfixture-root"
        root.mkdir()
        config = directory / "scope.json"
        db = directory / "catalog.sqlite"
        excluded = root / "comfyfixture-excluded"
        config.write_text(json.dumps({"roots": [str(root)], "extensions": ["txt"],
                                      "excludeRoots": [str(excluded)]}))

        def run(command, *args, executable=engine):
            output = subprocess.check_output([str(executable), command, str(db), str(config), *args],
                                             text=True, timeout=30)
            return json.loads(output) if output else None

        def search(query):
            return run("catalog-search", query)["hits"]

        memo = root / "comfyfixture.txt"
        memo.write_text("migrationbodycheck", encoding="utf-8")
        run("catalog-index", executable=old_engine)
        assert search("migrationbodycheck")[0]["path"] == str(memo)
        with sqlite3.connect(db) as connection:
            original = connection.execute(
                "SELECT id, text FROM chunks WHERE text = ?", ("migrationbodycheck",)).fetchone()
        assert original, "Existing contents must be searchable before upgrading."

        for index in range(34):
            (root / f"comfyfixture-folder-{index:02}").mkdir()
        bundle = root / "comfyfixture-bundle.app"
        (bundle / "Contents").mkdir(parents=True)
        (bundle / "Contents" / "appinternalneedle.txt").write_text("appinternalneedle", encoding="utf-8")
        (root / "comfyfixture.exe").touch()
        command = root / "comfyfixture.command"
        command.touch()
        command.chmod(0o755)
        (root / "comfyfixture.zip").touch()
        excluded.mkdir()
        (excluded / "comfyfixture.app").mkdir()
        (root / "node_modules" / "comfyfixture-generated.app").mkdir(parents=True)
        dotted = root / "comfyfixture.notes.txt"
        dotted.mkdir()

        run("catalog-index")
        hits = search("comfyfixture")
        kinds = [hit["kind"] for hit in hits]
        assert kinds == ["application"] * 3 + ["folder"] * 30 + ["document", "other"], hits
        assert {hit["name"] for hit in hits[:3]} == {bundle.name, command.name, "comfyfixture.exe"}
        assert any(hit["path"] == str(root) for hit in search("comfyfixture-root"))
        assert not search("appinternalneedle"), "An app bundle must be a single metadata entry."
        assert not search("comfyfixture-excluded")
        assert not search("comfyfixture-generated")
        assert all(hit["path"] != str(dotted) for hit in search("ext:txt"))
        assert run("catalog-status")["total"] == run("catalog-estimate")["files"] == 5
        calculator = Path("/System/Applications/Calculator.app")
        if calculator.is_dir():
            assert any(hit["path"] == str(calculator) and hit["kind"] == "application"
                       for hit in search("calculator"))
        safari = Path("/Applications/Safari.app")
        if safari.is_symlink():
            assert any(hit["path"] == str(safari) and hit["kind"] == "application" for hit in search("safari"))
        with sqlite3.connect(db) as connection:
            result = connection.execute("SELECT id, text FROM chunks WHERE text = ?",
                                        ("migrationbodycheck",)).fetchone()
            assert result == original
            assert connection.execute("SELECT count(*) FROM files WHERE path = ?", (str(bundle),)).fetchone() == (1,)

        command.unlink()
        dotted.rmdir()
        run("catalog-index")
        assert not search("comfyfixture.command")
        assert all(hit["path"] != str(dotted) for hit in search("comfyfixture.notes.txt"))
        print("PASS: program/folder/document/other order, 30 per type, bundle/exclusion rules, "
              "selected folder, default apps, index upgrade and stale removal")


if __name__ == "__main__":
    main()
