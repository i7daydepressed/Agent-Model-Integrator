"""Проверка каталога, маршрутов и очередей AMI на двух локальных имитаторах."""

import argparse
from contextlib import closing, contextmanager, ExitStack
import http.client
import http.server
import json
import os
from pathlib import Path
import select
import shutil
import subprocess
import sys
import tempfile
import time

from check_connections import receiver
from check_service import ALIAS, LOOPBACK, MODEL, check_free, check_listener, exited, free_port, prefix, request, require


LABELS = {"cloudru": "Cloud.ru", "sber": "Sber AI Studio"}
TITLE = "GigaChat 4 708B"
PRIVATE = "fixture-internal-detail"
PLAIN = "Fixture/Plain"
HIGH = "Fixture/High"
OFFLINE = "Fixture/Disabled"


def models(provider):
    def row(identifier, name, levels, *, available=True, tools=True):
        return dict(id=identifier, display_name=name, efforts=levels, context_window=8192,
                    supports_tools=tools, available=available)

    # у двух поставщиков совпадают подписи и часть исходных идентификаторов
    first = MODEL if provider == "cloudru" else "GigaChat-4-708B-A41B"
    return [
        row(first, TITLE, ["none", "high"]),
        row(PLAIN, "Plain", [] if provider == "cloudru" else ["none"], tools=False),
        row(OFFLINE, "Disabled", ["none"], available=False),
        row(HIGH, "High only", ["high"]),
    ]


class Provider(http.server.BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def authorize(self):
        require(self.headers.get_all("Authorization") == ["Bearer " + self.server.key], "Чужой ключ")
        require("X-AMI-Channel" not in self.headers and "x-codex-turn-metadata" not in self.headers,
                "Утечка заголовков клиента")

    def send(self, code, data):
        raw = json.dumps(data).encode()
        self.send_response(code)
        if code == 307:
            self.send_header("Location", f"http://{LOOPBACK}:{self.server.other.server_port}/unexpected")
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(raw)))
        self.send_header("Connection", "close")
        self.end_headers()
        self.wfile.write(raw)

    def do_GET(self):
        self.authorize()
        mock = self.server
        mock.reads += 1
        if self.path == "/v1/models":
            return self.send(200, dict(data=mock.models[:2], has_more=True, next_cursor="page-two"))
        require(self.path == "/v1/models?after=page-two", "Переход между страницами каталога")
        if mock.mode == "hold-page" and self.paused():
            return
        if mock.page_error:
            return self.send(mock.page_error, dict(error=PRIVATE, token=mock.key))
        self.send(200, dict(data=mock.models[2:], has_more=False))

    def paused(self):
        mock = self.server
        mock.waiting.set()
        deadline = time.monotonic() + 8
        while not mock.release.is_set():
            require(time.monotonic() < deadline, "Имитатор не дождался отмены")
            if select.select([self.connection], [], [], 0.02)[0]:
                try:
                    require(not self.connection.recv(1), "Лишние данные в запросе")
                except ConnectionResetError:
                    pass
                mock.cancelled.set()
                return True
        return False

    def do_POST(self):
        self.authorize()
        mock = self.server
        size = int(self.headers.get("Content-Length", 0))
        require(self.path == "/v1/chat/completions" and 0 < size <= 4 * 1024 * 1024, "Адрес или размер запроса")
        data = json.loads(self.rfile.read(size))
        model = data["model"]
        allowed = next((row for row in mock.models if row["id"] == model and row["available"]), None)
        require(allowed is not None and data["stream"] is True, "Неверная модель или режим")
        effort = data.get("reasoning_effort", "none")
        require(effort in (allowed["efforts"] or ["none"])
                and ("reasoning_effort" not in data or effort != "none"), "Неверная передача effort")
        require("probe-" + mock.other.provider not in json.dumps(data["messages"]), "Смешаны данные разных чатов")
        mock.calls.append((model, effort))
        mode = mock.mode
        if mode == "tool-result":
            previous, result = data["messages"][-2:]
            require(previous["tool_calls"][0]["id"] == result["tool_call_id"] == "fixture-call"
                    and result["role"] == "tool" and result["content"] == "1", "Потеря связи функции и результата")
        if isinstance(mode, int):
            return self.send(mode, dict(error=PRIVATE, token=mock.key))
        if mode == "bad-media":
            return self.send(200, dict(error=PRIVATE))
        if mode == "timeout":
            self.paused()
            return
        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.send_header("Connection", "close")
        self.end_headers()

        def frame(delta, finish=None):
            choice = dict(index=0, delta=delta, finish_reason=finish)
            chunk = dict(id="fixture", object="chat.completion.chunk", model=model, choices=[choice])
            self.wfile.write(b"data: " + json.dumps(chunk).encode() + b"\n\n")

        if mode == "tool":
            name = data["tools"][0]["function"]["name"]
            call = dict(index=0, id="fixture-call", type="function",
                        function=dict(name=name, arguments='{"n":1}'))
            frame(dict(role="assistant", tool_calls=[call]))
            frame({}, "tool_calls")
        else:
            frame(dict(role="assistant", content=mock.reply[:1]))
            if mode == "hold" and self.paused():
                return
            if mode == "broken":
                self.wfile.write(b"data: {" + PRIVATE.encode() + b"\n\n")
                return
            if mock.reply[1:]:
                frame(dict(content=mock.reply[1:]))
            frame({}, "stop")
        usage = dict(prompt_tokens=5, completion_tokens=2, total_tokens=7)
        if mode == "zero-counters":
            usage = dict(prompt_tokens=0, completion_tokens=0, total_tokens=0)
        if mode != "no-counters":
            self.wfile.write(b"data: " + json.dumps(dict(choices=[], usage=usage)).encode() + b"\n\n")
        self.wfile.write(b"data: [DONE]\n\n")


