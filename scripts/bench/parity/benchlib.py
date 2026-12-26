"""Pure model, scenario matrix and statistics for the Tsubasa parity benchmark.

No subprocesses or sockets here: everything in this module is deterministic and
covered by the stdlib unittest suite under ``tests/``.
"""

from __future__ import annotations

import json
import math
import re
import statistics
from dataclasses import asdict, dataclass, field
from typing import Any, Iterable, Sequence

SCHEMA_ADAPTER = "tsubasa-parity-adapter/1"
SCHEMA_RUN = "tsubasa-parity-run/1"
PINNED_UPSTREAM_COMMIT = "0fcb1e03fa8871aedeba6797a397129bd3f711ff"

VALID_CARRIERS = ("udp", "fake-tcp", "auto")
BASE_SETTINGS = ("base", "fec", "adaptive")


class AdapterError(ValueError):
    """Raised for an invalid adapter document or unrenderable placeholder."""


# ---------------------------------------------------------------------------
# Adapters
# ---------------------------------------------------------------------------


@dataclass
class Adapter:
    id: str
    description: str = ""
    mode: str = "direct"
    server_argv: list[str] = field(default_factory=list)
    client_argv: list[str] = field(default_factory=list)
    env: dict[str, str] = field(default_factory=dict)
    ready_regex_server: str = ""
    ready_regex_client: str = ""
    settings: dict[str, list[str]] = field(default_factory=dict)
    transport_args: dict[str, list[str]] = field(default_factory=dict)
    carriers: list[str] = field(default_factory=lambda: ["udp"])
    files: list[dict[str, str]] = field(default_factory=list)
    requires_root: bool = False
    notes: str = ""
    source: str = "builtin"

    def to_dict(self) -> dict:
        data = asdict(self)
        data["schema"] = SCHEMA_ADAPTER
        return data


_TOKEN_RE = re.compile(r"\{([a-z][a-z0-9_]*)\}")


def render_tokens(
    tokens: Sequence[str],
    context: dict[str, Any],
    *,
    setting_args: Sequence[str] = (),
    transport_args: Sequence[str] = (),
    adapter_id: str = "",
) -> list[str]:
    """Expand an argv template.

    ``{setting_args}`` and ``{transport_args}`` are whole-token expansions of
    argv lists.  Other ``{name}`` references are replaced inside a token by a
    context value.  Unknown names are an error rather than silently empty.
    """
    out: list[str] = []
    for token in tokens:
        if token == "{setting_args}":
            out.extend(str(x) for x in setting_args)
            continue
        if token == "{transport_args}":
            out.extend(str(x) for x in transport_args)
            continue

        def replace(match: re.Match[str]) -> str:
            key = match.group(1)
            if key not in context:
                raise AdapterError(
                    f"adapter {adapter_id or '?'}: no value for placeholder {{{key}}} in token {token!r}"
                )
            value = context[key]
            if value is None:
                raise AdapterError(
                    f"adapter {adapter_id or '?'}: placeholder {{{key}}} has no value in this mode"
                )
            return str(value)

        out.append(_TOKEN_RE.sub(replace, token))
    return out


def _string_list(value: Any, field_name: str, adapter_id: str) -> list[str]:
    if not isinstance(value, list) or any(not isinstance(v, str) for v in value):
        raise AdapterError(f"adapter {adapter_id}: {field_name} must be a list of strings")
    return list(value)


