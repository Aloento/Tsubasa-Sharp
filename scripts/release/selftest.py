#!/usr/bin/env python3
"""Offline self-tests for the release tooling (no network, no repository secrets).

Run from anywhere:
    python3 scripts/release/selftest.py

All keys, archives and release inputs are generated in temporary directories.
The suite exercises the pure-Python P-256 implementation, canonical JSON, schema
validation, both signed documents, archive safety, platform packagers, Android
signing preconditions and the release bundle aggregator.
"""
from __future__ import annotations

import contextlib
import copy
import hashlib
import json
import os
import plistlib
import shutil
import stat
import sys
import tarfile
import tempfile
import zipfile
from pathlib import Path

HERE = Path(__file__).resolve().parent
REPO_ROOT = HERE.parents[1]
sys.path.insert(0, str(HERE))

import android_sign
import archive_utils
import build_release
import canonical_json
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
            (publish / "extra.txt").write_text("extra", encoding="utf-8")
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
            assert (extracted / "VERSION").read_text(encoding="utf-8").strip() == VERSION
            info = (extracted / "BUILD-INFO.txt").read_text(encoding="utf-8")
            assert "kind=cli" in info and "runtime=NativeAOT" in info and f"rid={rid}" in info and f"commit={COMMIT}" in info
            expected = {"extra.txt", executable, "VERSION", "BUILD-INFO.txt"} | set(extra)
            assert set(archive_utils.verify_sha256sums(extracted)) == expected
            if extra:
                assert (extracted / "install-server.ps1").read_text(encoding="utf-8") == "# installer"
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
        win_cli = package_cli.package_cli(rid="win-x64", version=VERSION, publish_dir=win_cli_publish, output_dir=root / "win-cli-out", commit=COMMIT)
        win_publish = root / "win-publish"
        win_publish.mkdir()
        (win_publish / "TsubasaSharp.App.Avalonia.exe").write_bytes(b"MZ" + b"\x00" * 32)
        (win_publish / "gvisor-helper.exe").write_bytes(b"MZ" + b"\x00" * 32)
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
        for required in ("install.ps1", "uninstall.ps1", "README.txt", "VERSION", "SHA256SUMS", "BUILD-INFO.txt"):
            assert (win_extracted / required).is_file(), required
        info = (win_extracted / "BUILD-INFO.txt").read_text(encoding="utf-8")
        assert "kind=desktop" in info and "runtime=CoreCLR self-contained" in info
        archive_utils.verify_sha256sums(win_extracted)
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
        for required in ("install.sh", "uninstall.sh", "README.txt", "VERSION", "BUILD-INFO.txt"):
            assert (linux_extracted / required).is_file(), required
        archive_utils.verify_sha256sums(linux_extracted)
        if sys.platform != "darwin":
            mac_publish = root / "mac-publish"
            mac_publish.mkdir()
            (mac_publish / "TsubasaSharp.App.Avalonia").write_bytes(b"\xcf\xfa\xed\xfe" + b"\x00" * 32)
            exc = assert_raises(package_desktop.PackagingError, package_desktop.package_desktop, rid="osx-arm64", version=VERSION, publish_dir=mac_publish, output_dir=root / "mac-out", commit=COMMIT)
            assert "macOS host" in str(exc)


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
            (publish / "native.txt").write_text(rid, encoding="utf-8")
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
            f"release-tools-{VERSION}.zip", *build_release.INSTALLER_FILES,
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
            assert {"install.ps1", "uninstall.ps1", "README.txt", "VERSION", "SHA256SUMS", "BUILD-INFO.txt", "cli/tsubasa-sharp.exe", "app/TsubasaSharp.App.Avalonia.exe", "app/gvisor-helper.exe"} <= win_names
            assert client.read("VERSION").decode("utf-8").strip() == VERSION
            assert "runtime=CoreCLR self-contained" in client.read("BUILD-INFO.txt").decode("utf-8")
        with zipfile.ZipFile(out / build_release.desktop_archive_name(VERSION, "win-arm64")) as client:
            assert {"app/TsubasaSharp.App.Avalonia.exe", "app/gvisor-helper.exe"} <= set(client.namelist())
        with zipfile.ZipFile(out / build_release.cli_archive_name(VERSION, "win-x64")) as server:
            assert {"tsubasa-sharp.exe", "install-server.ps1", "uninstall-server.ps1", "README.txt"} <= set(server.namelist())
        with zipfile.ZipFile(out / build_release.cli_archive_name(VERSION, "win-arm64")) as server:
            assert "install-server.ps1" in server.namelist()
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
        notes = (out / "RELEASE-NOTES.md").read_text(encoding="utf-8")
        assert build_release.ios_ipa_name(VERSION) in notes and "install-server-zh-CN.sh" in notes
        readme = (out / "README.txt").read_text(encoding="utf-8")
        assert "install-server-en.ps1" in readme and build_release.ios_ipa_name(VERSION) in readme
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
        # An invalid provided key must fail rather than silently fall back.
        with env_overrides(RELEASE_SIGNING_KEY_PEM="not a key", RELEASE_SIGNING_KEY_ID="bad-key"):
            assert_raises(build_release.ReleaseError, build_release.build_release, version=VERSION, commit=COMMIT, channel="stable", release_input=inputs, output_dir=bad_out, published_at=PUBLISHED, generated_at=GENERATED)


def main() -> int:
    failed = 0
    passed = 0
    for function in TESTS:
        try:
            function()
            passed += 1
            print(f"PASS  {function.__name__}")
        except Exception as exc:
            failed += 1
            import traceback
            print(f"FAIL  {function.__name__}: {type(exc).__name__}: {exc}")
            traceback.print_exc()
    print(f"\nrelease selftest: {passed} passed, {failed} failed, {passed + failed} total")
    return 1 if failed else 0


if __name__ == "__main__":
    raise SystemExit(main())
