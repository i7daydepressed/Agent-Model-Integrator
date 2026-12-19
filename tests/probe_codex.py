#!/usr/bin/env python3
"""Check an installed Codex against an isolated AMI fixture. Python 3.11+."""

from collections import deque
from contextlib import contextmanager
from dataclasses import dataclass
import hmac
import http.client
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import queue
import re
import secrets
import shutil
import subprocess
import sys
import tempfile
import threading
import time
from urllib.parse import parse_qs, urlencode, urlsplit


ALIAS = "giga4-708b"
ALIASES = (ALIAS, "fixture-a", "fixture-b")
PROVIDER = "gigachat-4-708b"
MODEL_NAME = "GigaChat 4 708B"
WINDOW = 950_000
MCP_COUNT = 643
TARGET_TOOL = "say_77"
MCP_NAMESPACE = "mcp__mock"
MAX_BODY = 12 * 1024 * 1024
MAX_REPLY = 8 * 1024 * 1024
TARGET_PATH = re.compile(r"/(?:ami-[a-f0-9]{48}|giga-(?:[a-f0-9]{32}|[a-f0-9]{48}))/v1")
SAFE_ERRORS = {
    "invalid_request",
    "web_search_unavailable",
    "inline_tools_limit",
    "unsupported_model",
    "request_too_large",
    "busy",
    "adapter_override",
    "provider_request",
    "provider_limit",
    "provider_error",
}
NOTE_METHODS = {"turn/completed", "thread/tokenUsage/updated", "item/completed"}


class ProbeFailure(RuntimeError):
    """The message contains fixture step names and safe counters only."""


def require(condition, code):
    if not condition:
        raise ProbeFailure(code)


def wire(value):
    return json.dumps(value, ensure_ascii=False, separators=(",", ":")).encode("utf-8")


@dataclass(frozen=True)
class Target:
    port: int
    prefix: str

    @classmethod
    def parse(cls, value):
        try:
            url = urlsplit(value)
            port = url.port
            prefix = url.path.rstrip("/")
            if (
                url.scheme == "http"
                and port
                and url.netloc == f"127.0.0.1:{port}"
                and not url.query
                and not url.fragment
                and TARGET_PATH.fullmatch(prefix)
            ):
                normalized = f"http://127.0.0.1:{port}{prefix}"
                if value in (normalized, normalized + "/"):
                    return cls(port, prefix)
        except (TypeError, ValueError):
            pass
        raise ProbeFailure("fixture_address_rejected")

    def exchange(self, method, suffix, payload=None):
        path, _, query = suffix.partition("?")
        require(
            (method, path) in {("GET", "/models"), ("POST", "/responses")} and (not query or method == "GET"),
            "fixture_endpoint_rejected",
        )
        connection = http.client.HTTPConnection("127.0.0.1", self.port, timeout=25)
        headers = {"Host": f"127.0.0.1:{self.port}"}
        if payload is not None:
            headers["Content-Type"] = "application/json"
            headers["Accept"] = "text/event-stream"
        try:
            connection.request(method, self.prefix + suffix, body=payload, headers=headers)
            with connection.getresponse() as response:
                require(not 300 <= response.status < 400, "fixture_redirect_rejected")
                body = response.read(MAX_REPLY + 1)
                require(len(body) <= MAX_REPLY, "fixture_reply_limit")
                return response.status, response.headers.get_content_type(), body
        except (OSError, http.client.HTTPException):
            raise ProbeFailure("fixture_transport") from None
        finally:
            connection.close()


def catalog(target):
    status, mime, payload = target.exchange("GET", "/models")
    require(status == 200 and mime == "application/json", "fixture_catalog_unavailable")
    try:
        rows = json.loads(payload)["models"]
        models = {row["slug"]: row for row in rows}
        main = models[ALIAS]
        require(len(rows) == len(models) and set(models) == set(ALIASES), "fixture_catalog_aliases")
        require(
            main["display_name"] == MODEL_NAME
            and main["default_reasoning_level"] == "none"
            and main["context_window"] == 1_000_000
            and main["effective_context_window_percent"] == 95
            and main["auto_compact_token_limit"] == 258_000
            and main["supports_search_tool"] is True,
            "fixture_catalog_main",
        )
        require(
            all(
                row["default_reasoning_level"] == "none" and row["supports_search_tool"] is True
                for row in rows
            ),
            "fixture_catalog_capabilities",
        )
    except (KeyError, TypeError, ValueError):
        raise ProbeFailure("fixture_catalog_shape") from None
    return models


@dataclass
class RequestObservation:
    alias: str
    effort_none: bool
    tool_count: int
    tool_bytes: int
    request_bytes: int
    direct_mcp: int
    search: bool
    web_search: bool
    found: bool
    local_result: bool
    second: bool
    summary: bool
    has_checkpoint: bool
    resume_first: bool
    resume_second: bool
    child_marker: bool
    parent_marker: bool
    wait_result: bool
    external_notes: int
    status: int = 0
    error: str = ""
    completed: bool = False
    steps: tuple = ()
    provider_tools: int | None = None
    provider_request_bytes: int | None = None


