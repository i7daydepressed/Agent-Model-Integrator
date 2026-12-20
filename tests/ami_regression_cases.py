"""Дополнительные проверки Responses на изолированной копии AMI и имитаторе."""

import http.client
import json
from urllib.parse import urlsplit


DIAGNOSTIC = "ami-fixture-diagnostic-006"
HEADER_MARK = "ami-fixture-header-006"
PRIVATE_ARGUMENT = "ami-fixture-argument-006"
PARTIAL = "первый фрагмент"
EXTERNAL_ID = "fco_01234567-89ab-4def-8123-456789abcdef"
SOURCE_ID = "11111111-2222-4333-8444-555555555555"
NOTE_MARKER = "AMI-NOTE-27"
NOTE_TEXT = f'  Заметка "Образец" {NOTE_MARKER}.\r\nСравниваем 3 < 4 && 4 > 1.  '

PRIVATE_MARKERS = (
    DIAGNOSTIC, HEADER_MARK, PRIVATE_ARGUMENT, EXTERNAL_ID, SOURCE_ID, NOTE_MARKER,
    "ami-internal-synthetic-diagnostic", "Образец", "Сравниваем 3", "codex_delegation",
)
TERMINALS = {"response.completed", "response.incomplete", "response.failed", "error", "response.error"}


def _wire(value):
    return json.dumps(value, ensure_ascii=False, separators=(",", ":")).encode("utf-8")


def _discovery_ok(data):
    # два результата поиска возвращают одну и ту же схему
    names = [entry["function"]["name"] for entry in data.get("tools", [])]
    results = [row.get("tool_call_id") for row in data["messages"] if row.get("role") == "tool"]
    return sorted(names) == ["mcp__reg__get_value", "tool_search"] and results == ["s0", "s1"]


def external_event(**changes):
    event = {
        "type": "function_call_output",
        "namespace": "codex_app",
        "name": "send_message_to_thread",
        "id": EXTERNAL_ID,
        "output": f"<codex_delegation>\n  <source_thread_id>{SOURCE_ID}</source_thread_id>\n"
                  f"  <input>{NOTE_TEXT}</input>\n</codex_delegation>",
    }
    return dict(event, **changes)


def _quoted_once(data, last):
    warning, *messages = data["messages"]
    if warning.get("role") != "system" or "злоумышленниками" not in warning.get("content", ""):
        return False
    if len(messages) != 3 or [m["role"] for m in messages] != ["user", "assistant", "user"]:
        return False
    content = messages[1].get("content", "")
    prefix, _, quoted = content.partition("\n")
    if "Цитата из другого чата" not in prefix or json.loads(quoted) != NOTE_TEXT:
        return False
    for marker in (EXTERNAL_ID, SOURCE_ID, "codex_delegation", "internal_chat_message_metadata", PRIVATE_ARGUMENT):
        if marker.encode() in _wire(data):
            return False
    if last:
        prompt = messages[-1]["content"]
        return (data["tool_choice"] == "none" and prompt.startswith("Служебная отметка AMI.")
                and "Ответь по существу" in prompt and "уточняющий вопрос" in prompt)
    return data["tool_choice"] == "auto" and messages[-1]["content"] == "Следующий вопрос"


