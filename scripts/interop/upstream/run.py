#!/usr/bin/env python3
"""Latest-only upstream compatibility evidence harness for Tsubasa-Sharp.

What this is
------------
A reproducible scenario runner that starts the *real, pinned* upstream Go
binaries (AFK-in-RL/tsubasa @0fcb1e03..., yamabiko @f1d997df...) next to the
Tsubasa-Sharp CLI built from this checkout, and records PASS/FAIL/SKIP with
evidence from both logs.

Rules the harness keeps (so it cannot report a false pass):

* Our command lines live only in cli_contract.py. A role that the current CLI
  does not implement is a FAIL with an explicit missing-feature /
  awaiting-contract reason, never a SKIP or PASS. Privilege/platform gates
  only SKIP scenarios whose our-side feature is already considered available.
* Echo/stream scenarios require the echo bytes *and* the negotiated caps line
  from our CLI (caps bit 15 = Cap312, no private/legacy bits) *and* the PQ
  handshake markers. Missing caps evidence is a failure.
* Upstream sources/binaries never enter the repository: checkouts are only
  read (and verified at their pinned commit); Go builds go to the work
  directory under the shared tmp directory. The two small Go drivers are
  materialised from drivers.py below the work directory as needed.

Layout (defaults, all ignored by git because they are under tmp/):
  <shared tmp>/upstream-research/tsubasa    pinned upstream checkout
  <shared tmp>/upstream-research/yamabiko   pinned yamabiko checkout
  <shared tmp>/interop-latest-work          our CLI build + upstream binaries + drivers
  <shared tmp>/interop-latest-logs/interop-<timestamp>-<pid>/  per-run logs + results.json

Run from anywhere:
  python scripts/interop/upstream/run.py --list
  python scripts/interop/upstream/run.py
  python scripts/interop/upstream/run.py --scenario echo-upstream-client-to-our-server
  python -m unittest discover -s scripts/interop/upstream/tests -v
"""
from __future__ import annotations

import argparse
import ctypes
import datetime as _dt
import hashlib
import json
import os
import platform
import re
import secrets
import shutil
import socket
import subprocess
import sys
import tempfile
import threading
import time
import traceback
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any, Callable

HERE = Path(__file__).resolve().parent
if str(HERE) not in sys.path:
    sys.path.insert(0, str(HERE))

import cli_contract  # noqa: E402
import drivers  # noqa: E402
import parsing  # noqa: E402

REPO_ROOT = HERE.parents[2]
PINNED_TSUBASA = "0fcb1e03fa8871aedeba6797a397129bd3f711ff"
PINNED_YAMABIKO = "f1d997df287856a0b1fd35ba2fb879c212d7e290"
IS_WINDOWS = os.name == "nt"
EXE_SUFFIX = ".exe" if IS_WINDOWS else ""
CLI_DLL_RELATIVE = Path("src/TsubasaSharp.Cli/bin/Release/net11.0/TsubasaSharp.Cli.dll")
CLI_CSPROJ_RELATIVE = Path("src/TsubasaSharp.Cli/TsubasaSharp.Cli.csproj")

# Log markers that prove the pinned post-quantum handshake happened on each side.
OUR_HANDSHAKE_MARKER = "post-quantum exchange complete"
UPSTREAM_CLIENT_MARKERS = ("post-quantum keys", "tunnel up")
UPSTREAM_SERVER_MARKERS = (" up for ",)
# Markers that must never appear in our CLI logs for a latest public protocol run.
LEGACY_PROTOCOL_MARKERS = ("tsms/1", "tslv/1", "tslv", "tsms")
PACKET_ONLY_UPSTREAM_MARKER = "PACKET MODE, NOT STREAMS"

DEFAULT_ECHO_TIMEOUT = 30.0
DEFAULT_STREAM_BYTES = 131072
DEFAULT_DATAGRAM_BYTES = 512
DEFAULT_DATAGRAM_COUNT = 8
DEFAULT_BASE_BYTES = 2048
MAX_DRIVER_DATAGRAM_BYTES = 1200  # upstream stream.Conn.MaxDatagram() is under MaxWire (1452) minus overhead


class HarnessError(Exception):
    """Harness/setup problem (exit code 2), as opposed to a scenario FAIL (exit code 1)."""


def _is_admin_windows() -> bool:
    try:
        return bool(ctypes.windll.shell32.IsUserAnAdmin())
    except Exception:
        return False


# --------------------------------------------------------------------------- capsules
# Small deterministic payload builders shared by the loopback echo helpers and
# the internal netns probe/responder entry points.

def echo_payload(size: int = DEFAULT_BASE_BYTES) -> bytes:
    """Deterministic payload of exactly size bytes for a UDP echo round trip."""
    seed = b"tsubasa-interop-echo-v1:"
    if size <= 0:
        raise ValueError("payload size must be positive")
    if size <= len(seed):
        return seed[:size]
    pattern = bytes(range(256))
    repeat = (size - len(seed) + 255) // 256
    return (seed + pattern * repeat)[:size]


def datagram_payload(index: int, size: int = DEFAULT_DATAGRAM_BYTES) -> bytes:
    return bytes(((index * 37 + j * 11 + 0x5A) & 0xFF) for j in range(size))


def stream_payload(size: int = DEFAULT_STREAM_BYTES) -> bytes:
    return bytes(((j * 31 + (j >> 8) * 17 + 0x5A) & 0xFF) for j in range(size))


class UdpEcho(threading.Thread):
    """UDP echo responder on an ephemeral port (IPv4)."""

    def __init__(self, host: str = "0.0.0.0") -> None:
        super().__init__(daemon=True)
        self.host = host
        self.sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.sock.bind((host, 0))
        self.sock.settimeout(0.1)
        self.port: int = self.sock.getsockname()[1]
        self.received = 0
        self._stop = threading.Event()
        self.start()

    @property
    def addr(self) -> str:
        return f"{'127.0.0.1' if self.host == '0.0.0.0' else self.host}:{self.port}"

    def run(self) -> None:  # pragma: no cover - socket loop exercised by scenarios
        while not self._stop.is_set():
            try:
                data, peer = self.sock.recvfrom(65535)
            except socket.timeout:
                continue
            except OSError:
                break
            self.received += 1
            try:
                self.sock.sendto(data, peer)
            except OSError:
                break

    def close(self) -> None:
        self._stop.set()
        try:
            self.sock.close()
        except OSError:
            pass
        if self.is_alive():
            self.join(timeout=1.0)


class TcpEcho:
    """TCP echo server: echoes everything, then half-closes its write side."""

    def __init__(self, host: str = "127.0.0.1") -> None:
        self.host = host
        self.sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        self.sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        self.sock.bind((host, 0))
        self.sock.listen(32)
        self.sock.settimeout(0.1)
        self.port: int = self.sock.getsockname()[1]
        self.accepted = 0
        self.bytes_echoed = 0
        self._stop = threading.Event()
        self._thread = threading.Thread(target=self._accept_loop, daemon=True)
        self._thread.start()

    @property
    def addr(self) -> str:
        return f"{self.host}:{self.port}"

    def _accept_loop(self) -> None:  # pragma: no cover
        while not self._stop.is_set():
            try:
                conn, _ = self.sock.accept()
            except socket.timeout:
                continue
            except OSError:
                break
            self.accepted += 1
            threading.Thread(target=self._serve, args=(conn,), daemon=True).start()

    def _serve(self, conn: socket.socket) -> None:  # pragma: no cover
        try:
            conn.settimeout(None)
            while True:
                chunk = conn.recv(65536)
                if not chunk:
                    break
                conn.sendall(chunk)
                self.bytes_echoed += len(chunk)
            try:
                conn.shutdown(socket.SHUT_WR)
            except OSError:
                pass
        except OSError:
            pass
        finally:
            try:
                conn.close()
            except OSError:
                pass

    def close(self) -> None:
        self._stop.set()
        try:
            self.sock.close()
        except OSError:
            pass
        self._thread.join(timeout=1.0)


def free_port(kind: str = "udp", family: str = "ipv4") -> int:
    """An ephemeral port that was free a moment ago for kind/family."""
    socktype = socket.SOCK_DGRAM if kind == "udp" else socket.SOCK_STREAM
    af = socket.AF_INET6 if family == "ipv6" else socket.AF_INET
    sock = socket.socket(af, socktype)
    try:
        if kind != "udp":
            sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        sock.bind(("::1", 0) if family == "ipv6" else ("127.0.0.1", 0))
        return int(sock.getsockname()[1])
    finally:
        sock.close()


def udp_exchange(
    target: tuple[str, int],
    payload: bytes,
    timeout: float,
    watch: list["Proc"] | None = None,
    interval: float = 0.2,
) -> tuple[bytes | None, int]:
    """Send payload to target until it echoes unchanged; returns (data, attempts)."""
    family = socket.AF_INET6 if ":" in target[0] else socket.AF_INET
    sock = socket.socket(family, socket.SOCK_DGRAM)
    sock.bind(("::" if family == socket.AF_INET6 else "0.0.0.0", 0))
    sock.settimeout(0.3)
    attempts = 0
    try:
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            if watch is not None and not any(proc.alive() for proc in watch):
                break
            attempts += 1
            try:
                sock.sendto(payload, target)
            except OSError:
                time.sleep(interval)
                continue
            try:
                data, _peer = sock.recvfrom(65535)
            except socket.timeout:
                time.sleep(interval)
                continue
            except OSError:
                time.sleep(interval)
                continue
            if data == payload:
                return data, attempts
            time.sleep(interval)
        return None, attempts
    finally:
        sock.close()


# --------------------------------------------------------------------------- SOCKS5
class Socks5Error(Exception):
    pass


_SOCKS5_REPLIES = {
    1: "general failure",
    2: "not allowed by ruleset",
    3: "network unreachable",
    4: "host unreachable",
    5: "connection refused",
    6: "TTL expired",
    7: "command not supported",
    8: "address type not supported",
}


def _recv_exact(sock: socket.socket, count: int) -> bytes:
    buf = bytearray()
    while len(buf) < count:
        try:
            chunk = sock.recv(count - len(buf))
        except socket.timeout as exc:
            raise Socks5Error(f"timed out after {len(buf)} of {count} bytes") from exc
        if not chunk:
            raise Socks5Error(f"connection closed after {len(buf)} of {count} bytes")
        buf.extend(chunk)
    return bytes(buf)


def _read_socks_addr(sock: socket.socket, atyp: int) -> tuple[str, int]:
    if atyp == 1:
        host = socket.inet_ntoa(_recv_exact(sock, 4))
    elif atyp == 4:
        host = socket.inet_ntop(socket.AF_INET6, _recv_exact(sock, 16))
    elif atyp == 3:
        length = _recv_exact(sock, 1)[0]
        host = _recv_exact(sock, length).decode("utf-8", errors="replace")
    else:
        raise Socks5Error(f"unknown address type {atyp} in SOCKS5 reply")
    port = int.from_bytes(_recv_exact(sock, 2), "big")
    return host, port


