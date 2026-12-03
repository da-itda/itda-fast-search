"""Check a genuine offline .md file without reading its data; pass the engine and path."""
from contextlib import closing
import json
import os
import sqlite3
import subprocess
import sys
import tempfile
from pathlib import Path


def offline(path):
    info = path.stat()
    return bool((getattr(info, "st_flags", 0) & 0x40000000) or
                (getattr(info, "st_file_attributes", 0) & 0x00441000))


engine = Path(sys.argv[1]).absolute()
candidate = Path(sys.argv[2]).absolute()
assert candidate.suffix.lower() == ".md" and offline(candidate)
with tempfile.TemporaryDirectory(prefix="comfy-real-cloud-") as work:
    config = Path(work) / "scope.json"
    database = Path(work) / "cloud.sqlite"
    config.write_text(json.dumps({"roots": [str(candidate.parent)], "extensions": [".md"]}))
    subprocess.check_call([engine, "catalog-index", database, config], timeout=60)
    assert offline(candidate), "file ceased to be offline"
    with closing(sqlite3.connect(database)) as index:
        row = index.execute(
            "SELECT files.state, mode, (SELECT count(*) FROM chunks WHERE file_id=files.id) FROM files WHERE path=?",
            (str(candidate),),
        ).fetchone()
    assert row == (3, 1, 0), row
    print("PASS: real cloud Markdown, offline before and after, L1 requested, L0 kept, zero body chunks")
