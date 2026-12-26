#!/usr/bin/env python3
"""Assemble the Tsubasa-Sharp GitHub Release payload from workflow job artifacts.

Input layout (as downloaded by actions/download-artifact with pattern release-*):
  release-cli-<rid>/tsubasa-sharp-<version>-<rid>.zip|tar.gz(+.sha256)   rid in CLI_RIDS
  release-desktop-<rid>/tsubasa-sharp-client-<version>-<rid>.zip|tar.gz(+.sha256)
  release-android/tsubasa-sharp-android-<version>-universal.apk(+.sha256, .cert.pem, .cert.der)
  release-android/android-signing.json, signing-info.txt, apksigner-verify.txt
  release-ios/tsubasa-sharp-ios-<version>-selfsigned.ipa(+.sha256)
  release-ios-applesigned/tsubasa-sharp-ios-<version>-applesigned.ipa(+.sha256)
  release-ios-applesigned/ios-signing.json

Output: every release asset (5 server CLI archives, 5 desktop client archives,
Android universal APK + signing evidence, the ad-hoc signed iOS IPA and (when the
Apple Developer signing secrets are configured) the Apple Developer-signed iOS IPA
with its signing evidence, bilingual server
install scripts, release tools zip, signed Rollout manifest for the Linux x64
server tarball, signed update feed, public key, unsigned release summary,
SIGNING.txt, README.txt, RELEASE-NOTES.md and SHA256SUMS).

Signing key: RELEASE_SIGNING_KEY_PEM holds a P-256 private key PEM (PKCS#8 or
SEC1). When it is absent an ephemeral demo key is generated for this run; the
private key is never written to disk or printed.
"""
from __future__ import annotations

import argparse
import json
import os
import plistlib
import re
import shutil
import sys
import tarfile
import tempfile
import zipfile
from datetime import datetime, timezone
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

from archive_utils import (
    ArchiveError, make_zip_from_dir, sha256_file, verify_sha256_sidecar,
    verify_sha256sums, write_sha256_sidecar, write_sha256sums,
)
from canonical_json import document_text
from package_cli import PackagingError, WINDIVERT_RID, WINDIVERT_RUNTIME_FILES, WINTUN_MEMBERS, verify_wintun_payload
from p256 import P256Error, PrivateKey, generate_private_key, load_private_key, spki_sha256
from release_schema import (
    SCHEMA_MANIFEST, SCHEMA_RELEASE_BUNDLE, SCHEMA_VERSION, SIGNATURE_ALGORITHM,
    SchemaError, is_release_version, validate_channel, validate_iso_utc, validate_key_id,
    validate_release_bundle,
)
from rollout_manifest import (
    DEFAULT_KEY_ENV, DEFAULT_KEY_ID_ENV, normalize_pem_from_env, sign_manifest_document,
    verify_manifest_document,
)
from update_feed import build_update_feed, sign_update_feed, verify_feed
import ios_sign

CLI_RIDS = ("win-x64", "win-arm64", "linux-x64", "linux-arm64", "osx-arm64")
DESKTOP_RIDS = ("win-x64", "win-arm64", "linux-x64", "linux-arm64", "osx-arm64")
ANDROID_ABIS = ("arm64-v8a", "x86_64")
IOS_RID = "ios-arm64"
IOS_BUNDLE_ID = "io.github.aloento.tsubasharp"
IOS_SIGNING_EVIDENCE = ios_sign.EVIDENCE_FILENAME
IOS_APPLE_SIGNED_INPUT = "release-ios-applesigned"
INSTALLER_FILES = (
    "install-server-en.ps1", "install-server-zh-CN.ps1",
    "install-server-en.sh", "install-server-zh-CN.sh",
)
# Release-root one-click entry scripts. They verify and download an archive, then run the
# bundled installer; the four server-wrapper asset names above stay unchanged.
BOOTSTRAP_FILES = (
    "install.ps1", "install.sh", "install.zsh", "install-server.zsh",
)
MODE_PROVIDED = "provided-key"
MODE_DEMO = "ephemeral-demo"
PUBLIC_KEY_FILE = "release-signing-public.pem"
ROLLOUT_FILE = "rollout-manifest-linux-x64.json"
FEED_FILE = "update-feed.json"
BUNDLE_FILE = "release-manifest.json"
NOTES_FILE = "RELEASE-NOTES.md"

REPO_ROOT = Path(__file__).resolve().parents[2]
PACKAGING_DIR = REPO_ROOT / "packaging"
VERIFIER_FILES = (
    "p256.py", "canonical_json.py", "release_schema.py", "signing.py",
    "archive_utils.py", "rollout_manifest.py", "update_feed.py",
)

_COMMIT_RE = re.compile(r"^[0-9a-f]{7,40}$")


class ReleaseError(RuntimeError):
    pass


def utc_now() -> str:
    return datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


def _platform_for(rid: str) -> str:
    if rid.startswith("win-"):
        return "windows"
    if rid.startswith("linux-"):
        return "linux"
    if rid.startswith("osx-"):
        return "macos"
    raise ReleaseError(f"no release platform for RID {rid!r}")


def cli_archive_name(version: str, rid: str) -> str:
    extension = "zip" if rid.startswith("win-") else "tar.gz"
    return f"tsubasa-sharp-{version}-{rid}.{extension}"


def desktop_archive_name(version: str, rid: str) -> str:
    extension = "zip" if rid.startswith("win-") else "tar.gz"
    return f"tsubasa-sharp-client-{version}-{rid}.{extension}"


def android_apk_name(version: str) -> str:
    return f"tsubasa-sharp-android-{version}-universal.apk"


def android_certificate_names(version: str) -> tuple[str, str]:
    base = f"tsubasa-sharp-android-{version}-universal"
    return base + ".cert.pem", base + ".cert.der"


def ios_ipa_name(version: str) -> str:
    return f"tsubasa-sharp-ios-{version}-selfsigned.ipa"


def ios_applesigned_ipa_name(version: str) -> str:
    return f"tsubasa-sharp-ios-{version}-applesigned.ipa"


def _prepare_output_dir(output_dir: str | Path) -> Path:
    out = Path(output_dir)
    if out.is_symlink():
        raise ReleaseError(f"output directory must not be a symbolic link: {out}")
    if out.exists():
        if not out.is_dir():
            raise ReleaseError(f"output path exists and is not a directory: {out}")
        resolved = out.resolve()
        if resolved.parent == resolved:
            raise ReleaseError("refusing to clear a filesystem root as the release output directory")
        shutil.rmtree(resolved)
    out.mkdir(parents=True, exist_ok=True)
    return out


def _require_file(path: Path) -> Path:
    if path.is_symlink() or not path.is_file():
        raise ReleaseError(f"required release input is missing: {path}")
    return path


