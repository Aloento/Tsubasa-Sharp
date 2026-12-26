"""Linux network namespaces, netem and forwarding counters for the parity bench.

Topology (all inside fresh, isolated namespaces):

    client ns (10.250.1.1) ==veth== router ns ==veth== server ns (10.250.2.2)

netem is applied to both router egress interfaces so delay/loss/reorder/rate
affect both directions equally.  Nothing here runs on Windows; callers must
check ``linux_preflight`` first.
"""

from __future__ import annotations

import os
import platform
import re
import secrets
import shutil
import subprocess
from typing import Sequence

CLIENT_IP = "10.250.1.1"
ROUTER_CLIENT_IP = "10.250.1.254"
ROUTER_SERVER_IP = "10.250.2.254"
SERVER_IP = "10.250.2.2"
TUN_SERVER_IP = "10.252.0.1"
TUN_CLIENT_IP = "10.252.0.2"
TUN_SERVER_ADDR = "10.252.0.1/24"
TUN_CLIENT_ADDR = "10.252.0.2/24"
TUN_SERVER_NAME = "pbtuns"
TUN_CLIENT_NAME = "pbtunc"


class LinuxEnvError(RuntimeError):
    pass


def run_cmd(argv: Sequence[str], *, check: bool = True, timeout: float = 30.0) -> subprocess.CompletedProcess:
    try:
        proc = subprocess.run(list(argv), capture_output=True, text=True, timeout=timeout)
    except (OSError, subprocess.TimeoutExpired) as exc:
        raise LinuxEnvError(f"command failed to run: {' '.join(argv)}: {exc}") from exc
    if check and proc.returncode != 0:
        raise LinuxEnvError(
            f"command failed (exit {proc.returncode}): {' '.join(argv)}\nstderr: {proc.stderr.strip()}\nstdout: {proc.stdout.strip()}"
        )
    return proc


def _euid() -> int:
    return os.geteuid() if hasattr(os, "geteuid") else -1


def linux_preflight(*, probe_netns: bool = True) -> dict:
    """Check host requirements without changing system state outside a temp netns."""
    info: dict = {
        "system": platform.system(),
        "release": platform.release(),
        "machine": platform.machine(),
        "is_root": _euid() == 0,
        "tools": {name: shutil.which(name) for name in ("ip", "tc", "iptables", "sysctl")},
        "netem_available": False,
        "reasons": [],
    }
    if platform.system() != "Linux":
        info["reasons"].append("not Linux")
        return info
    if not info["is_root"]:
        info["reasons"].append("not running as root (netns/tc need CAP_NET_ADMIN)")
    missing = [name for name, path in info["tools"].items() if not path]
    if missing:
        info["reasons"].append("missing tools: " + ", ".join(missing))
    if info["reasons"] or not probe_netns:
        return info
    probe_ns = "pbprobe" + secrets.token_hex(2)
    try:
        run_cmd(["ip", "netns", "add", probe_ns])
        run_cmd(["ip", "netns", "exec", probe_ns, "ip", "link", "set", "lo", "up"])
        run_cmd(["ip", "netns", "exec", probe_ns, "tc", "qdisc", "add", "dev", "lo", "root", "netem", "delay", "1ms"])
        run_cmd(["ip", "netns", "exec", probe_ns, "tc", "qdisc", "del", "dev", "lo", "root"], check=False)
        run_cmd(["ip", "netns", "exec", probe_ns, "iptables", "-w", "-t", "mangle", "-L", "-n"], check=False)
        info["netem_available"] = True
    except LinuxEnvError as exc:
        info["reasons"].append(f"netns/netem probe failed: {exc}")
    finally:
        subprocess.run(["ip", "netns", "del", probe_ns], capture_output=True, text=True, timeout=20)
    return info


def new_tag() -> str:
    tag = secrets.token_hex(3)  # 6 lowercase hex chars; ns/if/chain names stay short and unique
    return tag


