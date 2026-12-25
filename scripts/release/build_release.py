#!/usr/bin/env python3
"""Assemble the Tsubasa-Sharp release bundle from the workflow job artifacts.

Input layout (as downloaded by actions/download-artifact with pattern release-*):
  release-cli-{linux-x64,win-x64,osx-arm64}/tsubasa-sharp-<version>-<rid>.<ext>(.sha256)
  release-desktop-{win-x64,linux-x64,osx-arm64}/tsubasa-sharp-app-<version>-<rid>.<ext>(.sha256)
  release-android/tsubasa-sharp-android-<version>.apk(+ .sha256, .cert.pem, .cert.der)
  release-android/android-signing.json, signing-info.txt, apksigner-verify.txt

Output: every uploaded artifact, two installer bundles (Windows zip, macOS tar.gz),
a signed Rollout manifest for the Linux CLI tarball, a signed update feed (planned
client contract), the release public key, an unsigned bundle summary, SIGNING.txt,
README.txt, offline verifier tools and SHA256SUMS.

Signing key: RELEASE_SIGNING_KEY_PEM holds a P-256 private key PEM (PKCS#8 or
SEC1). When it is absent an ephemeral demo key is generated for this run; the
private key is never written to disk or printed.
"""
from __future__ import annotations

import argparse
import json
import os
import re
import shutil
import sys
import tempfile
from datetime import datetime, timezone
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

from archive_utils import (
    ArchiveError, extract_archive, make_tar_gz_from_dir, make_zip_from_dir,
    sha256_file, verify_sha256_sidecar, verify_sha256sums, write_sha256_sidecar, write_sha256sums,
)
from canonical_json import document_text
from package_cli import PackagingError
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

CLI_RIDS = ("linux-x64", "win-x64", "osx-arm64")
DESKTOP_RIDS = ("win-x64", "linux-x64", "osx-arm64")
ANDROID_ABIS = ("arm64-v8a", "x86_64")
MODE_PROVIDED = "provided-key"
MODE_DEMO = "ephemeral-demo"
PUBLIC_KEY_FILE = "release-signing-public.pem"
ROLLOUT_FILE = "rollout-manifest-linux-x64.json"
FEED_FILE = "update-feed.json"
BUNDLE_FILE = "release-manifest.json"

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


def cli_archive_name(version: str, rid: str) -> str:
    extension = "zip" if rid.startswith("win-") else "tar.gz"
    return f"tsubasa-sharp-{version}-{rid}.{extension}"


def desktop_archive_name(version: str, rid: str) -> str:
    extension = "zip" if rid.startswith(("win-", "osx-")) else "tar.gz"
    return f"tsubasa-sharp-app-{version}-{rid}.{extension}"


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


def _select_signing_key() -> tuple[PrivateKey, str, str]:
    raw_key = os.environ.get(DEFAULT_KEY_ENV, "")
    key_id_env = os.environ.get(DEFAULT_KEY_ID_ENV, "").strip()
    if raw_key.strip():
        try:
            key = load_private_key(normalize_pem_from_env(raw_key))
        except P256Error as exc:
            raise ReleaseError(f"{DEFAULT_KEY_ENV} does not contain a usable P-256 private key: {exc}") from exc
        key_id = key_id_env or "release-ci"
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


def _stage_windows_installer(stage: Path, windows_cli: Path, windows_desktop: Path, version: str, out: Path) -> Path:
    (stage / "cli").mkdir(parents=True)
    (stage / "app").mkdir(parents=True)
    for name in ("install.ps1", "uninstall.ps1", "README.txt"):
        shutil.copyfile(_require_file(PACKAGING_DIR / "windows" / name), stage / name)
    (stage / "VERSION").write_text(version + "\n", encoding="utf-8", newline="\n")
    extract_archive(windows_cli, stage / "cli")
    extract_archive(windows_desktop, stage / "app")
    for required in ("cli/tsubasa-sharp.exe", "app/TsubasaSharp.App.Avalonia.exe"):
        if not (stage / required).is_file():
            raise ReleaseError(f"Windows installer staging is missing {required}")
    write_sha256sums(stage)
    archive = out / f"tsubasa-sharp-installer-{version}-win-x64.zip"
    make_zip_from_dir(stage, archive)
    write_sha256_sidecar(archive)
    verify_sha256_sidecar(archive)
    return archive


