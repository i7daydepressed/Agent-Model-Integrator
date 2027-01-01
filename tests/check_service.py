"""Проверка локальной службы macOS на опубликованном Ami.Tests.dll без рабочего профиля."""

import argparse
import contextlib
import http.client
import http.server
import json
import os
from pathlib import Path
import platform
import re
import select
import shutil
import socket
import stat
import subprocess
import sys
import tempfile
import threading
import time


LOOPBACK = "127.0.0.1"
ALIAS = "giga4-708b"
MODEL = "GigaChat/GigaChat-4-708B-A41"
QUESTION = "17+26"


def require(condition, message):
    if not condition:
        raise AssertionError(message)


class Fixture(http.server.BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def do_GET(self):
        self.server.probes += 1
        self.send_response(200)
        self.end_headers()
        self.wfile.write(b'{"ready":true}')

    def do_POST(self):
        mock = self.server
        mock.calls += 1
        size = int(self.headers.get("Content-Length", 0))
        body = json.loads(self.rfile.read(size)) if 0 < size <= 65_536 else {}
        if not (
            self.path == "/v1/chat/completions"
            and self.headers.get("Authorization") == "Bearer fixture-service"
            and body.get("model") == MODEL
            and body.get("stream") is True
            and body.get("stream_options", {}).get("include_usage") is True
            and body.get("messages", [None])[-1] == {"role": "user", "content": QUESTION}
        ):
            self.send_error(400)
            return

        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.end_headers()

        def chunk(choices, **extra):
            frame = dict(id="fixture", model=MODEL, object="chat.completion.chunk", choices=choices, **extra)
            self.wfile.write(b"data: " + json.dumps(frame).encode() + b"\n\n")

        chunk([dict(index=0, delta=dict(role="assistant", content="4"), finish_reason=None)])
        if mock.mode == "hold":
            # ждем закрытия транспорта вместо искусственного завершения генерации
            mock.waiting.set()
            self.connection.settimeout(12)
            try:
                if not self.connection.recv(1):
                    mock.cancelled.set()
            except ConnectionResetError:
                mock.cancelled.set()
            except TimeoutError:
                pass
            return

        chunk([dict(index=0, delta=dict(content="3"), finish_reason=None)])
        chunk([dict(index=0, delta={}, finish_reason="stop")])
        chunk([], usage=dict(prompt_tokens=5, completion_tokens=2, total_tokens=7))
        self.wfile.write(b"data: [DONE]\n\n")


@contextlib.contextmanager
def upstream(port=0):
    """Выдать локальный имитатор с server_port, calls, mode, waiting и cancelled."""
    with http.server.ThreadingHTTPServer((LOOPBACK, port), Fixture) as mock:
        mock.calls = 0
        mock.probes = 0
        mock.mode = "ready"
        mock.waiting = threading.Event()
        mock.cancelled = threading.Event()
        thread = threading.Thread(target=mock.serve_forever, args=(0.05,), daemon=True)
        thread.start()
        try:
            yield mock
        finally:
            mock.shutdown()
            thread.join()


def prefix(state):
    route = Path(state) / "route"
    for path, mode in ((route.parent, 0o700), (route, 0o600)):
        info = path.lstat()
        require(info.st_uid == os.getuid() and stat.S_IMODE(info.st_mode) == mode, "Права или владелец состояния")
        require(stat.S_ISDIR(info.st_mode) if path == route.parent else stat.S_ISREG(info.st_mode),
                "Неожиданный тип файла состояния")
    value = route.read_text(encoding="ascii").rstrip("\r\n")
    require(re.fullmatch("ami-[0-9a-f]{48}", value), "Неверный формат локального маршрута")
    return "/" + value + "/v1"


@contextlib.contextmanager
def request(port, path, expected=200, data=None, headers=None):
    with contextlib.closing(http.client.HTTPConnection(LOOPBACK, port, timeout=8)) as conn:
        if data is None:
            conn.request("GET", path, headers=headers or {})
        else:
            conn.request("POST", path, json.dumps(data), {"Content-Type": "application/json", **(headers or {})})
        with conn.getresponse() as response:
            require(response.status == expected, f"Ожидался HTTP {expected}, получен {response.status}")
            yield response


def ask(port, state):
    """Отправить контрольный запрос через AMI. Не возвращать и не печатать приватный адрес."""
    body = dict(model=ALIAS, input=QUESTION, stream=False)
    with request(port, prefix(state) + "/responses", data=body) as response:
        reply = json.load(response)
    require(reply["status"] == "completed" and reply["model"] == ALIAS, "Статус или имя модели")
    require(reply["usage"]["total_tokens"] == 7, "Счётчик ответа")
    text = reply["output"][0]["content"][0]["text"]
    require(text == "43", "Ответ имитатора")
    return text


def free_port():
    with socket.socket() as sock:
        sock.bind((LOOPBACK, 0))
        return sock.getsockname()[1]


def check_free(port):
    with socket.socket() as sock:
        sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        sock.bind((LOOPBACK, port))


def check_listener(child, port):
    # сверяем сокеты только своего дочернего процесса, включая IPv6
    result = subprocess.run(
        ["/usr/sbin/lsof", "-nP", "-a", "-p", str(child.pid), "-iTCP", "-sTCP:LISTEN", "-Fn"],
        capture_output=True, timeout=5, text=True,
    )
    listeners = [line[1:] for line in result.stdout.splitlines() if line.startswith("n")]
    require(result.returncode == 0 and listeners == [f"{LOOPBACK}:{port}"], "Ожидался один локальный слушатель")


def status(child, expected):
    # частичная строка тоже должна укладываться в срок
    deadline = time.monotonic() + 12
    line = bytearray()
    while not line.endswith(b"\n"):
        left = deadline - time.monotonic()
        require(left > 0 and select.select([child.stdout], [], [], left)[0], "Нет ответа службы")
        part = os.read(child.stdout.fileno(), 4096)
        require(part and len(line) + len(part) <= 4096, "Неполный или слишком большой статус")
        line.extend(part)

    event = json.loads(line)
    require(event["state"] == expected, "Ожидалось состояние " + expected)
    if expected in {"already_running", "occupied", "state_error"}:
        require(set(event) == {"state"}, "Лишние поля при отказе запуска")
        return event
    require(set(event) == {"state", "version", "pid", "instance", "configured"}, "Поля управления")
    require(event["configured"] is True and event["pid"] == child.pid, "Параметры службы")
    require(re.fullmatch(r"[0-9][a-zA-Z0-9.+-]{1,96}", event["version"]), "Версия службы")
    require(re.fullmatch(r"[a-fA-F0-9-]{32,36}", event["instance"]), "Идентификатор экземпляра")
    require(not any(x in line for x in (b"fixture-service", b"ami-", b"/v1", b"127.0.0.1", b"17+26")),
            "Утечка в статусе")
    return event


def exited(child, success):
    code = child.wait(timeout=6)
    require(code == 0 if success else code > 0, "Код выхода службы")
    require(not child.stdout.read() and not child.stderr.read(), "Лишний вывод процесса")


def stop(child, eof=False):
    if eof:
        child.stdin.close()
    else:
        child.stdin.write(b"quit\n")
    status(child, "stopped")
    exited(child, True)


@contextlib.contextmanager
def service(dll, mock, state, port, expected="ready"):
    other = free_port()
    while other == port:
        other = free_port()
    home = state.parent
    extra = f"http://{LOOPBACK}:{other}"
    env = dict(
        HOME=str(home), CFFIXED_USER_HOME=str(home), TMPDIR=str(home) + "/", PATH=os.defpath,
        DOTNET_CLI_HOME=str(home), DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_NOLOGO="1",
        AMI_TEST_STATE=str(state), AMI_TEST_UPSTREAM=str(mock.server_port), AMI_PORT=str(port),
        Kestrel__Endpoints__Other__Url=extra, ASPNETCORE_URLS=extra, DOTNET_URLS=extra,
        ASPNETCORE_HTTP_PORTS=str(other), ASPNETCORE_PREFERHOSTINGURLS="true", HTTP_PROXY=extra,
    )
    with subprocess.Popen([shutil.which("dotnet"), dll, "service"], cwd=home, env=env, bufsize=0,
                          stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE) as child:
        try:
            initial = status(child, expected)
            if expected == "ready":
                check_listener(child, port)
            else:
                exited(child, False)
            check_free(other)
            yield child, initial
        finally:
            if child.poll() is None:
                child.stdin.close()
                try:
                    child.wait(timeout=6)
                except subprocess.TimeoutExpired:
                    child.kill()
                    child.wait(timeout=5)


def check_http(port, state, mock):
    route = prefix(state)
    with request(port, route + "/health") as response:
        require(json.load(response) == {"ready": True}, "Проверка готовности")
    for target, data, headers in (
        ("/health", None, {}),
        (route + "/health", None, {"Origin": "http://localhost"}),
        (route + "/health", None, {"Host": "localhost"}),
        (route + "/status", None, {}),
        (route + "/quit", {}, {}),
        (route + "/alpha/search", {}, {}),
        (route + "/mcp", {}, {}),
        ("/quit", {}, {}),
    ):
        with request(port, target, 404, data, headers) as response:
            require(not response.read(), "Ответ на недоступный метод должен быть пуст")
    require(mock.calls == mock.probes == 0, "Служебная операция вызвала модель")
    ask(port, state)
    body = dict(model=ALIAS, input=QUESTION, stream=True)
    with request(port, route + "/responses", data=body) as response:
        events = [json.loads(line[6:]) for line in response if line.startswith(b"data: ")]
    text = "".join(e["delta"] for e in events if e["type"] == "response.output_text.delta")
    require(text == "43" and events[-1]["type"] == "response.completed"
            and events[-1]["response"]["status"] == "completed", "Не завершился контрольный поток")
    require(mock.calls == 2, "Число обращений к имитатору")


def interrupt(port, state, child, mock, stop_process=stop):
    mock.mode = "hold"
    body = dict(model=ALIAS, input=QUESTION, stream=True)
    with request(port, prefix(state) + "/responses", data=body) as response:
        require(response.getheader("Content-Type").startswith("text/event-stream"), "Ожидался SSE")
        for line in response:
            if line.startswith(b"data: "):
                event = json.loads(line[6:])
                if event["type"] == "response.output_text.delta":
                    require(event["delta"] == "4" and mock.waiting.wait(1), "Нет незаконченного ответа")
                    break
        else:
            raise AssertionError("Нет первого фрагмента текста")

        started = time.monotonic()
        stop_process(child)
        require(mock.cancelled.wait(1), "Остановка не прервала запрос к имитатору")
        elapsed = time.monotonic() - started
        require(elapsed < 3, "Слишком долгая остановка во время передачи")
        try:
            response.read()
        except http.client.IncompleteRead as cut:
            require(b"response.completed" not in cut.partial and b"[DONE]" not in cut.partial,
                    "Прерванный ответ отмечен успешным")
        except ConnectionResetError:
            pass
        else:
            raise AssertionError("Поток завершился штатно после остановки службы")
        print(f"PASS  Отмена передачи и выход за {elapsed:.3f} с")


def conflicts(dll, mock, root):
    with upstream() as occupant:
        state = root / "occupied"
        port = occupant.server_port
        with service(dll, mock, state, port, "occupied"):
            require(not (state / "route").exists(), "Адрес опубликован на занятом порту")
            require(occupant.calls == occupant.probes == 0, "Обращение к чужому процессу")
            with request(port, "/health") as response:
                require(json.load(response) == {"ready": True}, "Остановлен чужой процесс")

    # ссылки ведут только к объектам, созданным внутри этого опыта
    target = root / "target"
    target.mkdir(mode=0o700)
    link = root / "directory-link"
    link.symlink_to(target, target_is_directory=True)
    loose = root / "loose"
    loose.mkdir()
    loose.chmod(0o755)
    file_link = root / "file-link"
    file_link.mkdir(mode=0o700)
    bad_file = root / "readable"
    bad_file.mkdir(mode=0o700)
    sentinel = "ami-" + "a" * 48
    shared = bad_file / "route"
    shared.write_text(sentinel)
    shared.chmod(0o644)
    private = target / "route"
    private.write_text(sentinel)
    private.chmod(0o600)
    (file_link / "route").symlink_to(private)
    for state in (link, loose, file_link, bad_file):
        port = free_port()
        with service(dll, mock, state, port, "state_error"):
            check_free(port)
    require(link.is_symlink() and (file_link / "route").is_symlink(), "Изменены ссылки")
    require(shared.read_text() == private.read_text() == sentinel and not (loose / "route").exists(),
            "Изменены данные при ошибке прав")
    print("PASS  Занятый порт, права каталога, файла и символические ссылки")


def check(dll):
    with tempfile.TemporaryDirectory(prefix="ami-service-") as folder, upstream() as mock:
        root = Path(folder).resolve()
        state = root / "state"
        port = free_port()
        with service(dll, mock, state, port) as (child, first):
            route = prefix(state)
            other = free_port()
            with service(dll, mock, state, other, "already_running"):
                check_free(other)
            require(prefix(state) == route, "Второй экземпляр изменил адрес")
            check_http(port, state, mock)
            child.stdin.write(b"fixture-service\n")
            status(child, "invalid_command")
            child.stdin.write(b"status\n")
            require(status(child, "ready") == first, "После запроса сменился экземпляр")
            stop(child, eof=True)
        check_free(port)
        print("PASS  Один экземпляр, loopback, health, ответы, раздельное управление и выход по EOF")

        with service(dll, mock, state, port) as (child, second):
            require(second["instance"] != first["instance"] and second["version"] == first["version"],
                    "Ожидался новый экземпляр той же версии")
            require(prefix(state) == route, "Перезапуск изменил адрес")
            ask(port, state)
            interrupt(port, state, child, mock)
        check_free(port)
        with service(dll, mock, state, port) as (child, _):
            # потеря родителя закрывает обе трубы, подтверждение stopped уже некому читать
            child.stdout.close()
            child.stdin.close()
            require(child.wait(timeout=6) == 0 and not child.stderr.read(), "Потеря родительских каналов")
        check_free(port)
        print("PASS  Выход при потере обоих каналов управления")
        conflicts(dll, mock, root)
        require(mock.calls == 4, "Лишнее обращение к модели")
        print(f"PASS  macOS {platform.mac_ver()[0]}, {platform.machine()}, версия AMI {first['version']}")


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
