"""Локальная проверка установленного Codex, каталога AMI и выбора модели/effort."""

import argparse
from contextlib import contextmanager
import json
import os
from pathlib import Path
import pwd
import queue
import re
import subprocess
import tempfile
import threading
import time

from check_catalog import PLAIN, TITLE, catalog_service, providers
from check_service import ALIAS, MODEL, require
import check_sber


SANDBOX = "/usr/bin/sandbox-exec"
DESKTOP = Path("/Applications/ChatGPT.app/Contents/Resources/codex-cli/CodexCLI.app/Contents/MacOS/codex")
STANDALONE = Path.home() / ".local/bin/codex"


def sandbox(binary, scratch, port):
    home = Path(pwd.getpwuid(os.getuid()).pw_dir).resolve()
    quote = lambda path: json.dumps(str(path), ensure_ascii=False)
    allow_binary = f"(allow file-read* (literal {quote(binary)}))" if home in binary.parents else ""
    return [
        SANDBOX, "-p",
        '(version 1) (allow default) (deny network-outbound) '
        f'(allow network-outbound (remote ip "localhost:{port}")) '
        f'(deny file-read* file-write* (subpath {quote(home)})) '
        f'(deny file-write*) (allow file-read* file-write* (subpath {quote(scratch)})) '
        f'{allow_binary} '
        '(deny file-read* file-write* (subpath "/etc/codex") '
        '(subpath "/private/etc/codex") (subpath "/Library/Managed Preferences"))',
        str(binary),
    ]


def profile(scratch, service):
    scratch.mkdir()
    for name in ("home", "codex", "tmp", "work", "config", "cache", "data"):
        (scratch / name).mkdir()
    base = f"http://127.0.0.1:{service.port}{service.route}"
    (scratch / "codex/config.toml").write_text(f'''
model_provider = "ami"
model = "{ALIAS}"
model_reasoning_effort = "none"
web_search = "disabled"
approval_policy = "never"
sandbox_mode = "read-only"
cli_auth_credentials_store = "file"
check_for_update_on_startup = false
[analytics]
enabled = false
[feedback]
enabled = false
[features]
apps = false
plugins = false
memories = false
secret_auth_storage = false
[model_providers.ami]
name = "AMI fixture"
base_url = "{base}"
model_catalog_url = "{base}/models"
wire_api = "responses"
request_max_retries = 0
stream_max_retries = 0
experimental_bearer_token = "ami-loopback"
''', encoding="utf-8")
    return dict(
        cwd=scratch / "work", encoding="utf-8", stderr=subprocess.DEVNULL,
        env=dict(PATH=os.defpath, HOME=str(scratch / "home"), CODEX_HOME=str(scratch / "codex"),
                 TMPDIR=str(scratch / "tmp"), TMP=str(scratch / "tmp"), TEMP=str(scratch / "tmp"),
                 XDG_CONFIG_HOME=str(scratch / "config"), XDG_CACHE_HOME=str(scratch / "cache"),
                 XDG_DATA_HOME=str(scratch / "data"), LANG="en_US.UTF-8", GIT_ALLOW_PROTOCOL="file",
                 GIT_TERMINAL_PROMPT="0", DO_NOT_TRACK="1", OTEL_SDK_DISABLED="true"),
    )


