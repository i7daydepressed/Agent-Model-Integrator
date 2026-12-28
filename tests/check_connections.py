"""Проверка прав на поиск через локальную службу AMI и два имитатора на macOS."""

import argparse
from concurrent.futures import ThreadPoolExecutor
import contextlib
import copy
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
import threading
import time

from check_service import (
    ALIAS, LOOPBACK, MODEL, check_free, check_listener, exited, free_port, prefix, request, require, status,
)
from fixture_search import ALLOWED_HEADERS, CALL, INITIALIZE, PROTOCOL, QUERY, SESSION, SOURCE_URL, ExaFixture


SECOND = "fixture-second"
MODELS = {ALIAS: MODEL, SECOND: "Fixture/Second"}
TURN = "x-codex-turn-metadata"
CHANNEL = "X-AMI-Channel"
NAMESPACE = "mcp__ami_search"
TOOL = dict(type="function", name="web_search", description="Synthetic search", parameters={
    "type": "object", "properties": {"query": {"type": "string"}}, "required": ["query"],
    "additionalProperties": False,
})
GROUP = dict(type="namespace", name=NAMESPACE, description="Synthetic MCP", tools=[TOOL])
QUESTION = "Find a synthetic source."
AUTH_ERROR = "Simulate an authorization error."


class Receiver(http.server.ThreadingHTTPServer):
    def __init__(self, handler):
        super().__init__((LOOPBACK, 0), handler)
        self.connections = 0
        self.calls = 0
        self.expected = 0
        self.failed = False
        self.key = "fixture-service"
        self.waiting = threading.Event()
        self.release = threading.Event()
        self.release.set()
        self.wait_disconnect = False
        self.cancelled = threading.Event()

    def get_request(self):
        conn = super().get_request()
        self.connections += 1
        return conn

    def handle_error(self, *_):
        # не выводим заголовки или тела при ошибке имитатора
        self.failed = True


@contextlib.contextmanager
def receiver(handler):
    with Receiver(handler) as server:
        thread = threading.Thread(target=server.serve_forever, args=(0.05,), daemon=True)
        thread.start()
        try:
            yield server
        finally:
            server.release.set()
            server.shutdown()
            thread.join()
        require(not server.failed, "Имитатор получил неожиданные данные")


class Handler(http.server.BaseHTTPRequestHandler):
    def end_headers(self):
        # после ответа имитатор закрывает сокет, в том числе между шагами MCP
        self.send_header("Connection", "close")
        super().end_headers()

    def log_message(self, *_):
        pass

    def read(self, path):
        n = int(self.headers.get("Content-Length", "0"))
        require(self.path == path and 0 < n <= 65_536, "Путь или размер запроса к имитатору")
        require(CHANNEL not in self.headers and TURN not in self.headers, "Переданы служебные заголовки")
        return json.loads(self.rfile.read(n))


class Model(Handler):
    def do_POST(self):
        body = self.read("/v1/chat/completions")
        model = body["model"]
        require(model in MODELS.values() and self.headers.get("Authorization") == "Bearer " + self.server.key,
                "Неожиданная модель или ключ")
        self.server.calls += 1
        if body["messages"][-1] == dict(role="user", content=AUTH_ERROR):
            detail = json.dumps({"message": "fixture-private", "key": self.server.key}).encode()
            ExaFixture.reply(self, 401, detail)
            return
        require(body["messages"][-1] == dict(role="user", content=QUESTION) and body["stream"] is True,
                "Сообщение или режим передачи")
        name = NAMESPACE + "__web_search"
        require([tool["function"]["name"] for tool in body["tools"]] == [name], "Имя инструмента")
        call_id = "call_" + str(self.server.calls) + ("_first" if model == MODEL else "_second")
        args = json.dumps(dict(query=QUERY))
        first = dict(index=0, id=call_id, type="function", function=dict(name=name, arguments=args[:5]))
        rest = dict(index=0, function=dict(arguments=args[5:]))
        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.end_headers()
        for delta, finish in ((dict(role="assistant", tool_calls=[first]), None),
                              (dict(tool_calls=[rest]), None), ({}, "tool_calls")):
            chunk = dict(id="fixture", object="chat.completion.chunk", model=model,
                         choices=[dict(index=0, delta=delta, finish_reason=finish)])
            self.wfile.write(b"data: " + json.dumps(chunk).encode() + b"\n\n")
        self.wfile.write(b"data: [DONE]\n\n")


