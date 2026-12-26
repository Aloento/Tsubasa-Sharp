#!/usr/bin/env python3
"""Offline self-tests for the release tooling (no network, no repository secrets).

Run from anywhere:
    python3 scripts/release/selftest.py [--require-complete]

All keys, archives and release inputs are generated in temporary directories.
Platform-specific tests that cannot run on the current host are reported as SKIP;
--require-complete fails on skipped tests other than the two POSIX-only installer
tests that a Windows host legitimately cannot run. It is used by both CI operating
systems, so a missing PowerShell on Windows also fails rather than silently skipping
the Windows installer coverage.
The suite exercises the pure-Python P-256 implementation, canonical JSON, schema
validation, both signed documents, archive safety, platform packagers, Android
signing preconditions and the release bundle aggregator.
"""
from __future__ import annotations

import contextlib
import copy
import base64
import datetime as dt
import hashlib
import http.server
import io
import json
import os
import platform
import plistlib
import shlex
import shutil
import stat
import subprocess
import sys
import tarfile
import tempfile
import threading
import zipfile
from pathlib import Path

HERE = Path(__file__).resolve().parent
REPO_ROOT = HERE.parents[1]
sys.path.insert(0, str(HERE))

import android_sign
import archive_utils
import build_release
import canonical_json
import ios_sign
import package_cli
import package_desktop
import package_ios
import p256
import release_schema
import rollout_manifest
import signing
import update_feed

TESTS = []
_UNSET = object()
_WINDOWS_EXPECTED_POSIX_SKIPS = frozenset({
    "server_installer_posix_wrappers_forward_skip_verify_and_refuse_existing_rollout",
    "linux_desktop_installer_roundtrip_manifest_and_quoting",
    "macos_installer_validates_stages_and_rolls_back",
    "macos_uninstaller_preflights_before_removing_anything",
    "bootstrap_posix_linux_desktop_and_server_wrappers_download_verify_and_pipe",
})


def _copy_wintun_payload(directory: Path, rid: str) -> None:
    """Stage the vendored official Wintun payload exactly as the RID publish output contains it."""
    source = REPO_ROOT / "native" / rid / "wintun"
    shutil.copyfile(source / "wintun.dll", directory / "wintun.dll")
    (directory / "wintun").mkdir(parents=True, exist_ok=True)
    for name in ("LICENSE.txt", "PROVENANCE.txt"):
        shutil.copyfile(source / name, directory / "wintun" / name)


class _SkipTest(Exception):
    """Raised when a test's required host tooling is unavailable."""


def test(function):
    TESTS.append(function)
    return function


@contextlib.contextmanager
def env_overrides(**values):
    previous = {key: os.environ.get(key, _UNSET) for key in values}
    for key, value in values.items():
        if value is None:
            os.environ.pop(key, None)
        else:
            os.environ[key] = value
    try:
        yield
    finally:
        for key, value in previous.items():
            if value is _UNSET:
                os.environ.pop(key, None)
            else:
                os.environ[key] = value


def assert_raises(exc_type, function, *args, **kwargs):
    try:
        function(*args, **kwargs)
    except exc_type as exc:
        return exc
    names = " or ".join(item.__name__ for item in exc_type) if isinstance(exc_type, tuple) else exc_type.__name__
    raise AssertionError(f"expected {names} from {getattr(function, '__name__', function)}")


def _fake_pe(machine=0x8664):
    """Return a minimal PE/COFF header carrying the requested machine value."""
    image = bytearray(0x48)
    image[:2] = b"MZ"
    image[0x3c:0x40] = (0x40).to_bytes(4, "little")
    image[0x40:0x44] = b"PE\0\0"
    image[0x44:0x46] = machine.to_bytes(2, "little")
    return bytes(image)


def _write_windivert_fixture(directory):
    (directory / "WinDivert.dll").write_bytes(_fake_pe())
    (directory / "WinDivert64.sys").write_bytes(_fake_pe())
    (directory / "LICENSE.WinDivert").write_text("WinDivert fixture license\n", encoding="utf-8")
    (directory / "NOTICE.WinDivert").write_text("WinDivert fixture notice\n", encoding="utf-8")


def _run_command(command, *, env=None, cwd=None, input_text=None):
    if os.name == "nt" and command and os.path.basename(str(command[0])).lower() == "powershell.exe":
        # When this harness is launched from PowerShell 7 its PSModulePath points at
        # pwsh modules. Windows PowerShell 5.1 inherits that variable and then cannot
        # autoload inbox modules such as Get-FileHash. Drop the inherited override so
        # the child computes its own default module path.
        env = dict(os.environ if env is None else env)
        for key in [key for key in env if key.lower() == "psmodulepath"]:
            del env[key]
    return subprocess.run(
        command, env=env, cwd=cwd, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
        input=input_text, text=True, encoding="utf-8", errors="replace", timeout=240,
    )


def _powershell_prefix():
    if os.name == "nt":
        # The Windows installers declare #Requires -Version 5.1 and register
        # powershell.exe, so exercise that host first when running on Windows.
        executable = shutil.which("powershell.exe") or shutil.which("powershell") or shutil.which("pwsh")
    else:
        executable = shutil.which("pwsh") or shutil.which("powershell")
    if not executable:
        return None
    command = [executable, "-NoProfile", "-NonInteractive"]
    if os.name == "nt":
        command += ["-ExecutionPolicy", "Bypass"]
    return command


@contextlib.contextmanager
def _local_release_server(routes):
    """Serve release fixtures on loopback. routes maps path -> (status, headers, body bytes)."""
    state = {"routes": dict(routes)}
    class Handler(http.server.BaseHTTPRequestHandler):
        def _send(self, include_body):
            path = self.path.split("?", 1)[0]
            entry = state["routes"].get(path)
            if entry is None:
                self.send_response(404)
                self.send_header("Content-Length", "0")
                self.end_headers()
                return
            status, headers, body = entry
            self.send_response(status)
            for key, value in headers.items():
                self.send_header(key, value)
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            if include_body and body:
                try:
                    self.wfile.write(body)
                except (BrokenPipeError, ConnectionResetError):
                    pass
        def do_GET(self):
            self._send(True)
        def do_HEAD(self):
            self._send(False)
        def log_message(self, format, *args):
            pass
    server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Handler)
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    thread.start()
    try:
        yield f"http://127.0.0.1:{server.server_address[1]}", state
    finally:
        server.shutdown()
        server.server_close()
        thread.join(timeout=5)


def _release_fixture_routes(version, assets):
    root = f"/releases/download/v{version}"
    sums = "".join(f"{hashlib.sha256(body).hexdigest()}  {name}\n" for name, body in assets.items())
    routes = {
        "/releases/latest": (302, {"Location": f"/releases/tag/v{version}"}, b""),
        f"/releases/tag/v{version}": (200, {}, b"release fixture\n"),
        f"{root}/SHA256SUMS": (200, {}, sums.encode("utf-8")),
    }
    for name, body in assets.items():
        routes[f"{root}/{name}"] = (200, {}, body)
    return routes


def _tar_gz_fixture(entries):
    buffer = io.BytesIO()
    with tarfile.open(fileobj=buffer, mode="w:gz") as archive:
        for name, body in entries.items():
            info = tarfile.TarInfo(name)
            info.size = len(body)
            info.mode = 0o755
            info.mtime = 0
            archive.addfile(info, io.BytesIO(body))
    return buffer.getvalue()


def _zip_fixture(entries):
    buffer = io.BytesIO()
    with zipfile.ZipFile(buffer, "w", zipfile.ZIP_DEFLATED) as archive:
        for name, body in entries.items():
            archive.writestr(name, body)
    return buffer.getvalue()


def _fake_posix_recorder():
    return "\n".join([
        "#!/bin/sh",
        'if [ -n "${TSB_TEST_RECORD:-}" ]; then',
        '  : > "$TSB_TEST_RECORD"',
        '  for arg in "$@"; do printf "%s\\n" "$arg" >> "$TSB_TEST_RECORD"; done',
        "fi",
        "",
    ]).encode("utf-8")


def _fake_ps_desktop_recorder():
    return "\n".join([
        "param([string]$InstallDir = '', [switch]$NoPath, [switch]$NoShortcuts, [switch]$NoRegistry, [switch]$SkipVerify, [switch]$Force)",
        "$value = [ordered]@{ InstallDir = $InstallDir; NoPath = [bool]$NoPath; NoShortcuts = [bool]$NoShortcuts; NoRegistry = [bool]$NoRegistry; SkipVerify = [bool]$SkipVerify; Force = [bool]$Force }",
        "if ($env:TSB_TEST_RECORD) { $value | ConvertTo-Json -Compress | Set-Content -LiteralPath $env:TSB_TEST_RECORD -Encoding UTF8 }",
        "",
    ])


def _fake_ps_server_recorder():
    return "\n".join([
        "param([string]$InstallDir = '', [int]$Port = 443, [switch]$NoTask, [switch]$NoStart, [string]$Listen = '', [string]$HostName = '', [switch]$SkipVerify)",
        "$value = [ordered]@{ SkipVerify = [bool]$SkipVerify; Port = $Port; NoService = [bool]$NoTask; NoStart = [bool]$NoStart }",
        "if ($env:TSB_TEST_RECORD) { $value | ConvertTo-Json -Compress | Set-Content -LiteralPath $env:TSB_TEST_RECORD -Encoding UTF8 }",
        "",
    ])


def _desktop_string_unescape(value):
    output = []
    i = 0
    while i < len(value):
        ch = value[i]
        if ch == "\\":
            assert i + 1 < len(value), value
            escaped = value[i + 1]
            mapping = {"s": " ", "n": "\n", "t": "\t", "r": "\r", "\\": "\\"}
            assert escaped in mapping, value
            output.append(mapping[escaped])
            i += 2
        else:
            output.append(ch)
            i += 1
    return "".join(output)


def _desktop_exec_arguments(value):
    value = _desktop_string_unescape(value)
    arguments = []
    current = []
    active = False
    i = 0
    while i < len(value):
        ch = value[i]
        if ch == " ":
            if active:
                arguments.append("".join(current))
                current = []
                active = False
            i += 1
        elif ch == '"':
            active = True
            i += 1
            while i < len(value) and value[i] != '"':
                if value[i] == "\\":
                    assert i + 1 < len(value), value
                    escaped = value[i + 1]
                    assert escaped in ('"', chr(96), "$", "\\"), value
                    current.append(escaped)
                    i += 2
                elif value.startswith("%%", i):
                    current.append("%")
                    i += 2
                else:
                    current.append(value[i])
                    i += 1
            assert i < len(value), value
            i += 1
        else:
            active = True
            if value.startswith("%%", i):
                current.append("%")
                i += 2
            else:
                current.append(ch)
                i += 1
    if active:
        arguments.append("".join(current))
    return arguments


VERSION = "1.2.3-rc.1"
COMMIT = "0123456789abcdef0123456789abcdef01234567"
PUBLISHED = "2026-01-02T03:04:05Z"
GENERATED = "2026-01-02T03:05:00Z"


def _manifest_document(**overrides):
    document = {
        "schema": release_schema.SCHEMA_MANIFEST,
        "schemaVersion": 1,
        "version": VERSION,
        "runtimeIdentifier": "linux-x64",
        "artifact": f"tsubasa-sharp-{VERSION}-linux-x64.tar.gz",
        "sha256": "ab" * 32,
        "publishedAt": PUBLISHED,
    }
    document.update(overrides)
    return document


def _asset(platform, kind, name, data=b"payload", *, rid=None, abis=None):
    record = {"platform": platform, "kind": kind, "file": name, "sha256": hashlib.sha256(data).hexdigest(), "size": len(data)}
    if rid is not None:
        record["rid"] = rid
    if abis is not None:
        record["abis"] = list(abis)
    return record


@test
def p256_key_roundtrip_and_rfc6979():
    key = p256.load_private_key(p256.generate_private_key().to_pem())
    message = b"tsubasa-sharp selftest"
    signature = key.sign(message)
    assert len(signature) == 64
    assert key.public_key.verify(message, signature)
    assert not key.public_key.verify(message + b"!", signature)
    # Verification must accept a high-S counterpart of a valid signature.
    r = int.from_bytes(signature[:32], "big")
    s = int.from_bytes(signature[32:], "big")
    high_s = r.to_bytes(32, "big") + (p256._N - s).to_bytes(32, "big")
    assert key.public_key.verify(message, high_s)
    reloaded_pub = p256.load_public_key(key.public_key.to_pem())
    assert (reloaded_pub.x, reloaded_pub.y) == (key.public_key.x, key.public_key.y)
    assert p256.spki_sha256(reloaded_pub) == hashlib.sha256(key.public_key.to_der()).hexdigest()
    # RFC 6979 A.2.5, message "sample": deterministic signature and public point.
    rfc = p256.PrivateKey(0xC9AFA9D845BA75166B5C215767B1D6934E50C3DB36E89B127B8A622B120F6721)
    sig = rfc.sign(b"sample", low_s=False)
    assert sig.hex().upper() == "EFD48B2AACB6A8FD1140DD9CD45E81D69D2C877B56AAF991C34D0EA84EAF3716F7CB1C942D657C41D436C7A1B6E29F65F3E900DBB9AFF4064DC4AB2F843ACDA8"
    assert rfc.public_key.x == 0x60FED4BA255A9D31C961EB74C6356D68C049B8923B61FA6CE669622E60F29FB6
    # The default release signature is low-S; its high-S counterpart matches
    # the RFC vector and must verify too (interoperable with other ECDSA code).
    low = rfc.sign(b"sample")
    assert low[32:] != sig[32:] and rfc.public_key.verify(b"sample", low)
    assert "PRIVATE KEY" not in repr(rfc)


@test
def canonical_json_rules():
    document = {"b": 1, "a": {"z": [3, 2], "y": "caf\u00e9"}, "signature": {"value": "ignored"}}
    assert canonical_json.canonical_bytes(document) == '{"a":{"y":"caf\u00e9","z":[3,2]},"b":1,"signature":{"value":"ignored"}}'.encode("utf-8")
    assert canonical_json.signed_payload_bytes(document) == '{"a":{"y":"caf\u00e9","z":[3,2]},"b":1}'.encode("utf-8")
    assert_raises(canonical_json.JsonFormatError, canonical_json.loads_strict, '{"a":1,"a":2}')
    assert_raises(canonical_json.JsonFormatError, canonical_json.loads_strict, '{"a":NaN}')
    assert_raises((canonical_json.JsonFormatError, TypeError, ValueError), canonical_json.canonical_bytes, {"a": 1.5})
    assert_raises((canonical_json.JsonFormatError, TypeError, ValueError), canonical_json.canonical_bytes, {"a": object()})


@test
def release_schema_manifest_validation():
    release_schema.validate_release_manifest(_manifest_document(), require_signature=False)
    release_schema.validate_release_manifest(_manifest_document(minVersion="1.2.3-alpha.1", releaseNotes="notes"), require_signature=False)
    release_schema.validate_release_manifest(_manifest_document(version="1.2.3+build"), require_signature=False)
    assert_raises(release_schema.SchemaError, release_schema.validate_release_manifest, _manifest_document(version="1.2"), require_signature=False)
    assert_raises(release_schema.SchemaError, release_schema.validate_release_manifest, _manifest_document(runtimeIdentifier="Linux"), require_signature=False)
    assert_raises(release_schema.SchemaError, release_schema.validate_release_manifest, _manifest_document(minVersion="9.9.9"), require_signature=False)
    assert_raises(release_schema.SchemaError, release_schema.validate_release_manifest, _manifest_document(extra="nope"), require_signature=False)
    assert_raises(release_schema.SchemaError, release_schema.validate_release_manifest, _manifest_document(artifact="../escape.tar.gz"), require_signature=False)
    assert_raises(release_schema.SchemaError, release_schema.validate_release_manifest, _manifest_document(), require_signature=True)


@test
def rollout_manifest_signing_and_verification():
    key = p256.generate_private_key()
    unsigned = _manifest_document()
    signed = rollout_manifest.sign_manifest_document(unsigned, key, "selftest-key")
    assert "signature" not in unsigned
    assert signed["signature"]["algorithm"] == "ecdsa-p256-sha256"
    reparsed = json.loads(canonical_json.document_text(signed))
    verified = rollout_manifest.verify_manifest_document(reparsed, key.public_key, expected_key_id="selftest-key")
    assert verified["version"] == VERSION and verified["runtimeIdentifier"] == "linux-x64"
    # Reformatting whitespace must not change the signed payload.
    pretty = json.dumps(signed, indent=4, sort_keys=True)
    assert rollout_manifest.verify_manifest_document(json.loads(pretty), key.public_key)["sha256"] == "ab" * 32
    tampered = copy.deepcopy(signed)
    tampered["artifact"] = "other.tar.gz"
    assert_raises(release_schema.SchemaError, rollout_manifest.verify_manifest_document, tampered, key.public_key)
    other_key = p256.generate_private_key()
    assert_raises(release_schema.SchemaError, rollout_manifest.verify_manifest_document, signed, other_key.public_key)
    assert_raises(release_schema.SchemaError, rollout_manifest.verify_manifest_document, signed, key.public_key, expected_key_id="wrong")
    assert_raises(release_schema.SchemaError, rollout_manifest.sign_manifest_document, signed, key, "selftest-key", require_new=True)
    resigned = rollout_manifest.sign_manifest_document(signed, other_key, "rotated-key")
    assert rollout_manifest.verify_manifest_document(resigned, other_key.public_key, expected_key_id="rotated-key")["version"] == VERSION
    assert_raises(release_schema.SchemaError, rollout_manifest.verify_manifest_document, signed, key.public_key, expected_key_id="bad id!")
    assert_raises(release_schema.SchemaError, rollout_manifest.sign_manifest_document, _manifest_document(), key, "bad id!")


@test
def update_feed_roundtrip_and_asset_checks():
    key = p256.generate_private_key()
    with tempfile.TemporaryDirectory() as temporary:
        root = Path(temporary)
        (root / "linux.tar.gz").write_bytes(b"linux-cli")
        (root / "app.apk").write_bytes(b"android-apk")
        assets = [
            _asset("linux", "cli", "linux.tar.gz", b"linux-cli", rid="linux-x64"),
            _asset("android", "apk", "app.apk", b"android-apk", abis=["arm64-v8a", "x86_64"]),
        ]
        unsigned = update_feed.build_update_feed(
            version=VERSION, commit=COMMIT, channel="beta", published_at=PUBLISHED, generated_at=GENERATED, assets=assets,
        )
        signed = update_feed.sign_update_feed(unsigned, key, "feed-key")
        verified = update_feed.verify_feed(
            json.loads(canonical_json.document_text(signed)), key.public_key, expected_key_id="feed-key",
            assets_dir=root, required_platforms=("linux", "android"),
        )
        assert verified["version"] == VERSION and len(verified["assets"]) == 2
        assert_raises(release_schema.SchemaError, update_feed.verify_feed, signed, key.public_key, required_platforms=("windows",))
        tampered = copy.deepcopy(signed)
        tampered["version"] = "9.9.9"
        assert_raises(release_schema.SchemaError, update_feed.verify_feed, tampered, key.public_key)
        (root / "app.apk").write_bytes(b"android-apk-tampered")
        assert_raises(release_schema.SchemaError, update_feed.verify_feed, signed, key.public_key, assets_dir=root)
        bad_android = [dict(assets[1], rid="android-arm64")]
        assert_raises(release_schema.SchemaError, update_feed.build_update_feed, version=VERSION, commit=COMMIT, channel="stable", published_at=PUBLISHED, generated_at=GENERATED, assets=bad_android)
        bad_slot = [assets[0], dict(assets[0], file="copy.tar.gz")]
        assert_raises(release_schema.SchemaError, update_feed.build_update_feed, version=VERSION, commit=COMMIT, channel="stable", published_at=PUBLISHED, generated_at=GENERATED, assets=bad_slot)
        for bad_file in ("%2e%2e/escape.tar.gz", "linux.tar.gz?download=1", "linux.tar.gz#fragment"):
            bad_path = [dict(assets[0], file=bad_file)]
            assert_raises(release_schema.SchemaError, update_feed.build_update_feed, version=VERSION, commit=COMMIT, channel="stable", published_at=PUBLISHED, generated_at=GENERATED, assets=bad_path)
        assert_raises(release_schema.SchemaError, update_feed.build_update_feed, version=VERSION + "+build.5", commit=COMMIT, channel="stable", published_at=PUBLISHED, generated_at=GENERATED, assets=assets)
        assert_raises(release_schema.SchemaError, update_feed.build_update_feed, version=VERSION, min_version=VERSION + "+build.5", commit=COMMIT, channel="stable", published_at=PUBLISHED, generated_at=GENERATED, assets=assets)
        assert_raises(release_schema.SchemaError, update_feed.build_update_feed, version=VERSION, commit=COMMIT, channel="stable", published_at=PUBLISHED, generated_at=GENERATED, assets=[])
        assert_raises(release_schema.SchemaError, update_feed.build_update_feed, version=VERSION, commit="not-hex", channel="stable", published_at=PUBLISHED, generated_at=GENERATED, assets=assets)


