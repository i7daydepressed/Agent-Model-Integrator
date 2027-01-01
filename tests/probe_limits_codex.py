"""Проверка клиентских повторов Codex через AMI и локальные имитаторы."""

import argparse
from contextlib import contextmanager
import hashlib
import json
from pathlib import Path
import re
import subprocess
import tempfile
import time

from check_catalog import Provider, bind, catalog, catalog_service, models
from check_connections import receiver
from check_service import require
from probe_catalog_codex import DESKTOP, STANDALONE, Rpc, profile, sandbox


TOOL_NAME = "ami_fixture_echo"
CALL_ID = "fixture-limit-call"
TOOL_RESULT = "AMI_SYNTHETIC_RESULT_7"
TOOL_PREFACE = "AMI_BEFORE_FIXTURE"
TOOL_MODES = ("tool", "tool-mixed", "tool-persistent")
ARGUMENTS = {"n": 7}
TOOL = dict(type="function", name=TOOL_NAME, description="Return a synthetic fixed value",
            inputSchema=dict(type="object", properties={"n": {"type": "integer"}}, required=["n"],
                             additionalProperties=False), deferLoading=False)
WAIT_SECONDS = 15


class LimitProvider(Provider):
    def respond(self, status, kind, body, after=None):
        self.send_response(status)
        self.send_header("Content-Type", kind)
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Connection", "close")
        if after is not None:
            self.send_header("Retry-After", str(after))
        self.end_headers()
        self.wfile.write(body)

    def do_POST(self):
        self.authorize()
        mock = self.server
        size = int(self.headers.get("Content-Length", 0))
        require(self.path == "/v1/chat/completions" and 0 < size <= 4 * 1024 * 1024, "Адрес или размер запроса")
        data = json.loads(self.rfile.read(size))
        model = data.get("model")
        require(model == mock.primary and data.get("stream") is True and "reasoning_effort" not in data,
                "Подмена модели или effort")
        messages = data.get("messages", [])
        require("probe-" + mock.provider in json.dumps(messages) and
                "probe-" + mock.other.provider not in json.dumps(messages), "Подмена синтетического чата")

        number = len(mock.records) - mock.start
        mode = mock.mode
        tool_mode = mode in TOOL_MODES
        tool_first = tool_mode and number == 0
        outputs = [row for row in messages if row.get("role") == "tool"]
        calls = [call for row in messages for call in row.get("tool_calls", []) if call.get("id") == CALL_ID]
        result_ok = (len(outputs) == len(calls) == 1 and outputs[0].get("tool_call_id") == CALL_ID and
                     TOOL_RESULT in json.dumps(outputs[0].get("content")) and
                     json.loads(calls[0].get("function", {}).get("arguments", "{}")) == ARGUMENTS)
        declared = any(row.get("function", {}).get("name") == TOOL_NAME for row in data.get("tools", []))
        if tool_mode and not tool_first:
            require(result_ok, "Потерян идентификатор или результат синтетического инструмента")
            if mode == "tool-mixed":
                require(messages[-2].get("content") == TOOL_PREFACE and messages[-2].get("tool_calls") == calls,
                        "Текст и вызов не вернулись одной репликой")
        error = (mode in ("no-header", "invalid", "persistent", "cancel") or
                 mode == "recover" and number == 0 or mode in ("tool", "tool-mixed") and number == 1 or
                 mode == "tool-persistent" and number > 0)
        status = 429 if error else 200
        if tool_first and not declared:
            status = 400
        retry = {"invalid": "61", "persistent": "1", "recover": "2", "cancel": str(WAIT_SECONDS),
                 "tool": "2", "tool-mixed": "2", "tool-persistent": "1"}.get(mode)
        if status != 429:
            retry = None
        canonical = json.dumps(data, sort_keys=True, separators=(",", ":")).encode()
        mock.records.append(dict(time=time.monotonic(), status=status,
                                 digest=hashlib.sha256(canonical).digest(), result=result_ok,
                                 tool_declared=declared))
        if mode == "slow":
            mock.waiting.set()
            require(mock.release.wait(8), "Второй чат не завершился за время ожидания")
        if status != 200:
            body = json.dumps(dict(error=dict(code="rate_limit_exceeded", message="fixture-private"),
                                   key=mock.key)).encode()
            self.respond(status, "application/json", body, retry)
            return

        def frame(delta, finish=None):
            choice = dict(index=0, delta=delta, finish_reason=finish)
            return dict(id="fixture", object="chat.completion.chunk", model=model, choices=[choice])

        if tool_first:
            call = dict(index=0, id=CALL_ID, type="function",
                        function=dict(name=TOOL_NAME, arguments=json.dumps(ARGUMENTS)))
            frames = [frame(dict(role="assistant", tool_calls=[call])), frame({}, "tool_calls")]
            if mode == "tool-mixed":
                frames.insert(0, frame(dict(content=TOOL_PREFACE)))
        else:
            frames = [frame(dict(role="assistant", content=mock.reply)), frame({}, "stop")]
        frames.append(dict(choices=[], usage=dict(prompt_tokens=5, completion_tokens=2, total_tokens=7)))
        body = b"".join(b"data: " + json.dumps(row).encode() + b"\n\n" for row in frames) + b"data: [DONE]\n\n"
        self.respond(200, "text/event-stream", body)