@contextmanager
def providers():
    """Два loopback-имитатора. Допустимо менять models и reply между запросами."""
    with receiver(Provider) as cloud, receiver(Provider) as sber:
        for mock, other, provider in ((cloud, sber, "cloudru"), (sber, cloud, "sber")):
            mock.provider = provider
            mock.other = other
            mock.key = "fixture-" + provider
            mock.models = models(provider)
            mock.calls = []
            mock.reads = 0
            mock.reply = "43"
            mock.mode = "ready"
            mock.page_error = None
        yield cloud, sber


class Catalog:
    def __init__(self, child, port, state, only):
        self.child = child
        self.port = port
        self.enabled = set(LABELS) if only in (None, "studio", "quota") else set(LABELS) & {only}
        self.initial = None
        self.command(None)
        self.route = prefix(state)

    def command(self, name, *, eof=False):
        if eof:
            self.child.stdin.close()
        elif name:
            self.child.stdin.write((name + "\n").encode())
            if name.startswith("remove-"):
                self.enabled.discard(name.removeprefix("remove-"))
        line = bytearray()
        deadline = time.monotonic() + 15
        while not line.endswith(b"\n"):
            left = deadline - time.monotonic()
            require(left > 0 and select.select([self.child.stdout], [], [], left)[0], "Нет статуса каталога")
            part = os.read(self.child.stdout.fileno(), 4096)
            require(part and len(line) + len(part) <= 4096, "Размер статуса каталога")
            line.extend(part)
        reply = json.loads(line)
        if self.initial is None:
            require(set(reply) == {"state", "version", "pid", "instance", "configured"}
                    and reply["pid"] == self.child.pid, "Поля первого статуса")
            self.initial = reply
        state = "stopped" if name == "quit" else "ready"
        require(reply == dict(self.initial, state=state, configured=bool(self.enabled)), "Статус службы каталога")
        require(all(part not in line for part in (b"fixture-", b"ami-", b"127.0.0.1")), "Частные данные в статусе")
        return reply

    def catalog(self):
        with request(self.port, self.route + "/models") as response:
            return json.load(response)


@contextmanager
def catalog_service(dll, state, cloud, sber, only=None, *, eof=False, port=None, third=None):
    """Запустить службу в отдельном состоянии и вернуть port, route, catalog() и command()."""
    state = Path(state).resolve()
    home = str(state.parent)
    port = port or free_port()
    env = dict(HOME=home, CFFIXED_USER_HOME=home, TMPDIR=home + "/", PATH=os.defpath,
               DOTNET_CLI_HOME=home, DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_NOLOGO="1",
               AMI_TEST_STATE=str(state), AMI_PORT=str(port), AMI_TEST_CLOUD=str(cloud.server_port),
               AMI_TEST_SBER=str(sber.server_port))
    if third is not None:
        env["AMI_TEST_THIRD"] = str(third.server_port)
    if only is not None:
        env["AMI_TEST_ONLY"] = only
    with subprocess.Popen([shutil.which("dotnet"), dll, "catalog"], cwd=home, env=env, bufsize=0,
                          stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE) as child:
        try:
            service = Catalog(child, port, state, only)
            check_listener(child, port)
            yield service
            service.command("quit", eof=eof)
            exited(child, True)
        finally:
            if child.poll() is None:
                child.stdin.close()
                try:
                    child.wait(timeout=6)
                except subprocess.TimeoutExpired:
                    child.kill()
                    child.wait(timeout=5)
    check_free(port)


