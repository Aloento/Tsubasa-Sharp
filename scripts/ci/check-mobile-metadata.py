#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Validate the iOS or Android build metadata without installing mobile workloads.

CI runs these checks only for the affected mobile target. They inspect the shared
Avalonia project switch, platform manifest/plist files and required adapter files.
"""
from __future__ import annotations

import argparse
import plistlib
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
APP_ROOT = ROOT / "src" / "TsubasaSharp.App.Avalonia"

def _project_text() -> str:
    csproj = APP_ROOT / "TsubasaSharp.App.Avalonia.csproj"
    text = csproj.read_text(encoding="utf-8")
    ET.fromstring(text)
    return text


def check_ios() -> None:
    csproj = _project_text()
    assert "Avalonia.iOS" in csproj, "Avalonia.iOS package reference is missing"
    assert "IsIosTarget" in csproj, "iOS target switch is missing"
    ios = APP_ROOT / "Platforms" / "iOS"
    info = plistlib.loads((ios / "Info.plist").read_bytes())
    assert info["CFBundleIdentifier"] == "io.github.aloento.tsubasharp"
    assert info["CFBundleDisplayName"] == "Tsubasa-Sharp"
    assert isinstance(plistlib.loads((ios / "Entitlements.plist").read_bytes()), dict)
    for name in ("AppDelegate.cs", "Main.cs", "Info.plist", "Entitlements.plist"):
        assert (ios / name).is_file(), name
    print("iOS project metadata OK")


def check_android() -> None:
    csproj = _project_text()
    assert "Avalonia.Android" in csproj, "Avalonia.Android package reference is missing"
    assert "IsAndroidTarget" in csproj, "Android target switch is missing"
    manifest = APP_ROOT / "Platforms" / "Android" / "AndroidManifest.xml"
    ET.fromstring(manifest.read_text(encoding="utf-8"))
    print("Android manifest OK")


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("platform", choices=("android", "ios"))
    args = parser.parse_args(argv)
    if args.platform == "ios":
        check_ios()
    else:
        check_android()
    return 0


if __name__ == "__main__":
    sys.exit(main())
