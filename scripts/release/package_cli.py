#!/usr/bin/env python3
"""Package a published CLI directory as a versioned archive with a .sha256 sidecar.

Output layout (flat archive root): tsubasa-sharp[.exe] (renamed from the .NET
publish output), all other publish files, VERSION, BUILD-INFO.txt and SHA256SUMS.
Windows builds use zip; other platforms use tar.gz. Archive names match
packaging/linux/build-release.sh: tsubasa-sharp-<version>-<rid>.<ext>.

--extra-file NAME=PATH copies an additional regular file into the archive root
(for example the Windows server install/uninstall scripts and README.txt).
"""
from __future__ import annotations

import argparse
import shutil
import sys
import tempfile
from datetime import datetime, timezone
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

from archive_utils import ArchiveError, make_tar_gz_from_dir, make_zip_from_dir, verify_sha256_sidecar, write_sha256_sidecar, write_sha256sums
from release_schema import SchemaError, is_release_version, validate_runtime_identifier
from smoke_archive import SmokeError, smoke_cli_archive


class PackagingError(RuntimeError):
    pass


WINDIVERT_RID = "win-x64"
WINDIVERT_RUNTIME_FILES = ("WinDivert.dll", "WinDivert64.sys", "LICENSE.WinDivert", "NOTICE.WinDivert")
_PE32_PLUS_MACHINE_AMD64 = 0x8664


def _pe_machine(path: Path) -> int | None:
    """Return the COFF machine field for a PE image, or None for a truncated/invalid header."""
    try:
        with path.open("rb") as handle:
            dos = handle.read(0x40)
            if len(dos) < 0x40 or dos[:2] != b"MZ":
                return None
            pe_offset = int.from_bytes(dos[0x3c:0x40], "little")
            if pe_offset < 0x40 or pe_offset > 16 * 1024 * 1024:
                return None
            handle.seek(pe_offset)
            header = handle.read(6)
    except OSError:
        return None
    if len(header) != 6 or header[:4] != b"PE\0\0":
        return None
    return int.from_bytes(header[4:6], "little")


def require_windivert_payload(publish_dir: Path, rid: str) -> None:
    """Require the signed-driver payload beside win-x64 executables that support fake-TCP."""
    if rid != WINDIVERT_RID:
        return
    missing: list[str] = []
    for name in WINDIVERT_RUNTIME_FILES:
        path = publish_dir / name
        if path.is_symlink() or not path.is_file():
            missing.append(name)
        elif path.stat().st_size == 0:
            raise PackagingError(f"win-x64 publish output has an empty WinDivert runtime file: {name}")
    if missing:
        raise PackagingError(
            "win-x64 publish output is missing the WinDivert fake-TCP runtime payload: "
            + ", ".join(missing)
        )
    for name in ("WinDivert.dll", "WinDivert64.sys"):
        path = publish_dir / name
        verify_binary_magic(path, rid)
        if _pe_machine(path) != _PE32_PLUS_MACHINE_AMD64:
            raise PackagingError(f"{name} is not a Windows x64 PE image for win-x64")


def cli_candidates(rid: str) -> tuple[str, ...]:
    if rid.startswith("win-"):
        return ("tsubasa-sharp.exe", "TsubasaSharp.Cli.exe")
    return ("tsubasa-sharp", "TsubasaSharp.Cli")


def verify_binary_magic(path: Path, rid: str) -> None:
    magic = path.read_bytes()[:4]
    if rid.startswith("win-"):
        ok, wanted = magic[:2] == b"MZ", "PE (MZ)"
    elif rid.startswith("linux-"):
        ok, wanted = magic == b"\x7fELF", "ELF"
    elif rid.startswith("osx-"):
        ok, wanted = magic in (b"\xcf\xfa\xed\xfe", b"\xfe\xed\xfa\xcf", b"\xce\xfa\xed\xfe", b"\xca\xfe\xba\xbe", b"\xbe\xba\xfe\xca"), "Mach-O"
    else:
        raise PackagingError(f"unsupported RID family: {rid}")
    if not ok:
        raise PackagingError(f"{path.name} is not a native {wanted} binary for {rid} (magic {magic.hex()})")


