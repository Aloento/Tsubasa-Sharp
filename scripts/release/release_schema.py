"""Schemas and validation for Tsubasa-Sharp release, rollout and update documents.

Mirrors the signed Rollout manifest contract (tsubasa.release-manifest,
schemaVersion 1) in src/TsubasaSharp.Rollout and defines the planned update feed
(tsubasa.update-feed, schemaVersion 1). No cryptographic verification happens
here; callers verify signatures before trusting fields.
"""
from __future__ import annotations

import base64
import binascii
import datetime as _dt
import re
from typing import Any, Iterable


SCHEMA_MANIFEST = "tsubasa.release-manifest"
SCHEMA_UPDATE_FEED = "tsubasa.update-feed"
SCHEMA_RELEASE_BUNDLE = "tsubasa.release-bundle"
SIGNATURE_ALGORITHM = "ecdsa-p256-sha256"
SCHEMA_VERSION = 1
MAX_MANIFEST_BYTES = 64 * 1024
MAX_RELEASE_NOTES = 16_384
MAX_ARTIFACT_PATH = 256

FEED_PLATFORMS = ("windows", "linux", "macos", "android")
FEED_KINDS = ("installer", "cli", "desktop", "apk")
MAX_FEED_ASSETS = 128


class SchemaError(ValueError):
    """Raised when a manifest, feed or bundle violates its contract."""


_SEMVER_RE = re.compile(
    r"^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)"
    r"(?:-((?:0|[1-9][0-9]*|[0-9]*[A-Za-z-][0-9A-Za-z-]*)(?:\.(?:0|[1-9][0-9]*|[0-9]*[A-Za-z-][0-9A-Za-z-]*))*))?"
    r"(?:\+([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?$"
)
_RID_RE = re.compile(r"^[a-z0-9](?:[a-z0-9.-]{0,62}[a-z0-9])?$")
_KEY_ID_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._:-]{0,63}$")
_SHA256_RE = re.compile(r"^[0-9a-f]{64}$")
_COMMIT_RE = re.compile(r"^[0-9a-f]{7,40}$")
_CHANNEL_RE = re.compile(r"^[a-z0-9][a-z0-9-]{0,31}$")
_ABI_RE = re.compile(r"^[a-z0-9][a-z0-9_-]{0,31}$")
_UTC_RE = re.compile(
    r"^(\d{4})-(\d{2})-(\d{2})T(\d{2}):(\d{2}):(\d{2})(?:\.(\d{1,7}))?(Z|\+00:00)$"
)
_WINDOWS_DEVICE_NAMES = {
    "CON", "PRN", "AUX", "NUL",
    "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
    "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
}


def _is_json_int(value: Any) -> bool:
    return isinstance(value, int) and not isinstance(value, bool)


def _require_object(value: Any, where: str) -> dict[str, Any]:
    if not isinstance(value, dict):
        raise SchemaError(f"{where} must be a JSON object")
    return value


def _require_keys(obj: dict[str, Any], required: Iterable[str], optional: Iterable[str], where: str) -> None:
    required_set = set(required)
    allowed = required_set | set(optional)
    missing = sorted(required_set - set(obj))
    if missing:
        names = ", ".join(missing)
        raise SchemaError(f"{where} is missing required properties: {names}")
    unknown = sorted(set(obj) - allowed)
    if unknown:
        names = ", ".join(unknown)
        raise SchemaError(f"{where} contains unknown properties: {names}")


def _require_string(value: Any, where: str) -> str:
    if not isinstance(value, str):
        raise SchemaError(f"{where} must be a string")
    return value


def _require_int(value: Any, where: str) -> int:
    if not _is_json_int(value):
        raise SchemaError(f"{where} must be an integer")
    return value


def validate_key_id(key_id: Any, where: str = "signature.keyId") -> str:
    key_id = _require_string(key_id, where)
    if not _KEY_ID_RE.fullmatch(key_id):
        raise SchemaError(f"{where} must be 1-64 characters, start with a letter or digit, and contain only letters, digits, '.', '-', '_' or ':'")
    return key_id


def validate_sha256(value: Any, where: str = "sha256") -> str:
    value = _require_string(value, where)
    if not _SHA256_RE.fullmatch(value):
        raise SchemaError(f"{where} must be exactly 64 lowercase hexadecimal characters")
    return value


def validate_runtime_identifier(value: Any, where: str = "runtimeIdentifier") -> str:
    value = _require_string(value, where)
    if not _RID_RE.fullmatch(value):
        raise SchemaError(f"{where} is not a valid .NET runtime identifier")
    return value


