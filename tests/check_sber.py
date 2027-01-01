"""Локальная интеграция упрощённых каталогов и Chat Completions двух поставщиков."""

import argparse
from contextlib import contextmanager, ExitStack
import http.server
import json
import re
from pathlib import Path
import select
import tempfile
import time

from check_catalog import catalog_service, pending, safe
from check_connections import receiver
from check_service import ALIAS, MODEL, request, require


SBER708 = "GigaChat-4-708B-A41B"
SBER37 = "GigaChat-4-37B-A4B"
OMNI = "GigaChat-3.5-Omni-435B-A28B"
UNKNOWN = "Fixture-Unknown"
SBER_MODELS = (SBER708, SBER37)
PRIVATE = "fixture-internal-detail"
TOOL = dict(type="function", name="echo", description="Synthetic integer echo",
            parameters=dict(type="object", properties={"n": {"type": "integer"}},
                            required=["n"], additionalProperties=False))
CALL = "synthetic-call"
PREFACE = "before-call"


def marker(mock):
    return "probe-" + mock.provider


class Provider(http.server.BaseHTTPRequestHandler):
    """Протокол ответа OpenAI; в каталоге нет синтетических свойств возможностей."""

    def log_message(self, *_):
        pass

    def authorize(self):
        require(self.headers.get_all("Authorization") == ["Bearer " + self.server.key],
                "Неверный ключ подключения")
        require("X-AMI-Channel" not in self.headers and "x-codex-turn-metadata" not in self.headers,
                "Переданы служебные заголовки клиента")

    def begin(self, code, kind, length=None):
        self.send_response(code)
        self.send_header("Content-Type", kind)
        if code == 307:
            self.send_header("Location", self.server.target)
        self.send_header("Connection", "close")
        self.close_connection = True
        if length is not None:
            self.send_header("Content-Length", str(length))
        self.end_headers()

    def json_reply(self, code, body):
        data = json.dumps(body).encode()
        self.begin(code, "application/json", len(data))
        self.wfile.write(data)

    def do_GET(self):
        self.authorize()
        mock = self.server
        require(self.path == "/v1/models", "Неверный адрес списка моделей")
        mock.reads += 1
        if getattr(mock, "capabilities", False) and not mock.issue:
            self.json_reply(200, dict(data=[dict(id=MODEL, efforts=["none"], supports_tools=True)]))
            return
        if mock.issue:
            self.json_reply(mock.issue, dict(error=dict(message=PRIVATE, code="invalid_api_key"), key=mock.key))
            return
        self.json_reply(200, dict(object="list", data=[
            dict(id=identifier, object="model", owned_by=mock.provider,
                 **getattr(mock, "metadata", {}).get(identifier, {})) for identifier in mock.models
        ]))

    def pause(self):
        mock = self.server
        mock.waiting.set()
        deadline = time.monotonic() + 7
        while not mock.release.is_set():
            require(time.monotonic() < deadline, "Имитатор не дождался отмены")
            if select.select([self.connection], [], [], 0.02)[0]:
                try:
                    require(not self.connection.recv(1), "Неверные данные при отмене")
                except ConnectionResetError:
                    pass
                mock.cancelled.set()
                return True
        return False

    def read_request(self):
        size = int(self.headers.get("Content-Length", 0))
        require(self.path == "/v1/chat/completions" and 0 < size <= 1024 * 1024,
                "Адрес или размер запроса генерации")
        data = json.loads(self.rfile.read(size))
        mock = self.server
        allowed = (*SBER_MODELS, OMNI, UNKNOWN) if mock.provider == "sber" else (getattr(mock, "expected_model", MODEL),)
        if data["model"] in (OMNI, UNKNOWN):
            require(not set(data).intersection(("tools", "tool_choice", "parallel_tool_calls")),
                    "В текстовый профиль переданы инструменты")
        require(data["model"] in allowed and data["stream"] is True and "reasoning_effort" not in data,
                "Исходная модель или параметры генерации")
        if mock.mode in ("probe", "probe-limit"):
            require(set(data) == {"model", "messages", "stream", "stream_options", "max_tokens"}
                    and data["max_tokens"] == 64 and data["stream_options"] == {"include_usage": True},
                    "Лишние поля проверки доступа")
            messages = data["messages"]
            require(len(messages) == 2 and messages[0]["role"] == "system"
                    and messages[1] == dict(role="user", content="Ответь только числом. Сколько будет 17 + 26?"),
                    "История в проверке доступа")
            return data
        if hasattr(mock, "excluded"):
            require(mock.excluded not in json.dumps(data), "Личная заметка отправлена модели")
        if mock.mode in ("codex", "codex-mixed"):
            messages = json.dumps(data["messages"])
            require(marker(mock) in messages and marker(mock.other) not in messages, "Провайдер получил чужой ход")
            if hasattr(mock, "expected_markers"):
                observed = set(re.findall(r"ami-case-[A-D]-[1-3]", messages))
                require(observed == mock.expected_markers, "Смешение или потеря истории чатов")
            require(data.get("stream_options") == {"include_usage": True}, "Не запрошена статистика")
            return data
        require(data.get("stream_options") == {"include_usage": True} and data.get("max_tokens") == 64,
                "Параметры ответа или статистики")
        tool_modes = ("tool", "tool-result", "bad-tool", "partial-tool", "mixed", "mixed-result")
        optional = {"tools", "tool_choice"} if mock.mode in tool_modes else set()
        if mock.mode == "tool" and mock.provider == "sber":
            optional.add("parallel_tool_calls")
            require(data.get("parallel_tool_calls") is False, "Не передан запрет параллельных вызовов")
        require(set(data) == {"model", "stream", "stream_options", "max_tokens", "messages"} | optional,
                "Неожиданное поле исходящего запроса")
        messages = data["messages"]
        require(isinstance(messages, list) and messages and
                any(row.get("role") == "user" and row.get("content") == marker(mock) for row in messages),
                "Нет синтетического вопроса")
        require(marker(mock.other) not in json.dumps(messages), "Перенос истории между поставщиками")
        if optional:
            tools = data["tools"]
            require(len(tools) == 1 and tools[0]["type"] == "function" and
                    tools[0]["function"]["name"] == TOOL["name"] and
                    tools[0]["function"]["parameters"] == TOOL["parameters"], "Описание функции")
            require(data["tool_choice"] == "auto", "Режим выбора функции")
        if mock.mode in ("tool-result", "mixed-result"):
            previous, result = messages[-2:]
            call, = previous["tool_calls"]
            require(previous["role"] == "assistant" and call["id"] == CALL and
                    call["function"]["name"] == TOOL["name"] and json.loads(call["function"]["arguments"]) == {"n": 1}
                    and result == dict(role="tool", tool_call_id=CALL, content="1"),
                    "Связь результата функции с вызовом")
            if mock.mode == "mixed-result":
                require(previous.get("content") == PREFACE and messages[-3]["role"] == "user",
                        "Текст и вызов должны вернуться одной репликой")
            elif mock.provider == "sber":
                require(previous.get("content") == "", "Пустой content вызова Sber")
        return data

    def frame(self, model, delta, finish=None):
        choice = dict(index=0, delta=delta, finish_reason=finish)
        mode = self.server.mode
        name = SBER37 if mode == "wrong-model" and finish else model
        if mode == "versioned":
            name += ":4.0.17.11"
        identifier = "changed" if mode == "wrong-id" and finish else "fixture"
        self.event(dict(id=identifier, object="chat.completion.chunk", model=name, choices=[choice]))

    def event(self, body):
        self.wfile.write(b"data: " + json.dumps(body).encode() + b"\n\n")
        self.wfile.flush()

    def usage(self, model):
        mock = self.server
        # для 708B оба API передают кеш отдельно от prompt_tokens и total_tokens
        if mock.mode == "unknown-cache":
            require(model == SBER37, "Неверная модель проверки кеша")
        prompt = 10 - mock.cached
        if mock.mode == "codex" and getattr(mock, "next_total", None) is not None:
            prompt = mock.next_total - 2
            mock.next_total = None
        usage = dict(prompt_tokens=prompt, completion_tokens=2, total_tokens=prompt + 2,
                     prompt_tokens_details=dict(cached_tokens=mock.cached))
        if mock.mode == "unknown-cache":
            usage["prompt_tokens_details"]["cached_tokens"] = 3
        if mock.mode == "bad-usage":
            usage["total_tokens"] += 1
        self.event(dict(choices=[], usage=usage))

    def mixed_search(self, data):
        # клиент ищет учебную функцию в изолированном профиле
        model = data["model"]
        messages = data["messages"]
        arguments = dict(query="ami_test_fixture_echo", limit=1)
        if messages[-1]["role"] != "tool":
            require(any(t["function"]["name"] == "tool_search" for t in data["tools"]), "Нет поиска функций")
            function = dict(name="tool_search", arguments=json.dumps(arguments))
            command = dict(index=0, id=CALL, type="function", function=function)
            self.frame(model, dict(tool_calls=[command]))
            self.frame(model, dict(content=PREFACE))
            self.frame(model, {}, "tool_calls")
            return

        previous, result = messages[-2:]
        command, = previous["tool_calls"]
        require(previous["role"] == "assistant" and previous["content"] == PREFACE and
                command["id"] == result["tool_call_id"] == CALL and command["function"]["name"] == "tool_search" and
                json.loads(command["function"]["arguments"]) == arguments and isinstance(json.loads(result["content"]), list),
                "Поиск не вернулся с текстом и исходным ID")
        self.frame(model, dict(content=self.server.reply[model]))
        self.frame(model, {}, "stop")

    def do_POST(self):
        self.authorize()
        mock = self.server
        data = self.read_request()
        model = data["model"]
        mock.calls.append((model, mock.mode, mock.cached))
        mode = mock.mode
        if mode == "probe-limit":
            self.json_reply(429, dict(error=dict(message=PRIVATE), key=mock.key))
            return
        if mode in ("invalid-key", "expired-key"):
            code = "invalid_api_key" if mode == "invalid-key" else "expired_api_key"
            self.json_reply(401, dict(error=dict(code=code, message=PRIVATE), key=mock.key))
            return
        if isinstance(mode, int):
            self.json_reply(mode, dict(error=dict(code="invalid_api_key", message=PRIVATE), key=mock.key))
            return
        if mode == "bad-media":
            self.json_reply(200, dict(error=PRIVATE))
            return
        self.begin(200, "text/event-stream")
        if mode == "codex-mixed":
            self.mixed_search(data)
        elif mode == "mixed":
            function = dict(name="echo", arguments='{"n":1}')
            command = dict(index=0, id=CALL, type="function", function=function)
            self.frame(model, dict(content=PREFACE, tool_calls=[command]))
            self.frame(model, {}, "tool_calls")
        elif mode in ("tool", "bad-tool", "partial-tool"):
            first = dict(index=0, id=CALL, type="function", function=dict(name="echo", arguments='{"n":'))
            rest = dict(index=0, function=dict(arguments="1}" if mode == "tool" else "bad}"))
            self.frame(model, dict(role="assistant", tool_calls=[first]))
            if mode == "partial-tool":
                self.frame(model, {}, "length")
            else:
                self.frame(model, dict(tool_calls=[rest]))
                self.frame(model, {}, "tool_calls")
        else:
            self.frame(model, dict(role="assistant", content=mock.reply[model][:1]))
            if mode == "hold" and self.pause():
                return
            if mode == "broken":
                self.wfile.write(b"data: {" + PRIVATE.encode() + b"\n\n")
                return
            if mode == "early-eof":
                return
            self.frame(model, dict(content=mock.reply[model][1:]))
            self.frame(model, {}, "stop")
        if mode != "missing-usage":
            self.usage(model)
        if mode != "finished-eof":
            self.wfile.write(b"data: [DONE]\n\n")