@test
def archive_roundtrip_and_rejections():
    with tempfile.TemporaryDirectory() as temporary:
        root = Path(temporary)
        src = root / "src"
        (src / "sub").mkdir(parents=True)
        (src / "hello.txt").write_text("hello\n", encoding="utf-8")
        (src / "sub" / "tool.bin").write_bytes(b"\x00\x01\x02")
        for kind in ("zip", "tar.gz"):
            archive = root / f"bundle.{kind}"
            if kind == "zip":
                archive_utils.make_zip_from_dir(src, archive)
            else:
                archive_utils.make_tar_gz_from_dir(src, archive)
            dest = root / f"out-{kind}"
            archive_utils.extract_archive(archive, dest)
            assert (dest / "hello.txt").read_text(encoding="utf-8") == "hello\n"
            assert (dest / "sub" / "tool.bin").read_bytes() == b"\x00\x01\x02"
            archive_utils.write_sha256sums(dest)
            checksums = archive_utils.verify_sha256sums(dest)
            assert set(checksums) == {"hello.txt", "sub/tool.bin"}
        sidecar = root / "sidecar.bin"
        sidecar.write_bytes(b"payload")
        digest = archive_utils.write_sha256_sidecar(sidecar)
        assert digest == hashlib.sha256(b"payload").hexdigest()
        assert archive_utils.verify_sha256_sidecar(sidecar) == digest
        sidecar.write_bytes(b"changed")
        assert_raises(archive_utils.ArchiveError, archive_utils.verify_sha256_sidecar, sidecar)
        # Traversal and symlink entries must be rejected.
        bad_zip = root / "bad.zip"
        with zipfile.ZipFile(bad_zip, "w") as bundle:
            bundle.writestr("../escape.txt", "nope")
        assert_raises(archive_utils.ArchiveError, archive_utils.extract_archive, bad_zip, root / "bad-out")
        link_zip = root / "link.zip"
        with zipfile.ZipFile(link_zip, "w") as bundle:
            info = zipfile.ZipInfo("link")
            info.external_attr = (stat.S_IFLNK | 0o777) << 16
            bundle.writestr(info, "target")
        assert_raises(archive_utils.ArchiveError, archive_utils.extract_archive, link_zip, root / "link-out")
        bad_tar = root / "bad.tar.gz"
        with tarfile.open(bad_tar, "w:gz") as bundle:
            info = tarfile.TarInfo("../escape.txt")
            data = b"nope"
            info.size = len(data)
            import io
            bundle.addfile(info, io.BytesIO(data))
        assert_raises(archive_utils.ArchiveError, archive_utils.extract_archive, bad_tar, root / "bad-tar-out")
        tampered = root / "out-zip"
        (tampered / "hello.txt").write_text("tampered", encoding="utf-8")
        assert_raises(archive_utils.ArchiveError, archive_utils.verify_sha256sums, tampered)


@test
def package_cli_builds_platform_archives():
    with tempfile.TemporaryDirectory() as temporary:
        root = Path(temporary)
        cases = [
            ("win-x64", "TsubasaSharp.Cli.exe", b"MZ" + b"\x00" * 32, "tsubasa-sharp.exe", ".zip"),
            ("win-arm64", "TsubasaSharp.Cli.exe", b"MZ" + b"\x00" * 32, "tsubasa-sharp.exe", ".zip"),
            ("linux-x64", "TsubasaSharp.Cli", b"\x7fELF" + b"\x00" * 32, "tsubasa-sharp", ".tar.gz"),
            ("linux-arm64", "TsubasaSharp.Cli", b"\x7fELF" + b"\x00" * 32, "tsubasa-sharp", ".tar.gz"),
            ("osx-arm64", "TsubasaSharp.Cli", b"\xcf\xfa\xed\xfe" + b"\x00" * 32, "tsubasa-sharp", ".tar.gz"),
        ]
        for rid, source_name, magic, executable, extension in cases:
            publish = root / f"publish-{rid}"
            publish.mkdir()
            (publish / source_name).write_bytes(magic)
            helper = "gvisor-helper.exe" if rid.startswith("win-") else "gvisor-helper"
            (publish / helper).write_bytes(magic)
            (publish / "extra.txt").write_text("extra", encoding="utf-8")
            windivert_files = ()
            if rid == package_cli.WINDIVERT_RID:
                _write_windivert_fixture(publish)
                windivert_files = tuple(package_cli.WINDIVERT_RUNTIME_FILES)
            wintun_members: set[str] = set()
            if rid.startswith("win-"):
                _copy_wintun_payload(publish, rid)
                wintun_members = {"wintun.dll", "wintun/LICENSE.txt", "wintun/PROVENANCE.txt"}
            out = root / f"out-{rid}"
            extra = {}
            if rid == "win-x64":
                extra = {"install-server.ps1": root / "install-server.ps1", "README.txt": root / "README.txt"}
                (root / "install-server.ps1").write_text("# installer", encoding="utf-8")
                (root / "README.txt").write_text("readme", encoding="utf-8")
            archive = package_cli.package_cli(
                rid=rid, version=VERSION, publish_dir=publish, output_dir=out, commit=COMMIT, extra_files=extra,
            )
            assert archive.name == f"tsubasa-sharp-{VERSION}-{rid}{extension}"
            assert archive_utils.verify_sha256_sidecar(archive) == archive_utils.sha256_file(archive)
            extracted = root / f"extracted-{rid}"
            archive_utils.extract_archive(archive, extracted)
            assert (extracted / executable).read_bytes() == magic
            if sys.platform != "win32" and extension == ".tar.gz":
                with tarfile.open(archive) as bundle:
                    for entry in (executable, helper):
                        assert bundle.getmember(entry).mode & 0o111, entry
            assert (extracted / "VERSION").read_text(encoding="utf-8").strip() == VERSION
            info = (extracted / "BUILD-INFO.txt").read_text(encoding="utf-8")
            assert "kind=cli" in info and "runtime=NativeAOT" in info and f"rid={rid}" in info and f"commit={COMMIT}" in info
            for name in windivert_files:
                assert (extracted / name).read_bytes() == (publish / name).read_bytes(), name
            for name in set(package_cli.WINDIVERT_RUNTIME_FILES) - set(windivert_files):
                assert not (extracted / name).exists(), (rid, name)
            expected = {"extra.txt", helper, executable, "VERSION", "BUILD-INFO.txt"} | set(extra) | set(windivert_files) | wintun_members
            assert set(archive_utils.verify_sha256sums(extracted)) == expected
            if extra:
                assert (extracted / "install-server.ps1").read_text(encoding="utf-8") == "# installer"
        missing_payload = root / "publish-missing-windivert"
        shutil.copytree(root / "publish-win-x64", missing_payload)
        (missing_payload / "WinDivert64.sys").unlink()
        exc = assert_raises(
            package_cli.PackagingError, package_cli.package_cli, rid="win-x64", version=VERSION,
            publish_dir=missing_payload, output_dir=root / "bad-missing-payload", commit=COMMIT,
        )
        assert "WinDivert64.sys" in str(exc), exc
        wrong_arch = root / "publish-x86-windivert"
        shutil.copytree(root / "publish-win-x64", wrong_arch)
        (wrong_arch / "WinDivert.dll").write_bytes(_fake_pe(0x14C))
        exc = assert_raises(
            package_cli.PackagingError, package_cli.package_cli, rid="win-x64", version=VERSION,
            publish_dir=wrong_arch, output_dir=root / "bad-arch-payload", commit=COMMIT,
        )
        assert "x64" in str(exc), exc
        # A Windows payload with no Wintun DLL, or with the wrong architecture, must be rejected.
        missing_wintun = root / "missing-wintun"
        missing_wintun.mkdir()
        (missing_wintun / "tsubasa-sharp.exe").write_bytes(b"MZ" + b"\x00" * 32)
        (missing_wintun / "gvisor-helper.exe").write_bytes(b"MZ" + b"\x00" * 32)
        _write_windivert_fixture(missing_wintun)
        exc = assert_raises(package_cli.PackagingError, package_cli.package_cli, rid="win-x64", version=VERSION, publish_dir=missing_wintun, output_dir=root / "missing-wintun-out", commit=COMMIT)
        assert "wintun.dll" in str(exc)
        wrong_wintun = root / "wrong-wintun"
        wrong_wintun.mkdir()
        (wrong_wintun / "tsubasa-sharp.exe").write_bytes(b"MZ" + b"\x00" * 32)
        (wrong_wintun / "gvisor-helper.exe").write_bytes(b"MZ" + b"\x00" * 32)
        _write_windivert_fixture(wrong_wintun)
        _copy_wintun_payload(wrong_wintun, "win-arm64")
        exc = assert_raises(package_cli.PackagingError, package_cli.package_cli, rid="win-x64", version=VERSION, publish_dir=wrong_wintun, output_dir=root / "wrong-wintun-out", commit=COMMIT)
        assert "win-x64" in str(exc) and "SHA-256" in str(exc)
        bad_publish = root / "bad-publish"
        bad_publish.mkdir()
        (bad_publish / "TsubasaSharp.Cli.exe").write_bytes(b"not an executable")
        assert_raises(package_cli.PackagingError, package_cli.package_cli, rid="win-x64", version=VERSION, publish_dir=bad_publish, output_dir=root / "bad-out", commit=COMMIT)
        assert_raises(package_cli.PackagingError, package_cli.package_cli, rid="win-x64", version="1.0.0+meta", publish_dir=bad_publish, output_dir=root / "bad-out2", commit=COMMIT)


@test
def package_desktop_builds_archives_and_plist():
    plist = plistlib.loads(package_desktop.make_info_plist(VERSION, "42"))
    assert plist["CFBundleIdentifier"] == package_desktop.BUNDLE_ID
    assert plist["CFBundleExecutable"] == package_desktop.APP_BINARY
    assert plist["CFBundleShortVersionString"] == VERSION
    assert plist["CFBundleVersion"] == "42"
    assert_raises(package_desktop.PackagingError, package_desktop.make_info_plist, VERSION, "bad build")
    with tempfile.TemporaryDirectory() as temporary:
        root = Path(temporary)
        win_cli_publish = root / "win-cli-publish"
        win_cli_publish.mkdir()
        (win_cli_publish / "TsubasaSharp.Cli.exe").write_bytes(b"MZ" + b"\x00" * 32)
        (win_cli_publish / "gvisor-helper.exe").write_bytes(b"MZ" + b"\x00" * 32)
        _write_windivert_fixture(win_cli_publish)
        _copy_wintun_payload(win_cli_publish, "win-x64")
        win_cli = package_cli.package_cli(rid="win-x64", version=VERSION, publish_dir=win_cli_publish, output_dir=root / "win-cli-out", commit=COMMIT)
        win_publish = root / "win-publish"
        win_publish.mkdir()
        (win_publish / "TsubasaSharp.App.Avalonia.exe").write_bytes(b"MZ" + b"\x00" * 32)
        (win_publish / "gvisor-helper.exe").write_bytes(b"MZ" + b"\x00" * 32)
        _write_windivert_fixture(win_publish)
        _copy_wintun_payload(win_publish, "win-x64")
        (win_publish / "TsubasaSharp.App.Avalonia.runtimeconfig.json").write_text(
            json.dumps({"runtimeOptions": {"includedFrameworks": [{"name": "Microsoft.NETCore.App", "version": "11.0.0"}]}}),
            encoding="utf-8",
        )
        win_archive = package_desktop.package_desktop(
            rid="win-x64", version=VERSION, publish_dir=win_publish, output_dir=root / "win-out", commit=COMMIT, build_number="42",
            cli_archive=win_cli,
        )
        assert win_archive.name == f"tsubasa-sharp-client-{VERSION}-win-x64.zip"
        win_extracted = root / "win-extracted"
        archive_utils.extract_archive(win_archive, win_extracted)
        assert (win_extracted / "app" / "TsubasaSharp.App.Avalonia.exe").is_file()
        assert (win_extracted / "cli" / "tsubasa-sharp.exe").is_file()
        assert (win_extracted / "app" / "gvisor-helper.exe").is_file()
        assert (win_extracted / "cli" / "gvisor-helper.exe").is_file()
        for name in package_cli.WINDIVERT_RUNTIME_FILES:
            assert (win_extracted / "app" / name).read_bytes() == (win_publish / name).read_bytes(), name
            assert (win_extracted / "cli" / name).read_bytes() == (win_cli_publish / name).read_bytes(), name
        for payload_root in ("app", "cli"):
            for member in ("wintun.dll", "wintun/LICENSE.txt", "wintun/PROVENANCE.txt"):
                assert (win_extracted / payload_root / member).is_file(), f"{payload_root}/{member}"
        for required in ("install.ps1", "uninstall.ps1", "README.txt", "VERSION", "SHA256SUMS", "BUILD-INFO.txt"):
            assert (win_extracted / required).is_file(), required
        info = (win_extracted / "BUILD-INFO.txt").read_text(encoding="utf-8")
        assert "kind=desktop" in info and "runtime=CoreCLR self-contained" in info
        archive_utils.verify_sha256sums(win_extracted)
        missing_desktop_payload = root / "win-publish-missing-windivert"
        shutil.copytree(win_publish, missing_desktop_payload)
        (missing_desktop_payload / "NOTICE.WinDivert").unlink()
        exc = assert_raises(
            package_desktop.PackagingError, package_desktop.package_desktop, rid="win-x64", version=VERSION,
            publish_dir=missing_desktop_payload, output_dir=root / "bad-missing-desktop-payload", commit=COMMIT,
            cli_archive=win_cli,
        )
        assert "NOTICE.WinDivert" in str(exc), exc
        bad_publish = root / "bad-desktop"
        bad_publish.mkdir()
        (bad_publish / "TsubasaSharp.App.Avalonia.exe").write_bytes(b"MZ" + b"\x00" * 32)
        (bad_publish / "TsubasaSharp.App.Avalonia.runtimeconfig.json").write_text(
            json.dumps({"runtimeOptions": {"framework": {"name": "Microsoft.NETCore.App", "version": "11.0.0"}}}),
            encoding="utf-8",
        )
        exc = assert_raises(package_desktop.PackagingError, package_desktop.package_desktop, rid="win-x64", version=VERSION, publish_dir=bad_publish, output_dir=root / "bad-out", commit=COMMIT, cli_archive=win_cli)
        assert "self-contained" in str(exc)
        empty_publish = root / "empty-desktop"
        empty_publish.mkdir()
        (empty_publish / "TsubasaSharp.App.Avalonia.exe").write_bytes(b"MZ" + b"\x00" * 32)
        assert_raises(package_desktop.PackagingError, package_desktop.package_desktop, rid="win-x64", version=VERSION, publish_dir=empty_publish, output_dir=root / "bad-out", commit=COMMIT, cli_archive=win_cli)
        linux_publish = root / "linux-publish"
        linux_publish.mkdir()
        (linux_publish / "TsubasaSharp.App.Avalonia").write_bytes(b"\x7fELF" + b"\x00" * 32)
        (linux_publish / "gvisor-helper").write_bytes(b"\x7fELF" + b"\x00" * 32)
        (linux_publish / "TsubasaSharp.App.Avalonia.runtimeconfig.json").write_text(
            json.dumps({"runtimeOptions": {"includedFrameworks": [{"name": "Microsoft.NETCore.App", "version": "11.0.0"}]}}),
            encoding="utf-8",
        )
        linux_cli_publish = root / "linux-cli-publish"
        linux_cli_publish.mkdir()
        (linux_cli_publish / "TsubasaSharp.Cli").write_bytes(b"\x7fELF" + b"\x00" * 32)
        (linux_cli_publish / "gvisor-helper").write_bytes(b"\x7fELF" + b"\x00" * 32)
        linux_cli = package_cli.package_cli(rid="linux-arm64", version=VERSION, publish_dir=linux_cli_publish, output_dir=root / "linux-cli-out", commit=COMMIT)
        # A Linux desktop bundle without its matching CLI archive cannot run the engine/TUN helper.
        assert_raises(
            package_desktop.PackagingError, package_desktop.package_desktop,
            rid="linux-arm64", version=VERSION, publish_dir=linux_publish, output_dir=root / "linux-out", commit=COMMIT, build_number="42",
        )
        linux_archive = package_desktop.package_desktop(
            rid="linux-arm64", version=VERSION, publish_dir=linux_publish, output_dir=root / "linux-out", commit=COMMIT, build_number="42",
            cli_archive=linux_cli,
        )
        assert linux_archive.name == f"tsubasa-sharp-client-{VERSION}-linux-arm64.tar.gz"
        linux_extracted = root / "linux-extracted"
        archive_utils.extract_archive(linux_archive, linux_extracted)
        assert (linux_extracted / "TsubasaSharp.App.Avalonia").is_file()
        assert (linux_extracted / "cli" / "tsubasa-sharp").is_file()
        assert (linux_extracted / "gvisor-helper").is_file()
        assert (linux_extracted / "cli" / "gvisor-helper").is_file()
        if sys.platform != "win32":
            with tarfile.open(linux_archive) as bundle:
                for entry in ("TsubasaSharp.App.Avalonia", "gvisor-helper", "cli/tsubasa-sharp", "cli/gvisor-helper"):
                    assert bundle.getmember(entry).mode & 0o111, entry
        for required in ("install.sh", "uninstall.sh", "README.txt", "VERSION", "BUILD-INFO.txt"):
            assert (linux_extracted / required).is_file(), required
        archive_utils.verify_sha256sums(linux_extracted)
        if sys.platform != "darwin":
            mac_publish = root / "mac-publish"
            mac_publish.mkdir()
            (mac_publish / "TsubasaSharp.App.Avalonia").write_bytes(b"\xcf\xfa\xed\xfe" + b"\x00" * 32)
            exc = assert_raises(package_desktop.PackagingError, package_desktop.package_desktop, rid="osx-arm64", version=VERSION, publish_dir=mac_publish, output_dir=root / "mac-out", commit=COMMIT)
            assert "macOS host" in str(exc)


def _write_fake_ios_extension(app: Path, version: str, build: str = "1") -> None:
    extension = app / "PlugIns" / package_ios.EXTENSION_BUNDLE_NAME
    extension.mkdir(parents=True)
    (extension / "Info.plist").write_bytes(plistlib.dumps({
        "CFBundleIdentifier": package_ios.EXTENSION_BUNDLE_ID,
        "CFBundleExecutable": "TsubasaSharp.App.iOS.Extension",
        "CFBundleShortVersionString": version,
        "CFBundleVersion": build,
        "CFBundlePackageType": "XPC!",
        "NSExtension": {
            "NSExtensionPointIdentifier": package_ios.EXTENSION_POINT_ID,
            "NSExtensionPrincipalClass": package_ios.EXTENSION_PRINCIPAL_CLASS,
        },
    }))
    (extension / "TsubasaSharp.App.iOS.Extension").write_bytes(b"\xcf\xfa\xed\xfe" + b"\x00" * 32)


@test
def ios_ipa_layout_has_single_payload_prefix():
    with tempfile.TemporaryDirectory() as temporary:
        root = Path(temporary)
        stage = root / "stage"
        stage.mkdir()
        (stage / "Info.plist").write_bytes(plistlib.dumps({
            "CFBundleIdentifier": package_ios.BUNDLE_ID,
            "CFBundleDisplayName": package_ios.APP_DISPLAY_NAME,
            "CFBundleExecutable": package_ios.APP_BINARY,
            "CFBundleShortVersionString": VERSION,
            "CFBundleVersion": "1",
        }))
        (stage / package_ios.APP_BINARY).write_bytes(b"\xcf\xfa\xed\xfe" + b"\x00" * 32)
        _write_fake_ios_extension(stage, VERSION)
        ipa = root / "test.ipa"
        archive_utils.make_zip_from_dir(stage, ipa, prefix=package_ios.IPA_PREFIX)
        with zipfile.ZipFile(ipa) as bundle:
            names = bundle.namelist()
        assert "Payload/TsubasaSharp.App.app/Info.plist" in names
        assert all(name.startswith("Payload/TsubasaSharp.App.app/") for name in names)
        assert not any(name.startswith("Payload/TsubasaSharp.App.app/Payload/") for name in names)
        build_release._validate_ios_ipa(ipa, VERSION)
        source = Path(package_ios.__file__).read_text(encoding="utf-8")
        assert "make_zip_from_dir(app, archive, prefix=IPA_PREFIX)" in source
        if sys.platform != "darwin":
            exc = assert_raises(package_ios.PackagingError, package_ios.package_ios, app_dir=stage, version=VERSION, output_dir=root / "out")
            assert "macOS host" in str(exc)


IOS_TEAM_ID = "AB12CD34EF"
IOS_CERTIFICATE_BYTES = b"fake-apple-distribution-certificate"
IOS_CERTIFICATE_SHA1 = hashlib.sha1(IOS_CERTIFICATE_BYTES).hexdigest().upper()
IOS_IDENTITY_NAME = f"Apple Distribution: Tsubasa Example ({IOS_TEAM_ID})"
IOS_PROFILE_UUIDS = {
    "app": "11111111-1111-4111-8111-111111111111",
    "extension": "22222222-2222-4222-8222-222222222222",
}