def validate_channel(value: Any, where: str = "channel") -> str:
    value = _require_string(value, where)
    if not _CHANNEL_RE.fullmatch(value):
        raise SchemaError(f"{where} must be lowercase letters, digits and hyphens (1-32 characters, starting alphanumeric)")
    return value


def validate_iso_utc(value: Any, where: str = "publishedAt") -> str:
    value = _require_string(value, where)
    match = _UTC_RE.fullmatch(value)
    if not match:
        raise SchemaError(f"{where} must be an ISO-8601 UTC timestamp ending in Z or +00:00")
    normalized = value[:-1] + "+00:00" if value.endswith("Z") else value
    try:
        parsed = _dt.datetime.fromisoformat(normalized)
    except ValueError as exc:
        raise SchemaError(f"{where} is not a valid calendar timestamp") from exc
    if parsed.tzinfo is None or parsed.utcoffset() != _dt.timedelta(0):
        raise SchemaError(f"{where} must be in UTC")
    return value


def parse_semver(value: Any, where: str = "version") -> tuple[int, int, int, tuple[str, ...], tuple[str, ...]]:
    value = _require_string(value, where)
    if not 1 <= len(value) <= 64:
        raise SchemaError(f"{where} must be 1-64 characters of strict SemVer 2.0.0")
    match = _SEMVER_RE.fullmatch(value)
    if not match:
        raise SchemaError(f"{where} is not strict SemVer 2.0.0 (major.minor.patch[-prerelease][+build])")
    numbers = tuple(int(match.group(i)) for i in (1, 2, 3))
    if any(number > 2147483647 for number in numbers):
        raise SchemaError(f"{where} numeric components must fit in a signed 32-bit integer")
    prerelease = tuple(match.group(4).split(".")) if match.group(4) else ()
    build = tuple(match.group(5).split(".")) if match.group(5) else ()
    return numbers[0], numbers[1], numbers[2], prerelease, build


def parse_feed_semver(value: Any, where: str = "version") -> tuple[int, int, int, tuple[str, ...], tuple[str, ...]]:
    parsed = parse_semver(value, where)
    if parsed[4]:
        raise SchemaError(f"{where} must not include build metadata")
    return parsed


def is_release_version(value: Any) -> bool:
    """True for a strict SemVer usable in release artifact names (no build metadata)."""
    try:
        parsed = parse_semver(value, "version")
    except SchemaError:
        return False
    return len(value) <= 64 and not parsed[4]


def compare_semver(left: tuple, right: tuple) -> int:
    for a, b in zip(left[:3], right[:3]):
        if a != b:
            return -1 if a < b else 1
    pa, pb = left[3], right[3]
    if not pa and not pb:
        return 0
    if not pa:
        return 1
    if not pb:
        return -1
    for a, b in zip(pa, pb):
        if a == b:
            continue
        a_numeric, b_numeric = a.isdigit(), b.isdigit()
        if a_numeric and b_numeric:
            return -1 if int(a) < int(b) else 1
        if a_numeric != b_numeric:
            return -1 if a_numeric else 1
        return -1 if a < b else 1
    return (len(pa) > len(pb)) - (len(pa) < len(pb))


def validate_release_notes(value: Any, where: str = "releaseNotes") -> str:
    value = _require_string(value, where)
    if len(value) > MAX_RELEASE_NOTES:
        raise SchemaError(f"{where} exceeds {MAX_RELEASE_NOTES} characters")
    for char in value:
        code = ord(char)
        if (code < 0x20 and char not in "\n\r\t") or 0x7F <= code <= 0x9F:
            raise SchemaError(f"{where} contains a forbidden control character")
    return value


def _check_segment(segment: str, where: str) -> None:
    if segment in ("", ".", ".."):
        raise SchemaError(f"{where} must not contain empty, '.' or '..' path segments")
    if segment.endswith(" ") or segment.endswith("."):
        raise SchemaError(f"{where} path segments must not end with a space or dot")
    base = segment.split(".", 1)[0].upper()
    if base in _WINDOWS_DEVICE_NAMES:
        raise SchemaError(f"{where} uses a reserved Windows device name: {segment!r}")


