#!/usr/bin/env python3
"""Package the self-contained Avalonia desktop client per platform.

Every client archive carries the platform installer next to the payload:

* win-x64 / win-arm64 (zip): app/ (Avalonia publish output), cli/ (extracted
  NativeAOT server archive), install.ps1, uninstall.ps1, README.txt, VERSION,
  BUILD-INFO.txt and SHA256SUMS. Both app/ and cli/ contain the matching-RID
  wintun.dll with wintun/LICENSE.txt and wintun/PROVENANCE.txt.
* osx-arm64 (tar.gz): TsubasaSharp.app (ad-hoc signed bundle), cli/, install.zsh,
  uninstall.zsh, README.txt, VERSION, BUILD-INFO.txt and SHA256SUMS. Requires a
  macOS host with codesign.
* linux-x64 / linux-arm64 (tar.gz): the publish output at the archive root plus cli/
  (extracted matching server archive, also used by the desktop app for TUN/engine),
  install.sh, uninstall.sh, README.txt, VERSION, BUILD-INFO.txt and SHA256SUMS.

Output: tsubasa-sharp-client-<version>-<rid>.<ext> and its .sha256 sidecar.
The publish directory must be a self-contained publish output (a runtimeconfig
that still requests a shared framework is rejected).
"""
from __future__ import annotations

import argparse
import json
import os
import plistlib
import re
import shutil
import subprocess
import sys
import tempfile
from datetime import datetime, timezone
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

from archive_utils import extract_archive, verify_sha256_sidecar, write_sha256_sidecar, write_sha256sums
from package_cli import (
    PackagingError, WINDIVERT_RID, WINDIVERT_RUNTIME_FILES, reject_wintun_payload,
    require_windivert_payload, verify_binary_magic, verify_wintun_payload,
)
from release_schema import is_release_version


APP_BINARY = "TsubasaSharp.App.Avalonia"
APP_DISPLAY_NAME = "Tsubasa-Sharp"
BUNDLE_ID = "io.github.aloento.tsubasharp"
BUNDLE_NAME = "TsubasaSharp.app"
SUPPORTED_RIDS = ("win-x64", "win-arm64", "linux-x64", "linux-arm64", "osx-arm64")
BUILD_NUMBER_RE = re.compile(r"^[0-9]+(?:\.[0-9]+){0,2}$")
REPO_ROOT = Path(__file__).resolve().parents[2]
PACKAGING_DIR = REPO_ROOT / "packaging"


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


def verify_self_contained_publish(publish: Path) -> None:
    """Reject framework-dependent publish outputs for the GUI client."""
    configs = sorted(publish.glob("*.runtimeconfig.json"))
    if not configs:
        raise PackagingError("publish directory has no *.runtimeconfig.json; publish the GUI with --self-contained true")
    for config in configs:
        try:
            document = json.loads(config.read_text(encoding="utf-8"))
        except (OSError, ValueError) as exc:
            raise PackagingError(f"cannot read {config.name}: {exc}") from exc
        options = document.get("runtimeOptions") if isinstance(document, dict) else None
        if not isinstance(options, dict) or not options.get("includedFrameworks"):
            raise PackagingError(
                f"{config.name} is framework-dependent (runtimeOptions.includedFrameworks is absent); "
                "publish the GUI with --self-contained true"
            )


def _build_macos_app(publish: Path, app: Path, version: str, build_number: str) -> None:
    if sys.platform != "darwin":
        raise PackagingError("packaging TsubasaSharp.app requires a macOS host (codesign is only available there)")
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
    helper = macos / "gvisor-helper"
    if helper.is_file():
        helper.chmod(0o755)
    for library in macos.glob("*.dylib"):
        library.chmod(0o755)
    (contents / "Info.plist").write_bytes(make_info_plist(version, build_number))
    (contents / "PkgInfo").write_text("APPL????", encoding="ascii")
    _run(["codesign", "--force", "--deep", "--sign", "-", str(app)])
    verify = _run(["codesign", "--verify", "--deep", "--strict", "--verbose=2", str(app)])
    print("codesign: ad-hoc signature verified (" + (verify.stderr.strip().splitlines()[-1] if verify.stderr.strip() else "ok") + ")")


def _copy_installer(rid: str) -> list[str]:
    """Copy the platform install scripts and README into the stage root."""
    if rid.startswith("win-"):
        names = ("install.ps1", "uninstall.ps1", "README.txt")
        base = PACKAGING_DIR / "windows"
    elif rid.startswith("linux-"):
        names = ("install-desktop.sh", "uninstall-desktop.sh", "CLIENT-README.txt")
        base = PACKAGING_DIR / "linux"
    else:
        names = ("install.zsh", "uninstall.zsh", "README.txt")
        base = PACKAGING_DIR / "macos"
    return [str(base / name) for name in names]


