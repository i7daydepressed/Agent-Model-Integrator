"""Проверяет обновление с v0.1.0 и возврат в отдельном проекте Docker."""

import argparse
import http.client
import io
import json
import os
from pathlib import Path
import re
import secrets
import socket
import subprocess
import sys
import tarfile
import tempfile
import tomllib
from urllib.parse import urlsplit

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))
from tools.package import FILES

BASE = "bfae639fc0081037653d3fc559e8b34c95439899"
BUILD_FILES = {".dockerignore", "compose.yaml", "Dockerfile", "AgentModelIntegrator.csproj",
               "appsettings.json", "tests/Ami.Tests.csproj", "tools/connect_codex.py"}
LABEL = "org.agentmodelintegrator.upgrade-test"
LIMIT = 208000
PROVIDER = "gigachat-4-708b"
PROFILE_FILES = ("config.toml", "ami.config.toml")


def check(ok, reason):
    if not ok:
        raise AssertionError(reason)


def original_files(history):
    # из распакованного архива внутри репозитория Git иначе ищет только файлы этой подпапки
    tree = subprocess.check_output(["git", "-C", str(history), "ls-tree", "-rz", "--full-tree", "--name-only", BASE])
    names = set(tree.decode().split("\0"))
    check(BUILD_FILES <= names, "Нужна история Git с v0.1.0")
    return {name: subprocess.check_output(["git", "-C", str(history), "cat-file", "blob", f"{BASE}:{name}"])
            for name in sorted(names) if name in BUILD_FILES or name.endswith(".cs")}


def current_files():
    names = {*BUILD_FILES, "tools/upgrade.py", *(name for name in FILES if name.endswith(".cs"))}
    return {name: (ROOT / name).read_bytes() for name in sorted(names)}


def install(folder, contents, project):
    for name, data in contents.items():
        path = folder / name
        path.parent.mkdir(parents=True, exist_ok=True)
        if name == "Dockerfile":
            # метка ограничивает очистку образов этого стенда
            data += f'\nLABEL {LABEL}="{project}"\n'.encode()
        path.write_bytes(data)


def fixture_port():
    while True:
        with socket.socket() as sock:
            sock.bind(("127.0.0.1", 0))
            port = sock.getsockname()[1]
        if port != 4078:
            return port