def validate_relative_path(value: Any, where: str = "file", max_length: int = MAX_ARTIFACT_PATH, *, forbid_url_delimiters: bool = False) -> str:
    value = _require_string(value, where)
    if not 1 <= len(value) <= max_length:
        raise SchemaError(f"{where} must be 1-{max_length} characters")
    if "\\" in value or ":" in value or value.startswith("/") or value.endswith("/"):
        raise SchemaError(f"{where} must be a canonical relative forward-slash path")
    for char in value:
        code = ord(char)
        if code < 0x20 or code == 0x7F:
            raise SchemaError(f"{where} contains a control character")
        if forbid_url_delimiters and char in "%?#":
            raise SchemaError(f"{where} must not contain percent encoding, a query or a fragment")
    for segment in value.split("/"):
        _check_segment(segment, where)
    return value


def validate_manifest_artifact_path(value: Any, where: str = "artifact") -> str:
    value = validate_relative_path(value, where)
    if not value.endswith((".tar.gz", ".tgz", ".zip")):
        raise SchemaError(f"{where} must end with .tar.gz, .tgz or .zip")
    return value


def validate_signature_envelope(signature: Any, where: str = "signature") -> dict[str, str]:
    signature = _require_object(signature, where)
    _require_keys(signature, ("algorithm", "keyId", "value"), (), where)
    if signature["algorithm"] != SIGNATURE_ALGORITHM:
        raise SchemaError(f"{where}.algorithm must be {SIGNATURE_ALGORITHM!r}")
    validate_key_id(signature["keyId"], f"{where}.keyId")
    value = _require_string(signature["value"], f"{where}.value")
    if any(char.isspace() for char in value):
        raise SchemaError(f"{where}.value must be base64 without whitespace")
    try:
        raw = base64.b64decode(value, validate=True)
    except (binascii.Error, ValueError) as exc:
        raise SchemaError(f"{where}.value is not valid base64") from exc
    if len(raw) != 64:
        raise SchemaError(f"{where}.value must decode to a 64-byte IEEE P1363 ECDSA P-256 signature")
    if base64.b64encode(raw).decode("ascii") != value:
        raise SchemaError(f"{where}.value is not canonical base64")
    return signature


_MANIFEST_REQUIRED = ("schema", "schemaVersion", "version", "runtimeIdentifier", "artifact", "sha256", "publishedAt", "signature")
_MANIFEST_OPTIONAL = ("minVersion", "releaseNotes")


def validate_release_manifest(document: Any, *, require_signature: bool = True) -> None:
    """Validate the tsubasa.release-manifest schema (signature verification is separate)."""
    document = _require_object(document, "manifest")
    required = _MANIFEST_REQUIRED if require_signature else tuple(k for k in _MANIFEST_REQUIRED if k != "signature")
    _require_keys(document, required, _MANIFEST_OPTIONAL, "manifest")
    if document["schema"] != SCHEMA_MANIFEST:
        raise SchemaError(f"manifest.schema must be {SCHEMA_MANIFEST!r}")
    if _require_int(document["schemaVersion"], "manifest.schemaVersion") != SCHEMA_VERSION:
        raise SchemaError(f"manifest.schemaVersion must be {SCHEMA_VERSION}")
    version = parse_semver(document["version"], "manifest.version")
    validate_runtime_identifier(document["runtimeIdentifier"], "manifest.runtimeIdentifier")
    validate_manifest_artifact_path(document["artifact"], "manifest.artifact")
    validate_sha256(document["sha256"], "manifest.sha256")
    validate_iso_utc(document["publishedAt"], "manifest.publishedAt")
    if "minVersion" in document:
        minimum = parse_semver(document["minVersion"], "manifest.minVersion")
        if compare_semver(minimum, version) > 0:
            raise SchemaError("manifest.minVersion must not be greater than manifest.version")
    if "releaseNotes" in document:
        validate_release_notes(document["releaseNotes"], "manifest.releaseNotes")
    if require_signature:
        validate_signature_envelope(document["signature"])


_FEED_REQUIRED = ("schema", "schemaVersion", "channel", "version", "commit", "publishedAt", "generatedAt", "assets", "signature")
_FEED_OPTIONAL = ("minVersion", "releaseNotes")
_ASSET_REQUIRED = ("platform", "kind", "file", "sha256", "size")
_ASSET_OPTIONAL = ("rid", "abis")


