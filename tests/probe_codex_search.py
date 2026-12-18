#!/usr/bin/env python3
"""Optional, local Codex CLI + synthetic stdio MCP test. No Cloud.ru, Docker or user profile."""
import argparse
import json
import os
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import threading

DESKTOP = Path("/Applications/ChatGPT.app/Contents/Resources/codex-cli/CodexCLI.app/Contents/MacOS/codex")
COUNT = 630
TARGET = "say_77"
SLUG = "giga4-708b"
LEGACY = "gpt-6.3-astra"
PROVIDER = "gigachat-4-708b"


def write_config(home, base, slug, *, desktop=False):
    """The desktop changes just the provider. Only the CLI profile needs a marker."""
    (home / "config.toml").write_text(f"""
model_provider = "{PROVIDER if desktop else 'openai'}"
model = "{LEGACY}"
model_reasoning_effort = "ultra"
web_search = "disabled"
[model_providers.{PROVIDER}]
name = "Local Fixture"
base_url = "{base}"
model_catalog_url = "{base}/models"
wire_api = "responses"
request_max_retries = 0
stream_max_retries = 0
[features]
apps = false
memories = false
""")
    (home / "gigabridge.config.toml").write_text(f"""
model_provider = "{PROVIDER}"
model = "{slug}"
model_reasoning_effort = "none"
[model_providers.{PROVIDER}]
experimental_bearer_token = "local-fixture"
""")


def add_mock_mcp(home, count=COUNT):
    with (home / "config.toml").open("a") as config:
        config.write(f"""
[mcp_servers.mock]
command = {json.dumps(sys.executable)}
args = ["-B", {json.dumps(str(Path(__file__).resolve()))}, "--mock-mcp", "{count}"]
required = true
default_tools_approval_mode = "approve"
""")


def mock_mcp(count):
    """Only the fixture MCP server can be auto-approved in this disposable profile."""
    for line in sys.stdin:
        msg = json.loads(line)
        if "id" not in msg:
            continue
        result = {}
        if msg["method"] == "initialize":
            result = {"protocolVersion": msg["params"]["protocolVersion"],
                      "capabilities": {"tools": {}}, "serverInfo": {"name": "mock", "version": "1"}}
        elif msg["method"] == "tools/list":
            result = {"tools": [
                {"name": f"say_{i}", "description": f"Output {i}. " + "Synthetic description. " * 16,
                 "inputSchema": {"type": "object", "properties": {"test": {"type": "string"}}}}
                for i in range(count)]}
        elif msg["method"] == "tools/call":
            params = msg["params"]
            ok = params.get("name") == TARGET and params.get("arguments") == {"test": "yes"}
            result = {"content": [{"type": "text", "text": "LOCAL_OK" if ok else "LOCAL_ERROR"}]}
        print(json.dumps({"jsonrpc": "2.0", "id": msg["id"], "result": result}), flush=True)


def reply_item(step):
    if step == 1:
        return {"type": "tool_search_call", "id": "ts1", "call_id": "c1", "status": "completed",
                "execution": "client", "arguments": {"query": TARGET, "limit": 1}}
    if step == 2:
        return {"type": "function_call", "id": "fc2", "call_id": "c2", "status": "completed",
                "namespace": "mcp__mock", "name": TARGET, "arguments": '{"test":"yes"}'}
    return {"type": "message", "id": "m3", "role": "assistant",
            "content": [{"type": "output_text", "text": "ok"}]}


