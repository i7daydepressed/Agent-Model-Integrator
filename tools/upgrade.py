"""Проверяет и переносит настройки AMI, обновляет v0.0.1 или v0.1.0 с возвратом исходного образа."""

import argparse
import hashlib
import http.client
import json
import os
from pathlib import Path
import re
import secrets
import stat
import subprocess
import sys
import tempfile
import time
import tomllib
from urllib.parse import urlsplit


ROOT = Path(__file__).resolve().parents[1]
BASE_COMMIT = "8267fe55c5e3bbc86d953312a7370b62c6ddc048"
BASE_SHA256 = "491b7bf2a146ff592d46a64979498eb96a4dc2e893b0857a1a49dfc5f71df3e2"
PROVIDER = "gigachat-4-708b"
LEGACY_VERSION = "0.0.1"
PREVIOUS_VERSION = "0.1.0"
TARGET_VERSION = "0.1.5-dev"
VERSION_LABEL = "org.opencontainers.image.version"
SOURCE_VERSION_LABEL = "io.ami.upgrade.source-version"
SOURCE_IMAGE_LABEL = "io.ami.upgrade.source-image"
ADDRESS_LABEL = "io.ami.upgrade.address-sha256"
COMPOSE_SHA256 = "4aef044ba07a62e4a5311fd9df3103923fbeadf45909c66ca9ba5bf5337c46b5"
DEFAULT_USER = "65532:65532"


class UpdateError(Exception):
    pass


def require(ok, message):
    if not ok:
        raise UpdateError(message)


def command(*args, data=None, timeout=40, optional=False, environment=None):
    env = os.environ.copy()
    # старый Compose читает секрет из окружения, при возврате берем именно локальный .env
    for name in (
        "CLOUD_RU_API_KEY",
        "COMPOSE_FILE",
        "COMPOSE_PROFILES",
        "COMPOSE_PROJECT_NAME",
        "COMPOSE_ENV_FILES",
        "AMI_PORT",
        "AMI_AUTO_COMPACT_TOKEN_LIMIT",
        "AMI_COMPACTION_MODE",
        "AMI_UID",
        "GIGABRIDGE_PORT",
        "GIGABRIDGE_AUTO_COMPACT_TOKEN_LIMIT",
    ):
        env.pop(name, None)
    env.update(environment or {})
    try:
        result = subprocess.run(args, cwd=ROOT, env=env, input=data, capture_output=True, timeout=timeout)
    except (OSError, subprocess.TimeoutExpired):
        raise UpdateError(f"Не удалось выполнить {args[0]} {args[1]}.") from None
    if result.returncode:
        if optional:
            return b""
        raise UpdateError(f"Команда {args[0]} {args[1]} завершилась с ошибкой. Проверьте состояние Docker.")
    return result.stdout.strip()


def previous_manifest():
    file = os.environ.get("PREVIOUS_COMPOSE")
    if file:
        raw = Path(file).read_bytes()
    else:
        try:
            raw = command("git", "cat-file", "blob", BASE_COMMIT + ":compose.yaml", optional=True)
        except UpdateError:
            raw = b""
    clean = raw.replace(b"\r\n", b"\n").rstrip() + b"\n"
    require(
        hashlib.sha256(clean).hexdigest() == BASE_SHA256,
        "Нужен исходный compose.yaml версии v0.0.1. Укажите путь через PREVIOUS_COMPOSE.",
    )
    return clean


def checked_manifest():
    # при возврате к v0.1.0 тот же файл задает и адрес прослушивания, и подключение состояния
    manifest = ROOT / "compose.yaml"
    require(not manifest.is_symlink(), "При обновлении нужен штатный compose.yaml без ссылки.")
    raw = manifest.read_bytes().replace(b"\r\n", b"\n").rstrip() + b"\n"
    require(hashlib.sha256(raw).hexdigest() == COMPOSE_SHA256,
            "Для обновления нужен исходный compose.yaml из этой поставки.")
    return raw


def inspect_one(kind, identifier):
    data = command("docker", kind, "inspect", identifier)
    (entry,) = json.loads(data)
    return entry


