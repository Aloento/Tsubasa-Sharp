#!/usr/bin/env python3
"""Prepare Android signing material and collect/verify the signed release APK.

prepare:
  Reads optional repository secrets from the environment (all four or none):
    ANDROID_KEYSTORE_BASE64, ANDROID_KEYSTORE_PASSWORD, ANDROID_KEY_ALIAS,
    ANDROID_KEY_PASSWORD
  When present it decodes the PKCS#12/JKS keystore and validates the alias. When
  all are absent it generates an ephemeral self-signed demo keystore in the job
  workspace with keytool and random passwords; the keystore is discarded after
  the job. It writes TSUBASA_ANDROID_* variables to --env-output (GITHUB_ENV)
  using heredoc-safe syntax. Passwords are never printed or stored in artifacts.

collect:
  Finds the published *-Signed.apk, verifies it with apksigner, exports the
  signing certificate (PEM+DER), checks that the APK signer certificate matches
  and writes the versioned APK, .sha256, certificate files and signing metadata.
"""
from __future__ import annotations

import argparse
import base64
import binascii
import hashlib
import json
import os
import re
import secrets
import shutil
import subprocess
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

from archive_utils import sha256_file, verify_sha256_sidecar, write_sha256_sidecar
from release_schema import is_release_version


KEYSTORE_B64_ENV = "ANDROID_KEYSTORE_BASE64"
KEYSTORE_PASSWORD_ENV = "ANDROID_KEYSTORE_PASSWORD"
KEY_ALIAS_ENV = "ANDROID_KEY_ALIAS"
KEY_PASSWORD_ENV = "ANDROID_KEY_PASSWORD"
REQUIRED_SIGNING_ENV = (KEYSTORE_B64_ENV, KEYSTORE_PASSWORD_ENV, KEY_ALIAS_ENV, KEY_PASSWORD_ENV)

MODE_DEMO = "ephemeral-demo"
MODE_PROVIDED = "provided-key"

RUNTIME_ENV_NAMES = (
    "TSUBASA_ANDROID_SIGNING_MODE",
    "TSUBASA_ANDROID_KEYSTORE",
    "TSUBASA_ANDROID_KEY_ALIAS",
    "TSUBASA_ANDROID_STORE_PASSWORD",
    "TSUBASA_ANDROID_KEY_PASSWORD",
)


class AndroidSigningError(RuntimeError):
    pass


def _find_tool(name: str) -> str:
    found = shutil.which(name)
    if found:
        return found
    java_home = os.environ.get("JAVA_HOME")
    if java_home:
        candidate = Path(java_home) / "bin" / name
        if candidate.is_file():
            return str(candidate)
    raise AndroidSigningError(f"required tool is not on PATH: {name}")


def _find_apksigner() -> str:
    android_home = os.environ.get("ANDROID_HOME") or os.environ.get("ANDROID_SDK_ROOT")
    if not android_home:
        raise AndroidSigningError("ANDROID_HOME (or ANDROID_SDK_ROOT) must point at the Android SDK")
    candidates = sorted(Path(android_home).glob("build-tools/*/apksigner"), key=lambda p: p.as_posix())
    for candidate in reversed(candidates):
        if candidate.is_file():
            return str(candidate)
    on_path = shutil.which("apksigner")
    if on_path:
        return on_path
    raise AndroidSigningError(f"apksigner was not found under {android_home}/build-tools")


def _run(
    command: list[str], *, env_extra: dict[str, str] | None = None, binary: bool = False
) -> subprocess.CompletedProcess:
    env = dict(os.environ)
    if env_extra:
        env.update(env_extra)
    # ``keytool -exportcert`` writes binary DER to stdout; decoding it as text
    # (UTF-8 on hosted Linux runners) fails or corrupts the certificate.
    result = subprocess.run(command, capture_output=True, text=not binary, check=False, env=env)
    if result.returncode != 0:
        detail = (result.stderr or result.stdout or "").strip()
        if isinstance(detail, bytes):
            detail = detail.decode("utf-8", errors="replace")
        raise AndroidSigningError(f"{Path(command[0]).name} failed with exit code {result.returncode}: {detail[:2000]}")
    return result


