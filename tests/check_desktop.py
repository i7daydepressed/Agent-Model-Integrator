"""Проверить сборку macOS, выход из меню и отмену на имитаторе."""

from contextlib import contextmanager
import json
import os
import plistlib
from pathlib import Path
import select
import shlex
import shutil
import subprocess
import sys
import tempfile
import time

import check_service as service
import check_window
from check_service import check_free, free_port, prefix, request, require, upstream

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "tools"))
from build_desktop import build, build_owner


def expect(app, *events, timeout=12):
    remaining = set(events)
    until = time.monotonic() + timeout
    while remaining:
        readable, _, _ = select.select([app.stdout], [], [], max(0, until - time.monotonic()))
        require(readable, "Нет события " + ", ".join(sorted(remaining)))
        line = app.stdout.readline(100)
        require(line.endswith(b"\n"), "Окно завершилось без нужного события")
        event = line.decode("ascii").strip()
        if event not in remaining:
            require(event in ("service_starting", "service_stopping", "service_slow_start"),
                    "Неожиданное состояние окна при ожидании " + ", ".join(sorted(remaining)))
        remaining.discard(event)


def process_id(app):
    result = subprocess.run(["/usr/bin/pgrep", "-P", str(app.pid)], capture_output=True,
                            text=True, timeout=3)
    children = result.stdout.split()
    require(result.returncode == 0 and len(children) == 1, "Ожидался один процесс службы")
    return int(children[0])


def reopen(app):
    app.stdin.write(b"reopen\n")
    expect(app, "window_reopened")


def quit_app(app):
    app.stdin.write(b"quit\n")
    expect(app, "service_stopped")
    require(app.wait(timeout=6) == 0, "Не завершилось приложение")


@contextmanager
def window(binary, home, port, **extra):
    env = dict(HOME=str(home), CFFIXED_USER_HOME=str(home), TMPDIR=str(home) + "/",
               PATH=os.defpath, AMI_PORT=str(port), DOTNET_NOLOGO="1", **extra)
    with subprocess.Popen([binary, "--check"], cwd=home, env=env, bufsize=0, stdin=subprocess.PIPE,
                          stdout=subprocess.PIPE, stderr=subprocess.DEVNULL) as app:
        try:
            yield app
        finally:
            if app.poll() is None:
                app.stdin.close()
                try:
                    app.wait(timeout=7)
                except subprocess.TimeoutExpired:
                    app.kill()
                    app.wait(timeout=5)


