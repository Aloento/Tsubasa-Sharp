#!/usr/bin/env python3
"""Prepare and describe optional Apple Developer signing for the iOS release IPA.

detect:
  Reads the six optional repository secrets from the environment. All six must be
  present for an Apple Developer-signed IPA; when none are present the workflow
  keeps the credential-free ad-hoc IPA. A partial set fails the job.

prepare:
  Runs on a macOS runner. It decodes the distribution certificate (PKCS#12) and
  the two provisioning profiles (host app and packet-tunnel extension), checks
  that both profiles belong to the same Apple Developer team and grant the
  expected identifiers, entitlements and certificate, imports the identity into
  an ephemeral keychain, installs the profiles and exports non-secret signing
  selection variables for the iOS publish step. Passwords and secret material
  are never printed or written to artifacts; the workflow deletes the keychain
  after packaging.

The metadata and evidence formats validated here are consumed by package_ios.py
and build_release.py. Static validation does not replace an Apple-signed build.
"""
from __future__ import annotations

import argparse
import base64
import binascii
import datetime as dt
import hashlib
import json
import os
import plistlib
import re
import secrets
import shutil
import subprocess
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

from package_desktop import BUNDLE_ID


APP_BUNDLE_ID = BUNDLE_ID
EXTENSION_BUNDLE_ID = f"{BUNDLE_ID}.PacketTunnel"
APP_GROUP = f"group.{BUNDLE_ID}"
NETWORK_EXTENSION_ENTITLEMENT = "com.apple.developer.networking.networkextension"
APP_GROUPS_ENTITLEMENT = "com.apple.security.application-groups"
PACKET_TUNNEL_PROVIDER = "packet-tunnel-provider"
APPLICATION_IDENTIFIER_ENTITLEMENT = "application-identifier"
TEAM_ID_ENTITLEMENT = "com.apple.developer.team-identifier"
GET_TASK_ALLOW_ENTITLEMENT = "get-task-allow"

SIGNING_ROLES = ("app", "extension")
ROLE_BUNDLE_IDS = {"app": APP_BUNDLE_ID, "extension": EXTENSION_BUNDLE_ID}
ROLE_LABELS = {"app": "host app", "extension": "packet-tunnel extension"}

MODE_ADHOC = "adhoc"
MODE_APPLE = "apple"
SIGNING_MODES = (MODE_ADHOC, MODE_APPLE)

ENV_P12_BASE64 = "IOS_SIGNING_P12_BASE64"
ENV_P12_PASSWORD = "IOS_SIGNING_P12_PASSWORD"
ENV_KEYCHAIN_PASSWORD = "IOS_SIGNING_KEYCHAIN_PASSWORD"
ENV_TEAM_ID = "IOS_TEAM_ID"
ENV_APP_PROFILE_BASE64 = "IOS_APP_PROVISIONING_PROFILE_BASE64"
ENV_EXTENSION_PROFILE_BASE64 = "IOS_EXTENSION_PROVISIONING_PROFILE_BASE64"
REQUIRED_SIGNING_ENV = (
    ENV_P12_BASE64,
    ENV_P12_PASSWORD,
    ENV_KEYCHAIN_PASSWORD,
    ENV_TEAM_ID,
    ENV_APP_PROFILE_BASE64,
    ENV_EXTENSION_PROFILE_BASE64,
)

ENV_SIGNING_MODE = "TSUBASA_IOS_SIGNING_MODE"
ENV_SIGNING_IDENTITY = "TSUBASA_IOS_SIGNING_IDENTITY"
ENV_SIGNING_KEYCHAIN = "TSUBASA_IOS_SIGNING_KEYCHAIN"
ENV_SIGNING_METADATA = "TSUBASA_IOS_SIGNING_METADATA"
ENV_APP_PROFILE_UUID = "TSUBASA_IOS_APP_PROFILE_UUID"
ENV_EXTENSION_PROFILE_UUID = "TSUBASA_IOS_EXTENSION_PROFILE_UUID"
ENV_TEAM_ID_OUTPUT = "TSUBASA_IOS_TEAM_ID"

PREPARE_SCHEMA = "tsubasa.ios-signing-prepare"
EVIDENCE_SCHEMA = "tsubasa.ios-signing"
SCHEMA_VERSION = 1
EVIDENCE_FILENAME = "ios-signing.json"
METADATA_FILENAME = "ios-signing-metadata.json"
KEYCHAIN_FILENAME = "ios-signing.keychain"