def append_github_env(path: str | Path, values: dict[str, str]) -> None:
    """Append NAME<<delimiter blocks so arbitrary values survive GITHUB_ENV parsing."""
    destination = Path(path)
    destination.parent.mkdir(parents=True, exist_ok=True)
    with open(destination, "a", encoding="utf-8", newline="\n") as handle:
        for name, value in values.items():
            delimiter = "TSUBASA_EOF_" + secrets.token_hex(16)
            while delimiter in value:
                delimiter = "TSUBASA_EOF_" + secrets.token_hex(16)
            handle.write(f"{name}<<{delimiter}\n{value}\n{delimiter}\n")


def prepare_signing(work_dir: str | Path, env_output: str | Path) -> dict[str, str]:
    """Validate/generate keystore and export signing variables; return non-secret summary."""
    work = Path(work_dir)
    work.mkdir(parents=True, exist_ok=True)
    present = {name: os.environ.get(name, "") for name in REQUIRED_SIGNING_ENV}
    supplied = [name for name, value in present.items() if value != ""]
    if supplied and len(supplied) != len(REQUIRED_SIGNING_ENV):
        missing = [name for name in REQUIRED_SIGNING_ENV if name not in supplied]
        raise AndroidSigningError(
            "Android signing secrets must be supplied together or not at all; present: "
            + ", ".join(supplied) + "; missing: " + ", ".join(missing)
        )
    keytool = _find_tool("keytool")
    keystore_file = "signing.p12" if not supplied else "signing.keystore"
    keystore_path = (work / keystore_file).resolve()
    for old in ("signing.p12", "signing.keystore", "prepare-info.json"):
        (work / old).unlink(missing_ok=True)

    if supplied:
        mode = MODE_PROVIDED
        compact = re.sub(r"\s+", "", present[KEYSTORE_B64_ENV])
        try:
            raw = base64.b64decode(compact, validate=True)
        except (binascii.Error, ValueError) as exc:
            raise AndroidSigningError(f"{KEYSTORE_B64_ENV} is not valid base64") from exc
        if not raw:
            raise AndroidSigningError(f"{KEYSTORE_B64_ENV} decoded to an empty keystore")
        keystore_path.write_bytes(raw)
        try:
            keystore_path.chmod(0o600)
        except OSError:
            pass
        alias = present[KEY_ALIAS_ENV].strip()
        if not alias:
            raise AndroidSigningError(f"{KEY_ALIAS_ENV} must name the signing key alias")
        store_password = present[KEYSTORE_PASSWORD_ENV]
        key_password = present[KEY_PASSWORD_ENV]
        check = _run(
            [keytool, "-list", "-keystore", str(keystore_path), "-alias", alias,
             "-storepass:env", "TSUBASA_KEYTOOL_STORE_PASSWORD"],
            env_extra={"TSUBASA_KEYTOOL_STORE_PASSWORD": store_password},
        )
        if alias not in check.stdout:
            raise AndroidSigningError("the Android keystore does not contain the configured key alias")
    else:
        mode = MODE_DEMO
        alias = "release"
        password = secrets.token_urlsafe(32)
        store_password = password
        key_password = password
        _run(
            [keytool, "-genkeypair", "-noprompt", "-keystore", str(keystore_path),
             "-storetype", "PKCS12", "-storepass:env", "TSUBASA_KEYTOOL_STORE_PASSWORD",
             "-alias", alias, "-keyalg", "RSA", "-keysize", "4096", "-sigalg", "SHA256withRSA",
             "-validity", "10000",
             "-dname", "CN=Tsubasa-Sharp Demo Signing,OU=CI,O=TsubasaSharp,C=US"],
            env_extra={"TSUBASA_KEYTOOL_STORE_PASSWORD": store_password},
        )
        try:
            keystore_path.chmod(0o600)
        except OSError:
            pass

    exported = {
        "TSUBASA_ANDROID_SIGNING_MODE": mode,
        "TSUBASA_ANDROID_KEYSTORE": str(keystore_path),
        "TSUBASA_ANDROID_KEY_ALIAS": alias,
        "TSUBASA_ANDROID_STORE_PASSWORD": store_password,
        "TSUBASA_ANDROID_KEY_PASSWORD": key_password,
    }
    append_github_env(env_output, exported)
    info = {"mode": mode, "alias": alias, "keystoreFile": keystore_file}
    (work / "prepare-info.json").write_text(json.dumps(info, indent=2) + "\n", encoding="utf-8", newline="\n")
    return info


def _fingerprint(hex_digest: str) -> str:
    return ":".join(hex_digest[i:i + 2].upper() for i in range(0, len(hex_digest), 2))


