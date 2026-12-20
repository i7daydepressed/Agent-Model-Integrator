"""Локальная HTTPS-заглушка Exa, записывающая только результаты сравнений."""

import json
import select
import socket
import threading
import time


QUERY = "Синтетическая проверка одной общедоступной страницы"
SOURCE_URL = "https://example.invalid/ami-search-fixture"
SECOND_URL = "https://example.invalid/another-fixture-card"
LONG_EXCERPT = "Synthetic excerpt. 🧭 " + "0123456789" * 410
UPSTREAM_MARKER = "AMI_FIXTURE_EXA_INTERNAL_DETAIL"
PROTOCOL = "2025-06-18"
SESSION = "exa-fixture-session"
OBJECTIVE = "Return the most relevant public page and the passage answering this query."
INITIALIZE = {"protocolVersion": PROTOCOL, "capabilities": {}, "clientInfo": {"name": "ami", "version": "0.1.5"}}
CASES = {
    "json", "sse", "quota", "redirect", "wrong_id", "bad_json", "bad_media", "bad_url", "two_cards",
    "disconnect", "hold_initialize", "hold_call", "cancel_initialize", "long_excerpt",
}
ALLOWED_HEADERS = {"host", "accept", "connection", "content-length", "content-type",
                   "mcp-protocol-version", "mcp-session-id"}
CALL = {"name": "web_search_exa", "arguments": {"query": QUERY, "objective": OBJECTIVE, "numResults": 1}}


class ExaFixture:
    def __init__(self):
        self.lock = threading.Lock()
        self.reset("json")

    def reset(self, case):
        with self.lock:
            previous = getattr(self, "gate", None)
            if previous:
                previous.set()
            self.case = case
            self.gate = threading.Event()
            self.counts = dict(initialize=0, notify=0, call=0, rejected=0, redirects=0, cancelled=0)

    def stats(self):
        with self.lock:
            return self.counts.copy()

    def fixture_control(self, handler):
        try:
            length = int(handler.headers.get("Content-Length", "0"))
            if not 0 < length <= 128:
                return handler.reply(400, {})
            command = json.loads(handler.rfile.read(length))
            if command == {"release": True}:
                with self.lock:
                    self.gate.set()
            elif isinstance(command, dict) and command.keys() == {"case"} and command["case"] in CASES:
                self.reset(command["case"])
            else:
                return handler.reply(400, {})
            return handler.reply(200, {})
        except (TypeError, ValueError):
            return handler.reply(400, {})

    def post(self, handler):
        try:
            expected = self.read_request(handler)
            if expected == "redirects":
                return self.reply(handler, 200, b"{}")
            method, identifier = expected
        except (TypeError, ValueError):
            with self.lock:
                self.counts["rejected"] += 1
            return self.reply(handler, 400, b"{}")

        with self.lock:
            self.counts[method] += 1
            case, gate = self.case, self.gate
        if method == "initialize":
            if case == "hold_initialize":
                gate.wait(22)
            if case == "cancel_initialize":
                self.wait_for_disconnect(handler, gate)
                return
            result = {"protocolVersion": PROTOCOL, "capabilities": {"tools": {}},
                      "serverInfo": {"name": "exa-fixture", "version": "1"}}
            return self.reply(handler, 200, self.rpc(identifier, result), headers={"Mcp-Session-Id": SESSION})
        if method == "notify":
            return self.reply(handler, 202, b"")
        if case == "hold_call":
            gate.wait(22)
        if case == "disconnect":
            handler.close_connection = True
            handler.connection.shutdown(socket.SHUT_RDWR)
            return
        if case == "quota":
            return self.reply(handler, 429, json.dumps({"message": UPSTREAM_MARKER}).encode())
        if case == "redirect":
            return self.reply(handler, 307, b"", headers={"Location": "https://mcp.exa.ai/fixture-redirect"})
        if case == "bad_json":
            return self.reply(handler, 200, b"{" + UPSTREAM_MARKER.encode())
        if case == "bad_media":
            return self.reply(handler, 200, UPSTREAM_MARKER.encode(), content_type="text/plain")

        url = "http://example.invalid/not-https" if case == "bad_url" else SOURCE_URL
        excerpt = LONG_EXCERPT if case in ("long_excerpt", "sse") else "Synthetic excerpt."
        text = f"Title: Synthetic source\nURL: {url}\nPublished: 2026-01-01\nAuthor: Fixture\nHighlights:\n{excerpt}"
        if case == "two_cards":
            text += f"\n\nTitle: Second source\nURL: {SECOND_URL}\nHighlights:\nSecond synthetic excerpt."
        result = {"content": [{"type": "text", "text": text}]}
        data = self.rpc(99 if case == "wrong_id" else identifier, result)
        if case == "sse":
            data = b'event: message\ndata: {"jsonrpc":"2.0","method":"notifications/progress"}\n\n' + b"event: message\ndata: " + data + b"\n\n"
            return self.reply(handler, 200, data, content_type="text/event-stream")
        return self.reply(handler, 200, data)

    def read_request(self, handler):
        length = int(handler.headers.get("Content-Length", "0"))
        if handler.path == "/fixture-redirect":
            if 0 < length <= 4096:
                handler.rfile.read(length)
            with self.lock:
                self.counts["redirects"] += 1
            return "redirects"
        keys = {key.lower() for key in handler.headers}
        if (handler.path != "/mcp" or handler.headers.get("Host") != "mcp.exa.ai" or
                not keys <= ALLOWED_HEADERS or not 0 < length <= 4096 or
                handler.headers.get_content_type() != "application/json" or
                {item.strip() for item in handler.headers.get("Accept", "").split(",")} !=
                {"application/json", "text/event-stream"}):
            raise ValueError("outbound request shape")
        data = json.loads(handler.rfile.read(length))
        version = handler.headers.get("MCP-Protocol-Version")
        session = handler.headers.get("Mcp-Session-Id")
        if version is None and session is None and data == self.request("initialize", INITIALIZE, 1):
            return "initialize", 1
        if version == PROTOCOL and session == SESSION:
            if data == self.request("notifications/initialized", {}, None):
                return "notify", None
            if data == self.request("tools/call", CALL, 2):
                return "call", 2
        raise ValueError("outbound JSON-RPC shape")

    def wait_for_disconnect(self, handler, gate):
        expires = time.monotonic() + 8
        try:
            while not gate.is_set() and time.monotonic() < expires:
                if select.select([handler.connection], [], [], 0.1)[0] and not handler.connection.recv(1):
                    with self.lock:
                        self.counts["cancelled"] += 1
                    break
        except (ConnectionError, OSError):
            with self.lock:
                self.counts["cancelled"] += 1
        handler.close_connection = True

    @staticmethod
    def request(method, parameters, identifier):
        message = {"jsonrpc": "2.0", "method": method, "params": parameters}
        if identifier is not None:
            message["id"] = identifier
        return message

    @staticmethod
    def rpc(identifier, result):
        return json.dumps({"jsonrpc": "2.0", "id": identifier, "result": result}).encode()

    @staticmethod
    def reply(handler, code, body, *, content_type="application/json", headers=None):
        handler.send_response(code)
        handler.send_header("Content-Type", content_type)
        handler.send_header("Content-Length", str(len(body)))
        for key, value in (headers or {}).items():
            handler.send_header(key, value)
        handler.end_headers()
        handler.wfile.write(body)