def observe_request(request, request_bytes):
    tools = request.get("tools") or []
    history = request.get("input", [])
    require(isinstance(tools, list) and all(isinstance(row, dict) for row in tools), "client_tools_shape")
    require(isinstance(history, (list, str)), "client_input_shape")
    items = [row for row in history if isinstance(row, dict)] if isinstance(history, list) else []
    histories = wire(history)
    groups = [row for row in tools if row.get("type") == "namespace"]
    require(all(isinstance(row.get("tools"), list) for row in groups), "client_namespace_shape")
    mock_groups = [row for row in groups if row.get("name") == MCP_NAMESPACE]
    discovered = [
        group
        for item in items
        if item.get("type") == "tool_search_output"
        for group in item.get("tools", [])
        if isinstance(group, dict)
    ]
    discovered_mock = [row for row in discovered if row.get("name") == MCP_NAMESPACE]
    calls = [item for item in items if item.get("type") == "function_call_output"]
    reasoning = request.get("reasoning")
    effort_none = isinstance(reasoning, dict) and reasoning.get("effort") == "none"
    return RequestObservation(
        alias=request["model"],
        effort_none=effort_none,
        tool_count=len(tools) - len(groups) + sum(len(row["tools"]) for row in groups),
        tool_bytes=len(wire(tools)),
        request_bytes=request_bytes,
        direct_mcp=sum(len(row["tools"]) for row in mock_groups),
        search=any(row.get("type") == "tool_search" and row.get("execution") == "client" for row in tools),
        web_search=any(row.get("type") == "web_search" for row in tools),
        found=any(
            tool.get("name") == TARGET_TOOL for group in discovered_mock for tool in group.get("tools", [])
        ),
        local_result=any(
            item.get("call_id") == "c2" and b"LOCAL_OK" in wire(item.get("output")) for item in calls
        ),
        second=b"AMI_CASE_SECOND" in histories,
        summary=b"summary" in histories.lower(),
        has_checkpoint=b"AMI_CHECKPOINT_RETAINED" in histories,
        resume_first=b"AMI_CASE_RESUME_FIRST" in histories,
        resume_second=b"AMI_CASE_RESUME_SECOND" in histories,
        child_marker=b"AMI_CASE_CHILD" in histories,
        parent_marker=b"AMI_CASE_ROUTE_" in histories,
        external_notes=sum(
            item.get("namespace") == "codex_app" and item.get("name") == "send_message_to_thread"
            and "call_id" not in item for item in calls
        ),
        wait_result=any(
            item.get("call_id") == "wait" and b"CHILD_LOCAL_OK" in wire(item.get("output")) for item in calls
        ),
    )


def reply_observation(body, row):
    steps = []
    terminals = []
    for line in body.splitlines():
        if not line.startswith(b"data:") or line[5:].strip() == b"[DONE]":
            continue
        event = json.loads(line[5:])
        kind = event.get("type")
        if kind in {"response.completed", "response.incomplete", "response.failed", "error"}:
            terminals.append(kind)
        if kind != "response.output_item.done":
            continue
        item = event.get("item", {})
        if (
            item.get("type") == "tool_search_call"
            and item.get("execution") == "client"
            and item.get("call_id") in {"c1", "lookup"}
        ):
            steps.append("search")
        elif item.get("type") == "function_call":
            name = item.get("name")
            if name == TARGET_TOOL and item.get("namespace") == MCP_NAMESPACE and item.get("call_id") == "c2":
                steps.append("function")
            elif name in {"spawn_agent", "wait_agent"}:
                steps.append(name)
        elif item.get("type") == "message":
            text = "".join(part.get("text", "") for part in item.get("content", []))
            steps.append(
                {"LOCAL_OK": "local_ok", "PARENT_LOCAL_OK": "parent_ok", "CHILD_LOCAL_OK": "child_ok"}.get(
                    text, "text"
                )
            )
    row.completed = terminals == ["response.completed"]
    row.steps = tuple(steps)


class Relay(ThreadingHTTPServer):
    daemon_threads = True

    def __init__(self, target, *, missing_catalog=False, maximum=32, cli_token=True, stats=None):
        super().__init__(("127.0.0.1", 0), RelayHandler)
        self.target = target
        self.missing_catalog = missing_catalog
        self.maximum = maximum
        self.stats = stats
        self.token = secrets.token_hex(16) if cli_token else None
        self.prefix = "/v1" if cli_token else "/" + secrets.token_hex(16) + "/v1"
        self.catalog_reads = 0
        self.observations = []
        self.lock = threading.Lock()

    @property
    def urls(self):
        proxy = f"http://127.0.0.1:{self.server_port}"
        return proxy + self.prefix, proxy

    def handle_error(self, request, client_address):
        # ошибки обработчика показываем только через служебный код
        return

    def snapshot(self, start=0):
        with self.lock:
            return tuple(self.observations[start:])


