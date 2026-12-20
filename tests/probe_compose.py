"""Проверяет собранный AMI в отдельном проекте Compose с локальным TLS-имитатором."""

import argparse
import hashlib
import http.client
import json
import os
from pathlib import Path
import re
import secrets
import shutil
import socket
import ssl
import subprocess
import sys
import tempfile
import time
import tomllib
from urllib.parse import urlsplit

from ami_regression_cases import run_cases
from check_responses import run_tests
from check_container import check_sandbox
from check_load import check_history, check_queues
from check_search import check_search

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))
from tools.package import FILES

PROVIDER = "gigachat-4-708b"


def check(condition, message):
    if not condition:
        raise AssertionError(message)


def random_port():
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        return sock.getsockname()[1]


def local_environment():
    allowed = (
        "PATH",
        "HOME",
        "DOCKER_HOST",
        "DOCKER_CONFIG",
        "DOCKER_CONTEXT",
        "DOCKER_CERT_PATH",
        "DOCKER_TLS_VERIFY",
        "XDG_RUNTIME_DIR",
        "TMPDIR",
    )
    return {key: os.environ[key] for key in allowed if key in os.environ}


class Sandbox:
    def __init__(self, root):
        self.root = root
        self.mock = root / "fixture"
        self.env = local_environment()
        self.env["CODEX_HOME"] = str(root / "test-home")
        self.project = "ami-test-" + secrets.token_hex(6)
        self.port = random_port()
        self.cloud_port = random_port()
        while self.cloud_port == self.port:
            self.cloud_port = random_port()
        self.markers = []
        self.uid = os.getuid() if sys.platform.startswith("linux") else 65532
        check(self.uid > 0, "Запускайте тесты от непривилегированного пользователя")

    def command(self, *args, timeout=60, stdin=None):
        result = subprocess.run(
            args, cwd=self.root, env=self.env, input=stdin, capture_output=True, timeout=timeout, check=False
        )
        if result.returncode:
            # вывод команд может содержать поля запроса или полный URL
            if args[:3] == ("docker", "compose", "up"):
                self.report_startup(result.stderr)
            name = " ".join(map(str, args[:3]))
            raise RuntimeError(f"{name}: exit {result.returncode}")
        return result.stdout

    def report_startup(self, stderr):
        # передаем только распознанные причины и числовое состояние нашего тестового проекта
        reasons = (
            "unhealthy",
            "exited",
            "permission denied",
            "read-only file system",
            "mount",
            "port is already",
            "no matching manifest",
            "failed to resolve",
            "pull access denied",
            "toomanyrequests",
            "denied",
            "failed to solve",
            "failed to create",
            "unsupported",
            "invalid",
            "no space left",
            "not found",
            "sysctl",
            "network",
            "failed to bind",
            "timeout",
            "connection refused",
            "no such file",
        )
        markers = [reason for reason in reasons if reason.encode() in stderr.lower()]
        print("Compose startup:", markers or ["unclassified"], flush=True)
        options = dict(cwd=self.root, env=self.env, capture_output=True, timeout=15)
        try:
            result = subprocess.run(
                ["docker", "ps", "-aq", "--filter", "label=com.docker.compose.project=" + self.project],
                **options,
            )
            for identifier in result.stdout.decode().splitlines():
                if not re.fullmatch(r"[a-f0-9]{12,64}", identifier):
                    continue
                (item,) = json.loads(subprocess.run(["docker", "inspect", identifier], **options).stdout)
                service = item["Config"]["Labels"]["com.docker.compose.service"]
                if service not in ("bridge", "client", "cloud"):
                    continue
                if service == "bridge":
                    self.report_state_permissions(identifier, options)
                state = item["State"]
                log = subprocess.run(["docker", "logs", "--tail", "20", identifier], **options)
                output = log.stdout + log.stderr
                flags = (
                    b"PermissionError",
                    b"FileNotFoundError",
                    b"ModuleNotFoundError",
                    b"ImportError",
                    b"Traceback",
                    b"AMI:",
                    b"[port]",
                    b"[user]",
                    b"[address]",
                    b"[settings]",
                    b"[credential]",
                    b"[catalog]",
                    b"[server]",
                    b"[permission]",
                    b"[missing]",
                    b"[format]",
                    b"[io]",
                    b"[failure]",
                    b"UnauthorizedAccessException",
                    b"not found",
                    b"denied",
                    b"No such file",
                    b"failed",
                    b"invalid",
                    b"unhandled",
                    b"read-only",
                    b"Unicode",
                )
                hints = [word.decode() for word in flags if word.lower() in output.lower()]
                print(
                    service,
                    "active",
                    bool(state["Running"]),
                    "exit",
                    int(state["ExitCode"]),
                    "oom",
                    bool(state["OOMKilled"]),
                    "health failures",
                    int(state.get("Health", {}).get("FailingStreak", 0)),
                    "hints",
                    hints,
                    flush=True,
                )
        except (KeyError, TypeError, ValueError, OSError, subprocess.SubprocessError):
            print("Не удалось получить состояние тестовых контейнеров.", flush=True)

    def report_state_permissions(self, identifier, options):
        # читаем только владельца и режим тома тестового проекта
        result = subprocess.run(["docker", "compose", "images", "-q", "cloud"], **options)
        fixture = result.stdout.decode().strip()
        if not re.fullmatch(r"(?:sha256:)?[a-f0-9]{12,64}", fixture):
            return
        query = "import os; s=os.stat('/var/lib/ami'); print(s.st_uid, s.st_gid, oct(s.st_mode & 0o777))"
        result = subprocess.run(
            [
                "docker",
                "run",
                "--rm",
                "--pull",
                "never",
                "--network",
                "none",
                "--user",
                f"{self.uid}:65532",
                "--cap-drop",
                "ALL",
                "--read-only",
                "--volumes-from",
                identifier + ":ro",
                fixture,
                "python3",
                "-Bc",
                query,
            ],
            **options,
        )
        mode = result.stdout.decode().strip()
        if re.fullmatch(r"[0-9]+ [0-9]+ 0o[0-7]{1,3}", mode):
            print("Test volume uid gid mode:", mode, flush=True)

    def compose(self, *args, timeout=120):
        return self.command("docker", "compose", *args, timeout=timeout)

    def ami(self, *args):
        return self.compose("exec", "-T", "bridge", "ami", *args)

    def prepare(self):
        self.mock.mkdir()
        for name in (
            "compose.yaml",
            "Dockerfile",
            ".dockerignore",
            ".env.example",
            "AgentModelIntegrator.csproj",
            "appsettings.json",
            "tools/connect_codex.py",
            "Makefile",
            "tests/Ami.Tests.csproj",
            *(path for path in FILES if path.endswith(".cs")),
        ):
            target = self.root / name
            target.parent.mkdir(exist_ok=True)
            shutil.copyfile(ROOT / name, target)
        for name in ("fixture_cloud.py", "fixture_search.py", "ami_regression_cases.py"):
            shutil.copyfile(ROOT / "tests" / name, self.mock / name)

        self.command(
            "openssl",
            "req",
            "-x509",
            "-newkey",
            "rsa:2048",
            "-days",
            "1",
            "-nodes",
            "-keyout",
            "fixture/test.key",
            "-out",
            "fixture/test.crt",
            "-subj",
            "/CN=foundation-models.api.cloud.ru",
            "-addext",
            "subjectAltName=DNS:foundation-models.api.cloud.ru,DNS:mcp.exa.ai,IP:127.0.0.1",
        )
        self.mock.joinpath("test.crt").chmod(0o644)
        self.tls = ssl.create_default_context(cafile=str(self.mock / "test.crt"))

        # для приложения это тот же адрес HTTPS, имя существует только во внутренней сети
        self.env["FIXTURE_UID"] = str(os.getuid())
        self.env["FIXTURE_PORT"] = str(self.cloud_port)
        shutil.copyfile(ROOT / "tests/compose.test.yaml", self.root / "compose.override.yaml")
        shutil.copyfile(ROOT / "tests/local_forwarder.py", self.root / "local_forwarder.py")
        settings = json.loads((self.root / "appsettings.json").read_bytes())
        self.settings = settings
        self.save_settings()
        self.new_key()

    def save_settings(self):
        destination = self.root / "test-settings.json"
        destination.write_text(json.dumps(self.settings))
        destination.chmod(0o644)

    def new_key(self, limit=258000, mode=None):
        marker = "test-" + secrets.token_hex(24)
        self.markers.append(marker.encode())
        expected = hashlib.sha256(("Bearer " + marker).encode()).hexdigest()
        (self.mock / "expected.sha256").write_text(expected)
        configuration = self.root / ".env"
        configuration.write_text(
            f"CLOUD_RU_API_KEY={marker}\nCOMPOSE_PROJECT_NAME={self.project}\n"
            f"AMI_PORT={self.port}\nAMI_AUTO_COMPACT_TOKEN_LIMIT={limit}\nAMI_UID={self.uid}\n"
            + (f"AMI_COMPACTION_MODE={mode}\n" if mode is not None else "")
        )
        configuration.chmod(0o600)

    def stats(self):
        conn = http.client.HTTPSConnection("127.0.0.1", self.cloud_port, timeout=5, context=self.tls)
        try:
            conn.request("GET", "/stats")
            response = conn.getresponse()
            check(response.status == 200, "Сбой счётчика имитатора")
            return json.loads(response.read())
        finally:
            conn.close()

    def profile(self):
        doc = tomllib.loads(self.ami("config", "--default").decode())
        provider = doc["model_providers"][PROVIDER]
        base = provider["base_url"]
        check(re.fullmatch(rf"http://127\.0\.0\.1:{self.port}/ami-[a-f0-9]{{48}}/v1", base), "Неверный адрес")
        check(provider["model_catalog_url"] == base + "/models", "Неверный каталог")
        check("experimental_bearer_token" not in provider, "Маркер CLI в Desktop")
        return base

    def start(self):
        self.compose("up", "-d", "--build", "--wait", timeout=600)
        before = time.monotonic()
        while True:
            try:
                self.stats()
                break
            except (OSError, http.client.HTTPException):
                if time.monotonic() - before > 10:
                    raise
                time.sleep(0.1)
        self.ami("health")
        self.base = self.profile()
        self.check_startup_failures()

    def check_startup_failures(self):
        image = self.compose("images", "-q", "bridge").decode().strip()
        test_file = str(self.root / ".env") + ":/run/secrets/ami.env:ro"
        cases = (
            (0, [], b"[user]"),
            (self.uid, [], b"[credential]"),
            (self.uid, ["--env", "AMI_PORT=0"], b"[port]"),
            (self.uid, ["--env", "AMI_AUTO_COMPACT_TOKEN_LIMIT=bad"], b"[settings]"),
            (self.uid, ["--env", "AMI_COMPACTION_MODE=unknown"], b"[settings]"),
            # одноразовый ключ доступен, том с адресом отсутствует, корень только для чтения
            (self.uid, ["--volume", test_file], b"[address]"),
        )
        for uid, options, stage in cases:
            result = subprocess.run(
                [
                    "docker",
                    "run",
                    "--rm",
                    "--pull",
                    "never",
                    "--network",
                    "none",
                    "--read-only",
                    "--user",
                    f"{uid}:65532",
                    "--cap-drop",
                    "ALL",
                    *options,
                    image,
                    "serve",
                ],
                cwd=self.root,
                env=self.env,
                capture_output=True,
                timeout=15,
            )
            check(result.returncode == 1 and stage in result.stderr, f"Не проверен отказ {stage!r}")
            private = [
                *self.markers,
                self.base.encode(),
                str(self.root).encode(),
                b"/run/secrets/",
                b"/var/lib/",
            ]
            check(not any(item in result.stdout + result.stderr for item in private), "Диагностика запуска")
        print("PASS: отказ при UID 0 и безопасная диагностика запуска")

    def add_routes(self):
        for name in ("fixture-a", "fixture-b"):
            route = dict(
                self.settings["Routes"][0],
                Alias=name,
                DisplayName=name,
                ProviderModel=name,
                ParallelRequests=2,
                QueueLength=2,
            )
            self.settings["Routes"].append(route)
        self.settings["ActiveRequests"] = 3
        self.settings["RequestTimeoutSeconds"] = 3
        self.save_settings()
        self.recreate()

    def recreate(self):
        self.compose("up", "-d", "--no-deps", "--force-recreate", "--wait", "bridge")
        check(self.profile() == self.base, "Адрес изменился при пересоздании")

    def cleanup(self):
        self.compose("down", "--volumes", "--rmi", "local", "--timeout", "3")


