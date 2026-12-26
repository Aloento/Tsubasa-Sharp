"""Process orchestration for the Tsubasa parity benchmark.

Two suites:
  loopback : no-impairment host loopback throughput/CPU only (Windows or Linux); delivery is reported, not assumed
  netem    : Linux network namespaces + veth + tc netem (requires root)

Each case launches echo -> server -> client -> load, samples server/client CPU
between the workload's measurement_begin/measurement_end markers, injects
blackout or UDP-block faults through linux_env, then writes machine-readable
results.  No product code is imported or modified.
"""

from __future__ import annotations

import dataclasses
import json
import math
import os
import platform
import re
import shlex
import shutil
import signal
import socket
import subprocess
import sys
import time
import traceback
from dataclasses import dataclass, field
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Sequence

import benchlib
import linux_env
from benchlib import (
    PINNED_UPSTREAM_COMMIT,
    SCHEMA_RUN,
    Adapter,
    AdapterError,
    Scenario,
    aggregate_results,
    auto_comparison_pairs,
    compare_aggregates,
    flatten_workload_metrics,
    make_scenarios,
    netem_spec,
    render_tokens,
    scenario_netem_text,
)

WORKLOAD_PY = Path(__file__).resolve().with_name("workload.py")


class RunnerError(RuntimeError):
    pass


class CaseError(RuntimeError):
    pass


@dataclass
class RunConfig:
    suite: str
    out_dir: Path
    adapters: list[Adapter]
    scenarios: list[Scenario]
    rounds: int = 2
    cli_dll: str | None = None
    dotnet: str | None = None
    upstream_bin: str | None = None
    upstream_src: str | None = None
    upstream_commit: str | None = None
    allow_other_upstream: bool = False
    duration: float | None = None
    warmup: float | None = None
    drain: float | None = None
    fail_fast: bool = False
    pairs: list[tuple[str, str]] | None = None


def now_iso() -> str:
    return datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


def _is_number(value: Any) -> bool:
    return isinstance(value, (int, float)) and not isinstance(value, bool) and math.isfinite(float(value))


def sanitize_json(value: Any) -> Any:
    """Convert non-finite floats to None recursively."""
    if isinstance(value, float):
        return value if math.isfinite(value) else None
    if isinstance(value, dict):
        return {str(k): sanitize_json(v) for k, v in value.items()}
    if isinstance(value, (list, tuple)):
        return [sanitize_json(v) for v in value]
    if isinstance(value, Path):
        return str(value)
    return value


def write_json(path: Path, data: Any) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp = path.with_name(path.name + ".tmp")
    with open(tmp, "w", encoding="utf-8", newline="\n") as handle:
        json.dump(sanitize_json(data), handle, indent=2, sort_keys=True, allow_nan=False)
        handle.write("\n")
    os.replace(tmp, path)


def read_log(path: Path) -> str:
    try:
        return path.read_bytes().decode("utf-8", "replace")
    except OSError:
        return ""


def tail(text: str, lines: int = 12, chars: int = 2400) -> str:
    snippet = "\n".join(text.splitlines()[-lines:])
    if len(snippet) > chars:
        snippet = snippet[-chars:]
    return snippet


# ---------------------------------------------------------------------------
# CPU accounting
# ---------------------------------------------------------------------------


def _linux_process_tree_cpu_seconds(pid: int) -> float | None:
    try:
        hz = os.sysconf("SC_CLK_TCK")
    except (ValueError, OSError):
        hz = 100
    stats: dict[int, tuple[int, int]] = {}
    for entry in os.listdir("/proc"):
        if not entry.isdigit():
            continue
        try:
            data = Path(f"/proc/{entry}/stat").read_text(encoding="utf-8", errors="replace")
            end = data.rfind(")")
            rest = data[end + 1:].split()
            if len(rest) < 13:
                continue
            ppid = int(rest[1])
            ticks = int(rest[11]) + int(rest[12])
            stats[int(entry)] = (ppid, ticks)
        except (OSError, ValueError):
            continue
    if pid not in stats:
        return None
    children: dict[int, list[int]] = {}
    for child, (ppid, _ticks) in stats.items():
        children.setdefault(ppid, []).append(child)
    total_ticks = 0
    stack = [pid]
    seen: set[int] = set()
    while stack:
        current = stack.pop()
        if current in seen:
            continue
        seen.add(current)
        _ppid, ticks = stats[current]
        total_ticks += ticks
        stack.extend(children.get(current, []))
    return total_ticks / float(hz)


def _windows_process_cpu_seconds(pid: int) -> float | None:
    try:
        import ctypes
        from ctypes import wintypes
    except Exception:
        return None

    class FILETIME(ctypes.Structure):
        _fields_ = [("dwLowDateTime", wintypes.DWORD), ("dwHighDateTime", wintypes.DWORD)]

    kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel32.OpenProcess.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.DWORD]
    kernel32.OpenProcess.restype = wintypes.HANDLE
    kernel32.GetProcessTimes.argtypes = [wintypes.HANDLE, ctypes.POINTER(FILETIME), ctypes.POINTER(FILETIME), ctypes.POINTER(FILETIME), ctypes.POINTER(FILETIME)]
    kernel32.GetProcessTimes.restype = wintypes.BOOL
    kernel32.CloseHandle.argtypes = [wintypes.HANDLE]
    kernel32.CloseHandle.restype = wintypes.BOOL
    PROCESS_QUERY_LIMITED_INFORMATION = 0x1000
    handle = kernel32.OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, False, int(pid))
    if not handle:
        return None
    try:
        creation = FILETIME()
        exit_time = FILETIME()
        kernel_time = FILETIME()
        user_time = FILETIME()
        if not kernel32.GetProcessTimes(handle, ctypes.byref(creation), ctypes.byref(exit_time), ctypes.byref(kernel_time), ctypes.byref(user_time)):
            return None
        def to_int(ft: "FILETIME") -> int:
            return (int(ft.dwHighDateTime) << 32) | int(ft.dwLowDateTime)
        return (to_int(kernel_time) + to_int(user_time)) * 1e-7
    finally:
        kernel32.CloseHandle(handle)


