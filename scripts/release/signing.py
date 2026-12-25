"""Signing and verification helpers shared by release and update-feed tooling."""
from __future__ import annotations

import base64
from typing import Any, Mapping

from canonical_json import JsonFormatError, canonical_bytes, signed_payload_bytes
from p256 import PrivateKey, PublicKey, P256Error
from release_schema import (
    SIGNATURE_ALGORITHM, SchemaError, validate_key_id, validate_signature_envelope,
)


def sign_document(document: dict[str, Any], private_key: PrivateKey, key_id: str) -> dict[str, Any]:
    """Return a copy of document with its signature member replaced by a fresh P-256 signature."""
    if not isinstance(document, dict):
        raise SchemaError("signed document must be a JSON object")
    validate_key_id(key_id, "keyId")
    payload = canonical_bytes({key: value for key, value in document.items() if key != "signature"})
    signature = private_key.sign(payload, low_s=True)
    signed = {key: value for key, value in document.items() if key != "signature"}
    signed["signature"] = {
        "algorithm": SIGNATURE_ALGORITHM,
        "keyId": key_id,
        "value": base64.b64encode(signature).decode("ascii"),
    }
    return signed


def verify_document_signature(
    document: Any,
    public_keys: PublicKey | Mapping[str, PublicKey],
    *,
    expected_key_id: str | None = None,
) -> str:
    """Verify the signature envelope of a document and return its keyId.

    Signature verification happens before schema field validation, mirroring the
    C# verifier order. public_keys is either one PublicKey or a mapping keyId ->
    PublicKey. The envelope structure itself is validated first.
    """
    if not isinstance(document, dict):
        raise SchemaError("signed document must be a JSON object")
    if "signature" not in document:
        raise SchemaError("signed document has no signature")
    envelope = validate_signature_envelope(document["signature"])
    key_id = envelope["keyId"]
    if isinstance(public_keys, PublicKey):
        key = public_keys
    else:
        key = public_keys.get(key_id)
        if key is None:
            raise SchemaError(f"signature keyId {key_id!r} is not in the supplied trust store")
    if expected_key_id is not None and key_id != expected_key_id:
        raise SchemaError(f"signature keyId {key_id!r} does not match the pinned key id {expected_key_id!r}")
    try:
        payload = signed_payload_bytes(document)
        raw_signature = base64.b64decode(envelope["value"], validate=True)
    except (JsonFormatError, ValueError) as exc:
        raise SchemaError("signed payload is not canonicalizable JSON: " + str(exc)) from exc
    if not key.verify(payload, raw_signature):
        raise SchemaError("signature verification failed")
    return key_id

