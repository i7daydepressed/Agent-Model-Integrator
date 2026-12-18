#!/usr/bin/env python3
"""Подключает локальный AMI к Codex Desktop или к отдельному профилю CLI."""

import os
from pathlib import Path
import re
import stat
import subprocess
import sys
import tempfile
import tomllib


ROOT = Path(__file__).resolve().parents[1]
PROVIDER = "gigachat-4-708b"
DEFAULTS = {
    "model_provider": PROVIDER,
    "model": "giga4-708b",
    "model_reasoning_effort": "none",
}
LOCAL_URL = re.compile(
    r"http://127\.0\.0\.1:([1-9][0-9]{3,4})/"
    r"(?:ami-[0-9a-f]{48}|giga-[0-9a-f]{32}(?:[0-9a-f]{16})?)/v1"
)


class SetupError(Exception):
    pass


def codex_home():
    directory = os.environ.get("CODEX_HOME")
    if not directory:
        home = os.environ.get("HOME")
        if not home:
            raise SetupError("Укажите абсолютный путь CODEX_HOME или HOME.")
        directory = Path(home) / ".codex"
    path = Path(directory)
    if not path.is_absolute() or path.is_symlink():
        raise SetupError("Нужен абсолютный путь к каталогу Codex без ссылки.")
    if path.exists():
        info = path.stat()
        if not stat.S_ISDIR(info.st_mode) or info.st_uid != os.getuid() or info.st_mode & 0o022:
            raise SetupError("Проверьте владельца и права каталога Codex.")
    return path


def ami(*arguments):
    # в ошибках Compose могут оказаться приватные данные
    command = ["docker", "compose", "exec", "-T", "bridge", "ami", *arguments]
    try:
        result = subprocess.run(
            command, cwd=ROOT, stdin=subprocess.DEVNULL, capture_output=True, check=True, timeout=30
        )
    except (OSError, subprocess.SubprocessError):
        raise SetupError("Проверьте запуск AMI и готовность службы bridge.") from None
    return result.stdout


def parse_toml(data):
    try:
        return tomllib.loads(data.decode("utf-8"))
    except (ValueError, RecursionError):
        raise SetupError("Не удалось прочитать настройки TOML. Проверьте синтаксис.") from None


def provider_table(config):
    providers = config.get("model_providers", {})
    if not isinstance(providers, dict):
        raise SetupError("Ожидалась таблица model_providers.")
    return providers.get(PROVIDER)


def settings(mode, empty):
    arguments = ["config"]
    if mode == "cli":
        arguments.append("--cli")
    elif empty:
        arguments.append("--default")
    generated = parse_toml(ami(*arguments))
    provider = provider_table(generated)
    base = provider.get("base_url") if isinstance(provider, dict) else None
    match = LOCAL_URL.fullmatch(base) if isinstance(base, str) else None
    if not match or not 1024 <= int(match[1]) <= 65535:
        raise SetupError("AMI вернул неверный локальный адрес.")

    expected = {
        "name": "GigaChat 4 708B",
        "base_url": base,
        "model_catalog_url": base + "/models",
        "wire_api": "responses",
    }
    if mode == "cli":
        expected["experimental_bearer_token"] = "ami-loopback"
    defaults = DEFAULTS if mode == "cli" or empty else {}
    if generated != {**defaults, "model_providers": {PROVIDER: expected}}:
        raise SetupError("Неожиданные параметры провайдера AMI.")

    # переносим только проверенные поля, без постороннего текста из контейнера
    lines = [f'{key} = "{value}"' for key, value in defaults.items()]
    if lines:
        lines.append("")
    lines.append(f"[model_providers.{PROVIDER}]")
    lines.extend(f'{key} = "{value}"' for key, value in expected.items())
    block = ("\n".join(lines) + "\n").encode("utf-8")
    return expected, block


def read_profile(path, *, restrict_if=None):
    try:
        info = path.lstat()
    except FileNotFoundError:
        return None
    if not stat.S_ISREG(info.st_mode) or info.st_uid != os.getuid() or info.st_nlink != 1:
        raise SetupError("Нужен обычный файл настроек текущего пользователя без ссылок.")
    descriptor = os.open(path, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK)
    with os.fdopen(descriptor, "rb") as file:
        if not os.path.samestat(info, os.fstat(descriptor)):
            raise SetupError("Файл настроек изменился. Повторите подключение.")
        data = file.read()
        if data == restrict_if and info.st_mode & 0o077:
            os.fchmod(descriptor, info.st_mode & 0o700)
        return data


def private_copy(path, prefix, data):
    descriptor, name = tempfile.mkstemp(prefix=prefix, dir=path.parent)
    copy = Path(name)
    try:
        with os.fdopen(descriptor, "wb") as file:
            file.write(data)
            file.flush()
            os.fsync(descriptor)
    except OSError:
        copy.unlink(missing_ok=True)
        raise
    return copy


def install(path, original, updated):
    staged = private_copy(path, ".ami-", updated)
    try:
        if original is None:
            # если Codex уже создал файл, сохраняем его
            os.link(staged, path)
            return
        if not os.access(path, os.W_OK):
            raise SetupError("Нет прав на изменение файла настроек.")
        backup = private_copy(path, path.name + ".before-ami.", original)
        try:
            if read_profile(path) != original:
                raise SetupError("Настройки изменились. Повторите подключение.")
            os.replace(staged, path)
        except (OSError, SetupError):
            backup.unlink(missing_ok=True)
            raise
        print("Приватная копия сохранена в", backup.name)
    finally:
        staged.unlink(missing_ok=True)


def connect(mode):
    home = codex_home()
    path = home / ("ami.config.toml" if mode == "cli" else "config.toml")
    original = read_profile(path)
    current = parse_toml(original or b"")
    ami("health")
    expected, block = settings(mode, not original)
    if codex_home() != home:
        raise SetupError("Каталог Codex изменился. Повторите подключение.")
    previous = provider_table(current)
    if previous is not None or (mode == "cli" and original):
        same = previous == expected
        if mode == "cli":
            same = same and all(current.get(key) == value for key, value in DEFAULTS.items())
        if not same:
            raise SetupError("Конфликт настроек AMI. Существующий файл сохранен.")
        if read_profile(path, restrict_if=original) != original:
            raise SetupError("Настройки изменились. Повторите подключение.")
        print("AMI уже подключен.")
        return

    updated = original + b"\n" + block if original else block
    # добавление таблицы может противоречить уже заданным ключам TOML
    if provider_table(parse_toml(updated)) != expected:
        raise SetupError("Не удалось добавить провайдера AMI.")
    home.mkdir(parents=True, mode=0o700, exist_ok=True)
    install(path, original, updated)
    print(
        "Запуск через codex --profile ami" if mode == "cli" else "Выберите GigaChat 4 708B в Codex Desktop."
    )


def main():
    if len(sys.argv) != 2 or sys.argv[1] not in ("desktop", "cli"):
        print("Использование: python3 tools/connect_codex.py desktop|cli", file=sys.stderr)
        return 2
    os.umask(0o077)
    try:
        connect(sys.argv[1])
    except SetupError as error:
        print(error, file=sys.stderr)
        return 1
    except OSError:
        print("Не удалось обновить настройки Codex. Проверьте путь и права.", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
