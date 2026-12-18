#!/usr/bin/env python3
"""Local, allowlisted Codex Responses bridge to a single Cloud.ru model."""
import argparse
import hmac
import http.client
import json
import os
import re
import secrets
import signal
import stat
import subprocess
import threading
import time
from concurrent.futures import CancelledError, Future, TimeoutError as FutureTimeout
from contextlib import contextmanager
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

from upstream_audit.stream_shape import StreamShape
from response_usage import response_chunks

ALIAS = "giga4-708b"
ROOT = Path(__file__).resolve().parent
HOST = "127.0.0.1"
IMAGE = "ghcr.io/berriai/litellm:v1.111.0"
PROVIDER = "GigaChat/GigaChat-4-708B-A41"
# The transport limit is in bytes. Codex uses the separate token window below.
LIMIT = 12 * 1024 * 1024
CONTEXT_WINDOW = 1_000_000
# Codex caps automatic compaction at 90% of the full window, independent of the UI.
MAX_AUTO_COMPACT_TOKENS = CONTEXT_WINDOW * 9 // 10
MAX_INLINE_TOOLS_BYTES = 256 * 1024
MODEL_SLUG = re.compile(r"[A-Za-z0-9_.:/-]{1,160}\Z")
ROLES = {"system", "developer", "user", "assistant", "tool", "function"}
TYPES = {"message", "reasoning", "function", "function_call", "function_call_output",
         "custom_tool", "custom_tool_call", "custom_tool_call_output", "input_text",
         "output_text", "input_image", "input_file", "refusal", "namespace",
         "custom", "tool_search", "tool_search_call", "tool_search_output"}
ROLE_KEYS = {"type", "role", "content", "name", "status", "id", "call_id",
             "arguments", "output", "summary", "encrypted_content",
             "functions", "thinking_functions", "tool_calls", "tool_call_id",
             "parameters", "description", "strict"}
TOP_KEYS = {"model", "input", "instructions", "stream", "tools", "tool_choice",
            "parallel_tool_calls", "reasoning", "reasoning_effort", "include",
            "store", "text", "verbosity", "max_output_tokens", "previous_response_id"}
EFFORTS = {"none", "minimal", "low", "medium", "high", "xhigh", "max", "ultra", "persistent"}
# Routing and credentials come exclusively from the local adapter configuration.
ADAPTER_FIELDS = frozenset({
    "api_base", "api_key", "api_version", "base_url", "custom_llm_provider", "extra_body",
    "extra_headers", "fallbacks", "headers", "litellm_params", "mock_response", "model_list",
    "proxy_server_request", "router_settings",
})

def safe_fields(obj, allowed):
    return sorted(key for key in allowed if key in obj)

def label(value, allowed):
    return value if isinstance(value, str) and value in allowed else "other"

def encode_json(value):
    return json.dumps(value, ensure_ascii=False, separators=(",", ":")).encode("utf-8")

def tool_stats(body):
    """Measure the inline catalog and estimate repeated namespace text in LiteLLM."""
    tools = body.get("tools")
    tools = tools if isinstance(tools, list) else []
    members = 0
    search = False
    repeated_bytes = 0
    for tool in tools:
        if not isinstance(tool, dict):
            continue
        if tool.get("type") == "tool_search" and tool.get("execution") == "client":
            search = True
        nested = tool.get("tools") if tool.get("type") == "namespace" else None
        members += len(nested) if isinstance(nested, list) else 1
        if isinstance(nested, list) and len(nested) > 1:
            # LiteLLM prefixes each function name and repeats the group description.
            for key in ("name", "description"):
                if isinstance(tool.get(key), str):
                    repeated_bytes += (len(nested) - 1) * (len(encode_json(tool[key])) - 2)
    size = len(encode_json(tools)) if tools else 0
    return {"tools_bytes": size, "estimated_inline_bytes": size + repeated_bytes,
            "tool_definitions": members, "client_tool_search": search}

