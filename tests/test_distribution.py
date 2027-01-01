"""Check the local setup and release files without contacting Docker or Cloud.ru."""

import contextlib
from datetime import datetime
import hashlib
import io
import os
from pathlib import Path
import plistlib
import shutil
import subprocess
import sys
import tempfile
import unittest
import xml.etree.ElementTree as ElementTree
import zipfile
from unittest.mock import patch

from tools.build_desktop import DESKTOP_ID, prepare_helper, signing_identity
from tools.package import FILES, PRIVATE, ROOT, export, sources


class DistributionTests(unittest.TestCase):
    def test_private_values_are_rejected(self):
        for prefix in ("/ami-", "/giga-"):
            self.assertIsNotNone(PRIVATE.search(prefix + "f" * 48 + "/v1"))
        self.assertIsNotNone(PRIVATE.search("CLOUD_RU_API_KEY=" + "a" * 32))

    def test_helper_signing_is_explicit(self):
        self.assertEqual(signing_identity(None, None, None, None), "-")
        with tempfile.TemporaryDirectory() as temp:
            profile = Path(temp) / "profile"
            profile.touch()
            for identity, name, path in (("-", "test.ami", profile), (None, "test.ami", profile),
                                         ("test", DESKTOP_ID, profile), ("test", "test.ami", None)):
                with self.assertRaises(SystemExit):
                    signing_identity(identity, name, path, None)
            self.assertEqual(signing_identity("test", "test.ami", profile, None), "test")

    def test_profile_must_cover_helper(self):
        for year, identifier, accepted in ((2000, "test.ami", False), (2100, "test.ami2", False),
                                            (2100, "test.ami", True), (2100, "test.*", True)):
            with self.subTest(identifier=identifier, year=year), tempfile.TemporaryDirectory() as temp:
                base = Path(temp)
                profile, rights = base / "profile", base / "rights"
                profile.touch()
                data = {"ExpirationDate": datetime(year, 1, 1), "Entitlements": {
                    "com.apple.application-identifier": "TEAM." + identifier,
                    "com.apple.developer.team-identifier": "TEAM",
                    "ignored": True}}
                reply = subprocess.CompletedProcess([], 0, stdout=plistlib.dumps(data))
                args = (base / "AMIService.app", "test.ami", profile, None, rights)
                with patch("tools.build_desktop.subprocess.run", return_value=reply):
                    if accepted:
                        self.assertEqual(prepare_helper(*args), "TEAM")
                        self.assertEqual(plistlib.loads(rights.read_bytes()), {
                            "com.apple.application-identifier": "TEAM.test.ami",
                            "com.apple.developer.team-identifier": "TEAM"})
                    else:
                        with self.assertRaises(SystemExit):
                            prepare_helper(*args)
                        self.assertFalse(rights.exists())

    def test_package_matches_runtime(self):
        self.assertEqual(len(FILES), len(set(FILES)))
        compiled = set()
        for name in ("AgentModelIntegrator.csproj", "Desktop/Ami.Desktop.csproj",
                     "tests/Ami.Tests.csproj", "tests/Profiles/Ami.ProfileTests.csproj"):
            self.assertIn(name, FILES)
            project = ROOT / name
            for item in ElementTree.parse(project).findall(".//Compile"):
                files = list(project.parent.glob(item.attrib["Include"]))
                self.assertTrue(files, item.attrib["Include"])
                compiled.update(source.resolve().relative_to(ROOT).as_posix() for source in files)
        packaged = {path for path in FILES if path.endswith(".cs")}
        self.assertEqual(compiled, packaged)
        for name in (
            "gigabridge.py",
            "litellm.yaml",
            "container_runtime.py",
            "upstream_audit/sitecustomize.py",
        ):
            self.assertNotIn(name, FILES)
        for name in (
            ".editorconfig",
            "Program.cs",
            "tests/probe_ami_upgrade.py",
            "AgentModelIntegrator.csproj",
            "appsettings.json",
            "Dockerfile",
            "compose.yaml",
            "tools/build_desktop.py",
            "Desktop/KeyOwner.swift",
            "tests/check_desktop.py",
            "tests/check_mac_upgrade.py",
            "tests/DesktopEvent.swift",
            "tests/check_connections.py",
            "tests/check_catalog.py",
            "tests/check_sber.py",
            "tests/check_dashboard.py",
            "tests/check_window.py",
            "tests/check_limits.py",
            "tests/check_quota.py",
            "tests/probe_limits_codex.py",
            "tests/probe_catalog_codex.py",
            "tests/probe_selection_codex.py",
            "tests/check_service.py",
            "tools/connect_codex.py",
            "tools/upgrade.py",
        ):
            self.assertIn(name, FILES)

    def test_class_map_describes_packaged_sources(self):
        guide = (ROOT / "HOW_IT_WORKS.md").read_text()
        section = guide.split('<a id="architecture"></a>', 1)[1]
        tree = section.split("```text", 1)[1].split("```", 1)[0]
        documented = []
        folder = Path()
        for line in tree.splitlines():
            entry = line.lstrip(" │├└─")
            if not entry or entry == "AgentModelIntegrator/":
                continue
            if entry.endswith("/"):
                folder = Path(entry)
                continue
            name, purpose = entry.split(maxsplit=1)
            if name.endswith(".cs"):
                self.assertTrue(purpose.strip(), name)
                parent = folder if line.startswith(("│", " ")) else Path()
                documented.append((parent / name).as_posix())
        self.assertCountEqual(documented, [name for name in FILES if name.endswith(".cs")])

    @unittest.skipUnless(os.name == "posix", "Requires symbolic links")
    def test_package_rejects_symlinked_archived_document(self):
        name = "docs/v0.1.0/AMI_v0.1.0_TZ.md"
        with tempfile.TemporaryDirectory() as tmp, patch("tools.package.FILES", (name,)):
            root = Path(tmp).resolve()
            document = root / name
            document.parent.mkdir(parents=True)
            outside = root / "outside"
            outside.mkdir()
            target = outside / document.name
            target.write_text("fixture\n")

            document.symlink_to(target)
            with self.assertRaisesRegex(ValueError, "Missing or symlinked source"):
                sources(root)

            document.unlink()
            document.parent.rmdir()
            document.parent.symlink_to(outside, target_is_directory=True)
            with self.assertRaisesRegex(ValueError, "Missing or symlinked source"):
                sources(root)

    @unittest.skipUnless(shutil.which("git"), "Requires Git")
    def test_git_separates_version_documents_and_private_files(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            shutil.copyfile(ROOT / ".gitignore", root / ".gitignore")
            subprocess.run(["git", "init", "--quiet"], cwd=root, check=True)
            for name, ignored in (
                ("docs/v0.0.1/initial_to_v0.0.1_migration.md", False),
                ("docs/v0.1.0/AMI_v0.1.0_TZ.md", False),
                ("docs/v0.1.0/other.md", False),
                ("docs/v0.1.0/.env", True),
                ("docs/v0.1.5/AMI_v0.1.5_TZ.md", False),
                ("docs/v0.1.5/.env", True),
                ("docs/v0.1.5/fixture.key", True),
                ("docs/codex/ai_work_log.md", True),
                ("docs/codex/impl_notes.md", True),
                ("docs/codex/steps/v0.2.0/001.md", True),
                ("docs/AMI-monochrome-v3.svg", False),
                ("docs/AMI-menu-bar.svg", False),
                ("docs/AMI-menu-bar.png", True),
                ("docs/AMI_gateway_comparison.md", False),
                ("docs/AMI-monochrome-v3.png", True),
                ("docs/private.txt", True),
                (".env", True),
            ):
                with self.subTest(name=name):
                    result = subprocess.run(
                        ["git", "-c", "core.excludesFile=" + os.devnull,
                         "check-ignore", "--quiet", "--no-index", "--", name],
                        cwd=root,
                    )
                    self.assertEqual(result.returncode, 0 if ignored else 1)

    def test_release_has_migration_makefile_and_matching_checksum(self):
        active_docs = (
            "AMI_v0.1.5_to_v0.2.0_migration.md",
            "AMI_v0.2.0_TZ.md",
            "AMI_v0.2.0_package_plan.md",
            "AMI_v0.2.0_research.md",
        )
        public_docs = (
            "docs/AMI-monochrome-v3.svg",
            "docs/AMI-menu-bar.svg",
            "docs/AMI_gateway_comparison.md",
            "docs/v0.0.1/initial_to_v0.0.1_migration.md",
            "docs/v0.1.0/AMI_v0.0.1_to_v0.1.0_migration.md",
            "docs/v0.1.0/AMI_v0.1.0_TZ.md",
            "docs/v0.1.0/AMI_v0.1.0_package_plan.md",
            "docs/v0.1.5/AMI_v0.1.0_to_v0.1.5_migration.md",
            "docs/v0.1.5/AMI_v0.1.5_TZ.md",
            "docs/v0.1.5/AMI_v0.1.5_package_plan.md",
            "docs/v0.1.5/AMI_v0.1.5_research.md",
        )
        with tempfile.TemporaryDirectory() as tmp, contextlib.redirect_stdout(io.StringIO()):
            destination = Path(tmp)
            export(destination)
            archive = destination / "AgentModelIntegrator.zip"
            digest = hashlib.sha256(archive.read_bytes()).hexdigest()
            self.assertEqual(
                (destination / "AgentModelIntegrator.zip.sha256").read_text(),
                f"{digest}  AgentModelIntegrator.zip\n",
            )
            with zipfile.ZipFile(archive) as bundle:
                self.assertTrue(all(name.startswith("AgentModelIntegrator/") for name in bundle.namelist()))
                paths = {name.removeprefix("AgentModelIntegrator/") for name in bundle.namelist()}
                self.assertEqual(len(bundle.namelist()), len(paths))
                self.assertEqual(paths, set(FILES))
                self.assertEqual({path for path in paths if path.startswith("docs/")}, set(public_docs))
                self.assertEqual({path for path in paths if path.startswith("AMI_")}, set(active_docs))
                common = ("README.md", "AGENTS.md", "HOW_IT_WORKS.md", "Makefile", ".env.example")
                for name in (*common, *active_docs, *public_docs):
                    data = (ROOT / name).read_bytes()
                    self.assertEqual(bundle.read("AgentModelIntegrator/" + name), data)
                    self.assertEqual((destination / "AgentModelIntegrator" / name).read_bytes(), data)
                self.assertNotIn(".env", paths)
                self.assertFalse(any(p.startswith((".git/", "docs/codex/", "RELEASE-")) for p in paths))
                ignore_rules = bundle.read("AgentModelIntegrator/.gitignore").decode().splitlines()
                self.assertIn("/docs/*", ignore_rules)
            with tempfile.TemporaryDirectory() as second:
                export(Path(second))
                self.assertEqual(archive.read_bytes(), (Path(second) / archive.name).read_bytes())
            with self.assertRaises(FileExistsError):
                export(destination)


@unittest.skipUnless(os.name == "posix" and shutil.which("make"), "Requires Make and a POSIX shell")
class MakeTests(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory(prefix="AgentModelIntegrator make ")
        self.addCleanup(folder.cleanup)
        self.root = Path(folder.name)
        for name in ("Makefile", ".env.example"):
            shutil.copyfile(ROOT / name, self.root / name)
        self.env_file = self.root / ".env"

    def make(self, *args):
        return subprocess.run(
            ["make", *args],
            cwd=self.root,
            capture_output=True,
            timeout=10,
            env={"HOME": str(self.root), "PATH": os.environ["PATH"]},
        )

    def test_default_is_help_and_init_preserves_private_env(self):
        help_text = self.make()
        self.assertEqual(help_text.returncode, 0)
        self.assertIn(b"make init", help_text.stdout)
        self.assertFalse(self.env_file.exists())
        self.assertEqual(self.make("init").returncode, 0)
        expected = (self.root / ".env.example").read_bytes()
        if sys.platform.startswith("linux") and os.getuid() != 0:
            expected += f"AMI_UID={os.getuid()}\n".encode()
        self.assertEqual(self.env_file.read_bytes(), expected)
        self.assertEqual(self.env_file.stat().st_mode & 0o777, 0o600)
        existing = b"CLOUD_RU_API_KEY=local-test-fixture\nGIGABRIDGE_PORT=4100\n"
        self.env_file.write_bytes(existing)
        repeated = self.make("init")
        self.assertEqual(repeated.returncode, 0)
        self.assertEqual(self.env_file.read_bytes(), existing)
        self.assertNotIn(b"local-test-fixture", repeated.stdout + repeated.stderr)

    def test_legacy_env_refuses_make_start_before_compose(self):
        (self.root / "tools").mkdir()
        shutil.copyfile(ROOT / "tools/upgrade.py", self.root / "tools/upgrade.py")
        old = b"CLOUD_RU_API_KEY=fixture-private\nGIGABRIDGE_PORT=4100\n"
        self.env_file.write_bytes(old)
        self.env_file.chmod(0o600)
        for target in ("up", "restart", "rebuild", "cli", "desktop"):
            with self.subTest(target=target):
                result = self.make(target)
                self.assertNotEqual(result.returncode, 0)
                self.assertIn(b"make migrate-settings", result.stderr)
                self.assertNotIn(b"fixture-private", result.stdout + result.stderr)
                self.assertNotIn(b"docker compose", result.stdout)
                self.assertEqual(self.env_file.read_bytes(), old)
        self.assertEqual(self.make("migrate-settings").returncode, 0)
        self.assertEqual(self.make("check-settings").returncode, 0)
        self.assertEqual(self.env_file.read_bytes(), old.replace(b"GIGABRIDGE_PORT", b"AMI_PORT"))

    def test_init_rejects_a_dangling_symlink(self):
        target = self.root / "outside"
        self.env_file.symlink_to(target)
        self.assertNotEqual(self.make("init").returncode, 0)
        self.assertFalse(target.exists())
        self.assertTrue(self.env_file.is_symlink())