def check_client(sandbox):
    home = Path(sandbox.env["CODEX_HOME"])
    profiles = (("desktop", "config.toml"), ("cli", "ami.config.toml"),
                ("cli-mcp", "ami-mcp.config.toml"), ("cli-native", "ami-native.config.toml"))
    for mode, name in profiles:
        path = home / name
        args = (sys.executable, "tools/connect_codex.py", mode)
        output = sandbox.command(*args)
        original = path.read_bytes()
        output += sandbox.command(*args)
        check(sandbox.base.encode() not in output, "Адрес в открытом выводе")
        check(path.read_bytes() == original and path.stat().st_mode & 0o077 == 0, "Повторная установка")
        stored = tomllib.loads(original.decode())
        check(stored["model"] == "giga4-708b" and stored["model_reasoning_effort"] == "none", "Модель")
        table = stored["model_providers"][PROVIDER]
        check(table["base_url"] == sandbox.base, "Адрес в профиле")
        check(("experimental_bearer_token" in table) == mode.startswith("cli"), "Маркер CLI")
        if mode in ("cli-mcp", "cli-native"):
            native = mode == "cli-native"
            mcp = stored["mcp_servers"]["ami_search"]
            check(mcp["url"] == sandbox.base + "/mcp" and mcp["enabled"] is not native, "Выбор MCP")
            check(stored["web_search"] == ("live" if native else "disabled"), "Выбор штатного поиска")
            if native:
                check(stored["features"]["standalone_web_search"] and table["supports_standalone_web_search"],
                      "Подключение штатного поиска")
            else:
                check(mcp["tools"]["web_search"]["approval_mode"] == "prompt", "Разрешение на поиск")
        else:
            check("web_search" not in stored and "mcp_servers" not in stored, "Профиль без поиска")
    # у изолированного Desktop свой пустой каталог, обычные профили остаются на месте
    for mode in ("desktop-mcp", "desktop-native"):
        profile = sandbox.root / mode
        profile.mkdir(mode=0o700)
        saved_home = sandbox.env["CODEX_HOME"]
        sandbox.env["CODEX_HOME"] = str(profile)
        try:
            output = sandbox.command("make", "--silent", mode)
            settings = profile / "config.toml"
            content = settings.read_bytes()
            output += sandbox.command("make", "--silent", mode)
            check(sandbox.base.encode() not in output, "Адрес Desktop в открытом выводе")
            check(content == settings.read_bytes() and settings.stat().st_mode & 0o777 == 0o600,
                  "Повтор установки изолированного профиля")
            config = tomllib.loads(content.decode())
            server = config["model_providers"][PROVIDER]
            check(server["base_url"] == sandbox.base and "experimental_bearer_token" not in server,
                  "Изолированный профиль Desktop")
            check(config["mcp_servers"]["ami_search"]["enabled"] == (mode == "desktop-mcp"), "Режим Desktop")
        finally:
            sandbox.env["CODEX_HOME"] = saved_home
    check("разрешения на поиск нет" in sandbox.ami("search-status").decode(), "Автоматическое разрешение")
    print("PASS: повторное подключение Desktop, CLI и четырёх профилей поиска без выдачи разрешения")