class RelayHandler(BaseHTTPRequestHandler):
    def setup(self):
        self.request.settimeout(30)
        super().setup()

    def log_message(self, *args):
        return

    def send_error(self, code, message=None, explain=None):
        # connect и произвольные методы также попадают сюда
        self.send_payload(code, "application/json", b'{"error":{"code":"relay_rejected"}}')

    def send_payload(self, status, mime, body):
        self.send_response(status)
        self.send_header("Content-Type", mime)
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def local_request(self):
        return (
            self.headers.get_all("Host") == [f"127.0.0.1:{self.server.server_port}"]
            and not self.headers.get_all("Origin")
            and not self.headers.get_all("Transfer-Encoding")
        )

    def do_GET(self):
        path, _, query = self.path.partition("?")
        if not self.local_request() or path != self.server.prefix + "/models" or len(query) > 160:
            self.send_error(404)
            return
        try:
            entries = parse_qs(query, max_num_fields=3, keep_blank_values=True)
            versions = entries.get("client_version", [])
            if len(versions) == 1 and re.fullmatch(r"[a-zA-Z0-9._+-]{1,80}", versions[0]):
                suffix = "/models?" + urlencode({"client_version": versions[0]})
            else:
                suffix = "/models"
            with self.server.lock:
                self.server.catalog_reads += 1
            if self.server.missing_catalog:
                self.send_error(404)
                return
            status, mime, body = self.server.target.exchange("GET", suffix)
            if status != 200 or mime != "application/json":
                self.send_error(502)
                return
            self.send_payload(status, mime, body)
        except (ProbeFailure, ValueError):
            self.send_error(502)

    def do_POST(self):
        auth = self.headers.get_all("Authorization") or []
        valid_auth = self.server.token is None
        if self.server.token is not None and len(auth) == 1:
            expected = "Bearer " + self.server.token
            valid_auth = hmac.compare_digest(auth[0].encode("utf-8"), expected.encode("ascii"))
        if not self.local_request() or self.path != self.server.prefix + "/responses" or not valid_auth:
            self.send_error(403)
            return
        sizes = self.headers.get_all("Content-Length")
        if not sizes or len(sizes) != 1 or not re.fullmatch(r"[0-9]{1,8}", sizes[0]):
            self.send_error(400)
            return
        size = int(sizes[0])
        if not 0 < size <= MAX_BODY or self.headers.get_content_type() != "application/json":
            self.send_error(413)
            return
        try:
            payload = self.rfile.read(size)
            require(len(payload) == size, "relay_request_length")
            request = json.loads(payload)
            require(
                isinstance(request, dict)
                and request.get("model") in ALIASES
                and request.get("stream") is True,
                "relay_request_shape",
            )
            row = observe_request(request, len(payload))
            with self.server.lock:
                require(len(self.server.observations) < self.server.maximum, "relay_request_count")
                self.server.observations.append(row)
            status, mime, body = self.server.target.exchange("POST", "/responses", payload)
            row.status = status
            if status == 200 and mime == "text/event-stream":
                if self.server.stats is not None:
                    try:
                        upstream = self.server.stats().get("last", {})
                        tools = upstream.get("tools")
                        request_bytes = upstream.get("bytes")
                        row.provider_tools = tools if type(tools) is int and tools >= 0 else None
                        row.provider_request_bytes = (
                            request_bytes if type(request_bytes) is int and request_bytes >= 0 else None
                        )
                    except Exception:
                        pass
                reply_observation(body, row)
                self.send_payload(status, mime, body)
            elif 400 <= status < 600:
                try:
                    code = json.loads(body)["error"]["code"]
                except (KeyError, TypeError, ValueError):
                    code = ""
                row.error = code if isinstance(code, str) and code in SAFE_ERRORS else "fixture_failure"
                error = {"error": {"code": row.error, "message": "Local fixture request failed."}}
                self.send_payload(status, "application/json", wire(error))
            else:
                self.send_error(502)
        except (ProbeFailure, OSError, UnicodeError, ValueError, TypeError, KeyError, AttributeError):
            self.send_error(502)


@contextmanager
def relay(target, **settings):
    with Relay(target, **settings) as server:
        thread = threading.Thread(target=server.serve_forever, daemon=True)
        thread.start()
        try:
            yield server
        finally:
            server.shutdown()
            thread.join()


def mock_mcp():
    """One synthetic MCP, no external transport or resources."""
    for line in sys.stdin:
        message = json.loads(line)
        if "id" not in message:
            continue
        method = message.get("method")
        result = {}
        if method == "initialize":
            result = {
                "protocolVersion": message["params"]["protocolVersion"],
                "capabilities": {"tools": {}},
                "serverInfo": {"name": "mock", "version": "1"},
            }
        elif method == "tools/list":
            result = {
                "tools": [
                    {
                        "name": f"say_{i}",
                        "description": f"Fixture number {i}. " + "Synthetic description. " * 19,
                        "inputSchema": {"type": "object", "properties": {"test": {"type": "string"}}},
                    }
                    for i in range(MCP_COUNT)
                ]
            }
        elif method == "tools/call":
            params = message["params"]
            ok = params.get("name") == TARGET_TOOL and params.get("arguments") == {"test": "yes"}
            text = "LOCAL_OK" if ok else "LOCAL_ERROR"
            result = {"content": [{"type": "text", "text": text}], "isError": not ok}
        frame = {"jsonrpc": "2.0", "id": message["id"], "result": result}
        print(wire(frame).decode("utf-8"), flush=True)


@dataclass(frozen=True)
class Sandbox:
    root: Path
    cwd: Path
    env: dict


