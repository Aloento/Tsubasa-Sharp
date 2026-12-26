"""Tests for runner helpers that do not need root, netem, or real processes."""

from __future__ import annotations

import json
import os
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))

import benchlib  # noqa: E402
import runner  # noqa: E402
from benchlib import Scenario, aggregate_results, builtin_adapters, make_scenarios  # noqa: E402


def _cfg(**overrides):
    values = dict(suite="netem", out_dir=Path("unused"), adapters=[], scenarios=[], upstream_bin="x", upstream_src="x")
    values.update(overrides)
    return runner.RunConfig(**values)


class FaultAnalysisTests(unittest.TestCase):
    def _blackout_report(self):
        buckets = [
            {"t_ms": i * 500, "sent": 10, "echoed": 0 if i in (7, 8) else 10}
            for i in range(20)
        ]
        echoes = [
            [3_010_000_000, 10_000_000],   # normal pre-fault echo
            [3_550_000_000, 150_000_000],  # sent before outage, arrived 50ms into it
            [4_600_000_000, 80_000_000],  # first echo sent after qdisc restore
        ]
        return {
            "measurement_begin_wall_ns": 0,
            "measurement_end_wall_ns": 10_000_000_000,
            "drain_end_wall_ns": 11_000_000_000,
            "buckets": buckets,
            "echoes": echoes,
        }

    def test_blackout_recovery_and_post_fault_delivery(self):
        metrics, detail = runner.analyze_fault(self._blackout_report(), "blackout", 3_500_000_000, 4_500_000_000)
        self.assertEqual(metrics["recovery_ms"], 100.0)
        self.assertEqual(metrics["outage_echoes"], 1)
        self.assertEqual(metrics["fault_duration_ms"], 1000.0)
        self.assertEqual(metrics["echoes_after_fault"], 1)
        self.assertEqual(metrics["post_fault_delivery_ratio"], 1.0)
        self.assertEqual(detail["post_fault_bucket_sent"], 100)
        self.assertEqual(detail["post_fault_bucket_echoed"], 100)
        self.assertEqual(detail["recovery_reference"], "qdisc_restore")

    def test_blackout_without_post_restore_echo_has_no_recovery(self):
        report = self._blackout_report()
        report["echoes"] = report["echoes"][:2]
        metrics, _ = runner.analyze_fault(report, "blackout", 3_500_000_000, 4_500_000_000)
        self.assertIsNone(metrics["recovery_ms"])
        self.assertEqual(metrics["echoes_after_fault"], 0)

    def test_blackout_requires_restore_timestamp(self):
        with self.assertRaises(runner.CaseError):
            runner.analyze_fault(self._blackout_report(), "blackout", 3_500_000_000)
        with self.assertRaises(runner.CaseError):
            runner.analyze_fault(self._blackout_report(), "meteor", 3_500_000_000, 4_500_000_000)

    def test_udp_block_ignores_stale_echoes_and_records_counter_deltas(self):
        report = {
            "measurement_begin_wall_ns": 0,
            "measurement_end_wall_ns": 26_000_000_000,
            "drain_end_wall_ns": 28_000_000_000,
            "buckets": [],
            "echoes": [
                [6_100_000_000, 60_000_000],   # sent 6.04s: in flight when UDP was blocked
                [12_050_000_000, 50_000_000],  # sent 12.0s: TCP carrier traffic
            ],
        }
        before = {"tcp_packets": 100, "tcp_bytes": 10000, "udp_chain_packets": 5, "udp_chain_bytes": 500}
        after = {"tcp_packets": 142, "tcp_bytes": 18400, "udp_chain_packets": 8, "udp_chain_bytes": 800}
        metrics, detail = runner.analyze_fault(report, "udp_block", 6_000_000_000, None, before, after)
        self.assertEqual(metrics["recovery_ms"], 6050.0)
        self.assertEqual(metrics["echoes_after_fault"], 1)
        self.assertEqual(metrics["fault_duration_ms"], 22000.0)
        self.assertEqual(metrics["tcp_forwarded_packets"], 42)
        self.assertEqual(metrics["tcp_forwarded_bytes"], 8400)
        self.assertEqual(metrics["udp_dropped_packets_after_fault"], 3)
        self.assertEqual(detail["grace_ms"], 250.0)
        self.assertEqual(detail["counter_delta"], {"tcp_packets": 42, "tcp_bytes": 8400, "udp_chain_packets": 3, "udp_chain_bytes": 300})
        self.assertEqual(before["tcp_packets"], 100)
        self.assertEqual(after["tcp_packets"], 142)
        # The stale echo proves data was in flight, but is not recovery evidence.
        self.assertIsNone(metrics["post_fault_delivery_ratio"])
        self.assertNotIn("outage_echoes", metrics)

    def test_post_fault_bucket_ratio_uses_half_open_guard(self):
        report = {
            "measurement_begin_wall_ns": 0,
            "measurement_end_wall_ns": 10_000_000_000,
            "buckets": [
                {"t_ms": 4000, "sent": 100, "echoed": 0},   # before threshold
                {"t_ms": 4500, "sent": 10, "echoed": 8},    # included
                {"t_ms": 5000, "sent": 10, "echoed": 10},   # included
                {"t_ms": 9500, "sent": 999, "echoed": 999},  # inside 1s tail guard
            ],
        }
        ratio, sent, echoed = runner._post_fault_bucket_ratio(report, 4_500_000_000)
        self.assertAlmostEqual(ratio, 18 / 20)
        self.assertEqual((sent, echoed), (20, 18))
        self.assertEqual(runner._post_fault_bucket_ratio({}, 0), (None, 0, 0))


