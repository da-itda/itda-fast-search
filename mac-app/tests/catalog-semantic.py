"""Check whole-index meaning search through the catalog CLI with a stand-in for the local Ollama API."""

import json
import math
import os
import socket
import sqlite3
import subprocess
import sys
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from tempfile import TemporaryDirectory

# Each concept is one vector dimension; texts sharing concepts are close in meaning.
CONCEPTS = {
    "home": ["집", "전세", "월세"],
    "money": ["보증금", "계약금", "송금", "이체"],
    "bank": ["은행", "이체", "계좌"],
    "pet": ["고양이", "강아지", "사료"],
    "meeting": ["회의", "안건"],
}
DIMENSIONS = len(CONCEPTS) + 1


def embed(text):
    vector = [sum(text.count(word) for word in words) for words in CONCEPTS.values()]
    vector.append(0.2)  # Every text shares a little, as real embeddings do.
    length = math.sqrt(sum(value * value for value in vector))
    return [value / length for value in vector]


class FakeOllama:
    def __init__(self):
        self.models = ["fake-embed:latest"]
        self.texts = 0
        self.inputs = []  # every text sent, with its task prefix
        self.delay = 0.0  # seconds before answering, as when the model is loading or busy
        self.server = None

    def start(self, port):
        owner = self

        class Handler(BaseHTTPRequestHandler):
            protocol_version = "HTTP/1.1"

            def log_message(self, *args):
                pass

            def reply(self, value):
                data = json.dumps(value).encode()
                self.send_response(200)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(data)))
                self.end_headers()
                self.wfile.write(data)

            def do_GET(self):
                self.reply({"models": [{"name": name, "digest": "digest-" + name, "size": 1} for name in owner.models]})

            def do_POST(self):
                if self.headers.get("Content-Length"):
                    raw = self.rfile.read(int(self.headers["Content-Length"]))
                else:
                    raw = b""
                    while True:
                        size = int(self.rfile.readline().strip().split(b";")[0], 16)
                        if size == 0:
                            self.rfile.readline()
                            break
                        raw += self.rfile.read(size)
                        self.rfile.readline()
                body = json.loads(raw)
                time.sleep(owner.delay)
                owner.texts += len(body["input"])
                owner.inputs.extend(body["input"])
                self.reply({"embeddings": [embed(text) for text in body["input"]]})

        self.server = ThreadingHTTPServer(("127.0.0.1", port), Handler)
        threading.Thread(target=self.server.serve_forever, daemon=True).start()

    def stop(self):
        self.server.shutdown()
        self.server.server_close()


def free_port():
    with socket.socket() as probe:
        probe.bind(("127.0.0.1", 0))
        return probe.getsockname()[1]


