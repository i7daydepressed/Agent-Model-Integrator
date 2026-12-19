"""Local tests for the relay and fixture subprocess. Never launches Codex."""

from contextlib import contextmanager, nullcontext
from email.message import Message
import http.client
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
from pathlib import Path
import subprocess
import tempfile
import threading
import tomllib
import unittest
from unittest.mock import Mock, patch

import ami_regression_cases as cases
import fixture_cloud

from probe_codex import (
    ALIAS,
    ALIASES,
    MCP_COUNT,
    ProbeFailure,
    TARGET_TOOL,
    WINDOW,
    RpcRejected,
    Target,
    catalog,
    config,
    external_message_thread,
    relay,
    saved_thread,
    route_snapshot,
    wire,
)


PREFIX = "/ami-" + "f" * 48 + "/v1"
DIAGNOSTIC = "LOCAL_DIAGNOSTIC_NOT_FOR_CLIENT"


class TestProviderHandler(BaseHTTPRequestHandler):
    def log_message(self, *args):
        return

    def reply(self, status, mime, payload):
        self.send_response(status)
        self.send_header("Content-Type", mime)
        self.send_header("Content-Length", str(len(payload)))
        self.send_header("X-Fixture-Diagnostic", DIAGNOSTIC)
        self.end_headers()
        self.wfile.write(payload)

    def observe(self):
        self.server.received.append(
            {
                "method": self.command,
                "path": self.path,
                "host": self.headers.get("Host"),
                "auth": self.headers.get("Authorization"),
            }
        )

    def do_GET(self):
        self.observe()
        if self.server.redirect:
            self.send_response(302)
            self.send_header("Location", f"http://127.0.0.1:{self.server.server_port}/redirect-trap")
            self.end_headers()
            return
        models = [
            {
                "slug": alias,
                "display_name": "GigaChat 4 708B",
                "default_reasoning_level": "none",
                "context_window": 1_000_000,
                "effective_context_window_percent": 95,
                "auto_compact_token_limit": 258_000,
                "supports_search_tool": True,
            }
            for alias in ALIASES
        ]
        self.reply(200, "application/json", wire({"models": models}))

    def do_POST(self):
        self.observe()
        self.rfile.read(int(self.headers["Content-Length"]))
        if self.server.reject:
            error = {"error": {"code": "inline_tools_limit", "message": DIAGNOSTIC}}
            self.reply(400, "application/json", wire(error))
            return
        item = {"type": "message", "content": [{"text": "LOCAL_OK"}]}
        result = [{"type": "response.output_item.done", "item": item}, {"type": "response.completed"}]
        self.reply(200, "text/event-stream", b"".join(b"data: " + wire(frame) + b"\n\n" for frame in result))


@contextmanager
def fixture():
    with ThreadingHTTPServer(("127.0.0.1", 0), TestProviderHandler) as provider:
        provider.received = []
        provider.redirect = provider.reject = False
        thread = threading.Thread(target=provider.serve_forever, daemon=True)
        thread.start()
        try:
            yield provider, Target.parse(f"http://127.0.0.1:{provider.server_port}{PREFIX}")
        finally:
            provider.shutdown()
            thread.join()


def send(server, method, path, payload=None, **headers):
    conn = http.client.HTTPConnection("127.0.0.1", server.server_port, timeout=5)
    try:
        conn.request(method, path, payload, headers)
        with conn.getresponse() as response:
            return response.status, dict(response.headers), response.read()
    finally:
        conn.close()


