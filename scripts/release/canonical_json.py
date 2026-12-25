"""Canonical JSON helpers for Rollout manifests and update feeds.

Canonical form matches TsubasaSharp.Rollout.ReleaseManifestJson: UTF-8, compact,
object keys sorted recursively (ordinal for the ASCII keys used by release
documents), array order preserved, and non-ASCII text written literally.
Duplicate object keys, integer-unsafe floats, NaN/Infinity, comments, and
trailing data are rejected. These rules mirror the subset used by the C#
verifier; generated manifests and feeds intentionally avoid exotic strings.
"""
from __future__ import annotations

import json
from pathlib import Path
from typing import Any, Iterable


class JsonFormatError(ValueError):
    """Raised when JSON input is not strict, duplicate-free JSON."""


def _reject_duplicate_keys(pairs: list[tuple[str, Any]]) -> dict[str, Any]:
    result: dict[str, Any] = {}
    for key, value in pairs:
        if key in result:
            raise JsonFormatError(f"duplicate JSON object key: {key!r}")
        result[key] = value
    return result


def _reject_constant(name: str) -> Any:
    raise JsonFormatError(f"non-standard JSON constant is not allowed: {name}")


def loads_strict(data: str | bytes) -> Any:
    if isinstance(data, (bytes, bytearray)):
        try:
            text = bytes(data).decode("utf-8")
        except UnicodeDecodeError as exc:
            raise JsonFormatError("JSON document is not valid UTF-8") from exc
    elif isinstance(data, str):
        text = data
    else:
        raise JsonFormatError("JSON input must be text or UTF-8 bytes")
    if text.startswith("\ufeff"):
        raise JsonFormatError("JSON document must not start with a byte-order mark")
    try:
        return json.loads(
            text,
            object_pairs_hook=_reject_duplicate_keys,
            parse_constant=_reject_constant,
        )
    except JsonFormatError:
        raise
    except json.JSONDecodeError as exc:
        raise JsonFormatError(f"invalid JSON: {exc.msg} (line {exc.lineno}, column {exc.colno})") from exc


def load_json_file(path: str | Path) -> Any:
    return loads_strict(Path(path).read_bytes())


def _check_value(value: Any) -> None:
    if value is None or isinstance(value, (bool, str)):
        return
    if isinstance(value, int):
        return
    if isinstance(value, float):
        raise JsonFormatError("floating-point numbers are not supported in signed release documents")
    if isinstance(value, list):
        for item in value:
            _check_value(item)
        return
    if isinstance(value, dict):
        for key, item in value.items():
            if not isinstance(key, str):
                raise JsonFormatError("JSON object keys must be strings")
            _check_value(item)
        return
    raise JsonFormatError(f"unsupported JSON value type: {type(value).__name__}")


def canonical_bytes(value: Any) -> bytes:
    """Serialize a JSON-compatible value into canonical UTF-8 bytes."""
    _check_value(value)
    text = json.dumps(
        value,
        ensure_ascii=False,
        sort_keys=True,
        separators=(",", ":"),
        allow_nan=False,
    )
    return text.encode("utf-8")


def document_text(value: Any) -> str:
    """Pretty-printed JSON document text with a trailing newline."""
    _check_value(value)
    return json.dumps(value, ensure_ascii=False, indent=2, allow_nan=False) + "\n"


def signed_payload_bytes(document: dict[str, Any], *, signature_key: str = "signature") -> bytes:
    """Canonical bytes of a JSON object with its signature member removed."""
    if not isinstance(document, dict):
        raise JsonFormatError("signed document must be a JSON object")
    if signature_key not in document:
        raise JsonFormatError(f"signed document has no {signature_key!r} member")
    payload: dict[str, Any] = {}
    for key, value in document.items():
        if key != signature_key:
            payload[key] = value
    return canonical_bytes(payload)

