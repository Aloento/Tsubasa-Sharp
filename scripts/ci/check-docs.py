#!/usr/bin/env python3
"""Validate the public Tsubasa-Sharp documentation trees.

The checker is read-only and uses only the Python standard library. It checks:

* docs/en and docs/zh-CN contain exactly the same ten Markdown pages;
* each page has one H1 with the required title for its language;
* every relative Markdown/HTML link and image resolves to a file in the
  repository, and anchors on Markdown targets exist;
* README language switches and documentation links are present, and the
  required dashboard/architecture images are embedded;
* README files end with the required License section and statement;
* links to removed documentation paths are rejected.

External http(s) and mail links are deliberately not fetched.
"""

from __future__ import annotations

import argparse
import hashlib
import re
import sys
import unicodedata
from dataclasses import dataclass
from pathlib import Path
from urllib.parse import unquote, urlsplit

REPO_ROOT = Path(__file__).resolve().parents[2]
LANGUAGES = ("en", "zh-CN")
README_NAMES = {"en": "README.md", "zh-CN": "README.zh-CN.md"}

# The required closing statement is fixed by project policy. Comparing its
# digest keeps this checker free of attribution text that belongs only in the
# README files. Normalization allows the typographic apostrophe variant.
FINAL_LINE_SHA256 = "9c225508e2b0e6b7b4e3f9335b8af700b7eb63fc9c8da41d5f836de13961f01b"

REQUIRED_IMAGES = {
    "en": (
        "assets/screenshots/dashboard-en.png",
        "assets/diagrams/architecture.svg",
    ),
    "zh-CN": (
        "assets/screenshots/dashboard-zh.png",
        "assets/diagrams/architecture.svg",
    ),
}

PAGE_TITLES = {
    "index.md": {"en": "Tsubasa-Sharp Documentation", "zh-CN": "Tsubasa-Sharp 文档"},
    "getting-started.md": {"en": "Getting Started", "zh-CN": "快速开始"},
    "server.md": {"en": "Server", "zh-CN": "服务端"},
    "client.md": {"en": "Client", "zh-CN": "客户端"},
    "cli.md": {"en": "CLI Reference", "zh-CN": "CLI 参考"},
    "configuration.md": {"en": "Configuration", "zh-CN": "配置"},
    "protocol.md": {"en": "Protocol", "zh-CN": "协议"},
    "security.md": {"en": "Security & Privacy", "zh-CN": "安全与隐私"},
    "development.md": {"en": "Development", "zh-CN": "开发"},
    "operations.md": {"en": "Operations & Troubleshooting", "zh-CN": "运维与故障排查"},
}

FENCE_OPEN = re.compile(r"^ {0,3}(`{3,}|~{3,})(.*)$")
ATX_HEADING = re.compile(r"^ {0,3}(#{1,6})[ \t]+(.*?)\s*$")
REFERENCE_DEF = re.compile(r"^ {0,3}\[([^\]]+)\]:[ \t]*(\S.*?)[ \t]*$")
BAD_FENCE = re.compile(r"^\s*`{2}(?![`])([A-Za-z0-9_+.-]+)?\s*$")
HTML_ATTR = re.compile(
    r"""\b(src|href)\s*=\s*(?:"([^"]*)"|'([^']*)'|([^\s>]+))""", re.I
)
HTML_ANCHOR = re.compile(r"""\b(?:id|name)\s*=\s*["']([^"']+)["']""", re.I)
EXTERNAL_SCHEMES = {"http", "https", "mailto", "tel", "data"}


@dataclass
class Heading:
    line: int
    level: int
    text: str


@dataclass
class LinkUse:
    line: int
    dest: str
    image: bool


@dataclass
class Scan:
    path: Path
    rel: str
    text: str
    headings: list[Heading]
    links: list[LinkUse]
    anchors: set[str]


