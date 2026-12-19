"""Проверяет два одноразовых ключа. Экспорт запускается только для контейнера текущего стенда."""

from __future__ import annotations

import gzip
import json
import re
import subprocess
import tarfile
from typing import TYPE_CHECKING
from urllib.parse import urlsplit

if TYPE_CHECKING:
    from probe_compose import Sandbox

CONTROL = b"GigaChat/GigaChat-4-708B-A41"


def require(ok, message):
    if not ok:
        raise AssertionError(message)


def scan_chunks(stream, markers):
    size = 0
    tail = b""
    control = False
    while block := stream.read(1024 * 1024):
        size += len(block)
        combined = tail + block
        require(not any(marker in combined for marker in markers), "Тестовый секрет попал в экспорт")
        control |= CONTROL in combined
        tail = combined[-128:]
    require(size > 0 and control, "В экспорте отсутствует контрольное содержимое образа")
    return size


def scan_layers(stream, markers):
    count = 0
    control = False
    with tarfile.open(mode="r|*", fileobj=stream) as archive:
        for member in archive:
            if not member.isfile():
                continue
            data = archive.extractfile(member).read()
            if data.startswith(b"\x1f\x8b"):
                data = gzip.decompress(data)
            if data.startswith(b"\x28\xb5\x2f\xfd"):
                try:
                    import compression.zstd
                except ImportError as error:
                    raise RuntimeError(
                        "Для этого слоя zstd нужна стандартная библиотека Python 3.14+"
                    ) from error
                data = compression.zstd.decompress(data)
            require(not any(marker in data for marker in markers), "Тестовый секрет попал в образ")
            control |= CONTROL in data
            if data[257:262] == b"ustar":
                count += 1
    require(count and control, "Проверка слоёв не нашла файлы приложения")
    return count


def read_docker_output(sandbox, arguments, scan, markers):
    with subprocess.Popen(
        ["docker", *arguments],
        env=sandbox.env,
        cwd=sandbox.root,
        stdin=subprocess.DEVNULL,
        stdout=subprocess.PIPE,
        stderr=subprocess.DEVNULL,
    ) as command:
        try:
            result = scan(command.stdout, markers)
            while command.stdout.read(65536):
                pass
            require(command.wait(timeout=30) == 0, "Docker завершил проверку с ошибкой")
            return result
        finally:
            if command.poll() is None:
                command.kill()


def check_sandbox(sandbox: Sandbox, *, layers=False):
    identifier = sandbox.compose("ps", "-q", "bridge").decode().strip()
    require(re.fullmatch("[0-9a-f]{12,64}", identifier), "Не определён контейнер проверочного проекта")
    inspect = sandbox.command("docker", "inspect", identifier)
    (container,) = json.loads(inspect)
    configuration = container["Config"]
    labels = configuration["Labels"]
    require(
        labels["com.docker.compose.project"] == sandbox.project
        and labels["com.docker.compose.service"] == "bridge"
        and labels["org.opencontainers.image.version"] == "0.1.5-dev"
        and sandbox.project.startswith("ami-test-"),
        "Экспорт возможен только на стенде",
    )
    (secret,) = [item for item in container["Mounts"] if item["Destination"] == "/run/secrets/ami.env"]
    require(
        secret["Type"] == "bind"
        and not secret["RW"]
        and str(secret["Source"]).endswith(str(sandbox.root / ".env")),
        "Некорректное монтирование .env",
    )
    require(
        all(marker.startswith(b"test-") and len(marker) == 53 for marker in sandbox.markers)
        and sandbox.markers
        and sandbox.markers[-1] in (sandbox.root / ".env").read_bytes(),
        "Нужен одноразовый тестовый ключ",
    )
    host = container["HostConfig"]
    require(
        configuration["User"] == f"{sandbox.uid}:65532"
        and host["ReadonlyRootfs"]
        and "ALL" in host["CapDrop"]
        and any("no-new-privileges" in x for x in host["SecurityOpt"]),
        "Не проверены ограничения пользователя",
    )
    require(
        host["NanoCpus"] == 2000000000 and host["Memory"] == 1536 * 1024 * 1024 and host["PidsLimit"] == 256,
        "Не проверены ресурсные ограничения",
    )

    # проверяется и адрес, доступный только приложению и явной команде config
    route = urlsplit(sandbox.base).path.split("/")[1].encode()
    markers = [
        *sandbox.markers,
        route,
        b"ami-internal-synthetic-diagnostic",
        b"ami-fixture-diagnostic-006",
        b"ami-fixture-argument-006",
        b"ami-fixture-header-006",
    ]
    image = container["Image"]
    snapshots = [
        inspect,
        sandbox.command("docker", "image", "inspect", image),
        sandbox.command("docker", "image", "history", "--no-trunc", image),
        sandbox.compose("config"),
        sandbox.compose("logs", "--no-color", "bridge"),
    ]
    require(not any(value in block for block in snapshots for value in markers), "Обнаружен ключ или адрес")
    require(
        not any(field.startswith("CLOUD_RU_API_KEY=") for field in configuration["Env"]), "Ключ в окружении"
    )
    count = read_docker_output(sandbox, ["export", container["Id"]], scan_chunks, markers)
    details = f"проверено байт {count}"
    if layers:
        total = read_docker_output(sandbox, ["image", "save", image], scan_layers, markers)
        details += f", слоёв {total}"
    print("PASS: тестовые ключи и путь отсутствуют в диагностике и экспорте,", details)
