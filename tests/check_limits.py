"""HTTP-проверка Retry-After, ошибок и отмены AMI на двух loopback-имитаторах."""

import argparse
from contextlib import contextmanager, ExitStack
from datetime import datetime, timezone
from email.utils import formatdate
import hashlib
import io
import json
import math
from pathlib import Path
import select
import tempfile
import time

from check_catalog import (
    PLAIN, PRIVATE, TOOL, Provider, bind, catalog, catalog_service, check_call,
    check_timeout, first_delta, held, models, payload, pending, safe,
)
from check_connections import receiver
from check_service import LOOPBACK, request, require


EXTRA_HEADERS = ("X-Provider-Secret", "X-RateLimit-Limit", "Set-Cookie", "Location", "WWW-Authenticate")


class LimitProvider(Provider):
    def end_headers(self):
        mock = self.server
        if mock.inject:
            for value in mock.retry_values:
                self.send_header("Retry-After", value)
            self.send_header("X-Provider-Secret", PRIVATE)
            self.send_header("X-RateLimit-Limit", "25")
            self.send_header("Set-Cookie", "upstream=" + PRIVATE)
            self.send_header("Location", f"http://{LOOPBACK}:{mock.other.server_port}/unexpected")
            self.send_header("WWW-Authenticate", 'Bearer error="' + PRIVATE + '"')
        super().end_headers()

    def do_POST(self):
        size = int(self.headers.get("Content-Length", 0))
        require(self.path == "/v1/chat/completions" and 0 < size <= 4 * 1024 * 1024,
                "Адрес или размер запроса имитатора")
        raw = self.rfile.read(size)
        data = json.loads(raw)
        mock = self.server
        # хеш нужен только для сравнения двух синтетических запросов после результата функции
        canonical = json.dumps(data, sort_keys=True, separators=(",", ":")).encode()
        mock.digests.append(hashlib.sha256(canonical).digest())
        if mock.expect_result:
            previous, result = data["messages"][-2:]
            call, = previous["tool_calls"]
            require(call["id"] == result["tool_call_id"] == "fixture-call" and
                    result["role"] == "tool" and result["content"] == "1" and
                    json.loads(call["function"]["arguments"]) == {"n": 1},
                    "Потеря идентификатора или результата функции")

        if mock.mode in ("stream-limit", "headers-hold"):
            self.stream_failure(data)
            return

        # обычная проверка назначения, ключа и параметров остается в исходном имитаторе
        source = self.rfile
        try:
            self.rfile = io.BytesIO(raw)
            super().do_POST()
        finally:
            self.rfile = source

    def stream_failure(self, data):
        self.authorize()
        mock = self.server
        require(data["model"] == mock.primary and data["stream"] is True and
                data.get("reasoning_effort") == "high" and
                "probe-" + mock.other.provider not in json.dumps(data["messages"]),
                "Подмена в открытом потоке")
        mock.calls.append((data["model"], "high"))
        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.send_header("Connection", "close")
        self.end_headers()
        if mock.mode == "headers-hold":
            self.paused()
            return
        chunk = dict(id="fixture", object="chat.completion.chunk", model=data["model"],
                     choices=[dict(index=0, delta=dict(role="assistant", content="4"), finish_reason=None)])
        self.wfile.write(b"data: " + json.dumps(chunk).encode() + b"\n\n")
        self.wfile.write(b"data: " + json.dumps(dict(error=dict(
            code="rate_limit_exceeded", message=PRIVATE))).encode() + b"\n\n")
        self.wfile.flush()


@contextmanager
def providers():
    with receiver(LimitProvider) as cloud, receiver(LimitProvider) as sber:
        for mock, other, provider in ((cloud, sber, "cloudru"), (sber, cloud, "sber")):
            mock.provider = provider
            mock.other = other
            mock.key = "fixture-" + provider
            mock.models = models(provider)
            mock.calls = []
            mock.digests = []
            mock.reads = 0
            mock.reply = "43"
            mock.mode = "ready"
            mock.page_error = None
            mock.inject = False
            mock.retry_values = ()
            mock.expect_result = False
        yield cloud, sber


