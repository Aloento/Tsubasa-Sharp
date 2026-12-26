#!/usr/bin/env python3
"""UDP echo + load generator for the Tsubasa parity benchmark.

Standard library only, so the same file runs on Windows, developer Linux
machines and GitHub Actions runners. The driver starts ``echo`` in one
network location and ``load`` in another, then samples process CPU at the
``PHASE measurement_begin`` / ``PHASE measurement_end`` markers printed by
``load``.

Each request and echo carries a magic header, a run id, a phase, a sequence
number and a monotonic timestamp, followed by a deterministic payload pattern.
Only phase-1 (measurement) sends count toward throughput, delivery and RTT;
warm-up traffic primes ARQ/FEC/auto-carrier state and is never reported.
"""

from __future__ import annotations

import argparse
import json
import math
import os
import select
import socket
import struct
import sys
import time

MAGIC = b"TGBPAR1\0"
HEADER = struct.Struct("<8sIBBIQ")  # magic, run_id, phase, flags, seq, send_time_ns
PHASE_WARMUP = 0
PHASE_MEASURE = 1


def split_host_port(value: str) -> tuple[str, int]:
    """Split ``host:port`` or ``[v6]:port`` (without resolving names)."""
    value = value.strip()
    if value.startswith("["):
        host, sep, rest = value[1:].partition("]")
        if not sep or not rest.startswith(":"):
            raise ValueError(f"invalid host:port {value!r}")
        return host, int(rest[1:])
    host, sep, port = value.rpartition(":")
    if not sep or not host:
        raise ValueError(f"invalid host:port {value!r}")
    return host, int(port)


def payload_pattern(payload_bytes: int) -> bytes:
    body_len = payload_bytes - HEADER.size
    if body_len < 8:
        raise ValueError(f"payload-bytes must be at least {HEADER.size + 8}")
    return bytes(((i * 131 + 17) & 0xFF) for i in range(body_len))


def build_packet(body: bytes, run_id: int, phase: int, seq: int, send_time_ns: int) -> bytes:
    return HEADER.pack(MAGIC, run_id & 0xFFFFFFFF, phase & 0xFF, 0, seq & 0xFFFFFFFF, send_time_ns) + body


def parse_echo(packet: bytes, body: bytes, run_id: int) -> tuple[int, int, int, int] | None:
    """Return (phase, seq, send_time_ns, receive_time_ns) or None when invalid."""
    if len(packet) != HEADER.size + len(body):
        return None
    magic, rid, phase, _flags, seq, send_time_ns = HEADER.unpack_from(packet)
    if magic != MAGIC or rid != (run_id & 0xFFFFFFFF):
        return None
    if packet[HEADER.size:] != body:
        return None
    return phase, seq, send_time_ns, time.monotonic_ns()


def percentile(sorted_values: list[float], q: float) -> float | None:
    if not sorted_values:
        return None
    k = max(0, min(len(sorted_values) - 1, math.ceil(q * len(sorted_values)) - 1))
    return sorted_values[k]


def summarize_rtt_ms(rtts_ns: list[int]) -> dict:
    values = sorted(v / 1_000_000.0 for v in rtts_ns)
    if not values:
        return {"samples": 0, "min": None, "mean": None, "p50": None, "p95": None, "p99": None, "max": None}
    return {
        "samples": len(values),
        "min": values[0],
        "mean": sum(values) / len(values),
        "p50": percentile(values, 0.50),
        "p95": percentile(values, 0.95),
        "p99": percentile(values, 0.99),
        "max": values[-1],
    }


def _tune_udp_socket(sock: socket.socket, buffer_bytes: int) -> None:
    for option in (socket.SO_RCVBUF, socket.SO_SNDBUF):
        try:
            sock.setsockopt(socket.SOL_SOCKET, option, int(buffer_bytes))
        except OSError:
            pass


def run_echo(listen: str, buffer_bytes: int) -> int:
    host, port = split_host_port(listen)
    infos = socket.getaddrinfo(host, port, socket.AF_UNSPEC, socket.SOCK_DGRAM, 0, socket.AI_PASSIVE)
    family, socktype, proto, _canonname, sockaddr = infos[0]
    sock = socket.socket(family, socktype, proto)
    _tune_udp_socket(sock, buffer_bytes)
    sock.bind(sockaddr)
    bound = sock.getsockname()
    print("ECHO_READY " + json.dumps({"listen": str(bound[0]) + ":" + str(bound[1]), "pid": os.getpid()}), flush=True)
    while True:
        try:
            data, peer = sock.recvfrom(65535)
        except (BlockingIOError, InterruptedError):
            continue
        except OSError:
            continue
        try:
            sock.sendto(data, peer)
        except OSError:
            pass


