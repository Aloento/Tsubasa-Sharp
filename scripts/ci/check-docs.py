#!/usr/bin/env python3
"""Validate the mirrored Tsubasa-Sharp user documentation (stdlib only).

Checks:
  * docs/zh-CN and docs/en contain the same relative set of files;
  * every required page exists with the expected H1 title;
  * every page has exactly one H1;
  * relative Markdown links/images resolve inside the repository; fragments on
    Markdown targets resolve to GitHub-style ATX heading anchors; same-page
    fragments are checked too; external http(s) links are allowed and never fetched;
  * every page links to its mirrored-language counterpart, root README.md,
    docs/PLAN.md and at least one document under docs/dev/evidence/.

Fenced/indented code blocks and inline code spans are ignored when looking for
links and headings. Headings are assumed to be ATX headings (# ...); setext
headings and HTML anchors are not modelled.
"""

from __future__ import annotations

import argparse
import re
import sys
import unicodedata
from dataclasses import dataclass
from pathlib import Path
from urllib.parse import unquote, urlsplit

LANGUAGES = ("zh-CN", "en")
MIRROR_DIR = {lang: f"docs/{lang}" for lang in LANGUAGES}

# Expected H1 titles for the complete user-documentation set. Keep both
# languages in this table in sync with the pages themselves.
REQUIRED_TITLES = {
    "index.md": {
        "zh-CN": "Tsubasa-Sharp 用户文档（简体中文）",
        "en": "Tsubasa-Sharp user documentation (English)",
    },
    "quick-start.md": {
        "zh-CN": "快速开始与预览范围",
        "en": "Quick start and preview scope",
    },
    "installation.md": {
        "zh-CN": "安装（源码运行、Linux 安装包与边界）",
        "en": "Installation (source run, Linux installer, and limits)",
    },
    "client-ui.md": {
        "zh-CN": "客户端界面与当前可用操作",
        "en": "Client UI and current actions",
    },
    "configuration.md": {
        "zh-CN": "配置与本地数据",
        "en": "Configuration and local data",
    },
    "proxy-modes.md": {
        "zh-CN": "代理模式与限制",
        "en": "Proxy modes and limits",
    },
    "tun-dns-rules.md": {
        "zh-CN": "TUN、DNS 与分流规则：CLI 入口与边界",
        "en": "TUN, DNS, and rules: CLI entry point and limits",
    },
    "cli.md": {
        "zh-CN": "CLI 命令参考",
        "en": "CLI command reference",
    },
    "troubleshooting.md": {
        "zh-CN": "故障排查",
        "en": "Troubleshooting",
    },
    "uninstall-recovery.md": {
        "zh-CN": "卸载、清理与恢复",
        "en": "Uninstall, cleanup, and recovery",
    },
    "security-privacy.md": {
        "zh-CN": "安全与隐私",
        "en": "Security and privacy",
    },
    "protocol-preview.md": {
        "zh-CN": "协议概览：已实现切片与边界",
        "en": "Protocol overview: implemented slices and boundaries",
    },
    "verification.md": {
        "zh-CN": "验证状态与证据阅读",
        "en": "Verification status and reading the evidence",
    },
    "faq.md": {
        "zh-CN": "常见问题",
        "en": "Frequently asked questions",
    },
    "limitations-roadmap.md": {
        "zh-CN": "已知限制与路线说明",
        "en": "Known limitations and roadmap",
    },
}

FENCE_OPEN = re.compile(r"^ {0,3}(`{3,}|~{3,})(.*)$")
ATX_HEADING = re.compile(r"^ {0,3}(#{1,6})[ \t]+(.*)$")
REFERENCE_DEF = re.compile(r"^ {0,3}\[([^\]]+)\]:[ \t]*(\S.*?)[ \t]*$")
INLINE_LINK_TARGET = re.compile(r"^\[([^\]]+)\]:")


