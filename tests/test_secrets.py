"""Проверки на временном индексе Git без ключей и профилей пользователя."""

import contextlib
import io
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest
from unittest.mock import patch

from tools.check_secrets import main
from tools.package import PRIVATE


class SecretPatterns(unittest.TestCase):
    def test_local_routes_and_assignments(self):
        for value in (
            "ami-" + "b" * 48,
            "/giga-" + "c" * 32,
            '  CLOUD_RU_API_KEY = "' + "x" * 25 + '"',
            "export CLOUD_RU_API_KEY=" + "example",
            '{"meta":0,"CLOUD_RU_API_KEY":"' + "x" * 26 + '"}',
            '"CLOUD_RU_API_KEY": "' + "y" * 26 + '"',
        ):
            self.assertIsNotNone(PRIVATE.search(value))
        self.assertIsNone(PRIVATE.search("CLOUD_RU_API_KEY=\nAMI_PORT=4080"))
        self.assertIsNone(PRIVATE.search('${CLOUD_RU_API_KEY:+unless-stopped}'))


@unittest.skipUnless(shutil.which("git"), "Requires Git")
class IndexTests(unittest.TestCase):
    def setUp(self):
        # не позволяем внешнему GIT_INDEX_FILE подменять индекс временного репозитория
        environment = {k: v for k, v in os.environ.items() if not k.startswith("GIT_")}
        isolated = patch.dict(os.environ, environment, clear=True)
        isolated.start()
        self.addCleanup(isolated.stop)
        work = tempfile.TemporaryDirectory()
        self.addCleanup(work.cleanup)
        self.root = Path(work.name)
        self.git("init", "-q")
        self.path = self.root / "only-in-index.txt"
        self.secret = "CLOUD_RU_API_KEY = " + "fixture" * 6

    def git(self, *args):
        subprocess.run(["git", *args], cwd=self.root, capture_output=True, check=True)

    def check_status(self, expected):
        output = io.StringIO()
        with contextlib.redirect_stdout(output), contextlib.redirect_stderr(output):
            result = main(self.root)
        self.assertEqual(result, expected)
        self.assertNotIn(self.path.name, output.getvalue())
        self.assertNotIn("fixture", output.getvalue())

    def test_staged_value_outside_archive(self):
        self.path.write_text(self.secret)
        self.git("add", "-f", "--", self.path.name)
        self.path.write_text("safe")
        self.check_status(1)
        self.git("add", "-f", "--", self.path.name)
        self.path.write_text(self.secret)
        (self.root / ".env").write_text(self.secret)
        self.check_status(0)

    def test_private_names_and_templates(self):
        self.path = self.root / ".env.example"
        self.path.write_text("CLOUD_RU_API_KEY=\n")
        self.git("add", "-f", "--", self.path.name)
        self.check_status(0)
        for name in (
            ".env", "route", ".env.test", "ami.config.toml", "fixture.key", "docs/codex/record.md",
            "config.toml.before-ami.1", "ami.config.toml.before-ami.2", "config.toml.before-gigabridge.3",
            "config.toml.bak", "compose.override.yml", ".codex/local", ".ami-backup",
        ):
            with self.subTest(name=name):
                self.path = self.root / name
                self.path.parent.mkdir(parents=True, exist_ok=True)
                self.path.write_text("harmless")
                self.git("add", "-f", "--", name)
                self.check_status(1)
                self.git("rm", "--cached", "--quiet", "--", name)

    def test_binary_and_missing_repository(self):
        self.path.write_bytes(b"\0")
        self.git("add", "-f", "--", self.path.name)
        self.check_status(1)
        self.root = self.root / "child"
        self.root.mkdir()
        self.check_status(1)