@contextmanager
def providers():
    with receiver(Provider) as cloud, receiver(Provider) as sber:
        for mock, other, provider, identifiers, replies in (
            (cloud, sber, "cloudru", (MODEL,), {MODEL: "43"}),
            (sber, cloud, "sber", (*SBER_MODELS, OMNI, UNKNOWN), {SBER708: "47", SBER37: "53", OMNI: "59", UNKNOWN: "61"}),
        ):
            mock.provider = provider
            mock.other = other
            mock.models = identifiers
            mock.reply = replies
            mock.key = "fixture-" + provider
            mock.calls = []
            mock.reads = 0
            mock.issue = None
            mock.mode = "text"
            mock.cached = 0
        yield cloud, sber


def catalog(service, cloud, sber, *, sber_status="ready"):
    counts = cloud.connections, sber.connections
    with request(service.port, service.route + "/catalog") as response:
        common = json.load(response)
    codex = service.catalog()
    safe(common, service)
    safe(codex, service)
    require(counts == (cloud.connections, sber.connections), "Чтение каталога обратилось к поставщику")
    providers = {row["provider_id"]: row for row in common["providers"]}
    require(set(providers) == {"cloudru", "sber"}, "Подключения общего каталога")
    require(providers["cloudru"]["status"] == "ready" and providers["sber"]["status"] == sber_status,
            "Состояние независимых подключений")
    cloud_models = providers["cloudru"]["models"]
    require(len(cloud_models) == 1 and cloud_models[0]["id"] == MODEL and cloud_models[0]["efforts"] == ["none"]
            and cloud_models[0]["unavailable_reason"] is None and cloud_models[0]["supports_tools"] is True
            and cloud_models[0]["context_window"] == 1_000_000, "Прежняя модель Cloud.ru")
    rows = {row["id"]: row for row in providers["sber"]["models"]}
    require(len(rows) == len(providers["sber"]["models"]), "Дубликат Sber в общем каталоге")
    if sber_status == "ready":
        require(set(rows) == set(sber.models), "Полный список моделей из Sber")
        for model in SBER_MODELS:
            row = rows[model]
            require(row["efforts"] == ["none"] and row["context_window"] == 1_000_000
                    and row["supports_tools"] is True and row["unavailable_reason"] is None,
                    "Свойства поддерживаемой модели Sber")
        require(rows[UNKNOWN]["unavailable_reason"] == "capabilities_unknown" and not rows[UNKNOWN]["verified"],
                "Модель с неизвестными возможностями доступна")
        require(rows[OMNI]["unavailable_reason"] is None and rows[OMNI]["context_window"] == 131_072 and
                not rows[OMNI]["supports_tools"], "Текстовый профиль Omni")
    elif sber_status in ("not_loaded", "no_key"):
        require(not rows, "Удалены ключ или прежний каталог")
    if sber_status == "access_denied":
        require(rows and all(row["unavailable_reason"] == "access_denied" for row in rows.values()), "Отказ проверки каталога")
    owners = {item["id"]: item["owned_by"] for item in codex["data"]}
    require(len(owners) == len(codex["models"]) == len(codex["data"])
            and set(row["slug"] for row in codex["models"]) == set(owners), "Согласованность списка Codex")
    cloud_card, = [row for row in codex["models"] if owners[row["slug"]] == "cloudru"]
    require(cloud_card["slug"] == ALIAS and cloud_card["display_name"].startswith("Cloud.ru · ")
            and cloud_card["context_window"] == 1_000_000, "Стабильный Cloud.ru в Codex")
    sber_cards = [row for row in codex["models"] if owners[row["slug"]] == "sber"]
    aliases = {MODEL: ALIAS}
    if sber_status == "ready":
        require(len(sber_cards) == 3, "Модели Sber в Codex")
        for model in SBER_MODELS:
            name = "Sber AI Studio · " + rows[model]["display_name"]
            cards = [row for row in sber_cards if row["display_name"] == name]
            require(len(cards) == 1, "Подпись модели Sber")
            card = cards[0]
            require(card["default_reasoning_level"] == "none" and
                    [item["effort"] for item in card["supported_reasoning_levels"]] == ["none"] and
                    card["supports_search_tool"] is True and card["context_window"] == 1_000_000
                    and card["effective_context_window_percent"] == 95
                    and card["auto_compact_token_limit"] == 258_000, "Свойства Sber в Codex")
            aliases[model] = card["slug"]
        omni, = [row for row in sber_cards if row["display_name"] == "Sber AI Studio · GigaChat 3.5 Omni · только текст"]
        require(not omni["supports_search_tool"] and omni["context_window"] == 131_072
                and "auto_compact_token_limit" not in omni, "Границы Omni")
        aliases[OMNI] = omni["slug"]
    else:
        require(not sber_cards, "Недоступный поставщик остался в списке выбора")
    require(len(set(aliases.values())) == len(aliases), "Неоднозначный alias")
    return aliases, rows