@dataclass
class Heading:
    line: int
    level: int
    text: str


@dataclass
class LinkUse:
    line: int
    destination: str


@dataclass
class PageScan:
    rel_path: str
    headings: list[Heading]
    links: list[LinkUse]


def iter_markdown_lines(text: str):
    """Yield (line_number, line) for lines outside fenced/indented code blocks."""
    lines = text.splitlines()
    fence_char = ""
    fence_len = 0
    for index, line in enumerate(lines, start=1):
        if fence_char:
            stripped = line.lstrip(" ")
            if re.match(r"^" + re.escape(fence_char) + "{" + str(fence_len) + r",}[ \t]*$", stripped):
                fence_char = ""
                fence_len = 0
            continue
        opening = FENCE_OPEN.match(line)
        if opening:
            fence_char = opening.group(1)[0]
            fence_len = len(opening.group(1))
            continue
        if re.match(r"^(?: {4}|\t)", line):
            # Treat all four-space/tab-indented lines as code. The user docs do
            # not put real Markdown links inside list continuations.
            continue
        yield index, line


def strip_inline_code_for_links(line: str) -> str:
    """Remove inline code spans while preserving all other characters."""
    out: list[str] = []
    i = 0
    while i < len(line):
        if line[i] != "`":
            out.append(line[i])
            i += 1
            continue
        run_end = i
        while run_end < len(line) and line[run_end] == "`":
            run_end += 1
        ticks = line[i:run_end]
        close = line.find(ticks, run_end)
        if close == -1:
            out.append(ticks)
            i = run_end
        else:
            out.append(" " * (close + len(ticks) - i))
            i = close + len(ticks)
    return "".join(out)


def strip_backslash_escapes(text: str) -> str:
    return re.sub(r"\\([\\`*{}\[\]()#+\-.!_>])", r"\1", text)


def heading_plain_text(raw: str) -> str:
    """Reduce ATX heading inline markup to the text GitHub would slug."""
    text = raw.strip()
    text = re.sub(r"[ \t]+#+[ \t]*$", "", text)
    text = strip_backslash_escapes(text)
    previous = None
    while previous != text:
        previous = text
        text = re.sub(r"!\[([^\]]*)\]\([^)]*\)", r"\1", text)
        text = re.sub(r"\[([^\]]*)\]\([^)]*\)", r"\1", text)
        text = re.sub(r"`+([^`]*)`+", r"\1", text)
        text = re.sub(r"<[^>]+>", "", text)
        text = re.sub(r"(\*\*|__|~~)(.*?)\1", r"\2", text)
        text = re.sub(r"(?<!\w)([*_])(?!\s)(.*?)(?<!\s)\1(?!\w)", r"\2", text)
    return text.strip()


def github_slug_base(text: str) -> str:
    """Approximate GitHub heading ids: lowercase, drop punctuation, spaces -> hyphens."""
    kept: list[str] = []
    for char in heading_plain_text(text).lower():
        if char.isspace():
            kept.append(" ")
            continue
        if char in "-_":
            kept.append(char)
            continue
        category = unicodedata.category(char)
        if category[0] in ("L", "N", "M"):
            kept.append(char)
    return "".join(kept).strip().replace(" ", "-")


def extract_headings(text: str) -> list[Heading]:
    headings: list[Heading] = []
    for line_no, line in iter_markdown_lines(text):
        match = ATX_HEADING.match(line)
        if not match:
            continue
        headings.append(Heading(line_no, len(match.group(1)), heading_plain_text(match.group(2))))
    return headings


def anchors_for_headings(headings: list[Heading]) -> set[str]:
    anchors: set[str] = set()
    counts: dict[str, int] = {}
    for heading in headings:
        base = github_slug_base(heading.text)
        count = counts.get(base, 0)
        candidate = base if count == 0 else f"{base}-{count}"
        while candidate in anchors:
            count += 1
            candidate = f"{base}-{count}"
        counts[base] = count + 1
        anchors.add(candidate)
    return anchors


