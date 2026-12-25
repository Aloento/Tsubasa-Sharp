#!/usr/bin/env python3
"""Package a self-contained Avalonia desktop publish directory per platform.

* win-x64: zip of the publish files (flat root) plus VERSION/BUILD-INFO/SHA256SUMS
* linux-x64: tar.gz of the same layout
* osx-arm64: TsubasaSharp.app bundle (Contents/MacOS + Info.plist), ad-hoc signed
  with codesign and zipped with ditto; requires a macOS host with codesign/ditto.

Output: tsubasa-sharp-app-<version>-<rid>.<ext> and its .sha256 sidecar.
"""
from __future__ import annotations

import argparse
import os
import plistlib
import re
import shutil
import subprocess
import sys
import tempfile
import zipfile
from datetime import datetime, timezone
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

from archive_utils import verify_sha256_sidecar, write_sha256_sidecar, write_sha256sums
from package_cli import PackagingError, verify_binary_magic
from release_schema import is_release_version


APP_BINARY = "TsubasaSharp.App.Avalonia"
APP_DISPLAY_NAME = "Tsubasa-Sharp"
BUNDLE_ID = "io.github.aloento.tsubasharp"
BUNDLE_NAME = "TsubasaSharp.app"
SUPPORTED_RIDS = ("win-x64", "linux-x64", "osx-arm64")
BUILD_NUMBER_RE = re.compile(r"^[0-9]+(?:\.[0-9]+){0,2}$")


def make_info_plist(version: str, build_number: str) -> bytes:
    """Return the Info.plist XML for the macOS app bundle."""
    if not BUILD_NUMBER_RE.fullmatch(build_number):
        raise PackagingError("build number must be digits optionally separated by up to two dots")
    info = {
        "CFBundleDevelopmentRegion": "en",
        "CFBundleDisplayName": APP_DISPLAY_NAME,
        "CFBundleExecutable": APP_BINARY,
        "CFBundleIdentifier": BUNDLE_ID,
        "CFBundleInfoDictionaryVersion": "6.0",
        "CFBundleName": "TsubasaSharp",
        "CFBundlePackageType": "APPL",
        "CFBundleShortVersionString": version,
        "CFBundleVersion": build_number,
        "LSApplicationCategoryType": "public.app-category.utilities",
        "LSMinimumSystemVersion": "12.0",
        "NSHighResolutionCapable": True,
        "NSPrincipalClass": "NSApplication",
    }
    return plistlib.dumps(info, fmt=plistlib.FMT_XML, sort_keys=True)


def _copy_tree(source: Path, destination: Path) -> None:
    for item in sorted(source.rglob("*")):
        rel = item.relative_to(source)
        if item.is_symlink():
            raise PackagingError(f"symbolic links in publish output are not supported: {rel}")
        target = destination / rel
        if item.is_dir():
            target.mkdir(parents=True, exist_ok=True)
        elif item.is_file():
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(item, target)
        else:
            raise PackagingError(f"special files in publish output are not supported: {rel}")


def _run(command: list[str], *, cwd: Path | None = None) -> subprocess.CompletedProcess[str]:
    result = subprocess.run(command, cwd=str(cwd) if cwd else None, capture_output=True, text=True, check=False)
    if result.returncode != 0:
        detail = (result.stderr or result.stdout or "").strip()
        raise PackagingError(f"command failed with exit code {result.returncode}: {command[0]}: {detail[:2000]}")
    return result


def _build_macos_app(publish: Path, app: Path, version: str, build_number: str) -> None:
    if sys.platform != "darwin":
        raise PackagingError("packaging TsubasaSharp.app requires a macOS host (codesign and ditto are only available there)")
    for tool in ("codesign", "ditto"):
        if shutil.which(tool) is None:
            raise PackagingError(f"required macOS tool is not on PATH: {tool}")
    contents = app / "Contents"
    macos = contents / "MacOS"
    macos.mkdir(parents=True)
    _copy_tree(publish, macos)
    executable = macos / APP_BINARY
    if not executable.is_file():
        raise PackagingError(f"publish directory is missing {APP_BINARY}")
    executable.chmod(0o755)
    for library in macos.glob("*.dylib"):
        library.chmod(0o755)
    (contents / "Info.plist").write_bytes(make_info_plist(version, build_number))
    (contents / "PkgInfo").write_text("APPL????", encoding="ascii")
    _run(["codesign", "--force", "--deep", "--sign", "-", str(app)])
    verify = _run(["codesign", "--verify", "--deep", "--strict", "--verbose=2", str(app)])
    print("codesign: ad-hoc signature verified (" + (verify.stderr.strip().splitlines()[-1] if verify.stderr.strip() else "ok") + ")")


