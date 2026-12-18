"""Build a disposable Compose project. No Cloud.ru key or inference is required."""
import argparse
import http.client
import json
import os
from pathlib import Path
import queue
import secrets
import shutil
import socket
import subprocess
import tempfile
import tomllib
from urllib.parse import urlsplit

ROOT = Path(__file__).resolve().parents[1]
FILES = ("compose.yaml", "Dockerfile", ".dockerignore", ".env.example", "connect-codex.sh", "container_runtime.py",
         "gigabridge.py", "response_usage.py", "smoke.py", "litellm.yaml",
         "upstream_audit/sitecustomize.py", "upstream_audit/stream_shape.py")
PROVIDER = "gigachat-4-708b"


def check(condition, message):
    if not condition:
        raise RuntimeError(message)


def check_setup(folder, env, profile, cli):
    with tempfile.TemporaryDirectory(prefix="synthetic home ") as tmp:
        home = Path(tmp) / "custom codex"
        isolated = dict(env, HOME=tmp, CODEX_HOME=str(home),
                        DOCKER_CONFIG=env.get("DOCKER_CONFIG", str(Path.home() / ".docker")))
        def connect(*flags, expect=0):
            result = subprocess.run(["sh", "connect-codex.sh", *flags], env=isolated, cwd=folder,
                                    capture_output=True, text=True, timeout=20)
            check(result.returncode == expect, "Unexpected Codex setup status")
            check("/giga-" not in result.stdout + result.stderr, "Setup printed a private URL")

        config = home / "config.toml"
        connect()
        connect()
        check(config.read_text() == profile and (config.stat().st_mode & 0o077) == 0,
              "Unexpected new Desktop config or permissions")
        original = b'model_provider = "openai"\n# preserve this comment\n[features]\napps = false'
        config.write_bytes(original)
        config.chmod(0o644)
        connect()
        after = config.read_bytes()
        parsed = tomllib.loads(after.decode())
        backup, = home.glob("config.toml.before-gigabridge.*")
        check(after.startswith(original) and parsed["model_provider"] == "openai"
              and PROVIDER in parsed["model_providers"] and backup.read_bytes() == original
              and backup.stat().st_mode & 0o077 == 0, "Existing configuration not preserved")
        check(config.stat().st_mode & 0o077 == 0, "Private route added to a shared config")
        config.chmod(0o644)
        connect()
        check(config.read_bytes() == after and config.stat().st_mode & 0o077 == 0,
              "Repeated setup duplicated the provider or left the route readable")
        other = after.replace(b"127.0.0.1", b"localhost")
        config.write_bytes(other)
        config.chmod(0o644)
        connect(expect=1)
        check(config.read_bytes() == other and config.stat().st_mode & 0o777 == 0o644,
              "Conflicting config content or permissions changed")
        connect("cli")
        connect("cli")
        check((home / "gigabridge.config.toml").read_text() == cli and config.read_bytes() == other,
              "CLI settings leaked into Desktop")
        print("PASS: new and existing configs, private backup, duplicate and conflict handling")


def check_routes(url, expected_compact_limit):
    def request(path, body=None, **headers):
        conn = http.client.HTTPConnection("127.0.0.1", url.port, timeout=6)
        try:
            if body is None:
                conn.request("GET", path, headers=headers)
            else:
                conn.request("POST", path, json.dumps(body), headers)
            response = conn.getresponse()
            return response.status, response.read()
        finally:
            conn.close()

    path = url.path + "/models"
    for target, headers in [("/v1/models", {}), (path, {"Origin": "https://invalid.example"}),
                            (path, {"Host": "invalid.example"})]:
        check(request(target, **headers)[0] == 404, "An unauthorized route was accepted")
    status, raw = request(path)
    check(status == 200, "Missing published model catalog")
    model, = json.loads(raw)["models"]
    check(model["slug"] == "giga4-708b" and model["supports_search_tool"]
          and model["default_reasoning_level"] == "none", "Wrong model catalog")
    check(model["auto_compact_token_limit"] == expected_compact_limit
          and model["context_window"] * model["effective_context_window_percent"] // 100 == 950_000,
          "Wrong compaction threshold or effective context window")
    # Only send requests destined for local rejection to the production configuration.
    for body, code in [({"model": "unrelated"}, "unsupported_model"),
                       ({"model": "giga4-708b", "tools": [
                           {"type": "function", "name": "fixture", "description": "x" * 262144}]},
                        "inline_tools_limit")]:
        status, raw = request(url.path + "/responses", body)
        check(status == 400 and json.loads(raw)["error"]["code"] == code, "Missing local guard")


