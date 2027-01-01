"""Репетиция ручной замены AMI на Mac. Все исполняемые файлы и данные создаются в стенде."""

import json
import os
from pathlib import Path
import plistlib
import select
import subprocess
import sys
import tempfile

import check_desktop
import build_desktop
from check_catalog import catalog_service
from check_dashboard import Control, card
from check_sber import SBER37, SBER708, providers, call
from check_service import ALIAS, MODEL, check_free, free_port, prefix, request, require, upstream
import probe_selection_codex

FIRST = "0.2.0-dev.026.a"
SECOND = "0.2.0-dev.026.b"


def prepare(folder, version, number):
    folder.mkdir()
    build_desktop.BUILD = version
    build_desktop.BUNDLE_VERSION = number
    bundle = folder / "AMI.app"
    build_desktop.build(bundle)
    output = folder / "fixture"
    subprocess.run(["dotnet", "publish", "tests/Ami.Tests.csproj", "-c", "Release", "--nologo",
                    "-p:UseAppHost=true", "-p:InformationalVersion=" + version, "-p:IncludeSourceRevisionInInformationalVersion=false",
                    "-o", output], cwd=check_desktop.ROOT, check=True)
    return bundle, output / "Ami.Tests.dll"


def verify(bundle, version):
    subprocess.run(["/usr/bin/codesign", "--verify", "--deep", "--strict", bundle], check=True)
    contents = bundle / "Contents"
    info = plistlib.loads((contents / "Info.plist").read_bytes())
    require(info["CFBundleIdentifier"] == build_desktop.DESKTOP_ID and info["AMIBuild"] == version,
            "Неверное приложение или номер сборки")
    service = contents / "Resources/Service/ami"
    subprocess.run(["/usr/bin/codesign", "--verify", "--strict", service], check=True)
    return contents / "MacOS" / info["CFBundleExecutable"]


def empty_launch(bundle, expected, home, port):
    binary = verify(bundle, expected)
    state = home / "Library/Application Support/Agent Model Integrator"
    with check_desktop.window(binary, home, port) as window:
        check_desktop.expect(window, "window_closed", "service_ready")
        route = prefix(state)
        with request(port, route + "/models") as reply:
            require(json.load(reply)["models"] == [], "Чистая установка импортировала модели")
        check_desktop.reopen(window)
        check_desktop.quit_app(window)
    check_free(port)

    # номер из работающей службы сверяем отдельно от версии в Info.plist
    env = dict(HOME=str(home), CFFIXED_USER_HOME=str(home), TMPDIR=str(home) + "/",
               PATH=os.defpath, AMI_PORT=str(port), DOTNET_NOLOGO="1")
    with subprocess.Popen([bundle / "Contents/Resources/Service/ami", "service"], cwd=home, env=env,
                          stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE, bufsize=0) as child:
        try:
            for command, status in ((None, "ready"), (b"quit\n", "stopped")):
                if command:
                    child.stdin.write(command)
                    child.stdin.flush()
                require(select.select([child.stdout], [], [], 15)[0], "Тайм-аут ответа службы")
                event = json.loads(child.stdout.readline(4096))
                require(event["state"] == status and event["version"] == expected and not event["configured"],
                        "Служба не соответствует установленной сборке")
            require(child.wait(timeout=8) == 0, "Завершение службы")
        finally:
            if child.poll() is None:
                child.kill()
    check_free(port)
    return route


