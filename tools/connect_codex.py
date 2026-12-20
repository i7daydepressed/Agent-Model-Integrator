#!/usr/bin/env python3
"""Подключает локальный AMI к Codex Desktop или к отдельному профилю CLI."""

import os
from pathlib import Path
import pwd
import re
import secrets
import stat
import subprocess
import sys
import tempfile
import tomllib


ROOT = Path(__file__).resolve().parents[1]
PROVIDER = "gigachat-4-708b"
CLI_PROFILES = {"cli": "ami", "cli-mcp": "ami-mcp", "cli-native": "ami-native"}
SEARCH_PROFILES = ("cli-mcp", "cli-native")
DESKTOP_SEARCH_PROFILES = ("desktop-mcp", "desktop-native")
DESKTOP_MARKER = "# Отдельный профиль Desktop для проверки поиска AMI."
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
    is_cli = mode in CLI_PROFILES
    if is_cli:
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
    if is_cli:
        expected["experimental_bearer_token"] = "ami-loopback"
    defaults = DEFAULTS if is_cli or empty else {}
    if generated != {**defaults, "model_providers": {PROVIDER: expected}}:
        raise SetupError("Неожиданные параметры провайдера AMI.")

    # переносим только проверенные поля, без постороннего текста из контейнера
    lines = [f'{key} = "{value}"' for key, value in defaults.items()]
    search = mode in (*SEARCH_PROFILES, *DESKTOP_SEARCH_PROFILES)
    native = search and mode.endswith("-native")
    if search:
        comment = "# Этот профиль дополняет общие настройки Codex из config.toml." if is_cli else DESKTOP_MARKER
        lines.insert(0, comment)
        lines.append('web_search = "live"' if native else 'web_search = "disabled"')
    if native:
        lines.extend(("", "[features]", "standalone_web_search = true"))
    if lines:
        lines.append("")
    lines.append(f"[model_providers.{PROVIDER}]")
    lines.extend(f'{key} = "{value}"' for key, value in expected.items())
    if native:
        expected["supports_standalone_web_search"] = True
        lines.append("supports_standalone_web_search = true")
        lines.extend(("", "[mcp_servers.ami_search]", f'url = "{base}/mcp"', "enabled = false", "required = false"))
    elif search:
        lines.extend((
            "",
            "[mcp_servers.ami_search]",
            f'url = "{base}/mcp"',
            "enabled = true",
            "required = false",
            'enabled_tools = ["web_search"]',
            'default_tools_approval_mode = "prompt"',
            "",
            "[mcp_servers.ami_search.tools.web_search]",
            'approval_mode = "prompt"',
        ))
    block = ("\n".join(lines) + "\n").encode("utf-8")
    return expected, block


def same_settings(current, expected):
    # в Python булевы значения равны целым 0 и 1, а в TOML это разные типы
    if type(current) is not type(expected):
        return False
    if isinstance(expected, dict):
        return current.keys() == expected.keys() and all(
            same_settings(current[key], value) for key, value in expected.items()
        )
    return current == expected


def read_profile(path, *, restrict_if=None, strict_private=False):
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
        if data == restrict_if:
            mode = stat.S_IMODE(info.st_mode)
            if strict_private and mode & ~0o600:
                os.fchmod(descriptor, mode & 0o600)
            elif mode & 0o077:
                os.fchmod(descriptor, mode & 0o700)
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


def check_search_parent(home, expected):
    # Codex объединяет профиль с config.toml, включая команды, токены и дополнительные заголовки
    common = parse_toml(read_profile(home / "config.toml") or b"")
    servers = common.get("mcp_servers", {})
    if not isinstance(servers, dict) or "ami_search" in servers:
        raise SetupError("Проверьте mcp_servers.ami_search в config.toml. Профиль поиска не изменен.")
    provider = provider_table(common)
    if provider is None:
        return
    if not isinstance(provider, dict) or any(
        key not in expected or not same_settings(value, expected[key]) for key, value in provider.items()
    ):
        raise SetupError("Проверьте общую запись провайдера AMI в config.toml. Профиль поиска не изменен.")


def require_search_support():
    try:
        ami("search-status")
    except SetupError:
        raise SetupError("Проверьте версию запущенного AMI. Нужна сборка с поддержкой поиска.") from None


