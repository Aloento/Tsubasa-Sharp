#!/usr/bin/env python3
"""Bounded M3/M4 CLI smoke: relay + socks5 over v2 UDP, with optional obfs TLS.

Used by scripts/interop/run-m1-cli-aot-smoke.ps1 on the published NativeAOT
CLI, and directly with --cli-dll against a framework-dependent CoreCLR build
for local harness validation. Only the Python 3 standard library is used.

For each stage this script starts a real local IPv4 TCP echo target and two
CLI processes (relay, socks5), waits for the documented stderr readiness
lines plus a TCP connect to the SOCKS5 listener, then sends fixed payloads
through a SOCKS5 CONNECT request and checks byte-for-byte echo. All sockets
bind 127.0.0.1 only (no IPv6 or hostname-resolution dependency). Child
processes are terminated and reaped in finally, and the JSON summary is
written for both PASS and FAIL.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import os
import secrets
import platform
import socket
import struct
import subprocess
import sys
import threading
import time
import traceback
from datetime import datetime, timezone
from pathlib import Path

PAYLOAD_SIZES = (1, 1024, 65536, 131072)
PASSWORD = os.environ.get("TSUBASA_TEST_PASSWORD") or secrets.token_urlsafe(24)
STAGES = (
    {
        "key": "m3",
        "name": "m3-relay-socks5",
        "label": "M3 relay+socks5",
        "obfs": False,
        "obfsPrefix": None,
        "obfsLog": "off",
    },
    {
        "key": "m4",
        "name": "m4-obfs-tls-relay-socks5",
        "label": "M4 relay+socks5 (obfs tls)",
        "obfs": True,
        "obfsPrefix": "tls",
        "obfsLog": "TlsRecord",
    },
)


def recv_exact(sock: socket.socket, n: int) -> bytes:
    buf = bytearray()
    while len(buf) < n:
        chunk = sock.recv(n - len(buf))
        if not chunk:
            raise EOFError(f"EOF after {len(buf)}/{n} bytes")
        buf.extend(chunk)
    return bytes(buf)


def payload_for(size: int, seed: str) -> bytes:
    seed_bytes = seed.encode("utf-8")
    chunks = []
    have = 0
    i = 0
    while have < size:
        chunk = hashlib.sha256(seed_bytes + b":" + str(i).encode("ascii")).digest()
        chunks.append(chunk)
        have += len(chunk)
        i += 1
    return b"".join(chunks)[:size]


class PortAllocator:
    def __init__(self) -> None:
        self.used: set[int] = set()

    def next(self) -> int:
        for _ in range(200):
            s = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
            try:
                s.bind(("127.0.0.1", 0))
                port = s.getsockname()[1]
            finally:
                s.close()
            if port not in self.used:
                self.used.add(port)
                return port
        raise RuntimeError("could not allocate a distinct loopback TCP port")


class EchoTarget:
    """Threaded TCP echo target bound to 127.0.0.1 only."""

    def __init__(self, io_timeout: float) -> None:
        self.io_timeout = io_timeout
        self.lock = threading.Lock()
        self.connections = 0
        self.bytes_in = 0
        self.bytes_out = 0
        self.errors: list[str] = []
        self._stop = threading.Event()
        self._handlers: list[threading.Thread] = []
        listener = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        listener.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        listener.bind(("127.0.0.1", 0))
        self.port = listener.getsockname()[1]
        listener.listen(16)
        listener.settimeout(0.1)
        self.listener = listener
        self.thread = threading.Thread(target=self._accept_loop, name="echo-accept", daemon=True)

    def start(self) -> None:
        self.thread.start()

    def _accept_loop(self) -> None:
        while not self._stop.is_set():
            try:
                conn, _ = self.listener.accept()
            except socket.timeout:
                continue
            except OSError as ex:
                if not self._stop.is_set():
                    with self.lock:
                        self.errors.append(f"accept {type(ex).__name__}: {ex}")
                break
            handler = threading.Thread(target=self._serve, args=(conn,), daemon=True)
            with self.lock:
                self._handlers.append(handler)
            handler.start()

    def _serve(self, conn: socket.socket) -> None:
        total_in = 0
        total_out = 0
        try:
            conn.settimeout(self.io_timeout)
            while True:
                data = conn.recv(65536)
                if not data:
                    break
                total_in += len(data)
                conn.sendall(data)
                total_out += len(data)
            try:
                conn.shutdown(socket.SHUT_WR)
            except OSError:
                pass
        except OSError as ex:
            with self.lock:
                self.errors.append(f"echo socket {type(ex).__name__}: {ex}")
        finally:
            with self.lock:
                self.connections += 1
                self.bytes_in += total_in
                self.bytes_out += total_out
            try:
                conn.close()
            except OSError:
                pass

    def wait_connections(self, expected: int, timeout: float = 1.0) -> None:
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            with self.lock:
                if self.connections >= expected:
                    return
            time.sleep(0.02)

    def snapshot(self) -> dict:
        with self.lock:
            return {
                "connections": self.connections,
                "bytesIn": self.bytes_in,
                "bytesOut": self.bytes_out,
                "errors": list(self.errors),
            }

    def stop(self) -> bool:
        self._stop.set()
        try:
            self.listener.close()
        except OSError:
            pass
        self.thread.join(timeout=2.0)
        with self.lock:
            handlers = list(self._handlers)
        for handler in handlers:
            handler.join(timeout=1.5)
        with self.lock:
            leftovers = [h for h in self._handlers if h.is_alive()]
        return not self.thread.is_alive() and not leftovers


class ChildProcess:
    def __init__(self, name: str, cmd: list[str], log_dir: Path, env: dict[str, str]) -> None:
        self.name = name
        self.cmd = cmd
        self.stdout_path = log_dir / f"{name}.out.log"
        self.stderr_path = log_dir / f"{name}.err.log"
        self._out = open(self.stdout_path, "wb")
        self._err = open(self.stderr_path, "wb")
        self.p = subprocess.Popen(cmd, stdout=self._out, stderr=self._err, env=env)

    def alive(self) -> bool:
        return self.p.poll() is None

    def stderr_text(self) -> str:
        try:
            return self.stderr_path.read_text(encoding="utf-8", errors="replace")
        except OSError:
            return ""

    def combined_text(self, limit: int = 3000) -> str:
        parts = []
        for path in (self.stdout_path, self.stderr_path):
            try:
                parts.append(path.read_text(encoding="utf-8", errors="replace"))
            except OSError:
                pass
        text = "".join(parts)
        return text[-limit:] if len(text) > limit else text

    def stop(self, timeout: float = 5.0) -> dict:
        result = {
            "name": self.name,
            "alreadyExited": False,
            "exitCode": None,
            "forcedKill": False,
            "stopped": False,
        }
        if self.p.poll() is not None:
            result["alreadyExited"] = True
        else:
            self.p.terminate()
            try:
                self.p.wait(timeout=timeout)
            except subprocess.TimeoutExpired:
                result["forcedKill"] = True
                self.p.kill()
                try:
                    self.p.wait(timeout=timeout)
                except subprocess.TimeoutExpired:
                    pass
        result["exitCode"] = self.p.poll()
        result["stopped"] = self.p.poll() is not None
        for stream in (self._out, self._err):
            try:
                stream.close()
            except OSError:
                pass
        return result


def wait_for_text(proc: ChildProcess, markers: list[str], timeout: float, what: str) -> str:
    deadline = time.monotonic() + timeout
    last = ""
    while time.monotonic() < deadline:
        text = proc.stderr_text()
        if text:
            last = text
            if all(marker in text for marker in markers):
                return text
        code = proc.p.poll()
        if code is not None:
            time.sleep(0.1)
            text = proc.stderr_text()
            if all(marker in text for marker in markers):
                return text
            raise RuntimeError(f"{proc.name} exited with code {code} before {what}; stderr:\n{text[-2000:]}")
        time.sleep(0.04)
    raise RuntimeError(f"{proc.name} did not log {what} within {timeout:.1f}s; stderr:\n{last[-2000:]}")


def wait_tcp(host: str, port: int, timeout: float, procs: list[ChildProcess], what: str) -> None:
    deadline = time.monotonic() + timeout
    last_error: Exception | None = None
    while time.monotonic() < deadline:
        for proc in procs:
            if not proc.alive():
                raise RuntimeError(f"{proc.name} exited with code {proc.p.poll()} before {what}; stderr:\n{proc.stderr_text()[-2000:]}")
        try:
            probe = socket.create_connection((host, port), timeout=0.3)
            probe.close()
            return
        except OSError as ex:
            last_error = ex
            time.sleep(0.05)
    raise RuntimeError(f"TCP listener {host}:{port} not ready within {timeout:.1f}s ({what}): {last_error}")


def socks5_connect(socks_port: int, target_port: int, timeout: float) -> socket.socket:
    sock = socket.create_connection(("127.0.0.1", socks_port), timeout=timeout)
    sock.settimeout(timeout)
    try:
        sock.sendall(b"\x05\x01\x00")
        greeting = recv_exact(sock, 2)
        if greeting != b"\x05\x00":
            raise RuntimeError(f"SOCKS5 greeting rejected: {greeting.hex()}")
        sock.sendall(b"\x05\x01\x00\x01" + socket.inet_aton("127.0.0.1") + struct.pack("!H", target_port))
        head = recv_exact(sock, 4)
        if head[0] != 5:
            raise RuntimeError(f"bad SOCKS5 reply version: {head.hex()}")
        if head[1] != 0:
            raise RuntimeError(f"SOCKS5 CONNECT rejected REP=0x{head[1]:02x}")
        atyp = head[3]
        if atyp == 1:
            recv_exact(sock, 4)
        elif atyp == 4:
            recv_exact(sock, 16)
        elif atyp == 3:
            recv_exact(sock, recv_exact(sock, 1)[0])
        else:
            raise RuntimeError(f"bad SOCKS5 BND ATYP: {head.hex()}")
        recv_exact(sock, 2)
        return sock
    except Exception:
        sock.close()
        raise


def echo_once(socks_port: int, target_port: int, payload: bytes, timeout: float) -> dict:
    sock = socks5_connect(socks_port, target_port, timeout)
    sock.settimeout(timeout)
    send_errors: list[str] = []

    def send_all() -> None:
        try:
            view = memoryview(payload)
            for offset in range(0, len(payload), 32768):
                sock.sendall(view[offset:offset + 32768])
            sock.shutdown(socket.SHUT_WR)
        except Exception as ex:
            send_errors.append(f"{type(ex).__name__}: {ex}")

    sender = threading.Thread(target=send_all, daemon=True)
    sender.start()
    received = bytearray()
    receive_error = None
    try:
        while len(received) < len(payload):
            try:
                chunk = sock.recv(65536)
            except socket.timeout:
                receive_error = f"timeout after {len(received)}/{len(payload)} bytes"
                break
            except OSError as ex:
                receive_error = f"recv {type(ex).__name__}: {ex}"
                break
            if not chunk:
                receive_error = f"EOF after {len(received)}/{len(payload)} bytes"
                break
            received.extend(chunk)
            if len(received) > len(payload):
                receive_error = f"received too many bytes: {len(received)} > {len(payload)}"
                break
    finally:
        try:
            sock.close()
        except OSError:
            pass
    sender.join(timeout=2.0)
    if sender.is_alive() and not send_errors:
        receive_error = receive_error or "sender thread did not finish"
    exact = (
        len(received) == len(payload)
        and bytes(received) == payload
        and not send_errors
        and receive_error is None
    )
    detail_parts = [f"echoed {len(received)}/{len(payload)} bytes"]
    if exact:
        detail_parts.append("byte-for-byte match")
    elif bytes(received) != payload and len(received) == len(payload):
        detail_parts.append("content mismatch")
    if send_errors:
        detail_parts.append("sender: " + send_errors[0])
    if receive_error:
        detail_parts.append(receive_error)
    return {
        "exact": exact,
        "sentBytes": len(payload),
        "receivedBytes": len(received),
        "sha256": hashlib.sha256(payload).hexdigest(),
        "receivedSha256": hashlib.sha256(bytes(received)).hexdigest(),
        "detail": "; ".join(detail_parts),
    }


def run_stage(args, spec: dict, base_cmd: list[str], log_dir: Path, ports: PortAllocator, global_deadline: float) -> dict:
    started = time.monotonic()
    stage_name = spec["name"]
    key = spec["key"]
    obfs_log = spec["obfsLog"]
    stage = {
        "name": stage_name,
        "label": spec["label"],
        "obfs": {"enabled": spec["obfs"], "prefixStyle": spec["obfsPrefix"], "logStyle": obfs_log},
        "payloadBytes": list(PAYLOAD_SIZES),
        "ports": {},
        "checks": [],
        "checksPassed": 0,
        "checksTotal": 0,
        "totalSentBytes": 0,
        "relayReady": False,
        "socks5Ready": False,
        "tcpReady": False,
        "obfsApplied": False,
        "processesAlive": False,
        "cleanup": {"allStopped": False, "echoServerStopped": False, "processes": []},
        "target": None,
        "logs": {},
        "error": None,
        "passed": False,
        "durationMs": None,
    }
    relay = None
    socks = None
    echo = None
    env = os.environ.copy()
    env.setdefault("TSUBASA_DEBUG", "1")

    def remaining(what: str) -> float:
        left = global_deadline - time.monotonic()
        if left <= 0:
            raise TimeoutError(f"overall timeout before {what}")
        return left

    try:
        echo = EchoTarget(args.io_timeout)
        echo.start()
        relay_port = ports.next()
        socks_port = ports.next()
        stage["ports"] = {"relay": relay_port, "socks5": socks_port, "echo": echo.port}
        relay_cmd = base_cmd + ["relay", "--listen", f"127.0.0.1:{relay_port}", "--password", args.password]
        socks_cmd = base_cmd + ["socks5", "--listen", f"127.0.0.1:{socks_port}", "--server", f"127.0.0.1:{relay_port}", "--password", args.password]
        if spec["obfs"]:
            relay_cmd += ["--obfs", "--obfs-prefix", spec["obfsPrefix"]]
            socks_cmd += ["--obfs", "--obfs-prefix", spec["obfsPrefix"]]

        relay_markers = [f"relay: ready listen=127.0.0.1:{relay_port} capabilities=0x108 stream=TSMS/1 provisional udp=ext-0x10/v1/no-token obfs={obfs_log}"]
        socks_ready_markers = [f"socks5: ready listen=127.0.0.1:{socks_port} relay=127.0.0.1:{relay_port} proxy=socks5+http caps=0x8 stream=TSMS/1"]
        socks_connect_marker = f"socks5: connecting relay=127.0.0.1:{relay_port} capabilities=0x8 stream=TSMS/1 provisional obfs={obfs_log}"

        relay = ChildProcess(f"{key}-relay", relay_cmd, log_dir, env)
        stage["logs"]["relay"] = str(relay.stderr_path.resolve())
        wait_for_text(relay, relay_markers, min(args.startup_timeout, remaining("relay readiness")), "relay ready line")
        stage["relayReady"] = True

        socks = ChildProcess(f"{key}-socks5", socks_cmd, log_dir, env)
        stage["logs"]["socks5"] = str(socks.stderr_path.resolve())
        wait_for_text(socks, socks_ready_markers, min(args.startup_timeout, remaining("socks5 readiness")), "socks5 ready line")
        socks_text = socks.stderr_text()
        if socks_connect_marker not in socks_text:
            raise RuntimeError(f"socks5 launch did not log expected obfs mode ({obfs_log}): missing {socks_connect_marker!r}")
        stage["obfsApplied"] = True
        stage["socks5Ready"] = True
        wait_tcp("127.0.0.1", socks_port, min(2.0, remaining("SOCKS5 TCP readiness")), [relay, socks], "SOCKS5 TCP readiness")
        stage["tcpReady"] = True

        for size in PAYLOAD_SIZES:
            if not relay.alive():
                raise RuntimeError(f"relay exited with code {relay.p.poll()} before {size}B echo; stderr:\n{relay.stderr_text()[-2000:]}")
            if not socks.alive():
                raise RuntimeError(f"socks5 exited with code {socks.p.poll()} before {size}B echo; stderr:\n{socks.stderr_text()[-2000:]}")
            seed = f"{stage_name}:{size}:m3m4-aot"
            payload = payload_for(size, seed)
            io_timeout = min(args.io_timeout, remaining(f"{size}B echo"))
            check_started = time.monotonic()
            check = {
                "name": f"socks5-echo-{size}B",
                "passed": False,
                "payloadBytes": size,
                "sentBytes": 0,
                "receivedBytes": 0,
                "exact": False,
                "sha256": hashlib.sha256(payload).hexdigest(),
                "receivedSha256": None,
                "durationMs": None,
                "detail": None,
            }
            try:
                outcome = echo_once(socks_port, echo.port, payload, io_timeout)
                check.update(outcome)
                check["passed"] = bool(outcome["exact"])
                check["exact"] = bool(outcome["exact"])
                check["detail"] = outcome["detail"]
            except Exception as ex:
                check["detail"] = f"{type(ex).__name__}: {ex}"
            check["durationMs"] = int(round((time.monotonic() - check_started) * 1000))
            stage["checks"].append(check)
            if not check["passed"]:
                stage["logTails"] = {"relay": relay.combined_text(1500), "socks5": socks.combined_text(1500)}
                print(f"FAIL {stage_name} {check['name']}: {check['detail']}", flush=True)
                break
            print(f"PASS {stage_name} {check['name']}: {check['detail']}", flush=True)

        stage["processesAlive"] = relay.alive() and socks.alive()
        if not stage["processesAlive"]:
            stage["error"] = f"relay alive={relay.alive()} socks5 alive={socks.alive()} before cleanup"
        echo.wait_connections(len(stage["checks"]), timeout=min(1.0, max(0.0, global_deadline - time.monotonic())))
    except Exception as ex:
        stage["error"] = f"{type(ex).__name__}: {ex}"
        print(f"FAIL {stage_name}: {stage['error']}", flush=True)
        traceback.print_exc()
    finally:
        cleanup_processes = []
        for proc in (socks, relay):
            if proc is not None:
                cleanup_processes.append(proc.stop())
        echo_stopped = False
        if echo is not None:
            echo_stopped = echo.stop()
        stage["cleanup"] = {
            "allStopped": bool(cleanup_processes) and all(p["stopped"] for p in cleanup_processes) and echo_stopped,
            "echoServerStopped": echo_stopped,
            "processes": cleanup_processes,
            "forcedKill": [p["name"] for p in cleanup_processes if p["forcedKill"]],
        }
        if echo is not None:
            stage["target"] = echo.snapshot()
        else:
            stage["target"] = {"connections": 0, "bytesIn": 0, "bytesOut": 0, "errors": []}
        stage["checksPassed"] = sum(1 for c in stage["checks"] if c["passed"])
        stage["checksTotal"] = len(stage["checks"])
        stage["totalSentBytes"] = sum(c["sentBytes"] for c in stage["checks"])
        if stage["error"] is None and not echo_stopped:
            stage["error"] = "echo target did not stop cleanly"
        if stage["error"] is None and not stage["cleanup"]["allStopped"]:
            stage["error"] = "one or more stage processes did not stop"
        stage["passed"] = (
            stage["error"] is None
            and stage["relayReady"]
            and stage["socks5Ready"]
            and stage["tcpReady"]
            and stage["obfsApplied"]
            and stage["processesAlive"]
            and stage["checksTotal"] > 0
            and stage["checksPassed"] == stage["checksTotal"]
            and stage["checksTotal"] == len(PAYLOAD_SIZES)
            and stage["cleanup"]["allStopped"]
        )
        stage["durationMs"] = int(round((time.monotonic() - started) * 1000))
        if not stage["passed"] and stage["error"] is None:
            stage["error"] = (
                f"checks {stage['checksPassed']}/{stage['checksTotal']} "
                f"relayReady={stage['relayReady']} socks5Ready={stage['socks5Ready']} "
                f"tcpReady={stage['tcpReady']} obfsApplied={stage['obfsApplied']} "
                f"processesAlive={stage['processesAlive']} cleanup={stage['cleanup']['allStopped']}"
            )
    return stage


def parse_args(argv):
    parser = argparse.ArgumentParser(description="Bounded M3/M4 relay+socks5 CLI smoke over loopback IPv4")
    source = parser.add_mutually_exclusive_group(required=True)
    source.add_argument("--binary", help="published native CLI executable")
    source.add_argument("--cli-dll", help="framework-dependent CLI dll (local CoreCLR validation)")
    parser.add_argument("--dotnet", default=os.environ.get("DOTNET", "dotnet"), help="dotnet host used with --cli-dll")
    parser.add_argument("--log-dir", required=True)
    parser.add_argument("--output", required=True)
    parser.add_argument("--password", default=PASSWORD)
    parser.add_argument("--startup-timeout", type=float, default=20.0)
    parser.add_argument("--io-timeout", type=float, default=15.0)
    parser.add_argument("--total-timeout", type=float, default=120.0)
    args = parser.parse_args(argv)
    for name in ("startup_timeout", "io_timeout", "total_timeout"):
        if getattr(args, name) <= 0:
            parser.error(f"--{name.replace('_', '-')} must be positive")
    return args


def main(argv=None) -> int:
    args = parse_args(argv)
    started_wall = datetime.now(timezone.utc)
    started = time.monotonic()
    log_dir = Path(args.log_dir)
    output_path = Path(args.output)
    log_dir.mkdir(parents=True, exist_ok=True)
    output_path.parent.mkdir(parents=True, exist_ok=True)

    summary = {
        "kind": "m3-m4-cli-aot-smoke",
        "status": "FAIL",
        "passed": False,
        "timestampUtc": started_wall.isoformat().replace("+00:00", "Z"),
        "mode": "coreclr-dll" if args.cli_dll else "native-binary",
        "binary": None,
        "cliDll": None,
        "platform": {
            "system": platform.system(),
            "release": platform.release(),
            "machine": platform.machine(),
            "python": platform.python_version(),
        },
        "logDirectory": str(log_dir.resolve()),
        "payloadBytes": list(PAYLOAD_SIZES),
        "totalStages": len(STAGES),
        "passedStages": 0,
        "totalChecks": 0,
        "passedChecks": 0,
        "totalSentBytes": 0,
        "stages": [],
        "cleanup": {"allStopped": True},
        "error": None,
        "durationSeconds": None,
    }
    exit_code = 1
    try:
        if args.cli_dll:
            cli_dll = Path(args.cli_dll)
            if not cli_dll.is_file():
                raise FileNotFoundError(f"CLI dll not found: {cli_dll}")
            summary["cliDll"] = str(cli_dll.resolve())
            base_cmd = [args.dotnet, str(cli_dll.resolve())]
        else:
            binary = Path(args.binary)
            if not binary.is_file():
                raise FileNotFoundError(f"CLI binary not found: {binary}")
            summary["binary"] = str(binary.resolve())
            base_cmd = [str(binary.resolve())]

        global_deadline = started + args.total_timeout
        ports = PortAllocator()
        target = summary["binary"] or summary["cliDll"]
        print(f"m3m4 smoke mode={summary['mode']} target={target} logDir={summary['logDirectory']}", flush=True)
        for spec in STAGES:
            if time.monotonic() >= global_deadline:
                raise TimeoutError("overall timeout before starting " + spec["name"])
            stage = run_stage(args, spec, base_cmd, log_dir, ports, global_deadline)
            summary["stages"].append(stage)

        summary["passedStages"] = sum(1 for s in summary["stages"] if s["passed"])
        summary["totalChecks"] = sum(len(s["checks"]) for s in summary["stages"])
        summary["passedChecks"] = sum(s["checksPassed"] for s in summary["stages"])
        summary["totalSentBytes"] = sum(s["totalSentBytes"] for s in summary["stages"])
        summary["cleanup"]["allStopped"] = all(s["cleanup"]["allStopped"] for s in summary["stages"])
        summary["passed"] = (
            len(summary["stages"]) == len(STAGES)
            and summary["passedStages"] == len(STAGES)
            and summary["totalChecks"] == len(STAGES) * len(PAYLOAD_SIZES)
            and summary["passedChecks"] == summary["totalChecks"]
            and summary["cleanup"]["allStopped"]
        )
        if not summary["passed"] and summary["error"] is None:
            failures = [s["name"] for s in summary["stages"] if not s["passed"]]
            summary["error"] = ("stage failures: " + ", ".join(failures)) if failures else "smoke did not complete all stages"
        summary["status"] = "PASS" if summary["passed"] else "FAIL"
        exit_code = 0 if summary["passed"] else 1
    except Exception as ex:
        summary["error"] = f"{type(ex).__name__}: {ex}"
        summary["passed"] = False
        summary["status"] = "FAIL"
        exit_code = 1
        print(f"FAIL m3m4 smoke: {summary['error']}", flush=True)
        traceback.print_exc()
    finally:
        summary["durationSeconds"] = round(time.monotonic() - started, 2)
        try:
            output_path.write_text(json.dumps(summary, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
        except OSError as ex:
            exit_code = 1
            summary["status"] = "FAIL"
            summary["passed"] = False
            print(f"could not write summary {output_path}: {ex}", file=sys.stderr, flush=True)

    for stage in summary["stages"]:
        print(
            f"{'PASS' if stage['passed'] else 'FAIL'} {stage['name']}: checks={stage['checksPassed']}/{stage['checksTotal']} "
            f"bytes={stage['totalSentBytes']} relayReady={stage['relayReady']} socks5Ready={stage['socks5Ready']} "
            f"obfsApplied={stage['obfsApplied']} cleanup={stage['cleanup']['allStopped']}"
            + (f" error={stage['error']}" if stage["error"] else ""),
            flush=True,
        )
    print(
        f"M3M4_CLI_SMOKE {summary['status']} stages={summary['passedStages']}/{summary['totalStages']} "
        f"checks={summary['passedChecks']}/{summary['totalChecks']} bytes={summary['totalSentBytes']} summary={output_path}",
        flush=True,
    )
    return exit_code


if __name__ == "__main__":
    sys.exit(main())