def shape(body, stats=None):
    """Only static labels and counts: no prompts, tool names, or IDs."""
    def item(x):
        if not isinstance(x, dict):
            return {"type": "other"}
        content = x.get("content")
        content_types = ([label(y.get("type"), TYPES) if isinstance(y, dict) else "other"
                          for y in content[:32]] if isinstance(content, list)
                         else ["string"] if isinstance(content, str) else [])
        return {"type": label(x.get("type"), TYPES), "role": label(x.get("role"), ROLES),
                "fields": safe_fields(x, ROLE_KEYS), "content_types": content_types}
    stack = body.get("input")
    tools = body.get("tools")
    reasoning = body.get("reasoning")
    effort = body.get("reasoning_effort")
    if isinstance(reasoning, dict):
        effort = reasoning.get("effort", effort)
    calls, paired, unpaired, missing_id = set(), 0, 0, 0
    if isinstance(stack, list):
        for entry in stack:
            if not isinstance(entry, dict):
                continue
            kind, cid = entry.get("type"), entry.get("call_id")
            if not isinstance(cid, str) or not cid:
                if kind in ("function_call_output", "custom_tool_call_output"):
                    missing_id += 1
                continue
            if kind in ("function_call", "custom_tool_call"):
                calls.add((kind, cid))
            elif kind in ("function_call_output", "custom_tool_call_output"):
                if (kind.removesuffix("_output"), cid) in calls:
                    paired += 1
                else:
                    unpaired += 1
    return {**(stats or tool_stats(body)), "fields": safe_fields(body, TOP_KEYS),
            "client_effort": "omitted" if effort is None else label(effort, EFFORTS),
            "stream": body.get("stream") is True,
            "input_bytes": len(encode_json(stack)) if stack is not None else 0,
            "instructions_bytes": len(body["instructions"].encode("utf-8"))
            if isinstance(body.get("instructions"), str) else 0,
            "search_result_bytes": sum(len(encode_json(x["tools"])) for x in stack
                                       if isinstance(x, dict) and x.get("type") == "tool_search_output"
                                       and isinstance(x.get("tools"), list)) if isinstance(stack, list) else 0,
            "input_count": len(stack) if isinstance(stack, list) else None,
            "paired_outputs": paired, "outputs_without_inline_call": unpaired,
            "outputs_without_call_id": missing_id,
            "input": [item(x) for x in stack[-60:]] if isinstance(stack, list) else [],
            "tool_count": len(tools) if isinstance(tools, list) else 0,
            "tool_types": sorted({label(x.get("type"), TYPES) for x in tools
                                  if isinstance(x, dict)}) if isinstance(tools, list) else []}

def adapt(body):
    """Remove unsupported effort and verbosity settings, not formats or history."""
    result = dict(body)
    result.pop("reasoning_effort", None)
    result.pop("verbosity", None)
    if isinstance(result.get("text"), dict):
        result["text"] = dict(result["text"])
        result["text"].pop("verbosity", None)
        if not result["text"]:
            result.pop("text")
    if isinstance(result.get("reasoning"), dict):
        result["reasoning"] = dict(result["reasoning"])
        result["reasoning"].pop("effort", None)
        if not result["reasoning"]:
            result.pop("reasoning")
    return result

def model_request(body, pin_model=False, legacy_model=None):
    if not isinstance(body, dict):
        return None, False
    slug = body.get("model")
    if slug == ALIAS:
        return body, False
    # A separate auxiliary model (e.g. for summaries) must not inherit the
    # compatibility route intended for one saved chat model.
    if legacy_model is not None and slug != legacy_model:
        return None, False
    if pin_model and isinstance(slug, str) and MODEL_SLUG.fullmatch(slug) and slug[0].isalnum():
        return dict(body, model=ALIAS), True
    return None, False

def auto_compact_token_limit():
    name = "GIGABRIDGE_AUTO_COMPACT_TOKEN_LIMIT"
    value = os.getenv(name, "258000")
    limit = int(value) if re.fullmatch(r"[0-9]{1,6}", value) else 0
    if not 1 <= limit <= MAX_AUTO_COMPACT_TOKENS:
        raise ValueError(f"{name} must be an integer between 1 and {MAX_AUTO_COMPACT_TOKENS}")
    return limit