def strip_inline_code(line: str) -> str:
    """Blank out inline code spans while preserving line length."""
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
    """Reduce ATX heading inline markup to the text GitHub-style slugs use."""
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


def anchors_for(headings: list[Heading], explicit: set[str]) -> set[str]:
    anchors = set(explicit)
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
    """Parse (destination [title]) following an inline link bracket."""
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
    """Yield (is_image, destination) for inline Markdown links and images."""
    i = 0
    n = len(line)
    while i < n:
        if line[i] == "\\" and i + 1 < n:
            i += 2
            continue
        is_image = i + 1 < n and line[i] == "!" and line[i + 1] == "["
        bracket = i + 1 if is_image else i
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
        yield is_image, destination
        i = end + 1


def parse_reference_destination(rest: str) -> str | None:
    value = rest.strip()
    if not value:
        return None
    if value.startswith("<"):
        close = value.find(">")
        return value[1:close] if close != -1 else None
    match = re.match(r"([^\s]+)", value)
    return match.group(1) if match else None


def scan_html_links(line: str):
    for match in HTML_ATTR.finditer(line):
        attr = match.group(1).lower()
        destination = next((g for g in match.groups()[1:] if g is not None), "")
        yield attr == "src", destination


def walk_visible(text: str) -> tuple[list[tuple[int, str]], list[tuple[int, str]]]:
    """Return non-fence content lines and fence problems (1-based lines)."""
    visible: list[tuple[int, str]] = []
    issues: list[tuple[int, str]] = []
    fence_char = ""
    fence_len = 0
    fence_line = 0
    for number, line in enumerate(text.splitlines(), start=1):
        if fence_char:
            if re.match(r"^ {0,3}" + re.escape(fence_char) + "{" + str(fence_len) + r",}[ \t]*$", line):
                fence_char = ""
                fence_len = 0
            continue
        opening = FENCE_OPEN.match(line)
        if opening:
            fence_char = opening.group(1)[0]
            fence_len = len(opening.group(1))
            fence_line = number
            continue
        if re.match(r"^(?: {4}|\t)", line):
            continue
        if BAD_FENCE.match(line):
            issues.append((number, "malformed code fence; use three backticks"))
            continue
        visible.append((number, line))
    if fence_char:
        issues.append((fence_line, "code fence is not closed"))
    return visible, issues


def scan_file(path: Path, rel: str) -> tuple[Scan, list[tuple[int, str]]]:
    text = path.read_text(encoding="utf-8-sig")
    visible, issues = walk_visible(text)
    headings: list[Heading] = []
    links: list[LinkUse] = []
    explicit_anchors: set[str] = set()
    for number, line in visible:
        match = ATX_HEADING.match(line)
        if match:
            raw = re.sub(r"[ \t]+#+[ \t]*$", "", match.group(2))
            headings.append(Heading(number, len(match.group(1)), heading_plain_text(raw)))
        reference = REFERENCE_DEF.match(line)
        if reference:
            destination = parse_reference_destination(reference.group(2))
            if destination is not None:
                links.append(LinkUse(number, destination, False))
            continue
        visible_line = strip_inline_code(line)
        for is_image, destination in scan_inline_links(visible_line):
            links.append(LinkUse(number, destination, is_image))
        for is_image, destination in scan_html_links(visible_line):
            links.append(LinkUse(number, destination, is_image))
        for anchor in HTML_ANCHOR.finditer(visible_line):
            explicit_anchors.add(anchor.group(1))
    scan = Scan(path, rel, text, headings, links, anchors_for(headings, explicit_anchors))
    return scan, issues


def top_nonempty_line_numbers(text: str, count: int = 9) -> set[int]:
    numbers: set[int] = set()
    seen = 0
    for number, line in enumerate(text.splitlines(), start=1):
        if line.strip():
            numbers.add(number)
            seen += 1
            if seen >= count:
                break
    return numbers