def adapter_from_dict(payload: dict, *, source: str = "<memory>") -> Adapter:
    if not isinstance(payload, dict):
        raise AdapterError(f"adapter from {source} must be a JSON object")
    schema = payload.get("schema")
    if schema != SCHEMA_ADAPTER:
        raise AdapterError(f"adapter from {source}: schema must be {SCHEMA_ADAPTER!r}, got {schema!r}")
    adapter_id = payload.get("id")
    if not isinstance(adapter_id, str) or not re.fullmatch(r"[A-Za-z0-9_.-]+", adapter_id):
        raise AdapterError(f"adapter from {source}: id must match [A-Za-z0-9_.-]+")
    mode = payload.get("mode", "direct")
    if mode not in ("direct", "tun"):
        raise AdapterError(f"adapter {adapter_id}: mode must be direct or tun")
    settings = payload.get("settings")
    if not isinstance(settings, dict) or not settings:
        raise AdapterError(f"adapter {adapter_id}: settings must be a non-empty object")
    parsed_settings: dict[str, list[str]] = {}
    for key, value in settings.items():
        if not isinstance(key, str) or not key:
            raise AdapterError(f"adapter {adapter_id}: setting names must be non-empty strings")
        parsed_settings[key] = _string_list(value, f"settings.{key}", adapter_id)
    carriers = payload.get("carriers", ["udp"])
    if not isinstance(carriers, list) or not carriers:
        raise AdapterError(f"adapter {adapter_id}: carriers must be a non-empty list")
    for carrier in carriers:
        if carrier not in VALID_CARRIERS:
            raise AdapterError(f"adapter {adapter_id}: unknown carrier {carrier!r}")
    transport_args = payload.get("transport_args", {})
    if not isinstance(transport_args, dict):
        raise AdapterError(f"adapter {adapter_id}: transport_args must be an object")
    parsed_transport: dict[str, list[str]] = {}
    for key, value in transport_args.items():
        parsed_transport[key] = _string_list(value, f"transport_args.{key}", adapter_id)
    for carrier in carriers:
        if carrier not in parsed_transport:
            raise AdapterError(
                f"adapter {adapter_id}: carrier {carrier!r} listed but transport_args has no entry for it"
            )
    server_argv = _string_list(payload.get("server_argv", []), "server_argv", adapter_id)
    client_argv = _string_list(payload.get("client_argv", []), "client_argv", adapter_id)
    if not server_argv or not client_argv:
        raise AdapterError(f"adapter {adapter_id}: server_argv and client_argv are required")
    for field_name, argv in (("server_argv", server_argv), ("client_argv", client_argv)):
        if "{setting_args}" not in argv:
            raise AdapterError(f"adapter {adapter_id}: {field_name} must contain the token {{setting_args}}")
        if "{transport_args}" not in argv:
            raise AdapterError(f"adapter {adapter_id}: {field_name} must contain the token {{transport_args}}")
    ready_server = payload.get("ready_regex_server", "")
    ready_client = payload.get("ready_regex_client", "")
    if not isinstance(ready_server, str) or not isinstance(ready_client, str):
        raise AdapterError(f"adapter {adapter_id}: ready regexes must be strings")
    for regex in (ready_server, ready_client):
        try:
            re.compile(regex)
        except re.error as exc:
            raise AdapterError(f"adapter {adapter_id}: invalid ready regex: {exc}") from exc
    env = payload.get("env", {})
    if not isinstance(env, dict) or any(not isinstance(k, str) or not isinstance(v, str) for k, v in env.items()):
        raise AdapterError(f"adapter {adapter_id}: env must be an object of string values")
    files = payload.get("files", [])
    if not isinstance(files, list):
        raise AdapterError(f"adapter {adapter_id}: files must be a list")
    parsed_files: list[dict[str, str]] = []
    for item in files:
        if not isinstance(item, dict) or not isinstance(item.get("path"), str) or not isinstance(item.get("content"), str):
            raise AdapterError(f"adapter {adapter_id}: each file needs string path and content")
        parsed_files.append({"path": item["path"], "content": item["content"]})
    return Adapter(
        id=adapter_id,
        description=str(payload.get("description", "")),
        mode=mode,
        server_argv=server_argv,
        client_argv=client_argv,
        env=dict(env),
        ready_regex_server=ready_server,
        ready_regex_client=ready_client,
        settings=parsed_settings,
        transport_args=parsed_transport,
        carriers=list(carriers),
        files=parsed_files,
        requires_root=bool(payload.get("requires_root", False)),
        notes=str(payload.get("notes", "")),
        source=source,
    )


def load_adapter_file(path: str) -> list[Adapter]:
    with open(path, "r", encoding="utf-8") as handle:
        payload = json.load(handle)
    if isinstance(payload, dict) and "adapters" in payload:
        items = payload["adapters"]
        if not isinstance(items, list):
            raise AdapterError(f"adapter file {path}: adapters must be a list")
    elif isinstance(payload, list):
        items = payload
    else:
        items = [payload]
    return [adapter_from_dict(item, source=path) for item in items]


