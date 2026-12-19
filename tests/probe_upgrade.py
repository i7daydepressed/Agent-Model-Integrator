"""Обновление и возврат на отдельном проекте. Нужна история Git с v0.0.1."""

import argparse
import os
from pathlib import Path
import secrets
import shutil
import socket
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))
from tools.package import FILES

BASE = "8267fe55c5e3bbc86d953312a7370b62c6ddc048"
OLD = (
    "compose.yaml",
    "Dockerfile",
    ".dockerignore",
    "container_runtime.py",
    "gigabridge.py",
    "litellm.yaml",
    "response_usage.py",
    "smoke.py",
    "upstream_audit/stream_shape.py",
    "upstream_audit/sitecustomize.py",
)


def check(condition, reason):
    if not condition:
        raise AssertionError(reason)


def run(folder, length):
    project = "ami-upgrade-" + secrets.token_hex(6)
    backup = project + "-ami-backup:0.0.1"
    allowed = ("PATH", "HOME", "DOCKER_HOST", "DOCKER_CONTEXT", "DOCKER_CONFIG", "XDG_RUNTIME_DIR")
    env = {key: os.environ[key] for key in allowed if key in os.environ}
    manifest = folder / "v001.yaml"
    env["PREVIOUS_COMPOSE"] = str(manifest)
    env["CODEX_HOME"] = str(folder / "unused-home")
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        port = sock.getsockname()[1]

    def execute(*args, expect=0, timeout=150):
        result = subprocess.run(args, cwd=folder, env=env, capture_output=True, timeout=timeout)
        if expect is not None:
            if result.returncode != expect and args[2:3] == ("tools/upgrade.py",):
                # для диагностики достаточно этапа и причины без аргументов Docker и содержимого файлов
                hints = (
                    "Сборка и проверка",
                    "docker run",
                    "docker build",
                    "docker compose",
                    "Кандидат остановлен",
                    "не ответил вовремя",
                    "права",
                    "контейнер",
                    "том",
                    "файл",
                    "Нужны штатный образ",
                    "другой установке",
                    "неизвестная версия",
                    "приватный адрес",
                )
                diagnostic = (result.stdout + result.stderr).decode(errors="replace").casefold()
                print("Upgrade:", [word for word in hints if word.casefold() in diagnostic], flush=True)
            check(
                result.returncode == expect, f"Ошибка проверки {args[0]} {args[1]}, код {result.returncode}"
            )
        return result.stdout + result.stderr

    def compose(*args):
        timeout = 600 if args[0] == "build" else 150
        return execute("docker", "compose", "-p", project, *args, timeout=timeout)

    def update(*args, expect=0):
        output = execute(sys.executable, "-B", "tools/upgrade.py", *args, expect=expect, timeout=720)
        check(secret.encode() not in output and b"/giga-" not in output, "Диагностика обновления")
        return output

    def current():
        return compose("ps", "-q", "bridge").strip()

    for file in OLD:
        path = folder / file
        path.parent.mkdir(exist_ok=True)
        old = subprocess.check_output(["git", "cat-file", "blob", BASE + ":" + file], cwd=ROOT)
        path.write_bytes(old)
    shutil.copyfile(folder / "compose.yaml", manifest)
    secret = "fixture-" + secrets.token_hex(24)
    settings = folder / ".env"
    settings.write_text(
        f"CLOUD_RU_API_KEY={secret}\nGIGABRIDGE_PORT={port}\nCOMPOSE_PROJECT_NAME={project}\n"
        "GIGABRIDGE_AUTO_COMPACT_TOKEN_LIMIT=208000\n"
    )
    if length == 48 or sys.platform.startswith("linux"):
        check(os.getuid() > 0, "Нужен обычный пользователь")
        with settings.open("a") as output:
            output.write(f"AMI_UID={os.getuid()}\n")
    settings.chmod(0o600)
    saved = settings.read_bytes()

    try:
        compose("build", "bridge")
        if length == 32:
            # старые установки создавали более короткий маршрут
            code = (
                "import os,secrets,pathlib;os.umask(0o077);"
                "pathlib.Path('/var/lib/gigabridge/route').write_text(secrets.token_hex(16))"
            )
            compose("run", "--rm", "--no-deps", "--entrypoint", "python3", "bridge", "-c", code)
        compose("up", "-d", "--wait", "--wait-timeout", "90")
        original = current()
        previous = compose("exec", "-T", "bridge", "gigabridge", "config", "--default")
        check(len(previous.split(b"/giga-")[1].split(b"/")[0]) == length, "Формат прежнего маршрута")

        for relative in (
            "compose.yaml",
            "Dockerfile",
            ".dockerignore",
            "appsettings.json",
            "AgentModelIntegrator.csproj",
            "tools/upgrade.py",
            "tests/Ami.Tests.csproj",
            *(path for path in FILES if path.endswith(".cs")),
        ):
            target = folder / relative
            target.parent.mkdir(exist_ok=True)
            shutil.copyfile(ROOT / relative, target)

        for name, addition in (
            ("порта", b"AMI_PORT=4080\n"),
            ("порога", b"AMI_AUTO_COMPACT_TOKEN_LIMIT=258000\n"),
        ):
            conflict = saved + addition
            settings.write_bytes(conflict)
            update("migrate-settings", expect=1)
            check(settings.read_bytes() == conflict and current() == original,
                  f"Конфликт {name} изменил файл настроек или прежнюю службу")

        settings.write_bytes(saved)
        expected_settings = saved.replace(b"\nGIGABRIDGE_PORT=", b"\nAMI_PORT=", 1).replace(
            b"\nGIGABRIDGE_AUTO_COMPACT_TOKEN_LIMIT=", b"\nAMI_AUTO_COMPACT_TOKEN_LIMIT=", 1
        )
        update("migrate-settings")
        check(settings.read_bytes() == expected_settings and current() == original,
              "Перенос изменил данные помимо имён настроек или прежнюю службу")
        saved = expected_settings
        update("migrate-settings")
        check(settings.read_bytes() == saved and current() == original,
              "Повтор переноса изменил файл настроек или прежнюю службу")

        settings.write_bytes(saved + b"AMI_COMPACTION_MODE=AUTO\n")
        message = update("check", expect=1)
        check(b"AMI_COMPACTION_MODE" in message and current() == original, "Неверный режим повлиял на прежний контейнер")
        bad_threshold = saved.replace(b"\nAMI_AUTO_COMPACT_TOKEN_LIMIT=208000\n",
                                      b"\nAMI_AUTO_COMPACT_TOKEN_LIMIT=bad\n", 1)
        settings.write_bytes(bad_threshold + b"AMI_COMPACTION_MODE=auto\n")
        message = update("check", expect=1)
        check(b"AMI_AUTO_COMPACT_TOKEN_LIMIT" in message and current() == original,
              "Режим auto перестал проверять ручной порог для возврата")
        if length == 32:
            saved += b"AMI_COMPACTION_MODE=auto\n"
        settings.write_bytes(saved)
        update("check")
        check(current() == original, "Подготовка изменила работающую службу")

        if length == 32:
            # сбой именно после переключения, обратный запуск реальный
            failure = """
from tools.upgrade import Installation, UpdateError
service = Installation()
verify = service.check_result
def fail_current(program, image):
    verify(program, image)
    if program == "ami":
        raise UpdateError("expected failure")
service.check_result = fail_current
try:
    service.upgrade()
except UpdateError as error:
    if "Восстановлена v0.0.1" in str(error):
        print("rollback passed")
"""
            status = execute(sys.executable, "-B", "-c", failure)
            check(b"rollback passed" in status, "Автоматический возврат")
            check(
                compose("exec", "-T", "bridge", "gigabridge", "config", "--default") == previous,
                "Адрес после автоматического возврата",
            )

        update("upgrade")
        first = current()
        check(first and first != original, "Не заменена версия")
        check(compose("exec", "-T", "bridge", "ami", "config", "--default") == previous, "Новый адрес")
        update("upgrade")
        check(first == current(), "Повтор сменил работающий контейнер")
        settings.write_bytes(saved.replace(secret.encode(), b""))
        update("rollback", expect=1)
        settings.write_bytes(saved)
        check(first == current(), "Отказ при пустом ключе изменил службу")
        if length == 32:
            compose("stop", "bridge")
            check(not current(), "Ожидалась остановленная AMI")
        if b"AMI_UID=" in saved:
            # имитируем расхождение двух тестовых томов, сохраняя оригинал внутри старого
            def change_fixture(code):
                execute(
                    "docker",
                    "run",
                    "--rm",
                    "--network",
                    "none",
                    "--cap-drop",
                    "ALL",
                    "--read-only",
                    "--mount",
                    f"type=volume,source={project}_bridge_state,target=/var/lib/gigabridge",
                    "--entrypoint",
                    "python3",
                    backup,
                    "-c",
                    "from pathlib import Path; import os,secrets; os.umask(0o077); "
                    "name=Path('/var/lib/gigabridge/route'); old=name.with_name('original'); " + code,
                )

            change_fixture("name.rename(old); name.write_text(secrets.token_hex(24))")
            try:
                message = update("rollback", expect=1)
                check("разные адреса".encode() in message, "Различие адресов не выявлено")
            finally:
                change_fixture("old.replace(name)")
        update("rollback")
        check(compose("exec", "-T", "bridge", "gigabridge", "config", "--default") == previous, "Откат")
        check(settings.read_bytes() == saved and not Path(env["CODEX_HOME"]).exists(), "Затронуты настройки")
        print(
            f"PASS: {length} символов, режим {'auto' if length == 32 else 'manual по умолчанию'}, "
            f"перенос настроек, отказ до замены, обновление, повтор и откат, "
            f"служба остановлена перед возвратом = {length == 32}, раздельные тома = {b'AMI_UID=' in saved}"
        )
    finally:
        compose("down", "--volumes", "--rmi", "local")
        for tag in (backup, project + "-bridge:latest"):
            execute("docker", "image", "rm", tag, expect=None)
        volumes = (
            execute(
                "docker",
                "volume",
                "ls",
                "--filter",
                "label=com.docker.compose.project=" + project,
                "--format",
                "{{.Name}}",
            )
            .decode()
            .splitlines()
        )
        for name in volumes:
            check(name in {project + "_bridge_state", project + f"_bridge_state_u{os.getuid()}"}, "Чужой том")
            execute("docker", "volume", "rm", name)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--length", type=int, choices=(32, 48))
    args = parser.parse_args()
    os.umask(0o077)
    for length in [args.length] if args.length else [32, 48]:
        with tempfile.TemporaryDirectory(prefix="AMI upgrade ") as root:
            run(Path(root).resolve(), length)


if __name__ == "__main__":
    main()