def _stage_client(
    *, rid: str, stage: Path, publish: Path, cli_archive: Path | None, version: str, commit: str, build_number: str
) -> None:
    if rid.startswith("win-"):
        _copy_tree(publish, stage / "app")
        if cli_archive is None:
            raise PackagingError("a Windows client bundle needs --cli-archive (the matching server archive)")
        if cli_archive.name != f"tsubasa-sharp-{version}-{rid}.zip":
            raise PackagingError(f"Windows client bundle needs the matching server archive tsubasa-sharp-{version}-{rid}.zip, got {cli_archive.name}")
        extract_archive(cli_archive, stage / "cli")
        for source in _copy_installer(rid):
            shutil.copyfile(source, stage / Path(source).name)
        required = (
            "app/" + APP_BINARY + ".exe", "app/gvisor-helper.exe", "cli/tsubasa-sharp.exe", "cli/gvisor-helper.exe",
            "app/wintun.dll", "app/wintun/LICENSE.txt", "app/wintun/PROVENANCE.txt",
            "cli/wintun.dll", "cli/wintun/LICENSE.txt", "cli/wintun/PROVENANCE.txt",
            "install.ps1", "uninstall.ps1", "README.txt",
        )
        if rid == WINDIVERT_RID:
            required += tuple("app/" + name for name in WINDIVERT_RUNTIME_FILES)
            required += tuple("cli/" + name for name in WINDIVERT_RUNTIME_FILES)
    elif rid.startswith("linux-"):
        if cli_archive is None:
            raise PackagingError("a Linux client bundle needs --cli-archive (the matching server archive)")
        if cli_archive.name != f"tsubasa-sharp-{version}-{rid}.tar.gz":
            raise PackagingError(f"Linux client bundle needs the matching server archive tsubasa-sharp-{version}-{rid}.tar.gz, got {cli_archive.name}")
        _copy_tree(publish, stage)
        # The desktop GUI launches the CLI for the engine and for TUN capture, so the Linux root-layout
        # archive must carry the matching server archive in cli/ just like the Windows/macOS bundles.
        extract_archive(cli_archive, stage / "cli")
        sources = _copy_installer(rid)
        for source, target_name in zip(sources, ("install.sh", "uninstall.sh", "README.txt")):
            shutil.copyfile(source, stage / target_name)
            if target_name.endswith(".sh"):
                (stage / target_name).chmod(0o755)
        required = (APP_BINARY, "gvisor-helper", "cli/tsubasa-sharp", "cli/gvisor-helper", "install.sh", "uninstall.sh", "README.txt")
    else:
        if cli_archive is None:
            raise PackagingError("a macOS client bundle needs --cli-archive (the matching server archive)")
        if cli_archive.name != f"tsubasa-sharp-{version}-{rid}.tar.gz":
            raise PackagingError(f"macOS client bundle needs the matching server archive tsubasa-sharp-{version}-{rid}.tar.gz, got {cli_archive.name}")
        _build_macos_app(publish, stage / BUNDLE_NAME, version, build_number)
        extract_archive(cli_archive, stage / "cli")
        for source in _copy_installer(rid):
            target = stage / Path(source).name
            shutil.copyfile(source, target)
            if target.suffix == ".zsh":
                target.chmod(0o755)
        required = (
            "TsubasaSharp.app/Contents/Info.plist",
            "TsubasaSharp.app/Contents/MacOS/" + APP_BINARY,
            "TsubasaSharp.app/Contents/MacOS/gvisor-helper",
            "cli/tsubasa-sharp", "cli/gvisor-helper", "install.zsh", "uninstall.zsh", "README.txt",
        )
    for relative in required:
        if not (stage / relative).is_file():
            raise PackagingError(f"client bundle staging is missing {relative}")
    if rid in ("win-x64", "win-arm64"):
        verify_wintun_payload(stage / "app", rid)
        verify_wintun_payload(stage / "cli", rid)
    else:
        reject_wintun_payload(stage / "app", rid)
        reject_wintun_payload(stage / "cli", rid)
    if rid.startswith("linux-") or rid.startswith("osx-"):
        # Unix tar archives derive execute bits from the staged file modes. The GUI executable,
        # the CLI and the helpers may arrive from artifact storage without them; restore all four.
        if rid.startswith("linux-"):
            executables = [APP_BINARY, "cli/tsubasa-sharp", "gvisor-helper", "cli/gvisor-helper"]
        else:
            macos_app = "Contents/MacOS"
            executables = [
                f"{BUNDLE_NAME}/{macos_app}/{APP_BINARY}", "cli/tsubasa-sharp",
                f"{BUNDLE_NAME}/{macos_app}/gvisor-helper", "cli/gvisor-helper",
            ]
        for relative in executables:
            (stage / relative).chmod(0o755)
    cli_version = stage / "cli" / "VERSION"
    if cli_version.is_file() and cli_version.read_text(encoding="utf-8").strip() != version:
        raise PackagingError("the bundled CLI archive has a different VERSION than the client archive")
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