def builtin_adapters() -> dict[str, Adapter]:
    upstream_settings = {
        "base": ["-fec=false", "-harq=false", "-reorder=false"],
        # Upstream has no separate adaptive switch: -fec sizes repairs from the
        # measured loss, so fec and adaptive use the same upstream argv.
        "fec": ["-fec=true", "-harq=true", "-fec-gen", "16", "-fec-min", "0", "-fec-target", "0.001", "-reorder=true"],
        "adaptive": ["-fec=true", "-harq=true", "-fec-gen", "16", "-fec-min", "0", "-fec-target", "0.001", "-reorder=true"],
    }
    upstream_transports = {
        "udp": ["-transport", "udp"],
        "fake-tcp": ["-transport", "faketcp"],
        "auto": ["-transport", "auto"],
    }
    # The server and client flag sets differ: -calibrate/-pmtu/-paths exist only
    # on the client, while -window exists on both (set to none = no shaping).
    server_common = ["-password", "{password}", "-window", "none", "-cc=false", "-obfs=false", "-look", ""]
    client_common = ["-password", "{password}", "-window", "none", "-calibrate=false", "-pmtu=false", "-cc=false", "-obfs=false", "-look", "", "-paths", "1"]
    our_settings = {
        "base": ["--basic"],
        "fec": ["--fec", "--harq", "--reorder", "--fec-gen", "16"],
        # Current CLI: without --basic, probing may enable FEC/HARQ; --reorder
        # keeps reorder buffering on like upstream's default.
        "adaptive": ["--reorder"],
    }
    adapters = [
        Adapter(
            id="upstream-direct",
            description="Pinned upstream tsubasa-server/tsubasa-client (UDP, faketcp, auto).",
            mode="direct",
            server_argv=["{upstream_server}", "-listen", "{server_wire_addr}", "-upstream", "{echo_addr}"] + server_common + ["{transport_args}", "{setting_args}"],
            client_argv=["{upstream_client}", "-listen", "{app_listen}", "-server", "{server_wire_addr}"] + client_common + ["{transport_args}", "{setting_args}"],
            ready_regex_server=r"\| window IPtot ",
            ready_regex_client=r"tsubasa-client: .*\| window ",
            settings=upstream_settings,
            transport_args=upstream_transports,
            carriers=["udp", "fake-tcp", "auto"],
            requires_root=False,  # runner adds a root requirement for fake-tcp/auto transports
            notes="base disables FEC/HARQ/reorder/calibration/window shaping to match our --basic; adapters apply transport_args before setting_args.",
        ),
        Adapter(
            id="upstream-tun",
            description="Pinned upstream tsubasa-tun client/server with kernel TUN (Linux only, root).",
            mode="tun",
            server_argv=["{upstream_tun}", "-mode", "server", "-listen", "{server_wire_addr}", "-tun", "{tun_server_name}", "-tun-addr", "{tun_server_addr}", "-tun-mtu", "1380", "-password", "{password}", "{transport_args}", "{setting_args}"],
            client_argv=["{upstream_tun}", "-mode", "client", "-server", "{server_wire_addr}", "-tun", "{tun_client_name}", "-tun-addr", "{tun_client_addr}", "-tun-mtu", "1380", "-password", "{password}", "{transport_args}", "{setting_args}"],
            ready_regex_server=r"tsubasa-tun (?:server \[|dual UDP\+faketcp server|dual server:)",
            ready_regex_client=r"tsubasa-tun client: .* <->",
            settings=dict(upstream_settings),
            transport_args=dict(upstream_transports),
            carriers=["udp", "fake-tcp", "auto"],
            requires_root=True,
            notes="Nested inside fresh netns; needs /dev/net/tun on the Linux host and CAP_NET_ADMIN.",
        ),
        Adapter(
            id="our-direct",
            description="Current Tsubasa-Sharp CLI direct server/client. Baseline at a95d58f: UDP carrier only; no --carrier/--transport flags on direct commands.",
            mode="direct",
            server_argv=["{dotnet}", "{cli_dll}", "server", "--listen", "{server_wire_addr}", "--upstream", "{echo_addr}", "--password", "{password}", "{transport_args}", "{setting_args}"],
            client_argv=["{dotnet}", "{cli_dll}", "client", "--listen", "{app_listen}", "--server", "{server_wire_addr}", "--password", "{password}", "{transport_args}", "{setting_args}"],
            env={"DOTNET_CLI_TELEMETRY_OPTOUT": "1", "DOTNET_NOLOGO": "1"},
            ready_regex_server=r"ready listen=",
            ready_regex_client=r"ready listen=",
            settings=our_settings,
            transport_args={"udp": []},
            carriers=["udp"],
            notes="Carriers fake-tcp/auto are declared unsupported for this adapter, so those scenarios are recorded as skipped rather than failed. --fec implies one FEC repair per generation; --harq and --reorder are explicit.",
        ),
    ]
    return {adapter.id: adapter for adapter in adapters}


def select_adapters(
    ids: Iterable[str] | None,
    files: Iterable[str] = (),
    *,
    use_builtins: bool = True,
) -> list[Adapter]:
    """Build the adapter list: built-ins first, then files override/add by id."""
    registry: dict[str, Adapter] = builtin_adapters() if use_builtins else {}
    for path in files:
        for adapter in load_adapter_file(path):
            adapter.source = path
            registry[adapter.id] = adapter
    if ids is None:
        wanted = ["upstream-direct", "our-direct"]
    else:
        wanted = [item.strip() for item in ids if item.strip()]
    result: list[Adapter] = []
    for adapter_id in wanted:
        if adapter_id not in registry:
            raise AdapterError(
                f"unknown adapter {adapter_id!r}; available: {', '.join(sorted(registry))} (or pass --adapter-file)"
            )
        result.append(registry[adapter_id])
    return result


# ---------------------------------------------------------------------------
# Scenarios
# ---------------------------------------------------------------------------


