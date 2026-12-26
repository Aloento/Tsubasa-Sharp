"""Deterministic tests for run.py: scenario registry, CLI args, payloads and loopback helpers.

Nothing here needs the upstream checkouts, Go or dotnet. Loopback echo/SOCKS5 tests use
in-process mock servers on ephemeral 127.0.0.1 ports.
"""
import argparse
import contextlib
import io
import socket
import sys
import tempfile
import threading
import types
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import run  # noqa: E402
from run import Harness, HarnessError, Netns, Scenario, TcpEcho, UdpEcho  # noqa: E402


class RegistryTests(unittest.TestCase):
    def test_pins_are_exact(self):
        self.assertEqual(run.PINNED_TSUBASA, "0fcb1e03fa8871aedeba6797a397129bd3f711ff")
        self.assertEqual(run.PINNED_YAMABIKO, "f1d997df287856a0b1fd35ba2fb879c212d7e290")

    def test_scenario_table_is_well_formed(self):
        self.assertEqual(len(run.SCENARIOS), 19)
        names = [scenario.name for scenario in run.SCENARIOS]
        self.assertEqual(len(names), len(set(names)))
        self.assertEqual(set(names), set(run.SCENARIO_BY_NAME))
        for scenario in run.SCENARIOS:
            self.assertIsNotNone(scenario.run, scenario.name)
            self.assertTrue(scenario.summary, scenario.name)
            self.assertTrue(scenario.tools, scenario.name)
            for role in scenario.roles:
                self.assertIn(role, run.cli_contract.ROLES, scenario.name)
            for gate in scenario.gates:
                self.assertIn(gate, run.GATES, scenario.name)

    def test_every_role_is_exercised_by_some_scenario(self):
        used = {role for scenario in run.SCENARIOS for role in scenario.roles}
        self.assertEqual(used, set(run.cli_contract.ROLES))

    def test_expected_scenario_families_exist(self):
        names = set(run.SCENARIO_BY_NAME)
        for expected in (
            "echo-upstream-client-to-our-server",
            "echo-our-client-to-upstream-server",
            "streams-driver-tcp-upstream-to-our-server",
            "streams-driver-udp-upstream-to-our-server",
            "streams-yamabiko-tcp-upstream-to-our-server",
            "streams-yamabiko-udp-upstream-to-our-server",
            "streams-our-client-tcp-to-upstream-server",
            "streams-our-client-udp-to-upstream-server",
            "vpn-upstream-tun-client-to-our-gateway",
            "vpn-our-tun-client-to-upstream-tun-server",
            "vpn-multi-client-upstream-to-our-gateway",
            "faketcp-ipv6-upstream-client-to-our-server",
            "faketcp-ipv6-our-client-to-upstream-server",
            "negative-streams-client-against-packet-only-upstream",
        ):
            self.assertIn(expected, names)

    def test_wrapper_scenarios_carry_upstream_flags(self):
        sc = run.SCENARIO_BY_NAME["wrapper-look-quic-upstream-client-to-our-server"]
        self.assertEqual(sc.params["upstream_flags"], ["-look", "quic", "-look-name", "cloudflare.com"])
        sc = run.SCENARIO_BY_NAME["wrapper-obfs-tls-prefix-upstream-client-to-our-server"]
        self.assertEqual(sc.params["upstream_flags"], ["-obfs", "-obfs-prefix", "tls"])
        sc = run.SCENARIO_BY_NAME["streams-our-client-udp-to-upstream-server"]
        self.assertEqual(sc.params["mode"], "udp")

    def test_vpn_scenarios_are_gated_and_streams_are_not(self):
        for name in (
            "vpn-upstream-tun-client-to-our-gateway",
            "vpn-our-tun-client-to-upstream-tun-server",
            "vpn-multi-client-upstream-to-our-gateway",
        ):
            self.assertEqual(run.SCENARIO_BY_NAME[name].gates, ("vpn-netns",))
        for name in ("streams-driver-tcp-upstream-to-our-server", "negative-streams-client-against-packet-only-upstream"):
            self.assertEqual(run.SCENARIO_BY_NAME[name].gates, ())

    def test_select_scenarios_all_subset_order_and_dedupe(self):
        self.assertEqual(len(run.select_scenarios([])), len(run.SCENARIOS))
        chosen = run.select_scenarios(["echo-our-client-to-upstream-server", "echo-upstream-client-to-our-server", "echo-our-client-to-upstream-server"])
        self.assertEqual(
            [scenario.name for scenario in chosen],
            ["echo-our-client-to-upstream-server", "echo-upstream-client-to-our-server"],
        )

    def test_select_scenarios_rejects_unknown(self):
        with self.assertRaises(HarnessError):
            run.select_scenarios(["not-a-scenario"])


