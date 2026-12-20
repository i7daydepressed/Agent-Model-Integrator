"""Запускается внутри закрытой сети. Сохраняет размеры, времена и признаки результата."""

import http.client
import json
import socket
from urllib.parse import urlsplit
import time

from ami_regression_cases import external_event

ALIAS = "giga4-708b"
MARKER = b"ami-internal-synthetic-diagnostic"
NAMESPACE = "mcp__mock"


def dump(data):
    return json.dumps(data, ensure_ascii=False, separators=(",", ":")).encode()


def schema(key):
    return {
        "type": "object",
        "required": [key],
        "properties": {key: {"type": "string"}},
        "additionalProperties": False,
    }


def tool(name="get_value", field="key"):
    return dict(
        type="function", name=name, description="Return the requested test number.", parameters=schema(field)
    )


def search():
    return dict(
        type="tool_search",
        execution="client",
        description="Find a tool by keyword",
        parameters=schema("query"),
    )


def named(count):
    return {
        "type": "namespace",
        "name": NAMESPACE,
        "description": "Only fixture tools. " * 10,
        "tools": [
            dict(tool("say_" + str(i), "test"), description="Synthetic fixture. " * 17) for i in range(count)
        ],
    }


def request(mode="TEXT", **opts):
    message = dict(role="user", content="AMI_CASE_" + mode + " respond.")
    obj = dict(
        model=ALIAS,
        stream=True,
        input=[message],
        max_output_tokens=512,
        store=False,
        reasoning={"effort": "none"},
    )
    if mode == "LONG":
        obj["input"] = [dict(role="user", content="AMI_CASE_TEXT " + ("Лаборатория. " * 5000))]
    if mode == "TOOLS":
        obj.update(tools=[named(12), search()], tool_choice="auto")
    if mode == "OVER":
        obj.update(tools=[named(659)], tool_choice="auto")
    if mode == "CALL":
        obj.update(tools=[tool()], tool_choice="required")
    if mode == "SEARCH":
        obj.update(tools=[search()], tool_choice="required")
    if mode == "TAIL":
        obj["input"].append(dict(role="assistant", content="continued"))
        obj.update(tools=[tool()], tool_choice="auto")
    obj.update(opts)
    return obj


def exchange(base_url, data=None, *, endpoint="/responses", headers=None, cancel=False, inspect=True):
    target = urlsplit(base_url)
    if target.hostname != "127.0.0.1" or target.scheme != "http":
        raise ValueError("Ожидался локальный адрес")
    conn = http.client.HTTPConnection("127.0.0.1", target.port, timeout=18)
    start = time.perf_counter_ns()
    result = {
        "status": 0,
        "bytes": 0,
        "first_ms": None,
        "end_ms": None,
        "frames": 0,
        "done": 0,
        "failed": False,
        "leak": False,
        "text": "",
        "calls": [],
        "usage": {},
        "sequence_ok": True,
    }
    sent = {"Host": target.netloc, "Content-Type": "application/json"}
    if headers:
        sent.update(headers)

    def elapsed():
        return round((time.perf_counter_ns() - start) / 1e6, 4)

    try:
        conn.request("POST" if data else "GET", target.path + endpoint, data, sent)
        res = conn.getresponse()
        result["status"] = res.status
        result["web_unavailable"] = res.getheader("X-AMI-Unavailable-Tools") == "web_search"
        result["headers_ms"] = elapsed()
        if res.status != 200 or "text/event-stream" not in res.getheader("Content-Type", ""):
            raw = res.read()
            result["bytes"] = len(raw)
            result["leak"] = MARKER in raw
            if res.status == 200:
                obj = json.loads(raw)
                if endpoint == "/models":
                    mod = obj["models"][0]
                    result["catalog"] = (
                        mod["slug"] == ALIAS
                        and mod["supports_search_tool"]
                        and mod["context_window"] * mod["effective_context_window_percent"] // 100 == 950000
                        and mod["auto_compact_token_limit"] == 258000
                        and mod["default_reasoning_level"] == "none"
                    )
                else:
                    result["text"] = "".join(
                        c["text"] for item in obj.get("output", []) for c in item.get("content", [])
                    )
                    result["done"] = int(obj.get("status") == "completed")
            return result
        sequence = -1
        for line in res:
            result["bytes"] += len(line)
            if not line.startswith(b"data:"):
                continue
            if MARKER in line:
                result["leak"] = True
            raw = line[5:].strip()
            if not raw or raw == b"[DONE]":
                continue
            event = json.loads(raw)
            kind = event.get("type", "")
            result["frames"] += 1
            if inspect and "sequence_number" in event:
                result["sequence_ok"] &= event["sequence_number"] > sequence
                sequence = event["sequence_number"]
            if kind == "response.output_text.delta":
                if result["first_ms"] is None:
                    result["first_ms"] = elapsed()
                result["text"] += event.get("delta", "")
                if cancel:
                    conn.sock and conn.sock.shutdown(socket.SHUT_RDWR)
                    res.close()
                    break
            elif kind == "response.output_item.done":
                item = event.get("item", {})
                if item.get("type", "").endswith("_call"):
                    result["calls"].append(
                        {
                            k: v
                            for k, v in item.items()
                            if k
                            in ("type", "name", "namespace", "call_id", "arguments", "execution", "status")
                        }
                    )
                    if result["first_ms"] is None:
                        result["first_ms"] = elapsed()
            elif kind == "response.completed":
                reply = event.get("response", {})
                result["done"] += int(reply.get("status", "completed") == "completed")
                if inspect:
                    result["usage"] = reply.get("usage") or {}
                result["complete_ms"] = elapsed()
            elif kind in ("response.failed", "response.incomplete", "error"):
                result["failed"] = True
        return result
    except (OSError, ValueError, http.client.HTTPException) as exc:
        result["exception"] = type(exc).__name__
        return result
    finally:
        result["end_ms"] = elapsed()
        conn.close()