def find_matching_bracket(line: str, open_at: int) -> int:
    depth = 0
    i = open_at
    while i < len(line):
        char = line[i]
        if char == "\\" and i + 1 < len(line):
            i += 2
            continue
        if char == "[":
            depth += 1
        elif char == "]":
            depth -= 1
            if depth == 0:
                return i
        i += 1
    return -1


def parse_inline_destination(line: str, open_at: int) -> tuple[str, int] | None:
    """Parse (destination [title]) after an inline link opening parenthesis."""
    i = open_at + 1
    n = len(line)
    while i < n and line[i] in " \t":
        i += 1
    if i >= n:
        return None
    if line[i] == "<":
        close = line.find(">", i + 1)
        if close == -1:
            return None
        destination = line[i + 1:close]
        i = close + 1
    else:
        start = i
        depth = 0
        while i < n:
            char = line[i]
            if char == "\\" and i + 1 < n:
                i += 2
                continue
            if char == "(":
                depth += 1
            elif char == ")":
                if depth == 0:
                    break
                depth -= 1
            elif char in " \t" and depth == 0:
                break
            i += 1
        destination = line[start:i]
    while i < n and line[i] in " \t":
        i += 1
    if i < n and line[i] == ")":
        return destination, i
    if i >= n or line[i] not in "\"'(":
        return None
    title_end_char = {"\"": "\"", "'": "'", "(": ")"}[line[i]]
    j = i + 1
    while j < n:
        if line[j] == "\\" and j + 1 < n:
            j += 2
            continue
        if line[j] == title_end_char:
            break
        j += 1
    if j >= n:
        return None
    j += 1
    while j < n and line[j] in " \t":
        j += 1
    if j < n and line[j] == ")":
        return destination, j
    return None


def scan_inline_links(line: str):
    i = 0
    n = len(line)
    while i < n:
        if line[i] == "\\" and i + 1 < n:
            i += 2
            continue
        bracket = i + 1 if line[i] == "!" and i + 1 < n and line[i + 1] == "[" else i
        if line[bracket] != "[":
            i += 1
            continue
        close = find_matching_bracket(line, bracket)
        if close == -1 or close + 1 >= n or line[close + 1] != "(":
            i += 1
            continue
        parsed = parse_inline_destination(line, close + 1)
        if parsed is None:
            i += 1
            continue
        destination, end = parsed
        yield destination
        i = end + 1


def parse_reference_destination(rest: str) -> str | None:
    value = rest.strip()
    if not value:
        return None
    if value.startswith("<"):
        close = value.find(">")
        return value[1:close] if close != -1 else None
    # Destination ends at whitespace; an optional title follows it.
    match = re.match(r"([^\s]+)", value)
    return match.group(1) if match else None


def scan_page(path: Path, root: Path) -> PageScan:
    text = path.read_text(encoding="utf-8-sig")
    headings = extract_headings(text)
    links: list[LinkUse] = []
    for line_no, line in iter_markdown_lines(text):
        stripped = line.lstrip(" ")
        reference = REFERENCE_DEF.match(stripped)
        if reference:
            destination = parse_reference_destination(reference.group(2))
            if destination is not None:
                links.append(LinkUse(line_no, destination))
            continue
        visible = strip_inline_code_for_links(line)
        for destination in scan_inline_links(visible):
            links.append(LinkUse(line_no, destination))
    return PageScan(path.relative_to(root).as_posix(), headings, links)


def is_within(path: Path, root: Path) -> bool:
    try:
        path.relative_to(root)
        return True
    except ValueError:
        return False


def collect_anchor_cache(root: Path, cache: dict[Path, set[str]], target: Path) -> set[str]:
    resolved = target.resolve()
    if resolved not in cache:
        text = resolved.read_text(encoding="utf-8-sig", errors="replace")
        cache[resolved] = anchors_for_headings(extract_headings(text))
    return cache[resolved]


