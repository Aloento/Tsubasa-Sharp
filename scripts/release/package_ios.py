#!/usr/bin/env python3
"""Package a built iOS .app bundle as an ad-hoc signed, self-signed IPA.

Input: the .app directory produced by `dotnet publish` for net11.0-ios (ios-arm64)
with the iOS workload installed on a macOS host. The bundle must already be
code-signed with the ad-hoc identity (codesign --force --sign -, no provisioning
profile, no Apple Developer account); this script verifies that signature and
packs the bundle as Payload/TsubasaSharp.App.app inside the IPA zip.

Output: tsubasa-sharp-ios-<version>-selfsigned.ipa and its .sha256 sidecar.
An ad-hoc signature is not a distribution signature: stock devices may refuse to
install it without re-signing with the user's own identity or a sideload tool.
"""
from __future__ import annotations

import argparse
import plistlib
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

from archive_utils import make_zip_from_dir, verify_sha256_sidecar, write_sha256_sidecar
from package_cli import PackagingError
from package_desktop import APP_BINARY, APP_DISPLAY_NAME, BUNDLE_ID
from release_schema import is_release_version

IPA_APP_NAME = "TsubasaSharp.App.app"
IPA_PREFIX = "Payload/" + IPA_APP_NAME + "/"
EXTENSION_BUNDLE_NAME = "TsubasaSharp.App.iOS.Extension.appex"
EXTENSION_BUNDLE_ID = BUNDLE_ID + ".PacketTunnel"
EXTENSION_POINT_ID = "com.apple.networkextension.packet-tunnel"
EXTENSION_PRINCIPAL_CLASS = "TsubasaPacketTunnelProvider"
MACHO_MAGICS = (b"\xcf\xfa\xed\xfe", b"\xce\xfa\xed\xfe")


def _verify_signature(app: Path) -> None:
    if sys.platform != "darwin":
        raise PackagingError("packaging an iOS IPA requires a macOS host with codesign")
    if shutil.which("codesign") is None:
        raise PackagingError("required macOS tool is not on PATH: codesign")
    verify = subprocess.run(
        ["codesign", "--verify", "--deep", "--strict", "--verbose=2", str(app)],
        capture_output=True, text=True, check=False,
    )
    if verify.returncode != 0:
        detail = (verify.stderr or verify.stdout or "").strip()[:2000]
        raise PackagingError(f"codesign verification failed for {app.name}: {detail}")
    info = subprocess.run(["codesign", "-d", "--verbose=2", str(app)], capture_output=True, text=True, check=False)
    if info.returncode != 0:
        raise PackagingError(f"cannot read the signature of {app.name}: {(info.stderr or info.stdout).strip()[:1000]}")
    details = (info.stderr or "") + (info.stdout or "")
    if "Signature=adhoc" not in details:
        raise PackagingError("the iOS app is not ad-hoc signed (expected Signature=adhoc); this pipeline ships only the self-signed/adhoc IPA")
    print("codesign: ad-hoc signature verified")


def _check_app(app: Path, version: str) -> None:
    if app.is_symlink() or not app.is_dir():
        raise PackagingError(f"iOS app bundle does not exist: {app}")
    plist_path = app / "Info.plist"
    if not plist_path.is_file():
        raise PackagingError(f"iOS app bundle has no Info.plist: {app}")
    try:
        info = plistlib.loads(plist_path.read_bytes())
    except Exception as exc:  # plistlib raises several parser-specific classes
        raise PackagingError(f"cannot parse {plist_path.name}: {exc}") from exc
    if info.get("CFBundleIdentifier") != BUNDLE_ID:
        raise PackagingError(f"unexpected CFBundleIdentifier: {info.get('CFBundleIdentifier')!r} (expected {BUNDLE_ID})")
    if info.get("CFBundleDisplayName") != APP_DISPLAY_NAME:
        raise PackagingError(f"unexpected CFBundleDisplayName: {info.get('CFBundleDisplayName')!r} (expected {APP_DISPLAY_NAME})")
    if info.get("CFBundleShortVersionString") != version:
        raise PackagingError(
            f"Info.plist CFBundleShortVersionString {info.get('CFBundleShortVersionString')!r} does not match {version}"
        )
    executable_name = info.get("CFBundleExecutable")
    if not isinstance(executable_name, str) or not executable_name:
        raise PackagingError("Info.plist has no CFBundleExecutable")
    if executable_name != APP_BINARY:
        raise PackagingError(f"unexpected CFBundleExecutable: {executable_name!r} (expected {APP_BINARY})")
    executable = app / executable_name
    if executable.is_symlink() or not executable.is_file():
        raise PackagingError(f"iOS app bundle has no executable named {executable_name}")
    if executable.read_bytes()[:4] not in MACHO_MAGICS:
        raise PackagingError(f"{executable_name} is not a little-endian Mach-O binary")
    if not (app / "Assets.car").exists() and not (app / "AppIcon60x60@2x.png").exists():
        print("note: no compiled asset catalog (Assets.car) found in the app bundle; the icon may be missing")
    _check_extension(app, version, str(info.get("CFBundleVersion", "")))


