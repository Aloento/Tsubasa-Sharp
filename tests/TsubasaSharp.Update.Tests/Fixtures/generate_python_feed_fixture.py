#!/usr/bin/env python3
"""Regenerate the Python-signed update feed fixture with a fresh ephemeral key.

Run from anywhere: python tests/TsubasaSharp.Update.Tests/Fixtures/generate_python_feed_fixture.py
Only the signed feed, public key and canonical payload are written. The private
key exists in memory for this run and is never persisted or printed.
"""
from __future__ import annotations

import hashlib
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parents[2] / "scripts" / "release"))

from canonical_json import document_text, signed_payload_bytes  # noqa: E402
from p256 import generate_private_key  # noqa: E402
from update_feed import sign_update_feed  # noqa: E402


def digest(label: str) -> str:
    return hashlib.sha256(label.encode("utf-8")).hexdigest()


def main() -> int:
    key = generate_private_key()
    key_id = "python-fixture-key-2026"
    unsigned = {
        "schema": "tsubasa.update-feed",
        "schemaVersion": 1,
        "channel": "stable",
        "version": "1.4.0",
        "commit": "0123456789abcdef0123456789abcdef01234567",
        "publishedAt": "2026-06-01T12:00:00Z",
        "generatedAt": "2026-06-01T12:05:00+00:00",
        "minVersion": "1.0.0",
        "releaseNotes": "安全更新\nFixes & improvements: <checked>.",
        "assets": [
            {
                "platform": "windows",
                "kind": "installer",
                "file": "TsubasaSharp-1.4.0-win-x64-setup.zip",
                "sha256": digest("fixture-windows-installer"),
                "size": 1048576,
                "rid": "win-x64",
            },
            {
                "platform": "linux",
                "kind": "cli",
                "file": "TsubasaSharp-1.4.0-linux-x64.tar.gz",
                "sha256": digest("fixture-linux-cli"),
                "size": 524288,
                "rid": "linux-x64",
            },
            {
                "platform": "macos",
                "kind": "desktop",
                "file": "TsubasaSharp-1.4.0-osx-arm64.zip",
                "sha256": digest("fixture-macos-desktop"),
                "size": 2097152,
                "rid": "osx-arm64",
            },
            {
                "platform": "android",
                "kind": "apk",
                "file": "TsubasaSharp-1.4.0-android-arm64.apk",
                "sha256": digest("fixture-android-apk"),
                "size": 3145728,
                "abis": ["arm64-v8a"],
            },
        ],
    }
    signed = sign_update_feed(unsigned, key, key_id)
    (HERE / "python-signed-feed.json").write_text(document_text(signed), encoding="utf-8", newline="\n")
    (HERE / "python-signed-public.pem").write_text(key.public_key.to_pem(), encoding="utf-8", newline="\n")
    (HERE / "python-signed-canonical.json").write_bytes(signed_payload_bytes(signed))
    print("wrote Python-signed fixture (private key not saved)")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
