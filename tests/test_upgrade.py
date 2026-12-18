"""Проверки одноразовых настроек без Docker и рабочих файлов."""

import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

from tools import upgrade


class UpdateGuardTests(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.root = Path(folder.name)
        self.path = self.root / ".env"
        self.settings = "CLOUD_RU_API_KEY=fixture-only\n"
        self.path.write_text(self.settings)
        self.path.chmod(0o600)
        (self.root / "compose.yaml").write_text("services: {}\n")
        location = patch.object(upgrade, "ROOT", self.root)
        location.start()
        self.addCleanup(location.stop)
        self.installation = upgrade.Installation.__new__(upgrade.Installation)
        self.installation.snapshot = upgrade.check_files()

    def test_recheck_permissions_before_switch(self):
        self.installation.verify_files()
        self.path.chmod(0o644)
        with self.assertRaises(upgrade.UpdateError):
            self.installation.verify_files()

    def test_replacement_with_same_content(self):
        previous = self.root / "previous"
        self.path.rename(previous)
        self.path.symlink_to(previous)
        with self.assertRaises(upgrade.UpdateError):
            self.installation.verify_files()
        self.path.unlink()
        os.link(previous, self.path)
        with self.assertRaises(upgrade.UpdateError):
            self.installation.verify_files()
        self.path.unlink()
        self.path.write_text(self.settings)
        self.path.chmod(0o600)
        with self.assertRaises(upgrade.UpdateError):
            self.installation.verify_files()

    def test_override_added_between_build_and_switch(self):
        (self.root / "compose.override.yaml").write_text("services: {}\n")
        with self.assertRaises(upgrade.UpdateError):
            self.installation.verify_files()

    def test_ambiguous_or_missing_key(self):
        for value in ("", "  ", "''", '""', "key\nCLOUD_RU_API_KEY=second", "$VALUE", "bad key"):
            self.path.write_text("CLOUD_RU_API_KEY=" + value)
            with self.assertRaises(upgrade.UpdateError):
                upgrade.check_files()

    def test_invalid_user_stopped_before_docker(self):
        for value in ("", "root", "0", "00", "100:100", "-1"):
            self.path.write_text(self.settings + f"AMI_UID={value}\n")
            with patch.object(upgrade, "command") as command:
                with self.assertRaises(upgrade.UpdateError):
                    upgrade.Installation()
                command.assert_not_called()

    def test_previous_manifest_rejects_alternate_contents(self):
        name = self.root / "alternate.yaml"
        name.write_text("services: {}\n")
        with patch.dict(os.environ, PREVIOUS_COMPOSE=str(name)):
            with self.assertRaises(upgrade.UpdateError):
                upgrade.previous_manifest()
