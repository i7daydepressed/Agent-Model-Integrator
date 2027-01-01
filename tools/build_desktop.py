"""Собрать локальное приложение AMI для Mac без установки и автозапуска."""

import argparse
from datetime import datetime, timezone
from pathlib import Path
import platform
import plistlib
import re
import shutil
import subprocess
import tempfile
from xml.parsers.expat import ExpatError

ROOT = Path(__file__).resolve().parents[1]
DESKTOP_ID = "local.ami.desktop"
BUNDLE_VERSION = "26.0.1"
BUILD = "0.2.0-dev.024.4.1"


def publish(project, output, *, local_keychain=False):
    subprocess.run([
        "dotnet", "publish", project, "-c", "Release", "-r", "osx-arm64",
        f"-p:AmiLocalKeychain={str(local_keychain).lower()}",
        f"-p:InformationalVersion={BUILD}", "-p:IncludeSourceRevisionInInformationalVersion=false",
        "--self-contained", "true", "--nologo", "-p:DebugType=None", "-p:PublishSingleFile=true", "-o", output,
    ], cwd=ROOT, check=True)


def sign(target, identity, entitlements=None):
    command = ["/usr/bin/codesign", "--force", "--sign", identity]
    if entitlements is not None:
        command.extend(["--entitlements", entitlements])
    subprocess.run([*command, target], check=True)


def build_owner(output: Path):
    output = output.absolute()
    output.parent.mkdir(parents=True, exist_ok=True)
    subprocess.run([
        "/usr/bin/xcrun", "swiftc", "-swift-version", "5", "-target", "arm64-apple-macos12.0",
        "-warnings-as-errors", "-O", "-emit-library", "-module-name", "AmiOwner",
        "-Xlinker", "-install_name", "-Xlinker", "@rpath/libAmiOwner.dylib",
        ROOT / "Desktop/KeyOwner.swift", "-o", output,
    ], cwd=ROOT, check=True)


def build_libraries(directory, identity):
    # оба процесса загружают мост из каталога своего исполняемого файла
    build_owner(directory / "libAmiOwner.dylib")
    for library in sorted(directory.glob("*.dylib")):
        sign(library, identity)


def signing_identity(identity, helper_id, profile, entitlements):
    if all(value is None for value in (identity, helper_id, profile, entitlements)):
        return "-"
    if not identity or identity.strip() in ("", "-") or not helper_id or profile is None:
        raise SystemExit("Укажите вместе --sign, --helper-id и --helper-profile. Подпись ad hoc не подходит.")
    if helper_id == DESKTOP_ID or not re.fullmatch(r"[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)+", helper_id):
        raise SystemExit("Для службы нужен отдельный идентификатор приложения.")
    if not profile.is_file() or (entitlements is not None and not entitlements.is_file()):
        raise SystemExit("Проверьте файлы профиля и прав службы.")
    return identity


def prepare_helper(helper, helper_id, profile, entitlements, rights_file):
    # профиль относится к исполняемому файлу службы, который обращается к Keychain
    # https://developer.apple.com/documentation/technotes/tn3137-on-mac-keychains
    contents = helper / "Contents"
    contents.mkdir(parents=True)
    info = dict(CFBundleExecutable="ami", CFBundleName="AMIService", CFBundleIdentifier=helper_id,
                CFBundlePackageType="APPL", CFBundleVersion=BUNDLE_VERSION,
                CFBundleShortVersionString=BUILD.split("-")[0], AMIBuild=BUILD, LSUIElement=True)
    (contents / "Info.plist").write_bytes(plistlib.dumps(info))
    embedded = contents / "embedded.provisionprofile"
    shutil.copyfile(profile, embedded)

    # из разрешенных профилем прав берем только идентификаторы службы и команды
    # https://developer.apple.com/documentation/technotes/tn3125-inside-code-signing-provisioning-profiles
    decoded = subprocess.run(["/usr/bin/security", "cms", "-D", "-i", embedded], capture_output=True)
    if decoded.returncode:
        raise SystemExit("Не удалось проверить профиль службы.")
    try:
        data = plistlib.loads(decoded.stdout)
        allowed = data["Entitlements"]
        app_id = allowed["com.apple.application-identifier"]
        team = allowed["com.apple.developer.team-identifier"]
        expires = data["ExpirationDate"]
        rights = plistlib.loads(entitlements.read_bytes()) if entitlements is not None else {}
    except (KeyError, TypeError, ValueError, plistlib.InvalidFileException, ExpatError):
        raise SystemExit("Неверный формат профиля или файла прав службы.") from None
    if not isinstance(expires, datetime) or expires.replace(tzinfo=timezone.utc) <= datetime.now(timezone.utc):
        raise SystemExit("У профиля службы нет действующего срока.")
    if not isinstance(app_id, str) or not isinstance(team, str) or not team or not isinstance(rights, dict):
        raise SystemExit("Проверьте идентификаторы в профиле и права службы.")
    prefix, _, pattern = app_id.partition(".")
    if not prefix or not (pattern == helper_id or pattern.endswith("*") and helper_id.startswith(pattern[:-1])):
        raise SystemExit("Профиль не разрешает указанный идентификатор службы.")
    required = {"com.apple.application-identifier": f"{prefix}.{helper_id}", "com.apple.developer.team-identifier": team}
    for name, value in required.items():
        if rights.setdefault(name, value) != value:
            raise SystemExit("Идентификаторы в файле прав не соответствуют профилю службы.")
    rights_file.write_bytes(plistlib.dumps(rights))
    return team