def parse_apksigner_certificate_sha256_digests(output: str) -> list[str]:
    """Return unique signer certificate SHA-256 digests from ``apksigner --print-certs`` output.

    Build-tools 35 and earlier label signers as ``Signer #1``; build-tools 37 labels
    the same certificates by signing scheme (``V2 Signer:``, ``V3.0 Signer:`` or
    ``V3.1 Signer #2:``).  Several schemes may name the same certificate, so the
    result is de-duplicated case-insensitively while preserving first-seen order.
    """
    pattern = re.compile(
        r"^(?:Signer #\d+|V\d+(?:\.\d+)? Signer(?: #\d+)?):? "
        r"certificate SHA-256 digest: ([0-9a-fA-F]{64})\s*$",
        re.MULTILINE,
    )
    digests: list[str] = []
    seen: set[str] = set()
    for match in pattern.finditer(output):
        value = match.group(1).lower()
        if value not in seen:
            seen.add(value)
            digests.append(value)
    return digests


def _export_certificate(keytool: str, keystore: str, alias: str, store_password: str) -> tuple[bytes, bytes]:
    env_extra = {"TSUBASA_KEYTOOL_STORE_PASSWORD": store_password}
    common = [keytool, "-exportcert", "-alias", alias, "-keystore", keystore, "-storepass:env", "TSUBASA_KEYTOOL_STORE_PASSWORD"]
    pem = _run(common + ["-rfc"], env_extra=env_extra).stdout.encode("utf-8")
    der = _run(common, env_extra=env_extra, binary=True).stdout
    if b"-----BEGIN CERTIFICATE-----" not in pem or b"-----END CERTIFICATE-----" not in pem:
        raise AndroidSigningError("keytool -exportcert -rfc did not produce a PEM certificate")
    if not der:
        raise AndroidSigningError("keytool -exportcert produced an empty DER certificate")
    return pem, der


def _find_signed_apks(release_root: Path) -> list[Path]:
    found = sorted(path for path in release_root.rglob("*-Signed.apk") if path.is_file())
    unique: dict[str, Path] = {}
    for path in found:
        digest = sha256_file(path)
        unique.setdefault(digest, path)
    return list(unique.values())