def native(binary, home):
    info = plistlib.loads((binary.parents[1] / "Info.plist").read_bytes())
    require(info.get("LSUIElement") is False, "Приложение скрыто из Dock")
    sender = home / "desktop-event"
    subprocess.run(["xcrun", "swiftc", ROOT / "tests/DesktopEvent.swift", "-o", sender],
                   timeout=60, check=True)

    def send_event(app, action):
        require(app.poll() is None, "Тестовое приложение завершилось до события macOS")
        subprocess.run([sender, str(app.pid), binary.resolve(), action], timeout=6, check=True)

    state = home / "Library/Application Support/Agent Model Integrator"
    state.parent.mkdir(parents=True)
    with upstream() as occupant:
        with window(binary, home, occupant.server_port) as app:
            expect(app, "window_closed", "service_occupied")
            reopen(app)
            quit_app(app)
        require(not (state / "route").exists(), "Адрес создан на чужом порту")
        require(occupant.probes == occupant.calls == 0, "Посторонняя служба получила запрос")
        with request(occupant.server_port, "/") as response:
            require(json.load(response)["ready"], "Посторонний процесс остановлен")

    port = free_port()
    with window(binary, home, port) as app:
        expect(app, "window_closed", "service_ready")
        pid = process_id(app)
        path = prefix(state)
        with request(port, path + "/models") as response:
            require(json.load(response) == dict(models=[], object="list", data=[]), "В каталоге есть модели")
        with request(port, path + "/responses", 503, {"input": "17+26"}) as response:
            require(json.load(response)["error"]["code"] == "provider_not_configured", "Ошибка без ключей")
        listing = dict(jsonrpc="2.0", method="tools/list", id=1)
        with request(port, path + "/mcp", data=listing, headers={"X-AMI-Channel": "fixture-mcp-a"}) as response:
            require(json.load(response)["result"]["tools"] == [], "Тестовый канал доступен рабочей службе")
        require(not (home / ".codex").exists(), "Профиль создан без подтверждения")
        app.stdin.write(b"dock-reopen\n")
        expect(app, "dock_waiting")
        send_event(app, "reopen")
        expect(app, "dock_reopened", "window_reopened")
        require(pid == process_id(app), "Повторное открытие окна сменило службу")
        with request(port, path + "/health") as response:
            require(json.load(response)["ready"], "Нет ответа после открытия окна")
        send_event(app, "quit")
        expect(app, "service_stopped")
        require(app.wait(timeout=6) == 0, "Не завершилось приложение после выхода через macOS")
    check_free(port)
    print("PASS  Занятый порт, пустой каталог, меню, возврат из Dock, тот же процесс и выход через macOS")

    with window(binary, home, port) as app:
        expect(app, "service_ready", "window_closed")
        require(prefix(state) == path, "Перезапуск изменил адрес")
        app.kill()
        app.wait(timeout=3)
    until = time.monotonic() + 6
    while True:
        try:
            check_free(port)
            break
        except OSError:
            require(time.monotonic() < until, "Служба осталась после потери родителя")
            time.sleep(0.05)
    print("PASS  Перезапуск, завершение при потере родителя")


def with_model(binary, home, dll):
    # В отдельной копии роль службы выполняет тестовая сборка с локальным клиентом.
    test_bundle = home / "Fixture.app"
    shutil.copytree(binary.parents[2], test_bundle)
    launcher = test_bundle / "Contents/Resources/Service/ami"
    launcher.unlink()
    command = shlex.join([shutil.which("dotnet"), str(dll)])
    launcher.write_text('#!/bin/sh\nsleep 3.5\nexec ' + command + ' "$@"\n')
    launcher.chmod(0o700)
    test_binary = test_bundle / binary.relative_to(binary.parents[2])
    state = home / "fixture"
    port = free_port()
    with upstream() as mock, window(test_binary, home, port, AMI_TEST_STATE=str(state),
                                   AMI_TEST_UPSTREAM=str(mock.server_port)) as app:
        expect(app, "window_closed", "service_slow_start", "service_ready")
        pid = process_id(app)
        service.ask(port, state)
        reopen(app)
        require(process_id(app) == pid, "После медленного старта появился новый процесс")
        service.interrupt(port, state, app, mock, stop_process=quit_app)
        require(mock.calls == 2, "Неожиданное число запросов")
    check_free(port)
    print("PASS  Медленный старт, ответ при скрытом окне, выход из меню во время передачи")

    # Первую команду имитатор пропускает. Вторая должна дойти до того же процесса.
    launcher.write_text("""#!/bin/sh
printf '{"state":"ready","version":"1.0","pid":%s,"configured":false,"instance":"00000000-0000-0000-0000-000000000001"}\\n' "$$"
while read -r command; do
    if [ "$command" = quit ]; then
        if [ "$seen" = yes ]; then exit 0; fi
        seen=yes
    fi
done
""")
    with window(test_binary, home, port) as app:
        expect(app, "service_ready", "window_closed")
        reopen(app)
        pid = process_id(app)
        app.stdin.write(b"quit\n")
        expect(app, "service_stop_timeout", "exit_retry_ready")
        require(process_id(app) == pid, "Остановка имитатора подтверждена до его завершения")
        quit_app(app)
    print("PASS  Отказ первой остановки и явный повтор выхода")


