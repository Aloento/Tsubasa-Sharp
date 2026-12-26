"""Declarative adapter table for the Tsubasa-Sharp side of interop scenarios.

Scenario logic names a role (for example ``streams-client``); it never spells out our
CLI arguments. This table is the single place where our invocations live, and every
entry carries its contract status:

* ``supported``          - invocation exists in the current CommandLine help and is used now.
* ``awaiting-contract``  - candidate argv is recorded, but the latest feature/flag surface
                            is not wired or the contract is not frozen. Scenarios FAIL with
                            this explicit reason; ``--try-provisional`` may attempt argv.
* ``missing``            - no CLI invocation exists for the capability. Scenarios FAIL.

When the latest CLI contract freezes, update only this table (argv, status, reason).
"""
from __future__ import annotations

from dataclasses import dataclass
from enum import Enum


class RoleStatus(str, Enum):
    SUPPORTED = "supported"
    AWAITING_CONTRACT = "awaiting-contract"
    MISSING = "missing"


@dataclass(frozen=True)
class RoleSpec:
    role: str
    status: RoleStatus
    command: str | None
    argv: tuple[str, ...] = ()
    feature: str = ""
    reason: str = ""


class CliContractError(Exception):
    """A role cannot be invoked now, with a status label and reason for the report."""

    def __init__(self, role: str, status: RoleStatus, feature: str, reason: str) -> None:
        self.role = role
        self.status = status
        self.feature = feature
        self.reason = reason
        label = "missing-feature" if status is RoleStatus.MISSING else "awaiting-contract"
        super().__init__(f"{label} [{role}]: {feature}: {reason}")


# ---------------------------------------------------------------------------
# The table. Placeholders are filled from host:port values, a generated password,
# and the look_name option. Everything else is a literal argument.
# ---------------------------------------------------------------------------
ROLES: dict[str, RoleSpec] = {
    spec.role: spec
    for spec in (
        RoleSpec(
            "udp-server",
            RoleStatus.SUPPORTED,
            "server",
            (
                "server", "--listen", "{listen}", "--upstream", "{upstream}",
                "--password", "{password}", "--pq", "require",
            ),
            feature="current direct UDP-forwarding server",
        ),
        RoleSpec(
            "udp-client",
            RoleStatus.SUPPORTED,
            "client",
            (
                "client", "--listen", "{listen}", "--server", "{server}",
                "--password", "{password}", "--pq", "require",
            ),
            feature="current direct UDP-forwarding client",
        ),
        RoleSpec(
            "client-obfs",
            RoleStatus.SUPPORTED,
            "client",
            (
                "client", "--listen", "{listen}", "--server", "{server}",
                "--password", "{password}", "--pq", "require", "--obfs",
            ),
            feature="current PSK-keyed obfuscation on the direct client",
        ),
        RoleSpec(
            "client-look",
            RoleStatus.AWAITING_CONTRACT,
            "client",
            (
                "client", "--listen", "{listen}", "--server", "{server}",
                "--password", "{password}", "--pq", "require",
                "--look", "quic", "--look-name", "{look_name}",
            ),
            feature="latest QUIC look wrapper initiated by our direct client",
            reason=(
                "the current direct `client` parser accepts no --look/--look-name or --transport "
                "option (look exists only on relay/socks5) and wraps fixed configured modes; "
                "awaiting the frozen latest wrapper CLI contract"
            ),
        ),
        RoleSpec(
            "streams-server",
            RoleStatus.AWAITING_CONTRACT,
            "relay",
            (
                "relay", "--listen", "{listen}", "--password", "{password}",
                "--carrier", "udp", "--pq", "require",
            ),
            feature="latest upstream streams server (CapStream/CapDatagram/Cap310/Cap312)",
            reason=(
                "the current `relay` command serves the pre-Cap312 upstream stream wire and "
                "advertises private capabilities; awaiting the latest stream core and frozen CLI contract"
            ),
        ),
        RoleSpec(
            "streams-client",
            RoleStatus.AWAITING_CONTRACT,
            "socks5",
            (
                "socks5", "--listen", "{listen}", "--server", "{server}",
                "--password", "{password}", "--protocol", "socks5", "--pq", "require",
            ),
            feature="latest upstream streams client behind our local SOCKS5 proxy",
            reason=(
                "the current `socks5` command defaults to a legacy session framing and speaks the pre-Cap312 "
                "upstream stream wire only when a profile selects it; awaiting the latest streams "
                "implementation and frozen CLI contract"
            ),
        ),
        RoleSpec(
            "vpn-client",
            RoleStatus.MISSING,
            None,
            (),
            feature="upstream-compatible raw-IP TUN client (tsubasa-tun -mode client equivalent)",
            reason=(
                "the current `tun` command targets a removed client-local termination path; "
                "no upstream raw-IP VPN mode is wired in the CLI"
            ),
        ),
        RoleSpec(
            "vpn-gateway",
            RoleStatus.MISSING,
            None,
            (),
            feature="upstream-compatible raw-IP VPN gateway/hub (multi-client, peers)",
            reason=(
                "the current `server` command only forwards decrypted datagrams to one UDP target; "
                "no raw-IP VPN gateway/hub or multi-client peer directory is wired in the CLI"
            ),
        ),
        RoleSpec(
            "faketcp-client",
            RoleStatus.AWAITING_CONTRACT,
            "client",
            (
                "client", "--listen", "{listen}", "--server", "{server}",
                "--password", "{password}", "--pq", "require", "--transport", "faketcp",
            ),
            feature="IPv4/IPv6 fake-TCP transport on our direct client",
            reason=(
                "the current direct `client` parser has no --transport/fake-TCP option and its "
                "runtime rejects non-IPv4 endpoints; awaiting the latest transport wiring and frozen CLI contract"
            ),
        ),
        RoleSpec(
            "faketcp-server",
            RoleStatus.AWAITING_CONTRACT,
            "server",
            (
                "server", "--listen", "{listen}", "--upstream", "{upstream}",
                "--password", "{password}", "--pq", "require", "--transport", "faketcp",
            ),
            feature="IPv4/IPv6 fake-TCP transport on our direct server",
            reason=(
                "the current direct `server` parser has no --transport/fake-TCP option and its "
                "runtime rejects non-IPv4 endpoints; awaiting the latest transport wiring and frozen CLI contract"
            ),
        ),
    )
}


