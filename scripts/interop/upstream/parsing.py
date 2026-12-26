"""Pure parsing and capability assertions for the latest-only upstream interop harness.

Kept free of process, socket and filesystem side effects so the command matrix can be
unit-tested deterministically.
"""
from __future__ import annotations

import re
from dataclasses import dataclass, field

# Public upstream capability bits (pinned tsubasa @0fcb1e0, crypto/crypto.go).
CAP_BITS: dict[str, int] = {
    "CapPq": 0,
    "CapStream": 3,
    "CapDatagram": 4,
    "CapCarry": 5,
    "CapHops": 6,
    "Cap310Hi": 7,
    "Cap310Lo": 8,
    "CapBack": 12,
    "Cap312": 15,
}
BIT_NAMES: dict[int, str] = {
    0: "CapPq",
    3: "CapStream",
    4: "CapDatagram",
    5: "CapCarry",
    6: "CapHops",
    7: "Cap310.7",
    8: "Cap310.8",
    12: "CapBack",
    15: "Cap312",
}
PUBLIC_BITS = frozenset(BIT_NAMES)
PRIVATE_BIT_MIN = 32

# Latest-only expectations for our CLI log lines (advertised and negotiated).
CAP_PQ = 1 << CAP_BITS["CapPq"]
CAP_STREAM = 1 << CAP_BITS["CapStream"]
CAP_DATAGRAM = 1 << CAP_BITS["CapDatagram"]
CAP_310 = (1 << CAP_BITS["Cap310Hi"]) | (1 << CAP_BITS["Cap310Lo"])
CAP_BACK = 1 << CAP_BITS["CapBack"]
CAP_312 = 1 << CAP_BITS["Cap312"]

ECHO_REQUIRED_CAPS = CAP_PQ | CAP_312
STREAMS_REQUIRED_CAPS = CAP_PQ | CAP_STREAM | CAP_DATAGRAM | CAP_310 | CAP_312

_CAPS_RE = re.compile(r"(?<![A-Za-z0-9_])caps\s*=\s*0x([0-9a-fA-F]+)")
_ADVERTISED_RE = re.compile(r"(?<![A-Za-z0-9_])capabilities\s*=\s*0x([0-9a-fA-F]+)")


def bit_indices(mask: int) -> list[int]:
    """Bit positions set in mask, least significant first."""
    if mask < 0:
        raise ValueError("capability mask must be non-negative")
    return [bit for bit in range(mask.bit_length()) if mask >> bit & 1]


def describe_mask(mask: int) -> str:
    """Human-readable capability mask, e.g. 0x8001 -> CapPq|Cap312."""
    names = [BIT_NAMES.get(bit, f"bit{bit}") for bit in bit_indices(mask)]
    return "|".join(names) if names else "none"


def parse_negotiated_caps(text: str) -> list[int]:
    """Every negotiated `caps=0x...` value in our CLI log, in order of appearance."""
    return [int(value, 16) for value in _CAPS_RE.findall(text)]


def parse_advertised_caps(text: str) -> list[int]:
    """Every advertised `capabilities=0x...` value in our CLI log."""
    return [int(value, 16) for value in _ADVERTISED_RE.findall(text)]


def check_mask(mask: int, required: int = 0) -> list[str]:
    """Problems with one capability mask: missing required bits, private or reserved bits."""
    problems: list[str] = []
    for bit in bit_indices(required):
        if not mask >> bit & 1:
            problems.append(f"missing required {BIT_NAMES.get(bit, f'bit{bit}')}")
    for bit in bit_indices(mask):
        if bit >= PRIVATE_BIT_MIN:
            problems.append(f"private/obsolete capability bit {bit} advertised")
        elif bit not in PUBLIC_BITS:
            problems.append(f"reserved or legacy capability bit {bit} advertised")
    return problems


