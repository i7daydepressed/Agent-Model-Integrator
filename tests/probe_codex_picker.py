#!/usr/bin/env python3
"""Exercise Desktop's app-server catalog after runtime feature updates, entirely on loopback."""
import argparse
import contextlib
import io
import itertools
import json
import os
import queue
import subprocess
import sys
import tempfile
import threading
from http.server import ThreadingHTTPServer
from pathlib import Path
from unittest.mock import patch

from probe_codex_search import DESKTOP, LEGACY, PROVIDER, SLUG, Fixture, add_mock_mcp, write_config

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from gigabridge import handler_for


def rpc_client(proc, notifications):
    inbox = queue.Queue()
    ids = itertools.count()

    def read():
        try:
            for line in proc.stdout:
                message = json.loads(line)
                if message.get("method") in ("turn/completed", "thread/tokenUsage/updated"):
                    notifications.put(message)
                elif "id" in message:
                    inbox.put(message)
        finally:
            inbox.put(None)

    threading.Thread(target=read, daemon=True).start()

    def call(method, params=None):
        msg = {"method": method}
        if params is not None:
            msg.update(id=next(ids), params=params)
        proc.stdin.write(json.dumps(msg) + "\n")
        proc.stdin.flush()
        if params is None:
            return
        while True:
            reply = inbox.get(timeout=10)
            if reply is None:
                raise RuntimeError(f"Codex closed stdout during {method}")
            if reply.get("id") == msg["id"] and "method" not in reply:
                if "error" in reply:
                    raise RuntimeError(f"{method} failed: {reply['error']['code']}")
                return reply["result"]

    call("initialize", {"clientInfo": {"name": "Codex Desktop", "version": "1.0"},
                        "capabilities": {"experimentalApi": True}})
    call("initialized")
    return call


def check_catalog(call):
    # A plain model/list at startup misses the feature update sent by the app.
    for enabled in (False, True, False):
        change = {"api_key_model_discovery": enabled}
        result = call("experimentalFeature/enablement/set", {"enablement": change})
        if result["enablement"].get("api_key_model_discovery") is not enabled:
            raise AssertionError("The app-server did not accept the feature update")
        for options in ({"includeHidden": True}, {"modelProvider": PROVIDER}, {}):
            page = call("model/list", {"cursor": None, "limit": 100, **options})
            visible = [m for m in page["data"] if not m["hidden"]]
            if len(visible) != 1 or page["nextCursor"] is not None:
                raise AssertionError(f"discovery={enabled}, {options}: {len(visible)} visible models")
            model = visible[0]
            efforts = [e["reasoningEffort"] for e in model["supportedReasoningEfforts"]]
            if (model["model"], model["displayName"], model["isDefault"],
                    model["defaultReasoningEffort"], efforts) != (SLUG, "GigaChat 4 708B", True, "none", ["none"]):
                raise AssertionError("Unexpected model, default or reasoning options")
        print(f"discovery={enabled}  visible=1  {model['displayName']}  effort={efforts[0]}")

    return model


def exercise(proc, cwd, adapter, missing):
    notifications = queue.Queue()
    call = rpc_client(proc, notifications)
    if missing:
        call("experimentalFeature/enablement/set", {"enablement": {"api_key_model_discovery": False}})
        model = {"model": SLUG, "defaultReasoningEffort": "none"}
    else:
        model = check_catalog(call)
    thread = call("thread/start", {"cwd": cwd, "ephemeral": True, "sandbox": "read-only",
                                   "modelProvider": PROVIDER, "model": model["model"],
                                   "config": {"model_reasoning_effort": model["defaultReasoningEffort"]}})
    if (thread["modelProvider"], thread["model"], thread["reasoningEffort"]) != (PROVIDER, SLUG, "none"):
        raise AssertionError("New thread inherited the previous model or effort")

    # Observe the first *turn*, including client tool selection. A successful
    # model/list or thread/start alone does not establish this.
    with contextlib.redirect_stdout(io.StringIO()) as logs:
        call("turn/start", {"threadId": thread["thread"]["id"],
                            "input": [{"type": "text", "text": "Synthetic local test", "text_elements": []}]})
        window = None
        while True:
            event = notifications.get(timeout=15)
            if event["method"] == "turn/completed":
                status = event["params"]["turn"]["status"]
                break
            window = event["params"]["tokenUsage"]["modelContextWindow"]
    records = [json.loads(line) for line in logs.getvalue().splitlines()]
    shape = next(row["shape"] for row in records if "shape" in row)
    print(f"catalog={'missing' if missing else 'available'}  definitions={shape['tool_definitions']}  "
          f"bytes={shape['tools_bytes']}  search={shape['client_tool_search']}  forwarded={len(adapter.requests)}")
    if missing:
        if (adapter.requests or status != "failed" or shape["client_tool_search"] or
                not any(row.get("error_kind") == "inline_tools_limit" for row in records)):
            raise AssertionError("Expected a local refusal before forwarding the full catalog")
    elif (status != "completed" or window != 950_000 or not shape["client_tool_search"] or
          shape["tool_definitions"] >= 643 or len(adapter.requests) != 3 or
          not any("LOCAL_OK" in str(x.get("output")) for x in adapter.requests[-1]["input"])):
        raise AssertionError(f"Client tool discovery did not complete, window={window}, status={status}")

    if not missing:
        with contextlib.redirect_stdout(io.StringIO()):
            check_compaction(call, notifications, cwd, adapter)
        print("PASS: synthetic usage 257999 → regular turn, 258000 → summary then turn, window=950000")