class Rpc:
    def __init__(self, child):
        self.child = child
        self.events = queue.Queue(maxsize=1024)
        self.notes = []
        self.number = 0
        threading.Thread(target=self.read, daemon=True).start()
        self.call("initialize", {"clientInfo": {"name": "AMI fixture", "version": "1"},
                                 "capabilities": {"experimentalApi": True}})
        self.send({"method": "initialized"})

    def read(self):
        try:
            for line in self.child.stdout:
                if line.strip():
                    self.events.put(json.loads(line), timeout=1)
        except (ValueError, OSError, queue.Full):
            pass
        finally:
            try:
                self.events.put_nowait(None)
            except queue.Full:
                pass

    def send(self, message):
        self.child.stdin.write(json.dumps(message) + "\n")
        self.child.stdin.flush()

    def receive(self, end):
        left = end - time.monotonic()
        require(left > 0, "RPC timeout")
        try:
            message = self.events.get(timeout=left)
        except queue.Empty:
            raise AssertionError("RPC timeout") from None
        require(isinstance(message, dict), "RPC closed")
        return message

    def notice(self, message):
        if "id" in message and "method" in message:
            self.send({"id": message["id"], "error": {"code": -32601, "message": "Fixture only"}})
            raise AssertionError("Unexpected client action")
        if message.get("method") in ("turn/completed", "item/completed", "thread/tokenUsage/updated"):
            self.notes.append(message)

    def call(self, method, params):
        self.number += 1
        self.send({"id": self.number, "method": method, "params": params})
        end = time.monotonic() + 20
        while True:
            message = self.receive(end)
            if message.get("id") == self.number and "method" not in message:
                require("error" not in message, "RPC rejected: " + method)
                return message["result"]
            self.notice(message)

    def models(self, provider="ami"):
        page = self.call("model/list", {"cursor": None, "limit": 100, "modelProvider": provider})
        rows = [row for row in page["data"] if not row.get("hidden")]
        require(page.get("nextCursor") is None, "Unexpected catalog pagination")
        require(len(rows) == len({row["model"] for row in rows}), "Duplicate Codex slugs")
        return {row["model"]: (row["displayName"], row["defaultReasoningEffort"],
                              tuple(item["reasoningEffort"] for item in row["supportedReasoningEfforts"]))
                for row in rows}

    def turn(self, cwd, slug, effort, marker, reply):
        start = self.call("thread/start", {"cwd": str(cwd), "sandbox": "read-only", "ephemeral": True,
                                          "modelProvider": "ami", "model": slug,
                                          "config": {"model_reasoning_effort": effort}})
        require(start.get("model") == slug and start.get("modelProvider") == "ami",
                "Thread model")
        self.message(start["thread"]["id"], marker, reply, model=slug, effort=effort)

    def message(self, thread, marker, reply, **choice):
        self.notes.clear()
        turn = self.call("turn/start", {"threadId": thread, **choice,
                                       "input": [{"type": "text", "text": marker, "text_elements": []}]})["turn"]
        cursor = 0
        end = time.monotonic() + 45
        texts = []
        while True:
            if cursor == len(self.notes):
                self.notice(self.receive(end))
                continue
            event = self.notes[cursor]
            cursor += 1
            params = event.get("params", {})
            if params.get("threadId") != thread:
                continue
            if event.get("method") == "item/completed" and params.get("turnId") == turn["id"]:
                item = params.get("item", {})
                if item.get("type") == "agentMessage":
                    texts.append(item.get("text"))
            if event.get("method") == "turn/completed" and params["turn"]["id"] == turn["id"]:
                expected = reply if isinstance(reply, list) else [reply]
                require(params["turn"]["status"] == "completed" and texts == expected, "Turn result")
                return


@contextmanager
def app(command, options):
    with subprocess.Popen(command + ["app-server", "--listen", "stdio://"], stdin=subprocess.PIPE,
                          stdout=subprocess.PIPE, **options) as child:
        try:
            yield Rpc(child)
        finally:
            if child.poll() is None:
                child.terminate()
                try:
                    child.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    child.kill()
                    child.wait(timeout=5)


def service_models(service):
    data = service.catalog()
    owners = {row["id"]: row["owned_by"] for row in data["data"]}
    entries = data["models"]
    require(len(owners) == len(entries) == 6, "AMI catalog size")
    models = {}
    pairs = {}
    for row in entries:
        slug = row["slug"]
        owner = owners[slug]
        require(re.fullmatch(r"[a-zA-Z0-9._-]{1,128}", slug) is not None, "Unsafe alias")
        models[slug] = (row["display_name"], row["default_reasoning_level"],
                        tuple(item["effort"] for item in row["supported_reasoning_levels"]))
        name = row["display_name"].partition(" · ")[2]
        pairs[(owner, name)] = slug
    return models, pairs


def route_call(cloud, sber, mock, raw, effort, execute):
    initial = (len(cloud.calls), len(sber.calls))
    execute()
    expected = (initial[0] + int(mock is cloud), initial[1] + int(mock is sber))
    require((len(cloud.calls), len(sber.calls)) == expected, "Provider call counts")
    require(mock.calls[-1] == (raw, effort), "Provider model or effort")


def cli(command, options, slug, effort, marker, reply):
    result = subprocess.run(command + ["exec", "--skip-git-repo-check", "--json", "--model", slug,
                                       "-c", f'model_reasoning_effort="{effort}"', marker],
                            stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, timeout=60, **options)
    require(result.returncode == 0, "CLI exit")
    texts = []
    for line in result.stdout.splitlines():
        event = json.loads(line)
        item = event.get("item", {})
        if event.get("type") == "item.completed" and item.get("type") == "agent_message":
            texts.append(item.get("text"))
    expected = reply if isinstance(reply, list) else [reply]
    require(texts == expected, "CLI reply")