TOOL = dict(type="function", name="echo", parameters={"type": "object", "properties": {"n": {"type": "integer"}}})


def safe(data, service):
    text = json.dumps(data, ensure_ascii=False)
    require(not any(value in text for value in (PRIVATE, "fixture-cloudru", "fixture-sber", service.route.split("/")[1],
                                               "127.0.0.1", "probe-cloudru", "probe-sber")), "Утечка данных ответа")


def provider_info(service, mock, status="ready"):
    # сверяем исходные данные отдельно от подписей и технических имен Codex
    before = mock.connections, mock.other.connections
    with request(service.port, service.route + "/catalog") as response:
        data = json.load(response)
    safe(data, service)
    require(before == (mock.connections, mock.other.connections), "Чтение /catalog вызвало поставщика")
    entries = {row["provider_id"]: row for row in data["providers"]}
    require(set(data) == {"providers"} and set(entries) == set(LABELS) and len(data["providers"]) == 2,
            "Состав подключений в /catalog")
    for owner, entry in entries.items():
        require(set(entry) == {"provider_id", "display_name", "status", "models", "refresh_deferred"}
                and entry["refresh_deferred"] is False and entry["display_name"] == LABELS[owner], "Поля подключения")
    entry = entries[mock.provider]
    require(entry["status"] == status, "Ожидалось состояние каталога " + status)
    rows = {row["id"]: row for row in entry["models"]}
    expected = {} if status in ("no_key", "not_loaded", "failed", "empty") else {
        row["id"]: row for row in mock.models
    }
    require(len(rows) == len(entry["models"]) and set(rows) == set(expected), "Модели общего каталога")
    for identifier, row in rows.items():
        source = expected[identifier]
        reason = None if source["available"] else "access_denied"
        if status in ("stale", "access_denied"):
            reason = status
        require(set(row) == {"id", "display_name", "efforts", "context_window", "supports_tools",
                             "unavailable_reason", "verified"}
                and row["display_name"] == source["display_name"]
                and sorted(row["efforts"]) == sorted(source["efforts"] or ["none"])
                and row["context_window"] == source["context_window"]
                and row["supports_tools"] is source["supports_tools"]
                and row["unavailable_reason"] == reason and type(row["verified"]) is bool
                and (reason is None or not row["verified"]), "Данные исходной модели в /catalog")
    return {identifier for identifier, row in rows.items() if row["verified"]}


def catalog(service, *mocks):
    # соответствие строим по подписи и владельцу, не повторяя алгоритм вычисления slug
    before = [mock.reads for mock in mocks]
    data = service.catalog()
    safe(data, service)
    require(before == [mock.reads for mock in mocks], "Повторный опрос при чтении каталога")
    owners = {item["id"]: item["owned_by"] for item in data["data"]}
    wanted = {(mock.provider, LABELS[mock.provider] + " · " + row["display_name"]): row
              for mock in mocks for row in mock.models if row["available"]}
    require(len(owners) == len(data["data"]) == len(wanted) == len(data["models"]), "Состав каталога")
    result = {}
    for item in data["models"]:
        slug = item["slug"]
        provider = owners[slug]
        row = wanted.pop((provider, item["display_name"]))
        levels = row["efforts"] or ["none"]
        require(item["context_window"] == row["context_window"] and item["supports_search_tool"] is row["supports_tools"]
                and item["default_reasoning_level"] == levels[0]
                and [v["effort"] for v in item["supported_reasoning_levels"]] == levels, "Свойства модели")
        result[provider, row["id"]] = slug
    require(not wanted and result.get(("cloudru", MODEL), ALIAS) == ALIAS, "Привязка старого имени Cloud.ru")
    return result