def _load_json(path: Path) -> dict:
    try:
        return json.loads(path.read_text(encoding="utf-8"))
    except (OSError, ValueError) as exc:
        raise ReleaseError(f"cannot read JSON from {path}: {exc}") from exc


def _archive_members(path: Path) -> set[str]:
    if path.name.endswith(".zip"):
        with zipfile.ZipFile(path) as bundle:
            return {info.filename for info in bundle.infolist() if not info.is_dir()}
    with tarfile.open(path, "r:gz") as bundle:
        return {member.name for member in bundle.getmembers() if member.isfile()}


def _archive_read(path: Path, member: str) -> bytes:
    if path.name.endswith(".zip"):
        with zipfile.ZipFile(path) as bundle:
            return bundle.read(member)
    with tarfile.open(path, "r:gz") as bundle:
        handle = bundle.extractfile(member)
        if handle is None:
            raise ReleaseError(f"{path.name} has no readable member {member}")
        with handle:
            return handle.read()


def _check_version_member(path: Path, version: str) -> None:
    try:
        value = _archive_read(path, "VERSION").decode("utf-8").strip()
    except (KeyError, UnicodeDecodeError) as exc:
        raise ReleaseError(f"{path.name} has no usable VERSION file: {exc}") from exc
    if value != version:
        raise ReleaseError(f"{path.name} VERSION is {value!r}, expected {version!r}")


def _validate_wintun_in_archive(rid: str, path: Path, names: set[str], prefix: str = "") -> None:
    """Verify the pinned Wintun payload inside a release archive ("" prefix = archive root)."""
    if not rid.startswith("win-"):
        present = [prefix + member for member in WINTUN_MEMBERS if prefix + member in names]
        if present:
            raise ReleaseError(f"non-Windows archive {path.name} must not contain Wintun files: {', '.join(present)}")
        return
    with tempfile.TemporaryDirectory(prefix="tsubasa-wintun-check-") as temporary:
        root = Path(temporary)
        (root / "wintun").mkdir()
        for member in WINTUN_MEMBERS:
            name = prefix + member
            if name not in names:
                raise ReleaseError(f"archive {path.name} is missing {name}")
            (root / member).write_bytes(_archive_read(path, name))
        try:
            verify_wintun_payload(root, rid)
        except PackagingError as exc:
            raise ReleaseError(f"archive {path.name}: {exc}") from exc


def _validate_cli_archive(rid: str, path: Path, version: str) -> None:
    names = _archive_members(path)
    required = {"VERSION", "SHA256SUMS"}
    if rid.startswith("win-"):
        required |= {"tsubasa-sharp.exe", "gvisor-helper.exe", "wintun.dll", "wintun/LICENSE.txt", "wintun/PROVENANCE.txt", "install-server.ps1", "uninstall-server.ps1", "README.txt", "BUILD-INFO.txt"}
        if rid == WINDIVERT_RID:
            required |= set(WINDIVERT_RUNTIME_FILES)
    elif rid.startswith("linux-"):
        required |= {"tsubasa-sharp", "gvisor-helper", "install.sh", "uninstall.sh", "tsubasa-sharp.service"}
    else:
        required |= {"tsubasa-sharp", "gvisor-helper", "BUILD-INFO.txt"}
    missing = required - names
    if missing:
        raise ReleaseError(f"server archive {path.name} is missing: " + ", ".join(sorted(missing)))
    _check_version_member(path, version)
    if "BUILD-INFO.txt" in names:
        info = _archive_read(path, "BUILD-INFO.txt").decode("utf-8", "replace")
        if "runtime=NativeAOT" not in info:
            raise ReleaseError(f"server archive {path.name} is not recorded as a NativeAOT build")
    _validate_wintun_in_archive(rid, path, names)


def _validate_client_archive(rid: str, path: Path, version: str) -> None:
    names = _archive_members(path)
    required = {"VERSION", "SHA256SUMS", "BUILD-INFO.txt", "README.txt"}
    if rid.startswith("win-"):
        required |= {
            "app/TsubasaSharp.App.Avalonia.exe", "app/gvisor-helper.exe", "cli/tsubasa-sharp.exe", "cli/gvisor-helper.exe",
            "app/wintun.dll", "app/wintun/LICENSE.txt", "app/wintun/PROVENANCE.txt",
            "cli/wintun.dll", "cli/wintun/LICENSE.txt", "cli/wintun/PROVENANCE.txt",
            "install.ps1", "uninstall.ps1",
        }
        if rid == WINDIVERT_RID:
            required |= {"app/" + name for name in WINDIVERT_RUNTIME_FILES}
            required |= {"cli/" + name for name in WINDIVERT_RUNTIME_FILES}
    elif rid.startswith("osx-"):
        required |= {
            "TsubasaSharp.app/Contents/Info.plist",
            "TsubasaSharp.app/Contents/MacOS/TsubasaSharp.App.Avalonia",
            "TsubasaSharp.app/Contents/MacOS/gvisor-helper",
            "cli/tsubasa-sharp", "cli/gvisor-helper", "install.zsh", "uninstall.zsh",
        }
    else:
        required |= {"TsubasaSharp.App.Avalonia", "gvisor-helper", "cli/tsubasa-sharp", "cli/gvisor-helper", "install.sh", "uninstall.sh"}
    missing = required - names
    if missing:
        raise ReleaseError(f"client archive {path.name} is missing: " + ", ".join(sorted(missing)))
    _check_version_member(path, version)
    info = _archive_read(path, "BUILD-INFO.txt").decode("utf-8", "replace")
    if "runtime=CoreCLR self-contained" not in info:
        raise ReleaseError(f"client archive {path.name} is not a self-contained CoreCLR build")
    _validate_wintun_in_archive(rid, path, names, "app/")
    _validate_wintun_in_archive(rid, path, names, "cli/")
    if rid.startswith("osx-"):
        plist = plistlib.loads(_archive_read(path, "TsubasaSharp.app/Contents/Info.plist"))
        if plist.get("CFBundleIdentifier") != IOS_BUNDLE_ID:
            raise ReleaseError(f"macOS client archive {path.name} has an unexpected bundle identifier")
        if plist.get("CFBundleShortVersionString") != version:
            raise ReleaseError(f"macOS client archive {path.name} has an unexpected short version")


