#!/usr/bin/env python3
"""Package a built iOS .app bundle as a self-signed or Apple Developer-signed IPA.

Input: the .app directory produced by `dotnet publish` for net11.0-ios (ios-arm64)
with the iOS workload installed on a macOS host.

--signing adhoc (default): the bundle must already be ad-hoc signed
(codesign --force --sign -, no provisioning profile, no Apple Developer account);
this script verifies that signature and writes
tsubasa-sharp-ios-<version>-selfsigned.ipa with its .sha256 sidecar.

--signing apple: the bundle and its embedded extension must be signed with an
Apple Developer distribution identity and embed their provisioning profiles. This
mode requires --team-id and --signing-metadata (the non-secret metadata written by
ios_sign.py prepare), verifies the signatures, entitlements and embedded profiles
of both bundles, and writes tsubasa-sharp-ios-<version>-applesigned.ipa, its .sha256
sidecar and ios-signing.json (the verification evidence consumed by
build_release.py).

Neither mode makes Network Extension activation work without a paid Apple team
whose App IDs, provisioning profiles and entitlements carry Network Extensions
and the shared App Group. An ad-hoc signature cannot activate the extension on a
stock device; an Apple Developer-signed IPA depends on valid certificates,
profiles and capabilities provided through the documented repository secrets.
"""
from __future__ import annotations

import argparse
import datetime as dt
import json
import plistlib
import re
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
import ios_sign

IPA_APP_NAME = "TsubasaSharp.App.app"
IPA_PREFIX = "Payload/" + IPA_APP_NAME + "/"
EXTENSION_BUNDLE_NAME = "TsubasaSharp.App.iOS.Extension.appex"
EXTENSION_BUNDLE_ID = BUNDLE_ID + ".PacketTunnel"
EXTENSION_POINT_ID = "com.apple.networkextension.packet-tunnel"
EXTENSION_PRINCIPAL_CLASS = "TsubasaPacketTunnelProvider"
MACHO_MAGICS = (b"\xcf\xfa\xed\xfe", b"\xce\xfa\xed\xfe")
SIGNING_MODE_ADHOC = ios_sign.MODE_ADHOC
SIGNING_MODE_APPLE = ios_sign.MODE_APPLE
APPLE_EVIDENCE_FILENAME = ios_sign.EVIDENCE_FILENAME
SHA1_RE = re.compile(r"^[0-9A-Fa-f]{40}$")


def ios_ipa_filename(version: str, signing: str = SIGNING_MODE_ADHOC) -> str:
    if signing == SIGNING_MODE_ADHOC:
        suffix = "selfsigned"
    elif signing == SIGNING_MODE_APPLE:
        suffix = "applesigned"
    else:
        raise PackagingError(f"unknown iOS signing mode: {signing!r}")
    return f"tsubasa-sharp-ios-{version}-{suffix}.ipa"


def _require_macos_tools(*names: str) -> None:
    if sys.platform != "darwin":
        raise PackagingError("packaging an iOS IPA requires a macOS host with codesign")
    missing = [name for name in names if shutil.which(name) is None]
    if missing:
        raise PackagingError("required macOS tool is not on PATH: " + ", ".join(missing))


def _run_codesign(arguments: list[str], action: str) -> subprocess.CompletedProcess:
    try:
        completed = subprocess.run(["codesign", *arguments], capture_output=True, text=True, check=False)
    except OSError as exc:
        raise PackagingError(f"{action}: cannot run codesign: {exc}") from exc
    if completed.returncode != 0:
        detail = (completed.stderr or completed.stdout or "").strip()[:2000]
        raise PackagingError(f"{action} (codesign exit {completed.returncode}): {detail}")
    return completed


def _verify_codesign(app: Path) -> None:
    _run_codesign(
        ["--verify", "--deep", "--strict", "--verbose=2", str(app)],
        f"codesign verification failed for {app.name}",
    )


def _verify_signature(app: Path) -> None:
    _require_macos_tools("codesign")
    _verify_codesign(app)
    info = _run_codesign(["-d", "--verbose=4", str(app)], f"cannot read the signature of {app.name}")
    details = (info.stderr or "") + (info.stdout or "")
    if "Signature=adhoc" not in details:
        raise PackagingError(
            "the iOS app is not ad-hoc signed (expected Signature=adhoc); "
            "use --signing apple for an Apple Developer-signed IPA"
        )
    print("codesign: ad-hoc signature verified")