def unavailable_reason(role: str, *, allow_provisional: bool = False) -> str | None:
    """None when the role may run now, otherwise an explicit status/reason line."""
    try:
        spec = ROLES[role]
    except KeyError as exc:
        raise CliContractError(role, RoleStatus.MISSING, "unknown CLI role", "not present in cli_contract.ROLES") from exc
    if spec.status is RoleStatus.SUPPORTED:
        return None
    if spec.status is RoleStatus.AWAITING_CONTRACT and allow_provisional:
        return None
    label = "missing-feature" if spec.status is RoleStatus.MISSING else "awaiting-contract"
    return f"{label} [{role}]: {spec.feature}: {spec.reason}"


def role_blockers(roles: tuple[str, ...] | list[str], *, allow_provisional: bool = False) -> list[str]:
    """Reasons (possibly empty) why the our-side roles of a scenario cannot run."""
    reasons: list[str] = []
    for role in roles:
        reason = unavailable_reason(role, allow_provisional=allow_provisional)
        if reason is not None:
            reasons.append(reason)
    return reasons


def required_options(role: str) -> list[str]:
    """Long options the role argv uses, in order, without duplicates."""
    spec = ROLES[role]
    options: list[str] = []
    for token in spec.argv:
        if token.startswith("--"):
            name = token.split("=", 1)[0]
            if name not in options:
                options.append(name)
    return options


def unlisted_options(role: str, help_text: str) -> list[str]:
    """Options of a role argv that the current `<command> --help` output does not list."""
    return [option for option in required_options(role) if option not in help_text]


def argv_for(role: str, *, allow_provisional: bool = False, **values: str) -> list[str]:
    """Render the argv for role; raise CliContractError if it may not run now."""
    spec = ROLES.get(role)
    if spec is None:
        raise CliContractError(role, RoleStatus.MISSING, "unknown CLI role", "not present in cli_contract.ROLES")
    reason = unavailable_reason(role, allow_provisional=allow_provisional)
    if reason is not None:
        raise CliContractError(role, spec.status, spec.feature, spec.reason)
    argv: list[str] = []
    for token in spec.argv:
        try:
            argv.append(token.format_map(values))
        except KeyError as exc:
            raise CliContractError(role, spec.status, spec.feature, f"missing placeholder value {exc}") from exc
    return argv


def table_rows() -> list[dict[str, str]]:
    """JSON-friendly role table for --list-roles."""
    return [
        {
            "role": spec.role,
            "status": spec.status.value,
            "command": spec.command or "",
            "argv": list(spec.argv),
            "feature": spec.feature,
            "reason": spec.reason,
        }
        for spec in ROLES.values()
    ]


__all__ = [
    "CliContractError",
    "ROLES",
    "RoleSpec",
    "RoleStatus",
    "argv_for",
    "required_options",
    "role_blockers",
    "table_rows",
    "unavailable_reason",
    "unlisted_options",
]