def _validate_ios_ipa(path: Path, version: str) -> None:
    prefix = "Payload/TsubasaSharp.App.app/"
    with zipfile.ZipFile(path) as bundle:
        names = set(bundle.namelist())
        plist_name = prefix + "Info.plist"
        if plist_name not in names:
            raise ReleaseError(f"{path.name} is not an IPA with Payload/TsubasaSharp.App.app/Info.plist")
        info = plistlib.loads(bundle.read(plist_name))
    if info.get("CFBundleIdentifier") != IOS_BUNDLE_ID:
        raise ReleaseError(f"{path.name} has an unexpected CFBundleIdentifier")
    if info.get("CFBundleShortVersionString") != version:
        raise ReleaseError(f"{path.name} has an unexpected CFBundleShortVersionString")
    executable = info.get("CFBundleExecutable")
    if not isinstance(executable, str) or prefix + executable not in names:
        raise ReleaseError(f"{path.name} is missing its CFBundleExecutable")
    ext_prefix = prefix + "PlugIns/TsubasaSharp.App.iOS.Extension.appex/"
    ext_plist_name = ext_prefix + "Info.plist"
    if ext_plist_name not in names:
        raise ReleaseError(f"{path.name} is missing its embedded packet-tunnel extension")
    with zipfile.ZipFile(path) as bundle:
        ext_info = plistlib.loads(bundle.read(ext_plist_name))
    if ext_info.get("CFBundleIdentifier") != IOS_BUNDLE_ID + ".PacketTunnel":
        raise ReleaseError(f"{path.name} has an unexpected extension CFBundleIdentifier")
    if ext_info.get("CFBundleShortVersionString") != version:
        raise ReleaseError(f"{path.name} has an unexpected extension CFBundleShortVersionString")
    ext_section = ext_info.get("NSExtension")
    if not isinstance(ext_section, dict) or ext_section.get("NSExtensionPointIdentifier") != "com.apple.networkextension.packet-tunnel":
        raise ReleaseError(f"{path.name} extension is not a packet-tunnel provider")
    ext_executable = ext_info.get("CFBundleExecutable")
    if not isinstance(ext_executable, str) or ext_prefix + ext_executable not in names:
        raise ReleaseError(f"{path.name} is missing its extension CFBundleExecutable")


def _validate_ios_apple_evidence(document: dict, *, version: str, ipa: str, ipa_sha256: str) -> dict:
    try:
        return ios_sign.validate_apple_evidence(document, version=version, ipa=ipa, ipa_sha256=ipa_sha256)
    except ios_sign.IOSSigningError as exc:
        raise ReleaseError(f"{IOS_SIGNING_EVIDENCE} is invalid: {exc}") from exc


def _select_signing_key() -> tuple[PrivateKey, str, str]:
    raw_key = os.environ.get(DEFAULT_KEY_ENV, "")
    key_id_env = os.environ.get(DEFAULT_KEY_ID_ENV, "").strip()
    if raw_key.strip():
        try:
            key = load_private_key(normalize_pem_from_env(raw_key))
        except P256Error as exc:
            raise ReleaseError(f"{DEFAULT_KEY_ENV} does not contain a usable P-256 private key: {exc}") from exc
        if not key_id_env:
            raise ReleaseError(
                f"{DEFAULT_KEY_ID_ENV} is required when {DEFAULT_KEY_ENV} is configured; refusing to assign an undocumented default key id"
            )
        key_id = key_id_env
        mode = MODE_PROVIDED
    else:
        if key_id_env:
            raise ReleaseError(
                f"{DEFAULT_KEY_ID_ENV} is set but {DEFAULT_KEY_ENV} is missing; refusing to label an ephemeral demo key"
            )
        key = generate_private_key()
        key_id = MODE_DEMO
        mode = MODE_DEMO
    validate_key_id(key_id)
    return key, key_id, mode


def _asset(platform: str, kind: str, path: Path, *, rid: str | None = None, abis: tuple[str, ...] | list[str] | None = None) -> dict:
    record: dict = {
        "platform": platform,
        "kind": kind,
        "file": path.name,
        "sha256": sha256_file(path),
        "size": path.stat().st_size,
    }
    if rid is not None:
        record["rid"] = rid
    if abis is not None:
        record["abis"] = list(abis)
    return record


def _signing_text(
    *, version: str, commit: str, mode: str, key_id: str, public_sha: str, android: dict,
    ios_apple: dict | None = None,
) -> str:
    lines = [
        f"Tsubasa-Sharp {version} (commit {commit}) — signing record",
        "=" * 72,
        "",
        f"Release signing mode: {mode}",
        f"Release signing key id: {key_id}",
        f"Release public key file: {PUBLIC_KEY_FILE}",
        f"Release public key SPKI DER SHA-256: {public_sha}",
        f"Signature algorithm: {SIGNATURE_ALGORITHM} (ECDSA P-256 over SHA-256, low-S, canonical JSON payload without signature)",
        "",
        "Signed (verify with the public key above):",
        f"  {ROLLOUT_FILE} — Rollout release manifest for the linux-x64 CLI tarball",
        f"  {FEED_FILE} — signed auto-update feed (tsubasa.update-feed v1; CLI and desktop Settings verify/stage only, no automatic install)",
        "",
        "Not signed by the release key:",
        f"  {BUNDLE_FILE} — unsigned summary (version, commit, artifacts, hashes); integrity only via SHA256SUMS",
        "  SHA256SUMS and per-archive .sha256 files — integrity metadata, not a signature",
        "  Windows PE binaries — NOT Authenticode signed; SmartScreen may warn",
        "  macOS TsubasaSharp.app — ad-hoc codesign only; not Developer ID signed or notarized",
        "  Linux archives — no GPG or minisign detached signature",
        "",
        "Android APK:",
        "  Signing mode: " + str(android["mode"]) + (" (self-signed demo keystore generated inside the CI job)" if android["mode"] == MODE_DEMO else " (keystore from repository secrets)"),
        f"  Signer certificate SHA-256: {android['certSha256']}",
        f"  Signer certificate fingerprint: {android['certSha256Fingerprint']}",
        "  Verification evidence: apksigner-verify.txt, android-signing.json",
        "  The keystore and its passwords are not part of this bundle.",
        "",
        "iOS IPA:",
        "  The IPA is code-signed with the ad-hoc identity (codesign --force --sign -).",
        "  There is no Apple Developer account, provisioning profile or notarization involved.",
        "  Stock devices may refuse the IPA; re-sign with your own identity or use a sideload tool.",
        "  The IPA embeds a Network Extension packet-tunnel provider and app-side profile bridge.",
        "  Ad-hoc signing cannot activate that extension on a stock device. Tunnel use requires",
        "  re-signing both the app and PlugIns/*.appex with an Apple Developer team, App IDs,",
        "  provisioning profiles and entitlements for Network Extensions and the shared App Group.",
        "  Without that paid signing setup the IPA is limited to profile management and inspection.",
        "",
    ]
    if ios_apple is not None:
        lines += [
            "iOS Apple Developer-signed IPA (optional):",
            f"  {ios_apple['file']} is signed for Apple Developer team {ios_apple['teamId']}.",
            f"  Signing identity: {ios_apple['identity']}",
            "  The host app and the embedded PlugIns/TsubasaSharp.App.iOS.Extension.appex are signed",
            "  with their own provisioning profiles; signed entitlements grant Network Extensions",
            "  (packet-tunnel-provider) and the shared App Group.",
            "  Verification evidence: ios-signing.json (codesign verification, signed entitlements and",
            "  embedded provisioning profiles for both bundles).",
            "  The ad-hoc self-signed IPA above is still included. Neither IPA is notarized or submitted",
            "  to the App Store. Tunnel activation on a device depends on the Apple team's capabilities",
            "  and is not runtime-validated by this release pipeline.",
            "",
        ]
    if mode == MODE_DEMO:
        lines += [
            "WARNING — EPHEMERAL DEMO RELEASE KEY:",
            f"  {DEFAULT_KEY_ENV} was not configured for this run, so the signed JSON documents",
            "  use a throwaway key generated inside this job. The public key in this bundle only",
            "  proves consistency of this run; it is not a durable trust anchor. Configure GitHub",
            f"  Secrets {DEFAULT_KEY_ENV} (P-256 private key PEM) and {DEFAULT_KEY_ENV.replace('KEY_PEM', 'KEY_ID')} for",
            "  releases that clients should accept across runs.",
            "",
        ]
    if android["mode"] == MODE_DEMO:
        lines += [
            "WARNING — DEMO ANDROID SIGNING:",
            "  The APK was signed with a self-signed demo key generated inside this job. It is",
            "  installable for demonstration, but it is not a production identity: later builds",
            "  will have a different signer certificate unless ANDROID_KEYSTORE_* secrets are set,",
            "  and Android will refuse in-place updates signed by a different key.",
            "",
        ]
    lines += [
        "Repository secrets (names only; values are never written to artifacts):",
        "  RELEASE_SIGNING_KEY_PEM, RELEASE_SIGNING_KEY_ID,",
        "  ANDROID_KEYSTORE_BASE64, ANDROID_KEYSTORE_PASSWORD, ANDROID_KEY_ALIAS, ANDROID_KEY_PASSWORD",
        "  IOS_SIGNING_P12_BASE64, IOS_SIGNING_P12_PASSWORD, IOS_SIGNING_KEYCHAIN_PASSWORD, IOS_TEAM_ID,",
        "  IOS_APP_PROVISIONING_PROFILE_BASE64, IOS_EXTENSION_PROVISIONING_PROFILE_BASE64",
        "",
    ]
    return "\n".join(lines)


