"""Unit tests for benchlib: adapters, scenario matrix, stats, comparisons, report."""

from __future__ import annotations

import json
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))

import benchlib  # noqa: E402
from benchlib import (  # noqa: E402
    Adapter,
    AdapterError,
    Scenario,
    adapter_from_dict,
    aggregate_results,
    auto_comparison_pairs,
    builtin_adapters,
    compare_metric,
    describe,
    make_scenarios,
    netem_spec,
    parse_pairs,
    render_tokens,
    scenario_netem_text,
    select_adapters,
)


class AdapterTests(unittest.TestCase):
    def test_builtin_adapters_roundtrip_through_json_schema(self):
        for adapter in builtin_adapters().values():
            payload = adapter.to_dict()
            self.assertEqual(payload["schema"], "tsubasa-parity-adapter/1")
            clone = adapter_from_dict(json.loads(json.dumps(payload)))
            self.assertEqual(clone.id, adapter.id)
            self.assertEqual(clone.mode, adapter.mode)
            self.assertEqual(clone.carriers, adapter.carriers)
            self.assertEqual(clone.settings, adapter.settings)
            self.assertEqual(clone.transport_args, adapter.transport_args)

    def test_current_our_direct_is_explicitly_udp_only(self):
        ours = builtin_adapters()["our-direct"]
        self.assertEqual(ours.carriers, ["udp"])
        self.assertEqual(sorted(ours.settings), ["adaptive", "base", "fec"])
        self.assertNotIn("fake-tcp", ours.transport_args)
        self.assertNotIn("auto", ours.transport_args)

    def test_adapter_validation_rejects_bad_documents(self):
        base = builtin_adapters()["our-direct"].to_dict()

        def mutated(**changes):
            payload = json.loads(json.dumps(base))
            payload.update(changes)
            return payload

        with self.assertRaises(AdapterError):
            adapter_from_dict(mutated(schema="wrong"))
        with self.assertRaises(AdapterError):
            adapter_from_dict(mutated(carriers=["udp", "carrier-pigeon"]))
        bad = mutated(carriers=["udp", "auto"])  # transport_args lacks auto
        with self.assertRaises(AdapterError):
            adapter_from_dict(bad)
        bad_argv = mutated(client_argv=["bin", "client"])  # no setting_args/transport_args
        with self.assertRaises(AdapterError):
            adapter_from_dict(bad_argv)
        bad_regex = mutated(ready_regex_server="[unclosed")
        with self.assertRaises(AdapterError):
            adapter_from_dict(bad_regex)
        with self.assertRaises(AdapterError):
            adapter_from_dict({"schema": "tsubasa-parity-adapter/1", "id": "bad id"})

    def test_select_adapters_accepts_file_override(self):
        custom = builtin_adapters()["our-direct"].to_dict()
        custom["id"] = "our-final-direct"
        custom["description"] = "test final template"
        custom["carriers"] = ["udp", "fake-tcp", "auto"]
        custom["transport_args"] = {"udp": ["--carrier", "udp"], "fake-tcp": ["--carrier", "fake-tcp"], "auto": ["--carrier", "auto"]}
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "adapter.json"
            path.write_text(json.dumps(custom), encoding="utf-8")
            selected = select_adapters(["upstream-direct", "our-final-direct"], [str(path)])
            self.assertEqual([a.id for a in selected], ["upstream-direct", "our-final-direct"])
            self.assertEqual(selected[1].carriers, ["udp", "fake-tcp", "auto"])
            with self.assertRaises(AdapterError):
                select_adapters(["does-not-exist"])

    def test_render_tokens_expands_argv_lists_and_inline_placeholders(self):
        ctx = {"server_wire_addr": "10.250.2.2:41000", "password": "pw", "echo_addr": "127.0.0.1:41002"}
        argv = render_tokens(
            ["bin", "--listen", "{server_wire_addr}", "--password={password}", "--up", "{echo_addr}", "{setting_args}", "{transport_args}"],
            ctx, setting_args=["--fec", "--harq"], transport_args=["-transport", "auto"], adapter_id="x",
        )
        self.assertEqual(argv, ["bin", "--listen", "10.250.2.2:41000", "--password=pw", "--up", "127.0.0.1:41002", "--fec", "--harq", "-transport", "auto"])
        with self.assertRaises(AdapterError) as raised:
            render_tokens(["bin", "{missing_key}"], ctx, adapter_id="x")
        self.assertIn("missing_key", str(raised.exception))
        with self.assertRaises(AdapterError):
            render_tokens(["bin", "{server_wire_addr}"], {"server_wire_addr": None}, adapter_id="x")