def _connect(target: str, buffer_bytes: int) -> socket.socket:
    host, port = split_host_port(target)
    infos = socket.getaddrinfo(host, port, socket.AF_UNSPEC, socket.SOCK_DGRAM)
    family, socktype, proto, _canonname, sockaddr = infos[0]
    sock = socket.socket(family, socktype, proto)
    _tune_udp_socket(sock, buffer_bytes)
    sock.setblocking(False)
    sock.connect(sockaddr)
    return sock


def run_load(args: argparse.Namespace) -> int:
    payload_bytes = int(args.payload_bytes)
    body = payload_pattern(payload_bytes)
    run_id = args.run_id if args.run_id else (os.getpid() & 0xFFFFFFFF)
    windowed = int(args.pps) <= 0
    if windowed and int(args.window) < 1:
        raise ValueError("--window must be >= 1 when --pps is 0")
    duration = max(0.05, float(args.duration))
    warmup = max(0.0, float(args.warmup))
    drain = max(0.0, float(args.drain))
    interval_s = max(0.05, float(args.interval_ms) / 1000.0)
    period = 0.0 if windowed else 1.0 / float(args.pps)
    window = int(args.window) if windowed else 0

    sock = _connect(args.target, int(args.socket_buffer))
    started = time.monotonic()
    warm_end = started + warmup
    started_wall_ns = time.time_ns()
    print("PHASE warmup_begin", flush=True)

    # phase: 0 warmup, 1 measurement, 2 drain
    phase = 0
    warmup_sent = 0
    warmup_echoes = 0
    measure_start: float | None = None
    measure_end: float | None = None
    drain_end: float | None = None
    measure_begin_wall_ns: int | None = None
    measure_end_wall_ns: int | None = None
    drain_end_wall_ns: int | None = None
    next_send = started
    seq_next = 0
    seen = bytearray()
    sent_ts: dict[int, int] = {}
    rtts_ns: list[int] = []
    unique = 0
    sent_total = 0
    duplicates = 0
    invalid_packets = 0
    send_errors = 0
    send_would_block = 0
    recv_errors = 0
    bucket_sent: list[int] = []
    bucket_echoes: list[int] = []
    bucket_rtts: list[list[int]] = []
    echoes_timeline: list[list[int]] = []
    first_echo_wall_ns: int | None = None
    last_echo_wall_ns: int | None = None
    max_echo_gap_ns = 0
    measurement_elapsed_s = 0.0
    last_progress = time.monotonic()

    def run_now_wall() -> int:
        # Map wall clock to the monotonic estimate used by the workload. This
        # keeps receive timestamps aligned with measurement_begin_wall_ns even
        # if the wall clock is adjusted mid-run.
        return measure_begin_wall_ns + int((time.monotonic() - measure_start) * 1_000_000_000)

    def grow_buckets(count: int) -> None:
        while len(bucket_sent) < count:
            bucket_sent.append(0)
            bucket_echoes.append(0)
            bucket_rtts.append([])

    def receive_once() -> bool:
        nonlocal warmup_echoes, duplicates, invalid_packets, recv_errors, unique
        nonlocal first_echo_wall_ns, last_echo_wall_ns, max_echo_gap_ns
        try:
            packet = sock.recv(65535)
        except (BlockingIOError, InterruptedError):
            return False
        except OSError:
            recv_errors += 1
            return False
        parsed = parse_echo(packet, body, run_id)
        if parsed is None:
            invalid_packets += 1
            return True
        pkt_phase, seq, _wire_ns, recv_mono = parsed
        if phase == 0:
            if pkt_phase == 0:
                warmup_echoes += 1
            return True
        if pkt_phase == PHASE_WARMUP:
            # Late warm-up replies are harmless and are never scored.
            return True
        if pkt_phase != PHASE_MEASURE:
            invalid_packets += 1
            return True
        if seq >= len(seen):
            invalid_packets += 1
            return True
        if seen[seq]:
            duplicates += 1
            return True
        sent_at = sent_ts.pop(seq, None)
        if sent_at is None or measure_start is None:
            invalid_packets += 1
            return True
        seen[seq] = 1
        rtt = max(0, recv_mono - sent_at)
        rtts_ns.append(rtt)
        unique += 1
        recv_wall = run_now_wall()
        if args.echo_timeline:
            echoes_timeline.append([recv_wall, rtt])
        if first_echo_wall_ns is None:
            first_echo_wall_ns = recv_wall
        else:
            gap = recv_wall - last_echo_wall_ns
            if gap > max_echo_gap_ns:
                max_echo_gap_ns = gap
        last_echo_wall_ns = recv_wall
        idx = int(((recv_mono / 1_000_000_000.0) - measure_start) / interval_s)
        grow_buckets(idx + 1)
        bucket_echoes[idx] += 1
        bucket_rtts[idx].append(rtt)
        return True

    def send_one(send_phase: int, now_mono: float) -> int:
        """Send one packet. Returns 1 on success, 0 on would-block, -1 on error."""
        nonlocal seq_next, next_send, sent_total, bucket_sent_dummy
        seq = seq_next
        packet = build_packet(body, run_id, send_phase, seq, time.time_ns())
        sent_at = time.monotonic_ns()
        try:
            sent = sock.send(packet)
        except (BlockingIOError, InterruptedError):
            return 0
        except OSError:
            return -1
        if sent != len(packet):
            return -1
        seq_next += 1
        if send_phase == PHASE_MEASURE:
            if seq >= len(seen):
                seen.extend(b"\0" * (seq + 1 - len(seen)))
            sent_ts[seq] = sent_at
            sent_total += 1
            idx = int((now_mono - measure_start) / (interval_s * 1_000_000_000))
            grow_buckets(idx + 1)
            bucket_sent[idx] += 1
        return 1

    # keep the seq next assignment simple for nonlocal above
    bucket_sent_dummy = 0

    finished = False
    while not finished:
        now = time.monotonic()
        if phase == 0 and now >= warm_end:
            phase = 1
            measure_start = now
            measure_end = now + duration
            drain_end = measure_end + drain
            measure_begin_wall_ns = time.time_ns()
            seq_next = 0
            seen = bytearray()
            sent_ts = {}
            rtts_ns = []
            unique = 0
            sent_total = 0
            duplicates = 0
            bucket_sent = []
            bucket_echoes = []
            bucket_rtts = []
            echoes_timeline = []
            first_echo_wall_ns = None
            last_echo_wall_ns = None
            max_echo_gap_ns = 0
            warmup_sent = warmup_sent  # keep value for the report
            next_send = now
            print("PHASE measurement_begin", flush=True)
            continue
        if phase == 1 and now >= measure_end:
            measure_elapsed = max(1e-9, now - measure_start)
            measurement_elapsed_s = measure_elapsed
            measure_end_wall_ns = measure_begin_wall_ns + int(measure_elapsed * 1_000_000_000)
            phase = 2
            print("PHASE measurement_end", flush=True)
            continue
        if phase == 2 and now >= drain_end:
            drain_end_wall_ns = measure_end_wall_ns + int(max(0.0, time.monotonic() - measure_end) * 1_000_000_000)
            print("PHASE drain_end", flush=True)
            finished = True
            break

        # Drain everything currently queued before deciding how many to send.
        received_any = False
        for _ in range(8192):
            if not receive_once():
                break
            received_any = True

        now = time.monotonic()
        # Re-check phase deadlines after the receive burst.
        if phase == 0 and now >= warm_end:
            continue
        if phase == 1 and now >= measure_end:
            continue
        if phase == 2 and now >= drain_end:
            continue

        if phase in (0, 1):
            if windowed:
                if phase == 0:
                    room = window - (warmup_sent - warmup_echoes)
                else:
                    room = window - (sent_total - unique)
                room = min(max(room, 0), 4096)
                for _ in range(room):
                    result = send_one(phase, time.monotonic())
                    if result == 1:
                        if phase == 0:
                            warmup_sent += 1
                        send_would_block = 0
                    elif result == 0:
                        send_would_block += 1
                        break
                    else:
                        send_errors += 1
                        break
            elif now >= next_send:
                result = send_one(phase, now)
                if result == 1:
                    if phase == 0:
                        warmup_sent += 1
                    next_send += period
                    if next_send < now - 0.1:
                        next_send = now + period
                elif result == 0:
                    send_would_block += 1
                    next_send = now + min(period, 0.01)
                else:
                    send_errors += 1
                    next_send = now + min(period, 0.01)

        now = time.monotonic()
        if phase == 0:
            deadline = warm_end
        elif phase == 1:
            deadline = measure_end
        else:
            deadline = drain_end
        wait = max(0.0, deadline - now)
        if phase in (0, 1):
            if windowed:
                if phase == 0:
                    room = window - (warmup_sent - warmup_echoes)
                else:
                    room = window - (sent_total - unique)
                if room <= 0:
                    wait = min(wait, 0.1)
                else:
                    wait = 0.0
            else:
                wait = min(wait, max(0.0, next_send - now))
        wait = min(wait, 0.1)
        if wait <= 0.0:
            # Yield briefly when the loop has no descriptor to wait on.
            if received_any or phase == 2:
                continue
        try:
            select.select([sock], [], [], max(0.0, wait))
        except (OSError, ValueError):
            time.sleep(min(0.001, max(0.0, wait)))
        last_progress = now

    if measure_start is None:
        raise RuntimeError("measurement phase never started")
    elapsed = max(measurement_elapsed_s, 1e-9)
    delivered_bytes = unique * payload_bytes
    sent_bytes = sent_total * payload_bytes
    report = {
        "schema": "tsubasa-parity-workload/1",
        "label": args.label,
        "target": args.target,
        "run_id": run_id,
        "payload_bytes": payload_bytes,
        "header_bytes": HEADER.size,
        "mode": "windowed" if windowed else "paced",
        "pps": None if windowed else int(args.pps),
        "window": window if windowed else None,
        "planned_warmup_s": warmup,
        "planned_duration_s": duration,
        "planned_drain_s": drain,
        "measurement_elapsed_s": elapsed,
        "measurement_begin_wall_ns": measure_begin_wall_ns,
        "measurement_end_wall_ns": measure_end_wall_ns,
        "drain_end_wall_ns": drain_end_wall_ns,
        "run_started_wall_ns": started_wall_ns,
        "sent": sent_total,
        "echoes_unique": unique,
        "lost": sent_total - unique,
        "duplicates": duplicates,
        "delivery_ratio": (unique / sent_total) if sent_total else None,
        "offered_mbps": sent_bytes * 8 / elapsed / 1_000_000,
        "delivered_mbps": delivered_bytes * 8 / elapsed / 1_000_000,
        "bytes_sent": sent_bytes,
        "bytes_echoed": delivered_bytes,
        "rtt_ms": summarize_rtt_ms(rtts_ns),
        "first_echo_wall_ns": first_echo_wall_ns,
        "last_echo_wall_ns": last_echo_wall_ns,
        "max_echo_gap_ms": max_echo_gap_ns / 1_000_000.0,
        "buckets": [
            {
                "t_ms": i * interval_s * 1000.0,
                "sent": bucket_sent[i],
                "echoed": bucket_echoes[i],
                "delivery_ratio": (bucket_echoes[i] / bucket_sent[i]) if bucket_sent[i] else None,
                "rtt_ms_p50": percentile(sorted(v / 1_000_000.0 for v in bucket_rtts[i]), 0.50),
                "rtt_ms_p95": percentile(sorted(v / 1_000_000.0 for v in bucket_rtts[i]), 0.95),
            }
            for i in range(len(bucket_sent))
        ],
        "echoes": echoes_timeline if args.echo_timeline else None,
        "warmup": {"sent": warmup_sent, "echoes": warmup_echoes},
        "errors": {
            "send_errors": send_errors,
            "send_would_block": send_would_block,
            "recv_errors": recv_errors,
            "invalid_packets": invalid_packets,
        },
    }
    report_path = os.path.abspath(args.report)
    os.makedirs(os.path.dirname(report_path), exist_ok=True)
    tmp_path = report_path + ".tmp"
    with open(tmp_path, "w", encoding="utf-8") as handle:
        json.dump(report, handle, indent=2, sort_keys=True)
        handle.write("\n")
    os.replace(tmp_path, report_path)
    summary = {k: report[k] for k in ("sent", "echoes_unique", "delivery_ratio", "delivered_mbps", "rtt_ms", "measurement_elapsed_s")}
    print("RESULT " + json.dumps(summary, sort_keys=True), flush=True)
    return 0


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest="cmd", required=True)
    echo = sub.add_parser("echo", help="UDP echo server (reflects bytes unchanged)")
    echo.add_argument("--listen", required=True, help="HOST:PORT to bind")
    echo.add_argument("--buffer-bytes", type=int, default=8 * 1024 * 1024)
    echo.set_defaults(func=lambda a: run_echo(a.listen, a.buffer_bytes))
    load = sub.add_parser("load", help="offer UDP traffic and record echo metrics")
    load.add_argument("--target", required=True, help="HOST:PORT of the UDP echo endpoint")
    load.add_argument("--report", required=True, help="JSON report path")
    load.add_argument("--label", default="load")
    load.add_argument("--payload-bytes", type=int, default=1200)
    load.add_argument("--duration", type=float, default=8.0, help="measurement seconds")
    load.add_argument("--warmup", type=float, default=1.5)
    load.add_argument("--drain", type=float, default=1.0)
    load.add_argument("--pps", type=int, default=0, help="paced sends per second; 0 = windowed saturation")
    load.add_argument("--window", type=int, default=512, help="in-flight window for windowed mode")
    load.add_argument("--interval-ms", type=float, default=500.0)
    load.add_argument("--echo-timeline", action="store_true", help="record every echo [wall_ns, rtt_ns]")
    load.add_argument("--run-id", type=int, default=0)
    load.add_argument("--socket-buffer", type=int, default=8 * 1024 * 1024)
    load.set_defaults(func=run_load)
    return parser


def main(argv: list[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    try:
        return int(args.func(args))
    except KeyboardInterrupt:
        return 130


if __name__ == "__main__":
    sys.exit(main())