def _readme_text(
    *, version: str, commit: str, channel: str, published_at: str, generated_at: str,
    ios_apple: dict | None = None,
) -> str:
    lines = [
        f"Tsubasa-Sharp release {version}",
        "=" * 72,
        f"Commit: {commit}",
        f"Channel: {channel}",
        f"Published (UTC): {published_at}",
        f"Generated (UTC): {generated_at}",
        "",
        "Verify file integrity first:",
        "  Linux:   sha256sum -c SHA256SUMS",
        "  macOS:   shasum -a 256 -c SHA256SUMS",
        "  Windows: Get-FileHash -Algorithm SHA256 <file>; compare with SHA256SUMS",
        "SHA256SUMS covers every file except itself. It is integrity metadata, not a signature.",
        "",
        "Server / CLI (NativeAOT, self-contained executable):",
        f"  tsubasa-sharp-{version}-win-x64.zip, -win-arm64.zip",
        f"  tsubasa-sharp-{version}-linux-x64.tar.gz, -linux-arm64.tar.gz",
        f"  tsubasa-sharp-{version}-osx-arm64.tar.gz",
        "  Windows zips add install-server.ps1 / uninstall-server.ps1; Linux tarballs add",
        "  install.sh / uninstall.sh / tsubasa-sharp.service; the macOS tarball is CLI only.",
        "",
        "Desktop client (CoreCLR self-contained, never framework-dependent):",
        f"  tsubasa-sharp-client-{version}-win-x64.zip, -win-arm64.zip   (install.ps1, uninstall.ps1)",
        f"  tsubasa-sharp-client-{version}-osx-arm64.tar.gz               (install.zsh, uninstall.zsh)",
        f"  tsubasa-sharp-client-{version}-linux-x64.tar.gz, -linux-arm64.tar.gz (install.sh, uninstall.sh)",
        "  Windows/macOS client archives also carry cli/ next to app/ or TsubasaSharp.app.",
        "",
        "Mobile:",
        f"  {android_apk_name(version)}   signed Android universal APK",
        f"  {android_certificate_names(version)[0]} / .cert.der   APK signing certificate",
        "  apksigner-verify.txt, android-signing.json, signing-info.txt   Android signing evidence",
        f"  {ios_ipa_name(version)}   ad-hoc signed iOS IPA (no Apple Developer account)",
        "",
        "One-click installers at the release root (resolve the latest release or a pinned",
        "TSUBASA_VERSION, verify the archive against SHA256SUMS, then run the bundled installer):",
        "  install.ps1             Windows x64/arm64 desktop client (per-user, no admin)",
        "  install.sh              Linux x64/arm64 desktop client (per-user, no admin)",
        "  install.zsh             macOS arm64 desktop client (per-user, no admin)",
        "  install-server.zsh      macOS arm64 server CLI (per-user, no launchd; prints serve command)",
        "  install-server-en.ps1, install-server-zh-CN.ps1   Windows x64/arm64 server",
        "  install-server-en.sh, install-server-zh-CN.sh     Linux x64/arm64 server",
        "",
        "Manifests and verification:",
        f"  {ROLLOUT_FILE}    signed Rollout manifest for the Linux x64 CLI tarball",
        f"  {FEED_FILE}                      signed auto-update feed",
        f"  {PUBLIC_KEY_FILE}          public key for both signed documents",
        f"  {BUNDLE_FILE}             unsigned release summary: version, commit, artifacts, hashes",
        f"  release-tools-{version}.zip               stdlib-only Python verifiers and schemas",
        "  SIGNING.txt                               signing mode, scope and limitations",
        "  <archive>.sha256                          per-asset sidecar hashes",
        "",
        "Verify the signed documents (extract release-tools-<version>.zip; Python 3.10+, stdlib only)",
        "---------------------------------------------------------------------------------------",
        "  (extract the zip into a tools/ directory inside the release bundle, then cd tools)",
        "  python3 update_feed.py check --feed ../update-feed.json --public-key ../release-signing-public.pem --assets-dir .. --require-platforms windows,linux,macos,android",
        f"  python3 rollout_manifest.py verify --input ../{ROLLOUT_FILE} --public-key ../{PUBLIC_KEY_FILE} --artifact ../tsubasa-sharp-{version}-linux-x64.tar.gz",
        "",
        "Install notes",
        "-------------",
        "  Windows server: from an elevated PowerShell, irm <release>/install-server-en.ps1 | iex,",
        "    or download and run install-server-en.ps1 / install-server-zh-CN.ps1 with powershell -File.",
        "    It creates the config and installs and starts the auto-start Windows service",
        "    TsubasaSharpServer (display Tsubasa-Sharp Server) under LocalSystem.",
        "  Linux server:   curl -fsSL <release>/install-server-en.sh | sudo bash (or pipe",
        "    install-server-zh-CN.sh), or run a downloaded wrapper with sudo bash; it uses systemd",
        "    and enables tsubasa-sharp.service.",
        "  Windows client: irm <release>/install.ps1 | iex (no admin), or extract the zip and run install.ps1.",
        "  macOS client:   curl -fsSL <release>/install.zsh | zsh, or extract the tar.gz and run zsh install.zsh.",
        "  Linux client:   curl -fsSL <release>/install.sh | bash, or extract the tar.gz and run ./install.sh.",
        "  macOS server:   curl -fsSL <release>/install-server.zsh | zsh installs an arm64 CLI and config",
        "                  per-user, then prints the foreground serve command (no launchd service).",
        "  Android:        sideload the APK; trust the signer certificate in <apk>.cert.pem/.cert.der.",
        "  iOS:            the IPA is ad-hoc signed for sideloading/re-signing only; not App Store.",
        "",
        "Read SIGNING.txt before trusting this release. The update feed follows the",
        "packaging/UPDATE-CONTRACT.md contract. The CLI can verify and stage a download with an",
        "explicitly pinned --public-key/--key-id. Desktop Settings can check the official feed and stage a verified\n"
        "desktop archive with the built-in demo trust store; no automatic installer is shipped.",
        "",
    ]
    if ios_apple is not None:
        anchor = f"  {ios_ipa_name(version)}   ad-hoc signed iOS IPA (no Apple Developer account)"
        index = lines.index(anchor) + 1
        lines[index:index] = [
            f"  {ios_apple['file']}   Apple Developer-signed iOS IPA (team {ios_apple['teamId']}; signed host app + extension)",
            f"  {IOS_SIGNING_EVIDENCE}   signature, entitlements and provisioning-profile evidence for the Apple-signed IPA",
        ]
        install_anchor = "  iOS:            the IPA is ad-hoc signed for sideloading/re-signing only; not App Store."
        install_index = lines.index(install_anchor) + 1
        lines[install_index:install_index] = [
            f"  iOS signed:     {ios_apple['file']} is signed with Apple Developer team {ios_apple['teamId']} for the host app and extension;",
            "                  device tunnel activation is not runtime-validated in this release and depends on the team's capabilities.",
        ]
    return "\n".join(lines)