class ScenarioTests(unittest.TestCase):
    def test_loopback_matrix_is_zero_loss_only(self):
        scenarios = make_scenarios("loopback")
        self.assertEqual([s.setting for s in scenarios], ["base", "fec", "adaptive"])
        for scenario in scenarios:
            self.assertEqual(scenario.suite, "loopback")
            self.assertEqual(scenario.pps, 0)
            self.assertIsNone(netem_spec(scenario))
            self.assertFalse(scenario.uses_netem())
            self.assertEqual(scenario_netem_text(scenario), "host loopback, no qdisc")
            self.assertIsNone(scenario.fault)

    def test_netem_matrix_covers_requested_impairments(self):
        scenarios = make_scenarios("netem")
        ids = [s.id for s in scenarios]
        self.assertEqual(len(ids), len(set(ids)))
        loss = {s.id: s for s in scenarios if s.id.startswith("loss-")}
        self.assertEqual(sorted({s.loss_pct for s in loss.values()}), [0, 1, 5, 10, 20])
        for pct in (0, 1, 5, 10, 20):
            for setting in ("fec", "adaptive"):
                self.assertIn(f"loss-{pct:02d}-{setting}", IDs := ids)
        reorder = next(s for s in scenarios if s.id == "reorder-25-fec")
        self.assertEqual((reorder.reorder_pct, reorder.delay_ms, reorder.jitter_ms), (25, 20, 5))
        rtt = {s.id: s.delay_ms for s in scenarios if s.id.startswith("rtt-")}
        self.assertEqual(rtt, {"rtt-20-fec": 10, "rtt-100-fec": 50, "rtt-200-fec": 100})
        jitter = {s.id: (s.delay_ms, s.jitter_ms) for s in scenarios if s.id.startswith("jitter-")}
        self.assertEqual(jitter, {"jitter-20-fec": (60, 20), "jitter-40-fec": (80, 40)})
        recovery = [s for s in scenarios if s.id.startswith("recovery-")]
        self.assertEqual(len(recovery), 3)
        self.assertTrue(all(s.fault["kind"] == "blackout" and s.timeline for s in recovery))
        carrier = next(s for s in scenarios if s.id == "carrier-udp-block-auto")
        self.assertEqual((carrier.transport, carrier.setting), ("auto", "adaptive"))
        self.assertEqual(carrier.fault["kind"], "udp_block")
        self.assertTrue(carrier.timeline)
        self.assertGreater(carrier.duration_s, carrier.fault["at_s"] + 5)
        self.assertGreaterEqual(len(ids), 22)

    def test_netem_spec_syntax(self):
        scenarios = {s.id: s for s in make_scenarios("netem")}
        self.assertEqual(
            netem_spec(scenarios["loss-05-fec"]),
            ["delay", "60ms", "loss", "5%", "rate", "100mbit", "limit", "20000"],
        )
        self.assertEqual(
            netem_spec(scenarios["reorder-25-fec"]),
            ["delay", "20ms", "5ms", "reorder", "25%", "50%", "rate", "100mbit", "limit", "20000"],
        )
        self.assertEqual(netem_spec(scenarios["throughput-clean-fec"]), None)
        self.assertEqual(netem_spec(scenarios["loss-01-fec"], loss_override=100.0), ["delay", "60ms", "loss", "100%", "rate", "100mbit", "limit", "20000"])
        blackout = netem_spec(scenarios["reorder-25-fec"], loss_override=100.0)
        self.assertNotIn("reorder", blackout)
        self.assertIn("100%", blackout)
        self.assertEqual(netem_spec(Scenario(id="plain", suite="netem", setting="base")), None)
        self.assertIn("blackout 1.0s", scenario_netem_text(scenarios["recovery-blackout-1s-fec"]))
        self.assertIn("UDP block", scenario_netem_text(scenarios["carrier-udp-block-auto"]))

    def test_netem_spec_never_emits_zero_loss(self):
        spec = netem_spec(make_scenarios("netem")[3], loss_override=0.0)  # loss-00-fec
        self.assertNotIn("loss", spec)
        self.assertIn("delay", spec)