def process_tree_cpu_seconds(pid: int) -> float | None:
    """CPU (user+kernel) seconds for pid: process tree on Linux, root on Windows."""
    if sys.platform.startswith("linux"):
        return _linux_process_tree_cpu_seconds(pid)
    if os.name == "nt":
        return _windows_process_cpu_seconds(pid)
    return None


def sample_cpu(pids: dict[str, int]) -> dict[str, float | None]:
    return {name: process_tree_cpu_seconds(pid) for name, pid in pids.items()}


# ---------------------------------------------------------------------------
# Environment
# ---------------------------------------------------------------------------


def _cpu_model() -> str | None:
    if sys.platform.startswith("linux"):
        try:
            for line in Path("/proc/cpuinfo").read_text(encoding="utf-8", errors="replace").splitlines():
                if line.lower().startswith("model name") and ":" in line:
                    return line.split(":", 1)[1].strip()
        except OSError:
            pass
    return os.environ.get("PROCESSOR_IDENTIFIER") or platform.processor() or None


def collect_environment(suite: str) -> dict:
    env: dict[str, Any] = {
        "system": platform.system(),
        "platform": f"{platform.system()} {platform.release()} {platform.machine()}",
        "release": platform.release(),
        "version": platform.version(),
        "machine": platform.machine(),
        "hostname": platform.node(),
        "cpu_count": os.cpu_count(),
        "cpu_model": _cpu_model(),
        "python": sys.version.split()[0],
        "is_root": bool(hasattr(os, "geteuid") and os.geteuid() == 0),
        "tun_device": os.path.exists("/dev/net/tun"),
        "netem_available": None,
    }
    if suite == "netem":
        info = linux_env.linux_preflight(probe_netns=True)
        env["linux_netem"] = info
        env["netem_available"] = info.get("netem_available")
        env["is_root"] = info.get("is_root", env["is_root"])
    return env


def require_netem_host() -> dict:
    info = linux_env.linux_preflight(probe_netns=True)
    if not info.get("netem_available"):
        reasons = "; ".join(info.get("reasons") or ["unknown reason"])
        raise RunnerError(
            "the netem suite needs Linux, root (passwordless sudo is fine) and ip/tc/iptables with "
            f"network namespace + netem support; preflight failed: {reasons}. "
            "On Windows/macOS use --suite loopback for no-impairment host throughput/CPU only, or run the manual GitHub workflow."
        )
    return info


def probe_upstream(cfg: RunConfig) -> dict:
    info: dict[str, Any] = {
        "pinned_commit": PINNED_UPSTREAM_COMMIT,
        "commit": None,
        "source": "unknown",
        "matches_pin": None,
        "dirty": None,
        "source_dir": cfg.upstream_src,
    }
    if cfg.upstream_src:
        src = Path(cfg.upstream_src)
        if not src.exists():
            raise RunnerError(f"--upstream-src does not exist: {src}")
        proc = subprocess.run(["git", "-C", str(src), "rev-parse", "HEAD"], capture_output=True, text=True, timeout=20)
        if proc.returncode != 0:
            raise RunnerError(f"cannot read upstream commit from {src}: {proc.stderr.strip()}")
        commit = proc.stdout.strip()
        status = subprocess.run(["git", "-C", str(src), "status", "--porcelain"], capture_output=True, text=True, timeout=20)
        info.update({"commit": commit, "source": "git-checkout", "matches_pin": commit == PINNED_UPSTREAM_COMMIT, "dirty": bool(status.stdout.strip())})
    elif cfg.upstream_commit:
        commit = cfg.upstream_commit.strip()
        info.update({"commit": commit, "source": "declared", "matches_pin": commit == PINNED_UPSTREAM_COMMIT})
    if info["matches_pin"] is False and not cfg.allow_other_upstream:
        raise RunnerError(
            f"upstream commit {info['commit']} differs from the pinned {PINNED_UPSTREAM_COMMIT}; pass --allow-other-upstream for an intentional experiment"
        )
    return info


# ---------------------------------------------------------------------------
# Child processes
# ---------------------------------------------------------------------------