def _notes_markdown(
    *, version: str, commit: str, channel: str, mode: str, android_mode: str,
    ios_apple: dict | None = None,
) -> str:
    ios_note = (
        "- The Android client includes a VPN-service tunnel engine but has not been validated on physical hardware here. "
        "The iOS app embeds a Network Extension packet-tunnel provider and app-side profile bridge, but the self-signed IPA cannot activate the extension on a stock device: tunnel use requires re-signing the app and extension with an Apple Developer team and provisioning profiles that carry Network Extensions and App Groups. Without that signing the iOS build is limited to profile management and inspection; the extension is not runtime-validated in this release."
    )
    if ios_apple is not None:
        ios_note = (
            "- The Android client includes a VPN-service tunnel engine but has not been validated on physical hardware here. "
            "The iOS app embeds a Network Extension packet-tunnel provider and app-side profile bridge. The self-signed IPA cannot activate the extension on a stock device. "
            f"The Apple Developer-signed IPA in this release (team `{ios_apple['teamId']}`) signs the host app and extension with provisioning profiles that carry Network Extensions and App Groups, but tunnel activation still depends on the team's Apple capabilities and the target device; the extension is not runtime-validated in this release."
        )
    lines = [
        f"# Tsubasa-Sharp {version}",
        "",
        f"Channel: {channel} · Commit: {commit} · Version tag: v{version}",
        "",
        "## Downloads",
        "",
        "| Platform | Server / CLI (NativeAOT) | Desktop client (self-contained) |",
        "| --- | --- | --- |",
        f"| Windows x64 | tsubasa-sharp-{version}-win-x64.zip | tsubasa-sharp-client-{version}-win-x64.zip |",
        f"| Windows arm64 | tsubasa-sharp-{version}-win-arm64.zip | tsubasa-sharp-client-{version}-win-arm64.zip |",
        f"| Linux x64 | tsubasa-sharp-{version}-linux-x64.tar.gz | tsubasa-sharp-client-{version}-linux-x64.tar.gz |",
        f"| Linux arm64 | tsubasa-sharp-{version}-linux-arm64.tar.gz | tsubasa-sharp-client-{version}-linux-arm64.tar.gz |",
        f"| macOS arm64 | tsubasa-sharp-{version}-osx-arm64.tar.gz | tsubasa-sharp-client-{version}-osx-arm64.tar.gz |",
        "",
        f"- Android universal APK: `{android_apk_name(version)}`",
        f"- iOS self-signed IPA: `{ios_ipa_name(version)}` (ad-hoc signed; no Apple Developer account)",
        "- Server installers: `install-server-en.ps1`, `install-server-zh-CN.ps1`, `install-server-en.sh`, `install-server-zh-CN.sh`",
        "- Desktop one-click entry scripts: `install.ps1` (Windows), `install.sh` (Linux), `install.zsh` (macOS); macOS server CLI: `install-server.zsh`",
        f"- Integrity: `SHA256SUMS`, per-asset `.sha256` files, `SIGNING.txt`, `README.txt`, `{BUNDLE_FILE}`",
        f"- Signed documents: `{FEED_FILE}`, `{ROLLOUT_FILE}`, `{PUBLIC_KEY_FILE}`",
        f"- Verifiers: `release-tools-{version}.zip`",
        "",
        "## What's new",
        "",
        "- **Post-quantum sessions:** opportunistic ML-KEM-768 key exchange is negotiated by default; `client`, `server`, `relay` and `socks5` accept `--pq off|auto|require`.",
        "- **Upstream stream transport:** the relay negotiates both its native TSMS/1 streams and upstream-compatible CapStream streams; client profiles can opt in with `upstreamStreams`.",
        "- **Multipath and roaming:** direct UDP clients can open 1-16 paths (`--paths`), set a carry limit (`--carry`), and use path reports, keepalives and endpoint updates. The protocol and server include in-place session replacement messages; the command-line client does not automatically trigger replacement yet.",
        "- **QUIC look:** `relay --look quic --look-site HOST:PORT [--look-shape PATH]` and `socks5 --look quic --look-name NAME` use the UDP-only hybrid post-quantum QUIC look handshake and shaped data, with no plain-v2 fallback. Look requires `--pq auto` or `--pq require`.",
        "- **Layer 3 VPN:** `tun --l3-vpn` with a server config `vpn` gateway exchanges raw IPv4/IPv6 packets over authenticated TSMS/1 streams under gateway allowlists, using the managed netstack without the gVisor helper.",
        "- **Windows and macOS capture:** Wintun 0.14.1 (win-x64 and win-arm64) is bundled and the desktop GUI creates an adapter by default. Windows x64 fake-TCP uses bundled WinDivert and requires elevation; Linux fake-TCP uses raw sockets and netfilter capabilities. macOS now has a utun TUN host and joins Windows/Linux as a default TUN platform. gVisor remains the optional default TCP helper with an explicit managed fallback; elevation uses UAC, pkexec or osascript.",
        "- **Desktop options:** GUI profiles provide a carrier picker and export/share, and TUN settings expose IPv6, DNS (UDP/TCP/DoH/DoT), rules, Wintun adapter creation/DLL, interface, MTU and other previously CLI-only options. The Android and iOS VPN engines enable IPv6 with dual-stack routes and DNS.",
        "- **Compatibility and validation limits:** upstream interoperability is verified for base v2 UDP sessions, including ML-KEM, and remains partial for other upstream features. Privileged TUN, Windows fake-TCP and mobile VPN paths have automated or static coverage but have not been live-validated on physical hardware in this release.",
        "",
        "## Install",
        "",
        "- **Server (Windows):** from an elevated PowerShell one-liner `irm <release>/install-server-en.ps1 | iex`. The downloaded `install-server-en.ps1` / `install-server-zh-CN.ps1` also work with `powershell -ExecutionPolicy Bypass -File ...`; run the localized file as a file so Windows PowerShell 5.1 honors its UTF-8 BOM. The installer downloads and verifies this release, creates the config, installs and starts the auto-start Windows service `TsubasaSharpServer` (display name `Tsubasa-Sharp Server`) under LocalSystem and prints next steps. `-NoService` stages files and config only; `-NoStart` registers without starting. Existing legacy Scheduled Tasks are retired during migration.",
        "- **Server (Linux):** `curl -fsSL <release>/install-server-en.sh | sudo bash` (or pipe `install-server-zh-CN.sh`), or run a downloaded wrapper with `sudo bash`. It verifies the release, installs the versioned payload, creates `/etc/tsubasa-sharp/server.json` if missing, runs `rollout bootstrap` and enables the systemd unit `tsubasa-sharp.service`.",
        "- **Desktop client one-liners:** `irm <release>/install.ps1 | iex` (Windows, no admin), `curl -fsSL <release>/install.zsh | zsh` (macOS arm64), or `curl -fsSL <release>/install.sh | bash` (Linux). Each resolves the latest release or a pinned `TSUBASA_VERSION`, verifies the archive against `SHA256SUMS`, and runs the bundled per-user installer.",
        "- **macOS server CLI:** `curl -fsSL <release>/install-server.zsh | zsh` installs the arm64 server archive per-user and creates a server config when missing (the config holds the share secret), then prints the foreground `serve` command. No launchd service is installed; run it under your own supervisor. The default new-config port is 8443.",
        "- **Manual archive paths:** Windows zip -> `install.ps1`; macOS tar.gz -> `zsh install.zsh`; Linux tar.gz -> `./install.sh`.",
        f"- **Android:** `adb install {android_apk_name(version)}` or sideload the APK.",
        "- **iOS:** the IPA is ad-hoc signed (`codesign --force --sign -`) for manual sideloading or re-signing. Stock devices may need a sideload tool or your own signing identity; no Apple account, provisioning profile or App Store distribution is involved.",
        "- The server wrapper scripts (`install-server-en.ps1`, `install-server-zh-CN.ps1`, `install-server-en.sh`, `install-server-zh-CN.sh`) also work offline: put `SHA256SUMS` and the matching server archive beside the wrapper. The desktop bootstrap scripts always download from a release URL.",
        "",
        "## Verification",
        "",
        "```",
        "sha256sum -c SHA256SUMS          # Linux",
        "shasum -a 256 -c SHA256SUMS      # macOS",
        "Get-FileHash -Algorithm SHA256 <file>   # Windows, compare with SHA256SUMS",
        "```",
        "",
        "## Signing and platform notes",
        "",
        f"- Release signing key mode: `{mode}`. With `RELEASE_SIGNING_KEY_PEM`/`RELEASE_SIGNING_KEY_ID` set the signed documents use the provided key; otherwise an ephemeral demo key is only a consistency proof for this run.",
        f"- Android signing mode: `{android_mode}`. Without `ANDROID_KEYSTORE_*` secrets the APK uses an ephemeral self-signed demo key; later builds will not update it in place.",
        "- Windows executables are unsigned; SmartScreen may warn. The macOS app is ad-hoc signed only, not notarized; Gatekeeper may block it.",
        ios_note,
        "- The update feed and release manifest are informational; no app-side automatic installer is included.",
        "",
        "Full signing scope is in SIGNING.txt; installation details are in README.txt.",
        "",
    ]
    if ios_apple is not None:
        ios_bullet = f"- iOS self-signed IPA: `{ios_ipa_name(version)}` (ad-hoc signed; no Apple Developer account)"
        lines.insert(
            lines.index(ios_bullet) + 1,
            f"- iOS Apple Developer-signed IPA: `{ios_apple['file']}` (team `{ios_apple['teamId']}`; verification evidence: `{IOS_SIGNING_EVIDENCE}`)",
        )
        ios_install = "- **iOS:** the IPA is ad-hoc signed (`codesign --force --sign -`) for manual sideloading or re-signing. Stock devices may need a sideload tool or your own signing identity; no Apple account, provisioning profile or App Store distribution is involved."
        lines.insert(
            lines.index(ios_install) + 1,
            f"- **iOS (Apple Developer-signed):** `{ios_apple['file']}` is signed with Apple Developer team `{ios_apple['teamId']}`. The host app and extension embed provisioning profiles and entitlements for Network Extensions and the shared App Group. It is not notarized or an App Store submission; device tunnel activation is not runtime-validated in this release.",
        )
    return "\n".join(lines)


