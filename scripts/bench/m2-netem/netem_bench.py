#!/usr/bin/env python3
"""Isolated E2 netem baseline harness for TsubasaSharp.

Runs on the remote Linux host as root (through sudo -n). It creates two fresh
network namespaces joined by a veth pair, places netem on both egress links,
starts the stock/current CLI client+server plus a UDP echo helper, and drives
a controlled UDP echo workload. Every resource it creates is recorded in
/tmp/tsubasa-netem/state.json and removed in the finally/cleanup path.

This is a baseline harness, not a product component. Read docs/dev/benchmarks/
m2-netem-baseline/README.md before interpreting any numbers.
"""
from __future__ import annotations

import argparse
import datetime as dt
import hashlib
import json
import os
import secrets
import re
import shlex
import shutil
import signal
import socket
import statistics
import subprocess
import sys
import threading
import time
import traceback
from pathlib import Path

WORK_ROOT = Path("/tmp/tsubasa-netem")
DEFAULT_RESULTS = WORK_ROOT / "results"
DEFAULT_BINARY_DIR = WORK_ROOT / "bin"
OWNER = "tsubasa-netem-bench-v1"

NS_CLIENT = "tsubasa-client"
NS_SERVER = "tsubasa-server"
VETH_CLIENT = "tsubasa-vcli"
VETH_SERVER = "tsubasa-vsrv"
CLIENT_IP = "10.77.0.1"
SERVER_IP = "10.77.0.2"
PREFIX = 24
ECHO_PORT = 17302
WIRE_PORT = 17300
APP_PORT = 17301
APP_LISTEN = f"{CLIENT_IP}:{APP_PORT}"
WIRE_LISTEN = f"{SERVER_IP}:{WIRE_PORT}"
ECHO_LISTEN_LOCAL = f"127.0.0.1:{ECHO_PORT}"
ECHO_LISTEN_PATH = f"{SERVER_IP}:{ECHO_PORT}"
PASSWORD = os.environ.get("TSUBASA_TEST_PASSWORD") or secrets.token_urlsafe(24)
NETEM_ARGS = ["delay", "60ms", "loss", "5%", "rate", "100mbit", "limit", "1000"]
SIDES = (
    ("client", NS_CLIENT, VETH_CLIENT),
    ("server", NS_SERVER, VETH_SERVER),
)
CLK_TCK = os.sysconf("SC_CLK_TCK")
RESULTS_DIR = DEFAULT_RESULTS
HARNESS_LOG = None
CSHARP_ENV_OVERRIDES: dict[str, str] = {}
CLEANUP_ACTIVE = False

RAW_PROBE = {"payload_bytes": 1200, "pps": 50, "warmup_seconds": 0.3, "settle_seconds": 0.2, "duration_seconds": 2.0, "drain_seconds": 0.5}
SMOKE = {"payload_bytes": 1200, "pps": 100, "warmup_seconds": 1.5, "settle_seconds": 0.5, "duration_seconds": 2.0, "drain_seconds": 1.5}


class HarnessError(RuntimeError):
    pass


class CleanupRequested(HarnessError):
    pass


def utc_now() -> str:
    return dt.datetime.now(dt.timezone.utc).isoformat(timespec="milliseconds")


def log(message: str) -> None:
    line = f"{utc_now()} {message}"
    print(line, flush=True)
    if HARNESS_LOG is not None:
        HARNESS_LOG.write(line + "\n")
        HARNESS_LOG.flush()


def redact_argv(argv):
    hidden = False
    redacted = []
    for arg in argv:
        text = str(arg)
        if hidden:
            redacted.append("<test-password>")
            hidden = False
        else:
            redacted.append(text)
            if text in ("--password", "-password"):
                hidden = True
    return redacted


def fmt_cmd(argv) -> str:
    return shlex.join(redact_argv(argv))


def run(argv, *, check: bool = True, timeout: float = 60, input_text=None, env=None):
    argv = [str(a) for a in argv]
    try:
        cp = subprocess.run(argv, input=input_text, text=True, capture_output=True, timeout=timeout, env=env)
    except subprocess.TimeoutExpired as exc:
        raise HarnessError(f"timeout after {timeout}s: {fmt_cmd(argv)}") from exc
    except FileNotFoundError as exc:
        raise HarnessError(f"missing executable: {argv[0]}") from exc
    if check and cp.returncode != 0:
        raise HarnessError(
            f"command failed rc={cp.returncode}: {fmt_cmd(argv)}\nstdout:\n{cp.stdout[-4000:]}\nstderr:\n{cp.stderr[-4000:]}"
        )
    return cp


def nsexec(ns: str, argv) -> list[str]:
    return ["ip", "netns", "exec", ns] + [str(a) for a in argv]


def run_ns(ns: str, argv, **kwargs):
    return run(nsexec(ns, argv), **kwargs)


def load_json(path: Path):
    return json.loads(path.read_text(encoding="utf-8"))