def sign_helper(helper, identity, rights, team):
    # codesign ожидает в MacOS исполняемый код, GatewaySettings.Load ищет JSON рядом с ami
    # https://developer.apple.com/documentation/bundleresources/placing-content-in-a-bundle
    contents = helper / "Contents"
    resources = contents / "Resources"
    resources.mkdir()
    for path in (contents / "MacOS").glob("*.json"):
        path.rename(resources / path.name)
        path.symlink_to(Path("../Resources") / path.name)
    sign(helper, identity, rights)
    signed = subprocess.run(["/usr/bin/codesign", "-dv", helper], check=True, capture_output=True)
    if f"TeamIdentifier={team}".encode() not in signed.stderr.splitlines():
        raise SystemExit("Подпись и профиль службы относятся к разным командам.")


def build(output, *, identity=None, helper_id=None, helper_profile=None, helper_entitlements=None):
    if platform.system() != "Darwin" or platform.machine() != "arm64":
        raise SystemExit("Для этой сборки нужен Mac на Apple Silicon.")
    identity = signing_identity(identity, helper_id, helper_profile, helper_entitlements)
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
        service = resources / "Service"
        if identity != "-":
            helper = contents / "Helpers/AMIService.app"
            service = helper / "Contents/MacOS"
            rights = Path(stage) / "service-entitlements.plist"
            team = prepare_helper(helper, helper_id, helper_profile, helper_entitlements, rights)

        publish("Desktop/Ami.Desktop.csproj", binary)
        for icon_name in ("AMI.png", "AMI-menu-bar.png"):
            (binary / icon_name).rename(resources / icon_name)
        publish("AgentModelIntegrator.csproj", service, local_keychain=identity == "-")
        build_libraries(binary, identity)
        build_libraries(service, identity)
        if identity == "-":
            sign(service / "ami", identity)
        else:
            sign_helper(helper, identity, rights, team)

        icon = resources / "AMI.icns"
        subprocess.run(["/usr/bin/sips", "-s", "format", "icns",
                        ROOT / "docs/AMI-monochrome-v3.svg", "--out", icon], check=True)
        info = dict(CFBundleExecutable="ami-desktop", CFBundleIconFile=icon.name,
                    CFBundleName="Agent Model Integrator", CFBundleIdentifier=DESKTOP_ID,
                    CFBundlePackageType="APPL", CFBundleVersion=BUNDLE_VERSION,
                    CFBundleShortVersionString=BUILD.split("-")[0], AMIBuild=BUILD, LSUIElement=False,
                    NSHighResolutionCapable=True)
        (contents / "Info.plist").write_bytes(plistlib.dumps(info))
        # подписываем внешнее приложение после всех вложенных компонентов
        # https://developer.apple.com/documentation/xcode/creating-distribution-signed-code-for-the-mac
        sign(bundle, identity)
        subprocess.run(["/usr/bin/codesign", "--verify", "--deep", "--strict", bundle], check=True)
        bundle.rename(output)
    return output / "Contents" / "MacOS" / "ami-desktop"


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--output", type=Path, default=ROOT / "dist/AMI.app")
    parser.add_argument("--sign", dest="identity", help="Подпись приложения и службы. Без параметров подписи — локальный стенд.")
    parser.add_argument("--helper-id", help="Идентификатор приложения AMIService в профиле службы.")
    parser.add_argument("--helper-profile", type=Path, help="Профиль macOS для службы.")
    parser.add_argument("--helper-entitlements", type=Path, help="Дополнительные права службы в формате plist.")
    print(build(**vars(parser.parse_args())))