def _fake_apple_profile(role: str) -> dict:
    bundle_id = ios_sign.EXTENSION_BUNDLE_ID if role == "extension" else ios_sign.APP_BUNDLE_ID
    expires = dt.datetime.now(dt.timezone.utc).replace(tzinfo=None) + dt.timedelta(days=365)
    profile = {
        "Name": f"Tsubasa {role} Distribution",
        "UUID": IOS_PROFILE_UUIDS[role],
        "TeamIdentifier": [IOS_TEAM_ID],
        "Entitlements": {
            "application-identifier": f"{IOS_TEAM_ID}.{bundle_id}",
            "com.apple.developer.team-identifier": IOS_TEAM_ID,
            "get-task-allow": False,
            "com.apple.developer.networking.networkextension": ["packet-tunnel-provider"],
            "com.apple.security.application-groups": [ios_sign.APP_GROUP],
        },
        "ExpirationDate": expires,
        "DeveloperCertificates": [IOS_CERTIFICATE_BYTES],
    }
    if role == "extension":
        profile["ProvisionedDevices"] = ["00008110-000000000000001E"]
    return profile


def _fake_apple_metadata() -> dict:
    profiles = {
        role: ios_sign.profile_metadata(_fake_apple_profile(role), role=role, team_id=IOS_TEAM_ID)
        for role in ios_sign.SIGNING_ROLES
    }
    return {
        "schema": ios_sign.PREPARE_SCHEMA,
        "schemaVersion": ios_sign.SCHEMA_VERSION,
        "mode": ios_sign.MODE_APPLE,
        "teamId": IOS_TEAM_ID,
        "identity": {"sha1": IOS_CERTIFICATE_SHA1, "name": IOS_IDENTITY_NAME},
        "provisioningProfiles": profiles,
    }


def _fake_signed_ios_app(root: Path, build: str = "77") -> tuple[Path, Path, dict]:
    app = root / "signed-app"
    app.mkdir()
    (app / "Info.plist").write_bytes(plistlib.dumps({
        "CFBundleIdentifier": package_ios.BUNDLE_ID,
        "CFBundleDisplayName": package_ios.APP_DISPLAY_NAME,
        "CFBundleExecutable": package_ios.APP_BINARY,
        "CFBundleShortVersionString": VERSION,
        "CFBundleVersion": build,
    }))
    (app / package_ios.APP_BINARY).write_bytes(b"\xcf\xfa\xed\xfe" + b"\x00" * 32)
    _write_fake_ios_extension(app, VERSION, build=build)
    metadata = _fake_apple_metadata()
    for role, bundle in (("app", app), ("extension", app / "PlugIns" / package_ios.EXTENSION_BUNDLE_NAME)):
        # Plain plist bytes stand in for a CMS-wrapped profile; decode_profile_file is patched in tests.
        (bundle / "embedded.mobileprovision").write_bytes(plistlib.dumps(_fake_apple_profile(role)))
    metadata_path = root / "ios-signing-metadata.json"
    metadata_path.write_text(json.dumps(metadata, indent=2), encoding="utf-8")
    return app, metadata_path, metadata


def _fake_apple_codesign(arguments, action):
    def completed(stdout="", stderr=""):
        return subprocess.CompletedProcess(["codesign", *arguments], 0, stdout, stderr)

    if arguments[0] == "--verify":
        return completed()
    bundle = Path(arguments[-1])
    extension = bundle.suffix == ".appex"
    bundle_id = ios_sign.EXTENSION_BUNDLE_ID if extension else ios_sign.APP_BUNDLE_ID
    if "--entitlements" in arguments:
        entitlements = {
            "application-identifier": f"{IOS_TEAM_ID}.{bundle_id}",
            "com.apple.developer.team-identifier": IOS_TEAM_ID,
            "get-task-allow": False,
            "com.apple.developer.networking.networkextension": ["packet-tunnel-provider"],
            "com.apple.security.application-groups": [ios_sign.APP_GROUP],
        }
        return completed(stdout=plistlib.dumps(entitlements).decode("utf-8"))
    details = "\n".join([
        f"Identifier={bundle_id}",
        f"Authority={IOS_IDENTITY_NAME}",
        "Authority=Apple Worldwide Developer Relations Certification Authority",
        "Authority=Apple Root CA",
        f"TeamIdentifier={IOS_TEAM_ID}",
        "Sealed Resources version=2",
    ])
    return completed(stderr=details + "\n")


@contextlib.contextmanager
def _fake_apple_signing_host():
    original_platform = sys.platform
    original_require = package_ios._require_macos_tools
    original_codesign = package_ios._run_codesign
    original_decode = ios_sign.decode_profile_file
    sys.platform = "darwin"
    package_ios._require_macos_tools = lambda *names: None
    package_ios._run_codesign = _fake_apple_codesign
    ios_sign.decode_profile_file = lambda path, *, run=None: plistlib.loads(Path(path).read_bytes())
    try:
        yield
    finally:
        sys.platform = original_platform
        package_ios._require_macos_tools = original_require
        package_ios._run_codesign = original_codesign
        ios_sign.decode_profile_file = original_decode


@test
def ios_sign_profile_validation_and_keychain_preparation():
    app_profile = _fake_apple_profile("app")
    extension_profile = _fake_apple_profile("extension")
    app_meta = ios_sign.profile_metadata(app_profile, role="app", team_id=IOS_TEAM_ID)
    extension_meta = ios_sign.profile_metadata(extension_profile, role="extension", team_id=IOS_TEAM_ID)
    assert app_meta["bundleId"] == ios_sign.APP_BUNDLE_ID and extension_meta["bundleId"] == ios_sign.EXTENSION_BUNDLE_ID
    assert app_meta["distribution"] == "app-store" and extension_meta["distribution"] == "ad-hoc"
    assert app_meta["uuid"] == IOS_PROFILE_UUIDS["app"] and app_meta["expiresAt"].endswith("Z")
    assert app_meta["developerCertificateSha1"] == [IOS_CERTIFICATE_SHA1]
    assert ios_sign.signing_mode({}) == "adhoc"
    secrets = {name: "configured" for name in ios_sign.REQUIRED_SIGNING_ENV}
    secrets[ios_sign.ENV_TEAM_ID] = IOS_TEAM_ID
    assert ios_sign.signing_mode(secrets) == "apple"
    partial = dict(secrets)
    partial.pop(ios_sign.ENV_P12_PASSWORD)
    exc = assert_raises(ios_sign.IOSSigningError, ios_sign.signing_mode, partial)
    assert ios_sign.ENV_P12_PASSWORD in str(exc) and "all six or none" in str(exc)
    assert_raises(ios_sign.IOSSigningError, ios_sign.signing_mode, {**secrets, ios_sign.ENV_TEAM_ID: "short"})
    assert ios_sign.decode_base64_secret(" Zm9v\n", "test") == b"foo"
    assert_raises(ios_sign.IOSSigningError, ios_sign.decode_base64_secret, "%%%", "test")

    bad = copy.deepcopy(app_profile)
    bad["ExpirationDate"] = dt.datetime(2020, 1, 1)
    exc = assert_raises(ios_sign.IOSSigningError, ios_sign.profile_metadata, bad, role="app", team_id=IOS_TEAM_ID)
    assert "expired" in str(exc)
    bad = copy.deepcopy(app_profile)
    del bad["Entitlements"][ios_sign.NETWORK_EXTENSION_ENTITLEMENT]
    exc = assert_raises(ios_sign.IOSSigningError, ios_sign.profile_metadata, bad, role="app", team_id=IOS_TEAM_ID)
    assert "networkextension" in str(exc)
    bad = copy.deepcopy(app_profile)
    bad["Entitlements"][ios_sign.APP_GROUPS_ENTITLEMENT] = ["group.example.other"]
    exc = assert_raises(ios_sign.IOSSigningError, ios_sign.profile_metadata, bad, role="app", team_id=IOS_TEAM_ID)
    assert "App Group" in str(exc)
    bad = copy.deepcopy(app_profile)
    bad["Entitlements"][ios_sign.GET_TASK_ALLOW_ENTITLEMENT] = True
    exc = assert_raises(ios_sign.IOSSigningError, ios_sign.profile_metadata, bad, role="app", team_id=IOS_TEAM_ID)
    assert "development profile" in str(exc)
    bad = copy.deepcopy(app_profile)
    bad["TeamIdentifier"] = ["ZZZZZZZZZZ"]
    exc = assert_raises(ios_sign.IOSSigningError, ios_sign.profile_metadata, bad, role="app", team_id=IOS_TEAM_ID)
    assert "does not belong" in str(exc)
    bad = copy.deepcopy(app_profile)
    bad["Entitlements"]["application-identifier"] = f"{IOS_TEAM_ID}.io.github.aloento.other"
    exc = assert_raises(ios_sign.IOSSigningError, ios_sign.profile_metadata, bad, role="app", team_id=IOS_TEAM_ID)
    assert "application-identifier" in str(exc)
    bad = copy.deepcopy(extension_profile)
    bad["UUID"] = "not-a-uuid"
    exc = assert_raises(ios_sign.IOSSigningError, ios_sign.profile_metadata, bad, role="extension", team_id=IOS_TEAM_ID)
    assert "UUID" in str(exc)

    identity_output = "\n".join([
        f'  1) {IOS_CERTIFICATE_SHA1} "{IOS_IDENTITY_NAME}"',
        f'  2) {"B" * 40} "Apple Development: Other ({IOS_TEAM_ID})" (CSSMERR_TP_NOT_TRUSTED)',
        "     2 valid identities found",
    ])
    parsed = ios_sign.parse_keychain_identities(identity_output)
    assert parsed == [(IOS_CERTIFICATE_SHA1, IOS_IDENTITY_NAME)]
    assert ios_sign.select_signing_identity(parsed, [IOS_CERTIFICATE_SHA1]) == (IOS_CERTIFICATE_SHA1, IOS_IDENTITY_NAME)
    exc = assert_raises(ios_sign.IOSSigningError, ios_sign.select_signing_identity, parsed, ["D" * 40])
    assert "Apple Distribution" in str(exc)
    preferred = ios_sign.select_signing_identity(
        [(IOS_CERTIFICATE_SHA1, "Apple Development: Example"), (IOS_CERTIFICATE_SHA1, IOS_IDENTITY_NAME)],
        [IOS_CERTIFICATE_SHA1],
    )
    assert preferred == (IOS_CERTIFICATE_SHA1, IOS_IDENTITY_NAME)

    with tempfile.TemporaryDirectory() as temporary:
        root = Path(temporary)
        environment = {
            ios_sign.ENV_P12_BASE64: base64.b64encode(b"fake-p12").decode("ascii"),
            ios_sign.ENV_P12_PASSWORD: "p12-secret",
            ios_sign.ENV_KEYCHAIN_PASSWORD: "keychain-secret",
            ios_sign.ENV_TEAM_ID: IOS_TEAM_ID,
            ios_sign.ENV_APP_PROFILE_BASE64: base64.b64encode(plistlib.dumps(app_profile)).decode("ascii"),
            ios_sign.ENV_EXTENSION_PROFILE_BASE64: base64.b64encode(plistlib.dumps(extension_profile)).decode("ascii"),
        }
        commands = []

        def fake_run(command, action):
            commands.append(command)
            if command[:3] == ["security", "cms", "-D"]:
                return Path(command[-1]).read_text(encoding="utf-8")
            if command[:2] == ["security", "create-keychain"]:
                Path(command[-1]).write_text("fake keychain\n", encoding="utf-8")
                return ""
            if command[:2] == ["security", "find-identity"]:
                return f'  1) {IOS_CERTIFICATE_SHA1} "{IOS_IDENTITY_NAME}"\n     1 valid identities found\n'
            return ""

        work = root / "signing"
        assert_raises(
            ios_sign.IOSSigningError, ios_sign.prepare_signing,
            work_dir=work, github_env=root / "empty-env", env={}, home=root / "home",
            platform_name="darwin", run=fake_run,
        )
        metadata = ios_sign.prepare_signing(
            work_dir=work, github_env=root / "github_env", github_output=root / "github_output",
            env=environment, home=root / "home", platform_name="darwin", run=fake_run,
        )
        assert metadata["identity"] == {"sha1": IOS_CERTIFICATE_SHA1, "name": IOS_IDENTITY_NAME}
        assert metadata["provisioningProfiles"]["app"]["uuid"] == IOS_PROFILE_UUIDS["app"]
        assert metadata["provisioningProfiles"]["extension"]["distribution"] == "ad-hoc"
        assert (work / "ios-signing-metadata.json").is_file()
        assert any(
            command[:3] == ["security", "import", str(work / "signing-certificate.p12")]
            and "-k" in command and str(work / "ios-signing.keychain") in command
            for command in commands
        )
        assert any(command[:2] == ["security", "set-key-partition-list"] for command in commands)
        env_text = (root / "github_env").read_text(encoding="utf-8")
        assert f"{ios_sign.ENV_SIGNING_IDENTITY}<<" in env_text and IOS_CERTIFICATE_SHA1 in env_text
        assert str(work / "ios-signing.keychain") in env_text
        assert str(work / "ios-signing-metadata.json") in env_text
        assert environment[ios_sign.ENV_APP_PROFILE_BASE64] not in env_text
        assert "p12-secret" not in env_text and "keychain-secret" not in env_text
        for profile_uuid in IOS_PROFILE_UUIDS.values():
            for relative in (
                "Library/Developer/Xcode/UserData/Provisioning Profiles",
                "Library/MobileDevice/Provisioning Profiles",
            ):
                assert (root / "home" / relative / (profile_uuid + ".mobileprovision")).is_file()
        assert IOS_PROFILE_UUIDS["app"] in (root / "github_output").read_text(encoding="utf-8")
        exc = assert_raises(
            ios_sign.IOSSigningError, ios_sign.prepare_signing,
            work_dir=work, github_env=root / "github_env-2", env=environment, home=root / "home",
            platform_name="darwin", run=fake_run,
        )
        assert "existing" in str(exc)


@test
def ios_apple_signed_packaging_and_release():
    with tempfile.TemporaryDirectory() as temporary:
        root = Path(temporary)
        app, metadata_path, metadata = _fake_signed_ios_app(root)
        out = root / "signed-out"
        with _fake_apple_signing_host():
            ipa = package_ios.package_ios(
                app_dir=app, version=VERSION, output_dir=out, commit=COMMIT,
                signing="apple", team_id=IOS_TEAM_ID, metadata_path=metadata_path,
            )
        assert ipa.name == build_release.ios_applesigned_ipa_name(VERSION)
        sidecar = Path(str(ipa) + ".sha256")
        digest = hashlib.sha256(ipa.read_bytes()).hexdigest()
        assert sidecar.is_file() and archive_utils.verify_sha256_sidecar(ipa) == digest
        evidence_path = out / package_ios.APPLE_EVIDENCE_FILENAME
        evidence = json.loads(evidence_path.read_text(encoding="utf-8"))
        normalized = ios_sign.validate_apple_evidence(evidence, version=VERSION, ipa=ipa.name, ipa_sha256=digest)
        assert normalized["teamId"] == IOS_TEAM_ID and normalized["identity"]["sha1"] == IOS_CERTIFICATE_SHA1
        assert normalized["entitlements"]["app"]["com.apple.security.application-groups"] == [ios_sign.APP_GROUP]
        assert normalized["signatures"]["extension"]["identifier"] == ios_sign.EXTENSION_BUNDLE_ID
        assert normalized["provisioningProfiles"]["app"]["uuid"] == IOS_PROFILE_UUIDS["app"]
        with zipfile.ZipFile(ipa) as archive:
            names = set(archive.namelist())
            prefix = package_ios.IPA_PREFIX
            assert prefix + "embedded.mobileprovision" in names
            assert prefix + "PlugIns/" + package_ios.EXTENSION_BUNDLE_NAME + "/embedded.mobileprovision" in names
            assert all(name.startswith(prefix) for name in names)
        tampered = copy.deepcopy(evidence)
        tampered["ipaSha256"] = "0" * 64
        exc = assert_raises(ios_sign.IOSSigningError, ios_sign.validate_apple_evidence, tampered, version=VERSION, ipa=ipa.name, ipa_sha256=digest)
        assert "ipaSha256" in str(exc)
        tampered = copy.deepcopy(evidence)
        tampered["entitlements"]["extension"][ios_sign.APP_GROUPS_ENTITLEMENT] = []
        assert_raises(ios_sign.IOSSigningError, ios_sign.validate_apple_evidence, tampered, version=VERSION, ipa=ipa.name, ipa_sha256=digest)
        tampered = copy.deepcopy(evidence)
        tampered["signatures"]["app"]["adhoc"] = True
        assert_raises(ios_sign.IOSSigningError, ios_sign.validate_apple_evidence, tampered, version=VERSION, ipa=ipa.name, ipa_sha256=digest)
        tampered = copy.deepcopy(evidence)
        tampered["checks"]["codesignVerified"] = False
        assert_raises(ios_sign.IOSSigningError, ios_sign.validate_apple_evidence, tampered, version=VERSION, ipa=ipa.name, ipa_sha256=digest)
        wrong_uuid = copy.deepcopy(metadata)
        wrong_uuid["provisioningProfiles"]["extension"]["uuid"] = "33333333-3333-4333-8333-333333333333"
        wrong_path = root / "wrong-metadata.json"
        wrong_path.write_text(json.dumps(wrong_uuid), encoding="utf-8")
        with _fake_apple_signing_host():
            exc = assert_raises(
                package_ios.PackagingError, package_ios.package_ios, app_dir=app, version=VERSION,
                output_dir=root / "wrong-out", commit=COMMIT, signing="apple", team_id=IOS_TEAM_ID,
                metadata_path=wrong_path,
            )
        assert "33333333-3333-4333-8333-333333333333" in str(exc)
        assert_raises(package_ios.PackagingError, package_ios.package_ios, app_dir=app, version=VERSION, output_dir=root / "x1", signing="apple", metadata_path=metadata_path)
        assert_raises(package_ios.PackagingError, package_ios.package_ios, app_dir=app, version=VERSION, output_dir=root / "x2", signing="apple", team_id=IOS_TEAM_ID, metadata_path=metadata_path, verify_signature=False)
        assert_raises(package_ios.PackagingError, package_ios.package_ios, app_dir=app, version=VERSION, output_dir=root / "x3", signing="apple", team_id=IOS_TEAM_ID)
        assert_raises(package_ios.PackagingError, package_ios.package_ios, app_dir=app, version=VERSION, output_dir=root / "x4", team_id=IOS_TEAM_ID)

        inputs = _make_fake_release_input(root)
        apple_dir = inputs / build_release.IOS_APPLE_SIGNED_INPUT
        apple_dir.mkdir()
        shutil.copyfile(ipa, apple_dir / ipa.name)
        shutil.copyfile(sidecar, apple_dir / sidecar.name)
        shutil.copyfile(evidence_path, apple_dir / package_ios.APPLE_EVIDENCE_FILENAME)
        assembled = root / "assembled-apple"
        with env_overrides(RELEASE_SIGNING_KEY_PEM=None, RELEASE_SIGNING_KEY_ID=None):
            summary = build_release.build_release(
                version=VERSION, commit=COMMIT, channel="beta", release_input=inputs, output_dir=assembled,
                published_at=PUBLISHED, generated_at=GENERATED, require_ios_apple_signing=True,
            )
        assert summary["ios_signing_modes"] == ["adhoc", "apple"]
        assert summary["ios_applesigned_ipa"] == ipa.name and summary["ios_ipa"] == build_release.ios_ipa_name(VERSION)
        assert summary["artifacts"] == 11 and summary["feed_assets"] == 11
        bundle = json.loads((assembled / build_release.BUNDLE_FILE).read_text(encoding="utf-8"))
        release_schema.validate_release_bundle(bundle)
        assert bundle["iosSigning"]["modes"] == ["adhoc", "apple"]
        assert bundle["iosSigning"]["apple"]["file"] == ipa.name and bundle["iosSigning"]["apple"]["teamId"] == IOS_TEAM_ID
        assert bundle["iosSigning"]["apple"]["evidence"] == "ios-signing.json"
        assert bundle["iosSigning"]["adhoc"]["file"] == build_release.ios_ipa_name(VERSION)
        feed = json.loads((assembled / build_release.FEED_FILE).read_text(encoding="utf-8"))
        assert not any(asset["platform"] == "ios" for asset in bundle["artifacts"] + feed["assets"])
        assert (assembled / ipa.name).read_bytes() == ipa.read_bytes() and (assembled / "ios-signing.json").is_file()
        archive_utils.verify_sha256sums(assembled)
        notes = (assembled / build_release.NOTES_FILE).read_text(encoding="utf-8")
        assert ipa.name in notes and IOS_TEAM_ID in notes and "ios-signing.json" in notes
        assert build_release.ios_ipa_name(VERSION) in notes
        readme = (assembled / "README.txt").read_text(encoding="utf-8")
        assert ipa.name in readme and "ios-signing.json" in readme
        signing_text = (assembled / "SIGNING.txt").read_text(encoding="utf-8")
        assert "Apple Developer-signed IPA (optional):" in signing_text and ipa.name in signing_text
        bad_inputs = root / "bad-apple-input"
        shutil.copytree(inputs, bad_inputs)
        bad_evidence_path = bad_inputs / build_release.IOS_APPLE_SIGNED_INPUT / "ios-signing.json"
        bad_evidence = json.loads(bad_evidence_path.read_text(encoding="utf-8"))
        bad_evidence["ipaSha256"] = "0" * 64
        bad_evidence_path.write_text(json.dumps(bad_evidence), encoding="utf-8")
        with env_overrides(RELEASE_SIGNING_KEY_PEM=None, RELEASE_SIGNING_KEY_ID=None):
            exc = assert_raises(
                build_release.ReleaseError, build_release.build_release,
                version=VERSION, commit=COMMIT, channel="beta", release_input=bad_inputs,
                output_dir=root / "bad-assembled", published_at=PUBLISHED, generated_at=GENERATED,
                require_ios_apple_signing=True,
            )
        assert "ios-signing.json" in str(exc)
        shutil.rmtree(apple_dir)
        with env_overrides(RELEASE_SIGNING_KEY_PEM=None, RELEASE_SIGNING_KEY_ID=None):
            exc = assert_raises(
                build_release.ReleaseError, build_release.build_release,
                version=VERSION, commit=COMMIT, channel="beta", release_input=inputs,
                output_dir=root / "missing-assembled", published_at=PUBLISHED, generated_at=GENERATED,
                require_ios_apple_signing=True,
            )
        assert "release-ios-applesigned" in str(exc)