def collect_apk(
    *,
    workspace: str | Path,
    prepare_dir: str | Path,
    output_dir: str | Path,
    version: str,
    commit: str,
    project_dir: str = "src/TsubasaSharp.App.Avalonia",
) -> dict[str, object]:
    """Verify the freshly built APK, export its signing certificate, and write release files."""
    if not is_release_version(version):
        raise AndroidSigningError(f"version must be strict SemVer without build metadata and at most 64 characters: {version!r}")
    prepare = Path(prepare_dir)
    info = json.loads((prepare / "prepare-info.json").read_text(encoding="utf-8"))
    mode = os.environ.get("TSUBASA_ANDROID_SIGNING_MODE") or info["mode"]
    if mode not in (MODE_DEMO, MODE_PROVIDED):
        raise AndroidSigningError(f"unknown Android signing mode in environment: {mode!r}")
    keystore = os.environ.get("TSUBASA_ANDROID_KEYSTORE", "")
    alias = os.environ.get("TSUBASA_ANDROID_KEY_ALIAS", "")
    store_password = os.environ.get("TSUBASA_ANDROID_STORE_PASSWORD", "")
    if not keystore or not alias or not store_password:
        raise AndroidSigningError("prepared TSUBASA_ANDROID_* signing variables are missing; run prepare in this job first")
    if not Path(keystore).is_file():
        raise AndroidSigningError("prepared Android keystore file is missing")

    release_root = Path(workspace) / project_dir / "bin" / "Release"
    if not release_root.is_dir():
        raise AndroidSigningError(f"Android Release output directory does not exist: {release_root}")
    apks = _find_signed_apks(release_root)
    if not apks:
        listing = [str(path.relative_to(release_root)) for path in sorted(release_root.rglob("*.apk"))][:20]
        raise AndroidSigningError("no *-Signed.apk was found under bin/Release; APK files: " + (", ".join(listing) or "(none)"))
    if len(apks) > 1:
        names = ", ".join(str(path.relative_to(release_root)) for path in apks)
        raise AndroidSigningError("multiple distinct signed APKs were produced; this release pipeline expects one universal APK: " + names)
    apk = apks[0]

    apksigner = _find_apksigner()
    verify = _run([apksigner, "verify", "--verbose", "--print-certs", str(apk)])
    signer_digests = parse_apksigner_certificate_sha256_digests(verify.stdout)
    if not signer_digests:
        raise AndroidSigningError(
            "apksigner verify did not report a signer certificate SHA-256 digest "
            "(expected a 'Signer #N' or '<scheme> Signer' certificate SHA-256 line)"
        )

    keytool = _find_tool("keytool")
    cert_pem, cert_der = _export_certificate(keytool, keystore, alias, store_password)
    cert_digest = hashlib.sha256(cert_der).hexdigest()
    if cert_digest not in {value.lower() for value in signer_digests}:
        raise AndroidSigningError(
            "APK signer certificate does not match the prepared keystore certificate "
            f"(APK signers: {signer_digests}, keystore: {cert_digest})"
        )

    out = Path(output_dir)
    out.mkdir(parents=True, exist_ok=True)
    basename = f"tsubasa-sharp-android-{version}-universal"
    apk_name = basename + ".apk"
    pem_name = basename + ".cert.pem"
    der_name = basename + ".cert.der"
    target_apk = out / apk_name
    shutil.copyfile(apk, target_apk)
    digest = write_sha256_sidecar(target_apk)
    verify_sha256_sidecar(target_apk)
    (out / pem_name).write_bytes(cert_pem)
    (out / der_name).write_bytes(cert_der)
    (out / "apksigner-verify.txt").write_text(verify.stdout, encoding="utf-8", newline="\n")

    summary: dict[str, object] = {
        "mode": mode,
        "apk": apk_name,
        "apkSha256": digest,
        "certificatePem": pem_name,
        "certificateDer": der_name,
        "certSha256": cert_digest,
        "certSha256Fingerprint": _fingerprint(cert_digest),
        "certDerSha256": hashlib.sha256(cert_der).hexdigest(),
        "apksignerVerified": True,
        "signerCount": len(signer_digests),
        "signerCertificates": sorted(signer_digests),
        "sourceApk": str(apk.relative_to(Path(workspace))).replace(os.sep, "/"),
        "commit": commit,
        "version": version,
    }
    (out / "android-signing.json").write_text(json.dumps(summary, indent=2) + "\n", encoding="utf-8", newline="\n")
    lines = [
        f"Android signing mode: {mode}" + (" (self-signed demo keystore generated for this run)" if mode == MODE_DEMO else " (keystore supplied from repository secrets)"),
        f"APK: {apk_name}",
        f"APK SHA-256: {digest}",
        f"Signer certificate SHA-256: {cert_digest}",
        f"Signer certificate SHA-256 fingerprint: {_fingerprint(cert_digest)}",
        "apksigner verify --verbose --print-certs: PASS",
        f"Certificate files: {pem_name}, {der_name}",
    ]
    (out / "signing-info.txt").write_text("\n".join(lines) + "\n", encoding="utf-8", newline="\n")
    return summary


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    subparsers = parser.add_subparsers(dest="command", required=True)

    prepare = subparsers.add_parser("prepare", help="prepare ephemeral or provided signing material")
    prepare.add_argument("--work-dir", required=True)
    prepare.add_argument("--env-output", required=True, help="file to append GITHUB_ENV assignments to")

    collect = subparsers.add_parser("collect", help="verify, rename and document the signed APK")
    collect.add_argument("--workspace", default=".")
    collect.add_argument("--prepare-dir", required=True)
    collect.add_argument("--output-dir", required=True)
    collect.add_argument("--version", required=True)
    collect.add_argument("--commit", required=True)
    collect.add_argument("--project-dir", default="src/TsubasaSharp.App.Avalonia")
    return parser


def main(argv: list[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    try:
        if args.command == "prepare":
            info = prepare_signing(args.work_dir, args.env_output)
            if info["mode"] == MODE_DEMO:
                print("Android signing material: mode=ephemeral-demo (ephemeral self-signed demo keystore generated; discarded after the job)")
            else:
                print("Android signing material: mode=provided-key (keystore and alias validated; values not printed)")
            return 0
        summary = collect_apk(
            workspace=args.workspace, prepare_dir=args.prepare_dir, output_dir=args.output_dir,
            version=args.version, commit=args.commit, project_dir=args.project_dir,
        )
        for line in (Path(args.output_dir) / "signing-info.txt").read_text(encoding="utf-8").splitlines():
            print(line)
        return 0
    except (OSError, AndroidSigningError, ValueError, KeyError) as exc:
        print(f"android signing: FAIL: {exc}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