def main():
    engine = Path(sys.argv[1]).resolve()
    port = free_port()
    environment = dict(os.environ, COMFY_SEARCH_OLLAMA_PORT=str(port))
    ollama = FakeOllama()
    ollama.start(port)
    with TemporaryDirectory(prefix="semantic-") as temp:
        directory = Path(temp)
        root = directory / "docs"
        config = directory / "scope.json"
        db = directory / "catalog.sqlite"
        config.write_text(json.dumps({"roots": [str(root)], "extensions": [".md", ".txt"]}))
        # The built-in model is never downloaded here.
        environment["COMFY_SEARCH_MODEL_DIR"] = str(directory / "model")

        def run(command, *args):
            output = subprocess.check_output([str(engine), command, str(db), str(config), *args],
                                             text=True, timeout=120, env=environment)
            return json.loads(output) if output.strip() else None

        def write(relative, text):
            path = root / relative
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text(text, encoding="utf-8")
            return path

        def search(query, model="fake-embed"):
            return {Path(hit["path"]).name: hit["sources"] for hit in run("catalog-search", query, model)["hits"]}

        rent = write("2023/확인증.txt", "전세 계약금 이체 확인증. 계좌에서 처리되었습니다.")
        write("메모/구매 목록.txt", "고양이 사료와 모래를 산다.")
        write("메모/주간 회의록.txt", "이번 주 회의 안건 정리")
        write("메모/빈칸.txt", "   ")

        run("catalog-index", "--model", "fake-embed")
        status = run("catalog-status")
        assert status["embeddable"] == 3 and status["embedded"] == 3, status
        assert not status.get("embedProblem"), status

        found = search("집 보증금 은행 내역")
        assert found.get("확인증.txt") == ["Semantic"], f"A file with the same meaning should be found: {found}"
        assert "구매 목록.txt" not in found, f"Unrelated files stay out: {found}"
        keyword_only = {Path(hit["path"]).name for hit in run("catalog-search", "집 보증금 은행 내역")["hits"]}
        assert "확인증.txt" not in keyword_only, "Without a model the search uses words only."

        ordered = list(search("회의록").items())
        assert ordered and ordered[0][0] == "주간 회의록.txt" and "Semantic" not in ordered[0][1], ordered

        # A slow model: plain search answers with words alone; --stream sends words first, then adds meaning.
        ollama.delay = 2.5
        started = time.time()
        slow = search("집 보증금 은행 내역")
        assert "확인증.txt" not in slow and time.time() - started < 2.4, f"Without --stream a slow model is skipped: {slow}"
        started = time.time()
        stream = subprocess.Popen([str(engine), "catalog-search", str(db), str(config), "집 보증금 은행 내역", "fake-embed",
                                   "--stream"], stdout=subprocess.PIPE, text=True, env=environment)
        first = json.loads(stream.stdout.readline())
        first_at = time.time() - started
        lines = [first] + [json.loads(line) for line in stream.stdout if line.strip()]
        assert stream.wait(timeout=30) == 0
        names = [{Path(hit["path"]).name for hit in line["hits"]} for line in lines]
        assert len(lines) == 2 and first_at < 1.5 and "확인증.txt" not in names[0] and "확인증.txt" in names[1], \
            (first_at, names)
        ollama.delay = 0
        warm = subprocess.run([str(engine), "catalog-search", str(db), str(config), "집 보증금 은행 내역", "fake-embed",
                               "--stream"], capture_output=True, text=True, env=environment, check=True).stdout.splitlines()
        assert len(warm) == 1 and "확인증.txt" in {Path(hit["path"]).name for hit in json.loads(warm[0])["hits"]}, \
            f"A quick model gives one complete list: {warm}"

        before = ollama.texts
        search("ㅈㅅ")
        assert ollama.texts == before, "Initials are not sent to the model."

        # Changed text is embedded again; the old meaning is gone.
        write("2023/확인증.txt", "강아지 사료 영수증")
        os.utime(rent, (time.time() + 5, time.time() + 5))
        run("catalog-index", "--model", "fake-embed")
        assert ollama.texts > before, "The changed file should be embedded again."
        assert "확인증.txt" not in search("집 보증금 은행 내역"), "Vectors for old text must be removed."
        assert search("고양이 사료").get("확인증.txt") is not None, search("고양이 사료")

        # Vectors from one model are not compared with another model's query.
        ollama.models.append("other-embed:latest")
        assert "구매 목록.txt" not in search("반려 고양이", "other-embed"), "Vectors from fake-embed are ignored."
        assert run("catalog-embed", "other-embed") is True
        assert run("catalog-status")["embedded"] == 3

        # Meaning-only files form their own short group after every word match, whatever its kind.
        for number in range(10):
            write(f"주문/주문 {number}.txt", f"사료 {number}번 주문")
        write("사진/강아지.png", "")
        run("catalog-index", "--model", "other-embed")
        listed = [(Path(hit["path"]).name, hit["sources"]) for hit in run("catalog-search", "강아지", "other-embed")["hits"]]
        meaning = [index for index, (_, sources) in enumerate(listed) if sources == ["Semantic"]]
        assert 0 < len(meaning) <= 8, f"At most eight meaning-only files: {listed}"
        assert meaning == list(range(len(listed) - len(meaning), len(listed))), f"Meaning-only files come last: {listed}"
        assert {"확인증.txt", "강아지.png"} <= {name for name, _ in listed[:meaning[0]]}, listed

        # Opening a search window can load the model ahead of the first query.
        before = ollama.texts
        subprocess.check_call([str(engine), "meaning-warm", "other-embed"], timeout=30, env=environment)
        assert ollama.texts == before + 1, "meaning-warm sends one small request"

        # EmbeddingGemma needs task prefixes: document pieces and queries are marked differently.
        ollama.models.append("embeddinggemma:latest")
        ollama.inputs.clear()
        assert run("catalog-embed", "embeddinggemma") is True
        assert ollama.inputs and all(text.startswith("title: none | text: ") for text in ollama.inputs), ollama.inputs[:2]
        ollama.inputs.clear()
        def meaning(model):
            return [name for name, sources in search("반려 고양이", model).items() if sources == ["Semantic"]]
        assert meaning("embeddinggemma"), "Prefixed vectors give meaning matches."
        assert ollama.inputs == ["task: search result | query: 반려 고양이"], ollama.inputs
        # Vectors made before the prefixes are not compared with a prefixed query, and are built again.
        with sqlite3.connect(db) as connection:
            connection.execute("UPDATE meta SET value = replace(value, '#p1', '') WHERE key = 'vector_model'")
        connection.close()
        assert not meaning("embeddinggemma"), "Vectors without prefixes are ignored."
        ollama.inputs.clear()
        assert run("catalog-embed", "embeddinggemma") is True and ollama.inputs, "A prefix change builds the vectors again."
        assert meaning("embeddinggemma")

        # The built-in model that was not downloaded: the index says so, and the search answers by words.
        assert subprocess.check_output([str(engine), "model-status"], text=True, env=environment).count('"installed":false') == 1
        assert run("catalog-embed", "builtin:embeddinggemma-300m") is True
        assert "받지 않았습니다" in run("catalog-status")["embedProblem"] or "not been downloaded" in run("catalog-status")["embedProblem"]
        assert "주간 회의록.txt" in search("회의록", "builtin:embeddinggemma-300m")

        # Without Ollama the search still answers by words, and the index says why it is behind.
        ollama.stop()
        started = time.time()
        words = search("회의록", "other-embed")
        assert "주간 회의록.txt" in words and time.time() - started < 10, words
        write("메모/새 메모.txt", "회의 안건 추가")
        run("catalog-index", "--model", "other-embed")
        status = run("catalog-status")
        assert status["embedProblem"] and status["embedded"] < status["embeddable"], status
        print("PASS: whole-index meaning, words first, initials skipped, changed text re-embedded, "
              "model mismatch ignored, model switch rebuilds, meaning group last and short, warm-up, streamed words first, "
              "task prefixes and their rebuild, built-in model missing, Ollama down falls back to words")


if __name__ == "__main__":
    main()