def clean_headers(response):
    require(all(not response.headers.get_all(name) for name in EXTRA_HEADERS),
            "Пропущены служебные заголовки провайдера")
    require(not any(PRIVATE in value for _, value in response.getheaders()), "Чужие данные в заголовках")


def error_response(service, response, status, code, expected):
    require(response.status == status and response.getheader("Content-Type", "").startswith("application/json"),
            "Неверный HTTP-код или media type")
    clean_headers(response)
    values = response.headers.get_all("Retry-After") or []
    require(values == expected, "Неверный Retry-After")
    body = json.load(response)
    safe(body, service)
    require(set(body) == {"error"} and body["error"]["code"] == code and
            body["error"]["type"] == "gateway_error" and
            isinstance(body["error"]["message"], str) and body["error"]["message"].startswith("AMI."),
            "Форма безопасной ошибки")


def reject_upstream(service, mock, body, values, expected, *, mode=429, status=429, code="provider_limit"):
    before = len(mock.calls), len(mock.digests), mock.other.connections
    mock.mode = mode
    mock.inject = True
    mock.retry_values = values
    started = time.monotonic()
    with request(service.port, service.route + "/responses", status, body) as response:
        error_response(service, response, status, code, expected)
    elapsed = time.monotonic() - started
    require(elapsed < 2 and (len(mock.calls), len(mock.digests), mock.other.connections) ==
            (before[0] + 1, before[1] + 1, before[2]) and mock.calls[-1] == (mock.primary, "high"),
            "Ожидание, скрытый повтор или подмена")
    mock.inject = False
    mock.mode = "ready"


def check_headers(service, mock):
    body = payload(mock, mock.slugs[mock.primary], "high", stream=True)
    cases = [
        (("1",), ["1"]), (("15",), ["15"]), (("60",), ["60"]), ((), []),
        (("0",), []), (("-1",), []), (("61",), []), (("99999999999999999999",), []),
        (("1.5",), []), (("+1",), []), (("two",), []), (("",), []),
        (("2", "3"), []), (("2", "2"), []), (("2, 3",), []),
    ]
    for supplied, expected in cases:
        reject_upstream(service, mock, body, supplied, expected)
        check_call(service, mock.other)

    # для будущей даты проверяем точное округление относительно ограниченного интервала времени
    for seconds in (15, 60, -5, 120):
        timestamp = int(time.time()) + seconds
        value = formatdate(timestamp, usegmt=True)
        before = len(mock.calls), mock.other.connections
        mock.mode = 429
        mock.inject = True
        mock.retry_values = (value,)
        start = time.time()
        with request(service.port, service.route + "/responses", 429, body) as result:
            finish = time.time()
            expected = result.headers.get_all("Retry-After") or []
            if 0 < seconds <= 60:
                require(len(expected) == 1 and expected[0].isascii() and expected[0].isdigit() and
                        max(1, math.ceil(timestamp - finish)) <= int(expected[0]) <=
                        min(60, math.ceil(timestamp - start)), "IMF-fixdate не нормализована в секунды")
            else:
                require(not expected, "Просроченная или чрезмерная дата принята")
            error_response(service, result, 429, "provider_limit", expected)
        require((len(mock.calls), mock.other.connections) == (before[0]+1, before[1]) and
                mock.calls[-1] == (mock.primary, "high"), "Повтор или подмена при обработке даты")
        mock.mode = "ready"
        mock.inject = False
        check_call(service, mock.other)
    # дата допустима только в одиночном экземпляре и каноническом формате IMF-fixdate
    date = formatdate(time.time() + 15, usegmt=True)
    obsolete = datetime.fromtimestamp(time.time() + 15, timezone.utc).strftime("%A, %d-%b-%y %H:%M:%S GMT")
    for supplied in ((date, date), (date, "2"), (obsolete,)):
        reject_upstream(service, mock, body, supplied, [])
    for mode, status, code in ((401, 401, "provider_auth"), (403, 403, "provider_access"),
                               (503, 502, "provider_error")):
        reject_upstream(service, mock, body, ("15",), [], mode=mode, status=status, code=code)
        check_call(service, mock.other)

    before = len(mock.calls), mock.other.connections
    mock.inject = True
    mock.retry_values = ("2",)
    with request(service.port, service.route + "/responses", 200, body) as result:
        clean_headers(result)
        require(not result.headers.get_all("Retry-After"), "Retry-After на успешном SSE")
        events = [json.loads(line[6:]) for line in result if line.startswith(b"data: ")]
    safe(events, service)
    require(events[-1]["type"] == "response.completed" and
            "".join(row["delta"] for row in events if row["type"] == "response.output_text.delta") == mock.reply and
            (len(mock.calls), mock.other.connections) == (before[0]+1, before[1]) and
            mock.calls[-1] == (mock.primary, "high"), "Восстановление после HTTP 429")
    mock.inject = False
    print(f"PASS  {mock.provider} — числа, даты, дубликаты, неизвестные сроки и заголовки")