def bundle_changes(root, first, second):
    home = root / "home"
    (home / "Library/Application Support").mkdir(parents=True)
    profile = home / ".codex/config.toml"
    profile.parent.mkdir()
    profile.write_text('model_provider = "openai"\n')
    old_env = home / ".env"
    old_env.write_text("CLOUD_RU_API_KEY=fixture-unused\n")
    original = profile.read_bytes(), old_env.read_bytes()
    active, backup = home / "AMI.app", root / "previous.app"
    port = free_port()
    verify(first, FIRST)
    first.rename(active)
    route = empty_launch(active, FIRST, home, port)

    # заведомо неверный номер отклоняем до перемещения действующего комплекта
    try:
        verify(second, FIRST)
    except AssertionError:
        pass
    else:
        raise AssertionError("Проверка пропустила другой номер")
    require(empty_launch(active, FIRST, home, port) == route, "Отказ до замены изменил адрес")
    verify(second, SECOND)
    active.rename(backup)
    second.rename(active)
    require(empty_launch(active, SECOND, home, port) == route, "Смена сборки изменила адрес")
    active.rename(second)
    backup.rename(active)
    require(empty_launch(active, FIRST, home, port) == route, "Возврат изменил адрес")

    # после остановки занят порт, возвращаем старый комплект целиком
    active.rename(backup)
    second.rename(active)
    with upstream(port) as occupant:
        binary = verify(active, SECOND)
        with check_desktop.window(binary, home, occupant.server_port) as app:
            check_desktop.expect(app, "window_closed", "service_occupied")
            check_desktop.reopen(app)
            check_desktop.quit_app(app)
        require(not occupant.probes and not occupant.calls, "Затронут соседний процесс")
    active.rename(second)
    backup.rename(active)
    require(empty_launch(active, FIRST, home, port) == route, "Сбой после остановки изменил адрес")
    active.rename(first)
    state = home / "Library/Application Support/Agent Model Integrator"
    require(prefix(state) == route, "Удаление программы задело настройки")
    # удаление учебных данных проверяем отдельно и только внутри временной установки
    state.rename(root / "removed-example-state")
    require(not state.exists() and (profile.read_bytes(), old_env.read_bytes()) == original, "Изменены чужие файлы")
    print("PASS  Две сборки AMI.app, чистая установка, отказ до замены, занятый порт, возврат, отдельные данные")


def connections(root, first, second):
    state = root / "connections"
    port = free_port()
    with providers() as (cloud, sber):
        for index, (dll, version) in enumerate(((first, FIRST), (second, SECOND), (first, FIRST))):
            with catalog_service(dll, state, cloud, sber, "studio", port=port) as service:
                require(service.initial["version"] == version, "Сборка тестовой службы")
                control = Control(service, cloud, sber)
                page = control.command()
                if not index:
                    route = service.route
                    setting = dict(mode="default", window=200000, threshold=150000)
                    token = card(page, "sber", SBER37)["token"]
                    page = control.command("model-" + token + "-" + json.dumps(setting))
                    page = control.toggle(card(page, "cloudru", MODEL), True)
                    files = [state / name for name in ("connections.json", "model-settings.json")]
                    saved = [file.read_bytes() for file in files]
                require(service.route == route and [file.read_bytes() for file in files] == saved,
                        "Изменилось состояние после замены")
                require(card(page, "cloudru", MODEL)["search"] and not card(page, "sber", SBER708)["search"],
                        "Изменились права подключений")
                rows = service.catalog()["models"]
                model, = [row for row in rows if row["display_name"] == "Sber AI Studio · GigaChat 4 37B"]
                require(model["auto_compact_token_limit"] == 150000 and model["context_window"] == 200000,
                        "Настройка контекста не сохранилась")
                call(service, cloud, MODEL, ALIAS)
                call(service, sber, SBER37, model["slug"])
    print("PASS  До замены, после неё и при возврате сохранены маршрут, права, настройка и ответы двух имитаторов")


def main():
    if sys.platform != "darwin" or os.getuid() == 0:
        raise SystemExit("Нужен обычный пользователь macOS.")
    with tempfile.TemporaryDirectory(prefix="ami-upgrade-") as folder:
        root = Path(folder).resolve()
        old, first = prepare(root / "first", FIRST, "26.0.1")
        new, second = prepare(root / "second", SECOND, "26.0.2")
        bundle_changes(root, old, new)
        check_desktop.check_vault(root, first, successor=second)
        connections(root, first, second)
        for binary in (probe_selection_codex.STANDALONE, probe_selection_codex.DESKTOP):
            result = probe_selection_codex.probe(first, binary, second)
            print("PASS  Смена тестовой сборки и четыре чата", result["version"], result["restored"])


if __name__ == "__main__":
    main()