class ArgumentTests(unittest.TestCase):
    def test_defaults(self):
        args = run.build_parser().parse_args([])
        self.assertEqual(args.scenario, [])
        self.assertEqual(args.echo_timeout, 30.0)
        self.assertEqual(args.base_bytes, 2048)
        self.assertEqual(args.stream_bytes, 131072)
        self.assertEqual(args.datagram_bytes, 512)
        self.assertEqual(args.datagram_count, 8)
        self.assertFalse(args.strict)
        self.assertFalse(args.no_build)
        self.assertFalse(args.try_provisional)
        self.assertFalse(args.allow_other_upstream)
        self.assertFalse(args.allow_modified_yamabiko)

    def test_repeatable_scenario_and_flags(self):
        args = run.build_parser().parse_args(
            ["--scenario", "a", "--scenario", "b", "--strict", "--no-build", "--try-provisional"]
        )
        self.assertEqual(args.scenario, ["a", "b"])
        self.assertTrue(args.strict and args.no_build and args.try_provisional)

    def test_datagram_bytes_above_one_packet_is_rejected(self):
        with contextlib.redirect_stderr(io.StringIO()):
            with self.assertRaises(SystemExit) as ctx:
                run.main(["--datagram-bytes", "1201"])
        self.assertEqual(ctx.exception.code, 2)
        with contextlib.redirect_stderr(io.StringIO()):
            with self.assertRaises(SystemExit) as ctx:
                run.main(["--datagram-bytes", "8"])
        self.assertEqual(ctx.exception.code, 2)

    def test_list_and_list_roles(self):
        out = io.StringIO()
        with contextlib.redirect_stdout(out):
            self.assertEqual(run.main(["--list"]), 0)
        text = out.getvalue()
        self.assertIn("echo-upstream-client-to-our-server", text)
        self.assertIn("streams-yamabiko-udp-upstream-to-our-server", text)
        self.assertIn("vpn-multi-client-upstream-to-our-gateway", text)
        out = io.StringIO()
        with contextlib.redirect_stdout(out):
            self.assertEqual(run.main(["--list-roles"]), 0)
        text = out.getvalue()
        self.assertIn("vpn-gateway", text)
        self.assertIn("streams-server", text)

    def test_unknown_scenario_exits_2(self):
        err = io.StringIO()
        with contextlib.redirect_stderr(err):
            rc = run.main(["--scenario", "not-a-scenario"])
        self.assertEqual(rc, 2)
        self.assertIn("unknown scenario", err.getvalue())

    def test_default_dirs_follow_shared_tmp_for_worktrees(self):
        if run.REPO_ROOT.parent.name == "worktrees":
            shared = run.REPO_ROOT.parent.parent
            self.assertEqual(run.default_work_dir().parent, shared)
            self.assertEqual(run.default_log_dir().parent, shared)
            self.assertEqual(run.default_upstream_path().parent, shared / "upstream-research")
            self.assertEqual(run.default_yamabiko_path().parent, shared / "upstream-research")

    def test_default_shared_tmp_falls_back_to_temp_outside_worktree(self):
        original = run.REPO_ROOT
        try:
            run.REPO_ROOT = Path("/somewhere/checkout/src")  # not under tmp/worktrees
            self.assertEqual(run.default_work_dir().parent.name, "tsubasa-interop-tmp")
            self.assertEqual(run.default_work_dir().parent.parent, Path(tempfile.gettempdir()))
            self.assertEqual(run.default_log_dir().parent.name, "tsubasa-interop-tmp")
        finally:
            run.REPO_ROOT = original


