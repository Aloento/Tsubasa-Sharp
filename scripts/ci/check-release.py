#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Static checks for the release workflows, packaging layout and release tooling.

Offline only: parses workflow YAML (PyYAML required), verifies the final-release
wiring in .github/workflows/ci.yml and release.yml, checks release tool asset
naming, lints shell/PowerShell/Python syntax, and runs the privacy rules over the
owned scope. It never builds, signs or uploads anything.
"""
from __future__ import annotations

import importlib.util
import hashlib
import json
import re
import shutil
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET
from pathlib import Path
from typing import Any, Dict, List

ROOT = Path(__file__).resolve().parents[2]

RIDS = ("win-x64", "win-arm64", "linux-x64", "linux-arm64", "osx-arm64")
DESKTOP_APP_PROJECT = "src/TsubasaSharp.App.Avalonia/TsubasaSharp.App.Avalonia.csproj"
INSTALLERS = (
    "install-server-en.ps1", "install-server-zh-CN.ps1",
    "install-server-en.sh", "install-server-zh-CN.sh",
)
BOOTSTRAPS = ("install.ps1", "install.sh", "install.zsh", "install-server.zsh")
REQUIRED_FILES = (
    ".github/workflows/ci.yml",
    ".github/workflows/release.yml",
    "TsubasaSharp.Core.slnf",
    "packaging/README.md",
    "packaging/UPDATE-CONTRACT.md",
    "packaging/install-server/install-server-en.sh",
    "packaging/install-server/install-server-zh-CN.sh",
    "packaging/install-server/install-server-en.ps1",
    "packaging/install-server/install-server-zh-CN.ps1",
    "packaging/bootstrap/install.ps1",
    "packaging/bootstrap/install.sh",
    "packaging/bootstrap/install.zsh",
    "packaging/bootstrap/install-server.zsh",
    "packaging/linux/CLIENT-README.txt",
    "packaging/linux/INSTALL.txt",
    "packaging/linux/build-release.sh",
    "packaging/linux/install.sh",
    "packaging/linux/install-desktop.sh",
    "packaging/linux/uninstall.sh",
    "packaging/linux/uninstall-desktop.sh",
    "packaging/linux/tsubasa-sharp.service",
    "packaging/macos/README.txt",
    "packaging/macos/install.zsh",
    "packaging/macos/uninstall.zsh",
    "packaging/windows/README.txt",
    "packaging/windows/install.ps1",
    "packaging/windows/uninstall.ps1",
    "packaging/windows/server/install-server.ps1",
    "packaging/windows/server/uninstall-server.ps1",
    "packaging/windows/server/README.txt",
    "scripts/ci/affected.py",
    "scripts/ci/check-mobile-metadata.py",
    "scripts/ci/check-package.py",
    "scripts/ci/check-release.py",
    "scripts/ci/test-affected.py",
    "scripts/release/android_sign.py",
    "scripts/release/archive_utils.py",
    "scripts/release/build_release.py",
    "scripts/release/canonical_json.py",
    "scripts/release/dotnet_interop.py",
    "scripts/release/package_cli.py",
    "scripts/release/package_desktop.py",
    "scripts/release/package_ios.py",
    "scripts/release/ios_sign.py",
    "scripts/release/p256.py",
    "scripts/release/release_schema.py",
    "scripts/release/rollout_manifest.py",
    "scripts/release/selftest.py",
    "scripts/release/signing.py",
    "scripts/release/smoke_archive.py",
    "scripts/release/update_feed.py",
    "native/win-x64/WinDivert.dll",
    "native/win-x64/WinDivert64.sys",
    "native/win-x64/LICENSE.WinDivert",
    "native/win-x64/NOTICE.WinDivert",
    "src/TsubasaSharp.App.Avalonia/TsubasaSharp.App.Avalonia.csproj",
    "src/TsubasaSharp.App.Avalonia/Platforms/iOS/AppDelegate.cs",
    "src/TsubasaSharp.App.Avalonia/Platforms/iOS/Main.cs",
    "src/TsubasaSharp.App.Avalonia/Platforms/iOS/Info.plist",
    "src/TsubasaSharp.App.Avalonia/Platforms/iOS/Entitlements.plist",
)

EXPECTED_SECRETS = (
    "ANDROID_KEYSTORE_BASE64",
    "ANDROID_KEYSTORE_PASSWORD",
    "ANDROID_KEY_ALIAS",
    "ANDROID_KEY_PASSWORD",
    "RELEASE_SIGNING_KEY_PEM",
    "RELEASE_SIGNING_KEY_ID",
    "IOS_SIGNING_P12_BASE64",
    "IOS_SIGNING_P12_PASSWORD",
    "IOS_SIGNING_KEYCHAIN_PASSWORD",
    "IOS_TEAM_ID",
    "IOS_APP_PROVISIONING_PROFILE_BASE64",
    "IOS_EXTENSION_PROVISIONING_PROFILE_BASE64",
)
MARKER_RE = re.compile(r"\b[MGL][0-9]+\b")


class Report:
    def __init__(self) -> None:
        self.passed = 0
        self.failed = 0
        self.skipped = 0

    def check(self, condition: bool, label: str, detail: str = "") -> bool:
        if condition:
            self.passed += 1
            print("ok   " + label)
            return True
        self.failed += 1
        print("FAIL " + label)
        if detail:
            print("     " + detail.replace("\n", "\n     "))
        return False

    def skip(self, label: str, reason: str) -> None:
        self.skipped += 1
        print("SKIP " + label + ": " + reason)


def read_text(path: Path) -> str:
    return path.read_text(encoding="utf-8")


def job(jobs: Dict[str, Any], name: str) -> Dict[str, Any]:
    value = jobs.get(name)
    return value if isinstance(value, dict) else {}


def steps_of(value: Dict[str, Any]) -> List[Dict[str, Any]]:
    steps = value.get("steps")
    if not isinstance(steps, list):
        return []
    return [step for step in steps if isinstance(step, dict)]


def run_text(value: Dict[str, Any]) -> str:
    return "\n".join(str(step.get("run", "")) for step in steps_of(value))


def job_text(value: Dict[str, Any]) -> str:
    return json.dumps(value, ensure_ascii=False, sort_keys=True)


def upload_names(value: Dict[str, Any]) -> List[str]:
    names: List[str] = []
    for step in steps_of(value):
        uses = str(step.get("uses", ""))
        with_block = step.get("with")
        if uses.startswith("actions/upload-artifact@") and isinstance(with_block, dict):
            name = with_block.get("name")
            if isinstance(name, str):
                names.append(name)
    return names


def download_names(value: Dict[str, Any]) -> List[str]:
    names: List[str] = []
    for step in steps_of(value):
        uses = str(step.get("uses", ""))
        with_block = step.get("with")
        if uses.startswith("actions/download-artifact@") and isinstance(with_block, dict):
            for key in ("name", "pattern"):
                name = with_block.get(key)
                if isinstance(name, str):
                    names.append(name)
    return names


def upload_steps(value: Dict[str, Any]) -> List[Dict[str, Any]]:
    return [step for step in steps_of(value) if str(step.get("uses", "")).startswith("actions/upload-artifact@")]


def step_uses(value: Dict[str, Any], action: str) -> List[Dict[str, Any]]:
    return [step for step in steps_of(value) if str(step.get("uses", "")).startswith(action)]


def step_index(value: Dict[str, Any], needle: str) -> int:
    for index, step in enumerate(steps_of(value)):
        if needle in json.dumps(step, ensure_ascii=False, sort_keys=True):
            return index
    return -1


def needs_list(value: Dict[str, Any]) -> List[str]:
    needs = value.get("needs")
    if isinstance(needs, str):
        return [needs]
    if isinstance(needs, list):
        return [str(item) for item in needs]
    return []


def matrix_includes(value: Dict[str, Any]) -> List[Dict[str, Any]]:
    strategy = value.get("strategy")
    if not isinstance(strategy, dict):
        return []
    matrix = strategy.get("matrix")
    if not isinstance(matrix, dict):
        return []
    include = matrix.get("include")
    if not isinstance(include, list):
        return []
    return [entry for entry in include if isinstance(entry, dict)]


def check_required_files(report: Report, root: Path) -> None:
    missing = [rel for rel in REQUIRED_FILES if not (root / rel).is_file()]
    report.check(not missing, "required release files exist (%d)" % len(REQUIRED_FILES), "missing: " + ", ".join(missing))


def parse_workflows(report: Report, root: Path) -> Dict[str, Any]:
    folder = root / ".github" / "workflows"
    files = sorted(list(folder.glob("*.yml")) + list(folder.glob("*.yaml")))
    if not files:
        report.check(False, "workflow YAML files exist", "no .yml/.yaml under .github/workflows")
        return {}
    names = sorted(path.name for path in files)
    report.check(names == ["ci.yml", "release.yml"], "workflow set is exactly ci.yml and release.yml (no obsolete workflow files)", "got %r" % names)
    try:
        import yaml  # type: ignore
    except ImportError:
        report.check(False, "PyYAML is available for workflow validation", "install PyYAML (python -m pip install pyyaml)")
        return {}

    class UniqueKeyLoader(yaml.SafeLoader):
        pass

    def construct_unique_mapping(loader, node, deep=False):
        loader.flatten_mapping(node)
        seen = set()
        for key_node, _value_node in node.value:
            key = loader.construct_object(key_node, deep=deep)
            try:
                duplicate = key in seen
            except TypeError:
                duplicate = False
            if duplicate:
                raise yaml.constructor.ConstructorError(
                    "while constructing a mapping", node.start_mark,
                    "found duplicate key %r" % (key,), key_node.start_mark)
            seen.add(key)
        return yaml.SafeLoader.construct_mapping(loader, node, deep=deep)

    UniqueKeyLoader.add_constructor(
        yaml.resolver.BaseResolver.DEFAULT_MAPPING_TAG,
        lambda loader, node: construct_unique_mapping(loader, node, deep=False),
    )

    parsed: Dict[str, Any] = {}
    for path in files:
        rel = path.relative_to(root).as_posix()
        try:
            data = yaml.load(read_text(path), Loader=UniqueKeyLoader)
        except Exception as exc:
            report.check(False, "workflow YAML parses: " + rel, "%s: %s" % (type(exc).__name__, exc))
            continue
        jobs = data.get("jobs") if isinstance(data, dict) else None
        ok = isinstance(jobs, dict) and bool(jobs)
        report.check(ok, "workflow YAML parses with jobs: " + rel, "top-level YAML must be a mapping with a non-empty jobs mapping")
        if ok:
            parsed[rel] = data
    return parsed


def _triggers(wf: Dict[str, Any]) -> Any:
    value = wf.get("on")
    if value is None:
        value = wf.get(True)
    return value


def check_matrix(report: Report, job_name: str, value: Dict[str, Any]) -> None:
    includes = matrix_includes(value)
    by_rid = {str(item.get("rid")): item for item in includes}
    report.check(set(by_rid) == set(RIDS), "%s matrix covers all five RIDs" % job_name, "got %s" % sorted(by_rid))
    os_ok = True
    for rid, prefix in (("linux-x64", "ubuntu-"), ("linux-arm64", "ubuntu-"), ("win-x64", "windows-"), ("win-arm64", "windows-"), ("osx-arm64", "macos-")):
        os_name = str(by_rid.get(rid, {}).get("os", ""))
        if not os_name.startswith(prefix):
            os_ok = False
    report.check(os_ok, "%s matrix runs each RID on its native hosted OS family" % job_name, "%r" % by_rid)


def check_release_workflow(report: Report, wf: Dict[str, Any]) -> None:
    triggers = _triggers(wf)
    if isinstance(triggers, dict):
        report.check("workflow_dispatch" in triggers, "release workflow has workflow_dispatch")
        push = triggers.get("push")
        tags = push.get("tags") if isinstance(push, dict) else None
        tags_ok = (tags == "v*") or (isinstance(tags, list) and "v*" in tags)
        report.check(tags_ok, "release workflow runs for v* tag pushes", "push.tags=%r" % (tags,))
    else:
        report.check(False, "release workflow triggers are a mapping", "on=%r" % (triggers,))
    report.check(wf.get("permissions") == {"contents": "write"}, "release workflow can create a GitHub Release (permissions.contents=write)", "got permissions=%r" % (wf.get("permissions"),))
    report.check(isinstance(wf.get("concurrency"), (dict, str)), "release workflow defines a concurrency group")

    jobs = wf.get("jobs") if isinstance(wf.get("jobs"), dict) else {}
    wanted = ("meta", "gvisor", "cli", "desktop", "android", "ios", "assemble")
    report.check(all(name in jobs for name in wanted), "release defines meta/gvisor/cli/desktop/android/ios/assemble jobs", "found: " + ", ".join(sorted(jobs)))
    meta = job(jobs, "meta")
    gvisor = job(jobs, "gvisor")
    cli = job(jobs, "cli")
    desktop = job(jobs, "desktop")
    android = job(jobs, "android")
    ios = job(jobs, "ios")
    assemble = job(jobs, "assemble")

    concurrency = wf.get("concurrency")
    report.check(isinstance(concurrency, dict) and concurrency.get("group") == "release" and concurrency.get("cancel-in-progress") is False,
                 "release workflow serializes all release runs in one non-cancelling group", "got %r" % (concurrency,))
    meta_runs = run_text(meta)
    meta_full = job_text(meta)
    report.check("refs/tags/${tag}^{commit}" in meta_runs and "tag_commit" in meta_runs,
                 "release metadata resolves and validates the pushed tag commit before any signing")
    report.check("manual release $version requires an existing pushed tag" in meta_runs and "existing release $tag targets" in meta_runs,
                 "manual versioned runs and existing GitHub Releases must match the checked-out commit")
    report.check('if [ "$tag_commit" != "$COMMIT" ] && [ "$target" != "$COMMIT" ]; then' in meta_runs,
                 "existing GitHub Releases accept a branch targetCommitish when the tag resolves to the checked-out commit")
    report.check("fetch-depth\": 0" in meta_full and "fetch-tags\": true" in meta_full,
                 "release metadata fetches the tag refs needed for identity verification")

    check_matrix(report, "cli", cli)
    check_matrix(report, "desktop", desktop)

    helper_rids = ("win-x64", "win-arm64", "linux-x64", "linux-arm64", "osx-arm64", "osx-x64")
    gvisor_runs = run_text(gvisor)
    gvisor_full = job_text(gvisor)
    report.check("meta" in needs_list(gvisor), "gVisor helper job waits for release metadata")
    report.check("native/gvisor-helper/go.mod" in gvisor_full and "actions/setup-go@" in gvisor_full, "gVisor helper job sets up Go from the helper module")
    report.check("go vet ./..." in gvisor_runs, "gVisor helper job vets the Go module")
    report.check("scripts/native/build-gvisor-helper.sh" in gvisor_runs and all(rid in gvisor_runs for rid in helper_rids), "gVisor helper job builds every shipped RID from source", "got %r" % (gvisor_runs,))
    report.check("gvisor-helper -h" in gvisor_runs or "gvisor-helper\" -h" in gvisor_runs or "-h >/dev/null" in gvisor_runs, "gVisor helper job smoke-tests a built helper")
    gvisor_uploads = upload_names(gvisor)
    report.check(gvisor_uploads == ["gvisor-helper-" + rid for rid in helper_rids], "gVisor helper job uploads one helper artifact per shipped RID", "got %r" % (gvisor_uploads,))
    report.check(not any(name.startswith("release-") for name in gvisor_uploads), "gVisor helper artifacts are not consumed by assemble release-input")
    gvisor_paths = " ".join(str((step.get("with") or {}).get("path", "")) for step in upload_steps(gvisor))
    report.check(all(("native/" + rid + "/gvisor-helper") in gvisor_paths for rid in helper_rids), "gVisor helper artifacts upload the native/<rid> binaries")

    cli_runs = run_text(cli)
    cli_needs = needs_list(cli)
    report.check({"meta", "gvisor"} <= set(cli_needs), "CLI job waits for metadata and the gVisor helper", "needs=%r" % (cli_needs,))
    report.check("gvisor-helper-${{ matrix.rid }}" in download_names(cli), "CLI job downloads the gVisor helper for its RID", "got %r" % (download_names(cli),))
    report.check(0 <= step_index(cli, "gvisor-helper-${{ matrix.rid }}") < step_index(cli, "dotnet publish"), "CLI job installs the gVisor helper before publishing")
    report.check("src/TsubasaSharp.Cli/TsubasaSharp.Cli.csproj" in cli_runs, "CLI job publishes the real TsubasaSharp.Cli project")
    report.check("PublishAot=true" in cli_runs and "SelfContained=true" in cli_runs, "CLI job publishes a self-contained NativeAOT binary for every RID")
    report.check("scripts/release/package_cli.py" in cli_runs and "--smoke" in cli_runs, "CLI archives are packaged and smoke-checked by package_cli.py")
    report.check(all(member in cli_runs for member in ("wintun.dll", "wintun/LICENSE.txt", "wintun/PROVENANCE.txt")), "CLI job verifies the bundled Windows Wintun payload before packaging")
    report.check("packaging/windows/server" in cli_runs and "install-server.ps1" in cli_runs and "uninstall-server.ps1" in cli_runs, "Windows server archive receives the server install/uninstall scripts")
    report.check("packaging/linux" in cli_runs and "install.sh" in cli_runs and "uninstall.sh" in cli_runs and "tsubasa-sharp.service" in cli_runs, "Linux server archive receives install.sh, uninstall.sh and the systemd unit")
    report.check("release-cli-${{ matrix.rid }}" in upload_names(cli), "CLI job uploads artifact release-cli-<rid>", "got %r" % upload_names(cli))

    desktop_runs = run_text(desktop)
    desktop_needs = needs_list(desktop)
    report.check({"meta", "gvisor", "cli"} <= set(desktop_needs), "desktop job waits for metadata, the gVisor helper and the server archive", "needs=%r" % (desktop_needs,))
    report.check("gvisor-helper-${{ matrix.rid }}" in download_names(desktop), "desktop job downloads the gVisor helper for its RID", "got %r" % (download_names(desktop),))
    report.check(0 <= step_index(desktop, "gvisor-helper-${{ matrix.rid }}") < step_index(desktop, "dotnet publish"), "desktop job installs the gVisor helper before publishing")
    report.check("src/TsubasaSharp.App.Avalonia/TsubasaSharp.App.Avalonia.csproj" in desktop_runs, "desktop job publishes the real Avalonia app project")
    report.check("dotnet publish" in desktop_runs and "--self-contained true" in desktop_runs, "desktop job publishes a self-contained Avalonia app")
    report.check("PublishReadyToRun=true" in desktop_runs, "desktop job enables ReadyToRun")
    report.check("scripts/release/package_desktop.py" in desktop_runs and "--cli-archive" in desktop_runs, "desktop job packages app via package_desktop.py with the matching server archive")
    report.check(all(member in desktop_runs for member in ("wintun.dll", "wintun/LICENSE.txt", "wintun/PROVENANCE.txt")), "desktop job verifies the bundled Windows Wintun payload before packaging")
    report.check("release-cli-${{ matrix.rid }}" in download_names(desktop), "desktop job downloads the server artifact for its RID", "got %r" % download_names(desktop))
    report.check("release-desktop-${{ matrix.rid }}" in upload_names(desktop), "desktop job uploads artifact release-desktop-<rid>", "got %r" % upload_names(desktop))

    android_env = android.get("env") if isinstance(android.get("env"), dict) else {}
    tfm = android_env.get("ANDROID_TFM")
    report.check(tfm == "net11.0-android37.0", "Android job targets net11.0-android37.0", "ANDROID_TFM=%r" % (tfm,))
    android_runs = run_text(android)
    android_full = job_text(android)
    report.check("dotnet workload install android" in android_runs, "Android job installs the .NET Android workload")
    report.check("platforms;android-37.0" in android_runs and "build-tools;37.0.0" in android_runs, "Android job installs API 37 SDK/build tools")
    report.check("scripts/release/android_sign.py prepare" in android_runs and "scripts/release/android_sign.py collect" in android_runs, "Android job prepares and collects signing evidence")
    report.check("dotnet restore" in android_runs and '-p:TargetFramework="$ANDROID_TFM"' in android_runs, "Android job restores the workload TFM via TargetFramework")
    report.check("dotnet publish" in android_runs and '-f "$ANDROID_TFM"' in android_runs and "-p:AndroidKeyStore=true" in android_runs, "Android job publishes an explicitly signed APK")
    report.check("AndroidPackageFormat=apk" in android_runs and "AndroidEnableProfiledAot=false" in android_runs, "Android publish keeps APK format and disabled profiled AOT")
    for secret in ("ANDROID_KEYSTORE_BASE64", "ANDROID_KEYSTORE_PASSWORD", "ANDROID_KEY_ALIAS", "ANDROID_KEY_PASSWORD"):
        report.check("secrets." + secret in android_full, "Android signing reads GitHub secret " + secret)
    cleanup_ok = any(
        str(step.get("if", "")).strip() == "always()" and "rm -rf artifacts/release/android/signing" in str(step.get("run", ""))
        for step in steps_of(android)
    )
    report.check(cleanup_ok, "Android job removes ephemeral signing material even after failure")
    report.check("release-android" in upload_names(android), "Android job uploads artifact release-android", "got %r" % upload_names(android))
    report.check("artifacts/release/android/out/" in android_full and "GITHUB_STEP_SUMMARY" in android_runs, "Android job uploads collected APK/cert/hashes and reports signing info")

    ios_runs = run_text(ios)
    ios_full = job_text(ios)
    ios_runner = str(ios.get("runs-on", ""))
    report.check(ios_runner.startswith(("macos-", "xcode-27")), "iOS job runs on a macOS runner", "runs-on=%r" % (ios.get("runs-on"),))
    report.check("xcode-select --switch /Applications/Xcode_27.3.app" in ios_runs, "iOS job selects Xcode 27.3 for the .NET 11 iOS SDK")
    report.check("dotnet workload install ios" in ios_runs, "iOS job installs the .NET iOS workload")
    report.check("net11.0-ios" in ios_runs and "ios-arm64" in ios_runs, "iOS job publishes for net11.0-ios / ios-arm64")
    ios_steps = steps_of(ios)
    ios_step_names = [str(step.get("name")) for step in ios_steps]
    ios_by_name = {str(step.get("name")): step for step in ios_steps}
    gate = "steps.apple_signing.outputs.apple_signed == 'true'"
    ios_secrets = (
        "IOS_SIGNING_P12_BASE64", "IOS_SIGNING_P12_PASSWORD", "IOS_SIGNING_KEYCHAIN_PASSWORD",
        "IOS_TEAM_ID", "IOS_APP_PROVISIONING_PROFILE_BASE64", "IOS_EXTENSION_PROVISIONING_PROFILE_BASE64",
    )
    detect = ios_by_name.get("Detect optional Apple Developer signing secrets", {})
    detect_env = detect.get("env") or {}
    report.check(
        detect.get("id") == "apple_signing" and "scripts/release/ios_sign.py detect" in str(detect.get("run", ""))
        and all(name in detect_env and ("secrets." + name) in str(detect_env[name]) for name in ios_secrets),
        "iOS job detects all six optional Apple Developer signing secrets",
    )
    report.check(
        str((ios.get("outputs") or {}).get("apple_signed")) == "${{ steps.apple_signing.outputs.apple_signed }}",
        "iOS job exports whether the Apple Developer-signed IPA was produced",
    )
    adhoc_step = ios_by_name.get("Publish, ad-hoc sign and package iOS IPA", {})
    adhoc_run = str(adhoc_step.get("run", ""))
    report.check(
        bool(adhoc_step) and "if" not in adhoc_step and "EnableCodeSigning=false" in adhoc_run
        and "codesign --force --deep --sign -" in adhoc_run and "scripts/release/package_ios.py" in adhoc_run
        and "--signing apple" not in adhoc_run,
        "iOS job always builds the credential-free ad-hoc IPA via package_ios.py",
    )
    prepare_step = ios_by_name.get("Prepare Apple Developer signing identity (optional)", {})
    prepare_env = prepare_step.get("env") or {}
    report.check(
        str(prepare_step.get("if", "")).strip() == gate
        and "scripts/release/ios_sign.py prepare" in str(prepare_step.get("run", ""))
        and "--github-env \"$GITHUB_ENV\"" in str(prepare_step.get("run", ""))
        and all(name in prepare_env and ("secrets." + name) in str(prepare_env[name]) for name in ios_secrets),
        "iOS job imports the optional Apple Developer identity and profiles only when all secrets are configured",
    )
    signed_step = ios_by_name.get("Publish, sign and package Apple Developer iOS IPA", {})
    signed_run = str(signed_step.get("run", ""))
    signed_tokens = (
        "-p:EnableCodeSigning=true", "-p:CodesignRequireProvisioningProfile=true",
        '-p:CodesignKey="$TSUBASA_IOS_SIGNING_IDENTITY"',
        '-p:CodesignKeychain="$TSUBASA_IOS_SIGNING_KEYCHAIN"',
        '-p:TsubasaIosAppProvision="$TSUBASA_IOS_APP_PROFILE_UUID"',
        '-p:TsubasaIosExtensionProvision="$TSUBASA_IOS_EXTENSION_PROFILE_UUID"',
        '-p:ApplicationDisplayVersion="$VERSION"',
        '-p:ApplicationVersion="$BUILD_NUMBER"',
        "--signing apple --team-id \"$TSUBASA_IOS_TEAM_ID\"",
        "--signing-metadata \"$TSUBASA_IOS_SIGNING_METADATA\"",
        "--output-dir artifacts/release/ios-applesigned",
    )
    report.check(
        str(signed_step.get("if", "")).strip() == gate and all(token in signed_run for token in signed_tokens)
        and "-p:CodesignProvision=" not in signed_run and "-p:CodesignEntitlements=" not in signed_run
        and "codesign --force" not in signed_run and "codesign --deep" not in signed_run
        and "PlistBuddy" not in signed_run and "secrets." not in json.dumps(signed_step.get("env") or {}),
        "iOS Apple Developer publish signs host app and extension with their own profiles and packages without post-signing edits",
    )
    signed_upload = next(
        (step for step in upload_steps(ios) if str((step.get("with") or {}).get("name")) == "release-ios-applesigned"),
        None,
    )
    report.check(
        signed_upload is not None and str(signed_upload.get("if", "")).strip() == gate
        and str((signed_upload.get("with") or {}).get("path")) == "artifacts/release/ios-applesigned/",
        "iOS job uploads the Apple Developer-signed IPA as a separate gated artifact",
    )
    cleanup_step = ios_by_name.get("Remove ephemeral Apple signing material", {})
    cleanup_condition = str(cleanup_step.get("if", ""))
    cleanup_run = str(cleanup_step.get("run", ""))
    report.check(
        "always()" in cleanup_condition and gate in cleanup_condition
        and "security delete-keychain" in cleanup_run and "mobileprovision" in cleanup_run
        and "rm -rf \"$work\"" in cleanup_run,
        "iOS job removes the ephemeral keychain, profiles and signing material even after failure",
    )
    for earlier, later in (
        ("Publish, ad-hoc sign and package iOS IPA", "Prepare Apple Developer signing identity (optional)"),
        ("Prepare Apple Developer signing identity (optional)", "Publish, sign and package Apple Developer iOS IPA"),
        ("Publish, sign and package Apple Developer iOS IPA", "Upload Apple Developer-signed iOS artifact"),
        ("Upload Apple Developer-signed iOS artifact", "Remove ephemeral Apple signing material"),
    ):
        report.check(
            earlier in ios_step_names and later in ios_step_names and ios_step_names.index(earlier) < ios_step_names.index(later),
            "iOS job orders %s before %s" % (earlier, later),
        )
    report.check("scripts/release/package_ios.py" in ios_runs, "iOS job packages the IPA via package_ios.py")
    report.check("release-ios" in upload_names(ios), "iOS job uploads artifact release-ios", "got %r" % upload_names(ios))

    assemble_runs = run_text(assemble)
    report.check("scripts/release/build_release.py" in assemble_runs, "assemble job calls build_release.py")
    report.check("--release-input artifacts/release-input" in assemble_runs, "assemble job consumes downloaded platform artifacts")
    report.check("release-*" in download_names(assemble), "assemble job downloads release-* artifacts", "got %r" % download_names(assemble))
    assemble_full = job_text(assemble)
    for secret in ("RELEASE_SIGNING_KEY_PEM", "RELEASE_SIGNING_KEY_ID"):
        report.check("secrets." + secret in assemble_full, "assemble job reads GitHub secret " + secret)
    report.check("scripts/release/update_feed.py check" in assemble_runs, "assemble job independently checks the signed update feed")
    report.check("scripts/release/rollout_manifest.py verify" in assemble_runs, "assemble job independently verifies the signed Rollout manifest")
    report.check("sha256sum -c" in assemble_runs and "SHA256SUMS" in assemble_runs, "assemble job verifies SHA256SUMS")
    report.check(not upload_names(assemble) and not upload_steps(assemble), "assemble job attaches assets only to the GitHub Release (no Actions artifact upload)", "got %r" % (upload_names(assemble),))
    needs = assemble.get("needs")
    if isinstance(needs, str):
        needs = [needs]
    needed = set(needs) if isinstance(needs, list) else set()
    report.check({"meta", "cli", "desktop", "android", "ios"} <= needed, "assemble waits for meta, cli, desktop, android and ios jobs", "needs=%r" % (needs,))
    report.check("gh release view" in assemble_runs and "release create" in assemble_runs and "gh release upload" in assemble_runs and "--clobber" in assemble_runs, "assemble job creates or reuses the GitHub Release and uploads assets with --clobber")
    non_feed_upload = assemble_runs.find('gh release upload "$tag" "${non_feed_assets[@]}" --clobber')
    feed_upload = assemble_runs.find('gh release upload "$tag" ./update-feed.json --clobber')
    report.check(non_feed_upload >= 0 and feed_upload > non_feed_upload, "assemble job uploads other assets before the signed update feed", "non-feed=%r feed=%r" % (non_feed_upload, feed_upload))
    report.check('(cd "$out" && gh release upload "$tag" ./* --clobber)' not in assemble_runs, "assemble job never uploads the feed in the concurrent all-files batch")
    report.check("--notes-file" in assemble_runs and "RELEASE-NOTES.md" in assemble_runs, "GitHub Release uses the generated release notes")
    report.check("needs.ios.outputs.apple_signed" in assemble_full and "--require-ios-apple-signing" in assemble_runs, "assemble job requires Apple Developer-signed iOS evidence when the iOS job produced it")
    report.check("needs.meta.outputs.channel" in assemble_full and "--prerelease" in assemble_runs
                 and "edit_args+=(--prerelease=true)" in assemble_runs and "edit_args+=(--draft=true)" in assemble_runs
                 and "--prerelease=false" not in assemble_runs and "--draft=false" not in assemble_runs
                 and "isPrerelease" in assemble_runs,
                 "existing GitHub Releases only set draft/prerelease when requested; omitted flags preserve state on rerun")
    report.check("args+=(--draft)" in assemble_runs and "args+=(--prerelease)" in assemble_runs,
                 "new GitHub Releases honor the DRAFT input and non-stable channel as draft/prerelease")
    report.check(bool(re.search(r"GH_TOKEN.*github\.token", assemble_full)), "GitHub Release step authenticates with the workflow token")
    report.check("if ! gh release view" in assemble_runs, "GitHub Release creation is idempotent on re-run")

    for label, value in (("cli", cli), ("desktop", desktop), ("android", android), ("ios", ios)):
        cache_steps = step_uses(value, "actions/cache@")
        cache_ok = any(
            "~/.nuget/packages" in str((step.get("with") or {}).get("path", ""))
            and "hashFiles(" in str((step.get("with") or {}).get("key", ""))
            for step in cache_steps
        )
        report.check(cache_ok, label + " job caches NuGet packages keyed by project files")

    for label, value in (("cli", cli), ("desktop", desktop)):
        helper_download = step_index(value, "Install matching gVisor helper")
        helper_chmod = step_index(value, "Restore gVisor helper executable permission")
        publish_step = step_index(value, "dotnet publish")
        report.check(
            0 <= helper_download < helper_chmod < publish_step,
            label + " job restores the helper executable bit after artifact download and before publish",
            "download=%d chmod=%d publish=%d" % (helper_download, helper_chmod, publish_step),
        )

    expected_artifacts = {
        "release-cli-" + rid for rid in RIDS
    } | {
        "release-desktop-" + rid for rid in RIDS
    } | {"release-android", "release-ios", "release-ios-applesigned"} | {
        "gvisor-helper-" + rid for rid in helper_rids
    }
    all_upload_steps = []
    for job_name, job_value in jobs.items():
        if isinstance(job_value, dict):
            for step in upload_steps(job_value):
                all_upload_steps.append((job_name, step))
    actual_artifacts: List[str] = []
    for job_name, step in all_upload_steps:
        name = str((step.get("with") or {}).get("name"))
        job_value = jobs.get(job_name)
        if "${{ matrix.rid }}" in name and isinstance(job_value, dict):
            rids = [str(entry.get("rid")) for entry in matrix_includes(job_value)]
            actual_artifacts.extend(name.replace("${{ matrix.rid }}", rid) for rid in rids)
        else:
            actual_artifacts.append(name)
    report.check(
        set(actual_artifacts) == expected_artifacts and len(actual_artifacts) == len(expected_artifacts),
        "release uploads exactly the per-RID/component handoff artifacts (%d)" % len(expected_artifacts),
        "got %r" % (sorted(actual_artifacts),),
    )
    bad_retention = []
    for job_name, step in all_upload_steps:
        with_block = step.get("with") or {}
        retention = with_block.get("retention-days")
        if not isinstance(retention, int) or isinstance(retention, bool) or not 1 <= retention <= 3:
            bad_retention.append((job_name, with_block.get("name"), retention))
    report.check(not bad_retention, "release handoff artifacts use 1-3 day retention-days", "got %r" % (bad_retention,))

    release_secrets = set(re.findall(r"secrets\.([A-Za-z_][A-Za-z0-9_]*)", job_text(wf)))
    report.check(set(EXPECTED_SECRETS) <= release_secrets, "release workflow references all documented secret names", "found: " + ", ".join(sorted(release_secrets)))
    unexpected = sorted(release_secrets - set(EXPECTED_SECRETS))
    report.check(not unexpected, "release workflow uses no undocumented secrets", "unexpected: " + ", ".join(unexpected))
    all_runs = "\n".join(run_text(job(jobs, name)) for name in jobs)
    forbidden = re.findall(r"(?im)^\s*(?:git\s+push|twine\s+upload|docker\s+push)\b", all_runs)
    report.check(not forbidden, "release workflow never pushes git commits or uploads to other registries", "matched: %r" % (forbidden,))

    meta_runs = run_text(meta)
    report.check("version=" in meta_runs and "channel=" in meta_runs and "GITHUB_OUTPUT" in meta_runs, "meta job resolves and exports release version metadata")
    report.check("published_at=" in meta_runs and "commit=" in meta_runs, "meta job exports commit and published_at")
    report.check("workflow_dispatch" in meta_runs or "REF_TYPE" in meta_runs, "meta job handles tag push and manual dispatch versions")


def check_ci_workflow(report: Report, ci: Dict[str, Any]) -> None:
    triggers = _triggers(ci)
    report.check(isinstance(triggers, dict) and {"push", "pull_request", "workflow_dispatch", "schedule"} <= set(triggers),
                 "CI workflow runs on push, pull_request, workflow_dispatch and schedule",
                 "got %r" % (sorted(triggers) if isinstance(triggers, dict) else triggers,))
    if isinstance(triggers, dict):
        push = triggers.get("push") if isinstance(triggers.get("push"), dict) else {}
        pull_request = triggers.get("pull_request") if isinstance(triggers.get("pull_request"), dict) else {}
        report.check(
            not any(key in push for key in ("paths", "paths-ignore"))
            and not any(key in pull_request for key in ("paths", "paths-ignore")),
            "CI event filters never skip change detection for docs/tooling-only changes",
        )
        branches = push.get("branches")
        report.check(branches == ["main"] or (isinstance(branches, list) and "main" in branches), "CI push events target main")
        schedule = triggers.get("schedule")
        report.check(isinstance(schedule, list) and any(isinstance(item, dict) and bool(str(item.get("cron", "")).strip()) for item in schedule),
                     "CI defines a scheduled full-coverage run")
    else:
        report.check(False, "CI triggers are a mapping", "on=%r" % (triggers,))
    report.check(ci.get("permissions") == {"contents": "read"}, "CI workflow is read-only", "got permissions=%r" % (ci.get("permissions"),))
    report.check(isinstance(ci.get("concurrency"), (dict, str)), "CI workflow defines a concurrency group")
    jobs = ci.get("jobs") if isinstance(ci.get("jobs"), dict) else {}
    expected_jobs = ("changes", "checks", "build-test", "desktop-sanity", "android-sanity", "ios-sanity", "gvisor", "docs", "ci")
    for name in expected_jobs:
        report.check(name in jobs, "CI defines job " + name)
    steps: List[Dict[str, Any]] = []
    for value in jobs.values():
        if isinstance(value, dict):
            steps.extend(steps_of(value))
    runs = "\n".join(str(step.get("run", "")) for step in steps)
    checks = job(jobs, "checks")
    checks_runs = run_text(checks)
    report.check("scripts/ci/check-privacy.py" in runs, "CI runs the privacy regression scan")
    docs_job = job(jobs, "docs")
    report.check("scripts/ci/check-docs.py" in run_text(docs_job), "CI docs job runs the documentation link check")
    report.check("check-docs.py" not in checks_runs, "CI repository checks do not duplicate the documentation check")
    report.check("scripts/ci/check-package.py" in runs, "CI runs the packaging configuration check")
    report.check("scripts/ci/check-release.py" in runs, "CI runs the release configuration check")
    report.check("scripts/release/selftest.py" in runs, "CI runs the release tooling self-test")
    report.check("scripts/ci/test-affected.py" in checks_runs, "CI repository checks run the change-detection self-test")
    report.check("yaml.safe_load" in runs, "CI validates workflow YAML syntax")
    report.check("bash -n" in runs and "ParseFile" in runs, "CI lints shell and PowerShell packaging scripts")
    report.check("if" not in checks or not str(checks.get("if", "")).strip(), "CI repository checks always run")

    changes = job(jobs, "changes")
    changes_runs = run_text(changes)
    outputs = changes.get("outputs") if isinstance(changes.get("outputs"), dict) else {}
    for component in ("core", "desktop", "android", "ios", "gvisor", "docs", "checks"):
        report.check("steps.affected.outputs." + component in str(outputs.get(component, "")),
                     "CI changes job exports affected component " + component, "outputs=%r" % (outputs,))
    report.check("fetch-depth\": 0" in job_text(changes), "CI change detection checks out full git history")
    report.check("scripts/ci/affected.py" in changes_runs and "--github-output" in changes_runs and "--github-summary" in changes_runs,
                 "CI change detection runs affected.py and publishes outputs and a summary")
    report.check("github.event.pull_request.base.sha" in job_text(changes) and "github.event.pull_request.head.sha" in job_text(changes),
                 "CI pull_request change detection uses the PR base and head commits")
    report.check("github.event.before" in job_text(changes) and "0000000000000000000000000000000000000000" in changes_runs,
                 "CI push change detection uses the previous commit and handles new branches")
    report.check("args=(--full)" in changes_runs and "github.event_name" in job_text(changes),
                 "CI manual, scheduled and missing-base runs request full coverage")

    def assert_gate(job_name: str, output: str) -> None:
        value = job(jobs, job_name)
        condition = str(value.get("if", ""))
        report.check("changes" in needs_list(value) and ("needs.changes.outputs." + output + " == 'true'") in condition,
                     "CI %s runs only when changes.outputs.%s is true" % (job_name, output),
                     "needs=%r if=%r" % (value.get("needs"), value.get("if")))

    build_test = job(jobs, "build-test")
    assert_gate("build-test", "core")
    strategy = build_test.get("strategy") if isinstance(build_test.get("strategy"), dict) else {}
    matrix = strategy.get("matrix") if isinstance(strategy.get("matrix"), dict) else {}
    os_list = matrix.get("os") if isinstance(matrix.get("os"), list) else []
    report.check(set(os_list) == {"windows-latest", "ubuntu-latest"}, "CI build-test covers Windows and Ubuntu", "os=%r" % (os_list,))
    bt_runs = run_text(build_test)
    bt_full = job_text(build_test)
    report.check(
        "TsubasaSharp.Core.slnf" in bt_runs
        and "dotnet restore" in bt_runs and "dotnet build" in bt_runs and "dotnet test" in bt_runs
        and "TsubasaSharp.slnx" not in bt_runs,
        "CI build-test restores, builds and tests the core solution filter without the desktop app",
        "runs=%r" % (bt_runs,),
    )
    report.check("TSUBASA_AEAD_REQUIRE_NATIVE" in bt_full, "CI tests require the native AEAD backend")
    report.check("actions/cache@" in bt_full and "~/.nuget/packages" in bt_full, "CI build-test caches NuGet packages")

    desktop = job(jobs, "desktop-sanity")
    assert_gate("desktop-sanity", "desktop")
    desktop_runs = run_text(desktop)
    report.check("TsubasaSharp.App.Avalonia.csproj" in desktop_runs and "dotnet build" in desktop_runs,
                 "CI desktop sanity builds the desktop head for the default TFM")

    android = job(jobs, "android-sanity")
    assert_gate("android-sanity", "android")
    report.check("scripts/ci/check-mobile-metadata.py android" in run_text(android), "CI android sanity validates the Android project metadata")

    ios = job(jobs, "ios-sanity")
    assert_gate("ios-sanity", "ios")
    report.check("scripts/ci/check-mobile-metadata.py ios" in run_text(ios), "CI iOS sanity validates the iOS project metadata")
    report.check("scripts/ci/validate_ios_tunnel.py" in run_text(ios), "CI iOS sanity validates the packet tunnel extension, entitlements and source contracts")

    gvisor = job(jobs, "gvisor")
    assert_gate("gvisor", "gvisor")
    gvisor_runs = run_text(gvisor)
    gvisor_full = job_text(gvisor)
    report.check("actions/setup-go@" in gvisor_full and "native/gvisor-helper/go.mod" in gvisor_full, "CI gVisor helper job sets up Go from the helper module")
    report.check("go vet ./..." in gvisor_runs and "scripts/native/build-gvisor-helper.sh" in gvisor_runs, "CI gVisor helper job vets and builds the Go helper")
    report.check(all(rid in gvisor_runs for rid in ("win-x64", "win-arm64", "linux-x64", "linux-arm64", "osx-arm64", "osx-x64")),
                 "CI gVisor helper job checks every shipped helper RID")
    report.check("-h >/dev/null" in gvisor_runs, "CI gVisor helper job smoke-tests the Linux x64 helper")

    docs = job(jobs, "docs")
    assert_gate("docs", "docs")
    report.check("scripts/ci/check-docs.py" in run_text(docs), "CI docs job checks documentation links")

    aggregate = job(jobs, "ci")
    aggregate_needs = set(needs_list(aggregate))
    required_needs = {"changes", "checks", "build-test", "desktop-sanity", "android-sanity", "ios-sanity", "gvisor", "docs"}
    report.check(required_needs <= aggregate_needs, "CI aggregate job waits for every component job", "needs=%r" % (sorted(aggregate_needs),))
    report.check(str(aggregate.get("if", "")).strip() == "always()", "CI aggregate job always reports a result")
    aggregate_full = job_text(aggregate)
    aggregate_runs = run_text(aggregate)
    report.check("toJSON(needs)" in aggregate_full and "\"success\", \"skipped\"" in aggregate_runs,
                 "CI aggregate job accepts only success or skipped dependencies")

    report.check(all(not upload_steps(value) for value in jobs.values() if isinstance(value, dict)), "CI uploads no persistent Actions artifacts")
    all_ci_text = json.dumps(ci)
    report.check(not re.search(r"\bm[01]-[a-z]", all_ci_text, re.IGNORECASE), "CI workflow contains no obsolete milestone workflow references")


def check_solution_filter(report: Report, root: Path) -> None:
    solution = root / "TsubasaSharp.slnx"
    filter_path = root / "TsubasaSharp.Core.slnf"
    if not solution.is_file() or not filter_path.is_file():
        report.check(False, "core solution filter exists alongside TsubasaSharp.slnx")
        return
    try:
        data = json.loads(read_text(filter_path))
        solution_projects: List[str] = []
        for element in ET.parse(solution).getroot().iter():
            if element.tag.rsplit("}", 1)[-1] == "Project":
                path = element.attrib.get("Path")
                if path:
                    solution_projects.append(path.replace("\\", "/"))
        filter_solution = data.get("solution") if isinstance(data, dict) else None
        filter_projects = filter_solution.get("projects") if isinstance(filter_solution, dict) else None
    except Exception as exc:
        report.check(False, "core solution filter parses", "%s: %s" % (type(exc).__name__, exc))
        return
    expected = [path for path in solution_projects if path != DESKTOP_APP_PROJECT]
    report.check(isinstance(filter_solution, dict) and filter_solution.get("path") == "TsubasaSharp.slnx",
                 "core solution filter points at TsubasaSharp.slnx")
    report.check(isinstance(filter_projects, list) and filter_projects == expected,
                 "core solution filter contains every solution project except App.Avalonia",
                 "filter=%r expected=%r" % (filter_projects, expected))
    report.check(isinstance(filter_projects, list) and DESKTOP_APP_PROJECT not in filter_projects and len(filter_projects) == len(expected),
                 "core solution filter excludes only the desktop app and keeps the test projects")


def check_ci_change_detection(report: Report, root: Path) -> None:
    path = root / "scripts" / "ci" / "affected.py"
    try:
        spec = importlib.util.spec_from_file_location("tsubasa_affected", path)
        if spec is None or spec.loader is None:
            raise RuntimeError("cannot load affected.py")
        module = importlib.util.module_from_spec(spec)
        sys.modules["tsubasa_affected"] = module
        spec.loader.exec_module(module)
        graph = module.load_graph(root)
    except Exception as exc:
        report.check(False, "affected.py imports and loads the project graph", "%s: %s" % (type(exc).__name__, exc))
        return
    all_components = {"core", "desktop", "android", "ios", "gvisor", "docs", "checks"}
    report.check(set(module.COMPONENTS) == all_components, "affected.py exports every CI component", "got %r" % (module.COMPONENTS,))
    scenarios = (
        ("server-only change does not build clients", ("src/TsubasaSharp.Cli/Program.cs",), {"core", "checks"}),
        ("iOS-only change does not trigger Android", ("src/TsubasaSharp.App.Avalonia/Platforms/iOS/AppDelegate.cs",), {"ios", "checks"}),
        ("Android-only change does not trigger iOS", ("src/TsubasaSharp.App.Avalonia/Platforms/Android/AndroidManifest.xml",), {"android", "checks"}),
        ("desktop-only app file triggers only desktop", ("src/TsubasaSharp.App.Avalonia/Program.cs",), {"desktop", "checks"}),
        ("shared client core triggers every dependent", ("src/TsubasaSharp.Client.Core/ClientOptions.cs",), {"core", "desktop", "android", "ios", "checks"}),
        ("shared app file triggers all app heads without core build", ("src/TsubasaSharp.App.Avalonia/MainWindow.axaml",), {"desktop", "android", "ios", "checks"}),
        ("data-plane dependency triggers every tunnel head and core", ("src/TsubasaSharp.Dns/DnsClient.cs", "src/TsubasaSharp.Tun.Runtime/TunRuntime.cs"), {"core", "desktop", "android", "ios", "checks"}),
        ("linked iOS tunnel source triggers its desktop test project", ("src/TsubasaSharp.App.Avalonia/Platforms/iOS/Shared/IosTunnelConstants.cs",), {"core", "ios", "checks"}),
        ("linked Android rule source triggers its desktop test project", ("src/TsubasaSharp.App.Avalonia/Platforms/Android/TsubasaVpnOptions.cs",), {"core", "android", "checks"}),
        ("desktop-only dependency does not trigger mobile", ("src/TsubasaSharp.SystemProxy/WindowsProxy.cs",), {"core", "desktop", "checks"}),
        ("docs-only change builds no code", ("docs/en/development.md", "README.md"), {"docs", "checks"}),
        ("packaging change is documentation-only", ("packaging/linux/install.sh",), {"docs", "checks"}),
        ("workflow tooling change only runs checks", (".github/workflows/ci.yml",), {"checks"}),
        ("native Crypto input triggers core and every tunnel head", ("native/linux-x64/libtsubasa_awslc.so",), {"core", "desktop", "android", "ios", "checks"}),
        ("rule data triggers core, every tunnel head, docs and checks", ("data/rule-data/manifest.json",), {"core", "desktop", "android", "ios", "docs", "checks"}),
        ("gVisor helper source and binaries trigger helper/core/desktop", ("native/gvisor-helper/main.go", "native/win-x64/gvisor-helper.exe"), {"core", "desktop", "gvisor", "checks"}),
        ("gVisor build script triggers only helper checks", ("scripts/native/build-gvisor-helper.sh",), {"gvisor", "checks"}),
        ("Wintun payload triggers CLI and desktop builds only", ("native/win-x64/wintun/wintun.dll", "native/win-arm64/wintun/LICENSE.txt"), {"core", "desktop", "checks"}),
        ("WinDivert payload triggers only Windows CLI and desktop builds", ("native/win-x64/WinDivert.dll", "native/win-x64/WinDivert64.sys", "native/win-x64/LICENSE.WinDivert", "native/win-x64/NOTICE.WinDivert"), {"core", "desktop", "checks"}),
        ("unknown path falls back to full coverage", ("benchmarks/oracle/go.mod",), all_components),
    )
    for label, files, expected in scenarios:
        result = module.compute(list(files), root, graph)
        actual = {name for name, enabled in result["components"].items() if enabled}
        report.check(actual == expected, "affected components: " + label,
                     "expected %r, got %r" % (sorted(expected), sorted(actual)))
    full = module.full_result(mode="full")
    report.check(all(full["components"].values()), "affected components: full mode enables every component")


def check_workflow_bash_syntax(report: Report, root: Path) -> None:
    bash = shutil.which("bash")
    if not bash:
        report.skip("embedded workflow bash syntax", "bash not found on PATH")
        return
    try:
        import yaml  # type: ignore
    except ImportError:
        report.skip("embedded workflow bash syntax", "PyYAML is not installed")
        return
    workflows = sorted((root / ".github" / "workflows").glob("*.yml"))
    checked = 0
    failures: List[str] = []
    for path in workflows:
        try:
            data = yaml.safe_load(read_text(path))
        except Exception:
            continue
        jobs_block = data.get("jobs") if isinstance(data, dict) else None
        if not isinstance(jobs_block, dict):
            continue
        for job_id, value in jobs_block.items():
            if not isinstance(value, dict):
                continue
            runs_on = str(value.get("runs-on", ""))
            for index, step in enumerate(steps_of(value)):
                script = step.get("run")
                if not isinstance(script, str) or not script.strip():
                    continue
                shell = step.get("shell")
                if shell is None and "windows" in runs_on:
                    continue
                if shell not in (None, "bash"):
                    continue
                with tempfile.NamedTemporaryFile("w", suffix=".sh", delete=False, encoding="utf-8", newline="\n") as handle:
                    handle.write(script)
                    temp_path = handle.name
                try:
                    result = subprocess.run([bash, "-n", temp_path], capture_output=True, text=True)
                finally:
                    Path(temp_path).unlink(missing_ok=True)
                checked += 1
                if result.returncode != 0:
                    failures.append("%s:%s:%s: %s" % (path.name, job_id, step.get("name", index), result.stderr.strip()))
    report.check(checked > 0 and not failures, "embedded workflow bash syntax (%d steps)" % checked, "; ".join(failures[:8]))


def check_release_tooling(report: Report, root: Path) -> None:
    release_dir = root / "scripts" / "release"
    if str(release_dir) not in sys.path:
        sys.path.insert(0, str(release_dir))
    try:
        import android_sign  # type: ignore
        import build_release  # type: ignore
        import ios_sign  # type: ignore
        import package_cli  # type: ignore
        import package_desktop  # type: ignore
        import package_ios  # type: ignore
    except Exception as exc:
        report.check(False, "release tooling modules import", "%s: %s" % (type(exc).__name__, exc))
        return
    report.check(tuple(build_release.CLI_RIDS) == RIDS, "build_release.CLI_RIDS lists the five server RIDs", "got %r" % (build_release.CLI_RIDS,))
    report.check(tuple(build_release.DESKTOP_RIDS) == RIDS, "build_release.DESKTOP_RIDS lists the five desktop RIDs", "got %r" % (build_release.DESKTOP_RIDS,))
    report.check(tuple(package_desktop.SUPPORTED_RIDS) == RIDS, "package_desktop.SUPPORTED_RIDS lists the five desktop RIDs", "got %r" % (package_desktop.SUPPORTED_RIDS,))
    report.check(
        package_cli.WINTUN_VERSION == "0.14.1"
        and package_cli.WINTUN_ARCHIVE_SHA256 == "07c256185d6ee3652e09fa55c0b673e2624b565e02c4b9091c79ca7d2f24ef51"
        and package_cli.WINTUN_LICENSE_SHA256 == "183adac21e7d96c508c8fd34d394b7b6708bc81564ad1bad61ab66143a008cd2"
        and package_cli.WINTUN_DLL_SHA256 == {
            "win-x64": "e5da8447dc2c320edc0fc52fa01885c103de8c118481f683643cacc3220dafce",
            "win-arm64": "f7ba89005544be9d85231a9e0d5f23b2d15b3311667e2dad0debd344918a3f80",
        }
        and package_cli.WINTUN_PE_MACHINE == {"win-x64": 0x8664, "win-arm64": 0xaa64},
        "release tooling pins official Wintun 0.14.1 hashes and Windows architectures",
    )
    for rid in ("win-x64", "win-arm64"):
        vendor_dir = root / "native" / rid / "wintun"
        with tempfile.TemporaryDirectory() as temporary:
            staged = Path(temporary)
            (staged / "wintun").mkdir()
            shutil.copy2(vendor_dir / "wintun.dll", staged / "wintun.dll")
            shutil.copy2(vendor_dir / "LICENSE.txt", staged / "wintun" / "LICENSE.txt")
            shutil.copy2(vendor_dir / "PROVENANCE.txt", staged / "wintun" / "PROVENANCE.txt")
            try:
                package_cli.verify_wintun_payload(staged, rid)
            except Exception as exc:
                report.check(False, "vendored Wintun payload matches the pinned official " + rid + " release", "%s: %s" % (type(exc).__name__, exc))
            else:
                report.check(True, "vendored Wintun payload matches the pinned official " + rid + " release")
    for script_name in ("package_cli.py", "package_desktop.py", "build_release.py"):
        report.check("verify_wintun_payload" in read_text(release_dir / script_name), script_name + " validates the bundled Wintun payload before releasing it")
    for head_label, head_path in (
        ("CLI", "src/TsubasaSharp.Cli/TsubasaSharp.Cli.csproj"),
        ("desktop", "src/TsubasaSharp.App.Avalonia/TsubasaSharp.App.Avalonia.csproj"),
    ):
        head_project = read_text(root / head_path)
        report.check(
            all(token in head_project for token in ("TsubasaWintunRid", "RuntimeIdentifier", "win-x64", "win-arm64", "wintun.dll", "wintun/LICENSE.txt", "wintun/PROVENANCE.txt")),
            head_label + " project carries the target-RID Wintun payload into Windows builds",
        )
    report.check(tuple(build_release.INSTALLER_FILES) == INSTALLERS, "build_release.INSTALLER_FILES matches the four bilingual installer scripts", "got %r" % (build_release.INSTALLER_FILES,))
    report.check(tuple(build_release.BOOTSTRAP_FILES) == BOOTSTRAPS, "build_release.BOOTSTRAP_FILES lists the four release-root one-click entry scripts", "got %r" % (build_release.BOOTSTRAP_FILES,))
    expected_cli = {
        "win-x64": "tsubasa-sharp-1.2.3-win-x64.zip",
        "win-arm64": "tsubasa-sharp-1.2.3-win-arm64.zip",
        "linux-x64": "tsubasa-sharp-1.2.3-linux-x64.tar.gz",
        "linux-arm64": "tsubasa-sharp-1.2.3-linux-arm64.tar.gz",
        "osx-arm64": "tsubasa-sharp-1.2.3-osx-arm64.tar.gz",
    }
    report.check(all(build_release.cli_archive_name("1.2.3", rid) == name for rid, name in expected_cli.items()), "server archive names are deterministic for all five RIDs")
    expected_desktop = {rid: "tsubasa-sharp-client-1.2.3-" + rid + (".zip" if rid.startswith("win-") else ".tar.gz") for rid in RIDS}
    report.check(all(build_release.desktop_archive_name("1.2.3", rid) == name for rid, name in expected_desktop.items()), "desktop archive names are deterministic for all five RIDs")
    report.check(build_release.android_apk_name("1.2.3") == "tsubasa-sharp-android-1.2.3-universal.apk", "Android APK asset name is versioned and universal")
    report.check(build_release.android_certificate_names("1.2.3") == ("tsubasa-sharp-android-1.2.3-universal.cert.pem", "tsubasa-sharp-android-1.2.3-universal.cert.der"), "Android certificate asset names are versioned")
    report.check(build_release.ios_ipa_name("1.2.3") == "tsubasa-sharp-ios-1.2.3-selfsigned.ipa", "iOS IPA asset name is versioned and self-signed")
    report.check(build_release.ios_applesigned_ipa_name("1.2.3") == "tsubasa-sharp-ios-1.2.3-applesigned.ipa", "Apple Developer-signed iOS IPA name is versioned and distinct from the self-signed IPA")
    report.check(
        package_ios.ios_ipa_filename("1.2.3") == build_release.ios_ipa_name("1.2.3")
        and package_ios.ios_ipa_filename("1.2.3", "apple") == build_release.ios_applesigned_ipa_name("1.2.3"),
        "package_ios emits the selfsigned or applesigned name for the selected signing mode",
    )
    report.check(
        tuple(ios_sign.SIGNING_MODES) == ("adhoc", "apple")
        and len(ios_sign.REQUIRED_SIGNING_ENV) == 6 and set(ios_sign.REQUIRED_SIGNING_ENV) <= set(EXPECTED_SECRETS),
        "ios_sign defines ad-hoc and Apple modes driven by the six documented signing secrets",
    )
    report.check(
        build_release.IOS_APPLE_SIGNED_INPUT == "release-ios-applesigned"
        and build_release.IOS_SIGNING_EVIDENCE == "ios-signing.json" == package_ios.APPLE_EVIDENCE_FILENAME,
        "Apple Developer-signed iOS handoff uses its own artifact directory and signing evidence file",
    )
    report.check(package_ios.IPA_PREFIX == "Payload/TsubasaSharp.App.app/", "iOS IPA uses a single Payload/TsubasaSharp.App.app prefix", "got %r" % package_ios.IPA_PREFIX)
    report.check(build_release.IOS_BUNDLE_ID == "io.github.aloento.tsubasharp" and package_desktop.BUNDLE_ID == "io.github.aloento.tsubasharp" and package_ios.BUNDLE_ID == "io.github.aloento.tsubasharp", "bundle id is consistent across iOS, macOS and release metadata")
    report.check(build_release.NOTES_FILE == "RELEASE-NOTES.md", "release notes file is RELEASE-NOTES.md")
    notes = build_release._notes_markdown(
        version="1.2.3", commit="0" * 40, channel="stable", mode=build_release.MODE_PROVIDED, android_mode=build_release.MODE_DEMO,
    )
    report.check(
        "Android client includes a VPN-service tunnel engine" in notes and "no production tunnel engine" not in notes and "embeds a Network Extension packet-tunnel provider" in notes and "shared-UI preview" not in notes and "self-signed IPA cannot activate the extension" in notes,
        "release notes distinguish the Android VpnService client from the ad-hoc signed iOS build and its signing limits",
    )
    report.check(
        all(token in notes for token in ("Post-quantum sessions", "Upstream stream transport", "Multipath and roaming", "QUIC look", "Layer 3 VPN", "Windows and macOS capture", "Wintun 0.14.1", "WinDivert", "macOS now has a utun TUN host", "GUI profiles provide a carrier picker")),
        "release notes summarize the post-quantum, stream, multipath, look, layer 3, Windows/macOS capture and desktop changes",
    )
    report.check(
        "Windows service `TsubasaSharpServer`" in notes and "per-user Scheduled Task" not in notes and "not a Windows SCM service" not in notes,
        "release notes describe the installed Windows SCM service instead of the retired per-user task",
    )
    apple_stub = {
        "file": build_release.ios_applesigned_ipa_name("1.2.3"),
        "teamId": "AB12CD34EF",
        "identity": "Apple Distribution: Example (AB12CD34EF)",
        "evidence": "ios-signing.json",
    }
    apple_notes = build_release._notes_markdown(
        version="1.2.3", commit="0" * 40, channel="stable", mode=build_release.MODE_PROVIDED,
        android_mode=build_release.MODE_DEMO, ios_apple=apple_stub,
    )
    report.check(
        apple_stub["file"] in apple_notes and "AB12CD34EF" in apple_notes
        and "ios-signing.json" in apple_notes and "Android client includes a VPN-service tunnel engine" in apple_notes
        and "self-signed IPA cannot activate the extension" in apple_notes,
        "release notes list the Apple Developer-signed IPA with its team and evidence while keeping the Android caveat",
    )
    apple_readme = build_release._readme_text(
        version="1.2.3", commit="0" * 40, channel="stable",
        published_at="2026-01-01T00:00:00Z", generated_at="2026-01-01T00:00:00Z", ios_apple=apple_stub,
    )
    report.check(
        apple_stub["file"] in apple_readme and "ios-signing.json" in apple_readme and build_release.ios_ipa_name("1.2.3") in apple_readme,
        "README lists both iOS IPA assets and the signing evidence when Apple Developer signing is configured",
    )
    report.check(
        "TsubasaSharpServer" in apple_readme and "per-user Scheduled Task that runs the server at logon" not in apple_readme and "not a Windows SCM service" not in apple_readme,
        "generated release README describes the Windows SCM service instead of the retired per-user task",
    )
    report.check(
        all(name in apple_readme for name in BOOTSTRAPS) and "TSUBASA_VERSION" in apple_readme and "macOS server" in apple_readme,
        "generated release README lists the one-click entry scripts and the macOS server alternative",
    )
    report.check(
        all(name in apple_notes for name in BOOTSTRAPS) and "TSUBASA_VERSION" in apple_notes and "8443" in apple_notes,
        "generated release notes list the one-click entry scripts and the macOS server alternative",
    )
    android_stub = {"mode": build_release.MODE_DEMO, "certSha256": "0" * 64, "certSha256Fingerprint": ":".join(["00"] * 32)}
    adhoc_signing = build_release._signing_text(
        version="1.2.3", commit="0" * 40, mode=build_release.MODE_PROVIDED, key_id="test-key",
        public_sha="0" * 64, android=android_stub,
    )
    apple_signing = build_release._signing_text(
        version="1.2.3", commit="0" * 40, mode=build_release.MODE_PROVIDED, key_id="test-key",
        public_sha="0" * 64, android=android_stub, ios_apple=apple_stub,
    )
    report.check(
        "ad-hoc" in adhoc_signing and "applesigned" not in adhoc_signing
        and "Apple Developer-signed IPA (optional):" in apple_signing and apple_stub["file"] in apple_signing
        and "ios-signing.json" in apple_signing,
        "SIGNING.txt records the Apple Developer-signed IPA only when it was produced",
    )
    report.check(
        "--require-ios-apple-signing" in build_release.build_parser().format_help(),
        "build_release CLI can require the Apple Developer-signed iOS artifact",
    )
    cli_help = package_cli.build_parser().format_help() if hasattr(package_cli, "build_parser") else ""
    report.check("--extra-file" in cli_help or "--extra-file" in read_text(release_dir / "package_cli.py"), "package_cli exposes --extra-file")
    android_src = read_text(release_dir / "android_sign.py")
    report.check("tsubasa-sharp-android-{version}-universal" in android_src, "android_sign produces the versioned universal APK base name")
    selftest_src = read_text(release_dir / "selftest.py")
    report.check("package_ios" in selftest_src and "ios_ipa_layout_has_single_payload_prefix" in selftest_src, "selftest covers the iOS IPA layout")
    report.check(
        "ios_sign_profile_validation_and_keychain_preparation" in selftest_src
        and "ios_apple_signed_packaging_and_release" in selftest_src,
        "selftest covers Apple Developer signing validation, preparation and the signed IPA release path",
    )
    report.check("build_release_ephemeral_bundle_and_installers" in selftest_src, "selftest covers the assembled release bundle and installer scripts")
    windivert_files = ("WinDivert.dll", "WinDivert64.sys", "LICENSE.WinDivert", "NOTICE.WinDivert")
    report.check(
        package_cli.WINDIVERT_RID == "win-x64" and tuple(package_cli.WINDIVERT_RUNTIME_FILES) == windivert_files,
        "the WinDivert runtime payload is pinned to win-x64 and lists four shipped files",
    )
    windivert_root = root / "native" / "win-x64"
    report.check(all((windivert_root / name).is_file() for name in windivert_files), "native/win-x64 contains the WinDivert binaries, license and notice")
    expected_windivert_hashes = {
        "WinDivert.dll": "c1e060ee19444a259b2162f8af0f3fe8c4428a1c6f694dce20de194ac8d7d9a2",
        "WinDivert64.sys": "8da085332782708d8767bcace5327a6ec7283c17cfb85e40b03cd2323a90ddc2",
    }
    actual_windivert_hashes = {
        name: hashlib.sha256((windivert_root / name).read_bytes()).hexdigest()
        for name in expected_windivert_hashes if (windivert_root / name).is_file()
    }
    report.check(actual_windivert_hashes == expected_windivert_hashes, "vendored WinDivert binaries match the pinned official x64 SHA-256 values", "got %r" % (actual_windivert_hashes,))
    report.check(
        [path.relative_to(root).as_posix() for path in (root / "native").glob("*/WinDivert.dll")] == ["native/win-x64/WinDivert.dll"],
        "WinDivert is staged only for the win-x64 RID",
    )
    fake_tcp_project = read_text(root / "src" / "TsubasaSharp.FakeTcp" / "TsubasaSharp.FakeTcp.csproj")
    report.check(
        all(name in fake_tcp_project for name in windivert_files) and "TsubasaWinDivertRid" in fake_tcp_project and "win-x64" in fake_tcp_project,
        "FakeTcp project copies the four WinDivert files for win-x64 only",
    )
    report.check("WinDivert64.sys" in selftest_src and "WINDIVERT_RUNTIME_FILES" in selftest_src, "selftest covers the WinDivert archive payload requirements")


def check_shell_syntax(report: Report, root: Path) -> None:
    packaging = root / "packaging"
    scripts = sorted(p for p in packaging.rglob("*") if p.is_file() and p.suffix in (".sh", ".zsh")) if packaging.is_dir() else []
    if not scripts:
        report.check(False, "packaging shell scripts exist", "no .sh/.zsh files found")
        return
    bash = shutil.which("bash")
    if not bash:
        report.skip("bash -n syntax (%d files)" % len(scripts), "bash not found on PATH")
    else:
        for path in scripts:
            rel = path.relative_to(root).as_posix()
            result = subprocess.run([bash, "-n", rel], cwd=root, capture_output=True, text=True)
            report.check(result.returncode == 0, "bash -n " + rel, (result.stderr or result.stdout).strip())
    zsh_scripts = [p for p in scripts if p.suffix == ".zsh"]
    if zsh_scripts:
        zsh = shutil.which("zsh")
        if not zsh:
            report.skip("zsh -n syntax (%d files)" % len(zsh_scripts), "zsh not found on PATH; CI runs bash -n there")
        else:
            for path in zsh_scripts:
                rel = path.relative_to(root).as_posix()
                result = subprocess.run([zsh, "-n", rel], cwd=root, capture_output=True, text=True)
                report.check(result.returncode == 0, "zsh -n " + rel, (result.stderr or result.stdout).strip())


def check_powershell_syntax(report: Report, root: Path) -> None:
    files = sorted(p for p in (root / "packaging").rglob("*.ps1")) if (root / "packaging").is_dir() else []
    if not files:
        report.check(False, "PowerShell packaging scripts exist", "no .ps1 files under packaging")
        return
    pwsh = shutil.which("pwsh")
    if not pwsh:
        report.skip("PowerShell parser (%d files)" % len(files), "pwsh not found on PATH; CI runs the parser on ubuntu-latest")
        return
    for path in files:
        rel = path.relative_to(root).as_posix()
        quoted = rel.replace("'", "''")
        program = (
            "$tokens = $null; $errors = $null; "
            "[System.Management.Automation.Language.Parser]::ParseFile('" + quoted + "', [ref]$tokens, [ref]$errors) | Out-Null; "
            "if ($errors -and $errors.Count -gt 0) { $errors | ForEach-Object { [Console]::Error.WriteLine($_.Extent.StartLineNumber.ToString() + ': ' + $_.Message) }; exit 1 }"
        )
        result = subprocess.run([pwsh, "-NoProfile", "-NonInteractive", "-Command", program], cwd=root, capture_output=True, text=True)
        report.check(result.returncode == 0, "PowerShell parser " + rel, (result.stderr or result.stdout).strip())


def check_python_syntax(report: Report, root: Path) -> None:
    files = sorted((root / "scripts" / "release").glob("*.py"))
    files += sorted((root / "scripts" / "ci").glob("*.py"))
    for rel in ("scripts/ci/check-release.py", "scripts/ci/check-package.py"):
        path = root / rel
        if path.is_file() and path not in files:
            files.append(path)
    bad: List[str] = []
    for path in files:
        rel = path.relative_to(root).as_posix()
        try:
            compile(path.read_text(encoding="utf-8"), rel, "exec")
        except (SyntaxError, ValueError) as exc:
            bad.append(rel + ": " + str(exc))
    report.check(bool(files) and not bad, "Python syntax (%d release/checker modules)" % len(files), "; ".join(bad))


def load_privacy_rules(root: Path):
    source = root / "scripts" / "ci" / "check-privacy.py"
    spec = importlib.util.spec_from_file_location("tsubasa_check_privacy", source)
    if spec is None or spec.loader is None:
        raise RuntimeError("cannot load scripts/ci/check-privacy.py")
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module.RULES


def scope_files(root: Path) -> List[Path]:
    files: List[Path] = []
    for rel_base in (".github/workflows", "packaging", "scripts/release", "src/TsubasaSharp.App.Avalonia"):
        base = root / rel_base
        if not base.is_dir():
            continue
        for path in sorted(base.rglob("*")):
            if not path.is_file():
                continue
            parts = set(path.parts)
            if "__pycache__" in parts or "bin" in path.parts or "obj" in path.parts:
                continue
            if "Platforms" in path.parts and "Android" in path.parts and "Resources" in path.parts:
                continue
            if path.suffix.lower() in (".pyc", ".pyo", ".zip", ".gz", ".tar", ".apk", ".png", ".ico", ".dll", ".exe", ".so", ".dylib"):
                continue
            files.append(path)
    for rel in (
        "scripts/ci/check-release.py",
        "scripts/ci/check-package.py",
        "scripts/ci/affected.py",
        "scripts/ci/check-mobile-metadata.py",
        "scripts/ci/validate_ios_tunnel.py",
        "scripts/ci/test-affected.py",
    ):
        path = root / rel
        if path.is_file():
            files.append(path)
    return sorted(set(files))


def check_scope_privacy_and_markers(report: Report, root: Path) -> None:
    try:
        rules = load_privacy_rules(root)
    except Exception as exc:
        report.check(False, "privacy rules load", "%s: %s" % (type(exc).__name__, exc))
        return
    files = scope_files(root)
    scanned = 0
    findings: List[str] = []
    markers: List[str] = []
    for path in files:
        raw = path.read_bytes()
        if b"\0" in raw[:4096]:
            continue
        try:
            text = raw.decode("utf-8")
        except UnicodeDecodeError:
            continue
        scanned += 1
        rel = path.relative_to(root).as_posix()
        for lineno, line in enumerate(text.splitlines(), 1):
            for category, pattern in rules:
                if pattern.search(line):
                    findings.append("%s:%d:%s" % (rel, lineno, category))
            if MARKER_RE.search(line):
                markers.append("%s:%d" % (rel, lineno))
    report.check(not findings, "privacy scan: %d owned text files" % scanned, "%d finding(s): %s" % (len(findings), ", ".join(findings[:12])))
    report.check(not markers, "no milestone-style marker tokens in owned files", "%d finding(s): %s" % (len(markers), ", ".join(markers[:12])))
    report.check(scanned > 0, "privacy scan covered at least one file")


def main() -> int:
    report = Report()
    print("release packaging static check (root: %s)" % ROOT.name)
    check_required_files(report, ROOT)
    parsed = parse_workflows(report, ROOT)
    release = parsed.get(".github/workflows/release.yml")
    if isinstance(release, dict):
        check_release_workflow(report, release)
    else:
        report.skip("release workflow structure", "release.yml YAML unavailable")
    ci = parsed.get(".github/workflows/ci.yml")
    if isinstance(ci, dict):
        check_ci_workflow(report, ci)
    else:
        report.skip("CI workflow structure", "ci.yml YAML unavailable")
    check_solution_filter(report, ROOT)
    check_ci_change_detection(report, ROOT)
    check_workflow_bash_syntax(report, ROOT)
    check_release_tooling(report, ROOT)
    check_shell_syntax(report, ROOT)
    check_powershell_syntax(report, ROOT)
    check_python_syntax(report, ROOT)
    check_scope_privacy_and_markers(report, ROOT)
    print("release packaging static check: %d passed, %d failed, %d skipped" % (report.passed, report.failed, report.skipped))
    return 1 if report.failed else 0


if __name__ == "__main__":
    sys.exit(main())
