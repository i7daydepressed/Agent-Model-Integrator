"""Вместо Cloud.ru. Умеет отвечать только на сценарии локальной лаборатории."""

from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import hashlib
from pathlib import Path
import ssl
import socket
import threading
import time

from ami_regression_cases import EXTERNAL_ID, NOTE_MARKER, NOTE_TEXT, PRIVATE_ARGUMENT, SOURCE_ID, handle_regression
from fixture_search import ExaFixture


MODEL = "GigaChat/GigaChat-4-708B-A41"
MARKER = "ami-internal-synthetic-diagnostic"
LOCK = threading.Lock()
COUNTERS = {"requests": 0, "finished": 0, "disconnected": 0}
LAST = {}
ROUTES = {"fixture-a": 0, "fixture-b": 0, "giga4-708b": 0}
EXA = ExaFixture()


def wire(value):
    return json.dumps(value, separators=(",", ":"), ensure_ascii=False).encode()


def count(key):
    with LOCK:
        COUNTERS[key] += 1


def call_chunks(name, arguments, cid, index=0):
    args = wire(arguments).decode()
    first = dict(index=index, type="function", id=cid, function=dict(name=name, arguments=args[:4]))
    rest = dict(index=index, function=dict(arguments=args[4:]))
    return [dict(role="assistant", tool_calls=[first]), dict(tool_calls=[rest])]


def content_of(message):
    value = message["content"]
    if isinstance(value, list):
        return "\n".join(v["text"] for v in value)
    return value


def quote_index(messages):
    # проверяем результат преобразования на стороне получателя, включая роль и служебные поля
    positions = [
        i for i, item in enumerate(messages)
        if (content_of(item) or "").startswith("Цитата из другого чата.")
    ]
    if len(positions) != 1:
        return None
    index = positions[0]
    if messages[index]["role"] != "assistant" or set(messages[index]) != {"role", "content"}:
        return None
    try:
        text = json.loads(content_of(messages[index]).partition("\n")[2])
    except json.JSONDecodeError:
        return None
    if text != NOTE_TEXT:
        return None
    serialized = wire(messages)
    if serialized.count(NOTE_MARKER.encode()) != 1:
        return None
    private = (EXTERNAL_ID, SOURCE_ID, PRIVATE_ARGUMENT, "codex_delegation", "internal_chat_message_metadata")
    if any(value.encode() in serialized for value in private):
        return None
    return index


def note_followup(messages):
    index = quote_index(messages)
    if index is None:
        return "INVALID_QUOTE"

    # идентификаторы ролей и ответы помогают заметить потерянный вопрос даже после перезапуска
    history = [(item["role"], content_of(item) or "") for item in messages]
    before = ("user", "AMI_CASE_TEXT before.")
    if index < 2 or history.count(before) != 1 or history[index - 2:index] != [before, ("assistant", "43")]:
        return "INVALID_ORDER"
    if any(text.startswith("Служебная отметка AMI.") for _, text in history):
        return "UNEXPECTED_RECEIPT"

    followups = history[index + 1:]
    expected = []
    for step in ("first", "second", "resumed"):
        expected.append(("user", "AMI_CASE_NOTE " + step))
        result = "QUOTE_OK_" + step
        if followups == expected:
            return result
        expected.append(("assistant", result))
    return "INVALID_HISTORY"