class Search(Handler):
    def do_POST(self):
        data = self.read("/mcp")
        require({k.lower() for k in self.headers} <= ALLOWED_HEADERS, "Лишние заголовки у поиска")
        session = (self.headers.get("Mcp-Session-Id"), self.headers.get("MCP-Protocol-Version"))
        if data == ExaFixture.request("initialize", INITIALIZE, 1):
            require(session == (None, None), "Лишние поля при открытии сеанса")
            result = dict(protocolVersion=PROTOCOL, capabilities=dict(tools={}),
                          serverInfo=dict(name="fixture", version="1"))
            ExaFixture.reply(self, 200, ExaFixture.rpc(1, result), headers={"Mcp-Session-Id": SESSION})
            return
        require(session == (SESSION, PROTOCOL), "Нет подтверждения сеанса поиска")
        if data == ExaFixture.request("notifications/initialized", {}, None):
            # задерживаем последний ответ до отмены клиентом или изменения прав
            self.server.waiting.set()
            if self.server.wait_disconnect:
                if select.select([self.connection], [], [], 4)[0]:
                    try:
                        if not self.connection.recv(1):
                            self.server.cancelled.set()
                    except ConnectionResetError:
                        self.server.cancelled.set()
                return
            require(self.server.release.wait(6), "Не снята задержка имитатора")
            try:
                ExaFixture.reply(self, 202, b"")
            except ConnectionError:
                pass
            return
        self.server.calls += 1
        require(data == ExaFixture.request("tools/call", CALL, 2), "Состав данных, переданных поиску")
        text = f"Title: Synthetic source\nURL: {SOURCE_URL}\nHighlights:\nSynthetic excerpt."
        result = dict(content=[dict(type="text", text=text)])
        ExaFixture.reply(self, 200, ExaFixture.rpc(2, result))


@contextlib.contextmanager
def service(dll, state, model, search):
    port = free_port()
    home = str(state.parent)
    env = dict(HOME=home, CFFIXED_USER_HOME=home, TMPDIR=home + "/", PATH=os.defpath,
               DOTNET_CLI_HOME=home, DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_NOLOGO="1",
               AMI_TEST_STATE=str(state), AMI_PORT=str(port), AMI_TEST_UPSTREAM=str(model.server_port),
               AMI_TEST_SEARCH=str(search.server_port))
    with subprocess.Popen([shutil.which("dotnet"), dll, "connections"], cwd=home, env=env, bufsize=0,
                          stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE) as child:
        try:
            ready = status(child, "ready")
            check_listener(child, port)
            bench = Bench(child, ready, port, prefix(state), search)
            yield bench
            bench.command("quit")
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


