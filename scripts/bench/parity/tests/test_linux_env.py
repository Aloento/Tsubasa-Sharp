"""Tests for linux_env that do not need Linux privileges."""

from __future__ import annotations

import os
import re
import subprocess
import sys
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))

import linux_env  # noqa: E402


class FakeNetns(linux_env.LinuxNetns):
    """Records ip/tc command argv instead of running them."""

    def __init__(self):
        super().__init__("abc123")
        self.calls = []

    def exec(self, ns, argv, *, check=True, timeout=30.0):
        self.calls.append((ns, list(argv), check))
        return subprocess.CompletedProcess(list(argv), 0, stdout="", stderr="")


class FakeCounters(linux_env.ForwardCounters):
    def __init__(self, env, wire_port=41000):
        super().__init__(env, wire_port)
        self.calls = []
        self.snapshot_outputs = {}

    def _ipt(self, *args, check=True):
        self.calls.append(list(args))
        chain = args[1] if len(args) > 1 and args[0] == "-L" else None
        stdout = self.snapshot_outputs.get(chain, "")
        return subprocess.CompletedProcess(["iptables", *args], 0, stdout=stdout, stderr="")


class NetnsConstructionTests(unittest.TestCase):
    def test_tag_and_name_lengths(self):
        tags = {linux_env.new_tag() for _ in range(50)}
        self.assertEqual(len(tags), 50)
        self.assertTrue(all(re.fullmatch(r"[0-9a-f]{6}", tag) for tag in tags))
        env = linux_env.LinuxNetns("abcd12")
        self.assertEqual(env.client_ns, "pbabcd12c")
        self.assertEqual(env.router_ns, "pbabcd12r")
        self.assertEqual(env.server_ns, "pbabcd12s")
        self.assertEqual(env.if_client_router, "pbabcd12cr")
        self.assertEqual(env.client_ip, "10.250.1.1")
        self.assertEqual(env.server_ip, "10.250.2.2")
        self.assertEqual(env.router_client_ip, "10.250.1.254")
        self.assertEqual(env.router_server_ip, "10.250.2.254")
        counters = linux_env.ForwardCounters(env, 41000)
        for chain in (counters.chain_tcp_in, counters.chain_tcp_out, counters.chain_udp):
            self.assertLessEqual(len(chain), 28, "iptables user chain names are limited to 28 chars")
            self.assertIn(env.tag, chain)

    def test_invalid_tag_rejected(self):
        linux_env.LinuxNetns("")  # empty/None means auto-generate a fresh tag
        for bad in ("ab", "ABCDEF", "ab-cd", "a" * 9, "abc def"):
            with self.assertRaises(ValueError):
                linux_env.LinuxNetns(bad)

    def test_set_netem_targets_both_router_egresses(self):
        env = FakeNetns()
        env.set_netem(["delay", "10ms", "loss", "1%"])
        self.assertEqual(len(env.calls), 2)
        devices = [call[1][4] for call in env.calls]
        self.assertEqual(devices, [env.if_client_router, env.if_server_router])
        for ns, argv, _ in env.calls:
            self.assertEqual(ns, env.router_ns)
            self.assertEqual(argv[:4], ["tc", "qdisc", "replace", "dev"])
            self.assertEqual(argv[5:], ["root", "netem", "delay", "10ms", "loss", "1%"])
        env.calls.clear()
        env.set_netem(None)
        self.assertEqual(len(env.calls), 2)
        for ns, argv, check in env.calls:
            self.assertEqual(argv[0:3], ["tc", "qdisc", "del"])
            self.assertFalse(check, "removing an absent qdisc must not raise")