@test
def android_signing_preconditions_and_env_output():
    with tempfile.TemporaryDirectory() as temporary:
        root = Path(temporary)
        with env_overrides(ANDROID_KEYSTORE_BASE64="AAAA", ANDROID_KEYSTORE_PASSWORD=None, ANDROID_KEY_ALIAS=None, ANDROID_KEY_PASSWORD=None):
            exc = assert_raises(android_sign.AndroidSigningError, android_sign.prepare_signing, root / "sign", root / "env")
            assert "missing" in str(exc)
        exc = assert_raises(
            android_sign.AndroidSigningError, android_sign.collect_apk, workspace=root,
            prepare_dir=root / "absent", output_dir=root / "out", version="1.0.0+meta", commit=COMMIT,
        )
        assert "version" in str(exc)
        env_file = root / "github-env"
        android_sign.append_github_env(env_file, {"TSUBASA_TEST": "line1\nline2", "TSUBASA_OTHER": "a=b"})
        text = env_file.read_text(encoding="utf-8")
        assert "TSUBASA_TEST<<" in text and "TSUBASA_OTHER<<" in text and "\nline1\nline2\n" in text
        assert android_sign._fingerprint("abcdef") == "AB:CD:EF"


@test
def apksigner_certificate_output_old_and_build_tools_37_formats():
    sha_a = "ab" * 32
    sha_b = "cd" * 32
    old = f"Verifies\nNumber of signers: 1\nSigner #1 certificate SHA-256 digest: {sha_a}\n"
    assert android_sign.parse_apksigner_certificate_sha256_digests(old) == [sha_a]
    # build-tools 37.0.0 labels certificates by signing scheme instead of Signer #N.
    new = (
        "Verifies\nVerified using v1 scheme (JAR signing): false\n"
        f"V2 Signer: certificate SHA-256 digest: {sha_a}\n"
        f"V3.0 Signer: certificate SHA-256 digest: {sha_a}\n"
    )
    assert android_sign.parse_apksigner_certificate_sha256_digests(new) == [sha_a]
    multi = (
        f"V2 Signer: certificate SHA-256 digest: {sha_a}\n"
        f"V3.1 Signer #2: certificate SHA-256 digest: {sha_b}\n"
        f"V3.1 Signer #1: certificate SHA-256 digest: {sha_a}\n"
    )
    assert android_sign.parse_apksigner_certificate_sha256_digests(multi) == [sha_a, sha_b]
    # Public-key digests and truncated/invalid certificate lines must not be accepted.
    noise = (
        f"V2 Signer: public key SHA-256 digest: {sha_a}\n"
        "V3.0 Signer: certificate SHA-256 digest: not-a-digest\n"
        f"V3.0 Signer: certificate SHA-256 digest: {sha_a} trailing\n"
    )
    assert android_sign.parse_apksigner_certificate_sha256_digests(noise) == []


@test
def signing_subprocess_preserves_binary_der_and_text_outputs():
    marker = bytes([0x82, 0x00, 0xff, 0x1f])
    code = f"import sys; sys.stdout.buffer.write(bytes({list(marker)!r}))"
    result = android_sign._run([sys.executable, "-c", code], binary=True)
    assert result.stdout == marker
    text = android_sign._run([sys.executable, "-c", "print('keytool-text')"])
    assert text.stdout.strip() == "keytool-text"
    failing = "import sys; sys.stderr.buffer.write(bytes([0x82, 0xff])); raise SystemExit(3)"
    exc = assert_raises(android_sign.AndroidSigningError, android_sign._run, [sys.executable, "-c", failing], binary=True)
    assert "failed with exit code 3" in str(exc)


def _make_fake_release_input(root: Path) -> Path:
    inputs = root / "release-input"
    inputs.mkdir()
    cli_magic = {
        "win-x64": ("TsubasaSharp.Cli.exe", b"MZ" + b"\x00" * 32),
        "win-arm64": ("TsubasaSharp.Cli.exe", b"MZ" + b"\x00" * 32),
        "linux-x64": ("TsubasaSharp.Cli", b"\x7fELF" + b"\x00" * 32),
        "linux-arm64": ("TsubasaSharp.Cli", b"\x7fELF" + b"\x00" * 32),
        "osx-arm64": ("TsubasaSharp.Cli", b"\xcf\xfa\xed\xfe" + b"\x00" * 32),
    }
    with tempfile.TemporaryDirectory() as staging_name:
        staging = Path(staging_name)
        cli_archives: dict[str, Path] = {}
        for rid, (name, magic) in cli_magic.items():
            publish = staging / f"cli-publish-{rid}"
            publish.mkdir()
            (publish / name).write_bytes(magic)
            (publish / ("gvisor-helper.exe" if rid.startswith("win-") else "gvisor-helper")).write_bytes(magic)
            (publish / "native.txt").write_text(rid, encoding="utf-8")
            if rid == package_cli.WINDIVERT_RID:
                _write_windivert_fixture(publish)
            if rid.startswith("win-"):
                _copy_wintun_payload(publish, rid)
            out = inputs / f"release-cli-{rid}"
            extra = {}
            if rid.startswith("win-"):
                extra = {
                    file_name: package_desktop.PACKAGING_DIR / "windows" / "server" / file_name
                    for file_name in ("install-server.ps1", "uninstall-server.ps1", "README.txt")
                }
            elif rid.startswith("linux-"):
                extra = {
                    file_name: package_desktop.PACKAGING_DIR / "linux" / file_name
                    for file_name in ("install.sh", "uninstall.sh", "tsubasa-sharp.service")
                }
            cli_archives[rid] = package_cli.package_cli(
                rid=rid, version=VERSION, publish_dir=publish, output_dir=out, commit=COMMIT, extra_files=extra,
            )
        for rid, name, magic in (
            ("win-x64", "TsubasaSharp.App.Avalonia.exe", b"MZ" + b"\x00" * 32),
            ("win-arm64", "TsubasaSharp.App.Avalonia.exe", b"MZ" + b"\x00" * 32),
            ("linux-x64", "TsubasaSharp.App.Avalonia", b"\x7fELF" + b"\x00" * 32),
            ("linux-arm64", "TsubasaSharp.App.Avalonia", b"\x7fELF" + b"\x00" * 32),
        ):
            publish = staging / f"desktop-publish-{rid}"
            publish.mkdir()
            (publish / name).write_bytes(magic)
            (publish / ("gvisor-helper.exe" if rid.startswith("win-") else "gvisor-helper")).write_bytes(magic)
            (publish / "native.txt").write_text(rid, encoding="utf-8")
            if rid == package_cli.WINDIVERT_RID:
                _write_windivert_fixture(publish)
            if rid.startswith("win-"):
                _copy_wintun_payload(publish, rid)
            (publish / "TsubasaSharp.App.Avalonia.runtimeconfig.json").write_text(
                json.dumps({"runtimeOptions": {"tfm": "net11.0", "includedFrameworks": [{"name": "Microsoft.NETCore.App", "version": "11.0.0"}]}}),
                encoding="utf-8",
            )
            package_desktop.package_desktop(
                rid=rid, version=VERSION, publish_dir=publish, output_dir=inputs / f"release-desktop-{rid}",
                commit=COMMIT, build_number="42", cli_archive=cli_archives.get(rid),
            )
        mac_stage = staging / "mac-client-stage"
        app = mac_stage / "TsubasaSharp.app" / "Contents"
        (app / "MacOS").mkdir(parents=True)
        (app / "Info.plist").write_bytes(package_desktop.make_info_plist(VERSION, "42"))
        (app / "PkgInfo").write_text("APPL????", encoding="utf-8")
        (app / "MacOS" / "TsubasaSharp.App.Avalonia").write_bytes(b"\xcf\xfa\xed\xfe" + b"\x00" * 32)
        (app / "MacOS" / "gvisor-helper").write_bytes(b"\xcf\xfa\xed\xfe" + b"\x00" * 32)
        archive_utils.extract_archive(cli_archives["osx-arm64"], mac_stage / "cli")
        for script_name in ("install.zsh", "uninstall.zsh", "README.txt"):
            shutil.copyfile(package_desktop.PACKAGING_DIR / "macos" / script_name, mac_stage / script_name)
        (mac_stage / "VERSION").write_text(VERSION + "\n", encoding="utf-8", newline="\n")
        (mac_stage / "BUILD-INFO.txt").write_text("kind=desktop\nruntime=CoreCLR self-contained\nrid=osx-arm64\n", encoding="utf-8", newline="\n")
        archive_utils.write_sha256sums(mac_stage)
        mac_out = inputs / "release-desktop-osx-arm64"
        mac_out.mkdir()
        mac_archive = mac_out / build_release.desktop_archive_name(VERSION, "osx-arm64")
        archive_utils.make_tar_gz_from_dir(mac_stage, mac_archive)
        archive_utils.write_sha256_sidecar(mac_archive)
        android = inputs / "release-android"
        android.mkdir()
        android_base = f"tsubasa-sharp-android-{VERSION}-universal"
        apk_name = android_base + ".apk"
        apk_bytes = b"PK\x03\x04fake-apk-payload"
        (android / apk_name).write_bytes(apk_bytes)
        archive_utils.write_sha256_sidecar(android / apk_name)
        der = b"\x30\x82\x01\x00fake-certificate-der"
        cert_sha = hashlib.sha256(der).hexdigest()
        (android / (android_base + ".cert.der")).write_bytes(der)
        (android / (android_base + ".cert.pem")).write_text("fake certificate pem\n", encoding="utf-8")
        (android / "apksigner-verify.txt").write_text(
            "Verifies\n" + f"Signer #1 certificate SHA-256 digest: {cert_sha}\n", encoding="utf-8",
        )
        (android / "signing-info.txt").write_text("Android signing mode: ephemeral-demo\n", encoding="utf-8")
        (android / "android-signing.json").write_text(json.dumps({
            "mode": "ephemeral-demo",
            "apk": apk_name,
            "apkSha256": hashlib.sha256(apk_bytes).hexdigest(),
            "certSha256": cert_sha,
            "certSha256Fingerprint": android_sign._fingerprint(cert_sha),
            "apksignerVerified": True,
        }, indent=2) + "\n", encoding="utf-8")
        ios = inputs / "release-ios"
        ios.mkdir()
        ipa = ios / build_release.ios_ipa_name(VERSION)
        ios_stage = staging / "ios-stage"
        ios_stage.mkdir()
        (ios_stage / "Info.plist").write_bytes(plistlib.dumps({
            "CFBundleIdentifier": "io.github.aloento.tsubasharp",
            "CFBundleDisplayName": "Tsubasa-Sharp",
            "CFBundleExecutable": "TsubasaSharp.App.Avalonia",
            "CFBundleShortVersionString": VERSION,
            "CFBundleVersion": "1",
        }))
        (ios_stage / "TsubasaSharp.App.Avalonia").write_bytes(b"\xcf\xfa\xed\xfe" + b"\x00" * 32)
        _write_fake_ios_extension(ios_stage, VERSION)
        archive_utils.make_zip_from_dir(ios_stage, ipa, prefix="Payload/TsubasaSharp.App.app/")
        archive_utils.write_sha256_sidecar(ipa)
    return inputs


@test
def build_release_ephemeral_bundle_and_installers():
    with tempfile.TemporaryDirectory() as temporary:
        root = Path(temporary)
        inputs = _make_fake_release_input(root)
        out = root / "assembled"
        with env_overrides(RELEASE_SIGNING_KEY_PEM=None, RELEASE_SIGNING_KEY_ID=None):
            summary = build_release.build_release(
                version=VERSION, commit=COMMIT, channel="beta", release_input=inputs, output_dir=out,
                published_at=PUBLISHED, generated_at=GENERATED, workflow="Release", run_id="123", run_attempt="1", ref="refs/tags/v1.2.3-rc.1",
            )
        assert summary["mode"] == "ephemeral-demo" and summary["key_id"] == "ephemeral-demo"
        assert summary["artifacts"] == 11 and summary["feed_assets"] == 11 and summary["android_mode"] == "ephemeral-demo"
        names = {path.name for path in out.iterdir()}
        expected = {
            *[build_release.cli_archive_name(VERSION, rid) for rid in ("win-x64", "win-arm64", "linux-x64", "linux-arm64", "osx-arm64")],
            *[build_release.desktop_archive_name(VERSION, rid) for rid in ("win-x64", "win-arm64", "linux-x64", "linux-arm64", "osx-arm64")],
            build_release.android_apk_name(VERSION),
            f"tsubasa-sharp-android-{VERSION}-universal.cert.pem",
            f"tsubasa-sharp-android-{VERSION}-universal.cert.der",
            build_release.ios_ipa_name(VERSION),
            "apksigner-verify.txt", "android-signing.json", "signing-info.txt",
            "rollout-manifest-linux-x64.json", "update-feed.json", "release-manifest.json", "RELEASE-NOTES.md",
            "release-signing-public.pem", "release-signing-public.pem.sha256", "SIGNING.txt", "README.txt", "SHA256SUMS",
            f"release-tools-{VERSION}.zip", *build_release.INSTALLER_FILES, *build_release.BOOTSTRAP_FILES,
        }
        missing = expected - names
        assert not missing, f"missing bundle files: {sorted(missing)}"
        assert not (out / "tools").exists()
        archive_utils.verify_sha256sums(out)
        with zipfile.ZipFile(out / f"release-tools-{VERSION}.zip") as tools_zip:
            assert {"update_feed.py", "p256.py", "rollout_manifest.py", "release_schema.py"} <= set(tools_zip.namelist())
        for path in out.rglob("*"):
            if path.is_file():
                assert b"PRIVATE KEY-----" not in path.read_bytes(), path
        signing_text = (out / "SIGNING.txt").read_text(encoding="utf-8")
        assert "Release signing mode: ephemeral-demo" in signing_text and "EPHEMERAL DEMO RELEASE KEY" in signing_text
        assert "DEMO ANDROID SIGNING" in signing_text and "iOS IPA" in signing_text and "ad-hoc" in signing_text
        bundle = json.loads((out / "release-manifest.json").read_text(encoding="utf-8"))
        release_schema.validate_release_bundle(bundle)
        assert bundle["version"] == VERSION and bundle["commit"] == COMMIT and bundle["channel"] == "beta"
        assert bundle["source"] == {"workflow": "Release", "runId": "123", "runAttempt": "1", "ref": "refs/tags/v1.2.3-rc.1"}
        assert len(bundle["artifacts"]) == 11 and bundle["signing"]["mode"] == "ephemeral-demo"
        assert bundle["signing"]["keyId"] == "ephemeral-demo"
        public_key = p256.load_public_key((out / "release-signing-public.pem").read_text(encoding="utf-8"))
        assert bundle["signing"]["publicKeySha256"] == p256.spki_sha256(public_key)
        feed = json.loads((out / "update-feed.json").read_text(encoding="utf-8"))
        verified_feed = update_feed.verify_feed(
            feed, public_key, expected_key_id="ephemeral-demo", assets_dir=out,
            required_platforms=("windows", "linux", "macos", "android"),
        )
        assert verified_feed["version"] == VERSION and verified_feed["channel"] == "beta" and len(verified_feed["assets"]) == 11
        android_asset = next(asset for asset in feed["assets"] if asset["platform"] == "android")
        assert android_asset["abis"] == ["arm64-v8a", "x86_64"] and "rid" not in android_asset
        cli_slots = {(asset["platform"], asset["rid"]) for asset in feed["assets"] if asset["kind"] == "cli"}
        assert cli_slots == {("windows", "win-x64"), ("windows", "win-arm64"), ("linux", "linux-x64"), ("linux", "linux-arm64"), ("macos", "osx-arm64")}
        desktop_slots = {(asset["platform"], asset["rid"]) for asset in feed["assets"] if asset["kind"] == "desktop"}
        assert desktop_slots == cli_slots
        rollout = json.loads((out / "rollout-manifest-linux-x64.json").read_text(encoding="utf-8"))
        verified_rollout = rollout_manifest.verify_manifest_document(rollout, public_key, expected_key_id="ephemeral-demo")
        assert verified_rollout["artifact"] == f"tsubasa-sharp-{VERSION}-linux-x64.tar.gz"
        assert verified_rollout["sha256"] == archive_utils.sha256_file(out / verified_rollout["artifact"])
        assert verified_rollout["runtimeIdentifier"] == "linux-x64"
        with zipfile.ZipFile(out / build_release.desktop_archive_name(VERSION, "win-x64")) as client:
            win_names = set(client.namelist())
            assert {"install.ps1", "uninstall.ps1", "README.txt", "VERSION", "SHA256SUMS", "BUILD-INFO.txt", "cli/tsubasa-sharp.exe", "app/TsubasaSharp.App.Avalonia.exe", "app/gvisor-helper.exe", "app/wintun.dll", "app/wintun/LICENSE.txt", "app/wintun/PROVENANCE.txt", "cli/wintun.dll", "cli/wintun/LICENSE.txt", "cli/wintun/PROVENANCE.txt"} <= win_names
            for name in package_cli.WINDIVERT_RUNTIME_FILES:
                assert {"app/" + name, "cli/" + name} <= win_names, name
            assert client.read("VERSION").decode("utf-8").strip() == VERSION
            assert "runtime=CoreCLR self-contained" in client.read("BUILD-INFO.txt").decode("utf-8")
        with zipfile.ZipFile(out / build_release.desktop_archive_name(VERSION, "win-arm64")) as client:
            arm_client_names = set(client.namelist())
            assert {"app/TsubasaSharp.App.Avalonia.exe", "app/gvisor-helper.exe", "app/wintun.dll", "app/wintun/LICENSE.txt", "app/wintun/PROVENANCE.txt", "cli/wintun.dll", "cli/wintun/LICENSE.txt", "cli/wintun/PROVENANCE.txt"} <= arm_client_names
            assert not {name for name in arm_client_names if name.rsplit("/", 1)[-1] in package_cli.WINDIVERT_RUNTIME_FILES}
        with zipfile.ZipFile(out / build_release.cli_archive_name(VERSION, "win-x64")) as server:
            server_names = set(server.namelist())
            assert {"tsubasa-sharp.exe", "install-server.ps1", "uninstall-server.ps1", "README.txt", "wintun.dll", "wintun/LICENSE.txt", "wintun/PROVENANCE.txt"} <= server_names
            assert set(package_cli.WINDIVERT_RUNTIME_FILES) <= server_names
        with zipfile.ZipFile(out / build_release.cli_archive_name(VERSION, "win-arm64")) as server:
            arm_server_names = set(server.namelist())
            assert {"install-server.ps1", "wintun.dll", "wintun/LICENSE.txt", "wintun/PROVENANCE.txt"} <= arm_server_names
            assert not set(package_cli.WINDIVERT_RUNTIME_FILES) & arm_server_names
        with tarfile.open(out / build_release.desktop_archive_name(VERSION, "osx-arm64")) as client_mac:
            mac_names = set(client_mac.getnames())
            assert {"install.zsh", "uninstall.zsh", "README.txt", "VERSION", "SHA256SUMS", "BUILD-INFO.txt", "cli/tsubasa-sharp", "TsubasaSharp.app/Contents/Info.plist", "TsubasaSharp.app/Contents/MacOS/TsubasaSharp.App.Avalonia", "TsubasaSharp.app/Contents/MacOS/gvisor-helper"} <= mac_names
        with tarfile.open(out / build_release.desktop_archive_name(VERSION, "linux-arm64")) as client_linux:
            linux_names = set(client_linux.getnames())
            assert {"install.sh", "uninstall.sh", "README.txt", "VERSION", "BUILD-INFO.txt", "TsubasaSharp.App.Avalonia", "gvisor-helper", "cli/tsubasa-sharp"} <= linux_names
        with zipfile.ZipFile(out / build_release.ios_ipa_name(VERSION)) as ipa:
            ipa_names = ipa.namelist()
            assert "Payload/TsubasaSharp.App.app/Info.plist" in ipa_names
            assert "Payload/TsubasaSharp.App.app/TsubasaSharp.App.Avalonia" in ipa_names
            assert not any(name.startswith("Payload/TsubasaSharp.App.app/Payload/") for name in ipa_names)
        for installer in build_release.INSTALLER_FILES:
            assert (out / installer).stat().st_size > 100
        for bootstrap in build_release.BOOTSTRAP_FILES:
            assert (out / bootstrap).read_bytes() == (build_release.PACKAGING_DIR / "bootstrap" / bootstrap).read_bytes(), bootstrap
        notes = (out / "RELEASE-NOTES.md").read_text(encoding="utf-8")
        assert build_release.ios_ipa_name(VERSION) in notes and "install-server-zh-CN.sh" in notes
        readme = (out / "README.txt").read_text(encoding="utf-8")
        assert "install-server-en.ps1" in readme and build_release.ios_ipa_name(VERSION) in readme
        assert all(name in notes for name in build_release.BOOTSTRAP_FILES) and "TSUBASA_VERSION" in notes and "8443" in notes
        assert all(name in readme for name in build_release.BOOTSTRAP_FILES) and "TSUBASA_VERSION" in readme
        bad_windivert_cli_stage = root / "bad-windivert-cli-stage"
        archive_utils.extract_archive(inputs / "release-cli-win-x64" / build_release.cli_archive_name(VERSION, "win-x64"), bad_windivert_cli_stage)
        (bad_windivert_cli_stage / "WinDivert64.sys").unlink()
        bad_windivert_cli = root / "bad-windivert-cli.zip"
        archive_utils.make_zip_from_dir(bad_windivert_cli_stage, bad_windivert_cli)
        exc = assert_raises(build_release.ReleaseError, build_release._validate_cli_archive, "win-x64", bad_windivert_cli, VERSION)
        assert "WinDivert64.sys" in str(exc), exc
        bad_windivert_client_stage = root / "bad-windivert-client-stage"
        archive_utils.extract_archive(inputs / "release-desktop-win-x64" / build_release.desktop_archive_name(VERSION, "win-x64"), bad_windivert_client_stage)
        (bad_windivert_client_stage / "app" / "WinDivert.dll").unlink()
        bad_windivert_client = root / "bad-windivert-client.zip"
        archive_utils.make_zip_from_dir(bad_windivert_client_stage, bad_windivert_client)
        exc = assert_raises(build_release.ReleaseError, build_release._validate_client_archive, "win-x64", bad_windivert_client, VERSION)
        assert "app/WinDivert.dll" in str(exc), exc
        tampered = root / "tampered"
        shutil.copytree(inputs, tampered)
        bad_client = tampered / "release-desktop-win-x64" / build_release.desktop_archive_name(VERSION, "win-x64")
        bad_client.unlink()
        (bad_client.parent / (bad_client.name + ".sha256")).unlink()
        bad_stage = root / "bad-client-stage"
        archive_utils.extract_archive(inputs / "release-desktop-win-x64" / build_release.desktop_archive_name(VERSION, "win-x64"), bad_stage)
        (bad_stage / "BUILD-INFO.txt").write_text("kind=desktop\nruntime=framework-dependent\nrid=win-x64\n", encoding="utf-8")
        archive_utils.make_zip_from_dir(bad_stage, bad_client)
        archive_utils.write_sha256_sidecar(bad_client)
        exc = assert_raises(build_release.ReleaseError, build_release.build_release, version=VERSION, commit=COMMIT, channel="beta", release_input=tampered, output_dir=root / "bad-release", published_at=PUBLISHED, generated_at=GENERATED)
        assert "self-contained" in str(exc)