def service_id(include_stopped=False):
    switches = ["--all"] if include_stopped else []
    value = command("docker", "compose", "ps", *switches, "-q", "bridge").decode()
    require(re.fullmatch("[a-f0-9]{12,64}", value), "Ожидается один контейнер bridge в этом проекте.")
    return value


def read_profile(identifier, program):
    raw = command("docker", "exec", identifier, program, "config", "--default")
    return parse_profile(raw)


def parse_profile(raw):
    profile = tomllib.loads(raw.decode())
    table = profile["model_providers"][PROVIDER]
    base = table["base_url"]
    require(
        profile["model_provider"] == PROVIDER
        and profile["model"] == "giga4-708b"
        and profile["model_reasoning_effort"] == "none"
        and table["wire_api"] == "responses"
        and table["model_catalog_url"] == base + "/models"
        and "experimental_bearer_token" not in table,
        "Провайдер и параметры клиента расходятся.",
    )
    return table


def previous_route(table, port):
    match = re.fullmatch(
        rf"http://127\.0\.0\.1:{port}/giga-([a-f0-9]{{32}}(?:[a-f0-9]{{16}})?)/v1", table["base_url"]
    )
    require(match, "Порт или адрес миграции не совпадает с v0.0.1.")
    return match.group(1).encode("ascii")


def require_local_route(table, port):
    # у установок AMI может сохраниться адрес, ранее выданный GigaBridge
    pattern = rf"http://127\.0\.0\.1:{port}/(?:ami-[a-f0-9]{{48}}|giga-[a-f0-9]{{32}}(?:[a-f0-9]{{16}})?)/v1"
    require(re.fullmatch(pattern, table["base_url"]), "Неожиданный локальный адрес AMI.")


def compaction_mode(value):
    require(value in ("manual", "auto"), "AMI_COMPACTION_MODE должен быть manual или auto.")
    return value


def compaction_threshold(value):
    message = "AMI_AUTO_COMPACT_TOKEN_LIMIT должен быть числом от 1 до 900000."
    require(isinstance(value, str) and re.fullmatch("[0-9]+", value), message)
    digits = value.lstrip("0")
    require(1 <= len(digits) <= 6, message)
    threshold = int(digits)
    require(threshold <= 900000, message)
    return threshold


def check_listener(table, port, threshold, mode="manual"):
    require_local_route(table, port)
    for endpoint in ("/health", "/models"):
        client = http.client.HTTPConnection("127.0.0.1", port, timeout=6)
        try:
            client.request("GET", urlsplit(table["base_url"]).path + endpoint)
            response = client.getresponse()
            require(response.status == 200, "Локальная проверка шлюза не прошла.")
            body = json.loads(response.read(256 * 1024))
        finally:
            client.close()
        if endpoint == "/health":
            require(body.get("ready") is True, "Шлюз ещё не готов.")
        else:
            (model,) = body["models"]
            if mode == "auto":
                threshold_matches = "auto_compact_token_limit" not in model
            else:
                actual_threshold = model.get("auto_compact_token_limit")
                threshold_matches = type(actual_threshold) is int and actual_threshold == threshold
            require(
                model["slug"] == "giga4-708b"
                and model["display_name"] == "GigaChat 4 708B"
                and threshold_matches
                and model["supports_search_tool"] is True
                and model["default_reasoning_level"] == "none",
                "Изменились модель, поиск или порог сжатия.",
            )


PREVIOUS_FIELDS = {
    "GIGABRIDGE_PORT": "AMI_PORT",
    "GIGABRIDGE_AUTO_COMPACT_TOKEN_LIMIT": "AMI_AUTO_COMPACT_TOKEN_LIMIT",
}


