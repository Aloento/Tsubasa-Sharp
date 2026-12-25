#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Static checks for the cross-platform release workflows and packaging tooling.

This checker is intentionally local and offline: it parses workflow YAML (when
PyYAML is available), checks the release job/artifact/signing wiring, lints the
shell and PowerShell installers, compiles the Python release modules, and runs
the repository privacy rules over this task's owned scope (so new, not-yet-git-
tracked files are covered too). It never builds, signs or uploads anything.
"""
from __future__ import annotations

import importlib.util
import json
import re
import shutil
import subprocess
import sys
from pathlib import Path
from typing import Any, Dict, List, Optional

ROOT = Path(__file__).resolve().parents[2]

RIDS = ("linux-x64", "win-x64", "osx-arm64")
DESKTOP_RIDS = RIDS
REQUIRED_FILES = (
    ".github/workflows/ci.yml",
    ".github/workflows/release.yml",
    ".github/workflows/m0-android.yml",
    ".github/workflows/m0-desktop.yml",
    ".github/workflows/m1-cli-nativeaot.yml",
    "packaging/README.md",
    "packaging/UPDATE-CONTRACT.md",
    "packaging/linux/INSTALL.txt",
    "packaging/linux/build-release.sh",
    "packaging/linux/install.sh",
    "packaging/linux/tsubasa-sharp.service",
    "packaging/linux/uninstall.sh",
    "packaging/macos/README.txt",
    "packaging/macos/install.zsh",
    "packaging/macos/uninstall.zsh",
    "packaging/windows/README.txt",
    "packaging/windows/install.ps1",
    "packaging/windows/uninstall.ps1",
    "scripts/ci/check-package.py",
    "scripts/ci/check-release.py",
    "scripts/release/android_sign.py",
    "scripts/release/archive_utils.py",
    "scripts/release/build_release.py",
    "scripts/release/canonical_json.py",
    "scripts/release/dotnet_interop.py",
    "scripts/release/package_cli.py",
    "scripts/release/package_desktop.py",
    "scripts/release/p256.py",
    "scripts/release/release_schema.py",
    "scripts/release/rollout_manifest.py",
    "scripts/release/selftest.py",
    "scripts/release/signing.py",
    "scripts/release/smoke_archive.py",
    "scripts/release/update_feed.py",
)

EXPECTED_SECRETS = (
    "ANDROID_KEYSTORE_BASE64",
    "ANDROID_KEYSTORE_PASSWORD",
    "ANDROID_KEY_ALIAS",
    "ANDROID_KEY_PASSWORD",
    "RELEASE_SIGNING_KEY_PEM",
    "RELEASE_SIGNING_KEY_ID",
)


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


def steps_of(j: Dict[str, Any]) -> List[Dict[str, Any]]:
    steps = j.get("steps")
    if not isinstance(steps, list):
        return []
    return [step for step in steps if isinstance(step, dict)]


def run_text(j: Dict[str, Any]) -> str:
    return "\n".join(str(step.get("run", "")) for step in steps_of(j))


def job_text(j: Dict[str, Any]) -> str:
    return json.dumps(j, ensure_ascii=False, sort_keys=True)


def upload_names(j: Dict[str, Any]) -> List[str]:
    names: List[str] = []
    for step in steps_of(j):
        uses = str(step.get("uses", ""))
        with_block = step.get("with")
        if uses.startswith("actions/upload-artifact@") and isinstance(with_block, dict):
            name = with_block.get("name")
            if isinstance(name, str):
                names.append(name)
    return names


def download_patterns(j: Dict[str, Any]) -> List[str]:
    patterns: List[str] = []
    for step in steps_of(j):
        uses = str(step.get("uses", ""))
        with_block = step.get("with")
        if uses.startswith("actions/download-artifact@") and isinstance(with_block, dict):
            pattern = with_block.get("pattern")
            if isinstance(pattern, str):
                patterns.append(pattern)
    return patterns


def matrix_includes(j: Dict[str, Any]) -> List[Dict[str, Any]]:
    strategy = j.get("strategy")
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
    try:
        import yaml  # type: ignore
    except ImportError:
        report.skip("workflow YAML syntax (%d files)" % len(files), "PyYAML is not installed; install PyYAML to enable workflow validation")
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


def check_release_workflow(report: Report, wf: Dict[str, Any], parsed: Dict[str, Any]) -> None:
    triggers = wf.get("on")
    if triggers is None:
        triggers = wf.get(True)  # PyYAML 1.1 reads an unquoted `on:` key as True.
    if isinstance(triggers, dict):
        report.check("workflow_dispatch" in triggers, "release workflow has workflow_dispatch")
        push = triggers.get("push")
        tags = push.get("tags") if isinstance(push, dict) else None
        tags_ok = (tags == "v*") or (isinstance(tags, list) and "v*" in tags)
        report.check(tags_ok, "release workflow runs for v* tags", "push.tags=%r" % (tags,))
    else:
        report.check(False, "release workflow triggers are a mapping", "on=%r" % (triggers,))
    report.check(wf.get("permissions") == {"contents": "read"}, "release workflow is read-only (permissions.contents=read)", "got permissions=%r" % (wf.get("permissions"),))

    jobs = wf.get("jobs") if isinstance(wf.get("jobs"), dict) else {}
    wanted = ("meta", "cli", "desktop", "android", "assemble")
    report.check(all(name in jobs for name in wanted), "release defines meta/cli/desktop/android/assemble jobs", "found: " + ", ".join(sorted(jobs)))
    meta = job(jobs, "meta")
    cli = job(jobs, "cli")
    desktop = job(jobs, "desktop")
    android = job(jobs, "android")
    assemble = job(jobs, "assemble")

    for job_name, value in (("cli", cli), ("desktop", desktop)):
        includes = matrix_includes(value)
        by_rid = {str(item.get("rid")): item for item in includes}
        report.check(set(by_rid) == set(RIDS), "%s matrix covers native RIDs linux-x64, win-x64, osx-arm64" % job_name, "got %s" % sorted(by_rid))
        os_ok = True
        for rid, prefix in (("linux-x64", "ubuntu-"), ("win-x64", "windows-"), ("osx-arm64", "macos-")):
            os_name = str(by_rid.get(rid, {}).get("os", ""))
            if not os_name.startswith(prefix):
                os_ok = False
        report.check(os_ok, "%s matrix runs each RID on its native hosted OS family" % job_name, "%r" % by_rid)

    cli_runs = run_text(cli)
    report.check("src/TsubasaSharp.Cli/TsubasaSharp.Cli.csproj" in cli_runs, "CLI job publishes the real TsubasaSharp.Cli project")
    report.check("PublishAot=true" in cli_runs, "CLI job enables NativeAOT (PublishAot=true)")
    report.check("PUBLISH_AOT=1" in cli_runs and "packaging/linux/build-release.sh" in cli_runs, "Linux CLI uses packaging/linux/build-release.sh NativeAOT tarball path")
    report.check("scripts/release/package_cli.py" in cli_runs and "scripts/release/smoke_archive.py" in cli_runs, "Windows/macOS CLI is packaged and smoke-checked by release scripts")
    report.check("release-cli-${{ matrix.rid }}" in upload_names(cli), "CLI job uploads artifact release-cli-<rid>", "got %r" % upload_names(cli))

    desktop_runs = run_text(desktop)
    report.check("src/TsubasaSharp.App.Avalonia/TsubasaSharp.App.Avalonia.csproj" in desktop_runs, "desktop job publishes the real Avalonia app project")
    report.check("dotnet publish" in desktop_runs and "--self-contained true" in desktop_runs, "desktop job publishes a self-contained Avalonia app")
    report.check("scripts/release/package_desktop.py" in desktop_runs, "desktop job packages app via package_desktop.py")
    report.check("release-desktop-${{ matrix.rid }}" in upload_names(desktop), "desktop job uploads artifact release-desktop-<rid>", "got %r" % upload_names(desktop))

    android_env = android.get("env") if isinstance(android.get("env"), dict) else {}
    tfm = android_env.get("ANDROID_TFM")
    report.check(tfm == "net11.0-android37.0", "Android job targets net11.0-android37.0", "ANDROID_TFM=%r" % (tfm,))
    m0_android = parsed.get(".github/workflows/m0-android.yml")
    if isinstance(m0_android, dict):
        m0_env = m0_android.get("env") if isinstance(m0_android.get("env"), dict) else {}
        if m0_env.get("ANDROID_TFM"):
            report.check(tfm == m0_env.get("ANDROID_TFM"), "Android release TFM matches the existing m0-android workflow")
    android_runs = run_text(android)
    android_full = job_text(android)
    report.check("dotnet workload install android" in android_runs, "Android job installs the .NET Android workload")
    report.check("platforms;android-37.0" in android_runs and "build-tools;37.0.0" in android_runs, "Android job installs API 37 SDK/build tools")
    report.check("scripts/release/android_sign.py prepare" in android_runs and "scripts/release/android_sign.py collect" in android_runs, "Android job prepares and collects release signing evidence")
    report.check("dotnet restore" in android_runs and '-p:TargetFramework="$ANDROID_TFM"' in android_runs, "Android job restores the workload TFM via TargetFramework")
    report.check('dotnet publish' in android_runs and '-f "$ANDROID_TFM"' in android_runs and "-p:AndroidKeyStore=true" in android_runs, "Android job publishes an explicitly signed APK")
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

    report.check("scripts/release/build_release.py" in run_text(assemble), "assemble job calls build_release.py")
    report.check("--release-input artifacts/release-input" in run_text(assemble), "assemble job consumes downloaded platform artifacts")
    report.check("release-*" in download_patterns(assemble), "assemble job downloads release-* artifacts", "got %r" % download_patterns(assemble))
    assemble_full = job_text(assemble)
    for secret in ("RELEASE_SIGNING_KEY_PEM", "RELEASE_SIGNING_KEY_ID"):
        report.check("secrets." + secret in assemble_full, "assemble job reads GitHub secret " + secret)
    assemble_runs = run_text(assemble)
    report.check("scripts/release/update_feed.py check" in assemble_runs, "assemble job independently checks the signed update feed")
    report.check("scripts/release/rollout_manifest.py verify" in assemble_runs, "assemble job independently verifies the signed Rollout manifest")
    report.check("sha256sum -c" in assemble_runs and "SHA256SUMS" in assemble_runs, "assemble job verifies SHA256SUMS")
    report.check("tsubasa-sharp-release-${{ needs.meta.outputs.version }}" in upload_names(assemble), "assemble job uploads the combined release-<version> artifact", "got %r" % upload_names(assemble))
    needs = assemble.get("needs")
    if isinstance(needs, str):
        needs = [needs]
    needed = set(needs) if isinstance(needs, list) else set()
    report.check({"meta", "cli", "desktop", "android"} <= needed, "assemble waits for meta, cli, desktop and android jobs", "needs=%r" % (needs,))

    release_secrets = set(re.findall(r"secrets\.([A-Za-z_][A-Za-z0-9_]*)", job_text(wf)))
    report.check(set(EXPECTED_SECRETS) <= release_secrets, "release workflow references the six documented secret names", "found: " + ", ".join(sorted(release_secrets)))
    unexpected = sorted(release_secrets - set(EXPECTED_SECRETS))
    report.check(not unexpected, "release workflow uses no undocumented secrets", "unexpected: " + ", ".join(unexpected))
    all_runs = "\n".join(run_text(job(jobs, name)) for name in jobs)
    publish_commands = re.findall(r"(?im)^\s*(?:git\s+push|gh\s+release\s+create|twine\s+upload|docker\s+push)\b", all_runs)
    report.check(not publish_commands, "release workflow only uploads Actions artifacts (no push/publish commands)", "matched: %r" % (publish_commands,))

    meta_runs = run_text(meta)
    report.check("version=" in meta_runs and "channel=" in meta_runs and "GITHUB_OUTPUT" in meta_runs and "Resolve version" in job_text(meta), "meta job resolves and exports release version metadata")


def check_ci_wiring(report: Report, parsed: Dict[str, Any]) -> None:
    ci = parsed.get(".github/workflows/ci.yml")
    if not isinstance(ci, dict):
        report.skip("CI workflow wiring", "ci.yml YAML unavailable")
        return
    jobs = ci.get("jobs") if isinstance(ci.get("jobs"), dict) else {}
    steps = []
    for value in jobs.values():
        if isinstance(value, dict):
            steps.extend(steps_of(value))
    runs = "\n".join(str(step.get("run", "")) for step in steps)
    names = "\n".join(str(step.get("name", "")) for step in steps)
    report.check("python3 scripts/ci/check-release.py" in runs, "CI runs scripts/ci/check-release.py")
    report.check("python3 scripts/release/selftest.py" in runs, "CI runs scripts/release/selftest.py")
    report.check("Linux packaging static check" in names and "python3 scripts/ci/check-package.py" in runs, "CI keeps the existing Linux packaging static check")
    report.check("check-privacy.py" in runs, "CI keeps the privacy regression scan")
    report.check("TsubasaSharp.slnx" in runs and "dotnet test" in runs, "CI keeps the existing solution build/test steps")
    m1 = parsed.get(".github/workflows/m1-cli-nativeaot.yml")
    report.check(isinstance(m1, dict) and isinstance(m1.get("jobs"), dict) and bool(m1.get("jobs")), "existing m1 NativeAOT smoke workflow still parses")
    m0 = parsed.get(".github/workflows/m0-android.yml")
    report.check(isinstance(m0, dict) and isinstance(m0.get("jobs"), dict) and bool(m0.get("jobs")), "existing m0 Android workflow still parses")


def check_shell_syntax(report: Report, root: Path) -> None:
    packaging = root / "packaging"
    scripts = sorted(p for p in packaging.rglob("*") if p.is_file() and p.suffix in (".sh", ".zsh")) if packaging.is_dir() else []
    scripts += sorted((root / "scripts" / "release").glob("*.sh"))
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
            report.skip("zsh -n syntax (%d files)" % len(zsh_scripts), "zsh not found on PATH; the macOS CLI job runs zsh -n there")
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
        report.skip("PowerShell parser (%d files)" % len(files), "pwsh not found on PATH; install PowerShell 7 to enable parser checks")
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
    checker = root / "scripts" / "ci" / "check-release.py"
    if checker.is_file():
        files.append(checker)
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


def privacy_scope_files(root: Path) -> List[Path]:
    files: List[Path] = []
    for rel_base in (".github/workflows", "packaging", "scripts/release"):
        base = root / rel_base
        if base.is_dir():
            for path in sorted(base.rglob("*")):
                if path.is_file() and "__pycache__" not in path.parts and path.suffix.lower() not in (".pyc", ".pyo", ".zip", ".gz", ".tar", ".apk"):
                    files.append(path)
    checker = root / "scripts" / "ci" / "check-release.py"
    if checker.is_file():
        files.append(checker)
    return files


def check_privacy_scope(report: Report, root: Path) -> None:
    try:
        rules = load_privacy_rules(root)
    except Exception as exc:
        report.check(False, "privacy rules load", "%s: %s" % (type(exc).__name__, exc))
        return
    files = privacy_scope_files(root)
    scanned = 0
    findings: List[str] = []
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
    report.check(not findings, "privacy scan: %d owned text files" % scanned, "%d finding(s): %s" % (len(findings), ", ".join(findings[:12])))
    report.check(scanned > 0, "privacy scan covered at least one file")


def main() -> int:
    report = Report()
    print("release packaging static check (root: %s)" % ROOT.name)
    check_required_files(report, ROOT)
    parsed = parse_workflows(report, ROOT)
    release = parsed.get(".github/workflows/release.yml")
    if isinstance(release, dict):
        check_release_workflow(report, release, parsed)
    else:
        report.skip("release workflow structure", "release.yml YAML unavailable (PyYAML missing or parse failed)")
    check_ci_wiring(report, parsed)
    check_shell_syntax(report, ROOT)
    check_powershell_syntax(report, ROOT)
    check_python_syntax(report, ROOT)
    check_privacy_scope(report, ROOT)
    print("release packaging static check: %d passed, %d failed, %d skipped" % (report.passed, report.failed, report.skipped))
    return 1 if report.failed else 0


if __name__ == "__main__":
    sys.exit(main())