class ProbeTests(unittest.TestCase):
    def test_only_canonical_numeric_loopback_and_private_paths(self):
        good = [PREFIX, "/giga-" + "a" * 32 + "/v1", "/giga-" + "a" * 48 + "/v1"]
        for path in good:
            self.assertEqual(Target.parse("http://127.0.0.1:4080" + path).prefix, path)
        bad = [
            "http://localhost:4080" + PREFIX,
            "https://127.0.0.1:4080" + PREFIX,
            "http://127.1:4080" + PREFIX,
            "http://[::1]:4080" + PREFIX,
            "http://127.0.0.1@127.0.0.1:4080" + PREFIX,
            "http://127.0.0.1:4080/v1",
            "http://127.0.0.1:4080" + PREFIX + "?probe=1",
            "http://127.0.0.1:4080" + PREFIX + "#probe",
            " http://127.0.0.1:4080" + PREFIX,
            "http://127.0.0.1:4080" + PREFIX + "/../v1",
        ]
        for url in bad:
            with self.subTest(url=url), self.assertRaisesRegex(ProbeFailure, "^fixture_address_rejected$"):
                Target.parse(url)

    def test_valid_requests_forward_only_fixed_host_and_allowlisted_query(self):
        def fake_stats():
            return {"last": {"tools": 5, "bytes": 2048}}

        with fixture() as (provider, target), relay(target, stats=fake_stats) as server:
            self.assertEqual(set(catalog(target)), set(ALIASES))
            status, headers, _ = send(server, "GET", "/v1/models?client_version=0.1.0&discard=1")
            self.assertEqual(status, 200)
            self.assertNotIn("X-Fixture-Diagnostic", headers)
            request = {"model": ALIAS, "stream": True, "reasoning": {"effort": "none"}, "input": "test"}
            status, headers, body = send(
                server,
                "POST",
                "/v1/responses",
                wire(request),
                **{"Content-Type": "application/json", "Authorization": f"Bearer {server.token}"},
            )
            self.assertEqual(status, 200)
            self.assertIn(b"response.completed", body)
            row = server.snapshot()[0]
            self.assertEqual(row.steps, ("local_ok",))
            self.assertEqual(row.request_bytes, len(wire(request)))
            self.assertEqual((row.provider_tools, row.provider_request_bytes), (5, 2048))
            self.assertEqual(
                [entry["path"] for entry in provider.received],
                [PREFIX + "/models", PREFIX + "/models?client_version=0.1.0", PREFIX + "/responses"],
            )
            self.assertTrue(
                all(
                    entry["host"] == f"127.0.0.1:{provider.server_port}" and entry["auth"] is None
                    for entry in provider.received
                )
            )

    def test_rejects_proxy_paths_tunnels_origins_unapproved_models_and_no_token(self):
        with fixture() as (provider, target), relay(target) as server:
            self.assertEqual(send(server, "GET", "http://outside.invalid/v1/models")[0], 404)
            self.assertEqual(send(server, "CONNECT", "outside.invalid:443")[0], 501)
            self.assertEqual(send(server, "GET", "/v1/models", Origin="http://outside.invalid")[0], 404)
            body = wire({"model": ALIAS, "stream": True})
            self.assertEqual(send(server, "POST", "/v1/responses", body)[0], 403)
            wrong = wire({"model": "outside", "stream": True})
            response = send(
                server,
                "POST",
                "/v1/responses",
                wrong,
                **{"Content-Type": "application/json", "Authorization": f"Bearer {server.token}"},
            )
            self.assertEqual(response[0], 502)
            self.assertEqual(provider.received, [])

    def test_refuses_redirect_without_forwarding_location(self):
        with fixture() as (provider, target), relay(target) as server:
            provider.redirect = True
            status, headers, _ = send(server, "GET", "/v1/models")
            self.assertEqual(status, 502)
            self.assertNotIn("Location", headers)
            self.assertEqual(len(provider.received), 1)

    def test_fallback_and_sanitized_provider_errors(self):
        with fixture() as (provider, target), relay(target, missing_catalog=True) as server:
            self.assertEqual(send(server, "GET", "/v1/models")[0], 404)
            self.assertEqual(provider.received, [])
            provider.reject = True
            payload = wire({"model": ALIAS, "stream": True})
            status, headers, body = send(
                server,
                "POST",
                "/v1/responses",
                payload,
                **{"Content-Type": "application/json", "Authorization": f"Bearer {server.token}"},
            )
            self.assertEqual(status, 400)
            self.assertNotIn(DIAGNOSTIC.encode(), body)
            self.assertNotIn("X-Fixture-Diagnostic", headers)
            self.assertEqual(json.loads(body)["error"]["code"], "inline_tools_limit")

    def test_cli_profile_does_not_need_desktop(self):
        with fixture() as (_, target), relay(target) as server, tempfile.TemporaryDirectory() as temp:
            home = Path(temp)
            config(home, server, ALIAS, local_mcp=False, cli_only=True)
            common = tomllib.loads((home / "config.toml").read_text())
            profile = tomllib.loads((home / "ami.config.toml").read_text())
            self.assertNotIn("model_providers", common)
            table = profile["model_providers"]["gigachat-4-708b"]
            self.assertEqual(table["model_catalog_url"], table["base_url"] + "/models")
            self.assertEqual(table["experimental_bearer_token"], server.token)

    def test_generated_config_and_stdio_mcp(self):
        with (
            fixture() as (provider, target),
            relay(target) as server,
            tempfile.TemporaryDirectory(prefix="ami-mcp-unit-") as temp,
        ):
            home = Path(temp)
            env = config(home, server, ALIAS, local_mcp=True)
            conf = tomllib.loads((home / "config.toml").read_text())
            mcp = conf["mcp_servers"]["mock"]
            self.assertEqual(conf["model"], ALIAS)
            self.assertEqual(conf["approval_policy"], "never")
            self.assertNotIn("experimental_bearer_token", conf["model_providers"]["gigachat-4-708b"])
            cli_conf = tomllib.loads((home / "ami.config.toml").read_text())
            self.assertEqual(
                cli_conf["model_providers"]["gigachat-4-708b"]["experimental_bearer_token"], server.token
            )
            self.assertEqual(env.env["HOME"], str(home))
            self.assertEqual(env.env["CODEX_HOME"], str(home))
            self.assertNotIn("OPENAI_API_KEY", env.env)
            self.assertNotIn("SSH_AUTH_SOCK", env.env)
            self.assertEqual(str(Path(mcp["args"][-2]).parent), str(home))
            messages = [
                {"id": 1, "method": "initialize", "params": {"protocolVersion": "2024-11-05"}},
                {"id": 2, "method": "tools/list"},
                {
                    "id": 3,
                    "method": "tools/call",
                    "params": {"name": TARGET_TOOL, "arguments": {"test": "yes"}},
                },
                {"id": 4, "method": "tools/call", "params": {"name": "not_permitted", "arguments": {}}},
            ]
            raw = b"".join(wire(message) + b"\n" for message in messages)
            completed = subprocess.run(
                [mcp["command"], *mcp["args"]],
                cwd=env.cwd,
                env=env.env,
                input=raw,
                capture_output=True,
                check=True,
                timeout=8,
            )
            replies = [json.loads(line)["result"] for line in completed.stdout.splitlines()]
            self.assertEqual(len(replies[1]["tools"]), MCP_COUNT)
            self.assertEqual(replies[2]["content"][0]["text"], "LOCAL_OK")
            self.assertTrue(replies[3]["isError"])
            self.assertEqual(provider.received, [])

    def test_app_server_uses_private_path_without_cli_bearer(self):
        with (
            fixture() as (provider, target),
            relay(target, cli_token=False) as server,
            tempfile.TemporaryDirectory(prefix="ami-app-unit-") as temp,
        ):
            home = Path(temp)
            config(home, server, ALIAS, local_mcp=False)
            conf = tomllib.loads((home / "config.toml").read_text())
            self.assertNotIn("experimental_bearer_token", conf["model_providers"]["gigachat-4-708b"])
            self.assertFalse((home / "ami.config.toml").exists())
            self.assertNotEqual(server.prefix, "/v1")
            body = wire({"model": ALIAS, "stream": True})
            headers = {"Content-Type": "application/json"}
            self.assertEqual(send(server, "POST", "/v1/responses", body, **headers)[0], 403)
            self.assertEqual(send(server, "POST", server.prefix + "/responses", body, **headers)[0], 200)
            self.assertIsNone(provider.received[0]["auth"])

    def test_cli_server_uses_a_marker_only_inside_the_relay(self):
        with (
            fixture() as (provider, target),
            relay(target) as server,
            tempfile.TemporaryDirectory(prefix="ami-cli-server-") as temp,
        ):
            home = Path(temp)
            config(home, server, ALIAS, local_mcp=True, cli_server=True)
            conf = tomllib.loads((home / "config.toml").read_text())
            marker = conf["model_providers"]["gigachat-4-708b"]["experimental_bearer_token"]
            self.assertTrue(marker and marker == server.token)
            self.assertFalse((home / "ami.config.toml").exists())
            body = wire({"model": ALIAS, "stream": True})
            headers = {"Content-Type": "application/json"}
            self.assertEqual(send(server, "POST", "/v1/responses", body, **headers)[0], 403)
            headers["Authorization"] = "Bearer " + marker
            self.assertEqual(send(server, "POST", "/v1/responses", body, **headers)[0], 200)
            self.assertIsNone(provider.received[0]["auth"])

    def test_required_rpc_cannot_return_a_passing_result_when_missing(self):
        target = Target.parse("http://127.0.0.1:32100" + PREFIX)
        counters = {"requests": 0, "finished": 0, "disconnected": 0, "last": {}}
        for method, check in (("thread/inject_items", external_message_thread), ("thread/resume", saved_thread)):
            app = Mock()
            app.turn.return_value = ([(WINDOW, 23)], ["43"], [])
            app.call.side_effect = RpcRejected(method, -32601)
            with (
                self.subTest(method=method),
                patch("probe_codex.app_server", return_value=nullcontext(app)),
                patch("probe_codex.app_catalog"),
                patch("probe_codex.start_thread", return_value="fixture"),
                self.assertRaisesRegex(RpcRejected, f"rpc_{method}_code=-32601"),
            ):
                check("fixture", target, lambda: counters)
            self.assertEqual(app.call.call_args.args[0], method)

    def test_route_count_uses_aliases_from_fixture(self):
        self.assertEqual(
            route_snapshot(lambda: {"routes": {ALIAS: 6, "fixture-a": 4, "fixture-b": 1}}),
            {"fixture-a": 4, "fixture-b": 1},
        )
        with self.assertRaisesRegex(ProbeFailure, "^subagents_route_stats_shape$"):
            route_snapshot(lambda: {"routes": {"fixture-a": "4", "fixture-b": 1}})


