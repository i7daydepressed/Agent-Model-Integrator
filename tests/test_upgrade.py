"""Проверки одноразовых настроек без Docker и рабочих файлов."""

import json
import os
from pathlib import Path
from types import SimpleNamespace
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


    def test_compaction_mode_in_settings(self):
        for value in ("manual", "auto", '"auto"'):
            self.path.write_text(self.settings + f"AMI_COMPACTION_MODE={value}\n")
            upgrade.check_files()

        for value in ("", "AUTO", "Manual", "0", "''", "fixture-private-mode"):
            self.path.write_text(self.settings + f"AMI_COMPACTION_MODE={value}\n")
            with patch.object(upgrade, "command") as command:
                with self.assertRaisesRegex(upgrade.UpdateError, "AMI_COMPACTION_MODE") as caught:
                    upgrade.Installation()
                command.assert_not_called()
            self.assertNotIn("fixture-private-mode", str(caught.exception))


class CompactionTests(unittest.TestCase):
    def test_numeric_threshold_remains_required(self):
        for value, threshold in (("1", 1), ("0258000", 258000), ("208000", 208000), ("900000", 900000)):
            self.assertEqual(upgrade.compaction_threshold(value), threshold)
        for invalid in ("", "0", "900001", "auto", "+208000", " 208000", "2e5", "٢", "9" * 5000):
            with self.assertRaisesRegex(upgrade.UpdateError, "AMI_AUTO_COMPACT_TOKEN_LIMIT"):
                upgrade.compaction_threshold(invalid)

    def test_compose_mode_comes_from_settings(self):
        with patch.dict(os.environ, {"AMI_COMPACTION_MODE": "auto"}), patch.object(
            upgrade.subprocess, "run", return_value=SimpleNamespace(returncode=0, stdout=b"")
        ) as runner:
            upgrade.command("fixture", "config")
        self.assertNotIn("AMI_COMPACTION_MODE", runner.call_args.kwargs["env"])

    def check_catalog(self, mode, compact_field):
        model = {
            "slug": "giga4-708b",
            "display_name": "GigaChat 4 708B",
            "supports_search_tool": True,
            "default_reasoning_level": "none",
            **compact_field,
        }
        table = {"base_url": "http://127.0.0.1:4100/giga-" + "a" * 32 + "/v1"}
        documents = [{"ready": True}, {"models": [model]}]
        with patch.object(upgrade.http.client, "HTTPConnection") as factory:
            connection = factory.return_value
            connection.getresponse.side_effect = [
                SimpleNamespace(status=200, read=lambda limit, body=body: json.dumps(body).encode())
                for body in documents
            ]
            upgrade.check_listener(table, 4100, 208000, mode)

    def test_catalog_auto_requires_field_absent(self):
        self.check_catalog("auto", {})
        for field in ({"auto_compact_token_limit": None}, {"auto_compact_token_limit": 208000}):
            with self.assertRaisesRegex(upgrade.UpdateError, "порог"):
                self.check_catalog("auto", field)

    def test_catalog_manual_requires_same_integer(self):
        self.check_catalog("manual", {"auto_compact_token_limit": 208000})
        for field in ({}, {"auto_compact_token_limit": None}, {"auto_compact_token_limit": 258000},
                      {"auto_compact_token_limit": 208000.0}):
            with self.assertRaisesRegex(upgrade.UpdateError, "порог"):
                self.check_catalog("manual", field)

    def test_catalog_after_switch_uses_runtime_mode(self):
        installation = upgrade.Installation.__new__(upgrade.Installation)
        installation.compaction_mode = "auto"
        installation.threshold = 208000
        installation.port = 4100
        installation.profile = {"base_url": "fixture URL"}
        with (
            patch.object(upgrade, "service_id"),
            patch.object(upgrade, "inspect_one"),
            patch.object(installation, "verify_container"),
            patch.object(installation, "verify_files"),
            patch.object(upgrade, "read_profile", return_value=installation.profile),
            patch.object(upgrade, "check_listener") as listener,
        ):
            installation.check_result("ami", "fixture-image")
            listener.assert_called_once_with(installation.profile, 4100, 208000, "auto")
            listener.reset_mock()
            installation.check_result("gigabridge", "fixture-image")
            listener.assert_called_once_with(installation.profile, 4100, 208000, "manual")

    def test_rollback_passes_only_numeric_threshold_to_old_manifest(self):
        installation = upgrade.Installation.__new__(upgrade.Installation)
        installation.compaction_mode = "auto"
        installation.threshold = 208000
        installation.port = 4100
        installation.old_volume = "fixture-state"
        installation.profile = {"base_url": "fixture URL"}
        installation.tag = "fixture-bridge"
        installation.project = "fixture"
        installation.rollback_id = "fixture-image"
        with (
            patch.object(installation, "verify_files"),
            patch.object(installation, "verify_volume"),
            patch.object(installation, "backup_image", return_value=installation.rollback_id),
            patch.object(installation, "backup_profile", return_value=installation.profile),
            patch.object(installation, "check_result"),
            patch.object(upgrade, "command") as command,
        ):
            installation.restore(b"fixture manifest")
        self.assertEqual(
            command.call_args.kwargs["environment"],
            {"GIGABRIDGE_PORT": "4100", "GIGABRIDGE_AUTO_COMPACT_TOKEN_LIMIT": "208000"},
        )
