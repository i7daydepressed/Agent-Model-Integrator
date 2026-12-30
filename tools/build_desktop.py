"""Собрать локальное приложение AMI для Mac без установки и автозапуска."""

import argparse
from pathlib import Path
import platform
import plistlib
import subprocess
import tempfile

ROOT = Path(__file__).resolve().parents[1]


def publish(project, output):
    subprocess.run([
        "dotnet", "publish", project, "-c", "Release", "-r", "osx-arm64",
        "-p:InformationalVersion=0.2.0-dev.025.1", "-p:IncludeSourceRevisionInInformationalVersion=false",
        "--self-contained", "true", "--nologo", "-p:DebugType=None", "-p:PublishSingleFile=true", "-o", output,
    ], cwd=ROOT, check=True)


def build(output):
    if platform.system() != "Darwin" or platform.machine() != "arm64":
        raise SystemExit("Для этой сборки нужен Mac на Apple Silicon.")
    output = output.absolute()
    if output.suffix != ".app" or output.is_symlink() or output.exists():
        raise SystemExit("Укажите новое имя с расширением .app. Существующее приложение оставлено без изменений.")
    output.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=output.parent) as stage:
        bundle = Path(stage) / output.name
        contents = bundle / "Contents"
        binary = contents / "MacOS"
        resources = contents / "Resources"
        resources.mkdir(parents=True)
        publish("Desktop/Ami.Desktop.csproj", binary)
        (binary / "AMI.png").rename(resources / "AMI.png")
        for library in binary.glob("*.dylib"):
            subprocess.run(["/usr/bin/codesign", "--sign", "-", "--force", library], check=True)
        publish("AgentModelIntegrator.csproj", resources / "Service")
        icon = resources / "AMI.icns"
        subprocess.run(["/usr/bin/sips", "-s", "format", "icns",
                        ROOT / "docs/AMI-monochrome-v3.svg", "--out", icon], check=True)
        info = dict(CFBundleExecutable="ami-desktop", CFBundleIconFile=icon.name,
                    CFBundleName="Agent Model Integrator", CFBundleIdentifier="local.ami.desktop",
                    CFBundlePackageType="APPL", CFBundleVersion="25.1", LSUIElement=True,
                    NSHighResolutionCapable=True)
        (contents / "Info.plist").write_bytes(plistlib.dumps(info))
        # Локальная подпись для проверки сборки на своём Mac.
        subprocess.run(["/usr/bin/codesign", "--sign", "-", "--force", bundle], check=True)
        subprocess.run(["/usr/bin/codesign", "--verify", "--deep", "--strict", bundle], check=True)
        bundle.rename(output)
    return output / "Contents" / "MacOS" / "ami-desktop"


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path, default=ROOT / "dist/AMI.app")
    print(build(parser.parse_args().output))
