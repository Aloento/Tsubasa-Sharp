"""Checksum, deterministic archive and safe-extraction helpers for release tooling."""
from __future__ import annotations

import hashlib
import os
import re
import shutil
import stat
import tarfile
import tempfile
import zipfile
from pathlib import Path
from typing import Iterable

from release_schema import SchemaError, validate_relative_path


class ArchiveError(ValueError):
    """Raised for malformed archives, unsafe members, or checksum mismatches."""


_SIDECAR_RE = re.compile(r"^([0-9a-f]{64})  (.+)$")


def sha256_file(path: str | Path) -> str:
    digest = hashlib.sha256()
    with open(path, "rb") as handle:
        for chunk in iter(lambda: handle.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def sha256_bytes(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def write_sha256_sidecar(file_path: str | Path) -> str:
    """Write <file>.sha256 as "<digest>  <basename>" (two spaces) and return the digest."""
    path = Path(file_path)
    digest = sha256_file(path)
    Path(str(path) + ".sha256").write_text(f"{digest}  {path.name}\n", encoding="utf-8", newline="\n")
    return digest


def read_sha256_sidecar(sidecar_path: str | Path) -> tuple[str, str]:
    text = Path(sidecar_path).read_text(encoding="utf-8")
    lines = text.splitlines()
    if len(lines) != 1:
        raise ArchiveError(f"checksum sidecar must contain exactly one line: {sidecar_path}")
    match = _SIDECAR_RE.fullmatch(lines[0])
    if not match:
        raise ArchiveError(f"checksum sidecar has an invalid format: {sidecar_path}")
    return match.group(1), match.group(2)


def verify_sha256_sidecar(file_path: str | Path) -> str:
    """Verify <file>.sha256 names the file and matches its actual SHA-256."""
    path = Path(file_path)
    sidecar = Path(str(path) + ".sha256")
    if not sidecar.is_file():
        raise ArchiveError(f"missing checksum sidecar: {sidecar}")
    expected, named = read_sha256_sidecar(sidecar)
    if named != path.name:
        raise ArchiveError(f"checksum sidecar names {named!r} but expected {path.name!r}")
    actual = sha256_file(path)
    if actual != expected:
        raise ArchiveError(f"SHA-256 mismatch for {path.name}: sidecar says {expected}, file is {actual}")
    return actual


def _archive_member_name(name: str, *, directory: bool = False) -> str:
    candidate = name[:-1] if directory and name.endswith("/") else name
    if not candidate or candidate.startswith("/") or "\\" in candidate or ":" in candidate:
        raise ArchiveError(f"unsafe archive member name: {name!r}")
    try:
        return validate_relative_path(candidate, "archive member")
    except SchemaError as exc:
        raise ArchiveError(f"unsafe archive member {name!r}: {exc}") from exc


def _member_permissions(source_mode: int) -> int:
    return 0o755 if source_mode & 0o111 else 0o644


def safe_extract_zip(archive: str | Path, dest_dir: str | Path) -> list[Path]:
    """Extract a zip without traversal, symlinks, devices, or duplicate members."""
    destination = Path(dest_dir)
    destination.mkdir(parents=True, exist_ok=True)
    extracted: list[Path] = []
    seen: set[str] = set()
    with zipfile.ZipFile(archive) as bundle:
        for info in bundle.infolist():
            is_dir = info.is_dir() or info.filename.endswith("/")
            rel = _archive_member_name(info.filename, directory=is_dir)
            if rel in seen:
                raise ArchiveError(f"duplicate archive member: {rel}")
            seen.add(rel)
            mode = (info.external_attr >> 16) & 0xFFFF
            file_type = stat.S_IFMT(mode)
            target = destination / rel
            if is_dir or file_type == stat.S_IFDIR:
                target.mkdir(parents=True, exist_ok=True)
                continue
            if file_type not in (0, stat.S_IFREG):
                raise ArchiveError(f"special files (symlinks, devices) are not allowed in archives: {info.filename!r}")
            target.parent.mkdir(parents=True, exist_ok=True)
            with bundle.open(info, "r") as source, open(target, "wb") as output:
                shutil.copyfileobj(source, output, 1024 * 1024)
            os.chmod(target, 0o755 if mode & 0o111 else 0o644)
            extracted.append(target)
    return extracted


def safe_extract_tar(archive: str | Path, dest_dir: str | Path) -> list[Path]:
    """Extract a tar(.gz) archive allowing only regular files and directories."""
    destination = Path(dest_dir)
    destination.mkdir(parents=True, exist_ok=True)
    extracted: list[Path] = []
    seen: set[str] = set()
    with tarfile.open(archive, "r:*") as bundle:
        for member in bundle:
            if member.isdir():
                rel = _archive_member_name(member.name, directory=True)
                if rel not in seen:
                    seen.add(rel)
                    (destination / rel).mkdir(parents=True, exist_ok=True)
                continue
            if not member.isfile():
                raise ArchiveError(f"special files (symlinks, hardlinks, devices) are not allowed in archives: {member.name!r}")
            rel = _archive_member_name(member.name)
            if rel in seen:
                raise ArchiveError(f"duplicate archive member: {rel}")
            seen.add(rel)
            source = bundle.extractfile(member)
            if source is None:
                raise ArchiveError(f"unable to read archive member: {member.name!r}")
            target = destination / rel
            target.parent.mkdir(parents=True, exist_ok=True)
            with source, open(target, "wb") as output:
                shutil.copyfileobj(source, output, 1024 * 1024)
            os.chmod(target, _member_permissions(member.mode))
            extracted.append(target)
    return extracted


def extract_archive(archive: str | Path, dest_dir: str | Path) -> list[Path]:
    name = str(archive).lower()
    if name.endswith(".zip"):
        return safe_extract_zip(archive, dest_dir)
    if name.endswith((".tar.gz", ".tgz")):
        return safe_extract_tar(archive, dest_dir)
    raise ArchiveError(f"unsupported archive suffix: {archive}")


def _release_files(root: str | Path) -> list[tuple[str, Path, int]]:
    base = Path(root)
    found: list[tuple[str, Path, int]] = []
    for dirpath, dirnames, filenames in os.walk(base, followlinks=False):
        dirnames.sort()
        filenames.sort()
        for dirname in dirnames:
            candidate = Path(dirpath) / dirname
            if candidate.is_symlink():
                raise ArchiveError(f"symbolic links are not supported in release archives: {candidate}")
        for filename in filenames:
            candidate = Path(dirpath) / filename
            if candidate.is_symlink():
                raise ArchiveError(f"symbolic links are not supported in release archives: {candidate}")
            if not candidate.is_file():
                raise ArchiveError(f"special files are not supported in release archives: {candidate}")
            rel = candidate.relative_to(base).as_posix()
            mode = _member_permissions(stat.S_IMODE(candidate.stat().st_mode))
            found.append((rel, candidate, mode))
    found.sort(key=lambda item: item[0])
    return found


def _temporary_sibling(output: Path) -> Path:
    output.parent.mkdir(parents=True, exist_ok=True)
    handle, name = tempfile.mkstemp(prefix="." + output.name + ".", suffix=".tmp", dir=str(output.parent))
    os.close(handle)
    return Path(name)


def make_zip_from_dir(src_dir: str | Path, output_path: str | Path, *, prefix: str = "") -> list[str]:
    """Zip all regular files under src_dir using normalized POSIX names and modes."""
    root = Path(src_dir)
    output = Path(output_path)
    if prefix and not prefix.endswith("/"):
        raise ArchiveError("zip prefix must end with a slash")
    if prefix:
        validate_relative_path(prefix[:-1], "archive prefix")
    files = _release_files(root)
    if not files:
        raise ArchiveError(f"refusing to create an empty archive from {root}")
    temporary = _temporary_sibling(output)
    try:
        with zipfile.ZipFile(temporary, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=9) as bundle:
            for rel, path, mode in files:
                info = zipfile.ZipInfo(prefix + rel, date_time=(1980, 1, 1, 0, 0, 0))
                info.create_system = 3
                info.external_attr = ((stat.S_IFREG | mode) & 0xFFFF) << 16
                info.compress_type = zipfile.ZIP_DEFLATED
                with open(path, "rb") as source, bundle.open(info, "w") as target:
                    shutil.copyfileobj(source, target, 1024 * 1024)
        os.replace(temporary, output)
    finally:
        temporary.unlink(missing_ok=True)
    return [rel for rel, _, _ in files]


def make_tar_gz_from_dir(src_dir: str | Path, output_path: str | Path) -> list[str]:
    """Create a tar.gz of all regular files under src_dir (no wrapper directory)."""
    root = Path(src_dir)
    output = Path(output_path)
    files = _release_files(root)
    if not files:
        raise ArchiveError(f"refusing to create an empty archive from {root}")
    temporary = _temporary_sibling(output)
    try:
        with tarfile.open(temporary, "w:gz", format=tarfile.PAX_FORMAT) as bundle:
            for rel, path, mode in files:
                info = tarfile.TarInfo(rel)
                info.size = path.stat().st_size
                info.mode = mode
                info.mtime = 0
                info.uid = 0
                info.gid = 0
                info.uname = ""
                info.gname = ""
                with open(path, "rb") as source:
                    bundle.addfile(info, source)
        os.replace(temporary, output)
    finally:
        temporary.unlink(missing_ok=True)
    return [rel for rel, _, _ in files]


def write_sha256sums(root: str | Path, output_name: str = "SHA256SUMS", *, exclude: Iterable[str] = ()) -> int:
    """Write SHA-256 lines for every file under root except output_name and excluded top-level names."""
    base = Path(root)
    skipped = {output_name, *exclude}
    lines: list[str] = []
    for rel, path, _ in _release_files(base):
        if rel in skipped:
            continue
        lines.append(f"{sha256_file(path)}  {rel}")
    (base / output_name).write_text("\n".join(lines) + "\n", encoding="utf-8", newline="\n")
    return len(lines)


def verify_sha256sums(root: str | Path, checksum_name: str = "SHA256SUMS") -> dict[str, str]:
    """Verify every entry of a SHA256SUMS file below root; return relative name -> digest."""
    base = Path(root)
    checksum_path = base / checksum_name
    verified: dict[str, str] = {}
    for line_number, line in enumerate(checksum_path.read_text(encoding="utf-8").splitlines(), start=1):
        match = _SIDECAR_RE.fullmatch(line)
        if not match:
            raise ArchiveError(f"{checksum_name}:{line_number} has an invalid format")
        digest, rel = match.groups()
        try:
            rel = validate_relative_path(rel, f"{checksum_name}:{line_number}")
        except SchemaError as exc:
            raise ArchiveError(str(exc)) from exc
        if rel in verified:
            raise ArchiveError(f"{checksum_name} lists {rel} more than once")
        path = base / rel
        if not path.is_file() or path.is_symlink():
            raise ArchiveError(f"{checksum_name} references a missing or non-regular file: {rel}")
        actual = sha256_file(path)
        if actual != digest:
            raise ArchiveError(f"SHA-256 mismatch for {rel}: expected {digest}, got {actual}")
        verified[rel] = digest
    return verified