def _parse_signature_details(text: str) -> dict:
    details = {"authorities": [], "identifier": None, "team_identifier": None, "adhoc": "Signature=adhoc" in text}
    for raw_line in text.splitlines():
        line = raw_line.strip()
        if line.startswith("Authority="):
            value = line.split("=", 1)[1].strip()
            if value and value not in details["authorities"]:
                details["authorities"].append(value)
        elif line.startswith("Identifier="):
            details["identifier"] = line.split("=", 1)[1].strip()
        elif line.startswith("TeamIdentifier="):
            details["team_identifier"] = line.split("=", 1)[1].strip()
    return details


def _check_apple_signature(details: dict, *, bundle_id: str, team_id: str, label: str) -> dict:
    if details["adhoc"]:
        raise PackagingError(f"{label} is ad-hoc signed, not signed with an Apple Developer identity")
    if details["team_identifier"] != team_id:
        raise PackagingError(
            f"{label} is signed for team {details['team_identifier']!r}, expected {team_id!r}"
        )
    if details["identifier"] != bundle_id:
        raise PackagingError(
            f"{label} signature identifier is {details['identifier']!r}, expected {bundle_id!r}"
        )
    if not details["authorities"]:
        raise PackagingError(f"{label} signature has no signing authority")
    return {
        "identifier": bundle_id,
        "teamIdentifier": team_id,
        "authorities": list(details["authorities"]),
        "adhoc": False,
    }


def _parse_entitlements_text(text: str) -> dict:
    start = text.find("<?xml")
    end = text.rfind("</plist>")
    if start != -1 and end != -1 and end > start:
        text = text[start:end + len("</plist>")]
    data = text.strip()
    if not data:
        raise PackagingError("codesign returned no entitlements for the signed bundle")
    try:
        entitlements = plistlib.loads(data.encode("utf-8"))
    except Exception as exc:
        raise PackagingError(f"cannot parse the signed entitlements: {exc}") from exc
    if not isinstance(entitlements, dict):
        raise PackagingError("the signed entitlements are not a dictionary")
    return entitlements


def _check_apple_entitlements(entitlements: dict, *, bundle_id: str, team_id: str, label: str) -> dict:
    application_identifier = f"{team_id}.{bundle_id}"
    if entitlements.get(ios_sign.APPLICATION_IDENTIFIER_ENTITLEMENT) != application_identifier:
        raise PackagingError(
            f"{label} signed application-identifier must be {application_identifier}"
        )
    if entitlements.get(ios_sign.TEAM_ID_ENTITLEMENT) != team_id:
        raise PackagingError(f"{label} signed team-identifier must be {team_id}")
    if entitlements.get(ios_sign.GET_TASK_ALLOW_ENTITLEMENT, False) is not False:
        raise PackagingError(f"{label} signed entitlements allow debugging; a distribution-signed build is required")
    network_extension = entitlements.get(ios_sign.NETWORK_EXTENSION_ENTITLEMENT)
    if not isinstance(network_extension, list) or ios_sign.PACKET_TUNNEL_PROVIDER not in network_extension:
        raise PackagingError(
            f"{label} signed entitlements do not grant {ios_sign.NETWORK_EXTENSION_ENTITLEMENT} = "
            f"{ios_sign.PACKET_TUNNEL_PROVIDER}"
        )
    groups = entitlements.get(ios_sign.APP_GROUPS_ENTITLEMENT)
    if not isinstance(groups, list) or ios_sign.APP_GROUP not in groups:
        raise PackagingError(f"{label} signed entitlements do not grant App Group {ios_sign.APP_GROUP}")
    return {
        ios_sign.APPLICATION_IDENTIFIER_ENTITLEMENT: application_identifier,
        ios_sign.TEAM_ID_ENTITLEMENT: team_id,
        ios_sign.NETWORK_EXTENSION_ENTITLEMENT: list(network_extension),
        ios_sign.APP_GROUPS_ENTITLEMENT: list(groups),
        ios_sign.GET_TASK_ALLOW_ENTITLEMENT: False,
    }