def config(home, server, alias, *, local_mcp, cli_only=False, default_web_search=False, cli_server=False):
    base, proxy = server.urls
    cwd = home / "empty"
    cwd.mkdir()
    selection = f"""
model_provider = "{PROVIDER}"
model = "{alias}"
model_reasoning_effort = "none"
"""
    provider = f"""
[model_providers.{PROVIDER}]
name = "{MODEL_NAME}"
base_url = "{base}"
model_catalog_url = "{base}/models"
wire_api = "responses"
request_max_retries = 0
stream_max_retries = 0
"""
    if cli_server:
        # отдельному серверу CLI нужен маркер профиля для чтения каталога
        require(server.token is not None and not cli_only, "cli_server_fixture")
        provider += f'experimental_bearer_token = "{server.token}"\n'
    # для сравнения размера каталогов оставляем прежний набор, для первого хода берем настройки Codex
    search_config = "" if default_web_search else 'web_search = "disabled"'
    preferences = f"""
{search_config}
approval_policy = "never"
sandbox_mode = "read-only"
cli_auth_credentials_store = "file"

[analytics]
enabled = false

[feedback]
enabled = false

[features]
apps = false
memories = false
plugins = false
"""
    # в отдельном профиле CLI должна работать и установка без провайдера в основном файле
    config_text = preferences if cli_only else selection + preferences + provider
    if local_mcp:
        mcp_script = home / "mock_mcp.py"
        shutil.copyfile(Path(__file__).resolve(), mcp_script)
        config_text += f"""
[mcp_servers.mock]
command = {json.dumps(sys.executable)}
args = ["-I", "-B", "-S", "-u", {json.dumps(str(mcp_script))}, "--mock-mcp"]
required = true
default_tools_approval_mode = "approve"
"""
    (home / "config.toml").write_text(config_text, encoding="utf-8")
    if server.token is not None and not cli_server:
        cli_profile = selection + provider + f'experimental_bearer_token = "{server.token}"\n'
        (home / "ami.config.toml").write_text(cli_profile, encoding="utf-8")
    temp = home / "tmp"
    temp.mkdir()
    env = {
        "PATH": os.defpath,
        "HOME": str(home),
        "CODEX_HOME": str(home),
        "USERPROFILE": str(home),
        "XDG_CONFIG_HOME": str(home / "config"),
        "XDG_CACHE_HOME": str(home / "cache"),
        "XDG_DATA_HOME": str(home / "data"),
        "TMPDIR": str(temp),
        "TMP": str(temp),
        "TEMP": str(temp),
        "LANG": "en_US.UTF-8",
        "GIT_ALLOW_PROTOCOL": "file",
        "GIT_TERMINAL_PROMPT": "0",
        "DO_NOT_TRACK": "1",
        "OTEL_SDK_DISABLED": "true",
        "NO_PROXY": "127.0.0.1",
        "no_proxy": "127.0.0.1",
    }
    for key in ("HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY"):
        env[key] = env[key.lower()] = proxy
    return Sandbox(home, cwd, env)


def request_count(stats):
    try:
        row = stats()
        keys = ("requests", "finished", "disconnected")
        require(
            isinstance(row, dict)
            and isinstance(row.get("last"), dict)
            and all(type(row.get(key)) is int and row[key] >= 0 for key in keys),
            "fixture_stats_shape",
        )
        return row["requests"]
    except ProbeFailure:
        raise
    except Exception:
        raise ProbeFailure("fixture_stats_unavailable") from None


def program(binary):
    try:
        found = shutil.which(os.fspath(binary) if binary is not None else "codex")
    except TypeError:
        found = None
    require(found is not None, "codex_binary_missing")
    return str(Path(found).resolve())


def run_cli(binary, environment, prompt=None, *, operation):
    if prompt is None:
        args = ["--version"]
    else:
        args = [
            "exec",
            "--profile",
            "ami",
            "--skip-git-repo-check",
            "--sandbox",
            "read-only",
            "--json",
            prompt,
        ]
    try:
        return subprocess.run(
            [binary, *args],
            cwd=environment.cwd,
            env=environment.env,
            stdin=subprocess.DEVNULL,
            stdout=subprocess.PIPE,
            stderr=subprocess.DEVNULL,
            text=True,
            encoding="utf-8",
            timeout=60,
            check=False,
        )
    except (OSError, UnicodeError, subprocess.TimeoutExpired):
        raise ProbeFailure(operation + "_process") from None


def read_json_lines(text):
    try:
        return [json.loads(line) for line in text.splitlines() if line.startswith("{")]
    except ValueError:
        raise ProbeFailure("codex_invalid_json_lines") from None


def windows_from_sessions(home):
    windows = set()
    for file in (home / "sessions").rglob("*.jsonl"):
        with file.open(encoding="utf-8") as session:
            for line in session:
                payload = json.loads(line).get("payload", {})
                if payload.get("type") == "token_count" and payload.get("info"):
                    window = payload["info"].get("model_context_window")
                    if type(window) is int:
                        windows.add(window)
    return windows