def correct_text(r, expected):
    return (
        r["status"] == 200
        and r["done"] == 1
        and not r["failed"]
        and not r["leak"]
        and r["text"] == expected
        and not r["calls"]
        and not r.get("exception")
    )


def run_tests(base_url, fixture_stats):
    checks = {}

    def do(name, payload, verify, **kwargs):
        before = fixture_stats()["requests"]
        r = exchange(base_url, dump(payload) if payload else None, **kwargs)
        after = fixture_stats()
        delta = after["requests"] - before
        mini = {k: v for k, v in r.items() if k not in ("calls", "text", "usage")}
        mini.update(passed=bool(verify(r)) and r["sequence_ok"], requests=delta)
        if r.get("usage"):
            mini["tokens"] = [r["usage"].get(k) for k in ("input_tokens", "output_tokens", "total_tokens")]
            mini["cache"] = (r["usage"].get("input_tokens_details") or {}).get("cached_tokens")
        if delta:
            mini["upstream"] = after["last"]
        if delta and name in (
            "host",
            "origin",
            "over",
            "wrong_model",
            "override",
            "large_search_result",
            "orphan",
        ):
            mini["passed"] = False
        if name in (
            "conflicting_names",
            "unpaired_duplicate",
            "wrong_kind",
            "oversize_body",
            "unknown_input",
        ):
            mini["passed"] &= delta == 0
        if name in ("desktop_default", "desktop_detailed"):
            mini["passed"] &= delta == 1 and after["last"]["tools"] == 2
        if name in ("forced_web", "required_web", "invalid_web"):
            mini["passed"] &= delta == 0 and r["status"] == 400
        if name == "rate":
            mini["passed"] &= delta == 1 and r["status"] == 429
        if name == "tail":
            mini["passed"] &= after["last"]["choice"] == "none"
        if name == "tools":
            mini["passed"] &= after["last"]["tools"] == 13
        if name in [
            "text",
            "tools",
            "many",
            "long",
            "unicode",
            "tail",
            "slow",
            "cache",
            "call",
            "result",
            "quote_call",
            "quote_result",
            "search",
            "loaded",
            "mcp_result",
            "json",
        ]:
            mini["passed"] &= delta == 1 and after["last"]["stripped"]
        checks[name] = mini
        return r

    def ok(r):
        return correct_text(r, "43")

    def reject(r):
        return 400 <= r["status"] < 500 and not r["leak"]

    def closed(r):
        return not r["done"] and not r["leak"] and (r["failed"] or 400 <= r["status"] < 600)

    def fn_ok(kind, cid, name, args, namespace=None):
        def validate(r):
            if r["done"] != 1 or r["failed"] or len(r["calls"]) != 1:
                return False
            c = r["calls"][0]
            a = c.get("arguments")
            if isinstance(a, str):
                try:
                    a = json.loads(a)
                except ValueError:
                    return False
            return (
                c.get("type") == kind
                and c.get("call_id") == cid
                and c.get("name") == name
                and a == args
                and c.get("namespace") == namespace
            )

        return validate

    do("catalog", None, lambda r: r.get("catalog"), endpoint="/models")
    do("host", None, reject, endpoint="/models", headers={"Host": "example.invalid"})
    do("origin", None, reject, endpoint="/models", headers={"Origin": "https://example.invalid"})
    do("wrong_model", request(model="other"), reject)
    do("override", request(api_base="http://upstream:19090/unused"), reject)
    do("over", request("OVER"), reject)
    do("text", request(), lambda r: ok(r) and not r["web_unavailable"])
    web = dict(type="web_search", external_web_access=False)
    for name, live, summary in (("desktop_default", False, "auto"), ("desktop_detailed", True, "detailed")):
        desktop = request(
            tools=[tool(), search(), dict(web, external_web_access=live)],
            tool_choice="auto",
            reasoning={"effort": "none", "summary": summary},
        )
        do(name, desktop, lambda r: ok(r) and r["web_unavailable"])
    do("forced_web", request(tools=[web], tool_choice={"type": "web_search"}), reject)
    do("required_web", request(tools=[tool(), web], tool_choice="required"), reject)
    do("invalid_web", request(tools=[dict(web, external_web_access="false")]), reject)
    do("unicode", request("UNICODE"), lambda r: correct_text(r, "ёж и снег ❄"))
    do("json", request(stream=False), ok)
    do("long", request("LONG"), ok)
    do("tools", request("TOOLS"), ok)
    do("many", request("MANY"), lambda r: correct_text(r, "я" * 64))
    do("slow", request("SLOW"), lambda r: ok(r) and r["end_ms"] - r["first_ms"] > 170)
    do(
        "cache",
        request("CACHE"),
        lambda r: ok(r) and r["usage"].get("input_tokens") == 27 and r["usage"].get("total_tokens") == 30,
    )
    do("tail", request("TAIL"), ok)
    body = request("CALL")
    call = do("call", body, fn_ok("function_call", "c3", "get_value", {"key": "fixture"}))
    if checks["call"]["passed"]:
        body["input"].extend(call["calls"] + [dict(type="function_call_output", call_id="c3", output="42")])
        body["tool_choice"] = "none"
        do("result", body, lambda r: correct_text(r, "42"))
    # после цитаты разрешение на отдельный вызов задает клиент в новом запросе
    body = request("CALL", tool_choice="auto")
    body["input"].extend([external_event(), dict(role="user", content="Вызови get_value с key=fixture")])
    call = do("quote_call", body, fn_ok("function_call", "c3", "get_value", {"key": "fixture"}))
    if checks["quote_call"]["passed"]:
        body["input"].extend(call["calls"] + [dict(type="function_call_output", call_id="c3", output="42")])
        body["tool_choice"] = "none"
        do("quote_result", body, lambda r: correct_text(r, "42"))

    body = request("SEARCH")
    lookup = do("search", body, fn_ok("tool_search_call", "c1", None, {"query": "say_77", "limit": 1}))
    if checks["search"]["passed"]:
        fn = dict(tool("say_77", "test"), defer_loading=True)
        group = {"type": "namespace", "name": NAMESPACE, "description": "A fixture.", "tools": [fn]}
        found = dict(
            type="tool_search_output", status="completed", execution="client", call_id="c1", tools=[group]
        )
        body["input"].extend(lookup["calls"] + [found])
        body["tool_choice"] = "auto"
        loaded = do("loaded", body, fn_ok("function_call", "c2", "say_77", {"test": "yes"}, NAMESPACE))
        if checks["loaded"]["passed"]:
            body["input"].extend(
                loaded["calls"] + [dict(type="function_call_output", call_id="c2", output="LOCAL_OK")]
            )
            do("mcp_result", body, lambda r: correct_text(r, "LOCAL_OK"))
        # старый лимит на tools не учитывает загруженные схемы, пришедшие внутри input
        stress = request("SEARCH")
        stress["input"].extend(lookup["calls"] + [dict(found, tools=[named(659)])])
        do("large_search_result", stress, reject)
    orphan = request()
    orphan["input"].append(dict(type="function_call_output", call_id="missing", output="42"))
    do("orphan", orphan, reject)
    for mode in ("ERR", "CUT", "BAD", "ABORT", "EMPTY", "MISS", "RATE"):
        do(mode.lower(), request(mode), closed)
    do("input_string", request(input="AMI_CASE_TEXT hello"), ok)
    parts = [
        {"type": "message", "role": "developer", "content": [{"type": "input_text", "text": "Test."}]},
        {
            "type": "message",
            "role": "user",
            "content": [{"type": "input_text", "text": "AMI_CASE_TEXT hello"}],
        },
    ]
    do("parts", request(instructions="Lab.", input=parts), ok)
    do("conflicting_names", request(tools=[named(1), tool(NAMESPACE + "__say_0")]), reject)
    do("unknown_input", request(input=[{"type": "not_supported", "data": "test"}]), reject)
    do(
        "oversize_body",
        request(input="x" * (12 * 1024 * 1024 + 1)),
        lambda r: not r["done"] and (reject(r) or r.get("exception") == "BrokenPipeError"),
    )

    def good_pair(r):
        if r["done"] != 1 or r["failed"] or r["leak"] or len(r["calls"]) != 2:
            return False
        try:
            return all(
                c["name"] == "get_value"
                and c["call_id"] == cid
                and json.loads(c["arguments"]) == {"key": key}
                for c, cid, key in zip(r["calls"], ["p1", "p2"], ["first", "second"])
            )
        except (KeyError, ValueError, TypeError):
            return False

    do("pair", request("PAIR", tools=[tool()]), good_pair)
    paired = request("PAIRED", tools=[tool()])
    paired["input"].extend(
        [
            dict(type="function_call", name="get_value", arguments=dump({"key": key}).decode(), call_id=cid)
            for cid, key in [("p1", "first"), ("p2", "second")]
        ]
    )
    paired["input"].extend(
        [dict(type="function_call_output", call_id=cid, output="42") for cid in ["p2", "p1"]]
    )
    do("reversed", paired, lambda r: correct_text(r, "PAIRED"))
    do("unpaired_duplicate", dict(paired, input=paired["input"] + [paired["input"][-1]]), reject)
    wrong = paired["input"][:-1] + [dict(type="tool_search_output", call_id="p1", tools=[])]
    do("wrong_kind", dict(paired, input=wrong), reject)
    for mode in ("BADCALL", "UNKNOWN", "DUPLICATE"):
        do(mode.lower(), request(mode, tools=[tool()]), lambda r: closed(r) and not r["calls"])
    for mode in ("BROKEN", "NOFINISH"):
        do(mode.lower(), request(mode), closed)
    varied = "".join(f"{number:04}" + "я" * 2046 for number in range(100))
    do(
        "wide",
        request("WIDE", max_output_tokens=262144),
        lambda r: correct_text(r, "4" + varied + "3") and r["frames"] >= 102,
    )
    do(
        "big_stream",
        request("BURST", max_output_tokens=262144),
        lambda r: correct_text(r, "4" + "я" * (2048 * 100) + "3") and r["frames"] >= 102,
    )
    before = fixture_stats()
    exchange(base_url, dump(request("CANCEL")), cancel=True)
    time.sleep(1.15)
    after = fixture_stats()
    checks["cancel"] = {
        "passed": after["disconnected"] > before["disconnected"],
        "requests": after["requests"] - before["requests"],
    }
    failed = [f"{name} HTTP {r.get('status')}" for name, r in checks.items() if not r["passed"]]
    if failed:
        raise AssertionError("Responses: " + ", ".join(failed))
    return checks