@dataclass(frozen=True)
class Scenario:
    id: str
    suite: str
    setting: str
    title: str = ""
    transport: str = "udp"
    delay_ms: float = 0.0
    jitter_ms: float = 0.0
    loss_pct: float = 0.0
    reorder_pct: float = 0.0
    reorder_corr_pct: float = 50.0
    rate_mbit: int = 0
    limit: int = 20000
    pps: int = 0
    window: int = 1024
    payload_bytes: int = 1200
    duration_s: float = 6.0
    warmup_s: float = 1.5
    drain_s: float = 1.2
    interval_ms: float = 500.0
    timeline: bool = False
    fault: dict | None = None

    def to_dict(self) -> dict:
        return asdict(self)

    def uses_netem(self) -> bool:
        return self.suite == "netem" and (
            self.delay_ms > 0 or self.jitter_ms > 0 or self.loss_pct > 0 or self.reorder_pct > 0 or self.rate_mbit > 0
        )


def netem_spec(scenario: Scenario, *, loss_override: float | None = None) -> list[str] | None:
    """Return `tc qdisc ... netem` arguments for a scenario, or None for no qdisc.

    ``loss_override`` is used by the blackout fault (100) and by restore
    (``scenario.loss_pct``).  During a full blackout reorder is dropped so the
    qdisc stays a simple loss-100 tail drop.
    """
    if scenario.suite != "netem":
        return None
    loss = scenario.loss_pct if loss_override is None else loss_override
    reorder = scenario.reorder_pct if loss_override is None else 0.0
    if not (scenario.delay_ms > 0 or scenario.jitter_ms > 0 or loss > 0 or reorder > 0 or scenario.rate_mbit > 0):
        return None
    args: list[str] = []
    if scenario.delay_ms > 0 or scenario.jitter_ms > 0:
        args += ["delay", _fmt_ms(scenario.delay_ms)]
        if scenario.jitter_ms > 0:
            args.append(_fmt_ms(scenario.jitter_ms))
    if loss > 0:
        args += ["loss", f"{_fmt_num(loss)}%"]
    if reorder > 0:
        args += ["reorder", f"{_fmt_num(reorder)}%", f"{_fmt_num(scenario.reorder_corr_pct)}%"]
    if scenario.rate_mbit > 0:
        args += ["rate", f"{scenario.rate_mbit}mbit"]
    if scenario.limit > 0:
        args += ["limit", str(scenario.limit)]
    return args


def _fmt_num(value: float) -> str:
    return str(int(value)) if float(value).is_integer() else f"{value:g}"


def _fmt_ms(value: float) -> str:
    return f"{_fmt_num(value)}ms"


def scenario_netem_text(scenario: Scenario) -> str:
    if scenario.suite == "loopback":
        return "host loopback, no qdisc"
    if not scenario.uses_netem():
        return "netns, no qdisc"
    bits: list[str] = []
    if scenario.delay_ms > 0 or scenario.jitter_ms > 0:
        text = f"delay {_fmt_num(scenario.delay_ms)}ms"
        if scenario.jitter_ms > 0:
            text += f" ±{_fmt_num(scenario.jitter_ms)}ms"
        bits.append(text)
    if scenario.loss_pct > 0:
        bits.append(f"loss {_fmt_num(scenario.loss_pct)}%")
    if scenario.reorder_pct > 0:
        bits.append(f"reorder {_fmt_num(scenario.reorder_pct)}%/{_fmt_num(scenario.reorder_corr_pct)}%")
    if scenario.rate_mbit > 0:
        bits.append(f"rate {scenario.rate_mbit} Mbit")
    if scenario.fault:
        if scenario.fault.get("kind") == "blackout":
            bits.append(f"blackout {scenario.fault.get('duration_s', 1.0)}s at t={scenario.fault.get('at_s', 0)}s")
        elif scenario.fault.get("kind") == "udp_block":
            bits.append(f"UDP block at t={scenario.fault.get('at_s', 0)}s")
    return ", ".join(bits)