class ProcessTests(unittest.TestCase):
    def test_process_tree_cpu_for_own_process_is_non_negative(self):
        value = runner.process_tree_cpu_seconds(os.getpid())
        self.assertIsNotNone(value)
        self.assertGreaterEqual(value, 0.0)
        self.assertEqual(runner.process_tree_cpu_seconds(-1), None)

    def test_sanitize_json_replaces_non_finite_floats(self):
        payload = {"a": float("nan"), "b": [float("inf"), -float("inf"), 1.5, {"c": float("nan")}], "d": "x"}
        clean = runner.sanitize_json(payload)
        self.assertEqual(clean, {"a": None, "b": [None, None, 1.5, {"c": None}], "d": "x"})
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "out.json"
            runner.write_json(path, {"ok": 1.0, "bad": float("nan")})
            self.assertNotIn("NaN", path.read_text(encoding="utf-8"))
            self.assertEqual(json.loads(path.read_text(encoding="utf-8")), {"ok": 1.0, "bad": None})

    def test_tail_shortens_long_text(self):
        text = "\n".join(f"line {i}" for i in range(100))
        short = runner.tail(text, lines=3, chars=1000)
        self.assertIn("line 99", short)
        self.assertNotIn("line 0\n", short)
        self.assertLessEqual(len(runner.tail("x" * 5000, lines=5, chars=120)), 200)


class PreflightTests(unittest.TestCase):
    def setUp(self):
        self.upstream = builtin_adapters()["upstream-direct"]
        self.ours = builtin_adapters()["our-direct"]
        self.env = {"is_root": True, "netem_available": True, "tun_device": False}

    def test_capability_gaps_are_skipped_with_reasons(self):
        scenarios = {s.id: s for s in make_scenarios("netem")}
        carrier = scenarios["carrier-udp-block-auto"]
        reason = runner.preflight_skip(carrier, self.ours, _cfg(), self.env)
        self.assertIn("does not support carrier", reason)
        self.assertIn("auto", reason)
        self.assertIn("lacks netem", runner.preflight_skip(scenarios["loss-05-fec"], self.ours, _cfg(), {**self.env, "netem_available": False}))
        self.assertIn("root", runner.preflight_skip(scenarios["loss-05-fec"], self.ours, _cfg(), {**self.env, "is_root": False}))
        self.assertIsNone(runner.preflight_skip(scenarios["loss-05-fec"], self.ours, _cfg(), self.env))
        self.assertIsNone(runner.preflight_skip(scenarios["loss-05-fec"], self.upstream, _cfg(), self.env))

    def test_fake_tcp_requires_root_and_declared_carrier(self):
        scenario = Scenario(id="fake", suite="netem", setting="fec", transport="fake-tcp")
        self.assertIsNone(runner.preflight_skip(scenario, self.upstream, _cfg(), self.env))
        self.assertIn("requires root", runner.preflight_skip(scenario, self.upstream, _cfg(), {**self.env, "is_root": False}))
        self.assertIn("does not support carrier", runner.preflight_skip(scenario, self.ours, _cfg(), self.env))
        missing_setting = Scenario(id="x", suite="netem", setting="turbo", transport="udp")
        self.assertIn("has no profile", runner.preflight_skip(missing_setting, self.upstream, _cfg(), self.env))

    def test_tun_adapter_needs_netem_tun_device_and_root(self):
        tun = builtin_adapters()["upstream-tun"]
        scenario = make_scenarios("netem")[0]
        self.assertIn("loopback suite is direct-mode only", runner.preflight_skip(scenario, tun, _cfg(suite="loopback"), self.env))
        self.assertIn("needs /dev/net/tun", runner.preflight_skip(scenario, tun, _cfg(), self.env))
        self.assertIn("needs root", runner.preflight_skip(scenario, tun, _cfg(), {**self.env, "is_root": False, "tun_device": True}))
        self.assertIsNone(runner.preflight_skip(scenario, tun, _cfg(), {**self.env, "tun_device": True}))

    def test_fault_scenario_is_skipped_when_effective_duration_cannot_cover_it(self):
        recovery = next(s for s in make_scenarios("netem") if s.id == "recovery-blackout-3s-fec")
        at_s = recovery.fault["at_s"]
        too_short = _cfg(upstream_bin="x", duration=at_s + recovery.fault["duration_s"] + 0.1)
        reason = runner.preflight_skip(recovery, self.upstream, too_short, self.env)
        self.assertIn("fault window", reason)
        effective = runner._effective_scenario(recovery, _cfg(duration=60.0, warmup=0.3, drain=0.4))
        self.assertEqual((effective.duration_s, effective.warmup_s, effective.drain_s), (60.0, 0.3, 0.4))
        self.assertNotEqual(recovery.duration_s, 60.0)

    def test_linux_preflight_does_not_claim_netem_without_probe(self):
        info = __import__("linux_env").linux_preflight(probe_netns=False)
        self.assertIn("system", info)
        self.assertIn("tools", info)
        self.assertIn("netem_available", info)
        self.assertIsInstance(info["reasons"], list)
        if sys.platform != "linux":
            self.assertFalse(info["netem_available"])
            self.assertIn("not Linux", info["reasons"])