class PayloadTests(unittest.TestCase):
    def test_echo_payload_is_deterministic_and_sized(self):
        a = run.echo_payload(2048)
        self.assertEqual(len(a), 2048)
        self.assertEqual(a, run.echo_payload(2048))
        self.assertTrue(a.startswith(b"tsubasa-interop-echo-v1:"))
        self.assertEqual(run.echo_payload(10), b"tsubasa-interop-echo-v1:"[:10])
        self.assertEqual(len(run.echo_payload(17)), 17)
        with self.assertRaises(ValueError):
            run.echo_payload(0)

    def test_datagram_payloads_vary_by_index(self):
        first = run.datagram_payload(0, 512)
        second = run.datagram_payload(1, 512)
        self.assertEqual(len(first), 512)
        self.assertNotEqual(first, second)
        self.assertEqual(first, run.datagram_payload(0, 512))

    def test_stream_payload(self):
        self.assertEqual(len(run.stream_payload(4096)), 4096)
        self.assertEqual(run.stream_payload(4096), run.stream_payload(4096))


class DriverOutputParsingTests(unittest.TestCase):
    def stub(self):
        return types.SimpleNamespace(stream_bytes=131072, datagram_bytes=512, datagram_count=8)

    def tcp_text(self):
        return (
            "HANDSHAKE start_ms=4 streams=true datagrams=true\n"
            "RESULT mode=tcp target=127.0.0.1:1 payload_bytes=131072 echoed_bytes=131072 "
            "sha256=abc equal=true elapsed_ms=9\n"
            "INTEROP PASS (upstream relay.Client OpenStream <-> streams target <-> TCP echo)\n"
        )

    def udp_text(self):
        return (
            "HANDSHAKE start_ms=4 streams=true datagrams=true\n"
            "RESULT mode=udp target=127.0.0.1:1 datagrams=8 payload_bytes=512 sha256=abc equal=true elapsed_ms=9\n"
            "INTEROP PASS (upstream relay.Client OpenUDP <-> streams target <-> UDP echo)\n"
        )

    def test_valid_tcp_and_udp_outputs_pass(self):
        problems, summary = run._driver_problems(self.stub(), self.tcp_text(), False)
        self.assertEqual(problems, [])
        self.assertIn("mode=tcp", summary)
        problems, summary = run._driver_problems(self.stub(), self.udp_text(), True)
        self.assertEqual(problems, [])
        self.assertIn("datagrams=8", summary)

    def test_missing_or_mismatched_output_fails(self):
        problems, _ = run._driver_problems(self.stub(), self.tcp_text().replace("equal=true", "equal=false"), False)
        self.assertTrue(any("equal=true" in p for p in problems))
        problems, _ = run._driver_problems(self.stub(), self.tcp_text().replace("INTEROP PASS", "INTEROP FAIL"), False)
        self.assertTrue(any("INTEROP PASS" in p for p in problems))
        problems, _ = run._driver_problems(self.stub(), self.tcp_text().replace("echoed_bytes=131072", "echoed_bytes=5"), False)
        self.assertTrue(any("echoed_bytes=131072" in p for p in problems))
        problems, _ = run._driver_problems(self.stub(), self.udp_text(), False)
        self.assertTrue(any("mode=tcp" in p for p in problems))
        problems, _ = run._driver_problems(self.stub(), self.tcp_text(), True)
        self.assertTrue(any("mode=udp" in p for p in problems))
        problems, _ = run._driver_problems(self.stub(), "garbage", False)
        self.assertTrue(problems)

    def test_legacy_problems_detects_old_protocols(self):
        self.assertEqual(run._legacy_problems("our log", "post-quantum exchange complete"), [])
        found = run._legacy_problems("our log", "negotiated TSMS/1 with tslv/1")
        self.assertEqual(len(found), 4)