def make_scenarios(suite: str) -> list[Scenario]:
    if suite not in ("loopback", "netem"):
        raise ValueError(f"unknown suite {suite!r}")
    scenarios: list[Scenario] = []
    if suite == "loopback":
        for setting in BASE_SETTINGS:
            scenarios.append(Scenario(
                id=f"loopback-throughput-{setting}", suite="loopback", setting=setting,
                title="No-impairment host-loopback windowed throughput/CPU; delivery_ratio reported",
                pps=0, window=128, duration_s=8.0, warmup_s=1.5, drain_s=1.2,
            ))
        return scenarios

    for setting in BASE_SETTINGS:
        scenarios.append(Scenario(
            id=f"throughput-clean-{setting}", suite="netem", setting=setting,
            title="No-impairment netns path (no qdisc): windowed throughput/CPU; delivery_ratio reported",
            pps=0, window=256, duration_s=8.0, warmup_s=1.5, drain_s=1.2,
        ))
    for loss in (0, 1, 5, 10, 20):
        for setting in ("fec", "adaptive"):
            scenarios.append(Scenario(
                id=f"loss-{loss:02d}-{setting}", suite="netem", setting=setting,
                title=f"Uniform {loss}% loss, 60 ms RTT, 100 Mbit",
                delay_ms=60, loss_pct=loss, rate_mbit=100, pps=1000, duration_s=8.0,
                warmup_s=1.5, drain_s=1.2,
            ))
    scenarios.append(Scenario(
        id="reorder-25-fec", suite="netem", setting="fec",
        title="25% reorder (50% correlation), 20 ms delay, 5 ms jitter",
        delay_ms=20, jitter_ms=5, reorder_pct=25, rate_mbit=100, pps=1000, duration_s=6.0,
    ))
    for rtt in (20, 100, 200):
        scenarios.append(Scenario(
            id=f"rtt-{rtt}-fec", suite="netem", setting="fec",
            title=f"{rtt} ms RTT ({rtt // 2} ms delay each way), no loss, 100 Mbit",
            delay_ms=rtt / 2, rate_mbit=100, pps=1000, duration_s=6.0,
        ))
    scenarios.append(Scenario(
        id="jitter-20-fec", suite="netem", setting="fec",
        title="60 ms delay ±20 ms jitter, no loss, 100 Mbit",
        delay_ms=60, jitter_ms=20, rate_mbit=100, pps=1000, duration_s=6.0,
    ))
    scenarios.append(Scenario(
        id="jitter-40-fec", suite="netem", setting="fec",
        title="80 ms delay ±40 ms jitter, no loss, 100 Mbit",
        delay_ms=80, jitter_ms=40, rate_mbit=100, pps=1000, duration_s=6.0,
    ))
    recovery_common = dict(
        delay_ms=20, rate_mbit=100, pps=500, warmup_s=1.5, drain_s=2.0, timeline=True,
    )
    scenarios.append(Scenario(
        id="recovery-blackout-1s-fec", suite="netem", setting="fec",
        title="1.0 s full blackout at t=3.5 s (40 ms RTT)", duration_s=12.0,
        fault={"kind": "blackout", "at_s": 3.5, "duration_s": 1.0}, **recovery_common,
    ))
    scenarios.append(Scenario(
        id="recovery-blackout-1s-adaptive", suite="netem", setting="adaptive",
        title="1.0 s full blackout at t=3.5 s, adaptive profile (40 ms RTT)", duration_s=12.0,
        fault={"kind": "blackout", "at_s": 3.5, "duration_s": 1.0}, **recovery_common,
    ))
    scenarios.append(Scenario(
        id="recovery-blackout-3s-fec", suite="netem", setting="fec",
        title="3.0 s full blackout at t=3.5 s (40 ms RTT)", duration_s=14.0,
        fault={"kind": "blackout", "at_s": 3.5, "duration_s": 3.0}, **recovery_common,
    ))
    scenarios.append(Scenario(
        id="carrier-udp-block-auto", suite="netem", setting="adaptive", transport="auto",
        title="UDP forwarding blocked at t=6 s; auto carrier must deliver through fake-TCP",
        delay_ms=20, rate_mbit=100, pps=400, duration_s=26.0, warmup_s=1.5, drain_s=2.0,
        timeline=True, fault={"kind": "udp_block", "at_s": 6.0},
    ))
    return scenarios


# ---------------------------------------------------------------------------
# Statistics
# ---------------------------------------------------------------------------


METRIC_DIRECTIONS: dict[str, str] = {
    "offered_mbps": "neutral",
    "delivered_mbps": "higher_is_better",
    "delivery_ratio": "higher_is_better",
    "sent": "neutral",
    "echoes_unique": "neutral",
    "duplicates": "lower_is_better",
    "rtt_p50_ms": "lower_is_better",
    "rtt_p95_ms": "lower_is_better",
    "rtt_p99_ms": "lower_is_better",
    "rtt_max_ms": "lower_is_better",
    "tunnel_cpu_seconds": "neutral",
    "tunnel_cpu_pct": "lower_is_better",
    "cpu_us_per_mib_delivered": "lower_is_better",
    "loadgen_cpu_pct": "neutral",
    "echo_cpu_pct": "neutral",
    "recovery_ms": "lower_is_better",
    "post_fault_delivery_ratio": "higher_is_better",
    "echoes_after_fault": "higher_is_better",
    "outage_echoes": "neutral",
    "tcp_forwarded_packets": "higher_is_better",
    "tcp_forwarded_bytes": "higher_is_better",
    "udp_dropped_packets_after_fault": "neutral",
    "fault_duration_ms": "neutral",
}


def direction_for(metric: str) -> str:
    return METRIC_DIRECTIONS.get(metric, "neutral")