def _stage_tools(out: Path, version: str) -> Path:
    archive = out / f"release-tools-{version}.zip"
    with tempfile.TemporaryDirectory(prefix="tsubasa-release-tools-", dir=str(out.parent)) as temporary:
        stage = Path(temporary)
        for name in VERIFIER_FILES:
            shutil.copyfile(_require_file(REPO_ROOT / "scripts" / "release" / name), stage / name)
        make_zip_from_dir(stage, archive)
    write_sha256_sidecar(archive)
    return archive


def build_release(
    *,
    version: str,
    commit: str,
    channel: str,
    release_input: str | Path,
    output_dir: str | Path,
    published_at: str | None = None,
    generated_at: str | None = None,
    workflow: str = "",
    run_id: str = "",
    run_attempt: str = "",
    ref: str = "",
    require_ios_apple_signing: bool = False,
) -> dict:
    if not is_release_version(version):
        raise ReleaseError(f"version must be strict SemVer without build metadata and at most 64 characters: {version!r}")
    if not _COMMIT_RE.fullmatch(commit):
        raise ReleaseError("commit must be 7-40 lowercase hexadecimal characters")
    validate_channel(channel)
    published = published_at or utc_now()
    generated = generated_at or utc_now()
    validate_iso_utc(published, "publishedAt")
    validate_iso_utc(generated, "generatedAt")
    inputs = Path(release_input)
    if not inputs.is_dir():
        raise ReleaseError(f"release input directory does not exist: {inputs}")

    cli_archives: dict[str, Path] = {}
    for rid in CLI_RIDS:
        source_dir = inputs / f"release-cli-{rid}"
        archive = _require_file(source_dir / cli_archive_name(version, rid))
        _require_file(source_dir / (archive.name + ".sha256"))
        verify_sha256_sidecar(archive)
        _validate_cli_archive(rid, archive, version)
        cli_archives[rid] = archive
    desktop_archives: dict[str, Path] = {}
    for rid in DESKTOP_RIDS:
        source_dir = inputs / f"release-desktop-{rid}"
        archive = _require_file(source_dir / desktop_archive_name(version, rid))
        _require_file(source_dir / (archive.name + ".sha256"))
        verify_sha256_sidecar(archive)
        _validate_client_archive(rid, archive, version)
        desktop_archives[rid] = archive
    android_dir = inputs / "release-android"
    android_apk = _require_file(android_dir / android_apk_name(version))
    android_pem_name, android_der_name = android_certificate_names(version)
    android_pem = _require_file(android_dir / android_pem_name)
    android_der = _require_file(android_dir / android_der_name)
    for required in ("apksigner-verify.txt", "signing-info.txt", "android-signing.json"):
        _require_file(android_dir / required)
    _require_file(android_dir / (android_apk.name + ".sha256"))
    verify_sha256_sidecar(android_apk)
    android_meta = _load_json(android_dir / "android-signing.json")
    if not isinstance(android_meta, dict):
        raise ReleaseError("android-signing.json must be a JSON object")
    android_mode = android_meta.get("mode")
    if android_mode not in (MODE_DEMO, MODE_PROVIDED):
        raise ReleaseError(f"unexpected Android signing mode: {android_mode!r}")
    android_cert_sha = android_meta.get("certSha256")
    actual_android_cert_sha = sha256_file(android_der)
    if android_cert_sha != actual_android_cert_sha:
        raise ReleaseError("android-signing.json certSha256 does not match the certificate DER file")
    if android_meta.get("apk") != android_apk.name or android_meta.get("apkSha256") != sha256_file(android_apk):
        raise ReleaseError("android-signing.json does not match the collected APK")
    if android_meta.get("apksignerVerified") is not True:
        raise ReleaseError("android-signing.json does not record a successful apksigner verification")
    verify_text = (android_dir / "apksigner-verify.txt").read_text(encoding="utf-8")
    if str(android_cert_sha).lower() not in verify_text.lower():
        raise ReleaseError("apksigner-verify.txt does not contain the signer certificate digest")
    ios_dir = inputs / "release-ios"
    ios_ipa = _require_file(ios_dir / ios_ipa_name(version))
    _require_file(ios_dir / (ios_ipa.name + ".sha256"))
    ios_adhoc_sha = verify_sha256_sidecar(ios_ipa)
    _validate_ios_ipa(ios_ipa, version)
    apple_dir = inputs / IOS_APPLE_SIGNED_INPUT
    ios_apple: dict | None = None
    apple_sources: tuple[Path, ...] = ()
    if apple_dir.is_symlink() or (apple_dir.exists() and not apple_dir.is_dir()):
        raise ReleaseError(f"{IOS_APPLE_SIGNED_INPUT} must be a directory of Apple-signed iOS artifacts")
    if apple_dir.is_dir():
        apple_ipa = _require_file(apple_dir / ios_applesigned_ipa_name(version))
        _require_file(apple_dir / (apple_ipa.name + ".sha256"))
        apple_sha = verify_sha256_sidecar(apple_ipa)
        _validate_ios_ipa(apple_ipa, version)
        evidence_path = _require_file(apple_dir / IOS_SIGNING_EVIDENCE)
        evidence = _validate_ios_apple_evidence(
            _load_json(evidence_path), version=version, ipa=apple_ipa.name, ipa_sha256=apple_sha,
        )
        ios_apple = {
            "file": apple_ipa.name,
            "teamId": evidence["teamId"],
            "sha256": apple_sha,
            "identity": f"{evidence['identity']['name']} ({evidence['identity']['sha1']})",
            "evidence": IOS_SIGNING_EVIDENCE,
        }
        apple_sources = (apple_ipa, apple_dir / (apple_ipa.name + ".sha256"), evidence_path)
    elif require_ios_apple_signing:
        raise ReleaseError(
            "iOS Apple Developer signing was required, but release-ios-applesigned with an applesigned IPA "
            f"and {IOS_SIGNING_EVIDENCE} was not provided"
        )
    installer_sources: dict[str, Path] = {}
    for name in INSTALLER_FILES:
        installer_sources[name] = _require_file(PACKAGING_DIR / "install-server" / name)
    bootstrap_sources: dict[str, Path] = {}
    for name in BOOTSTRAP_FILES:
        bootstrap_sources[name] = _require_file(PACKAGING_DIR / "bootstrap" / name)

    key, key_id, mode = _select_signing_key()
    public_key = key.public_key
    out = _prepare_output_dir(output_dir)

    for archive in cli_archives.values():
        shutil.copyfile(archive, out / archive.name)
        shutil.copyfile(archive.parent / (archive.name + ".sha256"), out / (archive.name + ".sha256"))
    for archive in desktop_archives.values():
        shutil.copyfile(archive, out / archive.name)
        shutil.copyfile(archive.parent / (archive.name + ".sha256"), out / (archive.name + ".sha256"))
    for source in (android_apk, android_dir / (android_apk.name + ".sha256"), android_pem, android_der,
                   android_dir / "apksigner-verify.txt", android_dir / "signing-info.txt",
                   android_dir / "android-signing.json"):
        shutil.copyfile(source, out / source.name)
    shutil.copyfile(ios_ipa, out / ios_ipa.name)
    shutil.copyfile(ios_dir / (ios_ipa.name + ".sha256"), out / (ios_ipa.name + ".sha256"))
    for source in apple_sources:
        shutil.copyfile(source, out / source.name)
    for name, source in installer_sources.items():
        shutil.copyfile(source, out / name)
        if name.endswith(".sh"):
            (out / name).chmod(0o755)
    for name, source in bootstrap_sources.items():
        shutil.copyfile(source, out / name)
        if name.endswith(".sh") or name.endswith(".zsh"):
            (out / name).chmod(0o755)
    tools_zip = _stage_tools(out, version)

    (out / PUBLIC_KEY_FILE).write_text(public_key.to_pem(), encoding="utf-8", newline="\n")
    public_sha = spki_sha256(public_key)
    write_sha256_sidecar(out / PUBLIC_KEY_FILE)

    shared_assets: list[dict] = []
    for rid in CLI_RIDS:
        shared_assets.append(_asset(_platform_for(rid), "cli", out / cli_archives[rid].name, rid=rid))
    for rid in DESKTOP_RIDS:
        shared_assets.append(_asset(_platform_for(rid), "desktop", out / desktop_archives[rid].name, rid=rid))
    shared_assets.append(_asset("android", "apk", out / android_apk.name, abis=ANDROID_ABIS))

    rollout_unsigned = {
        "schema": SCHEMA_MANIFEST,
        "schemaVersion": SCHEMA_VERSION,
        "version": version,
        "runtimeIdentifier": "linux-x64",
        "artifact": cli_archives["linux-x64"].name,
        "sha256": sha256_file(out / cli_archives["linux-x64"].name),
        "publishedAt": published,
    }
    rollout_signed = sign_manifest_document(rollout_unsigned, key, key_id, require_new=True)
    (out / ROLLOUT_FILE).write_text(document_text(rollout_signed), encoding="utf-8", newline="\n")

    feed_unsigned = build_update_feed(
        version=version, commit=commit, channel=channel, published_at=published, generated_at=generated,
        assets=shared_assets,
    )
    feed_signed = sign_update_feed(feed_unsigned, key, key_id)
    (out / FEED_FILE).write_text(document_text(feed_signed), encoding="utf-8", newline="\n")

    ios_signing: dict = {
        "modes": ["adhoc", "apple"] if ios_apple is not None else ["adhoc"],
        "adhoc": {"file": ios_ipa.name, "sha256": ios_adhoc_sha},
    }
    if ios_apple is not None:
        ios_signing["apple"] = {
            "file": ios_apple["file"],
            "sha256": ios_apple["sha256"],
            "teamId": ios_apple["teamId"],
            "evidence": IOS_SIGNING_EVIDENCE,
        }
    bundle: dict = {
        "schema": SCHEMA_RELEASE_BUNDLE,
        "schemaVersion": SCHEMA_VERSION,
        "version": version,
        "commit": commit,
        "channel": channel,
        "publishedAt": published,
        "generatedAt": generated,
        "signing": {
            "mode": mode,
            "keyId": key_id,
            "algorithm": SIGNATURE_ALGORITHM,
            "publicKeyFile": PUBLIC_KEY_FILE,
            "publicKeySha256": public_sha,
            "rolloutManifest": ROLLOUT_FILE,
            "updateFeed": FEED_FILE,
        },
        "androidSigning": {
            "mode": android_mode,
            "certSha256": android_cert_sha,
            "certSha256Fingerprint": android_meta.get("certSha256Fingerprint"),
        },
        "iosSigning": ios_signing,
        "artifacts": shared_assets,
    }
    source = {"workflow": workflow, "runId": run_id, "runAttempt": run_attempt, "ref": ref}
    source = {name: value for name, value in source.items() if value}
    if source:
        bundle["source"] = source
    validate_release_bundle(bundle)
    (out / BUNDLE_FILE).write_text(document_text(bundle), encoding="utf-8", newline="\n")

    (out / "SIGNING.txt").write_text(
        _signing_text(
            version=version, commit=commit, mode=mode, key_id=key_id, public_sha=public_sha,
            android=android_meta, ios_apple=ios_apple,
        ),
        encoding="utf-8", newline="\n",
    )
    (out / "README.txt").write_text(
        _readme_text(
            version=version, commit=commit, channel=channel, published_at=published, generated_at=generated,
            ios_apple=ios_apple,
        ),
        encoding="utf-8", newline="\n",
    )
    (out / NOTES_FILE).write_text(
        _notes_markdown(
            version=version, commit=commit, channel=channel, mode=mode, android_mode=android_mode,
            ios_apple=ios_apple,
        ),
        encoding="utf-8", newline="\n",
    )

    # Final integrity layer: covers every file in the release except SHA256SUMS itself.
    file_count = write_sha256sums(out)
    verify_sha256sums(out)
    verified_feed = verify_feed(
        _load_json(out / FEED_FILE), public_key, expected_key_id=key_id, assets_dir=out,
        required_platforms=("windows", "linux", "macos", "android"),
    )
    verified_rollout = verify_manifest_document(_load_json(out / ROLLOUT_FILE), public_key, expected_key_id=key_id)
    if verified_rollout["sha256"] != sha256_file(out / verified_rollout["artifact"]):
        raise ReleaseError("rollout manifest artifact hash does not match the staged Linux CLI archive")
    return {
        "output_dir": str(out),
        "version": version,
        "commit": commit,
        "mode": mode,
        "key_id": key_id,
        "public_key_sha256": public_sha,
        "android_mode": android_mode,
        "android_cert_sha256": android_cert_sha,
        "artifacts": len(shared_assets),
        "files": file_count,
        "feed_assets": len(verified_feed["assets"]),
        "ios_ipa": ios_ipa.name,
        "ios_applesigned_ipa": ios_apple["file"] if ios_apple is not None else None,
        "ios_signing_modes": list(ios_signing["modes"]),
        "tools_zip": tools_zip.name,
    }


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--version", required=True)
    parser.add_argument("--commit", required=True)
    parser.add_argument("--channel", default="stable")
    parser.add_argument("--release-input", required=True, help="directory containing release-* artifact directories")
    parser.add_argument("--output-dir", required=True, help="empty/new directory to receive the assembled release")
    parser.add_argument("--published-at", default=None)
    parser.add_argument("--generated-at", default=None)
    parser.add_argument("--workflow", default="")
    parser.add_argument("--run-id", default="")
    parser.add_argument("--run-attempt", default="")
    parser.add_argument("--ref", default="")
    parser.add_argument(
        "--require-ios-apple-signing", action="store_true",
        help="fail when the Apple Developer-signed iOS artifact directory is missing",
    )
    return parser


def main(argv: list[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    try:
        summary = build_release(
            version=args.version, commit=args.commit, channel=args.channel,
            release_input=args.release_input, output_dir=args.output_dir,
            published_at=args.published_at, generated_at=args.generated_at,
            workflow=args.workflow, run_id=args.run_id, run_attempt=args.run_attempt, ref=args.ref,
            require_ios_apple_signing=args.require_ios_apple_signing,
        )
    except (ReleaseError, ArchiveError, SchemaError, PackagingError, P256Error, OSError, ValueError) as exc:
        print(f"release bundle: FAIL: {exc}", file=sys.stderr)
        return 1
    print(
        f"release bundle: PASS version={summary['version']} signing={summary['mode']} "
        f"keyId={summary['key_id']} android={summary['android_mode']} artifacts={summary['artifacts']} "
        f"files={summary['files']} ios_signing={','.join(summary['ios_signing_modes'])} "
        f"output={summary['output_dir']}"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