def check_codex(binary, profile, *, desktop):
    from probe_codex_search import add_mock_mcp
    with tempfile.TemporaryDirectory() as home:
        root = Path(home)
        cwd = root / "empty"
        cwd.mkdir()
        (root / ("config.toml" if desktop else "gigabridge.config.toml")).write_text(profile)
        add_mock_mcp(root)
        env = {"HOME": home, "CODEX_HOME": home, "TMPDIR": home, "LANG": "en_US.UTF-8",
               "PATH": os.environ["PATH"]}
        args = [] if desktop else ["--profile", "gigabridge"]
        result = subprocess.run([binary, "exec", *args, "--skip-git-repo-check", "--sandbox",
                                 "read-only", "--output-last-message", str(root / "reply"), "17 + 26"],
                                cwd=cwd, env=env, stdin=subprocess.DEVNULL, capture_output=True, timeout=60)
        check(result.returncode == 0 and (root / "reply").read_text().strip() == "43",
              "Isolated Codex did not receive the synthetic answer")
        windows = {row["payload"]["info"].get("model_context_window")
                   for f in root.glob("sessions/**/*.jsonl") for line in f.read_text().splitlines()
                   if (row := json.loads(line)).get("payload", {}).get("type") == "token_count"
                   and row["payload"].get("info")}
        check(950_000 in windows, "Codex did not use the expected context window")
        print(f"PASS: Codex {'Desktop binary' if desktop else 'CLI profile'} → Compose → fixture, 950000")


def check_second_provider(binary, provider):
    """Check the actual Desktop app-server with an existing, different default."""
    from probe_codex_picker import rpc_client
    with tempfile.TemporaryDirectory() as home:
        original = 'model_provider = "openai"\nmodel_reasoning_effort = "medium"\n'
        (Path(home) / "config.toml").write_text(original + provider)
        env = {"HOME": home, "CODEX_HOME": home, "TMPDIR": home,
               "PATH": os.environ["PATH"], "LANG": "en_US.UTF-8"}
        with subprocess.Popen([binary, "app-server", "--listen", "stdio://"], cwd=home, env=env,
                              text=True, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                              stderr=subprocess.DEVNULL) as proc:
            try:
                call = rpc_client(proc, queue.Queue())
                call("experimentalFeature/enablement/set", {"enablement": {"api_key_model_discovery": False}})
                page = call("model/list", {"modelProvider": PROVIDER, "limit": 50})
                model, = [m for m in page["data"] if not m["hidden"]]
                check((model["model"], model["defaultReasoningEffort"]) == ("giga4-708b", "none"),
                      "Incorrect secondary model or effort")
                params = {"cwd": home, "ephemeral": True, "sandbox": "read-only",
                          "modelProvider": PROVIDER, "model": model["model"]}
                inherited = call("thread/start", params)["reasoningEffort"]
                selected = call("thread/start", dict(params, config={"model_reasoning_effort": "none"}))
                check((selected["modelProvider"], selected["model"], selected["reasoningEffort"])
                      == (PROVIDER, "giga4-708b", "none"), "Wrong secondary model at thread start")
                print(f"PASS: Desktop with OpenAI default, implicit effort={inherited}, explicit=none")
            finally:
                proc.terminate()
                try:
                    proc.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    proc.kill()