class StatsTests(unittest.TestCase):
    def test_aggregate_results_handles_statuses_and_rounds(self):
        results = [
            {"scenario_id": "s1", "adapter": "a", "round": 1, "status": "ok", "mode": "netem", "setting": "fec", "transport": "udp", "metrics": {"delivered_mbps": 10.0, "rtt_p50_ms": 5.0, "recovery_ms": None}},
            {"scenario_id": "s1", "adapter": "a", "round": 2, "status": "ok", "mode": "netem", "setting": "fec", "transport": "udp", "metrics": {"delivered_mbps": 20.0, "rtt_p50_ms": 7.0}},
            {"scenario_id": "s1", "adapter": "a", "round": 3, "status": "failed", "mode": "netem", "setting": "fec", "transport": "udp", "metrics": {}},
            {"scenario_id": "s1", "adapter": "a", "round": 4, "status": "skipped", "mode": "netem", "setting": "fec", "transport": "udp", "metrics": {}},
            {"scenario_id": "s2", "adapter": "b", "round": 1, "status": "ok", "mode": "netem", "setting": "base", "transport": "udp", "metrics": {"delivered_mbps": 5.0}},
        ]
        aggregates = aggregate_results(results)
        self.assertEqual(len(aggregates), 2)
        first = aggregates[0]
        self.assertEqual((first["scenario_id"], first["adapter"]), ("s1", "a"))
        self.assertEqual((first["rounds_ok"], first["rounds_total"]), (2, 4))
        self.assertEqual(first["metrics"]["delivered_mbps"]["median"], 15.0)
        self.assertEqual(first["metrics"]["delivered_mbps"]["n"], 2)
        self.assertEqual(first["metrics"]["delivered_mbps"]["min"], 10.0)
        self.assertEqual(first["metrics"]["delivered_mbps"]["max"], 20.0)
        self.assertNotIn("recovery_ms", first["metrics"])
        self.assertEqual(aggregates[1]["metrics"]["delivered_mbps"]["n"], 1)

    def test_compare_metric_is_range_based_and_direction_aware(self):
        baseline = describe([10.0, 11.0, 12.0])
        candidate = describe([15.0, 16.0, 17.0])
        higher = compare_metric(baseline, candidate, "higher_is_better")
        self.assertEqual(higher["range_position"], "above_baseline_range")
        self.assertEqual(higher["signal"], "improvement_signal")
        self.assertAlmostEqual(higher["delta_median"], 5.0)
        lower = compare_metric(baseline, candidate, "lower_is_better")
        self.assertEqual(lower["signal"], "regression_signal")
        self.assertFalse(higher["single_round_caveat"])
        overlap = compare_metric(describe([10.0, 20.0]), describe([12.0, 25.0]), "higher_is_better")
        self.assertEqual(overlap["range_position"], "overlapping_ranges")
        self.assertEqual(overlap["signal"], "within_variance")
        neutral = compare_metric(baseline, candidate, "neutral")
        self.assertEqual(neutral["signal"], "not_scored")
        single = compare_metric(describe([10.0]), describe([12.0]), "higher_is_better")
        self.assertTrue(single["single_round_caveat"])
        self.assertIsNone(compare_metric(None, candidate, "higher_is_better"))
        self.assertIsNone(compare_metric(baseline, None, "higher_is_better"))
        self.assertIsNone(compare_metric(describe([]), candidate, "higher_is_better"))

    def test_compare_metric_zero_baseline_has_no_percentage(self):
        entry = compare_metric(describe([0.0, 0.0]), describe([0.0, 1.0]), "higher_is_better")
        self.assertEqual(entry["range_position"], "overlapping_ranges")
        self.assertIsNone(entry["pct_change_median"])

    def test_parse_pairs(self):
        self.assertEqual(parse_pairs("upstream-direct:our-direct, a:b "), [("upstream-direct", "our-direct"), ("a", "b")])
        self.assertEqual(parse_pairs(None), [])
        with self.assertRaises(ValueError):
            parse_pairs("nocolon")

    def test_auto_pairs_are_mode_matched(self):
        adapters = select_adapters(["upstream-direct", "our-direct", "upstream-tun"])
        self.assertEqual(auto_comparison_pairs(adapters), [("upstream-direct", "our-direct")])
        tun_like = Adapter(id="our-tun", mode="tun", server_argv=["s", "{setting_args}", "{transport_args}"], client_argv=["c", "{setting_args}", "{transport_args}"], settings={"base": []}, carriers=["udp"], transport_args={"udp": []})
        self.assertEqual(auto_comparison_pairs(adapters + [tun_like]), [("upstream-direct", "our-direct"), ("upstream-tun", "our-tun")])

    def test_flatten_workload_metrics(self):
        flat = benchlib.flatten_workload_metrics({"offered_mbps": 1.0, "delivered_mbps": 2.0, "delivery_ratio": 1.0, "sent": 10, "echoes_unique": 10, "duplicates": 0, "rtt_ms": {"p50": 1.0, "p95": 2.0, "p99": 3.0, "max": 4.0}})
        self.assertEqual(flat["rtt_p50_ms"], 1.0)
        self.assertEqual(flat["rtt_max_ms"], 4.0)
        self.assertEqual(flat["echoes_unique"], 10)
        missing = benchlib.flatten_workload_metrics({})
        self.assertIsNone(missing["rtt_p95_ms"])