def read_settings(path):
    info = path.lstat()
    require(
        stat.S_ISREG(info.st_mode)
        and info.st_nlink == 1
        and info.st_uid == os.getuid()
        and stat.S_IMODE(info.st_mode) in (0o400, 0o600)
        and info.st_size <= 32768,
        "Проверьте владельца и права .env. Ожидается личный файл без ссылок с правами 0600.",
    )
    flags = os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK
    with os.fdopen(os.open(path, flags), "rb") as stream:
        contents = stream.read(32769)
        require(
            os.path.samestat(info, os.fstat(stream.fileno())) and len(contents) == info.st_size,
            "Файл .env был заменён при чтении.",
        )
    try:
        text = contents.decode("utf-8")
    except UnicodeDecodeError:
        raise UpdateError("Используйте UTF-8 для .env.") from None
    allowed = {
        "CLOUD_RU_API_KEY",
        "COMPOSE_PROJECT_NAME",
        "AMI_PORT",
        "AMI_AUTO_COMPACT_TOKEN_LIMIT",
        "AMI_COMPACTION_MODE",
        "AMI_UID",
    }
    updated = []
    seen = set()
    for raw in text.splitlines(keepends=True):
        line = raw.strip()
        if not line or line.startswith("#"):
            updated.append(raw)
            continue
        name, separator, value = line.partition("=")
        name = name.strip()
        target = PREVIOUS_FIELDS.get(name, name)
        require(separator and target in allowed, "Файл .env должен содержать только параметры AMI.")
        require(target not in seen, f"Задайте {target} только один раз. Проверьте новые и прежние имена.")
        seen.add(target)
        value = value.strip()
        if len(value) >= 2 and value[0] == value[-1] and value[0] in ("'", '"'):
            value = value[1:-1]
        if target == "CLOUD_RU_API_KEY":
            require(re.fullmatch(r"[A-Za-z0-9._~+/=-]{1,8192}", value), "Проверьте значение ключа в .env.")
        elif target == "AMI_COMPACTION_MODE":
            compaction_mode(value)
        elif target == "AMI_AUTO_COMPACT_TOKEN_LIMIT":
            compaction_threshold(value)
        elif target == "AMI_PORT":
            digits = value.lstrip("0")
            require(
                re.fullmatch("[0-9]{1,5}", digits) and 1024 <= int(digits) <= 65535,
                "AMI_PORT должен быть числом от 1024 до 65535.",
            )
        elif target == "AMI_UID":
            require(re.fullmatch("[1-9][0-9]{0,9}", value), "Нужен положительный числовой AMI_UID.")
        # меняем только имя слева от первого знака равенства
        updated.append(raw.replace(name, target, 1))
    require("CLOUD_RU_API_KEY" in seen, "Не задан ключ Cloud.ru.")
    stamp = (info.st_dev, info.st_ino, info.st_mode, info.st_ctime_ns, hashlib.sha256(contents).digest())
    result = "".join(updated)
    return stamp, result.encode("utf-8") if result != text else None


def fingerprint(path):
    stamp, updated = read_settings(path)
    require(updated is None, "Сначала перенесите прежние имена настроек командой make migrate-settings.")
    return stamp


def preserve_sync_exclusion(source, temporary):
    # при замене файла macOS не переносит признак исключения из синхронизации
    if sys.platform != "darwin":
        return
    attribute = "com.apple.fileprovider.ignore#P"
    tool = "/usr/bin/xattr"
    if attribute.encode() not in command(tool, str(source)).splitlines():
        return
    require(command(tool, "-p", attribute, str(source)) == b"1", "Проверьте атрибут синхронизации .env.")
    command(tool, "-w", attribute, "1", str(temporary))
    require(command(tool, "-p", attribute, str(temporary)) == b"1", "Не удалось сохранить атрибут .env.")


def migrate_settings():
    path = ROOT / ".env"
    stamp, updated = read_settings(path)
    if updated is None:
        return False

    # файл доступен только владельцу, исходная версия остается на месте до атомарной замены
    handle, name = tempfile.mkstemp(dir=ROOT, prefix=".ami-settings-")
    try:
        with os.fdopen(handle, "wb") as stream:
            preserve_sync_exclusion(path, name)
            stream.write(updated)
            stream.flush()
            os.fchmod(stream.fileno(), stat.S_IMODE(stamp[2]))
            os.fsync(stream.fileno())
        fingerprint(Path(name))
        require(read_settings(path)[0] == stamp, ".env изменился во время переноса. Проверьте настройки.")
        os.replace(name, path)
    finally:
        Path(name).unlink(missing_ok=True)
    return True


def check_files():
    for name in (
        "compose.override.yaml",
        "compose.override.yml",
        "docker-compose.override.yaml",
        "docker-compose.override.yml",
    ):
        require(
            not os.path.lexists(ROOT / name),
            "Обновление рассчитано на стандартный Compose без переопределений.",
        )
    return fingerprint(ROOT / ".env"), hashlib.sha256((ROOT / "compose.yaml").read_bytes()).digest()