def run(folder, args):
    for name in FILES:
        (folder / name).parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(ROOT / name, folder / name)
        (folder / name).chmod(0o600)  # A restrictive host umask must not break non-root startup.
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        port = sock.getsockname()[1]
    key = "local-fixture-" + secrets.token_hex(16)
    env = {k: v for k, v in os.environ.items()
           if not k.startswith(("COMPOSE_", "GIGABRIDGE_", "CLOUD_RU_"))}
    project = "gbtest-" + secrets.token_hex(6)
    env["COMPOSE_PROJECT_NAME"] = project  # Also used by connect-codex.sh.
    base = ["docker", "compose", "-p", project]

    def compose(*command, timeout=120):
        result = subprocess.run([*base, *command], cwd=folder, env=env, capture_output=True,
                                text=True, timeout=timeout, stdin=subprocess.DEVNULL)
        if result.returncode:
            raise RuntimeError(f"docker compose {command[0]} failed. " +
                               result.stderr.replace(key, "[redacted]")[-650:])
        return result.stdout

    def bridge(*command):
        return compose("exec", "-T", "bridge", "gigabridge", *command)

    def configure(secret, compact_limit=None):
        settings = f"CLOUD_RU_API_KEY={secret}\nGIGABRIDGE_PORT={port}\n"
        if compact_limit is not None:
            settings += f"GIGABRIDGE_AUTO_COMPACT_TOKEN_LIMIT={compact_limit}\n"
        (folder / ".env").write_text(settings)

    configure(key)
    try:
        check(key not in compose("config"), "Compose printed the key")
        compose("up", "-d", "--wait", "--wait-timeout", "100", timeout=600)
        bridge("health")
        profile = bridge("config", "--default")
        provider = tomllib.loads(profile)["model_providers"][PROVIDER]
        check(key not in profile and "experimental_bearer_token" not in provider, "Unsafe Desktop profile")
        url = urlsplit(provider["base_url"])
        check(url.hostname == "127.0.0.1" and url.port == port, "Incorrect published URL")
        raw = subprocess.check_output(["docker", "inspect", compose("ps", "-q", "bridge").strip()],
                                      env=env, text=True)
        info, = json.loads(raw)
        ports = {f"{port}/tcp": [{"HostIp": "127.0.0.1", "HostPort": str(port)}]}
        check(info["HostConfig"]["PortBindings"] == ports, "Unexpected published port")
        check(key not in raw and info["Config"]["User"] == "65532:65532"
              and all(m["Type"] == "volume" for m in info["Mounts"]), "Unexpected container privileges")
        check_routes(url, 258_000)
        print("PASS: fresh install, private routes, catalog, oversized tool guard", flush=True)
        compose("down")

        # Only the temporary copy gets a loopback Chat Completions endpoint.
        config = folder / "litellm.yaml"
        cloud = "https://foundation-models.api.cloud.ru/v1"
        original = config.read_text()
        check(original.count(cloud) == 1, "Expected one Cloud.ru endpoint")
        config.write_text(original.replace(cloud, "http://127.0.0.1:19763/v1"))
        configure(key + "-rotated", compact_limit=200_000)
        compose("up", "-d", "--build", "--wait", "--wait-timeout", "100", timeout=600)
        check(bridge("config", "--default") == profile, "Lost private route on recreate")
        check_routes(url, 200_000)
        cli = bridge("config", "--cli")
        if os.name == "posix":
            check_setup(folder, env, profile, cli)
        source = (ROOT / "tests/fixture_cloud.py").read_text()
        compose("exec", "-T", "-d", "bridge", "python3", "-c", source)
        compose("exec", "-T", "bridge", "python3", "-c",
                "import socket, time\nfor _ in range(50):\n"
                " try: socket.create_connection(('127.0.0.1',19763),1).close(); break\n"
                " except OSError: time.sleep(.1)\nelse: raise SystemExit(1)")
        check("PASS:" in bridge("smoke"), "No valid streaming response")
        if args.codex:
            check_codex(args.codex, cli, desktop=False)
        if args.desktop:
            check_codex(args.desktop, profile, desktop=True)
            check_second_provider(args.desktop, bridge("config"))
        logs = compose("logs", "--no-color")
        check(key not in logs and url.path not in logs, "Private data in logs")
        print("PASS: restart, key rotation, compaction 258000 → 200000, LiteLLM → synthetic Chat Completions → SSE, logs")
    finally:
        compose("down", "--volumes", "--rmi", "local")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--codex", help="Also exercise a CLI executable with the generated CLI profile")
    parser.add_argument("--desktop", help="Also exercise a Desktop binary with the default config")
    with tempfile.TemporaryDirectory(prefix="GigaBridge test ") as tmp:
        run(Path(tmp), parser.parse_args())
