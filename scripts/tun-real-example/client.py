#!/usr/bin/env python3
"""Real Linux kernel TCP client for the TUN/VpnHood echo harness.

Connects an ordinary AF_INET/SOCK_STREAM socket to the peer address served by
VpnHood behind the TUN device, sends a deterministic payload while a reader
thread receives concurrently, half-closes with SHUT_WR, waits for EOF (the
server FIN), and verifies that every echoed byte matches.
"""
import hashlib
import socket
import sys
import threading
import time


def build_payload(size: int) -> bytes:
    header = b"tsubasa-real-tun-echo\0"
    if size <= len(header):
        return header[:size]
    body_len = size - len(header)
    body = bytes(((i * 37 + (i >> 8) * 17 + 11) & 0xFF) for i in range(body_len))
    return header + body


def main() -> int:
    if len(sys.argv) < 3:
        print("usage: client.py PEER_IP PORT [PAYLOAD_BYTES]", flush=True)
        return 2
    peer = sys.argv[1]
    port = int(sys.argv[2])
    size = int(sys.argv[3]) if len(sys.argv) > 3 else 65536
    if size <= 0:
        print("payload size must be positive", flush=True)
        return 2

    payload = build_payload(size)
    payload_sha = hashlib.sha256(payload).hexdigest()
    print(f"CLIENT: peer={peer}:{port} payload_bytes={len(payload)} payload_sha256={payload_sha}", flush=True)

    sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    sock.settimeout(20.0)
    received = bytearray()
    recv_error = []
    started = time.monotonic()

    def reader():
        try:
            while True:
                chunk = sock.recv(65536)
                if not chunk:
                    break
                received.extend(chunk)
        except BaseException as exc:  # report and end the reader thread
            recv_error.append(f"{type(exc).__name__}: {exc}")

    try:
        print("CLIENT: connecting (timeout 20s) ...", flush=True)
        sock.connect((peer, port))
        print(
            f"CLIENT: CONNECTED local={sock.getsockname()} peer={sock.getpeername()} "
            f"elapsed={time.monotonic() - started:.3f}s", flush=True)
        thread = threading.Thread(target=reader, name="echo-reader", daemon=True)
        thread.start()

        sent = 0
        chunk_size = 8192
        for offset in range(0, len(payload), chunk_size):
            chunk = payload[offset:offset + chunk_size]
            sock.sendall(chunk)
            sent += len(chunk)
        print(f"CLIENT: SENT bytes={sent} chunks={(sent + chunk_size - 1) // chunk_size}; shutdown(SHUT_WR)", flush=True)
        sock.shutdown(socket.SHUT_WR)

        thread.join(timeout=15.0)
        if thread.is_alive():
            print("CLIENT: ERROR reader thread did not finish within 15s", flush=True)
            return 1
        if recv_error:
            print(f"CLIENT: ERROR recv: {recv_error[0]}", flush=True)
            return 1

        got = bytes(received)
        got_sha = hashlib.sha256(got).hexdigest()
        elapsed = time.monotonic() - started
        print(f"CLIENT: RECV EOF bytes={len(got)} sha256={got_sha} elapsed={elapsed:.3f}s", flush=True)
        if got == payload:
            print(f"CLIENT: ECHO-MATCH sha256={got_sha} elapsed={elapsed:.3f}s", flush=True)
            return 0

        print(f"CLIENT: MISMATCH expected_bytes={len(payload)} expected_sha256={payload_sha} "
              f"got_bytes={len(got)} got_sha256={got_sha}", flush=True)
        for i in range(min(len(got), len(payload))):
            if got[i] != payload[i]:
                print(f"CLIENT: first-diff index={i} expected=0x{payload[i]:02x} got=0x{got[i]:02x}", flush=True)
                break
        return 1
    except BaseException as exc:
        print(f"CLIENT: ERROR {type(exc).__name__}: {exc} elapsed={time.monotonic() - started:.3f}s", flush=True)
        return 1
    finally:
        sock.close()
        print("CLIENT: socket closed", flush=True)


if __name__ == "__main__":
    raise SystemExit(main())