class ReportTests(unittest.TestCase):
    def test_markdown_report_formats_cpu_percent_without_double_scaling(self):
        summary = {
            "schema": "tsubasa-parity-run/1",
            "generated_at": "2026-01-01T00:00:00Z",
            "suite": "loopback",
            "options": {"rounds": 2},
            "environment": {"platform": "TestOS 1 x86_64", "machine": "x86_64", "release": "1", "cpu_count": 2},
            "adapters": [
                {"id": "upstream-direct", "mode": "direct", "carriers": ["udp"]},
                {"id": "our-direct", "mode": "direct", "carriers": ["udp"]},
            ],
            "scenario_matrix": [{"id": "s1", "setting": "base", "transport": "udp", "netem_text": "host loopback, no qdisc"}],
            "results": [{"status": "ok"}, {"status": "skipped", "scenario_id": "s2", "adapter": "our-direct", "round": 1, "skip_reason": "carrier auto unsupported"}],
            "aggregates": [
                {
                    "scenario_id": "s1", "adapter": "our-direct", "setting": "base", "mode": "loopback", "rounds_ok": 2, "rounds_total": 2,
                    "metrics": {
                        "delivered_mbps": describe([100.0, 110.0]),
                        "delivery_ratio": describe([1.0, 1.0]),
                        "rtt_p50_ms": describe([1.0, 2.0]),
                        "rtt_p95_ms": describe([3.0, 4.0]),
                        "rtt_p99_ms": describe([5.0, 6.0]),
                        "tunnel_cpu_seconds": describe([1.0, 1.2]),
                        "tunnel_cpu_pct": describe([123.0, 125.0]),
                        "cpu_us_per_mib_delivered": describe([50.0, 52.0]),
                    },
                }
            ],
            "comparisons": [],
        }
        report = benchlib.render_markdown(summary)
        self.assertIn("Tsubasa parity benchmark report", report)
        self.assertIn("124.0 [123.0, 125.0]", report)
        self.assertNotIn("12300", report)
        self.assertIn("carrier auto unsupported", report)
        self.assertIn("no baseline/candidate pair available", report)
        self.assertIn("| s1 | base | udp | host loopback, no qdisc |", report)


if __name__ == "__main__":
    unittest.main()