def _stage_macos_installer(stage: Path, macos_cli: Path, macos_desktop: Path, version: str, out: Path) -> Path:
    (stage / "cli").mkdir(parents=True)
    for name in ("install.zsh", "uninstall.zsh", "README.txt"):
        shutil.copyfile(_require_file(PACKAGING_DIR / "macos" / name), stage / name)
    (stage / "VERSION").write_text(version + "\n", encoding="utf-8", newline="\n")
    extract_archive(macos_cli, stage / "cli")
    extract_archive(macos_desktop, stage)
    for required in (
        "cli/tsubasa-sharp",
        "TsubasaSharp.app/Contents/Info.plist",
        "TsubasaSharp.app/Contents/MacOS/TsubasaSharp.App.Avalonia",
    ):
        if not (stage / required).is_file():
            raise ReleaseError(f"macOS installer staging is missing {required}")
    write_sha256sums(stage)
    archive = out / f"tsubasa-sharp-installer-{version}-osx-arm64.tar.gz"
    make_tar_gz_from_dir(stage, archive)
    write_sha256_sidecar(archive)
    verify_sha256_sidecar(archive)
    return archive


def _signing_text(*, version: str, commit: str, mode: str, key_id: str, public_sha: str, android: dict) -> str:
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
        f"  {FEED_FILE} — signed auto-update feed (tsubasa.update-feed v1; app wiring not included)",
        "",
        "Not signed by the release key:",
        f"  {BUNDLE_FILE} — unsigned summary (version, commit, artifacts, hashes); integrity only via SHA256SUMS",
        "  SHA256SUMS and per-archive .sha256 files — integrity metadata, not a signature",
        "  Windows PE binaries — NOT Authenticode signed; SmartScreen may warn",
        "  macOS TsubasaSharp.app — ad-hoc codesign only; not Developer ID signed or notarized",
        "  Linux archives — no GPG or minisign detached signature",
        "",
        "Android APK:",
        f"  Signing mode: {android['mode']}" + (" (self-signed demo keystore generated inside the CI job)" if android["mode"] == MODE_DEMO else " (keystore from repository secrets)"),
        f"  Signer certificate SHA-256: {android['certSha256']}",
        f"  Signer certificate fingerprint: {android['certSha256Fingerprint']}",
        "  Verification evidence: apksigner-verify.txt, android-signing.json",
        "  The keystore and its passwords are not part of this bundle.",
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
        "",
    ]
    return "\n".join(lines)