def check_smoke(sandbox):
    for mode, calls in (([], 1), (["--tools"], 3), (["--search"], 3)):
        before = sandbox.stats()["requests"]
        message = sandbox.ami("smoke", *mode)
        check(b"PASS" in message and sandbox.stats()["requests"] == before + calls, "Сбой smoke")
    print("PASS: текст, вызов функции, поиск и возврат результата")


def verify_limit(sandbox, expected):
    target = urlsplit(sandbox.base)
    conn = http.client.HTTPConnection("127.0.0.1", target.port, timeout=8)
    try:
        conn.request("GET", target.path + "/models?client_version=test")
        response = conn.getresponse()
        check(response.status == 200, "Каталог недоступен")
        models = json.loads(response.read())["models"]
        check(models and all(row["context_window"] == 1000000 and row["effective_context_window_percent"] == 95
                             for row in models), "Размер окна")
        if expected is None:
            check(all("auto_compact_token_limit" not in row for row in models), "Порог выбирает клиент")
        else:
            check(all(row["auto_compact_token_limit"] == expected for row in models), "Порог сводки")
    finally:
        conn.close()


def run(sandbox, codex, app_binary):
    sandbox.start()
    print("PASS: чистая установка с локальным TLS-имитатором")
    check_client(sandbox)
    check_smoke(sandbox)
    check_search(sandbox)
    check_history(sandbox.base)
    scenarios = run_tests(sandbox.base, sandbox.stats)
    regressions = run_cases(sandbox.base, lambda: sandbox.stats()["requests"])
    print(f"PASS: Responses {len(scenarios)}, дополнительные сценарии {len(regressions)}")
    check_sandbox(sandbox)
    sandbox.new_key(limit=200000, mode="auto")
    sandbox.recreate()
    verify_limit(sandbox, None)
    if codex:
        from probe_codex import auto_compaction, program

        server = program(app_binary or codex)
        cli_server = os.path.samefile(program(codex), server)
        auto = auto_compaction(server, sandbox.base, sandbox.stats, cli_server=cli_server)
        print("PASS: auto", auto)
    sandbox.new_key(limit=200000, mode="manual")
    sandbox.recreate()
    verify_limit(sandbox, 200000)
    check_smoke(sandbox)
    check_sandbox(sandbox, layers=True)
    sandbox.new_key()
    sandbox.add_routes()
    verify_limit(sandbox, 258000)
    check_queues(sandbox.base, sandbox.stats)
    if codex:
        from probe_codex import run_codex, run_subagents

        result = run_codex(sandbox.base, sandbox.stats, codex, app_binary)
        print("PASS: Codex", json.dumps(result, ensure_ascii=False))
        routes = run_subagents(sandbox.base, sandbox.stats, server, cli_server=cli_server)
        print("PASS: субагенты", json.dumps(routes))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--codex")
    parser.add_argument("--app-server")
    args = parser.parse_args()
    os.umask(0o077)
    with tempfile.TemporaryDirectory(prefix="AMI checks ") as name:
        sandbox = Sandbox(Path(name).resolve())
        sandbox.prepare()
        try:
            run(sandbox, args.codex, args.app_server)
        finally:
            sandbox.cleanup()


if __name__ == "__main__":
    main()