@dataclass(frozen=True)
class CapsReport:
    negotiated: tuple[int, ...] = ()
    advertised: tuple[int, ...] = ()
    problems: tuple[str, ...] = ()

    def summary(self) -> str:
        parts = []
        if self.negotiated:
            parts.append("negotiated=" + ", ".join(f"0x{value:x} ({describe_mask(value)})" for value in self.negotiated))
        else:
            parts.append("negotiated=<no caps= line>")
        if self.advertised:
            parts.append("advertised=" + ", ".join(f"0x{value:x} ({describe_mask(value)})" for value in self.advertised))
        return "; ".join(parts)

    def as_dict(self) -> dict[str, object]:
        return {
            "negotiated": [f"0x{value:x}" for value in self.negotiated],
            "advertised": [f"0x{value:x}" for value in self.advertised],
            "problems": list(self.problems),
        }


def assess_caps(
    log_text: str,
    required_negotiated: int,
    *,
    require_evidence: bool = True,
    allow_advertised_without_negotiated: bool = False,
) -> CapsReport:
    """Assess our CLI log against latest-only capability rules.

    Every negotiated caps value must include every required bit and must contain neither
    private bits (>= 32) nor reserved/legacy bits. Every advertised capabilities value
    must likewise be free of private/reserved bits. A missing negotiated caps line is a
    failure when require_evidence is true: a successful echo alone does not prove which
    capabilities the two ends negotiated.

    Server-side logs may not print a negotiated caps line. For those call sites pass
    allow_advertised_without_negotiated=True: when no negotiated caps line exists, the
    advertised capabilities line becomes the evidence and must itself include every
    required bit. If a negotiated caps line exists it is always the authoritative check.
    This keeps the forward direction verifiable without requiring an unspecified
    production log change: the pinned latest upstream client only brings a session up and
    echoes data over Cap312 when our server advertised and negotiated it.
    """
    negotiated = parse_negotiated_caps(log_text)
    advertised = parse_advertised_caps(log_text)
    problems: list[str] = []
    if negotiated:
        for value in negotiated:
            problems.extend(
                f"negotiated caps 0x{value:x}: {problem}" for problem in check_mask(value, required_negotiated)
            )
    elif allow_advertised_without_negotiated:
        if not advertised and require_evidence:
            problems.append("no negotiated caps=0x... or advertised capabilities=0x... line in our CLI log")
        for value in advertised:
            problems.extend(
                f"advertised capabilities 0x{value:x}: {problem}"
                for problem in check_mask(value, required_negotiated)
            )
    elif require_evidence:
        problems.append("no negotiated caps=0x... line in our CLI log")
    for value in advertised:
        problems.extend(f"advertised capabilities 0x{value:x}: {problem}" for problem in check_mask(value, 0))
    return CapsReport(tuple(negotiated), tuple(advertised), tuple(problems))


def missing_markers(text: str, markers: tuple[str, ...] | list[str]) -> list[str]:
    """Markers required in text that are absent."""
    return [marker for marker in markers if marker not in text]


def present_markers(text: str, markers: tuple[str, ...] | list[str]) -> list[str]:
    """Markers forbidden in text that are present (case-insensitive)."""
    lowered = text.lower()
    return [marker for marker in markers if marker.lower() in lowered]


def require_any(text: str, markers: tuple[str, ...] | list[str]) -> bool:
    return any(marker in text for marker in markers)

__all__ = [
    "BIT_NAMES",
    "CAP_310",
    "CAP_312",
    "CAP_BACK",
    "CAP_BITS",
    "CAP_DATAGRAM",
    "CAP_PQ",
    "CAP_STREAM",
    "CapsReport",
    "ECHO_REQUIRED_CAPS",
    "PRIVATE_BIT_MIN",
    "PUBLIC_BITS",
    "STREAMS_REQUIRED_CAPS",
    "assess_caps",
    "bit_indices",
    "check_mask",
    "describe_mask",
    "missing_markers",
    "parse_advertised_caps",
    "parse_negotiated_caps",
    "present_markers",
    "require_any",
]
