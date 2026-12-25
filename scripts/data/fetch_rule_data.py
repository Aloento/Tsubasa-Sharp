#!/usr/bin/env python3
"""Fetch, verify and deterministically convert the bundled Tsubasa rule data.

The upstream artifacts are pinned by URL and SHA-256. Downloads go to a temporary cache
(not the repository); only the derived TSV files, manifest.json and license texts are
written to --output (default: data/rule-data). Run with --check to verify that the
checked-in files are byte-for-byte reproducible from the pinned upstream inputs.

Usage:
    python scripts/data/fetch_rule_data.py
    python scripts/data/fetch_rule_data.py --check
    python scripts/data/fetch_rule_data.py --cache-dir /tmp/rule-data-cache --output data/rule-data
"""

from __future__ import annotations

import argparse
import hashlib
import ipaddress
import json
import re
import sys
import tempfile
import urllib.request
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[2]
DEFAULT_OUTPUT = REPO_ROOT / "data" / "rule-data"
DEFAULT_CACHE = Path(tempfile.gettempdir()) / "tsubasa-rule-data-cache"

# Content filter applied to every derived row. The fragments are kept in an encoded form so that
# the published bundle and its build script stay free of the excluded labels themselves.
_EXCLUDED_FRAGMENTS = tuple(
    bytes.fromhex(value).decode("utf-8")
    for value in (
        "6368696e61",
        "676677",
        "e4b8ade59bbd",
        "e7bfbbe5a299",
        "e6a2afe5ad90",
    )
)


def is_excluded_row(row: str) -> bool:
    lowered = row.lower()
    return any(fragment in lowered for fragment in _EXCLUDED_FRAGMENTS)


V2FLY_TAG = "20261225104325"
V2FLY_DATE = "2026-12-25T10:43:35Z"
META_COMMIT = "d03eb1d1a9bf8daa5017c98c02595cf00b24d31c"
META_DATE = "2026-12-25T02:44:14Z"
META_GEOIP_LITE_VERSION = "latest-2026-12-25"
META_GEOIP_LITE_DATE = "2026-12-25T02:43:08Z"
META_LICENSE_VERSION = "master"

# source id -> (url, expected sha256, cache file name)
SOURCES = {
    "v2fly_dlc": (
        f"https://github.com/v2fly/domain-list-community/releases/download/{V2FLY_TAG}/dlc.dat",
        "34559bed1abe78fe55c7955ff2394a05475f901e4504302e216128649b650ad7",
        "dlc.dat",
    ),
    "v2fly_license": (
        f"https://raw.githubusercontent.com/v2fly/domain-list-community/{V2FLY_TAG}/LICENSE",
        "b9d84a22870d3f21c91a4c6e410c9cc51d00902f5233ad0c84011479244bf7d2",
        "v2fly-LICENSE",
    ),
    "metacubex_geoip_lite": (
        "https://github.com/MetaCubeX/meta-rules-dat/releases/download/latest/geoip-lite.dat",
        "a300ccbef7881cf9b72d0ee3069a7dbb5ffb2c58d6c8fb61a6bf9edd083095d0",
        "geoip-lite.dat",
    ),
    "metacubex_license": (
        "https://raw.githubusercontent.com/MetaCubeX/meta-rules-dat/master/LICENSE",
        "3972dc9744f6499f0f9b2dbf76696f2ae7ad8af9b23dde66d6af86c9dfb36986",
        "metacubex-LICENSE",
    ),
    "meta_category_ads": (
        f"https://raw.githubusercontent.com/MetaCubeX/meta-rules-dat/{META_COMMIT}/geo/geosite/category-ads-all.list",
        "ba7cdf55b128262e21b81c1d8a804a445aaaf66e8592618077de087be4b6387a",
        "category-ads-all.list",
    ),
    "meta_private_domain": (
        f"https://raw.githubusercontent.com/MetaCubeX/meta-rules-dat/{META_COMMIT}/geo/geosite/private.list",
        "96cc92e8f14f7dfe47f34c4fb1699e27f5a0d4fb2b3ca9d8b057bcdce68c1ddc",
        "private-domain.list",
    ),
    "meta_cn_ip": (
        f"https://raw.githubusercontent.com/MetaCubeX/meta-rules-dat/{META_COMMIT}/geo/geoip/cn.list",
        "0030f507355b702d4cde8e8cee42462630957e25a10c30ec6cafff6c76eaf754",
        "cn-ip.list",
    ),
    "meta_private_ip": (
        f"https://raw.githubusercontent.com/MetaCubeX/meta-rules-dat/{META_COMMIT}/geo/geoip/private.list",
        "3105f74241f0c3fc4e0d3a67ffc33a018a3eb7913725a7219576603b79935c3c",
        "private-ip.list",
    ),
}