class LinuxNetns:
    """Fresh 3-namespace client/router/server topology with netem on the router."""

    def __init__(self, tag: str | None = None):
        self.tag = tag or new_tag()
        if not re.fullmatch(r"[a-z0-9]{4,8}", self.tag):
            raise ValueError("namespace tag must be 4-8 lowercase alphanumeric characters")
        self.client_ns = f"pb{self.tag}c"
        self.server_ns = f"pb{self.tag}s"
        self.router_ns = f"pb{self.tag}r"
        self.if_client = f"pb{self.tag}ce"
        self.if_client_router = f"pb{self.tag}cr"
        self.if_server = f"pb{self.tag}se"
        self.if_server_router = f"pb{self.tag}sr"
        self.client_ip = CLIENT_IP
        self.server_ip = SERVER_IP
        self.router_client_ip = ROUTER_CLIENT_IP
        self.router_server_ip = ROUTER_SERVER_IP
        self.created = False
        self.warnings: list[str] = []

    # -- command helpers ---------------------------------------------------
    def _root(self, argv: Sequence[str], *, check: bool = True) -> subprocess.CompletedProcess:
        return run_cmd(argv, check=check)

    def ip(self, ns: str, *args: str, check: bool = True) -> subprocess.CompletedProcess:
        return run_cmd(["ip", "-n", ns, *args], check=check)

    def exec(self, ns: str, argv: Sequence[str], *, check: bool = True, timeout: float = 30.0) -> subprocess.CompletedProcess:
        return run_cmd(["ip", "netns", "exec", ns, *argv], check=check, timeout=timeout)

    def exec_argv(self, ns: str, argv: Sequence[str]) -> list[str]:
        """Wrap argv for ``subprocess.Popen`` so it runs inside ``ns``."""
        return ["ip", "netns", "exec", ns, *argv]

    # -- lifecycle ---------------------------------------------------------
    def setup(self) -> "LinuxNetns":
        try:
            for ns in (self.client_ns, self.router_ns, self.server_ns):
                self._root(["ip", "netns", "add", ns])
            self.created = True
            # veth pairs: created in root, then each end moved into its namespace.
            self._root(["ip", "link", "add", self.if_client, "type", "veth", "peer", "name", self.if_client_router])
            self._root(["ip", "link", "set", self.if_client, "netns", self.client_ns])
            self._root(["ip", "link", "set", self.if_client_router, "netns", self.router_ns])
            self._root(["ip", "link", "add", self.if_server, "type", "veth", "peer", "name", self.if_server_router])
            self._root(["ip", "link", "set", self.if_server, "netns", self.server_ns])
            self._root(["ip", "link", "set", self.if_server_router, "netns", self.router_ns])

            for ns in (self.client_ns, self.router_ns, self.server_ns):
                self.ip(ns, "link", "set", "lo", "up")
            self.ip(self.client_ns, "link", "set", self.if_client, "up")
            self.ip(self.client_ns, "addr", "add", f"{self.client_ip}/24", "dev", self.if_client)
            self.ip(self.client_ns, "route", "add", "default", "via", self.router_client_ip, "dev", self.if_client)

            self.ip(self.router_ns, "link", "set", self.if_client_router, "up")
            self.ip(self.router_ns, "link", "set", self.if_server_router, "up")
            self.ip(self.router_ns, "addr", "add", f"{self.router_client_ip}/24", "dev", self.if_client_router)
            self.ip(self.router_ns, "addr", "add", f"{self.router_server_ip}/24", "dev", self.if_server_router)
            try:
                self.exec(self.router_ns, ["sysctl", "-q", "-w", "net.ipv4.ip_forward=1"])
            except LinuxEnvError:
                # Some minimal containers lack sysctl but expose the proc knob.
                self.exec(self.router_ns, ["sh", "-c", "echo 1 > /proc/sys/net/ipv4/ip_forward"])

            self.ip(self.server_ns, "link", "set", self.if_server, "up")
            self.ip(self.server_ns, "addr", "add", f"{self.server_ip}/24", "dev", self.if_server)
            self.ip(self.server_ns, "route", "add", "default", "via", self.router_server_ip, "dev", self.if_server)
            return self
        except Exception:
            self.teardown()
            raise

    def teardown(self) -> None:
        for ns in (self.client_ns, self.router_ns, self.server_ns):
            proc = subprocess.run(["ip", "netns", "del", ns], capture_output=True, text=True, timeout=20)
            if proc.returncode != 0 and "No such file" not in proc.stderr and "Cannot open network namespace" not in proc.stderr:
                self.warnings.append(f"ip netns del {ns}: {proc.stderr.strip()}")
        # Deleting a namespace removes its veth ends; clean up root-side leftovers defensively.
        for link in (self.if_client, self.if_client_router, self.if_server, self.if_server_router):
            subprocess.run(["ip", "link", "del", link], capture_output=True, text=True, timeout=20)
        self.created = False

    # -- netem -------------------------------------------------------------
    def set_netem(self, spec: Sequence[str] | None) -> None:
        """Replace both router egress root qdiscs with netem(spec), or remove them."""
        for dev in (self.if_client_router, self.if_server_router):
            if spec:
                self.exec(self.router_ns, ["tc", "qdisc", "replace", "dev", dev, "root", "netem", *spec])
            else:
                self.exec(self.router_ns, ["tc", "qdisc", "del", "dev", dev, "root"], check=False)

    def qdisc_summary(self) -> dict:
        summary: dict = {}
        for label, dev in (("toward_client", self.if_client_router), ("toward_server", self.if_server_router)):
            proc = self.exec(self.router_ns, ["tc", "qdisc", "show", "dev", dev], check=False)
            summary[label] = proc.stdout.strip()
        return summary

    # -- forwarding counters / UDP block -----------------------------------
    def install_counters(self, wire_port: int) -> "ForwardCounters":
        counters = ForwardCounters(self, wire_port)
        counters.install()
        return counters