class Trial:
    def __init__(self, folder, mode, uid):
        self.folder = folder
        self.mode = mode
        self.uid = 65532 if uid is None else uid
        self.project = "ami-upgrade-test-" + secrets.token_hex(6)
        self.backup = self.project + "-ami-backup:0.1.0"
        self.legacy_backup = self.project + "-ami-backup:0.0.1"
        self.decoy = self.project + ":same-version"
        self.tag = self.project + "-bridge"
        self.volume = self.project + "_bridge_state" + (f"_u{uid}" if uid is not None else "")
        self.port = fixture_port()
        self.secret = "fixture-" + secrets.token_hex(24)
        self.settings = folder / ".env"
        self.profiles = folder / "fixture-codex"
        allowed = ("PATH", "HOME", "DOCKER_HOST", "DOCKER_CONTEXT", "DOCKER_CONFIG", "XDG_RUNTIME_DIR")
        self.env = {key: os.environ[key] for key in allowed if key in os.environ}
        self.env["CODEX_HOME"] = str(self.profiles)

    def command(self, *args, step, expect=0, timeout=180, data=b''):
        result = subprocess.run(args, cwd=self.folder, env=self.env, input=data,
                                capture_output=True, timeout=timeout)
        if expect is not None and result.returncode != expect:
            known = ("резерв", "метка", "версия", "сборка", "порт", "том", "профиль", "каталог", "контейнер", "права",
                     "не ответил", "остановлен", "состояние Docker", "Compose", "permission denied", "not found")
            diagnostic = (result.stdout + result.stderr).decode(errors="replace").casefold()
            print("Диагностика:", [part for part in known if part.casefold() in diagnostic], flush=True)
            raise AssertionError(f"{step}: ожидался код {expect}, получен {result.returncode}")
        return result.stdout, result.stderr

    def docker(self, *args, step, **kwargs):
        return self.command("docker", *args, step=step, **kwargs)[0].strip()

    def compose(self, *args):
        return self.docker("compose", "-p", self.project, *args, step=f"Compose {args[0]}", timeout=650)

    def safe_diagnostic(self, output):
        check(self.secret.encode() not in output and b"/ami-" not in output, "В диагностике появились данные стенда")

    def update(self, operation, expect=0):
        output, error = self.command(sys.executable, "-B", "tools/upgrade.py", operation,
                                     step=f"Обновление: {operation}", expect=expect, timeout=1400)
        self.safe_diagnostic(output + error)
        return error.decode(errors="replace")

    def check_docker(self):
        host = self.env.get("DOCKER_HOST")
        check(not host or host.startswith("unix://"), "Нужен локальный Docker")
        context = self.docker("context", "show", step="Контекст Docker").decode()
        endpoint = self.docker("context", "inspect", context, "--format", "{{.Endpoints.docker.Host}}",
                               step="Адрес Docker")
        check(endpoint.startswith(b"unix://"), "Нужен локальный Docker")
        check(not self.docker("ps", "-aq", "--filter", f"label=com.docker.compose.project={self.project}",
                              step="Свободный проект"), "Тестовый проект уже существует")

    def state(self):
        cid = self.compose("ps", "--all", "-q", "bridge").decode()
        check(re.fullmatch("[a-f0-9]{12,64}", cid), "Ожидался один контейнер стенда")
        fields = self.docker(
            "container", "inspect", "--format",
            '{{.Id}} {{.Image}} {{.State.Running}} {{.State.StartedAt}} '
            '{{index .Config.Labels "com.docker.compose.project"}} '
            '{{range .Mounts}}{{if eq .Destination "/var/lib/ami"}}{{.Name}}{{end}}{{end}}',
            cid, step="Состояние тестового контейнера",
        ).decode().split()
        check(len(fields) == 6 and fields[-2:] == [self.project, self.volume], "Контейнер или том вне стенда")
        return tuple(fields[:4])

    def profile(self):
        raw = self.compose("exec", "-T", "bridge", "ami", "config", "--default")
        doc = tomllib.loads(raw.decode())
        provider = doc["model_providers"][PROVIDER]
        address = provider["base_url"]
        check(re.fullmatch(rf"http://127\.0\.0\.1:{self.port}/ami-[a-f0-9]{{48}}/v1", address)
              and provider["model_catalog_url"] == address + "/models", "Неверный адрес тестового профиля")
        return raw, address

    def catalog(self, address):
        conn = http.client.HTTPConnection("127.0.0.1", self.port, timeout=6)
        try:
            conn.request("GET", urlsplit(address).path + "/models")
            with conn.getresponse() as response:
                check(response.status == 200, "Каталог недоступен")
                data = json.loads(response.read(256 * 1024))
        finally:
            conn.close()
        model, = data["models"]
        expected = ("auto_compact_token_limit" not in model if self.mode == "auto"
                    else model.get("auto_compact_token_limit") == LIMIT)
        check(expected and model["slug"] == "giga4-708b", "Изменился порог или псевдоним")
        return data

    def check_search_routes(self, address, *, enabled):
        # пустой запрос не может дать разрешение на внешнее обращение
        for suffix in ("/mcp", "/alpha/search"):
            conn = http.client.HTTPConnection("127.0.0.1", self.port, timeout=6)
            try:
                conn.request("POST", urlsplit(address).path + suffix, b"{}", {"Content-Type": "application/json"})
                with conn.getresponse() as response:
                    check(response.status == (200 if enabled else 404), "Неожиданное состояние маршрута поиска")
                    data = response.read(8192)
                    if enabled:
                        answer = json.loads(data)
                        if suffix == "/mcp":
                            check(answer["error"]["code"] == -32600, "Неверный запрос MCP принят")
                        else:
                            check(answer["results"] == [], "Штатный поиск вернул источник без разрешения")
            finally:
                conn.close()

    def profile_bytes(self):
        return tuple((self.profiles / name).read_bytes() for name in PROFILE_FILES)

    def create_profiles(self):
        for mode in ("desktop", "cli"):
            self.command(sys.executable, "-B", "tools/connect_codex.py", mode, step=f"Профиль {mode}")
        return self.profile_bytes()

    def verify(self, saved, profiles, profile, catalog):
        check(self.settings.read_bytes() == saved and self.profile_bytes() == profiles, "Изменились .env или профили")
        check(self.profile() == profile and self.catalog(profile[1]) == catalog, "Изменились адрес или каталог")
        volumes = self.docker("volume", "ls", "-q", "--filter",
                              f"label=com.docker.compose.project={self.project}", step="Тома стенда").decode().splitlines()
        check(volumes == [self.volume], "Изменились тома стенда")

    def fake_backup(self, base_image):
        cid = self.docker("create", "--network", "none", "--label", f"{LABEL}={self.project}", base_image,
                          step="Заготовка другого образа").decode()
        check(re.fullmatch("[a-f0-9]{12,64}", cid), "Неверный ID заготовки")
        try:
            image = self.docker("commit", "--change", f"LABEL {LABEL}.decoy=true", cid, self.decoy,
                                step="Другой образ той же версии").decode()
        finally:
            self.docker("rm", cid, step="Очистка заготовки")
        check(re.fullmatch("sha256:[a-f0-9]{64}", image) and image != base_image, "Подмена должна отличаться по ID")
        label = '{{index .Config.Labels "org.opencontainers.image.version"}}'
        check(all(self.docker("image", "inspect", "--format", label, item, step="Версия образа") == b"0.1.0"
                  for item in (base_image, image)), "Версия подмены отличается")
        return image

    def tag_image(self, source, tag):
        self.docker("tag", source, tag, step="Метка тестового образа")

    def image_id(self, tag):
        return self.docker("image", "inspect", "--format", "{{.Id}}", tag, step="ID тестового образа").decode()

    def automatic_rollback(self):
        failure = """
from tools.upgrade import Installation, UpdateError
service = Installation()
verify = service.check_result
def fail_candidate(program, image):
    verify(program, image)
    if image != service.image:
        print("fixture candidate verified", flush=True)
        raise UpdateError("fixture candidate rejected")
service.check_result = fail_candidate
try:
    service.upgrade()
except UpdateError as error:
    if "Восстановлена v0.1.0" in str(error):
        print("fixture rollback reported")
"""
        output, error = self.command(sys.executable, "-B", "-c", failure, step="Автоматический возврат", timeout=1400)
        self.safe_diagnostic(output + error)
        check(b"fixture candidate verified" in output and b"fixture rollback reported" in output,
              "Сбой кандидата и автоматический возврат не подтверждены")

    def replace_route(self, container, route):
        data = route.encode("ascii")
        archive = io.BytesIO()
        with tarfile.open(fileobj=archive, mode="w") as pack:
            entry = tarfile.TarInfo("route")
            entry.uid, entry.gid, entry.mode, entry.size = self.uid, 65532, 0o600, len(data)
            pack.addfile(entry, io.BytesIO(data))
        self.docker("cp", "-a", "-", f"{container}:/var/lib/ami", data=archive.getvalue(),
                    step="Маршрут в томе стенда")

    def check_rollback_address(self, stopped, address):
        original = urlsplit(address).path.split("/")[1]
        replacement = "ami-" + secrets.token_hex(24)
        check(original != replacement, "Адрес стенда для отрицательной проверки не изменился")
        self.replace_route(stopped[0], replacement)
        try:
            error = self.update("rollback", expect=1).casefold()
            check("адрес" in error and self.state() == stopped, "Подмена адреса не остановила возврат")
        finally:
            self.replace_route(self.state()[0], original)

    def cleanup(self):
        self.docker("compose", "-p", self.project, "down", "--volumes", "--timeout", "3", step="Остановка стенда")
        for tag in (self.backup, self.legacy_backup, self.decoy, self.tag):
            self.docker("image", "rm", tag, step="Очистка метки стенда", expect=None)
        images = self.docker("image", "ls", "-q", "--filter", f"label={LABEL}={self.project}",
                             step="Оставшиеся образы стенда").decode().splitlines()
        for image in sorted(set(images)):
            check(re.fullmatch("[a-f0-9]{12,64}", image), "Неожиданный ID образа стенда")
            self.docker("image", "rm", image, step="Очистка образа стенда")
        selector = f"label=com.docker.compose.project={self.project}"
        for args in (("ps", "-aq"), ("volume", "ls", "-q"), ("network", "ls", "-q")):
            check(not self.docker(*args, "--filter", selector, step="Очистка проекта"), "Остались ресурсы стенда")