def payload(mock, alias, **options):
    body = dict(model=alias, input=marker(mock), stream=True, reasoning=dict(effort="none"),
                max_output_tokens=64, metadata={"client": "synthetic"},
                client_metadata={"fixture": "synthetic"}, store=False)
    return dict(body, **options)


def response(service, body, status=200):
    with request(service.port, service.route + "/responses", status, body) as result:
        if body.get("stream") and status == 200:
            require(result.getheader("Content-Type").startswith("text/event-stream"), "Формат потока AMI")
            events = [json.loads(line[6:]) for line in result if line.startswith(b"data: ")]
            require(events and events[0]["type"] == "response.created" and
                    [row["sequence_number"] for row in events] == list(range(len(events))),
                    "Порядок событий SSE")
            terminal = [row for row in events if row["type"] in
                        ("response.completed", "response.failed", "response.incomplete")]
            require(len(terminal) == 1 and terminal[0] == events[-1], "Единственное конечное событие SSE")
            data = terminal[0]["response"]
            safe(events, service)
            return data, events
        data = json.load(result)
    safe(data, service)
    return data, []


def call(service, mock, model, alias, *, tool=False, **options):
    before, other = len(mock.calls), mock.other.connections
    body = payload(mock, alias, **options)
    reply, events = response(service, body)
    require(reply["status"] == "completed" and reply["model"] == alias, "Статус или модель ответа")
    usage = reply["usage"]
    require(usage["input_tokens"] == 10 and usage["output_tokens"] == 2 and usage["total_tokens"] == 12
            and usage["input_tokens_details"]["cached_tokens"] == mock.cached, "Учёт кеша")
    require(mock.calls[before:] == [(model, mock.mode, mock.cached)] and mock.other.connections == other,
            "Назначение или количество POST")
    item, = reply["output"]
    if tool:
        require(item["type"] == "function_call" and item["id"] and item["call_id"] == CALL
                and item["name"] == TOOL["name"] and json.loads(item["arguments"]) == {"n": 1}, "Вызов функции")
        require(sum(row["type"] == "response.function_call_arguments.done" for row in events) == 1,
                "Конец аргументов функции в SSE")
    else:
        require(item["type"] == "message" and item["content"][0]["text"] == mock.reply[model], "Текст ответа")
        if body["stream"]:
            require("".join(row["delta"] for row in events if row["type"] == "response.output_text.delta")
                    == mock.reply[model], "Текстовые дельты SSE")
    return item