class IncomingMessageTests(unittest.TestCase):
    def setUp(self):
        self.before = {"role": "user", "content": "AMI_CASE_TEXT before."}
        self.reply = {"role": "assistant", "content": "43"}
        self.quote = {"role": "assistant", "content": "Цитата из другого чата.\n" + json.dumps(cases.NOTE_TEXT)}
        self.first = {"role": "user", "content": "AMI_CASE_NOTE first"}

    def test_fixture_checks_the_quote_on_every_turn(self):
        history = [self.before, self.reply, self.quote, self.first]
        for step in ("first", "second", "resumed"):
            if step != "first":
                history.append({"role": "user", "content": "AMI_CASE_NOTE " + step})
            parts, finish = fixture_cloud.answer(history, [], "NOTE")
            self.assertEqual((parts[0]["content"], finish), ("QUOTE_OK_" + step, "stop"))
            history.append(parts[0])

    def test_fixture_refuses_missing_changed_reordered_or_repeated_quote(self):
        quote = self.quote
        for label, middle in {
            "missing": [],
            "duplicate": [quote, quote],
            "raw_user_copy": [quote, {"role": "user", "content": cases.NOTE_TEXT}],
            "raw_assistant_copy": [quote, {"role": "assistant", "content": cases.NOTE_TEXT}],
            "receipt": [quote, {"role": "user", "content": "Служебная отметка AMI. Получено."}],
            "before_answer": [quote, self.reply],
            "role": [dict(quote, role="user")],
            "extra_field": [dict(quote, create_time=1.25)],
            "system_role": [dict(quote, role="system")],
            "changed": [dict(quote, content="Цитата из другого чата.\n" + json.dumps("другая запись"))],
            "damaged": [dict(quote, content=quote["content"][:-1])],
            "metadata": [quote, {"role": "user", "content": cases.SOURCE_ID}],
        }.items():
            with self.subTest(label=label):
                start = [self.before] if label == "before_answer" else [self.before, self.reply]
                parts, _ = fixture_cloud.answer(start + middle + [self.first], [], "NOTE")
                self.assertFalse(parts[0]["content"].startswith("QUOTE_OK"))

    def test_note_may_trigger_a_summary_after_a_below_limit_reply(self):
        summary = {"role": "user", "content": "Write a summary"}
        for mode in ("LOW", "HIGH"):
            with self.subTest(mode=mode):
                initial = {"role": "user", "content": f"AMI_CASE_{mode} retain_note"}
                messages = [initial, self.reply, self.quote, summary]
                parts, _ = fixture_cloud.answer(messages, [], mode)
                saved = "AMI_CHECKPOINT_RETAINED " + cases.NOTE_TEXT.strip().splitlines()[-1]
                self.assertEqual(parts[0]["content"], saved)
                messages.remove(self.quote)
                parts, _ = fixture_cloud.answer(messages, [], mode)
                self.assertNotIn(saved, parts[0]["content"])

    def test_a_previous_answer_does_not_confirm_a_missing_question(self):
        history = [self.before, self.reply, self.quote, self.first]
        first_result = fixture_cloud.note_followup(history)
        self.assertNotEqual(first_result, "QUOTE_OK_second")
        history.extend([
            {"role": "assistant", "content": first_result},
            {"role": "user", "content": "AMI_CASE_NOTE resumed"},
        ])
        self.assertEqual(fixture_cloud.note_followup(history), "INVALID_HISTORY")

    def test_local_rejection_is_distinct_from_a_provider_error(self):
        headers = Message()
        headers["Content-Type"] = "application/json"
        error = {"message": "AMI. Формат запроса.", "code": "invalid_request"}
        cases._verify(400, headers, json.dumps({"error": error}), "invalid", True)
        for status, change in (
            (422, {"code": "provider_request"}),
            (400, {"code": "provider_request"}),
            (400, {"message": cases.NOTE_TEXT}),
            (400, {"message": cases.PRIVATE_ARGUMENT}),
        ):
            with self.subTest(status=status), self.assertRaises(cases._Violation):
                body = json.dumps({"error": error | change}, ensure_ascii=True)
                cases._verify(status, headers, body, "invalid", True)
        headers["X-Note"] = cases.SOURCE_ID
        with self.assertRaises(cases._Violation):
            cases._verify(400, headers, json.dumps({"error": error}), "invalid", True)


if __name__ == "__main__":
    unittest.main()