def cli_case(binary, target, stats, *, missing):
    with (
        tempfile.TemporaryDirectory(prefix="ami-codex-cli-") as tmp,
        relay(target, missing_catalog=missing, stats=None if missing else stats) as server,
    ):
        env = config(Path(tmp), server, ALIAS, local_mcp=True, cli_only=not missing)
        version_result = run_cli(binary, env, operation="version")
        version_match = re.fullmatch(
            r"codex(?:-cli)? ([0-9][a-zA-Z0-9.+-]{0,63})", version_result.stdout.strip()
        )
        require(version_result.returncode == 0 and version_match is not None, "codex_version_shape")
        before = request_count(stats)
        result = run_cli(binary, env, "AMI_CASE_SEARCH synthetic discovery test.", operation="cli")
        count = request_count(stats) - before
        events = read_json_lines(result.stdout)
        finished = any(event.get("type") == "turn.completed" for event in events)
        rows = server.snapshot()
        require(server.catalog_reads > 0, "cli_catalog_not_read")
        if missing:
            require(
                not finished and len(rows) == 1 and count == 0,
                f"cli_fallback_posts={len(rows)},provider={count}",
            )
            first = rows[0]
            require(
                first.alias == ALIAS
                and first.status == 400
                and first.error == "inline_tools_limit"
                and not first.search
                and first.direct_mcp == MCP_COUNT,
                f"cli_fallback_status={first.status},mcp={first.direct_mcp}",
            )
        else:
            require(result.returncode == 0 and finished, f"cli_search_exit={result.returncode}")
            require(
                any(
                    event.get("type") == "item.completed"
                    and event.get("item", {}).get("type") == "agent_message"
                    and event["item"].get("text") == "LOCAL_OK"
                    for event in events
                ),
                "cli_search_text",
            )
            require(windows_from_sessions(env.root) == {WINDOW}, "cli_context_window")
            verify_search(rows, count, "cli")
        first = rows[0]
        return {
            "version": version_match.group(1),
            "provider_requests": count,
            "tool_definitions": first.tool_count,
            "tool_bytes": first.tool_bytes,
            "request_bytes": first.request_bytes,
            "mcp_inline": first.direct_mcp,
            "provider_tools": first.provider_tools,
            "provider_request_bytes": first.provider_request_bytes,
        }


def verify_search(rows, count, label):
    require(len(rows) == count == 3, f"{label}_search_posts={len(rows)},provider={count}")
    require(
        all(row.status == 200 and row.completed and row.alias == ALIAS and row.effort_none for row in rows),
        label + "_search_model_or_terminal",
    )
    require(
        rows[0].direct_mcp == 0
        and rows[0].search
        and rows[1].found
        and rows[2].local_result
        and [row.steps for row in rows] == [("search",), ("function",), ("local_ok",)],
        label + "_search_chain",
    )


class RpcRejected(ProbeFailure):
    def __init__(self, method, code):
        super().__init__(f"rpc_{method}_code={code}")
        self.code = code


class AppServer:
    def __init__(self, process):
        self.process = process
        self.inbox = queue.Queue(maxsize=1024)
        self.notifications = deque()
        self.identifier = 0
        self.reader = threading.Thread(target=self.read, daemon=True)
        self.reader.start()
        self.call(
            "initialize",
            {
                "clientInfo": {"name": "Codex Desktop", "version": "1.0"},
                "capabilities": {"experimentalApi": True},
            },
        )
        self.write({"method": "initialized"})

    def read(self):
        try:
            for line in self.process.stdout:
                if line.strip():
                    self.inbox.put(json.loads(line), timeout=1)
        except (OSError, ValueError, queue.Full):
            pass
        finally:
            try:
                self.inbox.put_nowait(None)
            except queue.Full:
                pass

    def write(self, message):
        try:
            self.process.stdin.write(wire(message).decode("utf-8") + "\n")
            self.process.stdin.flush()
        except OSError:
            raise ProbeFailure("app_server_pipe_closed") from None

    def receive(self, end):
        remaining = end - time.monotonic()
        require(remaining > 0, "app_server_timeout")
        try:
            message = self.inbox.get(timeout=remaining)
        except queue.Empty:
            raise ProbeFailure("app_server_timeout") from None
        require(isinstance(message, dict), "app_server_pipe_closed")
        return message

    def notification(self, message):
        if "method" in message and "id" in message:
            # имитатор не запрашивает дополнительные полномочия
            self.write({"id": message["id"], "error": {"code": -32601, "message": "Outside local fixture"}})
        elif message.get("method") in NOTE_METHODS:
            self.notifications.append(message)

    def call(self, method, params):
        self.identifier += 1
        self.write({"id": self.identifier, "method": method, "params": params})
        end = time.monotonic() + 12
        while True:
            message = self.receive(end)
            if message.get("id") == self.identifier and "method" not in message:
                if "error" in message:
                    code = message["error"].get("code")
                    raise RpcRejected(method, code if type(code) is int else 0)
                return message["result"]
            self.notification(message)

    def turn(self, thread, prompt):
        self.call(
            "turn/start",
            {"threadId": thread, "input": [{"type": "text", "text": prompt, "text_elements": []}]},
        )
        totals, texts, collab = [], [], []
        end = time.monotonic() + 40
        while True:
            if not self.notifications:
                self.notification(self.receive(end))
                continue
            message = self.notifications.popleft()
            params = message["params"]
            if params.get("threadId") != thread:
                continue
            if message["method"] == "turn/completed":
                require(params["turn"]["status"] == "completed", "app_server_turn_failed")
                return totals, texts, collab
            if message["method"] == "thread/tokenUsage/updated":
                usage = params["tokenUsage"]
                totals.append((usage["modelContextWindow"], usage["last"]["totalTokens"]))
            if message["method"] == "item/completed":
                item = params["item"]
                if item.get("type") == "agentMessage":
                    texts.append(item.get("text"))
                elif item.get("type") == "collabAgentToolCall":
                    collab.append(item.get("tool"))