def check_tool_retry(service, mock):
    mock.mode = "tool"
    item = check_call(service, mock, effort="high", tools=[TOOL], stream=True)
    require(item["call_id"] == "fixture-call" and json.loads(item["arguments"]) == {"n": 1},
            "Исходное событие функции")
    # фиктивный результат вычислен один раз, затем одинаковое тело отправляется явно дважды
    executions = 0

    def execute_fixture(arguments):
        nonlocal executions
        executions += 1
        return str(arguments["n"])

    result = execute_fixture(json.loads(item["arguments"]))
    question = payload(mock, mock.slugs[mock.primary])["input"]
    history = [dict(role="user", content=question), item,
               dict(type="function_call_output", call_id=item["call_id"], output=result)]
    body = payload(mock, mock.slugs[mock.primary], "high", input=history, tools=[TOOL], stream=True)
    mock.expect_result = True
    before = len(mock.calls), len(mock.digests), mock.other.connections
    reject_upstream(service, mock, body, ("1",), ["1"])
    time.sleep(1.1)
    require((len(mock.calls), len(mock.digests), mock.other.connections) ==
            (before[0]+1, before[1]+1, before[2]), "AMI повторила запрос без нового обращения клиента")
    mock.mode = "tool-result"
    check_call(service, mock, effort="high", input=history, tools=[TOOL], stream=True)
    require(executions == 1 and len(mock.digests) == before[1]+2 and
            mock.digests[-2] == mock.digests[-1] and len(mock.calls) == before[0]+2
            and mock.other.connections == before[2], "Повтор изменил результат или входные данные")
    mock.expect_result = False
    mock.mode = "ready"
    print(f"PASS  {mock.provider} — явный повтор после результата функции, один результат и два POST")


def check_stream_error(service, mock):
    body = payload(mock, mock.slugs[mock.primary], "high", stream=True)
    before = len(mock.calls), mock.other.connections
    mock.mode = "stream-limit"
    mock.inject = True
    mock.retry_values = ("2",)
    with request(service.port, service.route + "/responses", 200, body) as response:
        clean_headers(response)
        require(not response.headers.get_all("Retry-After"), "Retry-After после начала потока")
        events = [json.loads(line[6:]) for line in response if line.startswith(b"data: ")]
    safe(events, service)
    terminal = [row for row in events if row["type"] in
                ("response.completed", "response.failed", "response.incomplete")]
    require(len(terminal) == 1 and terminal[-1] == events[-1] and
            terminal[0]["type"] == "response.failed" and terminal[0]["response"]["output"] == [] and
            "".join(row["delta"] for row in events if row["type"] == "response.output_text.delta") == "4" and
            (len(mock.calls), mock.other.connections) == (before[0]+1, before[1]), "Ошибка потока или его скрытый повтор")
    mock.mode = "ready"
    mock.inject = False
    check_call(service, mock)
    print(f"PASS  {mock.provider} — после начала SSE отказ завершает поток без повтора")