class ForwardCounters:
    """iptables mangle chains in the router namespace.

    - Counts TCP packets/bytes with dport or sport == wire port (fake-TCP wire
      traffic passing the router).
    - Owns a UDP chain, initially not hooked into FORWARD; calling block_udp()
      hooks it in so every forwarded UDP packet with dport or sport == wire port
      is dropped and counted.
    """

    def __init__(self, env: LinuxNetns, wire_port: int):
        self.env = env
        self.wire_port = int(wire_port)
        self.chain_tcp_in = f"{env.tag}ti"
        self.chain_tcp_out = f"{env.tag}to"
        self.chain_udp = f"{env.tag}ud"
        self.installed = False
        self.blocked_at_wall_ns: int | None = None

    def _ipt(self, *args: str, check: bool = True) -> subprocess.CompletedProcess:
        return self.env.exec(self.env.router_ns, ["iptables", "-w", "-t", "mangle", *args], check=check)

    def install(self) -> None:
        port = str(self.wire_port)
        for chain in (self.chain_tcp_in, self.chain_tcp_out, self.chain_udp):
            self._ipt("-N", chain)
        self._ipt("-A", self.chain_tcp_in, "-p", "tcp", "--dport", port, "-j", "RETURN")
        self._ipt("-A", self.chain_tcp_out, "-p", "tcp", "--sport", port, "-j", "RETURN")
        self._ipt("-I", "FORWARD", "1", "-p", "tcp", "--dport", port, "-j", self.chain_tcp_in)
        self._ipt("-I", "FORWARD", "1", "-p", "tcp", "--sport", port, "-j", self.chain_tcp_out)
        self._ipt("-A", self.chain_udp, "-p", "udp", "--dport", port, "-j", "DROP")
        self._ipt("-A", self.chain_udp, "-p", "udp", "--sport", port, "-j", "DROP")
        self.installed = True

    def _chain_counters(self, chain: str) -> tuple[int, int]:
        proc = self._ipt("-L", chain, "-v", "-x", "-n")
        packets = 0
        nbytes = 0
        for line in proc.stdout.splitlines():
            match = re.match(r"^\s*(\d+)\s+(\d+)\s+", line)
            if match:
                packets += int(match.group(1))
                nbytes += int(match.group(2))
        return packets, nbytes

    def snapshot(self) -> dict:
        tin_p, tin_b = self._chain_counters(self.chain_tcp_in)
        tout_p, tout_b = self._chain_counters(self.chain_tcp_out)
        udp_p, udp_b = self._chain_counters(self.chain_udp)
        return {
            "tcp_packets_in": tin_p, "tcp_bytes_in": tin_b,
            "tcp_packets_out": tout_p, "tcp_bytes_out": tout_b,
            "tcp_packets": tin_p + tout_p, "tcp_bytes": tin_b + tout_b,
            "udp_chain_packets": udp_p, "udp_chain_bytes": udp_b,
        }

    def block_udp(self) -> int:
        """Start dropping forwarded UDP for the wire port; returns wall time (ns)."""
        if self.blocked_at_wall_ns is not None:
            raise LinuxEnvError("UDP block already active")
        self._ipt("-I", "FORWARD", "1", "-p", "udp", "-j", self.chain_udp)
        self.blocked_at_wall_ns = __import__("time").time_ns()
        return self.blocked_at_wall_ns

    def remove_udp_block(self) -> None:
        if self.blocked_at_wall_ns is None:
            return
        # The jump is at position 1; delete by specification rather than number.
        self._ipt("-D", "FORWARD", "-p", "udp", "-j", self.chain_udp, check=False)
        self.blocked_at_wall_ns = None