def check_profiles(root):
    runner = root / "profiles/Ami.ProfileTests.dll"
    subprocess.run(["dotnet", "publish", "tests/Profiles/Ami.ProfileTests.csproj", "-c", "Release",
                    "--nologo", "-o", runner.parent], cwd=ROOT, check=True)
    build_owner(runner.parent / "libAmiOwner.dylib")
    subprocess.run(["dotnet", runner], cwd=ROOT, check=True)
    panel = Path(tempfile.mkdtemp(prefix="ami-panel-", dir=root))
    client = panel / ".local/bin/codex"
    client.parent.mkdir(parents=True)
    client.touch(mode=0o700)
    isolated = dict(HOME=str(panel), CFFIXED_USER_HOME=str(panel), TMPDIR=str(panel) + "/",
                    CODEX_HOME=str(panel / ".codex"), AMI_PORT="4080", PATH=os.defpath,
                    DOTNET_CLI_HOME=str(panel), DOTNET_NOLOGO="1")
    subprocess.run([shutil.which("dotnet"), runner, "panel"], cwd=panel, env=isolated, timeout=25, check=True)


def check_vault(root, dll, successor=None):
    vault = root / "vault"
    vault.mkdir(mode=0o700)
    host = dll.parent / "Ami.Tests"
    changed = dll.parent / "Ami.Changed"
    shutil.copy2(host, changed)
    for binary, label in ((host, "first"), (changed, "second")):
        subprocess.run(["/usr/bin/codesign", "--force", "-s", "-", "-i", "local.ami.test." + label, binary],
                       check=True)
    with upstream() as model:
        isolated = dict(HOME=str(vault), CFFIXED_USER_HOME=str(vault), TMPDIR=str(vault) + "/",
                        PATH=os.defpath, DOTNET_CLI_HOME=str(vault), DOTNET_NOLOGO="1",
                        DOTNET_ROOT=str(Path(shutil.which("dotnet")).resolve().parent),
                        AMI_TEST_UPSTREAM=str(model.server_port))
        if successor is not None:
            target = dll.parent / "Next"
            shutil.copytree(successor.parent, target)
            subprocess.run(["/usr/bin/codesign", "--force", "-s", "-", "-i", "local.ami.test.first",
                            target / "Ami.Tests"], check=True)
            isolated["AMI_TEST_UPGRADE"] = "1"
        subprocess.run([host, "vault-test"], cwd=vault, env=isolated, timeout=45, check=True)
        require(model.calls == 2, "Проверка ответа до и после повторного запуска")
        print("PASS  Два ответа 43 из службы с временной связкой")



def main():
    if sys.platform != "darwin" or os.getuid() == 0:
        raise SystemExit("Нужен сеанс обычного пользователя macOS.")
    with tempfile.TemporaryDirectory(prefix="ami-desktop-") as folder:
        root = Path(folder).resolve()
        dll = root / "test/Ami.Tests.dll"
        subprocess.run(["dotnet", "publish", "tests/Ami.Tests.csproj", "-c", "Release", "--nologo",
                        "-p:UseAppHost=true", "-o", dll.parent], cwd=ROOT, check=True)
        check_profiles(root)
        check_window.check(root, dll, ROOT / "Desktop/bin/Release/net10.0/AMI.png")
        check_vault(root, dll)

        service.check(dll)
        subprocess.run([sys.executable, "-B", ROOT / "tests/check_connections.py", dll], cwd=ROOT,
                       timeout=100, check=True)
        subprocess.run([sys.executable, "-B", ROOT / "tests/check_catalog.py", dll], cwd=ROOT,
                       timeout=130, check=True)
        subprocess.run([sys.executable, "-B", ROOT / "tests/check_sber.py", dll], cwd=ROOT,
                       timeout=100, check=True)
        for check in ("check_limits.py", "check_quota.py", "check_dashboard.py"):
            subprocess.run([sys.executable, "-B", ROOT / "tests" / check, dll], cwd=ROOT,
                           timeout=120, check=True)
        binary = build(root / "AMI.app")
        home = root / "home"
        home.mkdir(mode=0o700)
        native(binary, home)
        with_model(binary, home, dll)


if __name__ == "__main__":
    main()