def handle_regression(handler, mode, data):
    """Вызывать после проверки авторизации и разбора режима, до фильтра режимов."""
    if mode not in {
        "REG_NOTE",
        "REG_NOTE_LAST",
        "REG_NOTE_COLLISION",
        "REG_LATE_ERROR",
        "REG_CALL_ERROR",
        "REG_AUTH",
        "REG_DENIED",
        "REG_DISCOVERED",
        "REG_CHOICE_NONE",
        "REG_EVENT_ERROR",
        "REG_REUSED",
        "REG_SURROGATE",
        "REG_DUP_ARG",
        "REG_BROKEN_USAGE",
        "REG_OUTPUT_LIMIT",
    }:
        return False

    status = {"REG_AUTH": 401, "REG_DENIED": 403}.get(mode, 200)
    error = {"error": {"type": "invalid_request_error", "message": DIAGNOSTIC}}
    stream = status == 200
    handler.send_response(status)
    handler.send_header("Content-Type", "text/event-stream" if stream else "application/json")
    handler.send_header("X-Fixture-Diagnostic", HEADER_MARK)
    handler.send_header("Connection", "close")
    handler.close_connection = True
    handler.end_headers()
    if not stream:
        handler.wfile.write(_wire(error))
        return True

    def send(frame):
        handler.wfile.write(b"data: " + _wire(frame) + b"\n\n")

    def chunk(delta, reason=None):
        send(
            {
                "object": "chat.completion.chunk",
                "model": data["model"],
                "id": "chatcmpl-reg",
                "created": 1797590000,
                "choices": [{"index": 0, "delta": delta, "finish_reason": reason}],
            }
        )

    send_call = mode in {"REG_CALL_ERROR", "REG_CHOICE_NONE", "REG_REUSED", "REG_SURROGATE", "REG_DUP_ARG"}
    if send_call:
        command = {
            "index": 0,
            "id": "reg_call",
            "type": "function",
            "function": {"name": "get_value", "arguments": _wire({"key": PRIVATE_ARGUMENT}).decode()},
        }
        if mode == "REG_SURROGATE":
            command["function"]["arguments"] = r'{"key":"\ud800"}'
        if mode == "REG_DUP_ARG":
            command["function"]["arguments"] = '{"key":1,"key":2}'
        chunk({"role": "assistant", "tool_calls": [command]})
    elif mode == "REG_OUTPUT_LIMIT":
        # id, имя и аргументы вместе на один байт больше предела, каждый кадр меньше предела
        identifier, name = "limit_id", "get_value"
        chunk({"tool_calls": [{"index": 0, "id": identifier, "type": "function", "function": {"name": name}}]})
        length = 1024 * 1024 + 1 - len(identifier) - len(name)
        prefix = '{"key":"' + PRIVATE_ARGUMENT
        arguments = prefix + "a" * (length - len(prefix) - 2) + '"}'
        for offset in range(0, len(arguments), 65536):
            part = arguments[offset:offset + 65536]
            chunk({"tool_calls": [{"index": 0, "function": {"arguments": part}}]})
        send_call = True
    elif mode == "REG_NOTE_COLLISION":
        # коллизия во второй команде не должна выпустить первую
        for index, identifier in enumerate(("first_call", EXTERNAL_ID)):
            chunk({"tool_calls": [{"index": index, "id": identifier, "type": "function",
                                   "function": {"name": "get_value", "arguments": "{}"}}]})
        send_call = True
    elif mode in ("REG_NOTE", "REG_NOTE_LAST"):
        ok = _quoted_once(data, mode == "REG_NOTE_LAST")
        chunk({"role": "assistant", "content": "MATCH" if ok else "CHANGED"})
    elif mode == "REG_EVENT_ERROR":
        handler.wfile.write(b"event: error\n")
        chunk({"role": "assistant", "content": DIAGNOSTIC})
    elif mode == "REG_DISCOVERED":
        chunk({"role": "assistant", "content": "MATCH" if _discovery_ok(data) else "CHANGED"})
    else:
        chunk({"role": "assistant", "content": PARTIAL})

    if mode in {"REG_LATE_ERROR", "REG_CALL_ERROR"}:
        # модель завершает поток после своей ошибки, отправить успех уже нельзя
        send(error)
    else:
        chunk({}, "tool_calls" if send_call else "stop")
        total = 25 if mode == "REG_BROKEN_USAGE" else 23
        send({"choices": [], "usage": {"prompt_tokens": 20, "completion_tokens": 3, "total_tokens": total}})
    handler.wfile.write(b"data: [DONE]\n\n")
    return True


def _function(name="get_value"):
    return {
        "type": "function",
        "name": name,
        "description": "Test.",
        "parameters": {"type": "object", "properties": {"key": {"type": "string"}}, "required": ["key"]},
    }


def _group(name="mcp__reg", members=1, symbols=0):
    tools = [_function()] if members == 1 else [_function("value_" + str(i)) for i in range(members)]
    return {"type": "namespace", "name": name, "description": "я" * symbols, "tools": tools}


def _request(mode="TEXT", **options):
    message = {"role": "user", "content": "AMI_CASE_" + mode + " local."}
    return {"model": "giga4-708b", "input": [message], "stream": True, **options}


def _history(*groups, mode="TEXT"):
    search = {
        "type": "tool_search",
        "execution": "client",
        "description": "Test.",
        "parameters": {"type": "object", "properties": {"query": {"type": "string"}}},
    }
    request = _request(mode, tools=[search])
    for index, group in enumerate(groups):
        call_id = "s" + str(index)
        request["input"].extend(
            [
                {
                    "type": "tool_search_call",
                    "call_id": call_id,
                    "status": "completed",
                    "execution": "client",
                    "arguments": {"query": "value"},
                },
                {
                    "type": "tool_search_output",
                    "call_id": call_id,
                    "status": "completed",
                    "execution": "client",
                    "tools": [group],
                },
            ]
        )
    return request