def payload(mock, slug, effort=None, **options):
    body = dict(model=slug, input="probe-" + mock.provider, stream=False)
    if effort is not None:
        body["reasoning"] = dict(effort=effort)
    return dict(body, **options)


def post(service, body, expected=200):
    with request(service.port, service.route + "/responses", expected, body) as response:
        if body.get("stream") and expected == 200:
            events = [json.loads(line[6:]) for line in response if line.startswith(b"data: ")]
            require(events[-1]["type"] == "response.completed", "Нет завершения SSE")
            result = events[-1]["response"]
        else:
            result = json.load(response)
    safe(result, service)
    return result


def check_call(service, mock, raw_id=None, effort=None, **options):
    raw_id = raw_id or mock.primary
    body = payload(mock, mock.slugs[raw_id], effort, **options)
    before, other = len(mock.calls), mock.other.connections
    reply = post(service, body)
    require(reply["model"] == body["model"] and reply["status"] == "completed" and reply["usage"]["total_tokens"] == 7,
            "Статус, модель или учёт ответа")
    require(mock.calls[before:] == [(raw_id, effort or "none")] and mock.other.connections == other,
            "Маршрут, уровень усилия или число отправок")
    item, = reply["output"]
    if mock.mode != "tool":
        require(item["content"][0]["text"] == mock.reply, "Неполный ответ")
    return item


def reject(service, mock, body, code, expected=400):
    before = mock.connections, mock.other.connections
    result = post(service, body, expected)
    require(result["error"]["code"] == code and before == (mock.connections, mock.other.connections),
            "Не локальный отказ " + code)


def check_selection(service, mock):
    slug = mock.slugs[mock.primary]
    check_call(service, mock, stream=True)
    require(mock.primary in provider_info(service, mock), "Ответ не подтвердил модель")
    check_call(service, mock, effort="high")
    check_call(service, mock, PLAIN, "none")
    check_call(service, mock, HIGH, "high")
    base = payload(mock, slug)
    for body, code in (
        ({"input": "absent"}, "unsupported_model"),
        (dict(base, model=TITLE), "unsupported_model"),
        (dict(base, model=PLAIN), "unsupported_model"),
        (dict(base, model="missing"), "unsupported_model"),
        (dict(base, reasoning={"effort": "low"}), "unsupported_effort"),
        (dict(base, reasoning={"effort": "high"}, reasoning_effort="none"), "ambiguous_selection"),
        (dict(base, model=mock.slugs[HIGH]), "unsupported_effort"),
        (dict(base, model=mock.slugs[PLAIN], reasoning_effort="high"), "unsupported_effort"),
        (dict(base, model=mock.slugs[PLAIN], tools=[TOOL]), "unsupported_capability"),
        (dict(base, api_key=PRIVATE), "adapter_override"),
        (dict(base, base_url=f"http://{LOOPBACK}:{mock.other.server_port}"), "adapter_override"),
    ):
        reject(service, mock, body, code)

    mock.mode = "tool"
    item = check_call(service, mock, tools=[TOOL], stream=True)
    require(item["id"] and item["call_id"] == "fixture-call" and item["name"] == TOOL["name"]
            and json.loads(item["arguments"]) == {"n": 1}, "Пара идентификаторов функции")
    mock.mode = "tool-result"
    question = dict(role="user", content=base["input"])
    history = [question, item,
               dict(type="function_call_output", call_id=item["call_id"], output="1")]
    check_call(service, mock, tools=[TOOL], input=history)
    mock.mode = "ready"
    # после смены модели функции могут прийти только в истории, без верхнего поля tools
    discovered = [question, dict(type="tool_search_call", execution="client", call_id="a", arguments={"query": "echo"}),
                  dict(type="tool_search_output", execution="client", call_id="a", tools=[TOOL])]
    for entries in (discovered, history):
        body = payload(mock, mock.slugs[PLAIN], input=entries)
        reject(service, mock, body, "unsupported_capability")
    print("PASS  " + mock.provider + " — маршруты, усилия, инструменты и локальные отказы")