def socks5_connect(
    proxy_host: str, proxy_port: int, target_host: str, target_port: int, timeout: float = 15.0
) -> socket.socket:
    """SOCKS5 no-auth CONNECT to an IPv4 target; returns the connected socket."""
    sock = socket.create_connection((proxy_host, proxy_port), timeout=timeout)
    try:
        sock.settimeout(timeout)
        sock.sendall(b"\x05\x01\x00")
        greeting = _recv_exact(sock, 2)
        if greeting != b"\x05\x00":
            raise Socks5Error(f"SOCKS5 greeting rejected: {greeting.hex()}")
        request = b"\x05\x01\x00\x01" + socket.inet_aton(target_host) + target_port.to_bytes(2, "big")
        sock.sendall(request)
        reply = _recv_exact(sock, 4)
        if reply[0] != 5:
            raise Socks5Error(f"bad SOCKS5 reply version 0x{reply[0]:02x}")
        if reply[1] != 0:
            raise Socks5Error(
                f"SOCKS5 CONNECT rejected: code {reply[1]} ({_SOCKS5_REPLIES.get(reply[1], 'unknown')})"
            )
        _read_socks_addr(sock, reply[3])
        return sock
    except Exception:
        sock.close()
        raise


def socks5_tcp_echo_exchange(
    proxy_host: str, proxy_port: int, target_host: str, target_port: int, payload: bytes, timeout: float = 45.0
) -> None:
    """CONNECT through the SOCKS5 proxy, send payload, require the identical echo."""
    sock = socks5_connect(proxy_host, proxy_port, target_host, target_port, timeout=min(15.0, timeout))
    try:
        sock.settimeout(timeout)
        sock.sendall(payload)
        got = _recv_exact(sock, len(payload))
        if got != payload:
            raise Socks5Error(f"TCP echo mismatch ({len(got)} of {len(payload)} bytes)")
    finally:
        sock.close()


def socks5_udp_associate(proxy_host: str, proxy_port: int, timeout: float = 15.0) -> tuple[socket.socket, tuple[str, int]]:
    sock = socket.create_connection((proxy_host, proxy_port), timeout=timeout)
    try:
        sock.settimeout(timeout)
        sock.sendall(b"\x05\x01\x00")
        greeting = _recv_exact(sock, 2)
        if greeting != b"\x05\x00":
            raise Socks5Error(f"SOCKS5 greeting rejected: {greeting.hex()}")
        sock.sendall(b"\x05\x03\x00\x01\x00\x00\x00\x00\x00\x00")
        reply = _recv_exact(sock, 4)
        if reply[0] != 5 or reply[1] != 0:
            raise Socks5Error(f"SOCKS5 UDP ASSOCIATE rejected: {reply.hex()}")
        host, port = _read_socks_addr(sock, reply[3])
        if host in ("0.0.0.0", "::"):
            host = proxy_host
        if port == 0:
            raise Socks5Error("SOCKS5 UDP ASSOCIATE returned port 0")
        return sock, (host, port)
    except Exception:
        sock.close()
        raise


def socks5_udp_echo_exchange(
    proxy_host: str,
    proxy_port: int,
    target_host: str,
    target_port: int,
    payloads: list[bytes],
    timeout: float = 10.0,
) -> None:
    """UDP ASSOCIATE through the SOCKS5 proxy; require every payload echoed unchanged."""
    ctrl, relay = socks5_udp_associate(proxy_host, proxy_port, timeout=min(15.0, timeout))
    udp = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    udp.bind(("127.0.0.1", 0))
    try:
        for index, payload in enumerate(payloads):
            header = b"\x00\x00\x00\x01" + socket.inet_aton(target_host) + target_port.to_bytes(2, "big")
            packet = header + payload
            matched = False
            deadline = time.monotonic() + timeout
            while time.monotonic() < deadline and not matched:
                udp.sendto(packet, relay)
                slice_end = min(deadline, time.monotonic() + 0.35)
                while time.monotonic() < slice_end:
                    udp.settimeout(max(0.02, slice_end - time.monotonic()))
                    try:
                        data, _src = udp.recvfrom(65535)
                    except socket.timeout:
                        break
                    except OSError as exc:
                        raise Socks5Error(f"UDP socket error: {exc}") from exc
                    if len(data) < 10 or data[0] != 0 or data[1] != 0:
                        continue
                    if data[2] != 0:  # fragmented SOCKS5 UDP datagram: not used here
                        continue
                    atyp = data[3]
                    off = 4
                    if atyp == 1:
                        off += 4
                    elif atyp == 4:
                        off += 16
                    elif atyp == 3:
                        if len(data) < 5:
                            continue
                        off += 1 + data[4]
                    else:
                        continue
                    off += 2
                    if data[off:] == payload:
                        matched = True
                        break
            if not matched:
                raise Socks5Error(
                    f"no matching UDP echo via SOCKS5 UDP ASSOCIATE within {timeout:.1f}s "
                    f"(datagram {index + 1} of {len(payloads)}, {len(payload)} bytes)"
                )
    finally:
        udp.close()
        ctrl.close()


# --------------------------------------------------------------------------- internal helpers
# Used by the Linux-netns VPN scenarios to run a probe / responder inside a namespace.
# Also usable directly for debugging.

def internal_udp_probe(target: str, port: int, timeout: float, payload_hex: str) -> int:
    payload = bytes.fromhex(payload_hex)
    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    sock.bind(("0.0.0.0", 0))
    sock.settimeout(0.3)
    attempts = 0
    try:
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            attempts += 1
            try:
                sock.sendto(payload, (target, port))
            except OSError as exc:
                print(f"PROBE FAIL send: {exc}", flush=True)
                return 1
            try:
                data, _peer = sock.recvfrom(65535)
            except socket.timeout:
                continue
            except OSError as exc:
                print(f"PROBE FAIL recv: {exc}", flush=True)
                return 1
            if data == payload:
                print(f"PROBE PASS attempts={attempts} bytes={len(payload)}", flush=True)
                return 0
        print(f"PROBE FAIL no matching echo within {timeout:.0f}s attempts={attempts}", flush=True)
        return 1
    finally:
        sock.close()


def internal_udp_echo(port: int, timeout: float) -> int:
    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    sock.bind(("0.0.0.0", port))
    sock.settimeout(0.2)
    print(f"ECHO READY port={port}", flush=True)
    deadline = time.monotonic() + timeout
    try:
        while time.monotonic() < deadline:
            try:
                data, peer = sock.recvfrom(65535)
            except socket.timeout:
                continue
            except OSError:
                break
            try:
                sock.sendto(data, peer)
            except OSError:
                break
    finally:
        sock.close()
    return 0


# --------------------------------------------------------------------------- gates
def probe_tun_privilege() -> tuple[bool, str]:
    """Whether this session could create a real TUN adapter at all."""
    if IS_WINDOWS:
        if not _is_admin_windows():
            return False, "Administrator privileges are required for a TUN adapter (current session is not elevated)"
        return True, "elevated Windows session"
    euid = os.geteuid() if hasattr(os, "geteuid") else -1
    if euid != 0:
        return False, f"root is required for a TUN adapter (euid={euid})"
    if not Path("/dev/net/tun").exists():
        return False, "/dev/net/tun is not available in this environment"
    return True, "root with /dev/net/tun"


def probe_faketcp_ipv6() -> tuple[bool, str]:
    """IPv6 loopback usable AND the privilege fake-TCP needs."""
    try:
        sock = socket.socket(socket.AF_INET6, socket.SOCK_DGRAM)
        try:
            sock.bind(("::1", 0))
        finally:
            sock.close()
    except OSError as exc:
        return False, f"IPv6 loopback is not usable: {exc}"
    if IS_WINDOWS:
        if not _is_admin_windows():
            return False, (
                "fake-TCP on Windows requires Administrator privileges plus WinDivert "
                "(current session is not elevated)"
            )
        return True, "elevated Windows session; IPv6 loopback usable (fake-TCP still depends on WinDivert)"
    euid = os.geteuid() if hasattr(os, "geteuid") else -1
    if euid != 0:
        return False, f"fake-TCP needs raw sockets and routing access (root/CAP_NET_RAW; euid={euid})"
    return True, "root; IPv6 loopback usable"


def probe_vpn_netns() -> tuple[bool, str]:
    """Raw-IP VPN scenarios put the TUN client in its own Linux network namespace."""
    if IS_WINDOWS:
        return False, (
            "raw-IP TUN VPN scenarios need separate IP stacks: they use a Linux network namespace "
            "(ip netns + veth) with root and /dev/net/tun; current platform is Windows"
        )
    euid = os.geteuid() if hasattr(os, "geteuid") else -1
    if euid != 0:
        return False, f"root is required to create TUN devices and network namespaces (euid={euid})"
    if not shutil.which("ip"):
        return False, "iproute2 'ip' was not found (needed for ip netns)"
    if not Path("/dev/net/tun").exists():
        return False, "/dev/net/tun is not available in this environment"
    return True, "root with iproute2 and /dev/net/tun"


GATES: dict[str, Callable[[], tuple[bool, str]]] = {
    "vpn-netns": probe_vpn_netns,
    "faketcp-ipv6": probe_faketcp_ipv6,
}


class Netns:
    """A Linux network namespace joined to the host namespace by a veth pair."""

    def __init__(self, h: "Harness", tag: str, host_ip: str, ns_ip: str) -> None:
        self.h = h
        self.tag = tag
        self.host_ip = host_ip
        self.ns_ip = ns_ip
        short = f"{os.getpid() % 100000}{tag}"
        self.name = f"tsi{short}"
        self.host_if = f"vh{short}"
        self.ns_if = f"vn{short}"
        self.created = False

    def _ip(self, *args: str, check: bool = True, timeout: float = 20.0) -> subprocess.CompletedProcess:
        cmd = [self.h.ip, *args]
        proc = subprocess.run(cmd, capture_output=True, text=True, timeout=timeout, env=self.h.env)
        if check and proc.returncode != 0:
            raise HarnessError(
                f"netns setup failed (rc={proc.returncode}): {' '.join(cmd)}: {proc.stderr.strip() or proc.stdout.strip()}"
            )
        return proc

    def setup(self) -> None:
        self._ip("netns", "add", self.name)
        self.created = True
        self._ip("link", "add", self.host_if, "type", "veth", "peer", "name", self.ns_if)
        self._ip("link", "set", self.ns_if, "netns", self.name)
        self._ip("addr", "add", f"{self.host_ip}/24", "dev", self.host_if)
        self._ip("link", "set", self.host_if, "up")
        self._ip("netns", "exec", self.name, "ip", "link", "set", "lo", "up")
        self._ip("netns", "exec", self.name, "ip", "link", "set", self.ns_if, "up")
        self._ip("netns", "exec", self.name, "ip", "addr", "add", f"{self.ns_ip}/24", "dev", self.ns_if)

    def teardown(self) -> None:
        if not self.created:
            return
        self.created = False
        try:
            self._ip("netns", "del", self.name, check=False)
        except Exception:
            pass

    def exec_command(self, argv: list[str]) -> list[str]:
        return [self.h.ip, "netns", "exec", self.name, *argv]


@dataclass
class Proc:
    label: str
    args: list[str]
    path: Path
    fh: Any
    popen: subprocess.Popen
    _stopped: bool = False

    def text(self) -> str:
        try:
            return self.path.read_text(encoding="utf-8", errors="replace")
        except OSError:
            return ""

    def alive(self) -> bool:
        return self.popen.poll() is None

    def tail(self, lines: int = 4) -> str:
        content = [line for line in self.text().splitlines() if line.strip()]
        return " / ".join(content[-lines:]) if content else "<no output>"

    def stop(self, wait: float = 4.0) -> None:
        if self._stopped:
            return
        self._stopped = True
        try:
            if self.popen.poll() is None:
                try:
                    self.popen.terminate()
                except OSError:
                    pass
                try:
                    self.popen.wait(timeout=wait)
                except subprocess.TimeoutExpired:
                    try:
                        self.popen.kill()
                    except OSError:
                        pass
                    try:
                        self.popen.wait(timeout=wait)
                    except subprocess.TimeoutExpired:
                        pass
        finally:
            try:
                self.fh.close()
            except Exception:
                pass


