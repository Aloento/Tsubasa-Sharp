#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Fail when tracked text reintroduces private data or reusable test credentials.

Only category and path:line are printed so a failure does not echo the value
into job logs. Tracked files are discovered from git ls-files, respecting the
repository's ignore rules for generated artifacts and harness files.
"""
import re
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]

RULES = [
    ("mesh-ip", re.compile(r"\b100\.96\.\d{1,3}\.\d{1,3}\b")),
    ("windows-user-path", re.compile(r"(?i)C:[\\/]+Users[\\/]+[^\\/\s\"'`<>|,;:)]+")),
    ("synced-folder-reference", re.compile(r"(?i)\bOne" + r"Drive\b")),
    ("ssh-key-filename", re.compile(r"KeyPair-[A-Za-z0-9_.-]+\.pem")),
    ("personal-checkout", re.compile(r"(?i)C:[\\/]+Codes[\\/]+Tsubasa[-_]Sharp")),
    ("personal-domain-host", re.compile(r"(?i)\b[A-Za-z0-9.-]+\.aloen\.to\b")),
    ("remote-login-host", re.compile(r"(?<!<)\bubuntu@[A-Za-z0-9_.:-]+")),
    ("cli-password-literal", re.compile(r"-{1,2}password\s+[A-Za-z0-9][A-Za-z0-9_-]{3,}")),
    ("password-like-assignment", re.compile(
        r"(?i)\b(?:password|passwd|secret|client[_-]?secret|api[_-]?key|access[_-]?token|auth[_-]?token)"
        r"\b\s*(?:=|:|:=)\s*[\"'][^\"']{3,}[\"']")),
    ("private-key-block", re.compile(r"-----BEGIN (?:RSA |EC |OPENSSH |DSA )?PRIVATE KEY-----")),
    ("github-token", re.compile(r"\bgh[pousr]_[A-Za-z0-9]{20,}")),
    ("aws-access-key", re.compile(r"\bAKIA[0-9A-Z]{16}\b")),
    ("google-api-key", re.compile(r"\bAIza[0-9A-Za-z_-]{35}\b")),
    ("slack-token", re.compile(r"xox[baprs]-[A-Za-z0-9-]{10,}")),
    ("jwt", re.compile(r"\beyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}")),
]


def tracked_files():
    raw = subprocess.check_output(["git", "ls-files", "-z"], cwd=ROOT)
    return [item.decode("utf-8") for item in raw.split(b"\0") if item]


def main():
    files = tracked_files()
    scanned = 0
    findings = []
    for rel in files:
        path = ROOT / rel
        if not path.is_file():
            continue
        raw = path.read_bytes()
        if b"\0" in raw[:4096]:
            continue
        try:
            text = raw.decode("utf-8")
        except UnicodeDecodeError:
            continue
        scanned += 1
        for lineno, line in enumerate(text.splitlines(), 1):
            for category, pattern in RULES:
                if pattern.search(line):
                    # The upstream v2fly geosite list contains public file-sync service domains
                    # as routing tokens; those are not local synced-folder references. Other rules still
                    # scan this data file. Keep this exception to the
                    # checked-in generated TSV and the specific rule so a private path cannot hide here.
                    if (category == "synced-folder-reference" and rel == "data/rule-data/geosite-v2fly.tsv"
                            and line.startswith(("S\t", "D\t", "K\t", "R\t"))):
                        continue
                    findings.append((rel, lineno, category))
    print(f"privacy scan: {scanned} tracked text files, {len(findings)} finding(s)")
    for rel, lineno, category in findings[:80]:
        print(f"  {rel}:{lineno}: {category}")
    if len(findings) > 80:
        print(f"  ... {len(findings) - 80} more finding(s) omitted")
    return 1 if findings else 0


if __name__ == "__main__":
    sys.exit(main())