class LoopbackHelperTests(unittest.TestCase):
    def test_free_port_is_usable(self):
        port = run.free_port("udp", "ipv4")
        self.assertIsInstance(port, int)
        self.assertTrue(0 < port < 65536)
        sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        try:
            sock.bind(("127.0.0.1", port))
        finally:
            sock.close()

    def test_udp_echo_roundtrip(self):
        echo = UdpEcho()
        try:
            payload = run.echo_payload(512)
            data, attempts = run.udp_exchange(("127.0.0.1", echo.port), payload, 3.0)
            self.assertEqual(data, payload)
            self.assertGreaterEqual(attempts, 1)
            self.assertGreaterEqual(echo.received, 1)
        finally:
            echo.close()

    def test_udp_exchange_without_responder_times_out(self):
        sink = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        sink.bind(("127.0.0.1", 0))
        try:
            data, attempts = run.udp_exchange(("127.0.0.1", sink.getsockname()[1]), b"x" * 32, 0.4)
        finally:
            sink.close()
        self.assertIsNone(data)
        self.assertGreaterEqual(attempts, 1)

    def test_tcp_echo_echoes_until_half_close(self):
        echo = TcpEcho()
        try:
            sock = socket.create_connection(("127.0.0.1", echo.port), timeout=3.0)
            payload = run.stream_payload(4096)
            sock.sendall(payload)
            sock.shutdown(socket.SHUT_WR)
            received = bytearray()
            while len(received) < len(payload):
                chunk = sock.recv(65536)
                if not chunk:
                    break
                received.extend(chunk)
            sock.close()
            self.assertEqual(bytes(received), payload)
        finally:
            echo.close()


class _AcceptLoop(threading.Thread):
    """Tiny TCP server driven by a per-connection handler (for SOCKS5 helper tests)."""

    def __init__(self, handler):
        super().__init__(daemon=True)
        self.handler = handler
        self.sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        self.sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        self.sock.bind(("127.0.0.1", 0))
        self.sock.listen(8)
        self.sock.settimeout(0.2)
        self.port = self.sock.getsockname()[1]
        self._stop = threading.Event()
        self.errors = []
        self.start()

    def run(self):
        while not self._stop.is_set():
            try:
                conn, _ = self.sock.accept()
            except socket.timeout:
                continue
            except OSError:
                break
            threading.Thread(target=self._serve, args=(conn,), daemon=True).start()

    def _serve(self, conn):
        try:
            conn.settimeout(10)
            self.handler(conn)
        except Exception as exc:  # noqa: BLE001
            self.errors.append(exc)
        finally:
            try:
                conn.close()
            except OSError:
                pass

    def close(self):
        self._stop.set()
        try:
            self.sock.close()
        except OSError:
            pass
        self.join(timeout=1.0)


def _socks_connect_handler(conn, reply_code=0):
    greeting = run._recv_exact(conn, 3)
    assert greeting == b"\x05\x01\x00", greeting
    conn.sendall(b"\x05\x00")
    header = run._recv_exact(conn, 10)
    assert header[:4] == b"\x05\x01\x00\x01", header
    conn.sendall(b"\x05" + bytes([reply_code]) + b"\x00\x01" + socket.inet_aton("127.0.0.1") + (0).to_bytes(2, "big"))
    if reply_code != 0:
        return
    while True:
        chunk = conn.recv(65536)
        if not chunk:
            break
        conn.sendall(chunk)