def check_compaction(call, notifications, cwd, adapter):
    """Vary the first reply's usage and let Codex decide whether to summarize."""
    adapter.exercise_search = False
    for total in (257_999, 258_000):
        adapter.requests.clear()
        adapter.first_total = total
        thread = call("thread/start", {"cwd": cwd, "ephemeral": True, "sandbox": "read-only",
                                       "modelProvider": PROVIDER, "model": SLUG,
                                       "config": {"model_reasoning_effort": "none"}})
        thread_id = thread["thread"]["id"]
        for text in ("fixture_first", "fixture_second"):
            call("turn/start", {"threadId": thread_id,
                                "input": [{"type": "text", "text": text, "text_elements": []}]})
            usage = []
            while True:
                event = notifications.get(timeout=15)
                if event["params"]["threadId"] != thread_id:
                    continue
                if event["method"] == "turn/completed":
                    if event["params"]["turn"]["status"] != "completed":
                        raise AssertionError("Synthetic compaction turn failed")
                    break
                info = event["params"]["tokenUsage"]
                usage.append((info["modelContextWindow"], info["last"]["totalTokens"]))
            if text == "fixture_first" and (950_000, total) not in usage:
                raise AssertionError("Client did not receive the expected window and usage")
        requests = adapter.requests
        if len(requests) != (3 if total == 258_000 else 2) or "fixture_second" not in str(requests[-1]["input"]):
            raise AssertionError(f"Unexpected compaction behavior at {total} tokens")
        if total == 258_000 and (requests[1].get("tools") or "fixture_second" in str(requests[1]["input"])
                                or "summary" not in str(requests[1]["input"]).lower()):
            raise AssertionError("Expected a summary request before the second turn")


@patch.dict(os.environ, GIGABRIDGE_AUTO_COMPACT_TOKEN_LIMIT="258000")
def run(binary, missing):
    with (tempfile.TemporaryDirectory() as tmp,
          ThreadingHTTPServer(("127.0.0.1", 0), Fixture) as adapter):
        adapter.requests = []
        adapter.exercise_search = True
        handler = handler_for("/fixture/v1", adapter.server_port, "unused", True, pin_model=True, legacy_model=LEGACY)
        if missing:
            handler.do_GET = lambda self: self.send_error(404)
        with ThreadingHTTPServer(("127.0.0.1", 0), handler) as bridge:
            write_config(Path(tmp), f"http://127.0.0.1:{bridge.server_port}/fixture/v1", SLUG, desktop=True)
            # 643 artificial MCP functions plus 16 built-ins on the tested Desktop version.
            add_mock_mcp(Path(tmp), 643)
            env = {"HOME": tmp, "CODEX_HOME": tmp, "TMPDIR": tmp, "PATH": os.environ["PATH"],
                   "LANG": "en_US.UTF-8"}
            command = [binary, "-c", "features.code_mode_host=true", "app-server", "--listen", "stdio://",
                       "-c", "features.statsig_gates=true", "-c", "features.secret_auth_storage=true"]
            with subprocess.Popen(command, cwd=tmp, env=env, text=True, stdin=subprocess.PIPE,
                                  stdout=subprocess.PIPE, stderr=subprocess.DEVNULL) as proc:
                for server in (bridge, adapter):
                    threading.Thread(target=server.serve_forever, args=(.05,), daemon=True).start()
                try:
                    exercise(proc, tmp, adapter, missing)
                finally:
                    proc.terminate()
                    try:
                        proc.wait(timeout=5)
                    except subprocess.TimeoutExpired:
                        proc.kill()
                    bridge.shutdown()
                    adapter.shutdown()


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--codex", default=str(DESKTOP) if DESKTOP.is_file() else "codex")
    args = parser.parse_args()
    run(args.codex, missing=True)
    run(args.codex, missing=False)
    print("PASS: oversized fallback stopped locally, working catalog → search → mock MCP → LOCAL_OK")