def _copy_publish_files(publish_dir: Path, stage_dir: Path, rid: str) -> tuple[str, str]:
    candidates = cli_candidates(rid)
    source_main = next((publish_dir / name for name in candidates if (publish_dir / name).is_file()), None)
    if source_main is None:
        raise PackagingError(f"publish directory has no CLI executable (looked for {candidates}): {publish_dir}")
    verify_binary_magic(source_main, rid)
    if source_main.stat().st_size == 0:
        raise PackagingError(f"published CLI executable is empty: {source_main.name}")
    require_windivert_payload(publish_dir, rid)
    destination_name = "tsubasa-sharp.exe" if rid.startswith("win-") else "tsubasa-sharp"
    for item in sorted(publish_dir.rglob("*")):
        if item.is_symlink():
            raise PackagingError(f"symbolic links in publish output are not supported: {item.relative_to(publish_dir)}")
        if item.is_dir():
            (stage_dir / item.relative_to(publish_dir)).mkdir(parents=True, exist_ok=True)
            continue
        if not item.is_file():
            raise PackagingError(f"special files in publish output are not supported: {item.relative_to(publish_dir)}")
        if item == source_main:
            continue
        target = stage_dir / item.relative_to(publish_dir)
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(item, target)
    target_main = stage_dir / destination_name
    if target_main.exists():
        raise PackagingError(f"publish output already contains a file named {destination_name}")
    shutil.copy2(source_main, target_main)
    if not rid.startswith("win-"):
        target_main.chmod(0o755)
        # Archive permissions come from the staged file mode. Do not rely on the publish directory
        # keeping execute bits: downloaded CI artifacts are unpacked by a different host tool.
        helper = stage_dir / "gvisor-helper"
        if helper.is_file():
            helper.chmod(0o755)
    return source_main.name, destination_name


def package_cli(
    *,
    rid: str,
    version: str,
    publish_dir: str | Path,
    output_dir: str | Path,
    commit: str = "unknown",
    smoke: bool = False,
    extra_files: dict[str, str | Path] | None = None,
) -> Path:
    validate_runtime_identifier(rid, "rid")
    if not is_release_version(version):
        raise PackagingError(f"version must be strict SemVer without build metadata and at most 64 characters: {version!r}")
    publish = Path(publish_dir)
    if not publish.is_dir():
        raise PackagingError(f"publish directory does not exist: {publish}")
    out = Path(output_dir)
    out.mkdir(parents=True, exist_ok=True)
    extension = "zip" if rid.startswith("win-") else "tar.gz"
    archive = out / f"tsubasa-sharp-{version}-{rid}.{extension}"
    with tempfile.TemporaryDirectory(prefix="tsubasa-cli-package-", dir=str(out)) as temporary:
        stage = Path(temporary) / "payload"
        stage.mkdir()
        source_name, destination_name = _copy_publish_files(publish, stage, rid)
        for name, source in (extra_files or {}).items():
            if "/" in name or "\\" in name or name in ("", ".", ".."):
                raise PackagingError(f"extra file name must be a plain file name: {name!r}")
            source_path = Path(source)
            if source_path.is_symlink() or not source_path.is_file():
                raise PackagingError(f"extra file source is not a regular file: {source_path}")
            target = stage / name
            if target.exists():
                raise PackagingError(f"extra file would overwrite an archive member: {name}")
            shutil.copyfile(source_path, target)
            if name.endswith((".sh", ".zsh")):
                target.chmod(0o755)
        (stage / "VERSION").write_text(version + "\n", encoding="utf-8", newline="\n")
        packaged_at = datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
        (stage / "BUILD-INFO.txt").write_text(
            "\n".join([
                "kind=cli",
                "runtime=NativeAOT",
                f"rid={rid}",
                f"version={version}",
                f"commit={commit}",
                f"packagedAt={packaged_at}",
                f"sourceExecutable={source_name}",
                f"archiveExecutable={destination_name}",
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
    print(f"packaged CLI: {archive} sha256={digest}")
    if smoke:
        print("cli archive smoke: " + smoke_cli_archive(archive, rid, version))
    return archive


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--rid", required=True)
    parser.add_argument("--version", required=True)
    parser.add_argument("--publish-dir", required=True)
    parser.add_argument("--output-dir", required=True)
    parser.add_argument("--commit", default="unknown")
    parser.add_argument("--smoke", action="store_true", help="extract the final archive and run --help plus --version --json")
    parser.add_argument(
        "--extra-file", action="append", default=[], metavar="NAME=PATH",
        help="copy an additional file into the archive root (repeatable)",
    )
    args = parser.parse_args(argv)
    extra_files: dict[str, str] = {}
    for item in args.extra_file:
        name, separator, source = item.partition("=")
        if not separator or not name or not source:
            parser.error(f"--extra-file expects NAME=PATH, got {item!r}")
        extra_files[name] = source
    try:
        package_cli(
            rid=args.rid, version=args.version, publish_dir=args.publish_dir,
            output_dir=args.output_dir, commit=args.commit, smoke=args.smoke,
            extra_files=extra_files,
        )
    except (OSError, ArchiveError, SchemaError, PackagingError, SmokeError, ValueError) as exc:
        print(f"package CLI: FAIL: {exc}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
