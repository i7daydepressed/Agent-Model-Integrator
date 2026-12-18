"""Local checks for the Compose entrypoint and the private Codex configuration."""
import contextlib
import http.client
import io
import json
import os
import tempfile
import threading
import unittest
from concurrent.futures import Future
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from unittest.mock import patch

import container_runtime as runtime
from gigabridge import ALIAS, HOST, handler_for

try:
    import tomllib
except ImportError:  # The optional host launcher also supports Python 3.10.
    tomllib = None


class ConfigurationTests(unittest.TestCase):
    def test_port_and_key(self):
        with patch.dict(os.environ, {}, clear=True):
            self.assertEqual(runtime.public_port(), 4080)
            for value in ("0", "80", "65536", "no"):
                os.environ["GIGABRIDGE_PORT"] = value
                with self.assertRaises(ValueError):
                    runtime.public_port()
            os.environ["GIGABRIDGE_PORT"] = "4000"
            self.assertEqual(runtime.public_port(), 4000)
        with tempfile.TemporaryDirectory() as tmp:
            key = Path(tmp) / "test-secret"
            with self.assertRaisesRegex(ValueError, "CLOUD_RU_API_KEY"):
                runtime.cloud_key(key)
            for contents in ("", "  ", "fixture bad", "fixture\nextra", "fixture\x00"):
                key.write_text(contents)
                with self.assertRaises(ValueError) as error:
                    runtime.cloud_key(key)
                self.assertNotIn("fixture", str(error.exception))
            key.write_text("fixture\n")
            self.assertEqual(runtime.cloud_key(key), "fixture")

    @unittest.skipUnless(tomllib, "TOML checks need Python 3.11+")
    def test_only_standalone_cli_profile_has_the_marker(self):
        base = "http://127.0.0.1:4080/fixture/v1"
        for mode in ({}, {"default": True}, {"cli": True}):
            with self.subTest(mode=mode):
                raw = runtime.codex_config(base, **mode)
                self.assertNotIn("CLOUD_RU_API_KEY", raw)
                data = tomllib.loads(raw)
                provider = data.pop("model_providers")[runtime.PROVIDER]
                self.assertEqual(provider["model_catalog_url"], base + "/models")
                self.assertEqual(provider["base_url"], base)
                self.assertEqual(provider["wire_api"], "responses")
                self.assertEqual("experimental_bearer_token" in provider, "cli" in mode)
                self.assertEqual(data, {"model": ALIAS, "model_provider": runtime.PROVIDER,
                                        "model_reasoning_effort": "none"} if mode else {})
        with self.assertRaises(ValueError):
            runtime.codex_config(base, cli=True, default=True)


class FakeAdapter(BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def do_GET(self):
        allowed = self.path == "/v1/models" and self.headers.get("Authorization") == "Bearer local"
        self.send_response(200 if allowed else 401)
        self.end_headers()
        self.wfile.write(json.dumps({"data": [{"id": self.server.alias}]}).encode())

    def do_POST(self):
        self.server.posts += 1
        self.send_response(422)
        self.end_headers()
        self.wfile.write(b'{"error":"private upstream details"}')


class RuntimeTests(unittest.TestCase):
    def test_health_and_errors(self):
        pending = Future()
        prefix = "/fixture/v1"
        cls = handler_for(prefix, pending, "local", False, sanitize_errors=True)
        with (ThreadingHTTPServer((HOST, 0), FakeAdapter) as upstream,
              ThreadingHTTPServer((HOST, 0), cls) as bridge,
              contextlib.redirect_stdout(io.StringIO()) as logs,
              contextlib.ExitStack() as running):
            upstream.alias = "wrong"
            upstream.posts = 0
            for server in (upstream, bridge):
                threading.Thread(target=server.serve_forever, args=(.05,), daemon=True).start()
                running.callback(server.shutdown)
            port = bridge.server_port
            self.assertFalse(runtime.healthy(port, prefix))
            pending.set_result(upstream.server_port)
            self.assertFalse(runtime.healthy(port, prefix))
            upstream.alias = ALIAS
            self.assertTrue(runtime.healthy(port, prefix))
            self.assertFalse(runtime.healthy(port, "/wrong"))

            def post(**fields):
                conn = http.client.HTTPConnection(HOST, port, timeout=2)
                try:
                    conn.request("POST", prefix + "/responses", json.dumps(dict(model=ALIAS, **fields)))
                    res = conn.getresponse()
                    return res.status, res.read()
                finally:
                    conn.close()

            for field in ("api_base", "api_key", "extra_body"):
                self.assertEqual(post(**{field: "fixture"})[0], 400)
            self.assertEqual(upstream.posts, 0)
            status, body = post(input="private request")
            self.assertEqual(status, 422)
            self.assertEqual(json.loads(body)["error"]["code"], "adapter_error")
            self.assertEqual(upstream.posts, 1)
            self.assertNotIn(b"private", body)
            self.assertNotIn("private", logs.getvalue())
