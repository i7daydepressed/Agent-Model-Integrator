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
SEARCH_RECIPE = {
    "cli-mcp": 'web_search = "disabled"\n\n' + BLOCK + MARKER + f'''
[mcp_servers.ami_search]
url = "{BASE}/mcp"
enabled = true
required = false
enabled_tools = ["web_search"]
default_tools_approval_mode = "prompt"

[mcp_servers.ami_search.tools.web_search]
approval_mode = "prompt"
''',
    "cli-native": 'web_search = "live"\n\n[features]\nstandalone_web_search = true\n\n'
    + BLOCK + MARKER + f'''supports_standalone_web_search = true

[mcp_servers.ami_search]
url = "{BASE}/mcp"
enabled = false
required = false
''',
}
COMMAND = "compose exec -T bridge ami "
# в PATH тестового процесса будет только каталог с этой заглушкой
DOCKER = r"""#!/bin/sh
printf '%s\n' "$*" >> "$CALLS"
printf 'leak-value\n' >&2
case "$*" in
    "compose exec -T bridge ami health")
        printf 'leak-value\n'
        if [ "$FAIL" = health ]; then exit 1; fi ;;
    "compose exec -T bridge ami search-status")
        if [ "$FAIL" = search ]; then exit 2; fi ;;
    "compose exec -T bridge ami config"*)
        if [ "$FAIL" = config ]; then exit 1; fi
        if [ "$RACE" ]; then printf '%s' "$RACE" > "$CODEX_HOME/${RACE_FILE:-config.toml}"; fi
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

    def test_separate_search_profiles_and_repeat(self):
        self.home.mkdir()
        self.main.write_text('approval_policy = "never"\n')
        self.cli.write_text('model = "other"\n')
        for mode, recipe in SEARCH_RECIPE.items():
            with self.subTest(mode=mode):
                profile = self.home / f"ami-{mode[4:]}.config.toml"
                calls = self.invoke(mode, DEFAULT + BLOCK + MARKER)
                self.assertEqual(calls, [COMMAND + "health", COMMAND + "search-status", COMMAND + "config --cli"])
                self.assertEqual(tomllib.loads(profile.read_text()), tomllib.loads(DEFAULT + recipe))
                self.assertIn("дополняет общие настройки", profile.read_text())
                self.assertEqual(stat.S_IMODE(profile.stat().st_mode), 0o600)
                original = profile.read_text().replace(' = ', '=') + "# формат сохраняется\n"
                profile.write_text(original)
                profile.chmod(0o700)
                self.invoke(mode, DEFAULT + BLOCK + MARKER)
                self.assertEqual(profile.read_text(), original)
                self.assertEqual(stat.S_IMODE(profile.stat().st_mode), 0o600)
        self.assertEqual(self.main.read_text(), 'approval_policy = "never"\n')
        self.assertEqual(self.cli.read_text(), 'model = "other"\n')
        self.assertFalse(list(self.home.glob("*.before-ami.*")))

    def test_old_container_cannot_install_search_profiles(self):
        for mode in SEARCH_RECIPE:
            calls = self.invoke(mode, DEFAULT + BLOCK + MARKER, code=1, FAIL="search")
            self.assertEqual(calls, [COMMAND + "health", COMMAND + "search-status"])
            self.assertFalse(self.home.exists())

    def test_search_profiles_keep_read_only_files(self):
        self.home.mkdir()
        self.main.write_text(DEFAULT + BLOCK)
        for mode in SEARCH_RECIPE:
            self.invoke(mode, DEFAULT + BLOCK + MARKER)
            profile = self.home / f"ami-{mode[4:]}.config.toml"
            for before in (0o400, 0o440):
                profile.chmod(before)
                self.invoke(mode, DEFAULT + BLOCK + MARKER)
                self.assertEqual(stat.S_IMODE(profile.stat().st_mode), 0o400)
        self.assertEqual(self.main.read_text(), DEFAULT + BLOCK)

    def test_search_parent_conflicts(self):
        self.home.mkdir()
        common_settings = (
            '[mcp_servers.ami_search]\ncommand = "leak-value"\n',
            '[mcp_servers.ami_search]\nbearer_token_env_var = "leak-value"\n',
            '[mcp_servers.ami_search]\nhttp_headers = { hint = "leak-value" }\n',
            BLOCK + 'http_headers = { hint = "leak-value" }\n',
            BLOCK + 'env_key = "leak-value"\n',
            'mcp_servers = "leak-value"\n',
        )
        for mode in SEARCH_RECIPE:
            for common in common_settings:
                with self.subTest(mode=mode, common=common):
                    self.main.write_text(common)
                    self.invoke(mode, DEFAULT + BLOCK + MARKER, code=1)
                    self.assertFalse((self.home / f"ami-{mode[4:]}.config.toml").exists())
                    self.assertEqual(self.main.read_text(), common)
            self.main.write_text('[mcp_servers.other]\nenabled = false\n')
            self.invoke(mode, DEFAULT + BLOCK + MARKER)
            profile = self.home / f"ami-{mode[4:]}.config.toml"
            data = profile.read_bytes()
            self.main.write_text(common_settings[0])
            self.invoke(mode, DEFAULT + BLOCK + MARKER, code=1)
            self.assertEqual(profile.read_bytes(), data)

    def test_search_profiles_reject_other_settings_or_weaker_policy(self):
        self.home.mkdir()
        variants = {
            "cli-mcp": (
                ('default_tools_approval_mode = "prompt"', 'default_tools_approval_mode = "approve"'),
                ('\napproval_mode = "prompt"', '\napproval_mode = "approve"'),
                ("required = false", "required = 0"),
                ('["web_search"]', '["web_search", "extra"]'), ("/v1/mcp", "/v1/other"),
                ('web_search = "disabled"', 'web_search = "live"'),
            ),
            "cli-native": (
                ('web_search = "live"', 'web_search = "cached"'),
                ('standalone_web_search = true', 'standalone_web_search = 1'),
                ('supports_standalone_web_search = true', 'supports_standalone_web_search = false'),
                ('enabled = false', 'enabled = true'),
            ),
        }
        for mode, pairs in variants.items():
            profile = self.home / f"ami-{mode[4:]}.config.toml"
            safe = DEFAULT + SEARCH_RECIPE[mode]
            conflicts = [safe.replace(old, new) for old, new in pairs]
            conflicts += ['approval_policy = "never"\n' + safe, 'model = "other"\n']
            for original in conflicts:
                with self.subTest(mode=mode, variant=conflicts.index(original)):
                    profile.write_text(original)
                    profile.chmod(0o644)
                    self.invoke(mode, DEFAULT + BLOCK + MARKER, code=1)
                    self.assertEqual(profile.read_text(), original)
                    self.assertEqual(stat.S_IMODE(profile.stat().st_mode), 0o644)
        self.assertFalse(list(self.home.glob("*.before-ami.*")))

    def test_search_profiles_validate_ami_output_and_preserve_concurrent_write(self):
        for mode in SEARCH_RECIPE:
            for raw in (
                DEFAULT + BLOCK,
                (DEFAULT + BLOCK + MARKER).replace("127.0.0.1", "example.invalid"),
                DEFAULT + BLOCK + MARKER + "supports_standalone_web_search = true\n",
                'web_search = "live"\n' + DEFAULT + BLOCK + MARKER,
            ):
                self.invoke(mode, raw, code=1)
                self.assertFalse(self.home.exists())
        self.home.mkdir()
        for mode in SEARCH_RECIPE:
            profile = self.home / f"ami-{mode[4:]}.config.toml"
            for original in (None, DEFAULT + SEARCH_RECIPE[mode]):
                if original is None:
                    profile.unlink(missing_ok=True)
                else:
                    profile.write_text(original)
                self.invoke(mode, DEFAULT + BLOCK + MARKER, code=1, RACE="changed = true", RACE_FILE=profile.name)
                self.assertEqual(profile.read_text(), "changed = true")
        self.assertFalse(self.main.exists())
        self.assertFalse(list(self.home.glob("*.before-ami.*")))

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

    def test_isolated_desktop_search_writes_only_exact_profile(self):
        self.home.mkdir()
        ordinary = self.root / ".codex"
        ordinary.mkdir()
        existing = ordinary / "config.toml"
        existing.write_text('approval_policy = "never"\n')
        for mode in ("mcp", "native"):
            with self.subTest(mode=mode):
                requested = "desktop-" + mode
                calls = self.invoke(requested, DEFAULT + BLOCK)
                self.assertEqual(calls, [COMMAND + "health", COMMAND + "search-status", COMMAND + "config --default"])
                self.assertEqual(list(self.home.iterdir()), [self.main])
                content = self.main.read_bytes()
                recipe = SEARCH_RECIPE["cli-" + mode].replace(MARKER, "")
                self.assertEqual(tomllib.loads(content.decode()), tomllib.loads(DEFAULT + recipe))
                self.assertEqual(stat.S_IMODE(self.main.stat().st_mode), 0o600)
                before = self.main.stat()
                self.invoke(requested, DEFAULT + BLOCK)
                self.assertEqual(self.main.read_bytes(), content)
                self.assertEqual(self.main.stat().st_ino, before.st_ino)
                self.assertEqual(self.main.stat().st_mtime_ns, before.st_mtime_ns)
                self.main.unlink()
        self.assertEqual(existing.read_text(), 'approval_policy = "never"\n')

    def test_isolated_desktop_search_rejects_default_missing_and_linked_home(self):
        ordinary = self.root / ".codex"
        child = ordinary / "child"
        child.mkdir(parents=True)
        source = self.root / "real-parent"
        (source / "child").mkdir(parents=True)
        alias = self.root / "linked-parent"
        alias.symlink_to(source, target_is_directory=True)
        direct = self.root / "linked-home"
        direct.symlink_to(source / "child", target_is_directory=True)
        for home in ("", "relative", self.home, ordinary, child, direct, alias / "child"):
            with self.subTest(home=home):
                self.assertFalse(self.invoke("desktop-mcp", DEFAULT + BLOCK, code=1, CODEX_HOME=str(home)))
        self.assertFalse(self.home.exists())
        self.assertFalse((source / "child/config.toml").exists())
        self.assertEqual(list(ordinary.iterdir()), [child])
        self.assertFalse(list(child.iterdir()))

    def test_isolated_desktop_search_preserves_foreign_files_and_conflicts(self):
        self.home.mkdir()
        foreign = self.home / "session.json"
        foreign.write_text("private fixture")
        self.assertFalse(self.invoke("desktop-native", DEFAULT + BLOCK, code=1))
        self.assertEqual(foreign.read_text(), "private fixture")
        self.assertFalse(self.main.exists())
        foreign.unlink()
        other = self.root / "other"
        other.write_text(DEFAULT + BLOCK)
        self.main.symlink_to(other)
        self.assertFalse(self.invoke("desktop-native", DEFAULT + BLOCK, code=1))
        self.main.unlink()
        os.link(other, self.main)
        self.assertFalse(self.invoke("desktop-native", DEFAULT + BLOCK, code=1))
        self.main.unlink()
        self.assertEqual(other.read_text(), DEFAULT + BLOCK)
        self.main.write_text(DEFAULT + BLOCK)
        self.main.chmod(0o600)
        self.assertFalse(self.invoke("desktop-native", DEFAULT + BLOCK, code=1))
        self.assertEqual(self.main.read_text(), DEFAULT + BLOCK)
        self.main.unlink()
        self.invoke("desktop-mcp", DEFAULT + BLOCK)
        original = self.main.read_bytes()
        self.invoke("desktop-native", DEFAULT + BLOCK, code=1)
        self.assertEqual(self.main.read_bytes(), original)
        self.main.write_bytes(original + b"# changed\n")
        self.invoke("desktop-mcp", DEFAULT + BLOCK, code=1)
        self.assertEqual(self.main.read_bytes(), original + b"# changed\n")
        self.main.write_bytes(original)
        self.main.chmod(0o644)
        self.assertFalse(self.invoke("desktop-mcp", DEFAULT + BLOCK, code=1))
        self.assertEqual(stat.S_IMODE(self.main.stat().st_mode), 0o644)

    def test_isolated_desktop_search_validates_runtime_and_rechecks_directory(self):
        self.home.mkdir()
        for mode in ("desktop-mcp", "desktop-native"):
            self.assertEqual(self.invoke(mode, DEFAULT + BLOCK, code=1, FAIL="search"),
                             [COMMAND + "health", COMMAND + "search-status"])
            for untrusted in (DEFAULT + BLOCK + MARKER, DEFAULT + BLOCK.replace("127.0.0.1", "example.invalid"), BLOCK):
                self.invoke(mode, untrusted, code=1)
                self.assertFalse(list(self.home.iterdir()))
            for name in ("config.toml", "foreign"):
                path = self.home / name
                self.invoke(mode, DEFAULT + BLOCK, code=1, RACE="changed", RACE_FILE=name)
                self.assertEqual(path.read_text(), "changed")
                path.unlink()


if __name__ == "__main__":
    unittest.main()