# --------------------------------------------------------------------------- scenario model
@dataclass(frozen=True)
class Scenario:
    name: str
    summary: str
    roles: tuple[str, ...] = ()
    tools: tuple[str, ...] = ()
    gates: tuple[str, ...] = ()
    run: Callable[["Harness", "Scenario"], None] | None = None
    params: dict[str, Any] = field(default_factory=dict)


def _tail_lines(text: str, count: int = 3) -> str:
    lines = [line for line in text.splitlines() if line.strip()]
    return " / ".join(lines[-count:]) if lines else "<no output>"


def _tail_of(procs: list[Proc]) -> str:
    return " | ".join(f"{proc.label}: {proc.tail(3)}" for proc in procs)


def _legacy_problems(label: str, text: str) -> list[str]:
    return [
        f"legacy protocol marker {marker!r} present in {label}"
        for marker in parsing.present_markers(text, LEGACY_PROTOCOL_MARKERS)
    ]


def _driver_problems(h: "Harness", text: str, udp_mode: bool) -> tuple[list[str], str]:
    """Check the generated upstream-driver client output (see drivers.py)."""
    problems: list[str] = []
    lines = [line.strip() for line in text.splitlines() if line.strip()]
    handshake = next((line for line in lines if line.startswith("HANDSHAKE ")), "")
    result = next((line for line in lines if line.startswith("RESULT ")), "")
    if "INTEROP PASS" not in text:
        problems.append("upstream driver did not print INTEROP PASS")
    if not handshake:
        problems.append("upstream driver did not print a HANDSHAKE line")
    else:
        if "streams=true" not in handshake:
            problems.append("upstream driver HANDSHAKE lacks streams=true")
        if udp_mode and "datagrams=true" not in handshake:
            problems.append("upstream driver HANDSHAKE lacks datagrams=true")
    if not result:
        problems.append("upstream driver did not print a RESULT line")
    else:
        if "equal=true" not in result:
            problems.append("upstream driver RESULT lacks equal=true")
        if udp_mode:
            if "mode=udp" not in result:
                problems.append("upstream driver RESULT lacks mode=udp")
            if f"datagrams={h.datagram_count}" not in result:
                problems.append(f"upstream driver RESULT lacks datagrams={h.datagram_count}")
            if f"payload_bytes={h.datagram_bytes}" not in result:
                problems.append(f"upstream driver RESULT lacks payload_bytes={h.datagram_bytes}")
        else:
            if "mode=tcp" not in result:
                problems.append("upstream driver RESULT lacks mode=tcp")
            if f"payload_bytes={h.stream_bytes}" not in result:
                problems.append(f"upstream driver RESULT lacks payload_bytes={h.stream_bytes}")
            if f"echoed_bytes={h.stream_bytes}" not in result:
                problems.append(f"upstream driver RESULT lacks echoed_bytes={h.stream_bytes}")
    summary = " ".join(part for part in (handshake, result) if part)
    return problems, summary


# --------------------------------------------------------------------------- echo scenarios
def run_echo_scenario(h: "Harness", sc: Scenario) -> None:
    """UDP echo through the direct client/server pair, both directions.

    Also carries the upstream wrapper variants (obfs, obfs prefix tls, QUIC look):
    the upstream side is told to use the wrapper while our side runs the plain
    latest server/client and must auto-detect it.
    """
    direction = sc.params["direction"]
    upstream_flags = list(sc.params.get("upstream_flags", []))
    our_role = sc.params.get("our_role")
    plain_defaults = not upstream_flags and our_role is None
    password = h.password(sc.name)
    payload = echo_payload(h.base_bytes)
    echo = UdpEcho()
    procs: list[Proc] = []
    problems: list[str] = []
    our: Proc | None = None
    up: Proc | None = None
    matched: bytes | None = None
    attempts = 0
    target: tuple[str, int] | None = None
    try:
        try:
            sp = free_port("udp")
            app = free_port("udp")
            if direction == "upstream-client-to-our-server":
                our = h.our(
                    "udp-server", "our-server",
                    listen=f"127.0.0.1:{sp}", upstream=f"127.0.0.1:{echo.port}", password=password,
                )
                procs.append(our)
                up = h.start_proc(
                    "upstream-tsubasa-client",
                    [
                        h.tool("tsubasa-client"), "-listen", f"127.0.0.1:{app}",
                        "-server", f"127.0.0.1:{sp}", "-password", password, "-v", *upstream_flags,
                    ],
                )
                procs.append(up)
            elif direction == "our-client-to-upstream-server":
                up = h.start_proc(
                    "upstream-tsubasa-server",
                    [
                        h.tool("tsubasa-server"), "-listen", f"127.0.0.1:{sp}",
                        "-upstream", f"127.0.0.1:{echo.port}", "-password", password, "-v",
                    ],
                )
                procs.append(up)
                our = h.our(
                    our_role or "udp-client", "our-client",
                    listen=f"127.0.0.1:{app}", server=f"127.0.0.1:{sp}", password=password,
                )
                procs.append(our)
            else:
                raise HarnessError(f"unknown echo direction {direction!r}")
            target = ("127.0.0.1", app)
        except cli_contract.CliContractError as exc:
            problems.append(f"blocked: {exc}")
        if target is not None:
            matched, attempts = udp_exchange(target, payload, h.echo_timeout, watch=procs)
            if matched is None:
                states = ", ".join(
                    f"{p.label}={'alive' if p.alive() else 'exited(rc=' + str(p.popen.poll()) + ')'}"
                    for p in procs
                )
                problems.append(
                    f"no matching UDP echo within {h.echo_timeout:.0f}s (attempts={attempts}; {states})"
                )
        time.sleep(0.15)
    finally:
        for proc in procs:
            proc.stop()
        echo.close()

    our_log = our.text() if our is not None else ""
    up_log = up.text() if up is not None else ""
    detail_parts: list[str] = []
    if matched is not None:
        detail_parts.append(
            f"echo_bytes={len(payload)} sha256={hashlib.sha256(payload).hexdigest()} attempts={attempts}"
        )
    if our is not None and up is not None:
        for marker in parsing.missing_markers(our_log, (OUR_HANDSHAKE_MARKER,)):
            problems.append(f"missing {marker!r} in our log")
        up_markers = UPSTREAM_CLIENT_MARKERS if direction == "upstream-client-to-our-server" else UPSTREAM_SERVER_MARKERS
        for marker in parsing.missing_markers(up_log, up_markers):
            problems.append(f"missing {marker!r} in upstream log")
        if plain_defaults:
            if "adaptive=on" not in our_log:
                problems.append("missing 'adaptive=on' in our log (default adaptive policy expected)")
            if direction == "upstream-client-to-our-server":
                if "calibrate=true" not in up_log:
                    problems.append("missing 'calibrate=true' in upstream client log (upstream defaults expected)")
            else:
                if "window IPtot auto" not in up_log:
                    problems.append("missing 'window IPtot auto' in upstream server log (upstream defaults expected)")
        # In the forward direction our log is the server's: it may not print a negotiated
        # caps line, so its advertised capabilities are the evidence there.
        report = parsing.assess_caps(
            our_log, parsing.ECHO_REQUIRED_CAPS,
            allow_advertised_without_negotiated=(direction == "upstream-client-to-our-server"),
        )
        problems.extend(report.problems)
        detail_parts.append(report.summary())
        problems.extend(_legacy_problems("our log", our_log))
    if upstream_flags:
        detail_parts.append("upstream_flags=" + " ".join(upstream_flags))
    if problems:
        detail = "; ".join(problems + detail_parts)
        detail += " || logs: " + _tail_of(procs)
        h.record(sc.name, "FAIL", detail)
    else:
        h.record(sc.name, "PASS", "; ".join(detail_parts) + "; pq=post-quantum")


# --------------------------------------------------------------------------- Cap312 stream scenarios
def run_streams_driver_upstream_to_our_server(h: "Harness", sc: Scenario) -> None:
    """Pinned upstream relay.Client (generated driver) opens TCP/UDP streams to our server."""
    udp_mode = sc.params.get("mode") == "udp"
    password = h.password(sc.name)
    echo: UdpEcho | TcpEcho = UdpEcho() if udp_mode else TcpEcho()
    procs: list[Proc] = []
    problems: list[str] = []
    detail_parts: list[str] = []
    our: Proc | None = None
    driver_text = ""
    driver_rc: int | None = None
    target = f"127.0.0.1:{echo.port}"
    try:
        try:
            sp = free_port("udp")
            our = h.our("streams-server", "our-streams-server", listen=f"127.0.0.1:{sp}", password=password)
            procs.append(our)
            if not h.wait_for_log(our, "ready", 30.0, casefold=True):
                problems.append("our streams server did not log readiness ('ready') within 30s")
            else:
                args = [
                    h.tool("interop-stream-client"), "-server", f"127.0.0.1:{sp}",
                    "-password", password, "-target", target, "-timeout", "60s",
                ]
                if udp_mode:
                    args += ["-udp", "-size", str(h.datagram_bytes), "-count", str(h.datagram_count)]
                else:
                    args += ["-size", str(h.stream_bytes)]
                driver_rc, driver_text, _path = h.run_logged("upstream-stream-client", args, 90.0)
                if driver_rc != 0:
                    problems.append(f"upstream stream driver exited with rc={driver_rc}")
        except cli_contract.CliContractError as exc:
            problems.append(f"blocked: {exc}")
        time.sleep(0.15)
    finally:
        for proc in procs:
            proc.stop()
        echo.close()

    our_log = our.text() if our is not None else ""
    if driver_text:
        driver_bad, driver_summary = _driver_problems(h, driver_text, udp_mode)
        problems.extend(driver_bad)
        if driver_summary:
            detail_parts.append(driver_summary)
        for marker in parsing.missing_markers(driver_text, UPSTREAM_CLIENT_MARKERS):
            problems.append(f"missing {marker!r} in upstream driver log")
    if our is not None and our_log:
        for marker in parsing.missing_markers(our_log, (OUR_HANDSHAKE_MARKER,)):
            problems.append(f"missing {marker!r} in our server log")
        if not udp_mode and f"accepted target={target}" not in our_log:
            problems.append(f"missing 'accepted target={target}' in our server log")
        report = parsing.assess_caps(
            our_log, parsing.STREAMS_REQUIRED_CAPS, allow_advertised_without_negotiated=True
        )
        problems.extend(report.problems)
        detail_parts.append(report.summary())
        problems.extend(_legacy_problems("our server log", our_log))
    if problems:
        detail = "; ".join(problems + detail_parts) + " || logs: " + _tail_of(procs)
        if driver_text:
            detail += " || driver: " + _tail_lines(driver_text, 3)
        h.record(sc.name, "FAIL", detail)
    else:
        h.record(sc.name, "PASS", "; ".join(detail_parts) + "; pq=post-quantum; caps=streams")