class RunningProc:
    def __init__(self, name: str, argv: Sequence[str], log_path: Path, *, cwd: Path, env: dict[str, str], ns: str | None = None):
        self.name = name
        self.argv = list(argv)
        self.log_path = log_path
        self.log_path.parent.mkdir(parents=True, exist_ok=True)
        self._log_file = open(log_path, "wb")
        full = ["ip", "netns", "exec", ns, *argv] if ns else list(argv)
        kwargs: dict[str, Any] = {
            "cwd": str(cwd),
            "env": env,
            "stdin": subprocess.DEVNULL,
            "stdout": self._log_file,
            "stderr": subprocess.STDOUT,
        }
        if os.name == "nt":
            kwargs["creationflags"] = getattr(subprocess, "CREATE_NEW_PROCESS_GROUP", 0)
        else:
            kwargs["start_new_session"] = True
        try:
            self.popen = subprocess.Popen(full, **kwargs)
        except OSError:
            self._log_file.close()
            raise
        self.pid = self.popen.pid

    def log_text(self) -> str:
        return read_log(self.log_path)

    def wait_ready(self, regex: str, timeout: float, what: str) -> None:
        pattern = re.compile(regex)
        deadline = time.time() + timeout
        last_text = ""
        while time.time() < deadline:
            last_text = self.log_text()
            if pattern.search(last_text):
                return
            code = self.popen.poll()
            if code is not None:
                last_text = self.log_text()
                if pattern.search(last_text):
                    return
                raise CaseError(f"{what} exited early (rc={code}) before readiness; log tail:\n{tail(last_text)}")
            time.sleep(0.02)
        raise CaseError(f"{what} not ready after {timeout:.0f}s (regex {regex!r}); log tail:\n{tail(last_text)}")

    def stop(self, timeout: float = 5.0) -> None:
        if self.popen.poll() is None:
            try:
                if os.name == "nt":
                    self.popen.terminate()
                else:
                    try:
                        os.killpg(os.getpgid(self.pid), signal.SIGTERM)
                    except (ProcessLookupError, PermissionError):
                        self.popen.terminate()
                try:
                    self.popen.wait(timeout=timeout)
                except subprocess.TimeoutExpired:
                    if os.name == "nt":
                        self.popen.kill()
                    else:
                        try:
                            os.killpg(os.getpgid(self.pid), signal.SIGKILL)
                        except (ProcessLookupError, PermissionError):
                            self.popen.kill()
                    self.popen.wait(timeout=timeout)
            except OSError:
                pass
        try:
            self._log_file.close()
        except OSError:
            pass


def free_udp_port() -> int:
    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as sock:
        sock.bind(("127.0.0.1", 0))
        return int(sock.getsockname()[1])


def _free_ports(count: int) -> list[int]:
    ports: list[int] = []
    while len(ports) < count:
        port = free_udp_port()
        if port not in ports:
            ports.append(port)
    return ports


# ---------------------------------------------------------------------------
# Fault analysis (pure, unit-testable)
# ---------------------------------------------------------------------------


def _echo_send_wall(echo: Sequence[int]) -> int:
    return int(echo[0]) - int(echo[1])


def _post_fault_bucket_ratio(
    report: dict,
    threshold_wall_ns: int,
    *,
    tail_guard_ns: int = 1_000_000_000,
) -> tuple[float | None, int, int]:
    buckets = report.get("buckets") or []
    begin = report.get("measurement_begin_wall_ns")
    end = report.get("measurement_end_wall_ns")
    if begin is None or end is None:
        return None, 0, 0
    sent = 0
    echoed = 0
    for bucket in buckets:
        start = int(begin) + int(round(float(bucket.get("t_ms", 0.0)) * 1_000_000))
        if start < threshold_wall_ns or start > int(end) - tail_guard_ns:
            continue
        sent += int(bucket.get("sent") or 0)
        echoed += int(bucket.get("echoed") or 0)
    return ((echoed / sent) if sent else None), sent, echoed


def analyze_fault(
    report: dict,
    kind: str,
    fault_start_wall_ns: int,
    fault_end_wall_ns: int | None = None,
    counters_before: dict | None = None,
    counters_after: dict | None = None,
) -> tuple[dict, dict]:
    """Derive recovery/post-fault metrics from workload echoes and fault timing.

    Workload echoes are [receive_wall_ns, rtt_ns]; a packet's send wall time is
    receive - rtt.  For a blackout the reference is the qdisc restore time; for
    a persistent UDP block it is the block time and only packets sent >=250 ms
    after the block count, so stale in-flight UDP echoes are never evidence.
    """
    echoes = report.get("echoes") or []
    metrics: dict[str, Any] = {}
    detail: dict[str, Any] = {"kind": kind, "applied_wall_ns": fault_start_wall_ns}
    if kind == "blackout":
        if fault_end_wall_ns is None:
            raise CaseError("blackout fault has no restore timestamp")
        reference = fault_end_wall_ns
        detail["restore_wall_ns"] = fault_end_wall_ns
        detail["recovery_reference"] = "qdisc_restore"
        eligible = [echo for echo in echoes if _echo_send_wall(echo) >= reference]
        recovery_ms = ((min(int(e[0]) for e in eligible) - reference) / 1e6) if eligible else None
        outage_echoes = sum(1 for e in echoes if fault_start_wall_ns + 50_000_000 <= int(e[0]) <= reference)
        metrics["outage_echoes"] = outage_echoes
        metrics["fault_duration_ms"] = (fault_end_wall_ns - fault_start_wall_ns) / 1e6
        threshold = reference
    elif kind == "udp_block":
        reference = fault_start_wall_ns
        grace_ns = 250_000_000
        threshold = fault_start_wall_ns + grace_ns
        detail["recovery_reference"] = "udp_block_apply"
        detail["grace_ms"] = grace_ns / 1e6
        eligible = [echo for echo in echoes if _echo_send_wall(echo) >= threshold]
        recovery_ms = ((min(int(e[0]) for e in eligible) - fault_start_wall_ns) / 1e6) if eligible else None
        end_wall = report.get("drain_end_wall_ns") or report.get("measurement_end_wall_ns")
        if end_wall is not None:
            metrics["fault_duration_ms"] = (int(end_wall) - fault_start_wall_ns) / 1e6
        if counters_before is not None and counters_after is not None:
            delta = {
                key: int(counters_after.get(key, 0)) - int(counters_before.get(key, 0))
                for key in (
                    "tcp_packets", "tcp_bytes", "tcp_packets_in", "tcp_packets_out",
                    "tcp_bytes_in", "tcp_bytes_out", "udp_chain_packets", "udp_chain_bytes",
                )
                if key in counters_before or key in counters_after
            }
            detail["counter_delta"] = delta
            detail["counters_before"] = dict(counters_before)
            detail["counters_after"] = dict(counters_after)
            metrics["tcp_forwarded_packets"] = delta.get("tcp_packets")
            metrics["tcp_forwarded_bytes"] = delta.get("tcp_bytes")
            metrics["udp_dropped_packets_after_fault"] = delta.get("udp_chain_packets")
    else:
        raise CaseError(f"unknown fault kind {kind!r}")
    ratio, sent_buckets, echoed_buckets = _post_fault_bucket_ratio(report, threshold)
    post = len(eligible)
    metrics["recovery_ms"] = recovery_ms
    metrics["post_fault_delivery_ratio"] = ratio
    metrics["echoes_after_fault"] = post
    detail.update({
        "recovery_ms": recovery_ms,
        "echoes_after_fault": post,
        "post_fault_delivery_ratio": ratio,
        "post_fault_bucket_sent": sent_buckets,
        "post_fault_bucket_echoed": echoed_buckets,
        "post_fault_delivery_basis": "sum of workload 500ms buckets starting at/after threshold and ending >=1s before measurement_end; approximate (echoes bucketed by arrival)",
    })
    return metrics, detail


