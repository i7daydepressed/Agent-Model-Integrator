import contextlib
import http.client
import io
import json
import os
import threading
import unittest
from concurrent.futures import Future, ThreadPoolExecutor, TimeoutError as FutureTimeout
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from unittest.mock import patch

from gigabridge import ALIAS, catalog, encode_json, handler_for, shape, tool_stats
from response_usage import normalize_usage, response_chunks


def split_usage(fresh=412, cached=312145, output=1682):
    return {"input_tokens": fresh, "input_tokens_details": {"cached_tokens": cached},
            "output_tokens": output, "total_tokens": fresh + output}


class ContextTests(unittest.TestCase):
    def test_compaction_is_independent_of_context_window(self):
        name = "GIGABRIDGE_AUTO_COMPACT_TOKEN_LIMIT"
        for value, expected in [(None, 258000), ("1", 1), ("200000", 200000), ("900000", 900000)]:
            env = {} if value is None else {name: value}
            with self.subTest(value=value), patch.dict(os.environ, env, clear=True):
                for model in catalog("old-client")["models"]:
                    self.assertEqual(model["auto_compact_token_limit"], expected)
                    self.assertEqual(model["context_window"], 1_000_000)
                    self.assertEqual(model["max_context_window"], 1_000_000)
                    self.assertEqual(model["effective_context_window_percent"], 95)

    def test_invalid_compaction_rejected_before_serving_without_echoing_value(self):
        name = "GIGABRIDGE_AUTO_COMPACT_TOKEN_LIMIT"
        for value in ("", "0", "-1", "900001", "258.0", "258_000", "private-value", "9" * 5000):
            with self.subTest(value=value[:16]), patch.dict(os.environ, {name: value}):
                with self.assertRaisesRegex(ValueError, name) as error:
                    handler_for("/test", 1, "unused", False)
                self.assertNotIn("private-value", str(error.exception))

    def test_catalog_is_available_while_responses_wait_for_adapter(self):
        waiting = threading.Event()
        class Starting(Future):
            def result(self, timeout=None):
                waiting.set()
                return super().result(timeout)

        class Local(BaseHTTPRequestHandler):
            def log_message(self, *_):
                pass
            def do_POST(self):
                self.rfile.read(int(self.headers["Content-Length"]))
                self.send_response(200)
                self.send_header("Content-Type", "application/json")
                self.end_headers()
                self.wfile.write(b'{"status":"completed"}')

        def request(method, path):
            client = http.client.HTTPConnection("127.0.0.1", bridge.server_port, timeout=5)
            try:
                body = encode_json({"model": ALIAS, "input": "fixture"}) if method == "POST" else None
                client.request(method, "/test/" + path, body)
                response = client.getresponse()
                return response.status, json.loads(response.read())
            finally:
                client.close()

        startup = Starting()
        with (ThreadingHTTPServer(("127.0.0.1", 0), Local) as backend,
              ThreadingHTTPServer(("127.0.0.1", 0), handler_for("/test", startup, "unused", False)) as bridge,
              ThreadPoolExecutor(max_workers=1) as pool, contextlib.redirect_stdout(io.StringIO())):
            for srv in (backend, bridge):
                threading.Thread(target=srv.serve_forever, daemon=True).start()
            try:
                pending = pool.submit(request, "POST", "responses")
                self.assertTrue(waiting.wait(3))
                self.assertEqual(request("GET", "models"), (200, catalog()))
                self.assertFalse(pending.done())
                startup.set_result(backend.server_port)
                self.assertEqual(pending.result(timeout=5), (200, {"status": "completed"}))
            finally:
                startup.cancel()
                bridge.shutdown()
                backend.shutdown()

    def test_adapter_failure_is_local_and_retryable(self):
        for cancelled in (False, True):
            backend = Future()
            if cancelled:
                backend.cancel()
            else:
                backend.set_exception(FutureTimeout())
            with (self.subTest(cancelled=cancelled),
                  ThreadingHTTPServer(("127.0.0.1", 0), handler_for("/test", backend, "unused", False)) as bridge):
                threading.Thread(target=bridge.handle_request, daemon=True).start()
                c = http.client.HTTPConnection("127.0.0.1", bridge.server_port, timeout=5)
                try:
                    c.request("POST", "/test/responses", encode_json({"model": ALIAS, "input":"fixture"}))
                    r = c.getresponse()
                    self.assertEqual(r.status, 503)
                    self.assertEqual(json.loads(r.read())["error"]["code"], "adapter_not_ready")
                finally:
                    c.close()

    def test_legacy_slug_is_provider_local_and_hidden(self):
        data = catalog("old-client")
        primary, legacy = data["models"]
        self.assertEqual([m["id"] for m in data["data"]], [ALIAS])
        self.assertEqual(legacy, dict(primary, slug="old-client", visibility="hide", priority=1))
        self.assertTrue(primary["supports_search_tool"])
        self.assertEqual(primary["context_window"] * primary["effective_context_window_percent"] // 100, 950000)
        self.assertEqual(primary["input_modalities"], ["text"])
        self.assertFalse(primary["support_verbosity"])
        self.assertEqual(catalog(ALIAS), catalog())
        with self.assertRaises(ValueError):
            handler_for("/local", 1, "unused", False, legacy_model="old-client")

    def test_namespaces_counted_without_names(self):
        tool = {"type": "function", "name": "PRIVATE", "description": "заглушка"}
        body = {"tools": [{"type": "namespace", "tools": [tool] * 630},
                          {"type": "tool_search", "execution": "client"}],
                "instructions": "я", "input": [{"type": "tool_search_output", "tools": [tool]}]}
        diag = shape(body)
        self.assertEqual(diag["tool_count"], 2)
        self.assertEqual(diag["tool_definitions"], 631)
        self.assertEqual(diag["tools_bytes"], len(encode_json(body["tools"])))
        self.assertEqual(diag["instructions_bytes"], 2)
        self.assertTrue(diag["client_tool_search"])
        self.assertEqual(diag["search_result_bytes"], len(encode_json([tool])))
        self.assertNotIn("PRIVATE", json.dumps(diag))

    def test_repeated_namespace_text_is_budgeted_before_conversion(self):
        group = {"type": "namespace", "name": "abc", "description": "я" * 2048,
                 "tools": [{"type": "function", "name": f"f{i}"} for i in range(630)]}
        stats = tool_stats({"tools": [group]})
        self.assertLess(stats["tools_bytes"], 256 * 1024)
        self.assertEqual(stats["estimated_inline_bytes"], stats["tools_bytes"] + 629 * (4096 + 3))
        self.assertGreater(stats["estimated_inline_bytes"], 2_500_000)

    def test_split_input_uses_whole_cached_prefix(self):
        for fresh, cached, generated in [(412, 312145, 1682), (217154, 114688, 453), (0, 50, 12)]:
            usage = split_usage(fresh, cached, generated)
            adjusted = normalize_usage(usage)
            self.assertEqual(adjusted["input_tokens"], fresh + cached)
            self.assertEqual(adjusted["input_tokens_details"], usage["input_tokens_details"])
            self.assertEqual(adjusted["total_tokens"], fresh + cached + generated)
            self.assertEqual(usage["input_tokens"], fresh)

    def test_missing_invalid_or_inconsistent_usage_passes_through(self):
        for raw in [None, {}, split_usage(50, 0), split_usage(20, -5), split_usage(50, True),
                    dict(split_usage(), total_tokens=314239), dict(split_usage(), input_tokens_details=None),
                    dict(split_usage(), input_tokens="5"), split_usage(1, 2**63 - 1)]:
            self.assertIs(normalize_usage(raw), raw)

    def test_only_terminal_event_changes(self):
        head = b'event: delta\r\ndata: {"type":"response.output_text.delta","delta":"cached_tokens"}\r\n\r\n'
        obj = {"type": "response.completed", "response": {"usage": split_usage(), "output": ["тест"]}}
        end = b"\r\n\r\ndata: [DONE]\r\n\r\n"
        stream = head + b"data: " + encode_json(obj) + end
        def read(raw, normalize=True, limit=4096):
            return b"".join(response_chunks(io.BytesIO(raw), True, False, normalize, limit))
        result = read(stream)
        self.assertTrue(result.startswith(head) and result.endswith(end))
        parsed = json.loads(result[len(head)+6:-len(end)])
        obj["response"]["usage"]["input_tokens"] = 312557
        obj["response"]["usage"]["total_tokens"] = 314239
        self.assertEqual(parsed, obj)
        self.assertEqual(read(stream, False), stream)
        self.assertEqual(read(stream, limit=12), stream)
        broken = b'data: {"cached_tokens":\n\n'
        self.assertEqual(read(broken + stream), broken + result)

    def test_non_streaming_json_and_raw_mode(self):
        raw = encode_json({"usage": split_usage(123, 162, 37)})
        for enabled, expected in [(True, 285), (False, 123)]:
            data = b"".join(response_chunks(io.BytesIO(raw), False, True, enabled, 2000))
            self.assertEqual(json.loads(data)["usage"]["input_tokens"], expected)

    def test_large_catalog_stops_locally_and_history_is_preserved(self):
        seen = []
        class Local(BaseHTTPRequestHandler):
            def log_message(self, *_):
                pass
            def do_POST(self):
                seen.append(json.loads(self.rfile.read(int(self.headers["Content-Length"]))))
                self.send_response(200)
                self.send_header("Content-Type", "application/json")
                self.end_headers()
                self.wfile.write(encode_json({"usage": split_usage(123, 162, 37)}))

        small = {"model": "old", "tools": [{"type": "tool_search", "execution": "client"}],
                 "input": [{"type": "tool_search_output", "call_id": "test",
                            "tools": [{"type": "function", "name": "fixture"}]}]}
        large = dict(small, model=ALIAS, tools=[{"type": "namespace", "tools": [
            {"type": "function", "name": "PRIVATE", "description": "x" * 512}] * 630}])
        limit = tool_stats(small)["tools_bytes"]
        with (ThreadingHTTPServer(("127.0.0.1", 0), Local) as backend,
              ThreadingHTTPServer(("127.0.0.1", 0), handler_for(
                  "/test", backend.server_port, "unused", True, True, "old", limit)) as bridge,
              contextlib.redirect_stdout(io.StringIO()) as logs):
            for srv in (backend, bridge):
                threading.Thread(target=srv.serve_forever, daemon=True).start()
            try:
                auxiliary = {"model": "PRIVATE-unknown", "input": "PRIVATE" * 110000}
                for body, code in [(auxiliary, 400), (large, 400), (small, 200)]:
                    c = http.client.HTTPConnection("127.0.0.1", bridge.server_port, timeout=5)
                    try:
                        c.request("POST", "/test/responses", encode_json(body))
                        res = c.getresponse()
                        self.assertEqual(res.status, code)
                        reply = json.loads(res.read())
                        if code == 400:
                            expected = "unsupported_model" if body is auxiliary else "inline_tools_limit"
                            self.assertEqual(reply["error"]["code"], expected)
                            self.assertNotIn("PRIVATE", json.dumps(reply))
                            self.assertFalse(seen)
                        else:
                            self.assertEqual(reply["usage"]["input_tokens"], 285)
                    finally:
                        c.close()
                self.assertEqual(seen, [dict(small, model=ALIAS)])
                self.assertNotIn("PRIVATE", logs.getvalue())
                events = [json.loads(line) for line in logs.getvalue().splitlines()]
                self.assertEqual([e["client_model"] for e in events if "shape" in e], ["primary", "legacy"])
            finally:
                bridge.shutdown()
                backend.shutdown()