def _load_signing_metadata(path: str | Path, *, team_id: str) -> dict:
    source = Path(path)
    try:
        metadata = json.loads(source.read_text(encoding="utf-8"))
    except (OSError, ValueError) as exc:
        raise PackagingError(f"cannot read iOS signing metadata {source}: {exc}") from exc
    if not isinstance(metadata, dict) or metadata.get("mode") != SIGNING_MODE_APPLE:
        raise PackagingError("iOS signing metadata must describe a prepared Apple Developer signing identity")
    if metadata.get("teamId") != team_id:
        raise PackagingError(f"iOS signing metadata teamId {metadata.get('teamId')!r} does not match {team_id!r}")
    identity = metadata.get("identity")
    if (
        not isinstance(identity, dict)
        or not isinstance(identity.get("sha1"), str)
        or not SHA1_RE.fullmatch(identity["sha1"])
        or not isinstance(identity.get("name"), str)
        or not identity["name"].strip()
    ):
        raise PackagingError("iOS signing metadata identity must contain a certificate SHA-1 fingerprint and name")
    profiles = metadata.get("provisioningProfiles")
    if not isinstance(profiles, dict) or set(profiles) != {"app", "extension"}:
        raise PackagingError("iOS signing metadata must contain the app and extension provisioning profiles")
    for role in ("app", "extension"):
        profile = profiles[role]
        if (
            not isinstance(profile, dict)
            or not isinstance(profile.get("uuid"), str)
            or not ios_sign.PROFILE_UUID_RE.fullmatch(profile["uuid"])
        ):
            raise PackagingError(f"iOS signing metadata {role} provisioning profile has an invalid UUID")
    return metadata