def validate_update_feed(document: Any, *, require_signature: bool = True) -> None:
    """Validate the planned tsubasa.update-feed v1 document shape (not a C# app feature yet)."""
    document = _require_object(document, "feed")
    required = _FEED_REQUIRED if require_signature else tuple(k for k in _FEED_REQUIRED if k != "signature")
    _require_keys(document, required, _FEED_OPTIONAL, "feed")
    if document["schema"] != SCHEMA_UPDATE_FEED:
        raise SchemaError(f"feed.schema must be {SCHEMA_UPDATE_FEED!r}")
    if _require_int(document["schemaVersion"], "feed.schemaVersion") != SCHEMA_VERSION:
        raise SchemaError(f"feed.schemaVersion must be {SCHEMA_VERSION}")
    validate_channel(document["channel"], "feed.channel")
    version = parse_feed_semver(document["version"], "feed.version")
    commit = _require_string(document["commit"], "feed.commit")
    if not _COMMIT_RE.fullmatch(commit):
        raise SchemaError("feed.commit must be 7-40 lowercase hexadecimal characters")
    validate_iso_utc(document["publishedAt"], "feed.publishedAt")
    validate_iso_utc(document["generatedAt"], "feed.generatedAt")
    if "minVersion" in document:
        minimum = parse_feed_semver(document["minVersion"], "feed.minVersion")
        if compare_semver(minimum, version) > 0:
            raise SchemaError("feed.minVersion must not be greater than feed.version")
    if "releaseNotes" in document:
        validate_release_notes(document["releaseNotes"], "feed.releaseNotes")
    assets = document["assets"]
    if not isinstance(assets, list) or not 1 <= len(assets) <= MAX_FEED_ASSETS:
        raise SchemaError(f"feed.assets must be a non-empty array of at most {MAX_FEED_ASSETS} entries")
    seen_files: set[str] = set()
    seen_slots: set[tuple] = set()
    for index, asset in enumerate(assets):
        where = f"feed.assets[{index}]"
        asset = _require_object(asset, where)
        _require_keys(asset, _ASSET_REQUIRED, _ASSET_OPTIONAL, where)
        platform = _require_string(asset["platform"], f"{where}.platform")
        if platform not in FEED_PLATFORMS:
            raise SchemaError(f"{where}.platform must be one of {FEED_PLATFORMS}")
        kind = _require_string(asset["kind"], f"{where}.kind")
        if kind not in FEED_KINDS:
            raise SchemaError(f"{where}.kind must be one of {FEED_KINDS}")
        file_name = validate_relative_path(asset["file"], f"{where}.file", forbid_url_delimiters=True)
        if file_name in seen_files:
            raise SchemaError(f"{where}.file duplicates another asset: {file_name}")
        seen_files.add(file_name)
        validate_sha256(asset["sha256"], f"{where}.sha256")
        size = _require_int(asset["size"], f"{where}.size")
        if not 0 <= size <= 9007199254740991:
            raise SchemaError(f"{where}.size must be a non-negative integer")
        if platform == "android":
            if "rid" in asset:
                raise SchemaError(f"{where}.rid must not be set for Android APK assets (use abis)")
            abis = asset.get("abis")
            if not isinstance(abis, list) or not 1 <= len(abis) <= 8:
                raise SchemaError(f"{where}.abis must be a non-empty array for Android assets")
            if len(set(abis)) != len(abis):
                raise SchemaError(f"{where}.abis contains duplicates")
            for abi in abis:
                if not isinstance(abi, str) or not _ABI_RE.fullmatch(abi):
                    raise SchemaError(f"{where}.abis contains an invalid Android ABI name")
            slot: tuple = (platform, kind, tuple(abis))
        else:
            if "abis" in asset:
                raise SchemaError(f"{where}.abis is only valid for Android assets")
            if kind == "apk":
                raise SchemaError(f"{where}.kind 'apk' is only valid for Android assets")
            slot = (platform, kind, validate_runtime_identifier(asset.get("rid"), f"{where}.rid"))
        if slot in seen_slots:
            raise SchemaError(f"{where} duplicates another asset for the same platform/kind/architecture")
        seen_slots.add(slot)
    if require_signature:
        validate_signature_envelope(document["signature"])


_BUNDLE_REQUIRED = ("schema", "schemaVersion", "version", "commit", "channel", "publishedAt", "generatedAt", "artifacts")
_BUNDLE_OPTIONAL = ("signing", "androidSigning", "iosSigning", "source")
_BUNDLE_ARTIFACT_REQUIRED = ("kind", "platform", "file", "sha256", "size")
_BUNDLE_ARTIFACT_OPTIONAL = ("rid", "abis")


_IOS_SIGNING_MODES = (["adhoc"], ["adhoc", "apple"])
_IOS_TEAM_ID_RE = re.compile(r"^[A-Z0-9]{10}$")