@test
def build_release_provided_key_and_env_validation():
    with tempfile.TemporaryDirectory() as temporary:
        root = Path(temporary)
        inputs = _make_fake_release_input(root)
        provided = p256.generate_private_key()
        out = root / "provided"
        with env_overrides(RELEASE_SIGNING_KEY_PEM=provided.to_pem(), RELEASE_SIGNING_KEY_ID="selftest-release-key"):
            summary = build_release.build_release(
                version=VERSION, commit=COMMIT, channel="stable", release_input=inputs, output_dir=out,
                published_at=PUBLISHED, generated_at=GENERATED,
            )
        assert summary["mode"] == "provided-key" and summary["key_id"] == "selftest-release-key"
        assert summary["public_key_sha256"] == p256.spki_sha256(provided.public_key)
        public_key = p256.load_public_key((out / "release-signing-public.pem").read_text(encoding="utf-8"))
        assert p256.spki_sha256(public_key) == p256.spki_sha256(provided.public_key)
        feed = json.loads((out / "update-feed.json").read_text(encoding="utf-8"))
        update_feed.verify_feed(feed, public_key, expected_key_id="selftest-release-key", assets_dir=out, required_platforms=("windows", "linux", "macos", "android"))
        rollout = json.loads((out / "rollout-manifest-linux-x64.json").read_text(encoding="utf-8"))
        assert rollout_manifest.verify_manifest_document(rollout, public_key, expected_key_id="selftest-release-key")["version"] == VERSION
        signing_text = (out / "SIGNING.txt").read_text(encoding="utf-8")
        assert "Release signing mode: provided-key" in signing_text and "EPHEMERAL DEMO RELEASE KEY" not in signing_text
        assert not any(b"-----BEGIN" in path.read_bytes() and b"PRIVATE KEY-----" in path.read_bytes() for path in out.rglob("*") if path.is_file())
        # A key id without a key must fail rather than label an ephemeral key.
        bad_out = root / "bad"
        with env_overrides(RELEASE_SIGNING_KEY_PEM=None, RELEASE_SIGNING_KEY_ID="misleading"):
            exc = assert_raises(build_release.ReleaseError, build_release.build_release, version=VERSION, commit=COMMIT, channel="stable", release_input=inputs, output_dir=bad_out, published_at=PUBLISHED, generated_at=GENERATED)
            assert "RELEASE_SIGNING_KEY_PEM" in str(exc)
        assert not bad_out.exists()
        # A provided key without an explicit id must fail rather than invent one.
        with env_overrides(RELEASE_SIGNING_KEY_PEM=provided.to_pem(), RELEASE_SIGNING_KEY_ID=None):
            exc = assert_raises(build_release.ReleaseError, build_release.build_release, version=VERSION, commit=COMMIT, channel="stable", release_input=inputs, output_dir=bad_out, published_at=PUBLISHED, generated_at=GENERATED)
            assert "RELEASE_SIGNING_KEY_ID" in str(exc)
        assert not bad_out.exists()
        # An invalid provided key must fail rather than silently fall back.
        with env_overrides(RELEASE_SIGNING_KEY_PEM="not a key", RELEASE_SIGNING_KEY_ID="bad-key"):
            assert_raises(build_release.ReleaseError, build_release.build_release, version=VERSION, commit=COMMIT, channel="stable", release_input=inputs, output_dir=bad_out, published_at=PUBLISHED, generated_at=GENERATED)


@test
def windows_server_service_installer_contract():
    packaging = package_desktop.PACKAGING_DIR
    installer_path = packaging / "windows" / "server" / "install-server.ps1"
    uninstaller_path = packaging / "windows" / "server" / "uninstall-server.ps1"
    wrapper_paths = [packaging / "install-server" / name for name in ("install-server-en.ps1", "install-server-zh-CN.ps1")]
    scripts = {path: path.read_bytes() for path in [installer_path, uninstaller_path] + wrapper_paths}
    for path, raw in scripts.items():
        assert b"\r" not in raw, f"{path.name}: installer scripts must use LF line endings"
        decoded = raw.decode("utf-8-sig")
        assert "TODO" not in decoded and "FIXME" not in decoded, path.name
    installer = scripts[installer_path].decode("utf-8")
    uninstaller = scripts[uninstaller_path].decode("utf-8")
    for needle in (
        "[Alias('NoTask')]",
        "[switch]$NoService",
        "$ServiceName = 'TsubasaSharpServer'",
        "-StartupType Automatic",
        "New-Service",
        "Export-ScheduledTask",
        "Unregister-ScheduledTask",
        "Restore-PreviousService -PreviousService $previousService",
        "Register-ScheduledTask -TaskName $TaskName -Xml $legacyTaskXml",
        "restart/5000/restart/15000/restart/60000",
        "'failureflag', $ServiceName, '1'",
        "'reset=', '86400'",
        "sc.exe description",
        "*S-1-5-18:(OI)(CI)F",
        "*S-1-5-32-544:(OI)(CI)F",
        "Set-ServiceFileAcl -Path $ConfigPath",
        "$migrationConfigSource",
        "Wait-TsubasaServiceHealthy",
        "requires an elevated PowerShell prompt",
    ):
        assert needle in installer, "install-server.ps1 is missing " + needle
    binary_line = next(line.strip() for line in installer.splitlines() if line.strip().startswith("$binaryPath = "))
    assert binary_line == """$binaryPath = '"' + $exe + '" serve --windows-service --config "' + $ConfigPath + '" --state-file "' + $stateFile + '"'"""
    admin_gate = installer.index("if (-not $NoService -and -not (Test-IsAdministrator))")
    checksum_verify = installer.index("if (-not $SkipVerify) { Test-BundleChecksums")
    assert admin_gate < checksum_verify, "admin check must run before bundle verification and file changes"
    for forbidden in ("New-NetFirewallRule", "Set-NetFirewallRule", "Remove-NetFirewallRule", "netsh"):
        assert forbidden not in installer, forbidden
    for needle in (
        "$ServiceName = 'TsubasaSharpServer'",
        "sc.exe stop $ServiceName",
        "sc.exe delete $ServiceName",
        "Unregister-ScheduledTask -TaskName $TaskName",
        "Remove-TsubasaService",
        "Remove-LegacyTask",
        "StartsWith('.incoming-')",
        "StartsWith('.backup-')",
        "$isServiceInstallDir = $InstallDir.Equals($serviceInstallDir, [StringComparison]::OrdinalIgnoreCase)",
        "if (($isServiceInstallDir -or $null -ne $existingService) -and -not (Test-IsAdministrator))",
        "$PurgeConfig",
        "Refusing to uninstall: $InstallDir has no Tsubasa-Sharp server marker",
    ):
        assert needle in uninstaller, "uninstall-server.ps1 is missing " + needle
    for path in wrapper_paths:
        wrapper = scripts[path].decode("utf-8-sig")
        for needle in ("[Alias('NoTask')]", "[switch]$NoService", "NoTask = $NoService"):
            assert needle in wrapper, f"{path.name} is missing {needle}"

    powershell = _powershell_prefix()
    if not powershell:
        raise _SkipTest("PowerShell is unavailable")

    def quoted(value):
        return "'" + str(value).replace("'", "''") + "'"

    parse = (
        "$files = @(" + ", ".join(quoted(path) for path in scripts) + "); $failed = $false; "
        "foreach ($f in $files) { $tokens = $null; $parseErrors = $null; "
        "[System.Management.Automation.Language.Parser]::ParseFile($f, [ref]$tokens, [ref]$parseErrors) | Out-Null; "
        "foreach ($parseError in $parseErrors) { Write-Output ('PARSE ' + $f + ': ' + $parseError.Message); $failed = $true } }; "
        "if ($failed) { exit 1 }"
    )
    parsed = _run_command(powershell + ["-Command", parse])
    assert parsed.returncode == 0, parsed.stdout + parsed.stderr


@test
def windows_server_installer_noservice_roundtrip_and_elevation_gate():
    if os.name != "nt":
        return
    powershell = _powershell_prefix()
    if not powershell:
        raise _SkipTest("PowerShell is unavailable")
    probe_command = (
        "$t = Get-ScheduledTask -TaskName 'Tsubasa-Sharp Server' -ErrorAction SilentlyContinue; "
        "$s = Get-Service -Name 'TsubasaSharpServer' -ErrorAction SilentlyContinue; "
        "$admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator); "
        "[ordered]@{ task = ($null -ne $t); service = ($null -ne $s); admin = $admin } | ConvertTo-Json -Compress"
    )

    def probe():
        result = _run_command(powershell + ["-Command", probe_command])
        assert result.returncode == 0, result.stdout + result.stderr
        return json.loads(result.stdout.strip())

    before = probe()
    if before["task"] or before["service"]:
        return
    packaging = package_desktop.PACKAGING_DIR / "windows" / "server"
    with tempfile.TemporaryDirectory() as temporary:
        root = Path(temporary)
        bundle = root / "bundle"
        bundle.mkdir()
        for name in ("install-server.ps1", "uninstall-server.ps1"):
            shutil.copyfile(packaging / name, bundle / name)
        (bundle / "tsubasa-sharp.exe").write_bytes(b"test server payload\n")
        (bundle / "VERSION").write_text("9.9.9\n", encoding="utf-8")
        (bundle / "SHA256SUMS").write_text("", encoding="utf-8")

        def seed(name):
            target = root / name
            target.mkdir()
            config = target / "server.json"
            config.write_text('{"version":1,"password":"keep-me"}\n', encoding="utf-8")
            return target, config

        def run_installer(target, config, *flags):
            return _run_command(powershell + [
                "-File", str(bundle / "install-server.ps1"), "-InstallDir", str(target),
                "-ConfigPath", str(config), "-SkipVerify",
            ] + list(flags))

        def run_uninstaller(target, *flags):
            return _run_command(powershell + [
                "-File", str(target / "uninstall-server.ps1"), "-InstallDir", str(target),
            ] + list(flags))

        if not before["admin"]:
            blocked_target = root / "needs-elevation"
            blocked_config = root / "needs-elevation.json"
            blocked_config.write_text('{"version":1}\n', encoding="utf-8")
            blocked = run_installer(blocked_target, blocked_config)
            assert blocked.returncode != 0, "service installation must not silently succeed without elevation"
            assert "requires an elevated PowerShell prompt" in (blocked.stdout + blocked.stderr), blocked.stdout + blocked.stderr
            assert not blocked_target.exists(), "non-admin service attempt created files"
            assert blocked_config.read_text(encoding="utf-8") == '{"version":1}\n'

        target, config = seed("keep-config")
        original = config.read_text(encoding="utf-8")
        result = run_installer(target, config, "-NoTask", "-Force")
        assert result.returncode == 0, result.stdout + result.stderr
        assert config.read_text(encoding="utf-8") == original
        assert (target / "current" / "tsubasa-sharp.exe").read_bytes() == b"test server payload\n"
        assert (target / "current" / "install-server.ps1").is_file()
        assert (target / ".tsubasa-server-marker").is_file()
        assert (target / "state").is_dir() and not (target / "state" / "status.json").exists()
        assert "Windows service not registered (-NoService)" in result.stdout, result.stdout
        after = probe()
        assert after["task"] is False and after["service"] is False, "NoService registered a service or Scheduled Task"

        (target / ".incoming-leftover").mkdir()
        (target / ".incoming-leftover" / "file").write_text("x", encoding="utf-8")
        (target / ".backup-leftover").mkdir()
        (target / ".backup-leftover" / "file").write_text("x", encoding="utf-8")
        removed = run_uninstaller(target)
        assert removed.returncode == 0, removed.stdout + removed.stderr
        assert config.is_file() and config.read_text(encoding="utf-8") == original
        assert not (target / "current").exists() and not (target / "state").exists()
        for gone in ("install-server.ps1", "uninstall-server.ps1", ".tsubasa-server-marker", ".incoming-leftover", ".backup-leftover"):
            assert not (target / gone).exists(), gone

        reinstalled = run_installer(target, config, "-NoService", "-Force")
        assert reinstalled.returncode == 0, reinstalled.stdout + reinstalled.stderr
        purged = run_uninstaller(target, "-PurgeConfig")
        assert purged.returncode == 0, purged.stdout + purged.stderr
        assert not config.exists()
        assert not target.exists(), "uninstaller did not remove the empty install directory"
        final = probe()
        assert final["task"] is False and final["service"] is False, "NoService changed the host services"


@test
def server_installer_powershell_wrappers_forward_skip_verify():
    packaging = package_desktop.PACKAGING_DIR
    for name in ("install-server-en.ps1", "install-server-zh-CN.ps1"):
        text = (packaging / "install-server" / name).read_text(encoding="utf-8")
        assert "if ($SkipVerify) { $installArgs['SkipVerify'] = $true }" in text, name
        assert text.count("$request.AllowAutoRedirect = $false") >= 2, name
        assert 'Assert-ReleaseUrl $next.AbsoluteUri "$Label redirect"' in text, name
    powershell = _powershell_prefix()
    if not powershell:
        raise _SkipTest("PowerShell is unavailable")
    with tempfile.TemporaryDirectory() as temporary:
        root = Path(temporary)

        for name in ("install-server-en.ps1", "install-server-zh-CN.ps1"):
            case_dir = root / ("ps-" + name)
            case_dir.mkdir()
            archive_name = "tsubasa-sharp-9.9.9-win-x64.zip"
            archive = case_dir / archive_name
            inner = "\n".join([
                "param([string]$InstallDir = '', [int]$Port = 443, [switch]$NoTask, [switch]$NoStart, [string]$Listen = '', [string]$HostName = '', [switch]$SkipVerify)",
                "$value = [ordered]@{ SkipVerify = [bool]$SkipVerify; Port = $Port; NoService = [bool]$NoTask; NoStart = [bool]$NoStart }",
                "if ($env:TSB_TEST_RECORD) { $value | ConvertTo-Json -Compress | Set-Content -LiteralPath $env:TSB_TEST_RECORD -Encoding UTF8 }",
            ])
            with zipfile.ZipFile(archive, "w") as client:
                client.writestr("install-server.ps1", inner)
                client.writestr("VERSION", "9.9.9")
            sums_path = case_dir / "SHA256SUMS"
            sums_path.write_text(archive_utils.sha256_file(archive) + "  " + archive_name + "\n", encoding="utf-8")
            record = case_dir / "record.json"
            env = os.environ.copy()
            env["TSB_TEST_RECORD"] = str(record)
            base = powershell + [
                "-File", str(packaging / "install-server" / name),
                "-ArchivePath", str(archive), "-Rid", "win-x64",
                "-InstallDir", str(case_dir / "installed"), "-NoTask", "-NoStart",
            ]
            good = _run_command(base, env=env)
            assert good.returncode == 0, f"{name}: {good.stdout}\n{good.stderr}"
            seen = json.loads(record.read_text(encoding="utf-8-sig"))
            assert seen == {"SkipVerify": False, "Port": 443, "NoService": True, "NoStart": True}, (name, seen)
            sums_path.unlink()
            record.unlink()
            bad = _run_command(base, env=env)
            assert bad.returncode != 0, f"{name}: missing SHA256SUMS must fail by default"
            assert not record.exists(), f"{name}: inner installer ran without verification"
            skipped = _run_command(base + ["-SkipVerify"], env=env)
            assert skipped.returncode == 0, f"{name}: {skipped.stdout}\n{skipped.stderr}"
            seen = json.loads(record.read_text(encoding="utf-8-sig"))
            assert seen["SkipVerify"] is True and seen["NoService"] is True and seen["NoStart"] is True, (name, seen)
            service_only = [argument for argument in base if argument not in ("-NoTask", "-NoStart")] + ["-NoService", "-SkipVerify"]
            explicit = _run_command(service_only, env=env)
            assert explicit.returncode == 0, f"{name}: {explicit.stdout}\n{explicit.stderr}"
            seen = json.loads(record.read_text(encoding="utf-8-sig"))
            assert seen == {"SkipVerify": True, "Port": 443, "NoService": True, "NoStart": False}, (name, seen)
            record.unlink()
            wrong_archive = case_dir / "tsubasa-sharp-8.8.8-win-x64.zip"
            with zipfile.ZipFile(wrong_archive, "w") as client:
                client.writestr("install-server.ps1", inner)
                client.writestr("VERSION", "1.2.3")
            wrong = _run_command(powershell + [
                "-File", str(packaging / "install-server" / name),
                "-ArchivePath", str(wrong_archive), "-Rid", "win-x64",
                "-InstallDir", str(case_dir / "wrong-installed"), "-NoTask", "-NoStart", "-SkipVerify",
            ], env=env)
            assert wrong.returncode != 0, f"{name}: mismatched VERSION was accepted: {wrong.stdout}"
            assert not record.exists(), f"{name}: inner installer ran with mismatched VERSION"
            combined = wrong.stdout + wrong.stderr
            assert "1.2.3" in combined and "8.8.8" in combined, (name, combined)


