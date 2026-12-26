"""Tests for workload.py helpers (and a short real loopback smoke run)."""

from __future__ import annotations

import json
import os
import socket
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))

import workload  # noqa: E402


class PacketTests(unittest.TestCase):
    def test_payload_pattern_is_deterministic_and_sized(self):
        a = workload.payload_pattern(256)
        b = workload.payload_pattern(256)
        self.assertEqual(a, b)
        self.assertEqual(len(a), 256 - workload.HEADER.size)
        with self.assertRaises(ValueError):
            workload.payload_pattern(workload.HEADER.size + 4)

    def test_build_and_parse_roundtrip(self):
        body = workload.payload_pattern(512)
        packet = workload.build_packet(body, 1234, 1, 77, 999999)
        parsed = workload.parse_echo(packet, body, 1234)
        self.assertIsNotNone(parsed)
        phase, seq, sent, received = parsed
        self.assertEqual((phase, seq, sent), (1, 77, 999999))
        self.assertGreater(received, 0)

    def test_parse_rejects_wrong_run_payload_or_length(self):
        body = workload.payload_pattern(300)
        packet = workload.build_packet(body, 55, 1, 3, 10)
        self.assertIsNone(workload.parse_echo(packet, body, 56))
        self.assertIsNone(workload.parse_echo(packet + b"x", body, 55))
        mutated = bytearray(packet)
        mutated[-1] ^= 0xFF
        self.assertIsNone(workload.parse_echo(bytes(mutated), body, 55))
        truncated = packet[:-1]
        self.assertIsNone(workload.parse_echo(truncated, body, 55))

    def test_split_host_port(self):
        self.assertEqual(workload.split_host_port("127.0.0.1:41000"), ("127.0.0.1", 41000))
        self.assertEqual(workload.split_host_port("[::1]:8080"), ("::1", 8080))
        with self.assertRaises(ValueError):
            workload.split_host_port("nohost")


class StatsTests(unittest.TestCase):
    def test_percentile_nearest_rank(self):
        values = [1.0, 2.0, 3.0, 4.0, 5.0]
        self.assertIsNone(workload.percentile([], 0.5))
        self.assertEqual(workload.percentile(values, 0.50), 3.0)
        self.assertEqual(workload.percentile(values, 0.95), 5.0)
        self.assertEqual(workload.percentile(values, 0.01), 1.0)
        self.assertEqual(workload.percentile(values, 1.0), 5.0)

    def test_summarize_rtt_ms(self):
        rtts = [1_000_000, 2_000_000, 3_000_000, 4_000_000, 5_000_000]
        stats = workload.summarize_rtt_ms(rtts)
        self.assertEqual(stats["samples"], 5)
        self.assertEqual(stats["min"], 1.0)
        self.assertEqual(stats["max"], 5.0)
        self.assertAlmostEqual(stats["mean"], 3.0)
        self.assertEqual(stats["p50"], 3.0)
        self.assertEqual(stats["p95"], 5.0)
        empty = workload.summarize_rtt_ms([])
        self.assertEqual(empty["samples"], 0)
        self.assertIsNone(empty["p50"])


@unittest.skipUnless(os.environ.get("TSUBASA_PARITY_SKIP_NET_TESTS") != "1", "network tests disabled by env")
class LoopbackSmokeTest(unittest.TestCase):
    """One real echo + load on host loopback (roughly 1.5 s of traffic)."""

    def test_echo_and_load_paced(self):
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as probe:
            probe.bind(("127.0.0.1", 0))
            port = probe.getsockname()[1]
        echo = subprocess.Popen(
            [sys.executable, "-u", str(ROOT / "workload.py"), "echo", "--listen", f"127.0.0.1:{port}"],
            stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True,
        )
        try:
            ready = echo.stdout.readline() if echo.stdout is not None else ""
            self.assertIn("ECHO_READY", ready, ready)
            with tempfile.TemporaryDirectory(prefix="pb-workload-test-") as tmp:
                report_path = Path(tmp) / "load.json"
                proc = subprocess.run(
                    [
                        sys.executable, "-u", str(ROOT / "workload.py"), "load",
                        "--target", f"127.0.0.1:{port}", "--report", str(report_path),
                        "--duration", "0.8", "--warmup", "0.2", "--drain", "0.4", "--pps", "200",
                        "--echo-timeline",
                    ],
                    capture_output=True, text=True, timeout=30,
                )
                self.assertEqual(proc.returncode, 0, proc.stderr[-1000:] + proc.stdout[-1000:])
                for marker in ("PHASE measurement_begin", "PHASE measurement_end"):
                    self.assertIn(marker, proc.stdout)
                report = json.loads(report_path.read_text(encoding="utf-8"))
                self.assertEqual(report["schema"], "tsubasa-parity-workload/1")
                self.assertGreater(report["sent"], 100)
                self.assertLess(report["sent"], 260)
                self.assertGreater(report["delivery_ratio"], 0.9)
                self.assertEqual(report["echoes_unique"], len(report["echoes"] or []))
                self.assertEqual(report["errors"]["invalid_packets"], 0)
                self.assertEqual(report["duplicates"], 0)
                self.assertGreater(report["rtt_ms"]["samples"], 100)
                self.assertIsNotNone(report["rtt_ms"]["p50"])
                self.assertGreater(report["delivered_mbps"], 0.0)
        finally:
            echo.kill()
            echo.wait(timeout=10)
            if echo.stdout is not None:
                echo.stdout.close()


if __name__ == "__main__":
    unittest.main()