def catalog(legacy_model=None):
    model = {"slug": ALIAS, "display_name": "GigaChat 4 708B",
             "description": "Cloud.ru · GigaChat 4 708B · Базовый",
             "base_instructions": ("You are GigaChat 4 708B, a coding assistant in Codex. "
                                   "Use tools only on the requested project. For a tool that is "
                                   "not loaded, use tool_search with a short query first."),
             "visibility": "list", "supported_in_api": True, "priority": 0,
             "context_window": CONTEXT_WINDOW, "max_context_window": CONTEXT_WINDOW,
             "effective_context_window_percent": 95,
             "auto_compact_token_limit": auto_compact_token_limit(),
             "supports_search_tool": True, "input_modalities": ["text"],
             "default_reasoning_level": "none",
             "supported_reasoning_levels": [{"effort": "none",
                                            "description": "Базовый"}],
             "support_verbosity": False,
             "shell_type": "shell_command", "experimental_supported_tools": [],
             "truncation_policy": {"mode": "tokens", "limit": 10000}}
    models = [model]
    # Only this provider sees the compatibility entry. It supplies capabilities
    # for a saved client slug without adding another choice in the picker.
    if legacy_model and legacy_model != ALIAS:
        models.append(dict(model, slug=legacy_model, visibility="hide", priority=1))
    return {"models": models, "object": "list",
            "data": [{"id": ALIAS, "object": "model", "owned_by": "cloudru"}]}