RESTRICTED_RUN = (
    "docker",
    "run",
    "--rm",
    "--pull",
    "never",
    "--network",
    "none",
    "--read-only",
    "--cap-drop",
    "ALL",
    "--security-opt",
    "no-new-privileges",
)
OLD_PROGRAM = ["/opt/gigabridge/gigabridge"]


def image_version(image):
    config = image["Config"]
    require(config["User"] == DEFAULT_USER, "Неожиданный пользователь образа.")
    if config["Entrypoint"] == OLD_PROGRAM:
        return LEGACY_VERSION
    version = (config.get("Labels") or {}).get(VERSION_LABEL)
    require(
        config["Entrypoint"] == ["ami"] and version in (PREVIOUS_VERSION, TARGET_VERSION),
        "Неизвестная версия или точка входа образа AMI.",
    )
    return version


def address_digest(table):
    return hashlib.sha256(table["base_url"].encode("ascii")).hexdigest()


def upgrade_source(image):
    # одинаковые версии могут относиться к разным сборкам, тег Docker можно перенести
    labels = image["Config"].get("Labels") or {}
    version = labels.get(SOURCE_VERSION_LABEL)
    identifier = labels.get(SOURCE_IMAGE_LABEL)
    require(
        version in (LEGACY_VERSION, PREVIOUS_VERSION)
        and isinstance(identifier, str)
        and re.fullmatch(r"sha256:[0-9a-f]{64}", identifier)
        and identifier != image["Id"],
        "Для этого образа не подтверждена исходная установка. Возврат остановлен.",
    )
    return version, identifier