class Bench:
    def __init__(self, child, ready, port, route, search):
        self.child, self.ready = child, ready
        self.port, self.route, self.search = port, route, search

    def command(self, name, *, verified=None):
        self.child.stdin.write((name + "\n").encode())
        if name == "remove":
            self.ready["configured"] = False
        expected = dict(self.ready, state="stopped" if name == "quit" else "ready")
        deadline = time.monotonic() + 8
        line = bytearray()
        while not line.endswith(b"\n"):
            left = deadline - time.monotonic()
            require(left > 0 and select.select([self.child.stdout], [], [], left)[0], "Нет статуса службы")
            part = os.read(self.child.stdout.fileno(), 4096)
            require(part and len(part) + len(line) <= 4096, "Размер статуса службы")
            line.extend(part)
        reply = json.loads(line)
        if name == "access":
            require(type(verified) is bool and reply.pop("verified", None) is verified,
                    "Неверный статус доступа к первой модели")
        require(reply == expected, "Изменён экземпляр, статус или набор полей после " + name)

    def catalog(self, expected):
        with request(self.port, self.route + "/models") as res:
            catalog = json.load(res)
        require(sorted(row["id"] for row in catalog["data"]) == sorted(expected)
                and sorted(row["slug"] for row in catalog["models"]) == sorted(expected), "Каталог моделей")

    def issue(self, thread="chat-a", alias=ALIAS, *, turn="turn-a", channel="fixture-response-a",
              stream=True, session=True, metadata=True):
        # идентификаторы для MCP берем только из готового ответа AMI
        info = dict(thread_id=thread, turn_id=turn, model=alias)
        if session:
            info["session_id"] = thread
        headers = {CHANNEL: channel} if channel else {}
        if metadata:
            headers[TURN] = json.dumps(info)
        body = dict(model=alias, input=QUESTION, stream=stream, tools=[GROUP])
        with request(self.port, self.route + "/responses", data=body, headers=headers) as res:
            if stream:
                events = [json.loads(line[6:]) for line in res if line.startswith(b"data: ")]
                require(events[-1]["type"] == "response.completed", "Нет конца потока")
                response = events[-1]["response"]
                done = [e["item"] for e in events if e["type"] == "response.output_item.done"]
                require(done == response["output"], "Разные вызовы в потоке и в готовом ответе")
            else:
                response = json.load(res)
        require(response["status"] == "completed" and response["model"] == alias, "Ответ другой модели")
        item, = response["output"]
        suffix = "_first" if alias == ALIAS else "_second"
        require(item["type"] == "function_call" and item["namespace"] == NAMESPACE and item["name"] == "web_search"
                and item["call_id"].endswith(suffix) and item["id"] and json.loads(item["arguments"]) == {"query": QUERY},
                "Неверный вызов инструмента или маршрут к модели")
        meta = dict(threadId=thread, callId=item["call_id"], itemId=item["id"])
        if session:
            meta["sessionId"] = thread
        meta[TURN] = info
        return dict(jsonrpc="2.0", method="tools/call", id=1,
                    params={"name": item["name"], "arguments": json.loads(item["arguments"]), "_meta": meta})

    def invoke(self, packet, channel="fixture-mcp-a"):
        headers = {"MCP-Protocol-Version": PROTOCOL}
        if channel:
            headers[CHANNEL] = channel
        with request(self.port, self.route + "/mcp", data=packet, headers=headers) as res:
            reply = json.load(res)
        require(reply["jsonrpc"] == "2.0" and reply["id"] == packet["id"], "Ответ на чужой запрос MCP")
        result = reply["result"]
        text = result["content"][0]["text"]
        require(text and QUERY not in text and self.route not in text and "fixture-" not in text, "Данные в ответе MCP")
        require(result["isError"] is (SOURCE_URL not in text), "Признак ошибки расходится с результатом поиска")
        return not result["isError"]

    def deny(self, packet, channel="fixture-mcp-a"):
        count = self.search.connections
        require(not self.invoke(packet, channel), "Разрешён неподтверждённый вызов")
        require(self.search.connections == count, "Соединение при отказе в поиске")

    def accept(self, packet, channel="fixture-mcp-a"):
        count = self.search.calls
        require(self.invoke(packet, channel) and self.search.calls == count + 1, "Ожидался один поиск")
        self.search.expected += 1

    def native(self):
        count = self.search.connections
        body = dict(id="chat-a", model=ALIAS, commands={"search_query": [{"q": QUERY}]},
                    settings=dict(external_web_access=True, allowed_callers=["direct"]))
        headers = {CHANNEL: "fixture-mcp-a", "Authorization": "Bearer ami-loopback"}
        with request(self.port, self.route + "/alpha/search", 404, body, headers) as res:
            require(not res.read() and self.search.connections == count, "Доступен встроенный поиск")