def run_streams_yamabiko_upstream_to_our_server(h: "Harness", sc: Scenario) -> None:
    """Pinned yamabiko proxy (SOCKS5 CONNECT / UDP ASSOCIATE) against our streams server."""
    udp_mode = sc.params.get("mode") == "udp"
    password = h.password(sc.name)
    echo: UdpEcho | TcpEcho = UdpEcho() if udp_mode else TcpEcho()
    procs: list[Proc] = []
    problems: list[str] = []
    detail_parts: list[str] = []
    our: Proc | None = None
    yam: Proc | None = None
    exchange_error: str | None = None
    try:
        try:
            sp = free_port("udp")
            socks_port = free_port("tcp")
            our = h.our("streams-server", "our-streams-server", listen=f"127.0.0.1:{sp}", password=password)
            procs.append(our)
            if not h.wait_for_log(our, "ready", 30.0, casefold=True):
                problems.append("our streams server did not log readiness ('ready') within 30s")
            else:
                cfg = h.write_yamabiko_config(sc.name, password, sp, socks_port)
                yam = h.start_proc("yamabiko", [h.tool("yamabiko"), "-config", str(cfg), "-v"], cwd=h.work_dir)
                procs.append(yam)
                if not h.wait_tcp_listener(yam, "127.0.0.1", socks_port, 30.0):
                    problems.append(f"yamabiko SOCKS5 listener 127.0.0.1:{socks_port} did not become ready")
                else:
                    try:
                        if udp_mode:
                            payloads = [datagram_payload(i, h.datagram_bytes) for i in range(h.datagram_count)]
                            socks5_udp_echo_exchange(
                                "127.0.0.1", socks_port, "127.0.0.1", echo.port, payloads, timeout=12.0
                            )
                            detail_parts.append(
                                f"socks5_udp_datagrams={len(payloads)} payload_bytes={h.datagram_bytes}"
                            )
                        else:
                            payload = stream_payload(h.stream_bytes)
                            socks5_tcp_echo_exchange(
                                "127.0.0.1", socks_port, "127.0.0.1", echo.port, payload, timeout=60.0
                            )
                            detail_parts.append(f"socks5_tcp_echo_bytes={len(payload)}")
                    except Exception as exc:  # noqa: BLE001 - report any SOCKS5/echo failure
                        exchange_error = f"{type(exc).__name__}: {exc}"
                        problems.append(
                            f"SOCKS5 {'UDP ASSOCIATE' if udp_mode else 'CONNECT'} exchange via yamabiko failed: {exchange_error}"
                        )
        except cli_contract.CliContractError as exc:
            problems.append(f"blocked: {exc}")
        time.sleep(0.15)
    finally:
        for proc in procs:
            proc.stop()
        echo.close()

    our_log = our.text() if our is not None else ""
    if our is not None and our_log:
        for marker in parsing.missing_markers(our_log, (OUR_HANDSHAKE_MARKER,)):
            problems.append(f"missing {marker!r} in our server log")
        if not udp_mode and exchange_error is None and f"accepted target=127.0.0.1:{echo.port}" not in our_log:
            problems.append(f"missing 'accepted target=127.0.0.1:{echo.port}' in our server log")
        report = parsing.assess_caps(
            our_log, parsing.STREAMS_REQUIRED_CAPS, allow_advertised_without_negotiated=True
        )
        problems.extend(report.problems)
        detail_parts.append(report.summary())
        problems.extend(_legacy_problems("our server log", our_log))
    if problems:
        detail = "; ".join(problems + detail_parts) + " || logs: " + _tail_of(procs)
        h.record(sc.name, "FAIL", detail)
    else:
        h.record(sc.name, "PASS", "; ".join(detail_parts) + "; upstream=yamabiko streams; pq=post-quantum")


def run_streams_our_client_to_upstream_server(h: "Harness", sc: Scenario) -> None:
    """Our SOCKS5 proxy (latest streams client role) against the pinned upstream relay (streams=true)."""
    udp_mode = sc.params.get("mode") == "udp"
    password = h.password(sc.name)
    echo: UdpEcho | TcpEcho = UdpEcho() if udp_mode else TcpEcho()
    procs: list[Proc] = []
    problems: list[str] = []
    detail_parts: list[str] = []
    relay: Proc | None = None
    our: Proc | None = None
    exchange_error: str | None = None
    try:
        try:
            relay = h.start_proc(
                "upstream-relay-server-driver",
                [
                    h.tool("interop-relay-server"), "-listen", "127.0.0.1:0",
                    "-password", password, "-streams=true",
                ],
                cwd=h.work_dir,
            )
            procs.append(relay)
            if not h.wait_for_log(relay, "READY", 25.0):
                problems.append("upstream relay driver did not print READY within 25s")
            else:
                match = re.search(r"READY udp=(\S+) streams=true", relay.text())
                if not match:
                    problems.append(
                        "could not parse 'READY udp=<addr> streams=true' from upstream relay driver: "
                        + _tail_lines(relay.text(), 2)
                    )
                else:
                    server = match.group(1)
                    socks_port = free_port("tcp")
                    our = h.our(
                        "streams-client", "our-socks5-client",
                        listen=f"127.0.0.1:{socks_port}", server=server, password=password,
                    )
                    procs.append(our)
                    if not h.wait_tcp_listener(our, "127.0.0.1", socks_port, 30.0):
                        problems.append(f"our SOCKS5 listener 127.0.0.1:{socks_port} did not become ready")
                    else:
                        try:
                            if udp_mode:
                                payloads = [datagram_payload(i, h.datagram_bytes) for i in range(h.datagram_count)]
                                socks5_udp_echo_exchange(
                                    "127.0.0.1", socks_port, "127.0.0.1", echo.port, payloads, timeout=12.0
                                )
                                detail_parts.append(
                                    f"socks5_udp_datagrams={len(payloads)} payload_bytes={h.datagram_bytes}"
                                )
                            else:
                                payload = stream_payload(h.stream_bytes)
                                socks5_tcp_echo_exchange(
                                    "127.0.0.1", socks_port, "127.0.0.1", echo.port, payload, timeout=60.0
                                )
                                detail_parts.append(f"socks5_tcp_echo_bytes={len(payload)}")
                        except Exception as exc:  # noqa: BLE001
                            exchange_error = f"{type(exc).__name__}: {exc}"
                            problems.append(
                                f"SOCKS5 {'UDP ASSOCIATE' if udp_mode else 'CONNECT'} exchange via our client failed: {exchange_error}"
                            )
        except cli_contract.CliContractError as exc:
            problems.append(f"blocked: {exc}")
        time.sleep(0.15)
    finally:
        for proc in procs:
            proc.stop()
        echo.close()

    our_log = our.text() if our is not None else ""
    relay_log = relay.text() if relay is not None else ""
    if our is not None and our_log:
        for marker in parsing.missing_markers(our_log, (OUR_HANDSHAKE_MARKER,)):
            problems.append(f"missing {marker!r} in our client log")
        report = parsing.assess_caps(our_log, parsing.STREAMS_REQUIRED_CAPS)
        problems.extend(report.problems)
        detail_parts.append(report.summary())
        problems.extend(_legacy_problems("our client log", our_log))
    if exchange_error is None and relay is not None and relay_log and not problems:
        for marker in parsing.missing_markers(relay_log, (" up for ",)):
            problems.append(f"missing {marker!r} in upstream relay driver log")
    if problems:
        detail = "; ".join(problems + detail_parts) + " || logs: " + _tail_of(procs)
        h.record(sc.name, "FAIL", detail)
    else:
        h.record(sc.name, "PASS", "; ".join(detail_parts) + "; upstream=relay.Client streams=true; pq=post-quantum")


# --------------------------------------------------------------------------- raw-IP TUN VPN scenarios
# These need separate IP stacks: the TUN client runs in a Linux network namespace
# (root + iproute2 + /dev/net/tun), the gateway/echo in the host namespace. They
# are gated by "vpn-netns" and SKIP elsewhere. Our-side roles are currently
# MISSING in cli_contract, so the runner reports FAIL (missing-feature) before
# reaching the gate, as required.

VPN_PLACEHOLDERS: dict[str, str] = {
    "listen": "",
    "server": "",
    "upstream": "",
    "password": "",
    "tun_addr": "",
    "tun_name": "",
    "routes": "",
    "peers_file": "",
    "client_to_client": "0",
    "look_name": "cloudflare.com",
}


def _vpn_log_evaluation(
    h: "Harness", sc: Scenario, procs: list[Proc], our: Proc | None, upstream_procs: list[Proc], problems: list[str], detail_parts: list[str]
) -> None:
    our_log = our.text() if our is not None else ""
    if our is not None and our_log:
        for marker in parsing.missing_markers(our_log, (OUR_HANDSHAKE_MARKER,)):
            problems.append(f"missing {marker!r} in our log")
        report = parsing.assess_caps(our_log, parsing.ECHO_REQUIRED_CAPS, require_evidence=False)
        problems.extend(report.problems)
        if report.negotiated or report.advertised:
            detail_parts.append(report.summary())
        problems.extend(_legacy_problems("our log", our_log))
    for proc in upstream_procs:
        log = proc.text()
        if proc.label.startswith("upstream-tsubasa-tun-client"):
            for marker in parsing.missing_markers(log, ("tunnel up",)):
                problems.append(f"missing {marker!r} in {proc.label} log")
        elif proc.label.startswith("upstream-tsubasa-tun-server"):
            for marker in parsing.missing_markers(log, (" up for ",)):
                problems.append(f"missing {marker!r} in {proc.label} log")
    if problems:
        detail = "; ".join(problems + detail_parts) + " || logs: " + _tail_of(procs)
        h.record(sc.name, "FAIL", detail)
    else:
        h.record(sc.name, "PASS", "; ".join(detail_parts) + "; pq=post-quantum; tunnel=raw-ip")


def run_vpn_upstream_tun_client_to_our_gateway(h: "Harness", sc: Scenario) -> None:
    password = h.password(sc.name)
    echo = UdpEcho()  # bound to 0.0.0.0 so the gateway's inner address (10.9.0.1) reaches it
    procs: list[Proc] = []
    problems: list[str] = []
    detail_parts: list[str] = []
    gw: Proc | None = None
    client: Proc | None = None
    netns = Netns(h, "a", host_ip="10.250.0.1", ns_ip="10.250.0.2")
    try:
        try:
            netns.setup()
            listen = free_port("udp")
            gw = h.our(
                "vpn-gateway", "our-vpn-gateway",
                listen=f"0.0.0.0:{listen}", password=password,
                tun_addr="10.9.0.1/24", tun_name="tsubasa-interop-gw",
            )
            procs.append(gw)
            client = h.start_proc(
                "upstream-tsubasa-tun-client",
                [
                    h.tool("tsubasa-tun"), "-mode", "client", "-server", f"10.250.0.1:{listen}",
                    "-tun", "tsubasa-interop-c", "-tun-addr", "10.9.0.2/24",
                    "-routes", "10.9.0.1/32", "-password", password, "-v",
                ],
                cwd=h.work_dir,
            )
            procs.append(client)
            payload = echo_payload(h.base_bytes)
            probe_rc, probe_out = h.netns_udp_probe(netns, "10.9.0.1", echo.port, payload, h.echo_timeout)
            if probe_rc != 0 or "PROBE PASS" not in probe_out:
                problems.append("UDP echo through the raw-IP tunnel failed: " + _tail_lines(probe_out, 2))
            else:
                detail_parts.append(f"probe_in_netns=PROBE PASS payload_bytes={len(payload)}")
        except cli_contract.CliContractError as exc:
            problems.append(f"blocked: {exc}")
        time.sleep(0.15)
    finally:
        for proc in procs:
            proc.stop()
        echo.close()
        netns.teardown()
    _vpn_log_evaluation(h, sc, procs, gw, [p for p in procs if p is not gw], problems, detail_parts)