def mixed_case(service, mock, model, alias, stream):
    before, other = len(mock.calls), mock.other.connections
    mock.mode = "mixed"
    reply, events = response(service, payload(mock, alias, tools=[TOOL], stream=stream))
    message, command = reply["output"]
    require(reply["status"] == "completed" and reply["usage"]["total_tokens"] == 12 and
            message["type"] == "message" and message["content"][0]["text"] == PREFACE and
            command["type"] == "function_call" and command["call_id"] == CALL and command["name"] == "echo",
            "Неполный смешанный ответ")
    if stream:
        done = [row for row in events if row["type"] == "response.output_item.done"]
        require([row["output_index"] for row in done] == [0, 1] and [row["item"] for row in done] == reply["output"],
                "Итог расходится с элементами потока")
    require(mock.calls[before:] == [(model, "mixed", mock.cached)] and mock.other.connections == other,
            "Смешанный ответ вызвал повтор или смену получателя")
    mock.mode = "mixed-result"
    history = [dict(role="user", content=marker(mock)), message, command,
               dict(type="function_call_output", call_id=command["call_id"], output="1")]
    call(service, mock, model, alias, input=history, tools=[TOOL], stream=stream)


def success_cases(service, mock, model, alias):
    mock.mode = "text"
    mock.cached = 0
    call(service, mock, model, alias)
    mock.cached = 0 if model == SBER37 else 3
    call(service, mock, model, alias, stream=False)
    mock.mode = "tool"
    item = call(service, mock, model, alias, tool=True, tools=[TOOL], parallel_tool_calls=False)
    mock.mode = "tool-result"
    history = [dict(role="user", content=marker(mock)), item,
               dict(type="function_call_output", call_id=item["call_id"], output="1")]
    call(service, mock, model, alias, input=history, tools=[TOOL])
    mock.mode = "text"
    mock.cached = 0
    cache = "0" if model == SBER37 else "0/3"
    print("PASS  " + model + " — текст, кеш " + cache + ", вызов и результат")


