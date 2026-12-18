"""Check the local setup and release files without contacting Docker or Cloud.ru."""

import contextlib
import hashlib
import io
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest
import xml.etree.ElementTree as ElementTree
import zipfile

from tools.package import FILES, PRIVATE, ROOT, export


class DistributionTests(unittest.TestCase):
    def test_private_values_are_rejected(self):
        for prefix in ("/ami-", "/giga-"):
            self.assertIsNotNone(PRIVATE.search(prefix + "f" * 48 + "/v1"))
        self.assertIsNotNone(PRIVATE.search("CLOUD_RU_API_KEY=" + "a" * 32))

    def test_package_matches_runtime(self):
        self.assertEqual(len(FILES), len(set(FILES)))
        project = ElementTree.parse(ROOT / "AgentModelIntegrator.csproj")
        compiled = set()
        for item in project.findall(".//Compile"):
            files = list(ROOT.glob(item.attrib["Include"]))
            self.assertTrue(files, item.attrib["Include"])
            compiled.update(source.relative_to(ROOT).as_posix() for source in files)
        packaged = {path for path in FILES if path.endswith(".cs") and not path.startswith("tests/")}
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
            "AgentModelIntegrator.csproj",
            "appsettings.json",
            "Dockerfile",
            "compose.yaml",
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

    def test_release_has_migration_makefile_and_matching_checksum(self):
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
                for name in (
                    "AGENTS.md",
                    "HOW_IT_WORKS.md",
                    "initial_to_v0.0.1_migration.md",
                    "AMI_v0.0.1_to_v0.1.0_migration.md",
                    "AMI_v0.1.0_TZ.md",
                    "AMI_v0.1.0_package_plan.md",
                    "Makefile",
                    ".env.example",
                ):
                    self.assertEqual(bundle.read("AgentModelIntegrator/" + name), (ROOT / name).read_bytes())
                self.assertNotIn(".env", paths)
                self.assertFalse(any(p.startswith((".git/", "docs/", "RELEASE-")) for p in paths))
                ignore_rules = bundle.read("AgentModelIntegrator/.gitignore").decode().splitlines()
                self.assertIn("docs/", ignore_rules)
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

    def test_init_rejects_a_dangling_symlink(self):
        target = self.root / "outside"
        self.env_file.symlink_to(target)
        self.assertNotEqual(self.make("init").returncode, 0)
        self.assertFalse(target.exists())
        self.assertTrue(self.env_file.is_symlink())