def run_vpn_our_tun_client_to_upstream_tun_server(h: "Harness", sc: Scenario) -> None:
    password = h.password(sc.name)
    echo = UdpEcho()
    procs: list[Proc] = []
    problems: list[str] = []
    detail_parts: list[str] = []
    server: Proc | None = None
    our: Proc | None = None
    netns = Netns(h, "a", host_ip="10.250.0.1", ns_ip="10.250.0.2")
    try:
        try:
            netns.setup()
            listen = free_port("udp")
            server = h.start_proc(
                "upstream-tsubasa-tun-server",
                [
                    h.tool("tsubasa-tun"), "-mode", "server", "-listen", f"0.0.0.0:{listen}",
                    "-tun", "tsubasa-interop-s", "-tun-addr", "10.9.0.1/24", "-password", password, "-v",
                ],
                cwd=h.work_dir,
            )
            procs.append(server)
            our = h.our(
                "vpn-client", "our-vpn-client",
                server=f"10.250.0.1:{listen}", password=password,
                tun_addr="10.9.0.2/24", tun_name="tsubasa-interop-c", routes="10.9.0.1/32",
            )
            procs.append(our)
            payload = echo_payload(h.base_bytes)
            probe_rc, probe_out = h.netns_udp_probe(netns, "10.9.0.1", echo.port, payload, h.echo_timeout)
            if probe_rc != 0 or "PROBE PASS" not in probe_out:
                problems.append("UDP echo to the upstream tsubasa-tun server failed: " + _tail_lines(probe_out, 2))
            else:
                detail_parts.append(f"probe_in_netns=PROBE PASS payload_bytes={len(payload)}")
        except cli_contract.CliContractError as exc:
            problems.append(f"blocked: {exc}")
        time.sleep(0.15)
    finally:
        for proc in procs:
            proc.stop()
        echo.close()
        netns.teardown()
    _vpn_log_evaluation(h, sc, procs, our, [p for p in procs if p is not our], problems, detail_parts)


def run_vpn_multi_client_upstream_to_our_gateway(h: "Harness", sc: Scenario) -> None:
    """Two upstream tsubasa-tun clients (separate netns, own passwords from a peers file) talk through our hub."""
    password_a = "pw-" + secrets.token_hex(12)
    password_b = "pw-" + secrets.token_hex(12)
    procs: list[Proc] = []
    problems: list[str] = []
    detail_parts: list[str] = []
    gw: Proc | None = None
    alpha: Proc | None = None
    beta: Proc | None = None
    responder: Proc | None = None
    net_a = Netns(h, "a", host_ip="10.250.0.1", ns_ip="10.250.0.2")
    net_b = Netns(h, "b", host_ip="10.251.0.1", ns_ip="10.251.0.2")
    responder_port = free_port("udp")
    probe_rc: int | None = None
    probe_out = ""
    try:
        try:
            net_a.setup()
            net_b.setup()
            listen = free_port("udp")
            peers_path = h.run_dir / f"{sc.name}--peers.toml"
            peers_path.write_text(
                "\n".join(
                    [
                        "[alpha]",
                        f'password = "{password_a}"',
                        'ips = ["10.9.0.2"]',
                        "",
                        "[beta]",
                        f'password = "{password_b}"',
                        'ips = ["10.10.0.3"]',
                        "",
                    ]
                ),
                encoding="utf-8",
            )
            gw = h.our(
                "vpn-gateway", "our-vpn-gateway",
                listen=f"0.0.0.0:{listen}", password="",
                tun_addr="10.9.0.1/24", tun_name="tsubasa-interop-gw",
                peers_file=str(peers_path), client_to_client="1",
            )
            procs.append(gw)
            responder = h.start_proc(
                "netns-b-udp-echo",
                [
                    h.ip, "netns", "exec", net_b.name, sys.executable, str(Path(__file__).resolve()),
                    "--internal-udp-echo", str(responder_port), str(h.echo_timeout + 10.0),
                ],
                cwd=h.run_dir,
            )
            procs.append(responder)
            alpha = h.start_proc(
                "upstream-tsubasa-tun-client-alpha",
                [
                    h.tool("tsubasa-tun"), "-mode", "client", "-server", f"10.250.0.1:{listen}",
                    "-tun", "tsubasa-interop-a", "-tun-addr", "10.9.0.2/24",
                    "-routes", "10.10.0.3/32", "-password", password_a, "-v",
                ],
                cwd=h.work_dir,
            )
            procs.append(alpha)
            beta = h.start_proc(
                "upstream-tsubasa-tun-client-beta",
                [
                    h.tool("tsubasa-tun"), "-mode", "client", "-server", f"10.251.0.1:{listen}",
                    "-tun", "tsubasa-interop-b", "-tun-addr", "10.10.0.3/24",
                    "-routes", "10.9.0.2/32", "-password", password_b, "-v",
                ],
                cwd=h.work_dir,
            )
            procs.append(beta)
            payload = echo_payload(h.base_bytes)
            probe_rc, probe_out = h.netns_udp_probe(net_a, "10.10.0.3", responder_port, payload, h.echo_timeout)
            if probe_rc != 0 or "PROBE PASS" not in probe_out:
                problems.append("alpha->beta UDP echo through the hub failed: " + _tail_lines(probe_out, 2))
            else:
                detail_parts.append(f"alpha_to_beta_probe=PROBE PASS payload_bytes={len(payload)}")
        except cli_contract.CliContractError as exc:
            problems.append(f"blocked: {exc}")
        time.sleep(0.15)
    finally:
        for proc in procs:
            proc.stop()
        net_a.teardown()
        net_b.teardown()
    _vpn_log_evaluation(
        h, sc, procs, gw, [p for p in (alpha, beta) if p is not None], problems, detail_parts
    )


# --------------------------------------------------------------------------- fake-TCP over IPv6 scenarios
def run_faketcp_ipv6_scenario(h: "Harness", sc: Scenario) -> None:
    direction = sc.params["direction"]
    password = h.password(sc.name)
    payload = echo_payload(h.base_bytes)
    echo = UdpEcho()
    procs: list[Proc] = []
    problems: list[str] = []
    detail_parts: list[str] = []
    our: Proc | None = None
    up: Proc | None = None
    matched: bytes | None = None
    attempts = 0
    target: tuple[str, int] | None = None
    try:
        try:
            sp = free_port("udp", "ipv6")
            app = free_port("udp")
            if direction == "upstream-client-to-our-server":
                our = h.our(
                    "faketcp-server", "our-server",
                    listen=f"[::1]:{sp}", upstream=f"127.0.0.1:{echo.port}", password=password,
                )
                procs.append(our)
                up = h.start_proc(
                    "upstream-tsubasa-client",
                    [
                        h.tool("tsubasa-client"), "-listen", f"127.0.0.1:{app}",
                        "-server", f"[::1]:{sp}", "-password", password, "-transport", "faketcp", "-v",
                    ],
                )
                procs.append(up)
            else:
                up = h.start_proc(
                    "upstream-tsubasa-server",
                    [
                        h.tool("tsubasa-server"), "-listen", f"[::1]:{sp}",
                        "-upstream", f"127.0.0.1:{echo.port}", "-password", password, "-transport", "faketcp", "-v",
                    ],
                )
                procs.append(up)
                our = h.our(
                    "faketcp-client", "our-client",
                    listen=f"127.0.0.1:{app}", server=f"[::1]:{sp}", password=password,
                )
                procs.append(our)
            target = ("127.0.0.1", app)
        except cli_contract.CliContractError as exc:
            problems.append(f"blocked: {exc}")
        if target is not None:
            matched, attempts = udp_exchange(target, payload, h.echo_timeout, watch=procs)
            if matched is None:
                states = ", ".join(
                    f"{p.label}={'alive' if p.alive() else 'exited(rc=' + str(p.popen.poll()) + ')'}"
                    for p in procs
                )
                problems.append(
                    f"no matching UDP echo over fake-TCP IPv6 within {h.echo_timeout:.0f}s (attempts={attempts}; {states})"
                )
        time.sleep(0.15)
    finally:
        for proc in procs:
            proc.stop()
        echo.close()

    our_log = our.text() if our is not None else ""
    up_log = up.text() if up is not None else ""
    if matched is not None:
        detail_parts.append(
            f"echo_bytes={len(payload)} sha256={hashlib.sha256(payload).hexdigest()} attempts={attempts}"
        )
    if our is not None and up is not None:
        for marker in parsing.missing_markers(our_log, (OUR_HANDSHAKE_MARKER,)):
            problems.append(f"missing {marker!r} in our log")
        up_markers = UPSTREAM_CLIENT_MARKERS if direction == "upstream-client-to-our-server" else UPSTREAM_SERVER_MARKERS
        for marker in parsing.missing_markers(up_log, up_markers):
            problems.append(f"missing {marker!r} in upstream log")
        report = parsing.assess_caps(
            our_log, parsing.ECHO_REQUIRED_CAPS,
            allow_advertised_without_negotiated=(direction == "upstream-client-to-our-server"),
        )
        problems.extend(report.problems)
        detail_parts.append(report.summary())
        problems.extend(_legacy_problems("our log", our_log))
    detail_parts.append("transport=faketcp; endpoint=[::1]")
    if problems:
        detail = "; ".join(problems + detail_parts) + " || logs: " + _tail_of(procs)
        h.record(sc.name, "FAIL", detail)
    else:
        h.record(sc.name, "PASS", "; ".join(detail_parts) + "; pq=post-quantum")


# --------------------------------------------------------------------------- negative scenario
def run_negative_streams_no_fallback(h: "Harness", sc: Scenario) -> None:
    """Our streams client against a real packet-only upstream server must not deliver
    stream data and must not fall back to legacy framing; the upstream log proves the
    session came up in packet mode."""
    password = h.password(sc.name)
    echo = TcpEcho()
    procs: list[Proc] = []
    problems: list[str] = []
    detail_parts: list[str] = []
    up: Proc | None = None
    our: Proc | None = None
    listen_ok = False
    echoed = False
    exchange_error: str | None = None
    try:
        try:
            sp = free_port("udp")
            socks_port = free_port("tcp")
            up = h.start_proc(
                "upstream-tsubasa-server",
                [
                    h.tool("tsubasa-server"), "-listen", f"127.0.0.1:{sp}",
                    "-upstream", f"127.0.0.1:{echo.port}", "-password", password, "-v",
                ],
            )
            procs.append(up)
            time.sleep(0.5)
            our = h.our(
                "streams-client", "our-socks5-client",
                listen=f"127.0.0.1:{socks_port}", server=f"127.0.0.1:{sp}", password=password,
            )
            procs.append(our)
            listen_ok = h.wait_tcp_listener(our, "127.0.0.1", socks_port, 25.0)
            if not listen_ok:
                problems.append(f"our SOCKS5 listener 127.0.0.1:{socks_port} did not become ready")
            else:
                try:
                    socks5_tcp_echo_exchange(
                        "127.0.0.1", socks_port, "127.0.0.1", echo.port, stream_payload(2048), timeout=6.0
                    )
                    echoed = True
                except Exception as exc:  # noqa: BLE001 - expected failure
                    exchange_error = f"{type(exc).__name__}: {exc}"
            # let the upstream server settle/log
            time.sleep(0.5)
        except cli_contract.CliContractError as exc:
            problems.append(f"blocked: {exc}")
    finally:
        for proc in procs:
            proc.stop()
        echo.close()

    up_log = up.text() if up is not None else ""
    our_log = our.text() if our is not None else ""
    if echoed:
        problems.append(
            "our streams client delivered and echoed stream data against a packet-only upstream server (fallback or wrong mode)"
        )
    if up is not None:
        if " up for " not in up_log:
            problems.append("negative control not established: upstream tsubasa-server never logged a session (' up for ')")
        if PACKET_ONLY_UPSTREAM_MARKER not in up_log:
            problems.append("negative control not established: upstream log lacks 'PACKET MODE, NOT STREAMS'")
    if our is not None and listen_ok:
        problems.extend(_legacy_problems("our client log", our_log))
        report = parsing.assess_caps(our_log, parsing.CAP_PQ, require_evidence=False)
        problems.extend(report.problems)
        if any(value & parsing.CAP_STREAM for value in report.negotiated):
            problems.append("negotiated caps include CapStream against a packet-only upstream server")
        if report.negotiated or report.advertised:
            detail_parts.append(report.summary())
        if exchange_error is None and not echoed:
            problems.append("SOCKS5 exchange ended without an error yet without echoed data; expected an explicit failure")
        elif exchange_error is not None:
            detail_parts.append(f"client_failed_as_expected={exchange_error}")
    detail_parts.append("upstream=packet-only (Streams=false)")
    if problems:
        detail = "; ".join(problems + detail_parts) + " || logs: " + _tail_of(procs)
        h.record(sc.name, "FAIL", detail)
    else:
        h.record(sc.name, "PASS", "; ".join(detail_parts) + "; fallback=absent")