class Socks5HelperTests(unittest.TestCase):
    def test_socks5_tcp_echo_exchange_with_mock_proxy(self):
        server = _AcceptLoop(_socks_connect_handler)
        try:
            run.socks5_tcp_echo_exchange("127.0.0.1", server.port, "127.0.0.1", 9, b"hello socks" * 100, timeout=5.0)
            self.assertEqual(server.errors, [])
        finally:
            server.close()

    def test_socks5_connect_reports_rejected_reply(self):
        server = _AcceptLoop(lambda conn: _socks_connect_handler(conn, reply_code=2))
        try:
            with self.assertRaises(run.Socks5Error) as ctx:
                run.socks5_connect("127.0.0.1", server.port, "127.0.0.1", 9, timeout=3.0)
            self.assertIn("not allowed by ruleset", str(ctx.exception))
        finally:
            server.close()

    def test_socks5_connect_reports_bad_greeting(self):
        def handler(conn):
            run._recv_exact(conn, 3)
            conn.sendall(b"\x05\xff")

        server = _AcceptLoop(handler)
        try:
            with self.assertRaises(run.Socks5Error) as ctx:
                run.socks5_connect("127.0.0.1", server.port, "127.0.0.1", 9, timeout=3.0)
            self.assertIn("greeting rejected", str(ctx.exception))
        finally:
            server.close()

    def test_socks5_udp_echo_exchange_with_mock_relay(self):
        udp = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        udp.bind(("127.0.0.1", 0))
        udp.settimeout(0.2)
        udp_port = udp.getsockname()[1]
        stop = threading.Event()

        def udp_loop():
            while not stop.is_set():
                try:
                    data, peer = udp.recvfrom(65535)
                except socket.timeout:
                    continue
                except OSError:
                    break
                udp.sendto(data, peer)

        def assoc_handler(conn):
            greeting = run._recv_exact(conn, 3)
            assert greeting == b"\x05\x01\x00"
            conn.sendall(b"\x05\x00")
            request = run._recv_exact(conn, 10)
            assert request[:4] == b"\x05\x03\x00\x01", request
            conn.sendall(b"\x05\x00\x00\x01" + socket.inet_aton("127.0.0.1") + udp_port.to_bytes(2, "big"))
            while conn.recv(16):  # hold the control connection open
                pass

        udp_thread = threading.Thread(target=udp_loop, daemon=True)
        udp_thread.start()
        server = _AcceptLoop(assoc_handler)
        try:
            run.socks5_udp_echo_exchange(
                "127.0.0.1", server.port, "127.0.0.1", 9, [b"one-datagram", b"two-datagram"], timeout=3.0
            )
            self.assertEqual(server.errors, [])
        finally:
            server.close()
            stop.set()
            udp.close()
            udp_thread.join(timeout=1.0)

    def test_socks5_udp_echo_exchange_times_out_when_dropped(self):
        udp = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        udp.bind(("127.0.0.1", 0))
        udp_port = udp.getsockname()[1]

        def assoc_handler(conn):
            run._recv_exact(conn, 3)
            conn.sendall(b"\x05\x00")
            run._recv_exact(conn, 10)
            conn.sendall(b"\x05\x00\x00\x01" + socket.inet_aton("127.0.0.1") + udp_port.to_bytes(2, "big"))
            try:
                while conn.recv(16):
                    pass
            except OSError:
                pass

        server = _AcceptLoop(assoc_handler)
        try:
            with self.assertRaises(run.Socks5Error) as ctx:
                run.socks5_udp_echo_exchange("127.0.0.1", server.port, "127.0.0.1", 9, [b"dropped"], timeout=0.4)
            self.assertIn("no matching UDP echo", str(ctx.exception))
        finally:
            server.close()
            udp.close()