def write_json(path: Path, data) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp = path.with_name(path.name + ".tmp")
    tmp.write_text(json.dumps(data, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    os.replace(tmp, path)


def rel(path) -> str:
    try:
        return str(Path(path).resolve().relative_to(RESULTS_DIR.resolve()))
    except Exception:
        return str(path)


def number_text(value) -> str:
    return format(value, ".9g")


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as fh:
        for chunk in iter(lambda: fh.read(1024 * 1024), b""):
            h.update(chunk)
    return h.hexdigest()


def list_netns() -> set[str]:
    cp = run(["ip", "netns", "list"], check=False, timeout=10)
    names = set()
    for line in cp.stdout.splitlines():
        parts = line.split()
        if parts:
            names.add(parts[0])
    return names


def host_links() -> set[str]:
    cp = run(["ip", "-o", "link", "show"], check=False, timeout=10)
    names = set()
    for line in cp.stdout.splitlines():
        m = re.match(r"^\d+:\s+([^:@\s]+)", line)
        if m:
            names.add(m.group(1))
    return names


def ensure_work_root_marker() -> None:
    if not WORK_ROOT.exists():
        WORK_ROOT.mkdir(parents=True, exist_ok=True)
    marker = WORK_ROOT / ".netem-bench-owner"
    if not marker.exists():
        marker.write_text(OWNER + "\n", encoding="utf-8")
    elif marker.read_text(encoding="utf-8").strip() != OWNER:
        raise HarnessError(f"unexpected ownership marker in {WORK_ROOT}; refusing to continue")


def build_environment() -> dict:
    lscpu = run(["lscpu"], check=False, timeout=15).stdout
    parsed = {}
    wanted = {
        "Architecture": "architecture",
        "CPU(s)": "cpus",
        "Model name": "model_name",
        "Thread(s) per core": "threads_per_core",
        "Core(s) per socket": "cores_per_socket",
        "Socket(s)": "sockets",
        "NUMA node(s)": "numa_nodes",
        "Virtualization": "virtualization",
        "Hypervisor vendor": "hypervisor_vendor",
    }
    for line in lscpu.splitlines():
        if ":" not in line:
            continue
        key, value = line.split(":", 1)
        if key.strip() in wanted:
            parsed[wanted[key.strip()]] = value.strip()
    os_release = {}
    try:
        for line in Path("/etc/os-release").read_text(encoding="utf-8").splitlines():
            if "=" in line:
                key, value = line.split("=", 1)
                os_release[key] = value.strip().strip('"')
    except OSError:
        pass
    meminfo = {}
    try:
        for line in Path("/proc/meminfo").read_text(encoding="utf-8").splitlines():
            key, _, value = line.partition(":")
            if key in ("MemTotal", "MemFree", "MemAvailable", "Buffers", "Cached", "SwapTotal", "SwapFree"):
                meminfo[key] = value.strip()
    except OSError:
        pass
    uname = os.uname()
    sysctls = {}
    for name, relpath in {
        "net.core.rmem_max": "net/core/rmem_max",
        "net.core.wmem_max": "net/core/wmem_max",
        "net.core.netdev_max_backlog": "net/core/netdev_max_backlog",
        "net.ipv4.ip_local_port_range": "net/ipv4/ip_local_port_range",
    }.items():
        try:
            sysctls[name] = Path("/proc/sys", relpath).read_text(encoding="utf-8").strip()
        except OSError:
            sysctls[name] = None
    ip_v = run(["ip", "-V"], check=False, timeout=10)
    tc_v = run(["tc", "-V"], check=False, timeout=10)
    return {
        "collected_at_utc": utc_now(),
        "hostname": socket.gethostname(),
        "uname": {"system": uname.sysname, "node": uname.nodename, "release": uname.release, "version": uname.version, "machine": uname.machine},
        "os_release": os_release,
        "python_version": sys.version.split()[0],
        "lscpu_text": lscpu,
        "lscpu_parsed": parsed,
        "meminfo": meminfo,
        "loadavg_at_start": list(os.getloadavg()),
        "clk_tck": CLK_TCK,
        "page_size": os.sysconf("SC_PAGE_SIZE"),
        "uid": os.geteuid(),
        "sysctls": sysctls,
        "tool_versions": {"ip": (ip_v.stdout + ip_v.stderr).strip(), "tc": (tc_v.stdout + tc_v.stderr).strip()},
    }


def write_environment(environment: dict) -> None:
    write_json(RESULTS_DIR / "environment.json", environment)
    edir = RESULTS_DIR / "environment"
    edir.mkdir(parents=True, exist_ok=True)
    (edir / "lscpu.txt").write_text(environment["lscpu_text"], encoding="utf-8")
    for src, dst in (("/proc/meminfo", "meminfo.txt"), ("/etc/os-release", "os-release.txt")):
        try:
            (edir / dst).write_text(Path(src).read_text(encoding="utf-8"), encoding="utf-8")
        except OSError:
            pass


def parse_proc_stat_text(text: str) -> tuple[str, list[str]]:
    lp = text.find("(")
    rp = text.rfind(")")
    if lp < 0 or rp <= lp:
        raise HarnessError("cannot parse /proc/<pid>/stat")
    comm = text[lp + 1:rp]
    fields = text[rp + 2:].split()
    if len(fields) < 22:
        raise HarnessError("short /proc/<pid>/stat")
    return comm, fields


def read_proc_group(pid: int) -> dict:
    stat_path = Path(f"/proc/{pid}/stat")
    raw = stat_path.read_text(encoding="utf-8").strip()
    comm, f = parse_proc_stat_text(raw)
    main = {
        "comm": comm,
        "state": f[0],
        "ppid": int(f[1]),
        "utime_ticks": int(f[11]),
        "stime_ticks": int(f[12]),
        "num_threads": int(f[17]),
        "starttime_ticks": int(f[19]),
        "rss_pages": int(f[21]),
        "raw": raw,
    }
    fields = {}
    for line in Path(f"/proc/{pid}/status").read_text(encoding="utf-8").splitlines():
        if ":" not in line:
            continue
        k, v = line.split(":", 1)
        v = v.strip()
        if k in ("Name", "State", "Threads", "VmPeak", "VmSize", "VmHWM", "VmRSS", "RssAnon", "RssFile", "RssShmem", "VmSwap"):
            fields[k] = v
    status = {}
    if "Name" in fields:
        status["name"] = fields["Name"]
    if "Threads" in fields:
        status["threads"] = int(fields["Threads"].split()[0])
    for k, outkey in (("VmRSS", "vm_rss_bytes"), ("VmHWM", "vm_hwm_bytes"), ("VmSize", "vm_size_bytes"), ("VmPeak", "vm_peak_bytes")):
        if k in fields:
            status[outkey] = int(fields[k].split()[0]) * 1024
    tasks_cpu = 0
    sched_runtime = 0
    sched_wait = 0
    task_count = 0
    sched_count = 0
    missing = 0
    tasks = []
    for task_dir in sorted(Path(f"/proc/{pid}/task").iterdir()):
        task_count += 1
        task_ticks = None
        task_runtime_ns = None
        task_wait_ns = None
        try:
            _, tf = parse_proc_stat_text((task_dir / "stat").read_text(encoding="utf-8"))
            task_ticks = int(tf[11]) + int(tf[12])
            tasks_cpu += task_ticks
        except (FileNotFoundError, ProcessLookupError):
            missing += 1
        try:
            parts = (task_dir / "schedstat").read_text(encoding="utf-8").split()
            task_runtime_ns = int(parts[0])
            task_wait_ns = int(parts[1])
            sched_runtime += task_runtime_ns
            sched_wait += task_wait_ns
            sched_count += 1
        except (FileNotFoundError, ProcessLookupError):
            pass
        try:
            comm = (task_dir / "comm").read_text(encoding="utf-8").strip()
        except OSError:
            comm = ""
        tasks.append({"tid": int(task_dir.name), "comm": comm, "cpu_ticks": task_ticks, "schedstat_runtime_ns": task_runtime_ns, "schedstat_wait_ns": task_wait_ns})
    return {
        "pid": pid,
        "stat": main,
        "cpu_ticks_total": main["utime_ticks"] + main["stime_ticks"],
        "task_stats": {
            "task_count": task_count,
            "cpu_ticks_sum": tasks_cpu,
            "schedstat_runtime_ns": sched_runtime,
            "schedstat_wait_ns": sched_wait,
            "schedstat_tasks": sched_count,
            "missing": missing,
            "tasks": tasks,
        },
        "status": status,
    }


def as_int(value) -> int:
    if isinstance(value, bool):
        return int(value)
    if isinstance(value, (int, float)):
        return int(value)
    if isinstance(value, str):
        try:
            return int(value)
        except ValueError:
            return 0
    return 0


def find_netem_root(qdisc_json) -> dict | None:
    for entry in qdisc_json:
        if isinstance(entry, dict) and entry.get("kind") == "netem":
            return entry
    return None


def netem_root(qdisc_json) -> dict:
    root = find_netem_root(qdisc_json)
    if root is None:
        raise HarnessError("no netem qdisc found in tc -j output: " + json.dumps(qdisc_json)[:2000])
    return root


def read_netns_snmp(pid: int) -> dict:
    """Per-netns UDP/IP counters from proc/<pid>/net (the process's namespace)."""
    result = {}
    for filename, wanted in (("snmp", ("Udp", "Ip")), ("netstat", ("IpExt",))):
        try:
            lines = Path(f"/proc/{pid}/net/{filename}").read_text(encoding="utf-8").splitlines()
        except OSError as exc:
            result.setdefault("errors", []).append(f"{filename}: {exc}")
            continue
        for i in range(0, len(lines) - 1, 2):
            header = lines[i]
            name = header.split(":", 1)[0].strip()
            if name not in wanted or ":" not in header:
                continue
            names = header.split(":", 1)[1].split()
            values = lines[i + 1].split(":", 1)[1].split()
            result[name] = {n: as_int(v) for n, v in zip(names, values)}
    for filename in ("udp", "udp6"):
        try:
            lines = Path(f"/proc/{pid}/net/{filename}").read_text(encoding="utf-8").splitlines()
        except OSError:
            continue
        rows = []
        for line in lines[1:]:
            cols = line.split()
            if len(cols) < 13:
                continue
            try:
                txq, rxq = (int(x, 16) for x in cols[4].split(":", 1))
                rows.append({
                    "local": cols[1], "remote": cols[2], "state": cols[3],
                    "tx_queue": txq, "rx_queue": rxq, "inode": cols[9], "drops": as_int(cols[12]),
                })
            except (ValueError, IndexError):
                continue
        result[filename + "_sockets"] = rows
    return result


def capture_snapshot(tag: str, out_dir: Path, client_pid: int, server_pid: int) -> dict:
    snap_dir = out_dir / "snapshots"
    snap_dir.mkdir(parents=True, exist_ok=True)
    snapshot = {"tag": tag, "utc": utc_now(), "clk_tck": CLK_TCK, "qdisc": {}, "netns": {}}
    for who, pid in (("client", client_pid), ("server", server_pid)):
        snapshot[who] = read_proc_group(pid)
        snapshot["netns"][who] = read_netns_snmp(pid)
    for side, ns, dev in SIDES:
        qj = run_ns(ns, ["tc", "-j", "-s", "qdisc", "show", "dev", dev], timeout=15)
        qt = run_ns(ns, ["tc", "-s", "qdisc", "show", "dev", dev], timeout=15)
        (snap_dir / f"{tag}-{side}-qdisc.json").write_text(qj.stdout, encoding="utf-8")
        (snap_dir / f"{tag}-{side}-qdisc.txt").write_text(qt.stdout, encoding="utf-8")
        parsed = json.loads(qj.stdout)
        netem = find_netem_root(parsed)
        root = netem if netem is not None else (parsed[0] if parsed else {})
        snapshot["qdisc"][side] = {
            "ns": ns,
            "dev": dev,
            "has_netem": netem is not None,
            "kind": root.get("kind"),
            "handle": root.get("handle"),
            "parent": root.get("parent"),
            "root": root.get("root"),
            "options": root.get("options"),
            "bytes": as_int(root.get("bytes")),
            "packets": as_int(root.get("packets")),
            "drops": as_int(root.get("drops")),
            "overlimits": as_int(root.get("overlimits")),
            "requeues": as_int(root.get("requeues")),
            "backlog": as_int(root.get("backlog")),
            "qlen": as_int(root.get("qlen")),
            "raw_text": qt.stdout,
        }
    write_json(snap_dir / f"{tag}.json", snapshot)
    return snapshot


def load_metrics(report: dict) -> dict:
    m = report["measurement"]
    r = m["rtt_ms"]
    return {
        "sent": m["sent"],
        "unique_echoes": m["unique_echoes"],
        "missing_echoes": m["missing_echoes"],
        "duplicate_echoes": m["duplicate_echoes"],
        "invalid_replies": m["invalid_replies"],
        "invalid_replies_by_reason": m.get("invalid_replies_by_reason"),
        "echo_loss_fraction": m["echo_loss_fraction"],
        "echo_goodput_mbps": m["echo_goodput_mbps"],
        "echo_goodput_mb_s": m["echo_goodput_mb_s"],
        "echo_payload_bytes": m["echo_payload_bytes"],
        "echo_payload_gb": m["echo_payload_gb"],
        "offered_mbps": m["offered_mbps"],
        "actual_pps": m["actual_pps"],
        "elapsed_seconds": m["elapsed_seconds"],
        "rtt_ms_min": r.get("min"),
        "rtt_ms_mean": r.get("mean"),
        "rtt_ms_p50": r.get("p50"),
        "rtt_ms_p95": r.get("p95"),
        "rtt_ms_p99": r.get("p99"),
        "rtt_ms_max": r.get("max"),
        "rtt_samples": r.get("samples"),
    }


def flat_metrics(report: dict, begin: dict, end: dict) -> dict:
    metrics = load_metrics(report)
    m = report["measurement"]
    clk = begin["clk_tck"]
    client_cpu_ticks = end["client"]["cpu_ticks_total"] - begin["client"]["cpu_ticks_total"]
    server_cpu_ticks = end["server"]["cpu_ticks_total"] - begin["server"]["cpu_ticks_total"]
    client_cpu_s = client_cpu_ticks / clk
    server_cpu_s = server_cpu_ticks / clk
    total_cpu_s = client_cpu_s + server_cpu_s
    client_task_ticks = end["client"]["task_stats"]["cpu_ticks_sum"] - begin["client"]["task_stats"]["cpu_ticks_sum"]
    server_task_ticks = end["server"]["task_stats"]["cpu_ticks_sum"] - begin["server"]["task_stats"]["cpu_ticks_sum"]
    client_sched_s = (end["client"]["task_stats"]["schedstat_runtime_ns"] - begin["client"]["task_stats"]["schedstat_runtime_ns"]) / 1e9
    server_sched_s = (end["server"]["task_stats"]["schedstat_runtime_ns"] - begin["server"]["task_stats"]["schedstat_runtime_ns"]) / 1e9
    total_sched_s = client_sched_s + server_sched_s
    gb = m.get("echo_payload_gb") or 0.0
    qdisc_delta = {}
    for side in ("client", "server"):
        b = begin["qdisc"][side]
        e = end["qdisc"][side]
        qdisc_delta[side] = {
            key: as_int(e.get(key)) - as_int(b.get(key))
            for key in ("bytes", "packets", "drops", "overlimits", "requeues")
        }
        qdisc_delta[side]["backlog_end"] = e.get("backlog")
        qdisc_delta[side]["qlen_end"] = e.get("qlen")
    qdrops = qdisc_delta["client"]["drops"] + qdisc_delta["server"]["drops"]
    qbytes = qdisc_delta["client"]["bytes"] + qdisc_delta["server"]["bytes"]
    qpackets = qdisc_delta["client"]["packets"] + qdisc_delta["server"]["packets"]
    netns_delta = {}
    for side in ("client", "server"):
        b_udp = begin.get("netns", {}).get(side, {}).get("Udp", {})
        e_udp = end.get("netns", {}).get(side, {}).get("Udp", {})
        b_ip = begin.get("netns", {}).get(side, {}).get("Ip", {})
        e_ip = end.get("netns", {}).get(side, {}).get("Ip", {})
        netns_delta[side] = {
            key: as_int(e_udp.get(key)) - as_int(b_udp.get(key))
            for key in ("InDatagrams", "NoPorts", "InErrors", "OutDatagrams", "RcvbufErrors", "SndbufErrors", "InCsumErrors")
        }
        netns_delta[side]["ip_in_discards"] = as_int(e_ip.get("InDiscards")) - as_int(b_ip.get("InDiscards"))
    client_rss = end["client"]["status"].get("vm_rss_bytes")
    server_rss = end["server"]["status"].get("vm_rss_bytes")
    client_hwm = end["client"]["status"].get("vm_hwm_bytes")
    server_hwm = end["server"]["status"].get("vm_hwm_bytes")
    metrics.update({
        "client_cpu_ticks_delta": client_cpu_ticks,
        "server_cpu_ticks_delta": server_cpu_ticks,
        "client_cpu_seconds": client_cpu_s,
        "server_cpu_seconds": server_cpu_s,
        "total_cpu_seconds": total_cpu_s,
        "cpu_seconds_per_gb": (total_cpu_s / gb) if gb > 0 else None,
        "client_task_cpu_ticks_sum_delta": client_task_ticks,
        "server_task_cpu_ticks_sum_delta": server_task_ticks,
        "client_schedstat_runtime_seconds": client_sched_s,
        "server_schedstat_runtime_seconds": server_sched_s,
        "total_schedstat_seconds": total_sched_s,
        "schedstat_seconds_per_gb": (total_sched_s / gb) if gb > 0 else None,
        "client_rss_bytes": client_rss,
        "server_rss_bytes": server_rss,
        "client_rss_mib": (client_rss / 1048576.0) if client_rss is not None else None,
        "server_rss_mib": (server_rss / 1048576.0) if server_rss is not None else None,
        "client_vmhwm_mib": (client_hwm / 1048576.0) if client_hwm is not None else None,
        "server_vmhwm_mib": (server_hwm / 1048576.0) if server_hwm is not None else None,
        "client_threads": end["client"]["status"].get("threads"),
        "server_threads": end["server"]["status"].get("threads"),
        "qdisc": qdisc_delta,
        "qdisc_drops_client": qdisc_delta["client"]["drops"],
        "qdisc_drops_server": qdisc_delta["server"]["drops"],
        "qdisc_drops_total": qdrops,
        "qdisc_bytes_total": qbytes,
        "qdisc_packets_total": qpackets,
        "qdisc_overlimits_total": qdisc_delta["client"]["overlimits"] + qdisc_delta["server"]["overlimits"],
        "client_qdisc_bytes": qdisc_delta["client"]["bytes"],
        "server_qdisc_bytes": qdisc_delta["server"]["bytes"],
        "netns_udp": netns_delta,
        "udp_rcvbuf_errors_client": netns_delta["client"]["RcvbufErrors"],
        "udp_rcvbuf_errors_server": netns_delta["server"]["RcvbufErrors"],
        "udp_in_errors_client": netns_delta["client"]["InErrors"],
        "udp_in_errors_server": netns_delta["server"]["InErrors"],
        "udp_in_datagrams_client": netns_delta["client"]["InDatagrams"],
        "udp_in_datagrams_server": netns_delta["server"]["InDatagrams"],
        "udp_out_datagrams_client": netns_delta["client"]["OutDatagrams"],
        "udp_out_datagrams_server": netns_delta["server"]["OutDatagrams"],
        "udp_sndbuf_errors_client": netns_delta["client"]["SndbufErrors"],
        "udp_sndbuf_errors_server": netns_delta["server"]["SndbufErrors"],
        "ip_in_discards_client": netns_delta["client"]["ip_in_discards"],
        "ip_in_discards_server": netns_delta["server"]["ip_in_discards"],
    })
    return metrics


AGG_METRICS = [
    "sent", "unique_echoes", "missing_echoes", "duplicate_echoes", "invalid_replies",
    "echo_loss_fraction", "echo_goodput_mbps", "echo_goodput_mb_s", "echo_payload_gb", "offered_mbps", "actual_pps", "elapsed_seconds",
    "rtt_ms_min", "rtt_ms_mean", "rtt_ms_p50", "rtt_ms_p95", "rtt_ms_p99", "rtt_ms_max",
    "client_cpu_ticks_delta", "server_cpu_ticks_delta", "client_cpu_seconds", "server_cpu_seconds", "total_cpu_seconds", "cpu_seconds_per_gb",
    "client_task_cpu_ticks_sum_delta", "server_task_cpu_ticks_sum_delta",
    "client_schedstat_runtime_seconds", "server_schedstat_runtime_seconds", "total_schedstat_seconds", "schedstat_seconds_per_gb",
    "client_rss_mib", "server_rss_mib", "client_vmhwm_mib", "server_vmhwm_mib", "client_threads", "server_threads",
    "qdisc_drops_client", "qdisc_drops_server", "qdisc_drops_total", "qdisc_bytes_total", "qdisc_packets_total", "qdisc_overlimits_total",
    "client_qdisc_bytes", "server_qdisc_bytes",
    "udp_rcvbuf_errors_client", "udp_rcvbuf_errors_server", "udp_in_errors_client", "udp_in_errors_server",
    "udp_in_datagrams_client", "udp_in_datagrams_server", "udp_out_datagrams_client", "udp_out_datagrams_server",
    "udp_sndbuf_errors_client", "udp_sndbuf_errors_server", "ip_in_discards_client", "ip_in_discards_server",
]


def aggregate_rounds(records: list[dict]) -> dict:
    values = {}
    medians = {}
    for key in AGG_METRICS:
        vals = []
        for record in records:
            v = record["metrics"].get(key)
            if isinstance(v, (int, float)) and not isinstance(v, bool):
                vals.append(v)
        values[key] = vals
        medians[key] = statistics.median(vals) if vals else None
    return {"n_rounds": len(records), "round_ids": [r["id"] for r in records], "medians": medians, "values": values}


def child_env() -> dict:
    env = os.environ.copy()
    for key in ("DOTNET_ROOT", "DOTNET_ROOT_X64"):
        env.pop(key, None)
    tmp = WORK_ROOT / "tmp"
    home = WORK_ROOT / "home"
    for d in (tmp, home):
        d.mkdir(parents=True, exist_ok=True)
    env.update({
        "HOME": str(home),
        "TMPDIR": str(tmp),
        "TMP": str(tmp),
        "TEMP": str(tmp),
        "XDG_CACHE_HOME": str(home / ".cache"),
        "XDG_CONFIG_HOME": str(home / ".config"),
        "XDG_DATA_HOME": str(home / ".local" / "share"),
        "DOTNET_EnableDiagnostics": "0",
        "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
        "DOTNET_NOLOGO": "1",
    })
    return env


class ResourceState:
    def __init__(self, path: Path):
        self.path = path
        self.data = None

    def create(self, initial: dict) -> None:
        if self.path.exists():
            raise HarnessError(f"state file already exists: {self.path}; refusing to overwrite")
        self.data = {
            "schema": "tsubasa-netem-state/1",
            "owner": OWNER,
            "run_started_utc": utc_now(),
            "initial": initial,
            "resources": {"netns_added": [], "veth_added": [], "qdisc_added": []},
        }
        self.save()

    def load(self) -> None:
        if not self.path.exists():
            raise HarnessError(f"state file not found: {self.path}")
        self.data = load_json(self.path)
        if self.data.get("owner") != OWNER:
            raise HarnessError("state file ownership mismatch; refusing to clean")

    def save(self) -> None:
        write_json(self.path, self.data)

    def mark(self, kind: str, value) -> None:
        bucket = self.data["resources"][kind]
        if value not in bucket:
            bucket.append(value)
        self.save()


class Child:
    def __init__(self, label: str, argv: list[str], proc: subprocess.Popen, log_file, log_path: Path):
        self.label = label
        self.argv = argv
        self.proc = proc
        self.log_file = log_file
        self.log_path = log_path
        self.exit_code = None
        self.forced = False
        self.stopped = False

    def tail(self, limit: int = 4000) -> str:
        try:
            return self.log_path.read_text(encoding="utf-8", errors="replace")[-limit:]
        except OSError:
            return ""

    def stop(self, timeout: float = 3.0) -> None:
        if self.stopped:
            return
        self.stopped = True
        proc = self.proc
        if proc.poll() is None:
            try:
                os.killpg(proc.pid, signal.SIGTERM)
            except ProcessLookupError:
                pass
            try:
                proc.wait(timeout=timeout)
            except subprocess.TimeoutExpired:
                self.forced = True
                try:
                    os.killpg(proc.pid, signal.SIGKILL)
                except ProcessLookupError:
                    pass
                try:
                    proc.wait(timeout=3.0)
                except subprocess.TimeoutExpired:
                    pass
        self.exit_code = proc.poll()
        try:
            self.log_file.close()
        except OSError:
            pass


def start_logged(label: str, argv: list[str], log_path: Path, env: dict) -> Child:
    log_path.parent.mkdir(parents=True, exist_ok=True)
    fh = open(log_path, "wb")
    try:
        proc = subprocess.Popen(
            argv, stdin=subprocess.DEVNULL, stdout=fh, stderr=subprocess.STDOUT,
            start_new_session=True, env=env, cwd=str(WORK_ROOT),
        )
    except Exception:
        fh.close()
        raise
    child = Child(label, argv, proc, fh, log_path)
    log(f"start {label} pid={proc.pid}: {fmt_cmd(argv)}")
    return child


def wait_for_log(child: Child, log_path: Path, marker: str, timeout: float) -> None:
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        text = log_path.read_text(encoding="utf-8", errors="replace") if log_path.exists() else ""
        rc = child.proc.poll()
        if marker in text:
            if rc is not None:
                raise HarnessError(f"{child.label} logged readiness marker but exited rc={rc}; log:\n{child.tail()}")
            return
        if rc is not None:
            raise HarnessError(f"{child.label} exited rc={rc} before marker {marker!r}; log:\n{child.tail()}")
        time.sleep(0.05)
    raise HarnessError(f"timeout after {timeout}s waiting for {child.label} marker {marker!r}; log:\n{child.tail()}")


def tunnel_commands(backend: str, paths: dict) -> tuple[list[str], list[str]]:
    if backend == "csharp":
        client = [str(paths["cli"]), "client", "--listen", APP_LISTEN, "--server", WIRE_LISTEN, "--password", PASSWORD]
        server = [str(paths["cli"]), "server", "--listen", WIRE_LISTEN, "--upstream", ECHO_LISTEN_LOCAL, "--password", PASSWORD]
        return client, server
    if backend == "go":
        client = [
            str(paths["go_client"]), "-listen", APP_LISTEN, "-server", WIRE_LISTEN, "-password", PASSWORD,
            "-mtu", "1200", "-window", "none", "-calibrate=false", "-pmtu=false",
            "-fec=false", "-harq=false", "-cc=false", "-obfs=false", "-look", "",
            "-transport", "udp", "-paths", "1", "-reorder=false", "-keepalive", "0",
            "-autotune", "0", "-report", "0",
        ]
        server = [
            str(paths["go_server"]), "-listen", WIRE_LISTEN, "-upstream", ECHO_LISTEN_LOCAL, "-password", PASSWORD,
            "-mtu", "1200", "-window", "none", "-fec=false", "-harq=false", "-cc=false",
            "-obfs=false", "-transport", "udp", "-reorder=false", "-workers", "1",
        ]
        return client, server
    raise HarnessError("unknown backend: " + backend)


def readiness_marker(backend: str) -> str:
    return "ready listen=" if backend == "csharp" else " | window "


def highlights(path: Path) -> list[str]:
    if not path.exists():
        return []
    needles = (" established ", "established ", "capabilities=", "ready listen=", " | window ")
    out = []
    for line in path.read_text(encoding="utf-8", errors="replace").splitlines():
        if any(n in line for n in needles):
            out.append(line[:500])
    return out[:12]


def stop_load_process(load_proc, timer, exit_codes: dict, forced: dict) -> None:
    if timer is not None:
        timer.cancel()
    if load_proc is None:
        return
    if load_proc.poll() is None:
        try:
            os.killpg(load_proc.pid, signal.SIGTERM)
        except ProcessLookupError:
            pass
        try:
            load_proc.wait(timeout=2.0)
        except subprocess.TimeoutExpired:
            forced["load"] = True
            try:
                os.killpg(load_proc.pid, signal.SIGKILL)
            except ProcessLookupError:
                pass
            try:
                load_proc.wait(timeout=3.0)
            except subprocess.TimeoutExpired:
                pass
    exit_codes["load"] = load_proc.poll()
    try:
        if load_proc.stdin:
            load_proc.stdin.close()
    except OSError:
        pass
    try:
        if load_proc.stdout:
            load_proc.stdout.close()
    except OSError:
        pass


def run_tunnel_case(backend: str, case_id: str, out_dir: Path, params: dict, paths: dict, env: dict) -> dict:
    out_dir.mkdir(parents=True, exist_ok=False)
    started_at = utc_now()
    log(f"[{case_id}] start backend={backend} payload={params['payload_bytes']} pps={params['pps']} duration={params['duration_seconds']}s")
    client_argv, server_argv = tunnel_commands(backend, paths)
    # Diagnostic-only runtime overrides for the measured C# client/server, never for
    # the load generator or echo helper (those must stay identical across backends).
    client_server_env = env
    if backend == "csharp" and CSHARP_ENV_OVERRIDES:
        client_server_env = dict(env)
        client_server_env.update(CSHARP_ENV_OVERRIDES)
    echo_argv = [str(paths["load"]), "echo", "--listen", ECHO_LISTEN_LOCAL]
    echo_child = server_child = client_child = None
    load_proc = None
    timer = None
    exit_codes = {}
    forced = {}
    killed_by_watchdog = False
    report = begin_snap = end_snap = None
    result_line = None
    try:
        echo_child = start_logged("echo", nsexec(NS_SERVER, echo_argv), out_dir / "echo.log", env)
        wait_for_log(echo_child, out_dir / "echo.log", "echo-ready", 10)
        server_child = start_logged("server", nsexec(NS_SERVER, server_argv), out_dir / "server.log", client_server_env)
        wait_for_log(server_child, out_dir / "server.log", readiness_marker(backend), 20)
        client_child = start_logged("client", nsexec(NS_CLIENT, client_argv), out_dir / "client.log", client_server_env)
        wait_for_log(client_child, out_dir / "client.log", readiness_marker(backend), 20)
        report_path = out_dir / "report.json"
        load_argv = [
            str(paths["load"]), "load", "--target", APP_LISTEN, "--report", str(report_path), "--label", case_id,
            "--payload-bytes", str(params["payload_bytes"]), "--pps", str(params["pps"]),
            "--warmup-seconds", number_text(params["warmup_seconds"]), "--settle-seconds", number_text(params["settle_seconds"]),
            "--duration-seconds", number_text(params["duration_seconds"]), "--drain-seconds", number_text(params["drain_seconds"]),
            "--phase-sync",
        ]
        load_log_path = out_dir / "load.log"
        with open(load_log_path, "w", encoding="utf-8") as load_log:
            load_proc = subprocess.Popen(
                nsexec(NS_CLIENT, load_argv), stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                text=True, bufsize=1, env=env, start_new_session=True, cwd=str(WORK_ROOT),
            )
            log(f"start load ns={NS_CLIENT} pid={load_proc.pid}: {fmt_cmd(load_argv)}")
            case_deadline = 30.0 + params["warmup_seconds"] + params["settle_seconds"] + params["duration_seconds"] + params["drain_seconds"]

            def watchdog():
                nonlocal killed_by_watchdog
                if load_proc.poll() is None:
                    killed_by_watchdog = True
                    try:
                        os.killpg(load_proc.pid, signal.SIGKILL)
                    except ProcessLookupError:
                        pass

            timer = threading.Timer(case_deadline, watchdog)
            timer.daemon = True
            timer.start()
            while True:
                line = load_proc.stdout.readline()
                if line == "":
                    break
                load_log.write(line)
                load_log.flush()
                stripped = line.rstrip("\r\n")
                if stripped.startswith("PHASE "):
                    log(f"[{case_id}] {stripped}")
                if stripped.startswith("PHASE measurement_begin"):
                    if begin_snap is not None:
                        raise HarnessError(f"{case_id}: duplicate measurement_begin")
                    begin_snap = capture_snapshot("begin", out_dir, client_child.proc.pid, server_child.proc.pid)
                    if load_proc.stdin is None:
                        raise HarnessError("load stdin pipe missing")
                    load_proc.stdin.write("GO\n")
                    load_proc.stdin.flush()
                elif stripped.startswith("PHASE drain_end"):
                    if end_snap is not None:
                        raise HarnessError(f"{case_id}: duplicate drain_end")
                    end_snap = capture_snapshot("end", out_dir, client_child.proc.pid, server_child.proc.pid)
                elif stripped.startswith("LOAD_RESULT "):
                    result_line = stripped
            rc_load = load_proc.wait(timeout=10)
            if killed_by_watchdog:
                raise HarnessError(f"{case_id}: load helper exceeded watchdog deadline {case_deadline}s")
            if rc_load != 0:
                raise HarnessError(f"{case_id}: load helper exited rc={rc_load}; see {load_log_path}")
            if begin_snap is None or end_snap is None:
                raise HarnessError(f"{case_id}: missing measurement snapshots")
            report = load_json(report_path)
            if report["measurement"]["invalid_replies"] != 0:
                raise HarnessError(f"{case_id}: invalid replies: {report['measurement']['invalid_replies_by_reason']}")
            if report["measurement"]["unique_echoes"] <= 0:
                raise HarnessError(f"{case_id}: zero valid echoes (path not working?)")
    finally:
        if timer is not None:
            timer.cancel()
        stop_load_process(load_proc, None, exit_codes, forced)
        for child, label in ((client_child, "client"), (server_child, "server"), (echo_child, "echo")):
            if child is not None:
                child.stop()
                exit_codes[label] = child.exit_code
                if child.forced:
                    forced[label] = True
    finished_at = utc_now()
    metrics = flat_metrics(report, begin_snap, end_snap)
    client_log = out_dir / "client.log"
    server_log = out_dir / "server.log"
    record = {
        "id": case_id,
        "backend": backend,
        "load_parameters": params,
        "load_argv": redact_argv(load_argv),
        "echo_argv": redact_argv(echo_argv),
        "client_argv": redact_argv(client_argv),
        "server_argv": redact_argv(server_argv),
        "started_at_utc": started_at,
        "finished_at_utc": finished_at,
        "exit_codes": exit_codes,
        "forced_kills": forced,
        "load_result_line": result_line,
        "paths": {
            "report": rel(out_dir / "report.json"),
            "load_log": rel(out_dir / "load.log"),
            "client_log": rel(client_log),
            "server_log": rel(server_log),
            "echo_log": rel(out_dir / "echo.log"),
            "begin_snapshot": rel(out_dir / "snapshots" / "begin.json"),
            "end_snapshot": rel(out_dir / "snapshots" / "end.json"),
            "begin_qdisc_client": rel(out_dir / "snapshots" / "begin-client-qdisc.txt"),
            "begin_qdisc_server": rel(out_dir / "snapshots" / "begin-server-qdisc.txt"),
            "end_qdisc_client": rel(out_dir / "snapshots" / "end-client-qdisc.txt"),
            "end_qdisc_server": rel(out_dir / "snapshots" / "end-server-qdisc.txt"),
        },
        "log_highlights": {
            "client": highlights(client_log),
            "server": highlights(server_log),
        },
        "metrics": metrics,
    }
    write_json(out_dir / "result.json", record)
    log(
        f"[{case_id}] done: echoes={metrics['unique_echoes']}/{metrics['sent']} "
        f"loss={metrics['echo_loss_fraction']:.4f} goodput={metrics['echo_goodput_mbps']:.4f} Mbit/s "
        f"rtt_p50={metrics['rtt_ms_p50']} ms cpu/gb={metrics['cpu_seconds_per_gb']} qdisc_drops={metrics['qdisc_drops_total']} "
        f"udp_rcvbuf_errors={metrics['udp_rcvbuf_errors_client']}/{metrics['udp_rcvbuf_errors_server']}"
    )
    return record


def run_raw_probe(case_id: str, out_dir: Path, params: dict, paths: dict, env: dict) -> dict:
    out_dir.mkdir(parents=True, exist_ok=False)
    started_at = utc_now()
    log(f"[{case_id}] raw client->server UDP echo probe, payload={params['payload_bytes']} pps={params['pps']}")
    echo_child = None
    echo_argv = [str(paths["load"]), "echo", "--listen", ECHO_LISTEN_PATH]
    exit_codes = {}
    forced = {}
    try:
        echo_child = start_logged("echo", nsexec(NS_SERVER, echo_argv), out_dir / "echo.log", env)
        wait_for_log(echo_child, out_dir / "echo.log", "echo-ready", 10)
        report_path = out_dir / "report.json"
        load_argv = [
            str(paths["load"]), "load", "--target", ECHO_LISTEN_PATH, "--report", str(report_path), "--label", case_id,
            "--payload-bytes", str(params["payload_bytes"]), "--pps", str(params["pps"]),
            "--warmup-seconds", number_text(params["warmup_seconds"]), "--settle-seconds", number_text(params["settle_seconds"]),
            "--duration-seconds", number_text(params["duration_seconds"]), "--drain-seconds", number_text(params["drain_seconds"]),
        ]
        total = 30.0 + params["warmup_seconds"] + params["settle_seconds"] + params["duration_seconds"] + params["drain_seconds"]
        cp = run(nsexec(NS_CLIENT, load_argv), timeout=total, env=env)
        load_log = out_dir / "load.log"
        load_log.write_text((cp.stdout or "") + (cp.stderr or ""), encoding="utf-8")
        report = load_json(report_path)
        if report["measurement"]["invalid_replies"] != 0:
            raise HarnessError(f"{case_id}: invalid replies in raw probe")
        metrics = load_metrics(report)
        exit_codes["load"] = cp.returncode
    finally:
        if echo_child is not None:
            echo_child.stop()
            exit_codes["echo"] = echo_child.exit_code
            if echo_child.forced:
                forced["echo"] = True
    record = {
        "id": case_id,
        "backend": "raw-echo-probe",
        "load_parameters": params,
        "echo_argv": redact_argv(echo_argv),
        "load_argv": redact_argv(load_argv),
        "started_at_utc": started_at,
        "finished_at_utc": utc_now(),
        "exit_codes": exit_codes,
        "forced_kills": forced,
        "paths": {"report": rel(out_dir / "report.json"), "load_log": rel(out_dir / "load.log"), "echo_log": rel(out_dir / "echo.log")},
        "metrics": metrics,
    }
    write_json(out_dir / "result.json", record)
    log(
        f"[{case_id}] done: echoes={metrics['unique_echoes']}/{metrics['sent']} loss={metrics['echo_loss_fraction']:.4f} "
        f"rtt_p50={metrics['rtt_ms_p50']} ms"
    )
    return record


def record_command(records: list, cp, argv) -> None:
    records.append({"utc": utc_now(), "argv": [str(a) for a in argv], "rc": cp.returncode, "stdout": cp.stdout, "stderr": cp.stderr})


def setup_namespaces(state: ResourceState, setup_records: list) -> None:
    steps = [
        ["ip", "netns", "add", NS_CLIENT],
        ["ip", "netns", "add", NS_SERVER],
        ["ip", "link", "add", VETH_CLIENT, "type", "veth", "peer", "name", VETH_SERVER],
        ["ip", "link", "set", VETH_CLIENT, "netns", NS_CLIENT],
        ["ip", "link", "set", VETH_SERVER, "netns", NS_SERVER],
    ]
    for argv in steps:
        cp = run(argv, timeout=20)
        record_command(setup_records, cp, argv)
        log("$ " + fmt_cmd(argv))
        if argv[:3] == ["ip", "netns", "add"]:
            state.mark("netns_added", argv[3])
        elif argv[:3] == ["ip", "link", "add"] and argv[3] == VETH_CLIENT:
            state.mark("veth_added", VETH_CLIENT)
            state.mark("veth_added", VETH_SERVER)
    ns_steps = [
        (NS_CLIENT, ["ip", "link", "set", "lo", "up"]),
        (NS_SERVER, ["ip", "link", "set", "lo", "up"]),
        (NS_CLIENT, ["ip", "addr", "add", f"{CLIENT_IP}/{PREFIX}", "dev", VETH_CLIENT]),
        (NS_SERVER, ["ip", "addr", "add", f"{SERVER_IP}/{PREFIX}", "dev", VETH_SERVER]),
        (NS_CLIENT, ["ip", "link", "set", VETH_CLIENT, "up"]),
        (NS_SERVER, ["ip", "link", "set", VETH_SERVER, "up"]),
    ]
    for ns, argv in ns_steps:
        full = nsexec(ns, argv)
        cp = run(full, timeout=20)
        record_command(setup_records, cp, full)
        log("$ " + fmt_cmd(full))
    # Connected-route sanity check without changing any global state.
    for ns, argv in ((NS_CLIENT, ["ip", "-brief", "addr", "show"]), (NS_SERVER, ["ip", "-brief", "addr", "show"])):
        full = nsexec(ns, argv)
        cp = run(full, timeout=15)
        record_command(setup_records, cp, full)


def apply_qdiscs(state: ResourceState, setup_records: list, preflight_dir: Path) -> dict:
    initial = {}
    for side, ns, dev in SIDES:
        argv = nsexec(ns, ["tc", "qdisc", "replace", "dev", dev, "root", "netem"] + NETEM_ARGS)
        cp = run(argv, timeout=20)
        record_command(setup_records, cp, argv)
        state.mark("qdisc_added", {"ns": ns, "dev": dev})
        log("$ " + fmt_cmd(argv))
    for side, ns, dev in SIDES:
        qj = run_ns(ns, ["tc", "-j", "-s", "qdisc", "show", "dev", dev], timeout=15)
        qt = run_ns(ns, ["tc", "-s", "qdisc", "show", "dev", dev], timeout=15)
        (preflight_dir / f"qdisc-{side}-initial.json").write_text(qj.stdout, encoding="utf-8")
        (preflight_dir / f"qdisc-{side}-initial.txt").write_text(qt.stdout, encoding="utf-8")
        parsed = json.loads(qj.stdout)
        root = netem_root(parsed)
        initial[side] = {
            "ns": ns,
            "dev": dev,
            "kind": root.get("kind"),
            "options": root.get("options"),
            "bytes": as_int(root.get("bytes")),
            "packets": as_int(root.get("packets")),
            "drops": as_int(root.get("drops")),
            "overlimits": as_int(root.get("overlimits")),
            "requeues": as_int(root.get("requeues")),
            "raw_text": qt.stdout,
            "json_file": rel(preflight_dir / f"qdisc-{side}-initial.json"),
            "text_file": rel(preflight_dir / f"qdisc-{side}-initial.txt"),
        }
        log(f"qdisc {ns}/{dev}: kind={root.get('kind')} options={json.dumps(root.get('options'), sort_keys=True)} text={qt.stdout.splitlines()[0] if qt.stdout.splitlines() else ''}")
    write_json(preflight_dir / "qdisc-initial.json", initial)
    return initial


def write_setup_files(preflight_dir: Path, setup_records: list) -> None:
    if not setup_records:
        return
    write_json(preflight_dir / "setup.json", setup_records)
    lines = []
    for rec in setup_records:
        lines.append("$ " + fmt_cmd(rec["argv"]))
        lines.append(f"rc={rec['rc']}")
        if rec.get("stdout"):
            lines.extend(rec["stdout"].rstrip().splitlines())
        if rec.get("stderr"):
            lines.extend(("[stderr] " + rec["stderr"].rstrip()).splitlines())
        lines.append("")
    (preflight_dir / "setup.txt").write_text("\n".join(lines) + "\n", encoding="utf-8")


def check_raw_probe(metrics: dict, label: str) -> None:
    if metrics["unique_echoes"] <= 0 or metrics["invalid_replies"] != 0:
        raise HarnessError(f"{label}: raw probe has no valid round trips or invalid replies")
    if metrics["rtt_ms_p50"] is None:
        raise HarnessError(f"{label}: raw probe has no RTT samples")


def check_tunnel_smoke(record: dict, with_netem: bool) -> None:
    m = record["metrics"]
    if m["unique_echoes"] <= 0 or m["invalid_replies"] != 0:
        raise HarnessError(f"{record['id']}: smoke has no valid round trips or invalid replies")
    if with_netem and (m["rtt_ms_p50"] is None or m["rtt_ms_p50"] < 80.0):
        raise HarnessError(f"{record['id']}: netem delay not reflected in smoke RTT p50={m['rtt_ms_p50']}")


def build_summary(environment: dict, build_info, binary_info: dict, preflight: dict, rounds: list[dict], short_rounds: list[dict], args, initial_qdisc: dict) -> dict:
    primary_agg = {}
    for backend in ("csharp", "go"):
        recs = [r for r in rounds if r["backend"] == backend]
        primary_agg[backend] = aggregate_rounds(recs)
    short_agg = {}
    for backend in ("csharp", "go"):
        recs = [r for r in short_rounds if r["backend"] == backend]
        if recs:
            short_agg[backend] = aggregate_rounds(recs)
    effective = {
        "payload_bytes": args.payload_bytes,
        "pps": args.pps,
        "warmup_seconds": args.warmup_seconds,
        "settle_seconds": args.settle_seconds,
        "duration_seconds": args.duration_seconds,
        "drain_seconds": args.drain_seconds,
    }
    short_config = dict(effective)
    short_config["payload_bytes"] = args.short_payload_bytes
    return {
        "schema": "tsubasa-netem-summary/1",
        "status": "completed",
        "generated_at_utc": utc_now(),
        "scope": {
            "claim": "plain v2 UDP echo-path baseline over a controlled veth + netem path on E2; C# CLI vs unmodified upstream Go CLI",
            "not_claimed": ["G1 streams pass", "G4/G5 pass", "M3 performance target met"],
            "goodput_definition": "unique valid echo application payload bytes (1200 B per echo) * 8 / first-send-to-last-send time, decimal Mbit/s; does not include tunnel headers, control traffic, or any stream framing.",
            "fragmentation": "At 1200 B app payload and MaxWire/MTU 1200, each direction carries two fragments (1159 B and 41 B app bytes; 1200 B and 82 B UDP payload) in a single DATA frame set, no retransmit. A successful echo needs all four wire datagrams to survive: 0.95^4 = 0.81450625 ideal. 1100 B fits in one frame per direction: 0.95^2 = 0.9025 ideal.",
            "cpu_definition": "sum of client and server process CPU seconds (utime+stime from /proc/<pid>/stat, CLK_TCK=100, 10 ms tick granularity) from the measurement_begin snapshot (just before GO) through drain_end (includes the ~drain_seconds wait after the last send, a small conservative overestimate), divided by echo payload decimal GB. schedstat runtime ns summed over tasks is a finer-grained cross-check.",
            "memory_definition": "VmRSS and VmHWM from /proc/<pid>/status at the end snapshot; not steady-state allocation rate, GC rate, or retained memory.",
        },
        "build_info": build_info,
        "binary_sha256": binary_info,
        "environment": environment,
        "config": {
            "topology": "two network namespaces joined by a veth pair; necessarily a single Linux host and shared CPU",
            "netns": {"client": NS_CLIENT, "server": NS_SERVER},
            "veth": {"client": VETH_CLIENT, "server": VETH_SERVER},
            "addresses": {"client": f"{CLIENT_IP}/{PREFIX}", "server": f"{SERVER_IP}/{PREFIX}"},
            "ports": {"client_app_listen": APP_LISTEN, "server_wire_listen": WIRE_LISTEN, "echo": ECHO_LISTEN_LOCAL},
            "netem": {
                "applied_to": [f"{VETH_CLIENT}@{NS_CLIENT} egress", f"{VETH_SERVER}@{NS_SERVER} egress"],
                "args": NETEM_ARGS,
                "delay_ms_each_direction": 60,
                "loss_percent_each_direction": 5,
                "rate_mbit_each_direction": 100,
                "limit_packets": 1000,
                "expected_symmetric_rtt_ms": 120,
                "initial_qdisc": initial_qdisc,
            },
            "measured_parameters": effective,
            "smoke_parameters": SMOKE,
            "raw_probe_parameters": RAW_PROBE,
            "primary_round_order": [r["id"] for r in rounds],
            "primary_backend_order": [r["backend"] for r in rounds],
            "primary_rounds_per_backend": args.rounds,
            "secondary_1100_payload": {"executed": bool(short_rounds), "payload_bytes": args.short_payload_bytes, "rounds_per_backend": args.short_rounds, "round_order": [r["id"] for r in short_rounds], "parameters": short_config},
            "password_note": "PASSWORD is generated per run (or read from TSUBASA_TEST_PASSWORD); command lines are redacted in summaries and logs.",
            "csharp_runtime_env": getattr(args, "csharp_env", ""),
            "child_environment": {"DOTNET_EnableDiagnostics": "0", "DOTNET_CLI_TELEMETRY_OPTOUT": "1", "DOTNET_NOLOGO": "1", "HOME": str(WORK_ROOT / "home"), "TMPDIR": str(WORK_ROOT / "tmp")},
        },
        "backend_notes": {
            "csharp": {
                "product": "repository at measured source state; commit=" + str((build_info or {}).get("repo_commit", "unknown")),
                "flags": "CLI client/server with only --listen/--server/--upstream/--password; defaults leave caps=0x0, FEC off, obfs off (no calibration/pacing switches on the plain UDP path)",
                "negotiated_caps_hex": "0x0",
                "caps_evidence": "startup logs: capabilities=0x0; client established line: caps=0x0",
            },
            "go": {
                "product": "unmodified upstream Go CLI at commit 808c8d6b231d4e1fc29f75843717d72ce63227ff (no local patches)",
                "flags": "window none, calibrate=false, pmtu=false, fec=false, harq=false, cc=false, obfs=false, look empty, transport udp, paths 1, reorder=false, keepalive 0, autotune 0, report 0, mtu 1200, workers 1; server idle default, keepalive N/A",
                "advertised_client_caps": "CapPQ|CapStream|CapDatagram = 0x19 (crypto/crypto.go:107,112,117,134; relay/pq.go:122)",
                "advertised_server_caps": "CapPQ = 0x1 (relay/peers.go:176-180 masks CapStream|CapDatagram when Streams=false)",
                "negotiated_caps_expected_hex": "0x1 (CapPQ)",
                "caps_note": "Go-to-Go performs the CapPQ post-quantum key-encapsulation upgrade before application data; C# negotiates caps=0. This is a product capability difference, not matched configuration. Stock upstream has no CLI/env switch to turn PQ off for the server; no patched Go secondary was built.",
                "caps_source_refs": ["crypto/crypto.go:102-134", "relay/peers.go:162-185", "relay/pq.go:107,122"],
            },
        },
        "preflight": preflight,
        "rounds": rounds,
        "aggregates": primary_agg,
        "secondary_1100_bytes": {
            "executed": bool(short_rounds),
            "payload_bytes": args.short_payload_bytes,
            "rounds": short_rounds,
            "aggregates": short_agg,
        },
        "cleanup_note": "Network namespace, veth, qdisc and child-process cleanup is recorded in cleanup.json / cleanup.txt; controller removes /tmp/tsubasa-netem after evidence collection.",
    }


def run_cmd_cleanup(actions: list, label: str, argv) -> subprocess.CompletedProcess | None:
    argv = [str(a) for a in argv]
    try:
        cp = run(argv, check=False, timeout=20)
    except Exception as exc:  # cleanup must keep going
        actions.append({"utc": utc_now(), "label": label, "argv": argv, "error": str(exc)})
        log(f"cleanup action failed: {label}: {exc}")
        return None
    actions.append({"utc": utc_now(), "label": label, "argv": argv, "rc": cp.returncode, "stdout": cp.stdout[-4000:], "stderr": cp.stderr[-4000:]})
    if cp.returncode != 0:
        log(f"cleanup action rc={cp.returncode}: {label}: {fmt_cmd(argv)} stderr={cp.stderr.strip()[:500]}")
    return cp


def pids_in_netns(ns: str) -> list[int]:
    cp = run(["ip", "netns", "pids", ns], check=False, timeout=10)
    pids = []
    for token in cp.stdout.split():
        if token.isdigit():
            pids.append(int(token))
    return sorted(set(pids))


def scan_bench_processes() -> list[dict]:
    ancestors = set()
    pid = os.getpid()
    while pid and pid not in ancestors:
        ancestors.add(pid)
        try:
            raw = Path(f"/proc/{pid}/stat").read_text(encoding="utf-8").strip()
            _, f = parse_proc_stat_text(raw)
            pid = int(f[1])
        except Exception:
            break
    found = []
    for entry in Path("/proc").iterdir():
        if not entry.name.isdigit():
            continue
        p = int(entry.name)
        if p in ancestors:
            continue
        try:
            raw = (entry / "cmdline").read_bytes()
        except OSError:
            continue
        if not raw:
            continue
        cmdline = " ".join(part.decode("utf-8", "replace") for part in raw.split(b"\0") if part)
        if "/tmp/tsubasa-netem/bin/" in cmdline:
            try:
                comm = (entry / "comm").read_text(encoding="utf-8", errors="replace").strip()
            except OSError:
                comm = ""
            found.append({"pid": p, "comm": comm, "cmdline": cmdline[:400]})
    return found


def cleanup_resources(state: ResourceState, results_dir: Path) -> dict:
    actions = []
    resources = state.data.get("resources", {})
    ns_added = list(resources.get("netns_added", []))
    veth_added = list(resources.get("veth_added", []))
    qdisc_added = list(resources.get("qdisc_added", []))
    log("cleanup: begin; owned netns=" + json.dumps(ns_added) + " veth=" + json.dumps(veth_added))
    # Stop any process still inside a namespace we created (for crashes / signal paths).
    for ns in ns_added:
        if ns not in list_netns():
            continue
        pids = pids_in_netns(ns)
        actions.append({"utc": utc_now(), "label": f"find-pids-{ns}", "pids": pids})
        if pids:
            for pid in pids:
                try:
                    os.kill(pid, signal.SIGTERM)
                except ProcessLookupError:
                    pass
            deadline = time.monotonic() + 1.5
            while time.monotonic() < deadline and pids_in_netns(ns):
                time.sleep(0.1)
            remaining = pids_in_netns(ns)
            for pid in remaining:
                try:
                    os.kill(pid, signal.SIGKILL)
                except ProcessLookupError:
                    pass
            deadline = time.monotonic() + 1.5
            while time.monotonic() < deadline and pids_in_netns(ns):
                time.sleep(0.1)
            after = pids_in_netns(ns)
            actions.append({"utc": utc_now(), "label": f"kill-processes-{ns}", "term_pids": pids, "kill_pids": remaining, "remaining": after})
            if after:
                log(f"cleanup: processes still in {ns}: {after}")
    # Explicitly remove qdiscs while namespaces still exist.
    for entry in qdisc_added:
        ns, dev = entry["ns"], entry["dev"]
        if ns in list_netns():
            run_cmd_cleanup(actions, f"qdisc-del-{ns}-{dev}", nsexec(ns, ["tc", "qdisc", "del", "dev", dev, "root"]))
    # Delete only namespaces recorded as ours.
    current_ns = list_netns()
    for ns in ns_added:
        if ns in current_ns:
            run_cmd_cleanup(actions, f"netns-del-{ns}", ["ip", "netns", "del", ns])
    # Remove only host-level veths recorded as ours if any survived partial setup.
    links_now = host_links()
    for dev in veth_added:
        if dev in links_now:
            run_cmd_cleanup(actions, f"link-del-{dev}", ["ip", "link", "del", dev])
    # iproute2 may create /var/run/netns as a tmpfs mount when it was absent;
    # unmount and remove it only if it is empty and this run created it.
    initial = state.data.get("initial", {})
    netns_dir = Path("/var/run/netns")
    if ns_added and not initial.get("netns_run_dir_existed", False) and netns_dir.exists():
        try:
            remaining_entries = sorted(p.name for p in netns_dir.iterdir())
        except OSError as exc:
            remaining_entries = None
            actions.append({"utc": utc_now(), "label": "list-/var/run/netns", "rc": 1, "stdout": "", "stderr": str(exc)})
        if remaining_entries == []:
            # os.path.ismount is unreliable here: /run and /run/netns can share
            # the same tmpfs superblock, so ask umount directly (it is a no-op
            # failure when nothing is mounted; rmdir below will surface that).
            run_cmd_cleanup(actions, "umount-/var/run/netns", ["umount", str(netns_dir)])
            try:
                os.rmdir(str(netns_dir))
                actions.append({"utc": utc_now(), "label": "rmdir-/var/run/netns", "rc": 0, "stdout": "", "stderr": ""})
            except OSError as exc:
                actions.append({"utc": utc_now(), "label": "rmdir-/var/run/netns", "rc": 1, "stdout": "", "stderr": str(exc)})
        elif remaining_entries is not None:
            actions.append({"utc": utc_now(), "label": "skip-remove-/var/run/netns-not-empty", "entries": remaining_entries})
    # Verification after all cleanup actions.
    ns_after = list_netns()
    links_after = host_links()
    processes = scan_bench_processes()
    checks = [
        {"name": "owned_netns_absent", "passed": not (set(ns_added) & ns_after), "observed_netns": sorted(ns_after)},
        {"name": "owned_veth_absent", "passed": not (set(veth_added) & links_after), "observed_links": sorted(links_after)},
        {"name": "benchmark_processes_absent", "passed": len(processes) == 0, "observed": processes},
    ]
    if ns_added and not initial.get("netns_run_dir_existed", False):
        checks.append({"name": "netns_run_dir_absent", "passed": not Path("/var/run/netns").exists(), "observed": Path("/var/run/netns").exists()})
    verified = all(c["passed"] for c in checks)
    cleanup_result = {
        "schema": "tsubasa-netem-cleanup/1",
        "verified_at_utc": utc_now(),
        "verified": verified,
        "actions": actions,
        "checks": checks,
        "note": "/tmp/tsubasa-netem itself is removed by the controller after evidence is collected; this file is collected before that removal.",
    }
    # Human-readable verification with exact commands and outputs.
    text = []
    text.append("cleanup verified=" + ("true" if verified else "false") + " at " + cleanup_result["verified_at_utc"])
    for check in checks:
        text.append(f"CHECK {check['name']}: {'PASS' if check['passed'] else 'FAIL'} observed={json.dumps(check.get('observed', check.get('observed_netns', check.get('observed_links'))), ensure_ascii=False)}")
    text.append("")
    text.append("== ip netns list ==")
    cp = run(["ip", "netns", "list"], check=False, timeout=10)
    text.append((cp.stdout.strip() or "(empty)"))
    text.append(f"rc={cp.returncode}")
    text.append("== ip -o link show ==")
    cp = run(["ip", "-o", "link", "show"], check=False, timeout=10)
    text.extend(cp.stdout.rstrip().splitlines() or ["(empty)"])
    text.append(f"rc={cp.returncode}")
    text.append("== ls -ld /var/run/netns ==")
    cp = run(["ls", "-ld", "/var/run/netns"], check=False, timeout=10)
    text.append((cp.stdout + cp.stderr).strip() or "(empty)")
    text.append(f"rc={cp.returncode}")
    text.append("== benchmark processes left (cmdline contains /tmp/tsubasa-netem/bin/) ==")
    text.append(json.dumps(processes, ensure_ascii=False))
    text.append("== cleanup actions ==")
    for act in actions:
        if "argv" in act:
            text.append(f"rc={act.get('rc', 'error')} $ " + fmt_cmd(act["argv"]) + (f"  # {act['label']}" if act.get("error") else ""))
            if act.get("error"):
                text.append("error: " + act["error"])
        else:
            text.append(json.dumps(act, ensure_ascii=False))
    write_json(results_dir / "cleanup.json", cleanup_result)
    (results_dir / "cleanup.txt").write_text("\n".join(text) + "\n", encoding="utf-8")
    if "cleanup" in state.data:
        # Keep a history, bounded to the last few cleanup passes.
        prev = state.data["cleanup"].get("previous", [])
        prev.append(state.data["cleanup"])
        state.data["cleanup"] = {"previous": prev[-3:], "last_verified": verified, "utc": cleanup_result["verified_at_utc"]}
    else:
        state.data["cleanup"] = {"last_verified": verified, "utc": cleanup_result["verified_at_utc"]}
    state.save()
    log(f"cleanup: verified={verified} checks={[(c['name'], c['passed']) for c in checks]}")
    return cleanup_result


def install_signal_handlers() -> None:
    def handler(signum, frame):
        global CLEANUP_ACTIVE
        if CLEANUP_ACTIVE:
            log(f"received signal {signum} during cleanup; ignoring")
            return
        raise CleanupRequested(f"received signal {signum}")

    for sig in (signal.SIGTERM, signal.SIGINT, signal.SIGHUP):
        signal.signal(sig, handler)


def cleanup_only(args) -> int:
    global HARNESS_LOG
    results_dir = Path(args.results_dir)
    results_dir.mkdir(parents=True, exist_ok=True)
    marker = WORK_ROOT / ".netem-bench-owner"
    if not marker.exists() or marker.read_text(encoding="utf-8").strip() != OWNER:
        print("cleanup-only: ownership marker absent or wrong; refusing", flush=True)
        return 1
    if os.geteuid() != 0:
        print("cleanup-only: must run as root (use sudo -n)", flush=True)
        return 1
    HARNESS_LOG = open(results_dir / "cleanup-only.log", "a", encoding="utf-8", buffering=1)

    def cleanup_signal(signum, frame):
        log(f"cleanup-only: signal {signum} ignored while cleaning")

    for sig in (signal.SIGTERM, signal.SIGINT, signal.SIGHUP):
        signal.signal(sig, cleanup_signal)
    state_path = WORK_ROOT / "state.json"
    try:
        if not state_path.exists():
            log("cleanup-only: no state.json; no harness-created network resources recorded")
            return 0
        state = ResourceState(state_path)
        try:
            state.load()
        except HarnessError as exc:
            log("cleanup-only: " + str(exc))
            return 1
        result = cleanup_resources(state, results_dir)
        return 0 if result["verified"] else 1
    finally:
        if HARNESS_LOG is not None:
            HARNESS_LOG.close()
            HARNESS_LOG = None


def parse_args(argv=None):
    p = argparse.ArgumentParser(description="TsubasaSharp netem E2 baseline harness")
    p.add_argument("--results-dir", default=str(DEFAULT_RESULTS))
    p.add_argument("--binary-dir", default=str(DEFAULT_BINARY_DIR))
    p.add_argument("--rounds", type=int, default=3, help="rounds per backend (alternating, starting with csharp)")
    p.add_argument("--payload-bytes", type=int, default=1200)
    p.add_argument("--pps", type=int, default=8000)
    p.add_argument("--warmup-seconds", type=float, default=2.0)
    p.add_argument("--settle-seconds", type=float, default=1.0)
    p.add_argument("--duration-seconds", type=float, default=10.0)
    p.add_argument("--drain-seconds", type=float, default=2.0)
    p.add_argument("--short-rounds", type=int, default=0, help="optional extra rounds per backend at --short-payload-bytes (0 = skip)")
    p.add_argument("--short-payload-bytes", type=int, default=1100)
    p.add_argument("--cleanup-only", action="store_true")
    p.add_argument("--csharp-env", default="", help="diagnostic KEY=VALUE tokens applied only to the C# tunnel client/server (not load or echo)")
    return p.parse_args(argv)


def main(argv=None) -> int:
    global RESULTS_DIR, HARNESS_LOG, CLEANUP_ACTIVE, CSHARP_ENV_OVERRIDES
    args = parse_args(argv)
    CSHARP_ENV_OVERRIDES = {}
    for token in args.csharp_env.split():
        key, sep, value = token.partition("=")
        if not sep or not key.startswith("DOTNET_") or not value:
            print(f"invalid --csharp-env token: {token!r}", file=sys.stderr, flush=True)
            return 2
        CSHARP_ENV_OVERRIDES[key] = value
    if args.cleanup_only:
        return cleanup_only(args)
    ensure_work_root_marker()
    if os.geteuid() != 0:
        print("netem_bench.py must run as root (sudo -n); no changes made", file=sys.stderr, flush=True)
        return 1
    results_dir = Path(args.results_dir)
    if results_dir.exists() and any(results_dir.iterdir()):
        print(f"results directory not empty: {results_dir}; refusing to mix runs", file=sys.stderr, flush=True)
        return 1
    results_dir.mkdir(parents=True, exist_ok=True)
    RESULTS_DIR = results_dir
    HARNESS_LOG = open(results_dir / "harness.log", "a", encoding="utf-8", buffering=1)
    state = None
    setup_records = []
    summary_holder = {}
    preflight = {}
    rounds = []
    short_rounds = []
    install_signal_handlers()

    def finish_failure(exc: BaseException) -> None:
        try:
            write_json(results_dir / "failure.json", {"schema": "tsubasa-netem-failure/1", "utc": utc_now(), "error": str(exc), "traceback": traceback.format_exc()})
        except Exception:
            pass
        log("FAILED: " + str(exc))

    exit_code = 1
    cleanup_result = None
    try:
        env_snapshot = build_environment()
        write_environment(env_snapshot)
        build_info = load_json(WORK_ROOT / "build-info.json") if (WORK_ROOT / "build-info.json").exists() else None
        if build_info is not None:
            write_json(results_dir / "build-info.json", build_info)

        binary_dir = Path(args.binary_dir)
        paths = {
            "cli": binary_dir / "cli" / "TsubasaSharp.Cli",
            "load": binary_dir / "netembench" / "TsubasaSharp.NetemBench",
            "go_client": binary_dir / "go" / "tsubasa-client",
            "go_server": binary_dir / "go" / "tsubasa-server",
        }
        missing = [str(p) for p in paths.values() if not p.is_file() or not os.access(p, os.X_OK)]
        if missing:
            raise HarnessError("missing/non-executable benchmark binaries: " + ", ".join(missing))
        binary_info = {name: {"path": str(p), "sha256": sha256_file(p), "bytes": p.stat().st_size} for name, p in paths.items()}
        write_json(results_dir / "binary-sha256.json", binary_info)

        existing_ns = list_netns()
        existing_links = host_links()
        if existing_ns & {NS_CLIENT, NS_SERVER}:
            raise HarnessError("namespace name collision: " + ", ".join(sorted(existing_ns & {NS_CLIENT, NS_SERVER})))
        if existing_links & {VETH_CLIENT, VETH_SERVER}:
            raise HarnessError("veth name collision: " + ", ".join(sorted(existing_links & {VETH_CLIENT, VETH_SERVER})))
        initial = {
            "netns_run_dir_existed": Path("/var/run/netns").exists(),
            "netns_names": sorted(existing_ns),
            "host_links": sorted(existing_links),
        }
        state = ResourceState(WORK_ROOT / "state.json")
        state.create(initial)
        preflight_dir = results_dir / "preflight"
        preflight_dir.mkdir(parents=True, exist_ok=True)
        child_env_dict = child_env()

        log("== setup netns/veth ==")
        setup_namespaces(state, setup_records)
        log("== preflight: no-netem raw and tunnel smoke ==")
        raw_no_netem = run_raw_probe("raw-no-netem", preflight_dir / "raw-no-netem", RAW_PROBE, paths, child_env_dict)
        check_raw_probe(raw_no_netem["metrics"], "raw-no-netem")
        if raw_no_netem["metrics"]["rtt_ms_p50"] is not None and raw_no_netem["metrics"]["rtt_ms_p50"] > 50.0:
            raise HarnessError(f"pre-netem raw RTT unexpectedly high: {raw_no_netem['metrics']['rtt_ms_p50']} ms")
        tunnel_no_netem = run_tunnel_case("csharp", "tunnel-no-netem-csharp", preflight_dir / "tunnel-no-netem-csharp", SMOKE, paths, child_env_dict)
        check_tunnel_smoke(tunnel_no_netem, with_netem=False)

        log("== apply netem on both veth egress sides ==")
        initial_qdisc = apply_qdiscs(state, setup_records, preflight_dir)
        log("== preflight: netem raw and smoke ==")
        raw_netem = run_raw_probe("raw-netem", preflight_dir / "raw-netem", RAW_PROBE, paths, child_env_dict)
        check_raw_probe(raw_netem["metrics"], "raw-netem")
        if raw_netem["metrics"]["rtt_ms_p50"] is None or not (100.0 <= raw_netem["metrics"]["rtt_ms_p50"] <= 300.0):
            raise HarnessError(f"netem not reflected in raw RTT p50={raw_netem['metrics']['rtt_ms_p50']} (expected ~120 ms)")
        smoke_csharp = run_tunnel_case("csharp", "smoke-csharp", preflight_dir / "smoke-csharp", SMOKE, paths, child_env_dict)
        check_tunnel_smoke(smoke_csharp, with_netem=True)
        smoke_go = run_tunnel_case("go", "smoke-go", preflight_dir / "smoke-go", SMOKE, paths, child_env_dict)
        check_tunnel_smoke(smoke_go, with_netem=True)
        preflight = {
            "raw_no_netem": raw_no_netem,
            "tunnel_no_netem_csharp": tunnel_no_netem,
            "raw_netem": raw_netem,
            "smoke_csharp": smoke_csharp,
            "smoke_go": smoke_go,
        }
        write_setup_files(preflight_dir, setup_records)
        write_json(preflight_dir / "summary.json", preflight)

        formal = {
            "payload_bytes": args.payload_bytes,
            "pps": args.pps,
            "warmup_seconds": args.warmup_seconds,
            "settle_seconds": args.settle_seconds,
            "duration_seconds": args.duration_seconds,
            "drain_seconds": args.drain_seconds,
        }
        log(f"== primary formal rounds: {args.rounds} per backend, alternating, params={json.dumps(formal)} ==")
        order = ["csharp" if i % 2 == 0 else "go" for i in range(args.rounds * 2)]
        for i, backend in enumerate(order, start=1):
            case_id = f"r{i:02d}-{backend}"
            rec = run_tunnel_case(backend, case_id, results_dir / "rounds" / case_id, formal, paths, child_env_dict)
            rounds.append(rec)
        if args.short_rounds > 0:
            short_params = dict(formal)
            short_params["payload_bytes"] = args.short_payload_bytes
            log(f"== secondary {args.short_payload_bytes}-byte rounds: {args.short_rounds} per backend ==")
            for i, backend in enumerate(["csharp" if j % 2 == 0 else "go" for j in range(args.short_rounds * 2)], start=1):
                case_id = f"s{i:02d}-{backend}-{args.short_payload_bytes}b"
                rec = run_tunnel_case(backend, case_id, results_dir / "rounds" / case_id, short_params, paths, child_env_dict)
                short_rounds.append(rec)
        summary = build_summary(env_snapshot, build_info, binary_info, preflight, rounds, short_rounds, args, initial_qdisc)
        summary_holder["summary"] = summary
        write_json(results_dir / "summary.json", summary)
        exit_code = 0
    except BaseException as exc:
        finish_failure(exc)
        exit_code = 1
    finally:
        if setup_records:
            try:
                write_setup_files(results_dir / "preflight", setup_records)
            except Exception:
                pass
        CLEANUP_ACTIVE = True
        try:
            if state is not None:
                cleanup_result = cleanup_resources(state, results_dir)
                if not cleanup_result["verified"]:
                    exit_code = 1
            else:
                cleanup_result = {"verified": False, "error": "state was not created; no cleanup needed/performed"}
        except BaseException as exc:
            try:
                failure = {"schema": "tsubasa-netem-cleanup-failure/1", "utc": utc_now(), "error": str(exc), "traceback": traceback.format_exc()}
                write_json(results_dir / "cleanup.json", failure)
                (results_dir / "cleanup.txt").write_text("CLEANUP FAILED: " + str(exc) + "\n" + traceback.format_exc(), encoding="utf-8")
            except Exception:
                pass
            cleanup_result = {"verified": False, "error": str(exc)}
            exit_code = 1
        CLEANUP_ACTIVE = False
        if "summary" in summary_holder:
            summary_holder["summary"]["cleanup"] = {"verified": bool(cleanup_result and cleanup_result.get("verified")), "file": "cleanup.json"}
            if cleanup_result and not cleanup_result.get("verified"):
                summary_holder["summary"]["status"] = "completed_with_cleanup_failure"
            try:
                write_json(results_dir / "summary.json", summary_holder["summary"])
            except Exception:
                pass
        if HARNESS_LOG is not None:
            HARNESS_LOG.close()
            HARNESS_LOG = None
    return exit_code


if __name__ == "__main__":
    sys.exit(main())