# --------------------------------------------------------------------------- registry
SCENARIOS: list[Scenario] = [
    Scenario(
        "echo-upstream-client-to-our-server",
        "Pinned upstream tsubasa-client (defaults) -> our server: UDP echo, Cap312/PQ evidence",
        roles=("udp-server",), tools=("tsubasa-client",), run=run_echo_scenario,
        params={"direction": "upstream-client-to-our-server"},
    ),
    Scenario(
        "echo-our-client-to-upstream-server",
        "Our client (defaults) -> pinned upstream tsubasa-server: UDP echo, Cap312/PQ evidence",
        roles=("udp-client",), tools=("tsubasa-server",), run=run_echo_scenario,
        params={"direction": "our-client-to-upstream-server"},
    ),
    Scenario(
        "wrapper-obfs-upstream-client-to-our-server",
        "Pinned upstream client with -obfs -> our plain server must auto-detect the wrapper",
        roles=("udp-server",), tools=("tsubasa-client",), run=run_echo_scenario,
        params={"direction": "upstream-client-to-our-server", "upstream_flags": ["-obfs"]},
    ),
    Scenario(
        "wrapper-obfs-tls-prefix-upstream-client-to-our-server",
        "Pinned upstream client with -obfs -obfs-prefix tls -> our plain server must auto-detect",
        roles=("udp-server",), tools=("tsubasa-client",), run=run_echo_scenario,
        params={"direction": "upstream-client-to-our-server", "upstream_flags": ["-obfs", "-obfs-prefix", "tls"]},
    ),
    Scenario(
        "wrapper-look-quic-upstream-client-to-our-server",
        "Pinned upstream client with -look quic -look-name cloudflare.com -> our plain server must answer it",
        roles=("udp-server",), tools=("tsubasa-client",), run=run_echo_scenario,
        params={"direction": "upstream-client-to-our-server", "upstream_flags": ["-look", "quic", "-look-name", "cloudflare.com"]},
    ),
    Scenario(
        "wrapper-obfs-our-client-to-upstream-server",
        "Our client with --obfs -> pinned upstream tsubasa-server (auto-detecting) echo",
        roles=("client-obfs",), tools=("tsubasa-server",), run=run_echo_scenario,
        params={"direction": "our-client-to-upstream-server", "our_role": "client-obfs"},
    ),
    Scenario(
        "wrapper-look-quic-our-client-to-upstream-server",
        "Our client initiating a QUIC look -> pinned upstream tsubasa-server (provisional CLI role)",
        roles=("client-look",), tools=("tsubasa-server",), run=run_echo_scenario,
        params={"direction": "our-client-to-upstream-server", "our_role": "client-look"},
    ),
    Scenario(
        "streams-driver-tcp-upstream-to-our-server",
        "Pinned upstream relay.Client OpenStream (generated Go driver, real upstream module) -> our streams server",
        roles=("streams-server",), tools=("interop-stream-client",), run=run_streams_driver_upstream_to_our_server,
        params={"mode": "tcp"},
    ),
    Scenario(
        "streams-driver-udp-upstream-to-our-server",
        "Pinned upstream relay.Client OpenUDP (generated Go driver) -> our streams server: UDP datagram echo",
        roles=("streams-server",), tools=("interop-stream-client",), run=run_streams_driver_upstream_to_our_server,
        params={"mode": "udp"},
    ),
    Scenario(
        "streams-yamabiko-tcp-upstream-to-our-server",
        "Pinned yamabiko SOCKS5 CONNECT over Cap312 streams -> our streams server -> TCP echo",
        roles=("streams-server",), tools=("yamabiko",), run=run_streams_yamabiko_upstream_to_our_server,
        params={"mode": "tcp"},
    ),
    Scenario(
        "streams-yamabiko-udp-upstream-to-our-server",
        "Pinned yamabiko SOCKS5 UDP ASSOCIATE over CapDatagram streams -> our streams server -> UDP echo",
        roles=("streams-server",), tools=("yamabiko",), run=run_streams_yamabiko_upstream_to_our_server,
        params={"mode": "udp"},
    ),
    Scenario(
        "streams-our-client-tcp-to-upstream-server",
        "Our SOCKS5 streams client -> pinned upstream relay server (streams=true) TCP target through generated driver",
        roles=("streams-client",), tools=("interop-relay-server",), run=run_streams_our_client_to_upstream_server,
        params={"mode": "tcp"},
    ),
    Scenario(
        "streams-our-client-udp-to-upstream-server",
        "Our SOCKS5 streams client -> pinned upstream relay server (streams=true) UDP target through generated driver",
        roles=("streams-client",), tools=("interop-relay-server",), run=run_streams_our_client_to_upstream_server,
        params={"mode": "udp"},
    ),
    Scenario(
        "vpn-upstream-tun-client-to-our-gateway",
        "Pinned upstream tsubasa-tun -mode client (in a Linux netns) raw-IP VPN -> our gateway -> UDP echo",
        roles=("vpn-gateway",), tools=("tsubasa-tun",), gates=("vpn-netns",), run=run_vpn_upstream_tun_client_to_our_gateway,
    ),
    Scenario(
        "vpn-our-tun-client-to-upstream-tun-server",
        "Our TUN client (in a Linux netns) -> pinned upstream tsubasa-tun -mode server raw-IP VPN -> UDP echo",
        roles=("vpn-client",), tools=("tsubasa-tun",), gates=("vpn-netns",), run=run_vpn_our_tun_client_to_upstream_tun_server,
    ),
    Scenario(
        "vpn-multi-client-upstream-to-our-gateway",
        "Two pinned upstream tsubasa-tun clients (netns alpha/beta, own peers-file passwords) talk via our multi-client hub",
        roles=("vpn-gateway",), tools=("tsubasa-tun",), gates=("vpn-netns",), run=run_vpn_multi_client_upstream_to_our_gateway,
    ),
    Scenario(
        "faketcp-ipv6-upstream-client-to-our-server",
        "Pinned upstream tsubasa-client -transport faketcp over [::1] -> our fake-TCP server -> UDP echo",
        roles=("faketcp-server",), tools=("tsubasa-client",), gates=("faketcp-ipv6",), run=run_faketcp_ipv6_scenario,
        params={"direction": "upstream-client-to-our-server"},
    ),
    Scenario(
        "faketcp-ipv6-our-client-to-upstream-server",
        "Our fake-TCP client over [::1] -> pinned upstream tsubasa-server -transport faketcp -> UDP echo",
        roles=("faketcp-client",), tools=("tsubasa-server",), gates=("faketcp-ipv6",), run=run_faketcp_ipv6_scenario,
        params={"direction": "our-client-to-upstream-server"},
    ),
    Scenario(
        "negative-streams-client-against-packet-only-upstream",
        "Our streams client against real packet-only tsubasa-server: must fail to deliver, no legacy fallback",
        roles=("streams-client",), tools=("tsubasa-server",), run=run_negative_streams_no_fallback,
    ),
]
SCENARIO_BY_NAME: dict[str, Scenario] = {scenario.name: scenario for scenario in SCENARIOS}