def probe(dll, binary):
    require(Path(SANDBOX).is_file() and binary.is_file(), "Sandbox or executable missing")
    with tempfile.TemporaryDirectory(prefix="ami-catalog-codex-") as directory, providers() as (cloud, sber):
        root = Path(directory).resolve()
        cloud.models[0]["efforts"] = ["none"]
        # Codex автоматически объявляет инструменты даже на простом запросе
        sber.models[1]["supports_tools"] = True
        sber.models[1]["efforts"] = []
        # отсутствие подтвержденного окна не должно заимствовать настройки Cloud.ru
        sber.models[3]["context_window"] = None
        cloud.reply = "43"
        sber.reply = "47"
        raw_cloud, raw_sber = cloud.models[0]["id"], sber.models[0]["id"]
        with catalog_service(dll, root / "state", cloud, sber) as service:
            expected, pairs = service_models(service)
            c = pairs[("cloudru", TITLE)]
            s = pairs[("sber", TITLE)]
            plain = pairs[("sber", "Plain")]
            high = pairs[("sber", "High only")]
            require(c == ALIAS and c != s, "Stable distinct 708B slugs")
            require(expected[c] == ("Cloud.ru · " + TITLE, "none", ("none",)) and
                    expected[s] == ("Sber AI Studio · " + TITLE, "none", ("none", "high")) and
                    expected[plain][1:] == ("none", ("none",)) and
                    expected[high][1:] == ("high", ("high",)), "Catalog labels or efforts")
            high_row = next(row for row in service.catalog()["models"] if row["slug"] == high)
            require("context_window" not in high_row and "auto_compact_token_limit" not in high_row,
                    "Unconfirmed context or compaction copied")
            scratch = root / "profile"
            options = profile(scratch, service)
            command = sandbox(binary, scratch, service.port)
            version = subprocess.run(command + ["--version"], stdout=subprocess.PIPE,
                                     stdin=subprocess.DEVNULL, timeout=10, **options)
            match = re.fullmatch(r"codex-cli ([0-9A-Za-z.+-]+)\s*", version.stdout)
            require(version.returncode == 0 and match is not None, "Codex version")
            # app-server каждой сборки выбирает конкретный slug и effort
            cases = [(cloud, raw_cloud, c, "none"), (sber, raw_sber, s, "none"),
                     (sber, raw_sber, s, "high"), (sber, PLAIN, plain, "none")]
            with app(command, options) as client:
                require(client.models() == expected, "Codex initial catalog")
                for mock, raw, slug, effort in cases:
                    marker = "probe-" + mock.provider + " synthetic card"
                    route_call(cloud, sber, mock, raw, effort,
                               lambda: client.turn(options["cwd"], slug, effort, marker, mock.reply))
                sber.models[0]["display_name"] = TITLE + " updated"
                sber.models.reverse()
                service.command("refresh")
                updated, changed = service_models(service)
                require(set(updated) == set(expected) and changed[("sber", TITLE + " updated")] == s,
                        "Alias after catalog refresh")
                require(updated[s][0] != expected[s][0] and list(updated) != list(expected), "AMI catalog update")
                live = client.models()
                require(live == expected or live == updated, "Unexpected live catalog")
                cache = "stale" if live == expected else "updated"
            with app(command, options) as restarted:
                require(restarted.models() == updated, "Codex restarted catalog")
                route_call(cloud, sber, sber, raw_sber, "high", lambda: restarted.turn(
                    options["cwd"], s, "high", "probe-sber synthetic update", sber.reply))
            # CLI без RPC использует те же идентификаторы и отдельный параметр effort
            for mock, raw, slug, effort in (cases[0], cases[2]):
                route_call(cloud, sber, mock, raw, effort, lambda: cli(
                    command, options, slug, effort, "probe-" + mock.provider + " CLI synthetic", mock.reply))
            return dict(version=match.group(1), visible=len(expected), distinct_708b=True,
                        app_server_turns=5, cli_turns=2, cloud_posts=len(cloud.calls),
                        sber_posts=len(sber.calls), live_catalog=cache, restarted_catalog="updated",
                        stable_alias_after_refresh=True)