def _readme_text(*, version: str, commit: str, channel: str, published_at: str, generated_at: str) -> str:
    lines = [
        f"Tsubasa-Sharp release bundle {version}",
        "=" * 72,
        f"Commit: {commit}",
        f"Channel: {channel}",
        f"Published (UTC): {published_at}",
        f"Generated (UTC): {generated_at}",
        "",
        "This directory is the complete release bundle. Verify file integrity first:",
        "  Linux:   sha256sum -c SHA256SUMS",
        "  macOS:   shasum -a 256 -c SHA256SUMS",
        "  Windows: install.ps1 checks SHA256SUMS; or compare Get-FileHash output manually.",
        "SHA256SUMS covers every file except itself. It is integrity metadata, not a signature.",
        "",
        "Contents",
        "--------",
        f"  tsubasa-sharp-{version}-<rid>.tar.gz|zip          NativeAOT CLI (linux-x64, win-x64, osx-arm64)",
        f"  tsubasa-sharp-app-{version}-<rid>.tar.gz|zip      Avalonia desktop (linux-x64, win-x64, osx-arm64)",
        f"  tsubasa-sharp-installer-{version}-win-x64.zip     Windows per-user installer/portable bundle",
        f"  tsubasa-sharp-installer-{version}-osx-arm64.tar.gz macOS .app + CLI installer bundle",
        f"  tsubasa-sharp-android-{version}.apk                signed Android APK",
        f"  tsubasa-sharp-android-{version}.cert.pem|.cert.der APK signing certificate",
        "  apksigner-verify.txt, android-signing.json, signing-info.txt   Android signing evidence",
        f"  {ROLLOUT_FILE}    signed Rollout manifest for the Linux x64 CLI tarball",
        f"  {FEED_FILE}                      signed auto-update feed (nine assets)",
        f"  {PUBLIC_KEY_FILE}          public key for both signed documents",
        f"  {BUNDLE_FILE}             unsigned release summary: version, commit, artifacts, hashes",
        "  SIGNING.txt                               signing mode, scope and limitations",
        "  <archive>.sha256                          per-archive sidecar hashes",
        "  tools/                                    stdlib-only Python verifiers copied from scripts/release",
        "",
        "Verify the signed documents (Python 3.10+; no third-party packages)",
        "------------------------------------------------------------------",
        "  python3 tools/update_feed.py check --feed update-feed.json \\",
        "      --public-key release-signing-public.pem --assets-dir . \\",
        "      --require-platforms windows,linux,macos,android",
        f"  python3 tools/rollout_manifest.py verify --input {ROLLOUT_FILE} \\",
        f"      --public-key {PUBLIC_KEY_FILE} --artifact tsubasa-sharp-{version}-linux-x64.tar.gz",
        "",
        "Install notes",
        "-------------",
        "  Windows: extract tsubasa-sharp-installer-<version>-win-x64.zip, read README.txt, run install.ps1.",
        "  macOS:   extract tsubasa-sharp-installer-<version>-osx-arm64.tar.gz, read README.txt, run install.zsh.",
        "  Linux:   extract the CLI or desktop tarball; CLI contains tsubasa-sharp and SHA256SUMS.",
        "  Android: sideload the APK; trust the signer certificate in <apk>.cert.pem/.cert.der.",
        "",
        "Read SIGNING.txt before trusting this bundle. The update feed follows the",
        "packaging/UPDATE-CONTRACT.md contract; the TsubasaSharp.Update library can verify and",
        "download it, but this bundle does not include an app-side update flow or installer handoff.",
        "Automatic updates are not provided by this bundle.",
        "",
    ]
    return "\n".join(lines)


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
        cli_archives[rid] = archive
    desktop_archives: dict[str, Path] = {}
    for rid in DESKTOP_RIDS:
        source_dir = inputs / f"release-desktop-{rid}"
        archive = _require_file(source_dir / desktop_archive_name(version, rid))
        _require_file(source_dir / (archive.name + ".sha256"))
        verify_sha256_sidecar(archive)
        desktop_archives[rid] = archive
    android_dir = inputs / "release-android"
    android_apk = _require_file(android_dir / f"tsubasa-sharp-android-{version}.apk")
    android_basename = f"tsubasa-sharp-android-{version}"
    android_pem = _require_file(android_dir / (android_basename + ".cert.pem"))
    android_der = _require_file(android_dir / (android_basename + ".cert.der"))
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

    key, key_id, mode = _select_signing_key()
    public_key = key.public_key
    out = _prepare_output_dir(output_dir)

    # Copy the per-job artifacts (archives, APK, certificates, signing evidence).
    for archive in list(cli_archives.values()) + list(desktop_archives.values()):
        shutil.copyfile(archive, out / archive.name)
        shutil.copyfile(archive.parent / (archive.name + ".sha256"), out / (archive.name + ".sha256"))
    for source in (android_apk, android_dir / (android_apk.name + ".sha256"), android_pem, android_der,
                   android_dir / "apksigner-verify.txt", android_dir / "signing-info.txt",
                   android_dir / "android-signing.json"):
        shutil.copyfile(source, out / source.name)
    for name in VERIFIER_FILES:
        (out / "tools").mkdir(exist_ok=True)
        shutil.copyfile(_require_file(REPO_ROOT / "scripts" / "release" / name), out / "tools" / name)

    (out / PUBLIC_KEY_FILE).write_text(public_key.to_pem(), encoding="utf-8", newline="\n")
    public_sha = spki_sha256(public_key)
    write_sha256_sidecar(out / PUBLIC_KEY_FILE)

    shared_assets = [
        _asset("linux", "cli", out / cli_archives["linux-x64"].name, rid="linux-x64"),
        _asset("windows", "cli", out / cli_archives["win-x64"].name, rid="win-x64"),
        _asset("macos", "cli", out / cli_archives["osx-arm64"].name, rid="osx-arm64"),
        _asset("windows", "desktop", out / desktop_archives["win-x64"].name, rid="win-x64"),
        _asset("linux", "desktop", out / desktop_archives["linux-x64"].name, rid="linux-x64"),
        _asset("macos", "desktop", out / desktop_archives["osx-arm64"].name, rid="osx-arm64"),
    ]

    with tempfile.TemporaryDirectory(prefix="tsubasa-release-stage-", dir=str(out.parent)) as temporary:
        stage_root = Path(temporary)
        windows_installer = _stage_windows_installer(
            stage_root / "win-installer", cli_archives["win-x64"], desktop_archives["win-x64"], version, out
        )
        macos_installer = _stage_macos_installer(
            stage_root / "macos-installer", cli_archives["osx-arm64"], desktop_archives["osx-arm64"], version, out
        )
    shared_assets += [
        _asset("windows", "installer", windows_installer, rid="win-x64"),
        _asset("macos", "installer", macos_installer, rid="osx-arm64"),
        _asset("android", "apk", out / android_apk.name, abis=ANDROID_ABIS),
    ]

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
        "artifacts": shared_assets,
    }
    source = {"workflow": workflow, "runId": run_id, "runAttempt": run_attempt, "ref": ref}
    source = {name: value for name, value in source.items() if value}
    if source:
        bundle["source"] = source
    validate_release_bundle(bundle)
    (out / BUNDLE_FILE).write_text(document_text(bundle), encoding="utf-8", newline="\n")

    (out / "SIGNING.txt").write_text(
        _signing_text(version=version, commit=commit, mode=mode, key_id=key_id, public_sha=public_sha, android=android_meta),
        encoding="utf-8", newline="\n",
    )
    (out / "README.txt").write_text(
        _readme_text(version=version, commit=commit, channel=channel, published_at=published, generated_at=generated),
        encoding="utf-8", newline="\n",
    )

    # Final integrity layer: covers every file in the bundle except SHA256SUMS itself.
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
    }


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--version", required=True)
    parser.add_argument("--commit", required=True)
    parser.add_argument("--channel", default="stable")
    parser.add_argument("--release-input", required=True, help="directory containing release-* artifact directories")
    parser.add_argument("--output-dir", required=True, help="empty/new directory to receive the assembled bundle")
    parser.add_argument("--published-at", default=None)
    parser.add_argument("--generated-at", default=None)
    parser.add_argument("--workflow", default="")
    parser.add_argument("--run-id", default="")
    parser.add_argument("--run-attempt", default="")
    parser.add_argument("--ref", default="")
    return parser


def main(argv: list[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    try:
        summary = build_release(
            version=args.version, commit=args.commit, channel=args.channel,
            release_input=args.release_input, output_dir=args.output_dir,
            published_at=args.published_at, generated_at=args.generated_at,
            workflow=args.workflow, run_id=args.run_id, run_attempt=args.run_attempt, ref=args.ref,
        )
    except (ReleaseError, ArchiveError, SchemaError, PackagingError, P256Error, OSError, ValueError) as exc:
        print(f"release bundle: FAIL: {exc}", file=sys.stderr)
        return 1
    print(
        f"release bundle: PASS version={summary['version']} signing={summary['mode']} "
        f"keyId={summary['key_id']} android={summary['android_mode']} artifacts={summary['artifacts']} "
        f"files={summary['files']} output={summary['output_dir']}"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