# --------------------------------------------------------------------------- harness
class Harness:
    def __init__(self, args: argparse.Namespace, selected: list[Scenario]) -> None:
        self.args = args
        self.allow_provisional = bool(args.try_provisional)
        self.dotnet = str(args.dotnet)
        self.go = str(args.go)
        self.upstream = Path(args.upstream).resolve()
        self.yamabiko = Path(args.yamabiko).resolve()
        self.work_dir = Path(args.work_dir).resolve()
        self.log_dir = Path(args.log_dir).resolve()
        self.echo_timeout = float(args.echo_timeout)
        self.stream_bytes = int(args.stream_bytes)
        self.datagram_bytes = int(args.datagram_bytes)
        self.datagram_count = int(args.datagram_count)
        self.base_bytes = int(args.base_bytes)
        self.cli_dll = REPO_ROOT / CLI_DLL_RELATIVE
        self.ip = shutil.which("ip") or "ip"
        self.run_token = secrets.token_hex(4)
        started = _dt.datetime.now().strftime("%Y%m%d-%H%M%S")
        self.run_dir = self.log_dir / f"interop-{started}-{os.getpid()}"
        self.run_dir.mkdir(parents=True, exist_ok=True)
        self.results: list[dict[str, Any]] = []
        self.notes: list[str] = []
        self.pins: dict[str, dict[str, Any]] = {}
        self.env = os.environ.copy()
        self.env["GOWORK"] = "off"
        self.env["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1"
        self.env["DOTNET_NOLOGO"] = "1"
        self._help_cache: dict[str, tuple[int, str]] = {}
        self._active: list[Proc] = []
        self.current = ""

        needed = {tool for scenario in selected for tool in scenario.tools}
        self._need_upstream = any(
            tool.startswith("tsubasa-") or tool in drivers.DRIVER_SOURCES for tool in needed
        )
        self._need_yamabiko = "yamabiko" in needed
        if self._need_upstream:
            self._check_checkout(
                "tsubasa", self.upstream, PINNED_TSUBASA,
                allow_other=bool(args.allow_other_upstream), allow_modified=bool(args.allow_modified_upstream),
            )
        if self._need_yamabiko:
            self._check_checkout(
                "yamabiko", self.yamabiko, PINNED_YAMABIKO,
                allow_other=bool(args.allow_other_yamabiko), allow_modified=bool(args.allow_modified_yamabiko),
            )

    # ---- checkouts / builds -------------------------------------------------
    def _git(self, path: Path, *git_args: str) -> subprocess.CompletedProcess:
        git = shutil.which("git") or "git"
        return subprocess.run(
            [git, "-C", str(path), *git_args], capture_output=True, text=True, timeout=60, env=self.env
        )

    def _check_checkout(
        self, label: str, path: Path, pin: str, *, allow_other: bool, allow_modified: bool
    ) -> None:
        if not path.is_dir():
            flag = "--upstream" if label == "tsubasa" else "--yamabiko"
            raise HarnessError(
                f"{label} checkout not found at {path}; pass {flag} PATH pointing at a checkout of commit {pin}"
            )
        head = self._git(path, "rev-parse", "HEAD")
        if head.returncode != 0:
            raise HarnessError(f"{label} checkout {path} is not a git checkout: {head.stderr.strip()}")
        actual = head.stdout.strip()
        dirty = self._git(path, "status", "--porcelain").stdout.strip()
        if actual != pin and not allow_other:
            flag = "--allow-other-upstream" if label == "tsubasa" else "--allow-other-yamabiko"
            raise HarnessError(
                f"{label} checkout {path} is at {actual}, expected pinned {pin}; "
                f"use the pinned checkout (experiments only: {flag})"
            )
        if dirty and not allow_modified:
            flag = "--allow-modified-upstream" if label == "tsubasa" else "--allow-modified-yamabiko"
            raise HarnessError(
                f"{label} checkout {path} has uncommitted changes ({dirty.splitlines()[0]}); "
                f"refusing to build from a modified checkout (experiments only: {flag})"
            )
        self.pins[label] = {"path": str(path), "head": actual, "expected": pin, "dirty": bool(dirty)}
        if actual != pin:
            self.notes.append(f"{label} checkout at {actual} differs from pinned {pin} (explicit override)")
        if dirty:
            self.notes.append(f"{label} checkout is dirty (explicit override)")

    def _run_build(self, cmd: list[str], cwd: Path) -> tuple[int, str]:
        try:
            proc = subprocess.run(
                cmd, cwd=str(cwd), capture_output=True, text=True, timeout=900, env=self.env
            )
            return proc.returncode, (proc.stdout or "") + (proc.stderr or "")
        except FileNotFoundError as exc:
            return 127, f"executable not found: {exc}"
        except subprocess.TimeoutExpired as exc:
            return 124, f"build timed out: {exc}"

    def tool(self, name: str) -> str:
        return str(self.work_dir / "bin" / (name + EXE_SUFFIX))

    def build(self, selected: list[Scenario]) -> None:
        self.work_dir.mkdir(parents=True, exist_ok=True)
        (self.work_dir / "bin").mkdir(exist_ok=True)
        build_log = self.run_dir / "build.log"
        entries: list[str] = []

        def step(cmd: list[str], cwd: Path, what: str) -> None:
            rc, out = self._run_build(cmd, cwd)
            entries.append(f"$ {' '.join(cmd)}\n{out}\n[rc={rc}]\n")
            if rc != 0:
                try:
                    build_log.write_text("\n".join(entries), encoding="utf-8")
                except OSError:
                    pass
                raise HarnessError(
                    f"{what} failed (rc={rc}); see {build_log}: {_tail_lines(out, 4)}"
                )

        step(
            [self.dotnet, "build", str(REPO_ROOT / CLI_CSPROJ_RELATIVE), "-c", "Release", "-v", "minimal", "-nologo"],
            REPO_ROOT, "our CLI build (dotnet build src/TsubasaSharp.Cli -c Release)",
        )
        if not self.cli_dll.exists():
            raise HarnessError(
                f"our CLI build reported success but {self.cli_dll} is missing"
            )

        needed = sorted({tool_name for scenario in selected for tool_name in scenario.tools})
        for tool_name in needed:
            out_bin = self.tool(tool_name)
            if tool_name.startswith("tsubasa-"):
                step(
                    [self.go, "build", "-o", out_bin, f"./cmd/{tool_name}"],
                    self.upstream, f"pinned upstream {tool_name} build",
                )
            elif tool_name == "yamabiko":
                step(
                    [self.go, "build", "-o", out_bin, "./cmd/yamabiko"],
                    self.yamabiko, "pinned yamabiko build",
                )
            elif tool_name in drivers.DRIVER_SOURCES:
                driver_dir = self.work_dir / "drivers" / tool_name
                driver_dir.mkdir(parents=True, exist_ok=True)
                main_go = driver_dir / "main.go"
                source = drivers.DRIVER_SOURCES[tool_name]
                if not main_go.exists() or main_go.read_text(encoding="utf-8") != source:
                    main_go.write_text(source, encoding="utf-8")
                go_mod = driver_dir / "go.mod"
                go_mod_text = drivers.go_mod(str(self.upstream))
                if not go_mod.exists() or go_mod.read_text(encoding="utf-8") != go_mod_text:
                    go_mod.write_text(go_mod_text, encoding="utf-8")
                step([self.go, "mod", "tidy"], driver_dir, f"go mod tidy for generated driver {tool_name}")
                step([self.go, "build", "-o", out_bin, "."], driver_dir, f"generated driver {tool_name} build")
            else:
                raise HarnessError(f"unknown tool {tool_name!r} in scenario definition")
        try:
            build_log.write_text("\n".join(entries), encoding="utf-8")
        except OSError:
            pass

    def require_artifacts(self, selected: list[Scenario]) -> None:
        missing: list[str] = []
        if not self.cli_dll.exists():
            missing.append(str(self.cli_dll))
        needed = sorted({tool_name for scenario in selected for tool_name in scenario.tools})
        for tool_name in needed:
            path = Path(self.tool(tool_name))
            if not path.exists():
                missing.append(str(path))
        if missing:
            raise HarnessError(
                "--no-build was given but required artifacts are missing: " + ", ".join(missing)
                + " (run once without --no-build)"
            )

    # ---- processes / logs ---------------------------------------------------
    def password(self, name: str) -> str:
        return "interop-" + secrets.token_hex(12)

    def start_proc(self, label: str, args: list[Any], cwd: str | Path | None = None) -> Proc:
        path = self.run_dir / f"{self.current}--{label}.log"
        fh = open(path, "wb")
        cmd = [str(arg) for arg in args]
        try:
            popen = subprocess.Popen(
                cmd, cwd=str(cwd or self.work_dir), stdin=subprocess.DEVNULL, stdout=fh,
                stderr=subprocess.STDOUT, env=self.env,
            )
        except OSError as exc:
            fh.write(f"[harness] failed to start: {exc}\n".encode())
            fh.close()
            raise HarnessError(f"failed to start {label}: {exc}") from exc
        proc = Proc(label, cmd, path, fh, popen)
        self._active.append(proc)
        return proc

    def run_logged(self, label: str, args: list[Any], timeout: float, cwd: str | Path | None = None) -> tuple[int, str, Path]:
        path = self.run_dir / f"{self.current}--{label}.log"
        cmd = [str(arg) for arg in args]
        with open(path, "wb") as fh:
            try:
                proc = subprocess.run(
                    cmd, cwd=str(cwd or self.work_dir), stdin=subprocess.DEVNULL, stdout=fh,
                    stderr=subprocess.STDOUT, timeout=timeout, env=self.env,
                )
                rc = proc.returncode
            except subprocess.TimeoutExpired:
                rc = 124
                fh.write(f"\n[harness] command timed out after {timeout}s\n".encode())
            except FileNotFoundError as exc:
                rc = 127
                fh.write(f"\n[harness] executable not found: {exc}\n".encode())
        text = path.read_text(encoding="utf-8", errors="replace")
        return rc, text, path

    def our(self, role: str, label: str, cwd: str | Path | None = None, **values: str) -> Proc:
        merged = dict(VPN_PLACEHOLDERS)
        merged.update(values)
        argv = cli_contract.argv_for(role, allow_provisional=self.allow_provisional, **merged)
        return self.start_proc(label, [self.dotnet, str(self.cli_dll), *argv], cwd=cwd or REPO_ROOT)

    def wait_for_log(self, proc: Proc, needle: str, timeout: float, casefold: bool = False) -> bool:
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            text = proc.text()
            if (needle.lower() in text.lower()) if casefold else (needle in text):
                return True
            if not proc.alive():
                return False
            time.sleep(0.1)
        return False

    def wait_tcp_listener(self, proc: Proc, host: str, port: int, timeout: float) -> bool:
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            try:
                with socket.create_connection((host, port), timeout=0.3):
                    return True
            except OSError:
                pass
            if not proc.alive():
                return False
            time.sleep(0.1)
        return False

    def write_yamabiko_config(self, sc_name: str, password: str, exit_port: int, socks_port: int) -> Path:
        path = self.run_dir / f"{sc_name}--yamabiko.toml"
        lines = [
            f'password = "{password}"',
            f'exits = ["main=127.0.0.1:{exit_port}"]',
            f'socks-listen = "127.0.0.1:{socks_port}"',
            "verbose = true",
            "",
            "[streams]",
            "tcp = true",
            "udp = true",
            "",
        ]
        path.write_text("\n".join(lines), encoding="utf-8")
        return path

    def netns_udp_probe(self, ns: Netns, target: str, port: int, payload: bytes, timeout: float) -> tuple[int, str]:
        cmd = ns.exec_command(
            [
                sys.executable, str(Path(__file__).resolve()), "--internal-udp-probe",
                target, str(port), str(timeout), payload.hex(),
            ]
        )
        try:
            proc = subprocess.run(cmd, capture_output=True, text=True, timeout=timeout + 25.0, env=self.env)
            return proc.returncode, (proc.stdout or "") + (proc.stderr or "")
        except subprocess.TimeoutExpired:
            return 124, f"probe timed out after {timeout + 25.0:.0f}s"
        except OSError as exc:
            return 127, f"failed to start probe in netns: {exc}"

    def _get_help(self, command: str) -> tuple[int, str]:
        if command not in self._help_cache:
            if not self.cli_dll.exists():
                raise HarnessError(f"our CLI dll not found at {self.cli_dll}; run without --no-build")
            try:
                proc = subprocess.run(
                    [self.dotnet, str(self.cli_dll), command, "--help"],
                    capture_output=True, text=True, timeout=60, cwd=str(REPO_ROOT), env=self.env,
                )
                self._help_cache[command] = (proc.returncode, (proc.stdout or "") + "\n" + (proc.stderr or ""))
            except (OSError, subprocess.TimeoutExpired) as exc:
                self._help_cache[command] = (127, f"failed to run help: {exc}")
        return self._help_cache[command]

    # ---- results / execution ------------------------------------------------
    def record(self, name: str, status: str, detail: str, seconds: float = 0.0) -> None:
        self.results.append(
            {"name": name, "status": status, "detail": detail, "seconds": round(seconds, 2)}
        )

    def run_scenario(self, scenario: Scenario) -> None:
        started = time.monotonic()
        self.current = scenario.name
        self._active = []
        try:
            blockers = cli_contract.role_blockers(scenario.roles, allow_provisional=self.allow_provisional)
            if blockers:
                self.record(scenario.name, "FAIL", "blocked: " + " | ".join(blockers), time.monotonic() - started)
                return
            for role in scenario.roles:
                spec = cli_contract.ROLES[role]
                rc, help_text = self._get_help(spec.command)
                if rc != 0:
                    self.record(
                        scenario.name, "FAIL",
                        f"our CLI command '{spec.command} --help' failed with rc={rc}: {_tail_lines(help_text, 2)}",
                        time.monotonic() - started,
                    )
                    return
                unlisted = cli_contract.unlisted_options(role, help_text)
                if unlisted:
                    self.record(
                        scenario.name, "FAIL",
                        f"our CLI '{spec.command} --help' does not list {', '.join(unlisted)} required by "
                        f"cli_contract role '{role}' ({spec.status.value}); the argv in cli_contract.py does not "
                        "match the current parser; no scenario process was run",
                        time.monotonic() - started,
                    )
                    return
            for gate in scenario.gates:
                check = GATES.get(gate)
                if check is None:
                    raise HarnessError(f"unknown gate {gate!r} in scenario {scenario.name}")
                ok, why = check()
                if not ok:
                    self.record(
                        scenario.name, "SKIP",
                        f"environment gate '{gate}': {why} (our-side role(s): "
                        + ", ".join(f"{r}={cli_contract.ROLES[r].status.value}" for r in scenario.roles) + ")",
                        time.monotonic() - started,
                    )
                    return
            assert scenario.run is not None
            scenario.run(self, scenario)
            if not self.results or self.results[-1]["name"] != scenario.name:
                self.record(
                    scenario.name, "FAIL",
                    "internal harness error: scenario returned without recording a result",
                    time.monotonic() - started,
                )
            else:
                self.results[-1]["seconds"] = round(time.monotonic() - started, 2)
        except cli_contract.CliContractError as exc:
            self.record(scenario.name, "FAIL", f"blocked: {exc}", time.monotonic() - started)
        except HarnessError as exc:
            self.record(scenario.name, "FAIL", f"harness setup error: {exc}", time.monotonic() - started)
        except Exception as exc:  # noqa: BLE001 - one scenario must not take the run down
            tb = traceback.format_exc()
            path = self.run_dir / f"{scenario.name}--exception.txt"
            try:
                path.write_text(tb, encoding="utf-8")
            except OSError:
                pass
            self.record(
                scenario.name, "FAIL",
                f"harness exception: {type(exc).__name__}: {exc} (traceback: {path.name})",
                time.monotonic() - started,
            )
        finally:
            for proc in self._active:
                try:
                    proc.stop()
                except Exception:
                    pass
            self._active = []

    def counts(self) -> dict[str, int]:
        counts = {"PASS": 0, "FAIL": 0, "SKIP": 0}
        for result in self.results:
            counts[result["status"]] = counts.get(result["status"], 0) + 1
        return counts

    def summary_text(self) -> str:
        lines = [
            "latest-only upstream interop (real pinned upstream binaries vs our CLI)",
            f"run_dir: {self.run_dir}",
            "pins:",
        ]
        for label, info in self.pins.items():
            lines.append(
                f"  {label}: {info['path']} @ {info['head']} (expected {info['expected']}, dirty={info['dirty']})"
            )
        for note in self.notes:
            lines.append(f"note: {note}")
        lines.append("")
        for result in self.results:
            lines.append(f"{result['status']:4s} {result['name']} ({result['seconds']:.1f}s)")
            lines.append(f"     {result['detail']}")
        counts = self.counts()
        lines.append("")
        lines.append(
            f"total={len(self.results)} pass={counts['PASS']} fail={counts['FAIL']} skip={counts['SKIP']} "
            f"strict={'yes' if self.args.strict else 'no'}"
        )
        lines.append("logs: " + str(self.run_dir))
        return "\n".join(lines) + "\n"

    def results_document(self) -> dict[str, Any]:
        return {
            "run_dir": str(self.run_dir),
            "pins": self.pins,
            "notes": self.notes,
            "counts": self.counts(),
            "results": self.results,
            "provisional_attempted": self.allow_provisional,
        }

    def exit_code(self, strict: bool) -> int:
        counts = self.counts()
        if counts["FAIL"] > 0:
            return 1
        if strict and counts["SKIP"] > 0:
            return 1
        return 0

    def run_all(self, selected: list[Scenario]) -> None:
        total = len(selected)
        for index, scenario in enumerate(selected, 1):
            print(f"[{index}/{total}] {scenario.name} ... ", end="", flush=True)
            self.run_scenario(scenario)
            last = self.results[-1]
            print(f"{last['status']} ({last['seconds']:.1f}s)")
        text = self.summary_text()
        (self.run_dir / "summary.txt").write_text(text, encoding="utf-8")
        (self.run_dir / "results.json").write_text(
            json.dumps(self.results_document(), indent=2), encoding="utf-8"
        )
        print("")
        print(text)


# --------------------------------------------------------------------------- CLI
def _default_shared_tmp() -> Path:
    if REPO_ROOT.parent.name == "worktrees" and REPO_ROOT.parent.parent.name == "tmp":
        return REPO_ROOT.parent.parent
    return Path(tempfile.gettempdir()) / "tsubasa-interop-tmp"


def default_upstream_path() -> Path:
    return _default_shared_tmp() / "upstream-research" / "tsubasa"


def default_yamabiko_path() -> Path:
    return _default_shared_tmp() / "upstream-research" / "yamabiko"


def default_work_dir() -> Path:
    return _default_shared_tmp() / "interop-latest-work"


def default_log_dir() -> Path:
    return _default_shared_tmp() / "interop-latest-logs"


def default_dotnet() -> str:
    found = shutil.which("dotnet")
    if found:
        return found
    candidates = [
        Path.home() / ".dotnet" / f"dotnet{EXE_SUFFIX}",
        Path("/usr/share/dotnet/dotnet"),
        Path("/usr/local/share/dotnet/dotnet"),
    ]
    for candidate in candidates:
        if candidate.exists():
            return str(candidate)
    return "dotnet"


def default_go() -> str:
    found = shutil.which("go")
    if found:
        return found
    local = os.environ.get("LOCALAPPDATA") or str(Path.home() / "AppData" / "Local")
    candidates = [
        Path(local) / "Temp" / "tsubasa-gvisor-go" / "go" / "bin" / f"go{EXE_SUFFIX}",
        Path.home() / "scoop" / "shims" / "go.exe",
        Path("/usr/local/go/bin/go"),
    ]
    for candidate in candidates:
        if candidate.exists():
            return str(candidate)
    return "go"


def select_scenarios(names: list[str]) -> list[Scenario]:
    if not names:
        return list(SCENARIOS)
    selected: list[Scenario] = []
    seen: set[str] = set()
    for name in names:
        scenario = SCENARIO_BY_NAME.get(name)
        if scenario is None:
            raise HarnessError(f"unknown scenario {name!r}; use --list")
        if scenario.name not in seen:
            seen.add(scenario.name)
            selected.append(scenario)
    return selected


def print_scenario_list() -> None:
    for scenario in SCENARIOS:
        print(scenario.name)
        print(
            f"    roles={','.join(scenario.roles) or '-'} tools={','.join(scenario.tools) or '-'} "
            f"gates={','.join(scenario.gates) or '-'}"
        )
        print(f"    {scenario.summary}")


def print_role_list() -> None:
    print("our-side CLI adapter table (cli_contract.py) -- status: supported | awaiting-contract | missing")
    for row in cli_contract.table_rows():
        argv = " ".join(row["argv"]) if row["argv"] else "(no argv)"
        print(f"{row['role']:16s} {row['status']:17s} {argv}")
        if row["reason"]:
            print(f"    {row['reason']}")


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        description="Latest-only upstream compatibility evidence harness (real pinned upstream binaries vs Tsubasa-Sharp CLI).",
        epilog=(
            "Result rules: a missing local feature or an unfinished CLI contract is a FAIL, never a SKIP. "
            "Privilege/platform gates only SKIP scenarios whose our-side role is considered available. "
            "Exit codes: 0 = no FAIL, 1 = at least one FAIL (or any SKIP with --strict), 2 = harness/setup error."
        ),
        formatter_class=argparse.RawDescriptionHelpFormatter,
    )
    parser.add_argument("--upstream", default=str(default_upstream_path()), help="pinned AFK-in-RL/tsubasa checkout (read-only; built into the work dir)")
    parser.add_argument("--yamabiko", default=str(default_yamabiko_path()), help="pinned yamabiko checkout (read-only; built into the work dir)")
    parser.add_argument("--work-dir", default=str(default_work_dir()), help="directory for our CLI build, upstream binaries and generated drivers (must be outside the repository)")
    parser.add_argument("--log-dir", default=str(default_log_dir()), help="directory receiving one interop-<timestamp>-<pid>/ folder per run")
    parser.add_argument("--dotnet", default=default_dotnet(), help="dotnet executable")
    parser.add_argument("--go", default=default_go(), help="go executable used to build the pinned upstream binaries and drivers")
    parser.add_argument("--scenario", action="append", default=[], metavar="NAME", help="run only this scenario (repeatable); default: all")
    parser.add_argument("--list", action="store_true", help="list scenarios and exit")
    parser.add_argument("--list-roles", action="store_true", help="list our-side CLI role table and exit")
    parser.add_argument("--strict", action="store_true", help="treat SKIP as a non-zero outcome")
    parser.add_argument("--no-build", action="store_true", help="reuse artifacts in --work-dir and src/.../bin; fail if any are missing")
    parser.add_argument("--try-provisional", action="store_true", help="attempt candidate argv of roles marked awaiting-contract (the help preflight still rejects options the current parser does not list)")
    parser.add_argument("--allow-other-upstream", action="store_true", help="experiments only: allow an upstream checkout at a different commit")
    parser.add_argument("--allow-modified-upstream", action="store_true", help="experiments only: allow a dirty upstream checkout")
    parser.add_argument("--allow-other-yamabiko", action="store_true", help="experiments only: allow a yamabiko checkout at a different commit")
    parser.add_argument("--allow-modified-yamabiko", action="store_true", help="experiments only: allow a dirty yamabiko checkout")
    parser.add_argument("--echo-timeout", type=float, default=DEFAULT_ECHO_TIMEOUT, help="seconds to retry the UDP echo probe")
    parser.add_argument("--base-bytes", type=int, default=DEFAULT_BASE_BYTES, help="UDP echo payload bytes for direct/wrapper/fake-TCP/VPN scenarios")
    parser.add_argument("--stream-bytes", type=int, default=DEFAULT_STREAM_BYTES, help="TCP payload bytes for Cap312 stream scenarios")
    parser.add_argument("--datagram-bytes", type=int, default=DEFAULT_DATAGRAM_BYTES, help="bytes per UDP datagram for Cap312 stream scenarios (max 1200: one upstream packet)")
    parser.add_argument("--datagram-count", type=int, default=DEFAULT_DATAGRAM_COUNT, help="UDP datagrams echoed per Cap312 stream scenario")
    parser.add_argument("--internal-udp-probe", nargs=4, metavar=("TARGET", "PORT", "TIMEOUT", "PAYLOAD_HEX"), help=argparse.SUPPRESS)
    parser.add_argument("--internal-udp-echo", nargs=2, metavar=("PORT", "TIMEOUT"), help=argparse.SUPPRESS)
    return parser


