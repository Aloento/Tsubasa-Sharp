#!/usr/bin/env python3
"""Smoke-test a packaged NativeAOT CLI archive from its extracted contents."""
from __future__ import annotations

import argparse
import json
import os
import subprocess
import sys
import tempfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

from archive_utils import ArchiveError, extract_archive
from release_schema import SchemaError, validate_runtime_identifier


class SmokeError(RuntimeError):
    pass


def cli_executable_name(rid: str) -> str:
    return "tsubasa-sharp.exe" if rid.startswith("win-") else "tsubasa-sharp"


def smoke_cli_archive(archive: str | Path, rid: str, expected_version: str) -> str:
    validate_runtime_identifier(rid, "rid")
    with tempfile.TemporaryDirectory(prefix="tsubasa-cli-smoke-") as temporary:
        extract_archive(archive, temporary)
        executable = Path(temporary) / cli_executable_name(rid)
        if executable.is_symlink() or not executable.is_file():
            raise SmokeError(f"archive does not contain {executable.name} at its root")
        env = dict(os.environ)
        env["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1"
        try:
            help_result = subprocess.run(
                [str(executable), "--help"], capture_output=True, text=True, timeout=120, env=env,
            )
        except OSError as exc:
            raise SmokeError(f"cannot execute {executable.name}: {exc}") from exc
        if help_result.returncode != 0:
            raise SmokeError(f"--help exited {help_result.returncode}: {help_result.stderr.strip()[:400]}")
        if "tsubasa-sharp" not in help_result.stdout.lower():
            raise SmokeError("--help output does not identify tsubasa-sharp")
        try:
            version_result = subprocess.run(
                [str(executable), "--version", "--json"], capture_output=True, text=True, timeout=120, env=env,
            )
        except OSError as exc:
            raise SmokeError(f"cannot execute {executable.name}: {exc}") from exc
        if version_result.returncode != 0:
            raise SmokeError(f"--version --json exited {version_result.returncode}: {version_result.stderr.strip()[:400]}")
        try:
            payload = json.loads(version_result.stdout.strip())
        except json.JSONDecodeError as exc:
            raise SmokeError("--version --json did not print valid JSON") from exc
        if not isinstance(payload, dict) or payload.get("schema") != "tsubasa-sharp.version":
            raise SmokeError("--version --json returned an unexpected schema")
        if payload.get("version") != expected_version:
            raise SmokeError(f"binary reports version {payload.get('version')!r}, expected {expected_version!r}")
        if payload.get("runtime") != "NativeAOT":
            raise SmokeError(f"binary reports runtime {payload.get('runtime')!r}, expected 'NativeAOT'")
        return f"version={payload['version']} runtime={payload['runtime']} buildCommit={payload.get('buildCommit', 'unknown')}"


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--archive", required=True)
    parser.add_argument("--rid", required=True)
    parser.add_argument("--version", required=True)
    args = parser.parse_args(argv)
    try:
        detail = smoke_cli_archive(args.archive, args.rid, args.version)
    except (OSError, ArchiveError, SchemaError, SmokeError, ValueError) as exc:
        print(f"cli archive smoke: FAIL: {exc}", file=sys.stderr)
        return 1
    print(f"cli archive smoke: PASS: {detail}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