def run(folder, original, candidate, mode, uid):
    trial = Trial(folder, mode, uid)
    trial.check_docker()
    install(folder, original, trial.project)
    fragment = (f"# имена прежней версии\nCLOUD_RU_API_KEY={trial.secret}\nGIGABRIDGE_PORT={trial.port}\n"
                f"GIGABRIDGE_AUTO_COMPACT_TOKEN_LIMIT={LIMIT}\nCOMPOSE_PROJECT_NAME={trial.project}\n"
                f"AMI_COMPACTION_MODE={mode}\n")
    if uid is not None:
        fragment += f"AMI_UID={uid}\n"
    trial.settings.write_text(fragment)
    trial.settings.chmod(0o600)
    old_settings = trial.settings.read_bytes()
    try:
        trial.compose("build", "bridge")
        trial.compose("up", "-d", "--wait", "--no-build", "--pull", "never", "bridge")
        initial = trial.state()
        base_image = initial[1]
        profile = trial.profile()
        catalog = trial.catalog(profile[1])
        trial.check_search_routes(profile[1], enabled=False)
        profiles = trial.create_profiles()
        fake = trial.fake_backup(base_image)
        trial.tag_image(fake, trial.legacy_backup)

        for obsolete in original.keys() - candidate.keys():
            (folder / obsolete).unlink()
        install(folder, candidate, trial.project)

        trial.update("migrate-settings")
        saved = old_settings.replace(b"\nGIGABRIDGE_PORT=", b"\nAMI_PORT=", 1).replace(
            b"\nGIGABRIDGE_AUTO_COMPACT_TOKEN_LIMIT=", b"\nAMI_AUTO_COMPACT_TOKEN_LIMIT=", 1)
        trial.verify(saved, profiles, profile, catalog)
        stamp = trial.settings.stat()
        trial.update("migrate-settings")
        again = trial.settings.stat()
        check((stamp.st_ino, stamp.st_mtime_ns) == (again.st_ino, again.st_mtime_ns) and trial.state() == initial,
              "Перенос настроек перезапустил службу или повторно записал .env")

        trial.tag_image(fake, trial.backup)
        for operation in ("check", "upgrade"):
            error = trial.update(operation, expect=1).casefold()
            check("метк" in error or "резерв" in error, "Отказ произошёл не из-за метки резерва")
            check(trial.state() == initial and trial.image_id(trial.backup) == fake, "Отказ изменил работающую службу")
            trial.verify(saved, profiles, profile, catalog)
        trial.docker("image", "rm", trial.backup, step="Освобождение метки резерва")

        trial.update("check")
        check(trial.state() == initial, "Предварительная проверка изменила контейнер")
        trial.automatic_rollback()
        restored = trial.state()
        check(restored[0] != initial[0] and restored[1] == base_image and restored[2] == "true",
              "Автоматический возврат не поднял исходный образ")
        trial.verify(saved, profiles, profile, catalog)

        trial.update("upgrade")
        updated = trial.state()
        check(updated[1] != base_image and updated[2] == "true" and trial.image_id(trial.backup) == base_image,
              "Образ не заменён или отсутствует исходный образ под меткой резерва")
        trial.check_search_routes(profile[1], enabled=True)
        trial.verify(saved, profiles, profile, catalog)
        trial.update("upgrade")
        check(trial.state() == updated, "Повтор обновления изменил работающий контейнер")

        trial.tag_image(fake, trial.backup)
        error = trial.update("rollback", expect=1).casefold()
        check("метк" in error or "резерв" in error, "Возврат остановлен не из-за подмены резерва")
        check(trial.state() == updated and trial.image_id(trial.backup) == fake, "Подмена повлияла на работающую службу")
        trial.verify(saved, profiles, profile, catalog)
        trial.tag_image(base_image, trial.backup)

        trial.compose("stop", "bridge")
        stopped = trial.state()
        check(stopped[:3] == (updated[0], updated[1], "false"), "Ожидался остановленный контейнер кандидата")
        trial.check_rollback_address(stopped, profile[1])
        trial.update("rollback")
        final = trial.state()
        check(final[1:3] == (base_image, "true") and trial.image_id(trial.legacy_backup) == fake,
              "Вернулся другой образ или использована метка v0.0.1")
        trial.check_search_routes(profile[1], enabled=False)
        trial.verify(saved, profiles, profile, catalog)
        print(f"PASS: {mode}, {'стандартный том' if uid is None else 'том с AMI_UID'}, "
              "отказы при подмене резерва и адреса, повтор, автоматический и ручной возврат к исходному ID", flush=True)
    finally:
        trial.cleanup()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--history", type=Path, default=ROOT, help="Каталог с историей Git v0.1.0")
    args = parser.parse_args()
    os.umask(0o077)
    uid = os.getuid()
    check(uid > 0, "Запустите проверку от обычного пользователя")
    original = original_files(args.history.resolve())
    candidate = current_files()
    # на Linux файл секрета 0600 доступен только фактическому владельцу
    manual_uid = uid if sys.platform.startswith("linux") and uid != 65532 else None
    for mode, explicit_uid in (("manual", manual_uid), ("auto", uid)):
        with tempfile.TemporaryDirectory(prefix="AMI v010 upgrade ") as name:
            run(Path(name).resolve(), original, candidate, mode, explicit_uid)


if __name__ == "__main__":
    main()
