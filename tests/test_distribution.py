"""Check the local setup and release files without contacting Docker or Cloud.ru."""
import contextlib
import hashlib
import io
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest
import zipfile

from tools.package import ROOT, export


class DistributionTests(unittest.TestCase):
    def test_release_has_migration_makefile_and_matching_checksum(self):
        with tempfile.TemporaryDirectory() as tmp, contextlib.redirect_stdout(io.StringIO()):
            destination = Path(tmp)
            export(destination)
            archive = destination / "AgentModelIntegrator.zip"
            digest = hashlib.sha256(archive.read_bytes()).hexdigest()
            self.assertEqual((destination / "AgentModelIntegrator.zip.sha256").read_text(),
                             f"{digest}  AgentModelIntegrator.zip\n")
            with zipfile.ZipFile(archive) as bundle:
                self.assertTrue(all(name.startswith("AgentModelIntegrator/") for name in bundle.namelist()))
                paths = {name.removeprefix("AgentModelIntegrator/") for name in bundle.namelist()}
                for name in ("AGENTS.md", "HOW_IT_WORKS.md", "initial_to_v0.0.1_migration.md",
                             "Makefile", ".env.example"):
                    self.assertEqual(bundle.read("AgentModelIntegrator/" + name), (ROOT / name).read_bytes())
                self.assertNotIn(".env", paths)
                self.assertFalse(any(p.startswith((".git/", "docs/", "RELEASE-")) for p in paths))
                ignore_rules = bundle.read("AgentModelIntegrator/.gitignore").decode().splitlines()
                self.assertIn("docs/", ignore_rules)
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
        return subprocess.run(["make", *args], cwd=self.root, capture_output=True, timeout=10,
                              env={"HOME": str(self.root), "PATH": os.environ["PATH"]})

    def test_default_is_help_and_init_preserves_private_env(self):
        help_text = self.make()
        self.assertEqual(help_text.returncode, 0)
        self.assertIn(b"make init", help_text.stdout)
        self.assertFalse(self.env_file.exists())
        self.assertEqual(self.make("init").returncode, 0)
        self.assertEqual(self.env_file.read_bytes(), (self.root / ".env.example").read_bytes())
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