# ---------------------------------------------------------------------------
# One case
# ---------------------------------------------------------------------------


def skip_result(scenario: Scenario, adapter: Adapter, round_no: int, suite: str, reason: str) -> dict:
    mode = "netem" if suite == "netem" else "loopback"
    return {
        "scenario_id": scenario.id, "adapter": adapter.id, "round": round_no, "mode": mode,
        "setting": scenario.setting, "transport": scenario.transport,
        "status": "skipped", "skip_reason": reason, "error": None, "metrics": {}, "detail": {},
    }


def _effective_scenario(scenario: Scenario, cfg: RunConfig) -> Scenario:
    changes: dict[str, Any] = {}
    if cfg.duration is not None:
        changes["duration_s"] = float(cfg.duration)
    if cfg.warmup is not None:
        changes["warmup_s"] = float(cfg.warmup)
    if cfg.drain is not None:
        changes["drain_s"] = float(cfg.drain)
    return dataclasses.replace(scenario, **changes) if changes else scenario


def preflight_skip(scenario: Scenario, adapter: Adapter, cfg: RunConfig, env: dict) -> str | None:
    if scenario.transport not in adapter.carriers:
        return (
            f"adapter {adapter.id} does not support carrier {scenario.transport!r} "
            f"(declared carriers: {', '.join(adapter.carriers)})"
        )
    if scenario.setting not in adapter.settings:
        return f"adapter {adapter.id} has no profile {scenario.setting!r} (has: {', '.join(sorted(adapter.settings))})"
    effective = _effective_scenario(scenario, cfg)
    if scenario.fault and scenario.fault.get("kind") in ("blackout", "udp_block"):
        at_s = float(scenario.fault.get("at_s", 0.0))
        tail_s = float(scenario.fault.get("duration_s", 0.0)) if scenario.fault.get("kind") == "blackout" else 0.0
        # Leave at least a short post-fault window (or post-restore window) for evidence.
        needed = at_s + tail_s + 0.25
        if needed >= effective.duration_s:
            return f"fault window (at {at_s}s + {tail_s}s) is not reached by effective duration {effective.duration_s}s"
    if adapter.mode == "tun":
        if cfg.suite != "netem":
            return "TUN adapter needs the Linux netns (netem) suite; loopback suite is direct-mode only"
        if not env.get("tun_device"):
            return "TUN adapter needs /dev/net/tun on the Linux host"
        if not env.get("is_root"):
            return "TUN adapter needs root/CAP_NET_ADMIN"
    needs_root = adapter.mode == "tun" or scenario.transport in ("fake-tcp", "auto") or adapter.requires_root
    if needs_root and not env.get("is_root"):
        return f"carrier {scenario.transport!r} / adapter requires root for raw sockets or TUN"
    if cfg.suite == "netem" and not env.get("is_root"):
        return "netem suite requires root for network namespaces (netns) and tc"
    if cfg.suite == "netem" and not env.get("netem_available"):
        return "host lacks netem/network-namespace support"
    return None