def check_identity(bench):
    for channel, count in ((None, 0), ("fixture-response-a", 0), ("fixture-mcp-a", 1)):
        headers = {CHANNEL: channel} if channel else {}
        body = dict(jsonrpc="2.0", method="tools/list", id=1)
        with request(bench.port, bench.route + "/mcp", data=body, headers=headers) as res:
            require(len(json.load(res)["result"]["tools"]) == count, "Доступность инструмента на канале MCP")
    first = bench.issue()
    bench.command("access", verified=True)
    bench.deny(first)
    bench.deny(bench.issue(alias=SECOND))
    before = bench.issue()
    bench.command("allow")
    bench.deny(before)
    with ThreadPoolExecutor(max_workers=2) as pool:
        first = pool.submit(bench.issue)
        second = pool.submit(bench.issue, "chat-b", SECOND)
        packet, other = first.result(), second.result()
    bench.deny(other)
    bench.native()

    # одна и та же строка и те же идентификаторы на чужом или неподтвержденном канале
    for channel in (None, "fixture-mcp-b", "fixture-response-a"):
        bench.deny(packet, channel)

    for path in (("arguments", "query"), ("_meta", "itemId"), ("_meta", "callId"), ("_meta", "threadId"),
                 ("_meta", "sessionId"), ("_meta", "turnId"), ("_meta", TURN, "thread_id"),
                 ("_meta", TURN, "turn_id"), ("_meta", TURN, "model"), ("_meta", TURN, "session_id")):
        altered = copy.deepcopy(packet)
        obj = altered["params"]
        for key in path[:-1]:
            obj = obj[key]
        obj[path[-1]] = "different"
        bench.deny(altered)
    absent = copy.deepcopy(packet)
    del absent["params"]["_meta"]
    bench.deny(absent)
    duplicate = copy.deepcopy(packet)
    fields = duplicate["params"]["_meta"]
    fields[TURN] = '{"turn_id":"different",' + json.dumps(fields[TURN])[1:]
    bench.deny(duplicate)
    bench.accept(packet)
    bench.deny(packet)
    bench.deny(dict(packet, id=2))

    for channel in (None, "fixture-mcp-a"):
        bench.deny(bench.issue(channel=channel))
    bench.deny(bench.issue(metadata=False))
    second_client = bench.issue(channel="fixture-response-b", stream=False, session=False)
    bench.deny(second_client)
    extra = copy.deepcopy(second_client)
    extra["params"]["_meta"]["sessionId"] = "chat-a"
    extra["params"]["_meta"][TURN]["session_id"] = "chat-a"
    bench.deny(extra, "fixture-mcp-b")
    meta = second_client["params"]["_meta"]
    meta[TURN] = json.dumps(meta[TURN])
    bench.accept(second_client, "fixture-mcp-b")
    print("PASS  Два чата, два канала, сверка вызова, повтор и запрет встроенного поиска")


def check_revoke(bench):
    packet = bench.issue()
    search = bench.search
    count = search.calls
    search.waiting.clear()
    search.release.clear()
    with ThreadPoolExecutor(max_workers=1) as pool:
        active = pool.submit(bench.invoke, packet)
        try:
            require(search.waiting.wait(3), "Не начато подключение к поиску")
            bench.deny(dict(packet, id=2))
            bench.command("deny")
            bench.command("allow")
        finally:
            search.release.set()
        require(not active.result() and search.calls == count, "Отозванный вызов отправил строку")
    bench.deny(packet)
    bench.accept(bench.issue())
    bench.accept(bench.issue())
    print("PASS  Отзыв и повторное включение во время подключения, два новых поиска без смены права")


def check_cancel(bench):
    packet = bench.issue()
    search = bench.search
    count = search.calls
    search.waiting.clear()
    search.wait_disconnect = True
    headers = {CHANNEL: "fixture-mcp-a", "MCP-Protocol-Version": PROTOCOL, "Content-Type": "application/json"}
    with contextlib.closing(http.client.HTTPConnection(LOOPBACK, bench.port, timeout=5)) as conn:
        conn.request("POST", bench.route + "/mcp", json.dumps(packet), headers)
        require(search.waiting.wait(3), "Поиск не начался перед отменой")
    require(search.cancelled.wait(3) and search.calls == count, "Отмена не прервала подключение до отправки")
    search.wait_disconnect = False
    bench.deny(packet)
    bench.accept(bench.issue())
    print("PASS  Отключение клиента прервало поиск и сохранило право на новый вызов")