def handler_for(prefix, backend_port, master, diagnostics, pin_model=False,
                legacy_model=None, max_inline_tools_bytes=MAX_INLINE_TOOLS_BYTES,
                normalize_cache=True, sanitize_errors=False):
    if legacy_model and (not pin_model or not MODEL_SLUG.fullmatch(legacy_model)
                         or not legacy_model[0].isalnum()):
        raise ValueError("A legacy slug requires --pin-model and a valid model ID")
    # Validate the catalog before binding the port or starting the adapter.
    model_catalog = catalog(legacy_model)

    class Bridge(BaseHTTPRequestHandler):
        def log_message(self, *_):
            pass
        def allowed(self, endpoint):
            path = self.path.partition("?")[0] if endpoint == "/models" else self.path
            return (self.headers.get_all("Host") == [f"{HOST}:{self.server.server_port}"]
                    and "Origin" not in self.headers and path.isascii()
                    and hmac.compare_digest(path, prefix + endpoint))
        def json_reply(self, status, value):
            payload = json.dumps(value).encode()
            self.send_response(status)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(payload)))
            self.end_headers()
            self.wfile.write(payload)
        def do_GET(self):
            if self.allowed("/health"):
                try:
                    port = backend_port.result(timeout=0) if isinstance(backend_port, Future) else backend_port
                except (CancelledError, FutureTimeout):
                    port = None
                ok = port is not None and adapter_ready(port, master)
                return self.json_reply(200 if ok else 503, {"ready": ok})
            if not self.allowed("/models"):
                return self.send_error(404)
            # A provider switch can cancel discovery while the reply is in flight.
            # Only report a successful write after the complete body was sent.
            try:
                self.json_reply(200, model_catalog)
            except (BrokenPipeError, ConnectionResetError, ConnectionAbortedError):
                self.close_connection = True
                result = {"result": "disconnected"}
            else:
                result = {"result": "written", "status": 200}
            if diagnostics:
                print(json.dumps({"event": "model_catalog_get", "ts": time.time(), **result}), flush=True)
        def do_POST(self):
            if not self.allowed("/responses"):
                return self.send_error(404)
            self.connection.settimeout(85)
            if "Transfer-Encoding" in self.headers or len(self.headers.get_all("Content-Length", [])) != 1:
                return self.send_error(400, "Expected one Content-Length")
            try:
                size = int(self.headers.get("Content-Length", "0"))
            except ValueError:
                return self.send_error(400, "Invalid Content-Length")
            if not 0 < size <= LIMIT:
                return self.send_error(413, "Body size rejected")
            try:
                body = json.loads(self.rfile.read(size))
            except (ValueError, TimeoutError, RecursionError):
                return self.send_error(400, "Invalid JSON")
            client_slug = body.get("model") if isinstance(body, dict) else None
            body, pinned = model_request(body, pin_model, legacy_model)
            trace = secrets.token_hex(4)
            if body is None:
                if diagnostics:
                    print(json.dumps({"request": trace, "status": 400, "error_kind": "model_selection"}), flush=True)
                return self.json_reply(400, {"error": {"type":"invalid_request_error",
                                                       "code":"unsupported_model", "param":"model",
                                                       "message":f"Expected model {ALIAS}"}})
            if ADAPTER_FIELDS.intersection(body):
                return self.json_reply(400, {"error": {"type": "invalid_request_error",
                    "code": "adapter_override", "message": "GigaBridge uses a fixed Cloud.ru endpoint."}})
            try:
                stats = tool_stats(body)
                payload = encode_json(adapt(body))
            except (ValueError, RecursionError):
                return self.send_error(400, "Invalid request encoding")
            if diagnostics:
                selection = "primary" if not pinned else "legacy" if client_slug == legacy_model else "other"
                print(json.dumps({"request": trace, "ts": time.time(), "shape": shape(body, stats),
                                  "client_model": selection, "model_pinned": pinned, "request_bytes": size}), flush=True)
            # Never silently remove tools. A stale or unrecognized model can
            # otherwise expand all installed connectors on every new turn.
            if stats["estimated_inline_bytes"] > max_inline_tools_bytes:
                if diagnostics:
                    print(json.dumps({"request": trace, "status": 400, "error_kind": "inline_tools_limit"}), flush=True)
                hint = ("Клиентский поиск уже активен. Проверьте размеры встроенных схем."
                        if stats["client_tool_search"] else
                        "Codex не включил поиск инструментов. Сначала завершите активные задачи. "
                        "При запущенном GigaBridge перезапустите Codex и откройте чат заново.")
                return self.json_reply(400, {"error": {"type": "invalid_request_error",
                    "code": "inline_tools_limit", "param": "tools",
                    "message": (f"GigaBridge. В запросе {stats['tool_definitions']} описаний инструментов. "
                                f"Оценка объёма {stats['estimated_inline_bytes']} байт превышает лимит "
                                f"{max_inline_tools_bytes}. {hint} Запрос не отправлен в Cloud.ru.")}})
            try:
                port = backend_port.result(timeout=45) if isinstance(backend_port, Future) else backend_port
            except (CancelledError, FutureTimeout):
                return self.json_reply(503, {"error": {"type": "server_error", "code": "adapter_not_ready",
                    "message": "GigaBridge. Адаптер ещё не готов. Запрос не отправлен в Cloud.ru."}})
            conn = http.client.HTTPConnection(HOST, port, timeout=80)
            try:
                conn.request("POST", "/v1/responses", payload,
                             {"Authorization": "Bearer " + master, "Content-Type": "application/json"})
                response = conn.getresponse()
            except (OSError, http.client.HTTPException):
                conn.close()
                return self.send_error(502, "Local model adapter unavailable")
            try:
                print(json.dumps({"request": trace, "status": response.status}), flush=True)
                if sanitize_errors and response.status >= 400:
                    # Provider error bodies can quote prompts, parameters or connection details.
                    hint = {
                        401: "Проверьте ключ Cloud.ru и пересоздайте контейнер.",
                        403: "Проверьте доступ ключа Cloud.ru к GigaChat 4 708B.",
                        422: "Проверьте формат истории сообщений и вызовов инструментов.",
                        429: "Проверьте квоту и частоту запросов в Cloud.ru.",
                    }.get(response.status, "Проверьте доступность модели и настройки шлюза.")
                    return self.json_reply(response.status, {"error": {"type": "upstream_error",
                        "code": "adapter_error", "message": f"GigaBridge. HTTP {response.status}. {hint}"}})
                self.send_response(response.status)
                content_type = response.getheader("Content-Type", "application/json")
                self.send_header("Content-Type", content_type)
                self.send_header("Cache-Control", "no-store")
                self.end_headers()
                is_sse = "text/event-stream" in content_type
                stats = StreamShape("codex") if diagnostics and is_sse else None
                try:
                    for chunk in response_chunks(response, is_sse, "application/json" in content_type,
                                                 normalize_cache and response.status == 200, LIMIT):
                        if stats:
                            stats.feed(chunk)
                        self.wfile.write(chunk)
                        self.wfile.flush()
                finally:
                    if stats:
                        print(json.dumps({"request": trace, "events": stats.count}), flush=True)
            except (OSError, http.client.HTTPException):
                self.close_connection = True
            finally:
                conn.close()
    return Bridge

