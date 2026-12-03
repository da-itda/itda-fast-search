"""Confirm lock reporting and copy an existing SQLite catalog into the Mac app's storage."""

import fcntl
import json
import sqlite3
import subprocess
import sys
from pathlib import Path
from tempfile import TemporaryDirectory


def main():
    engine = Path(sys.argv[1]).resolve()
    with TemporaryDirectory(prefix="itda-adopt-") as scratch:
        home = Path(scratch)
        source = home / "legacy"
        source.mkdir()
        target = home / "native"
        target.mkdir()
        notes = home / "notes"
        notes.mkdir()
        (notes / "Status.md").write_text("# Status\nLegacy content survives migration.", encoding="utf-8")
        settings = {"roots": [str(notes)], "extensions": ["md"], "marker": {"future": True}}
        (source / "scope.json").write_text(json.dumps(settings), encoding="utf-8")

        def call(command, folder, *arguments):
            db = folder / "file-levels.sqlite"
            actual = [str(engine), command, str(db), *map(str, arguments)]
            output = subprocess.check_output(actual, text=True, timeout=25)
            return json.loads(output) if output else None

        source_db = source / "file-levels.sqlite"
        with (source / "file-levels.sqlite.lock").open("w") as lock:
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
            assert call("catalog-index", source, source / "scope.json", "--report") is False
            assert call("catalog-adopt", target, source_db) is False
        assert call("catalog-index", source, source / "scope.json", "--report") is True
        with sqlite3.connect(source_db) as connection:
            first = connection.execute("SELECT id, text FROM chunks").fetchone()
        assert call("catalog-adopt", target, source_db) is True
        assert json.loads((target / "scope.json").read_text()) == settings
        assert (source / "scope.json").exists()
        with sqlite3.connect(target / "file-levels.sqlite") as connection:
            assert connection.execute("SELECT id, text FROM chunks").fetchone() == first
        result = call("catalog-search", target, target / "scope.json", "survives migration")
        assert result["hits"][0]["name"] == "Status.md"
        (source / "scope.json").write_text(json.dumps({**settings, "marker": "old"}))
        assert call("catalog-adopt", target, source_db) is True
        assert json.loads((target / "scope.json").read_text()) == settings
    print("PASS: index lock reporting, existing metadata and body reuse, legacy data retained, idempotent migration")


if __name__ == "__main__":
    main()
