"""Проверки одноразовых настроек без Docker и рабочих файлов."""

import json
import os
import subprocess
import sys
from pathlib import Path
from types import SimpleNamespace
import tempfile
import unittest
from unittest.mock import patch

from tools import upgrade


class SettingsMigrationTests(unittest.TestCase):
    secret = "fixture-GIGABRIDGE_PORT-only"
    key = f"CLOUD_RU_API_KEY={secret}\r\n".encode()
    legacy = key + b"GIGABRIDGE_PORT=4100\n"

    def setUp(self):
        self.root = Path(self.enterContext(tempfile.TemporaryDirectory()))
        self.path = self.root / ".env"
        self.enterContext(patch.object(upgrade, "ROOT", self.root))
        runner = self.enterContext(patch.object(upgrade.subprocess, "run", wraps=subprocess.run))
        self.addCleanup(self.check_local_commands, runner)

    def check_local_commands(self, runner):
        for call in runner.call_args_list:
            self.assertEqual(call.args[0][0], "/usr/bin/xattr")
            self.assertNotIn(self.secret, repr(call.args[0]))

    def write_settings(self, data, mode=0o600):
        self.path.write_bytes(data)
        self.path.chmod(mode)

    def snapshot(self):
        files = {}
        for path in self.root.iterdir():
            info = path.lstat()
            files[path.name] = (info.st_ino, info.st_mode, info.st_mtime_ns, path.read_bytes())
        return files

    def assert_refused(self, error=upgrade.UpdateError):
        before = self.snapshot()
        with self.assertRaises(error) as caught:
            upgrade.migrate_settings()
        self.assertNotIn(self.secret, str(caught.exception))
        self.assertEqual(self.snapshot(), before)

    def test_only_field_names_change_and_repeat_is_read_only(self):
        header = "  # порт GIGABRIDGE_PORT и GIGABRIDGE_AUTO_COMPACT_TOKEN_LIMIT\r\n".encode()
        header += self.key + b"\r\nCOMPOSE_PROJECT_NAME=fixture_01\r\n"
        tail = b"AMI_UID=501\r\nAMI_COMPACTION_MODE=manual"
        original = (
            header + b"  GIGABRIDGE_PORT = '4100'  \r\n"
            b"GIGABRIDGE_AUTO_COMPACT_TOKEN_LIMIT=\"0258000\"\r\n" + tail
        )
        expected = header + b"  AMI_PORT = '4100'  \r\nAMI_AUTO_COMPACT_TOKEN_LIMIT=\"0258000\"\r\n" + tail
        for mode in (0o600, 0o400):
            with self.subTest(mode=oct(mode)):
                self.write_settings(original, mode)
                self.assertIs(upgrade.migrate_settings(), True)
                self.assertEqual(self.path.read_bytes(), expected)
                self.assertEqual(self.path.stat().st_mode & 0o777, mode)
                self.assertEqual(list(self.root.iterdir()), [self.path])
                before = self.snapshot()
                self.assertIs(upgrade.migrate_settings(), False)
                self.assertEqual(self.snapshot(), before)

    def test_partial_migration_at_valid_limits(self):
        for port, threshold, old_name in ((1024, 1, b"PORT"), (65535, 900000, b"AUTO_COMPACT_TOKEN_LIMIT")):
            with self.subTest(port=port):
                expected = self.key + f"AMI_PORT={port}\nAMI_AUTO_COMPACT_TOKEN_LIMIT={threshold}\n".encode()
                self.write_settings(expected.replace(b"AMI_" + old_name, b"GIGABRIDGE_" + old_name))
                self.assertIs(upgrade.migrate_settings(), True)
                self.assertEqual(self.path.read_bytes(), expected)

    def test_alias_conflict_even_with_equal_values(self):
        for field in ("PORT", "AUTO_COMPACT_TOKEN_LIMIT"):
            for value in (4100, 4200):
                old = f"GIGABRIDGE_{field}=4100\n".encode()
                new = f"AMI_{field}={value}\n".encode()
                for pair in (old + new, new + old):
                    with self.subTest(pair=pair):
                        self.write_settings(self.key + pair)
                        self.assert_refused()

    def test_invalid_values_under_either_name(self):
        invalid = {
            "PORT": ("", "1023", "65536", "+4100", "４１００", "9" * 5000),
            "AUTO_COMPACT_TOKEN_LIMIT": ("", "0", "900001", "auto", "2e5"),
        }
        for field, values in invalid.items():
            for prefix in ("AMI_", "GIGABRIDGE_"):
                for value in values:
                    with self.subTest(field=prefix + field, value=value[:10]):
                        self.write_settings(self.key + f"{prefix}{field}={value}\n".encode())
                        self.assert_refused()

    def test_damaged_or_ambiguous_settings(self):
        for data in (
            b"GIGABRIDGE_PORT=4100\n",
            self.legacy.replace(b"\r\n", b" invalid\r\n"),
            self.legacy + self.key,
            self.legacy + b"GIGABRIDGE_PORT=4100",
            self.legacy + b"AMI_UID=0",
            self.legacy + b"COMPOSE_FILE=other.yaml",
            self.legacy + b"AMI_COMPACTION_MODE",
            self.legacy + b"#\xff",
            self.legacy + b"#" * 32768,
        ):
            with self.subTest(suffix=data[-20:]):
                self.write_settings(data)
                self.assert_refused()

    def test_unsafe_permissions_and_links(self):
        for mode in (0o644, 0o620):
            with self.subTest(mode=oct(mode)):
                self.write_settings(self.legacy, mode)
                self.assert_refused()
        self.write_settings(self.legacy)
        target = self.path.rename(self.root / "original")
        self.path.symlink_to(target)
        self.assert_refused()
        self.path.unlink()
        os.link(target, self.path)
        self.assert_refused()

    @unittest.skipUnless(sys.platform == "darwin", "macOS file provider")
    def test_mac_sync_exclusion_survives_replacement(self):
        self.write_settings(self.legacy)
        attribute = "com.apple.fileprovider.ignore#P"
        subprocess.run(["/usr/bin/xattr", "-w", attribute, "1", self.path], check=True)
        self.assertTrue(upgrade.migrate_settings())
        actual = subprocess.check_output(["/usr/bin/xattr", "-p", attribute, self.path])
        self.assertEqual(actual.strip(), b"1")

    def test_metadata_error_leaves_original(self):
        self.write_settings(self.legacy)
        with patch.object(upgrade, "preserve_sync_exclusion", side_effect=upgrade.UpdateError("fixture")):
            self.assert_refused()

    def test_failed_replacement_leaves_only_original(self):
        self.write_settings(self.legacy)
        with patch.object(upgrade.os, "replace", side_effect=PermissionError):
            self.assert_refused((OSError, upgrade.UpdateError))

    def test_concurrent_edit_is_preserved(self):
        self.write_settings(self.legacy)
        edited = self.legacy + b"AMI_UID=502\n"
        with patch.object(upgrade.os, "fsync", side_effect=lambda fd: self.path.write_bytes(edited)):
            with self.assertRaises(upgrade.UpdateError) as caught:
                upgrade.migrate_settings()
        self.assertNotIn(self.secret, str(caught.exception))
        self.assertEqual(self.path.read_bytes(), edited)
        self.assertEqual(list(self.root.iterdir()), [self.path])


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
        installation.recover = False
        installation.source_version = upgrade.LEGACY_VERSION
        installation.rollback_id = "fixture-image"
        with (
            patch.object(installation, "verify_files"),
            patch.object(installation, "verify_volume"),
            patch.object(installation, "verify_service_tag"),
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


class VersionTransitionTests(unittest.TestCase):
    def setUp(self):
        self.source = "sha256:" + "a" * 64
        self.candidate = "sha256:" + "b" * 64
        self.labels = {
            upgrade.VERSION_LABEL: upgrade.TARGET_VERSION,
            upgrade.SOURCE_VERSION_LABEL: upgrade.PREVIOUS_VERSION,
            upgrade.SOURCE_IMAGE_LABEL: self.source,
        }
        self.config = {"Entrypoint": ["ami"], "User": upgrade.DEFAULT_USER, "Labels": self.labels}
        self.image = {"Id": self.candidate, "Config": self.config}
        self.service = upgrade.Installation.__new__(upgrade.Installation)
        self.service.image = self.source
        self.service.rollback_id = self.source
        self.service.source_version = upgrade.PREVIOUS_VERSION
        self.service.backup = "fixture-ami-backup:0.1.0"
        self.service.tag = "fixture-bridge"
        self.service.recover = False
        self.service.pending_image = None
        self.service.legacy = False

    def test_target_dockerfile_and_project_match(self):
        root = Path(__file__).resolve().parents[1]
        dockerfile = (root / "Dockerfile").read_text()
        project = (root / "AgentModelIntegrator.csproj").read_text()
        self.assertIn(f'{upgrade.VERSION_LABEL}="{upgrade.TARGET_VERSION}"', dockerfile)
        self.assertIn(f"<Version>{upgrade.TARGET_VERSION}</Version>", project)
        self.assertEqual(upgrade.image_version(self.image), upgrade.TARGET_VERSION)
        upgrade.checked_manifest()

    def test_template_checked_before_docker(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            (root / ".env").write_text("CLOUD_RU_API_KEY=fixture\n")
            (root / ".env").chmod(0o600)
            compose = root / "compose.yaml"
            original = upgrade.checked_manifest()
            with patch.object(upgrade, "ROOT", root), patch.object(upgrade, "command") as runner:
                compose.write_bytes(original.replace(b"\n", b"\r\n"))
                self.assertEqual(upgrade.checked_manifest(), original)
                compose.write_bytes(original.replace(b"/var/lib/ami", b"/wrong"))
                with self.assertRaisesRegex(upgrade.UpdateError, "compose.yaml"):
                    upgrade.Installation()
                runner.assert_not_called()

    def test_supported_routes(self):
        prefix = "http://127.0.0.1:4080/"
        for address in ("ami-" + "a" * 48, "giga-" + "b" * 48, "giga-" + "c" * 32):
            table = {"base_url": prefix + address + "/v1"}
            upgrade.require_local_route(table, 4080)
            if address.startswith("ami-"):
                with self.assertRaises(upgrade.UpdateError):
                    upgrade.previous_route(table, 4080)
        for bad in ("ami-" + "a" * 32, "giga-" + "b" * 47, "ami-" + "f" * 48 + "/extra"):
            with self.assertRaises(upgrade.UpdateError):
                upgrade.require_local_route({"base_url": prefix + bad + "/v1"}, 4080)

    def test_unknown_version_or_unexpected_image_user(self):
        self.labels[upgrade.VERSION_LABEL] = "unknown"
        with self.assertRaises(upgrade.UpdateError):
            upgrade.image_version(self.image)
        self.labels[upgrade.VERSION_LABEL] = upgrade.PREVIOUS_VERSION
        self.config["User"] = "1001:65532"
        with self.assertRaises(upgrade.UpdateError):
            upgrade.image_version(self.image)

    def test_source_must_be_exact_and_different_from_candidate(self):
        self.assertEqual(upgrade.upgrade_source(self.image), (upgrade.PREVIOUS_VERSION, self.source))
        for value in (None, "", self.source[:19], self.source + "!", self.candidate, 123):
            self.labels[upgrade.SOURCE_IMAGE_LABEL] = value
            with self.assertRaises(upgrade.UpdateError):
                upgrade.upgrade_source(self.image)
        self.labels[upgrade.SOURCE_IMAGE_LABEL] = self.source
        self.labels[upgrade.SOURCE_VERSION_LABEL] = upgrade.TARGET_VERSION
        with self.assertRaises(upgrade.UpdateError):
            upgrade.upgrade_source(self.image)

    def test_no_volume_creation_or_route_import_on_ami(self):
        self.service.old_volume = "fixture_bridge_state"
        self.service.volume = "fixture_bridge_state_u65532"
        with patch.object(upgrade, "command") as runner:
            self.service.prepare_volume(self.candidate)
            runner.assert_not_called()

    def test_unavailable_docker_is_not_a_free_backup_tag(self):
        with patch.object(upgrade.subprocess, "run", return_value=SimpleNamespace(returncode=1)):
            with self.assertRaises(upgrade.UpdateError):
                self.service.check_backup_tag()
        with patch.object(upgrade, "command", side_effect=[b"", self.source.encode(), self.candidate.encode()]):
            self.service.check_backup_tag()
            self.service.check_backup_tag()
            with self.assertRaises(upgrade.UpdateError):
                self.service.check_backup_tag()

    def test_foreign_tag_not_replaced_even_during_recovery(self):
        with patch.object(upgrade, "inspect_one", return_value=self.image):
            with self.assertRaises(upgrade.UpdateError):
                self.service.verify_service_tag()
            self.service.pending_image = self.candidate
            self.service.verify_service_tag()
            self.image["Id"] = "sha256:" + "c" * 64
            with self.assertRaises(upgrade.UpdateError):
                self.service.verify_service_tag()

    def test_backup_id_checked_even_when_version_matches(self):
        self.labels[upgrade.VERSION_LABEL] = upgrade.PREVIOUS_VERSION
        with patch.object(upgrade, "inspect_one", return_value=self.image):
            with self.assertRaises(upgrade.UpdateError):
                self.service.backup_image()
            self.image["Id"] = self.source
            self.assertEqual(self.service.backup_image(), self.source)

    def test_ami_uses_current_manifest_without_legacy_settings(self):
        self.service.manifest = b"fixture"
        self.service.volume = "fixture_bridge_state_u65532"
        self.service.profile = {"base_url": "fixture URL"}
        self.service.project = "fixture"
        with (
            patch.object(self.service, "verify_files"),
            patch.object(self.service, "verify_service_tag"),
            patch.object(self.service, "verify_volume") as verify_volume,
            patch.object(self.service, "backup_image", return_value=self.source),
            patch.object(self.service, "backup_profile", return_value=self.service.profile),
            patch.object(self.service, "check_result") as result,
            patch.object(upgrade, "previous_manifest") as legacy,
            patch.object(upgrade, "command") as command,
        ):
            self.service.restore(self.service.source_manifest())
        legacy.assert_not_called()
        verify_volume.assert_called_once_with(self.service.volume)
        result.assert_called_once_with("ami", self.source)
        self.assertIsNone(command.call_args.kwargs["environment"])
        self.assertEqual(command.call_args.kwargs["data"], self.service.manifest)

    def test_restoration_stops_if_container_or_backup_changes_while_reading(self):
        self.service.recover = True
        self.service.container = "candidate-container"
        self.service.volume = "fixture_bridge_state"
        self.service.profile = {"base_url": "fixture URL"}
        with (
            patch.object(self.service, "verify_files"),
            patch.object(self.service, "verify_volume"),
            patch.object(self.service, "verify_service_tag"),
            patch.object(self.service, "backup_image") as backup,
            patch.object(self.service, "backup_profile", return_value=self.service.profile),
            patch.object(upgrade, "service_id", return_value="other") as current,
            patch.object(upgrade, "command") as command,
        ):
            backup.return_value = self.source
            with self.assertRaisesRegex(upgrade.UpdateError, "Контейнер изменился"):
                self.service.restore(b"fixture")
            current.return_value = self.service.container
            backup.side_effect = [self.source, upgrade.UpdateError("new backup")]
            with self.assertRaisesRegex(upgrade.UpdateError, "new backup"):
                self.service.restore(b"fixture")
            command.assert_not_called()

    def test_changed_backup_after_profile_prevents_switch(self):
        self.service.version = upgrade.PREVIOUS_VERSION
        self.service.profile = {"base_url": "fixture URL"}
        with (
            patch.object(self.service, "source_manifest", return_value=b"fixture"),
            patch.object(self.service, "candidate", return_value=self.candidate),
            patch.object(self.service, "verify_unchanged"),
            patch.object(self.service, "check_backup_tag"),
            patch.object(self.service, "backup_image", side_effect=[self.source, upgrade.UpdateError("new backup")]),
            patch.object(self.service, "backup_profile", return_value=self.service.profile),
            patch.object(upgrade, "command") as command,
        ):
            with self.assertRaisesRegex(upgrade.UpdateError, "new backup"):
                self.service.upgrade()
            command.assert_called_once_with("docker", "tag", self.source, self.service.backup)