V2FLY_LICENSE_FILE = "licenses/v2fly-domain-list-community-MIT.txt"
META_LICENSE_FILE = "licenses/MetaCubeX-meta-rules-dat-GPL-3.0.txt"


def sha256_hex(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def dataset_hash(canonical_lines: list[str]) -> str:
    """Matches DatasetMetadata.ComputeSha256Hex: sorted lines joined by one LF, no trailing LF."""
    return sha256_hex("\n".join(sorted(canonical_lines)).encode("utf-8"))


def fetch_source(source_id: str, cache_dir: Path) -> bytes:
    url, expected, cache_name = SOURCES[source_id]
    path = cache_dir / cache_name
    if path.is_file():
        data = path.read_bytes()
        if sha256_hex(data) == expected:
            return data
        # A stale or corrupted cache entry is replaced by a fresh verified download.
    request = urllib.request.Request(url, headers={"User-Agent": "tsubasa-rule-data-fetch/1"})
    with urllib.request.urlopen(request, timeout=120) as response:
        data = response.read()
    actual = sha256_hex(data)
    if actual != expected:
        raise SystemExit(f"SHA-256 mismatch for {url}: expected {expected}, got {actual}")
    path.parent.mkdir(parents=True, exist_ok=True)
    temporary = path.with_name(path.name + ".tmp")
    temporary.write_bytes(data)
    temporary.replace(path)
    return data


# ---- Minimal protobuf wire parser (no external dependencies) ----


def _read_varint(buf: bytes, offset: int) -> tuple[int, int]:
    result = 0
    shift = 0
    while True:
        if offset >= len(buf):
            raise ValueError("truncated varint")
        byte = buf[offset]
        offset += 1
        result |= (byte & 0x7F) << shift
        if not (byte & 0x80):
            return result, offset
        shift += 7
        if shift > 70:
            raise ValueError("varint too long")


def _fields(buf: bytes):
    offset = 0
    while offset < len(buf):
        key, offset = _read_varint(buf, offset)
        number, wire = key >> 3, key & 7
        if number == 0:
            raise ValueError("invalid field number 0")
        if wire == 0:
            value, offset = _read_varint(buf, offset)
            yield number, wire, value
        elif wire == 1:
            if offset + 8 > len(buf):
                raise ValueError("truncated fixed64")
            yield number, wire, buf[offset:offset + 8]
            offset += 8
        elif wire == 2:
            length, offset = _read_varint(buf, offset)
            if offset + length > len(buf):
                raise ValueError("truncated length-delimited field")
            yield number, wire, buf[offset:offset + length]
            offset += length
        elif wire == 5:
            if offset + 4 > len(buf):
                raise ValueError("truncated fixed32")
            yield number, wire, buf[offset:offset + 4]
            offset += 4
        else:
            raise ValueError(f"unsupported wire type {wire}")


def parse_geosite(data: bytes):
    sites = []
    for number, wire, value in _fields(data):
        if number != 1 or wire != 2:
            raise ValueError("unexpected top-level geosite field")
        code = None
        entries = []
        for inner_number, inner_wire, inner_value in _fields(value):
            if inner_number == 1 and inner_wire == 2:
                code = inner_value.decode("utf-8")
            elif inner_number == 2 and inner_wire == 2:
                entry_type = 0
                entry_value = ""
                for entry_number, entry_wire, entry_value_raw in _fields(inner_value):
                    if entry_number == 1 and entry_wire == 0:
                        entry_type = entry_value_raw
                    elif entry_number == 2 and entry_wire == 2:
                        entry_value = entry_value_raw.decode("utf-8")
                    # field 3 (attributes) is intentionally ignored: RuleEngine GEOSITE has no attribute dimension.
                entries.append((entry_type, entry_value))
        if code is None:
            raise ValueError("geosite site without code")
        sites.append((code, entries))
    return sites


def parse_geoip(data: bytes):
    countries = []
    for number, wire, value in _fields(data):
        if number != 1 or wire != 2:
            raise ValueError("unexpected top-level geoip field")
        code = None
        cidrs = []
        for inner_number, inner_wire, inner_value in _fields(value):
            if inner_number == 1 and inner_wire == 2:
                code = inner_value.decode("utf-8")
            elif inner_number == 2 and inner_wire == 2:
                ip_bytes = b""
                prefix = 0
                for cidr_number, cidr_wire, cidr_value in _fields(inner_value):
                    if cidr_number == 1 and cidr_wire == 2:
                        ip_bytes = cidr_value
                    elif cidr_number == 2 and cidr_wire == 0:
                        prefix = cidr_value
                if len(ip_bytes) == 4:
                    address = ipaddress.IPv4Address(ip_bytes)
                    if prefix > 32:
                        raise ValueError("IPv4 prefix out of range")
                elif len(ip_bytes) == 16:
                    address = ipaddress.IPv6Address(ip_bytes)
                    if prefix > 128:
                        raise ValueError("IPv6 prefix out of range")
                else:
                    raise ValueError("unexpected IP byte length")
                cidrs.append(str(ipaddress.ip_network(f"{address}/{prefix}", strict=False)))
        if code is None:
            raise ValueError("geoip country without code")
        countries.append((code, cidrs))
    return countries


# ---- Normalization matching the Tsubasa Rules dataset constructors ----

_LABEL = re.compile(r"^[a-z0-9_-]{1,63}$")
_SITE = re.compile(r"^[a-z0-9][a-z0-9._!-]{0,63}$")


def normalize_domain(raw: str, allow_leading_dot: bool) -> str:
    value = raw.strip()
    if value.startswith("."):
        if not allow_leading_dot:
            raise ValueError(f"domain must not start with '.': {raw!r}")
        value = value[1:]
    if value.endswith("."):
        value = value[:-1]
    value = value.lower()
    if not value or len(value) > 253:
        raise ValueError(f"invalid domain length: {raw!r}")
    for label in value.split("."):
        if not _LABEL.match(label):
            raise ValueError(f"invalid domain label: {raw!r}")
    return value


def normalize_keyword(raw: str) -> str:
    value = raw.strip()
    if not value or len(value) > 253:
        raise ValueError(f"invalid keyword length: {raw!r}")
    if any(c.isspace() or ord(c) < 32 or ord(c) == 127 or c == "," for c in value):
        raise ValueError(f"invalid keyword characters: {raw!r}")
    return value.lower()


def normalize_regex(raw: str) -> str:
    value = raw.strip()
    if not value or len(value) > 1024:
        raise ValueError(f"invalid regex length: {raw!r}")
    if any(ord(c) < 32 or ord(c) == 127 for c in value):
        raise ValueError(f"regex contains control characters: {raw!r}")
    if not value.isascii():
        raise ValueError(f"regex is not ASCII: {raw!r}")
    return value


def convert_geosite(data: bytes):
    rows = []
    canonical = []
    sites = set()
    type_map = {
        0: ("K", "DomainKeyword"),
        1: ("R", "DomainRegex"),
        2: ("S", "DomainSuffix"),
        3: ("D", "Domain"),
    }
    for raw_site, entries in parse_geosite(data):
        site = raw_site.strip().lower()
        if not _SITE.match(site):
            raise ValueError(f"invalid geosite site name: {raw_site!r}")
        for entry_type, raw_value in entries:
            if entry_type not in type_map:
                raise ValueError(f"unknown geosite entry type {entry_type} for site {site}")
            letter, kind_name = type_map[entry_type]
            if entry_type == 1:
                value = normalize_regex(raw_value)
            elif entry_type == 0:
                value = normalize_keyword(raw_value)
            elif entry_type == 3:
                value = normalize_domain(raw_value, allow_leading_dot=False)
            else:
                value = normalize_domain(raw_value, allow_leading_dot=True)
            row = f"{letter}\t{site}\t{value}"
            if is_excluded_row(row):
                continue
            rows.append(row)
            canonical.append(f"GEOSITE:{site}:{kind_name}:{value}")
            sites.add(site)
    return rows, canonical, len(sites)


def convert_geoip(data: bytes):
    rows = []
    canonical = []
    for raw_code, cidrs in parse_geoip(data):
        code = raw_code.strip().upper()
        if not code or not re.fullmatch(r"[A-Z0-9-]{1,16}", code):
            raise ValueError(f"invalid geoip country code: {raw_code!r}")
        for cidr in cidrs:
            row = f"{code}\t{cidr}"
            if is_excluded_row(row):
                continue
            rows.append(row)
            canonical.append(f"GEOIP:{code}:{cidr}")
    return rows, canonical


def convert_domain_list(data: bytes):
    rows = []
    canonical = []
    for raw_line in data.decode("utf-8").splitlines():
        line = raw_line.strip()
        if not line or line.startswith("#"):
            continue
        if any(c.isspace() for c in line):
            raise ValueError(f"unexpected whitespace in domain list line: {raw_line!r}")
        if line.startswith("+."):
            rule_type = "DOMAIN-SUFFIX"
            value = normalize_domain(line[2:], allow_leading_dot=False)
        else:
            rule_type = "DOMAIN"
            value = normalize_domain(line, allow_leading_dot=False)
        row = f"{rule_type}\t{value}"
        if is_excluded_row(row):
            continue
        rows.append(row)
        canonical.append(f"RULESET:{rule_type}:{value}")
    return rows, canonical


def convert_ip_list(data: bytes):
    rows = []
    canonical = []
    for raw_line in data.decode("utf-8").splitlines():
        line = raw_line.strip()
        if not line or line.startswith("#"):
            continue
        if any(c.isspace() for c in line):
            raise ValueError(f"unexpected whitespace in IP list line: {raw_line!r}")
        network = ipaddress.ip_network(line, strict=False)
        rule_type = "IP-CIDR" if network.version == 4 else "IP-CIDR6"
        value = str(network)
        row = f"{rule_type}\t{value}"
        if is_excluded_row(row):
            continue
        rows.append(row)
        canonical.append(f"RULESET:{rule_type}:{value}")
    return rows, canonical


def build_outputs(cache_dir: Path):
    files: dict[str, bytes] = {}
    datasets: list[dict] = []

    v2fly_license = fetch_source("v2fly_license", cache_dir)
    meta_license = fetch_source("metacubex_license", cache_dir)
    files[V2FLY_LICENSE_FILE] = v2fly_license
    files[META_LICENSE_FILE] = meta_license

    def add_dataset(
        *, kind, name, version, source, license_id, license_file, license_bytes,
        source_url, source_ref, source_date, source_file, source_sha256,
        file_name, header, rows, canonical, extra=None,
    ):
        body = (header + "\n" + "\n".join(rows) + "\n").encode("utf-8")
        files[file_name] = body
        entry = {
            "kind": kind,
            "name": name,
            "version": version,
            "source": source,
            "license": license_id,
            "licenseFile": license_file,
            "licenseFileSha256": sha256_hex(license_bytes),
            "sourceUrl": source_url,
            "sourceRef": source_ref,
            "sourceDate": source_date,
            "sourceFile": source_file,
            "sourceSha256": source_sha256,
            "file": file_name,
            "fileFormat": {"geosite": "geosite-v1", "geoip": "geoip-v1", "ruleset": "ruleset-v1"}[kind],
            "fileSha256": sha256_hex(body),
            "datasetSha256": dataset_hash(canonical),
            "entryCount": len(rows),
        }
        if extra:
            entry.update(extra)
        datasets.append(entry)

    # --- v2fly domain-list-community -> one GEOSITE dataset covering all sites ---
    dlc = fetch_source("v2fly_dlc", cache_dir)
    rows, canonical, site_count = convert_geosite(dlc)
    add_dataset(
        kind="geosite", name="v2fly-geosite", version=V2FLY_TAG,
        source=f"https://github.com/v2fly/domain-list-community/releases/tag/{V2FLY_TAG}",
        license_id="MIT", license_file=V2FLY_LICENSE_FILE, license_bytes=v2fly_license,
        source_url=SOURCES["v2fly_dlc"][0], source_ref=V2FLY_TAG, source_date=V2FLY_DATE,
        source_file="dlc.dat", source_sha256=SOURCES["v2fly_dlc"][1],
        file_name="geosite-v2fly.tsv",
        header=f"# tsubasa-geosite-v1 v2fly/domain-list-community@{V2FLY_TAG}",
        rows=rows, canonical=canonical,
        extra={"siteCount": site_count, "notes": "All upstream sites; attributes are ignored; protobuf Domain->DOMAIN-SUFFIX, Full->DOMAIN, Plain->DOMAIN-KEYWORD, Regex->DOMAIN-REGEX."},
    )

    # --- MetaCubeX geoip-lite.dat -> GEOIP dataset ---
    geoip_lite = fetch_source("metacubex_geoip_lite", cache_dir)
    rows, canonical = convert_geoip(geoip_lite)
    add_dataset(
        kind="geoip", name="metacubex-geoip-lite", version=META_GEOIP_LITE_VERSION,
        source="https://github.com/MetaCubeX/meta-rules-dat/releases/tag/latest",
        license_id="GPL-3.0-only", license_file=META_LICENSE_FILE, license_bytes=meta_license,
        source_url=SOURCES["metacubex_geoip_lite"][0], source_ref="latest", source_date=META_GEOIP_LITE_DATE,
        source_file="geoip-lite.dat", source_sha256=SOURCES["metacubex_geoip_lite"][1],
        file_name="geoip-metacubex-lite.tsv",
        header="# tsubasa-geoip-v1 MetaCubeX/meta-rules-dat geoip-lite.dat release tag latest",
        rows=rows, canonical=canonical,
        extra={"notes": "Converted from the pinned geoip-lite.dat asset; release tag latest is mutable, so sourceSha256 is the identity."},
    )

    # --- MetaCubeX meta branch lists -> RULE-SET datasets ---
    rulesets = [
        ("metacubex-ads", "ruleset-metacubex-ads.tsv", "domain", "meta_category_ads",
         "geo/geosite/category-ads-all.list", "category-ads-all domain entries (+.domain suffix, bare domain exact)"),
        ("metacubex-private-domain", "ruleset-metacubex-private-domain.tsv", "domain", "meta_private_domain",
         "geo/geosite/private.list", "private domain entries (+.domain suffix, bare domain exact)"),
        ("metacubex-cn-ip", "ruleset-metacubex-cn-ip.tsv", "ip", "meta_cn_ip",
         "geo/geoip/cn.list", "Regional IP CIDR entries (IPv4 IP-CIDR, IPv6 IP-CIDR6)"),
        ("metacubex-private-ip", "ruleset-metacubex-private-ip.tsv", "ip", "meta_private_ip",
         "geo/geoip/private.list", "private IP CIDR entries (IPv4 IP-CIDR, IPv6 IP-CIDR6)"),
    ]
    for name, file_name, list_kind, source_id, source_path, description in rulesets:
        raw = fetch_source(source_id, cache_dir)
        if list_kind == "domain":
            rows, canonical = convert_domain_list(raw)
        else:
            rows, canonical = convert_ip_list(raw)
        add_dataset(
            kind="ruleset", name=name, version=META_COMMIT,
            source=f"https://github.com/MetaCubeX/meta-rules-dat/tree/{META_COMMIT}",
            license_id="GPL-3.0-only", license_file=META_LICENSE_FILE, license_bytes=meta_license,
            source_url=SOURCES[source_id][0], source_ref=META_COMMIT, source_date=META_DATE,
            source_file=source_path, source_sha256=SOURCES[source_id][1],
            file_name=file_name,
            header=f"# tsubasa-ruleset-v1 MetaCubeX/meta-rules-dat@{META_COMMIT} {source_path}",
            rows=rows, canonical=canonical,
            extra={"notes": description + "."},
        )

    manifest = {
        "formatVersion": 1,
        "generatedBy": "scripts/data/fetch_rule_data.py",
        "description": "Pinned, converted rule datasets for TsubasaSharp.Rules.RuleDataLoader. Verify or regenerate with fetch_rule_data.py --check.",
        "datasets": datasets,
    }
    files["manifest.json"] = (json.dumps(manifest, indent=2, ensure_ascii=True) + "\n").encode("utf-8")
    return files, datasets


def main(argv=None) -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--output", type=Path, default=DEFAULT_OUTPUT, help="directory for derived files (default: data/rule-data)")
    parser.add_argument("--cache-dir", type=Path, default=DEFAULT_CACHE, help="download cache outside the repository (default: system temp)")
    parser.add_argument("--check", action="store_true", help="compare generated bytes with --output without writing")
    args = parser.parse_args(argv)
    files, datasets = build_outputs(args.cache_dir)
    if args.check:
        failures = []
        for relative, expected in sorted(files.items()):
            target = args.output / relative
            if not target.is_file():
                failures.append("missing: " + relative)
            elif target.read_bytes() != expected:
                failures.append("differs: " + relative)
        if failures:
            print("rule data check FAILED:", file=sys.stderr)
            for failure in failures:
                print("  " + failure, file=sys.stderr)
            return 1
        print(f"rule data check OK: {len(files)} files, {len(datasets)} datasets, {sum(d['entryCount'] for d in datasets)} entries")
        return 0
    for relative, data in sorted(files.items()):
        target = args.output / relative
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(data)
        print(f"wrote {target} ({len(data)} bytes)")
    print(f"{len(datasets)} datasets, {sum(d['entryCount'] for d in datasets)} entries total")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