def run_one_case(
    scenario: Scenario,
    adapter: Adapter,
    round_no: int,
    cfg: RunConfig,
    out_dir: Path,
    env_info: dict,
) -> dict:
    skip = preflight_skip(scenario, adapter, cfg, env_info)
    if skip:
        return skip_result(scenario, adapter, round_no, cfg.suite, skip)

    netem = cfg.suite == "netem"
    case_dir = out_dir / "cases" / f"{scenario.id}__{adapter.id}__r{round_no}"
    case_dir.mkdir(parents=True, exist_ok=True)
    result: dict[str, Any] = {
        "scenario_id": scenario.id, "adapter": adapter.id, "round": round_no,
        "mode": "netem" if netem else "loopback",
        "setting": scenario.setting, "transport": scenario.transport,
        "status": "failed", "skip_reason": None, "error": None, "metrics": {}, "detail": {},
    }
    started_wall = time.time()
    env: linux_env.LinuxNetns | None = None
    procs: list[RunningProc] = []
    echo: RunningProc | None = None
    server: RunningProc | None = None
    client: RunningProc | None = None
    load: RunningProc | None = None
    try:
        if netem:
            env = linux_env.LinuxNetns()
            env.setup()
            env.set_netem(netem_spec(scenario))
            ports = [41000, 41001, 41002]
            server_ip, client_ip = env.server_ip, env.client_ip
        else:
            ports = _free_ports(3)
            server_ip, client_ip = "127.0.0.1", "127.0.0.1"
        wire_port, app_port, echo_port = ports
        counters: linux_env.ForwardCounters | None = None
        if netem and scenario.fault and scenario.fault.get("kind") == "udp_block":
            if env is None:
                raise CaseError("udp_block fault requires netem suite")
            counters = env.install_counters(wire_port)

        direct = adapter.mode == "direct"
        echo_listen = f"127.0.0.1:{echo_port}" if direct else f"0.0.0.0:{echo_port}"
        echo_target = f"127.0.0.1:{app_port}" if direct else f"{linux_env.TUN_SERVER_IP}:{echo_port}"
        ctx: dict[str, Any] = {
            "server_wire_addr": f"{server_ip}:{wire_port}",
            "app_listen": f"127.0.0.1:{app_port}",
            "echo_listen": echo_listen,
            "echo_addr": f"127.0.0.1:{echo_port}",
            "echo_target": echo_target,
            "load_target": echo_target,
            "password": f"pb-{linux_env.new_tag()}-{linux_env.new_tag()}",
            "run_dir": str(case_dir),
            "wire_port": str(wire_port), "app_port": str(app_port), "echo_port": str(echo_port),
            "server_ip": server_ip, "client_ip": client_ip,
            "tun_server_name": linux_env.TUN_SERVER_NAME, "tun_client_name": linux_env.TUN_CLIENT_NAME,
            "tun_server_addr": linux_env.TUN_SERVER_ADDR, "tun_client_addr": linux_env.TUN_CLIENT_ADDR,
            "tun_server_ip": linux_env.TUN_SERVER_IP, "tun_client_ip": linux_env.TUN_CLIENT_IP,
            "transport": scenario.transport, "setting": scenario.setting,
            "python": sys.executable, "workload_py": str(WORKLOAD_PY),
            "cli_dll": cfg.cli_dll, "dotnet": cfg.dotnet,
            "upstream_bin": cfg.upstream_bin,
            "upstream_server": str(Path(cfg.upstream_bin) / "tsubasa-server.exe") if cfg.upstream_bin and os.name == "nt" else (str(Path(cfg.upstream_bin) / "tsubasa-server") if cfg.upstream_bin else None),
            "upstream_client": str(Path(cfg.upstream_bin) / "tsubasa-client.exe") if cfg.upstream_bin and os.name == "nt" else (str(Path(cfg.upstream_bin) / "tsubasa-client") if cfg.upstream_bin else None),
            "upstream_tun": str(Path(cfg.upstream_bin) / "tsubasa-tun.exe") if cfg.upstream_bin and os.name == "nt" else (str(Path(cfg.upstream_bin) / "tsubasa-tun") if cfg.upstream_bin else None),
        }
        # Materialize adapter-provided files (serve config, TUN profile, ...).
        for item in adapter.files:
            rel_path = render_tokens([item["path"]], ctx, adapter_id=adapter.id)[0]
            content = render_tokens([item["content"]], ctx, adapter_id=adapter.id)[0]
            target = Path(rel_path)
            if not target.is_absolute():
                target = case_dir / target
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_text(content, encoding="utf-8", newline="\n")

        setting_args = adapter.settings[scenario.setting]
        transport_args = adapter.transport_args[scenario.transport]
        server_tokens = render_tokens(adapter.server_argv, ctx, setting_args=setting_args, transport_args=transport_args, adapter_id=adapter.id)
        client_tokens = render_tokens(adapter.client_argv, ctx, setting_args=setting_args, transport_args=transport_args, adapter_id=adapter.id)
        child_env = os.environ.copy()
        child_env.update(adapter.env)
        child_env["PYTHONUNBUFFERED"] = "1"
        for key in ("DOTNET_CLI_TELEMETRY_OPTOUT", "DOTNET_NOLOGO"):
            child_env.setdefault(key, "1")
        server_ns = env.server_ns if env else None
        client_ns = env.client_ns if env else None

        echo_argv = [sys.executable, "-u", str(WORKLOAD_PY), "echo", "--listen", echo_listen]
        echo = RunningProc("echo", echo_argv, case_dir / "echo.log", cwd=case_dir, env=child_env, ns=server_ns)
        procs.append(echo)
        echo.wait_ready(r"ECHO_READY", 10.0, "echo server")
        server = RunningProc("server", server_tokens, case_dir / "server.log", cwd=case_dir, env=child_env, ns=server_ns)
        procs.append(server)
        server.wait_ready(adapter.ready_regex_server, 40.0, "server")
        client = RunningProc("client", client_tokens, case_dir / "client.log", cwd=case_dir, env=child_env, ns=client_ns)
        procs.append(client)
        client.wait_ready(adapter.ready_regex_client, 40.0, "client")
        time.sleep(0.35)

        report_path = case_dir / "load-report.json"
        load_argv = [
            sys.executable, "-u", str(WORKLOAD_PY), "load",
            "--target", echo_target, "--report", str(report_path),
            "--duration", str(scenario.duration_s), "--warmup", str(scenario.warmup_s),
            "--drain", str(scenario.drain_s), "--pps", str(scenario.pps),
            "--window", str(scenario.window), "--payload-bytes", str(scenario.payload_bytes),
            "--interval-ms", str(scenario.interval_ms), "--label", f"{scenario.id}/{adapter.id}/r{round_no}",
        ]
        if scenario.timeline:
            load_argv.append("--echo-timeline")
        pids: dict[str, int] = {"server": server.pid, "client": client.pid, "echo": echo.pid}
        cpu_before_load = sample_cpu(pids)
        load = RunningProc("load", load_argv, case_dir / "load.log", cwd=case_dir, env=child_env, ns=client_ns)
        procs.append(load)
        pids["load"] = load.pid

        fault = scenario.fault
        fault_kind = fault.get("kind") if fault else None
        fault_start_wall: int | None = None
        fault_end_wall: int | None = None
        counters_before: dict | None = None
        counters_after: dict | None = None
        measure_begin_wall: int | None = None
        measure_end_wall: int | None = None
        cpu_begin: dict | None = None
        cpu_end: dict | None = None
        phase_seen: list[str] = []
        phase_wall: dict[str, int] = {}
        seen_lines = 0
        deadline = time.time() + scenario.warmup_s + scenario.duration_s + scenario.drain_s + 60.0
        while True:
            text = load.log_text()
            parts = text.split("\n")
            complete = parts[:-1]
            for line in complete[seen_lines:]:
                line = line.strip()
                if not line.startswith("PHASE "):
                    continue
                phase = line[6:].strip()
                stamp = time.time_ns()
                phase_seen.append(phase)
                phase_wall[phase] = stamp
                if phase == "measurement_begin":
                    measure_begin_wall = stamp
                    cpu_begin = sample_cpu(pids)
                elif phase == "measurement_end":
                    measure_end_wall = stamp
                    cpu_end = sample_cpu(pids)
            if len(complete) > seen_lines:
                seen_lines = len(complete)

            now_ns = time.time_ns()
            if fault and measure_begin_wall is not None:
                at_wall = measure_begin_wall + int(float(fault.get("at_s", 0.0)) * 1e9)
                if fault_kind == "blackout":
                    if fault_start_wall is None and now_ns >= at_wall:
                        if env is None:
                            raise CaseError("blackout fault requires netem suite")
                        env.set_netem(netem_spec(scenario, loss_override=100.0))
                        fault_start_wall = time.time_ns()
                    elif fault_start_wall is not None and fault_end_wall is None and now_ns >= fault_start_wall + int(float(fault.get("duration_s", 1.0)) * 1e9):
                        if env is None:
                            raise CaseError("blackout restore requires netem suite")
                        env.set_netem(netem_spec(scenario))
                        fault_end_wall = time.time_ns()
                elif fault_kind == "udp_block":
                    if fault_start_wall is None and now_ns >= at_wall:
                        if counters is None:
                            raise CaseError("udp_block fault has no forwarding counters")
                        counters_before = counters.snapshot()
                        fault_start_wall = counters.block_udp()
            rc = load.popen.poll()
            if rc is not None:
                break
            if time.time() > deadline:
                raise CaseError("load did not finish before watchdog deadline")
            time.sleep(0.006)

        if fault_kind == "blackout" and fault_start_wall is not None and fault_end_wall is None:
            # A very short override could end before restore; restore so qdiscs are
            # sane for teardown, but fail the case below for missing fault window.
            if env is not None:
                env.set_netem(netem_spec(scenario))
                fault_end_wall = time.time_ns()
        if counters is not None:
            counters_after = counters.snapshot()
        load_rc = load.popen.wait(timeout=10.0)
        if load_rc != 0:
            raise CaseError(f"load exited rc={load_rc}; log tail:\n{tail(load.log_text())}")
        if not report_path.is_file():
            raise CaseError(f"workload report missing at {report_path}; log tail:\n{tail(load.log_text())}")
        report = json.loads(report_path.read_text(encoding="utf-8"))
        if cpu_begin is None or cpu_end is None:
            raise CaseError(f"could not sample CPU around measurement markers; phases={phase_seen}; load log tail:\n{tail(load.log_text())}")
        if fault:
            if measure_begin_wall is None:
                raise CaseError("measurement_begin marker not observed, fault was not scheduled")
            if fault_start_wall is None:
                raise CaseError(f"fault {fault_kind!r} was never applied (measurement ended before at_s={fault.get('at_s')})")
            if fault_kind == "blackout" and fault_end_wall is None:
                raise CaseError("blackout was not restored before load finished")

        elapsed = float(report["measurement_elapsed_s"])
        metrics: dict[str, Any] = flatten_workload_metrics(report)
        cpu_deltas: dict[str, float | None] = {}
        for name in ("server", "client", "load", "echo"):
            start_val = cpu_begin.get(name)
            if start_val is None:
                start_val = cpu_before_load.get(name)  # load had no process at baseline
            end_val = cpu_end.get(name)
            cpu_deltas[name] = (end_val - start_val) if (start_val is not None and end_val is not None) else None
        cpu_warnings: list[str] = []
        tunnel_cpu_seconds: float | None = None
        if cpu_deltas["server"] is not None and cpu_deltas["client"] is not None:
            tunnel_cpu_seconds = max(0.0, cpu_deltas["server"]) + max(0.0, cpu_deltas["client"])
        else:
            cpu_warnings.append("server/client CPU sample missing; tunnel CPU metrics unavailable")
        metrics["tunnel_cpu_seconds"] = tunnel_cpu_seconds
        metrics["tunnel_cpu_pct"] = (tunnel_cpu_seconds / elapsed * 100.0) if tunnel_cpu_seconds is not None and elapsed > 0 else None
        delivered_mib = float(report.get("bytes_echoed") or 0) / (1024.0 * 1024.0)
        metrics["cpu_us_per_mib_delivered"] = (tunnel_cpu_seconds * 1e6 / delivered_mib) if tunnel_cpu_seconds is not None and delivered_mib > 0 else None
        for name in ("load", "echo"):
            value = cpu_deltas.get(name)
            metrics[f"{name}gen_cpu_pct" if name == "load" else "echo_cpu_pct"] = (value / elapsed * 100.0) if value is not None and elapsed > 0 else None

        fault_detail: dict | None = None
        if fault:
            fault_metrics, fault_detail = analyze_fault(
                report, str(fault_kind), fault_start_wall, fault_end_wall, counters_before, counters_after,
            )
            metrics.update(fault_metrics)
            fault_detail["at_s"] = fault.get("at_s")
            if fault.get("duration_s") is not None:
                fault_detail["requested_duration_ms"] = float(fault["duration_s"]) * 1000.0

        def display(argv: Sequence[str]) -> list[str]:
            secret = str(ctx["password"])
            return ["<password>" if item == secret else item for item in argv]

        detail: dict[str, Any] = {
            "case_dir": str(case_dir.relative_to(out_dir)).replace("\\", "/"),
            "resolved": {
                "server_argv": display(server_tokens), "client_argv": display(client_tokens),
                "echo_argv": echo_argv, "load_argv": load_argv,
            },
            "resolved_display": {
                "server": shlex.join(display(server_tokens)) if os.name != "nt" else subprocess.list2cmdline(display(server_tokens)),
                "client": shlex.join(display(client_tokens)) if os.name != "nt" else subprocess.list2cmdline(display(client_tokens)),
            },
            "phases": phase_seen,
            "phase_wall_ns_detected": phase_wall,
            "cpu": {
                "basis": "server+client process tree CPU between measurement_begin and measurement_end markers (tree on Linux; root process only on Windows)",
                "begin": cpu_begin, "end": cpu_end, "delta_seconds": cpu_deltas,
                "baseline_before_load": cpu_before_load,
            },
            "tunnel_cpu_seconds": tunnel_cpu_seconds,
            "workload_rtt_ms": report.get("rtt_ms"),
            "load_report_path": str(report_path.relative_to(out_dir)).replace("\\", "/"),
            "logs": {
                "server": str((case_dir / "server.log").relative_to(out_dir)).replace("\\", "/"),
                "client": str((case_dir / "client.log").relative_to(out_dir)).replace("\\", "/"),
                "echo": str((case_dir / "echo.log").relative_to(out_dir)).replace("\\", "/"),
                "load": str((case_dir / "load.log").relative_to(out_dir)).replace("\\", "/"),
            },
            "workload": {"mode": report.get("mode"), "sent": report.get("sent"), "echoes_unique": report.get("echoes_unique"), "duplicates": report.get("duplicates"), "errors": report.get("errors")},
        }
        if scenario.fault:
            detail["buckets"] = report.get("buckets")
        if netem:
            detail["qdisc"] = env.qdisc_summary() if env else None
        if fault_detail is not None:
            detail["fault"] = fault_detail
        if cpu_warnings:
            detail["warnings"] = cpu_warnings
        if env is not None and env.warnings:
            detail["netns_warnings"] = list(env.warnings)
        elapsed_wall = time.time() - started_wall
        result.update({
            "status": "ok", "metrics": metrics, "detail": detail,
            "elapsed_wall_s": elapsed_wall,
        })
        return result
    except Exception as exc:
        result["status"] = "failed"
        result["error"] = f"{type(exc).__name__}: {exc}"
        result["detail"] = {"case_dir": str(case_dir.relative_to(out_dir)).replace("\\", "/")}
        try:
            (case_dir / "failure.txt").write_text(traceback.format_exc(), encoding="utf-8")
        except OSError:
            pass
        return result
    finally:
        for proc in reversed(procs):
            try:
                proc.stop()
            except Exception:
                pass
        if env is not None:
            try:
                env.teardown()
            except Exception:
                pass