def _verify_apple_signature(app: Path, team_id: str, metadata: dict) -> dict:
    _require_macos_tools("codesign", "security")
    _verify_codesign(app)
    extension = app / "PlugIns" / EXTENSION_BUNDLE_NAME
    signatures: dict[str, dict] = {}
    entitlements: dict[str, dict] = {}
    profiles: dict[str, dict] = {}
    for role, bundle, bundle_id, label in (
        ("app", app, BUNDLE_ID, "the iOS app"),
        ("extension", extension, EXTENSION_BUNDLE_ID, "the iOS app extension"),
    ):
        info = _run_codesign(["-d", "--verbose=4", str(bundle)], f"cannot read the signature of {bundle.name}")
        details_text = (info.stderr or "") + (info.stdout or "")
        parsed = _parse_signature_details(details_text)
        signatures[role] = _check_apple_signature(parsed, bundle_id=bundle_id, team_id=team_id, label=label)
        signed = _run_codesign(
            ["-d", "--entitlements", ":-", str(bundle)],
            f"cannot read the entitlements of {bundle.name}",
        )
        signed_text = (signed.stdout or "") + (signed.stderr or "")
        parsed_entitlements = _parse_entitlements_text(signed_text)
        entitlements[role] = _check_apple_entitlements(
            parsed_entitlements, bundle_id=bundle_id, team_id=team_id, label=label
        )
        profile_path = bundle / "embedded.mobileprovision"
        if profile_path.is_symlink() or not profile_path.is_file():
            raise PackagingError(f"{label} has no embedded.mobileprovision; the provisioning profile was not embedded")
        try:
            profile = ios_sign.decode_profile_file(profile_path)
            profile_summary = ios_sign.profile_metadata(profile, role=role, team_id=team_id)
        except ios_sign.IOSSigningError as exc:
            raise PackagingError(f"cannot verify the embedded provisioning profile of {label}: {exc}") from exc
        expected_uuid = metadata["provisioningProfiles"][role]["uuid"]
        if profile_summary["uuid"] != expected_uuid:
            raise PackagingError(
                f"{label} embeds provisioning profile {profile_summary['uuid']}, "
                f"expected {expected_uuid} from the configured repository secret"
            )
        profiles[role] = profile_summary
    return {"signatures": signatures, "entitlements": entitlements, "provisioningProfiles": profiles}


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
    signing: str = SIGNING_MODE_ADHOC,
    team_id: str | None = None,
    metadata_path: str | Path | None = None,
) -> Path:
    if signing not in ios_sign.SIGNING_MODES:
        raise PackagingError(f"signing must be one of {', '.join(ios_sign.SIGNING_MODES)}: {signing!r}")
    if signing == SIGNING_MODE_APPLE:
        if not isinstance(team_id, str) or not ios_sign.TEAM_ID_RE.fullmatch(team_id):
            raise PackagingError(
                "Apple Developer signing requires --team-id with a 10-character Apple team identifier"
            )
        if not verify_signature:
            raise PackagingError("Apple Developer signing requires signature verification; --skip-signature-check is not allowed")
        if metadata_path is None:
            raise PackagingError(
                "Apple Developer signing requires --signing-metadata written by ios_sign.py prepare"
            )
    elif team_id is not None or metadata_path is not None:
        raise PackagingError("--team-id and --signing-metadata are only valid with --signing apple")
    if not is_release_version(version):
        raise PackagingError(f"version must be strict SemVer without build metadata and at most 64 characters: {version!r}")
    if sys.platform != "darwin":
        raise PackagingError("packaging an iOS IPA requires a macOS host with codesign")
    app = Path(app_dir)
    _check_app(app, version)
    metadata: dict | None = None
    verified: dict | None = None
    if signing == SIGNING_MODE_APPLE:
        assert team_id is not None and metadata_path is not None
        metadata = _load_signing_metadata(metadata_path, team_id=team_id)
        verified = _verify_apple_signature(app, team_id, metadata)
        print("codesign: Apple Developer signature, entitlements and embedded profiles verified")
    elif verify_signature:
        _verify_signature(app)
    out = Path(output_dir)
    out.mkdir(parents=True, exist_ok=True)
    archive = out / ios_ipa_filename(version, signing)
    for item in app.rglob("*"):
        if item.is_symlink():
            raise PackagingError(f"symbolic links in the iOS app bundle are not supported: {item.relative_to(app)}")
    with tempfile.TemporaryDirectory(prefix="tsubasa-ios-package-", dir=str(out)) as temporary:
        # make_zip_from_dir prefixes every member with Payload/TsubasaSharp.App.app/.
        make_zip_from_dir(app, archive, prefix=IPA_PREFIX)
    digest = write_sha256_sidecar(archive)
    verify_sha256_sidecar(archive)
    if signing == SIGNING_MODE_APPLE:
        assert team_id is not None and metadata is not None and verified is not None
        evidence = {
            "schema": ios_sign.EVIDENCE_SCHEMA,
            "schemaVersion": ios_sign.SCHEMA_VERSION,
            "mode": SIGNING_MODE_APPLE,
            "version": version,
            "teamId": team_id,
            "ipa": archive.name,
            "ipaSha256": digest,
            "commit": commit,
            "generatedAt": dt.datetime.now(dt.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
            "identity": {
                "sha1": metadata["identity"]["sha1"].upper(),
                "name": metadata["identity"]["name"],
            },
            "signatures": verified["signatures"],
            "entitlements": verified["entitlements"],
            "provisioningProfiles": verified["provisioningProfiles"],
            "checks": {
                "codesignVerified": True,
                "entitlementsVerified": True,
                "provisioningProfilesVerified": True,
                "versionsVerified": True,
            },
        }
        try:
            ios_sign.validate_apple_evidence(evidence, version=version, ipa=archive.name, ipa_sha256=digest)
        except ios_sign.IOSSigningError as exc:
            raise PackagingError(f"generated iOS signing evidence is inconsistent: {exc}") from exc
        evidence_path = out / APPLE_EVIDENCE_FILENAME
        evidence_path.write_text(json.dumps(evidence, indent=2) + "\n", encoding="utf-8", newline="\n")
        print(f"Apple Developer signing evidence: {evidence_path}")
    print(f"packaged iOS IPA: {archive} sha256={digest}")
    return archive


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--app-dir", required=True)
    parser.add_argument("--version", required=True)
    parser.add_argument("--output-dir", required=True)
    parser.add_argument("--commit", default="unknown")
    parser.add_argument(
        "--signing", choices=ios_sign.SIGNING_MODES, default=SIGNING_MODE_ADHOC,
        help="adhoc packages the self-signed IPA; apple packages an Apple Developer-signed IPA",
    )
    parser.add_argument("--team-id", default=None, help="Apple Developer team identifier (with --signing apple)")
    parser.add_argument(
        "--signing-metadata", default=None,
        help="non-secret metadata written by ios_sign.py prepare (with --signing apple)",
    )
    parser.add_argument("--skip-signature-check", action="store_true", help="skip codesign verification (ad-hoc local experiments only)")
    args = parser.parse_args(argv)
    try:
        package_ios(
            app_dir=args.app_dir, version=args.version, output_dir=args.output_dir,
            commit=args.commit, verify_signature=not args.skip_signature_check,
            signing=args.signing, team_id=args.team_id, metadata_path=args.signing_metadata,
        )
    except (OSError, PackagingError, ValueError, ios_sign.IOSSigningError) as exc:
        print(f"package ios: FAIL: {exc}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