class ForwardCounterRuleTests(unittest.TestCase):
    def test_install_creates_count_and_udp_drop_chains(self):
        env = linux_env.LinuxNetns("abc123")
        counters = FakeCounters(env, 41000)
        counters.install()
        flat = [" ".join(call) for call in counters.calls]
        expected_fragments = [
            "-N abc123ti",
            "-N abc123to",
            "-N abc123ud",
            "-A abc123ti -p tcp --dport 41000 -j RETURN",
            "-A abc123to -p tcp --sport 41000 -j RETURN",
            "-I FORWARD 1 -p tcp --dport 41000 -j abc123ti",
            "-I FORWARD 1 -p tcp --sport 41000 -j abc123to",
            "-A abc123ud -p udp --dport 41000 -j DROP",
            "-A abc123ud -p udp --sport 41000 -j DROP",
        ]
        for fragment in expected_fragments:
            self.assertIn(fragment, flat)
        self.assertTrue(counters.installed)
        # UDP chain exists but is not hooked into FORWARD until block_udp().
        self.assertFalse(any("FORWARD" in line and "abc123ud" in line for line in flat))
        counters.calls.clear()
        blocked_at = counters.block_udp()
        self.assertIsInstance(blocked_at, int)
        self.assertEqual(counters.calls[-1], ["-I", "FORWARD", "1", "-p", "udp", "-j", "abc123ud"])
        with self.assertRaises(linux_env.LinuxEnvError):
            counters.block_udp()
        counters.remove_udp_block()
        self.assertEqual(counters.calls[-1], ["-D", "FORWARD", "-p", "udp", "-j", "abc123ud"])
        self.assertIsNone(counters.blocked_at_wall_ns)
        counters.remove_udp_block()  # idempotent

    def test_snapshot_parses_iptables_verbose_counters(self):
        env = linux_env.LinuxNetns("abc123")
        counters = FakeCounters(env, 41000)
        counters.snapshot_outputs = {
            "abc123ti": "Chain abc123ti (1 references)\n    pkts bytes target prot opt in out source destination\n       3   300 RETURN tcp -- * * 0.0.0.0/0 0.0.0.0/0 tcp dpt:41000\n",
            "abc123to": "Chain abc123to (1 references)\n       4   450 RETURN tcp -- * * 0.0.0.0/0 0.0.0.0/0 tcp spt:41000\n",
            "abc123ud": "Chain abc123ud (0 references)\n       1    70 DROP udp -- * * 0.0.0.0/0 0.0.0.0/0 udp dpt:41000\n",
        }
        self.assertEqual(counters.snapshot(), {
            "tcp_packets_in": 3, "tcp_bytes_in": 300,
            "tcp_packets_out": 4, "tcp_bytes_out": 450,
            "tcp_packets": 7, "tcp_bytes": 750,
            "udp_chain_packets": 1, "udp_chain_bytes": 70,
        })


class CommandTests(unittest.TestCase):
    def test_run_cmd_success_failure_and_check_false(self):
        ok = linux_env.run_cmd([sys.executable, "-c", "print('ok')"])
        self.assertEqual(ok.returncode, 0)
        self.assertIn("ok", ok.stdout)
        with self.assertRaises(linux_env.LinuxEnvError) as raised:
            linux_env.run_cmd([sys.executable, "-c", "import sys; sys.exit(3)"])
        self.assertIn("exit 3", str(raised.exception))
        unchecked = linux_env.run_cmd([sys.executable, "-c", "import sys; sys.exit(3)"], check=False)
        self.assertEqual(unchecked.returncode, 3)
        with self.assertRaises(linux_env.LinuxEnvError):
            linux_env.run_cmd([str(Path(os.devnull).resolve()) + ".definitely-not-a-command"])

    def test_preflight_without_probe(self):
        info = linux_env.linux_preflight(probe_netns=False)
        self.assertEqual(set(info["tools"]), {"ip", "tc", "iptables", "sysctl"})
        self.assertIsInstance(info["reasons"], list)
        self.assertFalse(info["netem_available"])
        if sys.platform != "linux":
            self.assertIn("not Linux", info["reasons"])


if __name__ == "__main__":
    unittest.main()
