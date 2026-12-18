#!/usr/bin/env python3
"""Container entrypoint and local commands. No Docker socket or host Codex files."""
import argparse
import http.client
import json
import os
from pathlib import Path
import secrets
import signal
import subprocess
import sys

from gigabridge import ALIAS, HOST, ROOT, listening, private_prefix, ready

STATE = Path("/var/lib/gigabridge")
KEY_PATH = Path("/run/secrets/cloud_ru_api_key")
PROVIDER = "gigachat-4-708b"


def public_port():
    try:
        port = int(os.getenv("GIGABRIDGE_PORT", "4080"))
    except ValueError:
        port = 0
    if not 1024 <= port <= 65535:
        raise ValueError("GIGABRIDGE_PORT must be between 1024 and 65535")
    return port


def cloud_key(path):
    try:
        value = path.read_text(encoding="utf-8").strip()
    except (OSError, UnicodeError):
        raise ValueError("Cannot read the Cloud.ru secret. Check CLOUD_RU_API_KEY in .env") from None
    if not value or not value.isascii() or not value.isprintable() or " " in value:
        raise ValueError("Set CLOUD_RU_API_KEY to a single non-empty key in .env")
    return value


def codex_config(base, *, default=False, cli=False):
    # Keep the CLI-only marker out of Desktop, even when changing the default.
    if default and cli:
        raise ValueError("Choose a single config mode")
    lines = []
    if default or cli:
        lines.extend([f'model_provider = "{PROVIDER}"', f'model = "{ALIAS}"',
                      'model_reasoning_effort = "none"', ""])
    lines.extend([f"[model_providers.{PROVIDER}]", 'name = "GigaChat 4 708B"',
                  f'base_url = "{base}"', f'model_catalog_url = "{base}/models"',
                  'wire_api = "responses"'])
    if cli:
        lines.append('experimental_bearer_token = "gigabridge-loopback"')
    return "\n".join(lines)


def healthy(port, prefix):
    conn = http.client.HTTPConnection(HOST, port, timeout=3)
    try:
        conn.request("GET", prefix + "/health")
        reply = conn.getresponse()
        return reply.status == 200 and json.loads(reply.read()) == {"ready": True}
    except (OSError, ValueError, http.client.HTTPException):
        return False
    finally:
        conn.close()


def serve(port, prefix):
    def stop(*_):
        raise SystemExit(0)

    signal.signal(signal.SIGTERM, stop)
    signal.signal(signal.SIGINT, stop)
    master = "sk-" + secrets.token_hex(32)
    internal_port = 4001 if port == 4000 else 4000
    env = dict(os.environ, CLOUD_RU_API_KEY=cloud_key(KEY_PATH), LITELLM_MASTER_KEY=master,
               LITELLM_TELEMETRY="False", LITELLM_LOCAL_MODEL_COST_MAP="True",
               GIGABRIDGE_ASSISTANT_TAIL_COMPAT="1",
               PYTHONPATH=str(ROOT / "upstream_audit") + os.pathsep + os.getenv("PYTHONPATH", ""))
    cmd = ["/app/docker-entrypoint.sh", "--config", str(ROOT / "litellm.yaml"),
           "--host", HOST, "--port", str(internal_port)]
    # Docker publishes only the bridge port on the host's loopback interface.
    with listening(("0.0.0.0", port), prefix, master, sanitize_errors=True) as (backend, worker):
        proc = subprocess.Popen(cmd, env=env, stdin=subprocess.DEVNULL,
                                stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        del env
        try:
            ready(internal_port, master, process=proc)
            backend.set_result(internal_port)
            print("GigaBridge ready. Get the private Codex settings with "
                  "'docker compose exec bridge gigabridge config'.", flush=True)
            while proc.poll() is None and worker.is_alive():
                worker.join(timeout=1)
            raise RuntimeError("GigaBridge or its local LiteLLM adapter stopped")
        finally:
            if proc.poll() is None:
                proc.terminate()
                try:
                    proc.wait(timeout=8)
                except subprocess.TimeoutExpired:
                    proc.kill()
                    proc.wait()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="action", required=True)
    commands.add_parser("serve", help="Run the bridge and its local adapter")
    commands.add_parser("health", help="Check local readiness without inference")
    config = commands.add_parser("config", help="Print private TOML for the provider only")
    mode = config.add_mutually_exclusive_group()
    mode.add_argument("--default", action="store_true", help="Include Desktop default model settings")
    mode.add_argument("--cli", action="store_true", help="Standalone gigabridge.config.toml for CLI")
    probe = commands.add_parser("smoke", help="Send a short synthetic request to Cloud.ru")
    which = probe.add_mutually_exclusive_group()
    which.add_argument("--search", action="store_true")
    which.add_argument("--tools", action="store_true")
    args = parser.parse_args()
    port = public_port()
    if args.action != "serve" and not (STATE / "route").is_file():
        raise RuntimeError("Start the bridge first")
    prefix = private_prefix(STATE)
    base = f"http://{HOST}:{port}{prefix}"
    if args.action == "serve":
        serve(port, prefix)
    elif args.action == "config":
        print(codex_config(base, default=args.default, cli=args.cli))
    elif args.action == "health":
        if not healthy(port, prefix):
            raise SystemExit(1)
        print("GigaBridge and local LiteLLM ready. Cloud.ru credentials not tested.")
    elif args.action == "smoke":
        import smoke
        flags = ["--tools"] if args.tools else ["--search"] if args.search else []
        smoke.main(flags, base=base)


if __name__ == "__main__":
    try:
        main()
    except (RuntimeError, ValueError) as exc:
        sys.exit(str(exc))
    except OSError as exc:
        sys.exit(f"GigaBridge failed locally ({type(exc).__name__}). Check ports and state volume.")