@contextmanager
def app_server(binary, env):
    command = [
        binary,
        "-c",
        "features.code_mode_host=true",
        "app-server",
        "--listen",
        "stdio://",
        "-c",
        "features.statsig_gates=true",
        "-c",
        "features.secret_auth_storage=false",
    ]
    try:
        process = subprocess.Popen(
            command,
            cwd=env.cwd,
            env=env.env,
            text=True,
            encoding="utf-8",
            stdin=subprocess.PIPE,
            stdout=subprocess.PIPE,
            stderr=subprocess.DEVNULL,
        )
    except OSError:
        raise ProbeFailure("app_server_spawn") from None
    try:
        yield AppServer(process)
    finally:
        if process.poll() is None:
            process.terminate()
            try:
                process.wait(timeout=5)
            except subprocess.TimeoutExpired:
                process.kill()
                process.wait(timeout=5)
        process.stdin.close()
        process.stdout.close()


def app_catalog(app, *, cli_server=False):
    def check_models():
        page = app.call("model/list", {"cursor": None, "limit": 100, "modelProvider": PROVIDER})
        visible = [row for row in page["data"] if not row["hidden"]]
        names = {row["model"] for row in visible}
        require(
            names == set(ALIASES) and len(visible) == len(ALIASES) and page["nextCursor"] is None,
            f"app_server_catalog_visible={len(visible)},known={len(names & set(ALIASES))},"
            f"more={int(page['nextCursor'] is not None)}",
        )
        require(all(row["defaultReasoningEffort"] == "none" for row in visible), "app_server_catalog_effort")
        main = next(row for row in visible if row["model"] == ALIAS)
        require(
            main["displayName"] == MODEL_NAME
            and [row["reasoningEffort"] for row in main["supportedReasoningEfforts"]] == ["none"],
            "app_server_catalog_main",
        )

    # в CLI 0.162.1 отключение обнаружения моделей скрывает и явно указанный каталог
    if cli_server:
        check_models()
        return False

    for enabled in (False, True, False):
        feature = {"api_key_model_discovery": enabled}
        try:
            result = app.call("experimentalFeature/enablement/set", {"enablement": feature})
        except RpcRejected as error:
            if enabled is False and error.code == -32601:
                check_models()
                return False
            raise
        require(result["enablement"].get("api_key_model_discovery") is enabled, "app_server_discovery_state")
        check_models()
    return True


def start_thread(app, env, alias=ALIAS, *, ephemeral=True):
    args = {
        "cwd": str(env.cwd),
        "sandbox": "read-only",
        "ephemeral": ephemeral,
        "modelProvider": PROVIDER,
        "model": alias,
        "config": {"model_reasoning_effort": "none"},
    }
    run = app.call("thread/start", args)
    require(
        (run["modelProvider"], run["model"], run["reasoningEffort"]) == (PROVIDER, alias, "none"),
        "app_server_thread_selection",
    )
    return run["thread"]["id"]


def check_thresholds(app, env, server, stats, cases):
    thresholds = []
    for marker, total, expected in cases:
        start = len(server.snapshot())
        before = request_count(stats)
        thread = start_thread(app, env)
        usage, _, _ = app.turn(thread, f"AMI_CASE_{marker} synthetic.")
        app.turn(thread, "AMI_CASE_SECOND synthetic next turn.")
        rows = server.snapshot(start)
        count = request_count(stats) - before
        require((WINDOW, total) in usage, f"app_compact_usage_{total}")
        require(
            len(rows) == count == expected, f"app_compact_{total}_posts={len(rows)},provider={count}"
        )
        require(
            all(row.completed and row.alias == ALIAS and row.effort_none for row in rows)
            and not rows[0].second
            and rows[-1].second,
            f"app_compact_{total}_sequence",
        )
        if expected == 3:
            require(
                not rows[1].tool_count and rows[1].summary and not rows[1].second,
                "app_compact_summary_shape",
            )
        require(
            all(not row.has_checkpoint for row in rows[:-1]) and rows[-1].has_checkpoint == (expected == 3),
            f"app_compact_{total}_replacement",
        )
        thresholds.append({"tokens": total, "provider_requests": count, "checkpoint": rows[-1].has_checkpoint})
    return thresholds


def auto_compaction(binary, base_url, stats, *, cli_server=False):
    target = Target.parse(base_url)
    with (
        tempfile.TemporaryDirectory(prefix="ami-auto-") as tmp,
        relay(target, cli_token=cli_server) as server,
    ):
        env = config(Path(tmp), server, ALIAS, cli_server=cli_server, local_mcp=False)
        with app_server(program(binary), env) as app:
            cases = [("AUTO_LOW", 899_999, 2), ("AUTO_HIGH", 900_000, 3)]
            result = check_thresholds(app, env, server, stats, cases)
        require(server.catalog_reads > 0, "auto_catalog_not_read")
        return result