def check_search(service, mock):
    before = mock.connections, mock.other.connections
    params = {"name": "web_search", "arguments": {"query": "synthetic"},
              "_meta": {"threadId": "test", "callId": "fixture-call", "itemId": "item"}}
    body = dict(jsonrpc="2.0", id=1, method="tools/call", params=params)
    with request(service.port, service.route + "/mcp", data=body) as response:
        require(json.load(response)["result"]["isError"] is True, "Поиск без подтверждения клиента")
    body = dict(model=mock.slugs[mock.primary], commands={"search_query": [{"q": "synthetic"}]},
                settings=dict(external_web_access=True, allowed_callers=["direct"]))
    with request(service.port, service.route + "/alpha/search", 404, body) as response:
        require(not response.read(), "Разрешён встроенный поиск")
    require(before == (mock.connections, mock.other.connections), "Поиск без прав открыл соединение")


def check_errors(service, mock):
    body = payload(mock, mock.slugs[mock.primary])
    for mode, status, error in ((401, 401, "provider_auth"), (403, 403, "provider_access"),
                                (429, 429, "provider_limit"), (503, 502, "provider_error"),
                                (307, 502, "provider_error"), ("bad-media", 502, "provider_error"),
                                ("broken", 502, "provider_error")):
        mock.mode = mode
        before, other = len(mock.calls), mock.other.connections
        reply = post(service, body, status)
        require(reply["error"]["code"] == error and len(mock.calls) == before + 1
                and mock.other.connections == other, "Повтор, подмена или неверный код ошибки")
        require(mock.primary not in provider_info(service, mock), "Старое подтверждение после отказа")
        check_call(service, mock.other)
    mock.mode = "ready"
    check_call(service, mock)
    print("PASS  " + mock.provider + " — 401, 403, 429, 503, редирект и ошибки протокола без подмены")


@contextmanager
def pending(service, body):
    with closing(http.client.HTTPConnection(LOOPBACK, service.port, timeout=7)) as conn:
        conn.request("POST", service.route + "/responses", json.dumps(body), {"Content-Type": "application/json"})
        yield conn


@contextmanager
def held(service, mock, mode="hold"):
    mock.waiting.clear()
    mock.cancelled.clear()
    mock.release.clear()
    mock.mode = mode
    body = payload(mock, mock.slugs[mock.primary], "high", stream=True)
    with pending(service, body) as conn:
        try:
            require(mock.waiting.wait(2), "Поставщик не получил запрос")
            require(mock.calls[-1] == (mock.primary, "high"), "Другой маршрут долгого запроса")
            mock.mode = "ready"
            yield conn
        finally:
            mock.release.set()


def queued(stack, service, mock):
    # один из двух запросов получит отказ, порядок обработки сокетов не задан
    body = payload(mock, mock.slugs[PLAIN])
    pair = [stack.enter_context(pending(service, body)) for _ in range(2)]
    ready = select.select([c.sock for c in pair], [], [], 1)[0]
    require(len(ready) == 1, "Ожидалось одно место в очереди поставщика")
    rejected = next(c for c in pair if c.sock in ready)
    with rejected.getresponse() as response:
        require(response.status == 429 and json.load(response)["error"]["code"] == "busy", "Переполнение очереди")
    return next(c for c in pair if c is not rejected)


def first_delta(stack, conn):
    response = stack.enter_context(conn.getresponse())
    require(response.status == 200 and response.getheader("Content-Type").startswith("text/event-stream"), "Начало SSE")
    for line in response:
        if line.startswith(b"data: "):
            event = json.loads(line[6:])
            if event["type"] == "response.output_text.delta":
                require(event["delta"] == "4", "Первый фрагмент ответа")
                return response
    raise AssertionError("Не пришёл первый фрагмент")


def check_cancellation(service, mock):
    count = len(mock.calls)
    with held(service, mock) as conn, ExitStack() as stack:
        response = first_delta(stack, conn)
        waiter = queued(stack, service, mock)
        waiter.close()
        check_call(service, mock.other, PLAIN)
        response.close()
        conn.close()
        require(mock.cancelled.wait(2), "Клиент отключился, поставщик продолжил отвечать")
    check_call(service, mock)
    require(mock.calls[count:] == [(mock.primary, "high"), (mock.primary, "none")],
            "Отменённый запрос из очереди дошёл до поставщика")
    print("PASS  " + mock.provider + " — раздельные очереди, переполнение и обе отмены")


def check_timeout(service, mock):
    start = time.monotonic()
    with held(service, mock, "timeout") as conn:
        check_call(service, mock.other)
        with conn.getresponse() as response:
            require(response.status == 504 and json.load(response)["error"]["code"] == "timeout",
                    "Ошибка при истечении срока до начала потока")
        elapsed = time.monotonic() - start
        require(3 <= elapsed < 7 and mock.cancelled.wait(1), "Не соблюдён срок запроса")
    check_call(service, mock)
    print(f"PASS  {mock.provider} — таймаут за {elapsed:.2f} с, место освобождено")


