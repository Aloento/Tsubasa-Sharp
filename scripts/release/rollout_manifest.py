#!/usr/bin/env python3
"""Sign or verify a Rollout release manifest (tsubasa.release-manifest v1).

The signed bytes are the canonical JSON of the manifest without its top-level
"signature" member; the signature is a 64-byte IEEE P1363 ECDSA P-256/SHA-256
signature in the signature envelope defined by src/TsubasaSharp.Rollout.

The signing key is read only from an environment variable (default
RELEASE_SIGNING_KEY_PEM, PKCS#8 or SEC1 PEM, real or escaped newlines). Never pass
private keys on the command line or commit them to the repository.
"""
from __future__ import annotations

import argparse
import base64
import os
import sys
from pathlib import Path
from typing import Any

sys.path.insert(0, str(Path(__file__).resolve().parent))

from archive_utils import sha256_file
from canonical_json import JsonFormatError, document_text, load_json_file, signed_payload_bytes
from p256 import P256Error, PrivateKey, PublicKey, load_private_key, load_public_key
from release_schema import (
    MAX_MANIFEST_BYTES, SCHEMA_MANIFEST, SchemaError, SIGNATURE_ALGORITHM,
    validate_release_manifest,
)
from signing import sign_document, verify_document_signature


DEFAULT_KEY_ENV = "RELEASE_SIGNING_KEY_PEM"
DEFAULT_KEY_ID_ENV = "RELEASE_SIGNING_KEY_ID"


def read_env_value(name: str, *, required: bool = True) -> str | None:
    value = os.environ.get(name)
    if value is None or not value.strip():
        if required:
            raise P256Error(f"environment variable {name} is not set or empty")
        return None
    return value


def normalize_pem_from_env(value: str) -> str:
    """Accept a pasted multi-line PEM and the common single-line escaped-newline form."""
    text = value.strip()
    if "\n" not in text and "\\n" in text:
        text = text.replace("\\n", "\n")
    return text


def load_signing_key_from_env(env_name: str = DEFAULT_KEY_ENV) -> PrivateKey:
    value = read_env_value(env_name)
    assert value is not None
    try:
        return load_private_key(normalize_pem_from_env(value))
    except P256Error as exc:
        raise P256Error(f"environment variable {env_name} does not contain a usable P-256 private key: {exc}") from exc


def resolve_key_id(explicit: str | None, env_name: str = DEFAULT_KEY_ID_ENV) -> str:
    key_id = explicit if explicit else os.environ.get(env_name, "").strip()
    if not key_id:
        raise SchemaError(f"a key id is required: pass --key-id or set {env_name}")
    return key_id


def sign_manifest_document(
    document: dict[str, Any], private_key: PrivateKey, key_id: str, *, require_new: bool = False,
) -> dict[str, Any]:
    """Validate and sign a rollout manifest document, replacing any prior signature."""
    if not isinstance(document, dict):
        raise SchemaError("manifest must be a JSON object")
    if require_new and "signature" in document:
        raise SchemaError("input already contains a signature; pass require_new=False to re-sign")
    unsigned = {key: value for key, value in document.items() if key != "signature"}
    validate_release_manifest(unsigned, require_signature=False)
    signed = sign_document(unsigned, private_key, key_id)
    validate_release_manifest(signed, require_signature=True)
    text = document_text(signed)
    if len(text.encode("utf-8")) > MAX_MANIFEST_BYTES:
        raise SchemaError(f"signed manifest exceeds the Rollout verifier limit of {MAX_MANIFEST_BYTES} bytes")
    return signed


def verify_manifest_document(
    document: Any, public_key: PublicKey | dict[str, PublicKey], *, expected_key_id: str | None = None,
) -> dict[str, Any]:
    """Verify a signed manifest exactly like ReleaseManifestVerifier (signature before fields)."""
    if not isinstance(document, dict):
        raise SchemaError("manifest must be a JSON object")
    text = document_text(document)
    if len(text.encode("utf-8")) > MAX_MANIFEST_BYTES:
        raise SchemaError(f"manifest document exceeds {MAX_MANIFEST_BYTES} bytes")
    verify_document_signature(document, public_key, expected_key_id=expected_key_id)
    validate_release_manifest(document, require_signature=True)
    return document


def unsigned_manifest_bytes(document: dict[str, Any]) -> bytes:
    return signed_payload_bytes(document)


def _write_text(path: Path, text: str) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(text, encoding="utf-8", newline="\n")


def _cmd_sign(args: argparse.Namespace) -> int:
    document = load_json_file(args.input)
    private_key = load_signing_key_from_env(args.key_env)
    key_id = resolve_key_id(args.key_id, args.key_id_env)
    signed = sign_manifest_document(document, private_key, key_id)
    _write_text(Path(args.output), document_text(signed))
    if args.public_key_out:
        _write_text(Path(args.public_key_out), private_key.public_key.to_pem())
    print(f"rollout manifest: signed version={signed['version']} rid={signed['runtimeIdentifier']} keyId={key_id} -> {args.output}")
    return 0


def _cmd_verify(args: argparse.Namespace) -> int:
    document = load_json_file(args.input)
    public_key = load_public_key(Path(args.public_key).read_text(encoding="utf-8"))
    verify_manifest_document(document, public_key, expected_key_id=args.key_id)
    if args.artifact:
        expected = document["sha256"]
        actual = sha256_file(args.artifact)
        if actual != expected:
            raise SchemaError(f"artifact SHA-256 mismatch: manifest says {expected}, file is {actual}")
    print(
        f"rollout manifest: PASS version={document['version']} rid={document['runtimeIdentifier']} "
        f"keyId={document['signature']['keyId']} artifact={document['artifact']}"
    )
    return 0


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    subparsers = parser.add_subparsers(dest="command", required=True)

    sign = subparsers.add_parser("sign", help="sign (or re-sign) a manifest using a private key from an environment variable")
    sign.add_argument("--input", required=True, help="unsigned (or already signed) manifest JSON")
    sign.add_argument("--output", required=True, help="signed manifest JSON to write")
    sign.add_argument("--key-id", help="signing key id (default: RELEASE_SIGNING_KEY_ID)")
    sign.add_argument("--key-id-env", default=DEFAULT_KEY_ID_ENV)
    sign.add_argument("--key-env", default=DEFAULT_KEY_ENV, help=f"environment variable holding the P-256 private key PEM (default: {DEFAULT_KEY_ENV})")
    sign.add_argument("--public-key-out", help="optional path to write the public verification key PEM derived from the signing key")
    sign.set_defaults(func=_cmd_sign)

    verify = subparsers.add_parser("verify", help="verify a signed manifest against a public key PEM")
    verify.add_argument("--input", required=True, help="signed manifest JSON")
    verify.add_argument("--public-key", required=True, help="P-256 SubjectPublicKeyInfo public key PEM")
    verify.add_argument("--key-id", help="pin the expected signature.keyId")
    verify.add_argument("--artifact", help="also verify this artifact file hash against manifest.sha256")
    verify.set_defaults(func=_cmd_verify)
    return parser


def main(argv: list[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    try:
        return args.func(args)
    except (OSError, JsonFormatError, P256Error, SchemaError, ValueError) as exc:
        print(f"rollout manifest: FAIL: {exc}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