def isolated_desktop_home():
    if not os.environ.get("CODEX_HOME"):
        raise SetupError("Для поиска в Desktop явно задайте отдельный пустой каталог CODEX_HOME.")
    path = codex_home()
    if not path.is_dir() or path.resolve() != path:
        raise SetupError("Нужен существующий изолированный каталог CODEX_HOME без ссылок.")
    try:
        account_home = Path(pwd.getpwuid(os.getuid()).pw_dir)
    except KeyError:
        raise SetupError("Не удалось проверить домашний каталог пользователя.") from None
    ordinary_homes = {account_home / ".codex", Path.home() / ".codex"}
    for ordinary in ordinary_homes:
        ordinary = ordinary.resolve()
        if path.is_relative_to(ordinary) or (
            ordinary.exists() and any(ordinary.samefile(parent) for parent in (path, *path.parents))
        ):
            raise SetupError("Обычный каталог Codex и его подпапки допустимы только для обычного подключения.")
    return path


def isolated_desktop_contents(directory):
    names = os.listdir(directory)
    if not names:
        return None
    if names != ["config.toml"]:
        raise SetupError("В изолированном каталоге есть другие файлы. Настройки не изменены.")
    info = os.stat("config.toml", dir_fd=directory, follow_symlinks=False)
    if (not stat.S_ISREG(info.st_mode) or info.st_uid != os.getuid() or info.st_nlink != 1
            or stat.S_IMODE(info.st_mode) != 0o600):
        raise SetupError("Нужен собственный config.toml с правами 0600 без ссылок.")
    flags = os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK
    with os.fdopen(os.open("config.toml", flags, dir_fd=directory), "rb") as file:
        if not os.path.samestat(info, os.fstat(file.fileno())):
            raise SetupError("Файл настроек изменился. Повторите подключение.")
        marker = (DESKTOP_MARKER + "\n").encode()
        if file.read(len(marker)) != marker or info.st_size > 4096:
            raise SetupError("Существующий config.toml не принадлежит этому подключению. Файл сохранен.")
        return marker + file.read(4096)


def install_desktop_search(directory, block):
    staged = ".ami-" + secrets.token_hex(16)
    flags = os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW
    descriptor = os.open(staged, flags, 0o600, dir_fd=directory)
    try:
        with os.fdopen(descriptor, "wb") as file:
            file.write(block)
            file.flush()
            os.fsync(descriptor)
        if os.listdir(directory) != [staged]:
            raise SetupError("Изолированный каталог изменился. Настройки не изменены.")
        os.link(staged, "config.toml", src_dir_fd=directory, dst_dir_fd=directory, follow_symlinks=False)
    finally:
        os.unlink(staged, dir_fd=directory)


def connect_desktop_search(mode):
    home = isolated_desktop_home()
    info = home.stat(follow_symlinks=False)
    directory = os.open(home, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW)
    try:
        if not os.path.samestat(info, os.fstat(directory)):
            raise SetupError("Каталог Codex изменился. Повторите подключение.")
        original = isolated_desktop_contents(directory)
        ami("health")
        require_search_support()
        _, block = settings(mode, empty=True)
        if not os.path.samestat(isolated_desktop_home().stat(follow_symlinks=False), info):
            raise SetupError("Каталог Codex изменился. Повторите подключение.")
        if isolated_desktop_contents(directory) != original or (original is not None and original != block):
            raise SetupError("Конфликт настроек AMI. Существующий файл сохранен.")
        if original is None:
            install_desktop_search(directory, block)
    finally:
        os.close(directory)
    print("Готов отдельный профиль Desktop для проверки поиска AMI.")


def connect(mode):
    if mode in DESKTOP_SEARCH_PROFILES:
        return connect_desktop_search(mode)
    home = codex_home()
    profile = CLI_PROFILES.get(mode)
    path = home / (f"{profile}.config.toml" if profile else "config.toml")
    original = read_profile(path)
    current = parse_toml(original or b"")
    ami("health")
    if mode in SEARCH_PROFILES:
        require_search_support()
    expected, block = settings(mode, not original)
    if codex_home() != home:
        raise SetupError("Каталог Codex изменился. Повторите подключение.")
    if mode in SEARCH_PROFILES:
        check_search_parent(home, expected)
    previous = provider_table(current)
    if previous is not None or (profile and original):
        same = previous == expected
        if mode == "cli":
            same = same and all(current.get(key) == value for key, value in DEFAULTS.items())
        elif mode in SEARCH_PROFILES:
            same = same_settings(current, parse_toml(block))
        if not same:
            raise SetupError("Конфликт настроек AMI. Существующий файл сохранен.")
        if read_profile(path, restrict_if=original, strict_private=mode in SEARCH_PROFILES) != original:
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
        f"Запуск через codex --profile {profile}" if profile else "Выберите GigaChat 4 708B в Codex Desktop."
    )


def main():
    if len(sys.argv) != 2 or sys.argv[1] not in ("desktop", *CLI_PROFILES, *DESKTOP_SEARCH_PROFILES):
        print("Использование: python3 tools/connect_codex.py desktop|cli|cli-mcp|cli-native|desktop-mcp|desktop-native",
              file=sys.stderr)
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