def refresh(service, mock):
    before = mock.reads, mock.other.connections
    service.command("refresh-" + mock.provider)
    require((mock.reads, mock.other.connections) == (before[0] + 2, before[1]), "Обновление одной стороны")


def check_refresh(service, mock, expected):
    base = payload(mock, mock.slugs[mock.primary])
    for code, status, error in ((401, 403, "provider_access"), (503, 503, "catalog_unavailable"),
                                (307, 503, "catalog_unavailable")):
        mock.page_error = code
        refresh(service, mock)
        provider_info(service, mock, "access_denied" if code == 401 else "stale")
        catalog(service, mock.other)
        reject(service, mock, base, error, status)
        check_call(service, mock.other)
    mock.page_error = None
    original = mock.models
    first = original[0]
    mock.models = []
    refresh(service, mock)
    provider_info(service, mock, "empty")
    catalog(service, mock.other)
    # ответ поставщика с ключом в имени не должен попасть ни в один каталог
    mock.models = [*original[:-1], dict(original[-1], display_name=mock.key)]
    refresh(service, mock)
    provider_info(service, mock, "failed")
    catalog(service, mock.other)
    # неоднозначный id на второй странице исключается целиком
    mock.models = original + [dict(first, display_name="Conflict")]
    refresh(service, mock)
    require(base["model"] not in [row["id"] for row in service.catalog()["data"]], "Доступна неоднозначная модель")
    reject(service, mock, base, "ambiguous_selection")
    mock.models = [dict(first, available=False), *original[1:]]
    refresh(service, mock)
    provider_info(service, mock)
    catalog(service, mock, mock.other)
    reject(service, mock, base, "provider_access", 403)
    mock.models = [*original[1:], dict(first, display_name="Renamed")]
    refresh(service, mock)
    provider_info(service, mock)
    require(catalog(service, mock, mock.other) == expected, "Порядок или подпись сменили идентификатор")
    check_call(service, mock)
    mock.models = original
    refresh(service, mock)
    print("PASS  " + mock.provider + " — сбой второй страницы, конфликт, недоступность и переименование")


def check_rotation(service, mock, expected):
    count = len(mock.calls)
    with held(service, mock) as conn, ExitStack() as stack:
        response = first_delta(stack, conn)
        waiter = queued(stack, service, mock)
        service.command("rotate-" + mock.provider)
        mock.key += "-rotated"
        provider_info(service, mock, "not_loaded")
        catalog(service, mock.other)
        check_call(service, mock.other)
        mock.release.set()
        events = [json.loads(line[6:]) for line in response if line.startswith(b"data: ")]
        done = events[-1]["response"]
        require(events[-1]["type"] == "response.completed" and done["model"] == mock.slugs[mock.primary]
                and done["output"][0]["content"][0]["text"] == "43", "Смена назначения в ходе передачи")
        with waiter.getresponse() as result:
            require(result.status == 503 and json.load(result)["error"]["code"] == "provider_not_configured",
                    "Запрос из очереди сменил учётную запись")
    require(len(mock.calls) == count + 1, "После смены ключа отправлен запрос из прежней очереди")
    reject(service, mock, payload(mock, mock.slugs[mock.primary]), "unsupported_model")
    refresh(service, mock)
    require(catalog(service, mock, mock.other) == expected, "Подмена маршрутов при замене ключа")
    require(not provider_info(service, mock), "Новый ключ унаследовал подтверждение прежнего")
    check_call(service, mock)
    print("PASS  " + mock.provider + " — смена ключа во время потока и ожидания в очереди")


def check_single(dll, state, only):
    with providers() as mocks, catalog_service(dll, state, *mocks, only=only) as service:
        enabled = [mock for mock in mocks if mock.provider == only]
        aliases = catalog(service, *enabled)
        for mock in mocks:
            require(mock.reads == (2 if mock in enabled else 0) and not mock.calls, "Загрузка по отсутствующему ключу")
            provider_info(service, mock, "ready" if mock in enabled else "no_key")
        with request(service.port, service.route + "/health") as res:
            require(json.load(res) == {"ready": True}, "Готовность без двух подключений")
        if enabled:
            mock = enabled[0]
            bind(mock, aliases)
            check_call(service, mock)
        else:
            reject(service, mocks[0], dict(input="test"), "provider_not_configured", 503)
            reject(service, mocks[0], dict(model=ALIAS, input="test"), "provider_not_configured", 503)
            service.command("refresh")
            require(not any(mock.connections for mock in mocks), "Обращение без ключей")
    print("PASS  Состав подключений " + only)