def _check_extension(app: Path, version: str, build_version: str) -> None:
    extension = app / "PlugIns" / EXTENSION_BUNDLE_NAME
    if extension.is_symlink() or not extension.is_dir():
        raise PackagingError(
            f"iOS app bundle has no embedded {EXTENSION_BUNDLE_NAME}; the packet-tunnel extension was not packaged"
        )
    plist_path = extension / "Info.plist"
    if not plist_path.is_file():
        raise PackagingError(f"iOS app extension has no Info.plist: {plist_path}")
    try:
        ext_info = plistlib.loads(plist_path.read_bytes())
    except Exception as exc:
        raise PackagingError(f"cannot parse extension Info.plist: {exc}") from exc
    if ext_info.get("CFBundleIdentifier") != EXTENSION_BUNDLE_ID:
        raise PackagingError(
            f"unexpected extension CFBundleIdentifier: {ext_info.get('CFBundleIdentifier')!r} (expected {EXTENSION_BUNDLE_ID})"
        )
    if ext_info.get("CFBundleShortVersionString") != version:
        raise PackagingError(
            f"extension CFBundleShortVersionString {ext_info.get('CFBundleShortVersionString')!r} does not match {version}"
        )
    if str(ext_info.get("CFBundleVersion", "")) != build_version:
        raise PackagingError(
            f"extension CFBundleVersion {ext_info.get('CFBundleVersion')!r} does not match the app build {build_version!r}"
        )
    extension_section = ext_info.get("NSExtension")
    if not isinstance(extension_section, dict):
        raise PackagingError("extension Info.plist has no NSExtension dictionary")
    if extension_section.get("NSExtensionPointIdentifier") != EXTENSION_POINT_ID:
        raise PackagingError(
            "extension NSExtensionPointIdentifier is not " + EXTENSION_POINT_ID
        )
    if extension_section.get("NSExtensionPrincipalClass") != EXTENSION_PRINCIPAL_CLASS:
        raise PackagingError(
            "extension NSExtensionPrincipalClass is not " + EXTENSION_PRINCIPAL_CLASS
        )
    ext_executable = ext_info.get("CFBundleExecutable")
    if not isinstance(ext_executable, str) or not ext_executable:
        raise PackagingError("extension Info.plist has no CFBundleExecutable")
    ext_binary = extension / ext_executable
    if ext_binary.is_symlink() or not ext_binary.is_file():
        raise PackagingError(f"iOS app extension has no executable named {ext_executable}")
    if ext_binary.read_bytes()[:4] not in MACHO_MAGICS:
        raise PackagingError(f"{ext_executable} is not a little-endian Mach-O binary")


def package_ios(
    *,
    app_dir: str | Path,
    version: str,
    output_dir: str | Path,
    commit: str = "unknown",
    verify_signature: bool = True,
) -> Path:
    if not is_release_version(version):
        raise PackagingError(f"version must be strict SemVer without build metadata and at most 64 characters: {version!r}")
    if sys.platform != "darwin":
        raise PackagingError("packaging an iOS IPA requires a macOS host with codesign")
    app = Path(app_dir)
    _check_app(app, version)
    if verify_signature:
        _verify_signature(app)
    out = Path(output_dir)
    out.mkdir(parents=True, exist_ok=True)
    archive = out / f"tsubasa-sharp-ios-{version}-selfsigned.ipa"
    for item in app.rglob("*"):
        if item.is_symlink():
            raise PackagingError(f"symbolic links in the iOS app bundle are not supported: {item.relative_to(app)}")
    with tempfile.TemporaryDirectory(prefix="tsubasa-ios-package-", dir=str(out)) as temporary:
        # make_zip_from_dir prefixes every member with Payload/TsubasaSharp.App.app/.
        make_zip_from_dir(app, archive, prefix=IPA_PREFIX)
    digest = write_sha256_sidecar(archive)
    verify_sha256_sidecar(archive)
    print(f"packaged iOS IPA: {archive} sha256={digest}")
    return archive


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--app-dir", required=True)
    parser.add_argument("--version", required=True)
    parser.add_argument("--output-dir", required=True)
    parser.add_argument("--commit", default="unknown")
    parser.add_argument("--skip-signature-check", action="store_true", help="skip codesign verification (local experiments only)")
    args = parser.parse_args(argv)
    try:
        package_ios(
            app_dir=args.app_dir, version=args.version, output_dir=args.output_dir,
            commit=args.commit, verify_signature=not args.skip_signature_check,
        )
    except (OSError, PackagingError, ValueError) as exc:
        print(f"package ios: FAIL: {exc}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
