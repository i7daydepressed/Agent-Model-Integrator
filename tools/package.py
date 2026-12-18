"""Export a source directory and a reproducible ZIP from an explicit file list."""
import argparse
import hashlib
from pathlib import Path
import re
import stat
import zipfile


ROOT = Path(__file__).resolve().parents[1]
PACKAGE_NAME = "AgentModelIntegrator"
FILES = (
    ".dockerignore", ".env.example", ".gitattributes", ".gitignore",
    ".github/workflows/checks.yml", "AGENTS.md", "Dockerfile", "Makefile", "README.md",
    "initial_to_v0.0.1_migration.md",
    "compose.yaml", "connect-codex.sh",
    "container_runtime.py", "gigabridge.py", "litellm.yaml", "response_usage.py", "smoke.py",
    "upstream_audit/sitecustomize.py", "upstream_audit/stream_shape.py",
    "HOW_IT_WORKS.md", "tools/package.py",
    "tests/fixture_cloud.py", "tests/probe_compose.py", "tests/probe_codex_picker.py",
    "tests/probe_codex_search.py", "tests/test_container_runtime.py", "tests/test_context.py",
    "tests/test_diagnostics.py", "tests/test_distribution.py", "tests/test_gigabridge.py",
    "tests/test_smoke_search.py",
)

# Extra guard for accidental copied values. Review the exported diff before publishing.
PRIVATE = re.compile(
    r"(?i)(?:/(?:Users|home)/[^/\s]+/|(?:drive|docs)\.google\.com/|"
    r"[\w.+-]+@[\w.-]+\.[a-z]{2,}|/giga-[a-f0-9]{32,}/|"
    r"-----BEGIN [A-Z ]*PRIVATE KEY-----|\b(?:sk-|ghp_|github_pat_)[a-z0-9_-]{24,}|"
    r"\beyJ[a-z0-9_-]{12,}\.[a-z0-9_-]{16,}\.[a-z0-9_-]{8,})"
)


def sources(root):
    result = {}
    for name in sorted(FILES):
        path = root / name
        if path.resolve() != path or not path.is_file():
            raise ValueError(f"Missing or symlinked source: {name}")
        data = path.read_bytes()
        text = data.decode("utf-8")
        if PRIVATE.search(text) or "\0" in text:
            raise ValueError(f"Check for private or non-text data in {name}")
        if name == ".env.example":
            values = [line.strip() for line in text.splitlines()
                      if line.strip() and not line.lstrip().startswith("#")]
            if values != ["CLOUD_RU_API_KEY=", "GIGABRIDGE_AUTO_COMPACT_TOKEN_LIMIT=258000"]:
                raise ValueError("Expected a blank example key and the default compaction threshold")
        result[name] = data
    return result


def export(destination):
    files = sources(ROOT)
    tree = destination / PACKAGE_NAME
    archive = destination / f"{PACKAGE_NAME}.zip"
    checksum = destination / f"{PACKAGE_NAME}.zip.sha256"
    if any(p.exists() or p.is_symlink() for p in (tree, archive, checksum)):
        raise FileExistsError("Choose a new output directory or move the previous export")
    tree.mkdir(parents=True)
    with zipfile.ZipFile(archive, "x") as out:
        for name, data in files.items():
            path = tree / name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(data)
            info = zipfile.ZipInfo(f"{PACKAGE_NAME}/{name}", date_time=(1980, 1, 1, 0, 0, 0))
            info.create_system = 3
            info.external_attr = (stat.S_IFREG | 0o644) << 16
            out.writestr(info, data, compress_type=zipfile.ZIP_DEFLATED)
    with zipfile.ZipFile(archive) as check:
        if (len(check.infolist()) != len(files) or check.testzip()
                or any(check.read(f"{PACKAGE_NAME}/{name}") != (tree / name).read_bytes()
                       for name in files)):
            raise RuntimeError("Directory and ZIP differ")
    digest = f"{hashlib.sha256(archive.read_bytes()).hexdigest()}  {archive.name}"
    with checksum.open("x", encoding="ascii", newline="\n") as out:
        out.write(digest + "\n")
    print(f"{len(files)} files in {tree}")
    print(digest)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path, default=ROOT / "dist")
    export(parser.parse_args().output)
