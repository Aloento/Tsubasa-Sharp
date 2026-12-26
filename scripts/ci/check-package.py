#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Static checks for the Tsubasa-Sharp Linux server packaging slice.

Run from anywhere; the package directory defaults to packaging/linux in this
repository:

    python3 scripts/ci/check-package.py
    python3 scripts/ci/check-package.py --package-dir /path/to/package

The checker never executes package scripts. It validates required files, LF
line endings, bash shebangs and 'bash -n' syntax (when bash is available), the
systemd hardening baseline and stable-current ExecStart contract, the
install/uninstall/unit path and symlink contract, the flat release archive
layout and VERSION handling, the documented rollout lifecycle, static shell
safety rules (no installer bootstrap, service start/enable or firewall edits;
rollout state kept by the uninstaller), and obvious secret-like or
private-network literals. Exit status is 0 on success and 1 when any finding
is reported. 'bash -n' is reported as skipped when no bash executable is on
PATH.
"""
from __future__ import annotations

import argparse
import os
import posixpath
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

# Installed rollout layout (live paths; --root test prefixes prepend a prefix).
LIB_DIR_REL = "/usr/local/lib/tsubasa-sharp"
RELEASES_DIR_REL = LIB_DIR_REL + "/releases"
CURRENT_LINK_REL = LIB_DIR_REL + "/current"
EXEC_REL = CURRENT_LINK_REL + "/tsubasa-sharp"
LEGACY_BIN_REL = LIB_DIR_REL + "/tsubasa-sharp"
UNINSTALL_REL = LIB_DIR_REL + "/uninstall.sh"
LINK_REL = "/usr/local/bin/tsubasa-sharp"
LINK_TARGET_REL = "../lib/tsubasa-sharp/current/tsubasa-sharp"
UNIT_FILE_NAME = "tsubasa-sharp.service"
UNIT_REL = "/etc/systemd/system/tsubasa-sharp.service"
CONFIG_DIR_REL = "/etc/tsubasa-sharp"
CONFIG_REL = "/etc/tsubasa-sharp/server.json"
STATE_DIR_REL = "/run/tsubasa-sharp"
STATE_REL = "/run/tsubasa-sharp/status.json"
ROLLOUT_ROOT_REL = "/var/lib/tsubasa-sharp/rollout"
ROLLOUT_RELEASES_REL = ROLLOUT_ROOT_REL + "/releases"
ROLLOUT_STATE_REL = ROLLOUT_ROOT_REL + "/state.json"
FALLBACK_VERSION = "0.1.0"
PROJECT_REL = "src/TsubasaSharp.Cli/TsubasaSharp.Cli.csproj"

# A flat archive: every name appears at the tar root in this fixed order. The
# same layout is consumed by install.sh and by the rollout upgrade extractor.
EXPECTED_ARCHIVE_FILES = (
    "tsubasa-sharp",
    "gvisor-helper",
    "VERSION",
    "tsubasa-sharp.service",
    "install.sh",
    "uninstall.sh",
    "INSTALL.txt",
    "SHA256SUMS",
)
EXPECTED_PAYLOAD_FILES = EXPECTED_ARCHIVE_FILES[:-1]

EXPECTED_EXEC_TOKENS = [
    EXEC_REL,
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

# Installed paths, commands and lifecycle documentation that must stay in sync.
REQUIRED_LITERALS = {
    "install.sh": (
        LIB_DIR_REL,
        RELEASES_DIR_REL,
        CURRENT_LINK_REL,
        EXEC_REL,
        UNINSTALL_REL,
        LINK_REL,
        LINK_TARGET_REL,
        UNIT_REL,
        CONFIG_DIR_REL,
        CONFIG_REL,
        ROLLOUT_STATE_REL,
        "SHA256SUMS",
        "daemon-reload",
        "setup server --port 443",
        "rollout",
        "bootstrap",
        "--release-dir",
        "--version",
        "--skip-verify",
        "--root",
        "VERSION",
        "TSUBASA_VERSION",
        "doctor",
        "systemctl enable tsubasa-sharp.service",
        "link_atomic \"$CURRENT_LINK\" \"$CURRENT_TARGET_REL\"",
        "link_atomic \"$LINK_PATH\" \"$LINK_TARGET_REL\"",
        "rollout status",
    ),
    "uninstall.sh": (
        LIB_DIR_REL,
        RELEASES_DIR_REL,
        CURRENT_LINK_REL,
        UNINSTALL_REL,
        LEGACY_BIN_REL,
        LINK_REL,
        UNIT_REL,
        CONFIG_DIR_REL,
        ROLLOUT_ROOT_REL,
        "ROLLOUT_RELEASES_REL",
        "systemctl",
        "daemon-reload",
        "--purge",
        "--root",
        "legacy",
        "preserved",
        "rollout state",
    ),
    "build-release.sh": (
        PROJECT_REL,
        "-c Release",
        "--self-contained true",
        "-p:PublishAot=true",
        "SHA256SUMS",
        "VERSION",
        "install.sh",
        "uninstall.sh",
        "tsubasa-sharp.service",
        "INSTALL.txt",
        "artifacts/linux",
        "SIGN_COMMAND",
        "PACKAGE_FILES",
        "tar -czf",
        "-C \"$STAGE_DIR\"",
        "PublishAot=true",
    ),
    "INSTALL.txt": (
        "VERSION",
        "current",
        "releases",
        "install.sh",
        "uninstall.sh",
        "tsubasa-sharp.service",
        "SHA256SUMS",
        "--purge",
        "journalctl",
        "systemctl status",
        "systemctl enable tsubasa-sharp.service",
        "setup server --port 443",
        "sudo tsubasa-sharp rollout bootstrap --version <VERSION> --release-dir /usr/local/lib/tsubasa-sharp/releases/<VERSION>",
        "rollout bootstrap",
        "--release-dir",
        "rollout status",
        "rollout recover",
        "rollout recover",
        "doctor",
        "upgrade",
        "rollback",
        "signed manifest",
        "--manifest",
        "--artifact-dir",
        "release-public.pem",
        "E_ROLLOUT_BOOTSTRAP_START_FAILED",
        "E_ROLLOUT_BOOTSTRAP_UNHEALTHY",
        "sudo tsubasa-sharp upgrade --manifest",
        "sudo tsubasa-sharp rollback",
        "sudo tsubasa-sharp rollout recover",
        "sudo tsubasa-sharp doctor",
        "not been verified live on Linux/systemd",
        "NativeAOT",
        "MemoryDenyWriteExecute=yes",
        "operator",
        ROLLOUT_ROOT_REL,
        "archive is flat",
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
_ASSIGN_RE = re.compile(r"^[ \t]*([A-Za-z_][A-Za-z0-9_]*)=(.*)$")
_SHELL_VAR_RE = re.compile(r"\$(?:\{([A-Za-z_][A-Za-z0-9_]*)\}|([A-Za-z_][A-Za-z0-9_]*))")
_HEREDOC_RE = re.compile(r"(?<!<)<<(?![<])-?\s*(?:'([^']+)'|\"([^\"]+)\"|([A-Za-z_][A-Za-z0-9_]*))")
_FIREWALL_RE = re.compile(r"(?<![\w-])(?:ufw|firewall-cmd|firewall-offline-cmd|iptables|ip6tables|nft)(?![\w-])")
_SYSTEMCTL_MUTATE_RE = re.compile(
    r"\bsystemctl\s+(?:start|restart|try-restart|reload|reload-or-restart|enable|reenable|disable|mask|unmask|kill)\b"
)
_BOOTSTRAP_CALL_RE = re.compile(
    r"(?:^|[;&|]\s*)(?:sudo\s+)?(?:\S*/)?tsubasa-sharp\s+rollout\s+bootstrap\b"
)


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


def _expand_shell_vars(value: str, env: dict[str, str]) -> str | None:
    unresolved = False

    def replace(match: re.Match[str]) -> str:
        nonlocal unresolved
        name = match.group(1) or match.group(2)
        if name in env:
            return env[name]
        unresolved = True
        return match.group(0)

    expanded = _SHELL_VAR_RE.sub(replace, value)
    if unresolved or "$" in expanded or "`" in expanded:
        return None
    return expanded


def resolve_shell_assignments(text: str) -> dict[str, str]:
    """Resolve simple literal NAME=value assignments (text only, never executed)."""
    env: dict[str, str] = {}
    for line in text.splitlines():
        match = _ASSIGN_RE.match(line)
        if not match:
            continue
        name = match.group(1)
        rhs = match.group(2).strip()
        if not rhs or rhs.startswith("("):
            continue
        try:
            parts = shlex.split(rhs, comments=True, posix=True)
        except ValueError:
            continue
        if len(parts) != 1:
            continue
        expanded = _expand_shell_vars(parts[0], env)
        if expanded is None:
            continue
        env[name] = expanded
    return env


def shell_code_lines(text: str) -> list[tuple[int, str]]:
    """Return (line number, code) with heredoc bodies and shell comments removed."""
    result: list[tuple[int, str]] = []
    heredocs: list[str] = []
    for lineno, raw in enumerate(text.splitlines(), 1):
        if heredocs:
            if raw.strip() == heredocs[-1]:
                heredocs.pop()
            continue
        for match in _HEREDOC_RE.finditer(raw):
            heredocs.append(match.group(1) or match.group(2) or match.group(3))
        code = re.sub(r"(?<!\S)#.*$", "", raw)
        result.append((lineno, code))
    return result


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
        if CURRENT_LINK_REL not in execs[0]:
            chk.error(f"{UNIT_FILE_NAME}: ExecStart must use the stable current launcher under {CURRENT_LINK_REL}")
        if RELEASES_DIR_REL in execs[0] or re.search(r"/releases/[^/\s]+/tsubasa-sharp", execs[0]):
            chk.error(f"{UNIT_FILE_NAME}: ExecStart must not hardcode a versioned release path; current is the stable launcher")
        if LINK_REL in exec_tokens or LEGACY_BIN_REL in exec_tokens or "/usr/local/bin/tsubasa-sharp/" in execs[0]:
            chk.error(f"{UNIT_FILE_NAME}: ExecStart must invoke {EXEC_REL}, not the /usr/local/bin command symlink")

    # `serve` can run the opt-in fake-TCP carrier alongside UDP. Its carrier
    # probe needs a raw IPv4 socket and a scoped netfilter RST rule, while the
    # installed unit must still be able to bind a low port. Keep this exact set
    # so unrelated capabilities cannot silently enter the service.
    required_capabilities = {
        "CAP_NET_BIND_SERVICE",
        "CAP_NET_RAW",
        "CAP_NET_ADMIN",
    }
    for key in ("CapabilityBoundingSet", "AmbientCapabilities"):
        found = values(key)
        tokens = list_tokens(key)
        if not found or any(value == "" for value in found):
            chk.error(f"{UNIT_FILE_NAME}: Service must set {key} to the relay carrier capabilities (empty values reset the restriction)")
        elif set(tokens) != required_capabilities:
            chk.error(
                f"{UNIT_FILE_NAME}: {key} must contain only "
                f"{' '.join(sorted(required_capabilities))} (found {' '.join(tokens) or 'nothing'})"
            )

    found = values("ReadWritePaths")
    tokens = list_tokens("ReadWritePaths")
    if not found or any(value == "" for value in found):
        chk.error(f"{UNIT_FILE_NAME}: ReadWritePaths must be {STATE_DIR_REL} (needed with ProtectSystem=strict for the state file)")
    elif set(tokens) != {STATE_DIR_REL}:
        chk.error(f"{UNIT_FILE_NAME}: ReadWritePaths must contain only {STATE_DIR_REL} (found {' '.join(tokens) or 'nothing'})")

    found = values("RestrictAddressFamilies")
    families = set(list_tokens("RestrictAddressFamilies"))
    required_families = {"AF_INET", "AF_INET6"}
    # iptables and nft communicate with the kernel over netlink when the
    # fake-TCP carrier installs or removes its scoped RST-suppression rule.
    allowed_families = required_families | {"AF_UNIX", "AF_NETLINK"}
    if not found or any(value == "" for value in found):
        chk.error(
            f"{UNIT_FILE_NAME}: RestrictAddressFamilies must not be empty "
            "(it must allow AF_INET and AF_INET6, and may allow AF_UNIX or AF_NETLINK)"
        )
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
    return "unit hardening baseline, stable current ExecStart contract and [Install] target ok"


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
    return "install/uninstall/build/INSTALL references match the rollout unit paths and lifecycle commands"


def check_layout_contract(package_dir: Path, texts: dict[Path, str], chk: Findings) -> str | None:
    before = len(chk.errors)
    install = texts.get(package_dir / "install.sh")
    uninstall = texts.get(package_dir / "uninstall.sh")
    if install is None or uninstall is None:
        return None
    ienv = resolve_shell_assignments(install)
    uenv = resolve_shell_assignments(uninstall)

    install_expect = {
        "LIB_ROOT_REL": LIB_DIR_REL,
        "RELEASES_REL": RELEASES_DIR_REL,
        "CURRENT_LINK_REL": CURRENT_LINK_REL,
        "PAYLOAD_LINK_REL": EXEC_REL,
        "UNINSTALL_REL": UNINSTALL_REL,
        "LINK_REL": LINK_REL,
        "LINK_TARGET_REL": LINK_TARGET_REL,
        "UNIT_REL": UNIT_REL,
        "CONFIG_DIR_REL": CONFIG_DIR_REL,
        "CONFIG_FILE_REL": CONFIG_REL,
        "ROLLOUT_STATE_REL": ROLLOUT_STATE_REL,
        "FALLBACK_VERSION": FALLBACK_VERSION,
        "LIB_DIR": LIB_DIR_REL,
        "RELEASES_DIR": RELEASES_DIR_REL,
        "CURRENT_LINK": CURRENT_LINK_REL,
        "UNINSTALL_PATH": UNINSTALL_REL,
        "LINK_PATH": LINK_REL,
        "UNIT_PATH": UNIT_REL,
        "CONFIG_DIR": CONFIG_DIR_REL,
        "CONFIG_FILE": CONFIG_REL,
        "ROLLOUT_STATE_PATH": ROLLOUT_STATE_REL,
        "LEGACY_BIN_PATH": LEGACY_BIN_REL,
    }
    for name, expected in install_expect.items():
        found = ienv.get(name)
        if found != expected:
            chk.error(f"install.sh: {name} must resolve to {expected!r} as a plain assignment (found {found!r})")

    version = ienv.get("VERSION")
    if not version:
        chk.error("install.sh: could not resolve a literal fallback VERSION for static layout checks")
    else:
        expected_payload = f"{RELEASES_DIR_REL}/{version}"
        if ienv.get("PAYLOAD_DIR") != expected_payload:
            chk.error(f"install.sh: PAYLOAD_DIR must resolve to {expected_payload!r}, a versioned directory under {RELEASES_DIR_REL} (found {ienv.get('PAYLOAD_DIR')!r})")
        if ienv.get("PAYLOAD_DIR_REL") != expected_payload:
            chk.error(f"install.sh: PAYLOAD_DIR_REL must resolve to {expected_payload!r} (found {ienv.get('PAYLOAD_DIR_REL')!r})")
        if ienv.get("CURRENT_TARGET_REL") != f"releases/{version}":
            chk.error(f"install.sh: CURRENT_TARGET_REL must resolve to 'releases/{version}' (found {ienv.get('CURRENT_TARGET_REL')!r})")

    link_rel = ienv.get("LINK_REL")
    link_target = ienv.get("LINK_TARGET_REL")
    if link_rel and link_target:
        resolved_link = posixpath.normpath(posixpath.join(posixpath.dirname(link_rel), link_target))
        if resolved_link != EXEC_REL:
            chk.error(f"install.sh: {LINK_REL} must resolve through current to {EXEC_REL} (target {link_target!r} resolves to {resolved_link!r})")

    uninstall_expect = {
        "LIB_ROOT_REL": LIB_DIR_REL,
        "RELEASES_REL": RELEASES_DIR_REL,
        "CURRENT_LINK_REL": CURRENT_LINK_REL,
        "UNINSTALL_REL": UNINSTALL_REL,
        "LEGACY_BIN_REL": LEGACY_BIN_REL,
        "LINK_REL": LINK_REL,
        "UNIT_REL": UNIT_REL,
        "CONFIG_DIR_REL": CONFIG_DIR_REL,
        "ROLLOUT_ROOT_REL": ROLLOUT_ROOT_REL,
        "ROLLOUT_RELEASES_REL": ROLLOUT_RELEASES_REL,
        "LIB_DIR": LIB_DIR_REL,
        "RELEASES_DIR": RELEASES_DIR_REL,
        "CURRENT_LINK": CURRENT_LINK_REL,
        "UNINSTALL_PATH": UNINSTALL_REL,
        "UNIT_PATH": UNIT_REL,
        "LINK_PATH": LINK_REL,
        "CONFIG_DIR": CONFIG_DIR_REL,
        "LEGACY_BIN_PATH": LEGACY_BIN_REL,
        "ROLLOUT_ROOT_PATH": ROLLOUT_ROOT_REL,
        "ROLLOUT_RELEASES_PATH": ROLLOUT_RELEASES_REL,
    }
    for name, expected in uninstall_expect.items():
        found = uenv.get(name)
        if found != expected:
            chk.error(f"uninstall.sh: {name} must resolve to {expected!r} as a plain assignment (found {found!r})")

    if len(chk.errors) != before:
        return None
    return "install/uninstall paths, current symlink, command symlink and unit ExecStart resolve to the same stable launcher"


def check_archive_contract(package_dir: Path, texts: dict[Path, str], chk: Findings) -> str | None:
    before = len(chk.errors)
    build = texts.get(package_dir / "build-release.sh")
    install = texts.get(package_dir / "install.sh")
    if build is None or install is None:
        return None

    match = re.search(r"(?m)^PACKAGE_FILES=\(([^)]*)\)\s*$", build)
    if not match:
        chk.error("build-release.sh: PACKAGE_FILES=(...) array not found; cannot verify the archive layout")
        return None
    try:
        archive_files = tuple(shlex.split(match.group(1)))
    except ValueError:
        chk.error("build-release.sh: PACKAGE_FILES has unbalanced quoting")
        return None
    if archive_files != EXPECTED_PAYLOAD_FILES:
        chk.error(
            "build-release.sh: PACKAGE_FILES must be exactly "
            + " ".join(EXPECTED_PAYLOAD_FILES)
            + f" (found {' '.join(archive_files) or 'nothing'})"
        )
    archive_match = re.search(r'(?m)^ARCHIVE_FILES=\("\$\{PACKAGE_FILES\[@\]\}" ([^)]*)\)\s*$', build)
    if not archive_match or tuple(shlex.split('PACKAGE_FILES ' + archive_match.group(1))) != ('PACKAGE_FILES', 'SHA256SUMS'):
        chk.error("build-release.sh: ARCHIVE_FILES must be PACKAGE_FILES plus SHA256SUMS so the archive ships its own checksum file")
    if "VERSION" not in archive_files:
        chk.error("build-release.sh: the archive must contain VERSION next to the binary")
    if "tsubasa-sharp" not in archive_files:
        chk.error("build-release.sh: the archive must contain tsubasa-sharp at its root")

    for name in archive_files:
        if name in ("tsubasa-sharp", "gvisor-helper", "VERSION"):
            continue
        if not (package_dir / name).is_file():
            chk.error(f"build-release.sh: archive entry {name!r} has no source file under packaging/linux")

    build_code = "\n".join(line for _, line in shell_code_lines(build))
    if 'printf \'%s\\n\' "$VERSION" > "$STAGE_DIR/VERSION"' not in build:
        chk.error("build-release.sh: must write VERSION next to the staged binary before creating SHA256SUMS")
    if 'for name in "${PACKAGE_FILES[@]}"' not in build_code:
        chk.error("build-release.sh: SHA256SUMS must be generated by iterating PACKAGE_FILES (fixed order, includes VERSION)")
    tar_lines = [line for line in build_code.splitlines() if re.search(r"\btar\s+-czf\b", line)]
    if not any('-C "$STAGE_DIR"' in line and '"${ARCHIVE_FILES[@]}"' in line for line in tar_lines):
        chk.error("build-release.sh: tar -czf must archive ${ARCHIVE_FILES[@]} from -C \"$STAGE_DIR\" (flat archive root with SHA256SUMS)")
    for line in tar_lines:
        if "PACKAGE_NAME" in line:
            chk.error("build-release.sh: tar -czf must not wrap the payload in a PACKAGE_NAME/ directory; rollout upgrade requires files at the archive root")
    if "tar -tzf" not in build_code:
        chk.error("build-release.sh: must list and verify the finished archive contents before publishing")
    if 'SRC_VERSION="$SCRIPT_DIR/VERSION"' not in install:
        chk.error("install.sh: must read the archive root VERSION file as $SCRIPT_DIR/VERSION")
    for name in ("tsubasa-sharp", "tsubasa-sharp.service", "uninstall.sh", "SHA256SUMS", "VERSION"):
        if name not in install:
            chk.error(f"install.sh: does not reference archive input {name!r} expected by the flat layout")

    if len(chk.errors) != before:
        return None
    return ("; ".join(archive_files + ("SHA256SUMS",))
            + ": flat archive layout, VERSION file, fixed SHA256SUMS order and install.sh inputs are consistent")


def check_safety(package_dir: Path, texts: dict[Path, str], chk: Findings) -> str | None:
    before = len(chk.errors)
    install = texts.get(package_dir / "install.sh")
    if install is not None:
        install_code = shell_code_lines(install)
        for lineno, line in install_code:
            if _BOOTSTRAP_CALL_RE.search(line):
                chk.error(f"install.sh:{lineno}: must not invoke rollout bootstrap; print it as a manual next step instead")
            if _SYSTEMCTL_MUTATE_RE.search(line):
                chk.error(f"install.sh:{lineno}: must not start, restart, enable or disable the service")
            if _FIREWALL_RE.search(line):
                chk.error(f"install.sh:{lineno}: must not change firewall rules")
            if re.search(r"\brm\s+-[A-Za-z]*[rR]", line):
                chk.error(f"install.sh:{lineno}: must not recursively delete files")
        code_text = "\n".join(line for _, line in install_code)
        if "mv -fT" not in code_text:
            chk.error("install.sh: must install files and symlinks atomically with a temporary name and mv -fT")
        if 'verify_file "$BINARY_NAME" "$SRC_BIN"' not in code_text:
            chk.error("install.sh: must verify tsubasa-sharp against SHA256SUMS before installing it")

    uninstall = texts.get(package_dir / "uninstall.sh")
    if uninstall is not None:
        for lineno, line in shell_code_lines(uninstall):
            if _FIREWALL_RE.search(line):
                chk.error(f"uninstall.sh:{lineno}: must not change firewall rules")
            if re.search(r"\brm\s", line) and "rollout" in line.lower():
                chk.error(f"uninstall.sh:{lineno}: must not remove rollout state (ledger, releases or backups)")
            if re.search(r"\brm\s+-[A-Za-z]*[rR]", line) and "CONFIG_DIR" not in line:
                chk.error(f"uninstall.sh:{lineno}: recursive delete is allowed only for the default CONFIG_DIR under --purge")

    if len(chk.errors) != before:
        return None
    return "static safety scan: installer never bootstraps/starts/enables/edits firewall; uninstaller keeps rollout state"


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


RELEASE_FILES = (
    "packaging/README.md",
    "packaging/install-server/install-server-en.sh",
    "packaging/install-server/install-server-zh-CN.sh",
    "packaging/install-server/install-server-en.ps1",
    "packaging/install-server/install-server-zh-CN.ps1",
    "packaging/bootstrap/install.ps1",
    "packaging/bootstrap/install.sh",
    "packaging/bootstrap/install.zsh",
    "packaging/bootstrap/install-server.zsh",
    "packaging/linux/CLIENT-README.txt",
    "packaging/linux/install-desktop.sh",
    "packaging/linux/uninstall-desktop.sh",
    "packaging/windows/server/install-server.ps1",
    "packaging/windows/server/uninstall-server.ps1",
    "packaging/windows/server/README.txt",
    "packaging/windows/README.txt",
    "packaging/windows/install.ps1",
    "packaging/windows/uninstall.ps1",
    "packaging/macos/README.txt",
    "packaging/macos/install.zsh",
    "packaging/macos/uninstall.zsh",
)
RELEASE_SH_FILES = (
    "packaging/install-server/install-server-en.sh",
    "packaging/install-server/install-server-zh-CN.sh",
    "packaging/bootstrap/install.sh",
    "packaging/linux/install-desktop.sh",
    "packaging/linux/uninstall-desktop.sh",
)


def check_release_installers(repo_root: Path, chk: Findings) -> str | None:
    """Validate the one-click server installers and desktop bundle scripts."""
    missing = [rel for rel in RELEASE_FILES if not (repo_root / rel).is_file()]
    if missing:
        chk.error("missing release installer file(s): " + ", ".join(missing))
    texts: dict[str, str] = {}
    for rel in RELEASE_FILES:
        path = repo_root / rel
        if not path.is_file():
            continue
        raw = path.read_bytes()
        if raw.startswith(b"\xef\xbb\xbf"):
            raw = raw[3:]
        if b"\r\n" in raw:
            chk.error(rel + ": CRLF line endings (use LF)")
        try:
            texts[rel] = raw.decode("utf-8")
        except UnicodeDecodeError:
            chk.error(rel + ": not valid UTF-8")
        if b"PRIVATE KEY-----" in raw:
            chk.error(rel + ": contains a private key literal")
    bash = shutil.which("bash")
    if not bash:
        chk.skip("bash not found on PATH; one-click shell installer syntax skipped")
    else:
        for rel in RELEASE_SH_FILES:
            if rel in texts:
                result = subprocess.run([bash, "-n", rel], cwd=repo_root, capture_output=True, text=True)
                if result.returncode != 0:
                    chk.error(rel + ": bash -n failed: " + (result.stderr or result.stdout).strip())

    def require(rel: str, *needles: str) -> None:
        text = texts.get(rel)
        if text is None:
            return
        for needle in needles:
            if needle not in text:
                chk.error(rel + ": missing required text " + repr(needle))

    for rel in ("packaging/install-server/install-server-en.sh", "packaging/install-server/install-server-zh-CN.sh"):
        require(rel, "SHA256SUMS", "sha256sum", "releases", "install.sh", "server.json", "systemctl", "--archive", "--rid", "--version", "--no-service")
        require(rel, "TSUBASA_VERSION", "TSUBASA_RELEASE_BASE_URL", "TSUBASA_LATEST_URL", "validate_url", "HAVE_SCRIPT_FILE", "curl_fetch", "curl --proto '=https' --proto-redir '=https'")
    require("packaging/install-server/install-server-zh-CN.sh", "安装")
    for rel in ("packaging/install-server/install-server-en.ps1", "packaging/install-server/install-server-zh-CN.ps1"):
        require(rel, "SHA256SUMS", "Get-FileHash", "Expand-Archive", "install-server.ps1", "ArchivePath", "releases", "NoService", "Alias('NoTask')", "NoTask = $NoService")
        require(rel, "TSUBASA_VERSION", "TSUBASA_RELEASE_BASE_URL", "TSUBASA_LATEST_URL", "Get-LatestVersion", "AllowAutoRedirect = $false", "Save-ReleaseFile", "HasScriptFile", "Assert-ReleaseUrl $next.AbsoluteUri", "$request.GetResponse()")
    require("packaging/install-server/install-server-zh-CN.ps1", "安装")
    require(
        "packaging/bootstrap/install.sh",
        "tsubasa-sharp-client-", "SHA256SUMS", "sha256sum", "TSUBASA_VERSION", "TSUBASA_RELEASE_BASE_URL",
        "TSUBASA_LATEST_URL", "validate_url", "--skip-verify", "install.sh", "mktemp -d", "curl_fetch", "curl --proto '=https' --proto-redir '=https'",
    )
    require(
        "packaging/bootstrap/install.ps1",
        "tsubasa-sharp-client-", "SHA256SUMS", "Get-FileHash", "Expand-Archive", "Save-ReleaseFile",
        "Get-LatestVersion", "AllowAutoRedirect = $false", "TSUBASA_VERSION", "TSUBASA_RELEASE_BASE_URL",
        "TSUBASA_LATEST_URL", "SkipVerify", "NoShortcuts", "Force", "install.ps1", "$request.AllowAutoRedirect = $false",
        "Assert-ReleaseUrl $next.AbsoluteUri", "$request.GetResponse()",
    )
    require(
        "packaging/bootstrap/install.zsh",
        "tsubasa-sharp-client-", "SHA256SUMS", "shasum", "TSUBASA_VERSION", "TSUBASA_RELEASE_BASE_URL",
        "TSUBASA_LATEST_URL", "validate_url", "--skip-verify", "install.zsh", "--no-app", "curl_fetch", "curl --proto '=https' --proto-redir '=https'",
    )
    require(
        "packaging/bootstrap/install-server.zsh",
        "tsubasa-sharp-$VERSION-$RID.tar.gz", "SHA256SUMS", "verify_payload", "shasum", "gvisor-helper",
        "setup server", "tsubasa-sharp-server", "releases", "serve --config", "no launchd", "TSUBASA_VERSION",
        "TSUBASA_RELEASE_BASE_URL", "TSUBASA_LATEST_URL", "--skip-verify", "curl_fetch", "curl --proto '=https' --proto-redir '=https'",
    )
    require(
        "packaging/windows/server/install-server.ps1",
        "TsubasaSharpServer", "New-Service", "StartupType Automatic", "--windows-service", "Export-ScheduledTask",
        "Unregister-ScheduledTask", "failureflag", "restart/5000/restart/15000/restart/60000", "Test-IsAdministrator",
        "Set-ServiceFileAcl", "Wait-TsubasaServiceHealthy", "NoService", "server.json", "SHA256SUMS", "install-server.ps1", "wintun",
    )
    require(
        "packaging/windows/server/uninstall-server.ps1",
        "TsubasaSharpServer", "sc.exe delete", "sc.exe stop", "Unregister-ScheduledTask", "Remove-TsubasaService",
        "programDataRoot", "localAppData", "PurgeConfig", "server.json",
    )
    require("packaging/windows/install.ps1", "foreach ($dirName in @('cli', 'app'))", "-Recurse")
    require("packaging/windows/README.txt", "tsubasa-sharp-client-", "install-server-en.ps1", "BUILD-INFO.txt")
    require("packaging/macos/README.txt", "tsubasa-sharp-client-", "install.zsh", "TsubasaSharp.app")
    require("packaging/linux/CLIENT-README.txt", "TsubasaSharp.App.Avalonia", "install.sh", "uninstall.sh")
    require("packaging/README.md", "tsubasa-sharp-client-", "tsubasa-sharp-ios-", "selfsigned.ipa", "universal.apk", "install-server-zh-CN.ps1", "install-server-en.sh", "gh release", "windows-11-arm", "linux-arm64")
    return f"{len(RELEASE_FILES) - len(missing)} release installer files present; one-click server installers and desktop scripts verified"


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
        results.append(check_layout_contract(package_dir, texts, chk))
        results.append(check_archive_contract(package_dir, texts, chk))
        results.append(check_safety(package_dir, texts, chk))
        results.append(check_references(package_dir, texts, chk))
        results.append(check_sensitive(texts, package_dir, chk))
        if package_dir == DEFAULT_PACKAGE_DIR.resolve():
            results.append(check_release_installers(REPO_ROOT, chk))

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
