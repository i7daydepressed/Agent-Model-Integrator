"""Изолированная проверка подключения без Docker и пользовательских профилей."""

import os
from pathlib import Path
import stat
import subprocess
import sys
import tempfile
import tomllib
import unittest


SCRIPT = Path(__file__).resolve().parents[1] / "tools" / "connect_codex.py"
PROVIDER = "gigachat-4-708b"
BASE = "http://127.0.0.1:4080/ami-" + "a" * 48 + "/v1"
DEFAULT = f'''model_provider = "{PROVIDER}"
model = "giga4-708b"
model_reasoning_effort = "none"

'''
BLOCK = f'''[model_providers.{PROVIDER}]
name = "GigaChat 4 708B"
base_url = "{BASE}"
model_catalog_url = "{BASE}/models"
wire_api = "responses"
'''
MARKER = 'experimental_bearer_token = "ami-loopback"\n'
COMMAND = "compose exec -T bridge ami "
# в PATH тестового процесса будет только каталог с этой заглушкой
DOCKER = r"""#!/bin/sh
printf '%s\n' "$*" >> "$CALLS"
printf 'leak-value\n' >&2
case "$*" in
    "compose exec -T bridge ami health")
        printf 'leak-value\n'
        if [ "$FAIL" = health ]; then exit 1; fi ;;
    "compose exec -T bridge ami config"*)
        if [ "$FAIL" = config ]; then exit 1; fi
        if [ "$RACE" ]; then printf '%s' "$RACE" > "$CODEX_HOME/config.toml"; fi
        printf '%s' "$SETTINGS" ;;
    *) exit 2 ;;
esac
"""


class ConnectTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory(prefix="ami setup ")
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name).resolve()
        self.home = self.root / "custom codex"
        self.main = self.home / "config.toml"
        self.cli = self.home / "ami.config.toml"
        self.calls = self.root / "calls"
        docker = self.root / "docker"
        docker.write_text(DOCKER, encoding="utf-8")
        docker.chmod(0o700)

    def invoke(self, mode, settings="", code=0, **overrides):
        self.calls.unlink(missing_ok=True)
        env = dict(
            HOME=str(self.root),
            CODEX_HOME=str(self.home),
            PATH=str(self.root),
            SETTINGS=settings,
            CALLS=str(self.calls),
        )
        env.update(overrides)
        result = subprocess.run(
            [sys.executable, "-IB", str(SCRIPT), mode],
            cwd=self.root,
            env=env,
            capture_output=True,
            text=True,
            timeout=10,
        )
        output = result.stdout + result.stderr
        for text in ("leak-value", "/giga-", "/ami-", "ami-loopback", "Traceback"):
            self.assertNotIn(text, output)
        self.assertEqual(result.returncode, code, output)
        self.assertFalse(list(self.home.glob(".ami-*")))
        return self.calls.read_text().splitlines() if self.calls.exists() else []

    def test_new_desktop_and_repeat(self):
        calls = self.invoke("desktop", DEFAULT + BLOCK + "# leak-value\n")
        self.assertEqual(calls, [COMMAND + "health", COMMAND + "config --default"])
        self.assertEqual(self.main.read_text(), DEFAULT + BLOCK)
        self.main.chmod(0o644)
        calls = self.invoke("desktop", BLOCK)
        self.assertEqual(calls, [COMMAND + "health", COMMAND + "config"])
        self.assertEqual(self.main.read_text(), DEFAULT + BLOCK)
        self.assertEqual(stat.S_IMODE(self.main.stat().st_mode), 0o600)
        self.assertFalse(list(self.home.glob("*.before-ami.*")))

    def test_empty_desktop_and_fallback_home(self):
        self.home.mkdir()
        self.main.touch()
        self.invoke("desktop", DEFAULT + BLOCK)
        self.assertEqual(self.main.read_text(), DEFAULT + BLOCK)
        self.invoke("desktop", DEFAULT + BLOCK, CODEX_HOME="")
        self.assertEqual((self.root / ".codex/config.toml").read_text(), DEFAULT + BLOCK)

    def test_preserve_custom_desktop_backup_and_old_routes(self):
        self.home.mkdir()
        initial = b'model_provider = "openai"\r\n# keep\r\n[features]\r\napps = false'
        for length in (32, 48):
            with self.subTest(length=length):
                self.main.write_bytes(initial)
                self.main.chmod(0o644)
                base = "http://127.0.0.1:4078/giga-" + "b" * length + "/v1"
                block = BLOCK.replace(BASE, base)
                self.invoke("desktop", block)
                self.assertTrue(self.main.read_bytes().startswith(initial))
                parsed = tomllib.loads(self.main.read_text())
                self.assertEqual(parsed["model_provider"], "openai")
                self.assertEqual(parsed["model_providers"][PROVIDER]["base_url"], base)
                self.assertEqual(stat.S_IMODE(self.main.stat().st_mode), 0o600)
                (backup,) = self.home.glob("config.toml.before-ami.*")
                self.assertEqual(backup.read_bytes(), initial)
                self.assertEqual(stat.S_IMODE(backup.stat().st_mode), 0o600)
                backup.unlink()

    def test_semantic_match_preserves_format_and_other_settings(self):
        self.home.mkdir()
        original = (
            'model = "other"\n'
            + BLOCK.replace(" = ", "=").replace('"', "'")
            + "# keep\n[features]\napps = false\n"
        )
        self.main.write_text(original)
        self.invoke("desktop", BLOCK)
        self.assertEqual(self.main.read_text(), original)
        self.assertFalse(list(self.home.glob("*.before-ami.*")))

    def test_provider_name_in_comment_or_string_is_not_a_table(self):
        self.home.mkdir()
        original = "# gigachat-4-708b\nnote = '''\n" + BLOCK + "'''\n"
        self.main.write_text(original)
        self.invoke("desktop", BLOCK)
        result = tomllib.loads(self.main.read_text())
        self.assertEqual(result["model_providers"][PROVIDER]["base_url"], BASE)
        self.assertTrue(self.main.read_text().startswith(original))

    def test_cli_does_not_touch_desktop_or_old_profile(self):
        self.home.mkdir()
        self.main.write_text('model = "other"\n')
        old = self.home / "gigabridge.config.toml"
        old.write_text("old-profile")
        for _ in range(2):
            calls = self.invoke("cli", DEFAULT + BLOCK + MARKER)
            self.assertEqual(calls, [COMMAND + "health", COMMAND + "config --cli"])
            self.assertEqual(self.cli.read_text(), DEFAULT + BLOCK + MARKER)
            self.assertEqual(stat.S_IMODE(self.cli.stat().st_mode), 0o600)
            self.assertEqual(self.main.read_text(), 'model = "other"\n')
            self.assertEqual(old.read_text(), "old-profile")
        self.assertFalse(list(self.home.glob("*.before-ami.*")))

    def test_existing_cli_conflict(self):
        self.home.mkdir()
        for original in (DEFAULT + BLOCK, "user = true", DEFAULT.replace("none", "medium") + BLOCK + MARKER):
            self.cli.write_text(original)
            self.invoke("cli", DEFAULT + BLOCK + MARKER, code=1)
            self.assertEqual(self.cli.read_text(), original)
            self.assertFalse(self.main.exists())

    def test_desktop_conflicts_do_not_change_contents_or_mode(self):
        self.home.mkdir()
        for original in (
            BLOCK + MARKER,
            BLOCK.replace("/models", "/other"),
            BLOCK.replace(":4080", ":4081"),
            "model_providers = {}",
            "broken = leak-value",
            BLOCK + BLOCK,
        ):
            with self.subTest(original=original[:20]):
                self.main.write_text(original)
                self.main.chmod(0o644)
                self.invoke("desktop", BLOCK, code=1)
                self.assertEqual(self.main.read_text(), original)
                self.assertEqual(stat.S_IMODE(self.main.stat().st_mode), 0o644)
                self.assertFalse(list(self.home.glob("*.before-ami.*")))

    def test_reject_untrusted_settings_before_creating_home(self):
        bad_blocks = (
            BLOCK.replace("127.0.0.1", "example.com"),
            BLOCK.replace(":4080", ":65536"),
            BLOCK.replace("a" * 48, "a" * 32),
            BLOCK.replace("/models", "/elsewhere"),
            BLOCK.replace("responses", "chat"),
            BLOCK + MARKER,
            BLOCK + 'env_key = "leak-value"',
            "bad = leak-value",
        )
        for block in bad_blocks:
            self.invoke("desktop", DEFAULT + block, code=1)
            self.assertFalse(self.home.exists())
        self.invoke("cli", DEFAULT + BLOCK, code=1)
        self.assertFalse(self.home.exists())

    def test_reject_links_and_non_regular_targets(self):
        self.home.mkdir()
        other = self.root / "other"
        other.write_text("user = true")
        self.main.symlink_to(other)
        self.assertFalse(self.invoke("desktop", BLOCK, code=1))
        self.main.unlink()
        os.link(other, self.main)
        self.assertFalse(self.invoke("desktop", BLOCK, code=1))
        self.main.unlink()
        self.main.mkdir()
        self.assertFalse(self.invoke("desktop", BLOCK, code=1))
        self.assertEqual(other.read_text(), "user = true")

    def test_concurrent_change_is_preserved(self):
        self.home.mkdir()
        for original in (None, "user = true", BLOCK):
            if original is not None:
                self.main.write_text(original)
                self.main.chmod(0o644)
            self.invoke(
                "desktop", DEFAULT + BLOCK if original is None else BLOCK, code=1, RACE="changed = true"
            )
            self.assertEqual(self.main.read_text(), "changed = true")
            self.assertFalse(list(self.home.glob("config.toml.before-ami.*")))
            if original is not None:
                self.assertEqual(stat.S_IMODE(self.main.stat().st_mode), 0o644)

    def test_bad_arguments_and_compose_failures(self):
        self.assertFalse(self.invoke("leak-value", code=2))
        self.assertFalse(self.invoke("desktop", code=1, CODEX_HOME="relative"))
        self.assertEqual(self.invoke("desktop", code=1, FAIL="health"), [COMMAND + "health"])
        self.invoke("desktop", code=1, FAIL="config")
        self.invoke("desktop", code=1, PATH=str(self.root / "missing"))
        self.assertFalse(self.home.exists())


if __name__ == "__main__":
    unittest.main()
