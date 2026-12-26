#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Compute the CI components affected by a set of changed files.

The mapping follows the project graph: solution projects, ProjectReference edges,
and source/resource includes that pull files from another project directory.
`TsubasaSharp.App.Avalonia` is split into its three real build targets (desktop,
Android and iOS) because each target compiles a different dependency and source
set. Files that are not tied to a project (documentation, packaging, CI tooling)
only enable the jobs that consume them, and unknown paths fall back to full
coverage. Manual and scheduled runs always request full coverage.

CLI examples:
    python scripts/ci/affected.py --full --github-output "$GITHUB_OUTPUT"
    python scripts/ci/affected.py --base <sha> --head <sha> --github-output "$GITHUB_OUTPUT"
    python scripts/ci/affected.py --files-from changed-files.txt --json
"""
from __future__ import annotations

import argparse
import fnmatch
import json
import posixpath
import re
import subprocess
import sys
import xml.etree.ElementTree as ET
from dataclasses import dataclass
from pathlib import Path
from typing import Dict, Iterable, List, Optional, Sequence, Set, Tuple

ROOT = Path(__file__).resolve().parents[2]
APP_PROJECT = "src/TsubasaSharp.App.Avalonia/TsubasaSharp.App.Avalonia.csproj"
CLI_PROJECT = "src/TsubasaSharp.Cli/TsubasaSharp.Cli.csproj"
CRYPTO_PROJECT = "src/TsubasaSharp.Crypto/TsubasaSharp.Crypto.csproj"
RULES_PROJECT = "src/TsubasaSharp.Rules/TsubasaSharp.Rules.csproj"
COMPONENTS = ("core", "desktop", "android", "ios", "gvisor", "docs", "checks")
GVISOR_SCRIPT = "scripts/native/build-gvisor-helper.sh"
GVISOR_HELPER_NAMES = frozenset({"gvisor-helper", "gvisor-helper.exe"})
WINTUN_RIDS = frozenset({"win-x64", "win-arm64"})
WINDIVERT_FILES = frozenset({
    "native/win-x64/WinDivert.dll", "native/win-x64/WinDivert64.sys",
    "native/win-x64/LICENSE.WinDivert", "native/win-x64/NOTICE.WinDivert",
})
APP_TARGET_NODES = {"desktop": "app:desktop", "android": "app:android", "ios": "app:ios"}
APP_TARGET_PROPERTIES = {
    "desktop": {
        "TargetFramework": "net11.0",
        "IsAndroidTarget": "false",
        "IsIosTarget": "false",
        "IsMobileTarget": "false",
    },
    "android": {
        "TargetFramework": "net11.0-android37.0",
        "IsAndroidTarget": "true",
        "IsIosTarget": "false",
        "IsMobileTarget": "true",
    },
    "ios": {
        "TargetFramework": "net11.0-ios",
        "IsAndroidTarget": "false",
        "IsIosTarget": "true",
        "IsMobileTarget": "true",
    },
}
APP_DESKTOP_ONLY_FILES = frozenset({"Program.cs", "Assets/app.ico"})
APP_DESKTOP_ONLY_PREFIXES: Tuple[str, ...] = ()
BUILD_ROOT_FILES = frozenset({
    "Directory.Build.props",
    "Directory.Build.targets",
    "Directory.Packages.props",
    "global.json",
    "NuGet.config",
    "nuget.config",
})
DOC_ROOT_FILES = frozenset({"README.md", "README.zh-CN.md", "LICENSE", "THIRD-PARTY-NOTICES.md"})
IGNORED_ROOT_FILES = frozenset({".gitignore", ".gitattributes"})
SOURCE_ITEM_TAGS = frozenset({"Compile", "Content", "AvaloniaResource", "AndroidResource", "EmbeddedResource", "None"})
IGNORED_DIRECTORY_PARTS = frozenset({"bin", "obj", ".git", ".vs", "node_modules"})

_PROPERTY_RE = re.compile(r"\$\(([A-Za-z_][A-Za-z0-9_]*)(?:\.Contains\('([^']*)'\))?\)")


def _local_name(tag: str) -> str:
    return tag.rsplit("}", 1)[-1]


def _substitute_properties(text: str, properties: Dict[str, str]) -> str:
    def replace(match: re.Match) -> str:
        name = match.group(1)
        needle = match.group(2)
        value = properties.get(name, "")
        if needle is not None:
            return "true" if needle in value else "false"
        return value

    return _PROPERTY_RE.sub(replace, text)


def _eval_atom(atom: str) -> bool:
    atom = atom.strip()
    while atom.startswith("(") and atom.endswith(")"):
        atom = atom[1:-1].strip()
    match = re.match(r"^(.*?)\s*(==|!=)\s*(.*)$", atom)
    if not match:
        return atom.strip("'").strip().lower() != "false"
    left = match.group(1).strip().strip("'")
    right = match.group(3).strip().strip("'")
    if left.lower() in ("true", "false") and right.lower() in ("true", "false"):
        left, right = left.lower(), right.lower()
    if match.group(2) == "==":
        return left == right
    return left != right


def eval_condition(condition: Optional[str], properties: Optional[Dict[str, str]] = None) -> bool:
    """Evaluate the small MSBuild condition subset used by the project files.

    Unknown or malformed conditions evaluate to true so that a dependency is
    never silently dropped from the graph.
    """
    if condition is None or not condition.strip():
        return True
    expression = _substitute_properties(condition, properties or {}).strip()
    try:
        for disjunction in re.split(r"\s+or\s+", expression, flags=re.IGNORECASE):
            atoms = re.split(r"\s+and\s+", disjunction, flags=re.IGNORECASE)
            if atoms and all(_eval_atom(atom) for atom in atoms):
                return True
        return False
    except Exception:
        return True


def _iter_includes(
    element: ET.Element,
    tags: Set[str] | frozenset,
    properties: Dict[str, str],
    active: bool = True,
):
    active = active and eval_condition(element.attrib.get("Condition"), properties)
    if not active:
        return
    for child in element:
        tag = _local_name(child.tag)
        child_active = active and eval_condition(child.attrib.get("Condition"), properties)
        if child_active and tag in tags and "Include" in child.attrib:
            for item in child.attrib["Include"].split(";"):
                item = item.strip()
                if item:
                    yield item
        yield from _iter_includes(child, tags, properties, active)


def _glob_prefix(pattern: str) -> str:
    fixed: List[str] = []
    for part in pattern.split("/"):
        if any(character in part for character in "*?["):
            break
        fixed.append(part)
    return "/".join(fixed)


@dataclass(frozen=True)
class ProjectInfo:
    path: str
    directory: str
    xml: ET.Element


@dataclass(frozen=True)
class Graph:
    root: Path
    projects: Dict[str, ProjectInfo]
    solution_projects: Tuple[str, ...]
    core_projects: Tuple[str, ...]
    owners: Tuple[Tuple[str, str], ...]
    edges: Dict[str, Tuple[str, ...]]
    reverse: Dict[str, Tuple[str, ...]]
    connected_projects: frozenset
    linked_sources: Tuple[Tuple[str, Tuple[str, ...]], ...]


def _discover_projects(root: Path) -> Tuple[str, ...]:
    found: List[str] = []
    for path in root.rglob("*.csproj"):
        rel = path.relative_to(root).as_posix()
        if any(part in IGNORED_DIRECTORY_PARTS for part in Path(rel).parts):
            continue
        found.append(rel)
    return tuple(sorted(found))


def _read_solution(root: Path) -> Tuple[str, ...]:
    solution = root / "TsubasaSharp.slnx"
    if not solution.is_file():
        return ()
    tree = ET.parse(solution)
    paths: List[str] = []
    for element in tree.getroot().iter():
        if _local_name(element.tag) == "Project":
            value = element.attrib.get("Path")
            if value:
                paths.append(posixpath.normpath(value.replace("\\", "/")))
    return tuple(dict.fromkeys(paths))


def _resolve_reference(project_path: str, include: str, known: Set[str]) -> Optional[str]:
    value = include.strip().replace("\\", "/")
    if not value or "$(" in value:
        return None
    resolved = posixpath.normpath(posixpath.join(posixpath.dirname(project_path), value))
    return resolved if resolved in known else None


def _external_include_path(include: str, project_directory: str) -> Optional[str]:
    value = include.strip().replace("\\", "/")
    if not value or "$(" in value or value.startswith("/") or re.match(r"^[A-Za-z]:/", value):
        return None
    return posixpath.normpath(posixpath.join(project_directory, value))


def _external_owners(
    include: str,
    project_directory: str,
    find_owner,
) -> Set[str]:
    joined = _external_include_path(include, project_directory)
    if joined is None:
        return set()
    prefix = _glob_prefix(joined)
    if prefix == project_directory or prefix.startswith(project_directory + "/"):
        return set()
    owner = find_owner(prefix)
    return {owner} if owner else set()


def load_graph(root: Path | str = ROOT) -> Graph:
    root = Path(root)
    project_paths = _discover_projects(root)
    projects: Dict[str, ProjectInfo] = {}
    for rel in project_paths:
        xml = ET.parse(root / rel).getroot()
        projects[rel] = ProjectInfo(rel, posixpath.dirname(rel), xml)
    known = set(projects)
    by_directory = {info.directory: rel for rel, info in projects.items()}
    directories = sorted(by_directory, key=lambda value: (value.count("/"), value), reverse=True)

    def find_owner(resolved: str) -> Optional[str]:
        for directory in directories:
            if resolved == directory or resolved.startswith(directory + "/"):
                return by_directory[directory]
        return None

    edges: Dict[str, Set[str]] = {}
    linked: Dict[str, Set[str]] = {}
    for rel, info in projects.items():
        if rel == APP_PROJECT:
            for target, node in APP_TARGET_NODES.items():
                properties = APP_TARGET_PROPERTIES[target]
                deps: Set[str] = set()
                for include in _iter_includes(info.xml, {"ProjectReference"}, properties):
                    resolved = _resolve_reference(rel, include, known)
                    if resolved:
                        deps.add(resolved)
                for include in _iter_includes(info.xml, SOURCE_ITEM_TAGS, properties):
                    deps.update(_external_owners(include, info.directory, find_owner))
                edges[node] = deps
            continue
        deps = set()
        for include in _iter_includes(info.xml, {"ProjectReference"}, {}):
            resolved = _resolve_reference(rel, include, known)
            if resolved:
                deps.add(resolved)
        for include in _iter_includes(info.xml, SOURCE_ITEM_TAGS, {}):
            external = _external_owners(include, info.directory, find_owner)
            if APP_PROJECT in external:
                pattern = _external_include_path(include, info.directory)
                if pattern is not None:
                    linked.setdefault(pattern, set()).add(rel)
            else:
                deps.update(external)
        deps.discard(rel)
        edges[rel] = deps

    reverse: Dict[str, Set[str]] = {node: set() for node in edges}
    for source, deps in edges.items():
        for dep in deps:
            reverse.setdefault(dep, set()).add(source)

    solution_projects = _read_solution(root)
    undirected: Dict[str, Set[str]] = {node: set() for node in edges}
    for source, deps in edges.items():
        for dep in deps:
            undirected.setdefault(source, set()).add(dep)
            undirected.setdefault(dep, set()).add(source)
    seeds = (set(solution_projects) & set(edges)) | set(APP_TARGET_NODES.values())
    connected: Set[str] = set(seeds)
    stack = list(seeds)
    while stack:
        node = stack.pop()
        for neighbour in undirected.get(node, ()):
            if neighbour not in connected:
                connected.add(neighbour)
                stack.append(neighbour)
    connected_projects = frozenset(node for node in connected if node in projects and node != APP_PROJECT)
    core_projects = tuple(project for project in solution_projects if project != APP_PROJECT and project in projects)
    owners = tuple(sorted(((info.directory, rel) for rel, info in projects.items()), key=lambda item: (item[0].count("/"), item[0]), reverse=True))
    return Graph(
        root=root,
        projects=projects,
        solution_projects=solution_projects,
        core_projects=core_projects,
        owners=owners,
        edges={node: tuple(sorted(deps)) for node, deps in edges.items()},
        reverse={node: tuple(sorted(deps)) for node, deps in reverse.items()},
        connected_projects=connected_projects,
        linked_sources=tuple((pattern, tuple(sorted(consumers))) for pattern, consumers in sorted(linked.items())),
    )


def normalize_changed_path(path: str) -> str:
    value = path.strip().replace("\\", "/")
    while value.startswith("./"):
        value = value[2:]
    value = posixpath.normpath(value)
    return "" if value == "." else value


def normalize_changed_paths(paths: Iterable[str]) -> Tuple[str, ...]:
    seen: Set[str] = set()
    ordered: List[str] = []
    for raw in paths:
        value = normalize_changed_path(raw)
        if value and value not in seen:
            seen.add(value)
            ordered.append(value)
    return tuple(ordered)


def _owner_of(path: str, graph: Graph) -> Optional[str]:
    for directory, project in graph.owners:
        if path == directory or path.startswith(directory + "/"):
            return project
    return None


def _app_targets_for_file(project_relative: str) -> Tuple[str, ...]:
    parts = project_relative.split("/")
    if len(parts) >= 2 and parts[0] == "Platforms":
        if parts[1] == "Android":
            return ("android",)
        if parts[1] == "iOS":
            return ("ios",)
    if project_relative in APP_DESKTOP_ONLY_FILES or project_relative.startswith(APP_DESKTOP_ONLY_PREFIXES):
        return ("desktop",)
    return ("desktop", "android", "ios")


def _is_build_root(path: str) -> bool:
    if path in BUILD_ROOT_FILES:
        return True
    return "/" not in path and path.endswith((".sln", ".slnx", ".slnf"))


def _is_docs_input(path: str) -> bool:
    if path.startswith(("docs/", "assets/", "packaging/", "data/")):
        return True
    if path in DOC_ROOT_FILES:
        return True
    return path == "scripts/ci/check-docs.py"


def _is_pure_docs_path(path: str) -> bool:
    if path.startswith("docs/") or path.startswith("assets/"):
        return True
    return path in DOC_ROOT_FILES


def _is_gvisor_helper_file(path: str) -> bool:
    if path.startswith("native/gvisor-helper/"):
        return True
    parts = path.split("/")
    return (
        len(parts) == 3
        and parts[0] == "native"
        and parts[2] in GVISOR_HELPER_NAMES
        and parts[1].startswith(("win-", "linux-", "osx-"))
    )


def _is_wintun_file(path: str) -> bool:
    parts = path.split("/")
    return len(parts) >= 4 and parts[0] == "native" and parts[1] in WINTUN_RIDS and parts[2] == "wintun"


def _classify_file(path: str, graph: Graph) -> Tuple[bool, Set[str], bool, bool]:
    """Return (is_docs_input, graph seeds, force_full_coverage, gvisor_helper_input)."""
    docs = _is_docs_input(path)
    seeds: Set[str] = set()
    if _is_build_root(path):
        return docs, seeds, True, False
    if path == GVISOR_SCRIPT:
        return docs, seeds, False, True
    if _is_gvisor_helper_file(path):
        # The helper is bundled by the CLI and desktop app, and Tun.Runtime tests
        # exercise its locator; mobile heads do not ship or use it.
        if CLI_PROJECT not in graph.projects:
            return docs, seeds, True, True
        seeds.add(CLI_PROJECT)
        seeds.add(APP_TARGET_NODES["desktop"])
        return docs, seeds, False, True
    if _is_wintun_file(path):
        # The official Windows Wintun payload is shipped by both the CLI and desktop
        # bundles. It is Windows-only and unrelated to the gVisor helper build.
        if CLI_PROJECT not in graph.projects:
            return docs, seeds, True, False
        seeds.add(CLI_PROJECT)
        seeds.add(APP_TARGET_NODES["desktop"])
        return docs, seeds, False, False
    if path in WINDIVERT_FILES:
        # WinDivert is the Windows x64 fake-TCP receive/inject payload. Only the
        # CLI and desktop app ship it; mobile heads and the gVisor helper do not.
        if CLI_PROJECT not in graph.projects:
            return docs, seeds, True, False
        seeds.add(CLI_PROJECT)
        seeds.add(APP_TARGET_NODES["desktop"])
        return docs, seeds, False, False
    if path.startswith("native/"):
        if CRYPTO_PROJECT in graph.projects:
            seeds.add(CRYPTO_PROJECT)
            return docs, seeds, False, False
        return docs, seeds, True, False
    if path.startswith("data/"):
        if RULES_PROJECT in graph.projects:
            seeds.add(RULES_PROJECT)
            return docs, seeds, False, False
        return docs, seeds, True, False
    if path.startswith("scripts/") or path.startswith(".github/") or path in IGNORED_ROOT_FILES:
        return docs, seeds, False, False
    if path.startswith("packaging/") or _is_pure_docs_path(path):
        return docs, seeds, False, False
    owner = _owner_of(path, graph)
    if owner == APP_PROJECT or (owner is not None and owner in graph.connected_projects):
        if owner == APP_PROJECT:
            prefix = posixpath.dirname(APP_PROJECT) + "/"
            relative = path[len(prefix):] if path.startswith(prefix) else path
            for target in _app_targets_for_file(relative):
                seeds.add(APP_TARGET_NODES[target])
            for pattern, consumers in graph.linked_sources:
                if fnmatch.fnmatchcase(path, pattern):
                    seeds.update(consumers)
        else:
            seeds.add(owner)
        return docs, seeds, False, False
    return docs, seeds, True, False


def _propagate(seeds: Iterable[str], graph: Graph) -> Set[str]:
    affected = set(seeds)
    stack = list(affected)
    while stack:
        node = stack.pop()
        for dependent in graph.reverse.get(node, ()):
            if dependent not in affected:
                affected.add(dependent)
                stack.append(dependent)
    return affected


def full_result(*, mode: str = "full", fallback: bool = False, note: str = "") -> Dict[str, object]:
    return {
        "mode": mode,
        "fallback": fallback,
        "note": note,
        "changed_files": [],
        "affected_projects": [],
        "components": {name: True for name in COMPONENTS},
    }


def compute(
    changed_files: Sequence[str],
    root: Path | str = ROOT,
    graph: Optional[Graph] = None,
    *,
    mode: str = "diff",
    fallback: bool = False,
    note: str = "",
) -> Dict[str, object]:
    """Map changed files to components using the checked-in project graph."""
    root = Path(root)
    graph = graph or load_graph(root)
    files = normalize_changed_paths(changed_files)
    docs = False
    gvisor = False
    seeds: Set[str] = set()
    force_full = False
    for path in files:
        file_docs, file_seeds, file_full, file_gvisor = _classify_file(path, graph)
        docs = docs or file_docs
        gvisor = gvisor or file_gvisor
        seeds.update(file_seeds)
        force_full = force_full or file_full
    if force_full:
        result = full_result(mode=mode, fallback=True, note=note or "unclassified path requires full coverage")
        result["changed_files"] = list(files)
        return result
    affected = _propagate(seeds, graph)
    components = {
        "core": any(node in graph.core_projects for node in affected),
        "desktop": APP_TARGET_NODES["desktop"] in affected,
        "android": APP_TARGET_NODES["android"] in affected,
        "ios": APP_TARGET_NODES["ios"] in affected,
        "gvisor": gvisor,
        "docs": docs,
        "checks": True,
    }
    return {
        "mode": mode,
        "fallback": fallback,
        "note": note,
        "changed_files": list(files),
        "affected_projects": sorted(affected),
        "components": components,
    }


def components_for_files(files: Iterable[str], root: Path | str = ROOT) -> Dict[str, bool]:
    result = compute(list(files), root)
    return dict(result["components"])  # type: ignore[arg-type]


class GitDiffError(RuntimeError):
    pass


def _rev_parse(root: Path, revision: str) -> Optional[str]:
    result = subprocess.run(
        ["git", "-C", str(root), "rev-parse", "--verify", "--quiet", revision + "^{commit}"],
        capture_output=True, text=True,
    )
    if result.returncode != 0:
        return None
    value = result.stdout.strip()
    return value or None


def read_git_diff(root: Path, base: str, head: str) -> List[str]:
    """Return paths changed between the merge base of base/head and head.

    Using the merge base matches pull-request semantics (base...head) and keeps
    force-push diffs conservative; an unresolvable or unrelated base raises
    GitDiffError so the caller falls back to full coverage.
    """
    base_sha = _rev_parse(root, base)
    head_sha = _rev_parse(root, head)
    if not base_sha or not head_sha:
        raise GitDiffError("cannot resolve base or head commit")
    merge_base = subprocess.run(
        ["git", "-C", str(root), "merge-base", base_sha, head_sha],
        capture_output=True, text=True,
    )
    if merge_base.returncode != 0 or not merge_base.stdout.strip():
        raise GitDiffError("cannot resolve merge base: " + merge_base.stderr.strip())
    result = subprocess.run(
        ["git", "-C", str(root), "diff", "--name-only", "--no-renames", "-z", merge_base.stdout.strip(), head_sha, "--"],
        capture_output=True,
    )
    if result.returncode != 0:
        raise GitDiffError("git diff failed: " + result.stderr.decode("utf-8", "replace").strip())
    raw = result.stdout.decode("utf-8", "surrogateescape")
    return [item for item in raw.split("\0") if item]


def _read_files_from(path: str) -> List[str]:
    if path == "-":
        text = sys.stdin.read()
    else:
        text = Path(path).read_text(encoding="utf-8")
    return [line for line in text.splitlines() if line.strip()]


def _write_github_output(path: str, result: Dict[str, object]) -> None:
    components = result["components"]
    lines: List[str] = []
    for name in COMPONENTS:
        lines.append("%s=%s" % (name, "true" if components[name] else "false"))  # type: ignore[index]
    lines.append("mode=%s" % result["mode"])
    lines.append("fallback=%s" % ("true" if result["fallback"] else "false"))
    lines.append("summary=%s" % ",".join(name for name in COMPONENTS if components[name]))  # type: ignore[index]
    with open(path, "a", encoding="utf-8") as handle:
        handle.write("\n".join(lines) + "\n")


def _write_github_summary(path: str, result: Dict[str, object]) -> None:
    components = result["components"]
    files = result["changed_files"]
    lines = [
        "### CI affected components",
        "",
        "Mode: `%s`%s" % (result["mode"], " (full-coverage fallback)" if result["fallback"] else ""),
        "",
        "| Component | Affected |",
        "| --- | --- |",
    ]
    for name in COMPONENTS:
        lines.append("| `%s` | %s |" % (name, "yes" if components[name] else "no"))  # type: ignore[index]
    lines.append("")
    if result["note"]:
        lines.append("Note: %s" % result["note"])
        lines.append("")
    lines.append("Changed files: %d" % len(files))
    if files:
        lines.extend(["", "<details><summary>Changed files</summary>", ""])
        for item in files[:100]:
            lines.append("- `%s`" % item)
        if len(files) > 100:
            lines.append("- ... and %d more" % (len(files) - 100))
        lines.extend(["", "</details>", ""])
    with open(path, "a", encoding="utf-8") as handle:
        handle.write("\n".join(lines) + "\n")


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--base", help="base commit for a git diff (push and pull_request events)")
    parser.add_argument("--head", help="head commit for a git diff")
    parser.add_argument("--full", action="store_true", help="force full coverage (manual and scheduled runs)")
    parser.add_argument("--files-from", help="read changed paths from a newline-delimited file, or - for stdin")
    parser.add_argument("--github-output", help="append GitHub Actions step outputs to this file")
    parser.add_argument("--github-summary", help="append a Markdown summary to this file")
    parser.add_argument("--json", action="store_true", help="print the result as JSON")
    return parser


def main(argv: Optional[Sequence[str]] = None) -> int:
    parser = build_parser()
    args = parser.parse_args(argv)
    selected = sum(bool(value) for value in (args.full, args.files_from, args.base or args.head))
    if selected != 1:
        parser.error("use exactly one of --full, --files-from, or --base with --head")
    if bool(args.base) != bool(args.head):
        parser.error("--base and --head must be supplied together")
    try:
        if args.full:
            result = full_result(mode="full")
        elif args.files_from:
            result = compute(_read_files_from(args.files_from), ROOT)
        else:
            try:
                files = read_git_diff(ROOT, args.base, args.head)
            except GitDiffError as exc:
                print("warning: %s; using full coverage" % exc, file=sys.stderr)
                result = full_result(mode="full", fallback=True, note=str(exc))
            else:
                result = compute(files, ROOT)
    except OSError as exc:
        print("error: %s" % exc, file=sys.stderr)
        return 1
    if args.github_output:
        _write_github_output(args.github_output, result)
    if args.github_summary:
        _write_github_summary(args.github_summary, result)
    if args.json:
        print(json.dumps(result, indent=2, sort_keys=True))
    else:
        affected = [name for name in COMPONENTS if result["components"][name]]  # type: ignore[index]
        print("mode: %s%s" % (result["mode"], " (fallback)" if result["fallback"] else ""))
        print("components: %s" % (", ".join(affected) if affected else "none"))
        if result["note"]:
            print("note: %s" % result["note"])
    return 0


if __name__ == "__main__":
    sys.exit(main())