def app_cases(binary, target, stats, *, cli_server=False):
    with (
        tempfile.TemporaryDirectory(prefix="ami-codex-app-") as tmp,
        relay(target, cli_token=cli_server) as server,
    ):
        env = config(
            Path(tmp), server, ALIAS, cli_server=cli_server, local_mcp=True, default_web_search=True
        )
        with app_server(binary, env) as app:
            toggled = app_catalog(app, cli_server=cli_server)
            before = request_count(stats)
            fresh = start_thread(app, env)
            _, greeting, _ = app.turn(fresh, "AMI_CASE_TEXT first message.")
            first = server.snapshot()
            require(
                len(first) == 1
                and first[0].completed
                and greeting == ["43"]
                and request_count(stats) == before + 1,
                "app_default_first_turn",
            )
            start = len(first)
            before = request_count(stats)
            thread = start_thread(app, env)
            usage, texts, _ = app.turn(thread, "AMI_CASE_SEARCH synthetic discovery test.")
            count = request_count(stats) - before
            rows = server.snapshot(start)
            verify_search(rows, count, "app")
            require(
                any(window == WINDOW for window, _ in usage) and texts == ["LOCAL_OK"], "app_search_result"
            )
            search = {
                "provider_requests": count,
                "tool_definitions": rows[0].tool_count,
                "tool_bytes": rows[0].tool_bytes,
            }
            cases = [("LOW", 257_999, 2), ("HIGH", 258_000, 3)]
            thresholds = check_thresholds(app, env, server, stats, cases)
        require(server.catalog_reads > 0, "app_server_catalog_not_read")
        return {
            "default_first_turn": {"web_search": first[0].web_search, "answered": True},
            "search": search,
            "thresholds": thresholds,
            "runtime_catalog_toggle": toggled,
        }


def saved_thread(binary, target, stats, *, cli_server=False):
    with (
        tempfile.TemporaryDirectory(prefix="ami-codex-saved-") as tmp,
        relay(target, cli_token=cli_server) as server,
    ):
        env = config(Path(tmp), server, ALIAS, cli_server=cli_server, local_mcp=True)
        before = request_count(stats)
        with app_server(binary, env) as app:
            app_catalog(app, cli_server=cli_server)
            thread = start_thread(app, env, ephemeral=False)
            usage, _, _ = app.turn(thread, "AMI_CASE_RESUME_FIRST first synthetic turn.")
            require(any(window == WINDOW for window, _ in usage), "saved_first_window")
        with app_server(binary, env) as restarted:
            continued = restarted.call("thread/resume", {"threadId": thread, "cwd": str(env.cwd)})
            require(
                continued["thread"]["id"] == thread
                and continued["model"] == ALIAS
                and continued["modelProvider"] == PROVIDER
                and continued["reasoningEffort"] == "none",
                "saved_thread_selection",
            )
            usage, _, _ = restarted.turn(thread, "AMI_CASE_RESUME_SECOND second synthetic turn.")
            require(any(window == WINDOW for window, _ in usage), "saved_second_window")
            prior = request_count(stats)
            _, texts, _ = restarted.turn(thread, "AMI_CASE_SEARCH synthetic after resume.")
            require(texts == ["LOCAL_OK"], "saved_search_result")
            verify_search(server.snapshot(2), request_count(stats) - prior, "saved")
        rows = server.snapshot()
        count = request_count(stats) - before
        require(len(rows) == count == 5, f"saved_posts={len(rows)},provider={count}")
        require(
            rows[0].resume_first
            and not rows[0].resume_second
            and rows[1].resume_first
            and rows[1].resume_second
            and all(row.completed and row.alias == ALIAS and row.effort_none for row in rows),
            "saved_history",
        )
        require(all(row.direct_mcp == 0 and row.search for row in rows), "saved_catalog")
        return {
            "status": "passed",
            "provider_requests": count,
            "search_after_resume": True,
            "first_tool_count": rows[0].tool_count,
            "resumed_tool_count": rows[1].tool_count,
        }


def check_note_compaction(app, env, server, stats, event, marker, tokens):
    start = len(server.snapshot())
    before = request_count(stats)
    thread = start_thread(app, env, ephemeral=False)
    usage, _, _ = app.turn(thread, f"AMI_CASE_{marker} retain_note")
    require((WINDOW, tokens) in usage, f"external_usage_{tokens}")
    app.call("thread/inject_items", {"threadId": thread, "items": [event]})
    _, texts, _ = app.turn(thread, "AMI_CASE_SECOND read_note")

    rows = server.snapshot(start)
    require(len(rows) == request_count(stats) - before == 3, "external_compact_posts")
    initial, summary, continued = rows
    require(all(row.completed for row in rows) and not initial.external_notes, "external_compact_start")
    require(
        summary.summary and not summary.tool_count and not summary.second and summary.external_notes == 1,
        "external_compact_summary",
    )
    require(
        continued.second and continued.has_checkpoint and continued.external_notes == 0 and texts == ["NOTE_OK"],
        "external_compact_after",
    )
    return {
        "tokens_before_note": tokens,
        "provider_requests": len(rows),
        "retained_in_summary": True,
        "separate_items": continued.external_notes,
    }


