#!/usr/bin/env python3
"""Build, sign, check and verify planned update feed documents (tsubasa.update-feed v1).

The update feed is a signed planning/integration artifact for a future in-app
updater. No Avalonia application in this repository consumes it yet. The feed
reuses the Rollout signature envelope: canonical JSON of the document without its
top-level "signature" member, signed with ECDSA P-256/SHA-256 (IEEE P1363 r||s,
base64) and verified with a separately distributed public key.
"""
from __future__ import annotations

import argparse
import sys
from pathlib import Path
from typing import Any, Iterable

sys.path.insert(0, str(Path(__file__).resolve().parent))

from archive_utils import sha256_file
from canonical_json import JsonFormatError, document_text, load_json_file
from p256 import P256Error, PrivateKey, PublicKey, load_public_key
from release_schema import (
    FEED_PLATFORMS, SCHEMA_UPDATE_FEED, SCHEMA_VERSION, SchemaError,
    validate_update_feed,
)
from rollout_manifest import DEFAULT_KEY_ENV, load_signing_key_from_env, resolve_key_id
from signing import sign_document, verify_document_signature


MAX_FEED_DOCUMENT_BYTES = 256 * 1024


def build_update_feed(
    *,
    version: str,
    commit: str,
    channel: str,
    published_at: str,
    generated_at: str,
    assets: list[dict[str, Any]],
    min_version: str | None = None,
    release_notes: str | None = None,
) -> dict[str, Any]:
    """Return an unsigned feed document; raises SchemaError if it violates the contract."""
    document: dict[str, Any] = {
        "schema": SCHEMA_UPDATE_FEED,
        "schemaVersion": SCHEMA_VERSION,
        "channel": channel,
        "version": version,
        "commit": commit,
        "publishedAt": published_at,
        "generatedAt": generated_at,
    }
    if min_version is not None:
        document["minVersion"] = min_version
    if release_notes is not None:
        document["releaseNotes"] = release_notes
    document["assets"] = assets
    validate_update_feed(document, require_signature=False)
    return document


def sign_update_feed(document: dict[str, Any], private_key: PrivateKey, key_id: str) -> dict[str, Any]:
    if not isinstance(document, dict):
        raise SchemaError("feed must be a JSON object")
    unsigned = {key: value for key, value in document.items() if key != "signature"}
    validate_update_feed(unsigned, require_signature=False)
    signed = sign_document(unsigned, private_key, key_id)
    validate_update_feed(signed, require_signature=True)
    text = document_text(signed)
    if len(text.encode("utf-8")) > MAX_FEED_DOCUMENT_BYTES:
        raise SchemaError(f"signed update feed exceeds the {MAX_FEED_DOCUMENT_BYTES}-byte contract limit")
    return signed


def verify_feed_document(
    document: Any, public_key: PublicKey | dict[str, PublicKey], *, expected_key_id: str | None = None,
) -> dict[str, Any]:
    if not isinstance(document, dict):
        raise SchemaError("feed must be a JSON object")
    text = document_text(document)
    if len(text.encode("utf-8")) > MAX_FEED_DOCUMENT_BYTES:
        raise SchemaError(f"feed document exceeds the {MAX_FEED_DOCUMENT_BYTES}-byte contract limit")
    verify_document_signature(document, public_key, expected_key_id=expected_key_id)
    validate_update_feed(document, require_signature=True)
    return document


def verify_feed_assets(document: dict[str, Any], assets_dir: str | Path) -> int:
    """Check every feed asset exists below assets_dir with matching size and SHA-256."""
    base = Path(assets_dir)
    for asset in document["assets"]:
        path = base / asset["file"]
        if path.is_symlink() or not path.is_file():
            raise SchemaError(f"feed asset is missing or not a regular file: {asset['file']}")
        size = path.stat().st_size
        if size != asset["size"]:
            raise SchemaError(f"size mismatch for {asset['file']}: feed says {asset['size']}, file is {size}")
        digest = sha256_file(path)
        if digest != asset["sha256"]:
            raise SchemaError(f"SHA-256 mismatch for {asset['file']}: feed says {asset['sha256']}, file is {digest}")
    return len(document["assets"])