def describe(values: Sequence[float]) -> dict:
    vals = sorted(float(v) for v in values if v is not None and math.isfinite(float(v)))
    if not vals:
        return {"n": 0, "median": None, "mean": None, "min": None, "max": None}
    return {
        "n": len(vals),
        "median": statistics.median(vals),
        "mean": statistics.fmean(vals),
        "min": vals[0],
        "max": vals[-1],
    }


def _is_number(value: Any) -> bool:
    return isinstance(value, (int, float)) and not isinstance(value, bool) and math.isfinite(float(value))


def aggregate_results(results: Sequence[dict]) -> list[dict]:
    """Group ok results by (scenario, adapter) and aggregate each metric over rounds."""
    groups: dict[tuple[str, str], dict] = {}
    for result in results:
        key = (str(result.get("scenario_id")), str(result.get("adapter")))
        group = groups.setdefault(key, {
            "scenario_id": key[0], "adapter": key[1], "mode": result.get("mode"),
            "setting": result.get("setting"), "transport": result.get("transport"),
            "rounds_total": 0, "rounds_ok": 0, "_values": {},
        })
        group["rounds_total"] += 1
        if result.get("status") != "ok":
            continue
        group["rounds_ok"] += 1
        for metric, value in (result.get("metrics") or {}).items():
            if _is_number(value):
                group["_values"].setdefault(metric, []).append(float(value))
    out: list[dict] = []
    for key in sorted(groups):
        group = groups[key]
        values = group.pop("_values")
        group["metrics"] = {name: describe(vals) for name, vals in sorted(values.items())}
        out.append(group)
    return out


def compare_metric(baseline: dict | None, candidate: dict | None, direction: str) -> dict | None:
    if baseline is None or candidate is None:
        return None
    if not baseline.get("n") or not candidate.get("n"):
        return None
    b_med = float(baseline["median"])
    c_med = float(candidate["median"])
    delta = c_med - b_med
    pct = (delta / b_med * 100.0) if b_med != 0 else None
    range_position = "not_scored"
    signal = "not_scored"
    if direction != "neutral":
        if float(candidate["min"]) > float(baseline["max"]):
            range_position = "above_baseline_range"
        elif float(candidate["max"]) < float(baseline["min"]):
            range_position = "below_baseline_range"
        else:
            range_position = "overlapping_ranges"
        if range_position == "overlapping_ranges":
            signal = "within_variance"
        elif (range_position == "above_baseline_range") == (direction == "higher_is_better"):
            signal = "improvement_signal"
        else:
            signal = "regression_signal"
    return {
        "direction": direction,
        "baseline": baseline,
        "candidate": candidate,
        "delta_median": delta,
        "pct_change_median": pct,
        "range_position": range_position,
        "signal": signal,
        "single_round_caveat": baseline.get("n", 0) < 2 or candidate.get("n", 0) < 2,
    }


def compare_aggregates(
    baseline_aggregates: Sequence[dict],
    candidate_aggregates: Sequence[dict],
    pairs: Sequence[tuple[str, str]],
    *,
    scenario_ids: Iterable[str] | None = None,
) -> list[dict]:
    """Compare metrics between adapter pairs, scenario by scenario.

    The only signal rule is non-overlap of the observed per-round ranges, so a
    single noisy round never becomes a hard pass/fail gate.  These signals are
    descriptive, not a hypothesis test.
    """
    base_index = {(g["scenario_id"], g["adapter"]): g for g in baseline_aggregates}
    cand_index = {(g["scenario_id"], g["adapter"]): g for g in candidate_aggregates}
    wanted = set(scenario_ids) if scenario_ids is not None else None
    comparisons: list[dict] = []
    for baseline_adapter, candidate_adapter in pairs:
        scenario_ids_set = sorted({sid for sid, aid in base_index if aid == baseline_adapter} & {sid for sid, aid in cand_index if aid == candidate_adapter})
        for scenario_id in scenario_ids_set:
            if wanted is not None and scenario_id not in wanted:
                continue
            b_group = base_index[(scenario_id, baseline_adapter)]
            c_group = cand_index[(scenario_id, candidate_adapter)]
            metrics: dict[str, dict] = {}
            names = sorted(set(b_group["metrics"]) | set(c_group["metrics"]))
            for name in names:
                entry = compare_metric(b_group["metrics"].get(name), c_group["metrics"].get(name), direction_for(name))
                if entry is not None:
                    metrics[name] = entry
            signals: dict[str, list[str]] = {"improvement_signal": [], "regression_signal": [], "within_variance": [], "not_scored": []}
            for name, entry in metrics.items():
                signals[entry["signal"]].append(name)
            comparisons.append({
                "scenario_id": scenario_id,
                "setting": b_group.get("setting"),
                "transport": b_group.get("transport"),
                "mode": b_group.get("mode"),
                "baseline_adapter": baseline_adapter,
                "candidate_adapter": candidate_adapter,
                "metrics": metrics,
                "signals": signals,
            })
    return comparisons