class Fixture(BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def do_GET(self):
        if self.path.partition("?")[0] != "/v1/models":
            return self.send_error(404)
        self.server.loaded = True
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.end_headers()
        self.wfile.write(json.dumps({"models": self.server.models}).encode())

    def do_POST(self):
        if self.path != "/v1/responses":
            return self.send_error(404)
        req = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        self.server.requests.append(req)
        n = len(self.server.requests)
        item = reply_item(n if self.server.exercise_search else 3)
        total = getattr(self.server, "first_total", 6) if n == 1 else 6
        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.end_headers()
        for event in [
            {"type": "response.created", "response": {"id": f"r{n}"}},
            {"type": "response.output_item.added", "item": item},
            {"type": "response.output_item.done", "item": item},
            {"type": "response.completed", "response": {"id": f"r{n}",
                "usage": {"input_tokens": total - 1, "output_tokens": 1, "total_tokens": total}}}]:
            self.wfile.write(("data: " + json.dumps(event) + "\n\n").encode())


def run(binary, models, slug, exercise_search):
    with (tempfile.TemporaryDirectory() as tmp,
          ThreadingHTTPServer(("127.0.0.1", 0), Fixture) as server):
        server.models = models
        server.requests = []
        server.loaded = False
        server.exercise_search = exercise_search
        threading.Thread(target=server.serve_forever, daemon=True).start()
        home = Path(tmp)
        cwd = home / "empty"
        cwd.mkdir()
        base = f"http://127.0.0.1:{server.server_port}/v1"
        write_config(home, base, slug)
        add_mock_mcp(home)
        env = {"HOME": tmp, "CODEX_HOME": tmp, "TMPDIR": tmp,
               "PATH": os.environ["PATH"], "LANG": "en_US.UTF-8"}
        try:
            proc = subprocess.run([binary, "exec", "--profile", "gigabridge",
                                   "--skip-git-repo-check", "--sandbox", "read-only",
                                   "--json", "Synthetic discovery test."], cwd=cwd, env=env,
                                  stdin=subprocess.DEVNULL, capture_output=True, text=True, timeout=30)
        finally:
            server.shutdown()
        if proc.returncode or not server.loaded or not server.requests:
            raise RuntimeError(f"Codex exit={proc.returncode}, GET={server.loaded}, "
                               f"POST={len(server.requests)}. Check the CLI version and MCP settings.")
        requests = server.requests
        window = next(
            obj["payload"]["info"]["model_context_window"]
            for rollout in home.glob("sessions/**/*.jsonl") for line in rollout.open()
            if (obj := json.loads(line)).get("payload", {}).get("type") == "token_count"
            and obj["payload"].get("info"))
        if window != 950_000:
            raise AssertionError(f"Unexpected effective context window: {window}")
        if requests[0]["model"] != slug:
            raise AssertionError("Codex changed the requested slug")
        if requests[0].get("reasoning", {}).get("effort") != "none":
            raise AssertionError("CLI profile inherited the global reasoning effort")
        tools = requests[0]["tools"]
        size = len(json.dumps(tools, ensure_ascii=False, separators=(",", ":")).encode())
        direct = sum(len(t.get("tools", [])) for t in tools if t.get("name") == "mcp__mock")
        print(f"{slug}  window={window}  first tools={size} bytes  inline MCP={direct}  POST={len(requests)}")
        if not exercise_search:
            if direct != COUNT:
                raise AssertionError("Unexpected baseline. Inspect your Codex version.")
            return size
        if len(requests) != 3 or direct or not any(
                t["type"] == "tool_search" and t.get("execution") == "client" for t in tools):
            raise AssertionError("Expected local tool discovery with three requests")
        out = next(x for x in requests[1]["input"] if x["type"] == "tool_search_output")
        group, = out["tools"]
        tool, = group["tools"]
        if (out["call_id"] != "c1" or out["execution"] != "client" or group["name"] != "mcp__mock"
                or tool["name"] != TARGET or not tool.get("defer_loading")):
            raise AssertionError("Unexpected discovery result")
        if not any(x.get("call_id") == "c2" and "LOCAL_OK" in str(x.get("output"))
                   for x in requests[2]["input"]):
            raise AssertionError("Synthetic MCP invocation did not return LOCAL_OK")
        return size


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--codex", default=str(DESKTOP) if DESKTOP.is_file() else "codex")
    parser.add_argument("--legacy", action="store_true", help="Also test an old client slug")
    parser.add_argument("--catalog", type=Path, help="Optional local JSON catalog. No URL.")
    args = parser.parse_args()
    binary = shutil.which(args.codex)
    if not binary:
        parser.error("Codex CLI not found. Use --codex PATH")
    if args.catalog:
        models = json.loads(args.catalog.read_text())["models"]
    else:
        sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
        from gigabridge import catalog
        models = catalog(LEGACY if args.legacy else None)["models"]
    primary = next(m for m in models if m["slug"] == SLUG)
    baseline = run(binary, [dict(primary, supports_search_tool=False)], SLUG, False)
    for slug in ([SLUG, LEGACY] if args.legacy else [SLUG]):
        if run(binary, models, slug, True) >= baseline:
            raise AssertionError("Search did not reduce the tool catalog")
    print("PASS: local Codex → client tool search → synthetic MCP → LOCAL_OK")


if __name__ == "__main__":
    if sys.argv[1:2] == ["--mock-mcp"]:
        mock_mcp(int(sys.argv[2]) if len(sys.argv) == 3 else COUNT)
    else:
        main()