def read_key(path):
    if os.getenv("CLOUD_RU_API_KEY"):
        return os.environ["CLOUD_RU_API_KEY"]
    info = path.lstat()
    if not stat.S_ISREG(info.st_mode) or info.st_uid != os.getuid() or info.st_mode & 0o077:
        raise ValueError("Key file must be owned by you, a regular file and mode 600")
    for line in path.read_text().splitlines():
        name, _, value = line.strip().partition("=")
        if name == "CLOUD_RU_API_KEY":
            value = value.strip().strip("'\042")
            if value and not any(c.isspace() for c in value):
                return value
    raise ValueError("CLOUD_RU_API_KEY not set")

def private_prefix(state):
    state.mkdir(parents=True, mode=0o700, exist_ok=True)
    info = state.lstat()
    if not stat.S_ISDIR(info.st_mode) or info.st_uid != os.getuid() or info.st_mode & 0o077:
        raise ValueError("State directory must be owned by you and mode 700")
    path = state / "route"
    try:
        fd = os.open(path, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
        with os.fdopen(fd, "w") as f:
            f.write(secrets.token_hex(24))
    except FileExistsError:
        pass
    info = path.lstat()
    if not stat.S_ISREG(info.st_mode) or info.st_uid != os.getuid() or info.st_mode & 0o077:
        raise ValueError("Route file must be owned by you and mode 600")
    route = path.read_text().strip()
    if len(route) not in (32, 48) or any(c not in "0123456789abcdef" for c in route):
        raise ValueError("Invalid route")
    return "/giga-" + route + "/v1"

def adapter_ready(port, master):
    """Check the local model list without sending an inference request."""
    conn = http.client.HTTPConnection(HOST, port, timeout=2)
    try:
        conn.request("GET", "/v1/models", headers={"Authorization": "Bearer " + master})
        response = conn.getresponse()
        if response.status != 200:
            return False
        page = json.loads(response.read(256 * 1024))
        return (isinstance(page, dict) and isinstance(page.get("data"), list)
                and any(isinstance(m, dict) and m.get("id") == ALIAS for m in page["data"]))
    except (OSError, http.client.HTTPException, ValueError):
        return False
    finally:
        conn.close()

def ready(port, master, process=None):
    deadline = time.monotonic() + 40
    while time.monotonic() < deadline:
        if process is not None and process.poll() is not None:
            raise RuntimeError("LiteLLM exited before becoming ready")
        if adapter_ready(port, master):
            return
        time.sleep(.5)
    raise RuntimeError("LiteLLM did not become ready")

@contextmanager
def listening(address, prefix, master, diagnostics=False, **options):
    """Serve the catalog while the adapter starts. Only inference waits for its port."""
    backend = Future()
    handler = handler_for(prefix, backend, master, diagnostics, **options)
    with ThreadingHTTPServer(address, handler) as server:
        worker = threading.Thread(target=server.serve_forever, daemon=True)
        worker.start()
        try:
            print(f"GigaBridge catalog listening on port {server.server_port}.", flush=True)
            yield backend, worker
        finally:
            backend.cancel()
            server.shutdown()
            worker.join(timeout=2)

def start_adapter(args, name, master, env):
    spec = f"type=bind,source={ROOT / 'litellm.yaml'},target=/pilot/config.yaml,readonly"
    audit = []
    if args.upstream_diagnostics or args.assistant_tail_compat:
        audit = ["--mount", f"type=bind,source={ROOT / 'upstream_audit'},target=/pilot/audit,readonly",
                 "-e", "PYTHONPATH=/pilot/audit", "-e", "PYTHONDONTWRITEBYTECODE=1"]
    if args.upstream_diagnostics:
        out = args.state_dir / "upstream"
        out.mkdir(mode=0o700, exist_ok=True)
        info = out.lstat()
        if not stat.S_ISDIR(info.st_mode) or info.st_uid != os.getuid() or info.st_mode & 0o077:
            raise ValueError("Upstream diagnostic directory must be private")
        audit += ["--mount", f"type=bind,source={out},target=/pilot/audit-out",
                  "-e", "GIGABRIDGE_UPSTREAM_AUDIT_FILE=/pilot/audit-out/requests.jsonl"]
    if args.assistant_tail_compat:
        audit += ["-e", "GIGABRIDGE_ASSISTANT_TAIL_COMPAT=1"]
    subprocess.run(["docker", "run", "--rm", "-d", "--name", name, "--log-driver", "none",
                    "-p", HOST + "::4000", "-e", "CLOUD_RU_API_KEY", "-e", "LITELLM_MASTER_KEY",
                    "-e", "LITELLM_TELEMETRY", "--mount", spec, *audit, IMAGE, "--config",
                    "/pilot/config.yaml", "--port", "4000", "--host", "0.0.0.0"],
                   env=env, check=True, stdout=subprocess.DEVNULL)
    addr = subprocess.check_output(["docker", "port", name, "4000/tcp"], text=True).strip()
    host, port = addr.rsplit(":", 1)
    if host != HOST:
        raise RuntimeError("Backend was not bound to loopback")
    backend = int(port)
    ready(backend, master)
    return backend

def main():
    parser = argparse.ArgumentParser(description=__doc__)
    base = Path(os.environ.get("XDG_CONFIG_HOME", Path.home() / ".config")) / "gigabridge"
    parser.add_argument("--key-file", type=Path, default=base / ".env")
    parser.add_argument("--port", type=int, default=4080)
    parser.add_argument("--state-dir", type=Path, default=base)
    parser.add_argument("--diagnostics", action="store_true")
    parser.add_argument("--upstream-diagnostics", action="store_true",
                        help="Write Cloud.ru request shapes to the private state directory")
    parser.add_argument("--pin-model", action="store_true",
                        help="Route explicit client model slugs to the one configured 708B model")
    parser.add_argument("--legacy-model", help="Limit --pin-model to this one hidden legacy slug")
    parser.add_argument("--max-inline-tools-bytes", type=int, default=MAX_INLINE_TOOLS_BYTES,
                        help="Reject an oversized inline tool catalog before sending it to Cloud.ru")
    parser.add_argument("--raw-usage", action="store_true",
                        help="Pass split Cloud.ru usage counters through without including cached input")
    parser.add_argument("--show-url", action="store_true", help="Print the private local URL; do not share it")
    parser.add_argument("--assistant-tail-compat", action="store_true",
                        help="Disable new automatic tool calls for assistant-tail continuations")
    args = parser.parse_args()
    if args.legacy_model is not None and (not args.pin_model or not MODEL_SLUG.fullmatch(args.legacy_model)
                                           or not args.legacy_model[0].isalnum()):
        parser.error("--legacy-model requires --pin-model and a valid model ID")
    if args.max_inline_tools_bytes <= 0:
        parser.error("--max-inline-tools-bytes must be positive")
    prefix = private_prefix(args.state_dir)
    if args.show_url:
        print(f"http://{HOST}:{args.port}{prefix}")
        return
    master = "sk-" + secrets.token_hex(32)
    env = dict(os.environ, CLOUD_RU_API_KEY=read_key(args.key_file), LITELLM_MASTER_KEY=master,
               LITELLM_TELEMETRY="False")
    name = "gigabridge-" + secrets.token_hex(6)
    def stop(*_):
        raise SystemExit(0)
    signal.signal(signal.SIGTERM, stop)
    try:
        with listening((HOST, args.port), prefix, master, args.diagnostics,
                       pin_model=args.pin_model, legacy_model=args.legacy_model,
                       max_inline_tools_bytes=args.max_inline_tools_bytes,
                       normalize_cache=not args.raw_usage) as (backend, worker):
            backend.set_result(start_adapter(args, name, master, env))
            del env
            print("GigaBridge ready on loopback. Use --show-url to get the address.", flush=True)
            worker.join()
    finally:
        subprocess.run(["docker", "rm", "-f", name], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)

if __name__ == "__main__":
    main()