def auto_comparison_pairs(adapters: Sequence[Adapter]) -> list[tuple[str, str]]:
    """Pair every non-upstream adapter with an upstream adapter of the same mode."""
    pairs: list[tuple[str, str]] = []
    for candidate in adapters:
        if candidate.id.startswith("upstream"):
            continue
        baselines = [a for a in adapters if a.id.startswith("upstream") and a.mode == candidate.mode and a.id != candidate.id]
        for baseline in baselines:
            if baseline.id == candidate.id:
                continue
            pairs.append((baseline.id, candidate.id))
    return pairs


def parse_pairs(value: str | None) -> list[tuple[str, str]]:
    pairs: list[tuple[str, str]] = []
    if not value:
        return pairs
    for item in value.split(","):
        item = item.strip()
        if not item:
            continue
        if ":" not in item:
            raise ValueError(f"pair {item!r} must be BASELINE_ADAPTER:CANDIDATE_ADAPTER")
        left, right = item.split(":", 1)
        pairs.append((left.strip(), right.strip()))
    return pairs


def flatten_workload_metrics(report: dict) -> dict[str, float | int | None]:
    """Fixed metric set extracted from workload.py report (shared by runner and tests)."""
    rtt = report.get("rtt_ms") or {}
    return {
        "offered_mbps": report.get("offered_mbps"),
        "delivered_mbps": report.get("delivered_mbps"),
        "delivery_ratio": report.get("delivery_ratio"),
        "sent": report.get("sent"),
        "echoes_unique": report.get("echoes_unique"),
        "duplicates": report.get("duplicates"),
        "rtt_p50_ms": rtt.get("p50"),
        "rtt_p95_ms": rtt.get("p95"),
        "rtt_p99_ms": rtt.get("p99"),
        "rtt_max_ms": rtt.get("max"),
    }


# ---------------------------------------------------------------------------
# Markdown report
# ---------------------------------------------------------------------------


def _num(value: Any, digits: int = 2) -> str:
    if value is None:
        return "—"
    try:
        return f"{float(value):.{digits}f}"
    except (TypeError, ValueError):
        return str(value)


def _stat(stat: dict | None, digits: int = 2, scale: float = 1.0, suffix: str = "") -> str:
    if not stat or not stat.get("n"):
        return "—"
    return (
        f"{_num(stat['median'] * scale, digits)}{suffix} "
        f"[{_num(stat['min'] * scale, digits)}, {_num(stat['max'] * scale, digits)}]"
    )