def package_desktop(
    *,
    rid: str,
    version: str,
    publish_dir: str | Path,
    output_dir: str | Path,
    commit: str = "unknown",
    build_number: str = "1",
    cli_archive: str | Path | None = None,
) -> Path:
    if rid not in SUPPORTED_RIDS:
        supported_rids = ", ".join(SUPPORTED_RIDS)
        raise PackagingError(f"unsupported desktop RID {rid!r}; supported: {supported_rids}")
    if not is_release_version(version):
        raise PackagingError(f"version must be strict SemVer without build metadata and at most 64 characters: {version!r}")
    if not BUILD_NUMBER_RE.fullmatch(build_number):
        raise PackagingError("build number must be digits optionally separated by up to two dots")
    if rid.startswith("osx-") and sys.platform != "darwin":
        raise PackagingError("packaging TsubasaSharp.app requires a macOS host (codesign and ditto are only available there)")
    publish = Path(publish_dir)
    if not publish.is_dir():
        raise PackagingError(f"publish directory does not exist: {publish}")
    main_name = APP_BINARY + (".exe" if rid.startswith("win-") else "")
    main_binary = publish / main_name
    if not main_binary.is_file():
        raise PackagingError(f"publish directory does not contain {main_name}")
    verify_binary_magic(main_binary, rid)
    verify_self_contained_publish(publish)
    helper_name = "gvisor-helper.exe" if rid.startswith("win-") else "gvisor-helper"
    if not (publish / helper_name).is_file():
        raise PackagingError(
            f"desktop publish output is missing the gVisor netstack helper ({helper_name}); "
            f"the app build must copy native/{rid}/{helper_name} next to the app"
        )
    require_windivert_payload(publish, rid)
    cli_path: Path | None = None
    if cli_archive is not None:
        cli_path = Path(cli_archive)
        if cli_path.is_symlink() or not cli_path.is_file():
            raise PackagingError(f"CLI archive does not exist: {cli_path}")
    out = Path(output_dir)
    out.mkdir(parents=True, exist_ok=True)
    extension = "zip" if rid.startswith("win-") else "tar.gz"
    archive = out / f"tsubasa-sharp-client-{version}-{rid}.{extension}"
    from archive_utils import make_tar_gz_from_dir, make_zip_from_dir
    with tempfile.TemporaryDirectory(prefix="tsubasa-desktop-package-", dir=str(out)) as temporary:
        stage = Path(temporary) / "payload"
        stage.mkdir()
        _stage_client(
            rid=rid, stage=stage, publish=publish, cli_archive=cli_path,
            version=version, commit=commit, build_number=build_number,
        )
        if extension == "zip":
            make_zip_from_dir(stage, archive)
        else:
            make_tar_gz_from_dir(stage, archive)
    digest = write_sha256_sidecar(archive)
    verify_sha256_sidecar(archive)
    print(f"packaged client: {archive} sha256={digest}")
    return archive


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--rid", required=True, choices=SUPPORTED_RIDS)
    parser.add_argument("--version", required=True)
    parser.add_argument("--publish-dir", required=True)
    parser.add_argument("--output-dir", required=True)
    parser.add_argument("--commit", default="unknown")
    parser.add_argument("--build-number", default="1", help="CFBundleVersion for the macOS app bundle (default: 1)")
    parser.add_argument("--cli-archive", default=None, help="matching NativeAOT server archive (required for win-* and osx-*)")
    args = parser.parse_args(argv)
    try:
        package_desktop(
            rid=args.rid, version=args.version, publish_dir=args.publish_dir,
            output_dir=args.output_dir, commit=args.commit, build_number=args.build_number,
            cli_archive=args.cli_archive,
        )
    except (OSError, PackagingError, ValueError) as exc:
        print(f"package desktop: FAIL: {exc}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