def list_pages(directory: Path) -> set[str]:
    return {p.relative_to(directory).as_posix() for p in directory.rglob("*.md") if p.is_file()}


def find_section(path: Path, root: Path, rel_path: str) -> str:
    try:
        return path.resolve().relative_to(root.resolve()).as_posix()
    except ValueError:
        return rel_path


def run_checks(root: Path) -> tuple[list[str], dict[str, int]]:
    root = root.resolve()
    errors: list[str] = []
    stats = {"pages": 0, "relative_links": 0, "fragment_links": 0, "external_skipped": 0}
    pages_by_lang: dict[str, set[str]] = {}
    scans: dict[Path, PageScan] = {}

    for lang in LANGUAGES:
        directory = root / MIRROR_DIR[lang]
        if not directory.is_dir():
            errors.append(f"mirror: missing directory {MIRROR_DIR[lang]}")
            pages_by_lang[lang] = set()
            continue
        pages = list_pages(directory)
        pages_by_lang[lang] = pages
        stats["pages"] += len(pages)
        for rel_path in sorted(pages):
            page_path = directory / rel_path
            try:
                scans[page_path.resolve()] = scan_page(page_path, root)
            except UnicodeDecodeError as exc:
                errors.append(f"{MIRROR_DIR[lang]}/{rel_path}: not valid UTF-8: {exc}")

    # Mirror file sets (all files, not just Markdown pages).
    all_files: dict[str, set[str]] = {}
    for lang in LANGUAGES:
        directory = root / MIRROR_DIR[lang]
        all_files[lang] = (
            {p.relative_to(directory).as_posix() for p in directory.rglob("*") if p.is_file()}
            if directory.is_dir() else set()
        )
    zh_only = sorted(all_files["zh-CN"] - all_files["en"])
    en_only = sorted(all_files["en"] - all_files["zh-CN"])
    for rel_path in zh_only:
        errors.append(f"mirror: only in docs/zh-CN: {rel_path}")
    for rel_path in en_only:
        errors.append(f"mirror: only in docs/en: {rel_path}")

    # Required pages and H1 titles.
    for rel_path, titles in sorted(REQUIRED_TITLES.items()):
        for lang in LANGUAGES:
            page_rel = f"{MIRROR_DIR[lang]}/{rel_path}"
            page_path = root / page_rel
            if rel_path not in pages_by_lang[lang]:
                if page_path.is_file():
                    errors.append(f"{page_rel}: required page is not a Markdown file")
                else:
                    errors.append(f"{page_rel}: missing required page")
                continue
            scan = scans.get(page_path.resolve())
            if scan is None:
                continue
            h1s = [heading for heading in scan.headings if heading.level == 1]
            expected = titles[lang]
            if not h1s:
                errors.append(f"{page_rel}: missing H1 title; expected {expected!r}")
            elif h1s[0].text != expected:
                errors.append(f"{page_rel}:{h1s[0].line}: H1 title mismatch; expected {expected!r}, got {h1s[0].text!r}")
            if len(h1s) != 1:
                errors.append(f"{page_rel}: expected exactly one H1, found {len(h1s)}")

    # All pages: one H1, then links, anchors and required navigation targets.
    anchor_cache: dict[Path, set[str]] = {}
    readme_target = (root / "README.md").resolve()
    plan_target = (root / "docs" / "PLAN.md").resolve()
    evidence_prefix = "docs/dev/evidence/"
    for lang in LANGUAGES:
        other_lang = "en" if lang == "zh-CN" else "zh-CN"
        for rel_path in sorted(pages_by_lang[lang]):
            page_rel = f"{MIRROR_DIR[lang]}/{rel_path}"
            page_path = (root / page_rel).resolve()
            scan = scans.get(page_path)
            if scan is None:
                continue
            if rel_path not in REQUIRED_TITLES:
                h1s = [heading for heading in scan.headings if heading.level == 1]
                if len(h1s) != 1:
                    errors.append(f"{page_rel}: expected exactly one H1, found {len(h1s)}")

            resolved_targets: set[Path] = set()
            for link in scan.links:
                raw = link.destination.strip()
                if not raw:
                    errors.append(f"{page_rel}:{link.line}: empty link destination")
                    continue
                try:
                    parsed = urlsplit(raw)
                except ValueError as exc:
                    errors.append(f"{page_rel}:{link.line}: malformed link {raw!r}: {exc}")
                    continue

                scheme = parsed.scheme.lower()
                if scheme in ("http", "https"):
                    stats["external_skipped"] += 1
                    continue
                if scheme or raw.startswith("//"):
                    errors.append(f"{page_rel}:{link.line}: unsupported link scheme in {raw!r} (only relative links and http(s) are allowed)")
                    continue

                path_part = parsed.path
                fragment = parsed.fragment
                if path_part == "":
                    target = page_path
                else:
                    if path_part.startswith("/") or path_part.startswith("\\"):
                        errors.append(f"{page_rel}:{link.line}: link is not a relative path: {raw!r}")
                        continue
                    decoded_path = unquote(path_part)
                    target = (page_path.parent / decoded_path).resolve()
                    if not is_within(target, root):
                        errors.append(f"{page_rel}:{link.line}: relative link escapes the repository: {raw!r}")
                        continue
                stats["relative_links"] += 1
                if not target.exists():
                    shown = find_section(target, root, raw)
                    errors.append(f"{page_rel}:{link.line}: link target does not exist: {raw!r} (resolved {shown})")
                    continue
                resolved_targets.add(target)
                if fragment:
                    stats["fragment_links"] += 1
                    if target.is_file() and target.suffix.lower() == ".md":
                        anchors = collect_anchor_cache(root, anchor_cache, target)
                        needle = unquote(fragment)
                        if needle not in anchors:
                            errors.append(f"{page_rel}:{link.line}: unresolved anchor #{needle} in {raw!r}")
                    else:
                        errors.append(f"{page_rel}:{link.line}: fragment is not supported for non-Markdown target {raw!r}")

            counterpart = (root / MIRROR_DIR[other_lang] / rel_path).resolve()
            if counterpart not in resolved_targets:
                errors.append(f"{page_rel}: missing link to its mirrored-language counterpart {MIRROR_DIR[other_lang]}/{rel_path}")
            if readme_target not in resolved_targets:
                errors.append(f"{page_rel}: missing link to root README.md")
            if plan_target not in resolved_targets:
                errors.append(f"{page_rel}: missing link to docs/PLAN.md")
            has_evidence = False
            for target in resolved_targets:
                try:
                    target_rel = target.relative_to(root).as_posix()
                except ValueError:
                    continue
                if target_rel.startswith(evidence_prefix) and target.is_file():
                    has_evidence = True
                    break
            if not has_evidence:
                errors.append(f"{page_rel}: missing link to a document under {evidence_prefix}")

    return errors, stats


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Check mirrored zh-CN/en docs, titles, links, and anchors.")
    parser.add_argument("--root", type=Path, default=Path(__file__).resolve().parents[2], help="repository root (default: inferred from this script)")
    args = parser.parse_args(argv)
    root = args.root.resolve()

    errors, stats = run_checks(root)
    if errors:
        for error in errors:
            print(f"ERROR: {error}")
        print(f"docs check: FAILED — {len(errors)} error(s), {stats['pages']} pages scanned.")
        return 1

    print(
        f"docs check: OK — {stats['pages']} mirrored pages",
        f"({len(REQUIRED_TITLES)} required pages per language),",
        f"{stats['relative_links']} relative links and {stats['fragment_links']} fragments validated;",
        f"{stats['external_skipped']} external http(s) links skipped (not fetched).",
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