def check_busy_and_cancel(service, mock):
    before = len(mock.calls)
    with held(service, mock) as conn, ExitStack() as stack:
        live = first_delta(stack, conn)
        body = payload(mock, mock.slugs[PLAIN], stream=True)
        waiters = [stack.enter_context(pending(service, body)) for _ in range(2)]
        readable = select.select([client.sock for client in waiters], [], [], 1)[0]
        require(len(readable) == 1, "Ожидалось одно место в очереди и один busy")
        rejected = next(client for client in waiters if client.sock in readable)
        with rejected.getresponse() as result:
            error_response(service, result, 429, "busy", [])
        waiter = next(client for client in waiters if client is not rejected)
        waiter.close()
        check_call(service, mock.other)
        live.close()
        conn.close()
        require(mock.cancelled.wait(2), "Не отменен активный поток")
    check_call(service, mock)
    require(mock.calls[before:] == [(mock.primary, "high"), (mock.primary, "none")],
            "Отмененный запрос из очереди дошел до поставщика")
    print(f"PASS  {mock.provider} — busy без Retry-After, отмена очереди/потока и независимость")


def check_after_headers_cancel(service, mock):
    before = len(mock.calls)
    with held(service, mock, "headers-hold") as conn:
        with conn.getresponse() as result:
            require(result.status == 200, "Не открылись заголовки SSE")
            for line in result:
                if line.startswith(b"data: "):
                    require(json.loads(line[6:])["type"] == "response.created", "Перед отменой уже пришел текст")
                    break
            else:
                raise AssertionError("Отсутствует начало SSE")
            check_call(service, mock.other)
            result.close()
            conn.close()
            require(mock.cancelled.wait(2), "Не отменен поток после заголовков")
    check_call(service, mock)
    require(mock.calls[before:] == [(mock.primary, "high"), (mock.primary, "none")],
            "Повтор после отмены заголовков")
    print(f"PASS  {mock.provider} — отмена после заголовков до первого текста")


def check_before_headers_cancel(service, mock):
    before = len(mock.calls)
    with held(service, mock, "timeout") as conn:
        check_call(service, mock.other)
        conn.close()
        require(mock.cancelled.wait(2), "Ожидание заголовков не отменено")
    check_call(service, mock)
    require(mock.calls[before:] == [(mock.primary, "high"), (mock.primary, "none")],
            "Повтор после отмены ожидания заголовков")
    print(f"PASS  {mock.provider} — отмена до поступления заголовков")


def run(dll):
    with tempfile.TemporaryDirectory(prefix="ami-limits-") as folder, providers() as mocks:
        with catalog_service(dll, Path(folder).resolve() / "state", *mocks) as service:
            aliases = catalog(service, *mocks)
            for mock in mocks:
                bind(mock, aliases)
            for mock in mocks:
                check_headers(service, mock)
                check_tool_retry(service, mock)
                check_stream_error(service, mock)
                check_busy_and_cancel(service, mock)
                check_before_headers_cancel(service, mock)
                check_after_headers_cancel(service, mock)
                check_timeout(service, mock)
            print(f"PASS  Cloud.ru POST={len(mocks[0].calls)}, Sber POST={len(mocks[1].calls)}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("dll", type=Path)
    args = parser.parse_args()
    try:
        require(args.dll.is_file(), "Отсутствует тестовая сборка")
        run(str(args.dll.resolve()))
    except Exception as error:
        message = str(error) if type(error) is AssertionError else type(error).__name__
        print("FAIL  " + message)
        raise SystemExit(1) from None


if __name__ == "__main__":
    main()