def main(argv: list[str] | None = None) -> int:
    parser = build_parser()
    args = parser.parse_args(argv)
    if args.internal_udp_probe:
        target, port, timeout, payload_hex = args.internal_udp_probe
        return internal_udp_probe(target, int(port), float(timeout), payload_hex)
    if args.internal_udp_echo:
        port, timeout = args.internal_udp_echo
        return internal_udp_echo(int(port), float(timeout))
    if args.list:
        print_scenario_list()
        return 0
    if args.list_roles:
        print_role_list()
        return 0
    if args.echo_timeout <= 0:
        parser.error("--echo-timeout must be positive")
    if args.base_bytes < 16:
        parser.error("--base-bytes must be at least 16")
    if args.stream_bytes < 16:
        parser.error("--stream-bytes must be at least 16")
    if args.datagram_count < 1:
        parser.error("--datagram-count must be at least 1")
    if not 16 <= args.datagram_bytes <= MAX_DRIVER_DATAGRAM_BYTES:
        parser.error(
            f"--datagram-bytes must be between 16 and {MAX_DRIVER_DATAGRAM_BYTES}: a UDP stream datagram must fit in one upstream packet (MaxDatagram() is under the 1452-byte MaxWire)"
        )
    try:
        selected = select_scenarios(args.scenario)
        harness = Harness(args, selected)
        if args.no_build:
            harness.require_artifacts(selected)
        else:
            harness.build(selected)
        harness.run_all(selected)
        return harness.exit_code(args.strict)
    except HarnessError as exc:
        print(f"interop harness error: {exc}", file=sys.stderr)
        return 2
    except KeyboardInterrupt:
        print("interop harness interrupted", file=sys.stderr)
        return 130


if __name__ == "__main__":
    raise SystemExit(main())