def package_desktop(
    *,
    rid: str,
    version: str,
    publish_dir: str | Path,
    output_dir: str | Path,
    commit: str = "unknown",
    build_number: str = "1",
) -> Path:
    if rid not in SUPPORTED_RIDS:
        raise PackagingError(f"unsupported desktop RID {rid!r}; supported: {', '.join(SUPPORTED_RIDS)}")
    if not is_release_version(version):
        raise PackagingError(f"version must be strict SemVer without build metadata and at most 64 characters: {version!r}")
    if not BUILD_NUMBER_RE.fullmatch(build_number):
        raise PackagingError("build number must be digits optionally separated by up to two dots")
    publish = Path(publish_dir)
    if not publish.is_dir():
        raise PackagingError(f"publish directory does not exist: {publish}")
    main_name = APP_BINARY + (".exe" if rid.startswith("win-") else "")
    main_binary = publish / main_name
    if not main_binary.is_file():
        raise PackagingError(f"publish directory does not contain {main_name}")
    verify_binary_magic(main_binary, rid)
    out = Path(output_dir)
    out.mkdir(parents=True, exist_ok=True)
    extension = "zip" if rid.startswith(("win-", "osx-")) else "tar.gz"
    archive = out / f"tsubasa-sharp-app-{version}-{rid}.{extension}"
    with tempfile.TemporaryDirectory(prefix="tsubasa-desktop-package-", dir=str(out)) as temporary:
        work = Path(temporary)
        if rid.startswith("osx-"):
            app = work / BUNDLE_NAME
            _build_macos_app(publish, app, version, build_number)
            staged_zip = work / "app.zip"
            _run(["ditto", "-c", "-k", "--keepParent", BUNDLE_NAME, str(staged_zip)], cwd=work)
            with zipfile.ZipFile(staged_zip) as bundle:
                names = bundle.namelist()
            if not names or any(not name.startswith(BUNDLE_NAME + "/") for name in names):
                raise PackagingError("ditto produced a zip without the TsubasaSharp.app top-level bundle")
            required = {BUNDLE_NAME + "/Contents/Info.plist", BUNDLE_NAME + "/Contents/MacOS/" + APP_BINARY}
            if not required.issubset(set(names)):
                raise PackagingError("macOS app zip is missing Info.plist or the main executable")
            os.replace(staged_zip, archive)
        else:
            from archive_utils import make_tar_gz_from_dir, make_zip_from_dir
            stage = work / "payload"
            stage.mkdir()
            _copy_tree(publish, stage)
            (stage / "VERSION").write_text(version + "\n", encoding="utf-8", newline="\n")
            packaged_at = datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
            (stage / "BUILD-INFO.txt").write_text(
                "\n".join([
                    "kind=desktop",
                    "runtime=CoreCLR self-contained",
                    f"rid={rid}",
                    f"version={version}",
                    f"commit={commit}",
                    f"packagedAt={packaged_at}",
                ]) + "\n",
                encoding="utf-8", newline="\n",
            )
            write_sha256sums(stage)
            if extension == "zip":
                make_zip_from_dir(stage, archive)
            else:
                make_tar_gz_from_dir(stage, archive)
    digest = write_sha256_sidecar(archive)
    verify_sha256_sidecar(archive)
    print(f"packaged desktop: {archive} sha256={digest}")
    return archive


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--rid", required=True, choices=SUPPORTED_RIDS)
    parser.add_argument("--version", required=True)
    parser.add_argument("--publish-dir", required=True)
    parser.add_argument("--output-dir", required=True)
    parser.add_argument("--commit", default="unknown")
    parser.add_argument("--build-number", default="1", help="CFBundleVersion for the macOS app bundle (default: 1)")
    args = parser.parse_args(argv)
    try:
        package_desktop(
            rid=args.rid, version=args.version, publish_dir=args.publish_dir,
            output_dir=args.output_dir, commit=args.commit, build_number=args.build_number,
        )
    except (OSError, PackagingError, ValueError) as exc:
        print(f"package desktop: FAIL: {exc}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