class Installation:
    def __init__(self, recover=False):
        self.env_file = ROOT / ".env"
        self.snapshot = check_files()
        self.manifest = checked_manifest()
        self.recover = recover
        self.pending_image = None
        config = json.loads(command("docker", "compose", "config", "--format", "json"))
        self.project = config["name"]
        self.service = config["services"]["bridge"]
        environment = self.service["environment"]
        self.port = int(environment["AMI_PORT"])
        self.compaction_mode = compaction_mode(environment.get("AMI_COMPACTION_MODE", "manual"))
        self.threshold = compaction_threshold(environment["AMI_AUTO_COMPACT_TOKEN_LIMIT"])
        self.old_volume = self.project + "_bridge_state"
        self.volume = config["volumes"]["bridge_state"]["name"]
        self.tag = command("docker", "compose", "config", "--images").decode()
        user = self.service["user"]
        require(
            self.tag == self.project + "-bridge" and re.fullmatch("[1-9][0-9]{0,9}:65532", user),
            "Нужны штатный образ Compose и положительный числовой AMI_UID.",
        )
        uid = int(user.split(":")[0])
        require(
            uid < 4294967295 and self.volume in (self.old_volume, f"{self.old_volume}_u{uid}"),
            "Неожиданный владелец тома адреса.",
        )
        self.container = service_id(include_stopped=recover)
        current = inspect_one("container", self.container)
        self.image = current["Image"]
        running_image = inspect_one("image", self.image)
        self.version = image_version(running_image)
        self.legacy = self.version == LEGACY_VERSION
        self.verify_container(current, self.legacy, self.image)
        self.verify_volume(self.old_volume if self.legacy else self.volume)
        self.verify_service_tag()
        if recover:
            require(self.version == TARGET_VERSION, "Возврат возможен только после обновления через make upgrade.")
            self.source_version, self.rollback_id = upgrade_source(running_image)
        else:
            self.source_version = self.version
            self.rollback_id = self.image
        self.backup = self.project + "-ami-backup:" + self.source_version

        if recover:
            self.profile = self.recovery_profile()
            # общий том мог получить другой, формально корректный адрес после обновления
            require(
                running_image["Config"]["Labels"].get(ADDRESS_LABEL) == address_digest(self.profile),
                "Адрес отличается от исходного. Возврат остановлен.",
            )
        else:
            self.profile = read_profile(self.container, "gigabridge" if self.legacy else "ami")
            if self.legacy:
                previous_route(self.profile, self.port)
            mode = "manual" if self.legacy else self.compaction_mode
            check_listener(self.profile, self.port, self.threshold, mode)

    def recovery_profile(self):
        # при остановленной службе получаем адрес из тома без сети и ключа
        if self.source_version == LEGACY_VERSION:
            self.verify_volume(self.old_volume)
        original = self.backup_profile(self.backup_image())
        if self.source_version == LEGACY_VERSION and self.volume != self.old_volume:
            require(
                self.read_volume_profile(self.image, legacy=False) == original,
                "В томах AMI и v0.0.1 разные адреса. Возврат остановлен.",
            )
        return original

    def verify_container(self, current, legacy, image):
        labels = current["Config"]["Labels"]
        directory = Path(labels["com.docker.compose.project.working_dir"])
        require(
            directory.resolve() == ROOT
            and labels["com.docker.compose.project"] == self.project
            and labels["com.docker.compose.service"] == "bridge",
            "Контейнер принадлежит другой установке.",
        )
        require(
            current["Image"] == image
            and current["Config"]["Entrypoint"] == (OLD_PROGRAM if legacy else ["ami"]),
            "ID или точка входа контейнера отличаются от проверенного образа.",
        )
        expected_ports = {f"{self.port}/tcp": [{"HostIp": "127.0.0.1", "HostPort": str(self.port)}]}
        require(
            current["HostConfig"]["PortBindings"] == expected_ports,
            "Публикация порта отличается от ожидаемой.",
        )
        expected_user = DEFAULT_USER if legacy else self.service["user"]
        require(current["Config"]["User"] == expected_user, "UID контейнера расходится с настройками.")
        if not legacy:
            require(labels.get(VERSION_LABEL) == image_version(inspect_one("image", image)),
                    "Версия контейнера и образа не совпадает.")
        mount = "/var/lib/gigabridge" if legacy else "/var/lib/ami"
        volume = self.old_volume if legacy else self.volume
        require(
            any(m.get("Name") == volume and m["Destination"] == mount for m in current["Mounts"]),
            "У контейнера другой том с приватным адресом.",
        )

    def verify_volume(self, name):
        volume = inspect_one("volume", name)
        labels = volume["Labels"] or {}
        require(
            volume["Name"] == name
            and volume["Driver"] == "local"
            and not volume.get("Options")
            and labels.get("com.docker.compose.project") == self.project
            and labels.get("com.docker.compose.volume") == "bridge_state",
            "Том не принадлежит этой установке.",
        )

    def verify_files(self):
        require(
            check_files() == self.snapshot, "Настройки изменились во время проверки. Повторите обновление."
        )

    def verify_service_tag(self):
        active = inspect_one("image", self.tag)["Id"]
        require(active == self.image or (self.pending_image and active == self.pending_image),
                "Рабочая метка образа изменилась. Переключение остановлено.")

    def verify_unchanged(self):
        self.verify_files()
        self.verify_service_tag()
        require(
            service_id(include_stopped=self.recover) == self.container,
            "Контейнер изменился во время проверки. Повторите обновление.",
        )

    def check_backup_tag(self):
        # пустой список означает свободную метку, ошибка получения списка прерывает обновление
        matches = command("docker", "image", "ls", "--quiet", "--no-trunc", self.backup)
        require(not matches or matches.decode() == self.rollback_id,
                "Метка резервного образа уже занята другой сборкой.")

    def backup_image(self):
        backup = inspect_one("image", self.backup)
        require(
            backup["Id"] == self.rollback_id and image_version(backup) == self.source_version,
            "Резервная метка больше не указывает на исходный образ. Возврат остановлен.",
        )
        return backup["Id"]

    def backup_profile(self, image):
        return self.read_volume_profile(image, legacy=self.source_version == LEGACY_VERSION)

    def read_volume_profile(self, image, legacy):
        volume = self.old_volume if legacy else self.volume
        directory = "/var/lib/gigabridge" if legacy else "/var/lib/ami"
        variable = "GIGABRIDGE_PORT" if legacy else "AMI_PORT"
        raw = command(
            *RESTRICTED_RUN,
            "--user",
            DEFAULT_USER if legacy else self.service["user"],
            "--env",
            f"{variable}={self.port}",
            "--mount",
            f"type=volume,source={volume},target={directory},readonly",
            image,
            "config",
            "--default",
        )
        table = parse_profile(raw)
        if legacy:
            previous_route(table, self.port)
        else:
            require_local_route(table, self.port)
        return table

    def prepare_volume(self, candidate):
        if not self.legacy or self.volume == self.old_volume:
            return
        # другой UID не получает доступ к файлу 0600 прежнего владельца
        if not command("docker", "volume", "ls", "--quiet", "--filter", f"name=^{self.volume}$"):
            command(
                "docker",
                "volume",
                "create",
                "--label",
                f"com.docker.compose.project={self.project}",
                "--label",
                "com.docker.compose.volume=bridge_state",
                self.volume,
            )
        self.verify_volume(self.volume)
        route = previous_route(self.profile, self.port)
        command(
            *RESTRICTED_RUN,
            "-i",
            "--user",
            self.service["user"],
            "--mount",
            f"type=volume,source={self.volume},target=/var/lib/ami",
            candidate,
            "import-route",
            data=route,
        )

    def candidate(self):
        print("Сборка и проверка с томом только для чтения…", flush=True)
        # для проверки общего тома сохраняем контрольную сумму, без самого адреса и ключа
        built = command(
            "docker", "build", "--quiet",
            "--label", f"{SOURCE_VERSION_LABEL}={self.source_version}",
            "--label", f"{SOURCE_IMAGE_LABEL}={self.rollback_id}",
            "--label", f"{ADDRESS_LABEL}={address_digest(self.profile)}",
            ".", timeout=1200,
        )
        image = inspect_one("image", built.decode().splitlines()[-1])
        require(
            image_version(image) == TARGET_VERSION
            and upgrade_source(image) == (self.source_version, self.rollback_id)
            and image["Config"]["Labels"].get(ADDRESS_LABEL) == address_digest(self.profile),
            "Неожиданная версия или метки собранного образа.",
        )
        candidate = image["Id"]
        self.verify_unchanged()
        self.prepare_volume(candidate)
        self.verify_files()
        name = "ami-preflight-" + secrets.token_hex(8)
        require("," not in str(self.env_file), "Путь к проекту содержит запятую.")
        identifier = command(
            "docker",
            "run",
            "-d",
            "--pull",
            "never",
            "--name",
            name,
            "--init",
            "--network",
            "none",
            "--read-only",
            "--cap-drop",
            "ALL",
            "--security-opt",
            "no-new-privileges",
            "--user",
            self.service["user"],
            "--tmpfs",
            "/tmp:rw,noexec,nosuid,nodev,size=32m",
            "--mount",
            f"type=bind,source={self.env_file},target=/run/secrets/ami.env,readonly",
            "--mount",
            f"type=volume,source={self.volume},target=/var/lib/ami,readonly",
            "--env",
            f"AMI_PORT={self.port}",
            "--env",
            f"AMI_AUTO_COMPACT_TOKEN_LIMIT={self.threshold}",
            "--env",
            f"AMI_COMPACTION_MODE={self.compaction_mode}",
            candidate,
        ).decode()
        try:
            for _ in range(20):
                if command("docker", "exec", identifier, "ami", "health", optional=True):
                    break
                if not inspect_one("container", identifier)["State"]["Running"]:
                    raise UpdateError(
                        "Кандидат остановлен. Проверьте права .env и тома. Прежний контейнер работает."
                    )
                time.sleep(0.25)
            else:
                raise UpdateError("Кандидат не ответил вовремя. Прежний контейнер работает.")
            require(self.profile == read_profile(identifier, "ami"), "Новая служба изменила приватный адрес.")
        finally:
            command("docker", "rm", "-f", identifier)
        return candidate

    def check_result(self, program, image):
        current = service_id()
        self.verify_container(inspect_one("container", current), program == "gigabridge", image)
        self.verify_files()
        table = read_profile(current, program)
        require(table == self.profile, "Изменился адрес или профиль модели.")
        mode = "manual" if program == "gigabridge" else self.compaction_mode
        check_listener(table, self.port, self.threshold, mode)

    def restore(self, manifest):
        self.verify_files()
        legacy = self.source_version == LEGACY_VERSION
        self.verify_volume(self.old_volume if legacy else self.volume)
        backup = self.backup_image()
        require(
            backup == self.rollback_id and self.backup_profile(backup) == self.profile,
            "Резервный образ или адрес изменился.",
        )
        # после чтения тома повторяем проверку. при автоматическом возврате контейнер уже мог смениться
        if self.recover:
            self.verify_unchanged()
        else:
            self.verify_files()
            self.verify_service_tag()
        self.backup_image()
        command("docker", "tag", backup, self.tag)
        # сборка запрещена, используется только сохраненный локальный образ предыдущей версии
        command(
            "docker",
            "compose",
            "-p",
            self.project,
            "-f",
            "-",
            "up",
            "-d",
            "--no-build",
            "--pull",
            "never",
            "--force-recreate",
            "--wait",
            "--wait-timeout",
            "120",
            "bridge",
            data=manifest,
            timeout=160,
            environment={
                "GIGABRIDGE_PORT": str(self.port),
                "GIGABRIDGE_AUTO_COMPACT_TOKEN_LIMIT": str(self.threshold),
            } if legacy else None,
        )
        self.check_result("gigabridge" if legacy else "ami", backup)

    def source_manifest(self):
        if self.source_version == LEGACY_VERSION:
            return previous_manifest()
        # после migrate-settings описания службы v0.1.0 и этой ветки эквивалентны
        self.verify_files()
        return self.manifest

    def upgrade(self, check_only=False):
        if self.version == TARGET_VERSION:
            print(f"AMI v{TARGET_VERSION} уже работает. Адрес и каталог проверены.")
            return
        manifest = self.source_manifest()
        self.check_backup_tag()
        candidate = self.candidate()
        self.verify_unchanged()
        self.check_backup_tag()
        if check_only:
            print("PASS: прежний адрес сохранён, работающая служба не заменялась.")
            return
        command("docker", "tag", self.image, self.backup)
        require(
            self.backup_image() == self.image and self.backup_profile(self.image) == self.profile,
            "Не подтверждён возврат к прежнему образу и адресу.",
        )
        self.verify_unchanged()
        self.backup_image()
        self.pending_image = candidate
        print("Кандидат готов. Переключение службы bridge…", flush=True)
        try:
            command("docker", "tag", candidate, self.tag)
            command(
                "docker",
                "compose",
                "up",
                "-d",
                "--no-build",
                "--pull",
                "never",
                "--force-recreate",
                "--wait",
                "--wait-timeout",
                "45",
                "bridge",
                timeout=90,
            )
            self.check_result("ami", candidate)
        except (Exception, KeyboardInterrupt):
            try:
                self.restore(manifest)
            except (Exception, KeyboardInterrupt):
                raise UpdateError(
                    "Обновление и автоматический возврат не завершились. Сохраните том и проверьте Docker."
                ) from None
            raise UpdateError(
                f"Обновление не прошло проверку. Восстановлена v{self.source_version}."
            ) from None
        print(f"PASS: AMI v{TARGET_VERSION}, сохранены .env, адрес и каталог модели.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("operation", choices=("check", "upgrade", "rollback", "migrate-settings", "check-settings"))
    args = parser.parse_args()
    try:
        if args.operation == "check-settings":
            fingerprint(ROOT / ".env")
            return 0
        if args.operation == "migrate-settings":
            changed = migrate_settings()
            print("Имена в .env обновлены. Контейнер не перезапускался." if changed else "Настройки уже используют AMI.")
            return 0
        installation = Installation(recover=args.operation == "rollback")
        if args.operation == "rollback":
            installation.verify_unchanged()
            installation.restore(installation.source_manifest())
            print(f"Восстановлена v{installation.source_version}.")
            if installation.source_version == LEGACY_VERSION:
                print("Не экспортируйте контейнер, в архив может попасть ключ.")
        else:
            installation.upgrade(check_only=args.operation == "check")
    except UpdateError as error:
        print(error, file=sys.stderr)
        return 1
    except (OSError, ValueError, KeyError, IndexError, TypeError, http.client.HTTPException):
        if args.operation in ("migrate-settings", "check-settings"):
            print("Проверьте наличие и права .env в каталоге проекта.", file=sys.stderr)
        else:
            print("Проверьте версию, пометки проекта, права и локальный порт. Том не удалён.", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