class DocsChecker:
    def __init__(self, root: Path):
        self.root = root.resolve()
        self.errors: list[str] = []
        self.scans: dict[Path, Scan] = {}
        self.anchor_cache: dict[Path, set[str]] = {}
        self.stats = {"pages": 0, "relative_links": 0, "anchors": 0, "external": 0}

    def rel(self, path: Path) -> str:
        return path.resolve().relative_to(self.root).as_posix()

    def add(self, rel: str, message: str, line: int | None = None) -> None:
        location = rel if line is None else f"{rel}:{line}"
        self.errors.append(f"{location}: {message}")

    def load_scan(self, path: Path) -> Scan | None:
        resolved = path.resolve()
        if resolved in self.scans:
            return self.scans[resolved]
        try:
            rel = resolved.relative_to(self.root).as_posix()
        except ValueError:
            rel = str(resolved)
        try:
            scan, issues = scan_file(resolved, rel)
        except (OSError, UnicodeDecodeError) as exc:
            self.add(rel, f"cannot read as UTF-8: {exc}")
            return None
        for number, message in issues:
            self.add(rel, message, number)
        self.scans[resolved] = scan
        return scan

    def local_target(self, scan: Scan, destination: str) -> Path | None:
        """Return a local absolute target, or None for an external/non-relative URL."""
        destination = destination.strip()
        if not destination or destination.startswith("//"):
            return None
        try:
            parts = urlsplit(destination)
        except ValueError:
            return None
        if parts.scheme:
            return None
        if parts.path.startswith("/"):
            return None
        path_part = unquote(parts.path)
        if not path_part:
            return scan.path.resolve()
        if "\\" in path_part:
            return None
        return (scan.path.parent / path_part).resolve()

    def removed_docs_target(self, rel: str) -> bool:
        parts = rel.split("/")
        if len(parts) < 2 or parts[0] != "docs":
            return False
        if parts[1] == "dev":
            return True
        if len(parts) == 2 and parts[1].lower() == "plan.md":
            return True
        if parts[1] in LANGUAGES:
            remainder = "/".join(parts[2:])
            if remainder.endswith(".md") and remainder not in PAGE_TITLES:
                return True
        return False

    def check_tree(self) -> None:
        for lang in LANGUAGES:
            directory = self.root / "docs" / lang
            if not directory.is_dir():
                self.add(f"docs/{lang}", "missing documentation directory")
                continue
            files = sorted(
                path.relative_to(directory).as_posix()
                for path in directory.rglob("*")
                if path.is_file()
            )
            expected = sorted(PAGE_TITLES)
            for missing in sorted(set(expected) - set(files)):
                self.add(f"docs/{lang}", f"missing required page {missing}")
            for extra in sorted(set(files) - set(expected)):
                self.add(f"docs/{lang}", f"unexpected file in documentation tree: {extra}")
        if all((self.root / "docs" / lang).is_dir() for lang in LANGUAGES):
            for page in PAGE_TITLES:
                for lang in LANGUAGES:
                    path = self.root / "docs" / lang / page
                    if not path.is_file():
                        continue
                    scan = self.load_scan(path)
                    if scan is None:
                        continue
                    self.stats["pages"] += 1
                    h1 = [heading for heading in scan.headings if heading.level == 1]
                    if len(h1) != 1:
                        self.add(f"docs/{lang}/{page}", f"expected exactly one H1, found {len(h1)}")
                    elif h1[0].text != PAGE_TITLES[page][lang]:
                        self.add(
                            f"docs/{lang}/{page}",
                            f"H1 must be {PAGE_TITLES[page][lang]!r}, found {h1[0].text!r}",
                            h1[0].line,
                        )

        for lang in LANGUAGES:
            name = README_NAMES[lang]
            path = self.root / name
            if not path.is_file():
                self.add(name, "missing README")
                continue
            scan = self.load_scan(path)
            if scan is None:
                continue
            h1 = [heading for heading in scan.headings if heading.level == 1]
            if len(h1) != 1:
                self.add(name, f"expected exactly one H1, found {len(h1)}")
            self.check_readme_ending(scan)

    def check_readme_ending(self, scan: Scan) -> None:
        lines = scan.text.lstrip("\ufeff").splitlines()
        nonempty = [line.strip() for line in lines if line.strip()]
        expected_hash_ok = False
        if nonempty:
            normalized = nonempty[-1].replace("\u2019", "'").replace("\u2018", "'")
            expected_hash_ok = (
                hashlib.sha256(normalized.encode("utf-8")).hexdigest() == FINAL_LINE_SHA256
            )
        if not expected_hash_ok:
            self.add(scan.rel, "final non-empty line must be the required license statement", len(lines))
        h2 = [heading for heading in scan.headings if heading.level == 2]
        lang = "zh-CN" if scan.rel == "README.zh-CN.md" else "en"
        license_heading_ok = False
        if h2:
            last = h2[-1].text.strip()
            if lang == "en":
                license_heading_ok = last.lower() == "license"
            else:
                license_heading_ok = ("许可" in last) or ("license" in last.lower())
        if not license_heading_ok:
            self.add(scan.rel, "README must end with a License section")

    def anchors_for_target(self, path: Path) -> set[str]:
        resolved = path.resolve()
        if resolved in self.scans:
            return self.scans[resolved].anchors
        if resolved not in self.anchor_cache:
            try:
                scan, _issues = scan_file(resolved, str(resolved))
                self.anchor_cache[resolved] = scan.anchors
            except (OSError, UnicodeDecodeError):
                self.anchor_cache[resolved] = set()
        return self.anchor_cache[resolved]

    def validate_links(self, scan: Scan) -> None:
        for link in scan.links:
            destination = link.dest.strip()
            if not destination:
                self.add(scan.rel, "empty link destination", link.line)
                continue
            if destination.startswith("//"):
                self.add(scan.rel, "use a relative link, not a protocol-relative URL", link.line)
                continue
            try:
                parts = urlsplit(destination)
            except ValueError:
                self.add(scan.rel, f"malformed link destination {destination!r}", link.line)
                continue
            scheme = parts.scheme.lower()
            if scheme:
                if scheme in EXTERNAL_SCHEMES:
                    self.stats["external"] += 1
                else:
                    self.add(scan.rel, f"unsupported link scheme {scheme!r}", link.line)
                continue
            if parts.path.startswith("/"):
                self.add(scan.rel, "link must be relative; absolute filesystem paths are not allowed", link.line)
                continue
            path_part = unquote(parts.path)
            if "\\" in path_part:
                self.add(scan.rel, "relative link must use forward slashes", link.line)
                continue
            if path_part:
                target = (scan.path.parent / path_part).resolve()
            else:
                target = scan.path.resolve()
            try:
                target_rel = target.relative_to(self.root).as_posix()
            except ValueError:
                self.add(scan.rel, "relative link escapes the repository", link.line)
                continue
            try:
                exists = target.exists()
            except OSError:
                exists = False
            if self.removed_docs_target(target_rel):
                self.add(scan.rel, f"links to a removed documentation path: {target_rel}", link.line)
                continue
            if not exists:
                self.add(scan.rel, f"broken relative link: {destination!r}", link.line)
                continue
            self.stats["relative_links"] += 1
            fragment = unquote(parts.fragment)
            if not fragment:
                continue
            if target.is_dir():
                self.add(scan.rel, "anchor fragment used with a directory target", link.line)
                continue
            if target.suffix.lower() != ".md":
                self.add(scan.rel, "anchor fragment used with a non-Markdown target", link.line)
                continue
            anchors = self.scans[target].anchors if target in self.scans else self.anchors_for_target(target)
            if fragment not in anchors:
                self.add(scan.rel, f"anchor #{fragment} not found in {target_rel}", link.line)
            else:
                self.stats["anchors"] += 1

    def required_top_targets(self, scan: Scan, lang: str, page: str | None) -> list[Path]:
        if page is None:
            if lang == "en":
                return [
                    (self.root / "README.zh-CN.md").resolve(),
                    (self.root / "docs" / "zh-CN" / "index.md").resolve(),
                ]
            return [
                (self.root / "README.md").resolve(),
                (self.root / "docs" / "en" / "index.md").resolve(),
            ]
        other = "zh-CN" if lang == "en" else "en"
        own_readme = "README.md" if lang == "en" else "README.zh-CN.md"
        return [
            (self.root / "docs" / other / page).resolve(),
            (self.root / own_readme).resolve(),
        ]

    def check_switches_and_readme_content(self) -> None:
        for lang in LANGUAGES:
            name = README_NAMES[lang]
            path = self.root / name
            if not path.is_file() or self.load_scan(path) is None:
                continue
            scan = self.scans[path.resolve()]
            self.check_switch(scan, lang, None)
            targets = {target for link in scan.links if (target := self.local_target(scan, link.dest)) is not None}
            for page in PAGE_TITLES:
                required = (self.root / "docs" / lang / page).resolve()
                if required not in targets:
                    self.add(name, f"README must link to all ten {lang} documentation pages; missing docs/{lang}/{page}")
            image_targets = set()
            for link in scan.links:
                if not link.image:
                    continue
                target = self.local_target(scan, link.dest)
                if target is not None:
                    image_targets.add(target)
            for image in REQUIRED_IMAGES[lang]:
                if (self.root / image).resolve() not in image_targets:
                    self.add(name, f"README must embed {image}")

        for lang in LANGUAGES:
            directory = self.root / "docs" / lang
            if not directory.is_dir():
                continue
            for page in PAGE_TITLES:
                path = directory / page
                if not path.is_file():
                    continue
                scan = self.load_scan(path)
                if scan is not None:
                    self.check_switch(scan, lang, page)

        for image in ("assets/screenshots/dashboard-en.png", "assets/screenshots/dashboard-zh.png", "assets/diagrams/architecture.svg"):
            path = self.root / image
            if not path.is_file():
                self.add(image, "required image asset is missing")
            elif path.stat().st_size == 0:
                self.add(image, "required image asset is empty")

    def check_switch(self, scan: Scan, lang: str, page: str | None) -> None:
        top_numbers = top_nonempty_line_numbers(scan.text)
        top_targets = {
            target
            for link in scan.links
            if link.line in top_numbers and (target := self.local_target(scan, link.dest)) is not None
        }
        for expected in self.required_top_targets(scan, lang, page):
            if expected not in top_targets:
                expected_rel = expected.relative_to(self.root).as_posix()
                self.add(scan.rel, f"missing required language/README link near the top: {expected_rel}")

    def run(self) -> bool:
        self.check_tree()
        self.check_switches_and_readme_content()
        for scan in list(self.scans.values()):
            self.validate_links(scan)
        return not self.errors


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Validate the Tsubasa-Sharp public documentation trees.")
    parser.add_argument("--root", type=Path, default=REPO_ROOT, help="repository root (default: the repository containing this script)")
    args = parser.parse_args(argv)
    root = args.root.resolve()
    checker = DocsChecker(root)
    passed = checker.run()
    for error in checker.errors:
        print(error, file=sys.stderr)
    if not passed:
        print(f"Documentation checks failed with {len(checker.errors)} error(s).", file=sys.stderr)
        return 1
    print(
        "Documentation checks passed: "
        f"{checker.stats['pages']} pages, {checker.stats['relative_links']} relative links, "
        f"{checker.stats['anchors']} anchors, {checker.stats['external']} external links skipped."
    )
    return 0


if __name__ == "__main__":
    sys.exit(main())