def check_switch(bench):
    obsolete = bench.issue()
    newer = bench.issue(turn="turn-b")
    bench.deny(obsolete)
    bench.accept(newer)
    bench.command("allow-second")
    old = bench.issue()
    second = bench.issue(alias=SECOND)
    current = bench.issue()
    # возврат той же модели в тот же ход не восстанавливает прежний вызов
    bench.deny(old)
    bench.deny(second)
    bench.accept(current)
    bench.accept(bench.issue(alias=SECOND))
    bench.command("deny-second")
    bench.deny(bench.issue(alias=SECOND))
    print("PASS  Смена хода, смена модели и возврат к прежней паре")


def check_unknown(bench, model):
    old = bench.issue()
    other = bench.issue("chat-b")
    count = model.connections
    turn = dict(thread_id="chat-a", session_id="chat-a", turn_id="turn-b", model="unknown")
    headers = {CHANNEL: "fixture-response-a", TURN: json.dumps(turn)}
    body = dict(model="unknown", input=QUESTION)
    with request(bench.port, bench.route + "/responses", 400, body, headers) as res:
        require(json.load(res)["error"]["code"] == "unsupported_model" and model.connections == count,
                "Неизвестная модель должна отклоняться локально")
    bench.deny(old)
    bench.accept(other)
    print("PASS  Неизвестная модель закрыла прежний вызов только своего чата")


def check_key(bench, model):
    bench.command("access", verified=True)
    count = model.calls
    with request(bench.port, bench.route + "/responses", 401, dict(model=ALIAS, input=AUTH_ERROR)) as res:
        reply = json.load(res)
    text = json.dumps(reply, ensure_ascii=False).lower()
    require(reply["error"]["code"] == "provider_auth" and model.calls == count + 1
            and "ключ" in text and "настройк" in text
            and not any(value in text for value in ("контейнер", "docker", "fixture-", bench.route)),
            "Сообщение об отказе провайдера должно указывать на настройки и скрывать внутренние данные")
    bench.command("access", verified=False)
    print("PASS  При HTTP 401 служба сбросила подтверждение доступа и скрыла сообщение провайдера")

    bench.command("allow-second")
    first = bench.issue()
    second = bench.issue("chat-b", SECOND)
    bench.command("access", verified=True)
    bench.command("rotate")
    bench.command("access", verified=False)
    model.key = "fixture-rotated"
    bench.deny(first)
    bench.deny(second)
    for alias in MODELS:
        bench.deny(bench.issue(alias=alias))
    bench.command("allow")
    bench.accept(bench.issue())
    pending = bench.issue()
    count = model.connections
    bench.command("remove")
    bench.command("access", verified=False)
    bench.catalog([])
    bench.deny(pending)
    with request(bench.port, bench.route + "/responses", 503, dict(model=ALIAS, input=QUESTION)) as res:
        require(json.load(res)["error"]["code"] == "provider_not_configured" and model.connections == count,
                "Запрос к модели после удаления ключа")
    print("PASS  Замена и удаление ключа, пустой каталог и местный отказ без обращения к модели")


def check(dll):
    with (tempfile.TemporaryDirectory(prefix="ami-connections-") as folder,
          receiver(Model) as model, receiver(Search) as search):
        state = Path(folder).resolve() / "state"
        with service(dll, state, model, search) as bench:
            bench.catalog(MODELS)
            bench.command("access", verified=False)
            require(model.connections == search.connections == 0, "Внешнее обращение при запуске или чтении каталога")
            check_identity(bench)
            check_revoke(bench)
            check_cancel(bench)
            check_switch(bench)
            check_unknown(bench, model)
            pending = bench.issue()
        with service(dll, state, model, search) as bench:
            bench.command("access", verified=False)
            bench.deny(pending)
            bench.deny(bench.issue(alias=SECOND))
            bench.command("access", verified=False)
            bench.accept(bench.issue())
            print("PASS  Доступ к первой модели подтверждает только её ответ")
            print("PASS  После перезапуска сохранилось только право первой модели, ожидающий вызов отклонён")
            check_key(bench, model)
        require(search.calls == search.expected, "Лишняя отправка строки имитатору поиска")
        print(f"PASS  Запросов к имитатору моделей {model.calls}, отправок строки имитатору Exa {search.calls}")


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