def render_markdown(summary: dict) -> str:
    env = summary.get("environment") or {}
    options = summary.get("options") or {}
    aggregates = summary.get("aggregates") or []
    results = summary.get("results") or []
    comparisons = summary.get("comparisons") or []
    scenarios = {s["id"]: s for s in summary.get("scenario_matrix") or []}
    adapters = summary.get("adapters") or []
    lines: list[str] = []
    lines.append("# Tsubasa parity benchmark report")
    lines.append("")
    lines.append(f"Generated: {summary.get('generated_at', '?')}")
    lines.append("")
    lines.append(f"- Suite: `{summary.get('suite', '?')}`; rounds requested: {options.get('rounds', '?')}; scenario count: {len(scenarios)}")
    lines.append(f"- Host: {env.get('platform', env.get('system', '?'))} / {env.get('machine', '?')}; kernel: {env.get('release', '?')}; CPU count: {env.get('cpu_count', '?')}")
    if env.get("cpu_model"):
        lines.append(f"- CPU model: {env.get('cpu_model')}")
    if env.get("hostname"):
        lines.append(f"- Hostname: {env.get('hostname')}")
    if summary.get("suite") == "netem" or any(r.get("mode") == "netem" for r in results):
        lines.append(f"- netem available: {env.get('netem_available')}; running as root: {env.get('is_root')}")
    lines.append("- Adapters: " + ", ".join(f"`{a.get('id')}` ({a.get('mode')}, carriers: {','.join(a.get('carriers') or [])})" for a in adapters))
    lines.append("")
    lines.append("## Scenario matrix")
    lines.append("")
    lines.append("| Scenario | Setting | Transport | Impairment / fault |")
    lines.append("|---|---|---|---|")
    for scenario in scenarios.values():
        lines.append(f"| {scenario.get('id')} | {scenario.get('setting')} | {scenario.get('transport')} | {scenario.get('netem_text', '')} |")
    lines.append("")
    status_counts: dict[str, int] = {}
    for result in results:
        status_counts[result.get("status", "?")] = status_counts.get(result.get("status", "?"), 0) + 1
    lines.append("Run results: " + ", ".join(f"{k}={v}" for k, v in sorted(status_counts.items())) if status_counts else "Run results: none")
    skipped = [r for r in results if r.get("status") != "ok"]
    if skipped:
        lines.append("")
        lines.append("Skipped/failed cases:")
        for result in skipped:
            lines.append(f"- `{result.get('scenario_id')}` × `{result.get('adapter')}` round {result.get('round')}: {result.get('status')} — {result.get('skip_reason') or result.get('skip_reason') or '?' }")
    lines.append("")
    lines.append("## Delivery, throughput and latency")
    lines.append("")
    lines.append("Cells: median [min, max] across completed rounds. Delivered Mbps counts unique measurement payload bytes echoed. RTT is the application round trip through the tunnel.")
    lines.append("")
    lines.append("| Scenario | Setting | Adapter | n | Delivered Mbps | Delivery % | RTT p50 ms | RTT p95 ms | RTT p99 ms |")
    lines.append("|---|---|---|---:|---:|---:|---:|---:|---:|")
    for group in aggregates:
        m = group.get("metrics") or {}
        lines.append("| {sid} | {setting} | {adapter} | {n} | {mbps} | {deliv} | {p50} | {p95} | {p99} |".format(
            sid=group["scenario_id"], setting=group.get("setting"), adapter=group["adapter"], n=group.get("rounds_ok", 0),
            mbps=_stat(m.get("delivered_mbps"), 2),
            deliv=_stat(m.get("delivery_ratio"), 2, 100.0),
            p50=_stat(m.get("rtt_p50_ms"), 2), p95=_stat(m.get("rtt_p95_ms"), 2), p99=_stat(m.get("rtt_p99_ms"), 2),
        ))
    lines.append("")
    lines.append("## Tunnel CPU efficiency and fault recovery")
    lines.append("")
    lines.append("Tunnel CPU is server+client process-tree CPU time sampled between the workload measurement_begin/measurement_end markers. Percent is that CPU time divided by measurement wall time (1.00 = one full core consumed). µs/MiB is tunnel CPU seconds per delivered MiB (server+client combined).")
    lines.append("")
    lines.append("| Scenario | Adapter | n | Tunnel CPU s | Tunnel CPU % | CPU µs/MiB delivered | Recovery ms | Post-fault delivery % |")
    lines.append("|---|---|---:|---:|---:|---:|---:|---:|")
    for group in aggregates:
        m = group.get("metrics") or {}
        if not any(k in m for k in ("tunnel_cpu_seconds", "recovery_ms", "post_fault_delivery_ratio")):
            continue
        lines.append("| {sid} | {adapter} | {n} | {cpu} | {cpup} | {eff} | {rec} | {pfd} |".format(
            sid=group["scenario_id"], adapter=group["adapter"], n=group.get("rounds_ok", 0),
            cpu=_stat(m.get("tunnel_cpu_seconds"), 3),
            cpup=_stat(m.get("tunnel_cpu_pct"), 1),
            eff=_stat(m.get("cpu_us_per_mib_delivered"), 1),
            rec=_stat(m.get("recovery_ms"), 1),
            pfd=_stat(m.get("post_fault_delivery_ratio"), 2, 100.0),
        ))
    lines.append("")
    lines.append("## Noise-aware signals versus baseline")
    lines.append("")
    lines.append("The only signal rule is whether candidate round ranges and baseline round ranges overlap. It is descriptive and variance-sensitive, not a significance test or a gate. Fewer than 2 rounds per side is flagged in machine-readable output; treat those rows as smoke evidence only.")
    lines.append("")
    lines.append("| Scenario | Candidate vs baseline | Metric | Baseline median [range] | Candidate median [range] | Position / signal |")
    lines.append("|---|---|---|---|---|---|")
    for comparison in comparisons:
        for metric, entry in (comparison.get("metrics") or {}).items():
            if entry.get("direction") == "neutral":
                continue
            lines.append("| {sid} | {cand} vs {base} | {metric} | {b} | {c} | {pos} / {signal} |".format(
                sid=comparison["scenario_id"], cand=comparison["candidate_adapter"], base=comparison["baseline_adapter"], metric=metric,
                b=_stat(entry.get("baseline")), c=_stat(entry.get("candidate")),
                pos=entry.get("range_position"), signal=entry.get("signal"),
            ))
    if not comparisons:
        lines.append("| — | — | — | — | — | no baseline/candidate pair available |")
    lines.append("")
    lines.append("## Notes")
    lines.append("")
    lines.append("- `loopback` is a host-loopback, no-impairment path (no qdisc) throughput/CPU baseline only. Delivery at saturation is reported, not assumed. It says nothing about cross-network weak-network parity.")
    lines.append("- `netem` uses fresh Linux network namespaces with veth links and a router namespace; qdiscs are applied to both router egress interfaces.")
    lines.append("- Skipped cases are capability gaps or unmet host requirements, never scored as zero.")
    lines.append("")
    return "\n".join(lines)