def probe_studio(dll, binary):
    """Проверить выбор маршрутов с каталогами без дополнительных свойств."""
    require(Path(SANDBOX).is_file() and binary.is_file(), "Sandbox or executable missing")
    with tempfile.TemporaryDirectory(prefix="ami-studio-codex-") as directory, check_sber.providers() as (cloud, sber):
        root = Path(directory).resolve()
        cloud.mode = sber.mode = "codex"
        with catalog_service(dll, root / "state", cloud, sber, only="studio") as service:
            aliases, _ = check_sber.catalog(service, cloud, sber)
            expected = {
                aliases[MODEL]: ("Cloud.ru · GigaChat 4 708B", "none", ("none",)),
                aliases[check_sber.SBER708]: ("Sber AI Studio · GigaChat 4 708B", "none", ("none",)),
                aliases[check_sber.SBER37]: ("Sber AI Studio · GigaChat 4 37B", "none", ("none",)),
                aliases[check_sber.OMNI]: ("Sber AI Studio · GigaChat 3.5 Omni · только текст", "none", ("none",)),
            }
            scratch = root / "profile"
            options = profile(scratch, service)
            command = sandbox(binary, scratch, service.port)
            with app(command, options) as client:
                require(client.models() == expected, "Codex studio catalog")
                for model, slug in aliases.items():
                    mock = cloud if model == MODEL else sber
                    marker = check_sber.marker(mock) + " synthetic"
                    client.turn(options["cwd"], slug, "none", marker, mock.reply[model])
                    expected_window = 124_518 if model == check_sber.OMNI else 950_000
                    windows = [note["params"]["tokenUsage"]["modelContextWindow"] for note in client.notes
                               if note["method"] == "thread/tokenUsage/updated"]
                    require(windows and windows[-1] == expected_window, "Окно Codex для " + model)
                    cli(command, options, slug, "none", marker, mock.reply[model])

                sber.mode = "codex-mixed"
                slug = aliases[check_sber.SBER708]
                marker = check_sber.marker(sber) + " mixed"
                replies = [check_sber.PREFACE, sber.reply[check_sber.SBER708]]
                before = len(sber.calls)
                client.turn(options["cwd"], slug, "none", marker, replies)
                require(len(sber.calls) == before + 2, "Повтор поиска в app-server")
                cli(command, options, slug, "none", marker, replies)
            require(cloud.calls == [(MODEL, "codex", 0)] * 2, "Cloud.ru studio calls")
            initial = [(model, "codex", 0) for model in (*check_sber.SBER_MODELS, check_sber.OMNI) for _ in range(2)]
            require(sber.calls == initial + [(check_sber.SBER708, "codex-mixed", 0)] * 4, "Sber studio calls")
            return dict(visible=len(aliases), app_server_turns=5, cli_turns=5, mixed_turns=2,
                        cloud_posts=len(cloud.calls), sber_posts=len(sber.calls))


def probe_context(dll, binary):
    """Имитатор меняет только счетчики первого ответа. Контекст сжимает установленный Codex."""
    cases = {}
    with tempfile.TemporaryDirectory(prefix="ami-context-") as folder, check_sber.providers() as (cloud, sber):
        root = Path(folder).resolve()
        cloud.mode = sber.mode = "codex"
        with catalog_service(dll, root / "state", cloud, sber, only="studio") as service:
            aliases, _ = check_sber.catalog(service, cloud, sber)
            scratch = root / "profile"
            options = profile(scratch, service)
            with app(sandbox(binary, scratch, service.port), options) as client:
                client.models()
                for model in (MODEL, *check_sber.SBER_MODELS):
                    mock = cloud if model == MODEL else sber
                    slug = aliases[model]
                    results = []
                    for total in (250_000, 258_000):
                        start = client.call("thread/start", {
                            "cwd": str(options["cwd"]), "sandbox": "read-only", "ephemeral": True,
                            "modelProvider": "ami", "model": slug, "config": {"model_reasoning_effort": "none"},
                        })
                        thread = start["thread"]["id"]
                        before = len(mock.calls)
                        mock.next_total = total
                        for turn in ("first", "second"):
                            client.message(thread, check_sber.marker(mock) + " " + turn,
                                           mock.reply[model], model=slug, effort="none")
                        compacted = any(event.get("method") == "item/completed" and
                                        event["params"].get("threadId") == thread and
                                        event["params"]["item"]["type"] == "contextCompaction"
                                        for event in client.notes)
                        results.append([total, compacted, len(mock.calls) - before])
                    cases[model] = results
                    require(results == [[250_000, False, 2], [258_000, True, 3]],
                            "Порог сжатия в Codex для " + model)
    return cases


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("dll", type=Path, help="Ami.Tests.dll с режимом catalog")
    parser.add_argument("--binary", type=Path, action="append", help="Исполняемый файл codex")
    args = parser.parse_args()
    require(args.dll.is_file(), "Test service assembly missing")
    for binary in args.binary or (STANDALONE, DESKTOP):
        try:
            result = probe(str(args.dll.resolve()), binary.resolve(strict=True))
            result["studio"] = probe_studio(str(args.dll.resolve()), binary.resolve(strict=True))
            result["context"] = probe_context(str(args.dll.resolve()), binary.resolve(strict=True))
            print(json.dumps(result, ensure_ascii=False), flush=True)
        except Exception as error:
            # только известные сообщения проверок, без stderr, путей, адресов и тел
            message = str(error) if type(error) is AssertionError else type(error).__name__
            print("catalog probe failed: " + message, flush=True)
            raise SystemExit(1) from None


if __name__ == "__main__":
    main()