@test
def server_installer_posix_wrappers_forward_skip_verify_and_refuse_existing_rollout():
    packaging = package_desktop.PACKAGING_DIR
    for name in ("install-server-en.sh", "install-server-zh-CN.sh"):
        text = (packaging / "install-server" / name).read_text(encoding="utf-8")
        assert 'if [ "$SKIP_VERIFY" -eq 1 ]; then' in text, name
        assert "bash ./install.sh --skip-verify" in text, name
        assert "&& $SUDO bash ./install.sh )" in text, name
        assert 'if $SUDO test -e "$ROLLOUT_STATE"; then' in text, name
        assert "upgrade --manifest" in text, name
        assert "ROLLOUT_STATE=/var/lib/tsubasa-sharp/rollout/state.json" in text, name
        assert "TSB_TEST_ROLLOUT_STATE" not in text, name
    if os.name != "posix":
        raise _SkipTest("requires a POSIX host with bash")
    bash = shutil.which("bash")
    if not bash:
        raise _SkipTest("POSIX bash is unavailable")
    with tempfile.TemporaryDirectory() as temporary:
        root = Path(temporary)

        bash = shutil.which("bash")
        if bash:
            for name in ("install-server-en.sh", "install-server-zh-CN.sh"):
                case_dir = root / ("sh-" + name)
                fake_bin = case_dir / "fakebin"
                fake_bin.mkdir(parents=True)
                for stub, body in (
                    ("uname", "#!/bin/sh\nif [ \"$1\" = \"-s\" ]; then echo Linux; else echo x86_64; fi\n"),
                    ("sudo", "#!/bin/sh\nexec \"$@\"\n"),
                ):
                    path = fake_bin / stub
                    path.write_text(body, encoding="utf-8")
                    path.chmod(0o755)
                archive_name = "tsubasa-sharp-9.9.9-linux-x64.tar.gz"
                archive = case_dir / archive_name
                fake_install = case_dir / "fake-install.sh"
                fake_install.write_text("#!/bin/sh\nprintf '%s' \"$*\" > \"$TSB_TEST_RECORD\"\n", encoding="utf-8")
                version_file = case_dir / "VERSION"
                version_file.write_text("9.9.9\n", encoding="utf-8")
                with tarfile.open(archive, "w:gz") as server:
                    server.add(fake_install, arcname="install.sh")
                    server.add(version_file, arcname="VERSION")
                sums_path = case_dir / "SHA256SUMS"
                sums_path.write_text(archive_utils.sha256_file(archive) + "  " + archive_name + "\n", encoding="utf-8")
                record = case_dir / "record.txt"
                env = os.environ.copy()
                env["PATH"] = str(fake_bin) + os.pathsep + env.get("PATH", "")
                env["TSB_TEST_RECORD"] = str(record)
                rollout_state = case_dir / "rollout-state.json"
                # Production always checks the real ledger path. Tests patch only their own
                # private copy so the environment cannot redirect a real installation guard.
                wrapper_copy = case_dir / ("under-test-" + name)
                wrapper_copy.write_text(
                    (packaging / "install-server" / name).read_text(encoding="utf-8").replace(
                        "ROLLOUT_STATE=/var/lib/tsubasa-sharp/rollout/state.json",
                        "ROLLOUT_STATE=" + shlex.quote(str(rollout_state).replace("\\", "/")),
                    ),
                    encoding="utf-8",
                )
                base = [
                    bash, str(wrapper_copy),
                    "--version", "9.9.9", "--rid", "linux-x64", "--archive", str(archive), "--no-service",
                ]
                good = _run_command(base, env=env)
                assert good.returncode == 0, f"{name}: {good.stdout}\n{good.stderr}"
                assert record.read_text(encoding="utf-8") == "", name
                sums_path.unlink()
                record.unlink()
                bad = _run_command(base, env=env)
                assert bad.returncode != 0, f"{name}: missing SHA256SUMS must fail by default"
                assert not record.exists(), f"{name}: inner installer ran without verification"
                skipped = _run_command(base + ["--skip-verify"], env=env)
                assert skipped.returncode == 0, f"{name}: {skipped.stdout}\n{skipped.stderr}"
                assert record.read_text(encoding="utf-8") == "--skip-verify", name
                # A second one-click install must not report success while the recorded release stays active.
                record.unlink()
                rollout_state.write_text("{}\n", encoding="utf-8")
                existing = _run_command(base + ["--skip-verify"], env=env)
                assert existing.returncode != 0, f"{name}: existing rollout ledger was not rejected: {existing.stdout}"
                assert not record.exists(), f"{name}: inner installer ran despite an existing rollout ledger"
                assert "upgrade" in existing.stderr and "rollout" in existing.stderr, (name, existing.stderr)
                rollout_state.unlink()

                mismatched = case_dir / "mismatched"
                mismatched.mkdir()
                wrong_archive = mismatched / "tsubasa-sharp-8.8.8-linux-x64.tar.gz"
                wrong_version = mismatched / "VERSION"
                wrong_version.write_text("1.2.3\n", encoding="utf-8")
                with tarfile.open(wrong_archive, "w:gz") as server:
                    server.add(fake_install, arcname="install.sh")
                    server.add(wrong_version, arcname="VERSION")
                wrong = _run_command([
                    bash, str(wrapper_copy), "--version", "8.8.8", "--rid", "linux-x64",
                    "--archive", str(wrong_archive), "--no-service", "--skip-verify",
                ], env=env)
                assert wrong.returncode != 0, f"{name}: mismatched VERSION was accepted: {wrong.stdout}"
                assert not record.exists(), f"{name}: inner installer ran with mismatched VERSION"
                combined = wrong.stdout + wrong.stderr
                assert "1.2.3" in combined and "8.8.8" in combined, (name, combined)

                # An explicit --version pins the target even when a supplied archive has a noncanonical name.
                custom_archive = case_dir / "custom-server.tar.gz"
                shutil.copyfile(archive, custom_archive)
                custom = _run_command([
                    bash, str(wrapper_copy), "--version", "9.9.9", "--rid", "linux-x64",
                    "--archive", str(custom_archive), "--no-service", "--skip-verify",
                ], env=env)
                assert custom.returncode == 0, f"{name}: explicit version was not honored: {custom.stdout}\n{custom.stderr}"
                assert record.read_text(encoding="utf-8") == "--skip-verify", name



@test
def release_installer_layout_and_payload_static_checks():
    packaging = package_desktop.PACKAGING_DIR
    shell_downloads = (
        packaging / "bootstrap" / "install.sh",
        packaging / "bootstrap" / "install.zsh",
        packaging / "bootstrap" / "install-server.zsh",
        packaging / "install-server" / "install-server-en.sh",
        packaging / "install-server" / "install-server-zh-CN.sh",
    )
    for script_path in shell_downloads:
        text = script_path.read_text(encoding="utf-8")
        assert "curl_fetch() {" in text, script_path.name
        assert "curl --proto '=https' --proto-redir '=https'" in text, script_path.name
        assert 'curl_fetch "$LATEST_URL"' in text, script_path.name
        assert "Invoke-WebRequest" not in text, script_path.name
        assert "=$(curl -fsS" not in text and "\ncurl -fsS" not in text, script_path.name
    for ps_name in ("bootstrap/install.ps1", "install-server/install-server-en.ps1", "install-server/install-server-zh-CN.ps1"):
        ps_text = (packaging / ps_name).read_text(encoding="utf-8")
        assert ps_text.count("$request.AllowAutoRedirect = $false") >= 2, ps_name
        assert 'Assert-ReleaseUrl $next.AbsoluteUri "$Label redirect"' in ps_text, ps_name
        assert "$request.GetResponse()" in ps_text, ps_name
    chinese_ps = packaging / "install-server" / "install-server-zh-CN.ps1"
    assert chinese_ps.read_bytes().startswith(b"\xef\xbb\xbf"), f"{chinese_ps.name}: Windows PowerShell 5.1 requires the UTF-8 BOM"
    mac_server = (packaging / "bootstrap" / "install-server.zsh").read_text(encoding="utf-8")
    assert mac_server.count("mv -f -h --") == 3, mac_server.count("mv -f -h --")
    assert "mv -f --" not in mac_server
    locator = (REPO_ROOT / "src" / "TsubasaSharp.App.Avalonia" / "BundledCliLocator.cs").read_text(encoding="utf-8")
    assert "TryFind(string? baseDirectory, bool isWindows, bool isMacOS, string? homeDirectory)" in locator
    assert "if (isMacOS && !string.IsNullOrWhiteSpace(homeDirectory))" in locator
    assert 'Path.Combine(homeDirectory, ".local", "share", "tsubasa-sharp", executable)' in locator
    mac = (packaging / "macos" / "install.zsh").read_text(encoding="utf-8")
    assert 'prefix="${HOME}/.local"' in mac
    assert 'share_dir="$prefix/share/tsubasa-sharp"' in mac
    assert mac.count("TSUBASA_CLI_PATH") >= 2
    assert "the app only auto-detects the CLI at the default prefix" in mac

    linux_install = (packaging / "linux" / "install.sh").read_text(encoding="utf-8")
    assert "HELPER_NAME=gvisor-helper" in linux_install
    assert 'verify_file "$HELPER_NAME" "$SRC_HELPER"' in linux_install
    assert 'install_atomic 0755 "$SRC_HELPER" "$PAYLOAD_DIR/$HELPER_NAME"' in linux_install
    linux_uninstall = (packaging / "linux" / "uninstall.sh").read_text(encoding="utf-8")
    assert 'for owned_name in "$BINARY_NAME" "$HELPER_NAME" VERSION; do' in linux_uninstall
    windows_uninstall = (packaging / "windows" / "uninstall.ps1").read_text(encoding="utf-8")
    assert "Remove-Item -LiteralPath $target -Recurse -Force" not in windows_uninstall
    assert "other files were left untouched" in windows_uninstall


@test
def linux_desktop_installer_roundtrip_manifest_and_quoting():
    packaging = package_desktop.PACKAGING_DIR
    bash = shutil.which("bash")
    if os.name != "posix" or not bash or not shutil.which("sha256sum"):
        raise _SkipTest("requires a POSIX host with bash and sha256sum")
    with tempfile.TemporaryDirectory() as temporary:
        root = Path(temporary)
        evil = 'bundle with spaces "' + chr(96) + '$\\' + ' 100%'
        bundle = root / evil
        bundle.mkdir()
        (bundle / "VERSION").write_text(VERSION + "\n", encoding="utf-8")
        (bundle / "Assets").mkdir()
        (bundle / "Assets" / "logo.png").write_bytes(b"PNG")
        (bundle / "runtimes" / "linux-x64" / "native").mkdir(parents=True)
        (bundle / "runtimes" / "linux-x64" / "native" / "runtime.so").write_bytes(b"native")
        (bundle / ".hidden-file").write_text("hidden\n", encoding="utf-8")
        app = bundle / "TsubasaSharp.App.Avalonia"
        app.write_text("#!/bin/sh\necho desktop-app-ok\n", encoding="utf-8")
        app.chmod(0o755)
        for dest_name, source_name in (("install.sh", "install-desktop.sh"), ("uninstall.sh", "uninstall-desktop.sh")):
            target = bundle / dest_name
            shutil.copyfile(packaging / "linux" / source_name, target)
            target.chmod(0o755)
        archive_utils.write_sha256sums(bundle)

        prefix = root / "prefix with spaces"
        bin_dir = root / "bin with spaces"
        env = os.environ.copy()
        env["HOME"] = str(root / "home")
        env["XDG_DATA_HOME"] = str(root / "data")
        result = _run_command([bash, str(bundle / "install.sh"), "--prefix", str(prefix), "--bin-dir", str(bin_dir)], env=env)
        assert result.returncode == 0, f"{result.stdout}\n{result.stderr}"
        dest = prefix / "client" / VERSION
        verified = archive_utils.verify_sha256sums(dest)
        assert {"Assets/logo.png", "runtimes/linux-x64/native/runtime.so", ".hidden-file", "install.sh", "uninstall.sh"} <= set(verified)
        assert (dest / "Assets" / "logo.png").is_file() and (dest / "runtimes" / "linux-x64" / "native" / "runtime.so").is_file()
        assert (dest / ".hidden-file").read_text(encoding="utf-8") == "hidden\n"
        assert (prefix / "client" / "current").resolve() == dest.resolve()
        wrapper = bin_dir / "tsubasa-sharp-client"
        launched = _run_command([bash, str(wrapper)], env=env)
        assert launched.returncode == 0 and "desktop-app-ok" in launched.stdout, launched

        # Reinstalling the same version must produce exactly the new payload, not
        # merge over a directory that still contains files from an earlier install.
        stale = dest / "runtimes" / "linux-x64" / "native" / "removed-in-this-release.so"
        stale.write_bytes(b"stale")
        reinstalled = _run_command([bash, str(bundle / "install.sh"), "--prefix", str(prefix), "--bin-dir", str(bin_dir)], env=env)
        assert reinstalled.returncode == 0, f"{reinstalled.stdout}\n{reinstalled.stderr}"
        assert not stale.exists(), "same-version reinstall preserved a removed payload file"
        assert (dest / "runtimes" / "linux-x64" / "native" / "runtime.so").read_bytes() == b"native"
        assert (prefix / "client" / "current").resolve() == dest.resolve()
        assert (dest / "install.sh").is_file() and ((dest / "TsubasaSharp.App.Avalonia").stat().st_mode & 0o111) != 0
        relaunched = _run_command([bash, str(wrapper)], env=env)
        assert relaunched.returncode == 0 and "desktop-app-ok" in relaunched.stdout, relaunched
        assert not list((prefix / "client").glob(".install-*")) and not list((prefix / "client").glob(".previous-*"))

        sentinel = dest / "old-payload-sentinel.txt"
        sentinel.write_text("old\n", encoding="utf-8")

        # A failure between moving the old payload aside and publishing the new
        # payload must still restore the old tree and leave no backup behind.
        real_mv = shutil.which("mv")
        assert real_mv
        failing_mv_dir = root / "failing-mv"
        failing_mv_dir.mkdir()
        failing_mv = failing_mv_dir / "mv"
        failing_mv.write_text("#!/bin/sh\ncase \"$2\" in */.install-*) exit 77 ;; esac\nexec " + real_mv + " \"$@\"\n", encoding="utf-8")
        failing_mv.chmod(0o755)
        swap_env = env.copy()
        swap_env["PATH"] = str(failing_mv_dir) + os.pathsep + env.get("PATH", "")
        swap_failed = _run_command([bash, str(bundle / "install.sh"), "--prefix", str(prefix), "--bin-dir", str(bin_dir)], env=swap_env)
        assert swap_failed.returncode != 0, "publishing the staged payload was expected to fail"
        assert sentinel.read_text(encoding="utf-8") == "old\n", "pre-swap failure lost the previous payload"
        recovered_swap = _run_command([bash, str(wrapper)], env=env)
        assert recovered_swap.returncode == 0 and "desktop-app-ok" in recovered_swap.stdout, recovered_swap
        assert not list((prefix / "client").glob(".install-*")) and not list((prefix / "client").glob(".previous-*"))

        # If a step after the payload swap fails, the previous installed tree and current
        # link must be restored and no staging/backup directories left behind.
        blocked_data = root / "blocked-xdg"
        blocked_data.mkdir()
        (blocked_data / "applications").write_text("not a directory\n", encoding="utf-8")
        failed_env = env.copy()
        failed_env["XDG_DATA_HOME"] = str(blocked_data)
        failed = _run_command([bash, str(bundle / "install.sh"), "--prefix", str(prefix), "--bin-dir", str(bin_dir)], env=failed_env)
        assert failed.returncode != 0, "desktop-entry creation was expected to fail"
        assert sentinel.read_text(encoding="utf-8") == "old\n", "failed install did not restore the previous payload"
        assert (prefix / "client" / "current").resolve() == dest.resolve()
        recovered = _run_command([bash, str(wrapper)], env=env)
        assert recovered.returncode == 0 and "desktop-app-ok" in recovered.stdout, recovered
        assert not list((prefix / "client").glob(".install-*")) and not list((prefix / "client").glob(".previous-*"))

        # Rollback restores an existing link that pointed at a different version directory.
        current = prefix / "client" / "current"
        previous_dir = prefix / "client" / "0.0.0-previous"
        previous_dir.mkdir()
        (previous_dir / "previous.txt").write_text("previous\n", encoding="utf-8")
        current.unlink()
        current.symlink_to(previous_dir.name)
        different_failed = _run_command([bash, str(bundle / "install.sh"), "--prefix", str(prefix), "--bin-dir", str(bin_dir)], env=failed_env)
        assert different_failed.returncode != 0
        assert current.is_symlink() and os.readlink(current) == previous_dir.name, "rollback did not restore the prior current target"
        assert (previous_dir / "previous.txt").read_text(encoding="utf-8") == "previous\n"
        assert sentinel.read_text(encoding="utf-8") == "old\n"
        current.unlink()
        current.symlink_to(VERSION)
        shutil.rmtree(previous_dir)

        # A failed fresh install removes the new payload, scripts and launcher too.
        fresh_prefix = root / "fresh-prefix"
        fresh_bin = root / "fresh-bin"
        fresh_failed = _run_command([bash, str(bundle / "install.sh"), "--prefix", str(fresh_prefix), "--bin-dir", str(fresh_bin)], env=failed_env)
        assert fresh_failed.returncode != 0
        assert not (fresh_prefix / "client" / VERSION).exists()
        assert not (fresh_prefix / "client" / "current").is_symlink()
        assert not (fresh_prefix / "client" / "install.sh").exists()
        assert not (fresh_prefix / "client" / "uninstall.sh").exists()
        assert not (fresh_bin / "tsubasa-sharp-client").exists()
        assert not list((fresh_prefix / "client").glob(".install-*")) and not list((fresh_prefix / "client").glob(".previous-*"))

        desktop = root / "data" / "applications" / "tsubasa-sharp.desktop"
        entries = {}
        for line in desktop.read_text(encoding="utf-8").splitlines():
            if "=" in line and not line.startswith("["):
                key, value = line.split("=", 1)
                entries[key] = value
        assert entries.get("Exec"), entries
        assert _desktop_exec_arguments(entries["Exec"]) == [str(wrapper)], entries["Exec"]
        assert "Icon" in entries, entries
        icon = Path(_desktop_string_unescape(entries["Icon"]))
        assert icon.is_file() and icon.resolve() == (dest / "Assets" / "logo.png").resolve(), entries["Icon"]

        uninstall_line = next(line for line in result.stdout.splitlines() if "Uninstall:" in line)
        uninstall_command = uninstall_line.split("Uninstall:", 1)[1].strip()
        assert "--prefix" in uninstall_command and "--bin-dir" in uninstall_command, uninstall_command
        uninstalled = _run_command([bash, "-c", uninstall_command], env=env)
        assert uninstalled.returncode == 0, f"{uninstalled.stdout}\n{uninstalled.stderr}"
        assert not dest.exists() and not wrapper.exists() and not desktop.exists()

        no_icon = root / "bundle without icon"
        shutil.copytree(bundle, no_icon)
        shutil.rmtree(no_icon / "Assets")
        archive_utils.write_sha256sums(no_icon)
        second = _run_command([
            bash, str(no_icon / "install.sh"),
            "--prefix", str(root / "prefix two"), "--bin-dir", str(root / "bin two"),
        ], env=env)
        assert second.returncode == 0, f"{second.stdout}\n{second.stderr}"
        entries = {}
        for line in desktop.read_text(encoding="utf-8").splitlines():
            if "=" in line and not line.startswith("["):
                key, value = line.split("=", 1)
                entries[key] = value
        assert "Icon" not in entries, entries

        # Linux server tarball: the gVisor helper next to the CLI is verified and installed,
        # remains reachable through current, and is removed again by the installed uninstaller.
        server_bundle = root / "server bundle"
        server_bundle.mkdir()
        (server_bundle / "VERSION").write_text(VERSION + "\n", encoding="utf-8")
        server_binary = server_bundle / "tsubasa-sharp"
        server_binary.write_text("#!/bin/sh\necho server-cli\n", encoding="utf-8")
        server_binary.chmod(0o755)
        helper = server_bundle / "gvisor-helper"
        helper.write_text("#!/bin/sh\necho gvisor-helper\n", encoding="utf-8")
        helper.chmod(0o755)
        for name in ("install.sh", "uninstall.sh", "tsubasa-sharp.service"):
            shutil.copyfile(packaging / "linux" / name, server_bundle / name)
        (server_bundle / "install.sh").chmod(0o755)
        (server_bundle / "uninstall.sh").chmod(0o755)
        archive_utils.write_sha256sums(server_bundle)
        server_root = root / "server root with spaces"
        server_env = os.environ.copy()
        server_env["TSUBASA_VERSION"] = ""
        server_env["VERSION"] = ""
        server_install = _run_command([
            bash, str(server_bundle / "install.sh"), "--root", str(server_root),
        ], env=server_env)
        assert server_install.returncode == 0, f"{server_install.stdout}\n{server_install.stderr}"
        server_lib = server_root / "usr" / "local" / "lib" / "tsubasa-sharp"
        server_payload = server_lib / "releases" / VERSION
        assert (server_payload / "tsubasa-sharp").is_file()
        installed_helper = server_payload / "gvisor-helper"
        assert installed_helper.read_bytes() == helper.read_bytes()
        assert (installed_helper.stat().st_mode & 0o111) != 0
        assert (server_lib / "current" / "gvisor-helper").resolve() == installed_helper.resolve()
        assert "SHA-256 verified: gvisor-helper" in server_install.stdout

        missing_helper_bundle = root / "server bundle missing helper"
        shutil.copytree(server_bundle, missing_helper_bundle)
        (missing_helper_bundle / "gvisor-helper").unlink()
        archive_utils.write_sha256sums(missing_helper_bundle)
        missing_root = root / "server root missing helper"
        missing_install = _run_command([
            bash, str(missing_helper_bundle / "install.sh"), "--root", str(missing_root),
        ], env=server_env)
        assert missing_install.returncode != 0 and "gvisor-helper" in missing_install.stderr, (missing_install.stdout, missing_install.stderr)
        assert not (missing_root / "usr" / "local" / "lib" / "tsubasa-sharp" / "releases" / VERSION / "tsubasa-sharp").exists()

        server_uninstall = _run_command([
            bash, str(server_lib / "uninstall.sh"), "--root", str(server_root),
        ], env=server_env)
        assert server_uninstall.returncode == 0, f"{server_uninstall.stdout}\n{server_uninstall.stderr}"
        assert not server_payload.exists()
        assert not (server_lib / "current").exists()