TEAM_ID_RE = re.compile(r"^[A-Z0-9]{10}$")
PROFILE_UUID_RE = re.compile(
    r"^[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}$"
)
SHA1_RE = re.compile(r"^[0-9A-Fa-f]{40}$")
ENV_NAME_RE = re.compile(r"^[A-Za-z_][A-Za-z0-9_]*$")
EXPIRES_AT_RE = re.compile(r"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z$")

_ENTITLEMENT_SNAPSHOT_KEYS = (
    APPLICATION_IDENTIFIER_ENTITLEMENT,
    TEAM_ID_ENTITLEMENT,
    NETWORK_EXTENSION_ENTITLEMENT,
    APP_GROUPS_ENTITLEMENT,
    GET_TASK_ALLOW_ENTITLEMENT,
)
_SIGNATURE_KEYS = ("identifier", "teamIdentifier", "authorities", "adhoc")
_PROFILE_EVIDENCE_KEYS = (
    "bundleId",
    "uuid",
    "name",
    "teamId",
    "distribution",
    "applicationIdentifier",
    "expiresAt",
    "developerCertificateSha1",
)
_CHECK_KEYS = (
    "codesignVerified",
    "entitlementsVerified",
    "provisioningProfilesVerified",
    "versionsVerified",
)
_EVIDENCE_KEYS = (
    "schema",
    "schemaVersion",
    "mode",
    "version",
    "teamId",
    "ipa",
    "ipaSha256",
    "commit",
    "generatedAt",
    "identity",
    "signatures",
    "entitlements",
    "provisioningProfiles",
    "checks",
)


class IOSSigningError(RuntimeError):
    """Raised when Apple Developer signing material or evidence is invalid."""


def _utc_now(now: dt.datetime | None = None) -> dt.datetime:
    if now is None:
        return dt.datetime.now(dt.timezone.utc)
    if now.tzinfo is None:
        return now.replace(tzinfo=dt.timezone.utc)
    return now.astimezone(dt.timezone.utc)