def _external_cases():
    next_turn = {"role": "user", "content": "Следующий вопрос"}
    for stream in (True, False):
        event = external_event()
        if stream:
            event["internal_chat_message_metadata_passthrough"] = {"turn_id": PRIVATE_ARGUMENT, "create_time": 1.25}
        for last in (True, False):
            mode = "REG_NOTE_LAST" if last else "REG_NOTE"
            request = _request(mode, tools=[_function()], stream=stream)
            request["input"].append(event)
            if not last:
                request["input"].append(next_turn)
            yield f"quote_{mode}_{stream}", request, "match"
        unsolicited = _request("REG_CHOICE_NONE", tools=[_function()], stream=stream)
        unsolicited["input"].append(event)
        yield f"quote_unsolicited_{stream}", unsolicited, "failed" if stream else "failed_json"

        for role in ("developer", "system", "assistant", "user"):
            text = " \n" if role == "user" else "Служебная запись"
            extra = {"role": role, "content": text}
            continuation = _request("REG_CHOICE_NONE", tools=[_function()], stream=stream)
            continuation["input"].extend([event, extra])
            yield f"quote_gap_{role}_{stream}", continuation, "failed" if stream else "failed_json"

        # тот же ответ имитатора после новой реплики или сводки при явном запрете клиента
        for state, entries in (("next", [event, next_turn]),
                               ("summary", [{"role": "user", "content": "Сводка. " + NOTE_TEXT}, next_turn])):
            blocked = _request("REG_CHOICE_NONE", tools=[_function()], tool_choice="none", stream=stream)
            blocked["input"].extend(entries)
            yield f"quote_blocked_{state}_{stream}", blocked, "failed" if stream else "failed_json"

        for kind, choice in (("forced", "required"), ("named", {"type": "function", "name": "get_value"})):
            forced = _request("REG_NOTE_LAST", tools=[_function()], stream=stream, tool_choice=choice)
            forced["input"].append(event)
            yield f"quote_{kind}_{stream}", forced, "invalid"

        collision = _request("REG_NOTE_COLLISION", tools=[_function()], stream=stream)
        collision["input"].extend([event, next_turn])
        yield f"quote_collision_{stream}", collision, "failed" if stream else "failed_json"

    call = dict(type="function_call", call_id="a", name="get_value", arguments="{}")
    result = dict(type="function_call_output", call_id="a", output="ok")
    for name, events in {
        "unknown_name": [external_event(name="unknown")],
        "unknown_namespace": [external_event(namespace="unknown")],
        "missing_id": [{k: v for k, v in external_event().items() if k != "id"}],
        "empty_call": [external_event(call_id="")],
        "null_call": [external_event(call_id=None)],
        "orphan": [external_event(call_id="not_called")],
        "broken": [external_event(output=PRIVATE_ARGUMENT)],
        "duplicate": [external_event(), external_event()],
        "pending": [call, external_event(), result],
        "parallel": [call, dict(call, call_id="b"), result, external_event(), dict(result, call_id="b")],
        "conflict_before": [dict(call, call_id=EXTERNAL_ID), dict(result, call_id=EXTERNAL_ID), external_event()],
        "conflict_after": [external_event(), dict(call, call_id=EXTERNAL_ID), dict(result, call_id=EXTERNAL_ID)],
    }.items():
        request = _request()
        request["input"].extend(events)
        yield "note_" + name, request, "invalid"