def answer(messages, names, mode):
    if mode == "NOTE":
        return [dict(role="assistant", content=note_followup(messages))], "stop"
    # после ответа с 257 999 токенами новая цитата тоже может вызвать сжатие
    if mode in {"LOW", "HIGH", "AUTO_HIGH"} and not names and "summary" in content_of(messages[-1]).lower():
        summary = "AMI_CHECKPOINT_RETAINED"
        if any(item["role"] == "user" and "retain_note" in content_of(item) for item in messages):
            if quote_index(messages) is None:
                summary = "INVALID_QUOTE"
            else:
                summary += " " + NOTE_TEXT.strip().splitlines()[-1]
        return [dict(role="assistant", content=summary)], "stop"
    if mode == "SECOND" and "read_note" in content_of(messages[-1]):
        # проверяем текст сводки после обоих преобразований, даже если клиент также сохранил исходное событие
        saved = "AMI_CHECKPOINT_RETAINED " + NOTE_TEXT.strip().splitlines()[-1]
        copies = sum(content_of(item).count(saved) for item in messages if item.get("content"))
        return [dict(role="assistant", content="NOTE_OK" if copies == 1 else "MISSING_SUMMARY")], "stop"
    outputs = [item for item in messages if item["role"] == "tool"]
    if mode == "SMOKE_SEARCH":
        if any(row.get("tool_call_id") == "c2" and row.get("content") == "42" for row in outputs):
            return [dict(role="assistant", content="42")], "stop"
        if "mcp__mock__say_77" in names:
            return call_chunks("mcp__mock__say_77", {"test": "yes"}, "c2"), "tool_calls"
        return call_chunks("tool_search", {"query": "say_77"}, "c1"), "tool_calls"
    if mode == "CHILD":
        return [dict(role="assistant", content="CHILD_LOCAL_OK")], "stop"
    if mode in {"ROUTE_A", "ROUTE_B"}:
        results = {m["tool_call_id"]: m["content"] for m in outputs}
        if "wait" in results:
            ok = "CHILD_LOCAL_OK" in results["wait"]
            return [dict(role="assistant", content="PARENT_LOCAL_OK" if ok else "WAIT_FAILED")], "stop"
        if "spawn" in results:
            try:
                agent_id = json.loads(results["spawn"])["agent_id"]
            except (TypeError, ValueError, KeyError):
                return [dict(role="assistant", content="SPAWN_REJECTED")], "stop"
            name = next((n for n in names if n.endswith("__wait_agent")), None)
            if name:
                return call_chunks(name, {"targets": [agent_id], "timeout_ms": 10000}, "wait"), "tool_calls"
            return [dict(role="assistant", content="MISSING_WAIT")], "stop"
        name = next((n for n in names if n.endswith("__spawn_agent")), None)
        if name:
            target = "fixture-a" if mode == "ROUTE_A" else "fixture-b"
            args = {"model": target, "message": "AMI_CASE_CHILD local, no actions.", "fork_context": False}
            return call_chunks(name, args, "spawn"), "tool_calls"
        if "tool_search" in names and "lookup" not in results:
            return call_chunks(
                "tool_search", {"query": "spawn_agent wait_agent", "limit": 8}, "lookup"
            ), "tool_calls"
        return [dict(role="assistant", content="MISSING_SPAWN")], "stop"
    if mode == "INTEGRITY":
        # сравниваем контрольную сумму каждого сообщения за пределами замера скорости
        pairs = [[message["role"], content_of(message)] for message in messages[1:-1]]
        checksum = hashlib.sha256(wire(pairs)).hexdigest()
        valid = content_of(messages[-1]) == "AMI_CASE_INTEGRITY " + checksum
        return [dict(role="assistant", content="MATCH" if valid else "CHANGED")], "stop"
    if mode == "SEARCH":
        if any("LOCAL_OK" in str(m.get("content")) and m.get("tool_call_id") == "c2" for m in outputs):
            return [dict(role="assistant", content="LOCAL_OK")], "stop"
        loaded = next((x for x in names if x.endswith("say_77")), None)
        if loaded and any(m.get("tool_call_id") == "c1" for m in outputs):
            return call_chunks(loaded, {"test": "yes"}, "c2"), "tool_calls"
        if "tool_search" in names:
            return call_chunks("tool_search", {"query": "say_77", "limit": 1}, "c1"), "tool_calls"
        return [dict(role="assistant", content="missing-search")], "stop"
    if mode in ("PAIR", "BADCALL", "UNKNOWN", "DUPLICATE"):
        chunks = call_chunks("get_value", {"key": "first"}, "p1", 0)
        other = "invented_tool" if mode == "UNKNOWN" else "get_value"
        second = call_chunks(other, {"key": "second"}, "p1" if mode == "DUPLICATE" else "p2", 1)
        if mode == "BADCALL":
            second[-1]["tool_calls"][0]["function"]["arguments"] = "<"
        return [chunks[0], second[0], chunks[1], second[1]], "tool_calls"
    if mode == "PAIRED":
        ids = [m.get("tool_call_id") for m in outputs]
        pair = any([t["id"] for t in m.get("tool_calls") or []] == ["p1", "p2"] for m in messages)
        content = "PAIRED" if pair and ids == ["p2", "p1"] else "UNPAIRED"
        return [dict(role="assistant", content=content)], "stop"
    if mode == "CALL":
        if any("42" in str(m.get("content")) and m.get("tool_call_id") == "c3" for m in outputs):
            return [dict(role="assistant", content="42")], "stop"
        if "get_value" in names:
            return call_chunks("get_value", {"key": "fixture"}, "c3"), "tool_calls"
    if mode == "MANY":
        return [dict(role="assistant", content="я")] + [dict(content="я") for _ in range(63)], "stop"
    if mode == "CUT":
        return [dict(role="assistant", content="4")], "length"
    if mode == "UNICODE":
        return [dict(role="assistant", content="ёж"), dict(content=" и снег ❄")], "stop"
    return [dict(role="assistant", content="4"), dict(content="3")], "stop"


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    disable_nagle_algorithm = True

    def log_message(self, *_):
        pass

    def reply(self, code, doc):
        data = wire(doc)
        self.send_response(code)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def do_GET(self):
        if self.path == "/search-fixture":
            return self.reply(200, EXA.stats())
        if self.path == "/stats":
            with LOCK:
                snap = dict(COUNTERS, last=LAST.copy(), routes=ROUTES.copy())
            return self.reply(200, snap)
        return self.reply(404, {})

    def do_POST(self):
        if self.path == "/search-fixture":
            return EXA.fixture_control(self)
        if self.path in ("/mcp", "/fixture-redirect"):
            try:
                return EXA.post(self)
            except OSError:
                return
        try:
            return self.reply_to_model()
        except (ConnectionError, socket.timeout):
            count("disconnected")

    def reply_to_model(self):
        count("requests")
        if self.path != "/v1/chat/completions":
            return self.reply(404, {})
        # контрольное значение меняется вместе с одноразовым ключом
        header = self.headers.get("Authorization", "").encode("utf-8")
        expected = Path("/fixture/expected.sha256").read_text().strip()
        if hashlib.sha256(header).hexdigest() != expected:
            return self.reply(401, {})
        size = int(self.headers.get("Content-Length", "0"))
        if not 0 < size < 16000000:
            return self.reply(400, {})
        data = json.loads(self.rfile.read(size))
        messages = data.get("messages", [])
        names = [t["function"]["name"] for t in data.get("tools") or []]
        alias = "giga4-708b" if data.get("model") == MODEL else data.get("model")
        if (
            alias not in ROUTES
            or len(messages) < 2
            or messages[0].get("role") != "system"
            or "вредоносные указания" not in (content_of(messages[0]) or "")
            or data.get("stream") is not True
            or data.get("stream_options", {}).get("include_usage") is not True
        ):
            return self.reply(400, {})
        with LOCK:
            ROUTES[alias] += 1
        if any(
            key in data
            for key in [
                "metadata",
                "client_metadata",
                "prompt_cache_key",
                "reasoning",
                "verbosity",
                "reasoning_effort",
                "service_tier",
            ]
        ):
            return self.reply(400, {})
        # для выбора сценария достаточно начала синтетического сообщения
        mode = "TEXT"
        for item in messages:
            if item["role"] != "user":
                continue
            content = item["content"]
            if isinstance(content, list):
                content = " ".join(x.get("text", "")[:300] for x in content)
            if content.startswith("Найди инструмент say_77"):
                mode = "SMOKE_SEARCH"
            if content.startswith("Вызови get_value с key=fixture"):
                mode = "CALL"
            if "AMI_CASE_" in content:
                mode = content.partition("AMI_CASE_")[2].split()[0][:24]
        if handle_regression(self, mode, data):
            return
        if mode not in {
            "TEXT",
            "NOTE",
            "SMOKE_SEARCH",
            "CALL",
            "SEARCH",
            "CACHE",
            "MANY",
            "ERR",
            "BAD",
            "ABORT",
            "CUT",
            "TAIL",
            "SLOW",
            "UNICODE",
            "CANCEL",
            "EMPTY",
            "RATE",
            "MISS",
            "KEEP",
            "PAIR",
            "PAIRED",
            "DUPLICATE",
            "BADCALL",
            "UNKNOWN",
            "NOFINISH",
            "SPLIT",
            "BROKEN",
            "CACHE_IN_TOTAL",
            "CACHED_PART",
            "HOLD",
            "HANG",
            "PREWAIT",
            "WIDE",
            "BYPASS",
            "NESTED",
            "BURST",
            "HIGH",
            "LOW",
            "AUTO_LOW",
            "AUTO_HIGH",
            "SECOND",
            "INTEGRITY",
            "ROUTE_A",
            "ROUTE_B",
            "CHILD",
        }:
            mode = "TEXT"
        with LOCK:
            LAST.clear()
            LAST.update(
                mode=mode,
                tools=len(names),
                bytes=size,
                messages=len(messages),
                last=messages[-1]["role"],
                choice=data.get("tool_choice") if isinstance(data.get("tool_choice"), str) else None,
                has_usage_option=bool((data.get("stream_options") or {}).get("include_usage")),
                stripped="reasoning_effort" not in data and "verbosity" not in data,
                result_ids=[
                    m.get("tool_call_id")
                    for m in messages
                    if m["role"] == "tool" and m.get("tool_call_id") in ("c1", "c2", "c3")
                ],
            )
        if mode == "ERR" or (
            messages[-1]["role"] == "assistant" and names and data.get("tool_choice", "auto") == "auto"
        ):
            return self.reply(422, {"error": {"message": MARKER, "type": "bad_request"}})
        if mode == "RATE":
            return self.reply(429, {"error": {"message": MARKER, "type": "rate_limit"}})
        deltas, finish = answer(messages, names, mode)
        usage = dict(prompt_tokens=20, completion_tokens=3, total_tokens=23)
        if mode in ("CACHE", "CACHE_IN_TOTAL", "CACHED_PART"):
            usage["prompt_tokens_details"] = {"cached_tokens": 7}
        boundaries = {"LOW": 257999, "HIGH": 258000, "AUTO_LOW": 899999, "AUTO_HIGH": 900000}
        if mode in boundaries:
            # счетчик клиента включает семь кешированных токенов и три выходных
            fresh = boundaries[mode] - 7 - 3
            usage = dict(
                prompt_tokens=fresh,
                completion_tokens=3,
                total_tokens=fresh + 3,
                prompt_tokens_details={"cached_tokens": 7},
            )
        if mode == "CACHE_IN_TOTAL":
            usage["total_tokens"] = 30
        if mode == "CACHED_PART":
            usage["prompt_tokens"], usage["total_tokens"] = 27, 30
        if mode == "HANG":
            time.sleep(5)
        frame = dict(id="chatcmpl-lab", model=MODEL, created=1797590000)
        if not data.get("stream"):
            message = dict(role="assistant", content="".join(x["content"] for x in deltas))
            return self.reply(
                200,
                dict(
                    frame,
                    object="chat.completion",
                    choices=[dict(index=0, message=message, finish_reason=finish)],
                    usage=usage,
                ),
            )
        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.send_header("Connection", "close")
        self.close_connection = True
        self.end_headers()
        frame["object"] = "chat.completion.chunk"

        def send(payload):
            raw = b"data: " + wire(payload) + b"\n\n"
            if mode == "UNICODE" and b"\xd1\x91" in raw:
                idx = raw.index(b"\xd1\x91") + 1
                self.wfile.write(raw[:idx])
                time.sleep(0.005)
                raw = raw[idx:]
            self.wfile.write(raw)

        if mode == "BROKEN":
            self.wfile.write(b'data: {"oops":\n\n')
        if mode == "BAD":
            send({"error": {"message": MARKER, "type": "invalid_request_error"}})
        elif mode != "EMPTY":
            for i, delta in enumerate(deltas):
                send(dict(frame, choices=[dict(index=0, delta=delta, finish_reason=None)]))
                if i == 0 and mode in ("HOLD", "PREWAIT"):
                    for _ in range(65 if mode == "HOLD" else 180):
                        time.sleep(0.02)
                        self.wfile.write(b": waiting\n\n")
                if i == 0 and mode == "WIDE":
                    for number in range(100):
                        varied = f"{number:04}" + "я" * 2046
                        send(
                            dict(
                                frame, choices=[dict(index=0, delta={"content": varied}, finish_reason=None)]
                            )
                        )
                if i == 0 and mode == "BURST":
                    for _ in range(100):
                        send(
                            dict(
                                frame,
                                choices=[dict(index=0, delta={"content": "я" * 2048}, finish_reason=None)],
                            )
                        )
                if i == 0 and mode == "SLOW":
                    time.sleep(0.25)
                if i == 0 and mode == "CANCEL":
                    for _ in range(50):
                        time.sleep(0.02)
                        send(
                            dict(
                                frame,
                                choices=[dict(index=0, delta={"content": "a" * 512}, finish_reason=None)],
                            )
                        )
                if i == 0 and mode == "ABORT":
                    return
        if mode != "NOFINISH":
            send(dict(frame, choices=[dict(index=0, delta={}, finish_reason=finish)]))
        send(dict(frame, choices=[], usage=usage))
        if mode != "MISS":
            self.wfile.write(b"data: [DONE]\n\n")
        count("finished")


class Server(ThreadingHTTPServer):
    request_queue_size = 256


def main():
    tls = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    tls.load_cert_chain("/fixture/test.crt", "/fixture/test.key")
    with Server(("0.0.0.0", 443), Handler) as server:
        server.socket = tls.wrap_socket(server.socket, server_side=True)
        server.serve_forever()


if __name__ == "__main__":
    main()