def external_message_thread(binary, target, stats, *, cli_server=False):
    from ami_regression_cases import PRIVATE_ARGUMENT, external_event

    with (
        tempfile.TemporaryDirectory(prefix="ami-codex-note-") as tmp,
        relay(target, cli_token=cli_server) as server,
    ):
        env = config(Path(tmp), server, ALIAS, cli_server=cli_server, local_mcp=False)
        event = external_event(
            internal_chat_message_metadata_passthrough={"turn_id": PRIVATE_ARGUMENT, "create_time": 1.25}
        )
        before = request_count(stats)
        with app_server(binary, env) as app:
            thread = start_thread(app, env, ephemeral=False)
            _, initial, _ = app.turn(thread, "AMI_CASE_TEXT before.")
            require(initial == ["43"], "external_initial")
            app.call("thread/inject_items", {"threadId": thread, "items": [event]})
            # вставка проверяет чтение сохраненной истории, доставку проверяют в Desktop отдельно
            for step in ("first", "second"):
                _, texts, _ = app.turn(thread, "AMI_CASE_NOTE " + step)
                require(texts == ["QUOTE_OK_" + step], "external_continuation")
        with app_server(binary, env) as restarted:
            resumed = restarted.call("thread/resume", {"threadId": thread, "cwd": str(env.cwd)})
            require(resumed["thread"]["id"] == thread, "external_resume")
            _, texts, _ = restarted.turn(thread, "AMI_CASE_NOTE resumed")
            require(texts == ["QUOTE_OK_resumed"], "external_after_resume")
            rows = server.snapshot()
            count = request_count(stats) - before
            require([row.external_notes for row in rows] == [0, 1, 1, 1], "external_history")
            require(count == 4 and all(row.completed for row in rows), "external_posts")
            compact = check_note_compaction(restarted, env, server, stats, event, "HIGH", 258_000)
            below = check_note_compaction(restarted, env, server, stats, event, "LOW", 257_999)
        return {
            "status": "passed",
            "provider_requests": count,
            "resumed": True,
            "compaction": compact,
            "below_limit_with_note": below,
        }


def run_codex(base_url, stats, binary=None, app_binary=None):
    """Return safe measurements. The caller supplies the already-running fixture."""
    try:
        target = Target.parse(base_url)
        catalog(target)
        request_count(stats)
        binary = program(binary)
        app_binary = program(app_binary or binary)
        cli_server = os.path.samefile(binary, app_binary)
        missing = cli_case(binary, target, stats, missing=True)
        available = cli_case(binary, target, stats, missing=False)
        require(available["tool_bytes"] < missing["tool_bytes"], "cli_search_catalog_reduction")
        return {
            "cli_without_catalog": missing,
            "cli_with_catalog": available,
            "server_profile": "cli" if cli_server else "desktop",
            "app_server": app_cases(app_binary, target, stats, cli_server=cli_server),
            "saved_thread": saved_thread(app_binary, target, stats, cli_server=cli_server),
            "external_message": external_message_thread(app_binary, target, stats, cli_server=cli_server),
        }
    except ProbeFailure:
        raise
    except Exception:
        raise ProbeFailure("codex_fixture_shape") from None


def route_snapshot(stats):
    counters = stats().get("routes", {})
    names = ("fixture-a", "fixture-b")
    require(
        isinstance(counters, dict)
        and all(type(counters.get(name)) is int and counters[name] >= 0 for name in names),
        "subagents_route_stats_shape",
    )
    return {name: counters[name] for name in names}


def run_subagents(base_url, stats, binary=None, *, cli_server=False):
    """Check both directions using the test provider's per-alias counters."""
    try:
        target = Target.parse(base_url)
        catalog(target)
        binary = program(binary)
        checks = []
        for parent, child in [("fixture-a", "fixture-b"), ("fixture-b", "fixture-a")]:
            with (
                tempfile.TemporaryDirectory(prefix="ami-codex-agents-") as tmp,
                relay(target, cli_token=cli_server) as server,
            ):
                env = config(Path(tmp), server, parent, cli_server=cli_server, local_mcp=False)
                before = request_count(stats)
                route_before = route_snapshot(stats)
                with app_server(binary, env) as app:
                    app_catalog(app, cli_server=cli_server)
                    thread = start_thread(app, env, parent)
                    prompt = (
                        f"AMI_CASE_ROUTE_{child[-1].upper()} Synthetic subagent routing test, no commands."
                    )
                    _, texts, collab = app.turn(thread, prompt)
                rows = server.snapshot()
                count = request_count(stats) - before
                parents = [row for row in rows if row.alias == parent]
                children = [row for row in rows if row.alias == child]
                require(
                    count == len(rows) == 5 and len(parents) == 4 and len(children) == 1,
                    f"subagents_{parent}_posts={len(rows)},provider={count},child={len(children)}",
                )
                require(all(row.completed and row.effort_none for row in rows), "subagents_model_terminal")
                require(
                    [step for row in parents for step in row.steps]
                    == ["search", "spawn_agent", "wait_agent", "parent_ok"]
                    and parents[-1].wait_result
                    and children[0].steps == ("child_ok",)
                    and children[0].child_marker
                    and not children[0].parent_marker,
                    "subagents_routing_chain",
                )
                normalized_collab = {
                    "spawnAgent": "spawn_agent",
                    "wait": "wait_agent",
                    "waitAgent": "wait_agent",
                }
                client_tools = {normalized_collab.get(tool, tool) for tool in collab}
                require(
                    texts == ["PARENT_LOCAL_OK"] and {"spawn_agent", "wait_agent"}.issubset(client_tools),
                    "subagents_client_result",
                )
                after = route_snapshot(stats)
                require(
                    after[parent] - route_before[parent] == 4 and after[child] - route_before[child] == 1,
                    "subagents_provider_routing",
                )
                checks.append(
                    {
                        "parent": parent,
                        "child": child,
                        "parent_requests": len(parents),
                        "child_requests": len(children),
                        "provider_aliases_checked": True,
                    }
                )
        return checks
    except ProbeFailure:
        raise
    except Exception:
        raise ProbeFailure("subagents_fixture_shape") from None


if __name__ == "__main__":
    if sys.argv[1:] == ["--mock-mcp"]:
        mock_mcp()
    else:
        raise SystemExit("Import run_codex or run_subagents from the isolated Compose probe.")