def verify_feed(
    document: Any,
    public_key: PublicKey | dict[str, PublicKey],
    *,
    expected_key_id: str | None = None,
    assets_dir: str | Path | None = None,
    required_platforms: Iterable[str] = (),
) -> dict[str, Any]:
    verified = verify_feed_document(document, public_key, expected_key_id=expected_key_id)
    present = {asset["platform"] for asset in verified["assets"]}
    wanted = set(required_platforms)
    unknown = wanted - set(FEED_PLATFORMS)
    if unknown:
        raise SchemaError(f"unknown required platform(s): {sorted(unknown)}")
    missing = sorted(wanted - present)
    if missing:
        raise SchemaError(f"feed has no assets for required platform(s): {missing}")
    if assets_dir is not None:
        verify_feed_assets(verified, assets_dir)
    return verified


def _cmd_sign(args: argparse.Namespace) -> int:
    document = load_json_file(args.input)
    private_key = load_signing_key_from_env(args.key_env)
    key_id = resolve_key_id(args.key_id, args.key_id_env)
    signed = sign_update_feed(document, private_key, key_id)
    output = Path(args.output)
    output.parent.mkdir(parents=True, exist_ok=True)
    output.write_text(document_text(signed), encoding="utf-8", newline="\n")
    if args.public_key_out:
        public_output = Path(args.public_key_out)
        public_output.parent.mkdir(parents=True, exist_ok=True)
        public_output.write_text(private_key.public_key.to_pem(), encoding="utf-8", newline="\n")
    print(f"update feed: signed version={signed['version']} channel={signed['channel']} keyId={key_id} -> {args.output}")
    return 0


def _cmd_check(args: argparse.Namespace) -> int:
    document = load_json_file(args.feed)
    public_key = load_public_key(Path(args.public_key).read_text(encoding="utf-8"))
    platforms = [item for item in args.require_platforms.split(",") if item]
    verified = verify_feed(
        document, public_key, expected_key_id=args.key_id, assets_dir=args.assets_dir,
        required_platforms=platforms,
    )
    print(
        f"update feed: PASS version={verified['version']} channel={verified['channel']} "
        f"keyId={verified['signature']['keyId']} assets={len(verified['assets'])}"
    )
    return 0


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    subparsers = parser.add_subparsers(dest="command", required=True)

    sign = subparsers.add_parser("sign", help="sign (or re-sign) a feed using a private key from an environment variable")
    sign.add_argument("--input", required=True, help="unsigned (or already signed) feed JSON")
    sign.add_argument("--output", required=True, help="signed feed JSON (for example latest.json)")
    sign.add_argument("--key-id", help="signing key id (default: RELEASE_SIGNING_KEY_ID)")
    sign.add_argument("--key-id-env", default="RELEASE_SIGNING_KEY_ID")
    sign.add_argument("--key-env", default=DEFAULT_KEY_ENV)
    sign.add_argument("--public-key-out", help="optional path to write the public verification key PEM")
    sign.set_defaults(func=_cmd_sign)

    check = subparsers.add_parser("check", help="verify signature, schema and optionally asset files")
    check.add_argument("--feed", required=True, help="signed feed JSON")
    check.add_argument("--public-key", required=True, help="P-256 SubjectPublicKeyInfo public key PEM")
    check.add_argument("--key-id", help="pin the expected signature.keyId")
    check.add_argument("--assets-dir", help="directory containing the asset files named by the feed")
    check.add_argument("--require-platforms", default="", help="comma-separated platforms that must have an asset (windows,linux,macos,android)")
    check.set_defaults(func=_cmd_check)
    return parser


def main(argv: list[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    try:
        return args.func(args)
    except (OSError, JsonFormatError, P256Error, SchemaError, ValueError) as exc:
        print(f"update feed: FAIL: {exc}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