def _iso_utc(value: dt.datetime) -> str:
    return value.astimezone(dt.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


def signing_mode(env: dict[str, str] | os._Environ[str] | None = None) -> str:
    """Return adhoc when no signing secrets exist; apple when all six are present."""
    source = os.environ if env is None else env
    present = {name: (source.get(name) or "") for name in REQUIRED_SIGNING_ENV}
    configured = [name for name, value in present.items() if value != ""]
    if not configured:
        return MODE_ADHOC
    missing = [name for name, value in present.items() if value == ""]
    if missing:
        raise IOSSigningError(
            "Apple Developer signing secrets must be configured together (all six or none); missing: "
            + ", ".join(missing)
        )
    if not TEAM_ID_RE.fullmatch(present[ENV_TEAM_ID].strip()):
        raise IOSSigningError(f"{ENV_TEAM_ID} must be a 10-character Apple Developer team identifier")
    return MODE_APPLE


def decode_base64_secret(value: str, name: str) -> bytes:
    text = "".join(str(value).split())
    if not text:
        raise IOSSigningError(f"{name} is empty")
    try:
        data = base64.b64decode(text, validate=True)
    except (binascii.Error, ValueError) as exc:
        raise IOSSigningError(f"{name} is not valid base64: {exc}") from exc
    if not data:
        raise IOSSigningError(f"{name} decoded to an empty file")
    return data


def profile_metadata(
    profile: dict,
    *,
    role: str,
    team_id: str,
    now: dt.datetime | None = None,
) -> dict:
    """Validate one decoded provisioning profile and return its non-secret summary."""
    label = ROLE_LABELS.get(role)
    bundle_id = ROLE_BUNDLE_IDS.get(role)
    if label is None or bundle_id is None:
        raise IOSSigningError(f"unknown provisioning profile role: {role}")
    if not isinstance(profile, dict):
        raise IOSSigningError(f"the {label} provisioning profile is not a dictionary")
    if not isinstance(team_id, str) or not TEAM_ID_RE.fullmatch(team_id):
        raise IOSSigningError("the Apple Developer team identifier must be 10 uppercase letters or digits")
    name = profile.get("Name")
    if not isinstance(name, str) or not name.strip():
        raise IOSSigningError(f"the {label} provisioning profile has no Name")
    profile_uuid = profile.get("UUID")
    if not isinstance(profile_uuid, str) or not PROFILE_UUID_RE.fullmatch(profile_uuid):
        raise IOSSigningError(f"the {label} provisioning profile has an invalid UUID")
    teams = profile.get("TeamIdentifier")
    if not isinstance(teams, list) or team_id not in teams:
        raise IOSSigningError(f"the {label} provisioning profile does not belong to Apple Developer team {team_id}")
    entitlements = profile.get("Entitlements")
    if not isinstance(entitlements, dict):
        raise IOSSigningError(f"the {label} provisioning profile has no Entitlements dictionary")
    application_identifier = f"{team_id}.{bundle_id}"
    if entitlements.get(APPLICATION_IDENTIFIER_ENTITLEMENT) != application_identifier:
        raise IOSSigningError(
            f"the {label} provisioning profile application-identifier must be {application_identifier}"
        )
    if entitlements.get(TEAM_ID_ENTITLEMENT) != team_id:
        raise IOSSigningError(f"the {label} provisioning profile team-identifier does not match {team_id}")
    if entitlements.get(GET_TASK_ALLOW_ENTITLEMENT, False) is not False:
        raise IOSSigningError(
            f"the {label} provisioning profile is a development profile (get-task-allow is true); "
            "a distribution profile is required"
        )
    network_extension = entitlements.get(NETWORK_EXTENSION_ENTITLEMENT)
    if not isinstance(network_extension, list) or PACKET_TUNNEL_PROVIDER not in network_extension:
        raise IOSSigningError(
            f"the {label} provisioning profile does not grant {NETWORK_EXTENSION_ENTITLEMENT} = "
            f"{PACKET_TUNNEL_PROVIDER}"
        )
    groups = entitlements.get(APP_GROUPS_ENTITLEMENT)
    if not isinstance(groups, list) or APP_GROUP not in groups:
        raise IOSSigningError(f"the {label} provisioning profile does not grant App Group {APP_GROUP}")
    expiration = profile.get("ExpirationDate")
    if not isinstance(expiration, dt.datetime):
        raise IOSSigningError(f"the {label} provisioning profile has no ExpirationDate")
    expires = expiration if expiration.tzinfo is not None else expiration.replace(tzinfo=dt.timezone.utc)
    expires = expires.astimezone(dt.timezone.utc)
    if expires <= _utc_now(now):
        raise IOSSigningError(f"the {label} provisioning profile expired at {_iso_utc(expires)}")
    certificates = profile.get("DeveloperCertificates")
    if (
        not isinstance(certificates, list)
        or not certificates
        or not all(isinstance(item, bytes) and item for item in certificates)
    ):
        raise IOSSigningError(f"the {label} provisioning profile has no DeveloperCertificates")
    fingerprints = sorted({hashlib.sha1(item).hexdigest().upper() for item in certificates})
    if profile.get("ProvisionsAllDevices") is True:
        distribution = "enterprise"
    elif profile.get("ProvisionedDevices"):
        distribution = "ad-hoc"
    else:
        distribution = "app-store"
    return {
        "bundleId": bundle_id,
        "uuid": profile_uuid,
        "name": name,
        "teamId": team_id,
        "distribution": distribution,
        "applicationIdentifier": application_identifier,
        "expiresAt": _iso_utc(expires),
        "developerCertificateSha1": fingerprints,
    }


_KEYCHAIN_IDENTITY_RE = re.compile(
    r'^\s*\d+\)\s+([0-9A-Fa-f]{40})\s+"(.+)"\s*$', re.MULTILINE
)


def parse_keychain_identities(output: str) -> list[tuple[str, str]]:
    """Parse `security find-identity -v -p codesigning` output."""
    return [
        (match.group(1).upper(), match.group(2))
        for match in _KEYCHAIN_IDENTITY_RE.finditer(output)
    ]


def select_signing_identity(
    identities: list[tuple[str, str]], certificate_sha1s: list[str]
) -> tuple[str, str]:
    if not certificate_sha1s:
        raise IOSSigningError("the provisioning profiles do not list any signing certificate")
    allowed = {value.upper() for value in certificate_sha1s}
    matches = [(sha1.upper(), name) for sha1, name in identities if sha1.upper() in allowed]
    if not matches:
        raise IOSSigningError(
            "no valid signing identity in the ephemeral keychain matches the certificates listed in both "
            "provisioning profiles; provide an Apple Distribution certificate with its private key that is "
            "listed in those profiles, together with its trust chain"
        )
    if len(matches) == 1:
        return matches[0]
    distribution = [pair for pair in matches if "Distribution" in pair[1]]
    if len(distribution) == 1:
        return distribution[0]
    details = "; ".join(f"{sha1} {name}" for sha1, name in matches)
    raise IOSSigningError(
        f"multiple valid signing identities match the provisioning profiles ({details}); "
        "include only the Apple Distribution certificate and private key in the p12 secret"
    )


def _write_secret_file(path: Path, data: bytes) -> None:
    path.write_bytes(data)
    try:
        path.chmod(0o600)
    except OSError:
        pass


def install_provisioning_profile(data: bytes, profile_uuid: str, home: str | Path | None = None) -> list[Path]:
    if not PROFILE_UUID_RE.fullmatch(profile_uuid):
        raise IOSSigningError("cannot install a provisioning profile with an invalid UUID")
    base = Path.home() if home is None else Path(home)
    written: list[Path] = []
    for relative in (
        Path("Library/Developer/Xcode/UserData/Provisioning Profiles"),
        Path("Library/MobileDevice/Provisioning Profiles"),
    ):
        directory = base / relative
        directory.mkdir(parents=True, exist_ok=True)
        target = directory / f"{profile_uuid}.mobileprovision"
        _write_secret_file(target, data)
        written.append(target)
    return written


def append_github_env(path: str | Path, values: dict[str, str]) -> None:
    """Append heredoc-safe GitHub Actions environment variables."""
    destination = Path(path)
    destination.parent.mkdir(parents=True, exist_ok=True)
    with open(destination, "a", encoding="utf-8", newline="\n") as handle:
        for name, value in values.items():
            if not ENV_NAME_RE.fullmatch(name):
                raise IOSSigningError(f"invalid environment variable name: {name!r}")
            text = str(value)
            delimiter = "__TSB_IOS_SIGNING_EOF__"
            while delimiter in text:
                delimiter = "__TSB_IOS_SIGNING_" + secrets.token_hex(8) + "__"
            handle.write(f"{name}<<{delimiter}\n{text}\n{delimiter}\n")


def append_github_output(path: str | Path, values: dict[str, str]) -> None:
    destination = Path(path)
    destination.parent.mkdir(parents=True, exist_ok=True)
    with open(destination, "a", encoding="utf-8", newline="\n") as handle:
        for name, value in values.items():
            if not ENV_NAME_RE.fullmatch(name):
                raise IOSSigningError(f"invalid step output name: {name!r}")
            text = str(value)
            if "\n" in text or "\r" in text:
                raise IOSSigningError(f"step output {name} must be a single line")
            handle.write(f"{name}={text}\n")


def _run_tool(command: list[str], action: str) -> str:
    try:
        completed = subprocess.run(
            command,
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            check=False,
        )
    except OSError as exc:
        raise IOSSigningError(f"{action}: {exc}") from exc
    if completed.returncode != 0:
        detail = (completed.stderr or completed.stdout or "").strip()
        raise IOSSigningError(f"{action} failed (exit {completed.returncode}): {detail[:2000]}")
    return completed.stdout


def _require_macos_tools(names: tuple[str, ...]) -> None:
    if sys.platform != "darwin":
        raise IOSSigningError("preparing Apple Developer signing requires a macOS runner")
    missing = [name for name in names if shutil.which(name) is None]
    if missing:
        raise IOSSigningError("required macOS tool is not on PATH: " + ", ".join(missing))


def decode_profile_file(path: str | Path, *, run=None) -> dict:
    runner = _run_tool if run is None else run
    source = Path(path)
    completed = runner(
        ["security", "cms", "-D", "-i", str(source)],
        f"decoding provisioning profile {source.name}",
    )
    output = completed.stdout if hasattr(completed, "stdout") else completed
    try:
        document = plistlib.loads(output.encode("utf-8") if isinstance(output, str) else output)
    except Exception as exc:
        raise IOSSigningError(f"cannot parse provisioning profile {source.name}: {exc}") from exc
    if not isinstance(document, dict):
        raise IOSSigningError(f"provisioning profile {source.name} is not a dictionary")
    return document


def prepare_signing(
    *,
    work_dir: str | Path,
    github_env: str | Path,
    github_output: str | Path | None = None,
    env: dict[str, str] | os._Environ[str] | None = None,
    home: str | Path | None = None,
    platform_name: str | None = None,
    run=None,
    now: dt.datetime | None = None,
) -> dict:
    """Prepare the ephemeral keychain and profiles, export signing variables, return metadata."""
    source = os.environ if env is None else env
    if signing_mode(source) != MODE_APPLE:
        raise IOSSigningError("Apple Developer signing is not configured; no signing secrets were provided")
    if (platform_name or sys.platform) != "darwin":
        raise IOSSigningError("preparing Apple Developer signing requires a macOS runner")
    if run is None:
        _require_macos_tools(("security", "codesign"))
        runner = _run_tool
    else:
        runner = run

    p12 = decode_base64_secret(source[ENV_P12_BASE64], ENV_P12_BASE64)
    app_profile_data = decode_base64_secret(source[ENV_APP_PROFILE_BASE64], ENV_APP_PROFILE_BASE64)
    extension_profile_data = decode_base64_secret(
        source[ENV_EXTENSION_PROFILE_BASE64], ENV_EXTENSION_PROFILE_BASE64
    )
    p12_password = source[ENV_P12_PASSWORD]
    keychain_password = source[ENV_KEYCHAIN_PASSWORD]
    team_id = source[ENV_TEAM_ID].strip()

    work = Path(work_dir)
    work.mkdir(parents=True, exist_ok=True)
    try:
        work.chmod(0o700)
    except OSError:
        pass
    p12_path = work / "signing-certificate.p12"
    app_profile_path = work / "app.mobileprovision"
    extension_profile_path = work / "extension.mobileprovision"
    _write_secret_file(p12_path, p12)
    _write_secret_file(app_profile_path, app_profile_data)
    _write_secret_file(extension_profile_path, extension_profile_data)

    app_profile = decode_profile_file(app_profile_path, run=runner)
    extension_profile = decode_profile_file(extension_profile_path, run=runner)
    app_meta = profile_metadata(app_profile, role="app", team_id=team_id, now=now)
    extension_meta = profile_metadata(extension_profile, role="extension", team_id=team_id, now=now)
    shared_fingerprints = sorted(
        set(app_meta["developerCertificateSha1"]) & set(extension_meta["developerCertificateSha1"])
    )
    if not shared_fingerprints:
        raise IOSSigningError(
            "the host app and extension provisioning profiles do not share a developer certificate"
        )

    keychain = work / KEYCHAIN_FILENAME
    keychain_db = work / f"{KEYCHAIN_FILENAME}-db"
    if keychain.exists() or keychain_db.exists():
        raise IOSSigningError(f"refusing to reuse an existing signing keychain in {work}")
    runner(
        ["security", "create-keychain", "-p", keychain_password, str(keychain)],
        "creating the ephemeral signing keychain",
    )
    actual_keychain = keychain_db if keychain_db.is_file() else keychain
    if not actual_keychain.is_file():
        raise IOSSigningError("security create-keychain did not create the ephemeral signing keychain")
    runner(
        ["security", "set-keychain-settings", "-lut", "21600", str(actual_keychain)],
        "configuring the ephemeral signing keychain",
    )
    runner(
        ["security", "unlock-keychain", "-p", keychain_password, str(actual_keychain)],
        "unlocking the ephemeral signing keychain",
    )
    runner(
        [
            "security",
            "import",
            str(p12_path),
            "-P",
            p12_password,
            "-A",
            "-t",
            "cert",
            "-f",
            "pkcs12",
            "-k",
            str(actual_keychain),
        ],
        "importing the signing certificate into the ephemeral keychain",
    )
    runner(
        [
            "security",
            "set-key-partition-list",
            "-S",
            "apple-tool:,apple:",
            "-s",
            "-k",
            keychain_password,
            str(actual_keychain),
        ],
        "authorizing non-interactive access to the signing key",
    )
    identities_output = runner(
        ["security", "find-identity", "-v", "-p", "codesigning", str(actual_keychain)],
        "listing code-signing identities in the ephemeral keychain",
    )
    identities_text = identities_output.stdout if hasattr(identities_output, "stdout") else identities_output
    identities = parse_keychain_identities(identities_text)
    sha1, identity_name = select_signing_identity(identities, shared_fingerprints)

    install_provisioning_profile(app_profile_data, app_meta["uuid"], home=home)
    install_provisioning_profile(extension_profile_data, extension_meta["uuid"], home=home)

    metadata = {
        "schema": PREPARE_SCHEMA,
        "schemaVersion": SCHEMA_VERSION,
        "mode": MODE_APPLE,
        "teamId": team_id,
        "identity": {"sha1": sha1, "name": identity_name},
        "provisioningProfiles": {"app": app_meta, "extension": extension_meta},
    }
    metadata_path = work / METADATA_FILENAME
    metadata_path.write_text(json.dumps(metadata, indent=2) + "\n", encoding="utf-8", newline="\n")
    try:
        metadata_path.chmod(0o600)
    except OSError:
        pass

    append_github_env(
        github_env,
        {
            ENV_SIGNING_MODE: MODE_APPLE,
            ENV_SIGNING_IDENTITY: sha1,
            ENV_SIGNING_KEYCHAIN: str(actual_keychain),
            ENV_SIGNING_METADATA: str(metadata_path),
            ENV_APP_PROFILE_UUID: app_meta["uuid"],
            ENV_EXTENSION_PROFILE_UUID: extension_meta["uuid"],
            ENV_TEAM_ID_OUTPUT: team_id,
        },
    )
    if github_output is not None:
        append_github_output(
            github_output,
            {
                "identity_sha1": sha1,
                "app_profile_uuid": app_meta["uuid"],
                "extension_profile_uuid": extension_meta["uuid"],
            },
        )
    return metadata


def _mapping(value, where: str) -> dict:
    if not isinstance(value, dict):
        raise IOSSigningError(f"{where} must be an object")
    return value


def _exact_keys(value: dict, keys: tuple[str, ...], where: str) -> None:
    missing = [key for key in keys if key not in value]
    if missing:
        raise IOSSigningError(f"{where} is missing: {', '.join(missing)}")
    unknown = sorted(set(value) - set(keys))
    if unknown:
        raise IOSSigningError(f"{where} has unexpected fields: {', '.join(unknown)}")


def _string_list(value, where: str) -> list[str]:
    if not isinstance(value, list) or not value or not all(isinstance(item, str) and item for item in value):
        raise IOSSigningError(f"{where} must be a non-empty array of strings")
    return list(value)


def validate_apple_evidence(
    document: dict,
    *,
    version: str,
    ipa: str,
    ipa_sha256: str,
) -> dict:
    """Validate Apple-signed IPA evidence written by package_ios.py."""
    evidence = _mapping(document, "iOS signing evidence")
    _exact_keys(evidence, _EVIDENCE_KEYS, "iOS signing evidence")
    if evidence["schema"] != EVIDENCE_SCHEMA:
        raise IOSSigningError(f"iOS signing evidence schema must be {EVIDENCE_SCHEMA}")
    if evidence["schemaVersion"] != SCHEMA_VERSION or isinstance(evidence["schemaVersion"], bool):
        raise IOSSigningError("iOS signing evidence schemaVersion must be 1")
    if evidence["mode"] != MODE_APPLE:
        raise IOSSigningError("iOS signing evidence mode must be apple")
    if evidence["version"] != version:
        raise IOSSigningError("iOS signing evidence version does not match the release version")
    if evidence["ipa"] != ipa:
        raise IOSSigningError("iOS signing evidence ipa does not name the Apple-signed IPA")
    if evidence["ipaSha256"] != ipa_sha256:
        raise IOSSigningError("iOS signing evidence ipaSha256 does not match the Apple-signed IPA")
    commit = evidence["commit"]
    if not isinstance(commit, str) or not commit:
        raise IOSSigningError("iOS signing evidence commit must be a non-empty string")
    generated_at = evidence["generatedAt"]
    if not isinstance(generated_at, str) or not EXPIRES_AT_RE.fullmatch(generated_at):
        raise IOSSigningError("iOS signing evidence generatedAt must be a UTC timestamp")
    team_id = evidence["teamId"]
    if not isinstance(team_id, str) or not TEAM_ID_RE.fullmatch(team_id):
        raise IOSSigningError("iOS signing evidence teamId must be a 10-character Apple Developer team identifier")
    identity = _mapping(evidence["identity"], "iOS signing evidence identity")
    _exact_keys(identity, ("sha1", "name"), "iOS signing evidence identity")
    identity_sha1 = identity["sha1"]
    if not isinstance(identity_sha1, str) or not SHA1_RE.fullmatch(identity_sha1):
        raise IOSSigningError("iOS signing evidence identity.sha1 must be a 40-character SHA-1 fingerprint")
    identity_sha1 = identity_sha1.upper()
    identity_name = identity["name"]
    if not isinstance(identity_name, str) or not identity_name.strip():
        raise IOSSigningError("iOS signing evidence identity.name must be non-empty")
    checks = _mapping(evidence["checks"], "iOS signing evidence checks")
    _exact_keys(checks, _CHECK_KEYS, "iOS signing evidence checks")
    for key in _CHECK_KEYS:
        if checks[key] is not True:
            raise IOSSigningError(f"iOS signing evidence checks.{key} must be true")

    signatures = _mapping(evidence["signatures"], "iOS signing evidence signatures")
    entitlements = _mapping(evidence["entitlements"], "iOS signing evidence entitlements")
    profiles = _mapping(evidence["provisioningProfiles"], "iOS signing evidence provisioningProfiles")
    for container, label in (
        (signatures, "signatures"),
        (entitlements, "entitlements"),
        (profiles, "provisioningProfiles"),
    ):
        _exact_keys(container, SIGNING_ROLES, f"iOS signing evidence {label}")

    normalized_signatures: dict[str, dict] = {}
    normalized_entitlements: dict[str, dict] = {}
    normalized_profiles: dict[str, dict] = {}
    for role in SIGNING_ROLES:
        bundle_id = ROLE_BUNDLE_IDS[role]
        label = ROLE_LABELS[role]
        where = f"iOS signing evidence {role}"
        signature = _mapping(signatures[role], f"{where} signature")
        _exact_keys(signature, _SIGNATURE_KEYS, f"{where} signature")
        if signature["identifier"] != bundle_id:
            raise IOSSigningError(f"the {label} signature identifier must be {bundle_id}")
        if signature["teamIdentifier"] != team_id:
            raise IOSSigningError(f"the {label} signature team identifier must be {team_id}")
        if signature["adhoc"] is not False:
            raise IOSSigningError(f"the {label} signature must not be ad-hoc")
        authorities = _string_list(signature["authorities"], f"{where} signature authorities")
        normalized_signatures[role] = {
            "identifier": bundle_id,
            "teamIdentifier": team_id,
            "authorities": authorities,
            "adhoc": False,
        }

        entitlement = _mapping(entitlements[role], f"{where} entitlements")
        _exact_keys(entitlement, _ENTITLEMENT_SNAPSHOT_KEYS, f"{where} entitlements")
        application_identifier = f"{team_id}.{bundle_id}"
        if entitlement[APPLICATION_IDENTIFIER_ENTITLEMENT] != application_identifier:
            raise IOSSigningError(f"the {label} entitlements application-identifier must be {application_identifier}")
        if entitlement[TEAM_ID_ENTITLEMENT] != team_id:
            raise IOSSigningError(f"the {label} entitlements team-identifier must be {team_id}")
        if entitlement[GET_TASK_ALLOW_ENTITLEMENT] is not False:
            raise IOSSigningError(f"the {label} signed entitlements must not allow debugging")
        network_extension = _string_list(
            entitlement[NETWORK_EXTENSION_ENTITLEMENT], f"{where} network extension entitlements"
        )
        if PACKET_TUNNEL_PROVIDER not in network_extension:
            raise IOSSigningError(
                f"the {label} entitlements must grant {NETWORK_EXTENSION_ENTITLEMENT} = {PACKET_TUNNEL_PROVIDER}"
            )
        groups = _string_list(entitlement[APP_GROUPS_ENTITLEMENT], f"{where} App Group entitlements")
        if APP_GROUP not in groups:
            raise IOSSigningError(f"the {label} entitlements must grant App Group {APP_GROUP}")
        normalized_entitlements[role] = {
            APPLICATION_IDENTIFIER_ENTITLEMENT: application_identifier,
            TEAM_ID_ENTITLEMENT: team_id,
            NETWORK_EXTENSION_ENTITLEMENT: network_extension,
            APP_GROUPS_ENTITLEMENT: groups,
            GET_TASK_ALLOW_ENTITLEMENT: False,
        }

        profile = _mapping(profiles[role], f"{where} provisioning profile")
        _exact_keys(profile, _PROFILE_EVIDENCE_KEYS, f"{where} provisioning profile")
        profile_uuid = profile["uuid"]
        if not isinstance(profile_uuid, str) or not PROFILE_UUID_RE.fullmatch(profile_uuid):
            raise IOSSigningError(f"the {label} provisioning profile UUID is invalid")
        profile_name = profile["name"]
        if not isinstance(profile_name, str) or not profile_name.strip():
            raise IOSSigningError(f"the {label} provisioning profile name must be non-empty")
        if profile["bundleId"] != bundle_id:
            raise IOSSigningError(f"the {label} provisioning profile bundleId must be {bundle_id}")
        if profile["teamId"] != team_id:
            raise IOSSigningError(f"the {label} provisioning profile teamId must be {team_id}")
        if profile["applicationIdentifier"] != application_identifier:
            raise IOSSigningError(f"the {label} provisioning profile applicationIdentifier is invalid")
        if profile["distribution"] not in ("app-store", "ad-hoc", "enterprise"):
            raise IOSSigningError(f"the {label} provisioning profile distribution type is invalid")
        expires_at = profile["expiresAt"]
        if not isinstance(expires_at, str) or not EXPIRES_AT_RE.fullmatch(expires_at):
            raise IOSSigningError(f"the {label} provisioning profile expiresAt must be a UTC timestamp")
        certificate_sha1s = _string_list(
            profile["developerCertificateSha1"], f"{where} provisioning profile developerCertificateSha1"
        )
        if not all(SHA1_RE.fullmatch(value) for value in certificate_sha1s):
            raise IOSSigningError(f"the {label} provisioning profile developerCertificateSha1 is invalid")
        normalized_certificates = [value.upper() for value in certificate_sha1s]
        if identity_sha1 not in normalized_certificates:
            raise IOSSigningError(
                f"the signing identity {identity_sha1} is not listed in the {label} provisioning profile"
            )
        normalized_profiles[role] = {
            "bundleId": bundle_id,
            "uuid": profile_uuid,
            "name": profile_name,
            "teamId": team_id,
            "distribution": profile["distribution"],
            "applicationIdentifier": application_identifier,
            "expiresAt": expires_at,
            "developerCertificateSha1": normalized_certificates,
        }

    return {
        "schema": EVIDENCE_SCHEMA,
        "schemaVersion": SCHEMA_VERSION,
        "mode": MODE_APPLE,
        "version": version,
        "teamId": team_id,
        "ipa": ipa,
        "ipaSha256": ipa_sha256,
        "commit": commit,
        "generatedAt": generated_at,
        "identity": {"sha1": identity_sha1, "name": identity_name},
        "signatures": normalized_signatures,
        "entitlements": normalized_entitlements,
        "provisioningProfiles": normalized_profiles,
        "checks": {key: True for key in _CHECK_KEYS},
    }


def _build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description=__doc__)
    subparsers = parser.add_subparsers(dest="command", required=True)
    detect = subparsers.add_parser("detect", help="choose ad-hoc or Apple Developer signing from secrets")
    detect.add_argument("--github-output", required=True)
    prepare = subparsers.add_parser("prepare", help="import the Apple Developer certificate and profiles on macOS")
    prepare.add_argument("--work-dir", required=True)
    prepare.add_argument("--github-env", required=True)
    prepare.add_argument("--github-output", default=None)
    return parser


def main(argv: list[str] | None = None) -> int:
    args = _build_parser().parse_args(argv)
    try:
        if args.command == "detect":
            mode = signing_mode()
            append_github_output(
                args.github_output,
                {"signing_mode": mode, "apple_signed": "true" if mode == MODE_APPLE else "false"},
            )
            print(f"iOS signing mode: {mode}")
            return 0
        metadata = prepare_signing(
            work_dir=args.work_dir,
            github_env=args.github_env,
            github_output=args.github_output,
        )
        identity = metadata["identity"]
        profiles = metadata["provisioningProfiles"]
        print("Apple Developer signing prepared:")
        print(f"  signing identity: {identity['sha1']} {identity['name']}")
        print(f"  team: {metadata['teamId']}")
        print(f"  host app profile: {profiles['app']['uuid']} ({profiles['app']['distribution']})")
        print(
            f"  extension profile: {profiles['extension']['uuid']} ({profiles['extension']['distribution']})"
        )
        return 0
    except (OSError, ValueError, IOSSigningError) as exc:
        print(f"ios signing: FAIL: {exc}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