def bind(mock, aliases):
    mock.primary = mock.models[0]["id"]
    mock.slugs = {raw: slug for (owner, raw), slug in aliases.items() if owner == mock.provider}


def check_removal(service, mock):
    service.command("remove-" + mock.provider)
    provider_info(service, mock, "no_key")
    body = payload(mock, mock.slugs[mock.primary])
    if service.enabled:
        catalog(service, mock.other)
        reject(service, mock, body, "unsupported_model")
        check_call(service, mock.other)
    else:
        catalog(service)
        reject(service, mock, body, "provider_not_configured", 503)


def check_shutdown(dll, root):
    for name, command in (("quit", b"refresh-cloudru\n"), ("EOF", b"refresh\n")):
        with providers() as (cloud, sber):
            with catalog_service(dll, root / name, cloud, sber, eof=name == "EOF") as service:
                # отправляем без ожидания ready, чтобы закрыть службу во время чтения второй страницы
                targets = (cloud, sber) if name == "EOF" else (cloud,)
                for mock in targets:
                    mock.mode = "hold-page"
                    mock.release.clear()
                service.child.stdin.write(command)
                require(all(mock.waiting.wait(2) for mock in targets), "Нет незавершенного запроса каталога")
                start = time.monotonic()
            require(all(mock.cancelled.wait(1) for mock in targets), "Служба не оборвала соединение при выходе")
            elapsed = time.monotonic() - start
            require(elapsed < 3, "Выход ожидает таймаута каталога")
            print(f"PASS  {name} при обновлении каталога, запрос прерван за {elapsed:.3f} с")


def check(dll):
    with tempfile.TemporaryDirectory(prefix="ami-catalog-") as folder:
        root = Path(folder).resolve()
        for only in ("none", "cloudru", "sber"):
            check_single(dll, root / only, only)
        check_shutdown(dll, root)
        state = root / "both"
        with providers() as mocks:
            with catalog_service(dll, state, *mocks) as service:
                aliases = catalog(service, *mocks)
                for mock in mocks:
                    require(mock.reads == 2 and not mock.calls, "Загрузка страниц при старте")
                    require(not provider_info(service, mock), "Загрузка каталога засчитана как ответ модели")
                    bind(mock, aliases)
                for mock in mocks:
                    check_selection(service, mock)
                    check_search(service, mock)
                    check_errors(service, mock)
                    check_cancellation(service, mock)
                    check_timeout(service, mock)
                    check_refresh(service, mock, aliases)
                service.command("refresh")
                require(catalog(service, *mocks) == aliases, "Потеря маршрутов при общем обновлении")
            with catalog_service(dll, state, *mocks) as service:
                require(catalog(service, *mocks) == aliases, "Изменились маршруты после перезапуска")
                for mock in mocks:
                    check_call(service, mock)
                    check_rotation(service, mock, aliases)
                for mock in mocks:
                    check_removal(service, mock)
                    print(f"PASS  {mock.provider} — удаление, всего страниц {mock.reads}, генераций {len(mock.calls)}")
        # вторая сторона должна работать независимо от порядка отключения
        with providers() as mocks, catalog_service(dll, root / "reverse", *mocks) as service:
            require(catalog(service, *mocks) == aliases, "Изменились маршруты в новом состоянии")
            for mock in mocks:
                bind(mock, aliases)
            check_removal(service, mocks[1])
            print("PASS  Удаление Sber оставило выбранную модель Cloud.ru доступной")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("dll", type=Path)
    dll = parser.parse_args().dll
    if sys.platform != "darwin" or os.getuid() == 0:
        parser.error("Требуется macOS, запуск от обычного пользователя")
    if not dll.is_absolute() or dll.name != "Ami.Tests.dll" or not dll.is_file() or not shutil.which("dotnet"):
        parser.error("Нужны dotnet и абсолютный путь к опубликованной Ami.Tests.dll")
    check(dll.resolve())


if __name__ == "__main__":
    main()