class SavedRunComparisonTests(unittest.TestCase):
    def _summary(self, adapter, values):
        results = [
            {
                "scenario_id": "s1", "adapter": adapter, "round": i + 1, "status": "ok", "mode": "netem",
                "setting": "fec", "transport": "udp",
                "metrics": {"delivered_mbps": float(values[i]), "delivery_ratio": 1.0, "tunnel_cpu_pct": 120.0},
            }
            for i in range(len(values))
        ]
        return {
            "schema": "tsubasa-parity-run/1",
            "generated_at": "2026-01-01T00:00:00Z",
            "suite": "netem",
            "options": {"rounds": len(values)},
            "environment": {},
            "adapters": [{"id": adapter, "mode": "direct"}],
            "scenario_matrix": [{"id": "s1"}],
            "results": results,
            "aggregates": aggregate_results(results),
            "comparisons": [],
        }

    def test_auto_pairs_and_compare_saved_runs(self):
        baseline = self._summary("upstream-direct", [100, 101, 102])
        candidate = self._summary("our-direct", [95, 96, 97])
        self.assertEqual(runner.auto_pairs_across_runs(baseline, candidate), [("upstream-direct", "our-direct")])
        with tempfile.TemporaryDirectory() as tmp:
            base_path = Path(tmp) / "base.json"
            cand_path = Path(tmp) / "cand.json"
            out_path = Path(tmp) / "cmp.json"
            base_path.write_text(json.dumps(baseline), encoding="utf-8")
            cand_path.write_text(json.dumps(candidate), encoding="utf-8")
            payload = runner.compare_saved_runs(base_path, cand_path, None, out_path)
            self.assertEqual(payload["schema"], "tsubasa-parity-comparison/1")
            self.assertEqual(payload["pairs"], [["upstream-direct", "our-direct"]])
            metrics = payload["comparisons"][0]["metrics"]
            self.assertEqual(metrics["delivered_mbps"]["signal"], "regression_signal")
            self.assertEqual(metrics["tunnel_cpu_pct"]["signal"], "within_variance")
            self.assertEqual(json.loads(out_path.read_text(encoding="utf-8"))["pairs"], [["upstream-direct", "our-direct"]])
            with self.assertRaises(runner.RunnerError):
                runner.compare_saved_runs(base_path, cand_path, [("nope", "our-direct")])
            other = self._summary("our-final-direct", [90, 91, 92])
            other_path = Path(tmp) / "other.json"
            other_path.write_text(json.dumps(other), encoding="utf-8")
            # A final-CLI candidate id can auto-pair with any upstream adapter of the same mode.
            self.assertEqual(runner.auto_pairs_across_runs(baseline, other), [("upstream-direct", "our-final-direct")])
            other["adapters"][0]["mode"] = "tun"
            other_path.write_text(json.dumps(other), encoding="utf-8")
            self.assertEqual(runner.auto_pairs_across_runs(baseline, other), [])
            with self.assertRaises(runner.RunnerError):
                runner.compare_saved_runs(base_path, other_path)
            broken = Path(tmp) / "broken.json"
            broken.write_text(json.dumps({"schema": "other"}), encoding="utf-8")
            with self.assertRaises(runner.RunnerError):
                runner.load_summary(broken)


if __name__ == "__main__":
    unittest.main()