def _validate_ios_signing(value: Any) -> None:
    where = "bundle manifest.iosSigning"
    signing = _require_object(value, where)
    _require_keys(signing, ("modes", "adhoc"), ("apple",), where)
    modes = signing["modes"]
    if not isinstance(modes, list) or not all(isinstance(mode, str) for mode in modes):
        raise SchemaError(f"{where}.modes must be an array of strings")
    if modes not in _IOS_SIGNING_MODES:
        raise SchemaError(f"{where}.modes must be ['adhoc'] or ['adhoc', 'apple']")
    adhoc = _require_object(signing["adhoc"], f"{where}.adhoc")
    _require_keys(adhoc, ("file", "sha256"), (), f"{where}.adhoc")
    validate_relative_path(adhoc["file"], f"{where}.adhoc.file")
    validate_sha256(adhoc["sha256"], f"{where}.adhoc.sha256")
    if "apple" in signing:
        if "apple" not in modes:
            raise SchemaError(f"{where}.apple requires modes to list 'apple'")
        apple = _require_object(signing["apple"], f"{where}.apple")
        _require_keys(apple, ("file", "sha256", "teamId", "evidence"), (), f"{where}.apple")
        validate_relative_path(apple["file"], f"{where}.apple.file")
        validate_sha256(apple["sha256"], f"{where}.apple.sha256")
        if not apple["file"].endswith("-applesigned.ipa"):
            raise SchemaError(f"{where}.apple.file must name an applesigned IPA")
        validate_relative_path(apple["evidence"], f"{where}.apple.evidence")
        team_id = _require_string(apple["teamId"], f"{where}.apple.teamId")
        if not _IOS_TEAM_ID_RE.fullmatch(team_id):
            raise SchemaError(f"{where}.apple.teamId must be a 10-character Apple Developer team identifier")
    elif "apple" in modes:
        raise SchemaError(f"{where}.modes lists 'apple' without an apple signing record")


def validate_release_bundle(document: Any) -> None:
    """Validate the unsigned convenience manifest (tsubasa.release-bundle v1)."""
    document = _require_object(document, "bundle manifest")
    _require_keys(document, _BUNDLE_REQUIRED, _BUNDLE_OPTIONAL, "bundle manifest")
    if document["schema"] != SCHEMA_RELEASE_BUNDLE:
        raise SchemaError(f"bundle manifest.schema must be {SCHEMA_RELEASE_BUNDLE!r}")
    if _require_int(document["schemaVersion"], "bundle manifest.schemaVersion") != SCHEMA_VERSION:
        raise SchemaError("bundle manifest.schemaVersion must be 1")
    parse_semver(document["version"], "bundle manifest.version")
    commit = _require_string(document["commit"], "bundle manifest.commit")
    if not _COMMIT_RE.fullmatch(commit):
        raise SchemaError("bundle manifest.commit must be 7-40 lowercase hexadecimal characters")
    validate_channel(document["channel"], "bundle manifest.channel")
    validate_iso_utc(document["publishedAt"], "bundle manifest.publishedAt")
    validate_iso_utc(document["generatedAt"], "bundle manifest.generatedAt")
    artifacts = document["artifacts"]
    if not isinstance(artifacts, list) or not 1 <= len(artifacts) <= MAX_FEED_ASSETS:
        raise SchemaError("bundle manifest.artifacts must be a non-empty array")
    seen: set[str] = set()
    for index, artifact in enumerate(artifacts):
        where = f"bundle manifest.artifacts[{index}]"
        artifact = _require_object(artifact, where)
        _require_keys(artifact, _BUNDLE_ARTIFACT_REQUIRED, _BUNDLE_ARTIFACT_OPTIONAL, where)
        if artifact["platform"] not in FEED_PLATFORMS:
            raise SchemaError(f"{where}.platform is invalid")
        if artifact["kind"] not in FEED_KINDS:
            raise SchemaError(f"{where}.kind is invalid")
        file_name = validate_relative_path(artifact["file"], f"{where}.file")
        if file_name in seen:
            raise SchemaError(f"{where}.file is duplicated: {file_name}")
        seen.add(file_name)
        validate_sha256(artifact["sha256"], f"{where}.sha256")
        size = _require_int(artifact["size"], f"{where}.size")
        if size < 0:
            raise SchemaError(f"{where}.size must not be negative")
        if "rid" in artifact:
            validate_runtime_identifier(artifact["rid"], f"{where}.rid")
        if "abis" in artifact:
            if not isinstance(artifact["abis"], list) or not all(isinstance(a, str) for a in artifact["abis"]):
                raise SchemaError(f"{where}.abis must be an array of strings")
    if "iosSigning" in document:
        _validate_ios_signing(document["iosSigning"])