@contextmanager
def providers():
    with receiver(LimitProvider) as cloud, receiver(LimitProvider) as sber:
        for mock, other, provider, reply in ((cloud, sber, "cloudru", "43"), (sber, cloud, "sber", "47")):
            mock.provider = provider
            mock.other = other
            mock.key = "fixture-" + provider
            mock.models = models(provider)
            mock.calls = []
            mock.records = []
            mock.start = 0
            mock.reads = 0
            mock.reply = reply
            mock.mode = "ready"
            mock.page_error = None
        yield cloud, sber


class LimitRpc(Rpc):
    def __init__(self, child):
        self.tool_thread = None
        self.executions = 0
        super().__init__(child)

    def notice(self, message):
        if "id" in message and "method" in message:
            args = message.get("params", {})
            if (message["method"] == "item/tool/call" and self.tool_thread is not None and
                    args.get("threadId") == self.tool_thread and args.get("tool") == TOOL_NAME and
                    args.get("callId") == CALL_ID and args.get("arguments") == ARGUMENTS):
                require(self.executions == 0, "Повторное исполнение синтетической функции")
                self.executions += 1
                self.send(dict(id=message["id"], result=dict(success=True,
                    contentItems=[dict(type="inputText", text=TOOL_RESULT)])))
                return
            # всякая иная попытка действия отклонена родительским обработчиком
            super().notice(message)
            return
        if message.get("method") in ("error", "turn/completed", "item/completed"):
            self.notes.append(message)

    def new_turn(self, cwd, mock, tool=False, interrupt=False):
        self.notes.clear()
        thread, turn = self.begin(cwd, mock, tool)
        return self.finish(thread, turn, mock, interrupt)

    def begin(self, cwd, mock, tool=False):
        self.tool_thread = None
        self.executions = 0
        slug = mock.slugs[mock.primary]
        params = dict(cwd=str(cwd), sandbox="read-only", ephemeral=True, modelProvider="ami",
                      model=slug, config={"model_reasoning_effort": "none"})
        if tool:
            params["dynamicTools"] = [TOOL]
        start = self.call("thread/start", params)
        require(start.get("model") == slug and start.get("modelProvider") == "ami", "Подмена выбора Codex")
        thread = start["thread"]["id"]
        if tool:
            self.tool_thread = thread
        turn = self.call("turn/start", {"threadId": thread, "model": slug, "effort": "none",
                         "input": [{"type": "text", "text": "probe-" + mock.provider + " synthetic fixture",
                                    "text_elements": []}]})["turn"]
        return thread, turn

    def finish(self, thread, turn, mock, interrupt=False):
        cursor = 0
        deadline = time.monotonic() + 50
        interrupted = False
        errors = []
        texts = []
        while True:
            if cursor == len(self.notes):
                self.notice(self.receive(deadline))
                continue
            note = self.notes[cursor]
            cursor += 1
            args = note.get("params", {})
            if args.get("threadId") != thread:
                continue
            if note["method"] == "error":
                errors.append((args.get("error"), args.get("willRetry")))
                if interrupt and not interrupted and args.get("willRetry") is True:
                    self.call("turn/interrupt", {"threadId": thread, "turnId": turn["id"]})
                    interrupted = True
            elif note["method"] == "item/completed":
                item = args.get("item", {})
                if args.get("turnId") == turn["id"] and item.get("type") == "agentMessage":
                    texts.append(item.get("text"))
            elif note["method"] == "turn/completed" and args["turn"]["id"] == turn["id"]:
                terminal = args["turn"]
                if terminal.get("error"):
                    errors.append((terminal["error"], None))
                self.tool_thread = None
                details = json.dumps(errors, ensure_ascii=False)
                expected = [TOOL_PREFACE, mock.reply] if mock.mode == "tool-mixed" else [mock.reply]
                return dict(status=terminal["status"], reply=texts == expected,
                            will_retry=sum(retry is True for _, retry in errors),
                            saw_429="429" in details,
                            provider_code_visible="provider_limit" in details,
                            provider_hint_visible="Проверьте квоту" in details,
                            interrupted=interrupted, executions=self.executions)


