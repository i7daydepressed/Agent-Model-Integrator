"""Четыре независимых диалога Codex на закрытом локальном стенде AMI."""

import argparse
import json
import re
from pathlib import Path
import subprocess
import tempfile

import check_sber as studio
from check_catalog import catalog_service
from check_service import MODEL, require
from probe_catalog_codex import STANDALONE, DESKTOP, app, profile, sandbox


def send(client, thread, case, step, mock, raw, **choice):
    marker = f"ami-case-{case}-{step}"
    mock.expected_markers = {f"ami-case-{case}-{k}" for k in range(1, step + 1)}
    before, other = len(mock.calls), len(mock.other.calls)
    client.message(thread, studio.marker(mock) + " " + marker, mock.reply[raw], **choice)
    require(mock.calls[before:] == [(raw, "codex", 0)] and len(mock.other.calls) == other,
            "Ошибочный получатель или количество запросов")


def probe(dll, binary, successor=None):
    binary = binary.resolve(strict=True)
    with tempfile.TemporaryDirectory(prefix="ami-selection-") as folder, studio.providers() as (cloud, sber):
        root = Path(folder).resolve()
        cloud.mode = sber.mode = "codex"
        scratch = root / "profile"
        cases = {"A": (cloud, MODEL), "B": (sber, studio.SBER708),
                 "C": (sber, studio.SBER37), "D": (cloud, MODEL)}
        threads = {}
        with catalog_service(dll, root / "state", cloud, sber, only="studio") as service:
            aliases, _ = studio.catalog(service, cloud, sber)
            old_port, old_route = service.port, service.route
            initial_build = service.initial["version"]
            options = profile(scratch, service)
            command = sandbox(binary, scratch, service.port)
            version = subprocess.run(command + ["--version"], stdout=subprocess.PIPE, stdin=subprocess.DEVNULL,
                                     timeout=10, check=True, **options).stdout.strip()
            require(re.fullmatch(r"codex-cli [0-9A-Za-z.+-]+", version), "Версия клиента")
            path = scratch / "codex/config.toml"
            settings = path.read_text()
            baseline = 'model_provider = "openai"\n' + settings[settings.index("web_search"):].split("[model_providers.ami]")[0]
            path.write_text(baseline)
            with app(command, options) as client:
                original = client.models("openai")
                require(original and not set(original).intersection(aliases.values()), "Исходный список OpenAI")
            path.write_text(settings)
            with app(command, options) as client:
                catalog = client.models()
                require(set(catalog) == set(aliases.values()), "Состав каталога клиента")
                other = client.models("openai")
                require(other == original or other == catalog, "Неожиданный список OpenAI в профиле AMI")
                for case, (mock, model) in cases.items():
                    slug = aliases[model]
                    started = client.call("thread/start", {"cwd": str(options["cwd"]), "sandbox": "read-only",
                        "modelProvider": "ami", "model": slug, "config": {"model_reasoning_effort": "none"}})
                    require(started.get("model") == slug and started.get("modelProvider") == "ami", "Выбор в чате")
                    thread = started["thread"]["id"]
                    require(thread not in threads.values(), "Совпали номера двух чатов")
                    threads[case] = thread
                    send(client, thread, case, 1, mock, model, model=slug, effort="none")
                for case, (mock, model) in cases.items():
                    send(client, threads[case], case, 2, mock, model)
        with catalog_service(successor or dll, root / "state", cloud, sber, only="studio", port=old_port) as service:
            if successor is not None:
                require(service.initial["version"] != initial_build, "Сборка службы не сменилась")
            require(old_route == service.route and path.read_text() == settings, "Изменился адрес или профиль")
            restored, _ = studio.catalog(service, cloud, sber)
            require(restored == aliases, "Имена моделей изменились после перезапуска")
            with app(command, options) as client:
                require(client.models() == catalog, "Каталог после перезапуска")
                for case, (mock, model) in cases.items():
                    resumed = client.call("thread/resume", {"threadId": threads[case]})
                    require(resumed.get("model") == aliases[model] and resumed.get("modelProvider") == "ami"
                            and resumed.get("reasoningEffort") == "none", "Выбор после перезапуска")
                    send(client, threads[case], case, 3, mock, model)
                # новый чат после восстановления не получает ни одного маркера из четырех историй
                sber.expected_markers = set()
                client.turn(options["cwd"], aliases[studio.SBER37], "none", studio.marker(sber) + " new session",
                            sber.reply[studio.SBER37])
                require(sber.calls[-1] == (studio.SBER37, "codex", 0), "Новый выбор после перезапуска")
            require(path.read_text() == settings, "Выбор в чате изменил настройки клиента")
            path.write_text(baseline)
            with app(command, options) as client:
                require(client.models("openai") == original, "Каталог OpenAI после отключения AMI")
        require(len(cloud.calls) == 6 and len(sber.calls) == 7, "Лишние обращения")
        return {"version": version, "restored": len(threads), "new_after_restart": 1, "cloud": len(cloud.calls), "sber": len(sber.calls),
                "openai_before_after": len(original), "openai_inside_ami": "ami" if other == catalog else "openai"}


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("dll", type=Path)
    parser.add_argument("--binary", type=Path, action="append")
    args = parser.parse_args()
    for binary in args.binary or (STANDALONE, DESKTOP):
        try:
            print(json.dumps(probe(args.dll.resolve(strict=True), binary)), flush=True)
        except Exception as error:
            message = str(error) if type(error) is AssertionError else type(error).__name__
            print("FAIL  " + message, flush=True)
            raise SystemExit(1) from None