def rejected(service, mock, body, status, code):
    counts = mock.connections, mock.other.connections
    reply, _ = response(service, body, status)
    require(reply["error"]["code"] == code and counts == (mock.connections, mock.other.connections),
            "Неверный локальный отказ " + code)


def errors(service, cloud, sber, aliases):
    alias = aliases[SBER708]
    body = payload(sber, alias, stream=False)
    sber.mode = "versioned"
    call(service, sber, SBER708, alias)
    sber.mode = "missing-usage"
    complete, _ = response(service, body)
    require(complete["status"] == "completed" and complete.get("usage") is None, "Выдуман расход без статистики")
    sber.mode = "partial-tool"
    reply, events = response(service, payload(sber, alias, tools=[TOOL]))
    require(reply["status"] == "incomplete" and reply["output"] == [] and CALL not in json.dumps(events),
            "Неполный вызов попал в результат")
    require(not catalog(service, cloud, sber)[1][SBER708]["verified"], "Неполный вызов подтвердил модель")
    sber.mode = "unknown-cache"
    unconfirmed, _ = response(service, payload(sber, aliases[SBER37], stream=False), 502)
    require("учёта кеша" in unconfirmed["error"]["message"], "Неизвестный способ учёта кеша 37B")
    sber.mode = "text"
    call(service, sber, SBER37, aliases[SBER37])
    for patch, code in (
        (dict(model=UNKNOWN), "unsupported_model"), (dict(model=OMNI), "unsupported_model"),
        (dict(model=SBER37), "unsupported_model"), (dict(reasoning={"effort": "high"}), "unsupported_effort"),
        (dict(api_key=PRIVATE), "adapter_override"), (dict(base_url="http://127.0.0.1:1"), "adapter_override"),
    ):
        rejected(service, sber, dict(body, **patch), 400, code)
    service.command("minute")
    for mode, status, code in (
        ("invalid-key", 401, "provider_auth"), ("expired-key", 401, "provider_auth"),
        (403, 403, "provider_access"), (400, 400, "provider_request"), (422, 422, "provider_request"),
        (503, 502, "provider_error"), ("bad-media", 502, "provider_error"), ("broken", 502, "provider_error"),
        ("early-eof", 502, "provider_error"), ("finished-eof", 502, "provider_error"),
        ("bad-usage", 502, "provider_error"), ("wrong-model", 502, "provider_error"), ("wrong-id", 502, "provider_error"),
    ):
        sber.mode = mode
        before, other = len(sber.calls), cloud.connections
        reply, _ = response(service, body, status)
        require(reply["error"]["code"] == code and len(sber.calls) == before + 1 and cloud.connections == other,
                "Повтор или подмена Sber при ошибке")
        if status == 401:
            _, rows = catalog(service, cloud, sber)
            require(not any(row["verified"] for row in rows.values()), "401 не сбросил подтверждение всего ключа")
        call(service, cloud, MODEL, ALIAS)
    service.command("minute")
    for mode in ("broken", "early-eof", "finished-eof", "bad-usage", "wrong-id", "wrong-model", "bad-tool"):
        sber.mode = mode
        before, other = len(sber.calls), cloud.connections
        extra = {"tools": [TOOL]} if mode == "bad-tool" else {}
        reply, events = response(service, payload(sber, alias, **extra))
        require(reply["status"] == "failed" and reply["output"] == [] and
                not any(row["type"].startswith("response.function_call_arguments") for row in events)
                and CALL not in json.dumps(events) and len(sber.calls) == before + 1 and cloud.connections == other,
                "Ошибка потока раскрыла вызов или перенаправила запрос")
    sber.mode = "text"
    call(service, sber, SBER708, alias)
    print("PASS  Sber — ошибки ключа, API и потока, локальные отказы без подмены")