@contextmanager
def app(command, options):
    with subprocess.Popen(command + ["app-server", "--listen", "stdio://"], stdin=subprocess.PIPE,
                          stdout=subprocess.PIPE, **options) as child:
        try:
            yield LimitRpc(child)
        finally:
            if child.poll() is None:
                child.terminate()
                try:
                    child.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    child.kill()
                    child.wait(timeout=5)


def defaults(scratch, service):
    options = profile(scratch, service)
    config = scratch / "codex/config.toml"
    lines = config.read_text(encoding="utf-8").splitlines()
    config.write_text("\n".join(line for line in lines if not line.startswith(
        ("request_max_retries =", "stream_max_retries ="))) + "\n", encoding="utf-8")
    return options


def scenario(client, cwd, mock, mode):
    mock.mode = mode
    mock.start = len(mock.records)
    other = len(mock.other.records)
    started = time.monotonic()
    tool = mode in TOOL_MODES
    turn = client.new_turn(cwd, mock, tool=tool, interrupt=mode == "cancel")
    elapsed = time.monotonic() - started
    if mode == "cancel" and mock.records[mock.start:]:
        until = mock.records[mock.start]["time"] + WAIT_SECONDS + 0.35
        time.sleep(max(0, until - time.monotonic()))
    rows = mock.records[mock.start:]
    require(rows and len(rows) <= 10 and len(mock.other.records) == other, "Неожиданный маршрут или число повторов")
    statuses = [row["status"] for row in rows]
    gaps = [round(next_row["time"] - row["time"], 3) for row, next_row in zip(rows, rows[1:])]
    compared = rows[1:] if tool else rows
    same = bool(compared) and len({row["digest"] for row in compared}) == 1

    if mode == "ready":
        require(statuses == [200] and turn["status"] == "completed" and turn["reply"], "Текст выбранного маршрута")
    elif mode in ("no-header", "invalid"):
        require(statuses == [429] and turn["status"] == "failed" and turn["saw_429"], "Повтор без подтверждённого срока")
    elif mode == "persistent":
        require(statuses == [429] * 6 and turn["status"] == "failed" and turn["saw_429"] and
                turn["will_retry"] == 5 and same and all(gap >= 0.85 for gap in gaps), "Постоянный отказ с Retry-After")
    elif mode == "recover":
        require(statuses == [429, 200] and turn["status"] == "completed" and turn["reply"] and same and
                turn["will_retry"] == 1 and gaps[0] >= 1.8, "Повтор на восстановившийся маршрут")
    elif mode == "cancel":
        require(statuses == [429] and turn["interrupted"] and turn["status"] == "interrupted" and
                turn["will_retry"] == 1 and time.monotonic() - rows[0]["time"] >= WAIT_SECONDS,
                "Отмена ожидания или скрытый повтор")
    elif tool:
        require(rows[0]["tool_declared"] and all(row["result"] for row in compared) and same and
                turn["executions"] == 1, "Повтор динамического инструмента или изменённый результат")
        if mode in ("tool", "tool-mixed"):
            require(statuses == [200, 429, 200] and turn["status"] == "completed" and turn["reply"] and
                    turn["will_retry"] == 1 and gaps[-1] >= 1.8, "Итог хода с инструментом")
        else:
            require(statuses == [200] + [429] * 6 and turn["status"] == "failed" and
                    turn["will_retry"] == 5 and all(gap >= 0.85 for gap in gaps[1:]),
                    "Постоянный отказ после результата инструмента")

    return dict(case=mode, provider=mock.provider, statuses=statuses, gaps_s=gaps, same_payload=same,
                elapsed_s=round(elapsed, 3),
                observed_s=round(time.monotonic() - rows[0]["time"], 3), **turn)