# ---------------------------------------------------------------------------
# Suite orchestration
# ---------------------------------------------------------------------------


def _pick_run_dir(out_base: Path) -> Path:
    out_base.mkdir(parents=True, exist_ok=True)
    stamp = time.strftime("%Y%m%dT%H%M%SZ", time.gmtime())
    candidate = out_base / f"run-{stamp}"
    suffix = 2
    while candidate.exists():
        candidate = out_base / f"run-{stamp}-{suffix}"
        suffix += 1
    candidate.mkdir(parents=True)
    return candidate


def run_suite(cfg: RunConfig) -> tuple[Path, dict]:
    if cfg.suite not in ("loopback", "netem"):
        raise RunnerError(f"unknown suite {cfg.suite!r}")
    if cfg.rounds < 1:
        raise RunnerError("--rounds must be >= 1")
    if cfg.suite == "netem":
        require_netem_host()
    upstream_info = probe_upstream(cfg)
    out_dir = _pick_run_dir(Path(cfg.out_dir))
    env_info = collect_environment(cfg.suite)
    scenarios = [_effective_scenario(sc, cfg) for sc in cfg.scenarios]
    if not scenarios:
        raise RunnerError("no scenarios selected (check --filter/--settings)")
    adapters = list(cfg.adapters)
    adapter_ids = {a.id for a in adapters}
    if cfg.pairs is not None:
        for left, right in cfg.pairs:
            if left not in adapter_ids or right not in adapter_ids:
                raise RunnerError(f"--pair {left}:{right} references an adapter not in --adapters ({sorted(adapter_ids)})")
        pairs = list(cfg.pairs)
    else:
        pairs = auto_comparison_pairs(adapters)
    print(
        f"[parity] suite={cfg.suite} rounds={cfg.rounds} scenarios={len(scenarios)} adapters={[a.id for a in adapters]}",
        flush=True,
    )
    print(f"[parity] out={out_dir}", flush=True)
    results: list[dict] = []
    total_cases = len(scenarios) * len(adapters) * cfg.rounds
    case_index = 0
    for round_no in range(1, cfg.rounds + 1):
        order = list(adapters)
        if round_no % 2 == 0:
            order.reverse()  # balance ordering bias across rounds
        for scenario in scenarios:
            for adapter in order:
                case_index += 1
                t0 = time.time()
                result = run_one_case(scenario, adapter, round_no, cfg, out_dir, env_info)
                results.append(result)
                elapsed = time.time() - t0
                metrics = result.get("metrics") or {}
                if result["status"] == "ok":
                    summary_bits = (
                        f"sent={metrics.get('sent')} echoes={metrics.get('echoes_unique')} "
                        f"deliv={_fmt_metric(metrics.get('delivery_ratio'), 3)} "
                        f"mbps={_fmt_metric(metrics.get('delivered_mbps'), 2)} "
                        f"rtt95={_fmt_metric(metrics.get('rtt_p95_ms'), 2)}ms "
                        f"cpu={_fmt_metric(metrics.get('tunnel_cpu_seconds'), 3)}s"
                    )
                    if metrics.get("recovery_ms") is not None:
                        summary_bits += f" recovery={metrics['recovery_ms']:.1f}ms"
                       
                else:
                    summary_bits = result.get("skip_reason") or result.get("error") or ""
                print(
                    f"[{case_index}/{total_cases}] r{round_no} {scenario.id} {adapter.id}: {result['status']} ({elapsed:.1f}s) {summary_bits}",
                    flush=True,
                )
                if result["status"] == "failed" and cfg.fail_fast:
                    raise RunnerError(f"case failed (--fail-fast): {scenario.id}/{adapter.id}: {result.get('error')}")

    aggregates = aggregate_results(results)
    comparisons = compare_aggregates(aggregates, aggregates, pairs, scenario_ids=[s.id for s in scenarios])
    summary: dict[str, Any] = {
        "schema": SCHEMA_RUN,
        "generated_at": now_iso(),
        "argv": list(sys.argv),
        "suite": cfg.suite,
        "environment": env_info,
        "upstream": upstream_info,
        "options": {
            "rounds": cfg.rounds, "duration_override_s": cfg.duration, "warmup_override_s": cfg.warmup,
            "drain_override_s": cfg.drain, "pairs": [list(p) for p in pairs],
        },
        "adapters": [
            {
                "id": a.id, "description": a.description, "mode": a.mode, "carriers": a.carriers,
                "settings": sorted(a.settings), "source": a.source, "notes": a.notes,
            }
            for a in adapters
        ],
        "scenario_matrix": [
            {**scenario.to_dict(), "netem_text": scenario_netem_text(scenario)} for scenario in scenarios
        ],
        "results": results,
        "aggregates": aggregates,
        "comparisons": comparisons,
    }
    summary_path = out_dir / "summary.json"
    write_json(summary_path, summary)
    # Markdown is rendered from the sanitized JSON (so None replaces NaN etc.).
    rendered = benchlib.render_markdown(sanitize_json(summary))
    (out_dir / "report.md").write_text(rendered, encoding="utf-8", newline="\n")
    print(f"RESULT_SUMMARY {summary_path}", flush=True)
    print(f"RESULT_REPORT {out_dir / 'report.md'}", flush=True)
    return out_dir, summary


