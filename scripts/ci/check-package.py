#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Static checks for the Tsubasa-Sharp Linux server packaging slice.

Run from anywhere; the package directory defaults to packaging/linux in this
repository:

    python3 scripts/ci/check-package.py
    python3 scripts/ci/check-package.py --package-dir /path/to/package

The checker never executes package scripts. It validates required files, LF
line endings, bash shebangs and 'bash -n' syntax (when bash is available), the
systemd hardening baseline and ExecStart contract, shared installed paths, and
obvious secret-like or private-network literals. Exit status is 0 on success
and 1 when any finding is reported. 'bash -n' is reported as skipped when no
bash executable is on PATH.
"""
from __future__ import annotations

import argparse
import os
import re
import shlex
import shutil
import subprocess
import sys
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[2]
DEFAULT_PACKAGE_DIR = REPO_ROOT / "packaging" / "linux"

REQUIRED_FILES = (
    "INSTALL.txt",
    "build-release.sh",
    "install.sh",
    "tsubasa-sharp.service",
    "uninstall.sh",
)
REQUIRED_SCRIPTS = ("build-release.sh", "install.sh", "uninstall.sh")

BIN_DIR_REL = "/usr/local/lib/tsubasa-sharp"
BIN_REL = "/usr/local/lib/tsubasa-sharp/tsubasa-sharp"
UNINSTALL_REL = "/usr/local/lib/tsubasa-sharp/uninstall.sh"
LINK_REL = "/usr/local/bin/tsubasa-sharp"
UNIT_FILE_NAME = "tsubasa-sharp.service"
UNIT_REL = "/etc/systemd/system/tsubasa-sharp.service"
CONFIG_DIR_REL = "/etc/tsubasa-sharp"
CONFIG_REL = "/etc/tsubasa-sharp/server.json"
STATE_DIR_REL = "/run/tsubasa-sharp"
STATE_REL = "/run/tsubasa-sharp/status.json"
PROJECT_REL = "src/TsubasaSharp.Cli/TsubasaSharp.Cli.csproj"

EXPECTED_EXEC_TOKENS = [
    LINK_REL,
    "serve",
    "--config",
    CONFIG_REL,
    "--state-file",
    STATE_REL,
]
EXPECTED_EXEC_START = " ".join(EXPECTED_EXEC_TOKENS)

SHEBANG_RE = re.compile(r"^#!\s*(?:/usr/bin/env\s+bash|/bin/bash)(?:\s|$)")

# Hardening directives that must appear exactly once with exactly this value in
# [Service]. TimeoutStopSec and RestartSec are checked separately as durations.
UNIT_SINGLE = {
    "Type": "simple",
    "WorkingDirectory": "/",
    "RuntimeDirectory": "tsubasa-sharp",
    "RuntimeDirectoryMode": "0700",
    "UMask": "0077",
    "Restart": "on-failure",
    "StandardOutput": "journal",
    "StandardError": "journal",
    "SyslogIdentifier": "tsubasa-sharp",
    "NoNewPrivileges": "yes",
    "ProtectSystem": "strict",
    "ProtectHome": "yes",
    "PrivateTmp": "yes",
    "PrivateDevices": "yes",
    "ProtectKernelTunables": "yes",
    "ProtectKernelModules": "yes",
    "ProtectKernelLogs": "yes",
    "ProtectControlGroups": "yes",
    "ProtectClock": "yes",
    "ProtectHostname": "yes",
    "RestrictNamespaces": "yes",
    "LockPersonality": "yes",
    "MemoryDenyWriteExecute": "yes",
    "RestrictRealtime": "yes",
    "RestrictSUIDSGID": "yes",
    "SystemCallArchitectures": "native",
}
UNIT_DURATION_UPPER_BOUNDS = {"RestartSec": 300.0, "TimeoutStopSec": 120.0}

# Installed paths and commands that every script/document must keep in sync.
REQUIRED_LITERALS = {
    "install.sh": (
        BIN_DIR_REL,
        BIN_REL,
        UNINSTALL_REL,
        LINK_REL,
        UNIT_REL,
        CONFIG_DIR_REL,
        CONFIG_REL,
        "SHA256SUMS",
        "daemon-reload",
        "setup server --port 443",
    ),
    "uninstall.sh": (
        BIN_DIR_REL,
        BIN_REL,
        UNINSTALL_REL,
        LINK_REL,
        UNIT_REL,
        CONFIG_DIR_REL,
        "systemctl",
        "daemon-reload",
        "--purge",
        "--root",
    ),
    "build-release.sh": (
        PROJECT_REL,
        "-c Release",
        "--self-contained true",
        "-p:PublishAot=true",
        "SHA256SUMS",
        "install.sh",
        "uninstall.sh",
        "tsubasa-sharp.service",
        "INSTALL.txt",
        "artifacts/linux",
    ),
    "INSTALL.txt": (
        "install.sh",
        "uninstall.sh",
        "tsubasa-sharp.service",
        "journalctl",
        "systemctl status",
        "systemctl enable --now",
        "setup server --port 443",
        "--purge",
        "SHA256SUMS",
    ),
}

# Loopback (127.0.0.0/8, ::1) and the unspecified wildcard (0.0.0.0, ::) are
# intentionally allowed: CLI examples legitimately use them. Everything below
# is a private, link-local or carrier-grade-NAT range, or a private hostname.
PRIVATE_PATTERNS = [
    ("IPv4 10/8", re.compile(r"(?<![\d.])10\.(?:\d{1,3}\.){2}\d{1,3}(?![\d.])")),
    ("IPv4 172.16/12", re.compile(r"(?<![\d.])172\.(?:1[6-9]|2\d|3[01])\.\d{1,3}\.\d{1,3}(?![\d.])")),
    ("IPv4 192.168/16", re.compile(r"(?<![\d.])192\.168\.\d{1,3}\.\d{1,3}(?![\d.])")),
    ("IPv4 169.254/16", re.compile(r"(?<![\d.])169\.254\.\d{1,3}\.\d{1,3}(?![\d.])")),
    ("IPv4 100.64/10", re.compile(r"(?<![\d.])100\.(?:6[4-9]|[7-9]\d|1[01]\d|12[0-7])\.\d{1,3}\.\d{1,3}(?![\d.])")),
    ("IPv6 unique-local", re.compile(r"(?i)(?<![0-9a-f:])f[cd][0-9a-f]{2}:[0-9a-f:]{2,}")),
    ("IPv6 link-local", re.compile(r"(?i)(?<![0-9a-f:])fe[89ab][0-9a-f]:[0-9a-f:]{2,}")),
    ("private hostname", re.compile(r"(?i)\b[a-z0-9-]+(?:\.[a-z0-9-]+)*\.(?:local|internal|intranet|lan|corp|home)\b")),
]

SECRET_PATTERNS = [
    ("private key block", re.compile(r"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----")),
    ("GitHub token", re.compile(r"\bgh[pousr]_[A-Za-z0-9]{20,}\b")),
    ("AWS access key", re.compile(r"\bAKIA[0-9A-Z]{16}\b")),
    ("Google API key", re.compile(r"\bAIza[0-9A-Za-z_-]{35}\b")),
    ("Slack token", re.compile(r"\bxox[baprs]-[A-Za-z0-9-]{10,}\b")),
    ("JWT", re.compile(r"\beyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\b")),
    (
        "credential literal assignment",
        re.compile(
            r"(?i)\b(?:password|passwd|secret|client[_-]?secret|api[_-]?key|access[_-]?token|auth[_-]?token|token)\b"
            r"\s*(?:=|:=|:)\s*[\"'][^\"'\s]{3,}[\"']"
        ),
    ),
    (
        "credential literal flag",
        re.compile(r"(?i)--password(?:=|\s+)(?!<|\[|\$|[\"'])[\"']?[A-Za-z0-9][A-Za-z0-9_@.-]{3,}"),
    ),
]

_DURATION_UNITS = {
    "us": 1e-6, "usec": 1e-6, "usecs": 1e-6,
    "ms": 1e-3, "msec": 1e-3, "msecs": 1e-3,
    "s": 1.0, "sec": 1.0, "secs": 1.0, "second": 1.0, "seconds": 1.0,
    "m": 60.0, "min": 60.0, "mins": 60.0, "minute": 60.0, "minutes": 60.0,
    "h": 3600.0, "hr": 3600.0, "hour": 3600.0, "hours": 3600.0,
}
_DURATION_RE = re.compile(r"\s*(\d+(?:\.\d+)?)\s*([A-Za-z]+)")


class Findings:
    def __init__(self) -> None:
        self.errors: list[str] = []
        self.skips: list[str] = []

    def error(self, message: str) -> None:
        self.errors.append(message)

    def skip(self, message: str) -> None:
        self.skips.append(message)


def parse_duration_seconds(value: str) -> float | None:
    """Parse a simple systemd time span (15s, 1min 30s, 500ms, bare seconds)."""
    text = value.strip()
    if not text:
        return None
    if re.fullmatch(r"\d+", text):
        return float(int(text))
    total = 0.0
    position = 0
    for match in _DURATION_RE.finditer(text):
        if match.start() != position:
            return None
        unit = match.group(2).lower()
        if unit not in _DURATION_UNITS:
            return None
        total += float(match.group(1)) * _DURATION_UNITS[unit]
        position = match.end()
    if position != len(text) or total <= 0:
        return None
    return total


def parse_unit(text: str) -> tuple[dict[str, list[tuple[str, str, int]]], list[tuple[int, str]]]:
    """Parse a systemd unit into section -> [(key, value, line)] with continuations."""
    sections: dict[str, list[tuple[str, str, int]]] = {}
    problems: list[tuple[int, str]] = []
    current: str | None = None
    buffer = ""
    start_line = 0
    for lineno, raw in enumerate(text.splitlines(), 1):
        stripped = raw.strip()
        if not buffer:
            if not stripped or stripped.startswith(("#", ";")):
                continue
            start_line = lineno
        if stripped.endswith("\\"):
            piece = stripped[:-1].rstrip()
            buffer = (buffer + " " + piece).strip() if buffer else piece
            continue
        line = (buffer + " " + stripped).strip() if buffer else stripped
        buffer = ""
        if line.startswith("[") and line.endswith("]"):
            name = line[1:-1].strip()
            if not name:
                problems.append((start_line, "empty section name"))
                current = None
            else:
                current = name
                sections.setdefault(current, [])
            continue
        if current is None:
            problems.append((start_line, "directive outside a section: " + line[:60]))
            continue
        if "=" not in line:
            problems.append((start_line, "line is not Key=Value: " + line[:60]))
            continue
        key, value = line.split("=", 1)
        key = key.strip()
        value = value.strip()
        if not key:
            problems.append((start_line, "empty directive name"))
            continue
        sections[current].append((key, value, start_line))
    if buffer:
        problems.append((start_line, "unterminated line continuation"))
    return sections, problems


def check_required(package_dir: Path, chk: Findings) -> None:
    for name in REQUIRED_FILES:
        path = package_dir / name
        if not path.is_file():
            chk.error("missing required file: " + name)
        elif path.stat().st_size == 0:
            chk.error("required file is empty: " + name)


def load_texts(files: list[Path], root: Path, chk: Findings) -> dict[Path, str]:
    texts: dict[Path, str] = {}
    for path in files:
        rel = path.relative_to(root).as_posix()
        try:
            raw = path.read_bytes()
        except OSError as exc:
            chk.error(f"{rel}: could not read ({exc.strerror or exc})")
            continue
        if b"\r" in raw:
            chk.error(f"{rel}: contains CR bytes; package files must use LF line endings")
        try:
            texts[path] = raw.decode("utf-8")
        except UnicodeDecodeError as exc:
            chk.error(f"{rel}: not valid UTF-8 (byte {exc.start}: {exc.reason})")
    return texts


def check_scripts(package_dir: Path, texts: dict[Path, str], chk: Findings) -> str | None:
    before = len(chk.errors)
    scripts = sorted(path for path in texts if path.suffix == ".sh")
    if not scripts:
        return None
    for path in scripts:
        text = texts[path]
        first_line = text.splitlines()[0] if text.splitlines() else ""
        if not SHEBANG_RE.match(first_line):
            chk.error(path.name + ": first line must be a bash shebang (#!/usr/bin/env bash or #!/bin/bash)")
    for name in REQUIRED_SCRIPTS:
        if not (package_dir / name).is_file():
            chk.error("missing required shell script: " + name)

    bash = shutil.which("bash")
    if bash is None:
        chk.skip("bash not found on PATH; bash -n skipped for " + str(len(scripts)) + " script(s)")
        return f"{len(scripts)} bash script(s): shebang checked, syntax check skipped" if len(chk.errors) == before else None

    env = dict(os.environ)
    env["LC_ALL"] = "C"
    checked = 0
    for path in scripts:
        try:
            completed = subprocess.run(
                [bash, "-n", path.as_posix()],
                capture_output=True,
                text=True,
                encoding="utf-8",
                errors="replace",
                timeout=30,
                env=env,
            )
        except (OSError, subprocess.TimeoutExpired) as exc:
            chk.error(f"{path.name}: bash -n could not complete ({exc})")
            continue
        if completed.returncode != 0:
            detail = " | ".join(
                line.strip() for line in (completed.stderr or completed.stdout or "").splitlines()[:3]
            ) or f"exit {completed.returncode}"
            chk.error(f"{path.name}: bash -n failed: {detail}")
        else:
            checked += 1
    if len(chk.errors) != before:
        return None
    return f"{checked} bash script(s): shebang and bash -n passed"


def check_unit(text: str, chk: Findings) -> str | None:
    before = len(chk.errors)
    sections, problems = parse_unit(text)
    for lineno, message in problems:
        chk.error(f"{UNIT_FILE_NAME}:{lineno}: {message}")
    for section in ("Unit", "Service", "Install"):
        if section not in sections:
            chk.error(f"{UNIT_FILE_NAME}: missing [{section}] section")
    if "Service" not in sections:
        return None

    service = sections["Service"]

    def values(key: str) -> list[str]:
        return [value for name, value, _ in service if name == key]

    def list_tokens(key: str) -> list[str]:
        tokens: list[str] = []
        for value in values(key):
            try:
                tokens.extend(shlex.split(value))
            except ValueError:
                chk.error(f"{UNIT_FILE_NAME}: {key} has unbalanced quoting")
        return tokens

    for key, expected in UNIT_SINGLE.items():
        found = values(key)
        if len(found) != 1:
            chk.error(f"{UNIT_FILE_NAME}: Service must set {key}={expected} exactly once (found {len(found)})")
        elif found[0] != expected:
            chk.error(f"{UNIT_FILE_NAME}: {key} must be {expected!r} (found {found[0]!r})")

    for key, upper in UNIT_DURATION_UPPER_BOUNDS.items():
        found = values(key)
        if len(found) != 1:
            chk.error(f"{UNIT_FILE_NAME}: Service must set {key} exactly once with a bounded duration")
            continue
        seconds = parse_duration_seconds(found[0])
        if seconds is None:
            chk.error(f"{UNIT_FILE_NAME}: {key}={found[0]!r} is not a bounded duration")
        elif not (0 < seconds <= upper):
            chk.error(f"{UNIT_FILE_NAME}: {key} must be > 0 and <= {int(upper)}s (found {found[0]!r})")

    execs = values("ExecStart")
    if len(execs) != 1:
        chk.error(f"{UNIT_FILE_NAME}: Service must contain exactly one ExecStart (found {len(execs)})")
    else:
        try:
            exec_tokens = shlex.split(execs[0])
        except ValueError:
            exec_tokens = []
        if exec_tokens != EXPECTED_EXEC_TOKENS:
            chk.error(f"{UNIT_FILE_NAME}: ExecStart must match '{EXPECTED_EXEC_START}'")

    for key in ("CapabilityBoundingSet", "AmbientCapabilities"):
        found = values(key)
        tokens = list_tokens(key)
        if not found or any(value == "" for value in found):
            chk.error(f"{UNIT_FILE_NAME}: Service must set {key}=CAP_NET_BIND_SERVICE (empty values reset the restriction)")
        elif set(tokens) != {"CAP_NET_BIND_SERVICE"}:
            chk.error(f"{UNIT_FILE_NAME}: {key} must contain only CAP_NET_BIND_SERVICE (found {' '.join(tokens) or 'nothing'})")

    found = values("ReadWritePaths")
    tokens = list_tokens("ReadWritePaths")
    if not found or any(value == "" for value in found):
        chk.error(f"{UNIT_FILE_NAME}: ReadWritePaths must be {STATE_DIR_REL} (needed with ProtectSystem=strict for the state file)")
    elif set(tokens) != {STATE_DIR_REL}:
        chk.error(f"{UNIT_FILE_NAME}: ReadWritePaths must contain only {STATE_DIR_REL} (found {' '.join(tokens) or 'nothing'})")

    found = values("RestrictAddressFamilies")
    families = set(list_tokens("RestrictAddressFamilies"))
    required_families = {"AF_INET", "AF_INET6"}
    allowed_families = required_families | {"AF_UNIX"}
    if not found or any(value == "" for value in found):
        chk.error(f"{UNIT_FILE_NAME}: RestrictAddressFamilies must allow only AF_INET and AF_INET6")
    elif not required_families <= families:
        chk.error(f"{UNIT_FILE_NAME}: RestrictAddressFamilies must include AF_INET and AF_INET6")
    elif not families <= allowed_families:
        extra = sorted(families - allowed_families)
        chk.error(f"{UNIT_FILE_NAME}: RestrictAddressFamilies allows unexpected families: {' '.join(extra)}")

    for value in values("User"):
        if value and value not in ("root", "0"):
            chk.error(f"{UNIT_FILE_NAME}: User={value} cannot be assumed to read the root-owned 0600 config; omit it or use root")
    for value in values("Group"):
        if value and value not in ("root", "0"):
            chk.error(f"{UNIT_FILE_NAME}: Group={value} cannot be assumed to read the root-owned 0600 config; omit it or use root")
    if any(value.lower() in ("1", "yes", "true", "on") for value in values("DynamicUser")):
        chk.error(f"{UNIT_FILE_NAME}: DynamicUser=yes cannot read the root-owned 0600 config")

    wanted_values = [value for name, value, _ in sections.get("Install", []) if name == "WantedBy"]
    wanted_tokens: list[str] = []
    for value in wanted_values:
        try:
            wanted_tokens.extend(shlex.split(value))
        except ValueError:
            pass
    if "multi-user.target" not in wanted_tokens:
        chk.error(f"{UNIT_FILE_NAME}: [Install] must include WantedBy=multi-user.target")

    if len(chk.errors) != before:
        return None
    return "unit hardening baseline, ExecStart contract and [Install] target ok"


def check_references(package_dir: Path, texts: dict[Path, str], chk: Findings) -> str | None:
    before = len(chk.errors)
    for name, literals in REQUIRED_LITERALS.items():
        text = texts.get(package_dir / name)
        if text is None:
            continue
        for literal in literals:
            if literal not in text:
                chk.error(f"{name}: missing required reference {literal!r}")
    if len(chk.errors) != before:
        return None
    return "install/uninstall/build/INSTALL references match the unit paths and commands"


def check_sensitive(texts: dict[Path, str], root: Path, chk: Findings) -> str | None:
    before = len(chk.errors)
    for path in sorted(texts):
        rel = path.relative_to(root).as_posix()
        for lineno, line in enumerate(texts[path].splitlines(), 1):
            for name, pattern in SECRET_PATTERNS:
                if pattern.search(line):
                    chk.error(f"{rel}:{lineno}: secret-like literal ({name}); value not printed")
            for name, pattern in PRIVATE_PATTERNS:
                if pattern.search(line):
                    chk.error(f"{rel}:{lineno}: private address or hostname pattern ({name}); value not printed")
    if len(chk.errors) != before:
        return None
    return f"secret/private-data scan clean ({len(texts)} file(s))"


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Static checks for packaging/linux (Tsubasa-Sharp Linux server package).")
    parser.add_argument(
        "--package-dir",
        default=str(DEFAULT_PACKAGE_DIR),
        help="package directory to check (default: packaging/linux next to this repository)",
    )
    args = parser.parse_args(argv)

    package_dir = Path(args.package_dir).expanduser().resolve()
    chk = Findings()
    results: list[str | None] = []

    if not package_dir.is_dir():
        chk.error(f"package directory not found: {package_dir}")
    else:
        files = sorted(path for path in package_dir.rglob("*") if path.is_file())
        before = len(chk.errors)
        check_required(package_dir, chk)
        texts = load_texts(files, package_dir, chk)
        if len(chk.errors) == before:
            results.append(
                f"{len(REQUIRED_FILES)} required files present; {len(texts)} package file(s) are UTF-8 with LF line endings"
            )
        results.append(check_scripts(package_dir, texts, chk))
        unit_text = texts.get(package_dir / UNIT_FILE_NAME)
        if unit_text is not None:
            results.append(check_unit(unit_text, chk))
        results.append(check_references(package_dir, texts, chk))
        results.append(check_sensitive(texts, package_dir, chk))

    for result in results:
        if result:
            print("ok: " + result)
    for message in chk.skips:
        print("skip: " + message)
    for message in chk.errors:
        print("ERROR: " + message)
    if chk.errors:
        print(f"check-package: FAIL ({len(chk.errors)} finding(s))")
        return 1
    print("check-package: PASS")
    return 0


if __name__ == "__main__":
    sys.exit(main())