def parallel(client, cwd, cloud, sber, mode):
    client.notes.clear()
    cloud.mode, sber.mode = mode, "ready"
    cloud.start, sber.start = len(cloud.records), len(sber.records)
    cloud.release.clear()
    cloud.waiting.clear()
    first, turn = client.begin(cwd, cloud)
    try:
        if mode == "slow":
            require(cloud.waiting.wait(4), "Первый чат не начал запрос")
        else:
            deadline = time.monotonic() + 5
            while not any(note["method"] == "error" and note["params"].get("threadId") == first
                          and note["params"].get("willRetry") is True for note in client.notes):
                client.notice(client.receive(deadline))
        second, other = client.begin(cwd, sber)
        require(first != second, "Совпали номера чатов")
        reply = client.finish(second, other, sber)
        require(reply["status"] == "completed" and reply["reply"], "Второй чат не получил свой ответ")
    finally:
        cloud.release.set()
    result = client.finish(first, turn, cloud)
    left, right = cloud.records[cloud.start:], sber.records[sber.start:]
    require(result["status"] == "completed" and result["reply"] and len(right) == 1 and right[0]["status"] == 200,
            "После выбора в другом чате изменился результат")
    require([item["status"] for item in left] == ([200] if mode == "slow" else [429, 200])
            and left[0]["time"] < right[0]["time"], "Неверный порядок запросов двух чатов")
    if mode == "recover":
        require(right[0]["time"] < left[1]["time"] and left[0]["digest"] == left[1]["digest"],
                "Повтор изменился или второй чат ждал первого")
    return dict(case="parallel-" + mode, statuses=[row["status"] for row in left], second=200)


def probe(dll, binary):
    with tempfile.TemporaryDirectory(prefix="ami-limits-codex-") as directory, providers() as (cloud, sber):
        root = Path(directory).resolve()
        cloud.models[0]["efforts"] = ["none"]
        with catalog_service(dll, root / "state", cloud, sber) as service:
            aliases = catalog(service, cloud, sber)
            for mock in (cloud, sber):
                bind(mock, aliases)
            scratch = root / "profile"
            options = defaults(scratch, service)
            command = sandbox(binary, scratch, service.port)
            result = subprocess.run(command + ["--version"], stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                                    timeout=10, **options)
            version = re.fullmatch(r"codex-cli ([0-9A-Za-z.+-]+)\s*", result.stdout)
            require(result.returncode == 0 and version is not None, "Версия Codex")
            with app(command, options) as client:
                require(cloud.slugs[cloud.primary] in client.models() and sber.slugs[sber.primary] in client.models(),
                        "Каталог двух подключений")
                for mode in ("slow", "recover"):
                    outcome = parallel(client, options["cwd"], cloud, sber, mode)
                    print(json.dumps(dict(version=version.group(1), **outcome)), flush=True)
                for mock, mode in ((cloud, "no-header"), (sber, "ready"), (cloud, "invalid"),
                                   (cloud, "recover"), (sber, "persistent"), (cloud, "ready"),
                                   (cloud, "cancel"), (sber, "tool"), (cloud, "tool-mixed"),
                                   (sber, "tool-persistent")):
                    outcome = scenario(client, options["cwd"], mock, mode)
                    print(json.dumps(dict(version=version.group(1), **outcome), ensure_ascii=False), flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("dll", type=Path)
    parser.add_argument("--binary", type=Path, action="append")
    args = parser.parse_args()
    require(args.dll.is_file(), "Отсутствует тестовая сборка")
    for binary in args.binary or (STANDALONE, DESKTOP):
        try:
            probe(str(args.dll.resolve()), binary.resolve(strict=True))
        except Exception as error:
            reason = str(error) if type(error) is AssertionError else type(error).__name__
            print("FAIL  " + reason, flush=True)
            raise SystemExit(1) from None


if __name__ == "__main__":
    main()