@test
def windows_installer_copies_build_info_and_manifest():
    packaging = package_desktop.PACKAGING_DIR
    install_src = (packaging / "windows" / "install.ps1").read_text(encoding="utf-8")
    uninstall_src = (packaging / "windows" / "uninstall.ps1").read_text(encoding="utf-8")
    for text in (install_src, uninstall_src):
        assert "'BUILD-INFO.txt', 'SHA256SUMS'" in text
    assert "foreach ($fileName in @('install.ps1', 'uninstall.ps1', 'VERSION', 'README.txt', 'BUILD-INFO.txt', 'SHA256SUMS'))" in install_src

    powershell = _powershell_prefix()
    if not powershell:
        raise _SkipTest("PowerShell is unavailable")
    with tempfile.TemporaryDirectory() as temporary:
        root = Path(temporary)
        bundle = root / "bundle with spaces"
        (bundle / "app").mkdir(parents=True)
        (bundle / "cli").mkdir()
        (bundle / "app" / "TsubasaSharp.App.Avalonia.exe").write_bytes(b"MZ" + b"\x00" * 32)
        (bundle / "cli" / "tsubasa-sharp.exe").write_bytes(b"MZ" + b"\x00" * 32)
        for directory in ("app", "cli"):
            wintun_dir = bundle / directory / "wintun"
            wintun_dir.mkdir()
            (bundle / directory / "wintun.dll").write_bytes(b"MZ" + b"\x00" * 32)
            (wintun_dir / "LICENSE.txt").write_text("wintun license\n", encoding="utf-8")
            (wintun_dir / "PROVENANCE.txt").write_text("wintun provenance\n", encoding="utf-8")
        (bundle / "README.txt").write_text("readme\n", encoding="utf-8")
        (bundle / "VERSION").write_text(VERSION + "\n", encoding="utf-8")
        build_info = "kind=desktop\nruntime=CoreCLR self-contained\nrid=win-x64\n"
        (bundle / "BUILD-INFO.txt").write_text(build_info, encoding="utf-8")
        shutil.copyfile(packaging / "windows" / "install.ps1", bundle / "install.ps1")
        shutil.copyfile(packaging / "windows" / "uninstall.ps1", bundle / "uninstall.ps1")
        archive_utils.write_sha256sums(bundle)
        target = root / "target with spaces"
        result = _run_command(powershell + [
            "-File", str(bundle / "install.ps1"), "-InstallDir", str(target),
            "-NoPath", "-NoShortcuts", "-NoRegistry",
        ])
        assert result.returncode == 0, f"{result.stdout}\n{result.stderr}"
        assert (target / "BUILD-INFO.txt").read_text(encoding="utf-8") == build_info
        verified = archive_utils.verify_sha256sums(target)
        assert "BUILD-INFO.txt" in verified
        assert "install.ps1" in verified
        for relative in verified:
            assert (target / relative).is_file(), relative
        for directory in ("app", "cli"):
            for relative in ("wintun.dll", "wintun/LICENSE.txt", "wintun/PROVENANCE.txt"):
                assert (target / directory / relative).is_file(), (directory, relative)

        forced_target = root / "force target"
        forced_target.mkdir()
        (forced_target / "keep.txt").write_text("keep\n", encoding="utf-8")
        (forced_target / "notes.txt").write_text("notes\n", encoding="utf-8")
        (forced_target / "BUILD-INFO.txt").write_text("stale\n", encoding="utf-8")
        forced = _run_command(powershell + [
            "-File", str(bundle / "install.ps1"), "-InstallDir", str(forced_target),
            "-NoPath", "-NoShortcuts", "-NoRegistry", "-Force", "-SkipVerify",
        ])
        assert forced.returncode == 0, f"{forced.stdout}\n{forced.stderr}"
        assert (forced_target / "keep.txt").is_file()
        assert (forced_target / "BUILD-INFO.txt").read_text(encoding="utf-8") == build_info

        # A marked install in a shared directory must also preserve unrelated user files when
        # uninstalled without -Force; only the installer-owned entries are removed.
        notes_uninstall = _run_command(powershell + [
            "-File", str(forced_target / "uninstall.ps1"), "-InstallDir", str(forced_target),
            "-NoPath", "-NoShortcuts", "-NoRegistry",
        ])
        assert notes_uninstall.returncode == 0, f"{notes_uninstall.stdout}\n{notes_uninstall.stderr}"
        for removed in ("BUILD-INFO.txt", "SHA256SUMS", "install.ps1", "uninstall.ps1", "VERSION", "README.txt", "cli", "app", ".tsubasa-install-marker"):
            assert not (forced_target / removed).exists(), removed
        assert (forced_target / "notes.txt").read_text(encoding="utf-8") == "notes\n"
        assert (forced_target / "keep.txt").read_text(encoding="utf-8") == "keep\n"
        shutil.rmtree(forced_target)

        (target / ".tsubasa-install-marker").unlink()
        (target / "keep.txt").write_text("keep\n", encoding="utf-8")
        uninstall = _run_command(powershell + [
            "-File", str(target / "uninstall.ps1"), "-InstallDir", str(target), "-Force",
            "-NoPath", "-NoShortcuts", "-NoRegistry",
        ])
        assert uninstall.returncode == 0, f"{uninstall.stdout}\n{uninstall.stderr}"
        assert not (target / "BUILD-INFO.txt").exists()
        assert not (target / "install.ps1").exists()
        assert not (target / "README.txt").exists()
        assert (target / "keep.txt").is_file()


@test
def macos_installer_validates_stages_and_rolls_back():
    packaging = package_desktop.PACKAGING_DIR
    installer = packaging / "macos" / "install.zsh"
    source = installer.read_text(encoding="utf-8")
    index_validate = source.index('source_id="$(/usr/libexec/PlistBuddy')
    index_stage_app = source.index('ditto "$app_src" "$stage_app"')
    index_swap_cli = source.index("# Swap the CLI into place")
    index_swap_app = source.index("# Swap the verified app bundle into place")
    assert index_validate < index_stage_app < index_swap_cli < index_swap_app
    assert "trap rollback EXIT" in source and "trap - EXIT" in source
    assert 'mv "$backup_cli" "$share_dir"' in source
    assert 'mv "$backup_app" "$app_dest"' in source

    runner = shutil.which("zsh")
    if not runner and sys.platform == "linux":
        runner = shutil.which("bash")
    if not runner:
        raise _SkipTest("requires zsh or a Linux bash fallback")
    with tempfile.TemporaryDirectory() as temporary:
        root = Path(temporary)
        tools = root / "tools"
        tools.mkdir()

        def write_stub(name, body):
            path = tools / name
            path.write_text("#!/bin/sh\n" + body, encoding="utf-8")
            path.chmod(0o755)

        write_stub("PlistBuddy", "\n".join([
            'for last in "$@"; do :; done',
            'id_file="$(dirname "$last")/bundle-id"',
            'if [ -f "$id_file" ]; then cat "$id_file"; else exit 1; fi',
        ]) + "\n")
        write_stub("uname", "\n".join([
            'case "$1" in',
            '  -s) echo Darwin ;;',
            '  -m) echo arm64 ;;',
            '  *) echo Darwin ;;',
            'esac',
        ]) + "\n")
        write_stub("ditto", "\n".join([
            'if [ "$TSB_DITTO_FAIL" = "1" ]; then echo "ditto failed" >&2; exit 1; fi',
            'mkdir -p "$(dirname "$2")"',
            'cp -R "$1" "$2"',
        ]) + "\n")
        write_stub("codesign", "\n".join([
            'if [ "$TSB_CODESIGN_FAIL" = "1" ]; then echo "codesign failed" >&2; exit 1; fi',
            'exit 0',
        ]) + "\n")
        write_stub("ln", "\n".join([
            'if [ -n "$TSB_LN_FAIL_MARKER" ] && [ ! -e "$TSB_LN_FAIL_MARKER" ]; then',
            '  : > "$TSB_LN_FAIL_MARKER"',
            '  echo "ln failed" >&2',
            '  exit 1',
            'fi',
            'exec /bin/ln "$@"',
        ]) + "\n")
        write_stub("mktemp", "\n".join([
            'if [ "$TSB_MKTEMP_FAIL" = "cli-backup" ]; then',
            '  case "$2" in *.tsubasa-cli-backup.*) echo "mktemp failed" >&2; exit 1 ;; esac',
            'fi',
            'if [ "$TSB_MKTEMP_FAIL" = "app-backup" ]; then',
            '  case "$2" in *.tsubasa-app-backup.*) echo "mktemp failed" >&2; exit 1 ;; esac',
            'fi',
            'exec /usr/bin/mktemp "$@"',
        ]) + "\n")
        write_stub("mv", "\n".join([
            'if [ "$TSB_MV_FAIL" = "cli-backup" ]; then',
            '  case "$2" in */.tsubasa-cli-backup.*/old) echo "mv failed" >&2; exit 1 ;; esac',
            'fi',
            'if [ "$TSB_MV_FAIL" = "app-backup" ]; then',
            '  case "$2" in */.tsubasa-app-backup.*/TsubasaSharp.app) echo "mv failed" >&2; exit 1 ;; esac',
            'fi',
            'if [ "$TSB_MV_FAIL" = "cli-backup-after" ]; then',
            '  case "$2" in */.tsubasa-cli-backup.*/old) /bin/mv "$@"; exit 1 ;; esac',
            'fi',
            'if [ "$TSB_MV_FAIL" = "app-backup-after" ]; then',
            '  case "$2" in */.tsubasa-app-backup.*/TsubasaSharp.app) /bin/mv "$@"; exit 1 ;; esac',
            'fi',
            'if [ "$TSB_MV_FAIL" = "cli-restore" ]; then',
            '  case "$1" in */.tsubasa-cli-backup.*/old) echo "mv restore failed" >&2; exit 1 ;; esac',
            'fi',
            'exec /bin/mv "$@"',
        ]) + "\n")

        script = root / "install.zsh"
        script.write_text(source.replace("/usr/libexec/PlistBuddy", str(tools / "PlistBuddy")), encoding="utf-8")
        script.chmod(0o755)

        def make_bundle(case_root, app_id="io.github.aloento.tsubasharp", cli_text="new-cli", app_text="new-app"):
            bundle = case_root / "bundle"
            (bundle / "cli").mkdir(parents=True)
            shutil.copyfile(script, bundle / "install.zsh")
            (bundle / "install.zsh").chmod(0o755)
            (bundle / "VERSION").write_text(VERSION + "\n", encoding="utf-8")
            cli = bundle / "cli" / "tsubasa-sharp"
            cli.write_text("#!/bin/sh\necho " + cli_text + "\n", encoding="utf-8")
            cli.chmod(0o755)
            contents = bundle / "TsubasaSharp.app" / "Contents"
            (contents / "MacOS").mkdir(parents=True)
            (contents / "Info.plist").write_text("<plist/>\n", encoding="utf-8")
            (contents / "bundle-id").write_text(app_id + "\n", encoding="utf-8")
            executable = contents / "MacOS" / "TsubasaSharp.App.Avalonia"
            executable.write_text("#!/bin/sh\necho app\n", encoding="utf-8")
            executable.chmod(0o755)
            (contents / "app-marker").write_text(app_text, encoding="utf-8")
            archive_utils.write_sha256sums(bundle)
            return bundle

        def seed(case_root):
            prefix = case_root / "prefix dir"
            app_dir = case_root / "app dir"
            share = prefix / "share" / "tsubasa-sharp"
            share.mkdir(parents=True)
            (share / "tsubasa-sharp").write_text("#!/bin/sh\necho old-cli\n", encoding="utf-8")
            (share / ".tsubasa-install-marker").write_text("tsubasa-sharp-install v1 (cli)\n", encoding="utf-8")
            (prefix / "bin").mkdir(parents=True)
            link = prefix / "bin" / "tsubasa-sharp"
            os.symlink(str(share / "tsubasa-sharp"), str(link))
            contents = app_dir / "TsubasaSharp.app" / "Contents"
            contents.mkdir(parents=True)
            (contents / "Info.plist").write_text("<plist/>\n", encoding="utf-8")
            (contents / "bundle-id").write_text("io.github.aloento.tsubasharp\n", encoding="utf-8")
            (contents / "app-marker").write_text("old-app", encoding="utf-8")
            return prefix, app_dir, share, link

        def run_install(bundle, prefix, app_dir, **extra_env):
            env = os.environ.copy()
            env["PATH"] = str(tools) + os.pathsep + env.get("PATH", "")
            env.update(extra_env)
            return _run_command([
                runner, str(bundle / "install.zsh"), "--skip-verify", "--prefix", str(prefix), "--app-dir", str(app_dir),
            ], env=env)

        def assert_old_state(prefix, app_dir, share, link):
            assert (share / "tsubasa-sharp").is_file()
            assert "old-cli" in (share / "tsubasa-sharp").read_text(encoding="utf-8")
            assert os.path.islink(link)
            assert os.readlink(link) == str(share / "tsubasa-sharp")
            assert (app_dir / "TsubasaSharp.app" / "Contents" / "app-marker").read_text(encoding="utf-8") == "old-app"
            assert not list((prefix / "share").glob(".tsubasa-*"))
            assert not list(app_dir.glob(".tsubasa-*"))

        success_root = root / "success"
        bundle = make_bundle(success_root)
        prefix, app_dir, share, link = seed(success_root)
        result = run_install(bundle, prefix, app_dir)
        assert result.returncode == 0, f"{result.stdout}\n{result.stderr}"
        assert "new-cli" in (share / "tsubasa-sharp").read_text(encoding="utf-8")
        assert os.readlink(link) == str(share / "tsubasa-sharp")
        assert (app_dir / "TsubasaSharp.app" / "Contents" / "app-marker").read_text(encoding="utf-8") == "new-app"
        assert not list((prefix / "share").glob(".tsubasa-*"))
        assert not list(app_dir.glob(".tsubasa-*"))

        def assert_failure_preserves_old(label, bundle_factory, seed_app_id="io.github.aloento.tsubasharp", **extra_env):
            case_root = root / label
            bundle = bundle_factory(case_root)
            prefix, app_dir, share, link = seed(case_root)
            if seed_app_id != "io.github.aloento.tsubasharp":
                (app_dir / "TsubasaSharp.app" / "Contents" / "bundle-id").write_text(seed_app_id + "\n", encoding="utf-8")
            failed = run_install(bundle, prefix, app_dir, **extra_env)
            assert failed.returncode != 0, f"{label}: unexpectedly succeeded: {failed.stdout}\n{failed.stderr}"
            assert_old_state(prefix, app_dir, share, link)

        assert_failure_preserves_old("source-id", lambda case: make_bundle(case, app_id="com.example.wrong"))
        assert_failure_preserves_old("dest-id", lambda case: make_bundle(case), seed_app_id="com.example.other")
        assert_failure_preserves_old("ditto", lambda case: make_bundle(case), TSB_DITTO_FAIL="1")
        assert_failure_preserves_old("codesign", lambda case: make_bundle(case), TSB_CODESIGN_FAIL="1")
        assert_failure_preserves_old("link-swap", lambda case: make_bundle(case), TSB_LN_FAIL_MARKER=str(root / "ln-failed"))
        assert_failure_preserves_old("cli-backup-mktemp", lambda case: make_bundle(case), TSB_MKTEMP_FAIL="cli-backup")
        assert_failure_preserves_old("cli-backup-mv", lambda case: make_bundle(case), TSB_MV_FAIL="cli-backup")
        assert_failure_preserves_old("app-backup-mktemp", lambda case: make_bundle(case), TSB_MKTEMP_FAIL="app-backup")
        assert_failure_preserves_old("app-backup-mv", lambda case: make_bundle(case), TSB_MV_FAIL="app-backup")
        # These stubs perform the backup move and then fail, so the EXIT trap runs
        # with the backup present but before the touched flag is set.
        assert_failure_preserves_old("cli-backup-mv-after", lambda case: make_bundle(case), TSB_MV_FAIL="cli-backup-after")
        assert_failure_preserves_old("app-backup-mv-after", lambda case: make_bundle(case), TSB_MV_FAIL="app-backup-after")

        # If restoring the CLI backup itself fails, the backup root must survive
        # with the old CLI so the user can recover it manually.
        restore_root = root / "cli-restore-fails"
        restore_bundle = make_bundle(restore_root)
        restore_prefix, restore_app_dir, restore_share, restore_link = seed(restore_root)
        restore_failed = run_install(
            restore_bundle, restore_prefix, restore_app_dir,
            TSB_LN_FAIL_MARKER=str(root / "ln-failed-restore"),
            TSB_MV_FAIL="cli-restore",
        )
        assert restore_failed.returncode != 0, f"{restore_failed.stdout}\n{restore_failed.stderr}"
        preserved_backups = list((restore_prefix / "share").glob(".tsubasa-cli-backup.*"))
        assert len(preserved_backups) == 1, preserved_backups
        assert "old-cli" in (preserved_backups[0] / "old" / "tsubasa-sharp").read_text(encoding="utf-8")
        assert str(preserved_backups[0] / "old") in restore_failed.stderr, restore_failed.stderr
        assert "backup retained" in restore_failed.stderr, restore_failed.stderr


@test
def macos_uninstaller_preflights_before_removing_anything():
    packaging = package_desktop.PACKAGING_DIR
    script_source = (packaging / "macos" / "uninstall.zsh").read_text(encoding="utf-8")
    link_removal = script_source.index('rm -f "$cli_link"')
    assert script_source.index("no Tsubasa-Sharp install marker") < link_removal
    assert script_source.index("not a Tsubasa-Sharp app bundle") < link_removal
    assert script_source.index('rm -rf "$share_dir"') > link_removal
    assert script_source.index('rm -rf "$app_dest"') > link_removal

    runner = shutil.which("zsh")
    if not runner and sys.platform == "linux":
        runner = shutil.which("bash")
    if not runner:
        raise _SkipTest("requires zsh or a Linux bash fallback")
    with tempfile.TemporaryDirectory() as temporary:
        root = Path(temporary)
        tools = root / "tools"
        tools.mkdir()

        def write_stub(name, body):
            path = tools / name
            path.write_text("#!/bin/sh\n" + body, encoding="utf-8")
            path.chmod(0o755)

        write_stub("PlistBuddy", "\n".join([
            'for last in "$@"; do :; done',
            'id_file="$(dirname "$last")/bundle-id"',
            'if [ -f "$id_file" ]; then cat "$id_file"; else exit 1; fi',
        ]) + "\n")
        write_stub("uname", "\n".join([
            'case "$1" in',
            '  -s) echo Darwin ;;',
            '  -m) echo arm64 ;;',
            '  *) echo Darwin ;;',
            'esac',
        ]) + "\n")
        script = root / "uninstall.zsh"
        script.write_text(script_source.replace("/usr/libexec/PlistBuddy", str(tools / "PlistBuddy")), encoding="utf-8")
        script.chmod(0o755)

        def seed(case_root, *, marker=True, app_id="io.github.aloento.tsubasharp", app_executable=True):
            prefix = case_root / "prefix dir"
            app_dir = case_root / "app dir"
            share = prefix / "share" / "tsubasa-sharp"
            share.mkdir(parents=True)
            cli = share / "tsubasa-sharp"
            cli.write_text("#!/bin/sh\necho old-cli\n", encoding="utf-8")
            cli.chmod(0o755)
            if marker:
                (share / ".tsubasa-install-marker").write_text("tsubasa-sharp-install v1 (cli)\n", encoding="utf-8")
            (prefix / "bin").mkdir(parents=True)
            link = prefix / "bin" / "tsubasa-sharp"
            os.symlink(str(cli), str(link))
            app_dest = app_dir / "TsubasaSharp.app"
            contents = app_dest / "Contents"
            (contents / "MacOS").mkdir(parents=True)
            (contents / "Info.plist").write_text("<plist/>\n", encoding="utf-8")
            (contents / "bundle-id").write_text(app_id + "\n", encoding="utf-8")
            if app_executable:
                executable = contents / "MacOS" / "TsubasaSharp.App.Avalonia"
                executable.write_text("#!/bin/sh\necho old-app\n", encoding="utf-8")
                executable.chmod(0o755)
            (contents / "app-marker").write_text("old-app", encoding="utf-8")
            return prefix, app_dir, share, link, app_dest

        def run_uninstall(prefix, app_dir, *extra_args):
            env = os.environ.copy()
            env["PATH"] = str(tools) + os.pathsep + env.get("PATH", "")
            return _run_command([
                runner, str(script), "--prefix", str(prefix), "--app-dir", str(app_dir), *extra_args,
            ], env=env)

        def assert_untouched(share, link, app_dest, *, marker=True):
            assert (share / "tsubasa-sharp").is_file()
            assert "old-cli" in (share / "tsubasa-sharp").read_text(encoding="utf-8")
            assert (share / ".tsubasa-install-marker").is_file() == marker
            assert os.path.islink(link)
            assert os.readlink(link) == str(share / "tsubasa-sharp")
            assert (app_dest / "Contents" / "app-marker").read_text(encoding="utf-8") == "old-app"

        # Missing marker: refuse before unlinking the CLI launcher.
        missing_root = root / "missing-marker"
        prefix, app_dir, share, link, app_dest = seed(missing_root, marker=False)
        missing = run_uninstall(prefix, app_dir)
        assert missing.returncode != 0, f"{missing.stdout}\n{missing.stderr}"
        assert "no Tsubasa-Sharp install marker" in missing.stderr, missing.stderr
        assert_untouched(share, link, app_dest, marker=False)

        # Wrong bundle id or missing executable: refuse before removing any CLI file.
        for label, seed_kwargs in (
            ("wrong-app-id", {"app_id": "com.example.other"}),
            ("missing-app-executable", {"app_executable": False}),
        ):
            invalid_root = root / label
            prefix, app_dir, share, link, app_dest = seed(invalid_root, **seed_kwargs)
            invalid = run_uninstall(prefix, app_dir)
            assert invalid.returncode != 0, f"{label}: {invalid.stdout}\n{invalid.stderr}"
            assert "not a Tsubasa-Sharp app bundle" in invalid.stderr, invalid.stderr
            assert_untouched(share, link, app_dest)

        # A valid install still uninstalls both owned payloads and the symlink.
        valid_root = root / "valid"
        prefix, app_dir, share, link, app_dest = seed(valid_root)
        valid = run_uninstall(prefix, app_dir)
        assert valid.returncode == 0, f"{valid.stdout}\n{valid.stderr}"
        assert not share.exists()
        assert not os.path.lexists(link)
        assert not app_dest.exists()