def cancellation(service, cloud, sber, aliases):
    sber.mode = "hold"
    sber.release.clear()
    sber.cancelled.clear()
    sber.waiting.clear()
    before = len(sber.calls)
    with pending(service, payload(sber, aliases[SBER37])) as conn, ExitStack() as stack:
        try:
            require(sber.waiting.wait(2), "Долгий запрос не дошёл до Sber")
            result = stack.enter_context(conn.getresponse())
            require(result.status == 200, "Начало ответа Sber")
            for line in result:
                if line.startswith(b"data: ") and json.loads(line[6:]).get("type") == "response.output_text.delta":
                    break
            else:
                raise AssertionError("Не пришёл первый фрагмент")
            require(sber.calls[before:] == [(SBER37, "hold", 0)], "Маршрут долгого запроса")
            call(service, cloud, MODEL, ALIAS)
            result.close()
            conn.close()
            require(sber.cancelled.wait(2), "Отмена не закрыла поток Sber")
        finally:
            sber.release.set()
    sber.mode = "text"
    call(service, sber, SBER37, aliases[SBER37])
    require(len(sber.calls) == before + 2, "Повтор отменённого запроса")
    print("PASS  Sber — отмена открытого потока и независимый маршрут Cloud.ru")


def credentials(service, cloud, sber, aliases):
    for issue in (401, 403):
        sber.issue = issue
        reads, other = sber.reads, cloud.connections
        service.command("refresh-sber")
        require(sber.reads == reads + 1 and cloud.connections == other, "Обновление отказавшего ключа")
        catalog(service, cloud, sber, sber_status="access_denied")
        rejected(service, sber, payload(sber, aliases[SBER708], stream=False), 403, "provider_access")
        call(service, cloud, MODEL, ALIAS)
    sber.issue = None
    service.command("refresh-sber")
    require(catalog(service, cloud, sber)[0] == aliases, "Восстановление каталога после отказа")
    service.command("rotate-sber")
    sber.key += "-rotated"
    catalog(service, cloud, sber, sber_status="not_loaded")
    call(service, cloud, MODEL, ALIAS)
    service.command("refresh-sber")
    restored, rows = catalog(service, cloud, sber)
    require(restored == aliases and not any(row["verified"] for row in rows.values()), "Замена ключа Sber")
    call(service, sber, SBER37, aliases[SBER37])
    service.command("remove-sber")
    catalog(service, cloud, sber, sber_status="no_key")
    rejected(service, sber, payload(sber, aliases[SBER37], stream=False), 400, "unsupported_model")
    call(service, cloud, MODEL, ALIAS)
    print("PASS  Sber — отказ каталога, замена и удаление ключа отдельно от Cloud.ru")