def _fmt_metric(value: Any, digits: int) -> str:
    try:
        return "—" if value is None else f"{float(value):.{digits}f}"
    except (TypeError, ValueError):
        return "—"


def load_summary(path: str | Path) -> dict:
    with open(path, "r", encoding="utf-8") as handle:
        data = json.load(handle)
    if data.get("schema") != SCHEMA_RUN:
        raise RunnerError(f"{path} is not a {SCHEMA_RUN} summary (schema={data.get('schema')!r})")
    return data


def auto_pairs_across_runs(baseline: dict, candidate: dict) -> list[tuple[str, str]]:
    base_adapters = {a["id"]: a for a in baseline.get("adapters") or []}
    cand_adapters = {a["id"]: a for a in candidate.get("adapters") or []}
    pairs: list[tuple[str, str]] = []
    for cid, c_meta in cand_adapters.items():
        if cid in base_adapters and base_adapters[cid].get("mode") == c_meta.get("mode"):
            pairs.append((cid, cid))
            continue
        for bid, b_meta in base_adapters.items():
            if bid.startswith("upstream") and b_meta.get("mode") == c_meta.get("mode"):
                pairs.append((bid, cid))
    return pairs


def compare_saved_runs(
    baseline_path: str | Path,
    candidate_path: str | Path,
    pairs: list[tuple[str, str]] | None = None,
    out_path: str | Path | None = None,
) -> dict:
    baseline = load_summary(baseline_path)
    candidate = load_summary(candidate_path)
    if pairs is None:
        pairs = auto_pairs_across_runs(baseline, candidate)
    base_ids = {a["id"] for a in baseline.get("adapters") or []}
    cand_ids = {a["id"] for a in candidate.get("adapters") or []}
    for left, right in pairs:
        if left not in base_ids or right not in cand_ids:
            raise RunnerError(f"pair {left}:{right} not found in the saved runs (baseline adapters={sorted(base_ids)}, candidate adapters={sorted(cand_ids)})")
    if not pairs:
        raise RunnerError("no adapter pairs found to compare; pass --pair BASELINE:CANDIDATE")
    comparisons = compare_aggregates(baseline.get("aggregates") or [], candidate.get("aggregates") or [], pairs)
    payload = {
        "schema": "tsubasa-parity-comparison/1",
        "generated_at": now_iso(),
        "baseline": {"path": str(baseline_path), "generated_at": baseline.get("generated_at"), "suite": baseline.get("suite")},
        "candidate": {"path": str(candidate_path), "generated_at": candidate.get("generated_at"), "suite": candidate.get("suite")},
        "pairs": [list(p) for p in pairs],
        "comparisons": comparisons,
    }
    if out_path:
        write_json(Path(out_path), payload)
    return payload
