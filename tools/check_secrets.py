"""Проверить подготовленный снимок Git до коммита, не читая рабочий .env."""

from pathlib import Path
import subprocess
import sys

from tools.package import PRIVATE, ROOT


def git(root, *arguments):
    return subprocess.run(
        ["git", *arguments], cwd=root, stdin=subprocess.DEVNULL,
        stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, check=True,
    ).stdout


def private_name(name):
    path = Path(name.lower())
    if path.name == ".env.example" and len(path.parts) == 1:
        return False
    return (
        path.name in {".env", ".envrc", "route", "config.toml", "auth.json", "id_rsa", "id_ed25519"}
        or path.name.startswith((".env.", ".ami-"))
        or any(marker in path.name for marker in (".toml.before-ami.", ".toml.before-gigabridge.", ".toml.bak"))
        or path.name in {"compose.override.yaml", "compose.override.yml"}
        or ".codex" in path.parts
        or path.name.endswith((".config.toml", ".key", ".pem", ".p12", ".pfx"))
        or path.parts[:2] == ("docs", "codex")
        or PRIVATE.search(name) is not None
    )


def check_index(root):
    if not (root / ".git").exists():
        raise ValueError("missing repository")
    entries = git(root, "ls-files", "--stage", "-z").split(b"\0")
    count = 0
    for entry in entries:
        if not entry:
            continue
        info, filename = entry.split(b"\t", 1)
        mode, identifier, stage = info.split()
        if stage != b"0" or mode not in (b"100644", b"100755"):
            raise ValueError("unexpected index entry")
        if private_name(filename.decode()):
            raise ValueError("private file")

        # после git add содержимое на диске может отличаться от будущего коммита
        data = git(root, "cat-file", "blob", identifier.decode("ascii"))
        if b"\0" in data or PRIVATE.search(data.decode("utf-8-sig")):
            raise ValueError("private or non-text content")
        count += 1
    if not count:
        raise ValueError("empty index")
    return count


def main(root):
    try:
        count = check_index(root)
    except (OSError, ValueError, subprocess.CalledProcessError):
        # даже имя файла и stderr Git могут содержать приватные данные
        print("AMI: проверьте индекс Git, секреты, локальные файлы и формат UTF-8.", file=sys.stderr)
        return 1
    print(f"AMI: проверено текстовых файлов в индексе Git — {count}.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main(ROOT))