def run(dll):
    with tempfile.TemporaryDirectory(prefix="ami-sber-fixture-") as directory, providers() as (cloud, sber):
        state = Path(directory).resolve() / "state"
        with catalog_service(dll, state, cloud, sber, only="studio") as service:
            aliases, _ = catalog(service, cloud, sber)
            require((cloud.reads, sber.reads) == (1, 1) and not cloud.calls and not sber.calls,
                    "Начальная загрузка реального формата каталога")
            question = payload(sber, aliases[OMNI], tools=[TOOL], tool_choice="auto")
            answer, _ = response(service, question)
            require(answer["output"][0]["content"][0]["text"] == "59", "Обычный текст через Omni")
            for choice in ("required", {"type": "function", "name": "echo"}):
                rejected(service, sber, dict(question, tool_choice=choice), 400, "unsupported_capability")
            history = [dict(role="user", content=marker(sber)),
                       dict(type="function_call", name="echo", call_id=CALL, arguments='{"n":1}'),
                       dict(type="function_call_output", call_id=CALL, output="1")]
            rejected(service, sber, dict(question, input=history), 400, "unsupported_capability")
            success_cases(service, cloud, MODEL, ALIAS)
            for model in SBER_MODELS:
                success_cases(service, sber, model, aliases[model])
            service.command("minute")
            for stream in (True, False):
                mixed_case(service, cloud, MODEL, ALIAS, stream)
                mixed_case(service, sber, SBER708, aliases[SBER708], stream)
            cloud.mode = sber.mode = "text"
            print("PASS  Cloud.ru и Sber — текст, функция и следующий ход в SSE и JSON")
            errors(service, cloud, sber, aliases)
            cancellation(service, cloud, sber, aliases)
        reads = cloud.reads, sber.reads
        with catalog_service(dll, state, cloud, sber, only="studio") as service:
            require((cloud.reads, sber.reads) == (reads[0]+1, reads[1]+1), "Повторная загрузка каталогов")
            require(catalog(service, cloud, sber)[0] == aliases, "Маршруты после перезапуска")
            call(service, cloud, MODEL, ALIAS)
            for model in SBER_MODELS:
                call(service, sber, model, aliases[model])
            credentials(service, cloud, sber, aliases)
        print(f"PASS  перезапуск, GET Cloud.ru={cloud.reads}, Sber={sber.reads}; "
              f"POST Cloud.ru={len(cloud.calls)}, Sber={len(sber.calls)}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("dll", type=Path, help="Ami.Tests.dll с режимом catalog")
    args = parser.parse_args()
    try:
        require(args.dll.is_file(), "Сборка тестовой службы отсутствует")
        run(str(args.dll.resolve()))
    except Exception as error:
        # исключения библиотек могут содержать адреса, выводим лишь класс ошибки
        reason = str(error) if type(error) is AssertionError else type(error).__name__
        print("FAIL  " + reason)
        raise SystemExit(1) from None


if __name__ == "__main__":
    main()