@test
def bootstrap_windows_desktop_ps_latest_verify_and_piped_install():
    powershell = _powershell_prefix()
    if not powershell:
        raise _SkipTest("PowerShell is unavailable")
    packaging = package_desktop.PACKAGING_DIR
    version = "9.9.9"
    rid = "win-arm64" if platform.machine().lower() in ("arm64", "aarch64") else "win-x64"
    with tempfile.TemporaryDirectory() as temporary:
        root = Path(temporary)
        asset_name = f"tsubasa-sharp-client-{version}-{rid}.zip"
        archive = _zip_fixture({"install.ps1": _fake_ps_desktop_recorder()})
        routes = _release_fixture_routes(version, {asset_name: archive})
        routes["/install.ps1"] = (200, {"Content-Type": "text/plain; charset=utf-8"}, (packaging / "bootstrap" / "install.ps1").read_bytes())
        sums_path = f"/releases/download/v{version}/SHA256SUMS"
        with _local_release_server(routes) as (base, state):
            env = os.environ.copy()
            env["TSUBASA_RELEASE_BASE_URL"] = f"{base}/releases/download"
            env["TSUBASA_LATEST_URL"] = f"{base}/releases/latest"
            env.pop("TSUBASA_VERSION", None)
            record = root / "desktop-record.json"
            env["TSB_TEST_RECORD"] = str(record)
            script_url = f"{base}/install.ps1"
            piped = _run_command(powershell + [
                "-Command",
                "$ErrorActionPreference = 'Stop'; Invoke-WebRequest -UseBasicParsing -Uri '" + script_url + "' | Select-Object -ExpandProperty Content | Invoke-Expression",
            ], env=env, cwd=root)
            assert piped.returncode == 0, f"{piped.stdout}\n{piped.stderr}"
            assert record.is_file(), f"{piped.stdout}\n{piped.stderr}"
            seen = json.loads(record.read_text(encoding="utf-8-sig"))
            assert seen == {"InstallDir": "", "NoPath": False, "NoShortcuts": False, "NoRegistry": False, "SkipVerify": False, "Force": False}, seen
            combined = piped.stdout + piped.stderr
            assert f"desktop client {version} installation finished." in combined, combined
            assert f"SHA-256 verified: {asset_name}" in combined, combined
            assert f"release v{version}" in combined, combined
            install_dir = root / "dir with spaces"
            pinned = powershell + [
                "-File", str(packaging / "bootstrap" / "install.ps1"),
                "-Version", version, "-Rid", rid, "-InstallDir", str(install_dir), "-NoPath", "-NoShortcuts", "-NoRegistry", "-Force",
            ]
            record.unlink()
            ok = _run_command(pinned, env=env, cwd=root)
            assert ok.returncode == 0, f"{ok.stdout}\n{ok.stderr}"
            seen = json.loads(record.read_text(encoding="utf-8-sig"))
            assert seen == {"InstallDir": str(install_dir), "NoPath": True, "NoShortcuts": True, "NoRegistry": True, "SkipVerify": False, "Force": True}, seen
            good_sums = state["routes"][sums_path]
            state["routes"][sums_path] = (200, {}, ("0" * 64 + "  " + asset_name + "\n").encode("utf-8"))
            record.unlink()
            bad = _run_command(pinned, env=env, cwd=root)
            assert bad.returncode != 0, "a checksum mismatch must fail the Windows desktop bootstrap"
            assert not record.exists(), "the bundled installer ran after a checksum mismatch"
            assert "SHA-256 mismatch" in bad.stdout + bad.stderr, bad.stdout + bad.stderr
            skipped = _run_command(pinned + ["-SkipVerify"], env=env, cwd=root)
            assert skipped.returncode == 0, f"{skipped.stdout}\n{skipped.stderr}"
            seen = json.loads(record.read_text(encoding="utf-8-sig"))
            assert seen["SkipVerify"] is True and seen["Force"] is True, seen
            state["routes"][sums_path] = good_sums
            record.unlink()
            bad_url_env = dict(env)
            bad_url_env["TSUBASA_RELEASE_BASE_URL"] = "http://example.com/releases/download"
            bad_url = _run_command(pinned, env=bad_url_env, cwd=root)
            assert bad_url.returncode != 0 and "must use https" in bad_url.stdout + bad_url.stderr, bad_url.stdout + bad_url.stderr
            assert not record.exists()


@test
def bootstrap_windows_server_ps_wrappers_latest_verify_and_piped_install():
    powershell = _powershell_prefix()
    if not powershell:
        raise _SkipTest("PowerShell is unavailable")
    packaging = package_desktop.PACKAGING_DIR
    version = "9.9.9"
    rid = "win-arm64" if platform.machine().lower() in ("arm64", "aarch64") else "win-x64"
    with tempfile.TemporaryDirectory() as temporary:
        root = Path(temporary)
        asset_name = f"tsubasa-sharp-{version}-{rid}.zip"
        archive = _zip_fixture({"install-server.ps1": _fake_ps_server_recorder(), "VERSION": version.encode("utf-8")})
        routes = _release_fixture_routes(version, {asset_name: archive})
        scripts = {
            name: (packaging / "install-server" / name).read_bytes()
            for name in ("install-server-en.ps1", "install-server-zh-CN.ps1")
        }
        for name, body in scripts.items():
            routes["/" + name] = (200, {"Content-Type": "text/plain; charset=utf-8"}, body)
        sums_path = f"/releases/download/v{version}/SHA256SUMS"
        with _local_release_server(routes) as (base, state):
            env = os.environ.copy()
            env["TSUBASA_RELEASE_BASE_URL"] = f"{base}/releases/download"
            env["TSUBASA_LATEST_URL"] = f"{base}/releases/latest"
            env.pop("TSUBASA_VERSION", None)
            record = root / "server-en-piped.json"
            env["TSB_TEST_RECORD"] = str(record)
            result = _run_command(powershell + [
                "-Command",
                "$ErrorActionPreference = 'Stop'; Invoke-WebRequest -UseBasicParsing -Uri '" + f"{base}/install-server-en.ps1" + "' | Select-Object -ExpandProperty Content | Invoke-Expression",
            ], env=env, cwd=root)
            assert result.returncode == 0, (result.stdout, result.stderr)
            assert record.is_file(), (result.stdout, result.stderr)
            seen = json.loads(record.read_text(encoding="utf-8-sig"))
            assert seen == {"SkipVerify": False, "Port": 443, "NoService": False, "NoStart": False}, seen
            combined = result.stdout + result.stderr
            assert f"release v{version}" in combined and "SHA-256 verified" in combined, combined
            record = root / "server-zh-file.json"
            env["TSB_TEST_RECORD"] = str(record)
            chinese = _run_command(powershell + [
                "-File", str(packaging / "install-server" / "install-server-zh-CN.ps1"),
                "-Version", version, "-Rid", rid, "-NoService",
            ], env=env, cwd=root)
            assert chinese.returncode == 0, (chinese.stdout, chinese.stderr)
            seen = json.loads(record.read_text(encoding="utf-8-sig"))
            assert seen == {"SkipVerify": False, "Port": 443, "NoService": True, "NoStart": False}, seen
            assert "SHA-256" in chinese.stdout + chinese.stderr, chinese.stdout + chinese.stderr
            # The localized script keeps its UTF-8 BOM for Windows PowerShell -File,
            # so a piped command trims that marker before Invoke-Expression.
            record = root / "server-zh-piped.json"
            env["TSB_TEST_RECORD"] = str(record)
            trimmed = _run_command(powershell + [
                "-Command",
                "$ErrorActionPreference = 'Stop'; (Invoke-RestMethod -Uri '" + f"{base}/install-server-zh-CN.ps1" + "').TrimStart([char]0xFEFF) | Invoke-Expression",
            ], env=env, cwd=root)
            assert trimmed.returncode == 0, (trimmed.stdout, trimmed.stderr)
            seen = json.loads(record.read_text(encoding="utf-8-sig"))
            assert seen == {"SkipVerify": False, "Port": 443, "NoService": False, "NoStart": False}, seen
            record = root / "server-flags.json"
            env["TSB_TEST_RECORD"] = str(record)
            flags = _run_command(powershell + [
                "-File", str(packaging / "install-server" / "install-server-en.ps1"),
                "-Version", version, "-Rid", rid, "-InstallDir", str(root / "server-install"),
                "-Port", "9443", "-NoService", "-NoStart",
            ], env=env, cwd=root)
            assert flags.returncode == 0, f"{flags.stdout}\n{flags.stderr}"
            seen = json.loads(record.read_text(encoding="utf-8-sig"))
            assert seen == {"SkipVerify": False, "Port": 9443, "NoService": True, "NoStart": True}, seen
            good_sums = state["routes"][sums_path]
            state["routes"][sums_path] = (200, {}, ("0" * 64 + "  " + asset_name + "\n").encode("utf-8"))
            record.unlink()
            bad = _run_command(powershell + [
                "-File", str(packaging / "install-server" / "install-server-zh-CN.ps1"),
                "-Version", version, "-Rid", rid, "-NoService",
            ], env=env, cwd=root)
            assert bad.returncode != 0, "a checksum mismatch must fail the Windows server wrapper"
            assert not record.exists(), "the server installer ran after a checksum mismatch"
            assert "SHA-256" in bad.stdout + bad.stderr, bad.stdout + bad.stderr
            state["routes"][sums_path] = good_sums


@test
def bootstrap_posix_linux_desktop_and_server_wrappers_download_verify_and_pipe():
    if os.name == "nt":
        raise _SkipTest("requires a POSIX host; the Ubuntu CI job runs the Linux bootstrap tests")
    bash = shutil.which("bash")
    if not bash:
        raise _SkipTest("bash is unavailable")
    packaging = package_desktop.PACKAGING_DIR
    version = "9.9.9"
    rid = "linux-x64"
    with tempfile.TemporaryDirectory() as temporary:
        root = Path(temporary)
        fake_bin = root / "fakebin"
        fake_bin.mkdir()
        (fake_bin / "uname").write_text('#!/bin/sh\ncase "$1" in -s) echo Linux ;; -m) echo x86_64 ;; *) echo Linux ;; esac\n', encoding="utf-8")
        (fake_bin / "id").write_text("#!/bin/sh\necho 0\n", encoding="utf-8")
        for stub in ("uname", "id"):
            (fake_bin / stub).chmod(0o755)
        # Git Bash on Windows may prepend its own shims to PATH at startup; BASH_ENV
        # re-prepends the fixture directory after that startup so the Linux host
        # checks can run without touching the real machine.
        prelude = root / "bash-env.sh"
        prelude.write_text("PATH=" + shlex.quote(str(fake_bin).replace("\\", "/")) + ':"$PATH"\nexport PATH\nhash -r\n', encoding="utf-8")
        desktop_asset = f"tsubasa-sharp-client-{version}-{rid}.tar.gz"
        server_asset = f"tsubasa-sharp-{version}-{rid}.tar.gz"
        routes = _release_fixture_routes(version, {
            desktop_asset: _tar_gz_fixture({"install.sh": _fake_posix_recorder()}),
            server_asset: _tar_gz_fixture({"install.sh": _fake_posix_recorder(), "VERSION": version.encode("utf-8")}),
        })
        sums_path = f"/releases/download/v{version}/SHA256SUMS"
        with _local_release_server(routes) as (base, state):
            env = os.environ.copy()
            env["BASH_ENV"] = str(prelude)
            env["TSUBASA_RELEASE_BASE_URL"] = f"{base}/releases/download"
            env["TSUBASA_LATEST_URL"] = f"{base}/releases/latest"
            env.pop("TSUBASA_VERSION", None)
            missing_rollout_state = shlex.quote(str(root / "missing-rollout-state.json").replace("\\", "/"))
            desktop_script = packaging / "bootstrap" / "install.sh"
            record = root / "desktop-latest.args"
            env["TSB_TEST_RECORD"] = str(record)
            piped = _run_command([bash, "-s"], env=env, cwd=root, input_text=desktop_script.read_text(encoding="utf-8"))
            assert piped.returncode == 0, f"{piped.stdout}\n{piped.stderr}"
            assert record.is_file(), f"{piped.stdout}\n{piped.stderr}"
            assert record.read_text(encoding="utf-8") == "", "unexpected arguments forwarded by the latest desktop install"
            assert f"SHA-256 verified: {desktop_asset}" in piped.stdout, piped.stdout
            record = root / "desktop-pinned.args"
            env["TSB_TEST_RECORD"] = str(record)
            env["TSUBASA_VERSION"] = "v" + version
            prefix = root / "prefix with spaces"
            bin_dir = root / "bin with spaces"
            pinned = _run_command([
                bash, str(desktop_script), "--rid", rid, "--prefix", str(prefix), "--bin-dir", str(bin_dir), "--no-desktop-entry",
            ], env=env, cwd=root)
            env.pop("TSUBASA_VERSION", None)
            assert pinned.returncode == 0, f"{pinned.stdout}\n{pinned.stderr}"
            assert record.read_text(encoding="utf-8").splitlines() == ["--prefix", str(prefix), "--bin-dir", str(bin_dir), "--no-desktop-entry"], record.read_text(encoding="utf-8")
            good_sums = state["routes"][sums_path]
            state["routes"][sums_path] = (200, {}, ("0" * 64 + "  " + desktop_asset + "\n").encode("utf-8"))
            record = root / "desktop-bad-sum.args"
            env["TSB_TEST_RECORD"] = str(record)
            bad = _run_command([bash, str(desktop_script), "--version", version, "--rid", rid], env=env, cwd=root)
            assert bad.returncode != 0, "a checksum mismatch must fail the Linux desktop bootstrap"
            assert not record.exists(), "the desktop installer ran after a checksum mismatch"
            assert "SHA-256 mismatch" in bad.stdout + bad.stderr, bad.stdout + bad.stderr
            skipped = _run_command([bash, str(desktop_script), "--version", version, "--rid", rid, "--skip-verify"], env=env, cwd=root)
            assert skipped.returncode == 0, f"{skipped.stdout}\n{skipped.stderr}"
            assert record.read_text(encoding="utf-8").splitlines() == ["--skip-verify"], record.read_text(encoding="utf-8")
            bad_url_env = dict(env)
            bad_url_env["TSUBASA_RELEASE_BASE_URL"] = "http://example.com/releases/download"
            bad_url_env["TSB_TEST_RECORD"] = str(root / "desktop-bad-url.args")
            bad_url = _run_command([bash, str(desktop_script), "--version", version, "--rid", rid], env=bad_url_env, cwd=root)
            assert bad_url.returncode != 0 and "must use https" in bad_url.stdout + bad_url.stderr, bad_url.stdout + bad_url.stderr
            assert not (root / "desktop-bad-url.args").exists()
            state["routes"][sums_path] = good_sums
            for name in ("install-server-en.sh", "install-server-zh-CN.sh"):
                record = root / (name + ".args")
                env["TSB_TEST_RECORD"] = str(record)
                wrapper = packaging / "install-server" / name
                # Set positional arguments inside the piped script instead of after a
                # bash `--` separator, which some Windows bash shims do not consume.
                wrapper_text = wrapper.read_text(encoding="utf-8").replace(
                    "ROLLOUT_STATE=/var/lib/tsubasa-sharp/rollout/state.json",
                    f"ROLLOUT_STATE={missing_rollout_state}",
                )
                server_input = "set -- --no-service\n" + wrapper_text
                server = _run_command([bash, "-s"], env=env, cwd=root, input_text=server_input)
                assert server.returncode == 0, f"{name}: {server.stdout}\n{server.stderr}"
                assert record.is_file(), (name, server.stdout, server.stderr)
                assert record.read_text(encoding="utf-8") == "", (name, record.read_text(encoding="utf-8"))
                if name.endswith("-en.sh"):
                    assert "Files installed only (--no-service)" in server.stdout, (name, server.stdout[-600:])
                    assert f"SHA-256 verified: {server_asset}" in server.stdout, (name, server.stdout)
                else:
                    assert "只安装了文件（--no-service）" in server.stdout, (name, server.stdout[-600:])
                    assert "SHA-256 校验通过" in server.stdout and server_asset in server.stdout, (name, server.stdout)
            state["routes"][sums_path] = (200, {}, ("0" * 64 + "  " + server_asset + "\n").encode("utf-8"))
            record = root / "server-bad-sum.args"
            env["TSB_TEST_RECORD"] = str(record)
            bad_wrapper = (packaging / "install-server" / "install-server-en.sh").read_text(encoding="utf-8").replace(
                "ROLLOUT_STATE=/var/lib/tsubasa-sharp/rollout/state.json",
                f"ROLLOUT_STATE={missing_rollout_state}",
            )
            bad_server = _run_command([bash, "-s"], env=env, cwd=root, input_text="set -- --no-service\n" + bad_wrapper)
            assert bad_server.returncode != 0, "a checksum mismatch must fail the Linux server wrapper"
            assert not record.exists(), "the server installer ran after a checksum mismatch"
            assert "SHA-256 mismatch" in bad_server.stdout + bad_server.stderr, bad_server.stdout + bad_server.stderr


def main(argv=None) -> int:
    arguments = list(sys.argv[1:] if argv is None else argv)
    if any(argument != "--require-complete" for argument in arguments):
        print("usage: selftest.py [--require-complete]", file=sys.stderr)
        return 2
    require_complete = "--require-complete" in arguments
    failed = 0
    passed = 0
    skipped = 0
    skipped_names = []
    for function in TESTS:
        try:
            function()
            passed += 1
            print(f"PASS  {function.__name__}")
        except _SkipTest as exc:
            skipped += 1
            skipped_names.append(function.__name__)
            print(f"SKIP  {function.__name__}: {exc}")
        except Exception as exc:
            failed += 1
            import traceback
            print(f"FAIL  {function.__name__}: {type(exc).__name__}: {exc}")
            traceback.print_exc()
    total = passed + failed + skipped
    print(f"\nrelease selftest: {passed} passed, {failed} failed, {skipped} skipped, {total} total")
    if failed:
        return 1
    if skipped and require_complete:
        allowed = _WINDOWS_EXPECTED_POSIX_SKIPS if os.name == "nt" else frozenset()
        unexpected = [name for name in skipped_names if name not in allowed]
        if unexpected:
            print("ERROR  --require-complete: required platform tooling was unavailable for: " + ", ".join(unexpected))
            return 1
        print(f"note: {len(skipped_names)} POSIX-only installer test(s) skipped on Windows as expected")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