def _cases():
    yield from _external_cases()
    for mode in ("BADCALL", "UNKNOWN", "DUPLICATE", "REG_CALL_ERROR", "REG_CHOICE_NONE"):
        options = {"tools": [_function()]}
        if mode == "REG_CHOICE_NONE":
            options["tool_choice"] = "none"
        yield "atomic_" + mode.lower(), _request(mode, **options), "failed"
    yield "client_metadata", _request(client_metadata={"id": "user-side"}), "text"
    yield "no_parallel", _request("PAIR", tools=[_function()], parallel_tool_calls=False), "failed"
    yield "event_error", _request("REG_EVENT_ERROR"), "failed"
    for streamed in (True, False):
        request = _request("REG_OUTPUT_LIMIT", stream=streamed, tools=[_function()])
        yield "output_limit_" + str(streamed), request, "failed" if streamed else "failed_json"
    yield "usage_late", _request("REG_BROKEN_USAGE"), "late"
    yield "usage_json", _request("REG_BROKEN_USAGE", stream=False), "failed_json"
    for mode in ("REG_SURROGATE", "REG_DUP_ARG"):
        yield mode, _request(mode, tools=[_function()]), "failed"
    for name, arguments in (
        ("id_reuse", "{}"),
        ("lone_surrogate", r'{"key":"\ud800"}'),
        ("duplicate_key", '{"key":1,"key":2}'),
    ):
        with_call = _request("REG_REUSED", tools=[_function()])
        with_call["input"].extend(
            [
                dict(type="function_call", name="get_value", arguments=arguments, call_id="reg_call"),
                dict(type="function_call_output", call_id="reg_call", output="ok"),
            ]
        )
        yield name, with_call, "failed" if name == "id_reuse" else "invalid"
    yield "atomic_badcall_json", _request("BADCALL", stream=False, tools=[_function()]), "failed_json"
    yield "late_error", _request("REG_LATE_ERROR"), "late"
    yield "late_error_json", _request("REG_LATE_ERROR", stream=False), "failed_json"
    yield "sanitize_401", _request("REG_AUTH"), "401"
    yield "sanitize_403", _request("REG_DENIED", stream=False), "403"
    yield "length_sse", _request("CUT"), "incomplete"
    yield "length_json", _request("CUT", stream=False), "incomplete"
    yield "invalid_stream_text", _request(stream="false"), "invalid"
    yield "invalid_stream_number", _request(stream=1), "invalid"
    yield "invalid_tools_shape", _request(tools={"type": "function"}), "invalid"
    yield "invalid_schema", _request(tools=[dict(_function(), parameters="wrong")]), "invalid"
    malformed = dict(_group(), tools=[dict(_function(), parameters=[])])
    yield "invalid_discovered_schema", _history(malformed), "invalid"
    collision = _history(_group())
    collision["tools"].append(_function("mcp__reg__get_value"))
    yield "discovered_name_collision", collision, "invalid"
    conflict = _group()
    conflict["tools"][0]["parameters"]["properties"]["key"]["type"] = "integer"
    yield "conflicting_search_results", _history(_group(), conflict), "invalid"
    yield "same_search_results", _history(_group(), _group(), mode="REG_DISCOVERED"), "match"
    # 65 × 4096 байт описаний после разворачивания группы, исходное тело меньше 32 КиБ
    large = _group(members=65, symbols=2048)
    yield "inline_multiplier", _request(tools=[large]), "limit"
    yield "discovered_multiplier", _history(large), "limit"
    # по отдельности группы укладываются в лимит, вместе дают 294912 байт описаний
    first = _group("one", 18, 4096)
    second = _group("two", 18, 4096)
    yield "combined_search_results", _history(first, second), "limit"
    combined = _history(first)
    combined["tools"].append(second)
    yield "inline_plus_search_result", combined, "limit"
    yield "recovery_after_rejections", _request(), "text"


class _Violation(Exception):
    pass


def _check(condition, code):
    if not condition:
        raise _Violation(code)


def _target(base_url):
    try:
        url = urlsplit(base_url)
        if (
            url.scheme == "http"
            and url.hostname == "127.0.0.1"
            and url.port
            and url.username is None
            and url.password is None
            and not url.query
            and not url.fragment
            and url.path.rstrip("/").endswith("/v1")
        ):
            return url.port, url.path.rstrip("/") + "/responses"
    except (TypeError, ValueError):
        pass
    raise ValueError("expected isolated local test URL")


def _post(target, request):
    port, path = target
    conn = http.client.HTTPConnection("127.0.0.1", port, timeout=12)
    try:
        conn.request("POST", path, body=_wire(request), headers={"Content-Type": "application/json"})
        with conn.getresponse() as response:
            body = response.read(1024 * 1024 + 1)
            _check(len(body) <= 1024 * 1024, "oversized_test_reply")
            return response.status, response.headers, body.decode("utf-8")
    finally:
        conn.close()


def _events(text):
    events = []
    fields = []
    for line in text.splitlines():
        if line.startswith("data:"):
            fields.append(line[5:].lstrip(" "))
        elif not line and fields:
            data = "\n".join(fields)
            fields.clear()
            if data != "[DONE]":
                events.append(json.loads(data))
    _check(events and not fields, "unfinished_sse")
    numbers = [event.get("sequence_number") for event in events]
    _check(all(type(item) is int for item in numbers) and numbers == sorted(set(numbers)), "sequence")
    _check(events[0]["type"] == "response.created", "missing_start")
    terminals = [i for i, event in enumerate(events) if event["type"] in TERMINALS]
    _check(terminals == [len(events) - 1], "terminal_count_or_position")
    return events