class HarnessLogicTests(unittest.TestCase):
    def bare_harness(self):
        h = Harness.__new__(Harness)
        h.results = []
        h.current = ""
        h._active = []
        h.allow_provisional = False
        return h

    def test_missing_role_is_a_fail_not_a_skip(self):
        h = self.bare_harness()
        h.run_scenario(Scenario(name="blocked-vpn", summary="", roles=("vpn-client",)))
        result = h.results[-1]
        self.assertEqual(result["status"], "FAIL")
        self.assertTrue(result["detail"].startswith("blocked: missing-feature [vpn-client]"), result["detail"])

    def test_awaiting_contract_role_is_a_fail(self):
        h = self.bare_harness()
        h.run_scenario(Scenario(name="blocked-streams", summary="", roles=("streams-client",)))
        result = h.results[-1]
        self.assertEqual(result["status"], "FAIL")
        self.assertIn("awaiting-contract [streams-client]", result["detail"])

    def test_unknown_gate_is_a_harness_failure(self):
        h = self.bare_harness()
        scenario = Scenario(name="bogus-gate", summary="", roles=(), gates=("not-a-gate",))
        h.run_scenario(scenario)
        result = h.results[-1]
        self.assertEqual(result["status"], "FAIL")
        self.assertIn("unknown gate", result["detail"])

    def test_counts_and_exit_codes(self):
        h = self.bare_harness()
        h.args = argparse.Namespace(strict=False)
        h.pins = {}
        h.notes = []
        h.run_dir = Path("logs")
        h.record("a", "PASS", "fine", 1.0)
        self.assertEqual(h.counts(), {"PASS": 1, "FAIL": 0, "SKIP": 0})
        self.assertEqual(h.exit_code(False), 0)
        self.assertEqual(h.exit_code(True), 0)
        h.record("b", "SKIP", "not root", 0.1)
        self.assertEqual(h.exit_code(False), 0)
        self.assertEqual(h.exit_code(True), 1)
        h.record("c", "FAIL", "missing", 0.2)
        self.assertEqual(h.exit_code(False), 1)
        text = h.summary_text()
        self.assertIn("total=3 pass=1 fail=1 skip=1", text)
        self.assertIn("SKIP b", text)
        doc = h.results_document()
        self.assertEqual(doc["counts"], {"PASS": 1, "FAIL": 1, "SKIP": 1})
        self.assertEqual([r["name"] for r in doc["results"]], ["a", "b", "c"])


class YamabikoConfigTests(unittest.TestCase):
    def test_exits_point_at_the_streams_server_and_keep_socks_listener(self):
        h = Harness.__new__(Harness)
        with tempfile.TemporaryDirectory() as td:
            h.run_dir = Path(td)
            cfg = h.write_yamabiko_config("demo", "secret", 41000, 42000)
            self.assertEqual(cfg.name, "demo--yamabiko.toml")
            text = cfg.read_text(encoding="utf-8")
        self.assertIn('password = "secret"', text)
        self.assertIn('exits = ["main=127.0.0.1:41000"]', text)
        self.assertIn('socks-listen = "127.0.0.1:42000"', text)
        self.assertNotIn("40000", text)
        self.assertIn("[streams]", text)
        self.assertIn("tcp = true", text)
        self.assertIn("udp = true", text)

    def test_yamabiko_scenario_exits_to_our_streams_server_port(self):
        import inspect
        src = inspect.getsource(run.run_streams_yamabiko_upstream_to_our_server)
        self.assertIn("write_yamabiko_config(sc.name, password, sp, socks_port)", src)
        self.assertNotIn("write_yamabiko_config(sc.name, password, echo.port", src)


class NetnsNameTests(unittest.TestCase):
    def test_names_and_exec_command(self):
        ns = Netns(types.SimpleNamespace(ip="ip"), "a", "10.250.0.1", "10.250.0.2")
        self.assertTrue(ns.name.startswith("tsi"))
        self.assertLessEqual(len(ns.name), 15)
        self.assertTrue(ns.host_if.startswith("vh"))
        self.assertTrue(ns.ns_if.startswith("vn"))
        self.assertEqual(ns.exec_command(["prog", "arg"]), ["ip", "netns", "exec", ns.name, "prog", "arg"])


if __name__ == "__main__":
    unittest.main()