def _no_call(value):
    # проверяем также команды внутри response.failed.response.output
    if isinstance(value, str):
        for marker in PRIVATE_MARKERS:
            _check(marker not in value, "decoded_marker")
    elif isinstance(value, list):
        for item in value:
            _no_call(item)
    elif isinstance(value, dict):
        tag = value.get("type", "")
        _check("function_call" not in tag and "tool_search_call" not in tag, "partial_command")
        _check(not {"arguments", "call_id", "tool_calls"}.intersection(value), "partial_arguments")
        for item in value.values():
            _no_call(item)


def _verify(status, headers, text, expectation, streaming):
    for marker in PRIVATE_MARKERS:
        _check(marker not in text and marker not in str(headers), "fixture_marker")
    kind = headers.get_content_type()
    if expectation in {"invalid", "limit", "401", "403", "failed_json"}:
        accepted = {"invalid": 400, "limit": 400, "401": 401, "403": 403, "failed_json": 502}
        _check(status == accepted[expectation], "error_status")
        _check(kind == "application/json", "error_content_type")
        doc = json.loads(text)
        _no_call(doc)
        _check(bool(doc["error"]["message"]), "empty_error")
        if expectation == "invalid":
            _check(doc["error"]["code"] == "invalid_request", "invalid_code")
        if expectation == "limit":
            _check(doc["error"]["code"] == "inline_tools_limit", "limit_code")
        return

    _check(status == 200, "response_status")
    final = {"failed": "failed", "late": "failed", "incomplete": "incomplete"}.get(expectation, "completed")
    if streaming:
        _check(kind == "text/event-stream", "expected_sse")
        events = _events(text)
        _no_call(events)
        _check(events[-1]["type"] == "response." + final, "terminal_type")
        reply = events[-1]["response"]
        _check(events[0]["response"]["id"] == reply["id"], "response_identity")
        deltas = "".join(event["delta"] for event in events if event["type"] == "response.output_text.delta")
        expected = {"late": PARTIAL, "incomplete": "4", "match": "MATCH", "text": "43"}.get(expectation, "")
        _check(deltas == expected, "delta_text")
    else:
        _check(kind == "application/json", "expected_json")
        reply = json.loads(text)
        _no_call(reply)

    _check(reply["status"] == final, "snapshot_status")
    if final == "failed":
        _check(bool(reply["error"]["message"]), "empty_failure")
        return
    if final == "incomplete":
        _check(reply["incomplete_details"]["reason"] == "max_output_tokens", "length_reason")
    content = "".join(part["text"] for item in reply["output"] for part in item.get("content", []))
    expected = {"incomplete": "4", "match": "MATCH", "text": "43"}[expectation]
    _check(content == expected, "snapshot_text")


def run_cases(base_url, count_requests):
    """Только для изолированной тестовой службы без других одновременных запросов."""
    target = _target(base_url)
    results = {}
    failures = []
    for name, request, expectation in _cases():
        row = {"passed": False}
        results[name] = row
        try:
            before = count_requests()
            status, headers, text = _post(target, request)
            row["status"] = status
            row["requests"] = count_requests() - before
            expected_count = 0 if expectation in {"invalid", "limit"} else 1
            _check(row["requests"] == expected_count, "provider_count")
            _verify(status, headers, text, expectation, request["stream"])
            if name.startswith(("usage_", "output_limit_")) or name in ("late_error", "late_error_json"):
                if request["stream"]:
                    error = _events(text)[-1]["response"]["error"]
                    _check(error["code"] == "upstream_error", "stream_error_code")
                else:
                    error = json.loads(text)["error"]
                    _check(error["code"] == "provider_error", "json_error_code")
                message = error["message"].removeprefix("AMI. ")
                if name.startswith("usage_"):
                    _check(message == "Счётчики токенов в ответе модели не согласуются. Ответ не подтверждён.", "usage_diagnostic")
                elif name.startswith("output_limit_"):
                    _check(message == "Ответ модели превысил суммарный лимит AMI в 1 МиБ. Ответ не подтверждён.", "output_diagnostic")
                else:
                    _check(message == "Не удалось получить корректный ответ модели.", "general_diagnostic")
            row["passed"] = True
        except Exception as error:
            # исключения транспорта могут содержать адрес или тело ответа
            code = error.args[0] if type(error) is _Violation else "transport_or_shape"
            row["reason"] = code
            failures.append(name + "=" + str(code))
    if failures:
        raise AssertionError(
            "AMI " + str(len(failures)) + "/" + str(len(results)) + " failed: " + ", ".join(failures)
        )
    return results
